using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Formlight.Agent.Web.Hosting;

internal sealed record DeskNotice(long Sequence, Guid Id, string Text);

// A notification only invalidates a view. The latest turn snapshot contains every accepted exchange.
internal sealed class DeskUpdates
{
    private readonly Lock _gate = new();
    private readonly HashSet<ChannelWriter<long>> _tabs = [];
    private long _version;
    private long _noticeVersion;
    private readonly Queue<DeskNotice> _notices = new();

    internal long NoticeVersion { get { lock (_gate) return _noticeVersion; } }

    internal DeskNotice[] NoticesAfter(long version)
    {
        lock (_gate)
            return [.. _notices.Where(n => n.Sequence > version)];
    }

    internal void Notice(Guid id, string text)
    {
        lock (_gate)
        {
            if (_notices.Any(n => n.Id == id))
                return;
            if (_notices.Count >= 64)
                _notices.Dequeue();
            _notices.Enqueue(new(++_noticeVersion, id, text));
        }
        Signal();
    }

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
