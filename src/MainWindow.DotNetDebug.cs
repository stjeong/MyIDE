using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Windows;

namespace MyIDE;

// F5 of a C# solution: the startup project under netcoredbg, the open debugger for .NET.
public partial class MainWindow
{
    private const string NetCoreDbgDownload = "https://github.com/Samsung/netcoredbg/releases/latest/download/netcoredbg-win64.zip";

    private static string NetCoreDbgHome => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIDE", "netcoredbg");

    // netcoredbg.exe: on the PATH, or where this program installed it.
    private static string? FindNetCoreDbg()
    {
        foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var file = Path.Combine(Environment.ExpandEnvironmentVariables(entry.Trim('"')), "netcoredbg.exe");
                if (File.Exists(file))
                    return file;
            }
            catch (ArgumentException)
            {
                // Not a usable entry of the PATH.
            }
        }
        try
        {
            return Directory.Exists(NetCoreDbgHome)
                ? Directory.EnumerateFiles(NetCoreDbgHome, "netcoredbg.exe", SearchOption.AllDirectories).FirstOrDefault()
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // Asks, then downloads the debugger and unpacks it under the settings folder of this program.
    private async Task<string?> InstallNetCoreDbgAsync(string name)
    {
        if (ThemedQuestion.Ask(this, $"Debug - {name}", "C# 프로그램의 디버깅에는 netcoredbg가 필요합니다. 지금 내려받아 설치할까요?",
                $"받는 곳: {NetCoreDbgDownload}\n설치 위치: {NetCoreDbgHome}") != true)
            return null;

        var archive = Path.Combine(Path.GetTempPath(), $"netcoredbg-{Guid.NewGuid():N}.zip");
        try
        {
            Status.Text = "netcoredbg 내려받는 중…";
            using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("MyIDE");
                await using var source = await client.GetStreamAsync(NetCoreDbgDownload);
                await using var target = File.Create(archive);
                await source.CopyToAsync(target);
            }
            Status.Text = "netcoredbg 설치 중…";
            await Task.Run(() =>
            {
                if (Directory.Exists(NetCoreDbgHome))
                    Directory.Delete(NetCoreDbgHome, recursive: true);
                Directory.CreateDirectory(NetCoreDbgHome);
                ZipFile.ExtractToDirectory(archive, NetCoreDbgHome);
            });
            if (FindNetCoreDbg() is { } found)
            {
                Status.Text = "netcoredbg를 설치했습니다.";
                return found;
            }
            throw new InvalidDataException("내려받은 파일에 netcoredbg.exe가 없습니다.");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException
                                          or UnauthorizedAccessException or InvalidDataException)
        {
            if (!closing)
            {
                Status.Text = "netcoredbg를 설치하지 못했습니다.";
                MessageBox.Show(this, error.Message, $"Debug - {name}", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return null;
        }
        finally
        {
            try { File.Delete(archive); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    // FxDebug.exe of the bitness the program runs in, when the program is a .NET Framework
    // executable: one whose runtime is mscorlib. Null for anything else. force: for any executable,
    // as a native program that loads the .NET Framework, by the bitness of its image.
    private static string? FrameworkDebugger(string program, bool force = false)
    {
        try
        {
            if (!program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(program))
                return null;
            using var image = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(program));
            if (!image.HasMetadata || image.PEHeaders.CorHeader is not { } header)
            {
                if (!force)
                    return null;
                var native = image.PEHeaders.CoffHeader.Machine is System.Reflection.PortableExecutable.Machine.I386
                    or System.Reflection.PortableExecutable.Machine.Arm;
                return Path.Combine(AppContext.BaseDirectory, "fxdebug", native ? "x86" : "x64", "FxDebug.exe");
            }
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(image);
            var framework = metadata.AssemblyReferences.Select(metadata.GetAssemblyReference)
                .Any(reference => metadata.GetString(reference.Name).Equals("mscorlib", StringComparison.OrdinalIgnoreCase));
            if (!framework && !force)
                return null;
            // "Any CPU" runs as 64 bits unless it prefers or requires 32.
            const System.Reflection.PortableExecutable.CorFlags Narrow =
                System.Reflection.PortableExecutable.CorFlags.Requires32Bit | System.Reflection.PortableExecutable.CorFlags.Prefers32Bit;
            var narrow = image.PEHeaders.CoffHeader.Machine == System.Reflection.PortableExecutable.Machine.I386 &&
                         ((header.Flags & Narrow) != 0 || (header.Flags & System.Reflection.PortableExecutable.CorFlags.ILOnly) == 0);
            return Path.Combine(AppContext.BaseDirectory, "fxdebug", narrow ? "x86" : "x64", "FxDebug.exe");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return null;
        }
    }

    // F5 of a C++ project: the program under FxDebug of its bitness, which runs it with the
    // debugger engine of Windows.
    private void StartNativeDebug(string name, string program, string[] arguments, string directory,
        IDictionary<string, string> environment)
    {
        bool narrow;
        try
        {
            using var image = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(program));
            narrow = image.PEHeaders.CoffHeader.Machine is System.Reflection.PortableExecutable.Machine.I386
                or System.Reflection.PortableExecutable.Machine.Arm;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            Status.Text = $"{name} · 실행 파일을 읽을 수 없습니다.";
            MessageBox.Show(this, error.Message, $"Debug - {name}", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var tool = Path.Combine(AppContext.BaseDirectory, "fxdebug", narrow ? "x86" : "x64", "FxDebug.exe");
        if (!File.Exists(tool))
        {
            Status.Text = $"{name} · 네이티브 디버거를 찾을 수 없습니다.";
            MessageBox.Show(this, $"디버거가 없습니다: {tool}", $"Debug - {name}", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (closing || debugger is not null)
            return;

        var session = DapDebugger.DotNet(program, arguments, directory, environment);
        // What the program hands to the debugger (OutputDebugString) is shown with the build output;
        // what it writes itself goes to its own console.
        session.Output += (text, _) =>
        {
            if (closing)
                return;
            BuildOutput.AppendText(text);
            BuildOutput.ScrollToEnd();
        };
        var start = new ProcessStartInfo(tool) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--native");
        start.ArgumentList.Add($"--server={session.Port}");

        var log = new StringBuilder();
        if (BuildOutput.Text.Length > 0 && !BuildOutput.Text.EndsWith('\n'))
            log.AppendLine();
        log.AppendLine($"------ Debug: {name} · {DateTime.Now:HH:mm:ss} ------");
        log.AppendLine($"{directory}> \"{tool}\" --native --server={session.Port}");
        log.AppendLine($"launch: program=\"{program}\" args=[{string.Join(' ', arguments)}]");
        BuildOutput.AppendText(log.ToString());
        BuildOutput.ScrollToEnd();
        StartDebugging(new RunConfiguration { Name = name }, session, start);
    }

    // program: the .dll the build made, or the executable of the debug settings. kind: the
    // debugger of the "디버그" page; Auto takes FxDebug for a .NET Framework program, else netcoredbg.
    private async Task StartDotNetDebugAsync(string name, string program, string[] arguments, string directory,
        IDictionary<string, string> environment, DebuggerType kind = DebuggerType.Auto)
    {
        // A program of the .NET Framework is debugged by FxDebug, which comes with this program.
        var framework = kind is DebuggerType.ManagedFramework or DebuggerType.MixedFramework;
        var tool = kind is DebuggerType.ManagedCore or DebuggerType.MixedCore ? null : FrameworkDebugger(program, force: framework);
        if (framework && tool is null)
        {
            Status.Text = $"{name} · .NET Framework 디버거로 시작할 수 없습니다.";
            MessageBox.Show(this, $".NET Framework 디버거로 시작할 실행 파일(.exe)이 아닙니다: {program}", $"Debug - {name}",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (tool is not null && !File.Exists(tool))
        {
            Status.Text = $"{name} · .NET Framework 디버거를 찾을 수 없습니다.";
            MessageBox.Show(this, $"디버거가 없습니다: {tool}", $"Debug - {name}", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        tool ??= FindNetCoreDbg() ?? await InstallNetCoreDbgAsync(name);
        if (tool is null || closing || debugger is not null)
            return;

        // netcoredbg is spoken to through its standard input and output.
        var piped = !framework && Path.GetFileName(tool).Equals("netcoredbg.exe", StringComparison.OrdinalIgnoreCase);
        Process? hosted = null;
        DapDebugger session;
        if (piped && !IsDotNetProgram(program))
        {
            // Not a .NET program itself, such as IIS Express: it is started here, and the debugger
            // attaches to the process that loads the runtime, which may be one that it starts.
            var own = new ProcessStartInfo(program) { WorkingDirectory = directory, UseShellExecute = false };
            foreach (var argument in arguments)
                own.ArgumentList.Add(argument);
            foreach (var (key, value) in environment)
                own.Environment[key] = value;
            try
            {
                hosted = Process.Start(own) ?? throw new InvalidOperationException("프로세스를 시작하지 못했습니다.");
            }
            catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
            {
                Status.Text = $"{name} · 디버그를 시작하지 못했습니다.";
                MessageBox.Show(this, error.Message, $"Debug - {name}", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var started = hosted;
            session = DapDebugger.DotNetAttach(async cancel =>
            {
                Status.Text = $"{name} · .NET 런타임이 로드되기를 기다리는 중… (웹 사이트는 첫 요청을 받아야 로드됩니다)";
                var found = await Task.Run(() => WaitForRuntimeAsync(started, cancel), cancel);
                if (found is { } process && !closing)
                {
                    BuildOutput.AppendText($"attach: {process.Name} ({process.Id})\n");
                    BuildOutput.ScrollToEnd();
                    Status.Text = $"{name} · 디버그 실행 중";
                }
                return found?.Id;
            });
            // What was started here ends with the session, with what it started.
            session.Ended += () =>
            {
                try
                {
                    if (!started.HasExited)
                        started.Kill(true);
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception)
                {
                }
                started.Dispose();
            };
        }
        else
            session = DapDebugger.DotNet(program, arguments, directory, environment, piped);
        // The program has no console of its own here: what it writes is shown with the build output.
        session.Output += (text, _) =>
        {
            if (closing)
                return;
            BuildOutput.AppendText(text);
            BuildOutput.ScrollToEnd();
        };
        var start = new ProcessStartInfo(tool)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = piped, RedirectStandardOutput = piped
        };
        if (piped)
            start.ArgumentList.Add("--interpreter=vscode");
        else
        {
            start.ArgumentList.Add("--interpreter=vscode");
            start.ArgumentList.Add($"--server={session.Port}");
        }

        var log = new StringBuilder();
        if (BuildOutput.Text.Length > 0 && !BuildOutput.Text.EndsWith('\n'))
            log.AppendLine();
        log.AppendLine($"------ Debug: {name} · {DateTime.Now:HH:mm:ss} ------");
        if (kind is DebuggerType.MixedFramework or DebuggerType.MixedCore)
            log.AppendLine("Mixed 모드 디버거가 아직 없어 관리 코드만 디버깅합니다.");
        log.AppendLine($"{directory}> \"{tool}\" --interpreter=vscode" + (piped ? "" : $" --server={session.Port}"));
        log.AppendLine($"{(hosted is null ? "launch" : "start")}: program=\"{program}\" args=[{string.Join(' ', arguments)}]");
        if (hosted is not null)
            log.AppendLine(".NET 프로그램이 아니어서 직접 시작했습니다. .NET 런타임을 로드하는 프로세스에 디버거를 붙입니다.");
        BuildOutput.AppendText(log.ToString());
        BuildOutput.ScrollToEnd();
        StartDebugging(new RunConfiguration { Name = name }, session, start);
    }

    // A .dll, dotnet itself, or the host of a .NET program: it has the files of one beside it.
    private static bool IsDotNetProgram(string program)
    {
        if (!program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(program).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return true;
        return File.Exists(Path.ChangeExtension(program, ".runtimeconfig.json")) ||
            File.Exists(Path.ChangeExtension(program, ".deps.json")) || File.Exists(Path.ChangeExtension(program, ".dll"));
    }

    // The process that has loaded the .NET runtime: the one started or one that it started, however
    // far down. Null when the one started ends, and all it started, without any.
    private static async Task<(int Id, string Name)?> WaitForRuntimeAsync(Process started, CancellationToken cancel)
    {
        var root = started.Id;
        var known = new HashSet<int> { root };
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            // Those it started stay known after their parents end.
            var parents = ProcessParents();
            for (var grown = true; grown;)
            {
                grown = false;
                foreach (var (id, parent) in parents)
                    grown |= known.Contains(parent) && known.Add(id);
            }
            var alive = false;
            foreach (var id in known.Where(parents.ContainsKey).ToArray())
            {
                try
                {
                    using var process = Process.GetProcessById(id);
                    alive = true;
                    foreach (ProcessModule module in process.Modules)
                    {
                        using (module)
                        {
                            if (module.ModuleName.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase))
                            {
                                // A moment for the runtime to get going.
                                await Task.Delay(300, cancel);
                                return (id, process.ProcessName);
                            }
                        }
                    }
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
                {
                    // Gone, or not to be looked into just now.
                }
            }
            if (!alive)
                return null;
            await Task.Delay(300, cancel);
        }
    }

    // Each process with the one that started it.
    private static Dictionary<int, int> ProcessParents()
    {
        var parents = new Dictionary<int, int>();
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == -1)
            return parents;
        try
        {
            var entry = new ProcessEntry { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                parents[(int)entry.ProcessId] = (int)entry.ParentProcessId;
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return parents;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential,
        CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public nint HeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int Priority;
        public uint Flags;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 260)]
        public string File;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint flags, uint process);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
