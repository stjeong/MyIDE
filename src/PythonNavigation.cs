using System.IO;
using System.Text.RegularExpressions;

namespace MyIDE;

// Go to definition for Python, by reading the text: where the name under the caret is defined, as a
// function, class, parameter, variable or import, in the file or in another file of the project.
internal static class PythonNavigation
{
    internal sealed record Target(string Path, int Start, int Length);

    private sealed record Block(int Start, int End, int Indent, bool IsClass, int HeaderEnd);

    private static readonly Regex Header = new(@"^([ \t]*)(?:async[ \t]+)?(def|class)[ \t]+(\w+)", RegexOptions.Multiline);
    private static readonly Regex FromImport = new(@"^[ \t]*from[ \t]+([\w.]+)[ \t]+import[ \t]+(\([^)]*\)|[^\r\n]+)", RegexOptions.Multiline);
    private static readonly Regex Import = new(@"^[ \t]*import[ \t]+([^\r\n]+)", RegexOptions.Multiline);
    private static readonly Regex Imported = new(@"([\w.]+)(?:\s+as\s+(\w+))?");

    // files: the Python files of the project. read: the text of one, as an editor has it if it is open.
    public static Target? Find(string path, string text, int caret, IReadOnlyList<string> files, Func<string, string?> read)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        var start = caret;
        while (start > 0 && PythonLexer.IsWord(text[start - 1]))
            start--;
        var end = caret;
        while (end < text.Length && PythonLexer.IsWord(text[end]))
            end++;
        if (end == start || !PythonLexer.IsWordStart(text[start]))
            return null;

        var name = text[start..end];
        // What the name is taken from: "self", "os.path", …
        var receiver = "";
        if (start > 0 && text[start - 1] == '.')
        {
            var from = start - 1;
            while (from > 0 && (PythonLexer.IsWord(text[from - 1]) || text[from - 1] == '.'))
                from--;
            receiver = text[from..(start - 1)];
        }

        var blocks = Blocks(text);
        // The functions and classes around the caret, the innermost first.
        var around = blocks.Where(block => block.Start <= start && start < block.End).OrderByDescending(block => block.Start).ToList();
        Target Here(int offset) => new(path, offset, name.Length);

        if (receiver is "self" or "cls")
        {
            if (around.FirstOrDefault(block => block.IsClass) is { } owner)
            {
                if (Defined(text, name, owner.Start, owner.End, owner.Indent) is { } member)
                    return Here(member);
                var field = Regex.Match(text[owner.Start..owner.End], $@"\b(?:self|cls)\.({Regex.Escape(name)})[ \t]*(?::[^=\r\n]+)?=(?!=)");
                if (field.Success)
                    return Here(owner.Start + field.Groups[1].Index);
            }
        }
        else if (receiver.Length > 0)
        {
            var first = receiver.Split('.')[0];
            // A module: "import os.path", "import numpy as np", "from package import module".
            if (ModuleOf(receiver) is { } module && InModule(module, name) is { } inModule)
                return inModule;
            // A class of this file.
            if (blocks.FirstOrDefault(block => block.IsClass && NameOf(block) == first) is { } type &&
                Defined(text, name, type.Start, type.End, type.Indent) is { } member)
                return Here(member);
        }
        else
        {
            // A parameter or a variable of the function the caret is in, then of those around it.
            foreach (var function in around.Where(block => !block.IsClass))
            {
                var header = Regex.Match(text[function.Start..function.HeaderEnd], $@"(?<=[(,*\s])({Regex.Escape(name)})\b(?=\s*[:=,)])");
                if (header.Success)
                    return Here(function.Start + header.Groups[1].Index);
                if (Assigned(text, name, function.HeaderEnd, function.End, null) is { } local)
                    return Here(local);
            }
            // Of the module: a function, a class, a variable.
            if (Defined(text, name, 0, text.Length, -1) is { } top)
                return Here(top);
            if (Assigned(text, name, 0, text.Length, 0) is { } global)
                return Here(global);

            // An import: on to what the name is in the module it comes from, or to the module.
            foreach (Match from in FromImport.Matches(text))
            {
                foreach (Match item in Imported.Matches(from.Groups[2].Value.Trim('(', ')')))
                {
                    var original = item.Groups[1].Value;
                    if ((item.Groups[2].Success ? item.Groups[2].Value : original) != name)
                        continue;
                    var source = from.Groups[1].Value;
                    if (Resolve(source) is { } file && InFile(file, original) is { } imported)
                        return imported;
                    if (Resolve(source.EndsWith('.') ? source + original : source + "." + original) is { } submodule)
                        return new Target(submodule, 0, 0);
                    if (Resolve(source) is { } whole)
                        return new Target(whole, 0, 0);
                }
            }
            if (ModuleOf(name) is { } named && Resolve(named) is { } moduleFile)
                return new Target(moduleFile, 0, 0);
        }

