using System.IO;
using System.Text.Json;

namespace MyIDE;

// How a project that builds no program of its own is started: the program that loads it.
internal sealed record DebugSettings(string Executable, string Arguments, string WorkingDirectory,
    List<KeyValuePair<string, string>> Environment)
{
    public static DebugSettings Empty => new("", "", "", []);
}

// The startup project of a solution and the debug settings of its projects: .myide\startup_project.json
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
