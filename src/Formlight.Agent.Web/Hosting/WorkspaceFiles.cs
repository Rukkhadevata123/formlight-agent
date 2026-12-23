using Formlight.Agent.Hosting;
using Formlight.Agent.Tools;
using Formlight.Execution;

namespace Formlight.Agent.Web.Hosting;

internal static class WorkspaceFiles
{
    internal static Task<FileMatches> DiscoverAsync(Checkout checkout, string name, CancellationToken token)
    {
        return InSessionAsync(checkout, async session =>
        {
            var result = await session.FindFilesAsync(new(Name: name.Length == 0 ? null : name, Limit: 200), token);
            token.ThrowIfCancellationRequested();
            return result.Data ?? throw new InvalidDataException("无法列出项目文件。");
        }, token);
    }

    internal static Task<SourcePreview> ReadAsync(Checkout checkout, SourceReference source, CancellationToken token,
        bool showContext = false)
    {
        return InSessionAsync(checkout, session => source.ReadAsync(session, token, showContext), token);
    }

    private static async Task<T> InSessionAsync<T>(Checkout checkout, Func<IWorkspaceSession, Task<T>> read,
        CancellationToken token)
    {
        var slot = checkout.Slot ?? throw new InvalidDataException("原工作区不可用。");
        await using var lease = await slot.AcquireAsync(token);
        await using var session = await lease.Host.OpenAsync(checkout.Id, "main", cancellationToken: token);
        var head = session.Target.Branch is { } branch ? "refs/heads/" + branch : session.Target.Commit;
        return session.Target.DirectoryId == checkout.Identity && head == checkout.Head
            ? await read(session)
            : throw new InvalidDataException("工作区发生变化，请重新选择。");
    }
}
