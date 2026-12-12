using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;

namespace MyIDE;

internal enum CppTokenKind { Name, Number, String, Comment, Directive, Operator }

internal readonly record struct CppToken(CppTokenKind Kind, int Start, int Length)
{
    public int End => Start + Length;
}

// Splits C and C++ source into tokens. A directive is "#" with its word, as in "#include"; the
// <header> after an include is a string.
internal static class CppLexer
{
    public static bool IsWordStart(char character) => char.IsLetter(character) || character is '_' or '$';

    public static bool IsWord(char character) => char.IsLetterOrDigit(character) || character is '_' or '$';

    public static List<CppToken> Read(string text)
    {
        var tokens = new List<CppToken>(text.Length / 5 + 16);
        var index = 0;
        var lineStart = true;
        while (index < text.Length)
        {
            var character = text[index];
            var start = index;
            if (character == '\n')
            {
                lineStart = true;
                index++;
                continue;
            }
            if (char.IsWhiteSpace(character))
            {
                index++;
                continue;
            }
            // A line that goes on in the next: the backslash is nothing.
            if (character == '\\' && index + 1 < text.Length && text[index + 1] is '\n' or '\r')
            {
                index++;
                continue;
            }
            var first = lineStart;
            lineStart = false;
            if (character == '/' && index + 1 < text.Length && text[index + 1] == '/')
            {
                while (index < text.Length && text[index] != '\n')
                    index++;
                tokens.Add(new CppToken(CppTokenKind.Comment, start, index - start));
                lineStart = first;
            }
            else if (character == '/' && index + 1 < text.Length && text[index + 1] == '*')
            {
                var end = text.IndexOf("*/", index + 2, StringComparison.Ordinal);
                index = end < 0 ? text.Length : end + 2;
                tokens.Add(new CppToken(CppTokenKind.Comment, start, index - start));
                lineStart = first;
            }
            else if (character == '#' && first)
            {
                index++;
                while (index < text.Length && text[index] is ' ' or '\t')
                    index++;
                var word = index;
                while (index < text.Length && IsWord(text[index]))
                    index++;
                tokens.Add(new CppToken(CppTokenKind.Directive, start, index - start));
                if (text.AsSpan(word, index - word) is "include" or "import" or "include_next")
                {
                    while (index < text.Length && text[index] is ' ' or '\t')
                        index++;
                    if (index < text.Length && text[index] == '<')
                    {
                        var open = index;
                        while (index < text.Length && text[index] != '>' && text[index] != '\n')
                            index++;
                        if (index < text.Length && text[index] == '>')
                            index++;
                        tokens.Add(new CppToken(CppTokenKind.String, open, index - open));
                    }
                }
            }
            else if (character is '"' or '\'')
            {
                index = Quoted(text, index);
                tokens.Add(new CppToken(CppTokenKind.String, start, index - start));
            }
            else if (char.IsDigit(character) || character == '.' && index + 1 < text.Length && char.IsDigit(text[index + 1]))
            {
                index++;
                while (index < text.Length && (IsWord(text[index]) || text[index] == '.' ||
                           text[index] == '\'' && index + 1 < text.Length && IsWord(text[index + 1]) ||
                           text[index] is '+' or '-' && text[index - 1] is 'e' or 'E' or 'p' or 'P'))
                    index++;
                tokens.Add(new CppToken(CppTokenKind.Number, start, index - start));
            }
            else if (IsWordStart(character))
            {
                while (index < text.Length && IsWord(text[index]))
                    index++;
                // L"…", u8"…", R"x(…)x" and the like: the letters belong to the string.
                if (index < text.Length && text[index] is '"' or '\'' && index - start <= 3 &&
                    text.AsSpan(start, index - start) is "L" or "u" or "U" or "u8" or "R" or "LR" or "uR" or "UR" or "u8R")
                {
                    index = text[index - 1] == 'R' && text[index] == '"' ? Raw(text, index) : Quoted(text, index);
                    tokens.Add(new CppToken(CppTokenKind.String, start, index - start));
                }
                else
                    tokens.Add(new CppToken(CppTokenKind.Name, start, index - start));
            }
            else
            {
                index++;
                tokens.Add(new CppToken(CppTokenKind.Operator, start, 1));
            }
        }
        return tokens;
    }

    // From the opening quote to past the closing one or, when that is missing, to the end of the line.
    private static int Quoted(string text, int index)
    {
        var quote = text[index++];
        while (index < text.Length && text[index] != quote && text[index] != '\n')
            index += text[index] == '\\' && index + 1 < text.Length ? 2 : 1;
        if (index < text.Length && text[index] == quote)
            index++;
        return Math.Min(index, text.Length);
    }

