using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Hermes;

/// <summary>The address and the profiles, each with its own key. Saved sealed; the keys never leave the
/// server.</summary>
/// <remarks><see cref="FilesLimit"/>: the space every Hermes file may take together, set on the server's page; null for
/// <see cref="HermesThreadCommit.DefaultFilesLimit"/>.</remarks>
public sealed record HermesSettings(string? Address, IReadOnlyList<HermesProfileSetting> Profiles, long? FilesLimit = null)
{
    public static HermesSettings Empty { get; } = new(null, []);
    public bool Configured => HermesClient.ParseBase(Address) is not null && Profiles.Count > 0;
}
/// <summary>A profile: its name in Hermes, its key, and the thread's name when the server's owner gave it one (null:
/// <see cref="HermesBackend.DefaultTitle"/>).</summary>
public sealed record HermesProfileSetting(string Name, string Key, string? Title = null)
{
    public override string ToString() => $"HermesProfileSetting {{ Name = {Name} }}";
}

/// <summary>One message of a thread as the server keeps it: Hermes holds no history this side can read back.</summary>
public sealed record HermesStoredMessage(string Id, DateTimeOffset At, bool Outgoing, string? Text,
    // "message" (default), "note" (a line of ours: Hermes unreachable, a new conversation), "scheduled" (a repeat's
    // prompt).
    string Kind = "message",
    HermesMessageState State = HermesMessageState.Sent,
    // The files the message carries (HermesFiles keeps their bytes): pictures sent to Hermes, files Hermes sent.
    IReadOnlyList<HermesStoredFile>? Files = null,
    // A report (IAgentReports): "report", posted with the profile's report token outside a turn; null for everything
    // else. The key and the digest of the cleaned text are kept for reports only, so a retry within a day is recognised
    // after a restart.
    string? Origin = null, string? ReportKey = null, string? ReportDigest = null,
    // A report's place in the thread's own sequence (HermesThread.NextReportSeq): the next turn carries the unanswered
    // ones by it, never by time.
    long ReportSeq = 0,
    // Kind "approval": the command Hermes holds and how the request stands, and what it takes to answer it (Hold), so a
    // request whose run is still open stays answerable across a restart of the server; a pending one whose run has
    // settled is closed at load.
    MessageLink.Core.Messaging.AgentApproval? Approval = null, HermesHold? Hold = null,
    // An outgoing message whose Hermes run hasn't settled: what it takes to follow the run again after a restart.
    // Cleared once the run settles.
    HermesRunState? Run = null);

/// <summary>What answers a held command: Hermes's run, its prompt id and the execution generation the answer must
/// name.</summary>
public sealed record HermesHold(string RunId, string RequestId, long? Generation);

/// <summary>
/// The run carrying an outgoing message, saved before Hermes is asked so a server start can follow it again
/// (<c>HermesBackend.Runs</c>). <see cref="Id"/>: null until Hermes answered the start, so one still null at load may
/// or may not have reached Hermes. <see cref="Seq"/>: the last event read (Hermes numbers them from 0; -1 before any),
/// where its events resume. <see cref="ReplyId"/>: the id the reply takes, kept from the first piece to the whole.
/// <see cref="Through"/> and <see cref="Handoff"/>: what the turn carried (the reports up to that sequence, the
/// thread's pending handoff), answered once Hermes takes it. <see cref="Retry"/>: the turn's one resend into a new
/// session. <see cref="StopAsked"/>: Stop was pressed for it on the server's page. <see cref="Session"/>: the session
/// it was sent in, which the thread may since have left (New conversation): a run followed again moves or restarts
/// nothing past it.
/// </summary>
public sealed record HermesRunState(string? Id, string ReplyId, long Seq = -1, long? Through = null, bool Handoff = false, bool Retry = false, bool StopAsked = false,
    string? Session = null);
