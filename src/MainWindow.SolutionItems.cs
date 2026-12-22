using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

// "Add > Existing Item..." of a solution folder.
public partial class MainWindow
{
    private async void AddExistingSolutionItems(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: ExplorerNode folder } || activeSolution is not { Root.PathHint: { } solutionPath } solution ||
            folder.SolutionEntryId is not { } id || solutionLoad is not null || projectOperation is not null || renaming)
            return;

        var directory = Path.GetDirectoryName(Path.GetFullPath(solutionPath))!;
        var names = SolutionItemAddition.FolderNames(solution.Root, folder) ?? [];
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"Add Existing Item - {folder.Name}", Filter = "모든 파일 (*.*)|*.*", CheckFileExists = true, Multiselect = true,
            // The folder taken for a directory, or the nearest one above it that there is.
            InitialDirectory = SolutionItemAddition.NearestDirectory(directory, names)
        };
        if (dialog.ShowDialog(this) != true || closing || !ReferenceEquals(activeSolution, solution) ||
            solutionLoad is not null || projectOperation is not null || renaming)
            return;

        var files = dialog.FileNames;
        var added = 0;
        renaming = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            var file = await EditorFile.ReadAsync(solutionPath) ?? throw new InvalidDataException($"솔루션 파일을 읽을 수 없습니다.\n{solutionPath}");
            if (SolutionItemAddition.Add(file.Text, solutionPath, id, files) is not var (updated, count))
                throw new InvalidDataException("솔루션 파일에서 이 폴더를 찾지 못했습니다.");
            added = count;
            if (count > 0)
                File.WriteAllBytes(solutionPath, [.. file.Encoding.GetPreamble(), .. file.Encoding.GetBytes(updated)]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or EncoderFallbackException or InvalidDataException)
        {
            Status.Text = $"항목을 추가할 수 없습니다. · {error.Message}";
            return;
        }
        finally
        {
            renaming = false;
            CommandManager.InvalidateRequerySuggested();
        }
        if (closing)
            return;
        if (added > 0)
            await LoadSolutionAsync(solutionPath);
        var skipped = files.Length - added;
        Status.Text = $"{folder.Name} · 솔루션 항목 {added}개 추가" + (skipped > 0 ? $" · 이미 있는 항목 {skipped}개 제외" : "");
    }
}
