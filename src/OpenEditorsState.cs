using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MyIDE;

// The files that were open in editors when a solution or folder was left, in the order of their
// tabs, with the place of the caret in each and which of them was in front: kept beside the
// solution in .myide\open_editors.json, under the name of the solution file.
internal sealed record OpenEditorsState(OpenEditorsState.Entry[] Files, string? Active)
{
    // Project: the project file the editor applied to the file, for a file that several projects have.
    internal sealed record Entry(string Path, int Caret, string? Project = null);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static OpenEditorsState? Read(string workspacePath)
    {
        try
        {
            var path = StatePath(workspacePath);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, OpenEditorsState>>(File.ReadAllText(path))?
                    .FirstOrDefault(entry => entry.Key.Equals(Path.GetFileName(workspacePath), StringComparison.OrdinalIgnoreCase)).Value
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read the open editors: {0}", error.Message);
            return null;
        }
    }

    public void Save(string workspacePath)
    {
        var path = StatePath(workspacePath);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Dictionary<string, OpenEditorsState>? states = null;
            try
            {
                if (File.Exists(path))
                    states = JsonSerializer.Deserialize<Dictionary<string, OpenEditorsState>>(File.ReadAllText(path));
            }
            catch (JsonException) { }
            states = new Dictionary<string, OpenEditorsState>(states ?? [], StringComparer.OrdinalIgnoreCase)
            {
                [Path.GetFileName(workspacePath)] = this
            };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(states, Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save the open editors: {0}", error.Message);
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string StatePath(string workspacePath) =>
        Path.Combine(Path.GetDirectoryName(workspacePath)!, ".myide", "open_editors.json");
}
