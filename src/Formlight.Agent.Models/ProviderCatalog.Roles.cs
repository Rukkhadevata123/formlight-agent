namespace Formlight.Agent.Models;

/// <summary>Role selection refers to a configured deployment, never a credential.</summary>
public sealed record RoleModel(string Provider, string Model, string? Preset = null, string? Effort = null);

/// <summary>Resolved model and source of its selection.</summary>
public sealed record RoleSelection(ProviderChoice Choice, string? Effort, string Source)
{
    /// <summary>The independent origin of an explicit effort override.</summary>
    public string? EffortSource { get; init; }
}

/// <summary>One frozen set of destinations to be confirmed and admitted together.</summary>
public sealed record RoleRoutes(RoleSelection Primary, RoleSelection? Summary);

public sealed partial class ProviderCatalog
{
    /// <summary>Supported roles independent of tool grants.</summary>
    public static IReadOnlyList<string> RoleNames { get; } = Array.AsReadOnly<string>(["ordinary", "review", "plan", "summary"]);

    /// <summary>Read the current role configuration.</summary>
    public RoleModel? Role(string name)
    {
        lock (_gate)
            return _settings.Roles?.GetValueOrDefault(name);
    }

    /// <summary>Update a role, rejecting stale settings forms.</summary>
    public void SetRole(string name, RoleModel? expected, RoleModel? value)
    {
        lock (_gate)
        {
            if (!RoleNames.Contains(name) || Role(name) != expected)
                throw new InvalidDataException("角色设置已更新或无效。");
            if (value is not null)
                ResolveConfigured(value);
            var roles = new Dictionary<string, RoleModel>(_settings.Roles ?? [], StringComparer.Ordinal);
            if (value is null)
                roles.Remove(name);
            else
                roles[name] = value;
            Commit(_settings with { Roles = roles.Count == 0 ? null : roles });
        }
        Changed?.Invoke();
    }

    /// <summary>Explicit turn model wins; role effort overrides a preset when the role applies.</summary>
    public RoleSelection ResolveRole(string name, ProviderChoice fallback, string? effort, bool explicitModel)
    {
        lock (_gate)
        {
            if (!RoleNames.Contains(name))
                throw new InvalidDataException("Unknown model role.");
            if (!explicitModel && Role(name) is { } role)
            {
                var choice = ResolveConfigured(role);
                var selectedEffort = effort ?? role.Effort;
                choice.ResolveEffort(selectedEffort);
                return new(choice, selectedEffort, "role:" + name)
                {
                    EffortSource = effort is not null ? "turn" : role.Effort is not null ? "role:" + name : null
                };
            }
            fallback.ResolveEffort(effort);
            return new(fallback, effort, explicitModel ? "turn" : fallback.Preset is null ? "default" : "preset")
            {
                EffortSource = effort is not null ? "turn" : null
            };
        }
    }

    private ProviderChoice ResolveConfigured(RoleModel role)
    {
        var choice = Choices().SingleOrDefault(p => p.Id == role.Provider && p.Model == role.Model && p.Preset == role.Preset)
            ?? throw new InvalidDataException("角色模型已失效，请核对设置。");
        if (choice.Problem is not null)
            throw new InvalidDataException(choice.Problem);
        choice.ResolveEffort(role.Effort);
        return choice;
    }

    /// <summary>Resolve both routes atomically before any credential reads.</summary>
    public RoleRoutes ResolveRoutes(string name, ProviderChoice fallback, string? effort, bool explicitModel)
    {
        lock (_gate)
        {
            var primary = ResolveRole(name, fallback, effort, explicitModel);
            var summary = Role("summary") is null ? null : ResolveRole("summary", primary.Choice, null, false);
            return new(primary, summary);
        }
    }

    /// <summary>Connect primary and optional independent text-only summary model.</summary>
    public async Task<(ResponsesModelClient Model, OutputRedactor Redact, int MaxRequests)> ConnectRoleAsync(
        RoleRoutes routes, HttpClient http, bool editing, bool allowHistoryTransfer, CancellationToken token)
    {
        var (primary, summary) = routes;
        if (summary is not null)
            VerifyHistoryTransfer(primary.Choice.Label, summary.Choice, allowHistoryTransfer);
        var connection = await ConnectAsync(primary.Choice, http, editing, token, primary.Effort);
        if (summary is not null)
        {
            var (model, redact, _) = await ConnectAsync(summary.Choice, http, false, token, summary.Effort, summaryOnly: true);
            connection.Model.UseSummary(model);
            connection.Redact = connection.Redact.Combine(redact);
        }
        return connection;
    }

    /// <summary>Explicit consent is required before sharing history across deployments.</summary>
    public void VerifyHistoryTransfer(string? previous, ProviderChoice destination, bool consent)
    {
        if (previous is null || previous == destination.Label || consent)
            return;
        var origin = SelectProvider(null, previous);
        if (origin is null || origin.Id != destination.Id || origin.Address != destination.Address)
            throw new InvalidDataException("切换提供方会发送历史问答、摘要和工具证据。请明确确认历史传输。");
    }
}
