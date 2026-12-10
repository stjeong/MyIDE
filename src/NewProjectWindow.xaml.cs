using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace MyIDE;

public partial class NewProjectWindow : Window
{
    private sealed record FrameworkOption(string Label, string? Value);
    private readonly string baseDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    private string automaticDirectory = "";
    private bool creating;
    private int frameworkRequest;
    public string? SolutionPath { get; private set; }

    public NewProjectWindow()
    {
        InitializeComponent();
        ProjectName.Text = "MyProject";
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
        CreateButton.IsEnabled = false;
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
                CreateButton.IsEnabled = true;
        }
    }

    private void ProjectNameChanged(object sender, TextChangedEventArgs e)
    {
        if (ProjectDirectory is null || ProjectDirectory.Text != automaticDirectory)
            return;

        var name = ProjectName.Text.Trim();
        var folder = name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 ? name : "";
        automaticDirectory = Path.Combine(baseDirectory, folder);
        ProjectDirectory.Text = automaticDirectory;
    }

    private void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "프로젝트 폴더 선택" };
        if (Directory.Exists(ProjectDirectory.Text))
            dialog.InitialDirectory = ProjectDirectory.Text;
        if (dialog.ShowDialog(this) == true)
            ProjectDirectory.Text = dialog.FolderName;
    }

    private async void Create(object sender, RoutedEventArgs e)
    {
        if (creating || TemplatePicker.SelectedItem is not ProjectTemplate template)
            return;

        creating = true;
        Options.IsEnabled = CreateButton.IsEnabled = CancelButton.IsEnabled = false;
        Feedback.Text = "프로젝트와 솔루션을 만드는 중…";
        try
        {
            var framework = (FrameworkPicker.SelectedItem as FrameworkOption)?.Value;
            SolutionPath = await NewProject.CreateAsync(template, ProjectName.Text, ProjectDirectory.Text.Trim(), framework);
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
            Options.IsEnabled = CreateButton.IsEnabled = CancelButton.IsEnabled = true;
        }
    }
}
