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

    // The debug settings of the projects read so far, by project file, for each configuration.
    private readonly Dictionary<string, Dictionary<string, DebugProfiles>> projectDebugSettings = new(StringComparer.OrdinalIgnoreCase);

    // The configuration and platform chosen in the toolbar.
    private BuildConfiguration? ToolbarConfiguration() =>
        ConfigurationPicker.SelectedItem is SolutionConfiguration selected && PlatformPicker.SelectedItem is string platform
            ? new BuildConfiguration(selected.Name, platform) : null;

    private Dictionary<string, DebugProfiles> DebugSettingsOfProject(string projectPath)
    {
        if (!projectDebugSettings.TryGetValue(projectPath, out var settings))
            projectDebugSettings[projectPath] = settings = ProjectDebugSettings.Read(projectPath);
        return settings;
    }

    // The "디버그" page of a project for a configuration of the solution: what was saved for it,
    // else what was saved for the project before there was one for each configuration.
    private DebugSettings? DebugSettingsOf(ExplorerNode project, BuildConfiguration? configuration)
    {
        if (project.SourceProject is not { } source)
            return null;
        return DebugSettingsOfProject(source.Path).GetValueOrDefault(ProjectDebugSettings.KeyOf(configuration))?.Current
            ?? (project.SolutionEntryId is { } id ? startupProject.Settings.GetValueOrDefault(id) : null);
    }

    // The sets of debug settings the "디버그" page lists for a configuration.
    private DebugProfiles DebugProfilesOf(ExplorerNode project, BuildConfiguration? configuration) =>
        project.SourceProject is { } source &&
        DebugSettingsOfProject(source.Path).GetValueOrDefault(ProjectDebugSettings.KeyOf(configuration)) is { } saved
            ? saved : DebugProfiles.Of(DebugSettingsOf(project, configuration));

    // A project is offered to be run when it builds a program, or when its "디버그" page names one
    // for the configuration of the toolbar, as a library with the program that loads it.
    private bool CanRun(ExplorerNode project) =>
        IsRunnable(project) || DebugSettingsOf(project, ToolbarConfiguration()) is { Executable.Length: > 0 };

    // The list beside the run button follows the configuration of the toolbar.
    private void RefreshStartupChoices()
    {
        if (activeSolution is { } solution)
            ShowStartupChoices(solution, StartupNode());
    }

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
        projectDebugSettings.Clear();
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
        ShowStartupChoices(solution, startup);
        _ = RefreshDevicesAsync();
    }

    // An entry of the list beside the run button; Node is null for "Select ...".
    private sealed record StartupChoice(string Name, ExplorerNode? Node)
    {
        public bool HasNode => Node is not null;
    }

    // The "*" in the box of the startup project: the node of the project is selected in the explorer.
    private void LocateStartupProject(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        StartupPicker.IsDropDownOpen = false;
        if (StartupPicker.SelectedItem is not StartupChoice { Node: { } project } || workspaceRoot is not { } root)
            return;
        // A search shows copies of the nodes: the tree itself is shown again first.
        if (ExplorerSearch.Text.Length > 0)
            ExplorerSearch.Text = "";
        // After the list has closed, which takes the focus back to the box.
        Dispatcher.BeginInvoke(() =>
        {
            if (ChainTo([root]) is { } chain && SelectExplorerChain(chain, focus: true))
                Status.Text = project.PathHint ?? project.Name;
            else
                Status.Text = $"{project.Name} · 솔루션 탐색기에서 찾지 못했습니다.";
        }, System.Windows.Threading.DispatcherPriority.Input);

        List<ExplorerNode>? ChainTo(List<ExplorerNode> chain)
        {
            if (chain[^1] == project)
                return chain;
            foreach (var child in chain[^1].Children)
            {
                if (ChainTo([.. chain, child]) is { } found)
                    return found;
            }
            return null;
        }
    }

    private bool fillingStartupPicker;

    // The list beside the run button: the projects that can be run, and the startup project if it
    // is none of them. With no startup project "Select ..." is shown.
    private void ShowStartupChoices(SolutionStructure solution, ExplorerNode? startup)
    {
        var choices = solution.Projects.Where(project => !project.IsUnloaded && (CanRun(project) || project == startup))
            .OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase)
            .Select(project => new StartupChoice(project.Name, project)).ToList();
        if (startup is null)
            choices.Insert(0, new StartupChoice("Select ...", null));
        fillingStartupPicker = true;
        try
        {
            StartupPicker.ItemsSource = choices;
            StartupPicker.SelectedItem = choices.FirstOrDefault(choice => choice.Node == startup);
        }
        finally
        {
            fillingStartupPicker = false;
        }
    }

    private void StartupPicked(object sender, SelectionChangedEventArgs e)
    {
        if (fillingStartupPicker || StartupPicker.SelectedItem is not StartupChoice { Node: { SolutionEntryId: { } id } node })
            return;
        if (node != StartupNode())
            ChooseStartup(id);
    }

    // The variables by name. One given twice has its last value, and names differ by more than
    // case, as the environment of a process on Windows has it.
    private static Dictionary<string, string> Variables(IEnumerable<KeyValuePair<string, string>> pairs)
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in pairs)
            variables[name] = value;
        return variables;
    }

    private void ShowProjectProperties(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: ExplorerNode node })
            return;
        if (HasFileProperties(node.Original ?? node))
            ShowFileProperties(node.Original ?? node);
        else
            EditProjectProperties(node.Original ?? node, showDebug: false);
    }

    // Whether the node is a project whose "Properties" can be shown now.
    private bool CanEditProperties(ExplorerNode node) =>
        node.SourceProject is { Path: { } projectFile } project && node.SolutionEntryId == project.Id && !node.IsUnloaded &&
        ProjectProperties.Handles(projectFile);

    // The "Properties" window of a project, for the configurations of the solution. What is changed
    // on "일반" is written to the project file; the "디버그" page is kept for each configuration in
    // the .myide directory beside the project file. Gives the debug settings of the configuration of
    // the toolbar as they are after "확인", null when cancelled.
    private DebugSettings? EditProjectProperties(ExplorerNode node, bool showDebug)
    {
        if (node.SolutionEntryId is not { } id || node.SourceProject is not { } project ||
            activeSolution is not { Root.PathHint: { } solutionPath } solution)
            return null;
        var selected = ToolbarConfiguration();
        if (StartupDialogs.EditProperties(this, node.Name, project.Path, solution.Configurations, selected,
                configuration => solution.GetProjectConfiguration(id, configuration),
                configuration => DebugProfilesOf(node, configuration),
                needsProgram: !IsRunnable(node), requireProgram: showDebug && !IsRunnable(node), showDebug)
            is not { } edited)
            return null;

        var stored = new Dictionary<string, DebugProfiles>(DebugSettingsOfProject(project.Path), StringComparer.OrdinalIgnoreCase);
        // What was saved for the project before stands for every configuration it was not saved for.
        var legacy = startupProject.Settings.GetValueOrDefault(id);
        if (legacy is not null)
        {
            foreach (var configuration in solution.Configurations)
            {
                foreach (var platform in configuration.Platforms)
                    stored.TryAdd(ProjectDebugSettings.KeyOf(new BuildConfiguration(configuration.Name, platform)), DebugProfiles.Of(legacy));
            }
            if (selected is null)
                stored.TryAdd(ProjectDebugSettings.KeyOf(null), DebugProfiles.Of(legacy));
        }
        foreach (var (key, settings) in edited.Debug)
        {
            if (settings.IsEmpty)
                stored.Remove(key);
            else
                stored[key] = settings;
        }
        if (ProjectDebugSettings.Save(project.Path, stored))
        {
            projectDebugSettings[project.Path] = stored;
            if (legacy is not null)
            {
                var all = new Dictionary<Guid, DebugSettings>(startupProject.Settings);
                all.Remove(id);
                startupProject = startupProject with { Settings = all };
                startupProject.Save(solutionPath);
            }
        }
        else
            Status.Text = "디버그 설정을 저장할 수 없습니다.";
        if (edited.Changed)
        {
            Status.Text = $"{node.Name} · 프로젝트 속성을 저장했습니다.";
            // What the editors show of the project, as its C++ standard, follows the file.
            foreach (var document in EditorTabs.Items.OfType<TabItem>().Select(tab => tab.Tag).OfType<EditorTab>())
                ApplyEditorSymbols(document);
        }
        RefreshStartupChoices();
        return DebugSettingsOf(node, ToolbarConfiguration());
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
            if (DevicePicker.SelectedItem is not AndroidDevice { Id.Length: > 0, IsPairing: false })
                await RefreshDevicesAsync();
            if (DevicePicker.SelectedItem is AndroidDevice { Id.Length: > 0, IsPairing: false } device)
                await RunOnAndroidAsync(node.Name, project.Path, device, debug);
            else
                MessageBox.Show(this, "실행할 Device 목록이 비어 있습니다.\nAndroid 에뮬레이터를 만들거나 USB 디버깅 또는 무선 디버깅을 켠 기기를 연결한 뒤 다시 실행하세요.",
                    $"{(debug ? "Debug" : "Run")} - {node.Name}", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // settings: a program named on the "디버그" page is what is started. own: for a project that
        // builds its program, the arguments, directory and environment given there.
        var settings = DebugSettingsOf(node, ToolbarConfiguration());
        DebugSettings? own = null;
        if (!IsRunnable(node))
        {
            // Nothing says what to start: the "디버그" page of the properties asks.
            if (settings is null || settings.Executable.Length == 0)
            {
                settings = EditProjectProperties(node, showDebug: true);
                if (settings is null || settings.Executable.Length == 0)
                    return;
            }
        }
        else if (settings is { Executable.Length: 0 })
            (own, settings) = (settings, null);

        // What runs is what is on disk and built from it.
        if (!SaveAllEditors())
            return;
        SolutionBuild.ForgetFailures();
        var built = await RunBuildActionAsync(new MenuItem { Tag = solution.Root, CommandParameter = nameof(ProjectAction.Build) });
        if (closing || activeSolution != solution)
            return;
        // Errors in projects the startup project does not need do not keep it from running.
        if (!built)
        {
            if (!SolutionBuild.BuiltDespiteFailures(id))
                return;
            Status.Text = $"{node.Name}에 필요하지 않은 프로젝트의 빌드 오류는 무시하고 실행합니다.";
        }

        try
        {
            ProcessStartInfo start;
            string shown, directory;
            string debugProgram;
            string[] debugArguments = [];
            IDictionary<string, string> debugEnvironment = new Dictionary<string, string>();
            // An ASP.NET Core project starts in its own directory, with what its launch settings say.
            var web = settings is null && ProjectBuild.IsWebProject(project.Path) ? WebLaunch.Read(project.Path) : null;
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
                debugEnvironment = Variables(settings.Environment);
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
                directory = own is { WorkingDirectory.Length: > 0 }
                    ? Path.GetFullPath(own.WorkingDirectory, Path.GetDirectoryName(project.Path)!)
                    : web is not null ? Path.GetDirectoryName(project.Path)! : Path.GetDirectoryName(target)!;
                debugProgram = target;
                var ownArguments = own is null ? "" : string.Join(' ', own.Arguments.Split(['\r', '\n'],
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                if (own is not null)
                {
                    debugArguments = SplitArguments(ownArguments);
                    debugEnvironment = Variables(own.Environment);
                }
                // A .NET program is a .dll with a host beside it; without the host, dotnet runs it.
                var host = Path.ChangeExtension(target, ".exe");
                var command = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? $"\"{target}\""
                    : File.Exists(host) ? $"\"{host}\"" : $"dotnet \"{target}\"";
                if (ownArguments.Length > 0)
                    command += " " + ownArguments;
                shown = command;
                if (ProjectBuild.IsWindowsProgram(project.Path))
                {
                    start = command.StartsWith("dotnet ", StringComparison.Ordinal)
                        ? new ProcessStartInfo("dotnet", $"\"{target}\" {ownArguments}".TrimEnd())
                        : new ProcessStartInfo(target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? target : host, ownArguments);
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

            if (web is not null)
            {
                // What the "디버그" page gives comes after, so it wins.
                var merged = new Dictionary<string, string>(web.Environment, StringComparer.OrdinalIgnoreCase);
                foreach (var (name, value) in debugEnvironment)
                    merged[name] = value;
                debugEnvironment = merged;
                foreach (var (name, value) in web.Environment)
                    start.Environment[name] = value;
            }
            foreach (var (name, value) in own?.Environment ?? [])
                start.Environment[name] = value;
            if (web?.BrowserUrl is { } page)
                _ = WebLaunch.OpenWhenListeningAsync(page, () => closing);
            if (debug)
            {
                // The debugger of the "디버그" page; Auto: by the project.
                var kind = (settings ?? own)?.Debugger ?? DebuggerType.Auto;
                if (kind == DebuggerType.NativeOnly || kind == DebuggerType.Auto && NativeProject.Is(project.Path))
                    StartNativeDebug(node.Name, debugProgram, debugArguments, directory, debugEnvironment);
                else
                    await StartDotNetDebugAsync(node.Name, debugProgram, debugArguments, directory, debugEnvironment, kind);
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