    // R"delimiter( … )delimiter"
    private static int Raw(string text, int quote)
    {
        var open = text.IndexOf('(', quote);
        if (open < 0 || open - quote > 17)
            return Quoted(text, quote);
        var close = ")" + text[(quote + 1)..open] + "\"";
        var end = text.IndexOf(close, open, StringComparison.Ordinal);
        return end < 0 ? text.Length : end + close.Length;
    }
}

internal enum CppStandard { C89, C99, C11, C17, C23, Cpp98, Cpp11, Cpp14, Cpp17, Cpp20, Cpp23, Cpp26 }

// The words of C and C++ as each standard has them.
internal static class CppLanguage
{
    private static readonly string[] Sources = [".c", ".cpp", ".cc", ".cxx", ".c++", ".h", ".hpp", ".hh", ".hxx", ".h++", ".inl", ".ipp", ".tcc"];

    public static bool Handles(string path) => Sources.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static bool IsC(string path) => Path.GetExtension(path).Equals(".c", StringComparison.OrdinalIgnoreCase);

    public static bool IsHeader(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".h" or ".hpp" or ".hh" or ".hxx" or ".h++" or ".inl" or ".ipp" or ".tcc" or "";

    public static CppStandard Latest(bool c) => c ? CppStandard.C23 : CppStandard.Cpp26;

    // What <LanguageStandard> and <LanguageStandard_C> of a project say: stdcpp17, stdc11, stdcpplatest…
    // null when the project does not say, or says "Default".
    public static CppStandard? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "stdcpp11" => CppStandard.Cpp11, "stdcpp14" => CppStandard.Cpp14, "stdcpp17" => CppStandard.Cpp17,
        "stdcpp20" => CppStandard.Cpp20, "stdcpp23" or "stdcpp23preview" => CppStandard.Cpp23,
        "stdcpp26" or "stdcpplatest" => CppStandard.Cpp26,
        "stdc99" => CppStandard.C99, "stdc11" => CppStandard.C11, "stdc17" => CppStandard.C17,
        "stdc23" or "stdc2x" or "stdclatest" => CppStandard.C23,
        // What a project for Linux says, as gcc is told: c++17, gnu++17.
        "c++98" or "gnu++98" or "c++03" or "gnu++03" => CppStandard.Cpp98, "c++11" or "gnu++11" => CppStandard.Cpp11,
        "c++14" or "gnu++14" or "c++1y" or "gnu++1y" => CppStandard.Cpp14, "c++17" or "gnu++17" => CppStandard.Cpp17,
        "c++20" or "gnu++20" or "c++2a" => CppStandard.Cpp20, "c++23" or "gnu++23" or "c++2b" or "gnu++2b" => CppStandard.Cpp23,
        "c89" => CppStandard.C89, "c99" or "gnu99" => CppStandard.C99, "c11" or "gnu11" => CppStandard.C11,
        _ => null
    };

    public static string NameOf(CppStandard standard) => standard switch
    {
        CppStandard.C89 => "C89", CppStandard.C99 => "C99", CppStandard.C11 => "C11", CppStandard.C17 => "C17", CppStandard.C23 => "C23",
        CppStandard.Cpp98 => "C++98", CppStandard.Cpp11 => "C++11", CppStandard.Cpp14 => "C++14", CppStandard.Cpp17 => "C++17",
        CppStandard.Cpp20 => "C++20", CppStandard.Cpp23 => "C++23", _ => "C++26"
    };

    private static readonly string[] C89 =
    [
        "auto", "break", "case", "char", "const", "continue", "default", "do", "double", "else", "enum", "extern", "float", "for",
        "goto", "if", "int", "long", "register", "return", "short", "signed", "sizeof", "static", "struct", "switch", "typedef",
        "union", "unsigned", "void", "volatile", "while"
    ];
    private static readonly string[] C99 = ["inline", "restrict", "_Bool", "_Complex", "_Imaginary"];
    private static readonly string[] C11 = ["_Alignas", "_Alignof", "_Atomic", "_Generic", "_Noreturn", "_Static_assert", "_Thread_local"];
    private static readonly string[] C23 =
    [
        "alignas", "alignof", "bool", "constexpr", "false", "nullptr", "static_assert", "thread_local", "true", "typeof",
        "typeof_unqual", "_BitInt", "_Decimal32", "_Decimal64", "_Decimal128"
    ];
    private static readonly string[] Cpp98 =
    [
        "asm", "bool", "catch", "class", "const_cast", "delete", "dynamic_cast", "explicit", "export", "false", "friend", "inline",
        "mutable", "namespace", "new", "operator", "private", "protected", "public", "reinterpret_cast", "static_cast", "template",
        "this", "throw", "true", "try", "typeid", "typename", "using", "virtual", "wchar_t", "and", "and_eq", "bitand", "bitor",
        "compl", "not", "not_eq", "or", "or_eq", "xor", "xor_eq"
    ];
    private static readonly string[] Cpp11 =
    [
        "alignas", "alignof", "char16_t", "char32_t", "constexpr", "decltype", "noexcept", "nullptr", "static_assert",
        "thread_local", "final", "override"
    ];
    private static readonly string[] Cpp20 =
    [
        "char8_t", "concept", "consteval", "constinit", "co_await", "co_return", "co_yield", "requires", "import", "module"
    ];
    private static readonly string[] Cpp26 = ["contract_assert"];
    // What the compiler of Visual Studio adds, in every standard.
    private static readonly string[] Microsoft =
    [
        "__int8", "__int16", "__int32", "__int64", "__declspec", "__cdecl", "__stdcall", "__fastcall", "__thiscall", "__vectorcall",
        "__forceinline", "__inline", "__try", "__except", "__finally", "__leave", "__uuidof", "__interface", "__super", "__pragma"
    ];

