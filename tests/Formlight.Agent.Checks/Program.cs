global using Formlight.Agent.Checks.Fixtures;
global using static Formlight.Agent.Checks.Fixtures.CheckAssert;
global using static Formlight.Agent.Checks.Fixtures.ReplayFixture;
using System.Diagnostics;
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
        await JobChecks.EnvironmentAsync(deadline.Token);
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

(string Name, Check[] Cases)[] groups =
[
    ("git", [
        new(nameof(GitChecks.ConcurrentReviewAdmission), token => new GitChecks(token).ConcurrentReviewAdmission()),
        new(nameof(GitChecks.ShutdownDuringAdmission), token => new GitChecks(token).ShutdownDuringAdmission()),
        new(nameof(GitChecks.CancelDuringGitInspection), token => new GitChecks(token).CancelDuringGitInspection()),
        new(nameof(GitChecks.ReviewComparisons), token => new GitChecks(token).ReviewComparisons()),
        new(nameof(GitChecks.ReviewBoundaries), token => new GitChecks(token).ReviewBoundaries()),
        new(nameof(GitChecks.ReviewPathScope), token => new GitChecks(token).ReviewPathScope()),
        new(nameof(GitChecks.ReviewReplacement), token => new GitChecks(token).ReviewReplacement()),
        new(nameof(GitChecks.ReviewUnverifiedWorktree), token => new GitChecks(token).ReviewUnverifiedWorktree()),
        new(nameof(GitChecks.GitAttribution), token => new GitChecks(token).GitAttribution())
    ]),
    ("history", [
        new(RecoveryChecks.ReadCheckpoints),
        new(RecoveryChecks.FailedAdmission),
        new(RecoveryChecks.FailedPublication),
        new(RecoveryChecks.IsolatedNotes),
        new(RecoveryChecks.LatestConstraint),
        new(ConversationBranchChecks.AsideIsolation),
        new(ConversationBranchChecks.BranchAndQuote),
        new(HistoryChecks.ManageAndSearch),
        new(HistoryChecks.ModelHistory),
        new(HistoryChecks.HistoryReceiptCli),
        new(ConversationCommandChecks.ExportSafety),
        new(ConversationCommandChecks.ConversationCli),
        new(MemoryChecks.ExplicitMemory),
        new(MemoryChecks.ProjectMemoryLifecycle),
        new(PlanChecks.PlanLifecycle),
        new(PlanChecks.ChineseReceipts),
        new(PlanChecks.PlanRejectsWrites),
        new(PlanChecks.PlanRecovery),
        new(PlanChecks.PlanInterruptedAfterWrite),
        new(PlanChecks.PlanAdmissionFailure),
        new(InteractionChecks.QuestionLifecycle),
        new(InteractionChecks.QuestionAndQueue),
        new(InteractionChecks.JobContinuation),
        new(InteractionChecks.JobEventActiveAndBudget),
        new(InteractionChecks.QuestionAndJobOrder),
        new(InteractionChecks.CompactionDelivery),
        new(ConversationChecks.Steering),
        new(ConversationChecks.FinalRequestSteering),
        new(ConversationChecks.CancelledDraft),
        new(ConversationChecks.ResumeEvidence),
        new(ConversationChecks.PendingMessages),
        new(ConversationChecks.UnconfirmedCancellation),
        new(ConversationChecks.ReadDuringCheckpoint),
        new(ConversationChecks.BoundedHistory),
        new(ConversationChecks.RestartAfterWrite)
    ]),
    ("web", [
        new(MarkdownChecks.Markdown),
        new(PresentationChecks.UsageCoverage),
        new(PresentationChecks.HistoryReceiptDisplay),
        new(PresentationChecks.DraftDelivery),
        new(PresentationChecks.EarlierHistory),
        new(PresentationChecks.ToolGroupTiming),
        new(PresentationChecks.DiffLineNumbers),
        new(DeskChecks.QueuedMessages),
        new(DeskChecks.PausedQueue),
        new(WorkbenchChecks.RestoreRecordedPatch),
        new(WorkbenchChecks.DiagnosticNavigation),
        new(WorkbenchChecks.SourceBrowserCoordination)
    ]),
    ("models", [
        new(ProviderChecks.SharedCatalog),
        new(ProviderChecks.LoopbackEndpoints),
        new(HarnessChecks.HarnessLayers),
        new(PersonalizationChecks.RoleRouting),
        new(HarnessChecks.HarnessAdmission),
        new(HarnessChecks.CompactionSettings),
        new(HarnessChecks.ExpandedHistory),
        new(SelectionChecks.ModelSelection),
        new(ModelChecks.Discovery),
        new(ModelChecks.PresetsAndCosts),
        new(ModelChecks.ConnectivityProbe),
        new(SelectionChecks.WorkspaceSelection)
    ]),
    ("loop", [
        new(ReliabilityChecks.RepeatedRejection),
        new(ReliabilityChecks.FinishAtBoundary),
        new(ReliabilityChecks.LateSteering),
        new(ReliabilityChecks.StreamDrain),
        new(ReliabilityChecks.RejectedBatchSummary),
        new(ReliabilityChecks.CorrectOutputId),
        new(ReliabilityChecks.RejectedUsage),
        new(ReliabilityChecks.HistoryPages),
        new(ReliabilityChecks.ParallelReadTools),
        new(ProgressChecks.RepeatedReads),
        new(DeadlineChecks.Deadlines),
        new(DeadlineChecks.ProviderTimeout),
        new(ReplayChecks.CompleteCall),
        new(ReplayChecks.InterruptedCall),
        new(ReplayChecks.InvalidBatch),
        new(ReplayChecks.CancelledCall),
        new(ReplayChecks.MixedBatch),
        new(ReplayChecks.RequestLimit),
        new(ReplayChecks.CliExamples)
    ]),
    ("tools", [
        new(HostingChecks.TurnOwnership),
        new(OutputChecks.RecoverLog),
        new(OutputChecks.ReadCoverage),
        new(OutputChecks.SearchPages),
        new(OutputChecks.EmptySearchFilters),
        new(ImageToolChecks.ReadImageFlow),
        new(ImageToolChecks.ReadImageCompaction),
        new(WebChecks.WebLookup),
        new(WebChecks.WebBoundaries),
        new(OutputChecks.PageLimits),
        new(OutputChecks.PartialPreview),
        new(EditingChecks.PatchHistory)
    ]),
    ("context", [
        new(AttachmentChecks.SourceBoundaries),
        new(AttachmentChecks.ContextRangeAttachment),
        new(AttachmentChecks.AttachmentAdmission),
        new(AttachmentChecks.AttachmentRequests),
        new(AttachmentChecks.AttachmentCompaction),
        new(GuidanceChecks.ProjectGuidance),
        new(PersonalizationChecks.ScopedRulesAndCommands),
        new(GuidanceChecks.SkillBoundaries),
        new(GuidanceChecks.GuidanceBudget),
        new(GuidanceChecks.SkillPages),
        new(CompactionChecks.Manual),
        new(CompactionChecks.Automatic),
        new(CompactionChecks.RebuildEvidence),
        new(CompactionChecks.HistoricalLogBudget),
        new(CompactionChecks.HistoricalTurnReceiptBudget),
        new(CompactionChecks.Interruptions),
        new(CompactionChecks.Overflow),
        new(CompactionChecks.RetainedBatch)
    ]),
    ("protocol", [
        new(ResponsesChecks.ResponsesRoundTrip),
        new(RecordingChecks.RecordAndReplay),
        new(ResponsesChecks.RequestMeasurements),
        new(ResponsesChecks.ChangedDiffIsEvidence),
        new(ResponsesChecks.LargePatchSummary),
        new(ResponsesChecks.FinalRequestIsAnswerOnly),
        new(ResponsesChecks.RateLimit),
        new(PersonalizationChecks.RetryClassification),
        new(ResponsesChecks.IncompleteAnswer),
        new(ResponsesChecks.ResponsesBounds),
        new(ResponsesChecks.ResponsesStopBeforeDispatch)
    ])
];

