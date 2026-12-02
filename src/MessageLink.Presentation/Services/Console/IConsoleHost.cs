using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>How much the console shows. Quiet: messages, calls and voicemail. Normal: also edits, unsends, reactions,
/// connection and catch-up lines. All: also read receipts and typing.</summary>
public enum ConsoleVerbosity { Quiet, Normal, All }

/// <summary>A service's connection as the console shows it.</summary>
public enum ConsoleServiceState { Connected, Offline, Unconfigured, SignInNeeded }

/// <summary>A send the console lists: one still being followed (<see cref="ConsoleStates.InFlight"/>), one scheduled, or one the server says did not go.</summary>
public enum ConsoleQueueState { Sending, Pending, Unknown, Held, Scheduled, NotSent }

/// <summary>The console states' words, in one place.</summary>
public static class ConsoleStates
{
    /// <summary>Still being followed: its outcome is not settled yet, or not known.</summary>
    public static bool InFlight(this ConsoleQueueState state) => state is ConsoleQueueState.Sending or ConsoleQueueState.Pending or ConsoleQueueState.Unknown or ConsoleQueueState.Held;

    public static string Word(this ConsoleServiceState state) => state switch
    {
        ConsoleServiceState.Connected => "connected",
        ConsoleServiceState.Offline => "offline",
        ConsoleServiceState.Unconfigured => "not set up",
        ConsoleServiceState.SignInNeeded => "sign-in needed",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    public static string Word(this ConsoleQueueState state) => state switch
    {
        ConsoleQueueState.Sending => "sending",
        ConsoleQueueState.Pending => "pending",
        ConsoleQueueState.Unknown => "unknown",
        ConsoleQueueState.Held => "held",
        ConsoleQueueState.Scheduled => "scheduled",
        ConsoleQueueState.NotSent => "not sent",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };
}

/// <summary>One service's connection and its helper process, as the server already knows them.</summary>
/// <param name="Network">The service's network name ("Messenger", "Google Voice"); empty when not known.</param>
/// <param name="ProcessId">The helper's process id while it runs.</param>
/// <param name="MemoryBytes">The helper process's working set while it runs.</param>
/// <param name="CpuTime">The helper process's total processor time while it runs; the console works out a rate from two.</param>
/// <param name="LastEvent">When the service last sent this PC anything (ConnectionHealth).</param>
/// <param name="LastSend">When a send on the service was last confirmed (ConnectionHealth).</param>
/// <param name="ExitHow">How the helper last ended ("exited", "killed", "gone"), with <paramref name="LastExit"/> its code.</param>
public sealed record ConsoleProcessStatus(string Name, ConsoleServiceState State, bool Running = false, TimeSpan? Uptime = null,
    int Restarts = 0, int? LastExit = null, string Network = "", int? ProcessId = null, long? MemoryBytes = null,
    TimeSpan? CpuTime = null, DateTimeOffset? LastEvent = null, DateTimeOffset? LastSend = null, string? ExitHow = null,
    DateTimeOffset? ExitAt = null);
public sealed record ConsoleSystemStatus(string Version, IReadOnlyList<ConsoleProcessStatus> Processes, int PendingSends = 0,
    int Scheduled = 0);

/// <summary>A count the app keeps, by name, with its size where the holder knows it.</summary>
public sealed record ConsoleCount(string Name, long Count, long? Bytes = null);

/// <summary>The Message Link process itself, read when asked: sizes and counts only. The window's memory log reads it.</summary>
public sealed record ConsolePerf(DateTimeOffset At, TimeSpan Uptime, TimeSpan CpuTime, int Processors, long WorkingSet,
    long PrivateBytes, long Managed, long Heap, long Committed, long Fragmented, IReadOnlyList<long> Generations,
    IReadOnlyList<int> Collections, int Handles, int Gdi, int User, int Threads, IReadOnlyList<ConsoleCount> Caches);

/// <summary>A send the app is still following, or one scheduled for later. Text is the user's own words, shown only.</summary>
public sealed record ConsoleQueueItem(ConsoleQueueState State, string ChatId, string Text, DateTimeOffset Created, DateTimeOffset? Due = null);

/// <summary>What /mirror says: the server's newest check of its copies against each service, and whether one is under way.</summary>
public sealed record ConsoleMirror(bool Running, IReadOnlyList<ConsoleMirrorService> Services);
public sealed record ConsoleMirrorService(string Name, DateTimeOffset At, int Checked, int Differed, int Missing, int Extra, int Changed, int Skipped);

public enum ConsoleCheckLevel { Ok, Info, Warn, Fail }
/// <summary>One line of /diag: a check the server can answer from what it already holds.</summary>
public sealed record ConsoleCheck(ConsoleCheckLevel Level, string Name, string Detail);

/// <summary>What /whoami, /neofetch and /diag say about this PC and this copy of Message Link.</summary>
/// <param name="Install">"installed" for the per-user installation, "dev" for a build run from the source tree.</param>
public sealed record ConsoleEnvironment(string Version, string Os, string Architecture, string Runtime, string AppSdk,
    string Machine, string User, string Install, string DataFolder, DateTimeOffset Launched, double Scale = 1);

/// <summary>New lines of a diagnostic log from <paramref name="Position"/> onwards. Reset: the file started again (a new
/// run or a rotation) and these lines replace what was shown.</summary>
public sealed record ConsoleLogRead(IReadOnlyList<string> Lines, long Position, bool Reset);

/// <summary>How a conversation or message action the console asked for ended. Unavailable: the app offers no such action
/// here, and nothing was asked. Refused: nothing changed. Unknown: it may or may not have happened, and is never retried.</summary>
public enum ConsoleActionOutcome { Done, Unavailable, Refused, Unknown }

/// <summary>A console action's outcome, with the app's own words for it when it has some (a menu's notice or status).</summary>
public sealed record ConsoleActionResult(ConsoleActionOutcome Outcome, string? Message = null)
{
    public static readonly ConsoleActionResult Done = new(ConsoleActionOutcome.Done);
    public static readonly ConsoleActionResult Unavailable = new(ConsoleActionOutcome.Unavailable);
    public static Task<ConsoleActionResult> NotHere => Task.FromResult(Unavailable);
}

/// <summary>
/// The message menu as the host read it for one message: what it offers, and the account it was read for (the host's own
/// value, which the console never reads). A command reads it once and acts on it, so the offer is checked in one place and
/// the server is asked once; the menu's own actions still refuse it if the account changed meanwhile.
/// </summary>
public sealed record ConsoleMessageMenu(ChatMessage Message, MessageActionOptions Options, ProfileEpoch Epoch);

/// <summary>How an answer to a held command ended: the request's state (MessageLink.Core.Messaging.AgentApprovalStates) when the server said, its words when it refused.</summary>
public sealed record ConsoleApprovalResult(ConsoleActionOutcome Outcome, string? State = null, string? Message = null)
{
    public static readonly ConsoleApprovalResult Unavailable = new(ConsoleActionOutcome.Unavailable);
}

/// <summary>How a repeat the console asked for ended, with the server's words when it refused, and when the repeat next fires.</summary>
public sealed record ConsoleRepeatResult(ConsoleActionOutcome Outcome, string? Message = null, DateTimeOffset? NextDue = null)
{
    public static readonly ConsoleRepeatResult Unavailable = new(ConsoleActionOutcome.Unavailable);
}

/// <summary>
/// What the chat console asks of the program around it: mlink's terminal host, over Message Link Server. Every member is
/// an explicit user action, a preference, or a read of state the server already holds — never a provider request of the
/// console's own. The console opens no window and has no notifications of its own: opening a conversation, the tour and
/// pausing notifications are the Message Link app's. Members with defaults may be left out, so such a host shows less.
/// </summary>
public interface IConsoleHost
{
    /// <summary>Snapshots of existing connection/helper state; never a request to a provider.</summary>
    ConsoleSystemStatus SystemStatus => new("dev", []);
    /// <summary>Mutes or unmutes a conversation in Message Link, never on the service.</summary>
    Task SetMutedAsync(ChatSummary chat, bool muted);

