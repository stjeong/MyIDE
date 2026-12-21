using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MyIDE;

// What "Del" in the solution explorer changes in files: a project is taken out of the solution
// file, a file or directory out of the project files that name it.
internal static class ExplorerRemoval
{
    // The solution file without the project: its entry, and every line that speaks of its id
    // (its configurations, its place in a solution folder, the dependencies of others on it).
    public static string RemoveProject(string solution, Guid id)
    {
        var newline = solution.Contains("\r\n") ? "\r\n" : "\n";
        var kept = new List<string>();
        var inside = false;
        foreach (var line in solution.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            if (inside)
            {
                inside = line.Trim() != "EndProject";
                continue;
            }
            var project = SolutionLoader.ProjectLine().Match(line);
            if (project.Success && Guid.TryParse(project.Groups["id"].Value, out var found) && found == id)
            {
                inside = true;
                continue;
            }
            if (line.Contains(id.ToString("B"), StringComparison.OrdinalIgnoreCase))
                continue;
            kept.Add(line);
        }
        return string.Join(newline, kept);
    }

    // The solution file without a solution folder: its entry goes, with the solution items it
    // lists; the projects and folders in it move to the folder it was in, or to the solution.
    public static string RemoveSolutionFolder(string solution, Guid id)
    {
        var mine = id.ToString("B");
        var newline = solution.Contains("\r\n") ? "\r\n" : "\n";
        var lines = solution.Split(["\r\n", "\n"], StringSplitOptions.None);
        // "{child} = {parent}" in the section of nested projects.
        var nesting = new Regex(@"^(\s*)(\{[0-9A-Fa-f-]+\})\s*=\s*(\{[0-9A-Fa-f-]+\})\s*$");
        var parent = lines.Select(line => nesting.Match(line))
            .FirstOrDefault(match => match.Success && match.Groups[2].Value.Equals(mine, StringComparison.OrdinalIgnoreCase))?.Groups[3].Value;
        var kept = new List<string>();
        var inside = false;
        foreach (var line in lines)
        {
            if (inside)
            {
                inside = line.Trim() != "EndProject";
                continue;
            }
            var project = SolutionLoader.ProjectLine().Match(line);
            if (project.Success && Guid.TryParse(project.Groups["id"].Value, out var found) && found == id)
            {
                inside = true;
                continue;
            }
            if (!line.Contains(mine, StringComparison.OrdinalIgnoreCase))
                kept.Add(line);
            else if (nesting.Match(line) is { Success: true } nested && parent is not null &&
                     nested.Groups[3].Value.Equals(mine, StringComparison.OrdinalIgnoreCase))
                kept.Add($"{nested.Groups[1].Value}{nested.Groups[2].Value} = {parent}");
        }
        return string.Join(newline, kept);
    }

