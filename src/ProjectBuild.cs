using System.Diagnostics;
using System.IO;
using System.Text;

namespace MyIDE;

internal enum ProjectAction { Build, Rebuild, Clean, Publish }

internal static class ProjectBuild
{
    // Whether a build may hand its work to the MSBuild server of the .NET SDK. Projects built side by
    // side each look for the one server, and those that do not reach it in time warn of it.
    internal static bool UseMsBuildServer { get; set; }

    internal static async Task<int> RunAsync(ProjectAction action, string projectPath, string solutionPath,
        BuildConfiguration? configuration, Action<string> log, CancellationToken token)
    {
        var (runtime, tools) = await SolutionLoader.GetProjectRuntimeAsync(projectPath, solutionPath, configuration, token);
        if (runtime == ProjectRuntime.Unsupported)
            throw new NotSupportedException("이 명령은 .NET Framework, .NET Core 또는 .NET 5 이상을 대상으로 하는 프로젝트에서 사용할 수 있습니다.");

        return await RunActionsAsync(action, projectPath, solutionPath, configuration,
            runtime == ProjectRuntime.DotNetFramework, tools, log, token);
    }

    internal static async Task<int> RunActionsAsync(ProjectAction action, string inputPath, string solutionPath,
        BuildConfiguration? configuration, bool useMsBuild, string? tools, Action<string> log, CancellationToken token)
    {
        var commands = action == ProjectAction.Rebuild
            ? new[] { ProjectAction.Clean, ProjectAction.Build }
            : new[] { action };
        foreach (var command in commands)
        {
            token.ThrowIfCancellationRequested();
            var exitCode = await RunCommandAsync(command, inputPath, solutionPath, configuration,
                useMsBuild, tools, log, token);
            if (exitCode != 0)
                return exitCode;
        }
        return 0;
    }

