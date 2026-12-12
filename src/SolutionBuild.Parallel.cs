using System.IO;
using System.Text.RegularExpressions;

namespace MyIDE;

// Builds the projects of a solution one process each, as many at a time as their dependencies
// allow, with the output of each marked by its number as Visual Studio does: "3>…".
internal static partial class SolutionBuild
{
    // The projects the last build of the solution could not build; null when it did not come to
    // building them, as when the packages could not be restored or it was stopped.
    private static volatile HashSet<Guid>? LastFailures;

    // Whether the last build of the solution failed only in projects other than this one, which
    // then is built, with all it needs, and can be run.
    public static bool BuiltDespiteFailures(Guid project) => LastFailures is { Count: > 0 } failed && !failed.Contains(project);

    public static void ForgetFailures() => LastFailures = null;

    private sealed record Unit(Guid Id, string Name, string Path)
    {
        public HashSet<Guid> Needs { get; } = [];
    }

    [GeneratedRegex(@"<ProjectReference\s[^>]*?Include\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectReference();

    [GeneratedRegex(@"^\s*(\{[0-9A-Fa-f-]+\})\s*=\s*(\{[0-9A-Fa-f-]+\})\s*$")]
    private static partial Regex DependencyLine();

    // The projects with what each needs built first; null, with the reason, when that cannot be
    // told for certain. Then the solution is better left to one build of the whole.
    private static async Task<(List<Unit>? Units, string? Reason)> PlanAsync(SolutionStructure solution, string solutionPath,
        IReadOnlySet<Guid> excluded, CancellationToken token)
    {
        var units = solution.Projects.Where(node => node.SourceProject is not null)
            .Select(node => new Unit(node.SourceProject!.Id, node.Name, Path.GetFullPath(node.SourceProject.Path)))
            .GroupBy(unit => unit.Id).Select(group => group.First()).ToList();
        // A solution with a C++ project is left to MSBuild as a whole, which builds it side by side itself.
        if (units.Count(unit => !excluded.Contains(unit.Id)) < 2 || units.Any(unit => NativeProject.Is(unit.Path)))
            return (null, null);
        var byPath = new Dictionary<string, Unit>(StringComparer.OrdinalIgnoreCase);
        foreach (var unit in units)
            byPath.TryAdd(unit.Path, unit);
        var byId = units.ToDictionary(unit => unit.Id);

        foreach (var unit in units)
        {
            if (excluded.Contains(unit.Id) || !File.Exists(unit.Path))
                continue;
            var text = await File.ReadAllTextAsync(unit.Path, token);
            foreach (Match reference in ProjectReference().Matches(text))
            {
                var include = Uri.UnescapeDataString(System.Net.WebUtility.HtmlDecode(reference.Groups[1].Value));
                if (include.Contains("$(") || include.Contains('*') || include.Contains('@') || include.Contains(';'))
                    return (null, $"{unit.Name}: 프로젝트 참조 경로를 확정할 수 없습니다 ({include})");
                string target;
                try
                {
                    target = Path.GetFullPath(include, Path.GetDirectoryName(unit.Path)!);
                }
                catch (Exception error) when (error is ArgumentException or NotSupportedException)
                {
                    return (null, $"{unit.Name}: 프로젝트 참조 경로를 읽을 수 없습니다 ({include})");
                }
                if (!byPath.TryGetValue(target, out var needed))
                    return (null, $"{unit.Name}: 솔루션에 없는 프로젝트를 참조합니다 ({include})");
                if (needed != unit)
                    unit.Needs.Add(needed.Id);
            }
        }

        // The build order the solution itself asks for: ProjectSection(ProjectDependencies).
        Unit? current = null;
        var inSection = false;
        foreach (var line in await File.ReadAllLinesAsync(solutionPath, token))
        {
            var entry = line.Trim();
            if (SolutionLoader.ProjectLine().Match(line) is { Success: true } project)
                current = Guid.TryParse(project.Groups["id"].Value, out var id) ? byId.GetValueOrDefault(id) : null;
            else if (entry == "EndProject")
                current = null;
            else if (entry.StartsWith("ProjectSection(ProjectDependencies)", StringComparison.Ordinal))
                inSection = true;
            else if (entry == "EndProjectSection")
                inSection = false;
            else if (inSection && current is not null && DependencyLine().Match(line) is { Success: true } pair &&
                     Guid.TryParse(pair.Groups[1].Value, out var needed) && byId.ContainsKey(needed) && needed != current.Id)
                current.Needs.Add(needed);
        }

        // A cycle leaves projects that can never start.
        var done = new HashSet<Guid>();
        while (units.Where(unit => !done.Contains(unit.Id) && unit.Needs.IsSubsetOf(done)).ToList() is { Count: > 0 } ready)
            done.UnionWith(ready.Select(unit => unit.Id));
        if (done.Count != units.Count)
            return (null, "프로젝트 의존성이 서로 맞물려 있습니다.");

        // An excluded project is not built, and nothing waits for it: what refers to it uses what it left.
        units.RemoveAll(unit => excluded.Contains(unit.Id));
        foreach (var unit in units)
            unit.Needs.ExceptWith(excluded);
        return (units, null);
    }

    private static async Task<int> RunParallelAsync(List<Unit> units, SolutionStructure solution, string solutionPath,
        BuildConfiguration? configuration, IReadOnlySet<Guid> excluded, Action<string> log, CancellationToken token,
        Action<int, int>? progress, bool force)
    {
        LastFailures = null;
        progress?.Invoke(0, units.Count);
        BuildConfiguration? Own(Unit unit) => configuration is null ? null : solution.GetProjectConfiguration(unit.Id, configuration);

        // What each project is built from, as it is now, against what it was when last built.
        var state = ReadBuildState(solutionPath);
        var prints = new System.Collections.Concurrent.ConcurrentDictionary<Guid, string>();
        await Task.Run(() => Parallel.ForEach(units, new ParallelOptions { CancellationToken = token },
            unit => prints[unit.Id] = Fingerprint(unit, Own(unit), solutionPath)), token);
        bool Unchanged(Unit unit) => !force && state.TryGetValue(StateKey(unit, Own(unit)), out var built) &&
            built.Fingerprint == prints[unit.Id] && built.Outputs.All(File.Exists);

        // Once for all: projects restoring side by side would write the same files.
        var tools = await SolutionLoader.FindVisualStudioToolsAsync(token);
        if (!units.All(Unchanged))
        {
            var restorePath = await WithoutProjectsAsync(solutionPath, excluded, token);
            int restored;
            try
            {
                restored = await ProjectBuild.RunCommandAsync(ProjectAction.Build, restorePath, solutionPath, configuration,
                    useMsBuild: true, tools, log, token, target: "Restore", restore: false);
            }
            finally
            {
                if (restorePath != solutionPath)
                    File.Delete(restorePath);
            }
            if (restored != 0)
                return restored;
        }

        // As many projects at a time as the machine has logical processors.
        var limit = Math.Max(Environment.ProcessorCount, 1);
        var succeeded = new HashSet<Guid>();
        var failed = new HashSet<Guid>();
        var waiting = units.ToList();
        var running = new Dictionary<Task<int>, Unit>();
        // The projects this build did build, and what each said it made.
        var rebuilt = new HashSet<Guid>();
        var outputs = new Dictionary<Guid, List<string>>();
        int number = 0, skipped = 0, current = 0;
        while (waiting.Count > 0 || running.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            foreach (var unit in waiting.ToArray())
            {
                if (unit.Needs.Overlaps(failed))
                {
                    // What it needs did not build, so it cannot either.
                    waiting.Remove(unit);
                    failed.Add(unit.Id);
                    skipped++;
                    log($"------ Skipped Build: Project: {unit.Name} (필요한 프로젝트의 빌드 실패) ------");
                    progress?.Invoke(succeeded.Count + failed.Count, units.Count);
                }
                else if (!unit.Needs.IsSubsetOf(succeeded))
                    continue;
                else if (!unit.Needs.Overlaps(rebuilt) && Unchanged(unit))
                {
                    // Built before, and neither it nor what it needs has changed since.
                    waiting.Remove(unit);
                    succeeded.Add(unit.Id);
                    current++;
                    log($"------ Up-to-date: Project: {unit.Name} ------");
                    progress?.Invoke(succeeded.Count + failed.Count, units.Count);
                }
                else if (running.Count < limit)
                {
                    waiting.Remove(unit);
                    rebuilt.Add(unit.Id);
                    outputs[unit.Id] = [];
                    running[BuildAsync(unit, ++number, outputs[unit.Id])] = unit;
                }
            }
            if (running.Count == 0)
                continue;

            var finished = await Task.WhenAny(running.Keys);
            var built = running[finished];
            running.Remove(finished);
            var passed = await finished == 0;
            (passed ? succeeded : failed).Add(built.Id);
            // Remembered as it was when the build began; a failure is built again whatever happens.
            if (passed)
            {
                lock (outputs[built.Id])
                    state[StateKey(built, Own(built))] = new BuiltProject(prints[built.Id], [.. outputs[built.Id].Distinct(StringComparer.OrdinalIgnoreCase)]);
            }
            else
                state.Remove(StateKey(built, Own(built)));
            SaveBuildState(solutionPath, state);
            progress?.Invoke(succeeded.Count + failed.Count, units.Count);
        }
        var broken = failed.Count - skipped;
        log($"========== Build: {succeeded.Count - current} succeeded, {broken} failed, {current} up-to-date, {skipped} skipped ==========");
        // A project that could not be built because of one it needs is among the failed too.
        LastFailures = failed;
        return failed.Count == 0 ? 0 : 1;

        async Task<int> BuildAsync(Unit unit, int order, List<string> made)
        {
            void Tagged(string line)
            {
                log($"{order}>{line}");
                if (OutputOf(line) is { } output)
                {
                    lock (made)
                        made.Add(output);
                }
            }

            var own = Own(unit);
            var shown = own is null ? "" :
                $", Configuration: {own.Name} {(own.Platform.Equals("AnyCPU", StringComparison.OrdinalIgnoreCase) ? "Any CPU" : own.Platform)}";
            Tagged($"------ Build started: Project: {unit.Name}{shown} ------");
            try
            {
                var (runtime, projectTools) = await SolutionLoader.GetProjectRuntimeAsync(unit.Path, solutionPath, own, token);
                if (runtime == ProjectRuntime.Unsupported)
                {
                    Tagged("이 형식의 프로젝트는 빌드하지 않고 건너뜁니다.");
                    return 0;
                }
                // What it references is built already, by this same build.
                var result = await ProjectBuild.RunCommandAsync(ProjectAction.Build, unit.Path, solutionPath, own,
                    runtime == ProjectRuntime.DotNetFramework, projectTools, Tagged, token, restore: false,
                    extra: ["-p:BuildProjectReferences=false"]);
                // The error list takes the projects that failed from this line.
                if (result != 0)
                    Tagged($"------ Build FAILED: Project: {unit.Name} ------");
                return result;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                Tagged(error.Message);
                Tagged($"------ Build FAILED: Project: {unit.Name} ------");
                return 1;
            }
        }
    }
}
