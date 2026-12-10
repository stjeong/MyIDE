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

internal enum PythonTokenKind { Name, Number, String, Comment, Operator }

// First: nothing but white space precedes it in its statement.
internal readonly record struct PythonToken(PythonTokenKind Kind, int Start, int Length, bool First)
{
    public int End => Start + Length;
}

internal static class PythonLexer
{
    public static List<PythonToken> Read(string text)
    {
        var tokens = new List<PythonToken>();
        int index = 0, depth = 0;
        bool first = true, continued = false;
        while (index < text.Length)
        {
            var character = text[index];
            if (character == '\n')
            {
                // Inside brackets, and after a backslash, the statement goes on.
                if (depth == 0 && !continued)
                    first = true;
                continued = false;
                index++;
                continue;
            }
            if (character == '\\')
            {
                continued = true;
                index++;
                continue;
            }
            if (char.IsWhiteSpace(character))
            {
                index++;
                continue;
            }

            var start = index;
            PythonTokenKind kind;
            if (character == '#')
            {
                while (index < text.Length && text[index] != '\n')
                    index++;
                kind = PythonTokenKind.Comment;
            }
            else if (QuoteAt(text, index) is var quote and >= 0)
            {
                index = StringEnd(text, quote);
                kind = PythonTokenKind.String;
            }
            else if (char.IsDigit(character) || character == '.' && index + 1 < text.Length && char.IsDigit(text[index + 1]))
            {
                var hex = character == '0' && index + 1 < text.Length && text[index + 1] is 'x' or 'X';
                index++;
                while (index < text.Length)
                {
                    var next = text[index];
                    if (char.IsLetterOrDigit(next) || next is '_' or '.' ||
                        next is '+' or '-' && !hex && text[index - 1] is 'e' or 'E')
                        index++;
                    else
                        break;
                }
                kind = PythonTokenKind.Number;
            }
            else if (IsWordStart(character))
            {
                while (index < text.Length && IsWord(text[index]))
                    index++;
                kind = PythonTokenKind.Name;
            }
            else
            {
                index++;
                if (character is '(' or '[' or '{')
                    depth++;
                else if (character is ')' or ']' or '}')
                    depth = Math.Max(0, depth - 1);
                kind = PythonTokenKind.Operator;
            }

            tokens.Add(new PythonToken(kind, start, index - start, first));
            if (kind != PythonTokenKind.Comment)
                first = false;
        }
        return tokens;
    }

    public static bool IsWordStart(char character) => char.IsLetter(character) || character == '_';

    public static bool IsWord(char character) => char.IsLetterOrDigit(character) || character == '_';

    // Where the quote of a string literal starting here is: after a prefix such as r, b, f or rb. -1 when none starts.
    public static int QuoteAt(string text, int index)
    {
        var quote = index;
        while (quote < text.Length && quote - index < 3 && "rRbBuUfFtT".Contains(text[quote]))
            quote++;
        return quote < text.Length && text[quote] is '"' or '\'' ? quote : -1;
    }

    private static int StringEnd(string text, int quote)
    {
        var mark = text[quote];
        var triple = quote + 2 < text.Length && text[quote + 1] == mark && text[quote + 2] == mark;
        var index = quote + (triple ? 3 : 1);
        while (index < text.Length)
        {
            var character = text[index];
            if (character == '\\')
            {
                // The escaped character, which for a line break may be two.
                index += index + 2 < text.Length && text[index + 1] == '\r' && text[index + 2] == '\n' ? 3 : 2;
                continue;
            }
            if (triple)
            {
                if (character == mark && index + 2 < text.Length && text[index + 1] == mark && text[index + 2] == mark)
                    return index + 3;
            }
            else if (character == mark)
                return index + 1;
            else if (character is '\n' or '\r')
                return index;
            index++;
        }
        return text.Length;
    }

