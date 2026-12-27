using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace FxDebug
{
    internal sealed class StackEntry
    {
        public int Id;
        public string Name = "";
        public string File = "";
        public int Line;
        public ICorDebugILFrame Frame;
        public ModuleInfo Module;
        public uint Token, Offset;
    }

    internal sealed class Variable
    {
        public string Name = "", Value = "", Type = "";
        // Not 0: it has members, which ChildrenOf tells for this number. Good until the program runs again.
        public int Reference;
    }

    // An expression of a watch: a name, then members and indices.
    internal static class Watched
    {
        public const int FirstReference = 0x40000000;

        // "items[2].name" is items, [2], name; null for what is no such expression.
        public static List<string> Split(string expression)
        {
            var parts = new List<string>();
            var text = (expression ?? "").Trim();
            var index = 0;
            while (index < text.Length)
            {
                if (text[index] == '.' || text[index] == '-' && index + 1 < text.Length && text[index + 1] == '>')
                {
                    if (parts.Count == 0)
                        return null;
                    index += text[index] == '.' ? 1 : 2;
                }
                else if (text[index] == '[')
                {
                    var end = text.IndexOf(']', index);
                    if (end < 0 || parts.Count == 0)
                        return null;
                    parts.Add("[" + text.Substring(index + 1, end - index - 1).Trim() + "]");
                    index = end + 1;
                    continue;
                }
                else if (parts.Count > 0)
                    return null;
                var start = index;
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '_' || text[index] == '@'))
                    index++;
                if (index == start)
                    return null;
                parts.Add(text.Substring(start, index - start));
            }
            return parts.Count > 0 ? parts : null;
        }

        // Follows the parts from the names of a frame down through the members.
        public static bool Find<T>(List<string> parts, List<KeyValuePair<string, T>> top, Func<T, List<KeyValuePair<string, T>>> members, out T found)
        {
            found = default(T);
            var current = top;
            for (var index = 0; index < parts.Count; index++)
            {
                var at = current.FindIndex(pair => pair.Key == parts[index]);
                // A field of the object the method belongs to needs no "this." before it.
                if (at < 0 && index == 0 && top.FindIndex(pair => pair.Key == "this") is var self && self >= 0)
                {
                    current = members(top[self].Value);
                    at = current.FindIndex(pair => pair.Key == parts[index]);
                }
                if (at < 0)
                    return false;
                found = current[at].Value;
                if (index + 1 < parts.Count)
                    current = members(found);
            }
            return true;
        }

        public static Variable Failed(string expression, string why) => new Variable { Name = expression, Value = "<" + why + ">" };
    }

    // The debugger itself: starts a .NET Framework program under the debugging interface of the
    // runtime (ICorDebug) and answers its events. The runtime calls back on a thread of its own, and
    // the program stays stopped after an event until Continue is called.
    internal sealed class Engine : IDebugEngine, ICorDebugManagedCallback, ICorDebugManagedCallback2
    {
        List<StackEntry> IDebugEngine.StackOf(uint threadId) => StackOf(threadId);

        [ComImport, Guid("D332DB9E-B9B3-4125-8207-A14884F53216"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ICLRMetaHost
        {
            [return: MarshalAs(UnmanagedType.Interface)]
            object GetRuntime([MarshalAs(UnmanagedType.LPWStr)] string version, [In] ref Guid riid);
            void GetVersionFromFile([MarshalAs(UnmanagedType.LPWStr)] string path, [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder buffer, ref uint length);
        }

        [ComImport, Guid("BD39D1D2-BA2F-486A-89B0-B4B0CB466891"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ICLRRuntimeInfo
        {
            void GetVersionString([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder buffer, ref uint length);
            void GetRuntimeDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder buffer, ref uint length);
            void IsLoaded(IntPtr process, out int loaded);
            void LoadErrorString(uint id, [Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder buffer, ref uint length, int lcid);
            IntPtr LoadLibrary([MarshalAs(UnmanagedType.LPWStr)] string name);
            IntPtr GetProcAddress([MarshalAs(UnmanagedType.LPStr)] string name);
            [return: MarshalAs(UnmanagedType.Interface)]
            object GetInterface([In] ref Guid clsid, [In] ref Guid riid);
        }

        [DllImport("mscoree.dll", PreserveSig = false)]
        [return: MarshalAs(UnmanagedType.Interface)]
        private static extern object CLRCreateInstance([In] ref Guid clsid, [In] ref Guid riid);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            public int cb;
            public IntPtr reserved, desktop, title;
            public int x, y, xSize, ySize, xCountChars, yCountChars, fillAttribute, flags;
            public short showWindow, reserved2;
            public IntPtr reserved3, stdInput, stdOutput, stdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr process, thread;
            public int processId, threadId;
        }

        private sealed class Bound
        {
            public string File;
            public ICorDebugFunctionBreakpoint Breakpoint;
        }

        private readonly object gate = new object();
        private readonly List<ModuleInfo> modules = new List<ModuleInfo>();
        private readonly Dictionary<string, int[]> wanted = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        private readonly List<Bound> bound = new List<Bound>();
        private readonly List<uint> threads = new List<uint>();
        private readonly Dictionary<int, StackEntry> entries = new Dictionary<int, StackEntry>();
        // The values that were told with a Reference, for as long as the program stays stopped.
        private readonly Dictionary<int, ICorDebugValue> told = new Dictionary<int, ICorDebugValue>();
        private int nextTold = Watched.FirstReference;
        private readonly ManualResetEvent gone = new ManualResetEvent(false);
        private ICorDebug debug;
        private ICorDebugProcess process;
        private volatile bool running, exited;
        private uint stoppedThread;
        private int nextEntry = 1, resteps;
        private bool lastStepIn;

        // reason (breakpoint, step, pause or exception), the thread, and the text of an exception
        public event Action<string, uint, string> Stopped;
        public event Action Exited;
        public event Action<string> Output;

        public uint[] Threads
        {
            get { lock (gate) return threads.ToArray(); }
        }

        public void Launch(string program, IEnumerable<string> arguments, string directory, IDictionary<string, string> environment)
        {
            var metaHostClass = new Guid("9280188D-0E8E-4867-B30C-7FA83884E8DE");
            var metaHostId = typeof(ICLRMetaHost).GUID;
            var host = (ICLRMetaHost)CLRCreateInstance(ref metaHostClass, ref metaHostId);
            // The runtime the program was built for: v4.0.30319, or v2.0.50727 for .NET 2.0 to 3.5.
            var version = new StringBuilder(64);
            var length = (uint)version.Capacity;
            try
            {
                host.GetVersionFromFile(program, version, ref length);
            }
            catch (Exception error) when (error is BadImageFormatException || error is COMException || error is ArgumentException)
            {
                // A native program that loads the runtime itself, as iisexpress.exe or w3wp.exe: its
                // file names no runtime, so it is taken to load the one of .NET Framework 4.
                version.Clear();
            }
            if (version.Length == 0)
                version.Append("v4.0.30319");
            var runtimeId = typeof(ICLRRuntimeInfo).GUID;
            var runtime = (ICLRRuntimeInfo)host.GetRuntime(version.ToString(), ref runtimeId);
            var debugClass = new Guid("DF8395B5-A4BA-450B-A77C-A9A47762C520");
            var debugId = typeof(ICorDebug).GUID;
            debug = (ICorDebug)runtime.GetInterface(ref debugClass, ref debugId);
            debug.Initialize();
            debug.SetManagedHandler(this);

            var command = new StringBuilder(Quote(program));
            foreach (var argument in arguments)
                command.Append(' ').Append(Quote(argument));
            var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
                variables[(string)entry.Key] = (string)entry.Value;
            foreach (var pair in environment)
                variables[pair.Key] = pair.Value;
            var block = new StringBuilder();
            foreach (var pair in variables)
                block.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
            block.Append('\0');

            var startup = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)) };
            var startupMemory = Marshal.AllocHGlobal(startup.cb);
            var informationMemory = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(ProcessInformation)));
            var environmentMemory = Marshal.StringToHGlobalUni(block.ToString());
            try
            {
                Marshal.StructureToPtr(startup, startupMemory, false);
                running = true;
                // A console of its own for a console program, and the environment as wide text.
                const uint NewConsole = 0x10, UnicodeEnvironment = 0x400;
                debug.CreateProcess(program, command.ToString(), IntPtr.Zero, IntPtr.Zero, 0, NewConsole | UnicodeEnvironment,
                    environmentMemory, string.IsNullOrEmpty(directory) ? null : directory, startupMemory, informationMemory, 0, out process);
                var information = (ProcessInformation)Marshal.PtrToStructure(informationMemory, typeof(ProcessInformation));
                CloseHandle(information.thread);
                CloseHandle(information.process);
                // The window of a console program stays after the program has ended.
                ConsoleHold.Start(information.processId, program);
            }
            finally
            {
                Marshal.FreeHGlobal(startupMemory);
                Marshal.FreeHGlobal(informationMemory);
                Marshal.FreeHGlobal(environmentMemory);
            }
        }

        private static string Quote(string text)
        {
            if (text.Length > 0 && text.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
                return text;
            var result = new StringBuilder("\"");
            var slashes = 0;
            foreach (var character in text)
            {
                if (character == '\\')
                {
                    slashes++;
                    continue;
                }
                result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
                slashes = 0;
                result.Append(character);
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }

        // ---- breakpoints

        public void SetBreakpoints(string file, int[] lines)
        {
            Synchronized(() =>
            {
                lock (gate)
                {
                    wanted[file] = lines;
                    foreach (var old in bound.Where(item => string.Equals(item.File, file, StringComparison.OrdinalIgnoreCase)).ToArray())
                    {
                        old.Breakpoint.Activate(0);
                        bound.Remove(old);
                    }
                    foreach (var module in modules.ToArray())
                        Bind(module, file, lines);
                }
            });
        }

        private void Bind(ModuleInfo module, string file, int[] lines)
        {
            foreach (var line in lines)
            {
                if (!module.Find(file, line, out var token, out var offset))
                    continue;
                if (module.Module.GetFunctionFromToken(token, out var function) != 0 || function.GetILCode(out var code) != 0 ||
                    code.CreateBreakpoint(offset, out var breakpoint) != 0)
                    continue;
                breakpoint.Activate(1);
                bound.Add(new Bound { File = file, Breakpoint = breakpoint });
            }
        }

        // Runs what needs the program to stand still, also while it runs.
        private void Synchronized(Action action)
        {
            var target = process;
            if (target == null || exited)
            {
                action();
                return;
            }
            var stop = running;
            if (stop && target.Stop(0) != 0)
                stop = false;
            try
            {
                action();
            }
            finally
            {
                if (stop)
                    target.Continue(0);
            }
        }

        // ---- running

        private void Resume()
        {
            lock (gate)
            {
                entries.Clear();
                told.Clear();
            }
            running = true;
            process?.Continue(0);
        }

        public void Continue()
        {
            if (!running && !exited)
                Resume();
        }

        public void Pause()
        {
            var target = process;
            if (target == null || exited || !running || target.Stop(0) != 0)
                return;
            running = false;
            uint chosen = 0;
            foreach (var id in Threads)
            {
                if (chosen == 0)
                    chosen = id;
                if (StackOf(id, remember: false).Count > 0)
                {
                    chosen = id;
                    break;
                }
            }
            Stop("pause", chosen, null);
        }

        // kind: next, stepIn or stepOut.
        public void Step(string kind)
        {
            if (running || exited)
                return;
            resteps = 0;
            lastStepIn = kind == "stepIn";
            StartStep(stoppedThread, kind);
            Resume();
        }

        private bool StartStep(uint threadId, string kind)
        {
            try
            {
                process.GetThread(threadId, out var thread);
                if (thread.GetActiveFrame(out var active) != 0 || !(active is ICorDebugILFrame frame))
                    return false;
                if (frame.CreateStepper(out var stepper) != 0)
                    return false;
                stepper.SetUnmappedStopMask(0);
                stepper.SetInterceptMask(0);
                (stepper as ICorDebugStepper2)?.SetJMC(1);
                if (kind == "stepOut")
                {
                    stepper.StepOut();
                    return true;
                }
                frame.GetFunctionToken(out var token);
                frame.GetIP(out var offset, out _);
                var module = InfoOf(frame);
                if (module != null && module.Locate(token, offset, out var point, out var end))
                {
                    var range = new[] { new COR_DEBUG_STEP_RANGE { startOffset = point.Offset, endOffset = end } };
                    stepper.StepRange(kind == "stepIn" ? 1 : 0, range, 1);
                }
                else
                {
                    stepper.Step(kind == "stepIn" ? 1 : 0);
                }
                return true;
            }
            catch (COMException)
            {
                return false;
            }
        }

        public void Terminate()
        {
            var target = process;
            if (target == null || exited)
                return;
            ConsoleHold.Stop();
            try
            {
                if (running)
                    target.Stop(0);
                running = false;
                target.Terminate(0);
                gone.WaitOne(3000);
            }
            catch (COMException)
            {
            }
        }

        private void Stop(string reason, uint thread, string text)
        {
            running = false;
            stoppedThread = thread;
            lock (gate)
            {
                entries.Clear();
                told.Clear();
            }
            Stopped?.Invoke(reason, thread, text);
        }

        // ---- what is seen while stopped

        private static string NameOf(ICorDebugModule module)
        {
            var buffer = new char[1024];
            module.GetName((uint)buffer.Length, out var length, buffer);
            return new string(buffer, 0, Math.Max(0, (int)length - 1));
        }

        private ModuleInfo InfoOf(ICorDebugModule module)
        {
            var name = NameOf(module);
            lock (gate)
                return modules.FirstOrDefault(item => string.Equals(item.Path, name, StringComparison.OrdinalIgnoreCase));
        }

        private ModuleInfo InfoOf(ICorDebugFrame frame)
        {
            frame.GetFunction(out var function);
            function.GetModule(out var module);
            return InfoOf(module);
        }

        public List<StackEntry> StackOf(uint threadId, bool remember = true)
        {
            var result = new List<StackEntry>();
            if (running || exited || process == null)
                return result;
            try
            {
                process.GetThread(threadId, out var thread);
                thread.EnumerateChains(out var chains);
                var chain = new ICorDebugChain[1];
                while (chains.Next(1, chain, out var gotChain) == 0 && gotChain == 1)
                {
                    chain[0].IsManaged(out var managed);
                    if (managed == 0)
                        continue;
                    chain[0].EnumerateFrames(out var frames);
                    var frame = new ICorDebugFrame[1];
                    while (frames.Next(1, frame, out var gotFrame) == 0 && gotFrame == 1)
                    {
                        if (!(frame[0] is ICorDebugILFrame il))
                            continue;
                        var module = InfoOf(il);
                        if (module == null || !module.HasSymbols)
                            continue;
                        il.GetFunctionToken(out var token);
                        il.GetIP(out var offset, out _);
                        // For a frame that called another the runtime gives the place of the call.
                        if (!module.Locate(token, offset, out var point, out _) || point.Hidden)
                            continue;
                        result.Add(new StackEntry
                        {
                            Name = module.MethodName(token), File = point.File, Line = point.Line, Frame = il, Module = module,
                            Token = token, Offset = offset
                        });
                    }
                }
            }
            catch (COMException)
            {
            }
            if (remember)
            {
                lock (gate)
                {
                    foreach (var entry in result)
                    {
                        entry.Id = nextEntry++;
                        entries[entry.Id] = entry;
                    }
                }
            }
            return result;
        }

        public List<Variable> VariablesOf(int entryId) =>
            NamedOf(entryId).Select(pair => Describe(pair.Key, pair.Value)).ToList();

        // The arguments and the local variables of a frame, by name.
        private List<KeyValuePair<string, ICorDebugValue>> NamedOf(int entryId)
        {
            var result = new List<KeyValuePair<string, ICorDebugValue>>();
            StackEntry entry;
            lock (gate)
            {
                if (!entries.TryGetValue(entryId, out entry))
                    return result;
            }
            if (running || exited)
                return result;
            try
            {
                var names = entry.Module.ArgumentNames(entry.Token);
                for (var index = 0; index < names.Count; index++)
                {
                    if (entry.Frame.GetArgument((uint)index, out var value) == 0)
                        result.Add(new KeyValuePair<string, ICorDebugValue>(names[index], value));
                }
                foreach (var local in entry.Module.Locals(entry.Token, entry.Offset))
                {
                    if (entry.Frame.GetLocalVariable((uint)local.Key, out var value) == 0)
                        result.Add(new KeyValuePair<string, ICorDebugValue>(local.Value, value));
                }
            }
            catch (COMException)
            {
            }
            return result;
        }

        public List<Variable> ChildrenOf(int reference)
        {
            ICorDebugValue value;
            lock (gate)
            {
                if (!told.TryGetValue(reference, out value))
                    return new List<Variable>();
            }
            if (running || exited)
                return new List<Variable>();
            return MembersOf(value).Select(pair => Describe(pair.Key, pair.Value)).ToList();
        }

        // Numbers, characters, booleans and null: what can be written into the memory of the value
        // without running code of the program.
        public Variable SetValue(int container, string name, string value)
        {
            if (running || exited)
                return Watched.Failed(name, "프로그램이 실행 중입니다");
            try
            {
                List<KeyValuePair<string, ICorDebugValue>> named;
                if (container >= Watched.FirstReference)
                {
                    ICorDebugValue owner;
                    lock (gate)
                    {
                        if (!told.TryGetValue(container, out owner))
                            return Watched.Failed(name, "더 이상 볼 수 없는 값입니다");
                    }
                    named = MembersOf(owner);
                }
                else
                    named = NamedOf(container);
                var at = named.FindIndex(pair => pair.Key == name);
                if (at < 0)
                    return Watched.Failed(name, "이 위치에 없는 이름입니다");
                var target = named[at].Value;
                var text = (value ?? "").Trim();
                if (text == "null")
                {
                    if (!(target is ICorDebugReferenceValue reference))
                        return Watched.Failed(name, "null이 될 수 없는 형식입니다");
                    reference.SetValue(0);
                    return Describe(name, target);
                }
                // A boxed number is changed inside its box.
                var inner = target;
                for (var depth = 0; depth < 4 && !(inner is ICorDebugGenericValue && !(inner is ICorDebugReferenceValue)); depth++)
                {
                    if (inner is ICorDebugReferenceValue pointer)
                    {
                        if (pointer.IsNull(out var isNull) == 0 && isNull != 0 || pointer.Dereference(out inner) != 0 || inner == null)
                            return Watched.Failed(name, "이 형식의 값은 바꿀 수 없습니다");
                    }
                    else if (inner is ICorDebugBoxValue box)
                    {
                        box.GetObject(out var inside);
                        inner = (ICorDebugValue)inside;
                    }
                    else
                        break;
                }
                Format(inner, out var type, 0);
                if (!(inner is ICorDebugGenericValue raw) || inner is ICorDebugReferenceValue || !(Bytes(type, text) is byte[] bytes))
                    return Watched.Failed(name, "숫자, 문자, true/false, null만 바꿀 수 있습니다 (" + type + ")");
                raw.GetSize(out var size);
                if (type == "System.IntPtr" || type == "System.UIntPtr")
                    Array.Resize(ref bytes, (int)size);
                if (bytes.Length != size)
                    return Watched.Failed(name, "이 형식의 값은 바꿀 수 없습니다");
                var memory = Marshal.AllocHGlobal(bytes.Length);
                try
                {
                    Marshal.Copy(bytes, 0, memory, bytes.Length);
                    raw.SetValue(memory);
                }
                finally
                {
                    Marshal.FreeHGlobal(memory);
                }
                return Describe(name, target);
            }
            catch (Exception error) when (error is COMException || error is InvalidCastException || error is FormatException
                                              || error is OverflowException)
            {
                return Watched.Failed(name, error is FormatException || error is OverflowException ? "이 형식에 맞지 않는 값입니다" : error.Message);
            }
        }

        // The value as it lies in memory; null for a type that is not a number, a character or a boolean.
        private static byte[] Bytes(string type, string text)
        {
            var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
            ulong Whole() => hex ? ulong.Parse(text.Substring(2), System.Globalization.NumberStyles.HexNumber)
                : text.StartsWith("-", StringComparison.Ordinal) ? unchecked((ulong)long.Parse(text)) : ulong.Parse(text);
            var invariant = System.Globalization.CultureInfo.InvariantCulture;
            switch (type)
            {
                case "System.Boolean":
                    return text == "true" || text == "1" ? new byte[] { 1 } : text == "false" || text == "0" ? new byte[] { 0 } : throw new FormatException();
                case "System.Char":
                    var letter = text.Length == 3 && text[0] == '\'' && text[2] == '\'' ? text[1] : text.Length == 1 ? text[0] : (char)checked((ushort)Whole());
                    return BitConverter.GetBytes(letter);
                case "System.SByte": return new[] { unchecked((byte)(hex ? checked((byte)Whole()) : (byte)sbyte.Parse(text))) };
                case "System.Byte": return new[] { checked((byte)Whole()) };
                case "System.Int16": return BitConverter.GetBytes(hex ? unchecked((short)checked((ushort)Whole())) : short.Parse(text));
                case "System.UInt16": return BitConverter.GetBytes(checked((ushort)Whole()));
                case "System.Int32": return BitConverter.GetBytes(hex ? unchecked((int)checked((uint)Whole())) : int.Parse(text));
                case "System.UInt32": return BitConverter.GetBytes(checked((uint)Whole()));
                case "System.Int64": return BitConverter.GetBytes(hex ? unchecked((long)Whole()) : long.Parse(text));
                case "System.UInt64": return BitConverter.GetBytes(Whole());
                case "System.Single": return BitConverter.GetBytes(float.Parse(text.TrimEnd('f', 'F'), invariant));
                case "System.Double": return BitConverter.GetBytes(double.Parse(text, invariant));
                case "System.IntPtr":
                case "System.UIntPtr":
                    return BitConverter.GetBytes(Whole());
                default: return null;
            }
        }

        public Variable Evaluate(int entryId, string expression)
        {
            var parts = Watched.Split(expression);
            if (parts == null)
                return Watched.Failed(expression, "이름, 멤버(.)와 인덱스([ ])로 된 식만 볼 수 있습니다");
            if (running || exited)
                return Watched.Failed(expression, "프로그램이 실행 중입니다");
            try
            {
                return Watched.Find(parts, NamedOf(entryId), MembersOf, out var found)
                    ? Describe(expression, found) : Watched.Failed(expression, "이 위치에 없는 이름입니다");
            }
            catch (Exception error) when (error is COMException || error is InvalidCastException)
            {
                return Watched.Failed(expression, error.Message);
            }
        }

        // What is inside the reference or the box, the value itself otherwise; null for a null reference.
        private static ICorDebugValue Inner(ICorDebugValue value)
        {
            for (var depth = 0; value != null && depth < 4; depth++)
            {
                if (value is ICorDebugReferenceValue reference)
                {
                    if (reference.IsNull(out var isNull) == 0 && isNull != 0 || reference.Dereference(out var target) != 0)
                        return null;
                    value = target;
                }
                else if (value is ICorDebugBoxValue box)
                {
                    box.GetObject(out var inside);
                    value = (ICorDebugValue)inside;
                }
                else
                    break;
            }
            return value;
        }

        // The fields of an object, those of its base classes after its own, or the elements of an array.
        private List<KeyValuePair<string, ICorDebugValue>> MembersOf(ICorDebugValue value)
        {
            var result = new List<KeyValuePair<string, ICorDebugValue>>();
            try
            {
                value = Inner(value);
                if (value == null || value is ICorDebugStringValue)
                    return result;
                if (value is ICorDebugArrayValue array)
                {
                    array.GetCount(out var count);
                    for (uint index = 0; index < Math.Min(count, 500); index++)
                    {
                        array.GetElementAtPosition(index, out var element);
                        result.Add(new KeyValuePair<string, ICorDebugValue>("[" + index + "]", element));
                    }
                    return result;
                }
                if (!(value is ICorDebugObjectValue instance))
                    return result;
                instance.GetClass(out var type);
                for (var level = 0; type != null && level < 30; level++)
                {
                    type.GetModule(out var module);
                    type.GetToken(out var token);
                    var info = InfoOf(module);
                    if (info == null)
                        break;
                    foreach (var field in info.InstanceFields(token))
                    {
                        if (instance.GetFieldValue(type, field.Key, out var fieldValue) == 0 && fieldValue != null &&
                            result.FindIndex(pair => pair.Key == field.Value) < 0)
                            result.Add(new KeyValuePair<string, ICorDebugValue>(field.Value, fieldValue));
                    }
                    // Up to the base class, in whichever module it is.
                    type = null;
                    var parent = info.BaseOf(token, out var baseToken);
                    if (parent == null || parent == "System.Object" || parent == "System.ValueType" || parent == "System.Enum")
                        break;
                    if (baseToken != 0)
                        module.GetClassFromToken(baseToken, out type);
                    else
                    {
                        ModuleInfo[] loaded;
                        lock (gate)
                            loaded = modules.ToArray();
                        foreach (var other in loaded)
                        {
                            if (other.FindType(parent, out var found))
                            {
                                other.Module.GetClassFromToken(found, out type);
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception error) when (error is COMException || error is InvalidCastException)
            {
            }
            return result;
        }

        private bool HasMembers(ICorDebugValue value)
        {
            try
            {
                value = Inner(value);
                if (value == null || value is ICorDebugStringValue)
                    return false;
                if (value is ICorDebugArrayValue array)
                {
                    array.GetCount(out var count);
                    return count > 0;
                }
                if (!(value is ICorDebugObjectValue instance))
                    return false;
                // A number or the like in the shape of an object has a value, not members.
                return !(value is ICorDebugGenericValue raw && Primitive(raw, TypeOf(instance)) != null);
            }
            catch (Exception error) when (error is COMException || error is InvalidCastException)
            {
                return false;
            }
        }

        private Variable Describe(string name, ICorDebugValue value)
        {
            var variable = new Variable { Name = name };
            try
            {
                variable.Value = Format(value, out var type, 0);
                variable.Type = type;
                if (HasMembers(value))
                {
                    lock (gate)
                    {
                        variable.Reference = nextTold++;
                        told[variable.Reference] = value;
                    }
                }
            }
            catch (Exception error) when (error is COMException || error is InvalidCastException)
            {
                variable.Value = "<" + error.Message + ">";
            }
            return variable;
        }

        private string TypeOf(ICorDebugObjectValue value)
        {
            try
            {
                value.GetClass(out var type);
                type.GetModule(out var module);
                type.GetToken(out var token);
                return InfoOf(module)?.TypeName(token) ?? "object";
            }
            catch (COMException)
            {
                return "object";
            }
        }

        private string Format(ICorDebugValue value, out string type, int depth)
        {
            type = "";
            if (value == null || depth > 4)
                return "?";
            if (value is ICorDebugReferenceValue reference)
            {
                if (reference.IsNull(out var isNull) == 0 && isNull != 0)
                {
                    type = "object";
                    return "null";
                }
                if (reference.Dereference(out var target) != 0 || target == null)
                    return "<값을 읽을 수 없음>";
                return Format(target, out type, depth + 1);
            }
            if (value is ICorDebugStringValue text)
            {
                type = "string";
                text.GetLength(out var length);
                var buffer = new char[length + 1];
                text.GetString((uint)buffer.Length, out _, buffer);
                var shown = new string(buffer, 0, (int)Math.Min(length, 1000));
                return "\"" + shown + (length > 1000 ? "…" : "") + "\"";
            }
            if (value is ICorDebugBoxValue box)
            {
                box.GetObject(out var inside);
                return Format((ICorDebugValue)inside, out type, depth + 1);
            }
            if (value is ICorDebugArrayValue array)
            {
                array.GetCount(out var count);
                type = "array";
                return "{" + count + "개 요소}";
            }
            value.GetType(out var element);
            if (value is ICorDebugObjectValue instance)
            {
                type = TypeOf(instance);
                var simple = value is ICorDebugGenericValue raw ? Primitive(raw, type) : null;
                return simple ?? "{" + type + "}";
            }
            if (value is ICorDebugGenericValue generic)
            {
                type = ElementName(element);
                return Primitive(generic, type) ?? "?";
            }
            return "?";
        }

        private static string ElementName(int element)
        {
            switch (element)
            {
                case 0x2: return "System.Boolean";
                case 0x3: return "System.Char";
                case 0x4: return "System.SByte";
                case 0x5: return "System.Byte";
                case 0x6: return "System.Int16";
                case 0x7: return "System.UInt16";
                case 0x8: return "System.Int32";
                case 0x9: return "System.UInt32";
                case 0xa: return "System.Int64";
                case 0xb: return "System.UInt64";
                case 0xc: return "System.Single";
                case 0xd: return "System.Double";
                case 0x18: return "System.IntPtr";
                case 0x19: return "System.UIntPtr";
                default: return "";
            }
        }

        private static string Primitive(ICorDebugGenericValue value, string type)
        {
            value.GetSize(out var size);
            if (size == 0 || size > 16)
                return null;
            var memory = Marshal.AllocHGlobal(16);
            try
            {
                value.GetValue(memory);
                switch (type)
                {
                    case "System.Boolean": return Marshal.ReadByte(memory) != 0 ? "true" : "false";
                    case "System.Char": return "'" + (char)Marshal.ReadInt16(memory) + "'";
                    case "System.SByte": return ((sbyte)Marshal.ReadByte(memory)).ToString();
                    case "System.Byte": return Marshal.ReadByte(memory).ToString();
                    case "System.Int16": return Marshal.ReadInt16(memory).ToString();
                    case "System.UInt16": return ((ushort)Marshal.ReadInt16(memory)).ToString();
                    case "System.Int32": return Marshal.ReadInt32(memory).ToString();
                    case "System.UInt32": return ((uint)Marshal.ReadInt32(memory)).ToString();
                    case "System.Int64": return Marshal.ReadInt64(memory).ToString();
                    case "System.UInt64": return ((ulong)Marshal.ReadInt64(memory)).ToString();
                    case "System.Single": return BitConverter.ToSingle(BitConverter.GetBytes(Marshal.ReadInt32(memory)), 0).ToString("R");
                    case "System.Double": return BitConverter.Int64BitsToDouble(Marshal.ReadInt64(memory)).ToString("R");
                    case "System.IntPtr":
                    case "System.UIntPtr":
                        return "0x" + (size == 8 ? Marshal.ReadInt64(memory) : Marshal.ReadInt32(memory)).ToString("X");
                    default: return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(memory);
            }
        }

        // "System.InvalidOperationException: the message", of the exception the thread is throwing.
        private string ExceptionText(ICorDebugThread thread)
        {
            try
            {
                if (thread.GetCurrentException(out var value) != 0 || value == null)
                    return "예외";
                var text = Format(value, out var type, 0);
                if (!(value is ICorDebugReferenceValue reference) || reference.Dereference(out var target) != 0 ||
                    !(target is ICorDebugObjectValue instance))
                    return type.Length > 0 ? type : text;
                ModuleInfo library;
                lock (gate)
                    library = modules.FirstOrDefault(item => item.Path.EndsWith("mscorlib.dll", StringComparison.OrdinalIgnoreCase));
                if (library != null && library.FindField("System.Exception", "_message", out var typeToken, out var fieldToken))
                {
                    library.Module.GetClassFromToken(typeToken, out var exceptionClass);
                    if (instance.GetFieldValue(exceptionClass, fieldToken, out var message) == 0)
                    {
                        var said = Format(message, out _, 0);
                        if (said != "null")
                            return type + ": " + said.Trim('"');
                    }
                }
                return type;
            }
            catch (Exception error) when (error is COMException || error is InvalidCastException)
            {
                return "예외";
            }
        }

        private static uint IdOf(ICorDebugThread thread)
        {
            thread.GetID(out var id);
            return id;
        }

        // ---- events of the runtime. Each leaves the program stopped until Continue.

        void ICorDebugManagedCallback.Breakpoint(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugBreakpoint pBreakpoint) =>
            Stop("breakpoint", IdOf(pThread), null);

        void ICorDebugManagedCallback.StepComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugStepper pStepper, int reason)
        {
            var id = IdOf(pThread);
            running = false;
            // Not at a line of a source file, as in code the compiler added: go on to one.
            var top = StackOf(id, remember: false).FirstOrDefault();
            if (top == null && resteps++ < 30 && StartStep(id, "stepOut"))
            {
                Resume();
                return;
            }
            if (top != null && top.Module.Locate(top.Token, top.Offset, out var point, out _) && point.Hidden && resteps++ < 30 &&
                StartStep(id, lastStepIn ? "stepIn" : "next"))
            {
                Resume();
                return;
            }
            Stop("step", id, null);
        }

        void ICorDebugManagedCallback.Break(ICorDebugAppDomain pAppDomain, ICorDebugThread thread) => Stop("pause", IdOf(thread), null);

        void ICorDebugManagedCallback.Exception(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int unhandled)
        {
            if (unhandled == 0)
            {
                pAppDomain.Continue(0);
                return;
            }
            running = false;
            Stop("exception", IdOf(pThread), ExceptionText(pThread));
        }

        void ICorDebugManagedCallback.EvalComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pEval) => pAppDomain.Continue(0);

        void ICorDebugManagedCallback.EvalException(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, IntPtr pEval) => pAppDomain.Continue(0);

        void ICorDebugManagedCallback.CreateProcess(ICorDebugProcess pProcess)
        {
            process = pProcess;
            pProcess.Continue(0);
        }

        void ICorDebugManagedCallback.ExitProcess(ICorDebugProcess pProcess)
        {
            exited = true;
            running = false;
            gone.Set();
            Exited?.Invoke();
        }

        void ICorDebugManagedCallback.CreateThread(ICorDebugAppDomain pAppDomain, ICorDebugThread thread)
        {
            lock (gate)
                threads.Add(IdOf(thread));
            pAppDomain.Continue(0);
        }

        void ICorDebugManagedCallback.ExitThread(ICorDebugAppDomain pAppDomain, ICorDebugThread thread)
        {
            lock (gate)
                threads.Remove(IdOf(thread));
            pAppDomain.Continue(0);
        }

        void ICorDebugManagedCallback.LoadModule(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule)
        {
            try
            {
                var info = new ModuleInfo(pModule, NameOf(pModule));
                if (info.HasSymbols)
                {
                    // Code with source: not optimized where that can still be chosen, and "my code" for stepping.
                    try { pModule.EnableJITDebugging(1, 0); } catch (COMException) { }
                    (pModule as ICorDebugModule2)?.SetJMCStatus(1, 0, IntPtr.Zero);
                }
                lock (gate)
                {
                    modules.Add(info);
                    if (info.HasSymbols)
                    {
                        foreach (var pair in wanted.ToArray())
                            Bind(info, pair.Key, pair.Value);
                    }
                }
            }
            catch (Exception error) when (error is COMException || error is InvalidCastException)
            {
                Output?.Invoke("FxDebug: " + error.Message + Environment.NewLine);
            }
            pAppDomain.Continue(0);
        }

        void ICorDebugManagedCallback.UnloadModule(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule) => pAppDomain.Continue(0);

        void ICorDebugManagedCallback.LoadClass(ICorDebugAppDomain pAppDomain, ICorDebugClass c) => pAppDomain.Continue(0);

        void ICorDebugManagedCallback.UnloadClass(ICorDebugAppDomain pAppDomain, ICorDebugClass c) => pAppDomain.Continue(0);

        void ICorDebugManagedCallback.DebuggerError(ICorDebugProcess pProcess, int errorHR, uint errorCode)
        {
            Output?.Invoke("FxDebug: 디버거 오류 0x" + errorHR.ToString("X8") + Environment.NewLine);
            pProcess.Continue(0);
        }

        // Debug.WriteLine and Trace of the program.
        void ICorDebugManagedCallback.LogMessage(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int lLevel, IntPtr pLogSwitchName, IntPtr pMessage)
        {
            if (pMessage != IntPtr.Zero)
                Output?.Invoke(Marshal.PtrToStringUni(pMessage));
            pAppDomain.Continue(0);
        }

        void ICorDebugManagedCallback.LogSwitch(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int lLevel, uint ulReason, IntPtr pLogSwitchName, IntPtr pParentName) =>
            pAppDomain.Continue(0);

        void ICorDebugManagedCallback.CreateAppDomain(ICorDebugProcess pProcess, ICorDebugAppDomain pAppDomain)
        {
            pAppDomain.Attach();
            // The program has its console by now; none of its own code has run yet.
            ConsoleHold.WaitJoined(3000);
            pProcess.Continue(0);
        }

        void ICorDebugManagedCallback.ExitAppDomain(ICorDebugProcess pProcess, ICorDebugAppDomain pAppDomain) => pProcess.Continue(0);

        void ICorDebugManagedCallback.LoadAssembly(ICorDebugAppDomain pAppDomain, ICorDebugAssembly pAssembly) => pAppDomain.Continue(0);

        void ICorDebugManagedCallback.UnloadAssembly(ICorDebugAppDomain pAppDomain, ICorDebugAssembly pAssembly) => pAppDomain.Continue(0);

        void ICorDebugManagedCallback.ControlCTrap(ICorDebugProcess pProcess) => pProcess.Continue(0);

        void ICorDebugManagedCallback.NameChange(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread) => process.Continue(0);

        void ICorDebugManagedCallback.UpdateModuleSymbols(ICorDebugAppDomain pAppDomain, ICorDebugModule pModule, IntPtr pSymbolStream) =>
            pAppDomain.Continue(0);

        void ICorDebugManagedCallback.EditAndContinueRemap(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugFunction pFunction, int fAccurate) =>
            pAppDomain.Continue(0);

        void ICorDebugManagedCallback.BreakpointSetError(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugBreakpoint pBreakpoint, uint dwError) =>
            pAppDomain.Continue(0);

        void ICorDebugManagedCallback2.FunctionRemapOpportunity(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugFunction pOldFunction, ICorDebugFunction pNewFunction, uint oldILOffset) =>
            pAppDomain.Continue(0);

        void ICorDebugManagedCallback2.CreateConnection(ICorDebugProcess pProcess, uint dwConnectionId, IntPtr pConnName) => pProcess.Continue(0);

        void ICorDebugManagedCallback2.ChangeConnection(ICorDebugProcess pProcess, uint dwConnectionId) => pProcess.Continue(0);

        void ICorDebugManagedCallback2.DestroyConnection(ICorDebugProcess pProcess, uint dwConnectionId) => pProcess.Continue(0);

        // The unhandled exception is reported by the other Exception event; this one only goes on.
        void ICorDebugManagedCallback2.Exception(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugFrame pFrame, uint nOffset, int dwEventType, uint dwFlags) =>
            pAppDomain.Continue(0);

        void ICorDebugManagedCallback2.ExceptionUnwind(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, int dwEventType, uint dwFlags) =>
            pAppDomain.Continue(0);

        void ICorDebugManagedCallback2.FunctionRemapComplete(ICorDebugAppDomain pAppDomain, ICorDebugThread pThread, ICorDebugFunction pFunction) =>
            pAppDomain.Continue(0);

        void ICorDebugManagedCallback2.MDANotification(ICorDebugController pController, ICorDebugThread pThread, IntPtr pMDA) =>
            pController.Continue(0);
    }
}
