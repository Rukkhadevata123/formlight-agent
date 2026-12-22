using Formlight.Agent.Core;
using System.Net.Http.Headers;
using System.Text.Json;
using Formlight.Agent.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Formlight.Agent.MiniMcp;

/// <summary>One MCP connection shared by independent work sessions. Dispose sessions before the client.</summary>
public sealed class MiniMcpClient : IWorkspaceHost
{
    private readonly McpClient _client;
    private readonly HttpClient? _ownedHttp;

    private readonly string _host;

    private MiniMcpClient(McpClient client, HttpClient? ownedHttp, Uri endpoint)
    {
        _client = client;
        _ownedHttp = ownedHttp;
        _host = $"mcp:{Environment.MachineName}:{endpoint.Scheme}://{endpoint.Authority}";
    }

    /// <summary>Open the explicitly selected loopback service. This client owns its HTTP transport.</summary>
    public static async Task<MiniMcpClient> ConnectLocalAsync(string settingsPath, CancellationToken token)
    {
        var path = Path.GetFullPath(settingsPath);
        var root = JsonElement.Parse(await File.ReadAllTextAsync(path, token));
        if (root.GetProperty("authentication").GetProperty("mode").GetString() != "Local")
            throw new InvalidDataException("This command requires a separate MiniMcp Local listener.");
        var port = root.GetProperty("port").GetInt32();
        var endpoint = new Uri($"http://127.0.0.1:{port}/mcp");
        var credential = Path.Combine(Path.GetDirectoryName(path)!, "local-mcp-token");
        var bearer = (await File.ReadAllTextAsync(credential, token)).Trim();
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        try
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return await ConnectAsync(endpoint, http, true, token);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    /// <summary>Connect to MiniMcp using a dedicated, authenticated, caller-owned HTTP client.</summary>
    /// <remarks>Use a trusted endpoint and a handler without redirects or automatic request retries.
    /// Account for queue time and command cleanup when setting the HTTP timeout.</remarks>
    public static Task<MiniMcpClient> ConnectAsync(Uri endpoint, HttpClient http, CancellationToken cancellationToken = default)
    {
        return ConnectAsync(endpoint, http, false, cancellationToken);
    }

    private static async Task<MiniMcpClient> ConnectAsync(Uri endpoint, HttpClient http, bool ownsHttp, CancellationToken cancellationToken)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            EnableStandaloneGetStream = false,
            MaxReconnectionAttempts = 0,
            ConnectionTimeout = TimeSpan.FromSeconds(5)
        }, http, ownsHttpClient: false);
        var options = new McpClientOptions { ProtocolVersion = "2026-07-28" };
        try
        {
            var client = await McpClient.CreateAsync(transport, options, cancellationToken: cancellationToken);
            return new MiniMcpClient(client, ownsHttp ? http : null, endpoint);
        }
        catch (McpException error)
        {
            throw new IOException("MiniMcp connection failed.", error);
        }
    }

    /// <summary>Check availability and optionally match a Git branch or detached commit during discovery.</summary>
    public async Task<IWorkspaceSession> OpenAsync(string project, string workspace,
        string? expectedBranch = null, string? expectedCommit = null, CancellationToken cancellationToken = default)
    {
        var listing = await CallAsync(_client, "list_projects", null, cancellationToken);
        var projects = Output(listing).GetProperty("projects").EnumerateArray();
        var target = (from entry in projects
                      where entry.GetProperty("id").GetString() == project
                      from item in entry.GetProperty("workspaces").EnumerateArray()
                      where item.GetProperty("id").GetString() == workspace && item.GetProperty("available").GetBoolean()
                      select new WorkspaceBinding(project, workspace, Optional(item, "branch"), Optional(item, "commit"), _host))
            .SingleOrDefault() ?? throw new InvalidDataException("The requested workspace is unavailable.");
        target.Verify(expectedBranch, expectedCommit);

        var result = await CallAsync(_client, "open_session", new Dictionary<string, object?>
        {
            ["project_id"] = project,
            ["workspace_id"] = workspace
        }, cancellationToken);
        var handle = Output(result);
        VerifyTarget(handle, target);
        var id = handle.GetProperty("session_id").GetGuid();
        return id == Guid.Empty
            ? throw new InvalidDataException("MiniMcp returned an empty session ID.")
            : new MiniMcpWorkspaceSession(_client, target, id);
    }

    internal static async Task<CallToolResult> CallAsync(McpClient client, string name,
        Dictionary<string, object?>? arguments, CancellationToken token)
    {
        try
        {
            return await client.CallToolAsync(name, arguments, cancellationToken: token);
        }
        catch (McpException error)
        {
            throw new IOException($"MiniMcp {name} failed.", error);
        }
    }

    private static string? Optional(JsonElement item, string name)
    {
        return item.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    internal static JsonElement Output(CallToolResult reply)
    {
        return reply.IsError != true && reply.StructuredContent is { ValueKind: JsonValueKind.Object } json
            ? json
            : throw new InvalidDataException("MiniMcp did not confirm the request.");
    }

    internal static void VerifyTarget(JsonElement output, WorkspaceBinding target)
    {
        if (output.GetProperty("project_id").GetString() != target.ProjectId ||
            output.GetProperty("workspace_id").GetString() != target.WorkspaceId)
        {
            throw new InvalidDataException("MiniMcp returned a different workspace.");
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _client.DisposeAsync();
        }
        catch (McpException error)
        {
            throw new IOException("MiniMcp disconnection failed.", error);
        }
        finally
        {
            _ownedHttp?.Dispose();
        }
    }
}
