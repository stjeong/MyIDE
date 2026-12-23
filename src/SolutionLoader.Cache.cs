using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyIDE;

// What MSBuild says of a project is kept, with a stamp of what it was said of: starting MSBuild
// takes more than a second for each project, which is most of the time a solution takes to load.
// The stamp covers the project file, the files it imports, those MSBuild takes from the
// directories above (Directory.Build.props and the like), what a restore of the packages left in
// obj, the names of the files below the project (a project of the SDK takes them by pattern) and
// the SDKs that are installed. When any of that differs, MSBuild is asked again.
internal static partial class SolutionLoader
{
    private const string CacheVersion = "2";

    private static readonly string CacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIDE", "evaluations");

    private static readonly string[] InheritedFiles =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "nuget.config"];

    private static readonly HashSet<string> SkippedDirectories =
        new(["bin", "obj", ".git", ".vs", "node_modules", "packages"], StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"<Import\s[^>]*?Project\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ImportLine();

    private static readonly Lazy<string> InstalledSdks = new(() =>
    {
        try
        {
            var sdks = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "sdk");
            return Directory.Exists(sdks)
                ? string.Join(";", Directory.EnumerateDirectories(sdks).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase))
                : "";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    });

    private static async Task<JsonDocument> EvaluateAsync(string projectPath, string solutionPath,
        string? framework, string? visualStudioTools, CancellationToken token, BuildConfiguration? configuration = null,
        string? properties = null, string[]? more = null)
    {
        // With a target to run it is more than an evaluation: what it finds is not kept.
        if (more is not null)
            return await RunEvaluationAsync(projectPath, solutionPath, framework, visualStudioTools, token, configuration, properties, more);

        string? file = null, stamp = null;
        try
        {
            // Before MSBuild is asked: a change made meanwhile gives another stamp the next time.
            (file, stamp) = await Task.Run(() =>
            {
                var key = Hash(string.Join("\n", CacheVersion, Path.GetFullPath(projectPath).ToUpperInvariant(), solutionPath.ToUpperInvariant(),
                    framework, configuration?.Name, configuration?.Platform, properties, visualStudioTools));
                var path = Path.Combine(CacheDirectory, key[..32] + ".json");
                return (path, StampOf(projectPath, solutionPath));
            }, token);
            if (File.Exists(file))
            {
                var text = await File.ReadAllTextAsync(file, token);
                var end = text.IndexOf('\n');
                if (end > 0 && text.AsSpan(0, end).SequenceEqual(stamp))
                    return JsonDocument.Parse(text.AsMemory(end + 1));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            // Not kept, or not to be read: MSBuild is asked.
            file = null;
        }

        var document = await RunEvaluationAsync(projectPath, solutionPath, framework, visualStudioTools, token, configuration, properties, more);
        if (file is not null && stamp is not null)
        {
            try
            {
                Directory.CreateDirectory(CacheDirectory);
                var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                await File.WriteAllTextAsync(temporary, stamp + "\n" + document.RootElement.GetRawText(), CancellationToken.None);
                File.Move(temporary, file, overwrite: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Asked again the next time.
            }
        }
        return document;
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string StampOf(string projectPath, string solutionPath)
    {
        projectPath = Path.GetFullPath(projectPath);
        var directory = Path.GetDirectoryName(projectPath)!;
        var text = new StringBuilder(CacheVersion).Append('\n').Append(InstalledSdks.Value).Append('\n');
        void Add(string path)
        {
            var info = new FileInfo(path);
            text.Append(path.ToUpperInvariant()).Append('|');
            if (info.Exists)
                text.Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks);
            text.Append('\n');
        }

        // The project and what it imports by a path that can be told without MSBuild.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var solutionDirectory = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!.TrimEnd('\\', '/') + "\\";
        void AddProject(string path, int depth)
        {
            if (!seen.Add(path))
                return;
            Add(path);
            if (depth > 6 || !File.Exists(path))
                return;
            var own = Path.GetDirectoryName(path)! + "\\";
            foreach (Match import in ImportLine().Matches(File.ReadAllText(path)))
            {
                var target = import.Groups[1].Value
                    .Replace("$(SolutionDir)", solutionDirectory, StringComparison.OrdinalIgnoreCase)
                    .Replace("$(MSBuildThisFileDirectory)", own, StringComparison.OrdinalIgnoreCase)
                    .Replace("$(MSBuildProjectDirectory)", directory, StringComparison.OrdinalIgnoreCase)
                    .Replace("$(ProjectDir)", directory + "\\", StringComparison.OrdinalIgnoreCase);
                // Those of MSBuild and the SDK itself: the installed SDKs stand for them.
                if (target.Contains("$(") || target.Contains('*') || target.Contains('@'))
                    continue;
                try
                {
                    AddProject(Path.GetFullPath(target, own), depth + 1);
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
                {
                }
            }
        }
        AddProject(projectPath, 0);
        Add(projectPath + ".user");

        // What MSBuild takes from the directory of the project and from every one above it.
        for (var at = directory; at is not null; at = Path.GetDirectoryName(at))
        {
            foreach (var name in InheritedFiles)
                Add(Path.Combine(at, name));
        }

        // What a restore of the packages wrote: they bring properties and items of their own.
        var obj = Path.Combine(directory, "obj");
        if (Directory.Exists(obj))
        {
            foreach (var path in Directory.EnumerateFiles(obj).Where(path => Path.GetExtension(path).ToLowerInvariant() is ".props" or ".targets" ||
                         Path.GetFileName(path).Equals("project.assets.json", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase))
                Add(path);
        }

        // The names of the files below the project: a file added or removed changes what a
        // pattern such as **/*.cs takes, without the project file being touched.
        var names = new List<string>();
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        void List(string folder)
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*", options))
                names.Add(path);
            foreach (var sub in Directory.EnumerateDirectories(folder, "*", options))
            {
                if (!SkippedDirectories.Contains(Path.GetFileName(sub)))
                    List(sub);
            }
        }
        List(directory);
        names.Sort(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
            text.Append(name.ToUpperInvariant()).Append('\n');
        return Hash(text.ToString());
    }
}
