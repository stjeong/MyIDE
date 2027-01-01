using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace MyIDE;

// Syntax colors, completion and "go to definition" for a C or C++ file. The words that count as
// keywords are those of a standard: the newest, or the one the project of the file compiles it with.
internal sealed partial class CppEditorSupport
{
    private const int MaximumSuggestions = 300;
    private static readonly ConditionalWeakTable<TextEditor, CppEditorSupport> Known = [];

    // The C and C++ files of the open projects, asked for on the thread of the window.
    public static Func<IReadOnlyList<string>>? ProjectFiles { get; set; }

    private readonly TextEditor editor;
    private readonly string path;
    private readonly bool completion;
    private readonly Colorizer colorizer;
    private readonly DispatcherTimer reread;
    private IReadOnlyList<string> includeDirectories = [];
    private Task<CppProjectInfo?>? project;
    private CancellationTokenSource? pending;
    private CompletionWindow? popup;
    private bool popupIncomplete;

    public CppStandard Standard { get; private set; }
    public event Action? StandardChanged;

    // Without completion only the syntax colors are added, as a read-only pane needs.
    public CppEditorSupport(TextEditor editor, string path, bool completion = true)
    {
        this.editor = editor;
        this.path = path;
        this.completion = completion;
        Standard = CppLanguage.Latest(CppLanguage.IsC(path));
        colorizer = new Colorizer(this);
        editor.TextArea.TextView.LineTransformers.Add(colorizer);
        Known.AddOrUpdate(editor, this);
        reread = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        reread.Tick += (_, _) =>
        {
            reread.Stop();
            _ = RequestIndex();
        };
        if (!completion)
            return;

        editor.TextArea.TextEntered += TextEntered;
        editor.TextArea.PreviewKeyDown += HandleKey;
        editor.TextArea.LostKeyboardFocus += (_, _) => pending?.Cancel();
        editor.Document.Changed += (_, _) =>
        {
            reread.Stop();
            reread.Start();
        };
        editor.Loaded += (_, _) => _ = RequestIndex();
        WatchHover();
    }

    public static bool Handles(string path) => CppLanguage.Handles(path);

    public static CppEditorSupport? Of(TextEditor editor) => Known.TryGetValue(editor, out var support) ? support : null;

    // What the project of the file says of it; null when the file is in no C++ project.
    public async void SetProject(Task<CppProjectInfo?>? task)
    {
        project = task;
        CppProjectInfo? info = null;
        try
        {
            if (task is not null)
                info = await task;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Trace.TraceWarning("C++ project settings: {0}", error.Message);
        }
        if (project != task)
            return;
        includeDirectories = info?.IncludeDirectories ?? [];
        var standard = info?.StandardOf(path) ?? CppLanguage.Latest(CppLanguage.IsC(path));
        if (standard != Standard)
        {
            Standard = standard;
            colorizer.Reset();
            editor.TextArea.TextView.Redraw();
            StandardChanged?.Invoke();
        }
        if (completion)
            _ = RequestIndex();
    }

    // Has the file as it is in the editor, the other files of the projects and their headers read.
    public Task RequestIndex()
    {
        IReadOnlyList<string> others;
        try
        {
            others = ProjectFiles?.Invoke() ?? [];
        }
        catch (InvalidOperationException)
        {
            others = [];
        }
        return CppIndex.RequestAsync(path, editor.Text, includeDirectories,
            [.. others.Where(other => !StringComparer.OrdinalIgnoreCase.Equals(other, path))]);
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

        var offset = editor.CaretOffset;
        var before = offset >= 2 ? editor.Document.GetCharAt(offset - 2) : '\0';
        if (e.Text[0] == '.' || e.Text[0] == '>' && before == '-' || e.Text[0] == ':' && before == ':')
        {
            popup?.Close();
            _ = ShowCompletionAsync(explicitRequest: false);
        }
        else if (CppLexer.IsWordStart(e.Text[0]))
        {
            // An open list narrows itself down as the word is typed; one that was cut off is made anew.
            if (popup is null || popupIncomplete)
            {
                popup?.Close();
                _ = ShowCompletionAsync(explicitRequest: false);
            }
        }
        else if (!char.IsDigit(e.Text[0]))
        {
            pending?.Cancel();
        }
    }

