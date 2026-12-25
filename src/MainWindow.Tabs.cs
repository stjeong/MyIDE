using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;

namespace MyIDE;

public partial class MainWindow
{
    // Tabs dragged out of the main window, each in a window of its own. They stay the same TabItem
    // objects, so everything that works on tabs finds them through AllTabs.
    private readonly Dictionary<TabItem, Window> floatingTabs = [];
    private TabItem? dragTab;
    private Point dragStart;

    private IEnumerable<TabItem> AllTabs() => EditorTabs.Items.OfType<TabItem>().Concat(floatingTabs.Keys);

    // Brings a tab to the front wherever it lives.
    private void ActivateTab(TabItem tab)
    {
        if (floatingTabs.TryGetValue(tab, out var window))
        {
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
            return;
        }
        EditorTabs.SelectedItem = tab;
        EditorTabs.UpdateLayout();
    }

    private void BeginTabDrag(object sender, MouseButtonEventArgs e)
    {
        dragTab = null;
        // Tab content is not inside the TabItem visually, so only a press on a header reaches one.
        for (var element = e.OriginalSource as DependencyObject; element is not null && element != EditorTabs;
             element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
        {
            if (element is Button)
                return;
            if (element is TabItem tab)
            {
                dragTab = tab;
                dragStart = e.GetPosition(this);
                return;
            }
        }
    }

    private void DragTab(object sender, MouseEventArgs e)
    {
        if (dragTab is not { } tab)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndTabDrag();
            return;
        }

        if (Mouse.Captured != EditorTabs)
        {
            var moved = e.GetPosition(this) - dragStart;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            // Capture keeps the moves coming after the pointer has left the window.
            Mouse.Capture(EditorTabs, CaptureMode.SubTree);
        }

        // Both are in screen pixels, so the test also holds for the title bar and across monitors.
        if (!GetCursorPos(out var cursor) || !GetWindowRect(new WindowInteropHelper(this).Handle, out var bounds) ||
            (cursor.X >= bounds.Left && cursor.X < bounds.Right && cursor.Y >= bounds.Top && cursor.Y < bounds.Bottom))
            return;

        EndTabDrag();
        DetachTab(tab, new Point(cursor.X, cursor.Y));
    }

    private void EndTabDrag(object sender, MouseEventArgs e) => EndTabDrag();

    private void EndTabDrag()
    {
        dragTab = null;
        if (Mouse.Captured == EditorTabs)
            Mouse.Capture(null);
    }

