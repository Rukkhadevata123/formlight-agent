global using Formlight.Agent.Checks.Fixtures;
global using static Formlight.Agent.Checks.Fixtures.CheckAssert;
global using static Formlight.Agent.Checks.Fixtures.ReplayFixture;
using Formlight.Agent.Checks;
using Formlight.Agent.Checks.Integration;

if (args is ["--crash-job"])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await JobFailureChecks.CrashAsync(deadline.Token);
    return 1;
}
if (args is ["--build-gate"])
{
    await JobChecks.GateAsync();
    return 0;
}
if (args is ["--jobs"] or ["--long-build"])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
    await JobChecks.BuildAsync(args[0] == "--long-build", deadline.Token);
    if (args[0] == "--jobs")
    {
        await JobFailureChecks.RunAsync(deadline.Token);
        await JobFailureChecks.RestartAsync(deadline.Token);
    }
    return 0;
}
if (args is ["--browser-fixture", var port])
{
    await BrowserFixture.ServeAsync(port);
    return 0;
}
if (args is ["--crash-probe"])
{
    await ConversationChecks.CrashProbe();
    return 1;
}
if (args is ["--minimcp" or "--minimcp-legacy", var cli])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    await MiniMcpChecks.RunAsync(Path.GetFullPath(cli), args[0] == "--minimcp-legacy", deadline.Token);
    return 0;
}
if (args is ["--geometry"] or ["--geometry", _])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    await GeometryChecks.RunAsync(args.Length == 2 ? Path.GetFullPath(args[1]) : null, deadline.Token);
    return 0;
}
if (args is ["--local"] or ["--folio", _] or ["--evaluate"])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(150));
    if (args[0] == "--evaluate")
        await BudgetEvaluation.RunAsync(deadline.Token);
    else if (args.Length == 1)
        await LocalChecks.RunAsync(deadline.Token);
    else
        await LocalChecks.FolioAsync(Path.GetFullPath(args[1]), deadline.Token);
    return 0;
}
if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: Formlight.Agent.Checks [--local | --evaluate | --jobs | --long-build | --geometry [BUILD_DIR] | --folio PATH | --minimcp PATH | --minimcp-legacy PATH]");
    return 2;
}

(string Name, Func<GitChecks, Task> Run)[] gitChecks =
[
    (nameof(GitChecks.ConcurrentReviewAdmission), git => git.ConcurrentReviewAdmission()),
    (nameof(GitChecks.ShutdownDuringAdmission), git => git.ShutdownDuringAdmission()),
    (nameof(GitChecks.CancelDuringGitInspection), git => git.CancelDuringGitInspection()),
    (nameof(GitChecks.ReviewComparisons), git => git.ReviewComparisons()),
    (nameof(GitChecks.ReviewBoundaries), git => git.ReviewBoundaries()),
    (nameof(GitChecks.ReviewPathScope), git => git.ReviewPathScope()),
    (nameof(GitChecks.ReviewReplacement), git => git.ReviewReplacement()),
    (nameof(GitChecks.ReviewUnverifiedWorktree), git => git.ReviewUnverifiedWorktree()),
    (nameof(GitChecks.GitAttribution), git => git.GitAttribution())
];

