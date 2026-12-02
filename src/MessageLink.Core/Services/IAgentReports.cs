using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MessageLink.Core.Services;

/// <summary>
/// Reports: an agent on the home network (only Hermes) posting a plain-text message into its own thread outside a turn,
/// with a token made on the server's page. The route is neutral (<c>/v1/reports</c>) and a token picks its thread, so
/// another kind of agent would add a source kind, not a route. A report is an ordinary incoming message: unread and
/// notified, never starting a turn and never reaching another thread or a service.
/// </summary>
public interface IAgentReports
{
    /// <summary>Each Hermes profile's reports as the server's page shows them.</summary>
    IReadOnlyList<AgentReportsState> ReportsState { get; }

    /// <summary>Turns reports on for <paramref name="profile"/>, or makes a new token for it: the old one stops at
    /// once. Answers the token, which is shown once and never kept (only its hash is). <paramref name="address"/> is
    /// the address the code names (host and port), kept so a new code starts from it.</summary>
    Task<string> IssueReportTokenAsync(string profile, string? address = null, CancellationToken cancellationToken = default);

    /// <summary>Turns reports off for <paramref name="profile"/>: its token stops.</summary>
    Task TurnOffReportsAsync(string profile, CancellationToken cancellationToken = default);

    /// <summary>Where the live token <paramref name="tokenHash"/> may be used from, without counting it; null for one
    /// that isn't live. The door answers an unknown token as it answers an unknown path, before it reads a
    /// body.</summary>
    AgentReportPlace? ReportTokenPlace(byte[] tokenHash);

    /// <summary>Whether <paramref name="tokenHash"/> is a live token (<see cref="AgentReportOutcome.Ready"/>). Checks
    /// have a per-minute limit of their own and never use up the reports'.</summary>
    Task<AgentReportResult> CheckReportAsync(byte[] tokenHash, CancellationToken cancellationToken = default);

    /// <summary>Puts a report in the token's thread. <paramref name="text"/> is already cleaned
    /// (<see cref="AgentReportRules.Clean"/>).</summary>
    Task<AgentReportResult> DeliverReportAsync(byte[] tokenHash, string text, string? key, CancellationToken cancellationToken = default);

    /// <summary>Puts a file in the token's thread, as a report with an attachment and <paramref name="caption"/>
    /// (cleaned, or null) as its text. It counts as one report against the reports' limits, and is refused whole when
    /// the space kept for the agent's files can't hold it (<see cref="AgentReportOutcome.SpaceFull"/>, with a line in
    /// the thread naming it).</summary>
    Task<AgentReportResult> DeliverFileAsync(byte[] tokenHash, AgentReportFile file, string? caption, string? key, CancellationToken cancellationToken = default);

    /// <summary>A file the user sent the token's thread, for the agent to fetch (<c>ml-report --get</c>); null for a
    /// token that isn't live, an id it doesn't own, and every file the agent sent itself, so the door answers all of
    /// them as it answers an unknown path. Each answer is logged.</summary>
    Task<AgentReportFile?> ReadSentFileAsync(byte[] tokenHash, string fileId, CancellationToken cancellationToken = default);

    /// <summary>A request with this token was refused before it reached the thread (<c>address</c>: not from the home
    /// network; <c>device</c>: not from the tailnet device it is tied to), for the page's line.</summary>
    void ReportRefused(byte[] tokenHash, string reason);

    /// <summary>A setup code for <paramref name="profile"/> (setup in one command): works once, for
    /// <see cref="AgentReportRules.SetupLifetime"/>, and replaces any earlier one for the profile. Answers the code,
    /// shown once and never kept (only its hash is), and its id for the page's live view.</summary>
    AgentSetupIssue IssueSetupCode(string profile);

    /// <summary>Whether a setup code can be used, without using it up: a pending code, or one already used (so a setup
    /// whose answer was lost can finish). Probes have a small allowance per code.</summary>
    AgentSetupResult ProbeSetupCode(byte[] codeHash);

