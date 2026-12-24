using Formlight.Agent.Core;
using Formlight.Agent.Web.Hosting;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace Formlight.Agent.Web.Components;

/// <summary>Sidebar navigation, conversation organization, and scoped local full-text search.</summary>
public partial class ConversationRail
{
    private const int SearchPageSize = 15;
    private const int PreviewReadLimit = 16_384;

    /// <summary>Ordered conversations visible in the rail.</summary>
    [Parameter, EditorRequired] public IReadOnlyList<ConversationSummary> Threads { get; set; } = [];

    /// <summary>Currently opened conversation ID, if any.</summary>
    [Parameter] public Guid? Selected { get; set; }

    /// <summary>Currently active workspace project ID for scoped search.</summary>
    [Parameter] public string CurrentProject { get; set; } = "";

    /// <summary>Close the mobile drawer.</summary>
    [Parameter] public EventCallback Close { get; set; }

    /// <summary>Collapse the desktop sidebar.</summary>
    [Parameter] public EventCallback Collapse { get; set; }

    /// <summary>Open the provider settings dialog.</summary>
    [Parameter] public EventCallback Manage { get; set; }

    /// <summary>Open the runtime harness preferences dialog.</summary>
    [Parameter] public EventCallback Preferences { get; set; }

    /// <summary>Delete a confirmed conversation with its expected memory snapshot.</summary>
    [Parameter] public EventCallback<(ConversationSummary Thread, SavedMemory[] Notes)> Delete { get; set; }

    /// <summary>Navigate and reveal a specific turn or tool call from search results.</summary>
    [Parameter] public EventCallback<JumpTarget> Jump { get; set; }

    /// <summary>Open the export confirmation dialog for a conversation.</summary>
    [Parameter] public EventCallback<Guid> Export { get; set; }

    /// <summary>Open the quote picker pre-selected to a search preview segment.</summary>
    [Parameter] public EventCallback<QuotePreset> Quote { get; set; }

    private DeskPanel _panel = default!;
    private DeskPanel _managePanel = default!;
    private DeskPanel _previewPanel = default!;

    private ConversationSummary? _confirm;
    private SavedMemory[]? _notes;

    private ConversationSummary? _managing;
    private string _renameInput = "";
    private string? _manageError;
    private bool _manageStale;
    private bool _showArchived;

    private string _query = "";
    private string _scope = "all";
    private bool _includeArchived = true;
    private readonly List<HistorySearchHit> _hits = [];
    private bool _searching;
    private bool _searchHasMore;
    private int _skippedConversations;
    private string? _searchError;
    private CancellationTokenSource? _searchCts;
    private long _threadsFingerprint;

    private HistorySearchHit? _previewHit;
    private HistorySegmentRead? _previewRead;
    private string? _previewError;

    /// <inheritdoc/>
    protected override void OnParametersSet()
    {
        if (Selected is { } selectedId && Threads.FirstOrDefault(t => t.Id == selectedId)?.Archived == true)
            _showArchived = true;
        if (_scope == "current" && !Selected.HasValue)
            _scope = "all";
        if (_scope == "project" && string.IsNullOrEmpty(CurrentProject))
            _scope = "all";

        var fingerprint = ComputeFingerprint(Threads);
        if (fingerprint != _threadsFingerprint)
        {
            _threadsFingerprint = fingerprint;
            if (!string.IsNullOrWhiteSpace(_query))
                StartSearch(debounceMs: 0, append: false);
        }
    }

    private static long ComputeFingerprint(IReadOnlyList<ConversationSummary> threads)
    {
        var hash = new HashCode();
        hash.Add(threads.Count);
        foreach (var item in threads)
        {
            hash.Add(item.Id);
            hash.Add(item.LastTurn);
            hash.Add(item.Revision);
            hash.Add(item.MetadataVersion);
        }
        return hash.ToHashCode();
    }

    private void OnQueryInput(ChangeEventArgs args)
    {
        _query = args.Value?.ToString() ?? "";
        if (string.IsNullOrWhiteSpace(_query))
        {
            CancelSearch();
            _hits.Clear();
            _searchError = null;
            _searchHasMore = false;
            _skippedConversations = 0;
            return;
        }
        StartSearch(debounceMs: 150, append: false);
    }

    private void OnQueryKeyDown(KeyboardEventArgs args)
    {
        if (args.Key == "Enter" && !string.IsNullOrWhiteSpace(_query))
            StartSearch(debounceMs: 0, append: false);
    }

    private void ClearSearch()
    {
        _query = "";
        CancelSearch();
        _hits.Clear();
        _searchError = null;
        _searchHasMore = false;
        _skippedConversations = 0;
    }

    private Task ChangeScopeAsync(string nextScope)
    {
        _scope = nextScope;
        if (!string.IsNullOrWhiteSpace(_query))
            StartSearch(debounceMs: 0, append: false);
        return Task.CompletedTask;
    }

