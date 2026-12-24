using System.Collections.Immutable;

namespace Formlight.Agent.Core;

/// <summary>One exclusive turn. A host can steer or cancel it using the ID displayed to the caller.</summary>
public sealed class ConversationTurn : IDisposable
{
    private readonly Lock _gate = new();
    private readonly IDisposable _lease;
    private readonly Action<TurnRecord> _save;
    private readonly TaskPlan? _priorPlan;
    private readonly CancellationTokenSource _stop = new();
    private TurnRecord _record;
    private ImmutableArray<AgentStep> _reading;
    private bool _started;
    private bool _sealed;
    private bool _finishRequested;
    private bool _finished;
    private bool _disposed;
    private bool _finalizing;
    private StopReason? _cancellation;

    internal ConversationTurn(IDisposable lease, TurnRecord record, ConversationContext context,
        HarnessPolicy policy, Action<TurnRecord> save, TaskPlan? priorPlan = null)
    {
        _lease = lease;
        _save = save;
        _priorPlan = priorPlan;
        _record = record;
        Context = context;
        Policy = policy;
    }

    /// <summary>Live view including an in-flight read. Only potentially mutating grants need durable recovery.</summary>
    public TurnRecord Snapshot
    {
        get
        {
            lock (_gate)
                return _reading.IsDefault ? _record : _record with { Result = _record.Result with { Steps = _reading } };
        }
    }

    internal ConversationContext Context { get; }
    internal HarnessPolicy Policy { get; }

    /// <summary>The final model request seals corrections but can still accept follow-ups.</summary>
    public bool CanSteer { get { lock (_gate) return !_sealed; } }

    /// <summary>Stop granting new operations. The active stream or dispatched tool still drains normally.</summary>
    public bool FinishEarly(Guid expectedTurn)
    {
        lock (_gate)
        {
            if (!CanChange(expectedTurn) || _sealed)
                return false;
            _finishRequested = _sealed = true;
            return true;
        }
    }

    /// <summary>True after the owner requested a summary at the next safe boundary.</summary>
    public bool FinishRequested { get { lock (_gate) return _finishRequested; } }

    /// <summary>Collect a separate prompt without changing any dispatch decision in this turn.</summary>
    public bool Queue(Guid expectedTurn, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        lock (_gate)
        {
            var pending = _record.FollowUps;
            if (!CanChange(expectedTurn) || text.Length > _record.Remaining(queue: true))
                return false;
            if (!pending.IsEmpty && (ContextCheckpoint.Focus(pending[0].Text) is not null || ContextCheckpoint.Focus(text) is not null))
                throw new InvalidDataException("/compact 需要单独排队，请先撤回已排队的消息。");
            Save(_record with { FollowUps = pending.Add(new(Guid.NewGuid(), text)), QueueVersion = _record.QueueVersion + 1 });
            return true;
        }
    }

    /// <summary>Claim an unsent message for editing. Only one subscriber can claim it.</summary>
    public string? Withdraw(Guid expectedTurn, Guid message)
    {
        lock (_gate)
        {
            if (!CanChange(expectedTurn) || message == Guid.Empty)
                return null;
            if (_record.FollowUps.FirstOrDefault(i => i.Id == message) is { } followUp)
            {
                Save(_record with { FollowUps = _record.FollowUps.Remove(followUp), QueueVersion = _record.QueueVersion + 1 });
                return followUp.Text;
            }
            if (_record.Instructions.FirstOrDefault(i => i.Id == message && i.RequestNumber > _record.Result.RequestNumber) is { } note)
            {
                Save(_record with { Instructions = _record.Instructions.Remove(note) });
                return note.Text;
            }
            return null;
        }
    }

    /// <summary>Edit or move an unsent follow-up atomically using its displayed queue revision.</summary>
    public bool EditQueue(Guid expectedTurn, int version, Guid message, string text, int move)
    {
        lock (_gate)
        {
            if (!CanChange(expectedTurn) || version != _record.QueueVersion || move is < -1 or > 1 ||
                _record.FollowUps.FirstOrDefault(m => m.Id == message) is not { } item || string.IsNullOrWhiteSpace(text))
            {
                return false;
            }
            var queue = _record.FollowUps;
            var index = queue.IndexOf(item);
            var destination = index + move;
            if (destination < 0 || destination >= queue.Length ||
                queue.Sum(m => m.Text.Length + 2) - item.Text.Length + text.Length > 8192 ||
                queue.Length > 1 && ContextCheckpoint.Focus(text) is not null)
            {
                return false;
            }
            queue = queue.RemoveAt(index).Insert(destination, item with { Text = text });
            Save(_record with { FollowUps = queue, QueueVersion = version + 1 });
            return true;
        }
    }

    /// <summary>Publish a question before returning its registration receipt.</summary>
    public HumanQuestion AskUser(Guid expectedTurn, string callId, string text, ImmutableArray<string> options, bool blocking)
    {
        HumanQuestion.Validate(text, options);
        lock (_gate)
        {
            if (!CanChange(expectedTurn) || _record.Questions.Length >= 8)
                throw new InvalidDataException("Question limit or inactive turn.");
            var item = new HumanQuestion(Guid.NewGuid(), expectedTurn, callId, text, options, blocking);
            Save(_record with { Questions = _record.Questions.Add(item) });
            return item;
        }
    }

