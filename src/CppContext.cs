namespace MyIDE;

// The text of one C or C++ file as tokens, with what it declares, for questions about a place in
// it: of what type a name is there, and what stands before a "." or "->".
internal sealed class CppContext
{
    private static readonly HashSet<string> Smart = new(StringComparer.Ordinal)
    {
        "unique_ptr", "shared_ptr", "weak_ptr", "optional", "auto_ptr", "CComPtr", "CComQIPtr", "ComPtr", "com_ptr", "_com_ptr_t"
    };

    private static readonly HashSet<string> ElementNames = new(StringComparer.Ordinal)
    {
        "reference", "const_reference", "value_type", "pointer", "const_pointer", "element_type", "mapped_type", "_Ty", "T"
    };

    private static readonly HashSet<string> NotTypes = new(StringComparer.Ordinal)
    {
        "return", "new", "delete", "throw", "case", "goto", "else", "operator", "template", "using", "typedef", "if", "while", "for",
        "do", "switch", "sizeof", "co_return", "co_yield", "co_await", "namespace", "public", "private", "protected", "in"
    };

    private static readonly HashSet<string> Qualifiers = new(StringComparer.Ordinal)
    {
        "const", "volatile", "static", "constexpr", "constinit", "mutable", "register", "thread_local", "extern", "inline", "typename",
        "struct", "class", "enum", "union"
    };

    public string Text { get; }
    public List<CppToken> Tokens { get; }
    public CppFile File { get; }

    public CppContext(string text)
    {
        Text = text;
        Tokens = CppLexer.Read(text);
        Tokens.RemoveAll(token => token.Kind == CppTokenKind.Comment);
        File = CppParser.Parse(text);
    }

    public string S(int index) => index >= 0 && index < Tokens.Count ? Text.Substring(Tokens[index].Start, Tokens[index].Length) : "";

    public bool Op(int index, char character) =>
        index >= 0 && index < Tokens.Count && Tokens[index].Kind == CppTokenKind.Operator && Text[Tokens[index].Start] == character;

    public bool IsName(int index) => index >= 0 && index < Tokens.Count && Tokens[index].Kind == CppTokenKind.Name;

    private bool Arrow(int index) => Op(index, '>') && Op(index - 1, '-') && Tokens[index].Start == Tokens[index - 1].End;

    private bool Colons(int index) => Op(index, ':') && Op(index - 1, ':') && Tokens[index].Start == Tokens[index - 1].End;

