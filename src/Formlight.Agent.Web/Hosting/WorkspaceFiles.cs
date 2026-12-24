using Formlight.Agent.Core;
using Formlight.Agent.Hosting;
using Formlight.Agent.Tools;
using Formlight.Execution;

namespace Formlight.Agent.Web.Hosting;

internal static class WorkspaceFiles
{
    internal static Task<CommandPreview> CommandAsync(Checkout checkout, Formlight.Agent.Models.ProviderCatalog providers, string invocation, CancellationToken token)
    {
        return InSessionAsync(checkout, session => CommandTemplates.PreviewAsync(providers, session, invocation, token), token);
    }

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
        bool showContext = false, WorkspaceBinding? expected = null)
    {
        return InSessionAsync(checkout, session =>
        {
            return expected is not null && session.Target != expected
                ? throw new InvalidDataException("原轮次的工作区或 Git 引用已改变。")
                : source.ReadAsync(session, token, showContext);
        }, token);
    }

    internal static Task<DirectoryListing> BrowseAsync(Checkout checkout, string directory, CancellationToken token)
    {
        return InSessionAsync(checkout, async session =>
        {
            var result = await session.ListDirectoryAsync(new(directory), token);
            token.ThrowIfCancellationRequested();
            return result.Data ?? throw new InvalidDataException("无法列出目录。");
        }, token);
    }

    internal static Task<BuildDiagnostic[]> DiagnosticsAsync(Checkout checkout, WorkspaceBinding expected, string workdir, string? log, CancellationToken token)
    {
        var candidates = BuildDiagnostics.Parse(checkout.Root, workdir, log);
        return candidates.Length == 0
            ? Task.FromResult(Array.Empty<BuildDiagnostic>())
            : InSessionAsync<BuildDiagnostic[]>(checkout, async session =>
        {
            if (session.Target != expected)
                return [];
            List<BuildDiagnostic> verified = [];
            foreach (var item in candidates)
            {
                try
                {
                    await new SourceReference(item.Path, item.Line, item.Line).ReadAsync(session, token);
                    verified.Add(item);
                }
                catch (Exception error) when (error is WorkspaceException or InvalidDataException or IOException or UnauthorizedAccessException) { }
            }
            return [.. verified];
        }, token);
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
