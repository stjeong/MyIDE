using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace MyIDE;

public partial class NewProjectWindow : Window
{
    private sealed record FrameworkOption(string Label, string? Value);
    private sealed record KindOption(string Label, CppProjectKind Kind)
    {
        // What a screen reader says of the entry.
        public override string ToString() => Label;
    }
    private readonly string baseDirectory;
    // The folder each page proposes from its name, until the user writes another.
    private string automaticDirectory = "", automaticCppDirectory = "", automaticFolderDirectory = "";
    private bool creating, dotNetReady;
    // The folder box of the page that is shown.
    private TextBox? shownDirectory;
    private int frameworkRequest;
    // The solution file made, or the folder of a project that has none.
    public string? SolutionPath { get; private set; }
    // The language of the folder project made; null: a solution was.
    internal FolderProjectType? FolderType { get; private set; }
    // The project file made, when the window was opened to add a project to the solution that is open.
    public string? ProjectPath { get; private set; }
    private readonly bool forSolution;

    // baseDirectory: where the folder of the project is proposed in; the documents folder when null.
    // forSolution: the project is for the solution that is open, so no solution is made with it,
    // and the languages whose project is a folder are not offered.
    public NewProjectWindow(string? baseDirectory = null, bool forSolution = false)
    {
        this.forSolution = forSolution;
        this.baseDirectory = baseDirectory is not null && Directory.Exists(baseDirectory)
            ? baseDirectory : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        InitializeComponent();
        WebLinks.Attach(Feedback);
        if (forSolution)
        {
            Title = "Add New Project";
            PythonTab.Visibility = GoTab.Visibility = Visibility.Collapsed;
        }
        ProjectName.Text = "MyProject";
        CppStandardPicker.ItemsSource = NewCppProject.Standards;
        CppStandardPicker.SelectedItem = NewCppProject.Standards.First(standard => standard.Label == "C++20");
        ShowCppKinds();
        CppName.Text = "MyProject";
        FolderName.Text = "MyProject";
        shownDirectory = ProjectDirectory;
        Loaded += LoadTemplates;
        Closing += (_, e) => e.Cancel = creating;
        DpiChanged += (_, _) => InvalidateMeasure();
    }

    private async void LoadTemplates(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadTemplates;
        Feedback.Text = "설치된 .NET 템플릿을 불러오는 중…";
        try
        {
            var templates = await NewProject.GetTemplatesAsync(Environment.CurrentDirectory);
            TemplatePicker.ItemsSource = templates;
            TemplatePicker.SelectedItem = templates.FirstOrDefault(template => template.ShortName == "console")
                ?? templates.FirstOrDefault();
            if (templates.Count == 0)
                Feedback.Text = "설치된 C# 프로젝트 템플릿이 없습니다.";
        }
        catch (Exception error)
        {
            Feedback.Text = error.Message;
        }
    }

    private async void TemplateChanged(object sender, SelectionChangedEventArgs e)
    {
        var request = ++frameworkRequest;
        var preferred = (FrameworkPicker.SelectedItem as FrameworkOption)?.Value;
        var defaultOption = new FrameworkOption("템플릿 기본값", null);
        FrameworkPicker.ItemsSource = new[] { defaultOption };
        FrameworkPicker.SelectedIndex = 0;
        FrameworkPicker.IsEnabled = false;
        dotNetReady = false;
        UpdateCreateButton();
        if (TemplatePicker.SelectedItem is not ProjectTemplate template)
            return;

        Feedback.Text = "템플릿에서 지원하는 .NET 버전을 불러오는 중…";
        try
        {
            var frameworks = await NewProject.GetFrameworksAsync(template, Environment.CurrentDirectory);
            if (request != frameworkRequest)
                return;

            var options = new[] { defaultOption }.Concat(frameworks.Select(value => new FrameworkOption(value, value))).ToArray();
            FrameworkPicker.ItemsSource = options;
            FrameworkPicker.SelectedItem = options.FirstOrDefault(option => option.Value == preferred) ?? defaultOption;
            FrameworkPicker.IsEnabled = options.Length > 1;
            Feedback.Text = "";
        }
        catch (Exception)
        {
            if (request == frameworkRequest)
                Feedback.Text = ".NET 버전 목록을 불러올 수 없습니다. 템플릿 기본값으로 만들 수 있습니다.";
        }
        finally
        {
            if (request == frameworkRequest)
            {
                dotNetReady = true;
                UpdateCreateButton();
            }
        }
    }

    private bool OnCppPage => CppTab?.IsChecked == true;

    // The pages of the languages whose project is a folder rather than a solution.
    private FolderProjectType? FolderPage => PythonTab?.IsChecked == true ? FolderProjectType.Python
        : GoTab?.IsChecked == true ? FolderProjectType.Go : null;

    // Only a .NET project needs something loaded: the templates and their versions.
    private void UpdateCreateButton() => CreateButton.IsEnabled = !creating && (OnCppPage || FolderPage is not null || dotNetReady);

