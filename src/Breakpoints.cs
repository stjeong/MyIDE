using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace MyIDE;

// Condition: an expression of the program's language; the breakpoint only stops when it holds. Null: always.
// Disabled: it is kept and shown, but the program does not stop at it.
internal sealed record Breakpoint(int Line, string? Condition, bool Disabled = false);

// The breakpoints of every file and the line a debugged program is stopped at. Those of a folder
// project are kept in its .myide directory.
internal static class Breakpoints
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
    private static readonly Dictionary<string, List<Breakpoint>> Files = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<WeakReference<BreakpointSupport>> Editors = [];
    private static string? directory;

    // The file whose breakpoints are different now.
    public static event Action<string>? Changed;

    // The breakpoints are not what they were: one was set, changed or taken out, or others were read.
    public static event Action? ListChanged;

    public static IReadOnlyList<Breakpoint> Of(string path) => Files.TryGetValue(path, out var list) ? list : [];

    public static IReadOnlyDictionary<string, List<Breakpoint>> All => Files;

    public static (string Path, int Line)? Current { get; private set; }

    private static string FileOf(string projectDirectory) => Path.Combine(projectDirectory, ".myide", "breakpoints.json");

    // Takes up the breakpoints saved for the project in the directory; null when no project is open.
    public static void Open(string? projectDirectory)
    {
        directory = projectDirectory;
        Files.Clear();
        if (projectDirectory is null)
            return;
        try
        {
            var file = FileOf(projectDirectory);
            if (!File.Exists(file) || JsonSerializer.Deserialize<Dictionary<string, List<Breakpoint>>>(File.ReadAllText(file)) is not { } saved)
                return;
            foreach (var (path, list) in saved)
            {
                var usable = list?.Where(item => item is { Line: >= 1 }).ToList();
                if (usable is { Count: > 0 })
                    Files[Path.GetFullPath(path, projectDirectory)] = usable;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or NotSupportedException)
        {
            Trace.TraceWarning("Could not read the breakpoints: {0}", error.Message);
        }
        finally
        {
            // The editors that are open already show what was read.
            Editors.RemoveAll(reference => !reference.TryGetTarget(out _));
            foreach (var reference in Editors.ToArray())
            {
                if (reference.TryGetTarget(out var editor))
                    editor.Reload();
            }
            ListChanged?.Invoke();
        }
    }

    // Takes one out, from outside the editor of its file, which then shows it no longer.
    public static void Remove(string path, int line)
    {
        Set(path, Of(path).Where(item => item.Line != line).ToList());
        ReloadEditors();
    }

    // Switches one on or off, from outside the editor of its file.
    public static void SetEnabled(string path, int line, bool enabled)
    {
        Set(path, Of(path).Select(item => item.Line == line ? item with { Disabled = !enabled } : item).ToList());
        ReloadEditors();
    }

    public static void RemoveAll()
    {
        foreach (var path in Files.Keys.ToArray())
            Set(path, []);
        ReloadEditors();
    }

    private static void ReloadEditors()
    {
        Editors.RemoveAll(reference => !reference.TryGetTarget(out _));
        foreach (var reference in Editors.ToArray())
        {
            if (reference.TryGetTarget(out var editor))
                editor.Reload();
        }
    }

    private static void Save()
    {
        if (directory is null)
            return;
        try
        {
            var file = FileOf(directory);
            if (Files.Count == 0)
            {
                File.Delete(file);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(
                Files.ToDictionary(item => Path.GetRelativePath(directory, item.Key), item => item.Value), Options));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save the breakpoints: {0}", error.Message);
        }
    }

    public static void Set(string path, IEnumerable<Breakpoint> breakpoints)
    {
        var list = breakpoints.GroupBy(item => item.Line).Select(group => group.First()).OrderBy(item => item.Line).ToList();
        if (list.SequenceEqual(Of(path)))
            return;
        if (list.Count == 0)
            Files.Remove(path);
        else
            Files[path] = list;
        Save();
        Changed?.Invoke(path);
        ListChanged?.Invoke();
    }

    public static void SetCurrent((string Path, int Line)? current)
    {
        Current = current;
        Editors.RemoveAll(reference => !reference.TryGetTarget(out _));
        foreach (var reference in Editors)
        {
            if (reference.TryGetTarget(out var editor))
                editor.Redraw();
        }
    }

    public static void Register(BreakpointSupport editor) => Editors.Add(new WeakReference<BreakpointSupport>(editor));
}

