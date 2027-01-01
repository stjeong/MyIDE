using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MyIDE;

// What a name is, shown when the mouse rests on it: how it is declared, where, and the comment
// written above the declaration.
internal sealed partial class CppEditorSupport
{
    private static readonly TimeSpan HoverWait = TimeSpan.FromSeconds(0.5);

    private sealed record HoverInfo(string Signature, string Place, string Comment);

    private void WatchHover()
    {
        var view = editor.TextArea.TextView;
        var timer = new DispatcherTimer { Interval = HoverWait };
        ToolTip? balloon = null;
        (int Start, int Length) waiting = (0, 0), shown = (0, 0);
        var asked = 0;

        // While a program is stopped in the debugger the mouse shows values instead.
        static bool Suppressed() => CSharpEditorSupport.HoverSuppressed?.Invoke() == true;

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
            if (Suppressed() || e.LeftButton == MouseButtonState.Pressed)
            {
                if (balloon is not null || timer.IsEnabled)
                    Close();
                return;
            }
            var range = NameAt(e.GetPosition(view));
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
            if (range.Length == 0 || range.Start + range.Length > editor.Document.TextLength)
                return;
            var turn = ++asked;
            HoverInfo? info;
            try
            {
                info = await DescribeAsync(range.Start, range.Start + range.Length);
            }
            catch (Exception error)
            {
                Trace.TraceWarning("C++ hover failed: {0}", error);
                return;
            }
            // The mouse went elsewhere meanwhile, or a key was pressed.
            if (info is null || turn != asked || !view.IsMouseOver || Suppressed())
                return;

            var content = new StackPanel { MaxWidth = 720 };
            content.Children.Add(new TextBlock
            {
                Text = info.Signature, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 13
            });
            if (info.Place.Length > 0)
                content.Children.Add(new TextBlock { Text = info.Place, Margin = new Thickness(0, 4, 0, 0), Opacity = 0.7 });
            if (info.Comment.Length > 0)
                content.Children.Add(new TextBlock
                {
                    Text = info.Comment.Length > 2000 ? info.Comment[..2000] + "…" : info.Comment, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0), Foreground = Theme.Comment
                });
            balloon = new ToolTip
            {
                Content = content, PlacementTarget = view, Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse,
                VerticalOffset = 18, StaysOpen = true, IsOpen = true
            };
            shown = range;
            waiting = (0, 0);
        };
    }

    // The name the point is on. Length 0: there is none.
    private (int Start, int Length) NameAt(Point point)
    {
        var view = editor.TextArea.TextView;
        if (view.GetPositionFloor(point + view.ScrollOffset) is not { } position)
            return (0, 0);
        var document = editor.Document;
        var offset = document.GetOffset(position.Location);
        if (offset >= document.TextLength || !CppLexer.IsWord(document.GetCharAt(offset)))
            return (0, 0);
        // Behind the end of a line the last place of the line is given: the mouse is not on it.
        var line = view.GetVisualLine(position.Line);
        if (line is not null && point.X + view.ScrollOffset.X >
            line.GetVisualPosition(line.VisualLengthWithEndOfLineMarker, ICSharpCode.AvalonEdit.Rendering.VisualYPosition.LineTop).X)
            return (0, 0);
        int start = offset, end = offset;
        while (start > 0 && CppLexer.IsWord(document.GetCharAt(start - 1)))
            start--;
        while (end < document.TextLength && CppLexer.IsWord(document.GetCharAt(end)))
            end++;
        return char.IsDigit(document.GetCharAt(start)) ? (0, 0) : (start, end - start);
    }

    private async Task<HoverInfo?> DescribeAsync(int start, int end)
    {
        var text = editor.Text;
        await RequestIndex();
        var file = path;
        return await Task.Run(() =>
        {
            var word = text[start..end];
            var context = new CppContext(text);
            // Inside a comment or a string there are no names.
            var token = context.TokenBefore(end);
            if (token < 0 || !context.IsName(token) || context.Tokens[token].Start != start)
                return null;
            var (local, candidates) = Lookup(context, word, start, end);
            // A name that a header defines with #define is replaced before the compiler reads the
            // line, also where it looks like a variable of the function, as "small" of rpcndr.h:
            // then the definition is what is told.
            var macros = CppIndex.Find(word).Where(found => found.Symbol.Kind == CppSymbolKind.Macro).ToList();
            if (macros.Count > 0)
            {
                local = -1;
                candidates = macros;
            }
            if (local >= 0)
            {
                var at = context.Tokens[local].Start;
                return new HoverInfo("(지역 변수) " + LocalDeclaration(text, at, word.Length), $"{LineOf(text, at)}행", "");
            }
            bool Here((string File, CppSymbol Symbol) found) =>
                found.Symbol.Start == start && StringComparer.OrdinalIgnoreCase.Equals(found.File, file);
            // On the declaration of a local variable itself, which the index does not hold.
            if (macros.Count == 0 && !candidates.Any(Here) && context.LocalDeclaration(word, token) == token)
                return new HoverInfo("(지역 변수) " + LocalDeclaration(text, start, word.Length), $"{LineOf(text, start)}행", "");
            if (candidates.Count == 0)
                return null;

            // The declaration the mouse is on tells of itself; a use, of the declaration of a
            // function or variable, which is where it is described, and of the definition of a type.
            var ordered = candidates.OrderBy(found => Here(found) ? 0 : 1)
                .ThenBy(found => found.Symbol.Kind == CppSymbolKind.Macro ? 1 : 0)
                .ThenBy(found => found.Symbol.IsDefinition == found.Symbol.Kind is not (CppSymbolKind.Function or CppSymbolKind.Variable) ? 0 : 1)
                .ToList();
            var best = ordered[0];
            var texts = new Dictionary<string, string[]?>(StringComparer.OrdinalIgnoreCase);
            var comment = "";
            // The comment may be at the other of declaration and definition.
            foreach (var found in ordered.Where(found => found.Symbol.Kind == best.Symbol.Kind && found.Symbol.Scope == best.Symbol.Scope).Take(4))
            {
                if (!texts.TryGetValue(found.File, out var lines))
                    texts[found.File] = lines = Lines(found.File, file, text);
                if (lines is not null && (comment = CommentAt(lines, found.Symbol.Line - 1)).Length > 0)
                    break;
            }
            var symbol = best.Symbol;
            var signature = symbol.Signature.Length > 0 ? symbol.Signature : symbol.Name;
            if (symbol.Kind == CppSymbolKind.Macro && !signature.TrimStart().StartsWith('#'))
                signature = "#define " + signature;
            var place = $"{Path.GetFileName(best.File)} · {symbol.Line}행" + (symbol.Scope.Length > 0 ? $" · {symbol.Scope}" : "");
            return new HoverInfo(signature, place, comment);
        });
    }

    private static int LineOf(string text, int offset)
    {
        var line = 1;
        for (var index = 0; index < offset && index < text.Length; index++)
        {
            if (text[index] == '\n')
                line++;
        }
        return line;
    }

    // How a local variable or parameter is declared: its type and name, from where the
    // declaration begins.
    private static string LocalDeclaration(string text, int name, int length)
    {
        int from = name, round = 0, angle = 0;
        while (from > 0 && name - from < 200)
        {
            var character = text[from - 1];
            if (character is ';' or '{' or '}' || character == '(' && round == 0 || character == ',' && round == 0 && angle == 0)
                break;
            if (character == ')')
                round++;
            else if (character == '(')
                round--;
            else if (character == '>')
                angle++;
            else if (character == '<' && angle > 0)
                angle--;
            from--;
        }
        var declaration = string.Join(' ', text[from..(name + length)].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (declaration.Length > length)
            return declaration;
        // One of several of a declaration, as b of "int a, b;": the line says the type.
        int first = name, last = name;
        while (first > 0 && text[first - 1] != '\n')
            first--;
        while (last < text.Length && text[last] is not ('\r' or '\n'))
            last++;
        return text[first..last].Trim();
    }

    private static string[]? Lines(string file, string current, string currentText)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(file, current))
            return currentText.Split('\n');
        try
        {
            if (new FileInfo(file).Length > 8 * 1024 * 1024)
                return null;
            return EditorFile.Decode(File.ReadAllBytes(file))?.Text.Split('\n');
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    // The comment of the declaration at the line: the lines of comment right above it, else the
    // one that follows it on its line.
    private static string CommentAt(string[] lines, int index)
    {
        if (index < 0 || index >= lines.Length)
            return "";
        var above = index - 1;
        // "template <class T>" stands between the comment and the name.
        while (above >= 0 && index - above <= 3 && lines[above].TrimStart().StartsWith("template", StringComparison.Ordinal))
            above--;
        var collected = new List<string>();
        if (above >= 0 && lines[above].TrimStart().StartsWith("//", StringComparison.Ordinal))
        {
            for (; above >= 0 && lines[above].TrimStart().StartsWith("//", StringComparison.Ordinal) && collected.Count < 60; above--)
                collected.Insert(0, lines[above].Trim().TrimStart('/').TrimStart('!', '<').Trim());
        }
        else if (above >= 0 && lines[above].TrimEnd().EndsWith("*/", StringComparison.Ordinal))
        {
            for (; above >= 0 && collected.Count < 60; above--)
            {
                var line = lines[above].Trim();
                var opens = line.IndexOf("/*", StringComparison.Ordinal);
                if (opens >= 0)
                    line = line[(opens + 2)..];
                if (line.EndsWith("*/", StringComparison.Ordinal))
                    line = line[..^2];
                collected.Insert(0, line.Trim().TrimStart('*', '!').Trim());
                if (opens >= 0)
                    break;
            }
            // The comment does not begin within those lines: it is not one of this declaration.
            if (above < 0 || collected.Count >= 60 && !lines[Math.Max(above, 0)].Contains("/*"))
                collected.Clear();
        }
        if (collected.Count == 0)
        {
            var own = lines[index];
            var trailing = own.LastIndexOf("//", StringComparison.Ordinal);
            // Not the slashes of an address in a string.
            if (trailing > 0 && own[..trailing].Trim().Length > 0 && own[trailing - 1] != ':' && own[..trailing].Count(c => c == '"') % 2 == 0)
                collected.Add(own[(trailing + 2)..].TrimStart('/', '!', '<').Trim());
        }
        while (collected.Count > 0 && collected[0].Length == 0)
            collected.RemoveAt(0);
        while (collected.Count > 0 && collected[^1].Length == 0)
            collected.RemoveAt(collected.Count - 1);
        return string.Join('\n', collected);
    }
}
