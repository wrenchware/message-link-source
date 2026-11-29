using System.Diagnostics.CodeAnalysis;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// What a media tile asks of the decoded-picture cache: a decoded copy if one is held, keeping one, a load (shared and
/// cancellable), and the account the cache holds pictures for. The app's cache of WinUI bitmaps is one; the checks script another.
/// </summary>
public interface IPictureSource<TPicture> where TPicture : class
{
    bool TryGet(MessageAttachment attachment, [MaybeNullWhen(false)] out TPicture picture);
    void Put(MessageAttachment attachment, TPicture picture);
    Task<TPicture> LoadAsync(MessageAttachment attachment, CancellationToken token);
    Task CheckScopeAsync(CancellationToken token);
    /// <summary>Whether the account was confirmed a moment ago, so a held copy can be drawn before it is confirmed again.</summary>
    bool ScopeRecentlyChecked { get; }
    /// <summary>Which account's pictures the cache holds; it changes when the cache is emptied for another one.</summary>
    int Generation { get; }
}

public enum MediaTileKind { Blank, Loading, Picture, Pending, Waiting, NotYet, Dormant, Gone, Failed }

public enum MediaTileGlyph { None, Warning, Download, Gone }

/// <summary>What the status sits on: nothing yet, the tile's quiet fill, or a picture (a dark backdrop, white marks).</summary>
public enum MediaTileBackdrop { None, Plain, OverPicture }

/// <summary>
/// What a media tile draws. <see cref="Ring"/> is the ring standing in place of the glyph; <see cref="RingTurns"/> whether it
/// turns. <see cref="StatusText"/> is the status's accessible name, <see cref="Tooltip"/> the tile's tooltip (where a link
/// leads when nothing else is said). <see cref="LinkAreaOpen"/> is a link card's picture area.
/// </summary>
public sealed record MediaTileState(MediaTileKind Kind, bool StatusVisible, bool Ring, bool RingTurns, MediaTileGlyph Glyph, bool Faint,
    MediaTileBackdrop Backdrop, string? StatusText, string? Tooltip, bool RetryVisible, bool LinkAreaOpen);