    // The last token that ends at or before the offset; -1 when there is none.
    public int TokenBefore(int offset)
    {
        int low = 0, high = Tokens.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (Tokens[middle].End <= offset)
                low = middle + 1;
            else
                high = middle;
        }
        return low - 1;
    }

    private int MatchBack(int index)
    {
        var close = Text[Tokens[index].Start];
        var open = close switch { ')' => '(', ']' => '[', '}' => '{', _ => '<' };
        var depth = 0;
        for (var k = index; k >= 0; k--)
        {
            if (Tokens[k].Kind != CppTokenKind.Operator)
                continue;
            var character = Text[Tokens[k].Start];
            if (character == close)
                depth++;
            else if (character == open)
            {
                if (--depth == 0)
                    return k;
            }
            else if (close == '>' && character is ';' or '{' or '}')
                return Math.Min(index, k + 1);
        }
        return 0;
    }

    private int Match(int index)
    {
        var open = Text[Tokens[index].Start];
        var close = open switch { '(' => ')', '[' => ']', '{' => '}', _ => '>' };
        var depth = 0;
        for (var k = index; k < Tokens.Count; k++)
        {
            if (Tokens[k].Kind != CppTokenKind.Operator)
                continue;
            var character = Text[Tokens[k].Start];
            if (character == open)
                depth++;
            else if (character == close)
            {
                if (--depth == 0)
                    return k;
            }
            else if (open == '<' && character is ';' or '{' or '}')
                return Math.Max(index, k - 1);
        }
        return Tokens.Count - 1;
    }

    // The class whose member function, or whose body, the offset is in: "" outside every class.
    public string EnclosingClass(int offset)
    {
        CppSymbol? best = null;
        foreach (var symbol in File.Symbols)
        {
            if (symbol.BodyStart >= 0 && symbol.BodyStart <= offset && offset <= symbol.BodyEnd &&
                (best is null || symbol.BodyStart >= best.BodyStart))
                best = symbol;
        }
        if (best is null)
            return "";
        return best.Kind == CppSymbolKind.Function ? CppIndex.LastOf(best.Scope) : best.Name;
    }

    // Where the function body the offset is in begins: names declared before it are not its own.
    private int FunctionStart(int offset)
    {
        var start = 0;
        foreach (var symbol in File.Symbols)
        {
            if (symbol.Kind == CppSymbolKind.Function && symbol.BodyStart >= 0 && symbol.BodyStart <= offset && offset <= symbol.BodyEnd)
                start = Math.Max(start, symbol.Start);
        }
        return start;
    }

    private (string Type, string Argument) TypeBefore(int last)
    {
        var argument = "";
        for (var k = last; k >= 0; k--)
        {
            if (Op(k, '*') || Op(k, '&'))
                continue;
            if (Op(k, '>') && !Arrow(k))
            {
                var open = MatchBack(k);
                for (var inner = open + 1; inner < k; inner++)
                {
                    if (IsName(inner) && !(Op(inner + 1, ':') && Op(inner + 2, ':')) && !Qualifiers.Contains(S(inner)))
                    {
                        argument = S(inner);
                        break;
                    }
                }
                k = open;
                continue;
            }
            if (!IsName(k))
                return ("", "");
            var word = S(k);
            if (Qualifiers.Contains(word))
                continue;
            return NotTypes.Contains(word) || Op(k - 1, '.') || Arrow(k - 1) ? ("", "") : (word, argument);
        }
        return ("", "");
    }

    // The token that declares the name for the code at token limit, as a local variable or a
    // parameter of the function there; -1 when it is not declared in that function.
    public int LocalDeclaration(string name, int limit)
    {
        if (limit < 0)
            return -1;
        var first = FunctionStart(Tokens[Math.Min(limit, Tokens.Count - 1)].Start);
        for (var k = Math.Min(limit, Tokens.Count - 1); k >= 0 && Tokens[k].Start >= first; k--)
        {
            if (!IsName(k) || Tokens[k].Length != name.Length || string.CompareOrdinal(Text, Tokens[k].Start, name, 0, name.Length) != 0)
                continue;
            if (Op(k - 1, '.') || Arrow(k - 1) || Colons(k - 1))
                continue;
            if (!(Op(k + 1, ';') || Op(k + 1, '=') || Op(k + 1, ',') || Op(k + 1, ')') || Op(k + 1, '(') || Op(k + 1, '{') ||
                  Op(k + 1, '[') || Op(k + 1, ':')))
                continue;
            if (TypeBefore(k - 1).Type.Length > 0)
                return k;
        }
        return -1;
    }

    // The type of a local variable or parameter, as far as its declaration tells.
    private (string Type, string Argument)? TypeOfLocal(string name, int limit, int depth)
    {
        var k = LocalDeclaration(name, limit);
        if (k < 0)
            return null;
        var (type, argument) = TypeBefore(k - 1);
        if (type is not ("auto" or "decltype" or "var"))
            return (type, argument);
        if (depth > 4)
            return null;
        // auto: what it is set to tells.
        if (Op(k + 1, '=') || Op(k + 1, '{') || Op(k + 1, '('))
        {
            var from = k + 2;
            if (IsName(from) && S(from) == "new")
                from++;
            var last = from;
            while (IsName(last) && Op(last + 1, ':') && Op(last + 2, ':'))
                last += 3;
            if (IsName(last))
            {
                var word = S(last);
                if (word is "make_unique" or "make_shared" or "make_optional" && Op(last + 1, '<'))
                {
                    for (var inner = last + 2; inner < Match(last + 1); inner++)
                    {
                        if (IsName(inner) && !(Op(inner + 1, ':') && Op(inner + 2, ':')))
                            return (S(inner), "");
                    }
                }
                if (Op(last + 1, '(') || Op(last + 1, '{') || Op(last + 1, '<'))
                {
                    var declared = CppIndex.Find(word);
                    if (declared.Any(found => found.Symbol.Kind is CppSymbolKind.Class or CppSymbolKind.Struct or CppSymbolKind.Union))
                        return (word, "");
                    // A call: the end of the whole expression tells more, as in a.b().c
                }
            }
            var end = from;
            while (end < Tokens.Count && !Op(end, ';') && !Op(end, ','))
                end = Op(end, '(') || Op(end, '[') || Op(end, '{') ? Match(end) + 1 : end + 1;
            return Resolve(end - 1, ".", Tokens[k].Start, depth + 1);
        }
        // for (auto& item : items): an element of what is gone through.
        if (Op(k + 1, ':'))
        {
            var end = k + 2;
            while (end < Tokens.Count && !Op(end, ')') && !Op(end, ';'))
                end = Op(end, '(') || Op(end, '[') || Op(end, '{') ? Match(end) + 1 : end + 1;
            return Resolve(end - 1, ".", Tokens[k].Start, depth + 1) is { Argument.Length: > 0 } container ? (container.Argument, "") : null;
        }
        return null;
    }

    // The type of the expression that ends at token last and is followed by the operator: ".",
    // "->" or "::". For "::" the name of the class or namespace itself. null when it cannot be told.
    public (string Type, string Argument)? Resolve(int last, string after, int offset, int depth = 0)
    {
        var segments = new List<(string Name, bool Call, bool Indexed, string After, int Token)>();
        var k = last;
        var next = after;
        while (k >= 0)
        {
            var (call, indexed) = (false, false);
            while (Op(k, ')') || Op(k, ']'))
            {
                if (Op(k, ')'))
                    call = true;
                else
                    indexed = true;
                k = MatchBack(k) - 1;
            }
            if (Op(k, '>') && !Arrow(k) && (call || next == "::"))
                k = MatchBack(k) - 1;
            if (!IsName(k))
                return null;
            segments.Add((S(k), call, indexed, next, k));
            k--;
            if (Op(k, '.'))
            {
                next = ".";
                k--;
            }
            else if (Arrow(k))
            {
                next = "->";
                k -= 2;
            }
            else if (Colons(k))
            {
                next = "::";
                k -= 2;
                if (!IsName(k) && !Op(k, '>'))
                    break;
            }
            else
                break;
        }
        segments.Reverse();
        (string Type, string Argument)? current = null;
        var owner = EnclosingClass(offset);
        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index];
            if (index == 0)
            {
                if (segment.Name == "this")
                    current = owner.Length > 0 ? (owner, "") : null;
                else if (segment.After == "::")
                    current = (segment.Name, "");
                else
                {
                    current = TypeOfLocal(segment.Name, segment.Token, depth);
                    current ??= Member(owner.Length > 0 ? CppIndex.Members(owner) : [], segment);
                    current ??= Member([.. CppIndex.Find(segment.Name)], segment);
                }
            }
            else if (current is { } scope)
            {
                current = Member(CppIndex.Members(scope.Type), segment);
                // What a container gives back is named by a parameter of its template, or by a
                // name it has for one: that is the type between its angle brackets.
                if (scope.Argument.Length > 0 && current is { } given &&
                    (ElementNames.Contains(given.Type) || CppIndex.Members(given.Type).Count == 0))
                    current = (scope.Argument, "");
            }
            else
                current = null;
            if (current is not { } value)
                return null;
            if (segment.Indexed && value.Argument.Length > 0)
                value = (value.Argument, "");
            if (segment.After == "->" && Smart.Contains(value.Type) && value.Argument.Length > 0)
                value = (value.Argument, "");
            current = value;
        }
        return current is { Type.Length: > 0 } ? current : null;
    }

    private static (string Type, string Argument)? Member(List<(string File, CppSymbol Symbol)> members,
        (string Name, bool Call, bool Indexed, string After, int Token) segment)
    {
        CppSymbol? best = null;
        foreach (var (_, symbol) in members)
        {
            if (symbol.Name != segment.Name || symbol.Kind == CppSymbolKind.Macro)
                continue;
            if (best is null || symbol.Kind == CppSymbolKind.Function == segment.Call && best.Kind == CppSymbolKind.Function != segment.Call ||
                best.Type.Length == 0 && symbol.Type.Length > 0)
                best = symbol;
        }
        if (best is null)
            return null;
        if (best.Kind is CppSymbolKind.Class or CppSymbolKind.Struct or CppSymbolKind.Union or CppSymbolKind.Namespace or CppSymbolKind.Enum)
            return (best.Name, "");
        // A constructor called by the name of its class makes a value of that class.
        if (best.Kind == CppSymbolKind.Function && best.Type.Length == 0 && best.Name == CppIndex.LastOf(best.Scope))
            return (best.Name, "");
        return best.Type is "" or "auto" or "void" ? null : (best.Type, best.TypeArgument);
    }
}
