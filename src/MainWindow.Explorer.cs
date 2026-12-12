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
            child.IsExpanded = restoredExpanded.Contains(child.WorkspaceKey);
            RestoreTreeChildren(child, child.Children);
        }
    }

    private static string ChildKey(string parent, ExplorerNode node, string name, string? path)
    {
        var id = node.SolutionEntryId?.ToString("N") ?? Uri.EscapeDataString(node.Icon + ":" + name + ":" + path);
        return $"{parent}/{id}";
    }

    private bool SaveWorkspaceTree(ExplorerRename? rename = null, ExplorerNode? renamedNode = null)
    {
        if (workspaceRoot is null || WorkspacePath is not { } path)
            return true;

        // Where the window is goes with the solution or folder too.
        WindowPlacement.Save(rename?.MapPath(path) ?? path, this);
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

    // "Track Active Item in Solution Explorer": the file of the editor in front is the node selected
    // in the explorer, where its project has it.
    private void TrackActiveItem()
    {
        if (!settings.TrackActiveItem || closing || renaming || ExplorerFiltered ||
            EditorTabs.SelectedItem is not TabItem { Tag: EditorTab document } ||
            SolutionTree.SelectedItem is ExplorerNode selected && IsFileNode(selected) &&
            StringComparer.OrdinalIgnoreCase.Equals(selected.PathHint, document.Path))
            return;

        if (FindFileOfProject(document.Path, null, document.Project?.Id ?? Guid.Empty) is { } chain)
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
        if (header.DataContext is not ExplorerNode node || (!node.IsFolder && (node.PathHint is null || node.Icon == "!")))
        {
            e.Handled = true;
            return;
        }
        // In a search of the explorer the menu is that of the node the one shown stands for.
        node = node.Original ?? node;

        var entries = header.ContextMenu.Items.OfType<MenuItem>().ToList();
        MenuItem Entry(string uid) => entries.First(menu => menu.Uid == uid);
        var item = Entry("OpenFolder");
        var isFile = IsFileNode(node);
        item.Header = isFile ? "Open Containing Folder" : "Open In File Explorer";
        item.Tag = node;
        var isSolution = node == activeSolution?.Root;
        var copy = Entry("CopyPath");
        var isProject = node.SourceProject is { } project && node.SolutionEntryId == project.Id;
        // Of a project: the path of its project file.
        var hasPath = (isFile || isSolution || isProject) && node.PathHint is not null;
        copy.Visibility = hasPath ? Visibility.Visible : Visibility.Collapsed;
        copy.Tag = hasPath ? node.PathHint : null;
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
        var hasProperties = CanEditProperties(node);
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
        add.Visibility = isSolution ? Visibility.Visible : Visibility.Collapsed;

        // One menu serves every node. That of the solution has an order of its own: Add, the builds,
        // then the path and the folder, with a line between the three. That of a project: the
        // builds, what is done with the project, then the folder.
        var builds = entries.Where(menu => menu.CommandParameter is "Build" or "Rebuild" or "Clean" or "Restore").ToList();
        var publish = entries.First(menu => menu.CommandParameter is "Publish");
        MenuItem[] loads = [startup, Entry("UnloadProject"), Entry("ReloadProject")];
        MenuItem[] first = [Entry("NewItem"), item, copy];
        List<object> ordered = isSolution
            ? [add, new Separator(), .. builds, new Separator(), copy, item,
               .. entries.Where(menu => menu != add && menu != copy && menu != item && !builds.Contains(menu))]
            : isProject
            // An unloaded project has no builds, so no line below them either.
            // "Properties" is the last, below a line of its own.
            ? [.. builds, publish, .. node.IsUnloaded ? (object[])[] : [new Separator()], .. loads, copy, new Separator(), item,
               .. entries.Where(menu => menu != item && menu != copy && menu != publish && menu != properties && !builds.Contains(menu) && !loads.Contains(menu)),
               .. hasProperties ? [new Separator()] : (object[])[], properties]
            : [.. first, .. entries.Where(menu => !first.Contains(menu) && menu != add), add];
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

    // Opens a directory in TinyExplorer ("texp <path>") when the Start menu has it, otherwise in File Explorer.
    // file: the file the command is about, if any; TinyExplorer is given its path rather than the directory's.
    internal static ProcessStartInfo FolderCommand(string directory, string? file = null)
    {
        if (HasTinyExplorer())
        {
            // Through the command interpreter, as typed at a prompt: texp may be a batch file on the PATH.
            return new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
            {
                Arguments = $"/c texp {Quote}{file ?? directory}{Quote}",
                UseShellExecute = false,
                CreateNoWindow = true
            };
        }

        var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        start.ArgumentList.Add(directory);
        return start;
    }

    private const char Quote = '"';

    private static bool HasTinyExplorer()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu })
        {
            try
            {
                var menu = Environment.GetFolderPath(folder);
                if (menu.Length > 0 && Directory.EnumerateFiles(menu, "TinyExplorer*.lnk", SearchOption.AllDirectories).Any())
                    return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Could not read the Start menu: {0}", error.Message);
            }
        }
        return false;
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
