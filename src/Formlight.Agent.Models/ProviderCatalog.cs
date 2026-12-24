using System.Text.Json;
using System.Text.Json.Serialization;
using Formlight.Agent.Core;

namespace Formlight.Agent.Models;

/// <summary>Non-secret information shared with UI and script callers.</summary>
public sealed record ProviderChoice(string Id, string Address, string Model, bool IsDefault, string Storage,
    int MaxInputTokens, int MaxOutputTokens, bool Primary, string? ReasoningEffort, string Efforts, int MaxRequests,
    int? MaxEditRequests, TimeLimits Timeouts)
{
    /// <summary>Identify both the deployment and model in history.</summary>
    public string Label => $"{Id} · {Model} · {ModelEndpoint.FormatLabelAddress(Address)}" +
        (Preset is null ? "" : $" · {Preset}");

    /// <summary>Combined display name. Only Model is sent to the endpoint.</summary>
    public string DisplayName => Preset is null ? Model : $"{Model} / {Preset}";
    /// <summary>Null for the base model.</summary>
    public string? Preset { get; init; }
    /// <summary>Differences from the base model.</summary>
    public ModelPreset? Overrides { get; init; }
    /// <summary>Manually specified settings, independent of directory refreshes.</summary>
    public ModelSettings Settings { get; init; } = new();
    /// <summary>Effective, merged metadata.</summary>
    public ModelCapabilities Capabilities { get; init; } = new();
    /// <summary>Last successful directory refresh, if present.</summary>
    public DateTimeOffset? ListedAt { get; init; }
    /// <summary>An unavailable selection stays visible until the user can correct it.</summary>
    public string? Problem { get; init; }
    /// <summary>Provider defaults before any model or preset limits.</summary>
    public int ProviderInput { get; init; }
    /// <summary>Provider output reservation before any model or preset limits.</summary>
    public int ProviderOutput { get; init; }

    /// <summary>Editing inherits the general limit unless the provider has an explicit override.</summary>
    public int RequestLimit(bool editing)
    {
        return editing ? MaxEditRequests ?? MaxRequests : MaxRequests;
    }

    /// <summary>Whether an explicit effort can still be sent after a directory or settings change.</summary>
    public bool SupportsEffort(string effort)
    {
        return Efforts.Split(',', StringSplitOptions.RemoveEmptyEntries).Contains(effort);
    }

    /// <summary>Omission is different from sending an explicit "none".</summary>
    public string? ResolveEffort(string? selection)
    {
        var effort = selection switch { null => ReasoningEffort, "omit" => null, _ => selection };
        return effort is null || SupportsEffort(effort)
            ? effort : throw new InvalidDataException("当前模型没有配置这个思考等级，请重新选择。");
    }
}

/// <summary>Shared provider settings. Each turn uses a fixed endpoint and its matching credential.</summary>
public sealed partial class ProviderCatalog
{
    /// <summary>Default request count for an unconfigured provider.</summary>
    public const int DefaultRequests = 24;
    /// <summary>Reserve at least one tool batch and one summary.</summary>
    public const int MinRequestLimit = 2;
    /// <summary>Bound the number of model calls in one turn, including the summary.</summary>
    public const int MaxRequestLimit = 48;

    private sealed record Profile(string Protocol, Uri Endpoint, string Model, int MaxRequests = DefaultRequests,
        int? MaxEditRequests = null,
        int MaxInputTokens = TokenLimits.DefaultInput, int MaxOutputTokens = TokenLimits.MaxOutput,
        string? ReasoningEffort = null, string? ApiKeyFile = null, string? ProtectedKey = null,
        string? Efforts = null, Dictionary<string, ExtraModel>? AdditionalModels = null, TimeLimits? Timeouts = null,
        ModelSettings? Options = null, Dictionary<string, ModelPreset>? Presets = null, ModelDirectory? Directory = null);
    private sealed record ExtraModel(string? ReasoningEffort = null, string? Efforts = null,
        ModelSettings? Options = null, Dictionary<string, ModelPreset>? Presets = null);
    private sealed record Settings(string? DefaultProvider, Dictionary<string, Profile> Providers,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SkillsDirectory = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HarnessOverrides? Harness = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, ProjectHarness>? ProjectHarness = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, RoleModel>? Roles = null);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly Lock _gate = new();
    private readonly string _file;
    private readonly string _directory;
    private readonly ProviderCredentials _credentials;
    private Settings _settings;
    private byte[]? _source;

