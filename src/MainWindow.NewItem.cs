using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace MyIDE;

public partial class MainWindow
{
    private const string PythonMainScript = """
        def main():
            pass


        if __name__ == "__main__":
            main()

        """;

    private const string GoMainFile = """
        package main

        func main() {
        }

        """;

    // "새 항목" of a directory in a folder project: a Python file or a directory inside it.
    private async void AddExplorerItem(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: ExplorerNode { DirectoryPath: { } directory } parent } menu ||
            folderProject is null || solutionLoad is not null || renaming)
            return;

        var isDirectory = menu.Uid == "Directory";
        // The first Python file of a project is most likely the one that gets run.
        var go = menu.Uid == "GoFile";
        var hasPython = workspaceRoot is { } root && ContainsPython(root);
        if (AskNewItem(isDirectory, directory, !hasPython, go) is not (var name, var withMain))
            return;

        var path = Path.Combine(directory, name);
        try
        {
            if (isDirectory)
                Directory.CreateDirectory(path);
            else
            {
                // CreateNew: never over a file that appeared since the name was checked.
                await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                await stream.WriteAsync(new UTF8Encoding(false).GetBytes(
                    withMain ? (go ? GoMainFile : PythonMainScript).ReplaceLineEndings(Environment.NewLine) : ""));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            MessageBox.Show(this, error.Message, "새 항목", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (closing)
            return;

        // The tree may have been loaded again meanwhile; then the new item is found by the next load.
        if (ReferenceEquals(workspaceRoot, FindRootOf(parent)))
        {
            var created = isDirectory
                ? new ExplorerNode(name, "▸") { DirectoryPath = path }
                : new ExplorerNode(name, "·", path);
            created.WorkspaceKey = ChildKey(parent.WorkspaceKey, created, created.Name, created.PathHint);
            parent.SetChildren(parent.Children.Append(created)
                .OrderBy(child => child.IsExternal ? 0 : child.IsFolder ? 1 : 2).ThenBy(child => child.Name, StringComparer.OrdinalIgnoreCase).ToList());
            pendingSelection = created.WorkspaceKey;
            RestoreExplorerSelection(focus: isDirectory);
            RefreshGitStatus();
        }
        Status.Text = $"{path} · 만들었습니다.";
        if (!isDirectory)
            await OpenEditorAsync(path, null);

        bool ContainsPython(ExplorerNode node) =>
            node.PathHint is { } file && (go ? GoEditorSupport.Handles(file) : PythonEditorSupport.Handles(file)) || node.Children.Any(ContainsPython);

        ExplorerNode? FindRootOf(ExplorerNode node) =>
            workspaceRoot is { } top && Contains(top, node) ? top : null;

        static bool Contains(ExplorerNode node, ExplorerNode wanted) =>
            ReferenceEquals(node, wanted) || node.Children.Any(child => Contains(child, wanted));
    }

    // Asks for the name of the new item; null when the user cancels. A Python file gets ".py" when
    // the name has no extension, and the choice of starting it with a main function.
    private (string Name, bool WithMain)? AskNewItem(bool isDirectory, string directory, bool mainByDefault, bool go = false)
    {
        var box = new TextBox { Padding = new Thickness(4) };
        System.Windows.Automation.AutomationProperties.SetName(box, isDirectory ? "디렉터리 이름" : "파일 이름");
        var label = new TextBlock { Text = isDirectory ? "디렉터리 이름" : "파일 이름", Margin = new Thickness(0, 0, 0, 6) };
        var withMain = new CheckBox
        {
            Content = "기본 main 스크립트 코드 추가", IsChecked = mainByDefault, Margin = new Thickness(0, 12, 0, 0),
            Visibility = isDirectory ? Visibility.Collapsed : Visibility.Visible
        };
        withMain.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        var problem = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), MinHeight = 18 };
        problem.SetResourceReference(TextBlock.ForegroundProperty, "BrushF0606A");
        var accept = new Button
        {
            Content = "만들기", IsDefault = true, IsEnabled = false, MinWidth = 72, Padding = new Thickness(8, 4, 8, 4)
        };
        var cancel = new Button
        {
            Content = "취소", IsCancel = true, MinWidth = 72, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(8, 0, 0, 0)
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0), Children = { accept, cancel }
        };
        var dialog = new Window
        {
            Owner = this, Title = isDirectory ? "새 디렉터리" : go ? "새 Go 파일" : "새 파이썬 파일", Width = 440, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, UseLayoutRounding = true, FontFamily = new System.Windows.Media.FontFamily("Segoe UI"), FontSize = 13,
            Content = new StackPanel { Margin = new Thickness(20), Children = { label, box, withMain, problem, buttons } }
        };
        dialog.SetResourceReference(BackgroundProperty, "Brush202633");
        dialog.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        dialog.DpiChanged += (_, _) => dialog.InvalidateMeasure();
        dialog.Loaded += (_, _) => box.Focus();
        box.TextChanged += (_, _) =>
        {
            problem.Text = box.Text.Trim().Length == 0 ? "" : Check(FinalName()) ?? "";
            accept.IsEnabled = box.Text.Trim().Length > 0 && problem.Text.Length == 0;
        };
        accept.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true ? (FinalName(), withMain.IsChecked == true) : null;

        string FinalName()
        {
            var name = box.Text.Trim();
            return isDirectory || name.Length == 0 || Path.HasExtension(name) ? name : name + (go ? ".go" : ".py");
        }

        string? Check(string name)
        {
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or ".." || name.EndsWith('.'))
                return "이름에 사용할 수 없는 문자가 있습니다.";
            var path = Path.Combine(directory, name);
            return File.Exists(path) || Directory.Exists(path) ? $"같은 이름의 항목이 이미 있습니다: {name}" : null;
        }
    }
}
