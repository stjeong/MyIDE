using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ICSharpCode.AvalonEdit;
using MyIDE.Extensibility;

namespace MyIDE;

// The extensions of the editor (Extensions.cs): their commands under "도구 > 확장", and their keys
// in every editor, of which there may be two after one another ("Ctrl+M, 3").
public partial class MainWindow
{
    // The first key of two that was pressed, until the second comes.
    private KeyStroke? extensionChord;

    private void LoadExtensions(bool report)
    {
        extensionChord = null;
        Extensions.Load(name => new ExtensionHost(this, name));
        var failed = Extensions.Loaded.Where(item => item.Problem is not null).ToArray();
        if (failed.Length > 0)
            Status.Text = $"확장 로드 실패: {string.Join(", ", failed.Select(item => $"{item.Name} ({item.Problem})"))}";
        else if (report)
            Status.Text = $"확장 {Extensions.Loaded.Count}개 · 명령 {Extensions.Commands.Count}개를 로드했습니다.";
    }

    // "도구 > 확장": the commands with their keys, then what concerns the extensions themselves.
    private void FillExtensionsMenu(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, sender))
            return;
        var menu = (MenuItem)sender;
        menu.Items.Clear();
        var editor = ActiveExtensionEditor();
        var path = editor is null ? null : ExtensionPathOf(editor);
        foreach (var group in Extensions.Commands.GroupBy(command => command.Extension))
        {
            var parent = new MenuItem { Header = group.Key.Replace("_", "__") };
            foreach (var command in group)
            {
                // Only in an editor of a file the extension is for.
                var item = new MenuItem
                {
                    Header = command.Name.Replace("_", "__"), InputGestureText = command.Keys,
                    IsEnabled = editor is not null && command.AppliesTo(path),
                    ToolTip = command.Files is null ? null : $"{command.FilesText} 파일을 편집할 때만 쓸 수 있습니다."
                };
                ToolTipService.SetShowOnDisabled(item, true);
                item.Click += (_, _) =>
                {
                    if (ActiveExtensionEditor() is { } target && command.AppliesTo(ExtensionPathOf(target)))
                        RunExtensionCommand(command, target);
                };
                parent.Items.Add(item);
            }
            menu.Items.Add(parent);
        }
        foreach (var failed in Extensions.Loaded.Where(item => item.Problem is not null))
            menu.Items.Add(new MenuItem { Header = $"{failed.Name}: {failed.Problem}".Replace("_", "__"), IsEnabled = false });
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = "설치된 확장이 없습니다.", IsEnabled = false });
        menu.Items.Add(new Separator());
        var reload = new MenuItem { Header = "확장 다시 로드", ToolTip = "확장 폴더의 DLL을 다시 읽습니다. 확장을 새로 빌드한 뒤에 씁니다." };
        reload.Click += (_, _) => LoadExtensions(report: true);
        menu.Items.Add(reload);
        var manage = new MenuItem { Header = "확장 관리…", ToolTip = "설치된 확장을 보고, 추가하거나 삭제합니다." };
        manage.Click += (_, _) => new ExtensionsWindow(() => LoadExtensions(report: true)) { Owner = this }.ShowDialog();
        menu.Items.Add(manage);
    }

    // The editor that has the keyboard, else the one of the tab in front.
    private TextEditor? ActiveExtensionEditor() =>
        AllTabs().Select(tab => tab.Tag).OfType<EditorTab>().FirstOrDefault(tab => tab.Editor.IsKeyboardFocusWithin)?.Editor
        ?? (EditorTabs.SelectedItem as TabItem)?.Tag switch { EditorTab tab => tab.Editor, _ => null };

    // The file an editor shows; empty when it is none.
    private string ExtensionPathOf(TextEditor editor) =>
        AllTabs().Select(item => item.Tag).OfType<EditorTab>().FirstOrDefault(item => item.Editor == editor)?.Path
        ?? editor.Document.FileName ?? "";

    // A key in an editor. True: it was a key of an extension, or the first or second of two.
    private bool HandleExtensionKey(TextEditor editor, KeyEventArgs e)
    {
        if (Extensions.Commands.Count == 0)
            return false;
        // Only the commands for a file such as this one: the keys of the others are the editor's.
        var path = ExtensionPathOf(editor);
        var commands = Extensions.Commands.Where(command => command.AppliesTo(path)).ToList();
        if (commands.Count == 0)
        {
            extensionChord = null;
            return false;
        }
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin
            or Key.None or Key.DeadCharProcessed or Key.HangulMode or Key.HanjaMode)
            return false;
        var stroke = new KeyStroke(KeyStroke.Normalize(key), Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt));

        if (extensionChord is { } first)
        {
            extensionChord = null;
            e.Handled = true;
            // The second key counts with the modifiers of the first still held, as in "Ctrl+M, Ctrl+3".
            var found = commands.FirstOrDefault(command => command.First == first && command.Second is { } second &&
                second.Key == stroke.Key && (second.Modifiers == stroke.Modifiers || second.Modifiers == ModifierKeys.None && stroke.Modifiers == first.Modifiers));
            if (key == Key.Escape)
                Status.Text = "준비";
            else if (found is null)
                Status.Text = $"({first}, {stroke}) 키 조합에 해당하는 명령이 없습니다.";
            else
                RunExtensionCommand(found, editor);
            return true;
        }

        if (commands.FirstOrDefault(command => command.First == stroke && command.Second is null) is { } single)
        {
            e.Handled = true;
            RunExtensionCommand(single, editor);
            return true;
        }
        if (commands.Any(command => command.First == stroke && command.Second is not null))
        {
            extensionChord = stroke;
            e.Handled = true;
            Status.Text = $"({stroke}) 키를 눌렀습니다. 두 번째 키를 기다리는 중…";
            return true;
        }
        return false;
    }

    private void RunExtensionCommand(ExtensionCommand command, TextEditor editor)
    {
        var tab = AllTabs().Select(item => item.Tag).OfType<EditorTab>().FirstOrDefault(item => item.Editor == editor);
        Status.Text = $"{command.Extension} · {command.Name}";
        // Everything the command changes is one step of undo.
        editor.Document.BeginUpdate();
        try
        {
            command.Execute(new ExtensionEditor(this, editor, tab));
        }
        // Code of someone else: whatever it throws is told, and MyIDE goes on.
        catch (Exception error)
        {
            Status.Text = $"{command.Extension} · {command.Name} 실패: {error.Message}";
            AppLog.Error($"확장 명령 {command.Extension} · {command.Name} 실패", error);
        }
        finally
        {
            editor.Document.EndUpdate();
        }
    }

    private sealed class ExtensionHost(MainWindow window, string extension) : IExtensionHost
    {
        public void AddCommand(string name, string? keys, Action<IEditor> execute)
        {
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(execute);
            KeyStroke? first = null, second = null;
            if (!string.IsNullOrWhiteSpace(keys))
            {
                var strokes = keys.Split(',', StringSplitOptions.TrimEntries);
                first = KeyStroke.Parse(strokes[0]);
                second = strokes.Length > 1 ? KeyStroke.Parse(strokes[1]) : null;
                if (first is null || strokes.Length > 2 || strokes.Length == 2 && second is null)
                    throw new ArgumentException($"\"{keys}\"은(는) 키로 읽을 수 없습니다. \"Ctrl+Shift+H\"나 \"Ctrl+M, 3\"처럼 씁니다.", nameof(keys));
            }
            Extensions.Commands.Add(new ExtensionCommand(extension, name, first, second, execute));
        }

        public void SetStatus(string text) => window.Status.Text = text;

        public void SetClipboardText(string text) => Clipboard.SetText(text);

        public string? WorkspacePath => window.OpenWorkspace;

        public async void OpenFile(string path)
        {
            if (!window.closing && File.Exists(path))
                await window.OpenEditorAsync(Path.GetFullPath(path), null);
        }
    }

    private sealed class ExtensionEditor(MainWindow window, TextEditor editor, EditorTab? tab) : IEditor
    {
        public string Path => tab?.Path ?? editor.Document.FileName ?? "";

        public bool IsReadOnly => editor.IsReadOnly;

        public string Text
        {
            get => editor.Document.Text;
            set => Replace(0, editor.Document.TextLength, value);
        }

        public string SelectedText
        {
            get => editor.SelectedText;
            set => ReplaceSelection(value);
        }

        public int SelectionStart => editor.SelectionStart;

        public int SelectionLength => editor.SelectionLength;

        public int CaretOffset
        {
            get => editor.CaretOffset;
            set => editor.CaretOffset = Math.Clamp(value, 0, editor.Document.TextLength);
        }

        public void ReplaceSelection(string text)
        {
            var (start, length) = (editor.SelectionStart, editor.SelectionLength);
            Replace(start, length, text);
            editor.Select(start + (text ?? "").Length, 0);
        }

        public void Replace(int start, int length, string text)
        {
            if (editor.IsReadOnly)
                throw new InvalidOperationException("읽기 전용 편집기입니다.");
            editor.Document.Replace(start, length, text ?? "");
        }

        public void Select(int start, int length) => editor.Select(start, length);

        public bool Save() => tab is not null && window.SaveEditorFile(tab);
    }
}
