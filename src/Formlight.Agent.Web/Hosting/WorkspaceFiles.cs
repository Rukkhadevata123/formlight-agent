using Formlight.Agent.Hosting;
using Formlight.Agent.Tools;
using Formlight.Execution;

namespace Formlight.Agent.Web.Hosting;

// Search file names only, once per open picker. Opening a result still requires a normal Execution read.
internal static class WorkspaceFiles
{
    private static readonly HashSet<string> Excluded =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "bin", "obj", "node_modules", "build", "target", "out", "dist", "vendor", "third_party",
        "tunnel-token", "local-mcp-token"
    ];

    internal static (List<string> Paths, bool Limited) Discover(Checkout checkout, string[] protectedPaths,
        CancellationToken token)
    {
        var workspace = RequireSlot(checkout).Workspace;
        var paths = new List<string>();
        var pending = new Queue<DirectoryInfo>();
        pending.Enqueue(new(workspace.Root));
        var remaining = 25000;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden };
        while (pending.TryDequeue(out var folder) && remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            ProjectWorkspace.RejectLinksInPath(folder.FullName);
            foreach (var item in folder.EnumerateFileSystemInfos("*", options))
            {
                token.ThrowIfCancellationRequested();
                if (--remaining == 0)
                    break;
                if (item.Name.StartsWith('.') || Excluded.Contains(item.Name) ||
                    item.Extension.ToLowerInvariant() is ".pfx" or ".pem" or ".key" or ".p12" ||
                    protectedPaths.Any(p => ProjectWorkspace.SamePath(p, item.FullName)))
                {
                    continue;
                }
                if (item is DirectoryInfo directory)
                {
                    pending.Enqueue(directory);
                }
                else if (item is FileInfo { Length: > 0 and <= 262144 })
                {
                    var path = Path.GetRelativePath(workspace.Root, item.FullName).Replace(Path.DirectorySeparatorChar, '/');
                    if (WorkspaceText.ValidPath(path) && !path.Any(char.IsControl))
                        paths.Add(path);
                }
            }
        }
        workspace.VerifyIdentity();
        paths.Sort(StringComparer.Ordinal);
        return (paths, remaining == 0);
    }

    internal static async Task<SourcePreview> ReadAsync(Checkout checkout, SourceReference source, CancellationToken token,
        bool showContext = false)
    {
        await using var lease = await RequireSlot(checkout).AcquireAsync(token);
        await using var session = await lease.Host.OpenAsync(checkout.Id, "main", cancellationToken: token);
        var head = session.Target.Branch is { } branch ? "refs/heads/" + branch : session.Target.Commit;
        return session.Target.DirectoryId == checkout.Identity && head == checkout.Head
            ? await source.ReadAsync(session, token, showContext)
            : throw new InvalidDataException("工作区发生变化，请重新选择。");
    }

    private static WorkspaceSlot RequireSlot(Checkout checkout)
    {
        return checkout.Slot ?? throw new InvalidDataException("原工作区不可用。");
    }
}
