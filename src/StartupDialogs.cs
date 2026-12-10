using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyIDE;

// The two questions asked when a solution is run and nothing says what to start.
internal static class StartupDialogs
{
    private static Window Create(Window owner, string title, UIElement content)
    {
        var window = new Window
        {
            Title = title, Owner = owner, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = new FontFamily("Segoe UI"), FontSize = 13, UseLayoutRounding = true,
            Content = content
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush202633");
        window.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        return window;
    }

    private static Button Button(string caption) => new()
    {
        Content = caption, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0)
    };

    private static StackPanel Buttons(params Button[] buttons)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0)
        };
        foreach (var button in buttons)
            panel.Children.Add(button);
        return panel;
    }

    // No project of the solution builds a program: which one is the startup project then. null: cancelled.
    public static ExplorerNode? ChooseProject(Window owner, IReadOnlyList<ExplorerNode> projects)
    {
        ExplorerNode? chosen = null;
        var picker = new ComboBox { ItemsSource = projects, DisplayMemberPath = nameof(ExplorerNode.Name), MinWidth = 320, SelectedIndex = 0 };
        System.Windows.Automation.AutomationProperties.SetName(picker, "Startup 프로젝트");
        var ok = Button("확인");
        var cancel = Button("취소");
        ok.IsDefault = true;
        cancel.IsCancel = true;
        var window = Create(owner, "Startup Project", new StackPanel
        {
            Margin = new Thickness(16),
            Children =
            {
                new TextBlock { Text = "실행 가능한 프로젝트가 없습니다.", TextWrapping = TextWrapping.Wrap },
                new TextBlock
                {
                    Text = "Startup 프로젝트로 사용할 프로젝트를 선택하세요.", Margin = new Thickness(0, 6, 0, 10), Opacity = 0.8
                },
                picker, Buttons(ok, cancel)
            }
        });
        ok.Click += (_, _) =>
        {
            chosen = picker.SelectedItem as ExplorerNode;
            window.Close();
        };
        window.Loaded += (_, _) => picker.Focus();
        window.ShowDialog();
        return chosen;
    }

    // What to start for a project that is no program. directory: where the dialogs to browse begin.
    // null: cancelled.
    public static DebugSettings? EditSettings(Window owner, string project, DebugSettings current, string directory)
    {
        DebugSettings? result = null;
        var executable = new TextBox { Text = current.Executable, Padding = new Thickness(4), MinWidth = 380 };
        var arguments = new TextBox
        {
            Text = current.Arguments, Padding = new Thickness(4), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MinLines = 3, MaxLines = 3
        };
        var working = new TextBox { Text = current.WorkingDirectory, Padding = new Thickness(4) };
        System.Windows.Automation.AutomationProperties.SetName(executable, "Executable");
        System.Windows.Automation.AutomationProperties.SetName(arguments, "Command line arguments");
        System.Windows.Automation.AutomationProperties.SetName(working, "Working Directory");
        var browseExecutable = new Button { Content = "Browse…", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 0, 0, 0) };
        var browseWorking = new Button { Content = "Browse…", Padding = new Thickness(8, 3, 8, 3), Margin = new Thickness(6, 0, 0, 0) };
        var rows = new StackPanel();
        var message = new TextBlock { Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        message.SetResourceReference(TextBlock.ForegroundProperty, "BrushF0606A");

        // One empty row is always the last: writing into it gives the next.
        void AddRow(string name, string value)
        {
            var nameBox = new TextBox { Text = name, Padding = new Thickness(4), Width = 170 };
            var valueBox = new TextBox { Text = value, Padding = new Thickness(4), Margin = new Thickness(6, 0, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(nameBox, "Name");
            System.Windows.Automation.AutomationProperties.SetName(valueBox, "Value");
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            DockPanel.SetDock(nameBox, Dock.Left);
            row.Children.Add(nameBox);
            row.Children.Add(valueBox);
            void Changed(object sender, TextChangedEventArgs e)
            {
                if (rows.Children[^1] == row && (nameBox.Text.Length > 0 || valueBox.Text.Length > 0))
                    AddRow("", "");
            }
            nameBox.TextChanged += Changed;
            valueBox.TextChanged += Changed;
            rows.Children.Add(row);
        }
        foreach (var pair in current.Environment)
            AddRow(pair.Key, pair.Value);
        AddRow("", "");

        var grid = new Grid { Margin = new Thickness(16) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        void Place(UIElement element, int row, int column, int span = 1)
        {
            while (grid.RowDefinitions.Count <= row)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            Grid.SetColumnSpan(element, span);
            grid.Children.Add(element);
        }
        static TextBlock Label(string text, bool top = false) => new()
        {
            Text = text, Margin = new Thickness(0, top ? 14 : 10, 12, 0),
            VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Center
        };
        static T Spaced<T>(T element) where T : FrameworkElement
        {
            element.Margin = new Thickness(element.Margin.Left, 10, 0, 0);
            return element;
        }
        Place(new TextBlock
        {
            Text = $"\"{project}\"은(는) 실행 파일을 만들지 않는 프로젝트입니다. 실행할 프로그램을 지정하세요.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left
        }, 0, 0, 3);
        Place(Label("Executable"), 1, 0);
        Place(Spaced(executable), 1, 1);
        Place(Spaced(browseExecutable), 1, 2);
        Place(Label("Command line arguments", top: true), 2, 0);
        Place(Spaced(arguments), 2, 1, 2);
        Place(Label("Working Directory"), 3, 0);
        Place(Spaced(working), 3, 1);
        Place(Spaced(browseWorking), 3, 2);
        Place(Label("Environment variables", top: true), 4, 0);
        Place(Spaced(new ScrollViewer { Content = rows, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }), 4, 1, 2);
        Place(message, 5, 0, 3);
        var ok = Button("확인");
        var cancel = Button("취소");
        cancel.IsCancel = true;
        Place(Buttons(ok, cancel), 6, 0, 3);

        var window = Create(owner, "디버그 설정", grid);
        browseExecutable.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "실행 파일 선택", Filter = "실행 파일 (*.exe)|*.exe|모든 파일 (*.*)|*.*", CheckFileExists = true
            };
            var start = Path.GetDirectoryName(executable.Text.Trim().Trim('"'));
            dialog.InitialDirectory = Directory.Exists(start) ? start : directory;
            if (dialog.ShowDialog(window) == true)
                executable.Text = dialog.FileName;
        };
        browseWorking.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "작업 디렉터리 선택" };
            var start = working.Text.Trim().Trim('"');
            dialog.InitialDirectory = Directory.Exists(start) ? start : directory;
            if (dialog.ShowDialog(window) == true)
                working.Text = dialog.FolderName;
        };
        ok.Click += (_, _) =>
        {
            var path = executable.Text.Trim().Trim('"');
            if (path.Length == 0)
            {
                message.Text = "Executable을 지정하세요.";
                message.Visibility = Visibility.Visible;
                executable.Focus();
                return;
            }
            var variables = new List<KeyValuePair<string, string>>();
            foreach (var row in rows.Children.OfType<DockPanel>())
            {
                var name = ((TextBox)row.Children[0]).Text.Trim();
                if (name.Length > 0)
                    variables.Add(new KeyValuePair<string, string>(name, ((TextBox)row.Children[1]).Text));
            }
            result = new DebugSettings(path, arguments.Text, working.Text.Trim().Trim('"'), variables);
            window.Close();
        };
        window.Loaded += (_, _) => executable.Focus();
        window.ShowDialog();
        return result;
    }
}