// Breakpoints in one editor: a click where the line numbers are sets or clears one, a right click
// gives it a condition. The line of a breakpoint shows a red dot in place of its number and a
// tinted background.
internal sealed class BreakpointSupport : IBackgroundRenderer
{
    private static readonly Brush DotBrush = Frozen(Color.FromRgb(0xDB, 0x5C, 0x5C));
    private static readonly Pen HollowPen = FrozenPen(Color.FromRgb(0xDB, 0x5C, 0x5C));
    private static readonly Brush LineBrush = Frozen(Color.FromArgb(0x48, 0xC7, 0x54, 0x50));
    private static readonly Brush ArrowBrush = Frozen(Color.FromRgb(0xF2, 0xC8, 0x2E));
    private static readonly Pen ArrowPen = FrozenPen(Color.FromRgb(0x4A, 0x3B, 0x00));
    private static readonly Brush CurrentBrush = Frozen(Color.FromArgb(0x78, 0x2B, 0x6C, 0xB0));

    private sealed class Mark(TextAnchor anchor, string? condition)
    {
        public TextAnchor Anchor { get; set; } = anchor;
        // The line it was in before the last change of the text.
        public int Line { get; set; } = anchor.Line;
        public string? Condition { get; set; } = condition;
        public bool Disabled { get; set; }
    }

    private readonly TextEditor editor;
    private readonly string path;
    private readonly List<Mark> marks = [];
    private readonly Margin margin;

