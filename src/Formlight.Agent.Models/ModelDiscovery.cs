using System.Text.Json;

namespace Formlight.Agent.Models;

// Only project known fields. Never follow links supplied by the listing or cache response bodies.
internal static class ModelDiscovery
{
    internal static async Task<ModelDirectory> FetchAsync(HttpClient http, Uri endpoint, string key,
        ModelDirectory? previous, CancellationToken token)
    {
        ModelEndpoint.RequireValid(endpoint);
        var url = endpoint.AbsoluteUri.TrimEnd('/') + "/models";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var models = new Dictionary<string, ModelCapabilities>();
        string? after = null;
        HashSet<string> cursors = [];
        try
        {
            do
            {
                var target = after is null ? url : url + "?after=" + Uri.EscapeDataString(after);
                using var message = new HttpRequestMessage(HttpMethod.Get, target);
                message.Headers.Authorization = new("Bearer", key);
                using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if ((int)response.StatusCode is >= 300 and <= 399 ||
                    (response.RequestMessage?.RequestUri is { } finalUri && finalUri.AbsoluteUri != target))
                {
                    throw new InvalidDataException("服务端返回重定向，已拒绝跟随。上次结果已保留。");
                }
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, timeout.Token);
                using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token));
                var root = document.RootElement;
                foreach (var item in root.GetProperty("data").EnumerateArray())
                {
                    var id = item.GetProperty("id").GetString();
                    var capabilities = Parse(item, endpoint);
                    if (capabilities.InputModalities?.Contains(key, StringComparison.Ordinal) == true ||
                        capabilities.Efforts?.Contains(key, StringComparison.Ordinal) == true)
                    {
                        throw new InvalidDataException("模型目录包含敏感内容。");
                    }
                    if (id is null || id.Length is 0 or > 160 || id.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) ||
                        id.Contains(key, StringComparison.Ordinal) || models.Count >= 10_000 || !models.TryAdd(id, capabilities))
                    {
                        throw new InvalidDataException("模型目录过大或包含无效的模型 ID。");
                    }
                }
                after = null;
                if (root.TryGetProperty("has_more", out var more) && more.GetBoolean())
                {
                    after = root.GetProperty("last_id").GetString();
                    if (after is null || !models.ContainsKey(after) || !cursors.Add(after) || cursors.Count > 50)
                        throw new InvalidDataException("模型目录分页无效。");
                }
            } while (after is not null);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is HttpRequestException or
            TaskCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new InvalidDataException("无法获取完整模型目录，请检查连接和凭据。上次结果已保留。");
        }
        var removed = previous is null ? [] : previous.Models.Keys.Concat(previous.Removed).Except(models.Keys).ToArray();
        return new(endpoint.AbsoluteUri, DateTimeOffset.UtcNow, models, removed);
    }

    private static ModelCapabilities Parse(JsonElement item, Uri endpoint)
    {
        static int? Limit(JsonElement item, string name)
        {
            return item.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var value)
                ? value : null;
        }

        static bool? Flag(JsonElement item, string name)
        {
            return item.TryGetProperty(name, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? flag.GetBoolean() : null;
        }

        static string? List(JsonElement item, string name)
        {
            return item.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
                ? string.Join(',', values.EnumerateArray().Select(x => x.GetString())) : null;
        }

        var levels = item.TryGetProperty("effort", out var effort) && effort.ValueKind == JsonValueKind.Object
            ? List(effort, "supported_levels") : null;
        // DeepSeek lists only levels with thinking enabled. "none" is the separate off switch.
        if (endpoint.Scheme == Uri.UriSchemeHttps && endpoint.Host == "api.deepseek.com" &&
            levels is { Length: > 0 } && !levels.Split(',').Contains("none"))
        {
            levels = "none," + levels;
        }
        var capabilities = new ModelCapabilities(Limit(item, "context_window"), Limit(item, "max_output_tokens"),
            List(item, "input_modalities"), Flag(item, "supports_tools"),
            Flag(item, "supports_reasoning") ?? (levels is null ? null : true), levels);
        capabilities.Validate();
        return capabilities;
    }
}
