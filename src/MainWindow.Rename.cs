using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Xml;

namespace MyIDE;

public partial class MainWindow
{
    private bool renaming;

    private static bool CanRenameNode(ExplorerNode node) =>
        node.IsFolder
            ? node.SolutionEntryId is not null || Directory.Exists(node.DirectoryPath)
            : CanOpenInEditor(node);

    private async void RenameBoxVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var box = (TextBox)sender;
        if (!box.IsVisible || box.DataContext is not ExplorerNode { IsRenaming: true } node)
            return;

        box.Text = node.IsFolder ? node.Name : Path.GetFileName(node.PathHint) ?? "";
        await Dispatcher.Yield(DispatcherPriority.Input);
        if (box.IsVisible && box.DataContext == node && node.IsRenaming)
        {
            box.Focus();
            var extension = node.IsFolder ? "" : Path.GetExtension(box.Text);
            box.Select(0, extension.Length == box.Text.Length ? box.Text.Length : box.Text.Length - extension.Length);
        }
    }

    private void CancelInlineRename(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!renaming && ((TextBox)sender).DataContext is ExplorerNode { IsRenaming: true } node)
            node.SetRenaming(false);
    }

    private async void HandleRenameBoxKey(object sender, KeyEventArgs e)
    {
        var box = (TextBox)sender;
        if (box.DataContext is not ExplorerNode { IsRenaming: true } node || e.Key is not (Key.Enter or Key.Escape))
            return;

        e.Handled = true;
        if (renaming)
            return;
        if (e.Key == Key.Escape)
        {
            node.SetRenaming(false);
            SolutionTree.Focus();
            return;
        }
        if (activeSolution is not { } solution || solutionLoad is not null)
            return;

        var name = box.Text;
        if (string.IsNullOrWhiteSpace(name))
        {
            Status.Text = "파일 또는 폴더 이름을 입력하세요.";
            return;
        }
        if (name == (node.IsFolder ? node.Name : Path.GetFileName(node.PathHint)))
        {
            node.SetRenaming(false);
            SolutionTree.Focus();
            return;
        }

        renaming = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            var plan = await Task.Run(() => ExplorerRename.PrepareAsync(solution, node, name));
            if (closing)
                return;

            var editors = AllTabs()
                .Where(tab => tab.Tag is EditorTab editor && plan.Affects(editor.Path)).ToArray();
            if (editors.Any(tab => ((EditorTab)tab.Tag).Editor.IsModified))
            {
                Status.Text = "이름을 변경하려면 관련 편집 탭의 변경 내용을 먼저 저장하세요.";
                return;
            }

            plan.Apply();
            foreach (var tab in editors)
                CloseEditor(tab);

            var solutionPath = plan.MapPath(solution.Root.PathHint!);
            var stateSaved = SaveWorkspaceTree(plan, node);
            workspaceRoot = null;
            node.SetRenaming(false);
            await LoadSolutionAsync(solutionPath);
            if (!stateSaved)
                Status.Text += " · 솔루션 탐색기 상태 저장 실패";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
                                      XmlException or NotSupportedException or EncoderFallbackException)
        {
            Status.Text = $"이름을 변경할 수 없습니다. · {error.Message}";
        }
        finally
        {
            renaming = false;
            if (node.IsRenaming && !box.IsKeyboardFocused)
                node.SetRenaming(false);
            CommandManager.InvalidateRequerySuggested();
        }
    }
}
