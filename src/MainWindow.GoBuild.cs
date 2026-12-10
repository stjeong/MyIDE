using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace MyIDE;

// Ctrl+Shift+Q in a Go folder project: "go build" from the root of the project, its output in the
// build output and what it reports in the error list.
public partial class MainWindow
{
    // main.go:5:2: undefined: x — the path as the build writes it, from where it ran.
    [GeneratedRegex(@"^(?<file>(?:[A-Za-z]:)?[^:]+\.go):(?<line>\d+)(?::(?<column>\d+))?:\s*(?<message>.*)$")]
    private static partial Regex GoProblemLine();

    private async void RunGoBuild()
    {
        if (folderProject is not { Type: FolderProjectType.Go } project || projectOperation is not null || renaming)
            return;

        var root = project.Directory;
        var go = GoLanguage.Executable;
        // All the packages of a module; without a module, the files of the root as one program.
        string[] arguments = File.Exists(Path.Combine(root, "go.mod"))
            ? ["build", "./..."]
            : ["build", .. Directory.EnumerateFiles(root, "*.go").Select(Path.GetFileName).OfType<string>()
                .Where(name => !name.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.OrdinalIgnoreCase)];

        using var operation = new CancellationTokenSource();
        projectOperation = operation;
        var token = operation.Token;
        var lines = new ConcurrentQueue<string>();
        BuildOutput.Clear();
        ResetProblems();
        BuildOutputTab.Content = "빌드 출력 ⌛";
        buildRun = ("Build", project.Name, root, "", DateTime.Now);
        ShowBuildOutput();
        Status.Text = $"{project.Name} · go build 실행 중…";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) => Drain();
        timer.Start();
        try
        {
            lines.Enqueue($"> go {string.Join(' ', arguments)}  [{root}]");
            var start = new ProcessStartInfo(go)
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            var result = await Task.Run(async () =>
            {
                using var process = Process.Start(start) ?? throw new InvalidOperationException("go를 실행할 수 없습니다.");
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
            lines.Enqueue($"go build · 종료 코드 {result}");
            if (!closing)
                Status.Text = $"{project.Name} · go build {(result == 0 ? "완료" : $"실패 ({result})")}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            lines.Enqueue(error.Message);
            if (!closing)
                Status.Text = $"{project.Name} · go build 실패";
        }
        finally
        {
            timer.Stop();
            if (!closing)
            {
                BuildOutputTab.Content = "빌드 출력";
                Drain();
                ShowProblemSummary();
                if (problems.Count > 0)
                {
                    ShowBottomPane(findResults: false);
                    ErrorListTab.IsChecked = true;
                }
            }
            projectOperation = null;
        }

        void Drain()
        {
            var output = new StringBuilder();
            while (lines.TryDequeue(out var line))
            {
                output.AppendLine(line);
                if (GoProblemLine().Match(line) is not { Success: true } match)
                    continue;
                string file;
                try { file = Path.GetFullPath(match.Groups["file"].Value, root); }
                catch (Exception error) when (error is ArgumentException or NotSupportedException) { continue; }
                problems.Add(new BuildProblem(false, "", match.Groups["message"].Value, project.Name, file,
                    int.Parse(match.Groups["line"].Value),
                    match.Groups["column"].Success ? int.Parse(match.Groups["column"].Value) : 1));
            }
            if (output.Length == 0)
                return;

            BuildOutput.AppendText(output.ToString());
            BuildOutput.ScrollToEnd();
            ShowProblemSummary();
        }
    }
}
