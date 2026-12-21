using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace MyIDE;

internal interface IToolTabView
{
    void FocusView();
}

// Side-by-side comparison of two editors. Each pane holds its file's real text, so the right one can be
// an ordinary, editable editor; rows are aligned by drawing empty space above lines instead of by
// padding the documents. The comparison is redone shortly after the right text changes.
internal sealed class DiffView : UserControl, IToolTabView
{
    private enum LineKind { Same, Changed, Alone }

    // Per document line, zero based: how it differs, how many empty rows precede it, and for a
    // changed line the text it is paired with.
    private sealed class Pane(TextEditor editor)
    {
        public TextEditor Editor => editor;
        public LineKind[] Kinds = [];
        public int[] Gaps = [];
        public string?[] Pairs = [];
        // Room above a line, in pixels, beyond its empty rows: for a count of references.
        public double[] Extra = [];
        public List<DocumentLine> Tall = [];
    }

    private readonly Pane left, right;
    private readonly ChangeMap leftMap, rightMap;
    private readonly List<int> changes = [];
    private readonly TextBlock counts = new(), removedCount = new(), addedCount = new();
    private readonly TextBlock position = Hint(new Thickness(12, 0, 0, 0));
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly Button edit = new()
    {
        Content = new TextBlock { Text = char.ConvertFromUtf32(0xE70F), FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12 },
        Padding = new Thickness(5, 2, 5, 2), Margin = new Thickness(6, 0, 0, 4), VerticalAlignment = VerticalAlignment.Center,
        ToolTip = "편집창에서 열기", Visibility = Visibility.Collapsed
    };
    private Action<int, int>? editRight;
    private int current = -1;
    private double lastTarget = -1;
    private bool shown, stale;

