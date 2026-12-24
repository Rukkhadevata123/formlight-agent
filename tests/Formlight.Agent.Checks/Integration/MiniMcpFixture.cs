using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Formlight.Agent.Checks.Integration;

// Run the published CLI as a separate process. No user settings, tokens or registered roots.
internal sealed class MiniMcpFixture(string cli, WorkspaceFixture files) : IAsyncDisposable
{
    internal const string EnvProbeKey = "FORMLIGHT_ENV_FILTER_PROBE";
    private readonly string _credential = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private Process? _server;
    private Task? _logs;

    internal string Settings => files.Settings;
    internal Uri Endpoint { get; private set; } = null!;
    internal Dictionary<string, string> WindowsEnvironment { get; } = [with(StringComparer.OrdinalIgnoreCase)];

    internal HttpClient CreateHttp(DelegatingHandler probe)
    {
        probe.InnerHandler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        var http = new HttpClient(probe) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _credential);
        return http;
    }

    internal void Prepare()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Endpoint = new Uri($"http://127.0.0.1:{port}/mcp");
        var settings = new
        {
            schemaVersion = 3,
            projects = new[]
            {
                new { id = "alpha", workspaces = new[] { new { id = "main", root = files.First } } },
                new { id = "beta", workspaces = new[] { new { id = "main", root = files.Second } } }
            },
            port,
            authentication = new { mode = "Local" },
            recoveryDirectory = "./history"
        };
        File.WriteAllText(Settings, JsonSerializer.Serialize(settings));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(Path.Combine(files.Home, "local-mcp-token"), options);
        stream.Write(Encoding.ASCII.GetBytes(_credential));
    }

    internal async Task StartAsync(CancellationToken token)
    {
        await StopAsync();
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = files.Home,
            ArgumentList = { cli, "run", "--config", "settings.json" },
            CreateNoWindow = true,
            InheritedHandles = [],
            RedirectStandardOutput = true
        };
        start.Environment[EnvProbeKey] = "should-not-leak";
        WindowsEnvironment.Clear();
        foreach (var key in new[] { "SystemDrive", "ProgramData", "ALLUSERSPROFILE" })
        {
            if (!start.Environment.TryGetValue(key, out var value) || string.IsNullOrEmpty(value))
            {
                value = key == "SystemDrive" ? "C:" : @"C:\ProgramData";
                start.Environment[key] = value;
            }
            WindowsEnvironment[key] = value;
        }
        _server = Process.Start(start)!;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _logs = DrainAsync(_server.StandardOutput, ready);
        try { await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), token); }
        catch
        {
            await StopAsync();
            throw;
        }
    }

    private async Task DrainAsync(StreamReader output, TaskCompletionSource ready)
    {
        using (output)
        {
            while (await output.ReadLineAsync() is { } line)
            {
                if (line.StartsWith($"MCP {Endpoint} | Local", StringComparison.Ordinal))
                    ready.TrySetResult();
            }
        }
        ready.TrySetException(new InvalidOperationException("MiniMcp exited before startup."));
    }

    private async Task StopAsync()
    {
        if (_server is not { } process)
            return;
        _server = null;
        using (process)
        {
            if (!process.TryWaitForExitStatus(TimeSpan.Zero, out _))
                process.Kill(entireProcessTree: true);
            await process.WaitForExitStatusAsync();
            await _logs!;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
