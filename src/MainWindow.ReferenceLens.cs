using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;

namespace MyIDE;

// "N references" above the types and methods of the open C# files. The counting runs in the
// background and each count appears as it is found; what was counted is kept by file and the hash
// of its text in .myide\reference_counts.json, and shown at once when the file is opened again.
public partial class MainWindow
{
    private readonly ConditionalWeakTable<TextEditor, ReferenceLens> referenceLenses = [];
    private Dictionary<string, CodeNavigation.LensCache> referenceCounts = new(StringComparer.OrdinalIgnoreCase);
    private string? referenceCountsPath;
    private DispatcherTimer? referenceLensTimer;
    private CancellationTokenSource? referenceLensRun;

    // Called whenever an editor comes to the front or its text changes; the work starts after a pause.
    private void ScheduleReferenceLenses()
    {
        if (closing)
            return;
        if (referenceLensTimer is null)
        {
            referenceLensTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(900) };
            referenceLensTimer.Tick += async (_, _) =>
            {
                referenceLensTimer.Stop();
                await RefreshReferenceLensesAsync();
            };
        }
        referenceLensTimer.Stop();
        referenceLensTimer.Start();
    }

    private async Task RefreshReferenceLensesAsync()
    {
        if (closing)
            return;

        var active = (EditorTabs.SelectedItem as TabItem)?.Tag as EditorTab;
        var editors = AllTabs().Where(tab => tab.Content is not (DiffView or FileDiffView)).Select(tab => tab.Tag).OfType<EditorTab>()
            .Where(tab => IsCSharp(tab.Path)).DistinctBy(tab => tab.Editor.Document)
            .Select(tab => (Tab: tab, Lens: referenceLenses.GetValue(tab.Editor, editor =>
            {
                editor.Document.TextChanged += (_, _) => ScheduleReferenceLenses();
                var lens = new ReferenceLens(editor);
                lens.Clicked += async (offset, screen) => await ShowReferencesPopupAsync(editor, tab.Path, offset, screen);
                return lens;
            }), Version: tab.Editor.Document.Version, Text: tab.Editor.Text)).ToList();
        // Nothing to do unless a text is newer than what was counted for it.
        bool IsStale((EditorTab Tab, ReferenceLens Lens, ITextSourceVersion Version, string Text) entry) =>
            entry.Lens.Done is not { } done || !done.BelongsToSameDocumentAs(entry.Version) || done.CompareAge(entry.Version) != 0;
        if (!editors.Any(IsStale))
            return;

        referenceLensRun?.Cancel();
        using var run = new CancellationTokenSource();
        referenceLensRun = run;
        var token = run.Token;
        // The editor in front first, then those that changed.
        editors = [.. editors.OrderBy(entry => entry.Tab == active ? 0 : IsStale(entry) ? 1 : 2)];
        var byPath = editors.ToDictionary(entry => entry.Tab.Path, StringComparer.OrdinalIgnoreCase);

        var countsPath = WorkspacePath is { } workspace && Path.GetDirectoryName(workspace) is { } directory
            ? Path.Combine(directory, ".myide", "reference_counts.json") : null;
        if (!StringComparer.OrdinalIgnoreCase.Equals(countsPath, referenceCountsPath))
        {
            referenceCountsPath = countsPath;
            referenceCounts = ReadReferenceCounts(countsPath);
        }
        var counts = referenceCounts;
        var texts = OpenTexts();
        var all = SolutionFiles().Where(file => IsCSharp(file.Path))
            .Select(file => new CodeNavigation.SourceFile(file.Path, texts.GetValueOrDefault(file.Path))).ToList();
        var open = editors.Select(entry => new CodeNavigation.SourceFile(entry.Tab.Path, entry.Text)).ToList();
        var changed = false;
        try
        {
            string[] symbols = [];
            if ((active is not null && IsCSharp(active.Path) ? active : editors[0].Tab).Project is { } project &&
                projectSymbols.TryGetValue(project, out var evaluated))
                symbols = await evaluated.WaitAsync(token);

            // Results come from the worker thread one by one; each is shown if its editor still has that text.
            void Post(string path, Action<ReferenceLens> show, Action? always = null) => Dispatcher.BeginInvoke(() =>
            {
                if (closing || token.IsCancellationRequested || !byPath.TryGetValue(path, out var entry))
                    return;
                always?.Invoke();
                if (entry.Tab.Editor.Document.Version is { } now && now.BelongsToSameDocumentAs(entry.Version) &&
                    now.CompareAge(entry.Version) == 0)
                    show(entry.Lens);
            }, DispatcherPriority.Background);

            await CodeNavigation.CountReferencesAsync(open, all, symbols,
                new Dictionary<string, CodeNavigation.LensCache>(counts, StringComparer.OrdinalIgnoreCase),
                (path, items) => Post(path, lens => lens.Set(items.Select(item => (item.Key, item.Offset, item.NameOffset, item.Count, item.Pending)))),
                (path, key, count) => Post(path, lens => lens.Update(key, count)),
                (path, result) => Post(path, _ => { }, () =>
                {
                    byPath[path].Lens.Done = byPath[path].Version;
                    if (!counts.TryGetValue(path, out var before) || !ReferenceEquals(before, result))
                    {
                        counts[path] = result;
                        changed = true;
                    }
                }), token);
            // What was posted is handled before the counts are written.
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (referenceLensRun == run)
                referenceLensRun = null;
        }
        if (changed && countsPath is not null && !closing)
            SaveReferenceCounts(countsPath, counts);
    }

    // A count above a declaration was clicked: the places that use it, in a popup above the count.
    private async Task ShowReferencesPopupAsync(TextEditor editor, string path, int offset, System.Windows.Point screen)
    {
        navigation?.Cancel();
        using var request = new CancellationTokenSource();
        navigation = request;
        var token = request.Token;
        var texts = OpenTexts();
        var files = SolutionFiles().Where(file => IsCSharp(file.Path))
            .Select(file => new CodeNavigation.SourceFile(file.Path, texts.GetValueOrDefault(file.Path))).ToArray();
        var root = WorkspacePath is { } workspace ? Path.GetDirectoryName(workspace) : null;
        Status.Text = "사용처를 찾는 중…";
        try
        {
            string[] symbols = [];
            if (ProjectOf(editor, path) is { } project && projectSymbols.TryGetValue(project, out var evaluated))
                symbols = await evaluated.WaitAsync(token);
            var found = await CodeNavigation.FindReferencesAsync(path, editor.Text, offset, files, symbols, token);
            if (closing || token.IsCancellationRequested || found.Name is not { } name)
                return;

            // What the count counts: uses the compiler binds to the declaration, not declarations.
            var results = found.Found.Where(use => use.Sure && !use.IsDeclaration)
                .OrderBy(use => StringComparer.OrdinalIgnoreCase.Equals(use.Path, path) ? 0 : 1)
                .ThenBy(use => use.Path, StringComparer.OrdinalIgnoreCase).ThenBy(use => use.Start)
                .Select(use => Describe(use.Path, root is null ? use.Path : Path.GetRelativePath(root, use.Path), use.Text,
                    (use.Start, use.Length), use.Text.AsSpan(0, use.Start).Count('\n') + 1)).ToList();
            Status.Text = $"\"{name}\" · 참조 {results.Count}곳";
            var owner = GetWindow(editor) ?? this;
            new ReferencesPopup(owner, name, results, editor.FontFamily,
                async result => await ShowMatchAsync(result.Path, result.Offset, result.Length)).ShowAt(screen);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (navigation == request)
                navigation = null;
        }
    }

    private static Dictionary<string, CodeNavigation.LensCache> ReadReferenceCounts(string? path)
    {
        var empty = new Dictionary<string, CodeNavigation.LensCache>(StringComparer.OrdinalIgnoreCase);
        if (path is null || !File.Exists(path))
            return empty;
        try
        {
            var read = JsonSerializer.Deserialize<Dictionary<string, CodeNavigation.LensCache>>(File.ReadAllText(path));
            return read is null ? empty : new Dictionary<string, CodeNavigation.LensCache>(
                read.Where(pair => pair.Value is { Hash: not null, World: not null, Counts: not null }), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return empty;
        }
    }

    private static void SaveReferenceCounts(string path, Dictionary<string, CodeNavigation.LensCache> counts)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(counts));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Counted again the next time.
        }
    }
}