    /// <summary>Uses a setup code: the profile's token becomes the one whose hash is <paramref name="tokenHash"/>, made
    /// where Hermes runs, with <paramref name="address"/> (how Hermes reaches the server) and <paramref name="peer"/>
    /// (where the server saw the request come from) kept beside it. The same code with the same token's hash again is
    /// the same setup, done; with another hash it was already used. Nothing changes unless the token is saved.
    /// <paramref name="place"/> is where the token will be taken from: a setup through the tailnet door ties it to that
    /// device (<see cref="AgentReportPlace"/>).</summary>
    /// <remarks>An add code (<see cref="IssueAddCode"/>) also needs <paramref name="add"/>: the profile is added with
    /// that key, at the first Hermes address that answers with it, before its token is saved. When none does, nothing
    /// changes and the code keeps waiting.</remarks>
    Task<AgentSetupResult> RedeemSetupCodeAsync(byte[] codeHash, byte[] tokenHash, string address, string? peer, CancellationToken cancellationToken = default,
        AgentAddRequest? add = null, AgentReportPlace? place = null);

    /// <summary>Where the setup code <paramref name="id"/> of <paramref name="profile"/> stands, for the page that
    /// shows its command; null for an id not issued.</summary>
    AgentSetupState? SetupState(string profile, string id);

    /// <summary>
    /// A setup code that adds <paramref name="profile"/>, not set up here yet, as an assistant (add an assistant in one
    /// command): the command makes or reads its API key where Hermes runs, sends it with the code, and turns reports on
    /// in the same run. Works once, for <see cref="AgentReportRules.SetupLifetime"/>, and replaces any earlier code for
    /// that name. <paramref name="title"/> names its conversation (blank or null: the profile's own name). Throws
    /// <see cref="ArgumentException"/> with a sentence for a person for a name that can't be added.
    /// </summary>
    AgentSetupIssue IssueAddCode(string profile, string? title);
}

/// <summary>What an add code's command sends besides the report token: the profile's API key, and where the server
/// might reach Hermes (each <c>host:port</c>, tried after any address already saved), with <paramref name="PeerPort"/>
/// the port to try at the address the request came from, when Hermes is reached there.</summary>
public sealed record AgentAddRequest(string Key, IReadOnlyList<string> Addresses, int? PeerPort)
{
    // The key never reaches a string: a log line, debugger view or exception that prints the record shows the rest.
    public override string ToString() => $"AgentAddRequest {{ Addresses = {Addresses.Count}, PeerPort = {PeerPort} }}";
}

/// <summary>A setup code as issued: the code (shown once), its one-way id and when it stops working.</summary>
public sealed record AgentSetupIssue(string Code, string Id, DateTimeOffset Expires);

/// <summary><c>HermesRefused</c>: an add code's key didn't work at any address tried, so nothing changed
/// (<see cref="AgentSetupResult.Problem"/> says how).</summary>
public enum AgentSetupOutcome { Ready, Done, AlreadyUsed, Unknown, Limited, Unavailable, HermesRefused }

/// <summary>What a probe or a use of a setup code came to. <paramref name="Tag"/> is the code's id when it was known.
/// <paramref name="Problem"/>, for <see cref="AgentSetupOutcome.HermesRefused"/>: <c>unreachable</c>,
/// <c>key_rejected</c>, <c>no_profile</c>, <c>error</c> (Hermes answered with an error) or <c>saved_unreachable</c>
/// (nothing answered at the address the other assistants use), and <paramref name="Tried"/> the addresses tried.
/// <paramref name="Hermes"/>, for a done add: the address the server reaches Hermes at.</summary>
public sealed record AgentSetupResult(AgentSetupOutcome Outcome, TimeSpan? RetryAfter = null, string? Tag = null, string? Problem = null,
    IReadOnlyList<string>? Tried = null, string? Hermes = null);

public enum AgentSetupPhase { Waiting, Done, Expired, Replaced }

/// <summary>A setup code's state on the page: waiting until <paramref name="Expires"/>, or done at
/// <paramref name="At"/> with the address Hermes uses and the address the server saw it come from. While an add code
/// waits, <paramref name="Problem"/> is why its last use didn't add the profile, with <paramref name="Tried"/>; once
/// done, <paramref name="Hermes"/> is where the server reaches Hermes.</summary>
public sealed record AgentSetupState(AgentSetupPhase Phase, DateTimeOffset? Expires = null, DateTimeOffset? At = null, string? Address = null, string? From = null,
    string? Problem = null, IReadOnlyList<string>? Tried = null, string? Hermes = null);

