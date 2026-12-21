using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace MyIDE;

// A terminal where a run configuration would run: in the run environment in use (this computer,
// WSL, or another computer over SSH), with the environment variables and the working directory of
// the configuration and nothing else of it.
internal static class RunTerminal
{
    // Null when the terminal was started, else why it could not be.
    // toolFirst: the directory of the go or python of the environment comes first on the PATH.
    public static string? Open(string projectDirectory, RunConfiguration configuration, RunEnvironment environment, bool toolFirst = false)
    {
        try
        {
            var tool = toolFirst ? environment.Executable.Trim().Trim('"') : "";
            var chosen = configuration.WorkingDirectory.Trim().Trim('"');
            var directory = chosen.Length == 0 ? projectDirectory : Path.GetFullPath(chosen, projectDirectory);
            if (!Directory.Exists(directory))
                return $"작업 디렉터리를 찾을 수 없습니다.\n{directory}";
            var variables = RunConfiguration.ParseVariables(configuration.Environment);
            var title = $"{configuration.Name} · {environment.Name}";
            ProcessStartInfo start;
            switch (environment.Type)
            {
                case RunEnvironmentType.Wsl:
                {
                    // Read by the interactive shell after its own .bashrc, which may set the PATH
                    // itself (conda does): what is asked for here comes last, and so counts.
                    var lines = new List<string> { "[ -f ~/.bashrc ] && . ~/.bashrc" };
                    lines.AddRange(Exports(variables.Select(pair => (pair.Name, PosixText.ValueForWsl(pair.Value)))));
                    if (tool.LastIndexOf('/') is > 0 and var slash)
                    {
                        var bin = PosixText.QuotePath(tool[..slash]);
                        // The python of a conda environment: the environment is activated as conda does it.
                        lines.Add($"if [ -d {bin}/../conda-meta ] && type conda >/dev/null 2>&1; then conda activate \"$(cd {bin}/.. && pwd)\"; " +
                                  $"else export PATH={bin}:\"$PATH\"; fi");
                    }
                    lines.Add($"cd {PosixText.Quote(PosixText.ToWsl(directory))}");
                    var home = NewFolder();
                    var settings = Path.Combine(home, "terminal.rc");
                    File.WriteAllText(settings, string.Join('\n', lines) + "\n", new UTF8Encoding(false));
                    var file = Path.Combine(home, "terminal.sh");
                    File.WriteAllText(file, $"#!/bin/sh\nexec bash --rcfile {PosixText.Quote(PosixText.ToWsl(settings))} -i\n", new UTF8Encoding(false));
                    start = new ProcessStartInfo("wsl.exe") { WorkingDirectory = directory, UseShellExecute = false };
                    if (environment.Distribution.Length > 0)
                    {
                        start.ArgumentList.Add("-d");
                        start.ArgumentList.Add(environment.Distribution);
                    }
                    foreach (var word in new[] { "-e", "bash", "-l", PosixText.ToWsl(file) })
                        start.ArgumentList.Add(word);
                    break;
                }
                case RunEnvironmentType.Ssh:
                {
                    // The directory there of one in the project; of any other, the remote directory.
                    var relative = Path.GetRelativePath(projectDirectory, directory);
                    var there = relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathFullyQualified(relative)
                        ? environment.RemoteDirectory : environment.RemoteDirectory + "/" + relative.Replace('\\', '/');
                    // "~/" keeps meaning the home directory outside the quotes.
                    var place = there.StartsWith("~/", StringComparison.Ordinal) ? "~/" + PosixText.Quote(there[2..]) : PosixText.Quote(there);
                    var path = tool.LastIndexOf('/') is > 0 and var cut ? $"export PATH={PosixText.QuotePath(tool[..cut])}:\"$PATH\"" : null;
                    var command = string.Join("; ", Exports(variables).Concat(path is null ? [] : new[] { path })
                        .Append($"cd {place}").Append("exec \"${SHELL:-bash}\" -l"));
                    var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
                    var ssh = Path.Combine(system, "OpenSSH", "ssh.exe") is var own && File.Exists(own) ? own : "ssh.exe";
                    var options = (environment.Port != 22 ? $"-p {environment.Port} " : "") +
                                  (environment.KeyFile.Length > 0 ? $"-i \"{environment.KeyFile}\" " : "");
                    // Through a batch file, so that the window stays when the connection fails.
                    var batch = new[]
                    {
                        "@echo off",
                        "chcp 65001 >nul",
                        $"title {title}",
                        $"\"{ssh}\" -t {options}{environment.Target} {WindowsArgument(command)}",
                        "if errorlevel 1 pause"
                    };
                    var file = Path.Combine(NewFolder(), "terminal.cmd");
                    File.WriteAllText(file, string.Join("\r\n", batch.Select(line => line.Replace("%", "%%"))) + "\r\n", new UTF8Encoding(false));
                    start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
                    {
                        Arguments = $"/d /c \"{file}\"", WorkingDirectory = projectDirectory, UseShellExecute = false
                    };
                    break;
                }
                default:
                    start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
                    {
                        Arguments = $"/d /k title {title.Replace("&", "^&").Replace("|", "^|").Replace("<", "^<").Replace(">", "^>")}",
                        WorkingDirectory = directory, UseShellExecute = false
                    };
                    foreach (var (name, value) in variables)
                        start.Environment[name] = value;
                    if (Path.GetDirectoryName(tool) is { Length: > 0 } folder && Directory.Exists(Path.GetFullPath(folder, projectDirectory)))
                        start.Environment["PATH"] = Path.GetFullPath(folder, projectDirectory) + Path.PathSeparator + start.Environment["PATH"];
                    break;
            }
            using var process = Process.Start(start);
            return null;
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return error.Message;
        }
    }

    // One argument of a Windows command line: backslashes count as themselves except before a quote.
    private static string WindowsArgument(string text) =>
        "\"" + System.Text.RegularExpressions.Regex.Replace(text, "(\\\\*)(\"|$)", match =>
            match.Groups[1].Value + match.Groups[1].Value + (match.Groups[2].Value.Length > 0 ? "\\\"" : "")) + "\"";

    // "export" lines for the variables whose names a shell takes.
    private static IEnumerable<string> Exports(IEnumerable<(string Name, string Value)> variables) =>
        variables.Where(pair => pair.Name.All(character => char.IsAsciiLetterOrDigit(character) || character == '_') &&
                                !char.IsAsciiDigit(pair.Name[0]))
            .Select(pair => $"export {pair.Name}={PosixText.Quote(pair.Value)}");

    // Beside the scripts of the runs, which are forgotten after a day.
    private static string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "MyIDE", "run", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return folder;
    }
}
