using Formlight.Agent.Web.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Formlight.Agent.Checks.Fixtures;

internal static class DeskFixture
{
    internal static Task<WebOptions> ConfigureLocalAsync(WorkspaceFixture files, CancellationToken token = default)
    {
        Directory.CreateDirectory(files.First);
        return ConfigureAsync(files.Settings, token, "--root", files.First);
    }

    internal static async Task<WebOptions> ConfigureAsync(string settings, CancellationToken token, params string[] roots)
    {
        var options = await WebOptions.LoadAsync(["--settings", settings, .. roots], token);
        options.Providers.Save("fixture", "https://provider.invalid/api", "test", "dummy-fixture", false, true);
        return options;
    }

    internal static AgentDesk Open(WebOptions options, HttpMessageHandler transport)
    {
        return new AgentDesk(options, transport, new Lifetime(), NullLogger<AgentDesk>.Instance);
    }

    // WatchAsync subscribes before yielding the current version. The condition may already be true.
    internal static async Task WaitAsync(AgentDesk desk, Func<bool> condition, CancellationToken token)
    {
        using var timeout = token.CanBeCanceled ? null : new CancellationTokenSource(TimeSpan.FromSeconds(7));
        await foreach (var _ in desk.Updates.WatchAsync(timeout?.Token ?? token))
        {
            if (condition())
                return;
        }
        throw new InvalidOperationException("Desk subscription ended before the expected state.");
    }

    internal static Task FinishedAsync(AgentDesk desk, Guid id, CancellationToken token)
    {
        return WaitAsync(desk, () => desk.Current(id) is null, token);
    }

    internal sealed class Lifetime(CancellationToken stopping = default) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => default;
        public CancellationToken ApplicationStopping => stopping;
        public CancellationToken ApplicationStopped => default;

        public void StopApplication() { }
    }
}
