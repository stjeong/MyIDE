using System.Collections.Concurrent;
using System.IO;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace MyIDE;

// Finds where the symbol under the caret is defined. The files of the caret's project are compiled
// together and the symbol is resolved; what that cannot resolve (a type of another project, of a
// package) is looked up by name among the declarations of the whole solution.
internal static class CodeNavigation
{
    // Text is what an open editor holds; without it the file is read from disk.
    internal sealed record SourceFile(string Path, string? Text);

    internal sealed record Definition(string Path, int Start, int Length);

    // One of the two is set.
    // External: the symbol is defined in an assembly; its source has to be fetched or decompiled.
    internal sealed record Result(Definition? Target, string? Message, MetadataSource.Symbol? External = null);

    private sealed record Parsed(DateTime Stamp, CSharpParseOptions Options, SyntaxTree Tree);

    private static readonly ConcurrentDictionary<string, Parsed> Cache = new(StringComparer.OrdinalIgnoreCase);

    // references: the assemblies the project is compiled against, asked for only when the symbol is
    // not in the sources of the project. They are read as they are on disk at that moment, so what
    // a build has just written is what is looked at.
    public static async Task<Result> FindAsync(string path, string text, int offset, IReadOnlyList<SourceFile> project,
        IReadOnlyList<SourceFile> others, IEnumerable<string> symbols, Func<Task<IReadOnlyList<string>?>>? references,
        CancellationToken token, Func<Task<string>>? usings = null)
    {
        symbols = [.. symbols];
        var first = await Task.Run(() => Find(path, text, offset, project, others, symbols, null, null, token), token);
        if (first.Final || references is null || await references().WaitAsync(token) is not { Count: > 0 } paths)
            return first.Result;
        // With the namespaces the build adds to every file: a name of one of them is not known without.
        var global = usings is null ? null : await usings().WaitAsync(token);
        var second = await Task.Run(() => Find(path, text, offset, project, others, symbols, paths, global, token), token);
        // References that could not tell more (a project that is not restored) leave the first answer.
        return second.Final || first.Result.External is null ? second.Result : first.Result;
    }

