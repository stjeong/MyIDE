using System.Windows.Controls;

namespace MyIDE;

public sealed class ExplorerItemsPanel : VirtualizingStackPanel
{
    internal void Realize(int index) => BringIndexIntoView(index);
}
