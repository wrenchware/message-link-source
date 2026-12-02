using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using MessageLink.Core.Services;

namespace MessageLink.Server.Network;

// Reports on the server's page (IAgentReports): each Hermes profile's line says whether Hermes may post to its
// conversation, sets it up, makes a new code or turns it off. Set up and New code ask for the password again and show
// one command to run where Hermes runs (setup in one command, ServerPage.ReportSetup.cs), whose installer makes the
// profile's code there; the page then shows the result as it comes. Setting up by hand shows a connection code once, on
// the answer to its form and no later page. The server keeps only hashes. The scripts Hermes uses to post, and the
// Hermes plugin, are offered from here too, each as one download.
internal sealed partial class ServerPage
{
    /// <summary>The report tokens this page turns on and off (<see cref="NetworkServerOptions.Reports"/>); null shows
    /// no Reports line.</summary>
    internal IAgentReports? Reports => parts.Reports;

    internal const string ReportScriptPath = "/hermes/ml-report.zip";
    internal const string PluginPath = "/hermes/plugin.zip";
    internal const string ReportCodePath = "/hermes/reports/code";

    /// <summary>The port the server's door listens on, once it does (the Windows server's report code names
    /// it).</summary>
    internal Func<int>? ListenPort => parts.ListenPort;

    private static IEnumerable<Route> ReportRoutes =>
    [.. new (string Path, Verbs Verbs)[]
        {
            ("/hermes/reports", Verbs.Both), ("/hermes/reports/off", Verbs.Post), (ReportCodePath, Verbs.Both), (SetupWatchPath, Verbs.Get), (ReportScriptPath, Verbs.Get), (PluginPath, Verbs.Get),
        }.Select(route => new Route(route.Path, route.Verbs, (page, call) => page.ReportsAsync(call.Context, call.Path, call.Form, call.Token))
            { Body = MaxHermesForm, Present = HasHermesReports, Place = AssistantsPlace })];

    // The files of integrations/hermes-messagelink, embedded under "hermes-messagelink/"
    // (MessageLink.Server.Network.csproj), in the ml-report download.
    internal static readonly string[] ReportScriptFiles = ["ml-report", "mlreport_client.py", "SKILL.md", "README.md", "LICENSE"];

    // The Hermes plugin's files from the same folder. Hermes loads a plugin from a folder of its own under the
    // profile's plugins folder, named as the plugin (plugins/messagelink/plugin.yaml, imported as a package through
    // __init__.py), so the zip holds them in messagelink/ and unzips in place there.
    internal static readonly string[] PluginFiles = ["plugin.yaml", "__init__.py", "adapter.py", "mlreport_client.py", "README.md", "LICENSE"];
    internal const string PluginFolder = "messagelink/";

    private const string ReportsIntro = "Hermes uses this code to send messages to this conversation. Anyone with it can do the same, so keep it in Hermes only.";

    // The assistant's "can message you first" line (reports), set in under its own line in its box (HermesCard): Set up
    // again and Turn off behind its menu, as a device's are. Where a setup came from stays on the line until the first
    // message: the one-time code can be raced, and this is where that shows.
    private void ReportsRow(StringBuilder body, HermesAgentState agent, string token)
    {
        if (Reports?.ReportsState.FirstOrDefault(r => r.Profile == agent.Name) is not { } state) return;
        var ask = "/hermes/reports?profile=" + Uri.EscapeDataString(agent.Name);
        var name = HermesNames(agent).Name;
        if (!state.On)
        {
            body.Append(Row(FirstLine, name + " can start a conversation when a task finishes or needs your answer.", "Off",
                "<a class=\"button quiet small\" href=\"" + Html(ask) + "\" aria-label=\"" + Html("Allow " + name + " to message you first") + "\">Allow…</a>", kind: "sub"));
            return;
        }
        // A code set up through the door is taken only from the tailnet device it ran on, named as the door names it
        // (its address until then).
        var device = state.Place is AgentReportPlace.TailnetDevice { Addresses: [var first, ..] } tied
            ? (tied.Addresses.Select(a => tailnet?.Latest?.DeviceName(a.ToString())).FirstOrDefault(n => n is not null) ?? first.ToString()) + " through Tailscale" : null;
        var refused = state.LastRefusalAt is { } at ? "A message was refused " + Ago(at) + "." : "A message was refused.";
        var under = state.LastRefusal == "address" ? refused + " It didn't come from your home network."
            : state.LastRefusal == "device" ? refused + " It came from a different device."
            : state.LastReportAt is { } last && last >= (state.Since ?? DateTimeOffset.MinValue) ? "Last message " + Ago(last) + "." + (device is null ? "" : " From " + device + ".")
            : state.SetupFrom is { Length: > 0 } from && state.Since is { } since ? "Turned on " + Ago(since) + " from " + (device ?? from) + ". " + name + " hasn't messaged you yet."
            : name + " hasn't messaged you yet.";
        body.Append(Row(FirstLine, under, "On", Act(Menu("Manage messages from " + name, false, [Item(Html(ask), "Set up again…", "Set up " + name + " again"), TurnOffForm(token, agent.Name, name, "item danger")])),
            warn: state.LastRefusal is not null, kind: "sub"));
    }

