using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Formlight.Agent.Web.Components;

// Scoped to one interactive circuit. Only layout preferences cross the browser storage boundary.
internal sealed class DeskInterop(IJSRuntime js) : IAsyncDisposable
{
    private const string ModulePath = "./Components/DeskPanel.razor.js";
    private const string Focus = "focusPanel";
    private const string Exit = "exitPanel";
    private const string Read = "readFields";
    private const string Write = "writeFields";
    private Task<IJSObjectReference>? _module;

    private async Task<T?> InvokeAsync<T>(string method, params object[] args)
    {
        try
        {
            _module ??= js.InvokeAsync<IJSObjectReference>("import", ModulePath).AsTask();
            var module = await _module;
            return await module.InvokeAsync<T?>(method, args);
        }
        catch (JSDisconnectedException) { _module = null; }
        catch (JSException) when (_module?.IsFaulted == true) { _module = null; }
        return default;
    }

    internal async Task<bool> NoticesEnabledAsync()
    {
        return await InvokeAsync<bool>("noticesEnabled");
    }

    internal async Task<bool> SetNoticesAsync(bool enabled)
    {
        return await InvokeAsync<bool>("setNotices", enabled);
    }

    internal Task NotifyAsync(Guid id, string text)
    {
        return InvokeAsync<object>("notify", id.ToString(), text);
    }

    internal Task<int[]?> SelectionAsync(ElementReference text)
    {
        return InvokeAsync<int[]>("selection", text);
    }

    internal Task FocusPanelAsync(ElementReference panel)
    {
        return InvokeAsync<object>(Focus, panel);
    }

    internal Task ExitPanelAsync(ElementReference panel)
    {
        return InvokeAsync<object>(Exit, panel);
    }

    internal Task<string[]?> ReadFieldsAsync()
    {
        return InvokeAsync<string[]>(Read);
    }

    internal Task WriteFieldsAsync(string[] fields)
    {
        return InvokeAsync<object>(Write, (object)fields);
    }

    internal Task RevealTurnAsync(Guid turnId, string? callId = null)
    {
        return InvokeAsync<object>("revealTurn", turnId.ToString(), callId ?? "");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_module is not null)
                await (await _module).DisposeAsync();
        }
        catch (JSDisconnectedException) { }
    }
}
