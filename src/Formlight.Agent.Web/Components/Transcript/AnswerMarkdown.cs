using Formlight.Agent.Hosting;
using Markdig;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Formlight.Agent.Web.Components.Transcript;

// Only assistant prose is Markdown. Commands, repository data and diagnostics remain literal text.
internal static class AnswerMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UsePipeTables()
        .Build();

    internal static string Render(string text)
    {
        var document = Markdown.Parse(text, Pipeline);
        foreach (var link in document.Descendants<LinkInline>().ToArray())
        {
            if (!link.IsImage && link.GetDynamicUrl is null && LocalSource(link.Url) is { } location)
            {
                link.Url = "#";
                link.GetAttributes().AddProperty("data-source", location);
                continue;
            }
            if (link.IsImage || link.GetDynamicUrl is not null || !SafeLink(link.Url))
            {
                // Keep the label, but never fetch a model-provided resource or navigate inside the app.
                link.ReplaceBy(new ContainerInline());
                continue;
            }
            link.GetAttributes().AddProperty("rel", "noreferrer noopener");
        }
        foreach (var link in document.Descendants<AutolinkInline>().ToArray())
        {
            if (link.IsEmail || !SafeLink(link.Url))
                link.ReplaceBy(new LiteralInline(link.Url));
            else
                link.GetAttributes().AddProperty("rel", "noreferrer noopener");
        }
        foreach (var block in document.Descendants<CodeBlock>())
        {
            var language = (block as FencedCodeBlock)?.Info?.ToLowerInvariant();
            var label = language switch
            {
                "cpp" or "c++" => "C++",
                "csharp" or "cs" or "c#" => "C#",
                "powershell" or "pwsh" or "ps1" => "PowerShell",
                "bash" => "Bash",
                "sh" => "Shell",
                "js" or "javascript" => "JavaScript",
                "ts" or "typescript" => "TypeScript",
                "py" or "python" => "Python",
                "json" => "JSON",
                "html" => "HTML",
                "css" => "CSS",
                "cmake" => "CMake",
                "xml" => "XML",
                "sql" => "SQL",
                "yaml" or "yml" => "YAML",
                null or "" or "text" or "plaintext" or { Length: > 32 } => "纯文本",
                _ => language
            };
            block.GetAttributes().AddProperty("data-language", label);
        }
        // Raw HTML is disabled above. Only decorate fenced and indented blocks created by Markdig.
        return document.ToHtml(Pipeline).Replace("<pre><code",
            """<pre><button class="copy-code" aria-label="复制代码"></button><code""", StringComparison.Ordinal);
    }

    private static string? LocalSource(string? url)
    {
        if (url is not { Length: > 0 and <= 3072 } || url.Contains('?') || url.StartsWith('#'))
            return null;
        try
        {
            var value = Uri.UnescapeDataString(url);
            var source = SourceReference.Parse(value);
            return source.End.HasValue || Path.HasExtension(source.Path) ? value : null;
        }
        catch (InvalidDataException) { return null; }
    }

    private static bool SafeLink(string? value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var address) && address.IsWellFormedOriginalString()
            && address.Scheme is "https" or "http" && address.UserInfo.Length == 0;
    }
}
