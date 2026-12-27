using System.Collections.Specialized;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

// "Search Solution Explorer": text in the box over the tree leaves in it only the files whose names
// have the text, below the nodes they belong to.
public partial class MainWindow
{
    // The tree shows a copy with only the files asked for, by the text or by a filter.
    private bool ExplorerFiltered => ExplorerSearch.Text.Trim().Length > 0 || filterChanged || filterOpen;

    // The filters of the funnel in the title: each leaves out part of the tree.
    private bool filterHideUnloaded, filterChanged, filterOpen;
    private string? explorerShown;

    private void ShowExplorerFilterMenu(object sender, RoutedEventArgs e)
    {
        foreach (var item in ExplorerFilterMenu.Items.OfType<MenuItem>())
        {
            item.IsChecked = item.Uid switch { "HideUnloaded" => filterHideUnloaded, "ChangedOnly" => filterChanged, _ => filterOpen };
            // A Go or Python folder has no projects that could be unloaded.
            if (item.Uid == "HideUnloaded")
                item.Visibility = folderProject is null ? Visibility.Visible : Visibility.Collapsed;
        }
        ExplorerFilterMenu.PlacementTarget = ExplorerFilterButton;
        ExplorerFilterMenu.IsOpen = true;
    }

    private void ExplorerFilterChanged(object sender, RoutedEventArgs e)
    {
        var item = (MenuItem)sender;
        switch (item.Uid)
        {
            case "HideUnloaded": filterHideUnloaded = item.IsChecked; break;
            case "ChangedOnly": filterChanged = item.IsChecked; break;
            default: filterOpen = item.IsChecked; break;
        }
        var on = filterHideUnloaded || filterChanged || filterOpen;
        ExplorerFilterButton.SetResourceReference(ForegroundProperty, on ? "BrushF5CF80" : "BrushEDF0F6");
        ExplorerFilterButton.ToolTip = on
            ? "필터: " + string.Join(", ", new[]
            {
                filterHideUnloaded ? "unloaded 프로젝트 제외" : null, filterChanged ? "변경된 파일만" : null, filterOpen ? "열린 파일만" : null
            }.OfType<string>())
            : "필터";
        ApplyExplorerSearch();
        if (!ExplorerFiltered)
            Status.Text = filterHideUnloaded ? "Filter · unloaded 프로젝트 제외" : "Filter · 없음";
    }

