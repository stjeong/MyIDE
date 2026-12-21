using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MyIDE;

// Git: a repository opened for its files and history, of no programming language: nothing to run or build.
internal enum FolderProjectType { Python, Go, Git }

// A project that is a directory and everything below it, rather than a solution file.
internal sealed record FolderProject(string Directory, FolderProjectType Type)
{
    private sealed record Definition(string Type);

    // Kept out of the tree: the repository's own data and this program's notes about the folder.
    private static readonly string[] Hidden = [".git", ".myide"];

    // Whether the project is of a language, and so has run configurations and environments.
    public bool HasLanguage => Type != FolderProjectType.Git;

    // What the user sees as the kind of the project.
    public string TypeName => Type == FolderProjectType.Git ? "Git 저장소" : $"{Type} 프로젝트";

    public string Name => Path.GetFileName(Directory) is { Length: > 0 } name ? name : Directory;

    // Stands for the folder where a solution has the path of its file: only its directory matters,
    // and its name is the key of the saved state of the tree.
    public string StatePath => Path.Combine(Directory, "(folder)");

    // type: what the user chose just now; null reads what was chosen when the folder was opened before.
    public static FolderProject Open(string directory, FolderProjectType? type)
    {
        directory = Path.GetFullPath(directory);
        if (Path.GetPathRoot(directory) != directory)
            directory = Path.TrimEndingDirectorySeparator(directory);
        var definition = Path.Combine(directory, ".myide", "project.json");
        try
        {
            if (type is { } chosen)
            {
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(definition)!);
                File.WriteAllText(definition, JsonSerializer.Serialize(new Definition(chosen.ToString())));
            }
            else if (File.Exists(definition) &&
                     Enum.TryParse<FolderProjectType>(
                         JsonSerializer.Deserialize<Definition>(File.ReadAllText(definition))?.Type, out var saved))
            {
                type = saved;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not use the project definition: {0}", error.Message);
        }
        return new FolderProject(directory, type ?? FolderProjectType.Python);
    }

    // The folder as a tree: directories first, then files, each by name.
    public (ExplorerNode Root, int Files) ReadTree(CancellationToken token)
    {
        var files = 0;
        var ignore = new GitIgnore(Directory);
        var root = new ExplorerNode(Name, "▸") { DirectoryPath = Directory, IsExpanded = true };
        Fill(root, new DirectoryInfo(Directory));
        return (root, files);

        void Fill(ExplorerNode node, DirectoryInfo directory)
        {
            token.ThrowIfCancellationRequested();
            FileSystemInfo[] entries;
            try
            {
                entries = directory.GetFileSystemInfos();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                node.Children.Add(new ExplorerNode("폴더를 읽을 수 없습니다.", "!", error.Message));
                return;
            }

            node.SetGoModule(entries.Any(entry => entry is FileInfo && entry.Name.Equals("go.mod", StringComparison.OrdinalIgnoreCase)));
            foreach (var entry in entries.OfType<DirectoryInfo>().OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (Hidden.Contains(entry.Name, StringComparer.OrdinalIgnoreCase) || ignore.IsIgnored(entry.FullName, true))
                    continue;

                var folder = new ExplorerNode(entry.Name, "▸") { DirectoryPath = entry.FullName };
                node.Children.Add(folder);
                // A link can lead back to a directory above it.
                if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    Fill(folder, entry);
            }
            foreach (var entry in entries.OfType<FileInfo>().OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (ignore.IsIgnored(entry.FullName, false))
                    continue;

                node.Children.Add(new ExplorerNode(entry.Name, "·", entry.FullName));
                files++;
            }
        }
    }
}
