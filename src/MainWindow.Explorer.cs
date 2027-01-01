using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MyIDE;

public partial class MainWindow
{
    private ExplorerNode? workspaceRoot;
    private HashSet<string> restoredExpanded = new(StringComparer.Ordinal);
    private string? pendingSelection;

    private void InitializeWorkspaceTree(ExplorerNode root, WorkspaceState? state)
    {
        workspaceRoot = root;
        restoredExpanded = new HashSet<string>(state?.Expanded ?? [], StringComparer.Ordinal);
        pendingSelection = state?.Selected;
        root.WorkspaceKey = "root";
        if (state is not null)
            root.IsExpanded = restoredExpanded.Contains(root.WorkspaceKey);
        RestoreTreeChildren(root, root.Children);
        HideUnloaded(root);
    }

    private void RestoreTreeChildren(ExplorerNode parent, List<ExplorerNode> children)
    {
        foreach (var child in children)
        {
            child.WorkspaceKey = ChildKey(parent.WorkspaceKey, child, child.Name, child.PathHint);
            // "External Dependencies" of a C++ project always comes back closed.
            child.IsExpanded = !IsExternalDependencies(child) && restoredExpanded.Contains(child.WorkspaceKey);
            RestoreTreeChildren(child, child.Children);
        }
    }

    private static bool IsExternalDependencies(ExplorerNode node) =>
        node is { IsExternal: true, IsDependency: false, Name: CppExternal.Name };

    private static string ChildKey(string parent, ExplorerNode node, string name, string? path)
    {
        var id = node.SolutionEntryId?.ToString("N") ?? Uri.EscapeDataString(node.Icon + ":" + name + ":" + path);
        return $"{parent}/{id}";
    }

