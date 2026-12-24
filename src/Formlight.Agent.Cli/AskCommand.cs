using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Tools;
using Formlight.Agent.Tools.Local;
using Formlight.Execution;

namespace Formlight.Agent.Cli;

/// <summary>Run or inspect a model-driven repository turn. The host owns authentication and work sessions.</summary>
public sealed class AskCommand(HttpClient modelHttp)
{
    internal const string Usage = "Usage: Formlight.Agent.Cli ask|edit|plan [--root PATH] [options] QUESTION" +
        "\n       Formlight.Agent.Cli edit --resume ID --approve-plan VERSION [options] QUESTION" +
        "\n       Formlight.Agent.Cli goal ID [pause|clear VERSION] [--settings PATH]" +
        "\n       Formlight.Agent.Cli question ID [TURN QUESTION_ID answer TEXT|TURN QUESTION_ID cancel] [--settings PATH]" +
        "\n       Formlight.Agent.Cli review [--root PATH] [--commit HASH | --base BRANCH] [options] [QUESTION]" +
#if INCLUDE_MINIMCP
        "\n       Formlight.Agent.Cli ask|edit|plan --project ID --workspace ID --minimcp-config PATH [options] QUESTION" +
        "\n       Use --confirm-workspace when resuming a verified remote directory." +
#endif
        "\n       Options: [--settings PATH] [--provider ID] [--model ID] [--preset NAME] [--effort LEVEL|omit] [--record] [--file PATH[:N-M]] [--image PNG] [--quote ID:TURN:answer|prompt[:FIRST-LAST] | ID:TURN:tool:CALL_ID[:FIRST-LAST]] [--resume ID [--reviewed TURN]]" +
        "\n       --web PROVIDER_ID: allow DeepSeek to receive public keywords and URLs for this turn only." +
        "\n       Formlight.Agent.Cli ask [--resume ID] [--settings PATH] \"/btw QUESTION\"" +
        "\n       Formlight.Agent.Cli fork ID TURN | remember ID TURN conversation|workspace FACT [--kind fact|preference] [--path PATH] [--disabled] | memories ID [--candidates] | memory ID NOTE_ID [--text FACT] [--scope conversation|workspace] [--kind fact|preference] [--enable|--disable] [--path PATH|--clear-paths] | forget ID NOTE_ID [--settings PATH]" +
        "\n       Formlight.Agent.Cli rename ID TITLE|--clear | pin ID | unpin ID | archive ID | restore ID [--settings PATH]" +
        "\n       Formlight.Agent.Cli search QUERY [--conversation ID] [--project ID] [--active-only] [--offset N] [--limit N] [--settings PATH]" +
        "\n       Formlight.Agent.Cli export ID [--format markdown|jsonl] [--settings PATH]" +
        "\n       Formlight.Agent.Cli recording CONVERSATION TURN [--delete] [--settings PATH]" +
        "\n       Formlight.Agent.Cli models PROVIDER_ID [--refresh] [--settings PATH]" +
        "\n       Formlight.Agent.Cli history [--settings PATH] [ID] | history ID --settings PATH\n       Formlight.Agent.Cli providers [--settings PATH]";