    // Whether the literal has its closing quotes; one still being typed has not.
    public static bool IsClosed(string text, PythonToken token)
    {
        var quote = QuoteAt(text, token.Start);
        if (quote < 0)
            return true;
        var marks = quote + 2 < token.End && text[quote + 1] == text[quote] && text[quote + 2] == text[quote] ? 3 : 1;
        if (token.End - quote < 2 * marks)
            return false;
        for (var index = token.End - marks; index < token.End; index++)
        {
            if (text[index] != text[quote])
                return false;
        }
        return true;
    }
}

// Syntax colors and completion for a Python file. Which words are keywords, and which names are
// built in, depends on the Python version, which is the same for every open editor.
internal sealed class PythonEditorSupport
{
    private static readonly List<WeakReference<PythonEditorSupport>> Instances = [];
    private static Task<PythonLanguage> shared = Task.FromResult(PythonLanguage.Latest);

    private static readonly Regex ImportLine = new(@"^[ \t]*import[ \t]+(.+)$", RegexOptions.Multiline);
    private static readonly Regex FromLine = new(@"^[ \t]*from[ \t]+([\w.]+)[ \t]+import[ \t]+(.+)$", RegexOptions.Multiline);
    private static readonly Regex ImportedName = new(@"([\w.]+)(?:\s+as\s+(\w+))?");
    private static readonly Regex ModulePosition = new(@"^[ \t]*(?:import|from)[ \t]+$");

    private readonly TextEditor editor;
    private readonly string path;
    private readonly Colorizer colorizer;
    private PythonLanguage language = PythonLanguage.Latest;
    private CancellationTokenSource? pending;
    private CompletionWindow? popup;

    // Without completion only the syntax colors are added, as a read-only pane needs.
    public PythonEditorSupport(TextEditor editor, string path, bool completion = true)
    {
        this.editor = editor;
        this.path = path;
        colorizer = new Colorizer(this);
        editor.TextArea.TextView.LineTransformers.Add(colorizer);
        Instances.Add(new WeakReference<PythonEditorSupport>(this));
        _ = FollowAsync(shared);
        if (!completion)
            return;

        editor.TextArea.TextEntered += TextEntered;
        editor.TextArea.PreviewKeyDown += HandleKey;
        editor.TextArea.LostKeyboardFocus += (_, _) => pending?.Cancel();
    }

