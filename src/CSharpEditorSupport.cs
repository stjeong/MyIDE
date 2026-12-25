using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Completion;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;

namespace MyIDE;

internal sealed class CSharpEditorSupport : IDisposable
{
    private static readonly CSharpParseOptions DefaultParseOptions =
        CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
    private static readonly Lazy<MefHostServices> Host = new(() => MefHostServices.Create(
        MefHostServices.DefaultAssemblies.Concat(new[]
        {
            Assembly.Load("Microsoft.CodeAnalysis.CSharp.Workspaces"),
            Assembly.Load("Microsoft.CodeAnalysis.Features"),
            Assembly.Load("Microsoft.CodeAnalysis.CSharp.Features")
        }).Distinct()));

    private static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)! + Path.DirectorySeparatorChar;
        return ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => path.StartsWith(runtime, StringComparison.OrdinalIgnoreCase))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray();
    });

    internal static IReadOnlyList<MetadataReference> MetadataReferences => References.Value;

    internal static CSharpParseOptions CreateParseOptions(IEnumerable<string> symbols) =>
        DefaultParseOptions.WithPreprocessorSymbols(symbols.Where(SyntaxFacts.IsValidIdentifier));

    private readonly TextEditor editor;
    private readonly SyntaxColorizer colorizer = new();
    private readonly string path;
    private readonly CancellationTokenSource lifetime = new();
    private AdhocWorkspace? workspace;
    private Document? document;
    private Task<(AdhocWorkspace, Document)>? initialization;
    private CancellationTokenSource? pending;
    private CompletionWindow? popup;
    private Task<string[]>? projectSymbols;

    // Without completion only the syntax colors are added, as a read-only pane needs.
    public CSharpEditorSupport(TextEditor editor, string path, bool completion = true)
    {
        this.editor = editor;
        this.path = path;
        editor.TextArea.TextView.LineTransformers.Add(colorizer);
        if (!completion)
            return;

        editor.TextArea.TextEntered += TextEntered;
        editor.TextArea.PreviewKeyDown += HandleKey;
        editor.TextArea.LostKeyboardFocus += (_, _) => pending?.Cancel();
    }

    internal void SetProjectSymbols(Task<string[]>? symbols)
    {
        if (projectSymbols == symbols)
            return;

        projectSymbols = symbols;
        pending?.Cancel();
        popup?.Close();
        _ = RefreshColorsAsync(symbols, lifetime.Token);
    }

    private async Task RefreshColorsAsync(Task<string[]>? symbolTask, CancellationToken token)
    {
        try
        {
            var options = await GetParseOptionsAsync(symbolTask, token);
            if (!token.IsCancellationRequested && symbolTask == projectSymbols && colorizer.SetOptions(options))
                editor.TextArea.TextView.Redraw();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task<CSharpParseOptions> GetParseOptionsAsync(Task<string[]>? symbolTask, CancellationToken token)
    {
        if (symbolTask is null)
            return DefaultParseOptions;

        var symbols = await symbolTask.WaitAsync(token);
        return CreateParseOptions(symbols);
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
        if (e.Text == ".")
        {
            popup?.Close();
            _ = ShowCompletionAsync(explicitRequest: false);
        }
        else if (e.Text.Length == 1 &&
                 (char.IsLetterOrDigit(e.Text[0]) || e.Text[0] == '_'))
        {
            _ = ShowCompletionAsync(explicitRequest: false);
        }
        else
        {
            pending?.Cancel();
        }
    }

    private async Task ShowCompletionAsync(bool explicitRequest)
    {
        pending?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pending = request;
        var token = request.Token;
        var offset = editor.CaretOffset;
        var version = editor.Document.Version;
        var symbolTask = projectSymbols;

        try
        {
            if (!explicitRequest)
                await Task.Delay(180, token);
            if (!IsCurrent(version, offset))
                return;

            var text = editor.Text;
            var options = await GetParseOptionsAsync(symbolTask, token);
            if (document is null)
                (workspace, document) = await (initialization ??= Task.Run(CreateDocument));
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(version, offset))
                return;

            var snapshot = document.Project
                .WithParseOptions(options)
                .GetDocument(document.Id)!
                .WithText(SourceText.From(text));
            var service = CompletionService.GetService(snapshot);
            if (service is null)
                return;

            // Roslyn's insertion trigger can suppress requests after the first letter of a word.
            var trigger = !explicitRequest && offset > 0 && text[offset - 1] == '.'
                ? CompletionTrigger.CreateInsertionTrigger('.')
                : CompletionTrigger.Invoke;
            var results = await service.GetCompletionsAsync(snapshot, offset, trigger, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            if (!IsCurrent(version, offset))
                return;

            popup?.Close();
            if (results is null || results.ItemsList.Count == 0 || results.Span.Start > offset)
                return;

            var window = new CompletionWindow(editor.TextArea)
            {
                StartOffset = results.Span.Start,
                EndOffset = offset,
                MaxHeight = 320
            };
            foreach (var item in results.ItemsList)
            {
                window.CompletionList.CompletionData.Add(new Suggestion(item.DisplayText,
                    () => ApplyCompletionAsync(service, snapshot, item, version, symbolTask)));
            }
            window.Closed += (_, _) => popup = null;
            popup = window;
            window.Show();
            window.CompletionList.SelectItem(text[results.Span.Start..offset]);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("C# completion failed: {0}", error);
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

    private (AdhocWorkspace, Document) CreateDocument()
    {
        var workspace = new AdhocWorkspace(Host.Value);
        var project = workspace.AddProject("Editor", LanguageNames.CSharp)
            .WithCompilationOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithParseOptions(DefaultParseOptions)
            .AddMetadataReferences(References.Value);
        return (workspace, project.AddDocument(Path.GetFileName(path), SourceText.From(""), filePath: path));
    }

    private async Task ApplyCompletionAsync(CompletionService service, Document snapshot, CompletionItem item,
        ITextSourceVersion snapshotVersion, Task<string[]>? symbolTask)
    {
        var token = lifetime.Token;
        var commitVersion = editor.Document.Version;
        var commitOffset = editor.CaretOffset;
        try
        {
            var change = await service.GetChangeAsync(snapshot, item, cancellationToken: token);
            if (token.IsCancellationRequested || symbolTask != projectSymbols || !IsCurrent(commitVersion, commitOffset))
                return;

            var edit = change.TextChange;
            var start = snapshotVersion.MoveOffsetTo(commitVersion, edit.Span.Start, AnchorMovementType.BeforeInsertion);
            var end = snapshotVersion.MoveOffsetTo(commitVersion, edit.Span.End, AnchorMovementType.AfterInsertion);
            var replacement = edit.NewText ?? "";
            editor.Document.Replace(start, end - start, replacement);
            var caret = change.NewPosition is int position ? position + start - edit.Span.Start : start + replacement.Length;
            editor.CaretOffset = Math.Clamp(caret, 0, editor.Document.TextLength);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("C# completion could not be inserted: {0}", error);
        }
    }

    public void Dispose()
    {
        lifetime.Cancel();
        popup?.Close();
        workspace?.Dispose();
        if (workspace is null && initialization is not null)
            _ = initialization.ContinueWith(task => task.Result.Item1.Dispose(),
                CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        lifetime.Dispose();
    }

    private sealed class Suggestion(string text, Func<Task> insert) : ICompletionData
    {
        public ImageSource? Image => null;
        public string Text => text;
        public object Content => text;
        public object? Description => null;
        public double Priority => 0;
        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs) =>
            _ = insert();
    }

    private sealed class SyntaxColorizer : DocumentColorizingTransformer
    {
        private static readonly System.Text.RegularExpressions.Regex Address =
            new(@"\bhttps?://[^\s""'<>)\]}]+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        private CSharpParseOptions options = DefaultParseOptions;
        private ITextSourceVersion? version;
        private SyntaxNode? syntax;

        internal bool SetOptions(CSharpParseOptions value)
        {
            if (options.Equals(value))
                return false;

            options = value;
            version = null;
            return true;
        }

        protected override void ColorizeLine(DocumentLine line)
        {
            var current = CurrentContext.Document;
            if (version is null || version.CompareAge(current.Version) != 0)
            {
                version = current.Version;
                syntax = CSharpSyntaxTree.ParseText(current.Text, options).GetRoot();
            }

            var span = new TextSpan(line.Offset, line.Length);
            foreach (var token in syntax!.DescendantTokens(span))
            {
                var brush = token.Kind() switch
                {
                    SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken or
                    SyntaxKind.InterpolatedStringTextToken or SyntaxKind.SingleLineRawStringLiteralToken or
                    SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.Utf8StringLiteralToken or
                    SyntaxKind.Utf8SingleLineRawStringLiteralToken or SyntaxKind.Utf8MultiLineRawStringLiteralToken => Theme.String,
                    SyntaxKind.NumericLiteralToken => Theme.Number,
                    SyntaxKind.IdentifierToken when token.Parent is AttributeTargetSpecifierSyntax => Theme.Keyword,
                    SyntaxKind.IdentifierToken when token.Parent?.AncestorsAndSelf().OfType<AttributeSyntax>()
                        .FirstOrDefault()?.Name.Span.Contains(token.Span) == true => Theme.AttributeName,
                    var kind when SyntaxFacts.IsKeywordKind(kind) => Theme.Keyword,
                    _ => null
                };
                if (brush is not null)
                    ApplyColor(token.Span, span, brush);
            }

            foreach (var trivia in syntax.DescendantTrivia(span))
            {
                var brush = trivia.Kind() switch
                {
                    SyntaxKind.DisabledTextTrivia => Theme.Disabled,
                    SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia or
                    SyntaxKind.SingleLineDocumentationCommentTrivia or SyntaxKind.MultiLineDocumentationCommentTrivia => Theme.Comment,
                    _ when trivia.IsDirective => Theme.Directive,
                    _ => null
                };
                if (brush is not null)
                    ApplyColor(trivia.Span, span, brush);
                if (trivia.HasStructure && trivia.GetStructure() is DocumentationCommentTriviaSyntax documentation)
                    ColorizeSeeTags(documentation, span);
            }

            // Last, so an address keeps its color inside a string or a comment.
            foreach (System.Text.RegularExpressions.Match address in Address.Matches(current.GetText(line)))
                ApplyColor(new TextSpan(line.Offset + address.Index, address.Length), span, Theme.Url);
        }

        // "<see cref="Name"/>" in a documentation comment: the tag in a color of its own, and the
        // name in another, as it is a symbol of the code that F12 goes to.
        private void ColorizeSeeTags(DocumentationCommentTriviaSyntax documentation, TextSpan line)
        {
            foreach (var node in documentation.DescendantNodes(line))
            {
                var (name, attributes) = node switch
                {
                    XmlEmptyElementSyntax empty => (empty.Name, empty.Attributes),
                    XmlElementStartTagSyntax start => (start.Name, start.Attributes),
                    XmlElementEndTagSyntax end => (end.Name, default),
                    _ => (null, default)
                };
                if (name?.LocalName.ValueText is not ("see" or "seealso"))
                    continue;

                // Line by line: a tag over several lines has the "///" of the next line inside.
                foreach (var token in node.DescendantTokens(line))
                    ApplyColor(token.Span, line, Theme.DocTag);
                foreach (var cref in attributes.OfType<XmlCrefAttributeSyntax>())
                    ApplyColor(cref.Cref.Span, line, Theme.DocCref);
            }
        }

        private void ApplyColor(TextSpan source, TextSpan line, Brush brush)
        {
            if (source.Overlap(line) is { } part)
                ChangeLinePart(part.Start, part.End, element => element.TextRunProperties.SetForegroundBrush(brush));
        }
    }
}
