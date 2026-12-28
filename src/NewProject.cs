using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace MyIDE;

internal sealed record ProjectTemplate(string Name, string ShortName)
{
    public string Label => $"{Name} ({ShortName})";
}

internal static class NewProject
{
    internal static async Task<IReadOnlyList<ProjectTemplate>> GetTemplatesAsync(string directory)
    {
        var output = await RunAsync(directory, "new", "list", "--type", "project", "--language", "C#");
        var templates = new List<ProjectTemplate>();
        var inTable = false;
        foreach (var line in output.Split('\n'))
        {
            var row = line.Trim();
            if (!inTable)
            {
                inTable = row.StartsWith("---", StringComparison.Ordinal);
                continue;
            }
            var columns = Regex.Split(row, @"\s{2,}");
            if (columns.Length >= 3 &&
                columns[2].Split(',', StringSplitOptions.TrimEntries).Contains("C#", StringComparer.OrdinalIgnoreCase))
            {
                templates.Add(new ProjectTemplate(columns[0], columns[1].Split(',')[0].Trim()));
            }
        }
        return templates.DistinctBy(template => template.ShortName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static async Task<IReadOnlyList<string>> GetFrameworksAsync(ProjectTemplate template, string directory)
    {
        var help = await RunAsync(directory, "new", template.ShortName, "--language", "C#", "--help");
        var framework = Regex.Match(help, @"(?m)^\s*(?:-\S+,\s+)?--framework\s+<(?<choices>[^>\r\n]+)>");
        return framework.Groups["choices"].Value.Split('|',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(choice => Regex.IsMatch(choice, @"^net(?:coreapp|standard)?\d", RegexOptions.IgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static async Task<string> CreateAsync(ProjectTemplate template, string name, string directory, string? framework,
        bool withSolution = true)
    {
        name = name.Trim();
        if (name.Length == 0 || name is "." or ".." || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("유효한 프로젝트 이름을 입력하세요.");
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("프로젝트 폴더의 전체 경로를 입력하세요.");

        directory = Path.GetFullPath(directory);
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
            throw new IOException("새 폴더나 비어 있는 폴더를 선택하세요.");
        Directory.CreateDirectory(directory);
        var creation = new List<string> { "new", template.ShortName, "--language", "C#", "--name", name, "--output", directory };
        if (framework is not null)
            creation.AddRange(["--framework", framework]);
        await RunAsync(directory, creation.ToArray());

        var projects = Directory.EnumerateFiles(directory, "*.csproj", SearchOption.AllDirectories).ToArray();
        var primary = projects.FirstOrDefault(path => Path.GetFileNameWithoutExtension(path)
            .Equals(name, StringComparison.OrdinalIgnoreCase)) ?? projects.SingleOrDefault();
        if (primary is null)
            throw new IOException("템플릿에서 생성된 C# 프로젝트를 찾을 수 없습니다.");

        // For a solution that is open: the project alone, which that solution is then given.
        if (!withSolution)
            return primary;

        var projectDirectory = Path.GetDirectoryName(primary)!;
        var solutionName = Path.GetFileNameWithoutExtension(primary);
        var solution = Path.Combine(projectDirectory, solutionName + ".sln");
        if (!File.Exists(solution))
        {
            var help = await RunAsync(projectDirectory, "new", "sln", "--help");
            var args = new List<string> { "new", "sln", "--name", solutionName };
            if (help.Contains("--format", StringComparison.Ordinal))
                args.AddRange(["--format", "sln"]);
            await RunAsync(projectDirectory, args.ToArray());
            if (!File.Exists(solution))
                throw new IOException("생성된 .sln 파일을 찾을 수 없습니다.");
        }

        await RunAsync(projectDirectory, ["sln", solution, "add", "--in-root", .. projects]);
        return solution;
    }

    private static async Task<string> RunAsync(string directory, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet을 실행할 수 없습니다.");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var result = await output;
        var diagnostics = await errors;
        if (process.ExitCode != 0)
            throw new IOException($"{result}\n{diagnostics}".Trim());
        return result;
    }
}
