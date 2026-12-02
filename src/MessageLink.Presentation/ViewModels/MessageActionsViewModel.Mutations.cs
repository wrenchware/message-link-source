using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

public enum MessageMutationOutcome { Accepted, Rejected, Unknown }
public sealed partial class MessageActionsViewModel
{
    private readonly HashSet<(string? Profile, string Chat, string Message, string Action)> uncertainChanges = [];
    private readonly Dictionary<(string? Profile, string Chat, string Message), string> editDrafts = [];
    /// <summary>Raised as an edit (the new words) or a delete (whether for everyone) is handed to the service, so the conversation shows it at once.</summary>
    public event Action<ChatMessage, string?, bool?>? ChangeSubmitting;
    /// <summary>Raised when the service refused the change: the conversation shows the message as the service has it again.</summary>
    public event Action<ChatMessage>? ChangeFailed;
    /// <summary>The app's one dialog at a time (DialogGate): the main window and every conversation take it too.</summary>
    public DialogGate Dialogs { get; } = dialogs ?? new DialogGate();
    /// <summary>One of these actions' dialogs is open.</summary>
    public bool IsDialogOpen => Dialogs.IsHeldBy(this);
    public bool HasEditDrafts => editDrafts.Count > 0;
    public void ClearState() { editDrafts.Clear(); uncertainChanges.Clear(); uncertainReactions.Clear(); pending.Clear(); Status = ""; }
    /// <summary>Null while any dialog is open or a change is on its way; dispose it when the dialog closes.</summary>
    public DialogGate.Lease? BeginDialog() => IsBusy ? null : Dialogs.TryTake(this);
    public string? SavedEdit(ChatMessage message, ProfileEpoch? epoch) => editDrafts.GetValueOrDefault((epoch?.Profile, message.ChatId, message.Id));
    public Task<MessageMutationOutcome> EditAsync(ChatMessage message, string text, ProfileEpoch? epoch) => ChangeAsync(message, text, null, epoch);
    public Task<MessageMutationOutcome> DeleteAsync(ChatMessage message, bool everyone, ProfileEpoch? epoch) => ChangeAsync(message, null, everyone, epoch);

    private async Task<MessageMutationOutcome> ChangeAsync(ChatMessage message, string? text, bool? everyone, ProfileEpoch? epoch)
    {
        var operation = (epoch?.Profile, message.ChatId, message.Id, everyone is null ? "edit" : everyone.Value ? "deleteEveryone" : "deleteMe");
        if (uncertainChanges.Contains(operation)) { Status = UnknownChangeStatus; return MessageMutationOutcome.Unknown; }
        if (!Available(message.ChatId) || IsBusy || mutations is null) { Status = "Reconnect before changing this message."; return MessageMutationOutcome.Rejected; }
        IsBusy = true;
        try
        {
            if (!await MenuCurrentAsync(epoch)) { Status = "Connection changed. Reopen the message menu."; return MessageMutationOutcome.Rejected; }
            if (uncertainChanges.Count >= 128 || editDrafts.Count >= 128) { Status = "Review saved changes before editing more messages."; return MessageMutationOutcome.Rejected; }
            ChangeSubmitting?.Invoke(message, text, everyone);
            if (text is not null)
            {
                editDrafts[(epoch?.Profile, message.ChatId, message.Id)] = text;
                await mutations.EditAsync(message.ChatId, message.Id, message.Text, text);
                editDrafts.Remove((epoch?.Profile, message.ChatId, message.Id));
            }
            else await mutations.DeleteAsync(message.ChatId, message.Id, everyone!.Value);
            // Nothing is said when a change works. The message vanishing or changing in the conversation is the report,
            // and it arrives before a bar announcing it would — leaving the bar behind, asking to be dismissed.
            Status = "";
            return MessageMutationOutcome.Accepted;
        }
        // An unknown outcome keeps what was shown until the service's copy says otherwise or the prediction times out.
        catch (SendException ex)
        {
            Status = ex.Message;
            if (ex.OutcomeUnknown) uncertainChanges.Add(operation);
            else ChangeFailed?.Invoke(message);
            return ex.OutcomeUnknown ? MessageMutationOutcome.Unknown : MessageMutationOutcome.Rejected;
        }
        catch (Exception)
        {
            ChangeFailed?.Invoke(message);
            Status = "Couldn't make this change. Your edited text is kept until you close Message Link.";
            return MessageMutationOutcome.Rejected;
        }
        finally { IsBusy = false; }
    }
}