    private const string FirstLine = "Can message you first";

    private static string TurnOffForm(string token, string profile, string name, string style, string id = "") =>
        "<form method=\"post\" action=\"/hermes/reports/off\"" + (id.Length > 0 ? " id=\"" + id + "\" hidden" : "") + "><input type=\"hidden\" name=\"form\" value=\"" + Html(token)
        + "\"><input type=\"hidden\" name=\"profile\" value=\"" + Html(profile) + "\"><button type=\"submit\" class=\"" + style + "\" aria-label=\"" + Html("Stop " + name + " messaging you first")
        + "\">Turn off</button></form>";

    private async Task ReportsAsync(HttpContext context, string path, IFormCollection? form, string token)
    {
        var reports = Reports!;
        if (path == ReportScriptPath)
        {
            await DownloadAsync(context, ReportScriptZip(), "ml-report.zip").ConfigureAwait(false);
            return;
        }
        if (path == PluginPath)
        {
            await DownloadAsync(context, PluginZip(), "messagelink-plugin.zip").ConfigureAwait(false);
            return;
        }
        var profile = (form is null ? context.Request.Query["profile"] : form["profile"]).ToString();
        if (reports.ReportsState.FirstOrDefault(r => r.Profile == profile) is not { } state || Hermes!.State.Agents.FirstOrDefault(a => a.Name == profile) is not { } agent)
        {
            if (path == SetupWatchPath) context.Response.StatusCode = StatusCodes.Status404NotFound;
            else Redirect(context.Response, "/manage/hermes");
            return;
        }
        if (path == SetupWatchPath)
        {
            await SetupWatchAsync(context, profile).ConfigureAwait(false);
            return;
        }
        if (path == "/hermes/reports/off")
        {
            await reports.TurnOffReportsAsync(profile, context.RequestAborted).ConfigureAwait(false);
            log("server page reports outcome=off");
            Redirect(context.Response, "/manage/hermes?done=reports_off");
            return;
        }
        if (path == "/hermes/reports")
        {
            await SetupAsync(context, form, token, profile, state, agent).ConfigureAwait(false);
            return;
        }
        var title = "Set up manually";
        // The Windows server listens on this PC only (ServerNetwork) and reports never come through Tailscale, so its
        // code always names 127.0.0.1 and the listener's own port, whatever address the page was opened by (a tailnet
        // name would make a code every report to is refused). Elsewhere a new code starts from the address the current
        // one names: the page's own address is how a browser reaches the server, which for Hermes in a container beside
        // it is the published port, refused as Docker's gateway (a new code made that way is refused until the address
        // is typed again).
        var typed = form is not null ? form["address"].ToString().Trim()
            : DesktopTrust && ListenPort?.Invoke() is { } port and > 0 ? "127.0.0.1:" + port
            : state.Address is { Length: > 0 } kept ? kept : Address(context.Request);
        string Ask(string? problem)
        {
            var intro = "A connection code for " + HermesNames(agent).Name + ", to put in Hermes yourself. " + ReportsIntro + (state.On ? " The current code stops working." : "");
            var field = "<label for=\"address\">Address Hermes reaches this server at</label><input id=\"address\" name=\"address\" type=\"text\" value=\"" + Html(typed)
                + "\" autocomplete=\"off\" spellcheck=\"false\"><p class=\"hint\">" + (DesktopTrust
                ? "This PC's server takes reports only from Hermes running on this PC."
                : "Such as 192.168.1.20:8787. With Hermes in a Docker container on the same machine, use this server's container name on a shared Docker network, "
                    + "such as messages-server:8787, not a published port.") + "</p>"
                + "<input type=\"hidden\" name=\"profile\" value=\"" + Html(profile) + "\">";
            return AskBody(context, "reports", ReportCodePath, token, intro, "Show the code", problem, before: field);
        }
        if (form is null)
        {
            await PageAsync(context, StatusCodes.Status200OK, title, Ask(null)).ConfigureAwait(false);
            return;
        }
        if (AgentReportCode.Url(typed) is not { } url)
        {
            await PageAsync(context, StatusCodes.Status400BadRequest, title, Ask("Enter the address as a name or IP address and a port, such as 192.168.1.20:8787.")).ConfigureAwait(false);
            return;
        }
        if (!await PasswordAgainAsync(context, form, "reports", title, Ask).ConfigureAwait(false)) return;
        string issued;
        try { issued = await reports.IssueReportTokenAsync(profile, url.Authority, context.RequestAborted).ConfigureAwait(false); }
        catch (Exception failure) when (failure is ArgumentException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            log($"server page reports outcome=failed type={failure.GetType().Name}");
            await PageAsync(context, StatusCodes.Status500InternalServerError, title, Ask("The server couldn't turn this on. Try again.")).ConfigureAwait(false);
            return;
        }
        log("server page reports outcome=issued");
        var code = AgentReportCode.Build(url, fingerprint(), issued);
        context.Response.Headers.CacheControl = "no-store";
        await PageAsync(context, StatusCodes.Status200OK, "Turned on", ReportsCodeBody(code)).ConfigureAwait(false);
    }

