using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyIDE;

// Which debugger F5 starts. Auto: by the project, native for C++ and else by the runtime the
// program is built for. There is no mixed-mode debugger yet: Mixed debugs the managed code.
[JsonConverter(typeof(JsonStringEnumConverter<DebuggerType>))]
internal enum DebuggerType { Auto, NativeOnly, ManagedFramework, MixedFramework, ManagedCore, MixedCore }

// How a project is started: the program (for one that builds no program of its own, the program
// that loads it), its arguments, directory and environment, and the debugger. Name: what the
// list of the "디버그" page calls this set of settings.
internal sealed record DebugSettings(string Executable, string Arguments, string WorkingDirectory,
    List<KeyValuePair<string, string>> Environment, DebuggerType Debugger = DebuggerType.Auto, string Name = "")
{
    public static DebugSettings Empty => new("", "", "", []);

    [JsonIgnore]
    public bool IsEmpty => this is { Executable.Length: 0, Arguments.Length: 0, WorkingDirectory.Length: 0, Environment.Count: 0,
        Debugger: DebuggerType.Auto };
}

// The sets of debug settings of a project for a configuration, and the one that is used (Active).
internal sealed record DebugProfiles(List<DebugSettings> Items, int Active)
{
    public const string DefaultName = "Default";

    // A single set, as there was before there were several.
    public static DebugProfiles Of(DebugSettings? only) => new([(only ?? DebugSettings.Empty) with { Name = DefaultName }], 0);

    [JsonIgnore]
    public DebugSettings Current => Items[Math.Clamp(Active, 0, Items.Count - 1)];

    // Whether it is a single set that was not renamed: written as before, for older versions to read.
    [JsonIgnore]
    public bool IsSingle => Items.Count == 1 && Items[0].Name == DefaultName;

    [JsonIgnore]
    public bool IsEmpty => IsSingle && Items[0].IsEmpty;

    // What was read, made usable: at least one set, every set with what it needs and a name of its own.
    public DebugProfiles Normalized()
    {
        var items = new List<DebugSettings>();
        foreach (var item in (Items ?? []).Where(item => item is not null))
        {
            var name = string.IsNullOrWhiteSpace(item.Name) ? DefaultName : item.Name.Trim();
            var unique = name;
            for (var number = 2; items.Exists(other => StringComparer.OrdinalIgnoreCase.Equals(other.Name, unique)); number++)
                unique = $"{name} {number}";
            items.Add(new DebugSettings(item.Executable ?? "", item.Arguments ?? "", item.WorkingDirectory ?? "",
                item.Environment ?? [], item.Debugger, unique));
        }
        if (items.Count == 0)
            items.Add(DebugSettings.Empty with { Name = DefaultName });
        return new DebugProfiles(items, Math.Clamp(Active, 0, items.Count - 1));
    }
}

// The "디버그" page of a project, for each configuration of the solution ("Debug|Any CPU"): kept
// beside the project file in .myide\debug_settings.json, under the name of the file, so it goes
// with the project. A configuration has its sets of settings as {"Active": n, "Items": [...]},
// or, as before there were several, the one set itself.
internal static class ProjectDebugSettings
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string KeyOf(BuildConfiguration? configuration) =>
        configuration is null ? "" : $"{configuration.Name}|{configuration.Platform}";

    private static string FileOf(string projectPath) =>
        Path.Combine(Path.GetDirectoryName(projectPath)!, ".myide", "debug_settings.json");

    // By project file and configuration, each as it is written.
    private static Dictionary<string, Dictionary<string, JsonElement>> ReadAll(string file)
    {
        try
        {
            if (File.Exists(file) &&
                JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(File.ReadAllText(file)) is { } read)
                return new Dictionary<string, Dictionary<string, JsonElement>>(read, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new Dictionary<string, Dictionary<string, JsonElement>>(StringComparer.OrdinalIgnoreCase);
    }

    public static Dictionary<string, DebugProfiles> Read(string projectPath)
    {
        var result = new Dictionary<string, DebugProfiles>(StringComparer.OrdinalIgnoreCase);
        if (!ReadAll(FileOf(projectPath)).TryGetValue(Path.GetFileName(projectPath), out var own) || own is null)
            return result;
        foreach (var (key, value) in own)
        {
            try
            {
                if (value.ValueKind != JsonValueKind.Object)
                    continue;
                var profiles = value.TryGetProperty(nameof(DebugProfiles.Items), out var items) && items.ValueKind == JsonValueKind.Array
                    ? value.Deserialize<DebugProfiles>() : DebugProfiles.Of(value.Deserialize<DebugSettings>());
                if (profiles is not null)
                    result[key] = profiles.Normalized();
            }
            catch (JsonException)
            {
                // What cannot be read is as if it were not written.
            }
        }
        return result;
    }

    // Writes the settings of the project; the other projects of the directory keep theirs.
    public static bool Save(string projectPath, IReadOnlyDictionary<string, DebugProfiles> settings)
    {
        try
        {
            var file = FileOf(projectPath);
            var all = ReadAll(file);
            if (settings.Count == 0)
            {
                if (!all.Remove(Path.GetFileName(projectPath)))
                    return true;
            }
            else
                all[Path.GetFileName(projectPath)] = settings.ToDictionary(pair => pair.Key, pair => pair.Value.IsSingle
                    ? JsonSerializer.SerializeToElement(pair.Value.Items[0] with { Name = "" }, Options)
                    : JsonSerializer.SerializeToElement(pair.Value, Options));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(all, Options));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

// The startup project of a solution: .myide\startup_project.json. Settings: the debug settings
// written there before they were kept for each configuration beside the project; they stand for
// every configuration until the project's are saved.
internal sealed record StartupProject(Guid? Project, Dictionary<Guid, DebugSettings> Settings)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static string FileOf(string solutionPath) =>
        Path.Combine(Path.GetDirectoryName(solutionPath)!, ".myide", "startup_project.json");

    public static StartupProject Read(string solutionPath)
    {
        try
        {
            var file = FileOf(solutionPath);
            if (File.Exists(file) && JsonSerializer.Deserialize<StartupProject>(File.ReadAllText(file)) is { } read)
                return read with { Settings = read.Settings ?? [] };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new StartupProject(null, []);
    }

    public bool Save(string solutionPath)
    {
        try
        {
            var file = FileOf(solutionPath);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, JsonSerializer.Serialize(this, Options));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