        // Anywhere in the file, as a method of some class is; then anywhere in the project.
        var any = Header.Matches(text).FirstOrDefault(match => match.Groups[3].Value == name);
        if (any is not null)
            return Here(any.Groups[3].Index);
        Target? nested = null;
        foreach (var other in files.Where(file => !StringComparer.OrdinalIgnoreCase.Equals(file, path)))
        {
            if (read(other) is not { } content || !content.Contains(name, StringComparison.Ordinal))
                continue;
            foreach (Match match in Header.Matches(content))
            {
                if (match.Groups[3].Value != name)
                    continue;
                if (match.Groups[1].Length == 0)
                    return new Target(other, match.Groups[3].Index, name.Length);
                nested ??= new Target(other, match.Groups[3].Index, name.Length);
            }
        }
        return nested;

        string NameOf(Block block) => Header.Match(text, block.Start).Groups[3].Value;

        // The module a name stands for in this file, as its imports say.
        string? ModuleOf(string dotted)
        {
            foreach (Match line in Import.Matches(text))
            {
                foreach (Match item in Imported.Matches(line.Groups[1].Value))
                {
                    var module = item.Groups[1].Value;
                    if (item.Groups[2].Success ? item.Groups[2].Value == dotted
                        : module == dotted || module.StartsWith(dotted + ".", StringComparison.Ordinal))
                        return item.Groups[2].Success ? module : dotted;
                }
            }
            foreach (Match from in FromImport.Matches(text))
            {
                foreach (Match item in Imported.Matches(from.Groups[2].Value.Trim('(', ')')))
                {
                    if ((item.Groups[2].Success ? item.Groups[2].Value : item.Groups[1].Value) != dotted)
                        continue;
                    var source = from.Groups[1].Value;
                    return source.EndsWith('.') ? source + item.Groups[1].Value : source + "." + item.Groups[1].Value;
                }
            }
            return null;
        }

        Target? InModule(string module, string member) =>
            Resolve(module) is { } file ? InFile(file, member) ?? new Target(file, 0, 0) : null;

        Target? InFile(string file, string member)
        {
            if (read(file) is not { } content)
                return null;
            var offset = Defined(content, member, 0, content.Length, -1) ?? Assigned(content, member, 0, content.Length, 0);
            return offset is { } found ? new Target(file, found, member.Length) : null;
        }

