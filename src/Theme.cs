using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MyIDE;

// The two color sets of the application. XAML refers to a color through the resource named after
// its dark value ("Brush151922", or "Color151922" where a Color is needed), and Apply swaps what
// those resources hold. Colors that are drawn from code are exposed as properties instead.
internal static class Theme
{
    private static readonly Entry[] Palette =
    [
        ("151922", "FFFFFF"), // editor and window background
        ("202633", "F3F4F7"), // panel background
        ("252C39", "E6E9EF"), // menu, toolbar and status bar
        ("30394A", "D8DDE6"), // panel and column headers
        ("373F50", "C5CBD6"), // splitters and borders
        ("2B3444", "E4E8EF"), // row under the pointer
        ("36575C", "2F8F86"), // selection
        ("344956", "B9CBD0"), // selection without focus
        ("FFFFFF", "1E2430"), // text on a selection without focus
        ("EDF0F6", "1E2430"), // text
        ("B8C0CF", "5A6475"), // secondary text
        ("B8C6DC", "5A6475"),
        ("9EAEC2", "6B7788"), // line numbers and hints
        ("D6DCE8", "2F3847"), // tag text
        ("4A5568", "CDD3DE"), // tag background
        ("87D7CE", "1B8A7E"), // accent
        ("5AA9E6", "2B7FC4"), // unchanged file badge
        ("F0606A", "D03040"), // changed file badge
        ("F5CF80", "A86A00"), // change letters and progress
        // The start button puts background-colored text on the accent color.
        ("StartText", "151922", "FFFFFF"),
        ("Control", "30394A", "FFFFFF"), // buttons
        ("ControlHover", "3D4860", "DCE6F2"),
        ("ControlPressed", "4A5878", "C6D6EA"),
        ("ControlBorder", "4A5568", "B4BCC9"),
        ("Popup", "252C39", "FFFFFF"), // menus and drop-down lists
        ("Track", "1B202B", "F0F1F4"), // scroll bars
        ("Thumb", "465066", "C1C7D0"),
        ("ThumbHover", "5C6884", "A0A8B4"),
        ("FindMatch", "6A5518", "FFE08A"), // text that matches the search
        ("DiffRemovedRow", "3D1A1F", "FFE3E3"),
        ("DiffRemovedText", "803038", "FFB0B0"),
        ("DiffAddedRow", "1B3A26", "DFF5E3"),
        ("DiffAddedText", "2E6E42", "A5E2AF"),
        ("DiffFillerRow", "232937", "ECEEF2")
    ];

    public static bool IsDark { get; private set; } = true;
    // A color of the code that the user can set, with the label it has in the settings.
    internal sealed record SyntaxColor(string Key, string Label, string Dark, string Light);

    public static readonly SyntaxColor[] SyntaxColors =
    [
        new("Keyword", "예약어", "81B5FF", "0048C4"),
        new("String", "문자열 리터럴", "E7AB89", "A31515"),
        new("Number", "숫자 리터럴", "B5CEA8", "098658"),
        new("Url", "HTTP 주소 문자열", "4FC1FF", "0066CC"),
        new("Comment", "주석", "82A87F", "008000"),
        new("DocTag", "문서 주석의 see 태그", "9AA5B4", "7A7A7A"),
        new("DocCref", "see 태그의 cref 값", "6FD0E8", "1F6F9F"),
        new("AttributeName", "특성(Attribute) 이름", "66D4BF", "007A7A"),
        new("Directive", "전처리기 지시문", "BEA1ED", "7A3E9D"),
        new("Disabled", "비활성 코드", "8D96A5", "808080")
    ];