    private sealed record Item(string Name, string Description);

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
            while (start > 0 && CppLexer.IsWord(text[start - 1]))
                start--;
            if (start < offset && char.IsDigit(text[start]))
                return;
            var standard = Standard;
            var (items, incomplete) = await Task.Run(() => Suggest(text, start, offset, explicitRequest, standard), token);
            if (!IsCurrent(version, offset))
                return;
            popup?.Close();
            if (items.Count == 0)
                return;

            var window = new CompletionWindow(editor.TextArea) { StartOffset = start, EndOffset = offset, MaxHeight = 320, MinWidth = 260 };
            foreach (var item in items)
                window.CompletionList.CompletionData.Add(new Suggestion(item.Name, item.Description));
            window.Closed += (_, _) => popup = null;
            popup = window;
            popupIncomplete = incomplete;
            window.Show();
            window.CompletionList.SelectItem(text[start..offset]);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("C++ completion failed: {0}", error);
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

    private static string Describe(string file, CppSymbol symbol) =>
        $"{(symbol.Signature.Length > 0 ? symbol.Signature : symbol.Name)}\n{Path.GetFileName(file)} · {symbol.Line}행" +
        (symbol.Scope.Length > 0 ? $" · {symbol.Scope}" : "");

    // What can stand at the place: after "." and "->" the members of the type before it, after "::"
    // what the class or namespace holds, anywhere else the words of the language and the names
    // that begin as the word being typed does.
    private static (List<Item> Items, bool Incomplete) Suggest(string text, int start, int offset, bool explicitRequest, CppStandard standard)
    {
        // Not in a comment, nor in a string.
        foreach (var token in CppLexer.Read(text))
        {
            if (token.Start >= offset)
                break;
            if (token.Kind == CppTokenKind.Comment && offset <= token.End && (offset < token.End || text[token.Start + 1] == '/') ||
                token.Kind == CppTokenKind.String && offset < token.End)
                return ([], false);
        }
        var context = new CppContext(text);
        var before = context.TokenBefore(start);
        var prefix = text[start..offset];
        var found = new Dictionary<string, Item>(StringComparer.Ordinal);
        void Add(string file, CppSymbol symbol)
        {
            if (symbol.Name.StartsWith('~') || symbol.Name.StartsWith("operator", StringComparison.Ordinal) && symbol.Name.Length > 8 &&
                !CppLexer.IsWord(symbol.Name[8]))
                return;
            if (found.TryGetValue(symbol.Name, out var known))
            {
                // Declared more than once: said once, with what the fuller one says.
                if (symbol.IsDefinition || known.Description.Contains("(+", StringComparison.Ordinal))
                    return;
                found[symbol.Name] = known with { Description = known.Description + "\n(+ 다른 선언 있음)" };
            }
            else
                found[symbol.Name] = new Item(symbol.Name, Describe(file, symbol));
        }

        var operation = context.Op(before, '.') ? "." : context.Op(before, '>') && context.Op(before - 1, '-') ? "->"
            : context.Op(before, ':') && context.Op(before - 1, ':') ? "::" : "";
        if (operation.Length > 0)
        {
            var last = before - (operation == "." ? 1 : 2);
            // 1. is a number.
            if (operation == "." && last >= 0 && context.Tokens[last].Kind == CppTokenKind.Number)
                return ([], false);
            if (context.Resolve(last, operation, offset) is { } type)
            {
                foreach (var (file, symbol) in CppIndex.Members(type.Type))
                {
                    // Through a value the types inside a class are of no use; through "::" everything is.
                    if (operation == "::" || symbol.Kind is CppSymbolKind.Function or CppSymbolKind.Variable)
                        Add(file, symbol);
                }
            }
            if (found.Count == 0 && operation != "::")
            {
                // The type is not known: what the file itself uses as members is the best guess.
                for (var index = 1; index < context.Tokens.Count; index++)
                {
                    if (context.IsName(index) && context.Tokens[index].Start != start &&
                        (context.Op(index - 1, '.') || context.Op(index - 1, '>') && context.Op(index - 2, '-')))
                        found.TryAdd(context.S(index), new Item(context.S(index), "이 파일에서 멤버로 쓰인 이름"));
                }
            }
            return (Sorted(found), false);
        }
        if (!explicitRequest && prefix.Length == 0)
            return ([], false);

        foreach (var word in CppLanguage.Keywords(standard))
        {
            if (word.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                found.TryAdd(word, new Item(word, $"{CppLanguage.NameOf(standard)} 키워드"));
        }
        // The names of the file itself: its locals and parameters among them.
        for (var index = 0; index < context.Tokens.Count; index++)
        {
            if (context.IsName(index) && context.Tokens[index].Start != start && !context.Op(index - 1, '.') &&
                !(context.Op(index - 1, '>') && context.Op(index - 2, '-')) && context.S(index) is var name &&
                name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                found.TryAdd(name, new Item(name, "이 파일의 이름"));
        }
        var owner = context.EnclosingClass(offset);
        if (owner.Length > 0)
        {
            foreach (var (file, symbol) in CppIndex.Members(owner))
            {
                if (symbol.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    found.Remove(symbol.Name);
                    Add(file, symbol);
                }
            }
        }
        var incomplete = false;
        if (prefix.Length > 0)
        {
            var count = 0;
            foreach (var (file, symbol) in CppIndex.Prefix(prefix))
            {
                if (++count > MaximumSuggestions * 4)
                {
                    incomplete = true;
                    break;
                }
                if (found.TryGetValue(symbol.Name, out var known) && known.Description is "이 파일의 이름")
                    found.Remove(symbol.Name);
                Add(file, symbol);
            }
        }
        var sorted = Sorted(found);
        if (sorted.Count > MaximumSuggestions)
        {
            incomplete = true;
            sorted = sorted[..MaximumSuggestions];
        }
        return (sorted, incomplete);

        static List<Item> Sorted(Dictionary<string, Item> items) =>
            [.. items.Values.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Name, StringComparer.Ordinal)];
    }

    private static readonly Regex IncludeLine = new("""^\s*#\s*(?:include|import)\s*([<"])([^>"]+)[>"]""");

    // Where the name at the caret is declared; for a function that is declared and defined, the
    // other of the two. On an #include line, the file it names. null when it is not found.
    public async Task<PythonNavigation.Target?> FindDefinitionAsync()
    {
        var text = editor.Text;
        var caret = editor.CaretOffset;
        var line = editor.Document.GetLineByOffset(caret);
        if (IncludeLine.Match(editor.Document.GetText(line)) is { Success: true } include)
        {
            var header = CppIndex.Resolve(path, new CppInclude(include.Groups[2].Value.Trim(), include.Groups[1].Value == "<"), includeDirectories);
            return header is null ? null : new PythonNavigation.Target(header, 0, 0);
        }
        int start = caret, end = caret;
        while (start > 0 && CppLexer.IsWord(text[start - 1]))
            start--;
        while (end < text.Length && CppLexer.IsWord(text[end]))
            end++;
        if (start == end || char.IsDigit(text[start]))
            return null;
        await RequestIndex();
        var file = path;
        return await Task.Run(() =>
        {
            var word = text[start..end];
            var context = new CppContext(text);
            var (local, candidates) = Lookup(context, word, start, end);
            if (local >= 0)
                return new PythonNavigation.Target(file, context.Tokens[local].Start, word.Length);
            if (candidates.Count == 0)
                return null;

            bool Here((string File, CppSymbol Symbol) found) =>
                found.Symbol.Start == start && StringComparer.OrdinalIgnoreCase.Equals(found.File, file);
            var here = candidates.Where(Here).Select(found => found.Symbol).FirstOrDefault();
            var others = candidates.Where(found => !Here(found)).ToList();
            if (others.Count == 0)
                return null;
            // From a declaration to the definition and back; from a use to the definition of a
            // type, and to the declaration of anything else, which is where it is described.
            var wantDefinition = here is null ? others.Any(found => found.Symbol.Kind is not (CppSymbolKind.Function or CppSymbolKind.Variable))
                : !here.IsDefinition;
            var scope = here?.Scope;
            var best = others.OrderBy(found => scope is null || found.Symbol.Scope == scope ? 0 : 1)
                .ThenBy(found => found.Symbol.Kind == CppSymbolKind.Macro ? 1 : 0)
                .ThenBy(found => found.Symbol.IsDefinition == wantDefinition ? 0 : 1)
                .ThenBy(found => CppLanguage.IsHeader(found.File) == !wantDefinition ? 0 : 1).First();
            return new PythonNavigation.Target(best.File, best.Symbol.Start, Math.Max(1, CppIndex.LastOf(best.Symbol.Name).TrimStart('~').Length));
        });
    }

    // What the name between start and end may be: the token that declares it in its function
    // (Local, else -1), or what the index knows by that name, the members of the type before "."
    // and "->" and of the class around it first.
    private static (int Local, List<(string File, CppSymbol Symbol)> Candidates) Lookup(CppContext context, string word, int start, int end)
    {
        var at = context.TokenBefore(end);
        var before = at - 1;
        var operation = context.Op(before, '.') ? "." : context.Op(before, '>') && context.Op(before - 1, '-') ? "->"
            : context.Op(before, ':') && context.Op(before - 1, ':') ? "::" : "";
        List<(string File, CppSymbol Symbol)> candidates = [];
        if (operation.Length > 0)
        {
            if (context.Resolve(before - (operation == "." ? 1 : 2), operation, start) is { } type)
                candidates = [.. CppIndex.Members(type.Type).Where(found => found.Symbol.Name == word)];
        }
        else
        {
            var local = context.LocalDeclaration(word, at);
            if (local >= 0 && local != at)
                return (local, candidates);
            if (local < 0 && context.EnclosingClass(start) is { Length: > 0 } owner)
                candidates = [.. CppIndex.Members(owner).Where(found => found.Symbol.Name == word)];
        }
        if (candidates.Count == 0)
        {
            candidates = [.. CppIndex.Find(word)];
            if (operation.Length == 0)
            {
                // A name that stands alone is not a member of some class elsewhere, as the
                // Scaling of a structure of a header of Windows where a function Scaling is called.
                var free = candidates.Where(found => !CppIndex.IsType(found.Symbol.Scope)).ToList();
                if (free.Count > 0)
                    candidates = free;
                // And what is called is not a variable, when there is something else of the name.
                if (context.Op(at + 1, '('))
                {
                    var callable = candidates.Where(found => found.Symbol.Kind != CppSymbolKind.Variable).ToList();
                    if (callable.Count > 0)
                        candidates = callable;
                }
            }
        }
        return (-1, candidates);
    }

    private sealed class Suggestion(string text, string description) : ICompletionData
    {
        public ImageSource? Image => null;
        public string Text => text;
        public object Content => text;
        public object? Description => description;
        public double Priority => 0;
        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs) =>
            textArea.Document.Replace(completionSegment, text);
    }

    private sealed class Colorizer(CppEditorSupport owner) : DocumentColorizingTransformer
    {
        private static readonly Regex Address = new(@"\bhttps?://[^\s""'<>)\]}`]+", RegexOptions.IgnoreCase);
        private readonly List<(int Start, int End, CppTokenKind Kind)> spans = [];
        private ITextSourceVersion? version;

        public void Reset() => version = null;

        protected override void ColorizeLine(DocumentLine line)
        {
            var document = CurrentContext.Document;
            if (version is null || version.CompareAge(document.Version) != 0)
            {
                version = document.Version;
                var text = document.Text;
                var keywords = CppLanguage.Keywords(owner.Standard);
                spans.Clear();
                foreach (var token in CppLexer.Read(text))
                {
                    if (token.Kind is CppTokenKind.String or CppTokenKind.Number or CppTokenKind.Comment or CppTokenKind.Directive ||
                        token.Kind == CppTokenKind.Name && keywords.Contains(text.Substring(token.Start, token.Length)))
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
                    CppTokenKind.String => Theme.String,
                    CppTokenKind.Number => Theme.Number,
                    CppTokenKind.Comment => Theme.Comment,
                    CppTokenKind.Directive => Theme.Directive,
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
