using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Models;
using Formlight.Agent.Web.Components.Composition;
using Formlight.Agent.Web.Components.Diagnostics;
using Formlight.Agent.Web.Components.Transcript;
using Formlight.Agent.Web.Hosting;
using Formlight.Execution;
using Microsoft.AspNetCore.Components;

namespace Formlight.Agent.Web.Components.Pages;

/// <summary>One subscribed view over the host's shared conversations.</summary>
public partial class Home
{
    /// <summary>The conversation in the page URL, or a fresh composer.</summary>
    [Parameter] public Guid? ConversationId { get; set; }
    private readonly CancellationTokenSource _leaving = new();
    private Task? _watch;
    private long _version;
    private long _noticeCursor;
    private bool _noticesEnabled;
    private const int PageSize = 12;
    private int _count = PageSize;
    private ConversationSummary[] _threads = [];
    private ConversationSummary? _thread;
    private ActiveView? _active;
    private ProviderChoice[] _providers = [];
    private SideReply _aside = default!;
    private string? _selected, _error, _citation;
    private WorkspaceBinding? _sourceTarget;
    private bool _browseSource, _sourceWide;
    private bool SourceOpen => (_citation is not null || _browseSource) && Checkout is not null;
    private string _project = "";
    private TurnDetails[] _history = [];
    private TurnDetails? _running;
    private TurnDetails? Latest => _running ?? _history.LastOrDefault();
    private Checkout? Checkout => Desk.Options.Workspaces.Find(_project);
    private Checkout? _selection;
    private string? _nextProject;
    private bool _choosing, _settings, _preferences;
    private Guid? _inspected, _exporting;
    private JumpTarget? _pendingJump, _pendingReveal;
    private QuotePreset? _quoteRequest;
    private SourceSelection? _sourceRequest;
    private string[] _fields = StatusLayout.Daily;
    private int ActiveJobs => ConversationId is { } id ? Desk.Jobs.ActiveCount(id) : 0;
    private bool _drawer, _collapsed, _managing, _hideDetails, _inspect;

    /// <inheritdoc/>
    protected override void OnParametersSet()
    {
        if (_watch is null)
            _noticeCursor = Desk.Updates.NoticeVersion;
        Refresh(reset: true);
        CloseDrawer();
        _watch ??= ObserveAsync(_leaving.Token);
    }

