using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using ICSharpCode.AvalonEdit;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace MyIDE;

// Shift+F12: where the name at the caret is used, listed in the find results. The name is looked
// for as a whole word in the files of the same language; in C# only where it is an identifier, so
// not in comments or strings. Nothing tells apart two things that have the same name.
public partial class MainWindow
{
    // In C# the uses are those the compiler binds to the same symbol: another member of the same
    // name is left out. Names that cannot be bound are listed apart, as not confirmed.
    private async Task FindCSharpReferencesAsync(TextEditor editor, string path)
    {
        navigation?.Cancel();
        using var request = new CancellationTokenSource();
        navigation = request;
        var token = request.Token;
        var project = ProjectOf(editor, path);
        var open = OpenTexts();
        var files = SolutionFiles().Where(file => IsCSharp(file.Path))
            .Select(file => new CodeNavigation.SourceFile(file.Path, open.GetValueOrDefault(file.Path))).ToArray();
        var root = WorkspacePath is { } workspace ? (Directory.Exists(workspace) ? workspace : Path.GetDirectoryName(workspace)) : null;
        string[] symbols = [];
        Status.Text = "사용처를 찾는 중…";
        try
        {
            if (project is not null && projectSymbols.TryGetValue(project, out var evaluated))
                symbols = await evaluated.WaitAsync(token);
            var found = await CodeNavigation.FindReferencesAsync(path, editor.Text, editor.CaretOffset, files, symbols, token);
            if (closing || token.IsCancellationRequested)
                return;
            if (found.Name is not { } name)
            {
                Status.Text = found.Message ?? "";
                return;
            }

            var results = await Task.Run(() => found.Found
                .OrderBy(use => use.Sure ? 0 : 1).ThenBy(use => use.Path, StringComparer.OrdinalIgnoreCase).ThenBy(use => use.Start)
                .Take(MaximumFindResults)
                .Select(use => Describe(use.Path,
                    (root is null ? use.Path : Path.GetRelativePath(root, use.Path)) + (use.Sure ? "" : "  (확인되지 않음)"),
                    use.Text, (use.Start, use.Length), use.Text.AsSpan(0, use.Start).Count('\n') + 1))
                .ToList(), token);
            var sure = found.Found.Count(use => use.Sure);
            FindResultsSummary.Text = $"Find references \"{name}\"" + (found.Kind is null ? "" : $" ({found.Kind})") +
                $"  ·  References: {sure}" + (found.Found.Count > sure ? $"  확인되지 않음: {found.Found.Count - sure}" : "") +
                $"  Total files searched: {found.Searched}" + (found.Message is null ? "" : $"  ·  {found.Message}") +
                (found.Found.Count > MaximumFindResults ? $"  ·  처음 {MaximumFindResults}개만 표시합니다." : "");
            var view = new ListCollectionView(results);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FindResult.Group)));
            openingFindResult = true;
            FindResults.ItemsSource = view;
            FindResults.SelectedItem = null;
            openingFindResult = false;
            ShowBottomPane(findResults: true);
            Status.Text = found.Found.Count == 0 ? $"\"{name}\"을(를) 사용하는 곳을 찾지 못했습니다."
                : $"\"{name}\" · 참조 {sure}곳" + (found.Found.Count > sure ? $", 확인되지 않음 {found.Found.Count - sure}곳" : "");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (navigation == request)
                navigation = null;
        }
    }

    private async Task FindReferencesAsync(TextEditor editor, string path, Func<string, bool> handles)
    {
        if (IsCSharp(path))
        {
            await FindCSharpReferencesAsync(editor, path);
            return;
        }
        var source = editor.Text;
        int start = Math.Min(editor.CaretOffset, source.Length), end = start;
        while (start > 0 && IsNamePart(source[start - 1]))
            start--;
        while (end < source.Length && IsNamePart(source[end]))
            end++;
        var name = source[start..end];
        if (name.Length == 0 || char.IsDigit(name[0]))
        {
            Status.Text = "커서 위치에 이름이 없습니다.";
            return;
        }

        navigation?.Cancel();
        using var request = new CancellationTokenSource();
        navigation = request;
        var token = request.Token;
        var open = OpenTexts();
        var files = SolutionFiles().Select(file => file.Path).Where(handles).ToList();
        if (!files.Contains(path, StringComparer.OrdinalIgnoreCase))
            files.Add(path);
        var root = WorkspacePath is { } workspace ? (Directory.Exists(workspace) ? workspace : Path.GetDirectoryName(workspace)) : null;
        var csharp = IsCSharp(path);
        // In C and C++ a use is the name as a word of the code: not in a comment, nor in a string.
        var cpp = CppEditorSupport.Handles(path);
        var pattern = new Regex($@"(?<![\w]){Regex.Escape(name)}(?![\w])", RegexOptions.CultureInvariant);
        Status.Text = $"\"{name}\"의 사용처를 찾는 중…";
        try
        {
            var (results, searched) = await Task.Run(() =>
            {
                var list = new List<FindResult>();
                var count = 0;
                foreach (var file in files)
                {
                    token.ThrowIfCancellationRequested();
                    if ((open.GetValueOrDefault(file) ?? ReadText(file)) is not { } text)
                        continue;
                    count++;
                    if (!text.Contains(name, StringComparison.Ordinal))
                        continue;
                    HashSet<int>? identifiers = null;
                    if (csharp)
                    {
                        identifiers = CSharpSyntaxTree.ParseText(text, cancellationToken: token).GetRoot(token)
                            .DescendantTokens(descendIntoTrivia: false)
                            .Where(found => found.IsKind(SyntaxKind.IdentifierToken) && found.ValueText == name)
                            .Select(found => found.Text.StartsWith('@') ? found.SpanStart + 1 : found.SpanStart).ToHashSet();
                    }
                    else if (cpp)
                    {
                        identifiers = CppLexer.Read(text)
                            .Where(found => found.Kind == CppTokenKind.Name && found.Length == name.Length &&
                                            string.CompareOrdinal(text, found.Start, name, 0, name.Length) == 0)
                            .Select(found => found.Start).ToHashSet();
                    }
                    var group = root is null ? file : Path.GetRelativePath(root, file);
                    int line = 1, counted = 0;
                    foreach (Match match in pattern.Matches(text))
                    {
                        if (identifiers is not null && !identifiers.Contains(match.Index))
                            continue;
                        if (list.Count >= MaximumFindResults)
                            return (list, count);
                        line += text.AsSpan(counted, match.Index - counted).Count('\n');
                        counted = match.Index;
                        list.Add(Describe(file, group, text, match, line));
                    }
                }
                return (list, count);
            }, token);
            if (closing || token.IsCancellationRequested)
                return;

            var matchingFiles = results.Select(result => result.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            FindResultsSummary.Text = $"Find references \"{name}\"  ·  Matches: {results.Count}  Matching files: {matchingFiles}  " +
                $"Total files searched: {searched}" +
                (results.Count >= MaximumFindResults ? $"  ·  처음 {MaximumFindResults}개만 표시합니다." : "");
            var view = new ListCollectionView(results);
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FindResult.Group)));
            openingFindResult = true;
            FindResults.ItemsSource = view;
            FindResults.SelectedItem = null;
            openingFindResult = false;
            ShowBottomPane(findResults: true);
            Status.Text = results.Count == 0 ? $"\"{name}\"을(를) 사용하는 곳을 찾지 못했습니다."
                : $"\"{name}\" · {matchingFiles}개 파일에서 {results.Count}곳";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (navigation == request)
                navigation = null;
        }

        static bool IsNamePart(char character) => char.IsLetterOrDigit(character) || character == '_';
    }

    // "보기" → "도구 창": shows the pane at the bottom with the tab of the menu item in front.
    private void ShowToolWindow(object sender, RoutedEventArgs e)
    {
        if ((sender as MenuItem)?.Tag is "Breakpoints")
        {
            ShowBreakpoints();
            return;
        }
        var tab = (sender as MenuItem)?.Tag switch
        {
            "Errors" => ErrorListTab, "Find" => FindResultsTab, "Find2" => FindResultsTab2, "Find3" => FindResultsTab3, "Debug" => DebugTab, _ => BuildOutputTab
        };
        ShowBottomPane(findResults: false);
        tab.IsChecked = true;
    }
}
