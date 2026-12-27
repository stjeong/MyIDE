using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

    // The look of a page tab: text with a line below the one that is shown.
    private static readonly Lazy<Style> PageTab = new(() => (Style)System.Windows.Markup.XamlReader.Parse("""
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="RadioButton">
            <Setter Property="Foreground" Value="{DynamicResource BrushB8C0CF}"/>
            <Setter Property="FontWeight" Value="SemiBold"/>
            <Setter Property="Template">
                <Setter.Value>
                    <ControlTemplate TargetType="RadioButton">
                        <Border Name="Line" Padding="2,4" Margin="0,0,16,0" BorderThickness="0,0,0,2"
                                BorderBrush="Transparent" Background="Transparent">
                            <ContentPresenter/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter Property="Foreground" Value="{DynamicResource BrushEDF0F6}"/>
                            </Trigger>
                            <Trigger Property="IsChecked" Value="True">
                                <Setter TargetName="Line" Property="BorderBrush" Value="{DynamicResource Brush87D7CE}"/>
                                <Setter Property="Foreground" Value="{DynamicResource BrushEDF0F6}"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Setter.Value>
            </Setter>
        </Style>
        """));

    private static TextBlock Label(string text, bool top = false) => new()
    {
        Text = text, Margin = new Thickness(0, top ? 14 : 10, 12, 0),
        VerticalAlignment = top ? VerticalAlignment.Top : VerticalAlignment.Center
    };

    private static void Place(Grid grid, UIElement element, int row, int column, int span = 1)
    {
        while (grid.RowDefinitions.Count <= row)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(element, row);
        Grid.SetColumn(element, column);
        Grid.SetColumnSpan(element, span);
        grid.Children.Add(element);
    }

    // The "일반" page: the properties of the project file, each with a box or a list.
    // Collect gives the ones that are different now, by name.
    // configuration: the project's own, as Debug|AnyCPU; null when the solution names none.
    private static (Grid Page, Func<Dictionary<string, string>> Collect) GeneralPage(string projectPath,
        IReadOnlyList<ProjectProperty> properties, BuildConfiguration? configuration)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var note = new TextBlock
        {
            Text = projectPath + (configuration is not null
                ? $"\n프로젝트 구성 {configuration.Name}|{configuration.Platform}의 값입니다. 구성마다 지정하는 속성은 이 구성에만 씁니다."
                : ""),
            TextWrapping = TextWrapping.Wrap, Opacity = 0.8
        };
        Place(grid, note, 0, 0, 2);
        var readers = new List<(ProjectProperty Property, Func<string> Read)>();
        var row = 1;
        foreach (var property in properties)
        {
            Place(grid, Label(property.Label), row, 0);
            FrameworkElement editor;
            if (property.Choices is { } choices)
            {
                // "" is shown as what it means.
                var shown = choices.Select(choice => choice.Length == 0 ? "(지정 안 함)" : choice).ToArray();
                var picker = new ComboBox { ItemsSource = shown, SelectedIndex = Math.Max(0, Array.FindIndex(choices,
                    choice => choice.Equals(property.Value, StringComparison.OrdinalIgnoreCase))) };
                readers.Add((property, () => picker.SelectedIndex >= 0 ? choices[picker.SelectedIndex] : property.Value));
                editor = picker;
            }
            else if (property.Toolsets)
            {
                // Those installed on this computer, found anew each time the list opens; the others
                // a project may name say that they are not. Another name can still be written.
                const string Missing = " (not installed)";
                var picker = new ComboBox { IsEditable = true, Text = property.Value };
                if (property.Hint.Length > 0)
                    picker.ToolTip = property.Hint;
                string Read()
                {
                    var text = picker.Text.Trim();
                    return text.EndsWith(Missing.Trim(), StringComparison.Ordinal) ? text[..^Missing.Trim().Length].Trim() : text;
                }
                async void Fill()
                {
                    var installed = await NativeProject.InstalledToolsetsAsync();
                    var current = Read();
                    string Shown(string toolset) =>
                        installed.Contains(toolset, StringComparer.OrdinalIgnoreCase) ? toolset : toolset + Missing;
                    var names = installed.Concat(NativeProject.KnownToolsets).Concat(current.Length > 0 ? [current] : [])
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderByDescending(name => installed.Contains(name, StringComparer.OrdinalIgnoreCase))
                        .ThenByDescending(name => name, StringComparer.OrdinalIgnoreCase).Select(Shown).ToArray();
                    if (picker.ItemsSource is string[] before && before.SequenceEqual(names))
                        return;
                    picker.ItemsSource = names;
                    picker.Text = current.Length > 0 ? Shown(current) : "";
                }
                picker.Loaded += (_, _) => Fill();
                picker.DropDownOpened += (_, _) => Fill();
                readers.Add((property, Read));
                editor = picker;
            }
            else
            {
                var box = new TextBox { Text = property.Value, Padding = new Thickness(4) };
                if (property.Hint.Length > 0)
                    box.ToolTip = property.Hint;
                readers.Add((property, () => box.Text.Trim()));
                editor = box;
            }
            System.Windows.Automation.AutomationProperties.SetName(editor, property.Label);
            editor.Margin = new Thickness(0, 10, 0, 0);
            Place(grid, editor, row++, 1);
        }
        return (grid, () => readers.Where(reader => reader.Read() != reader.Property.Value)
            .ToDictionary(reader => reader.Property.Name, reader => reader.Read()));
    }

    // The "디버그" page: what is started, with which arguments, where and in which environment.
    // needsProgram: the project builds no program, so one is named to start it. Problem says on
    // the page why what is written cannot be used.
    // At its left the sets of settings kept for the configuration: the one chosen there is the one
    // shown, and the one used when the project is started.
    private static (Grid Page, Func<DebugProfiles> Collect, Action Focus, Action<string> Problem) DebugPage(Func<Window> window, string project,
        DebugProfiles current, string directory, bool needsProgram)
    {
        var items = current.Items.ToList();
        var list = new ListBox { MinWidth = 140, MaxWidth = 220 };
        list.SetResourceReference(Control.BackgroundProperty, "Brush151922");
        list.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        list.SetResourceReference(Control.BorderBrushProperty, "BrushControlBorder");
        System.Windows.Automation.AutomationProperties.SetName(list, "Debug settings");
        var host = new Grid { Margin = new Thickness(14, 0, 0, 0) };
        Func<DebugSettings> collect = () => DebugSettings.Empty;
        Action focus = () => { };
        Action<string> problem = _ => { };
        var shown = -1;
        var filling = false;

        // What the boxes show goes back to the set they were filled from.
        void Keep()
        {
            if (shown >= 0 && shown < items.Count)
                items[shown] = collect() with { Name = items[shown].Name };
        }
        void Show(int index)
        {
            shown = index;
            var (form, collectForm, focusForm, problemForm) = DebugForm(window, project, items[index], directory, needsProgram);
            host.Children.Clear();
            host.Children.Add(form);
            (collect, focus, problem) = (collectForm, focusForm, problemForm);
        }
        void Fill(int select)
        {
            filling = true;
            try
            {
                list.ItemsSource = items.Select(item => item.Name).ToList();
                list.SelectedIndex = select;
            }
            finally
            {
                filling = false;
            }
            Show(select);
            list.ScrollIntoView(list.SelectedItem);
        }
        string Unique(string name, int except = -1)
        {
            var unique = name;
            for (var number = 2; items.Where((_, index) => index != except)
                     .Any(item => StringComparer.OrdinalIgnoreCase.Equals(item.Name, unique)); number++)
                unique = $"{name} {number}";
            return unique;
        }
        list.SelectionChanged += (_, _) =>
        {
            if (filling || list.SelectedIndex < 0 || list.SelectedIndex == shown)
                return;
            Keep();
            Show(list.SelectedIndex);
        };

        static Button Small(string glyph, string tip, string name)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12 },
                Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 6, 4, 0), ToolTip = tip
            };
            System.Windows.Automation.AutomationProperties.SetName(button, name);
            return button;
        }
        var add = Small("\uE710", "새 디버그 설정 추가", "Add");
        var copy = Small("\uE8C8", "선택한 디버그 설정 복제", "Duplicate");
        var rename = Small("\uE8AC", "이름 바꾸기 (F2)", "Rename");
        var delete = Small("\uE74D", "선택한 디버그 설정 삭제", "Delete");
        add.Click += (_, _) =>
        {
            if (AskName(window(), "새 디버그 설정", Unique("Profile")) is not { } name)
                return;
            Keep();
            items.Add(DebugSettings.Empty with { Name = Unique(name) });
            Fill(items.Count - 1);
            focus();
        };
        copy.Click += (_, _) =>
        {
            Keep();
            if (AskName(window(), "디버그 설정 복제", Unique(items[shown].Name)) is not { } name)
                return;
            items.Insert(shown + 1, items[shown] with { Name = Unique(name), Environment = [.. items[shown].Environment] });
            Fill(shown + 1);
        };
        void Rename()
        {
            if (AskName(window(), "디버그 설정 이름 바꾸기", items[shown].Name) is not { } name)
                return;
            Keep();
            items[shown] = items[shown] with { Name = Unique(name, shown) };
            Fill(shown);
        }
        rename.Click += (_, _) => Rename();
        delete.Click += (_, _) =>
        {
            // The last one is not taken away: it is emptied.
            if (items.Count == 1)
                items[0] = DebugSettings.Empty with { Name = DebugProfiles.DefaultName };
            else
                items.RemoveAt(shown);
            Fill(Math.Min(shown, items.Count - 1));
        };
        list.KeyDown += (_, e) =>
        {
            if (e.Key == Key.F2)
            {
                e.Handled = true;
                Rename();
            }
        };
        list.MouseDoubleClick += (_, _) => Rename();

        var title = new TextBlock { Text = "디버그 설정 목록", Margin = new Thickness(0, 0, 0, 6) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { add, copy, rename, delete } };
        var side = new DockPanel();
        DockPanel.SetDock(title, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        side.Children.Add(title);
        side.Children.Add(buttons);
        side.Children.Add(list);
        var page = new Grid();
        page.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        page.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(host, 1);
        page.Children.Add(side);
        page.Children.Add(host);
        Fill(Math.Clamp(current.Active, 0, items.Count - 1));

        return (page, () =>
        {
            Keep();
            return new DebugProfiles([.. items], shown);
        }, () => focus(), text => problem(text));
    }

    // A name for a set of debug settings; null when cancelled or left empty.
    private static string? AskName(Window owner, string title, string current)
    {
        string? result = null;
        var box = new TextBox { Text = current, Padding = new Thickness(4), MinWidth = 280 };
        System.Windows.Automation.AutomationProperties.SetName(box, "Name");
        var ok = Button("확인");
        ok.IsDefault = true;
        var cancel = Button("취소");
        cancel.IsCancel = true;
        var window = Create(owner, title, new StackPanel
        {
            Margin = new Thickness(16),
            Children = { new TextBlock { Text = "이름:", Margin = new Thickness(0, 0, 0, 6) }, box, Buttons(ok, cancel) }
        });
        ok.Click += (_, _) =>
        {
            if (box.Text.Trim().Length == 0)
                return;
            result = box.Text.Trim();
            window.Close();
        };
        window.Loaded += (_, _) =>
        {
            box.Focus();
            box.SelectAll();
        };
        window.ShowDialog();
        return result;
    }

    // The boxes of one set of debug settings.
    private static (Grid Page, Func<DebugSettings> Collect, Action Focus, Action<string> Problem) DebugForm(Func<Window> window, string project,
        DebugSettings current, string directory, bool needsProgram)
    {
        var executable = new TextBox { Text = current.Executable, Padding = new Thickness(4) };
        var arguments = new TextBox
        {
            Text = current.Arguments, Padding = new Thickness(4), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top
        };
        // Room for three lines, by a height of the box itself: MinLines and MaxLines size the text
        // inside, which then stands in the middle of a box that is made higher.
        arguments.MinHeight = Math.Ceiling(arguments.FontSize * arguments.FontFamily.LineSpacing * 3) + 12;
        // The debuggers, as they are named in the list.
        (DebuggerType Type, string Name)[] debuggers =
        [
            (DebuggerType.NativeOnly, "Native Only"),
            (DebuggerType.ManagedFramework, "Managed Only (.NET Framework)"),
            (DebuggerType.MixedFramework, "Mixed (.NET Framework)"),
            (DebuggerType.ManagedCore, "Managed Only (.NET Core)"),
            (DebuggerType.MixedCore, "Mixed (.NET Core)"),
            (DebuggerType.Auto, "Auto")
        ];
        var debugger = new ComboBox
        {
            ItemsSource = debuggers.Select(each => each.Name).ToArray(),
            SelectedIndex = Math.Max(0, Array.FindIndex(debuggers, each => each.Type == current.Debugger)),
            HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 260
        };
        debugger.ToolTip = "Mixed는 아직 관리 코드만 디버깅합니다.";
        System.Windows.Automation.AutomationProperties.SetName(debugger, "Debugger Type");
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
            // Takes the variable out; of the empty last row there is nothing to take.
            var delete = new Button
            {
                Content = new TextBlock { Text = "\uE74D", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13 },
                Padding = new Thickness(5, 3, 5, 3), Margin = new Thickness(0, 0, 6, 0), ToolTip = "이 환경 변수 삭제",
                VerticalAlignment = VerticalAlignment.Center
            };
            System.Windows.Automation.AutomationProperties.SetName(delete, "Delete");
            delete.Click += (_, _) =>
            {
                if (rows.Children[^1] == row)
                    (nameBox.Text, valueBox.Text) = ("", "");
                else
                    rows.Children.Remove(row);
            };
            DockPanel.SetDock(delete, Dock.Left);
            row.Children.Add(delete);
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

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        static T Spaced<T>(T element) where T : FrameworkElement
        {
            element.Margin = new Thickness(element.Margin.Left, 10, 0, 0);
            return element;
        }
        Place(grid, new TextBlock
        {
            Text = needsProgram
                ? $"\"{project}\"은(는) 실행 파일을 만들지 않는 프로젝트입니다. 실행할 프로그램을 지정하세요."
                : $"\"{project}\"을(를) 시작하는 방법입니다. Executable을 비워 두면 프로젝트가 빌드한 프로그램을 실행합니다.",
            TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Left
        }, 0, 0, 3);
        Place(grid, Label("Executable"), 1, 0);
        Place(grid, Spaced(executable), 1, 1);
        Place(grid, Spaced(browseExecutable), 1, 2);
        Place(grid, Label("Command line arguments", top: true), 2, 0);
        Place(grid, Spaced(arguments), 2, 1, 2);
        Place(grid, Label("Working Directory"), 3, 0);
        Place(grid, Spaced(working), 3, 1);
        Place(grid, Spaced(browseWorking), 3, 2);
        Place(grid, Label("Debugger Type"), 4, 0);
        Place(grid, Spaced(debugger), 4, 1, 2);
        // The variables can be written as text too, a NAME=value line for each.
        var asText = new Button
        {
            Content = new TextBlock { Text = "\uE8D2", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14 },
            Padding = new Thickness(5, 3, 5, 3), Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = "텍스트로 입력 (한 줄에 이름=값)"
        };
        System.Windows.Automation.AutomationProperties.SetName(asText, "환경 변수를 텍스트로 입력");
        Place(grid, new StackPanel { Children = { Label("Environment variables", top: true), asText } }, 5, 0);
        var variablesView = new ScrollViewer { Content = rows, MaxHeight = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Place(grid, Spaced(variablesView), 5, 1, 2);
        Place(grid, message, 6, 0, 3);
        // When the window is made larger, the arguments and the variables take the height.
        grid.RowDefinitions[2].Height = new GridLength(1, GridUnitType.Star);
        grid.RowDefinitions[5].Height = new GridLength(2, GridUnitType.Star);
        asText.Click += (_, _) =>
        {
            var current = rows.Children.OfType<DockPanel>()
                .Select(row => (Name: ((TextBox)row.Children[1]).Text.Trim(), Value: ((TextBox)row.Children[2]).Text))
                .Where(pair => pair.Name.Length > 0).ToList();
            if (EditVariablesAsText(window(), current) is not { } edited)
                return;
            rows.Children.Clear();
            foreach (var (name, value) in edited)
                AddRow(name, value);
            AddRow("", "");
        };
        grid.Loaded += (_, _) =>
        {
            variablesView.MaxHeight = double.PositiveInfinity;
        };

        browseExecutable.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "실행 파일 선택", Filter = "실행 파일 (*.exe)|*.exe|모든 파일 (*.*)|*.*", CheckFileExists = true
            };
            var start = Path.GetDirectoryName(executable.Text.Trim().Trim('"'));
            dialog.InitialDirectory = Directory.Exists(start) ? start : directory;
            if (dialog.ShowDialog(window()) == true)
                executable.Text = dialog.FileName;
        };
        browseWorking.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "작업 디렉터리 선택" };
            var start = working.Text.Trim().Trim('"');
            dialog.InitialDirectory = Directory.Exists(start) ? start : directory;
            if (dialog.ShowDialog(window()) == true)
                working.Text = dialog.FolderName;
        };
        DebugSettings Collect()
        {
            var path = executable.Text.Trim().Trim('"');
            message.Visibility = Visibility.Collapsed;
            var variables = new List<KeyValuePair<string, string>>();
            foreach (var row in rows.Children.OfType<DockPanel>())
            {
                var name = ((TextBox)row.Children[1]).Text.Trim();
                if (name.Length > 0)
                    variables.Add(new KeyValuePair<string, string>(name, ((TextBox)row.Children[2]).Text));
            }
            return new DebugSettings(path, arguments.Text, working.Text.Trim().Trim('"'), variables,
                debugger.SelectedIndex >= 0 ? debuggers[debugger.SelectedIndex].Type : DebuggerType.Auto);
        }
        void Problem(string text)
        {
            message.Text = text;
            message.Visibility = Visibility.Visible;
        }
        return (grid, Collect, () => executable.Focus(), Problem);
    }

    // The environment variables as text, a NAME=value line for each, to be written or pasted at
    // once. Gives them as they are after "확인", in their order; null when cancelled.
    internal static List<(string Name, string Value)>? EditVariablesAsText(Window owner, IReadOnlyList<(string Name, string Value)> variables)
    {
        List<(string, string)>? result = null;
        var box = new TextBox
        {
            Text = string.Join(Environment.NewLine, variables.Select(pair => $"{pair.Name}={pair.Value}")),
            AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Padding = new Thickness(4),
            FontFamily = new FontFamily("Consolas"), VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        System.Windows.Automation.AutomationProperties.SetName(box, "Environment variables");
        var ok = Button("확인");
        var cancel = Button("취소");
        cancel.IsCancel = true;
        var note = new TextBlock { Text = "한 줄에 하나씩 이름=값 형식으로 입력하세요.", Margin = new Thickness(0, 0, 0, 8), Opacity = 0.8 };
        var buttons = Buttons(ok, cancel);
        var layout = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(note, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(note);
        layout.Children.Add(buttons);
        layout.Children.Add(box);
        var window = Create(owner, "Environment variables", layout);
        window.SizeToContent = SizeToContent.Manual;
        window.ResizeMode = ResizeMode.CanResize;
        window.Width = 560;
        window.Height = 380;
        window.MinWidth = 360;
        window.MinHeight = 220;
        ok.Click += (_, _) =>
        {
            // A line without "=" is a name with no value; a blank line is none.
            result = [];
            foreach (var line in box.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var equal = line.IndexOf('=');
                var name = (equal < 0 ? line : line[..equal]).Trim();
                if (name.Length > 0)
                    result.Add((name, equal < 0 ? "" : line[(equal + 1)..]));
            }
            window.Close();
        };
        window.Loaded += (_, _) =>
        {
            box.Focus();
            box.CaretIndex = box.Text.Length;
        };
        window.ShowDialog();
        return result;
    }

    // The "Properties" of a project for a configuration of the solution, chosen above the pages as
    // in the toolbar: the properties of its file on "일반", and how it is started on "디버그".
    // projectConfiguration: the project's own configuration for one of the solution; debugOf: the
    // debug settings saved for one. requireProgram: the configuration first shown is to be run, so
    // it needs a program. Gives null when cancelled; else the debug settings of the configurations
    // that were shown, by ProjectDebugSettings.KeyOf, after the changed properties were written to
    // the project file (Changed: whether any were).
    public static (Dictionary<string, DebugProfiles> Debug, bool Changed)? EditProperties(Window owner, string project,
        string projectPath, IReadOnlyList<SolutionConfiguration> configurations, BuildConfiguration? selected,
        Func<BuildConfiguration, BuildConfiguration> projectConfiguration, Func<BuildConfiguration?, DebugProfiles> debugOf,
        bool needsProgram, bool requireProgram, bool showDebug)
    {
        (Dictionary<string, DebugProfiles>, bool)? result = null;
        Window? window = null;
        var failure = new TextBlock { Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        failure.SetResourceReference(TextBlock.ForegroundProperty, "BrushF0606A");
        void Fail(string text)
        {
            failure.Text = text;
            failure.Visibility = Visibility.Visible;
        }

        // The text of the project file as the pages changed it so far; written on "확인".
        ProjectText? read = null;
        string? unreadable = null;
        try
        {
            read = ProjectProperties.Load(projectPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException or InvalidDataException)
        {
            unreadable = error.Message;
        }
        var text = read?.Text ?? "";
        var debugs = new Dictionary<string, DebugProfiles>(StringComparer.OrdinalIgnoreCase);
        var directory = Path.GetDirectoryName(projectPath) ?? "";

        var generalTab = new RadioButton { Content = "일반", Style = PageTab.Value, GroupName = "ProjectPropertiesPage", IsChecked = !showDebug };
        var debugTab = new RadioButton { Content = "디버그", Style = PageTab.Value, GroupName = "ProjectPropertiesPage", IsChecked = showDebug };
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12), Children = { generalTab, debugTab } };
        // Both pages are measured, so the window is as high as the higher needs; one is seen.
        var generalView = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var pages = new Grid { Children = { generalView } };
        Grid? debugView = null;
        void ShowPage()
        {
            var onDebug = debugTab.IsChecked == true;
            generalView.Visibility = onDebug ? Visibility.Hidden : Visibility.Visible;
            if (debugView is not null)
                debugView.Visibility = onDebug ? Visibility.Visible : Visibility.Hidden;
        }
        generalTab.Checked += (_, _) => ShowPage();
        debugTab.Checked += (_, _) => ShowPage();

        // The pages of the configuration shown, and what reads them.
        BuildConfiguration? shown = null, shownProject = null;
        Func<Dictionary<string, string>> collectGeneral = () => [];
        Func<DebugProfiles> collectDebug = () => DebugProfiles.Of(null);
        Action focusDebug = () => { };
        Action<string> debugProblem = _ => { };
        void Show(BuildConfiguration? configuration)
        {
            shown = configuration;
            shownProject = configuration is null ? null : projectConfiguration(configuration);
            List<ProjectProperty> properties = [];
            var problem = unreadable;
            if (read is not null)
            {
                try
                {
                    properties = ProjectProperties.Read(projectPath, text, shownProject);
                }
                catch (Exception error) when (error is System.Xml.XmlException or InvalidDataException)
                {
                    problem = error.Message;
                }
            }
            var (general, collect) = GeneralPage(projectPath, properties, shownProject);
            if (problem is not null)
            {
                Place(general, new TextBlock
                {
                    Text = "프로젝트 파일을 읽을 수 없습니다: " + problem, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0)
                }, 1, 0, 2);
                collect = () => [];
            }
            collectGeneral = collect;
            generalView.Content = general;
            var key = ProjectDebugSettings.KeyOf(configuration);
            var (debug, collectPage, focus, debugFailure) = DebugPage(() => window!, project,
                debugs.GetValueOrDefault(key) ?? debugOf(configuration), directory, needsProgram);
            if (debugView is not null)
                pages.Children.Remove(debugView);
            debugView = debug;
            pages.Children.Add(debug);
            (collectDebug, focusDebug, debugProblem) = (collectPage, focus, debugFailure);
            ShowPage();
        }

        // Keeps what the pages show for their configuration before others are shown or all is written.
        bool Keep()
        {
            failure.Visibility = Visibility.Collapsed;
            if (read is not null)
            {
                try
                {
                    text = ProjectProperties.Apply(projectPath, text, shownProject, collectGeneral());
                }
                catch (Exception error) when (error is System.Xml.XmlException or InvalidDataException)
                {
                    generalTab.IsChecked = true;
                    Fail("속성을 프로젝트 파일에 쓸 수 없습니다: " + error.Message);
                    return false;
                }
            }
            debugs[ProjectDebugSettings.KeyOf(shown)] = collectDebug();
            return true;
        }

        // The configuration and the platform, as in the toolbar; the pages follow them.
        var configurationPicker = new ComboBox { ItemsSource = configurations, DisplayMemberPath = nameof(SolutionConfiguration.Name), MinWidth = 128 };
        var platformPicker = new ComboBox { MinWidth = 108 };
        System.Windows.Automation.AutomationProperties.SetName(configurationPicker, "Configuration");
        System.Windows.Automation.AutomationProperties.SetName(platformPicker, "Platform");
        var filling = false;
        void Select(BuildConfiguration? configuration)
        {
            filling = true;
            try
            {
                configurationPicker.SelectedItem = configurations.FirstOrDefault(each =>
                    StringComparer.OrdinalIgnoreCase.Equals(each.Name, configuration?.Name)) ?? configurations.FirstOrDefault();
                var platforms = (configurationPicker.SelectedItem as SolutionConfiguration)?.Platforms ?? [];
                platformPicker.ItemsSource = platforms;
                platformPicker.SelectedItem = platforms.FirstOrDefault(platform =>
                    StringComparer.OrdinalIgnoreCase.Equals(platform, configuration?.Platform)) ?? platforms.FirstOrDefault();
            }
            finally
            {
                filling = false;
            }
        }
        BuildConfiguration? Chosen() => configurationPicker.SelectedItem is SolutionConfiguration configuration &&
            platformPicker.SelectedItem is string platform ? new BuildConfiguration(configuration.Name, platform) : null;
        void Switch(BuildConfiguration? next)
        {
            if (next == shown)
                return;
            if (!Keep())
            {
                Select(shown);
                return;
            }
            Show(next);
        }
        configurationPicker.SelectionChanged += (_, _) =>
        {
            // The platforms of the configuration; the one chosen stays when it has it.
            if (filling)
                return;
            var platforms = (configurationPicker.SelectedItem as SolutionConfiguration)?.Platforms ?? [];
            filling = true;
            try
            {
                platformPicker.ItemsSource = platforms;
                platformPicker.SelectedItem = platforms.FirstOrDefault(platform =>
                    StringComparer.OrdinalIgnoreCase.Equals(platform, shown?.Platform)) ?? platforms.FirstOrDefault();
            }
            finally
            {
                filling = false;
            }
            Switch(Chosen());
        };
        platformPicker.SelectionChanged += (_, _) =>
        {
            if (!filling)
                Switch(Chosen());
        };
        var pickers = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        pickers.Children.Add(new Label { Content = "Configuration", Target = configurationPicker, Padding = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center });
        pickers.Children.Add(configurationPicker);
        pickers.Children.Add(new Label { Content = "Platform", Target = platformPicker, Padding = new Thickness(16, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center });
        pickers.Children.Add(platformPicker);
        foreach (var label in pickers.Children.OfType<Label>())
            label.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        pickers.Visibility = configurations.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        Select(selected);
        var first = Chosen();
        Show(first);
        var required = requireProgram ? ProjectDebugSettings.KeyOf(first) : null;

        var ok = Button("확인");
        var cancel = Button("취소");
        cancel.IsCancel = true;
        var bottom = new StackPanel { Children = { failure, Buttons(ok, cancel) } };
        var layout = new DockPanel { Margin = new Thickness(16) };
        DockPanel.SetDock(pickers, Dock.Top);
        DockPanel.SetDock(tabs, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        layout.Children.Add(pickers);
        layout.Children.Add(tabs);
        layout.Children.Add(bottom);
        layout.Children.Add(pages);

        window = Create(owner, $"속성 - {project}", layout);
        // Ctrl+PgDn and Ctrl+PgUp go to the next and the previous page, round, before a box or a list
        // of the page takes the keys.
        window.PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control || e.Key is not (Key.PageDown or Key.PageUp))
                return;
            RadioButton[] order = [generalTab, debugTab];
            var at = Array.FindIndex(order, tab => tab.IsChecked == true);
            var next = order[(at + (e.Key == Key.PageDown ? 1 : order.Length - 1)) % order.Length];
            next.IsChecked = true;
            if (next == debugTab)
                focusDebug();
            else
                generalView.Focus();
            e.Handled = true;
        };
        ok.Click += (_, _) =>
        {
            if (!Keep())
                return;
            // The configuration that is to be run names its program.
            if (required is not null && debugs.GetValueOrDefault(required) is not { Current.Executable.Length: > 0 })
            {
                if (ProjectDebugSettings.KeyOf(shown) != required)
                {
                    Select(first);
                    Show(first);
                }
                debugTab.IsChecked = true;
                debugProblem($"{(required.Length > 0 ? required + " 구성에서 " : "")}실행할 Executable을 지정하세요.");
                focusDebug();
                return;
            }
            var changed = false;
            if (read is not null)
            {
                try
                {
                    changed = ProjectProperties.Write(projectPath, read, text);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    generalTab.IsChecked = true;
                    Fail("프로젝트 파일을 저장할 수 없습니다: " + error.Message);
                    return;
                }
            }
            result = (debugs, changed);
            window.Close();
        };
        // The window has a width of its own, so a long text stays in its box and is scrolled or
        // wrapped there instead of widening the window; the user can make the window larger.
        window.SizeToContent = SizeToContent.Height;
        window.Width = 720;
        window.ResizeMode = ResizeMode.CanResize;
        window.Loaded += (_, _) =>
        {
            window.MinWidth = 480;
            window.MinHeight = Math.Min(window.ActualHeight, 420);
            window.Height = window.ActualHeight;
            window.SizeToContent = SizeToContent.Manual;
            if (showDebug)
                focusDebug();
        };
        window.ShowDialog();
        return result;
    }
}
