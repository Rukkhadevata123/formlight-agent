using Formlight.Agent.Checks;

if (args is ["--browser-fixture", var port])
{
    await ProviderChecks.ServeAsync(port);
    return 0;
}
if (args is ["--crash-probe"])
{
    await ConversationChecks.CrashProbe();
    return 1;
}
if (args is ["--minimcp", var cli])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    await MiniMcpChecks.RunAsync(Path.GetFullPath(cli), deadline.Token);
    return 0;
}
if (args is ["--local"] or ["--folio", _])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(150));
    if (args.Length == 1)
        await LocalChecks.RunAsync(deadline.Token);
    else
        await LocalChecks.FolioAsync(Path.GetFullPath(args[1]), deadline.Token);
    return 0;
}
if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: Formlight.Agent.Checks [--local | --folio PATH | --minimcp <path to minimcp.dll>]");
    return 2;
}

(string Name, Func<Task> Run)[] checks =
[
    (nameof(MarkdownChecks.Markdown), MarkdownChecks.Markdown),
    (nameof(ProviderChecks.SharedCatalog), ProviderChecks.SharedCatalog),
    (nameof(ConversationChecks.Steering), ConversationChecks.Steering),
    (nameof(ConversationChecks.ReadDuringCheckpoint), ConversationChecks.ReadDuringCheckpoint),
    (nameof(ConversationChecks.BoundedHistory), ConversationChecks.BoundedHistory),
    (nameof(ConversationChecks.RestartAfterWrite), ConversationChecks.RestartAfterWrite),
    (nameof(ReplayChecks.CompleteCall), ReplayChecks.CompleteCall),
    (nameof(ReplayChecks.InterruptedCall), ReplayChecks.InterruptedCall),
    (nameof(ReplayChecks.InvalidBatch), ReplayChecks.InvalidBatch),
    (nameof(ReplayChecks.CancelledCall), ReplayChecks.CancelledCall),
    (nameof(ReplayChecks.MixedBatch), ReplayChecks.MixedBatch),
    (nameof(ReplayChecks.RequestLimit), ReplayChecks.RequestLimit),
    (nameof(ReplayChecks.CliExamples), ReplayChecks.CliExamples),
    (nameof(ResponsesChecks.ResponsesRoundTrip), ResponsesChecks.ResponsesRoundTrip),
    (nameof(ResponsesChecks.FinalRequestIsAnswerOnly), ResponsesChecks.FinalRequestIsAnswerOnly),
    (nameof(ResponsesChecks.IncompleteAnswer), ResponsesChecks.IncompleteAnswer),
    (nameof(ResponsesChecks.ResponsesBounds), ResponsesChecks.ResponsesBounds),
    (nameof(ResponsesChecks.ResponsesStopBeforeDispatch), ResponsesChecks.ResponsesStopBeforeDispatch)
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