    private Task ToggleSearchArchivedAsync(ChangeEventArgs args)
    {
        _includeArchived = args.Value is true;
        if (!string.IsNullOrWhiteSpace(_query))
            StartSearch(debounceMs: 0, append: false);
        return Task.CompletedTask;
    }

    private Task LoadMoreAsync()
    {
        if (!_searching && _searchHasMore && !string.IsNullOrWhiteSpace(_query))
            StartSearch(debounceMs: 0, append: true);
        return Task.CompletedTask;
    }

    private void StartSearch(int debounceMs, bool append)
    {
        CancelSearch();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var query = _query.Trim();
        var offset = append ? _hits.Count : 0;
        var conversationId = _scope == "current" ? Selected : null;
        var projectId = _scope == "project" && !string.IsNullOrEmpty(CurrentProject) ? CurrentProject : null;
        var includeArchived = _includeArchived;
        _ = RunSearchAsync(query, conversationId, projectId, includeArchived, offset, append, debounceMs, cts);
    }

    private async Task RunSearchAsync(string query, Guid? conversationId, string? projectId,
        bool includeArchived, int offset, bool append, int debounceMs, CancellationTokenSource cts)
    {
        var token = cts.Token;
        _searching = true;
        _searchError = null;
        try
        {
            if (debounceMs > 0)
                await Task.Delay(debounceMs, token);
            var page = await Desk.SearchHistoryAsync(query, conversationId, projectId,
                includeArchived, offset, SearchPageSize, token);
            if (token.IsCancellationRequested)
                return;
            if (!append)
                _hits.Clear();
            _hits.AddRange(page.Hits);
            _searchHasMore = page.HasMore;
            _skippedConversations = page.SkippedConversations;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (InvalidDataException error)
        {
            if (!token.IsCancellationRequested)
            {
                _hits.Clear();
                _searchHasMore = false;
                _searchError = error.Message;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            if (!token.IsCancellationRequested)
            {
                _hits.Clear();
                _searchHasMore = false;
                _searchError = "无法检索历史记录，请检查历史目录。";
            }
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
                _searching = false;
            await InvokeAsync(StateHasChanged);
        }
    }

    private void CancelSearch()
    {
        if (_searchCts is null)
            return;
        _searchCts.Cancel();
        _searchCts.Dispose();
        _searchCts = null;
        _searching = false;
    }

    private void OpenPreview(HistorySearchHit hit)
    {
        _previewHit = hit;
        ReloadPreview();
    }

    private void ReloadPreview()
    {
        _previewRead = null;
        _previewError = null;
        if (_previewHit is not { } hit)
            return;
        try
        {
            _previewRead = Desk.ReadHistorySegment(hit.Segment, 0, PreviewReadLimit);
        }
        catch (InvalidDataException error)
        {
            _previewError = error.Message;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _previewError = "无法读取原记录，请检查历史目录。";
        }
    }

    private void ClosePreview()
    {
        _previewHit = null;
        _previewRead = null;
        _previewError = null;
    }

    private async Task JumpToHitAsync(HistorySearchHit hit)
    {
        var location = hit.Segment.Location;
        await Jump.InvokeAsync(new JumpTarget(location.ConversationId, location.TurnId, location.Sequence, hit.Segment.CallId));
    }

    private async Task JumpPreviewAsync()
    {
        if (_previewHit is not { } hit || !await _previewPanel.ExitAsync())
            return;
        ClosePreview();
        await JumpToHitAsync(hit);
    }

    private async Task QuotePreviewAsync()
    {
        if (_previewHit is not { } hit || !CanQuoteHit(hit) || !await _previewPanel.ExitAsync())
            return;
        ClosePreview();
        var kind = hit.Segment.Kind switch
        {
            HistorySnippetKind.Prompt => QuoteKind.Prompt,
            HistorySnippetKind.ToolResult => QuoteKind.ToolResult,
            _ => QuoteKind.Answer
        };
        int? receiptIndex = kind == QuoteKind.ToolResult ? hit.Segment.Index : null;
        await Quote.InvokeAsync(new QuotePreset(hit.Segment.Location.ConversationId, hit.Segment.Location.Sequence,
            kind, hit.Segment.CallId, receiptIndex));
    }

    private static bool CanQuoteHit(HistorySearchHit hit)
    {
        return hit.Segment.Kind is HistorySnippetKind.Prompt or HistorySnippetKind.Answer or HistorySnippetKind.ToolResult;
    }

    private void OpenManage(ConversationSummary item)
    {
        _managing = item;
        _renameInput = item.Title;
        _manageError = null;
        _manageStale = false;
    }

    private void CloseManage()
    {
        _managing = null;
        _renameInput = "";
        _manageError = null;
        _manageStale = false;
    }

    private async Task CancelManageAsync()
    {
        if (await _managePanel.ExitAsync())
            CloseManage();
    }

    private void SyncManaged()
    {
        if (_managing is not { } current)
            return;
        if (Threads.FirstOrDefault(t => t.Id == current.Id) is { } latest)
        {
            _managing = latest;
            _renameInput = latest.Title;
            _manageError = null;
            _manageStale = false;
        }
        else
        {
            _manageError = "该对话已被删除。";
            _manageStale = false;
        }
    }

    private Task SaveRenameAsync()
    {
        return _managing is { } target
            ? RunMetadataMutationAsync(() => Desk.Rename(target, _renameInput))
            : Task.CompletedTask;
    }

    private Task ResetTitleAsync()
    {
        return _managing is { } target
            ? RunMetadataMutationAsync(() => Desk.Rename(target, null))
            : Task.CompletedTask;
    }

    private Task TogglePinAsync()
    {
        return _managing is { } target
            ? RunMetadataMutationAsync(() => Desk.SetPinned(target, !target.Pinned))
            : Task.CompletedTask;
    }

    private Task ToggleArchiveAsync()
    {
        return _managing is { } target
            ? RunMetadataMutationAsync(() => Desk.SetArchived(target, !target.Archived))
            : Task.CompletedTask;
    }

    private Task RunMetadataMutationAsync(Func<ConversationSummary> mutation)
    {
        _manageError = null;
        _manageStale = false;
        try
        {
            var updated = mutation();
            _managing = updated;
            _renameInput = updated.Title;
        }
        catch (InvalidDataException error)
        {
            _manageError = error.Message;
            _manageStale = error.Message.Contains("其他标签页更新", StringComparison.Ordinal);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _manageError = "无法保存对话状态，请检查历史目录。";
        }
        return Task.CompletedTask;
    }

    private async Task OpenExportFromManageAsync()
    {
        if (_managing is not { } target || !await _managePanel.ExitAsync())
            return;
        CloseManage();
        await Export.InvokeAsync(target.Id);
    }

    private async Task OpenDeleteFromManageAsync()
    {
        if (_managing is not { } target || !await _managePanel.ExitAsync())
            return;
        CloseManage();
        PrepareDelete(target);
    }

    private void PrepareDelete(ConversationSummary item)
    {
        _confirm = item;
        try { _notes = Desk.Options.Home.Store.NotesForDeletion(item.Id); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _notes = null;
        }
    }

    private void Clear()
    {
        _confirm = null;
        _notes = null;
    }

    private async Task Cancel()
    {
        if (await _panel.ExitAsync())
            Clear();
    }

    private async Task Confirm(ConversationSummary item)
    {
        if (_notes is not { } notes || !await _panel.ExitAsync())
            return;
        Clear();
        await Delete.InvokeAsync((item, notes));
    }

    private static string Tooltip(ConversationSummary item)
    {
        return item.CustomTitle is not null ? $"{item.Title}（原问题：{item.PromptTitle}）" : item.Title;
    }

    private static string Group(ConversationSummary thread)
    {
        return (DateTime.Today - thread.Updated.LocalDateTime.Date).Days switch
        {
            <= 0 => "今天",
            1 => "昨天",
            < 7 => "最近 7 天",
            < 30 => "最近 30 天",
            _ => "更早"
        };
    }

    private static string KindLabel(HistorySnippetKind kind)
    {
        return kind switch
        {
            HistorySnippetKind.Title => "标题",
            HistorySnippetKind.Prompt => "提问",
            HistorySnippetKind.Instruction => "补充",
            HistorySnippetKind.Answer => "回答",
            HistorySnippetKind.PartialAnswer => "未完成",
            HistorySnippetKind.FilePath => "路径",
            HistorySnippetKind.ToolCall => "工具参数",
            HistorySnippetKind.ToolResult => "工具结果",
            _ => kind.ToString()
        };
    }

    private static string HitKey(HistorySearchHit hit)
    {
        return $"{hit.Segment.Location.ConversationId:N}-{hit.Segment.Location.Sequence}-{hit.Segment.Kind}-{hit.Segment.CallId}-{hit.Segment.Index}-{hit.MatchStart}";
    }

    private static (string Before, string Match, string After) SplitExcerpt(HistorySearchHit hit)
    {
        var text = hit.Excerpt;
        var leading = hit.ExcerptStart > 0 ? 1 : 0;
        var start = leading + (hit.MatchStart - hit.ExcerptStart);
        var maxEnd = text.Length - (hit.ExcerptTruncated && text.EndsWith('…') ? 1 : 0);
        if (start < 0 || start >= maxEnd)
            return (text, "", "");
        var end = Math.Min(maxEnd, start + hit.MatchLength);
        start = Utf16Text.SuffixStart(text, start);
        end = Utf16Text.PrefixEnd(text, end);
        return end <= start ? (text, "", "") : (text[..start], text[start..end], text[end..]);
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        CancelSearch();
        return ValueTask.CompletedTask;
    }
}
