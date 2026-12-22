using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Formlight.Agent.Core;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using Formlight.Execution;

namespace Formlight.Agent.Cli;

/// <summary>Run or inspect a model-driven repository turn. The host owns authentication and work sessions.</summary>
public sealed class AskCommand(HttpClient modelHttp)
{
    internal const string Usage = "Usage: Formlight.Agent.Cli ask|edit [--root PATH] [options] QUESTION" +
#if INCLUDE_MINIMCP
        "\n       Formlight.Agent.Cli ask|edit --project ID --workspace ID --minimcp-config PATH [options] QUESTION" +
        "\n       Use --confirm-workspace when resuming a verified remote directory." +
#endif
        "\n       Options: [--settings PATH] [--resume ID [--reviewed TURN]]" +
        "\n       Formlight.Agent.Cli history [--settings PATH] [ID]";

    private static readonly JsonSerializerOptions Export = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<TurnStatus>(), new JsonStringEnumConverter<ToolStatus>() }
    };

    /// <summary>Write only the final answer to stdout. Diagnostics go to stderr.</summary>
    public async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (AskOptions.Parse(args) is not { } input)
        {
            error.WriteLine(Usage);
            return 2;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        try
        {
            var settingsPath = Path.GetFullPath(input.Settings);
            var conversations = Path.Combine(Path.GetDirectoryName(settingsPath)!, "conversations");
            var store = new ConversationStore(conversations);
            if (input.Question is null)
            {
                WriteHistory(store, input.Conversation, output);
                return 0;
            }
            var settings = await AskSettings.LoadAsync(settingsPath, token);
            await using var host = await OpenHostAsync(input, settingsPath, settings.ApiKeyFile, conversations, token);
            await using var session = await host.OpenAsync(input.Project, input.Workspace, cancellationToken: token);
            var (model, redact) = await settings.CreateModelAsync(modelHttp, token);
            using var current = store.Begin(session.Target, input.Question, input.Editing,
                input.Conversation, input.Reviewed, input.ConfirmWorkspace);
            var agent = new AgentLoop(model, WorkspaceTools.Create(session, input.Editing, redact), settings.MaxRequests);
            error.WriteLine($"Conversation {current.Snapshot.ConversationId:N} | Turn {current.Snapshot.TurnId:N}");
            error.WriteLine($"Model {settings.Model} | Workspace {input.Project}/{input.Workspace} | Request limit {settings.MaxRequests}");
            var since = Stopwatch.GetTimestamp();
            var turn = await agent.RunAsync(current, token);
            Report(turn, Stopwatch.GetElapsedTime(since), error);
            if (current.Snapshot.NeedsReview)
                error.WriteLine("Unverified effects. Inspect history and files before resuming. Do not replay the command.");
            if (turn.Status == TurnStatus.Completed)
                output.WriteLine(turn.Steps[^1].Text);
            return turn.Status switch
            {
                TurnStatus.Completed => 0,
                TurnStatus.Cancelled when cancellationToken.IsCancellationRequested => 130,
                _ => 1
            };
        }
        catch (OperationCanceledException)
        {
            error.WriteLine(cancellationToken.IsCancellationRequested ? "Cancelled." : "Request timed out.");
            return cancellationToken.IsCancellationRequested ? 130 : 1;
        }
        catch (WorkspaceBusyException)
        {
            error.WriteLine("Workspace busy. Select another worktree or release the current writer first.");
            return 1;
        }
        catch (WorkspaceException)
        {
            error.WriteLine("Cannot open the local workspace. Check the directory, protected paths, Git and Bash.");
            return 1;
        }
        catch (InvalidDataException problem)
        {
            error.WriteLine(problem.Message);
            return 1;
        }
        catch (Exception problem) when (problem is HttpRequestException or IOException
            or UnauthorizedAccessException or JsonException or ArgumentException or FormatException
            or InvalidOperationException or KeyNotFoundException or TimeoutException)
        {
            // Do not echo paths, protocol payloads, configuration text or server error bodies.
            error.WriteLine($"Cannot complete question ({problem.GetType().Name}). Check settings and workspace access.");
            return 1;
        }
    }

    private static void WriteHistory(ConversationStore store, Guid? id, TextWriter output)
    {
        if (id.HasValue)
        {
            foreach (var turn in store.Recent(id.Value))
                output.WriteLine(JsonSerializer.Serialize(turn, Export));
            return;
        }
        foreach (var turn in store.Latest())
        {
            output.WriteLine(JsonSerializer.Serialize(new
            {
                turn.ConversationId,
                turn.TurnId,
                turn.StartedAt,
                turn.Target,
                turn.Result.Status,
                turn.NeedsReview
            }, Export));
        }
    }

    private static async Task<IWorkspaceHost> OpenHostAsync(AskOptions input, string settingsPath, string keyPath,
        string conversations, CancellationToken token)
    {
#if INCLUDE_MINIMCP
        if (input.Service is { } config)
            return await MiniMcp.MiniMcpClient.ConnectLocalAsync(config, token);
#endif

        var workspace = new WorkspaceDefinition(new(input.Workspace), Path.GetFullPath(input.Root!));
        if (ProjectWorkspace.ContainsPath(conversations, workspace.Root))
            throw new WorkspaceException("Conversation storage overlaps the workspace.");
        var history = Path.Combine(Path.GetDirectoryName(settingsPath)!, "recovery");
        var catalog = await WorkspaceCatalog.CreateAsync([new(new(input.Project), [workspace])], history,
            token, [settingsPath, keyPath, conversations]);
        return new LocalWorkspaceHost(catalog);
    }

    private static void Report(TurnResult turn, TimeSpan elapsed, TextWriter error)
    {
        foreach (var step in turn.Steps)
        {
            foreach (var (call, result) in step.Exchanges)
            {
                error.WriteLine($"  {call.Name} {result.Status} | {result.Content.Length} chars{Details(result)}");
            }
        }
        var usage = turn.Steps.All(s => s.Usage is not null) && turn.Steps.Length == turn.RequestNumber
            ? $"{turn.Steps.Sum(s => (long)s.Usage!.Input)} in, {turn.Steps.Sum(s => (long)s.Usage!.Output)} out"
            : "unknown";
        error.WriteLine($"Turn {turn.Status} | {turn.RequestNumber} requests | Tokens {usage} | {elapsed.TotalSeconds:F2}s");
        if (turn.Error is not null)
            error.WriteLine(turn.Error);
    }

    private static string Details(ToolResult result)
    {
        if (!result.Content.StartsWith('{'))
            return "";
        var data = JsonElement.Parse(result.Content);
        var info = data.GetProperty("outcome").GetString();
        if (data.TryGetProperty("callId", out var id))
            info += $" call={id}";
        if (data.TryGetProperty("patch", out var receipt) && receipt.ValueKind == JsonValueKind.Object)
            info += $" change={receipt.GetProperty("changeId")}";
        var body = data.GetProperty("data");
        if (body.ValueKind == JsonValueKind.Object)
        {
            if (body.TryGetProperty("dryRun", out var preview))
            {
                info += preview.GetBoolean() ? " preview" : " commit";
                if (body.GetProperty("commit") is { ValueKind: JsonValueKind.Object } commit)
                    info += $" {commit.GetProperty("state")} run={commit.GetProperty("runId")} change={commit.GetProperty("changeId")}";
            }
            if (body.TryGetProperty("path", out var path))
                info += $" {path.GetRawText()} lines {body.GetProperty("startLine")}-{body.GetProperty("endLine")}";
            if (body.TryGetProperty("exitCode", out var exit))
                info += $" exit={exit}";
            if (body.TryGetProperty("truncated", out var truncated) || body.TryGetProperty("outputTruncated", out truncated))
                info += $" truncated={truncated.GetBoolean()}";
        }
        return $" | {info}";
    }
}
