using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

public partial class MainWindow
{
    private IDebugSession? debugger;
    private string debugName = "";

    private bool CanDebug => folderProject is not null && hasRunConfiguration && solutionLoad is null && !closing;

    // F5 starts a debugged run, and continues one that is stopped.
    private void StartOrContinueDebug(object sender, RoutedEventArgs e)
    {
        if (debugger is null)
        {
            RememberBottomTab();
            if (activeSolution is not null)
                _ = RunStartupProjectAsync(debug: true);
            else if (CanDebug)
                RunSelectedConfiguration(debug: true);
        }
        else
        {
            debugger.Resume("continue");
        }
    }

    private void PauseDebug(object sender, RoutedEventArgs e) => debugger?.Pause();

    private void StepOver(object sender, RoutedEventArgs e) => debugger?.Resume("next");

    private void StepInto(object sender, RoutedEventArgs e) => debugger?.Resume("step");

    private void StepOut(object sender, RoutedEventArgs e) => debugger?.Resume("return");

    private void StopDebug(object sender, RoutedEventArgs e) => debugger?.Stop();

    private static bool InHistoryView(DependencyObject? element)
    {
        for (; element is not null; element = element is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                 ? System.Windows.Media.VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
        {
            if (element is HistoryView { CanRefresh: true })
                return true;
        }
        return false;
    }

    // F10 is a system key, which a key binding does not see; so all the debug keys are read here.
    private void DebugKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        // F5 in a list of commits reads the list again; it is left to that view.
        if (key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None && debugger is null && InHistoryView(Keyboard.FocusedElement as DependencyObject))
            return;
        // Ctrl+- and Ctrl+Shift+-: back and forward among the places the caret was at.
        if (HandlePlaceKey(e))
            return;
        // Shift+F9 makes a watch of what is selected in the editor, or of the word at the caret.
        if (key == Key.F9 && Keyboard.Modifiers == ModifierKeys.Shift)
        {
            if (AddWatchFromEditor())
                e.Handled = true;
            return;
        }
        // Ctrl+Alt+B shows the Breakpoints view.
        if (key == Key.B && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt))
        {
            e.Handled = true;
            ShowBreakpoints();
            return;
        }
        // Ctrl+Shift+Q builds the whole solution, as "Build Solution" of its node does.
        if (key == Key.Q && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            // What is built is what is on disk: the files being edited are saved first.
            if ((activeSolution is not null || folderProject is not null) && projectOperation is null && !SaveAllEditors())
            {
                e.Handled = true;
                return;
            }
            if (activeSolution is { } solution)
            {
                e.Handled = true;
                RunBuildAction(new MenuItem { Tag = solution.Root, CommandParameter = nameof(ProjectAction.Build) }, e);
            }
            else if (folderProject is { Type: FolderProjectType.Go })
            {
                e.Handled = true;
                RunGoBuild();
            }
            else if (folderProject is { Type: FolderProjectType.Python })
            {
                e.Handled = true;
                RunPythonCheck();
            }
            return;
        }
        // F11 in a diff shows it on the whole screen, and back; while a program is debugged it steps.
        if (key == Key.F11 && Keyboard.Modifiers == ModifierKeys.None && debugger is null &&
            DiffTabOf(sender) is { } diff)
        {
            e.Handled = true;
            ToggleDiffFullScreen(diff);
            return;
        }
        var shift = Keyboard.Modifiers == ModifierKeys.Shift;
        if (Keyboard.Modifiers != ModifierKeys.None && !shift)
            return;

