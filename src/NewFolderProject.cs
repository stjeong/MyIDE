using System.Diagnostics;
using System.IO;

namespace MyIDE;

// A new project of a language that has no solution: a folder with a first program in it, opened as a
// folder project.
internal static class NewFolderProject
{
    // Gives the folder made. Run and Debug work at once: a run configuration for the program is saved.
    public static async Task<string> CreateAsync(FolderProjectType type, string name, string directory)
    {
        name = name.Trim();
        if (name.Length == 0 || name is "." or ".." || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("유효한 프로젝트 이름을 입력하세요.");
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("프로젝트 폴더의 전체 경로를 입력하세요.");
        directory = Path.GetFullPath(directory);
        if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
            throw new IOException("새 폴더나 비어 있는 폴더를 선택하세요.");
        Directory.CreateDirectory(directory);

        string script;
        if (type == FolderProjectType.Go)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "main.go"),
                "package main\n\nimport \"fmt\"\n\nfunc main() {\n\tfmt.Println(\"Hello, World!\")\n}\n");
            await WriteModuleAsync(directory, ModuleOf(name));
            // The directory of go.mod, relative to the project.
            script = ".";
        }
        else
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "main.py"),
                "def main():\n    print(\"Hello, World!\")\n\n\nif __name__ == \"__main__\":\n    main()\n");
            script = "main.py";
        }
        new RunConfigurations([new RunConfiguration { Name = name, Script = script }], name).Save(directory);
        return directory;
    }

    // What a module path can hold: "my-app" for "My App".
    private static string ModuleOf(string name)
    {
        var module = new string([.. name.ToLowerInvariant()
            .Select(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_' or '.' ? letter : '-')]).Trim('-', '.');
        return module.Length == 0 ? "app" : module;
    }

    // "go mod init" writes the version of the Go that is installed; without Go, a go.mod that any version takes.
    private static async Task WriteModuleAsync(string directory, string module)
    {
        var file = Path.Combine(directory, "go.mod");
        if (RunConfigurationsWindow.FindInterpreters(go: true).FirstOrDefault() is { } go)
        {
            try
            {
                var start = new ProcessStartInfo(go)
                {
                    WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true
                };
                start.ArgumentList.Add("mod");
                start.ArgumentList.Add("init");
                start.ArgumentList.Add(module);
                using var process = Process.Start(start);
                if (process is not null)
                {
                    var output = process.StandardOutput.ReadToEndAsync();
                    var errors = process.StandardError.ReadToEndAsync();
                    await process.WaitForExitAsync();
                    await Task.WhenAll(output, errors);
                    if (process.ExitCode == 0 && File.Exists(file))
                        return;
                }
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                Trace.TraceWarning("Could not run go mod init: {0}", error.Message);
            }
        }
        await File.WriteAllTextAsync(file, $"module {module}\n\ngo 1.21\n");
    }
}
