using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace MyIDE;

// Adds, removes, copies and edits the run configurations of a folder project. Changes are written
// by OK and Apply only; the selected configuration is the one the project runs with.
public partial class RunConfigurationsWindow : Window
{
    private readonly string directory;
    private readonly ObservableCollection<RunConfiguration> items = [];
    private readonly bool go;
    private string saved;

    internal RunConfigurationsWindow(string directory, FolderProjectType type)
    {
        this.directory = directory;
        go = type == FolderProjectType.Go;
        InitializeComponent();
        if (go)
        {
            ScriptLabel.Text = "Go file / package";
            ParametersLabel.Text = "Program arguments";
            System.Windows.Controls.Grid.SetColumnSpan(ScriptBox, 1);
            ModuleList.Visibility = Visibility.Visible;
            ToolArgumentsLabel.Visibility = ToolArgumentsBox.Visibility = Visibility.Visible;
        }
        var stored = RunConfigurations.Read(directory);
        foreach (var item in stored.Items)
            Track(item);
        List.ItemsSource = items;
        List.SelectedItem = items.FirstOrDefault(item => item.Name == stored.Selected) ?? items.FirstOrDefault();
        saved = Current().Serialize();
        Refresh();
        PreviewKeyDown += HandleKey;
        Loaded += (_, _) =>
        {
            if (items.Count > 0)
                List.Focus();
        };
    }

    private RunConfigurations Current() => new([.. items], (List.SelectedItem as RunConfiguration)?.Name);

    private void Track(RunConfiguration item)
    {
        item.PropertyChanged += (_, _) => Refresh();
        items.Add(item);
    }

    private void Refresh()
    {
        var selected = List.SelectedItem as RunConfiguration;
        EmptyList.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyForm.Visibility = selected is null ? Visibility.Visible : Visibility.Collapsed;
        Form.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        Form.DataContext = selected;
        if (!ReferenceEquals(selected, variablesOf))
            ShowVariables(selected);
        RemoveButton.IsEnabled = CopyButton.IsEnabled = TerminalButton.IsEnabled = selected is not null;
        ApplyButton.IsEnabled = Current().Serialize() != saved;
    }

    private void SelectionChanged(object sender, RoutedEventArgs e) => Refresh();

