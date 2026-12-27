using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace FxDebug
{
    // Keeps the console window of a program that was debugged open after the program has ended, as
    // Visual Studio does: a second FxDebug (--hold-console) joins the console of the program, and
    // when the program is gone says so there and waits for ENTER. A console closes when the last
    // process in it ends, so one has to be in it before the program ends.
    internal static class ConsoleHold
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public string reserved, desktop, title;
            public int x, y, width, height, columns, rows, fill, flags;
            public short show, reserved2;
            public IntPtr reserved3, input, output, error;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr process, thread;
            public int processId, threadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessW(string application, System.Text.StringBuilder commandLine, IntPtr processAttributes,
            IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfo startup,
            out ProcessInformation information);

        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int id);
        [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll")] private static extern bool GetExitCodeProcess(IntPtr process, out uint code);
        [DllImport("kernel32.dll")] private static extern bool FreeConsole();
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(int id);
        [DllImport("kernel32.dll")] private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
        [DllImport("kernel32.dll")] private static extern bool SetConsoleMode(IntPtr console, uint mode);
        [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr console, out uint mode);
        [DllImport("kernel32.dll")] private static extern bool FlushConsoleInputBuffer(IntPtr console);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool WriteConsoleW(IntPtr console, string text, int length, out int written, IntPtr reserved);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool ReadConsoleW(IntPtr console, [Out] char[] buffer, int length, out int read, IntPtr control);

        private static readonly object Gate = new object();
        private static IntPtr holder;
        private static EventWaitHandle joined;

        private static string EventName(int processId) => "FxDebug-ConsoleHold-" + processId;

        // Whether the file is a program for the console: only that one gets a console window.
        private static bool IsConsoleProgram(string program)
        {
            try
            {
                using (var file = new FileStream(program, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(file))
                {
                    file.Position = 0x3C;
                    var header = reader.ReadInt32();
                    file.Position = header;
                    if (reader.ReadUInt32() != 0x4550)
                        return false;
                    // Subsystem of the optional header, the same place for 32 and 64 bit: 3 is the console.
                    file.Position = header + 4 + 20 + 68;
                    return reader.ReadUInt16() == 3;
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is ArgumentException)
            {
                return false;
            }
        }

        // Starts the one that holds the console of the program just made. It joins the console once
        // the program has one, which is before any of its own code runs.
        public static void Start(int processId, string program)
        {
            if (processId == 0 || !IsConsoleProgram(program))
                return;
            lock (Gate)
            {
                if (holder != IntPtr.Zero)
                    return;
                try
                {
                    joined = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(processId));
                    var own = System.Reflection.Assembly.GetExecutingAssembly().Location;
                    var command = new System.Text.StringBuilder("\"" + own + "\" --hold-console " + processId + " \"" + program + "\"");
                    var startup = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)) };
                    // Without the handles of this process, which it would keep open for as long as the
                    // window stays, and without a console: it joins that of the program.
                    const uint Detached = 0x8;
                    if (!CreateProcessW(own, command, IntPtr.Zero, IntPtr.Zero, false, Detached, IntPtr.Zero, null, ref startup, out var information))
                        return;
                    CloseHandle(information.thread);
                    holder = information.process;
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is WaitHandleCannotBeOpenedException)
                {
                }
            }
        }

        // Whether one was started for the program.
        public static bool Active
        {
            get
            {
                lock (Gate)
                    return holder != IntPtr.Zero;
            }
        }

        // Waits, but not for long, until the console is held: a program that ends at once would
        // take its window with it otherwise.
        public static void WaitJoined(int milliseconds)
        {
            EventWaitHandle wait;
            lock (Gate)
                wait = holder == IntPtr.Zero ? null : joined;
            wait?.WaitOne(milliseconds);
        }

        // The user stopped the debugging: the window is not kept, and closes with the program.
        public static void Stop()
        {
            lock (Gate)
            {
                if (holder == IntPtr.Zero)
                    return;
                TerminateProcess(holder, 0);
                CloseHandle(holder);
                holder = IntPtr.Zero;
            }
        }

        // FxDebug --hold-console PROCESS PROGRAM
        public static int Run(string[] args)
        {
            if (args.Length < 2 || !int.TryParse(args[1], out var processId))
                return 1;
            const uint Synchronize = 0x100000, QueryLimited = 0x1000, Signaled = 0;
            var process = OpenProcess(Synchronize | QueryLimited, false, processId);
            if (process == IntPtr.Zero)
                return 1;

            FreeConsole();
            var attached = false;
            // The program gets its console as it starts; one that has no console never does.
            for (var attempt = 0; attempt < 200 && !(attached = AttachConsole(processId)); attempt++)
            {
                if (WaitForSingleObject(process, 50) == Signaled)
                    return 1;
            }
            try
            {
                using (var signal = EventWaitHandle.OpenExisting(EventName(processId)))
                    signal.Set();
            }
            catch (Exception error) when (error is WaitHandleCannotBeOpenedException || error is UnauthorizedAccessException || error is IOException)
            {
            }
            if (!attached)
                return 1;

            // Ctrl+C is for the program, not for this.
            SetConsoleCtrlHandler(IntPtr.Zero, true);
            WaitForSingleObject(process, 0xFFFFFFFF);
            GetExitCodeProcess(process, out var code);
            CloseHandle(process);

            const uint Read = 0x80000000, Write = 0x40000000, ShareBoth = 3, OpenExisting = 3;
            var output = CreateFileW("CONOUT$", Read | Write, ShareBoth, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            var input = CreateFileW("CONIN$", Read | Write, ShareBoth, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (output == new IntPtr(-1) || input == new IntPtr(-1))
                return 1;
            // As a console is when a program starts, whatever the program made of it.
            if (GetConsoleMode(output, out var mode))
                SetConsoleMode(output, mode | 0x1 /* processed */ | 0x2 /* wrap */);
            var name = args.Length > 2 ? args[2] : "프로그램";
            var text = "\r\n" + name + " (프로세스 " + processId + ")이(가) 종료되었습니다. 종료 코드 " + unchecked((int)code) +
                       " (0x" + code.ToString("X") + ")\r\n이 창을 닫으려면 ENTER 키를 누르세요 . . .";
            WriteConsoleW(output, text, text.Length, out _, IntPtr.Zero);
            // A whole line, ended by ENTER, and not shown; what was typed before does not count.
            SetConsoleMode(input, 0x1 /* processed */ | 0x2 /* line */);
            FlushConsoleInputBuffer(input);
            var buffer = new char[256];
            ReadConsoleW(input, buffer, buffer.Length, out _, IntPtr.Zero);
            return 0;
        }
    }
}
