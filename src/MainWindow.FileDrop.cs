using System.IO;
using System.Windows;
using System.Windows.Media;

namespace MyIDE;

// Files dragged from the Explorer of Windows onto the window open in the editor, and so do those
// chosen with "파일 열기" of the menu.
public partial class MainWindow
{
    // Any files, with or without a project open: each gets an editor tab, the last one in front.
    private async void OpenFiles(object sender, RoutedEventArgs e)
    {
        if (closing)
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "파일 열기", Filter = "모든 파일 (*.*)|*.*", CheckFileExists = true, Multiselect = true
        };
        // Starts where the file being edited is, or else in the project.
        var near = (EditorTabs.SelectedItem as System.Windows.Controls.TabItem)?.Tag is EditorTab { Path: { } current }
            ? Path.GetDirectoryName(current) : OpenWorkspace is { } workspace
                ? Directory.Exists(workspace) ? workspace : Path.GetDirectoryName(workspace) : null;
        if (near is not null && Directory.Exists(near))
            dialog.InitialDirectory = near;
        if (dialog.ShowDialog(this) != true)
            return;
        foreach (var path in dialog.FileNames)
        {
            if (closing)
                return;
            await OpenEditorAsync(path, null);
        }
    }

    private void AcceptFileDrops()
    {
        AllowDrop = true;
        // Tunnelling, since the editors take drops themselves (text) and would refuse files.
        PreviewDragEnter += FileDragOver;
        PreviewDragOver += FileDragOver;
        PreviewDrop += FilesDropped;
    }

    // The boxes of file-diff take a dropped file as the file to compare.
    private static bool DropsOnFileDiff(DragEventArgs e)
    {
        for (var element = e.OriginalSource as DependencyObject; element is not null;
             element = element is Visual or System.Windows.Media.Media3D.Visual3D
                 ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element))
        {
            if (element is FileDiffView)
                return true;
        }
        return false;
    }

    private void FileDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || DropsOnFileDiff(e))
            return;
        e.Effects = closing ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void FilesDropped(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop) || DropsOnFileDiff(e))
            return;
        e.Handled = true;
        if (closing || e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
            return;
        Activate();
        // A solution among them is opened as "솔루션 열기" does, the first one if there are more. After
        // the drop is over: it may ask a question, and the program the files came from waits for the drop.
        if (paths.FirstOrDefault(path => Path.GetExtension(path).Equals(".sln", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(path)) is { } solution)
        {
            paths = paths.Where(path => !Path.GetExtension(path).Equals(".sln", StringComparison.OrdinalIgnoreCase)).ToArray();
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            if (closing)
                return;
            if (renaming)
                Status.Text = "이름을 바꾸는 동안에는 솔루션을 열 수 없습니다.";
            else
                await OpenRequestedAsync(solution);
        }
        var skipped = 0;
        foreach (var path in paths)
        {
            if (closing)
                return;
            if (File.Exists(path))
                await OpenEditorAsync(path, null);
            else
                skipped++;
        }
        if (skipped > 0)
            Status.Text = $"폴더는 편집 창으로 열 수 없습니다. · {skipped}개 건너뜀";
    }
}
