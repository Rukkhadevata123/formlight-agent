using System.Runtime.CompilerServices;
using Formlight.Agent.Core;

namespace Formlight.Agent.Cli;

internal sealed class ScriptedModel(bool mixed) : IModelClient
{
    public async IAsyncEnumerable<ModelEvent> StreamAsync(
        ModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Number == 1)
        {
            yield return new TextDelta("Checking the release guide.");
            yield return new CallStarted("guide", "read_file");
            yield return new ArgumentsDelta("guide", """{"path":"guide.txt","start_""");
            yield return new ArgumentsDelta("guide", """line":2,"end_line":2}""");
            yield return new CallCompleted("guide");

            if (mixed)
            {
                yield return new CallStarted("draft", "read_file");
                yield return new ArgumentsDelta("draft", """{"path":"draft.txt"}""");
                yield return new CallCompleted("draft");
                yield return new CallStarted("notes", "read_file");
                yield return new ArgumentsDelta("notes", """{"path":"notes.txt"}""");
                yield return new CallCompleted("notes");
            }
        }
        else
        {
            var results = request.History.Single().Exchanges;
            if (results.Length != (mixed ? 3 : 1))
                throw new InvalidDataException("Unexpected result count in follow-up request.");

            var guide = Require(results[0], "guide", ToolStatus.Completed, "Run the offline checks.");
            var answer = $"guide.txt:2 — {guide}";
            if (mixed)
            {
                var missing = Require(results[1], "draft", ToolStatus.Failed, "File not found: draft.txt");
                var notes = Require(results[2], "notes", ToolStatus.Completed, "Keep the test log.");
                answer += $" {missing}. notes.txt:1 — {notes}";
            }
            yield return new TextDelta(answer);
        }

        yield return new ResponseCompleted();
    }

    private static string Require(ToolExchange item, string id, ToolStatus status, string expected)
    {
        return item.Call.Id == id && item.Result.Status == status && item.Result.Content == expected
            ? item.Result.Content
            : throw new InvalidDataException($"Incorrect result for '{id}' in follow-up request.");
    }
}
