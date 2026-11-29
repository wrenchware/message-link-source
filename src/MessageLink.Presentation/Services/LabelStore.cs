namespace MessageLink.Presentation.Services;

/// <summary>What a change to the label book was, for what is said when it is let go (<see cref="LabelStore.ChangedElsewhere"/>).</summary>
public enum LabelChangeKind { Create, Rename, Recolor, Delete, Set, Merge, Unmerge, Forget }

/// <summary>One change to the label book: its kind, the label it was about (none for a merge, an unmerge or a forget), and the conversation when it named one.</summary>
public sealed record LabelChange(LabelChangeKind Kind, string? LabelId = null, string? ChatId = null);

/// <summary>
/// Labels belong to this PC and to the signed-in profile, like pins and merges, and never reach a provider. With no
/// profile there is nowhere to keep them, so they are off: no labels, and nothing offered.
/// </summary>
/// <remarks>
/// The book is read once per profile and then changed in memory on the interface thread, so the list can rebuild
/// straight away; each change is written behind it, off that thread, in order, so the last change is the one kept.
/// A saved book that cannot be read leaves labels off, and loadFailed hears the error's type name, never its message.
/// <para>The book is one <see cref="SharedRow{T, TNote}"/>: each change is made as a transform over a copy of the book (<see cref="LabelBook"/>, which holds the
/// rules a name keeps), so a client of a Messages Server, whose book is one row shared with the server's other clients, makes its changes again over another
/// device's book when its write lost to one, and a change that no longer holds there (its label is gone, or its name taken) is left out and said to be.</para>
/// </remarks>
public sealed class LabelStore
{
    // The protected store's category. A backup that carries labels names this one.
    public const string Category = "labels";
    private const string BookId = "book";

    /// <summary>What a change is refused with while there is no book to change: none loaded, or the book being read again.</summary>
    public const string Refused = "Reconnect before changing labels.";

    // What a change came to: nothing to do, done, or no longer possible in this book (its label is gone, or its name is taken now).
    private enum Done { Unchanged, Changed, Failed }

    // A change that no longer holds over the book it is made on: on the first making it is the caller's answer; made again over another device's book it
    // leaves the change out.
    private sealed class NoLongerHolds : InvalidOperationException;

    private readonly SharedRow<LabelBook, LabelChange> row;
    private readonly Action<string>? loadFailed;
    private readonly object sync = new();
    private string? failedLoad;
    // Each conversation's labels as label records, in the order the labels were made, for the book of that version. A list rebuild asks for every row's, so
    // they are resolved once per change rather than once per row per rebuild.
    private (long Version, Dictionary<string, Label[]> ByChat)? resolved;

    public LabelStore(PrivateState state, Action<string>? loadFailed = null)
    {
        this.loadFailed = loadFailed;
        row = new SharedRow<LabelBook, LabelChange>(state, Category, BookId, new()
        {
            Empty = () => new LabelBook(),
            Same = (a, b) => a.SameAs(b),
        });
        // Whatever lets a change go (a catch-up, an undone write, a refusal, an abandon) puts the book back first, raising Replaced, so a drop is told on its own.
        row.Replaced += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        row.Dropped += (_, dropped) => ChangedElsewhere?.Invoke(this, dropped);
    }

    private LabelBook Book => row.Value;

    /// <summary>Moves on every change and every load, so a reader can tell whether what it last saw is current.</summary>
    public int Version => (int)row.Version;
    public bool IsAvailable => row.Profile is not null;
    public IReadOnlyList<Label> Labels => [.. Book.Labels];
    public int Count => Book.Labels.Count;
    /// <summary>How many conversation-and-label pairs there are, for the log's counts.</summary>
    public int AssignmentCount => Book.AssignmentCount;

    /// <summary>
    /// The save of the most recent change: awaiting it says whether that change reached the store. Read straight after a change on the thread that made it, it
    /// is that change's own save.
    /// </summary>
    public Task LastSave => row.LastSave;

    /// <summary>
    /// Completes once this device's own label changes are done with: none unconfirmed by the server, no write on its way, no load or catch-up running
    /// (<see cref="SharedRow{T, TNote}.Settled"/>).
    /// </summary>
    public Task Settled => row.Settled;

    /// <summary>
    /// The book changed: a change of this device's shows (raised on the thread that made it), or one was undone or let go, or another device's book came
    /// (raised off the interface thread). Not after a save: a change shows before its write.
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Changes of this device's were let go: another device's book no longer allows them (its label was deleted, or its name taken), the replica could not
    /// bring the book to the server's, or their write failed or can never go. Raised off the interface thread with the changes.
    /// </summary>
    public event EventHandler<IReadOnlyList<LabelChange>>? ChangedElsewhere;