    private static readonly ConcurrentDictionary<CppStandard, HashSet<string>> Sets = new();

    public static HashSet<string> Keywords(CppStandard standard) => Sets.GetOrAdd(standard, static value =>
    {
        IEnumerable<string> words = [.. C89, .. Microsoft];
        if (value <= CppStandard.C23)
        {
            if (value >= CppStandard.C99)
                words = words.Concat(C99);
            if (value >= CppStandard.C11)
                words = words.Concat(C11);
            if (value >= CppStandard.C23)
                words = words.Concat(C23);
        }
        else
        {
            words = words.Concat(Cpp98);
            if (value >= CppStandard.Cpp11)
                words = words.Concat(Cpp11);
            if (value >= CppStandard.Cpp20)
                words = words.Concat(Cpp20);
            if (value >= CppStandard.Cpp26)
                words = words.Concat(Cpp26);
            // "register" is no word of the language since C++17, and "export" came back in C++20.
        }
        return new HashSet<string>(words, StringComparer.Ordinal);
    });
}

// What a project compiles a file with: the standards it names and where its headers are looked for.
internal sealed record CppProjectInfo(string? Standard, string? StandardC, IReadOnlyList<string> IncludeDirectories,
    IReadOnlyDictionary<string, (string? Standard, string? StandardC)> PerFile)
{
    public CppStandard? StandardOf(string path)
    {
        var (cpp, c) = PerFile.TryGetValue(path, out var own) ? own : (Standard, StandardC);
        return CppLanguage.IsC(path) ? CppLanguage.Parse(c) : CppLanguage.Parse(cpp);
    }

    private static readonly Dictionary<string, Task<CppProjectInfo?>> Known = new(StringComparer.OrdinalIgnoreCase);

    // Asked of MSBuild once for a project, a configuration and a state of the project file.
    public static Task<CppProjectInfo?> ReadAsync(string projectPath, string solutionPath, BuildConfiguration? configuration)
    {
        DateTime written;
        try
        {
            written = File.GetLastWriteTimeUtc(projectPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            written = default;
        }
        var key = $"{projectPath}|{configuration?.Name}|{configuration?.Platform}|{written.Ticks}";
        lock (Known)
        {
            if (!Known.TryGetValue(key, out var task))
                Known[key] = task = Task.Run(() => EvaluateAsync(projectPath, solutionPath, configuration));
            return task;
        }
    }

    private static async Task<CppProjectInfo?> EvaluateAsync(string projectPath, string solutionPath, BuildConfiguration? configuration)
    {
        using var evaluation = await NativeProject.EvaluateAsync(projectPath, solutionPath, configuration, "IncludePath", "ClCompile",
            CancellationToken.None);
        if (evaluation is null)
            return null;
        var root = evaluation.RootElement;
        var directory = Path.GetDirectoryName(projectPath)!;
        var directories = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? list)
        {
            foreach (var entry in (list ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var full = Path.GetFullPath(entry.Trim('"'), directory).TrimEnd('\\');
                    if (seen.Add(full) && Directory.Exists(full))
                        directories.Add(full);
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
                {
                }
            }
        }
        string? standard = null, standardC = null;
        var perFile = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("Items", out var items) && items.TryGetProperty("ClCompile", out var compiled))
        {
            foreach (var item in compiled.EnumerateArray())
            {
                string? Text(string name) => item.TryGetProperty(name, out var value) && value.GetString() is { Length: > 0 } text ? text : null;
                Add(Text("AdditionalIncludeDirectories"));
                var (cpp, c) = (Text("LanguageStandard") ?? Text("CppLanguageStandard"), Text("LanguageStandard_C") ?? Text("CLanguageStandard"));
                standard ??= cpp;
                standardC ??= c;
                if (Text("FullPath") is { } full)
                    perFile[full] = (cpp, c);
            }
        }
        // After the directories of the project: those of the compiler and the Windows SDK.
        if (root.TryGetProperty("Properties", out var properties) && properties.TryGetProperty("IncludePath", out var system))
            Add(system.GetString());
        return new CppProjectInfo(standard, standardC, directories, perFile);
    }
}
