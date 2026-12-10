using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace MyIDE;

// Compares two files chosen by the user: the paths are entered above, the comparison is shown below.
// The comparison itself is the view Git Changes uses, built by the caller from the two paths.
internal sealed class FileDiffView : UserControl, IToolTabView
{
    private readonly TextBox leftPath = PathBox(), rightPath = PathBox();
    private readonly Button compare = new() { Content = "비교", MinWidth = 72, Padding = new Thickness(8, 4, 8, 4) };
    private readonly TextBlock message = new()
    {
        Text = "비교할 파일 2개를 선택하세요.", TextWrapping = TextWrapping.Wrap,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(20)
    };
    private readonly CheckBox hex = new()
    {
        Content = "hex 단위로 비교", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
        ToolTip = "파일 내용을 바이트 단위의 hex dump로 바꿔 비교합니다."
    };
    private readonly Border result = new();
    private readonly Func<string, string, bool, Task<(DiffView? View, string? Error)>> build;
    private bool busy;

    // build: makes the comparison of two files; the flag asks for their bytes as a hex dump.
    public FileDiffView(Func<string, string, bool, Task<(DiffView? View, string? Error)>> build)
    {
        this.build = build;
        SetResourceReference(BackgroundProperty, "Brush151922");
        SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        message.SetResourceReference(TextBlock.ForegroundProperty, "Brush9EAEC2");
        hex.SetResourceReference(ForegroundProperty, "BrushEDF0F6");
        result.Child = message;

        var inputs = new Grid { Margin = new Thickness(8, 8, 8, 6) };
        inputs.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputs.ColumnDefinitions.Add(new ColumnDefinition());
        inputs.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputs.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputs.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        inputs.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddRow(0, "왼쪽 파일", leftPath, rightPath);
        AddRow(1, "오른쪽 파일", rightPath, leftPath);
        compare.Margin = new Thickness(8, 0, 0, 0);
        compare.VerticalAlignment = VerticalAlignment.Bottom;
        compare.Click += async (_, _) => await CompareAsync();
        Grid.SetColumn(compare, 3);
        Grid.SetRow(compare, 1);
        inputs.Children.Add(compare);
        Grid.SetColumn(hex, 3);
        inputs.Children.Add(hex);

        var splitter = new GridSplitter
        {
            Height = 5, HorizontalAlignment = HorizontalAlignment.Stretch, ResizeDirection = GridResizeDirection.Rows,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext
        };
        splitter.SetResourceReference(BackgroundProperty, "Brush252C39");

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto, MinHeight = 40 });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { MinHeight = 60 });
        Grid.SetRow(splitter, 1);
        Grid.SetRow(result, 2);
        grid.Children.Add(inputs);
        grid.Children.Add(splitter);
        grid.Children.Add(result);
        Content = grid;

        void AddRow(int row, string caption, TextBox box, TextBox other)
        {
            var label = new TextBlock { Text = caption, VerticalAlignment = VerticalAlignment.Center };
            var browse = new Button { Content = "찾아보기…", Padding = new Thickness(8, 4, 8, 4) };
            var top = row == 0 ? 0 : 6;
            label.Margin = new Thickness(0, top, 8, 0);
            box.Margin = new Thickness(0, top, 0, 0);
            browse.Margin = new Thickness(8, top, 0, 0);
            browse.Click += async (_, _) =>
            {
                if (Browse(box, other))
                    await CompareIfReadyAsync();
            };
            box.KeyDown += async (_, e) =>
            {
                if (e.Key != Key.Enter)
                    return;
                e.Handled = true;
                await CompareAsync();
            };
            // A file dragged from Explorer fills the box, instead of the default of rejecting it.
            box.PreviewDragOver += (_, e) =>
            {
                if (!e.Data.GetDataPresent(DataFormats.FileDrop))
                    return;
                e.Effects = DragDropEffects.Copy;
                e.Handled = true;
            };
            box.PreviewDrop += async (_, e) =>
            {
                if (e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files)
                    return;
                e.Handled = true;
                box.Text = files[0];
                await CompareIfReadyAsync();
            };
            Place(label, 0);
            Place(box, 1);
            Place(browse, 2);

            void Place(UIElement element, int column)
            {
                Grid.SetRow(element, row);
                Grid.SetColumn(element, column);
                inputs.Children.Add(element);
            }
        }
    }

    // The comparison on screen, if any.
    public DiffView? Diff => result.Child as DiffView;

    // Raised with both paths once they are being shown.
    public event Action<string, string, bool>? Compared;

    public void FocusView()
    {
        if (Diff is { } diff)
            diff.FocusView();
        else
            Keyboard.Focus(leftPath);
    }

    private static TextBox PathBox() => new()
    {
        Padding = new Thickness(4), AllowDrop = true, VerticalContentAlignment = VerticalAlignment.Center
    };

    private bool Browse(TextBox box, TextBox other)
    {
        var dialog = new OpenFileDialog { Title = "비교할 파일 선택", Filter = "모든 파일|*.*", CheckFileExists = true };
        // Starts where this file is, or else beside the other one: the two are often neighbours.
        foreach (var path in new[] { Clean(box.Text), Clean(other.Text) })
        {
            try
            {
                if (path.Length > 0 && Path.GetDirectoryName(Path.GetFullPath(path)) is { } directory &&
                    Directory.Exists(directory))
                {
                    dialog.InitialDirectory = directory;
                    break;
                }
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
            {
            }
        }
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return false;

        box.Text = dialog.FileName;
        return true;
    }

    // "Copy as path" in Explorer puts the path in quotes.
    private static string Clean(string text) => text.Trim().Trim('"').Trim();

    private Task CompareIfReadyAsync() =>
        Clean(leftPath.Text).Length > 0 && Clean(rightPath.Text).Length > 0 ? CompareAsync() : Task.CompletedTask;

    private async Task CompareAsync()
    {
        if (busy)
            return;

        string left = Clean(leftPath.Text), right = Clean(rightPath.Text);
        if (left.Length == 0 || right.Length == 0)
        {
            Show("비교할 파일 2개를 선택하세요.");
            return;
        }
        try
        {
            left = Path.GetFullPath(left);
            right = Path.GetFullPath(right);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException)
        {
            Show(error.Message);
            return;
        }
        foreach (var path in new[] { left, right })
        {
            if (!File.Exists(path))
            {
                Show($"파일을 찾을 수 없습니다: {path}");
                return;
            }
        }

        busy = true;
        compare.IsEnabled = false;
        try
        {
            var (view, error) = await build(left, right, hex.IsChecked == true);
            if (view is null)
            {
                Show(error ?? "비교할 수 없습니다.");
                return;
            }
            var focused = IsKeyboardFocusWithin;
            result.Child = view;
            Compared?.Invoke(left, right, hex.IsChecked == true);
            if (focused)
                view.FocusView();
        }
        finally
        {
            busy = false;
            compare.IsEnabled = true;
        }
    }

    private void Show(string text)
    {
        message.Text = text;
        result.Child = message;
    }
}