    // With what the window shows for the configuration, saved or not.
    private void OpenTerminal(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not RunConfiguration item)
            return;
        var environment = RunEnvironments.Read(directory).Current;
        if (RunTerminal.Open(directory, item, environment) is { } problem)
            MessageBox.Show(this, problem, $"터미널 실행 - {environment.Name}", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // The environment variables of the configuration shown, a row of name and value for each as on
    // the debug page of a project's properties. One empty row is always the last: writing into it
    // gives the next.
    private RunConfiguration? variablesOf;

    private void ShowVariables(RunConfiguration? item)
    {
        variablesOf = null;
        VariableRows.Children.Clear();
        if (item is not null)
        {
            foreach (var (name, value) in RunConfiguration.ParseVariables(item.Environment))
                AddVariableRow(name, value);
            AddVariableRow("", "");
        }
        variablesOf = item;
    }

    private void AddVariableRow(string name, string value)
    {
        var rows = VariableRows.Children;
        var nameBox = new System.Windows.Controls.TextBox { Text = name, Padding = new Thickness(4), Width = 170 };
        var valueBox = new System.Windows.Controls.TextBox { Text = value, Padding = new Thickness(4), Margin = new Thickness(6, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(nameBox, "Variable name");
        System.Windows.Automation.AutomationProperties.SetName(valueBox, "Variable value");
        var row = new System.Windows.Controls.DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var mark = new System.Windows.Controls.TextBlock
        {
            Text = "\uE74D", FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"), FontSize = 13
        };
        mark.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "BrushEDF0F6");
        // Takes the variable out; of the empty last row there is nothing to take.
        var delete = new System.Windows.Controls.Button
        {
            Content = mark, Padding = new Thickness(5, 3, 5, 3), Margin = new Thickness(0, 0, 6, 0), ToolTip = "이 환경 변수 삭제",
            VerticalAlignment = VerticalAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(delete, "Delete variable");
        delete.Click += (_, _) =>
        {
            if (rows[^1] == row)
                (nameBox.Text, valueBox.Text) = ("", "");
            else
                rows.Remove(row);
            StoreVariables();
        };
        System.Windows.Controls.DockPanel.SetDock(delete, System.Windows.Controls.Dock.Left);
        row.Children.Add(delete);
        System.Windows.Controls.DockPanel.SetDock(nameBox, System.Windows.Controls.Dock.Left);
        row.Children.Add(nameBox);
        row.Children.Add(valueBox);
        void Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (rows[^1] == row && (nameBox.Text.Length > 0 || valueBox.Text.Length > 0))
                AddVariableRow("", "");
            StoreVariables();
        }
        nameBox.TextChanged += Changed;
        valueBox.TextChanged += Changed;
        rows.Add(row);
    }

    private List<(string Name, string Value)> VariablesShown() =>
    [
        .. VariableRows.Children.OfType<System.Windows.Controls.DockPanel>()
            .Select(row => (Name: ((System.Windows.Controls.TextBox)row.Children[1]).Text.Trim(),
                Value: ((System.Windows.Controls.TextBox)row.Children[2]).Text))
            .Where(pair => pair.Name.Length > 0)
    ];

    // Not while the rows are being filled for a configuration.
    private void StoreVariables()
    {
        if (variablesOf is not null)
            variablesOf.Environment = RunConfiguration.FormatVariables(VariablesShown());
    }

    private void EditVariablesAsText(object sender, RoutedEventArgs e)
    {
        if (variablesOf is not { } item || StartupDialogs.EditVariablesAsText(this, VariablesShown()) is not { } edited)
            return;
        item.Environment = RunConfiguration.FormatVariables(edited);
        ShowVariables(item);
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        // In a text box these keys edit the text.
        var typing = e.OriginalSource is System.Windows.Controls.TextBox;
        if (e.Key == Key.Insert && !typing)
            Add(sender, e);
        else if (e.Key == Key.Delete && !typing && List.SelectedItem is not null)
            Remove(sender, e);
        else if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.Control && List.SelectedItem is not null)
            Duplicate(sender, e);
        else
            return;
        e.Handled = true;
    }

    private void Add(object sender, RoutedEventArgs e) =>
        Select(new RunConfiguration { Name = UniqueName("Unnamed"), WorkingDirectory = directory });

    private void Duplicate(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is RunConfiguration item)
            Select(item.Copy(UniqueName(item.Name)));
    }

    private void Select(RunConfiguration item)
    {
        Track(item);
        List.SelectedItem = item;
        List.ScrollIntoView(item);
        Refresh();
        NameBox.Focus();
        NameBox.SelectAll();
    }

    private void Remove(object sender, RoutedEventArgs e)
    {
        var index = List.SelectedIndex;
        if (index < 0)
            return;
        items.RemoveAt(index);
        List.SelectedIndex = Math.Min(index, items.Count - 1);
        Refresh();
    }

    // "Unnamed", then "Unnamed (1)", "Unnamed (2)"…
    private string UniqueName(string name)
    {
        var open = name.LastIndexOf(" (", StringComparison.Ordinal);
        if (open > 0 && name.EndsWith(')') && int.TryParse(name.AsSpan(open + 2, name.Length - open - 3), out _))
            name = name[..open];
        var candidate = name;
        for (var number = 1; items.Any(item => item.Name == candidate); number++)
            candidate = $"{name} ({number})";
        return candidate;
    }

