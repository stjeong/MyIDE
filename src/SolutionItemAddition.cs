using System.IO;

namespace MyIDE;

// "Add > Existing Item..." of a solution folder: files become solution items of the folder, which
// is a "path = path" line each in the folder's entry of the solution file.
internal static class SolutionItemAddition
{
    // The names of the solution folders that lead to the node, outermost first; null when the node
    // is not below the root.
    public static List<string>? FolderNames(ExplorerNode root, ExplorerNode folder)
    {
        var names = new List<string>();
        return Find(root) ? names : null;

        bool Find(ExplorerNode node)
        {
            foreach (var child in node.Children)
            {
                if (child.SolutionEntryId is null || child.SourceProject is not null || !child.IsFolder)
                    continue;
                names.Add(child.Name);
                if (ReferenceEquals(child, folder) || Find(child))
                    return true;
                names.RemoveAt(names.Count - 1);
            }
            return false;
        }
    }

    // The solution folder read as a directory below that of the solution: itself when there is
    // such a directory, or else the nearest one above it that there is.
    public static string NearestDirectory(string solutionDirectory, IReadOnlyList<string> folderNames)
    {
        for (var count = folderNames.Count; count > 0; count--)
        {
            try
            {
                var path = Path.GetFullPath(Path.Combine([solutionDirectory, .. folderNames.Take(count)]));
                if (Directory.Exists(path))
                    return path;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // A name that is no directory name: the one above is tried.
            }
        }
        return solutionDirectory;
    }

    // The solution file with the files among the items of the folder, and how many were added:
    // a file the folder has already is left out. Null when the folder is not in the file.
    public static (string Text, int Added)? Add(string solution, string solutionPath, Guid folder, IEnumerable<string> files)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        var newline = solution.Contains("\r\n") ? "\r\n" : "\n";
        var lines = solution.Split(["\r\n", "\n"], StringSplitOptions.None).ToList();
        var start = lines.FindIndex(line => SolutionLoader.ProjectLine().Match(line) is { Success: true } match &&
            Guid.TryParse(match.Groups["id"].Value, out var id) && id == folder);
        if (start < 0)
            return null;
        var end = lines.FindIndex(start + 1, line => line.Trim() == "EndProject");
        if (end < 0)
            return null;

        var section = lines.FindIndex(start + 1, end - start - 1,
            line => line.Trim().StartsWith("ProjectSection(SolutionItems)", StringComparison.Ordinal));
        var sectionEnd = section < 0 ? -1 : lines.FindIndex(section + 1, end - section - 1, line => line.Trim() == "EndProjectSection");
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (sectionEnd >= 0)
        {
            foreach (var line in lines.Skip(section + 1).Take(sectionEnd - section - 1))
            {
                try
                {
                    if (line.Split('=')[^1].Trim() is { Length: > 0 } item)
                        present.Add(Path.GetFullPath(item, directory));
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    // Not a path: nothing to compare with.
                }
            }
        }

        var added = new List<string>();
        foreach (var file in files)
        {
            var full = Path.GetFullPath(file);
            if (!present.Add(full))
                continue;
            // As Visual Studio writes it: relative to the solution, the same on both sides.
            var written = Path.GetRelativePath(directory, full);
            added.Add($"\t\t{written} = {written}");
        }
        if (added.Count == 0)
            return (solution, 0);

        if (sectionEnd >= 0)
            lines.InsertRange(sectionEnd, added);
        else
            lines.InsertRange(end, ["\tProjectSection(SolutionItems) = preProject", .. added, "\tEndProjectSection"]);
        return (string.Join(newline, lines), added.Count);
    }
}
