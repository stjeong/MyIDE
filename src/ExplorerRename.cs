using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MyIDE;

internal sealed record RenameEdit(string Path, byte[] Original, byte[] Updated);

internal sealed record ExplorerRename(string Source, string Destination, bool IsDirectory, bool MoveOnDisk,
    IReadOnlyList<RenameEdit> Edits)
{
    public string MapPath(string path)
    {
        if (!MoveOnDisk)
            return path;
        if (PathEquals(path, Source))
            return Destination;
        if (IsDirectory && path.StartsWith(Source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return Destination + path[Source.Length..];
        return path;
    }

    public bool Affects(string path) =>
        !string.Equals(MapPath(path), path, StringComparison.Ordinal) || Edits.Any(edit => PathEquals(edit.Path, path));

    public static async Task<ExplorerRename> PrepareAsync(SolutionStructure solution, ExplorerNode node, string name)
    {
        var source = (node.IsFolder ? node.DirectoryPath : node.PathHint)!;
        if (node.ProjectCount is not null || node.SourceProject?.Id == node.SolutionEntryId && node.SolutionEntryId is not null)
        {
            var extension = Path.GetExtension(source);
            if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                name += extension;
        }

        ValidateName(name);
        var solutionPath = solution.Root.PathHint!;
        var destination = Path.Combine(Path.GetDirectoryName(source)!, name);
        var edits = new List<RenameEdit>();
        var move = node.IsFolder ? Directory.Exists(source) : File.Exists(source);
        if (!move && !(node.IsFolder && node.SolutionEntryId is not null))
            throw new FileNotFoundException("이름을 변경할 파일 또는 폴더가 없습니다.", source);
        if (!PathEquals(source, destination) && (File.Exists(destination) || Directory.Exists(destination)))
            throw new IOException("같은 이름의 파일 또는 폴더가 이미 있습니다.");

        var rename = new ExplorerRename(source, destination, node.IsFolder, move, edits);
        if (node == solution.Root)
            return rename;

        var solutionFile = await ReadTextAsync(solutionPath);
        var rewritten = rename.RewriteSolution(solutionFile.Text, solutionPath, node);
        if (rewritten != solutionFile.Text)
            edits.Add(CreateEdit(solutionPath, solutionFile, rewritten));

        if (move)
        {
            foreach (var project in solution.Projects.Where(project => File.Exists(project.PathHint)))
            {
                var path = project.PathHint!;
                var file = await ReadTextAsync(path);
                var updated = rename.RewriteProject(file.Text, path);
                if (updated is not null)
                    edits.Add(CreateEdit(path, file, updated));
            }
        }
        return rename;
    }

    public void Apply()
    {
        var moved = MoveOnDisk && Source != Destination;
        if (moved)
            Move(Source, Destination);

        var applied = new List<RenameEdit>();
        try
        {
            foreach (var edit in Edits)
            {
                var path = MapPath(edit.Path);
                if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(edit.Original))
                    throw new IOException($"이름 변경 중 파일이 수정되었습니다.\n{path}");
                Replace(path, edit.Updated);
                applied.Add(edit);
            }
        }
        catch (Exception error)
        {
            try
            {
                foreach (var edit in applied.AsEnumerable().Reverse())
                    Replace(MapPath(edit.Path), edit.Original);
                if (moved)
                    Move(Destination, Source);
            }
            catch (Exception rollback)
            {
                throw new IOException($"이름 변경을 되돌리지 못했습니다.\n{error.Message}\n{rollback.Message}", rollback);
            }
            throw;
        }
    }

    private void Move(string from, string to)
    {
        void MoveEntry(string oldPath, string newPath)
        {
            if (IsDirectory)
                Directory.Move(oldPath, newPath);
            else
                File.Move(oldPath, newPath);
        }

        if (!PathEquals(from, to))
        {
            MoveEntry(from, to);
            return;
        }

        var temporary = Path.Combine(Path.GetDirectoryName(from)!, $".myide-rename-{Guid.NewGuid():N}");
        MoveEntry(from, temporary);
        try { MoveEntry(temporary, to); }
        catch
        {
            MoveEntry(temporary, from);
            throw;
        }
    }

    private string RewriteSolution(string text, string solutionPath, ExplorerNode node)
    {
        var directory = Path.GetDirectoryName(solutionPath)!;
        var inItems = false;
        return Regex.Replace(text, @"[^\r\n]+", line =>
        {
            var entry = line.Value.Trim();
            var project = SolutionLoader.ProjectLine().Match(line.Value);
            if (project.Success)
            {
                inItems = false;
                var name = project.Groups["name"];
                var path = project.Groups["path"];
                var isFolder = Guid.TryParse(project.Groups["type"].Value, out var kind) &&
                    kind == new Guid("2150E333-8FDC-42A3-9474-1A3956D46DE8");
                var isRenamedNode = Guid.TryParse(project.Groups["id"].Value, out var id) && id == node.SolutionEntryId;
                var newName = isRenamedNode ? (isFolder ? Path.GetFileName(Destination) :
                    Path.GetFileNameWithoutExtension(Destination)) : name.Value;
                var newPath = isFolder
                    ? (isRenamedNode ? newName : path.Value)
                    : RewriteReference(path.Value, directory, directory);
                return line.Value[..name.Index] + newName + line.Value[(name.Index + name.Length)..path.Index] +
                    newPath + line.Value[(path.Index + path.Length)..];
            }

            if (entry.StartsWith("ProjectSection(SolutionItems)", StringComparison.Ordinal))
                inItems = true;
            else if (entry is "EndProjectSection" or "EndProject")
                inItems = false;
            else if (inItems)
            {
                var item = Regex.Match(line.Value, @"^(\s*)(.*?)(\s+=\s+|=)(.*?)(\s*)$");
                if (item.Success)
                {
                    var left = RewriteReference(item.Groups[2].Value, directory, directory);
                    var right = RewriteReference(item.Groups[4].Value, directory, directory);
                    return item.Groups[1].Value + left + item.Groups[3].Value + right + item.Groups[5].Value;
                }
            }
            return line.Value;
        });
    }

    private string? RewriteProject(string text, string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        var newDirectory = Path.GetDirectoryName(MapPath(path))!;
        var document = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        var changed = false;
        foreach (var element in document.Descendants().Where(element => element.Name.LocalName is not
                     ("Reference" or "PackageReference" or "FrameworkReference" or "PackageVersion" or "Using")))
        {
            foreach (var attribute in element.Attributes().Where(attribute =>
                         attribute.Name.LocalName is "Include" or "Update" or "Remove" ||
                         element.Name.LocalName == "Import" && attribute.Name.LocalName == "Project"))
            {
                var parts = attribute.Value.Split(';');
                var replacement = string.Join(';', parts.Select(part => RewriteReference(part, directory, newDirectory)));
                if (replacement == attribute.Value)
                    continue;

                if (!IsDirectory && attribute.Name.LocalName == "Include" && parts.Length == 1 &&
                    IsLiteralPath(parts[0]) && PathEquals(Path.GetFullPath(parts[0], directory), Source))
                {
                    var link = element.Attributes().FirstOrDefault(value => value.Name.LocalName == "Link");
                    var linkElement = element.Elements().FirstOrDefault(value => value.Name.LocalName == "Link");
                    if (link is not null)
                        link.Value = RenameLeaf(link.Value);
                    if (linkElement is not null)
                        linkElement.Value = RenameLeaf(linkElement.Value);
                }
                attribute.Value = replacement;
                changed = true;
            }
        }

        if (!changed)
            return null;
        var builder = new StringBuilder();
        if (document.Declaration is not null)
            builder.Append(document.Declaration);
        builder.Append(document.ToString(SaveOptions.DisableFormatting));
        return builder.ToString();
    }

    private string RenameLeaf(string path)
    {
        if (!IsLiteralPath(path))
            return path;
        var separator = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        return path[..(separator + 1)] + Path.GetFileName(Destination);
    }

    private string RewriteReference(string reference, string oldBase, string newBase)
    {
        var value = reference.Trim();
        var wildcard = value.IndexOfAny(['*', '?']);
        if (IsDirectory && wildcard >= 0)
        {
            var separator = value.LastIndexOfAny(['\\', '/'], wildcard);
            if (separator > 0)
            {
                var prefix = value[..separator];
                var rewritten = RewriteReference(prefix, oldBase, newBase);
                if (rewritten != prefix)
                    return reference[..(reference.Length - reference.TrimStart().Length)] + rewritten +
                        value[separator..] + reference[reference.TrimEnd().Length..];
            }
            return reference;
        }
        if (!IsLiteralPath(value))
            return reference;
        try
        {
            var oldPath = Path.GetFullPath(value, oldBase);
            var newPath = MapPath(oldPath);
            if (oldPath == newPath && oldBase == newBase)
                return reference;
            var replacement = Path.IsPathRooted(value) ? newPath : Path.GetRelativePath(newBase, newPath);
            if (value.Contains('/') && !value.Contains('\\'))
                replacement = replacement.Replace('\\', '/');
            return reference[..(reference.Length - reference.TrimStart().Length)] + replacement +
                reference[reference.TrimEnd().Length..];
        }
        catch (ArgumentException) { return reference; }
    }

    private static bool IsLiteralPath(string value) => value.Length > 0 &&
        value.IndexOfAny(['*', '?', '<', '>', '|', '"', '\0', '%']) < 0 &&
        !value.Contains("$(") && !value.Contains("@(");

    private static bool PathEquals(string left, string right) =>
        StringComparer.OrdinalIgnoreCase.Equals(left, right);

    internal static void ValidateName(string name)
    {
        var device = name.Split('.')[0].TrimEnd();
        if (name.Length == 0 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(device, @"^(CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase))
            throw new ArgumentException("사용할 수 없는 파일 또는 폴더 이름입니다.");
    }

    private static async Task<EditorFile> ReadTextAsync(string path) =>
        await EditorFile.ReadAsync(path) ?? throw new InvalidDataException($"텍스트 파일을 읽을 수 없습니다.\n{path}");

    private static RenameEdit CreateEdit(string path, EditorFile file, string updated) =>
        new(path, Encode(file, file.Text), Encode(file, updated));

    private static byte[] Encode(EditorFile file, string text) =>
        file.Encoding.GetPreamble().Concat(file.Encoding.GetBytes(text)).ToArray();

    private static void Replace(string path, byte[] contents)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, contents);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