    public static bool Handles(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".py" or ".pyw" or ".pyi";

    // The version every Python editor goes by from now on, also those opened later.
    public static void SetLanguage(Task<PythonLanguage> language)
    {
        shared = language;
        Instances.RemoveAll(reference => !reference.TryGetTarget(out _));
        foreach (var reference in Instances.ToArray())
        {
            if (reference.TryGetTarget(out var support))
                _ = support.FollowAsync(language);
        }
    }

    private async Task FollowAsync(Task<PythonLanguage> task)
    {
        var value = await task;
        // Another version may have been chosen while this one was being found out.
        if (task != shared || ReferenceEquals(value, language))
            return;

        language = value;
        pending?.Cancel();
        popup?.Close();
        colorizer.Reset();
        editor.TextArea.TextView.Redraw();
    }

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
        else if (PythonLexer.IsWordStart(e.Text[0]))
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
        var current = language;
        try
        {
            var text = editor.Text;
            var start = offset;
            while (start > 0 && PythonLexer.IsWord(text[start - 1]))
                start--;
            // A number, as in 12 or 0x1F.
            if (start < offset && char.IsDigit(text[start]))
                return;

            var tokens = PythonLexer.Read(text);
            if (tokens.Any(item => item.Start < offset && (item.Kind == PythonTokenKind.Comment && offset <= item.End ||
                    item.Kind == PythonTokenKind.String &&
                        (offset < item.End || offset == item.End && !PythonLexer.IsClosed(text, item)))))
                return;

            IEnumerable<string> names;
            if (start > 0 && text[start - 1] == '.')
            {
                var end = start - 1;
                var begin = end;
                while (begin > 0 && (PythonLexer.IsWord(text[begin - 1]) || text[begin - 1] == '.'))
                    begin--;
                var receiver = text[begin..end];
                // 1. is a number; after a call or an index nothing is known about the value.
                if (receiver.Length > 0 && char.IsDigit(receiver[0]))
                    return;
                string[] members = [];
                if (receiver.Length > 0 && !receiver.StartsWith('.') && !receiver.Contains("..") &&
                    (begin == 0 || text[begin - 1] is not (')' or ']' or '}' or '"' or '\'')))
                    members = await current.MembersAsync(Resolve(receiver, text)).WaitAsync(token);
                if (!IsCurrent(version, offset))
                    return;
                names = members.Length > 0 ? members : AttributeNames(text, tokens, start);
            }
            else if (!explicitRequest && start == offset)
                return;
            else if (ModulePosition.IsMatch(text[editor.Document.GetLineByOffset(start).Offset..start]))
                names = current.Modules.Concat(NeighbourModules());
            else
                names = current.Keywords.Concat(current.SoftKeywords.Where(word => word != "_"))
                    .Concat(current.Builtins).Concat(Names(text, tokens, start));

            var sorted = names.Distinct(StringComparer.Ordinal)
                .OrderBy(name => name.StartsWith('_') ? 1 : 0).ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(name => name, StringComparer.Ordinal).ToArray();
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
            Trace.TraceWarning("Python completion failed: {0}", error);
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

    // "np.linalg" becomes "numpy.linalg" after "import numpy as np"; "path" becomes "os.path"
    // after "from os import path".
    private static string Resolve(string receiver, string text)
    {
        var dot = receiver.IndexOf('.');
        var head = dot < 0 ? receiver : receiver[..dot];
        string? module = null;
        foreach (Match line in ImportLine.Matches(text))
        {
            foreach (Match name in ImportedName.Matches(WithoutComment(line.Groups[1].Value)))
            {
                if (name.Groups[2].Success && name.Groups[2].Value == head)
                    module = name.Groups[1].Value;
            }
        }
        foreach (Match line in FromLine.Matches(text))
        {
            foreach (Match name in ImportedName.Matches(WithoutComment(line.Groups[2].Value)))
            {
                if ((name.Groups[2].Success ? name.Groups[2].Value : name.Groups[1].Value) == head)
                    module = $"{line.Groups[1].Value}.{name.Groups[1].Value}";
            }
        }
        return module is null ? receiver : module + (dot < 0 ? "" : receiver[dot..]);

        static string WithoutComment(string value) => value.IndexOf('#') is var comment and >= 0 ? value[..comment] : value;
    }

    // Names used in the file, other than the one being typed and those that are members of something.
    private static IEnumerable<string> Names(string text, List<PythonToken> tokens, int typing)
    {
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind == PythonTokenKind.Name && token.Start != typing && !IsMember(text, tokens, index))
                yield return text.Substring(token.Start, token.Length);
        }
    }

