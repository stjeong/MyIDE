using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace MyIDE;

// "보기 > 테마": Light and Dark are fixed; "기본" follows the "다크 테마" setting of DeskInfo, which tells of it through
// two registered window messages (see MainForm.ThemeMessages.cs of DeskInfo).
public partial class MainWindow
{
    private const string LightMode = "Light", DarkMode = "Dark", DefaultMode = "Default";

    // Asks for the setting: wParam is the window to answer. Answered with WM_USER_SET_CURRENT_THEME.
    private static readonly uint WM_USER_GET_CURRENT_THEME = RegisterWindowMessage("sysnet.DeskInfo.GetCurrentTheme");

    // The setting, also broadcast when it changes: wParam is 1 for the dark theme and 0 for the light one.
    private static readonly uint WM_USER_SET_CURRENT_THEME = RegisterWindowMessage("sysnet.DeskInfo.SetCurrentTheme");

    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    private string ThemeMode => settings.ThemeMode is LightMode or DarkMode ? settings.ThemeMode : DefaultMode;

    private void ShowThemeChoice()
    {
        LightThemeMenu.IsChecked = ThemeMode == LightMode;
        DarkThemeMenu.IsChecked = ThemeMode == DarkMode;
        DefaultThemeMenu.IsChecked = ThemeMode == DefaultMode;
    }

    private void FollowDeskInfoTheme()
    {
        var handle = new WindowInteropHelper(this).Handle;
        HwndSource.FromHwnd(handle)?.AddHook(ThemeMessage);
        Closed += (_, _) => RemoveFromDeskInfo();
        AskDeskInfoTheme();
    }

    private void AskDeskInfoTheme()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle != IntPtr.Zero && WM_USER_GET_CURRENT_THEME != 0)
            PostMessage(HWND_BROADCAST, WM_USER_GET_CURRENT_THEME, handle, IntPtr.Zero);
    }

    private IntPtr ThemeMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (WM_USER_SET_CURRENT_THEME == 0 || (uint)message != WM_USER_SET_CURRENT_THEME)
            return IntPtr.Zero;
        handled = true;
        // The message comes with the window of DeskInfo, which is where this program is listed.
        if (lParam != IntPtr.Zero)
        {
            deskInfoWindow = lParam;
            AddToDeskInfo();
        }
        var dark = wParam != IntPtr.Zero;
        if (ThemeMode == DefaultMode && dark != settings.DarkTheme)
        {
            settings = settings with { DarkTheme = dark };
            ApplyTheme();
            SaveTheme();
        }
        return IntPtr.Zero;
    }

    private void ChooseTheme(object sender, RoutedEventArgs e)
    {
        var mode = (string)((MenuItem)sender).Tag;
        settings = settings with
        {
            ThemeMode = mode,
            DarkTheme = mode == DefaultMode ? settings.DarkTheme : mode == DarkMode
        };
        ShowThemeChoice();
        ApplyTheme();
        SaveTheme();
        if (mode == DefaultMode)
            AskDeskInfoTheme();
    }

    // DeskInfo lists the programs that say they run (CMD_ADD_PROGRAM) until they say they ended (CMD_DEL_PROGRAM):
    // WM_COPYDATA with the command in dwData and UTF-8 JSON as the data (see MainForm.CopyData.cs of DeskInfo).
    private const int CMD_ADD_PROGRAM = 1, CMD_DEL_PROGRAM = 2;
    private const uint WM_COPYDATA = 0x004A, SMTO_ABORTIFHUNG = 0x0002;

    // The window of DeskInfo, as its last theme message gave it.
    private IntPtr deskInfoWindow;

    // The window of DeskInfo that listed this program; another one (DeskInfo started again) has to be told anew.
    private IntPtr listedInDeskInfo;

    private void AddToDeskInfo()
    {
        if (listedInDeskInfo == deskInfoWindow)
            return;
        if (SendToDeskInfo(CMD_ADD_PROGRAM, $"{{\"name\":\"MyIDE\",\"pid\":{Environment.ProcessId}}}"))
            listedInDeskInfo = deskInfoWindow;
    }

    private void RemoveFromDeskInfo()
    {
        if (listedInDeskInfo == IntPtr.Zero || listedInDeskInfo != deskInfoWindow)
            return;
        SendToDeskInfo(CMD_DEL_PROGRAM, $"{{\"pid\":{Environment.ProcessId}}}");
        listedInDeskInfo = IntPtr.Zero;
    }

    private bool SendToDeskInfo(int command, string json)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        var text = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, text, bytes.Length);
            var data = new COPYDATASTRUCT { dwData = command, cbData = bytes.Length, lpData = text };
            // With a timeout, so that a DeskInfo that hangs does not hang this window.
            var sent = SendMessageTimeout(deskInfoWindow, WM_COPYDATA, new WindowInteropHelper(this).Handle, ref data,
                SMTO_ABORTIFHUNG, 2000, out var result);
            if (sent == IntPtr.Zero || result == IntPtr.Zero)
                System.Diagnostics.Trace.TraceWarning("DeskInfo did not take command {0}.", command);
            return sent != IntPtr.Zero && result != IntPtr.Zero;
        }
        finally
        {
            Marshal.FreeHGlobal(text);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public IntPtr dwData;
        public int cbData;
        public IntPtr lpData;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr wParam, ref COPYDATASTRUCT lParam,
        uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string name);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
