using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using ICSharpCode.AvalonEdit;

namespace MyIDE;

public partial class MainWindow
{
    private bool gitRefreshRunning;
    private bool gitRefreshPending;
    private GitChanges? gitChanges;
    private bool gitBusy;

    // Requests made while a refresh is running collapse into one more pass over the current tree.
    private async void RefreshGitStatus()
    {
        if (gitRefreshRunning)
        {
            gitRefreshPending = true;
            return;
        }

        gitRefreshRunning = true;
        try
        {
            do
            {
                gitRefreshPending = false;
                if (closing)
                    break;
                if (workspaceRoot is not { } root)
                {
                    ShowGitChanges(null);
                    break;
                }

                var nodes = new List<ExplorerNode>();
                Collect(root);
                var paths = nodes.Select(node => node.PathHint!).ToArray();
                var workspace = WorkspacePath!;
                var (states, changes) = await Task.Run(async () => (
                    await GitStatus.ReadAsync(paths, CancellationToken.None),
                    await GitStatus.ReadChangesAsync(workspace, CancellationToken.None)));
                if (closing)
                    break;

                for (var index = 0; index < nodes.Count; index++)
                    nodes[index].SetGitState(states[index]);
                if (filterChanged)
                    ApplyExplorerSearch(force: false);
                SyncExplorerSearchStates();
                if (workspaceRoot == root)
                    ShowGitChanges(changes);

                void Collect(ExplorerNode node)
                {
                    if (node.IsExternal)
                        return;
                    if (!node.IsFolder && node.PathHint is not null && node.Icon != "!")
                        nodes.Add(node);
                    foreach (var child in node.Children)
                        Collect(child);
                }
            } while (gitRefreshPending);
        }
        finally
        {
            gitRefreshRunning = false;
        }
    }

    // Git's own default applies when no config level sets the value, which is shown as "unset".
    private string GitTitle => gitChanges is { } changes
        ? $"Git Changes (autocrlf={changes.AutoCrlf ?? "unset"})" : "Git Changes";

