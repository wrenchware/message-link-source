using System.Text;

namespace MessageLink.App.Services.Hermes;

/// <summary>
/// One Hermes turn's run folded into what the thread does: pure, no I/O, so every way a turn can end is a row of a
/// table test (HermesTurnChecks). <see cref="Take"/> says, piece by piece, what to show now; <see cref="Restart"/>
/// asks, when the end blames the session, whether to move it and send again; <see cref="End"/> gives the reply's last
/// words and state, the prompt's state and the line the thread says. The backend only applies them.
/// </summary>
/// <remarks>
/// The reports and the handoff a turn carried count as answered (<see cref="TurnStep.Took"/>,
/// <see cref="TurnOutcome.Took"/>) on the run's first evidence that Hermes took it: its text, tool progress, an
/// approval request or a finished reply. A refusal, a failure before any evidence or an uncertain end answers nothing,
/// so the next message carries them again.
/// </remarks>
/// <param name="soFar">A run followed again after this side restarted: the reply as it showed then (empty when none
/// had), or null for a run followed from its start. Such a run is <see cref="Quiet"/> from the start, since the words
/// it streamed meanwhile are not all here.</param>
internal sealed class HermesTurn(bool carried, bool retrying, string? soFar = null)
{
    private readonly StringBuilder words = new(soFar ?? "");
    private bool carried = carried, replyOpen = !string.IsNullOrEmpty(soFar), acted, quiet = soFar is not null;
    private int deltas, approvals;
    // Null until Restart is asked: then whether the turn ran a tool, or may have.
    private bool? ran;
    private bool ended;

    /// <summary>How the run ended, for the log: a <see cref="HermesFinished.Reason"/>; <c>lost</c> until an end
    /// came.</summary>
    public string Finish { get; private set; } = "lost";
    public string? Error { get; private set; }
    public int? ProviderStatus { get; private set; }
    /// <summary>The whole reply as Hermes kept it, when the end said: it replaces the words that streamed, which a gap
    /// or a restart of this side left short.</summary>
    public string? Output { get; private set; }
    /// <summary>The session Hermes ran the turn in, when the end said.</summary>
    public string? Session { get; private set; }
    /// <summary>The reply's characters across every part of it, for the log.</summary>
    public int Chars { get; private set; }

    /// <summary>The open reply as it stands, to show while it fills in. Built only when asked: a long reply comes in
    /// many small pieces, and the backend shows it at most every FillEvery.</summary>
    public string ReplySoFar => words.ToString().TrimStart();

    /// <summary>The end blames the session's own history (<see cref="SessionFault"/>): <see cref="Restart"/> decides
    /// what happens to it.</summary>
    public bool Faulted => SessionFault(Finish, ProviderStatus);

    /// <summary>Whether only Hermes's own record of the session can say if the turn ran a tool: the end blames the
    /// session and the run showed none.</summary>
    public bool AsksRecord => Faulted && !acted && approvals == 0;

    /// <summary>
    /// A provider status that says the session's own history is what fails: the provider refused the request as sent
    /// (400), as too large (413) or as unprocessable (422). Keys, limits and outages (401, 403, 429, 5xx) are not the
    /// session's fault, and a new one would fail the same.
    /// </summary>
    internal static bool SessionFault(string finish, int? status) => finish == "error" && status is 400 or 413 or 422;

