using MessageLink.Presentation.Services;

namespace MessageLink.Presentation.ViewModels;

// The open conversation's header following what another device changed, as its list row does.
public sealed partial class ConversationViewModel
{
    /// <summary>
    /// When <paramref name="row"/> is the conversation open here: its title (when the row knows its names), and the settings
    /// Details shows (mute), taken from it (<see cref="ChatListViewModel.WithShared"/>), with no read of the conversation.
    /// False for any other.
    /// </summary>
    public bool ApplyShared(ReappliedChat row)
    {
        NoteWaiting(row);
        if (!Details.Shared(row)) return false;
        if (current is { } held && held.Chat.Id == row.Chat.Id)
        {
            var next = held with { Chat = Details.Current! };
            // Only where the cache still holds this read, and without counting as a use of it.
            cache.Replace(held, next);
            current = next;
        }
        // What Details redraws its title and mute from.
        OnPropertyChanged(nameof(Accounts));
        return true;
    }
}