if (args is ["--list"])
{
    foreach (var (group, cases) in groups)
        Console.WriteLine($"{group}: {string.Join(" ", cases.Select(c => c.Name))}");
    return 0;
}

var selected = groups.SelectMany(g => g.Cases);
if (args is ["--check" or "--group", _, ..])
{
    var names = args[1..].ToHashSet(StringComparer.OrdinalIgnoreCase);
    var byGroup = args[0] == "--group";
    var known = byGroup ? groups.Select(g => g.Name) : selected.Select(c => c.Name);
    var unknown = names.Except(known, names.Comparer).ToArray();
    if (unknown.Length > 0)
    {
        Console.Error.WriteLine($"Unknown {args[0]}: {string.Join(", ", unknown)}. Use --list.");
        return 2;
    }
    selected = byGroup ? groups.Where(g => names.Contains(g.Name)).SelectMany(g => g.Cases)
        : selected.Where(c => names.Contains(c.Name));
}
else if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: Formlight.Agent.Checks [--list | --check NAME... | --group GROUP... | --local | --evaluate | --jobs | --long-build | --geometry [BUILD_DIR] | --folio PATH | --minimcp PATH | --minimcp-legacy PATH]");
    return 2;
}

var count = 0;
foreach (var check in selected)
{
    var started = Stopwatch.GetTimestamp();
    try
    {
        await check.RunAsync();
        Console.WriteLine($"PASS {check.Name} ({Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms)");
        count++;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"FAIL {check.Name} ({Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms) — {error}");
        return 1;
    }
}
Console.WriteLine($"{count} checks passed.");
return 0;

// The case owns its resources. Always await its finally blocks, even after the deadline.
internal sealed record Check(string Name, Func<CancellationToken, Task> Run)
{
    internal Check(Func<CancellationToken, Task> run) : this(run.Method.Name, run) { }
    internal Check(Func<Task> run) : this(run.Method.Name, _ => run()) { }

    internal async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await Run(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"{Name} exceeded 30 seconds.", error);
        }
    }
}