    // What the file itself uses as members, and the functions it defines: the best guess for a
    // value whose type is not known.
    private static IEnumerable<string> AttributeNames(string text, List<PythonToken> tokens, int typing)
    {
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (token.Kind != PythonTokenKind.Name || token.Start == typing || index == 0)
                continue;
            var previous = tokens[index - 1];
            if (IsMember(text, tokens, index) ||
                previous.Kind == PythonTokenKind.Name && text.AsSpan(previous.Start, previous.Length).SequenceEqual("def"))
                yield return text.Substring(token.Start, token.Length);
        }
    }

    private static bool IsMember(string text, List<PythonToken> tokens, int index) =>
        index > 0 && tokens[index - 1] is { Kind: PythonTokenKind.Operator } previous && text[previous.Start] == '.';

    // Modules and packages beside the file, which it can import by name.
    private IEnumerable<string> NeighbourModules()
    {
        try
        {
            if (Path.GetDirectoryName(path) is not { Length: > 0 } directory || !Directory.Exists(directory))
                return [];
            return Directory.EnumerateFiles(directory, "*.py").Select(Path.GetFileNameWithoutExtension)
                .Concat(Directory.EnumerateDirectories(directory)
                    .Where(folder => File.Exists(Path.Combine(folder, "__init__.py"))).Select(Path.GetFileName))
                .Where(name => name is { Length: > 0 } && PythonLexer.IsWordStart(name[0]) && name.All(PythonLexer.IsWord) &&
                    !StringComparer.OrdinalIgnoreCase.Equals(name, Path.GetFileNameWithoutExtension(path)))
                .Select(name => name!).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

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

    private enum Paint { Keyword, String, Number, Comment, Decorator }

    private sealed class Colorizer(PythonEditorSupport owner) : DocumentColorizingTransformer
    {
        private static readonly Regex Address = new(@"\bhttps?://[^\s""'<>)\]}]+", RegexOptions.IgnoreCase);
        private readonly List<(int Start, int End, Paint Paint)> spans = [];
        private ITextSourceVersion? version;

        public void Reset() => version = null;

        protected override void ColorizeLine(DocumentLine line)
        {
            var document = CurrentContext.Document;
            if (version is null || version.CompareAge(document.Version) != 0)
            {
                version = document.Version;
                Classify(document.Text, owner.language);
            }

            // The first span that reaches into the line; a string of several lines starts before it.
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
                var brush = spans[index].Paint switch
                {
                    Paint.Keyword => Theme.Keyword,
                    Paint.String => Theme.String,
                    Paint.Number => Theme.Number,
                    Paint.Comment => Theme.Comment,
                    _ => Theme.AttributeName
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

        private void Classify(string text, PythonLanguage language)
        {
            spans.Clear();
            var tokens = PythonLexer.Read(text);
            var decorator = false;
            for (var index = 0; index < tokens.Count; index++)
            {
                var token = tokens[index];
                Paint? paint = token.Kind switch
                {
                    PythonTokenKind.String => Paint.String,
                    PythonTokenKind.Number => Paint.Number,
                    PythonTokenKind.Comment => Paint.Comment,
                    _ => null
                };
                if (token.Kind == PythonTokenKind.Operator)
                {
                    // @name.name above a function or a class.
                    if (token.First && text[token.Start] == '@')
                    {
                        decorator = true;
                        paint = Paint.Decorator;
                    }
                    else if (text[token.Start] != '.')
                        decorator = false;
                }
                else if (token.Kind == PythonTokenKind.Name)
                {
                    var word = text.Substring(token.Start, token.Length);
                    if (decorator)
                        paint = Paint.Decorator;
                    else if (language.Keywords.Contains(word) ||
                             token.First && language.SoftKeywords.Contains(word) && IsSoftKeyword(word, index))
                        paint = Paint.Keyword;
                }
                else
                    decorator = false;

                if (paint is { } chosen)
                    spans.Add((token.Start, token.End, chosen));
            }

            // match, case, type and lazy are ordinary names except at the start of their own statements.
            bool IsSoftKeyword(string word, int index)
            {
                if (index + 1 >= tokens.Count || tokens[index + 1].First)
                    return false;
                var next = tokens[index + 1];
                var following = text.Substring(next.Start, next.Length);
                switch (word)
                {
                    case "match" or "case":
                        if (next.Kind == PythonTokenKind.Operator && following is "=" or "." or "," or ":" or ")" or "]")
                            return false;
                        for (var later = index + 1; later < tokens.Count && !tokens[later].First; later++)
                        {
                            if (tokens[later].Kind == PythonTokenKind.Operator && text[tokens[later].Start] == ':')
                                return true;
                        }
                        return false;
                    case "type":
                        return next.Kind == PythonTokenKind.Name && index + 2 < tokens.Count && !tokens[index + 2].First &&
                            tokens[index + 2].Kind == PythonTokenKind.Operator && text[tokens[index + 2].Start] is '=' or '[';
                    case "lazy":
                        return next.Kind == PythonTokenKind.Name && following is "import" or "from";
                    default:
                        return false;
                }
            }
        }
    }
}
