using System.Diagnostics;
using System.Windows.Controls;

namespace MyIDE;

public partial class MainWindow
{
    private SolutionStructure? activeSolution;
    private SolutionStructure? symbolSolution;
    private BuildConfiguration? symbolConfiguration;
    private CancellationTokenSource? symbolEvaluation;
    private readonly Dictionary<ProjectSource, Task<string[]>> projectSymbols = [];
    private bool updatingPlatformPicker;

    private void PlatformChanged(object sender, SelectionChangedEventArgs e)
    {
        if (updatingPlatformPicker)
            return;
        RefreshEditorSymbols();
        RefreshStartupChoices();
    }

    private void RefreshEditorSymbols(bool force = false)
    {
        var configuration = ConfigurationPicker.SelectedItem is SolutionConfiguration selected &&
            PlatformPicker.SelectedItem is string platform
            ? new BuildConfiguration(selected.Name, platform) : null;
        if (!force && ReferenceEquals(symbolSolution, activeSolution) &&
            symbolConfiguration == configuration)
            return;

        CancelEditorSymbolEvaluation();
        symbolSolution = activeSolution;
        symbolConfiguration = configuration;
        foreach (var document in AllTabs().Select(tab => tab.Tag).OfType<EditorTab>())
            ApplyEditorSymbols(document);
    }

    private void ApplyEditorSymbols(EditorTab document)
    {
        if (CppEditorSupport.Of(document.Editor) is { } cpp)
        {
            // The standard and the include directories of the project the file is compiled in.
            cpp.SetProject(symbolSolution is { Root.PathHint: { } home } opened && document.Project is { } native &&
                           NativeProject.Is(native.Path) && StringComparer.OrdinalIgnoreCase.Equals(document.SolutionPath, home)
                ? CppProjectInfo.ReadAsync(native.Path, home,
                    symbolConfiguration is { } chosen ? opened.GetProjectConfiguration(native.Id, chosen) : null)
                : null);
            return;
        }
        if (document.CSharp is not { } csharp)
            return;

        if (symbolSolution is not { Root.PathHint: { } solutionPath } solution ||
            symbolConfiguration is not { } configuration || document.Project is not { } project ||
            !StringComparer.OrdinalIgnoreCase.Equals(document.SolutionPath, solutionPath))
        {
            csharp.SetProjectSymbols(null);
            return;
        }

        if (!projectSymbols.TryGetValue(project, out var symbols))
        {
            var token = (symbolEvaluation ??= new CancellationTokenSource()).Token;
            var mapped = solution.GetProjectConfiguration(project.Id, configuration);
            symbols = Task.Run(() => ReadEditorSymbolsAsync(project.Path, solutionPath, mapped, token));
            projectSymbols.Add(project, symbols);
        }
        csharp.SetProjectSymbols(symbols);
    }

    private static async Task<string[]> ReadEditorSymbolsAsync(string projectPath, string solutionPath,
        BuildConfiguration configuration, CancellationToken token)
    {
        try
        {
            return await SolutionLoader.ReadDefineConstantsAsync(projectPath, solutionPath, configuration, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return []; }
        catch (Exception error)
        {
            Trace.TraceWarning("Could not evaluate compiler constants for {0}: {1}", projectPath, error.Message);
            return [];
        }
    }

    private void CancelEditorSymbolEvaluation()
    {
        symbolEvaluation?.Cancel();
        symbolEvaluation?.Dispose();
        symbolEvaluation = null;
        projectSymbols.Clear();
    }
}
