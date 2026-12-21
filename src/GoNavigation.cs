using System.IO;
using System.Text.RegularExpressions;

namespace MyIDE;

// Go to definition for Go, by reading the text: where the name under the caret is declared, as a
// function, method, type, field, constant, variable or parameter, in the file, in the other files of
// its package, or in another package of the project.
internal static class GoNavigation
{
    private static readonly Regex Function = new(@"^func[ \t]+(?:\([ \t]*(?<self>\w+)?[ \t]*\*?(?<type>\w+)(?:\[[^\]]*\])?[ \t]*\)[ \t]*)?(?<name>\w+)[ \t]*[\[(]", RegexOptions.Multiline);
    private static readonly Regex ImportLine = new(@"^[ \t]*(?:import[ \t]+)?(?:(?<alias>[\w.]+)[ \t]+)?""(?<path>[^""]+)""", RegexOptions.Multiline);
    private static readonly Regex ModuleLine = new(@"^module[ \t]+(\S+)", RegexOptions.Multiline);

    private static bool IsWord(char character) => char.IsLetterOrDigit(character) || character == '_';

    // files: the Go files of the project. read: the text of one, as an editor has it if it is open.
    // standard: the files of a package that comes with Go, by its import path; empty when it has none.
    public static PythonNavigation.Target? Find(string path, string text, int caret, IReadOnlyList<string> files,
        Func<string, string?> read, Func<string, IReadOnlyList<string>>? standard = null)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var start = caret;
        while (start > 0 && IsWord(text[start - 1]))
            start--;
        var end = caret;
        while (end < text.Length && IsWord(text[end]))
            end++;
        if (end == start || char.IsDigit(text[start]))
            return null;

        var name = text[start..end];
        var escaped = Regex.Escape(name);
        var receiver = "";
        if (start > 0 && text[start - 1] == '.')
        {
            var from = start - 1;
            while (from > 0 && IsWord(text[from - 1]))
                from--;
            receiver = text[from..(start - 1)];
        }