    // With "열린 파일만 보기" the tree follows the tabs as they are opened and closed.
    private void WatchExplorerFilter()
    {
        var waiting = false;
        ((INotifyCollectionChanged)EditorTabs.Items).CollectionChanged += (_, _) =>
        {
            if (!filterOpen || waiting)
                return;
            waiting = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                waiting = false;
                if (filterOpen && !closing)
                    ApplyExplorerSearch(force: false);
            });
        };
    }

    // In the tree itself only the unloaded projects are hidden; the copies leave them out.
    private void HideUnloaded(ExplorerNode node)
    {
        node.SetHidden(filterHideUnloaded && node.IsUnloaded);
        foreach (var child in node.Children)
            HideUnloaded(child);
    }

    // Typing does not search at once: the search starts when no key has followed for a second.
    private System.Windows.Threading.DispatcherTimer? explorerSearchTimer;

    private void ExplorerSearchChanged(object sender, TextChangedEventArgs e)
    {
        ExplorerSearchHint.Visibility = ExplorerSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (explorerSearchTimer is null)
        {
            explorerSearchTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            explorerSearchTimer.Tick += (_, _) => SearchExplorerNow();
        }
        explorerSearchTimer.Stop();
        // An emptied box shows the whole tree again without the wait.
        if (ExplorerSearch.Text.Trim().Length == 0)
            ApplyExplorerSearch();
        else
            explorerSearchTimer.Start();
    }

    // The search that typing put off, if one is waiting.
    private void SearchExplorerNow()
    {
        if (explorerSearchTimer is not { IsEnabled: true })
            return;
        explorerSearchTimer.Stop();
        ApplyExplorerSearch();
    }

    private void ExplorerSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ExplorerSearch.Text.Length > 0)
        {
            e.Handled = true;
            ExplorerSearch.Clear();
        }
        else if (e.Key is Key.Down or Key.Enter && SolutionTree.Items.Count > 0)
        {
            // On to the tree, to the first file found; Enter does not wait for the second to pass.
            e.Handled = true;
            SearchExplorerNow();
            if (SolutionTree.Items.Count == 0)
                return;
            var node = (ExplorerNode)SolutionTree.Items[0];
            while (ExplorerFiltered && node.Children.Count > 0)
                node = node.Children[0];
            node.IsSelected = true;
            if (SolutionTree.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem item)
                item.Focus();
        }
    }

    // Shows the tree as the text in the box asks: all of it, or a copy with only the files found.
    // force: also when the same files are shown as before, since what is said of them may differ.
    private void ApplyExplorerSearch(bool force = true)
    {
        var text = ExplorerSearch.Text.Trim();
        ExplorerSearchHint.Visibility = ExplorerSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (workspaceRoot is not { } root)
            return;
        HideUnloaded(root);
        if (!ExplorerFiltered)
        {
            explorerShown = null;
            if (SolutionTree.ItemsSource is not ExplorerNode[] { Length: 1 } shown || shown[0] != root)
                SolutionTree.ItemsSource = new[] { root };
            return;
        }

        var open = filterOpen
            ? EditorTabs.Items.OfType<TabItem>().Select(tab => tab.Tag).OfType<EditorTab>().Select(tab => tab.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var found = 0;
        var signature = new StringBuilder($"{text}|{filterHideUnloaded}|{filterChanged}|{filterOpen}");
        var copy = Copy(root) ?? Clone(root, []);
        var shownNow = signature.ToString();
        if (!force && shownNow == explorerShown)
            return;
        explorerShown = shownNow;
        SolutionTree.ItemsSource = new[] { copy };
        Status.Text = text.Length > 0 ? $"Search Solution Explorer · \"{text}\" · 파일 {found}개" : $"Filter · 파일 {found}개";

        ExplorerNode? Copy(ExplorerNode node)
        {
            if (filterHideUnloaded && node.IsUnloaded)
                return null;
            var children = node.Children.Select(Copy).OfType<ExplorerNode>().ToList();
            var matches = IsFileNode(node) && (text.Length == 0 || node.Name.Contains(text, StringComparison.OrdinalIgnoreCase)) &&
                          (!filterChanged || node.GitState == GitFileState.Changed) &&
                          (open is null || node.PathHint is { } file && open.Contains(file));
            if (matches)
            {
                found++;
                signature.Append('\n').Append(node.PathHint);
            }
            return matches || children.Count > 0 ? Clone(node, children) : null;
        }

        static ExplorerNode Clone(ExplorerNode node, List<ExplorerNode> children)
        {
            var copy = new ExplorerNode(node.Name, node.Icon, node.PathHint)
            {
                SolutionEntryId = node.SolutionEntryId,
                SourceProject = node.SourceProject,
                Original = node,
                DirectoryPath = node.DirectoryPath,
                IsExternal = node.IsExternal,
                IsDependency = node.IsDependency,
                IsPackage = node.IsPackage,
                ReferringProject = node.ReferringProject,
                HasError = node.HasError,
                WorkspaceKey = node.WorkspaceKey,
                ProjectCount = node.ProjectCount,
                IsExpanded = true
            };
            copy.SetGitState(node.GitState);
            copy.SetGoModule(node.IsGoModule);
            copy.ProjectKind = node.ProjectKind;
            copy.SetStartup(node.IsStartup);
            copy.SetChildren(children);
            return copy;
        }
    }

    // The copies show what git says of the nodes they stand for.
    private void SyncExplorerSearchStates()
    {
        if (ExplorerFiltered && SolutionTree.ItemsSource is ExplorerNode[] shown)
        {
            foreach (var node in shown)
                Sync(node);
        }

        static void Sync(ExplorerNode node)
        {
            if (node.Original is { } original)
                node.SetGitState(original.GitState);
            foreach (var child in node.Children)
                Sync(child);
        }
    }
}
