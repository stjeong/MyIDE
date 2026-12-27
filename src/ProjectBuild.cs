using System.Diagnostics;
using System.IO;
using System.Text;

namespace MyIDE;

// Restore: the NuGet packages of a solution, without building it.
internal enum ProjectAction { Build, Rebuild, Clean, Publish, Restore }

internal static class ProjectBuild
{
    // What a "Developer Command Prompt" of a Visual Studio sets for the tools of that one version.
    private static readonly string[] DeveloperPrompt =
    [
        "VisualStudioVersion", "VSINSTALLDIR", "VCINSTALLDIR", "VCIDEInstallDir", "VCToolsInstallDir", "VCToolsRedistDir",
        "VCToolsVersion", "DevEnvDir", "Platform", "INCLUDE", "LIB", "LIBPATH", "EXTERNAL_INCLUDE", "WindowsSdkDir",
        "WindowsSdkBinPath", "WindowsSdkVerBinPath", "WindowsLibPath", "WindowsSDKLibVersion", "WindowsSDKVersion",
        "UCRTVersion", "UniversalCRTSdkDir", "ExtensionSdkDir", "MSBuildExtensionsPath", "MSBuildSDKsPath", "MSBUILD_EXE_PATH"
    ];

    // Started from such a prompt, this program has those variables and would hand them on. The
    // MSBuild of another Visual Studio then looks for its targets under the wrong version: with
    // VisualStudioVersion=17.0 that of Visual Studio 18 finds no NuGet targets, and a project with
    // package references is compiled without them (CS0246). So a build tool is started without them.
    internal static void LeaveDeveloperPrompt(ProcessStartInfo start)
    {
        if (!start.Environment.ContainsKey("VSCMD_VER") && !start.Environment.ContainsKey("VisualStudioVersion"))
            return;
        foreach (var name in start.Environment.Keys.Where(name => name.StartsWith("VSCMD_", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);
        foreach (var name in DeveloperPrompt)
            start.Environment.Remove(name);
    }

    // Whether a build may hand its work to the MSBuild server of the .NET SDK. Projects built side by
    // side each look for the one server, and those that do not reach it in time warn of it.
    internal static bool UseMsBuildServer { get; set; }

    // How much a build writes, from the least: what -verbosity of MSBuild takes.
    internal static readonly string[] Verbosities = ["Quiet", "Minimal", "Normal", "Detailed", "Diagnostic"];

    // The one of the settings; a name that is none of them counts as Minimal.
    internal static string Verbosity
    {
        get => verbosity;
        set => verbosity = Verbosities.FirstOrDefault(name => name.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? "Minimal";
    }
    private static volatile string verbosity = "Minimal";

    internal static async Task<int> RunAsync(ProjectAction action, string projectPath, string solutionPath,
        BuildConfiguration? configuration, Action<string> log, CancellationToken token)
    {
        if (NativeProject.Is(projectPath))
            return await RunActionsAsync(action, projectPath, solutionPath, configuration, useMsBuild: true, null, log, token);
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
        // A C++ project, or a solution that has one, is built by the MSBuild of a Visual Studio with
        // the C++ tools: the one of the .NET SDK does not have them.
        var isSolution = Path.GetExtension(inputPath).Equals(".sln", StringComparison.OrdinalIgnoreCase);
        var native = NativeProject.Is(inputPath) || isSolution && NativeProject.SolutionHasNative(inputPath);
        var legacy = native || framework is "v2.0" or "v3.5" or "v4.0" or "v4.8";
        // Before 4.0 there are no packages to restore, and an old MSBuild does not know the switch.
        // Nor has a solution of C++ projects alone: the step would only take time.
        var restores = framework is not ("v2.0" or "v3.5") && !NativeProject.Is(inputPath) &&
            !(isSolution && native && NativeProject.SolutionRestoresNothing(inputPath));
        var program = legacy ? "msbuild" : "dotnet";
        if (legacy)
            useMsBuild = true;
        var msbuild = !legacy ? "dotnet" : native
            ? await NativeProject.FindMsBuildAsync(NativeProject.Is(inputPath) ? NativeProject.Toolset(inputPath) : null, token)
            : await FindMsBuildAsync(token);
        var start = new ProcessStartInfo(msbuild)
        {
            WorkingDirectory = Path.GetDirectoryName(inputPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        LeaveDeveloperPrompt(start);
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        if (!UseMsBuildServer)
            start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        var solutionDirectory = Path.GetDirectoryName(solutionPath)!.TrimEnd('\\', '/') + "\\";
        var command = useMsBuild ? "msbuild" : action.ToString().ToLowerInvariant();
        if (!legacy)
            start.ArgumentList.Add(command);
        start.ArgumentList.Add(inputPath);
        var targetArgument = useMsBuild ? $" -target:{target ?? action.ToString()}" : "";
        if (native)
        {
            start.ArgumentList.Add("-nologo");
            start.ArgumentList.Add("-m");
        }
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
        start.ArgumentList.Add($"-verbosity:{Verbosity.ToLowerInvariant()}");
        foreach (var argument in extra ?? [])
            start.ArgumentList.Add(argument);
        // MSB9008, "the referenced project does not exist", is only a warning to MSBuild: the build
        // then goes on without the project and fails later, or not at all. Here it is an error.
        // The MSBuild of .NET Framework 2.0 and 3.5 does not know the switch, nor does a C++ project need it.
        if (!NativeProject.Is(inputPath) && framework is not ("v2.0" or "v3.5"))
            start.ArgumentList.Add("-warnaserror:MSB9008");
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
        var output = ReadLinesAsync(process.StandardOutput.BaseStream, log, token);
        var errors = ReadLinesAsync(process.StandardError.BaseStream, log, token);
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
    }

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);

    // The lines a build writes, each in what it is written in: an MSBuild of these years writes
    // UTF-8 when its output is not a console, an older one and the tools some targets run write in
    // the code page of the console. A line that is no UTF-8 is read as of that code page.
    internal static async Task ReadLinesAsync(Stream stream, Action<string> log, CancellationToken token)
    {
        var console = NativeProject.ConsoleEncoding;
        var line = new MemoryStream();
        var buffer = new byte[8192];
        var first = true;
        int read;
        while ((read = await stream.ReadAsync(buffer, token)) > 0)
        {
            for (var index = 0; index < read; index++)
            {
                if (buffer[index] == (byte)'\n')
                    Flush();
                else
                    line.WriteByte(buffer[index]);
            }
        }
        if (line.Length > 0)
            Flush();

        void Flush()
        {
            var bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
            if (first && bytes.StartsWith(Encoding.UTF8.Preamble))
                bytes = bytes[3..];
            first = false;
            if (bytes.Length > 0 && bytes[^1] == (byte)'\r')
                bytes = bytes[..^1];
            string text;
            try
            {
                text = StrictUtf8.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                text = console.GetString(bytes);
            }
            line.SetLength(0);
            log(text);
        }
    }

    // A program without a console: <OutputType> is WinExe.
    internal static bool IsWindowsProgram(string projectPath)
    {
        if (NativeProject.Is(projectPath))
            return NativeProject.IsWindowsProgram(projectPath);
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
        if (NativeProject.Is(projectPath))
            return NativeProject.OutputKind(projectPath);
        try
        {
            var document = System.Xml.Linq.XDocument.Load(projectPath);
            var type = document.Descendants()
                .FirstOrDefault(element => element.Name.LocalName == "OutputType")?.Value.Trim();
            // An ASP.NET Core or worker project is a program without saying so.
            if (type is null && IsWebSdk(document))
                return "Exe";
            return type is not null && (type.Equals("Exe", StringComparison.OrdinalIgnoreCase) ||
                                        type.Equals("WinExe", StringComparison.OrdinalIgnoreCase)) ? "Exe" : "Library";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return "Library";
        }
    }

    // Whether the project is an ASP.NET Core one (Microsoft.NET.Sdk.Web) that is a program.
    internal static bool IsWebProject(string projectPath)
    {
        try
        {
            return !NativeProject.Is(projectPath) && System.Xml.Linq.XDocument.Load(projectPath) is var document &&
                   IsWebSdk(document, webOnly: true) && OutputKind(projectPath) == "Exe";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return false;
        }
    }

    private static bool IsWebSdk(System.Xml.Linq.XDocument document, bool webOnly = false)
    {
        var sdks = new[] { document.Root?.Attribute("Sdk")?.Value }
            .Concat(document.Descendants().Where(element => element.Name.LocalName is "Sdk" or "Import")
                .Select(element => element.Attribute(element.Name.LocalName == "Sdk" ? "Name" : "Sdk")?.Value))
            .OfType<string>().SelectMany(value => value.Split(';')).Select(value => value.Split('/')[0].Trim());
        return sdks.Any(sdk => sdk.Equals("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase) ||
                               !webOnly && sdk.Equals("Microsoft.NET.Sdk.Worker", StringComparison.OrdinalIgnoreCase));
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
