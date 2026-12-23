using System.Collections.Immutable;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;

namespace Formlight.Agent.Web.Components;

internal sealed record DraftImage(PngInput Input, string Thumbnail);
internal sealed record DraftAttachments(ImmutableArray<SourceSelection> Files, ImmutableArray<DraftImage> Images,
    ImmutableArray<ConversationQuote> Quotes)
{
    internal static DraftAttachments Empty { get; } = new([], [], []);
    internal bool IsEmpty => Files.IsEmpty && Images.IsEmpty && Quotes.IsEmpty;
    internal TurnInputs Inputs => new() { Files = Files, Quotes = Quotes, Images = [.. Images.Select(image => image.Input)] };
}

// Each browser circuit owns its unsent text. New conversations have one draft per project.
internal sealed class ComposerDrafts
{
    private readonly Dictionary<(string Project, Guid? Conversation), string> _text = [];

    private readonly Dictionary<(string Project, Guid? Conversation), DraftAttachments> _attachments = [];

    internal DraftAttachments Attachments((string Project, Guid? Conversation) key)
    {
        return _attachments.GetValueOrDefault(key, DraftAttachments.Empty);
    }

    internal void Save((string Project, Guid? Conversation) key, DraftAttachments value)
    {
        if (value.IsEmpty)
        {
            _attachments.Remove(key);
            return;
        }
        var others = _attachments.Where(p => p.Key != key).Sum(p => p.Value.Images.Length);
        _attachments[key] = value.Images.Length + others <= 6 ? value
            : throw new InvalidDataException("此标签页已有多张待发送图片，请先清理其他草稿。");
    }

    internal void Clear((string Project, Guid? Conversation) key)
    {
        _attachments.Remove(key);
        _text.Remove(key);
    }

    internal string this[(string Project, Guid? Conversation) key]
    {
        get => _text.GetValueOrDefault(key, "");
        set
        {
            if (value.Length == 0)
                _text.Remove(key);
            else
                _text[key] = value;
        }
    }
}
