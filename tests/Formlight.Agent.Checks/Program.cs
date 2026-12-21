using Formlight.Agent.Checks;

(string Name, Func<Task> Run)[] checks =
[
    (nameof(ReplayChecks.CompleteCall), ReplayChecks.CompleteCall),
    (nameof(ReplayChecks.InterruptedCall), ReplayChecks.InterruptedCall),
    (nameof(ReplayChecks.InvalidBatch), ReplayChecks.InvalidBatch),
    (nameof(ReplayChecks.CancelledCall), ReplayChecks.CancelledCall),
    (nameof(ReplayChecks.MixedBatch), ReplayChecks.MixedBatch),
    (nameof(ReplayChecks.RequestLimit), ReplayChecks.RequestLimit),
    (nameof(ReplayChecks.CliExamples), ReplayChecks.CliExamples)
];

foreach (var (name, run) in checks)
{
    try
    {
        await run().WaitAsync(TimeSpan.FromSeconds(10));
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"FAIL {name} — {error}");
        return 1;
    }
}
Console.WriteLine($"{checks.Length} checks passed.");
return 0;