    public TurnStep Take(HermesStreamEvent piece)
    {
        if (ended) throw new InvalidOperationException("The turn has ended.");
        switch (piece)
        {
            case HermesProgress progress:
                // Hermes showed it ran a tool: the turn may have changed something, so it is never sent again by
                // itself.
                acted = true;
                return new(Took(), TurnAction.Progress, progress.Status.Length > 0 ? progress.Status : null);
            case HermesApprovalRequest:
            {
                approvals++;
                var took = Took();
                // What Hermes said before it asked stays above the request, whole; what it says after (the command's
                // outcome) starts a reply below it.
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
            case HermesDelta delta:
            {
                deltas++;
                var took = Took();
                // Quiet, the words stop where they were shown, and the end's output replaces them: added to, they'd
                // read as a reply with a hole in it.
                if (quiet) return new(took, TurnAction.None);
                words.Append(delta.Text);
                var opened = !replyOpen;
                replyOpen = true;
                return new(took, opened ? TurnAction.ReplyStarted : TurnAction.ReplyGrew);
            }
            case HermesFinished end:
                (Finish, Error, ProviderStatus, Output, Session) = (end.Reason, end.Error, end.ProviderStatus, end.Output, end.Session);
                return default;
            default:
                return default;
        }
    }

    /// <summary>Some of the run's words are gone (<see cref="HermesEventsGap"/>): the reply stays as it showed until
    /// the end's whole output.</summary>
    public void Quiet() => quiet = true;

    /// <summary>
    /// After the run, when it <see cref="Faulted"/>: <paramref name="recordRanTools"/> is Hermes's own record of the
    /// session when <see cref="AsksRecord"/> (null when it couldn't say). The thread moves to a new session; the turn
    /// is sent there once more only when it certainly ran no tool and is not already the retry. Null when the end
    /// doesn't blame the session.
    /// </summary>
    public TurnRestart? Restart(bool? recordRanTools)
    {
        if (!Faulted) return null;
        // Without a certain no, the turn counts as having run a tool.
        ran = !AsksRecord || recordRanTools != false;
        return new(Marked: !retrying, Retry: ran == false && !retrying);
    }

    /// <summary>
    /// The turn's outcome. <paramref name="restarted"/>: the thread did move to a new session (the backend's restart
    /// can find the turn doesn't speak for the thread, and then nothing moved). <paramref name="stopAsked"/>: Stop was
    /// pressed for this run on the server's page.
    /// </summary>
    public TurnOutcome End(bool restarted, bool stopAsked = false)
    {
        if (ended) throw new InvalidOperationException("The turn has ended.");
        if (restarted && ran is null) throw new InvalidOperationException("Restart was not asked.");
        ended = true;
        // A turn whose end doesn't blame the session ran, as far as anything here goes.
        var ranTools = ran ?? true;
        // Hermes's own copy of the reply is whole: what streamed may be short of it (a gap in the events, or this side
        // restarted mid-reply).
        if (Output is { } output && !string.IsNullOrWhiteSpace(output)) { words.Clear().Append(output); replyOpen = true; }
        Chars += words.Length;
        // A reply that ended early ("partial": a length limit, the iteration budget) was taken but is not whole: kept,
        // and the thread says so. A turn that ran a tool was taken too, however it ended.
        var complete = Finish == "stop";
        var took = (Finish is "stop" or "partial" || (restarted ? ranTools : deltas > 0)) && Took();
        var reply = replyOpen || words.Length > 0
            ? new TurnReply(words.ToString().Trim(), complete ? HermesMessageState.Done : HermesMessageState.Interrupted)
            : null;
        var outcome = new TurnOutcome(took, reply, null, null, Retry: false);
        if (restarted)
            return !ranTools && !retrying ? outcome with { Retry = true }
                // Hermes took it and may have done part of it: the message stays sent, and the user decides whether to
                // send it again.
                : ranTools ? outcome with { Note = HermesBackend.SendAgain }
                // The same refusal in a new session, before any tool: the message itself is what Hermes can't take. It
                // stays, marked not sent.
                : outcome with { Prompt = HermesMessageState.Failed, Note = HermesBackend.NotAnswered };
        var conflict = Finish == "error" && Error == "admission_conflict";
        return outcome with
        {
            // Hermes said in the run that it did not take this turn: the prompt is marked not sent, as a refusal of its
            // start would be. A run this side lost track of may or may not have done what was asked: uncertain, never
            // sent again.
            Prompt = conflict ? HermesMessageState.Failed : Finish == "lost" ? HermesMessageState.Unknown : null,
            Note = complete ? null : Finish switch
            {
                "cancelled" => stopAsked ? StoppedByYou : "Hermes stopped this reply.",
                "partial" => "Hermes stopped before finishing its reply.",
                "restarted" => Restarted,
                "error" when conflict => "Hermes was busy with another message in this conversation. Send it again.",
                "error" => "Hermes couldn't finish its reply.",
                _ => Lost,
            },
        };
    }

    internal const string StoppedByYou = "You stopped this reply.";
    internal const string Restarted = "Hermes restarted before it finished this reply.";
    internal const string Lost = "Message Link couldn't get Hermes's answer.";

    /// <summary>
    /// Hermes refused the turn's start. <paramref name="answered"/>: the send had already answered (after AcceptWait),
    /// so the prompt stays in the thread, marked not sent; before that the composer keeps it, the thread is told why
    /// and the backend takes the prompt out. An unknown outcome (the start may have reached Hermes, and a turn can run
    /// tools) is <see cref="Uncertain"/>: never sent again by itself, past the one keyed repeat HermesBackend makes.
    /// </summary>
    public static TurnOutcome Refused(HermesFailure failure, bool answered) =>
        failure == HermesFailure.Unknown ? Uncertain
        : answered ? new(false, null, HermesMessageState.Failed, Sentence(failure) + " Your message wasn't delivered.", false)
        : new(false, null, null, Sentence(failure), false);

    /// <summary>Whatever broke may have come after Hermes took the turn: the prompt stays, said as uncertain, and is
    /// never sent again.</summary>
    public static TurnOutcome Uncertain { get; } = new(false, null, HermesMessageState.Unknown, Sentence(HermesFailure.Unknown), false);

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

/// <summary>What one piece of the run asks for now. <see cref="Took"/>: answer what the turn carried first.</summary>
internal readonly record struct TurnStep(bool Took, TurnAction Action, string? Text = null);

internal enum TurnAction
{
    None,
    /// <summary>Tool progress; Text is Hermes's tool line, or null.</summary>
    Progress,
    /// <summary>An approval request to hold; Text is the reply before it, closed whole as done, or null when no reply
    /// was open.</summary>
    Approval,
    /// <summary>The first text of a reply; read <see cref="HermesTurn.ReplySoFar"/> to show it.</summary>
    ReplyStarted,
    /// <summary>More text of the open reply; read <see cref="HermesTurn.ReplySoFar"/> when it is shown again.</summary>
    ReplyGrew,
}

/// <summary>The thread moves to a new session; <see cref="Marked"/>: with the restarted line (a retry's own failure
/// moves without a second one).</summary>
internal readonly record struct TurnRestart(bool Marked, bool Retry);

/// <summary>The reply's last words and state, saved and told as new.</summary>
internal sealed record TurnReply(string Text, HermesMessageState State);

/// <summary>
/// How a turn ends, applied in this order: <see cref="Took"/> answers what the turn carried, <see cref="Reply"/> is
/// saved, <see cref="Prompt"/> (null: unchanged) is the user's message's new state, then <see cref="Note"/> is said.
/// <see cref="Retry"/>: the turn goes once more, in the new session, and nothing else is said.
/// </summary>
internal sealed record TurnOutcome(bool Took, TurnReply? Reply, HermesMessageState? Prompt, string? Note, bool Retry);
