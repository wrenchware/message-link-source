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
        return await threads.HoldAsync(_ => access.IssueTokenAsync(profile, address), cancellationToken).ConfigureAwait(false);
    }

    public async Task TurnOffReportsAsync(string profile, CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        await threads.HoldAsync(_ => access.TurnOffAsync(profile), cancellationToken).ConfigureAwait(false);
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
        return await threads.HoldAsync(_ => access.Check(tokenHash), cancellationToken).ConfigureAwait(false);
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
        var (result, limitedProfile) = await threads.HoldAsync<(AgentReportResult, string?)>(async book =>
        {
            if (access.Token(tokenHash) is not { } row) return (new(AgentReportOutcome.Unknown), null);
            var (profile, tag) = (row.Profile, row.Tag);
            var now = clock.GetUtcNow();
            var digest = AgentReportRules.Digest(text);
            var thread = book.Thread(profile);
            var reports = Reports(thread).ToArray();
            // A retry after a lost answer: the same key within a day is the same report; with other words it is a mistake, refused.
            if (key is not null && reports.LastOrDefault(m => m.ReportKey == key && now - m.At < AgentReportRules.KeyWindow) is { } earlier)
                return (earlier.ReportDigest == digest ? new(AgentReportOutcome.Duplicate, earlier.Id, Tag: tag) : new(AgentReportOutcome.KeyReused, Tag: tag), null);
            var (limited, retry) = HermesReportAccess.Limit(Arrivals(profile, reports), now);
            if (limited) return (new(AgentReportOutcome.Limited, RetryAfter: retry, Tag: tag), profile);
            // Kept in memory only once it is on disk: a failed save is a failed report (503), never one a retry would find as a duplicate. Told as a new
            // arrival, as a finished reply is: unread and notified on every client.
            var seq = thread.NextReportSeq + 1;
            var report = new HermesStoredMessage(NewMessageId(profile), now, false, text, State: HermesMessageState.Done, Origin: ReportOrigin, ReportKey: key,
                ReportDigest: digest, ReportSeq: seq);
            await book.CommitAsync(thread with { Messages = [.. thread.Messages, report], NextReportSeq = seq }, [report.Id]).ConfigureAwait(false);
            access.Arrived(profile, now);
            return (new(AgentReportOutcome.Delivered, report.Id, Tag: tag), null);
        }, cancellationToken).ConfigureAwait(false);
        // One line in the thread at most once an hour, so a runaway loop shows without flooding it. A note is a line of ours: no unread, no notification.
        if (limitedProfile is not null && access.ClaimTooManyNote(limitedProfile)) await NoteAsync(limitedProfile, TooManyReports).ConfigureAwait(false);
        return result;
    }

    // Under the gate.
    private static IEnumerable<HermesStoredMessage> Reports(HermesThread thread) => thread.Messages.Where(m => m.Origin == ReportOrigin);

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
            // An answer here ends the delivery before any file is kept; null goes on to keep it.
            var (answer, profile, tag, limited) = await threads.HoldAsync<(AgentReportResult?, string, string, bool)>(async book =>
            {
                if (access.Token(tokenHash) is not { } row) return (new(AgentReportOutcome.Unknown), "", "", false);
                var now = clock.GetUtcNow();
                var reports = Reports(book.Thread(row.Profile)).ToArray();
                if (key is not null && reports.LastOrDefault(m => m.ReportKey == key && now - m.At < AgentReportRules.KeyWindow) is { } earlier)
                    return (earlier.ReportDigest == digest ? new(AgentReportOutcome.Duplicate, earlier.Id, Tag: row.Tag) : new(AgentReportOutcome.KeyReused, Tag: row.Tag), "", "", false);
                var (over, retry) = HermesReportAccess.Limit(Arrivals(row.Profile, reports), now);
                if (over) return (new(AgentReportOutcome.Limited, RetryAfter: retry, Tag: row.Tag), row.Profile, row.Tag, true);
                await LoadFilesAsync(book).ConfigureAwait(false);
                return (null, row.Profile, row.Tag, false);
            }, cancellationToken).ConfigureAwait(false);
            if (answer is not null)
            {
                if (limited && access.ClaimTooManyNote(profile)) await NoteAsync(profile, TooManyReports).ConfigureAwait(false);
                return answer;
            }
            if (!files.Ready) return new(AgentReportOutcome.Unavailable, Tag: tag);
            // Kept before a message names it, outside the gate, so sealing a large file never holds up the conversations.
            if (await files.SaveAsync(profile, file.Name, file.MimeType, true, file.Bytes, clock.GetUtcNow()).ConfigureAwait(false) is not { } kept)
                return await threads.HoldAsync(async book =>
                {
                    // Reports turned off, or the profile removed, while the space was asked: nothing more goes in the thread. Checked under the gate the
                    // turning off takes, with the note saved in the same hold.
                    if (access.Token(tokenHash) is null || !Has(profile)) return new AgentReportResult(AgentReportOutcome.Unknown);
                    access.FileRefused(profile, clock.GetUtcNow());
                    await book.ChangeAsync(profile, thread => thread with
                    {
                        Messages = [.. thread.Messages, new(NewMessageId(profile), clock.GetUtcNow(), false, SpaceFullNote(file.Name), Kind: "note", State: HermesMessageState.Done)],
                    }).ConfigureAwait(false);
                    return new AgentReportResult(AgentReportOutcome.SpaceFull, Tag: tag);
                }, CancellationToken.None).ConfigureAwait(false);
            return await threads.HoldAsync(async book =>
            {
                // Reports turned off, or the profile removed, while the file was being kept: it isn't delivered, and isn't kept.
                if (access.Token(tokenHash) is null || !Has(profile))
                {
                    await ForgetFilesAsync([new(kept.Id, kept.MimeType, kept.Size)]).ConfigureAwait(false);
                    return new AgentReportResult(AgentReportOutcome.Unknown);
                }
                var now = clock.GetUtcNow();
                var thread = book.Thread(profile);
                var seq = thread.NextReportSeq + 1;
                var report = new HermesStoredMessage(NewMessageId(profile), now, false, caption, State: HermesMessageState.Done,
                    Files: [new(kept.Id, kept.MimeType, kept.Size, Name: kept.Name)], Origin: ReportOrigin, ReportKey: key, ReportDigest: digest, ReportSeq: seq);
                try { await book.CommitAsync(thread with { Messages = [.. thread.Messages, report], NextReportSeq = seq }, [report.Id]).ConfigureAwait(false); }
                catch
                {
                    await ForgetFilesAsync([new(kept.Id, kept.MimeType, kept.Size)]).ConfigureAwait(false);
                    throw;
                }
                access.Arrived(profile, now);
                files.Commit(kept.Id);
                return new AgentReportResult(AgentReportOutcome.Delivered, report.Id, Tag: tag);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally { deliveries.Release(); }
    }

    public async Task<AgentReportFile?> ReadSentFileAsync(byte[] tokenHash, string fileId, CancellationToken cancellationToken = default)
    {
        if (loaded is not { IsCompletedSuccessfully: true } || stop.IsCancellationRequested) return null;
        var token = await threads.HoldAsync(async book =>
        {
            if (access.Token(tokenHash) is not { } row) return null;
            if (!files.Ready) await LoadFilesAsync(book).ConfigureAwait(false);
            return row;
        }, cancellationToken).ConfigureAwait(false);
        if (token is null) return null;
        // Only what the owner sent this profile: the agent's own files are its already, and another profile's are never its to read.
        var file = files.Find(fileId) is { FromHermes: false } found && found.Profile == token.Profile ? found : null;
        var bytes = file is null ? null : await files.ReadAsync(fileId).ConfigureAwait(false);
        log($"hermes report fetch outcome={(bytes is null ? "missing" : "sent")} file={Tag(fileId)} tag={token.Tag}{(bytes is null ? "" : $" bytes={bytes.Length}")}");
        return bytes is null ? null : new(file!.Name, file.MimeType, bytes);
    }
}
