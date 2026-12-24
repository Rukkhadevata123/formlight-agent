using System.Text.Json;
using System.Text.Json.Serialization;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Models;

namespace Formlight.Agent.Cli;

internal static class ConversationCommands
{
    private static readonly JsonSerializerOptions OutputJson = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<HistorySnippetKind>() }
    };

    internal static ConversationQuote Quote(ConversationStore store, string specification)
    {
        var fields = specification.Split(':');
        if (fields.Length < 3 || !Guid.TryParse(fields[0], out var id) || !int.TryParse(fields[1], out var sequence))
            throw new InvalidDataException("Expected --quote ID:TURN:answer|prompt[:FIRST-LAST] or ID:TURN:tool:CALL_ID[:FIRST-LAST].");

        var turn = store.At(id, sequence);
        if (fields[2] is "answer" or "prompt")
        {
            if (fields.Length > 4)
                throw new InvalidDataException("Expected --quote ID:TURN:answer|prompt[:FIRST-LAST].");
            var kind = fields[2] == "answer" ? QuoteKind.Answer : QuoteKind.Prompt;
            if (fields.Length == 3)
                return ConversationQuote.Select(turn, kind);
            var (first, last) = ParseRange(fields[3]);
            return ConversationQuote.Select(turn, kind, first - 1, last);
        }

        if (fields[2] == "tool" && fields.Length is 4 or 5 && !string.IsNullOrWhiteSpace(fields[3]))
        {
            var callId = fields[3];
            if (fields.Length == 4)
                return ConversationQuote.Select(turn, QuoteKind.ToolResult, callId: callId);
            var (first, last) = ParseRange(fields[4]);
            return ConversationQuote.Select(turn, QuoteKind.ToolResult, first - 1, last, callId: callId);
        }

        throw new InvalidDataException("Expected --quote ID:TURN:answer|prompt[:FIRST-LAST] or ID:TURN:tool:CALL_ID[:FIRST-LAST].");
    }

    private static void WriteGoal(TaskPlan? plan, TextWriter output)
    {
        if (plan is null)
        {
            output.WriteLine("null");
            return;
        }
        output.WriteLine(JsonSerializer.Serialize(new
        {
            plan.Version,
            plan.Status,
            plan.Goal,
            plan.Acceptance,
            plan.Steps,
            plan.RemainingRequests,
            plan.Stop,
            plan.Scope.ProjectId,
            plan.Scope.WorkspaceId,
            plan.Scope.Branch,
            plan.Scope.Commit
        }, OutputJson));
    }

    internal static int Run(string[] args, TextWriter output, TextWriter error)
    {
        var path = ProviderCatalog.DefaultPath;
        if (args is [.., "--settings", var settings])
        {
            path = settings;
            args = args[..^2];
        }
        try
        {
            var store = new AgentHome(path).Store;
            if (args is ["search", var query, .. var rest])
                return RunSearch(store, query, rest, output, error);

            if (args.Length >= 2 && Guid.TryParse(args[1], out var id))
            {
                switch (args)
                {
                    case ["question", _]:
                        output.WriteLine(JsonSerializer.Serialize(store.Recent(id).First().Questions, OutputJson));
                        return 0;
                    case ["question", _, var origin, var question, "answer", var answer] when Guid.TryParse(origin, out var turnId) && Guid.TryParse(question, out var questionId):
                        output.WriteLine(JsonSerializer.Serialize(store.ResolveQuestion(id, turnId, questionId, answer).Questions, OutputJson));
                        return 0;
                    case ["question", _, var origin, var question, "cancel"] when Guid.TryParse(origin, out var turnId) && Guid.TryParse(question, out var questionId):
                        output.WriteLine(JsonSerializer.Serialize(store.ResolveQuestion(id, turnId, questionId, null).Questions, OutputJson));
                        return 0;
                    case ["goal", _]:
                        WriteGoal(store.Recent(id).First().Plan, output);
                        return 0;
                    case ["goal", _, "pause" or "clear", var version] when Guid.TryParse(version, out var planVersion):
                        var goalTurn = store.Recent(id).First();
                        var changed = store.ChangePlan(id, goalTurn.TurnId, planVersion,
                            args[2] == "pause" ? PlanStatus.Paused : PlanStatus.Cleared);
                        WriteGoal(changed.Plan, output);
                        return 0;
                    case ["fork", _, var number] when int.TryParse(number, out var sequence):
                        output.WriteLine(store.Fork(store.At(id, sequence).Location).ConversationId);
                        return 0;
                    case ["remember", _, var position, "conversation" or "workspace", var text, .. var rememberFlags] when int.TryParse(position, out var index):
                        return RunRemember(store, id, index, args[3], text, rememberFlags, output, error);
                    case ["memories", _]:
                        var target = store.At(id, 1).Target;
                        var notes = store.Memories(id, target, () => error.WriteLine("Skipped an unverifiable memory file."));
                        output.WriteLine(JsonSerializer.Serialize(notes, OutputJson));
                        return 0;
                    case ["memories", _, "--candidates"]:
                        var latest = store.Recent(id).First();
                        var existing = store.Memories(id, latest.Target, () => error.WriteLine("Skipped an unverifiable memory file."));
                        var policyPropose = new AgentHome(path).OpenProviders().Harness().Preview(null).ProposeMemories;
                        var proposals = MemoryCandidates.Extract(latest, existing, policyPropose);
                        output.WriteLine(JsonSerializer.Serialize(proposals, OutputJson));
                        return 0;
                    case ["memory", _, var noteId, .. var updateFlags] when Guid.TryParse(noteId, out var key):
                        return RunUpdateMemory(store, id, key, updateFlags, output, error);
                    case ["forget", _, var note] when Guid.TryParse(note, out var key):
                        store.Forget(id, key);
                        return 0;
                    case ["rename", _, "--clear"]:
                        output.WriteLine(JsonSerializer.Serialize(store.Rename(id, store.ReadMetadata(id).Version, null), OutputJson));
                        return 0;
                    case ["rename", _, var title]:
                        output.WriteLine(JsonSerializer.Serialize(store.Rename(id, store.ReadMetadata(id).Version, title), OutputJson));
                        return 0;
                    case ["pin", _]:
                        output.WriteLine(JsonSerializer.Serialize(store.SetPinned(id, store.ReadMetadata(id).Version, true), OutputJson));
                        return 0;
                    case ["unpin", _]:
                        output.WriteLine(JsonSerializer.Serialize(store.SetPinned(id, store.ReadMetadata(id).Version, false), OutputJson));
                        return 0;
                    case ["archive", _]:
                        output.WriteLine(JsonSerializer.Serialize(store.SetArchived(id, store.ReadMetadata(id).Version, true), OutputJson));
                        return 0;
                    case ["restore", _]:
                        output.WriteLine(JsonSerializer.Serialize(store.SetArchived(id, store.ReadMetadata(id).Version, false), OutputJson));
                        return 0;
                    case ["export", _]:
                    case ["export", _, "--format", "markdown" or "md" or "jsonl"]:
                        var format = args.Length == 4 && args[3] == "jsonl" ? ExportFormat.Jsonl : ExportFormat.Markdown;
                        output.Write(store.ExportConversation(id, format).Content);
                        return 0;
                }
            }
            error.WriteLine(AskCommand.Usage);
            return 2;
        }
        catch (InvalidDataException problem)
        {
            error.WriteLine(problem.Message);
            return 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            error.WriteLine("Cannot access conversation data.");
            return 1;
        }
    }

    private static int RunRemember(ConversationStore store, Guid id, int sequence, string scopeName, string text,
        string[] flags, TextWriter output, TextWriter error)
    {
        var scope = scopeName == "workspace" ? MemoryScope.Workspace : MemoryScope.Conversation;
        var kind = MemoryKind.Fact;
        var enabled = true;
        List<string> paths = [];
        for (var i = 0; i < flags.Length; i++)
        {
            switch (flags[i])
            {
                case "--kind" when i + 1 < flags.Length && TryParseKind(flags[i + 1], out var parsedKind):
                    kind = parsedKind;
                    i++;
                    break;
                case "--path" when i + 1 < flags.Length:
                    paths.Add(flags[++i]);
                    break;
                case "--disabled":
                    enabled = false;
                    break;
                default:
                    error.WriteLine(AskCommand.Usage);
                    return 2;
            }
        }
        var saved = store.Remember(store.At(id, sequence).Location, scope, text, kind, paths, enabled: enabled);
        output.WriteLine(saved.Id);
        return 0;
    }

    private static int RunUpdateMemory(ConversationStore store, Guid id, Guid noteId, string[] flags, TextWriter output, TextWriter error)
    {
        if (flags.Length == 0)
        {
            error.WriteLine(AskCommand.Usage);
            return 2;
        }
        string? text = null;
        MemoryScope? scope = null;
        MemoryKind? kind = null;
        bool? enabled = null;
        List<string>? paths = null;
        for (var i = 0; i < flags.Length; i++)
        {
            switch (flags[i])
            {
                case "--text" when i + 1 < flags.Length:
                    text = flags[++i];
                    break;
                case "--scope" when i + 1 < flags.Length && flags[i + 1] is "conversation" or "workspace":
                    scope = flags[++i] == "workspace" ? MemoryScope.Workspace : MemoryScope.Conversation;
                    break;
                case "--kind" when i + 1 < flags.Length && TryParseKind(flags[i + 1], out var parsedKind):
                    kind = parsedKind;
                    i++;
                    break;
                case "--enable" when enabled is null:
                    enabled = true;
                    break;
                case "--disable" when enabled is null:
                    enabled = false;
                    break;
                case "--path" when i + 1 < flags.Length:
                    paths ??= [];
                    paths.Add(flags[++i]);
                    break;
                case "--clear-paths":
                    paths = [];
                    break;
                default:
                    error.WriteLine(AskCommand.Usage);
                    return 2;
            }
        }
        var updated = store.UpdateMemory(id, noteId, new(
            Text: text,
            Scope: scope,
            Kind: kind,
            Enabled: enabled,
            Paths: paths is null ? null : [.. paths]));
        output.WriteLine(JsonSerializer.Serialize(updated, OutputJson));
        return 0;
    }

    private static bool TryParseKind(string value, out MemoryKind kind)
    {
        if (value.Equals("fact", StringComparison.OrdinalIgnoreCase))
        {
            kind = MemoryKind.Fact;
            return true;
        }
        if (value.Equals("preference", StringComparison.OrdinalIgnoreCase))
        {
            kind = MemoryKind.Preference;
            return true;
        }
        kind = default;
        return false;
    }

    private static int RunSearch(ConversationStore store, string query, string[] rest, TextWriter output, TextWriter error)
    {
        Guid? conversation = null;
        string? project = null;
        var includeArchived = true;
        var offset = 0;
        var limit = 20;

        for (var i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--conversation" when i + 1 < rest.Length && Guid.TryParse(rest[i + 1], out var convId):
                    conversation = convId;
                    i++;
                    break;
                case "--project" when i + 1 < rest.Length:
                    project = rest[++i];
                    break;
                case "--active-only":
                    includeArchived = false;
                    break;
                case "--offset" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out var parsedOffset):
                    offset = parsedOffset;
                    i++;
                    break;
                case "--limit" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out var parsedLimit):
                    limit = parsedLimit;
                    i++;
                    break;
                default:
                    error.WriteLine(AskCommand.Usage);
                    return 2;
            }
        }

        var scope = new HistorySearchScope
        {
            ConversationId = conversation,
            ProjectId = project,
            IncludeArchived = includeArchived
        };
        var page = store.SearchHistory(new HistorySearchQuery(query, scope, offset, limit));
        output.WriteLine(JsonSerializer.Serialize(page, OutputJson));
        return 0;
    }

    private static (int First, int Last) ParseRange(string value)
    {
        var range = value.Split('-');
        return range.Length == 2 && int.TryParse(range[0], out var first) && int.TryParse(range[1], out var last) && first > 0
            ? (first, last)
            : throw new InvalidDataException("Expected a one-based character range.");
    }
}
