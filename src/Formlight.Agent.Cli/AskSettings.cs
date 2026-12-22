using System.Text.Json;
using System.Text.Json.Serialization;
using Formlight.Agent.Models;

namespace Formlight.Agent.Cli;

internal sealed record AskSettings(string Protocol, Uri Endpoint, string Model, string ApiKeyFile,
    int MaxRequests = 6, int MaxOutputTokens = 1536, string? ReasoningEffort = null)
{
    internal static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Formlight.Agent", "settings.json");

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static async Task<AskSettings> LoadAsync(string file, CancellationToken token)
    {
        var path = Path.GetFullPath(file);
        var settings = JsonSerializer.Deserialize<AskSettings>(await File.ReadAllTextAsync(path, token), Options);
        return settings is { Protocol: "responses", MaxRequests: >= 2 and <= 8, MaxOutputTokens: >= 1 and <= 8192 }
            && !string.IsNullOrWhiteSpace(settings.Model) && !string.IsNullOrWhiteSpace(settings.ApiKeyFile)
            ? settings with { ApiKeyFile = Path.GetFullPath(settings.ApiKeyFile, Path.GetDirectoryName(path)!) }
            : throw new InvalidDataException("Expected responses settings with model, apiKeyFile, 2..8 requests and 1..8192 output tokens.");
    }

    internal async Task<(ResponsesModelClient Model, Func<string, string> Redact)> CreateModelAsync(HttpClient http, CancellationToken token)
    {
        var key = (await File.ReadAllTextAsync(ApiKeyFile, token)).Trim();
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsWhiteSpace))
            throw new InvalidDataException("Expected a single API key in the configured file.");
        var model = new ResponsesModelClient(http, Endpoint, key, Model, MaxOutputTokens, ReasoningEffort);
        var encoded = JsonEncodedText.Encode(key).ToString();
        return (model, json => json.Replace(encoded, "[redacted]", StringComparison.Ordinal));
    }
}