/// <summary><c>SpaceFull</c>: a file the space kept for the agent's files can't hold (nothing old is removed to make
/// room).</summary>
public enum AgentReportOutcome { Delivered, Duplicate, KeyReused, Unknown, Limited, Unavailable, Ready, SpaceFull }

/// <summary>A file posted with a report token: its name as kept (<see cref="AgentReportRules.FileName"/>), its type and
/// its bytes (1 to <see cref="AgentReportRules.MaxFileBytes"/>).</summary>
public sealed record AgentReportFile(string Name, string MimeType, byte[] Bytes)
{
    public override string ToString() => $"AgentReportFile {{ MimeType = {MimeType}, Length = {Bytes.Length} }}";
}

/// <summary>
/// Where a report token may be used from. One set up in one command through the server's tailnet door is tied to the
/// tailnet device the command ran on, and is taken from that device alone, through the door. Every other token (set up
/// from the home network or the server's own PC, or by hand) is taken from the home network only, never through the
/// door. The tie is kept with the token when the setup came through the door (<see cref="Of"/>), never guessed from an
/// address: the home network can hold Tailscale's IPv6 range too (a host running Tailscale itself), so a token saved
/// before the tie, with no device kept, stays a home one.
/// </summary>
public abstract record AgentReportPlace
{
    private AgentReportPlace() { }

    /// <summary>The home network, or the server's own PC.</summary>
    public sealed record Home : AgentReportPlace
    {
        public static Home Network { get; } = new();
    }

    /// <summary>One of the server's owner's devices on the tailnet, by its tailnet addresses: every one Tailscale gives
    /// it, IPv4 and IPv6, as far as the door said.</summary>
    public sealed record TailnetDevice(IReadOnlyList<System.Net.IPAddress> Addresses) : AgentReportPlace;

    /// <summary>The place of a token whose kept device addresses are <paramref name="device"/>: none, a home
    /// one.</summary>
    public static AgentReportPlace Of(IReadOnlyList<string>? device)
    {
        System.Net.IPAddress[] addresses = [.. (device ?? []).Select(text => System.Net.IPAddress.TryParse(text, out var address) ? address : null)
            .OfType<System.Net.IPAddress>().Where(TailnetAddresses.Contains)];
        return addresses.Length > 0 ? new TailnetDevice(addresses) : Home.Network;
    }

    /// <summary>Whether a token tied here is taken from <paramref name="from"/>.</summary>
    public bool Takes(AgentReportPlace from) => (this, from) switch
    {
        (Home, Home) => true,
        (TailnetDevice tied, TailnetDevice asking) => asking.Addresses.Any(address => tied.Addresses.Contains(address)),
        _ => false,
    };
}

/// <summary>What a report or a check came to. <paramref name="Tag"/> is the token's one-way log tag when the token was
/// known.</summary>
public sealed record AgentReportResult(AgentReportOutcome Outcome, string? MessageId = null, TimeSpan? RetryAfter = null, string? Tag = null);

/// <summary>One profile's reports: on or off, since when, the last refusal the page should say (<c>address</c>: not
/// from the home network; <c>device</c>: not from the tailnet device the code is tied to), if any, the address the
/// current code names, when the last report arrived, for a code set up in one command, the address the setup came from
/// as the server saw it, and where the code is taken from (<see cref="AgentReportPlace"/>; null while off).</summary>
public sealed record AgentReportsState(string Profile, bool On, DateTimeOffset? Since = null, string? LastRefusal = null, DateTimeOffset? LastRefusalAt = null,
    string? Address = null, DateTimeOffset? LastReportAt = null, string? SetupFrom = null, AgentReportPlace? Place = null);

/// <summary>The wire rules of a report (docs/research/hermes-reports-plan.md, section 5): the token, the text and the
/// idempotency key.</summary>
public static class AgentReportRules
{
    public const string TokenPrefix = "mlr1_", SetupPrefix = "mls1_";
    public const int MaxBodyBytes = 16 * 1024, MaxChars = 8000, MaxKeyLength = 64;
    /// <summary>A file's limit, and the longest name kept.</summary>
    public const long MaxFileBytes = 100L * 1024 * 1024;
    public const int MaxFileNameLength = 200;

