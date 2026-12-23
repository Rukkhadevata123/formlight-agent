using System.Text;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Execution;

namespace Formlight.Agent.Hosting;

// Discovery is a host operation. No project document is deserialized as settings or executed.
internal sealed class TurnGuidance(ProviderCatalog providers, IWorkspaceSession session, OutputRedactor redact, HarnessPolicy policy)
{
    private sealed record Skill(string Scope, string Directory, string Name, string Description);

    private readonly Dictionary<string, Skill> _selected = [];
    private readonly string[] _protected = providers.ProtectedPaths();
    private readonly List<GuidanceItem> _items = [];
    internal IReadOnlyList<GuidanceItem> Items => _items;
    internal SkillReader? Reader => _selected.Count == 0 ? null : ReadSkillAsync;

    internal async Task LoadAsync(CancellationToken token)
    {
        var workspace = session.LocalWorkspace;
        workspace?.VerifyIdentity();
        await AddFileAsync("global/AGENTS.md", providers.InstructionsFile, token);
        if (workspace is not null)
        {
            await AddFileAsync("project/AGENTS.md", Path.Combine(workspace.Root, "AGENTS.md"), token);
        }
        else
        {
            // A MiniMcp session has no local directory and does not expose .agents via read_file.
            var response = await session.ReadFileAsync("AGENTS.md", cancellationToken: token);
            token.ThrowIfCancellationRequested();
            if (response.Status is ToolStatus.Unavailable or ToolStatus.Uncertain or ToolStatus.Cancelled)
                throw new InvalidDataException("无法从 MiniMcp 核对项目指令。");
            if (response.Data is { } file)
                AddRules("project/AGENTS.md", file.Content, file.Truncated, token);
        }

        var candidates = new Dictionary<string, Skill>(StringComparer.Ordinal);
        var notes = new List<string>();
        if (workspace is not null)
            await DiscoverAsync("project", Path.Combine(workspace.Root, ".agents", "skills"), candidates, notes, token);
        var root = providers.SkillsDirectory;
        if (workspace is not null && (ProjectWorkspace.ContainsPath(workspace.Root, root) ||
            ProjectWorkspace.ContainsPath(root, workspace.Root)))
        {
            notes.Add("全局技能目录与工作区重叠，已跳过");
        }
        else
        {
            await DiscoverAsync("global", root, candidates, notes, token);
        }
        workspace?.VerifyIdentity();
        AddIndex(candidates, notes, token);
    }

