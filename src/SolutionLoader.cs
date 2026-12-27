using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyIDE;

public sealed class ExplorerNode(string name, string icon, string? pathHint = null) : INotifyPropertyChanged
{
    public string Name { get; } = name;
    public string Icon { get; } = icon;
    public string? PathHint { get; } = pathHint;
    public bool IsFolder => Icon == "▸";
    // Of a file: the icon the shell shows for its extension. A C# source keeps its "C#" mark.
    public System.Windows.Media.ImageSource? FileIcon => Icon == "·" ? ShellIcons.OfFile(PathHint ?? Name) : null;
    public bool HasFileIcon => FileIcon is not null;
    internal Guid? SolutionEntryId { get; init; }
    internal ProjectSource? SourceProject { get; init; }
    // Of a node shown for a search of the explorer: the node of the tree it is a copy of.
    internal ExplorerNode? Original { get; init; }
    internal string? DirectoryPath { get; set; }
    // "External Dependencies": what is below it does not belong to the solution.
    internal bool IsExternal { get; init; }
    // "Dependencies" of a C# project and the projects below it: what the project refers to. They
    // are no files of the project, so nothing of them is renamed, deleted or opened.
    internal bool IsDependency { get; init; }
    // "Packages" below "Dependencies" and the packages below it: the <PackageReference> items of
    // the project. They are only shown.
    internal bool IsPackage { get; init; }
    // Of a project below "Dependencies": the project file that refers to it.
    internal string? ReferringProject { get; init; }
    // A referenced project whose project file is not there, and the "Dependencies" that holds one.
    public bool HasError { get; internal set; }

    internal void SetError(bool value)
    {
        if (HasError == value)
            return;
        HasError = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasError)));
    }
    internal string WorkspaceKey { get; set; } = "";
    public int? ProjectCount { get; internal set; }
    public string DisplayName => IsUnloaded ? $"{Name} (unloaded)"
        : ProjectCount is int count ? $"{Name} ({count} projects)" : Name;
    // An unloaded project shows nothing below it and is left out of the builds of the solution.
    public bool IsUnloaded { get; private set; }
    private List<ExplorerNode>? unloadedChildren;
    // The children, also those an unloaded project does not show.
    internal List<ExplorerNode> AllChildren => unloadedChildren ?? Children;
    public List<ExplorerNode> Children { get; private set; } = [];
    public bool IsExpanded { get; set; }
    public bool IsSelected { get; set; }
    public bool IsLoading { get; private set; }
    // The startup project of the solution: what F5 and Ctrl+F5 start. Shown in bold.
    public bool IsStartup { get; private set; }

    internal void SetStartup(bool value)
    {
        if (IsStartup == value)
            return;
        IsStartup = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsStartup)));
    }

    // Of a project: "Exe" when it builds something that can be started, "Library" when not. Empty for every other node.
    public string ProjectKind { get; set; } = "";
    // A directory that holds a go.mod: the root of a Go module.
    public bool IsGoModule { get; private set; }

    internal void SetGoModule(bool value)
    {
        if (IsGoModule == value)
            return;
        IsGoModule = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsGoModule)));
    }
    public bool IsRenaming { get; private set; }
    public GitFileState GitState { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetGitState(GitFileState value)
    {
        if (GitState == value)
            return;
        GitState = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(GitState)));
    }

    internal void SetRenaming(bool value)
    {
        IsRenaming = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsRenaming)));
    }

    internal void SetLoading(bool value)
    {
        IsLoading = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLoading)));
    }

    // Left out of the tree by a filter of the Solution Explorer.
    public bool IsHidden { get; private set; }

    internal void SetHidden(bool value)
    {
        if (IsHidden == value)
            return;
        IsHidden = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsHidden)));
    }

    internal void SetUnloaded(bool value)
    {
        if (IsUnloaded == value)
            return;
        IsUnloaded = value;
        if (value)
            (unloadedChildren, Children) = (Children, []);
        else
            (Children, unloadedChildren) = (unloadedChildren ?? [], null);
        foreach (var property in new[] { nameof(IsUnloaded), nameof(DisplayName), nameof(Children) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }

    internal void SetChildren(List<ExplorerNode> children)
    {
        if (IsUnloaded)
        {
            // Kept for when the project is loaded again.
            unloadedChildren = children;
            return;
        }
        Children = children;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Children)));
    }
}

internal sealed record SolutionConfiguration(string Name, IReadOnlyList<string> Platforms);
internal enum ProjectRuntime { Unsupported, ModernDotNet, DotNetFramework }
internal sealed record ProjectSource(Guid Id, string Path);
internal sealed record BuildConfiguration(string Name, string Platform)
{
    public static BuildConfiguration? Parse(string value)
    {
        var pair = value.Split('|', 2, StringSplitOptions.TrimEntries);
        return pair.Length == 2 && pair[0].Length > 0 && pair[1].Length > 0
            ? new BuildConfiguration(pair[0], pair[1]) : null;
    }
}

