using Formlight.Agent.Hosting;
using Formlight.Execution;

namespace Formlight.Agent.Web.Components.Composition;

/// <summary>Coordinates browse, search and preview requests so stale reads or errors never overwrite current state.</summary>
internal sealed class SourceBrowserState(
    bool picking,
    Func<string, CancellationToken, Task<FileMatches>> browse,
    Func<string, CancellationToken, Task<FileMatches>> discover,
    Func<string, CancellationToken, Task<SourcePreview>> read) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource? _active;
    private CancellationTokenSource? _search;
    private int _operation;
    private string _filter = "";
    private bool _disposed;

    internal string Directory { get; private set; } = ".";
    internal string Query { get; set; } = "";
    internal FileMatches? Tree { get; private set; }
    internal FileMatches? Files { get; private set; }
    internal SourcePreview? Preview { get; private set; }
    internal string? Error { get; private set; }
    internal bool Busy { get; private set; }
    internal bool Searching => _search is not null;
    internal bool ShowTruncationNotice => Tree is { Truncated: true } or { ScanLimited: true };

    internal string SearchStatus => Searching ? "正在查找…" : Files switch
    {
        { ScanLimited: true } => "已达到扫描上限，可直接输入相对路径。",
        { Truncated: true } or { Paths.Length: > 30 } => "只显示部分结果，继续输入以缩小范围。",
        { Paths.Length: 0 } => "未找到匹配文件，可直接输入相对路径。",
        _ => "找不到文件时，可直接输入相对路径。"
    };

    internal IEnumerable<string> Folders()
    {
        var prefix = Directory == "." ? "" : Directory + "/";
        return (Tree?.Paths ?? [])
            .Where(p => p.StartsWith(prefix, StringComparison.Ordinal) && p[prefix.Length..].Contains('/'))
            .Select(p => prefix + p[prefix.Length..].Split('/', 2)[0])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
    }

    internal IEnumerable<string> DirectFiles()
    {
        var prefix = Directory == "." ? "" : Directory + "/";
        return (Tree?.Paths ?? [])
            .Where(p => p.StartsWith(prefix, StringComparison.Ordinal) && !p[prefix.Length..].Contains('/'))
            .Order(StringComparer.Ordinal);
    }

    internal IEnumerable<string> Matches()
    {
        return (Files?.Paths ?? [])
            .OrderByDescending(p => Path.GetFileName(p).StartsWith(_filter, StringComparison.OrdinalIgnoreCase))
            .ThenBy(p => p.Length)
            .Take(30);
    }

    internal static string LeafName(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? path : path[(slash + 1)..];
    }

    internal (string Name, string Path)[] Breadcrumbs(string projectName)
    {
        if (Directory == ".")
            return [(projectName, ".")];
        var parts = Directory.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var result = new (string Name, string Path)[parts.Length + 1];
        result[0] = (projectName, ".");
        var current = "";
        for (var i = 0; i < parts.Length; i++)
        {
            current = i == 0 ? parts[i] : current + "/" + parts[i];
            result[i + 1] = (parts[i], current);
        }
        return result;
    }

    internal Task ParentAsync()
    {
        var index = Directory.LastIndexOf('/');
        return BrowseDirectoryAsync(index < 0 ? "." : Directory[..index]);
    }

    internal void BackToList()
    {
        BeginOperation(busy: false);
        Preview = null;
        Error = null;
    }

    internal async Task BrowseDirectoryAsync(string directory)
    {
        CancelSearch();
        var (id, token) = BeginOperation(busy: true);
        Error = null;
        Preview = null;
        Tree = null;
        Directory = directory;
        try
        {
            var matches = await browse(directory, token);
            if (id != _operation || token.IsCancellationRequested)
                return;
            Tree = matches;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is WorkspaceException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (id == _operation && !token.IsCancellationRequested)
                Error = "无法列出目录，请核对工作区。";
        }
        finally
        {
            FinishOperation(id);
        }
    }

    internal Task FilterAsync(bool browseMode, int debounceMs = 180)
    {
        BeginOperation(busy: false);
        Preview = null;
        Error = null;
        if (browseMode && Query.Length == 0)
            return BrowseDirectoryAsync(Directory);
        var name = Query.Split(':', 2)[0].Trim();
        return name == _filter && (_search is not null || Files is not null)
            ? Task.CompletedTask
            : SearchAsync(name, debounceMs);
    }

    internal async Task SearchAsync(string name, int debounceMs)
    {
        CancelSearch();
        using var search = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _search = search;
        _filter = name;
        Files = null;
        var token = search.Token;
        try
        {
            if (debounceMs > 0)
                await Task.Delay(debounceMs, token);
            var files = await discover(name, token);
            token.ThrowIfCancellationRequested();
            Files = files;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) when (e is WorkspaceException or IOException or UnauthorizedAccessException or InvalidDataException or WorkspaceBusyException)
        {
            if (!token.IsCancellationRequested)
                Error = "无法列出项目文件，请核对当前工作区。";
        }
        finally
        {
            if (_search == search)
                _search = null;
        }
    }

    internal async Task PreviewAsync(string path)
    {
        CancelSearch();
        var (id, token) = BeginOperation(busy: true);
        Error = null;
        Preview = null;
        try
        {
            var file = await read(path.Trim(), token);
            if (id != _operation || token.IsCancellationRequested)
                return;
            if (!picking || path == Query)
                Preview = file;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (InvalidDataException e)
        {
            if (id == _operation && !token.IsCancellationRequested)
                Error = e.Message;
        }
        catch (Exception e) when (e is WorkspaceException or IOException or UnauthorizedAccessException or WorkspaceBusyException)
        {
            if (id == _operation && !token.IsCancellationRequested)
                Error = "暂时无法打开文件，请检查工作区是否可用。";
        }
        finally
        {
            FinishOperation(id);
        }
    }

    internal void SetError(string message)
    {
        Error = message;
    }

    private (int Id, CancellationToken Token) BeginOperation(bool busy)
    {
        var id = ++_operation;
        CancelActive();
        Busy = busy;
        if (!busy || _disposed)
            return (id, _stop.Token);
        var next = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _active = next;
        return (id, next.Token);
    }

    private void FinishOperation(int id)
    {
        if (id != _operation)
            return;
        Busy = false;
        CancelActive();
    }

    private void CancelActive()
    {
        if (_active is not { } active)
            return;
        _active = null;
        try { active.Cancel(); }
        catch (ObjectDisposedException) { }
        active.Dispose();
    }

    private void CancelSearch()
    {
        if (_search is not { } search)
            return;
        try { search.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ++_operation;
        CancelActive();
        CancelSearch();
        _stop.Cancel();
        _stop.Dispose();
    }
}
