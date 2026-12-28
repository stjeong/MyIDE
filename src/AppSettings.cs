using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace MyIDE;

internal sealed record AppSettings(bool OpenLastSolutionOnStartup = false, bool DarkTheme = true,
    Dictionary<string, string>? DarkColors = null, Dictionary<string, string>? LightColors = null,
    // What was kept before the editor settings were by language; read only when Languages is absent.
    int TabSize = 4, bool InsertSpaces = true,
    // "편집": tab size, spaces or tabs, and word wrap by language (EditorLanguages.Names).
    Dictionary<string, LanguageSettings>? Languages = null,
    // "편집": the space left and right of the text of an editor, in pixels.
    int EditorPaddingLeft = 6, int EditorPaddingRight = 6,
    bool ShowProjectProblems = true, bool ShowErrorProblems = true, bool ShowWarningProblems = true, bool UseMsBuildServer = false, bool TrackActiveItem = true,
    // "MSBuild 출력 수준": Quiet, Minimal, Normal, Detailed or Diagnostic, as the -verbosity of MSBuild.
    string BuildVerbosity = "Minimal",
    // "새 파일 인코딩": one of NewFileEncoding.Names.
    string NewFileEncoding = MyIDE.NewFileEncoding.Default,
    // "word wrap" of the build output.
    bool WrapBuildOutput = false,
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
