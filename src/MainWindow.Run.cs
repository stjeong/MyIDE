using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;

namespace MyIDE;

public partial class MainWindow
{
    public static RoutedCommand RunCommand { get; } = new(nameof(RunCommand), typeof(MainWindow));

    private void CanRunProject(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = (folderProject is not null && hasRunConfiguration || activeSolution is not null && projectOperation is null) &&
                       solutionLoad is null && !closing;

    // Whether the project has a run configuration, as of when the toolbar label was last set.
    private bool hasRunConfiguration;

    private async void RunProject(object sender, ExecutedRoutedEventArgs e)
    {
        if (activeSolution is not null)
            await RunStartupProjectAsync();
        else
            RunSelectedConfiguration();
    }

    // Empty means the python that the PATH leads to; a relative path is relative to the project.
    private static string ResolveInterpreter(string value, string directory, string fallback = "python")
    {
        var interpreter = value.Trim().Trim('"');
        if (interpreter.Length == 0)
            return fallback;
        if (interpreter.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) < 0)
            return interpreter;
        try
        {
            return Path.GetFullPath(interpreter, directory);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            // Left as typed; using it then fails and says so.
            return interpreter;
        }
    }

    // The go or python of this computer that runs the project: go is named by the environment (a
    // configuration of before named it itself), python by the configuration and else by the environment.
    private static string LocalTool(FolderProject project, RunConfiguration? configuration, RunEnvironment environment)
    {
        var own = environment.Type == RunEnvironmentType.Local ? environment.Executable : "";
        var named = configuration?.Interpreter.Trim() ?? "";
        if (project.Type != FolderProjectType.Go)
            return ResolveInterpreter(named.Length > 0 ? named : own, project.Directory);
        // Nothing names it: the go of the PATH, and without one the Go this program installed.
        return own.Length > 0 || named.Length > 0
            ? ResolveInterpreter(own.Length > 0 ? own : named, project.Directory, "go")
            : RunConfigurationsWindow.FindInterpreters(go: true).FirstOrDefault() ?? "go";
    }

