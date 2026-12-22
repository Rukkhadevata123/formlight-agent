using System.Runtime.CompilerServices;
using System.Text.Json;
using Formlight.Agent.Cli;
using Formlight.Agent.Core;

namespace Formlight.Agent.Checks;

internal static class ReplayFixture
{
    internal static string ProfileJson(object settings)
    {
        return JsonSerializer.Serialize(new { defaultProvider = "fixture", providers = new { fixture = settings } });
    }

    internal static ModelEvent[] Call(string id, string json, string name = "read_file")
    {
        return [new CallStarted(id, name), new ArgumentsDelta(id, json), new CallCompleted(id)];
    }

    internal static void Expect(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

internal sealed class RecordingModel(params ModelEvent[][] responses) : IModelClient
{
    internal List<ModelRequest> Requests { get; } = [];

    public async IAsyncEnumerable<ModelEvent> StreamAsync(
        ModelRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var index = Requests.Count;
        if (index >= responses.Length)
            throw new InvalidOperationException($"Unexpected model request {request.Number}.");
        Requests.Add(request);
        foreach (var update in responses[index])
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return update;
        }
    }
}

// Count actual executions separately from preparation, including failed reads.
internal sealed class RecordingReader : IAgentTool
{
    private readonly MemoryFileReader _reader = new(new Dictionary<string, string[]>
    {
        ["first"] = ["alpha", "第二行", "omega"],
        ["last"] = ["third result"]
    });

    internal List<string> Started { get; } = [];
    internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool ObservedCancellation { get; private set; }
    public ToolDefinition Definition => _reader.Definition;

    public ToolOperation Prepare(JsonElement arguments)
    {
        var read = _reader.Prepare(arguments);
        var path = arguments.GetProperty("path").GetString()!;
        return async (call, token) =>
        {
            Started.Add(path);
            if (path == "blocked")
            {
                Entered.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    ObservedCancellation = true;
                    throw;
                }
            }
            return path == "io-error" ? throw new IOException("Read error.") : await read(call, token);
        };
    }
}
