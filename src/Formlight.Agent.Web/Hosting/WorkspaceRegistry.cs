using System.Text.Json;
using Formlight.Agent.Hosting;
using Formlight.Agent.Models;
using Formlight.Execution;

namespace Formlight.Agent.Web.Hosting;

internal sealed record Checkout(string Id, string Root, string Identity, string? Head, WorkspaceSlot? Slot, bool Recent = true)
{
    internal string Name => Path.GetFileName(Root);
    internal string Reference => Head?.StartsWith("refs/heads/", StringComparison.Ordinal) == true ? Head[11..] :
        Head is null ? "普通目录" : $"分离提交 · {Head}";
}

// Catalogs validate physical paths without reserving them. Only a turn or a job takes a writer.
internal sealed class WorkspaceRegistry(AgentHome home, ProviderCatalog providers)
{
    private sealed record Bookmark(string Id, string Root, string Identity, bool Recent);

    private volatile Checkout[] _items = [];
    private byte[]? _source;
    internal IReadOnlyList<Checkout> Items => _items;
    internal Checkout? Find(string id)
    {
        return _items.FirstOrDefault(item => item.Id == id);
    }

    internal async Task LoadAsync(List<(string Id, string Path)> roots, CancellationToken token)
    {
        var entries = new List<Checkout>();
        foreach (var (id, root) in roots)
        {
            var entry = await InspectAsync(root, token, id);
            CheckDistinct(entries, entry);
            entries.Add(entry);
        }
        _source = Read();
        if (_source is not null)
        {
            var saved = JsonSerializer.Deserialize<Bookmark[]>(_source, JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("Invalid workspace bookmarks.");
            foreach (var item in saved)
            {
                if (!WorkspaceCatalog.ValidId(item.Id) || !Path.IsPathFullyQualified(item.Root))
                    throw new InvalidDataException("Invalid workspace bookmark.");
                if (entries.Any(e => e.Id == item.Id))
                    continue;
                try
                {
                    var current = await InspectAsync(item.Root, token, item.Id);
                    CheckDistinct(entries, current);
                    if (current.Identity == item.Identity)
                    {
                        entries.Add(current with { Recent = item.Recent });
                        continue;
                    }
                }
                catch (Exception e) when (e is WorkspaceException or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // Missing or changed directories keep their historical binding but cannot start a turn.
                }
                entries.Add(new(item.Id, item.Root, item.Identity, null, null, item.Recent));
            }
        }
        _items = [.. entries];
    }

    internal static string LocalPath(string path)
    {
        path = path.Trim().Trim('"');
        var invalid = !Path.IsPathFullyQualified(path) ||
            OperatingSystem.IsWindows() && Path.GetFullPath(path).StartsWith(@"\\", StringComparison.Ordinal);
        return invalid ? throw new WorkspaceException("请选择本机项目的完整路径，避开 Agent 私有目录。")
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    internal async Task<Checkout> InspectAsync(string path, CancellationToken token, string? id = null)
    {
        var root = LocalPath(path);
        if (home.IsPrivateDirectory(root))
            throw new WorkspaceException("不能选择 Agent 私有目录。");
        var previous = _items.FirstOrDefault(c => ProjectWorkspace.SamePath(c.Root, root));
        var current = await ProbeAsync(root, id ?? previous?.Id ?? $"web-{Guid.NewGuid():N}", token);
        if (previous is null)
            return current;
        if (previous.Identity == current.Identity)
            return current with { Slot = previous.Slot ?? current.Slot };
        if (previous.Recent || previous.Slot?.InUse == true)
            throw new WorkspaceException("目录身份已改变。请等待任务结束，从最近列表移除，核对后再添加。");
        // A deliberate new registration gets a fresh ID. Never retarget the original history.
        return current.Id != previous.Id ? current : await ProbeAsync(root, $"web-{Guid.NewGuid():N}", token);
    }

    private async Task<Checkout> ProbeAsync(string root, string id, CancellationToken token)
    {
        var catalog = await home.CreateCatalogAsync([new(new(id), [new(new("main"), root)])], providers.ProtectedPaths(), token);
        var target = catalog.Targets.Single();
        var identity = catalog.GetWorkspace(target.Key).Identity;
        var fingerprint = $"{identity.Device:X16}-{identity.File:X16}";
        return new(id, target.Root, fingerprint, target.Head, new WorkspaceSlot(catalog));
    }

    private static void CheckDistinct(IEnumerable<Checkout> entries, Checkout added)
    {
        if (entries.Any(e => e.Id == added.Id || e.Identity == added.Identity ||
            e.Slot is not null && (ProjectWorkspace.ContainsPath(added.Root, e.Root) || ProjectWorkspace.ContainsPath(e.Root, added.Root))))
        {
            throw new WorkspaceException("目录、项目 ID 重复或工作区相互包含，请使用独立的项目目录。");
        }
    }

    // AgentDesk serializes registry mutations. Admissions recheck the selected slot before publishing.
    internal async Task<Checkout> RegisterAsync(Checkout preview, CancellationToken token)
    {
        var current = await InspectAsync(preview.Root, token, preview.Id);
        if (current.Identity != preview.Identity || current.Head != preview.Head)
            throw new WorkspaceException("目录或 Git 状态已改变，请重新检查。");
        var rest = _items.Where(c => c.Id != current.Id || !ProjectWorkspace.SamePath(c.Root, current.Root))
            .Select(c => !c.Recent && c.Slot?.InUse != true && ProjectWorkspace.SamePath(c.Root, current.Root)
                ? c with { Slot = null } : c).ToArray();
        CheckDistinct(rest, current);
        Save([current, .. rest]);
        return current;
    }

    internal void Forget(string id)
    {
        var item = Find(id) ?? throw new InvalidDataException("工作区已移除。");
        // Existing conversations still need their original ID, even after a restart.
        Save([.. _items.Select(c => c.Id == id ? item with { Recent = false } : c)]);
    }

    private byte[]? Read()
    {
        return File.Exists(home.WorkspaceFile) ? File.ReadAllBytes(home.WorkspaceFile) : null;
    }

    private void Save(Checkout[] entries)
    {
        var path = home.WorkspaceFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (!Read().AsSpan().SequenceEqual(_source))
            throw new InvalidDataException("最近工作区已被其他进程修改，请重启后再操作。");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entries.Select(e => new Bookmark(e.Id, e.Root, e.Identity, e.Recent)),
            JsonSerializerOptions.Web);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
        _source = bytes;
        _items = entries;
    }
}