    /// <summary>Accept one user answer or cancellation under the active writer.</summary>
    public bool ResolveQuestion(Guid expectedTurn, Guid question, string? answer)
    {
        lock (_gate)
        {
            if (!CanChange(expectedTurn) || _record.Questions.FirstOrDefault(q => q.Id == question) is not { Pending: true } item)
                return false;
            Save(_record with { Questions = _record.Questions.Replace(item, item.Resolve(answer)) });
            return true;
        }
    }

    /// <summary>Accept a completed job event without introducing another writer.</summary>
    public bool RecordJobCompletion(Guid expectedTurn, BackgroundCompletion completion)
    {
        lock (_gate)
        {
            if (!CanChange(expectedTurn) || !_record.AutoJobContinue || completion.OriginTurn != expectedTurn || _record.JobEvents.Length >= 16)
                return false;
            if (!_record.JobEvents.Any(e => e.JobId == completion.JobId))
                Save(_record with { JobEvents = _record.JobEvents.Add(completion) });
            return true;
        }
    }

    internal bool HasPendingQuestions { get { lock (_gate) return _record.Questions.Any(q => q.Pending); } }
    internal bool HasBlockingQuestion { get { lock (_gate) return _record.Questions.Any(q => q.Blocking && q.Pending); } }

    private bool CanChange(Guid expectedTurn)
    {
        return !_disposed && !_finished && !_finalizing && !_stop.IsCancellationRequested && expectedTurn == _record.TurnId;
    }

    /// <summary>Accept a correction before the next model request. Never redirect it to a different turn.</summary>
    public bool Steer(Guid expectedTurn, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        lock (_gate)
        {
            if (_sealed || expectedTurn != _record.TurnId || text.Length > _record.Remaining(queue: false))
                return false;
            var update = new TurnInstruction(_record.Result.RequestNumber + 1, text) { Id = Guid.NewGuid() };
            Save(_record with { Instructions = _record.Instructions.Add(update) });
            return true;
        }
    }

    /// <summary>Request cancellation. The final result still comes from the original call.</summary>
    public bool Cancel(Guid expectedTurn)
    {
        return Cancel(expectedTurn, StopReason.User);
    }

    internal bool Cancel(Guid expectedTurn, StopReason reason)
    {
        lock (_gate)
        {
            if (!CanChange(expectedTurn))
                return false;
            _cancellation = reason;
            _sealed = true;
            _ = _stop.CancelAsync();
            return true;
        }
    }

