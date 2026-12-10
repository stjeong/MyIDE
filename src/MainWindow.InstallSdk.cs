using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;

namespace MyIDE;

public partial class MainWindow
{
    private bool installingSdk;

    // Downloads the installer of the .NET SDK of the version from Microsoft and runs it; the
    // installer shows its own window and asks for the rights it needs.
    private async Task InstallSdkAsync(string version)
    {
        if (installingSdk)
            return;
        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64", Architecture.X86 => "x86", _ => "x64"
        };
        var name = $"dotnet-sdk-{version}-win-{architecture}.exe";
        var address = $"https://builds.dotnet.microsoft.com/dotnet/Sdk/{version}/{name}";
        if (ThemedQuestion.Ask(this, ".NET SDK 설치", $".NET SDK {version}을 내려받아 설치할까요?",
                $"받는 곳: {address}\n내려받은 뒤 Microsoft의 설치 프로그램이 실행됩니다.") != true)
            return;

        installingSdk = true;
        var folder = Path.Combine(Path.GetTempPath(), "MyIDE-sdk-" + Guid.NewGuid().ToString("N"));
        var installer = Path.Combine(folder, name);
        try
        {
            Directory.CreateDirectory(folder);
            Status.Text = $".NET SDK {version} 내려받는 중…";
            using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("MyIDE");
                using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                    throw new InvalidDataException($".NET SDK {version}의 설치 프로그램을 찾을 수 없습니다.\n{address}");
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength;
                await using var source = await response.Content.ReadAsStreamAsync();
                await using var target = File.Create(installer);
                var buffer = new byte[1 << 16];
                long done = 0, shown = -1;
                int read;
                while ((read = await source.ReadAsync(buffer)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read));
                    done += read;
                    if (closing)
                        return;
                    if (done >> 21 != shown)
                    {
                        shown = done >> 21;
                        Status.Text = total is > 0
                            ? $".NET SDK {version} 내려받는 중… {done * 100 / total.Value}%"
                            : $".NET SDK {version} 내려받는 중… {done >> 20} MB";
                    }
                }
            }

            Status.Text = $".NET SDK {version} 설치 프로그램 실행 중…";
            using var process = Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true })
                ?? throw new InvalidOperationException("설치 프로그램을 시작하지 못했습니다.");
            await process.WaitForExitAsync();
            if (closing)
                return;
            // 3010: installed, and Windows wants a restart.
            Status.Text = process.ExitCode is 0 or 3010
                ? $".NET SDK {version}을 설치했습니다. 솔루션을 다시 열면 프로젝트를 읽습니다."
                : $".NET SDK {version} 설치가 끝나지 않았습니다. (종료 코드 {process.ExitCode})";
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException
                                          or UnauthorizedAccessException or InvalidDataException or Win32Exception
                                          or InvalidOperationException)
        {
            if (!closing)
            {
                Status.Text = $".NET SDK {version}을 설치하지 못했습니다.";
                MessageBox.Show(this, error.Message, ".NET SDK 설치", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            installingSdk = false;
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