    // The editor tabs as they stand, for the next time the solution or folder is opened. While it
    // is still being opened the tabs of last time are not back yet, so nothing is written.
    private void SaveOpenEditors(string workspacePath, ExplorerRename? rename)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(editorsNotRestored, workspacePath))
            return;
        var tabs = AllTabs().Where(tab => tab.Content is not DiffView && tab.Tag is EditorTab editor &&
            !MetadataSource.IsGenerated(editor.Path)).ToArray();
        var front = EditorTabs.SelectedItem as TabItem;
        new OpenEditorsState(
            tabs.Select(tab => (EditorTab)tab.Tag)
                .Select(editor => new OpenEditorsState.Entry(rename?.MapPath(editor.Path) ?? editor.Path, editor.Editor.CaretOffset,
                    editor.Project?.Path is { } project ? rename?.MapPath(project) ?? project : null)).ToArray(),
            front is not null && tabs.Contains(front) ? rename?.MapPath(((EditorTab)front.Tag).Path) ?? ((EditorTab)front.Tag).Path : null)
            .Save(workspacePath);
    }

    // The solution or folder whose tabs of last time are not back yet.
    private string? editorsNotRestored;

    // Opens the files that were open when the solution or folder was left, and brings the one
    // that was in front back to the front.
    private async Task RestoreOpenEditorsAsync(string workspacePath, CancellationToken token)
    {
        if (OpenEditorsState.Read(workspacePath) is not { Files.Length: > 0 } state)
        {
            editorsNotRestored = null;
            return;
        }
        // The projects the tabs come back with are theirs alone: which project the files opened later
        // prefer stays as it was.
        var preferred = preferredProjectPath;
        try
        {
            foreach (var file in state.Files)
            {
                // Left unfinished: what was kept stays as it is.
                if (token.IsCancellationRequested || closing)
                    return;
                if (!File.Exists(file.Path) || FindEditorTab(file.Path) is not null)
                    continue;
                // With the project it applied, if the file still is in that project.
                if (file.Project is { } applied && FindProjectOf(file.Path, applied) is { } project)
                    await OpenEditorAsync(file.Path, project, chosen: true);
                else
                    await OpenEditorAsync(file.Path, FindProjectOf(file.Path));
                if (FindEditorTab(file.Path)?.Tag is EditorTab opened)
                {
                    opened.Editor.CaretOffset = Math.Clamp(file.Caret, 0, opened.Editor.Document.TextLength);
                    var line = opened.Editor.TextArea.Caret.Line;
                    _ = Dispatcher.BeginInvoke(() => opened.Editor.ScrollToLine(line), System.Windows.Threading.DispatcherPriority.Loaded);
                }
            }
            if (state.Active is { } active && FindEditorTab(active) is { } front && !token.IsCancellationRequested && !closing)
                ActivateTab(front);
            editorsNotRestored = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            preferredProjectPath = preferred;
        }
    }

    // The project of that project file, if the explorer has the file under it.
    private ProjectSource? FindProjectOf(string path, string projectPath)
    {
        return workspaceRoot is { } root ? Find(root) : null;

        ProjectSource? Find(ExplorerNode node) =>
            StringComparer.OrdinalIgnoreCase.Equals(node.PathHint, path) && node.SourceProject is { } project &&
            StringComparer.OrdinalIgnoreCase.Equals(project.Path, projectPath)
                ? project
                : node.Children.Select(Find).FirstOrDefault(found => found is not null);
    }

    private bool SaveWorkspaceTree(ExplorerRename? rename = null, ExplorerNode? renamedNode = null)
    {
        if (workspaceRoot is null || WorkspacePath is not { } path)
            return true;

        // Where the window is goes with the solution or folder too, and so do the files that are open.
        WindowPlacement.Save(rename?.MapPath(path) ?? path, this);
        SaveOpenEditors(rename?.MapPath(path) ?? path, rename);
        SaveProblems(rename?.MapPath(path) ?? path);
        var expanded = solutionLoad is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(restoredExpanded, StringComparer.Ordinal);
        var selected = pendingSelection ?? (SolutionTree.SelectedItem as ExplorerNode)?.WorkspaceKey;
        Capture(workspaceRoot, "root");
        return new WorkspaceState(expanded.Order(StringComparer.Ordinal).ToArray(), selected,
            (ConfigurationPicker.SelectedItem as SolutionConfiguration)?.Name,
            PlatformPicker.SelectedItem as string).Save(rename?.MapPath(path) ?? path);

        void Capture(ExplorerNode node, string key)
        {
            if (node.IsExpanded)
                expanded.Add(key);
            else
                expanded.Remove(node.WorkspaceKey);
            if (node == renamedNode || selected == node.WorkspaceKey)
                selected = key;
            foreach (var child in node.AllChildren)
            {
                var childPath = child.PathHint;
                var mappedPath = childPath is not null && rename is not null ? rename.MapPath(childPath) : childPath;
                var name = child == renamedNode ? Path.GetFileName(rename!.Destination) : child.Name;
                Capture(child, ChildKey(key, child, name, mappedPath));
            }
        }
    }

    private void ExplorerSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is ExplorerNode node && node != workspaceRoot)
            pendingSelection = null;
        FollowSelectionInProperties(e.NewValue as ExplorerNode);
    }

    private bool RestoreExplorerSelection(bool focus)
    {
        if (workspaceRoot is not { } root || pendingSelection is not { } selection)
            return false;

        List<ExplorerNode> chain = [root];
        while (chain[^1].WorkspaceKey != selection)
        {
            var next = chain[^1].Children.FirstOrDefault(child => child.WorkspaceKey == selection ||
                selection.StartsWith(child.WorkspaceKey + "/", StringComparison.Ordinal));
            if (next is null)
                return false;
            chain.Add(next);
        }

        if (!SelectExplorerChain(chain, focus))
            return false;
        pendingSelection = null;
        return true;
    }

    // F8 in the tree: the next file below the selection that git has as changed, and after the last
    // the first again. The file is selected, not opened.
    private void SelectNextChangedFile()
    {
        if (workspaceRoot is not { } root || ExplorerFiltered)
            return;

        var chains = new List<List<ExplorerNode>>();
        Collect([root]);
        var selected = SolutionTree.SelectedItem as ExplorerNode;
        var from = chains.FindIndex(chain => chain[^1] == selected);
        var next = chains.Skip(from + 1).Concat(chains.Take(from + 1))
            .FirstOrDefault(chain => chain[^1] is { GitState: GitFileState.Changed } node && IsFileNode(node));
        if (next is null)
            Status.Text = "변경 사항이 있는 파일이 없습니다.";
        else if (next[^1] != selected)
            SelectExplorerChain(next, focus: true);

        void Collect(List<ExplorerNode> chain)
        {
            chains.Add(chain);
            foreach (var child in chain[^1].Children)
                Collect([.. chain, child]);
        }
    }

    // "Track Active Item in Solution Explorer": the file of the tab in front is the node selected
    // in the explorer, where its project has it. The tab is an editor or a comparison of one file;
    // a project file is the node of its project.
    private void TrackActiveItem()
    {
        if (!settings.TrackActiveItem || closing || renaming || ExplorerFiltered)
            return;
        var (path, project) = EditorTabs.SelectedItem switch
        {
            TabItem { Tag: EditorTab document } => (document.Path, document.Project?.Id),
            TabItem { Content: DiffView, Tag: ToolTab compared } => (compared.Path, (Guid?)null),
            _ => (null, null)
        };
        if (path is null || SolutionTree.SelectedItem is ExplorerNode { IsDependency: false } selected &&
            CanOpenInEditor(selected) && StringComparer.OrdinalIgnoreCase.Equals(selected.PathHint, path))
            return;

        if (FindFileOfProject(path, null, project ?? Guid.Empty, projectFiles: true) is { } chain)
            SelectExplorerChain(chain, focus: false);
    }

    // Selects the last node of a chain that starts at the root, opening those above it.
    private bool SelectExplorerChain(List<ExplorerNode> chain, bool focus)
    {
        ItemsControl owner = SolutionTree;
        TreeViewItem? item = null;
        foreach (var node in chain)
        {
            owner.ApplyTemplate();
            owner.UpdateLayout();
            var index = owner.Items.IndexOf(node);
            if (index < 0)
            {
                // The tree does not show this node: its root where the tree starts below it, or
                // anything while a search shows copies or the tree has been loaded again.
                if (item is null && node != chain[^1])
                    continue;
                return false;
            }
            var container = owner.ItemContainerGenerator.ContainerFromItem(node) as TreeViewItem;
            if (container is null)
            {
                FindItemsPanel(owner, owner)?.Realize(index);
                owner.UpdateLayout();
                container = owner.ItemContainerGenerator.ContainerFromItem(node) as TreeViewItem;
            }
            if (container is null)
                return false;

            if (node != chain[^1])
                container.SetCurrentValue(TreeViewItem.IsExpandedProperty, true);
            item = container;
            owner = container;
        }

        if (item is null)
            return false;
        item.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
        item.BringIntoView();
        if (focus)
            item.Focus();
        return true;
    }

    private static ExplorerItemsPanel? FindItemsPanel(DependencyObject visual, ItemsControl owner)
    {
        if (visual is ExplorerItemsPanel panel && ItemsControl.GetItemsOwner(panel) == owner)
            return panel;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(visual); index++)
        {
            var found = FindItemsPanel(VisualTreeHelper.GetChild(visual, index), owner);
            if (found is not null)
                return found;
        }
        return null;
    }

    private void SelectExplorerItemOnRightClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Right && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(null, source) is TreeViewItem item)
        {
            item.SetCurrentValue(TreeViewItem.IsSelectedProperty, true);
            item.Focus();
        }
    }

    private void ConfigureExplorerContextMenu(object sender, ContextMenuEventArgs e)
    {
        var header = (FrameworkElement)sender;
        // A project below "Dependencies" has a menu of its own: it is no file of the project.
        if (header.DataContext is ExplorerNode { IsDependency: true, IsFolder: false, IsPackage: false } reference)
        {
            e.Handled = true;
            reference = reference.Original ?? reference;
            var remove = new MenuItem { Header = "Remove", InputGestureText = "Del" };
            remove.Click += async (_, _) => await RemoveProjectReferenceAsync(reference);
            new ContextMenu { PlacementTarget = header, Items = { remove } }.IsOpen = true;
            return;
        }
        if (header.DataContext is not ExplorerNode node || node.IsDependency ||
            (!node.IsFolder && (node.PathHint is null || node.Icon == "!")))
        {
            e.Handled = true;
            return;
        }
        // In a search of the explorer the menu is that of the node the one shown stands for.
        node = node.Original ?? node;

        var entries = header.ContextMenu.Items.OfType<MenuItem>().ToList();
        MenuItem Entry(string uid) => entries.First(menu => menu.Uid == uid);
        // "Open": in the file explorer, in a terminal and, for the node at the top, the site of
        // its git repository in the browser.
        var item = Entry("OpenMenu");
        MenuItem Opening(string uid) => item.Items.OfType<MenuItem>().First(menu => menu.Uid == uid);
        var isFile = IsFileNode(node);
        var folder = Opening("OpenFolder");
        folder.Header = isFile ? "Containing Folder" : "In File Explorer";
        folder.Tag = node;
        var repository = Opening("OpenRepository");
        repository.Visibility = node == activeSolution?.Root || ReferenceEquals(node, workspaceRoot) ? Visibility.Visible : Visibility.Collapsed;
        repository.Tag = node;
        // "Delete" for what the Del key works on, with a line between it and the rest.
        var delete = Entry("Delete");
        delete.Visibility = CanDeleteExplorerNode(node) ? Visibility.Visible : Visibility.Collapsed;
        delete.Tag = node;
        // A command prompt in the directory of a solution, project or directory; a file has none.
        var terminal = Opening("OpenTerminal");
        terminal.Visibility = isFile ? Visibility.Collapsed : Visibility.Visible;
        terminal.Tag = node;
        var isSolution = node == activeSolution?.Root;
        var copy = Entry("CopyPath");
        // "Git" of the solution: a repository can be made where there is none yet.
        var git = Entry("GitMenu");
        // Of a file a .gitignore leaves out: it can be put under source control all the same.
        var isIgnored = isFile && node.GitState == GitFileState.Ignored;
        git.Visibility = isSolution || isIgnored ? Visibility.Visible : Visibility.Collapsed;
        var addIgnored = git.Items.OfType<MenuItem>().First(menu => menu.Uid == "GitAddIgnored");
        addIgnored.Visibility = isIgnored ? Visibility.Visible : Visibility.Collapsed;
        addIgnored.Tag = isIgnored ? node : null;
        addIgnored.IsEnabled = !gitBusy;
        if (git.Items[0] is MenuItem first0)
            first0.Visibility = isSolution ? Visibility.Visible : Visibility.Collapsed;
        if (isSolution && git.Items[0] is MenuItem initialize)
        {
            initialize.Tag = node;
            initialize.IsEnabled = node.PathHint is { } solutionFile && !GitStatus.IsInRepository(Path.GetDirectoryName(solutionFile)!);
        }
        var isProject = node.SourceProject is { } project && node.SolutionEntryId == project.Id;
        // Of a project: the path of its project file.
        var hasPath = (isFile || isSolution || isProject) && node.PathHint is not null;
        // In a Python or Go project every entry has one: a directory, and the project itself, its directory.
        var copied = hasPath ? node.PathHint : folderProject is not null ? node.PathHint ?? node.DirectoryPath : null;
        copy.Visibility = copied is not null ? Visibility.Visible : Visibility.Collapsed;
        copy.Tag = copied;
        foreach (var action in header.ContextMenu.Items.OfType<MenuItem>().Where(menu => menu.CommandParameter is string))
        {
            var name = (string)action.CommandParameter;
            // The packages are restored for the solution as a whole.
            var restoring = name == nameof(ProjectAction.Restore);
            var visible = isProject && !node.IsUnloaded && !restoring || isSolution && name != nameof(ProjectAction.Publish);
            // The build of the solution is what Ctrl+Shift+Q starts.
            action.Header = restoring ? "Restore NuGet Packages" : !isSolution ? name
                : name == "Build" ? "Build Solution (Ctrl + Shift + Q)" : $"{name} Solution";
            action.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            action.IsEnabled = projectOperation is null && !renaming;
            action.Tag = visible ? node : null;
        }
        foreach (var load in header.ContextMenu.Items.OfType<MenuItem>().Where(menu => menu.Uid is "UnloadProject" or "ReloadProject"))
        {
            var visible = isProject && node.IsUnloaded == (load.Uid == "ReloadProject");
            load.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            load.IsEnabled = projectOperation is null && !renaming;
            load.Tag = visible ? node : null;
        }
        // The properties of a project whose file this program can edit.
        var properties = Entry("Properties");
        // Of a project its "Properties" window; of a file of a project the "속성" pane below the explorer.
        var hasProperties = CanEditProperties(node) || HasFileProperties(node);
        properties.Header = HasFileProperties(node) ? "Properties" : "Properties (Alt + Enter)";
        properties.Visibility = hasProperties ? Visibility.Visible : Visibility.Collapsed;
        properties.IsEnabled = projectOperation is null && !renaming;
        properties.Tag = hasProperties ? node : null;
        var startup = header.ContextMenu.Items.OfType<MenuItem>().First(menu => menu.Uid == "SetStartup");
        startup.Visibility = isProject && !node.IsUnloaded ? Visibility.Visible : Visibility.Collapsed;
        startup.IsEnabled = !node.IsStartup;
        startup.Tag = isProject ? node : null;
        // A directory of a folder project can be given new files and directories.
        var newItem = header.ContextMenu.Items.OfType<MenuItem>().First(menu => menu.Uid == "NewItem");
        var canAdd = folderProject is not null && node is { IsFolder: true, DirectoryPath: not null };
        newItem.Visibility = canAdd ? Visibility.Visible : Visibility.Collapsed;
        newItem.IsEnabled = solutionLoad is null && !renaming;
        foreach (var kind in newItem.Items.OfType<MenuItem>())
        {
            kind.Tag = canAdd ? node : null;
            // The file offered is one of the project's language.
            if (kind.Uid is "PythonFile" or "GoFile")
            {
                kind.Visibility = folderProject?.Type == (kind.Uid == "GoFile" ? FolderProjectType.Go : FolderProjectType.Python)
                    ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        var add = Entry("AddMenu");
        // "Add" of the solution, and of a solution folder: there it has "Existing Item..." alone,
        // which makes files solution items of the folder.
        var isSolutionFolder = activeSolution is not null && IsSolutionFolder(node);
        add.Visibility = isSolution || isSolutionFolder ? Visibility.Visible : Visibility.Collapsed;
        foreach (var kind in add.Items.OfType<MenuItem>())
        {
            var existing = kind.Uid == "AddExistingItem";
            kind.Visibility = isSolutionFolder && !existing ? Visibility.Collapsed : Visibility.Visible;
            if (existing)
            {
                kind.Tag = isSolutionFolder ? node : null;
                kind.IsEnabled = isSolutionFolder && solutionLoad is null && projectOperation is null && !renaming;
            }
            // A project, new or one that is there already, is added to the solution itself.
            else if (kind.Uid is "AddNewProject" or "AddExistingProject")
                kind.IsEnabled = isSolution && solutionLoad is null && projectOperation is null && !renaming;
        }

        // "Add" of a C++ project: a new file, files that are there already, or a class.
        var nativeAdd = Entry("NativeAddMenu");
        var isNative = isProject && !node.IsUnloaded && node.PathHint is { } nativePath && NativeProject.Is(nativePath);
        nativeAdd.Visibility = isNative ? Visibility.Visible : Visibility.Collapsed;
        nativeAdd.IsEnabled = solutionLoad is null && projectOperation is null && !renaming;
        foreach (var kind in nativeAdd.Items.OfType<MenuItem>())
            kind.Tag = isNative ? node : null;

        // "Configuration Manager..." of the solution, below its builds.
        var manager = Entry("ConfigurationManager");
        manager.Visibility = isSolution ? Visibility.Visible : Visibility.Collapsed;
        manager.IsEnabled = solutionLoad is null && projectOperation is null && !renaming;

        // One menu serves every node. That of the solution has an order of its own: Add, the builds,
        // then the path and the folder, with a line between the three. That of a project: the
        // builds, what is done with the project, then the folder.
        var builds = entries.Where(menu => menu.CommandParameter is "Build" or "Rebuild" or "Clean" or "Restore").ToList();
        var publish = entries.First(menu => menu.CommandParameter is "Publish");
        MenuItem[] loads = [startup, Entry("UnloadProject"), Entry("ReloadProject")];
        MenuItem[] first = [Entry("NewItem"), item, copy];
        List<object> ordered = isSolution
            ? [add, new Separator(), .. builds, manager, new Separator(), copy, item,
               .. entries.Where(menu => menu != add && menu != copy && menu != item && menu != manager && !builds.Contains(menu))]
            : isProject
            // An unloaded project has no builds, so no line below them either.
            // "Properties" is the last, below a line of its own.
            ? [.. builds, publish, .. isNative ? [new Separator(), nativeAdd] : (object[])[],
               .. node.IsUnloaded ? (object[])[] : [new Separator()], .. loads, copy, new Separator(), item,
               .. entries.Where(menu => menu != item && menu != copy && menu != publish && menu != properties && !builds.Contains(menu) && !loads.Contains(menu) &&
                   !(isNative && menu == nativeAdd)),
               .. hasProperties ? [new Separator()] : (object[])[], properties]
            : [.. first, .. entries.Where(menu => !first.Contains(menu) && menu != add), add];
        // "Delete" stands above the entries that open the folder, with a line between them.
        ordered.Remove(delete);
        var above = ordered.IndexOf(item);
        if (above > 0 && ReferenceEquals(ordered[above - 1], copy))
            above--;
        ordered.InsertRange(above, delete.Visibility == Visibility.Visible ? [delete, new Separator()] : [delete]);
        if (!ordered.SequenceEqual(header.ContextMenu.Items.Cast<object>()))
        {
            header.ContextMenu.Items.Clear();
            foreach (var entry in ordered)
                header.ContextMenu.Items.Add(entry);
        }
    }

    // "Unload project" and "Reload project": what the project holds leaves the tree, or comes back.
    private void ToggleProjectLoad(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: ExplorerNode node } menu || projectOperation is not null || renaming)
            return;

        node.SetUnloaded(menu.Uid == "UnloadProject");
        MarkStartupProject();
        ApplyExplorerSearch();
        if (!node.IsUnloaded)
            RefreshGitStatus();
        Status.Text = $"{node.Name} · {(node.IsUnloaded ? "unloaded" : "reloaded")}";
        if (activeSolution is { Root.PathHint: { } solutionPath } solution &&
            !UnloadedProjects.Save(solutionPath, solution.Projects.Where(project => project.IsUnloaded)
                .Select(project => project.SolutionEntryId).OfType<Guid>()))
            Status.Text += " · unloaded 프로젝트 목록 저장 실패";
    }

    private void CopyExplorerPath(object sender, RoutedEventArgs e)
    {
        if (((MenuItem)sender).Tag is not string path)
            return;

        try
        {
            Clipboard.SetText(path);
        }
        catch (ExternalException)
        {
            Status.Text = "클립보드에 경로를 복사할 수 없습니다.";
        }
    }

    // Opens a directory in TinyExplorer when the Start menu has it, otherwise in File Explorer.
    // file: the file the command is about, if any; TinyExplorer is given its path rather than the directory's.
    internal static ProcessStartInfo FolderCommand(string directory, string? file = null)
    {
        // The program itself, as its shortcut names it: "TinyExplorer.exe --add <path>".
        var program = TinyExplorerPath();
        var start = new ProcessStartInfo(program ?? "explorer.exe") { UseShellExecute = false };
        if (program is not null)
        {
            start.WorkingDirectory = Path.GetDirectoryName(program)!;
            start.ArgumentList.Add("--add");
            start.ArgumentList.Add(file ?? directory);
        }
        else
            start.ArgumentList.Add(directory);
        return start;
    }

    private const char Quote = '"';

    // The program a "TinyExplorer*.lnk" of the Start menu starts; null when there is no such
    // shortcut, or the program it names is gone. Looked for each time: it may be installed meanwhile.
    private static string? TinyExplorerPath()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu })
        {
            try
            {
                var menu = Environment.GetFolderPath(folder);
                if (menu.Length == 0)
                    continue;
                foreach (var shortcut in Directory.EnumerateFiles(menu, "TinyExplorer*.lnk", AppLog.StartMenuSearch))
                {
                    if (ShortcutTarget(shortcut) is { } target && File.Exists(target))
                        return target;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Could not read the Start menu: {0}", error.Message);
            }
        }
        return null;
    }

    // What a shortcut (.lnk) starts, asked of the shell.
    private static string? ShortcutTarget(string shortcut)
    {
        object? shell = null;
        try
        {
            if (Type.GetTypeFromProgID("WScript.Shell") is not { } type)
                return null;
            shell = Activator.CreateInstance(type);
            dynamic link = ((dynamic)shell!).CreateShortcut(shortcut);
            return link.TargetPath is string { Length: > 0 } target ? target : null;
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or MissingMethodException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not read the shortcut {0}: {1}", shortcut, error.Message);
            return null;
        }
        finally
        {
            if (shell is not null)
                Marshal.ReleaseComObject(shell);
        }
    }

    private void OpenExplorerTerminal(object sender, RoutedEventArgs e)
    {
        var node = (ExplorerNode)((MenuItem)sender).Tag;
        var directory = node.IsFolder ? node.DirectoryPath : Path.GetDirectoryName(node.PathHint!);
        while (directory is not null && !Directory.Exists(directory))
            directory = Path.GetDirectoryName(directory);
        if (directory is null)
            return;

        try
        {
            Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
            {
                WorkingDirectory = directory, UseShellExecute = true
            })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            MessageBox.Show(this, error.Message, "터미널", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // "Open > Git Repository in Browser" of the node at the top: the page of the remote the
    // repository pushes to.
    private async void OpenRepositoryInBrowser(object sender, RoutedEventArgs e)
    {
        var node = (ExplorerNode)((MenuItem)sender).Tag;
        var directory = node.IsFolder ? node.DirectoryPath : Path.GetDirectoryName(node.PathHint!);
        if (directory is null || !Directory.Exists(directory))
            return;
        var (url, problem) = await Task.Run(() => GitStatus.ReadWebUrlAsync(directory, CancellationToken.None));
        if (closing)
            return;
        if (url is null)
        {
            Status.Text = $"Git Repository in Browser · {problem}";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            Status.Text = url;
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            MessageBox.Show(this, error.Message, "Git Repository in Browser", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenExplorerFolder(object sender, RoutedEventArgs e)
    {
        var node = (ExplorerNode)((MenuItem)sender).Tag;
        var directory = node.IsFolder ? node.DirectoryPath : Path.GetDirectoryName(node.PathHint!);
        while (directory is not null && !Directory.Exists(directory))
            directory = Path.GetDirectoryName(directory);
        if (directory is null)
            return;

        try
        {
            var file = !node.IsFolder && File.Exists(node.PathHint) ? node.PathHint : null;
            Process.Start(FolderCommand(directory, file))?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            MessageBox.Show(this, error.Message, "파일 탐색기", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
