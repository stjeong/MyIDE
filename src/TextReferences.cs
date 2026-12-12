using System.Collections.Concurrent;
using System.IO;
using System.Text.RegularExpressions;

namespace MyIDE;

// The counts of "N references" for Go and Python, by reading the text: a use is the name as a whole
// identifier outside comments and strings, in any file of the language; nothing tells apart two
// things of the same name. What a file contributes — how often each identifier occurs in it, and
// which names it declares — is kept in memory by the file's size and time, or by its text while it
// is open, so only the files that changed are read again.
internal static class TextReferences
{
    internal sealed record Declaration(string Name, int Offset, int NameOffset);

    private sealed record FileIndex(string Stamp, Dictionary<string, int> Uses, Dictionary<string, int> Declared);

    private static readonly ConcurrentDictionary<string, FileIndex> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex GoDeclaration = new(
        @"^func[ \t]+(?:\([^)]*\)[ \t]*)?(?<name>\w+)[ \t]*[\[(]|^type[ \t]+(?<name>\w+)\b", RegexOptions.Multiline);
    private static readonly Regex GoGroupedType = new(@"^type[ \t]*\((?<body>[\s\S]*?)^\)", RegexOptions.Multiline);
    private static readonly Regex GoGroupedName = new(@"^[ \t]+(?<name>\w+)[ \t]+\S", RegexOptions.Multiline);
    private static readonly Regex PythonDeclaration = new(
        @"^[ \t]*(?:async[ \t]+)?(?:def|class)[ \t]+(?<name>\w+)", RegexOptions.Multiline);

    public static bool Handles(string path) => GoEditorSupport.Handles(path) || PythonEditorSupport.Handles(path);

    private static bool IsGo(string path) => GoEditorSupport.Handles(path);