    internal CancellationToken Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started || _finished)
                throw new InvalidOperationException("Cannot start a turn that has already started or ended.");
            _started = true;
            return _stop.Token;
        }
    }

    internal (ImmutableArray<TurnInstruction> Instructions, bool Finish, ImmutableArray<HumanQuestion> Questions,
        ImmutableArray<BackgroundCompletion> Jobs) Request(int number, ImmutableArray<AgentStep> history, bool last, bool stalled)
    {
        lock (_gate)
        {
            _sealed |= last || stalled && !PendingInstruction;
            var instructions = _record.Instructions;
            // A pre-stream refusal delivered no corrections. Include them in the new request exactly once.
            if (_record.Result.Diagnostics?.Retry?.AfterRequest == number - 1)
                instructions = [.. instructions.Select(i => i.RequestNumber == number - 1 ? i with { RequestNumber = number } : i)];
            Save(_record with
            {
                Instructions = instructions,
                Questions = [.. _record.Questions.Select(q => !q.Pending && (q.DeliveredRequest is null ||
                    _record.Result.Diagnostics?.Retry?.AfterRequest == number - 1 && q.DeliveredRequest == number - 1)
                    ? q with { DeliveredRequest = number } : q)],
                JobEvents = [.. _record.JobEvents.Select(e => e.DeliveredRequest is null ||
                    _record.Result.Diagnostics?.Retry?.AfterRequest == number - 1 && e.DeliveredRequest == number - 1
                    ? e with { DeliveredRequest = number } : e)],
                Result = _record.Result with { RequestNumber = number, Steps = history }
            });
            return (_record.Instructions, _finishRequested, _record.Questions, _record.JobEvents);
        }
    }

    // Transient until the next regular checkpoint. Streaming must not cause extra history writes.
    internal void Observe(TurnDiagnostics metrics)
    {
        lock (_gate)
            _record = _record with { Result = _record.Result with { Diagnostics = metrics } };
    }

    internal bool TrySeal()
    {
        lock (_gate)
        {
            if (PendingInstruction || !_sealed && (_record.Questions.Any(q => !q.Pending && q.DeliveredRequest is null) ||
                _record.JobEvents.Any(e => e.DeliveredRequest is null)))
            {
                return false;
            }
            _sealed = true;
            return true;
        }
    }

    private bool PendingInstruction => !_record.Instructions.IsEmpty &&
        _record.Instructions[^1].RequestNumber > _record.Result.RequestNumber;

    // A steer or queue during a read must not persist a false warning about unknown side effects.
    internal bool TryDispatch(ImmutableArray<AgentStep> steps, bool mayWrite)
    {
        lock (_gate)
        {
            if (_finishRequested || PendingInstruction || _stop.IsCancellationRequested ||
                _record.Questions.Any(q => q.Blocking && q.DeliveredRequest is null))
            {
                return false;
            }
            if (mayWrite)
                Save(_record with { Result = _record.Result with { Steps = steps } });
            else
                _reading = steps;
            return true;
        }
    }

    internal void Checkpoint(ImmutableArray<AgentStep> steps)
    {
        lock (_gate)
        {
            _reading = default;
            Save(_record with { Result = _record.Result with { Steps = steps } });
        }
    }

    // Corrections accepted during summarization stay queued for the next request under this same lock.
    // Compaction requests omit structured guidance, so undo delivery marks stamped only for this compaction request.
    internal bool TryCompact(int number, ImmutableArray<AgentStep> steps)
    {
        lock (_gate)
        {
            if (_stop.IsCancellationRequested)
                return false;
            Save(_record with
            {
                Questions = [.. _record.Questions.Select(q => q.DeliveredRequest == number ? q with { DeliveredRequest = null } : q)],
                JobEvents = [.. _record.JobEvents.Select(e => e.DeliveredRequest == number ? e with { DeliveredRequest = null } : e)],
                Result = _record.Result with { Steps = steps }
            });
            return true;
        }
    }

    // Freeze the queue and decide which side won the stop race before any optional Git I/O.
    internal StopReason? BeginFinalization()
    {
        lock (_gate)
        {
            _finalizing = _sealed = true;
            return _cancellation;
        }
    }

    /// <summary>Explicitly release a plan reservation once when admission fails before the loop starts.</summary>
    public TurnRecord AbortBeforeStart()
    {
        lock (_gate)
        {
            if (_disposed || _started || _finished)
                return _record;
            _finished = _sealed = true;
            _reading = default;
            if (_record.PlanReservation > 0)
            {
                var restored = _priorPlan is null ? null : _priorPlan with { Version = Guid.NewGuid() };
                Save(_record with { Plan = restored, PlanReservation = 0 });
            }
            return _record;
        }
    }

    internal void Finish(TurnResult? result)
    {
        lock (_gate)
        {
            _finished = _sealed = true;
            _reading = default;
            if (result is not null)
            {
                var plan = _record.Plan;
                if (plan is not null && _record.PlanReservation > 0)
                {
                    var unused = Math.Max(0, _record.PlanReservation - result.RequestNumber);
                    plan = plan with
                    {
                        Version = Guid.NewGuid(),
                        Status = plan.Status == PlanStatus.Active ? PlanStatus.Paused : plan.Status,
                        RemainingRequests = plan.RemainingRequests + unused,
                        Stop = result.StopReason?.ToString() ?? result.Evidence?.AnswerOnly?.ToString() ?? result.Status.ToString()
                    };
                }
                Save(_record with { Result = result, Plan = plan });
            }
        }
    }

    /// <summary>Publish a checklist through the exclusive turn writer.</summary>
    public TaskPlan UpdatePlan(Guid expectedTurn, string goal, string acceptance, ImmutableArray<PlanStep> steps)
    {
        TaskPlan.Validate(goal, acceptance, steps);
        lock (_gate)
        {
            if (!CanChange(expectedTurn) || (!_record.Planning && !(_record.Editing && _record.Plan is { Status: PlanStatus.Active })))
                throw new InvalidDataException("The current turn cannot update a plan.");
            var previous = _record.Plan;
            if (_record.Editing && (previous is null || previous.Goal != goal || previous.Acceptance != acceptance ||
                !previous.Steps.Select(s => (s.Id, s.Description)).SequenceEqual(steps.Select(s => (s.Id, s.Description)))))
            {
                throw new InvalidDataException("An approved plan may only update step status and notes. Return to planning to revise its scope.");
            }
            if (previous is not null && previous.Goal == goal && previous.Acceptance == acceptance && previous.Steps.SequenceEqual(steps))
                return previous;
            var next = new TaskPlan(Guid.NewGuid(), _record.Target, goal, acceptance, steps,
                _record.Planning ? PlanStatus.Draft : PlanStatus.Active,
                previous?.RemainingRequests ?? Math.Max(0, TaskPlan.DefaultBudget - _record.PlanReservation));
            Save(_record with { Plan = next });
            return next;
        }
    }

    private void Save(TurnRecord next)
    {
        _save(next);
        _record = next;
    }

    /// <summary>Release the conversation writer after the loop has drained.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_started && !_finished)
                throw new InvalidOperationException("Wait for the active turn to finish before releasing the conversation.");
            _disposed = _sealed = true;
            _lease.Dispose();
            _stop.Dispose();
        }
    }
}
