namespace MessageLink.Core.Services;

/// <summary>
/// Hermes Agent (Nous Research), reached by the server over Hermes's own API server: one thread a Hermes profile, each
/// profile with its own key. There is no sign-in; the key is static.
/// </summary>
/// <remarks>
/// The privacy line: Hermes only ever gets what the person types or sends in its own thread. Nothing here or anywhere
/// else forwards another conversation's content to it, and it has no way to send through the other services.
/// </remarks>
public static class HermesIds
{
    public const string Network = "Hermes";
    public const string Scope = "hermes:";
    public const string MediaPrefix = "hermes-media:";

    public static bool Owns(string? id) => id?.StartsWith(Scope, StringComparison.Ordinal) == true;
    public static string Chat(string profile) => Scope + profile;

    /// <summary>The profile a chat or message id belongs to: <c>hermes:&lt;profile&gt;</c> or
    /// <c>hermes:&lt;profile&gt;:&lt;message&gt;</c>.</summary>
    public static string? ProfileOf(string? id)
    {
        if (!Owns(id)) return null;
        var rest = id![Scope.Length..];
        var colon = rest.IndexOf(':');
        var profile = colon < 0 ? rest : rest[..colon];
        return profile.Length > 0 ? profile : null;
    }
}

/// <summary>How one Hermes profile stands (its name is the profile's; its thread is <see cref="HermesIds.Chat"/> of
/// it). Status is one fixed word: <c>unchecked</c>, <c>connected</c>, <c>unreachable</c>, <c>key_rejected</c> or
/// <c>no_profile</c>.</summary>
public sealed record HermesAgentState(string Name, string? Title, string Status, bool HasKey = true);

/// <summary>
/// What a client may know of Hermes: the address, and each profile's name, title and state. Never a key.
/// <paramref name="CanConfigure"/>: this host takes the address and profiles from this client (an app running its own
/// services). A server takes them on its own page, where every account is set up.
/// </summary>
public sealed record HermesAccountState(string? Address, IReadOnlyList<HermesAgentState> Agents, bool CanConfigure = false)
{
    public static HermesAccountState None { get; } = new(null, []);
}

/// <summary>A profile as entered: a key or <paramref name="Title"/> of null keeps the one already saved for that
/// profile. A blank title names the thread after the profile ("Hermes" for the default, HermesThreads.DefaultTitle); a
/// profile name is lowercase with no spaces, so the user may give the thread one of their own.</summary>
public sealed record HermesProfileInput(string Name, string? Key, string? Title = null)
{
    public override string ToString() => $"HermesProfileInput {{ Name = {Name}, Key = {(Key is { Length: > 0 } ? "set" : "none")} }}";
}

public interface IHermesAccount
{
    HermesAccountState State { get; }
    event EventHandler? Changed;
    /// <summary>Saves the address and profiles, then checks each. Throws <see cref="ArgumentException"/> with a
    /// sentence for a person for an address or profile that cannot be used.</summary>
    Task ConfigureAsync(string? address, IReadOnlyList<HermesProfileInput> profiles, CancellationToken cancellationToken = default);
    /// <summary>Starts the thread over on a fresh Hermes session. The scrollback stays; a line marks where the new
    /// conversation begins.</summary>
    Task NewConversationAsync(string chatId, CancellationToken cancellationToken = default);
    /// <summary>
    /// Answers a request Hermes is holding (the thread's approval message,
    /// <see cref="MessageLink.Core.Messaging.ChatMessage.Approval"/>): approve runs it once, anything else denies it.
    /// Never "for this session" or "always": those reach past the one command shown. Answers how the request stands
    /// afterwards (<see cref="MessageLink.Core.Messaging.AgentApprovalStates"/>); throws
    /// <see cref="ArgumentException"/> with a sentence for a person when it can't be sent.
    /// </summary>
    Task<string> AnswerApprovalAsync(string chatId, string messageId, bool approve, CancellationToken cancellationToken = default);
}

/// <summary>A Hermes reply being worked on now: the profile, Hermes's run, since when (the message's time) and whether
/// the server's page asked Hermes to stop it.</summary>
public sealed record HermesReplyState(string Profile, string RunId, DateTimeOffset Since, bool Stopping);

/// <summary>
/// The replies Hermes is working on and Stop, on the server's own page only: not in the apps or mlink, so no protocol
/// carries it.
/// </summary>
public interface IHermesReplies
{
    Task<IReadOnlyList<HermesReplyState>> RepliesAsync(CancellationToken cancellationToken = default);
    /// <summary>
    /// Asks Hermes to stop that run, when it is still a reply this profile's conversation waits for; false when it
    /// isn't (it ended, or the page showing it was older than it). Hermes then ends it, and the conversation says so.
    /// Throws <see cref="ArgumentException"/> with a sentence when Hermes couldn't be asked.
    /// </summary>
    Task<bool> StopReplyAsync(string profile, string runId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Every Hermes file, both ways, and the space they share, on the server's own page only (the apps keep their Files
/// filter and get no library), so no protocol carries it.
/// </summary>
public interface IHermesFiles
{
    /// <summary>Every file kept, newest first, with the space used and the limit.</summary>
    Task<HermesFilesState> FilesAsync(CancellationToken cancellationToken = default);
    /// <summary>A file's name, type and bytes; null when it isn't kept.</summary>
    Task<HermesFileContent?> ReadFileAsync(string id, CancellationToken cancellationToken = default);
    /// <summary>
    /// Deletes files: their bytes go, and the messages that carried them stay, each attachment saying the file was
    /// deleted. All in one go: each conversation naming some is saved once. A conversation that can't be saved fails
    /// only its own files; the others are deleted.
    /// </summary>
    Task<HermesFilesDeleted> DeleteFilesAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default);
    /// <summary>The space every Hermes file may take together. Lower than what is used, it refuses new files
    /// only.</summary>
    Task SetFilesLimitAsync(long bytes, CancellationToken cancellationToken = default);
}

/// <summary>A kept file as the page lists it: its assistant (profile, and the conversation's name), name, type, size,
/// who sent it and when.</summary>
public sealed record HermesFileRow(string Id, string Profile, string Assistant, string Name, string MimeType, long Size, bool FromHermes, DateTimeOffset At);

public sealed record HermesFilesState(IReadOnlyList<HermesFileRow> Files, long Used, long Limit);

/// <summary>How a delete of several files went: deleted, already gone, or not deleted (still listed, to try again),
/// with the first failure's type for the log.</summary>
public sealed record HermesFilesDeleted(int Deleted, int Gone, int Failed, string? Failure = null);

public sealed record HermesFileContent(string Name, string MimeType, byte[] Bytes)
{
    public override string ToString() => $"HermesFileContent {{ MimeType = {MimeType}, Length = {Bytes.Length} }}";
}

/// <summary>The server's repeats (<c>ServerRepeats</c>) send their prompt this way, so the thread shows it as a small
/// "Scheduled" label.</summary>
public interface IHermesPrompts
{
    bool Accepts(string chatId);
    Task<SendReceipt> SendScheduledAsync(string chatId, string text, CancellationToken cancellationToken = default);
}
