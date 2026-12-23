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
    public string Label => $"{Id} · {Model} · {Address["https://".Length..].TrimEnd('/')}";

    /// <summary>Editing inherits the general limit unless the provider has an explicit override.</summary>
    public int RequestLimit(bool editing)
    {
        return editing ? MaxEditRequests ?? MaxRequests : MaxRequests;
    }

    /// <summary>Omission is different from sending an explicit "none".</summary>
    public string? ResolveEffort(string? selection)
    {
        var effort = selection switch { null => ReasoningEffort, "omit" => null, _ => selection };
        return effort is null || Efforts.Split(',', StringSplitOptions.RemoveEmptyEntries).Contains(effort)
            ? effort : throw new InvalidDataException("当前模型没有配置这个思考等级，请重新选择。");
    }
}

/// <summary>Shared provider settings. Each turn uses a fixed endpoint and its matching credential.</summary>
public sealed class ProviderCatalog
{
    /// <summary>Default request count for an unconfigured provider.</summary>
    public const int DefaultRequests = 6;
    /// <summary>Reserve at least one tool batch and one summary.</summary>
    public const int MinRequestLimit = 2;
    /// <summary>Bound the number of model calls in one turn, including the summary.</summary>
    public const int MaxRequestLimit = 32;

    private sealed record Profile(string Protocol, Uri Endpoint, string Model, int MaxRequests = DefaultRequests,
        int? MaxEditRequests = null,
        int MaxInputTokens = TokenLimits.DefaultInput, int MaxOutputTokens = TokenLimits.MaxOutput,
        string? ReasoningEffort = null, string? ApiKeyFile = null, string? ProtectedKey = null,
        string? Efforts = null, Dictionary<string, ExtraModel>? AdditionalModels = null, TimeLimits? Timeouts = null);
    private sealed record ExtraModel(string? ReasoningEffort = null, string? Efforts = null);
    private sealed record Settings(string? DefaultProvider, Dictionary<string, Profile> Providers);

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
            ValidateRequests(profile.MaxRequests, profile.MaxEditRequests);
            TokenLimits.Validate(profile.MaxInputTokens, profile.MaxOutputTokens);
            profile.Timeouts?.Validate();
            if (profile.AdditionalModels?.ContainsKey(profile.Model) == true)
                throw new InvalidDataException("默认模型不能在附加模型中重复。");
            foreach (var model in DescribeModels(id, profile))
            {
                Validate(id, profile.Endpoint, model.Model);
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

    /// <summary>An explicit ID overrides a saved selection. Never substitute the default if either is missing.</summary>
    public ProviderChoice? SelectProvider(string? id, string? label, string? model = null)
    {
        var all = Choices();
        var selected = all.SingleOrDefault(choice => id is not null ? choice.Id == id && choice.Primary
            : label is not null ? choice.Label == label : choice.IsDefault);
        return model is null || selected is null ? selected :
            all.SingleOrDefault(choice => choice.Id == selected.Id && choice.Model == model);
    }

    /// <summary>Editable protocol presets. Individual models may support fewer levels.</summary>
    public static string SuggestedEfforts(string address)
    {
        return (Uri.TryCreate(address, UriKind.Absolute, out var api) ? api.Host : null) switch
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
            endpoint.Host == "api.deepseek.com" && list.Any(v => !suggested.Split(',').Contains(v));
        return invalid ? throw new InvalidDataException("请核对思考等级列表。使用逗号分隔，不要重复或包含不支持的档位。")
            : string.Join(',', list);
    }

    private IEnumerable<ProviderChoice> DescribeModels(string id, Profile profile)
    {
        yield return Describe(profile.Model, true, profile.ReasoningEffort, profile.Efforts);
        if (profile.AdditionalModels is not null)
        {
            foreach (var (name, model) in profile.AdditionalModels)
            {
                yield return model is null ? throw new InvalidDataException("附加模型的配置不能为空。")
                    : Describe(name, false, model.ReasoningEffort, model.Efforts);
            }
        }

        ProviderChoice Describe(string name, bool primary, string? effort, string? levels)
        {
            return new(id, profile.Endpoint.AbsoluteUri, name, primary && id == _settings.DefaultProvider,
                profile.ProtectedKey is not null ? "DPAPI" : "file", profile.MaxInputTokens, profile.MaxOutputTokens,
                primary, effort, Levels(profile.Endpoint, levels, effort), profile.MaxRequests, profile.MaxEditRequests,
                profile.Timeouts ?? new());
        }
    }

    private Profile RequireCurrent(ProviderChoice expected)
    {
        return expected is not null && _settings.Providers.TryGetValue(expected.Id, out var profile) &&
            DescribeModels(expected.Id, profile).Contains(expected)
            ? profile : throw new InvalidDataException("提供方已更新，请重新选择。");
    }

    /// <summary>Read a fresh credential at admission. Never switch providers on failure.</summary>
    public async Task<(ResponsesModelClient Model, OutputRedactor Redact, int MaxRequests)> ConnectAsync(
        ProviderChoice selected, HttpClient http, bool editing, CancellationToken token, string? effort = null)
    {
        var id = selected.Id;
        Profile profile;
        lock (_gate)
        {
            VerifySource();
            profile = RequireCurrent(selected);
        }
        var resolved = selected.ResolveEffort(effort);
        var key = await _credentials.ReadAsync(id, profile.Endpoint, profile.ApiKeyFile, profile.ProtectedKey, token);
        var client = new ResponsesModelClient(http, profile.Endpoint, key, selected.Model,
            profile.MaxOutputTokens, resolved, profile.MaxInputTokens);
        return (client, new OutputRedactor(key), selected.RequestLimit(editing));
    }

    /// <summary>Add a provider or rotate its key without changing its endpoint or budgets.</summary>
    public void Save(string id, string address, string model, string key, bool replace, bool allowPrivateFile = false)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var endpoint))
            throw new InvalidDataException("请填写完整的 HTTPS API 基址。");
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
            entry = entry with { ApiKeyFile = file, ProtectedKey = blob };
            var profiles = new Dictionary<string, Profile>(_settings.Providers) { [id] = entry };
            Commit(new(_settings.DefaultProvider ?? id, profiles));
        }
        Changed?.Invoke();
    }

    /// <summary>Edit a model without duplicating the provider's credential or connection settings.</summary>
    public void ConfigureModel(ProviderChoice expected, string model, string levels, string? effort, bool remove = false)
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
            var normalized = Levels(current.Endpoint, levels, effort);
            if (model == current.Model)
                current = current with { Efforts = normalized, ReasoningEffort = effort };
            else if (remove)
                extra.Remove(model);
            else
                extra[model] = new(effort, normalized);
            current = current with { AdditionalModels = extra };
            if (!remove)
                DescribeModels(expected.Id, current).Single(c => c.Model == model).ResolveEffort(null);
            var entries = new Dictionary<string, Profile>(_settings.Providers) { [expected.Id] = current };
            Commit(_settings with { Providers = entries });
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
            Commit(new(next, entries));
        }
        Changed?.Invoke();
    }

    private static void Validate(string id, Uri endpoint, string model)
    {
        if (id.Length is 0 or > 48 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidDataException("提供方 ID 限 1–48 个英文字母、数字、连字符或下划线。");
        if (endpoint is not { IsAbsoluteUri: true, Scheme: "https", UserInfo.Length: 0, Query.Length: 0, Fragment.Length: 0 })
            throw new InvalidDataException("请填写 HTTPS API 基址，不含用户名、查询参数或片段。");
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
