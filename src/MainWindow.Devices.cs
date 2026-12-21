using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;

namespace MyIDE;

// An Android emulator that exists on this computer, or a device that adb sees.
// Id: the name of the emulator (AVD), or the serial number of the device. A device connected by
// wireless debugging has "adb-SERIAL-xxxx._adb-tls-connect._tcp" or "address:port" for a serial.
// "pair:address:port" is no device yet but one that waits to be paired, and "pair:" the item
// that asks for the address of one.
internal sealed record AndroidDevice(bool IsEmulator, string Id, string Name, string State)
{
    public const string Pairing = "pair:";

    public bool IsPairing => Id.StartsWith(Pairing, StringComparison.Ordinal);

    public bool IsWireless => !IsEmulator && !IsPairing &&
        (Id.Contains("._adb", StringComparison.Ordinal) || Regex.IsMatch(Id, @"^[\w.\-\[\]:]+:\d+$"));

    // "R58M1234" of "adb-R58M1234-AbCdEf._adb-tls-connect._tcp"; else the serial as it is.
    private string ShortId => Regex.Match(Id, @"^adb-(.+)-[^-]+\._adb") is { Success: true } match ? match.Groups[1].Value : Id;

    public string Display => Id.Length == 0 || IsPairing ? Name
        : IsWireless ? $"{Name} · 무선 기기 {ShortId}" + State switch
        {
            "device" => "", "unauthorized" => " (디버깅 승인 필요)", "offline" => " (오프라인)", var other => $" ({other})"
        }
        : IsEmulator ? $"{Name} · 에뮬레이터{(State == "running" ? " (실행 중)" : "")}"
        : $"{Name} · 기기 {Id}" + State switch
        {
            "device" => "", "unauthorized" => " (USB 디버깅 승인 필요)", "offline" => " (오프라인)", var other => $" ({other})"
        };
}

// The "Device" list of the toolbar, shown while the startup project is a .NET MAUI one
// (<UseMaui>true</UseMaui> in its project file): the Android emulators and the connected devices.
public partial class MainWindow
{
    private bool refreshingDevices;

    private async void RefreshDevices(object? sender, EventArgs e) => await RefreshDevicesAsync();

