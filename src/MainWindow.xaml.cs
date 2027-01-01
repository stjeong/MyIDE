using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace MyIDE;

public partial class MainWindow : Window
{
    private enum DockPosition { Left, Right, Floating }

    private DockPosition dockPosition = DockPosition.Right;
    private DockPosition lastDock = DockPosition.Right;
    private Window? floatingWindow;
    private double dockWidth = 340;
    private bool closing;
    private CancellationTokenSource? solutionLoad;
    private readonly RecentSolutions recentSolutions;
    private readonly string settingsPath;
    private AppSettings settings;

    public MainWindow() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIDE"))
    {
    }

    internal MainWindow(string settingsDirectory)
    {
        recentSolutions = new RecentSolutions(Path.Combine(settingsDirectory, "recent-solutions.json"));
        settingsPath = Path.Combine(settingsDirectory, "settings.json");
        AppLog.Start(Path.Combine(settingsDirectory, "myide.log"));
        settings = AppSettings.Load(settingsPath);
        ApplyTabSettings();
        // The XAML looks its colors up by name, so they have to exist before it loads.
        Theme.Apply(settings.DarkTheme, SyntaxColors());
        InitializeComponent();
        WebLinks.Attach(BuildOutput);
        WatchExplorerFilter();
        Title = AppTitle;
        SourceInitialized += (_, _) => Theme.ApplyTitleBar(this);
        SourceInitialized += (_, _) => FollowDeskInfoTheme();
        AcceptFileDrops();
        PreviewKeyDown += DebugKeyDown;
        problems.CollectionChanged += (_, _) => MarkProblemsSoon();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                e.Handled = true;
                ShowFindInFiles();
            }
        };
        ShowThemeChoice();
        EditorTabs.SelectionChanged += (_, e) =>
        {
            // Not what a list inside a tab selects; and once the tab has its file and project.
            if (e.OriginalSource == EditorTabs)
            {
                Dispatcher.BeginInvoke(TrackActiveItem, DispatcherPriority.Background);
                ScheduleReferenceLenses();
            }
        };
        WrapBuildOutput.IsChecked = settings.WrapBuildOutput;
        BuildOutput.TextWrapping = settings.WrapBuildOutput ? TextWrapping.Wrap : TextWrapping.NoWrap;
        ShowProjectProblems.IsChecked = settings.ShowProjectProblems;
        ShowErrorProblems.IsChecked = settings.ShowErrorProblems;
        ShowWarningProblems.IsChecked = settings.ShowWarningProblems;
        FilterProblems(ErrorList, new RoutedEventArgs());
        RefreshRecentSolutionsMenu();
        DpiChanged += (_, _) => InvalidateDpiLayout();
        Loaded += OpenStartupSolution;
        Loaded += (_, _) => StartUpdateChecks();
        Loaded += (_, _) => LoadExtensions(report: false);
        Loaded += (_, _) => StartExternalChangeChecks();
        // What the status bar tells of that failed is kept in the log, and so is what nobody handled.
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))
            ?.AddValueChanged(Status, (_, _) => AppLog.Status(Status.Text));
        Dispatcher.UnhandledException += (_, args) => AppLog.Error("처리되지 않은 예외", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => AppLog.Error("처리되지 않은 예외 (종료)", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) => AppLog.Error("관찰되지 않은 작업 예외", args.Exception);
        ListenForExitAll();
        // Commits, checkouts and external edits happen while another window is active.
        Activated += (_, _) => RefreshGitStatus();
        Closing += (_, args) =>
        {
            if (!CanCloseEditors())
            {
                args.Cancel = true;
                return;
            }
            SaveWorkspaceTree();
            closing = true;
            debugger?.Stop();
            CloseFloatingTabs();
            CloseFindWindow();
            projectOperation?.Cancel();
            CancelEditorSymbolEvaluation();
            DisposeEditors();
            solutionLoad?.Cancel();
        };
    }

    private async void OpenStartupSolution(object sender, RoutedEventArgs e)
    {
        Loaded -= OpenStartupSolution;
        await LoadStartupSolutionAsync(Environment.GetCommandLineArgs());
    }

    private async Task LoadStartupSolutionAsync(string[] args)
    {
        // The path of a solution or folder, and for a folder what kind of project it is to be.
        if (args.Length is 2 or 3)
        {
            if (args.Length == 3 && Enum.TryParse<FolderProjectType>(args[2], out var type) && Directory.Exists(args[1]))
                await LoadFolderAsync(args[1], type);
            else if (TomlFolder(args[1]) is { } folder)
            {
                // A .toml file (pyproject.toml, Cargo.toml, …) stands for the folder it is in: that
                // folder opens as a project, with the file in an editor.
                await LoadFolderAsync(folder, null);
                if (folderProject is not null && !closing)
                    await OpenEditorAsync(Path.GetFullPath(args[1]), null);
            }
            else
                await OpenProjectAsync(args[1]);
            return;
        }

        if (TakeSession() is { } restored)
        {
            await OpenProjectAsync(restored);
            return;
        }

        if (settings.OpenLastSolutionOnStartup && recentSolutions.Paths.FirstOrDefault() is { } path &&
            (File.Exists(path) || Directory.Exists(path)))
            await OpenProjectAsync(path);
    }

    // The folder of a .toml file that exists, or null for any other path.
    private static string? TomlFolder(string path)
    {
        try
        {
            return Path.GetExtension(path).Equals(".toml", StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                ? Path.GetDirectoryName(Path.GetFullPath(path)) : null;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private Dictionary<string, string>? SyntaxColors() => settings.DarkTheme ? settings.DarkColors : settings.LightColors;

    private void ShowSettings(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(settings.OpenLastSolutionOnStartup, settings.DarkTheme, SyntaxColors(),
            EditorLanguages.Resolve(settings), settings.EditorPaddingLeft, settings.EditorPaddingRight) { Owner = this, UseMsBuildServer = settings.UseMsBuildServer, TrackActiveItem = settings.TrackActiveItem, AllowXsltScripts = settings.AllowXsltScripts, BuildVerbosity = settings.BuildVerbosity, NewFileEncoding = settings.NewFileEncoding };
        if (dialog.ShowDialog() != true)
            return;

        var colors = dialog.Colors;
        var updated = settings with
        {
            OpenLastSolutionOnStartup = dialog.OpenLastSolution, Languages = dialog.Languages,
            EditorPaddingLeft = dialog.PaddingLeft, EditorPaddingRight = dialog.PaddingRight,
            UseMsBuildServer = dialog.UseMsBuildServer, TrackActiveItem = dialog.TrackActiveItem,
            AllowXsltScripts = dialog.AllowXsltScripts, BuildVerbosity = dialog.BuildVerbosity, NewFileEncoding = dialog.NewFileEncoding
        };
        updated = settings.DarkTheme ? updated with { DarkColors = colors } : updated with { LightColors = colors };
        try
        {
            updated.Save(settingsPath);
            settings = updated;
            ApplyTabSettings();
            TrackActiveItem();
            ApplyTheme();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, "설정 저장", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // The editors of a language share one set of options, so a change here reaches those that are open too.
    private void ApplyTabSettings()
    {
        EditorLanguages.Apply(settings);
        ProjectBuild.UseMsBuildServer = settings.UseMsBuildServer;
        ProjectBuild.Verbosity = settings.BuildVerbosity ?? "Minimal";
        NewFileEncoding.Current = NewFileEncoding.Known(settings.NewFileEncoding);
    }

    private void ApplyTheme()
    {
        Theme.Apply(settings.DarkTheme, SyntaxColors());
        // Syntax and diff colors are drawn by the editors themselves rather than taken from resources.
        foreach (var tab in AllTabs())
        {
            (tab.Tag as EditorTab)?.Editor.TextArea.TextView.Redraw();
            (tab.Content as DiffView ?? (tab.Content as FileDiffView)?.Diff)?.Redraw();
        }
    }

    private void SaveTheme()
    {
        try
        {
            settings.Save(settingsPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = $"테마 설정을 저장할 수 없습니다. · {error.Message}";
        }
    }

    private void InvalidateDpiLayout()
    {
        Workspace.InvalidateMeasure();
        Explorer.InvalidateMeasure();
        SolutionTree.InvalidateMeasure();
    }

    private void CanOpen(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = solutionLoad is null && !renaming;

    private async void CreateProject(object sender, ExecutedRoutedEventArgs e)
    {
        // Proposed beside what is selected in the Solution Explorer; with nothing selected, beside the solution.
        var selected = (SolutionTree.SelectedItem as ExplorerNode) is { } shown ? shown.Original ?? shown : null;
        var beside = selected switch
        {
            null => null,
            { DirectoryPath: { } folder } => folder,
            { PathHint: { } hint } => Directory.Exists(hint) ? hint : Path.GetDirectoryName(hint),
            _ => null
        };
        beside ??= workspaceRoot?.PathHint is { } root ? Directory.Exists(root) ? root : Path.GetDirectoryName(root) : null;
        var dialog = new NewProjectWindow(beside) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.SolutionPath is { } path)
            await OpenRequestedAsync(path, dialog.FolderType);
    }

    private void CanCloseSolution(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = !renaming && (solutionLoad is not null || SolutionTree.ItemsSource is not null);

    private void CloseSolution(object sender, ExecutedRoutedEventArgs e) => TryCloseSolution();

    // Closes what is open, with its editors, and empties the panes that told of it. false: the user
    // gave up at the question about unsaved changes, and everything stays as it is.
    private bool TryCloseSolution()
    {
        if (!CanCloseEditors())
            return false;
        // Before the tabs go: the files that are open are kept for the next time.
        var stateSaved = SaveWorkspaceTree();
        var load = solutionLoad;
        solutionLoad = null;
        ShowLoadCursor();
        load?.Cancel();
        debugger?.Stop();
        workspaceRoot = null;
        activeSolution = null;
        folderProject = null;
        Breakpoints.Open(null);
        OpenWatches(null);
        CppIndex.SetHome(null);
        pendingSelection = null;
        SolutionTree.ItemsSource = null;
        ExplorerSearch.Clear();
        UpdateExplorerName();
        CloseAllTabs();
        BuildOutput.Clear();
        ResetProblems();
        ClearDebugState();
        RefreshGitStatus();
        SetSolutionConfigurations([], null);
        UpdateEditorVisibility();
        Title = AppTitle;
        Status.Text = stateSaved ? "준비" : "솔루션 탐색기 상태를 저장할 수 없습니다.";
        RefreshRecentSolutionsMenu();
        CommandManager.InvalidateRequerySuggested();
        return true;
    }

    // Every tab, also those in windows of their own, without asking: the question about unsaved
    // changes has been answered.
    private void CloseAllTabs()
    {
        foreach (var tab in AllTabs().ToArray())
        {
            // Out of the list first, so the window's Closing handler leaves the tab alone.
            var floating = floatingTabs.Remove(tab, out var window);
            RepositoryTabClosed(tab);
            (tab.Tag as EditorTab)?.CSharp?.Dispose();
            if (floating)
                window!.Close();
            else
                EditorTabs.Items.Remove(tab);
        }
    }

    private void RefreshRecentSolutionsMenu()
    {
        RecentSolutionsMenu.Items.Clear();
        foreach (var path in recentSolutions.Paths)
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = path }
            };
            item.Click += async (_, _) =>
            {
                if (!renaming)
                    await OpenRequestedAsync(path);
            };
            RecentSolutionsMenu.Items.Add(item);
        }
        RecentSolutionsMenu.IsEnabled = solutionLoad is null && recentSolutions.Paths.Count > 0;
    }

    private async void OpenSolution(object sender, ExecutedRoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "솔루션 열기",
            Filter = "솔루션 및 프로젝트 (*.sln;*.csproj;*.vcxproj)|*.sln;*.csproj;*.vcxproj|Visual Studio 솔루션 (*.sln)|*.sln|" +
                     "프로젝트 (*.csproj;*.vcxproj)|*.csproj;*.vcxproj",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            await OpenRequestedAsync(dialog.FileName);
    }

    // An hourglass over the whole window for as long as a solution or a folder is being loaded.
    private void ShowLoadCursor()
    {
        var loading = solutionLoad is not null && !closing;
        ForceCursor = loading;
        Cursor = loading ? Cursors.Wait : null;
    }

    private async Task LoadSolutionAsync(string path)
    {
        if (solutionLoad is not null || closing)
            return;

        using var load = new CancellationTokenSource();
        solutionLoad = load;
        ShowLoadCursor();
        var token = load.Token;
        RecentSolutionsMenu.IsEnabled = false;
        CommandManager.InvalidateRequerySuggested();
        Status.Text = $"{Path.GetFileName(path)} 읽는 중…";
        ExplorerNode? loadingRoot = null;
        try
        {
            // What the .gitignore files leave out is not shown in the tree either.
            var ignore = new GitIgnore(Path.GetDirectoryName(Path.GetFullPath(path))!);
            // Taken before the file is read: a change made while it loads is noticed afterwards.
            var written = DiskStamp(path);
            var solution = await Task.Run(async () =>
            {
                var read = await SolutionLoader.ReadSolutionAsync(path, token);
                ignore.Filter(read.Root.Children);
                // The first time, the projects Visual Studio has unloaded are taken over and saved, be
                // they none, so that its settings are not read again.
                var solutionFile = read.Root.PathHint!;
                if (UnloadedProjects.Read(solutionFile) is not { } unloaded)
                {
                    unloaded = UnloadedProjects.ReadVisualStudio(solutionFile) is { } known
                        ? known.Intersect(read.Projects.Select(project => project.SolutionEntryId).OfType<Guid>()).ToHashSet()
                        : null;
                    if (unloaded is not null)
                        UnloadedProjects.Save(solutionFile, unloaded);
                }
                else if (!UnloadedProjects.KnowsNative(solutionFile) &&
                         read.Projects.Where(project => project.PathHint is { } file && NativeProject.Is(file))
                             .Select(project => project.SolutionEntryId).OfType<Guid>().ToHashSet() is { Count: > 0 } native &&
                         UnloadedProjects.ReadVisualStudio(solutionFile) is { } known)
                {
                    // Saved before C++ projects were shown: those Visual Studio has unloaded are taken over now.
                    unloaded.UnionWith(known.Intersect(native));
                    UnloadedProjects.Save(solutionFile, unloaded);
                }
                foreach (var project in read.Projects.Where(project =>
                             project.SolutionEntryId is { } id && unloaded?.Contains(id) == true))
                    project.SetUnloaded(true);
                return read;
            }, token);
            token.ThrowIfCancellationRequested();
            var stateSaved = SaveWorkspaceTree();
            var savedState = WorkspaceState.Read(solution.Root.PathHint!);
            folderProject = null;
            // The breakpoints of a solution are kept beside it, as those of a folder project are.
            Breakpoints.Open(Path.GetDirectoryName(solution.Root.PathHint!));
            OpenWatches(Path.GetDirectoryName(solution.Root.PathHint!));
            CppIndex.SetHome(Path.GetDirectoryName(solution.Root.PathHint!));
            InitializeWorkspaceTree(solution.Root, savedState);
            WindowPlacement.Restore(solution.Root.PathHint!, this);
            activeSolution = solution;
            solutionStamp = StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(path), solution.Root.PathHint) ? written : DiskStamp(solution.Root.PathHint!);
            editorsNotRestored = solution.Root.PathHint;
            LoadStartupProject();
            UpdateExplorerName();
            SetSolutionConfigurations(solution.Configurations, savedState);
            ExplorerSearch.Clear();
            SolutionTree.ItemsSource = new[] { solution.Root };
            // The solution node shows the hourglass until every project below it has been analyzed.
            loadingRoot = solution.Root;
            loadingRoot.SetLoading(true);
            RefreshGitStatus();
            Title = $"{AppTitle} · {solution.Root.Name}";
            WorkArea.Visibility = Visibility.Collapsed;
            Status.Text = $"{solution.Projects.Count}개 C# 프로젝트 · 파일 분석 중…";
            var historySaved = recentSolutions.Record(solution.Root.PathHint!);

            await Dispatcher.Yield(DispatcherPriority.Background);
            token.ThrowIfCancellationRequested();
            if (floatingWindow is not null && IsActive)
                floatingWindow.Activate();
            if (!RestoreExplorerSelection(focus: true))
                FocusSolutionTree(solution.Root);
            var failures = await Task.Run(() => SolutionLoader.LoadProjectsAsync(solution,
                project => Dispatcher.InvokeAsync(() => project.SetLoading(true),
                    DispatcherPriority.Background, token).Task,
                (project, loaded) =>
                {
                    var children = ignore.Filter(loaded);
                    return Dispatcher.InvokeAsync(() =>
                {
                    RestoreTreeChildren(project, children);
                    project.SetChildren(children);
                    project.SetLoading(false);
                    if (ExplorerFiltered)
                        ApplyExplorerSearch();
                    RefreshGitStatus();
                    if (pendingSelection?.StartsWith(project.WorkspaceKey + "/", StringComparison.Ordinal) == true)
                        RestoreExplorerSelection(SolutionTree.IsKeyboardFocusWithin);
                }, DispatcherPriority.Background, token).Task;
                },
                token), token);
            token.ThrowIfCancellationRequested();
            RestoreExplorerSelection(SolutionTree.IsKeyboardFocusWithin);
            pendingSelection = null;
            await RestoreOpenEditorsAsync(solution.Root.PathHint!, token);
            token.ThrowIfCancellationRequested();
            Status.Text = $"{solution.Projects.Count}개 C# 프로젝트 · 읽기 실패 {failures}개";
            // The list of a solution opened before is not this one's.
            ResetProblems();
            RestoreProblems(solution.Root.PathHint!);
            if (failures > 0)
            {
                ShowBottomPane(findResults: false);
                ErrorListTab.IsChecked = true;
            }
            if (!historySaved)
                Status.Text += " · 최근 솔루션 저장 실패";
            if (!stateSaved)
                Status.Text += " · 이전 솔루션 탐색기 상태 저장 실패";
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Status.Text = "솔루션을 열 수 없습니다.";
            MessageBox.Show(this, error.Message, "솔루션 열기", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            loadingRoot?.SetLoading(false);
            if (solutionLoad == load)
            {
                solutionLoad = null;
                if (!closing)
                {
                    RefreshRecentSolutionsMenu();
                    CommandManager.InvalidateRequerySuggested();
                }
            }
            ShowLoadCursor();
        }
    }

    // The project that is open when it is a folder rather than a solution.
    private FolderProject? folderProject;

    // A path in the directory of what is open: the solution file, or a name that stands for the folder.
    private string? WorkspacePath => folderProject?.StatePath ?? workspaceRoot?.PathHint;

    private string ExplorerName => folderProject is null ? "솔루션 탐색기" : "프로젝트";

    private void UpdateExplorerName()
    {
        ExplorerTab.Content = ExplorerName;
        ExplorerTitle.Text = ExplorerName;
        if (floatingWindow is { } window)
            window.Title = ExplorerName;
    }

    private async void OpenFolderProject(object sender, RoutedEventArgs e)
    {
        if (solutionLoad is not null || renaming)
            return;

        var dialog = new OpenFolderWindow { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Directory is { } directory)
            await OpenRequestedAsync(directory, dialog.ProjectType);
    }

    // Opens what the user asked for. With a solution or folder open already, in another window of
    // MyIDE if the user says so; otherwise what is open is closed first.
    private async Task OpenRequestedAsync(string path, FolderProjectType? type = null)
    {
        if (SolutionOf(path) is not { } resolved)
            return;
        path = resolved;
        if (IsTextDocument(path))
        {
            await OpenEditorAsync(path, null);
            return;
        }
        if (workspaceRoot is not null || solutionLoad is not null)
        {
            var answer = ThemedQuestion.Ask(this, "MyIDE", "새로운 MyIDE 창을 띄워 여시겠습니까?", path);
            if (answer == true)
            {
                try
                {
                    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                    start.ArgumentList.Add(path);
                    if (type is { } kind && Directory.Exists(path))
                        start.ArgumentList.Add(kind.ToString());
                    Process.Start(start)?.Dispose();
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    MessageBox.Show(this, error.Message, "MyIDE", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                return;
            }
            if (answer is null || !TryCloseSolution())
                return;
        }

        if (type is not null && Directory.Exists(path))
            await LoadFolderAsync(path, type);
        else
            await OpenProjectAsync(path);
    }

    // A Markdown file is not a project: it opens as text in an editor, beside whatever is open.
    private static bool IsTextDocument(string path) =>
        Path.GetExtension(path).Equals(".md", StringComparison.OrdinalIgnoreCase) && File.Exists(path);

    // A directory opens as a folder project, a Markdown file in an editor, anything else as a solution file.
    private Task OpenProjectAsync(string path) =>
        Directory.Exists(path) ? LoadFolderAsync(path, null)
        : IsTextDocument(path) ? OpenEditorAsync(Path.GetFullPath(path), null)
        : SolutionOf(path) is { } solution ? LoadSolutionAsync(solution) : Task.CompletedTask;

    // What is opened for the path: for a project file the solution that has it, found in the
    // folders above it or made now where the user says. null: the user gave up making one.
    private string? SolutionOf(string path)
    {
        if (!ProjectSolution.IsProjectFile(path) || !File.Exists(path))
            return path;
        path = Path.GetFullPath(path);
        if (ProjectSolution.FindRegistering(path) is { } found)
        {
            Status.Text = $"{Path.GetFileName(path)} · {found}";
            return found;
        }
        return ProjectSolution.AskAndCreate(this, path);
    }

    // type: null keeps the type the folder was opened with before.
    private async Task LoadFolderAsync(string directory, FolderProjectType? type)
    {
        if (solutionLoad is not null || closing)
            return;

        using var load = new CancellationTokenSource();
        solutionLoad = load;
        ShowLoadCursor();
        var token = load.Token;
        RecentSolutionsMenu.IsEnabled = false;
        CommandManager.InvalidateRequerySuggested();
        Status.Text = $"{directory} 읽는 중…";
        try
        {
            var (project, root, files) = await Task.Run(() =>
            {
                var opened = FolderProject.Open(directory, type);
                var (tree, count) = opened.ReadTree(token);
                return (opened, tree, count);
            }, token);
            token.ThrowIfCancellationRequested();
            var stateSaved = SaveWorkspaceTree();
            activeSolution = null;
            folderProject = project;
            editorsNotRestored = project.StatePath;
            Breakpoints.Open(project.Directory);
            OpenWatches(project.Directory);
            CppIndex.SetHome(project.Directory);
            InitializeWorkspaceTree(root, WorkspaceState.Read(project.StatePath));
            WindowPlacement.Restore(project.StatePath, this);
            SetSolutionConfigurations([], null);
            ExplorerSearch.Clear();
            SolutionTree.ItemsSource = new[] { root };
            UpdateExplorerName();
            RefreshGitStatus();
            Title = $"{AppTitle} · {project.Name}";
            WorkArea.Visibility = Visibility.Collapsed;
            var historySaved = recentSolutions.Record(project.Directory);

            await Dispatcher.Yield(DispatcherPriority.Background);
            token.ThrowIfCancellationRequested();
            if (floatingWindow is not null && IsActive)
                floatingWindow.Activate();
            if (!RestoreExplorerSelection(focus: true))
                FocusSolutionTree(root);
            pendingSelection = null;
            await RestoreOpenEditorsAsync(project.StatePath, token);
            token.ThrowIfCancellationRequested();
            RestoreProblems(project.StatePath);
            Status.Text = $"{project.Name} · {project.TypeName} · 파일 {files}개";
            if (!historySaved)
                Status.Text += " · 최근 프로젝트 저장 실패";
            if (!stateSaved)
                Status.Text += " · 이전 탐색기 상태 저장 실패";
        }
        catch (Exception) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status.Text = "폴더를 열 수 없습니다.";
            MessageBox.Show(this, error.Message, "프로젝트 열기", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (solutionLoad == load)
            {
                solutionLoad = null;
                if (!closing)
                {
                    RefreshRecentSolutionsMenu();
                    CommandManager.InvalidateRequerySuggested();
                }
            }
            ShowLoadCursor();
        }
    }

    private void FocusSolutionTree(ExplorerNode root)
    {
        SolutionTree.UpdateLayout();
        if (SolutionTree.ItemContainerGenerator.ContainerFromItem(root) is TreeViewItem rootItem)
            rootItem.Focus();
        else
            SolutionTree.Focus();
    }

    // The label names the configuration in use; without one it only says what the arrow beside it does.
    // The configuration in use also decides the Python version the editors go by: that of its interpreter.
    private async void ShowRunConfigurationName()
    {
        var project = folderProject;
        var stored = project is { HasLanguage: true } ? RunConfigurations.Read(project.Directory) : null;
        var selected = stored?.Items.FirstOrDefault(item => item.Name.Length > 0 && item.Name == stored.Selected);
        hasRunConfiguration = stored is { Items.Count: > 0 };
        UpdateDebugUi();
        CommandManager.InvalidateRequerySuggested();
        RunConfigurationName.Text = selected?.Name ?? "Edit Configuration";
        ShowRunEnvironment();
        if (project is { Type: FolderProjectType.Go })
            GoLanguage.Executable = LocalTool(project, selected, RunEnvironments.Read(project.Directory).Current);
        if (selected is null || project!.Type != FolderProjectType.Python)
        {
            PythonEditorSupport.SetLanguage(Task.FromResult(PythonLanguage.Latest));
            return;
        }

        var interpreter = LocalTool(project!, selected, RunEnvironments.Read(project!.Directory).Current);
        var task = PythonLanguage.ForInterpreterAsync(interpreter);
        PythonEditorSupport.SetLanguage(task);
        var language = await task;
        if (closing || !ReferenceEquals(folderProject, project))
            return;
        Status.Text = language.Detected
            ? $"{selected.Name} · Python {language.VersionText} 문법 적용 ({interpreter})"
            : $"{selected.Name} · 인터프리터의 버전을 확인할 수 없어 최신(Python {language.VersionText}) 문법을 적용합니다. ({interpreter})";
    }

    private void EditRunConfigurations(object sender, RoutedEventArgs e)
    {
        if (folderProject is not { HasLanguage: true } project)
            return;

        var dialog = new RunConfigurationsWindow(project.Directory, project.Type) { Owner = this };
        dialog.ShowDialog();
        // Apply saves too, so a cancelled window may still have changed something.
        if (dialog.Changed && ReferenceEquals(folderProject, project))
            ShowRunConfigurationName();
    }

    private void SetSolutionConfigurations(IReadOnlyList<SolutionConfiguration> configurations, WorkspaceState? state)
    {
        // A solution has its build configurations there, a folder of a language its run configurations;
        // a Git repository has neither.
        var python = folderProject is { HasLanguage: true };
        SolutionToolbar.Visibility = activeSolution is null && !python ? Visibility.Collapsed : Visibility.Visible;
        SolutionBar.Visibility = activeSolution is null ? Visibility.Collapsed : Visibility.Visible;
        // The run and debug buttons are for both; the run configuration only for a folder project.
        PythonBar.Visibility = python || activeSolution is not null ? Visibility.Visible : Visibility.Collapsed;
        RunConfigurationName.Visibility = EditConfigurationButton.Visibility = python ? Visibility.Visible : Visibility.Collapsed;
        // The projects of a solution that can be run, beside the run button.
        StartupPicker.Visibility = activeSolution is null ? Visibility.Collapsed : Visibility.Visible;
        if (activeSolution is null)
            StartupPicker.ItemsSource = null;
        ShowRunConfigurationName();
        UpdateDebugUi();
        ConfigurationPicker.ItemsSource = configurations;
        ConfigurationPicker.IsEnabled = configurations.Count > 0;
        var restored = configurations.FirstOrDefault(configuration =>
            StringComparer.OrdinalIgnoreCase.Equals(configuration.Name, state?.Configuration));
        ConfigurationPicker.SelectedItem = restored ?? configurations.FirstOrDefault();
        UpdatePlatforms(restored is null ? null : state?.Platform);
    }

    private void ConfigurationChanged(object sender, SelectionChangedEventArgs e) =>
        UpdatePlatforms(PlatformPicker.SelectedItem as string);

    private void UpdatePlatforms(string? preferred)
    {
        var platforms = (ConfigurationPicker.SelectedItem as SolutionConfiguration)?.Platforms ?? [];
        updatingPlatformPicker = true;
        try
        {
            PlatformPicker.ItemsSource = platforms;
            PlatformPicker.IsEnabled = platforms.Count > 0;
            PlatformPicker.SelectedItem = platforms.FirstOrDefault(platform =>
                StringComparer.OrdinalIgnoreCase.Equals(platform, preferred)) ?? platforms.FirstOrDefault();
        }
        finally
        {
            updatingPlatformPicker = false;
        }
        RefreshEditorSymbols();
        RefreshStartupChoices();
    }

    private void ChangeDock(object sender, RoutedEventArgs e) =>
        SetDock(Enum.Parse<DockPosition>((string)((MenuItem)sender).Tag));

    private void ShowDockMenu(object sender, RoutedEventArgs e)
    {
        // The menu of the title bar, under the button.
        var button = (Button)sender;
        var menu = ExplorerTitleBar.ContextMenu;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // After the button showed it under itself, a right click shows it at the pointer again.
    private void ResetDockMenu(object sender, RoutedEventArgs e) =>
        ((ContextMenu)sender).Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;

    private void CheckDockMenu(object sender, RoutedEventArgs e)
    {
        foreach (var item in ((ContextMenu)sender).Items.OfType<MenuItem>())
            item.IsChecked = (string)item.Tag == dockPosition.ToString();
    }

    private void ToggleFloating(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
            SetDock(dockPosition == DockPosition.Floating ? lastDock : DockPosition.Floating);
    }

    private void SetDock(DockPosition position)
    {
        if (position == dockPosition)
            return;

        if (dockPosition != DockPosition.Floating)
        {
            lastDock = dockPosition;
            var currentWidth = DockHost.ActualWidth;
            if (currentWidth >= 220)
                dockWidth = currentWidth;
        }

        DockHost.Content = null;
        if (floatingWindow is { } window)
        {
            floatingWindow = null;
            window.Content = null;
            window.Close();
        }

        dockPosition = position;
        var isFloating = position == DockPosition.Floating;
        var isLeft = position == DockPosition.Left;
        LeftColumn.MinWidth = isLeft ? 220 : 0;
        RightColumn.MinWidth = position == DockPosition.Right ? 220 : 0;
        LeftColumn.Width = isLeft ? new GridLength(dockWidth) : new GridLength(1, GridUnitType.Star);
        RightColumn.Width = new GridLength(isFloating || isLeft ? 0 : dockWidth);
        DividerColumn.Width = new GridLength(isFloating ? 0 : 5);
        Divider.Visibility = isFloating ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(WorkArea, isLeft ? 2 : 0);
        Grid.SetColumn(EditorTabs, isLeft ? 2 : 0);
        Grid.SetColumn(DockHost, isLeft ? 0 : 2);
        if (isLeft)
            RightColumn.Width = new GridLength(1, GridUnitType.Star);

        if (!isFloating)
        {
            DockHost.Content = Explorer;
            return;
        }

        var floating = new Window
        {
            Owner = this,
            Title = ExplorerName,
            Content = Explorer,
            Width = dockWidth,
            Height = Math.Max(350, ActualHeight - 80),
            MinWidth = 220,
            MinHeight = 220,
            ShowInTaskbar = false,
            UseLayoutRounding = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        floatingWindow = floating;
        floating.DpiChanged += (_, _) => InvalidateDpiLayout();
        floating.Activated += (_, _) => RefreshGitStatus();
        floating.Closed += (_, _) =>
        {
            if (closing || floatingWindow != floating)
                return;

            floatingWindow = null;
            floating.Content = null;
            SetDock(lastDock);
        };
        floating.Show();
    }
}