        if (key == Key.F5 && !shift && debugger is null && activeSolution is not null)
        {
            RememberBottomTab();
            _ = RunStartupProjectAsync(debug: true);
        }
        else if (key == Key.F5 && !shift && (debugger is null ? CanDebug : debugger.IsStopped))
            StartOrContinueDebug(this, e);
        else if (key == Key.F5 && shift && debugger is not null)
            debugger.Stop();
        // For as long as a program is debugged these two keys are steps and nothing else: pressed
        // while it runs they do nothing, instead of F10 going to the menu of the window, which
        // then takes the key pressed next.
        else if (key == Key.F10 && !shift && debugger is not null)
            debugger.Resume("next");
        else if (key == Key.F11 && debugger is not null)
            debugger.Resume(shift ? "return" : "step");
        else
            return;
        e.Handled = true;
    }

    private void UpdateDebugUi()
    {
        var stopped = debugger is { IsStopped: true };
        // Loading ends without a word to this method, so it is asked about again when the button is used.
        DebugButton.IsEnabled = debugger is null &&
                                (folderProject is not null && hasRunConfiguration || activeSolution is not null);
        ContinueButton.IsEnabled = stopped;
        PauseButton.IsEnabled = debugger is { IsStopped: false };
        foreach (var button in new[] { DebugButton, ContinueButton, PauseButton })
            button.Opacity = button.IsEnabled ? 1 : 0.35;
        DebugControls.Visibility = debugger is null ? Visibility.Collapsed : Visibility.Visible;
        StepOverButton.IsEnabled = StepIntoButton.IsEnabled = StepOutButton.IsEnabled = stopped;
    }

    // The tab of the pane under the editors that was shown when debugging was asked for, before the
    // build that precedes it put the build output there. It is shown again when debugging ends.
    private RadioButton? tabBeforeDebug;

    private RadioButton? CheckedBottomTab() =>
        new[] { BuildOutputTab, ErrorListTab, FindResultsTab, FindResultsTab2, FindResultsTab3, DebugTab, BreakpointsTab }
            .FirstOrDefault(tab => tab.IsChecked == true);

    private void RememberBottomTab() => tabBeforeDebug = CheckedBottomTab();

    // start: the command that runs the script, with the helper of the debugger already in it.
    private void StartDebugging(RunConfiguration configuration, IDebugSession session, ProcessStartInfo start)
    {
        Process console;
        try
        {
            console = Process.Start(start) ?? throw new InvalidOperationException("프로세스를 시작하지 못했습니다.");
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            session.Stop();
            Status.Text = $"{configuration.Name} · 디버그를 시작하지 못했습니다.";
            MessageBox.Show(this, error.Message, $"Debug - {configuration.Name}", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        debugger = session;
        debugName = configuration.Name;
        var previousTab = tabBeforeDebug ?? CheckedBottomTab();
        tabBeforeDebug = null;
        ShowBottomPane(findResults: false);
        DebugTab.IsChecked = true;
        session.Failed += message =>
        {
            Status.Text = $"{debugName} · 디버그를 시작하지 못했습니다.";
            MessageBox.Show(this, message, $"Debug - {debugName}", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        session.Stopped += (reason, error, frames) =>
        {
            if (!ReferenceEquals(debugger, session))
                return;
            ShowBottomPane(findResults: false);
            DebugTab.IsChecked = true;
            DebugMessage.Text = error ?? "";
            DebugMessage.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
            DebugStack.ItemsSource = frames;
            DebugStack.SelectedIndex = frames.Count > 0 ? 0 : -1;
            Status.Text = reason == "exception"
                ? $"{debugName} · 처리되지 않은 예외로 중단됨: {error}"
                : $"{debugName} · {(reason == "pause" ? "일시 중지됨" : "중단됨")} ({frames.FirstOrDefault()?.Display})";
            stopStatus = Status.Text;
            UpdateDebugUi();
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            BringToFront();
        };
        session.Resumed += () =>
        {
            if (!ReferenceEquals(debugger, session))
                return;
            ClearDebugState();
            Status.Text = $"{debugName} · 디버그 실행 중";
            UpdateDebugUi();
        };
        session.Ended += () =>
        {
            console.Dispose();
            FlushDebugOutput();
            if (!ReferenceEquals(debugger, session))
                return;
            debugger = null;
            ClearDebugState();
            if (!closing)
            {
                // Not when another tab was chosen meanwhile: that one is what is wanted now.
                if (DebugTab.IsChecked == true && previousTab is not null)
                    previousTab.IsChecked = true;
                Status.Text = $"{debugName} · 디버그 종료";
                UpdateDebugUi();
            }
        };
        Status.Text = $"{debugName} · 디버그 실행 중";
        UpdateDebugUi();
        session.Attach(console);
    }

    // Puts the window before the others, as when the program being debugged stops. The input of
    // this window is never joined to that of the window in front (AttachThreadInput): that window
    // is often the program being debugged, whose thread is stopped at the breakpoint, and a call
    // that then waits for it never returns, with the button that would let it run again.
    private void BringToFront()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == 0)
            return;
        if (IsIconic(handle))
            ShowWindow(handle, 9);
        var front = GetForegroundWindow();
        if (front != handle)
        {
            SetForegroundWindow(handle);
            if (GetForegroundWindow() != handle)
            {
                // Refused: above the others for a moment puts it in view at least.
                var above = Topmost;
                Topmost = true;
                Topmost = above;
            }
        }
        Activate();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(nint window, int command);


    // What the status bar said when the program stopped.
    private string? stopStatus;

    private void ClearDebugState()
    {
        stopStatus = null;
        Breakpoints.SetCurrent(null);
        DebugStack.ItemsSource = null;
        DebugVariables.ItemsSource = null;
        DebugMessage.Visibility = Visibility.Collapsed;
        // The watches stay, without values.
        _ = ShowWatchesAsync();
    }

    // The variables of the frame, and its line in the editor. Only the innermost frame is where the program is.
    private async void SelectDebugFrame(object sender, SelectionChangedEventArgs e)
    {
        if (DebugStack.SelectedItem is not DebugFrame frame || debugger is not { IsStopped: true } session)
            return;

        ShowDebugVariables(frame, session);
        _ = ShowWatchesAsync();
        if (!File.Exists(frame.File))
            return;
        if (DebugStack.SelectedIndex == 0)
            Breakpoints.SetCurrent((frame.File, frame.Line));
        var tab = await OpenPlainEditorAsync(frame.File);
        if (tab is null || !ReferenceEquals(debugger, session) || !ReferenceEquals(DebugStack.SelectedItem, frame))
            return;
        // Opening the file wrote its path there; that the program is stopped, and why, matters more.
        if (session.IsStopped && DebugStack.SelectedIndex == 0 && stopStatus is not null)
            Status.Text = stopStatus;
        if (frame.Line >= 1 && frame.Line <= tab.Editor.Document.LineCount)
            Reveal(tab.Editor, tab.Editor.Document.GetLineByNumber(frame.Line).Offset, 0);
    }
}
