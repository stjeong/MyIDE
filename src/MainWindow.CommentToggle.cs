using System.IO;
using System.Windows.Input;
using ICSharpCode.AvalonEdit;

namespace MyIDE;

// Ctrl+K, C: what is selected in the editor becomes a comment, and what is a comment becomes
// code again. Whole lines, or the line of the caret when nothing is selected, get the mark of a
// line comment before them; a part of one line is put between the marks of a block comment.
public partial class MainWindow
{
    private TextEditor? commentChord;

    private static (string? Line, string? Open, string? Close) CommentMarks(string path)
    {
        var name = Path.GetFileName(path).ToLowerInvariant();
        return Path.GetExtension(name) switch
        {
            ".cs" or ".c" or ".cpp" or ".cc" or ".cxx" or ".c++" or ".h" or ".hpp" or ".hxx" or ".hh" or ".inl" or ".ipp" or ".ixx" or ".cppm"
                or ".go" or ".js" or ".jsx" or ".ts" or ".tsx" or ".mjs" or ".cjs" or ".java" or ".kt" or ".rs" or ".swift" or ".idl" or ".rc"
                or ".jsonc" or ".json" or ".fx" or ".hlsl" or ".glsl" or ".scss" or ".less" or ".php" or ".dart" or ".fs" or ".m" or ".mm"
                => ("//", "/*", "*/"),
            ".css" => (null, "/*", "*/"),
            ".py" or ".pyw" or ".toml" or ".yaml" or ".yml" or ".sh" or ".bash" or ".ps1" or ".psm1" or ".psd1" or ".rb" or ".pl" or ".cmake"
                or ".gitignore" or ".gitattributes" or ".editorconfig" or ".dockerfile" or ".mk" or ".r" or ".conf" or ".properties"
                => ("#", null, null),
            ".sql" or ".lua" => ("--", "/*", "*/"),
            ".ini" or ".def" or ".asm" or ".reg" or ".inf" => (";", null, null),
            ".vb" or ".vbs" or ".bas" => ("'", null, null),
            ".bat" or ".cmd" => ("rem ", null, null),
            ".xml" or ".xaml" or ".html" or ".htm" or ".xhtml" or ".svg" or ".config" or ".resx" or ".props" or ".targets" or ".nuspec"
                or ".manifest" or ".xsl" or ".xslt" or ".xsd" or ".wxs" or ".plist" or ".md" or ".vsixmanifest" or ".filters" or ".user"
                => (null, "<!--", "-->"),
            var extension when extension.EndsWith("proj", StringComparison.Ordinal) => (null, "<!--", "-->"),
            _ when name is "cmakelists.txt" or "dockerfile" or "makefile" => ("#", null, null),
            _ => (null, null, null)
        };
    }

