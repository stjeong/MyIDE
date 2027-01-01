using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;

namespace MyIDE;

public partial class MainWindow
{
    public static RoutedCommand CloseEditorCommand { get; } = new(nameof(CloseEditorCommand), typeof(MainWindow));

    private bool refreshingProjectPicker;

    private sealed record EditorTab(string Path, TextEditor Editor, Encoding Encoding,
        TextBlock Caption, CSharpEditorSupport? CSharp)
    {
        public ProjectSource? Project { get; set; }

        // The time and size of the file on disk when it was last read or saved: a difference means
        // another program changed it (MainWindow.ExternalChanges.cs).
        public (DateTime Written, long Length)? Disk { get; set; }

        // Whether the project the user chose last has been tried for this tab, which is done once.
        public bool ProjectPreferenceTried { get; set; }
        // Caption of a tab that is not named after its file, such as a diff.
        public string? Title { get; init; }
        public string? SolutionPath { get; set; }
        // Above the editor of a file that several projects contain; chooses whose settings apply.
        public ComboBox? ProjectPicker { get; init; }
    }

    // Tab.Tag of a history or diff tab; every other tab carries an EditorTab.
    private sealed record ToolTab(string Kind, string Path);

    private static bool IsFileNode(ExplorerNode? node) =>
        node?.PathHint is not null && (node.Icon == "·" ||
            node.Icon == "C#" && Path.GetExtension(node.PathHint).Equals(".cs", StringComparison.OrdinalIgnoreCase));

    private static bool CanOpenInEditor(ExplorerNode node) =>
        IsFileNode(node) || node is { PathHint: not null } &&
            (node.ProjectCount is not null || node is { Icon: "C#" or "C++", SolutionEntryId: not null });

