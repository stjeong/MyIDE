using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace MyIDE;

// One match of Find All: where it is and the line it is on, cut into the text before, of and after it.
internal sealed record FindResult(string Path, string Group, int Offset, int Length, int Line, int Column,
    string Before, string Hit, string After)
{
    public string Position => $"{Line} : {Column}";
}

// Find in Files and Replace in Files (Ctrl+Shift+F).
public partial class MainWindow
{
    private const int MaximumFindResults = 5000;
    private FindReplaceWindow? findWindow;
    private bool openingFindResult;

    private void ShowFindInFiles()
    {
        findWindow ??= new FindReplaceWindow(findSettings, RunFindActionAsync) { Owner = this };
        string? suggestion = null;
        if (Keyboard.FocusedElement is DependencyObject focused &&
            AllTabs().Select(tab => tab.Tag).OfType<EditorTab>()
                .FirstOrDefault(tab => tab.Editor.TextArea == focused) is { } source)
        {
            var selected = source.Editor.SelectedText;
            if (selected.Length > 0 && !selected.Contains('\n'))
                suggestion = selected;
        }
        findWindow.Present(suggestion);
    }

    private Task RunFindActionAsync(FindAction action) => action switch
    {
        FindAction.Next => FindInFilesAsync(forward: true, skipFile: false),
        FindAction.Previous => FindInFilesAsync(forward: false, skipFile: false),
        FindAction.Skip => FindInFilesAsync(forward: true, skipFile: true),
        FindAction.All => FindAllAsync(),
        FindAction.Replace => ReplaceInFilesAsync(),
        _ => ReplaceAllAsync(confirm: true)
    };

    private EditorTab? ActiveEditor() => (EditorTabs.SelectedItem as TabItem)?.Tag as EditorTab;

    private void ReportFind(string message)
    {
        Status.Text = message;
        findWindow?.ShowMessage(message);
    }

    // The pattern and the files of the current Look in and File types, or null after saying what is missing.
    private (Regex Pattern, List<string> Files)? PrepareFind()
    {
        if (findWindow is not { } window)
            return null;
        if (findSettings.Text.Length == 0)
        {
            ReportFind("찾을 내용을 입력하세요.");
            return null;
        }
        if (findSettings.CreatePattern() is not { } pattern)
        {
            ReportFind("정규식이 올바르지 않습니다.");
            return null;
        }

        var active = ActiveEditor();
        List<string> files;
        if (window.Scope == FindLookIn.CurrentDocument)
            files = active is null ? [] : [active.Path];
        else
        {
            var all = SolutionFiles();
            if (window.Scope == FindLookIn.CurrentProject)
            {
                var project = active is null ? null : active.Project ?? FindProjectOf(active.Path);
                all = project is null ? [] : all.Where(file => file.Project == project).ToList();
            }
            var accepts = CreateFileFilter(window.FileTypeFilter);
            files = all.Select(file => file.Path).Where(accepts).ToList();
        }
        if (files.Count == 0)
        {
            ReportFind(window.Scope == FindLookIn.EntireSolution
                ? "찾을 파일이 없습니다. 솔루션이 열려 있는지와 File types를 확인하세요."
                : "찾을 파일이 없습니다. 편집 창에 열린 파일과 File types를 확인하세요.");
            return null;
        }
        return (pattern, files);
    }