(string Name, Func<Task> Run)[] checks =
[
    (nameof(RecoveryChecks.ReadCheckpoints), RecoveryChecks.ReadCheckpoints),
    (nameof(RecoveryChecks.FailedAdmission), RecoveryChecks.FailedAdmission),
    (nameof(RecoveryChecks.FailedPublication), RecoveryChecks.FailedPublication),
    (nameof(RecoveryChecks.IsolatedNotes), RecoveryChecks.IsolatedNotes),
    (nameof(RecoveryChecks.LatestConstraint), RecoveryChecks.LatestConstraint),
    (nameof(MarkdownChecks.Markdown), MarkdownChecks.Markdown),
    (nameof(PresentationChecks.UsageCoverage), PresentationChecks.UsageCoverage),
    (nameof(PresentationChecks.DraftDelivery), PresentationChecks.DraftDelivery),
    (nameof(PresentationChecks.EarlierHistory), PresentationChecks.EarlierHistory),
    (nameof(ReliabilityChecks.RepeatedRejection), ReliabilityChecks.RepeatedRejection),
    (nameof(ReliabilityChecks.FinishAtBoundary), ReliabilityChecks.FinishAtBoundary),
    (nameof(ReliabilityChecks.LateSteering), ReliabilityChecks.LateSteering),
    (nameof(ReliabilityChecks.StreamDrain), ReliabilityChecks.StreamDrain),
    (nameof(ReliabilityChecks.RejectedBatchSummary), ReliabilityChecks.RejectedBatchSummary),
    (nameof(ReliabilityChecks.CorrectOutputId), ReliabilityChecks.CorrectOutputId),
    (nameof(ReliabilityChecks.RejectedUsage), ReliabilityChecks.RejectedUsage),
    (nameof(ReliabilityChecks.HistoryPages), ReliabilityChecks.HistoryPages),
    (nameof(ConversationFeatureChecks.AsideIsolation), ConversationFeatureChecks.AsideIsolation),
    (nameof(ConversationFeatureChecks.BranchAndQuote), ConversationFeatureChecks.BranchAndQuote),
    (nameof(ConversationFeatureChecks.ConversationCli), ConversationFeatureChecks.ConversationCli),
    (nameof(ConversationFeatureChecks.ExplicitMemory), ConversationFeatureChecks.ExplicitMemory),
    (nameof(AttachmentChecks.SourceBoundaries), AttachmentChecks.SourceBoundaries),
    (nameof(AttachmentChecks.AttachmentAdmission), AttachmentChecks.AttachmentAdmission),
    (nameof(AttachmentChecks.AttachmentRequests), AttachmentChecks.AttachmentRequests),
    (nameof(AttachmentChecks.AttachmentCompaction), AttachmentChecks.AttachmentCompaction),
    (nameof(ProviderChecks.SharedCatalog), ProviderChecks.SharedCatalog),
    (nameof(HarnessChecks.HarnessLayers), HarnessChecks.HarnessLayers),
    (nameof(HarnessChecks.HarnessAdmission), HarnessChecks.HarnessAdmission),
    (nameof(HarnessChecks.CompactionSettings), HarnessChecks.CompactionSettings),
    (nameof(HarnessChecks.ExpandedHistory), HarnessChecks.ExpandedHistory),
    (nameof(SelectionChecks.ModelSelection), SelectionChecks.ModelSelection),
    (nameof(ModelChecks.Discovery), ModelChecks.Discovery),
    (nameof(ModelChecks.PresetsAndCosts), ModelChecks.PresetsAndCosts),
    (nameof(SelectionChecks.WorkspaceSelection), SelectionChecks.WorkspaceSelection),
    (nameof(HostingChecks.TurnOwnership), HostingChecks.TurnOwnership),
    (nameof(GuidanceChecks.ProjectGuidance), GuidanceChecks.ProjectGuidance),
    (nameof(GuidanceChecks.SkillBoundaries), GuidanceChecks.SkillBoundaries),
    (nameof(GuidanceChecks.GuidanceBudget), GuidanceChecks.GuidanceBudget),
    (nameof(GuidanceChecks.SkillPages), GuidanceChecks.SkillPages),
    (nameof(ConversationChecks.Steering), ConversationChecks.Steering),
    (nameof(ProgressChecks.RepeatedReads), ProgressChecks.RepeatedReads),
    (nameof(ConversationChecks.FinalRequestSteering), ConversationChecks.FinalRequestSteering),
    (nameof(ConversationChecks.CancelledDraft), ConversationChecks.CancelledDraft),
    (nameof(DeadlineChecks.Deadlines), DeadlineChecks.Deadlines),
    (nameof(DeadlineChecks.ProviderTimeout), DeadlineChecks.ProviderTimeout),
    (nameof(ConversationChecks.PendingMessages), ConversationChecks.PendingMessages),
    (nameof(ConversationChecks.UnconfirmedCancellation), ConversationChecks.UnconfirmedCancellation),
    (nameof(DeskChecks.QueuedMessages), DeskChecks.QueuedMessages),
    (nameof(DeskChecks.PausedQueue), DeskChecks.PausedQueue),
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
    (nameof(RecordingChecks.RecordAndReplay), RecordingChecks.RecordAndReplay),
    (nameof(ResponsesChecks.RequestMeasurements), ResponsesChecks.RequestMeasurements),
    (nameof(ResponsesChecks.ChangedDiffIsEvidence), ResponsesChecks.ChangedDiffIsEvidence),
    (nameof(ResponsesChecks.LargePatchSummary), ResponsesChecks.LargePatchSummary),
    (nameof(OutputChecks.RecoverLog), OutputChecks.RecoverLog),
    (nameof(OutputChecks.PageLimits), OutputChecks.PageLimits),
    (nameof(OutputChecks.PartialPreview), OutputChecks.PartialPreview),
    (nameof(EditingChecks.PatchHistory), EditingChecks.PatchHistory),
    (nameof(CompactionChecks.Manual), CompactionChecks.Manual),
    (nameof(CompactionChecks.Automatic), CompactionChecks.Automatic),
    (nameof(CompactionChecks.Interruptions), CompactionChecks.Interruptions),
    (nameof(CompactionChecks.Overflow), CompactionChecks.Overflow),
    (nameof(CompactionChecks.RetainedBatch), CompactionChecks.RetainedBatch),
    (nameof(ResponsesChecks.FinalRequestIsAnswerOnly), ResponsesChecks.FinalRequestIsAnswerOnly),
    (nameof(ResponsesChecks.IncompleteAnswer), ResponsesChecks.IncompleteAnswer),
    (nameof(ResponsesChecks.ResponsesBounds), ResponsesChecks.ResponsesBounds),
    (nameof(ResponsesChecks.ResponsesStopBeforeDispatch), ResponsesChecks.ResponsesStopBeforeDispatch)
];

foreach (var (name, run) in gitChecks)
{
    // Real Git and CLI processes must see cancellation and finish cleanup before their fixture disappears.
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    if (!await CheckAsync(name, () => run(new GitChecks(deadline.Token))))
        return 1;
}
foreach (var (name, run) in checks)
{
    if (!await CheckAsync(name, () => run().WaitAsync(TimeSpan.FromSeconds(10))))
        return 1;
}
Console.WriteLine($"{gitChecks.Length + checks.Length} checks passed.");
return 0;

static async Task<bool> CheckAsync(string name, Func<Task> run)
{
    try
    {
        await run();
        Console.WriteLine($"PASS {name}");
        return true;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"FAIL {name} — {error}");
        return false;
    }
}
