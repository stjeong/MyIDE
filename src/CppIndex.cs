using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyIDE;

internal enum CppSymbolKind { Macro, Namespace, Class, Struct, Union, Enum, Enumerator, Typedef, Function, Variable }

// Something a file declares. Scope: the namespaces and classes around it, "geo::Shape". Type: the
// name of the type of a variable or of what a function returns, and TypeArgument the first type
// between its angle brackets, as Rect in vector<Rect>. Start: where the name is in the text.
internal sealed record CppSymbol(string Name, CppSymbolKind Kind, string Scope, int Start, int Line, string Signature,
    string Type, string TypeArgument, bool IsDefinition, string[] Bases, int BodyStart, int BodyEnd);

internal sealed record CppInclude(string Name, bool Angled);

internal sealed record CppFile(List<CppSymbol> Symbols, List<CppInclude> Includes);

// Reads the declarations of a C or C++ file without compiling it: namespaces, types with their
// members, functions, variables, typedefs, macros and the files it includes. Bodies of functions
// are passed over. Both branches of a conditional are read, as if each were compiled.
internal sealed class CppParser
{
    private static readonly HashSet<string> Reserved = [.. CppLanguage.Keywords(CppStandard.Cpp26), .. CppLanguage.Keywords(CppStandard.C23)];

    private static readonly HashSet<string> Specifiers = new(StringComparer.Ordinal)
    {
        "const", "volatile", "static", "inline", "virtual", "constexpr", "consteval", "constinit", "extern", "mutable", "explicit",
        "friend", "typename", "register", "thread_local", "__cdecl", "__stdcall", "__fastcall", "__vectorcall", "__thiscall",
        "__forceinline", "__inline", "WINAPI", "CALLBACK", "APIENTRY", "STDMETHODCALLTYPE", "STDAPICALLTYPE", "WINAPIV", "noexcept",
        "struct", "class", "enum", "union", "restrict", "__restrict", "final", "override"
    };

    private static readonly HashSet<string> PseudoCalls = new(StringComparer.Ordinal)
    {
        "__declspec", "alignas", "decltype", "__attribute__", "noexcept", "throw", "requires", "__pragma", "_Alignas", "typeof"
    };

    private readonly string text;
    private readonly List<CppToken> t;
    private readonly List<CppSymbol> symbols = [];
    private readonly List<CppInclude> includes = [];
    private readonly List<int> lineStarts = [0];
    private int i;