    /// <summary>Configuration used by both hosts when no path is supplied.</summary>
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Formlight.Agent", "settings.json");

    /// <summary>Global instructions are stored alongside the active settings file.</summary>
    public string InstructionsFile => Path.Combine(_directory, "AGENTS.md");

    /// <summary>A user-selected, read-only source of skill directories.</summary>
    public string SkillsDirectory { get; }

    /// <summary>Notify connected views only after a successful write.</summary>
    public event Action? Changed;

    /// <summary>Open a registry. A missing file represents an empty first-run configuration.</summary>
    public ProviderCatalog(string file)
    {
        _file = Path.GetFullPath(file);
        _directory = Path.GetDirectoryName(_file)!;
        _credentials = new ProviderCredentials(_directory);
        _source = Read();
        _settings = _source is null ? new(null, []) :
            JsonSerializer.Deserialize<Settings>(_source, Json) ?? throw new InvalidDataException("Invalid provider settings.");
        ValidateHarness(_settings);
        if (_settings.Roles?.Any(pair => !RoleNames.Contains(pair.Key) || pair.Value is null ||
            string.IsNullOrWhiteSpace(pair.Value.Provider) || string.IsNullOrWhiteSpace(pair.Value.Model)) == true)
        {
            throw new InvalidDataException("Invalid model roles.");
        }
        SkillsDirectory = Path.GetFullPath(_settings.SkillsDirectory ?? "skills", _directory);
        if (OperatingSystem.IsWindows() && SkillsDirectory.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("请使用本机技能目录。");
        if (_settings.Providers.Count > 0 && !_settings.Providers.ContainsKey(_settings.DefaultProvider ?? ""))
            throw new InvalidDataException("Select a valid defaultProvider.");
        foreach (var (id, profile) in _settings.Providers)
        {
            if (profile is not { Protocol: "responses" }
                || string.IsNullOrWhiteSpace(profile.ApiKeyFile) == string.IsNullOrWhiteSpace(profile.ProtectedKey))
            {
                throw new InvalidDataException("Expected a Responses model, valid budgets and exactly one credential source.");
            }
            Validate(id, profile.Endpoint, profile.Model);
            if (profile.Directory is { } directory && directory.Endpoint != profile.Endpoint.AbsoluteUri)
                throw new InvalidDataException("目录与当前端点不匹配，请清除该提供方的 directory 后刷新。");
            ValidateRequests(profile.MaxRequests, profile.MaxEditRequests);
            TokenLimits.Validate(profile.MaxInputTokens, profile.MaxOutputTokens);
            profile.Timeouts?.Validate();
            if (profile.AdditionalModels?.ContainsKey(profile.Model) == true)
                throw new InvalidDataException("默认模型不能在附加模型中重复。");
            foreach (var model in DescribeModels(id, profile))
            {
                Validate(id, profile.Endpoint, model.Model);
                if (model.Problem is null)
                    model.ResolveEffort(null);
            }
        }
    }

    /// <summary>Locations that must remain outside the workspaces.</summary>
    public string[] ProtectedPaths()
    {
        lock (_gate)
        {
            return [_file, _credentials.Vault,
                .. _settings.Providers.Values.Where(p => p.ApiKeyFile is not null)
                    .Select(p => _credentials.Resolve(p.ApiKeyFile!))];
        }
    }

    /// <summary>List only the safe descriptors, never key material or local filenames.</summary>
    public ProviderChoice[] Choices()
    {
        lock (_gate)
        {
            return [.. _settings.Providers.SelectMany(pair => DescribeModels(pair.Key, pair.Value))];
        }
    }

    /// <summary>Read the last complete directory without accessing credentials or the network.</summary>
    public ModelDirectory? CachedDirectory(string id)
    {
        lock (_gate)
            return _settings.Providers.GetValueOrDefault(id)?.Directory;
    }

    /// <summary>Refresh one provider on explicit request. Do not hold the settings lock during I/O.</summary>
    public async Task<ModelDirectory> RefreshAsync(ProviderChoice expected, HttpClient http, CancellationToken token)
    {
        Profile profile;
        lock (_gate)
        {
            VerifySource();
            profile = RequireCurrent(expected);
        }
        var key = await _credentials.ReadAsync(expected.Id, profile.Endpoint, profile.ApiKeyFile, profile.ProtectedKey, token);
        var directory = await ModelDiscovery.FetchAsync(http, profile.Endpoint, key, profile.Directory, token);
        foreach (var model in directory.Models.Values)
            Levels(profile.Endpoint, model.Efforts, null);
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(profile, RequireCurrent(expected)))
                throw new InvalidDataException("刷新期间提供方已更新，请重试。");
            var updated = profile with { Directory = directory };
            Commit(_settings with { Providers = new(_settings.Providers) { [expected.Id] = updated } });
        }
        Changed?.Invoke();
        return directory;
    }

    /// <summary>An explicit ID overrides a saved selection. Never substitute the default if either is missing.</summary>
    public ProviderChoice? SelectProvider(string? id, string? label, string? model = null, string? preset = null)
    {
        var all = Choices();
        var selected = all.SingleOrDefault(choice => id is not null ? choice.Id == id && choice.Primary
            : label is not null ? choice.Label == label : choice.IsDefault);
        return (model is null && preset is null) || selected is null ? selected :
            all.SingleOrDefault(choice => choice.Id == selected.Id && choice.Model == (model ?? selected.Model) &&
                choice.Preset == preset);
    }

    /// <summary>Editable protocol presets. Individual models may support fewer levels.</summary>
    public static string SuggestedEfforts(string address)
    {
        return (Uri.TryCreate(address, UriKind.Absolute, out var api) && api.Scheme == Uri.UriSchemeHttps ? api.Host : null) switch
        {
            "api.deepseek.com" => "none,low,high,max",
            "api.openai.com" => "none,minimal,low,medium,high,xhigh,max",
            _ => ""
        };
    }

    private static string Levels(Uri endpoint, string? levels, string? effort)
    {
        var suggested = SuggestedEfforts(endpoint.AbsoluteUri);
        var list = (levels ?? (suggested.Length == 0 ? effort : suggested) ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var invalid = list.Length > 16 || list.Distinct().Count() != list.Length ||
            list.Any(v => v is "omit" || v.Length > 32 || v.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))) ||
            endpoint.Scheme == Uri.UriSchemeHttps && endpoint.Host == "api.deepseek.com" && list.Any(v => !suggested.Split(',').Contains(v));
        return invalid ? throw new InvalidDataException("请核对思考等级列表。使用逗号分隔，不要重复或包含不支持的档位。")
            : string.Join(',', list);
    }

    private IEnumerable<ProviderChoice> DescribeModels(string id, Profile profile)
    {
        foreach (var choice in Describe(profile.Model, true, new(profile.ReasoningEffort, profile.Efforts, profile.Options, profile.Presets)))
            yield return choice;
        if (profile.AdditionalModels is not null)
        {
            foreach (var (name, model) in profile.AdditionalModels)
            {
                if (model is null)
                    throw new InvalidDataException("附加模型的配置不能为空。");
                foreach (var choice in Describe(name, false, model))
                    yield return choice;
            }
        }

        IEnumerable<ProviderChoice> Describe(string name, bool primary, ExtraModel model)
        {
            var settings = model.Options ?? new();
            settings.Rates?.Validate();
            settings.Capabilities?.Validate();
            var remote = profile.Directory?.Models.GetValueOrDefault(name);
            var caps = (remote ?? new ModelCapabilities()).Overlay(settings.Capabilities ?? new());
            caps.Validate();
            var levels = caps.Reasoning == false ? "" : Levels(profile.Endpoint, model.Efforts ?? caps.Efforts, model.ReasoningEffort);
            yield return Choice(null, null);
            if (model.Presets is not null)
            {
                foreach (var (key, preset) in model.Presets)
                {
                    yield return preset is null || string.IsNullOrWhiteSpace(key) || key.Length > 48 || key.Contains('·') || key.Any(char.IsControl)
                        ? throw new InvalidDataException("预设名称无效。") : Choice(key, preset);
                }
            }

            ProviderChoice Choice(string? key, ModelPreset? preset)
            {
                var effort = preset?.Effort switch { "omit" => null, null => model.ReasoningEffort, var value => value };
                var requests = preset?.Requests ?? profile.MaxRequests;
                var edits = preset?.Requests is null ? profile.MaxEditRequests : null;
                ValidateRequests(requests, edits);
                var input = profile.MaxInputTokens;
                var output = profile.MaxOutputTokens;
                string? problem = null;
                try
                {
                    (input, output) = TokenLimits.Resolve(caps, settings.Budget, preset, input, output);
                    if (effort is not null && !levels.Split(',').Contains(effort))
                        problem = "请检查当前模型或预设的思考等级。";
                }
                catch (InvalidDataException error) { problem = error.Message; }
                if (profile.Directory?.Removed.Contains(name) == true)
                    problem = "此模型已从服务端目录移除，请刷新目录或重新选择。";
                return new(id, profile.Endpoint.AbsoluteUri, name, primary && key is null && id == _settings.DefaultProvider,
                    profile.ProtectedKey is not null ? "DPAPI" : "file", input, output, primary && key is null, effort,
                    levels, requests, edits, profile.Timeouts ?? new())
                {
                    Settings = settings,
                    Capabilities = caps,
                    Preset = key,
                    Overrides = preset,
                    Problem = problem,
                    ProviderInput = profile.MaxInputTokens,
                    ProviderOutput = profile.MaxOutputTokens,
                    ListedAt = remote is null ? null : profile.Directory!.FetchedAt
                };
            }
        }
    }

    private Profile RequireCurrent(ProviderChoice expected)
    {
        return expected is not null && _settings.Providers.TryGetValue(expected.Id, out var profile) &&
            DescribeModels(expected.Id, profile).Contains(expected)
            ? profile : throw new InvalidDataException("提供方已更新，请重新选择。");
    }

    /// <summary>Queued work can adopt new request counts. All other choices still require confirmation.</summary>
    public ProviderChoice ForFollowUp(ProviderChoice previous)
    {
        const string changed = "模型设置已更改，请核对后重新发送排队消息。";
        var current = Choices().SingleOrDefault(p => p.Id == previous.Id && p.Model == previous.Model && p.Preset == previous.Preset)
            ?? throw new InvalidDataException(changed);
        var updated = previous with
        {
            MaxRequests = current.MaxRequests,
            MaxEditRequests = current.MaxEditRequests,
            Overrides = previous.Overrides is { } preset ? preset with { Requests = current.Overrides?.Requests } : null
        };
        return updated == current ? current : throw new InvalidDataException(changed);
    }

    /// <summary>Read a fresh credential at admission. Never switch providers on failure.</summary>
    public async Task<(ResponsesModelClient Model, OutputRedactor Redact, int MaxRequests)> ConnectAsync(
        ProviderChoice selected, HttpClient http, bool editing, CancellationToken token, string? effort = null,
        bool summaryOnly = false)
    {
        var id = selected.Id;
        Profile profile;
        lock (_gate)
        {
            VerifySource();
            profile = RequireCurrent(selected);
        }
        if (selected.Problem is { } problem)
            throw new InvalidDataException(problem);
        if (!summaryOnly && selected.Capabilities.Tools == false ||
            selected.Capabilities.InputModalities?.Split(',').Contains("text") == false)
        {
            throw new InvalidDataException("此模型缺少文本输入或工具调用能力，请选择其他模型。");
        }
        var resolved = selected.ResolveEffort(effort);
        var key = await _credentials.ReadAsync(id, profile.Endpoint, profile.ApiKeyFile, profile.ProtectedKey, token);
        var client = new ResponsesModelClient(http, profile.Endpoint, key, selected.Model,
            selected.MaxOutputTokens, resolved, selected.MaxInputTokens, selected.Capabilities, selected.Settings.Rates)
        {
            ModelLabel = selected.Label
        };
        return (client, new OutputRedactor(key), selected.RequestLimit(editing));
    }

    /// <summary>Run an isolated, opt-in connectivity check without loading any workspace, history or real tools.</summary>
    public async Task<ConnectivityReport> ProbeAsync(ProviderChoice selected, HttpClient http,
        CancellationToken token, string? effort = null)
    {
        Profile profile;
        lock (_gate)
        {
            VerifySource();
            profile = RequireCurrent(selected);
        }
        if (selected.Problem is { } problem)
            throw new InvalidDataException(problem);
        var resolved = selected.ResolveEffort(effort);
        var key = await _credentials.ReadAsync(selected.Id, profile.Endpoint, profile.ApiKeyFile, profile.ProtectedKey, token);
        return await ModelConnectivityProbe.RunAsync(http, profile.Endpoint, key, selected, resolved, token);
    }

    /// <summary>Open a separate, explicitly selected search service without exposing its key to the host.</summary>
    public async Task<DeepSeekWebClient> OpenWebAsync(string id, HttpClient http, OutputRedactor chat, CancellationToken token)
    {
        Profile profile;
        lock (_gate)
        {
            VerifySource();
            if (!_settings.Providers.TryGetValue(id, out profile!) || !DeepSeekWebClient.Supports(profile.Endpoint.AbsoluteUri))
                throw new InvalidDataException("联网需要已配置的 DeepSeek 官方提供方，请重新选择。");
        }
        var key = await _credentials.ReadAsync(id, profile.Endpoint, profile.ApiKeyFile, profile.ProtectedKey, token);
        return new DeepSeekWebClient(http, id, key, chat);
    }

    /// <summary>Add a provider or rotate its key without changing its endpoint or budgets.</summary>
    public void Save(string id, string address, string model, string key, bool replace, bool allowPrivateFile = false)
    {
        var endpoint = ModelEndpoint.Parse(address);
        Validate(id, endpoint, model);
        key = ProviderCredentials.Validate(key.Trim());
        lock (_gate)
        {
            VerifySource();
            _settings.Providers.TryGetValue(id, out var previous);
            if (replace != (previous is not null) ||
                previous is not null && (previous.Endpoint.AbsoluteUri != endpoint.AbsoluteUri || previous.Model != model))
            {
                throw new InvalidDataException("提供方 ID 已占用或配置已变更，请重新检查。");
            }
            var entry = previous ?? new Profile("responses", endpoint, model);
            var (file, blob) = _credentials.Save(id, endpoint, key, allowPrivateFile);
            entry = entry with { ApiKeyFile = file, ProtectedKey = blob, Directory = null };
            var profiles = new Dictionary<string, Profile>(_settings.Providers) { [id] = entry };
            Commit(_settings with { DefaultProvider = _settings.DefaultProvider ?? id, Providers = profiles });
        }
        Changed?.Invoke();
    }

    /// <summary>Edit a model without duplicating the provider's credential or connection settings.</summary>
    public void ConfigureModel(ProviderChoice expected, string model, string levels, string? effort, bool remove = false,
        ModelSettings? settings = null)
    {
        lock (_gate)
        {
            var current = RequireCurrent(expected);
            Validate(expected.Id, current.Endpoint, model);
            var extra = new Dictionary<string, ExtraModel>(current.AdditionalModels ?? []);
            if (model != expected.Model && (remove || model == current.Model || extra.ContainsKey(model)))
                throw new InvalidDataException("模型已存在或配置已更改，请重新选择。");
            if (model == current.Model && remove)
                throw new InvalidDataException("不能单独移除主模型。");
            if (expected.Preset is not null)
                throw new InvalidDataException("请选择基础模型。");
            var normalized = Levels(current.Endpoint, levels, effort);
            var options = (settings ?? (expected.Model == model ? expected.Settings : new())) with { UpdatedAt = DateTimeOffset.UtcNow };
            if (model == current.Model)
                current = current with { Efforts = normalized, ReasoningEffort = effort, Options = options };
            else if (remove)
                extra.Remove(model);
            else
                extra[model] = new(effort, normalized, options, extra.GetValueOrDefault(model)?.Presets);
            current = current with { AdditionalModels = extra };
            if (!remove)
                ValidateModel(expected.Id, current, model);
            var entries = new Dictionary<string, Profile>(_settings.Providers) { [expected.Id] = current };
            Commit(_settings with { Providers = entries });
        }
        Changed?.Invoke();
    }

    private void ValidateModel(string id, Profile profile, string model)
    {
        foreach (var choice in DescribeModels(id, profile).Where(c => c.Model == model))
        {
            if (choice.Problem is { } problem)
                throw new InvalidDataException(problem);
        }
    }

    /// <summary>Create, replace or remove one named set of parameter differences.</summary>
    public void SetPreset(ProviderChoice expected, string name, ModelPreset? preset)
    {
        lock (_gate)
        {
            var current = RequireCurrent(expected);
            var model = expected.Model;
            var alternate = current.AdditionalModels?.GetValueOrDefault(model);
            var items = new Dictionary<string, ModelPreset>((alternate is null ? current.Presets : alternate.Presets) ?? []);
            if (expected.Preset != (items.ContainsKey(name) ? name : null))
                throw new InvalidDataException("预设已更改，请重新选择。");
            if (preset is null)
                items.Remove(name);
            else
                items[name] = preset;
            current = alternate is null ? current with { Presets = items } : current with
            {
                AdditionalModels = new(current.AdditionalModels!) { [model] = alternate with { Presets = items } }
            };
            if (preset is not null)
                ValidateModel(expected.Id, current, model);
            Commit(_settings with { Providers = new(_settings.Providers) { [expected.Id] = current } });
        }
        Changed?.Invoke();
    }

    /// <summary>Validate both mode limits, including the optional edit override.</summary>
    public static bool ValidRequestLimits(int requests, int? editRequests)
    {
        return requests is >= MinRequestLimit and <= MaxRequestLimit &&
            editRequests is null or >= MinRequestLimit and <= MaxRequestLimit;
    }

    private static void ValidateRequests(int requests, int? editRequests)
    {
        if (!ValidRequestLimits(requests, editRequests))
            throw new InvalidDataException($"每轮模型请求上限须在 {MinRequestLimit} 到 {MaxRequestLimit} 次之间。");
    }

    /// <summary>Update budgets for future turns without asking for the key again.</summary>
    public void SetLimits(ProviderChoice expected, int input, int output, TimeLimits timeouts, int requests, int? editRequests)
    {
        ValidateRequests(requests, editRequests);
        TokenLimits.Validate(input, output);
        timeouts.Validate();
        lock (_gate)
        {
            var current = RequireCurrent(expected);
            var entries = new Dictionary<string, Profile>(_settings.Providers)
            {
                [expected.Id] = current with
                {
                    MaxInputTokens = input,
                    MaxOutputTokens = output,
                    Timeouts = timeouts,
                    MaxRequests = requests,
                    MaxEditRequests = editRequests
                }
            };
            Commit(_settings with { Providers = entries });
        }
        Changed?.Invoke();
    }

    /// <summary>Change the default for new conversations, or forget the chosen provider. External files are retained.</summary>
    public void Update(ProviderChoice expected, bool remove)
    {
        if (!expected.Primary)
            throw new InvalidDataException("请从主模型管理提供方。");
        lock (_gate)
        {
            RequireCurrent(expected);
            var entries = new Dictionary<string, Profile>(_settings.Providers);
            var next = expected.Id;
            if (remove)
            {
                entries.Remove(expected.Id);
                if (expected.IsDefault && entries.Count > 0)
                    throw new InvalidDataException("请先指定其他默认提供方。");
                next = entries.Count == 0 ? null : _settings.DefaultProvider;
            }
            Commit(_settings with { DefaultProvider = next, Providers = entries });
        }
        Changed?.Invoke();
    }

    private static void Validate(string id, Uri endpoint, string model)
    {
        if (id.Length is 0 or > 48 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidDataException("提供方 ID 限 1–48 个英文字母、数字、连字符或下划线。");
        ModelEndpoint.RequireValid(endpoint);
        if (model.Length is 0 or > 160 || model.Any(char.IsWhiteSpace))
            throw new InvalidDataException("请检查模型 ID，不能包含空白。");
    }

    private byte[]? Read()
    {
        if (!File.Exists(_file))
            return null;
        using var source = File.Open(_file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var data = new MemoryStream();
        source.CopyTo(data);
        return data.ToArray();
    }

    private void VerifySource()
    {
        if (!Read().AsSpan().SequenceEqual(_source))
            throw new InvalidDataException("配置文件已在外部修改，请重启宿主重新载入。");
    }

    private void Commit(Settings settings)
    {
        Directory.CreateDirectory(_directory);
        using var writer = File.Open(_file + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        VerifySource();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings, Json);
        var temp = $"{_file}.{Guid.NewGuid():N}.tmp";
        using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(bytes);
            output.Flush(true);
        }
        if (_source is null)
            File.Move(temp, _file);
        else
            File.Replace(temp, _file, null);
        _source = bytes;
        _settings = settings;
    }
}