    // Where the identifiers of a text are: not in comments, nor in strings.
    public static List<(int Start, int Length)> Identifiers(string text, bool go)
    {
        var found = new List<(int, int)>();
        var index = 0;
        while (index < text.Length)
        {
            var character = text[index];
            if (char.IsLetter(character) || character == '_')
            {
                var start = index;
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '_'))
                    index++;
                // The prefix of a Python string, as in r"…" and f'…', is not a name.
                if (!go && index < text.Length && text[index] is '"' or '\'' && index - start <= 2)
                    continue;
                found.Add((start, index - start));
            }
            else if (char.IsDigit(character))
            {
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] is '_' or '.'))
                    index++;
            }
            else if (go && character == '/' && index + 1 < text.Length && text[index + 1] == '/' || !go && character == '#')
            {
                index = text.IndexOf('\n', index) is var end and >= 0 ? end : text.Length;
            }
            else if (go && character == '/' && index + 1 < text.Length && text[index + 1] == '*')
            {
                index = text.IndexOf("*/", index + 2, StringComparison.Ordinal) is var end and >= 0 ? end + 2 : text.Length;
            }
            else if (go && character == '`')
            {
                index = text.IndexOf('`', index + 1) is var end and >= 0 ? end + 1 : text.Length;
            }
            else if (!go && character is '"' or '\'' && index + 2 < text.Length && text[index + 1] == character && text[index + 2] == character)
            {
                index = text.IndexOf(new string(character, 3), index + 3, StringComparison.Ordinal) is var end and >= 0 ? end + 3 : text.Length;
            }
            else if (character is '"' or '\'')
            {
                // To the same quote, on the same line; a backslash takes the next character with it.
                index++;
                while (index < text.Length && text[index] != character && text[index] != '\n')
                    index += text[index] == '\\' ? 2 : 1;
                index = Math.Min(index + 1, text.Length);
            }
            else
            {
                index++;
            }
        }
        return found;
    }

    // The functions, methods and types a text declares; in Python the functions and classes.
    public static List<Declaration> Declarations(string path, string text)
    {
        var go = IsGo(path);
        var names = Identifiers(text, go).Select(found => found.Start).ToHashSet();
        var list = new List<Declaration>();
        void Add(Group name)
        {
            // Not what Python itself calls, such as __init__: its uses are not by name.
            if (!names.Contains(name.Index) || name.Value == "_" || name.Value.StartsWith("__", StringComparison.Ordinal) && name.Value.EndsWith("__", StringComparison.Ordinal))
                return;
            var line = name.Index == 0 ? 0 : text.LastIndexOf('\n', name.Index - 1) + 1;
            list.Add(new Declaration(name.Value, line, name.Index));
        }
        foreach (Match match in (go ? GoDeclaration : PythonDeclaration).Matches(text))
            Add(match.Groups["name"]);
        if (go)
        {
            foreach (Match group in GoGroupedType.Matches(text))
            {
                var body = group.Groups["body"];
                foreach (Match item in GoGroupedName.Matches(body.Value))
                {
                    var name = item.Groups["name"];
                    if (names.Contains(body.Index + name.Index))
                    {
                        var at = body.Index + name.Index;
                        list.Add(new Declaration(name.Value, text.LastIndexOf('\n', at - 1) + 1, at));
                    }
                }
            }
        }
        return [.. list.OrderBy(item => item.Offset)];
    }

    private static FileIndex? IndexOf(string path, string? openText)
    {
        string stamp;
        if (openText is not null)
        {
            stamp = "text:" + CodeNavigation.HashOf(openText);
        }
        else
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    return null;
                stamp = $"file:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        if (Cache.TryGetValue(path, out var known) && known.Stamp == stamp)
            return known;
        var text = openText;
        if (text is null)
        {
            try { text = File.ReadAllText(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        }
        var uses = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (start, length) in Identifiers(text, IsGo(path)))
        {
            var name = text.Substring(start, length);
            uses[name] = uses.GetValueOrDefault(name) + 1;
        }
        var declared = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var declaration in Declarations(path, text))
            declared[declaration.Name] = declared.GetValueOrDefault(declaration.Name) + 1;
        var index = new FileIndex(stamp, uses, declared);
        Cache[path] = index;
        return index;
    }

    // For each open file, its declarations with the number of uses of each name in all the files
    // of the same language. all: path and, for a file that is open, its text.
    public static Dictionary<string, List<(Declaration Declaration, int Count)>> Count(
        IReadOnlyList<(string Path, string Text)> open, IReadOnlyList<(string Path, string? Text)> all, CancellationToken token)
    {
        var result = new Dictionary<string, List<(Declaration, int)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var go in new[] { true, false })
        {
            var mine = open.Where(file => IsGo(file.Path) == go).ToList();
            if (mine.Count == 0)
                continue;
            var indexes = new List<FileIndex>();
            foreach (var file in all.Where(file => Handles(file.Path) && IsGo(file.Path) == go))
            {
                token.ThrowIfCancellationRequested();
                if (IndexOf(file.Path, file.Text) is { } index)
                    indexes.Add(index);
            }
            var totals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var (path, text) in mine)
            {
                token.ThrowIfCancellationRequested();
                var list = new List<(Declaration, int)>();
                foreach (var declaration in Declarations(path, text))
                {
                    if (!totals.TryGetValue(declaration.Name, out var total))
                    {
                        // Every occurrence but the declarations themselves.
                        total = Math.Max(0, indexes.Sum(index => index.Uses.GetValueOrDefault(declaration.Name) - index.Declared.GetValueOrDefault(declaration.Name)));
                        totals[declaration.Name] = total;
                    }
                    list.Add((declaration, total));
                }
                result[path] = list;
            }
        }
        return result;
    }

    // Where a name is used in a text: its identifiers but those that declare it.
    public static List<int> UsesOf(string path, string text, string name)
    {
        if (!text.Contains(name, StringComparison.Ordinal))
            return [];
        var declared = Declarations(path, text).Where(item => item.Name == name).Select(item => item.NameOffset).ToHashSet();
        return Identifiers(text, IsGo(path))
            .Where(found => found.Length == name.Length && !declared.Contains(found.Start) &&
                            string.CompareOrdinal(text, found.Start, name, 0, name.Length) == 0)
            .Select(found => found.Start).ToList();
    }
}
