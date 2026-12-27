using System.IO;
using System.Text.RegularExpressions;

namespace MyIDE;

internal static partial class SolutionBuild
{
    [GeneratedRegex(@"\{[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\}")]
    private static partial Regex BracedId();

    // solution: given, a build runs its projects side by side where their dependencies allow.
    // excluded: the projects left out, as the unloaded ones are.
    // progress: told how many projects are done and how many there are, when they are built one by one.
    internal static async Task<int> RunAsync(ProjectAction action, string solutionPath,
        BuildConfiguration? configuration, Action<string> log, CancellationToken token, SolutionStructure? solution = null,
        IReadOnlySet<Guid>? excluded = null, Action<int, int>? progress = null)
    {
        excluded ??= new HashSet<Guid>();
        if (solution is not null && excluded.Count > 0)
        {
            var names = solution.Projects.Where(node => node.SolutionEntryId is { } id && excluded.Contains(id))
                .Select(node => node.Name);
            log($"Unloaded 프로젝트 제외: {string.Join(", ", names)}");
        }
        if (action == ProjectAction.Restore)
        {
            // As a build of the solution restores them, before it builds.
            var tools = await SolutionLoader.FindVisualStudioToolsAsync(token);
            var restorePath = await WithoutProjectsAsync(solutionPath, excluded, token);
            try
            {
                return await ProjectBuild.RunCommandAsync(ProjectAction.Build, restorePath, solutionPath, configuration,
                    useMsBuild: true, tools, log, token, target: "Restore", restore: false);
            }
            finally
            {
                if (restorePath != solutionPath)
                    File.Delete(restorePath);
            }
        }
        if (solution is not null && action is ProjectAction.Build or ProjectAction.Rebuild)
        {
            // Those the Configuration Manager has "Build" unchecked for, under this configuration.
            var skipped = configuration is null ? [] : solution.Projects
                .Where(node => node.SourceProject is { } source && !excluded.Contains(source.Id) && !solution.Builds(source.Id, configuration))
                .ToList();
            if (skipped.Count > 0)
                log($"Configuration Manager에서 Build 해제된 프로젝트 제외: {string.Join(", ", skipped.Select(node => node.Name).Distinct())}");
            var left = excluded.Concat(skipped.Select(node => node.SourceProject!.Id)).ToHashSet();
            var (units, reason) = await PlanAsync(solution, solutionPath, left, token);
            if (units is not null)
            {
                if (action == ProjectAction.Rebuild && await RunWholeAsync(ProjectAction.Clean, solutionPath, configuration, excluded, log, token) is not 0 and var cleaned)
                    return cleaned;
                return await RunParallelAsync(units, solution, solutionPath, configuration, excluded, log, token, progress,
                    force: action == ProjectAction.Rebuild);
            }
            if (reason is not null)
                log($"프로젝트별 병렬 빌드를 할 수 없어 솔루션 단위로 빌드합니다. {reason}");
            return await RunWholeCheckedAsync(action, solution, solutionPath, configuration, excluded, left, log, token);
        }
        return await RunWholeAsync(action, solutionPath, configuration, excluded, log, token);
    }

    // A build of the solution as a whole, as one with a C++ project is built, left out altogether
    // when every project was built before and nothing it is built from has changed since: starting
    // MSBuild to be told so takes longer than looking at the files. left: the projects not built.
    private static async Task<int> RunWholeCheckedAsync(ProjectAction action, SolutionStructure solution, string solutionPath,
        BuildConfiguration? configuration, IReadOnlySet<Guid> excluded, IReadOnlySet<Guid> left, Action<string> log, CancellationToken token)
    {
        BuildConfiguration? Own(Unit unit) => configuration is null ? null : solution.GetProjectConfiguration(unit.Id, configuration);
        var units = solution.Projects.Where(node => node.SourceProject is { } source && !left.Contains(source.Id))
            .Select(node => new Unit(node.SourceProject!.Id, node.Name, Path.GetFullPath(node.SourceProject.Path)))
            .GroupBy(unit => unit.Id).Select(group => group.First()).ToList();
        var state = ReadBuildState(solutionPath);
        var prints = new System.Collections.Concurrent.ConcurrentDictionary<Guid, string>();
        await Task.Run(() => Parallel.ForEach(units, new ParallelOptions { CancellationToken = token },
            unit => prints[unit.Id] = Fingerprint(unit, Own(unit), solutionPath)), token);
        // Without a file it is known to have made, nothing tells that a Clean has not taken it all away.
        if (action == ProjectAction.Build && units.Count > 0 && units.All(unit =>
                state.TryGetValue(StateKey(unit, Own(unit)), out var built) && built.Fingerprint == prints[unit.Id] &&
                built.Outputs.Length > 0 && built.Outputs.All(File.Exists)))
        {
            foreach (var unit in units)
                log($"------ Up-to-date: Project: {unit.Name} ------");
            log($"========== Build: 0 succeeded, 0 failed, {units.Count} up-to-date, 0 skipped ==========");
            return 0;
        }

        var outputs = new List<string>();
        void Logged(string line)
        {
            log(line);
            if (OutputOf(line) is { } output)
            {
                lock (outputs)
                    outputs.Add(output);
            }
        }
        var result = await RunWholeAsync(action, solutionPath, configuration, excluded, Logged, token);
        // Remembered as the projects were when the build began; after a failure they are built again.
        string[] made;
        lock (outputs)
            made = [.. outputs.Distinct(StringComparer.OrdinalIgnoreCase)];
        foreach (var unit in units)
        {
            if (result == 0)
                state[StateKey(unit, Own(unit))] = new BuiltProject(prints[unit.Id], made);
            else
                state.Remove(StateKey(unit, Own(unit)));
        }
        SaveBuildState(solutionPath, state);
        return result;
    }

