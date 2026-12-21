using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace MyIDE;

// Tells which files and directories the .gitignore files of a directory tree leave out.
// It reads the .gitignore files only: not .git/info/exclude and not the user's global list.
internal sealed class GitIgnore
{
    private sealed record Rule(Regex Pattern, bool Negated, bool DirectoryOnly);

    private readonly string root;
    private readonly Dictionary<string, Rule[]> rules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();

    // The rules count from the top of the repository that holds the directory, or from the directory itself.
    public GitIgnore(string directory)
    {
        directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        root = directory;
        for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
        {
            var marker = Path.Combine(current, ".git");
            if (Directory.Exists(marker) || File.Exists(marker))
            {
                root = Path.TrimEndingDirectorySeparator(current);
                break;
            }
        }
    }

    // Adds a file or directory, given relative to the repository, to the .gitignore at its top.
    // False when the file already has that line.
    public static bool AddEntry(string repository, string relativePath, bool isDirectory)
    {
        var escaped = new StringBuilder("/");
        foreach (var character in relativePath.Replace('\\', '/').Trim('/'))
        {
            // These would otherwise be read as parts of a pattern.
            if (character is '*' or '?' or '[' or '\\')
                escaped.Append('\\');
            escaped.Append(character);
        }
        if (escaped[^1] == ' ')
            escaped.Insert(escaped.Length - 1, '\\');
        if (isDirectory)
            escaped.Append('/');
        var entry = escaped.ToString();

        var file = Path.Combine(repository, ".gitignore");
        var text = File.Exists(file) ? File.ReadAllText(file) : "";
        if (text.Split('\n').Any(line => line.TrimEnd('\r', ' ', '\t') == entry))
            return false;

        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        if (text.Length > 0 && !text.EndsWith('\n'))
            text += newline;
        File.WriteAllText(file, text + entry + newline, new UTF8Encoding(false));
        return true;
    }

    public bool IsIgnored(string path, bool isDirectory)
    {
        path = Path.GetFullPath(path);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var parts = path[prefix.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        lock (gate)
        {
            // What is inside an ignored directory is ignored with it, whatever the rules below say.
            for (var count = 1; count <= parts.Length; count++)
            {
                var last = count == parts.Length;
                if (!last || isDirectory)
                {
                    var key = string.Join('/', parts, 0, count);
                    if (!directories.TryGetValue(key, out var ignored))
                        directories[key] = ignored = Matches(parts, count, true);
                    if (ignored)
                        return true;
                }
                else if (Matches(parts, count, false))
                {
                    return true;
                }
            }
        }
        return false;
    }

    // Takes the ignored files and directories out of a tree of the explorer, at every depth.
    // listed: the nodes are those of a folder of the solution, whose files the .sln names itself
    // and are shown whatever git makes of them.
    public List<ExplorerNode> Filter(List<ExplorerNode> nodes, bool listed = false)
    {
        nodes.RemoveAll(node =>
        {
            var isFile = node.PathHint is not null && (node.Icon == "·" || node.Icon == "C#" && node.SolutionEntryId is null);
            if (isFile)
                return !listed && IsIgnored(node.PathHint!, false);
            // A folder of the solution is in the .sln, whatever the directory of its name is to git.
            var ofSolution = node.IsFolder && node.SolutionEntryId is not null;
            if (!ofSolution && node.IsFolder && node.DirectoryPath is { } directory && IsIgnored(directory, true))
                return true;

            var hadChildren = node.Children.Count > 0;
            Filter(node.Children, ofSolution);
            // A directory of the tree that held nothing but ignored files goes with them.
            return !ofSolution && node.IsFolder && node.DirectoryPath is not null && hadChildren && node.Children.Count == 0;
        });
        return nodes;
    }

    // The last rule that matches decides, with the .gitignore files read from the top down.
    private bool Matches(string[] parts, int count, bool isDirectory)
    {
        var ignored = false;
        for (var depth = 0; depth < count; depth++)
        {
            var relative = string.Join('/', parts, depth, count - depth);
            foreach (var rule in RulesOf(depth == 0 ? root : Path.Combine(root, Path.Combine(parts[..depth]))))
            {
                if ((isDirectory || !rule.DirectoryOnly) && rule.Pattern.IsMatch(relative))
                    ignored = !rule.Negated;
            }
        }
        return ignored;
    }

    private Rule[] RulesOf(string directory)
    {
        if (rules.TryGetValue(directory, out var known))
            return known;

        var list = new List<Rule>();
        try
        {
            var file = Path.Combine(directory, ".gitignore");
            if (File.Exists(file))
            {
                foreach (var line in File.ReadLines(file))
                {
                    if (Parse(line) is { } rule)
                        list.Add(rule);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not read .gitignore: {0}", error.Message);
        }
        return rules[directory] = list.ToArray();
    }

    private static Rule? Parse(string line)
    {
        var text = line.TrimEnd(' ', '\t', '\r');
        if (text.Length == 0 || text[0] == '#')
            return null;

        var negated = text[0] == '!';
        if (negated)
            text = text[1..];
        var directoryOnly = text.EndsWith('/');
        text = text.TrimEnd('/');
        if (text.Length == 0)
            return null;

        // A pattern with a slash in it is relative to its .gitignore; any other matches at every depth.
        var anchored = text.Contains('/');
        text = text.TrimStart('/');
        var pattern = new StringBuilder("^");
        if (!anchored)
            pattern.Append("(?:.*/)?");
        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];
            if (character == '*' && index + 1 < text.Length && text[index + 1] == '*')
            {
                var atStart = index == 0 || text[index - 1] == '/';
                if (atStart && index + 2 < text.Length && text[index + 2] == '/')
                {
                    pattern.Append("(?:.*/)?"); // "**/": any number of directories, also none
                    index += 2;
                }
                else
                {
                    pattern.Append(".*");
                    index++;
                }
            }
            else if (character == '*')
            {
                pattern.Append("[^/]*");
            }
            else if (character == '?')
            {
                pattern.Append("[^/]");
            }
            else if (character == '[' && index + 2 < text.Length && text.IndexOf(']', index + 2) is var end and > 0)
            {
                var set = text[(index + 1)..end];
                var excluded = set[0] is '!' or '^';
                pattern.Append('[').Append(excluded ? "^" : "")
                    .Append((excluded ? set[1..] : set).Replace("\\", "\\\\").Replace("[", "\\[")).Append(']');
                index = end;
            }
            else if (character == '\\' && index + 1 < text.Length)
            {
                pattern.Append(Regex.Escape(text[++index].ToString()));
            }
            else
            {
                pattern.Append(Regex.Escape(character.ToString()));
            }
        }
        pattern.Append('$');
        try
        {
            return new Rule(new Regex(pattern.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
                negated, directoryOnly);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
