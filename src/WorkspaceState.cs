using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MyIDE;

internal sealed record WorkspaceState(string[] Expanded, string? Selected,
    string? Configuration = null, string? Platform = null)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static WorkspaceState? Read(string solutionPath)
    {
        try
        {
            return ReadFile(StatePath(solutionPath)).GetValueOrDefault(Path.GetFileName(solutionPath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read workspace state: {0}", error.Message);
            return null;
        }
    }

    public bool Save(string solutionPath)
    {
        var path = StatePath(solutionPath);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Dictionary<string, WorkspaceState> states;
            try { states = ReadFile(path); }
            catch (JsonException) { states = new(StringComparer.OrdinalIgnoreCase); }
            states[Path.GetFileName(solutionPath)] = this;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(states, Json));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save workspace state: {0}", error.Message);
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Could not remove temporary workspace state: {0}", cleanup.Message);
            }
            return false;
        }
    }

    private static string StatePath(string solutionPath) =>
        Path.Combine(Path.GetDirectoryName(solutionPath)!, ".myide", "workspace_state.json");

    private static Dictionary<string, WorkspaceState> ReadFile(string path)
    {
        var entries = File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, WorkspaceState>>(File.ReadAllText(path))
            : null;
        var result = new Dictionary<string, WorkspaceState>(StringComparer.OrdinalIgnoreCase);
        if (entries is not null)
        {
            foreach (var (solution, state) in entries)
                result[solution] = state;
        }
        return result;
    }
}
