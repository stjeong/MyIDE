using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace MyIDE;

internal enum GoTokenKind { Name, Number, String, Comment, Operator }

internal readonly record struct GoToken(GoTokenKind Kind, int Start, int Length)
{
    public int End => Start + Length;
}

internal static class GoLexer
{
    public static bool IsWordStart(char character) => char.IsLetter(character) || character == '_';

    public static bool IsWord(char character) => char.IsLetterOrDigit(character) || character == '_';

    public static List<GoToken> Read(string text)
    {
        var tokens = new List<GoToken>();
        var index = 0;
        while (index < text.Length)
        {
            var character = text[index];
            var start = index;
            if (char.IsWhiteSpace(character))
            {
                index++;
                continue;
            }
            if (character == '/' && index + 1 < text.Length && text[index + 1] == '/')
            {
                while (index < text.Length && text[index] != (char)10)
                    index++;
                tokens.Add(new GoToken(GoTokenKind.Comment, start, index - start));
            }
            else if (character == '/' && index + 1 < text.Length && text[index + 1] == '*')
            {
                var end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                index = end < 0 ? text.Length : end + 2;
                tokens.Add(new GoToken(GoTokenKind.Comment, start, index - start));
            }
            else if (character == '`')
            {
                var end = text.IndexOf('`', index + 1);
                index = end < 0 ? text.Length : end + 1;
                tokens.Add(new GoToken(GoTokenKind.String, start, index - start));
            }
            else if (character is '"' or (char)39)
            {
                // Ends at its quote or, when that is missing, with the line.
                index++;
                while (index < text.Length && text[index] != character && text[index] != (char)10)
                    index += text[index] == (char)92 && index + 1 < text.Length ? 2 : 1;
                if (index < text.Length && text[index] == character)
                    index++;
                index = Math.Min(index, text.Length);
                tokens.Add(new GoToken(GoTokenKind.String, start, index - start));
            }
            else if (char.IsDigit(character) || character == '.' && index + 1 < text.Length && char.IsDigit(text[index + 1]))
            {
                index++;
                while (index < text.Length && (IsWord(text[index]) || text[index] == '.' ||
                           text[index] is '+' or '-' && text[index - 1] is 'e' or 'E' or 'p' or 'P'))
                    index++;
                tokens.Add(new GoToken(GoTokenKind.Number, start, index - start));
            }
            else if (IsWordStart(character))
            {
                while (index < text.Length && IsWord(text[index]))
                    index++;
                tokens.Add(new GoToken(GoTokenKind.Name, start, index - start));
            }
            else
            {
                index++;
                tokens.Add(new GoToken(GoTokenKind.Operator, start, 1));
            }
        }
        return tokens;
    }

    // Whether the string has its closing quote, so that what follows it is code again.
    public static bool IsClosed(string text, GoToken token) =>
        token.Length >= 2 && text[token.End - 1] == text[token.Start] &&
        (text[token.Start] == '`' || token.Length == 2 || text[token.End - 2] != (char)92 || token.Length >= 3 && text[token.End - 3] == (char)92);
}

// What the go tool knows: the exported names of a package, asked for once per package.
internal static class GoLanguage
{
    public static readonly HashSet<string> Keywords =
    [
        "break", "case", "chan", "const", "continue", "default", "defer", "else", "fallthrough", "for", "func", "go", "goto",
        "if", "import", "interface", "map", "package", "range", "return", "select", "struct", "switch", "type", "var"
    ];

    public static readonly string[] Builtins =
    [
        "any", "bool", "byte", "comparable", "complex64", "complex128", "error", "float32", "float64", "int", "int8", "int16",
        "int32", "int64", "rune", "string", "uint", "uint8", "uint16", "uint32", "uint64", "uintptr", "true", "false", "iota",
        "nil", "append", "cap", "clear", "close", "complex", "copy", "delete", "imag", "len", "make", "max", "min", "new",
        "panic", "print", "println", "real", "recover"
    ];

    private static readonly Regex Declaration = new(@"^\s*(?:func|type|var|const)\s+([A-Z]\w*)", RegexOptions.Multiline);
    private static readonly ConcurrentDictionary<string, Task<string[]>> Members = new(StringComparer.Ordinal);

    // The go command the run configuration in use names; "go" is the one of the PATH.
    public static string Executable { get; set; } = "go";

    // directory: where the asking file is, for the packages of its own module.
    public static Task<string[]> MembersAsync(string package, string directory) =>
        Members.GetOrAdd($"{Executable}|{directory}|{package}", _ => Task.Run(() => Read(package, directory)));