    public static Brush Keyword { get; private set; } = Brushes.Transparent;
    public static Brush AttributeName { get; private set; } = Brushes.Transparent;
    public static Brush String { get; private set; } = Brushes.Transparent;
    public static Brush Number { get; private set; } = Brushes.Transparent;
    public static Brush Url { get; private set; } = Brushes.Transparent;
    public static Brush Comment { get; private set; } = Brushes.Transparent;
    public static Brush DocTag { get; private set; } = Brushes.Transparent;
    public static Brush DocCref { get; private set; } = Brushes.Transparent;
    public static Brush Directive { get; private set; } = Brushes.Transparent;
    public static Brush Disabled { get; private set; } = Brushes.Transparent;
    public static Brush DiffRemovedRow { get; private set; } = Brushes.Transparent;
    public static Brush DiffRemovedText { get; private set; } = Brushes.Transparent;
    public static Brush DiffAddedRow { get; private set; } = Brushes.Transparent;
    public static Brush DiffAddedText { get; private set; } = Brushes.Transparent;
    public static Brush DiffFillerRow { get; private set; } = Brushes.Transparent;

    // Text that is drawn from code does not follow the resources; its owner has to redraw afterwards.
    // custom: the user's own syntax colors for this theme, by SyntaxColors key.
    public static void Apply(bool dark, IReadOnlyDictionary<string, string>? custom = null)
    {
        IsDark = dark;
        var resources = Application.Current.Resources;
        if (!prepared)
        {
            prepared = true;
            resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/MyIDE;component/Controls.xaml", UriKind.Relative)
            });
            // Every window, including dialogs and detached tabs, gets a title bar that matches.
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
                new RoutedEventHandler((sender, _) => ApplyTitleBar((Window)sender)));
        }
        foreach (var entry in Palette)
        {
            var color = Parse(dark ? entry.Dark : entry.Light);
            resources["Color" + entry.Key] = color;
            resources["Brush" + entry.Key] = Freeze(color);
        }

        Brush Syntax(string key)
        {
            var item = SyntaxColors.First(item => item.Key == key);
            var brush = Freeze(ParseColor(custom?.GetValueOrDefault(key)) ?? DefaultColor(item, dark));
            // Also a resource, for what takes its color from one, such as the links of the editor.
            resources["BrushSyntax" + key] = brush;
            return brush;
        }
        Keyword = Syntax("Keyword");
        AttributeName = Syntax("AttributeName");
        String = Syntax("String");
        Number = Syntax("Number");
        Url = Syntax("Url");
        Comment = Syntax("Comment");
        DocTag = Syntax("DocTag");
        DocCref = Syntax("DocCref");
        Directive = Syntax("Directive");
        Disabled = Syntax("Disabled");
        DiffRemovedRow = (Brush)resources["BrushDiffRemovedRow"];
        DiffRemovedText = (Brush)resources["BrushDiffRemovedText"];
        DiffAddedRow = (Brush)resources["BrushDiffAddedRow"];
        DiffAddedText = (Brush)resources["BrushDiffAddedText"];
        DiffFillerRow = (Brush)resources["BrushDiffFillerRow"];
        foreach (Window window in Application.Current.Windows)
            ApplyTitleBar(window);
    }

    // Windows draws the title bar; all it offers is a dark or a light one.
    public static void ApplyTitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return;
        var enabled = IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref enabled, sizeof(int));
    }

    private const int UseImmersiveDarkMode = 20;
    private static bool prepared;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public static Color DefaultColor(SyntaxColor item, bool dark) => Parse(dark ? item.Dark : item.Light);

    public static string Format(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    // "#RRGGBB" or "RRGGBB"; null for anything else.
    public static Color? ParseColor(string? text)
    {
        var hex = text?.Trim().TrimStart('#');
        return hex is { Length: 6 } && hex.All(Uri.IsHexDigit) ? Parse(hex) : null;
    }

    private static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString("#" + hex);

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    // A palette entry is named after its dark value unless it gives a name of its own.
    private readonly record struct Entry(string Key, string Dark, string Light)
    {
        public static implicit operator Entry((string Dark, string Light) pair) => new(pair.Dark, pair.Dark, pair.Light);
        public static implicit operator Entry((string Key, string Dark, string Light) named) =>
            new(named.Key, named.Dark, named.Light);
    }
}