    /// <summary>
    /// A file's name as kept and shown: the last part of any path, cleaned as a report's text is (no control or
    /// bidirectional characters, so a name can't turn round how its extension reads), with the characters Windows can't
    /// save a name with replaced, cut to <see cref="MaxFileNameLength"/> keeping its extension; "file" when nothing is
    /// left.
    /// </summary>
    public static string FileName(string? name)
    {
        var last = (name ?? "").Replace('\\', '/');
        last = last[(last.LastIndexOf('/') + 1)..];
        var kept = new StringBuilder(last.Length);
        // Cleaned first (a lone carriage return becomes a newline there), then on one line, without the marks that set
        // a direction either.
        foreach (var c in Clean(last).Replace('\n', ' ').Replace('\t', ' '))
            if (c is not ((char)0x061C or (char)0x200E or (char)0x200F)) kept.Append(c is ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c);
        var cleaned = kept.ToString().Trim().TrimEnd('.').Trim();
        if (cleaned.Length > MaxFileNameLength)
        {
            var dot = cleaned.LastIndexOf('.');
            var extension = dot > 0 && cleaned.Length - dot <= 16 ? cleaned[dot..] : "";
            var stem = cleaned[..(MaxFileNameLength - extension.Length)];
            if (char.IsHighSurrogate(stem[^1])) stem = stem[..^1];
            cleaned = stem + extension;
        }
        return cleaned is "" or "." or ".." ? "file" : cleaned;
    }

    /// <summary>A file's type as kept: a well-formed <c>type/subtype</c> in lowercase, without parameters; else
    /// <c>application/octet-stream</c>.</summary>
    public static string FileType(string? type)
    {
        var bare = (type ?? "").Split(';')[0].Trim().ToLowerInvariant();
        var slash = bare.IndexOf('/');
        return slash > 0 && slash < bare.Length - 1 && bare.Length <= 127 && bare.IndexOf('/', slash + 1) < 0
            && bare.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '+' or '-' or '_') ? bare : "application/octet-stream";
    }
    public static readonly TimeSpan KeyWindow = TimeSpan.FromHours(24);
    /// <summary>How long a setup code works (setup in one command).</summary>
    public static readonly TimeSpan SetupLifetime = TimeSpan.FromMinutes(10);

    /// <summary>A new token: <c>mlr1_</c> and 32 random bytes as 43 base64url characters.</summary>
    public static string NewToken() => TokenPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));

    public static bool WellFormedToken(string? token) => WellFormed(token, TokenPrefix);

    /// <summary>A new setup code: <c>mls1_</c> and 32 random bytes as 43 base64url characters.</summary>
    public static string NewSetupCode() => SetupPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));

    public static bool WellFormedSetupCode(string? code) => WellFormed(code, SetupPrefix);

    private static bool WellFormed(string? value, string prefix) =>
        value is { Length: 48 } && value.StartsWith(prefix, StringComparison.Ordinal) && value.AsSpan(prefix.Length).IndexOfAnyExcept(Base64UrlChars) < 0;

    /// <summary>What the server keeps of a token and finds it by: no comparison ever depends on the secret
    /// itself.</summary>
    public static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    /// <summary>A token's one-way tag for logs: 8 hex characters of a second, domain-separated hash. Made from the
    /// token's hash, so a token made where Hermes runs, which the server only ever sees hashed, has the same tag on
    /// both sides.</summary>
    public static string Tag(string token) => TagOfHash(Hash(token));

    public static string TagOfHash(byte[] hash) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("message-link report tag\n" + Convert.ToHexStringLower(hash))))[..8];

    /// <summary>A setup code's one-way id, for logs and the page's live view.</summary>
    public static string SetupTag(byte[] codeHash) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("message-link setup tag\n" + Convert.ToHexStringLower(codeHash))))[..8];

    public static bool ValidKey(string? key) =>
        key is { Length: > 0 and <= MaxKeyLength } && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    /// <summary>
    /// The text as kept: control characters other than newline and tab removed, and the bidirectional controls
    /// (U+202A-U+202E, U+2066-U+2069) so a report cannot turn round how an address or a name reads; carriage returns
    /// become newlines; trimmed. A report is 1 to <see cref="MaxChars"/> of these.
    /// </summary>
    public static string Clean(string text)
    {
        var kept = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r') { if (i + 1 >= text.Length || text[i + 1] != '\n') kept.Append('\n'); continue; }
            if (c is '\n' or '\t') { kept.Append(c); continue; }
            if (char.IsControl(c) || c is >= '‪' and <= '‮' or >= '⁦' and <= '⁩') continue;
            kept.Append(c);
        }
        return kept.ToString().Trim();
    }

    /// <summary>The SHA-256 of the cleaned text, which a reused key is compared by.</summary>
    public static string Digest(string cleaned) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(cleaned)));

    private static readonly System.Buffers.SearchValues<char> Base64UrlChars =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");

    internal static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// The connection code the server's page shows once: <c>mlrc1.</c> and the base64url (no padding) of a JSON object with