    public BreakpointSupport(TextEditor editor, string path)
    {
        this.editor = editor;
        this.path = path;
        foreach (var item in Breakpoints.Of(path))
        {
            if (item.Line <= editor.Document.LineCount)
                marks.Add(new Mark(CreateAnchor(item.Line), item.Condition) { Disabled = item.Disabled });
        }

        margin = new Margin(this);
        margin.SetBinding(Control.ForegroundProperty, new Binding(nameof(TextEditor.LineNumbersForeground)) { Source = editor });
        var margins = editor.TextArea.LeftMargins;
        var index = margins.ToList().FindIndex(item => item is LineNumberMargin);
        if (index >= 0)
            margins[index] = margin;
        else
            margins.Insert(0, margin);
        editor.TextArea.TextView.BackgroundRenderers.Add(this);

        // Lines above a breakpoint come and go: it stays with its own line.
        var lineCount = editor.Document.LineCount;
        editor.Document.Changed += (_, _) =>
        {
            var same = editor.Document.LineCount == lineCount && marks.TrueForAll(mark => !mark.Anchor.IsDeleted);
            lineCount = editor.Document.LineCount;
            // The text its line was in is gone, as when the whole file is read again after it
            // changed on disk: the breakpoint stays, at the line of that number.
            foreach (var mark in marks.Where(mark => mark.Anchor.IsDeleted))
                mark.Anchor = CreateAnchor(Math.Clamp(mark.Line, 1, lineCount));
            foreach (var mark in marks)
                mark.Line = mark.Anchor.Line;
            if (marks.Count > 0 && !same)
                Publish();
        };
        Breakpoints.Register(this);

        // F9: the breakpoint of the line the caret is in. A new one only goes on a line of code.
        editor.TextArea.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.F9 || Keyboard.Modifiers != ModifierKeys.None)
                return;
            e.Handled = true;
            var line = editor.TextArea.Caret.Line;
            if (Find(line) is not null || IsCode(line))
                Toggle(line);
            else
                System.Media.SystemSounds.Beep.Play();
        };
    }

    // Whether something of the line is run: not an empty line, a comment, or the inside of a string
    // or a comment of several lines. For Go the package and import lines are left out too.
    private bool IsCode(int number)
    {
        var text = editor.Document.Text;
        var line = editor.Document.GetLineByNumber(number);
        IEnumerable<(bool Code, int Start, int Length)> tokens;
        if (GoEditorSupport.Handles(path))
        {
            tokens = GoLexer.Read(text)
                .Select(token => (token.Kind is not (GoTokenKind.Comment or GoTokenKind.String), token.Start, token.Length));
        }
        else if (PythonEditorSupport.Handles(path))
        {
            tokens = PythonLexer.Read(text)
                .Select(token => (token.Kind is not (PythonTokenKind.Comment or PythonTokenKind.String), token.Start, token.Length));
        }
        else
        {
            return !string.IsNullOrWhiteSpace(editor.Document.GetText(line));
        }

        var inLine = tokens.Where(token => token.Start >= line.Offset && token.Start < line.EndOffset).ToList();
        if (!inLine.Exists(token => token.Code))
            return false;
        var first = text.Substring(inLine[0].Start, inLine[0].Length);
        return !(GoEditorSupport.Handles(path) && first is "package" or "import");
    }

    public KnownLayer Layer => KnownLayer.Background;

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private TextAnchor CreateAnchor(int line)
    {
        var anchor = editor.Document.CreateAnchor(editor.Document.GetLineByNumber(line).Offset);
        anchor.MovementType = AnchorMovementType.AfterInsertion;
        return anchor;
    }

    private Mark? Find(int line) => marks.Find(mark => !mark.Anchor.IsDeleted && mark.Anchor.Line == line);

    private void Toggle(int line)
    {
        if (Find(line) is { } mark)
            marks.Remove(mark);
        else
            marks.Add(new Mark(CreateAnchor(line), null));
        Publish();
    }

    // Asks for the condition of the breakpoint of the line, which is made when there is none yet.
    private void EditCondition(int line)
    {
        var existing = Find(line);
        if (AskCondition(Window.GetWindow(editor), line, existing?.Condition) is not { } condition)
            return;
        // The document may have changed while the window was open.
        if (line > editor.Document.LineCount)
            return;
        var mark = Find(line);
        if (mark is null)
            marks.Add(mark = new Mark(CreateAnchor(line), null));
        mark.Condition = condition.Length == 0 ? null : condition;
        Publish();
    }

    // The condition typed, empty for none; null when the window is cancelled.
    private string? AskCondition(Window? owner, int line, string? current)
    {
        var box = new TextBox { Text = current ?? "", Padding = new Thickness(4), FontFamily = new FontFamily("Consolas"), MinWidth = 380 };
        var accept = new Button { Content = "확인", IsDefault = true, MinWidth = 70, Padding = new Thickness(8, 4, 8, 4) };
        var cancel = new Button
        {
            Content = "취소", IsCancel = true, MinWidth = 70, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0)
        };
        var note = new TextBlock
        {
            Text = "조건식이 참일 때만 멈춥니다. 비워 두면 항상 멈춥니다.", Margin = new Thickness(0, 6, 0, 0), Opacity = 0.75
        };
        var window = new Window
        {
            Title = $"중단점 조건 - {Path.GetFileName(path)}:{line}", Owner = owner, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, FontFamily = new FontFamily("Segoe UI"), FontSize = 13,
            UseLayoutRounding = true,
            Content = new StackPanel
            {
                Margin = new Thickness(14),
                Children =
                {
                    new TextBlock { Text = "조건식:", Margin = new Thickness(0, 0, 0, 6) },
                    box, note,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Margin = new Thickness(0, 14, 0, 0), Children = { accept, cancel }
                    }
                }
            }
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush202633");
        window.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        window.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        accept.Click += (_, _) => window.DialogResult = true;
        return window.ShowDialog() == true ? box.Text.Trim() : null;
    }

    // Takes the breakpoints of the file as they are kept now, after those of another solution or
    // project were read.
    public void Reload()
    {
        marks.Clear();
        foreach (var item in Breakpoints.Of(path))
        {
            if (item.Line <= editor.Document.LineCount)
                marks.Add(new Mark(CreateAnchor(item.Line), item.Condition) { Disabled = item.Disabled });
        }
        Redraw();
    }

    private static Pen FrozenPen(Color color)
    {
        var pen = new Pen(new SolidColorBrush(color), 1) { LineJoin = PenLineJoin.Round };
        pen.Freeze();
        return pen;
    }

    private void Publish()
    {
        marks.RemoveAll(mark => mark.Anchor.IsDeleted);
        Breakpoints.Set(path, marks.Select(mark => new Breakpoint(mark.Anchor.Line, mark.Condition, mark.Disabled)));
        Redraw();
    }

    public void Redraw()
    {
        margin.InvalidateVisual();
        editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (!textView.VisualLinesValid)
            return;
        var current = Breakpoints.Current is { } stopped && StringComparer.OrdinalIgnoreCase.Equals(stopped.Path, path)
            ? stopped.Line : 0;
        foreach (var line in textView.VisualLines)
        {
            var number = line.FirstDocumentLine.LineNumber;
            var brush = number == current ? CurrentBrush : Find(number) is { Disabled: false } ? LineBrush : null;
            if (brush is not null)
            {
                drawingContext.DrawRectangle(brush, null,
                    new Rect(0, line.VisualTop - textView.VerticalOffset, textView.ActualWidth, line.Height));
            }
        }
    }

    // The line numbers, with a dot in place of the number of a line that has a breakpoint. The dot
    // of a breakpoint with a condition has a question mark in it.
    private sealed class Margin(BreakpointSupport owner) : LineNumberMargin
    {
        // Wide enough for the dot also when the numbers have one digit.
        protected override Size MeasureOverride(Size availableSize)
        {
            var size = base.MeasureOverride(availableSize);
            return new Size(Math.Max(size.Width, (double)GetValue(TextBlock.FontSizeProperty)), size.Height);
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (TextView is not { VisualLinesValid: true } view)
                return;
            var foreground = (Brush)GetValue(Control.ForegroundProperty);
            var face = new Typeface((FontFamily)GetValue(TextBlock.FontFamilyProperty), (FontStyle)GetValue(TextBlock.FontStyleProperty),
                (FontWeight)GetValue(TextBlock.FontWeightProperty), FontStretches.Normal);
            var size = (double)GetValue(TextBlock.FontSizeProperty);
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            foreach (var line in view.VisualLines)
            {
                var number = line.FirstDocumentLine.LineNumber;
                var top = line.GetTextLineVisualYPosition(line.TextLines[0], VisualYPosition.TextTop) - view.VerticalOffset;
                if (owner.Find(number) is { } mark)
                {
                    var radius = Math.Min(size * 0.45, RenderSize.Width / 2);
                    var center = new Point(RenderSize.Width / 2, top + view.DefaultLineHeight / 2);
                    // One that is switched off: only the ring.
                    if (mark.Disabled)
                        drawingContext.DrawEllipse(null, HollowPen, center, radius - 0.5, radius - 0.5);
                    else
                        drawingContext.DrawEllipse(DotBrush, null, center, radius, radius);
                    if (mark.Condition is not null)
                    {
                        var sign = new FormattedText("?", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                            new Typeface(face.FontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                            size * 0.72, mark.Disabled ? DotBrush : Brushes.White, dpi);
                        drawingContext.DrawText(sign, new Point(center.X - sign.Width / 2, center.Y - sign.Height / 2));
                    }
                }
                else
                {
                    var text = new FormattedText(number.ToString(CultureInfo.CurrentCulture), CultureInfo.CurrentCulture,
                        FlowDirection.LeftToRight, face, size, foreground, dpi);
                    drawingContext.DrawText(text, new Point(RenderSize.Width - text.Width, top));
                }
                // The line the debugged program is stopped at: a yellow arrow, over the dot or the
                // number, that points at it.
                if (Breakpoints.Current is { } current && current.Line == number &&
                    StringComparer.OrdinalIgnoreCase.Equals(current.Path, owner.path))
                {
                    var middle = top + view.DefaultLineHeight / 2;
                    var width = Math.Min(Math.Max(size, 10), RenderSize.Width);
                    var (left, right) = (RenderSize.Width - width, RenderSize.Width - 1);
                    var (shaft, head) = (size * 0.16, size * 0.36);
                    var neck = right - head * 1.1;
                    var arrow = new StreamGeometry();
                    using (var context = arrow.Open())
                    {
                        context.BeginFigure(new Point(left, middle - shaft), isFilled: true, isClosed: true);
                        context.LineTo(new Point(neck, middle - shaft), true, true);
                        context.LineTo(new Point(neck, middle - head), true, true);
                        context.LineTo(new Point(right, middle), true, true);
                        context.LineTo(new Point(neck, middle + head), true, true);
                        context.LineTo(new Point(neck, middle + shaft), true, true);
                        context.LineTo(new Point(left, middle + shaft), true, true);
                    }
                    arrow.Freeze();
                    drawingContext.DrawGeometry(ArrowBrush, ArrowPen, arrow);
                }
            }
        }

        private int? LineAt(MouseEventArgs e)
        {
            if (TextView is not { } view)
                return null;
            return view.GetVisualLineFromVisualTop(e.GetPosition(view).Y + view.VerticalOffset)?.FirstDocumentLine.LineNumber;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (LineAt(e) is { } line)
                owner.Toggle(line);
        }

        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            e.Handled = true;
            if (LineAt(e) is { } line)
                owner.EditCondition(line);
        }
    }
}
