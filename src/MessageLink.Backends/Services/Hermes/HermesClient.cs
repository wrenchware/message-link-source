using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MessageLink.App.Services.Hermes;

/// <summary>Why a request to Hermes did not go through, in the words the thread's note and the logs use.</summary>
public enum HermesFailure
{
    /// <summary>Nothing answered at the address, or the connection broke before Hermes said anything.</summary>
    Unreachable,
    /// <summary>401 or 403: the profile's key was refused. Not retried until the key changes.</summary>
    KeyRejected,
    /// <summary>404 at <c>/v1/models</c> or the runs route: no such profile at this address.</summary>
    NoProfile,
    /// <summary>429: Hermes is at its limit of concurrent runs.</summary>
    Busy,
    /// <summary>409: the session is held by another of Hermes's own clients, or a turn is already being
    /// admitted.</summary>
    Conflict,
    /// <summary>400: Hermes refused what was sent (an unsupported attachment, a malformed body).</summary>
    Refused,
    /// <summary>5xx, or an answer that is not what the API documents.</summary>
    ServerError,
    /// <summary>The request may have reached Hermes: the connection broke after it was sent, or no answer came in time.
    /// Never resent by itself.</summary>
    Unknown,
}

public sealed class HermesException(HermesFailure failure, string code) : Exception("hermes " + code)
{
    public HermesFailure Failure { get; } = failure;
    /// <summary>A fixed word for the logs: the HTTP status class or Hermes's own error code when it is a plain
    /// identifier.</summary>
    public string Code { get; } = code;
}

/// <summary>One event of a run, with <see cref="Seq"/>, Hermes's number for it (the resume point), or -1 for one Hermes
/// didn't number.</summary>
public abstract record HermesStreamEvent
{
    public long Seq { get; init; } = -1;
}
/// <summary>More of the reply's words (<c>message.delta</c>).</summary>
public sealed record HermesDelta(string Text) : HermesStreamEvent;
/// <summary>Hermes is using a tool; the short words to show while it works (<c>tool.started</c>), or empty once it
/// finished (<c>tool.completed</c>).</summary>
public sealed record HermesProgress(string Status) : HermesStreamEvent;
/// <summary>
/// The run ended. <see cref="Reason"/>: <c>stop</c> (completed), <c>partial</c> (it ended without finishing, with no
/// error: a length limit, an iteration budget), <c>error</c> (with <see cref="Error"/>, Hermes's code when it is a
/// known one), <c>cancelled</c> (stopped), <c>restarted</c> (Hermes shut down or restarted under it) or <c>lost</c>
/// (Hermes has dropped the run, or no end came in time). <see cref="ProviderStatus"/>: the HTTP status the model's
/// provider answered, when a failed run's error names one (<c>HTTP 400: ...</c>); the only part of that summary ever
/// kept. <see cref="Output"/>: the whole reply as Hermes kept it, when it says. <see cref="Session"/>: the session
/// Hermes ran it in, when it says.
/// </summary>
public sealed record HermesFinished(string Reason, string? Error = null, int? ProviderStatus = null, string? Output = null, string? Session = null) : HermesStreamEvent;
/// <summary>
/// Hermes holds a command for approval and waits (<c>approval.request</c>): answered at <c>runs/{RunId}/approval</c>
/// with <see cref="RequestId"/> (its <c>prompt_id</c>) and <see cref="Generation"/>. <see cref="Command"/> and
/// <see cref="Description"/> are Hermes's words with its secrets already redacted; <see cref="Wait"/> is how long
/// Hermes said it waits (null: it didn't say); <see cref="Advised"/>: Hermes's own safety check advised against it.
/// <see cref="Cut"/>: the command was longer than is kept, or had characters that don't show, so it may only be denied:
/// approving would run what nobody saw.
/// </summary>
public sealed record HermesApprovalRequest(string RunId, string RequestId, long? Generation, string Command, string? Description, TimeSpan? Wait, bool Advised,
    bool Cut = false) : HermesStreamEvent;
