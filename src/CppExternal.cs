using System.IO;

namespace MyIDE;

// "External Dependencies" of a C++ project in the Solution Explorer: the headers the sources of the
// project include, directly or through other headers, that the project itself does not name, so
// they are nowhere else below its node.
internal static class CppExternal
{
    public const string Name = "External Dependencies";

    // Finds the headers and puts them below the node. files: the files the project names.
    public static async Task FillAsync(ExplorerNode node, string projectPath, string solutionPath, IReadOnlyList<string> files)
    {
        List<ExplorerNode> children = [];
        try
        {
            var sources = files.Where(file => CppLanguage.Handles(file) && File.Exists(file)).ToList();
            if (sources.Count > 0)
            {
                // Where the project looks for headers, as its build does.
                var info = await CppProjectInfo.ReadAsync(projectPath, solutionPath, null);
                var directories = info?.IncludeDirectories ?? [];
                await CppIndex.RequestAsync(sources[0], null, directories, [.. sources.Skip(1)]);

                var named = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
                // What is below the directory of the solution is the solution's own, not external.
                var home = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                var seen = new HashSet<string>(sources, StringComparer.OrdinalIgnoreCase);
                var queue = new Queue<string>(sources);
                var external = new List<string>();
                while (queue.Count > 0)
                {
                    var file = queue.Dequeue();
                    foreach (var include in CppIndex.FileOf(file)?.Includes ?? [])
                    {
                        if (CppIndex.Resolve(file, include, directories) is not { } header || !seen.Add(header))
                            continue;
                        queue.Enqueue(header);
                        if (!named.Contains(header) && !header.StartsWith(home, StringComparison.OrdinalIgnoreCase))
                            external.Add(header);
                    }
                }
                children = [.. external.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .Select(path => new ExplorerNode(Path.GetFileName(path), "·", path))];
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            children = [new ExplorerNode("헤더를 읽을 수 없습니다.", "!", error.Message)];
        }
        node.SetChildren(children);
    }
}