    private static readonly JsonSerializerOptions Export = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<TurnStatus>(), new JsonStringEnumConverter<ToolStatus>() }
    };

    /// <summary>Single source of truth for top-level subcommands dispatched to AskCommand.</summary>
    internal static bool Handles(string command)
    {
        return command is "ask" or "edit" or "plan" or "goal" or "question" or "review" or "history"
            or "providers" or "models" or "recording" or "fork" or "remember" or "memories" or "memory"
            or "forget" or "rename" or "pin" or "unpin" or "archive" or "restore" or "search" or "export";
    }

    /// <summary>Write only the final answer to stdout. Diagnostics go to stderr.</summary>
    public async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (args is ["question" or "goal" or "fork" or "remember" or "memories" or "memory" or "forget" or "rename" or "pin" or "unpin" or "archive" or "restore" or "search" or "export", ..])
            return ConversationCommands.Run(args, output, error);
        var providerId = args is ["models", var directoryId, ..] ? directoryId : null;
        var recording = args is ["recording", _, _, ..];
        var delete = recording && args is [_, _, _, "--delete", ..];
        var turnId = Guid.Empty;
        if (recording && Guid.TryParse(args[2], out turnId))
            args = ["history", .. args[(delete ? 4 : 3)..], args[1]];
        var refresh = args is ["models", _, "--refresh", ..];
        if (providerId is not null)
            args = ["providers", .. args[(refresh ? 3 : 2)..]];
        var list = args is ["providers"] or ["providers", "--settings", _];
        if (AskOptions.Parse(list ? ["history", .. args[1..]] : args) is not { } input)
        {
            error.WriteLine(Usage);
            return 2;
        }

        var token = cancellationToken;
        try
        {
            var home = new AgentHome(input.Settings);
            if (recording)
            {
                var conversation = input.Conversation ?? throw new InvalidDataException("Expected conversation ID.");
                if (delete)
                    home.Store.DeleteRecording(conversation, turnId);
                else
                    Replay(home.Store, conversation, turnId, output);
                return 0;
            }
            if (list)
            {
                var registry = home.OpenProviders();
                if (providerId is null)
                {
                    output.WriteLine(JsonSerializer.Serialize(registry.Choices(), Export));
                    return 0;
                }
                var target = registry.SelectProvider(providerId, null)
                    ?? throw new InvalidDataException("Unknown provider.");
                var listing = refresh ? await registry.RefreshAsync(target, modelHttp, token) : registry.CachedDirectory(providerId);
                output.WriteLine(JsonSerializer.Serialize(listing, Export));
                return 0;
            }
            if (input.Question is null)
            {
                WriteHistory(home.Store, input.Conversation, output);
                return 0;
            }
            var providers = home.OpenProviders();
            var previous = input.Conversation is { } id ? home.Store.Recent(id).FirstOrDefault() : null;
            if (input.Service is null && previous?.Target.DirectoryId is not null)
                input = input with { Project = previous.Target.ProjectId };
            if (input.PreviewCommand)
            {
                await using var previewHost = await OpenHostAsync(input, home, providers.ProtectedPaths(), token);
                await using var previewSession = await previewHost.OpenAsync(input.Project, input.Workspace, cancellationToken: token);
                var preview = await CommandTemplates.PreviewAsync(providers, previewSession, input.Question, token);
                error.WriteLine($"Command source: {preview.Source} (preview only)");
                output.WriteLine(preview.Text);
                return 0;
            }
            var settings = providers.SelectProvider(input.Provider, previous?.Model, input.Model, input.Preset)
                ?? throw new InvalidDataException("Unknown provider. Configure one in the Web app or select a valid --provider ID.");
            if (SideQuestion.Parse(input.Question) is { } aside)
            {
                if (input.Review is not null || input.Editing || input.Planning || input.Record || input.Files.Length + input.Images.Length + input.Quotes.Length != 0 ||
                    input.Service is not null || input.Reviewed.HasValue || input.WebProvider is not null)
                {
                    throw new InvalidDataException("请使用 ask 单独发送 /btw，不附带文件、引用、录制或执行选项。");
                }
                providers.VerifyHistoryTransfer(previous?.Model, settings, input.AllowHistoryTransfer);
                var watch = Stopwatch.GetTimestamp();
                var result = await SideQuestion.AskAsync(providers, modelHttp, settings, aside,
                    previous is null ? [] : home.Store.AsideHistory(previous.ConversationId, home.Store.Recent(previous.ConversationId)), input.Effort, token);
                Report(result, Stopwatch.GetElapsedTime(watch), error);
                ReportCosts(error, "Aside", CostSummary.Include(result));
                return WriteAnswer(result, output);
            }
            await using var host = await OpenHostAsync(input, home, providers.ProtectedPaths(), token);
            await using var session = await host.OpenAsync(input.Project, input.Workspace, cancellationToken: token);
            var inputs = new TurnInputs
            {
                WebProvider = input.WebProvider,
                Review = input.Review,
                RulePaths = [.. input.RulePaths],
                Skills = [.. input.Skills]
            };
            var request = new TurnRequest(input.Question, input.Editing, settings, input.Conversation,
                previous?.TurnId, input.Reviewed, input.ConfirmWorkspace, input.Effort, Record: input.Record, Inputs: inputs)
            {
                PreviousReview = previous?.Review?.Target,
                Planning = input.Planning,
                PlanApproval = input.PlanApproval
            };
            var explicitModel = input.Provider is not null || input.Model is not null || input.Preset is not null;
            var routes = request.ResolveRoutes(providers, explicitModel);
            providers.VerifyHistoryTransfer(previous?.Model, routes.Primary.Choice, input.AllowHistoryTransfer);
            var provider = await providers.ConnectRoleAsync(routes, modelHttp, input.Editing, input.AllowHistoryTransfer, token);

            var images = new List<PngInput>();
            foreach (var path in input.Images)
            {
                await using var stream = ReadOnlyFile.OpenRead(path);
                if (stream.Length > PngInput.MaxBytes)
                    throw new InvalidDataException("单张图片不能超过 4 MiB。");
                var bytes = new byte[stream.Length];
                await stream.ReadExactlyAsync(bytes, token);
                images.Add(new PngInput(bytes));
            }
            var attachments = inputs with
            {
                References = [.. input.Files.Select(SourceReference.Parse)],
                Quotes = [.. input.Quotes.Select(q => ConversationCommands.Quote(home.Store, q))],
                Images = [.. images]
            };
            request = request.WithRoutes(routes) with { Inputs = attachments };
            using var run = await AgentRun.CreateAsync(home, providers, session, request, provider, token, webHttp: modelHttp);
            if (input.WebProvider is { } web)
                error.WriteLine($"Web enabled for this turn: {web}. DeepSeek receives search keywords and public URLs.");
            var current = run.Turn.Snapshot;
            error.WriteLine($"Conversation {current.ConversationId:N} | Turn {current.TurnId:N}");
            error.WriteLine($"Model {request.Provider.DisplayName} | Workspace {input.Project}/{input.Workspace} | Request limit {provider.MaxRequests}");
            if (current.Review is { } review)
            {
                error.WriteLine($"Review {review.Description}");
                foreach (var path in review.Included)
                    error.WriteLine($"  Included: {path}");
                foreach (var gap in review.Omitted)
                    error.WriteLine($"  Omitted: {gap}");
            }
            foreach (var label in current.AttachmentLabels)
                error.WriteLine($"  Attachment: {label}");
            foreach (var entry in current.Settings.Where(s => s.Source is "user" or "project" || s.Adjustment is not null))
                error.WriteLine($"  {entry.Name}={entry.Value} ({entry.Source}){(entry.Adjustment is null ? "" : " · " + entry.Adjustment)}");
            var since = Stopwatch.GetTimestamp();
            (int, RequestPhase)? last = null;
            var turn = await run.RunAsync(token, activity: item =>
            {
                if (last == (item.Number, item.Phase) || item.Phase is RequestPhase.Saving or RequestPhase.Validating)
                    return;
                last = (item.Number, item.Phase);
                error.WriteLine($"Request {item.Number}/{item.Limit} | {item.Phase}");
            });
            Report(turn, Stopwatch.GetElapsedTime(since), error);
            if (turn.Changes is { } changes)
            {
                if (changes.Warning is not null)
                    error.WriteLine($"Git: {changes.Warning}");
                foreach (var file in changes.Files)
                {
                    var status = file.Changed switch { true => "changed", false => "existing", _ => "unknown" };
                    var proof = file.VerifiedPatch is { } idValue ? $" | verified patch {idValue}" : "";
                    error.WriteLine($"  Git {file.Before ?? ".."} -> {file.After ?? ".."} {file.Path} | {status}{proof}");
                }
            }
            ReportCosts(error, "Turn", CostSummary.Include(turn));
            if (WebUsage.From(turn) is { } usage)
            {
                error.WriteLine($"Web {usage.Provider} | searches {usage.Searches} | fetches {usage.Fetches} | reused {usage.Reused}" +
                    $" | estimated CNY {usage.EstimatedCny:G29} | unknown {usage.Unknown}");
                foreach (var source in usage.Sources)
                    error.WriteLine($"  {(source.Read ? "Page" : "Summary")} {source.Url}");
            }
            ReportCosts(error, "Conversation", CostSummary.Include(turn, current.PriorCosts));
            foreach (var question in run.Turn.Snapshot.Questions.Where(q => q.Pending))
                error.WriteLine($"Waiting for user: {question.Id} | {question.Text} | options: {string.Join(" / ", question.Options)}");
            if (run.Turn.Snapshot.NeedsReview)
                error.WriteLine("Unverified effects. Inspect history and files before resuming. Do not replay the command.");
            return WriteAnswer(turn, output);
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

    private static int WriteAnswer(TurnResult turn, TextWriter output)
    {
        if (turn.Status == TurnStatus.Completed)
            output.WriteLine(turn.Steps[^1].Text);
        return turn.Status switch
        {
            TurnStatus.Completed => 0,
            TurnStatus.WaitingForUser => 3,
            TurnStatus.Cancelled when turn.StopReason == StopReason.User => 130,
            _ => 1
        };
    }

    private static void Replay(ConversationStore store, Guid id, Guid turnId, TextWriter output)
    {
        var result = store.Recent(id).FirstOrDefault(r => r.TurnId == turnId)?.Result;
        if (result?.Recording is not { } recording)
            throw new InvalidDataException("No recording for this turn.");
        foreach (var (index, request) in recording.Requests.Index())
        {
            var step = result.StepFor(index + 1);
            var diagnostic = result.Diagnostics?.Requests.ElementAtOrDefault(index);
            output.WriteLine(JsonSerializer.Serialize(new
            {
                request = index + 1,
                replay = request.Replay(step),
                result.Status,
                result.StopReason,
                input = diagnostic?.Input,
                usage = result.UsageAt(index + 1),
                transportStarted = diagnostic?.TransportStarted,
                httpStatus = diagnostic?.HttpStatus,
                retry = result.Diagnostics?.Retry is { } wait && wait.AfterRequest == index + 1 ? wait : null,
                accepted = diagnostic?.BatchAccepted,
                dispatched = diagnostic?.Dispatched,
                request.Excerpts,
                request.Events,
                results = step?.Exchanges.Select(e => e.Result.Status)
            }, Export));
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
            var metadata = ConversationMetadata.Empty;
            try { metadata = store.ReadMetadata(turn.ConversationId); }
            catch (InvalidDataException) { }
            output.WriteLine(JsonSerializer.Serialize(new
            {
                turn.ConversationId,
                turn.TurnId,
                turn.Sequence,
                title = metadata.Title ?? store.DerivePromptTitle(turn),
                metadata.Pinned,
                metadata.Archived,
                turn.StartedAt,
                turn.Target,
                turn.Result.Status,
                turn.NeedsReview
            }, Export));
        }
    }

    private static async Task<IWorkspaceHost> OpenHostAsync(AskOptions input, AgentHome home, string[] protectedPaths,
        CancellationToken token)
    {
#if INCLUDE_MINIMCP
        if (input.Service is { } config)
            return await MiniMcp.MiniMcpClient.ConnectLocalAsync(config, token);
#endif

        var workspace = new WorkspaceDefinition(new(input.Workspace), Path.GetFullPath(input.Root!));
        if (home.IsPrivateDirectory(workspace.Root))
            throw new WorkspaceException("Conversation storage overlaps the workspace.");
        var catalog = await home.CreateCatalogAsync([new(new(input.Project), [workspace])], protectedPaths, token);
        return new LocalWorkspaceHost(catalog);
    }

    private static void ReportCosts(TextWriter error, string label, CostSummary costs)
    {
        foreach (var total in costs.Totals)
            error.WriteLine($"{label} {(total.Reported ? "reported" : "estimated")}: {total.Currency} {total.Amount:G29}");
        if (costs.Missing > 0)
            error.WriteLine($"{label} cost unknown for {costs.Missing} request(s).");
    }

    private static void Report(TurnResult turn, TimeSpan elapsed, TextWriter error)
    {
        foreach (var (index, step) in turn.Steps.Index())
        {
            if (step.Compaction is { } checkpoint)
            {
                var scope = checkpoint.ThroughTurn == 0 ? "" : $" turns {checkpoint.FirstTurn}-{checkpoint.ThroughTurn},";
                error.WriteLine($"  {(checkpoint.Manual ? "Manual" : "Automatic")} checkpoint |{scope} " +
                    $"first {checkpoint.ThroughStep} steps of this turn | original estimate {checkpoint.BeforeTokens?.ToString() ?? "over limit"}");
                error.Write(checkpoint.HistoryWarning);
            }
            foreach (var (call, result) in step.Exchanges)
            {
                error.WriteLine($"  {call.Name} {result.Status} | {result.Content.Length} chars{Details(result)}");
                if (call.Name == "commit_patch" && result.Status != ToolStatus.InvalidArguments)
                {
                    if (result.CompactContent is not null)
                        error.WriteLine("    Execution revision verified, committed diff matches preview.");
                    var preview = JsonElement.Parse(call.Arguments).GetProperty("preview_id").GetGuid();
                    var ranges = turn.VisibleDiff(preview, turn.RequestForStep(index));
                    if (!ranges.IsEmpty)
                    {
                        var spans = string.Join(", ", ranges.Select(s => $"[{s.Start},{s.End})"));
                        error.WriteLine($"    Preview sent before commit (UTF-16): {spans} of {ranges[0].Total}.");
                    }
                }
            }
        }
        foreach (var (index, request) in (turn.Diagnostics?.Requests ?? []).Index())
        {
            if (turn.Diagnostics?.Retry is { } wait && wait.AfterRequest == index + 1)
                error.WriteLine($"  Request {index + 1}: {(wait.Kind == "before-send" ? "before send" : "HTTP 429")}, waited {wait.WaitedMs} ms. Retry started: {turn.RequestNumber > wait.AfterRequest}.");
            if (request.Interrupted is { } interrupted)
                error.WriteLine($"  Request {index + 1} stopped in {interrupted.Phase} after {interrupted.ElapsedMs} ms.");
            if (request.Input is not { } input)
                continue;
            foreach (var part in input.Parts.Where(p => p.Origin is not null || p.Source is InputSource.Memory or InputSource.Quote or InputSource.History))
            {
                var note = part.Note is null ? "" : $" | {part.Note}";
                error.WriteLine($"  Request {index + 1} | {part.Origin ?? part.Source.ToString()} | ~{part.Tokens} tokens{note}");
            }
        }
        var usage = turn.TotalUsage() is { } total ? $"{total.Input} in, {total.Output} out" : "unknown";
        error.WriteLine($"Turn {turn.Status} | {turn.RequestNumber} requests | Tokens {usage} | {elapsed.TotalSeconds:F2}s");
        if (turn.Evidence is { } evidence)
        {
            if (evidence.Previews + evidence.Commits + evidence.Checks + evidence.Skipped > 0)
                error.WriteLine($"Evidence: {evidence.Summary()}");
            if (evidence.AnswerOnly is { } reason)
                error.WriteLine($"Answer-only request: {reason}.");
        }
        if (turn.Error is not null)
            error.WriteLine(turn.Error);
        if (turn.StopReason is { } cause)
            error.WriteLine($"Stopped: {cause}" + (turn.TimeoutSeconds is { } seconds ? $" ({seconds}s)" : ""));
        if (turn.Partial is { Text.Length: > 0 })
            error.WriteLine("Incomplete answer saved in conversation history.");
    }

    private static string Details(ToolResult result)
    {
        if (!result.Content.StartsWith('{'))
            return "";
        JsonElement data;
        try { data = JsonElement.Parse(result.Content); }
        catch (JsonException) { return ""; }
        List<string> info = [];
        if (Property(data, "outcome") is { ValueKind: JsonValueKind.String } outcome)
            info.Add(outcome.GetString()!);
        Add(data, "callId", "call");
        Add(Property(data, "patch"), "changeId", "change");
        var body = Property(data, "data");
        if (body.ValueKind == JsonValueKind.Object)
        {
            if (Property(body, "dryRun") is { ValueKind: JsonValueKind.True or JsonValueKind.False } preview)
            {
                info.Add(preview.GetBoolean() ? "preview" : "commit");
                var commit = Property(body, "commit");
                if (Property(commit, "state") is { ValueKind: JsonValueKind.String } state)
                    info.Add(state.GetString()!);
                Add(commit, "runId", "run");
                Add(commit, "changeId", "change");
            }
            if (Property(body, "path") is { ValueKind: JsonValueKind.String } path)
            {
                info.Add(path.GetRawText());
                if (Property(body, "startLine") is { ValueKind: JsonValueKind.Number } start &&
                    Property(body, "endLine") is { ValueKind: JsonValueKind.Number } end)
                {
                    info.Add($"lines {start}-{end}");
                }
            }
            Add(body, "exitCode", "exit");
            var truncated = Property(body, "truncated");
            if (truncated.ValueKind == JsonValueKind.Undefined)
                truncated = Property(body, "outputTruncated");
            if (truncated.ValueKind is JsonValueKind.True or JsonValueKind.False)
                info.Add($"truncated={truncated.GetBoolean()}");
            if (Property(body, "captureIncomplete") is { ValueKind: JsonValueKind.True or JsonValueKind.False } incomplete)
                info.Add($"captureIncomplete={incomplete.GetBoolean()}");
            if (Property(body, "outputId") is { ValueKind: JsonValueKind.String } source)
            {
                info.Add($"source={source}");
                if (Property(body, "field") is { ValueKind: JsonValueKind.String } field &&
                    Property(body, "start") is { ValueKind: JsonValueKind.Number } start &&
                    Property(body, "end") is { ValueKind: JsonValueKind.Number } end)
                {
                    info.Add($"{field} [{start},{end})");
                }
            }
        }
        return info.Count == 0 ? "" : " | " + string.Join(' ', info);

        void Add(JsonElement element, string name, string label)
        {
            var value = Property(element, name);
            if (value.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Object or JsonValueKind.Array))
                info.Add($"{label}={value}");
        }

        static JsonElement Property(JsonElement element, string name)
        {
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;
        }
    }
}
