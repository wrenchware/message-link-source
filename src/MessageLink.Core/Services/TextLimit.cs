namespace MessageLink.Core.Services;

/// <summary>
/// How every text limit a service offers is counted: a send's (<see cref="SendPermission.MaxTextLength"/>), a first message's
/// (<see cref="IFirstMessageStarter.MaxFirstMessageLength"/>) and an edit's (<see cref="MessageActionOptions.MaxEditLength"/>).
/// In UTF-8 bytes, as the helpers count (Go's <c>len</c>): held in UTF-16 units, a message of emoji passed the offer and the
/// helper refused it in its general words (#194, owner 2026-11-30).
/// </summary>
public static class TextLimit
{
    /// <summary>The limit where a service offers none, and the most any offer is held to.</summary>
    public const int Default = 65536;

    /// <summary>Whether <paramref name="text"/> is within <paramref name="max"/> UTF-8 bytes.</summary>
    public static bool Fits(string text, int max) => System.Text.Encoding.UTF8.GetByteCount(text) <= max;
}
