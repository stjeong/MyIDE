using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace MyIDE;

// The web addresses in the text of a read-only box: blue and underlined as a link of a web page
// is, the pointer becomes a hand over one, and a click opens it in the browser.
internal static partial class WebLinks
{
    [GeneratedRegex(@"https?://[^\s""'<>()]+")]
    private static partial Regex Address();

    public static void Attach(TextBox box)
    {
        // A TextBox has one color for all its text: the links are painted over it, on a layer of their own.
        var links = new Links(box);
        AdornerLayer? layer = null;
        void Show()
        {
            if (layer is not null || AdornerLayer.GetAdornerLayer(box) is not { } found)
                return;
            layer = found;
            layer.Add(links);
        }
        box.Loaded += (_, _) => Show();
        box.Unloaded += (_, _) =>
        {
            layer?.Remove(links);
            layer = null;
        };
        if (box.IsLoaded)
            Show();

        Point? pressed = null;
        box.PreviewMouseLeftButtonDown += (_, e) => pressed = e.ClickCount == 1 ? e.GetPosition(box) : null;
        box.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton == MouseButtonState.Released && At(box, e.GetPosition(box)) is not null)
                box.Cursor = Cursors.Hand;
            else
                box.ClearValue(FrameworkElement.CursorProperty);
        };
        box.MouseLeave += (_, _) => box.ClearValue(FrameworkElement.CursorProperty);
        box.PreviewMouseLeftButtonUp += (_, e) =>
        {
            // A drag selects text, and is no click.
            var from = pressed;
            pressed = null;
            var point = e.GetPosition(box);
            if (from is { } start && box.SelectionLength == 0 &&
                Math.Abs(point.X - start.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(point.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance &&
                At(box, point) is { } address)
            {
                Open(address);
            }
        };
    }

    // The address the point is on; null when it is on none.
    public static string? At(TextBox box, Point point)
    {
        var index = box.GetCharacterIndexFromPoint(point, snapToText: false);
        return index < 0 ? null : At(box, index);
    }

    public static string? At(TextBox box, int index)
    {
        try
        {
            return Find(box, index);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            // The lines of the box are being laid out anew.
            return null;
        }
    }

    // The whole line of the text the character is in, which a box that wraps shows as several
    // lines; null when the box cannot tell.
    public static string? LineAt(TextBox box, int index)
    {
        try
        {
            var count = box.LineCount;
            var row = box.GetLineIndexFromCharacterIndex(index);
            if (row < 0 || row >= count)
                return null;
            var first = row;
            while (first > 0 && row - first < 500 && !box.GetLineText(first - 1).EndsWith('\n'))
                first--;
            var text = new System.Text.StringBuilder();
            for (var line = first; line < count && line - first < 1000; line++)
            {
                var part = box.GetLineText(line);
                text.Append(part);
                if (part.EndsWith('\n'))
                    break;
            }
            return text.ToString();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string? Find(TextBox box, int index)
    {
        var count = box.LineCount;
        var row = box.GetLineIndexFromCharacterIndex(index);
        if (row < 0 || row >= count)
            return null;
        // A long address may be wrapped over several lines of the box: those up to a line break are one text.
        var first = row;
        while (first > 0 && row - first < 20 && !box.GetLineText(first - 1).EndsWith('\n'))
            first--;
        var text = new System.Text.StringBuilder();
        for (var line = first; line < count && line - first < 40; line++)
        {
            var part = box.GetLineText(line);
            text.Append(part);
            if (part.EndsWith('\n'))
                break;
        }
        var column = index - box.GetCharacterIndexFromLineIndex(first);
        foreach (Match match in Address().Matches(text.ToString()))
        {
            var address = match.Value.TrimEnd('.', ',', ';', ':');
            if (column >= match.Index && column < match.Index + address.Length)
                return address;
        }
        return null;
    }

    private sealed class Links : Adorner
    {
        private readonly TextBox box;

        public Links(TextBox box) : base(box)
        {
            this.box = box;
            IsHitTestVisible = false;
            box.TextChanged += (_, _) => InvalidateVisual();
            box.SelectionChanged += (_, _) => InvalidateVisual();
            box.SizeChanged += (_, _) => InvalidateVisual();
            box.IsVisibleChanged += (_, _) => InvalidateVisual();
            box.IsKeyboardFocusWithinChanged += (_, _) => InvalidateVisual();
            box.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, _) => InvalidateVisual()));
            System.ComponentModel.DependencyPropertyDescriptor.FromProperty(Control.BackgroundProperty, typeof(TextBox))
                .AddValueChanged(box, (_, _) => InvalidateVisual());
        }

        // Only the lines in view are read: the output of a build may be very long.
        protected override void OnRender(DrawingContext drawing)
        {
            if (!box.IsVisible)
                return;
            var pushed = false;
            try
            {
                Draw(drawing, ref pushed);
                retried = false;
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                // Asked in the middle of a layout, as when text was added and the box scrolls to its end:
                // the lines it tells of are those of before. Painted again once the layout is done.
                if (!retried)
                {
                    retried = true;
                    Dispatcher.BeginInvoke(InvalidateVisual, System.Windows.Threading.DispatcherPriority.Background);
                }
            }
            finally
            {
                if (pushed)
                    drawing.Pop();
            }
        }

        private bool retried;

        private void Draw(DrawingContext drawing, ref bool pushed)
        {
            // The count first: every line asked for below is within it.
            var count = box.LineCount;
            int first = box.GetFirstVisibleLineIndex(), last = Math.Min(box.GetLastVisibleLineIndex(), count - 1);
            if (count <= 0 || first < 0 || last < first)
                return;
            // From the start of the text line the first one in view belongs to, as an address may be wrapped.
            var from = first;
            while (from > 0 && first - from < 20 && !box.GetLineText(from - 1).EndsWith('\n'))
                from--;
            var lines = new List<(int Start, int Length)>();
            var text = new System.Text.StringBuilder();
            for (var line = from; line < count; line++)
            {
                var part = box.GetLineText(line);
                lines.Add((text.Length, part.Length));
                text.Append(part);
                if (line >= last && (part.EndsWith('\n') || line - last >= 20))
                    break;
            }
            var all = text.ToString();
            var found = Address().Matches(all);
            if (found.Count == 0)
                return;

            var origin = box.GetCharacterIndexFromLineIndex(from);
            var brush = new SolidColorBrush(Theme.IsDark ? Color.FromRgb(0x5A, 0xA9, 0xFF) : Color.FromRgb(0x00, 0x00, 0xEE));
            brush.Freeze();
            var pen = new Pen(brush, 1);
            pen.Freeze();
            var background = BackgroundOf(box);
            var typeface = new Typeface(box.FontFamily, box.FontStyle, box.FontWeight, box.FontStretch);
            var mode = TextOptions.GetTextFormattingMode(box);
            var scale = VisualTreeHelper.GetDpi(box).PixelsPerDip;
            int selectionStart = box.SelectionStart, selectionEnd = selectionStart + box.SelectionLength;

            // Not over the padding or the scroll bars of the box.
            if (box.Template?.FindName("PART_ContentHost", box) is ScrollViewer host)
                drawing.PushClip(new RectangleGeometry(new Rect(host.TranslatePoint(default, box),
                    new Size(host.ViewportWidth, host.ViewportHeight))));
            else
                drawing.PushClip(new RectangleGeometry(new Rect(box.RenderSize)));
            pushed = true;
            foreach (Match match in found)
            {
                int start = match.Index, end = start + match.Value.TrimEnd('.', ',', ';', ':').Length;
                foreach (var line in lines)
                {
                    int partStart = Math.Max(start, line.Start), partEnd = Math.Min(end, line.Start + line.Length);
                    if (partStart >= partEnd)
                        continue;
                    var left = box.GetRectFromCharacterIndex(origin + partStart);
                    var right = box.GetRectFromCharacterIndex(origin + partEnd - 1, trailingEdge: true);
                    if (left.IsEmpty || right.IsEmpty || right.X <= left.X)
                        continue;

                    // Selected text keeps the colors of the selection, and gets the line only.
                    // A box without the focus does not show its selection.
                    var selected = box.IsKeyboardFocusWithin && selectionEnd > selectionStart && selectionStart < origin + partEnd && selectionEnd > origin + partStart;
                    if (!selected && background is not null)
                    {
                        drawing.DrawRectangle(background, null, new Rect(left.X, left.Top, right.X - left.X, left.Height));
                        drawing.DrawText(new FormattedText(all[partStart..partEnd], System.Globalization.CultureInfo.CurrentUICulture,
                            box.FlowDirection, typeface, box.FontSize, brush, null, mode, scale), left.TopLeft);
                    }
                    var y = Math.Round((left.Bottom - 1) * scale) / scale + 0.5 / scale;
                    drawing.DrawLine(pen, new Point(left.X, y), new Point(right.X, y));
                }
            }
        }

        // What is behind the text: the background of the box, or of what it lies on when it has none.
        private static Brush? BackgroundOf(DependencyObject element)
        {
            for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            {
                var brush = current switch
                {
                    Control control => control.Background,
                    Panel panel => panel.Background,
                    Border border => border.Background,
                    _ => null
                };
                if (brush is SolidColorBrush { Color.A: 255 })
                    return brush;
            }
            return null;
        }
    }

    public static string? Open(string address)
    {
        try
        {
            Process.Start(new ProcessStartInfo(address) { UseShellExecute = true })?.Dispose();
            return null;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return error.Message;
        }
    }
}
