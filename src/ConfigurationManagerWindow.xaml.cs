using System.Windows;
using System.Windows.Controls;

namespace MyIDE;

// "Configuration Manager" of a solution: for each configuration and platform of the solution, what
// every project is built as and whether the solution builds it. What is changed here is in
// Changes when the window closes; the caller writes it to the .sln.
public partial class ConfigurationManagerWindow : Window
{
    // One project under the configuration and platform of the solution that are shown.
    internal sealed class Row(string name, string? path, string key, ProjectContext context, IReadOnlyList<string> configurations,
        IReadOnlyList<string> platforms, bool canDeploy, Action<string, ProjectContext> changed)
    {
        private ProjectContext context = context;

        public string Name => name;
        public string? Path => path;
        public IReadOnlyList<string> Configurations => configurations;
        public IReadOnlyList<string> Platforms => platforms;
        public bool CanDeploy => canDeploy;

        // A box that loses its row for a moment gives null: nothing the user chose.
        public string? Configuration
        {
            get => context.Configuration;
            set => Set(value is null ? context : context with { Configuration = value });
        }

        public string? Platform
        {
            get => context.Platform;
            set => Set(value is null ? context : context with { Platform = value });
        }

        public bool Build
        {
            get => context.Build;
            set => Set(context with { Build = value });
        }

        public bool Deploy
        {
            get => context.Deploy;
            set => Set(context with { Deploy = value });
        }

        private void Set(ProjectContext value)
        {
            if (value == context)
                return;
            context = value;
            changed(key, value);
        }
    }

    private sealed record Choices(HashSet<string> Configurations, HashSet<string> Platforms)
    {
        public bool Deploys { get; set; }
    }

    private readonly SolutionStructure solution;
    private readonly Dictionary<string, ProjectContext> contexts;
    private readonly Dictionary<Guid, Choices> choices = [];
    private readonly List<ExplorerNode> projects;
    private bool updating;
    private int shown;

    // The lines to write: by key, as SolutionContexts.Apply takes them.
    internal Dictionary<string, ProjectContext> Changes { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal SolutionConfiguration? SelectedConfiguration => SolutionConfiguration.SelectedItem as SolutionConfiguration;
    internal string? SelectedPlatform => SolutionPlatform.SelectedItem as string;

    internal ConfigurationManagerWindow(SolutionStructure solution, IReadOnlyList<string> lines, BuildConfiguration? selected)
    {
        this.solution = solution;
        contexts = SolutionContexts.Read(lines);
        // What a project can be built as: every configuration and platform the solution names for it.
        foreach (var (key, context) in contexts)
        {
            if (key.Length < 38 || !Guid.TryParse(key[..38], out var id))
                continue;
            if (!choices.TryGetValue(id, out var known))
                choices[id] = known = new Choices(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
            known.Configurations.Add(context.Configuration);
            known.Platforms.Add(context.Platform);
            known.Deploys |= context.Deploy;
        }
        projects = solution.Projects.Where(node => node.SolutionEntryId is not null)
            .GroupBy(node => node.SolutionEntryId!.Value).Select(group => group.First())
            .OrderBy(node => node.Name, StringComparer.OrdinalIgnoreCase).ToList();

        InitializeComponent();
        DpiChanged += (_, _) => InvalidateMeasure();
        updating = true;
        SolutionConfiguration.ItemsSource = solution.Configurations;
        SolutionConfiguration.SelectedItem = solution.Configurations.FirstOrDefault(configuration =>
            StringComparer.OrdinalIgnoreCase.Equals(configuration.Name, selected?.Name)) ?? solution.Configurations.FirstOrDefault();
        updating = false;
        ShowPlatforms(selected?.Platform);
    }

    private void SolutionConfigurationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating)
            ShowPlatforms(SelectedPlatform);
    }

    private void SolutionPlatformChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updating)
            ShowRows();
    }

    private void ShowPlatforms(string? preferred)
    {
        var platforms = SelectedConfiguration?.Platforms ?? [];
        updating = true;
        SolutionPlatform.ItemsSource = platforms;
        SolutionPlatform.SelectedItem = platforms.FirstOrDefault(platform =>
            StringComparer.OrdinalIgnoreCase.Equals(platform, preferred)) ?? platforms.FirstOrDefault();
        updating = false;
        ShowRows();
    }

    private void ShowRows()
    {
        if (SelectedConfiguration is not { } configuration || SelectedPlatform is not { } platform)
        {
            Projects.ItemsSource = null;
            Note.Text = "솔루션에 구성이 없습니다.";
            return;
        }
        var rows = new List<Row>();
        var loaded = ExcludeUnloaded.IsChecked == true;
        foreach (var project in projects)
        {
            if (loaded && project.IsUnloaded)
                continue;
            var id = project.SolutionEntryId!.Value;
            var key = SolutionContexts.Key(id, configuration.Name, platform);
            // A project the solution says nothing of here is built as the solution is.
            var context = contexts.GetValueOrDefault(key) ?? new ProjectContext(configuration.Name, platform, true, false);
            var known = choices.GetValueOrDefault(id);
            rows.Add(new Row(project.Name, project.SourceProject?.Path ?? project.PathHint, key, context,
                With(known?.Configurations ?? solution.Configurations.Select(item => item.Name), context.Configuration),
                With(known?.Platforms ?? solution.Configurations.SelectMany(item => item.Platforms), context.Platform),
                known?.Deploys == true, Changed));
        }
        Projects.ItemsSource = rows;
        shown = rows.Count;
        ShowNote();

        static List<string> With(IEnumerable<string> names, string current)
        {
            var list = names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            var index = list.FindIndex(name => StringComparer.OrdinalIgnoreCase.Equals(name, current));
            // The value itself, so the box finds it among its items.
            if (index < 0)
                list.Insert(0, current);
            else
                list[index] = current;
            return list;
        }
    }

    private void Changed(string key, ProjectContext context)
    {
        contexts[key] = context;
        Changes[key] = context;
        ShowNote();
    }

    private void ShowNote() =>
        Note.Text = (shown == projects.Count ? $"프로젝트 {shown}개" : $"프로젝트 {shown}개 (unloaded {projects.Count - shown}개 제외)") +
            (Changes.Count == 0 ? "" : $" · 변경 {Changes.Count}건 (닫을 때 .sln에 저장)");

    private void ExcludeUnloadedChanged(object sender, RoutedEventArgs e) => ShowRows();

    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
