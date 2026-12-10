using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;

namespace MyIDE;

// The newest release on GitHub: looked for once after the window opens and then once a day, named in
// the title bar when it is newer than this program, and installed by "도움말 → 최신 버전 업데이트".
public partial class MainWindow
{
    private const string UpdateRepository = "stjeong/MyIDE";

    private sealed record Release(Version Version, string Name, string? ZipUrl, string Page);

    // The release that is newer than this program, once one was found.
    private static Release? newerRelease;
    private DispatcherTimer? updateTimer;
    private bool updating;

    private void StartUpdateChecks()
    {
        updateTimer = new DispatcherTimer { Interval = TimeSpan.FromDays(1) };
        updateTimer.Tick += async (_, _) => await CheckForUpdateAsync();
        updateTimer.Start();
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, async () => await CheckForUpdateAsync());
    }

    // Null when GitHub cannot be asked or has no release; quietly, as this also runs unasked.
    private static async Task<Release?> LatestReleaseAsync()
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MyIDE");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            using var document = JsonDocument.Parse(
                await client.GetStringAsync($"https://api.github.com/repos/{UpdateRepository}/releases/latest"));
            var root = document.RootElement;
            var tag = root.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version))
                return null;
            string? zip = null;
            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() is { } name &&
                    name.EndsWith("win-x64.zip", StringComparison.OrdinalIgnoreCase))
                    zip = asset.GetProperty("browser_download_url").GetString();
            }
            return new Release(version, tag.TrimStart('v', 'V'), zip,
                root.TryGetProperty("html_url", out var page) ? page.GetString() ?? "" : "");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException
                                          or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<Release?> CheckForUpdateAsync()
    {
        var release = await LatestReleaseAsync();
        if (closing || release is null || !Version.TryParse(AppVersion, out var current) || release.Version <= current)
            return release;

        // The title keeps what follows the name of the program: the solution that is open.
        var before = AppTitle;
        newerRelease = release;
        if (Title.StartsWith(before, StringComparison.Ordinal))
            Title = AppTitle + Title[before.Length..];
        return release;
    }

    private async void UpdateToLatest(object sender, RoutedEventArgs e)
    {
        if (updating)
            return;
        updating = true;
        try
        {
            Status.Text = "최신 버전 확인 중…";
            var release = await CheckForUpdateAsync();
            if (closing)
                return;
            if (release is null)
            {
                Status.Text = "최신 버전을 확인할 수 없습니다.";
                MessageBox.Show(this, $"GitHub({UpdateRepository})에서 릴리스를 확인할 수 없습니다.", "MyIDE",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!Version.TryParse(AppVersion, out var current) || release.Version <= current)
            {
                Status.Text = "최신 버전입니다.";
                MessageBox.Show(this, $"현재 버전 {AppVersion}이 최신입니다.", "MyIDE", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var folder = AppContext.BaseDirectory.TrimEnd('\\');
            // A package of the system cannot be written over, and a release may lack the zip.
            if (release.ZipUrl is null || folder.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
            {
                if (ThemedQuestion.Ask(this, "최신 버전 업데이트", $"새 버전 {release.Name}이 있습니다. 릴리스 페이지를 열까요?",
                        "이 설치는 자동으로 바꿀 수 없어, 페이지에서 직접 받아 설치해야 합니다.") == true && release.Page.Length > 0)
                    Process.Start(new ProcessStartInfo(release.Page) { UseShellExecute = true });
                return;
            }
            if (ThemedQuestion.Ask(this, "최신 버전 업데이트", $"새 버전 {release.Name}을 내려받아 설치할까요? (현재 {AppVersion})",
                    $"MyIDE를 닫고 {folder}의 파일을 바꾼 뒤 다시 실행합니다. 같은 위치에서 실행한 다른 MyIDE 창도 닫아야 파일이 바뀝니다.") != true)
                return;

            var work = Path.Combine(Path.GetTempPath(), "MyIDE-update-" + Guid.NewGuid().ToString("N"));
            var files = Path.Combine(work, "files");
            Directory.CreateDirectory(files);
            var archive = Path.Combine(work, "MyIDE.zip");
            using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("MyIDE");
                using var response = await client.GetAsync(release.ZipUrl, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength;
                await using var source = await response.Content.ReadAsStreamAsync();
                await using var target = File.Create(archive);
                var buffer = new byte[1 << 16];
                long done = 0;
                var shown = -1L;
                int read;
                while ((read = await source.ReadAsync(buffer)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read));
                    done += read;
                    if (closing)
                        return;
                    if (done >> 20 != shown)
                    {
                        shown = done >> 20;
                        Status.Text = total is > 0
                            ? $"{release.Name} 내려받는 중… {done * 100 / total.Value}%"
                            : $"{release.Name} 내려받는 중… {shown} MB";
                    }
                }
            }
            Status.Text = "압축 푸는 중…";
            await Task.Run(() => ZipFile.ExtractToDirectory(archive, files));
            File.Delete(archive);
            if (!File.Exists(Path.Combine(files, "MyIDE.exe")))
                throw new InvalidDataException("내려받은 파일에 MyIDE.exe가 없습니다.");

            // Waits for this program to end, copies the files over it and starts it again.
            var script = Path.Combine(work, "update.cmd");
            File.WriteAllText(script, string.Join("\r\n",
                "@echo off",
                "chcp 65001 >nul",
                // By their full paths: another find.exe or ping.exe may come first on the PATH.
                ":wait",
                $"%SystemRoot%\\System32\\tasklist.exe /FI \"PID eq {Environment.ProcessId}\" 2>nul | %SystemRoot%\\System32\\find.exe \" {Environment.ProcessId} \" >nul",
                "if errorlevel 1 goto ready",
                "%SystemRoot%\\System32\\ping.exe -n 2 127.0.0.1 >nul",
                "goto wait",
                ":ready",
                $"%SystemRoot%\\System32\\robocopy.exe \"{files}\" \"{folder}\" /E /R:60 /W:1 /NFL /NDL /NJH /NJS /NP >nul",
                $"start \"\" \"{Path.Combine(folder, "MyIDE.exe")}\"",
                $"cd /d \"{Path.GetTempPath().TrimEnd('\\')}\"",
                $"rmdir /s /q \"{files}\"",
                "(goto) 2>nul & rmdir /s /q \"%~dp0\"",
                ""), new UTF8Encoding(false));

            var closed = false;
            void Launch(object? _, EventArgs __)
            {
                closed = true;
                Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = work
                });
            }
            Closed += Launch;
            Status.Text = "업데이트를 설치하려고 닫는 중…";
            Close();
            if (!closed)
            {
                // Closing was called off, as by a file left unsaved.
                Closed -= Launch;
                Status.Text = "업데이트를 취소했습니다.";
                try { Directory.Delete(work, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException
                                          or UnauthorizedAccessException or InvalidDataException
                                          or System.ComponentModel.Win32Exception)
        {
            if (!closing)
            {
                Status.Text = "업데이트 실패";
                MessageBox.Show(this, error.Message, "MyIDE", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        finally
        {
            updating = false;
        }
    }
}
