using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Formlight.Agent.Web.Hosting;

// A notification only invalidates a view. The latest turn snapshot contains every accepted exchange.
internal sealed class DeskUpdates
{
    private readonly Lock _gate = new();
    private readonly HashSet<ChannelWriter<long>> _tabs = [];
    private long _version;

    internal void Signal()
    {
        lock (_gate)
        {
            _version++;
            foreach (var writer in _tabs)
                writer.TryWrite(_version);
        }
    }

    internal async IAsyncEnumerable<long> WatchAsync([EnumeratorCancellation] CancellationToken token)
    {
        var changes = Channel.CreateBounded<long>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        lock (_gate)
        {
            _tabs.Add(changes.Writer);
            changes.Writer.TryWrite(_version);
        }
        try
        {
            await foreach (var version in changes.Reader.ReadAllAsync(token))
                yield return version;
        }
        finally
        {
            lock (_gate)
                _tabs.Remove(changes.Writer);
        }
    }
}
