using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MyIDE;

// F11 in a diff: the diff alone fills the screen, in a window without a frame; F11 again puts it
// back where it was, among the tabs of the main window or in its own window. With the mouse at the
// top edge of the screen a round button with a cross appears for some seconds; it ends the full
// screen and leaves the diff in a window of its own.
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
        if (floatingTabs.TryGetValue(tab, out var window) && fullScreen.ContainsKey(window))
        {
            LeaveFullScreen(tab, window, backToMain: true);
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
        ShowLeaveButtonAtTop(tab, shown);
        FocusTabContent(tab);
    }

    private readonly Dictionary<Window, Action> fullScreenCleanups = [];

    // backToMain: a diff that came from the tabs of the main window goes back among them; without
    // it the diff stays in its own window, of the size that had before.
    private void LeaveFullScreen(TabItem tab, Window window, bool backToMain)
    {
        if (!fullScreen.Remove(window, out var before))
            return;
        if (fullScreenCleanups.Remove(window, out var cleanup))
            cleanup();
        window.WindowState = WindowState.Normal;
        window.WindowStyle = before.Style;
        window.ResizeMode = before.Resize;
        window.WindowState = before.FromMain ? WindowState.Normal : before.State;
        if (before.FromMain && backToMain)
            AttachTab(tab);
        FocusTabContent(tab);
    }

    // The button of a full screen window: shown for five seconds when the mouse comes to the top
    // edge, and as long as the mouse is on it.
    private void ShowLeaveButtonAtTop(TabItem tab, Window window)
    {
        const double Size = 44;
        var cross = new TextBlock
        {
            Text = "✕", FontSize = 18, Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var circle = new Border
        {
            Width = Size, Height = Size, CornerRadius = new CornerRadius(Size / 2), Child = cross, Cursor = Cursors.Hand,
            Background = new SolidColorBrush(Color.FromArgb(0xD0, 0x20, 0x20, 0x20)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            ToolTip = "전체 화면 끝내기 (F11)"
        };
        System.Windows.Automation.AutomationProperties.SetName(circle, "전체 화면 끝내기");
        var popup = new Popup
        {
            Child = circle, AllowsTransparency = true, StaysOpen = true, Placement = PlacementMode.Relative,
            PlacementTarget = window.Content as UIElement ?? window, VerticalOffset = 12
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) =>
        {
            // Not from under the mouse.
            if (circle.IsMouseOver)
                return;
            timer.Stop();
            popup.IsOpen = false;
        };
        void Moved(object sender, MouseEventArgs e)
        {
            if (e.GetPosition(window).Y > 3)
                return;
            popup.HorizontalOffset = (window.ActualWidth - Size) / 2;
            popup.IsOpen = true;
            timer.Stop();
            timer.Start();
        }
        circle.MouseEnter += (_, _) => circle.Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x50, 0x50, 0x50));
        circle.MouseLeave += (_, _) => circle.Background = new SolidColorBrush(Color.FromArgb(0xD0, 0x20, 0x20, 0x20));
        circle.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            LeaveFullScreen(tab, window, backToMain: false);
        };
        window.PreviewMouseMove += Moved;
        void Deactivated(object? sender, EventArgs e)
        {
            timer.Stop();
            popup.IsOpen = false;
        }
        // A popup stays above other programs too: not while this window is behind them.
        window.Deactivated += Deactivated;
        fullScreenCleanups[window] = () =>
        {
            timer.Stop();
            popup.IsOpen = false;
            window.PreviewMouseMove -= Moved;
            window.Deactivated -= Deactivated;
        };
        window.Closed += (_, _) =>
        {
            if (fullScreenCleanups.Remove(window, out var cleanup))
                cleanup();
        };
    }
}
