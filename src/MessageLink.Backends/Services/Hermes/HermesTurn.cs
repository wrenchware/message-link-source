using System.Text;

namespace MessageLink.App.Services.Hermes;

/// <summary>
/// One Hermes turn's stream folded into what the thread does: pure, no I/O, so every way a turn can end is a row of a table test (HermesTurnChecks).
/// <see cref="Take"/> says, piece by piece, what to show now; <see cref="Restart"/> asks, when the end blames the session, whether to move it and send again;
/// <see cref="End"/> gives the reply's last words and state, the prompt's state and the line the thread says. The backend only applies them.
/// </summary>
/// <remarks>
/// The reports and the handoff a turn carried count as answered (<see cref="TurnStep.Took"/>, <see cref="TurnOutcome.Took"/>) on the stream's first
/// evidence that Hermes took it: more than one piece of text, tool progress, an approval request or a finished reply. The send's own answer is no evidence:
/// it comes after AcceptWait whether Hermes confirmed or not. A lone first piece of text waits for the end, since a Hermes without the failure line writes
/// its failure message that way. A refusal, a failure before any evidence or an uncertain end answers nothing, so the next message carries them again.
/// </remarks>
internal sealed class HermesTurn(bool carried, bool retrying)
{
    private readonly StringBuilder words = new(), failureText = new();
    private bool carried = carried, replyOpen, acted, failing;
    private int deltas, approvals;
    // Null until Restart is asked: then whether the turn ran a tool, or may have.
    private bool? ran;
    private bool ended;

    /// <summary>How the stream ended, for the log: "stop", "length", "cancelled", "error", or "interrupted" when it was cut off with no end.</summary>
    public string Finish { get; private set; } = "interrupted";
    public string? Error { get; private set; }
    public int? ProviderStatus { get; private set; }
    /// <summary>The reply's characters across every part of it, for the log.</summary>
    public int Chars { get; private set; }

    /// <summary>The open reply as it stands, to show while it fills in. Built only when asked: a long reply comes in many small pieces, and the backend
    /// shows it at most every FillEvery.</summary>
    public string ReplySoFar => words.ToString().TrimStart();

    /// <summary>The end blames the session's own history (<see cref="SessionFault"/>): <see cref="Restart"/> decides what happens to it.</summary>
    public bool Faulted => SessionFault(Finish, ProviderStatus);

    /// <summary>Whether only Hermes's own record of the session can say if the turn ran a tool: the end blames the session and the stream showed none.</summary>
    public bool AsksRecord => Faulted && !acted && approvals == 0;

    /// <summary>
    /// A provider status that says the session's own history is what fails: the provider refused the request as sent (400), as too large (413) or as
    /// unprocessable (422). Keys, limits and outages (401, 403, 429, 5xx) are not the session's fault, and a new one would fail the same.
    /// </summary>
    internal static bool SessionFault(string finish, int? status) => finish == "error" && status is 400 or 413 or 422;

    public TurnStep Take(HermesStreamEvent piece)
    {
        if (ended) throw new InvalidOperationException("The turn has ended.");
        switch (piece)
        {
            case HermesProgress progress:
                // Hermes showed it ran a tool: the turn may have changed something, so it is never sent again by itself.
                acted = true;
                return new(Took(), TurnAction.Progress, progress.Status.Length > 0 ? progress.Status : null);
            case HermesApprovalRequest:
            {
                approvals++;
                var took = Took();
                // What Hermes said before it asked stays above the request, whole; what it says after (the command's outcome) starts a reply below it.
                string? closed = null;
                if (replyOpen)
                {
                    closed = words.ToString().Trim();
                    Chars += words.Length;
                    words.Clear();
                    replyOpen = false;
                }
                return new(took, TurnAction.Approval, closed);
            }
            case HermesTurnFailing:
                // After Hermes said the turn failed, text is its own failure message: held, and shown at the end only if the session stays.
                failing = true;
                return default;
            case HermesDelta delta when failing:
                failureText.Append(delta.Text);
                return default;
            case HermesDelta delta:
            {
                var took = ++deltas > 1 && Took();
                words.Append(delta.Text);
                var opened = !replyOpen;
                replyOpen = true;
                return new(took, opened ? TurnAction.ReplyStarted : TurnAction.ReplyGrew);
            }
            case HermesFinished end:
                (Finish, Error, ProviderStatus) = (end.Reason, end.Error, end.ProviderStatus);
                return default;
            default:
                return default;
        }
    }

    /// <summary>
    /// After the stream, when it <see cref="Faulted"/>: <paramref name="recordRanTools"/> is Hermes's own record of the session when <see cref="AsksRecord"/>
    /// (null when it couldn't say). The thread moves to a new session; the turn is sent there once more only when it certainly ran no tool and is not
    /// already the retry. Null when the end doesn't blame the session.
    /// </summary>
    public TurnRestart? Restart(bool? recordRanTools)
    {
        if (!Faulted) return null;
        // Without a certain no, the turn counts as having run a tool.
        ran = !AsksRecord || recordRanTools != false;
        return new(Marked: !retrying, Retry: ran == false && !retrying);
    }

