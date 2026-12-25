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
    // While MyIDE changes files of the solution itself. What it wrote to the solution file by then
    // is not a change of another program (MainWindow.ExternalChanges.cs).
    private bool renaming
    {
        get => changingFiles;
        set
        {
            changingFiles = value;
            if (!value)
                KeepSolutionStamp();
        }
    }
    private bool changingFiles;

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

    // In a folder project the name of a node is the name of its file or directory, and nothing
    // else names it: the rename is that of the file. The tabs that edit it follow to the new path.
    private async Task RenameInFolderProjectAsync(FolderProject project, ExplorerNode node, TextBox box)
    {
        var name = box.Text.Trim();
        var source = node.IsFolder ? node.DirectoryPath : node.PathHint;
        if (source is null || ReferenceEquals(node.Original ?? node, workspaceRoot))
            return;
        if (name.Length == 0)
        {
            Status.Text = "파일 또는 폴더 이름을 입력하세요.";
            return;
        }
        if (name == Path.GetFileName(source))
        {
            node.SetRenaming(false);
            SolutionTree.Focus();
            return;
        }

        renaming = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            ExplorerRename.ValidateName(name);
            var target = Path.Combine(Path.GetDirectoryName(source)!, name);
            // Another letter case alone is the same entry of the directory, which is no obstacle.
            if (!StringComparer.OrdinalIgnoreCase.Equals(source, target) && (File.Exists(target) || Directory.Exists(target)))
            {
                Status.Text = $"이름을 변경할 수 없습니다. · 같은 이름이 이미 있습니다: {name}";
                return;
            }

            var prefix = source.TrimEnd('\\') + "\\";
            string? Moved(string path) =>
                StringComparer.OrdinalIgnoreCase.Equals(path, source) ? target
                : node.IsFolder && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? Path.Combine(target, path[prefix.Length..])
                : null;
            var editors = AllTabs().Where(tab => tab.Tag is EditorTab editor && Moved(editor.Path) is not null).ToArray();
            if (editors.Any(tab => ((EditorTab)tab.Tag).Editor.IsModified))
            {
                Status.Text = "이름을 변경하려면 관련 편집 탭의 변경 내용을 먼저 저장하세요.";
                return;
            }
            var reopen = editors.Where(tab => tab.Content is not DiffView)
                .Select(tab => Moved(((EditorTab)tab.Tag).Path)!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var active = (EditorTabs.SelectedItem as TabItem)?.Tag is EditorTab current ? Moved(current.Path) : null;

            if (node.IsFolder)
                Directory.Move(source, target);
            else
                File.Move(source, target);
            foreach (var tab in editors)
                CloseEditor(tab);

            node.SetRenaming(false);
            var search = ExplorerSearch.Text;
            await LoadFolderAsync(project.Directory, project.Type);
            if (closing || folderProject is not { } reloaded || !StringComparer.OrdinalIgnoreCase.Equals(reloaded.Directory, project.Directory))
                return;
            RestoreExplorerSearch(search);
            foreach (var path in reopen.Where(path => path != active).Append(active).OfType<string>().Where(File.Exists))
                await OpenEditorAsync(path, null);
            if (closing)
                return;
            // In the tree as it is shown: with a search that is a copy, which may not have the node any more.
            if ((SolutionTree.ItemsSource as ExplorerNode[])?.FirstOrDefault() is { } root && ChainTo(root, target) is { } chain)
                SelectExplorerChain(chain, focus: true);
            Status.Text = $"이름을 변경했습니다. · {Path.GetFileName(source)} → {name}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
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

        // The nodes from the root down to the one of the path.
        static List<ExplorerNode>? ChainTo(ExplorerNode node, string path)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(node.IsFolder ? node.DirectoryPath : node.PathHint, path))
                return [node];
            foreach (var child in node.Children)
            {
                if (ChainTo(child, path) is { } chain)
                {
                    chain.Insert(0, node);
                    return chain;
                }
            }
            return null;
        }
    }

    // Loading the tree again empties the search box: after a rename the search is as it was.
    private void RestoreExplorerSearch(string text)
    {
        if (text.Trim().Length == 0 && !ExplorerFiltered)
            return;
        ExplorerSearch.Text = text;
        explorerSearchTimer?.Stop();
        ApplyExplorerSearch();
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
        if (solutionLoad is not null)
            return;
        if (folderProject is { } folder)
        {
            await RenameInFolderProjectAsync(folder, node, box);
            return;
        }
        if (activeSolution is not { } solution)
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
            // In a search the row is a copy of the node of the tree, which is the one renamed.
            var renamed = node.Original ?? node;
            var plan = await Task.Run(() => ExplorerRename.PrepareAsync(solution, renamed, name));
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
            var stateSaved = SaveWorkspaceTree(plan, renamed);
            workspaceRoot = null;
            node.SetRenaming(false);
            var search = ExplorerSearch.Text;
            await LoadSolutionAsync(solutionPath);
            if (closing)
                return;
            RestoreExplorerSearch(search);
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