/// <summary>Hermes stopped waiting on a held command (<c>approval.settled</c>): answered somewhere, timed out, or the
/// run moved on.</summary>
public sealed record HermesApprovalSettled(string RequestId) : HermesStreamEvent;
/// <summary>Some of the run's events are gone (<c>replay.truncated</c>): the words so far are incomplete, and the end's
/// whole output replaces them.</summary>
public sealed record HermesEventsGap : HermesStreamEvent;
/// <summary>Hermes keeps none of the run's events (its buffer went, or Hermes restarted): only the run's status can say
/// how it stands.</summary>
public sealed record HermesEventsGone : HermesStreamEvent;

/// <summary>
/// A run as <c>GET /v1/runs/{id}</c> reports it. <see cref="Status"/>: <c>queued</c>, <c>running</c>,
/// <c>waiting_for_approval</c>, <c>unknown</c> (Hermes lost the run in a crash: it blocks the session until resolved),
/// <c>completed</c>, <c>failed</c> or <c>cancelled</c>. <see cref="Output"/>: the whole reply once it ended.
/// <see cref="AdmissionId"/> and <see cref="Generation"/> resolve an unknown one. <see cref="Pending"/>: the commands
/// Hermes holds for it now.
/// </summary>
public sealed record HermesRunStatus(string Status, string Output, string? Session, string? AdmissionId, long? Generation, IReadOnlyList<HermesApprovalRequest> Pending)
{
    public bool Ended => Status is "completed" or "failed" or "cancelled";
}

/// <summary>
/// Hermes Agent's API server, as docs/PROVIDERS.md (Hermes) records it: each profile at its own route on one port
/// (<c>/v1/...</c> for the default profile, <c>/p/&lt;profile&gt;/v1/...</c> for the others when Hermes multiplexes
/// them), each with its own <c>API_SERVER_KEY</c> as a bearer token. A thread keeps one Hermes session; each turn is a
/// run (<c>POST /v1/runs</c>) in it with only the new message, which Hermes admits durably and runs whether or not
/// anyone reads its events, so a reply outlives a broken connection or a restart of this server. Never logs or throws
/// with a key, a body or a reply in it.
/// </summary>
public sealed class HermesClient(HttpClient http)
{
    public const string DefaultProfile = "default";
    public const string IdempotencyHeader = "Idempotency-Key";

    /// <summary>A profile name Hermes accepts as a directory and a route segment, and the only shapes kept in a chat
    /// id.</summary>
    public static bool ValidProfile(string? name) => name is { Length: > 0 and <= 64 }
        && char.IsAsciiLetterOrDigit(name[0]) && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_');