        // The file of a module: "package.module" is …\package\module.py or …\package\module\__init__.py,
        // the one nearest to this file; dots in front count from the directory of this file.
        string? Resolve(string module)
        {
            var dots = module.TakeWhile(character => character == '.').Count();
            var parts = module[dots..].Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (dots > 0)
            {
                var directory = Path.GetDirectoryName(path);
                for (var up = 1; up < dots && directory is not null; up++)
                    directory = Path.GetDirectoryName(directory);
                if (directory is null)
                    return null;
                var below = Path.Combine([directory, .. parts]);
                return files.FirstOrDefault(file => Same(file, below + ".py") || Same(file, Path.Combine(below, "__init__.py")));
            }
            if (parts.Length == 0)
                return null;

            var tail = Path.DirectorySeparatorChar + string.Join(Path.DirectorySeparatorChar, parts);
            return files.Where(file => file.EndsWith(tail + ".py", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith(tail + Path.DirectorySeparatorChar + "__init__.py", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => Shared(file, path)).ThenBy(file => file.Length).FirstOrDefault();
        }

        static bool Same(string left, string right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);

        static int Shared(string left, string right)
        {
            var count = 0;
            while (count < left.Length && count < right.Length && char.ToUpperInvariant(left[count]) == char.ToUpperInvariant(right[count]))
                count++;
            return count;
        }
    }

    // The functions and classes of a text: from the line of "def" or "class" to where a line that is
    // not blank is indented no more than it.
    private static List<Block> Blocks(string text)
    {
        var blocks = new List<Block>();
        foreach (Match match in Header.Matches(text))
        {
            var indent = Width(match.Groups[1].Value);
            var at = text.IndexOf('\n', match.Index);
            // The header ends with the line that ends in a colon.
            var headerEnd = at < 0 ? text.Length : at;
            for (var probe = match.Index; probe < text.Length;)
            {
                var lineEnd = text.IndexOf('\n', probe);
                if (lineEnd < 0)
                    lineEnd = text.Length;
                headerEnd = lineEnd;
                var code = text[probe..lineEnd];
                var comment = code.IndexOf('#');
                if ((comment < 0 ? code : code[..comment]).TrimEnd().EndsWith(':') || lineEnd - match.Index > 4000)
                    break;
                probe = lineEnd + 1;
            }

            var end = text.Length;
            for (var line = headerEnd + 1; line < text.Length;)
            {
                var lineEnd = text.IndexOf('\n', line);
                if (lineEnd < 0)
                    lineEnd = text.Length;
                var content = text[line..lineEnd];
                if (content.Trim().Length > 0 && !content.TrimStart().StartsWith('#') &&
                    Width(content[..(content.Length - content.TrimStart().Length)]) <= indent)
                {
                    end = line;
                    break;
                }
                line = lineEnd + 1;
            }
            blocks.Add(new Block(match.Index, end, indent, match.Groups[2].Value == "class", Math.Min(headerEnd, end)));
        }
        return blocks;
    }

    private static int Width(string indent) => indent.Sum(character => character == '\t' ? 8 : 1);

    // "def name" or "class name" between two offsets. above: the indentation it has to be deeper
    // than, the members of a class being so; -1 for those of the module, which are not indented.
    private static int? Defined(string text, string name, int from, int to, int above)
    {
        foreach (Match match in Header.Matches(text))
        {
            if (match.Index < from || match.Index >= to || match.Groups[3].Value != name)
                continue;
            var indent = Width(match.Groups[1].Value);
            if (above < 0 ? indent == 0 : indent > above && match.Index > from)
                return match.Groups[3].Index;
        }
        return null;
    }

    // Where a name first gets a value between two offsets: an assignment, a loop, "as name".
    // indent: the only indentation that counts, or null for any.
    private static int? Assigned(string text, string name, int from, int to, int? indent)
    {
        var escaped = Regex.Escape(name);
        var pattern = new Regex(
            $@"^(?<indent>[ \t]*)(?:(?:[\w.\[\]]+[ \t]*,[ \t]*)*(?<name>{escaped})[ \t]*(?:,[ \t]*[\w.\[\]*]+[ \t]*)*(?::[^=\r\n]+)?=(?!=)" +
            $@"|(?:async[ \t]+)?for[ \t]+(?:[\w, \t()]*[, \t(])?(?<name>{escaped})\b[^\r\n]*\bin\b" +
            $@"|[^\r\n#]*\bas[ \t]+(?<name>{escaped})\b[ \t]*[:,)])", RegexOptions.Multiline);
        foreach (Match match in pattern.Matches(text[..Math.Min(to, text.Length)], Math.Min(from, text.Length)))
        {
            if (indent is null || Width(match.Groups["indent"].Value) == indent)
                return match.Groups["name"].Index;
        }
        return null;
    }
}
