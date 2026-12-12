using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

// A row of the Variables and Watch trees: a variable, with what is below it read from the
// debugger the first time it is opened.
internal sealed class DebugNode : INotifyPropertyChanged
{
    private readonly Func<DebugVariable, Task<IReadOnlyList<DebugVariable>>>? children;
    private DebugVariable variable;
    private bool expanded, loaded;

    public DebugNode(DebugVariable variable, Func<DebugVariable, Task<IReadOnlyList<DebugVariable>>>? children, bool isWatch = false)
    {
        this.variable = variable;
        this.children = children;
        IsWatch = isWatch;
        // Something below it, so that it can be opened; what is really there comes when it is.
        if (variable.Expandable && children is not null)
            Children.Add(new DebugNode(new DebugVariable("…", "", ""), null));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<DebugNode> Children { get; } = [];
    // A row of the Watch tree the user put there, which can be taken out again.
    public bool IsWatch { get; }
    public string Name => variable.Name;
    public string Value => variable.Value;
    public string Separator => variable.Value.Length > 0 || variable.Type.Length > 0 ? " = " : "";
    public string TypeNote => variable.Type.Length > 0 ? variable.TypeNote : "";

    public bool IsExpanded
    {
        get => expanded;
        set
        {
            if (expanded == value)
                return;
            expanded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            if (value && !loaded)
                _ = LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        loaded = true;
        if (children is null)
            return;
        var items = await children(variable);
        Children.Clear();
        foreach (var item in items)
            Children.Add(new DebugNode(item, children));
        if (items.Count == 0)
            Children.Add(new DebugNode(new DebugVariable("(없음)", "", ""), null));
    }
}

// The Variables tree and the Watch view of the debug pane. A watch is an expression the user
// gives, whose value is looked up again each time the program stops or another frame is chosen.
public partial class MainWindow
{
    private static readonly JsonSerializerOptions WatchOptions = new() { WriteIndented = true };
    private readonly List<string> watches = [];
    private string? watchDirectory;

    private static string WatchFile(string directory) => Path.Combine(directory, ".myide", "watches.json");

    // Takes up the watches kept for the solution or project in the directory; null when none is open.
    private void OpenWatches(string? directory)
    {
        watchDirectory = directory;
        watches.Clear();
        try
        {
            if (directory is not null && File.Exists(WatchFile(directory)) &&
                JsonSerializer.Deserialize<List<string>>(File.ReadAllText(WatchFile(directory))) is { } saved)
                watches.AddRange(saved.Where(item => !string.IsNullOrWhiteSpace(item)).Distinct());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read the watches: {0}", error.Message);
        }
        _ = ShowWatchesAsync();
    }

    private void SaveWatches()
    {
        if (watchDirectory is null)
            return;
        try
        {
            var file = WatchFile(watchDirectory);
            if (watches.Count == 0)
            {
                File.Delete(file);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(watches, WatchOptions));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save the watches: {0}", error.Message);
        }
    }

    // The variables of the frame as a tree.
    private void ShowDebugVariables(DebugFrame frame, IDebugSession session) =>
        DebugVariables.ItemsSource = frame.Variables.Select(variable =>
            new DebugNode(variable, item => session.ChildrenAsync(item, frame))).ToList();

    // The watches with their values in the frame that is chosen; without values while nothing is stopped.
    private async Task ShowWatchesAsync()
    {
        if (closing || DebugWatches is null)
            return;
        var session = debugger;
        var frame = session is { IsStopped: true } ? DebugStack.SelectedItem as DebugFrame : null;
        var asked = watches.ToArray();
        var rows = new List<DebugNode>();
        foreach (var expression in asked)
        {
            var value = session is not null && frame is not null
                ? await session.EvaluateAsync(expression, frame) : new DebugVariable(expression, "", "");
            rows.Add(new DebugNode(value, session is null || frame is null ? null : item => session.ChildrenAsync(item, frame), isWatch: true));
        }
        // Another stop, frame or list of watches came meanwhile: that one shows.
        if (closing || !ReferenceEquals(session, debugger) || !asked.SequenceEqual(watches) ||
            !ReferenceEquals(frame, session is { IsStopped: true } ? DebugStack.SelectedItem as DebugFrame : null))
            return;
        DebugWatches.ItemsSource = rows;
    }

    private void AddWatch(string expression)
    {
        expression = expression.Trim();
        if (expression.Length == 0 || expression.Contains('\n'))
            return;
        if (!watches.Contains(expression))
        {
            watches.Add(expression);
            SaveWatches();
        }
        ShowBottomPane(findResults: false);
        DebugTab.IsChecked = true;
        _ = ShowWatchesAsync();
    }

    private void WatchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        AddWatch(WatchBox.Text);
        WatchBox.Clear();
    }

    private void RemoveWatch(DebugNode node)
    {
        if (!node.IsWatch || !watches.Remove(node.Name))
            return;
        SaveWatches();
        _ = ShowWatchesAsync();
    }

    private void DeleteWatch(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DebugNode node)
            RemoveWatch(node);
    }

    private void WatchTreeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && DebugWatches.SelectedItem is DebugNode node)
        {
            e.Handled = true;
            RemoveWatch(node);
        }
    }

    // Shift+F9: what is selected in the editor, or the word the caret is in, becomes a watch.
    private bool AddWatchFromEditor()
    {
        if (ActiveEditor() is not { } active)
            return false;
        var editor = active.Editor;
        var text = editor.SelectedText;
        if (text.Length == 0)
        {
            var document = editor.Document;
            int start = editor.CaretOffset, end = editor.CaretOffset;
            while (start > 0 && IsWordPart(document.GetCharAt(start - 1)))
                start--;
            while (end < document.TextLength && IsWordPart(document.GetCharAt(end)))
                end++;
            text = document.GetText(start, end - start);
        }
        if (text.Trim().Length == 0 || text.Contains('\n'))
            return false;
        AddWatch(text);
        return true;

        static bool IsWordPart(char character) => char.IsLetterOrDigit(character) || character == '_';
    }
}
