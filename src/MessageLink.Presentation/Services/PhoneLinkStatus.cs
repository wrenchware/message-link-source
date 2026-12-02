using System.ComponentModel;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The phone link status: the small amber status under a Google Messages conversation's title, saying why its composer
/// is not live ("Reconnecting to phone…", "Phone unavailable", "Renewing Google sign-in…", "Google sign-in needs
/// renewing" or "Not paired"). The view draws <see cref="Visible"/> and <see cref="Text"/>, and the composer's service
/// label reads <see cref="LabelConnected"/>.
/// </summary>
/// <remarks>
/// Made and used on the interface thread: its waits are delays on the clock it is given, started there, so they resume
/// there, and the Google account's <see cref="IGoogleMessagesAccount.Changed"/> (raised on any thread) is posted to the
/// context it was made on. The view calls <see cref="Refresh"/> once the send route has been selected, and
/// <see cref="Dispose"/> when it closes, which detaches every subscription and cancels every wait.
/// </remarks>
public sealed class PhoneLinkStatus : INotifyPropertyChanged, IDisposable
{
    private static readonly TimeSpan SettlingLook = TimeSpan.FromSeconds(1);

    private readonly ComposerViewModel composer;
    private readonly ConversationViewModel history;
    private readonly ConnectionViewModel connection;
    private readonly Func<IGoogleMessagesAccount?> google;
    private readonly IGoogleMessagesAccount? subscribed;
    private readonly TimeProvider clock;
    private readonly DateTimeOffset launched;
    private readonly Action<string> log;
    private readonly SynchronizationContext? context = SynchronizationContext.Current;
    private CancellationTokenSource? admission, settling;
    private bool disposed, raisedAdmitted;

    public PhoneLinkStatus(ComposerViewModel composer, ConversationViewModel history, ConnectionViewModel connection,
        Func<IGoogleMessagesAccount?> google, TimeProvider clock, DateTimeOffset launched, Action<string> log)
    {
        this.composer = composer; this.history = history; this.connection = connection;
        this.google = google; this.clock = clock; this.launched = launched; this.log = log;
        composer.PropertyChanged += Composer_PropertyChanged;
        connection.PropertyChanged += Connection_PropertyChanged;
        // The words follow the sign-in (renewing, needs renewing, not paired), which changes without any of the composer or
        // connection properties above.
        subscribed = google();
        if (subscribed is not null) subscribed.Changed += Account_Changed;
    }

    /// <summary>The status shows: the route is Google Messages, the composer is not live, and the offline state is admitted.</summary>
    public bool Visible { get; private set; }
    /// <summary>What the status says, set while it shows.</summary>
    public string Text { get; private set; } = "";
    /// <summary>
    /// The composer has been offline long enough to say so (<see cref="ProgressIndicator.Delay"/>, and never inside the
    /// launch's quiet). Until then the service label reads as if connected.
    /// </summary>
    public bool Admitted { get; private set; }
    /// <summary>The service label's connected argument, recomputed when <see cref="Admitted"/> changes.</summary>
    public bool LabelConnected => composer.HasConversation && (composer.IsLive || !Admitted);

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Looks again; the view calls it after the send route has been selected.</summary>
    public void Refresh()
    {
        if (disposed) return;
        Admit();
        var show = IsGoogleSend && !composer.IsLive && Admitted;
        var text = Text;
        // A pairing the phone removed is not the phone being away, and waiting for it will not help; nor is a sign-in
        // Google stopped accepting, which renewing fixes and the phone has nothing to do with.
        var state = google()?.State;
        if (show) text = state is { PairingLost: true } ? "Not paired"
            : state is { SignInSettling: true } ? "Renewing Google sign-in…"
            : state is { SignInExpired: true } ? "Google sign-in needs renewing"
            : connection.IsConnected ? "Reconnecting to phone…" : "Phone unavailable";
        var wasShown = Visible;
        var wasText = Text;
        Visible = show; Text = text;
        if (wasShown != Visible) Raise(nameof(Visible));
        if (wasText != Text) Raise(nameof(Text));
        // Against what was last raised: the admission wait sets Admitted before it looks again.
        if (raisedAdmitted != Admitted) { raisedAdmitted = Admitted; Raise(nameof(Admitted)); }
        // "Renewing" ends with time as well as with events (the few seconds after a renewal), so it is looked at again.
        if (show && state is { SignInSettling: true }) LookAfterSettling();
    }

    // A provider that is not live yet is usually moments from being live: every one of them is at launch, and choosing
    // another send route re-reads it. Saying so at once would make "Reconnecting to phone…" blink in the header and the
    // composer label change twice. So the offline state is admitted only once it has lasted ProgressIndicator's delay,
    // and never inside the launch quiet period; until then both read as if connected. Sending still waits for the real
    // connection.
    private void Admit()
    {
        if (composer.IsLive || !composer.HasConversation) { Cancel(ref admission); Admitted = false; return; }
        if (Admitted || admission is not null) return;
        var quiet = ProgressIndicator.QuietRemaining(ProgressIndicator.StartupQuiet, clock, launched);
        WaitToAdmit(quiet > ProgressIndicator.Delay ? quiet : ProgressIndicator.Delay);
    }

    private async void WaitToAdmit(TimeSpan wait)
    {
        var token = new CancellationTokenSource();
        admission = token;
        if (!await WaitAsync(wait, token)) return;
        if (admission != token) return;
        admission = null;
        if (composer.IsLive || !composer.HasConversation) return;
        // Google Messages renewing its sign-in invisibly is still connecting, not offline: otherwise the header says
        // "Phone unavailable" 15 ms before a renewal at launch finishes, and after every renewal mid-session while
        // its reconnect runs. Looked at again each second while the renewal and that reconnect last, which is bounded
        // (GoogleSignInState.Hold, then 15 s).
        if (IsGoogleSend && google()?.State.SignInSettling == true) { WaitToAdmit(SettlingLook); return; }
        Admitted = true;
        log($"conversation offline notice shown after_launch_ms={(long)(clock.GetUtcNow() - launched).TotalMilliseconds}");
        Refresh();
    }

    private async void LookAfterSettling()
    {
        if (settling is not null) return;
        var token = new CancellationTokenSource();
        settling = token;
        if (!await WaitAsync(SettlingLook, token)) return;
        if (settling != token) return;
        settling = null;
        Refresh();
    }

    // True when the wait ran out while still this module's to act on: not cancelled, and not disposed meanwhile.
    private async Task<bool> WaitAsync(TimeSpan wait, CancellationTokenSource token)
    {
        try { await Task.Delay(wait, clock, token.Token); }
        catch (OperationCanceledException) { return false; }
        return !disposed;
    }

    private static void Cancel(ref CancellationTokenSource? wait)
    {
        wait?.Cancel();
        wait = null;
    }

    private bool IsGoogleSend => string.Equals(history.SendChat?.Network, "Google Messages", StringComparison.OrdinalIgnoreCase);

    private void Composer_PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ComposerViewModel.IsLive)) Refresh();
    }

    private void Connection_PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ConnectionViewModel.IsConnected)) Refresh();
    }

    private void Account_Changed(object? sender, EventArgs args)
    {
        if (disposed) return;
        if (context is null) Refresh();
        else context.Post(_ => Refresh(), null);
    }

    private void Raise(string property) => PropertyChanged?.Invoke(this, new(property));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        composer.PropertyChanged -= Composer_PropertyChanged;
        connection.PropertyChanged -= Connection_PropertyChanged;
        if (subscribed is not null) subscribed.Changed -= Account_Changed;
        Cancel(ref admission);
        Cancel(ref settling);
    }
}
