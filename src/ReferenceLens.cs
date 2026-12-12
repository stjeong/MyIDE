using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace MyIDE;

// "N references" above the declarations of an editor. It is no text of the document: the line of a
// declaration is made taller by an object without width at its start, and the words are drawn into
// the room above the text. So the caret cannot go there and nothing of it can be edited.
internal sealed class ReferenceLens : VisualLineElementGenerator, IBackgroundRenderer
{
    private sealed class Item(TextAnchor anchor, TextAnchor name, string key, int? count, bool pending)
    {
        public TextAnchor Anchor { get; } = anchor;
        public TextAnchor Name { get; } = name;
        public string Key { get; } = key;
        public int? Count { get; set; } = count;
        // The count is that of an earlier text of the file, and is being worked out again.
        public bool Pending { get; set; } = pending;
    }

    // The object that makes the room: it has no stop for the caret, and none is made before it.
    private sealed class Spacer(FrameworkElement element) : InlineObjectElement(0, element)
    {
        public override bool HandlesLineBorders => true;

        public override int GetNextCaretPosition(int visualColumn, System.Windows.Documents.LogicalDirection direction,
            CaretPositioningMode mode) => -1;
    }

    private readonly TextEditor editor;
    private List<Item> items = [];

    // The text the counts shown were worked out for; null until that has been done once.
    public ITextSourceVersion? Done { get; set; }

    // Where the words were drawn last, for the mouse: they are a link.
    private readonly List<(Rect Area, Item Item)> drawn = [];
    private Item? hovered;

    // A count was clicked: the offset of the name of its declaration, and where on the screen the words are.
    public event Action<int, Point>? Clicked;

    // Raised when the lines that carry a count are other ones than before.
    public event Action? LinesChanged;

    // The lines that carry a count now, and the height of the room a count needs.
    public IReadOnlyList<int> Lines => [.. items.Where(item => !item.Anchor.IsDeleted).Select(item => item.Anchor.Line)];

    public double Height => LensHeight;

    private readonly bool makesRoom;