    // The solution file without a file among its solution items ("path = path" in a solution folder).
    public static string RemoveSolutionItem(string solution, string solutionPath, string target)
    {
        var directory = Path.GetDirectoryName(solutionPath)!;
        var newline = solution.Contains("\r\n") ? "\r\n" : "\n";
        var kept = new List<string>();
        var inItems = false;
        foreach (var line in solution.Split(["\r\n", "\n"], StringSplitOptions.None))
        {
            var entry = line.Trim();
            if (entry.StartsWith("ProjectSection(SolutionItems)", StringComparison.Ordinal))
                inItems = true;
            else if (entry is "EndProjectSection" or "EndProject")
                inItems = false;
            else if (inItems && entry.Split('=')[0].Trim() is { Length: > 0 } item)
            {
                try
                {
                    if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(item, directory), target))
                        continue;
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    // Not a path: the line stays.
                }
            }
            kept.Add(line);
        }
        return string.Join(newline, kept);
    }

    // The project file without its <ProjectReference> to the project file "target"; null when it
    // has none. A path written with a property only MSBuild knows is taken for it when it alone
    // has the file name of the target.
    public static string? RemoveProjectReference(string text, string projectPath, string solutionPath, string target)
    {
        var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        if (document.Root is not { } root)
            return null;
        var directory = Path.GetDirectoryName(projectPath)!;
        var known = new (string Name, string Value)[]
        {
            ("$(SolutionDir)", Path.GetDirectoryName(solutionPath)! + "\\"), ("$(ProjectDir)", directory + "\\"),
            ("$(MSBuildProjectDirectory)", directory), ("$(MSBuildThisFileDirectory)", directory + "\\")
        };
        var parts = root.Descendants().Where(element => element.Name.LocalName == "ProjectReference")
            .Select(element => (Element: element, Include: element.Attribute("Include")))
            .Where(item => item.Include is not null)
            .SelectMany(item => item.Include!.Value.Split(';').Select(part => (item.Element, item.Include, Part: part))).ToList();
        var found = parts.Where(item => Names(item.Part.Trim())).ToList();
        if (found.Count == 0)
        {
            var name = Path.GetFileName(target);
            var named = parts.Where(item => item.Part.Contains("$(") &&
                item.Part.Trim().Replace('/', '\\').Split('\\')[^1].Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (named.Count == 1)
                found = named;
        }
        if (found.Count == 0)
            return null;

        foreach (var group in found.GroupBy(item => item.Element))
        {
            var include = group.First().Include!;
            var left = include.Value.Split(';').Where(part => !group.Any(item => item.Part == part) && part.Trim().Length > 0).ToArray();
            if (left.Length > 0)
            {
                include.Value = string.Join(';', left);
                continue;
            }
            var holder = group.Key.Parent;
            Drop(group.Key);
            // A group that held nothing else goes with it.
            if (holder is not null && holder.Name.LocalName == "ItemGroup" && !holder.HasElements && !holder.HasAttributes)
                Drop(holder);
        }
        return ProjectXml.WithRoot(text, root);

        bool Names(string value)
        {
            foreach (var (name, replacement) in known)
                value = value.Replace(name, replacement, StringComparison.OrdinalIgnoreCase);
            if (value.Length == 0 || value.Contains("$(") || value.Contains("@(") ||
                value.IndexOfAny(['*', '?', '<', '>', '|', '"', '\0', '%']) >= 0)
                return false;
            try
            {
                return StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(value, directory), target);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        // With the white space before it, so no empty line is left.
        static void Drop(XElement element)
        {
            if (element.PreviousNode is XText before && string.IsNullOrWhiteSpace(before.Value))
                before.Remove();
            element.Remove();
        }
    }

    // The edits that take a file, or all below a directory, out of the projects. owner: the project
    // the item is shown in; without a deletion only that one changes, and when it finds its files
    // by itself (an SDK project) it is told to leave the item out. With a deletion every project of
    // the solution that names the item forgets it.
    public static async Task<List<RenameEdit>> PrepareAsync(SolutionStructure solution, string? owner, string target,
        bool isDirectory, bool delete)
    {
        var edits = new List<RenameEdit>();
        var projects = solution.Projects.Select(project => project.PathHint).OfType<string>()
            .Where(path => delete || StringComparer.OrdinalIgnoreCase.Equals(path, owner))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var project in projects)
        {
            // Of a C++ project also the file that says which filter its files are shown in.
            foreach (var path in new[] { project, project + ".filters" }.Where(File.Exists))
            {
                var file = await EditorFile.ReadAsync(path) ?? throw new InvalidDataException($"텍스트 파일을 읽을 수 없습니다.\n{path}");
                var exclude = !delete && path == project && StringComparer.OrdinalIgnoreCase.Equals(path, owner);
                if (Rewrite(file.Text, path, target, isDirectory, exclude) is { } updated)
                    edits.Add(new RenameEdit(path, Encode(file, file.Text), Encode(file, updated)));
            }
        }
        return edits;

        static byte[] Encode(EditorFile file, string text) => [.. file.Encoding.GetPreamble(), .. file.Encoding.GetBytes(text)];
    }

    // Writes the edits; a file that changed since it was read stops it, and what was written is put back.
    public static void Apply(IReadOnlyList<RenameEdit> edits)
    {
        var applied = new List<RenameEdit>();
        try
        {
            foreach (var edit in edits)
            {
                if (!File.ReadAllBytes(edit.Path).AsSpan().SequenceEqual(edit.Original))
                    throw new IOException($"그 사이에 파일이 수정되었습니다.\n{edit.Path}");
                File.WriteAllBytes(edit.Path, edit.Updated);
                applied.Add(edit);
            }
        }
        catch
        {
            foreach (var edit in applied)
                File.WriteAllBytes(edit.Path, edit.Original);
            throw;
        }
    }

    // Null when the project file says nothing of the item and need not.
    private static string? Rewrite(string text, string projectPath, string target, bool isDirectory, bool exclude)
    {
        var directory = Path.GetDirectoryName(projectPath)!;
        var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        if (document.Root is not { } root)
            return null;
        var changed = false;
        foreach (var element in root.Descendants().Where(element => element.Name.LocalName is not
                     ("Reference" or "PackageReference" or "FrameworkReference" or "PackageVersion" or "Using" or "Import")).ToList())
        {
            if (element.Parent is null)
                continue;
            foreach (var attribute in element.Attributes().Where(attribute => attribute.Name.LocalName is "Include" or "Update" or "Remove").ToList())
            {
                var parts = attribute.Value.Split(';');
                var left = parts.Where(part => !Names(part.Trim())).ToArray();
                if (left.Length == parts.Length)
                    continue;
                changed = true;
                if (left.Any(part => part.Trim().Length > 0))
                {
                    attribute.Value = string.Join(';', left);
                    continue;
                }
                var group = element.Parent;
                Drop(element);
                // A group that held nothing else goes with it.
                if (group is not null && group.Name.LocalName == "ItemGroup" && !group.HasElements && !group.HasAttributes)
                    Drop(group);
                break;
            }
        }

        var relative = Path.GetRelativePath(directory, target);
        var below = !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathFullyQualified(relative);
        if (exclude && below && IsSdk(root))
        {
            var newline = text.Contains("\r\n") ? "\r\n" : "\n";
            var space = root.Name.Namespace;
            var group = new XElement(space + "ItemGroup");
            // As Visual Studio writes it: of a directory all it holds, for every kind of item found by itself.
            var kinds = isDirectory ? ["Compile", "EmbeddedResource", "None"]
                : Path.GetExtension(target).ToLowerInvariant() switch
                {
                    ".cs" or ".vb" or ".fs" => ["Compile"],
                    ".resx" => ["EmbeddedResource"],
                    ".xaml" => ["Page", "None"],
                    _ => new[] { "None" }
                };
            foreach (var kind in kinds)
            {
                group.Add(new XText(newline + "    "));
                group.Add(new XElement(space + kind, new XAttribute("Remove", isDirectory ? relative + "\\**" : relative)));
            }
            group.Add(new XText(newline + "  "));
            // Before the white space that closes the project, on a line of its own.
            if (root.LastNode is XText last && string.IsNullOrWhiteSpace(last.Value))
                last.Remove();
            root.Add(new XText(newline + newline + "  "), group, new XText(newline + newline));
            changed = true;
        }

        if (!changed)
            return null;
        return ProjectXml.WithRoot(text, root);

        // Whether a path written in the project is the item, or is below the directory.
        bool Names(string value)
        {
            if (value.Length == 0 || value.IndexOfAny(['*', '?', '<', '>', '|', '"', '\0', '%']) >= 0 ||
                value.Contains("$(") || value.Contains("@("))
                return false;
            try
            {
                var full = Path.GetFullPath(value, directory);
                return StringComparer.OrdinalIgnoreCase.Equals(full, target) ||
                       isDirectory && full.StartsWith(target.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return false;
            }
        }

        // With the white space before it, so no empty line is left.
        static void Drop(XElement element)
        {
            if (element.PreviousNode is XText before && string.IsNullOrWhiteSpace(before.Value))
                before.Remove();
            element.Remove();
        }

        static bool IsSdk(XElement root) =>
            root.Attribute("Sdk") is not null ||
            root.Descendants().Any(element => element.Name.LocalName is "Import" or "Sdk" &&
                (element.Attribute("Sdk") is not null || element.Name.LocalName == "Sdk"));
    }
}
