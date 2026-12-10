using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MyIDE;

internal enum FindLookIn { EntireSolution, CurrentProject, CurrentDocument }

internal enum FindAction { Next, Previous, Skip, All, Replace, ReplaceAll }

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
        PreviousButton.Visibility = replace ? Visibility.Collapsed : Visibility.Visible;
        AllButton.Content = replace ? "Replace _All" : "Find _All";
        AllButton.Tag = replace ? "ReplaceAll" : "All";
    }

    private void ChangeTerm(object sender, TextChangedEventArgs e)
    {
        if (!updating)
            settings.Text = Term.Text;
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