    /// <inheritdoc/>
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender && await Browser.ReadFieldsAsync() is { } fields)
        {
            _fields = StatusLayout.Validate(fields);
            StateHasChanged();
        }
        if (firstRender)
        {
            _noticesEnabled = await Browser.NoticesEnabledAsync();
            StateHasChanged();
        }
        if (_pendingReveal is { } reveal && _history.Any(t => t.Record.TurnId == reveal.TurnId))
        {
            _pendingReveal = null;
            await Browser.RevealTurnAsync(reveal.TurnId, reveal.CallId);
        }
    }

    private async Task ToggleNotices()
    {
        _noticesEnabled = await Browser.SetNoticesAsync(!_noticesEnabled);
        if (!_noticesEnabled)
            _noticeCursor = Desk.Updates.NoticeVersion;
    }

    private void OpenSource(ChangeEventArgs change)
    {
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(change.Value?.ToString() ?? "{}");
            var value = json.RootElement;
            var path = value.GetProperty("path").GetString() ?? throw new InvalidDataException("无效源码位置。");
            SourceReference.Parse(path);
            _sourceTarget = null;
            if (value.TryGetProperty("turn", out var turn) && turn.ValueKind == System.Text.Json.JsonValueKind.String && turn.TryGetGuid(out var id))
            {
                _sourceTarget = FindTurn(id)?.Record.Target ?? throw new InvalidDataException("原轮次未加载，请重新定位。");
                if (_sourceTarget.ProjectId != _project)
                    throw new InvalidDataException("原轮次不属于当前工作区。");
            }
            _browseSource = false;
            _citation = path;
            _inspect = false;
            _inspected = null;
        }
        catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException or InvalidOperationException)
        {
            _error = error.Message;
        }
    }

    private void ToggleSource()
    {
        if (SourceOpen && _browseSource)
        {
            CloseSource();
            return;
        }
        _citation = null;
        _sourceTarget = null;
        _browseSource = true;
        _inspect = false;
    }

    private void CloseSource()
    {
        _citation = null;
        _sourceTarget = null;
        _browseSource = false;
        _sourceWide = false;
    }

    private void ToggleDetails()
    {
        if (SourceOpen)
        {
            CloseSource();
            _hideDetails = false;
            return;
        }
        _hideDetails = !_hideDetails;
    }

    private void OpenDetails()
    {
        CloseSource();
        _inspect = true;
    }

    private void AttachSource(SourceSelection selection)
    {
        if (_thread?.Archived == true)
        {
            _error = "当前对话已归档，请先恢复对话或新建对话后再添加引用。";
            return;
        }
        _sourceRequest = selection;
    }

    private void InspectTurn(Guid id)
    {
        _inspected = id;
    }

    private TurnDetails? FindTurn(Guid id)
    {
        return _running?.Record.TurnId == id ? _running : _history.FirstOrDefault(t => t.Record.TurnId == id);
    }

    private async Task SaveFieldsAsync(string[] fields)
    {
        _fields = StatusLayout.Validate(fields);
        _settings = false;
        await Browser.WriteFieldsAsync(_fields);
    }

    private async Task ObserveAsync(CancellationToken token)
    {
        try
        {
            await foreach (var version in Desk.Updates.WatchAsync(token))
            {
                if (token.IsCancellationRequested)
                    break;
                _version = version;
                Refresh();
                StateHasChanged();
                foreach (var notice in Desk.Updates.NoticesAfter(_noticeCursor))
                {
                    _noticeCursor = notice.Sequence;
                    if (_noticesEnabled)
                        await Browser.NotifyAsync(notice.Id, notice.Text);
                }
                await Task.Delay(50, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { await DispatchExceptionAsync(error); }
    }

    private void Refresh(bool reset = false)
    {
        var before = _thread;
        (_threads, _active) = Desk.View(ConversationId);
        _thread = _threads.FirstOrDefault(t => t.Id == ConversationId);
        if (!ReferenceEquals(_running?.Record, _active?.Turn))
            _running = _active is null ? null : new TurnDetails(_active.Turn, running: true, previous: _running);
        _providers = Desk.Providers.Choices();
        if (reset)
        {
            _count = PageSize;
            _error = null;
            _project = _thread?.Project ?? _nextProject ?? Desk.Options.InitialProject ?? _project;
            _nextProject = null;
            _selection = Checkout;
            _choosing = _settings = _preferences = false;
            _inspected = null;
            _exporting = null;
            _citation = null;
            _sourceTarget = null;
            _browseSource = false;
            _sourceWide = false;
            _selected = _thread?.Model
                ?? _providers.FirstOrDefault(p => p.IsDefault)?.Label;
        }
        if (!_providers.Any(p => p.Label == _selected))
            _selected = null;
        if (ConversationId is null && Checkout?.Recent == false)
        {
            _selection = null;
            _project = "";
        }
        if (reset && _pendingJump is { } jump && _thread is not null && jump.ConversationId == _thread.Id)
        {
            _pendingJump = null;
            LoadThrough(jump.Sequence);
            _pendingReveal = jump;
        }
        else if (reset || _thread != before)
        {
            ReadHistory();
        }
    }

    private void ReadHistory()
    {
        _history = _thread is null ? [] :
            [.. Desk.Read(_thread.Id, _count).Where(r => r.TurnId != _active?.Turn.TurnId).Select(r => new TurnDetails(r))];
    }

    private void LoadThrough(int sequence)
    {
        if (_thread is null)
            return;
        var loaded = Desk.ReadThrough(_thread.Id, sequence, _count);
        var paged = (loaded.Length + PageSize - 1) / PageSize * PageSize;
        _count = Math.Max(_count, Math.Max(PageSize, paged));
        _history = [.. loaded.Where(r => r.TurnId != _active?.Turn.TurnId).Select(r => new TurnDetails(r))];
    }

    private void JumpTo(JumpTarget target)
    {
        CloseDrawer();
        if (ConversationId == target.ConversationId && _thread is not null)
        {
            LoadThrough(target.Sequence);
            _pendingReveal = target;
            return;
        }
        _pendingJump = target;
        Navigation.NavigateTo($"/{target.ConversationId}");
    }

    private void OpenExport(Guid id)
    {
        CloseDrawer();
        _exporting = id;
    }

    private void StartQuote(QuotePreset preset)
    {
        CloseDrawer();
        if (Checkout is null)
        {
            _error = "请先选择工作区，再引用历史记录。";
            return;
        }
        if (_thread?.Archived == true)
        {
            _error = "当前对话已归档，请先恢复对话或新建对话后再添加引用。";
            return;
        }
        _quoteRequest = preset;
    }

    private void SelectHistory((TurnLocation Source, HistoryChoice Choice) selection)
    {
        if (_thread is null)
            return;
        try
        {
            Desk.SelectHistory(_thread, selection.Source, selection.Choice);
            _error = null;
        }
        catch (InvalidDataException error) { _error = error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _error = "无法更新上下文选择，请检查历史目录。";
        }
    }

    private void ChangeGoal((Guid Version, PlanStatus Status) change)
    {
        if (_thread is null || _active is not null)
            return;
        try
        {
            Desk.ChangePlan(_thread.Id, _thread.LastTurn, change.Version, change.Status);
            _error = null;
            Refresh();
        }
        catch (InvalidDataException error) { _error = error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _error = "无法更新目标，请检查历史目录。";
        }
    }

    private void RestoreCurrent()
    {
        if (_thread is not { Archived: true } current)
            return;
        try
        {
            Desk.SetArchived(current, archived: false);
            _error = null;
        }
        catch (InvalidDataException error) { _error = error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _error = "无法恢复对话，请检查历史目录。";
        }
    }

    private void Older()
    {
        if (_thread is null || _history.Length == 0)
            return;
        _count += PageSize;
        var earlier = Desk.ReadEarlier(_thread, _history[0].Record.Sequence, PageSize);
        if (earlier is null)
            Refresh();
        else
            _history = [.. earlier.Select(r => new TurnDetails(r)), .. _history];
    }

    private void CloseDrawer()
    {
        _drawer = false;
        _inspect = false;
    }

    private void CloseDetails()
    {
        _inspect = false;
        _hideDetails = true;
    }

    private void Manage()
    {
        CloseDrawer();
        _managing = true;
    }

    private void ChooseProject(string id)
    {
        _choosing = false;
        if (ConversationId.HasValue)
        {
            _nextProject = id;
            Navigation.NavigateTo("/");
            return;
        }
        _error = null;
        _project = id;
        _selection = Checkout;
    }

    private void ClosePanel(string? id)
    {
        _managing = false;
        Refresh();
        if (id is not null)
            _selected = _providers.SingleOrDefault(p => p.Id == id && p.Primary)?.Label;
    }

    private void Fork(TurnLocation source)
    {
        try
        {
            var id = Desk.Fork(source);
            Navigation.NavigateTo($"/{id}");
        }
        catch (InvalidDataException error) { _error = error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _error = "无法创建分支，请核对原对话和历史目录。";
        }
    }

    private void Delete((ConversationSummary Thread, SavedMemory[] Notes) confirmation)
    {
        var (item, notes) = confirmation;
        CloseDrawer();
        try
        {
            Desk.Delete(item, notes);
            Drafts.Clear((item.Project, item.Id));
            if (ConversationId == item.Id)
                Navigation.NavigateTo("/", replace: true);
            else
                Refresh();
        }
        catch (InvalidDataException error) { _error = error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _error = "无法删除对话，请检查历史目录权限或是否仍在运行。";
        }
    }

    private void FinishEarly(Guid turn)
    {
        if (ConversationId is { } id && !Desk.FinishEarly(id, turn))
            _error = "这一轮已结束或正在收尾。";
    }

    private void Stop(Guid turn)
    {
        if (ConversationId is { } id && !Desk.Interrupt(id, turn, null))
            _error = "这一轮已结束，取消请求没有生效。";
    }

    private void ResolveQuestion((Guid Turn, Guid Question, string? Answer) item)
    {
        try
        {
            _error = ConversationId is { } id && Desk.ResolveQuestion(id, item.Turn, item.Question, item.Answer)
                ? null : "问题或轮次已更新，请核对最新状态。";
            Refresh();
        }
        catch (InvalidDataException error) { _error = error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _error = "无法保存答复，请检查历史目录。";
        }
    }

    private void EditQueue((Guid Turn, int Version, Guid Message, string Text, int Move) item)
    {
        try
        {
            _error = ConversationId is { } id && Desk.EditQueue(id, item.Turn, item.Version, item.Message, item.Text, item.Move)
                ? null : "队列已变化、消息已发送或超过上限，请重新核对。";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _error = "无法更新队列，请检查历史目录。";
        }
    }

    private void Withdraw((Guid Turn, Guid Message) item)
    {
        if (ConversationId is not { } id)
            return;
        try
        {
            if (Desk.Withdraw(id, item.Turn, item.Message) is { } text)
            {
                var key = (_project, ConversationId);
                Drafts[key] = Drafts[key].Append(text);
                _error = null;
            }
            else
            {
                _error = "这条消息已进入请求或已被撤回，请核对对话。";
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _error = "撤回失败，请检查历史目录。";
        }
    }

    private void ContinueTurn(TurnRecord turn)
    {
        if (_active is not null || turn.TurnId != _thread?.LastTurn || turn.ConversationId != ConversationId)
            return;
        var key = (_project, ConversationId);
        if (Drafts[key] != ComposerDraft.Empty)
        {
            _error = "已保留当前草稿。请先处理草稿，再选择继续。";
            return;
        }
        Drafts[key] = ComposerDraft.ForTurn(new("继续", turn.TurnId), turn.Review?.Target, turn.Editing, turn.Planning);
        _error = null;
    }

    private void Restore((TurnRecord Turn, string Text) item)
    {
        if (_active is not null || item.Turn.ConversationId != ConversationId)
            return;
        var key = (_project, ConversationId);
        var compact = ContextCheckpoint.Focus(item.Text) is not null;
        var review = compact ? null : item.Turn.Review?.Target;
        if (Drafts[key].Restore(item.Text, review, !compact && item.Turn.Editing, !compact && item.Turn.Planning) is not { } restored)
        {
            _error = "无法合并到当前草稿。请先复制或发送草稿，再清空输入框恢复消息。";
            return;
        }
        Drafts[key] = restored;
        _error = null;
    }

    private async Task Submit(Composer.Message message)
    {
        _error = null;
        var key = (_project, ConversationId);
        var root = Checkout?.Root;
        bool Current()
        {
            return !_leaving.IsCancellationRequested && key == (_project, ConversationId);
        }

        try
        {
            if (SideQuestion.Parse(message.Prompt) is { } aside)
            {
                var selected = message.RunningTurn is null ? _selected : _active?.Turn.Model;
                var model = _providers.SingleOrDefault(p => p.Label == selected)
                    ?? throw new InvalidDataException("模型已失效，请重新选择。");
                Desk.Providers.VerifyHistoryTransfer(_active?.Turn.Model ?? _thread?.Model, model, message.AllowHistoryTransfer);
                _aside.Start(ConversationId, message.RunningTurn ?? _thread?.LastTurn, model, aside, message.Effort);
                Drafts[key] = Drafts[key] with { Message = DraftText.Empty };
                return;
            }
            if (message.RunningTurn is { } current)
            {
                if (ConversationId is not { } conversation)
                    throw new InvalidDataException("对话已切换，请核对消息。");
                if (message.Queue)
                {
                    if (!Desk.Queue(conversation, current, message.Prompt))
                        throw new InvalidDataException("未能排队。请确认本轮仍在运行，下一轮最多 16 条，合计 8192 个字符。");
                }
                else if (!Desk.Interrupt(conversation, current, message.Prompt))
                {
                    throw new InvalidDataException("未能追加。请确认本轮仍在接收指令，最多 16 条，合计 8192 个字符。");
                }
                Drafts[key] = Drafts[key] with { Message = DraftText.Empty };
                return;
            }

            var choice = _providers.SingleOrDefault(p => p.Label == _selected)
                ?? throw new InvalidDataException("模型已失效，请重新选择。");
            var submitted = Drafts[key];
            var id = await Desk.StartAsync(new(message.Prompt, _project, choice, message.Editing,
                ConversationId, _thread?.LastTurn, message.Reviewed, message.Effort, _selection, message.Record, message.Inputs,
                message.Planning, message.PlanApproval, message.AutoJobContinue, UseRole: message.UseRole, AllowHistoryTransfer: message.AllowHistoryTransfer,
                ExpectedRoutes: message.ExpectedRoutes));
            Drafts.Sent(key, submitted);
            if (!Current())
                return;
            if (ConversationId != id)
                Navigation.NavigateTo($"/{id}");
            else
                Refresh();
        }
        catch (Exception error) when (error is InvalidDataException or WorkspaceException or IOException or UnauthorizedAccessException
            or System.Security.Cryptography.CryptographicException or ArgumentException or FormatException)
        {
            if (Current())
            {
                _error = error switch
                {
                    InvalidDataException => error.Message,
                    WorkspaceBusyException => $"目录已被占用 · {root}。释放后重新发送，或另选工作区。",
                    WorkspaceException => "无法使用此目录，请核对路径与目录身份后重新选择。",
                    _ => "无法开始本轮，请核对提供方密钥、工作区和历史目录。"
                };
            }
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await _leaving.CancelAsync();
        if (_watch is not null)
            await _watch;
        _leaving.Dispose();
    }
}
