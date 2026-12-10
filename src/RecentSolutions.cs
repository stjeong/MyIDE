using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MyIDE;

internal sealed class RecentSolutions
{
    private const int Limit = 25;
    private readonly string storagePath;
    private readonly List<string> paths;

    public RecentSolutions(string storagePath)
    {
        this.storagePath = storagePath;
        paths = Read(storagePath);
    }

    public IReadOnlyList<string> Paths => paths;

    public bool Record(string path)
    {
        paths.RemoveAll(existing => StringComparer.OrdinalIgnoreCase.Equals(existing, path));
        paths.Insert(0, path);
        if (paths.Count > Limit)
            paths.RemoveAt(Limit);

        var temporaryPath = $"{storagePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(storagePath)!);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(paths));
            File.Move(temporaryPath, storagePath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save recent solutions: {0}", error.Message);
            try { File.Delete(temporaryPath); }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning("Could not remove temporary history file: {0}", cleanupError.Message);
            }
            return false;
        }
    }

    private static List<string> Read(string storagePath)
    {
        try
        {
            if (File.Exists(storagePath) &&
                JsonSerializer.Deserialize<string[]>(File.ReadAllText(storagePath)) is { } saved)
            {
                return saved.Where(path => !string.IsNullOrWhiteSpace(path) &&
                                           Path.IsPathFullyQualified(path) &&
                                           // A solution file, or the directory of a folder project.
                                           (Path.GetExtension(path).Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                                            Directory.Exists(path)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(Limit)
                    .ToList();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read recent solutions: {0}", error.Message);
        }
        return [];
    }
}
