using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MyIDE;

// "Git Commit", a tab of the group below the solution explorer: the message of the commit that is chosen in
// a "Git Repository" tab and the files it changed, as a tree of their directories. A file opens
// as a comparison of what it was before the commit with what the commit made of it.
public partial class MainWindow
{
    private sealed record CommitFileItem(string Root, string Commit, CommitFile File);

    private int commitShown;
    // Of the commit that is shown: its repository, its whole message, and whether the current branch
    // is at it, which is when "Amend" can give it another message.
    private string? commitRoot;
    private string commitMessage = "";
    private bool commitIsHead;

    private async void ShowCommitDetails(string root, GitCommit commit)
    {
        var turn = ++commitShown;
        CommitId.Text = commit.Id;
        CommitText.Text = commit.Message;
        CommitAuthor.Text = commit.Author;
        CommitDate.Text = commit.Date.ToString("yyyy-MM-dd");
        CommitDate.ToolTip = commit.DateText;
        CommitFilesHeader.Text = "Changes";
        CommitFiles.Items.Clear();
        // Not to be edited until the whole message is there.
        (commitRoot, commitMessage, commitIsHead) = (root, commit.Message, false);
        CommitText.IsReadOnly = true;
        AmendHint.Text = "";
        UpdateAmendButton();
        CommitTab.Visibility = Visibility.Visible;
        CommitTab.IsChecked = true;
        ShowLowerPane();

        var reading = Task.Run(() => GitStatus.ReadMessagesAsync(root, [commit.Id], CancellationToken.None));
        var files = await Task.Run(() => GitStatus.ReadCommitFilesAsync(root, commit.Id, CancellationToken.None));
        var message = await reading;
        var head = message is not null && await Task.Run(() => GitStatus.IsHeadAsync(root, commit.Id, CancellationToken.None));
        // Another commit was chosen meanwhile.
        if (closing || turn != commitShown)
            return;
        if (message is not null)
        {
            commitMessage = message;
            CommitText.Text = message;
        }
        commitIsHead = head;
        CommitText.IsReadOnly = !head;
        AmendHint.Text = head ? "" : "현재 브랜치의 마지막 커밋만 메시지를 바꿀 수 있습니다.";
        UpdateAmendButton();
        if (files is null)
        {
            CommitFilesHeader.Text = "Changes · 읽을 수 없습니다.";
            return;
        }
        CommitFilesHeader.Text = $"Changes ({files.Count})";
        // A directory with its files below it; those of the root of the repository come last, by themselves.
        foreach (var group in files.GroupBy(file => Path.GetDirectoryName(file.Path.Replace('/', '\\')) ?? "", StringComparer.OrdinalIgnoreCase)
                     .OrderBy(group => group.Key.Length == 0).ThenBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            ItemsControl parent = CommitFiles;
            if (group.Key.Length > 0)
            {
                var folder = new TreeViewItem { Header = CommitEntry("", group.Key, null), IsExpanded = true, ToolTip = group.Key };
                folder.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
                CommitFiles.Items.Add(folder);
                parent = folder;
            }
            foreach (var file in group.OrderBy(file => Path.GetFileName(file.Path), StringComparer.OrdinalIgnoreCase))
            {
                var item = new TreeViewItem
                {
                    Header = CommitEntry("", Path.GetFileName(file.Path), file.Code), Tag = new CommitFileItem(root, commit.Id, file),
                    ToolTip = $"{file.Path} · {StateOf(file.Code)}"
                };
                item.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
                parent.Items.Add(item);
            }
        }

        static string StateOf(string code) => code switch
        {
            "A" => "Added", "D" => "Deleted", "R" => "Renamed", "C" => "Copied", "T" => "Type changed", _ => "Modified"
        };
    }

