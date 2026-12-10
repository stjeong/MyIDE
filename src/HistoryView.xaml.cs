using System.Windows;
using System.Windows.Controls;

namespace MyIDE;

public partial class HistoryView : UserControl, IToolTabView
{
    internal HistoryView(IReadOnlyList<GitCommit> commits)
    {
        InitializeComponent();
        Commits.ItemsSource = commits;
        PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.F5 || Reload is null)
                return;

            e.Handled = true;
            await RefreshAsync();
        };
    }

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

    // One commit can be pushed up to; a run of commits can be squashed. Anything else has no menu.
    private void ConfigureMenu(object sender, ContextMenuEventArgs e)
    {
        var push = Push is not null && Commits.SelectedItems.Count == 1;
        var squash = Squash is not null && SelectedRun() is not null;
        PushItem.Visibility = push ? Visibility.Visible : Visibility.Collapsed;
        SquashItem.Visibility = squash ? Visibility.Visible : Visibility.Collapsed;
        if (refreshing || !push && !squash)
            e.Handled = true;
    }

    private async void PushSelected(object sender, RoutedEventArgs e)
    {
        if (Push is not null && Commits.SelectedItem is GitCommit commit && await Push(commit) && Reload is not null)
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

            // The commit that was selected stays selected if it is still in the list.
            var selected = (Commits.SelectedItem as GitCommit)?.Id;
            Commits.ItemsSource = commits;
            if (commits.FirstOrDefault(commit => commit.Id == selected) is { } same)
            {
                Commits.SelectedItem = same;
                Commits.ScrollIntoView(same);
            }
        }
        finally
        {
            refreshing = false;
        }
    }

    public void FocusView() => Commits.Focus();

    // GridView columns do not stretch; Message takes what the others leave so tags reach the right edge.
    private void FitMessageColumn(object sender, SizeChangedEventArgs e)
    {
        var others = ((GridView)Commits.View).Columns.Where(column => column != MessageColumn).Sum(column => column.Width);
        MessageColumn.Width = Math.Max(160, Commits.ActualWidth - others - SystemParameters.VerticalScrollBarWidth - 2);
    }
}
