using System.Text.Json;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Models;

namespace Formlight.Agent.Cli;

internal static class ConversationCommands
{
    internal static ConversationQuote Quote(ConversationStore store, string specification)
    {
        var fields = specification.Split(':');
        if (fields.Length is < 3 or > 4 || !Guid.TryParse(fields[0], out var id) || !int.TryParse(fields[1], out var sequence)
            || fields[2] is not ("answer" or "prompt"))
        {
            throw new InvalidDataException("Expected --quote ID:TURN:answer|prompt[:FIRST-LAST].");
        }
        var turn = store.At(id, sequence);
        var answer = fields[2] == "answer";
        if (fields.Length == 3)
            return ConversationQuote.Select(turn, answer);
        var range = fields[3].Split('-');
        return range.Length == 2 && int.TryParse(range[0], out var first) && int.TryParse(range[1], out var last) && first > 0
            ? ConversationQuote.Select(turn, answer, first - 1, last)
            : throw new InvalidDataException("Expected a one-based character range.");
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
                        output.WriteLine(JsonSerializer.Serialize(notes, JsonSerializerOptions.Web));
                        return 0;
                    case ["forget", _, var note] when Guid.TryParse(note, out var key):
                        store.Forget(id, key);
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
}