    /// <summary>What to tell a person whose label change threw: the refusal as it is, or <paramref name="otherwise"/> for anything else.</summary>
    public static string FailureWords(Exception failure, string otherwise) =>
        failure is InvalidOperationException { Message: Refused } ? Refused : otherwise;

    public Task EnsureLoadedAsync() => LoadAsync(reload: false);

    /// <summary>
    /// Reads the book again for the profile already loaded. A restore adds a saved book beside the one held here, and
    /// the next change would otherwise write this copy over it; the restored labels would then be gone for good.
    /// </summary>
    public Task ReloadAsync() => LoadAsync(reload: true);

    private async Task LoadAsync(bool reload)
    {
        string? failure = null;
        try
        {
            if (!await row.LoadAsync(reload)) return;
        }
        // A book that is there but cannot be read leaves labels off rather than empty: the first change to an empty book would be written over it and every
        // label in it lost. The list still loads, and the next load tries the book again.
        catch (Exception error) { failure = error.GetType().Name; }
        // Said once per run of failures rather than on every list refresh that retries.
        bool say;
        lock (sync)
        {
            say = failure is not null && failure != failedLoad;
            failedLoad = failure;
        }
        if (say) loadFailed?.Invoke(failure!);
    }

    public Label? Find(string id) => Book.Find(id);

    /// <summary>Whether another label already has this name (<see cref="LabelBook.Taken"/>).</summary>
    public bool NameTaken(string name, string? exceptId = null) => Book.Taken(name, exceptId);

    /// <summary>The colour a new label starts with (<see cref="LabelBook.NextColor"/>).</summary>
    public string NextColor() => Book.NextColor();

    /// <summary>A conversation's labels, in the order the labels were made. Empty when it has none.</summary>
    public IReadOnlyList<Label> For(string chatId)
    {
        var version = row.Version;
        var book = Book;
        Dictionary<string, Label[]> byChat;
        lock (sync)
        {
            if (resolved is not { } held || held.Version != version)
                resolved = held = (version, book.ChatIds.ToDictionary(id => id, id => book.Labels.Where(label => book.Has(id, label.Id)).ToArray(), StringComparer.Ordinal));
            byChat = held.ByChat;
        }
        return byChat.TryGetValue(chatId, out var found) ? found : [];
    }

    public bool Has(string chatId, string labelId) => Book.Has(chatId, labelId);

    /// <summary>How many conversations wear this label: what deleting it takes the label off.</summary>
    public int CountUsing(string labelId) => Book.CountUsing(labelId);

    /// <summary>What deleting a label asks first, saying how many conversations would lose it.</summary>
    public static string DeleteQuestion(string name, int conversations) => $"Delete “{name}”? " + conversations switch
    {
        0 => "No conversations have this label.",
        1 => "1 conversation will lose this label.",
        _ => $"{conversations} conversations will lose this label.",
    };

    /// <summary>
    /// Makes a label, and puts it on a conversation straight away when it was made from one. Throws <see cref="InvalidOperationException"/> with
    /// <see cref="Refused"/> while there is no book to change.
    /// </summary>
    public Label Create(string name, string color, string? applyTo = null)
    {
        var clean = LabelBook.CleanName(name) ?? throw new ArgumentException("A label needs a name.", nameof(name));
        if (NameTaken(clean)) throw new ArgumentException("A label with this name already exists.", nameof(name));
        var label = new Label(Guid.NewGuid().ToString("N"), clean, LabelColors.Get(color).Key);
        // Made again over another device's book, a label whose name another device took meanwhile is left out: two labels that read the same cannot be
        // told apart.
        Done Make(LabelBook within)
        {
            if (within.Find(label.Id) is not null) return Done.Unchanged;
            if (within.Taken(clean)) return Done.Failed;
            within.Add(label);
            if (applyTo is not null) within.Assign(applyTo, label.Id);
            return Done.Changed;
        }
        if (Apply(Make, new(LabelChangeKind.Create, label.Id, applyTo)) == Done.Failed) throw new ArgumentException("A label with this name already exists.", nameof(name));
        return label;
    }

    /// <summary>Renames a label. False for no change, a name that is empty or taken. Throws as <see cref="Create"/> does while there is no book to change.</summary>
    public bool Rename(string id, string name)
    {
        if (LabelBook.CleanName(name) is not { } clean || NameTaken(clean, id)) return false;
        return Replace(id, label => label with { Name = clean }, new(LabelChangeKind.Rename, id), clean);
    }

