using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

// "Search Solution Explorer": text in the box over the tree leaves in it only the files whose names
// have the text, below the nodes they belong to.
public partial class MainWindow
{
    private bool ExplorerFiltered => ExplorerSearch.Text.Trim().Length > 0;

    private void ExplorerSearchChanged(object sender, TextChangedEventArgs e) => ApplyExplorerSearch();

    private void ExplorerSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ExplorerSearch.Text.Length > 0)
        {
            e.Handled = true;
            ExplorerSearch.Clear();
        }
        else if (e.Key is Key.Down or Key.Enter && SolutionTree.Items.Count > 0)
        {
            // On to the tree, to the first file found.
            e.Handled = true;
            var node = (ExplorerNode)SolutionTree.Items[0];
            while (ExplorerFiltered && node.Children.Count > 0)
                node = node.Children[0];
            node.IsSelected = true;
            if (SolutionTree.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem item)
                item.Focus();
        }
    }

    // Shows the tree as the text in the box asks: all of it, or a copy with only the files found.
    private void ApplyExplorerSearch()
    {
        var text = ExplorerSearch.Text.Trim();
        ExplorerSearchHint.Visibility = ExplorerSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (workspaceRoot is not { } root)
            return;
        if (text.Length == 0)
        {
            if (SolutionTree.ItemsSource is not ExplorerNode[] { Length: 1 } shown || shown[0] != root)
                SolutionTree.ItemsSource = new[] { root };
            return;
        }

        var found = 0;
        SolutionTree.ItemsSource = new[] { Copy(root) ?? Clone(root, []) };
        Status.Text = $"Search Solution Explorer · \"{text}\" · 파일 {found}개";

        ExplorerNode? Copy(ExplorerNode node)
        {
            var children = node.Children.Select(Copy).OfType<ExplorerNode>().ToList();
            var matches = IsFileNode(node) && node.Name.Contains(text, StringComparison.OrdinalIgnoreCase);
            if (matches)
                found++;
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