    // True: the key was Ctrl+K, or the one that follows it.
    private bool HandleCommentKey(TextEditor editor, string path, KeyEventArgs e)
    {
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
            or Key.None or Key.DeadCharProcessed or Key.HangulMode or Key.HanjaMode)
            return false;
        var modifiers = Keyboard.Modifiers;
        if (ReferenceEquals(commentChord, editor))
        {
            commentChord = null;
            e.Handled = true;
            if (key == Key.C && modifiers is ModifierKeys.None or ModifierKeys.Control)
                ToggleComment(editor, path);
            else if (key == Key.Escape)
                Status.Text = "준비";
            else
                Status.Text = $"(Ctrl+K, {key}) 키 조합에 해당하는 명령이 없습니다.";
            return true;
        }
        commentChord = null;
        if (key != Key.K || modifiers != ModifierKeys.Control || editor.IsReadOnly)
            return false;
        commentChord = editor;
        e.Handled = true;
        Status.Text = "(Ctrl+K) 키를 눌렀습니다. 두 번째 키를 기다리는 중…";
        return true;
    }

    private void ToggleComment(TextEditor editor, string path)
    {
        var (mark, open, close) = CommentMarks(path);
        if (mark is null && open is null)
        {
            Status.Text = $"{Path.GetFileName(path)} · 이 파일 형식의 주석 표시를 알지 못합니다.";
            return;
        }
        var document = editor.Document;
        int start = editor.SelectionStart, length = editor.SelectionLength;
        var first = document.GetLineByOffset(start);
        var last = document.GetLineByOffset(start + length);
        // A selection that ends where a line begins does not have that line in it.
        if (length > 0 && last.LineNumber > first.LineNumber && start + length == last.Offset)
            last = last.PreviousLine;
        var selected = length > 0 ? document.GetText(start, length) : "";
        // A part of one line, or a language without line comments: between the marks of a block.
        var part = length > 0 && first == last &&
                   (document.GetText(first.Offset, start - first.Offset).Trim().Length > 0 ||
                    document.GetText(start + length, first.EndOffset - start - length).Trim().Length > 0);
        var commented = false;
        document.BeginUpdate();
        try
        {
            if (open is not null && (part || mark is null))
            {
                // Without a selection, the line of the caret; and whole lines without the space around them.
                if (length == 0 || !part)
                {
                    var from = first.Offset + (document.GetText(first).Length - document.GetText(first).TrimStart().Length);
                    var to = last.Offset + document.GetText(last).TrimEnd().Length;
                    if (to <= from)
                        return;
                    (start, length) = (from, to - from);
                    selected = document.GetText(start, length);
                }
                var inner = selected.Trim();
                if (inner.Length >= open.Length + close!.Length && inner.StartsWith(open, StringComparison.Ordinal) && inner.EndsWith(close, StringComparison.Ordinal))
                {
                    var lead = selected.Length - selected.TrimStart().Length;
                    var body = inner[open.Length..^close.Length];
                    var text = selected[..lead] + (open.Length > 2 ? StripSpace(body) : body) + selected[(lead + inner.Length)..];
                    document.Replace(start, length, text);
                    editor.Select(start, text.Length);
                }
                else
                {
                    var space = open.Length > 2 ? " " : "";
                    var text = open + space + selected + space + close;
                    document.Replace(start, length, text);
                    editor.Select(start, text.Length);
                    commented = true;
                }
            }
            else
            {
                var lines = new List<ICSharpCode.AvalonEdit.Document.DocumentLine>();
                for (var line = first; line is not null && line.LineNumber <= last.LineNumber; line = line.NextLine)
                    lines.Add(line);
                var written = lines.Where(line => document.GetText(line).Trim().Length > 0).ToList();
                if (written.Count == 0)
                    return;
                var sign = mark!.TrimEnd();
                static int Indent(string text) => text.Length - text.TrimStart().Length;
                if (written.All(line => document.GetText(line).TrimStart().StartsWith(sign, StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var line in written)
                    {
                        var text = document.GetText(line);
                        var at = Indent(text);
                        var size = string.Compare(text, at, mark, 0, mark.Length, StringComparison.OrdinalIgnoreCase) == 0 ? mark.Length : sign.Length;
                        document.Remove(line.Offset + at, size);
                    }
                }
                else
                {
                    // All at the same column, that of the line that begins furthest to the left.
                    var column = written.Min(line => Indent(document.GetText(line)));
                    foreach (var line in written)
                        document.Insert(line.Offset + column, mark);
                    commented = true;
                }
                if (length > 0)
                    editor.Select(first.Offset, last.EndOffset - first.Offset);
            }
        }
        finally
        {
            document.EndUpdate();
        }
        Status.Text = commented ? "주석으로 바꿨습니다." : "주석을 해제했습니다.";

        // The one space that was put inside each mark.
        static string StripSpace(string text)
        {
            if (text.StartsWith(' '))
                text = text[1..];
            return text.EndsWith(' ') ? text[..^1] : text;
        }
    }
}
