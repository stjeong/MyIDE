using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MyIDE;

internal sealed record AppSettings(bool OpenLastSolutionOnStartup = false, bool DarkTheme = true,
    Dictionary<string, string>? DarkColors = null, Dictionary<string, string>? LightColors = null,
    int TabSize = 4, bool InsertSpaces = true, bool ShowProjectProblems = true, bool ShowErrorProblems = true, bool ShowWarningProblems = true, bool UseMsBuildServer = false, bool TrackActiveItem = true,
    // "확장": whether the scripts of a style sheet (msxsl:script) may run when XmlCodeGenerator transforms.
    bool AllowXsltScripts = false,
    // "Light", "Dark", or "Default" (also when absent): DeskInfo's "다크 테마" decides, and DarkTheme holds what it last said.
    string? ThemeMode = null,
    // What Find in Files searched for, the latest first.
    List<string>? FindHistory = null)
{
    public static AppSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not load settings: {0}", error.Message);
        }
        return new();
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
