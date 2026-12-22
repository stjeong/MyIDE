using System.Windows;
using System.Windows.Controls;

namespace MyIDE;

public partial class HistoryView : UserControl, IToolTabView
{
    internal HistoryView(IReadOnlyList<GitCommit> commits)
    {
        InitializeComponent();
        Commits.ItemsSource = commits;
        Commits.SelectionChanged += (_, _) =>
        {
            SelectionCounted?.Invoke(Commits.SelectedItems.Count, Commits.Items.Count);
            if (Commits.SelectedItems.Count == 1 && Commits.SelectedItem is GitCommit commit)
                Chosen?.Invoke(commit);
        };
        PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.F5 || Reload is null)
                return;

            e.Handled = true;
            await RefreshAsync();
        };
    }

    // Told how many commits are selected, and of how many, each time the selection changes.
    internal Action<int, int>? SelectionCounted { get; init; }

    // Told the commit when one alone is selected: the view of a whole repository shows its details.
    internal Action<GitCommit>? Chosen { get; init; }

    internal bool CanRefresh => Reload is not null;

    // Reads the list again for F5; null when it cannot be read, which leaves the list as it is.
    internal Func<Task<IReadOnlyList<GitCommit>?>>? Reload { get; init; }

    // Makes one commit of several that follow one another, given newest first; true when it did.
    // Only the view of a whole repository has it.
    internal Func<IReadOnlyList<GitCommit>, Task<bool>>? Squash { get; init; }

    // The selected commits in the order of the list, if they are two or more rows next to one another.
    private GitCommit[]? SelectedRun()
    {
        var rows = Commits.SelectedItems.Cast<GitCommit>()
            .Select(commit => (Commit: commit, Index: Commits.Items.IndexOf(commit)))
            .OrderBy(row => row.Index).ToArray();
        return rows.Length >= 2 && rows[^1].Index - rows[0].Index == rows.Length - 1
            ? rows.Select(row => row.Commit).ToArray() : null;
    }

    // Shows the window for pushing the history up to a commit; true when it was pushed.
    // Only the view of a whole repository has it.
    internal Func<GitCommit, Task<bool>>? Push { get; init; }

    // Asks for a tag and puts it on the commit; true when it did. Only the view of a whole repository has it.
    internal Func<GitCommit, Task<bool>>? NewTag { get; init; }

    // One commit can be pushed up to, or given a tag; a run of commits can be squashed. Anything else has no menu.
    private void ConfigureMenu(object sender, ContextMenuEventArgs e)
    {
        var push = Push is not null && Commits.SelectedItems.Count == 1;
        var squash = Squash is not null && SelectedRun() is not null;
        PushItem.Visibility = push ? Visibility.Visible : Visibility.Collapsed;
        SquashItem.Visibility = squash ? Visibility.Visible : Visibility.Collapsed;
        var tag = NewTag is not null && Commits.SelectedItems.Count == 1;
        TagItem.Visibility = tag ? Visibility.Visible : Visibility.Collapsed;
        if (refreshing || !push && !squash && !tag)
            e.Handled = true;
    }

    private async void PushSelected(object sender, RoutedEventArgs e)
    {
        if (Push is not null && Commits.SelectedItem is GitCommit commit && await Push(commit) && Reload is not null)
            await RefreshAsync();
    }

    private async void TagSelected(object sender, RoutedEventArgs e)
    {
        if (NewTag is not null && Commits.SelectedItem is GitCommit commit && await NewTag(commit) && Reload is not null)
            await RefreshAsync();
    }

    private async void SquashSelected(object sender, RoutedEventArgs e)
    {
        if (Squash is not null && SelectedRun() is { } commits && await Squash(commits) && Reload is not null)
            await RefreshAsync();
    }

    private bool refreshing;

    private async Task RefreshAsync()
    {
        if (refreshing)
            return;

        refreshing = true;
        try
        {
            if (await Reload!() is not { } commits)
                return;

            // The commits that were selected stay selected if they are still in the list, and the
            // one the keyboard was on keeps it.
            var selected = Commits.SelectedItems.Cast<GitCommit>().Select(commit => commit.Id).ToHashSet();
            var current = (Commits.SelectedItem as GitCommit)?.Id;
            var focused = Commits.IsKeyboardFocusWithin;
            Commits.ItemsSource = commits;
            foreach (var commit in commits.Where(commit => selected.Contains(commit.Id)))
                Commits.SelectedItems.Add(commit);
            if (commits.FirstOrDefault(commit => commit.Id == current) is { } same)
            {
                Commits.ScrollIntoView(same);
                Commits.UpdateLayout();
                if (focused)
                    (Commits.ItemContainerGenerator.ContainerFromItem(same) as ListViewItem)?.Focus();
            }
            else if (focused)
                Commits.Focus();
        }
        finally
        {
            refreshing = false;
        }
    }

    public void FocusView() => Commits.Focus();

    // The list read again, as F5 does: after a commit was made elsewhere.
    internal Task ReloadAsync() => Reload is null ? Task.CompletedTask : RefreshAsync();

    // After the newest commit was replaced by another: the list read again, with the new one selected.
    internal async Task ReloadWithNewestSelectedAsync()
    {
        if (Reload is null)
            return;
        await RefreshAsync();
        if (Commits.Items.Count > 0)
        {
            Commits.SelectedItems.Clear();
            Commits.SelectedItem = Commits.Items[0];
            Commits.ScrollIntoView(Commits.Items[0]);
        }
    }

    // GridView columns do not stretch; Message takes what the others leave so tags reach the right edge.
    private void FitMessageColumn(object sender, SizeChangedEventArgs e)
    {
        var others = ((GridView)Commits.View).Columns.Where(column => column != MessageColumn).Sum(column => column.Width);
        MessageColumn.Width = Math.Max(160, Commits.ActualWidth - others - SystemParameters.VerticalScrollBarWidth - 2);
    }
}