    // An icon, the name, and for a file the letter of what the commit did to it.
    private static StackPanel CommitEntry(string glyph, string name, string? code)
    {
        var icon = new TextBlock
        {
            Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, Margin = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        // A folder in the yellow folders have in either theme.
        if (code is null)
            icon.Foreground = new SolidColorBrush(Color.FromRgb(0xD9, 0xB3, 0x6C));
        else
            icon.SetResourceReference(TextBlock.ForegroundProperty, "BrushB8C0CF");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2), Children = { icon, new TextBlock { Text = name } } };
        if (code is not null)
        {
            var state = new TextBlock { Text = code, Margin = new Thickness(12, 0, 0, 0), FontWeight = FontWeights.SemiBold };
            state.SetResourceReference(TextBlock.ForegroundProperty, "BrushB8C0CF");
            row.Children.Add(state);
        }
        return row;
    }

    private static string MessageOf(string text) => text.Replace("\r\n", "\n").Trim();

    private void CommitTextChanged(object sender, TextChangedEventArgs e) => UpdateAmendButton();

    private void UpdateAmendButton()
    {
        if (AmendButton is null)
            return;
        var message = MessageOf(CommitText.Text);
        AmendButton.IsEnabled = commitIsHead && !gitBusy && message.Length > 0 && message != MessageOf(commitMessage);
    }

    // "Amend": the message as it was edited replaces that of the commit, which makes a new commit of it.
    private async void AmendCommitMessage(object sender, RoutedEventArgs e)
    {
        if (gitBusy || !commitIsHead || commitRoot is not { } root)
            return;
        var (id, message) = (CommitId.Text, MessageOf(CommitText.Text));
        var pushed = await Task.Run(() => GitStatus.IsPushedAsync(root, id, CancellationToken.None));
        if (closing || gitBusy || id != CommitId.Text)
            return;
        if (pushed && ThemedQuestion.Ask(this, "Amend", $"커밋 {id}은(는) 이미 푸시한 커밋입니다. 메시지를 바꿀까요?",
                "메시지를 바꾸면 커밋이 새로 만들어져 원격과 이력이 달라지므로, 다음 푸시는 강제 푸시가 됩니다.") != true)
            return;

        var (succeeded, _) = await RunGitAsync("Amend", "커밋 메시지를 바꾸는 중…",
            () => GitStatus.AmendMessageAsync(root, id, message, CancellationToken.None));
        if (!succeeded || closing)
        {
            UpdateAmendButton();
            return;
        }
        // The commit has another id now: the list of the repository shows it, or else this pane alone.
        var view = AllTabs().Where(tab => tab.Tag is ToolTab { Kind: "Git Repository" } tool &&
                StringComparer.OrdinalIgnoreCase.Equals(tool.Path, root))
            .Select(tab => tab.Content).OfType<HistoryView>().FirstOrDefault();
        if (view is not null)
            await view.ReloadWithNewestSelectedAsync();
        else if (await ReadRepositoryCommitsAsync(root) is { Count: > 0 } commits && !closing)
            ShowCommitDetails(root, commits[0]);
        if (!closing)
            Status.Text = "Amend 완료 · 커밋 메시지를 바꿨습니다.";
    }

    private void CloseCommitPane(object sender, RoutedEventArgs e)
    {
        commitShown++;
        CommitTab.Visibility = Visibility.Collapsed;
        GitTab.IsChecked = true;
        ShowLowerPane();
    }

    // A "Git Repository" tab is being closed: "Git Commit", which shows a commit chosen there, gives
    // way to "Git Changes", or is closed when there is no "Git Changes" tab to go to.
    private void RepositoryTabClosed(TabItem tab)
    {
        if (closing || tab.Tag is not ToolTab { Kind: "Git Repository" } || CommitTab.Visibility != Visibility.Visible)
            return;
        if (GitTab.Visibility != Visibility.Visible)
            CloseCommitPane(tab, new RoutedEventArgs());
        else if (CommitTab.IsChecked == true)
            GitTab.IsChecked = true;
    }

    private void OpenCommitFile(object sender, MouseButtonEventArgs e)
    {
        if (CommitFiles.SelectedItem is TreeViewItem { Tag: CommitFileItem item })
        {
            e.Handled = true;
            _ = ShowCommitFileAsync(item);
        }
    }

    private void CommitFilesKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && CommitFiles.SelectedItem is TreeViewItem { Tag: CommitFileItem item })
        {
            e.Handled = true;
            _ = ShowCommitFileAsync(item);
        }
    }

    // The file before the commit on the left and after it on the right, neither to be edited.
    private async Task ShowCommitFileAsync(CommitFileItem item)
    {
        var (root, commit, file) = item;
        var name = Path.GetFileName(file.Path);
        var before = file.Code == "A" ? "" :
            await Task.Run(() => GitStatus.ReadTextAsync(root, commit + "^", file.Path, CancellationToken.None));
        var after = file.Code == "D" ? "" :
            await Task.Run(() => GitStatus.ReadTextAsync(root, commit, file.Path, CancellationToken.None));
        if (closing)
            return;
        if (before is null || after is null)
        {
            Status.Text = $"{name} · 텍스트로 비교할 수 없는 파일입니다.";
            return;
        }
        var path = Path.Combine(root, file.Path.Replace('/', '\\'));
        ShowToolTab($"Diff {commit}", path,
            new DiffView($"{name} ({commit}^)", $"{name} ({commit})", CreateReadOnlyPane(before, path), CreateReadOnlyPane(after, path)));
        Status.Text = $"{name} · {commit}^ ↔ {commit}";
    }
}
