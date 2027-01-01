using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

// One row of the error list: an error or a warning of the build, or a project that failed to build.
internal sealed record BuildProblem(bool IsProject, string Code, string Message, string Project, string? File, int Line, int Column)
{
    public bool IsWarning { get; init; }
    public bool IsError => !IsProject && !IsWarning;
    public string Kind => IsProject ? "프로젝트" : IsWarning ? "경고" : "오류";

    // The projects the same error came from, in the order they reported it. Project names them all:
    // "Aries5, Aries7".
    public IReadOnlyList<string> Projects { get; init; } = Project.Length > 0 ? [Project] : [];

    // NETSDK1112: a runtime pack was not downloaded. NETSDK1064: a package was not found, as when it
    // was removed after the restore. Restoring the packages of the project settles both.
    public bool CanFix => !IsProject && (Code.Equals("NETSDK1112", StringComparison.OrdinalIgnoreCase) ||
                                         Code.Equals("NETSDK1064", StringComparison.OrdinalIgnoreCase) ||
                                         Code.Equals("NETSDK1147", StringComparison.OrdinalIgnoreCase) ||
                                         IsMissingAndroidSdk ||
                                         MissingSdk is not null);

    // The version of the .NET SDK a project could not be read without: the one its global.json asks
    // for and the dotnet command did not find. Empty when the command found no SDK at all, and the
    // version is to be chosen from the project. Null for any other row.
    public string? MissingSdk => Code != "LOAD" ? null
        : Message.Contains("A compatible .NET SDK was not found", StringComparison.Ordinal) &&
          Regex.Match(Message, @"Requested SDK version:\s*(\d+\.\d+\.\d+[0-9A-Za-z.\-]*)") is { Success: true } match
            ? match.Groups[1].Value
            : Message.Contains("No .NET SDKs were found", StringComparison.Ordinal) ||
              Message.Contains("A compatible .NET SDK was not found", StringComparison.Ordinal) ? "" : null;

    // What dotnet is told to do about the row: NETSDK1147 names workloads that are not installed.
    public string FixCommand => Code.Equals("NETSDK1147", StringComparison.OrdinalIgnoreCase) ? "workload restore" : "restore";

    // XA5300: the Android SDK directory was not found.
    public bool IsMissingAndroidSdk => !IsProject && Code.Equals("XA5300", StringComparison.OrdinalIgnoreCase);

    public string FixHint => MissingSdk switch
    {
        null when IsMissingAndroidSdk => "Android SDK를 내려받아 설치합니다. (InstallAndroidDependencies)",
        null => $"dotnet {FixCommand}를 실행합니다.",
        "" => "프로젝트에 맞는 .NET SDK를 내려받아 설치합니다.",
        var version => $".NET SDK {version}을 내려받아 설치합니다."
    };

    public bool IsOf(string project) => Projects.Contains(project, StringComparer.OrdinalIgnoreCase);

    public string Location => IsProject ? Project
        : File is null ? Project
        : $"{Project}{(Project.Length > 0 ? " · " : "")}{Path.GetFileName(File)}{(Line > 0 ? $"({Line},{Column})" : "")}";
}

public partial class MainWindow
{
    // file(line,col,…): error CODE: message [project] — as MSBuild and the compilers write it,
    // after the number of the project in a build of several at once.
    [GeneratedRegex(@"^(?:\s*\d+>)?\s*(?<origin>.*?)\s*:\s*(?:[A-Za-z]+\s+)?(?<severity>error|warning)\s*(?<code>[A-Za-z]+\d+)?\s*:\s*(?<message>.*?)(?:\s*\[(?<project>[^\[\]]+)\])?\s*$")]
    private static partial Regex ErrorLine();

    [GeneratedRegex(@"^(?<file>.+?)\((?<line>\d+)(?:,(?<column>\d+))?[^)]*\)$")]
    private static partial Regex ErrorOrigin();

    [GeneratedRegex(@"^\s*\d+>------ Build FAILED: Project: (?<name>.+?) ------\s*$")]
    private static partial Regex FailedProjectLine();

    // file(line,column) or file(line,column,endLine,endColumn) at the start of a line of the build output.
    [GeneratedRegex(@"^(?:\s*\d+>)?\s*(?<file>.+?)\((?<line>\d+),(?<column>\d+)(?:,(?<endLine>\d+),(?<endColumn>\d+))?\)\s*:.*?(?:\[(?<project>[^\[\]]+)\])?\s*$")]
    private static partial Regex OutputPlace();

