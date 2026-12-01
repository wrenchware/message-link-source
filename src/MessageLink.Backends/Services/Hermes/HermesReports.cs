using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Hermes;

// Reports (IAgentReports): a message Hermes, or anything on the home network holding the profile's report token, puts into the profile's thread outside a turn.
// Stored as an ordinary incoming message (Kind "message", Origin "report"), so every rule that counts unread, maps to the wire and notifies treats it as one; only
// the key, the limits and the next turn read Origin. It never starts a turn and never reaches another thread or a service. Who may post, and how often, is
// HermesReportAccess's; the thread is this backend's.
internal sealed partial class HermesBackend : IAgentReports
{
    internal const string ReportOrigin = "report";
    internal const string TooManyReports = "Hermes sent too many reports. Some were not shown.";

    public IReadOnlyList<AgentReportsState> ReportsState => access.State;

    // Under the gate, at load.
    private void SeedLastReport(HermesThread thread)
    {
        if (thread.Messages.LastOrDefault(m => m.Origin == ReportOrigin) is { } last) access.Arrived(thread.Profile, last.At);
    }

    public async Task<string> IssueReportTokenAsync(string profile, string? address = null, CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await access.IssueTokenAsync(profile, address).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    public async Task TurnOffReportsAsync(string profile, CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await access.TurnOffAsync(profile).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    public AgentReportPlace? ReportTokenPlace(byte[] tokenHash)
    {
        // The door asks without loading. Tokens that couldn't be read are asked for again here (LoadAsync waits out its own
        // backoff), so the report after they can be read finds its token without a restart.
        if (loaded is { IsCompletedSuccessfully: true } && (reportsPending || settingsPending)) _ = LoadAsync();
        return loaded is { IsCompletedSuccessfully: true } && access.Token(tokenHash) is { } row ? AgentReportPlace.Of(row.SetupDevice) : null;
    }

    public void ReportRefused(byte[] tokenHash, string reason) => access.Refused(tokenHash, reason);

    public async Task<AgentReportResult> CheckReportAsync(byte[] tokenHash, CancellationToken cancellationToken = default)
    {
        if (loaded is not { IsCompletedSuccessfully: true } || stop.IsCancellationRequested) return new(AgentReportOutcome.Unavailable);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return access.Check(tokenHash); }
        finally { gate.Release(); }
    }

    public async Task<AgentReportResult> DeliverReportAsync(byte[] tokenHash, string text, string? key, CancellationToken cancellationToken = default)
    {
        await deliveries.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return await DeliverTextAsync(tokenHash, text, key, cancellationToken).ConfigureAwait(false); }
        finally { deliveries.Release(); }
    }