internal sealed record SolutionStructure(ExplorerNode Root, IReadOnlyList<ExplorerNode> Projects,
    IReadOnlyList<SolutionConfiguration> Configurations, IReadOnlyDictionary<string, BuildConfiguration> ProjectConfigurations)
{
    public IReadOnlyDictionary<string, BuildConfiguration> ProjectConfigurations { get; private set; } = ProjectConfigurations;
    // Those the solution names but does not build: no "Build.0" line, as when "Build" is not
    // checked in the Configuration Manager.
    private IReadOnlySet<string> notBuilt = new HashSet<string>();

    // What the solution file says of its projects, when it is read and whenever that is changed.
    internal void SetContexts(IReadOnlyDictionary<string, ProjectContext> contexts)
    {
        ProjectConfigurations = contexts.ToDictionary(pair => pair.Key,
            pair => new BuildConfiguration(pair.Value.Configuration, pair.Value.Platform), StringComparer.OrdinalIgnoreCase);
        notBuilt = contexts.Where(pair => !pair.Value.Build).Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // Whether a build of the solution under the selected configuration builds the project.
    public bool Builds(Guid projectId, BuildConfiguration selected) =>
        !notBuilt.Contains($"{projectId:B}.{selected.Name}|{selected.Platform}");

    public BuildConfiguration GetProjectConfiguration(Guid projectId, BuildConfiguration selected)
    {
        var configuration = ProjectConfigurations.GetValueOrDefault($"{projectId:B}.{selected.Name}|{selected.Platform}")
            ?? selected;
        // Visual Studio displays Any CPU in solution files, while C# project conditions use AnyCPU.
        return configuration.Platform.Equals("Any CPU", StringComparison.OrdinalIgnoreCase)
            ? configuration with { Platform = "AnyCPU" } : configuration;
    }
}

internal static partial class SolutionLoader
{
    internal static readonly Guid SolutionFolderType = new("2150E333-8FDC-42A3-9474-1A3956D46DE8");

    // Evaluated file items. Assembly and package references are not project files.
    private const string FileItemTypes =
        "Compile,Content,None,EmbeddedResource,Resource,Page,ApplicationDefinition," +
        "AdditionalFiles,EditorConfigFiles,SplashScreen,COMFileReference,RazorComponent," +
        "RazorGenerate,UpToDateCheckInput,Protobuf";

    [GeneratedRegex("""^\s*Project\s*\(\s*"(?<type>[^"]+)"\s*\)\s*=\s*"(?<name>[^"]+)"\s*,\s*"(?<path>[^"]+)"\s*,\s*"(?<id>[^"]+)"\s*$""")]
    internal static partial Regex ProjectLine();

    public static async Task<SolutionStructure> ReadSolutionAsync(string path, CancellationToken cancellationToken)
    {
        path = Path.GetFullPath(path);
        if (!Path.GetExtension(path).Equals(".sln", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(".sln 파일을 선택하세요.");

        var lines = await File.ReadAllLinesAsync(path, cancellationToken);
        var header = lines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
        if (header?.TrimStart().StartsWith("Microsoft Visual Studio Solution File, Format Version ",
                StringComparison.Ordinal) != true)
            throw new InvalidDataException("Visual Studio 솔루션 파일 형식이 아닙니다.");

        var root = new ExplorerNode(Path.GetFileNameWithoutExtension(path), "◇", path)
        {
            IsExpanded = true,
            IsSelected = true
        };
        var projects = BuildSolutionTree(lines, root, Path.GetDirectoryName(path)!);
        root.ProjectCount = projects.Count;
        var configurations = ReadConfigurationPairs(lines)
            .GroupBy(pair => pair.Configuration, StringComparer.OrdinalIgnoreCase)
            .Select(group => new SolutionConfiguration(group.Key,
                group.Select(pair => pair.Platform).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()))
            .ToArray();
        var solution = new SolutionStructure(root, projects, configurations, ReadProjectConfigurations(lines));
        solution.SetContexts(SolutionContexts.Read(lines));
        return solution;
    }

    private static Dictionary<string, BuildConfiguration> ReadProjectConfigurations(string[] lines)
    {
        var configurations = new Dictionary<string, BuildConfiguration>(StringComparer.OrdinalIgnoreCase);
        const string suffix = ".ActiveCfg";
        foreach (var entry in ReadGlobalSection(lines, "ProjectConfigurationPlatforms"))
        {
            var equals = entry.IndexOf('=');
            if (equals <= 0)
                continue;

            var key = entry[..equals].TrimEnd();
            if (key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                BuildConfiguration.Parse(entry[(equals + 1)..]) is { } configuration)
                configurations.TryAdd(key[..^suffix.Length], configuration);
        }
        return configurations;
    }

    private static IEnumerable<(string Configuration, string Platform)> ReadConfigurationPairs(string[] lines)
    {
        foreach (var entry in ReadGlobalSection(lines, "SolutionConfigurationPlatforms"))
        {
            var equals = entry.IndexOf('=');
            if (equals > 0 && BuildConfiguration.Parse(entry[..equals]) is { } configuration)
                yield return (configuration.Name, configuration.Platform);
        }
    }

    private static IEnumerable<string> ReadGlobalSection(string[] lines, string name)
    {
        var inSection = false;
        var header = $"GlobalSection({name})";
        foreach (var line in lines)
        {
            var entry = line.Trim();
            if (!inSection)
            {
                inSection = entry.StartsWith(header, StringComparison.Ordinal);
                continue;
            }

            if (entry == "EndGlobalSection")
                yield break;

            yield return entry;
        }
    }

    public static async Task<int> LoadProjectsAsync(SolutionStructure solution,
        Func<ExplorerNode, Task> started, Func<ExplorerNode, List<ExplorerNode>, Task> completed,
        CancellationToken cancellationToken)
    {
        var failures = 0;
        var visualStudioTools = await FindVisualStudioToolsAsync(token: cancellationToken);

        await Parallel.ForEachAsync(solution.Projects, new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Environment.ProcessorCount
        }, async (project, token) =>
        {
            await started(project);
            var result = new ExplorerNode(project.Name, project.Icon, project.PathHint)
            {
                ProjectKind = project.ProjectKind,
                SourceProject = project.SourceProject
            };
            try
            {
                await PopulateProjectAsync(result, solution.Root.PathHint!, visualStudioTools, token);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Interlocked.Increment(ref failures);
                result.Children.Clear();
                result.Children.Add(new ExplorerNode("프로젝트를 읽을 수 없습니다.", "!", error.Message));
            }
            await completed(project, result.Children);
        });
        return failures;
    }

    private static List<ExplorerNode> BuildSolutionTree(string[] lines, ExplorerNode root, string directory)
    {
        var folders = new Dictionary<Guid, ExplorerNode>();
        var projects = new Dictionary<Guid, ExplorerNode>();
        ExplorerNode? currentFolder = null;
        var inSolutionItems = false;
        foreach (var line in lines)
        {
            var match = ProjectLine().Match(line);
            if (match.Success)
            {
                currentFolder = null;
                inSolutionItems = false;
                if (!Guid.TryParse(match.Groups["id"].Value, out var id))
                    continue;

                var name = match.Groups["name"].Value;
                var entryPath = match.Groups["path"].Value;
                if (Guid.TryParse(match.Groups["type"].Value, out var type) && type == SolutionFolderType)
                {
                    var folder = new ExplorerNode(name, "▸") { SolutionEntryId = id };
                    if (folders.TryAdd(id, folder))
                        currentFolder = folder;
                }
                else if (Path.GetExtension(entryPath).Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                         NativeProject.Is(entryPath))
                {
                    var projectPath = Path.GetFullPath(entryPath, directory);
                    projects.TryAdd(id, new ExplorerNode(name, NativeProject.Is(entryPath) ? "C++" : "C#", projectPath)
                    {
                        ProjectKind = ProjectBuild.OutputKind(projectPath),
                        SolutionEntryId = id,
                        SourceProject = new ProjectSource(id, projectPath)
                    });
                }
                continue;
            }

            if (currentFolder is null)
                continue;

            var entry = line.Trim();
            if (entry == "EndProject")
            {
                currentFolder = null;
                inSolutionItems = false;
            }
            else if (entry.StartsWith("ProjectSection(", StringComparison.Ordinal))
            {
                inSolutionItems = entry.StartsWith("ProjectSection(SolutionItems)", StringComparison.Ordinal);
            }
            else if (entry == "EndProjectSection")
            {
                inSolutionItems = false;
            }
            else if (inSolutionItems)
            {
                var separator = entry.IndexOf(" = ", StringComparison.Ordinal);
                separator = separator >= 0 ? separator + 1 : entry.IndexOf('=');
                if (separator <= 0)
                    continue;

                var displayPath = entry[..separator].Trim();
                var filePath = entry[(separator + 1)..].Trim();
                if (displayPath.Length > 0 && filePath.Length > 0)
                {
                    currentFolder.Children.Add(new ExplorerNode(Path.GetFileName(displayPath), "·",
                        Path.GetFullPath(filePath, directory)));
                }
            }
        }

        var parents = new Dictionary<Guid, Guid>();
        var inNestedProjects = false;
        foreach (var line in lines)
        {
            var entry = line.Trim();
            if (entry.StartsWith("GlobalSection(NestedProjects)", StringComparison.Ordinal))
                inNestedProjects = true;
            else if (entry == "EndGlobalSection")
                inNestedProjects = false;
            else if (inNestedProjects)
            {
                var pair = entry.Split('=', 2);
                if (pair.Length == 2 && Guid.TryParse(pair[0], out var child) &&
                    Guid.TryParse(pair[1], out var parent) && folders.ContainsKey(parent))
                    parents.TryAdd(child, parent);
            }
        }

        foreach (var (id, folder) in folders)
        {
            var parent = root;
            if (parents.TryGetValue(id, out var parentId))
            {
                var visited = new HashSet<Guid> { id };
                var ancestor = parentId;
                while (visited.Add(ancestor))
                {
                    if (!parents.TryGetValue(ancestor, out ancestor))
                    {
                        parent = folders[parentId];
                        break;
                    }
                }
            }
            parent.Children.Add(folder);
        }

        foreach (var (id, project) in projects)
        {
            if (!parents.TryGetValue(id, out var parentId))
            {
                var parent = root;
                var relativeDirectory = Path.GetRelativePath(directory, Path.GetDirectoryName(project.PathHint!)!);
                if (!Path.IsPathRooted(relativeDirectory))
                {
                    foreach (var part in relativeDirectory.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        var matchingFolders = parent.Children.Where(node =>
                            node.IsFolder && node.Name.Equals(part, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                        if (matchingFolders.Length != 1)
                            break;
                        parent = matchingFolders[0];
                    }
                }
                parent.Children.Add(project);
            }
            else
            {
                folders[parentId].Children.Add(project);
            }
        }

        // The projects below a folder are in the order of their names, not in that of the file.
        foreach (var folder in folders.Values)
        {
            var sorted = new Queue<ExplorerNode>(folder.Children.Where(node => node.SourceProject is not null)
                .OrderBy(node => node.Name, StringComparer.OrdinalIgnoreCase));
            for (var index = 0; index < folder.Children.Count && sorted.Count > 0; index++)
            {
                if (folder.Children[index].SourceProject is not null)
                    folder.Children[index] = sorted.Dequeue();
            }
        }

        // The folders of the solution, at its top and below another folder, likewise.
        var solutionFolders = folders.Values.ToHashSet();
        foreach (var parent in folders.Values.Prepend(root))
        {
            var sorted = new Queue<ExplorerNode>(parent.Children.Where(solutionFolders.Contains)
                .OrderBy(node => node.Name, StringComparer.OrdinalIgnoreCase));
            for (var index = 0; index < parent.Children.Count && sorted.Count > 0; index++)
            {
                if (solutionFolders.Contains(parent.Children[index]))
                    parent.Children[index] = sorted.Dequeue();
            }
        }

        SetSolutionFolderPaths(root, directory);
        return projects.Values.ToList();
    }

    private static void SetSolutionFolderPaths(ExplorerNode parent, string directory)
    {
        foreach (var folder in parent.Children.Where(node => node.IsFolder))
        {
            var folderPath = Path.Combine(directory, folder.Name);
            folder.DirectoryPath = folderPath;
            SetSolutionFolderPaths(folder, folderPath);
        }
    }

    private static async Task PopulateProjectAsync(ExplorerNode project, string solutionPath, string? visualStudioTools, CancellationToken token)
    {
        var projectPath = project.PathHint!;
        if (!File.Exists(projectPath))
            throw new FileNotFoundException($"프로젝트 파일이 없습니다.\n{projectPath}");

        var files = new Dictionary<string, (string LogicalPath, string FullPath)>(StringComparer.OrdinalIgnoreCase);
        // <DependentUpon>: the file a file belongs under, by the path of the one that depends.
        var dependents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // <ProjectReference>: the project files the project refers to.
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // <PackageReference>: the packages the project refers to, with the version asked for.
        var packages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // The filters of a C++ project: folders of the tree that are no directories.
        NativeProject.FilterSet? filters = null;
        if (NativeProject.Is(projectPath))
        {
            // A C++ project names its files one by one, so the project file itself tells them.
            filters = NativeProject.Filters(projectPath);
            foreach (var file in NativeProject.Files(projectPath, filters))
                files.TryAdd(file.LogicalPath + "\0" + file.FullPath, file);
        }
        else
        {
            using var outer = await EvaluateAsync(projectPath, solutionPath, null, visualStudioTools, token);
            var frameworks = outer.RootElement.GetProperty("Properties").GetProperty("TargetFrameworks")
                .GetString()!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            AddItems(outer.RootElement, projectPath, files, dependents, references, packages);
            foreach (var framework in frameworks.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                using var inner = await EvaluateAsync(projectPath, solutionPath, framework, visualStudioTools, token);
                AddItems(inner.RootElement, projectPath, files, dependents, references, packages);
            }
        }

        var folders = new Dictionary<(ExplorerNode Parent, string Name), ExplorerNode>();
        ExplorerNode FolderOf(IEnumerable<string> parts)
        {
            var parent = project;
            foreach (var part in parts)
            {
                var key = (parent, part.ToUpperInvariant());
                if (!folders.TryGetValue(key, out var folder))
                {
                    folder = new ExplorerNode(part, "▸")
                    {
                        // A filter has no directory of its own: that of the project stands for it.
                        DirectoryPath = filters is not null ? Path.GetDirectoryName(projectPath)!
                            : Path.Combine(parent.DirectoryPath ?? Path.GetDirectoryName(projectPath)!, part)
                    };
                    folders.Add(key, folder);
                    parent.Children.Add(folder);
                }
                parent = folder;
            }
            return parent;
        }
        // Every filter is shown, also one that has no file.
        foreach (var filter in filters?.Names ?? [])
            FolderOf(filter.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries));
        var dependent = new List<(ExplorerNode Node, ExplorerNode Parent, string Upon)>();
        var owners = new Dictionary<ExplorerNode, ExplorerNode>();
        foreach (var (logicalPath, fullPath) in files.Values.OrderBy(file => file.LogicalPath, StringComparer.OrdinalIgnoreCase))
        {
            var parts = logicalPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            var parent = FolderOf(parts.SkipLast(1));
            var filename = parts[^1];
            var node = new ExplorerNode(filename,
                Path.GetExtension(filename).Equals(".cs", StringComparison.OrdinalIgnoreCase) ? "C#" : "·", fullPath)
            {
                SourceProject = project.SourceProject
            };
            parent.Children.Add(node);
            if (dependents.TryGetValue(fullPath, out var upon))
                dependent.Add((node, parent, upon));
        }
        // A file that depends on another ("ConfValue.cs" on "ConfValue.xml") is shown below it: the
        // other is looked for by its name among the files of the same folder.
        foreach (var (node, parent, upon) in dependent)
        {
            var name = Path.GetFileName(upon.Replace('/', '\\'));
            var owner = parent.Children.Concat(dependent.Where(other => other.Parent == parent).Select(other => other.Node))
                .FirstOrDefault(other => other != node && other.PathHint is not null && !other.IsFolder &&
                    other.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            // Not below itself, by whatever round of files that depend on each other.
            var loops = false;
            for (var at = owner; at is not null && !loops; at = owners.GetValueOrDefault(at))
                loops = at == node;
            if (owner is null || loops || !parent.Children.Remove(node) && !(owners.GetValueOrDefault(node)?.Children.Remove(node) ?? false))
                continue;
            owner.Children.Add(node);
            owners[node] = owner;
        }
        SortChildren(project);
        if (NativeProject.Is(projectPath))
        {
            // First in the project, and filled once the headers the sources include are known.
            var external = new ExplorerNode(CppExternal.Name, "▸")
            {
                DirectoryPath = Path.GetDirectoryName(projectPath)!, IsExternal = true
            };
            project.Children.Insert(0, external);
            var named = files.Values.Select(file => file.FullPath).ToList();
            _ = Task.Run(() => CppExternal.FillAsync(external, projectPath, solutionPath, named), CancellationToken.None);
        }
        else
        {
            // First in the project: the projects it refers to, one that is not there marked.
            var referred = references.OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
                .Select(path => new ExplorerNode(Path.GetFileNameWithoutExtension(path), "↗", path)
                {
                    IsExternal = true, IsDependency = true, HasError = !File.Exists(path), ReferringProject = projectPath
                }).ToList();
            var dependencies = new ExplorerNode(DependenciesName, "▸")
            {
                IsExternal = true, IsDependency = true, HasError = referred.Any(node => node.HasError)
            };
            if (packages.Count > 0)
            {
                // Before the projects: what comes from NuGet, each with its version.
                var folder = new ExplorerNode(PackagesName, "▸") { IsExternal = true, IsDependency = true, IsPackage = true };
                folder.Children.AddRange(packages.OrderBy(package => package.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(package => new ExplorerNode(package.Value.Length > 0 ? $"{package.Key} ({package.Value})" : package.Key, "◆")
                    {
                        IsExternal = true, IsDependency = true, IsPackage = true
                    }));
                dependencies.Children.Add(folder);
            }
            dependencies.Children.AddRange(referred);
            project.Children.Insert(0, dependencies);
        }
    }

    internal const string DependenciesName = "Dependencies";
    internal const string PackagesName = "Packages";

    private static void SortChildren(ExplorerNode node)
    {
        node.Children.Sort((left, right) =>
        {
            var byKind = (left.PathHint is not null).CompareTo(right.PathHint is not null);
            return byKind != 0 ? byKind : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        });
        foreach (var child in node.Children)
            SortChildren(child);
    }

    private static void AddItems(JsonElement evaluation, string projectPath,
        Dictionary<string, (string LogicalPath, string FullPath)> files, Dictionary<string, string> dependents,
        HashSet<string> references, Dictionary<string, string> packages)
    {
        foreach (var itemType in evaluation.GetProperty("Items").EnumerateObject())
        foreach (var item in itemType.Value.EnumerateArray())
        {
            if (itemType.Name == "PackageReference")
            {
                // Of several frameworks that ask for different versions, the first is shown.
                if (item.TryGetProperty("Identity", out var identity) && identity.GetString() is { Length: > 0 } package)
                    packages.TryAdd(package, item.TryGetProperty("Version", out var version) ? version.GetString() ?? "" : "");
                continue;
            }
            var fullPath = item.GetProperty("FullPath").GetString()!;
            if (itemType.Name == "ProjectReference")
            {
                references.Add(fullPath);
                continue;
            }
            if (item.TryGetProperty("DependentUpon", out var upon) && upon.GetString() is { Length: > 0 } owner)
                dependents.TryAdd(fullPath, owner);
            var logicalPath = item.TryGetProperty("Link", out var link) ? link.GetString() : null;
            if (string.IsNullOrWhiteSpace(logicalPath))
            {
                logicalPath = Path.GetRelativePath(Path.GetDirectoryName(projectPath)!, fullPath);
                if (Path.IsPathRooted(logicalPath) || logicalPath.StartsWith("..\\", StringComparison.Ordinal))
                    logicalPath = Path.GetFileName(fullPath);
            }

            logicalPath = logicalPath.Replace('/', '\\').Trim('\\');
            if (logicalPath.Length > 0 && !fullPath.Equals(projectPath, StringComparison.OrdinalIgnoreCase))
                files.TryAdd(logicalPath + "\0" + fullPath, (logicalPath, fullPath));
        }
    }

    private const string SymbolProperties =
        "TargetFrameworks,DefineConstants,TargetFrameworkIdentifier,TargetFrameworkVersion,UsingMicrosoftNETSdk";

    public static async Task<string[]> ReadDefineConstantsAsync(string projectPath, string solutionPath,
        BuildConfiguration configuration, CancellationToken token)
    {
        var tools = await FindVisualStudioToolsAsync(token);
        using var evaluated = await EvaluateAsync(projectPath, solutionPath, null, tools, token, configuration,
            SymbolProperties);
        var properties = evaluated.RootElement.GetProperty("Properties");
        var target = properties.GetProperty("TargetFrameworks").GetString()!
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (target is null)
            return SplitSymbols(properties);

        using var inner = await EvaluateAsync(projectPath, solutionPath, target, tools, token, configuration,
            SymbolProperties);
        return SplitSymbols(inner.RootElement.GetProperty("Properties"));

        static string[] SplitSymbols(JsonElement properties)
        {
            var symbols = properties.GetProperty("DefineConstants").GetString()!
                .Split([';', ',', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            // The SDK adds the framework symbols in a build target, so an evaluation does not have them.
            var implied = string.Equals(properties.GetProperty("UsingMicrosoftNETSdk").GetString(), "true",
                StringComparison.OrdinalIgnoreCase)
                ? FrameworkSymbols(properties.GetProperty("TargetFrameworkIdentifier").GetString() ?? "",
                    properties.GetProperty("TargetFrameworkVersion").GetString() ?? "")
                : [];
            return symbols.Concat(implied).Distinct(StringComparer.Ordinal).ToArray();
        }
    }

    private static readonly string[] NetVersions = ["5.0", "6.0", "7.0", "8.0", "9.0", "10.0", "11.0", "12.0"];
    private static readonly string[] CoreVersions = ["1.0", "1.1", "2.0", "2.1", "2.2", "3.0", "3.1"];
    private static readonly string[] StandardVersions = ["1.0", "1.1", "1.2", "1.3", "1.4", "1.5", "1.6", "2.0", "2.1"];
    private static readonly string[] FrameworkVersions =
    [
        "2.0", "3.5", "4.0", "4.5", "4.5.1", "4.5.2", "4.6", "4.6.1", "4.6.2", "4.7", "4.7.1", "4.7.2", "4.8", "4.8.1"
    ];

    // The symbols the .NET SDK defines for a target framework, such as NET6_0 and NET5_0_OR_GREATER for net6.0.
    internal static IEnumerable<string> FrameworkSymbols(string identifier, string frameworkVersion)
    {
        if (!Version.TryParse(frameworkVersion.TrimStart('v', 'V'), out var parsed))
            return [];

        // "4.8" and "4.8.0" are the same version.
        var version = parsed.Build > 0 ? new Version(parsed.Major, parsed.Minor, parsed.Build)
            : new Version(parsed.Major, parsed.Minor);
        return identifier switch
        {
            ".NETCoreApp" when version.Major >= 5 =>
                ["NET", Name("NET", "_"), "NETCOREAPP", .. OrGreater("NET", NetVersions, "_"),
                    .. CoreVersions.Select(known => $"NETCOREAPP{known.Replace('.', '_')}_OR_GREATER")],
            ".NETCoreApp" => ["NETCOREAPP", Name("NETCOREAPP", "_"), .. OrGreater("NETCOREAPP", CoreVersions, "_")],
            ".NETStandard" => ["NETSTANDARD", Name("NETSTANDARD", "_"), .. OrGreater("NETSTANDARD", StandardVersions, "_")],
            ".NETFramework" => ["NETFRAMEWORK", Name("NET", ""), .. OrGreater("NET", FrameworkVersions, "")],
            _ => []
        };

        IEnumerable<string> OrGreater(string prefix, string[] known, string separator) => known
            .Where(candidate => Version.Parse(candidate) <= version)
            .Select(candidate => $"{prefix}{candidate.Replace(".", separator)}_OR_GREATER");

        string Name(string prefix, string separator) => prefix + version.ToString().Replace(".", separator);
    }

    internal static async Task<(ProjectRuntime Runtime, string? VisualStudioTools)> GetProjectRuntimeAsync(
        string projectPath, string solutionPath,
        BuildConfiguration? configuration, CancellationToken token)
    {
        var tools = await FindVisualStudioToolsAsync(token);
        using var evaluation = await EvaluateAsync(projectPath, solutionPath, null, tools, token,
            configuration, "TargetFramework,TargetFrameworks,TargetFrameworkIdentifier");
        var properties = evaluation.RootElement.GetProperty("Properties");
        var identifier = properties.GetProperty("TargetFrameworkIdentifier").GetString();
        if (identifier == ".NETCoreApp")
            return (ProjectRuntime.ModernDotNet, tools);
        if (identifier == ".NETFramework")
            return (ProjectRuntime.DotNetFramework, tools);

        var targets = properties.GetProperty("TargetFrameworks").GetString() + ";" +
            properties.GetProperty("TargetFramework").GetString();
        var frameworks = targets.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (frameworks.Any(target =>
            {
                if (target.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase))
                    return true;
                var version = target.Split('-', 2)[0];
                return version.StartsWith("net", StringComparison.OrdinalIgnoreCase) &&
                    Version.TryParse(version[3..], out var parsed) && parsed.Major >= 5;
            }))
            return (ProjectRuntime.ModernDotNet, tools);

        if (frameworks.Any(target => Regex.IsMatch(target, @"^net[1-4][0-9]{1,2}$", RegexOptions.IgnoreCase)))
            return (ProjectRuntime.DotNetFramework, tools);
        return (ProjectRuntime.Unsupported, tools);
    }

    // The file a build of the project makes, as MSBuild works it out: for a project with several
    // target frameworks that of the first. null when that cannot be found out.
    internal static async Task<string?> TargetPathAsync(string projectPath, string solutionPath,
        BuildConfiguration? configuration, CancellationToken token)
    {
        if (NativeProject.Is(projectPath))
            return await NativeProject.TargetPathAsync(projectPath, solutionPath, configuration, token);
        try
        {
            var tools = await FindVisualStudioToolsAsync(token);
            string? framework = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var document = await EvaluateAsync(projectPath, solutionPath, framework, tools, token, configuration,
                    "TargetPath,TargetFrameworks");
                if (!document.RootElement.TryGetProperty("Properties", out var properties))
                    return null;
                var target = properties.TryGetProperty("TargetPath", out var path) ? path.GetString() : null;
                if (!string.IsNullOrWhiteSpace(target))
                    return target;
                framework = (properties.TryGetProperty("TargetFrameworks", out var all) ? all.GetString() : null)
                    ?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                if (framework is null)
                    return null;
            }
            return null;
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or IOException
            or System.ComponentModel.Win32Exception or JsonException)
        {
            return null;
        }
    }

    // The assemblies a project is compiled against, as MSBuild resolves them, with where its
    // program is put and the framework it is for; null when MSBuild cannot tell.
    // Usings: the "global using" lines the build writes for the project (<ImplicitUsings>, <Using>), as source.
    internal static async Task<(IReadOnlyList<string> Paths, string? OutputDirectory, string Framework, string Version, string Usings)?> ReferencePathsAsync(
        string projectPath, string solutionPath, CancellationToken token)
    {
        try
        {
            var tools = await FindVisualStudioToolsAsync(token);
            string? framework = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var document = await EvaluateAsync(projectPath, solutionPath, framework, tools, token, null,
                    "TargetFrameworks,TargetFramework,TargetFrameworkIdentifier,TargetFrameworkVersion,TargetPath",
                    ["-getItem:ReferencePath,Using", "-target:ResolveAssemblyReferences"]);
                var properties = document.RootElement.GetProperty("Properties");
                string Text(string name) => properties.TryGetProperty(name, out var value) ? value.GetString() ?? "" : "";
                // Of several frameworks the first is taken, as for running.
                if (Text("TargetFramework").Length == 0 && framework is null &&
                    Text("TargetFrameworks").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() is { } first)
                {
                    framework = first;
                    continue;
                }
                var paths = document.RootElement.TryGetProperty("Items", out var items) && items.TryGetProperty("ReferencePath", out var list)
                    ? list.EnumerateArray().Select(item => item.TryGetProperty("FullPath", out var path) ? path.GetString() : null)
                        .OfType<string>().ToArray()
                    : [];
                var usings = new System.Text.StringBuilder();
                if (items.ValueKind == JsonValueKind.Object && items.TryGetProperty("Using", out var named))
                {
                    foreach (var item in named.EnumerateArray())
                    {
                        string Of(string name) => item.TryGetProperty(name, out var value) ? value.GetString()?.Trim() ?? "" : "";
                        if (Of("Identity") is not { Length: > 0 } space)
                            continue;
                        usings.Append("global using ");
                        if (Of("Static").Equals("true", StringComparison.OrdinalIgnoreCase))
                            usings.Append("static ");
                        if (Of("Alias") is { Length: > 0 } alias)
                            usings.Append(alias).Append(" = ");
                        usings.Append("global::").Append(space).Append(";\n");
                    }
                }
                return (paths, Text("TargetPath") is { Length: > 0 } target ? Path.GetDirectoryName(target) : null,
                    Text("TargetFrameworkIdentifier"), Text("TargetFrameworkVersion"), usings.ToString());
            }
            return null;
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or IOException
            or System.ComponentModel.Win32Exception or JsonException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static async Task<JsonDocument> RunEvaluationAsync(string projectPath, string solutionPath,
        string? framework, string? visualStudioTools, CancellationToken token, BuildConfiguration? configuration = null,
        string? properties = null, string[]? more = null)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(projectPath)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        ProjectBuild.LeaveDeveloperPrompt(start);
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        var solutionDir = Path.GetDirectoryName(solutionPath)!.TrimEnd('\\', '/') + "\\";
        string[] args =
        [
            "msbuild", projectPath, "-nologo",
            "-p:DesignTimeBuild=true", "-p:BuildingInsideVisualStudio=true",
            $"-p:SolutionDir={EscapeProperty(solutionDir)}", $"-p:SolutionPath={EscapeProperty(solutionPath)}"
        ];
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        if (configuration is null && properties is null)
        {
            start.ArgumentList.Add("-getProperty:TargetFrameworks");
            start.ArgumentList.Add($"-getItem:{FileItemTypes},ProjectReference,PackageReference");
        }
        else
            start.ArgumentList.Add("-getProperty:" + (properties ?? "TargetFrameworks,DefineConstants"));
        if (configuration is not null)
        {
            start.ArgumentList.Add($"-p:Configuration={EscapeProperty(configuration.Name)}");
            start.ArgumentList.Add($"-p:Platform={EscapeProperty(configuration.Platform)}");
        }
        foreach (var arg in more ?? [])
            start.ArgumentList.Add(arg);
        if (visualStudioTools is not null)
            start.ArgumentList.Add($"-p:VSToolsPath={EscapeProperty(visualStudioTools)}");
        if (framework is not null)
            start.ArgumentList.Add($"-p:TargetFramework={EscapeProperty(framework)}");

        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet을 실행할 수 없습니다.");
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token);
            var result = await output;
            var diagnostics = await errors;
            if (process.ExitCode != 0)
                throw new InvalidDataException($"{diagnostics}\n{result}".Trim());

            var startOfJson = result.IndexOf('{');
            if (startOfJson < 0)
                throw new InvalidDataException("MSBuild 평가 결과가 비어 있습니다.");
            return JsonDocument.Parse(result.AsMemory(startOfJson));
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            throw;
        }
    }

    internal static async Task<string?> FindVisualStudioToolsAsync(CancellationToken token)
    {
        var installer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(installer))
            return null;

        var start = new ProcessStartInfo(installer)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-products", "*", "-utf8", "-find",
                     @"MSBuild\Microsoft\VisualStudio\**\Microsoft.WebApplication.targets" })
            start.ArgumentList.Add(argument);
        start.StandardOutputEncoding = System.Text.Encoding.UTF8;
        using var process = Process.Start(start);
        if (process is null)
            return null;

        var output = await process.StandardOutput.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var target = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(File.Exists);
        return target is null ? null : Path.GetDirectoryName(Path.GetDirectoryName(target));
    }

    internal static string EscapeProperty(string value) =>
        value.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C");
}