    private async Task RefreshDevicesAsync()
    {
        var path = activeSolution is null ? null : StartupNode()?.SourceProject?.Path;
        var maui = false;
        try
        {
            maui = path is not null && File.Exists(path) &&
                   Regex.IsMatch(File.ReadAllText(path), @"<UseMaui>\s*true\s*</UseMaui>", RegexOptions.IgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        DeviceLabel.Visibility = DevicePicker.Visibility = maui ? Visibility.Visible : Visibility.Collapsed;
        if (!maui)
        {
            DevicePicker.ItemsSource = null;
            return;
        }
        if (refreshingDevices)
            return;
        refreshingDevices = true;
        try
        {
            var devices = await Task.Run(ListAndroidDevices);
            if (closing)
                return;
            var chosen = (DevicePicker.SelectedItem as AndroidDevice)?.Id;
            if (devices.Count == 0)
                devices.Add(new AndroidDevice(false, "", "(에뮬레이터와 기기가 없습니다)", ""));
            // Always there: how a device that is not found by itself is paired and connected.
            devices.Add(new AndroidDevice(false, AndroidDevice.Pairing, "무선 디버깅 기기 연결…", ""));
            DevicePicker.ItemsSource = devices;
            // The one chosen before; else a device that is connected, before an emulator.
            DevicePicker.SelectedItem = devices.FirstOrDefault(device => device.Id == chosen && chosen is { Length: > 0 } && !device.IsPairing)
                ?? devices.FirstOrDefault(device => !device.IsEmulator && !device.IsPairing) ?? devices[0];
        }
        finally
        {
            refreshingDevices = false;
        }
    }

    // Ctrl+F5 and F5 of a .NET MAUI startup project: starts the emulator if it is not running,
    // then builds the project for Android, installs it on the device and starts it there, which is
    // the Run target of the project. F5 has the program wait for a debugger and attaches the one
    // for the Mono runtime to it, which is what .NET 8 to 10 run on there; from .NET 11 on it is
    // CoreCLR, which that debugger cannot talk to, and the program is started without one.
    // With install the program is only built and installed there ("Publish" of the project), not started.
    // true when dotnet ended without an error.
    private async Task<bool> RunOnAndroidAsync(string name, string projectPath, AndroidDevice device, bool debug, bool install = false)
    {
        if (projectOperation is not null || debugger is not null || !SaveAllEditors())
            return false;
        var attach = false;
        var succeeded = false;
        var target = install ? "Install" : "Run";
        string? framework = null;
        try
        {
            if (Regex.Match(File.ReadAllText(projectPath), @"net\d+\.\d+-android[\d.]*") is { Success: true } match)
                framework = match.Value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        if (framework is null || AndroidSdkDirectory() is not { } sdk)
        {
            Status.Text = framework is null ? $"{name} · 프로젝트에 Android 대상(net*-android)이 없습니다."
                : $"{name} · Android SDK(adb)를 찾을 수 없습니다.";
            return false;
        }
        var adb = Path.Combine(sdk, "platform-tools", "adb.exe");
        var configuration = (ConfigurationPicker.SelectedItem as SolutionConfiguration)?.Name ?? "Debug";

        using var operation = new CancellationTokenSource();
        projectOperation = operation;
        var token = operation.Token;
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        BuildOutput.Clear();
        ResetProblems();
        BuildOutputTab.Content = "빌드 출력 ⌛";
        ShowBuildOutput();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_, _) => Drain();
        timer.Start();
        lines.Enqueue($"------ {(install ? "Publish" : debug ? "Debug" : "Run")}: {name} → {device.Display} · {DateTime.Now:HH:mm:ss} ------");
        // "net10.0-android": the version of .NET the program is built for.
        var mono = int.TryParse(Regex.Match(framework, @"^net(\d+)").Groups[1].Value, out var version) && version <= 10;
        if (debug && !mono)
            lines.Enqueue($"{framework}은 CoreCLR에서 실행되어 디버거를 붙일 수 없습니다(.NET 10 이하의 Mono만 지원). 디버거 없이 시작합니다.");
        try
        {
            var serial = device.Id;
            if (device.IsEmulator)
            {
                Status.Text = $"{name} · 에뮬레이터 확인 중…";
                var found = await Task.Run(() => SerialOfEmulator(adb, device.Id), token);
                if (found is null)
                {
                    var emulator = Path.Combine(sdk, "emulator", "emulator.exe");
                    if (!File.Exists(emulator))
                        throw new FileNotFoundException($"에뮬레이터 프로그램이 없습니다: {emulator}");
                    lines.Enqueue($"> \"{emulator}\" -avd {device.Id}");
                    Status.Text = $"{name} · 에뮬레이터 시작 중… ({device.Name})";
                    using var started = Process.Start(new ProcessStartInfo(emulator)
                    {
                        ArgumentList = { "-avd", device.Id }, UseShellExecute = false, CreateNoWindow = true,
                        WorkingDirectory = Path.GetDirectoryName(emulator)!
                    });
                    // It appears to adb after a while, and is of use once Android has started in it.
                    for (var waited = 0; found is null; waited += 2)
                    {
                        if (waited > 300)
                            throw new TimeoutException("에뮬레이터가 5분 안에 준비되지 않았습니다.");
                        await Task.Delay(2000, token);
                        found = await Task.Run(() => SerialOfEmulator(adb, device.Id), token);
                    }
                }
                serial = found;
                for (var waited = 0; ; waited += 2)
                {
                    var booted = await Task.Run(() => RunTool(adb, "-s", serial, "shell", "getprop", "sys.boot_completed"), token);
                    if (booted.FirstOrDefault()?.Trim() == "1")
                        break;
                    if (waited > 300)
                        throw new TimeoutException("에뮬레이터의 Android가 5분 안에 시작되지 않았습니다.");
                    Status.Text = $"{name} · 에뮬레이터 부팅을 기다리는 중… ({serial})";
                    await Task.Delay(2000, token);
                }
            }

            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = Path.GetDirectoryName(projectPath)!, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8
            };
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            if (!ProjectBuild.UseMsBuildServer)
                start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
            foreach (var word in new[] { "build", projectPath, $"-t:{target}", "-f", framework, "-c", configuration, $"-p:AdbTarget=-s {serial}" })
                start.ArgumentList.Add(word);
            // The program then waits for a debugger on its port, which adb forwards from this computer.
            if (debug && mono)
                start.ArgumentList.Add("-p:AndroidAttachDebugger=true");
            lines.Enqueue($"> dotnet build \"{projectPath}\" -t:{target} -f {framework} -c {configuration} \"-p:AdbTarget=-s {serial}\"" +
                          (debug && mono ? " -p:AndroidAttachDebugger=true" : ""));
            Status.Text = $"{name} · 빌드해서 {device.Name}에 설치하는 중…";
            var result = await Task.Run(async () =>
            {
                using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet을 실행할 수 없습니다.");
                var output = ReadAsync(process.StandardOutput);
                var errors = ReadAsync(process.StandardError);
                try
                {
                    await process.WaitForExitAsync(token);
                    await Task.WhenAll(output, errors);
                    return process.ExitCode;
                }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited)
                    {
                        try { process.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException) when (process.HasExited) { }
                    }
                    throw;
                }

                async Task ReadAsync(StreamReader reader)
                {
                    while (await reader.ReadLineAsync(token) is { } line)
                        lines.Enqueue(line);
                }
            }, token);
            lines.Enqueue($"dotnet build -t:{target} · 종료 코드 {result}");
            attach = debug && mono && result == 0;
            succeeded = result == 0;
            if (!closing)
                Status.Text = install
                    ? result == 0 ? $"{name} · {device.Name}에 배포했습니다." : $"{name} · 기기에 배포 실패 (종료 코드 {result})"
                    : result == 0 ? $"{name} · {device.Name}에서 실행했습니다." : $"{name} · 기기에서 실행하지 못했습니다.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!closing)
                Status.Text = $"{name} · 취소했습니다.";
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException or TimeoutException)
        {
            lines.Enqueue(error.Message);
            if (!closing)
                Status.Text = install ? $"{name} · 기기에 배포 실패: {error.Message}" : $"{name} · 기기에서 실행하지 못했습니다.";
        }
        finally
        {
            timer.Stop();
            if (!closing)
            {
                Drain();
                BuildOutputTab.Content = "빌드 출력";
                if (problems.Any(problem => problem.IsError))
                {
                    ShowBottomPane(findResults: false);
                    ErrorListTab.IsChecked = true;
                }
            }
            projectOperation = null;
        }
        if (attach && !closing)
            StartAndroidDebug(name, Path.GetDirectoryName(projectPath)!);
        return succeeded;

