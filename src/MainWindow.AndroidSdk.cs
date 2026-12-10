using System.IO;
using System.Text.RegularExpressions;

namespace MyIDE;

public partial class MainWindow
{
    // XA5300, no Android SDK: what https://aka.ms/dotnet-android-install-sdk says to run, the
    // InstallAndroidDependencies target of the project, which downloads the SDK the project needs,
    // and a JDK where there is none. Asks first, as this accepts the licenses of the Android SDK and
    // sets ANDROID_HOME and JAVA_HOME of the user. Null when the answer is no.
    private (Func<string, List<string>> ArgumentsOf, Action Succeeded)? AndroidInstall(IReadOnlyList<string> targets)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // Where the variables already point is where the build will look.
        var sdk = Environment.GetEnvironmentVariable("ANDROID_HOME") is { Length: > 0 } home ? home : Path.Combine(local, "Android", "Sdk");
        var javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        var hasJava = javaHome is { Length: > 0 } && File.Exists(Path.Combine(javaHome, "bin", "java.exe"));
        var jdk = hasJava ? javaHome! : Path.Combine(local, "Android", "jdk");

        if (ThemedQuestion.Ask(this, "Android SDK 설치", "Android SDK를 내려받아 설치할까요?",
                $"실행: dotnet build -t:InstallAndroidDependencies ({string.Join(", ", targets.Select(Path.GetFileName))})\n" +
                $"Android SDK 위치: {sdk}\n" +
                (hasJava ? $"JDK: 이미 있음 ({jdk})\n" : $"JDK 위치: {jdk}\n") +
                "Android SDK의 라이선스에 동의한 것으로 처리되며(AcceptAndroidSDKLicenses), 설치 후 사용자 환경 변수 " +
                (hasJava ? "ANDROID_HOME을" : "ANDROID_HOME과 JAVA_HOME을") + " 위 경로로 설정합니다.\n" +
                "안내: https://aka.ms/dotnet-android-install-sdk") != true)
            return null;

        List<string> ArgumentsOf(string target)
        {
            var arguments = new List<string> { "build", target, "-t:InstallAndroidDependencies" };
            // The target runs for one framework: the Android one the project names.
            try
            {
                if (Regex.Match(File.ReadAllText(target), @"net\d+\.\d+-android[\d.]*") is { Success: true } framework)
                {
                    arguments.Add("-f");
                    arguments.Add(framework.Value);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
            arguments.Add($"-p:AndroidSdkDirectory={sdk}");
            if (!hasJava)
                arguments.Add($"-p:JavaSdkDirectory={jdk}");
            arguments.Add("-p:AcceptAndroidSDKLicenses=True");
            return arguments;
        }

        void Succeeded()
        {
            // For the builds this program starts from now on, and for the user's later sessions.
            try
            {
                foreach (var (name, value) in new[] { ("ANDROID_HOME", sdk), ("JAVA_HOME", jdk) })
                {
                    if (name == "JAVA_HOME" && hasJava)
                        continue;
                    Environment.SetEnvironmentVariable(name, value);
                    Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.User);
                }
            }
            catch (Exception error) when (error is System.Security.SecurityException or ArgumentException)
            {
                BuildOutput.AppendText($"환경 변수를 설정할 수 없습니다: {error.Message}{Environment.NewLine}");
            }
        }

        return (ArgumentsOf, Succeeded);
    }
}
