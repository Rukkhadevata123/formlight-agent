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
                    case ["fork", _, var number] when int.TryParse(number, out var sequence):
                        output.WriteLine(store.Fork(store.At(id, sequence).Location).ConversationId);
                        return 0;
                    case ["remember", _, var position, "conversation" or "workspace", var text] when int.TryParse(position, out var index):
                        var scope = args[3] == "workspace" ? MemoryScope.Workspace : MemoryScope.Conversation;
                        output.WriteLine(store.Remember(store.At(id, index).Location, scope, text).Id);
                        return 0;
                    case ["memories", _]:
                        var target = store.At(id, 1).Target;
                        var notes = store.Memories(id, target, () => error.WriteLine("Skipped an unverifiable memory file."));
                        output.WriteLine(JsonSerializer.Serialize(notes, OutputJson));
                        return 0;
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
