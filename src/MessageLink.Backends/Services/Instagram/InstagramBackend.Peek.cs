using MessageLink.Core.Messaging;

namespace MessageLink.App.Services.Instagram;

internal sealed partial class InstagramBackend
{
    // Memory only, and only a message as whole as this session has it: one a conversation read brought, or a text the
    // list carried, which is all of it (InstagramArrivals.Complete). Never the list's words for a photo, a video or a
    // share (InstagramSessionKnowledge.Answer): history built from those draws a reel as a card with no picture that
    // then grows when the conversation's own read comes back. Never a request to Instagram, and no log line.
    internal ChatMessage? PeekWholeMessage(string messageId) => knowledge.Find(messageId);
}
