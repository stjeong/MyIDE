using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace MyIDE;

internal enum FindScope { Selection, CurrentDocument, CurrentProject, EntireSolution }

// What is being searched for. One instance is shared by the panels of all editors, so a search
// continues unchanged in the next file.
internal sealed class FindSettings
{
    public string Text = "";
    public bool MatchCase, WholeWord, UseRegex;
    public FindScope Scope = FindScope.CurrentDocument;

    public const int MaximumHistory = 10;

    // What the Find and Replace window searched for, the latest first.
    public List<string> History = [];

    // Raised when the history changed, for it to be saved.
    public event Action? HistoryChanged;

    public void Remember(string text)
    {
        if (text.Length == 0 || History.Count > 0 && History[0] == text)
            return;
        History.Remove(text);
        History.Insert(0, text);
        if (History.Count > MaximumHistory)
            History.RemoveRange(MaximumHistory, History.Count - MaximumHistory);
        HistoryChanged?.Invoke();
    }

    // Null while there is nothing to search for, or the regular expression is not valid.
    public Regex? CreatePattern()
    {
        if (Text.Length == 0)
            return null;

        var expression = UseRegex ? Text : Regex.Escape(Text);
        if (WholeWord)
            expression = $@"(?<!\w)(?:{expression})(?!\w)";
        try
        {
            return new Regex(expression, RegexOptions.Multiline | RegexOptions.CultureInvariant |
                (MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase), TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}

// The find box at the top right of one editor. It searches that editor's text itself and asks
// its owner to continue in other files when the scope reaches beyond the document.
internal partial class FindPanel : UserControl
{
    private readonly TextEditor editor;
    private readonly FindSettings settings;
    private readonly Func<bool, Task<bool>> findElsewhere;
    private readonly MatchRenderer renderer;
    private PanelAdorner? adorner;
    private AnchorSegment? selection;
    private Regex? pattern;
    private bool updating;

    public FindPanel(TextEditor editor, FindSettings settings, Func<bool, Task<bool>> findElsewhere)
    {
        this.editor = editor;
        this.settings = settings;
        this.findElsewhere = findElsewhere;
        renderer = new MatchRenderer(this);
        InitializeComponent();
        editor.TextChanged += (_, _) =>
        {
            if (IsOpen)
                ShowCount();
        };
    }

    public bool IsOpen => adorner is not null;

    // Opened by the user, the panel takes its text and scope from the editor's selection.
    // Opened to continue a search in another file, it leaves the settings as they are.
    public void Open(bool fromEditor)
    {
        if (fromEditor)
        {
            var selected = editor.TextArea.Selection.IsEmpty ? null : editor.TextArea.Selection.SurroundingSegment;
            var document = editor.Document;
            if (selected is not null &&
                document.GetLineByOffset(selected.Offset) != document.GetLineByOffset(selected.EndOffset))
            {
                selection = new AnchorSegment(document, selected.Offset, selected.Length);
                settings.Scope = FindScope.Selection;
            }
            else
            {
                selection = null;
                if (settings.Scope == FindScope.Selection)
                    settings.Scope = FindScope.CurrentDocument;
                var word = selected is not null ? document.GetText(selected) : WordAtCaret();
                if (word.Length > 0)
                    settings.Text = word;
            }
        }
        else if (settings.Scope == FindScope.Selection && selection is null)
            settings.Scope = FindScope.CurrentDocument;

        updating = true;
        Term.Text = settings.Text;
        MatchCase.IsChecked = settings.MatchCase;
        WholeWord.IsChecked = settings.WholeWord;
        UseRegex.IsChecked = settings.UseRegex;
        Scope.SelectedIndex = (int)settings.Scope;
        updating = false;
        Attach();
        Refresh();
        Term.Focus();
        Term.SelectAll();
        // The first time the panel has only just been put over the editor: until it has been laid
        // out and loaded its box cannot take the focus, so that is done again once it can.
        Dispatcher.BeginInvoke(() =>
        {
            if (adorner is null || Term.IsKeyboardFocused)
                return;
            Term.Focus();
            Keyboard.Focus(Term);
            Term.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void Attach()
    {
        if (adorner is not null)
            return;

        if (AdornerLayer.GetAdornerLayer(editor.TextArea) is not { } layer)
        {
            // A tab that has only just been opened gets its layer with its first layout.
            if (!editor.IsLoaded)
                editor.Loaded += AttachWhenLoaded;
            return;
        }
        adorner = new PanelAdorner(editor.TextArea, this);
        layer.Add(adorner);
        editor.TextArea.TextView.BackgroundRenderers.Add(renderer);
    }

    private void AttachWhenLoaded(object sender, RoutedEventArgs e)
    {
        editor.Loaded -= AttachWhenLoaded;
        Dispatcher.BeginInvoke(() =>
        {
            Attach();
            Refresh();
            Term.Focus();
        }, DispatcherPriority.Loaded);
    }

    public void Close()
    {
        if (adorner is null)
            return;

        AdornerLayer.GetAdornerLayer(editor.TextArea)?.Remove(adorner);
        adorner.Release();
        adorner = null;
        editor.TextArea.TextView.BackgroundRenderers.Remove(renderer);
        editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        Keyboard.Focus(editor.TextArea);
    }

    private void Close(object sender, RoutedEventArgs e) => Close();

    private async void Find(object sender, RoutedEventArgs e) =>
        await FindAsync(forward: ((FrameworkElement)sender).Tag is "Next");

    private async void HandleKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key is Key.Enter or Key.F3)
        {
            e.Handled = true;
            await FindAsync(forward: Keyboard.Modifiers != ModifierKeys.Shift);
        }
    }

    private void ChangeTerm(object sender, TextChangedEventArgs e)
    {
        if (updating)
            return;

        settings.Text = Term.Text;
        Refresh();
        // Searching while typing: the match at the caret stays selected as long as it still matches.
        if (Matches() is { Count: > 0 } matches)
        {
            var from = editor.SelectionStart;
            Select(matches.FirstOrDefault(match => match.Index >= from) ?? matches[0]);
        }
    }

    private void ChangeOption(object sender, RoutedEventArgs e)
    {
        settings.MatchCase = MatchCase.IsChecked == true;
        settings.WholeWord = WholeWord.IsChecked == true;
        settings.UseRegex = UseRegex.IsChecked == true;
        Refresh();
    }

    private void ChangeScope(object sender, SelectionChangedEventArgs e)
    {
        if (updating || Scope.SelectedIndex < 0)
            return;

        var scope = (FindScope)Scope.SelectedIndex;
        if (scope == FindScope.Selection)
        {
            // Choosing the scope by hand takes whatever is selected now.
            if (!editor.TextArea.Selection.IsEmpty)
            {
                var selected = editor.TextArea.Selection.SurroundingSegment;
                selection = new AnchorSegment(editor.Document, selected.Offset, selected.Length);
            }
            if (selection is null)
            {
                updating = true;
                Scope.SelectedIndex = (int)settings.Scope;
                updating = false;
                return;
            }
        }
        settings.Scope = scope;
        Refresh();
    }

    public Regex? CreatePattern() => settings.CreatePattern();

    private void Refresh()
    {
        pattern = CreatePattern();
        editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        ShowCount();
    }

    // The part of the document that is searched.
    private (int Start, int End) Range() => settings.Scope == FindScope.Selection && selection is not null
        ? (selection.Offset, selection.EndOffset) : (0, editor.Document.TextLength);

    private List<Match>? Matches()
    {
        if (pattern is null)
            return null;

        var (start, end) = Range();
        try
        {
            return pattern.Matches(editor.Text).Where(match => match.Length > 0 && match.Index >= start &&
                match.Index + match.Length <= end).ToList();
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private void ShowCount()
    {
        if (settings.Text.Length == 0)
            Count.Text = "";
        else if (pattern is null)
            Count.Text = "잘못된 정규식";
        else if (Matches() is not { Count: > 0 } matches)
            Count.Text = "없음";
        else
        {
            var index = matches.FindIndex(match => match.Index == editor.SelectionStart && match.Length == editor.SelectionLength);
            Count.Text = index < 0 ? $"{matches.Count}개" : $"{index + 1} / {matches.Count}";
        }
    }

    public async Task FindAsync(bool forward)
    {
        pattern = CreatePattern();
        if (Matches() is not { } matches)
        {
            ShowCount();
            return;
        }

        var found = forward
            ? matches.FirstOrDefault(match => match.Index >= editor.SelectionStart + editor.SelectionLength)
            : matches.LastOrDefault(match => match.Index < editor.SelectionStart);
        // Past the last match of this document the search goes on in the other files of the scope.
        if (found is null && settings.Scope is FindScope.CurrentProject or FindScope.EntireSolution &&
            await findElsewhere(forward))
            return;

        found ??= forward ? matches.FirstOrDefault() : matches.LastOrDefault();
        if (found is not null)
            Select(found);
        ShowCount();
    }

    private void Select(Match match) => Select(match.Index, match.Length);

    public void Select(int offset, int length)
    {
        offset = Math.Clamp(offset, 0, editor.Document.TextLength);
        length = Math.Clamp(length, 0, editor.Document.TextLength - offset);
        editor.Select(offset, length);
        var location = editor.Document.GetLocation(offset);
        editor.ScrollTo(location.Line, location.Column);
        ShowCount();
    }

    private string WordAtCaret()
    {
        var document = editor.Document;
        int start = editor.CaretOffset, end = start;
        while (start > 0 && IsWord(document.GetCharAt(start - 1)))
            start--;
        while (end < document.TextLength && IsWord(document.GetCharAt(end)))
            end++;
        return document.GetText(start, end - start);

        static bool IsWord(char character) => char.IsLetterOrDigit(character) || character == '_';
    }

    // Keeps the panel at the top right corner of the text.
    private sealed class PanelAdorner : Adorner
    {
        private readonly FindPanel panel;

        public PanelAdorner(UIElement adorned, FindPanel panel) : base(adorned)
        {
            this.panel = panel;
            AddVisualChild(panel);
            AddLogicalChild(panel);
        }

        public void Release()
        {
            RemoveVisualChild(panel);
            RemoveLogicalChild(panel);
        }

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index) => panel;

        protected override Size MeasureOverride(Size constraint)
        {
            panel.Measure(AdornedElement.RenderSize);
            return AdornedElement.RenderSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var size = panel.DesiredSize;
            panel.Arrange(new Rect(new Point(Math.Max(0, finalSize.Width - size.Width), 0), size));
            return finalSize;
        }
    }

    // Marks every match that is on screen.
    private sealed class MatchRenderer(FindPanel panel) : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Selection;

        public void Draw(TextView view, DrawingContext drawing)
        {
            if (panel.pattern is not { } pattern || !view.VisualLinesValid || view.VisualLines.Count == 0 ||
                Application.Current.TryFindResource("BrushFindMatch") is not Brush brush)
                return;

            var (start, end) = panel.Range();
            start = Math.Max(start, view.VisualLines[0].FirstDocumentLine.Offset);
            end = Math.Min(end, view.VisualLines[^1].LastDocumentLine.EndOffset);
            if (end <= start)
                return;

            try
            {
                foreach (Match match in pattern.Matches(view.Document.GetText(start, end - start)))
                {
                    if (match.Length == 0)
                        continue;
                    var segment = new TextSegment { StartOffset = start + match.Index, Length = match.Length };
                    foreach (var area in BackgroundGeometryBuilder.GetRectsForSegment(view, segment))
                        drawing.DrawRectangle(brush, null, area);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // An expression this slow is not worth marking.
            }
        }
    }
}