    // ---- Read-only views of what the server already holds (/top, /queues, /diag, /logs, /thread) ----

    /// <summary>Unsettled sends and scheduled sends, oldest first.</summary>
    IReadOnlyList<ConsoleQueueItem> Queue => [];
    IReadOnlyList<ConsoleCheck> Checks() => [];
    ConsoleEnvironment? Environment => null;
    /// <summary>The sanitized diagnostic logs by name (in mlink, the server's), in a fixed order.</summary>
    IReadOnlyList<string> LogSources => [];
    /// <summary>Lines of a log after <paramref name="from"/> (a byte position from an earlier read; 0 for the tail).</summary>
    Task<ConsoleLogRead> ReadLogAsync(string source, long from, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ConsoleLogRead([], 0, false));
    /// <summary>
    /// The server's check of its copies against the services (/mirror), and with <paramref name="start"/> one started now: the server then reads its most
    /// recently active conversations from each service. Null when the server cannot say (an older server).
    /// </summary>
    Task<ConsoleMirror?> MirrorAsync(bool start, CancellationToken cancellationToken = default) => Task.FromResult<ConsoleMirror?>(null);
    /// <summary>A conversation's history as the server already holds it; never a provider read.</summary>
    Task<HistorySnapshot?> SavedHistoryAsync(string chatId) => Task.FromResult<HistorySnapshot?>(null);
    /// <summary>
    /// One conversation's recent history for a command that named it (/msgs name, ^): the server's whole history, which may ask the service for its newest
    /// page once if the server has never read it, as opening the conversation would. Nothing is marked read. Where the server has no such copy, what
    /// <see cref="SavedHistoryAsync"/> holds.
    /// </summary>
    Task<HistorySnapshot?> ConversationHistoryAsync(string chatId) => SavedHistoryAsync(chatId);

