using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace MyIDE;

// How to run one script of a folder project. Edited in place by the configurations window.
internal sealed class RunConfiguration : INotifyPropertyChanged
{
    private string name = "", script = "", parameters = "", workingDirectory = "", interpreter = "", environment = "", toolArguments = "";
    private string parametersWsl = "", parametersSsh = "";

    public string Name { get => name; set => Set(ref name, value); }
    public string Script { get => script; set => Set(ref script, value); }
    // The arguments of the program where it runs on this computer, in WSL and over SSH.
    public string Parameters { get => parameters; set => Set(ref parameters, value); }
    public string ParametersWsl { get => parametersWsl; set => Set(ref parametersWsl, value); }
    public string ParametersSsh { get => parametersSsh; set => Set(ref parametersSsh, value); }

    // Those for the kind of environment: where there are none, WSL takes those of SSH and SSH those
    // of WSL, and both those of this computer when the other has none either.
    public string ParametersFor(RunEnvironmentType type)
    {
        var (own, other) = type switch
        {
            RunEnvironmentType.Wsl => (ParametersWsl, ParametersSsh),
            RunEnvironmentType.Ssh => (ParametersSsh, ParametersWsl),
            _ => (Parameters, Parameters)
        };
        return own.Trim().Length > 0 ? own : other.Trim().Length > 0 ? other : Parameters;
    }
    public string WorkingDirectory { get => workingDirectory; set => Set(ref workingDirectory, value); }
    // Empty: whichever python is found first on the PATH.
    public string Interpreter { get => interpreter; set => Set(ref interpreter, value); }
    // NAME=value pairs separated by semicolons.
    public string Environment { get => environment; set => Set(ref environment, value); }

    // The variables of an Environment text, in their order: a NAME=value line for each, which is
    // how the window writes them, or as they were written before, on one line with semicolons between.
    public static List<(string Name, string Value)> ParseVariables(string text)
    {
        var found = new List<(string, string)>();
        var parts = text.Contains('\n')
            ? text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            : text.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            var equals = part.IndexOf('=');
            var name = (equals < 0 ? part : part[..equals]).Trim();
            if (name.Length > 0)
                found.Add((name, equals < 0 ? "" : part[(equals + 1)..]));
        }
        return found;
    }

    // Every variable ends its line, so one alone is not taken for the form of before.
    public static string FormatVariables(IEnumerable<(string Name, string Value)> variables) =>
        string.Concat(variables.Select(pair => $"{pair.Name}={pair.Value}\n"));

    // Of a Go configuration: what "go build" is given besides the program, such as -tags or -race.
    public string ToolArguments { get => toolArguments; set => Set(ref toolArguments, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    public RunConfiguration Copy(string newName) => new()
    {
        Name = newName, Script = Script, Parameters = Parameters, ParametersWsl = ParametersWsl, ParametersSsh = ParametersSsh,
        WorkingDirectory = WorkingDirectory,
        Interpreter = Interpreter, Environment = Environment, ToolArguments = ToolArguments
    };

    private void Set(ref string field, string? value, [CallerMemberName] string? property = null)
    {
        value ??= "";
        if (field == value)
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}

// The run configurations of a folder project, kept beside its definition in the .myide directory.
internal sealed record RunConfigurations(List<RunConfiguration> Items, string? Selected)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static string FileOf(string directory) => Path.Combine(directory, ".myide", "run.json");

    public string Serialize() => JsonSerializer.Serialize(this, Options);

    // Nothing saved yet, or a file that cannot be used, gives an empty list.
    public static RunConfigurations Read(string directory)
    {
        try
        {
            var file = FileOf(directory);
            if (File.Exists(file) && JsonSerializer.Deserialize<RunConfigurations>(File.ReadAllText(file)) is { Items: not null } saved)
                return saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("Could not read the run configurations: {0}", error.Message);
        }
        return new RunConfigurations([], null);
    }

    public void Save(string directory)
    {
        var file = FileOf(directory);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, Serialize());
    }
}