    // rightTools: controls for the file in the right pane, shown beside its label.
    public DiffView(string leftLabel, string rightLabel, TextEditor leftEditor, TextEditor rightEditor,
        UIElement? rightTools = null)
    {
        SetResourceReference(BackgroundProperty, "Brush151922");
        SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        left = new Pane(leftEditor);
        right = new Pane(rightEditor);
        foreach (var pane in new[] { left, right })
        {
            var view = pane.Editor.TextArea.TextView;
            view.BackgroundRenderers.Add(new RowRenderer(pane, pane == left));
            view.ElementGenerators.Add(new GapGenerator(pane));
            // Always shown: a scroll bar on one side only would make the panes differ in height.
            pane.Editor.HorizontalScrollBarVisibility = ScrollBarVisibility.Visible;
        }
        leftEditor.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        Synchronize(leftEditor, rightEditor);
        Synchronize(rightEditor, leftEditor);
        Compare();

        var summary = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 5, 8, 5) };
        summary.Children.Add(counts);
        summary.Children.Add(Badge(removedCount, "BrushDiffRemovedText"));
        summary.Children.Add(Badge(addedCount, "BrushDiffAddedText"));
        summary.Children.Add(position);
        var keys = Hint(new Thickness(16, 0, 0, 0));
        keys.Text = "F8 다음 변경 · Shift+F8 이전 변경";
        summary.Children.Add(keys);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition());
        // The left pane with its strip, the bar that moves the border between the sides, the right
        // pane, its strip.
        grid.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 80 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { MinWidth = 80 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ChangeMap.Thickness) });
        Place(summary, 0, 0, 4);
        Place(Label(leftLabel), 1, 0);
        // The label keeps its full width; the tools take what is left beside it.
        var rightHeader = new DockPanel { LastChildFill = rightTools is not null };
        var rightName = Label(rightLabel);
        System.Windows.Automation.AutomationProperties.SetName(edit, "Edit");
        DockPanel.SetDock(edit, Dock.Left);
        edit.Click += (_, _) => editRight?.Invoke(right.Editor.TextArea.Caret.Line, right.Editor.TextArea.Caret.Column);
        rightHeader.Children.Add(edit);
        DockPanel.SetDock(rightName, Dock.Left);
        rightHeader.Children.Add(rightName);
        if (rightTools is not null)
            rightHeader.Children.Add(rightTools);
        Place(rightHeader, 1, 2);
        var leftSide = new Grid();
        leftSide.ColumnDefinitions.Add(new ColumnDefinition());
        leftSide.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ChangeMap.Thickness) });
        leftSide.Children.Add(leftEditor);
        Place(leftSide, 2, 0);
        // A thumb, not a GridSplitter: that one gives the drag up and puts the bar back whenever the two sides
        // are together not as wide as when the drag began, and they are not when the rounding of the columns to
        // pixels falls differently, which it does at a scale like 175%, where the bar is 8.75 pixels wide.
        var bar = new FrameworkElementFactory(typeof(Border));
        bar.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        var splitter = new System.Windows.Controls.Primitives.Thumb
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            Template = new ControlTemplate(typeof(System.Windows.Controls.Primitives.Thumb)) { VisualTree = bar },
            Cursor = Cursors.SizeWE, Focusable = false, ToolTip = "끌어서 좌우 크기 조절 · 두 번 눌러 반반으로"
        };
        splitter.DragDelta += (_, e) =>
        {
            // The change is from where the bar is now: it has moved with the drag so far.
            var (first, second) = (grid.ColumnDefinitions[0], grid.ColumnDefinitions[2]);
            var total = first.ActualWidth + second.ActualWidth;
            var width = Math.Clamp(first.ActualWidth + e.HorizontalChange, first.MinWidth, Math.Max(first.MinWidth, total - second.MinWidth));
            first.Width = new GridLength(width, GridUnitType.Star);
            second.Width = new GridLength(Math.Max(0, total - width), GridUnitType.Star);
        };
        splitter.SetResourceReference(BackgroundProperty, "Brush373F50");
        System.Windows.Automation.AutomationProperties.SetName(splitter, "Diff 좌우 크기 조절");
        // Back to two halves.
        splitter.MouseDoubleClick += (_, _) =>
            grid.ColumnDefinitions[0].Width = grid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
        Grid.SetRowSpan(splitter, 2);
        Place(splitter, 1, 1);
        // Beside each pane a strip shows where in the whole file its changes are.
        leftMap = new ChangeMap(left, right.Editor, isLeft: true);
        rightMap = new ChangeMap(right, right.Editor, isLeft: false);
        Grid.SetColumn(leftMap, 1);
        leftSide.Children.Add(leftMap);
        Place(rightEditor, 2, 2);
        Place(rightMap, 2, 3);
        rightEditor.TextArea.TextView.ScrollOffsetChanged += (_, _) => RedrawMaps();
        rightEditor.TextArea.TextView.SizeChanged += (_, _) => RedrawMaps();
        Content = grid;

        timer.Tick += (_, _) => Refresh();
        rightEditor.Document.TextChanged += (_, _) =>
        {
            // The document can outlive this view in an ordinary editor tab; a hidden view only notes the change.
            stale = true;
            if (IsLoaded)
            {
                timer.Stop();
                timer.Start();
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F8)
                return;
            e.Handled = true;
            if (stale)
                Refresh();
            GoToChange(Keyboard.Modifiers == ModifierKeys.Shift ? -1 : 1);
        };
        Loaded += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            // Loaded fires again each time the tab is reselected.
            if (!shown)
            {
                shown = true;
                MeasureGaps();
                GoToChange(1);
            }
            else if (stale)
                Refresh();
        }, DispatcherPriority.Loaded);
        Unloaded += (_, _) => timer.Stop();

        void Place(UIElement element, int row, int column, int span = 1)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            Grid.SetColumnSpan(element, span);
            grid.Children.Add(element);
        }
    }

    // Reads the unmodified text again, for example after a commit moved HEAD. Null when there is nothing to reload.
    public Func<Task<string?>>? ReloadBase { get; init; }

    // Opens the file of the right pane in an editor of its own, at the line and column given: where
    // the caret of the pane is. With it, an edit button stands before the label of the pane.
    public Action<int, int>? EditRight
    {
        init
        {
            editRight = value;
            edit.Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    // The row colors are painted by this view, so a theme change needs a repaint.
    public void Redraw()
    {
        left.Editor.TextArea.TextView.Redraw();
        right.Editor.TextArea.TextView.Redraw();
        RedrawMaps();
    }

    private void RedrawMaps()
    {
        leftMap.InvalidateVisual();
        rightMap.InvalidateVisual();
    }

    public void FocusView() => Keyboard.Focus(right.Editor.TextArea);

    public void SetBase(string text)
    {
        if (left.Editor.Document.Text == text)
            return;

        left.Editor.Document.Text = text;
        stale = true;
        if (IsLoaded)
            Refresh();
    }

    private Func<IReadOnlyList<int>>? lensLines;
    private Func<double>? lensHeight;

    // The right pane shows "N references" above some lines: lines tells which now, height how much
    // room each needs. The same room is made on the left beside it, so the rows stay level.
    public void AttachLens(Func<IReadOnlyList<int>> lines, Func<double> height)
    {
        lensLines = lines;
        lensHeight = height;
        LensChanged();
    }

    public void LensChanged()
    {
        ApplyLens();
        left.Editor.TextArea.TextView.Redraw();
        right.Editor.TextArea.TextView.Redraw();
        if (IsLoaded)
            MeasureGaps();
    }

    private void ApplyLens()
    {
        left.Extra = new double[left.Kinds.Length];
        right.Extra = new double[right.Kinds.Length];
        if (lensLines is null || lensHeight is null)
            return;
        var height = lensHeight();
        // The row each left line is on: the lines and empty rows before it.
        var rows = new int[left.Gaps.Length];
        for (int index = 0, row = 0; index < rows.Length; index++, row++)
        {
            row += left.Gaps[index];
            rows[index] = row;
        }
        var lines = lensLines().Where(line => line >= 1 && line <= right.Extra.Length).ToHashSet();
        for (int index = 0, row = 0; index < right.Extra.Length; index++, row++)
        {
            row += right.Gaps[index];
            if (!lines.Contains(index + 1))
                continue;
            right.Extra[index] = height;
            // Beside it, or else the next line below on the left.
            var beside = Array.FindIndex(rows, other => other >= row);
            if (beside >= 0)
                left.Extra[beside] = height;
        }
    }

    private void Refresh()
    {
        timer.Stop();
        stale = false;
        Compare();
        left.Editor.TextArea.TextView.Redraw();
        right.Editor.TextArea.TextView.Redraw();
        MeasureGaps();
    }

    private void Compare()
    {
        var a = Lines(left.Editor.Document);
        var b = Lines(right.Editor.Document);
        Reset(left, a.Length);
        Reset(right, b.Length);
        changes.Clear();
        int i = 0, j = 0, leftGap = 0, rightGap = 0, removed = 0, added = 0;
        foreach (var (matchLeft, matchRight) in LineDiff.Match(a, b).Append((a.Length, b.Length)))
        {
            int onlyLeft = matchLeft - i, onlyRight = matchRight - j;
            if (onlyLeft + onlyRight > 0)
                changes.Add(Math.Min(j, b.Length - 1) + 1);
            removed += onlyLeft;
            added += onlyRight;
            // Lines of one block share rows; the longer side continues beside empty rows.
            for (var row = 0; row < Math.Max(onlyLeft, onlyRight); row++)
            {
                var paired = row < onlyLeft && row < onlyRight;
                if (row < onlyLeft)
                    Set(left, i, paired ? LineKind.Changed : LineKind.Alone, paired ? b[j] : null, ref leftGap);
                else
                    leftGap++;
                if (row < onlyRight)
                    Set(right, j, paired ? LineKind.Changed : LineKind.Alone, paired ? a[i] : null, ref rightGap);
                else
                    rightGap++;
                if (row < onlyLeft)
                    i++;
                if (row < onlyRight)
                    j++;
            }
            if (i < a.Length && j < b.Length)
            {
                Set(left, i++, LineKind.Same, null, ref leftGap);
                Set(right, j++, LineKind.Same, null, ref rightGap);
            }
        }

        counts.Text = $"{changes.Count} changes";
        removedCount.Text = $"-{removed}";
        addedCount.Text = $"+{added}";
        current = -1;
        position.Text = "";
        ApplyLens();

        static string[] Lines(TextDocument document) =>
            document.Lines.Select(line => document.GetText(line)).ToArray();

        static void Reset(Pane pane, int count)
        {
            pane.Kinds = new LineKind[count];
            pane.Gaps = new int[count];
            pane.Pairs = new string?[count];
        }

        static void Set(Pane pane, int line, LineKind kind, string? pair, ref int gap)
        {
            pane.Kinds[line] = kind;
            pane.Pairs[line] = pair;
            pane.Gaps[line] = gap;
            gap = 0;
        }
    }

    // The text view learns a line's height only when it builds that line, and positions further down
    // depend on it. Building every line that has or had a gap keeps both panes' offsets comparable
    // even for parts that were never scrolled into view.
    private void MeasureGaps()
    {
        foreach (var pane in new[] { left, right })
        {
            var view = pane.Editor.TextArea.TextView;
            // The view's own document: lines of any other one make the view throw.
            if (view.Document is not { } document)
                continue;
            var tall = Enumerable.Range(0, Math.Min(pane.Gaps.Length, document.LineCount))
                .Where(index => pane.Gaps[index] > 0 || index < pane.Extra.Length && pane.Extra[index] > 0)
                .Select(index => document.GetLineByNumber(index + 1)).ToList();
            // Lines remembered from last time may be gone, or belong to a document the pane no longer
            // shows, as after the editor has been given the document of another tab.
            foreach (var line in pane.Tall.Where(line => Holds(document, line)).Union(tall))
                view.GetOrConstructVisualLine(line);
            pane.Tall = tall;
            view.InvalidateMeasure();
        }
        // Once the views have laid out again, their line positions are the new ones.
        Dispatcher.BeginInvoke(RedrawMaps, DispatcherPriority.Loaded);
    }

    private static bool Holds(TextDocument document, DocumentLine line) =>
        !line.IsDeleted && line.LineNumber <= document.LineCount &&
        ReferenceEquals(document.GetLineByNumber(line.LineNumber), line);

    private void GoToChange(int direction)
    {
        if (changes.Count == 0)
            return;

        var view = right.Editor.TextArea.TextView;
        var lineHeight = view.DefaultLineHeight;
        var offset = view.ScrollOffset.Y;
        if (current >= 0 && Math.Abs(offset - lastTarget) < 1)
            current = (current + direction + changes.Count) % changes.Count;
        else
        {
            // The user scrolled away, so continue from what is on screen rather than from the last jump.
            var anchor = offset + (current < 0 ? -1 : 4 * lineHeight + 1);
            current = direction > 0
                ? changes.FindIndex(line => Top(line) > anchor) is var next and >= 0 ? next : 0
                : changes.FindLastIndex(line => Top(line) < anchor - 1) is var previous and >= 0
                    ? previous : changes.Count - 1;
        }

        lastTarget = Math.Clamp(Top(changes[current]) - 4 * lineHeight, 0, MaxOffset(view));
        right.Editor.ScrollToVerticalOffset(lastTarget);
        position.Text = $"변경 {current + 1} / {changes.Count}";
        PlaceCaret(changes[current]);

        double Top(int line) => view.GetVisualTopByDocumentLine(Math.Min(line, view.Document.LineCount));
    }

    // Puts the caret of the right pane where the change starts: at the first differing character of
    // a line that has a counterpart on the left, otherwise at the start of the line.
    private void PlaceCaret(int lineNumber)
    {
        var area = right.Editor.TextArea;
        var line = area.Document.GetLineByNumber(Math.Clamp(lineNumber, 1, area.Document.LineCount));
        var column = 0;
        var index = line.LineNumber - 1;
        if (index < right.Pairs.Length && right.Pairs[index] is { } other)
        {
            var mine = area.Document.GetText(line);
            while (column < mine.Length && column < other.Length && mine[column] == other[column])
                column++;
        }
        area.ClearSelection();
        area.Caret.Offset = line.Offset + column;
        // The left pane may hold the focus; the caret only shows where the focus is.
        if (IsKeyboardFocusWithin)
            Keyboard.Focus(area);
    }

    // Compares the text views' own offsets: the editors' scroll viewers only catch up after layout.
    // The offset is limited to what the target can reach. Otherwise a pane that cannot scroll that far
    // would correct itself, push the corrected value back, and the two would chase each other forever.
    private static void Synchronize(TextEditor source, TextEditor target) =>
        source.TextArea.TextView.ScrollOffsetChanged += (_, _) =>
        {
            var view = target.TextArea.TextView;
            var from = source.TextArea.TextView;
            var offset = Math.Min(from.ScrollOffset.Y, MaxOffset(view));
            // A pane at its end does not hold the other one back: the other goes on alone through
            // the lines that were added, or removed, at the end of the file.
            if (from.ScrollOffset.Y >= MaxOffset(from) - 0.5 && view.ScrollOffset.Y > offset)
                return;
            if (Math.Abs(view.ScrollOffset.Y - offset) > 0.5)
                target.ScrollToVerticalOffset(offset);
        };

    private static double MaxOffset(TextView view) => Math.Max(0, view.DocumentHeight - view.ActualHeight);

    private static TextBlock Label(string text) => new()
    {
        Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 2, 8, 5),
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static Border Badge(TextBlock text, string brush)
    {
        var badge = new Border
        {
            CornerRadius = new CornerRadius(3), Padding = new Thickness(6, 0, 6, 0),
            Margin = new Thickness(10, 0, 0, 0), Child = text
        };
        badge.SetResourceReference(Border.BackgroundProperty, brush);
        return badge;
    }

    private static TextBlock Hint(Thickness margin)
    {
        var text = new TextBlock { Margin = margin };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Brush9EAEC2");
        return text;
    }

    // The strip beside a pane: the whole height stands for the whole file, with a mark for every
    // run of changed lines and a frame around the part that is on screen. Clicking scrolls there.
    private sealed class ChangeMap(Pane pane, TextEditor scrolled, bool isLeft) : FrameworkElement
    {
        public const double Thickness = 14;

        protected override void OnRender(DrawingContext drawing)
        {
            var size = RenderSize;
            if (Application.Current.TryFindResource("BrushTrack") is Brush track)
                drawing.DrawRectangle(track, null, new Rect(size));
            var view = pane.Editor.TextArea.TextView;
            var total = view.DocumentHeight;
            if (view.Document is not { } document || total <= 0 || size.Height <= 0)
                return;

            var scale = size.Height / Math.Max(total, view.ActualHeight);
            var brush = isLeft ? Theme.DiffRemovedText : Theme.DiffAddedText;
            var count = Math.Min(pane.Kinds.Length, document.LineCount);
            for (var index = 0; index < count; index++)
            {
                if (pane.Kinds[index] == LineKind.Same)
                    continue;
                var first = index;
                while (index + 1 < count && pane.Kinds[index + 1] != LineKind.Same)
                    index++;
                var top = view.GetVisualTopByDocumentLine(first + 1) + pane.Gaps[first] * view.DefaultLineHeight;
                var bottom = index + 2 <= document.LineCount
                    ? view.GetVisualTopByDocumentLine(index + 2) : total;
                // Never thinner than can be seen.
                drawing.DrawRectangle(brush, null, new Rect(2, top * scale, size.Width - 4,
                    Math.Max(2, (bottom - top) * scale)));
            }

            if (Application.Current.TryFindResource("BrushThumb") is Brush frame)
            {
                var shown = scrolled.TextArea.TextView;
                drawing.PushOpacity(0.45);
                drawing.DrawRectangle(frame, null, new Rect(0, shown.ScrollOffset.Y * scale, size.Width,
                    Math.Max(4, shown.ActualHeight * scale)));
                drawing.Pop();
            }
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            CaptureMouse();
            ScrollTo(e.GetPosition(this).Y);
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (IsMouseCaptured)
                ScrollTo(e.GetPosition(this).Y);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();

        // Puts the clicked spot in the middle of the screen.
        private void ScrollTo(double y)
        {
            var view = scrolled.TextArea.TextView;
            if (ActualHeight <= 0)
                return;
            var scale = ActualHeight / Math.Max(view.DocumentHeight, view.ActualHeight);
            scrolled.ScrollToVerticalOffset(Math.Clamp(y / scale - view.ActualHeight / 2, 0, MaxOffset(view)));
        }
    }

    // Makes a line taller by the rows missing on this side. The object stands on the text baseline,
    // so the extra height appears above the line's text.
    private sealed class GapGenerator(Pane pane) : VisualLineElementGenerator
    {
        public override int GetFirstInterestedOffset(int startOffset)
        {
            var line = CurrentContext.VisualLine.FirstDocumentLine;
            return startOffset == line.Offset && (Gap(line) > 0 || Extra(line) > 0) ? startOffset : -1;
        }

        public override VisualLineElement ConstructElement(int offset)
        {
            var view = CurrentContext.TextView;
            var line = CurrentContext.VisualLine.FirstDocumentLine;
            var height = Gap(line) * view.DefaultLineHeight + Extra(line) + view.DefaultBaseline;
            var spacer = new Border { Width = 0, Height = height };
            TextBlock.SetBaselineOffset(spacer, height);
            return new GapElement(spacer);
        }

        private int Gap(DocumentLine line) =>
            line.LineNumber <= pane.Gaps.Length ? pane.Gaps[line.LineNumber - 1] : 0;

        private double Extra(DocumentLine line) =>
            line.LineNumber <= pane.Extra.Length ? pane.Extra[line.LineNumber - 1] : 0;
    }

    private sealed class GapElement(UIElement spacer) : InlineObjectElement(0, spacer)
    {
        // Not a place for the caret: it has no width and no text.
        public override int GetNextCaretPosition(int visualColumn, LogicalDirection direction,
            CaretPositioningMode mode) => -1;
    }

    private sealed class RowRenderer(Pane pane, bool isLeft) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView view, DrawingContext drawing)
        {
            if (!view.VisualLinesValid)
                return;

            var rowHeight = view.DefaultLineHeight;
            foreach (var line in view.VisualLines)
            {
                var index = line.FirstDocumentLine.LineNumber - 1;
                if (index >= pane.Kinds.Length)
                    continue;

                var lineTop = line.VisualTop - view.VerticalOffset;
                var textTop = line.GetTextLineVisualYPosition(line.TextLines[0], VisualYPosition.TextTop) -
                    view.VerticalOffset;
                // The empty rows; the room of a count, right above the text, is left as it is.
                var room = index < pane.Extra.Length ? pane.Extra[index] : 0;
                if (pane.Gaps[index] > 0 && textTop - lineTop - room > 0)
                    drawing.DrawRectangle(Theme.DiffFillerRow, null, new Rect(0, lineTop, view.ActualWidth, textTop - lineTop - room));
                if (pane.Kinds[index] == LineKind.Same)
                    continue;

                drawing.DrawRectangle(isLeft ? Theme.DiffRemovedRow : Theme.DiffAddedRow, null,
                    new Rect(0, textTop, view.ActualWidth, rowHeight));
                if (pane.Pairs[index] is not { } other)
                    continue;

                // Within a changed line, mark what lies between the common start and the common end.
                var mine = view.Document.GetText(line.FirstDocumentLine);
                var prefix = 0;
                while (prefix < mine.Length && prefix < other.Length && mine[prefix] == other[prefix])
                    prefix++;
                var suffix = 0;
                while (suffix < mine.Length - prefix && suffix < other.Length - prefix &&
                       mine[^(suffix + 1)] == other[^(suffix + 1)])
                    suffix++;
                var length = mine.Length - prefix - suffix;
                if (length <= 0)
                    continue;

                var segment = new TextSegment { StartOffset = line.FirstDocumentLine.Offset + prefix, Length = length };
                foreach (var area in BackgroundGeometryBuilder.GetRectsForSegment(view, segment))
                    drawing.DrawRectangle(isLeft ? Theme.DiffRemovedText : Theme.DiffAddedText, null,
                        new Rect(area.X, textTop, area.Width, rowHeight));
            }
        }
    }
}