    private CppParser(string text)
    {
        this.text = text;
        t = CppLexer.Read(text);
        t.RemoveAll(token => token.Kind == CppTokenKind.Comment);
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '\n')
                lineStarts.Add(index + 1);
        }
    }

    public static CppFile Parse(string text)
    {
        var parser = new CppParser(text);
        try
        {
            // A closing brace too many ends a block early: reading goes on behind it.
            while (parser.i < parser.t.Count)
                parser.Block("");
        }
        catch (Exception error) when (error is IndexOutOfRangeException or ArgumentOutOfRangeException or InvalidOperationException)
        {
            Trace.TraceWarning("C++ declarations read only in part: {0}", error.Message);
        }
        return new CppFile(parser.symbols, parser.includes);
    }

    private string S(int index) => index >= 0 && index < t.Count ? text.Substring(t[index].Start, t[index].Length) : "";

    private bool Op(int index, char character) =>
        index >= 0 && index < t.Count && t[index].Kind == CppTokenKind.Operator && text[t[index].Start] == character;

    private bool IsName(int index) => index >= 0 && index < t.Count && t[index].Kind == CppTokenKind.Name;

    private bool Name(int index, string word) =>
        IsName(index) && t[index].Length == word.Length && string.CompareOrdinal(text, t[index].Start, word, 0, word.Length) == 0;

    private bool Colons(int index) => Op(index, ':') && Op(index + 1, ':') && t[index + 1].Start == t[index].End;

    private static string Join(string scope, string name) => scope.Length == 0 ? name : name.Length == 0 ? scope : scope + "::" + name;

    private int LineOf(int offset)
    {
        var found = lineStarts.BinarySearch(offset);
        return found >= 0 ? found + 1 : ~found;
    }

    // The index of the bracket that closes the one at index; the last token when it is not closed.
    private int Match(int index)
    {
        var open = text[t[index].Start];
        var close = open switch { '(' => ')', '[' => ']', '{' => '}', _ => '>' };
        var depth = 0;
        for (var k = index; k < t.Count; k++)
        {
            if (t[k].Kind != CppTokenKind.Operator)
                continue;
            var character = text[t[k].Start];
            if (character == open)
                depth++;
            else if (character == close)
            {
                if (--depth == 0)
                    return k;
            }
            else if (open == '<' && character is ';' or '{' or '}')
                return Math.Max(index, k - 1);
            else if (open == '<' && character == '(')
                k = Match(k);
        }
        return t.Count - 1;
    }

    private int MatchBack(int index)
    {
        var close = text[t[index].Start];
        var open = close switch { ')' => '(', ']' => '[', '}' => '{', _ => '<' };
        var depth = 0;
        for (var k = index; k >= 0; k--)
        {
            if (t[k].Kind != CppTokenKind.Operator)
                continue;
            var character = text[t[k].Start];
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

    private void Add(string name, CppSymbolKind kind, string scope, int token, string signature = "", string type = "",
        string argument = "", bool definition = false, string[]? bases = null, int bodyStart = -1, int bodyEnd = -1)
    {
        if (name.Length == 0 || token < 0 || token >= t.Count)
            return;
        symbols.Add(new CppSymbol(name, kind, scope, t[token].Start, LineOf(t[token].Start), signature, type, argument, definition,
            bases ?? [], bodyStart, bodyEnd));
    }

    private string Collapse(int from, int to)
    {
        to = Math.Min(Math.Min(to, text.Length), from + 400);
        if (to <= from)
            return "";
        var builder = new StringBuilder(to - from);
        var space = false;
        for (var index = from; index < to; index++)
        {
            if (char.IsWhiteSpace(text[index]))
                space = builder.Length > 0;
            else
            {
                if (space)
                    builder.Append(' ');
                space = false;
                builder.Append(text[index]);
            }
        }
        return builder.Length > 160 ? builder.ToString(0, 160) + "…" : builder.ToString();
    }

    private void Block(string scope)
    {
        while (i < t.Count)
        {
            if (Op(i, '}'))
            {
                i++;
                return;
            }
            if (t[i].Kind == CppTokenKind.Directive)
            {
                Directive(scope);
                continue;
            }
            var before = i;
            Statement(scope);
            if (i == before)
                i++;
        }
    }

    // The end of the line a directive is on, with the lines a backslash joins to it.
    private int EndOfLine(int offset)
    {
        while (true)
        {
            var end = text.IndexOf('\n', offset);
            if (end < 0)
                return text.Length;
            var last = end - 1;
            if (last >= 0 && text[last] == '\r')
                last--;
            if (last < 0 || text[last] != '\\')
                return end;
            offset = end + 1;
        }
    }

    private void Directive(string scope)
    {
        var word = S(i).TrimStart('#').Trim();
        var end = EndOfLine(t[i].Start);
        var first = i + 1 < t.Count && t[i + 1].Start < end ? i + 1 : -1;
        if (word == "define" && IsName(first))
            Add(S(first), CppSymbolKind.Macro, "", first, Collapse(t[i].Start, end));
        else if (word is "include" or "import" && first >= 0 && t[first].Kind == CppTokenKind.String && t[first].Length > 2)
        {
            var name = S(first);
            if (name[0] is '<' or '"')
                includes.Add(new CppInclude(name[1..].TrimEnd('>', '"'), name[0] == '<'));
        }
        i++;
        while (i < t.Count && t[i].Start < end)
            i++;
    }

    private void SkipStatement()
    {
        while (i < t.Count)
        {
            if (Op(i, '(') || Op(i, '['))
                i = Match(i) + 1;
            else if (Op(i, '{'))
            {
                i = Match(i) + 1;
                if (Op(i, ';'))
                    i++;
                return;
            }
            else if (Op(i, ';'))
            {
                i++;
                return;
            }
            else if (Op(i, '}') || t[i].Kind == CppTokenKind.Directive)
                return;
            else
                i++;
        }
    }

    private void Statement(string scope)
    {
        while (i < t.Count)
        {
            if (Name(i, "template") && Op(i + 1, '<'))
                i = Match(i + 1) + 1;
            else if (Op(i, '[') && Op(i + 1, '['))
                i = Match(i) + 1;
            else if ((Name(i, "__declspec") || Name(i, "alignas")) && Op(i + 1, '('))
                i = Match(i + 1) + 1;
            else if (Name(i, "extern") && i + 1 < t.Count && t[i + 1].Kind == CppTokenKind.String)
            {
                if (Op(i + 2, '{'))
                {
                    i += 3;
                    Block(scope);
                    return;
                }
                i += 2;
            }
            else if (Name(i, "inline") && Name(i + 1, "namespace") || Name(i, "export"))
                i++;
            // A macro before a declaration, as _EXPORT_STD of the standard library and the
            // export macros of a DLL are.
            else if (IsName(i) && IsName(i + 1) && S(i + 1) is "template" or "class" or "struct" or "union" or "enum" or "namespace"
                         or "using" or "extern" or "inline" or "constexpr" or "typedef" &&
                     S(i).All(letter => char.IsUpper(letter) || char.IsDigit(letter) || letter == '_'))
                i++;
            else
                break;
        }
        if (i >= t.Count || Op(i, '}') || t[i].Kind == CppTokenKind.Directive)
            return;
        var start = i;
        if (Op(i, ';'))
        {
            i++;
            return;
        }
        if (Op(i, '{'))
        {
            i = Match(i) + 1;
            return;
        }
        if (Name(i, "namespace"))
        {
            Namespace(scope);
            return;
        }
        if ((Name(i, "public") || Name(i, "private") || Name(i, "protected")) && Op(i + 1, ':') && !Colons(i + 1))
        {
            i += 2;
            return;
        }
        if (Name(i, "using"))
        {
            Using(scope);
            return;
        }
        if (Name(i, "friend") || Name(i, "static_assert") || Name(i, "_Static_assert"))
        {
            SkipStatement();
            return;
        }
        // A macro that stands alone on its line, without a semicolon: DECLARE_MESSAGE_MAP()
        if (IsName(i) && Op(i + 1, '(') && S(i) is { Length: >= 3 } word && word.All(letter => char.IsUpper(letter) || char.IsDigit(letter) || letter == '_'))
        {
            var close = Match(i + 1);
            if (close + 1 < t.Count && !Op(close + 1, ';') && !Op(close + 1, '{') && !Op(close + 1, ':') &&
                LineOf(t[close + 1].Start) > LineOf(t[close].Start))
            {
                i = close + 1;
                return;
            }
        }
        var isTypedef = false;
        if (Name(i, "typedef"))
        {
            isTypedef = true;
            i++;
        }
        if (!TypeDefinition(scope, isTypedef))
            Declaration(scope, start, isTypedef);
    }

    private void Namespace(string scope)
    {
        i++;
        var parts = new List<(string Name, int Token)>();
        while (IsName(i))
        {
            parts.Add((S(i), i));
            i++;
            if (!Colons(i))
                break;
            i += 2;
            if (Name(i, "inline"))
                i++;
        }
        if (!Op(i, '{'))
        {
            SkipStatement();
            return;
        }
        foreach (var (name, token) in parts)
        {
            Add(name, CppSymbolKind.Namespace, scope, token, "namespace " + Join(scope, name));
            scope = Join(scope, name);
        }
        i++;
        Block(scope);
    }

    private void Using(string scope)
    {
        var start = i++;
        if (IsName(i) && !Name(i, "namespace") && Op(i + 1, '='))
        {
            var name = i;
            var end = i + 2;
            while (end < t.Count && !Op(end, ';') && !Op(end, '}'))
                end = Op(end, '(') || Op(end, '[') || Op(end, '{') ? Match(end) + 1 : end + 1;
            var (type, argument) = TypeBefore(end - 1, i + 2);
            Add(S(name), CppSymbolKind.Typedef, scope, name, Collapse(t[start].Start, end < t.Count ? t[end].Start : text.Length), type, argument);
            i = end;
            if (Op(i, ';'))
                i++;
            return;
        }
        SkipStatement();
    }

    // class, struct, union or enum with a body. false when it is something else, such as a
    // declaration of a variable whose type is named with "struct".
    private bool TypeDefinition(string scope, bool isTypedef)
    {
        var k = i;
        CppSymbolKind kind;
        var scoped = false;
        if (Name(k, "class"))
            kind = CppSymbolKind.Class;
        else if (Name(k, "struct") || Name(k, "__interface"))
            kind = CppSymbolKind.Struct;
        else if (Name(k, "union"))
            kind = CppSymbolKind.Union;
        else if (Name(k, "enum"))
        {
            kind = CppSymbolKind.Enum;
            if (Name(k + 1, "class") || Name(k + 1, "struct"))
            {
                scoped = true;
                k++;
            }
        }
        else
            return false;
        var head = k++;
        while (true)
        {
            if ((Name(k, "__declspec") || Name(k, "alignas")) && Op(k + 1, '('))
                k = Match(k + 1) + 1;
            else if (Op(k, '[') && Op(k + 1, '['))
                k = Match(k) + 1;
            else
                break;
        }
        var (name, nameToken, qualifier) = ("", -1, "");
        while (IsName(k) && !Name(k, "final"))
        {
            (name, nameToken) = (S(k), k);
            k++;
            if (Op(k, '<'))
                k = Match(k) + 1;
            if (Colons(k))
            {
                qualifier = Join(qualifier, name);
                k += 2;
            }
        }
        if (Name(k, "final"))
            k++;
        var bases = new List<string>();
        if (Op(k, ':') && !Colons(k))
        {
            k++;
            var last = "";
            while (k < t.Count && !Op(k, '{') && !Op(k, ';') && !Op(k, '}'))
            {
                if (IsName(k))
                {
                    if (S(k) is not ("public" or "private" or "protected" or "virtual"))
                        last = S(k);
                    k++;
                    if (Op(k, '<'))
                        k = Match(k) + 1;
                    continue;
                }
                if (Op(k, ','))
                {
                    if (last.Length > 0)
                        bases.Add(last);
                    last = "";
                }
                k++;
            }
            if (last.Length > 0)
                bases.Add(last);
        }
        if (!Op(k, '{'))
            return false;

        var outer = Join(scope, qualifier);
        var added = -1;
        if (name.Length > 0)
        {
            added = symbols.Count;
            Add(name, kind, outer, nameToken, Collapse(t[head].Start, t[k].Start), definition: true, bases: [.. bases], bodyStart: t[k].Start);
        }
        var inner = name.Length > 0 ? Join(outer, name) : scope;
        i = k + 1;
        if (kind == CppSymbolKind.Enum)
            Enumerators(scoped ? inner : scope, name);
        else
            Block(inner);
        if (added >= 0 && added < symbols.Count && i > 0)
            symbols[added] = symbols[added] with { BodyEnd = t[Math.Min(i, t.Count) - 1].End };
        // What is declared with the type right away: "} name;" and for a typedef its names.
        while (i < t.Count && !Op(i, ';') && !Op(i, '}') && t[i].Kind != CppTokenKind.Directive)
        {
            if (IsName(i) && !Reserved.Contains(S(i)) && (Op(i + 1, ',') || Op(i + 1, ';') || Op(i + 1, '[') || Op(i + 1, '=')))
                Add(S(i), isTypedef ? CppSymbolKind.Typedef : CppSymbolKind.Variable, scope, i, (isTypedef ? "typedef " : "") + name + " " + S(i), name);
            i = Op(i, '(') || Op(i, '[') || Op(i, '{') ? Match(i) + 1 : i + 1;
        }
        if (Op(i, ';'))
            i++;
        return true;
    }

    private void Enumerators(string scope, string type)
    {
        var expects = true;
        while (i < t.Count && !Op(i, '}'))
        {
            if (t[i].Kind == CppTokenKind.Directive)
            {
                Directive(scope);
                continue;
            }
            if (expects && IsName(i))
                Add(S(i), CppSymbolKind.Enumerator, scope, i, type.Length > 0 ? $"enum {type}::{S(i)}" : $"enum {S(i)}", type);
            expects = Op(i, ',');
            i = Op(i, '(') || Op(i, '{') ? Match(i) + 1 : i + 1;
        }
        if (Op(i, '}'))
            i++;
    }

    // The name of the type that ends at token last, looking back as far as token first.
    private (string Type, string Argument) TypeBefore(int last, int first)
    {
        var argument = "";
        for (var k = last; k >= first && k >= 0; k--)
        {
            if (Op(k, '*') || Op(k, '&') || Op(k, ']') || Op(k, '['))
                continue;
            if (Op(k, '>'))
            {
                var open = MatchBack(k);
                for (var inner = open + 1; inner < k; inner++)
                {
                    if (IsName(inner) && !Colons(inner + 1) && !Specifiers.Contains(S(inner)))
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
            if (Specifiers.Contains(word))
                continue;
            return word is "return" or "new" or "delete" or "throw" or "case" or "goto" or "else" or "operator" or "template" or "using" or "typedef"
                ? ("", "") : (word, argument);
        }
        return ("", "");
    }

    private void Declaration(string scope, int start, bool isTypedef)
    {
        int k = i, firstParen = -1, equals = -1, end = -1;
        var initializers = false;
        while (k < t.Count)
        {
            if (t[k].Kind == CppTokenKind.Directive || Op(k, '}') || Op(k, ';'))
            {
                end = k;
                break;
            }
            if (Op(k, '('))
            {
                if (firstParen < 0 && equals < 0 && !(IsName(k - 1) && PseudoCalls.Contains(S(k - 1))))
                    firstParen = k;
                k = Match(k) + 1;
                continue;
            }
            if (Op(k, '['))
            {
                k = Match(k) + 1;
                continue;
            }
            if (Op(k, '=') && equals < 0 && firstParen < 0 && !Name(k - 1, "operator") && !Op(k - 1, '=') && !Op(k - 1, '!') &&
                !Op(k - 1, '<') && !Op(k - 1, '>') && !Op(k + 1, '='))
                equals = k;
            else if (Op(k, ':') && !Colons(k) && !Colons(k - 1) && firstParen >= 0)
                initializers = true;
            else if (Op(k, '{'))
            {
                // A value in braces: after "=", of a variable, or of a member in a constructor.
                if (firstParen < 0 && (equals >= 0 || IsName(k - 1) && k - 1 > i) || initializers && (IsName(k - 1) || Op(k - 1, '>')))
                {
                    k = Match(k) + 1;
                    continue;
                }
                end = k;
                break;
            }
            k++;
        }
        if (end < 0)
        {
            i = t.Count;
            return;
        }
        var body = Op(end, '{');
        var (bodyStart, bodyEnd) = (-1, -1);
        if (body)
        {
            var close = Match(end);
            (bodyStart, bodyEnd) = (t[end].Start, t[close].End);
        }
        var from = i;
        if (firstParen >= 0)
            Function(scope, start, from, firstParen, end, isTypedef, body, bodyStart, bodyEnd);
        else if (!body || equals >= 0)
            Variables(scope, start, from, equals >= 0 ? equals : end, end, isTypedef);
        i = end;
        if (body)
            i = Match(end) + 1;
        else if (Op(i, ';'))
            i++;
    }

    private void Function(string scope, int start, int from, int paren, int end, bool isTypedef, bool body, int bodyStart, int bodyEnd)
    {
        var signature = Collapse(t[start].Start, t[end].Start);
        if (isTypedef)
        {
            // typedef void (*Handler)(int);
            for (var inner = Match(paren) - 1; inner > paren; inner--)
            {
                if (IsName(inner))
                {
                    Add(S(inner), CppSymbolKind.Typedef, scope, inner, signature);
                    break;
                }
            }
            return;
        }
        var j = paren - 1;
        string name;
        if (IsName(j) && !Name(j, "operator"))
        {
            name = S(j);
            if (Name(j - 1, "operator"))
            {
                name = "operator " + name;
                j--;
            }
            else if (Reserved.Contains(name))
                return;
            else if (Op(j - 1, '~'))
            {
                name = "~" + name;
                j--;
            }
        }
        else
        {
            var back = j;
            while (back >= from && !IsName(back) && paren - back <= 4)
                back--;
            if (back < from || !Name(back, "operator"))
                return;
            name = "operator" + text[t[back].End..t[paren].Start].Trim();
            if (name == "operator")
                name = "operator()";
            j = back;
        }
        var qualifier = "";
        var q = j - 1;
        while (q - 1 >= from && Colons(q - 1))
        {
            var owner = q - 2;
            if (Op(owner, '>'))
                owner = MatchBack(owner) - 1;
            if (!IsName(owner))
                break;
            qualifier = Join(S(owner), qualifier);
            q = owner - 1;
        }
        var (type, argument) = TypeBefore(q, from);
        var owning = Join(scope, qualifier);
        var last = owning.Length == 0 ? "" : owning[(owning.LastIndexOf(':') + 1)..];
        // Without a type it is a constructor, a destructor or a conversion; anything else is a call.
        if (type.Length == 0 && !(name.StartsWith('~') || name.StartsWith("operator", StringComparison.Ordinal) || name == last))
            return;
        Add(name, CppSymbolKind.Function, owning, j, signature, type, argument, body, bodyStart: bodyStart, bodyEnd: bodyEnd);
    }

    private void Variables(string scope, int start, int from, int stop, int end, bool isTypedef)
    {
        if (IsName(from) && S(from) is "return" or "goto" or "delete" or "throw" or "case" or "break" or "continue" or "else" or "if"
                or "for" or "while" or "do" or "switch" or "try" or "catch" or "co_return" or "co_yield")
            return;
        // The declarators, between the commas that are outside every bracket.
        var pieces = new List<(int First, int Last)>();
        var (piece, angles) = (from, 0);
        for (var k = from; k < stop; k++)
        {
            if (Op(k, '(') || Op(k, '[') || Op(k, '{'))
            {
                k = Match(k);
                continue;
            }
            if (Op(k, '<'))
                angles++;
            else if (Op(k, '>') && angles > 0)
                angles--;
            else if (Op(k, ',') && angles == 0)
            {
                pieces.Add((piece, k - 1));
                piece = k + 1;
            }
        }
        pieces.Add((piece, stop - 1));
        var (type, argument) = ("", "");
        for (var index = 0; index < pieces.Count; index++)
        {
            var (first, last) = pieces[index];
            // A bit field: the name is before the colon.
            for (var k = first; k <= last; k++)
            {
                if (Op(k, ':') && !Colons(k) && !Colons(k - 1))
                {
                    last = k - 1;
                    break;
                }
            }
            while (last >= first && (Op(last, ']') || Op(last, '}') || Op(last, ')')))
                last = MatchBack(last) - 1;
            if (last < first || !IsName(last) || Reserved.Contains(S(last)))
                return;
            if (index == 0)
            {
                (type, argument) = TypeBefore(last - 1, from);
                if (type.Length == 0)
                    return;
            }
            Add(S(last), isTypedef ? CppSymbolKind.Typedef : CppSymbolKind.Variable, scope, last, Collapse(t[start].Start, t[end].Start), type, argument);
        }
    }
}

// What the files of the open projects and the headers they include declare. A file is read once
// for a state of its content: what was read is kept in .myide\cpp of the solution under the hash
// of the content, so that a header is not read again when the program is started the next time,
// nor when another project includes the same one.
internal static class CppIndex
{
    private const string Format = "v1";
    private const int MaximumFiles = 8000;

    private sealed record Entry(CppFile File, long Length, DateTime Written);

    private static readonly ConcurrentDictionary<string, Entry> Files = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string?> Resolved = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();
    private static string? cacheDirectory;
    private static Task chain = Task.CompletedTask;
    private static int version, builtVersion = -1;
    private static Dictionary<string, List<(string File, CppSymbol Symbol)>> byName = new(StringComparer.Ordinal);
    private static Dictionary<string, List<(string File, CppSymbol Symbol)>> byScope = new(StringComparer.Ordinal);
    private static string[] names = [];

    // How many files were read anew and how many came from the cache, since the program started.
    public static int Parsed, FromCache;

    // The .myide directory of this solution or folder holds the cache; null: nothing is kept.
    public static void SetHome(string? directory)
    {
        cacheDirectory = directory is null ? null : Path.Combine(directory, ".myide", "cpp", Format);
    }

    // Reads the file, the files given with it and every header they include, in the background.
    // text: what an editor has of the file, which may differ from what is on disk.
    public static Task RequestAsync(string path, string? text, IReadOnlyList<string> includeDirectories, IReadOnlyList<string> others)
    {
        lock (Gate)
        {
            chain = chain.ContinueWith(_ => Run(path, text, includeDirectories, others), TaskScheduler.Default);
            return chain;
        }
    }

    private static void Run(string path, string? text, IReadOnlyList<string> directories, IReadOnlyList<string> others)
    {
        try
        {
            var key = string.Join('|', directories).GetHashCode();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();
            void Follow(string file, CppFile content)
            {
                foreach (var include in content.Includes)
                {
                    if (Resolve(file, include, directories, key) is { } header && !visited.Contains(header))
                        queue.Enqueue(header);
                }
            }
            if (text is not null)
            {
                var content = CppParser.Parse(text);
                Files[path] = new Entry(content, -1, default);
                Interlocked.Increment(ref version);
                visited.Add(path);
                Follow(path, content);
            }
            else
                queue.Enqueue(path);
            foreach (var other in others)
                queue.Enqueue(other);
            while (queue.TryDequeue(out var file) && visited.Count < MaximumFiles)
            {
                if (visited.Add(file) && Load(file) is { } content)
                    Follow(file, content);
            }
        }
        catch (Exception error)
        {
            Trace.TraceWarning("C++ index: {0}", error);
        }
    }

    // The file an #include names: beside the including file for one in quotes, then in the
    // directories of the project and of the compiler, in their order.
    public static string? Resolve(string from, CppInclude include, IReadOnlyList<string> directories, int key = 0)
    {
        try
        {
            if (!include.Angled && Path.GetDirectoryName(from) is { } beside)
            {
                var near = Path.GetFullPath(Path.Combine(beside, include.Name));
                if (File.Exists(near))
                    return near;
            }
            if (key == 0)
                key = string.Join('|', directories).GetHashCode();
            return Resolved.GetOrAdd($"{key}|{include.Name}", _ =>
            {
                foreach (var directory in directories)
                {
                    var candidate = Path.Combine(directory, include.Name);
                    if (File.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
                return null;
            });
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static CppFile? Load(string file)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists)
                return null;
            if (Files.TryGetValue(file, out var known) && known.Length == info.Length && known.Written == info.LastWriteTimeUtc)
                return known.File;
            var bytes = File.ReadAllBytes(file);
            var hash = Convert.ToHexString(SHA1.HashData(bytes));
            var cached = cacheDirectory is null ? null : Path.Combine(cacheDirectory, hash[..2], hash + ".json");
            CppFile? content = null;
            if (cached is not null && File.Exists(cached))
            {
                try
                {
                    content = JsonSerializer.Deserialize<CppFile>(File.ReadAllBytes(cached));
                    if (content is not null)
                        Interlocked.Increment(ref FromCache);
                }
                catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
                {
                    content = null;
                }
            }
            if (content is null)
            {
                // As an editor reads it, so the places in it are those of the editor.
                content = CppParser.Parse(EditorFile.Decode(bytes)?.Text ?? "");
                Interlocked.Increment(ref Parsed);
                if (cached is not null)
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
                        File.WriteAllBytes(cached, JsonSerializer.SerializeToUtf8Bytes(content));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        Trace.TraceWarning("C++ cache not written: {0}", error.Message);
                    }
                }
            }
            Files[file] = new Entry(content, info.Length, info.LastWriteTimeUtc);
            Interlocked.Increment(ref version);
            return content;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static void Build()
    {
        lock (Gate)
        {
            var current = Volatile.Read(ref version);
            if (builtVersion == current)
                return;
            var named = new Dictionary<string, List<(string, CppSymbol)>>(StringComparer.Ordinal);
            var scoped = new Dictionary<string, List<(string, CppSymbol)>>(StringComparer.Ordinal);
            foreach (var (file, entry) in Files)
            {
                foreach (var symbol in entry.File.Symbols)
                {
                    if (!named.TryGetValue(symbol.Name, out var list))
                        named[symbol.Name] = list = [];
                    list.Add((file, symbol));
                    if (symbol.Scope.Length == 0)
                        continue;
                    var owner = LastOf(symbol.Scope);
                    if (!scoped.TryGetValue(owner, out var members))
                        scoped[owner] = members = [];
                    members.Add((file, symbol));
                }
            }
            var sorted = named.Keys.ToArray();
            Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
            (byName, byScope, names, builtVersion) = (named, scoped, sorted, current);
        }
    }

    public static string LastOf(string qualified) => qualified[(qualified.LastIndexOf(':') + 1)..];

    public static int FileCount => Files.Count;

    public static CppFile? FileOf(string path) => Files.TryGetValue(path, out var entry) ? entry.File : null;

    public static IReadOnlyList<(string File, CppSymbol Symbol)> Find(string name)
    {
        Build();
        return byName.TryGetValue(name, out var found) ? found : [];
    }

    // The names that begin with the prefix, whatever the case of their letters.
    public static IEnumerable<(string File, CppSymbol Symbol)> Prefix(string prefix)
    {
        Build();
        var (all, table) = (names, byName);
        int low = 0, high = all.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (StringComparer.OrdinalIgnoreCase.Compare(all[middle], prefix) < 0)
                low = middle + 1;
            else
                high = middle;
        }
        for (var index = low; index < all.Length && all[index].StartsWith(prefix, StringComparison.OrdinalIgnoreCase); index++)
        {
            foreach (var found in table[all[index]])
                yield return found;
        }
    }

    // Whether the scope, as "geo::Shape", is a class, structure or union and not a namespace.
    public static bool IsType(string scope)
    {
        if (scope.Length == 0)
            return false;
        Build();
        return byName.TryGetValue(LastOf(scope), out var declared) &&
               declared.Any(found => found.Symbol.Kind is CppSymbolKind.Class or CppSymbolKind.Struct or CppSymbolKind.Union) &&
               !declared.Any(found => found.Symbol.Kind == CppSymbolKind.Namespace);
    }

    // What a type, or a namespace, of that name holds: its own members and those of its bases;
    // for a typedef, those of the type it stands for.
    public static List<(string File, CppSymbol Symbol)> Members(string type)
    {
        Build();
        var (named, scoped) = (byName, byScope);
        var members = new List<(string, CppSymbol)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>([LastOf(type)]);
        while (queue.TryDequeue(out var name) && seen.Count < 64)
        {
            if (name.Length == 0 || !seen.Add(name))
                continue;
            if (scoped.TryGetValue(name, out var own))
                members.AddRange(own);
            if (!named.TryGetValue(name, out var declared))
                continue;
            foreach (var (_, symbol) in declared)
            {
                if (symbol.Kind is CppSymbolKind.Class or CppSymbolKind.Struct or CppSymbolKind.Union)
                {
                    foreach (var parent in symbol.Bases)
                        queue.Enqueue(parent);
                }
                else if (symbol.Kind == CppSymbolKind.Typedef && symbol.Type.Length > 0)
                    queue.Enqueue(symbol.Type);
            }
        }
        return members;
    }
}
