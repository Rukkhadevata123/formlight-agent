using System.Net;
using System.Text.Json;
using Formlight.Agent.Core;
using ModelContextProtocol;
using Formlight.Agent.Tools;
using Formlight.Execution;
using Formlight.Execution.Patching;
using Formlight.Execution.Processes;
using ReadResult = Formlight.Execution.ReadResult;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Formlight.Agent.MiniMcp;

internal sealed class MiniMcpWorkspaceSession(McpClient client, WorkspaceBinding target, Guid sessionId)
    : IWorkspaceSession, ISkillDirectory
{
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(10);
    private readonly Lazy<Task> _close = new(() => CloseAsync(client, sessionId));

    public WorkspaceBinding Target => target;
    public ProjectWorkspace? LocalWorkspace => null;

    public ISkillDirectory ProjectSkills(IReadOnlyList<string> protectedPaths)
    {
        return this;
    }

    public async Task<SkillIndex> ListAsync(CancellationToken token)
    {
        var response = await ExecuteAsync<SkillIndex>("list_skills", [], false, token);
        token.ThrowIfCancellationRequested();
        return response.Data ?? throw new InvalidDataException("无法从 MiniMcp 核对项目技能目录，请确认服务版本为 2.4.0 或更高。");
    }

    public async Task<SkillFile> ReadAsync(string name, string file, CancellationToken token)
    {
        var response = await ExecuteAsync<SkillFile>("read_skill", new()
        {
            ["name"] = name,
            ["file"] = file
        }, false, token);
        token.ThrowIfCancellationRequested();
        return response.Data is { } document && document.Name == name && document.File == file
            ? document : throw new IOException("MiniMcp did not confirm the selected skill document.");
    }

    public Task<WorkspaceResult<FileMatches>> FindFilesAsync(FileQuery query, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync<FileMatches>("find_files", new()
        {
            ["directory"] = query.Directory,
            ["name"] = query.Name,
            ["glob"] = query.Glob,
            ["max_depth"] = query.MaxDepth,
            ["limit"] = query.Limit
        }, false, cancellationToken);
    }

    public Task<WorkspaceResult<TextMatches>> SearchTextAsync(TextQuery query, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync<TextMatches>("search_text", new()
        {
            ["query"] = query.Query,
            ["directory"] = query.Directory,
            ["glob"] = query.Glob,
            ["regex"] = query.Regex,
            ["case_sensitive"] = query.CaseSensitive,
            ["context_lines"] = query.ContextLines,
            ["limit"] = query.Limit
        }, false, cancellationToken);
    }

    public Task<WorkspaceResult<ReadResult>> ReadFileAsync(string path, int startLine = 1, int? endLine = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync<ReadResult>("read_file", new()
        {
            ["path"] = path,
            ["start_line"] = startLine,
            ["end_line"] = endLine
        }, false, cancellationToken);
    }

    public Task<WorkspaceResult<ImageReadResult>> ReadImageAsync(string path, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync<ImageReadResult>("read_image", new()
        {
            ["path"] = path
        }, false, cancellationToken, expectedPath: path);
    }

    public Task<WorkspaceResult<BashResult>> BashAsync(string command, string workdir = ".", int timeoutSeconds = 30,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync<BashResult>("bash", new()
        {
            ["command"] = command,
            ["workdir"] = workdir,
            ["timeout_seconds"] = timeoutSeconds
        }, true, cancellationToken);
    }

    public Task<WorkspaceResult<PatchApplyResult>> ApplyPatchAsync(string patch, bool dryRun,
        CancellationToken cancellationToken = default, string? expectedRevision = null)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["patch"] = patch,
            ["dry_run"] = dryRun
        };
        if (expectedRevision is not null)
            arguments["expected_revision"] = expectedRevision;
        return ExecuteAsync<PatchApplyResult>("apply_patch", arguments, !dryRun, cancellationToken, dryRun);
    }

    private async Task<WorkspaceResult<T>> ExecuteAsync<T>(string name, Dictionary<string, object?> arguments,
        bool mayWrite, CancellationToken token, bool? dryRun = null, string? expectedPath = null) where T : class
    {
        ObjectDisposedException.ThrowIf(_close.IsValueCreated, this);
        token.ThrowIfCancellationRequested();
        arguments["project_id"] = Target.ProjectId;
        arguments["workspace_id"] = Target.WorkspaceId;
        arguments["session_id"] = sessionId;

        // Keep the original response channel alive during cancellation. Closing this session
        // tells the server to cancel and drain its work, including a command still in the queue.
        using var deadline = new CancellationTokenSource();
        try
        {
            var pending = client.CallToolAsync(name, arguments, cancellationToken: deadline.Token).AsTask();
            CallToolResult reply;
            try
            {
                reply = await pending.WaitAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                deadline.CancelAfter(CloseTimeout);
                // DisposeAsync reports a failed close separately. The original request
                // may still return the authoritative outcome and process cleanup.
                await _close.Value.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                reply = await pending;
            }
            return MiniMcpResults.Decode<T>(reply, Target, dryRun, expectedPath);
        }
        catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return new(ToolStatus.Unavailable, null, null, null, null, "MiniMcp rejected authentication.");
        }
        catch (Exception error) when (error is HttpRequestException or McpException or IOException
            or OperationCanceledException or TimeoutException or InvalidDataException or JsonException
            or KeyNotFoundException or FormatException or InvalidOperationException)
        {
            return new(mayWrite ? ToolStatus.Uncertain : ToolStatus.Unavailable, null, null, null, null,
                mayWrite ? "No verified execution result. Check the workspace before retrying."
                         : "No verified result from MiniMcp.");
        }
    }

    private static async Task CloseAsync(McpClient client, Guid id)
    {
        using var timeout = new CancellationTokenSource(CloseTimeout);
        var reply = await MiniMcpClient.CallAsync(client, "close_session", new Dictionary<string, object?>
        {
            ["session_id"] = id
        }, timeout.Token);
        if (!MiniMcpClient.Output(reply).GetProperty("closed").GetBoolean())
            throw new InvalidDataException("MiniMcp did not confirm session closure.");
    }

    public ValueTask DisposeAsync()
    {
        return new(_close.Value);
    }
}
