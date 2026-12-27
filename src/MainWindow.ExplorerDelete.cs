using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Xml;
using Microsoft.VisualBasic.FileIO;

namespace MyIDE;

// "Del" in the solution explorer: the solution is closed, a project leaves the solution, a file or
// directory leaves its project and, when asked for, the disk (into the recycle bin). Each asks first.
public partial class MainWindow
{
    private async Task DeleteExplorerNodeAsync(ExplorerNode node)
    {
        const string title = "솔루션 탐색기";
        // A package is only shown.
        if (node.IsPackage)
            return;
        if (node is { IsDependency: true, IsFolder: false })
        {
            await RemoveProjectReferenceAsync(node);
            return;
        }
        var root = (SolutionTree.ItemsSource as IEnumerable<ExplorerNode>)?.FirstOrDefault();
        var solution = activeSolution;
        if (ReferenceEquals(node, root) || ReferenceEquals(node, solution?.Root))
        {
            var what = solution is not null ? "솔루션" : "프로젝트";
            if (ThemedQuestion.Ask(this, title, $"{what} \"{node.Name}\"을(를) 닫을까요(unload)?",
                    "파일은 그대로 두고 MyIDE에서만 닫습니다.") == true)
                TryCloseSolution();
            return;
        }

        var isProject = node.SolutionEntryId is not null && node.SourceProject?.Id == node.SolutionEntryId;
        if (solution is not null && isProject)
        {
            if (ThemedQuestion.Ask(this, title, $"프로젝트 \"{node.Name}\"을(를) 솔루션에서 제외할까요?",
                    "솔루션 파일(.sln)에서만 빠집니다. 프로젝트의 파일과 디렉터리는 그대로 남습니다.") != true)
                return;
            await ChangeAndReloadAsync(async () =>
            {
                var path = solution.Root.PathHint!;
                var file = await EditorFile.ReadAsync(path) ?? throw new InvalidDataException($"솔루션 파일을 읽을 수 없습니다.\n{path}");
                var updated = ExplorerRemoval.RemoveProject(file.Text, node.SolutionEntryId!.Value);
                if (updated == file.Text)
                    throw new InvalidDataException("솔루션 파일에서 이 프로젝트를 찾지 못했습니다.");
                File.WriteAllBytes(path, [.. file.Encoding.GetPreamble(), .. file.Encoding.GetBytes(updated)]);
            }, $"{node.Name} · 솔루션에서 제외했습니다.");
            return;
        }

        // A solution folder: no directory of the disk, only an entry of the solution file.
        if (solution is not null && IsSolutionFolder(node))
        {
            if (ThemedQuestion.Ask(this, title, $"솔루션 폴더 \"{node.Name}\"을(를) 솔루션에서 제거할까요?",
                    "솔루션 파일(.sln)에서만 빠집니다. 폴더에 등록된 솔루션 항목은 솔루션에서 함께 빠지고(파일은 디스크에 그대로 남습니다), " +
                    "폴더 안의 프로젝트와 솔루션 폴더는 한 단계 위로 올라갑니다.") != true)
                return;
            await ChangeAndReloadAsync(async () =>
            {
                var path = solution.Root.PathHint!;
                var file = await EditorFile.ReadAsync(path) ?? throw new InvalidDataException($"솔루션 파일을 읽을 수 없습니다.\n{path}");
                var updated = ExplorerRemoval.RemoveSolutionFolder(file.Text, node.SolutionEntryId!.Value);
                if (updated == file.Text)
                    throw new InvalidDataException("솔루션 파일에서 이 폴더를 찾지 못했습니다.");
                File.WriteAllBytes(path, [.. file.Encoding.GetPreamble(), .. file.Encoding.GetBytes(updated)]);
            }, $"{node.Name} · 솔루션에서 제거했습니다.");
            return;
        }

        if (RemovableItem(node) is not var (target, owner, exists))
        {
            Status.Text = $"{node.Name} · Del로 제거할 수 없는 항목입니다.";
            return;
        }
        var kind = node.IsFolder ? "디렉터리" : "파일";
        bool delete;
        if (solution is null)
        {
            // A folder project shows what is on the disk, so there is only the deletion to ask for.
            if (ThemedQuestion.Ask(this, title, $"{kind} \"{node.Name}\"을(를) 디스크에서 삭제할까요?", $"휴지통으로 이동합니다.\n{target}") != true)
                return;
            delete = true;
        }
        else
        {
            var from = owner is null ? "솔루션(솔루션 항목)" : $"프로젝트 \"{Path.GetFileNameWithoutExtension(owner)}\"";
            if (ThemedQuestion.AskWithOption(this, title,
                    $"{kind} \"{node.Name}\"을(를) {from}에서 제외할까요?\n{target}",
                    $"디스크에서도 {kind} 삭제 (휴지통으로 이동)") is not { } ticked)
                return;
            delete = ticked;
        }

        var prefix = target.TrimEnd('\\') + "\\";
        var open = AllTabs().Where(tab => tab.Tag is EditorTab editor &&
            (StringComparer.OrdinalIgnoreCase.Equals(editor.Path, target) ||
             node.IsFolder && editor.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (delete && open.Any(tab => ((EditorTab)tab.Tag).Editor.IsModified))
        {
            Status.Text = $"{node.Name} · 삭제하려면 열려 있는 편집 탭의 변경 내용을 먼저 저장하거나 닫으세요.";
            return;
        }

        await ChangeAndReloadAsync(async () =>
        {
            if (solution is not null && owner is null)
            {
                var path = solution.Root.PathHint!;
                var file = await EditorFile.ReadAsync(path) ?? throw new InvalidDataException($"솔루션 파일을 읽을 수 없습니다.\n{path}");
                var updated = ExplorerRemoval.RemoveSolutionItem(file.Text, path, target);
                if (updated == file.Text)
                    throw new InvalidDataException("솔루션 파일에서 이 항목을 찾지 못했습니다.");
                File.WriteAllBytes(path, [.. file.Encoding.GetPreamble(), .. file.Encoding.GetBytes(updated)]);
            }
            else if (solution is not null)
            {
                var edits = await Task.Run(() => ExplorerRemoval.PrepareAsync(solution, owner, target,
                    node.IsFolder, delete));
                if (!delete && edits.Count == 0)
                    throw new InvalidDataException("프로젝트 파일에 이 항목을 가리키는 내용이 없어 제외할 것이 없습니다.");
                ExplorerRemoval.Apply(edits);
            }
            if (delete && exists)
            {
                foreach (var tab in open)
                    CloseEditor(tab);
                if (node.IsFolder)
                    FileSystem.DeleteDirectory(target, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                else
                    FileSystem.DeleteFile(target, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
        }, $"{node.Name} · {(delete ? "삭제했습니다 (휴지통)." : owner is null && solution is not null ? "솔루션에서 제외했습니다." : "프로젝트에서 제외했습니다.")}",
            // A deletion takes the item out of every project that shows it; otherwise the one node goes.
            () => RemoveExplorerNodes(node, other => ReferenceEquals(other, node) || delete && Shows(other),
                // A project shows the directories its files are in: one that is left empty goes too,
                // but not a filter of a C++ project, which is there without a file.
                prune: solution is not null && owner?.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase) != true));

        bool Shows(ExplorerNode other)
        {
            if (other.IsDependency || other.IsExternal || other.SolutionEntryId is not null)
                return false;
            var path = other.IsFolder ? other.DirectoryPath : other.PathHint;
            return path is not null && other.IsFolder == node.IsFolder && StringComparer.OrdinalIgnoreCase.Equals(path, target) ||
                   path is not null && node.IsFolder && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
    }

    // Takes nodes out of the tree as it is, so that it need not be read again: those that match,
    // and with prune the folders that are left with nothing in them. The node that was next to
    // the given one, or else the one it was in, is selected.
    private void RemoveExplorerNodes(ExplorerNode node, Func<ExplorerNode, bool> match, bool prune)
    {
        if (workspaceRoot is not { } root)
            return;
        // Where the selection goes: found before the node is gone.
        List<ExplorerNode>? next = null;
        if (ChainTo([root], node) is { Count: > 1 } chain)
        {
            var siblings = chain[^2].Children;
            var index = siblings.IndexOf(node);
            var beside = siblings.Skip(index + 1).Concat(siblings.Take(index).Reverse()).FirstOrDefault(other => !match(other));
            next = beside is null ? chain[..^1] : [.. chain[..^1], beside];
        }
        Remove(root);
        if (ExplorerFiltered)
            ApplyExplorerSearch();
        else if (next is not null)
        {
            // A folder that was pruned is not there any more: the nearest node that still is.
            while (next.Count > 1 && !next[^2].Children.Contains(next[^1]))
                next.RemoveAt(next.Count - 1);
            SelectExplorerChain(next, SolutionTree.IsKeyboardFocusWithin);
        }
        RefreshGitStatus();

        // True when the node itself is left empty by what went, and is a folder that can go.
        bool Remove(ExplorerNode parent)
        {
            var children = parent.AllChildren;
            var kept = children.Where(child => !match(child)).ToList();
            var removed = kept.Count != children.Count;
            foreach (var child in kept.ToList())
            {
                if (Remove(child) && prune)
                {
                    kept.Remove(child);
                    removed = true;
                }
            }
            if (removed)
                parent.SetChildren(kept);
            return removed && kept.Count == 0 && parent is { IsFolder: true, SolutionEntryId: null, IsExternal: false };
        }

        static List<ExplorerNode>? ChainTo(List<ExplorerNode> nodes, ExplorerNode wanted)
        {
            if (ReferenceEquals(nodes[^1], wanted))
                return nodes;
            foreach (var child in nodes[^1].Children)
            {
                if (ChainTo([.. nodes, child], wanted) is { } found)
                    return found;
            }
            return null;
        }
    }

    // Whether "Del" does something for the node: the menu of the explorer offers "Delete" for these.
    private bool CanDeleteExplorerNode(ExplorerNode node)
    {
        var root = (SolutionTree.ItemsSource as IEnumerable<ExplorerNode>)?.FirstOrDefault();
        return ReferenceEquals(node, root) || ReferenceEquals(node, activeSolution?.Root) ||
               activeSolution is not null && node.SolutionEntryId is not null && node.SourceProject?.Id == node.SolutionEntryId ||
               activeSolution is not null && IsSolutionFolder(node) ||
               RemovableItem(node) is not null;
    }

    private static bool IsSolutionFolder(ExplorerNode node) =>
        node.IsFolder && node.SolutionEntryId is not null && node.SourceProject is null;

    // A file or directory that can be taken away: its path, the project file it is taken out of
    // (null for a solution item, and in a folder project), and whether it is on the disk. Null for
    // a solution folder, a filter of a C++ project (which is no directory of its own), a directory
    // that a project of the solution is in, and a directory that is gone.
    private (string Target, string? Owner, bool Exists)? RemovableItem(ExplorerNode node)
    {
        var target = node.IsFolder ? node.DirectoryPath : node.PathHint;
        var exists = target is not null && (node.IsFolder ? Directory.Exists(target) : File.Exists(target));
        if (target is null || node.IsDependency || node.SolutionEntryId is not null || node.IsFolder && !exists)
            return null;
        target = Path.GetFullPath(target);
        // The project it is shown in: a directory does not say, so it is the one whose directory holds it.
        var owner = node.SourceProject?.Path;
        if (activeSolution is { } solution)
        {
            var projects = solution.Projects.Select(project => project.PathHint).OfType<string>().ToList();
            if (node.IsFolder)
                owner ??= projects.Where(path => target.StartsWith(Path.GetDirectoryName(path) + "\\", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(path => path.Length).FirstOrDefault();
            // A file no project shows is one of the solution items.
            if (node.IsFolder && (owner is null || owner.EndsWith(".vcxproj", StringComparison.OrdinalIgnoreCase) ||
                                  projects.Any(path => (path + "\\").StartsWith(target.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))))
                return null;
        }
        return (target, owner, exists);
    }

    private async void DeleteExplorerItem(object sender, RoutedEventArgs e)
    {
        if (((System.Windows.Controls.MenuItem)sender).Tag is ExplorerNode node && solutionLoad is null && projectOperation is null && !renaming)
            await DeleteExplorerNodeAsync(node);
    }

    // "Remove" of a project below "Dependencies": its <ProjectReference> leaves the project file.
    private async Task RemoveProjectReferenceAsync(ExplorerNode node)
    {
        if (node.ReferringProject is not { } projectPath || node.PathHint is not { } target ||
            activeSolution?.Root.PathHint is not { } solutionPath || solutionLoad is not null || projectOperation is not null || renaming)
            return;
        var project = Path.GetFileNameWithoutExtension(projectPath);
        if (ThemedQuestion.Ask(this, "솔루션 탐색기", $"프로젝트 \"{project}\"에서 \"{node.Name}\" 참조를 제거할까요?",
                $"{Path.GetFileName(projectPath)}의 ProjectReference만 지웁니다. 참조된 프로젝트의 파일은 그대로 남습니다.") != true)
            return;
        await ChangeAndReloadAsync(async () =>
        {
            var file = await EditorFile.ReadAsync(projectPath) ?? throw new InvalidDataException($"프로젝트 파일을 읽을 수 없습니다.\n{projectPath}");
            var updated = ExplorerRemoval.RemoveProjectReference(file.Text, projectPath, solutionPath, target)
                ?? throw new InvalidDataException($"{Path.GetFileName(projectPath)}에서 이 참조를 찾지 못했습니다. 가져온(Import) 파일에 정의된 참조일 수 있습니다.");
            File.WriteAllBytes(projectPath, [.. file.Encoding.GetPreamble(), .. file.Encoding.GetBytes(updated)]);
        }, $"{project} · {node.Name} 참조를 제거했습니다.", () =>
        {
            RemoveExplorerNodes(node, other => ReferenceEquals(other, node), prune: false);
            // The mark of "Dependencies" stays only while a project below it is not there.
            if (workspaceRoot is { } root)
                Unmark(root);

            void Unmark(ExplorerNode parent)
            {
                if (parent is { IsDependency: true, IsFolder: true })
                    parent.SetError(parent.Children.Any(child => child.HasError));
                else
                {
                    foreach (var child in parent.AllChildren)
                        Unmark(child);
                }
            }
        });
    }

    // Makes the change, then shows it in the explorer: with inPlace by changing the tree as it is,
    // or else by reading the solution or the folder again.
    private async Task ChangeAndReloadAsync(Func<Task> change, string done, Action? inPlace = null)
    {
        var solutionPath = activeSolution?.Root.PathHint;
        var folder = folderProject;
        renaming = true;
        CommandManager.InvalidateRequerySuggested();
        try
        {
            await change();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or XmlException
            or NotSupportedException or EncoderFallbackException or InvalidDataException or OperationCanceledException)
        {
            Status.Text = $"제거할 수 없습니다. · {error.Message}";
            return;
        }
        finally
        {
            renaming = false;
            CommandManager.InvalidateRequerySuggested();
        }
        if (closing)
            return;
        if (inPlace is not null)
            inPlace();
        else if (solutionPath is not null)
            await LoadSolutionAsync(solutionPath);
        else if (folder is not null)
            await LoadFolderAsync(folder.Directory, folder.Type);
        Status.Text = done;
    }
}