    // Runs the script of the configuration in use with its interpreter, in a console window of its own.
    private void RunSelectedConfiguration(bool debug = false)
    {
        if (folderProject is not { } project)
            return;
        var isGo = project.Type == FolderProjectType.Go;
        var kind = isGo ? "Go" : "파이썬";

        var stored = RunConfigurations.Read(project.Directory);
        var configuration = Selected(stored);
        var files = new List<string>();
        if (workspaceRoot is { } root)
            CollectScripts(root, files);
        if (configuration is null)
        {
            // Nothing to run with yet: the user makes a configuration, and it runs when there is one.
            Status.Text = "실행할 구성이 없습니다. 구성을 추가하세요.";
            EditRunConfigurations(this, new RoutedEventArgs());
            if (!ReferenceEquals(folderProject, project))
                return;
            stored = RunConfigurations.Read(project.Directory);
            configuration = Selected(stored);
            if (configuration is null)
                return;
        }

        var script = configuration.Script.Trim().Trim('"');
        if (script.Length == 0)
        {
            // The only Python file of the project is the one meant, and becomes the configuration's script.
            if (files.Count != 1)
            {
                MessageBox.Show(this, files.Count == 0
                        ? $"실행할 파일이 비어 있고, 프로젝트에 {kind} 파일이 없습니다."
                        : $"실행할 파일이 비어 있고, 프로젝트에 {kind} 파일이 {files.Count}개 있습니다.\n구성에서 실행할 파일을 지정하세요.",
                    $"Run - {configuration.Name}", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            script = Path.GetRelativePath(project.Directory, files[0]);
            configuration.Script = script;
            Remember();
        }

        string scriptPath, directory;
        try
        {
            scriptPath = Path.GetFullPath(script, project.Directory);
            var chosen = configuration.WorkingDirectory.Trim().Trim('"');
            directory = chosen.Length == 0 ? Path.GetDirectoryName(scriptPath)! : Path.GetFullPath(chosen, project.Directory);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            Fail(error.Message);
            return;
        }
        if (!File.Exists(scriptPath) && !(isGo && Directory.Exists(scriptPath)))
        {
            Fail($"실행할 파일을 찾을 수 없습니다.\n{scriptPath}");
            return;
        }
        if (!Directory.Exists(directory))
        {
            Fail($"작업 디렉터리를 찾을 수 없습니다.\n{directory}");
            return;
        }

        // What runs is what is on disk, so unsaved changes are saved first.
        var saved = new HashSet<object>();
        foreach (var open in AllTabs().Select(tab => tab.Tag).OfType<EditorTab>().ToArray())
        {
            if (open.Editor.IsModified && saved.Add(open.Editor.Document) && !SaveEditorFile(open))
                return;
        }

        // Where it runs, and the go or python of that place.
        var environment = RunEnvironments.Read(project.Directory).Current;
        if (environment.Type != RunEnvironmentType.Local)
        {
            RunRemote(project, configuration, environment, scriptPath, directory, debug, Fail);
            return;
        }
        var interpreter = LocalTool(project, configuration, environment);
        if (isGo)
        {
            RunGo(configuration, interpreter, scriptPath, directory, debug, Fail);
            return;
        }
        // Through the command interpreter, so the window stays open for the output after the script ends.
        // With /s it takes everything between the outermost quotes as the command line.
        PythonDebugger? session = null;
        if (debug)
        {
            try
            {
                session = new PythonDebugger();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
            {
                Fail(error.Message);
                return;
            }
        }
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
        {
            Arguments = $"/d /s /c {Quote}{Quote}{interpreter}{Quote} {session?.CommandPrefix}{Quote}{scriptPath}{Quote} " +
                        $"{configuration.Parameters.Trim()} & echo. & pause{Quote}",
            WorkingDirectory = directory,
            UseShellExecute = false
        };
        foreach (var pair in configuration.Environment.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = pair.IndexOf('=');
            if (equals > 0)
                start.Environment[pair[..equals].Trim()] = pair[(equals + 1)..];
        }
        LogRunCommand(configuration, debug,
            (directory, $"{Quote}{interpreter}{Quote} {session?.CommandPrefix}{Quote}{scriptPath}{Quote} {configuration.Parameters.Trim()}"));
        if (session is not null)
        {
            start.Environment[PythonDebugger.TokenVariable] = session.Token;
            StartDebugging(configuration, session, start);
            return;
        }
        try
        {
            using var process = Process.Start(start);
            Status.Text = $"{configuration.Name} · 실행: {interpreter} {scriptPath}";
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            Fail(error.Message);
        }

        void Remember()
        {
            try
            {
                stored.Save(project.Directory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // It still runs; the change is only not remembered.
                Trace.TraceWarning("Could not save the run configurations: {0}", error.Message);
            }
            ShowRunConfigurationName();
        }

        void Fail(string message)
        {
            Status.Text = $"{configuration.Name} · 실행하지 못했습니다.";
            MessageBox.Show(this, message, $"Run - {configuration.Name}", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        static RunConfiguration? Selected(RunConfigurations stored) =>
            stored.Items.FirstOrDefault(item => item.Name.Length > 0 && item.Name == stored.Selected);

        // Files that can be run: type stubs (.pyi) cannot.
        void CollectScripts(ExplorerNode node, List<string> files)
        {
            // A virtual environment holds the scripts of its packages, not those of the project.
            if (node is { IsFolder: true, DirectoryPath: { } folder } && File.Exists(Path.Combine(folder, "pyvenv.cfg")))
                return;
            if (node.PathHint is { } file && (isGo
                    ? Path.GetExtension(file).Equals(".go", StringComparison.OrdinalIgnoreCase) &&
                      !file.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase)
                    : Path.GetExtension(file).ToLowerInvariant() is ".py" or ".pyw"))
                files.Add(file);
            foreach (var child in node.Children)
                CollectScripts(child, files);
        }
    }
}