    private async Task AddFileAsync(string source, string path, CancellationToken token)
    {
        try
        {
            var text = await ReadAsync(path, 32 * 1024, token);
            AddRules(source, text, false, token);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (Unavailable(e))
        {
            _items.Add(new(source, "[unavailable]", "无法读取，已跳过"));
        }
    }

    private void AddRules(string source, string text, bool truncated, CancellationToken token)
    {
        text = redact.Text(text.Trim());
        if (text.Length == 0)
            return;
        var keep = InputTokenEstimate.Prefix(text, policy.InstructionTokens, token);
        _items.Add(!truncated && keep.Length == text.Length
            ? new(source, text)
            : new(source, keep + "\n[truncated]", "规则已截短"));
    }

    private async Task DiscoverAsync(string scope, string root, Dictionary<string, Skill> candidates,
        List<string> notes, CancellationToken token)
    {
        const int maximum = 128;
        var invalid = 0;
        var shadowed = 0;
        try
        {
            ProjectWorkspace.RejectLinksInPath(root);
            if (!Directory.Exists(root))
                return;
            var folders = new DirectoryInfo(root).EnumerateDirectories().Take(maximum + 1).ToArray();
            if (folders.Length > maximum)
            {
                notes.Add($"{scope} 超过 {maximum} 个目录，已跳过此来源");
                return;
            }
            foreach (var folder in folders.OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (!SkillHeader.ValidName(folder.Name))
                {
                    invalid++;
                    continue;
                }
                if (candidates.ContainsKey(folder.Name))
                {
                    shadowed++;
                    continue;
                }
                try
                {
                    var path = Path.Combine(folder.FullName, "SKILL.md");
                    var header = await ReadAsync(path, 4096, token, header: true);
                    if (SkillHeader.Description(folder.Name, header) is { } description &&
                        redact.Text(folder.Name) == folder.Name)
                    {
                        candidates.Add(folder.Name, new(scope, folder.FullName, folder.Name, redact.Text(description)));
                        continue;
                    }
                }
                catch (Exception e) when (Unavailable(e)) { }
                invalid++;
            }
        }
        catch (Exception e) when (Unavailable(e))
        {
            notes.Add($"{scope} 目录无法读取");
        }
        if (invalid > 0)
            notes.Add($"{scope} 跳过 {invalid} 项无效技能");
        if (shadowed > 0)
            notes.Add($"项目覆盖 {shadowed} 项同名全局技能");
    }

    private void AddIndex(Dictionary<string, Skill> candidates, List<string> notes, CancellationToken token)
    {
        var remaining = policy.SkillIndexTokens;
        var index = new StringBuilder();
        var shortened = 0;
        foreach (var skill in candidates.Values)
        {
            var description = policy.OmitSkillDescriptions ? "" :
                InputTokenEstimate.Prefix(skill.Description, policy.SkillDescriptionTokens, token);
            var clipped = !policy.OmitSkillDescriptions && description.Length < skill.Description.Length;
            var line = policy.OmitSkillDescriptions ? $"{skill.Scope}/{skill.Name}\n" :
                $"{skill.Scope}/{skill.Name} — {description}{(clipped ? "…" : "")}\n";
            var cost = InputTokenEstimate.CountText(line, remaining, token);
            if (cost > remaining)
                continue;
            remaining -= cost;
            index.Append(line);
            _selected.Add(skill.Name, skill);
            if (clipped)
                shortened++;
        }
        if (policy.OmitSkillDescriptions && _selected.Count > 0)
            notes.Add("已隐藏技能说明");
        if (shortened > 0)
            notes.Add($"缩短 {shortened} 项说明");
        if (_selected.Count < candidates.Count)
            notes.Add($"目录预算省略 {candidates.Count - _selected.Count} 项");
        if (index.Length > 0 || notes.Count > 0)
        {
            _items.Add(new("skill index", index.Length > 0 ? index.ToString() : "[empty]",
                string.Join("，", new[] { $"列出 {_selected.Count} 项" }.Concat(notes))));
        }
    }

    private async Task<SkillDocument?> ReadSkillAsync(string name, string file, CancellationToken token)
    {
        if (!_selected.TryGetValue(name, out var skill) || !ValidDocument(file) || redact.Text(file) != file)
            return null;
        try
        {
            var workspace = skill.Scope == "project" ? session.LocalWorkspace : null;
            workspace?.VerifyIdentity();
            var path = Path.GetFullPath(file, skill.Directory);
            if (!ProjectWorkspace.ContainsPath(skill.Directory, path) || !File.Exists(path))
                return null;
            var text = await ReadAsync(path, 64 * 1024, token);
            workspace?.VerifyIdentity();
            return file == "SKILL.md" && (SkillHeader.Description(name, text) is not { } description ||
                redact.Text(description) != skill.Description)
                ? null : new($"{skill.Scope}/{name}/{file}", redact.Text(text));
        }
        catch (Exception e) when (Unavailable(e))
        {
            return null;
        }
    }

    private static bool ValidDocument(string file)
    {
        return file.Length is > 0 and <= 512 && Path.GetExtension(file) is ".md" or ".txt" &&
            file.Split('/').All(p => p.Length is > 0 and <= 128 && p[0] != '.' && p[^1] is not ('.' or ' ') &&
                p.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or ' ' or '.'));
    }

    private static readonly UTF8Encoding Utf8 = new(false, true);

    private async Task<string> ReadAsync(string path, int limit, CancellationToken token, bool header = false)
    {
        if (_protected.Any(item => ProjectWorkspace.ContainsPath(item, path)))
            throw new IOException();
        ProjectWorkspace.RejectLinksInPath(path);
        await using var stream = ReadOnlyFile.OpenRead(path);
        var buffer = new byte[limit + 1];
        var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token);
        ProjectWorkspace.RejectLinksInPath(path);
        if (header)
            count = SkillHeader.Length(buffer.AsSpan(0, count));
        return count > limit || buffer.AsSpan(0, count).Contains((byte)0)
            ? throw new IOException() : Utf8.GetString(buffer, 0, count).TrimStart('\uFEFF');
    }

    private static bool Unavailable(Exception e)
    {
        return e is IOException or UnauthorizedAccessException or WorkspaceException or ArgumentException;
    }
}
