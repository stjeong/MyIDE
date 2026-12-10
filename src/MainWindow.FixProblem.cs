using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace MyIDE;

// "해결" beside an error of the list that a command is known to settle; for a project that needs
// a .NET SDK that is not installed, its installer. NETSDK1112, a runtime pack
// that was not downloaded, and NETSDK1064, a package that was not found: "dotnet restore" of the
// projects that reported it. NETSDK1147, workloads that are not installed: "dotnet workload restore".
public partial class MainWindow
{
    private async void FixProblem(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: BuildProblem { CanFix: true } problem } ||
            projectOperation is not null || renaming || closing)
            return;
        if (problem.MissingSdk is { } sdk)
        {
            if (sdk.Length == 0)
            {
                Status.Text = "설치할 .NET SDK 버전을 확인하는 중…";
                sdk = await LatestSdkAsync(problem.File) ?? "";
                if (sdk.Length == 0)
                {
                    Status.Text = "설치할 .NET SDK 버전을 확인할 수 없습니다.";
                    return;
                }
            }
            await InstallSdkAsync(sdk);
            return;
        }

        // "dotnet restore", or "dotnet workload restore" for workloads that are not installed.
        var command = "dotnet " + problem.FixCommand;

        // The projects the row names, or else the whole solution.
        var solution = activeSolution;
        var targets = problem.Projects
            .Select(name => solution?.Projects.FirstOrDefault(project =>
                StringComparer.OrdinalIgnoreCase.Equals(project.Name, name))?.SourceProject?.Path)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0 && problem.File is { } file &&
            Path.GetExtension(file).EndsWith("proj", StringComparison.OrdinalIgnoreCase) && File.Exists(file))
            targets.Add(file);
        if (targets.Count == 0 && solution?.Root.PathHint is { } solutionPath)
            targets.Add(solutionPath);
        if (targets.Count == 0)
        {
            Status.Text = $"{command}를 실행할 프로젝트를 찾을 수 없습니다.";
            return;
        }

        using var operation = new CancellationTokenSource();
        projectOperation = operation;
        var token = operation.Token;
        var lines = new ConcurrentQueue<string>();
        BuildOutputTab.Content = "빌드 출력 ⌛";
        ShowBuildOutput();
        Status.Text = $"{command} 실행 중…";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) => Drain();
        timer.Start();
        var failed = 0;
        try
        {
            foreach (var target in targets)
            {
                lines.Enqueue($"> {command} \"{target}\"");
                var start = new ProcessStartInfo("dotnet")
                {
                    WorkingDirectory = Path.GetDirectoryName(target)!, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
                if (!ProjectBuild.UseMsBuildServer)
                    start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
                foreach (var word in problem.FixCommand.Split(' '))
                    start.ArgumentList.Add(word);
                start.ArgumentList.Add(target);
                var result = await Task.Run(async () =>
                {
                    using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet을 실행할 수 없습니다.");
                    var output = ReadAsync(process.StandardOutput);
                    var errors = ReadAsync(process.StandardError);
                    try
                    {
                        await process.WaitForExitAsync(token);
                        await Task.WhenAll(output, errors);
                        return process.ExitCode;
                    }
                    catch (OperationCanceledException)
                    {
                        if (!process.HasExited)
                        {
                            try { process.Kill(entireProcessTree: true); }
                            catch (InvalidOperationException) when (process.HasExited) { }
                        }
                        throw;
                    }

                    async Task ReadAsync(StreamReader reader)
                    {
                        while (await reader.ReadLineAsync(token) is { } line)
                            lines.Enqueue(line);
                    }
                }, token);
                lines.Enqueue($"{command} · 종료 코드 {result}");
                if (result != 0)
                    failed++;
            }
            if (!closing)
                Status.Text = failed == 0 ? $"{command} 완료 · 다시 빌드하세요." : $"{command} 실패 ({failed}개)";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            lines.Enqueue(error.Message);
            if (!closing)
                Status.Text = $"{command} 실패";
        }
        finally
        {
            timer.Stop();
            if (!closing)
            {
                BuildOutputTab.Content = "빌드 출력";
                Drain();
            }
            projectOperation = null;
        }

        void Drain()
        {
            var output = new StringBuilder();
            while (lines.TryDequeue(out var line))
                output.AppendLine(line);
            if (output.Length == 0)
                return;
            if (BuildOutput.Text.Length > 0 && !BuildOutput.Text.EndsWith('\n'))
                output.Insert(0, Environment.NewLine);
            BuildOutput.AppendText(output.ToString());
            BuildOutput.ScrollToEnd();
        }
    }
}
