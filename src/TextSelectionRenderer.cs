using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Rendering;

namespace MyIDE;

// Draws the selection of an editor over the text only. The editor's own drawing fills the whole
// height of a line, and a line that was made taller — by the room of "N references" above it, or by
// the empty rows of a diff — would show the selection over that room too. So the editor's own is
// made invisible, and the same shape is drawn here from the top to the bottom of the text.
internal sealed class TextSelectionRenderer : IBackgroundRenderer
{
    private readonly TextEditor editor;
    // The look the editor gives a selection itself. It cannot be read from the editor here: it has
    // it from its style, which is not applied yet when the editor has just been made.
    private static readonly Brush Fill = Frozen(new SolidColorBrush(SystemColors.HighlightColor) { Opacity = 0.7 });
    private static readonly Pen Border = Frozen(new Pen(Frozen(new SolidColorBrush(SystemColors.HighlightColor)), 1));
    private readonly Brush brush = Fill;
    private readonly Pen border = Border;

    private static T Frozen<T>(T value) where T : Freezable
    {
        value.Freeze();
        return value;
    }

    private TextSelectionRenderer(TextEditor editor)
    {
        this.editor = editor;
        var area = editor.TextArea;
        area.SelectionBrush = Brushes.Transparent;
        area.SelectionBorder = null;
        area.TextView.BackgroundRenderers.Add(this);
    }

    public static void Attach(TextEditor editor) => _ = new TextSelectionRenderer(editor);

    public KnownLayer Layer => KnownLayer.Selection;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        var area = editor.TextArea;
        if (area.Selection.IsEmpty || !textView.VisualLinesValid)
            return;

        var builder = new BackgroundGeometryBuilder
        {
            AlignToWholePixels = true, BorderThickness = border.Thickness, CornerRadius = area.SelectionCornerRadius,
            ExtendToFullWidthAtLineEnd = area.Selection.EnableVirtualSpace
        };
        var offset = textView.VerticalOffset;
        foreach (var segment in area.Selection.Segments)
        {
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment, area.Selection.EnableVirtualSpace))
            {
                var (top, bottom) = (rect.Top, rect.Bottom);
                // The row of text the rectangle is of: it is as tall as that row with its room.
                foreach (var line in textView.VisualLines)
                {
                    if (rect.Top < line.VisualTop - offset - 0.5 || rect.Top >= line.VisualTop + line.Height - offset)
                        continue;
                    foreach (var row in line.TextLines)
                    {
                        if (Math.Abs(line.GetTextLineVisualYPosition(row, VisualYPosition.LineTop) - offset - rect.Top) > 0.5)
                            continue;
                        top = line.GetTextLineVisualYPosition(row, VisualYPosition.TextTop) - offset;
                        bottom = line.GetTextLineVisualYPosition(row, VisualYPosition.TextBottom) - offset;
                        break;
                    }
                    break;
                }
                builder.AddRectangle(rect.Left, top, rect.Right, bottom);
            }
        }
        if (builder.CreateGeometry() is { } geometry)
            drawingContext.DrawGeometry(brush, border, geometry);
    }
}
