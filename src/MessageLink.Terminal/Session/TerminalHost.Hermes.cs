using MessageLink.Client;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Terminal.Session;

// Hermes over the server (protocol 31): New conversation and the server's repeats, each a journaled mutation asked once and never retried. The
// repeats are the repeats module (RepeatServerLink), shared with the window, which reads the replica's repeat: rows (asking the server nothing) and sorts each command's outcome.
// Setting Hermes up is the server page's, not mlink's.
internal sealed partial class TerminalHost
{
    private bool SpeaksHermes => Link.Client.Version is >= ProtocolVersion.Hermes;

    public async Task<ConsoleActionResult> NewHermesConversationAsync(string chatId)
    {
        if (!SpeaksHermes || !HermesIds.Owns(chatId)) return ConsoleActionResult.Unavailable;
        try
        {
            await new HermesAccountProxy(Link.Client, State).NewConversationAsync(chatId);
            parts.Context.Log("mlink hermes new_conversation outcome=done");
            return ConsoleActionResult.Done;
        }
        catch (Exception failure)
        {
            var result = Outcome(failure);
            parts.Context.Log($"mlink hermes new_conversation outcome={result.Outcome.ToString().ToLowerInvariant()} error={failure.GetType().Name}");
            return new(result.Outcome, result.Message);
        }
    }

    // Protocol 32: a command Hermes holds, answered once and never retried. The server says how the request stands afterwards.
    public async Task<ConsoleApprovalResult> AnswerHermesApprovalAsync(string chatId, string messageId, bool approve)
    {
        if (Link.Client.Version is not >= ProtocolVersion.HermesApprovals || !HermesIds.Owns(chatId)) return ConsoleApprovalResult.Unavailable;
        try
        {
            var state = await new HermesAccountProxy(Link.Client, State).AnswerApprovalAsync(chatId, messageId, approve);
            parts.Context.Log($"mlink hermes approval outcome=done state={state}");
            return new(ConsoleActionOutcome.Done, state);
        }
        catch (Exception failure)
        {
            var result = Outcome(failure);
            parts.Context.Log($"mlink hermes approval outcome={result.Outcome.ToString().ToLowerInvariant()} error={failure.GetType().Name}");
            return new(result.Outcome, null, result.Message);
        }
    }

    public bool KeepsRepeats => SpeaksHermes && State.Limits.Repeats;

    // The repeats of a conversation, made the first time one is asked for; the console orders them.
    public async Task<IReadOnlyList<RepeatingSend>> RepeatsAsync(string chatId) =>
        SpeaksHermes && RepeatServerLink.Offers(chatId, State.Limits) ? await parts.Repeats().ReadAsync(chatId) : [];

    public async Task<ConsoleRepeatResult> CreateRepeatAsync(string chatId, string text, int days, int minute)
    {
        if (!SpeaksHermes || !RepeatServerLink.Offers(chatId, State.Limits)) return ConsoleRepeatResult.Unavailable;
        return Said("create", await parts.Repeats().CreateAsync(chatId, text, days, minute));
    }

    public async Task<ConsoleRepeatResult> CancelRepeatAsync(string id)
    {
        if (!KeepsRepeats) return ConsoleRepeatResult.Unavailable;
        return Said("cancel", await parts.Repeats().CancelAsync(id));
    }

    // The module's outcome in the console's terms: not connected is a refusal here, as nothing was changed.
    private ConsoleRepeatResult Said(string what, RepeatResult result)
    {
        parts.Context.Log($"mlink repeat {what} outcome={result.Outcome.ToString().ToLowerInvariant()}");
        return result.Outcome switch
        {
            RepeatOutcome.Done => new(ConsoleActionOutcome.Done, null, result.NextDue),
            RepeatOutcome.Refused or RepeatOutcome.Offline => new(ConsoleActionOutcome.Refused, result.Message),
            RepeatOutcome.Unsupported => new(ConsoleActionOutcome.Unavailable, "This server doesn't offer that."),
            _ => new(ConsoleActionOutcome.Unknown, result.Message),
        };
    }

    // A mutation that ended without an answer: refused when the server said no, unknown when the answer was lost on the way.
    private static ConsoleActionResult Outcome(Exception failure) => failure switch
    {
        SendException { OutcomeUnknown: true } lost => new(ConsoleActionOutcome.Unknown, lost.Message),
        SendException refused => new(ConsoleActionOutcome.Refused, refused.Message),
        BackendException refused => new(ConsoleActionOutcome.Refused, refused.Message),
        NotSupportedException => new(ConsoleActionOutcome.Unavailable, "This server doesn't offer that."),
        ArgumentException refused => new(ConsoleActionOutcome.Refused, refused.Message),
        _ => new(ConsoleActionOutcome.Unknown),
    };

    // /diag's Hermes lines: each profile's state in fixed words, named by its title (the model's name), never a key.
    private void HermesChecks(List<ConsoleCheck> checks)
    {
        foreach (var agent in State.Hermes.Agents)
        {
            var name = "Hermes · " + (string.IsNullOrWhiteSpace(agent.Title) ? agent.Name : agent.Title);
            checks.Add(agent.Status switch
            {
                "connected" => new(ConsoleCheckLevel.Ok, name, "connected"),
                "unchecked" => new(ConsoleCheckLevel.Info, name, "not checked yet"),
                "key_rejected" => new(ConsoleCheckLevel.Fail, name, "API key refused; change it on the server's page"),
                "no_profile" => new(ConsoleCheckLevel.Fail, name, "no such profile on Hermes"),
                _ => new(ConsoleCheckLevel.Fail, name, "not reachable"),
            });
        }
    }
}