    private void DetachTab(TabItem tab, Point screenPixel)
    {
        var size = new Size(Math.Max(480, EditorTabs.ActualWidth), Math.Max(320, EditorTabs.ActualHeight));
        var index = EditorTabs.Items.IndexOf(tab);
        EditorTabs.Items.Remove(tab);
        if (EditorTabs.HasItems && EditorTabs.SelectedItem is null)
            EditorTabs.SelectedIndex = Math.Min(index, EditorTabs.Items.Count - 1);
        UpdateEditorVisibility();

        var host = new TabControl { BorderThickness = new Thickness(0), Padding = new Thickness(0) };
        host.SetResourceReference(BackgroundProperty, "Brush151922");
        host.Items.Add(tab);
        tab.IsSelected = true;
        var origin = PresentationSource.FromVisual(this)?.CompositionTarget.TransformFromDevice.Transform(screenPixel)
            ?? screenPixel;
        var window = new Window
        {
            Content = host,
            Width = size.Width,
            Height = size.Height,
            // Puts the pointer on the new title bar, where the drag continues.
            Left = origin.X - 80,
            Top = origin.Y - 14,
            WindowStartupLocation = WindowStartupLocation.Manual,
            FontFamily = FontFamily,
            FontSize = FontSize,
            UseLayoutRounding = true
        };
        window.SetResourceReference(BackgroundProperty, "Brush151922");
        window.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        if (tab.Header is Panel { Children: [TextBlock caption, ..] })
            window.SetBinding(TitleProperty, new Binding(nameof(TextBlock.Text)) { Source = caption });

        window.CommandBindings.Add(new CommandBinding(ApplicationCommands.Save,
            (_, _) =>
            {
                if (tab.Tag is EditorTab document)
                    SaveEditorFile(document);
            },
            (_, args) => args.CanExecute = tab.Tag is EditorTab document && CanSaveEditorFile(document)));
        window.CommandBindings.Add(new CommandBinding(CloseEditorCommand, (_, _) => CloseEditor(tab)));
        window.InputBindings.Add(new KeyBinding(ApplicationCommands.Save, Key.S, ModifierKeys.Control));
        window.CommandBindings.Add(new CommandBinding(RunCommand, RunProject, CanRunProject));
        window.InputBindings.Add(new KeyBinding(RunCommand, Key.F5, ModifierKeys.Control));
        window.PreviewKeyDown += DebugKeyDown;
        // Esc closes a diff that floats, unless something inside (a completion list, the find bar) used the key.
        window.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && tab.Content is DiffView or FileDiffView)
            {
                args.Handled = true;
                window.Close();
            }
        };
        window.InputBindings.Add(new KeyBinding(CloseEditorCommand, Key.F4, ModifierKeys.Control));
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        window.Closing += (_, args) =>
        {
            // CloseEditor and the main window closing have already dealt with the tab.
            if (closing || !floatingTabs.ContainsKey(tab))
                return;

            if (tab.Tag is EditorTab document && !ConfirmClose(document))
            {
                args.Cancel = true;
                return;
            }
            floatingTabs.Remove(tab);
            RepositoryTabClosed(tab);
            (tab.Tag as EditorTab)?.CSharp?.Dispose();
            CommandManager.InvalidateRequerySuggested();
        };

        var back = new MenuItem { Header = "Move to Main Document Group" };
        back.Click += (_, _) => AttachTab(tab);
        tab.ContextMenu = new ContextMenu { Items = { back } };
        floatingTabs.Add(tab, window);
        window.Show();
        FocusTabContent(tab);
        CommandManager.InvalidateRequerySuggested();
        if (Mouse.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                window.DragMove();
            }
            catch (InvalidOperationException)
            {
                // The button was released between the check and the call.
            }
        }
    }

    // The menu of a tab while it is among the main window's tabs. DetachTab swaps it for its own.
    private ContextMenu CreateTabMenu(TabItem tab)
    {
        var closeOthers = new MenuItem { Header = "Close other tabs" };
        closeOthers.Click += (_, _) => CloseOtherTabs(tab);
        var detach = new MenuItem { Header = "Float" };
        detach.Click += (_, _) =>
        {
            if (GetCursorPos(out var cursor))
                DetachTab(tab, new Point(cursor.X, cursor.Y));
        };
        var hex = new MenuItem { Header = "HEX 덤프로 보기", IsCheckable = true };
        hex.Click += async (_, _) => await ShowHexDumpAsync(tab, hex.IsChecked);
        var explorer = new MenuItem { Header = "Explorer" };
        explorer.Click += (_, _) => OpenTabLocation(tab, terminal: false);
        var terminal = new MenuItem { Header = "Terminal" };
        terminal.Click += (_, _) => OpenTabLocation(tab, terminal: true);
        var openIn = new MenuItem { Header = "Open in", Items = { explorer, terminal } };
        // The path of the file the tab shows.
        string? PathOfTab() => tab.Tag is EditorTab { Path: var path } && Path.IsPathFullyQualified(path) ? path : null;
        var copyPath = new MenuItem { Header = "Copy Full Path" };
        copyPath.Click += (_, _) =>
        {
            if (PathOfTab() is not { } path)
                return;
            try
            {
                Clipboard.SetText(path);
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                Status.Text = "클립보드에 경로를 복사할 수 없습니다.";
            }
        };
        var menu = new ContextMenu { Items = { closeOthers, detach, openIn, copyPath, new Separator(), hex } };
        menu.Opened += (_, _) =>
        {
            copyPath.IsEnabled = PathOfTab() is not null;
            closeOthers.IsEnabled = EditorTabs.Items.Count > 1;
            openIn.IsEnabled = TabLocation(tab) is not null;
            // Only a tab that shows one file as text has something to switch.
            hex.IsEnabled = tab is { Tag: EditorTab, Content: DockPanel };
            hex.IsChecked = HexPane(tab) is not null;
        };
        return menu;
    }

    // The directory a tab is about, and the file in it if it is about one; null for a tab without
    // a place on disk, such as a comparison of two files.
    private static (string Directory, string? File)? TabLocation(TabItem tab)
    {
        var path = tab.Tag switch
        {
            EditorTab document => document.Path,
            ToolTab tool => tool.Path,
            _ => null
        };
        if (path is null)
            return null;
        if (Directory.Exists(path))
            return (path, null);
        return Path.IsPathFullyQualified(path) && Path.GetDirectoryName(path) is { } directory && Directory.Exists(directory)
            ? (directory, File.Exists(path) ? path : null) : null;
    }

    private void OpenTabLocation(TabItem tab, bool terminal)
    {
        if (TabLocation(tab) is not var (directory, file))
            return;

        try
        {
            if (!terminal)
            {
                using var shown = Process.Start(FolderCommand(directory, file));
                return;
            }
            try
            {
                // Windows Terminal, where it is installed.
                var start = new ProcessStartInfo("wt.exe") { UseShellExecute = true, WorkingDirectory = directory };
                start.ArgumentList.Add("-d");
                start.ArgumentList.Add(directory);
                using var window = Process.Start(start);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                using var prompt = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
                {
                    UseShellExecute = true, WorkingDirectory = directory
                });
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            Status.Text = $"{directory} · 열 수 없습니다. {error.Message}";
        }
    }

    private static TextEditor? HexPane(TabItem tab) =>
        (tab.Content as DockPanel)?.Children.OfType<TextEditor>().FirstOrDefault(editor => editor.Tag is HexDumpTag);

    private sealed class HexDumpTag;

    // Switches an editor tab between the file's text and a dump of the file's bytes. The text editor
    // stays in the tab, hidden, so unsaved changes and everything that refers to it are kept.
    private async Task ShowHexDumpAsync(TabItem tab, bool show)
    {
        if (tab is not { Tag: EditorTab document, Content: DockPanel panel })
            return;

        if (HexPane(tab) is { } shown)
        {
            panel.Children.Remove(shown);
            document.Editor.Visibility = Visibility.Visible;
            RefreshProjectPicker(document);
        }
        if (!show)
        {
            Status.Text = document.Path;
            Keyboard.Focus(document.Editor.TextArea);
            return;
        }

        string dump;
        try
        {
            if (new FileInfo(document.Path).Length > MaxHexDumpBytes)
            {
                Status.Text = $"HEX 덤프는 {MaxHexDumpBytes / (1024 * 1024)}MB 이하의 파일만 지원합니다. · {Path.GetFileName(document.Path)}";
                return;
            }
            dump = await Task.Run(() => HexDump.Format(File.ReadAllBytes(document.Path)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = $"{Path.GetFileName(document.Path)} · {error.Message}";
            return;
        }
        // The tab may have been closed or switched again while the file was read.
        if (closing || !ReferenceEquals(tab.Content, panel) || HexPane(tab) is not null)
            return;

        var pane = CreateTextEditor(dump);
        pane.IsReadOnly = true;
        pane.Tag = new HexDumpTag();
        AttachEditorKeys(pane, document.Path, code: false);
        document.Editor.Visibility = Visibility.Collapsed;
        if (document.ProjectPicker?.Parent is Border bar)
            bar.Visibility = Visibility.Collapsed;
        panel.Children.Add(pane);
        Keyboard.Focus(pane.TextArea);
        Status.Text = document.Editor.IsModified
            ? $"{document.Path} · HEX 덤프 (디스크에 저장된 내용 기준, 저장하지 않은 변경은 포함되지 않음)"
            : $"{document.Path} · HEX 덤프";
    }

    // A tab's content is its logical child, so a right-click in the content would open the tab's menu too.
    private static void KeepTabMenuOffContent(object sender, ContextMenuEventArgs e)
    {
        var content = ((TabItem)sender).Content;
        for (var element = e.OriginalSource as DependencyObject; element is not null; element = ParentOf(element))
        {
            if (ReferenceEquals(element, content))
            {
                e.Handled = true;
                return;
            }
            // Something in the content has a menu of its own, which is the one that opens.
            if (element is FrameworkElement { ContextMenu: not null } or FrameworkContentElement { ContextMenu: not null })
                return;
        }

        static DependencyObject? ParentOf(DependencyObject element) =>
            (element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : null)
            ?? LogicalTreeHelper.GetParent(element);
    }

    private void CloseOtherTabs(TabItem keep)
    {
        // Also the tabs that were moved out into windows of their own.
        foreach (var tab in AllTabs().Where(tab => tab != keep).ToArray())
        {
            CloseEditor(tab);
            // Still there: the user cancelled at the question about unsaved changes.
            if (EditorTabs.Items.Contains(tab) || floatingTabs.ContainsKey(tab))
                break;
        }
        EditorTabs.SelectedItem = keep;
        FocusTabContent(keep);
    }

    // Puts a detached tab back among the main window's tabs and closes the window it was in.
    private void AttachTab(TabItem tab)
    {
        // Out of the list first, so the window's Closing handler leaves the tab alone.
        if (!floatingTabs.Remove(tab, out var window))
            return;
        tab.ContextMenu = CreateTabMenu(tab);
        (tab.Parent as TabControl)?.Items.Remove(tab);
        window.Close();
        EditorTabs.Items.Add(tab);
        EditorTabs.SelectedItem = tab;
        UpdateEditorVisibility();
        Activate();
        FocusTabContent(tab);
        // Once more when the tab shows its content here: before that there is nothing that takes
        // the keyboard, and the keys of the content (F11 of a diff) would find it without focus.
        Dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(EditorTabs.SelectedItem, tab) || floatingTabs.ContainsKey(tab))
                return;
            Activate();
            FocusTabContent(tab);
        }, System.Windows.Threading.DispatcherPriority.Input);
        CommandManager.InvalidateRequerySuggested();
    }

    private static void FocusTabContent(TabItem tab)
    {
        if (HexPane(tab) is { } hex)
            Keyboard.Focus(hex.TextArea);
        else if (tab.Tag is EditorTab document)
            Keyboard.Focus(document.Editor.TextArea);
        else if (tab.Content is IToolTabView tool)
            tool.FocusView();
    }

    private void CloseFloatingTabs()
    {
        foreach (var window in floatingTabs.Values.ToArray())
            window.Close();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenRect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out ScreenPoint point);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out ScreenRect bounds);
}
