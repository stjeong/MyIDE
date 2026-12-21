using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace MyIDE;

// The run environment of a folder project: the label of the toolbar that names the one in use and
// lets another be chosen, added, changed or removed, and running the project in WSL or over SSH.
public partial class MainWindow
{
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex VariableName();

    private void ShowRunEnvironment()
    {
        var shown = folderProject is { HasLanguage: true } ? Visibility.Visible : Visibility.Collapsed;
        RunEnvironmentLabel.Visibility = RunEnvironmentButton.Visibility = AddRunEnvironmentButton.Visibility = shown;
        if (folderProject is not { HasLanguage: true } project)
            return;
        var stored = RunEnvironments.Read(project.Directory);
        RunEnvironmentName.Text = stored.Current.Name;
        RunEnvironmentButton.ToolTip = stored.Current.Summary + (stored.Items.Count >= 2 ? "\n클릭해 다른 실행 환경을 선택합니다." : "");
    }

    private void SaveRunEnvironments(FolderProject project, RunEnvironments environments)
    {
        try
        {
            environments.Save(project.Directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, "실행 환경", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        // The go the editors and the build go by is that of the environment.
        ShowRunConfigurationName();
    }

    private void AddRunEnvironment(object sender, RoutedEventArgs e)
    {
        if (folderProject is not { } project)
            return;
        var stored = RunEnvironments.Read(project.Directory);
        if (RunEnvironmentDialog.Edit(this, project.Type, project.Directory, null, [.. stored.Items.Select(item => item.Name)]) is not { } added ||
            !ReferenceEquals(folderProject, project))
            return;
        SaveRunEnvironments(project, new RunEnvironments([.. stored.Items, added], added.Name));
        Status.Text = $"실행 환경을 추가했습니다: {added.Name} ({added.Summary})";
    }

    // The environments to choose from, and below them what can be done with the one in use.
    private void PickRunEnvironment(object sender, RoutedEventArgs e)
    {
        if (folderProject is not { } project)
            return;
        var stored = RunEnvironments.Read(project.Directory);
        var current = stored.Current;
        var menu = new ContextMenu { PlacementTarget = RunEnvironmentButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var item in stored.Items)
        {
            var entry = new MenuItem
            {
                Header = item.Name.Replace("_", "__"), IsChecked = item.Name == current.Name, ToolTip = item.Summary
            };
            entry.Click += (_, _) =>
            {
                if (ReferenceEquals(folderProject, project))
                    SaveRunEnvironments(project, stored with { Selected = item.Name });
            };
            menu.Items.Add(entry);
        }
        if (stored.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = RunEnvironment.LocalName, IsChecked = true, IsEnabled = false });
        menu.Items.Add(new Separator());
        var add = new MenuItem { Header = "실행 환경 추가…" };
        add.Click += AddRunEnvironment;
        menu.Items.Add(add);
        if (stored.Items.Count > 0)
        {
            var change = new MenuItem { Header = $"'{current.Name.Replace("_", "__")}' 편집…" };
            change.Click += (_, _) =>
            {
                if (!ReferenceEquals(folderProject, project) || RunEnvironmentDialog.Edit(this, project.Type, project.Directory, current,
                        [.. stored.Items.Where(item => item.Name != current.Name).Select(item => item.Name)]) is not { } changed)
                    return;
                SaveRunEnvironments(project, new RunEnvironments(
                    [.. stored.Items.Select(item => item.Name == current.Name ? changed : item)], changed.Name));
            };
            menu.Items.Add(change);
            var remove = new MenuItem { Header = $"'{current.Name.Replace("_", "__")}' 삭제" };
            remove.Click += (_, _) =>
            {
                if (!ReferenceEquals(folderProject, project) ||
                    ThemedQuestion.Ask(this, "실행 환경", $"실행 환경 '{current.Name}'을(를) 삭제할까요?") != true)
                    return;
                var left = stored.Items.Where(item => item.Name != current.Name).ToList();
                SaveRunEnvironments(project, new RunEnvironments(left, left.FirstOrDefault()?.Name));
            };
            menu.Items.Add(remove);
        }
        menu.IsOpen = true;
    }

    // Runs the configuration in WSL or on another computer. scriptPath and directory: of this computer.
    private void RunRemote(FolderProject project, RunConfiguration configuration, RunEnvironment environment, string scriptPath,
        string directory, bool debug, Action<string> fail)
    {
        var go = project.Type == FolderProjectType.Go;
        var wsl = environment.Type == RunEnvironmentType.Wsl;
        if (!wsl && debug)
        {
            fail("SSH 실행 환경에서는 아직 디버깅을 지원하지 않습니다. Ctrl+F5로 실행하세요.");
            return;
        }

        // The names there of the files and directories of this computer.
        string? There(string path)
        {
            if (wsl)
                return PosixText.ToWsl(path);
            var relative = Path.GetRelativePath(project.Directory, path);
            if (relative == ".")
                return environment.RemoteDirectory;
            return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathFullyQualified(relative)
                ? null : environment.RemoteDirectory + "/" + relative.Replace('\\', '/');
        }
        string Argument(string argument)
        {
            if (wsl)
                return PosixText.ArgumentForWsl(argument, directory);
            // Over SSH only what is in the project is on the other computer too.
            if (Path.IsPathFullyQualified(argument) && argument.Length >= 3 && argument[1] == ':')
                return (File.Exists(argument) || Directory.Exists(argument)) && There(argument) is { } mapped ? mapped : argument;
            return PosixText.ArgumentForWsl(argument, directory);
        }
        // As a word of the script: a name below "~" there keeps meaning the home directory.
        string Word(string argument) => Argument(argument) is var changed && changed != argument && changed.StartsWith("~/", StringComparison.Ordinal)
            ? PosixText.QuotePath(changed) : PosixText.Quote(changed);

        var isPackage = Directory.Exists(scriptPath);
        var buildDirectory = isPackage ? scriptPath : Path.GetDirectoryName(scriptPath)!;
        if (There(scriptPath) is not { } script || There(buildDirectory) is not { } buildThere)
        {
            fail($"실행할 파일이 프로젝트 디렉터리 밖에 있어 원격 컴퓨터로 가져갈 수 없습니다.\n{scriptPath}");
            return;
        }
        // A working directory outside the project has no counterpart on the other computer.
        var directoryThere = There(directory) ?? environment.RemoteDirectory;
        var tool = environment.Executable.Length > 0 ? environment.Executable : go ? "go" : "python3";
        var parameters = configuration.ParametersFor(environment.Type);
        var arguments = string.Join(' ', SplitArguments(parameters).Select(Word));
        var values = ParseEnvironment(configuration.Environment);
        // In WSL a variable that names a file or directory of this computer names the same there.
        if (environment.Type == RunEnvironmentType.Wsl)
        {
            foreach (var name in values.Keys.ToList())
                values[name] = PosixText.ValueForWsl(values[name]);
        }

        PythonDebugger? python = null;
        DapDebugger? delve = null;
        var lines = new List<string> { "#!/bin/sh" };
        foreach (var (key, value) in values)
        {
            if (VariableName().IsMatch(key))
                lines.Add($"export {key}={PosixText.Quote(value)}");
        }
        // The go of the environment is the one dlv and "go build" find first.
        // The python of a conda environment: the environment is activated as "conda activate" does
        // it, for what the program starts by name and for what the environment sets when activated.
        if (!go && tool.LastIndexOf('/') is > 0 and var cut)
            lines.AddRange(PosixText.CondaActivation(tool[..cut]));
        // No interpreter named: python3, and python where there is no python3.
        if (!go && environment.Executable.Length == 0)
            lines.Add("command -v python3 >/dev/null 2>&1 || python3() { python \"$@\"; }");
        if (go && tool.Contains('/') && tool.LastIndexOf('/') is > 0 and var slash)
            lines.Add($"export PATH={PosixText.QuotePath(tool[..slash])}:\"$PATH\"");
        lines.Add("run() {");
        string shown;
        try
        {
            if (go)
            {
                var whole = isPackage || InModule(buildDirectory);
                var name = isPackage ? Path.GetFileName(scriptPath) : Path.GetFileNameWithoutExtension(scriptPath);
                uint hash = 2166136261;
                foreach (var character in scriptPath.ToLowerInvariant())
                    hash = (hash ^ character) * 16777619;
                var binary = $"/tmp/myide-go/{Regex.Replace(name, @"[^A-Za-z0-9_.-]", "_")}-{hash:x8}{(debug ? "-debug" : "")}";
                if (debug)
                {
                    if (FindDelveInWsl(environment) is not { } dlv)
                    {
                        Status.Text = $"{configuration.Name} · WSL에 디버거(Delve)가 없습니다.";
                        var where = environment.Distribution.Length > 0 ? environment.Distribution : "기본 배포판";
                        if (ThemedQuestion.Offer(this, $"Debug - {configuration.Name}",
                                $"WSL({where}) 안에서 Delve(dlv)를 찾을 수 없습니다. Go 프로그램의 디버깅에 필요합니다.\n" +
                                "\"설치\"를 누르면 아래 명령을 그 WSL에서 실행합니다. 설치가 끝난 뒤 다시 디버그를 시작하세요.",
                                $"go install {DelvePackage}", "설치"))
                            InstallDelveInWsl(environment, tool);
                        return;
                    }
                    delve = DapDebugger.Go(whole ? buildThere : script, [.. SplitArguments(parameters).Select(Argument)],
                        directoryThere, values, binary, DelveFlags(configuration.ToolArguments));
                    delve.ToRemote = PosixText.ToWsl;
                    delve.ToLocal = PosixText.FromWsl;
                    // Windows reaches the port through the forwarding of WSL, which dlv does not see as its own user.
                    shown = $"{dlv} dap --listen=127.0.0.1:{delve.Port} --only-same-user=false";
                    lines.Add($"  mkdir -p /tmp/myide-go && cd {PosixText.QuotePath(buildThere)} && {PosixText.QuotePath(dlv)} dap --listen=127.0.0.1:{delve.Port} --only-same-user=false");
                }
                else
                {
                    var flags = string.Join(' ', SplitArguments(configuration.ToolArguments).Select(PosixText.Quote));
                    var target = whole ? "." : PosixText.Quote(Path.GetFileName(scriptPath));
                    var build = $"{PosixText.QuotePath(tool)} build {flags} -o {binary} {target}".Replace("  ", " ");
                    shown = $"{build} && {binary} {arguments}".TrimEnd();
                    lines.Add($"  mkdir -p /tmp/myide-go && cd {PosixText.QuotePath(buildThere)} && {build} || return $?");
                    lines.Add($"  cd {PosixText.QuotePath(directoryThere)} && {binary} {arguments}");
                }
            }
            else
            {
                var prefix = "";
                if (debug)
                {
                    python = new PythonDebugger(remote: true) { ToRemote = PosixText.ToWsl, ToLocal = PosixText.FromWsl };
                    lines.Insert(1, $"export {PythonDebugger.TokenVariable}={python.Token}");
                    prefix = $"{PosixText.Quote(PosixText.ToWsl(python.Helper))} {python.RemoteArgument} ";
                }
                shown = $"{PosixText.QuotePath(tool)} {prefix}{PosixText.QuotePath(script)} {arguments}".TrimEnd();
                lines.Add($"  cd {PosixText.QuotePath(directoryThere)} && {shown}");
            }
            lines.Add("}");
            lines.Add("run");
            lines.Add("status=$?");
            lines.Add("printf '\\n[exit %s] Press Enter to close . . . ' \"$status\"");
            lines.Add("read _");

            // In a directory of its own, as the script travels with the project to the other computer.
            var home = Path.Combine(Path.GetTempPath(), "MyIDE", "run");
            ForgetOldRuns(home);
            var folder = Path.Combine(home, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            const string scriptName = ".myide-run.sh";
            File.WriteAllText(Path.Combine(folder, scriptName), string.Join('\n', lines) + "\n", new UTF8Encoding(false));

            ProcessStartInfo start;
            if (wsl)
            {
                start = new ProcessStartInfo("wsl.exe") { WorkingDirectory = directory, UseShellExecute = false };
                if (environment.Distribution.Length > 0)
                {
                    start.ArgumentList.Add("-d");
                    start.ArgumentList.Add(environment.Distribution);
                }
                foreach (var word in new[] { "-e", "bash", "-l", PosixText.ToWsl(Path.Combine(folder, scriptName)) })
                    start.ArgumentList.Add(word);
                LogRunCommand(configuration, debug, ($"[{environment.Name}] {(go && !debug ? buildThere : directoryThere)}", shown));
            }
            else
            {
                var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
                var ssh = Path.Combine(system, "OpenSSH", "ssh.exe") is var own && File.Exists(own) ? own : "ssh.exe";
                // The tar of Windows: another one may take "C:" for the name of a computer.
                var tar = Path.Combine(system, "tar.exe") is var packer && File.Exists(packer) ? packer : "tar.exe";
                var options = (environment.Port != 22 ? $"-p {environment.Port} " : "") +
                              (environment.KeyFile.Length > 0 ? $"-i {Quote}{environment.KeyFile}{Quote} " : "");
                var remote = environment.RemoteDirectory;
                var batch = new[]
                {
                    "@echo off",
                    "chcp 65001 >nul",
                    $"echo Copying the project to {environment.Target}:{remote} ...",
                    $"{Quote}{tar}{Quote} -cf - --exclude .git --exclude .myide -C {Quote}{project.Directory.TrimEnd('\\')}{Quote} . -C {Quote}{folder}{Quote} {scriptName} | " +
                    $"{Quote}{ssh}{Quote} {options}{environment.Target} {Quote}mkdir -p {remote} && tar -xf - -C {remote}{Quote}",
                    "if errorlevel 1 goto failed",
                    $"{Quote}{ssh}{Quote} -t {options}{environment.Target} {Quote}bash -l {remote}/{scriptName}{Quote}",
                    "goto end",
                    ":failed",
                    "echo.",
                    "echo Could not copy the project to the other computer.",
                    "pause",
                    ":end"
                };
                var file = Path.Combine(folder, "run.cmd");
                File.WriteAllText(file, string.Join("\r\n", batch.Select(line => line.Replace("%", "%%"))) + "\r\n", new UTF8Encoding(false));
                start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
                {
                    Arguments = $"/d /c {Quote}{file}{Quote}", WorkingDirectory = project.Directory, UseShellExecute = false
                };
                LogRunCommand(configuration, debug,
                    (project.Directory, $"tar … | ssh {options}{environment.Target} (→ {remote})"),
                    ($"[{environment.Name}] {(go ? buildThere : directoryThere)}", shown));
            }

            if (python is not null)
            {
                StartDebugging(configuration, python, start);
                return;
            }
            if (delve is not null)
            {
                StartDebugging(configuration, delve, start);
                return;
            }
            using var process = Process.Start(start);
            Status.Text = $"{configuration.Name} · 실행 ({environment.Name}): {shown}";
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException
            or System.Net.Sockets.SocketException)
        {
            python?.Stop();
            fail(error.Message);
        }
    }

    // "go install" of Delve inside the distribution, in a console window that stays for the result.
    private void InstallDelveInWsl(RunEnvironment environment, string go)
    {
        try
        {
            var lines = new List<string> { "#!/bin/sh" };
            if (go.Contains('/') && go.LastIndexOf('/') is > 0 and var slash)
                lines.Add($"export PATH={PosixText.QuotePath(go[..slash])}:\"$PATH\"");
            lines.Add($"echo '> {go} install {DelvePackage}'");
            lines.Add($"{PosixText.QuotePath(go)} install {DelvePackage}");
            lines.Add("status=$?");
            lines.Add("if [ $status -eq 0 ]; then printf '\\nDelve is installed: '; ls \"$({0} env GOBIN)\"/dlv 2>/dev/null || ls \"$({0} env GOPATH)\"/bin/dlv; fi"
                .Replace("{0}", PosixText.QuotePath(go)));
            lines.Add("printf '\\n[exit %s] Press Enter to close . . . ' \"$status\"");
            lines.Add("read _");
            var home = Path.Combine(Path.GetTempPath(), "MyIDE", "run");
            ForgetOldRuns(home);
            var folder = Path.Combine(home, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "install-dlv.sh");
            File.WriteAllText(file, string.Join('\n', lines) + "\n", new UTF8Encoding(false));
            var start = new ProcessStartInfo("wsl.exe") { UseShellExecute = false };
            if (environment.Distribution.Length > 0)
            {
                start.ArgumentList.Add("-d");
                start.ArgumentList.Add(environment.Distribution);
            }
            foreach (var word in new[] { "-e", "bash", "-l", PosixText.ToWsl(file) })
                start.ArgumentList.Add(word);
            using var process = Process.Start(start);
            Status.Text = $"WSL에 Delve 설치 중: go install {DelvePackage}";
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, "Delve 설치", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // What the runs of earlier days left in the temporary directory.
    private static void ForgetOldRuns(string home)
    {
        try
        {
            if (!Directory.Exists(home))
                return;
            foreach (var old in Directory.EnumerateDirectories(home))
            {
                if (Directory.GetCreationTimeUtc(old) < DateTime.UtcNow.AddDays(-1))
                    Directory.Delete(old, true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // They stay for another time.
        }
    }

    // dlv inside the distribution: on its PATH, or where "go install" puts programs.
    private static string? FindDelveInWsl(RunEnvironment environment)
    {
        try
        {
            var start = new ProcessStartInfo("wsl.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8
            };
            if (environment.Distribution.Length > 0)
            {
                start.ArgumentList.Add("-d");
                start.ArgumentList.Add(environment.Distribution);
            }
            foreach (var word in new[] { "-e", "bash", "-lc", "command -v dlv || ls ~/go/bin/dlv" })
                start.ArgumentList.Add(word);
            using var process = Process.Start(start);
            if (process is null)
                return null;
            var reading = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(20000))
            {
                process.Kill(true);
                return null;
            }
            var found = reading.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            return found is { Length: > 0 } && found.StartsWith('/') ? found : null;
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or AggregateException)
        {
            return null;
        }
    }
}
