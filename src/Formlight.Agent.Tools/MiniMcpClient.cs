using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Formlight.Agent.Tools;

/// <summary>One MCP connection shared by independent work sessions. Dispose sessions before the client.</summary>
public sealed class MiniMcpClient : IAsyncDisposable
{
    private readonly McpClient _client;

    private MiniMcpClient(McpClient client)
    {
        _client = client;
    }

    /// <summary>Connect to MiniMcp using a dedicated, authenticated, caller-owned HTTP client.</summary>
    /// <remarks>Use a trusted endpoint and a handler without redirects or automatic request retries.
    /// Account for queue time and command cleanup when setting the HTTP timeout.</remarks>
    public static async Task<MiniMcpClient> ConnectAsync(Uri endpoint, HttpClient http,
        CancellationToken cancellationToken = default)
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
        var client = await McpClient.CreateAsync(transport, options, cancellationToken: cancellationToken);
        return new MiniMcpClient(client);
    }

    /// <summary>Check availability and optionally match a Git branch or detached commit during discovery.</summary>
    public async Task<IWorkspaceSession> OpenAsync(string project, string workspace,
        string? expectedBranch = null, string? expectedCommit = null, CancellationToken cancellationToken = default)
    {
        var listing = await _client.CallToolAsync("list_projects", cancellationToken: cancellationToken);
        var projects = Output(listing).GetProperty("projects").EnumerateArray();
        var target = (from entry in projects
                      where entry.GetProperty("id").GetString() == project
                      from item in entry.GetProperty("workspaces").EnumerateArray()
                      where item.GetProperty("id").GetString() == workspace && item.GetProperty("available").GetBoolean()
                      select new WorkspaceTarget(project, workspace, Optional(item, "branch"), Optional(item, "commit")))
            .SingleOrDefault() ?? throw new InvalidDataException("The requested workspace is unavailable.");
        if (expectedBranch is not null && target.Branch != expectedBranch ||
            expectedCommit is not null && target.Commit != expectedCommit)
        {
            throw new InvalidDataException("The workspace Git state does not match the host's selection.");
        }

        var result = await _client.CallToolAsync("open_session", new Dictionary<string, object?>
        {
            ["project_id"] = project,
            ["workspace_id"] = workspace
        }, cancellationToken: cancellationToken);
        var handle = Output(result);
        VerifyTarget(handle, target);
        var id = handle.GetProperty("session_id").GetGuid();
        return id == Guid.Empty
            ? throw new InvalidDataException("MiniMcp returned an empty session ID.")
            : new MiniMcpWorkspaceSession(_client, target, id);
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

    internal static void VerifyTarget(JsonElement output, WorkspaceTarget target)
    {
        if (output.GetProperty("project_id").GetString() != target.ProjectId ||
            output.GetProperty("workspace_id").GetString() != target.WorkspaceId)
        {
            throw new InvalidDataException("MiniMcp returned a different workspace.");
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        return _client.DisposeAsync();
    }
}
