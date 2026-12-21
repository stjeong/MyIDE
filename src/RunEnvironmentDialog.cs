using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyIDE;

// The window that adds a run environment, or changes one: its name, where it is (this computer,
// WSL or SSH) with what is needed to get there, and the go or python that runs the project there.
internal static partial class RunEnvironmentDialog
{
    [GeneratedRegex(@"^[A-Za-z0-9_./~-]+$")]
    private static partial Regex SafeDirectory();

    // existing: the one to change, null to add. taken: the names of the others.
    public static RunEnvironment? Edit(Window owner, FolderProjectType project, string projectDirectory, RunEnvironment? existing,
        IReadOnlyCollection<string> taken)
    {
        var go = project == FolderProjectType.Go;
        var tool = go ? "Go executable" : "Python interpreter";
        RunEnvironment? result = null;

        var name = Box(existing?.Name ?? "", "Name");
        var type = new ComboBox
        {
            ItemsSource = new[] { "This computer", "WSL", "SSH" }, SelectedIndex = (int)(existing?.Type ?? RunEnvironmentType.Local),
            HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 180
        };
        System.Windows.Automation.AutomationProperties.SetName(type, "Type");
        // A list to choose from: the combo box of the theme shows no text that is typed into it.
        const string defaultDistribution = "(기본 배포판)";
        var distribution = new ComboBox { MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left };
        distribution.ToolTip = "WSL에 설치된 배포판. (기본 배포판)은 WSL이 기본으로 쓰는 것입니다.";
        System.Windows.Automation.AutomationProperties.SetName(distribution, "Distribution");
        // The environments of conda in the distribution: "None" alone where there is no conda.
        const string noConda = "None";
        var conda = new ComboBox { MinWidth = 220, HorizontalAlignment = HorizontalAlignment.Left, ItemsSource = new[] { noConda }, SelectedIndex = 0 };
        conda.ToolTip = "선택한 배포판의 conda 환경. 고르면 그 환경의 python이 Python interpreter에 들어갑니다.";
        System.Windows.Automation.AutomationProperties.SetName(conda, "conda");
        var condaFound = new List<(string Name, string Directory)>();
        var fillingConda = false;
        // Shown while the distribution is being asked for its environments.
        var condaBusy = new TextBlock
        {
            Text = "⌛", FontFamily = new FontFamily("Segoe UI Emoji, Segoe UI Symbol"), FontSize = 14, Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed, ToolTip = "conda 환경 목록을 읽는 중입니다."
        };
        System.Windows.Automation.AutomationProperties.SetName(condaBusy, "conda 목록 읽는 중");
        // The list of a distribution is kept once read; this reads it again.
        var condaRefresh = new Button
        {
            Content = new TextBlock { Text = "\uE72C", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13 },
            Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "conda 환경 목록 새로 고침"
        };
        ((TextBlock)condaRefresh.Content).SetResourceReference(TextBlock.ForegroundProperty, "BrushEDF0F6");
        System.Windows.Automation.AutomationProperties.SetName(condaRefresh, "conda 목록 새로 고침");
        var askedConda = 0;
        var host = Box(existing?.Host ?? "", "Host");
        var port = Box((existing?.Port ?? 22).ToString(), "Port");
        port.Width = 70;
        port.HorizontalAlignment = HorizontalAlignment.Left;
        var user = Box(existing?.User ?? "", "User");
        user.ToolTip = "비워 두면 ssh 설정(~/.ssh/config)이나 현재 사용자 이름을 따릅니다.";
        var key = Box(existing?.KeyFile ?? "", "Key file");
        key.ToolTip = "개인 키 파일. 비워 두면 ssh의 기본 키나 에이전트, 또는 암호를 사용합니다.";
        var browseKey = new Button { Content = "…", MinWidth = 30, Margin = new Thickness(4, 0, 0, 0) };
        var remote = Box(existing?.RemoteDirectory ?? "", "Remote directory");
        remote.ToolTip = "실행 전에 프로젝트를 복사해 둘 원격 디렉터리. 예: ~/work/myproject";
        var executable = Box(existing?.Executable ?? "", tool);
        var browseTool = new Button { Content = "…", MinWidth = 30, Margin = new Thickness(4, 0, 0, 0) };
        var listTool = new Button { Content = "▾", MinWidth = 26, Margin = new Thickness(4, 0, 0, 0), ToolTip = $"이 컴퓨터에서 찾은 {(go ? "go" : "python")} 목록" };
        System.Windows.Automation.AutomationProperties.SetName(listTool, "Found on this computer");
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new Thickness(0, 4, 0, 0), MaxWidth = 420 };
        var failure = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0), MaxWidth = 560, Visibility = Visibility.Collapsed };
        failure.SetResourceReference(TextBlock.ForegroundProperty, "BrushF0606A");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 420 });
        var rows = new List<(FrameworkElement Label, FrameworkElement Field, RunEnvironmentType? For)>();
        Row("Name", name, null);
        Row("Type", type, null);
        Row("Distribution", distribution, RunEnvironmentType.Wsl);
        if (!go)
            Row("conda", new StackPanel { Orientation = Orientation.Horizontal, Children = { conda, condaRefresh, condaBusy } }, RunEnvironmentType.Wsl);
        Row("Host", host, RunEnvironmentType.Ssh);
        Row("Port", port, RunEnvironmentType.Ssh);
        Row("User", user, RunEnvironmentType.Ssh);
        Row("Key file", With(key, browseKey), RunEnvironmentType.Ssh);
        Row("Remote directory", remote, RunEnvironmentType.Ssh);
        var toolRow = With(executable, browseTool);
        DockPanel.SetDock(listTool, Dock.Right);
        toolRow.Children.Insert(1, listTool);
        var toolField = new StackPanel { Children = { toolRow, hint } };
        Row(tool, toolField, null);

        condaRefresh.Click += (_, _) => LookForConda(refresh: true);
        var terminal = new Button { Content = "터미널로 열기", Padding = new Thickness(10, 4, 10, 4), ToolTip = "지금 입력된 실행 환경으로 터미널을 엽니다." };
        var ok = new Button { Content = "확인", MinWidth = 78, Padding = new Thickness(10, 4, 10, 4), IsDefault = true };
        var cancel = new Button { Content = "취소", MinWidth = 78, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        var decide = new StackPanel { Orientation = Orientation.Horizontal, Children = { ok, cancel } };
        DockPanel.SetDock(decide, Dock.Right);
        var window = new Window
        {
            Title = existing is null ? "실행 환경 추가" : "실행 환경 편집", Owner = owner, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            FontFamily = new FontFamily("Segoe UI"), FontSize = 13, UseLayoutRounding = true,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Children =
                {
                    grid, failure,
                    new DockPanel
                    {
                        LastChildFill = false, Margin = new Thickness(0, 16, 0, 0),
                        Children = { terminal, decide }
                    }
                }
            }
        };
        window.SetResourceReference(Control.BackgroundProperty, "Brush202633");
        window.SetResourceReference(Control.ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        window.Loaded += (_, _) =>
        {
            name.Focus();
            name.SelectAll();
        };

        var inWsl = new List<string>();
        var asked = 0;
        var listed = false;
        type.SelectionChanged += (_, _) => Show();
        Show();
        browseKey.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "개인 키 파일 선택", Filter = "모든 파일|*.*",
                InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh")
            };
            if (!Directory.Exists(dialog.InitialDirectory))
                dialog.InitialDirectory = "";
            if (dialog.ShowDialog(window) == true)
                key.Text = dialog.FileName;
        };
        // Those the PATH leads to, and for Go those this program installed, or installs now.
        // Those found in the distribution that is chosen; the arrow is there only when there are any.
        async void LookInWsl()
        {
            var turn = ++asked;
            inWsl.Clear();
            listTool.Visibility = Visibility.Collapsed;
            if ((RunEnvironmentType)Math.Max(0, type.SelectedIndex) != RunEnvironmentType.Wsl)
                return;
            var named = distribution.SelectedItem is string picked && picked != defaultDistribution ? picked : "";
            var found = await Task.Run(() => PosixText.FindInWsl(named, go));
            // Another distribution or type was chosen meanwhile.
            if (turn != asked || (RunEnvironmentType)Math.Max(0, type.SelectedIndex) != RunEnvironmentType.Wsl)
                return;
            inWsl.AddRange(found);
            listTool.Visibility = found.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            listTool.ToolTip = $"{(named.Length > 0 ? named : "기본 배포판")}의 PATH에서 찾은 {(go ? "go" : "python")} 목록";
        }
        static string PythonOf(string directory) => directory + "/bin/python";
        void FillConda(List<(string Name, string Directory)> found)
        {
            fillingConda = true;
            condaFound.Clear();
            condaFound.AddRange(found);
            conda.ItemsSource = new[] { noConda }.Concat(found.Select(item => item.Name)).ToList();
            // The one the interpreter in the box belongs to.
            var mine = found.FindIndex(item => PythonOf(item.Directory) == executable.Text.Trim() ||
                                               item.Directory + "/bin/python3" == executable.Text.Trim());
            conda.SelectedIndex = mine + 1;
            fillingConda = false;
        }
        async void LookForConda(bool refresh = false)
        {
            if (go)
                return;
            var turn = ++askedConda;
            if ((RunEnvironmentType)Math.Max(0, type.SelectedIndex) != RunEnvironmentType.Wsl)
            {
                condaBusy.Visibility = Visibility.Collapsed;
                return;
            }
            var known = !refresh && PosixText.CondaEnvironmentsKnown(
                distribution.SelectedItem is string chosenNow && chosenNow != defaultDistribution ? chosenNow : "");
            condaBusy.Visibility = known ? Visibility.Collapsed : Visibility.Visible;
            condaRefresh.IsEnabled = known;
            var named = distribution.SelectedItem is string picked && picked != defaultDistribution ? picked : "";
            var found = await Task.Run(() => PosixText.CondaEnvironments(named, refresh));
            if (turn != askedConda)
                return;
            condaRefresh.IsEnabled = true;
            condaBusy.Visibility = Visibility.Collapsed;
            FillConda(found);
        }
        conda.SelectionChanged += (_, _) =>
        {
            if (fillingConda)
                return;
            if (conda.SelectedIndex > 0 && conda.SelectedIndex <= condaFound.Count)
                executable.Text = PythonOf(condaFound[conda.SelectedIndex - 1].Directory);
            else if (condaFound.Any(item => executable.Text.Trim().StartsWith(item.Directory + "/bin/", StringComparison.Ordinal)))
                executable.Text = "";
        };
        distribution.SelectionChanged += (_, _) =>
        {
            // Those of another distribution are not those of this one.
            FillConda([]);
            LookForConda();
        };
        distribution.SelectionChanged += (_, _) => LookInWsl();
        LookInWsl();

        listTool.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = listTool, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            if ((RunEnvironmentType)Math.Max(0, type.SelectedIndex) == RunEnvironmentType.Wsl)
            {
                foreach (var path in inWsl)
                {
                    var entry = new MenuItem { Header = path.Replace("_", "__"), IsChecked = path == executable.Text.Trim() };
                    entry.Click += (_, _) => executable.Text = path;
                    menu.Items.Add(entry);
                }
                menu.IsOpen = true;
                return;
            }
            foreach (var path in RunConfigurationsWindow.FindInterpreters(go))
            {
                var entry = new MenuItem
                {
                    Header = path.Replace("_", "__"), IsChecked = string.Equals(path, executable.Text.Trim().Trim('"'), StringComparison.OrdinalIgnoreCase)
                };
                entry.Click += (_, _) => executable.Text = path;
                menu.Items.Add(entry);
            }
            if (menu.Items.Count == 0)
                menu.Items.Add(new MenuItem { Header = $"이 컴퓨터에서 {(go ? "go" : "python")}을(를) 찾지 못했습니다.", IsEnabled = false });
            if (go)
            {
                var install = new MenuItem { Header = "Go 최신 버전 설치" };
                install.Click += async (_, _) =>
                {
                    if (await RunConfigurationsWindow.InstallGoAsync(window) is { } installed)
                        executable.Text = installed;
                };
                menu.Items.Add(install);
            }
            menu.IsOpen = true;
        };
        browseTool.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = tool, Filter = go ? "go|go.exe|실행 파일|*.exe|모든 파일|*.*" : "python|python*.exe|실행 파일|*.exe|모든 파일|*.*"
            };
            if (dialog.ShowDialog(window) == true)
                executable.Text = dialog.FileName;
        };
        ok.Click += (_, _) =>
        {
            if (Read() is { } made)
            {
                result = made;
                window.Close();
            }
        };
        terminal.Click += (_, _) =>
        {
            failure.Visibility = Visibility.Collapsed;
            if (Read(forTerminal: true) is { } there &&
                RunTerminal.Open(projectDirectory, new RunConfiguration { Name = "terminal" }, there, toolFirst: true) is { } problem)
                Fail(problem, terminal);
        };
        window.ShowDialog();
        return result;

        // The rows of the type that is chosen, and what the path of the tool means there.
        void Show()
        {
            var chosen = (RunEnvironmentType)Math.Max(0, type.SelectedIndex);
            foreach (var (label, field, only) in rows)
                label.Visibility = field.Visibility = only is null || only == chosen ? Visibility.Visible : Visibility.Collapsed;
            browseTool.Visibility = listTool.Visibility = chosen == RunEnvironmentType.Local ? Visibility.Visible : Visibility.Collapsed;
            if (chosen == RunEnvironmentType.Local)
                listTool.ToolTip = $"이 컴퓨터에서 찾은 {(go ? "go" : "python")} 목록";
            var program = go ? "go" : chosen == RunEnvironmentType.Local ? "python" : "python3(없으면 python)";
            var example = go ? "/usr/local/go/bin/go" : "/usr/bin/python3";
            hint.Text = chosen switch
            {
                RunEnvironmentType.Wsl => $"WSL 안의 경로입니다. 예: {example}. 비워 두면 WSL의 PATH에 있는 {program}을(를) 사용합니다.",
                RunEnvironmentType.Ssh => $"원격 컴퓨터의 경로입니다. 비워 두면 그 컴퓨터의 PATH에 있는 {program}을(를) 사용합니다. " +
                                          "실행할 때 프로젝트를 Remote directory로 복사한 뒤 거기에서 실행합니다.",
                _ => $"비워 두면 PATH에 있는 {program}을(를) 사용합니다."
            };
            if (chosen == RunEnvironmentType.Wsl && !listed)
            {
                listed = true;
                // The one of the environment stays in the list even if WSL does not name it now.
                var saved = existing?.Distribution ?? "";
                var names = PosixText.Distributions();
                if (saved.Length > 0 && !names.Contains(saved, StringComparer.OrdinalIgnoreCase))
                    names.Insert(0, saved);
                names.Insert(0, defaultDistribution);
                distribution.ItemsSource = names;
                distribution.SelectedItem = names.FirstOrDefault(item => item.Equals(saved, StringComparison.OrdinalIgnoreCase)) ?? defaultDistribution;
                // Asked here as well: choosing the item above tells nobody when the window is still being put together.
                LookInWsl();
                LookForConda();
            }
            else if (chosen == RunEnvironmentType.Wsl)
            {
                LookInWsl();
                LookForConda();
            }
            failure.Visibility = Visibility.Collapsed;
        }

        // forTerminal: only to open a terminal there, which needs no name.
        RunEnvironment? Read(bool forTerminal = false)
        {
            var chosen = (RunEnvironmentType)Math.Max(0, type.SelectedIndex);
            var named = name.Text.Trim();
            if (forTerminal && named.Length == 0)
                named = (string)type.SelectedItem;
            if (named.Length == 0)
                return Fail("이름을 입력하세요.", name);
            if (!forTerminal && taken.Contains(named, StringComparer.OrdinalIgnoreCase))
                return Fail($"같은 이름의 실행 환경이 이미 있습니다: {named}", name);
            var number = 22;
            if (chosen == RunEnvironmentType.Ssh)
            {
                if (host.Text.Trim().Length == 0 || host.Text.Trim().Any(char.IsWhiteSpace))
                    return Fail("Host를 입력하세요.", host);
                if (!int.TryParse(port.Text.Trim(), out number) || number is < 1 or > 65535)
                    return Fail("Port는 1에서 65535 사이의 숫자여야 합니다.", port);
                if (user.Text.Trim().Any(char.IsWhiteSpace))
                    return Fail("User에 공백을 쓸 수 없습니다.", user);
                if (key.Text.Trim().Trim('"') is { Length: > 0 } file && !File.Exists(file))
                    return Fail($"Key file을 찾을 수 없습니다: {file}", key);
                var directory = remote.Text.Trim();
                if (directory.Length == 0)
                    return Fail("Remote directory를 입력하세요. 프로젝트를 복사해 실행할 원격 디렉터리입니다.", remote);
                if (!SafeDirectory().IsMatch(directory) || directory is "/" or "~" or "~/")
                    return Fail("Remote directory에는 영문자, 숫자와 _ . / ~ - 만 쓸 수 있고, 홈이나 루트 자체는 쓸 수 없습니다.", remote);
            }
            return new RunEnvironment(named, chosen, executable.Text.Trim().Trim('"'),
                chosen == RunEnvironmentType.Wsl && distribution.SelectedItem is string picked && picked != defaultDistribution ? picked : "",
                chosen == RunEnvironmentType.Ssh ? host.Text.Trim() : "", number,
                chosen == RunEnvironmentType.Ssh ? user.Text.Trim() : "",
                chosen == RunEnvironmentType.Ssh ? key.Text.Trim().Trim('"') : "",
                chosen == RunEnvironmentType.Ssh ? remote.Text.Trim().TrimEnd('/') : "");
        }

        RunEnvironment? Fail(string message, Control field)
        {
            failure.Text = message;
            failure.Visibility = Visibility.Visible;
            field.Focus();
            return null;
        }

        void Row(string text, FrameworkElement field, RunEnvironmentType? only)
        {
            var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, rows.Count == 0 ? 4 : 14, 14, 0) };
            field.Margin = new Thickness(0, rows.Count == 0 ? 0 : 10, 0, 0);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(label, rows.Count);
            Grid.SetRow(field, rows.Count);
            Grid.SetColumn(field, 1);
            grid.Children.Add(label);
            grid.Children.Add(field);
            rows.Add((label, field, only));
        }

        static TextBox Box(string text, string named)
        {
            var box = new TextBox { Text = text, Padding = new Thickness(4) };
            System.Windows.Automation.AutomationProperties.SetName(box, named);
            return box;
        }

        static DockPanel With(TextBox box, Button button)
        {
            DockPanel.SetDock(button, Dock.Right);
            return new DockPanel { Children = { button, box } };
        }
    }
}
