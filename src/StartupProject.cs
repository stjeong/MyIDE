using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyIDE;

// Which debugger F5 starts. Auto: by the project, native for C++ and else by the runtime the
// program is built for. There is no mixed-mode debugger yet: Mixed debugs the managed code.
[JsonConverter(typeof(JsonStringEnumConverter<DebuggerType>))]
internal enum DebuggerType { Auto, NativeOnly, ManagedFramework, MixedFramework, ManagedCore, MixedCore }

// How a project is started: the program (for one that builds no program of its own, the program
// that loads it), its arguments, directory and environment, and the debugger.
internal sealed record DebugSettings(string Executable, string Arguments, string WorkingDirectory,
    List<KeyValuePair<string, string>> Environment, DebuggerType Debugger = DebuggerType.Auto)
{
    public static DebugSettings Empty => new("", "", "", []);

    public bool IsEmpty => this is { Executable.Length: 0, Arguments.Length: 0, WorkingDirectory.Length: 0, Environment.Count: 0,
        Debugger: DebuggerType.Auto };
}

// The "디버그" page of a project, for each configuration of the solution ("Debug|Any CPU"): kept
// beside the project file in .myide\debug_settings.json, under the name of the file, so it goes
// with the project.
internal static class ProjectDebugSettings
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string KeyOf(BuildConfiguration? configuration) =>
        configuration is null ? "" : $"{configuration.Name}|{configuration.Platform}";

    private static string FileOf(string projectPath) =>
        Path.Combine(Path.GetDirectoryName(projectPath)!, ".myide", "debug_settings.json");

    private static Dictionary<string, Dictionary<string, DebugSettings>> ReadAll(string file)
    {
        try
        {
            if (File.Exists(file) &&
                JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, DebugSettings>>>(File.ReadAllText(file)) is { } read)
                return new Dictionary<string, Dictionary<string, DebugSettings>>(read, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new Dictionary<string, Dictionary<string, DebugSettings>>(StringComparer.OrdinalIgnoreCase);
    }

    public static Dictionary<string, DebugSettings> Read(string projectPath)
    {
        var all = ReadAll(FileOf(projectPath));
        return all.TryGetValue(Path.GetFileName(projectPath), out var own) && own is not null
            ? new Dictionary<string, DebugSettings>(own.Where(pair => pair.Value is not null), StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, DebugSettings>(StringComparer.OrdinalIgnoreCase);
    }

    // Writes the settings of the project; the other projects of the directory keep theirs.
    public static bool Save(string projectPath, IReadOnlyDictionary<string, DebugSettings> settings)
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
                all[Path.GetFileName(projectPath)] = new Dictionary<string, DebugSettings>(settings);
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
