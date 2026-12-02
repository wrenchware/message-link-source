using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services.Instagram;

/// <summary>
/// Read receipts. Every thread Instagram sends carries how far each person has read it, so the list the poll reads
/// every twenty seconds and the newest page of a conversation already hold everything needed: nothing extra is asked of
/// Instagram for them.
/// </summary>
internal sealed partial class InstagramBackend
{
    /// <summary>
    /// Takes the read positions from answers already in hand. Where one moved, the messages this session remembers in
    /// that conversation are brought up to date, and — when <paramref name="announce"/> — redrawn through a change that
    /// is not a new message, so the chat list neither re-reads the row nor treats it as an arrival.
    /// </summary>
    private void AdoptReads(IEnumerable<(string Chat, InstagramRead[]? Reads)> answers, bool announce)
    {
        if (identity is not { } known) return;
        var (moved, redrawn) = knowledge.AdoptReads(answers, known);
        if (moved == 0) return;
        var changes = announce
            ? redrawn.Where(chat => chat.Ids.Count > 0)
                .Select(chat => new RealtimeEvent(RealtimeKind.MessageChanged, chat.Chat, chat.Ids, false, DateTimeOffset.UtcNow, ReceiptOnly: true)).ToArray()
            : [];
        InstagramLog.Write($"instagram receipts moved={moved} redrawn={redrawn.Sum(chat => chat.Ids.Count)} announced={changes.Length}");
        foreach (var change in changes) realtime.Writer.TryWrite(change);
    }

    private void AdoptReads(IEnumerable<InstagramChat> answers, bool announce) =>
        AdoptReads(answers.Select(chat => (chat.Id, chat.Reads)), announce);
}
