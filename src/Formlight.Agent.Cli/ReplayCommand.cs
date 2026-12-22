using Formlight.Agent.Core;

namespace Formlight.Agent.Cli;

/// <summary>Command-line entry point for deterministic offline examples.</summary>
public static class ReplayCommand
{
    private const string Usage = "Usage: Formlight.Agent.Cli --replay CompleteCall|MixedBatch\n" + AskCommand.Usage;

    /// <summary>Returns 0 for success, 2 for usage errors, 130 for cancellation and 1 for a failed replay.</summary>
    public static async Task<int> RunAsync(
        string[] args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (args is ["--help"] or ["-h"])
        {
            output.WriteLine(Usage);
            return 0;
        }
        if (args is not ["--replay", "CompleteCall" or "MixedBatch"])
        {
            error.WriteLine(Usage);
            return 2;
        }

        var files = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["guide.txt"] = ["Before release", "Run the offline checks.", "End of guide"],
            ["notes.txt"] = ["Keep the test log."]
        };
        var mixed = args[1] == "MixedBatch";
        var prompt = mixed
            ? "Check the guide, draft and notes for release instructions."
            : "What is the second line of the release guide?";
        var loop = new AgentLoop(new ScriptedModel(mixed), [new MemoryFileReader(files)]);
        output.WriteLine($"[{args[1]}] {prompt}");
        var turn = await loop.RunAsync(prompt, cancellationToken);
        foreach (var step in turn.Steps)
        {
            output.WriteLine(step.Text);
            foreach (var (call, result) in step.Exchanges)
                output.WriteLine($"  {call.Name} [{call.Id}] {result.Status} — {result.Content}");
        }

        output.WriteLine($"Turn {turn.Status} (model requests: {turn.RequestNumber})");
        if (turn.Error is not null)
            error.WriteLine(turn.Error);
        return turn.Status switch
        {
            TurnStatus.Completed => 0,
            TurnStatus.Cancelled => 130,
            _ => 1
        };
    }
}