    private static async Task<int> RunWholeAsync(ProjectAction action, string solutionPath,
        BuildConfiguration? configuration, IReadOnlySet<Guid> excluded, Action<string> log, CancellationToken token)
    {
        var tools = await SolutionLoader.FindVisualStudioToolsAsync(token);
        var source = solutionPath;
        var buildPath = solutionPath;
        try
        {
            source = buildPath = await WithoutProjectsAsync(solutionPath, excluded, token);
            if (configuration is not null)
                buildPath = await IncludeAllProjectsAsync(source, configuration, token);

            return await ProjectBuild.RunActionsAsync(action, buildPath, solutionPath, configuration,
                useMsBuild: true, tools, log, token);
        }
        finally
        {
            if (buildPath != solutionPath)
                File.Delete(buildPath);
            if (source != solutionPath && source != buildPath)
                File.Delete(source);
        }
    }

    // A copy of the solution beside it that does not have the excluded projects; the solution itself
    // when none is excluded.
    private static async Task<string> WithoutProjectsAsync(string solutionPath, IReadOnlySet<Guid> excluded,
        CancellationToken token)
    {
        if (excluded.Count == 0)
            return solutionPath;

        var kept = new List<string>();
        var skipping = false;
        foreach (var line in await File.ReadAllLinesAsync(solutionPath, token))
        {
            if (skipping)
            {
                skipping = line.Trim() != "EndProject";
                continue;
            }
            if (SolutionLoader.ProjectLine().Match(line) is { Success: true } project &&
                Guid.TryParse(project.Groups["id"].Value, out var id) && excluded.Contains(id))
            {
                skipping = true;
                continue;
            }
            // What the rest of the solution says of them: configurations, nesting, build order.
            if (!BracedId().Matches(line).Any(match => excluded.Contains(Guid.Parse(match.Value))))
                kept.Add(line);
        }

        var temporary = Path.Combine(Path.GetDirectoryName(solutionPath)!, $".myide-build-{Guid.NewGuid():N}.sln");
        try
        {
            await File.WriteAllLinesAsync(temporary, kept, token);
            return temporary;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }

    private static async Task<string> IncludeAllProjectsAsync(string solutionPath, BuildConfiguration configuration,
        CancellationToken token)
    {
        var lines = (await File.ReadAllLinesAsync(solutionPath, token)).ToList();
        var ids = lines.Select(line => SolutionLoader.ProjectLine().Match(line))
            .Where(match => match.Success && Guid.TryParse(match.Groups["type"].Value, out var type) &&
                            type != SolutionLoader.SolutionFolderType)
            .Select(match => match.Groups["id"].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var start = lines.FindIndex(line => line.TrimStart()
            .StartsWith("GlobalSection(ProjectConfigurationPlatforms)", StringComparison.Ordinal));
        var end = start < 0 ? -1 : lines.FindIndex(start + 1, line => line.Trim() == "EndGlobalSection");
        if (start >= 0 && end < 0)
            throw new InvalidDataException("솔루션의 프로젝트 구성 섹션이 닫혀 있지 않습니다.");
        for (var i = start + 1; i < end; i++)
        {
            var pair = lines[i].Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length == 2)
                existing.TryAdd(pair[0], pair[1]);
        }

        var selection = $"{configuration.Name}|{configuration.Platform}";
        var missing = new List<string>();
        foreach (var id in ids)
        {
            var key = $"{id}.{selection}";
            // A project the solution names without "Build.0" is one it is told not to build.
            if (existing.ContainsKey(key + ".ActiveCfg"))
                continue;
            missing.Add($"\t\t{key}.ActiveCfg = {selection}");
            if (!existing.ContainsKey(key + ".Build.0"))
                missing.Add($"\t\t{key}.Build.0 = {selection}");
        }
        if (missing.Count == 0)
            return solutionPath;

        if (start < 0)
        {
            end = lines.FindLastIndex(line => line.Trim() == "EndGlobal");
            if (end < 0)
                throw new InvalidDataException("솔루션에서 Global 섹션을 찾을 수 없습니다.");
            missing.Insert(0, "\tGlobalSection(ProjectConfigurationPlatforms) = postSolution");
            missing.Add("\tEndGlobalSection");
        }
        lines.InsertRange(end, missing);

        // Keep relative project paths valid and leave the user's solution configuration as written.
        var temporary = Path.Combine(Path.GetDirectoryName(solutionPath)!, $".myide-build-{Guid.NewGuid():N}.sln");
        try
        {
            await File.WriteAllLinesAsync(temporary, lines, token);
            return temporary;
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}