    /// <summary>Recolors a label. False for no change. Throws as <see cref="Create"/> does while there is no book to change.</summary>
    public bool Recolor(string id, string color) => Replace(id, label => label with { Color = LabelColors.Get(color).Key }, new(LabelChangeKind.Recolor, id));

    // A label gone from the book, or (a rename) a name another label has now, leaves the change out.
    private bool Replace(string id, Func<Label, Label> change, LabelChange note, string? named = null)
    {
        Done Edit(LabelBook within)
        {
            if (within.Find(id) is null || named is not null && within.Taken(named, id)) return Done.Failed;
            return within.Replace(id, change) == true ? Done.Changed : Done.Unchanged;
        }
        return Apply(Edit, note) == Done.Changed;
    }

    /// <summary>
    /// Deletes a label and takes it off every conversation. Returns how many conversations lost it. Throws as <see cref="Create"/> does while there is no
    /// book to change.
    /// </summary>
    public int Delete(string id)
    {
        var lost = 0;
        var first = true;
        Done Remove(LabelBook within)
        {
            if (within.Delete(id) is not { } count) return Done.Unchanged;
            if (first) lost = count;
            first = false;
            return Done.Changed;
        }
        return Apply(Remove, new(LabelChangeKind.Delete, id)) == Done.Changed ? lost : 0;
    }

    /// <summary>
    /// Puts a label on a conversation or takes it off. False when nothing changed. Throws as <see cref="Create"/> does while there is no book to change.
    /// </summary>
    public bool Set(string chatId, string labelId, bool on) => Put(chatId, labelId, on, out _) == Done.Changed;

    private Done Put(string chatId, string labelId, bool on, out Task saved)
    {
        // Putting on a label another device deleted meanwhile is left out; taking it off is then already done.
        Done Wear(LabelBook within)
        {
            if (within.Find(labelId) is null) return on ? Done.Failed : Done.Unchanged;
            return (on ? within.Assign(chatId, labelId) : within.Unassign(chatId, labelId)) ? Done.Changed : Done.Unchanged;
        }
        return Apply(Wear, new(LabelChangeKind.Set, labelId, chatId), out saved);
    }

    /// <summary>
    /// <see cref="Set"/> for a command that answers once the change is kept (mlink): done only when its save has landed, refused with <see cref="Refused"/> as
    /// it is, and with <paramref name="otherwise"/> for a change that failed (then undone). <paramref name="shown"/> runs as soon as the change shows, before
    /// its write.
    /// </summary>
    public async Task<ConsoleActionResult> SetAndSaveAsync(string chatId, string labelId, bool on, string otherwise, Action? shown = null)
    {
        try
        {
            switch (Put(chatId, labelId, on, out var saved))
            {
                // Nothing to change: it is as asked.
                case Done.Unchanged: return ConsoleActionResult.Done;
                // The label is gone (another device deleted it meanwhile).
                case Done.Failed: return new(ConsoleActionOutcome.Refused, otherwise);
            }
            shown?.Invoke();
            await saved;
            return ConsoleActionResult.Done;
        }
        catch (Exception failure) { return new(ConsoleActionOutcome.Refused, FailureWords(failure, otherwise)); }
    }

    /// <summary>
    /// A merged row wears every label any of its conversations wore. The members' own are taken off, because a member
    /// is not listed while it is merged and its labels would otherwise be kept out of sight. Housekeeping that follows a merge: false, and nothing changed,
    /// while there is no book to change.
    /// </summary>
    public bool Merge(string mergedId, IEnumerable<string> memberIds)
    {
        var members = memberIds.Where(id => id != mergedId).Distinct(StringComparer.Ordinal).ToArray();
        Done Move(LabelBook within)
        {
            var changed = false;
            foreach (var member in members)
            {
                if (within.Forget(member) is not { } ids) continue;
                foreach (var id in ids) within.Assign(mergedId, id);
                changed = true;
            }
            return changed ? Done.Changed : Done.Unchanged;
        }
        return Apply(Move, new(LabelChangeKind.Merge, ChatId: mergedId), quiet: true) == Done.Changed;
    }

    /// <summary>Unmerging hands the merged row's labels to each conversation that is listed on its own again. Housekeeping, as <see cref="Merge"/>.</summary>
    public bool Unmerge(string mergedId, IEnumerable<string> memberIds)
    {
        var members = memberIds.Where(id => id != mergedId).Distinct(StringComparer.Ordinal).ToArray();
        Done Hand(LabelBook within)
        {
            if (within.Forget(mergedId) is not { } ids) return Done.Unchanged;
            foreach (var member in members)
                foreach (var id in ids) within.Assign(member, id);
            return Done.Changed;
        }
        return Apply(Hand, new(LabelChangeKind.Unmerge, ChatId: mergedId), quiet: true) == Done.Changed;
    }

