using System.Diagnostics;
using System.IO;
using System.Text;

namespace MyIDE;

// The log of MyIDE: what went wrong while it ran, with the time, in myide.log beside the settings.
// The errors shown in the status bar go here, the warnings the code traces, and exceptions nobody
// handled. "설정" opens the file.
internal static class AppLog
{
    private static readonly object Writing = new();
    private static string? path;
    private static string? last;

    public static string? FilePath => path;

    public static void Start(string file)
    {
        if (path is not null)
            return;
        path = file;
        Trace.Listeners.Add(new Listener());
        Write("INFO", $"MyIDE {typeof(AppLog).Assembly.GetName().Version} 시작 · {Environment.OSVersion.VersionString}");
    }

    public static void Error(string message, Exception? error = null) =>
        Write("ERROR", error is null ? message : $"{message}{Environment.NewLine}{error}");

    // What the status bar says, when it tells of something that failed.
    public static void Status(string text)
    {
        if (text.Length == 0 || text == last || !LooksLikeError(text))
            return;
        last = text;
        Write("ERROR", text);
    }

    private static readonly string[] Signs =
        ["실패", "수 없습니다", "못했습니다", "못 했습니다", "오류", "없어 ", "거부", "중단했습니다", "error", "failed", "exception", "denied"];

    private static bool LooksLikeError(string text) =>
        Signs.Any(sign => text.Contains(sign, StringComparison.OrdinalIgnoreCase)) &&
        // Counts of a build or a load that went well say "실패 0개" and "오류 0개".
        !System.Text.RegularExpressions.Regex.IsMatch(text, @"(실패|오류|error\(s\)|errors?)\s*:?\s*0(개|\b)", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ||
        System.Text.RegularExpressions.Regex.IsMatch(text, @"(실패|오류)\s*[1-9]\d*개");

    public static void Write(string level, string message)
    {
        if (path is null)
            return;
        try
        {
            lock (Writing)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // Kept to a megabyte: what was before goes to one older file.
                if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024)
                    File.Move(path, Path.ChangeExtension(path, ".old.log"), overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}", new UTF8Encoding(false));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A log that cannot be written must not stop what was being done.
        }
    }

    // Opens the log: in uNote when the Start menu has it, else in Notepad.
    public static void Show()
    {
        if (path is null)
            return;
        if (!File.Exists(path))
            Write("INFO", "로그 파일을 만들었습니다.");
        var editor = FindInStartMenu("uNote") ?? "notepad.exe";
        try
        {
            Process.Start(new ProcessStartInfo(editor) { ArgumentList = { path }, UseShellExecute = false })?.Dispose();
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Process.Start(new ProcessStartInfo("notepad.exe") { ArgumentList = { path }, UseShellExecute = false })?.Dispose();
        }
    }

    // How the Start menu is searched: a folder that may not be read is passed over, and so is a
    // junction. A Korean Windows has one ("프로그램", for "Programs") that refuses to be listed,
    // and a search of all directories stops at it with an exception before it finds anything.
    internal static readonly EnumerationOptions StartMenuSearch = new()
    {
        RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
    };

    // The program a shortcut of that name in the Start menu starts; null when there is none.
    private static string? FindInStartMenu(string name)
    {
        try
        {
            foreach (var folder in new[] { Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu }
                         .Select(Environment.GetFolderPath).Where(Directory.Exists))
            foreach (var shortcut in Directory.EnumerateFiles(folder, "*.lnk", StartMenuSearch)
                         .Where(file => Path.GetFileNameWithoutExtension(file).Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                if (Type.GetTypeFromProgID("WScript.Shell") is not { } type || Activator.CreateInstance(type) is not { } shell)
                    return null;
                dynamic link = ((dynamic)shell).CreateShortcut(shortcut);
                if ((string)link.TargetPath is { Length: > 0 } target && File.Exists(target) &&
                    target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    return target;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException)
        {
            Trace.TraceWarning("Could not look for {0} in the Start menu: {1}", name, error.Message);
        }
        return null;
    }

    private sealed class Listener : TraceListener
    {
        public override void Write(string? message) { }

        public override void WriteLine(string? message) { }

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? format,
            params object?[]? args)
        {
            if (eventType > TraceEventType.Warning || format is null)
                return;
            string text;
            try { text = args is { Length: > 0 } ? string.Format(format, args) : format; }
            catch (FormatException) { text = format; }
            AppLog.Write(eventType == TraceEventType.Warning ? "WARN" : "ERROR", text);
        }

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
        {
            if (eventType <= TraceEventType.Warning && message is not null)
                AppLog.Write(eventType == TraceEventType.Warning ? "WARN" : "ERROR", message);
        }
    }
}
