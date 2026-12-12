using System.Runtime.CompilerServices;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;

namespace MyIDE;

// Ctrl+- goes back to where the caret was before it jumped, Ctrl+Shift+- forward again. A jump is
// any move of the caret to another line or another file that is not typing and not an arrow key: a
// click, Page Up and Page Down, Ctrl+Home, F12, a find result, another tab; but not a move within
// what the editor shows, after which the place left is still on the screen. The place the caret
// leaves and the place it comes to are remembered, as file and position.
public partial class MainWindow
{
    private sealed class Place(TextEditor editor, string path)
    {
        public WeakReference<TextEditor> Editor { get; } = new(editor);
        public string Path { get; } = path;
        // The anchor follows the text as it is edited; line and column serve once it is gone.
        public TextAnchor? Anchor { get; set; }
        public int Line { get; set; }
        public int Column { get; set; }

        public bool IsAt(Place other) =>
            StringComparer.OrdinalIgnoreCase.Equals(Path, other.Path) && CurrentLine == other.CurrentLine &&
            Editor.TryGetTarget(out var mine) == other.Editor.TryGetTarget(out var theirs) && mine == theirs;

        public int CurrentLine => Anchor is { IsDeleted: false } anchor ? anchor.Line : Line;

        public int CurrentColumn => Anchor is { IsDeleted: false } anchor ? anchor.Column : Column;
    }

    private const int MaximumPlaces = 100;
    private readonly ConditionalWeakTable<TextArea, Place> trackedAreas = [];
    private readonly List<Place> places = [];
    private int placeIndex = -1;
    // Where the caret is now, and where it was when a jump began that is not yet taken down.
    private Place? livePlace, jumpFrom;
    private bool jumpPending, arrowKey, editing, travelling;

    private static Place PlaceOf(TextEditor editor, string path)
    {
        var caret = editor.TextArea.Caret;
        var place = new Place(editor, path) { Line = caret.Line, Column = caret.Column };
        var offset = Math.Clamp(caret.Offset, 0, editor.Document.TextLength);
        place.Anchor = editor.Document.CreateAnchor(offset);
        return place;
    }