    private void ShowGitChanges(GitChanges? changes)
    {
        gitChanges = changes;
        GitHeader.Text = GitTitle;
        GitBranch.Text = changes is null
            ? workspaceRoot is null ? "열린 프로젝트가 없습니다." : "Git 저장소가 아닙니다."
            : $"{changes.Branch} · {changes.Root}";
        GitChange[] all = changes is null ? [] : [.. changes.Staged, .. changes.Files];
        // The list is a tree written out row by row: directories and, indented below them, their files.
        // In a Go project the test files can be left out of what is not staged.
        var hide = hideGoTests && IsGoProject;
        GitChange[] shown = changes is null ? [] : [.. changes.Files.Where(file => !hide || !IsGoTest(file))];
        var modified = TreeRows([.. shown.Where(file => !file.Untracked)]);
        // The heading with the check box stays although it has nothing left below it.
        if (changes is not null && hide && changes.Files.Count - shown.Length is > 0 and var hidden &&
            !shown.Any(file => !file.Untracked))
            modified = [new GitNote($"숨긴 _test 파일 {hidden}개", "Changes (0)")];
        // Below the changes, the files that are new: "Unversioned".
        object[] rows = changes is null ? [] :
            [.. Fold([.. TreeRows(changes.Staged), .. modified, .. TreeRows([.. shown.Where(file => file.Untracked)])])];
        GitChangesHeader.Visibility = all.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var selected = GitChangesList.SelectedItem as GitChange;
        var view = new ListCollectionView(rows);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(GitChange.Group)));
        GitChangesList.ItemsSource = view;
        GitChangesList.SelectedItem = all.FirstOrDefault(file =>
            file.FullPath == selected?.FullPath && file.Staged == selected.Staged);
        UpdateCommitButton();
    }

    // What is folded in the tree of changes: a section by its name, a directory by section and path.
    private readonly HashSet<string> gitFolded = new(StringComparer.OrdinalIgnoreCase);

    private static string SectionOf(string group) => group.LastIndexOf(" (", StringComparison.Ordinal) is > 0 and var end ? group[..end] : group;

    // Leaves out the rows below a folded directory, and all rows of a folded section but one.
    private IEnumerable<object> Fold(IReadOnlyList<object> rows)
    {
        var sections = new HashSet<string>();
        string? below = null;
        var belowDepth = 0;
        foreach (var row in rows)
        {
            var (group, depth) = row switch
            {
                GitChange file => (file.Group, file.Depth + 1), GitFolder folder => (folder.Group, folder.Depth),
                GitNote note => (note.Group, 0), _ => ("", 0)
            };
            var section = SectionOf(group);
            if (gitFolded.Contains(section))
            {
                if (sections.Add(group))
                    yield return new GitFolded(group);
                continue;
            }
            if (below == group && depth > belowDepth)
                continue;
            below = null;
            if (row is GitFolder directory && gitFolded.Contains(section + "|" + directory.Path))
            {
                (below, belowDepth) = (group, depth);
                yield return directory with { Folded = true };
            }
            else
                yield return row;
        }
    }

    private void ToggleGitFolded(string key)
    {
        if (!gitFolded.Remove(key))
            gitFolded.Add(key);
        ShowGitChanges(gitChanges);
    }

    private void ToggleGitFolder(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: GitFolder folder })
        {
            e.Handled = true;
            ToggleGitFolded(folder.Section + "|" + folder.Path);
        }
    }

    private void ToggleGitSection(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CollectionViewGroup { Name: string group } })
        {
            e.Handled = true;
            ToggleGitFolded(SectionOf(group));
        }
    }

    private void ConfigureGitSectionArrow(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock { DataContext: CollectionViewGroup { Name: string group } } arrow)
            arrow.Text = gitFolded.Contains(SectionOf(group)) ? "▸" : "▾";
    }

    private bool hideGoTests;

    private bool IsGoProject => folderProject is { Type: FolderProjectType.Go };

    // foo_test.go, and any other file whose name ends with _test before the extension.
    private static bool IsGoTest(GitChange change) =>
        Path.GetFileNameWithoutExtension(change.FullPath).EndsWith("_test", StringComparison.OrdinalIgnoreCase);

    private void ConfigureHideGoTests(object sender, RoutedEventArgs e)
    {
        var box = (CheckBox)sender;
        var name = (box.DataContext as CollectionViewGroup)?.Name as string ?? "";
        box.Visibility = IsGoProject && name.StartsWith("Changes (", StringComparison.Ordinal) ? Visibility.Visible : Visibility.Collapsed;
        box.IsChecked = hideGoTests;
    }

    private void ToggleHideGoTests(object sender, RoutedEventArgs e)
    {
        hideGoTests = ((CheckBox)sender).IsChecked == true;
        ShowGitChanges(gitChanges);
    }

    private sealed class FolderNode
    {
        public SortedDictionary<string, FolderNode> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<GitChange> Files { get; } = [];
    }

    private static IEnumerable<object> TreeRows(IReadOnlyList<GitChange> files)
    {
        if (files.Count == 0)
            return [];

        // Directory rows are in the group too, so the heading counts the files itself.
        var group = $"{files[0].Section} ({files.Count})";
        var root = new FolderNode();
        foreach (var file in files)
        {
            var node = root;
            foreach (var part in file.Directory.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!node.Folders.TryGetValue(part, out var next))
                    node.Folders.Add(part, next = new FolderNode());
                node = next;
            }
            node.Files.Add(file);
        }
        var rows = new List<object>();
        Write(root, 0, "");
        return rows;

        void Write(FolderNode node, int depth, string path)
        {
            foreach (var (name, child) in node.Folders)
            {
                // A directory that holds nothing but one directory shares a row with it: "Main\Aries".
                var (label, folder) = (name, child);
                while (folder.Files.Count == 0 && folder.Folders.Count == 1)
                {
                    var (inner, innerNode) = folder.Folders.First();
                    (label, folder) = (label + "\\" + inner, innerNode);
                }
                var full = path.Length == 0 ? label : path + "\\" + label;
                rows.Add(new GitFolder(label, depth, files[0].Section, full, group));
                Write(folder, depth + 1, full);
            }
            foreach (var file in node.Files.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
            {
                file.Depth = depth;
                file.Group = group;
                rows.Add(file);
            }
        }
    }

    private void UpdateCommitButton()
    {
        var name = gitChanges is { Staged.Count: > 0 } ? "Commit Staged" : "Commit All";
        CommitButton.Content = name;
        CommitButton.IsEnabled = CommitMenuButton.IsEnabled = !gitBusy && gitChanges is { } changes &&
            changes.Staged.Count + changes.Files.Count > 0 && !string.IsNullOrWhiteSpace(CommitMessage.Text);
        foreach (var item in CommitMenu.Items.OfType<MenuItem>())
            item.Header = (string)item.Tag == "" ? name : $"{name} and {item.Tag}";
    }

    private void ShowCommitMenu(object sender, RoutedEventArgs e)
    {
        CommitMenu.PlacementTarget = CommitButton;
        CommitMenu.IsOpen = true;
    }

    private void CommitMessageChanged(object sender, TextChangedEventArgs e) => UpdateCommitButton();

    private void RefreshGitChanges(object sender, RoutedEventArgs e) => RefreshGitStatus();

    // The group below the solution explorer has tabs of its own: "Git Changes", "Properties" and,
    // once a commit is chosen in a "Git Repository" tab, "Git Commit".
    private void SwitchLowerTab(object sender, RoutedEventArgs e)
    {
        // The first Checked event arrives while the XAML is still loading.
        if (CommitPane is null)
            return;

        ShowLowerPane();
        if (GitTab.IsChecked == true)
            RefreshGitStatus();
        // An empty "Properties" tab takes the file that is selected in the explorer.
        else if (PropertiesTab.IsChecked == true && FilePropertiesPane.Content is null &&
                 SolutionTree.SelectedItem is ExplorerNode node && HasFileProperties(node))
            ShowFileProperties(node);
    }

    private void ShowLowerPane()
    {
        var properties = PropertiesTab.IsChecked == true;
        var commit = CommitTab.IsChecked == true;
        var filled = FilePropertiesPane.Content is not null;
        GitPane.Visibility = properties || commit ? Visibility.Collapsed : Visibility.Visible;
        CommitPane.Visibility = commit ? Visibility.Visible : Visibility.Collapsed;
        FilePropertiesPane.Visibility = properties && filled ? Visibility.Visible : Visibility.Collapsed;
        PropertiesHint.Visibility = properties && !filled ? Visibility.Visible : Visibility.Collapsed;
    }

    // Runs one git operation at a time and refreshes the badges and lists afterwards.
    private async Task<(bool Succeeded, string Message)> RunGitAsync(string title, string progress,
        Func<Task<(bool Succeeded, string Message)>> operation)
    {
        gitBusy = true;
        UpdateCommitButton();
        Status.Text = progress;
        try
        {
            var result = await Task.Run(operation);
            if (!closing && result.Succeeded)
                Status.Text = $"{title} 완료";
            else if (!closing)
            {
                Status.Text = $"{title} 실패";
                MessageBox.Show(this, result.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return result;
        }
        finally
        {
            gitBusy = false;
            if (!closing)
            {
                UpdateCommitButton();
                RefreshGitStatus();
            }
        }
    }

    // The "Sync" button beside the refresh: pulls what the remote has, then pushes the commits of
    // this side. Nothing is committed: the changes of the work tree stay as they are.
    private async void SyncGitRepository(object sender, RoutedEventArgs e)
    {
        if (gitBusy)
            return;
        if (gitChanges is not { } changes)
        {
            Status.Text = "Git 저장소가 아닙니다.";
            return;
        }
        var (succeeded, _) = await RunGitAsync("Sync", "동기화하는 중…",
            () => GitStatus.PushAsync(changes.Root, pullFirst: true, CancellationToken.None));
        if (closing)
            return;
        // The pull may have moved HEAD: the diffs compare with the new one.
        RefreshDiffBases();
        await RefreshRepositoryViewsAsync(changes.Root);
        if (closing)
            return;
        if (succeeded)
            Status.Text = $"Sync 완료 · {changes.Branch}";
    }

    // The button commits only; the menu items carry "Push" or "Sync" as the step to run afterwards.
    private async void CommitChanges(object sender, RoutedEventArgs e)
    {
        if (gitBusy || gitChanges is not { } changes || string.IsNullOrWhiteSpace(CommitMessage.Text))
            return;

        var title = (string)CommitButton.Content;
        var followUp = ((FrameworkElement)sender).Tag as string ?? "";
        if (AllTabs().Any(tab => tab.Tag is EditorTab { Editor.IsModified: true }) &&
            MessageBox.Show(this, "저장하지 않은 편집 내용은 커밋에 포함되지 않습니다. 계속하시겠습니까?",
                title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        var message = CommitMessage.Text.Trim();
        var stageAll = changes.Staged.Count == 0;
        var token = CancellationToken.None;
        var (succeeded, output) = await RunGitAsync(title, "커밋하는 중…",
            () => GitStatus.CommitAsync(changes.Root, message, stageAll, token));
        if (!succeeded || closing)
            return;

        CommitMessage.Clear();
        await CloseCommittedDiffsAsync();
        if (closing)
            return;
        RefreshDiffBases();
        var committed = output.Split('\n')[0].Trim();
        await RefreshRepositoryViewsAsync(changes.Root);
        if (closing)
            return;
        Status.Text = committed;
        if (followUp == "")
            return;

        // A failure here leaves the commit in place; the dialog is titled Push or Sync to say which step failed.
        var sync = followUp == "Sync";
        (succeeded, _) = await RunGitAsync(followUp, sync ? "동기화하는 중…" : "푸시하는 중…",
            () => GitStatus.PushAsync(changes.Root, sync, token));
        if (!closing && sync)
            RefreshDiffBases();
        // A sync may have brought commits of others.
        if (!closing && sync)
            await RefreshRepositoryViewsAsync(changes.Root);
        if (!closing)
            Status.Text = $"{committed} · {followUp} {(succeeded ? "완료" : "실패")}";
    }

    // The "Git Repository" tabs of the repository, if any are open, read their commits again.
    private async Task RefreshRepositoryViewsAsync(string root)
    {
        var views = AllTabs().Where(tab => tab.Tag is ToolTab { Kind: "Git Repository" } tool &&
                StringComparer.OrdinalIgnoreCase.Equals(tool.Path, root))
            .Select(tab => tab.Content).OfType<HistoryView>().ToArray();
        foreach (var view in views)
        {
            if (closing)
                return;
            await view.ReloadAsync();
        }
    }

    // After a commit: closes the Diff tabs of the files that are not among the changes any more,
    // which have nothing left to show. One whose editor has edits that are not saved stays.
    private async Task CloseCommittedDiffsAsync()
    {
        if (WorkspacePath is not { } workspace)
            return;
        GitChanges? changes;
        try
        {
            changes = await Task.Run(() => GitStatus.ReadChangesAsync(workspace, CancellationToken.None));
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return;
        }
        if (closing || changes is null)
            return;
        var unstaged = Paths(changes.Files);
        var staged = Paths(changes.Staged);
        foreach (var tab in AllTabs().ToArray())
        {
            var gone = tab switch
            {
                // The working file beside its committed text, with an editor on the right.
                { Content: DiffView { ReloadBase: not null }, Tag: EditorTab document } =>
                    !document.Editor.IsModified && !unstaged.Contains(document.Path) && !staged.Contains(document.Path),
                { Tag: ToolTab { Kind: "Diff" } tool } => !unstaged.Contains(tool.Path),
                { Tag: ToolTab { Kind: "Diff (Staged)" } tool } => !staged.Contains(tool.Path),
                _ => false
            };
            if (gone)
                CloseEditor(tab);
        }

        static HashSet<string> Paths(IReadOnlyList<GitChange> list) =>
            list.Select(change => change.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private void ConfigureGitChangeMenu(object sender, ContextMenuEventArgs e)
    {
        var row = (FrameworkElement)sender;
        if (row.DataContext is not GitChange change)
        {
            e.Handled = true;
            return;
        }
        // The list is made anew whenever the changes are read again, also while the menu is open,
        // and its row is gone then: the menu keeps the file it was opened on itself.
        row.ContextMenu.Tag = change;

        foreach (var item in row.ContextMenu.Items.OfType<MenuItem>())
        {
            var action = (string)item.Tag;
            item.Visibility = action is "Open" or "History" or "Compare" || change.Staged == (action == "Unstage")
                ? Visibility.Visible : Visibility.Collapsed;
            item.IsEnabled = action switch
            {
                "Open" => File.Exists(change.FullPath),
                "History" => !change.Untracked,
                "Compare" => CanCompare(change),
                _ => !gitBusy
            };
        }
    }

    private void RememberGitFolder(object sender, ContextMenuEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: GitFolder folder, ContextMenu: { } menu })
        {
            menu.Tag = folder;
            // "Stage" for a directory of "Changes" and of "Unversioned": what it holds is not staged yet.
            // and "Unstage" for one of "Staged Changes".
            foreach (var item in menu.Items.OfType<MenuItem>().Where(item => item.Tag is "Stage" or "Unstage"))
            {
                item.Visibility = folder.Section == "Staged Changes" == item.Tag is "Unstage" ? Visibility.Visible : Visibility.Collapsed;
                item.IsEnabled = !gitBusy;
            }
            // "Undo Changes" for a directory of "Changes" alone.
            foreach (var item in menu.Items.OfType<MenuItem>().Where(item => item.Tag is "Undo"))
            {
                item.Visibility = folder.Section == "Changes" ? Visibility.Visible : Visibility.Collapsed;
                item.IsEnabled = !gitBusy;
            }
        }
    }

    // Discards the changes of the files the directory row of "Changes" has below it, as the tree
    // shows them: asked once for all of them.
    private async void UndoGitFolder(object sender, RoutedEventArgs e)
    {
        var item = (MenuItem)sender;
        if ((item.DataContext as GitFolder ?? (item.Parent as ContextMenu)?.Tag as GitFolder) is not { } folder ||
            gitChanges is not { } changes || gitBusy || folder.Section != "Changes")
            return;
        var hide = hideGoTests && IsGoProject;
        var prefix = folder.Path + "\\";
        var targets = changes.Files
            .Where(file => !file.Staged && file.Section == folder.Section && (!hide || !IsGoTest(file)) &&
                           (file.Directory + "\\").StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (targets.Count == 0)
        {
            Status.Text = $"{folder.Path} · 되돌릴 파일이 없습니다.";
            return;
        }
        var deleted = targets.Count(target => target.Untracked);
        var prompt = $"{folder.Path} 디렉터리에 있는 {targets.Count}개 파일의 변경 내용을 버립니다." +
            (deleted > 0 ? $" 그중 추적되지 않는 {deleted}개 파일은 삭제됩니다." : "") +
            " 이 작업은 되돌릴 수 없습니다. 계속하시겠습니까?";
        if (!ThemedQuestion.Confirm(this, "Undo Changes", prompt))
            return;
        foreach (var target in targets)
        {
            if (closing)
                return;
            await UndoGitChangeAsync(changes.Root, target, confirmed: true);
        }
    }

    // Takes the staged files the directory row of "Staged Changes" has below it out of the index.
    private async void UnstageGitFolder(object sender, RoutedEventArgs e)
    {
        var item = (MenuItem)sender;
        if ((item.DataContext as GitFolder ?? (item.Parent as ContextMenu)?.Tag as GitFolder) is not { } folder ||
            gitChanges is not { } changes || gitBusy || folder.Section != "Staged Changes")
            return;
        var prefix = folder.Path + "\\";
        var targets = changes.Staged
            .Where(file => (file.Directory + "\\").StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (targets.Count == 0)
        {
            Status.Text = $"{folder.Path} · 스테이징을 취소할 파일이 없습니다.";
            return;
        }
        // One after the other, as a renamed file is two entries; the first that fails ends it.
        await RunGitAsync("Unstage", $"{folder.Path}의 {targets.Count}개 파일의 스테이징을 취소하는 중…", async () =>
        {
            foreach (var target in targets)
            {
                var result = await GitStatus.UnstageAsync(changes.Root, target, CancellationToken.None);
                if (!result.Succeeded)
                    return result;
            }
            return (true, "");
        });
    }

    // Stages the files the directory row has below it: those of its own section ("Changes" or
    // "Unversioned") in it and in the directories under it, as the tree shows them.
    private async void StageGitFolder(object sender, RoutedEventArgs e)
    {
        var item = (MenuItem)sender;
        if ((item.DataContext as GitFolder ?? (item.Parent as ContextMenu)?.Tag as GitFolder) is not { } folder ||
            gitChanges is not { } changes || gitBusy || folder.Section == "Staged Changes")
            return;
        var hide = hideGoTests && IsGoProject;
        var prefix = folder.Path + "\\";
        var paths = changes.Files
            .Where(file => !file.Staged && file.Section == folder.Section && (!hide || !IsGoTest(file)) &&
                           (file.Directory + "\\").StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(file => file.RelativePath).ToList();
        if (paths.Count == 0)
        {
            Status.Text = $"{folder.Path} · 스테이징할 파일이 없습니다.";
            return;
        }
        await RunGitAsync("Stage", $"{folder.Path}의 {paths.Count}개 파일을 스테이징하는 중…",
            () => GitStatus.StageAsync(changes.Root, paths, CancellationToken.None));
    }

    private void IgnoreGitFolder(object sender, RoutedEventArgs e)
    {
        // The folder is kept by the menu: its row may be gone by now.
        var item = (MenuItem)sender;
        if ((item.DataContext as GitFolder ?? (item.Parent as ContextMenu)?.Tag as GitFolder) is { } folder &&
            gitChanges is { } changes && !gitBusy)
            AddToGitIgnore(changes.Root, folder.Path, isDirectory: true, tracked: false);
    }

    // tracked: git keeps following a file it already tracks, whatever .gitignore says.
    private void AddToGitIgnore(string root, string relativePath, bool isDirectory, bool tracked)
    {
        try
        {
            var added = GitIgnore.AddEntry(root, relativePath, isDirectory);
            Status.Text = !added ? $"{relativePath} · 이미 .gitignore에 있습니다."
                : tracked ? $"{relativePath} · .gitignore에 추가했습니다. 이미 추적 중인 파일이라 변경 내용에는 계속 나옵니다."
                : $"{relativePath} · .gitignore에 추가했습니다.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, "Add to .gitignore", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        RefreshGitStatus();
    }

    private async void RunGitChangeAction(object sender, RoutedEventArgs e)
    {
        var item = (MenuItem)sender;
        if (gitChanges is not { } changes)
            return;
        // The file the menu was opened on, as the list has it now.
        var asked = item.DataContext as GitChange ?? (item.Parent as ContextMenu)?.Tag as GitChange;
        var change = asked is null ? null : changes.Staged.Concat(changes.Files).FirstOrDefault(other =>
            other.Staged == asked.Staged && StringComparer.OrdinalIgnoreCase.Equals(other.FullPath, asked.FullPath));
        if (change is null)
        {
            if (asked is not null)
                Status.Text = $"{asked.Name} · 변경 목록에 더 이상 없습니다.";
            return;
        }

        var action = (string)item.Tag;
        // With several files selected the menu of one of them is for all of them that the action
        // fits: those in the same section, as the menu shows what fits the file it was opened on.
        var selected = GitChangesList.SelectedItems.OfType<GitChange>().ToList();
        var targets = selected.Count > 1 && selected.Contains(change)
            ? selected.Where(other => other.Staged == change.Staged).ToList() : [change];
        if (action == "Open")
        {
            foreach (var target in targets.Where(target => File.Exists(target.FullPath)))
                await OpenGitChangeAsync(target);
            return;
        }
        if (action == "History")
        {
            await ShowGitHistoryAsync(changes.Root, change);
            return;
        }
        if (action == "Compare")
        {
            await ShowGitDiffAsync(changes.Root, change);
            return;
        }
        if (gitBusy)
            return;

        if (action == "Ignore")
        {
            foreach (var target in targets)
                AddToGitIgnore(changes.Root, target.RelativePath, isDirectory: false, tracked: !target.Untracked);
            return;
        }

        var token = CancellationToken.None;
        if (targets.Count > 1)
        {
            if (action == "Undo")
            {
                var deleted = targets.Count(target => target.Untracked);
                var prompt = $"선택한 {targets.Count}개 파일의 변경 내용을 버립니다." +
                    (deleted > 0 ? $" 그중 추적되지 않는 {deleted}개 파일은 삭제됩니다." : "") +
                    " 이 작업은 되돌릴 수 없습니다. 계속하시겠습니까?";
                if (!ThemedQuestion.Confirm(this, "Undo Changes", prompt))
                    return;
                foreach (var target in targets)
                {
                    if (closing)
                        return;
                    await UndoGitChangeAsync(changes.Root, target, confirmed: true);
                }
                return;
            }
            // One after the other; the first that fails ends it and is what gets reported.
            await RunGitAsync(action, action == "Stage" ? "스테이징하는 중…" : "스테이징 취소하는 중…", async () =>
            {
                foreach (var target in targets)
                {
                    var result = action == "Stage"
                        ? await GitStatus.StageAsync(changes.Root, target, token)
                        : await GitStatus.UnstageAsync(changes.Root, target, token);
                    if (!result.Succeeded)
                        return result;
                }
                return (true, "");
            });
            return;
        }
        if (action == "Stage")
            await RunGitAsync("Stage", "스테이징하는 중…", () => GitStatus.StageAsync(changes.Root, change, token));
        else if (action == "Unstage")
            await RunGitAsync("Unstage", "스테이징 취소하는 중…", () => GitStatus.UnstageAsync(changes.Root, change, token));
        else
            await UndoGitChangeAsync(changes.Root, change);
    }

    private async void ShowAllCommits(object sender, RoutedEventArgs e)
    {
        if (gitChanges is not { } changes)
        {
            Status.Text = "Git 저장소가 아닙니다.";
            return;
        }
        var root = changes.Root;
        if (await ReadRepositoryCommitsAsync(root) is { Count: > 0 } commits)
            ShowToolTab("Git Repository", root, new HistoryView(commits)
            {
                Reload = () => ReadRepositoryCommitsAsync(root),
                Squash = selected => SquashCommitsAsync(root, selected),
                Push = commit => PushCommitsAsync(root, commit),
                NewTag = commit => NewTagAsync(root, commit),
                Chosen = commit => ShowCommitDetails(root, commit),
                SelectionCounted = (selected, all) => Status.Text = $"커밋 {selected}개 선택 · 전체 {all}개"
            });
    }

    // "Add Ignored File to Source Control..." of a file a .gitignore leaves out: git add -f, once
    // the user says so. The file is staged, and followed from then on.
    private async void AddIgnoredFileToGit(object sender, RoutedEventArgs e)
    {
        if (gitBusy || ((MenuItem)sender).Tag is not ExplorerNode { PathHint: { } path } node)
            return;
        if (ThemedQuestion.Ask(this, "Add Ignored File to Source Control",
                $"\"{node.Name}\"은(는) .gitignore 때문에 소스 제어에서 제외되어 있습니다. 그래도 추가할까요?",
                $"git add -f 로 스테이징합니다. .gitignore는 바꾸지 않습니다.\n{path}") != true)
            return;
        var (succeeded, _) = await RunGitAsync("Git add", "소스 제어에 추가하는 중…",
            () => GitStatus.AddIgnoredAsync(path, CancellationToken.None));
        if (succeeded && !closing)
        {
            Status.Text = $"{node.Name} · 소스 제어에 추가했습니다 (staged).";
            RefreshGitStatus();
        }
    }

    // "Initialize a local Git repository" of the solution: git init in its directory.
    private async void InitializeGitRepository(object sender, RoutedEventArgs e)
    {
        if (gitBusy || ((MenuItem)sender).Tag is not ExplorerNode { PathHint: { } solutionPath })
            return;
        var directory = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        if (GitStatus.IsInRepository(directory))
        {
            Status.Text = "이미 Git 저장소 안에 있습니다.";
            return;
        }
        var hadIgnore = File.Exists(Path.Combine(directory, ".gitignore"));
        var (succeeded, _) = await RunGitAsync("Git init", "Git 저장소를 만드는 중…",
            () => GitStatus.InitializeAsync(directory, CancellationToken.None));
        if (succeeded && !closing)
            Status.Text = $"Git 저장소를 만들었습니다{(hadIgnore ? "" : " (.gitignore 추가)")} · {directory}";
    }

    // Shows the push window for the history up to the commit; true when it was pushed.
    private async Task<bool> PushCommitsAsync(string root, GitCommit commit)
    {
        if (gitBusy)
            return false;

        var target = await Task.Run(() => GitStatus.ReadPushTargetAsync(root, CancellationToken.None));
        if (closing)
            return false;
        if (target is null)
        {
            Status.Text = "푸시할 원격 저장소가 없습니다.";
            return false;
        }
        if (new PushWindow(root, commit, target) { Owner = this }.ShowDialog() != true)
            return false;

        Status.Text = "Push 완료";
        RefreshGitStatus();
        return true;
    }

    // commits: newest first. True when the commits were made into one.
    private async Task<bool> SquashCommitsAsync(string root, IReadOnlyList<GitCommit> commits)
    {
        if (gitBusy)
            return false;

        var ids = commits.Select(commit => commit.Id).ToArray();
        var combined = await Task.Run(() => GitStatus.ReadMessagesAsync(root, ids, CancellationToken.None));
        if (closing)
            return false;
        if (combined is null)
        {
            Status.Text = "선택한 커밋의 메시지를 읽을 수 없습니다.";
            return false;
        }
        if (AskSquashMessage(commits, combined) is not { } message)
            return false;

        var (succeeded, _) = await RunGitAsync("Squash commits", "커밋을 합치는 중…",
            () => GitStatus.SquashAsync(root, ids, message, CancellationToken.None));
        return succeeded;
    }

    // "New Tag..." of a commit in "Git Repository": a tag of this repository, pushed to the remote
    // when the user ticks that. A push that fails leaves the tag in place.
    private async Task<bool> NewTagAsync(string root, GitCommit commit)
    {
        if (gitBusy || AskNewTag(commit) is not var (name, message, push))
            return false;
        var (succeeded, _) = await RunGitAsync("New Tag", "태그를 만드는 중…",
            () => GitStatus.TagAsync(root, name, commit.Id, message, CancellationToken.None));
        if (!succeeded || closing)
            return false;
        Status.Text = $"태그 {name} · {commit.Id}에 만들었습니다 (로컬).";
        if (!push)
            return true;
        var (pushed, _) = await RunGitAsync("Push Tag", $"태그 {name}을(를) 푸시하는 중…",
            () => GitStatus.PushTagAsync(root, name, CancellationToken.None));
        if (!closing)
            Status.Text = pushed ? $"태그 {name} · {commit.Id}에 만들고 원격에 푸시했습니다."
                : $"태그 {name} · 로컬에 만들었지만 푸시는 실패했습니다.";
        return true;
    }

    // Asks for the name of the tag and a message for it, which may be empty; null when the user cancels.
    private (string Name, string Message, bool Push)? AskNewTag(GitCommit commit)
    {
        var name = new TextBox { Padding = new Thickness(4) };
        System.Windows.Automation.AutomationProperties.SetName(name, "태그 이름");
        var message = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 80, Padding = new Thickness(4),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        System.Windows.Automation.AutomationProperties.SetName(message, "태그 메시지");
        var note = new TextBlock
        {
            Text = $"{commit.Id} · {commit.Message}", TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 12)
        };
        var push = new CheckBox { Content = "원격에 push", Margin = new Thickness(0, 12, 0, 0) };
        push.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), MinHeight = 18 };
        problem.SetResourceReference(TextBlock.ForegroundProperty, "BrushF0606A");
        var accept = new Button { Content = "만들기", IsDefault = true, IsEnabled = false, MinWidth = 72, Padding = new Thickness(8, 4, 8, 4) };
        var cancel = new Button
        {
            Content = "취소", IsCancel = true, MinWidth = 72, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0)
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0), Children = { accept, cancel }
        };
        var dialog = new Window
        {
            Owner = this, Title = "New Tag", Width = 480, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, UseLayoutRounding = true, FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), FontSize = 13,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Children =
                {
                    note, new TextBlock { Text = "태그 이름", Margin = new Thickness(0, 0, 0, 6) }, name,
                    new TextBlock { Text = "메시지 (선택: 입력하면 annotated 태그)", Margin = new Thickness(0, 12, 0, 6) }, message,
                    push, problem, buttons
                }
            }
        };
        dialog.SetResourceReference(BackgroundProperty, "Brush202633");
        dialog.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        dialog.DpiChanged += (_, _) => dialog.InvalidateMeasure();
        dialog.Loaded += (_, _) => name.Focus();
        name.TextChanged += (_, _) =>
        {
            var text = name.Text.Trim();
            // What git refuses in the name of a reference.
            var bad = text.Length > 0 && (text.StartsWith('-') || text.StartsWith('/') || text.EndsWith('/') || text.EndsWith('.') ||
                text.EndsWith(".lock", StringComparison.Ordinal) || text.Contains("..") || text.Contains("//") || text.Contains("@{") ||
                text.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || "~^:?*[\\".Contains(character)));
            var taken = !bad && commit.Tags.Contains(text);
            problem.Text = bad ? "태그 이름으로 쓸 수 없는 문자가 있습니다." : taken ? "이 커밋에 같은 이름의 태그가 이미 있습니다." : "";
            accept.IsEnabled = text.Length > 0 && !bad && !taken;
        };
        accept.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true ? (name.Text.Trim(), message.Text.Trim(), push.IsChecked == true) : null;
    }

    // Asks for the message of the commit that replaces the given ones; null when the user cancels.
    private string? AskSquashMessage(IReadOnlyList<GitCommit> commits, string combined)
    {
        var box = new TextBox
        {
            Text = combined, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 180, Padding = new Thickness(4),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Consolas")
        };
        System.Windows.Automation.AutomationProperties.SetName(box, "합친 커밋의 메시지");
        var note = new TextBlock
        {
            Text = $"커밋 {commits.Count}개({commits[^1].Id} … {commits[0].Id})를 하나로 합칩니다. " +
                   "이 커밋들과 그 뒤의 커밋이 새로 만들어지므로, 이미 푸시한 커밋이면 원격과 이력이 달라져 강제 푸시가 필요합니다.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        };
        var accept = new Button { Content = "Squash", IsDefault = false, MinWidth = 72, Padding = new Thickness(8, 4, 8, 4) };
        var cancel = new Button
        {
            Content = "취소", IsCancel = true, MinWidth = 72, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0)
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0), Children = { accept, cancel }
        };
        var dialog = new Window
        {
            Owner = this, Title = "Squash commits", Width = 560, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, UseLayoutRounding = true, FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), FontSize = 13,
            Content = new StackPanel { Margin = new Thickness(20), Children = { note, box, buttons } }
        };
        dialog.SetResourceReference(BackgroundProperty, "Brush202633");
        dialog.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        dialog.DpiChanged += (_, _) => dialog.InvalidateMeasure();
        dialog.Loaded += (_, _) => box.Focus();
        box.TextChanged += (_, _) => accept.IsEnabled = box.Text.Trim().Length > 0;
        accept.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true ? box.Text.Trim() : null;
    }

    // The commits of the repository, with the outcome in the status bar; null when there is nothing to show.
    private async Task<IReadOnlyList<GitCommit>?> ReadRepositoryCommitsAsync(string root)
    {
        Status.Text = "커밋 이력 조회 중…";
        var commits = await Task.Run(() => GitStatus.ReadRepositoryHistoryAsync(root, CancellationToken.None));
        if (closing)
            return null;

        if (commits is not { Count: > 0 })
        {
            Status.Text = commits is null ? "커밋 이력을 조회할 수 없습니다." : "커밋 이력이 없습니다.";
            return null;
        }
        var name = Path.GetFileName(root);
        Status.Text = commits.Count < GitStatus.RepositoryHistoryLimit
            ? $"{name} · 커밋 {commits.Count}개"
            : $"{name} · 최근 커밋 {commits.Count}개만 표시";
        return commits;
    }

    private async Task ShowGitHistoryAsync(string root, GitChange change)
    {
        Status.Text = $"{change.Name} 이력 조회 중…";
        var commits = await Task.Run(() => GitStatus.ReadHistoryAsync(root, change, CancellationToken.None));
        if (closing)
            return;

        if (commits is not { Count: > 0 })
        {
            Status.Text = commits is null
                ? $"{change.Name}의 이력을 조회할 수 없습니다." : $"{change.Name}의 커밋 이력이 없습니다.";
            return;
        }
        Status.Text = $"{change.Name} · 커밋 {commits.Count}개";
        ShowToolTab("History", change.FullPath, new HistoryView(commits));
    }

    // A conflict is not a two-way diff. A new file (untracked, as all are in a repository just made)
    // is compared with nothing: all of it shows as added.
    private static bool CanCompare(GitChange change) => change.Code != "U" && (!change.Untracked || File.Exists(change.FullPath));

    // Enter on a change runs Compare with Unmodified.
    private async void HandleGitChangeKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None ||
            GitChangesList.SelectedItem is not GitChange change || gitChanges is not { } changes)
            return;

        e.Handled = true;
        if (CanCompare(change))
            await ShowGitDiffAsync(changes.Root, change);
        else
            Status.Text = $"{change.Name} · 비교할 이전 버전이 없습니다.";
    }

    private async Task ShowGitDiffAsync(string root, GitChange change)
    {
        Status.Text = $"{change.Name} 비교 중…";
        var path = change.FullPath;
        var basePath = change.OriginalPath ?? change.RelativePath;
        var unmodified = await ReadBaseAsync();
        if (closing)
            return;

        var leftLabel = $"{Path.GetFileName(basePath)} (HEAD)";
        // A staged change whose file has not changed since shows the file itself, which can be edited.
        if (!File.Exists(path) || change.Staged && !await IndexIsFileAsync())
        {
            // Neither the index nor a deleted file can be edited here, so both panes are read-only.
            var other = change.Staged
                ? await Task.Run(() => GitStatus.ReadTextAsync(root, "", change.RelativePath, CancellationToken.None))
                : "";
            if (closing || !IsText(unmodified) || !IsText(other))
                return;

            var rightLabel = $"{change.Name} ({(change.Staged ? "Index" : "Working tree")})";
            Status.Text = $"{change.Name} · {leftLabel} ↔ {rightLabel}";
            // Staged and unstaged changes of one file are different comparisons, so they get separate tabs.
            ShowToolTab(change.Staged ? "Diff (Staged)" : "Diff", path,
                new DiffView(leftLabel, rightLabel, CreateReadOnlyPane(unmodified!, path), CreateReadOnlyPane(other!, path)));
            return;
        }
        if (!IsText(unmodified))
            return;

        var tab = AllTabs().FirstOrDefault(item => item.Content is DiffView &&
            item.Tag is EditorTab open && StringComparer.OrdinalIgnoreCase.Equals(open.Path, path));
        if (tab is { Content: DiffView current })
            current.SetBase(unmodified!);
        else
        {
            EditorFile? file;
            try
            {
                file = await EditorFile.ReadAsync(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Status.Text = $"{change.Name} · {error.Message}";
                return;
            }
            if (closing || !IsText(file?.Text))
                return;

            // The right pane is a real editor of the working file. When the file is already open,
            // both tabs edit one document, so they cannot drift apart.
            var shared = FindEditor(path)?.Tag as EditorTab;
            var editor = CreateTextEditor(file!.Text, path);
            if (shared is not null)
                editor.Document = shared.Editor.Document;
            if (PythonEditorSupport.Handles(path))
                _ = new PythonEditorSupport(editor, path);
            else if (GoEditorSupport.Handles(path))
                _ = new GoEditorSupport(editor, path);
            else if (CppEditorSupport.Handles(path))
                _ = new CppEditorSupport(editor, path);
            else
                SimpleSyntax.Attach(editor, path);
            var caption = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            var (pickerBar, picker) = CreateProjectPicker();
            var document = new EditorTab(path, editor, shared?.Encoding ?? file.Encoding, caption,
                IsCSharp(path) ? new CSharpEditorSupport(editor, path) : null)
            {
                ProjectPicker = picker,
                Title = $"Diff - {change.Name}",
                Project = FindProjectOf(path),
                SolutionPath = activeSolution?.Root.PathHint
            };
            var view = new DiffView(leftLabel, $"{change.Name} (Working tree)", CreateReadOnlyPane(unmodified!, path), editor, pickerBar)
            {
                ReloadBase = ReadBaseAsync,
                EditRight = EditAt(path)
            };
            picker.SelectionChanged += (_, _) => ChooseProject(document);
            RefreshProjectPicker(document);
            tab = new TabItem { Content = view, ToolTip = path, Tag = document };
            tab.Header = CreateTabHeader(tab, caption);
            TrackModified(document);
            AttachEditorKeys(editor, path);
            UpdateEditorCaption(document);
            EditorTabs.Items.Add(tab);
            ApplyEditorSymbols(document);
        }

        Status.Text = $"{change.Name} · {leftLabel} ↔ {change.Name} (Working tree)";
        UpdateEditorVisibility();
        ActivateTab(tab);
        ((DiffView)tab.Content).FocusView();

        Task<string?> ReadBaseAsync() =>
            Task.Run(() => GitStatus.ReadTextAsync(root, "HEAD", basePath, CancellationToken.None));

        async Task<bool> IndexIsFileAsync()
        {
            try
            {
                var staged = await Task.Run(() => GitStatus.ReadTextAsync(root, "", change.RelativePath, CancellationToken.None));
                var current = (await EditorFile.ReadAsync(path))?.Text;
                // Line endings may differ between the two without the content having changed.
                return staged is not null && current is not null &&
                    staged.Replace("\r\n", "\n") == current.Replace("\r\n", "\n");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        bool IsText(string? text)
        {
            if (text is null)
                Status.Text = $"{change.Name} · 텍스트로 비교할 수 없는 파일입니다.";
            return text is not null;
        }
    }

    private static bool IsCSharp(string path) =>
        Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);

    private TextEditor CreateReadOnlyPane(string text, string path)
    {
        var editor = CreateTextEditor(text, path);
        editor.IsReadOnly = true;
        AttachEditorKeys(editor, path);
        if (IsCSharp(path))
            _ = new CSharpEditorSupport(editor, path, completion: false);
        else if (PythonEditorSupport.Handles(path))
            _ = new PythonEditorSupport(editor, path, completion: false);
        else if (GoEditorSupport.Handles(path))
            _ = new GoEditorSupport(editor, path, completion: false);
        else if (CppEditorSupport.Handles(path))
            _ = new CppEditorSupport(editor, path, completion: false);
        else
            SimpleSyntax.Attach(editor, path);
        return editor;
    }

    // A commit or pull moves HEAD, which is what open diffs compare against.
    private async void RefreshDiffBases()
    {
        foreach (var view in AllTabs().Select(tab => tab.Content).OfType<DiffView>().ToArray())
        {
            if (view.ReloadBase is { } reload && await reload() is { } text && !closing)
                view.SetBase(text);
        }
    }

    private ProjectSource? FindProjectOf(string path)
    {
        return workspaceRoot is { } root ? Find(root) : null;

        ProjectSource? Find(ExplorerNode node) =>
            StringComparer.OrdinalIgnoreCase.Equals(node.PathHint, path) && node.SourceProject is { } project
                ? project
                : node.Children.Select(Find).FirstOrDefault(found => found is not null);
    }

    private async Task UndoGitChangeAsync(string root, GitChange change, bool confirmed = false)
    {
        var prompt = change.Untracked
            ? $"{change.Name} 파일을 삭제합니다. 이 작업은 되돌릴 수 없습니다. 계속하시겠습니까?"
            : $"{change.Name}의 변경 내용을 버립니다. 이 작업은 되돌릴 수 없습니다. 계속하시겠습니까?";
        if (!confirmed && !ThemedQuestion.Confirm(this, "Undo Changes", prompt))
            return;

        var (succeeded, _) = await RunGitAsync("Undo Changes", "변경 내용을 되돌리는 중…",
            () => GitStatus.UndoAsync(root, change, CancellationToken.None));
        if (!succeeded || closing || FindEditor(change.FullPath) is not { Tag: EditorTab tab } editor)
            return;

        // An open tab still shows the discarded text.
        try
        {
            if (File.Exists(change.FullPath) && await EditorFile.ReadAsync(change.FullPath) is { } file)
            {
                tab.Editor.Document.Text = file.Text;
                tab.Editor.IsModified = false;
                UpdateEditorCaption(tab);
            }
            else
            {
                tab.Editor.IsModified = false;
                CloseEditor(editor);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = $"편집기를 새로 고칠 수 없습니다. · {error.Message}";
        }
    }

    private async void OpenGitChange(object sender, MouseButtonEventArgs e)
    {
        // A double click on a directory folds it and unfolds it.
        if (GitChangesList.SelectedItem is GitFolder folder && e.OriginalSource is FrameworkElement { DataContext: GitFolder })
        {
            e.Handled = true;
            ToggleGitFolded(folder.Section + "|" + folder.Path);
            return;
        }
        if (GitChangesList.SelectedItem is not GitChange change)
            return;

        e.Handled = true;
        // A double click compares, like Enter. A file with nothing to compare against is opened instead.
        if (gitChanges is { } changes && CanCompare(change))
            await ShowGitDiffAsync(changes.Root, change);
        else
            await OpenGitChangeAsync(change);
    }

    private async Task OpenGitChangeAsync(GitChange change)
    {
        if (!File.Exists(change.FullPath))
            return;

        await OpenEditorAsync(change.FullPath, FindProjectOf(change.FullPath));
    }
}
