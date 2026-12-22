using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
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
        "\n       Options: [--settings PATH] [--provider ID] [--resume ID [--reviewed TURN]]" +
        "\n       Formlight.Agent.Cli history [--settings PATH] [ID]\n       Formlight.Agent.Cli providers [--settings PATH]";

    private static readonly JsonSerializerOptions Export = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<TurnStatus>(), new JsonStringEnumConverter<ToolStatus>() }
    };

    /// <summary>Write only the final answer to stdout. Diagnostics go to stderr.</summary>
    public async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var list = args is ["providers"] or ["providers", "--settings", _];
        if (AskOptions.Parse(list ? ["history", .. args[1..]] : args) is not { } input)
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
            if (list)
            {
                output.WriteLine(JsonSerializer.Serialize(new ProviderCatalog(settingsPath).Choices(), Export));
                return 0;
            }
            if (input.Question is null)
            {
                WriteHistory(store, input.Conversation, output);
                return 0;
            }
            var providers = new ProviderCatalog(settingsPath);
            var previous = input.Conversation is { } id ? store.Recent(id).FirstOrDefault() : null;
            var settings = providers.Choices().SingleOrDefault(p => input.Provider is not null ? p.Id == input.Provider :
                previous?.Model is { } modelLabel ? p.Label == modelLabel : p.IsDefault)
                ?? throw new InvalidDataException("Unknown provider. Configure one in the Web app or select a valid --provider ID.");
            await using var host = await OpenHostAsync(input, settingsPath, providers.ProtectedPaths(), conversations, token);
            await using var session = await host.OpenAsync(input.Project, input.Workspace, cancellationToken: token);
            var (model, redact, maxRequests) = await providers.ConnectAsync(settings, modelHttp, token);
            using var current = store.Begin(session.Target, input.Question, input.Editing,
                input.Conversation, input.Reviewed, input.ConfirmWorkspace, settings.Label, previous?.TurnId);
            var agent = new AgentLoop(model, WorkspaceTools.Create(session, input.Editing, redact.Json), maxRequests);
            error.WriteLine($"Conversation {current.Snapshot.ConversationId:N} | Turn {current.Snapshot.TurnId:N}");
            error.WriteLine($"Model {settings.Model} | Workspace {input.Project}/{input.Workspace} | Request limit {maxRequests}");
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
            or System.Security.Cryptography.CryptographicException or InvalidOperationException or KeyNotFoundException or TimeoutException)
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

    private static async Task<IWorkspaceHost> OpenHostAsync(AskOptions input, string settingsPath, string[] protectedPaths,
        string conversations, CancellationToken token)
    {
#if INCLUDE_MINIMCP
        if (input.Service is { } config)
            return await MiniMcp.MiniMcpClient.ConnectLocalAsync(config, token);
#endif

        var workspace = new WorkspaceDefinition(new(input.Workspace), Path.GetFullPath(input.Root!));
        if (ProjectWorkspace.ContainsPath(conversations, workspace.Root) ||
            ProjectWorkspace.ContainsPath(Path.Combine(Path.GetDirectoryName(settingsPath)!, "credentials"), workspace.Root))
        {
            throw new WorkspaceException("Conversation storage overlaps the workspace.");
        }
        var history = Path.Combine(Path.GetDirectoryName(settingsPath)!, "recovery");
        var catalog = await WorkspaceCatalog.CreateAsync([new(new(input.Project), [workspace])], history,
            token, [.. protectedPaths, conversations]);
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
        var usage = turn.TotalUsage() is { } total ? $"{total.Input} in, {total.Output} out" : "unknown";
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
