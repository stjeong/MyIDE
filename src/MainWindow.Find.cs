using System.IO;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Input;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;

namespace MyIDE;

// Go to definition (F12) and find (Ctrl+F) for every text pane: editors and both panes of a diff.
public partial class MainWindow
{
    private readonly FindSettings findSettings = new();
    private readonly ConditionalWeakTable<TextEditor, FindPanel> findPanels = [];
    private CancellationTokenSource? navigation;

    // path is the file the pane shows, also when the pane holds an older version of it.
    private void AttachEditorKeys(TextEditor editor, string path)
    {
        TrackPlaces(editor, path);
        editor.PreviewKeyDown += async (_, e) =>
        {
            var modifiers = Keyboard.Modifiers;
            // Reached only in a detached tab; in the main window the window itself takes the key.
            if (HandlePlaceKey(e))
                return;
            if (e.Key == Key.Delete && modifiers == ModifierKeys.None && JoinBlankLine(editor))
                e.Handled = true;
            else if (e.Key == Key.F12 && modifiers == ModifierKeys.Shift &&
                     (IsCSharp(path) || PythonEditorSupport.Handles(path) || GoEditorSupport.Handles(path) ||
                      CppEditorSupport.Handles(path)))
            {
                e.Handled = true;
                await FindReferencesAsync(editor, path, IsCSharp(path) ? IsCSharp
                    : PythonEditorSupport.Handles(path) ? PythonEditorSupport.Handles
                    : GoEditorSupport.Handles(path) ? GoEditorSupport.Handles : CppEditorSupport.Handles);
            }
            else if (e.Key == Key.F12 && modifiers == ModifierKeys.None && IsCSharp(path))
            {
                e.Handled = true;
                await GoToDefinitionAsync(editor, path);
            }
            else if (e.Key == Key.F12 && modifiers == ModifierKeys.None && PythonEditorSupport.Handles(path))
            {
                e.Handled = true;
                await GoToTextDefinitionAsync(editor, path, PythonEditorSupport.Handles, PythonNavigation.Find);
            }
            else if (e.Key == Key.F12 && modifiers == ModifierKeys.None && GoEditorSupport.Handles(path))
            {
                e.Handled = true;
                await GoToTextDefinitionAsync(editor, path, GoEditorSupport.Handles, GoNavigation.Find);
            }
            else if (e.Key == Key.F12 && modifiers == ModifierKeys.None && CppEditorSupport.Of(editor) is { } cpp)
            {
                e.Handled = true;
                Status.Text = "정의를 찾는 중…";
                var target = await cpp.FindDefinitionAsync();
                if (closing)
                    return;
                if (target is null)
                    Status.Text = "정의를 찾을 수 없습니다.";
                else
                    await ShowDefinitionAsync(editor, path, target.Path, target.Start, target.Length);
            }
            else if (e.Key == Key.F && modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
            {
                // Reached only in a detached tab; in the main window the window itself takes the key.
                e.Handled = true;
                ShowFindInFiles();
            }
            else if (e.Key == Key.F && modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                FindPanelOf(editor, path).Open(fromEditor: true);
            }
            else if (e.Key == Key.F3 && modifiers is ModifierKeys.None or ModifierKeys.Shift &&
                     findSettings.Text.Length > 0)
            {
                e.Handled = true;
                await FindPanelOf(editor, path).FindAsync(forward: modifiers == ModifierKeys.None);
            }
        };
        // Not the preview: a completion list that is open takes Escape first.
        editor.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && findPanels.TryGetValue(editor, out var panel) && panel.IsOpen)
            {
                e.Handled = true;
                panel.Close();
            }
        };
    }

    // Delete at the end of a line joins the next line to it. A next line of nothing but spaces
    // and tabs is taken as empty: it goes altogether instead of leaving its blanks behind the caret.
    private static bool JoinBlankLine(TextEditor editor)
    {
        var document = editor.Document;
        if (editor.IsReadOnly || editor.SelectionLength > 0 || !editor.TextArea.IsKeyboardFocused)
            return false;

        var line = document.GetLineByOffset(editor.CaretOffset);
        if (editor.CaretOffset != line.EndOffset || line.NextLine is not { Length: > 0 } next ||
            !string.IsNullOrWhiteSpace(document.GetText(next)))
            return false;

        document.Remove(line.EndOffset, next.EndOffset - line.EndOffset);
        return true;
    }

    private FindPanel FindPanelOf(TextEditor editor, string path) => findPanels.GetValue(editor,
        key => new FindPanel(key, findSettings, forward => FindInOtherFilesAsync(key, path, forward)));

    private ProjectSource? ProjectOf(TextEditor editor, string path) =>
        AllTabs().Select(tab => tab.Tag).OfType<EditorTab>().FirstOrDefault(tab => tab.Editor == editor)?.Project
        ?? FindProjectOf(path);

    // The text files of the solution in the order of the tree, with the project each belongs to.
    private List<(string Path, ProjectSource? Project)> SolutionFiles()
    {
        var files = new List<(string, ProjectSource?)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (workspaceRoot is { } root)
            Collect(root);
        return files;

        void Collect(ExplorerNode node)
        {
            // The headers below "External Dependencies" are no files of the solution.
            if (node.IsExternal)
                return;
            if (IsFileNode(node) && seen.Add(node.PathHint!))
                files.Add((node.PathHint!, node.SourceProject));
            foreach (var child in node.Children)
                Collect(child);
        }
    }

    // What the open editors hold, which is newer than the files while there are unsaved changes.
    private Dictionary<string, string> OpenTexts()
    {
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tab in AllTabs().Select(tab => tab.Tag).OfType<EditorTab>())
            texts.TryAdd(tab.Path, tab.Editor.Text);
        return texts;
    }

    private async Task GoToDefinitionAsync(TextEditor editor, string path)
    {
        navigation?.Cancel();
        using var request = new CancellationTokenSource();
        navigation = request;
        var project = ProjectOf(editor, path);
        var open = OpenTexts();
        var sources = SolutionFiles().Where(file => IsCSharp(file.Path))
            .ToLookup(file => project is not null && file.Project == project,
                file => new CodeNavigation.SourceFile(file.Path, open.GetValueOrDefault(file.Path)));
        string[] symbols = [];
        Status.Text = "정의를 찾는 중…";
        try
        {
            if (project is not null && projectSymbols.TryGetValue(project, out var evaluated))
                symbols = await evaluated.WaitAsync(request.Token);
            var result = await CodeNavigation.FindAsync(path, editor.Text, editor.CaretOffset,
                sources[true].ToArray(), sources[false].ToArray(), symbols, request.Token);
            if (closing || request.IsCancellationRequested)
                return;
            if (result.Target is not { } target)
            {
                Status.Text = result.Message ?? "";
                return;
            }

            await ShowDefinitionAsync(editor, path, target.Path, target.Start, target.Length);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (navigation == request)
                navigation = null;
        }
    }

    // Selects a definition that was found from a pane: in the pane itself if it is an editor of the
    // same file, otherwise in an editor tab of the file.
    private async Task ShowDefinitionAsync(TextEditor editor, string path, string targetPath, int start, int length)
    {
        var destination = editor;
        // From a diff the definition always opens in an editor tab of its own, never in the diff.
        var inDiff = !AllTabs().Any(tab => tab.Content is not DiffView && tab.Tag is EditorTab plain && plain.Editor == editor);
        if (inDiff || !StringComparer.OrdinalIgnoreCase.Equals(targetPath, path))
        {
            var name = StringComparer.OrdinalIgnoreCase.Equals(targetPath, path) && start + length <= editor.Document.TextLength
                ? editor.Document.GetText(start, length) : null;
            if (await OpenPlainEditorAsync(targetPath) is not { } opened)
                return;
            destination = opened.Editor;
            // A pane with an older version has other offsets than the file: take the same name nearest to it.
            if (name is { Length: > 0 } && editor.Document != destination.Document)
                start = Nearest(destination.Text, name, start);
        }
        Reveal(destination, start, length);
        Status.Text = $"{targetPath} · {destination.Document.GetLocation(destination.SelectionStart).Line}행";
    }

    // F12 in a Python or Go file: an editor, or either pane of a diff. handles: which files of the
    // project are of the language. find: looks the definition up in their text.
    private async Task GoToTextDefinitionAsync(TextEditor editor, string path, Func<string, bool> handles,
        Func<string, string, int, IReadOnlyList<string>, Func<string, string?>, PythonNavigation.Target?> find)
    {
        navigation?.Cancel();
        using var request = new CancellationTokenSource();
        navigation = request;
        var open = OpenTexts();
        var files = SolutionFiles().Select(file => file.Path).Where(handles).ToList();
        if (!files.Contains(path, StringComparer.OrdinalIgnoreCase))
            files.Add(path);
        var (text, caret) = (editor.Text, editor.CaretOffset);
        Status.Text = "정의를 찾는 중…";
        try
        {
            var target = await Task.Run(() => find(path, text, caret, files, file =>
            {
                request.Token.ThrowIfCancellationRequested();
                if (open.TryGetValue(file, out var edited))
                    return edited;
                try { return File.ReadAllText(file); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
            }), request.Token);
            if (closing || request.IsCancellationRequested)
                return;
            if (target is null)
                Status.Text = "정의를 찾을 수 없습니다.";
            else
                await ShowDefinitionAsync(editor, path, target.Path, target.Start, target.Length);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (navigation == request)
                navigation = null;
        }
    }

    private static int Nearest(string text, string name, int offset)
    {
        var best = -1;
        for (var at = text.IndexOf(name, StringComparison.Ordinal); at >= 0;
             at = text.IndexOf(name, at + 1, StringComparison.Ordinal))
        {
            var whole = (at == 0 || !IsNamePart(text[at - 1])) &&
                (at + name.Length == text.Length || !IsNamePart(text[at + name.Length]));
            if (whole && (best < 0 || Math.Abs(at - offset) < Math.Abs(best - offset)))
                best = at;
        }
        return best < 0 ? Math.Min(offset, text.Length) : best;

        static bool IsNamePart(char character) => char.IsLetterOrDigit(character) || character == '_';
    }

    // Opens the file in an editor tab, also when a diff of it is open.
    private async Task<EditorTab?> OpenPlainEditorAsync(string path)
    {
        await OpenEditorAsync(path, FindProjectOf(path));
        return closing ? null : FindEditorTab(path)?.Tag as EditorTab;
    }

    // Selects a piece of text and brings it into view. A tab that was opened a moment ago is only
    // laid out afterwards, so the scrolling is repeated then.
    private void Reveal(TextEditor editor, int start, int length)
    {
        start = Math.Clamp(start, 0, editor.Document.TextLength);
        length = Math.Clamp(length, 0, editor.Document.TextLength - start);
        editor.Select(start, length);
        var location = editor.Document.GetLocation(start);
        editor.ScrollTo(location.Line, location.Column);
        Dispatcher.BeginInvoke(() => editor.ScrollTo(location.Line, location.Column), DispatcherPriority.Loaded);
        Keyboard.Focus(editor.TextArea);
    }

    // Continues a search of the project or the solution in the file after (or before) this one
    // that has a match, and opens it there. False when no other file has one.
    private async Task<bool> FindInOtherFilesAsync(TextEditor editor, string path, bool forward)
    {
        if (FindPanelOf(editor, path).CreatePattern() is not { } pattern)
            return false;

        var files = SolutionFiles();
        if (findSettings.Scope == FindScope.CurrentProject)
        {
            var project = ProjectOf(editor, path);
            files = project is null ? [] : files.Where(file => file.Project == project).ToList();
        }
        var paths = files.Select(file => file.Path).ToList();
        var index = paths.FindIndex(file => StringComparer.OrdinalIgnoreCase.Equals(file, path));
        // Starting behind this file and ending in front of it.
        var order = index < 0 ? paths : paths.Skip(index + 1).Concat(paths.Take(index)).ToList();
        if (!forward)
            order.Reverse();
        if (order.Count == 0)
            return false;

        var open = OpenTexts();
        Status.Text = "다른 파일에서 찾는 중…";
        var found = await Task.Run(() =>
        {
            foreach (var file in order)
            {
                if ((open.GetValueOrDefault(file) ?? Read(file)) is not { } text)
                    continue;
                try
                {
                    var matches = pattern.Matches(text).Where(match => match.Length > 0);
                    if ((forward ? matches.FirstOrDefault() : matches.LastOrDefault()) is { } match)
                        return (Path: file, match.Index, match.Length);
                }
                catch (RegexMatchTimeoutException)
                {
                    // Skips a file the expression cannot get through.
                }
            }
            return default;
        });
        if (closing)
            return true;
        if (found.Path is null)
        {
            Status.Text = "다른 파일에는 일치하는 내용이 없습니다.";
            return false;
        }

        await OpenEditorAsync(found.Path, FindProjectOf(found.Path));
        if (closing || FindEditor(found.Path)?.Tag is not EditorTab opened)
            return true;

        Reveal(opened.Editor, found.Index, found.Length);
        // The search box moves along, so Enter keeps going from here.
        FindPanelOf(opened.Editor, found.Path).Open(fromEditor: false);
        return true;

        static string? Read(string file)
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
    }
}
