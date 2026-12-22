using System.Text;
using Formlight.Agent.Models;
using Formlight.Execution;

namespace Formlight.Agent.Web.Hosting.Jobs;

// Offsets count UTF-16 units in the filtered stream. Downloadable UTF-8 logs have a separate byte limit.
internal sealed record LogWindow(string Head, string Tail, long Cursor, bool Incomplete)
{
    internal static readonly LogWindow Empty = new("", "", 0, false);

    internal (string Text, bool Gap) Since(long cursor)
    {
        var tailStart = Cursor - Tail.Length;
        var gap = Head.Length < tailStart && cursor < tailStart;
        var head = cursor < Head.Length ? Suffix(Head, (int)cursor) : "";
        var tail = cursor <= tailStart ? Tail : Suffix(Tail, (int)(cursor - tailStart));
        return (head + (gap ? "\n[…]\n" : "") + tail, gap);
    }

    private static string Suffix(string text, int offset)
    {
        return offset < text.Length && char.IsLowSurrogate(text[offset]) ? text[(offset + 1)..] : text[offset..];
    }
}

internal sealed class JobLog(string path, OutputRedactor filter) : IDisposable
{
    private const int HeadSize = 1024, TailSize = 3072, FileLimit = 8 * 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly FileStream _file = WorkspaceStorage.CreateFile(path);
    private readonly StringBuilder _head = new(), _tail = new();
    private long _cursor;
    private string _pending = "";
    private bool _incomplete, _closed;

    internal LogWindow Window()
    {
        lock (_gate)
            return new(_head.ToString(), _tail.ToString(), _cursor, _incomplete);
    }

    internal void Append(ReadOnlySpan<char> chunk)
    {
        lock (_gate)
        {
            if (!_closed)
                Write(filter.Chunk(chunk, ref _pending));
        }
    }

    private void Write(string value)
    {
        if (value.Length == 0)
            return;
        if (_cursor < HeadSize)
        {
            var take = Math.Min(value.Length, HeadSize - _head.Length);
            if (char.IsHighSurrogate(value[take - 1]))
                take--;
            _head.Append(value, 0, take);
            _tail.Append(value.AsSpan(take));
        }
        else
        {
            _tail.Append(value);
        }
        _cursor += value.Length;
        if (_tail.Length > TailSize)
        {
            var skip = _tail.Length - TailSize;
            _tail.Remove(0, char.IsLowSurrogate(_tail[skip]) ? skip + 1 : skip);
        }

        if (_incomplete)
            return;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            if (_file.Position + bytes.Length <= FileLimit)
                _file.Write(bytes);
            else
                _incomplete = true;
        }
        catch (IOException) { _incomplete = true; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            try
            {
                Write(filter.Chunk([], ref _pending, final: true));
                _file.Flush(flushToDisk: true);
            }
            catch (IOException) { _incomplete = true; }
            finally { _file.Dispose(); }
        }
    }
}
