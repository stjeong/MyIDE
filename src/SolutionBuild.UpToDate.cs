using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyIDE;

// What a build of the solution leaves out: the projects that were built before and whose sources and
// dependencies are as they were then. Kept in .myide\build_state.json beside the solution.
internal static partial class SolutionBuild
{
    // Fingerprint: of what the project is built from. Outputs: what the build said it made.
    internal sealed record BuiltProject(string Fingerprint, string[] Outputs);

    private static readonly JsonSerializerOptions StateJson = new() { WriteIndented = true };

    // Include="…" of an item, Project="…" of an import, and the path of a referenced assembly.
    [GeneratedRegex(@"\b(?:Include|Project)\s*=\s*""(?<path>[^""]+)""|<HintPath>\s*(?<path>[^<]+?)\s*</HintPath>", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectInput();

    // "  Name -> D:\…\Name.dll", as a build reports what it made.
    [GeneratedRegex(@"^\s*\S.*? -> (?<path>.+?)\s*$")]
    private static partial Regex BuiltOutput();

    private static readonly HashSet<string> LeftOut = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "obj", ".vs", ".git", ".myide", ".idea", "node_modules", "packages", "TestResults" };

    // Where a C++ project keeps what its builds make, within its own directory: x64\Debug, Win32\Release.
    private static readonly HashSet<string> NativeLeftOut = new(StringComparer.OrdinalIgnoreCase)
        { "Debug", "Release", "x64", "x86", "Win32", "ARM", "ARM64", "ipch" };

    // <AdditionalIncludeDirectories>..\shared;%(AdditionalIncludeDirectories)</AdditionalIncludeDirectories>
    [GeneratedRegex(@"<AdditionalIncludeDirectories>(?<list>[^<]*)</AdditionalIncludeDirectories>", RegexOptions.IgnoreCase)]
    private static partial Regex IncludeDirectories();

    private static readonly string[] SharedSettings =
        ["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json", "nuget.config"];

    private static string StatePath(string solutionPath) =>
        Path.Combine(Path.GetDirectoryName(solutionPath)!, ".myide", "build_state.json");

    private static Dictionary<string, BuiltProject> ReadBuildState(string solutionPath)
    {
        try
        {
            var path = StatePath(solutionPath);
            if (File.Exists(path) &&
                JsonSerializer.Deserialize<Dictionary<string, BuiltProject>>(File.ReadAllText(path)) is { } saved)
                return new Dictionary<string, BuiltProject>(saved.Where(entry => entry.Value?.Fingerprint is not null),
                    StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read the build state: {0}", error.Message);
        }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    private static void SaveBuildState(string solutionPath, Dictionary<string, BuiltProject> state)
    {
        var path = StatePath(solutionPath);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, StateJson));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save the build state: {0}", error.Message);
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string StateKey(Unit unit, BuildConfiguration? configuration) =>
        $"{unit.Id:D}|{configuration?.Name}|{configuration?.Platform}";

    // The path of an output in a line of the build, if the line reports one that is there.
    private static string? OutputOf(string line)
    {
        if (BuiltOutput().Match(line) is not { Success: true } match)
            return null;
        try
        {
            var path = match.Groups["path"].Value;
            return Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    // A value that changes when anything the project is built from does: the files in its directory
    // other than what builds make, the files its project file names elsewhere (linked sources, shared
    // projects, imports, referenced assemblies), the settings of the directories above it, the
    // configuration, and the projects it needs. Each file counts by its time and size.
    private static string Fingerprint(Unit unit, BuildConfiguration? configuration, string solutionPath)
    {
        var files = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var directory = Path.GetDirectoryName(unit.Path)!;
        var native = NativeProject.Is(unit.Path);
        bool Skipped(string name) => LeftOut.Contains(name) || native && (NativeLeftOut.Contains(name) ||
            name.Equals(configuration?.Name, StringComparison.OrdinalIgnoreCase) ||
            name.Equals(configuration?.Platform, StringComparison.OrdinalIgnoreCase));
        AddDirectory(directory);
        AddNamedBy(unit.Path, 0);
        if (native)
            AddIncluded();

        var solutionDirectory = Path.GetDirectoryName(solutionPath)!;
        for (var above = directory; above is not null; above = Path.GetDirectoryName(above))
        {
            foreach (var name in SharedSettings)
            {
                if (File.Exists(Path.Combine(above, name)))
                    files.Add(Path.Combine(above, name));
            }
            if (above.TrimEnd('\\', '/').Equals(solutionDirectory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                break;
        }

        var text = new StringBuilder();
        text.Append(configuration?.Name).Append('|').Append(configuration?.Platform).Append('\n');
        foreach (var needed in unit.Needs.Order())
            text.Append(needed.ToString("D")).Append('\n');
        foreach (var file in files)
        {
            try
            {
                var info = new FileInfo(file);
                text.Append(file).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('|').Append(info.Length).Append('\n');
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                text.Append(file).Append("|?\n");
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));

        void AddDirectory(string root)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(root))
                    files.Add(file);
                foreach (var child in Directory.EnumerateDirectories(root))
                {
                    if (!Skipped(Path.GetFileName(child)))
                        AddDirectory(child);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        // The headers of the directories the project adds to those searched, where they are outside it.
        void AddIncluded()
        {
            string content;
            try { content = File.ReadAllText(unit.Path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }

            var solutionRoot = Path.GetDirectoryName(solutionPath)! + "\\";
            foreach (Match match in IncludeDirectories().Matches(content))
            {
                var list = System.Net.WebUtility.HtmlDecode(match.Groups["list"].Value)
                    .Replace("$(ProjectDir)", directory + "\\", StringComparison.OrdinalIgnoreCase)
                    .Replace("$(MSBuildProjectDirectory)", directory, StringComparison.OrdinalIgnoreCase)
                    .Replace("$(SolutionDir)", solutionRoot, StringComparison.OrdinalIgnoreCase);
                foreach (var part in list.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (part.Contains("$(") || part.Contains("%("))
                        continue;
                    try
                    {
                        var path = Path.GetFullPath(part, directory);
                        if (Directory.Exists(path) && !IsWithin(path, directory))
                            AddDirectory(path);
                    }
                    catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { }
                }
            }
        }

        void AddNamedBy(string projectFile, int depth)
        {
            string content;
            try { content = File.ReadAllText(projectFile); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return; }

            var from = Path.GetDirectoryName(projectFile)!;
            foreach (Match match in ProjectInput().Matches(content))
            {
                var named = Uri.UnescapeDataString(System.Net.WebUtility.HtmlDecode(match.Groups["path"].Value))
                    .Replace("$(MSBuildThisFileDirectory)", from + "\\", StringComparison.OrdinalIgnoreCase)
                    .Replace("$(MSBuildProjectDirectory)", directory, StringComparison.OrdinalIgnoreCase);
                foreach (var part in named.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (part.Contains("$(") || part.Contains('@') || part.Contains('%'))
                        continue;
                    try
                    {
                        // Of a pattern, all that is below where the pattern starts.
                        var wildcard = part.IndexOfAny(['*', '?']);
                        if (wildcard >= 0)
                        {
                            var fixedPart = part[..wildcard];
                            var cut = fixedPart.LastIndexOfAny(['\\', '/']);
                            var start = Path.GetFullPath(cut < 0 ? "." : fixedPart[..cut], from);
                            if (Directory.Exists(start) && !IsWithin(start, directory))
                                AddDirectory(start);
                            continue;
                        }
                        var path = Path.GetFullPath(part, from);
                        if (!File.Exists(path))
                            continue;
                        files.Add(path);
                        // A shared project, or an import of the project's own: what it names counts too.
                        var extension = Path.GetExtension(path);
                        if (depth < 4 && extension.ToLowerInvariant() is ".projitems" or ".props" or ".targets")
                            AddNamedBy(path, depth + 1);
                    }
                    catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { }
                }
            }
        }

        static bool IsWithin(string path, string root) =>
            (path.TrimEnd('\\', '/') + "\\").StartsWith(root.TrimEnd('\\', '/') + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
