using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace MyIDE;

// A C++ project of Visual Studio: a .vcxproj. Its files are read from the project file itself; what
// only MSBuild can tell, such as where the program is built or which include directories a file is
// compiled with, is asked of the MSBuild of a Visual Studio that has the C++ tools.
internal static class NativeProject
{
    public static bool Is(string path) => Path.GetExtension(path).Equals(".vcxproj", StringComparison.OrdinalIgnoreCase);

    private static XDocument? Load(string projectPath)
    {
        try
        {
            return XDocument.Load(projectPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string? First(string projectPath, string element) =>
        Load(projectPath)?.Descendants().FirstOrDefault(node => node.Name.LocalName == element)?.Value.Trim();

    // "Exe" for an application; a library, static or dynamic, cannot be started.
    public static string OutputKind(string projectPath) =>
        (First(projectPath, "ConfigurationType") ?? "Application").Equals("Application", StringComparison.OrdinalIgnoreCase)
            ? "Exe" : "Library";

    // A program without a console: <SubSystem> is Windows.
    public static bool IsWindowsProgram(string projectPath) =>
        string.Equals(First(projectPath, "SubSystem"), "Windows", StringComparison.OrdinalIgnoreCase);

    public static string? Toolset(string projectPath) => First(projectPath, "PlatformToolset");

    private static readonly HashSet<string> NotFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "ProjectConfiguration", "ProjectReference", "Reference", "PackageReference", "SDKReference", "COMReference",
        "BuildMacro", "PropertyPageSchema", "ProjectCapability", "Service", "Import"
    };

    // The full path an Include of an item stands for; null when only an evaluation could tell it.
    private static string? FullPathOf(string include, string directory)
    {
        var relative = Uri.UnescapeDataString(include).Replace("$(ProjectDir)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("$(MSBuildProjectDirectory)\\", "", StringComparison.OrdinalIgnoreCase)
            .Replace("$(MSBuildThisFileDirectory)", "", StringComparison.OrdinalIgnoreCase);
        if (relative.Contains("$(") || relative.Contains('*') || relative.Contains('?') || relative.Contains('@'))
            return null;
        try
        {
            return Path.GetFullPath(relative, directory);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    // What <project>.vcxproj.filters says: the filters, which are the folders Visual Studio shows
    // the files of the project in, by name ("Source Files", "Source Files\Net"); the filter each
    // file is given; and the extensions a filter takes when a file is given none.
    public sealed record FilterSet(List<string> Names, Dictionary<string, string> OfFile, List<(string Name, HashSet<string> Extensions)> Extensions)
    {
        public string? Of(string fullPath)
        {
            if (OfFile.TryGetValue(fullPath, out var filter))
                return filter;
            var extension = Path.GetExtension(fullPath).TrimStart('.');
            return extension.Length == 0 ? null : Extensions.FirstOrDefault(entry => entry.Extensions.Contains(extension)).Name;
        }
    }

    // null when the project has no filters file, or one that names no filter.
    public static FilterSet? Filters(string projectPath)
    {
        var file = projectPath + ".filters";
        if (!File.Exists(file) || Load(file) is not { } document)
            return null;
        var directory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var set = new FilterSet([], new(StringComparer.OrdinalIgnoreCase), []);
        foreach (var item in document.Descendants().Where(node => node.Parent?.Name.LocalName == "ItemGroup"))
        {
            if (item.Attribute("Include")?.Value is not { Length: > 0 } include)
                continue;
            if (item.Name.LocalName == "Filter")
            {
                var name = Uri.UnescapeDataString(include).Trim('\\', '/');
                if (name.Length == 0 || set.Names.Contains(name, StringComparer.OrdinalIgnoreCase))
                    continue;
                set.Names.Add(name);
                var extensions = item.Elements().FirstOrDefault(child => child.Name.LocalName == "Extensions")?.Value
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(extension => extension.TrimStart('*').TrimStart('.')).ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (extensions is { Count: > 0 })
                    set.Extensions.Add((name, extensions));
            }
            else if (item.Elements().FirstOrDefault(child => child.Name.LocalName == "Filter")?.Value.Trim() is { Length: > 0 } filter &&
                     FullPathOf(include, directory) is { } full)
                set.OfFile.TryAdd(full, Uri.UnescapeDataString(filter).Trim('\\', '/'));
        }
        return set.Names.Count > 0 ? set : null;
    }

    // The files the project names, each with the path it has below the project in the tree: with
    // filters its filter and name, else its place below the directory of the project.
    public static List<(string LogicalPath, string FullPath)> Files(string projectPath, FilterSet? filters = null)
    {
        var document = Load(projectPath) ?? throw new InvalidDataException($"프로젝트 파일을 읽을 수 없습니다.\n{projectPath}");
        var directory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var files = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in document.Descendants().Where(node => node.Parent?.Name.LocalName == "ItemGroup"))
        {
            if (NotFiles.Contains(item.Name.LocalName) || item.Attribute("Include")?.Value is not { Length: > 0 } include)
                continue;
            foreach (var one in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // What only an evaluation could tell is left out.
                if (FullPathOf(one, directory) is not { } full || !seen.Add(full))
                    continue;
                string logical;
                if (filters is not null)
                    logical = filters.Of(full) is { } filter ? filter + "\\" + Path.GetFileName(full) : Path.GetFileName(full);
                else
                {
                    logical = Path.GetRelativePath(directory, full);
                    if (Path.IsPathRooted(logical) || logical.StartsWith("..\\", StringComparison.Ordinal))
                        logical = Path.GetFileName(full);
                }
                files.Add((logical, full));
            }
        }
        return files;
    }

    // Whether the solution has a C++ project: then it is built by the MSBuild of Visual Studio.
    public static bool SolutionHasNative(string solutionPath)
    {
        try
        {
            return File.ReadLines(solutionPath).Any(line => SolutionLoader.ProjectLine().Match(line) is { Success: true } match &&
                Is(match.Groups["path"].Value));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Whether the solution has only C++ projects, none of which takes packages by PackageReference:
    // then a build has nothing to restore first.
    public static bool SolutionRestoresNothing(string solutionPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
            var projects = File.ReadLines(solutionPath).Select(line => SolutionLoader.ProjectLine().Match(line))
                .Where(match => match.Success).Select(match => match.Groups["path"].Value)
                // A solution folder is written as a project too, with its name for a path.
                .Where(path => Path.GetExtension(path).EndsWith("proj", StringComparison.OrdinalIgnoreCase)).ToList();
            return projects.Count > 0 && projects.All(path => Is(path) &&
                !File.ReadAllText(Path.GetFullPath(path, directory)).Contains("PackageReference", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static readonly Dictionary<string, Task<string?>> MsBuilds = new(StringComparer.OrdinalIgnoreCase);

    // MSBuild.exe of a Visual Studio with the C++ tools: the one the toolset of the project came
    // with if it is installed, or else the newest.
    public static async Task<string> FindMsBuildAsync(string? toolset, CancellationToken token)
    {
        Task<string?> search;
        lock (MsBuilds)
        {
            if (!MsBuilds.TryGetValue(toolset ?? "", out search!))
                MsBuilds[toolset ?? ""] = search = Task.Run(() => Search(toolset));
        }
        return await search.WaitAsync(token) ?? throw new FileNotFoundException(
            "C++ 프로젝트를 빌드할 MSBuild를 찾을 수 없습니다. Visual Studio 또는 Build Tools의 \"C++를 사용한 데스크톱 개발\" 워크로드가 필요합니다.\n" +
            $"Build Tools 다운로드: {BuildToolsDownload}");
    }

    // Where Microsoft gives the Build Tools for Visual Studio; a double click on it in the output opens it.
    public const string BuildToolsDownload = "https://visualstudio.microsoft.com/visual-cpp-build-tools/";

    // The toolsets of Visual C++ a project may name, the oldest first.
    public static readonly string[] KnownToolsets = ["v141", "v142", "v143", "v145"];

    // The Visual C++ toolsets (v143, v145, …) installed on this computer: of every Visual Studio
    // and Build Tools, those that have both the MSBuild files of the toolset and its compiler.
    public static Task<IReadOnlyList<string>> InstalledToolsetsAsync() => Task.Run<IReadOnlyList<string>>(() =>
    {
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var installer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(installer))
            return [];
        try
        {
            var start = new ProcessStartInfo(installer)
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
            };
            foreach (var argument in (string[])["-products", "*", "-prerelease", "-utf8", "-property", "installationPath"])
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null)
                return [];
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            foreach (var installation in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // The compilers: VC\Tools\MSVC\14.44.35207 is the one of v143.
                var compilers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var tools = Path.Combine(installation, "VC", "Tools", "MSVC");
                if (Directory.Exists(tools))
                {
                    foreach (var version in Directory.EnumerateDirectories(tools).Select(Path.GetFileName))
                    {
                        var parts = version!.Split('.');
                        if (parts.Length >= 2 && parts[0] == "14" && int.TryParse(parts[1], out var minor))
                            compilers.Add(minor < 20 ? "v141" : minor < 30 ? "v142" : minor < 50 ? "v143" : minor < 60 ? "v145" : "");
                    }
                }
                // What MSBuild knows of: MSBuild\Microsoft\VC\v170\Platforms\x64\PlatformToolsets\v143.
                var targets = Path.Combine(installation, "MSBuild", "Microsoft", "VC");
                if (!Directory.Exists(targets))
                    continue;
                foreach (var generation in Directory.EnumerateDirectories(targets))
                {
                    var platforms = Path.Combine(generation, "Platforms");
                    if (!Directory.Exists(platforms))
                        continue;
                    foreach (var toolsets in Directory.EnumerateDirectories(platforms).Select(platform => Path.Combine(platform, "PlatformToolsets"))
                                 .Where(Directory.Exists))
                    {
                        found.UnionWith(Directory.EnumerateDirectories(toolsets).Select(Path.GetFileName).Where(compilers.Contains)!);
                    }
                }
            }
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
        }
        return [.. found];
    });

    private static string? Search(string? toolset)
    {
        var installer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(installer))
            return null;
        // v141 came with Visual Studio 2017 (15), v142 with 2019 (16), v143 with 2022 (17), v145 with 18.
        var range = toolset?.ToLowerInvariant() switch
        {
            "v141" => "[15.0,16.0)", "v142" => "[16.0,17.0)", "v143" => "[17.0,18.0)", "v145" => "[18.0,19.0)", _ => null
        };
        const string Tools = "Microsoft.VisualStudio.Component.VC.Tools.x86.x64";
        string[][] attempts =
        [
            .. range is null ? (string[][])[] : [["-version", range, "-requires", Tools]],
            ["-latest", "-requires", Tools], ["-latest"]
        ];
        foreach (var attempt in attempts)
        {
            var start = new ProcessStartInfo(installer)
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
            };
            foreach (var argument in (string[])["-products", "*", "-utf8", .. attempt, "-find", @"MSBuild\**\Bin\MSBuild.exe"])
                start.ArgumentList.Add(argument);
            try
            {
                using var process = Process.Start(start);
                if (process is null)
                    continue;
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                var found = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Where(File.Exists).ToList();
                // The 64 bit one where there is a choice.
                if ((found.FirstOrDefault(path => path.Contains(@"\amd64\", StringComparison.OrdinalIgnoreCase)) ?? found.FirstOrDefault()) is { } best)
                    return best;
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
            {
            }
        }
        return null;
    }

    // What the console of this computer writes in, which is what MSBuild.exe and the compiler it
    // runs write in when their output is not a console.
    public static Encoding ConsoleEncoding
    {
        get
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException)
            {
                return Encoding.UTF8;
            }
        }
    }

    // An evaluation of the project by MSBuild: the properties, and the items of the types asked
    // for with all their metadata. null when it cannot be had.
    public static async Task<JsonDocument?> EvaluateAsync(string projectPath, string solutionPath, BuildConfiguration? configuration,
        string properties, string? items, CancellationToken token)
    {
        try
        {
            var build = await FindMsBuildAsync(Toolset(projectPath), token);
            if (!CanGetProperties(build))
                return await EvaluateByTargetAsync(build, projectPath, solutionPath, configuration, properties, items, token);
            var start = new ProcessStartInfo(build)
            {
                WorkingDirectory = Path.GetDirectoryName(projectPath)!, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8
            };
            ProjectBuild.LeaveDeveloperPrompt(start);
            var solutionDirectory = Path.GetDirectoryName(solutionPath)!.TrimEnd('\\', '/') + "\\";
            // Two properties at least: one alone is written as bare text, not as JSON.
            string[] arguments =
            [
                projectPath, "-nologo", $"-getProperty:MSBuildProjectName,{properties}",
                $"-p:SolutionDir={SolutionLoader.EscapeProperty(solutionDirectory)}",
                $"-p:SolutionPath={SolutionLoader.EscapeProperty(solutionPath)}"
            ];
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            if (items is not null)
                start.ArgumentList.Add($"-getItem:{items}");
            if (configuration is not null)
            {
                start.ArgumentList.Add($"-p:Configuration={SolutionLoader.EscapeProperty(configuration.Name)}");
                start.ArgumentList.Add($"-p:Platform={SolutionLoader.EscapeProperty(configuration.Platform)}");
            }
            using var process = Process.Start(start);
            if (process is null)
                return null;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            try
            {
                var output = await process.StandardOutput.ReadToEndAsync(token);
                await process.WaitForExitAsync(token);
                var json = output.IndexOf('{');
                return process.ExitCode == 0 && json >= 0 ? JsonDocument.Parse(output.AsMemory(json)) : null;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                throw;
            }
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException
                                          or JsonException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not evaluate {0}: {1}", projectPath, error.Message);
            return null;
        }
    }

    // -getProperty and -getItem came with MSBuild 17.8: those of Visual Studio 2017 and 2019 have none.
    private static bool CanGetProperties(string build)
    {
        try
        {
            var version = FileVersionInfo.GetVersionInfo(build);
            return version.FileMajorPart > 17 || version.FileMajorPart == 17 && version.FileMinorPart >= 8;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    // The metadata of an item an older MSBuild is asked for: what is read of the items of a C++ project.
    private static readonly string[] ItemMetadata =
        ["FullPath", "AdditionalIncludeDirectories", "LanguageStandard", "LanguageStandard_C", "CppLanguageStandard", "CLanguageStandard"];

    // The same evaluation by an MSBuild without -getProperty: a target, added to the project
    // from outside, writes the values to a file, of which the same JSON is made.
    private static async Task<JsonDocument?> EvaluateByTargetAsync(string build, string projectPath, string solutionPath,
        BuildConfiguration? configuration, string properties, string? items, CancellationToken token)
    {
        var names = properties.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var types = (items ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var work = Path.Combine(Path.GetTempPath(), $"myide-eval-{Guid.NewGuid():N}");
        var (targets, written) = (work + ".targets", work + ".txt");
        // A ";" would part a line in two, so it is written as "|", which no path has.
        var lines = new StringBuilder();
        foreach (var name in names)
            lines.Append($"      <_MyIdeLine Include=\"P%09{name}%09$({name}.Replace(';','|'))\" />\n");
        foreach (var type in types)
        {
            var values = string.Join("%09", ItemMetadata.Select(data => $"$([System.String]::Copy('%({type}.{data})').Replace(';','|'))"));
            lines.Append($"      <_MyIdeLine Include=\"I%09{type}%09{values}\" />\n");
        }
        try
        {
            await File.WriteAllTextAsync(targets, $"""
                <Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
                  <Target Name="MyIdeEvaluate">
                    <ItemGroup>
                {lines}    </ItemGroup>
                    <WriteLinesToFile File="$(MyIdeEvaluateOutput)" Lines="@(_MyIdeLine)" Overwrite="true" Encoding="UTF-8" />
                  </Target>
                </Project>
                """, token);
            var start = new ProcessStartInfo(build)
            {
                WorkingDirectory = Path.GetDirectoryName(projectPath)!, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true
            };
            ProjectBuild.LeaveDeveloperPrompt(start);
            var solutionDirectory = Path.GetDirectoryName(solutionPath)!.TrimEnd('\\', '/') + "\\";
            string[] arguments =
            [
                projectPath, "-nologo", "-v:q", "-t:MyIdeEvaluate", $"-p:CustomAfterMicrosoftCommonTargets={targets}",
                $"-p:MyIdeEvaluateOutput={written}",
                $"-p:SolutionDir={SolutionLoader.EscapeProperty(solutionDirectory)}",
                $"-p:SolutionPath={SolutionLoader.EscapeProperty(solutionPath)}"
            ];
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            if (configuration is not null)
            {
                start.ArgumentList.Add($"-p:Configuration={SolutionLoader.EscapeProperty(configuration.Name)}");
                start.ArgumentList.Add($"-p:Platform={SolutionLoader.EscapeProperty(configuration.Platform)}");
            }
            using var process = Process.Start(start);
            if (process is null)
                return null;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            try
            {
                await process.StandardOutput.ReadToEndAsync(token);
                await process.WaitForExitAsync(token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                throw;
            }
            if (process.ExitCode != 0 || !File.Exists(written))
                return null;
            var values = new Dictionary<string, string>();
            var found = types.ToDictionary(type => type, _ => new List<Dictionary<string, string>>());
            foreach (var line in await File.ReadAllLinesAsync(written, token))
            {
                var parts = line.Split('\t');
                if (parts[0] == "P" && parts.Length >= 3)
                    values[parts[1]] = parts[2].Replace('|', ';');
                else if (parts[0] == "I" && parts.Length >= 2 + ItemMetadata.Length && found.TryGetValue(parts[1], out var list))
                    list.Add(ItemMetadata.Select((data, index) => (data, Value: parts[2 + index].Replace('|', ';')))
                        .ToDictionary(pair => pair.data, pair => pair.Value));
            }
            return JsonSerializer.SerializeToDocument(new { Properties = values, Items = found });
        }
        finally
        {
            foreach (var file in (string[])[targets, written])
            {
                try { File.Delete(file); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    // The file a build of the project makes.
    public static async Task<string?> TargetPathAsync(string projectPath, string solutionPath, BuildConfiguration? configuration,
        CancellationToken token)
    {
        using var evaluation = await EvaluateAsync(projectPath, solutionPath, configuration, "TargetPath", null, token);
        return evaluation is not null && evaluation.RootElement.TryGetProperty("Properties", out var properties) &&
               properties.TryGetProperty("TargetPath", out var path) && path.GetString() is { Length: > 0 } target ? target : null;
    }
}
