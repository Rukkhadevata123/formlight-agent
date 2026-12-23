using Formlight.Agent.Web.Hosting;

namespace Formlight.Agent.Web.Components.Composition;

internal enum DeliveryBlock
{
    None,
    Busy,
    Attachment,
    Empty,
    Stopping,
    ReviewRequired,
    MissingConversation,
    NoActiveTurn,
    Finishing
}

internal readonly record struct DeliveryState(int Remaining, DeliveryBlock Reason)
{
    internal bool Blocked => Reason != DeliveryBlock.None;
    internal bool CanSend => !Blocked && Remaining >= 0;

    internal static DeliveryState Evaluate(DraftText draft, ActiveView? active, bool queue, bool hasConversation,
        bool busy, bool attachmentBlocked, bool reviewRequired)
    {
        var remaining = draft.QuestionLength is { } length ? 4096 - length
            : (active?.Turn.Remaining(queue) ?? AgentDesk.MaxPromptCharacters) - draft.Length;

        var reason = draft switch
        {
            _ when busy => DeliveryBlock.Busy,
            _ when attachmentBlocked => DeliveryBlock.Attachment,
            { Length: 0 } or { QuestionLength: 0 } => DeliveryBlock.Empty,
            { Aside: true } => DeliveryBlock.None,
            _ when active?.ControlsClosed == true => DeliveryBlock.Stopping,
            _ when reviewRequired => DeliveryBlock.ReviewRequired,
            { Compact: true } when !hasConversation => DeliveryBlock.MissingConversation,
            _ when queue && active is null => DeliveryBlock.NoActiveTurn,
            _ when !queue && active?.CanSteer == false => DeliveryBlock.Finishing,
            _ => DeliveryBlock.None
        };
        return new(remaining, reason);
    }
}
