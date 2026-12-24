using System.Text;
using Formlight.Agent.Core;
using Formlight.Agent.Models;
using Formlight.Agent.Tools;
using Formlight.Execution;

namespace Formlight.Agent.Hosting;

// Discovery is a host operation. No project document is deserialized as settings or executed.
internal sealed class TurnGuidance(ProviderCatalog providers, IWorkspaceSession session, OutputRedactor redact, HarnessPolicy policy)
{
    private sealed record Skill(string Scope, ISkillDirectory Directory, string Name, string Description);

    private readonly Dictionary<string, Skill> _selected = [];
    private readonly HashSet<string> _opened = [];
    internal IReadOnlySet<string> OpenedSkills => _opened;
    private readonly string[] _protected = providers.ProtectedPaths();
    private readonly List<GuidanceItem> _items = [];
    internal IReadOnlyList<GuidanceItem> Items => _items;
    internal SkillReader? Reader => _selected.Count == 0 ? null : ReadSkillAsync;

    internal async Task LoadAsync(CancellationToken token, IEnumerable<string>? paths = null, IEnumerable<string>? manualSkills = null)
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
            var response = await session.ReadFileAsync("AGENTS.md", cancellationToken: token);
            token.ThrowIfCancellationRequested();
            if (response.Status is ToolStatus.Unavailable or ToolStatus.Uncertain or ToolStatus.Cancelled)
                throw new InvalidDataException("无法从 MiniMcp 核对项目指令。");
            if (response.Data is { } file)
                AddRules("project/AGENTS.md", file.Content, file.Truncated, token);
        }

        await LoadScopedAsync(paths ?? [], token);
        var requested = (manualSkills ?? []).Distinct(StringComparer.Ordinal).ToArray();
        if (requested.Length > 4 || requested.Any(n => !SkillDirectory.ValidName(n)))
            throw new InvalidDataException("最多手动选择四个有效技能名称。");
        var candidates = new Dictionary<string, Skill>(StringComparer.Ordinal);
        var notes = new List<string>();
        await DiscoverAsync("project", session.ProjectSkills(_protected), candidates, notes, token);
        var root = providers.SkillsDirectory;
        if (workspace is not null && (ProjectWorkspace.ContainsPath(workspace.Root, root) ||
            ProjectWorkspace.ContainsPath(root, workspace.Root)))
        {
            notes.Add("全局技能目录与工作区重叠，已跳过");
        }
        else
        {
            await DiscoverAsync("global", new SkillDirectory(root, _protected), candidates, notes, token);
        }
        workspace?.VerifyIdentity();
        foreach (var name in requested)
        {
            if (!candidates.TryGetValue(name, out var skill))
                throw new InvalidDataException($"技能不可用：{name}");
            _selected.Add(name, skill);
            var doc = await ReadSkillAsync(name, "SKILL.md", token) ?? throw new InvalidDataException($"技能正文不可用：{name}");
            AddRules(doc.Source, doc.Content, false, token);
            _opened.Add(name);
        }
        AddIndex(candidates, notes, token);
    }

    private async Task LoadScopedAsync(IEnumerable<string> paths, CancellationToken token)
    {
        var targets = paths.Distinct(StringComparer.Ordinal).ToArray();
        if (targets.Length > 32)
            _items.Add(new("directory conventions", "[omitted]", $"省略 {targets.Length - 32} 个目标路径"));
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in targets.Take(32))
        {
            var target = SourceReference.Parse(path).Path;
            var parts = target.Split('/');
            if (parts.Length > 32)
                throw new InvalidDataException("规则目标目录层级过深。");
            for (var i = 1; i < parts.Length; i++)
                dirs.Add(string.Join('/', parts.Take(i)));
        }
        var remaining = policy.InstructionTokens;
        foreach (var dir in dirs.OrderBy(d => d.Count(c => c == '/')).ThenBy(d => d, StringComparer.Ordinal).Take(32))
        {
            var path = dir + "/AGENTS.md";
            var source = redact.Text($"project/{path} (scope: {dir}/)");
            if (remaining <= 0)
            {
                _items.Add(new(source, "[omitted]", "子目录规则预算耗尽"));
                continue;
            }
            var before = _items.Count;
            var result = await session.ReadFileAsync(path, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            if (result.Data is { } file && result.Status == ToolStatus.Completed)
            {
                AddRules(source, file.Content, file.Truncated, token);
            }
            else if (result.Status is ToolStatus.Unavailable or ToolStatus.Uncertain or ToolStatus.Cancelled ||
                session.LocalWorkspace is { } local && File.Exists(Path.GetFullPath(Path.Combine(local.Root, path))))
            {
                _items.Add(new(source, "[unavailable]", "子目录规则无法核实"));
            }
            if (_items.Count == before)
                continue;
            var item = _items[^1];
            var keep = InputTokenEstimate.Prefix(item.Text, remaining, token);
            remaining -= InputTokenEstimate.CountText(keep, remaining, token);
            if (keep.Length < item.Text.Length)
                _items[^1] = item with { Text = keep + "\n[truncated]", Note = "子目录规则预算截短" };
        }
        if (dirs.Count > 32)
            _items.Add(new("directory conventions", "[omitted]", $"省略 {dirs.Count - 32} 个目录"));
    }

    private async Task AddFileAsync(string source, string path, CancellationToken token)
    {
        try
        {
            var text = await SkillDirectory.ReadInstructionsAsync(path, _protected, token);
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

    private async Task DiscoverAsync(string scope, ISkillDirectory directory, Dictionary<string, Skill> candidates,
        List<string> notes, CancellationToken token)
    {
        SkillIndex index;
        try
        {
            index = await directory.ListAsync(token);
        }
        catch (Exception e) when (Unavailable(e))
        {
            notes.Add($"{scope} 目录无法读取");
            return;
        }
        if (index.TooMany)
        {
            notes.Add($"{scope} 超过 {SkillDirectory.MaxSkills} 个目录，已跳过此来源");
            return;
        }

        var invalid = index.Invalid;
        var shadowed = 0;
        foreach (var skill in index.Skills)
        {
            token.ThrowIfCancellationRequested();
            if (redact.Text(skill.Name) != skill.Name)
                invalid++;
            else if (!candidates.TryAdd(skill.Name, new(scope, directory, skill.Name, redact.Text(skill.Description))))
                shadowed++;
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
        var listed = 0;
        foreach (var skill in candidates.Values.OrderByDescending(s => _selected.ContainsKey(s.Name)))
        {
            var description = policy.OmitSkillDescriptions ? "" :
                InputTokenEstimate.Prefix(skill.Description, policy.SkillDescriptionTokens, token);
            var clipped = !policy.OmitSkillDescriptions && description.Length < skill.Description.Length;
            // Keep the exact read_skill argument first. A scope/name label looks like a path.
            var detail = policy.OmitSkillDescriptions ? "" : $" — {description}{(clipped ? "…" : "")}";
            var line = $"{skill.Name} ({skill.Scope}){detail}\n";
            var cost = InputTokenEstimate.CountText(line, remaining, token);
            if (cost > remaining)
                continue;
            remaining -= cost;
            index.Append(line);
            listed++;
            _selected.TryAdd(skill.Name, skill);
            if (clipped)
                shortened++;
        }
        if (policy.OmitSkillDescriptions && _selected.Count > 0)
            notes.Add("已隐藏技能说明");
        if (shortened > 0)
            notes.Add($"缩短 {shortened} 项说明");
        if (listed < candidates.Count)
            notes.Add($"目录预算省略 {candidates.Count - listed} 项");
        if (_opened.Count > 0)
            notes.Add($"手动载入 {_opened.Count} 项正文");
        if (index.Length > 0 || notes.Count > 0)
        {
            _items.Add(new("skill index", index.Length > 0 ? index.ToString() : "[empty]",
                string.Join("，", new[] { $"列出 {listed} 项" }.Concat(notes))));
        }
    }

    private async Task<SkillDocument?> ReadSkillAsync(string name, string file, CancellationToken token)
    {
        if (!_selected.TryGetValue(name, out var skill) || !SkillDirectory.ValidDocument(file) || redact.Text(file) != file)
            return null;
        try
        {
            var document = await skill.Directory.ReadAsync(name, file, token);
            return redact.Text(document.Description) == skill.Description
                ? new($"{skill.Scope}/{name}/{file}", redact.Text(document.Content)) : null;
        }
        catch (Exception e) when (Unavailable(e))
        {
            return null;
        }
    }

    private static bool Unavailable(Exception e)
    {
        return e is IOException or UnauthorizedAccessException or WorkspaceException or ArgumentException;
    }
}
