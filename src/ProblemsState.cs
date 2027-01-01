using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MyIDE;

// The error list as it stood when a solution or folder was left, so that the errors of the last
// build, and their marks in the editors, are there again when it is opened: kept beside the
// solution in .myide\problems.json, under the name of the solution file.
internal sealed record ProblemsState(DateTime Saved, ProblemsState.Entry[] Problems)
{
    internal sealed record Entry(bool IsProject, bool IsWarning, string Code, string Message, string Project, string[] Projects,
        string? File, int Line, int Column);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static ProblemsState? Read(string workspacePath)
    {
        try
        {
            var path = StatePath(workspacePath);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, ProblemsState>>(File.ReadAllText(path))?
                    .FirstOrDefault(entry => entry.Key.Equals(Path.GetFileName(workspacePath), StringComparison.OrdinalIgnoreCase)).Value
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Trace.TraceWarning("Could not read the error list: {0}", error.Message);
            return null;
        }
    }

    public void Save(string workspacePath)
    {
        var temporary = "";
        try
        {
            var path = StatePath(workspacePath);
            temporary = path + $".{Guid.NewGuid():N}.tmp";
            Dictionary<string, ProblemsState>? states = null;
            try
            {
                if (File.Exists(path))
                    states = JsonSerializer.Deserialize<Dictionary<string, ProblemsState>>(File.ReadAllText(path));
            }
            catch (JsonException) { }
            // Nothing to keep and nothing kept before: no file is made for it.
            if (Problems.Length == 0 && states is null)
                return;
            states = new Dictionary<string, ProblemsState>(states ?? [], StringComparer.OrdinalIgnoreCase)
            {
                [Path.GetFileName(workspacePath)] = this
            };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(states, Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Trace.TraceWarning("Could not save the error list: {0}", error.Message);
            try
            {
                if (temporary.Length > 0)
                    File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }

    // A file written after the list was kept has been changed since: what the list says of it
    // may not be so any more.
    public bool StillHolds(Entry entry)
    {
        if (entry.File is null)
            return true;
        try
        {
            return File.Exists(entry.File) && File.GetLastWriteTimeUtc(entry.File) <= Saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string StatePath(string workspacePath) =>
        Path.Combine(Path.GetDirectoryName(workspacePath)!, ".myide", "problems.json");
}
