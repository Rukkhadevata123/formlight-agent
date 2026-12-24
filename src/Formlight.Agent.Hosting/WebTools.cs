using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Formlight.Agent.Core;
using Formlight.Agent.Models;

namespace Formlight.Agent.Hosting;

// One instance per admitted turn. Concurrent read-only lookups synchronize budget, deduplication and allowed links.
internal sealed partial class WebTools(DeepSeekWebClient client, string prompt)
{
    private static readonly JsonSerializerOptions ReceiptJson = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Lock _gate = new();
    private int _sent;
    private readonly Dictionary<(bool Fetch, string Value), (Guid Id, WebReceipt Receipt, bool Truncated)> _saved = [];
    private readonly Dictionary<(bool Fetch, string Value), TaskCompletionSource<(Guid Id, WebReceipt Receipt, bool Truncated)?>> _inFlight = [];
    private readonly HashSet<string> _links = PromptLinks(prompt);

    internal IAgentTool[] Create()
    {
        return
        [
            new Lookup(this, false, "query", new("web_search",
                "Use short public keywords only (max 160 chars, no paths or code). Returns up to five numbered, untrusted summaries and links.",
                JsonElement.Parse("""{"type":"object","properties":{"query":{"type":"string"}},"required":["query"],"additionalProperties":false}"""),
                ParallelReadOnly: true)),
            new Lookup(this, true, "url", new("web_fetch",
                "Read Markdown only from an exact public URL in the initial user message or a web_search result from this turn.",
                JsonElement.Parse("""{"type":"object","properties":{"url":{"type":"string"}},"required":["url"],"additionalProperties":false}"""),
                ParallelReadOnly: true))
        ];
    }

    private sealed class Lookup(WebTools owner, bool fetch, string field, ToolDefinition definition) : IAgentTool
    {
        public ToolDefinition Definition => definition;

        public ToolOperation Prepare(ToolContext context, JsonElement arguments)
        {
            if (arguments.GetPropertyCount() != 1 || !arguments.TryGetProperty(field, out var item) ||
                item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
            {
                throw new ToolArgumentException(field, "Provide only the required nonempty string.");
            }
            var value = item.GetString()!.Trim();
            if (fetch)
            {
                if (!owner.AllowedUrl(value))
                    throw new ToolArgumentException(field, "Use a public URL from this turn's search results or the user's original request.");
            }
            else if (!owner.AllowedQuery(value))
            {
                throw new ToolArgumentException(field, "Use short public keywords only. Never copy the prompt, code, paths or secrets.");
            }
            return (_, token) => owner.RunAsync(fetch, value, token);
        }
    }

    private bool AllowedUrl(string url)
    {
        lock (_gate)
            return _links.Contains(url) && client.AcceptsUrl(url);
    }

    // Consume the outer URL first, including any URLs embedded in its path or query.
    [GeneratedRegex("""https?://[^\s<>"`“”，。！？、；（）]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkTokens();

    private static HashSet<string> PromptLinks(string text)
    {
        HashSet<string> links = [];
        foreach (var match in LinkTokens().EnumerateMatches(text))
        {
            var before = match.Index == 0 ? ' ' : text[match.Index - 1];
            if (!char.IsWhiteSpace(before) && !"([<\"'`“（：".Contains(before))
                continue;
            var link = text.AsSpan(match.Index, match.Length);
            if ((before, link[^1]) is ('(', ')') or ('[', ']') or ('\'', '\''))
                link = link[..^1];
            links.Add(link.ToString());
        }
        return links;
    }

    private bool AllowedQuery(string query)
    {
        return query.Length <= 160 && !client.ContainsCredential(query) &&
            !query.Equals(prompt.Trim(), StringComparison.OrdinalIgnoreCase) &&
            query.All(c => char.IsLetterOrDigit(c) || " ._-+#:,\"'".Contains(c)) &&
            !query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Any(SensitiveWord);

        static bool SensitiveWord(string word)
        {
            var term = word.Trim('"', '\'').ToLowerInvariant();
            return term is "bearer" or "password:" or "authorization:" ||
                term.StartsWith("sk-", StringComparison.Ordinal) || term.StartsWith("ghp_", StringComparison.Ordinal) ||
                term.StartsWith("github_pat_", StringComparison.Ordinal);
        }
    }

    private async Task<ToolResult> RunAsync(bool fetch, string value, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = (fetch, value);
        while (true)
        {
            Task<(Guid Id, WebReceipt Receipt, bool Truncated)?>? pending = null;
            TaskCompletionSource<(Guid Id, WebReceipt Receipt, bool Truncated)?>? owned = null;
            lock (_gate)
            {
                if (_saved.TryGetValue(key, out var previous))
                {
                    var cached = previous.Receipt with { ReusedFrom = previous.Id, EstimatedCny = 0m };
                    return Result(fetch, value, new(cached, "", previous.Truncated), token);
                }
                if (_inFlight.TryGetValue(key, out var active))
                {
                    pending = active.Task;
                }
                else
                {
                    if (_sent >= TurnInputs.WebLimit)
                        return new(ToolStatus.Failed, "Web call budget exhausted. Answer using existing evidence.");
                    _sent++;
                    owned = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _inFlight.Add(key, owned);
                }
            }

            if (pending is not null)
            {
                if (await pending.WaitAsync(token) is { } completed)
                {
                    var cached = completed.Receipt with { ReusedFrom = completed.Id, EstimatedCny = 0m };
                    return Result(fetch, value, new(cached, "", completed.Truncated), token);
                }
                continue;
            }

            (Guid Id, WebReceipt Receipt, bool Truncated)? saved = null;
            try
            {
                var response = await client.LookupAsync(fetch, value, token);
                var result = Result(fetch, value, response, token);
                if (result.Status == ToolStatus.Completed)
                {
                    saved = (result.OutputId!.Value, response.Receipt, response.Truncated);
                    lock (_gate)
                    {
                        _saved[key] = saved.Value;
                        foreach (var source in response.Receipt.Sources)
                            _links.Add(source.Url);
                    }
                }
                return result;
            }
            finally
            {
                lock (_gate)
                    _inFlight.Remove(key);
                owned!.TrySetResult(saved);
            }
        }
    }

    private static ToolResult Result(bool fetch, string value, WebReply reply, CancellationToken token)
    {
        var id = Guid.NewGuid();
        var status = token.IsCancellationRequested ? ToolStatus.Cancelled :
            reply.Error is null ? ToolStatus.Completed : ToolStatus.Failed;
        var cached = reply.Receipt.ReusedFrom;
        var data = reply.Error is null ? new
        {
            kind = fetch ? "page" : "summaries",
            count = reply.Receipt.Sources.Length,
            reply.Content,
            reply.Truncated,
            reusedFrom = cached,
            hint = cached.HasValue ? "Use read_output with output_id=reusedFrom and field=content for the original." : null
        } : null;
        var body = JsonSerializer.Serialize(new
        {
            callId = id,
            outcome = status.ToString(),
            cleanup = "NotStarted",
            data,
            reply.Error
        }, ReceiptJson);
        return new(status, body)
        {
            Web = reply.Receipt,
            OutputId = status == ToolStatus.Completed && !cached.HasValue ? id : null,
            Observation = new ToolObservation.Search(HashCode.Combine(fetch, value), HashCode.Combine(status, reply.Error))
        };
    }
}
