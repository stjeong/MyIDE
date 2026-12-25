using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

namespace MyIDE;

// Files that are open in editors and are changed by another program: every two seconds, and when
// MyIDE comes to the front, the time and size of each on disk are compared with what they were
// when it was read or saved. A file that changed is read again; one with changes of its own in the
// editor is read again only after asking, as that discards them. The solution file is watched the
// same way: when it changed, the explorer reads the solution again after asking.
public partial class MainWindow
{
    private bool checkingExternalChanges;

    private void StartExternalChangeChecks()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += async (_, _) =>
        {
            await CheckExternalChangesAsync();
            await CheckSolutionChangeAsync();
        };
        timer.Start();
        Activated += async (_, _) =>
        {
            await CheckExternalChangesAsync();
            await CheckSolutionChangeAsync();
        };
        Closed += (_, _) => timer.Stop();
    }

    // The time of the last write and the length of a file; null when it is not there or cannot be asked.
    private static (DateTime Written, long Length)? DiskStamp(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? (file.LastWriteTimeUtc, file.Length) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    // The solution file as the explorer shows it: its time and size when it was read, or when MyIDE
    // last wrote it itself.
    private (DateTime Written, long Length)? solutionStamp;
    private bool checkingSolutionChange;

    private void KeepSolutionStamp()
    {
        if (activeSolution?.Root.PathHint is { } path)
            solutionStamp = DiskStamp(path);
    }

    // The solution file changed by another program, or saved in an editor here: the explorer reads
    // the solution again if the user says so. Asked once for a change.
    private async Task CheckSolutionChangeAsync()
    {
        if (checkingSolutionChange || closing || renaming || solutionLoad is not null || projectOperation is not null ||
            debugger is not null || activeSolution is not { Root.PathHint: { } path } solution)
            return;
        checkingSolutionChange = true;
        try
        {
            var stamp = await Task.Run(() => DiskStamp(path));
            // Gone, as while another program writes it anew: looked at again when it is back.
            if (stamp is null || stamp == solutionStamp || closing || !ReferenceEquals(activeSolution, solution) ||
                renaming || solutionLoad is not null || projectOperation is not null || debugger is not null)
                return;
            if (solutionStamp is null)
            {
                solutionStamp = stamp;
                return;
            }
            // Asked when MyIDE is in front and no other dialog is; until then the change waits.
            if (ComponentDispatcher.IsThreadModal || !Application.Current.Windows.OfType<Window>().Any(window => window.IsActive))
                return;
            solutionStamp = stamp;
            var name = Path.GetFileName(path);
            if (ThemedQuestion.Ask(this, "솔루션 파일이 변경됨",
                    $"{name} 파일이 변경됐습니다. 솔루션 탐색기를 새로 고칠까요?",
                    $"{path}\n\n\"예\"를 고르면 솔루션을 다시 읽습니다. \"아니요\"를 고르면 솔루션 탐색기를 지금 그대로 둡니다.") != true)
            {
                Status.Text = $"{name} · 변경됐지만 솔루션 탐색기는 그대로 둡니다.";
                return;
            }
            if (closing || !ReferenceEquals(activeSolution, solution) || solutionLoad is not null)
                return;
            await LoadSolutionAsync(path);
        }
        finally
        {
            checkingSolutionChange = false;
        }
    }

    private async Task CheckExternalChangesAsync()
    {
        if (checkingExternalChanges || closing)
            return;
        checkingExternalChanges = true;
        try
        {
            // One editor for a file: its diff tabs work on the same document.
            var open = AllTabs().Select(tab => tab.Tag).OfType<EditorTab>()
                .Where(tab => !tab.Editor.IsReadOnly && !MetadataSource.IsGenerated(tab.Path))
                .GroupBy(tab => tab.Editor.Document).Select(group => group.First()).ToList();
            if (open.Count == 0)
                return;
            var stamps = await Task.Run(() => open.Select(tab => DiskStamp(tab.Path)).ToList());
            for (var index = 0; index < open.Count && !closing; index++)
            {
                var (tab, stamp) = (open[index], stamps[index]);
                // Gone, as while another program writes it anew: looked at again when it is back.
                if (stamp is null)
                    continue;
                if (tab.Disk is null)
                {
                    tab.Disk = stamp;
                    continue;
                }
                if (tab.Disk == stamp)
                    continue;

                EditorFile? file;
                try
                {
                    file = await EditorFile.ReadAsync(tab.Path);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // Still being written: the next look reads it.
                    continue;
                }
                if (closing)
                    return;
                if (file is null || file.Text == tab.Editor.Document.Text)
                {
                    tab.Disk = stamp;
                    continue;
                }
                var name = Path.GetFileName(tab.Path);
                if (tab.Editor.IsModified)
                {
                    // Asked when MyIDE is in front and no other dialog is; until then the file waits.
                    if (ComponentDispatcher.IsThreadModal || !Application.Current.Windows.OfType<Window>().Any(window => window.IsActive))
                        continue;
                    tab.Disk = stamp;
                    if (ThemedQuestion.Ask(this, "파일이 외부에서 변경됨",
                            $"{name} 파일이 다른 프로그램에서 변경됐습니다. 다시 읽을까요?",
                            $"{tab.Path}\n\n편집기에 저장하지 않은 변경 내용이 있습니다. 다시 읽으면 그 내용은 사라집니다. " +
                            "\"아니요\"를 고르면 편집 중인 내용을 그대로 두며, 저장하면 디스크의 변경 내용을 덮어씁니다.") != true)
                    {
                        Status.Text = $"{name} · 외부에서 변경됐지만 편집 중인 내용을 유지합니다.";
                        continue;
                    }
                    if (closing)
                        return;
                }
                tab.Disk = stamp;
                ReplaceEditorText(tab, file.Text);
                Status.Text = $"{name} · 외부에서 변경되어 다시 읽었습니다.";
            }
        }
        finally
        {
            checkingExternalChanges = false;
        }
    }

    // The text of the file as it is on disk now, with the caret and the scroll position kept where they can be.
    private void ReplaceEditorText(EditorTab tab, string text)
    {
        var editor = tab.Editor;
        var (line, column, scroll) = (editor.TextArea.Caret.Line, editor.TextArea.Caret.Column, editor.VerticalOffset);
        editor.Document.Text = text;
        editor.IsModified = false;
        line = Math.Clamp(line, 1, editor.Document.LineCount);
        editor.TextArea.Caret.Line = line;
        editor.TextArea.Caret.Column = Math.Clamp(column, 1, editor.Document.GetLineByNumber(line).Length + 1);
        editor.ScrollToVerticalOffset(scroll);
        foreach (var same in AllTabs().Select(item => item.Tag).OfType<EditorTab>().Where(same => same.Editor.Document == editor.Document))
            UpdateEditorCaption(same);
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }
}
