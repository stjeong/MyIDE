using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Threading;

namespace MyIDE;

// Ctrl+Shift+Q in a Python folder project: the Python of the run configuration in use compiles every
// Python file of the project without running it, so what is reported is what that version rejects.
public partial class MainWindow
{
    // Runs under Python 2 as well as 3. One line a finding: kind, file, line, column, message, tab separated.
    private const string PythonCheckScript = """
        import io, sys, warnings

        def text(value):
            if isinstance(value, bytes):
                value = value.decode("utf-8", "replace")
            elif not isinstance(value, type(u"")):
                value = u"%s" % (value,)
            return u" ".join(value.split())

        def out(*fields):
            data = (u"\t".join(text(field) for field in fields) + u"\n").encode("utf-8")
            getattr(sys.stdout, "buffer", sys.stdout).write(data)

        with io.open(sys.argv[1], encoding="utf-8") as listing:
            paths = [line.rstrip(u"\r\n") for line in listing if line.strip()]
        out(u"V", sys.version.split()[0], sys.executable)
        for path in paths:
            try:
                with io.open(path, "rb") as source:
                    code = source.read()
                with warnings.catch_warnings(record=True) as caught:
                    warnings.simplefilter("always")
                    compile(code, "<file>", "exec", 0, True)
                for warning in caught:
                    out(u"W", path, warning.lineno or 1, 1, warning.message)
            except SyntaxError as error:
                out(u"E", path, error.lineno or 1, error.offset or 1, error.msg)
            except Exception as error:
                out(u"E", path, 1, 1, error)
        """;

    private async void RunPythonCheck()
    {
        if (folderProject is not { Type: FolderProjectType.Python } project || projectOperation is not null || renaming)
            return;

        var root = project.Directory;
        var files = new List<string>();
        if (workspaceRoot is { } tree)
            Collect(tree);
        // What is checked is what is on disk, so unsaved changes are saved first.
        var saved = new HashSet<object>();
        foreach (var open in AllTabs().Select(tab => tab.Tag).OfType<EditorTab>().ToArray())
        {
            if (open.Editor.IsModified && saved.Add(open.Editor.Document) && !SaveEditorFile(open))
                return;
        }

        // The Python of the configuration in use; without one, the python of the PATH.
        var stored = RunConfigurations.Read(root);
        var configuration = stored.Items.FirstOrDefault(item => item.Name.Length > 0 && item.Name == stored.Selected);
        var python = LocalTool(project, configuration, RunEnvironments.Read(root).Current);

        using var operation = new CancellationTokenSource();
        projectOperation = operation;
        var token = operation.Token;
        var lines = new ConcurrentQueue<string>();
        var errors = 0;
        BuildOutput.Clear();
        ResetProblems();
        BuildOutputTab.Content = "빌드 출력 ⌛";
        buildRun = ("Build", project.Name, root, "", DateTime.Now);
        ShowBuildOutput();
        Status.Text = $"{project.Name} · 파이썬 문법 검사 중…";
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) => Drain();
        timer.Start();
        var work = Path.Combine(Path.GetTempPath(), "MyIDE", "pycheck-" + Guid.NewGuid().ToString("N"));
        try
        {
            lines.Enqueue($"> \"{python}\" 문법 검사: 파일 {files.Count}개  [{root}]" +
                          (configuration is null ? "" : $"  (구성: {configuration.Name})"));
            Directory.CreateDirectory(work);
            var script = Path.Combine(work, "check.py");
            var listing = Path.Combine(work, "files.txt");
            await File.WriteAllTextAsync(script, PythonCheckScript, new UTF8Encoding(false), token);
            await File.WriteAllLinesAsync(listing, files, new UTF8Encoding(false), token);
            var start = new ProcessStartInfo(python)
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            start.ArgumentList.Add(script);
            start.ArgumentList.Add(listing);
            var result = await Task.Run(async () =>
            {
                using var process = Process.Start(start) ?? throw new InvalidOperationException("python을 실행할 수 없습니다.");
                var output = ReadAsync(process.StandardOutput);
                var failures = ReadAsync(process.StandardError);
                try
                {
                    await process.WaitForExitAsync(token);
                    await Task.WhenAll(output, failures);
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
            Drain();
            lines.Enqueue(result == 0
                ? $"문법 검사 완료 · 파일 {files.Count}개, 오류 {errors}개"
                : $"문법 검사를 마치지 못했습니다 · 종료 코드 {result}");
            if (!closing)
                Status.Text = $"{project.Name} · 문법 검사 {(result != 0 ? $"실패 ({result})" : errors == 0 ? "완료: 오류 없음" : $"완료: 오류 {errors}개")}";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or IOException
            or UnauthorizedAccessException)
        {
            lines.Enqueue($"{python}: {error.Message}");
            if (!closing)
                Status.Text = $"{project.Name} · 문법 검사 실패";
        }
        finally
        {
            timer.Stop();
            try { Directory.Delete(work, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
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

        void Collect(ExplorerNode node)
        {
            foreach (var child in node.Children)
            {
                if (child.IsFolder)
                    Collect(child);
                else if (child.PathHint is { } path && (path.EndsWith(".py", StringComparison.OrdinalIgnoreCase) ||
                                                        path.EndsWith(".pyw", StringComparison.OrdinalIgnoreCase)))
                    files.Add(path);
            }
        }

        void Drain()
        {
            var output = new StringBuilder();
            while (lines.TryDequeue(out var line))
            {
                var fields = line.Split('\t');
                if (fields is ["V", var version, var executable])
                {
                    output.AppendLine($"Python {version}  ({executable})");
                    continue;
                }
                if (fields is not [("E" or "W") and var kind, var file, var row, var column, var message] ||
                    !int.TryParse(row, out var at) || !int.TryParse(column, out var offset))
                {
                    output.AppendLine(line);
                    continue;
                }
                var warning = kind == "W";
                if (!warning)
                    errors++;
                output.AppendLine($"{file}({at},{offset}): {(warning ? "warning" : "error")}: {message}");
                problems.Add(new BuildProblem(false, "", message, project.Name, file, at, Math.Max(1, offset)) { IsWarning = warning });
            }
            if (output.Length == 0)
                return;

            BuildOutput.AppendText(output.ToString());
            BuildOutput.ScrollToEnd();
            ShowProblemSummary();
        }
    }
}