    // "*.cs;*.xaml;!*\obj\*": a file must match one of the plain patterns, if there are any, and
    // none of those that start with "!". A pattern with a path separator is matched against the
    // whole path, any other against the file name.
    internal static Func<string, bool> CreateFileFilter(string specification)
    {
        var include = new List<(Regex Pattern, bool WholePath)>();
        var exclude = new List<(Regex Pattern, bool WholePath)>();
        foreach (var part in specification.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var negative = part.StartsWith('!');
            var glob = (negative ? part[1..] : part).Replace('/', '\\');
            if (glob.Length == 0)
                continue;
            var expression = "^" + Regex.Escape(glob).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
            (negative ? exclude : include).Add((new Regex(expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
                glob.Contains('\\')));
        }
        return path => (include.Count == 0 || include.Any(rule => Matches(rule, path))) &&
            !exclude.Any(rule => Matches(rule, path));

        static bool Matches((Regex Pattern, bool WholePath) rule, string path) =>
            rule.Pattern.IsMatch(rule.WholePath ? path : Path.GetFileName(path));
    }

    private static string? ReadText(string file)
    {
        try
        {
            return EditorFile.Decode(File.ReadAllBytes(file))?.Text;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static List<Match> MatchesIn(Regex pattern, string text)
    {
        try
        {
            return pattern.Matches(text).Where(match => match.Length > 0).ToList();
        }
        catch (RegexMatchTimeoutException)
        {
            return [];
        }
    }

    // Moves to the next or previous match, starting behind the selection of the active editor and
    // going on through the files in the order of the solution tree, around to where it started.
    private async Task FindInFilesAsync(bool forward, bool skipFile)
    {
        if (PrepareFind() is not var (pattern, files))
            return;

        var active = ActiveEditor();
        var index = active is null ? -1
            : files.FindIndex(file => StringComparer.OrdinalIgnoreCase.Equals(file, active.Path));
        // Each step is a file and the part of it that still counts: from an offset on, up to one, or all.
        var steps = new List<(string Path, int From, int Before)>();
        if (index < 0)
            steps.AddRange((forward ? files : Enumerable.Reverse(files)).Select(file => (file, 0, int.MaxValue)));
        else
        {
            var editor = active!.Editor;
            if (!skipFile)
                steps.Add(forward
                    ? (files[index], editor.SelectionStart + editor.SelectionLength, int.MaxValue)
                    : (files[index], 0, editor.SelectionStart));
            var others = files.Skip(index + 1).Concat(files.Take(index));
            steps.AddRange((forward ? others : others.Reverse()).Select(file => (file, 0, int.MaxValue)));
            steps.Add((files[index], 0, int.MaxValue));
        }

        var open = OpenTexts();
        ReportFind("찾는 중…");
        var found = await Task.Run(() =>
        {
            foreach (var (path, from, before) in steps)
            {
                if ((open.GetValueOrDefault(path) ?? ReadText(path)) is not { } text)
                    continue;
                var matches = MatchesIn(pattern, text).Where(match => match.Index >= from && match.Index < before);
                if ((forward ? matches.FirstOrDefault() : matches.LastOrDefault()) is { } match)
                    return (Path: path, match.Index, match.Length);
            }
            return default;
        });
        if (closing)
            return;
        if (found.Path is null)
        {
            ReportFind($"\"{findSettings.Text}\"을(를) 찾지 못했습니다.");
            return;
        }

        await ShowMatchAsync(found.Path, found.Index, found.Length);
        ReportFind("");
        Status.Text = found.Path;
        // The window keeps the keyboard, so Enter and F3 go on to the next match.
        if (findWindow is { IsVisible: true } window)
            window.Activate();
    }

    private async Task<EditorTab?> ShowMatchAsync(string path, int offset, int length)
    {
        await OpenEditorAsync(path, FindProjectOf(path));
        if (closing || FindEditor(path)?.Tag is not EditorTab opened)
            return null;

        Reveal(opened.Editor, offset, length);
        return opened;
    }

    private async Task FindAllAsync()
    {
        if (PrepareFind() is not var (pattern, files) || findWindow is not { } window)
            return;

        var open = OpenTexts();
        var root = WorkspacePath is { } solution ? Path.GetDirectoryName(solution) : null;
        ReportFind("찾는 중…");
        var (results, searched) = await Task.Run(() =>
        {
            var list = new List<FindResult>();
            var count = 0;
            foreach (var path in files)
            {
                if ((open.GetValueOrDefault(path) ?? ReadText(path)) is not { } text)
                    continue;
                count++;
                var group = root is null ? path : Path.GetRelativePath(root, path);
                // Matches come in order, so the line number is counted on from the previous one.
                int line = 1, counted = 0;
                foreach (var match in MatchesIn(pattern, text))
                {
                    if (list.Count >= MaximumFindResults)
                        return (list, count);
                    line += text.AsSpan(counted, match.Index - counted).Count('\n');
                    counted = match.Index;
                    list.Add(Describe(path, group, text, match, line));
                }
            }
            return (list, count);
        });
        if (closing)
            return;

        var options = string.Join(", ", new[]
        {
            findSettings.MatchCase ? "Match case" : null, findSettings.WholeWord ? "Whole word" : null,
            findSettings.UseRegex ? "Regular expressions" : null, window.ScopeName,
            window.Scope == FindLookIn.CurrentDocument || window.FileTypeFilter.Length == 0 ? null : $"\"{window.FileTypeFilter}\""
        }.OfType<string>());
        var lines = results.Select(result => (result.Path, result.Line)).Distinct().Count();
        var matchingFiles = results.Select(result => result.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        FindResultsSummary.Text = $"Find all \"{findSettings.Text}\", {options}  ·  Matching lines: {lines}  " +
            $"Matching files: {matchingFiles}  Total files searched: {searched}" +
            (results.Count >= MaximumFindResults ? $"  ·  처음 {MaximumFindResults}개만 표시합니다." : "");
        var view = new ListCollectionView(results);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FindResult.Group)));
        openingFindResult = true;
        FindResults.ItemsSource = view;
        FindResults.SelectedItem = null;
        openingFindResult = false;
        ShowBottomPane(findResults: true);
        ReportFind(results.Count == 0 ? $"\"{findSettings.Text}\"을(를) 찾지 못했습니다."
            : $"{matchingFiles}개 파일에서 {results.Count}개를 찾았습니다.");
    }

    private static FindResult Describe(string path, string group, string text, Match match, int line) =>
        Describe(path, group, text, (match.Index, match.Length), line);

    private static FindResult Describe(string path, string group, string text, (int Index, int Length) match, int line)
    {
        var start = match.Index == 0 ? 0 : text.LastIndexOf('\n', match.Index - 1) + 1;
        var end = text.IndexOfAny(['\r', '\n'], match.Index);
        if (end < 0)
            end = text.Length;
        var hitEnd = Math.Min(end, match.Index + match.Length);
        var before = text[start..match.Index].TrimStart();
        // Long lines are cut so that the match stays in sight.
        if (before.Length > 120)
            before = "…" + before[^120..];
        var after = text[hitEnd..end];
        if (after.Length > 200)
            after = after[..200] + "…";
        return new FindResult(path, group, match.Index, match.Length, line, match.Index - start + 1,
            before, text[match.Index..hitEnd], after);
    }

    // Selecting a result shows it; the list keeps the keyboard so the arrow keys walk through the results.
    private async void OpenFindResult(object sender, SelectionChangedEventArgs e)
    {
        if (openingFindResult || FindResults.SelectedItem is not FindResult result)
            return;

        await OpenFindResultAsync(result, focusEditor: false);
    }

    private async void ActivateFindResult(object sender, InputEventArgs e)
    {
        if (e is KeyEventArgs { Key: not Key.Enter } || FindResults.SelectedItem is not FindResult result)
            return;

        e.Handled = true;
        await OpenFindResultAsync(result, focusEditor: true);
    }

    private async Task OpenFindResultAsync(FindResult result, bool focusEditor)
    {
        if (!File.Exists(result.Path))
        {
            Status.Text = $"파일이 없습니다. · {result.Path}";
            return;
        }
        if (await ShowMatchAsync(result.Path, result.Offset, result.Length) is null)
            return;

        Status.Text = $"{result.Path} · {result.Line}행 {result.Column}열";
        if (!focusEditor && ReferenceEquals(FindResults.SelectedItem, result) &&
            FindResults.ItemContainerGenerator.ContainerFromItem(result) is ListBoxItem item)
            item.Focus();
    }

    // Replaces the match that is selected in the active editor, then moves on to the next one.
    private async Task ReplaceInFilesAsync()
    {
        if (PrepareFind() is not var (pattern, files) || findWindow is not { } window)
            return;

        if (ActiveEditor() is { } active && active.Editor.SelectionLength > 0 &&
            files.Contains(active.Path, StringComparer.OrdinalIgnoreCase))
        {
            var editor = active.Editor;
            var match = MatchesIn(pattern, editor.Text).FirstOrDefault(match =>
                match.Index == editor.SelectionStart && match.Length == editor.SelectionLength);
            if (match is not null)
            {
                var replacement = Replacement(match, window.ReplaceText);
                editor.Document.Replace(match.Index, match.Length, replacement);
                editor.Select(match.Index + replacement.Length, 0);
            }
        }
        await FindInFilesAsync(forward: true, skipFile: false);
    }

    private string Replacement(Match match, string text) => findSettings.UseRegex ? match.Result(text) : text;

    // Open files are changed in their editors, where the change can be undone and still has to be
    // saved. The other files are rewritten on disk.
    private async Task ReplaceAllAsync(bool confirm)
    {
        if (PrepareFind() is not var (pattern, files) || findWindow is not { } window)
            return;

        var replaceWith = window.ReplaceText;
        var editors = AllTabs().Select(tab => tab.Tag).OfType<EditorTab>()
            .DistinctBy(tab => tab.Editor.Document)
            .ToDictionary(tab => tab.Path, StringComparer.OrdinalIgnoreCase);
        ReportFind("찾는 중…");
        var closed = files.Where(file => !editors.ContainsKey(file)).ToList();
        var onDisk = await Task.Run(() => closed
            .Select(path => (Path: path, File: ReadFile(path)))
            .Where(item => item.File is not null)
            .Select(item => (item.Path, File: item.File!, Count: MatchesIn(pattern, item.File!.Text).Count))
            .Where(item => item.Count > 0).ToList());
        if (closing)
            return;

        var inEditors = files.Where(editors.ContainsKey).Select(path => editors[path])
            .Select(tab => (Tab: tab, Count: MatchesIn(pattern, tab.Editor.Text).Count))
            .Where(item => item.Count > 0).ToList();
        var total = onDisk.Sum(item => item.Count) + inEditors.Sum(item => item.Count);
        var fileCount = onDisk.Count + inEditors.Count;
        if (total == 0)
        {
            ReportFind($"\"{findSettings.Text}\"을(를) 찾지 못했습니다.");
            return;
        }
        ReportFind("");
        if (confirm && MessageBox.Show(window,
                $"{fileCount}개 파일의 {total}곳을 바꿉니다.\n\n" +
                (onDisk.Count > 0 ? $"열려 있지 않은 {onDisk.Count}개 파일은 바로 저장되며 되돌릴 수 없습니다.\n" : "") +
                (inEditors.Count > 0 ? $"열려 있는 {inEditors.Count}개 파일은 편집 창에서 바뀌고 저장은 따로 해야 합니다.\n" : "") +
                "\n계속하시겠습니까?",
                "Replace in Files", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        foreach (var (tab, _) in inEditors)
        {
            var document = tab.Editor.Document;
            // One undo step per file, applied from the end so earlier offsets stay valid.
            using (document.RunUpdate())
            {
                foreach (var match in Enumerable.Reverse(MatchesIn(pattern, document.Text)))
                    document.Replace(match.Index, match.Length, Replacement(match, replaceWith));
            }
        }

        var regex = findSettings.UseRegex;
        var failed = await Task.Run(() =>
        {
            var errors = new List<string>();
            foreach (var (path, file, _) in onDisk)
            {
                try
                {
                    var text = pattern.Replace(file.Text, match => match.Length == 0 ? match.Value
                        : regex ? match.Result(replaceWith) : replaceWith);
                    File.WriteAllBytes(path, file.Encoding.GetPreamble().Concat(file.Encoding.GetBytes(text)).ToArray());
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                                  System.Text.EncoderFallbackException or RegexMatchTimeoutException)
                {
                    errors.Add($"{Path.GetFileName(path)}: {error.Message}");
                }
            }
            return errors;
        });
        if (closing)
            return;

        RefreshGitStatus();
        ReportFind(failed.Count == 0
            ? $"{fileCount}개 파일에서 {total}곳을 바꿨습니다."
            : $"{failed.Count}개 파일을 바꾸지 못했습니다. · {failed[0]}");

        static EditorFile? ReadFile(string path)
        {
            try
            {
                return EditorFile.Decode(File.ReadAllBytes(path));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private void SwitchBottomTab(object sender, RoutedEventArgs e)
    {
        if (FindResultsPane is null)
            return;

        var results = FindResultsTab.IsChecked == true;
        var debug = DebugTab.IsChecked == true;
        var errors = ErrorListTab.IsChecked == true;
        var breakpoints = BreakpointsTab.IsChecked == true;
        BreakpointsPane.Visibility = breakpoints ? Visibility.Visible : Visibility.Collapsed;
        FindResultsPane.Visibility = results ? Visibility.Visible : Visibility.Collapsed;
        DebugPane.Visibility = debug ? Visibility.Visible : Visibility.Collapsed;
        ErrorListPane.Visibility = errors ? Visibility.Visible : Visibility.Collapsed;
        BuildOutput.Visibility = results || debug || errors || breakpoints ? Visibility.Collapsed : Visibility.Visible;
        // What Clear empties: the build output and the find results.
        ClearBottomButton.Visibility = debug || errors || breakpoints ? Visibility.Collapsed : Visibility.Visible;
    }

    // Clear of the bottom pane: empties the output of the tab that is shown.
    private void ClearBottomPane(object sender, RoutedEventArgs e)
    {
        if (FindResultsTab.IsChecked == true)
        {
            FindResults.ItemsSource = null;
            FindResultsSummary.Text = "";
        }
        else if (BuildOutputTab.IsChecked == true)
        {
            BuildOutput.Clear();
        }
    }

    private void CloseFindWindow()
    {
        if (findWindow is null)
            return;

        findWindow.Ending = true;
        findWindow.Close();
        findWindow = null;
    }
}
