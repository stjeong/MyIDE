using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace MyIDE;

public partial class SettingsWindow : Window
{
    private readonly Dictionary<string, TextBox> colorBoxes = [];
    private readonly bool dark;

    // colors: the user's own syntax colors of the theme that is in use, by Theme.SyntaxColors key.
    public SettingsWindow(bool openLastSolution, bool dark, IReadOnlyDictionary<string, string>? colors,
        int tabSize, bool insertSpaces)
    {
        this.dark = dark;
        InitializeComponent();
        TabSizeBox.Text = tabSize.ToString();
        (insertSpaces ? InsertSpacesOption : KeepTabsOption).IsChecked = true;
        AutoOpenLastSolution.IsChecked = openLastSolution;
        RunAtStartupOption.IsChecked = RunAtStartup.IsOn;
        ThemeNote.Text = $"문법에 따른 글자 색입니다. 지금 쓰고 있는 {(dark ? "다크" : "라이트")} 테마에 적용되며, " +
            "다른 테마의 색은 그 테마로 바꾼 뒤 따로 정합니다.";
        foreach (var item in Theme.SyntaxColors)
            ColorRows.Children.Add(CreateRow(item, colors?.GetValueOrDefault(item.Key)));
        DpiChanged += (_, _) => InvalidateMeasure();
    }

    public bool OpenLastSolution => AutoOpenLastSolution.IsChecked == true;

    public bool TrackActiveItem
    {
        get => TrackActiveItemOption.IsChecked == true;
        init => TrackActiveItemOption.IsChecked = value;
    }

    private void ShowLog(object sender, RoutedEventArgs e) => AppLog.Show();

    public bool AllowXsltScripts
    {
        get => XsltScriptsOption.IsChecked == true;
        init => XsltScriptsOption.IsChecked = value;
    }

    public bool UseMsBuildServer
    {
        get => MsBuildServerOption.IsChecked == true;
        init => MsBuildServerOption.IsChecked = value;
    }

    public const int MaxTabSize = 16;

    // Zero when what is typed is not a usable size.
    public int TabSize => int.TryParse(TabSizeBox.Text.Trim(), out var size) && size is >= 1 and <= MaxTabSize ? size : 0;

    public bool InsertSpaces => InsertSpacesOption.IsChecked == true;

    // Only the colors that differ from the theme's own, so a later change of a default still shows.
    public Dictionary<string, string> Colors => Theme.SyntaxColors
        .Select(item => (item.Key, Value: Theme.ParseColor(colorBoxes[item.Key].Text), Default: Theme.DefaultColor(item, dark)))
        .Where(item => item.Value is { } value && value != item.Default)
        .ToDictionary(item => item.Key, item => Theme.Format(item.Value!.Value));

    private UIElement CreateRow(Theme.SyntaxColor item, string? custom)
    {
        var standard = Theme.DefaultColor(item, dark);
        var swatch = new Border { Width = 26, Height = 18, CornerRadius = new CornerRadius(2), BorderThickness = new Thickness(1) };
        swatch.SetResourceReference(Border.BorderBrushProperty, "BrushControlBorder");
        var box = new TextBox
        {
            Width = 84, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(3, 2, 3, 2), FontFamily = new FontFamily("Consolas"),
            MaxLength = 7, ToolTip = "#RRGGBB"
        };
        System.Windows.Automation.AutomationProperties.SetName(box, item.Label + " 색상");
        box.TextChanged += (_, _) =>
            swatch.Background = Theme.ParseColor(box.Text) is { } color ? new SolidColorBrush(color) : null;
        box.Text = Theme.Format(Theme.ParseColor(custom) ?? standard);
        colorBoxes.Add(item.Key, box);

        var choose = new Button { Content = "선택…", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8, 0, 0, 0) };
        choose.Click += (_, _) =>
        {
            if (ChooseColor(Theme.ParseColor(box.Text) ?? standard) is { } chosen)
                box.Text = Theme.Format(chosen);
        };
        var reset = new Button { Content = "기본값", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(6, 0, 0, 0) };
        reset.Click += (_, _) => box.Text = Theme.Format(standard);

        // The last child fills what is left, so the label goes in after the controls on its right.
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
        foreach (var element in new UIElement[] { reset, choose, box, swatch })
        {
            DockPanel.SetDock(element, Dock.Right);
            row.Children.Add(element);
        }
        row.Children.Add(new TextBlock { Text = item.Label, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private void Accept(object sender, RoutedEventArgs e)
    {
        if (TabSize == 0)
        {
            Pages.SelectedIndex = 0;
            MessageBox.Show(this, $"Tab size는 1에서 {MaxTabSize} 사이의 숫자로 입력하세요.", "설정",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            TabSizeBox.Focus();
            TabSizeBox.SelectAll();
            return;
        }
        var wrong = Theme.SyntaxColors.FirstOrDefault(item => Theme.ParseColor(colorBoxes[item.Key].Text) is null);
        if (wrong is not null)
        {
            Pages.SelectedIndex = 1;
            MessageBox.Show(this, $"\"{wrong.Label}\"의 색상 값이 올바르지 않습니다. #RRGGBB 형식으로 입력하세요.", "설정",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            colorBoxes[wrong.Key].Focus();
            return;
        }
        // Kept in the registry and not in the settings, so the box shows what Windows will do.
        if (RunAtStartupOption.IsChecked == true != RunAtStartup.IsOn)
        {
            try
            {
                RunAtStartup.Set(RunAtStartupOption.IsChecked == true);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
            {
                MessageBox.Show(this, $"Run at startup을 바꿀 수 없습니다: {error.Message}", "MyIDE", MessageBoxButton.OK, MessageBoxImage.Warning);
                RunAtStartupOption.IsChecked = RunAtStartup.IsOn;
                return;
            }
        }
        DialogResult = true;
    }

    // The color dialog of Windows; null when it is cancelled.
    private Color? ChooseColor(Color initial)
    {
        var custom = Marshal.AllocHGlobal(16 * sizeof(int));
        try
        {
            for (var index = 0; index < 16; index++)
                Marshal.WriteInt32(custom, index * sizeof(int), 0xFFFFFF);
            var request = new ColorRequest
            {
                Size = Marshal.SizeOf<ColorRequest>(),
                Owner = new WindowInteropHelper(this).Handle,
                Result = initial.R | initial.G << 8 | initial.B << 16,
                CustomColors = custom,
                Flags = 0x1 | 0x2 // start from Result, with the full dialog open
            };
            return ChooseColorW(ref request)
                ? Color.FromRgb((byte)request.Result, (byte)(request.Result >> 8), (byte)(request.Result >> 16))
                : null;
        }
        finally
        {
            Marshal.FreeHGlobal(custom);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorRequest
    {
        public int Size;
        public nint Owner, Instance;
        public int Result;
        public nint CustomColors;
        public int Flags;
        public nint Data, Hook, Template;
    }

    [DllImport("comdlg32.dll")]
    private static extern bool ChooseColorW(ref ColorRequest request);
}