    // ---- Conversation actions: the conversation menu's own, with its checks (the window's conversation menu) ----
    // Each is an explicit command the user typed on a line of its own; none is retried. A server that does not know one
    // leaves it unavailable. Archive, delete and spam run through ConversationActions, which also says what is offered and its words.

    /// <summary>Archive or unarchive: on the service, except Instagram and linked conversations, kept in Message Link.</summary>
    Task<ConsoleActionResult> SetArchivedAsync(ChatSummary chat, bool archived) => ConsoleActionResult.NotHere;
    /// <summary>Pin or unpin, in Message Link only.</summary>
    Task<ConsoleActionResult> SetPinnedAsync(ChatSummary chat, bool pinned) => ConsoleActionResult.NotHere;
    /// <summary>The menu's Mark as unread, in Message Link only.</summary>
    Task<ConsoleActionResult> MarkUnreadAsync(ChatSummary chat) => ConsoleActionResult.NotHere;
    /// <summary>The menu's Delete, once the user has said yes to <see cref="ConversationActions.DeleteQuestion"/>.</summary>
    Task<ConsoleActionResult> DeleteChatAsync(ChatSummary chat) => ConsoleActionResult.NotHere;
    /// <summary>The menu's Block and report spam (<paramref name="spam"/> true, once the user has said yes) or Not spam.</summary>
    Task<ConsoleActionResult> SetSpamAsync(ChatSummary chat, bool spam) => ConsoleActionResult.NotHere;
    /// <summary>The menu's Remind me later (a snooze, in Message Link); null calls it off.</summary>
    Task<ConsoleActionResult> SnoozeAsync(ChatSummary chat, DateTimeOffset? until) => ConsoleActionResult.NotHere;
    /// <summary>Your labels, by name; empty where there are none or labels are not available.</summary>
    IReadOnlyList<string> LabelNames => [];
    /// <summary>False while the label book is not loaded (no profile yet, or a book that could not be read): a label command is refused then.</summary>
    bool LabelsAvailable => true;
    /// <summary>Puts a label on a conversation or takes it off, in Message Link, as the menu's Labels does.</summary>
    Task<ConsoleActionResult> SetLabelAsync(ChatSummary chat, string label, bool on) => ConsoleActionResult.NotHere;

