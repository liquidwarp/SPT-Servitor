using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Servitor.Core;

public static class SptLaunch
{
    public const string CheckModsFileName = "CheckMods-win-x64.exe";

    public static void StartCheckMods(string game)
    {
        var root = GamePaths.GameRoot(game);
        var path = GamePaths.Target(root, CheckModsFileName);
        using var process = Process.Start(new ProcessStartInfo(path) { WorkingDirectory = root });
    }

    public static async Task<string> StartAsync(string game, CancellationToken cancellation)
    {
        var (serverPath, launcherPath) = GamePaths.LaunchPaths(game);
        var runtime = Path.GetDirectoryName(serverPath)!;
        var health = HealthEndpoint(runtime);
        var certificate = GamePaths.Target(runtime, "user/certs/server.crt");
        using var server = StartIfNeeded(serverPath, out var serverStatus);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        try
        {
            await WaitForServer(server, health, certificate, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("The server did not become ready within four minutes. Check the server console.");
        }

        using var launcher = StartIfNeeded(launcherPath, out var launcherStatus);
        return $"Server {serverStatus} · Launcher {launcherStatus}";
    }

    private static Uri HealthEndpoint(string runtime)
    {
        // Fika replaces the server's bind address and port during preload.
        const string fika = "user/mods/fika-server/";
        var config = GamePaths.Target(runtime, fika + "assets/configs/fika.jsonc");
        bool useFika = File.Exists(config) && File.Exists(GamePaths.Target(runtime, fika + "FikaServer.dll"));
        if (!useFika) config = GamePaths.Target(runtime, "SPT_Data/configs/http.json");
        using var file = File.OpenRead(config);
        using var json = JsonDocument.Parse(file, new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var http = json.RootElement;
        if (useFika) http = http.GetProperty("server").GetProperty("SPT").GetProperty("http");
        var ip = http.GetProperty("ip").GetString();
        var port = http.GetProperty("port").GetInt32();
        if (port is < 1 or > 65535) throw new InvalidDataException($"Invalid port in {Path.GetFileName(config)}.");
        if (!IPAddress.TryParse(ip, out var address) || address.Equals(IPAddress.Any)) address = IPAddress.Loopback;
        if (address.Equals(IPAddress.IPv6Any)) address = IPAddress.IPv6Loopback;
        return new UriBuilder("https", address.ToString(), port, "/health").Uri;
    }

    private static async Task WaitForServer(Process server, Uri health, string certificate, CancellationToken token)
    {
        using var http = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, presented, _, _) =>
            {
                // SPT may generate its self-signed certificate during startup.
                using var expected = X509Certificate2.CreateFromPem(File.ReadAllText(certificate));
                return presented != null && presented.RawDataMemory.Span.SequenceEqual(expected.RawDataMemory.Span);
            }
        }) { Timeout = TimeSpan.FromSeconds(2) };

        while (!server.HasExited)
        {
            try
            {
                using var response = await http.GetAsync(health, token);
                if (response.IsSuccessStatusCode)
                {
                    using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
                    var body = json.RootElement;
                    if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("status", out var status) &&
                        status.ValueKind == JsonValueKind.String && status.ValueEquals("healthy") && !server.HasExited)
                        return;
                }
            }
            catch (HttpRequestException) { } // The server may still be binding its HTTPS listener.
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            catch (JsonException) { }
            await Task.Delay(1000, token);
        }
        throw new InvalidOperationException("The SPT server exited before it was ready.");
    }

    private static Process StartIfNeeded(string path, out string status)
    {
        Process? running = null;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path)))
        {
            try
            {
                if (running == null && GamePaths.Comparer.Equals(process.MainModule?.FileName, path))
                    running = process;
            }
            catch (InvalidOperationException) { } // Exited during the check.
            catch (Win32Exception) { } // Another user's process may be inaccessible.
            finally { if (running != process) process.Dispose(); }
        }

        status = running == null ? "started" : "already running";
        return running ?? Process.Start(new ProcessStartInfo(path) { WorkingDirectory = Path.GetDirectoryName(path)! })!;
    }
}