/// <summary>
/// How a stored message stands. Outgoing: <see cref="Sent"/>, <see cref="Failed"/> (Hermes refused it),
/// <see cref="Unknown"/> (it may have reached Hermes, and is never sent again by itself). Incoming, notes, approvals
/// and reports: <see cref="Streaming"/> while a reply still fills in, <see cref="Done"/>, <see cref="Interrupted"/>.
/// One type for both directions because a message keeps one state field on disk; the words there are its lowercase
/// names.
/// </summary>
[JsonConverter(typeof(HermesMessageStateWords))]
public enum HermesMessageState { Sent, Failed, Unknown, Streaming, Done, Interrupted }

/// <summary>The words threads have always been saved with, so no file needs a migration. A word that is none of them
/// fails the read like any damaged value.</summary>
internal sealed class HermesMessageStateWords : JsonConverter<HermesMessageState>
{
    public override HermesMessageState Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetString() switch
    {
        "sent" => HermesMessageState.Sent,
        "failed" => HermesMessageState.Failed,
        "unknown" => HermesMessageState.Unknown,
        "streaming" => HermesMessageState.Streaming,
        "done" => HermesMessageState.Done,
        "interrupted" => HermesMessageState.Interrupted,
        _ => throw new JsonException("hermes message state"),
    };

    public override void Write(Utf8JsonWriter writer, HermesMessageState value, JsonSerializerOptions options) => writer.WriteStringValue(value switch
    {
        HermesMessageState.Sent => "sent",
        HermesMessageState.Failed => "failed",
        HermesMessageState.Unknown => "unknown",
        HermesMessageState.Streaming => "streaming",
        HermesMessageState.Done => "done",
        HermesMessageState.Interrupted => "interrupted",
        _ => throw new JsonException("hermes message state"),
    });
}

/// <summary>A file a message carries, by its id in the thread commit's files (<c>HermesThreadCommit.HermesFiles</c>):
/// its type, size, a picture's size when known, and its name (absent for pictures saved without a name by earlier
/// versions).</summary>
public sealed record HermesStoredFile(string Id, string MimeType, long Size, double? Width = null, double? Height = null, string? Name = null,
    // When it was deleted on the server's page: its bytes are gone and the message says so; null while it is kept.
    DateTimeOffset? Deleted = null);

/// <summary>The report tokens: a row a profile with reports on. Only a token's SHA-256 (hex) is kept, with its one-way
/// log tag.</summary>
public sealed record HermesReportTokens(IReadOnlyList<HermesReportToken> Rows)
{
    public static HermesReportTokens Empty { get; } = new([]);
}
/// <summary>One token: the profile whose thread it writes into, the kind of agent behind it ("hermes" today), its hash,
/// tag and when it was made, and the address its code names (host and port; absent in older files), which a new code
/// starts from. A token set up in one command also keeps the setup code's hash and id (so a setup whose answer was lost
/// can finish, even after a restart, and the page can say it is done) and the address the setup came from. A setup
/// through the tailnet door keeps that device's tailnet addresses too: the token is then taken from it alone
/// (AgentReportPlace; absent in older files: a home one).</summary>
public sealed record HermesReportToken(string Profile, string Source, string Hash, string Tag, DateTimeOffset Created, string? Address = null,
    string? SetupHash = null, string? SetupId = null, string? SetupFrom = null, IReadOnlyList<string>? SetupDevice = null);

/// <summary>A thread: its Hermes session and its messages.</summary>
public sealed record HermesThread(string Profile, string SessionId, IReadOnlyList<HermesStoredMessage> Messages, string? Title = null,
    DateTimeOffset? ReadUpTo = null,
    // The last report sequence handed out, and the highest one a turn Hermes took has carried (or a new conversation
    // passed): the reports above it and at most the snapshot's go with the user's next message. Absent in older files,
    // so both read as 0.
    long NextReportSeq = 0, long ReportsAckedThrough = 0,
    // After Hermes couldn't continue a session and the thread moved to a new one (HermesBackend.Restart): the recent
    // messages, as the JSON line the next turn carries so the new session knows what came before. Cleared once Hermes
    // takes a turn that carried it, or by New conversation.
    string? Handoff = null);

