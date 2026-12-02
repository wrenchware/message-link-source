using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Hermes;

// Every turn is a Hermes run. Hermes admits it durably and runs it whether or not anyone reads its events, so the run's
// id, the cursor into its events and the id its reply takes are saved with the user's message before anything else: a
// broken connection resumes the events from the cursor, and a server start follows every run still open, read-only.
// When Hermes has dropped the events (300 s after a run starts with no reader, or after Hermes restarts) the run's
// status is asked on FollowSteps until it ends, for up to FollowFor, and its whole output replaces whatever showed. A
// run Hermes lost in a crash ("unknown") would hold every later turn in the session: it is resolved here, which reruns
// nothing. A start whose answer was lost is asked once more with the same idempotency key, and only when Hermes keeps
// its keys across its own restarts; otherwise the message is uncertain and never sent again.
internal sealed partial class HermesBackend : IHermesReplies
{
    /// <summary>The waits between asking how a run stands while its events can't be read; the last repeats.</summary>
    internal IReadOnlyList<TimeSpan> FollowSteps { get; init; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1)];
    /// <summary>How long after the message a run is followed before its answer counts as lost.</summary>
    internal TimeSpan FollowFor { get; init; } = TimeSpan.FromDays(1);
    /// <summary>The longest a start waits for Hermes's answer before its outcome is unknown.</summary>
    internal TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>The longest a run's events go without a line (Hermes sends a keepalive every ten seconds) before the
    /// connection counts as broken.</summary>
    internal TimeSpan EventsIdle { get; init; } = TimeSpan.FromSeconds(60);

    // The runs followed now, so a load that runs again never follows one twice.
    private readonly ConcurrentDictionary<string, byte> following = new(StringComparer.Ordinal);
    // The runs Hermes was asked to stop, or may have been: a later refused Stop of the same run never takes its
    // Stopping back.
    private readonly ConcurrentDictionary<string, byte> stopsTaken = new(StringComparer.Ordinal);

    private (Uri Address, string Key)? Current(string profile) =>
        settings.Profiles.FirstOrDefault(p => p.Name == profile) is { } setting && HermesClient.ParseBase(settings.Address) is { } address ? (address, setting.Key) : null;

    private async Task TurnAsync(string profile, string chatId, Uri address, string key, string sessionId, HermesStoredMessage outgoing, TurnReports turn,
        IReadOnlyList<string> images, TaskCompletionSource<Exception?> accepted, int generation)
    {
        Interlocked.Increment(ref turnsRunning);
        try
        {
            // Once more at most, in a new session, when Hermes couldn't continue this one (HermesBackend.Restart): a
            // retry never asks for another.
            var retrying = false;
            while (await OneTurnAsync(profile, chatId, address, key, sessionId, outgoing, turn, images, accepted, generation, retrying).ConfigureAwait(false) is { } next)
            {
                (sessionId, turn) = next;
                retrying = true;
            }
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            log($"hermes turn failed error={failure.GetType().Name}");
            // Whatever broke may have come after Hermes took the turn: uncertain, never a refusal.
            accepted.TrySetResult(null);
            try { await EndTurnAsync(profile, outgoing.Id, turn, null, HermesTurn.Uncertain).ConfigureAwait(false); } catch (Exception) { }
        }
        finally
        {
            Interlocked.Decrement(ref turnsRunning);
            Typing(chatId, null, stopped: true);
        }
    }

    // One run for the turn. Returns the session and what to carry when the turn is to be sent once more in a new
    // session, else null.
    private async Task<(string SessionId, TurnReports Turn)?> OneTurnAsync(string profile, string chatId, Uri address, string key, string sessionId,
        HermesStoredMessage outgoing, TurnReports turn, IReadOnlyList<string> images, TaskCompletionSource<Exception?> accepted, int generation, bool retrying)
    {
        var started = clock.GetTimestamp();
        var run = new HermesRunState(null, NewMessageId(profile), Through: turn.Through, Handoff: turn.Handoff is not null, Retry: retrying, Session: sessionId);
        try
        {
            // Saved before Hermes is asked: a server that stops from here on finds the message at its next start and
            // says how it stands.
            await EditAsync(profile, outgoing.Id, m => m with { Run = run }).ConfigureAwait(false);
            string runId;
            try { runId = await StartAsync(address, profile, key, sessionId, turn.Prompt, images, outgoing.Kind).ConfigureAwait(false); }
            catch (HermesException failure)
            {
                Saw(profile, failure.Failure, generation: generation);
                var unknown = failure.Failure == HermesFailure.Unknown;
                log(unknown ? $"hermes send outcome=unknown kind={outgoing.Kind} profile={Tag(profile)} code={failure.Code}"
                    : $"hermes send outcome=refused kind={outgoing.Kind} profile={Tag(profile)} failure={failure.Failure} code={failure.Code}");
                // A refusal the send hasn't answered yet goes back to it (SendAsync takes the message out); an unknown
                // outcome is never a refusal.
                var answered = !accepted.TrySetResult(unknown ? null : failure) || unknown;
                // Refused for certain: an end that couldn't be saved is tried once more as the refusal it is, never
                // ended again as uncertain (TurnAsync's catch), which would say a message the send had just taken back
                // may have reached Hermes. Still unsaved, the thread stays as it was saved, and a start reads its
                // unstarted run as it reads any.
                var outcome = HermesTurn.Refused(failure.Failure, answered);
                for (var tries = 1; ; tries++)
                {
                    try
                    {
                        await EndTurnAsync(profile, outgoing.Id, turn, null, outcome).ConfigureAwait(false);
                        break;
                    }
                    catch (Exception unsaved) when (!unknown)
                    {
                        log($"hermes turn end_unsaved outcome=refused tries={tries} error={unsaved.GetType().Name}");
                        if (tries == 2) break;
                    }
                }
                return null;
            }
            Saw(profile, null, generation: generation);
            run = run with { Id = runId };
            following[runId] = 0;
            try
            {
                // Kept from the start (SendAsync); accepted now, and told to clients with its run's id saved
                // (HermesThreadCommit).
                await EditAsync(profile, outgoing.Id, m => m with { Run = run }).ConfigureAwait(false);
                accepted.TrySetResult(null);
                return await FollowAsync(new(profile, chatId, outgoing.Id, sessionId, run, turn, generation, started, outgoing.At), resumed: false, []).ConfigureAwait(false);
            }
            finally { following.TryRemove(runId, out _); }
        }
        finally { await SettledAsync(profile, turn).ConfigureAwait(false); }
    }

    // POST /v1/runs, bounded. A start whose answer was lost is asked once more with the same key when Hermes keeps keys
    // across its restarts: the repeat then answers the run the first one made, or makes it if none was. Without that, a
    // repeat could run the turn twice.
    private async Task<string> StartAsync(Uri address, string profile, string key, string sessionId, string? prompt, IReadOnlyList<string> images, string kind)
    {
        var idempotency = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        async Task<string> Once()
        {
            using var bounded = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            bounded.CancelAfter(StartTimeout);
            try { return await client.StartRunAsync(address, profile, key, sessionId, prompt, images, idempotency, bounded.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new HermesException(HermesFailure.Unknown, "timeout"); }
        }
        try { return await Once().ConfigureAwait(false); }
        catch (HermesException lost) when (lost.Failure == HermesFailure.Unknown)
        {
            using var asking = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            asking.CancelAfter(ProbeTimeout);
            if (!await client.DurableKeysAsync(address, profile, key, asking.Token).ConfigureAwait(false)) throw;
            log($"hermes send asked_again kind={kind} profile={Tag(profile)} code={lost.Code}");
            await Task.Delay(FollowSteps[0], clock, stop.Token).ConfigureAwait(false);
            // Only a run id settles it. A refusal of the repeat (a key changed meanwhile, Hermes down now) says nothing
            // of the first start, which Hermes may be running: still uncertain, never a refusal that takes the message
            // back.
            try { return await Once().ConfigureAwait(false); }
            catch (HermesException again) when (again.Failure != HermesFailure.Unknown)
            {
                log($"hermes send asked_again_refused kind={kind} profile={Tag(profile)} failure={again.Failure} code={again.Code}");
                throw lost;
            }
        }
    }

    /// <summary>A run followed: whose it is, the session it was sent in, what it carried, and when its message was
    /// written (FollowFor counts from there).</summary>
    private sealed record Follow(string Profile, string ChatId, string OutgoingId, string SessionId, HermesRunState Run, TurnReports Turn, int Generation,
        long Started, DateTimeOffset Asked);

    // Follows a run to its end and applies it: its events while Hermes keeps them, from the cursor; otherwise its
    // status on FollowSteps. `resumed`: this side restarted since the run began, so its words are not all here and the
    // reply shows whole at the end. `rehold`: the requests it held, held again. Returns the new session and what to
    // carry there when the turn is to be sent once more (HermesBackend.Restart), else null.
    private async Task<(string SessionId, TurnReports Turn)?> FollowAsync(Follow run, bool resumed, IReadOnlyList<Held> rehold)
    {
        var (profile, chatId, runId) = (run.Profile, run.ChatId, run.Run.Id!);
        var replyId = run.Run.ReplyId;
        // Followed again, the reply goes on from what showed, and only its end fills it in.
        HermesStoredMessage? reply = null;
        if (resumed) reply = await threads.HoldAsync(book => book.Thread(profile).Messages.FirstOrDefault(m => m.Id == replyId)).ConfigureAwait(false);
        var fold = new HermesTurn(carried: run.Turn.Through is not null || run.Turn.Handoff is not null, run.Run.Retry, resumed ? reply?.Text ?? "" : null);
        var shownAt = 0L;
        var approvals = new List<Held>(rehold);
        var cursor = run.Run.Seq;
        var (gone, ended, left, step) = (false, false, false, 0);
        var deadline = run.Asked + FollowFor;
        Typing(chatId, approvals.Count > 0 ? WaitingStatus : null, stopped: false);
        // What Hermes holds now: held here too, and what it has dropped let go. Asked on every look at the status, and
        // before the events when they may have passed a request by: followed again after a restart, or after a gap in
        // them.
        async Task HeldNowAsync(HermesRunStatus open)
        {
            foreach (var request in open.Pending)
                if (await HoldAsync(profile, chatId, request).ConfigureAwait(false) is { } entry && !approvals.Contains(entry)) approvals.Add(entry);
            foreach (var entry in approvals.Where(a => a.Request.RunId == runId && !open.Pending.Any(p => p.RequestId == a.Request.RequestId)).ToArray())
                await LetGoAsync(entry).ConfigureAwait(false);
        }
        async Task LookAgainAsync(Uri address, string key)
        {
            if ((await StatusAsync(address, profile, key, runId).ConfigureAwait(false)).Run is { Ended: false, Status: not "unknown" } open) await HeldNowAsync(open).ConfigureAwait(false);
        }
        try
        {
            if (resumed && Current(profile) is { } first) await LookAgainAsync(first.Address, first.Key).ConfigureAwait(false);
            while (!ended)
            {
                // Removed or unconfigured meanwhile: nothing to follow it with. Left as it stands, its requests too; a
                // profile added back follows it again.
                if (Current(profile) is not { } now) { log($"hermes run left profile={Tag(profile)}"); left = true; return null; }
                var progressed = false;
                if (!gone)
                {
                    // Keepalives hold a stream open: the follow's own deadline ends it too.
                    using var bounded = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    bounded.CancelAfter(deadline - clock.GetUtcNow() is { Ticks: > 0 } remaining ? remaining : TimeSpan.Zero);
                    try
                    {
                        await foreach (var piece in client.RunEventsAsync(now.Address, profile, now.Key, runId, cursor, EventsIdle, bounded.Token).ConfigureAwait(false))
                        {
                            progressed = true;
                            if (piece.Seq > cursor) cursor = piece.Seq;
                            switch (piece)
                            {
                                case HermesEventsGone: gone = true; break;
                                case HermesEventsGap:
                                    fold.Quiet();
                                    await LookAgainAsync(now.Address, now.Key).ConfigureAwait(false);
                                    break;
                                case HermesApprovalSettled settled:
                                    foreach (var entry in approvals.Where(a => a.Request.RequestId == settled.RequestId).ToArray()) await LetGoAsync(entry).ConfigureAwait(false);
                                    break;
                                default:
                                {
                                    var taken = fold.Take(piece);
                                    if (taken.Took) await AnsweredAsync(profile, run.Turn).ConfigureAwait(false);
                                    switch (taken.Action)
                                    {
                                        case TurnAction.Progress:
                                            // Hermes's tool line never replaces the wait for an answer: the tool it
                                            // names is the one waiting.
                                            if (!approvals.Any(a => held.ContainsKey(a.MessageId))) Typing(chatId, taken.Text, stopped: false);
                                            break;
                                        case TurnAction.Approval:
                                            if (taken.Text is { } before && reply is not null)
                                            {
                                                // What comes after the request is a reply of its own, under its own id:
                                                // moved in the same save that closes this one.
                                                replyId = NewMessageId(profile);
                                                var (next, closing) = (replyId, reply.Id);
                                                await threads.ChangeAsync(profile, thread => Edited(Edited(thread, run.OutgoingId, m => m.Run?.Id == runId ? m with { Run = m.Run with { ReplyId = next } } : m) ?? thread,
                                                    closing, m => m with { Text = before, State = HermesMessageState.Done })).ConfigureAwait(false);
                                                reply = null;
                                            }
                                            // The request is saved before the cursor passes it, so a stop between the
                                            // two reads it again (and shows it once).
                                            if (await HoldAsync(profile, chatId, (HermesApprovalRequest)piece).ConfigureAwait(false) is { } entry && !approvals.Contains(entry)) approvals.Add(entry);
                                            await EditAsync(profile, run.OutgoingId, m => m.Run?.Id == runId ? m with { Run = m.Run with { Seq = cursor } } : m).ConfigureAwait(false);
                                            break;
                                        case TurnAction.ReplyStarted or TurnAction.ReplyGrew:
                                            var at = clock.GetTimestamp();
                                            if (taken.Action == TurnAction.ReplyStarted || clock.GetElapsedTime(shownAt, at) >= FillEvery)
                                            {
                                                reply = reply is null ? new(replyId, clock.GetUtcNow(), false, fold.ReplySoFar, State: HermesMessageState.Streaming) : reply with { Text = fold.ReplySoFar };
                                                // Shown, not saved: the words and the cursor go with whatever save
                                                // comes next.
                                                await threads.FillAsync(profile, run.OutgoingId, runId, cursor, reply).ConfigureAwait(false);
                                                shownAt = at;
                                            }
                                            Typing(chatId, null, stopped: true);
                                            break;
                                    }
                                    if (piece is HermesFinished) ended = true;
                                    break;
                                }
                            }
                        }
                    }
                    // A refusal to read its events (the key changed, Hermes at its limit): its status says the rest.
                    catch (HermesException failure) { log($"hermes run events_refused profile={Tag(profile)} failure={failure.Failure} code={failure.Code}"); }
                    // The deadline ended the stream: the status below says how the run stands, and the deadline then
                    // that it is lost.
                    catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
                    await threads.FillAsync(profile, run.OutgoingId, runId, cursor, null).ConfigureAwait(false);
                }
                if (ended) break;
                // The events ended before the run did: its status says how it stands.
                var status = await StatusAsync(now.Address, profile, now.Key, runId).ConfigureAwait(false);
                if (status is (true, null)) { fold.Take(new HermesFinished("lost")); break; }
                if (status.Run is { Ended: true } done)
                {
                    // A status says less than the run's own end: a failure's provider status isn't in it (so no session
                    // restart), and its output is Hermes's failure text for a hard failure or the words so far for one
                    // that ended early. Shown either way, under the couldn't-finish line.
                    fold.Take(new HermesFinished(done.Status switch { "completed" => "stop", "cancelled" => "cancelled", _ => "error" }, Output: done.Output, Session: done.Session));
                    break;
                }
                if (status.Run is { Status: "unknown" } unknown && await ResolveAsync(now.Address, profile, now.Key, runId, unknown).ConfigureAwait(false))
                {
                    fold.Take(new HermesFinished("restarted"));
                    break;
                }
                if (status.Run is { } open) await HeldNowAsync(open).ConfigureAwait(false);
                if (clock.GetUtcNow() >= deadline) { fold.Take(new HermesFinished("lost")); break; }
                if (progressed) step = 0;
                await Task.Delay(FollowSteps[Math.Min(step++, FollowSteps.Count - 1)], clock, stop.Token).ConfigureAwait(false);
                // Said again on each wait, which is never longer than the two minutes a client keeps the line.
                Typing(chatId, approvals.Any(a => held.ContainsKey(a.MessageId)) ? WaitingStatus : null, stopped: false);
            }
        }
        finally
        {
            // Leaving with the server, or with the profile, a request stays as it is, to be held again when the run is
            // followed again.
            if (stop.IsCancellationRequested || left) Release(approvals);
            else await TurnEndedAsync(approvals).ConfigureAwait(false);
        }
        var sessionId = run.SessionId;
        if (fold.Session is { } ranIn && ranIn != sessionId)
        {
            await MovedAsync(profile, sessionId, ranIn).ConfigureAwait(false);
            sessionId = ranIn;
        }
        var (kind, text, stopAsked) = await OutgoingAsync(profile, run.OutgoingId).ConfigureAwait(false);
        var moved = null as (string SessionId, TurnReports Turn)?;
        // Whether the turn ran a tool, or may have: the run says so when Hermes sends tool progress, and Hermes's own
        // record of the session says so either way. The record reads the session's latest turn, which is this one only
        // while no other run of the thread is open: a turn queued behind it may already have started there, and then
        // the record can't say.
        if (fold.Faulted && Current(profile) is { } last)
        {
            var alone = !await OtherRunOpenAsync(profile, runId).ConfigureAwait(false);
            var plan = fold.Restart(fold.AsksRecord && alone ? await client.LatestTurnRanToolsAsync(last.Address, profile, last.Key, sessionId, stop.Token).ConfigureAwait(false) : null);
            if (plan is { } restart)
                moved = await RestartAsync(profile, sessionId, run.OutgoingId, kind, text, fold.ProviderStatus!.Value, run.Generation, restart.Marked, restart.Retry).ConfigureAwait(false);
        }
        var outcome = fold.End(restarted: moved is not null, stopAsked);
        // Logged once the turn's end is saved.
        await EndTurnAsync(profile, run.OutgoingId, run.Turn, replyId, outcome).ConfigureAwait(false);
        log($"hermes reply outcome={fold.Finish} kind={kind} profile={Tag(profile)} chars={fold.Chars} ms={(long)clock.GetElapsedTime(run.Started).TotalMilliseconds}"
            + (resumed ? " resumed=1" : "") + (fold.Error is null ? "" : $" code={fold.Error}") + (fold.ProviderStatus is { } s ? $" status={s.ToString(CultureInfo.InvariantCulture)}" : ""));
        stopsTaken.TryRemove(runId, out _);
        return outcome.Retry ? moved : null;
    }

    // The run's status, bounded: (true, null) when Hermes answered that it has no such run, (false, null) when it
    // couldn't say.
    private async Task<(bool Answered, HermesRunStatus? Run)> StatusAsync(Uri address, string profile, string key, string runId)
    {
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        bounded.CancelAfter(ProbeTimeout);
        try { return (true, await client.RunStatusAsync(address, profile, key, runId, bounded.Token).ConfigureAwait(false)); }
        catch (HermesException failure) { log($"hermes run status_failed profile={Tag(profile)} failure={failure.Failure} code={failure.Code}"); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { log($"hermes run status_failed profile={Tag(profile)} failure=Unknown code=timeout"); }
        return (false, null);
    }

    // A run Hermes lost in a crash, closed so the session goes on. True once Hermes closed it; false to ask again on
    // the next step.
    private async Task<bool> ResolveAsync(Uri address, string profile, string key, string runId, HermesRunStatus unknown)
    {
        if (unknown.AdmissionId is not { } admission || unknown.Generation is not { } generation) return false;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        bounded.CancelAfter(ProbeTimeout);
        try
        {
            await client.ResolveUnknownAsync(address, profile, key, runId, admission, generation, bounded.Token).ConfigureAwait(false);
            log($"hermes run unknown_resolved profile={Tag(profile)}");
            return true;
        }
        catch (HermesException failure) { log($"hermes run unknown_unresolved profile={Tag(profile)} failure={failure.Failure} code={failure.Code}"); }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { log($"hermes run unknown_unresolved profile={Tag(profile)} failure=Unknown code=timeout"); }
        return false;
    }

    private Task<bool> OtherRunOpenAsync(string profile, string runId) =>
        threads.HoldAsync(book => book.Thread(profile).Messages.Any(m => m.Run is { } other && other.Id != runId));

    // A run not followed here any more while Hermes may still hold its requests: they leave memory unsettled, saved
    // pending, to be held again.
    private void Release(IEnumerable<Held> entries)
    {
        foreach (var entry in entries)
            if (held.TryRemove(entry.MessageId, out var removed)) removed.Done.Cancel();
    }

    private Task<(string Kind, string? Text, bool StopAsked)> OutgoingAsync(string profile, string outgoingId) =>
        threads.HoldAsync(book =>
        {
            var message = book.Thread(profile).Messages.FirstOrDefault(m => m.Id == outgoingId);
            // The words as first sent, the files' line included, for a turn sent again in a new session.
            return (message?.Kind ?? "message", message is null ? null : TurnText(message.Text, message.Files ?? []), message?.Run?.StopAsked == true);
        });

    // Under the gate, a thread as read from its file: reports sequenced, every run still open listed to be followed
    // again, a message whose start never answered said as uncertain, and a request whose run has settled closed.
    // `changed`: the messages it settles.
    private HermesThread Opened(HermesThread thread, List<string> changed, List<(string Profile, string MessageId)> resumes)
    {
        thread = Sequenced(thread);
        var open = thread.Messages.Where(m => m.Run?.Id is not null).Select(m => m.Run!.Id!).ToHashSet(StringComparer.Ordinal);
        if (open.Count == 0 && !thread.Messages.Any(m => m.Run is not null || m.Approval?.Pending == true)) return thread;
        var messages = new List<HermesStoredMessage>(thread.Messages.Count + 1);
        var lost = false;
        var settled = changed.Count;
        foreach (var m in thread.Messages)
        {
            if (m.Run is { Id: null })
            {
                // The server stopped between saving the message and Hermes's answer to its start: it may or may not
                // have reached Hermes.
                messages.Add(m with { Run = null, State = HermesMessageState.Unknown });
                changed.Add(m.Id);
                lost = true;
            }
            else if (m.Run is { Id: { } runId })
            {
                messages.Add(m);
                if (!following.ContainsKey(runId)) resumes.Add((thread.Profile, m.Id));
            }
            else if (m.Approval is { Pending: true } approval && !(m.Hold is { } hold && open.Contains(hold.RunId)))
            {
                // Its run has settled: Hermes waits for nothing in it.
                messages.Add(m with { Approval = approval with { State = AgentApprovalStates.Closed } });
                changed.Add(m.Id);
            }
            else messages.Add(m);
        }
        if (lost)
        {
            var note = new HermesStoredMessage(NewMessageId(thread.Profile), clock.GetUtcNow(), false, HermesTurn.Sentence(HermesFailure.Unknown), Kind: "note", State: HermesMessageState.Done);
            messages.Add(note);
            changed.Add(note.Id);
        }
        // The thread itself when nothing was settled (only runs to follow): nothing to save as it opens.
        return changed.Count == settled ? thread : thread with { Messages = messages };
    }

    private void Resume(List<(string Profile, string MessageId)> resumes)
    {
        foreach (var (profile, messageId) in resumes) _ = Task.Run(() => ResumeAsync(profile, messageId));
    }

    // A run still open when this side last stopped, followed again from its cursor with nothing sent; the requests it
    // held held again.
    private async Task ResumeAsync(string profile, string outgoingId)
    {
        var chatId = HermesIds.Chat(profile);
        string? runId = null;
        TurnReports turn = new(null, null);
        Interlocked.Increment(ref turnsRunning);
        try
        {
            var rehold = new List<Held>();
            var picked = await threads.HoldAsync(book =>
            {
                var thread = book.Thread(profile);
                if (thread.Messages.FirstOrDefault(m => m.Id == outgoingId) is not { Run.Id: { } id } found || !following.TryAdd(id, 0)) return null;
                runId = id;
                turn = new(found.Run.Through, null, found.Run.Handoff ? thread.Handoff : null);
                // The handoff it carried is out with it: a turn sent meanwhile goes without one, as it would have
                // before the restart.
                if (turn.Handoff is { } handoff) handoffsSent[profile] = handoff;
                foreach (var m in thread.Messages)
                    if (m is { Approval.Pending: true, Hold: { } hold } && hold.RunId == id && !held.ContainsKey(m.Id)) rehold.Add(Track(profile, chatId, m));
                return ((HermesStoredMessage Outgoing, string SessionId)?)(found, found.Run.Session ?? thread.SessionId);
            }, stop.Token).ConfigureAwait(false);
            if (picked is not { } chosen) return;
            var (outgoing, sessionId) = chosen;
            log($"hermes run resumed kind={outgoing.Kind} profile={Tag(profile)} approvals={rehold.Count}");
            var generation = Volatile.Read(ref this.generation);
            var next = await FollowAsync(new(profile, chatId, outgoingId, sessionId, outgoing.Run!, turn, generation, clock.GetTimestamp(), outgoing.At), resumed: true, rehold)
                .ConfigureAwait(false);
            following.TryRemove(runId!, out _);
            runId = null;
            await SettledAsync(profile, turn).ConfigureAwait(false);
            if (next is null || Current(profile) is not { } now) return;
            // Hermes couldn't continue the session and the turn certainly ran no tool: sent once more in the new one,
            // as a turn followed from its start is.
            var images = await ImagesAsync(outgoing).ConfigureAwait(false);
            var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            done.TrySetResult(null);
            var (retrySession, retryTurn) = next.Value;
            while (await OneTurnAsync(profile, chatId, now.Address, now.Key, retrySession, outgoing, retryTurn, images, done, generation, retrying: true).ConfigureAwait(false) is { } again)
                (retrySession, retryTurn) = again;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception failure)
        {
            log($"hermes run resume_failed error={failure.GetType().Name}");
            try { await EndTurnAsync(profile, outgoingId, turn, null, HermesTurn.Uncertain).ConfigureAwait(false); } catch (Exception) { }
        }
        finally
        {
            if (runId is not null) following.TryRemove(runId, out _);
            Interlocked.Decrement(ref turnsRunning);
            Typing(chatId, null, stopped: true);
        }
    }

    // The pictures a message was sent with, as data URLs again, from what the store kept of them.
    private async Task<IReadOnlyList<string>> ImagesAsync(HermesStoredMessage message)
    {
        var urls = new List<string>();
        foreach (var file in message.Files ?? [])
            if (AttachmentKind(file) == "img" && await threads.ReadFileAsync(file.Id).ConfigureAwait(false) is { } bytes)
                urls.Add($"data:{file.MimeType};base64,{Convert.ToBase64String(bytes)}");
        return urls;
    }

    // ---- the replies Hermes is working on, and Stop (the server's page) ----

    public async Task<IReadOnlyList<HermesReplyState>> RepliesAsync(CancellationToken cancellationToken = default)
    {
        await LoadAsync().ConfigureAwait(false);
        return await threads.HoldAsync<IReadOnlyList<HermesReplyState>>(book => [.. settings.Profiles.SelectMany(p => (book.Find(p.Name)?.Messages ?? [])
            .Where(m => m.Run?.Id is not null).Select(m => new HermesReplyState(p.Name, m.Run!.Id!, m.At, m.Run.StopAsked)))], cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> StopReplyAsync(string profile, string runId, CancellationToken cancellationToken = default)
    {
        if (!HermesClient.ValidProfile(profile)) return false;
        await LoadAsync().ConfigureAwait(false);
        string? messageId = null;
        await threads.ChangeAsync(profile, thread =>
        {
            if (!Has(profile) || thread.Messages.FirstOrDefault(m => m.Run?.Id == runId) is not { } message) return null;
            messageId = message.Id;
            return Edited(thread, message.Id, m => m with { Run = m.Run! with { StopAsked = true } });
        }, cancellationToken).ConfigureAwait(false);
        if (messageId is null || Current(profile) is not { } now) return false;
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);
        bounded.CancelAfter(AnswerTimeout);
        try
        {
            await client.StopRunAsync(now.Address, profile, now.Key, runId, bounded.Token).ConfigureAwait(false);
            stopsTaken[runId] = 0;
            log($"hermes run stop_asked profile={Tag(profile)}");
            return true;
        }
        // Hermes has it as lost or ended (409): the run's own end says which, as the run is followed. One that may have
        // reached Hermes (a broken connection, no answer in time) is taken as asked.
        catch (Exception failure) when (failure is HermesException { Failure: HermesFailure.Conflict or HermesFailure.Unknown }
            or OperationCanceledException && !stop.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            stopsTaken[runId] = 0;
            log($"hermes run stop_asked profile={Tag(profile)} code={(failure is HermesException said ? said.Code : "timeout")}");
            return true;
        }
        catch (HermesException failure)
        {
            log($"hermes run stop_failed profile={Tag(profile)} code={failure.Code}");
            // Refused for certain; another Stop of the same run that Hermes took keeps it stopping.
            if (!stopsTaken.ContainsKey(runId))
                await EditAsync(profile, messageId, m => m.Run is { } r && r.Id == runId ? m with { Run = r with { StopAsked = false } } : m).ConfigureAwait(false);
            throw new ArgumentException(failure is { Failure: HermesFailure.KeyRejected }
                ? "Hermes rejected this profile's API key. Change it in Settings." : "Hermes isn't reachable. Try again.");
        }
    }
}