    // A double click or Enter on a line of the build output that names a place in a file opens the
    // file there; a place with an end is selected up to it.
    private async void OpenBuildOutputLine(object sender, RoutedEventArgs e)
    {
        int index;
        if (e is MouseButtonEventArgs mouse)
            index = BuildOutput.GetCharacterIndexFromPoint(mouse.GetPosition(BuildOutput), snapToText: true);
        else if (e is KeyEventArgs { Key: Key.Enter })
            index = BuildOutput.CaretIndex;
        else
            return;
        if (index < 0 || BuildOutput.GetLineIndexFromCharacterIndex(index) is not (>= 0 and var row))
            return;
        // A web address in the output, such as where to download a tool that is missing, opens in the
        // browser: with Enter here, with a click by WebLinks.
        if (WebLinks.At(BuildOutput, index) is { } address)
        {
            e.Handled = true;
            if (e is KeyEventArgs && WebLinks.Open(address) is { } failure)
                Status.Text = failure;
            return;
        }
        // With "word wrap" a line of the output may be several of the box.
        if (WebLinks.LineAt(BuildOutput, index) is not { } text || OutputPlace().Match(text.TrimEnd()) is not { Success: true } match)
            return;

        var file = match.Groups["file"].Value.Trim();
        try
        {
            if (!Path.IsPathFullyQualified(file))
            {
                var project = match.Groups["project"].Value;
                var separator = project.IndexOf("::", StringComparison.Ordinal);
                if (separator > 0)
                    project = project[..separator];
                if (project.Length == 0)
                    return;
                file = Path.GetFullPath(file, Path.GetDirectoryName(project)!);
            }
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            return;
        }
        if (!File.Exists(file))
            return;

        e.Handled = true;
        if (await OpenPlainEditorAsync(file) is not { } tab)
            return;
        var document = tab.Editor.Document;
        var start = Offset(int.Parse(match.Groups["line"].Value), int.Parse(match.Groups["column"].Value));
        var end = match.Groups["endLine"].Success
            ? Offset(int.Parse(match.Groups["endLine"].Value), int.Parse(match.Groups["endColumn"].Value)) : start;
        Reveal(tab.Editor, start, Math.Max(0, end - start));

        int Offset(int line, int column)
        {
            var target = document.GetLineByNumber(Math.Clamp(line, 1, document.LineCount));
            return target.Offset + Math.Clamp(column - 1, 0, target.Length);
        }
    }

    private readonly ObservableCollection<BuildProblem> problems = [];
    private readonly List<string> failedProjects = [];
    // Where in the list each error and warning is, by what makes it the same as another.
    private readonly Dictionary<string, int> problemRows = new(StringComparer.OrdinalIgnoreCase);

    private bool markingProblems;

