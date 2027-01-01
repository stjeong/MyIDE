using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace MyIDE;

// The red wavy line under what an error of the last build is about: the name at the place the
// compiler gives, or the name its message quotes, or else the line. It stays with the text as the
// file is edited, goes when the text above it is changed, and all go when the next build begins.
internal sealed class ProblemSquiggles : IBackgroundRenderer
{
    internal sealed record Problem(string File, int Line, int Column, string Message);

    private static readonly Pen Wave = CreatePen();
    private static readonly List<WeakReference<ProblemSquiggles>> Known = [];
    private static IReadOnlyList<Problem> current = [];
    private static readonly Regex Quoted = new(@"['""‘“`]([A-Za-z_~][\w:~]*)['""’”`]");

    private readonly TextEditor editor;
    private readonly string path;
    private readonly List<(TextAnchor Start, TextAnchor End)> marks = [];

    public ProblemSquiggles(TextEditor editor, string path)
    {
        this.editor = editor;
        this.path = Full(path);
        editor.TextArea.TextView.BackgroundRenderers.Add(this);
        editor.Document.Changed += (_, e) =>
        {
            // What was marked is being corrected.
            var removed = marks.RemoveAll(mark => mark.Start.IsDeleted || mark.End.IsDeleted || mark.End.Offset <= mark.Start.Offset ||
                                                  e.Offset <= mark.End.Offset && e.Offset + e.InsertionLength >= mark.Start.Offset);
            if (removed > 0)
                editor.TextArea.TextView.InvalidateLayer(Layer);
        };
        Known.Add(new WeakReference<ProblemSquiggles>(this));
        Place();
    }

    // The errors of the build, for every editor that is open and those opened later.
    public static void Set(IReadOnlyList<Problem> problems)
    {
        current = [.. problems.Select(problem => problem with { File = Full(problem.File) })];
        Known.RemoveAll(entry => !entry.TryGetTarget(out _));
        foreach (var entry in Known.ToArray())
        {
            if (entry.TryGetTarget(out var squiggles))
                squiggles.Place();
        }
    }

    private static string Full(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private static Pen CreatePen()
    {
        var pen = new Pen(new SolidColorBrush(Color.FromRgb(0xF0, 0x4A, 0x4A)), 1);
        pen.Freeze();
        return pen;
    }

    private void Place()
    {
        var had = marks.Count > 0;
        marks.Clear();
        var document = editor.Document;
        foreach (var problem in current)
        {
            if (!StringComparer.OrdinalIgnoreCase.Equals(problem.File, path) || problem.Line < 1 || problem.Line > document.LineCount)
                continue;
            var line = document.GetLineByNumber(problem.Line);
            var (start, length) = Range(document.GetText(line), problem.Column, problem.Message);
            if (length <= 0 || marks.Any(mark => mark.Start.Offset == line.Offset + start))
                continue;
            var from = document.CreateAnchor(line.Offset + start);
            from.MovementType = AnchorMovementType.AfterInsertion;
            var to = document.CreateAnchor(line.Offset + start + length);
            to.MovementType = AnchorMovementType.BeforeInsertion;
            marks.Add((from, to));
        }
        if (had || marks.Count > 0)
            editor.TextArea.TextView.InvalidateLayer(Layer);
    }

    // What of the line is marked. The name at the column; without a column that says more than
    // "the line", the name the message quotes; else all of the line but the space around it.
    internal static (int Start, int Length) Range(string text, int column, string message)
    {
        static bool IsWord(char character) => char.IsLetterOrDigit(character) || character == '_';

        var first = text.Length - text.TrimStart().Length;
        var all = (first, text.Trim().Length);
        var at = column - 1;
        if (at > first && at < text.Length)
        {
            if (IsWord(text[at]))
            {
                int start = at, end = at;
                while (start > 0 && IsWord(text[start - 1]))
                    start--;
                while (end < text.Length && IsWord(text[end]))
                    end++;
                return (start, end - start);
            }
            if (!char.IsWhiteSpace(text[at]))
                return (at, 1);
        }
        foreach (Match quoted in Quoted.Matches(message))
        {
            // 'Shape::Area' is Area in the text.
            var name = quoted.Groups[1].Value;
            name = name[(name.LastIndexOf(':') + 1)..];
            if (name.Length == 0)
                continue;
            for (var found = text.IndexOf(name, StringComparison.Ordinal); found >= 0; found = text.IndexOf(name, found + 1, StringComparison.Ordinal))
            {
                if ((found == 0 || !IsWord(text[found - 1])) && (found + name.Length == text.Length || !IsWord(text[found + name.Length])))
                    return (found, name.Length);
            }
        }
        // The column is that of the first name of the line, which is as good as none.
        if (at == first && at < text.Length && IsWord(text[at]) && column > 1)
        {
            var end = at;
            while (end < text.Length && IsWord(text[end]))
                end++;
            return (at, end - at);
        }
        return all;
    }

    public KnownLayer Layer => KnownLayer.Selection;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (marks.Count == 0 || !textView.VisualLinesValid)
            return;
        foreach (var (start, end) in marks)
        {
            if (start.IsDeleted || end.IsDeleted || end.Offset <= start.Offset)
                continue;
            var segment = new TextSegment { StartOffset = start.Offset, EndOffset = end.Offset };
            foreach (var area in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
            {
                if (area.Width < 1)
                    continue;
                const double step = 2;
                var y = area.Bottom - 1;
                var geometry = new StreamGeometry();
                using (var context = geometry.Open())
                {
                    context.BeginFigure(new Point(area.Left, y), false, false);
                    var up = true;
                    for (var x = area.Left + step; x < area.Right + step; x += step, up = !up)
                        context.LineTo(new Point(Math.Min(x, area.Right), up ? y - step : y), true, false);
                }
                geometry.Freeze();
                drawingContext.DrawGeometry(null, Wave, geometry);
            }
        }
    }
}
