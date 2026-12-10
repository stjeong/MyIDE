using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;

namespace MyIDE;

// "종료" of the file menu closes every window of MyIDE that is running, each as its own close
// button would; the close button of a window closes that window alone. What the windows had open
// then is kept, and opened again in as many windows the next time MyIDE is started by itself.
public partial class MainWindow
{
    // Set for a moment by the instance that is asked to exit; all instances wait for it.
    private readonly EventWaitHandle exitAll = new(false, EventResetMode.ManualReset, @"Local\MyIDE.ExitAll");
    private RegisteredWaitHandle? exitWait;
    private bool exiting;

    private string SessionPath => Path.Combine(Path.GetDirectoryName(settingsPath)!, "session.json");

    // The solution file or the folder that is open here.
    private string? OpenWorkspace => folderProject?.Directory ?? activeSolution?.Root.PathHint;

    private void ListenForExitAll()
    {
        exitWait = ThreadPool.RegisterWaitForSingleObject(exitAll, (_, _) => Dispatcher.BeginInvoke(async () =>
        {
            // The one that asked closes itself once the others have been told.
            if (!exiting && !closing)
                CloseForExit();
            if (closing)
                return;
            // Still open, for files its user chose not to leave: it waits for the next time.
            await Task.Delay(1000);
            if (!closing)
                ListenForExitAll();
        }), null, Timeout.Infinite, executeOnlyOnce: true);
    }

    private async void ExitAll(object sender, RoutedEventArgs e)
    {
        if (exiting)
            return;

        exiting = true;
        // The windows that close for this write down what they had open.
        ChangeSession(_ => []);
        exitAll.Set();
        await Task.Delay(500);
        exitAll.Reset();
        exiting = false;
        CloseForExit();
    }

    private void CloseForExit()
    {
        var open = OpenWorkspace;
        Close();
        if (closing && open is not null)
            ChangeSession(paths => [.. paths, open]);
    }

    // Reads the session, and writes what the change makes of it. One instance at a time.
    private List<string> ChangeSession(Func<List<string>, List<string>> change)
    {
        using var guard = new Mutex(false, @"Local\MyIDE.Session");
        var held = false;
        try
        {
            try { held = guard.WaitOne(3000); }
            catch (AbandonedMutexException) { held = true; }

            List<string> paths = [];
            try
            {
                if (File.Exists(SessionPath))
                    paths = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(SessionPath)) ?? [];
            }
            catch (JsonException) { }
            var changed = change(paths);
            Directory.CreateDirectory(Path.GetDirectoryName(SessionPath)!);
            File.WriteAllText(SessionPath, JsonSerializer.Serialize(changed));
            return paths;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not keep the session: {0}", error.Message);
            return [];
        }
        finally
        {
            if (held)
                guard.ReleaseMutex();
        }
    }

    // What the last "종료" closed, taken so that it is opened once: the first for this window, the
    // rest each in a window of its own. null when there is nothing.
    private string? TakeSession()
    {
        var paths = ChangeSession(_ => []).Where(path => File.Exists(path) || Directory.Exists(path))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var path in paths.Skip(1))
        {
            try
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                start.ArgumentList.Add(path);
                Process.Start(start)?.Dispose();
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Trace.TraceWarning("Could not start another window: {0}", error.Message);
            }
        }
        return paths.FirstOrDefault();
    }
}
