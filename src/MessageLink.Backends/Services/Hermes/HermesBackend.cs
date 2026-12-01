using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Hermes;

/// <summary>
/// Hermes Agent: one thread a profile, over Hermes's API server (<see cref="HermesClient"/>). Plain HTTP, no helper process. Each
/// thread keeps one Hermes session and sends only the new turn, as a run (HermesBackend.Runs); Hermes holds the conversation and
/// compacts it in place under the same id, so the thread's whole scrollback lives here and in the server's history, as for every
/// service. The reply streams in: the thread shows it as it fills, and the typing line says what Hermes is doing while it works.
/// </summary>
/// <remarks>
/// The owner's privacy line (2026-11-14): Hermes gets only what is typed or sent in its own thread. This backend is reached only
/// through the routers for <c>hermes:</c> ids, takes text and any file (pictures in the turn, other files by link), and offers Hermes nothing to call back through. Replying,
/// reacting, editing, deleting and every directory, group and settings action are refused by name in the routers.
/// </remarks>
internal sealed partial class HermesBackend : IChatReader, IRealtimeFeed, IMessageSender, IReadStateWriter, IAttachmentBackend, ITypingService,
    IHermesAccount, IHermesPrompts, IDisposable
{
    /// <summary>The longest a send waits for Hermes to accept the turn before it answers anyway and lets the reply come when it comes.</summary>
    internal TimeSpan AcceptWait { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>How often a reply that is filling in is shown again.</summary>
    internal TimeSpan FillEvery { get; init; } = TimeSpan.FromMilliseconds(300);
    /// <summary>Checks of a profile that answered; one that did not is asked again on <see cref="RetrySteps"/>, never faster.</summary>
    internal TimeSpan CheckEvery { get; init; } = TimeSpan.FromMinutes(15);
    internal IReadOnlyList<TimeSpan> RetrySteps { get; init; } =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)];
    internal const int MaxProfiles = 20, MaxTextLength = 32_000, MaxTitleLength = 64;
    internal const long MaxImageBytes = 20 << 20;
    private static readonly string[] ImageTypes = ["image/jpeg", "image/png", "image/gif", "image/webp"];

    private readonly HermesStore store;
    // Every file either way, and the space they take (#237).
    private readonly HermesFiles files;
    internal HermesFiles Files => files;
    // Report tokens, setup and add codes, and their limits: who may post to a thread outside a turn.
    private readonly HermesReportAccess access;
    private readonly HermesClient client;
    private readonly TimeProvider clock;
    private readonly Action<string> log;
    // The threads, and the gate every change to them, the settings and the report access is made under: a thread changes only through it (#260).
    private readonly HermesThreadCommit threads;
    private readonly RealtimeBuffer realtime;
    private readonly Channel<TypingUpdate> typing = Channel.CreateUnbounded<TypingUpdate>();
    private readonly ConcurrentDictionary<string, Status> statuses = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stop = new();
    private TaskCompletionSource checkNow = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? loaded;
    private HermesSettings settings = HermesSettings.Empty;
    private int turnsRunning;
    // Moves on each save of the settings, so an answer to a check or a turn made with the settings before it never says how the new ones stand
    // (an old key's 401 arriving after a new key was saved would otherwise block the new one).
    private int generation;
    private CancellationTokenSource? checking;
    internal TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(20);

    private sealed record Status(string Word, string? Title, DateTimeOffset NextCheck, int Failures);

    /// <param name="connect">Opens each connection to Hermes: the server's, which reaches a Hermes at a tailnet address through its own tailnet door
    /// (<c>TailnetOutbound</c>). Without it, a plain socket.</param>
    public HermesBackend(IStateProtector protector, HermesStore? store = null, HttpClient? http = null, TimeProvider? clock = null, Action<string>? log = null,
        Func<System.Net.DnsEndPoint, CancellationToken, ValueTask<Stream>>? connect = null)
    {
        this.store = store ?? new HermesStore(AppPaths.Combine("Hermes"), protector);
        this.clock = clock ?? TimeProvider.System;
        this.log = log ?? AppLog.Write;
        this.store.Log ??= this.log;
        access = new(this.store, this.clock, this.log, MaxProfiles);
        files = new(this.store, this.log);
        client = new HermesClient(http ?? Http(connect));
        realtime = new(256, line => this.log("hermes " + line));
        threads = new(this.store, Has, NewThread, change => realtime.TryWrite(change), this.clock);
    }

    /// <summary>The client Hermes is reached with, each connection opened by <paramref name="connect"/> when one is given.</summary>
    internal static HttpClient Http(Func<System.Net.DnsEndPoint, CancellationToken, ValueTask<Stream>>? connect)
    {
        // No redirects: a 307 would carry the turn and its pictures to another host. A buffered answer (models, approvals, errors, the session read)
        // is a few kilobytes; the cap keeps an address that answers without end from filling the server's memory.
        var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(10), AllowAutoRedirect = false };
        // With its own way to connect, a tailnet Hermes is never reached through a proxy: the callback would be handed the proxy's address instead of
        // Hermes's, so its requests, key included, would go to the proxy, not through the door (review of #183). Any other address keeps the
        // machine's proxy, as before.
        if (connect is not null)
        {
            handler.Proxy = new TailnetBypass();
            handler.ConnectCallback = (context, cancellationToken) => connect(context.DnsEndPoint, cancellationToken);
        }
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 8 * 1024 * 1024 };
    }

    // The machine's proxy, read at each request, for everything but a tailnet host.
    private sealed class TailnetBypass : System.Net.IWebProxy
    {
        public System.Net.ICredentials? Credentials { get => System.Net.Http.HttpClient.DefaultProxy.Credentials; set => System.Net.Http.HttpClient.DefaultProxy.Credentials = value; }
        public Uri? GetProxy(Uri destination) => System.Net.Http.HttpClient.DefaultProxy.GetProxy(destination);
        public bool IsBypassed(Uri host) => TailnetAddresses.IsTailnetHost(host.Host) || System.Net.Http.HttpClient.DefaultProxy.IsBypassed(host);
    }

    public event EventHandler? Changed;

    /// <summary>Whether Hermes is set up here: an address and at least one profile.</summary>
    public bool Configured => settings.Configured;
    public bool AnyConnected => settings.Profiles.Any(p => Word(p.Name) == "connected");
    public bool IsConnected(string chatId) => HermesIds.ProfileOf(chatId) is { } profile && Has(profile) && Word(profile) == "connected";

    private string Word(string profile) => statuses.TryGetValue(profile, out var status) ? status.Word : "unchecked";
    private bool Has(string profile) => settings.Profiles.Any(p => p.Name == profile);

    public HermesAccountState State => new(settings.Address,
        [.. settings.Profiles.Select(p => new HermesAgentState(p.Name, Title(p.Name), Word(p.Name), p.Key.Length > 0))],
        CanConfigure: true);

    private readonly object loading = new();
    // The settings or the report tokens a load found there but couldn't read (HermesStore holds the file): read as none,
    // and the load counted as done, Hermes stayed unconfigured, or every report token unknown, until the process restarted.
    // The next caller once the wait is over loads what is still missing again; the wait doubles while it stays held.
    private bool settingsPending = true, reportsPending = true;
    private DateTimeOffset loadRetryAt;
    private TimeSpan loadRetryWait;
    internal TimeSpan LoadRetryDelay { get; set; } = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LoadRetryMost = TimeSpan.FromMinutes(2);

    // A load that faulted is run again by the next caller: kept, it failed every Hermes call until the process restarted.
    public Task LoadAsync()
    {
        lock (loading)
        {
            if (loaded is null or { IsFaulted: true }
                || loaded.IsCompletedSuccessfully && (settingsPending || reportsPending) && clock.GetUtcNow() >= loadRetryAt)
                loaded = Task.Run(LoadCoreAsync);
            return loaded;
        }
    }

    private async Task LoadCoreAsync()
    {
        // Settings that loaded are not read again: what this run has changed since is in memory and saved, and the threads were read with them.
        var read = settingsPending ? await store.ReadSettingsAsync().ConfigureAwait(false) : null;
        var closed = new List<string>();
        var resumes = new List<(string Profile, string MessageId)>();
        await threads.HoldAsync(async book =>
        {
            // Taken as loaded only once the whole load is through: one that faulted after them reads both again.
            var settingsHeld = read is null ? settingsPending : store.SettingsHeld;
            if (read is not null) access.Commit(read, () => settings = read);
            files.Limit = settings.FilesLimit ?? HermesFiles.DefaultLimit;
            var reportsHeld = reportsPending;
            if (reportsPending) reportsHeld = await access.ReadTokensAsync().ConfigureAwait(false);
            // Removing every profile forgets the tokens itself, before the settings are saved.
            await access.PruneAsync().ConfigureAwait(false);
            if (read is not null)
                foreach (var profile in settings.Profiles)
                    if (await book.OpenAsync(profile.Name, thread => Opened(thread, closed, resumes)).ConfigureAwait(false) is { } thread) SeedLastReport(thread);
            await LoadFilesAsync(book).ConfigureAwait(false);
            (settingsPending, reportsPending) = (settingsHeld, reportsHeld);
            loadRetryWait = settingsPending || reportsPending
                ? (loadRetryWait == TimeSpan.Zero ? LoadRetryDelay : TimeSpan.FromTicks(Math.Min(loadRetryWait.Ticks * 2, LoadRetryMost.Ticks)))
                : TimeSpan.Zero;
            loadRetryAt = clock.GetUtcNow() + loadRetryWait;
        }).ConfigureAwait(false);
        log($"hermes loaded configured={(settings.Configured ? 1 : 0)} profiles={settings.Profiles.Count}" + (closed.Count > 0 ? $" approvals_closed={closed.Count}" : "")
            + (settingsPending || reportsPending ? $" held={(settingsPending ? "settings" : "")}{(settingsPending && reportsPending ? "," : "")}{(reportsPending ? "reports" : "")}" : ""));
        Resume(resumes);
    }

    // ---- IHermesAccount ----

    public Task ConfigureAsync(string? address, IReadOnlyList<HermesProfileInput> profiles, CancellationToken cancellationToken = default) =>
        ConfigureAsync(_ => (address, profiles), null, null, cancellationToken);

    /// <summary>
    /// Saves what <paramref name="build"/> makes of the settings as they are once the gate is held, so a change made meanwhile (another assistant added in one
    /// command) is built on, never undone. <paramref name="still"/>, asked under the gate first, can call it off (false answered, nothing changed);
    /// <paramref name="committed"/> runs under the setup lock as the new settings take effect, so a setup code's state and the settings never disagree.
    /// </summary>
    private async Task<bool> ConfigureAsync(Func<HermesSettings, (string? Address, IReadOnlyList<HermesProfileInput> Profiles)> build, Func<bool>? still, Action? committed,
        CancellationToken cancellationToken)
    {
        await LoadAsync().ConfigureAwait(false);
        var resumes = new List<(string Profile, string MessageId)>();
        var renamed = new List<(string ChatId, string[] Ids)>();
        var change = await threads.HoldAsync<(string[] Removed, string[] Added, List<HermesProfileSetting> Kept)?>(async book =>
        {
            if (still?.Invoke() == false) return null;
            var (address, profiles) = build(settings);
            var parsed = HermesClient.ParseBase(address);
            if (profiles.Count > 0 && parsed is null) throw new ArgumentException("Enter the address of Hermes's API server, such as http://192.168.1.20:8642.");
            if (profiles.Count > MaxProfiles) throw new ArgumentException($"Hermes can have up to {MaxProfiles} profiles here.");
            List<HermesProfileSetting> kept = [];
            foreach (var input in profiles)
            {
                var name = input.Name.Trim().ToLowerInvariant();
                if (!HermesClient.ValidProfile(name)) throw new ArgumentException("A profile name uses lowercase letters, numbers, hyphens and underscores, as in Hermes.");
                if (kept.Any(p => p.Name == name)) throw new ArgumentException("Each profile can be added once.");
                var key = input.Key?.Trim() is { Length: > 0 } typed ? typed : settings.Profiles.FirstOrDefault(p => p.Name == name)?.Key;
                if (string.IsNullOrEmpty(key)) throw new ArgumentException("Enter the API key for each profile.");
                if (key.Any(char.IsControl) || key.Length > 512) throw new ArgumentException("That API key can't be used.");
                // Like the key, a name of null keeps the saved one (the app's settings card and older clients send none) and a blank one clears it.
                // The default name typed out is kept as no name, so the field shows blank again and the thread follows the default.
                var title = input.Title is null ? settings.Profiles.FirstOrDefault(p => p.Name == name)?.Title
                    : input.Title.Trim() is { Length: > 0 } named && named != DefaultTitle(name) ? named : null;
                if (title is not null && (title.Any(char.IsControl) || title.Length > MaxTitleLength))
                    throw new ArgumentException($"A conversation name can have up to {MaxTitleLength} characters, on one line.");
                kept.Add(new(name, key, title));
            }
            var next = settings with { Address = parsed?.ToString(), Profiles = kept };
            // Moved before anything changes: an answer made with the old settings that lands meanwhile (during the save) is not taken for the new ones.
            Interlocked.Increment(ref generation);
            var addressChanged = settings.Address != next.Address;
            string[] removed = [.. settings.Profiles.Select(p => p.Name).Except(kept.Select(p => p.Name))];
            string[] added = [.. kept.Select(p => p.Name).Except(settings.Profiles.Select(p => p.Name))];
            // A changed key or address is checked again at once; an unchanged profile keeps what is known of it.
            foreach (var profile in kept)
                if (addressChanged || settings.Profiles.FirstOrDefault(p => p.Name == profile.Name)?.Key != profile.Key) statuses.TryRemove(profile.Name, out _);
            foreach (var gone in removed) statuses.TryRemove(gone, out _);
            // A removed profile's report token, codes and limits go with it, the token saved first (load drops any row whose profile is gone, too). A changed
            // address or key keeps them: the token is the profile's.
            await access.ProfilesGoneAsync(removed).ConfigureAwait(false);
            await store.SaveSettingsAsync(next).ConfigureAwait(false);
            var titled = kept.Where(p => settings.Profiles.Any(old => old.Name == p.Name) && (settings.Profiles.First(old => old.Name == p.Name).Title ?? DefaultTitle(p.Name))
                != (p.Title ?? DefaultTitle(p.Name))).Select(p => p.Name).ToArray();
            access.Commit(next, () =>
            {
                committed?.Invoke();
                settings = next;
            });
            // Hermes's messages carry the thread's name as their sender, and the server's history keeps them: a rename names each of them again, or the copy
            // there would keep the old name, its conversation not having moved since.
            foreach (var name in titled)
                if (book.Find(name) is { } thread)
                    renamed.Add((HermesIds.Chat(name), [.. thread.Messages.Where(m => !m.Outgoing).Select(m => m.Id)]));
            try { Volatile.Read(ref checking)?.Cancel(); } catch (ObjectDisposedException) { }
            foreach (var name in added)
            {
                // Added back while its thread was still here: the runs it left open when it was removed are followed again.
                if (book.Find(name) is { } thread)
                {
                    resumes.AddRange(thread.Messages.Where(m => m.Run?.Id is { } id && !following.ContainsKey(id)).Select(m => (name, m.Id)));
                    continue;
                }
                await OpenSettledAsync(book, name, resumes).ConfigureAwait(false);
            }
            return (removed, added, kept);
        }, cancellationToken).ConfigureAwait(false);
        if (change is not { } done) return false;
        var (removed, added, kept) = done;
        Resume(resumes);
        log($"hermes configured profiles={kept.Count} added={added.Length} removed={removed.Length}");
        if (removed.Length > 0) realtime.TryWrite(new(RealtimeKind.ChatDeleted, null, [.. removed.Select(HermesIds.Chat)], null, clock.GetUtcNow()));
        if (kept.Count > 0) realtime.TryWrite(new(RealtimeKind.ChatChanged, null, [.. kept.Select(p => HermesIds.Chat(p.Name))], null, clock.GetUtcNow()));
        // In batches of 64, the most ids the server's history takes from one event (HistoryCopy.MaxEventIds) before reading the conversation again.
        foreach (var (chatId, ids) in renamed)
            foreach (var batch in ids.Chunk(64)) realtime.TryWrite(new(RealtimeKind.MessageChanged, chatId, batch, false, clock.GetUtcNow()));
        Raise();
        Interlocked.Exchange(ref checkNow, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        return true;
    }

    public async Task NewConversationAsync(string chatId, CancellationToken cancellationToken = default)
    {
        var profile = Profile(chatId);
        await LoadAsync().ConfigureAwait(false);
        await ReadHeldThreadAsync(profile, cancellationToken).ConfigureAwait(false);
        // A thread whose file couldn't be read refuses the save, and the commit changes nothing then: the thread in memory once took the new session, note,
        // read mark and cleared handoff while the save was refused, and the next turn ran on a session the saved thread never had.
        await threads.ChangeAsync(profile, thread =>
        {
            var note = new HermesStoredMessage(NewMessageId(profile), clock.GetUtcNow(), false, NewConversationNote, Kind: "note", State: HermesMessageState.Done);
            // A new conversation starts from nothing: every report so far counts as answered.
            return thread with
            {
                SessionId = NewSessionId(), Messages = [.. thread.Messages, note], ReadUpTo = note.At, ReportsAckedThrough = thread.NextReportSeq, Handoff = null,
            };
        }, cancellationToken).ConfigureAwait(false);
        log($"hermes new_conversation profile={Tag(profile)}");
    }

    // ---- IChatReader ----

    public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        if (olderThan is not null) return new([], false, null, null);
        return await threads.HoldAsync(book => new Page<ChatSummary>([.. settings.Profiles.Select(p => Summary(book, p.Name))], false, null, null), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
    {
        var profile = Profile(chatId);
        await LoadAsync().ConfigureAwait(false);
        return await threads.HoldAsync(book => Summary(book, profile), cancellationToken).ConfigureAwait(false);
    }

    private const int PageSize = 50;

    public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
    {
        var profile = Profile(chatId);
        await LoadAsync().ConfigureAwait(false);
        return await threads.HoldAsync(book =>
        {
            var all = book.Thread(profile).Messages;
            var end = all.Count;
            if (olderThan is not null)
            {
                var at = -1;
                for (var i = 0; i < all.Count; i++) if (all[i].Id == olderThan) { at = i; break; }
                if (at < 0) throw new BackendException(BackendFailure.InvalidResponse, "That page position is no longer valid.");
                end = at;
            }
            var start = Math.Max(0, end - PageSize);
            var items = all.Skip(start).Take(end - start).Select(m => Map(profile, m)).ToArray();
            return new Page<ChatMessage>(items, start > 0, start > 0 && items.Length > 0 ? all[start].Id : null, items.LastOrDefault()?.Id);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
    {
        var profile = Profile(chatId);
        await LoadAsync().ConfigureAwait(false);
        return await threads.HoldAsync(book => book.Thread(profile).Messages.FirstOrDefault(m => m.Id == messageId) is { } found ? Map(profile, found)
            : throw new BackendException(BackendFailure.Unavailable, "That message isn't in this conversation."), cancellationToken).ConfigureAwait(false);
    }

    public ChatMessage? PeekMessage(string chatId, string messageId)
    {
        var profile = HermesIds.ProfileOf(chatId);
        return profile is not null && threads.TryRead(book => book.Find(profile)?.Messages.FirstOrDefault(m => m.Id == messageId) is { } found ? Map(profile, found) : null,
            out var peeked) ? peeked : null;
    }

    // ---- reading ----

    public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(HermesIds.ProfileOf(chatId) is { } p && Has(p));

    /// <summary>Read only here: Hermes keeps no read state of its own and is told nothing.</summary>
    public async Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
    {
        var profile = Profile(chatId);
        await LoadAsync().ConfigureAwait(false);
        await threads.ChangeAsync(profile, thread =>
        {
            var at = thread.Messages.FirstOrDefault(m => m.Id == messageId)?.At ?? thread.Messages.LastOrDefault()?.At;
            return at is not null && (thread.ReadUpTo is null || at > thread.ReadUpTo) ? thread with { ReadUpTo = at } : null;
        }, cancellationToken).ConfigureAwait(false);
    }

    // ---- sending ----

    public async Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default)
    {
        if (HermesIds.ProfileOf(chatId) is { } profile && HermesClient.ValidProfile(profile))
            await ReadHeldThreadAsync(profile, cancellationToken).ConfigureAwait(false);
        return Permission(chatId);
    }

    // A thread whose file is there but couldn't be read is read again when it is next asked for (a send, its permission, a new
    // conversation), so a file that was only locked or briefly out of reach comes back without a restart of the server.
    private async Task ReadHeldThreadAsync(string profile, CancellationToken cancellationToken)
    {
        if (!threads.Unreadable(profile)) return;
        var resumes = new List<(string Profile, string MessageId)>();
        var restored = await threads.HoldAsync(async book =>
        {
            if (!book.Unreadable(profile) || !Has(profile)) return (bool?)null;
            var read = await OpenSettledAsync(book, profile, resumes).ConfigureAwait(false);
            if (read is not null) SeedLastReport(read);
            return read is not null;
        }, cancellationToken).ConfigureAwait(false);
        if (restored is null || threads.Unreadable(profile)) return;
        log($"hermes thread_read_again profile={Tag(profile)} restored={(restored == true ? "yes" : "no")}");
        Resume(resumes);
        Raise();
    }

    // A thread read back after the load (a profile added, a file that couldn't be read before), settled as it opens. Its file reads, so nothing marks it to be
    // read again: a settling that can't be saved leaves it held as read, its open runs followed all the same, and the rest settled at the next start (code
    // review of #260). The load lets the failure through instead, and runs again.
    private async Task<HermesThread?> OpenSettledAsync(HermesThreadCommit.Book book, string profile, List<(string Profile, string MessageId)> resumes)
    {
        try { return await book.OpenAsync(profile, read => Opened(read, [], resumes)).ConfigureAwait(false); }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            log($"hermes thread_open_failed profile={Tag(profile)} error={failure.GetType().Name}");
            return book.Find(profile);
        }
    }

    private SendPermission Permission(string chatId)
    {
        var profile = HermesIds.ProfileOf(chatId);
        if (profile is null || !Has(profile)) return new(false, "This Hermes profile isn't set up. Add it in Settings.");
        // Its saved file is there but couldn't be read: a send would start the thread over on top of it. Read again on the next try.
        if (threads.Unreadable(profile)) return new(false, "This conversation's history couldn't be opened. Try again later.", MaxTextLength);
        return Word(profile) switch
        {
            "key_rejected" => new(false, "Hermes rejected this profile's API key. Change it in Settings.", MaxTextLength),
            "no_profile" => new(false, "Hermes doesn't have this profile at its address. Check it in Settings.", MaxTextLength),
            _ => new(true, "", MaxTextLength),
        };
    }

    public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) =>
        SendAsync(chatId, text, [], "message", cancellationToken);

    public bool Accepts(string chatId) => HermesIds.ProfileOf(chatId) is { } profile && Has(profile);

    public Task<SendReceipt> SendScheduledAsync(string chatId, string text, CancellationToken cancellationToken = default) =>
        SendAsync(chatId, text, [], "scheduled", cancellationToken);

    private async Task<SendReceipt> SendAsync(string chatId, string? text, IReadOnlyList<OutgoingFile> sending, string kind,
        CancellationToken cancellationToken)
    {
        var profile = Profile(chatId);
        await LoadAsync().ConfigureAwait(false);
        await ReadHeldThreadAsync(profile, cancellationToken).ConfigureAwait(false);
        var permission = Permission(chatId);
        if (!permission.Allowed) throw new SendException(false, permission.Reason);
        if (text is not null && !TextLimit.Fits(text, MaxTextLength)) throw new SendException(false, "That message is too long for Hermes.");
        var setting = settings.Profiles.First(p => p.Name == profile);
        var address = HermesClient.ParseBase(settings.Address) ?? throw new SendException(false, "Hermes isn't set up. Add its address in Settings.");
        if (sending.Count > 0) await EnsureFilesAsync(cancellationToken).ConfigureAwait(false);
        // Kept only once every check has passed and nothing left can be cancelled before the message names them, so a refused send leaves no file behind.
        var kept = new List<HermesStoredFile>();
        foreach (var file in sending)
        {
            if (await files.SaveAsync(profile, file.Name, file.MimeType, false, file.Bytes, clock.GetUtcNow()).ConfigureAwait(false) is not { } record)
            {
                await ForgetFilesAsync(kept).ConfigureAwait(false);
                throw new SendException(false, NoRoom);
            }
            kept.Add(new(record.Id, record.MimeType, record.Size, Name: record.Name));
        }
        // Not cancelled once files are kept: only the message naming them lists them.
        var (sessionId, turn) = await threads.HoldAsync(book =>
        {
            var thread = book.Thread(profile);
            // The unanswered reports go to Hermes with this message, and the files by link; the thread keeps only what the owner typed (HermesTurnReports).
            return (thread.SessionId, Carry(thread, kind, TurnText(string.IsNullOrEmpty(text) ? null : text, kept)));
        }, kept.Count == 0 ? cancellationToken : CancellationToken.None).ConfigureAwait(false);
        // With a run not yet started from its first save: a server that stops before the run's own save finds it uncertain, never sent and silent.
        var outgoing = new HermesStoredMessage(NewMessageId(profile), clock.GetUtcNow(), true, string.IsNullOrEmpty(text) ? null : text, kind, HermesMessageState.Sent,
            kept.Count > 0 ? kept : null, Run: new(null, NewMessageId(profile), Session: sessionId));
        var accepted = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // In the thread from the start, so the receipt resolves at once; taken out again if Hermes refuses before the send answers. Not told for being added:
        // clients hear of it once Hermes takes the turn (HermesThreadCommit).
        // Listed on the page from here, whether or not the save took: a failed one leaves the file where it can be deleted, not counted and hidden.
        try { await threads.ChangeAsync(profile, thread => thread with { Messages = [.. thread.Messages, outgoing] }).ConfigureAwait(false); }
        finally { foreach (var file in kept) files.Commit(file.Id); }
        // The turn outlives the caller: the reply streams in after the send has answered.
        var generation = Volatile.Read(ref this.generation);
        _ = Task.Run(() => TurnAsync(profile, chatId, address, setting.Key, sessionId, outgoing, turn, [.. sending.Where(i => AttachmentKind(i.MimeType, i.Bytes.LongLength) == "img").Select(i => $"data:{i.MimeType};base64,{Convert.ToBase64String(i.Bytes)}")], accepted, generation));
        try { await Task.WhenAny(accepted.Task, Task.Delay(AcceptWait, clock, cancellationToken)).ConfigureAwait(false); }
        finally
        {
            // Answered: from here a refusal marks the message not sent in the thread instead (TurnAsync).
            accepted.TrySetResult(null);
        }
        if (accepted.Task.Result is HermesException refused)
        {
            await threads.ChangeAsync(profile, thread => thread with { Messages = [.. thread.Messages.Where(m => m.Id != outgoing.Id)] }).ConfigureAwait(false);
            await ForgetFilesAsync(kept).ConfigureAwait(false);
            throw new SendException(false, HermesTurn.Sentence(refused.Failure));
        }
        return new(chatId, outgoing.Id);
    }

    // Hermes's run ended in another session than the one sent: it moved the conversation, so the next turn follows it. Not when the thread started
    // over while this turn ran: the new conversation's id wins.
    private async Task MovedAsync(string profile, string sent, string echoed)
    {
        if (await threads.ChangeAsync(profile, thread => thread.SessionId == sent ? thread with { SessionId = echoed } : null).ConfigureAwait(false) is not null)
            log($"hermes session_moved profile={Tag(profile)}");
    }

    // Applies how a turn ended and closes its run, in one save: the reply, the prompt's state, the line said, what the turn carried answered, and the run
    // gone. A server that stops before it follows the run again; one that stops after finds it settled whole. `replyId`: the id the reply takes, which
    // already names the reply when one showed as it filled in. The prompt's state is set on the message as it is now: the run's own saves are on it.
    private async Task EndTurnAsync(string profile, string outgoingId, TurnReports turn, string? replyId, TurnOutcome outcome)
    {
        await threads.HoldAsync(async book =>
        {
            var thread = book.Thread(profile);
            var list = thread.Messages.ToList();
            var at = list.FindIndex(m => m.Id == outgoingId);
            replyId ??= at >= 0 ? list[at].Run?.ReplyId : null;
            var shown = replyId is null ? -1 : list.FindIndex(m => m.Id == replyId);
            HermesStoredMessage? reply = null;
            if (outcome.Reply is { } last)
            {
                reply = (shown >= 0 ? list[shown] : new(replyId ?? NewMessageId(profile), clock.GetUtcNow(), false, null)) with { Text = last.Text, State = last.State };
                if (shown >= 0) list[shown] = reply; else list.Add(reply);
            }
            // A reply shown as it filled whose run ended with no words to keep: it stays as far as it got.
            else if (shown >= 0 && list[shown].State == HermesMessageState.Streaming) list[shown] = list[shown] with { State = HermesMessageState.Interrupted };
            // A start Hermes refused before the send answered leaves the message as it is, its run unstarted and so not told: the send takes it out.
            if (at >= 0 && !(outcome.Prompt is null && list[at].Run is { Id: null })) list[at] = list[at] with { Run = null, State = outcome.Prompt ?? list[at].State };
            if (outcome.Note is { } words) list.Add(new(NewMessageId(profile), clock.GetUtcNow(), false, words, Kind: "note", State: HermesMessageState.Done));
            var next = thread with { Messages = list };
            if (outcome.Took) next = Answered(next, turn);
            // Told as new only now, whole: a notification says the reply, not its first words.
            await book.CommitAsync(next, reply is null ? null : [reply.Id]).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    // Changes a message in place by id, as the thread holds it now; nothing when it is gone.
    private Task EditAsync(string profile, string messageId, Func<HermesStoredMessage, HermesStoredMessage> change) =>
        threads.ChangeAsync(profile, thread => Edited(thread, messageId, change));

    private static HermesThread? Edited(HermesThread thread, string messageId, Func<HermesStoredMessage, HermesStoredMessage> change)
    {
        var list = thread.Messages.ToList();
        var at = list.FindIndex(m => m.Id == messageId);
        if (at < 0) return null;
        list[at] = change(list[at]);
        return thread with { Messages = list };
    }

    private Task NoteAsync(string profile, string words) =>
        threads.ChangeAsync(profile, thread => thread with
        {
            Messages = [.. thread.Messages, new(NewMessageId(profile), clock.GetUtcNow(), false, words, Kind: "note", State: HermesMessageState.Done)],
        });

    // ---- files ----

    /// <summary>A file the owner sends Hermes, before it is kept: its name (cleaned), type and bytes.</summary>
    private sealed record OutgoingFile(string Name, string MimeType, byte[] Bytes);

    internal const string NoRoom = "There's no room left for Hermes files. Delete some on the server's page to make room.";

    // Under the gate: the index is read and made to agree with the threads once (HermesFiles.LoadAsync); a load that failed is tried again by the next file.
    // Not while the settings couldn't be read: every profile would look removed, and its thread be read behind this backend.
    private async Task LoadFilesAsync(HermesThreadCommit.Book book)
    {
        if (store.SettingsHeld) return;
        try { await files.LoadAsync(Has, book.Find).ConfigureAwait(false); }
        catch (Exception exception) when (exception is not OutOfMemoryException) { log($"hermes files load_failed error={exception.GetType().Name}"); }
    }

    private async Task EnsureFilesAsync(CancellationToken cancellationToken)
    {
        if (files.Ready) return;
        await threads.HoldAsync(LoadFilesAsync, cancellationToken).ConfigureAwait(false);
        if (!files.Ready) throw new SendException(false, "Hermes files can't be kept right now. Try again later.");
    }

    // Files kept for a send or a report that then didn't happen. A failure to forget one leaves it in the list, where it can be deleted; it never hides why.
    private async Task ForgetFilesAsync(IEnumerable<HermesStoredFile> kept)
    {
        foreach (var file in kept)
            try { await files.DeleteAsync(file.Id).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Listed, so it can be deleted on the page.
                files.Commit(file.Id);
                log($"hermes files outcome=forget_failed error={exception.GetType().Name}");
            }
    }

    /// <summary>How a conversation draws a file: a picture the apps can show as a tile (the types and size Hermes takes as pictures: a tile reads the
    /// whole file, and a larger picture from Hermes is drawn as a file), a clip, a recording, else a file's card.</summary>
    internal static string AttachmentKind(HermesStoredFile file) => AttachmentKind(file.MimeType, file.Size);

    private static string AttachmentKind(string mimeType, long size) =>
        ImageTypes.Contains(mimeType, StringComparer.OrdinalIgnoreCase) ? size <= MaxImageBytes ? "img" : "file"
        : mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ? "video"
        : mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ? "audio" : "file";

    // ---- files the owner sends ----

    public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default) => GetSendPermissionAsync(chatId, cancellationToken);

    public async Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default)
    {
        var permission = await GetSendPermissionAsync(chatId, cancellationToken).ConfigureAwait(false);
        return permission.Allowed ? FilePermission(Profile(chatId), file.MimeType, file.Length, file.IsVoiceNote) ?? permission : permission;
    }

    internal const string NeedsReports = "To send Hermes this file, turn on Can message you first for this assistant on the server's Hermes page.";

    // Any file up to the reports' size (#240), the reason it can't go otherwise: a picture Hermes's model sees goes in the turn, and anything else as a
    // link Hermes fetches over the reports door (ml-report --get), which needs reports on. A voice message stays out: on Android a refused recording is lost.
    private SendPermission? FilePermission(string profile, string mimeType, long length, bool voiceNote)
    {
        if (voiceNote) return new(false, "Hermes can't take voice messages.");
        if (length > AgentReportRules.MaxFileBytes) return new(false, "That file is too large for Hermes.");
        if (AttachmentKind(AgentReportRules.FileType(mimeType), length) != "img" && !access.State.Any(s => s.Profile == profile && s.On)) return new(false, NeedsReports);
        return null;
    }

    public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default) =>
        Task.FromResult(new AttachmentCaptionSupport(true, MaxTextLength));

    public async Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null)
    {
        var permission = await GetFilePermissionAsync(chatId, file, cancellationToken).ConfigureAwait(false);
        if (!permission.Allowed) throw new SendException(false, permission.Reason);
        byte[] bytes;
        await using (var source = await file.OpenRead(cancellationToken).ConfigureAwait(false))
        using (var copy = new MemoryStream())
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (copy.Length + read > AgentReportRules.MaxFileBytes) throw new SendException(false, "That file is too large for Hermes.");
                copy.Write(buffer, 0, read);
            }
            bytes = copy.ToArray();
        }
        var type = AgentReportRules.FileType(file.MimeType);
        // Judged again by what was read: a file's stated length can be wrong.
        if (FilePermission(Profile(chatId), type, bytes.LongLength, file.IsVoiceNote) is { } refused) throw new SendException(false, refused.Reason);
        return await SendAsync(chatId, caption, [new(AgentReportRules.FileName(file.Name), type, bytes)], "message", cancellationToken).ConfigureAwait(false);
    }

    public bool CanSave(MessageAttachment attachment) => MediaId(attachment) is not null;

    public async Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default)
    {
        var bytes = await ReadImageAsync(attachment, cancellationToken).ConfigureAwait(false);
        await destination.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default)
    {
        var id = MediaId(attachment) ?? throw new BackendException(BackendFailure.Unsupported, "This file isn't Hermes's.");
        return await files.ReadAsync(id).ConfigureAwait(false) ?? throw new BackendException(BackendFailure.Unavailable, "This file is no longer kept.");
    }

    public static bool OwnsMedia(MessageAttachment attachment) => MediaId(attachment) is not null;
    private static string? MediaId(MessageAttachment attachment) =>
        (attachment.Id ?? attachment.SourceUrl) is { } value && value.StartsWith(HermesIds.MediaPrefix, StringComparison.Ordinal)
        && HermesStore.ValidMediaId(value[HermesIds.MediaPrefix.Length..]) ? value[HermesIds.MediaPrefix.Length..] : null;

    // ---- typing: Hermes working ----

    public bool CanReceive => Configured;
    public bool CanSend => false;
    public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async IAsyncEnumerable<TypingUpdate> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        while (await typing.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            while (typing.Reader.TryRead(out var update)) yield return update;
    }

    private void Typing(string chatId, string? status, bool stopped)
    {
        var profile = HermesIds.ProfileOf(chatId)!;
        typing.Writer.TryWrite(new(chatId, stopped ? [] :
            [new(AgentId(profile), Title(profile), clock.GetUtcNow().AddMinutes(2), status)]));
    }

    // ---- the realtime feed and the checks ----

    public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
    {
        await LoadAsync().ConfigureAwait(false);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
        var checks = Task.Run(() => CheckLoopAsync(both.Token), both.Token);
        try { await realtime.DrainAsync(receive, both.Token).ConfigureAwait(false); }
        finally
        {
            both.Cancel();
            try { await checks.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>Checks every profile once, now. The sample server does this before it opens, so its first clients see settled rows.</summary>
    internal async Task CheckAllAsync(CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        if (HermesClient.ParseBase(settings.Address) is not { } address) return;
        foreach (var profile in settings.Profiles)
        {
            var generation = Volatile.Read(ref this.generation);
            try { Saw(profile.Name, null, await client.ProbeAsync(address, profile.Name, profile.Key, cancellationToken).ConfigureAwait(false), generation); }
            catch (HermesException failure) { Saw(profile.Name, failure.Failure, generation: generation); }
        }
    }

    // Each profile is asked at /v1/models when it was never checked, every CheckEvery while it answers, and on RetrySteps while it
    // does not. A refused key or a missing profile is not asked again until its settings change: the answer would be the same.
    private async Task CheckLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var woken = Volatile.Read(ref checkNow).Task;
            var now = clock.GetUtcNow();
            var address = HermesClient.ParseBase(settings.Address);
            var generation = Volatile.Read(ref this.generation);
            var due = address is null ? [] : settings.Profiles.Where(p => !statuses.TryGetValue(p.Name, out var s) || s.Word is not ("key_rejected" or "no_profile") && s.NextCheck <= now).ToArray();
            foreach (var profile in due)
            {
                // One check at a time, each bounded: a Hermes that never answers is unreachable, not a stall for every check after it. Saving new
                // settings cancels the one in flight (Superseded), so the new ones are checked at once.
                using var pass = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                pass.CancelAfter(ProbeTimeout);
                Volatile.Write(ref checking, pass);
                try
                {
                    var title = await client.ProbeAsync(address!, profile.Name, profile.Key, pass.Token).ConfigureAwait(false);
                    Saw(profile.Name, null, title, generation);
                }
                catch (HermesException failure) { Saw(profile.Name, failure.Failure, generation: generation); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    if (generation != Volatile.Read(ref this.generation)) break;
                    Saw(profile.Name, HermesFailure.Unreachable, generation: generation);
                }
                finally { Interlocked.CompareExchange(ref checking, null, pass); }
            }
            var waits = settings.Profiles.Select(p => statuses.TryGetValue(p.Name, out var s) && s.Word is not ("key_rejected" or "no_profile") ? s.NextCheck - clock.GetUtcNow() : TimeSpan.MaxValue)
                .Where(w => w != TimeSpan.MaxValue).DefaultIfEmpty(TimeSpan.FromHours(1)).Min();
            var wait = waits < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : waits > TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : waits;
            try { await Task.WhenAny(woken, Task.Delay(wait, clock, cancellationToken)).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
        }
    }

    // What a request said of its profile. The title is kept from the last answer that named one.
    private void Saw(string profile, HermesFailure? failure, string? title = null, int generation = -1)
    {
        if (generation >= 0 && generation != Volatile.Read(ref this.generation)) return;
        var before = statuses.TryGetValue(profile, out var was) ? was : null;
        var word = failure switch
        {
            null => "connected",
            HermesFailure.KeyRejected => "key_rejected",
            HermesFailure.NoProfile => "no_profile",
            HermesFailure.Unreachable or HermesFailure.ServerError or HermesFailure.Unknown => "unreachable",
            // Busy, conflict or a refused turn say Hermes answered.
            _ => "connected",
        };
        var failures = word == "unreachable" ? (before?.Failures ?? 0) + 1 : 0;
        var next = clock.GetUtcNow() + (word == "unreachable" ? RetrySteps[Math.Min(failures, RetrySteps.Count) - 1] : CheckEvery);
        var status = new Status(word, title ?? before?.Title, next, failures);
        statuses[profile] = status;
        if (before?.Word == word && before.Title == status.Title) return;
        log($"hermes profile state={word} profile={Tag(profile)} was={before?.Word ?? "unchecked"}");
        var chatId = HermesIds.Chat(profile);
        if (word == "connected") _ = GreetAsync(profile, generation >= 0 ? generation : Volatile.Read(ref this.generation));
        // No Connected, Disconnected or AuthenticationRequired event: a client reads those as a service connection (a sign-in banner, a phone's full
        // re-read on catch-up). How a profile stands travels in the server's state (HermesAccountState) and, when a turn fails, as a line in its thread.
        realtime.TryWrite(new(RealtimeKind.ChatChanged, null, [chatId], null, clock.GetUtcNow()));
        Raise();
    }

    // A profile's first answer, while its thread is still empty, leaves a line of ours there, so the conversation has an activity and comes to the top of every
    // client's list (owner, 2026-11-15: an empty one sorted last, found only by filtering). Saved in the thread, so it happens once: a restart's first check finds
    // the line, and a send or a new conversation fills the thread first. No Hermes turn is spent on it.
    internal const string Greeting = "Connected to Hermes.";

    // Settings saved since the answer (a new key or address, never yet answered) make it not this profile's first answer any more: checked again under the
    // gate, which a save holds (code review, 2026-11-15).
    private async Task GreetAsync(string profile, int generation)
    {
        try
        {
            var greeted = await threads.HoldAsync(async book =>
            {
                // A thread whose file couldn't be read looks empty here, and a greeting saved over it took everything it held.
                if (generation != Volatile.Read(ref this.generation) || !Has(profile) || book.Unreadable(profile)) return null;
                return await book.ChangeAsync(profile, thread =>
                {
                    if (thread.Messages.Count > 0) return null;
                    var note = new HermesStoredMessage(NewMessageId(profile), clock.GetUtcNow(), false, Greeting, Kind: "note", State: HermesMessageState.Done);
                    return thread with { Messages = [note], ReadUpTo = note.At };
                }).ConfigureAwait(false);
            }, stop.Token).ConfigureAwait(false);
            if (greeted is not null) log($"hermes greeted profile={Tag(profile)}");
        }
        catch (Exception failure) when (failure is not OperationCanceledException) { log($"hermes greet failed error={failure.GetType().Name}"); }
        catch (OperationCanceledException) { }
    }

    private void Raise()
    {
        try { Changed?.Invoke(this, EventArgs.Empty); } catch (Exception) { /* a listener must not stop Hermes */ }
    }

    // ---- mapping ----

    private HermesThread NewThread(string profile) => new(profile, NewSessionId(), []);

    /// <summary>A session id in Hermes's own shape (<c>YYYYMMDD_HHMMSS_&lt;8 hex&gt;</c>), made here so the thread owns it from its first turn.</summary>
    private string NewSessionId() => clock.GetUtcNow().UtcDateTime.ToString("yyyyMMdd_HHmmss") + "_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
    private static string NewMessageId(string profile) => HermesIds.Chat(profile) + ":" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    private static string AgentId(string profile) => HermesIds.Chat(profile) + ":agent";
    private static string SelfId(string profile) => HermesIds.Chat(profile) + ":me";

    // The profile's own name as a conversation's, "Hermes" for the default (HermesThreads.DefaultTitle), which a person can rename here. The model Hermes
    // reports stays out of it; a model id read like a code, not a conversation.
    public static string DefaultTitle(string profile) => MessageLink.Presentation.Services.HermesThreads.DefaultTitle(profile);

    // The name the owner gave the profile on the server's page, else the default (owner, 2026-11-15: a profile name is lowercase with no spaces, which
    // reads poorly as a conversation's). It names the thread and Hermes's side of it, so a rename reaches the messages already there.
    private string Title(string profile) => settings.Profiles.FirstOrDefault(p => p.Name == profile)?.Title ?? DefaultTitle(profile);

    private static string Profile(string chatId) => HermesIds.ProfileOf(chatId) is { } profile && HermesClient.ValidProfile(profile) ? profile
        : throw new BackendException(BackendFailure.Unsupported, "That isn't a Hermes conversation.");

    private ChatSummary Summary(HermesThreadCommit.Book book, string profile)
    {
        if (!Has(profile)) throw new BackendException(BackendFailure.Unavailable, "This Hermes profile isn't set up.");
        var thread = book.Thread(profile);
        var title = Title(profile);
        var last = thread.Messages.LastOrDefault();
        var unread = thread.Messages.Count(m => !m.Outgoing && m.Kind is "message" or "approval" && m.State != HermesMessageState.Streaming && (thread.ReadUpTo is null || m.At > thread.ReadUpTo));
        var chatId = HermesIds.Chat(profile);
        return new(chatId, chatId + ":account", title, HermesIds.Network, "single", last?.At, unread, false, false, false, false, null,
            last is null ? null : Map(profile, last), [], null, null,
            new ChatCapabilities(null, null, null, null, false, false, MaxTextLength),
            [new(AgentId(profile), title, IsSelf: false), new(SelfId(profile), "You", IsSelf: true)], 2, ReadUpTo: thread.ReadUpTo);
    }

    private ChatMessage Map(string profile, HermesStoredMessage message)
    {
        var chatId = HermesIds.Chat(profile);
        var attachments = (message.Files ?? []).Select(file =>
        {
            // Deleted on the server's page: a file's card by its name that says so, with nothing to open.
            if (file.Deleted is not null) return new MessageAttachment(file.Name ?? HermesFiles.PictureName(file.MimeType, message.At), "file", null, null, false, false, false, Availability: AttachmentAvailability.Deleted);
            var kind = AttachmentKind(file);
            return new MessageAttachment(file.Name, kind, file.MimeType, file.Size, false, file.MimeType == "image/gif", false, HermesIds.MediaPrefix + file.Id,
                kind == "img" ? HermesIds.MediaPrefix + file.Id : null, file.Width, file.Height);
        }).ToArray();
        var type = message.Kind switch { "note" => "system", "scheduled" => "scheduled", "approval" => "approval", _ => attachments.FirstOrDefault()?.Type };
        // The shared words every client reads: SUCCESS is Sent, FAILED is Failed.
        var sendState = !message.Outgoing ? null : message.State switch { HermesMessageState.Failed => "FAILED", HermesMessageState.Unknown => null, _ => "SUCCESS" };
        return new(message.Id, chatId, message.Outgoing ? SelfId(profile) : AgentId(profile),
            message.Outgoing ? null : Title(profile),
            message.At, message.At.UtcTicks.ToString("D19"), message.Text, type, message.Outgoing, false, false, null, null, attachments, [],
            new MessageDelivery(sendState, null, null, null, new Dictionary<string, bool?>()), Approval: message.Kind == "approval" ? message.Approval : null);
    }

    /// <summary>A short one-way tag for a profile in the logs: never its name.</summary>
    internal static string Tag(string profile) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("hermes:" + profile)))[..8];

    public async Task CloseAsync()
    {
        stop.Cancel();
        for (var i = 0; i < 20 && Volatile.Read(ref turnsRunning) > 0; i++) await Task.Delay(50).ConfigureAwait(false);
        await threads.HoldAsync(async book =>
        {
            // Saved as they stand, what a reply filled in included: a run still open is followed again at the next start, from its cursor, and its reply goes
            // on from what showed.
            foreach (var thread in book.All)
                if (thread.Messages.Any(m => m.State == HermesMessageState.Streaming || m.Run is not null) && !book.Unreadable(thread.Profile))
                {
                    var open = thread.Messages.Where(m => m.Run?.Id is not null).Select(m => m.Run!.ReplyId).ToHashSet(StringComparer.Ordinal);
                    await book.CommitAsync(thread with
                    {
                        Messages = [.. thread.Messages.Select(m => m.State == HermesMessageState.Streaming && !open.Contains(m.Id) ? m with { State = HermesMessageState.Interrupted } : m)],
                    }).ConfigureAwait(false);
                }
        }).ConfigureAwait(false);
    }

    public void Dispose() => stop.Cancel();
}