    private async Task<AgentReportResult> DeliverTextAsync(byte[] tokenHash, string text, string? key, CancellationToken cancellationToken)
    {
        if (loaded is not { IsCompletedSuccessfully: true } || stop.IsCancellationRequested) return new(AgentReportOutcome.Unavailable);
        string profile, tag;
        HermesStoredMessage report;
        bool limited;
        TimeSpan retry;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (access.Token(tokenHash) is not { } row) return new(AgentReportOutcome.Unknown);
            (profile, tag) = (row.Profile, row.Tag);
            var now = clock.GetUtcNow();
            var digest = AgentReportRules.Digest(text);
            var reports = Reports(profile).ToArray();
            // A retry after a lost answer: the same key within a day is the same report; with other words it is a mistake, refused.
            if (key is not null && reports.LastOrDefault(m => m.ReportKey == key && now - m.At < AgentReportRules.KeyWindow) is { } earlier)
                return earlier.ReportDigest == digest ? new(AgentReportOutcome.Duplicate, earlier.Id, Tag: tag) : new(AgentReportOutcome.KeyReused, Tag: tag);
            (limited, retry) = HermesReportAccess.Limit(Arrivals(profile, reports), now);
            if (!limited)
            {
                // Kept in memory only once it is on disk: a failed save is a failed report (503), never one a retry would find as a duplicate.
                var thread = Thread(profile);
                var seq = thread.NextReportSeq + 1;
                report = new(NewMessageId(profile), now, false, text, State: HermesMessageState.Done, Origin: ReportOrigin, ReportKey: key, ReportDigest: digest, ReportSeq: seq);
                var next = thread with { Messages = [.. thread.Messages, report], NextReportSeq = seq };
                await store.SaveThreadAsync(next).ConfigureAwait(false);
                threads[profile] = next;
                access.Arrived(profile, now);
            }
            else report = null!;
        }
        finally { gate.Release(); }
        var chatId = HermesIds.Chat(profile);
        if (limited)
        {
            // One line in the thread at most once an hour, so a runaway loop shows without flooding it. A note is a line of ours: no unread, no notification.
            if (access.ClaimTooManyNote(profile)) await NoteAsync(profile, chatId, TooManyReports).ConfigureAwait(false);
            return new(AgentReportOutcome.Limited, RetryAfter: retry, Tag: tag);
        }
        // A new arrival, as a finished reply is: unread and notified on every client.
        realtime.TryWrite(new(RealtimeKind.MessageChanged, chatId, [report.Id], true, clock.GetUtcNow()));
        realtime.TryWrite(new(RealtimeKind.ChatChanged, null, [chatId], null, clock.GetUtcNow()));
        return new(AgentReportOutcome.Delivered, report.Id, Tag: tag);
    }

    // Under the gate.
    private IEnumerable<HermesStoredMessage> Reports(string profile) => Thread(profile).Messages.Where(m => m.Origin == ReportOrigin);

    internal static string SpaceFullNote(string name) => $"The space for Hermes files is full, so {name} wasn't kept. Delete files on the server's page to make room.";

    // Reports one at a time, text and files alike: a file's limits, key and space are checked before its bytes are sealed and its message saved after, and a
    // text report landing in between could take the last place in a limit or the same key (code review, 2026-11-30). At most one file is being sealed.
    private readonly SemaphoreSlim deliveries = new(1, 1);

    // What counts against the limits: the reports kept, and the files refused for want of space, so a command that keeps trying can't fill the thread with
    // lines saying so.
    private IEnumerable<DateTimeOffset> Arrivals(string profile, IEnumerable<HermesStoredMessage> reports) => [.. reports.Select(m => m.At), .. access.FilesRefused(profile)];

    public async Task<AgentReportResult> DeliverFileAsync(byte[] tokenHash, AgentReportFile file, string? caption, string? key, CancellationToken cancellationToken = default)
    {
        if (loaded is not { IsCompletedSuccessfully: true } || stop.IsCancellationRequested) return new(AgentReportOutcome.Unavailable);
        // A retry with the same key is the same report only with the same words and the same file.
        var digest = AgentReportRules.Digest((caption ?? "") + "\n" + file.Name + "\n" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file.Bytes)));
        await deliveries.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string profile, tag;
            bool limited;
            TimeSpan retry;
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (access.Token(tokenHash) is not { } row) return new(AgentReportOutcome.Unknown);
                (profile, tag) = (row.Profile, row.Tag);
                var now = clock.GetUtcNow();
                var reports = Reports(profile).ToArray();
                if (key is not null && reports.LastOrDefault(m => m.ReportKey == key && now - m.At < AgentReportRules.KeyWindow) is { } earlier)
                    return earlier.ReportDigest == digest ? new(AgentReportOutcome.Duplicate, earlier.Id, Tag: tag) : new(AgentReportOutcome.KeyReused, Tag: tag);
                (limited, retry) = HermesReportAccess.Limit(Arrivals(profile, reports), now);
                if (!limited) await LoadFilesAsync().ConfigureAwait(false);
            }
            finally { gate.Release(); }
            var chatId = HermesIds.Chat(profile);
            if (limited)
            {
                if (access.ClaimTooManyNote(profile)) await NoteAsync(profile, chatId, TooManyReports).ConfigureAwait(false);
                return new(AgentReportOutcome.Limited, RetryAfter: retry, Tag: tag);
            }
            if (!files.Ready) return new(AgentReportOutcome.Unavailable, Tag: tag);
            // Kept before a message names it, outside the gate, so sealing a large file never holds up the conversations.
            if (await files.SaveAsync(profile, file.Name, file.MimeType, true, file.Bytes, clock.GetUtcNow()).ConfigureAwait(false) is not { } kept)
            {
                HermesStoredMessage note;
                await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    // Reports turned off, or the profile removed, while the space was asked: nothing more goes in the thread. Checked under the gate the
                    // turning off takes, with the note saved in the same hold.
                    if (access.Token(tokenHash) is null || !Has(profile)) return new(AgentReportOutcome.Unknown);
                    access.FileRefused(profile, clock.GetUtcNow());
                    note = new(NewMessageId(profile), clock.GetUtcNow(), false, SpaceFullNote(file.Name), Kind: "note", State: HermesMessageState.Done);
                    var thread = Thread(profile);
                    threads[profile] = thread with { Messages = [.. thread.Messages, note] };
                    await store.SaveThreadAsync(threads[profile]).ConfigureAwait(false);
                }
                finally { gate.Release(); }
                realtime.TryWrite(new(RealtimeKind.MessageChanged, chatId, [note.Id], false, clock.GetUtcNow()));
                realtime.TryWrite(new(RealtimeKind.ChatChanged, null, [chatId], null, clock.GetUtcNow()));
                return new(AgentReportOutcome.SpaceFull, Tag: tag);
            }
            HermesStoredMessage report;
            await gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                // Reports turned off, or the profile removed, while the file was being kept: it isn't delivered, and isn't kept.
                if (access.Token(tokenHash) is null || !Has(profile))
                {
                    await ForgetFilesAsync([new(kept.Id, kept.MimeType, kept.Size)]).ConfigureAwait(false);
                    return new(AgentReportOutcome.Unknown);
                }
                var now = clock.GetUtcNow();
                var thread = Thread(profile);
                var seq = thread.NextReportSeq + 1;
                report = new(NewMessageId(profile), now, false, caption, State: HermesMessageState.Done, Files: [new(kept.Id, kept.MimeType, kept.Size, Name: kept.Name)],
                    Origin: ReportOrigin, ReportKey: key, ReportDigest: digest, ReportSeq: seq);
                var next = thread with { Messages = [.. thread.Messages, report], NextReportSeq = seq };
                try { await store.SaveThreadAsync(next).ConfigureAwait(false); }
                catch
                {
                    await ForgetFilesAsync([new(kept.Id, kept.MimeType, kept.Size)]).ConfigureAwait(false);
                    throw;
                }
                threads[profile] = next;
                access.Arrived(profile, now);
                files.Commit(kept.Id);
            }
            finally { gate.Release(); }
            realtime.TryWrite(new(RealtimeKind.MessageChanged, chatId, [report.Id], true, clock.GetUtcNow()));
            realtime.TryWrite(new(RealtimeKind.ChatChanged, null, [chatId], null, clock.GetUtcNow()));
            return new(AgentReportOutcome.Delivered, report.Id, Tag: tag);
        }
        finally { deliveries.Release(); }
    }

    public async Task<AgentReportFile?> ReadSentFileAsync(byte[] tokenHash, string fileId, CancellationToken cancellationToken = default)
    {
        if (loaded is not { IsCompletedSuccessfully: true } || stop.IsCancellationRequested) return null;
        string profile, tag;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (access.Token(tokenHash) is not { } row) return null;
            (profile, tag) = (row.Profile, row.Tag);
            if (!files.Ready) await LoadFilesAsync().ConfigureAwait(false);
        }
        finally { gate.Release(); }
        // Only what the owner sent this profile: the agent's own files are its already, and another profile's are never its to read.
        var file = files.Find(fileId) is { FromHermes: false } found && found.Profile == profile ? found : null;
        var bytes = file is null ? null : await files.ReadAsync(fileId).ConfigureAwait(false);
        log($"hermes report fetch outcome={(bytes is null ? "missing" : "sent")} file={Tag(fileId)} tag={tag}{(bytes is null ? "" : $" bytes={bytes.Length}")}");
        return bytes is null ? null : new(file!.Name, file.MimeType, bytes);
    }
}
