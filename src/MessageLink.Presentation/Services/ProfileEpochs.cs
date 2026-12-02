using System.Runtime.CompilerServices;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The profile a source reads (the hash of this device's credential to its server, which changes when it joins again), one <see cref="ProfileEpoch"/> per change. An
/// operation keeps the epoch it started under and asks it whether it is still the one there is now, so an answer for an earlier profile is neither drawn, kept nor
/// sent: the one rule for "read the profile, await, check it again", compared by identity rather than by the profile's text.
/// </summary>
/// <remarks>
/// <para>Every file that holds the access tokens shares one instance over them (<see cref="Of"/>), so a change any of them reads ends the epoch for all of them. A
/// <see cref="PrivateState"/> over a profile source of its own has its own; ScheduledSends has its own as well, since it is told of every read of its schedule's.</para>
/// <para>Reads go one at a time, so a later read is never overtaken by an earlier one. Every read is told to <c>followed</c> once it is done, with whether it changed the
/// epoch; the first read is the profile everything is loaded for at start, not a change.</para>
/// </remarks>
public sealed class ProfileEpochs
{
    // Keyed by the store itself, so each composition's tokens (the window's, a server's own) have one, and it goes with them.
    private static readonly ConditionalWeakTable<IAccessTokenStore, ProfileEpochs> byTokens = [];

    private readonly Func<CancellationToken, Task<string?>> read;
    private readonly Action<ProfileEpoch, bool>? followed;
    private readonly SemaphoreSlim reading = new(1, 1);
    private bool everRead;
    private volatile ProfileEpoch current;

    public ProfileEpochs(Func<CancellationToken, Task<string?>> read, Action<ProfileEpoch, bool>? followed = null)
    {
        this.read = read; this.followed = followed;
        // Before the first read: no profile, and never current once one is read.
        current = new ProfileEpoch(this, null);
    }

    /// <summary>The epochs of the profile these access tokens give, the one instance every holder of them shares.</summary>
    public static ProfileEpochs Of(IAccessTokenStore tokens) => byTokens.GetValue(tokens, held => new(token => NotificationIdentity.ProfileAsync(held, token)));

    /// <summary>Reads the profile these access tokens give and returns the epoch there is now, from the epochs every holder of them shares: kept across an await
    /// and asked <see cref="ProfileEpoch.StillAsync"/>, instead of reading the profile again and comparing.</summary>
    public static Task<ProfileEpoch> ReadAsync(IAccessTokenStore tokens, CancellationToken cancellationToken = default) => Of(tokens).FollowAsync(cancellationToken);

    /// <summary>The epoch there is now, as last read.</summary>
    public ProfileEpoch Current => current;

    /// <summary>Reads the profile and returns the epoch there is now: the same one while the profile is the same, a new one when it changed.</summary>
    public async Task<ProfileEpoch> FollowAsync(CancellationToken cancellationToken = default)
    {
        ProfileEpoch now;
        bool changed;
        await reading.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var profile = await read(cancellationToken).ConfigureAwait(false);
            changed = everRead && current.Profile != profile;
            if (!everRead || changed) current = new ProfileEpoch(this, profile);
            everRead = true;
            now = current;
        }
        finally { reading.Release(); }
        followed?.Invoke(now, changed);
        return now;
    }
}

/// <summary>One profile, from the read that found it until the read that found another: compared by identity, so an epoch that ended is never current again, even
/// when a later one has the same profile.</summary>
public sealed class ProfileEpoch
{
    private readonly ProfileEpochs owner;

    internal ProfileEpoch(ProfileEpochs owner, string? profile) { this.owner = owner; Profile = profile; }

    /// <summary>The profile; null when nothing is signed in, and nothing can be drawn or kept.</summary>
    public string? Profile { get; }

    /// <summary>Whether this is the epoch there is now, as last read. Reads nothing.</summary>
    public bool IsCurrent => owner.Current == this;

    /// <summary>Reads the profile again (a change with nothing to announce it is noticed here), then whether this is still the epoch there is now.</summary>
    // Asked of the epoch there is once the read is done, never of the one the read found: a later read can have changed it in between.
    public async Task<bool> StillAsync(CancellationToken cancellationToken = default)
    {
        await owner.FollowAsync(cancellationToken).ConfigureAwait(false);
        return IsCurrent;
    }

    /// <summary>Whether a list loaded for <paramref name="loaded"/> is this epoch's, and this is still the one there is now.</summary>
    public bool Holds(string? loaded) => IsCurrent && loaded == Profile;
}
