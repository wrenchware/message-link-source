namespace MessageLink.Presentation.Services;

/// <summary>
/// The profile <see cref="ScheduledSends"/>' two schedules run under (the hash of this device's credential to its server, which changes when it joins again), one
/// <see cref="ProfileEpoch"/> per change. An operation keeps the epoch it started under and asks it whether it is still the one there is now, so an answer for an
/// earlier profile is neither drawn nor commanded. ScheduledSends makes the one instance and hands it to the server's schedule; nothing else reads the profile for them.
/// </summary>
/// <remarks>
/// Reads go one at a time, so a later read is never overtaken by an earlier one. Every read is told to <c>followed</c> once it is done, with whether it changed the
/// epoch; the first read is the profile everything is loaded for at start, not a change.
/// </remarks>
internal sealed class ScheduledProfile
{
    private readonly Func<Task<string?>> read;
    private readonly Action<ProfileEpoch, bool> followed;
    private readonly SemaphoreSlim reading = new(1, 1);
    private bool everRead;
    private volatile ProfileEpoch current;

    public ScheduledProfile(Func<Task<string?>> read, Action<ProfileEpoch, bool> followed)
    {
        this.read = read; this.followed = followed;
        // Before the first read: no profile, and never current once one is read.
        current = new ProfileEpoch(this, null);
    }

    /// <summary>The epoch there is now, as last read.</summary>
    public ProfileEpoch Current => current;

    /// <summary>Reads the profile and returns the epoch there is now: the same one while the profile is the same, a new one when it changed.</summary>
    public async Task<ProfileEpoch> FollowAsync()
    {
        ProfileEpoch now;
        bool changed;
        await reading.WaitAsync().ConfigureAwait(false);
        try
        {
            var profile = await read().ConfigureAwait(false);
            changed = everRead && current.Profile != profile;
            if (!everRead || changed) current = new ProfileEpoch(this, profile);
            everRead = true;
            now = current;
        }
        finally { reading.Release(); }
        followed(now, changed);
        return now;
    }
}

/// <summary>One profile, from the read that found it until the read that found another: compared by identity, so an epoch that ended is never current again, even
/// when a later one has the same profile.</summary>
internal sealed class ProfileEpoch
{
    private readonly ScheduledProfile owner;

    internal ProfileEpoch(ScheduledProfile owner, string? profile) { this.owner = owner; Profile = profile; }

    /// <summary>The profile; null when nothing is signed in, and nothing can be drawn or kept.</summary>
    public string? Profile { get; }

    /// <summary>Whether this is the epoch there is now, as last read. Reads nothing.</summary>
    public bool IsCurrent => owner.Current == this;

    /// <summary>Reads the profile again (a change with nothing to announce it is noticed here), then whether this is still the epoch there is now.</summary>
    // Asked of the epoch there is once the read is done, never of the one the read found: a later read can have changed it in between.
    public async Task<bool> StillAsync()
    {
        await owner.FollowAsync().ConfigureAwait(false);
        return IsCurrent;
    }

    /// <summary>Whether a list loaded for <paramref name="loaded"/> is this epoch's, and this is still the one there is now.</summary>
    public bool Holds(string? loaded) => IsCurrent && loaded == Profile;
}
