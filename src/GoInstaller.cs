using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace MyIDE;

// Go for those who have none: the newest stable version from go.dev, unpacked as "go" in a directory
// the user chooses. Nothing is installed for the system and the PATH is left as it is; where it was
// put is remembered, so that it can be offered as the Go of a configuration.
internal static class GoInstaller
{
    private const string Site = "https://go.dev/dl/";

    // The go.exe files that were installed from here, the last one first.
    private static string ListPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyIDE", "go-installs.json");

    // Where Go goes in a directory, and its go.exe there.
    public static string TargetIn(string directory) => Path.Combine(directory, "go");

    public static string ExecutableIn(string directory) => Path.Combine(TargetIn(directory), "bin", "go.exe");

    // go.exe of what was installed from here and is still there, the last installed first.
    public static List<string> Installed()
    {
        try
        {
            return File.Exists(ListPath)
                ? (JsonSerializer.Deserialize<List<string>>(File.ReadAllText(ListPath)) ?? []).Where(File.Exists).ToList()
                : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private static void Remember(string executable)
    {
        try
        {
            var all = Installed().Where(file => !StringComparer.OrdinalIgnoreCase.Equals(file, executable)).Prepend(executable);
            Directory.CreateDirectory(Path.GetDirectoryName(ListPath)!);
            File.WriteAllText(ListPath, JsonSerializer.Serialize(all.ToList()));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not remember where Go was installed: {0}", error.Message);
        }
    }

    // Downloads the newest stable Go and unpacks it as "go" in the directory, in place of what is
    // there under that name; the path of its go.exe.
    public static async Task<string> InstallLatestAsync(string directory, IProgress<string> progress, CancellationToken token)
    {
        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X86 => "386",
            _ => "amd64"
        };
        using var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MyIDE");

        progress.Report("최신 버전을 확인하는 중…");
        string version, name, hash;
        long size;
        using (var releases = JsonDocument.Parse(await client.GetStringAsync(Site + "?mode=json", token)))
        {
            var release = releases.RootElement.EnumerateArray()
                .FirstOrDefault(item => item.TryGetProperty("stable", out var stable) && stable.GetBoolean());
            if (release.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("go.dev에서 안정 버전을 찾지 못했습니다.");
            version = release.GetProperty("version").GetString()!;
            var file = release.GetProperty("files").EnumerateArray().FirstOrDefault(item =>
                item.GetProperty("os").GetString() == "windows" && item.GetProperty("arch").GetString() == architecture &&
                item.GetProperty("kind").GetString() == "archive" &&
                item.GetProperty("filename").GetString()!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
            if (file.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{version}: windows-{architecture}용 파일이 없습니다.");
            name = file.GetProperty("filename").GetString()!;
            hash = file.GetProperty("sha256").GetString()!;
            size = file.GetProperty("size").GetInt64();
        }
        // The names come from the site: nothing but a plain name is taken as one.
        if (version.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name != Path.GetFileName(name))
            throw new InvalidDataException("go.dev가 알려 준 파일 이름을 쓸 수 없습니다.");

        var target = TargetIn(directory);
        var executable = ExecutableIn(directory);
        Directory.CreateDirectory(directory);
        var archive = Path.Combine(directory, $"{name}.{Guid.NewGuid():N}.tmp");
        var unpacked = target + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var response = await client.GetAsync(Site + name, HttpCompletionOption.ResponseHeadersRead, token))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(token);
                await using var file = File.Create(archive);
                using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1 << 16];
                long done = 0;
                var shown = -1L;
                int read;
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), token);
                    digest.AppendData(buffer, 0, read);
                    done += read;
                    if (done >> 20 != shown)
                    {
                        shown = done >> 20;
                        progress.Report($"{version} 다운로드 중… {shown} / {Math.Max(size >> 20, 1)} MB");
                    }
                }
                if (!Convert.ToHexString(digest.GetHashAndReset()).Equals(hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("다운로드한 파일의 SHA-256이 go.dev의 값과 다릅니다.");
            }

            progress.Report($"{version} 압축을 푸는 중…");
            await Task.Run(() => ZipFile.ExtractToDirectory(archive, unpacked), token);
            if (!File.Exists(Path.Combine(unpacked, "go", "bin", "go.exe")))
                throw new InvalidDataException("압축 파일에 go\\bin\\go.exe가 없습니다.");
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
            // The archive holds the one directory "go".
            Directory.Move(Path.Combine(unpacked, "go"), target);
            Remember(executable);
            return executable;
        }
        finally
        {
            try
            {
                File.Delete(archive);
                if (Directory.Exists(unpacked))
                    Directory.Delete(unpacked, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