    // target: an MSBuild target other than that of the action. restore: whether packages are restored
    // first; null leaves it to what the action usually does. extra: more arguments for the command.
    internal static async Task<int> RunCommandAsync(ProjectAction action, string inputPath, string solutionPath,
        BuildConfiguration? configuration, bool useMsBuild, string? visualStudioTools,
        Action<string> log, CancellationToken token, string? target = null, bool? restore = null, string[]? extra = null)
    {
        // A project for these versions of .NET Framework is built by MSBuild itself, not by the one of the .NET SDK.
        var framework = FrameworkVersion(inputPath);
        var legacy = framework is "v2.0" or "v3.5" or "v4.0" or "v4.8";
        // Before 4.0 there are no packages to restore, and an old MSBuild does not know the switch.
        var restores = framework is not ("v2.0" or "v3.5");
        var program = legacy ? "msbuild" : "dotnet";
        if (legacy)
            useMsBuild = true;
        var start = new ProcessStartInfo(legacy ? await FindMsBuildAsync(token) : "dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(inputPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        if (!UseMsBuildServer)
            start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        var solutionDirectory = Path.GetDirectoryName(solutionPath)!.TrimEnd('\\', '/') + "/";
        var command = useMsBuild ? "msbuild" : action.ToString().ToLowerInvariant();
        if (!legacy)
            start.ArgumentList.Add(command);
        start.ArgumentList.Add(inputPath);
        var targetArgument = useMsBuild ? $" -target:{target ?? action.ToString()}" : "";
        if (useMsBuild)
        {
            start.ArgumentList.Add($"-target:{target ?? action.ToString()}");
            if (restores && (restore ?? action is ProjectAction.Build or ProjectAction.Publish))
                start.ArgumentList.Add("-restore");
            if (visualStudioTools is not null)
                start.ArgumentList.Add($"-p:VSToolsPath={SolutionLoader.EscapeProperty(visualStudioTools)}");
        }
        else if (restore == false)
            start.ArgumentList.Add("--no-restore");
        foreach (var argument in extra ?? [])
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add($"-p:SolutionDir={SolutionLoader.EscapeProperty(solutionDirectory)}");
        start.ArgumentList.Add($"-p:SolutionPath={SolutionLoader.EscapeProperty(solutionPath)}");
        if (Path.GetExtension(inputPath).Equals(".sln", StringComparison.OrdinalIgnoreCase))
        {
            start.ArgumentList.Add($"-p:SolutionName={SolutionLoader.EscapeProperty(Path.GetFileNameWithoutExtension(solutionPath))}");
            start.ArgumentList.Add($"-p:SolutionFileName={SolutionLoader.EscapeProperty(Path.GetFileName(solutionPath))}");
        }
        if (configuration is not null)
        {
            start.ArgumentList.Add($"-p:Configuration={SolutionLoader.EscapeProperty(configuration.Name)}");
            start.ArgumentList.Add($"-p:Platform={SolutionLoader.EscapeProperty(configuration.Platform)}");
        }
        var shown = legacy ? "msbuild" : $"dotnet {command}";
        log($"> {shown} \"{inputPath}\"{targetArgument}" +
            (configuration is null ? "" : $"  [{configuration.Name} | {configuration.Platform}]"));

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{program}을 실행할 수 없습니다.");
        var output = ReadLinesAsync(process.StandardOutput);
        var errors = ReadLinesAsync(process.StandardError);
        try
        {
            await process.WaitForExitAsync(token);
            await Task.WhenAll(output, errors);
            log($"{shown}{targetArgument} · 종료 코드 {process.ExitCode}");
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            throw;
        }

        async Task ReadLinesAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync(token) is { } line)
                log(line);
        }
    }

    // A program without a console: <OutputType> is WinExe.
    internal static bool IsWindowsProgram(string projectPath)
    {
        try
        {
            return System.Xml.Linq.XDocument.Load(projectPath).Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "OutputType")?.Value.Trim()
                .Equals("WinExe", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return false;
        }
    }

    // "Exe" for a project whose <OutputType> is Exe or WinExe, so one that can be started; "Library"
    // for every other, also one that does not say, as a library is what is built then.
    internal static string OutputKind(string projectPath)
    {
        try
        {
            var type = System.Xml.Linq.XDocument.Load(projectPath).Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "OutputType")?.Value.Trim();
            return type is not null && (type.Equals("Exe", StringComparison.OrdinalIgnoreCase) ||
                                        type.Equals("WinExe", StringComparison.OrdinalIgnoreCase)) ? "Exe" : "Library";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return "Library";
        }
    }

    // What the project file says in <TargetFrameworkVersion>, in lower case: "v4.8".
    internal static string? FrameworkVersion(string projectPath)
    {
        if (!Path.GetExtension(projectPath).EndsWith("proj", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            return System.Xml.Linq.XDocument.Load(projectPath).Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "TargetFrameworkVersion")
                ?.Value.Trim().ToLowerInvariant();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return null;
        }
    }

    // msbuild as the command line finds it, or else that of the newest Visual Studio.
    private static async Task<string> FindMsBuildAsync(CancellationToken token)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(directory, "MSBuild.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException) { }
        }

        var installer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (File.Exists(installer))
        {
            var start = new ProcessStartInfo(installer)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            foreach (var argument in new[] { "-latest", "-products", "*", "-requires", "Microsoft.Component.MSBuild",
                         "-utf8", "-find", @"MSBuild\**\Bin\MSBuild.exe" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is not null)
            {
                var output = await process.StandardOutput.ReadToEndAsync(token);
                await process.WaitForExitAsync(token);
                if (output.Split([(char)13, (char)10], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(File.Exists) is { } found)
                    return found;
            }
        }
        throw new FileNotFoundException(
            "msbuild를 찾을 수 없습니다. 이 .NET Framework 프로젝트를 빌드하려면 Visual Studio 또는 Build Tools의 MSBuild가 필요합니다.");
    }
}