    /// <summary>A deleted conversation's labels go with it. Housekeeping, as <see cref="Merge"/>.</summary>
    public bool Forget(string chatId) =>
        Apply(within => within.Forget(chatId) is not null ? Done.Changed : Done.Unchanged, new(LabelChangeKind.Forget, ChatId: chatId), quiet: true) == Done.Changed;

    /// <summary>Every conversation id that wears a label.</summary>
    public IReadOnlyList<string> AssignedChatIds => [.. Book.ChatIds];

    /// <summary>
    /// Takes the labels off every conversation the test matches, in one change and one write. The labels themselves stay.
    /// Returns how many conversations lost theirs. Housekeeping, as <see cref="Merge"/>.
    /// </summary>
    public int ForgetWhere(Func<string, bool> matches)
    {
        var lost = 0;
        var first = true;
        Done Clear(LabelBook within)
        {
            var gone = within.ChatIds.Where(matches).ToArray();
            foreach (var chatId in gone) within.Forget(chatId);
            if (first) lost = gone.Length;
            first = false;
            return gone.Length > 0 ? Done.Changed : Done.Unchanged;
        }
        return Apply(Clear, new(LabelChangeKind.Forget), quiet: true) == Done.Changed ? lost : 0;
    }

    // The change made on a copy of the book held and, when it changed it, kept and written (SharedRow.Change). What the first making came to is the
    // caller's answer; a making again over another device's book that fails leaves the change out. While there is no book to change (none loaded, or being
    // read again) it is refused with Refused, or (`quiet`: housekeeping that follows another change) nothing changes.
    private Done Apply(Func<LabelBook, Done> change, LabelChange note, bool quiet = false) => Apply(change, note, out _, quiet);

    // As above, with the change's own save (completed when there was nothing to write).
    private Done Apply(Func<LabelBook, Done> change, LabelChange note, out Task saved, bool quiet = false)
    {
        saved = Task.CompletedTask;
        var first = true;
        var answer = Done.Unchanged;
        SharedRowChange outcome;
        try
        {
            outcome = row.Change(book =>
            {
                var copy = book.Copy();
                var done = change(copy);
                if (first)
                {
                    first = false;
                    answer = done;
                }
                if (done == Done.Failed) throw new NoLongerHolds();
                return done == Done.Changed ? copy : book;
            }, note, out saved);
        }
        catch (NoLongerHolds) { return Done.Failed; }
        if (outcome == SharedRowChange.Unavailable)
        {
            if (quiet) return Done.Unchanged;
            throw new InvalidOperationException(Refused);
        }
        if (outcome != SharedRowChange.Changed) return answer == Done.Failed ? Done.Failed : Done.Unchanged;
        Changed?.Invoke(this, EventArgs.Empty);
        return answer;
    }
}

/// <summary>One of the fixed label colours, as a fill and the ink on it for each theme.</summary>
public sealed record LabelColor(string Key, string Name, Rgba LightFill, Rgba LightInk, Rgba DarkFill, Rgba DarkInk);