    private async void ActivateTreeItem(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && ((FrameworkElement)sender).DataContext is ExplorerNode node && CanOpenInEditor(node))
        {
            e.Handled = true;
            await OpenEditorAsync(node.PathHint!, node.SourceProject, chosen: true);
        }
    }

    private async void ActivateTreeSelection(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F8 && Keyboard.Modifiers == ModifierKeys.None && !renaming)
        {
            e.Handled = true;
            SelectNextChangedFile();
            return;
        }
        if (SolutionTree.SelectedItem is not ExplorerNode node || node.IsRenaming)
            return;

        if (e.Key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None && e.OriginalSource is not TextBox)
        {
            e.Handled = true;
            if (solutionLoad is null && projectOperation is null && !renaming)
                await DeleteExplorerNodeAsync(node.Original ?? node);
            return;
        }
        if (e.Key == Key.F2 && solutionLoad is null && projectOperation is null && !renaming && CanRenameNode(node) &&
            // The node of a folder project itself is the directory that is open.
            !(folderProject is not null && ReferenceEquals(node.Original ?? node, workspaceRoot)))
        {
            e.Handled = true;
            node.SetRenaming(true);
        }
        // Alt+Enter: the "Properties" of the project.
        else if (e.Key == Key.System && e.SystemKey == Key.Enter && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            var original = node.Original ?? node;
            if (CanEditProperties(original) && projectOperation is null && !renaming)
            {
                e.Handled = true;
                EditProjectProperties(original, showDebug: false);
            }
        }
        else if (e.Key == Key.Enter && CanOpenInEditor(node))
        {
            e.Handled = true;
            await OpenEditorAsync(node.PathHint!, node.SourceProject, chosen: true);
        }
    }

    // chosen: the project is the one the file was opened from (its node in the explorer), not just
    // the first that has the file. Only a chosen project replaces the one an editor already applies:
    // going to a reference or a search result must not switch the file back to another project.
    private async Task OpenEditorAsync(string path, ProjectSource? sourceProject, bool chosen = false)
    {
        var sourceSolution = activeSolution;
        try
        {
            // A diff of the file does not count: opening the file gives it an editor tab of its own.
            var tab = FindEditorTab(path);
            if (tab is null)
            {
                var file = await EditorFile.ReadAsync(path);
                if (closing)
                    return;

                if (file is null)
                {
                    Status.Text = $"텍스트 파일로 열 수 없습니다. · {Path.GetFileName(path)}";
                    return;
                }
                tab = FindEditorTab(path);
                if (tab is null)
                {
                    // Next to an open diff the editor works on the diff's document, so both show the same text.
                    var diff = FindEditor(path)?.Tag as EditorTab;
                    tab = CreateEditor(path, diff is null ? file : file with { Encoding = diff.Encoding });
                    if (diff is not null)
                    {
                        ((EditorTab)tab.Tag).Editor.Document = diff.Editor.Document;
                        UpdateEditorCaption((EditorTab)tab.Tag);
                    }
                }
            }

            var document = (EditorTab)tab.Tag;
            if (sourceProject is not null && (chosen || document.Project is null))
            {
                document.Project = sourceProject;
                document.SolutionPath = sourceSolution?.Root.PathHint;
            }
            // A chosen project is not replaced by the one preferred, and is the one preferred from now
            // on when the file has several: the files opened next take it too, where they can.
            if (chosen && sourceProject is not null)
                document.ProjectPreferenceTried = true;
            RefreshProjectPicker(document);
            if (chosen && sourceProject is not null && document.ProjectPicker is { Items.Count: > 1 } && document.Project is { } applied)
                preferredProjectPath = applied.Path;
            ApplyEditorSymbols(document);
            UpdateEditorVisibility();
            ActivateTab(tab);
            Status.Text = path;
            await Dispatcher.Yield(DispatcherPriority.Input);
            if (closing)
                return;
            if (floatingTabs.ContainsKey(tab))
            {
                Keyboard.Focus(document.Editor.TextArea);
                return;
            }
            if (EditorTabs.SelectedItem != tab)
                return;

            if (!IsActive)
                Activate();
            EditorTabs.UpdateLayout();
            Keyboard.Focus(((EditorTab)tab.Tag).Editor.TextArea);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, "파일 열기", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // The tab that edits the file: its editor tab if there is one, otherwise a diff of it.
    private TabItem? FindEditor(string path) => AllTabs()
        .Where(tab => tab.Tag is EditorTab editor && StringComparer.OrdinalIgnoreCase.Equals(editor.Path, path))
        .OrderBy(tab => tab.Content is DiffView ? 1 : 0).FirstOrDefault();

    private TabItem? FindEditorTab(string path) => FindEditor(path) is { Content: not DiffView } tab ? tab : null;

    // What completion in a C# file needs to know of its project: its other files, as the open
    // editors have them, and how to ask for its references.
    private CSharpEditorSupport.ProjectContext? CompletionContextOf(TextEditor editor, string path)
    {
        if (ProjectOf(editor, path) is not { } project)
            return null;
        var open = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tab in AllTabs().Select(tab => tab.Tag).OfType<EditorTab>().Where(tab => IsCSharp(tab.Path) && tab.Editor != editor))
            open.TryAdd(tab.Path, tab.Editor.Text);
        var sources = SolutionFiles().Where(file => IsCSharp(file.Path))
            .ToLookup(file => file.Project == project,
                file => new CodeNavigation.SourceFile(file.Path, open.GetValueOrDefault(file.Path)));
        var files = sources[true].ToArray();
        var home = activeSolution?.Root.PathHint ?? project.Path;
        return new CSharpEditorSupport.ProjectContext(files,
            () => MetadataSource.CompletionPathsAsync(project.Path, home),
            () => MetadataSource.GlobalUsingsAsync(project.Path, home), sources[false].ToArray());
    }

    private TabItem CreateEditor(string path, EditorFile file)
    {
        var editor = CreateTextEditor(file.Text, path, wrap: true);
        WatchOnHover(editor);
        _ = new ProblemSquiggles(editor, path);
        CSharpEditorSupport.ProjectContextOf ??= CompletionContextOf;
        CSharpEditorSupport.HoverSuppressed ??= () => debugger is { IsStopped: true };
        var csharp = Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase)
            ? new CSharpEditorSupport(editor, path) : null;
        if (csharp is not null)
        {
            _ = new BreakpointSupport(editor, path);
        }
        else if (PythonEditorSupport.Handles(path))
        {
            _ = new PythonEditorSupport(editor, path);
            _ = new BreakpointSupport(editor, path);
        }
        else if (GoEditorSupport.Handles(path))
        {
            _ = new GoEditorSupport(editor, path);
            _ = new BreakpointSupport(editor, path);
        }
        else if (CppEditorSupport.Handles(path))
        {
            CppEditorSupport.ProjectFiles ??= () => [.. SolutionFiles().Select(file => file.Path).Where(CppEditorSupport.Handles)];
            _ = new CppEditorSupport(editor, path);
            _ = new BreakpointSupport(editor, path);
        }
        else
            SimpleSyntax.Attach(editor, path);
        var caption = new TextBlock { Text = Path.GetFileName(path), VerticalAlignment = VerticalAlignment.Center };
        var (bar, picker) = CreateProjectPicker();
        bar.SetResourceReference(Border.BackgroundProperty, "Brush252C39");
        DockPanel.SetDock(bar, Dock.Top);
        var status = EditorStatusBar.Create(editor, path, file.Encoding);
        DockPanel.SetDock(status, Dock.Bottom);
        var content = new DockPanel { Children = { bar, status, editor } };
        var document = new EditorTab(path, editor, file.Encoding, caption, csharp) { ProjectPicker = picker };
        picker.SelectionChanged += (_, _) => ChooseProject(document);
        var tab = new TabItem { Content = content, ToolTip = path, Tag = document };
        tab.Header = CreateTabHeader(tab, caption);
        TrackModified(document);
        AttachEditorKeys(editor, path);
        EditorTabs.Items.Add(tab);
        ScheduleReferenceLenses();
        return tab;
    }

    // The picker sits in a border of its own, which is hidden along with it.
    private static (Border Bar, ComboBox Picker) CreateProjectPicker()
    {
        var picker = new ComboBox
        {
            Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 220,
            Margin = new Thickness(4, 2, 4, 2), ToolTip = "이 파일에 빌드 설정을 적용할 프로젝트"
        };
        System.Windows.Automation.AutomationProperties.SetName(picker, "프로젝트");
        return (new Border { Child = picker, Visibility = Visibility.Collapsed }, picker);
    }

    // Lists the projects that contain the file. The list only shows when there is a choice.
    private void RefreshProjectPicker(EditorTab document)
    {
        if (document.ProjectPicker is not { } picker)
            return;

        var projects = new List<ProjectSource>();
        if (workspaceRoot is { } root)
            Collect(root);
        refreshingProjectPicker = true;
        picker.Items.Clear();
        foreach (var project in projects)
            picker.Items.Add(new ComboBoxItem { Content = Path.GetFileNameWithoutExtension(project.Path), Tag = project });
        if (projects.Count > 1)
        {
            // A tab that is new takes the project the user chose last in another, if the file is in it.
            if (!document.ProjectPreferenceTried &&
                projects.FirstOrDefault(project => StringComparer.OrdinalIgnoreCase.Equals(project.Path, preferredProjectPath)) is { } preferred)
            {
                document.Project = preferred;
                document.SolutionPath = activeSolution?.Root.PathHint;
            }
            document.ProjectPreferenceTried = true;
            // A file opened without saying from which project starts with the first one.
            if (document.Project is null || !projects.Contains(document.Project))
            {
                document.Project = projects[0];
                document.SolutionPath = activeSolution?.Root.PathHint;
            }
            picker.SelectedIndex = projects.IndexOf(document.Project);
        }
        refreshingProjectPicker = false;
        picker.Visibility = ((Border)picker.Parent).Visibility =
            projects.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        void Collect(ExplorerNode node)
        {
            if (node.SourceProject is { } project && !projects.Contains(project) &&
                StringComparer.OrdinalIgnoreCase.Equals(node.PathHint, document.Path) && IsFileNode(node))
                projects.Add(project);
            foreach (var child in node.Children)
                Collect(child);
        }
    }

    // The project the user chose last in the picker of an editor: the files opened after that
    // start with it, where they are in it.
    private string? preferredProjectPath;

    private void ChooseProject(EditorTab document)
    {
        if (refreshingProjectPicker || document.ProjectPicker?.SelectedItem is not ComboBoxItem { Tag: ProjectSource project } ||
            project == document.Project)
            return;

        document.Project = project;
        document.SolutionPath = activeSolution?.Root.PathHint;
        preferredProjectPath = project.Path;
        // Preprocessor symbols, and with them the dimmed code, completion and F12, follow the project.
        ApplyEditorSymbols(document);
        // The counts of references were worked out for the symbols of the other project.
        if (referenceLenses.TryGetValue(document.Editor, out var lens))
        {
            lens.Done = null;
            ScheduleReferenceLenses();
        }
        Status.Text = $"{Path.GetFileName(document.Path)} · {Path.GetFileNameWithoutExtension(project.Path)} 프로젝트 기준";
    }

    // The editor's modified flag changes only after its text change event has been raised, so the
    // caption is updated once the current change has finished.
    private void TrackModified(EditorTab document) =>
        document.Editor.TextChanged += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            UpdateEditorCaption(document);
            CommandManager.InvalidateRequerySuggested();
        });

    // For the edit button of a diff: opens the file in an editor tab with the caret at the same place.
    private Action<int, int> EditAt(string path) => async (line, column) =>
    {
        if (await OpenPlainEditorAsync(path) is not { } tab)
            return;
        var document = tab.Editor.Document;
        var target = document.GetLineByNumber(Math.Clamp(line, 1, document.LineCount));
        Reveal(tab.Editor, target.Offset + Math.Clamp(column - 1, 0, target.Length), 0);
    };

    // path: the file, for the tab settings of its language. wrap: also its word wrap, which the
    // panes of a comparison do without, as their lines stand side by side.
    private static TextEditor CreateTextEditor(string text, string? path = null, bool wrap = false)
    {
        var editor = new TextEditor
        {
            Options = EditorLanguages.OptionsOf(path),
            Text = text,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 14,
            ShowLineNumbers = true,
            // Above the first line, so that it does not touch the tabs.
            Padding = new Thickness(0, 6, 0, 0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            IsModified = false
        };
        editor.SetResourceReference(BackgroundProperty, "Brush151922");
        editor.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        editor.SetResourceReference(TextEditor.LineNumbersForegroundProperty, "Brush9EAEC2");
        editor.TextArea.TextView.SetResourceReference(ICSharpCode.AvalonEdit.Rendering.TextView.LinkTextForegroundBrushProperty,
            "BrushSyntaxUrl");
        // The line right of the line numbers stands 6px further from them than AvalonEdit puts it.
        foreach (var line in editor.TextArea.LeftMargins.OfType<System.Windows.Shapes.Line>())
            line.Margin = new Thickness(line.Margin.Left + 6, line.Margin.Top, line.Margin.Right, line.Margin.Bottom);
        TextSelectionRenderer.Attach(editor);
        SelectionMatches.Attach(editor);
        if (wrap)
            EditorLanguages.ApplyWordWrap(editor, path);
        else
            EditorLanguages.SetPadding(editor);
        return editor;
    }

    private StackPanel CreateTabHeader(TabItem tab, TextBlock caption)
    {
        var close = new Button
        {
            Content = "×",
            ToolTip = "탭 닫기",
            Margin = new Thickness(8, 0, 0, 0),
            Padding = new Thickness(4, 0, 4, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Focusable = false
        };
        close.Click += (_, _) => CloseEditor(tab);
        tab.ContextMenu = CreateTabMenu(tab);
        tab.ContextMenuOpening += KeepTabMenuOffContent;
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(caption);
        header.Children.Add(close);
        return header;
    }

    // Opens the tab of this kind for the file, or replaces its content when it is already open.
    private void ShowToolTab(string kind, string path, FrameworkElement content)
    {
        var tab = AllTabs().FirstOrDefault(item => item.Tag is ToolTab tool &&
            tool.Kind == kind && StringComparer.OrdinalIgnoreCase.Equals(tool.Path, path));
        if (tab is null)
        {
            tab = new TabItem { ToolTip = path, Tag = new ToolTab(kind, path) };
            tab.Header = CreateTabHeader(tab, new TextBlock
            {
                Text = $"{kind} - {Path.GetFileName(path)}",
                VerticalAlignment = VerticalAlignment.Center
            });
            EditorTabs.Items.Add(tab);
        }

        tab.Content = content;
        UpdateEditorVisibility();
        ActivateTab(tab);
        (content as IToolTabView)?.FocusView();
    }

    // Every use of the menu opens another tab, so several pairs of files can be compared side by side.
    private void ShowFileDiff(object sender, RoutedEventArgs e)
    {
        var caption = new TextBlock { Text = "file-diff", VerticalAlignment = VerticalAlignment.Center };
        var view = new FileDiffView(BuildFileDiffAsync);
        var tab = new TabItem
        {
            Content = view, ToolTip = "file-diff", Tag = new ToolTab("file-diff", Guid.NewGuid().ToString())
        };
        tab.Header = CreateTabHeader(tab, caption);
        view.Compared += (left, right, hex) =>
        {
            caption.Text = $"file-diff{(hex ? " (hex)" : "")} - {Path.GetFileName(left)} ↔ {Path.GetFileName(right)}";
            tab.ToolTip = $"{left} ↔ {right}";
            Status.Text = $"{left} ↔ {right}";
        };
        EditorTabs.Items.Add(tab);
        UpdateEditorVisibility();
        ActivateTab(tab);
        view.FocusView();
    }

    // A hex dump takes about five times the file's size as text, in an editor that keeps every line.
    private const int MaxHexDumpBytes = 8 * 1024 * 1024;

    private async Task<(DiffView? View, string? Error)> BuildFileDiffAsync(string left, string right, bool hex)
    {
        try
        {
            if (hex)
            {
                foreach (var path in new[] { left, right })
                {
                    if (new FileInfo(path).Length > MaxHexDumpBytes)
                        return (null, $"hex 비교는 {MaxHexDumpBytes / (1024 * 1024)}MB 이하의 파일만 지원합니다: {path}");
                }
                var dumps = await Task.Run(() => (HexDump.Format(File.ReadAllBytes(left)), HexDump.Format(File.ReadAllBytes(right))));
                return (new DiffView(Path.GetFileName(left), Path.GetFileName(right), Pane(dumps.Item1, left), Pane(dumps.Item2, right)), null);

                // Plain text whatever the file's type: a dump of C# is not C#.
                TextEditor Pane(string text, string path)
                {
                    var editor = CreateTextEditor(text);
                    editor.IsReadOnly = true;
                    AttachEditorKeys(editor, path, code: false);
                    return editor;
                }
            }
            var first = await EditorFile.ReadAsync(left);
            var second = await EditorFile.ReadAsync(right);
            if (first is null || second is null)
                return (null, $"텍스트로 비교할 수 없는 파일입니다: {(first is null ? left : right)}");
            // The full paths are in the boxes above; a long one would push the file name out of the label.
            return (new DiffView(Path.GetFileName(left), Path.GetFileName(right), CreateReadOnlyPane(first.Text, left), CreateReadOnlyPane(second.Text, right))
                { EditRight = EditAt(right) }, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (null, error.Message);
        }
    }

    private void UpdateEditorVisibility()
    {
        var hasTabs = EditorTabs.HasItems;
        EditorTabs.Visibility = hasTabs ? Visibility.Visible : Visibility.Collapsed;
        WorkArea.Visibility = hasTabs || SolutionTree.ItemsSource is not null
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void CanCloseActiveEditor(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = EditorTabs?.SelectedItem is TabItem;

    private void CloseActiveEditor(object sender, ExecutedRoutedEventArgs e)
    {
        if (EditorTabs.SelectedItem is TabItem tab)
            CloseEditor(tab);
    }

    private void CloseEditor(TabItem tab)
    {
        var document = tab.Tag as EditorTab;
        if (document is not null && !ConfirmClose(document))
            return;

        RepositoryTabClosed(tab);
        if (floatingTabs.Remove(tab, out var window))
        {
            document?.CSharp?.Dispose();
            window.Close();
            CommandManager.InvalidateRequerySuggested();
            return;
        }

        var wasSelected = EditorTabs.SelectedItem == tab;
        var index = EditorTabs.Items.IndexOf(tab);
        document?.CSharp?.Dispose();
        EditorTabs.Items.Remove(tab);
        UpdateEditorVisibility();
        if (wasSelected && EditorTabs.HasItems)
        {
            EditorTabs.SelectedIndex = Math.Min(index, EditorTabs.Items.Count - 1);
            if (EditorTabs.SelectedItem is TabItem { Tag: EditorTab next })
                next.Editor.TextArea.Focus();
            else if (EditorTabs.SelectedItem is TabItem { Content: IToolTabView tool })
                tool.FocusView();
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private static void UpdateEditorCaption(EditorTab tab) =>
        tab.Caption.Text = (tab.Title ?? Path.GetFileName(tab.Path)) + (tab.Editor.IsModified ? " *" : "");

    private void CanSaveEditor(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = EditorTabs?.SelectedItem is TabItem { Tag: EditorTab tab } && CanSaveEditorFile(tab);

    // A file with changes can be saved, and so can one with the XmlCodeGenerator tool at any time:
    // saving it is how its code is made anew.
    private bool CanSaveEditorFile(EditorTab tab) => tab.Editor.IsModified || HasXmlCodeGenerator(tab.Path);

    private void SaveEditor(object sender, ExecutedRoutedEventArgs e)
    {
        if (EditorTabs.SelectedItem is TabItem { Tag: EditorTab tab })
            SaveEditorFile(tab);
    }

    private bool SaveEditorFile(EditorTab tab)
    {
        try
        {
            var contents = tab.Encoding.GetPreamble().Concat(tab.Encoding.GetBytes(tab.Editor.Text)).ToArray();
            File.WriteAllBytes(tab.Path, contents);
            // Written by MyIDE itself: not a change from outside.
            foreach (var same in AllTabs().Select(item => item.Tag).OfType<EditorTab>().Where(same => same.Editor.Document == tab.Editor.Document))
                same.Disk = DiskStamp(tab.Path);
            tab.Editor.IsModified = false;
            // An editor tab and a diff tab of the same file share one document, so both captions change.
            foreach (var open in AllTabs().Select(item => item.Tag).OfType<EditorTab>()
                         .Where(open => open.Editor.Document == tab.Editor.Document))
                UpdateEditorCaption(open);
            RefreshGitStatus();
            if (Path.GetExtension(tab.Path).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                RefreshEditorSymbols(force: true);
            CommandManager.InvalidateRequerySuggested();
            Status.Text = $"저장됨 · {tab.Path}";
            // An .xml with the XmlCodeGenerator tool makes its .cs anew.
            RunXmlCodeGenerator(tab.Path);
            // And so do those that name this file as their <ExternalSource>.
            RunLinkedXmlCodeGenerators(tab.Path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EncoderFallbackException)
        {
            MessageBox.Show(this, error.Message, "파일 저장", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private bool ConfirmClose(EditorTab tab)
    {
        if (!tab.Editor.IsModified)
            return true;

        return MessageBox.Show(this, $"{Path.GetFileName(tab.Path)}의 변경 내용을 저장하시겠습니까?",
            "파일 닫기", MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => SaveEditorFile(tab),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    private bool CanCloseEditors() =>
        AllTabs().Select(tab => tab.Tag).OfType<EditorTab>()
            .DistinctBy(tab => tab.Editor.Document).All(ConfirmClose);

    private void DisposeEditors()
    {
        foreach (var tab in AllTabs())
            (tab.Tag as EditorTab)?.CSharp?.Dispose();
    }
}
