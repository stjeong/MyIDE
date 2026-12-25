using System;

namespace MyIDE.Extensibility
{
    /// <summary>
    /// An extension of MyIDE: a public class with a constructor without parameters, in a DLL in
    /// %LOCALAPPDATA%\MyIDE\extensions\&lt;name&gt;\&lt;name&gt;.dll (or a DLL right in "extensions").
    /// </summary>
    public interface IExtension
    {
        /// <summary>Called once when MyIDE loads the extension, on the UI thread: add the commands here.</summary>
        void Initialize(IExtensionHost host);
    }

    /// <summary>
    /// On the class of an extension: the files its commands are for, by extension without the
    /// period, as in [ExtensionFiles("txt", "md")]. "*" is every file, which is also what an
    /// extension without the attribute gets. In an editor of another file the commands are
    /// disabled in the menu and their keys are left to the editor.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
    public sealed class ExtensionFilesAttribute : Attribute
    {
        public ExtensionFilesAttribute(params string[] extensions) => Extensions = extensions ?? new string[0];

        public string[] Extensions { get; }
    }

    public interface IExtensionHost
    {
        /// <summary>
        /// Adds a command of the editor. It is listed under "도구 &gt; 확장" and runs on the UI thread,
        /// for the editor that has the keyboard. What it changes in the text is undone in one step.
        /// </summary>
        /// <param name="name">The name shown in the menu.</param>
        /// <param name="keys">
        /// The keys, or null for none: one stroke such as "Ctrl+Shift+H", or two after one another
        /// such as "Ctrl+M, 3".
        /// </param>
        void AddCommand(string name, string? keys, Action<IEditor> execute);

        /// <summary>Writes to the status bar.</summary>
        void SetStatus(string text);

        /// <summary>Puts text on the clipboard.</summary>
        void SetClipboardText(string text);

        /// <summary>The solution file or the folder that is open; null when none is.</summary>
        string? WorkspacePath { get; }

        /// <summary>Opens the file in an editor tab.</summary>
        void OpenFile(string path);
    }

    /// <summary>The editor a command runs for. Offsets count characters from the start of the text.</summary>
    public interface IEditor
    {
        /// <summary>The full path of the file.</summary>
        string Path { get; }

        bool IsReadOnly { get; }

        /// <summary>The whole text. Setting it replaces everything.</summary>
        string Text { get; set; }

        /// <summary>The selected text, empty when nothing is selected. Setting it is ReplaceSelection.</summary>
        string SelectedText { get; set; }

        int SelectionStart { get; }

        int SelectionLength { get; }

        int CaretOffset { get; set; }

        /// <summary>Puts the text in place of the selection, or at the caret when nothing is selected.</summary>
        void ReplaceSelection(string text);

        void Replace(int start, int length, string text);

        void Select(int start, int length);

        /// <summary>Saves the file; false when it could not be saved.</summary>
        bool Save();
    }
}
