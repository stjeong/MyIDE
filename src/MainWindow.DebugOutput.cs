using System.Text;
using System.Windows.Threading;

namespace MyIDE;

// What a program being debugged hands to the debugger is shown with the build output. A program
// may say a great deal, as one that reports the same error for every frame it draws: adding each
// message to the text by itself, which costs more the longer the text is, would leave the window
// no time for anything else. So the messages are gathered and shown ten times a second, and of
// the whole only the end is kept.
public partial class MainWindow
{
    private const int MaximumOutputLength = 200_000;
    private const string OutputCut = "… (앞부분은 지워졌습니다)\n";
    private readonly StringBuilder pendingOutput = new();
    private DispatcherTimer? outputTimer;

    private void AppendDebugOutput(string text)
    {
        if (closing || text.Length == 0)
            return;
        pendingOutput.Append(text);
        // More than is ever shown: the beginning of it would be cut away anyway.
        if (pendingOutput.Length > MaximumOutputLength * 2)
            pendingOutput.Remove(0, pendingOutput.Length - MaximumOutputLength);
        if (outputTimer is null)
        {
            outputTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
            outputTimer.Tick += (_, _) => FlushDebugOutput();
        }
        if (!outputTimer.IsEnabled)
            outputTimer.Start();
    }

    private void FlushDebugOutput()
    {
        outputTimer?.Stop();
        if (pendingOutput.Length == 0)
            return;
        var added = pendingOutput.ToString();
        pendingOutput.Clear();
        if (closing)
            return;
        if (BuildOutput.Text.Length + added.Length > MaximumOutputLength)
        {
            // The later half stays, from where a line begins.
            var all = BuildOutput.Text + added;
            var from = all.Length - MaximumOutputLength / 2;
            var line = all.IndexOf('\n', from);
            BuildOutput.Text = OutputCut + all[(line >= 0 && line - from < 4000 ? line + 1 : from)..];
        }
        else
            BuildOutput.AppendText(added);
        BuildOutput.ScrollToEnd();
    }
}
