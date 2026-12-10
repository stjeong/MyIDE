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
    // executable: one whose runtime is mscorlib. Null for anything else.
    private static string? FrameworkDebugger(string program)
    {
        try
        {
            if (!program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(program))
                return null;
            using var image = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(program));
            if (!image.HasMetadata || image.PEHeaders.CorHeader is not { } header)
                return null;
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(image);
            var framework = metadata.AssemblyReferences.Select(metadata.GetAssemblyReference)
                .Any(reference => metadata.GetString(reference.Name).Equals("mscorlib", StringComparison.OrdinalIgnoreCase));
            if (!framework)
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

    // program: the .dll the build made, or the executable of the debug settings.
    private async Task StartDotNetDebugAsync(string name, string program, string[] arguments, string directory,
        IDictionary<string, string> environment)
    {
        // A program of the .NET Framework is debugged by FxDebug, which comes with this program.
        var tool = FrameworkDebugger(program);
        if (tool is not null && !File.Exists(tool))
        {
            Status.Text = $"{name} · .NET Framework 디버거를 찾을 수 없습니다.";
            MessageBox.Show(this, $"디버거가 없습니다: {tool}", $"Debug - {name}", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        tool ??= FindNetCoreDbg() ?? await InstallNetCoreDbgAsync(name);
        if (tool is null || closing || debugger is not null)
            return;

        var session = DapDebugger.DotNet(program, arguments, directory, environment);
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
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true
        };
        start.ArgumentList.Add("--interpreter=vscode");
        start.ArgumentList.Add($"--server={session.Port}");

        var log = new StringBuilder();
        if (BuildOutput.Text.Length > 0 && !BuildOutput.Text.EndsWith('\n'))
            log.AppendLine();
        log.AppendLine($"------ Debug: {name} · {DateTime.Now:HH:mm:ss} ------");
        log.AppendLine($"{directory}> \"{tool}\" --interpreter=vscode --server={session.Port}");
        log.AppendLine($"launch: program=\"{program}\" args=[{string.Join(' ', arguments)}]");
        BuildOutput.AppendText(log.ToString());
        BuildOutput.ScrollToEnd();
        StartDebugging(new RunConfiguration { Name = name }, session, start);
    }
}
