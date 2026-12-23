namespace Formlight.Agent.Models;

public sealed partial class ProviderCatalog
{
    private static void ValidateHarness(Settings settings)
    {
        settings.Harness?.Validate(project: false);
        if (settings.ProjectHarness is null)
            return;
        foreach (var (id, project) in settings.ProjectHarness)
        {
            if (string.IsNullOrWhiteSpace(id) || project is null || !Path.IsPathFullyQualified(project.Root))
                throw new InvalidDataException("工作区偏好需要目录身份和绝对路径。");
            project.Settings.Validate(project: true);
        }
    }

    /// <summary>Remote sessions and replaced directories never inherit preferences from a local checkout.</summary>
    public HarnessSettings Harness(string? root = null, string? directoryId = null)
    {
        lock (_gate)
        {
            var saved = directoryId is null ? null : _settings.ProjectHarness?.GetValueOrDefault(directoryId);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var project = saved is not null && saved.Root.Equals(root, comparison) ? saved.Settings : new();
            return new(root, directoryId, _settings.Harness ?? new(), project);
        }
    }

    /// <summary>Commit edited layers in one write, retaining unrelated edits and rejecting stale browser forms.</summary>
    public void SetHarness(HarnessSettings expected, HarnessOverrides? user = null, HarnessOverrides? project = null)
    {
        user?.Validate(project: false);
        project?.Validate(project: true);
        lock (_gate)
        {
            if (Harness(expected.Root, expected.DirectoryId) != expected)
                throw new InvalidDataException("偏好已更新，请重新打开设置。");
            var next = _settings;
            if (user is not null)
                next = next with { Harness = user == new HarnessOverrides() ? null : user };
            if (project is not null)
            {
                if (expected.DirectoryId is not { Length: > 0 } id || expected.Root is null || !Path.IsPathFullyQualified(expected.Root))
                    throw new InvalidDataException("请先选择本机工作区。");
                var entries = new Dictionary<string, ProjectHarness>(_settings.ProjectHarness ?? []);
                if (project == new HarnessOverrides())
                    entries.Remove(id);
                else
                    entries[id] = new(expected.Root, project);
                next = next with { ProjectHarness = entries.Count == 0 ? null : entries };
            }
            if (next == _settings)
                return;
            Commit(next);
        }
        Changed?.Invoke();
    }
}
