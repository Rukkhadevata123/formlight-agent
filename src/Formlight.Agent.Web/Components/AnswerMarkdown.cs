using Markdig;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Formlight.Agent.Web.Components;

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
        return document.ToHtml(Pipeline);
    }

    private static bool SafeLink(string? value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var address) && address.IsWellFormedOriginalString()
            && address.Scheme is "https" or "http" && address.UserInfo.Length == 0;
    }
}
