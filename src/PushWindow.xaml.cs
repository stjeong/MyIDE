using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

// Shows what a push of the history up to one commit would send, and sends it.
public partial class PushWindow : Window
{
    private readonly string root;
    private readonly GitCommit commit;
    private bool busy;
    private int request;
    private IReadOnlyList<GitCommit> replaced = [];

    internal PushWindow(string root, GitCommit commit, PushTarget target)
    {
        this.root = root;
        this.commit = commit;
        InitializeComponent();
        Title = $"Push Commits to {Path.GetFileName(root)}";
        Source.Text = commit.Id;
        foreach (var remote in target.Remotes)
            Remote.Items.Add(remote);
        Branch.Text = target.Branch;
        // Selecting the remote reads the commits for the first time.
        Remote.SelectedItem = target.Remote;
        DpiChanged += (_, _) => InvalidateMeasure();
    }

    private void BranchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        // Enter in the branch box shows what that branch would get; it does not push yet.
        e.Handled = true;
        TargetChanged(sender, e);
    }

    private async void TargetChanged(object sender, RoutedEventArgs e)
    {
        if (Remote.SelectedItem is not string remote || busy)
            return;

        var branch = Branch.Text.Trim();
        var current = ++request;
        PushButton.IsEnabled = false;
        if (branch.Length == 0)
        {
            Outgoing.ItemsSource = null;
            Note.Text = "원격 브랜치 이름을 입력하세요.";
            return;
        }

        Note.Text = "푸시할 커밋을 확인하는 중…";
        var commits = await Task.Run(() => GitStatus.ReadOutgoingAsync(root, remote, branch, commit.Id, CancellationToken.None));
        var gone = await Task.Run(() => GitStatus.ReadReplacedAsync(root, remote, branch, commit.Id, CancellationToken.None));
        if (current != request)
            return;
        replaced = gone;

        Outgoing.ItemsSource = commits;
        Note.Text = commits is null ? "푸시할 커밋을 확인할 수 없습니다."
            : commits.Count == 0 ? $"{remote}/{branch}에 새로 보낼 커밋이 없습니다. 태그만 보내거나 Force push를 할 수 있습니다."
            : $"커밋 {commits.Count}개를 {remote}/{branch}(으)로 보냅니다.";
        // The remote has commits this history does not: they were squashed or amended here, or came from elsewhere.
        if (commits is not null && replaced.Count > 0)
            Note.Text += $"\n{remote}/{branch}에는 이 이력에 없는 커밋이 {replaced.Count}개 있습니다 (커밋을 합치거나 고친 경우). " +
                         "그대로는 거부되므로 Force push로 원격 이력을 바꿔야 합니다.";
        PushButton.IsEnabled = commits is not null;
        if (commits is { Count: > 0 })
            Outgoing.SelectedIndex = 0;
        else
            ShowFiles(null);
    }

    private async void CommitSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Outgoing.SelectedItem is not GitCommit selected)
        {
            ShowFiles(null);
            return;
        }

        var files = await Task.Run(() => GitStatus.ReadCommitFilesAsync(root, selected.Id, CancellationToken.None));
        if (ReferenceEquals(Outgoing.SelectedItem, selected))
            ShowFiles(files);
    }

    private void ShowFiles(IReadOnlyList<CommitFile>? files)
    {
        Files.ItemsSource = files;
        FileCount.Text = files is null ? "" : files.Count == 1 ? "1 file" : $"{files.Count} files";
    }

    private async void Push(object sender, RoutedEventArgs e)
    {
        if (busy || Remote.SelectedItem is not string remote || Branch.Text.Trim() is not { Length: > 0 } branch)
            return;

        // A push the remote would reject as not a fast-forward is offered as a force push, naming what goes.
        var force = Force.IsChecked == true || replaced.Count > 0;
        var lost = replaced.Count == 0 ? "원격에만 있는 커밋은 사라집니다."
            : $"원격의 다음 커밋 {replaced.Count}개가 사라집니다:\n" +
              string.Join("\n", replaced.Take(10).Select(old => $"  {old.Id}  {old.Message}")) +
              (replaced.Count > 10 ? $"\n  … 외 {replaced.Count - 10}개" : "") +
              "\n\n합치거나 고치기 전의 커밋이면 계속해도 됩니다. 다른 곳에서 올린 커밋이면 취소하고 먼저 Pull 하세요.";
        if (force && MessageBox.Show(this,
                $"{remote}/{branch}의 이력을 {commit.Id}까지의 이력으로 덮어씁니다 (Force push). {lost}\n\n계속할까요?",
                "Force push", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            return;

        var tags = PushTags.IsChecked == true ? (string)((ComboBoxItem)TagMode.SelectedItem).Tag : null;
        busy = true;
        PushButton.IsEnabled = Remote.IsEnabled = Branch.IsEnabled = false;
        Note.Text = "푸시하는 중…";
        var (succeeded, message) = await Task.Run(() =>
            GitStatus.PushCommitAsync(root, remote, branch, commit.Id, tags, force, CancellationToken.None));
        busy = false;
        if (succeeded)
        {
            DialogResult = true;
            return;
        }

        PushButton.IsEnabled = Remote.IsEnabled = Branch.IsEnabled = true;
        Note.Text = "푸시하지 못했습니다.";
        MessageBox.Show(this, message, "Push", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