    private static string[] Read(string package, string directory)
    {
        try
        {
            var start = new ProcessStartInfo(Executable)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Directory.Exists(directory) ? directory : Environment.SystemDirectory
            };
            start.ArgumentList.Add("doc");
            start.ArgumentList.Add("-short");
            start.ArgumentList.Add(package);
            using var process = Process.Start(start);
            if (process is null)
                return [];
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(8000))
            {
                process.Kill(true);
                return [];
            }
            return [.. Declaration.Matches(output.Result).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal)];
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or AggregateException)
        {
            Trace.TraceWarning("Could not ask go about {0}: {1}", package, error.Message);
            return [];
        }
    }
}

// Syntax colors and completion for a Go file.
internal sealed class GoEditorSupport
{
    private static readonly Regex Import = new(@"(?:^|[\s(;])(?:([\w.]+)\s+)?""([^""\s]+)""");
    private static readonly Regex ImportBlock = new(@"\bimport\s*(?:\(([^)]*)\)|((?:[\w.]+\s+)?""[^""\n]*""))");

    private readonly TextEditor editor;
    private readonly string path;
    private CancellationTokenSource? pending;
    private CompletionWindow? popup;

    // Without completion only the syntax colors are added, as a read-only pane needs.
    public GoEditorSupport(TextEditor editor, string path, bool completion = true)
    {
        this.editor = editor;
        this.path = path;
        editor.TextArea.TextView.LineTransformers.Add(new Colorizer());
        if (!completion)
            return;

        editor.TextArea.TextEntered += TextEntered;
        editor.TextArea.PreviewKeyDown += HandleKey;
        editor.TextArea.LostKeyboardFocus += (_, _) => pending?.Cancel();
    }

