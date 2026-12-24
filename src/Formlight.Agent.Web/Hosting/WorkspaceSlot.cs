using Formlight.Agent.Tools.Local;
using Formlight.Execution;

namespace Formlight.Agent.Web.Hosting;

// One execution runtime per busy directory. Shutdown must finish before a new writer is acquired.
internal sealed class WorkspaceSlot(WorkspaceCatalog catalog)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LocalWorkspaceHost? _host;
    private int _users;

    internal ProjectWorkspace Workspace => catalog.GetWorkspace(catalog.Targets.Single().Key);

    internal bool InUse => Volatile.Read(ref _users) > 0;

    internal async Task<Lease> AcquireAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            _host ??= new LocalWorkspaceHost(catalog);
            return new Lease(this, _host);
        }
        finally { _gate.Release(); }
    }

    // Maintenance rejects active turns/jobs and prevents new leases until finalization.
    internal async Task<T> ExclusiveAsync<T>(Func<LocalWorkspaceHost, Task<T>> operation, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_users != 0)
                throw new WorkspaceBusyException(catalog.Targets.Single().Key);
            Interlocked.Increment(ref _users);
            try
            {
                await using var host = new LocalWorkspaceHost(catalog);
                return await operation(host);
            }
            finally { Interlocked.Decrement(ref _users); }
        }
        finally { _gate.Release(); }
    }

    private async ValueTask ReleaseAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (Interlocked.Decrement(ref _users) == 0)
            {
                var host = _host!;
                _host = null;
                await host.DisposeAsync();
            }
        }
        finally { _gate.Release(); }
    }

    internal sealed class Lease : IAsyncDisposable
    {
        private readonly WorkspaceSlot _owner;
        private readonly Lock _gate = new();
        private bool _closed;
        internal LocalWorkspaceHost Host { get; }

        internal Lease(WorkspaceSlot owner, LocalWorkspaceHost host)
        {
            _owner = owner;
            Host = host;
            Interlocked.Increment(ref owner._users);
        }

        // Called before acknowledging a job, while the submitting turn still owns its lease.
        internal Lease Retain()
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_closed, this);
                return new Lease(_owner, Host);
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_gate)
            {
                if (_closed)
                    return ValueTask.CompletedTask;
                _closed = true;
            }
            return _owner.ReleaseAsync();
        }
    }
}
