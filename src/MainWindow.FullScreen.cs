using System.Windows;
using System.Windows.Controls;

namespace MyIDE;

// F11 in a diff: the diff alone fills the screen, in a window without a frame; F11 again puts it
// back where it was, among the tabs of the main window or in its own window.
public partial class MainWindow
{
    private readonly Dictionary<Window, (WindowStyle Style, ResizeMode Resize, WindowState State, bool FromMain)> fullScreen = [];

    // The diff the key is meant for: that of the floating window it was pressed in, or the selected
    // tab of the main window while the focus is in it.
    private TabItem? DiffTabOf(object sender)
    {
        var tab = sender is Window window && window != this
            ? floatingTabs.FirstOrDefault(pair => pair.Value == window).Key
            : EditorTabs.SelectedItem is TabItem { Content: UIElement { IsKeyboardFocusWithin: true } } selected ? selected : null;
        return tab is { Content: DiffView or FileDiffView } ? tab : null;
    }

    private void ToggleDiffFullScreen(TabItem tab)
    {
        if (floatingTabs.TryGetValue(tab, out var window) && fullScreen.Remove(window, out var before))
        {
            window.WindowState = WindowState.Normal;
            window.WindowStyle = before.Style;
            window.ResizeMode = before.Resize;
            window.WindowState = before.State;
            if (before.FromMain)
                AttachTab(tab);
            FocusTabContent(tab);
            return;
        }

        var fromMain = window is null;
        if (fromMain)
        {
            // Onto the screen the main window is on.
            DetachTab(tab, PointToScreen(new Point(ActualWidth / 2, ActualHeight / 2)));
            if (!floatingTabs.TryGetValue(tab, out window))
                return;
        }
        var shown = window!;
        fullScreen[shown] = (shown.WindowStyle, shown.ResizeMode, shown.WindowState, fromMain);
        shown.Closed += (_, _) => fullScreen.Remove(shown);
        // Maximized without a frame covers the whole screen, the task bar too; the state has to
        // change after the style for that.
        shown.WindowState = WindowState.Normal;
        shown.WindowStyle = WindowStyle.None;
        shown.ResizeMode = ResizeMode.NoResize;
        shown.WindowState = WindowState.Maximized;
        FocusTabContent(tab);
    }
}