    /// <summary>The address as typed, made a base: http or https only, no query, no fragment, no trailing
    /// slash.</summary>
    public static Uri? ParseBase(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal)) trimmed = "http://" + trimmed;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || !string.IsNullOrEmpty(uri.UserInfo)) return null;
        var path = uri.AbsolutePath.TrimEnd('/');
        // An address copied with the API's own suffix still names the same server.
        if (path.EndsWith("/v1", StringComparison.Ordinal)) path = path[..^3];
        return new UriBuilder(uri) { Path = path.Length == 0 ? "/" : path + "/" }.Uri;
    }

    public static Uri Route(Uri baseAddress, string profile, string path) =>
        new(baseAddress, (profile == DefaultProfile ? "" : "p/" + profile + "/") + "v1/" + path);

    private static Uri RunRoute(Uri baseAddress, string profile, string runId, string tail = "") =>
        Route(baseAddress, profile, "runs/" + Uri.EscapeDataString(runId) + tail);

    /// <summary>
    /// Asks the profile's <c>/v1/models</c>, which needs its key and names the profile's model: the thread's title when
    /// Hermes gives one. Returns that name (or null when the list was empty) or throws <see cref="HermesException"/>.
    /// </summary>
    public async Task<string?> ProbeAsync(Uri baseAddress, string profile, string key, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, Route(baseAddress, profile, "models"), key);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        await ThrowUnlessOkAsync(response, cancellationToken).ConfigureAwait(false);
        try
        {
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var first = (root?["data"] as JsonArray)?.FirstOrDefault();
            return first?["id"]?.GetValue<string>() is { Length: > 0 and <= 100 } id && !HasHidden(id) ? id : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            throw new HermesException(HermesFailure.ServerError, "models_shape");
        }
    }

    /// <summary>
    /// Starts one turn in the profile's session (<c>POST /v1/runs</c>) and answers its run id once Hermes admitted it.
    /// <paramref name="images"/> are data URLs of pictures only, the one kind of file Hermes takes.
    /// <paramref name="idempotencyKey"/> makes a repeat of the same start answer the same run, for as long as Hermes
    /// keeps its keys (<see cref="DurableKeysAsync"/>). Throws <see cref="HermesException"/> when Hermes refuses the
    /// turn.
    /// </summary>
    public async Task<string> StartRunAsync(Uri baseAddress, string profile, string key, string sessionId, string? text, IReadOnlyList<string> images,
        string idempotencyKey, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, Route(baseAddress, profile, "runs"), key);
        request.Headers.Add(IdempotencyHeader, idempotencyKey);
        request.Content = new StringContent(RunBody(sessionId, text, images), Encoding.UTF8, "application/json");
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        await ThrowUnlessOkAsync(response, cancellationToken).ConfigureAwait(false);
        string body;
        try { body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false); }
        // Hermes answered, then the connection broke before the run's id arrived: admitted, but not knowably.
        catch (Exception exception) when (exception is HttpRequestException or IOException) { throw new HermesException(HermesFailure.Unknown, "broken"); }
        try
        {
            return Id(Text((JsonNode.Parse(body) as JsonObject)?["run_id"])) ?? throw new HermesException(HermesFailure.Unknown, "run_shape");
        }
        catch (JsonException) { throw new HermesException(HermesFailure.Unknown, "run_shape"); }
    }

    /// <summary>
    /// Whether Hermes keeps idempotency keys across its own restarts (<c>/v1/capabilities</c>,
    /// <c>features.runs_idempotency.durable</c>): only then is a start whose answer was lost asked again with its key.
    /// False when Hermes doesn't say, or can't be asked.
    /// </summary>
    public async Task<bool> DurableKeysAsync(Uri baseAddress, string profile, string key, CancellationToken cancellationToken)
    {
        try
        {
            using var request = Request(HttpMethod.Get, Route(baseAddress, profile, "capabilities"), key);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            return root?["features"]?["runs_idempotency"]?["durable"] is JsonValue durable && durable.TryGetValue<bool>(out var yes) && yes;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or FormatException or IOException
            or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>
    /// The run's events after <paramref name="after"/> (<c>GET /v1/runs/{id}/events</c>, resumed from
    /// <c>Last-Event-ID</c>), until its end. Ends early when the connection breaks or says nothing for
    /// <paramref name="idle"/> (Hermes writes a keepalive every ten quiet seconds); <see cref="HermesEventsGone"/> when
    /// Hermes has dropped them. Throws <see cref="HermesException"/> for any other refusal.
    /// </summary>
    public async IAsyncEnumerable<HermesStreamEvent> RunEventsAsync(Uri baseAddress, string profile, string key, string runId, long after, TimeSpan idle,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        quiet.CancelAfter(idle);
        using var request = Request(HttpMethod.Get, RunRoute(baseAddress, profile, runId, "/events"), key);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (after >= 0) request.Headers.Add("Last-Event-ID", after.ToString(System.Globalization.CultureInfo.InvariantCulture));
        HttpResponseMessage? response = null;
        try { response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, quiet.Token).ConfigureAwait(false); }
        // Nothing to read now, whether or not the request got there: the caller asks the run's status next.
        catch (HermesException exception) when (exception.Failure is HermesFailure.Unreachable or HermesFailure.Unknown) { }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        if (response is null) yield break;
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound) { yield return new HermesEventsGone(); yield break; }
            await ThrowUnlessOkAsync(response, quiet.Token).ConfigureAwait(false);
            Stream stream;
            try { stream = await response.Content.ReadAsStreamAsync(quiet.Token).ConfigureAwait(false); }
            catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested) { yield break; }
            await foreach (var piece in ReadEventsAsync(stream, runId, () => quiet.CancelAfter(idle), quiet.Token).ConfigureAwait(false)) yield return piece;
        }
    }

    /// <summary>The events of a run's stream, ending after its end (<see cref="HermesFinished"/>) or when the stream
    /// does. <paramref name="heard"/>: told of each line, comments too.</summary>
    internal static async IAsyncEnumerable<HermesStreamEvent> ReadEventsAsync(Stream stream, string runId, Action? heard, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(new CappedStream(stream, MaxReplyBytes), Encoding.UTF8);
        long? id = null;
        var data = new StringBuilder();
        while (true)
        {
            string? line;
            // A read cut short by the quiet bound ends the stream as a broken connection does; the caller's own cancel
            // still throws.
            try { line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is HttpRequestException or IOException) { line = null; }
            catch (OperationCanceledException) when (heard is not null) { line = null; }
            if (line is null) yield break;
            heard?.Invoke();
            if (line.Length == 0)
            {
                // A blank line ends one event.
                if (data.Length > 0 && ParseRunEvent(data.ToString(), runId) is { } parsed)
                {
                    var numbered = parsed with { Seq = id ?? parsed.Seq };
                    yield return numbered;
                    if (numbered is HermesFinished) yield break;
                }
                id = null; data.Clear();
                continue;
            }
            if (line[0] == ':') continue; // ": open", ": keepalive" every ten quiet seconds, ": stream closed"
            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..].TrimStart(' ');
            if (field == "id") id = long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seq) ? seq : null;
            else if (field == "data")
            {
                if (data.Length + value.Length > MaxEventChars) yield break; // one event larger than any reply: taken as a broken stream
                if (data.Length > 0) data.Append('\n');
                data.Append(value);
            }
        }
    }

    /// <summary>
    /// How the run stands now (<c>GET /v1/runs/{id}</c>), kept by Hermes for the session's life. Null when Hermes has
    /// no such run. Throws <see cref="HermesException"/> when it can't say.
    /// </summary>
    public async Task<HermesRunStatus?> RunStatusAsync(Uri baseAddress, string profile, string key, string runId, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, RunRoute(baseAddress, profile, runId), key);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await ThrowUnlessOkAsync(response, cancellationToken).ConfigureAwait(false);
        try
        {
            var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)) as JsonObject
                ?? throw new HermesException(HermesFailure.ServerError, "run_shape");
            var status = Text(json["status"]) is { Length: > 0 and <= 40 } word && word.All(c => char.IsAsciiLetterLower(c) || c == '_') ? word
                : throw new HermesException(HermesFailure.ServerError, "run_shape");
            var pending = (json["pending_controls"] as JsonArray ?? []).OfType<JsonObject>().Where(c => Text(c["kind"]) == "approval")
                .Select(c => Approval(c, runId)).OfType<HermesApprovalRequest>().ToArray();
            long? generation = json["execution_generation"] is JsonValue g && g.TryGetValue<long>(out var number) ? number : null;
            return new(status, Text(json["output"]) ?? "", Session(Text(json["session_id"])), Id(Text(json["admission_id"])), generation, pending);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            throw new HermesException(HermesFailure.ServerError, "run_shape");
        }
    }

    /// <summary>
    /// Asks Hermes to stop the run (<c>POST /v1/runs/{id}/stop</c>). Hermes answers <c>stopping</c> and the run ends
    /// <c>cancelled</c>, which its events or its status then say; a run that already ended is left as it ended. Throws
    /// <see cref="HermesException"/> when Hermes refused or couldn't be asked.
    /// </summary>
    public async Task StopRunAsync(Uri baseAddress, string profile, string key, string runId, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, RunRoute(baseAddress, profile, runId, "/stop"), key);
        request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        await ThrowUnlessOkAsync(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Closes a run Hermes left <c>unknown</c> after a crash, which otherwise holds every later turn in the session
    /// (<c>POST /v1/runs/{id}/resolve-unknown</c>, with exactly the admission and generation its status names). Hermes
    /// reruns nothing; the turn ends as interrupted. Throws <see cref="HermesException"/>.
    /// </summary>
    public async Task ResolveUnknownAsync(Uri baseAddress, string profile, string key, string runId, string admissionId, long generation, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, RunRoute(baseAddress, profile, runId, "/resolve-unknown"), key);
        request.Content = new StringContent(new JsonObject { ["admission_id"] = admissionId, ["execution_generation"] = generation }.ToJsonString(), Encoding.UTF8,
            "application/json");
        // Its answer echoes the turn's own input: read for its status only, and dropped.
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        await ThrowUnlessOkAsync(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the session's latest turn ran a tool, from Hermes's own record of the session
    /// (<c>GET /api/sessions/{id}/messages</c>): a row with tool calls or a tool result after the last user row. Hermes
    /// saves a tool call's row before it runs the tool (agent/turn_tool_round.py, v0.23.2), so false means none ran.
    /// Null when Hermes couldn't say: no answer, an error, or no user row. Reads roles and tool fields only; nothing is
    /// kept.
    /// </summary>
    public async Task<bool?> LatestTurnRanToolsAsync(Uri baseAddress, string profile, string key, string sessionId, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var path = (profile == DefaultProfile ? "" : "p/" + profile + "/") + "api/sessions/" + Uri.EscapeDataString(sessionId) + "/messages?order=latest&limit=50";
        using var request = Request(HttpMethod.Get, new Uri(baseAddress, path), key);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            if (JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false))?["data"] is not JsonArray data) return null;
            // Oldest first by Hermes's row ids, whatever order the page came in; without an id on every row, a page
            // Hermes didn't number can't be read.
            var rows = data.OfType<JsonObject>().ToArray();
            var ids = rows.Select(r => r["id"] is JsonValue id && id.TryGetValue<long>(out var n) ? n : (long?)null).ToArray();
            if (rows.Length != data.Count || ids.Any(id => id is null)) return null;
            rows = [.. rows.Zip(ids).OrderBy(r => r.Second).Select(r => r.First)];
            var user = Array.FindLastIndex(rows, r => Text(r["role"]) == "user");
            if (user < 0) return null;
            return rows.Skip(user + 1).Any(r => Text(r["role"]) == "tool" || r["tool_calls"] is JsonArray { Count: > 0 } || Text(r["tool_call_id"]) is { Length: > 0 }
                || Text(r["tool_calls"]) is { Length: > 2 });
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or InvalidOperationException or FormatException or IOException
            or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Answers a held command (<see cref="HermesApprovalRequest"/>): <c>once</c> or <c>deny</c>, never <c>session</c>
    /// or <c>always</c>. True when this answer settled it; false when Hermes had stopped waiting (answered elsewhere,
    /// timed out, or the turn ended). Throws <see cref="HermesException"/> otherwise, with
    /// <see cref="HermesFailure.Unknown"/> when the answer may have reached Hermes.
    /// </summary>
    public async Task<bool> AnswerApprovalAsync(Uri baseAddress, string profile, string key, HermesApprovalRequest held, bool approve, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Post, RunRoute(baseAddress, profile, held.RunId, "/approval"), key);
        request.Content = new StringContent(ApprovalBody(held, approve), Encoding.UTF8, "application/json");
        using var response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
        // 409: not pending any more (approval_not_pending, approval_not_active, stale_generation); 404: the run is
        // gone. Both say Hermes stopped waiting.
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound) return false;
        await ThrowUnlessOkAsync(response, cancellationToken).ConfigureAwait(false);
        try
        {
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)) as JsonObject;
            // {"status": "resolved" | "already_resolved"} under session authority, which every Hermes since v0.23.1
            // runs.
            if (root?["status"] is JsonValue status && status.TryGetValue<string>(out var word)) return word == "resolved";
            throw new HermesException(HermesFailure.ServerError, "approval_shape");
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            throw new HermesException(HermesFailure.ServerError, "approval_shape");
        }
    }

    // Exactly the fields Hermes's session authority accepts (request_id, execution_generation, choice): it refuses any
    // other set.
    internal static string ApprovalBody(HermesApprovalRequest held, bool approve)
    {
        var body = new JsonObject { ["request_id"] = held.RequestId };
        if (held.Generation is { } generation) body["execution_generation"] = generation;
        body["choice"] = approve ? "once" : "deny";
        return body.ToJsonString();
    }

    // A reply's whole stream and any one event in it. Far above a real reply; an address that answers without end ends
    // the read, not the server.
    internal const long MaxReplyBytes = 64L * 1024 * 1024;
    internal const int MaxEventChars = 4 * 1024 * 1024;

    // Reads at most a fixed number of bytes, then fails as a broken connection does (IOException), which
    // ReadEventsAsync treats as cut off.
    internal sealed class CappedStream(Stream inner, long limit) : Stream
    {
        private long left = limit;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Take(inner.Read(buffer, offset, Room(count)));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Take(await inner.ReadAsync(buffer[..Room(buffer.Length)], cancellationToken).ConfigureAwait(false));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        private int Room(int count) => count == 0 ? 0 : left > 0 ? (int)Math.Min(count, left) : throw new IOException("reply_too_large");
        private int Take(int read) { left -= read; return read; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }

    /// <summary>
    /// A run's body: only the new turn (the session holds everything before it), the pictures as image_url parts of one
    /// user message, and <see cref="RendersMarkdown"/> as the run's instructions. No <c>model</c>: Hermes takes any
    /// name but its own as a request to switch models.
    /// </summary>
    internal static string RunBody(string sessionId, string? text, IReadOnlyList<string> images)
    {
        JsonNode input;
        if (images.Count == 0) input = JsonValue.Create(text ?? "");
        else
        {
            var parts = new JsonArray();
            if (!string.IsNullOrEmpty(text)) parts.Add(new JsonObject { ["type"] = "text", ["text"] = text });
            foreach (var image in images) parts.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = image } });
            input = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = parts });
        }
        return new JsonObject { ["input"] = input, ["session_id"] = sessionId, ["instructions"] = RendersMarkdown }.ToJsonString();
    }

    /// <summary>
    /// Sent with every turn. Hermes tells a model on its API server to assume plain text and write no Markdown
    /// (PLATFORM_HINTS["api_server"], agent/prompt_builder.py, v0.23.2), but both apps draw a Hermes reply's Markdown
    /// (HermesMarkdown), so the client says what it renders. A run's instructions are an ephemeral system prompt over
    /// Hermes's own for that turn only: never saved to the session, never cached. A profile can drop the hint itself
    /// with platform_hints.api_server.replace in its config.yaml. Fixed text: nothing of the user's travels in it.
    /// </summary>
    internal const string RendersMarkdown =
        "You're replying in Message Link, a messaging app that renders Markdown in your replies: headings, bold, italic, strikethrough, lists, "
        + "task lists, quotes, fenced code blocks, tables, horizontal rules and http or https links. This replaces the instruction to write plain "
        + "text: use Markdown wherever it makes a reply easier to read, and keep short replies conversational. HTML is not rendered.";

    // One event of a run's stream, as Hermes's API server writes it (gateway/platforms/api_server_runs.py, v0.23.5):
    // "data: <json>" with the event's name in its "event" field and its number in "seq" (and the frame's "id"). Events
    // this side doesn't act on (run.queued, clarify.*, reasoning) are none.
    internal static HermesStreamEvent? ParseRunEvent(string data, string runId)
    {
        JsonObject? json;
        try { json = JsonNode.Parse(data) as JsonObject; }
        catch (JsonException) { return null; }
        if (json is null) return null;
        HermesStreamEvent? parsed = Text(json["event"]) switch
        {
            "message.delta" => Text(json["delta"]) is { Length: > 0 } words ? new HermesDelta(words) : null,
            // The same label chat completions' tool progress carried (tool.started's preview); a finished tool clears
            // the line until the next one starts.
            "tool.started" => ToolWords(Text(json["tool"]), Text(json["preview"])) is { } words ? new HermesProgress(words) : null,
            "tool.completed" => new HermesProgress(""),
            "approval.request" => Approval(json, runId),
            "approval.settled" => Id(Text(json["prompt_id"])) is { } prompt ? new HermesApprovalSettled(prompt) : null,
            "replay.truncated" => new HermesEventsGap(),
            "run.completed" => new HermesFinished("stop", Output: Text(json["output"]), Session: Session(Text(json["session_id"]))),
            // A hard failure carries Hermes's one-line summary of what the provider answered; one that only ended early
            // (a length limit, the iteration budget after its continues) carries none and keeps its output. Runs say no
            // more than that: a length limit can't be told apart.
            "run.failed" => Text(json["error"]) is { Length: > 0 } error
                ? new HermesFinished("error", Known(error), ProviderStatus(error), Text(json["output"]), Session(Text(json["session_id"])))
                : new HermesFinished("partial", Output: Text(json["output"]), Session: Session(Text(json["session_id"]))),
            "run.cancelled" => new HermesFinished("cancelled", Session: Session(Text(json["session_id"]))),
            // The gateway shut down under the run.
            "run.interrupted" => new HermesFinished("restarted"),
            _ => null,
        };
        return parsed is null ? null : json["seq"] is JsonValue seq && seq.TryGetValue<long>(out var number) ? parsed with { Seq = number } : parsed;
    }

    private static string? ToolWords(string? tool, string? preview)
    {
        if (tool is not { Length: > 0 }) return preview is { Length: > 0 } ? Short(preview) : null;
        return Short(preview is { Length: > 0 } ? $"Using {tool}: {preview}" : $"Using {tool}");
    }

    internal const int MaxCommandLength = 64_000, MaxDescriptionLength = 1_000;

    // approval.request and a status's pending_controls, as Hermes's session authority writes a prompt
    // (gateway/session_pending_controls.py, v0.23.5): {"kind": "approval", "prompt_id", "execution_generation",
    // "command", "description", "choices", "timeout_s"?}, with the run's id around it in an event. Without a run and
    // prompt id it can't be answered, so it is not shown.
    private static HermesApprovalRequest? Approval(JsonObject json, string runId)
    {
        if (Id(Text(json["run_id"]) ?? runId) is not { } run || Id(Text(json["prompt_id"]) ?? Text(json["request_id"])) is not { } request) return null;
        long? generation = json["execution_generation"] is JsonValue g && g.TryGetValue<long>(out var number) ? number : null;
        var command = Text(json["command"]) ?? "";
        var cut = command.Length > MaxCommandLength;
        if (cut) command = command[..MaxCommandLength] + "…";
        // A command with characters that don't show (controls, bidi overrides, zero-width marks) could read as
        // something other than what runs: they are drawn as U+FFFD and, like a command cut short, it can only be
        // denied.
        if (HasHidden(command)) { command = Visible(command); cut = true; }
        var description = Text(json["description"]) is { Length: > 0 } said ? Visible(said.Length > MaxDescriptionLength ? said[..MaxDescriptionLength] + "…" : said) : null;
        TimeSpan? wait = json["timeout_s"] is JsonValue t && t.TryGetValue<double>(out var seconds) && double.IsFinite(seconds) && seconds > 0
            ? TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.FromDays(1).TotalSeconds)) : null;
        var advised = json["smart_denied"] is JsonValue s && s.TryGetValue<bool>(out var denied) && denied;
        return new(run, request, generation, command, description, wait, advised, cut);
    }

    // Line breaks and tabs stay; any other control or format character (Cc, Cf: bidi overrides, zero-width marks) is
    // hidden or reorders text.
    private static bool Hidden(char c) => c is not ('\n' or '\r' or '\t') && (char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);
    internal static bool HasHidden(string text) => text.Any(Hidden);
    internal static string Visible(string text) => HasHidden(text) ? string.Concat(text.Select(c => Hidden(c) ? '�' : c)) : text;

    // A run, prompt or admission id goes into a route and a body: Hermes's own shapes only (run_…, hex), nothing that
    // could be a path.
    private static string? Id(string? value) => value is { Length: > 0 and <= 256 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':') ? value : null;

    /// <summary>A session id this side could send again: Hermes's own shape (<c>YYYYMMDD_HHMMSS_hex</c>) or anything as
    /// plain.</summary>
    internal static string? Session(string? id) => id is { Length: > 0 and <= 128 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':') ? id : null;

    private static string Short(string words)
    {
        var line = words.ReplaceLineEndings(" ").Trim();
        return line.Length <= 80 ? line : line[..79].TrimEnd() + "…";
    }

    // A failed run's error is Hermes's one-line summary of what the provider answered, "HTTP 400: <body>" when the provider gave a status
    // (agent/api_error_summary.py, _http_prefix; observed as HTTP 400: {"detail":"Bad Request"}). Only the three digits are read: the body
    // can echo the request.
    internal static int? ProviderStatus(string? message) =>
        message is { Length: >= 8 } && message.StartsWith("HTTP ", StringComparison.Ordinal) && message[5] is >= '1' and <= '5'
        && char.IsAsciiDigit(message[6]) && char.IsAsciiDigit(message[7]) && (message.Length == 8 || !char.IsAsciiDigit(message[8]))
            ? (message[5] - '0') * 100 + (message[6] - '0') * 10 + (message[7] - '0') : null;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    // Hermes's own error codes as docs/PROVIDERS.md (Hermes) records them. Only these reach a log line or a decision:
    // anything else Hermes says, even a word that looks like a code, could be a prompt or a key echoed back.
    private static readonly HashSet<string> KnownCodes = new(StringComparer.Ordinal)
    {
        "admission_conflict", "unsupported_content_type", "gateway_auth_failed", "gateway_auth_error", "permission_denied", "iteration_budget_exhausted",
        "invalid_params", "not_found", "runtime_draining", "storage_unavailable", "idempotency_key_conflict", "unknown_execution", "stale_generation",
        "approval_not_pending", "approval_not_active", "invalid_approval_choice", "invalid_approval_request", "invalid_approval_scope", "approval_request_required",
        "queue_full", "rate_limit_exceeded", "chain_moved", "run_not_found",
    };
    internal static string? Known(string? value) => value is not null && KnownCodes.Contains(value) ? value : null;

    private static HttpRequestMessage Request(HttpMethod method, Uri uri, string key)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completion, CancellationToken cancellationToken)
    {
        try { return await http.SendAsync(request, completion, cancellationToken).ConfigureAwait(false); }
        // Only a failure before anything was sent says Hermes never saw the request: no route, no name, no connection,
        // no TLS. A connection that broke after it, or no answer in time, may have reached it.
        catch (HttpRequestException failure) when (failure.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
            or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError)
        { throw new HermesException(HermesFailure.Unreachable, "connect"); }
        catch (HttpRequestException) { throw new HermesException(HermesFailure.Unknown, "broken"); }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new HermesException(HermesFailure.Unknown, "timeout"); }
    }

    private static async Task ThrowUnlessOkAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        string? code = null;
        try
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (text.Length <= 64 * 1024 && JsonNode.Parse(text) is JsonObject json)
                code = Known(Text(json["error"]?["code"]) ?? Text(json["code"]) ?? Text(json["error"]?["type"]));
        }
        catch (Exception exception) when (exception is JsonException or HttpRequestException or IOException or InvalidOperationException) { }
        var status = (int)response.StatusCode;
        throw response.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new HermesException(HermesFailure.KeyRejected, code ?? status.ToString()),
            HttpStatusCode.NotFound => new HermesException(HermesFailure.NoProfile, code ?? "404"),
            HttpStatusCode.TooManyRequests => new HermesException(HermesFailure.Busy, code ?? "429"),
            // A full session queue says Hermes is busy too.
            HttpStatusCode.Conflict when code == "queue_full" => new HermesException(HermesFailure.Busy, code),
            HttpStatusCode.Conflict => new HermesException(HermesFailure.Conflict, code ?? "409"),
            HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType
                => new HermesException(HermesFailure.Refused, code ?? status.ToString()),
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
                => new HermesException(HermesFailure.Unreachable, code ?? status.ToString()),
            _ => new HermesException(HermesFailure.ServerError, code ?? status.ToString()),
        };
    }
}