    /// <summary>
    /// The turn's outcome. <paramref name="restarted"/>: the thread did move to a new session (the backend's restart can find the turn no longer speaks for
    /// the thread, and then nothing moved).
    /// </summary>
    public TurnOutcome End(bool restarted)
    {
        if (ended) throw new InvalidOperationException("The turn has ended.");
        if (restarted && ran is null) throw new InvalidOperationException("Restart was not asked.");
        ended = true;
        // A turn whose end doesn't blame the session ran, as far as anything here goes.
        var ranTools = ran ?? true;
        var drop = false;
        // Hermes's failure message shows when the session stays; when it restarts, the thread's own lines say what happened instead.
        if (!restarted) words.Append(failureText);
        else if (!failing && !ranTools && replyOpen && deltas == 1)
        {
            // Without the failure line (an older Hermes), the failure message streamed as a reply: it goes, as the restart replaces it.
            drop = true;
            replyOpen = false;
            words.Clear();
        }
        Chars += words.Length;
        // A reply that reached the model's output limit ("length") was taken but is not whole: kept, and the thread says it was cut off. A turn that ran
        // a tool was taken too, however it ended.
        var complete = Finish == "stop";
        var took = (Finish is "stop" or "length" || (restarted ? ranTools : deltas > 0)) && Took();
        var reply = replyOpen || words.Length > 0
            ? new TurnReply(words.ToString().Trim(), complete ? HermesMessageState.Done : HermesMessageState.Interrupted)
            : null;
        var outcome = new TurnOutcome(drop, took, reply, null, null, Retry: false);
        if (restarted)
            return !ranTools && !retrying ? outcome with { Retry = true }
                // Hermes took it and may have done part of it: the message stays sent, and the owner decides whether to send it again.
                : ranTools ? outcome with { Note = HermesBackend.SendAgain }
                // The same refusal in a new session, before any tool: the message itself is what Hermes can't take. It stays, marked not sent.
                : outcome with { Prompt = HermesMessageState.Failed, Note = HermesBackend.NotAnswered };
        var conflict = Finish == "error" && Error == "admission_conflict";
        return outcome with
        {
            // Hermes said in the stream that it did not take this turn: the prompt is marked not sent, as a refusal before the stream would be.
            Prompt = conflict ? HermesMessageState.Failed : null,
            Note = complete ? null : Finish switch
            {
                "cancelled" => "Hermes stopped this reply.",
                "length" => "Hermes's reply was cut off at the model's length limit.",
                "error" when conflict => "Hermes was busy with another message in this conversation. Send it again.",
                "error" => "Hermes couldn't finish its reply.",
                _ => reply is null ? "Hermes stopped answering before it replied." : "Hermes stopped before finishing its reply.",
            },
        };
    }

    /// <summary>
    /// Hermes refused the turn before any stream. <paramref name="answered"/>: the send had already answered (after AcceptWait), so the prompt stays in
    /// the thread, marked not sent; before that the composer keeps it, the thread is told why and the backend takes the prompt out. An unknown outcome
    /// (the request may have reached Hermes, and a turn can run tools) is <see cref="Uncertain"/>: never sent again by itself.
    /// </summary>
    public static TurnOutcome Refused(HermesFailure failure, bool answered) =>
        failure == HermesFailure.Unknown ? Uncertain
        : answered ? new(false, false, null, HermesMessageState.Failed, Sentence(failure) + " Your message wasn't delivered.", false)
        : new(false, false, null, null, Sentence(failure), false);

    /// <summary>Whatever broke may have come after Hermes took the turn: the prompt stays, said as uncertain, and is never sent again.</summary>
    public static TurnOutcome Uncertain { get; } = new(false, false, null, HermesMessageState.Unknown, Sentence(HermesFailure.Unknown), false);

    internal static string Sentence(HermesFailure failure) => failure switch
    {
        HermesFailure.KeyRejected => "Hermes rejected this profile's API key. Change it in Settings.",
        HermesFailure.NoProfile => "Hermes doesn't have this profile at its address. Check it in Settings.",
        HermesFailure.Busy => "Hermes is busy. Try again in a moment.",
        HermesFailure.Conflict => "Hermes is still working on another message in this conversation. Try again when it has replied.",
        HermesFailure.Refused => "Hermes couldn't accept that message.",
        HermesFailure.ServerError => "Hermes ran into a problem. Try again later.",
        HermesFailure.Unknown => "Hermes stopped answering. Your message may not have reached it.",
        _ => "Hermes isn't reachable.",
    };

    // The first evidence that Hermes took the turn answers what it carried, once.
    private bool Took()
    {
        if (!carried) return false;
        carried = false;
        return true;
    }
}

/// <summary>What one piece of the stream asks for now. <see cref="Took"/>: answer what the turn carried first.</summary>
internal readonly record struct TurnStep(bool Took, TurnAction Action, string? Text = null);

internal enum TurnAction
{
    None,
    /// <summary>Tool progress; Text is Hermes's tool line, or null.</summary>
    Progress,
    /// <summary>An approval request to hold; Text is the reply before it, closed whole as done, or null when no reply was open.</summary>
    Approval,
    /// <summary>The first text of a reply; read <see cref="HermesTurn.ReplySoFar"/> to show it.</summary>
    ReplyStarted,
    /// <summary>More text of the open reply; read <see cref="HermesTurn.ReplySoFar"/> when it is shown again.</summary>
    ReplyGrew,
}

/// <summary>The thread moves to a new session; <see cref="Marked"/>: with the restarted line (a retry's own failure moves without a second one).</summary>
internal readonly record struct TurnRestart(bool Marked, bool Retry);

/// <summary>The reply's last words and state, saved and told as new.</summary>
internal sealed record TurnReply(string Text, HermesMessageState State);

/// <summary>
/// How a turn ends, applied in this order: <see cref="DropReply"/> takes out the reply that streamed (an older Hermes's failure message), <see cref="Took"/>
/// answers what the turn carried, <see cref="Reply"/> is saved, <see cref="Prompt"/> (null: unchanged) is the owner's message's new state, then
/// <see cref="Note"/> is said. <see cref="Retry"/>: the turn goes once more, in the new session, and nothing else is said.
/// </summary>
internal sealed record TurnOutcome(bool DropReply, bool Took, TurnReply? Reply, HermesMessageState? Prompt, string? Note, bool Retry);
