using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace MyIDE;

// MyIDE among the programs Windows offers for a .sln file ("연결 프로그램"): a file type of its own
// under the classes of the user, named by the .sln extension as one that opens it. Which program
// opens a .sln by default stays the choice of the user: Windows lets no program set that itself.
internal static class SolutionAssociation
{
    private const string Classes = @"Software\Classes\";
    private const string ProgId = "MyIDE.Solution";
    private const string Application = @"Applications\MyIDE.exe";

    private static string Command => $"\"{Environment.ProcessPath}\" \"%1\"";

    // Registered, and for this MyIDE: one that was moved since is not.
    public static bool IsOn
    {
        get
        {
            try
            {
                using var command = Registry.CurrentUser.OpenSubKey(Classes + ProgId + @"\shell\open\command");
                using var extension = Registry.CurrentUser.OpenSubKey(Classes + @".sln\OpenWithProgids");
                return command?.GetValue(null) is string text && text.Equals(Command, StringComparison.OrdinalIgnoreCase) &&
                    extension?.GetValue(ProgId) is not null;
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
            {
                return false;
            }
        }
    }

    public static void Set(bool on)
    {
        if (on)
        {
            using (var type = Registry.CurrentUser.CreateSubKey(Classes + ProgId))
                type.SetValue(null, "MyIDE Solution");
            using (var icon = Registry.CurrentUser.CreateSubKey(Classes + ProgId + @"\DefaultIcon"))
                icon.SetValue(null, $"\"{Environment.ProcessPath}\",0");
            using (var command = Registry.CurrentUser.CreateSubKey(Classes + ProgId + @"\shell\open\command"))
                command.SetValue(null, Command);
            using (var extension = Registry.CurrentUser.CreateSubKey(Classes + @".sln\OpenWithProgids"))
                extension.SetValue(ProgId, "");
            // By the name of the program too, which is how "다른 앱 선택" lists it.
            using (var application = Registry.CurrentUser.CreateSubKey(Classes + Application))
                application.SetValue("FriendlyAppName", "MyIDE");
            using (var command = Registry.CurrentUser.CreateSubKey(Classes + Application + @"\shell\open\command"))
                command.SetValue(null, Command);
            using (var types = Registry.CurrentUser.CreateSubKey(Classes + Application + @"\SupportedTypes"))
                types.SetValue(".sln", "");
        }
        else
        {
            Registry.CurrentUser.DeleteSubKeyTree(Classes + ProgId, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(Classes + Application, throwOnMissingSubKey: false);
            // Only the name of MyIDE: the other programs of the extension stay.
            using var extension = Registry.CurrentUser.OpenSubKey(Classes + @".sln\OpenWithProgids", writable: true);
            extension?.DeleteValue(ProgId, throwOnMissingValue: false);
        }
        // The shell reads the file types anew.
        const int associationChanged = 0x08000000;
        SHChangeNotify(associationChanged, 0, IntPtr.Zero, IntPtr.Zero);
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr first, IntPtr second);
}
