using Formlight.Agent.Models;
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
    private int _count = 12;
    private ConversationSummary[] _threads = [];
    private ConversationSummary? _thread;
    private ActiveView? _active;
    private ProviderChoice[] _providers = [];
    private string? _selected, _error;
    private string _project = "";
    private TurnDetails[] _history = [];
    private TurnDetails? _running;
    private TurnDetails? Latest => _running ?? _history.LastOrDefault();
    private Checkout Checkout => Desk.Options.Checkouts.First(c => c.Id == _project);
    private bool _drawer, _collapsed, _managing, _hideDetails, _inspect;

    /// <inheritdoc/>
    protected override void OnParametersSet()
    {
        Refresh(reset: true);
        CloseDrawer();
        _watch ??= ObserveAsync(_leaving.Token);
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
                await Task.Delay(50, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { await DispatchExceptionAsync(error); }
    }

    private void Refresh(bool reset = false)
    {
        var before = _thread;
        _threads = Desk.Threads();
        _thread = _threads.FirstOrDefault(t => t.Id == ConversationId);
        _active = _thread is null ? null : Desk.Current(_thread.Id);
        if (!ReferenceEquals(_running?.Record, _active?.Turn))
            _running = _active is null ? null : new TurnDetails(_active.Turn, running: true);
        _providers = Desk.Providers.Choices();
        if (reset)
        {
            _count = 12;
            _error = null;
            _project = _thread?.Project ?? Desk.Options.Checkouts[0].Id;
            _selected = _thread?.Model
                ?? _providers.FirstOrDefault(p => p.IsDefault)?.Label;
        }
        if (!_providers.Any(p => p.Label == _selected))
            _selected = null;
        if (reset || _thread != before)
            ReadHistory();
    }

    private void ReadHistory()
    {
        _history = _thread is null ? [] :
            [.. Desk.Read(_thread.Id, _count).Where(r => r.TurnId != _active?.Turn.TurnId).Select(r => new TurnDetails(r))];
    }

    private void Older()
    {
        _count += 12;
        ReadHistory();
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

    private void ClosePanel(string? id)
    {
        _managing = false;
        Refresh();
        if (id is not null)
            _selected = _providers.SingleOrDefault(p => p.Id == id)?.Label;
    }

    private void Delete(ConversationSummary item)
    {
        CloseDrawer();
        try
        {
            Desk.Delete(item);
            Drafts[(item.Project, item.Id)] = "";
            if (ConversationId == item.Id)
                Navigation.NavigateTo("/", replace: true);
            else
                Refresh();
        }
        catch (InvalidDataException error) { _error = error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _error = "无法删除对话，请检查历史目录权限或是否仍在运行。";
        }
    }

    private void Stop(Guid turn)
    {
        if (ConversationId is { } id && !Desk.Interrupt(id, turn, null))
            _error = "这一轮已结束，取消请求没有生效。";
    }

    private async Task Submit(Composer.Message message)
    {
        _error = null;
        var key = (_project, ConversationId);
        try
        {
            if (message.RunningTurn is { } current && ConversationId is { } conversation)
            {
                if (!Desk.Interrupt(conversation, current, message.Prompt))
                    throw new InvalidDataException("本轮已停止接收更正，请检查执行结果。");
                Drafts[key] = "";
                return;
            }

            var id = await Desk.StartAsync(new(message.Prompt, _project, _selected ?? "", message.Editing,
                ConversationId, _thread?.LastTurn, message.Reviewed));
            if (Drafts[key].Trim() == message.Prompt)
                Drafts[key] = "";
            if (_leaving.IsCancellationRequested || key != (_project, ConversationId))
                return;
            if (ConversationId != id)
                Navigation.NavigateTo($"/{id}");
            else
                Refresh();
        }
        catch (InvalidDataException e) { _error = e.Message; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or WorkspaceException
            or System.Security.Cryptography.CryptographicException or ArgumentException or FormatException)
        {
            _error = "无法开始本轮，请核对提供方密钥、工作区和历史目录。";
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
