using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;

namespace MyIDE;

// Where the window was when a solution or folder was last open in it: .myide\window_placement.json
// beside it, one entry for each solution file of the directory. The place is that of the window when
// not maximized, in the pixels of the work area as the system keeps it.
internal sealed record WindowPlacement(int Left, int Top, int Right, int Bottom, bool Maximized)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static string SettingsPath(string workspacePath) =>
        Path.Combine(Path.GetDirectoryName(workspacePath)!, ".myide", "window_placement.json");

    public static bool Save(string workspacePath, Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var placement = new Native { Length = Marshal.SizeOf<Native>() };
        if (handle == IntPtr.Zero || !GetWindowPlacement(handle, ref placement))
            return false;

        const int ShowMaximized = 3, ShowMinimized = 2, RestoreToMaximized = 2;
        var maximized = placement.ShowCommand == ShowMaximized ||
            placement.ShowCommand == ShowMinimized && (placement.Flags & RestoreToMaximized) != 0;
        var path = SettingsPath(workspacePath);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Dictionary<string, WindowPlacement> all;
            try { all = ReadFile(path); }
            catch (JsonException) { all = new(StringComparer.OrdinalIgnoreCase); }
            all[Path.GetFileName(workspacePath)] = new WindowPlacement(placement.Normal.Left, placement.Normal.Top,
                placement.Normal.Right, placement.Normal.Bottom, maximized);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(all, Json));
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save the window placement: {0}", error.Message);
            try { File.Delete(temporary); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    // Puts the window where it was; false when nothing is saved. A place on a monitor that is no
    // longer there is brought onto one that is by the system.
    public static bool Restore(string workspacePath, Window window)
    {
        WindowPlacement? saved;
        try
        {
            saved = ReadFile(SettingsPath(workspacePath)).GetValueOrDefault(Path.GetFileName(workspacePath));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read the window placement: {0}", error.Message);
            return false;
        }
        var handle = new WindowInteropHelper(window).Handle;
        if (saved is null || handle == IntPtr.Zero || saved.Right - saved.Left < 200 || saved.Bottom - saved.Top < 120)
            return false;

        const int ShowNormal = 1, ShowMaximized = 3;
        var placement = new Native
        {
            Length = Marshal.SizeOf<Native>(),
            ShowCommand = saved.Maximized ? ShowMaximized : ShowNormal,
            Minimum = new Point2 { X = -1, Y = -1 },
            Maximum = new Point2 { X = -1, Y = -1 },
            Normal = new Rectangle { Left = saved.Left, Top = saved.Top, Right = saved.Right, Bottom = saved.Bottom }
        };
        if (!SetWindowPlacement(handle, ref placement))
            return false;
        // Moved to a monitor of another scale, the window is resized for it; the second time it is
        // there already and keeps the size that was saved.
        SetWindowPlacement(handle, ref placement);
        return true;
    }

    private static Dictionary<string, WindowPlacement> ReadFile(string path)
    {
        var result = new Dictionary<string, WindowPlacement>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(path) &&
            JsonSerializer.Deserialize<Dictionary<string, WindowPlacement>>(File.ReadAllText(path)) is { } entries)
        {
            foreach (var (name, placement) in entries)
            {
                if (placement is not null)
                    result[name] = placement;
            }
        }
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point2
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rectangle
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Native
    {
        public int Length, Flags, ShowCommand;
        public Point2 Minimum, Maximum;
        public Rectangle Normal;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowPlacement(IntPtr window, ref Native placement);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPlacement(IntPtr window, ref Native placement);
}
