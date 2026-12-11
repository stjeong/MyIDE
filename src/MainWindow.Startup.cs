using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace MyIDE;

// The startup project of a solution: what F5 and Ctrl+F5 build and start. It is the project chosen
// with "Set as Startup Project", or else the last project of the solution that builds a program.
public partial class MainWindow
{
    private StartupProject startupProject = new(null, []);

    private static bool IsRunnable(ExplorerNode project) => project.ProjectKind == "Exe";

    private ExplorerNode? StartupNode()
    {
        if (activeSolution is not { } solution)
            return null;
        var projects = solution.Projects.Where(project => !project.IsUnloaded).ToList();
        return projects.FirstOrDefault(project => startupProject.Project is { } id && project.SolutionEntryId == id)
            ?? projects.LastOrDefault(IsRunnable);
    }

    // Reads what was chosen for the solution that has just been opened.
    private void LoadStartupProject()
    {
        startupProject = activeSolution?.Root.PathHint is { } path ? StartupProject.Read(path) : new StartupProject(null, []);
        MarkStartupProject();
    }

    // The startup project is the one shown in bold.
    private void MarkStartupProject()
    {
        if (activeSolution is not { } solution)
            return;
        var startup = StartupNode();
        foreach (var project in solution.Projects)
            project.SetStartup(project == startup);
        if (ExplorerFiltered)
            ApplyExplorerSearch();
        _ = RefreshDevicesAsync();
    }

