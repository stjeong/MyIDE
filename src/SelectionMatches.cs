using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace MyIDE;

// Marks, in the document that is edited, every other place where the selected text occurs: a
// selection within one line, as it is written (case and all). Where they are in the whole document
// shows as lines of the same colour on the vertical scroll bar.
internal sealed class SelectionMatches : IBackgroundRenderer
{
    private readonly TextEditor editor;
    private string wanted = "";

    private SelectionMatches(TextEditor editor) => this.editor = editor;

    public static void Attach(TextEditor editor)
    {
        var matches = new SelectionMatches(editor);
        editor.TextArea.TextView.BackgroundRenderers.Add(matches);
        editor.TextArea.SelectionChanged += (_, _) => matches.Update();
    }

    public KnownLayer Layer => KnownLayer.Selection;

    private void Update()
    {
        var selection = editor.TextArea.Selection;
        var text = selection.IsEmpty || selection.IsMultiline || selection.Segments.Count() != 1 ? "" : selection.GetText();
        // Blank text, and a selection too long to be a name or phrase, mark nothing.
        if (string.IsNullOrWhiteSpace(text) || text.Length < 2 || text.Length > 200 || text.Contains('\n'))
            text = "";
        if (text == wanted)
            return;
        wanted = text;
        editor.TextArea.TextView.InvalidateLayer(Layer);
        ShowMarks();
    }

    private static Color EdgeColor => Theme.IsDark ? Color.FromRgb(0x8F, 0xB8, 0x5A) : Color.FromRgb(0x7A, 0xA8, 0x4A);

    private ScrollBarMarks? marks;

    // The lines on the scroll bar: put there while there is something to mark, taken away after.
    private void ShowMarks()
    {
        if (marks is not null)
        {
            AdornerLayer.GetAdornerLayer(marks.AdornedElement)?.Remove(marks);
            marks = null;
        }
        if (wanted.Length == 0 || editor.Document is not { } document)
            return;
        if (editor.Template?.FindName("PART_ScrollViewer", editor) is not ScrollViewer viewer ||
            viewer.Template?.FindName("PART_VerticalScrollBar", viewer) is not ScrollBar { IsVisible: true } bar ||
            AdornerLayer.GetAdornerLayer(bar) is not { } layer)
            return;

        // Each line of the document that has the text, once.
        var text = document.Text;
        var lines = new List<int>();
        for (var index = text.IndexOf(wanted, StringComparison.Ordinal); index >= 0 && lines.Count < 5000;
             index = text.IndexOf(wanted, index + wanted.Length, StringComparison.Ordinal))
        {
            var line = document.GetLineByOffset(index).LineNumber;
            if (lines.Count == 0 || lines[^1] != line)
                lines.Add(line);
        }
        if (lines.Count == 0)
            return;
        marks = new ScrollBarMarks(bar, editor.TextArea.TextView, lines, EdgeColor);
        layer.Add(marks);
    }

    private sealed class ScrollBarMarks : Adorner
    {
        private readonly ScrollBar bar;
        private readonly TextView view;
        private readonly IReadOnlyList<int> lines;
        private readonly Brush brush;

        public ScrollBarMarks(ScrollBar bar, TextView view, IReadOnlyList<int> lines, Color color) : base(bar)
        {
            (this.bar, this.view, this.lines) = (bar, view, lines);
            brush = new SolidColorBrush(color);
            brush.Freeze();
            IsHitTestVisible = false;
            bar.SizeChanged += (_, _) => InvalidateVisual();
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            // Along the track, where the thumb moves: without the arrows when the bar has them.
            double top = 0, height = bar.ActualHeight;
            if (bar.Template?.FindName("PART_Track", bar) is Track { ActualHeight: > 0 } track)
            {
                top = track.TranslatePoint(new Point(0, 0), bar).Y;
                height = track.ActualHeight;
            }
            var total = view.DocumentHeight;
            var count = Math.Max(1, view.Document?.LineCount ?? 1);
            foreach (var line in lines)
            {
                // By where the line is drawn, which folded and wrapped lines move; else by its number.
                var part = total > 0 && view.Document is { } document && line <= document.LineCount
                    ? view.GetVisualTopByDocumentLine(line) / total : (line - 1) / (double)count;
                var y = Math.Round(top + Math.Clamp(part, 0, 1) * Math.Max(0, height - 2));
                drawingContext.DrawRectangle(brush, null, new Rect(1, y, Math.Max(2, bar.ActualWidth - 2), 2));
            }
        }
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (wanted.Length == 0 || !textView.VisualLinesValid || textView.VisualLines.Count == 0)
            return;
        var document = textView.Document;
        if (document is null)
            return;
        // Only what is in view is looked through.
        var first = textView.VisualLines[0].FirstDocumentLine.Offset;
        var last = textView.VisualLines[^1].LastDocumentLine.EndOffset;
        var from = Math.Max(0, first - wanted.Length);
        var text = document.GetText(from, Math.Min(document.TextLength, last + wanted.Length) - from);
        var chosen = editor.SelectionStart;
        var fill = new SolidColorBrush(Theme.IsDark ? Color.FromArgb(0x70, 0x5A, 0x7A, 0x3A) : Color.FromArgb(0x80, 0xC8, 0xE6, 0xA0));
        var edge = new Pen(new SolidColorBrush(Color.FromArgb(0xB0, EdgeColor.R, EdgeColor.G, EdgeColor.B)), 1);
        fill.Freeze();
        edge.Freeze();
        for (var index = text.IndexOf(wanted, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(wanted, index + wanted.Length, StringComparison.Ordinal))
        {
            var offset = from + index;
            // The selection itself is drawn as a selection.
            if (offset == chosen)
                continue;
            var builder = new BackgroundGeometryBuilder { AlignToWholePixels = true, CornerRadius = 2 };
            builder.AddSegment(textView, new TextSegment { StartOffset = offset, Length = wanted.Length });
            if (builder.CreateGeometry() is { } geometry)
                drawingContext.DrawGeometry(fill, edge, geometry);
        }
    }
}