/// <summary>
/// Everything Hermes keeps between runs, under the data folder's <c>Hermes</c> folder, each file sealed by the server's
/// protector: the settings (address, profiles and their keys), one file a thread (its session id and messages), and the
/// pictures sent to it. Message bodies are private, so nothing here is written in the clear.
/// </summary>
public sealed class HermesStore(string root, IStateProtector protector)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private readonly SemaphoreSlim gate = new(1, 1);

    private string SettingsPath => Path.Combine(root, "settings.protected");
    private string ThreadPath(string profile) => Path.Combine(root, "threads", profile + ".protected");
    private string MediaPath(string id) => Path.Combine(root, "media", id + ".protected");

    public async Task<HermesSettings> ReadSettingsAsync() => await ReadAsync<HermesSettings>(SettingsPath) ?? HermesSettings.Empty;
    public Task SaveSettingsAsync(HermesSettings settings) => WriteAsync(SettingsPath, settings);

    // The report tokens' hashes, one a profile with reports on. Not in backups (the Hermes folder isn't): after a
    // restore reports are turned on again.
    private string ReportsPath => Path.Combine(root, "reports.protected");
    public async Task<HermesReportTokens> ReadReportTokensAsync() => await ReadAsync<HermesReportTokens>(ReportsPath) ?? HermesReportTokens.Empty;
    public Task SaveReportTokensAsync(HermesReportTokens tokens) => WriteAsync(ReportsPath, tokens);

    // The index of every file kept (HermesFiles); the bytes are each in media\<id>.protected. Not in backups, as the
    // rest of the folder isn't.
    private string FilesPath => Path.Combine(root, "files.protected");
    public Task<HermesFileIndex?> ReadFileIndexAsync() => ReadAsync<HermesFileIndex>(FilesPath);
    public Task SaveFileIndexAsync(HermesFileIndex index) => WriteAsync(FilesPath, index);
    internal bool FileIndexHeld => held.ContainsKey(FilesPath);

    /// <summary>The profiles with a thread saved here, set up or not: a removed profile's thread stays on disk, and its
    /// files with it.</summary>
    public IReadOnlyList<string> SavedThreadProfiles()
    {
        try
        {
            return [.. Directory.EnumerateFiles(Path.Combine(root, "threads"), "*.protected").Select(Path.GetFileNameWithoutExtension).OfType<string>()
                .Where(HermesClient.ValidProfile).Order(StringComparer.Ordinal)];
        }
        catch (DirectoryNotFoundException) { return []; }
    }

    public async Task<HermesThread?> ReadThreadAsync(string profile) =>
        HermesClient.ValidProfile(profile) ? await ReadAsync<HermesThread>(ThreadPath(profile)) : null;
    public Task SaveThreadAsync(HermesThread thread) =>
        HermesClient.ValidProfile(thread.Profile) ? WriteAsync(ThreadPath(thread.Profile), thread) : throw new ArgumentException("Invalid profile.");
    public void DeleteThread(string profile)
    {
        if (!HermesClient.ValidProfile(profile)) return;
        try { File.Delete(ThreadPath(profile)); held.TryRemove(ThreadPath(profile), out _); } catch (IOException) { }
    }
    /// <summary>Whether the last read of the settings, or of the report tokens, found the file there but couldn't read
    /// it.</summary>
    internal bool SettingsHeld => held.ContainsKey(SettingsPath);
    internal bool ReportTokensHeld => held.ContainsKey(ReportsPath);
    /// <summary>Whether this profile's thread file is there but couldn't be read, so nothing may be saved over it in
    /// this run.</summary>
    internal bool ThreadHeld(string profile) => HermesClient.ValidProfile(profile) && held.ContainsKey(ThreadPath(profile));

    /// <summary>A media id is ours only: 32 lowercase hex characters, the only thing that ever names a file
    /// here.</summary>
    public static bool ValidMediaId(string? id) => id is { Length: 32 } && id.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
    public static string NewMediaId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public async Task SaveMediaAsync(string id, byte[] bytes)
    {
        if (!ValidMediaId(id)) throw new ArgumentException("Invalid media id.");
        Directory.CreateDirectory(Path.GetDirectoryName(MediaPath(id))!);
        await ReplaceAsync(MediaPath(id), await protector.ProtectAsync(bytes));
    }

    public bool MediaExists(string id) => ValidMediaId(id) && File.Exists(MediaPath(id));

    /// <summary>Whether a thread was set aside as unreadable (MoveAside): its messages may name files, so nothing may
    /// be counted as unnamed.</summary>
    public bool HasSetAsideThreads()
    {
        try { return Directory.EnumerateFiles(Path.Combine(root, "threads"), "*.protected.unreadable-*").Any(); }
        catch (DirectoryNotFoundException) { return false; }
    }

    /// <summary>Removes bytes a save never finished (a crash before its rename): never a file, only what was being
    /// written.</summary>
    public int DeleteMediaLeftovers()
    {
        var removed = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(Path.Combine(root, "media"), "*.protected.tmp").ToArray())
                try { File.Delete(path); removed++; } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        catch (DirectoryNotFoundException) { }
        return removed;
    }

    /// <summary>The ids of every file's bytes kept here.</summary>
    public IReadOnlyList<string> SavedMediaIds()
    {
        try { return [.. Directory.EnumerateFiles(Path.Combine(root, "media"), "*.protected").Select(Path.GetFileNameWithoutExtension).OfType<string>().Where(ValidMediaId)]; }
        catch (DirectoryNotFoundException) { return []; }
    }

    /// <summary>Removes a file's bytes, or throws why it couldn't; one already gone is removed.</summary>
    public void RemoveMedia(string id)
    {
        if (ValidMediaId(id)) File.Delete(MediaPath(id));
    }

    public void DeleteMedia(string id)
    {
        if (!ValidMediaId(id)) return;
        try { File.Delete(MediaPath(id)); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    public async Task<byte[]?> ReadMediaAsync(string id)
    {
        if (!ValidMediaId(id) || !File.Exists(MediaPath(id))) return null;
        try { return await protector.UnprotectAsync(await File.ReadAllBytesAsync(MediaPath(id))); }
        catch (Exception exception) when (exception is IOException or CryptographicException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Fixed words for the server's log: a file that couldn't be read or replaced at once, by its kind
    /// only.</summary>
    internal Action<string>? Log { get; set; }
    /// <summary>How long a read, or a replace, that another process refused waits before its one more try
    /// (<see cref="RetryBusyAsync"/>).</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(250);
    // Files that are there but couldn't be read (still failing after one retry): nothing is written over them in this
    // run. Read as missing, a thread would be started afresh and greeted, and that save would replace the session id,
    // the report sequence, the handoff, the read mark and the approvals; unreadable settings would read as none, and
    // the next save would lose every key.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> held = new(StringComparer.Ordinal);

    // Null when the file is missing, or when it couldn't be read. Only a definite answer that it isn't there counts as
    // missing: File.Exists says false for a file it may not look at too. Bytes that are damaged for certain (an empty
    // file, a value whose own framing the protector refused, or one that opened but isn't what was saved) are moved
    // aside with the time, so nothing of it is lost and a new one can start in its place. Anything else holds the path:
    // the file or the key couldn't be read, the protector failed for its own reasons, or the value failed
    // authentication or decryption, which may only mean a different key (a key file replaced, another Windows account)
    // and must not cost the file. Saves to a held path are refused until a read succeeds, and the file is left exactly
    // as it was.
    private async Task<T?> ReadAsync<T>(string path) where T : class
    {
        await gate.WaitAsync();
        try
        {
            byte[] bytes;
            try { bytes = await ReadBytesAsync(path); }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException) { held.TryRemove(path, out _); return null; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return Hold<T>(path, exception); }
            if (bytes.Length == 0) return MoveAside<T>(path, new InvalidDataException("empty"));
            byte[] plain;
            try { plain = await protector.UnprotectAsync(bytes); }
            catch (Exception exception) when (SealedFraming.IsDamaged(exception)) { return MoveAside<T>(path, exception); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { return Hold<T>(path, exception); }
            T? value;
            try { value = JsonSerializer.Deserialize<T>(plain, Json); }
            catch (JsonException exception) { return MoveAside<T>(path, exception); }
            if (value is null) return MoveAside<T>(path, new JsonException("empty"));
            held.TryRemove(path, out _);
            return value;
        }
        finally { gate.Release(); }
    }

    // A read that fails for a moment is tried once more before the path is held.
    private Task<byte[]> ReadBytesAsync(string path) => RetryBusyAsync(path, "read", () => File.ReadAllBytesAsync(path));

    // Another process with the file open for a moment (an indexer, antivirus, a backup tool) refuses a read of it, or a
    // rename over it, until it lets go: the step is tried once more after RetryDelay. Only the file step itself, never
    // the sealing, so a protector's failure is never taken for a busy file; and only a refusal (Windows answers a
    // rename over a file open without delete sharing as access denied), never a disk's own error.
    private async Task<T> RetryBusyAsync<T>(string path, string step, Func<Task<T>> work)
    {
        try { return await work(); }
        catch (Exception exception) when (exception is UnauthorizedAccessException || MessageLink.Storage.FileInUse.Is(exception))
        {
            Log?.Invoke($"hermes store busy file={Kind(path)} step={step} outcome=retry error={exception.GetType().Name}");
            await Task.Delay(RetryDelay);
            return await work();
        }
    }

    private T? Hold<T>(string path, Exception exception) where T : class
    {
        held[path] = 0;
        Log?.Invoke($"hermes store unreadable file={Kind(path)} outcome=held error={exception.GetType().Name}");
        return null;
    }

    private T? MoveAside<T>(string path, Exception exception) where T : class
    {
        var aside = path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        try { File.Move(path, aside, overwrite: false); }
        catch (Exception moving) when (moving is IOException or UnauthorizedAccessException) { return Hold<T>(path, exception); }
        held.TryRemove(path, out _);
        Log?.Invoke($"hermes store unreadable file={Kind(path)} outcome=moved_aside error={exception.GetType().Name}");
        return null;
    }

    private string Kind(string path) =>
        path == SettingsPath ? "settings" : path == ReportsPath ? "reports" : path == FilesPath ? "files"
            : Path.GetFileName(Path.GetDirectoryName(path)) switch { "threads" => "thread", "media" => "media", _ => "other" };

    private async Task WriteAsync<T>(string path, T value)
    {
        var sealedBytes = await protector.ProtectAsync(JsonSerializer.SerializeToUtf8Bytes(value, Json));
        await gate.WaitAsync();
        try
        {
            if (held.ContainsKey(path)) throw new IOException("hermes_store_unreadable");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await ReplaceAsync(path, sealedBytes);
        }
        finally { gate.Release(); }
    }

    // Flushed to the disk before the rename: renamed unflushed, a power cut could leave the new name over bytes never
    // written, which is the likeliest way a file here becomes unreadable. A rename still refused after its retry leaves
    // the folder as it was.
    private async Task ReplaceAsync(string path, byte[] bytes)
    {
        var temporary = path + ".tmp";
        await MessageLink.Storage.DurableFile.WriteAsync(temporary, bytes);
        try
        {
            await RetryBusyAsync(path, "replace", () =>
            {
                File.Move(temporary, path, overwrite: true);
                return Task.FromResult(true);
            });
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
