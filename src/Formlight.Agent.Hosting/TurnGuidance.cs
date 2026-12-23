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
            var response = await session.ReadFileAsync("AGENTS.md", cancellationToken: token);
            token.ThrowIfCancellationRequested();
            if (response.Status is ToolStatus.Unavailable or ToolStatus.Uncertain or ToolStatus.Cancelled)
                throw new InvalidDataException("无法从 MiniMcp 核对项目指令。");
            if (response.Data is { } file)
                AddRules("project/AGENTS.md", file.Content, file.Truncated, token);
        }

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
        AddIndex(candidates, notes, token);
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
        foreach (var skill in candidates.Values)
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