        void Drain()
        {
            var text = new System.Text.StringBuilder();
            while (lines.TryDequeue(out var line))
            {
                text.AppendLine(line);
                NoteBuildLine(line);
            }
            if (text.Length == 0)
                return;
            BuildOutput.AppendText(text.ToString());
            BuildOutput.ScrollToEnd();
            ShowProblemSummary();
        }
    }

    // The port the Run target forwards to the debugger agent of the program (AndroidSdbTargetPort).
    private const int AndroidDebugPort = 10000;

    // Attaches the debugger of Mono programs, which is FxDebug with --mono, to the program that has
    // just been started on the device and waits for it.
    private void StartAndroidDebug(string name, string directory)
    {
        var tool = Path.Combine(AppContext.BaseDirectory, "fxdebug", "x64", "FxDebug.exe");
        if (!File.Exists(tool))
        {
            Status.Text = $"{name} · 디버거를 찾을 수 없습니다.";
            MessageBox.Show(this, $"디버거가 없습니다: {tool}", $"Debug - {name}", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        // The program of this session is the port; it has no arguments or directory of this computer.
        var session = DapDebugger.DotNet(AndroidDebugPort.ToString(), [], directory, new Dictionary<string, string>());
        session.Output += (text, _) =>
        {
            if (closing)
                return;
            BuildOutput.AppendText(text);
            BuildOutput.ScrollToEnd();
        };
        var start = new ProcessStartInfo(tool) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add($"--server={session.Port}");
        start.ArgumentList.Add("--mono");
        BuildOutput.AppendText($"------ Debug: {name} · {DateTime.Now:HH:mm:ss} ------{Environment.NewLine}" +
                               $"\"{tool}\" --server={session.Port} --mono · 포트 {AndroidDebugPort}{Environment.NewLine}");
        BuildOutput.ScrollToEnd();
        StartDebugging(new RunConfiguration { Name = name }, session, start);
    }

    // "emulator-5554" of the running emulator of the name; null when it is not running.
    private static string? SerialOfEmulator(string adb, string avd)
    {
        foreach (var line in RunTool(adb, "devices").Skip(1))
        {
            var serial = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (serial?.StartsWith("emulator-", StringComparison.Ordinal) == true &&
                string.Equals(RunTool(adb, "-s", serial, "emu", "avd", "name").FirstOrDefault()?.Trim(), avd, StringComparison.OrdinalIgnoreCase))
                return serial;
        }
        return null;
    }

    // The Android SDK: where the variables say, or where Visual Studio and Android Studio put it.
    private static string? AndroidSdkDirectory()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var candidates = new[]
        {
            Environment.GetEnvironmentVariable("ANDROID_HOME"), Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Android", "android-sdk"),
            Path.Combine(local, "Android", "Sdk"), Path.Combine(local, "Android", "android-sdk")
        };
        return candidates.FirstOrDefault(candidate =>
            candidate is { Length: > 0 } && File.Exists(Path.Combine(candidate, "platform-tools", "adb.exe")));
    }

    private static List<AndroidDevice> ListAndroidDevices()
    {
        var devices = new List<AndroidDevice>();
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var connected = new List<AndroidDevice>();
        var pairing = new List<AndroidDevice>();
        if (AndroidSdkDirectory() is { } sdk)
        {
            var adb = Path.Combine(sdk, "platform-tools", "adb.exe");
            // Wireless debugging: the devices of the network tell of themselves by mDNS. Those paired
            // with this computer before are connected, when adb has not done so by itself; those that
            // show a pairing code now are listed to be paired.
            var listed = RunTool(adb, "devices");
            foreach (var line in RunTool(adb, "mdns", "services"))
            {
                var words = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (words.Length < 3 || !words[2].Contains(':'))
                    continue;
                var kind = words[1].TrimEnd('.');
                if (kind == "_adb-tls-pairing._tcp")
                    pairing.Add(new AndroidDevice(false, AndroidDevice.Pairing + words[2], $"{words[2]} · 무선 디버깅 페어링…", ""));
                else if (kind is "_adb-tls-connect._tcp" or "_adb._tcp" &&
                         !listed.Any(device => device.StartsWith(words[0], StringComparison.Ordinal) || device.StartsWith(words[2], StringComparison.Ordinal)))
                    ConnectWireless(adb, words[2]);
            }
            // "serial  device product:… model:Pixel_7 device:…"; the first line is a heading.
            foreach (var line in RunTool(adb, "devices", "-l").Skip(1))
            {
                var words = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (words.Length < 2)
                    continue;
                if (words[0].StartsWith("emulator-", StringComparison.Ordinal))
                {
                    // Which of the emulators it is: its name, then "OK".
                    if (RunTool(adb, "-s", words[0], "emu", "avd", "name").FirstOrDefault() is { Length: > 0 } name)
                        running.Add(name.Trim());
                    continue;
                }
                var model = words.FirstOrDefault(word => word.StartsWith("model:", StringComparison.Ordinal))?[6..].Replace('_', ' ');
                connected.Add(new AndroidDevice(false, words[0], model ?? words[0], words[1]));
            }
        }

        // An emulator is a "name.ini" and a "name.avd" directory in the folder of the user's emulators.
        try
        {
            var home = Environment.GetEnvironmentVariable("ANDROID_AVD_HOME") is { Length: > 0 } given ? given
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".android", "avd");
            if (Directory.Exists(home))
            {
                foreach (var file in Directory.EnumerateFiles(home, "*.ini").Order(StringComparer.OrdinalIgnoreCase))
                {
                    var id = Path.GetFileNameWithoutExtension(file);
                    var name = id.Replace('_', ' ');
                    var config = Path.Combine(home, id + ".avd", "config.ini");
                    if (File.Exists(config))
                    {
                        var shown = File.ReadLines(config)
                            .Select(line => Regex.Match(line, @"^\s*avd\.ini\.displayname\s*=\s*(.+?)\s*$"))
                            .FirstOrDefault(match => match.Success);
                        if (shown is not null)
                            name = shown.Groups[1].Value;
                    }
                    devices.Add(new AndroidDevice(true, id, name, running.Contains(id) ? "running" : ""));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        // The devices in the hand first.
        devices.InsertRange(0, connected);
        devices.AddRange(pairing);
        return devices;
    }

    // The lines a tool writes; none when it cannot be run or does not end in a few seconds.
    private static List<string> RunTool(string file, params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(file)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null)
                return [];
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(8000))
            {
                try { process.Kill(true); }
                catch (InvalidOperationException) { }
                return [];
            }
            return output.Result.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).ToList();
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or AggregateException)
        {
            return [];
        }
    }

    // The addresses that did not answer, and when: one that is gone is not tried at every look.
    private static readonly Dictionary<string, DateTime> WirelessFailures = new(StringComparer.OrdinalIgnoreCase);

    // "adb connect address:port": what adb answered when it did not connect, else null.
    private static string? ConnectWireless(string adb, string address, bool again = false)
    {
        lock (WirelessFailures)
        {
            if (!again && WirelessFailures.TryGetValue(address, out var failed) && DateTime.UtcNow - failed < TimeSpan.FromSeconds(30))
                return "";
        }
        var answer = string.Join(" ", RunTool(adb, "connect", address));
        var done = answer.Contains("connected to", StringComparison.OrdinalIgnoreCase);
        lock (WirelessFailures)
        {
            if (done)
                WirelessFailures.Remove(address);
            else
                WirelessFailures[address] = DateTime.UtcNow;
        }
        return done ? null : answer.Length > 0 ? answer : "adb가 응답하지 않았습니다.";
    }

    // "무선 디버깅 기기 연결…" or a device that waits to be paired was chosen in the list: the
    // pairing code is asked for, the device paired and connected, and the list read again.
    private void DeviceChosen(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (refreshingDevices || DevicePicker.SelectedItem is not AndroidDevice { IsPairing: true } chosen)
            return;
        var before = e.RemovedItems.OfType<AndroidDevice>().FirstOrDefault(device => !device.IsPairing);
        // After the list has closed, as a dialog cannot open from inside the change of selection.
        Dispatcher.BeginInvoke(async () =>
        {
            var known = (DevicePicker.ItemsSource as IEnumerable<AndroidDevice>)?.Select(device => device.Id).ToHashSet() ?? [];
            refreshingDevices = true;
            DevicePicker.SelectedItem = before;
            refreshingDevices = false;
            if (AndroidSdkDirectory() is not { } sdk)
            {
                Status.Text = "Android SDK(adb)를 찾을 수 없습니다.";
                return;
            }
            if (ThemedQuestion.AskWirelessDevice(this, chosen.Id[AndroidDevice.Pairing.Length..]) is not { } asked)
                return;
            var adb = Path.Combine(sdk, "platform-tools", "adb.exe");
            Status.Text = "무선 디버깅 기기에 연결하는 중…";
            var problem = await Task.Run(() =>
            {
                if (asked.Code.Length > 0)
                {
                    var paired = string.Join(" ", RunTool(adb, "pair", asked.PairAddress, asked.Code));
                    if (!paired.Contains("Successfully paired", StringComparison.OrdinalIgnoreCase))
                        return $"페어링 실패: {(paired.Length > 0 ? paired : "adb가 응답하지 않았습니다.")}";
                }
                if (asked.ConnectAddress.Length > 0 && ConnectWireless(adb, asked.ConnectAddress, again: true) is { } failed)
                    return $"연결 실패 ({asked.ConnectAddress}): {failed}";
                return null;
            });
            if (closing)
                return;
            // A device paired just now takes a moment to tell of itself.
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await RefreshDevicesAsync();
                if (closing)
                    return;
                var added = (DevicePicker.ItemsSource as IEnumerable<AndroidDevice>)?
                    .FirstOrDefault(device => !device.IsEmulator && !device.IsPairing && device.Id.Length > 0 && !known.Contains(device.Id));
                if (added is not null)
                {
                    refreshingDevices = true;
                    DevicePicker.SelectedItem = added;
                    refreshingDevices = false;
                    Status.Text = $"무선 디버깅 기기 연결됨 · {added.Display}";
                    return;
                }
                if (problem is not null)
                    break;
                await Task.Delay(1500);
            }
            Status.Text = problem is not null ? $"무선 디버깅 {problem}"
                : asked.ConnectAddress.Length == 0 ? "페어링했지만 기기를 찾지 못했습니다. 기기의 \"무선 디버깅\" 화면에 나온 IP 주소 및 포트를 \"연결 주소\"에 넣어 다시 시도하세요."
                : "무선 디버깅 기기 연결됨 (새로 나타난 기기는 없습니다).";
        });
    }
}