    // Final: the symbol was found in the sources, or there is no name; other assemblies cannot change it.
    private static (Result Result, bool Final) Find(string path, string text, int offset, IReadOnlyList<SourceFile> project,
        IReadOnlyList<SourceFile> others, IEnumerable<string> symbols, IReadOnlyList<string>? references, string? usings,
        CancellationToken token)
    {
        var options = CSharpEditorSupport.CreateParseOptions(symbols);
        var current = CSharpSyntaxTree.ParseText(text, options, path, cancellationToken: token);
        var root = current.GetRoot(token);
        // Inside trivia too: the name in cref="…" of a documentation comment is a symbol of the code.
        var word = root.FindToken(Math.Clamp(offset, 0, text.Length), findInsideTrivia: true);
        // A caret right behind a word still means that word.
        if (!word.IsKind(SyntaxKind.IdentifierToken) && offset > 0)
            word = root.FindToken(offset - 1, findInsideTrivia: true);
        // The name of a tag or of an attribute of a documentation comment is not one of the code.
        if (!word.IsKind(SyntaxKind.IdentifierToken) || word.Parent is not { } node || node is XmlNameSyntax)
            return (new Result(null, "커서 위치에 이동할 수 있는 이름이 없습니다."), true);

        var metadata = references?.Select(MetadataSource.ReferenceTo).OfType<MetadataReference>().ToArray();
        var trees = project.Where(file => !Same(file.Path, path))
            .Select(file => Parse(file, options, token)).OfType<SyntaxTree>().Append(current).ToArray();
        if (usings is { Length: > 0 })
            trees = [.. trees, CSharpSyntaxTree.ParseText(usings, options, cancellationToken: token)];
        var compilation = CSharpCompilation.Create("Navigation", trees,
            metadata is { Length: > 0 } ? metadata : CSharpEditorSupport.MetadataReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        var model = compilation.GetSemanticModel(current);
        var symbol = model.GetDeclaredSymbol(node, token);
        if (symbol is null)
        {
            var info = model.GetSymbolInfo(node, token);
            symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        }
        // cref="Type.Member": the name alone may not bind where the whole reference does.
        if (symbol is null && node.Parent is MemberCrefSyntax member)
        {
            var info = model.GetSymbolInfo(member, token);
            symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        }
        symbol = Normalize(symbol);

        if (symbol is not null && symbol.Kind != SymbolKind.ErrorType)
        {
            var locations = symbol.Locations.Where(location => location.IsInSource).ToArray();
            // At a declaration itself the other parts are the interesting ones, as for a partial class.
            var target = locations.FirstOrDefault(location => !IsAt(location, path, word)) ?? locations.FirstOrDefault();
            if (target is not null)
                return (new Result(new Definition(target.SourceTree!.FilePath, target.SourceSpan.Start,
                    target.SourceSpan.Length), null), true);
            if (symbol.ContainingAssembly is { } assembly && !SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly))
            {
                // The assembly of another project of the solution: its source is here.
                if (MetadataSource.MayBeBuiltHere((compilation.GetMetadataReference(assembly) as PortableExecutableReference)?.FilePath) &&
                    SourceOf(symbol, others.Select(file => Parse(file, options, token)).OfType<SyntaxTree>(), token) is { } source)
                    return (new Result(new Definition(source.SyntaxTree!.FilePath, source.SpanStart, source.Span.Length), null), true);
                return (new Result(null, $"'{symbol.Name}'은(는) 소스가 없는 {assembly.Name} 어셈블리에 정의되어 있습니다.",
                    MetadataSource.Describe(symbol, compilation)), references is not null);
            }
        }

        var name = word.ValueText;
        var called = node.Parent is InvocationExpressionSyntax ||
            node.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax } access && access.Name == node;
        var declarations = trees.Concat(others.Select(file => Parse(file, options, token)).OfType<SyntaxTree>())
            .SelectMany(tree => Declarations(tree, name, token))
            .Where(found => !(Same(found.Tree.FilePath, path) && found.Name.Span == word.Span))
            // A call most likely means a method, anything else a type.
            .OrderBy(found => found.IsMethod == called ? 0 : 1)
            .ThenBy(found => found.IsType ? 0 : 1)
            .ToArray();
        return (declarations.Length > 0
            ? new Result(new Definition(declarations[0].Tree.FilePath, declarations[0].Name.SpanStart,
                declarations[0].Name.Span.Length), null)
            : new Result(null, $"'{name}'의 정의를 찾지 못했습니다."), false);
    }

    // The declaration, in the sources given, of a symbol that was read from an assembly: the same
    // name in the same type and namespace; of overloads the one with as many parameters.
    private static SyntaxToken? SourceOf(ISymbol symbol, IEnumerable<SyntaxTree> trees, CancellationToken token)
    {
        var constructor = symbol is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor };
        var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        if (type is null)
            return null;
        var name = symbol is INamedTypeSymbol || constructor ? type.Name : symbol.Name;
        var space = type.ContainingNamespace is { IsGlobalNamespace: false } found ? found.ToDisplayString() : "";
        var parameters = (symbol as IMethodSymbol)?.Parameters.Length;
        SyntaxToken? best = null;
        foreach (var tree in trees)
        {
            foreach (var (_, word, isType, _) in Declarations(tree, name, token))
            {
                var node = word.Parent!;
                if (node is VariableDeclaratorSyntax)
                    node = node.Parent!.Parent!;
                var holder = isType ? node : node.Ancestors().FirstOrDefault(at => at is BaseTypeDeclarationSyntax);
                if (isType != symbol is INamedTypeSymbol || holder is null || !IsType(holder, type) ||
                    string.Join(".", holder.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(at => at.Name.ToString())) != space)
                    continue;
                if (node is not MethodDeclarationSyntax method || method.ParameterList.Parameters.Count == parameters)
                    return word;
                best ??= word;
            }
        }
        // A constructor that is not written, or one whose declaration was not told apart: the type.
        return best ?? (constructor ? SourceOf(type, trees, token) : null);

        static bool IsType(SyntaxNode node, INamedTypeSymbol type)
        {
            for (var at = type; ; at = at.ContainingType, node = node.Parent!)
            {
                var identifier = node switch
                {
                    BaseTypeDeclarationSyntax declared => declared.Identifier.ValueText,
                    DelegateDeclarationSyntax declared => declared.Identifier.ValueText,
                    _ => null
                };
                if (identifier != at.Name)
                    return false;
                if (at.ContainingType is null)
                    return node.Parent is not BaseTypeDeclarationSyntax;
            }
        }
    }

    private static ISymbol? Normalize(ISymbol? symbol) => (symbol switch
    {
        IAliasSymbol alias => alias.Target,
        // "new Name()" and "[Name]" of a type without a written constructor mean the type.
        IMethodSymbol { MethodKind: MethodKind.Constructor, IsImplicitlyDeclared: true } constructor =>
            constructor.ContainingType,
        IMethodSymbol method => (method.ReducedFrom ?? method) is var whole
            ? whole.PartialImplementationPart ?? whole : method,
        _ => symbol
    })?.OriginalDefinition;

    private static ISymbol? SymbolAt(SemanticModel model, SyntaxNode node, CancellationToken token)
    {
        var symbol = model.GetDeclaredSymbol(node, token);
        if (symbol is null)
        {
            var info = model.GetSymbolInfo(node, token);
            symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        }
        return Normalize(symbol);
    }

    // A place a name is used. Sure: the name there is bound to the symbol asked about; otherwise
    // what it means could not be worked out, as with types of packages that are not known here.
    internal sealed record Reference(string Path, string Text, int Start, int Length, bool Sure)
    {
        // The name is declared there: the symbol itself, or a member that overrides it.
        public bool IsDeclaration { get; init; }
    }

    internal sealed record References(string? Name, string? Kind, List<Reference> Found, int Searched, string? Message);

    // Where the symbol at the offset is used, in all the files given: they are bound together as
    // one program, so a use in another project is found too.
    public static Task<References> FindReferencesAsync(string path, string text, int offset, IReadOnlyList<SourceFile> files,
        IEnumerable<string> symbols, CancellationToken token) => Task.Run(() =>
    {
        var options = CSharpEditorSupport.CreateParseOptions(symbols);
        var current = CSharpSyntaxTree.ParseText(text, options, path, cancellationToken: token);
        var root = current.GetRoot(token);
        var word = root.FindToken(Math.Clamp(offset, 0, text.Length));
        if (!word.IsKind(SyntaxKind.IdentifierToken) && offset > 0)
            word = root.FindToken(offset - 1);
        if (!word.IsKind(SyntaxKind.IdentifierToken) || word.Parent is not { } node)
            return new References(null, null, [], 0, "커서 위치에 이름이 없습니다.");

        var name = word.ValueText;
        var trees = files.Where(file => !Same(file.Path, path))
            .Select(file => Parse(file, options, token)).OfType<SyntaxTree>().Append(current).ToArray();
        var compilation = CSharpCompilation.Create("References", trees, CSharpEditorSupport.MetadataReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        var target = SymbolAt(compilation.GetSemanticModel(current), node, token);
        if (target is { Kind: SymbolKind.ErrorType })
            target = null;

        var found = new List<Reference>();
        if (target is IMethodSymbol { MethodKind: MethodKind.Constructor } made)
        {
            // A constructor is used where an object is made, by words that are not its name.
            var bound = new Dictionary<SyntaxTree, SemanticModel>();
            foreach (var place in made.Locations.Where(place => place.IsInSource))
                found.Add(new Reference(place.SourceTree!.FilePath, place.SourceTree.GetText(token).ToString(),
                    place.SourceSpan.Start, place.SourceSpan.Length, true) { IsDeclaration = true });
            foreach (var (tree, span) in ConstructorUses(made, trees,
                         tree => bound.TryGetValue(tree, out var model) ? model : bound[tree] = compilation.GetSemanticModel(tree),
                         [], [], token))
                found.Add(new Reference(tree.FilePath, tree.GetText(token).ToString(), span.Start, span.Length, true));
            return new References(made.ContainingType.Name, "Constructor", found, trees.Length, null);
        }
        foreach (var tree in trees)
        {
            token.ThrowIfCancellationRequested();
            var source = tree.GetText(token).ToString();
            if (!source.Contains(name, StringComparison.Ordinal))
                continue;
            SemanticModel? model = null;
            foreach (var use in tree.GetRoot(token).DescendantTokens(descendIntoTrivia: true)
                         .Where(use => use.IsKind(SyntaxKind.IdentifierToken) && use.ValueText == name && !InDocumentation(use)))
            {
                var symbol = target is null || use.Parent is null ? null
                    : SymbolAt(model ??= compilation.GetSemanticModel(tree), use.Parent, token);
                if (symbol is { Kind: SymbolKind.ErrorType })
                    symbol = null;
                bool sure;
                if (target is null || symbol is null)
                    sure = false;
                else if (Matches(symbol, target))
                    sure = true;
                else
                    continue;
                var start = use.Text.StartsWith('@') ? use.SpanStart + 1 : use.SpanStart;
                found.Add(new Reference(tree.FilePath, source, start, use.Span.End - start, sure)
                {
                    IsDeclaration = use.Parent is { } owner &&
                        (model ??= compilation.GetSemanticModel(tree)).GetDeclaredSymbol(owner, token) is not null
                });
            }
        }
        return new References(name, target?.Kind.ToString(), found, trees.Length,
            target is null ? $"'{name}'이(가) 무엇인지 알 수 없어, 같은 이름을 모두 나열합니다." : null);
    }, token);

    // A name in a documentation comment, as in cref="…": F12 goes from it to its definition, but it
    // is not a use of the symbol, so it is neither listed nor counted as a reference.
    private static bool InDocumentation(SyntaxToken use) =>
        use.Parent?.FirstAncestorOrSelf<DocumentationCommentTriviaSyntax>() is not null;

    private static bool Matches(ISymbol symbol, ISymbol target)
    {
        if (SymbolEqualityComparer.Default.Equals(symbol, target))
            return true;
        // "new Name(…)" uses the type as well as its constructor.
        if (target is INamedTypeSymbol && symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } made)
            return SymbolEqualityComparer.Default.Equals(made.ContainingType.OriginalDefinition, target);
        // A member that overrides the one asked about, or the other way round, is the same member.
        for (var member = symbol; member is not null; member = Overridden(member))
        {
            if (SymbolEqualityComparer.Default.Equals(member, target))
                return true;
        }
        for (var member = target; member is not null; member = Overridden(member))
        {
            if (SymbolEqualityComparer.Default.Equals(member, symbol))
                return true;
        }
        return false;
    }

    private static ISymbol? Overridden(ISymbol member) => (member switch
    {
        IMethodSymbol method => (ISymbol?)method.OverriddenMethod,
        IPropertySymbol property => property.OverriddenProperty,
        IEventSymbol raised => raised.OverriddenEvent,
        _ => null
    })?.OriginalDefinition;

    // Where a constructor is used: "new Name(…)", "new(…)", ": this(…)", ": base(…)", "[Name]" and
    // the base of a type with a primary constructor. Each with the words that stand for it there.
    // creations and symbols keep what was found in a tree and what a place makes, between calls.
    private static IEnumerable<(SyntaxTree Tree, Microsoft.CodeAnalysis.Text.TextSpan Span)> ConstructorUses(IMethodSymbol target,
        IEnumerable<SyntaxTree> trees, Func<SyntaxTree, SemanticModel> modelOf,
        Dictionary<SyntaxTree, List<(SyntaxNode Node, SyntaxToken Word, bool Named)>> creations,
        Dictionary<SyntaxNode, ISymbol?> symbols, CancellationToken token)
    {
        var name = target.ContainingType.Name;
        foreach (var tree in trees)
        {
            token.ThrowIfCancellationRequested();
            if (!creations.TryGetValue(tree, out var nodes))
            {
                nodes = [];
                foreach (var node in tree.GetRoot(token).DescendantNodes())
                {
                    switch (node)
                    {
                        case ObjectCreationExpressionSyntax creation: nodes.Add((node, NameOf(creation.Type), true)); break;
                        case AttributeSyntax attribute: nodes.Add((node, NameOf(attribute.Name), true)); break;
                        case PrimaryConstructorBaseTypeSyntax parent: nodes.Add((node, NameOf(parent.Type), true)); break;
                        case ImplicitObjectCreationExpressionSyntax creation: nodes.Add((node, creation.NewKeyword, false)); break;
                        case ConstructorInitializerSyntax initializer: nodes.Add((node, initializer.ThisOrBaseKeyword, false)); break;
                    }
                }
                creations[tree] = nodes;
            }
            foreach (var (node, word, named) in nodes)
            {
                // By its name most of what cannot be it is left out without asking the compiler.
                if (named && (word.IsKind(SyntaxKind.None) || word.ValueText != name && word.ValueText + "Attribute" != name))
                    continue;
                if (!symbols.TryGetValue(node, out var symbol))
                    symbols[node] = symbol = modelOf(tree).GetSymbolInfo(node, token).Symbol?.OriginalDefinition;
                if (SymbolEqualityComparer.Default.Equals(symbol, target))
                    yield return (tree, word.IsKind(SyntaxKind.None) ? node.Span : word.Span);
            }
        }

        static SyntaxToken NameOf(TypeSyntax type) => type switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier,
            SimpleNameSyntax simple => simple.Identifier,
            _ => default
        };
    }

    // What was counted for a text of a file. World: a mark of all the sources the counts depend on.
    internal sealed record LensCache(string Hash, string World, Dictionary<string, int> Counts);

    // Offset: where the declaration begins. NameOffset: where its name is.
    internal sealed record LensItem(string Key, int Offset, int NameOffset, int? Count, bool Pending);

    internal static string HashOf(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    // Counts, for each type and method declared in the open files, the places that use it in all the
    // files. declared: the declarations of a file, with the counts known from before; counted: one
    // count worked out; finished: all of a file is done. They are called from a worker thread.
    public static Task CountReferencesAsync(IReadOnlyList<SourceFile> open, IReadOnlyList<SourceFile> all,
        IEnumerable<string> symbols, IReadOnlyDictionary<string, LensCache> cache, Action<string, List<LensItem>> declared,
        Action<string, string, int> counted, Action<string, LensCache> finished, CancellationToken token) => Task.Run(() =>
    {
        symbols = [.. symbols];
        var options = CSharpEditorSupport.CreateParseOptions(symbols);
        var trees = new Dictionary<string, SyntaxTree>(StringComparer.OrdinalIgnoreCase);
        // The symbols decide which code there is, so counts for other symbols are not these counts.
        var mark = new System.Text.StringBuilder(string.Join(';', symbols.Order(StringComparer.Ordinal))).Append('\n');
        foreach (var file in all.Concat(open).OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (trees.ContainsKey(file.Path) || Parse(file, options, token) is not { } tree)
                continue;
            trees.Add(file.Path, tree);
            mark.Append(file.Path).Append('|');
            if (file.Text is not null)
                mark.Append(HashOf(file.Text));
            else
            {
                try { mark.Append(File.GetLastWriteTimeUtc(file.Path).Ticks); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            mark.Append('\n');
        }
        var world = HashOf(mark.ToString());
        var compilation = CSharpCompilation.Create("References", trees.Values, CSharpEditorSupport.MetadataReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        var models = new Dictionary<SyntaxTree, SemanticModel>();
        var names = new Dictionary<SyntaxTree, ILookup<string, SyntaxToken>>();
        var creations = new Dictionary<SyntaxTree, List<(SyntaxNode Node, SyntaxToken Word, bool Named)>>();
        var made = new Dictionary<SyntaxNode, ISymbol?>();

        foreach (var file in open)
        {
            token.ThrowIfCancellationRequested();
            if (file.Text is null || !trees.TryGetValue(file.Path, out var tree))
                continue;
            var hash = HashOf(file.Text);
            var known = cache.GetValueOrDefault(file.Path);
            var sameText = known?.Hash == hash;
            var declarations = tree.GetRoot(token).DescendantNodes()
                .Where(node => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or MethodDeclarationSyntax
                                   or PropertyDeclarationSyntax ||
                               node is ConstructorDeclarationSyntax constructor &&
                               !constructor.Modifiers.Any(SyntaxKind.StaticKeyword))
                .Select(node => (Node: node, Key: KeyOf(node), Name: node switch
                {
                    MethodDeclarationSyntax method => method.Identifier.SpanStart,
                    ConstructorDeclarationSyntax constructor => constructor.Identifier.SpanStart,
                    PropertyDeclarationSyntax property => property.Identifier.SpanStart,
                    BaseTypeDeclarationSyntax type => type.Identifier.SpanStart,
                    DelegateDeclarationSyntax type => type.Identifier.SpanStart,
                    _ => node.SpanStart
                })).ToList();
            declared(file.Path, declarations.Select(found => new LensItem(found.Key, found.Node.GetFirstToken().SpanStart, found.Name,
                known?.Counts.TryGetValue(found.Key, out var before) == true ? before : null, !sameText)).ToList());
            if (sameText && known!.World == world)
            {
                finished(file.Path, known);
                continue;
            }

            var counts = new Dictionary<string, int>();
            foreach (var (node, key, _) in declarations)
            {
                token.ThrowIfCancellationRequested();
                var count = 0;
                if (node is ConstructorDeclarationSyntax)
                {
                    if (ModelOf(tree).GetDeclaredSymbol(node, token) is IMethodSymbol constructor)
                        count = ConstructorUses(constructor.OriginalDefinition, trees.Values, ModelOf, creations, made, token).Count();
                }
                else if (Normalize(ModelOf(tree).GetDeclaredSymbol(node, token)) is { } target)
                {
                    foreach (var other in trees.Values)
                    {
                        foreach (var use in NamesOf(other)[target.Name])
                        {
                            if (use.Parent is not { } parent || ModelOf(other).GetDeclaredSymbol(parent, token) is not null)
                                continue;
                            var info = ModelOf(other).GetSymbolInfo(parent, token);
                            if (Normalize(info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is { } symbol &&
                                symbol.Kind != SymbolKind.ErrorType && Matches(symbol, target))
                                count++;
                        }
                    }
                }
                counts[key] = count;
                counted(file.Path, key, count);
            }
            finished(file.Path, new LensCache(hash, world, counts));
        }

        SemanticModel ModelOf(SyntaxTree tree) =>
            models.TryGetValue(tree, out var model) ? model : models[tree] = compilation.GetSemanticModel(tree);

        ILookup<string, SyntaxToken> NamesOf(SyntaxTree tree) => names.TryGetValue(tree, out var found) ? found
            : names[tree] = tree.GetRoot(token).DescendantTokens(descendIntoTrivia: true)
                .Where(use => use.IsKind(SyntaxKind.IdentifierToken) && !InDocumentation(use)).ToLookup(use => use.ValueText);

        // The same for a declaration as long as its name, where it is and its parameters stay.
        static string KeyOf(SyntaxNode node)
        {
            var parts = new List<string>();
            for (var at = node; at is not null; at = at.Parent)
            {
                parts.Add(at switch
                {
                    ConstructorDeclarationSyntax constructor => "#ctor" +
                        $"({string.Join(",", constructor.ParameterList.Parameters.Select(parameter => parameter.Type?.ToString()))})",
                    PropertyDeclarationSyntax property => property.Identifier.ValueText,
                    MethodDeclarationSyntax method => $"{method.Identifier.ValueText}`{method.Arity}" +
                        $"({string.Join(",", method.ParameterList.Parameters.Select(parameter => parameter.Type?.ToString()))})",
                    TypeDeclarationSyntax type => $"{type.Identifier.ValueText}`{type.Arity}",
                    BaseTypeDeclarationSyntax type => type.Identifier.ValueText,
                    DelegateDeclarationSyntax type => $"{type.Identifier.ValueText}`{type.Arity}",
                    BaseNamespaceDeclarationSyntax space => space.Name.ToString(),
                    _ => ""
                });
            }
            parts.Reverse();
            return (node is BaseMethodDeclarationSyntax ? "M:" : node is PropertyDeclarationSyntax ? "P:" : "T:") + string.Join(".", parts.Where(part => part.Length > 0));
        }
    }, token);

    private static bool IsAt(Location location, string path, SyntaxToken word) =>
        Same(location.SourceTree?.FilePath, path) && location.SourceSpan.IntersectsWith(word.Span);

    private static bool Same(string? left, string? right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);

    private static IEnumerable<(SyntaxTree Tree, SyntaxToken Name, bool IsType, bool IsMethod)> Declarations(
        SyntaxTree tree, string name, CancellationToken token)
    {
        foreach (var node in tree.GetRoot(token).DescendantNodes())
        {
            SyntaxToken? identifier = node switch
            {
                BaseTypeDeclarationSyntax type => type.Identifier,
                DelegateDeclarationSyntax type => type.Identifier,
                MethodDeclarationSyntax method => method.Identifier,
                PropertyDeclarationSyntax property => property.Identifier,
                EventDeclarationSyntax member => member.Identifier,
                EnumMemberDeclarationSyntax member => member.Identifier,
                VariableDeclaratorSyntax { Parent.Parent: BaseFieldDeclarationSyntax } field => field.Identifier,
                _ => null
            };
            if (identifier is { } found && found.ValueText == name)
                yield return (tree, found, node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax,
                    node is MethodDeclarationSyntax);
        }
    }

    // Files on disk are parsed once and again only after they have been written.
    private static SyntaxTree? Parse(SourceFile file, CSharpParseOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (file.Text is not null)
            return CSharpSyntaxTree.ParseText(file.Text, options, file.Path, cancellationToken: token);

        try
        {
            var stamp = File.GetLastWriteTimeUtc(file.Path);
            if (Cache.TryGetValue(file.Path, out var cached) && cached.Stamp == stamp && cached.Options.Equals(options))
                return cached.Tree;
            if (EditorFile.Decode(File.ReadAllBytes(file.Path)) is not { } decoded)
                return null;

            var tree = CSharpSyntaxTree.ParseText(decoded.Text, options, file.Path, cancellationToken: token);
            Cache[file.Path] = new Parsed(stamp, options, tree);
            return tree;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
