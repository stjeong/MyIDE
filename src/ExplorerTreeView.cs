using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyIDE;

// The tree of the solution explorer. To UI Automation it is the rows that are realized, each one element with the
// name of its node. The peers of TreeView and of what a row is made of (texts, icons, the expander) are many, and
// while an automation client listens (a screen reader, an input tool) every one that comes into view is announced
// to it: dragging the scroll bar of a large solution took half a second a step.
public sealed class ExplorerTreeView : TreeView
{
    protected override DependencyObject GetContainerForItemOverride() => new ExplorerTreeViewItem();

    protected override bool IsItemItsOwnContainerOverride(object item) => item is ExplorerTreeViewItem;

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    // The peers of the rows next below the element that are realized and shown.
    internal static List<AutomationPeer>? Rows(DependencyObject parent)
    {
        List<AutomationPeer>? rows = null;
        Collect(parent);
        return rows;

        void Collect(DependencyObject element)
        {
            var count = VisualTreeHelper.GetChildrenCount(element);
            for (var index = 0; index < count; index++)
            {
                var child = VisualTreeHelper.GetChild(element, index);
                if (child is UIElement { Visibility: not Visibility.Visible })
                    continue;
                if (child is ExplorerTreeViewItem row)
                    (rows ??= []).Add(UIElementAutomationPeer.CreatePeerForElement(row));
                // Not into what a row shows of its node: the rows below it are in its panel.
                else if (child is not ContentPresenter { Name: "PART_Header" })
                    Collect(child);
            }
        }
    }

    private sealed class Peer(ExplorerTreeView owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override List<AutomationPeer>? GetChildrenCore() => Rows(owner);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Tree;

        protected override string GetClassNameCore() => nameof(TreeView);
    }
}

public sealed class ExplorerTreeViewItem : TreeViewItem
{
    protected override DependencyObject GetContainerForItemOverride() => new ExplorerTreeViewItem();

    protected override bool IsItemItsOwnContainerOverride(object item) => item is ExplorerTreeViewItem;

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(ExplorerTreeViewItem owner) : FrameworkElementAutomationPeer(owner),
        IExpandCollapseProvider, ISelectionItemProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TreeItem;

        protected override string GetClassNameCore() => nameof(TreeViewItem);

        protected override List<AutomationPeer>? GetChildrenCore() => ExplorerTreeView.Rows(owner);

        protected override string GetNameCore() =>
            owner.DataContext is ExplorerNode node ? node.DisplayName : base.GetNameCore();

        public override object? GetPattern(PatternInterface pattern) => pattern switch
        {
            PatternInterface.ExpandCollapse or PatternInterface.SelectionItem => this,
            _ => base.GetPattern(pattern)
        };

        public ExpandCollapseState ExpandCollapseState => !owner.HasItems ? ExpandCollapseState.LeafNode
            : owner.IsExpanded ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;

        public void Expand()
        {
            Enabled();
            if (owner.HasItems)
                owner.IsExpanded = true;
        }

        public void Collapse()
        {
            Enabled();
            if (owner.HasItems)
                owner.IsExpanded = false;
        }

        public bool IsSelected => owner.IsSelected;

        public IRawElementProviderSimple? SelectionContainer
        {
            get
            {
                for (var parent = ItemsControl.ItemsControlFromItemContainer(owner); parent is not null;
                     parent = ItemsControl.ItemsControlFromItemContainer(parent))
                {
                    if (parent is ExplorerTreeView tree)
                        return ProviderFromPeer(CreatePeerForElement(tree));
                }
                return null;
            }
        }

        public void Select()
        {
            Enabled();
            owner.IsSelected = true;
        }

        public void AddToSelection() => Select();

        public void RemoveFromSelection() => owner.IsSelected = false;

        private void Enabled()
        {
            if (!IsEnabled())
                throw new ElementNotEnabledException();
        }
    }
}
