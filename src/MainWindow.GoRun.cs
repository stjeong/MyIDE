using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;

namespace MyIDE;

public partial class MainWindow
{
    private const string DelvePackage = "github.com/go-delve/delve/cmd/dlv@latest";

    // NAME=value pairs separated by semicolons.
    private static Dictionary<string, string> ParseEnvironment(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = pair.IndexOf('=');
            if (equals > 0)
                values[pair[..equals].Trim()] = pair[(equals + 1)..];
        }
        return values;
    }

    // The words of a command line: white space separates them except inside double quotes.
    private static string[] SplitArguments(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        bool quoted = false, any = false;
        foreach (var character in text)
        {
            if (character == Quote)
            {
                quoted = !quoted;
                any = true;
            }
            else if (char.IsWhiteSpace(character) && !quoted)
            {
                if (any)
                    words.Add(word.ToString());
                word.Clear();
                any = false;
            }
            else
            {
                word.Append(character);
                any = true;
            }
        }
        if (any)
            words.Add(word.ToString());
        return [.. words];
    }

    // The arguments of "go build" as Delve takes them in one string: it separates them at white
    // space and knows single quotes only, with a backslash before a quote or a backslash inside them.
    // What is typed as for a command line, with double quotes around an argument that has spaces, is
    // written so: -ldflags "-X 'main.V=1'"  →  -ldflags '-X \'main.V=1\''
    internal static string DelveFlags(string text) => string.Join(' ', SplitArguments(text).Select(argument =>
        argument.Length > 0 && !argument.Any(character => char.IsWhiteSpace(character) || character == '\'')
            ? argument
            : "'" + argument.Replace(@"\", @"\\").Replace("'", @"\'") + "'"));

    private static bool InModule(string directory)
    {
        for (var current = directory; current is { Length: > 0 }; current = Path.GetDirectoryName(current))
        {
            if (File.Exists(Path.Combine(current, "go.mod")))
                return true;
        }
        return false;
    }

    // dlv.exe: on the PATH, or where "go install" puts programs.
    private static string? FindDelve()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var places = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => Environment.ExpandEnvironmentVariables(entry.Trim(Quote)))
            .Append(Environment.GetEnvironmentVariable("GOBIN") ?? "")
            .Concat((Environment.GetEnvironmentVariable("GOPATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(entry => Path.Combine(entry, "bin")))
            .Append(Path.Combine(home, "go", "bin"));
        foreach (var place in places)
        {
            try
            {
                if (place.Length > 0 && Path.Combine(place, "dlv.exe") is var file && File.Exists(file))
                    return file;
            }
            catch (ArgumentException)
            {
                // Not a usable entry of the PATH.
            }
        }
        return null;
    }

    // Writes what a run or a debug run starts at the end of the build output: each command after the
    // directory it runs in, and the environment the configuration adds.
    private void LogRunCommand(RunConfiguration configuration, bool debug, params (string Directory, string Command)[] commands)
    {
        var text = new StringBuilder();
        if (BuildOutput.Text.Length > 0 && !BuildOutput.Text.EndsWith('\n'))
            text.AppendLine();
        text.AppendLine($"------ {(debug ? "Debug" : "Run")}: {configuration.Name} · {DateTime.Now:HH:mm:ss} ------");
        foreach (var (directory, command) in commands)
            text.AppendLine($"{directory}> {command.TrimEnd()}");
        if (configuration.Environment.Trim().Length > 0)
            text.AppendLine($"환경 변수: {configuration.Environment.Trim()}");
        BuildOutput.AppendText(text.ToString());
        BuildOutput.ScrollToEnd();
    }

    // Builds the program and runs it, or runs it under the debugger, in a console window of its own.
    // target: a Go file or the directory of a package. directory: where the program runs.
    private void RunGo(RunConfiguration configuration, string go, string target, string directory, bool debug, Action<string> fail)
    {
        // A file that belongs to a module is built with the rest of its package; a lone file by itself.
        var isPackage = Directory.Exists(target);
        var buildDirectory = isPackage ? target : Path.GetDirectoryName(target)!;
        var whole = isPackage || InModule(buildDirectory);
        var name = isPackage ? Path.GetFileName(target) : Path.GetFileNameWithoutExtension(target);
        uint hash = 2166136261;
        foreach (var character in target.ToLowerInvariant())
            hash = (hash ^ character) * 16777619;
        var binary = Path.Combine(Path.GetTempPath(), "MyIDE", "go", $"{name}-{hash:x8}{(debug ? "-debug" : "")}.exe");
        var shell = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        var values = ParseEnvironment(configuration.Environment);
        ProcessStartInfo start;
        DapDebugger? session = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(binary)!);
            if (debug)
            {
                if (FindDelve() is not { } delve)
                {
                    Status.Text = $"{configuration.Name} · 디버거(Delve)가 없습니다.";
                    var install = MessageBox.Show(this,
                        "Go 프로그램의 디버깅에는 Delve(dlv)가 필요합니다. 지금 설치할까요?\n\n" +
                        $"실행할 명령: go install {DelvePackage}\n\n설치가 끝난 뒤 다시 디버그를 시작하세요.",
                        $"Debug - {configuration.Name}", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (install == MessageBoxResult.Yes)
                    {
                        using var installer = Process.Start(new ProcessStartInfo(shell)
                        {
                            Arguments = $"/d /s /c {Quote}{Quote}{go}{Quote} install {DelvePackage} & echo. & pause{Quote}",
                            UseShellExecute = false
                        });
                    }
                    return;
                }
                var buildFlags = DelveFlags(configuration.ToolArguments);
                session = DapDebugger.Go(whole ? buildDirectory : target, SplitArguments(configuration.Parameters), directory,
                    values, binary, buildFlags);
                start = new ProcessStartInfo(shell)
                {
                    Arguments = $"/d /s /c {Quote}{Quote}{delve}{Quote} dap --listen=127.0.0.1:{session.Port} & echo. & pause{Quote}",
                    WorkingDirectory = buildDirectory,
                    UseShellExecute = false
                };
                LogRunCommand(configuration, debug,
                    (buildDirectory, $"{Quote}{delve}{Quote} dap --listen=127.0.0.1:{session.Port}"),
                    (directory, $"dlv launch: mode=debug program={Quote}{(whole ? buildDirectory : target)}{Quote} output={Quote}{binary}{Quote} " +
                                $"buildFlags={Quote}{buildFlags}{Quote} args=[{configuration.Parameters.Trim()}]"));
            }
            else
            {
                var built = whole ? "." : Quote + Path.GetFileName(target) + Quote;
                LogRunCommand(configuration, debug,
                    (buildDirectory, $"{Quote}{go}{Quote} build {configuration.ToolArguments.Trim()} -o {Quote}{binary}{Quote} {built}"
                        .Replace("  ", " ")),
                    (directory, $"{Quote}{binary}{Quote} {configuration.Parameters.Trim()}"));
                // Through the command interpreter, so the window stays open for the output after the program ends.
                start = new ProcessStartInfo(shell)
                {
                    Arguments = $"/d /s /c {Quote}cd /d {Quote}{buildDirectory}{Quote} && {Quote}{go}{Quote} build {configuration.ToolArguments.Trim()} -o {Quote}{binary}{Quote} " +
                                $"{(whole ? "." : Quote + Path.GetFileName(target) + Quote)} && cd /d {Quote}{directory}{Quote} && " +
                                $"{Quote}{binary}{Quote} {configuration.Parameters.Trim()} & echo. & pause{Quote}",
                    WorkingDirectory = buildDirectory,
                    UseShellExecute = false
                };
                foreach (var (key, value) in values)
                    start.Environment[key] = value;
            }
            // dlv builds with the go command it finds on the PATH: the one of the configuration comes first.
            if (Path.IsPathFullyQualified(go) && Path.GetDirectoryName(go) is { } tools)
                start.Environment["PATH"] = tools + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");

            if (session is not null)
            {
                StartDebugging(configuration, session, start);
                return;
            }
            using var process = Process.Start(start);
            Status.Text = $"{configuration.Name} · 실행: {target}";
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException
            or System.Net.Sockets.SocketException)
        {
            fail(error.Message);
        }
    }
}