/// <summary>
/// Eight label colours. Each theme's ink passes 4.5:1 on its fill, and none is a neutral grey: grey is the Pinned
/// label's, and a label that looked like it would read as a state rather than something the user chose.
/// </summary>
public static class LabelColors
{
    private static Rgba Hex(uint rgb) => new((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    public static readonly IReadOnlyList<LabelColor> Colors =
    [
        new("red", "Red", Hex(0xF9DADD), Hex(0xA4262C), Hex(0x4A2426), Hex(0xF4B9BD)),
        new("orange", "Orange", Hex(0xFBDFCB), Hex(0x8A3A0A), Hex(0x4A2D1A), Hex(0xF6C8A4)),
        new("yellow", "Yellow", Hex(0xF8EBB5), Hex(0x6B5300), Hex(0x423814), Hex(0xEEDC98)),
        new("green", "Green", Hex(0xD3EDD1), Hex(0x1E6B22), Hex(0x1E3A20), Hex(0xA6DDA8)),
        new("teal", "Teal", Hex(0xCCEBE9), Hex(0x0B6464), Hex(0x173938), Hex(0x9CDCD8)),
        new("blue", "Blue", Hex(0xD3E4F6), Hex(0x184F87), Hex(0x1C3250), Hex(0xAACDF2)),
        new("purple", "Purple", Hex(0xE3D8F3), Hex(0x5B3494), Hex(0x33284A), Hex(0xD2C0F0)),
        new("pink", "Pink", Hex(0xF6D7E7), Hex(0x98285E), Hex(0x45223A), Hex(0xF1B7D5)),
    ];

    /// <summary>The colour with this key, or the first one for a key this build does not know.</summary>
    public static LabelColor Get(string? key) => Colors.FirstOrDefault(c => c.Key == key) ?? Colors[0];

    // WCAG 2 contrast ratio between two opaque colours.
    public static double Contrast(Rgba a, Rgba b)
    {
        static double Channel(byte value) { var c = value / 255.0; return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }
        static double Luminance(Rgba c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>How far a colour is from grey: the spread between its strongest and weakest channel.</summary>
    public static int Chroma(Rgba c) => Math.Max(c.R, Math.Max(c.G, c.B)) - Math.Min(c.R, Math.Min(c.G, c.B));
}

/// <summary>What one pill on a conversation row says. No colour is the neutral grey that Pinned and "+N" use.</summary>
public sealed record LabelChip(string Text, string? Color = null, string? ToolTip = null);

public static class LabelPills
{
    // Two fit after the preview on a narrow list without the preview giving up more than it already does for Pinned.
    public const int MaxPills = 2;
    public static readonly LabelChip Pinned = new("Pinned");

    /// <summary>
    /// Pinned first, then labels in the order they were made; at most two pills. With more than that, the second pill
    /// becomes "+N" and its tooltip names the rest.
    /// </summary>
    public static LabelChip[] Layout(bool pinned, IReadOnlyList<Label> labels)
    {
        var all = new List<LabelChip>(labels.Count + 1);
        if (pinned) all.Add(Pinned);
        foreach (var label in labels) all.Add(new(label.Name, label.Color));
        if (all.Count <= MaxPills) return [.. all];
        var rest = all.Skip(MaxPills - 1).ToArray();
        return [.. all.Take(MaxPills - 1), new("+" + rest.Length, null, string.Join(", ", rest.Select(chip => chip.Text)))];
    }

    /// <summary>
    /// Whether a pill keeps its whole width however narrow the row. Pinned does, as it did before there were labels:
    /// for it the preview gives way as far as its floor. A label or "+N" can be shortened, or left out.
    /// </summary>
    public static bool KeepsWidth(LabelChip? chip) => chip == Pinned;

    // About six characters of text: the default floor for what the pills share a line with (ChatPreviewRow sets its own).
    public const double NameFloor = 48;
    // Narrower than this, with its gap, a label would show little more than its ellipsis.
    public const double MinPill = 36;

    /// <summary>
    /// Shares a row's line between its text (the "name" here; the preview on the row) and its pills, once anything that
    /// always keeps its width has taken it. The first <paramref name="kept"/> pills keep theirs too (Pinned; see
    /// <see cref="KeepsWidth"/>), and for them the name gives way as far as it must. For the rest, the name gives way
    /// first, down to <see cref="NameFloor"/>; only then do they get narrower — the narrow ones keep their width and
    /// the wide ones share what is left. One that would be narrower than <see cref="MinPill"/> gets no width at all,
    /// the last first, and the others share again. The name takes whatever is left.
    /// </summary>
    public static (double Name, double[] Pills) Fit(double room, double name, IReadOnlyList<double> pills, int kept = 0, double nameFloor = NameFloor)
    {
        room = Math.Max(0, room);
        var widths = pills.ToArray();
        if (name + widths.Sum() <= room) return (name, widths);
        kept = Math.Clamp(kept, 0, widths.Length);
        var pillRoom = Math.Max(0, room - Math.Min(name, nameFloor) - widths.Take(kept).Sum());
        var shared = Enumerable.Range(kept, widths.Length - kept).Where(i => pills[i] > 0).ToList();
        while (shared.Count > 0)
        {
            var order = shared.OrderBy(i => pills[i]).ToArray();
            var remaining = pillRoom;
            for (var k = 0; k < order.Length; k++)
            {
                var share = remaining / (order.Length - k);
                if (pills[order[k]] <= share) { widths[order[k]] = pills[order[k]]; remaining -= pills[order[k]]; continue; }
                for (var j = k; j < order.Length; j++) widths[order[j]] = share;
                break;
            }
            if (shared.All(i => widths[i] >= Math.Min(pills[i], MinPill))) break;
            widths[shared[^1]] = 0;
            shared.RemoveAt(shared.Count - 1);
        }
        return (Math.Max(0, room - widths.Sum()), widths);
    }
}