    private void SwitchTab(object sender, RoutedEventArgs e)
    {
        // The first Checked event arrives while the XAML is still loading.
        if (CppOptions is null || Options is null || FolderOptions is null)
            return;
        var folder = FolderPage;
        // A folder the user wrote on the page that is left goes along to the page that is shown;
        // one that was only proposed from the name does not, so each page keeps its own proposal.
        var target = OnCppPage ? CppDirectory : folder is not null ? FolderDirectory : ProjectDirectory;
        if (shownDirectory is { } left && !ReferenceEquals(left, target))
        {
            var proposed = left == CppDirectory ? automaticCppDirectory : left == FolderDirectory ? automaticFolderDirectory : automaticDirectory;
            if (left.Text != proposed && left.Text.Trim().Length > 0)
                target.Text = left.Text;
        }
        shownDirectory = target;
        CppOptions.Visibility = OnCppPage ? Visibility.Visible : Visibility.Collapsed;
        FolderOptions.Visibility = folder is not null ? Visibility.Visible : Visibility.Collapsed;
        Options.Visibility = OnCppPage || folder is not null ? Visibility.Collapsed : Visibility.Visible;
        FolderNote.Text = folder == FolderProjectType.Go
            ? "솔루션 없이 폴더로 만듭니다: go.mod와 main.go가 들어갑니다."
            : "솔루션 없이 폴더로 만듭니다: main.py가 들어갑니다.";
        UpdateCreateButton();
    }

    private void PlatformChanged(object sender, RoutedEventArgs e)
    {
        if (CppKindPicker is not null)
            ShowCppKinds();
    }

    // The kinds of project of the platform chosen; the kind both have stays chosen.
    private void ShowCppKinds()
    {
        var chosen = (CppKindPicker.SelectedItem as KindOption)?.Kind;
        var kinds = NewCppProject.KindsOf(LinuxPlatform.IsChecked == true ? CppPlatform.Linux : CppPlatform.Windows)
            .Select(kind => new KindOption(kind.Label, kind.Kind)).ToArray();
        CppKindPicker.ItemsSource = kinds;
        CppKindPicker.SelectedItem = kinds.FirstOrDefault(kind => kind.Kind == chosen) ?? kinds[0];
    }

    private void ProjectNameChanged(object sender, TextChangedEventArgs e)
    {
        var cpp = sender == CppName;
        var ofFolder = sender == FolderName;
        var directory = cpp ? CppDirectory : ofFolder ? FolderDirectory : ProjectDirectory;
        if (directory is null ||
            directory.Text != (cpp ? automaticCppDirectory : ofFolder ? automaticFolderDirectory : automaticDirectory))
            return;

        var name = ((TextBox)sender).Text.Trim();
        var folder = name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 ? name : "";
        var proposed = Path.Combine(baseDirectory, folder);
        if (cpp)
            automaticCppDirectory = proposed;
        else if (ofFolder)
            automaticFolderDirectory = proposed;
        else
            automaticDirectory = proposed;
        directory.Text = proposed;
    }

    private void Browse(object sender, RoutedEventArgs e)
    {
        var directory = OnCppPage ? CppDirectory : FolderPage is not null ? FolderDirectory : ProjectDirectory;
        var dialog = new OpenFolderDialog { Title = "프로젝트 폴더 선택" };
        if (Directory.Exists(directory.Text))
            dialog.InitialDirectory = directory.Text;
        if (dialog.ShowDialog(this) == true)
            directory.Text = dialog.FolderName;
    }

    private async void Create(object sender, RoutedEventArgs e)
    {
        var cpp = OnCppPage;
        var template = TemplatePicker.SelectedItem as ProjectTemplate;
        var folder = FolderPage;
        if (creating || !cpp && folder is null && template is null)
            return;

        creating = true;
        EnablePages(false);
        CreateButton.IsEnabled = CancelButton.IsEnabled = false;
        Feedback.Text = folder is not null ? "프로젝트 폴더를 만드는 중…" : forSolution ? "프로젝트를 만드는 중…" : "프로젝트와 솔루션을 만드는 중…";
        try
        {
            if (folder is { } type)
            {
                SolutionPath = await NewFolderProject.CreateAsync(type, FolderName.Text, FolderDirectory.Text.Trim());
                FolderType = type;
            }
            else if (cpp)
            {
                SolutionPath = await NewCppProject.CreateAsync(
                    LinuxPlatform.IsChecked == true ? CppPlatform.Linux : CppPlatform.Windows,
                    ((KindOption)CppKindPicker.SelectedItem).Kind, (CppStandardChoice)CppStandardPicker.SelectedItem,
                    CppName.Text, CppDirectory.Text.Trim(), withSolution: !forSolution);
            }
            else
            {
                var framework = (FrameworkPicker.SelectedItem as FrameworkOption)?.Value;
                SolutionPath = await NewProject.CreateAsync(template!, ProjectName.Text, ProjectDirectory.Text.Trim(), framework, withSolution: !forSolution);
            }
            if (forSolution)
                (ProjectPath, SolutionPath) = (SolutionPath, null);
            creating = false;
            DialogResult = true;
        }
        catch (Exception error)
        {
            Feedback.Text = error.Message;
        }
        finally
        {
            creating = false;
            EnablePages(true);
            CancelButton.IsEnabled = true;
            UpdateCreateButton();
        }
    }

    private void EnablePages(bool enabled) =>
        Options.IsEnabled = CppOptions.IsEnabled = FolderOptions.IsEnabled =
            DotNetTab.IsEnabled = CppTab.IsEnabled = PythonTab.IsEnabled = GoTab.IsEnabled = enabled;
}
