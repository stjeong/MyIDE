using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

// A breakpoint as the Breakpoints view lists it.
internal sealed record BreakpointRow(string Path, int Line, string? Condition, string Text, bool Enabled)
{
    public string Dot => Enabled ? "●" : "○";
    public string Place => $"{System.IO.Path.GetFileName(Path)}, line {Line}";
    public string ConditionText => string.IsNullOrWhiteSpace(Condition) ? "" : $"when {Condition}";
}

// The Breakpoints view in the pane under the editors: every breakpoint of the solution or project,
// which a double click goes to and the button at its left takes out.
public partial class MainWindow
{
    private bool breakpointsWatched;

    private void ShowBreakpoints()
    {
        if (!breakpointsWatched)
        {
            breakpointsWatched = true;
            Breakpoints.ListChanged += () => Dispatcher.BeginInvoke(ListBreakpoints);
        }
        ListBreakpoints();
        ShowBottomPane(findResults: false);
        BreakpointsTab.IsChecked = true;
    }

    private void ListBreakpoints()
    {
        if (closing)
            return;
        var open = OpenTexts();
        var rows = new List<BreakpointRow>();
        foreach (var (path, list) in Breakpoints.All.OrderBy(item => Path.GetFileName(item.Key), StringComparer.OrdinalIgnoreCase)
                     .ThenBy(item => item.Key, StringComparer.OrdinalIgnoreCase).ToArray())
        {
            // The text of each line, from the editor if the file is open, which has what is unsaved.
            string[] lines = [];
            try
            {
                lines = open.TryGetValue(path, out var text) ? text.Split('\n') : File.Exists(path) ? File.ReadAllLines(path) : [];
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
            foreach (var item in list.ToArray())
                rows.Add(new BreakpointRow(path, item.Line, item.Condition,
                    item.Line <= lines.Length ? lines[item.Line - 1].Trim() : "", !item.Disabled));
        }
        // The row that was chosen stays chosen, as after its box was ticked.
        var chosen = BreakpointList.SelectedItem as BreakpointRow;
        var focused = BreakpointList.IsKeyboardFocusWithin;
        BreakpointList.ItemsSource = rows;
        if (chosen is not null && rows.Find(row => row.Line == chosen.Line &&
                StringComparer.OrdinalIgnoreCase.Equals(row.Path, chosen.Path)) is { } again)
        {
            BreakpointList.SelectedItem = again;
            if (focused)
                Dispatcher.BeginInvoke(() => (BreakpointList.ItemContainerGenerator.ContainerFromItem(again) as ListBoxItem)?.Focus(),
                    System.Windows.Threading.DispatcherPriority.Loaded);
        }
        var off = rows.Count(row => !row.Enabled);
        BreakpointsSummary.Text = rows.Count == 0 ? "Breakpoint가 없습니다. 줄 번호 옆을 클릭하거나 F9로 설정합니다."
            : off == 0 ? $"Breakpoint {rows.Count}개" : $"Breakpoint {rows.Count}개 (사용 안 함 {off}개)";
        DeleteAllBreakpointsButton.IsEnabled = rows.Count > 0;
        BreakpointsTab.Content = rows.Count > 0 ? $"Breakpoints ({rows.Count})" : "Breakpoints";
    }

    private async void ActivateBreakpoint(object sender, RoutedEventArgs e)
    {
        if (e is KeyEventArgs { Key: not Key.Enter } || BreakpointList.SelectedItem is not BreakpointRow row)
            return;
        if (e is KeyEventArgs key && key.Key == Key.Delete)
            return;
        e.Handled = true;
        if (!File.Exists(row.Path) || await OpenPlainEditorAsync(row.Path) is not { } tab)
            return;
        var document = tab.Editor.Document;
        var line = document.GetLineByNumber(Math.Clamp(row.Line, 1, document.LineCount));
        Reveal(tab.Editor, line.Offset, 0);
    }

    private void BreakpointListKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && BreakpointList.SelectedItem is BreakpointRow row)
        {
            e.Handled = true;
            Breakpoints.Remove(row.Path, row.Line);
        }
        else if (e.Key == Key.Space && BreakpointList.SelectedItem is BreakpointRow chosen)
        {
            e.Handled = true;
            Breakpoints.SetEnabled(chosen.Path, chosen.Line, !chosen.Enabled);
        }
        else if (e.Key == Key.Enter)
            ActivateBreakpoint(sender, e);
    }

    // The box of a row: whether the program stops at the breakpoint.
    private void ToggleBreakpoint(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: BreakpointRow row } box)
        {
            BreakpointList.SelectedItem = row;
            Breakpoints.SetEnabled(row.Path, row.Line, box.IsChecked == true);
        }
    }

    private void DeleteBreakpoint(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BreakpointRow row)
            Breakpoints.Remove(row.Path, row.Line);
    }

    private void DeleteAllBreakpoints(object sender, RoutedEventArgs e) => Breakpoints.RemoveAll();
}