    // Called for every editor that is made.
    private void TrackPlaces(TextEditor editor, string path)
    {
        var area = editor.TextArea;
        trackedAreas.AddOrUpdate(area, new Place(editor, path));
        // The flags last as long as the handling of the key or the change that set them.
        void During(Action<bool> set)
        {
            set(true);
            Dispatcher.BeginInvoke(() => set(false), DispatcherPriority.Normal);
        }
        editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
                During(value => arrowKey = value);
        };
        editor.Document.Changing += (_, _) => During(value => editing = value);
        area.Caret.PositionChanged += (_, _) => CaretMoved(editor, path);
        area.GotKeyboardFocus += (_, _) => CaretMoved(editor, path);
    }

    private void CaretMoved(TextEditor editor, string path)
    {
        if (travelling || closing || !editor.TextArea.IsKeyboardFocusWithin)
            return;
        var sameEditor = livePlace is { } live && live.Editor.TryGetTarget(out var known) && known == editor;
        // Typing and the arrow keys move the caret without leaving a trace.
        if (sameEditor && (arrowKey || editing) && !jumpPending)
        {
            livePlace = PlaceOf(editor, path);
            return;
        }
        if (jumpPending)
            return;
        // Taken down once the caret has come to rest: a click in another tab changes the focus and
        // then the caret.
        jumpPending = true;
        jumpFrom = livePlace;
        Dispatcher.BeginInvoke(() =>
        {
            jumpPending = false;
            if (closing || travelling || Keyboard.FocusedElement is not TextArea area || !trackedAreas.TryGetValue(area, out var tracked) ||
                !tracked.Editor.TryGetTarget(out var focused))
                return;
            var to = PlaceOf(focused, tracked.Path);
            var from = jumpFrom;
            livePlace = to;
            if (from is null)
            {
                // The first place of all.
                if (places.Count == 0)
                {
                    places.Add(to);
                    placeIndex = 0;
                }
                return;
            }
            if (from.IsAt(to))
                return;
            // A move within what the editor shows: the place left is still on the screen.
            if (from.Editor.TryGetTarget(out var left) && left == focused && IsShown(focused, from.CurrentLine) &&
                IsShown(focused, to.CurrentLine))
                return;
            // What was ahead is gone; the place that is left is where the caret was last there.
            if (placeIndex >= 0 && placeIndex < places.Count)
            {
                places.RemoveRange(placeIndex + 1, places.Count - placeIndex - 1);
                places[placeIndex] = from;
            }
            else
            {
                places.Add(from);
            }
            places.Add(to);
            if (places.Count > MaximumPlaces)
                places.RemoveRange(0, places.Count - MaximumPlaces);
            placeIndex = places.Count - 1;
        }, DispatcherPriority.Background);
    }

    // Whether the whole line is within what the editor shows now, without scrolling.
    private static bool IsShown(TextEditor editor, int line)
    {
        var view = editor.TextArea.TextView;
        if (line < 1 || line > editor.Document.LineCount || view.ActualHeight <= 0)
            return false;
        var top = view.GetVisualTopByDocumentLine(line);
        return top >= view.VerticalOffset - 0.5 && top + view.DefaultLineHeight <= view.VerticalOffset + view.ActualHeight + 0.5;
    }

    // Ctrl+- (direction -1) and Ctrl+Shift+- (direction 1). True when the key was the one.
    private bool HandlePlaceKey(KeyEventArgs e)
    {
        if (e.Key != Key.OemMinus || (Keyboard.Modifiers & ~ModifierKeys.Shift) != ModifierKeys.Control)
            return false;
        e.Handled = true;
        _ = TravelAsync(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 1 : -1);
        return true;
    }

    private async Task TravelAsync(int direction)
    {
        if (travelling || jumpPending)
            return;
        var target = placeIndex + direction;
        if (target < 0 || target >= places.Count)
        {
            Status.Text = direction < 0 ? "이전 위치가 없습니다." : "다음 위치가 없습니다.";
            return;
        }
        travelling = true;
        try
        {
            // Coming back to this entry leads to where the caret is now.
            if (livePlace is { } live && placeIndex >= 0 && placeIndex < places.Count &&
                StringComparer.OrdinalIgnoreCase.Equals(places[placeIndex].Path, live.Path))
                places[placeIndex] = live;
            var place = places[target];
            TextEditor? editor = null;
            // The editor it was in, if that is still in a tab; else the file is opened.
            if (place.Editor.TryGetTarget(out var known) &&
                AllTabs().FirstOrDefault(tab => tab.Tag is EditorTab document && document.Editor == known) is { } tab)
            {
                ActivateTab(tab);
                editor = known;
            }
            else if (System.IO.File.Exists(place.Path) && await OpenPlainEditorAsync(place.Path) is { } opened)
            {
                editor = opened.Editor;
            }
            if (closing)
                return;
            if (editor is null)
            {
                // The file is gone: the entry is of no use.
                places.RemoveAt(target);
                if (target < placeIndex)
                    placeIndex--;
                Status.Text = $"{System.IO.Path.GetFileName(place.Path)} · 파일을 열 수 없습니다.";
                return;
            }
            placeIndex = target;
            var line = Math.Clamp(place.CurrentLine, 1, editor.Document.LineCount);
            var column = Math.Clamp(place.CurrentColumn, 1, editor.Document.GetLineByNumber(line).Length + 1);
            editor.TextArea.ClearSelection();
            editor.TextArea.Caret.Position = new TextViewPosition(line, column);
            var arrived = PlaceOf(editor, place.Path);
            places[placeIndex] = arrived;
            livePlace = arrived;
            editor.ScrollTo(line, column);
            // A tab opened a moment ago is laid out afterwards: brought into view and focused then.
            await Dispatcher.InvokeAsync(() =>
            {
                editor.ScrollTo(line, column);
                editor.TextArea.Caret.BringCaretToView();
                Keyboard.Focus(editor.TextArea);
            }, DispatcherPriority.Loaded);
            // The focus and the caret settle before moves are taken down again.
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            Status.Text = $"{System.IO.Path.GetFileName(place.Path)} · Ln {line}, Col {column}  ({placeIndex + 1}/{places.Count})";
        }
        finally
        {
            travelling = false;
        }
    }
}
