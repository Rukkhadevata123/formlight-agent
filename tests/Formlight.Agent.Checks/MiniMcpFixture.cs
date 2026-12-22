using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Formlight.Agent.Checks;

// Run the published CLI as a separate process. No user settings, tokens or registered roots.
internal sealed class MiniMcpFixture(string cli) : IAsyncDisposable
{
    private readonly DirectoryInfo _home = Directory.CreateTempSubdirectory("formlight-mcp-");
    private readonly string _credential = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private Process? _server;
    private Task? _logs;

    internal string First => Path.Combine(_home.FullName, "工作区甲");
    internal string Second => Path.Combine(_home.FullName, "工作区乙");
    internal string Settings => Path.Combine(_home.FullName, "settings.json");
    internal Uri Endpoint { get; private set; } = null!;

    internal HttpClient CreateHttp(DelegatingHandler probe)
    {
        probe.InnerHandler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        var http = new HttpClient(probe) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _credential);
        return http;
    }

    internal async Task PrepareAsync(CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Endpoint = new Uri($"http://127.0.0.1:{port}/mcp");
        Seed(First, "甲");
        Seed(Second, "乙");

        var git = new ProcessStartInfo("git")
        {
            ArgumentList = { "init", "-q", "-b", "sample", First },
            InheritedHandles = []
        };
        foreach (var key in git.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            git.Environment.Remove(key);
        var status = await Process.RunAsync(git, token);
        token.ThrowIfCancellationRequested();
        if (status.ExitCode != 0)
            throw new InvalidOperationException("Failed to initialize sample branch.");

        var settings = new
        {
            schemaVersion = 3,
            projects = new[]
            {
                new { id = "alpha", workspaces = new[] { new { id = "main", root = First } } },
                new { id = "beta", workspaces = new[] { new { id = "main", root = Second } } }
            },
            port,
            authentication = new { mode = "Local" },
            recoveryDirectory = "./history"
        };
        File.WriteAllText(Settings, JsonSerializer.Serialize(settings));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(Path.Combine(_home.FullName, "local-mcp-token"), options);
        stream.Write(Encoding.ASCII.GetBytes(_credential));
    }

    private static void Seed(string root, string label)
    {
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "guide.txt"), $"title\n{label}\r\nend");
        File.WriteAllText(Path.Combine(root, "notes.txt"), $"notes {label}");
        File.WriteAllText(Path.Combine(root, ".env"), "PRIVATE");
        File.WriteAllText(Path.Combine(root, "large.txt"), new string('z', 16001));
    }

    internal async Task StartAsync(CancellationToken token)
    {
        await StopAsync();
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _home.FullName,
            ArgumentList = { cli, "run", "--config", "settings.json" },
            CreateNoWindow = true,
            InheritedHandles = [],
            RedirectStandardOutput = true
        };
        _server = Process.Start(start)!;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _logs = DrainAsync(_server.StandardOutput, ready);
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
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
        _home.Delete(recursive: true);
    }
}
