using System.Collections.Immutable;
using Formlight.Agent.Core;
using Formlight.Agent.Hosting;

namespace Formlight.Agent.Web.Components.Composition;

internal sealed record DraftImage(PngInput Input, string Thumbnail);
internal sealed record DraftAttachments(ImmutableArray<SourceSelection> Files, ImmutableArray<DraftImage> Images,
    ImmutableArray<ConversationQuote> Quotes)
{
    internal static DraftAttachments Empty { get; } = new([], [], []);
    internal bool IsEmpty => Files.IsEmpty && Images.IsEmpty && Quotes.IsEmpty;
    internal TurnInputs Inputs => new() { Files = Files, Quotes = Quotes, Images = [.. Images.Select(image => image.Input)] };
}

// Classify once when text changes. Rendering progress must not repeatedly trim a large prompt.
internal sealed record DraftText(string Text, Guid? ContinueFrom = null)
{
    internal static DraftText Empty { get; } = new("");
    internal int Length { get; } = Text.AsSpan().Trim().Length;
    internal int? QuestionLength { get; } = SideQuestion.Parse(Text)?.Length;
    internal bool Compact { get; } = ContextCheckpoint.Focus(Text) is not null;
    internal bool Aside => QuestionLength.HasValue;
}

internal enum DraftMode { Ask, Edit, Review, Plan }

// A draft may outlive the composer component. Approval, recording and effort stay with the current turn.
internal sealed record ComposerDraft(DraftText Message, DraftAttachments Attachments,
    DraftMode Mode = DraftMode.Ask, string Scope = "working", string Reference = "")
{
    internal static ComposerDraft Empty { get; } = new(DraftText.Empty, DraftAttachments.Empty);

    internal ComposerDraft Append(string text)
    {
        return this with { Message = new(Message.Length == 0 ? text : $"{Message.Text}\n\n{text}") };
    }

    internal ComposerDraft? Restore(string text, ReviewTarget? review, bool editing = false, bool planning = false)
    {
        var restored = ForTurn(new(text), review, editing, planning);
        if (Message.Length == 0 && Attachments.IsEmpty)
            return restored;
        // Appending text would turn a standalone continuation into a new task and lose its inherited scope.
        var compatible = Mode == restored.Mode && Target == review &&
            Message.ContinueFrom is null && !Message.Aside && !Message.Compact;
        return compatible ? Append(text) : null;
    }

    internal static ComposerDraft ForTurn(DraftText message, ReviewTarget? review, bool editing, bool planning = false)
    {
        var mode = review is not null ? DraftMode.Review : planning ? DraftMode.Plan : editing ? DraftMode.Edit : DraftMode.Ask;
        var scope = review?.Commit is not null ? "commit" : review?.Branch is not null ? "base" : "working";
        return new(message, DraftAttachments.Empty, mode, scope, review?.Commit ?? review?.Branch ?? "");
    }

    internal ReviewTarget? Target => Mode != DraftMode.Review ? null : Scope switch
    {
        "commit" => new(Commit: Reference.Trim()),
        "base" => new(Branch: Reference.Trim()),
        _ => new()
    };
}

// Each circuit owns its drafts. New conversations have one draft per project.
internal sealed class ComposerDrafts
{
    private readonly Dictionary<(string Project, Guid? Conversation), ComposerDraft> _drafts = [];

    internal ComposerDraft this[(string Project, Guid? Conversation) key]
    {
        get => _drafts.GetValueOrDefault(key, ComposerDraft.Empty);
        set
        {
            if (value == ComposerDraft.Empty)
            {
                Clear(key);
                return;
            }
            var images = value.Attachments.Images;
            if (!images.IsEmpty && images != this[key].Attachments.Images &&
                images.Length + _drafts.Where(p => p.Key != key).Sum(p => p.Value.Attachments.Images.Length) > 6)
            {
                throw new InvalidDataException("此标签页已有多张待发送图片，请先清理其他草稿。");
            }
            _drafts[key] = value;
        }
    }

    internal void Clear((string Project, Guid? Conversation) key)
    {
        _drafts.Remove(key);
    }

    internal void Sent((string Project, Guid? Conversation) key, ComposerDraft submitted)
    {
        // A new draft may have been typed while the host was preparing a comparison.
        var current = this[key];
        if (ReferenceEquals(current, submitted))
            Clear(key);
        else if (!submitted.Attachments.IsEmpty && current.Attachments == submitted.Attachments)
            this[key] = current with { Attachments = DraftAttachments.Empty };
    }
}
