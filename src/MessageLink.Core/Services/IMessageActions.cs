namespace MessageLink.Core.Services;

/// <summary>What a message offers. <paramref name="AddReactions"/> is the service's short row; <paramref name="AnyReaction"/> says it also takes any
/// other single emoji (<see cref="ReactionKey.IsEmoji"/>), as Google Messages, Messenger and Instagram each do from their own full pickers.
/// <paramref name="MaxEditLength"/> is in UTF-8 bytes, as both Meta helpers count an edit; held in UTF-16 units, an edit of emoji passed the
/// offer and the helper refused it (ROADMAP, 2026-11-29). Hold an edit to it with <see cref="EditFits(string)"/>.</summary>
public sealed record MessageActionOptions(bool CanReply, IReadOnlyList<string> AddReactions, IReadOnlyList<string> RemoveReactions,
    bool CanEdit = false, bool CanDeleteForMe = false, bool CanDeleteForEveryone = false, int MaxEditLength = 65536, bool AnyReaction = false)
{
    /// <summary>Whether <paramref name="text"/> is within this message's edit length.</summary>
    public bool EditFits(string text) => EditFitsWithin(text, MaxEditLength);

    /// <summary>Whether <paramref name="text"/> is within an edit length of <paramref name="maxEditLength"/> UTF-8 bytes.</summary>
    public static bool EditFitsWithin(string text, int maxEditLength) => System.Text.Encoding.UTF8.GetByteCount(text) <= maxEditLength;

    /// <summary>Whether <paramref name="key"/> can be added: one of the short row, or any single emoji where the service takes any.</summary>
    public bool CanAdd(string key) => AddReactions.Contains(key) || AnyReaction && ReactionKey.IsEmoji(key) && Own(key) is null;

    /// <summary>This account's reaction that is <paramref name="key"/>, as the service wrote it, whatever variation selector the picker gave.</summary>
    public string? Own(string key) => RemoveReactions.FirstOrDefault(mine => ReactionKey.Same(mine, key));
}
public interface IMessageActions
{
    bool HasLocalActionOptions => false;
    Task<MessageActionOptions> GetOptionsAsync(string chatId, string messageId, CancellationToken cancellationToken = default);
    Task<SendReceipt> ReplyAsync(string chatId, string messageId, string text, CancellationToken cancellationToken = default);
    Task ReactAsync(string chatId, string messageId, string reaction, bool remove, CancellationToken cancellationToken = default);
}
