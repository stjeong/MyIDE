using System.IO;
using System.Text;
using System.Windows;

namespace MyIDE;

// "Configuration Manager..." of the solution: what each project is built as under a configuration
// and platform of the solution, and whether the solution builds it. It is kept where Visual
// Studio keeps it, in "GlobalSection(ProjectConfigurationPlatforms)" of the .sln.
public partial class MainWindow
{
    private async void ShowConfigurationManager(object sender, RoutedEventArgs e)
    {
        if (activeSolution is not { Root.PathHint: { } solutionPath } solution || solutionLoad is not null ||
            projectOperation is not null || renaming)
            return;

        ConfigurationManagerWindow window;
        try
        {
            var selected = ConfigurationPicker.SelectedItem is SolutionConfiguration configuration && PlatformPicker.SelectedItem is string platform
                ? new BuildConfiguration(configuration.Name, platform) : null;
            window = new ConfigurationManagerWindow(solution, File.ReadAllLines(solutionPath), selected) { Owner = this };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = $"솔루션 파일을 읽을 수 없습니다. · {error.Message}";
            return;
        }
        window.ShowDialog();
        if (closing || !ReferenceEquals(activeSolution, solution))
            return;

        var changes = window.Changes;
        if (changes.Count > 0)
        {
            try
            {
                var file = await EditorFile.ReadAsync(solutionPath) ?? throw new InvalidDataException($"솔루션 파일을 읽을 수 없습니다.\n{solutionPath}");
                var updated = SolutionContexts.Apply(file.Text, changes) ?? throw new InvalidDataException("솔루션 파일에서 구성 섹션을 쓸 자리를 찾지 못했습니다.");
                File.WriteAllBytes(solutionPath, [.. file.Encoding.GetPreamble(), .. file.Encoding.GetBytes(updated)]);
                solution.SetContexts(SolutionContexts.Read(updated.Split('\n')));
                KeepSolutionStamp();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or EncoderFallbackException or InvalidDataException)
            {
                MessageBox.Show(this, error.Message, "Configuration Manager", MessageBoxButton.OK, MessageBoxImage.Error);
                Status.Text = "Configuration Manager · 저장하지 못했습니다.";
                return;
            }
            if (closing || !ReferenceEquals(activeSolution, solution))
                return;
        }

        // The configuration and platform chosen there are those of the toolbar from now on.
        var before = (ConfigurationPicker.SelectedItem, PlatformPicker.SelectedItem as string);
        if (window.SelectedConfiguration is { } chosen && !ReferenceEquals(chosen, ConfigurationPicker.SelectedItem))
            ConfigurationPicker.SelectedItem = chosen;
        if (window.SelectedPlatform is { } wanted && !StringComparer.OrdinalIgnoreCase.Equals(wanted, PlatformPicker.SelectedItem as string))
            PlatformPicker.SelectedItem = wanted;
        // What the open files are compiled as may be another configuration now.
        if (changes.Count > 0 && before == (ConfigurationPicker.SelectedItem, PlatformPicker.SelectedItem as string))
            UpdatePlatforms(before.Item2);
        if (changes.Count > 0)
            Status.Text = $"Configuration Manager · 프로젝트 구성 {changes.Count}건을 {Path.GetFileName(solutionPath)}에 저장했습니다.";
    }
}
