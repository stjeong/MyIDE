using System.Collections.Concurrent;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MyIDE;

public partial class MainWindow
{
    private CancellationTokenSource? projectOperation;
    private const double MinimumBuildOutputHeight = 72;
    private double buildOutputHeight = 180;

    private async void RunBuildAction(object sender, RoutedEventArgs e) => await RunBuildActionAsync(sender);

    // Whether a project file names a target of Android ("net10.0-android").
    private static bool TargetsAndroid(string projectPath)
    {
        try
        {
            return System.Text.RegularExpressions.Regex.IsMatch(System.IO.File.ReadAllText(projectPath), @"net\d+\.\d+-android");
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // true when the action ran and ended without an error.
    private async Task<bool> RunBuildActionAsync(object sender)
    {
        var succeeded = false;
        if (sender is not MenuItem { Tag: ExplorerNode node, CommandParameter: string actionName } ||
            activeSolution is not { Root.PathHint: { } solutionPath } solution ||
            projectOperation is not null || renaming || !Enum.TryParse<ProjectAction>(actionName, out var action))
            return false;

        var isSolution = node == solution.Root;
        var project = node.SourceProject;
        if (!isSolution && (project is null || node.SolutionEntryId != project.Id) ||
            isSolution && action == ProjectAction.Publish || !isSolution && action == ProjectAction.Restore)
            return false;

        // "Publish" of a project for Android: it is built and installed on the device chosen in the toolbar.
        if (action == ProjectAction.Publish && project?.Path is { } androidProject && TargetsAndroid(androidProject))
        {
            if (DevicePicker.Visibility != Visibility.Visible || DevicePicker.SelectedItem is not AndroidDevice { Id.Length: > 0, IsPairing: false })
                await RefreshDevicesAsync();
            if (DevicePicker.Visibility == Visibility.Visible && DevicePicker.SelectedItem is AndroidDevice { Id.Length: > 0, IsPairing: false } device)
                return await RunOnAndroidAsync(node.Name, androidProject, device, debug: false, install: true);
            MessageBox.Show(this,
                DevicePicker.Visibility == Visibility.Visible
                    ? "배포할 Device가 선택되지 않았습니다.\n툴바의 Device에서 에뮬레이터나 연결된 기기를 선택한 뒤 다시 시도하세요."
                    : "배포할 Device를 알 수 없습니다.\n이 프로젝트를 Startup Project로 지정하고 툴바의 Device에서 기기를 선택한 뒤 다시 시도하세요.",
                $"Publish - {node.Name}", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        // Before anything is asked about the projects: whether one is up to date is judged from the
        // files on disk, so the files being edited are saved first. Clean builds nothing.
        if (action != ProjectAction.Clean && !SaveAllEditors())
            return false;

        var configuration = ConfigurationPicker.SelectedItem is SolutionConfiguration selected &&
            PlatformPicker.SelectedItem is string platform
            ? new BuildConfiguration(selected.Name, platform)
            : null;
        if (!isSolution && configuration is not null)
            configuration = solution.GetProjectConfiguration(project!.Id, configuration);

        // The unloaded projects take no part in a build of the solution.
        var unloaded = solution.Projects.Where(item => item.IsUnloaded && item.SolutionEntryId is not null)
            .Select(item => item.SolutionEntryId!.Value).ToHashSet();
        using var operation = new CancellationTokenSource();
        projectOperation = operation;
        var token = operation.Token;
        var lines = new ConcurrentQueue<string>();
        BuildOutput.Clear();
        ResetProblems();
        // Beside the name of the tab for as long as the build runs: how many of the projects are
        // done, where that is known, and an hourglass. "빌드 출력 (12/24) ⌛"
        int done = 0, total = isSolution ? 0 : 1;
        ShowProgress();
        buildRun = (action.ToString(), node.Name, solutionPath,
            configuration is null ? "" : $"{configuration.Name} | {configuration.Platform}", DateTime.Now);
        ShowBuildOutput();
        Status.Text = $"{node.Name} · {action} 실행 중…";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) =>
        {
            ShowProgress();
            DrainOutput();
        };
        timer.Start();
        try
        {
            var result = await Task.Run(() => isSolution
                ? SolutionBuild.RunAsync(action, solutionPath, configuration, lines.Enqueue, token, solution, unloaded,
                    (finished, all) =>
                    {
                        Volatile.Write(ref total, all);
                        Volatile.Write(ref done, finished);
                    })
                : ProjectBuild.RunAsync(action, project!.Path, solutionPath, configuration, lines.Enqueue, token));
            succeeded = result == 0;
            if (!closing)
                Status.Text = $"{node.Name} · {action} {(result == 0 ? "완료" : $"실패 ({result})")}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            lines.Enqueue(error.Message);
            if (!closing)
                Status.Text = $"{node.Name} · {action} 실패";
        }
        finally
        {
            timer.Stop();
            // What was built is looked at anew by "Go to Definition".
            MetadataSource.Forget();
            if (!closing)
            {
                BuildOutputTab.Content = "빌드 출력";
                DrainOutput();
                FinishProblems();
            }
            projectOperation = null;
        }
        return succeeded;

        void ShowProgress() => BuildOutputTab.Content = Volatile.Read(ref total) is > 0 and var all
            ? $"빌드 출력 ({Volatile.Read(ref done)}/{all}) ⌛" : "빌드 출력 ⌛";

        void DrainOutput()
        {
            var output = new StringBuilder();
            while (lines.TryDequeue(out var line))
            {
                output.AppendLine(line);
                NoteBuildLine(line);
            }
            if (output.Length == 0)
                return;

            BuildOutput.AppendText(output.ToString());
            BuildOutput.ScrollToEnd();
        }
    }

    private void ShowBuildOutput() => ShowBottomPane(findResults: false);

    // The pane under the editors holds the build output and the results of Find All.
    private void ShowBottomPane(bool findResults)
    {
        (findResults ? FindTab(shownFindPane) : BuildOutputTab).IsChecked = true;
        if (BuildOutputPane.Visibility == Visibility.Visible)
            return;

        BuildOutputRow.MinHeight = MinimumBuildOutputHeight;
        BuildOutputRow.Height = new GridLength(buildOutputHeight);
        BuildOutputSplitter.Visibility = Visibility.Visible;
        BuildOutputPane.Visibility = Visibility.Visible;
    }

    private void HideBuildOutput(object sender, RoutedEventArgs e)
    {
        buildOutputHeight = BuildOutputRow.ActualHeight;
        BuildOutputPane.Visibility = Visibility.Collapsed;
        BuildOutputSplitter.Visibility = Visibility.Collapsed;
        BuildOutputRow.MinHeight = 0;
        BuildOutputRow.Height = new GridLength(0);
    }

    private void AdjustBuildOutputLimit(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged)
            BuildOutputRow.MaxHeight = Math.Max(MinimumBuildOutputHeight, e.NewSize.Height - 125);
    }
}
