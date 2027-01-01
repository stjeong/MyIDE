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
    // code: the pane shows the text of the file and not a dump of it, so its menu can go to definitions.
    // Whether Shift+F12 finds the references of what the caret is on in a file of this kind.
    private static bool CanFindReferences(string path) =>
        IsCSharp(path) || PythonEditorSupport.Handles(path) || GoEditorSupport.Handles(path) || CppEditorSupport.Handles(path);

    private Task FindAllReferencesAsync(TextEditor editor, string path) =>
        FindReferencesAsync(editor, path, IsCSharp(path) ? IsCSharp
            : PythonEditorSupport.Handles(path) ? PythonEditorSupport.Handles
            : GoEditorSupport.Handles(path) ? GoEditorSupport.Handles : CppEditorSupport.Handles);

    // Whether F12 goes to the definition of what the caret is on in this editor.
    private static bool CanGoToDefinition(TextEditor editor, string path) =>
        IsCSharp(path) || PythonEditorSupport.Handles(path) || GoEditorSupport.Handles(path) || CppEditorSupport.Of(editor) is not null;

    private async Task GoToDefinitionOfAsync(TextEditor editor, string path)
    {
        if (IsCSharp(path))
            await GoToDefinitionAsync(editor, path);
        else if (PythonEditorSupport.Handles(path))
            await GoToTextDefinitionAsync(editor, path, PythonEditorSupport.Handles, PythonNavigation.Find);
        else if (GoEditorSupport.Handles(path))
            await GoToTextDefinitionAsync(editor, path, GoEditorSupport.Handles, GoDefinitionFinder(path));
        else if (CppEditorSupport.Of(editor) is { } cpp)
        {
            Status.Text = "정의를 찾는 중…";
            var target = await cpp.FindDefinitionAsync();
            if (closing)
                return;
            if (target is null)
                Status.Text = "정의를 찾을 수 없습니다.";
            else
                await ShowDefinitionAsync(editor, path, target.Path, target.Start, target.Length);
        }
    }

    // The menu of a right-click in an editor: to the definition and the references where the keys
    // for them work, and the clipboard. Cut and Paste are off by themselves in a pane that is read only.
    private void AttachEditorMenu(TextEditor editor, string path, bool code)
    {
        var definition = new System.Windows.Controls.MenuItem { Header = "Go To Definition", InputGestureText = "F12" };
        definition.Click += async (_, _) => await GoToDefinitionOfAsync(editor, path);
        var references = new System.Windows.Controls.MenuItem { Header = "Find All References", InputGestureText = "Shift+F12" };
        references.Click += async (_, _) => await FindAllReferencesAsync(editor, path);
        var separator = new System.Windows.Controls.Separator();
        var menu = new System.Windows.Controls.ContextMenu { Items = { definition, references, separator } };
        foreach (var (header, command) in new[] { ("Cut", ApplicationCommands.Cut), ("Copy", ApplicationCommands.Copy), ("Paste", ApplicationCommands.Paste) })
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = header, Command = command, CommandTarget = editor.TextArea });
        editor.ContextMenu = menu;
        editor.ContextMenuOpening += (_, e) =>
        {
            // By the mouse: what is clicked is what the menu is about, unless it is in the selection.
            if (e.CursorLeft >= 0 && editor.GetPositionFromPoint(Mouse.GetPosition(editor)) is { } position)
            {
                var offset = editor.Document.GetOffset(position.Location);
                if (offset < editor.SelectionStart || offset > editor.SelectionStart + editor.SelectionLength)
                {
                    editor.TextArea.ClearSelection();
                    editor.TextArea.Caret.Position = position;
                }
            }
            var canDefine = code && CanGoToDefinition(editor, path);
            var canRefer = code && CanFindReferences(path);
            definition.Visibility = canDefine ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            references.Visibility = canRefer ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            separator.Visibility = canDefine || canRefer ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        };
    }

    private void AttachEditorKeys(TextEditor editor, string path, bool code = true)
    {
        TrackPlaces(editor, path);
        AttachEditorMenu(editor, path, code);
        editor.PreviewKeyDown += async (_, e) =>
        {
            var modifiers = Keyboard.Modifiers;
            // Reached only in a detached tab; in the main window the window itself takes the key.
            if (HandlePlaceKey(e))
                return;
            // The keys of the extensions, also the second of two.
            if (HandleExtensionKey(editor, e))
                return;
            // Ctrl+K, C: what is selected to a comment and back.
            if (HandleCommentKey(editor, path, e))
                return;
            if (e.Key == Key.Delete && modifiers == ModifierKeys.None && JoinBlankLine(editor))
                e.Handled = true;
            else if (e.Key == Key.G && modifiers == ModifierKeys.Control)
            {
                // Ctrl+G: to the line that is asked for.
                e.Handled = true;
                if (ThemedQuestion.AskLine(System.Windows.Window.GetWindow(editor) ?? this, editor.TextArea.Caret.Line, editor.Document.LineCount) is { } line)
                {
                    editor.TextArea.ClearSelection();
                    editor.TextArea.Caret.Position = new ICSharpCode.AvalonEdit.TextViewPosition(line, 1);
                    editor.ScrollTo(line, 1);
                    editor.TextArea.Caret.BringCaretToView();
                }
                editor.Focus();
            }
            else if (e.Key == Key.F12 && modifiers == ModifierKeys.Shift && CanFindReferences(path))
            {
                e.Handled = true;
                await FindAllReferencesAsync(editor, path);
            }
            else if (e.Key == Key.F12 && modifiers == ModifierKeys.None && CanGoToDefinition(editor, path))
            {
                e.Handled = true;
                await GoToDefinitionOfAsync(editor, path);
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
                sources[true].ToArray(), sources[false].ToArray(), symbols,
                project?.Path is { } projectPath
                    ? () => MetadataSource.ReferencePathsAsync(projectPath, activeSolution?.Root.PathHint ?? projectPath) : null,
                request.Token,
                project?.Path is { } usingsOf
                    ? () => MetadataSource.GlobalUsingsAsync(usingsOf, activeSolution?.Root.PathHint ?? usingsOf) : null);
            if (closing || request.IsCancellationRequested)
                return;
            if (result.Target is not { } target)
            {
                // Defined in an assembly: the source from its source server, else decompiled.
                if (result.External is { } external)
                {
                    Status.Text = $"{external.Display} · 어셈블리에서 소스를 찾는 중… (소스 서버 조회 또는 디컴파일)";
                    var (found, reason) = await MetadataSource.FindAsync(external, project?.Path, activeSolution?.Root.PathHint, request.Token);
                    if (closing || request.IsCancellationRequested)
                        return;
                    if (found is not null)
                    {
                        await ShowDefinitionAsync(editor, path, found.Path, found.Start, found.Length);
                        Status.Text = found.Note;
                        return;
                    }
                    Status.Text = reason ?? result.Message ?? "";
                    return;
                }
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
            // Source that was fetched or decompiled is only shown.
            if (MetadataSource.IsGenerated(targetPath) || GoStandardLibrary.TargetOf(targetPath) is not null)
                destination.IsReadOnly = true;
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

    // GoNavigation.Find with the packages that come with Go: their source is in the module cache,
    // by the version of the go of the run configuration and by what the run environment builds for,
    // and is fetched there when a package is looked into for the first time.
    private Func<string, string, int, IReadOnlyList<string>, Func<string, string?>, PythonNavigation.Target?> GoDefinitionFinder(string path)
    {
        // A file of the cache says itself what it was written for.
        var target = GoStandardLibrary.TargetOf(path);
        var detect = target is null ? GoTargetDetector(path) : null;
        var asked = false;
        return (file, text, caret, files, read) =>
        {
            // The other files of its package are not files of the project.
            if (GoStandardLibrary.TargetOf(file) is not null && GoStandardLibrary.PackageOf(file) is { } own)
                files = [.. files.Union(Standard(own), StringComparer.OrdinalIgnoreCase)];
            return GoNavigation.Find(file, text, caret, files, read, Standard);
        };

        IReadOnlyList<string> Standard(string importPath)
        {
            if (!asked)
            {
                asked = true;
                target ??= detect?.Invoke();
                if (target is null)
                    Report("실행 환경의 Go 버전을 확인하지 못해 표준 패키지의 소스를 찾을 수 없습니다.", failed: true);
            }
            if (target is null)
                return [];
            try
            {
                return GoStandardLibrary.Files(target, importPath, message => Report(message, failed: false), CancellationToken.None);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Report(error.Message, failed: true);
                return [];
            }
        }

        // Why it failed is said after "정의를 찾을 수 없습니다.", which the search ends with then.
        void Report(string message, bool failed) => Dispatcher.BeginInvoke(() =>
        {
            if (!closing)
                Status.Text = message;
        }, failed ? DispatcherPriority.ContextIdle : DispatcherPriority.Normal);
    }

    // Asks the go that runs the project for its version and for what it builds: the go of the run
    // environment in use (of the run configuration where the environment names none), on this
    // computer, in WSL or over SSH. Made here, asked on another thread.
    private Func<GoTarget?> GoTargetDetector(string path)
    {
        var project = folderProject is { Type: FolderProjectType.Go } ? folderProject : null;
        var directory = project?.Directory ?? Path.GetDirectoryName(path) ?? "";
        var environment = project is null ? RunEnvironment.ThisComputer : RunEnvironments.Read(directory).Current;
        var stored = project is null ? null : RunConfigurations.Read(directory);
        var configuration = stored?.Items.FirstOrDefault(item => item.Name.Length > 0 && item.Name == stored.Selected);
        // GOOS and GOARCH of the configuration are what it builds for.
        var variables = ParseEnvironment(configuration?.Environment ?? "")
            .Where(pair => pair.Key is "GOOS" or "GOARCH" or "GOTOOLCHAIN" or "GOROOT" or "GOMODCACHE" or "GOPATH").ToList();
        // A go of this computer, for where the module cache is here: that of the environment, or
        // for an environment elsewhere that of the configuration or of the PATH.
        var here = project is null || environment.Type != RunEnvironmentType.Local
            ? configuration?.Interpreter.Trim() is { Length: > 0 } named
                ? ResolveInterpreter(named, directory, "go")
                : RunConfigurationsWindow.FindInterpreters(go: true).FirstOrDefault() ?? "go"
            : "";
        var local = project is null
            ? RunConfigurationsWindow.FindInterpreters(go: true).FirstOrDefault() ?? "go"
            : LocalTool(project, configuration, environment);
        var remote = environment.Executable.Length > 0 ? environment.Executable : "go";
        var module = Path.Combine(directory, "go.mod");
        var key = string.Join('|', environment, environment.Type == RunEnvironmentType.Local ? local : remote, directory,
            File.Exists(module) ? File.GetLastWriteTimeUtc(module).Ticks : 0, string.Join(';', variables));
        const string question = "env GOVERSION GOOS GOARCH";

        return () => GoStandardLibrary.Detect(key, () =>
        {
            if (environment.Type == RunEnvironmentType.Local)
            {
                var start = new System.Diagnostics.ProcessStartInfo(local, question + " GOMODCACHE") { WorkingDirectory = Directory.Exists(directory) ? directory : "" };
                foreach (var (name, value) in variables)
                    start.Environment[name] = value;
                return start;
            }
            var wsl = environment.Type == RunEnvironmentType.Wsl;
            // Where the modules are there is of no use here.
            var exports = string.Concat(variables.Where(pair => pair.Key is not ("GOMODCACHE" or "GOPATH") && (wsl || pair.Key != "GOROOT"))
                .Select(pair => $"export {pair.Key}={PosixText.Quote(wsl ? PosixText.ValueForWsl(pair.Value) : pair.Value)}; "));
            var there = wsl ? PosixText.ToWsl(directory) : environment.RemoteDirectory;
            var script = $"{exports}cd {PosixText.QuotePath(there)} 2>/dev/null; {PosixText.QuotePath(remote)} {question}";
            if (wsl)
            {
                var start = new System.Diagnostics.ProcessStartInfo("wsl.exe");
                if (environment.Distribution.Length > 0)
                {
                    start.ArgumentList.Add("-d");
                    start.ArgumentList.Add(environment.Distribution);
                }
                foreach (var word in new[] { "-e", "bash", "-lc", script })
                    start.ArgumentList.Add(word);
                return start;
            }
            var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            var ssh = new System.Diagnostics.ProcessStartInfo(Path.Combine(system, "OpenSSH", "ssh.exe") is var own && File.Exists(own) ? own : "ssh.exe");
            // Without a question for a password, which nobody would see.
            foreach (var word in new[] { "-o", "BatchMode=yes", "-o", "ConnectTimeout=8" })
                ssh.ArgumentList.Add(word);
            if (environment.Port != 22)
            {
                ssh.ArgumentList.Add("-p");
                ssh.ArgumentList.Add(environment.Port.ToString());
            }
            if (environment.KeyFile.Length > 0)
            {
                ssh.ArgumentList.Add("-i");
                ssh.ArgumentList.Add(environment.KeyFile);
            }
            ssh.ArgumentList.Add(environment.Target);
            ssh.ArgumentList.Add($"bash -lc {PosixText.Quote(script)}");
            return ssh;
        }, () => GoStandardLibrary.LocalModCache(here.Length > 0 ? here : local, variables));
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
