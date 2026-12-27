using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MyIDE;

// What the name is that the mouse rests on for half a second, in a balloon beside the mouse: the
// signature of a method, the value of a constant or of a member of an enum, the type of a variable;
// and below it the comment that is written above its declaration, where the source is at hand.
internal sealed partial class CSharpEditorSupport
{
    // While this holds, another balloon has the place: the values of a stopped debugger.
    internal static Func<bool>? HoverSuppressed { get; set; }

    private static readonly TimeSpan HoverWait = TimeSpan.FromSeconds(0.5);

    private static readonly SymbolDisplayFormat HoverFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters | SymbolDisplayGenericsOptions.IncludeVariance,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType |
                       SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeRef |
                       SymbolDisplayMemberOptions.IncludeExplicitInterface | SymbolDisplayMemberOptions.IncludeConstantValue,
        delegateStyle: SymbolDisplayDelegateStyle.NameAndSignature,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName |
                          SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue |
                          SymbolDisplayParameterOptions.IncludeExtensionThis | SymbolDisplayParameterOptions.IncludeOptionalBrackets,
        propertyStyle: SymbolDisplayPropertyStyle.ShowReadWriteDescriptor,
        localOptions: SymbolDisplayLocalOptions.IncludeType | SymbolDisplayLocalOptions.IncludeConstantValue |
                      SymbolDisplayLocalOptions.IncludeRef,
        kindOptions: SymbolDisplayKindOptions.IncludeTypeKeyword | SymbolDisplayKindOptions.IncludeNamespaceKeyword |
                     SymbolDisplayKindOptions.IncludeMemberKeyword,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes |
                              SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers |
                              SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    // "public Rectangle(Point location, Size size)": as it is declared, without the type before it.
    private static readonly SymbolDisplayFormat ConstructorFormat = HoverFormat.WithMemberOptions(
        SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeAccessibility);

    private sealed record HoverInfo(string Signature, string? Comment);

    private void WatchHover()
    {
        var view = editor.TextArea.TextView;
        var timer = new DispatcherTimer { Interval = HoverWait };
        ToolTip? balloon = null;
        (int Start, int Length) waiting = (0, 0), shown = (0, 0);
        var asked = 0;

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
            if (HoverSuppressed?.Invoke() == true || e.LeftButton == MouseButtonState.Pressed)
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
                info = await DescribeAsync(range.Start, lifetime.Token);
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (Exception error)
            {
                Trace.TraceWarning("C# hover failed: {0}", error);
                return;
            }
            // The mouse went elsewhere meanwhile, or a key was pressed.
            if (info is null || turn != asked || !view.IsMouseOver || HoverSuppressed?.Invoke() == true)
                return;

            var content = new StackPanel { MaxWidth = 720 };
            content.Children.Add(new TextBlock
            {
                Text = info.Signature, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("Consolas"), FontSize = 13
            });
            if (info.Comment is { Length: > 0 } comment)
                content.Children.Add(new TextBlock
                {
                    Text = comment.Length > 2000 ? comment[..2000] + "…" : comment, TextWrapping = TextWrapping.Wrap,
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
        if (offset >= document.TextLength || !IsNamePart(document.GetCharAt(offset)))
            return (0, 0);
        // Behind the end of a line the last place of the line is given: the mouse is not on it.
        var line = view.GetVisualLine(position.Line);
        if (line is not null && point.X + view.ScrollOffset.X >
            line.GetVisualPosition(line.VisualLengthWithEndOfLineMarker, ICSharpCode.AvalonEdit.Rendering.VisualYPosition.LineTop).X)
            return (0, 0);
        int start = offset, end = offset;
        while (start > 0 && IsNamePart(document.GetCharAt(start - 1)))
            start--;
        while (end < document.TextLength && IsNamePart(document.GetCharAt(end)))
            end++;
        return char.IsDigit(document.GetCharAt(start)) ? (0, 0) : (start, end - start);

        static bool IsNamePart(char character) => char.IsLetterOrDigit(character) || character == '_';
    }

    private async Task<HoverInfo?> DescribeAsync(int offset, CancellationToken token)
    {
        var text = editor.Text;
        var options = await GetParseOptionsAsync(projectSymbols, token);
        if (document is null)
            (workspace, document) = await (initialization ??= Task.Run(CreateDocument));
        var context = ProjectContextOf?.Invoke(editor, path);
        return await Task.Run(async () =>
        {
            var snapshot = await SnapshotAsync(text, options, context, token);
            if (await snapshot.GetSyntaxRootAsync(token) is not { } root)
                return null;
            // Not inside trivia: a name in a comment is no symbol here.
            var word = root.FindToken(offset);
            if (!word.IsKind(SyntaxKind.IdentifierToken) || !word.Span.Contains(offset) || word.Parent is not { } node ||
                await snapshot.GetSemanticModelAsync(token) is not { } model)
                return null;
            var symbol = model.GetDeclaredSymbol(node, token);
            if (symbol is null)
            {
                var found = model.GetSymbolInfo(node, token);
                symbol = found.Symbol ?? found.CandidateSymbols.FirstOrDefault();
            }
            if (symbol is IAliasSymbol alias)
                symbol = alias.Target;
            // "new Name(…)": the name stands for the constructor that is called, not for the type.
            if (symbol is INamedTypeSymbol && CodeNavigation.CreationOf(node) is { } creation)
            {
                var called = model.GetSymbolInfo(creation, token);
                if ((called.Symbol ?? called.CandidateSymbols.FirstOrDefault()) is IMethodSymbol constructor)
                    symbol = constructor;
            }
            if (symbol is null or { Kind: SymbolKind.ErrorType })
                return null;

            // A type with what it is ("class") and where: the short form leaves both out.
            var signature = symbol is INamedTypeSymbol or INamespaceSymbol ? symbol.ToDisplayString(HoverFormat)
                : symbol.ToMinimalDisplayString(model, offset,
                    symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } ? ConstructorFormat : HoverFormat);
            var kind = symbol switch
            {
                ILocalSymbol { IsConst: true } => "local constant",
                ILocalSymbol => "local variable",
                IParameterSymbol => "parameter",
                IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } => "enum member",
                IFieldSymbol { IsConst: true } => "constant",
                IFieldSymbol => "field",
                IRangeVariableSymbol => "range variable",
                ITypeParameterSymbol => "type parameter",
                IMethodSymbol { MethodKind: MethodKind.LocalFunction } => "local function",
                IMethodSymbol { IsExtensionMethod: true } or IMethodSymbol { ReducedFrom: not null } => "extension",
                _ => null
            };
            if (kind is not null)
                signature = $"({kind}) {signature}";
            return new HoverInfo(signature,
                CodeNavigation.CommentOf(symbol, model.Compilation, context?.Others ?? [], options, token));
        }, token);
    }
}
