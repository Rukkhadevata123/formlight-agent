using System.Text;
using Formlight.Agent.Core;
using Formlight.Agent.Models;

namespace Formlight.Agent.Hosting;

/// <summary>One transient model call. Takes only published prose, no writer, job handles or execution session.</summary>
public static class SideQuestion
{
    /// <summary>Recognize only a leading command with a word boundary.</summary>
    public static string? Parse(string message)
    {
        var text = message.Trim();
        return text.StartsWith("/btw", StringComparison.Ordinal) && (text.Length == 4 || char.IsWhiteSpace(text[4]))
            ? text[4..].Trim() : null;
    }

    /// <summary>Answer using an independent budget. Recent turns are supplied newest first.</summary>
    public static async Task<TurnResult> AskAsync(ProviderCatalog providers, HttpClient http, ProviderChoice choice,
        string question, IEnumerable<TurnRecord> recent, string? effort, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(question) || question.Length > 4096)
            throw new InvalidDataException("请在 /btw 后输入 1 至 4096 个字符的问题。");
        var context = new StringBuilder();
        foreach (var turn in recent.Take(3).Reverse())
        {
            context.Append("Turn ").Append(turn.Sequence).Append(" user: ").AppendLine(Clip(turn.Prompt));
            if (turn.Answer is { } answer)
                context.Append("Answer: ").AppendLine(Clip(answer));
        }

        var (model, redact, _) = await providers.ConnectAsync(choice, http, false, token, effort);
        var loop = new AgentLoop(model, [], 1, choice.Timeouts)
        {
            Aside = true,
            Attachments = context.Length == 0 ? [] :
                [new TurnAttachment.Quote("最近对话", redact.Text(context.ToString()))]
        };
        return await loop.RunAsync(redact.Text(question), token);
    }

    private static string Clip(string value)
    {
        return value.Length <= 1024 ? value : value[..(char.IsHighSurrogate(value[1023]) ? 1023 : 1024)] + "…";
    }
}