/// <summary>
/// One drawn picture's load: a photo in a conversation, a collage's tile, a video's still, a gallery's tile or a link card's
/// picture. It decides when to ask, when to wait and ask again, and whether an answer means not yet, gone, waiting or failed
/// (GLOSSARY: handed out; not yet and gone), and says what to draw (<see cref="State"/>, <see cref="Picture"/>). The control
/// tells it what WinUI says and draws what it says.
/// </summary>
/// <remarks>
/// Runs on the interface thread. Every wait is a clocked delay started there, so it resumes there; news is posted to the
/// context it was listened from (<see cref="MediaNews.Listen"/>). A wait or load that was cancelled or replaced does nothing
/// when it ends.
/// </remarks>
public sealed class MediaTile<TPicture> : IMediaNewsListener where TPicture : class
{
    private static readonly TimeSpan[] WaitingRetryDelays =
        [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10)];
    // A moment for the provider to finish with what it has just read before it is asked again.
    private static readonly TimeSpan NewsSettle = TimeSpan.FromMilliseconds(400);
    // Cached images load in a few frames; a spinner flashing for them reads as a blink.
    private static readonly TimeSpan SlowLoad = TimeSpan.FromMilliseconds(300);

    private readonly Func<(string Chat, IReadOnlyList<string> Messages)?> origin;
    private readonly bool quietUnavailable;
    private readonly IPictureSource<TPicture> source;
    private readonly TimeProvider clock;
    private readonly DateTimeOffset launched;
    private readonly Action<string> log;
    // A link card built with a picture area, which folds away when its picture is gone or dormant.
    private readonly bool hasLinkArea;
    // The interface thread's context, where news is heard.
    private readonly SynchronizationContext? context = SynchronizationContext.Current;

    private MessageAttachment attachment;
    private TPicture? picture;
    private bool shown;
    // Which show this is: a show still waiting on its account check when the tile was hidden and shown again leaves the
    // newer show to decide.
    private int shows;
    private CancellationTokenSource? loading;
    // A load that ended without a picture, which a provider-ready recovery may try again. Distinct from a tile still
    // loading or one showing the phone's own pending state.
    private bool needsLoad;
    private CancellationTokenSource? waiting;
    private int waitingTries;
    // Not yet: the provider answered "unavailable" before this picture's message had been handed out in its helper's
    // current session (MediaNews), which is what an id the helper has not seen yet looks like. The tile keeps its
    // footprint and says nothing, and asks again when the message is handed out, when the provider recovers, when it is
    // drawn again, or a few times by itself (MediaAnswers.NotYetDelays). Only an answer after the message was handed out
    // makes it gone.
    private bool notYet;
    private int notYetTries;
    private bool gone;
    // News naming this picture's message came while it was being read (Heard).
    private bool heardDuringLoad;
    // MediaNews.Sequence when the current read began: whether the message had been handed out by then.
    private long loadSequence;
    // When this tile first had to wait, for "media recovered"; and the last reason "media waiting" was said for, so a tile
    // says it once per reason rather than once per try.
    private long? waitingSince;
    private string? notedWaiting;
    private bool watched, goneRaised;
    // This tile shows the picture we sent, from this PC. Google's copy of it is a preview at first and the full size
    // later, without its dimensions: a ring over our own photo said the phone was fetching it, and the full size was
    // downloaded only to replace the same picture. Later updates of the same photo now take its identity and nothing else.
    private bool ownPixels;

    // What is drawn. The status starts as the control's widgets do: present, with an idle ring and no backdrop, so it draws
    // nothing; a tile laid out empty asks again only once a status has been hidden.
    private MediaTileKind kind;
    private bool statusVisible = true, ring = true, ringTurns, faint, retryVisible, linkAreaOpen;
    private MediaTileGlyph glyph;
    private MediaTileBackdrop backdrop;
    private string? statusText, tooltip;
    private MediaTileState published;

    /// <param name="origin">The conversation and messages the picture belongs to, asked each time it is needed: the row's, or a
    /// gallery's, which may be set after the tile is made.</param>
    /// <param name="quietUnavailable">A collage's tiles say nothing while their service connects.</param>
    /// <param name="launched">The process start, for the launch's quiet (<see cref="ProgressIndicator.StartupQuiet"/>).</param>
    public MediaTile(MessageAttachment attachment, Func<(string Chat, IReadOnlyList<string> Messages)?> origin, bool quietUnavailable,
        IPictureSource<TPicture> source, TimeProvider clock, DateTimeOffset launched, Action<string> log)
    {
        this.attachment = attachment; this.origin = origin; this.quietUnavailable = quietUnavailable;
        this.source = source; this.clock = clock; this.launched = launched; this.log = log;
        hasLinkArea = IsLinkCard && HasPreview;
        linkAreaOpen = hasLinkArea;
        tooltip = Destination();
        // A link card whose picture its provider has said is gone is built with its picture area folded away (MissingLinkPictures).
        // It raises no Gone, even when asked again and still unavailable: the card that found it gone raised it.
        if (hasLinkArea && LinkPictureKnownMissing) { linkAreaOpen = false; gone = true; goneRaised = true; kind = MediaTileKind.Gone; }
        published = Snapshot();
    }

    public MessageAttachment Attachment => attachment;
    public MediaTileState State => published;
    /// <summary>Raised on the interface thread whenever <see cref="State"/> changes.</summary>
    public event EventHandler? Changed;
    /// <summary>The picture to draw, or none.</summary>
    public TPicture? Picture => picture;
    /// <summary>The picture was set or taken away, at once: the picture (or null), and whether it was already decoded.</summary>
    public event Action<TPicture?, bool>? PictureChanged;
    /// <summary>A load established that the provider no longer holds this picture, with its message handed out. Once.</summary>
    public event EventHandler? Gone;
    /// <summary>A link card's picture area folded (gone or dormant): the row it is in measures again.</summary>
    public event EventHandler? LinkFolded;
    /// <summary>Our own send's decoded picture is still drawn.</summary>
    public bool OwnsPixels => ownPixels && picture is not null;
    /// <summary>A link card built with a picture area (one with a picture to ask for), which folds when it is gone or dormant.</summary>
    public bool HasLinkArea => hasLinkArea;
    /// <summary>Not yet, or dormant, including while it asks again.</summary>
    public bool NotYet => notYet;
    /// <summary>Gone, until it asks again: what it says may be the phone's state meanwhile.</summary>
    public bool IsGone => gone;

    private bool IsLinkCard => attachment.Link is not null;
    private bool HasPreview => !IsLinkCard || !string.IsNullOrWhiteSpace(attachment.Id) || !string.IsNullOrWhiteSpace(attachment.SourceUrl);
    private string? LinkPictureKey => IsLinkCard ? attachment.Id ?? attachment.SourceUrl : null;
    private bool LinkPictureKnownMissing => LinkPictureKey is { } key && MissingLinkPictures.Contains(key);
    private string? Destination() => SharedLinkPresentation.Destination(attachment.Link)?.ToString();

    /// <summary>The tile was loaded. Started as WinUI's Loaded handler was (async void): a fault surfaces as that one did.</summary>
    public async void Shown()
    {
        shown = true;
        // A show that finds a picture drawn starts nothing, so it leaves a show still checking the scope current: WinUI can
        // raise Loaded again without an Unloaded between, and that check must still take away a picture of another account.
        if (!HasPreview || picture is not null) return;
        var show = ++shows;
        // A link card whose picture its provider has said is gone (with its message handed out) waits, picture area
        // folded away, for that message to be handed out again rather than asking each time its row is drawn. One decoded
        // meanwhile (the incoming-photo warmer, or a conversation while a gallery was closed) is drawn from the cache instead.
        if (gone && LinkPictureKnownMissing && !source.TryGet(attachment, out _)) { Watch(); return; }
        // A picture already decoded is drawn in the frame its tile appears in. Waiting for the account check first
        // left one or more frames of empty grey box on every row scrolled back into view. The check still runs, just
        // after, and an account changed meanwhile takes the picture away again and loads this account's.
        if (source.ScopeRecentlyChecked)
        {
            var drawnFor = source.Generation;
            if (RestoreDecodedPreview())
            {
                try { await source.CheckScopeAsync(CancellationToken.None); } catch (Exception) { }
                if (source.Generation == drawnFor || !shown || show != shows) return;
                SetPicture(null, false);
                Publish();
            }
        }
        var scopeReady = false;
        try { await source.CheckScopeAsync(CancellationToken.None); scopeReady = true; }
        catch (Exception) { } // The ordinary load below keeps its recoverable failure presentation.
        if (!shown || show != shows || picture is not null || scopeReady && RestoreDecodedPreview()) return;
        waitingTries = 0;
        await LoadAsync();
    }

    /// <summary>The tile was really unloaded (not re-parented): it stops loading and asking, and draws no picture. What it says,
    /// its tries and its listening stay.</summary>
    public void Hidden()
    {
        shown = false;
        loading?.Cancel(); CancelWaiting(); ringTurns = false;
        SetPicture(null, false);
        if (kind == MediaTileKind.Loading) kind = MediaTileKind.Blank;
        Publish();
    }

    /// <summary>The attachment changed: a preview arriving, the phone finishing its download, a new identity.</summary>
    public void Update(MessageAttachment value)
    {
        var changedSource = attachment.SourceUrl != value.SourceUrl || attachment.Id != value.Id;
        var changedIdentity = attachment.Id != value.Id;
        // When the phone finishes downloading, reload: anything shown so far may be only the low-resolution preview.
        var becameAvailable = attachment.Availability is not null && value.Availability is null;
        attachment = value;
        if (ownPixels && picture is { } own) { source.Put(value, own); return; }
        if (!shown) return;
        // The same photo returning under its full-size identity (AttachmentIdentity.SameMediaOrUpgrade) keeps its preview on
        // screen and fades the full picture in over it when it has decoded.
        if (becameAvailable && changedSource && picture is not null)
            log($"media upgraded in place provider={ProviderMedia.DiagnosticFor(value.Id)}");
        // A load still running asks for the identity this tile no longer shows (a photo the phone was downloading, now
        // arrived under its own id), so a changed source starts again rather than waiting for an answer about the old one.
        if (becameAvailable || changedSource && picture is null && (loading is null || changedIdentity)) _ = LoadAsync();
        else if (loading is null && PendingState() is { } pending) { ShowPending(pending); Publish(); }
    }

    /// <summary>
    /// Exact outbox correlation: still the same photo, now carrying its service identity. Keep the decoded local pixels;
    /// replacing them here used to flash an empty tile while downloading our own send. With nothing drawn, an update.
    /// </summary>
    public void Confirm(MessageAttachment value)
    {
        if (picture is not { } drawn) { Update(value); return; }
        attachment = value;
        needsLoad = false; waitingTries = 0; CancelWaiting();
        HideStatus();
        source.Put(value, drawn);
        ownPixels = true;
        Publish();
    }

    /// <summary>The provider recovered. Only a tile whose load failed or is waiting tries again; a decoded picture or an image
    /// still downloading is left alone.</summary>
    public void ProviderRecovered()
    {
        if (!shown || loading is not null || picture is not null || !needsLoad) return;
        waitingTries = 0;
        _ = LoadAsync();
    }

    /// <summary>Retry was clicked. Started as its Click handler was (async void).</summary>
    public async void RetryClicked() { waitingTries = 0; await LoadAsync(); }

    /// <summary>
    /// The tile was laid out with a width. If a load was missed anyway, an empty tile asks again rather than staying empty:
    /// nothing drawn, nothing loading, no retry already scheduled and nothing shown to explain it. The guards make the common
    /// case a handful of comparisons per scroll. A picture waiting for its message to be handed out has its own reasons to ask
    /// again (news), and asking on every scroll would ask the helper the same question dozens of times a second.
    /// Started as WinUI's handler was (async void).
    /// </summary>
    public async void LaidOutEmpty()
    {
        if (!HasPreview || !shown || loading is not null || waiting is not null || picture is not null || gone || notYet) return;
        if (statusVisible) return;
        await LoadAsync();
    }

    void IMediaNewsListener.Heard(string chat, IReadOnlyList<string>? ids)
    {
        if (!shown || picture is not null) return;
        if (origin() is not { } at || at.Chat != chat) return;
        // News naming its message during a read is kept for that read's answer: an "unavailable" that began before the news
        // says nothing about it, and the last scheduled try swallowing it left the tile dormant with nothing left to wake it
        // (review, 2026-11-29). Any read, a gone picture's asking again included (LoadAsync clears gone). Only news naming
        // it: a read naming none comes with every update of a busy conversation, and kept, it replaced every backoff.
        if (loading is not null) { heardDuringLoad |= ids is not null && ids.Any(at.Messages.Contains); return; }
        if (!notYet && !gone) return;
        // A gone picture comes back only for its own message handed out again; a not-yet one also tries when its
        // conversation was read without saying which messages it held.
        if (ids is null ? !notYet : !ids.Any(at.Messages.Contains)) return;
        _ = RetryWhenReadyAsync(NewsSettle);
    }

    // Whether this picture's message had been handed out by its provider before the current read began.
    private bool HandedOut() => origin() is { } at && MediaNews.NamedBefore(at.Chat, at.Messages, loadSequence);

    // Tiles waiting for their message to be handed out, or gone until it is handed out again, hear about it (MediaNews holds
    // them weakly: a tile that is never drawn again is not kept alive by having listened).
    private void Watch()
    {
        if (watched) return;
        watched = true;
        MediaNews.Listen(this, context);
    }

    private void Unwatch()
    {
        if (!watched) return;
        watched = false;
        MediaNews.Unlisten(this);
    }

    private async Task LoadAsync()
    {
        if (!HasPreview) return;
        var began = clock.GetTimestamp();
        loadSequence = MediaNews.Sequence;
        gone = false; heardDuringLoad = false;
        CancelWaiting();
        loading?.Cancel();
        using var operation = new CancellationTokenSource();
        loading = operation;
        retryVisible = false;
        if (PendingState() is { } pending) ShowPending(pending);
        else
        {
            if (picture is null) kind = MediaTileKind.Loading;
            // A picture asking again after a quiet wait (not yet, connecting, gone) stays quiet: a ring that came and went
            // with each retry was that blink.
            if (notedWaiting is null) _ = ShowSpinnerIfSlowAsync(operation.Token, operation);
        }
        Publish();
        try
        {
            // A picture already decoded is not arriving, so it does not fade in: it is simply there, as a revisited row's is.
            var alreadyDecoded = source.TryGet(attachment, out _);
            var loaded = await source.LoadAsync(attachment, operation.Token);
            // A shared decode can outlive this tile's load: its result is never drawn on a tile that cancelled it.
            operation.Token.ThrowIfCancellationRequested();
            SetPicture(loaded, alreadyDecoded);
            if (hasLinkArea) linkAreaOpen = true;
            needsLoad = false; waitingTries = 0; notYet = false; notYetTries = 0;
            NoteRecovered();
            // The picture is on screen, so nothing is being waited for and nothing may spin. A pending state that says the
            // phone is still working ("preview", "downloading") described a fetch this tile is not making: once the thumbnail
            // decoded, the ring turned forever over a picture that opened perfectly at full size. It keeps its tooltip and
            // gives up its ring. The states somebody can act on, where the phone needs them to do something, still show their glyph.
            if (PendingState() is { } after)
            {
                if (after.Busy) { HideStatus(); tooltip = after.Text; }
                else ShowStatus(after.Text, false);
            }
            else HideStatus();
            kind = MediaTileKind.Picture;
        }
        catch (OperationCanceledException) { if (!operation.IsCancellationRequested) ShowFailure(); }
        catch (BackendException ex)
        {
            if (!operation.IsCancellationRequested)
            {
                if (PendingState() is { } phone) { ShowPending(phone); return; }
                if (MediaAnswers.WaitReason(ex) is { } reason && waitingTries < WaitingRetryDelays.Length)
                {
                    // The provider is still connecting, or renewing its sign-in. Wait and try again a bounded number of
                    // times; its readiness also asks failed tiles to retry. After that, the ordinary failure and Retry
                    // show. A sign-in that may only be a reconnect shows nothing at all: a warning over a reel card for
                    // the three seconds Instagram took to reconnect at launch was a fault that was not there (2026-10-02).
                    retryVisible = false;
                    // Quiet too for the first try of any wait, and while the launch is still settling: Instagram now says
                    // "reconnecting" (NotReady) where it said "sign in", and a ring for those three seconds is the same fault
                    // that was not there. A wait that outlasts its first retry shows its ring.
                    var quiet = quietUnavailable || reason == "signin" || waitingTries == 0 ||
                        ProgressIndicator.QuietRemaining(ProgressIndicator.StartupQuiet, clock, launched) > TimeSpan.Zero;
                    if (quiet) HideStatus(); else ShowStatus("Waiting for connection", true);
                    needsLoad = true;
                    if (picture is null) kind = MediaTileKind.Waiting;
                    NoteWaiting(reason, began);
                    _ = RetryWhenReadyAsync(WaitingRetryDelays[waitingTries++]);
                    return;
                }
                needsLoad = true;
                if (picture is null) kind = MediaTileKind.Failed;
                var forbidden = ex.Failure == BackendFailure.Forbidden;
                NoteFailure(ex.Failure.ToString(), began);
                ShowStatus(forbidden ? "This attachment isn't available to download right now. Try again later." : "This attachment couldn't be downloaded. Try again later.", false);
                retryVisible = !forbidden;
            }
        }
        catch (InvalidOperationException unavailable) when (MediaAnswers.IsUnavailable(unavailable) && !operation.IsCancellationRequested)
        {
            // The phone's own state first, as for every other failure: a photo it is still downloading is not gone.
            if (PendingState() is { } phone) { ShowPending(phone); return; }
            if (MediaAnswers.Judge(unavailable, attachment.Id, HandedOut()) == MediaAnswers.Verdict.NotYet) ShowNotYet(began);
            else { NoteFailure("media_unavailable", began); ShowGone(); }
            // Its message was handed out while this read was under way: ask again rather than wait for news that has come.
            if (heardDuringLoad) _ = RetryWhenReadyAsync(NewsSettle);
        }
        catch (Exception failure) { if (!operation.IsCancellationRequested) { NoteFailure(failure.GetType().Name, began); ShowFailure(); } }
        finally
        {
            if (ReferenceEquals(loading, operation)) loading = null;
            Publish();
        }
    }

    private async Task ShowSpinnerIfSlowAsync(CancellationToken token, CancellationTokenSource operation)
    {
        try { await Task.Delay(SlowLoad, clock, token); }
        catch (OperationCanceledException) { return; }
        // A delay that ended just before Hidden cancelled its load still finds the load assigned: the cancellation says it is stale.
        if (ReferenceEquals(loading, operation) && !token.IsCancellationRequested && picture is null) { ShowStatus("Loading image", true); Publish(); }
    }

    private async Task RetryWhenReadyAsync(TimeSpan delay)
    {
        CancelWaiting();
        var wait = new CancellationTokenSource();
        waiting = wait;
        try { await Task.Delay(delay, clock, wait.Token); }
        catch (OperationCanceledException) { return; }
        if (!ReferenceEquals(waiting, wait)) return;
        waiting = null; wait.Dispose();
        if (shown && loading is null && picture is null) await LoadAsync();
    }

    private void CancelWaiting()
    {
        var wait = waiting;
        waiting = null;
        if (wait is not null) { wait.Cancel(); wait.Dispose(); }
    }

    private bool RestoreDecodedPreview()
    {
        if (!source.TryGet(attachment, out var cached)) return false;
        SetPicture(cached, true);
        needsLoad = false; notYet = false; notYetTries = 0; gone = false;
        if (hasLinkArea) linkAreaOpen = true;
        NoteRecovered();
        HideStatus();
        kind = MediaTileKind.Picture;
        if (PendingState() is { } pending)
        {
            if (pending.Busy) tooltip = pending.Text;
            else ShowStatus(pending.Text, false);
        }
        Publish();
        return true;
    }

    // The phone reports these while it has not downloaded the media yet; an update clears them.
    private (string Text, bool Busy)? PendingState() => attachment.Availability switch
    {
        "preview" => ("Getting the full-size photo from your phone", true),
        "downloading" => ("Your phone is still downloading this photo", true),
        "manual" => ("Auto-download is off on your phone. Download this photo in Google Messages on the phone.", false),
        "failed" => ("Your phone couldn't download this photo.", false),
        _ => null
    };

    // A picture already on screen is not being waited for, whatever the phone says it is still doing: a ring over it
    // turned until the full size came, and over our own sent photos for good (2026-10-01). It keeps the words in its
    // tooltip; a state somebody has to act on still shows its glyph.
    private void ShowPending((string Text, bool Busy) pending)
    {
        if (pending.Busy && picture is not null) { HideStatus(); tooltip = pending.Text; }
        else ShowStatus(pending.Text, pending.Busy);
        if (picture is null) kind = MediaTileKind.Pending;
    }

    private void ShowFailure()
    {
        // Media the phone has not downloaded yet is not an app failure; its update reloads the image.
        if (PendingState() is { } pending) { ShowPending(pending); return; }
        needsLoad = true;
        if (picture is null) kind = MediaTileKind.Failed;
        ShowStatus("This image couldn't load. Try again.", false);
        retryVisible = true;
    }

    // A picture the provider no longer holds is not a failure anyone can act on, so it gets no Retry and no warning
    // triangle. Only for a picture whose message its provider had handed out before it was asked (HandedOut), or one from a
    // provider whose "unavailable" is final: one it simply had not seen yet waits instead (ShowNotYet).
    private void ShowGone()
    {
        needsLoad = false; notYet = false;
        gone = true;
        waitingSince ??= clock.GetTimestamp(); notedWaiting = "gone";
        // It can come back: its message handed out again (Messenger fetches an expired picture's address afresh under the
        // same id) asks once more.
        Watch();
        retryVisible = false;
        kind = MediaTileKind.Gone;
        // A link preview's picture is the page's, not something anyone sent: without it the card is its title, description
        // and site. A grey 220 px box with "This photo is no longer stored" read as a sent photo gone missing.
        var folded = hasLinkArea;
        if (folded)
        {
            HideStatus(); linkAreaOpen = false;
            if (LinkPictureKey is { } missing) MissingLinkPictures.Add(missing);
        }
        else ShowStatus(MediaAnswers.GoneText(attachment.Id), false);
        Publish();
        if (folded) LinkFolded?.Invoke(this, EventArgs.Empty);
        // A conversation keeps the quiet placeholder; a gallery takes the tile out and counts it instead.
        if (!goneRaised) { goneRaised = true; Gone?.Invoke(this, EventArgs.Empty); }
    }

    // The provider has not handed this picture's message out yet. Nothing is wrong and nothing is drawn: no ring, no glyph,
    // no Retry, and the tile keeps its footprint (a link card its picture area), so nothing moves when the picture comes.
    private void ShowNotYet(long began)
    {
        notYet = true; needsLoad = true;
        retryVisible = false;
        HideStatus();
        // A link card's tooltip stays where it leads, which is what clicking it does whatever its picture is doing.
        if (!IsLinkCard) tooltip = MediaAnswers.NotYetText;
        if (hasLinkArea) linkAreaOpen = true;
        if (picture is null) kind = MediaTileKind.NotYet;
        NoteWaiting("not_yet", began);
        Watch();
        if (notYetTries < MediaAnswers.NotYetDelays.Length) { _ = RetryWhenReadyAsync(MediaAnswers.NotYetDelays[notYetTries++]); return; }
        // Asked again over forty seconds and its message still not handed out: whatever it waits for is not coming by itself
        // (older history nothing reads again, a row drawn from a kept copy). An empty tile, or a link card's empty grey
        // picture area, left like that for the session read as something broken. So it says so as quietly as a gone picture
        // does (the faint glyph, a link card folded to its words) but is not called gone: it stays in a gallery, and it
        // still listens, so a read that hands its message out brings the picture back.
        if (picture is null) kind = MediaTileKind.Dormant;
        if (hasLinkArea)
        {
            linkAreaOpen = false;
            Publish();
            LinkFolded?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            ShowStatus(MediaAnswers.NotYetText, false);
            glyph = MediaTileGlyph.Gone; faint = true;
        }
        NoteWaiting("not_yet_dormant", began);
    }

    // Why a tile is waiting rather than showing a failure, once per reason: fixed words, the provider and a duration only.
    private void NoteWaiting(string reason, long began)
    {
        waitingSince ??= began;
        if (notedWaiting == reason) return;
        notedWaiting = reason;
        log($"media waiting provider={ProviderMedia.DiagnosticFor(attachment.Id)} " +
            $"reason={reason} ms={(long)clock.GetElapsedTime(began).TotalMilliseconds} link={IsLinkCard}");
    }

    // Why a picture did not load: fixed failure kinds, a duration and the provider, never a message, a url or an identifier.
    private void NoteFailure(string reason, long began)
    {
        var provider = ProviderMedia.DiagnosticFor(attachment.Id);
        var safe = reason.Length <= 40 && reason.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ? reason : "other";
        log($"media failed provider={provider} reason={safe} " +
            $"ms={(long)clock.GetElapsedTime(began).TotalMilliseconds} link={IsLinkCard}");
    }

    // A tile that had to wait, or was gone, and now has its picture: what it was and how long after it first was. Once per
    // episode. A picture coming back from "gone" is the line that says something was called gone too soon.
    private void NoteRecovered()
    {
        if (LinkPictureKey is { } key) MissingLinkPictures.Remove(key);
        Unwatch();
        if (waitingSince is not { } since) return;
        var was = notedWaiting ?? "waiting";
        waitingSince = null; notedWaiting = null;
        log($"media recovered provider={ProviderMedia.DiagnosticFor(attachment.Id)} " +
            $"was={was} after_ms={(long)clock.GetElapsedTime(since).TotalMilliseconds} link={IsLinkCard}");
    }

    private void ShowStatus(string text, bool busy)
    {
        backdrop = picture is not null ? MediaTileBackdrop.OverPicture : MediaTileBackdrop.Plain;
        ring = busy; ringTurns = busy;
        // A picture that is simply gone gets the quieter glyph: it is an absence, not a warning.
        glyph = busy ? MediaTileGlyph.None : gone ? MediaTileGlyph.Gone : attachment.Availability == "manual" ? MediaTileGlyph.Download : MediaTileGlyph.Warning;
        faint = !busy && gone;
        statusText = text; tooltip = text;
        statusVisible = true;
    }

    private void HideStatus()
    {
        ringTurns = false;
        statusVisible = false;
        tooltip = Destination();
    }

    private void SetPicture(TPicture? value, bool alreadyDecoded)
    {
        if (value is null && picture is null) return;
        picture = value;
        if (value is null && kind is MediaTileKind.Picture or MediaTileKind.Loading) kind = MediaTileKind.Blank;
        PictureChanged?.Invoke(value, alreadyDecoded);
    }

    private MediaTileState Snapshot() =>
        new(kind, statusVisible, ring, ringTurns, ring ? MediaTileGlyph.None : glyph, faint, backdrop, statusText, tooltip, retryVisible, linkAreaOpen);

    private void Publish()
    {
        var next = Snapshot();
        if (next == published) return;
        published = next;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

// Link pictures a provider has said are gone, so a card rebuilt for the same link is built folded. Rebuilt with the area open
// and folded again after each load, the card made its conversation jump by the picture's height every time its row was
// rebuilt (a WebP the helper could not yet read, 2026-09-25). Only a picture whose message had been handed out before it was
// asked for goes in here: one simply not known yet to the helper went in too, and a reel card at launch lost its picture for
// the whole session (2026-10-02). A card built folded still listens for its message, and opens when its picture comes; the
// entry goes when it does. Interface thread only.
internal static class MissingLinkPictures
{
    private const int Limit = 500;
    private static readonly HashSet<string> keys = new(StringComparer.Ordinal);
    public static bool Contains(string key) => keys.Contains(key);
    public static void Add(string key)
    {
        if (keys.Count >= Limit) keys.Clear();
        keys.Add(key);
    }
    public static void Remove(string key) => keys.Remove(key);
}
