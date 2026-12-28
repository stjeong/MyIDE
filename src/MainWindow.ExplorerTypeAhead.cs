using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

// Typing in the explorer selects a node by the start of its name: among the nodes below the
// selected one when it is open, else among those beside it.
public partial class MainWindow
{
    private string typedInExplorer = "";
    private long typedInExplorerAt;
    // The node whose children are searched while the typing goes on.
    private ExplorerNode? typedInExplorerScope;

    private void ExplorerTypeAhead(object sender, TextCompositionEventArgs e)
    {
        if (e.OriginalSource is TextBox || renaming || e.Text.Length == 0 || e.Text.Any(char.IsControl) ||
            Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) ||
            SolutionTree.SelectedItem is not ExplorerNode selected || selected.IsRenaming ||
            (SolutionTree.ItemsSource as IEnumerable<ExplorerNode>)?.Select(root => ChainTo(root, selected))
                .FirstOrDefault(found => found is not null) is not { } chain)
            return;

        // What is typed within a second of the last key goes on with the same text.
        var now = Environment.TickCount64;
        var goesOn = typedInExplorer.Length > 0 && now - typedInExplorerAt < 1000;
        typedInExplorerAt = now;
        // A space starts nothing: it is only part of a name being typed.
        if (!goesOn && string.IsNullOrWhiteSpace(e.Text))
            return;
        e.Handled = true;
        typedInExplorer = goesOn ? typedInExplorer + e.Text : e.Text;

        // Where to look: below the selected node when it shows children, else beside it. While the
        // typing goes on, where it began, as long as the selection is still there.
        var parent = chain.Count > 1 ? chain[^2] : null;
        List<ExplorerNode> scope;
        if (goesOn && typedInExplorerScope is { } began && ReferenceEquals(began, parent))
            scope = chain[..^1];
        else if (selected.IsExpanded && selected.Children.Any(child => !child.IsHidden))
            scope = chain;
        else if (parent is not null)
            scope = chain[..^1];
        else
            return;
        typedInExplorerScope = scope[^1];

        var candidates = scope[^1].Children.Where(child => !child.IsHidden).ToList();
        var at = candidates.IndexOf(selected);
        // The same letter again and again steps through the nodes that start with it.
        var repeated = typedInExplorer.Length > 1 && typedInExplorer.All(letter =>
            char.ToUpperInvariant(letter) == char.ToUpperInvariant(typedInExplorer[0]));
        var prefix = repeated ? typedInExplorer[..1] : typedInExplorer;
        // A single letter looks after the selected node, more letters from it on; then from the top.
        var from = at < 0 ? 0 : prefix.Length == 1 ? at + 1 : at;
        var found = candidates.Skip(from).Concat(candidates.Take(from))
            .FirstOrDefault(node => node.Name.StartsWith(prefix, StringComparison.CurrentCultureIgnoreCase));
        if (found is not null && !ReferenceEquals(found, selected))
            SelectExplorerChain([.. scope, found], focus: true);
    }

    // The nodes from the root down to the node; null when the tree does not have it.
    private static List<ExplorerNode>? ChainTo(ExplorerNode root, ExplorerNode node)
    {
        var chain = new List<ExplorerNode>();
        return Find(root) ? chain : null;

        bool Find(ExplorerNode at)
        {
            chain.Add(at);
            if (ReferenceEquals(at, node) || at.Children.Any(Find))
                return true;
            chain.RemoveAt(chain.Count - 1);
            return false;
        }
    }
}
