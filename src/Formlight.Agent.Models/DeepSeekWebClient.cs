using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Formlight.Agent.Core;

namespace Formlight.Agent.Models;

/// <summary>Bounded public evidence from a single Search or Fetch request.</summary>
public sealed record WebReply(WebReceipt Receipt, string Content, bool Truncated = false, string? Error = null);

/// <summary>Direct DeepSeek tools API. Never sends model options, the originating question or the workspace.</summary>
public sealed class DeepSeekWebClient
{
    private const int ResponseBytes = 1024 * 1024;
    private const int PageCharacters = 65536;
    // Published independent Search / Fetch rate per successful nonempty result, in CNY.
    private const decimal UnitPrice = 0.005m;
    private readonly HttpClient _http;
    private readonly string _key;
    private readonly OutputRedactor _chat;

    internal DeepSeekWebClient(HttpClient http, string provider, string key, OutputRedactor chat)
    {
        _http = http;
        Provider = provider;
        _key = key;
        _chat = chat;
    }

    /// <summary>The user-selected credential profile, independent of the chat provider.</summary>
    public string Provider { get; }

    /// <summary>Only official HTTPS profiles may supply credentials for the fixed tools endpoint.</summary>
    public static bool Supports(string address)
    {
        return Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.Host == "api.deepseek.com" && uri.IsDefaultPort && uri.AbsolutePath is "/" or "/v1" or "/v1/" &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
    }

    private string Clean(string text)
    {
        return _chat.Text(text).Replace(_key, "[redacted]", StringComparison.Ordinal);
    }

    /// <summary>Reject either active credential, including percent escapes.</summary>
    public bool ContainsCredential(string value)
    {
        var decoded = Uri.UnescapeDataString(value);
        return Clean(value) != value || Clean(decoded) != decoded;
    }

    /// <summary>Screen public-looking URLs locally. DeepSeek performs the lookup, including DNS and target policy.</summary>
    public bool AcceptsUrl(string value)
    {
        if (value.Length is 0 or > 2048 || value.Any(char.IsControl) || ContainsCredential(value) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var url) || !url.IsWellFormedOriginalString() ||
            url.Scheme is not ("https" or "http") || url.UserInfo.Length != 0 || !url.IsDefaultPort ||
            url.HostNameType != UriHostNameType.Dns)
        {
            return false;
        }
        foreach (var pair in url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Uri.UnescapeDataString(pair.Split('=', 2)[0]).ToLowerInvariant();
            if (name is "key" or "api_key" or "apikey" or "access_token" or "token" or "password" or "auth" or
                "authorization" or "signature" or "sig" or "x-amz-signature" or "x-goog-signature")
            {
                return false;
            }
        }
        var host = url.IdnHost.TrimEnd('.').ToLowerInvariant();
        var suffix = host[(host.LastIndexOf('.') + 1)..];
        return host.Contains('.') && suffix is not ("local" or "localhost" or "internal" or "lan" or "home" or "arpa") &&
            !IPAddress.TryParse(host, out _);
    }

    /// <summary>Send a single, bounded lookup. The host owns authorization, cancellation and the per-turn budget.</summary>
    public async Task<WebReply> LookupAsync(bool fetch, string value, CancellationToken token)
    {
        if (fetch ? !AcceptsUrl(value) : ContainsCredential(value))
            throw new InvalidDataException("Invalid public lookup.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var operation = fetch ? "fetch" : "search";
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.deepseek.com/v1/tools/" + operation)
        {
            Content = fetch ? JsonContent.Create(new { url = value }) : JsonContent.Create(new { query = value, count = 5 })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode != HttpStatusCode.OK)
                return Failure($"DeepSeek {operation} returned HTTP {(int)response.StatusCode}.", 0m);
            await response.Content.LoadIntoBufferAsync(ResponseBytes, deadline.Token);
            var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token);
            using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 16, AllowDuplicateProperties = false });
            var root = document.RootElement;
            return fetch ? Page(root, value) : Results(root);
        }
        catch (OperationCanceledException)
        {
            return Failure(token.IsCancellationRequested ? "Web request cancelled." : "Web request timed out.", null);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            return Failure("Web response unavailable, invalid or over the size limit.", null);
        }
    }

    private WebReply Failure(string error, decimal? estimate)
    {
        return new(new(Provider, [], estimate), "", Error: error);
    }

    private WebReply Page(JsonElement root, string url)
    {
        var text = Field(root, "content") ?? throw new JsonException();
        if (string.IsNullOrWhiteSpace(text))
            return Failure("No page content returned.", 0m);
        var source = new WebSource(Title(root, url), url, true);
        var body = Clean(text);
        return new(new(Provider, [source], UnitPrice),
            body[..Utf16Text.PrefixEnd(body, Math.Min(PageCharacters, body.Length))], body.Length > PageCharacters);
    }

    private WebReply Results(JsonElement root)
    {
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new JsonException();
        var sources = ImmutableArray.CreateBuilder<WebSource>();
        List<string> snippets = [];
        var shortened = false;
        foreach (var hit in results.EnumerateArray().Take(5))
        {
            if (Field(hit, "url") is not { } url || !AcceptsUrl(url) || sources.Any(s => s.Url == url))
                continue;
            sources.Add(new(Title(hit, url), url, false));
            var summary = Field(hit, "summary");
            if (string.IsNullOrWhiteSpace(summary))
                summary = Field(hit, "snippet") ?? "";
            // Put variable-length links inside the pageable body as well as the local source ledger.
            var clean = Clean(summary);
            var snippet = Utf16Text.Shorten(clean, 800);
            shortened |= snippet != clean;
            snippets.Add($"[{sources.Count}] {sources[^1].Title}\n{url}\n{snippet}");
        }
        var count = results.GetArrayLength();
        return new(new(Provider, sources.ToImmutable(), count == 0 ? 0m : UnitPrice),
            string.Join('\n', snippets), shortened || sources.Count < count);
    }

    private string Title(JsonElement item, string url)
    {
        var title = Field(item, "title");
        return string.IsNullOrWhiteSpace(title) ? new Uri(url).Host : Utf16Text.Shorten(Clean(title).ReplaceLineEndings(" "), 120);
    }

    private static string? Field(JsonElement item, string name)
    {
        return item.TryGetProperty(name, out var field) ? field.GetString() : null;
    }
}
