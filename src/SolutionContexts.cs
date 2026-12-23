namespace MyIDE;

// What a project is built as under one configuration and platform of the solution, as
// "GlobalSection(ProjectConfigurationPlatforms)" of the .sln says: ".ActiveCfg" names the
// configuration and platform of the project, ".Build.0" is there when the solution builds it,
// ".Deploy.0" when it deploys it.
internal sealed record ProjectContext(string Configuration, string Platform, bool Build, bool Deploy);

internal static class SolutionContexts
{
    private const string Section = "GlobalSection(ProjectConfigurationPlatforms)";
    private static readonly string[] Suffixes = [".ActiveCfg", ".Build.0", ".Deploy.0"];

    // "{GUID}.Debug|x64" of a project under a configuration and platform of the solution.
    public static string Key(Guid project, string configuration, string platform) =>
        $"{project.ToString("B").ToUpperInvariant()}.{configuration}|{platform}";

    // The key a line of the section is about, and which of the three it is; null for any other line.
    private static (string Key, string Suffix, string Value)? Entry(string line)
    {
        var equals = line.IndexOf('=');
        if (equals <= 0)
            return null;
        var name = line[..equals].Trim();
        foreach (var suffix in Suffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return (name[..^suffix.Length], suffix, line[(equals + 1)..].Trim());
        }
        return null;
    }

    public static Dictionary<string, ProjectContext> Read(IReadOnlyList<string> lines)
    {
        var contexts = new Dictionary<string, ProjectContext>(StringComparer.OrdinalIgnoreCase);
        var built = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deployed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inSection = false;
        foreach (var line in lines)
        {
            var text = line.Trim();
            if (!inSection)
            {
                inSection = text.StartsWith(Section, StringComparison.Ordinal);
                continue;
            }
            if (text == "EndGlobalSection")
                break;
            if (Entry(text) is not var (key, suffix, value))
                continue;
            if (suffix == ".Build.0")
                built.Add(key);
            else if (suffix == ".Deploy.0")
                deployed.Add(key);
            else if (BuildConfiguration.Parse(value) is { } active)
                contexts.TryAdd(key, new ProjectContext(active.Name, active.Platform, false, false));
        }
        foreach (var key in contexts.Keys.ToArray())
            contexts[key] = contexts[key] with { Build = built.Contains(key), Deploy = deployed.Contains(key) };
        return contexts;
    }

    // The text of the solution with the lines of the given keys written anew, where they were;
    // those of a key the section did not have yet come at its end. null when the solution has no
    // place for the section.
    public static string? Apply(string text, IReadOnlyDictionary<string, ProjectContext> changes)
    {
        var newline = text.Contains("\r\n") ? "\r\n" : "\n";
        var lines = text.Split(newline).ToList();
        var start = lines.FindIndex(line => line.TrimStart().StartsWith(Section, StringComparison.Ordinal));
        var end = start < 0 ? -1 : lines.FindIndex(start + 1, line => line.Trim() == "EndGlobalSection");
        if (start >= 0 && end < 0)
            return null;
        if (start < 0)
        {
            var global = lines.FindLastIndex(line => line.Trim() == "EndGlobal");
            if (global < 0)
                return null;
            lines.InsertRange(global, ["\t" + Section + " = postSolution", "\tEndGlobalSection"]);
            (start, end) = (global, global + 1);
        }

        var pending = new Dictionary<string, ProjectContext>(changes, StringComparer.OrdinalIgnoreCase);
        var section = new List<string>();
        for (var index = start + 1; index < end; index++)
        {
            if (Entry(lines[index]) is not var (key, _, _) || !changes.ContainsKey(key))
            {
                section.Add(lines[index]);
                continue;
            }
            // The first line of the key gives its place, and the key as the file writes it.
            if (pending.Remove(key, out var context))
                section.AddRange(Lines(key, context));
        }
        foreach (var (key, context) in pending)
            section.AddRange(Lines(key, context));
        lines.RemoveRange(start + 1, end - start - 1);
        lines.InsertRange(start + 1, section);
        return string.Join(newline, lines);

        static IEnumerable<string> Lines(string key, ProjectContext context)
        {
            var value = $"{context.Configuration}|{context.Platform}";
            yield return $"\t\t{key}.ActiveCfg = {value}";
            if (context.Build)
                yield return $"\t\t{key}.Build.0 = {value}";
            if (context.Deploy)
                yield return $"\t\t{key}.Deploy.0 = {value}";
        }
    }
}
