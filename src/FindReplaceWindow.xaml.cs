using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

internal enum FindLookIn { EntireSolution, CurrentProject, CurrentDocument }

// AllThenClose: Find All by the Enter key, after which the window goes away.
internal enum FindAction { Next, Previous, Skip, All, Replace, ReplaceAll, AllThenClose }

// The Find and Replace window. It only collects what to do; the main window does the searching.
internal partial class FindReplaceWindow : Window
{
    private readonly FindSettings settings;
    private readonly Func<FindAction, Task> run;
    private bool updating, busy;

    public FindReplaceWindow(FindSettings settings, Func<FindAction, Task> run)
    {
        this.settings = settings;
        this.run = run;
        InitializeComponent();
        DpiChanged += (_, _) => InvalidateMeasure();
    }

    // Set by the owner when the application ends; until then closing only hides the window.
    public bool Ending { get; set; }

    public bool IsReplace => ReplaceTab.IsChecked == true;
    public FindLookIn Scope => (FindLookIn)Math.Max(0, LookIn.SelectedIndex);
    public string ScopeName => ((ComboBoxItem)LookIn.SelectedItem).Content.ToString()!;
    public string FileTypeFilter => FileTypes.Text;
    public string ReplaceText => Replacement.Text;

    // Which of the "찾기 결과" panes Find All fills: 0 to 2.
    public int ResultPane => ResultPane3.IsChecked == true ? 2 : ResultPane2.IsChecked == true ? 1 : 0;

    public void ShowMessage(string text) => Message.Text = text;

    // text: what the editor suggests to search for, if anything.
    public void Present(string? text)
    {
        if (!string.IsNullOrEmpty(text))
            settings.Text = text;
        updating = true;
        Term.Text = settings.Text;
        MatchCase.IsChecked = settings.MatchCase;
        WholeWord.IsChecked = settings.WholeWord;
        UseRegex.IsChecked = settings.UseRegex;
        updating = false;
        Message.Text = "";
        Show();
        Activate();
        Term.Focus();
        Term.SelectAll();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!Ending)
        {
            e.Cancel = true;
            Hide();
            Owner?.Activate();
        }
        base.OnClosing(e);
    }

    private void SwitchPage(object sender, RoutedEventArgs e)
    {
        if (ReplacePart is null)
            return;

        var replace = IsReplace;
        ReplacePart.Visibility = ReplaceButton.Visibility = replace ? Visibility.Visible : Visibility.Collapsed;
        // Replace All lists nothing: the panes are those of Find All.
        ResultPanePart.Visibility = replace ? Visibility.Collapsed : Visibility.Visible;
        PreviousButton.Visibility = replace ? Visibility.Collapsed : Visibility.Visible;
        AllButton.Content = replace ? "Replace _All" : "Find _All";
        AllButton.Tag = replace ? "ReplaceAll" : "All";
        // Enter on "Find in Files" is Find All and closes the window (HandleKey). On "Replace in Files"
        // it stays Find Next, as replacing everything is not to be done by a key pressed out of habit.
        NextButton.IsDefault = replace;
    }

    private void ChangeTerm(object sender, TextChangedEventArgs e)
    {
        if (!updating)
            settings.Text = Term.Text;
    }

    // The terms searched for before, under the box: one is put into the box by choosing it.
    private void ShowHistory(object sender, RoutedEventArgs e)
    {
        if (settings.History.Count == 0)
        {
            Message.Text = "최근 검색어가 없습니다.";
            return;
        }
        var menu = new ContextMenu
        {
            PlacementTarget = Term, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            MinWidth = Term.ActualWidth + HistoryButton.ActualWidth + 4
        };
        foreach (var text in settings.History)
        {
            // A text block: as a string the header would take "_" for an access key.
            var entry = new MenuItem { Header = new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 480 } };
            entry.Click += (_, _) =>
            {
                Term.Text = text;
                Term.Focus();
                Term.SelectAll();
            };
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }

    private void TermKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.System && e.SystemKey == Key.Down && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            e.Handled = true;
            ShowHistory(sender, e);
        }
    }

    private void ChangeOption(object sender, RoutedEventArgs e)
    {
        settings.MatchCase = MatchCase.IsChecked == true;
        settings.WholeWord = WholeWord.IsChecked == true;
        settings.UseRegex = UseRegex.IsChecked == true;
    }

    private async void Run(object sender, RoutedEventArgs e) =>
        await RunAsync(Enum.Parse<FindAction>((string)((FrameworkElement)sender).Tag));

    private async void HandleKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Enter && !IsReplace && Keyboard.Modifiers == ModifierKeys.None &&
                 Keyboard.FocusedElement is not System.Windows.Controls.Primitives.ButtonBase && !LookIn.IsDropDownOpen)
        {
            // A button in focus is pressed by Enter as ever; elsewhere it finds all and closes.
            e.Handled = true;
            await RunAsync(FindAction.AllThenClose);
        }
        else if (e.Key == Key.F3)
        {
            e.Handled = true;
            await RunAsync(Keyboard.Modifiers == ModifierKeys.Shift ? FindAction.Previous : FindAction.Next);
        }
    }

    // One action at a time: a second click while files are being read would start from a stale position.
    public async Task RunAsync(FindAction action)
    {
        if (busy)
            return;

        busy = true;
        Message.Text = "";
        // What a search is done for is kept, whether or not it is found.
        settings.Remember(settings.Text);
        try
        {
            await run(action);
        }
        finally
        {
            busy = false;
        }
    }
}
