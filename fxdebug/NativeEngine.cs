using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace FxDebug
{
    // The debugger of a native program, as a C++ project makes: runs it under the debugger engine
    // of Windows (dbgeng.dll, what WinDbg and cdb are made of). The engine is driven by its own
    // commands (bu, g, p, t, gu, kn, dx) and what they print is read; only starting the program,
    // waiting for it and interrupting it are calls. Everything but the interrupt has to happen on
    // the thread that made the engine, so one thread owns it: while the program runs it waits for
    // the next event, and while the program is stopped it does the work that is handed to it.
    internal sealed class NativeEngine : IDebugEngine
    {
        // Places in the tables of functions of the interfaces, as dbgeng.h declares them.
        private const int ClientSetEventCallbacks = 46, ClientSetOutputCallbacksWide = 74, ClientCreateProcess2Wide = 82;
        private const int ControlSetInterrupt = 4, ControlWaitForEvent = 93, ControlExecuteWide = 133;
        private const uint OutputDebuggee = 0x80, OutputDebuggeePrompt = 0x100;
        private const uint EventBreakpoint = 1, EventException = 2, EventCreateProcess = 0x10, EventExitProcess = 0x20;
        private const uint BreakInstruction = 0x80000003, WowBreakInstruction = 0x4000001F;
        private const int StatusNoChange = 0, StatusBreak = 6;

        public event Action<string, uint, string> Stopped;
        public event Action Exited;
        public event Action<string> Output;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DebugCreateFunction(ref Guid id, out IntPtr created);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetCallbacksFunction(IntPtr self, IntPtr callbacks);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateProcessFunction(IntPtr self, ulong server, IntPtr commandLine, ref CreateOptions options, uint size,
            [MarshalAs(UnmanagedType.LPWStr)] string directory, IntPtr environment);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetInterruptFunction(IntPtr self, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int WaitForEventFunction(IntPtr self, uint flags, uint timeout);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ExecuteFunction(IntPtr self, uint outputControl, [MarshalAs(UnmanagedType.LPWStr)] string command, uint flags);

        [StructLayout(LayoutKind.Sequential)]
        private struct CreateOptions
        {
            public uint CreateFlags, EngineCreateFlags, VerifierFlags, Reserved;
        }

        [ComImport, Guid("4c7fd663-c394-4e26-8ef1-34ad5ed3764c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDebugOutputCallbacksWide
        {
            [PreserveSig] int Output(uint mask, [MarshalAs(UnmanagedType.LPWStr)] string text);
        }

        [ComImport, Guid("337be28b-5036-4d72-b6bf-c45fbb9f2eaa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDebugEventCallbacks
        {
            [PreserveSig] int GetInterestMask(out uint mask);
            [PreserveSig] int Breakpoint(IntPtr breakpoint);
            [PreserveSig] int Exception(IntPtr record, uint firstChance);
            [PreserveSig] int CreateThread(ulong handle, ulong dataOffset, ulong startOffset);
            [PreserveSig] int ExitThread(uint exitCode);
            [PreserveSig] int CreateProcess(ulong imageFileHandle, ulong handle, ulong baseOffset, uint moduleSize, IntPtr moduleName,
                IntPtr imageName, uint checkSum, uint timeDateStamp, ulong initialThreadHandle, ulong threadDataOffset, ulong startOffset);
            [PreserveSig] int ExitProcess(uint exitCode);
            [PreserveSig] int LoadModule(ulong imageFileHandle, ulong baseOffset, uint moduleSize, IntPtr moduleName, IntPtr imageName,
                uint checkSum, uint timeDateStamp);
            [PreserveSig] int UnloadModule(IntPtr imageBaseName, ulong baseOffset);
            [PreserveSig] int SystemError(uint error, uint level);
            [PreserveSig] int SessionStatus(uint status);
            [PreserveSig] int ChangeDebuggeeState(uint flags, ulong argument);
            [PreserveSig] int ChangeEngineState(uint flags, ulong argument);
            [PreserveSig] int ChangeSymbolState(uint flags, ulong argument);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string file, IntPtr reserved, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        // What the engine tells while it waits: the last event that matters and what it said of it.
        private sealed class Callbacks : IDebugOutputCallbacksWide, IDebugEventCallbacks
        {
            private readonly NativeEngine owner;
            public uint Event, Code, ExitCode;
            public bool FirstChance;

            public Callbacks(NativeEngine owner) => this.owner = owner;

            public int Output(uint mask, string text)
            {
                if ((mask & (OutputDebuggee | OutputDebuggeePrompt)) != 0)
                    owner.Output?.Invoke(text);
                else
                    owner.printed?.Append(text);
                return 0;
            }

            public int GetInterestMask(out uint mask)
            {
                mask = EventBreakpoint | EventException | EventCreateProcess | EventExitProcess;
                return 0;
            }

            public int Breakpoint(IntPtr breakpoint)
            {
                Event = EventBreakpoint;
                return StatusBreak;
            }

            public int Exception(IntPtr record, uint firstChance)
            {
                Event = EventException;
                Code = (uint)Marshal.ReadInt32(record);
                FirstChance = firstChance != 0;
                // Whether the program stops for it is left to the engine: it does for an access
                // violation, and for a C++ exception only when nothing catches it.
                return StatusNoChange;
            }

            public int ExitProcess(uint exitCode)
            {
                Event = EventExitProcess;
                ExitCode = exitCode;
                return StatusNoChange;
            }

            public int CreateThread(ulong handle, ulong dataOffset, ulong startOffset) => StatusNoChange;
            public int ExitThread(uint exitCode) => StatusNoChange;
            // Stops the program as soon as there is one, before any of its code runs: that is where
            // the breakpoints are placed.
            public int CreateProcess(ulong imageFileHandle, ulong handle, ulong baseOffset, uint moduleSize, IntPtr moduleName,
                IntPtr imageName, uint checkSum, uint timeDateStamp, ulong initialThreadHandle, ulong threadDataOffset, ulong startOffset) =>
                StatusBreak;
            public int LoadModule(ulong imageFileHandle, ulong baseOffset, uint moduleSize, IntPtr moduleName, IntPtr imageName,
                uint checkSum, uint timeDateStamp) => StatusNoChange;
            public int UnloadModule(IntPtr imageBaseName, ulong baseOffset) => StatusNoChange;
            public int SystemError(uint error, uint level) => StatusNoChange;
            public int SessionStatus(uint status) => 0;
            public int ChangeDebuggeeState(uint flags, ulong argument) => 0;
            public int ChangeEngineState(uint flags, ulong argument) => 0;
            public int ChangeSymbolState(uint flags, ulong argument) => 0;
        }

        private sealed class Work
        {
            public Action Run;
            public bool Query;
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim();
        }

        private static readonly Regex ThreadLine = new Regex(@"^([.#]?)\s*(\d+)\s+Id: ([0-9a-fA-F]+)\.([0-9a-fA-F]+)", RegexOptions.Multiline);
        private static readonly Regex FrameLine = new Regex(@"^([0-9a-fA-F]{2,4}) \S+ \S+\s+(.*?)(?:\s\[(.+) @ (\d+)\])?\s*$");
        private static readonly Regex ValueLine = new Regex(@"^( +)(.+?)(?:\s+: (.*?))?\s*\[Type: (.*)\]\s*$");
        private static readonly Regex PlainValueLine = new Regex(@"^( +)(\S+)\s+: (.*?)\s*$");
        private static readonly Regex Real = new Regex(@"^-?\d+\.\d+$");

        private readonly object gate = new object();
        private readonly List<Work> queue = new List<Work>();
        private readonly Dictionary<string, int[]> wanted = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<int>> placed = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, (int Thread, int Frame)> entries = new Dictionary<int, (int, int)>();
        // The values told with a Reference: where each is looked at, and the expression that is it.
        private readonly Dictionary<int, (int Thread, int Frame, string Expression, string Type)> told =
            new Dictionary<int, (int, int, string, string)>();
        private int nextTold = Watched.FirstReference;
        private Callbacks callbacks;
        private IntPtr control;
        private SetInterruptFunction setInterrupt;
        private WaitForEventFunction waitForEvent;
        private ExecuteFunction execute;
        private StringBuilder printed;
        private Thread thread;
        private bool launched, running, started, finished, interruptForWork, pauseRequested, stepping, killRequested, exitedRaised;
        private string programPath;
        private bool entryPending;
        private int processId, nextBreakpoint = 1, nextEntry = 1, stepsOut;
        // Of a step into: it goes on by itself through the code without source that lies between
        // the call and the function, and after such code has been left, with what is left of the line.
        private bool steppingIn;
        private int stepsOn;
        // Where the program is again once the code without source has been left.
        private string leftTo;
        private uint[] threads = new uint[0];

        public uint[] Threads => threads;

        private static T Method<T>(IntPtr instance, int slot) where T : class =>
            (T)(object)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size), typeof(T));

        // The engine of the Debugging Tools for Windows when they are installed: it comes with the
        // visualizers of the standard library, so a std::string shows its text. Else that of Windows.
        private static IntPtr LoadEngine()
        {
            var kits = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Windows Kits", "10",
                "Debuggers", IntPtr.Size == 8 ? "x64" : "x86", "dbgeng.dll");
            var module = File.Exists(kits) ? LoadLibraryEx(kits, IntPtr.Zero, 8 /* LOAD_WITH_ALTERED_SEARCH_PATH */) : IntPtr.Zero;
            if (module == IntPtr.Zero)
                module = LoadLibraryEx("dbgeng.dll", IntPtr.Zero, 0);
            if (module == IntPtr.Zero)
                throw new InvalidOperationException("dbgeng.dll을 불러오지 못했습니다.");
            return module;
        }

        private static string Quote(string argument)
        {
            if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
                return argument;
            var text = new StringBuilder("\"");
            var slashes = 0;
            foreach (var character in argument)
            {
                if (character == '\\')
                    slashes++;
                else
                {
                    if (character == '"')
                        text.Append('\\', slashes + 1);
                    slashes = 0;
                }
                text.Append(character);
            }
            return text.Append('\\', slashes).Append('"').ToString();
        }

        public void Launch(string program, IEnumerable<string> arguments, string directory, IDictionary<string, string> environment)
        {
            // The program inherits the environment of this process.
            foreach (var pair in environment)
                Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            programPath = program;
            var commandLine = string.Join(" ", new[] { program }.Concat(arguments).Select(Quote));
            Exception failure = null;
            var ready = new ManualResetEventSlim();
            thread = new Thread(() =>
            {
                try
                {
                    Create(commandLine, string.IsNullOrEmpty(directory) ? Path.GetDirectoryName(program) : directory);
                }
                catch (Exception error)
                {
                    failure = error;
                    ready.Set();
                    return;
                }
                lock (gate)
                {
                    launched = true;
                    running = true;
                }
                ready.Set();
                try
                {
                    Loop();
                }
                catch (Exception error)
                {
                    Output?.Invoke("디버거 오류: " + error.Message + "\n");
                }
                Finish();
            }) { IsBackground = true, Name = "dbgeng" };
            thread.Start();
            ready.Wait();
            if (failure != null)
                throw failure;
        }

        private void Create(string commandLine, string directory)
        {
            var create = (DebugCreateFunction)Marshal.GetDelegateForFunctionPointer(GetProcAddress(LoadEngine(), "DebugCreate"),
                typeof(DebugCreateFunction));
            var clientId = new Guid("e3acb9d7-7ec2-4f0c-a0da-e81e0cbbe628");
            Marshal.ThrowExceptionForHR(create(ref clientId, out var client));
            var controlId = new Guid("94e60ce9-9b41-4b19-9fc0-6d9eb35272b3");
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(client, ref controlId, out control));
            setInterrupt = Method<SetInterruptFunction>(control, ControlSetInterrupt);
            waitForEvent = Method<WaitForEventFunction>(control, ControlWaitForEvent);
            execute = Method<ExecuteFunction>(control, ControlExecuteWide);

            callbacks = new Callbacks(this);
            Marshal.ThrowExceptionForHR(Method<SetCallbacksFunction>(client, ClientSetOutputCallbacksWide)(client,
                Marshal.GetComInterfaceForObject(callbacks, typeof(IDebugOutputCallbacksWide))));
            Marshal.ThrowExceptionForHR(Method<SetCallbacksFunction>(client, ClientSetEventCallbacks)(client,
                Marshal.GetComInterfaceForObject(callbacks, typeof(IDebugEventCallbacks))));

            // Only this process, not what it starts; and a console of its own, since this one has none.
            var options = new CreateOptions { CreateFlags = 0x2 /* DEBUG_ONLY_THIS_PROCESS */ | 0x10 /* CREATE_NEW_CONSOLE */ };
            var text = Marshal.StringToHGlobalUni(commandLine);
            try
            {
                var result = Method<CreateProcessFunction>(client, ClientCreateProcess2Wide)(client, 0, text, ref options,
                    (uint)Marshal.SizeOf(typeof(CreateOptions)), directory, IntPtr.Zero);
                if (result != 0)
                    throw new InvalidOperationException(new System.ComponentModel.Win32Exception(result & 0xFFFF).Message + " (" + commandLine + ")");
            }
            finally
            {
                Marshal.FreeHGlobal(text);
            }
        }

        // Has the engine do a command and gives what it printed.
        private string Run(string command)
        {
            printed = new StringBuilder();
            try
            {
                var result = execute(control, 0 /* this client */, command, 2 /* not logged */);
                if (Trace)
                    Console.Error.WriteLine("> " + command + " : 0x" + result.ToString("X") + "\n" + printed);
                return printed.ToString();
            }
            finally
            {
                printed = null;
            }
        }

        private static readonly bool Trace = Environment.GetEnvironmentVariable("FXDEBUG_TRACE") == "1";

        private void Loop()
        {
            while (true)
            {
                bool wait;
                lock (gate)
                    wait = running;
                if (wait)
                {
                    callbacks.Event = 0;
                    var result = waitForEvent(control, 0, 0xFFFFFFFF);
                    if (Trace)
                        Console.Error.WriteLine("wait: 0x" + result.ToString("X") + " event " + callbacks.Event + " code 0x" + callbacks.Code.ToString("X"));
                    lock (gate)
                    {
                        running = false;
                        if (result != 0 || callbacks.Event == EventExitProcess)
                            finished = true;
                    }
                    if (finished)
                        return;
                    Arrived();
                    continue;
                }

                Work work = null;
                lock (gate)
                {
                    while (queue.Count == 0 && !interruptForWork)
                        Monitor.Wait(gate);
                    if (queue.Count > 0)
                    {
                        work = queue[0];
                        queue.RemoveAt(0);
                    }
                    else
                        interruptForWork = false;
                }
                if (work is null)
                {
                    // The program was only interrupted for the work, which is done: on it goes.
                    Resume("g");
                    continue;
                }
                try
                {
                    work.Run();
                }
                finally
                {
                    work.Done.Set();
                }
            }
        }

        // The program stopped: where it first can be debugged, at a breakpoint, after a step, for an
        // exception, or because it was interrupted.
        private void Arrived()
        {
            var breakIn = callbacks.Event == EventException && (callbacks.Code == BreakInstruction || callbacks.Code == WowBreakInstruction);
            if (!started)
            {
                // The program has just been made and none of its code has run.
                started = true;
                Run(".lines -e");
                Run("l+t");
                var process = Regex.Match(Run("|"), @"id:\s*([0-9a-fA-F]+)");
                if (process.Success)
                    processId = int.Parse(process.Groups[1].Value, NumberStyles.HexNumber);
                // The window of a console program stays after the program has ended.
                // It can be joined once the program has its console, which it has not yet: the
                // program is stopped once more where its own code begins, by a breakpoint of number 0.
                ConsoleHold.Start(processId, programPath);
                if (ConsoleHold.Active)
                {
                    Run("bp0 @$exentry");
                    entryPending = true;
                }
                string[] files;
                lock (gate)
                    files = wanted.Keys.ToArray();
                foreach (var file in files)
                    Place(file);
                if (killRequested)
                    Kill();
                Resume("g");
                return;
            }

            if (entryPending && callbacks.Event == EventBreakpoint && Run("? @$ip - @$exentry").Contains("Evaluate expression: 0 ="))
            {
                entryPending = false;
                Run("bc0");
                ConsoleHold.WaitJoined(3000);
                Resume("g");
                return;
            }

            bool forWork, forPause;
            lock (gate)
            {
                forPause = breakIn && pauseRequested;
                forWork = breakIn && !forPause && interruptForWork;
                if (forPause)
                    pauseRequested = false;
            }
            if (forWork)
                return;          // the loop does the work and lets the program go on
            lock (gate)
                interruptForWork = false;

            var wasStepping = stepping;
            stepping = false;
            var current = ReadThreads(forPause);
            var cameBack = leftTo;
            leftTo = null;
            if (callbacks.Event == 0 && wasStepping && TopWithoutSource() is string top)
            {
                if (steppingIn && stepsOn < 16 && top.Contains("!ILT+"))
                {
                    // With incremental linking, as in a Debug build, a call goes to a jump to the
                    // function, which has no line: one more step is the function itself.
                    stepsOn++;
                    stepping = true;
                    Resume("t");
                    return;
                }
                if (stepsOut < 4)
                {
                    // A step ended in code without source, as that of the runtime library: out of it.
                    stepsOut++;
                    stepping = true;
                    if (steppingIn)
                        leftTo = Address("@$ra");
                    Resume("gu");
                    return;
                }
            }
            // Out of it, in the middle of the line that called it: the step into goes on, as the
            // line may call more. Not when the program stopped elsewhere, as at a breakpoint in
            // code of its own that was called from there.
            if (wasStepping && steppingIn && cameBack != null && stepsOn < 16 && !forPause &&
                callbacks.Event != EventException && Address("@$ip") == cameBack)
            {
                stepsOn++;
                stepping = true;
                Resume("t");
                return;
            }
            stepsOut = 0;
            stepsOn = 0;
            if (forPause)
                Stopped?.Invoke("pause", current, null);
            else if (callbacks.Event == EventBreakpoint || breakIn)
                Stopped?.Invoke("breakpoint", current, null);
            else if (callbacks.Event == EventException)
                Stopped?.Invoke("exception", current, Describe(callbacks.Code, callbacks.FirstChance));
            else
                Stopped?.Invoke("step", current, null);
        }

        private static string Describe(uint code, bool firstChance)
        {
            string name;
            switch (code)
            {
                case 0xC0000005: name = "액세스 위반 (Access violation)"; break;
                case 0xC0000094: name = "0으로 나누기 (Integer divide by zero)"; break;
                case 0xC00000FD: name = "스택 오버플로 (Stack overflow)"; break;
                case 0xC000001D: name = "잘못된 명령 (Illegal instruction)"; break;
                case 0xC0000409: name = "스택 버퍼 오버런 또는 fail fast"; break;
                case 0xC0000374: name = "힙 손상 (Heap corruption)"; break;
                case 0xE06D7363: name = "처리되지 않은 C++ 예외"; break;
                case 0xC0000420: name = "Assertion failure"; break;
                default: name = "예외"; break;
            }
            return name + " · 코드 0x" + code.ToString("X8") + (firstChance ? "" : " · 두 번째 기회");
        }

        // The threads of the program; gives the one the event is of, or after an interrupt the
        // first, since the interrupt itself happens in a thread made for it.
        private uint ReadThreads(bool first)
        {
            var listed = new List<uint>();
            uint current = 1;
            foreach (Match line in ThreadLine.Matches(Run("~")))
            {
                var id = uint.Parse(line.Groups[2].Value) + 1;
                listed.Add(id);
                if (line.Groups[1].Value.Length > 0 && !first)
                    current = id;
            }
            if (listed.Count == 0)
                listed.Add(1);
            if (first)
            {
                current = listed[0];
                Run("~" + (current - 1) + "s");
            }
            threads = listed.ToArray();
            return current;
        }

        // The name of the innermost frame when it has no source; null when it has. Lines of a file
        // that is not on this computer, as those of the runtime library, are no source either.
        private string TopWithoutSource()
        {
            foreach (var line in Run("kn 1").Split('\n'))
            {
                var frame = FrameLine.Match(line.Replace("(Inline Function)", "(Inline)").TrimEnd('\r'));
                if (frame.Success)
                    return frame.Groups[3].Success && SourceExists(frame.Groups[3].Value) ? null : frame.Groups[2].Value;
            }
            return null;
        }

        private readonly Dictionary<string, bool> sourceFiles = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private bool SourceExists(string file)
        {
            if (!sourceFiles.TryGetValue(file, out var exists))
            {
                try
                {
                    exists = File.Exists(file);
                }
                catch (Exception error) when (error is ArgumentException || error is NotSupportedException)
                {
                    exists = false;
                }
                sourceFiles[file] = exists;
            }
            return exists;
        }

        // The value of an expression that is an address, in hexadecimal; null when it has none.
        private string Address(string expression)
        {
            var value = Regex.Match(Run("? " + expression), @"=\s*([0-9a-fA-F`]+)");
            return value.Success ? value.Groups[1].Value.Replace("`", "").TrimStart('0') : null;
        }

        private void Resume(string command)
        {
            lock (gate)
            {
                entries.Clear();
                told.Clear();
                // What was asked about the stop that ends here has no answer any more.
                foreach (var work in queue.Where(work => work.Query).ToList())
                {
                    queue.Remove(work);
                    work.Done.Set();
                }
                running = true;
            }
            Run(command);
        }

        private void Place(string file)
        {
            int[] lines;
            lock (gate)
                wanted.TryGetValue(file, out lines);
            if (placed.TryGetValue(file, out var old))
            {
                foreach (var id in old)
                    Run("bc " + id);
            }
            var ids = placed[file] = new List<int>();
            foreach (var line in lines ?? new int[0])
            {
                // Unresolved, so it also holds in a DLL that is loaded later.
                var id = nextBreakpoint++;
                Run("bu" + id + " `" + file + ":" + line + "`");
                ids.Add(id);
            }
        }

        private void Kill()
        {
            try
            {
                if (processId != 0)
                    Process.GetProcessById(processId).Kill();
            }
            catch (Exception error) when (error is ArgumentException || error is InvalidOperationException ||
                                          error is System.ComponentModel.Win32Exception)
            {
                // Gone already.
            }
        }

        private void Finish()
        {
            lock (gate)
            {
                finished = true;
                running = false;
                foreach (var work in queue)
                    work.Done.Set();
                queue.Clear();
                if (exitedRaised)
                    return;
                exitedRaised = true;
            }
            if (callbacks != null && callbacks.Event == EventExitProcess)
                Output?.Invoke("프로그램이 끝났습니다. 종료 코드 " + unchecked((int)callbacks.ExitCode) + " (0x" + callbacks.ExitCode.ToString("X") + ")\n");
            Exited?.Invoke();
        }

        // Hands work to the thread of the engine. While the program runs it is interrupted for it.
        private Work Post(Action run, bool query)
        {
            var work = new Work { Run = run, Query = query };
            lock (gate)
            {
                if (finished || !launched || query && running)
                {
                    work.Done.Set();
                    return work;
                }
                queue.Add(work);
                if (running && started && !interruptForWork && !pauseRequested)
                {
                    interruptForWork = true;
                    setInterrupt(control, 0);
                }
                Monitor.PulseAll(gate);
            }
            return work;
        }

        public void SetBreakpoints(string file, int[] lines)
        {
            lock (gate)
                wanted[file] = lines;
            // Before the program is started they are placed when it first stops.
            Post(() => Place(file), query: false);
        }

        public void Continue() => Post(() =>
        {
            lock (gate)
                interruptForWork = false;
            Resume("g");
        }, query: true);

        public void Step(string kind) => Post(() =>
        {
            lock (gate)
                interruptForWork = false;
            stepping = true;
            stepsOut = 0;
            stepsOn = 0;
            steppingIn = kind == "stepIn";
            leftTo = null;
            Resume(kind == "stepIn" ? "t" : kind == "stepOut" ? "gu" : "p");
        }, query: true);

        public void Pause()
        {
            lock (gate)
            {
                if (!running || !started || finished)
                    return;
                pauseRequested = true;
                setInterrupt(control, 0);
            }
        }

        public void Terminate()
        {
            lock (gate)
            {
                if (finished || !launched)
                    return;
                killRequested = true;
            }
            ConsoleHold.Stop();
            Kill();
        }

        public List<StackEntry> StackOf(uint threadId)
        {
            var result = new List<StackEntry>();
            Post(() =>
            {
                Run("~" + (threadId - 1) + "s");
                foreach (var line in Run("kn 50").Split('\n'))
                {
                    var frame = FrameLine.Match(line.Replace("(Inline Function)", "(Inline)").TrimEnd('\r'));
                    if (!frame.Success)
                        continue;
                    var name = frame.Groups[2].Value.Trim();
                    var offset = name.LastIndexOf("+0x", StringComparison.Ordinal);
                    if (offset > 0)
                        name = name.Substring(0, offset);
                    var entry = new StackEntry
                    {
                        Id = nextEntry++, Name = name, File = frame.Groups[3].Success ? frame.Groups[3].Value : "",
                        Line = frame.Groups[4].Success ? int.Parse(frame.Groups[4].Value) : 0
                    };
                    lock (gate)
                        entries[entry.Id] = ((int)threadId - 1, int.Parse(frame.Groups[1].Value, NumberStyles.HexNumber));
                    result.Add(entry);
                }
                // The first time the symbols of the system libraries may have to be fetched.
            }, query: true).Done.Wait(60000);
            return result;
        }

        public List<Variable> VariablesOf(int entryId)
        {
            var result = new List<Variable>();
            Post(() =>
            {
                (int Thread, int Frame) entry;
                lock (gate)
                {
                    if (!entries.TryGetValue(entryId, out entry))
                        return;
                }
                Run("~" + entry.Thread + "s");
                Run(".frame 0n" + entry.Frame);
                Read(Run("dx -r2 @$curframe.Parameters"), result);
                Read(Run("dx -r2 @$curframe.LocalVariables"), result);
                if (result.Count == 0)
                    ReadPlain(Run("dv /t"), result);
                foreach (var variable in result)
                    Tell(variable, entry, variable.Name);
            }, query: true).Done.Wait(20000);
            return result;
        }

        // A variable Read found members of is given its Reference.
        private void Tell(Variable variable, (int Thread, int Frame) entry, string expression)
        {
            if (variable.Reference == 0)
                return;
            lock (gate)
            {
                variable.Reference = nextTold++;
                told[variable.Reference] = (entry.Thread, entry.Frame, expression, variable.Type);
            }
        }

        public List<Variable> ChildrenOf(int reference)
        {
            var result = new List<Variable>();
            Post(() =>
            {
                (int Thread, int Frame, string Expression, string Type) owner;
                lock (gate)
                {
                    if (!told.TryGetValue(reference, out owner))
                        return;
                }
                Run("~" + owner.Thread + "s");
                Run(".frame 0n" + owner.Frame);
                // The first line is the value itself, at the left edge, which Read passes over.
                Read(Run("dx -r2 (" + owner.Expression + ")"), result);
                result.RemoveAll(variable => variable.Name.StartsWith("[<", StringComparison.Ordinal));
                var pointer = owner.Type.TrimEnd().EndsWith("*", StringComparison.Ordinal);
                foreach (var variable in result)
                {
                    // [+0x008] width_: the place in the class is of no interest.
                    variable.Name = Regex.Replace(variable.Name, @"^\[\+0x[0-9a-fA-F]+\]\s*", "");
                    var expression = variable.Name.StartsWith("[", StringComparison.Ordinal)
                        ? "(" + owner.Expression + ")" + variable.Name
                        : "(" + owner.Expression + ")" + (pointer ? "->" : ".") + variable.Name;
                    Tell(variable, (owner.Thread, owner.Frame), expression);
                }
            }, query: true).Done.Wait(20000);
            return result;
        }

        // The value is a C++ expression, as the variable is: "5", "x + 1", "0x10", "true".
        public Variable SetValue(int container, string name, string value)
        {
            Variable found = null;
            var text = (value ?? "").Trim();
            if (text.Length == 0 || text.IndexOfAny(new[] { '\r', '\n', ';' }) >= 0)
                return Watched.Failed(name, "쓸 수 없는 값입니다");
            Post(() =>
            {
                (int Thread, int Frame) entry;
                string target;
                lock (gate)
                {
                    if (container >= Watched.FirstReference)
                    {
                        if (!told.TryGetValue(container, out var owner))
                            return;
                        entry = (owner.Thread, owner.Frame);
                        target = name.StartsWith("[", StringComparison.Ordinal) ? "(" + owner.Expression + ")" + name
                            : "(" + owner.Expression + ")" + (owner.Type.TrimEnd().EndsWith("*", StringComparison.Ordinal) ? "->" : ".") + name;
                    }
                    else if (entries.TryGetValue(container, out entry))
                        target = name;
                    else
                        return;
                }
                Run("~" + entry.Thread + "s");
                Run(".frame 0n" + entry.Frame);
                var before = Look(entry, target, name).Value;
                // dx knows the containers of the library and true and false; "??" is the plain C++ of the debugger.
                var answer = Run("dx (" + target + ") = (" + text + ")").Trim();
                if (answer.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                {
                    var plain = Regex.Replace(Regex.Replace(text, @"\btrue\b", "1"), @"\bfalse\b", "0");
                    var second = Run("?? (" + target + ") = (" + plain + ")").Trim();
                    if (!Regex.IsMatch(second, @"error|Couldn't|cannot|Bad |Syntax|Memory access|Typecast|not found", RegexOptions.IgnoreCase))
                        answer = second;
                }
                var failed = Regex.IsMatch(answer, @"^Error|Couldn't|cannot|Bad |Syntax|Memory access|Typecast|not found", RegexOptions.IgnoreCase);
                found = failed ? Watched.Failed(name, answer.Split('\n')[0].Trim()) : Look(entry, target, name);
                // An element a visualizer shows, as of a std::vector, is a copy: writing to it changes nothing.
                if (!failed && found.Value == before && text != before)
                    found = Watched.Failed(name, "값이 바뀌지 않았습니다. 디버거가 만들어 보여 주는 항목(컨테이너의 요소 등)은 바꿀 수 없습니다");
            }, query: true).Done.Wait(20000);
            return found ?? Watched.Failed(name, "프로그램이 실행 중입니다");
        }

        public Variable Evaluate(int entryId, string expression)
        {
            Variable found = null;
            var text = (expression ?? "").Trim();
            if (text.Length == 0 || text.IndexOfAny(new[] { '\r', '\n', ';' }) >= 0)
                return Watched.Failed(expression, "볼 수 없는 식입니다");
            Post(() =>
            {
                (int Thread, int Frame) entry;
                lock (gate)
                {
                    if (!entries.TryGetValue(entryId, out entry))
                        return;
                }
                Run("~" + entry.Thread + "s");
                Run(".frame 0n" + entry.Frame);
                found = Look(entry, text, expression);
            }, query: true).Done.Wait(20000);
            return found ?? Watched.Failed(expression, "프로그램이 실행 중입니다");
        }

        // The value of the expression in the frame that is chosen, under the name given.
        private Variable Look((int Thread, int Frame) entry, string text, string expression)
        {
            Variable found;
            {
                var output = Run("dx -r2 (" + text + ")");
                // Moved in by one step, the value itself is the one Read takes for the owner of the rest.
                var result = new List<Variable>();
                Read(string.Join("\n", output.Split('\n').Select(line => "    " + line)), result);
                var failed = output.TrimStart().StartsWith("Error", StringComparison.OrdinalIgnoreCase);
                // "(a + b) : 3": a value without a type, of an expression with blanks in it.
                if (result.Count == 0 && !failed && output.Split('\n')[0] is var first && first.IndexOf(" : ", StringComparison.Ordinal) is var colon && colon > 0)
                    result.Add(new Variable { Value = Tidy(first.Substring(colon + 3).Trim()) });
                if (result.Count > 0 && !failed)
                {
                    found = result[0];
                    found.Name = expression;
                    Tell(found, entry, text);
                }
                else
                    found = Watched.Failed(expression, output.Trim().Split('\n')[0].Trim() is var said && said.Length > 0 ? said : "값을 알 수 없습니다");
            }
            return found;
        }

        // 2.500000 is 2.5, and what a visualizer says in hexadecimal, as { size=0x2 }, is said in decimal.
        private static string Tidy(string value)
        {
            if (Real.IsMatch(value))
                return value.TrimEnd('0').TrimEnd('.') is var cut && cut.Contains(".") ? cut : cut + ".0";
            return value.StartsWith("{", StringComparison.Ordinal)
                ? Regex.Replace(value, @"\b0x([0-9a-fA-F]{1,15})\b", match => long.Parse(match.Groups[1].Value, NumberStyles.HexNumber).ToString())
                : value;
        }

        // What dx prints of the variables of a frame: each with its type and, when it has one, its
        // value; below a class without a value of its own stand its members, which make its value.
        private static void Read(string text, List<Variable> result)
        {
            Variable owner = null;
            var members = new List<string>();
            var top = -1;
            void Close()
            {
                if (owner != null && owner.Value.Length == 0)
                    owner.Value = members.Count == 0 ? "{…}" : "{" + string.Join(", ", members.Take(12)) + (members.Count > 12 ? ", …" : "") + "}";
                owner = null;
                members.Clear();
            }
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                var match = ValueLine.Match(line);
                string name, value, type;
                int indent;
                if (match.Success)
                {
                    indent = match.Groups[1].Length;
                    name = match.Groups[2].Value.Trim();
                    value = match.Groups[3].Success ? match.Groups[3].Value : "";
                    type = match.Groups[4].Value;
                }
                else if (PlainValueLine.Match(line) is var plain && plain.Success)
                {
                    indent = plain.Groups[1].Length;
                    name = plain.Groups[2].Value;
                    value = plain.Groups[3].Value;
                    type = "";
                }
                else
                    continue;
                if (top < 0)
                    top = indent;
                if (indent <= top)
                {
                    Close();
                    owner = new Variable { Name = name, Value = Tidy(value), Type = type };
                    result.Add(owner);
                }
                else if (owner != null && indent <= top + 4 && !name.StartsWith("[<", StringComparison.Ordinal))
                {
                    // It has members: the one who called gives it the number they are asked for by.
                    owner.Reference = -1;
                    // [+0x008] width_: the place in the class is of no interest.
                    var member = Regex.Replace(name, @"^\[\+0x[0-9a-fA-F]+\]\s*", "");
                    members.Add(value.Length > 0 ? member + "=" + Tidy(value) : member + "={…}");
                }
            }
            Close();
        }

        // What dv /t prints: "int count = 0n2".
        private static void ReadPlain(string text, List<Variable> result)
        {
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                var equals = line.IndexOf(" = ", StringComparison.Ordinal);
                var space = equals > 0 ? line.LastIndexOf(' ', equals - 1) : -1;
                if (space <= 0)
                    continue;
                result.Add(new Variable
                {
                    Name = line.Substring(space + 1, equals - space - 1), Type = line.Substring(0, space),
                    Value = Regex.Replace(line.Substring(equals + 3), @"\b0n(-?\d+)", "$1")
                });
            }
        }
    }
}
