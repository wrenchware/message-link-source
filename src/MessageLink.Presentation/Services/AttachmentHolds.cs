namespace MessageLink.Presentation.Services;

/// <summary>What an attachment operation is doing. Sending and Scheduling hold their conversation's draft to the composer that started them.</summary>
public enum AttachmentWork { Working, Sending, Scheduling }

/// <summary>
/// A composer's attachment operations under way: picking, pasting, reading, saving, sending, scheduling. Each holds from <see cref="Begin"/> until its
/// own handle is disposed, so one ending never ends another's (#231: a paste that began before a send, and ended during it, used to clear the send's hold
/// and let its draft be handed to a window of its own while it was still going).
/// </summary>
public sealed class AttachmentHolds
{
    private readonly List<Hold> holds = [];

    /// <summary>Raised when an operation begins or ends.</summary>
    public event EventHandler? Changed;

    /// <summary>Whether any operation is under way.</summary>
    public bool IsBusy => holds.Count > 0;

    /// <summary>Whether a photo or file of <paramref name="chatId"/> is on its way to a service or to the schedule: its draft stays with this composer.</summary>
    public bool IsHolding(string chatId) => holds.Any(hold => hold.Work is not AttachmentWork.Working && hold.ChatId == chatId);

    /// <summary>Whether an attachment of <paramref name="chatId"/> is being sent now.</summary>
    public bool IsSendingTo(string? chatId) => chatId is not null && holds.Any(hold => hold.Work is AttachmentWork.Sending && hold.ChatId == chatId);

    /// <summary>An operation begins; it holds until the handle is disposed (once: a second dispose does nothing).</summary>
    public IDisposable Begin(AttachmentWork work = AttachmentWork.Working, string? chatId = null)
    {
        if (work is not AttachmentWork.Working) ArgumentException.ThrowIfNullOrEmpty(chatId);
        var hold = new Hold(this, work, chatId);
        holds.Add(hold);
        Raise();
        return hold;
    }

    private void End(Hold hold)
    {
        if (holds.Remove(hold)) Raise();
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    private sealed class Hold(AttachmentHolds owner, AttachmentWork work, string? chatId) : IDisposable
    {
        public AttachmentWork Work { get; } = work;
        public string? ChatId { get; } = chatId;
        public void Dispose() => owner.End(this);
    }
}

/// <summary>
/// Which composer holds a conversation now, as its draft moves between the main window and a window of its own. Each composer has one; handing a
/// conversation to another (<see cref="HandTo"/>) is recorded on the one that let it go and cleared on the one that took it, so following the hand-offs
/// from any composer, an earlier one or a closed one, ends at the composer that holds it now. What finishes after its window closed (a scheduled message's
/// Edit, whose files the server no longer keeps) goes there, never to the closed one (#231).
/// </summary>
public sealed class ComposerHandoffs<T>(T composer) where T : class
{
    private readonly Dictionary<string, ComposerHandoffs<T>> handedTo = new(StringComparer.Ordinal);

    public T Composer { get; } = composer;

    /// <summary><paramref name="chatId"/> moves from this composer to <paramref name="next"/>.</summary>
    public void HandTo(string chatId, ComposerHandoffs<T> next)
    {
        if (ReferenceEquals(next, this)) return;
        handedTo[chatId] = next;
        next.handedTo.Remove(chatId);
    }

    /// <summary>The composer that holds <paramref name="chatId"/> now: this one, unless it was handed on.</summary>
    public T Holder(string chatId)
    {
        var at = this;
        // Each composer that takes a conversation clears its own hand-off, so the chain ends; the bound only guards against a composer handed to itself
        // through another, which HandTo never makes.
        for (var steps = 0; steps < 64 && at.handedTo.TryGetValue(chatId, out var next); steps++) at = next;
        return at.Composer;
    }
}
