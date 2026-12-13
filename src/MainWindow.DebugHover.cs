using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;

namespace MyIDE;

// While the debugger is stopped: the value of the name the mouse rests on for a second, as the
// Watch view would give it for the frame that is chosen, in a balloon beside the mouse.
public partial class MainWindow
{
    private static readonly TimeSpan HoverWait = TimeSpan.FromSeconds(1);

    private void WatchOnHover(TextEditor editor)
    {
        var view = editor.TextArea.TextView;
        var timer = new DispatcherTimer { Interval = HoverWait };
        ToolTip? balloon = null;
        (int Start, int Length) waiting = (0, 0), shown = (0, 0);
        var asked = 0;

        void Close()
        {
            timer.Stop();
            asked++;
            waiting = shown = (0, 0);
            if (balloon is not null)
            {
                balloon.IsOpen = false;
                balloon = null;
            }
        }

        view.MouseMove += (_, e) =>
        {
            if (debugger is not { IsStopped: true })
            {
                if (balloon is not null || timer.IsEnabled)
                    Close();
                return;
            }
            var range = ExpressionAt(editor, e.GetPosition(view));
            // Still on the name that is shown, or waited for.
            if (range.Length > 0 && (range == shown || range == waiting))
                return;
            Close();
            if (range.Length == 0)
                return;
            waiting = range;
            timer.Start();
        };
        view.MouseLeave += (_, _) => Close();
        view.ScrollOffsetChanged += (_, _) => Close();
        editor.TextArea.PreviewKeyDown += (_, _) => Close();
        editor.PreviewMouseDown += (_, _) => Close();
        editor.Unloaded += (_, _) => Close();
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            var range = waiting;
            var session = debugger;
            if (range.Length == 0 || session is not { IsStopped: true } || DebugStack.SelectedItem is not DebugFrame frame ||
                range.Start + range.Length > editor.Document.TextLength)
                return;
            var expression = editor.Document.GetText(range.Start, range.Length);
            var turn = ++asked;
            DebugVariable value;
            try
            {
                value = await session.EvaluateAsync(expression, frame);
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
            {
                return;
            }
            // The mouse went elsewhere, or the program runs again.
            if (turn != asked || !ReferenceEquals(session, debugger) || !session.IsStopped || !view.IsMouseOver)
                return;
            var text = value.Value.Length > 2000 ? value.Value[..2000] + "…" : value.Value;
            var content = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 640, FontFamily = new FontFamily("Consolas"), FontSize = 13 };
            content.Inlines.Add(new System.Windows.Documents.Run(expression) { FontWeight = FontWeights.SemiBold });
            content.Inlines.Add(new System.Windows.Documents.Run(" = " + text));
            if (value.Type.Length > 0)
                content.Inlines.Add(new System.Windows.Documents.Run("  (" + value.Type + ")") { Foreground = Brushes.Gray });
            balloon = new ToolTip
            {
                Content = content, PlacementTarget = view, Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse,
                VerticalOffset = 18, StaysOpen = true, IsOpen = true
            };
            shown = range;
            waiting = (0, 0);
        };
    }

    // The name under the point with what it is a member of, "box.sizes" for a point on "sizes"; a
    // selection the point is in counts as it is. Length 0: nothing to look up there.
    private static (int Start, int Length) ExpressionAt(TextEditor editor, Point point)
    {
        var view = editor.TextArea.TextView;
        if (view.GetPositionFloor(point + view.ScrollOffset) is not { } position)
            return (0, 0);
        var document = editor.Document;
        var offset = document.GetOffset(position.Location);
        if (editor.SelectionLength > 0 && offset >= editor.SelectionStart && offset < editor.SelectionStart + editor.SelectionLength)
            return editor.SelectedText.Contains('\n') || editor.SelectedText.Trim().Length == 0 ? (0, 0) : (editor.SelectionStart, editor.SelectionLength);
        if (offset >= document.TextLength || !IsNamePart(document.GetCharAt(offset)))
            return (0, 0);
        int start = offset, end = offset;
        while (end < document.TextLength && IsNamePart(document.GetCharAt(end)))
            end++;
        while (true)
        {
            while (start > 0 && IsNamePart(document.GetCharAt(start - 1)))
                start--;
            // What it is a member of: before "." or "->".
            var before = start > 0 && document.GetCharAt(start - 1) == '.' ? start - 1
                : start > 1 && document.GetCharAt(start - 1) == '>' && document.GetCharAt(start - 2) == '-' ? start - 2 : -1;
            if (before <= 0 || !IsNamePart(document.GetCharAt(before - 1)))
                break;
            start = before;
        }
        // Not a number, which is no name.
        return char.IsDigit(document.GetCharAt(start)) ? (0, 0) : (start, end - start);

        static bool IsNamePart(char character) => char.IsLetterOrDigit(character) || character == '_';
    }
}
