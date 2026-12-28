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
    private readonly Dictionary<string, (TextBox TabSize, RadioButton InsertSpaces, CheckBox WordWrap, CheckBox WrapGlyphs)> languageRows = [];

    // colors: the user's own syntax colors of the theme that is in use, by Theme.SyntaxColors key.
    public SettingsWindow(bool openLastSolution, bool dark, IReadOnlyDictionary<string, string>? colors,
        IReadOnlyDictionary<string, LanguageSettings> languages, int paddingLeft, int paddingRight)
    {
        this.dark = dark;
        InitializeComponent();
        foreach (var name in EditorLanguages.Names)
            LanguagePages.Items.Add(CreateLanguagePage(name, languages.GetValueOrDefault(name) ?? EditorLanguages.Default(name)));
        LanguagePages.SelectedIndex = 0;
        PaddingLeftBox.Text = Math.Clamp(paddingLeft, 0, EditorLanguages.MaxPadding).ToString();
        PaddingRightBox.Text = Math.Clamp(paddingRight, 0, EditorLanguages.MaxPadding).ToString();
        AutoOpenLastSolution.IsChecked = openLastSolution;
        RunAtStartupOption.IsChecked = RunAtStartup.IsOn;
        SolutionAssociationOption.IsChecked = SolutionAssociation.IsOn;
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

    // One of NewFileEncoding.Names.
    public string NewFileEncoding
    {
        get => NewFileEncodingPicker.SelectedItem as string ?? MyIDE.NewFileEncoding.Default;
        init
        {
            NewFileEncodingPicker.ItemsSource = MyIDE.NewFileEncoding.Names;
            NewFileEncodingPicker.SelectedItem = MyIDE.NewFileEncoding.Known(value);
        }
    }

    // "Quiet", "Minimal", "Normal", "Detailed" or "Diagnostic".
    public string BuildVerbosity
    {
        get => BuildVerbosityPicker.SelectedItem as string ?? "Minimal";
        init
        {
            BuildVerbosityPicker.ItemsSource = ProjectBuild.Verbosities;
            BuildVerbosityPicker.SelectedItem = ProjectBuild.Verbosities.FirstOrDefault(
                name => name.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? "Minimal";
        }
    }

    public bool UseMsBuildServer
    {
        get => MsBuildServerOption.IsChecked == true;
        init => MsBuildServerOption.IsChecked = value;
    }

    // -1 when what is typed is not a usable padding.
    private static int PaddingOf(TextBox box) =>
        int.TryParse(box.Text.Trim(), out var size) && size is >= 0 and <= EditorLanguages.MaxPadding ? size : -1;

    public int PaddingLeft => PaddingOf(PaddingLeftBox);
    public int PaddingRight => PaddingOf(PaddingRightBox);

    // Zero when what is typed is not a usable size.
    private static int TabSizeOf(TextBox box) =>
        int.TryParse(box.Text.Trim(), out var size) && size is >= 1 and <= EditorLanguages.MaxTabSize ? size : 0;

    public Dictionary<string, LanguageSettings> Languages => languageRows.ToDictionary(row => row.Key,
        row => new LanguageSettings(TabSizeOf(row.Value.TabSize), row.Value.InsertSpaces.IsChecked == true, row.Value.WordWrap.IsChecked == true,
            // Kept only with word wrap on: turned on later, the glyphs are on with it again.
            row.Value.WordWrap.IsChecked == true ? row.Value.WrapGlyphs.IsChecked == true : null));

    // One tab of "편집": the tab settings and the word wrap of a language.
    private TabItem CreateLanguagePage(string name, LanguageSettings settings)
    {
        var size = new TextBox { Width = 60, Padding = new Thickness(4), MaxLength = 2, Text = settings.TabSize.ToString() };
        System.Windows.Automation.AutomationProperties.SetName(size, name + " Tab size");
        var sizeRow = new StackPanel { Orientation = Orientation.Horizontal };
        sizeRow.Children.Add(new TextBlock { Text = "Tab size:", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        sizeRow.Children.Add(size);
        var spaces = new RadioButton { Content = "Insert spaces", GroupName = "Tabs " + name, Margin = new Thickness(0, 10, 0, 0), IsChecked = settings.InsertSpaces };
        var tabs = new RadioButton { Content = "Keep tabs", GroupName = "Tabs " + name, Margin = new Thickness(0, 6, 0, 0), IsChecked = !settings.InsertSpaces };
        var wrap = new CheckBox { Content = "Word wrap", Margin = new Thickness(0, 14, 0, 0), IsChecked = settings.WordWrap,
            ToolTip = "편집 창의 너비를 넘는 줄을 다음 줄로 넘겨 보여 줍니다. 비교(diff) 창에는 적용하지 않습니다." };
        var glyphs = new CheckBox { Content = "Show visual glyphs for word wrap", Margin = new Thickness(20, 8, 0, 0),
            IsChecked = settings.ShowsWrapGlyphs, IsEnabled = settings.WordWrap,
            ToolTip = "다음 줄로 넘긴 줄의 오른쪽 끝에 넘겼다는 표시(↵)를 그립니다." };
        wrap.Checked += (_, _) => (glyphs.IsEnabled, glyphs.IsChecked) = (true, true);
        wrap.Unchecked += (_, _) => (glyphs.IsEnabled, glyphs.IsChecked) = (false, false);
        foreach (var control in new Control[] { spaces, tabs, wrap, glyphs })
            control.SetResourceReference(ForegroundProperty, "BrushEDF0F6");

        var inGroup = new StackPanel();
        foreach (var element in new UIElement[] { sizeRow, spaces, tabs })
            inGroup.Children.Add(element);
        var group = new GroupBox { Header = "Tabs", Padding = new Thickness(10, 8, 10, 8), Content = inGroup };
        group.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        group.SetResourceReference(BorderBrushProperty, "BrushControlBorder");

        var page = new StackPanel();
        page.Children.Add(group);
        page.Children.Add(wrap);
        page.Children.Add(glyphs);
        if (name == EditorLanguages.PlainText)
        {
            var note = new TextBlock { Text = "다른 탭에 없는 형식의 파일에는 모두 이 설정을 씁니다.", Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap };
            note.SetResourceReference(TextBlock.ForegroundProperty, "BrushB8C0CF");
            page.Children.Add(note);
        }
        languageRows.Add(name, (size, spaces, wrap, glyphs));
        return new TabItem { Header = name, Content = page };
    }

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
        if (EditorLanguages.Names.FirstOrDefault(name => TabSizeOf(languageRows[name].TabSize) == 0) is { } language)
        {
            Pages.SelectedItem = EditPage;
            LanguagePages.SelectedIndex = EditorLanguages.Names.ToList().IndexOf(language);
            MessageBox.Show(this, $"{language}의 Tab size는 1에서 {EditorLanguages.MaxTabSize} 사이의 숫자로 입력하세요.", "설정",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            var box = languageRows[language].TabSize;
            Dispatcher.BeginInvoke(() => { box.Focus(); box.SelectAll(); }, System.Windows.Threading.DispatcherPriority.Input);
            return;
        }
        if (new[] { PaddingLeftBox, PaddingRightBox }.FirstOrDefault(box => PaddingOf(box) < 0) is { } padding)
        {
            Pages.SelectedItem = EditPage;
            MessageBox.Show(this, $"여백은 0에서 {EditorLanguages.MaxPadding} 사이의 숫자로 입력하세요.", "설정",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            Dispatcher.BeginInvoke(() => { padding.Focus(); padding.SelectAll(); }, System.Windows.Threading.DispatcherPriority.Input);
            return;
        }
        var wrong = Theme.SyntaxColors.FirstOrDefault(item => Theme.ParseColor(colorBoxes[item.Key].Text) is null);
        if (wrong is not null)
        {
            Pages.SelectedItem = ColorPage;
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
        if (SolutionAssociationOption.IsChecked == true != SolutionAssociation.IsOn)
        {
            try
            {
                SolutionAssociation.Set(SolutionAssociationOption.IsChecked == true);
                if (SolutionAssociationOption.IsChecked == true)
                    MessageBox.Show(this, ".sln 파일의 연결 프로그램 목록에 MyIDE를 등록했습니다.\n\n" +
                        "MyIDE로 항상 열려면 파일 탐색기에서 .sln 파일을 오른쪽 클릭해 \"연결 프로그램 > 다른 앱 선택\"에서 MyIDE를 고르고 \"항상\"을 누르세요.",
                        "MyIDE", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
            {
                MessageBox.Show(this, $".sln 연결 프로그램 등록을 바꿀 수 없습니다: {error.Message}", "MyIDE", MessageBoxButton.OK, MessageBoxImage.Warning);
                SolutionAssociationOption.IsChecked = SolutionAssociation.IsOn;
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