    // makesRoom false: the room above the lines is made by someone else, as by the diff view, which
    // has to keep its two sides level.
    public ReferenceLens(TextEditor editor, bool makesRoom = true)
    {
        this.editor = editor;
        this.makesRoom = makesRoom;
        var view = editor.TextArea.TextView;
        if (makesRoom)
            view.ElementGenerators.Add(this);
        view.BackgroundRenderers.Add(this);
        view.MouseMove += (_, e) => Hover(Under(e.GetPosition(view)));
        view.MouseLeave += (_, _) => Hover(null);
        view.ScrollOffsetChanged += (_, _) => Hover(null);
        // Before the text area takes the click to place the caret.
        editor.TextArea.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (Under(e.GetPosition(view)) is not { } item || item.Name.IsDeleted)
                return;
            e.Handled = true;
            var area = drawn.First(entry => entry.Item == item).Area;
            Clicked?.Invoke(item.Name.Offset, view.PointToScreen(area.TopLeft));
        };
    }

    private Item? Under(Point point)
    {
        foreach (var (area, item) in drawn)
        {
            if (area.Contains(point))
                return item;
        }
        return null;
    }

    private void Hover(Item? item)
    {
        if (hovered == item)
            return;
        hovered = item;
        if (item is null)
            View.ClearValue(FrameworkElement.CursorProperty);
        else
            View.Cursor = System.Windows.Input.Cursors.Hand;
        View.InvalidateLayer(Layer);
    }

    private TextView View => editor.TextArea.TextView;

    private double LensFontSize => Math.Max(8, editor.FontSize * 0.82);

    private double LensHeight => Math.Ceiling(LensFontSize * 1.45);

    public void Set(IEnumerable<(string Key, int Offset, int NameOffset, int? Count, bool Pending)> declarations)
    {
        var document = editor.Document;
        var seen = new HashSet<int>();
        var list = new List<Item>();
        foreach (var (key, offset, nameOffset, count, pending) in declarations)
        {
            if (offset < 0 || offset > document.TextLength || nameOffset < 0 || nameOffset > document.TextLength || !seen.Add(document.GetLineByOffset(offset).LineNumber))
                continue;
            var anchor = document.CreateAnchor(offset);
            anchor.MovementType = AnchorMovementType.AfterInsertion;
            var name = document.CreateAnchor(nameOffset);
            name.MovementType = AnchorMovementType.AfterInsertion;
            list.Add(new Item(anchor, name, key, count, pending));
        }
        var same = list.Count == items.Count && list.Zip(items).All(pair =>
            !pair.Second.Anchor.IsDeleted && pair.First.Anchor.Line == pair.Second.Anchor.Line);
        items = list;
        Hover(null);
        // The heights of lines change only when the lines that carry a count do.
        if (same)
            View.InvalidateLayer(Layer);
        else if (makesRoom)
            View.Redraw();
        else
            LinesChanged?.Invoke();
    }

    public void Update(string key, int count)
    {
        foreach (var item in items.Where(item => item.Key == key))
        {
            item.Count = count;
            item.Pending = false;
            if (count == 0 && hovered == item)
                Hover(null);
        }
        View.InvalidateLayer(Layer);
    }

    private Item? At(int lineNumber)
    {
        foreach (var item in items)
        {
            if (!item.Anchor.IsDeleted && item.Anchor.Line == lineNumber)
                return item;
        }
        return null;
    }

    public override int GetFirstInterestedOffset(int startOffset)
    {
        var line = CurrentContext.VisualLine.FirstDocumentLine;
        return startOffset == line.Offset && line.Length > 0 && At(line.LineNumber) is not null ? startOffset : -1;
    }

    public override VisualLineElement ConstructElement(int offset) => new Spacer(new FrameworkElement
    {
        // It stands on the base line of the text, so all that is above the text is room.
        Width = 0, Height = CurrentContext.TextView.DefaultBaseline + LensHeight, IsHitTestVisible = false
    });

    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        drawn.Clear();
        if (items.Count == 0 || !textView.VisualLinesValid)
            return;

        var brush = editor.TryFindResource("Brush9EAEC2") as Brush ?? Brushes.Gray;
        var link = editor.TryFindResource("Brush5AA9E6") as Brush ?? Brushes.DodgerBlue;
        var typeface = new Typeface(editor.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        var dpi = VisualTreeHelper.GetDpi(textView).PixelsPerDip;
        foreach (var line in textView.VisualLines)
        {
            if (At(line.FirstDocumentLine.LineNumber) is not { } item || line.Elements.Count == 0 || line.TextLines.Count == 0 ||
                makesRoom && line.Elements[0] is not Spacer)
                continue;
            // Right above the text of the line, where the room is; without room nothing is drawn.
            var textTop = line.GetTextLineVisualYPosition(line.TextLines[0], VisualYPosition.TextTop);
            if (textTop - line.VisualTop < LensHeight - 1)
                continue;

            var document = line.FirstDocumentLine;
            var indent = TextUtilities.GetWhitespaceAfter(editor.Document, document.Offset).Length;
            var column = line.GetVisualColumn(Math.Min(indent, document.Length));
            var x = line.GetVisualPosition(column, VisualYPosition.LineTop).X - textView.HorizontalOffset;
            var y = textTop - LensHeight - textView.VerticalOffset;
            var words = (item.Count is { } count ? count == 1 ? "1 reference" : $"{count} references" : "– references") +
                        (item.Pending ? " ⌛" : "");
            var text = new FormattedText(words, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface,
                LensFontSize, item == hovered ? link : brush, dpi);
            if (item == hovered)
                text.SetTextDecorations(TextDecorations.Underline);
            var at = new Point(x, y + Math.Max(0, (LensHeight - text.Height) / 2));
            drawingContext.DrawText(text, at);
            // A link only where there is something to list.
            if (item.Count is > 0)
                drawn.Add((new Rect(at, new Size(text.WidthIncludingTrailingWhitespace, text.Height)), item));
        }
    }
}
