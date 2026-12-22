using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace MyIDE;

// The places that use a declaration, by file. It opens above the count that was clicked and goes
// when anything else is clicked; the button at its top right keeps it, as a window of its own.
internal sealed class ReferencesPopup : Window
{
    private readonly List<(TextBlock Arrow, Panel Rows)> groups = [];
    private readonly Button dock;
    private readonly string name;
    private bool docked, leaving;
    // "_test 파일 제외" as it was left, for the next popup of this run of the program.
    private static bool testsExcluded;

    // testFilter: of a Go project, where a box at the bottom takes the *_test.go files out of the list.
    public ReferencesPopup(Window owner, string name, IReadOnlyList<FindResult> results, FontFamily codeFont,
        Func<FindResult, Task> open, bool testFilter = false)
    {
        this.name = name;
        Owner = owner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Height;
        Width = 640;
        MaxHeight = 360;
        MinHeight = 60;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 12.5;
        UseLayoutRounding = true;
        Title = $"{name} · references";
        SetResourceReference(BackgroundProperty, "Brush252C39");
        SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        SourceInitialized += (_, _) => Theme.ApplyTitleBar(this);
        DpiChanged += (_, _) => InvalidateMeasure();

        var list = new StackPanel { Margin = new Thickness(6, 4, 6, 4) };
        var tests = new List<UIElement>();
        foreach (var file in results.GroupBy(result => result.Path, StringComparer.OrdinalIgnoreCase))
        {
            var rows = new StackPanel();
            var arrow = new TextBlock { Text = "▾", Width = 14, Opacity = 0.7 };
            var title = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
            var shown = file.First().Group;
            var cut = shown.LastIndexOfAny(['\\', '/']) + 1;
            title.Inlines.Add(new Run(shown[..cut]));
            title.Inlines.Add(new Run(shown[cut..]) { FontWeight = FontWeights.SemiBold });
            title.Inlines.Add(new Run($" ({file.Count()})"));
            var header = new DockPanel { Background = Brushes.Transparent, Margin = new Thickness(0, 2, 0, 2), ToolTip = file.Key };
            header.Children.Add(arrow);
            header.Children.Add(title);
            header.MouseLeftButtonUp += (_, _) => Show(arrow, rows, rows.Visibility != Visibility.Visible);
            groups.Add((arrow, rows));
            foreach (var result in file)
            {
                var text = new TextBlock { FontFamily = codeFont, TextTrimming = TextTrimming.CharacterEllipsis };
                text.Inlines.Add(new Run($"{result.Line} : ") { Foreground = Brush("Brush9EAEC2") });
                text.Inlines.Add(new Run(result.Before));
                var hit = new Run(result.Hit) { Foreground = Brushes.White, Background = Brush("Brush5AA9E6") };
                text.Inlines.Add(hit);
                text.Inlines.Add(new Run(result.After));
                var row = new Border
                {
                    Child = text, Padding = new Thickness(20, 1, 4, 1), Background = Brushes.Transparent,
                    Cursor = Cursors.Hand, ToolTip = $"{file.Key} ({result.Position})"
                };
                row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "Brush373F50");
                row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
                row.MouseLeftButtonUp += async (_, _) => await open(result);
                rows.Children.Add(row);
            }
            var whole = new StackPanel { Children = { header, rows } };
            if (testFilter && file.Key.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase))
                tests.Add(whole);
            list.Children.Add(whole);
        }
        if (results.Count == 0)
            list.Children.Add(new TextBlock { Text = $"\"{name}\"을(를) 사용하는 곳이 없습니다.", Margin = new Thickness(4), Opacity = 0.8 });

        // Two windows, the front one smaller: a popup that becomes a window.
        dock = new Button
        {
            Width = 22, Height = 20, Padding = new Thickness(0), Margin = new Thickness(0, 4, 6, 0), ToolTip = "Dock Popup",
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Focusable = false,
            Content = new Path
            {
                Data = Geometry.Parse("M0.5,2.5 H9.5 V10.5 H0.5 Z M0.5,4.5 H9.5 M3.5,2.5 V0.5 H12.5 V7.5 H9.5"),
                StrokeThickness = 1, Width = 13, Height = 11, SnapsToDevicePixels = true
            }
        };
        ((Path)dock.Content).SetResourceReference(Shape.StrokeProperty, "BrushB8C0CF");
        System.Windows.Automation.AutomationProperties.SetName(dock, "Dock Popup");
        dock.Click += (_, _) => Dock();

        var collapse = new TextBlock { Text = "Collapse All", Cursor = Cursors.Hand, Margin = new Thickness(10, 2, 10, 6) };
        collapse.SetResourceReference(TextBlock.ForegroundProperty, "Brush5AA9E6");
        collapse.MouseLeftButtonUp += (_, _) =>
        {
            var expand = groups.All(group => group.Rows.Visibility != Visibility.Visible);
            foreach (var (arrow, rows) in groups)
                Show(arrow, rows, expand);
            collapse.Text = expand ? "Collapse All" : "Expand All";
        };
        FrameworkElement bottom = collapse;
        if (testFilter)
        {
            var files = list.Children.Count;
            var none = new TextBlock { Text = "_test 파일을 빼면 사용하는 곳이 없습니다.", Margin = new Thickness(4), Opacity = 0.8, Visibility = Visibility.Collapsed };
            list.Children.Add(none);
            var exclude = new CheckBox
            {
                Content = "_test 파일 제외", IsChecked = testsExcluded, Margin = new Thickness(6, 2, 10, 6), Focusable = false,
                VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "*_test.go 파일을 목록에서 뺍니다."
            };
            exclude.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
            void Apply()
            {
                testsExcluded = exclude.IsChecked == true;
                foreach (var group in tests)
                    group.Visibility = testsExcluded ? Visibility.Collapsed : Visibility.Visible;
                none.Visibility = testsExcluded && files > 0 && tests.Count == files ? Visibility.Visible : Visibility.Collapsed;
            }
            exclude.Click += (_, _) => Apply();
            Apply();
            bottom = new StackPanel { Orientation = Orientation.Horizontal, Children = { collapse, exclude } };
        }
        DockPanel.SetDock(bottom, System.Windows.Controls.Dock.Bottom);
        var scroll = new ScrollViewer
        {
            Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 0, 30, 0)
        };
        var border = new Border { BorderThickness = new Thickness(1), Child = new Grid { Children = { new DockPanel { Children = { bottom, scroll } }, dock } } };
        border.SetResourceReference(Border.BorderBrushProperty, "Brush373F50");
        Content = border;

        Deactivated += (_, _) =>
        {
            if (!docked && !leaving)
                Close();
        };
        Closing += (_, _) => leaving = true;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    private Brush Brush(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;

    private static void Show(TextBlock arrow, Panel rows, bool visible)
    {
        rows.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        arrow.Text = visible ? "▾" : "▸";
    }

    // screen: in pixels, where the count that was clicked begins. The popup stands above it, or
    // below when there is no room above.
    public void ShowAt(Point screen)
    {
        var source = PresentationSource.FromVisual(Owner);
        var at = source?.CompositionTarget.TransformFromDevice.Transform(screen) ?? screen;
        Left = at.X;
        Top = at.Y;
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            Top = at.Y - ActualHeight - 4 >= area.Top ? at.Y - ActualHeight - 4 : at.Y + 22;
            Left = Math.Max(area.Left, Math.Min(at.X, area.Right - ActualWidth));
        };
        Show();
        Activate();
    }

    // Stays from now on, with a frame to move and size it by.
    private void Dock()
    {
        docked = true;
        dock.Visibility = Visibility.Collapsed;
        var height = ActualHeight;
        SizeToContent = SizeToContent.Manual;
        MaxHeight = double.PositiveInfinity;
        WindowStyle = WindowStyle.ToolWindow;
        ResizeMode = ResizeMode.CanResize;
        Height = Math.Max(height + 40, 200);
        ((ScrollViewer)((DockPanel)((Grid)((Border)Content).Child).Children[0]).Children[1]).Margin = new Thickness(0);
    }
}
