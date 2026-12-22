using System.Collections.Immutable;

namespace Formlight.Agent.Core;

/// <summary>One exclusive turn. A host can steer or cancel it using the ID displayed to the caller.</summary>
public sealed class ConversationTurn : IDisposable
{
    private readonly Lock _gate = new();
    private readonly IDisposable _lease;
    private readonly Action<TurnRecord> _save;
    private readonly CancellationTokenSource _stop = new();
    private TurnRecord _record;
    private bool _started;
    private bool _sealed;
    private bool _finished;
    private bool _disposed;

    internal ConversationTurn(IDisposable lease, TurnRecord record, string context, Action<TurnRecord> save)
    {
        _lease = lease;
        _save = save;
        _record = record;
        Context = context;
    }

    /// <summary>Immutable view of the latest checkpoint. Until completion it describes the recovery state.</summary>
    public TurnRecord Snapshot { get { lock (_gate) return _record; } }

    internal string Context { get; }

    /// <summary>Accept a correction before the next model request. Never redirect it to a different turn.</summary>
    public bool Steer(Guid expectedTurn, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        lock (_gate)
        {
            if (_sealed || expectedTurn != _record.TurnId || _record.Instructions.Sum(i => (long)i.Text.Length) + text.Length > 8192)
                return false;
            var update = new TurnInstruction(_record.Result.RequestNumber + 1, text);
            Save(_record with { Instructions = _record.Instructions.Add(update) });
            return true;
        }
    }

    /// <summary>Request cancellation. The final result still comes from the original call.</summary>
    public bool Cancel(Guid expectedTurn)
    {
        lock (_gate)
        {
            if (_disposed || _finished || expectedTurn != _record.TurnId || _stop.IsCancellationRequested)
                return false;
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
            if (_started)
                throw new InvalidOperationException("A turn can only run once.");
            _started = true;
            return _stop.Token;
        }
    }

    internal ImmutableArray<TurnInstruction> Request(int number, ImmutableArray<AgentStep> history, bool last)
    {
        lock (_gate)
        {
            _sealed |= last;
            Save(_record with { Result = _record.Result with { RequestNumber = number, Steps = history } });
            return _record.Instructions;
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
            if (PendingInstruction)
                return false;
            _sealed = true;
            return true;
        }
    }

    private bool PendingInstruction => !_record.Instructions.IsEmpty &&
        _record.Instructions[^1].RequestNumber > _record.Result.RequestNumber;

    // The grant and steering check share a lock. Once granted, recovery must assume this call ran.
    internal bool TryDispatch(ImmutableArray<AgentStep> steps)
    {
        lock (_gate)
        {
            if (PendingInstruction || _stop.IsCancellationRequested)
                return false;
            Save(_record with { Result = _record.Result with { Steps = steps } });
            return true;
        }
    }

    internal void Checkpoint(ImmutableArray<AgentStep> steps)
    {
        lock (_gate)
            Save(_record with { Result = _record.Result with { Steps = steps } });
    }

    internal void Finish(TurnResult? result)
    {
        lock (_gate)
        {
            _finished = _sealed = true;
            if (result is not null)
                Save(_record with { Result = result });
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
