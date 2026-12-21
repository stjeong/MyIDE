using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text.Json;

namespace MyIDE;

// How an ASP.NET Core project is started, from Properties\launchSettings.json: the first profile
// that starts the project itself gives the environment, the addresses to listen on and whether a
// browser is opened.
internal sealed record WebLaunch(Dictionary<string, string> Environment, string? BrowserUrl)
{
    public static WebLaunch Read(string projectPath)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? browser = null;
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(projectPath)!, "Properties", "launchSettings.json");
            if (File.Exists(path))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path),
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
                if (document.RootElement.TryGetProperty("profiles", out var profiles) && profiles.ValueKind == JsonValueKind.Object)
                {
                    foreach (var profile in profiles.EnumerateObject().Select(entry => entry.Value)
                                 .Where(profile => profile.ValueKind == JsonValueKind.Object && Text(profile, "commandName") == "Project").Take(1))
                    {
                        if (profile.TryGetProperty("environmentVariables", out var variables) && variables.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var variable in variables.EnumerateObject().Where(variable => variable.Value.ValueKind == JsonValueKind.String))
                                environment[variable.Name] = variable.Value.GetString()!;
                        }
                        if (Text(profile, "applicationUrl") is { Length: > 0 } urls)
                        {
                            environment.TryAdd("ASPNETCORE_URLS", urls);
                            if (profile.TryGetProperty("launchBrowser", out var launch) && launch.ValueKind == JsonValueKind.True &&
                                urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() is { } first)
                            {
                                var page = Text(profile, "launchUrl") ?? "";
                                browser = Uri.TryCreate(page, UriKind.Absolute, out _) ? page : first.TrimEnd('/') + "/" + page.TrimStart('/');
                            }
                        }
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Unreadable settings: the project starts as it would from a command line.
        }
        // As Visual Studio and "dotnet run" start it.
        environment.TryAdd("ASPNETCORE_ENVIRONMENT", "Development");
        return new WebLaunch(environment, browser);

        static string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    // Opens the page in the browser once the server answers on its port; gives up after a minute.
    public static async Task OpenWhenListeningAsync(string url, Func<bool> cancelled)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
            return;
        for (var attempt = 0; attempt < 120 && !cancelled(); attempt++)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(address.Host, address.Port).WaitAsync(TimeSpan.FromSeconds(1));
                Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose();
                return;
            }
            catch (Exception error) when (error is SocketException or TimeoutException or System.ComponentModel.Win32Exception
                or InvalidOperationException)
            {
                await Task.Delay(500);
            }
        }
    }
}