    // ---- Message actions: the message menu's own (MessageActionsViewModel) ----

    /// <summary>The message menu for this message, as the menu asks for it; null when the server cannot say, which the
    /// console treats as nothing offered. The console checks the offer against it and hands it to the action it chose.</summary>
    Task<ConsoleMessageMenu?> MessageMenuAsync(ChatMessage message) => Task.FromResult<ConsoleMessageMenu?>(null);
    /// <summary>Adds or removes one of your reactions on the menu's message. Seen by everyone in the conversation.</summary>
    Task<ConsoleActionResult> ReactAsync(ConsoleMessageMenu menu, string reaction, bool remove) => ConsoleActionResult.NotHere;
    /// <summary>Edits your own message. Seen by everyone in the conversation.</summary>
    Task<ConsoleActionResult> EditAsync(ConsoleMessageMenu menu, string text) => ConsoleActionResult.NotHere;
    /// <summary>Delete for me (<paramref name="everyone"/> false) or for everyone, as the menu's items do.</summary>
    Task<ConsoleActionResult> DeleteMessageAsync(ConsoleMessageMenu menu, bool everyone) => ConsoleActionResult.NotHere;
    /// <summary>The menu's Save: keeps the message in Saved Messages.</summary>
    Task<ConsoleActionResult> SaveMessageAsync(ChatSummary chat, ChatMessage message) => ConsoleActionResult.NotHere;
    /// <summary>The menu's Remind me: Saved Messages with a time.</summary>
    Task<ConsoleActionResult> RemindAsync(ChatSummary chat, ChatMessage message, DateTimeOffset at) => ConsoleActionResult.NotHere;

    // ---- Hermes (protocol 31): its own threads only ----
    // Hermes only ever gets what is typed or sent in its own thread, so none of these takes another conversation.

    /// <summary>New conversation: the Hermes thread starts over on a fresh Hermes session, and its scrollback stays.</summary>
    Task<ConsoleActionResult> NewHermesConversationAsync(string chatId) => ConsoleActionResult.NotHere;
    /// <summary>Whether this server keeps repeats (a server: ServerLimits.Repeats). False: none are offered.</summary>
    bool KeepsRepeats => false;
    /// <summary>The repeats the server keeps for a Hermes thread, oldest first: its own rows as this terminal holds them, never a provider read.</summary>
    Task<IReadOnlyList<RepeatingSend>> RepeatsAsync(string chatId) => Task.FromResult<IReadOnlyList<RepeatingSend>>([]);
    /// <summary>A new repeat in a Hermes thread: on <paramref name="days"/> (bit 0 Sunday) at <paramref name="minute"/> after midnight in the
    /// server's time zone. Asked once, never retried.</summary>
    Task<ConsoleRepeatResult> CreateRepeatAsync(string chatId, string text, int days, int minute) => Task.FromResult(ConsoleRepeatResult.Unavailable);
    /// <summary>Stops a repeat. Asked once, never retried.</summary>
    Task<ConsoleRepeatResult> CancelRepeatAsync(string id) => Task.FromResult(ConsoleRepeatResult.Unavailable);
    /// <summary>Answers a command Hermes holds for approval (protocol 32): approve runs it once, otherwise it is denied. Asked once, never retried; the
    /// result carries how the request stands afterwards.</summary>
    Task<ConsoleApprovalResult> AnswerHermesApprovalAsync(string chatId, string messageId, bool approve) => Task.FromResult(ConsoleApprovalResult.Unavailable);

    /// <summary>Puts text on the clipboard (| copy).</summary>
    void Copy(string text) { }
}