    // The errors of the list are marked in the editors of their files; once for all that a build
    // adds in one go.
    private void MarkProblemsSoon()
    {
        if (markingProblems)
            return;
        markingProblems = true;
        Dispatcher.BeginInvoke(() =>
        {
            markingProblems = false;
            if (closing)
                return;
            ProblemSquiggles.Set([.. problems.Where(item => item.IsError && item.File is not null && item.Line > 0)
                .Select(item => new ProblemSquiggles.Problem(item.File!, item.Line, item.Column, item.Message))]);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    // The list goes with the solution or folder, as the open files do. Not while a build is
    // filling it, and not the rows of projects that could not be read, which are found again.
    private void SaveProblems(string workspacePath)
    {
        if (projectOperation is not null)
            return;
        new ProblemsState(problemsSince, [.. problems.Where(item => item.Code != LoadProblemCode)
            .Select(item => new ProblemsState.Entry(item.IsProject, item.IsWarning, item.Code, item.Message, item.Project,
                [.. item.Projects], item.File, item.Line, item.Column))]).Save(workspacePath);
    }

    // The errors and warnings of the last build, as they were when the solution or folder was left.
    private void RestoreProblems(string workspacePath)
    {
        if (projectOperation is not null || ProblemsState.Read(workspacePath) is not { Problems.Length: > 0 } state)
            return;
        var kept = state.Problems.Where(entry => entry.Message is not null && entry.Project is not null && state.StillHolds(entry)).ToList();
        // A project that failed is listed for as long as one of its errors is.
        kept.RemoveAll(entry => entry.IsProject && !kept.Any(other => !other.IsProject && !other.IsWarning &&
            (other.Projects ?? []).Contains(entry.Project, StringComparer.OrdinalIgnoreCase)));
        if (kept.Count == 0)
            return;
        ErrorList.ItemsSource ??= problems;
        problemsSince = state.Saved;
        var first = 0;
        foreach (var entry in kept)
        {
            var problem = new BuildProblem(entry.IsProject, entry.Code ?? "", entry.Message, entry.Project, entry.File, entry.Line, entry.Column)
            {
                IsWarning = entry.IsWarning, Projects = entry.Projects ?? []
            };
            // The projects that failed go first, before the rows of projects that could not be read.
            if (entry.IsProject)
                problems.Insert(first++, problem);
            else
                problems.Add(problem);
        }
        ShowProblemSummary();
    }

    // When the list was begun, which is when the build it is of began: a file written after
    // that is not the one the build read.
    private DateTime problemsSince = DateTime.UtcNow;

    private void ResetProblems()
    {
        problemsSince = DateTime.UtcNow;
        problems.Clear();
        failedProjects.Clear();
        problemRows.Clear();
        ErrorList.ItemsSource ??= problems;
        FilterProblems(ErrorList, new RoutedEventArgs());
        ShowLoadProblems();
        ShowProblemSummary();
    }

    // Takes the errors out of a line of the build output. The same error is written more than
    // once, where it happens and in the summary at the end; it is listed once.
    private void NoteBuildLine(string line)
    {
        if (FailedProjectLine().Match(line) is { Success: true } failure)
        {
            if (!failedProjects.Contains(failure.Groups["name"].Value, StringComparer.OrdinalIgnoreCase))
                failedProjects.Add(failure.Groups["name"].Value);
            return;
        }
        if (ErrorLine().Match(line) is not { Success: true } match)
            return;

        var origin = match.Groups["origin"].Value;
        var projectPath = match.Groups["project"].Value;
        // A project built for several frameworks names the one in question after its path.
        var separator = projectPath.IndexOf("::", StringComparison.Ordinal);
        if (separator > 0)
            projectPath = projectPath[..separator];
        string? file = null;
        int row = 0, column = 0;
        if (ErrorOrigin().Match(origin) is { Success: true } place)
        {
            file = place.Groups["file"].Value;
            row = int.Parse(place.Groups["line"].Value);
            column = place.Groups["column"].Success ? int.Parse(place.Groups["column"].Value) : 1;
        }
        else if (origin.IndexOfAny(Path.GetInvalidPathChars()) < 0 && Path.HasExtension(origin) && origin.Length > 0)
        {
            file = origin;
        }
        try
        {
            if (file is not null && !Path.IsPathFullyQualified(file) && projectPath.Length > 0)
                file = Path.GetFullPath(file, Path.GetDirectoryName(projectPath)!);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            file = null;
        }
        var project = projectPath.Length > 0 ? Path.GetFileNameWithoutExtension(projectPath)
            : file is not null && Path.GetExtension(file).EndsWith("proj", StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(file) : "";
        var problem = new BuildProblem(false, match.Groups["code"].Value, match.Groups["message"].Value, project, file, row, column)
        {
            IsWarning = match.Groups["severity"].Value == "warning"
        };
        // The same error of a file that several projects compile is one row that names them all.
        var key = $"{problem.IsWarning}|{file}|{row}|{column}|{problem.Code}|{problem.Message}";
        if (!problemRows.TryGetValue(key, out var index))
        {
            problemRows[key] = problems.Count;
            problems.Add(problem);
        }
        else if (project.Length > 0 && problems[index] is var same && !same.IsOf(project))
        {
            string[] all = [.. same.Projects, project];
            var selected = ErrorList.SelectedItems.Contains(same);
            problems[index] = same with { Project = string.Join(", ", all), Projects = all };
            if (selected)
                ErrorList.SelectedItems.Add(problems[index]);
        }
        else
            return;
        ShowProblemSummary();
    }

    // The projects that failed go first; the list is brought to the front when there is anything in it.
    private void FinishProblems()
    {
        var names = failedProjects.Concat(problems.Where(item => item.IsError).SelectMany(item => item.Projects))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        for (var index = 0; index < names.Count; index++)
        {
            var count = problems.Count(item => item.IsError && item.IsOf(names[index]));
            problems.Insert(index, new BuildProblem(true, "", count > 0 ? $"빌드 실패 · 오류 {count}개" : "빌드 실패", names[index], null, 0, 0));
        }
        ShowProblemSummary();
        // Warnings alone do not call for the list.
        if (problems.Any(item => !item.IsWarning))
        {
            ShowBottomPane(findResults: false);
            ErrorListTab.IsChecked = true;
        }
    }

    // What marks the row of a project that could not be read, in place of the code of an error.
    private const string LoadProblemCode = "LOAD";

    // A row for each project of the solution that could not be read, with the reason; a double click
    // opens the project file. Rows are only added: the list is emptied when a build begins, and
    // then they are put back, as the project is still unreadable.
    private void ShowLoadProblems()
    {
        if (activeSolution is not { } solution)
            return;
        ErrorList.ItemsSource ??= problems;
        var added = false;
        foreach (var project in solution.Projects)
        {
            if (project.IsUnloaded || project.Children is not [{ Icon: "!", PathHint: { } reason }] ||
                problems.Any(item => item.Code == LoadProblemCode && item.Project == project.Name))
                continue;
            problems.Add(new BuildProblem(false, LoadProblemCode, $"프로젝트를 읽을 수 없습니다: {reason.ReplaceLineEndings(" ")}",
                project.Name, project.SourceProject?.Path, 0, 0));
            added = true;
        }
        if (added)
            ShowProblemSummary();
    }

    private void ShowProblemSummary()
    {
        var errors = problems.Count(item => item.IsError);
        var warnings = problems.Count(item => item.IsWarning);
        var projects = problems.Count(item => item.IsProject);
        ErrorListTab.Content = errors + warnings > 0 ? $"Error List (E: {errors}, W: {warnings})" : "Error List";
        ErrorListSummary.Text = problems.Count == 0 ? "오류가 없습니다."
            : $"오류 {errors}개 · 경고 {warnings}개" + (projects > 0 ? $" · 빌드 실패한 프로젝트 {projects}개" : "");
    }

    // What the last build was: its action, what it was run on, the solution, the configuration and when.
    private (string Action, string Target, string Solution, string Configuration, DateTime Started)? buildRun;

    [GeneratedRegex(@"^\s*(?<number>\d+)>------ Build started: Project: (?<name>.+?)(?:, Configuration: .*)? ------\s*$")]
    private static partial Regex StartedProjectLine();

    // Puts what is known about the failed build of the project into a text file and shows it:
    // how it was run, its errors, and its part of the build output.
    private void ShowProjectBuildLog(string project)
    {
        var text = ComposeProjectBuildLog(project);
        try
        {
            var directory = Path.Combine(Path.GetTempPath(), "MyIDE", "build-logs");
            Directory.CreateDirectory(directory);
            var name = string.Concat(project.Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
            var file = Path.Combine(directory, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(file, text, new System.Text.UTF8Encoding(true));
            // uNote when the Start menu has it; a shortcut takes the file as the argument of its program.
            using var viewer = FindStartMenuShortcut("uNote") is { } shortcut
                ? System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(shortcut) { Arguments = $"{Quote}{file}{Quote}", UseShellExecute = true })
                : System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe") { Arguments = $"{Quote}{file}{Quote}", UseShellExecute = false });
            Status.Text = $"{project} · 빌드 정보: {file}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or InvalidOperationException)
        {
            MessageBox.Show(this, error.Message, "Error List", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private string ComposeProjectBuildLog(string project)
    {
        var all = BuildOutput.Text.ReplaceLineEndings("\n").Split('\n');
        // In a build of several projects at once the lines of this one carry its number.
        var number = all.Select(line => StartedProjectLine().Match(line))
            .FirstOrDefault(match => match.Success && StringComparer.OrdinalIgnoreCase.Equals(match.Groups["name"].Value, project))
            ?.Groups["number"].Value;
        var own = number is null ? all : all.Where(line => line.TrimStart().StartsWith(number + ">", StringComparison.Ordinal)).ToArray();
        var errors = problems.Where(item => item.IsError && item.IsOf(project)).ToList();

        var text = new System.Text.StringBuilder();
        text.AppendLine($"프로젝트: {project}");
        if (buildRun is { } run)
        {
            text.AppendLine($"실행: {run.Action} · {run.Target}");
            text.AppendLine($"솔루션: {run.Solution}");
            if (run.Configuration.Length > 0)
                text.AppendLine($"구성: {run.Configuration}");
            text.AppendLine($"시작 시각: {run.Started:yyyy-MM-dd HH:mm:ss}");
        }
        foreach (var command in own)
        {
            var at = command.IndexOf("> dotnet ", StringComparison.Ordinal);
            if (at < 0)
                at = command.IndexOf("> msbuild ", StringComparison.Ordinal);
            if (at < 0)
                continue;
            text.AppendLine($"명령: {command[(at + 2)..]}");
            // The command runs where the project or solution it is given is: the first quoted argument.
            var open = command.IndexOf(Quote);
            var close = open < 0 ? -1 : command.IndexOf(Quote, open + 1);
            if (close > open && Path.GetDirectoryName(command[(open + 1)..close]) is { Length: > 0 } directory)
                text.AppendLine($"Working Directory: {directory}");
        }
        text.AppendLine();
        text.AppendLine($"==== 오류 {errors.Count}개 ====");
        foreach (var error in errors)
            text.AppendLine($"{(error.File is null ? "" : $"{error.File}({error.Line},{error.Column}): ")}{error.Code}: {error.Message}");
        text.AppendLine();
        text.AppendLine(number is null ? "==== 빌드 로그 (전체) ====" : $"==== 빌드 로그 ({number}> {project}) ====");
        foreach (var line in own)
            text.AppendLine(line);
        return text.ToString();
    }

    // The shortcut of the program in the Start menu of the user or of everyone; null when there is none.
    private static string? FindStartMenuShortcut(string name)
    {
        foreach (var folder in new[] { Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu })
        {
            try
            {
                var root = Environment.GetFolderPath(folder);
                if (root.Length == 0 || !Directory.Exists(root))
                    continue;
                var found = Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                    .Where(file => Path.GetFileNameWithoutExtension(file).StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
                                   !Path.GetFileNameWithoutExtension(file).Contains("uninstall", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(file => Path.GetFileName(file).Length).FirstOrDefault();
                if (found is not null)
                    return found;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        return null;
    }

    // The selected rows as text, one line each in the order of the list, the columns apart by tabs:
    // kind, code, message, project, file, line, column.
    private void CopyProblems(object sender, RoutedEventArgs e)
    {
        var rows = ErrorList.Items.OfType<BuildProblem>().Where(ErrorList.SelectedItems.Contains)
            .Select(item => string.Join("\t", item.Kind, item.Code, item.Message, item.Project, item.File ?? "",
                item.Line > 0 ? item.Line.ToString() : "", item.Line > 0 ? item.Column.ToString() : "").TrimEnd('\t'))
            .ToArray();
        if (rows.Length == 0)
            return;

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, rows));
            Status.Text = $"Error List · {rows.Length}개 항목 복사";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Status.Text = "클립보드에 복사할 수 없습니다.";
        }
    }

    // "word wrap" beside Clear: long lines of the build output are wrapped at the width of the pane.
    private void WrapBuildOutputChanged(object sender, RoutedEventArgs e)
    {
        var wrap = WrapBuildOutput.IsChecked == true;
        BuildOutput.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        if (settings.WrapBuildOutput == wrap)
            return;
        settings = settings with { WrapBuildOutput = wrap };
        try
        {
            settings.Save(settingsPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = $"설정을 저장할 수 없습니다. · {error.Message}";
        }
    }

    // The check boxes over the list: which of the two kinds of rows it shows.
    private void FilterProblems(object sender, RoutedEventArgs e)
    {
        var (projects, errors) = (ShowProjectProblems.IsChecked == true, ShowErrorProblems.IsChecked == true);
        var warnings = ShowWarningProblems.IsChecked == true;
        ErrorList.Items.Filter = projects && errors && warnings ? null
            : item => item is BuildProblem problem && (problem.IsProject ? projects : problem.IsWarning ? warnings : errors);
        // The choice is kept for the next time the program runs.
        if (settings.ShowProjectProblems == projects && settings.ShowErrorProblems == errors &&
            settings.ShowWarningProblems == warnings)
            return;
        settings = settings with { ShowProjectProblems = projects, ShowErrorProblems = errors, ShowWarningProblems = warnings };
        try
        {
            settings.Save(settingsPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = $"설정을 저장할 수 없습니다. · {error.Message}";
        }
    }

    private async void ActivateProblem(object sender, RoutedEventArgs e)
    {
        if (e is KeyEventArgs { Key: Key.C } && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            CopyProblems(sender, e);
            return;
        }
        if (e is KeyEventArgs { Key: not Key.Enter })
            return;
        if (ErrorList.SelectedItem is BuildProblem { IsProject: true } failed)
        {
            e.Handled = true;
            ShowProjectBuildLog(failed.Project);
        }
        else if (ErrorList.SelectedItem is BuildProblem { IsProject: false } missing &&
                 missing.Code.Equals("MSB9008", StringComparison.OrdinalIgnoreCase))
        {
            e.Handled = true;
            SelectMissingReference(missing);
        }
        else if (ErrorList.SelectedItem is BuildProblem { File: { } file } problem && File.Exists(file))
        {
            e.Handled = true;
            // The file as the first of its projects has it is selected in the explorer and opened.
            if (FindFileOfProject(file, problem.Projects.FirstOrDefault()) is { } chain)
            {
                SelectExplorerChain(chain, focus: false);
                await OpenEditorAsync(file, chain[^1].SourceProject, chosen: true);
                if (closing)
                    return;
            }
            EditAt(file)(Math.Max(problem.Line, 1), Math.Max(problem.Column, 1));
        }
    }

    // MSB9008, "the referenced project does not exist": the file it names is one of MSBuild, so the
    // project the message speaks of is selected below "Dependencies" of the project that refers to it.
    private void SelectMissingReference(BuildProblem problem)
    {
        if (workspaceRoot is not { } root)
            return;
        // A search shows copies of the nodes: the tree itself is shown again first.
        if (ExplorerSearch.Text.Length > 0)
            ExplorerSearch.Text = "";
        if (ProjectChain([root]) is not { } chain)
        {
            Status.Text = $"{problem.Project} · 솔루션 탐색기에서 프로젝트를 찾지 못했습니다.";
            return;
        }
        if (chain[^1].Children.FirstOrDefault(node => node is { IsDependency: true, IsFolder: true }) is { } dependencies)
        {
            chain.Add(dependencies);
            // The message has the path as the project file wrote it; the file name is in it either way.
            var named = dependencies.Children.Where(node => node.PathHint is { } path &&
                problem.Message.Contains(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)).ToList();
            var reference = named.FirstOrDefault(node => node.HasError) ?? named.FirstOrDefault()
                ?? dependencies.Children.FirstOrDefault(node => node.HasError);
            if (reference is not null)
                chain.Add(reference);
        }
        var target = chain[^1];
        // After the double click, which would take the focus back to the list.
        Dispatcher.BeginInvoke(() =>
        {
            if (!closing && SelectExplorerChain(chain, focus: true))
                Status.Text = target is { IsDependency: true, IsFolder: false }
                    ? $"{target.Name} · 참조한 프로젝트가 없습니다. {target.PathHint}"
                    : $"{problem.Project} · Dependencies에서 해당 참조를 찾지 못했습니다.";
        }, System.Windows.Threading.DispatcherPriority.Input);

        List<ExplorerNode>? ProjectChain(List<ExplorerNode> nodes)
        {
            var node = nodes[^1];
            if (node.SourceProject is { } source && node.SolutionEntryId == source.Id)
                return problem.Projects.Contains(node.Name, StringComparer.OrdinalIgnoreCase) ? nodes : null;
            foreach (var child in node.Children)
            {
                if (ProjectChain([.. nodes, child]) is { } found)
                    return found;
            }
            return null;
        }
    }

    // The nodes from the root down to the file in the explorer: where the project of that name has
    // it, or else the first place it is in. null when the tree does not have the file.
    // With projectFiles the node of a project or solution counts as the node of its own file.
    private List<ExplorerNode>? FindFileOfProject(string file, string? project, Guid? projectId = null, bool projectFiles = false)
    {
        if (workspaceRoot is not { } root)
            return null;

        List<ExplorerNode>? first = null, owned = null;
        Search([root], false);
        return owned ?? first;

        void Search(List<ExplorerNode> chain, bool inProject)
        {
            var node = chain[^1];
            if (node.SourceProject is { } source && node.SolutionEntryId == source.Id)
                inProject = projectId is { } id ? source.Id == id : StringComparer.OrdinalIgnoreCase.Equals(node.Name, project);
            if ((IsFileNode(node) || projectFiles && !node.IsDependency && CanOpenInEditor(node)) &&
                StringComparer.OrdinalIgnoreCase.Equals(node.PathHint, file))
            {
                first ??= chain;
                if (inProject)
                    owned ??= chain;
            }
            foreach (var child in node.Children)
            {
                if (owned is null)
                    Search([.. chain, child], inProject);
            }
        }
    }
}