        // The files of the same package: those of the same directory, this one first.
        var directory = Path.GetDirectoryName(path)!;
        var package = files.Where(file => !Same(file, path) && Same(Path.GetDirectoryName(file), directory))
            .Where(file => !file.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase)).ToList();
        IEnumerable<(string File, string Text)> Package()
        {
            yield return (path, text);
            foreach (var file in package)
            {
                if (read(file) is { } content)
                    yield return (file, content);
            }
        }

        // The function the caret is in: from its "func" at the start of a line to the "}" at the start of one.
        var function = Function.Matches(text).LastOrDefault(match => match.Index <= start);
        int bodyStart = 0, bodyEnd = 0;
        if (function is not null)
        {
            var close = Regex.Match(text[function.Index..], @"^\}", RegexOptions.Multiline);
            bodyEnd = close.Success ? function.Index + close.Index : text.Length;
            var brace = text.IndexOf('{', function.Index);
            bodyStart = brace < 0 || brace > bodyEnd ? function.Index : brace;
            if (start >= bodyEnd)
                function = null;
        }

        if (receiver.Length > 0)
        {
            // A package that is imported: what it declares, if it is a package of the project.
            if (ImportOf(receiver) is { } imported)
            {
                var declaring = PackageFiles(imported);
                // What the package declares itself, then anything of the name in it.
                foreach (var members in new[] { false, true })
                {
                    foreach (var file in declaring)
                    {
                        if (read(file) is { } content && Declared(content, members) is { } offset)
                            return new PythonNavigation.Target(file, offset, name.Length);
                    }
                }
                // Where the package is cannot be told, or it does not have the name: the whole
                // project is searched below.
            }
            else
            {

            // A method or a field: of the type of what it is taken from, where that can be told.
            var type = TypeOf(receiver);
            foreach (var known in type is null ? new string?[] { null } : [type, null])
            {
                foreach (var (file, content) in Package())
                {
                    if (Member(content, known) is { } offset)
                        return new PythonNavigation.Target(file, offset, name.Length);
                }
            }
            // The type may be of another package: its members anywhere in the project.
            if (type is not null)
            {
                foreach (var file in files.Where(file => !Same(Path.GetDirectoryName(file), directory)))
                {
                    if (read(file) is { } content && content.Contains(name, StringComparison.Ordinal) && Member(content, type) is { } offset)
                        return new PythonNavigation.Target(file, offset, name.Length);
                }
            }
            }
        }
        else
        {
            // A parameter, a result or a variable of the function.
            if (function is not null)
            {
                var header = Regex.Match(text[function.Index..bodyStart], $@"(?<=[(,][ \t\r\n]*)({escaped})\b(?=[ \t]*[,\w*\[.(]|[ \t]+\S)");
                if (header.Success)
                    return Here(function.Index + header.Groups[1].Index);
                var local = Regex.Match(text[bodyStart..Math.Min(bodyEnd, text.Length)],
                    $@"(?:^|[;{{(]|\bfor\b|\bif\b|\bswitch\b)[ \t]*(?:\w+[ \t]*,[ \t]*)*(?<name>{escaped})[ \t]*(?:,[ \t]*\w+[ \t]*)*:=" +
                    $@"|\b(?:var|const)[ \t]+(?:\w+[ \t]*,[ \t]*)*(?<name>{escaped})\b", RegexOptions.Multiline);
                if (local.Success)
                    return Here(bodyStart + local.Groups["name"].Index);
            }
            // Of the package.
            foreach (var (file, content) in Package())
            {
                if (Declared(content, false) is { } offset)
                    return new PythonNavigation.Target(file, offset, name.Length);
            }
            // The name of an imported package of the project: its directory's first file.
            if (ImportOf(name) is { } import && PackageFiles(import) is { Count: > 0 } imported)
                return new PythonNavigation.Target(
                    imported.FirstOrDefault(file => Path.GetFileName(file).Equals("doc.go", StringComparison.OrdinalIgnoreCase)) ??
                    imported.Order(StringComparer.OrdinalIgnoreCase).First(), 0, 0);
        }

        // Anything of that name in the package, then in the project: a method of some type, a field.
        foreach (var (file, content) in Package())
        {
            if (Declared(content, true) is { } offset)
                return new PythonNavigation.Target(file, offset, name.Length);
        }
        foreach (var file in files.Where(file => !Same(Path.GetDirectoryName(file), directory)))
        {
            if (read(file) is { } content && content.Contains(name, StringComparison.Ordinal) && Declared(content, true) is { } offset)
                return new PythonNavigation.Target(file, offset, name.Length);
        }
        return null;

        PythonNavigation.Target Here(int offset) => new(path, offset, name.Length);

        // Where a text declares the name for its package: a function, a type, a constant, a variable,
        // alone or in a group. members: methods and the fields of structs count too.
        int? Declared(string content, bool members)
        {
            foreach (Match match in Function.Matches(content))
            {
                if (match.Groups["name"].Value == name && (members || !match.Groups["type"].Success))
                    return match.Groups["name"].Index;
            }
            var single = Regex.Match(content, $@"^(?:type|var|const)[ \t]+(?:\w+[ \t]*,[ \t]*)*({escaped})\b", RegexOptions.Multiline);
            if (single.Success)
                return single.Groups[1].Index;
            foreach (Match group in Regex.Matches(content, @"^(?:type|var|const)[ \t]*\(", RegexOptions.Multiline))
            {
                var close = Regex.Match(content[group.Index..], @"^\)", RegexOptions.Multiline);
                var stop = close.Success ? group.Index + close.Index : content.Length;
                var item = new Regex($@"^[ \t]+(?:\w+[ \t]*,[ \t]*)*({escaped})\b", RegexOptions.Multiline).Match(content[..stop], group.Index);
                if (item.Success)
                    return item.Groups[1].Index;
            }
            return members ? Member(content, null) : null;
        }

        // A method of a type, or a field of its struct or a method of its interface; of any type when
        // the type is not known.
        int? Member(string content, string? type)
        {
            foreach (Match match in Function.Matches(content))
            {
                if (match.Groups["name"].Value == name && match.Groups["type"].Success &&
                    (type is null || match.Groups["type"].Value == type))
                    return match.Groups["name"].Index;
            }
            var types = new Regex($@"^type[ \t]+{(type is null ? @"\w+" : Regex.Escape(type))}(?:\[[^\]]*\])?[ \t]+(?:struct|interface)[ \t]*\{{", RegexOptions.Multiline);
            foreach (Match declared in types.Matches(content))
            {
                var close = Regex.Match(content[declared.Index..], @"^\}", RegexOptions.Multiline);
                var stop = close.Success ? declared.Index + close.Index : content.Length;
                var field = new Regex($@"^[ \t]+(?:\w+[ \t]*,[ \t]*)*({escaped})\b[ \t]*[\w*\[(,]", RegexOptions.Multiline)
                    .Match(content[..stop], declared.Index + declared.Length);
                if (field.Success)
                    return field.Groups[1].Index;
            }
            return null;
        }

        // The type of a variable, where the function says it: its receiver, a parameter, "x := T{",
        // "x := &T{", "var x T".
        string? TypeOf(string variable)
        {
            if (function is null)
                return null;
            if (function.Groups["self"].Value == variable)
                return function.Groups["type"].Value;
            var v = Regex.Escape(variable);
            var body = text[function.Index..Math.Min(bodyEnd, text.Length)];
            var match = Regex.Match(body, $@"\b{v}[ \t]*:=[ \t]*&?(?:\w+\.)?(\w+)[ \t]*\{{|\bvar[ \t]+{v}[ \t]+\*?(?:\w+\.)?(\w+)|[(,][ \t]*(?:\w+[ \t]*,[ \t]*)*{v}[ \t]+\*?(?:\w+\.)?(\w+)");
            return match.Success ? match.Groups.Cast<Group>().Skip(1).First(group => group.Success).Value : null;
        }

        // The import path a name stands for in this file: the alias, or the last part of the path.
        string? ImportOf(string identifier)
        {
            var lines = Regex.Matches(text, @"^import[ \t]+(?:[\w.]+[ \t]+)?""[^""]+""", RegexOptions.Multiline)
                .Select(match => match.Value).ToList();
            foreach (Match block in Regex.Matches(text, @"^import[ \t]*\(([^)]*)\)", RegexOptions.Multiline))
                lines.AddRange(block.Groups[1].Value.Split('\n'));
            foreach (var line in lines)
            {
                if (ImportLine.Match(line) is not { Success: true } import)
                    continue;
                var target = import.Groups["path"].Value;
                var known = import.Groups["alias"].Success ? import.Groups["alias"].Value : target[(target.LastIndexOf('/') + 1)..];
                if (known == identifier)
                    return target;
            }
            return null;
        }

        // The directory of a package of the project: the import path below the module of go.mod, or
        // else, for a package of another module of the project, the directory with Go files whose
        // path ends with the most of the import path.
        // A package that comes with Go is looked for in its source before a directory is guessed.
        IReadOnlyList<string> PackageFiles(string importPath)
        {
            if (ModuleDirectoryOf(importPath) is { } own)
                return In(own);
            if (standard is not null && GoStandardLibrary.IsStandard(importPath) && standard(importPath) is { Count: > 0 } shipped)
                return shipped;
            return EndingWith(importPath) is { } guessed ? In(guessed) : [];

            List<string> In(string folder) => [.. files.Where(file => Same(Path.GetDirectoryName(file), folder))];
        }

        string? EndingWith(string importPath)
        {
            var folders = files.Select(Path.GetDirectoryName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var parts = importPath.Split('/');
            for (var skip = 0; skip < parts.Length; skip++)
            {
                var tail = Path.DirectorySeparatorChar + string.Join(Path.DirectorySeparatorChar, parts.Skip(skip));
                var found = folders.Where(folder => folder.EndsWith(tail, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(folder => folder.Length).FirstOrDefault();
                if (found is not null)
                    return found;
            }
            return null;
        }

        string? ModuleDirectoryOf(string importPath)
        {
            for (var above = directory; above is not null; above = Path.GetDirectoryName(above))
            {
                var definition = Path.Combine(above, "go.mod");
                if (!File.Exists(definition))
                    continue;
                string module;
                try { module = ModuleLine.Match(File.ReadAllText(definition)).Groups[1].Value; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
                if (module.Length == 0 || importPath != module && !importPath.StartsWith(module + "/", StringComparison.Ordinal))
                    return null;
                var folder = Path.GetFullPath(Path.Combine(above, importPath[module.Length..].TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));
                return Directory.Exists(folder) ? folder.TrimEnd(Path.DirectorySeparatorChar) : null;
            }
            return null;
        }

        static bool Same(string? left, string? right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);
    }
}