    // The code, once, with what to do with it in Hermes. Copy is data-copy-code, which the script on every signed-in
    // page handles (JoinScript); data-copy is handled only by the push page's own script.
    private static string ReportsCodeBody(string code) => new StringBuilder("<section>")
        .Append(Para(ReportsIntro + " This page shows it once."))
        .Append("<p class=\"copy block line\">").Append(Html(code)).Append("</p>")
        .Append("<p><button type=\"button\" class=\"quiet small\" data-copy-code=\"").Append(Html(code)).Append("\">Copy</button></p>")
        .Append("<h3>Set up Hermes</h3><ol class=\"steps\">")
        .Append("<li><a href=\"").Append(ReportScriptPath).Append("\">Download ml-report</a> and put its files in the profile's scripts folder, <span class=\"copy\">$HERMES_HOME/scripts/</span>. Make the folder if there isn't one.</li>")
        // MESSAGE_LINK_REPORTS, not the plugin's MESSAGELINK_CODE: Hermes keeps a platform plugin's password from
        // commands (docs/PROVIDERS.md, Hermes).
        .Append("<li>Add <span class=\"copy\">MESSAGE_LINK_REPORTS=</span> followed by the code to the profile's <span class=\"copy\">.env</span> file.</li>")
        .Append("<li>Let Hermes's commands see it: add <span class=\"copy\">MESSAGE_LINK_REPORTS</span> to <span class=\"copy\">terminal.env_passthrough</span> in the profile's <span class=\"copy\">config.yaml</span>, then restart Hermes once. Or add the included SKILL.md to the profile's skills.</li>")
        .Append("<li>Run <span class=\"copy\">ml-report check</span> in the profile's terminal. Then <span class=\"copy\">ml-report \"Hello\"</span> posts a message here.</li></ol>")
        .Append("<p>Or use the <a href=\"").Append(PluginPath).Append("\">Message Link plugin for Hermes</a>, which keeps the code inside Hermes and lets scheduled jobs and <span class=\"copy\">hermes send</span> deliver here. ")
        .Append("A profile whose terminal runs over SSH should use the plugin. Its README has the steps.</p>")
        .Append("<p><a href=\"/manage/hermes\">Done</a></p></section>").ToString();

    // A zip made from the copies built into the server.
    private static async Task DownloadAsync(HttpContext context, byte[] bytes, string fileName)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/zip";
        response.Headers.ContentDisposition = "attachment; filename=\"" + fileName + "\"";
        response.ContentLength = bytes.Length;
        await response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    internal static byte[] ReportScriptZip() => Zip(ReportScriptFiles);

    internal static byte[] PluginZip() => Zip(PluginFiles, PluginFolder);

    internal static byte[] Zip(IEnumerable<string> names, string folder = "")
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var name in names)
            {
                using var source = typeof(ServerPage).Assembly.GetManifestResourceStream("hermes-messagelink/" + name);
                if (source is null) continue;
                var entry = zip.CreateEntry(folder + name, CompressionLevel.Optimal);
                // A fixed time, so the same files make the same zip.
                entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                // The script is run directly: executable for its owner, as unzip on Linux keeps it.
                if (name == "ml-report") entry.ExternalAttributes = Convert.ToInt32("100755", 8) << 16;
                using var target = entry.Open();
                source.CopyTo(target);
            }
        return output.ToArray();
    }
}