    private void BrowseScript(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is RunConfiguration item &&
            ChooseFile(go ? "Go 파일 선택" : "스크립트 파일 선택", go ? "Go 파일|*.go|모든 파일|*.*" : "Python 파일|*.py;*.pyw|모든 파일|*.*", item.Script) is { } path)
            item.Script = path;
    }

    private void ListModules(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not RunConfiguration item)
            return;

        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = ModuleList, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        var current = Absolute(item.Script.Trim().Trim('"')).TrimEnd('\\', '/');
        foreach (var module in FindModules(directory))
        {
            var shown = Path.GetRelativePath(directory, module);
            var entry = new System.Windows.Controls.MenuItem
            {
                Header = (shown == "." ? $". ({Path.GetFileName(module)})" : shown).Replace("_", "__"),
                ToolTip = module, IsChecked = StringComparer.OrdinalIgnoreCase.Equals(module, current)
            };
            // Relative to the project, as a configuration that moves with it has to be: "." or "cmd\\app".
            entry.Click += (_, _) => item.Script = shown;
            menu.Items.Add(entry);
        }
        if (menu.Items.Count == 0)
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = "go.mod가 있는 디렉터리를 찾지 못했습니다.", IsEnabled = false });
        menu.IsOpen = true;
    }

    // The directories at or below one that hold a go.mod, those nearer the top first.
    internal static List<string> FindModules(string root)
    {
        string[] skipped = [".git", ".myide", ".vs", ".idea", "node_modules", "vendor", "testdata"];
        var found = new List<string>();
        var level = new List<string> { root.TrimEnd('\\', '/') };
        for (var depth = 0; depth < 8 && level.Count > 0 && found.Count < 200; depth++)
        {
            var next = new List<string>();
            foreach (var folder in level.Order(StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if (File.Exists(Path.Combine(folder, "go.mod")))
                        found.Add(folder);
                    next.AddRange(Directory.EnumerateDirectories(folder).Where(child =>
                        !skipped.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase)));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                }
            }
            level = next;
        }
        return found;
    }

    // The go.exe that was installed; null when it was not.
    internal static async Task<string?> InstallGoAsync(Window owner)
    {
        // Where to: Go becomes the directory "go" of the one chosen.
        var choice = new OpenFolderDialog
        {
            Title = "Go를 설치할 디렉터리 선택 (선택한 디렉터리 아래에 go 디렉터리가 만들어집니다)",
            InitialDirectory = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile)
        };
        if (choice.ShowDialog(owner) != true)
            return null;
        var destination = choice.FolderName;
        var existing = GoInstaller.TargetIn(destination);
        try
        {
            if (Directory.Exists(existing) && Directory.EnumerateFileSystemEntries(existing).Any() &&
                ThemedQuestion.Ask(owner, "Go 최신 버전 설치", "이미 있는 go 디렉터리를 지우고 새로 설치하시겠습니까?", existing) != true)
                return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(owner, error.Message, "Go 최신 버전 설치", MessageBoxButton.OK, MessageBoxImage.Error);
            return null;
        }

        using var cancel = new CancellationTokenSource();
        var note = new System.Windows.Controls.TextBlock { Text = "준비 중…", MinWidth = 340, TextWrapping = TextWrapping.Wrap };
        var stop = new System.Windows.Controls.Button
        {
            Content = "취소", IsCancel = true, MinWidth = 76, Padding = new Thickness(8, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0)
        };
        var window = new Window
        {
            Title = "Go 최신 버전 설치", Owner = owner, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = owner.FontFamily, FontSize = owner.FontSize, UseLayoutRounding = true,
            Content = new System.Windows.Controls.StackPanel { Margin = new Thickness(16), Children = { note, stop } }
        };
        window.SetResourceReference(BackgroundProperty, "Brush202633");
        window.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        window.SourceInitialized += (_, _) => Theme.ApplyTitleBar(window);
        window.DpiChanged += (_, _) => window.InvalidateMeasure();
        var finished = false;
        stop.Click += (_, _) => cancel.Cancel();
        window.Closing += (_, _) =>
        {
            if (!finished)
                cancel.Cancel();
        };

        string? installed = null;
        Exception? failure = null;
        window.Loaded += async (_, _) =>
        {
            try
            {
                installed = await GoInstaller.InstallLatestAsync(destination, new Progress<string>(text => note.Text = text), cancel.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) when (error is System.Net.Http.HttpRequestException or IOException or UnauthorizedAccessException
                                              or InvalidDataException or System.Text.Json.JsonException or KeyNotFoundException
                                              or InvalidOperationException)
            {
                failure = error;
            }
            finished = true;
            window.Close();
        };
        window.ShowDialog();
        await Task.Yield();

        if (failure is not null)
            MessageBox.Show(owner, failure.Message, "Go 최신 버전 설치", MessageBoxButton.OK, MessageBoxImage.Error);
        return failure is null ? installed : null;
    }

    internal static List<string> FindInterpreters(bool go = false)
    {
        var found = new List<string>();
        var directories = (System.Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => System.Environment.ExpandEnvironmentVariables(entry.Trim('"')))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in directories)
        {
            try
            {
                if (!Directory.Exists(entry))
                    continue;
                // python.exe, python3.exe, python3.13.exe; not pythonw.exe, which has no console.
                found.AddRange(Directory.EnumerateFiles(entry, go ? "go.exe" : "python*.exe")
                    .Where(file => go || Path.GetFileNameWithoutExtension(file)[6..].All(character => char.IsDigit(character) || character == '.'))
                    .OrderBy(file => Path.GetFileName(file).Length).ThenBy(file => file, StringComparer.OrdinalIgnoreCase));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
            }
        }
        // After those of the PATH, the Go that "Go 최신 버전 설치" left here.
        if (go)
            found.AddRange(GoInstaller.Installed().Where(file => !found.Contains(file, StringComparer.OrdinalIgnoreCase)));
        return found;
    }

    private string? ChooseFile(string title, string filter, string current)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        dialog.InitialDirectory = ExistingDirectory(Path.GetDirectoryName(Absolute(current)) ?? "") ?? directory;
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private void BrowseDirectory(object sender, RoutedEventArgs e)
    {
        if (List.SelectedItem is not RunConfiguration item)
            return;
        var dialog = new OpenFolderDialog
        {
            Title = "작업 디렉터리 선택", InitialDirectory = ExistingDirectory(Absolute(item.WorkingDirectory)) ?? directory
        };
        if (dialog.ShowDialog(this) == true)
            item.WorkingDirectory = dialog.FolderName;
    }

    // Paths may be given relative to the project folder.
    private string Absolute(string path)
    {
        try
        {
            return path.Trim().Length == 0 ? "" : Path.GetFullPath(path.Trim(), directory);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            return "";
        }
    }

    private static string? ExistingDirectory(string path) => path.Length > 0 && Directory.Exists(path) ? path : null;

    private void Accept(object sender, RoutedEventArgs e)
    {
        if (Save())
            DialogResult = true;
    }

    private void Apply(object sender, RoutedEventArgs e) => Save();

    // Whether anything was written since the window opened, by OK or Apply.
    public bool Changed { get; private set; }

    private bool Save()
    {
        foreach (var item in items)
            item.Name = item.Name.Trim();
        var unusable = items.FirstOrDefault(item => item.Name.Length == 0) ??
            items.GroupBy(item => item.Name).FirstOrDefault(group => group.Count() > 1)?.Last();
        if (unusable is not null)
        {
            List.SelectedItem = unusable;
            MessageBox.Show(this, unusable.Name.Length == 0
                    ? "이름이 비어 있는 구성이 있습니다."
                    : $"같은 이름의 구성이 이미 있습니다: {unusable.Name}",
                Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            NameBox.Focus();
            return false;
        }

        // A configuration says by itself what runs it and where: neither is left to a default.
        var incomplete = items.FirstOrDefault(item => item.WorkingDirectory.Trim().Length == 0);
        if (incomplete is not null)
        {
            List.SelectedItem = incomplete;
            MessageBox.Show(this, $"Working directory를 지정하세요: {incomplete.Name}",
                Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        var current = Current();
        var text = current.Serialize();
        if (text == saved)
            return true;
        try
        {
            current.Save(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        saved = text;
        Changed = true;
        Refresh();
        return true;
    }
}