/// <c>v</c> (1), <c>url</c> (the report route), <c>sha256</c> (the server certificate's fingerprint, which the client
/// pins before sending a byte) and <c>token</c>. It names no profile or thread: the token alone picks the thread.
/// </summary>
public static class AgentReportCode
{
    public const string Prefix = "mlrc1.";
    public const string Path = "/v1/reports";

    public static string Build(Uri url, string sha256, string token)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["v"] = 1, ["url"] = url.AbsoluteUri, ["sha256"] = sha256, ["token"] = token });
        return Prefix + AgentReportRules.Base64Url(json);
    }

    /// <summary>The report address for a host and port as typed on the page (<c>192.168.1.20:8787</c>,
    /// <c>messages-server:8787</c>); null when it isn't one.</summary>
    public static Uri? Url(string? hostAndPort)
    {
        if (string.IsNullOrWhiteSpace(hostAndPort)) return null;
        var typed = hostAndPort.Trim();
        if (typed.Contains("://", StringComparison.Ordinal)) typed = typed[(typed.IndexOf("://", StringComparison.Ordinal) + 3)..];
        typed = typed.TrimEnd('/');
        if (typed.Length == 0 || typed.IndexOfAny(['/', '?', '#', '@', ' ']) >= 0) return null;
        return Uri.TryCreate("https://" + typed + Path, UriKind.Absolute, out var url) && Valid(url) ? url : null;
    }

    /// <summary>A code read as a client must read it: everything checked before connecting; null for any code that
    /// breaks a rule.</summary>
    public static (Uri Url, string Sha256, string Token)? Read(string? code)
    {
        if (code is null || !code.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var data = code[Prefix.Length..];
        if (data.Length == 0 || data.Contains('=') || data.AsSpan().IndexOfAnyExcept(Base64Chars) >= 0) return null;
        byte[] json;
        try { json = Convert.FromBase64String(data.Replace('-', '+').Replace('_', '/') + new string('=', (4 - data.Length % 4) % 4)); }
        catch (FormatException) { return null; }
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version != 1 || v.GetRawText() != "1") return null;
            if (!root.TryGetProperty("url", out var u) || u.ValueKind != JsonValueKind.String || !Uri.TryCreate(u.GetString(), UriKind.Absolute, out var url) || !Valid(url)) return null;
            if (!root.TryGetProperty("sha256", out var s) || s.ValueKind != JsonValueKind.String || s.GetString() is not { Length: 64 } sha
                || !sha.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')) return null;
            if (!root.TryGetProperty("token", out var t) || t.ValueKind != JsonValueKind.String || !AgentReportRules.WellFormedToken(t.GetString())) return null;
            return (url, sha, t.GetString()!);
        }
        catch (JsonException) { return null; }
    }

    // https, a host, an optional port, the exact path, and no userinfo, query or fragment.
    private static bool Valid(Uri url) =>
        url.Scheme == Uri.UriSchemeHttps && url.Host.Length > 0 && url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0
        && url.AbsolutePath == Path && !url.OriginalString.EndsWith('?') && !url.OriginalString.EndsWith('#');

    private static readonly System.Buffers.SearchValues<char> Base64Chars =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");
}
