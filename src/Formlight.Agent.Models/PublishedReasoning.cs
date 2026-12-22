using System.Text;
using Formlight.Agent.Core;
using OpenAI.Responses;

namespace Formlight.Agent.Models;

#pragma warning disable OPENAI001

// Whitelist display events. Raw output items (including opaque continuation content) stay in the adapter.
internal sealed class PublishedReasoning(string key)
{
    private const int Limit = 16 * 1024;
    private readonly StringBuilder _summary = new();
    private readonly StringBuilder _text = new();
    private bool _truncated;

    internal void Observe(StreamingResponseUpdate update)
    {
        switch (update)
        {
            case StreamingResponseReasoningSummaryTextDeltaUpdate delta:
                Append(_summary, delta.Delta);
                break;
            case StreamingResponseReasoningSummaryTextDoneUpdate done when _summary.Length == 0:
                Append(_summary, done.Text);
                break;
            case StreamingResponseReasoningTextDeltaUpdate delta:
                Append(_text, delta.Delta);
                break;
            case StreamingResponseReasoningTextDoneUpdate done when _text.Length == 0:
                Append(_text, done.Text);
                break;
        }
    }

    private void Append(StringBuilder target, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return;
        var count = Math.Min(value.Length, Limit + key.Length - target.Length);
        _truncated |= count < value.Length;
        target.Append(value.AsSpan(0, count));
    }

    private string? Display(StringBuilder target)
    {
        if (target.Length == 0)
            return null;
        var text = target.ToString().Replace(key, "[redacted]", StringComparison.Ordinal);
        if (text.Length <= Limit)
            return text;
        _truncated = true;
        return text[..(char.IsHighSurrogate(text[Limit - 1]) ? Limit - 1 : Limit)];
    }

    internal ProviderReport Report(ResponseResult response, bool filtered = false)
    {
        if (!filtered && _summary.Length == 0)
        {
            foreach (var part in response.OutputItems.OfType<ReasoningResponseItem>()
                .SelectMany(item => item.SummaryParts).OfType<ReasoningSummaryTextPart>())
            {
                if (_summary.Length > 0)
                    Append(_summary, "\n");
                Append(_summary, part.Text);
            }
        }
        var effort = response.ReasoningOptions?.ReasoningEffortLevel?.ToString();
        if (effort is not null && (effort.Length > 32 || effort == key || effort.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))))
            effort = null;
        return new(effort, filtered ? null : Display(_summary), filtered ? null : Display(_text), !filtered && _truncated);
    }
}
#pragma warning restore OPENAI001