    public static bool Handles(string path) => Path.GetExtension(path).Equals(".go", StringComparison.OrdinalIgnoreCase);

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.J && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            popup?.Close();
            _ = ShowCompletionAsync(explicitRequest: true);
        }
        else if (e.Key == Key.Escape)
        {
            pending?.Cancel();
        }
    }

    private void TextEntered(object sender, TextCompositionEventArgs e)
    {
        if (e.Text.Length != 1)
            return;

        if (e.Text[0] == '.')
        {
            popup?.Close();
            _ = ShowCompletionAsync(explicitRequest: false);
        }
        else if (GoLexer.IsWordStart(e.Text[0]))
        {
            // An open list narrows itself down as the word is typed.
            if (popup is null)
                _ = ShowCompletionAsync(explicitRequest: false);
        }
        else if (!char.IsDigit(e.Text[0]))
        {
            pending?.Cancel();
        }
    }

    private async Task ShowCompletionAsync(bool explicitRequest)
    {
        pending?.Cancel();
        using var request = new CancellationTokenSource();
        pending = request;
        var token = request.Token;
        var offset = editor.CaretOffset;
        var version = editor.Document.Version;
        try
        {
            var text = editor.Text;
            var start = offset;
            while (start > 0 && GoLexer.IsWord(text[start - 1]))
                start--;
            // A number, as in 12 or 0x1F.
            if (start < offset && char.IsDigit(text[start]))
                return;

            var tokens = GoLexer.Read(text);
            if (tokens.Any(item => item.Start < offset && (item.Kind == GoTokenKind.Comment && offset <= item.End ||
                    item.Kind == GoTokenKind.String && (offset < item.End || offset == item.End && !GoLexer.IsClosed(text, item)))))
                return;

            IEnumerable<string> names;
            if (start > 0 && text[start - 1] == '.')
            {
                var end = start - 1;
                var begin = end;
                while (begin > 0 && GoLexer.IsWord(text[begin - 1]))
                    begin--;
                var receiver = text[begin..end];
                // 1. is a number; after a call or an index nothing is known about the value.
                if (receiver.Length == 0 || char.IsDigit(receiver[0]))
                    return;
                string[] members = [];
                if ((begin == 0 || text[begin - 1] != '.') && Imports(text).TryGetValue(receiver, out var package))
                    members = await GoLanguage.MembersAsync(package, Path.GetDirectoryName(path) ?? "").WaitAsync(token);
                if (!IsCurrent(version, offset))
                    return;
                names = members.Length > 0 ? members : MemberNames(text, tokens, start);
            }
            else if (!explicitRequest && start == offset)
                return;
            else
                names = GoLanguage.Keywords.Concat(GoLanguage.Builtins).Concat(Imports(text).Keys).Concat(Names(text, tokens, start));

            var sorted = names.Where(name => name is not ("_" or ".")).Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ThenBy(name => name, StringComparer.Ordinal).ToArray();
            popup?.Close();
            if (sorted.Length == 0)
                return;

            var window = new CompletionWindow(editor.TextArea) { StartOffset = start, EndOffset = offset, MaxHeight = 320 };
            foreach (var name in sorted)
                window.CompletionList.CompletionData.Add(new Suggestion(name));
            window.Closed += (_, _) => popup = null;
            popup = window;
            window.Show();
            window.CompletionList.SelectItem(text[start..offset]);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("Go completion failed: {0}", error);
        }
        finally
        {
            if (pending == request)
                pending = null;
        }
    }

    private bool IsCurrent(ITextSourceVersion version, int offset) =>
        editor.TextArea.IsKeyboardFocusWithin && editor.SelectionLength == 0 &&
        editor.CaretOffset == offset && version.CompareAge(editor.Document.Version) == 0;

    // The name each imported package goes by in the file, and its import path: "fmt" for "fmt",
    // "rand" for "math/rand", "x" for x "some/package".
    private static Dictionary<string, string> Imports(string text)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match block in ImportBlock.Matches(text))
        {
            foreach (Match item in Import.Matches(block.Groups[1].Success ? block.Groups[1].Value : block.Groups[2].Value))
            {
                var package = item.Groups[2].Value;
                var name = item.Groups[1].Success ? item.Groups[1].Value : package[(package.LastIndexOf('/') + 1)..];
                // A version at the end is not the name: "example.com/thing/v2" is thing.
                if (!item.Groups[1].Success && Regex.IsMatch(name, @"^v\d+$") && package.Contains('/'))
                    name = package.TrimEnd('/').Split('/')[^2];
                found[name] = package;
            }
        }
        return found;
    }

    // Names used in the file, other than the one being typed and those that are members of something.
    private static IEnumerable<string> Names(string text, List<GoToken> tokens, int typing)
    {
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind == GoTokenKind.Name && token.Start != typing && !IsMember(text, tokens, index))
                yield return text.Substring(token.Start, token.Length);
        }
    }

    // What the file itself uses as members: the best guess for a value whose type is not known.
    private static IEnumerable<string> MemberNames(string text, List<GoToken> tokens, int typing)
    {
        for (var index = 1; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind == GoTokenKind.Name && token.Start != typing && IsMember(text, tokens, index))
                yield return text.Substring(token.Start, token.Length);
        }
    }

    private static bool IsMember(string text, List<GoToken> tokens, int index) =>
        index > 0 && tokens[index - 1] is { Kind: GoTokenKind.Operator } previous && text[previous.Start] == '.';

    private sealed class Suggestion(string text) : ICompletionData
    {
        public ImageSource? Image => null;
        public string Text => text;
        public object Content => text;
        public object? Description => null;
        public double Priority => 0;
        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs) =>
            textArea.Document.Replace(completionSegment, text);
    }

    private sealed class Colorizer : DocumentColorizingTransformer
    {
        private static readonly Regex Address = new(@"\bhttps?://[^\s""'<>)\]}`]+", RegexOptions.IgnoreCase);
        private readonly List<(int Start, int End, GoTokenKind Kind)> spans = [];
        private ITextSourceVersion? version;

        protected override void ColorizeLine(DocumentLine line)
        {
            var document = CurrentContext.Document;
            if (version is null || version.CompareAge(document.Version) != 0)
            {
                version = document.Version;
                var text = document.Text;
                spans.Clear();
                foreach (var token in GoLexer.Read(text))
                {
                    if (token.Kind is GoTokenKind.String or GoTokenKind.Number or GoTokenKind.Comment ||
                        token.Kind == GoTokenKind.Name && GoLanguage.Keywords.Contains(text.Substring(token.Start, token.Length)))
                        spans.Add((token.Start, token.End, token.Kind));
                }
            }

            // The first span that reaches into the line; a comment of several lines starts before it.
            int low = 0, high = spans.Count;
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (spans[middle].End <= line.Offset)
                    low = middle + 1;
                else
                    high = middle;
            }
            for (var index = low; index < spans.Count && spans[index].Start < line.EndOffset; index++)
            {
                var brush = spans[index].Kind switch
                {
                    GoTokenKind.String => Theme.String,
                    GoTokenKind.Number => Theme.Number,
                    GoTokenKind.Comment => Theme.Comment,
                    _ => Theme.Keyword
                };
                Apply(spans[index].Start, spans[index].End, line, brush);
            }

            // Last, so an address keeps its color inside a string or a comment.
            foreach (Match address in Address.Matches(document.GetText(line)))
                Apply(line.Offset + address.Index, line.Offset + address.Index + address.Length, line, Theme.Url);
        }

        private void Apply(int start, int end, DocumentLine line, Brush brush)
        {
            start = Math.Max(start, line.Offset);
            end = Math.Min(end, line.EndOffset);
            if (start < end)
                ChangeLinePart(start, end, element => element.TextRunProperties.SetForegroundBrush(brush));
        }
    }
}
