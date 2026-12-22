using Formlight.Agent.Web.Components;
using static Formlight.Agent.Checks.ReplayFixture;

namespace Formlight.Agent.Checks;

internal static class MarkdownChecks
{
    internal static Task Markdown()
    {
        const string source = """
            ## Entry point

            - **C++23** and `wmain`

            | Name | Path |
            | --- | --- |
            | CLI | src/cli |

            [Guide](https://example.org/folio)
            [local](/login)
            [invalid](javascript:alert%281%29)
            [encoded](javascript&#58;alert%281%29)
            <javascript:alert(1)>
            ![do not fetch](https://example.org/track)
            <img src=x onerror=alert(1)>
            <script>alert(1)</script>

            ```cpp
            #include <string>
            """;
        var html = AnswerMarkdown.Render(source);
        Expect(html.Contains("data-language=\"C++\"", StringComparison.Ordinal)
            && AnswerMarkdown.Render("    hello").Contains("data-language=\"纯文本\"", StringComparison.Ordinal),
            "Code blocks need a language label or plain text fallback.");
        var unsafeLabel = AnswerMarkdown.Render("```x\"><img/src=x>\nexample\n```");
        Expect(!unsafeLabel.Contains("<img", StringComparison.OrdinalIgnoreCase), "Unescaped code label.");
        foreach (var expected in new[] { "<h2>", "<ul>", "<strong>", "<code>wmain</code>", "<table>",
            "href=\"https://example.org/folio\"", "do not fetch", "<pre>", "class=\"copy-code\"", "&lt;string&gt;" })
        {
            Expect(html.Contains(expected, StringComparison.Ordinal), $"Missing {expected}: {html}");
        }
        Expect(html.Split("href=").Length == 2 && !html.Contains("<img", StringComparison.OrdinalIgnoreCase)
            && !html.Contains("<script", StringComparison.OrdinalIgnoreCase) &&
            !html.Contains("example.org/track", StringComparison.Ordinal), $"Active untrusted markup: {html}");
        for (var i = 1; i < source.Length; i++)
            _ = AnswerMarkdown.Render(source[..i]);
        return Task.CompletedTask;
    }
}
