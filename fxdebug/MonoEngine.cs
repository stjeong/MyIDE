using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace FxDebug
{
    // What Program asks of a debugger: the one of .NET Framework programs, and the one of Mono.
    internal interface IDebugEngine
    {
        event Action<string, uint, string> Stopped;
        event Action Exited;
        event Action<string> Output;
        uint[] Threads { get; }
        void Launch(string program, IEnumerable<string> arguments, string directory, IDictionary<string, string> environment);
        void SetBreakpoints(string file, int[] lines);
        void Continue();
        void Pause();
        void Step(string kind);
        void Terminate();
        List<StackEntry> StackOf(uint threadId);
        List<Variable> VariablesOf(int entryId);
        // The members of a value that was told with a Reference: fields, or elements of an array.
        List<Variable> ChildrenOf(int reference);
        // A name of the frame, followed by members and indices: "name", "a.b", "items[2].name".
        // Its Value begins with "<" and ends with ">" when it cannot be told.
        Variable Evaluate(int entryId, string expression);
        // Gives the variable of that name a new value, written as it is shown. container: the frame,
        // or the Reference of the value it is a member of. The variable as it is afterwards; its
        // Value begins with "<" and ends with ">" when it could not be changed.
        Variable SetValue(int container, string name, string value);
    }

    // The debugger of a program that runs on the Mono runtime, which is what a .NET program on an
    // Android device runs on: speaks the wire protocol of the debugger agent inside that runtime
    // ("soft debugger", SDB) over a TCP connection, here to the port adb forwards to the device.
    // A packet is: length, id, flags, then command set and command, or for a reply an error code;
    // numbers are big-endian and the ids of types, methods, threads and objects are 32 bits.
    // The runtime tells where code is by method and IL offset and has the line table of each
    // method itself, so no symbol file is read here.
    internal sealed class MonoEngine : IDebugEngine
    {
        // The version of the protocol whose layouts are used below; the runtime keeps to it.
        private const int Major = 2, Minor = 58;

        private const int SetVm = 1, SetObject = 9, SetString = 10, SetThread = 11, SetEventRequest = 15, SetFrame = 16,
            SetMethod = 22, SetType = 23, SetEvent = 64;
        private const byte EventVmStart = 0, EventVmDeath = 1, EventThreadStart = 2, EventThreadDeath = 3, EventAppDomainCreate = 4,
            EventAppDomainUnload = 5, EventMethodEntry = 6, EventMethodExit = 7, EventAssemblyLoad = 8, EventAssemblyUnload = 9,
            EventBreakpoint = 10, EventStep = 11, EventTypeLoad = 12, EventException = 13, EventKeepAlive = 14, EventUserBreak = 15,
            EventUserLog = 16;
        private const byte SuspendNone = 0, SuspendAll = 2;

        public event Action<string, uint, string> Stopped;
        public event Action Exited;
        public event Action<string> Output;

        private sealed class Reply
        {
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim();
            public byte[] Packet;
        }

        private sealed class LineTable
        {
            public int[] Offsets = new int[0], Lines = new int[0];
            public string[] Files = new string[0];
        }

        private sealed class Bound
        {
            public string File;
            public int Line, Method, Request;
        }

        private sealed class FrameRef
        {
            public int Thread, Frame, Method, Offset;
        }

        private sealed class Value
        {
            public byte Tag;
            public object Primitive;
            public int Object, Class;
            public bool IsEnum;
            public List<Value> Fields;
        }

        private readonly object writing = new object(), state = new object();
        private readonly Dictionary<int, Reply> replies = new Dictionary<int, Reply>();
        private readonly BlockingCollection<byte[]> events = new BlockingCollection<byte[]>();
        private readonly Dictionary<string, int[]> wanted = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Bound> bound = new List<Bound>();
        private readonly Dictionary<int, LineTable> tables = new Dictionary<int, LineTable>();
        private readonly Dictionary<int, string> methodNames = new Dictionary<int, string>(), typeNames = new Dictionary<int, string>();
        private readonly Dictionary<int, FrameRef> frames = new Dictionary<int, FrameRef>();
        // The values told with a Reference, for as long as the program stays stopped.
        private readonly Dictionary<int, Value> told = new Dictionary<int, Value>();
        private int nextTold = Watched.FirstReference;
        private TcpClient client;
        private Stream stream;
        private int nextPacket, nextFrame, typeLoadRequest, stepRequest, stoppedThread;
        private volatile bool connected, stopped, exited, ended;

        // program: the port on this computer that leads to the debugger agent of the program.
        public void Launch(string program, IEnumerable<string> arguments, string directory, IDictionary<string, string> environment)
        {
            var port = int.Parse(program);
            new Thread(() => Run(port)) { IsBackground = true, Name = "Mono debugger" }.Start();
        }

        private void Run(int port)
        {
            try
            {
                // The program is being started: the port answers once its runtime is up. A connection
                // adb accepts for a program that is not there yet closes at once.
                var until = DateTime.UtcNow.AddSeconds(90);
                while (true)
                {
                    try
                    {
                        client = new TcpClient { NoDelay = true };
                        client.Connect("127.0.0.1", port);
                        stream = client.GetStream();
                        var hello = Encoding.ASCII.GetBytes("DWP-Handshake");
                        stream.Write(hello, 0, hello.Length);
                        var answer = ReadExactly(hello.Length);
                        if (answer != null && answer.SequenceEqual(hello))
                            break;
                        throw new IOException("handshake");
                    }
                    catch (Exception error) when (error is SocketException || error is IOException)
                    {
                        client?.Close();
                        if (ended || DateTime.UtcNow > until)
                        {
                            if (!ended)
                                Output?.Invoke("프로그램의 디버거 에이전트에 연결하지 못했습니다 (포트 " + port + ").\n");
                            End();
                            return;
                        }
                        Thread.Sleep(500);
                    }
                }
                new Thread(ReadPackets) { IsBackground = true, Name = "Mono debugger packets" }.Start();
                var version = Request(SetVm, 1, null);
                var runtime = version.Text();
                Output?.Invoke("Mono 디버거 연결: " + runtime.Trim() + " · 프로토콜 " + version.Int() + "." + version.Int() + "\n");
                Request(SetVm, 8, new Writer().Int(Major).Int(Minor));
                connected = true;
                foreach (var packet in events.GetConsumingEnumerable())
                    HandleEvents(packet);
            }
            catch (Exception error) when (error is IOException || error is SocketException || error is ObjectDisposedException ||
                                          error is MonoError || error is InvalidOperationException)
            {
                if (!ended)
                    Output?.Invoke("디버거 연결이 끊어졌습니다: " + error.Message + "\n");
            }
            End();
        }

        private void End()
        {
            lock (state)
            {
                if (exited)
                    return;
                exited = true;
            }
            connected = false;
            try { client?.Close(); }
            catch (SocketException) { }
            lock (replies)
            {
                foreach (var reply in replies.Values)
                    reply.Done.Set();
            }
            events.CompleteAdding();
            Exited?.Invoke();
        }

        // ---- the wire ----

        private sealed class MonoError : Exception
        {
            public MonoError(int code) : base("디버거 에이전트 오류 " + code) { }
        }

        private sealed class Writer
        {
            private readonly MemoryStream data = new MemoryStream();
            public Writer Byte(int value) { data.WriteByte((byte)value); return this; }
            public Writer Int(int value)
            {
                data.WriteByte((byte)(value >> 24)); data.WriteByte((byte)(value >> 16));
                data.WriteByte((byte)(value >> 8)); data.WriteByte((byte)value);
                return this;
            }
            public Writer Long(long value) => Int((int)(value >> 32)).Int((int)value);
            public Writer Text(string value)
            {
                var bytes = Encoding.UTF8.GetBytes(value);
                Int(bytes.Length);
                data.Write(bytes, 0, bytes.Length);
                return this;
            }
            public byte[] ToArray() => data.ToArray();
        }

        private sealed class Reader
        {
            private readonly byte[] data;
            private int at;
            public Reader(byte[] data, int at) { this.data = data; this.at = at; }
            public bool AtEnd => at >= data.Length;
            public byte Byte() => data[at++];
            public int Int()
            {
                var value = data[at] << 24 | data[at + 1] << 16 | data[at + 2] << 8 | data[at + 3];
                at += 4;
                return value;
            }
            public long Long() => (long)Int() << 32 | (uint)Int();
            public string Text(Encoding encoding = null)
            {
                var length = Int();
                var value = (encoding ?? Encoding.UTF8).GetString(data, at, length);
                at += length;
                return value;
            }
            public void Skip(int count) => at += count;
        }

        private byte[] ReadExactly(int count)
        {
            var data = new byte[count];
            for (var read = 0; read < count;)
            {
                var got = stream.Read(data, read, count - read);
                if (got <= 0)
                    return null;
                read += got;
            }
            return data;
        }

        private void ReadPackets()
        {
            try
            {
                while (true)
                {
                    var head = ReadExactly(11);
                    if (head == null)
                        break;
                    var length = head[0] << 24 | head[1] << 16 | head[2] << 8 | head[3];
                    var body = length > 11 ? ReadExactly(length - 11) : new byte[0];
                    if (body == null)
                        break;
                    var packet = head.Concat(body).ToArray();
                    if (head[8] == 0x80)
                    {
                        var id = head[4] << 24 | head[5] << 16 | head[6] << 8 | head[7];
                        lock (replies)
                        {
                            if (replies.TryGetValue(id, out var reply))
                            {
                                reply.Packet = packet;
                                reply.Done.Set();
                            }
                        }
                    }
                    else if (head[9] == SetEvent && head[10] == 100)
                    {
                        events.Add(packet);
                    }
                }
            }
            catch (Exception error) when (error is IOException || error is ObjectDisposedException || error is InvalidOperationException)
            {
            }
            End();
        }

        private Reader Request(int set, int command, Writer arguments)
        {
            var body = arguments?.ToArray() ?? new byte[0];
            var reply = new Reply();
            int id;
            lock (writing)
            {
                id = ++nextPacket;
                lock (replies)
                    replies[id] = reply;
                var packet = new Writer().Int(11 + body.Length).Int(id).Byte(0).Byte(set).Byte(command).ToArray().Concat(body).ToArray();
                stream.Write(packet, 0, packet.Length);
                stream.Flush();
            }
            var done = reply.Done.Wait(TimeSpan.FromSeconds(20));
            lock (replies)
                replies.Remove(id);
            if (!done || reply.Packet == null)
                throw new IOException(exited ? "프로그램이 끝났습니다." : "디버거 에이전트가 응답하지 않습니다.");
            var code = reply.Packet[9] << 8 | reply.Packet[10];
            if (code != 0)
                throw new MonoError(code);
            return new Reader(reply.Packet, 11);
        }

        private static bool IsFailure(Exception error) =>
            error is MonoError || error is IOException || error is ObjectDisposedException || error is SocketException ||
            error is IndexOutOfRangeException || error is ArgumentException || error is NotSupportedException;

        // ---- events ----

        private void HandleEvents(byte[] packet)
        {
            var reader = new Reader(packet, 11);
            var policy = reader.Byte();
            var count = reader.Int();
            string reason = null, text = null;
            var thread = 0;
            var died = false;
            for (var index = 0; index < count; index++)
            {
                var kind = reader.Byte();
                var request = reader.Int();
                var eventThread = reader.Int();
                switch (kind)
                {
                    case EventVmStart:
                        Started();
                        break;
                    case EventVmDeath:
                        reader.Int();
                        died = true;
                        break;
                    case EventThreadStart:
                    case EventThreadDeath:
                    case EventKeepAlive:
                    case EventUserBreak:
                        if (kind == EventUserBreak)
                        {
                            reason = "pause";
                            thread = eventThread;
                        }
                        break;
                    case EventAppDomainCreate:
                    case EventAppDomainUnload:
                    case EventAssemblyLoad:
                    case EventAssemblyUnload:
                    case EventMethodEntry:
                    case EventMethodExit:
                        reader.Int();
                        break;
                    case EventTypeLoad:
                        Loaded(reader.Int());
                        break;
                    case EventBreakpoint:
                    case EventStep:
                        reader.Int();
                        reader.Long();
                        reason = reason ?? (kind == EventStep ? "step" : "breakpoint");
                        if (kind == EventBreakpoint)
                            reason = "breakpoint";
                        thread = eventThread;
                        break;
                    case EventException:
                    {
                        var exception = reader.Int();
                        reason = "exception";
                        thread = eventThread;
                        text = Guarded(() => ExceptionText(exception), "예외");
                        break;
                    }
                    case EventUserLog:
                    {
                        reader.Int();
                        reader.Text();
                        var message = reader.Text();
                        Output?.Invoke(message.EndsWith("\n", StringComparison.Ordinal) ? message : message + "\n");
                        break;
                    }
                    default:
                        // What follows cannot be read without knowing its layout.
                        index = count;
                        break;
                }
            }
            if (died)
            {
                End();
                return;
            }
            if (policy == SuspendNone)
                return;
            if (reason == null)
            {
                Guarded(() => { Request(SetVm, 4, null); return ""; }, "");
                return;
            }
            // A step is over once it has stopped anywhere, also at a breakpoint on its way.
            ClearStep();
            // One that ended in code there is no source of here goes on until it is out of it.
            if (reason == "step" && !InUserCode(thread))
            {
                try
                {
                    stepRequest = Request(SetEventRequest, 1, new Writer().Byte(EventStep).Byte(SuspendAll).Byte(1)
                        .Byte(10).Int(thread).Int(1).Int(2).Int(2 | 4 | 8)).Int();
                    Request(SetVm, 4, null);
                    return;
                }
                catch (Exception error) when (IsFailure(error))
                {
                }
            }
            lock (state)
            {
                stopped = true;
                stoppedThread = thread;
                frames.Clear();
                told.Clear();
            }
            Stopped?.Invoke(reason, (uint)thread, text);
        }

        // Whether the innermost frame of the thread is at a line of a source file of this computer.
        private bool InUserCode(int thread)
        {
            try
            {
                var reply = Request(SetThread, 1, new Writer().Int(thread).Int(0).Int(1));
                if (reply.Int() == 0)
                    return true;
                reply.Int();
                var method = reply.Int();
                var offset = reply.Int();
                var table = TableOf(method);
                var at = PointAt(table, offset);
                return at >= 0 && !string.IsNullOrEmpty(table.Files[at]) && File.Exists(table.Files[at]);
            }
            catch (Exception error) when (IsFailure(error))
            {
                return true;
            }
        }

        // The last point of the line table at or before the offset that has a line; -1 without one.
        private static int PointAt(LineTable table, int offset)
        {
            var at = -1;
            for (var point = 0; point < table.Offsets.Length; point++)
            {
                if (table.Offsets[point] <= offset && table.Lines[point] > 0 && table.Lines[point] != 0xFEEFEE &&
                    (at < 0 || table.Offsets[point] >= table.Offsets[at]))
                    at = point;
            }
            return at;
        }

        private string Guarded(Func<string> action, string otherwise)
        {
            try
            {
                return action();
            }
            catch (Exception error) when (IsFailure(error))
            {
                return otherwise;
            }
        }

        // The program is stopped at its start: the breakpoints are placed in what is loaded, the
        // rest follows as types load, and exceptions nothing handles stop it.
        private void Started()
        {
            lock (state)
            {
                foreach (var file in wanted.Keys.ToList())
                    Guarded(() => { BindLoaded(file); return ""; }, "");
                Guarded(() => { WatchTypeLoads(); return ""; }, "");
            }
            // Exception type 0: all; not the caught ones, the uncaught ones, of any subclass.
            Guarded(() =>
            {
                Request(SetEventRequest, 1, new Writer().Byte(EventException).Byte(SuspendAll).Byte(1)
                    .Byte(8).Int(0).Byte(0).Byte(1).Byte(1).Byte(0).Byte(0));
                return "";
            }, "");
        }

        private void Loaded(int type)
        {
            lock (state)
            {
                foreach (var file in wanted.Keys.ToList())
                    Guarded(() => { BindType(file, type); return ""; }, "");
            }
        }

        // ---- breakpoints ----

        public void SetBreakpoints(string file, int[] lines)
        {
            lock (state)
            {
                if (lines.Length == 0)
                    wanted.Remove(file);
                else
                    wanted[file] = lines;
                if (!connected)
                    return;
                foreach (var old in bound.Where(item => SameFile(item.File, file)).ToList())
                {
                    Guarded(() => { Request(SetEventRequest, 2, new Writer().Byte(EventBreakpoint).Int(old.Request)); return ""; }, "");
                    bound.Remove(old);
                }
                Guarded(() => { BindLoaded(file); return ""; }, "");
                Guarded(() => { WatchTypeLoads(); return ""; }, "");
            }
        }

        private static bool SameFile(string one, string other) =>
            string.Equals(one, other, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Path.GetFileName(one), Path.GetFileName(other), StringComparison.OrdinalIgnoreCase) &&
            (!Path.IsPathRooted(one) || !Path.IsPathRooted(other) || !File.Exists(one) || !File.Exists(other));

        // Types of the file that load from now on are reported, and the program waits meanwhile.
        private void WatchTypeLoads()
        {
            if (typeLoadRequest != 0)
            {
                var old = typeLoadRequest;
                typeLoadRequest = 0;
                Request(SetEventRequest, 2, new Writer().Byte(EventTypeLoad).Int(old));
            }
            if (wanted.Count == 0)
                return;
            // Modifier 12: only types with code in one of the files, named in lower case.
            var request = new Writer().Byte(EventTypeLoad).Byte(SuspendAll).Byte(1).Byte(12).Int(wanted.Count);
            foreach (var file in wanted.Keys)
                request.Text(Path.GetFileName(file).ToLowerInvariant());
            typeLoadRequest = Request(SetEventRequest, 1, request).Int();
        }

        private void BindLoaded(string file)
        {
            var types = Request(SetVm, 11, new Writer().Text(file).Byte(1));
            var count = types.Int();
            for (var index = 0; index < count; index++)
            {
                var type = types.Int();
                Guarded(() => { BindType(file, type); return ""; }, "");
            }
        }

        private void BindType(string file, int type)
        {
            if (!wanted.TryGetValue(file, out var lines))
                return;
            var methods = Request(SetType, 2, new Writer().Int(type));
            var count = methods.Int();
            var tablesOfType = new List<KeyValuePair<int, LineTable>>();
            for (var index = 0; index < count; index++)
            {
                var method = methods.Int();
                LineTable table;
                try
                {
                    table = TableOf(method);
                }
                catch (MonoError)
                {
                    continue;
                }
                if (table.Files.Any(name => name != null && SameFile(name, file)))
                    tablesOfType.Add(new KeyValuePair<int, LineTable>(method, table));
            }
            foreach (var line in lines)
            {
                // The line itself, or else the next line with code in the method around it.
                var best = -1;
                var bestMethod = 0;
                var bestLine = int.MaxValue;
                foreach (var pair in tablesOfType)
                {
                    var table = pair.Value;
                    var inFile = Enumerable.Range(0, table.Lines.Length)
                        .Where(index => table.Files[index] != null && SameFile(table.Files[index], file) && table.Lines[index] > 0)
                        .ToList();
                    if (inFile.Count == 0 || line < inFile.Min(index => table.Lines[index]) || line > inFile.Max(index => table.Lines[index]))
                        continue;
                    foreach (var index in inFile)
                    {
                        if (table.Lines[index] >= line && table.Lines[index] < bestLine)
                        {
                            bestLine = table.Lines[index];
                            best = table.Offsets[index];
                            bestMethod = pair.Key;
                        }
                    }
                }
                if (best < 0 || bound.Any(item => item.Method == bestMethod && item.Line == line && SameFile(item.File, file)))
                    continue;
                // Modifier 7: at the IL offset of the method.
                var request = Request(SetEventRequest, 1, new Writer().Byte(EventBreakpoint).Byte(SuspendAll).Byte(1)
                    .Byte(7).Int(bestMethod).Long(best)).Int();
                bound.Add(new Bound { File = file, Line = line, Method = bestMethod, Request = request });
            }
        }

        private LineTable TableOf(int method)
        {
            lock (tables)
            {
                if (tables.TryGetValue(method, out var known))
                    return known;
            }
            var info = Request(SetMethod, 3, new Writer().Int(method));
            info.Int();
            var sources = new string[info.Int()];
            for (var index = 0; index < sources.Length; index++)
            {
                sources[index] = info.Text();
                info.Skip(16);
            }
            var count = info.Int();
            var table = new LineTable { Offsets = new int[count], Lines = new int[count], Files = new string[count] };
            for (var index = 0; index < count; index++)
            {
                table.Offsets[index] = info.Int();
                table.Lines[index] = info.Int();
                var source = info.Int();
                table.Files[index] = source >= 0 && source < sources.Length ? sources[source] : null;
                info.Int();
                info.Int();
                info.Int();
            }
            lock (tables)
                tables[method] = table;
            return table;
        }

        // ---- running ----

        public uint[] Threads
        {
            get
            {
                if (!connected)
                    return new uint[0];
                try
                {
                    var reply = Request(SetVm, 2, null);
                    var threads = new uint[reply.Int()];
                    for (var index = 0; index < threads.Length; index++)
                        threads[index] = (uint)reply.Int();
                    return threads;
                }
                catch (Exception error) when (IsFailure(error))
                {
                    return new uint[0];
                }
            }
        }

        public void Continue()
        {
            lock (state)
            {
                if (!connected || !stopped)
                    return;
                stopped = false;
                frames.Clear();
                told.Clear();
            }
            Guarded(() => { Request(SetVm, 4, null); return ""; }, "");
        }

        public void Pause()
        {
            if (!connected || stopped)
                return;
            try
            {
                Request(SetVm, 3, null);
            }
            catch (Exception error) when (IsFailure(error))
            {
                return;
            }
            var threads = Threads;
            lock (state)
            {
                stopped = true;
                stoppedThread = threads.Length > 0 ? (int)threads[0] : 0;
                frames.Clear();
                told.Clear();
            }
            Stopped?.Invoke("pause", (uint)stoppedThread, null);
        }

        private void ClearStep()
        {
            var request = Interlocked.Exchange(ref stepRequest, 0);
            if (request != 0)
                Guarded(() => { Request(SetEventRequest, 2, new Writer().Byte(EventStep).Int(request)); return ""; }, "");
        }

        public void Step(string kind)
        {
            if (!connected || !stopped)
                return;
            ClearStep();
            try
            {
                // Modifier 10: the thread, by line, into (0), over (1) or out (2); not into code that
                // is hidden from debuggers, stepped through, or not the user's.
                var depth = kind == "stepIn" ? 0 : kind == "stepOut" ? 2 : 1;
                stepRequest = Request(SetEventRequest, 1, new Writer().Byte(EventStep).Byte(SuspendAll).Byte(1)
                    .Byte(10).Int(stoppedThread).Int(1).Int(depth).Int(2 | 4 | 8)).Int();
            }
            catch (Exception error) when (IsFailure(error))
            {
                Output?.Invoke("단계 실행을 할 수 없습니다: " + error.Message + "\n");
                return;
            }
            Continue();
        }

        public void Terminate()
        {
            ended = true;
            if (connected)
            {
                // Ends the program too: a session that is stopped ends what it started.
                try
                {
                    var body = new Writer().Int(0).ToArray();
                    lock (writing)
                    {
                        var packet = new Writer().Int(11 + body.Length).Int(++nextPacket).Byte(0).Byte(SetVm).Byte(5).ToArray().Concat(body).ToArray();
                        stream.Write(packet, 0, packet.Length);
                        stream.Flush();
                    }
                    Thread.Sleep(300);
                }
                catch (Exception error) when (IsFailure(error))
                {
                }
            }
            End();
        }

        // ---- looking at a stopped program ----

        private string TypeName(int type)
        {
            if (type == 0)
                return "";
            lock (typeNames)
            {
                if (typeNames.TryGetValue(type, out var known))
                    return known;
            }
            var info = Request(SetType, 1, new Writer().Int(type));
            info.Text();
            info.Text();
            var name = info.Text();
            lock (typeNames)
                typeNames[type] = name;
            return name;
        }

        private string MethodName(int method)
        {
            lock (methodNames)
            {
                if (methodNames.TryGetValue(method, out var known))
                    return known;
            }
            var name = Request(SetMethod, 1, new Writer().Int(method)).Text();
            var type = Guarded(() => TypeName(Request(SetMethod, 2, new Writer().Int(method)).Int()), "");
            var full = type.Length > 0 ? type + "." + name : name;
            lock (methodNames)
                methodNames[method] = full;
            return full;
        }

        public List<StackEntry> StackOf(uint threadId)
        {
            var result = new List<StackEntry>();
            if (!connected || !stopped)
                return result;
            try
            {
                var reply = Request(SetThread, 1, new Writer().Int((int)threadId).Int(0).Int(-1));
                var count = reply.Int();
                for (var index = 0; index < count; index++)
                {
                    var frame = new FrameRef { Thread = (int)threadId, Frame = reply.Int(), Method = reply.Int(), Offset = reply.Int() };
                    reply.Byte();
                    LineTable table;
                    try
                    {
                        table = TableOf(frame.Method);
                    }
                    catch (MonoError)
                    {
                        continue;
                    }
                    // Code without lines is not shown.
                    var at = PointAt(table, frame.Offset);
                    if (at < 0 || string.IsNullOrEmpty(table.Files[at]))
                        continue;
                    int id;
                    lock (state)
                    {
                        id = ++nextFrame;
                        frames[id] = frame;
                    }
                    result.Add(new StackEntry { Id = id, Name = Guarded(() => MethodName(frame.Method), "?"), File = table.Files[at], Line = table.Lines[at] });
                }
            }
            catch (Exception error) when (IsFailure(error))
            {
            }
            return result;
        }

        public List<Variable> VariablesOf(int entryId)
        {
            var result = new List<Variable>();
            FrameRef frame;
            lock (state)
            {
                if (!connected || !stopped || !frames.TryGetValue(entryId, out frame))
                    return result;
            }
            try
            {
                var self = ReadValue(Request(SetFrame, 2, new Writer().Int(frame.Thread).Int(frame.Frame)));
                if (self.Tag != 0xF0)
                {
                    result.Add(Describe("this", self, 0));
                    AddFields(result, self);
                }
            }
            catch (Exception error) when (IsFailure(error))
            {
            }
            try
            {
                var info = Request(SetMethod, 4, new Writer().Int(frame.Method));
                info.Int();
                var count = info.Int();
                info.Int();
                info.Int();
                var types = new int[count];
                for (var index = 0; index < count; index++)
                    types[index] = info.Int();
                for (var index = 0; index < count; index++)
                    Add(result, frame, info.Text(), -(index + 1), types[index]);
            }
            catch (Exception error) when (IsFailure(error))
            {
            }
            try
            {
                var info = Request(SetMethod, 5, new Writer().Int(frame.Method));
                var scopes = info.Int();
                for (var index = 0; index < scopes; index++)
                {
                    info.Int();
                    info.Int();
                }
                var count = info.Int();
                var types = new int[count];
                for (var index = 0; index < count; index++)
                    types[index] = info.Int();
                var names = new string[count];
                for (var index = 0; index < count; index++)
                    names[index] = info.Text();
                for (var index = 0; index < count; index++)
                {
                    var from = info.Int();
                    var to = info.Int();
                    // Not what the compiler made for itself, nor what is not in scope here.
                    if (names[index].Length == 0 || names[index].StartsWith("<", StringComparison.Ordinal) ||
                        names[index].StartsWith("CS$", StringComparison.Ordinal) || to > 0 && (frame.Offset < from || frame.Offset > to))
                        continue;
                    Add(result, frame, names[index], index, types[index]);
                }
            }
            catch (Exception error) when (IsFailure(error))
            {
            }
            return result;
        }

        private Variable Describe(string name, Value value, int declaredType)
        {
            var shown = TypeOf(value);
            var variable = new Variable
            {
                Name = name, Value = Show(value), Type = shown.Length > 0 ? shown : Guarded(() => TypeName(declaredType), "")
            };
            var members = value.Tag == 0x11 ? !value.IsEnum && value.Fields.Count > 0
                : value.Tag is 0x12 or 0x14 or 0x1C or 0x1D && value.Object != 0;
            if (members)
            {
                lock (state)
                {
                    variable.Reference = nextTold++;
                    told[variable.Reference] = value;
                }
            }
            return variable;
        }

        // The object the method belongs to, the arguments and the local variables of a frame.
        private List<KeyValuePair<string, Value>> NamedOf(FrameRef frame)
        {
            var result = new List<KeyValuePair<string, Value>>();
            void Add(string name, int position)
            {
                try
                {
                    result.Add(new KeyValuePair<string, Value>(name,
                        ReadValue(Request(SetFrame, 1, new Writer().Int(frame.Thread).Int(frame.Frame).Int(1).Int(position)))));
                }
                catch (Exception error) when (IsFailure(error))
                {
                }
            }
            try
            {
                var self = ReadValue(Request(SetFrame, 2, new Writer().Int(frame.Thread).Int(frame.Frame)));
                if (self.Tag != 0xF0)
                    result.Add(new KeyValuePair<string, Value>("this", self));
            }
            catch (Exception error) when (IsFailure(error))
            {
            }
            try
            {
                var info = Request(SetMethod, 4, new Writer().Int(frame.Method));
                info.Int();
                var count = info.Int();
                info.Int();
                info.Int();
                for (var index = 0; index < count; index++)
                    info.Int();
                for (var index = 0; index < count; index++)
                    Add(info.Text(), -(index + 1));
            }
            catch (Exception error) when (IsFailure(error))
            {
            }
            try
            {
                var info = Request(SetMethod, 5, new Writer().Int(frame.Method));
                var scopes = info.Int();
                for (var index = 0; index < scopes; index++)
                {
                    info.Int();
                    info.Int();
                }
                var count = info.Int();
                for (var index = 0; index < count; index++)
                    info.Int();
                var names = new string[count];
                for (var index = 0; index < count; index++)
                    names[index] = info.Text();
                for (var index = 0; index < count; index++)
                {
                    var from = info.Int();
                    var to = info.Int();
                    if (names[index].Length == 0 || names[index].StartsWith("<", StringComparison.Ordinal) ||
                        names[index].StartsWith("CS$", StringComparison.Ordinal) || to > 0 && (frame.Offset < from || frame.Offset > to))
                        continue;
                    Add(names[index], index);
                }
            }
            catch (Exception error) when (IsFailure(error))
            {
            }
            return result;
        }

        // The fields a type gives each of its objects, in the order the runtime tells them: id and name.
        private List<KeyValuePair<int, string>> InstanceFields(int type)
        {
            var result = new List<KeyValuePair<int, string>>();
            var fields = Request(SetType, 3, new Writer().Int(type));
            var count = fields.Int();
            for (var index = 0; index < count; index++)
            {
                var field = fields.Int();
                var name = fields.Text();
                fields.Int();
                var attributes = fields.Int();
                if ((attributes & 0x10) != 0)
                    continue;
                if (name.StartsWith("<", StringComparison.Ordinal) && name.EndsWith(">k__BackingField", StringComparison.Ordinal))
                    name = name.Substring(1, name.Length - 17);
                result.Add(new KeyValuePair<int, string>(field, name));
            }
            return result;
        }

        // The fields of an object, those of its base classes after its own, the fields of a struct,
        // or the elements of an array.
        private List<KeyValuePair<string, Value>> MembersOf(Value value)
        {
            var result = new List<KeyValuePair<string, Value>>();
            try
            {
                if (value.Tag == 0x11)
                {
                    var fields = InstanceFields(value.Class);
                    for (var index = 0; index < Math.Min(fields.Count, value.Fields.Count); index++)
                        result.Add(new KeyValuePair<string, Value>(fields[index].Value, value.Fields[index]));
                }
                else if (value.Tag is 0x14 or 0x1D && value.Object != 0)
                {
                    // Array: its length, the lengths of its dimensions multiplied, then its elements.
                    var shape = Request(13, 1, new Writer().Int(value.Object));
                    var rank = shape.Int();
                    var length = 1;
                    for (var index = 0; index < rank; index++)
                    {
                        length *= shape.Int();
                        shape.Int();
                    }
                    length = Math.Min(length, 500);
                    if (length > 0)
                    {
                        var elements = Request(13, 2, new Writer().Int(value.Object).Int(0).Int(length));
                        for (var index = 0; index < length; index++)
                            result.Add(new KeyValuePair<string, Value>("[" + index + "]", ReadValue(elements)));
                    }
                }
                else if (value.Tag is 0x12 or 0x1C && value.Object != 0)
                {
                    var type = Request(SetObject, 1, new Writer().Int(value.Object)).Int();
                    for (var level = 0; type != 0 && level < 30; level++)
                    {
                        var info = Request(SetType, 1, new Writer().Int(type));
                        info.Text();
                        info.Text();
                        var full = info.Text();
                        info.Int();
                        info.Int();
                        var parent = info.Int();
                        if (full == "System.Object" || full == "System.ValueType")
                            break;
                        foreach (var field in InstanceFields(type))
                        {
                            if (result.FindIndex(pair => pair.Key == field.Value) >= 0)
                                continue;
                            try
                            {
                                result.Add(new KeyValuePair<string, Value>(field.Value,
                                    ReadValue(Request(SetObject, 2, new Writer().Int(value.Object).Int(1).Int(field.Key)))));
                            }
                            catch (Exception error) when (IsFailure(error))
                            {
                            }
                        }
                        type = parent;
                    }
                }
            }
            catch (Exception error) when (IsFailure(error) || error is NotSupportedException)
            {
            }
            return result;
        }

        public List<Variable> ChildrenOf(int reference)
        {
            Value value;
            lock (state)
            {
                if (!connected || !stopped || !told.TryGetValue(reference, out value))
                    return new List<Variable>();
            }
            return MembersOf(value).Select(pair => Describe(pair.Key, pair.Value, 0)).ToList();
        }

        public Variable SetValue(int container, string name, string value) =>
            Watched.Failed(name, "이 디버거에서는 값을 바꿀 수 없습니다");

        public Variable Evaluate(int entryId, string expression)
        {
            var parts = Watched.Split(expression);
            if (parts == null)
                return Watched.Failed(expression, "이름, 멤버(.)와 인덱스([ ])로 된 식만 볼 수 있습니다");
            FrameRef frame;
            lock (state)
            {
                if (!connected || !stopped || !frames.TryGetValue(entryId, out frame))
                    return Watched.Failed(expression, "프로그램이 실행 중입니다");
            }
            try
            {
                return Watched.Find(parts, NamedOf(frame), MembersOf, out var found)
                    ? Describe(expression, found, 0) : Watched.Failed(expression, "이 위치에 없는 이름입니다");
            }
            catch (Exception error) when (IsFailure(error) || error is NotSupportedException)
            {
                return Watched.Failed(expression, error.Message);
            }
        }

        // "this.name" for the fields the class of the object declares itself.
        private void AddFields(List<Variable> result, Value self)
        {
            if (self.Object == 0)
                return;
            var type = Request(SetObject, 1, new Writer().Int(self.Object)).Int();
            var fields = Request(SetType, 3, new Writer().Int(type));
            var count = fields.Int();
            for (var index = 0; index < count; index++)
            {
                var field = fields.Int();
                var name = fields.Text();
                var fieldType = fields.Int();
                var attributes = fields.Int();
                // Not static ones (0x10), nor what the compiler made.
                if ((attributes & 0x10) != 0 || name.StartsWith("<", StringComparison.Ordinal))
                    continue;
                try
                {
                    var value = ReadValue(Request(SetObject, 2, new Writer().Int(self.Object).Int(1).Int(field)));
                    result.Add(Describe("this." + name, value, fieldType));
                }
                catch (Exception error) when (IsFailure(error))
                {
                }
            }
        }

        private void Add(List<Variable> result, FrameRef frame, string name, int position, int type)
        {
            try
            {
                var value = ReadValue(Request(SetFrame, 1, new Writer().Int(frame.Thread).Int(frame.Frame).Int(1).Int(position)));
                result.Add(Describe(name, value, type));
            }
            catch (Exception error) when (IsFailure(error))
            {
            }
        }

        // A value: the tag of its kind, then a number, the id of an object, or the fields of a struct.
        private static Value ReadValue(Reader reader)
        {
            var value = new Value { Tag = reader.Byte() };
            switch (value.Tag)
            {
                case 0x01: case 0xF0: break;
                case 0x02: value.Primitive = reader.Int() != 0; break;
                case 0x03: value.Primitive = (char)reader.Int(); break;
                case 0x04: value.Primitive = (sbyte)reader.Int(); break;
                case 0x05: value.Primitive = (byte)reader.Int(); break;
                case 0x06: value.Primitive = (short)reader.Int(); break;
                case 0x07: value.Primitive = (ushort)reader.Int(); break;
                case 0x08: value.Primitive = reader.Int(); break;
                case 0x09: value.Primitive = (uint)reader.Int(); break;
                case 0x0A: value.Primitive = reader.Long(); break;
                case 0x0B: value.Primitive = (ulong)reader.Long(); break;
                case 0x0C: value.Primitive = BitConverter.ToSingle(BitConverter.GetBytes(reader.Int()), 0); break;
                case 0x0D: value.Primitive = BitConverter.Int64BitsToDouble(reader.Long()); break;
                case 0x18: case 0x19: value.Primitive = reader.Long(); break;
                case 0x0F: case 0x1B:
                    value.Primitive = "0x" + reader.Long().ToString("X");
                    reader.Int();
                    break;
                case 0x0E: case 0x12: case 0x14: case 0x1C: case 0x1D:
                    value.Object = reader.Int();
                    break;
                case 0x11:
                {
                    value.IsEnum = reader.Byte() == 1;
                    value.Class = reader.Int();
                    var count = reader.Int();
                    value.Fields = new List<Value>();
                    for (var index = 0; index < count; index++)
                        value.Fields.Add(ReadValue(reader));
                    break;
                }
                case 0xF1: value.Class = reader.Int(); break;
                case 0xF2: reader.Int(); break;
                default:
                    throw new NotSupportedException("value " + value.Tag);
            }
            return value;
        }

        private string TypeOf(Value value)
        {
            switch (value.Tag)
            {
                case 0x0E: return "string";
                case 0x11: return Guarded(() => TypeName(value.Class), "");
                case 0x12: case 0x14: case 0x1C: case 0x1D:
                    return Guarded(() => TypeName(Request(SetObject, 1, new Writer().Int(value.Object)).Int()), "");
                default: return value.Primitive?.GetType().Name ?? "";
            }
        }

        private string Show(Value value)
        {
            switch (value.Tag)
            {
                case 0xF0: return "null";
                case 0x01: return "void";
                case 0x02: return (bool)value.Primitive ? "true" : "false";
                case 0x03: return "'" + value.Primitive + "'";
                case 0x0E: return Guarded(() => "\"" + StringOf(value.Object) + "\"", "\"…\"");
                case 0x11:
                    if (value.IsEnum && value.Fields.Count == 1)
                        return Show(value.Fields[0]);
                    return "{" + Guarded(() => TypeName(value.Class), "struct") + "}";
                case 0x12: case 0x14: case 0x1C: case 0x1D:
                    return "{" + TypeOf(value) + "}";
                default:
                    return Convert.ToString(value.Primitive, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            }
        }

        private string StringOf(int id)
        {
            var reply = Request(SetString, 1, new Writer().Int(id));
            return reply.Byte() == 1 ? reply.Text(Encoding.Unicode) : reply.Text();
        }

        // "System.InvalidOperationException: the message".
        private string ExceptionText(int exception)
        {
            var type = Request(SetObject, 1, new Writer().Int(exception)).Int();
            var name = TypeName(type);
            try
            {
                // The message is the field _message of System.Exception, some base classes up.
                for (var current = type; current != 0;)
                {
                    var info = Request(SetType, 1, new Writer().Int(current));
                    info.Text();
                    info.Text();
                    var full = info.Text();
                    info.Int();
                    info.Int();
                    var parent = info.Int();
                    if (full == "System.Exception")
                    {
                        var fields = Request(SetType, 3, new Writer().Int(current));
                        var count = fields.Int();
                        for (var index = 0; index < count; index++)
                        {
                            var field = fields.Int();
                            var fieldName = fields.Text();
                            fields.Int();
                            fields.Int();
                            if (fieldName != "_message")
                                continue;
                            var value = ReadValue(Request(SetObject, 2, new Writer().Int(exception).Int(1).Int(field)));
                            return value.Tag == 0x0E ? name + ": " + StringOf(value.Object) : name;
                        }
                        break;
                    }
                    current = parent;
                }
            }
            catch (Exception error) when (IsFailure(error))
            {
            }
            return name;
        }
    }
}
