using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// What a connection scope or a conversation id says about its service. Pure: the prefixes are ServiceTags', the ones
/// every backend qualifies its ids with. A Google Voice scope is its account's own prefix ("gvoice:&lt;account&gt;:").
/// </summary>
public static class ServiceScopes
{
    /// <summary>The service's name for a scope or a conversation id; null when it names no service (the server refuses
    /// such an id, and a newer server's service this build doesn't know is no service here either), as on Android.</summary>
    public static string? Name(string? scopeOrChatId) => ServiceTags.Of(scopeOrChatId)?.Name;

    /// <summary>The connection scope a conversation id (or a scope) belongs to; null when it names no known service.</summary>
    public static string? Scope(string? id)
    {
        if (ServiceTags.Of(id) is not { } tag) return null;
        if (!tag.ScopedByAccount) return tag.Prefix;
        var end = id!.IndexOf(':', tag.Prefix.Length);
        return end >= 0 ? id[..(end + 1)] : null;
    }

    /// <summary>What the composer says under words its conversation's service won't take, and what scheduling such words answers.</summary>
    public static string TooLong(string? chatId) => $"This message is longer than {Name(chatId) ?? "this conversation"} allows.";
}