    private void SetStartupProject(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: ExplorerNode node } || node.SolutionEntryId is not { } id)
            return;
        ChooseStartup(id);
    }

    private void ChooseStartup(Guid id)
    {
        startupProject = startupProject with { Project = id };
        MarkStartupProject();
        if (activeSolution?.Root.PathHint is { } path && !startupProject.Save(path))
            Status.Text = "Startup 프로젝트를 저장할 수 없습니다.";
    }

    // Saves every file that is being edited; false when one could not be saved.
    private bool SaveAllEditors()
    {
        var saved = new HashSet<object>();
        foreach (var open in AllTabs().Select(tab => tab.Tag).OfType<EditorTab>().ToArray())
        {
            if (open.Editor.IsModified && saved.Add(open.Editor.Document) && !SaveEditorFile(open))
                return false;
        }
        return true;
    }

    // Builds the solution and starts its startup project; debug: under a debugger, which is
    // netcoredbg for a .NET (Core) program and FxDebug of this program for a .NET Framework one.
    private async Task RunStartupProjectAsync(bool debug = false)
    {
        if (debugger is not null)
            return;
        if (activeSolution is not { Root.PathHint: { } solutionPath } solution || projectOperation is not null ||
            solutionLoad is not null || renaming || closing)
            return;

        var node = StartupNode();
        if (node is null)
        {
            var projects = solution.Projects.Where(project => !project.IsUnloaded).ToList();
            if (projects.Count == 0)
            {
                Status.Text = "실행할 프로젝트가 없습니다.";
                return;
            }
            node = StartupDialogs.ChooseProject(this, projects);
            if (node?.SolutionEntryId is not { } chosen)
                return;
            ChooseStartup(chosen);
        }
        if (node.SolutionEntryId is not { } id || node.SourceProject is not { } project)
            return;

        // A .NET MAUI project with a device chosen in the toolbar is installed and started there.
        // Without one it is not started at all: it is not a program of this computer.
        if (DevicePicker.Visibility == Visibility.Visible)
        {
            if (DevicePicker.SelectedItem is not AndroidDevice { Id.Length: > 0 })
                await RefreshDevicesAsync();
            if (DevicePicker.SelectedItem is AndroidDevice { Id.Length: > 0 } device)
                await RunOnAndroidAsync(node.Name, project.Path, device, debug);
            else
                MessageBox.Show(this, "실행할 Device 목록이 비어 있습니다.\nAndroid 에뮬레이터를 만들거나 USB 디버깅을 켠 기기를 연결한 뒤 다시 실행하세요.",
                    $"{(debug ? "Debug" : "Run")} - {node.Name}", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        DebugSettings? settings = null;
        if (!IsRunnable(node))
        {
            settings = startupProject.Settings.GetValueOrDefault(id);
            if (settings is null || settings.Executable.Length == 0)
            {
                settings = StartupDialogs.EditSettings(this, node.Name, settings ?? DebugSettings.Empty,
                    Path.GetDirectoryName(project.Path) ?? "");
                if (settings is null)
                    return;
                startupProject = startupProject with
                {
                    Settings = new Dictionary<Guid, DebugSettings>(startupProject.Settings) { [id] = settings }
                };
                if (!startupProject.Save(solutionPath))
                    Status.Text = "디버그 설정을 저장할 수 없습니다.";
            }
        }

        // What runs is what is on disk and built from it.
        if (!SaveAllEditors())
            return;
        if (!await RunBuildActionAsync(new MenuItem { Tag = solution.Root, CommandParameter = nameof(ProjectAction.Build) }) ||
            closing || activeSolution != solution)
            return;

        try
        {
            ProcessStartInfo start;
            string shown, directory;
            string debugProgram;
            string[] debugArguments = [];
            IDictionary<string, string> debugEnvironment = new Dictionary<string, string>();
            if (settings is not null)
            {
                var projectDirectory = Path.GetDirectoryName(project.Path)!;
                var program = Path.GetFullPath(settings.Executable, projectDirectory);
                directory = settings.WorkingDirectory.Length > 0
                    ? Path.GetFullPath(settings.WorkingDirectory, projectDirectory) : Path.GetDirectoryName(program)!;
                // The lines of the box are one command line.
                var arguments = string.Join(' ', settings.Arguments.Split(['\r', '\n'],
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                start = new ProcessStartInfo(program, arguments) { WorkingDirectory = directory, UseShellExecute = false };
                foreach (var (name, value) in settings.Environment)
                    start.Environment[name] = value;
                shown = $"\"{program}\" {arguments}".TrimEnd();
                debugProgram = program;
                debugArguments = SplitArguments(arguments);
                debugEnvironment = settings.Environment.ToDictionary(pair => pair.Key, pair => pair.Value);
            }
            else
            {
                var configuration = ConfigurationPicker.SelectedItem is SolutionConfiguration selected &&
                    PlatformPicker.SelectedItem is string platform
                    ? solution.GetProjectConfiguration(id, new BuildConfiguration(selected.Name, platform)) : null;
                Status.Text = $"{node.Name} · 실행 파일을 찾는 중…";
                var target = await Task.Run(() => SolutionLoader.TargetPathAsync(project.Path, solutionPath, configuration,
                    CancellationToken.None));
                if (closing)
                    return;
                if (target is null || !File.Exists(target))
                {
                    Status.Text = $"{node.Name} · 빌드된 실행 파일을 찾을 수 없습니다." + (target is null ? "" : $" ({target})");
                    return;
                }
                directory = Path.GetDirectoryName(target)!;
                debugProgram = target;
                // A .NET program is a .dll with a host beside it; without the host, dotnet runs it.
                var host = Path.ChangeExtension(target, ".exe");
                var command = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? $"\"{target}\""
                    : File.Exists(host) ? $"\"{host}\"" : $"dotnet \"{target}\"";
                shown = command;
                if (ProjectBuild.IsWindowsProgram(project.Path))
                {
                    start = command.StartsWith("dotnet ", StringComparison.Ordinal)
                        ? new ProcessStartInfo("dotnet", $"\"{target}\"") : new ProcessStartInfo(command.Trim('"'));
                    start.WorkingDirectory = directory;
                    start.UseShellExecute = false;
                }
                else
                {
                    // Through the command interpreter, so the console stays open after the program ends.
                    start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
                    {
                        Arguments = $"/d /s /c \"{command} & echo. & pause\"", WorkingDirectory = directory, UseShellExecute = false
                    };
                }
            }

            if (debug)
            {
                await StartDotNetDebugAsync(node.Name, debugProgram, debugArguments, directory, debugEnvironment);
                return;
            }

            var text = new StringBuilder();
            if (BuildOutput.Text.Length > 0 && !BuildOutput.Text.EndsWith('\n'))
                text.AppendLine();
            text.AppendLine($"------ Run: {node.Name} · {DateTime.Now:HH:mm:ss} ------");
            text.AppendLine($"{directory}> {shown}");
            BuildOutput.AppendText(text.ToString());
            BuildOutput.ScrollToEnd();
            using var process = Process.Start(start);
            Status.Text = $"{node.Name} · 실행: {shown}";
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException)
        {
            Status.Text = $"{node.Name} · 실행 실패";
            MessageBox.Show(this, error.Message, $"Run - {node.Name}", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
