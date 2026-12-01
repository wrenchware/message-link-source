using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using MessageLink.Core.Services;

namespace MessageLink.Server.Network;

// The Hermes file library on the server's page (#239; owner, 2026-11-30): every file Hermes and the owner sent each other, newest first, with its assistant,
// who sent it, when and its size, Download and Delete, a filter by assistant, and the space they share with its limit. It reads and changes only the one file
// store (IHermesFiles), so the bar here and an upload's refusal can't disagree. A file is only ever downloaded, never shown on this page's origin: any type is
// allowed, so nothing Hermes sent may run here.
internal sealed partial class ServerPage
{
    internal const string FilesDownloadPath = "/hermes/files/download", FilesDeletePath = "/hermes/files/delete", FilesLimitPath = "/hermes/files/limit";

    private IHermesFiles? HermesFiles => parts.Hermes as IHermesFiles;

    private static IEnumerable<Route> HermesFileRoutes =>
    [
        new(FilesDownloadPath, Verbs.Get, (page, call) => page.DownloadFileAsync(call)) { Present = page => page.HermesFiles is not null },
        new(FilesDeletePath, Verbs.Post, (page, call) => page.DeleteFileAsync(call)) { Present = page => page.HermesFiles is not null },
        new(FilesLimitPath, Verbs.Both, (page, call) => page.FilesLimitAsync(call)) { Present = page => page.HermesFiles is not null },
    ];

    // The section under the assistants: the space bar, the filter, and the files. `only`: the assistant (profile) the list is filtered to, or empty for all.
    private async Task HermesFilesCardAsync(StringBuilder body, string token, string only, CancellationToken cancellationToken)
    {
        if (HermesFiles is not { } library) return;
        HermesFilesState state;
        try { state = await library.FilesAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception failure) when (failure is IOException or SendException)
        {
            body.Append("<section id=\"hermes-files\"><h2>Files</h2><div class=\"box\">")
                .Append(Row("Files can't be read right now", "Try again in a minute.", null, null)).Append("</div></section>");
            return;
        }
        var assistants = state.Files.Select(f => (f.Profile, f.Assistant)).Distinct().OrderBy(a => a.Assistant, StringComparer.CurrentCultureIgnoreCase).ToArray();
        body.Append("<section id=\"hermes-files\"><div class=\"sh\"><h2>Files</h2>");
        if (assistants.Length > 1 || only.Length > 0)
        {
            // A filter by assistant: plain links, so it needs no script and survives the page's own refresh.
            body.Append("<span class=\"r\">").Append(only.Length == 0 ? "<b>All</b>" : "<a href=\"/manage/hermes#hermes-files\">All</a>");
            foreach (var (profile, assistant) in assistants)
                body.Append(" · ").Append(profile == only ? "<b>" + Html(assistant) + "</b>"
                    : "<a href=\"/manage/hermes?files=" + Uri.EscapeDataString(profile) + "#hermes-files\">" + Html(assistant) + "</a>");
            body.Append("</span>");
        }
        body.Append("</div><div class=\"box\">");
        var percent = state.Limit <= 0 ? 100 : (int)Math.Min(100, Math.Round(state.Used * 100.0 / state.Limit));
        var full = state.Used >= state.Limit;
        body.Append("<div class=\"row run\"><div class=\"g\">Space for files<small>")
            .Append(Html($"{ServerStorage.Size(state.Used)} of {ServerStorage.Size(state.Limit)} used." + (full ? " New files aren't kept until you delete some." : "")))
            .Append("</small><progress class=\"bar\" max=\"100\" value=\"").Append(percent).Append("\" aria-label=\"Space used\">").Append(percent).Append("%</progress></div>")
            .Append(full ? "<span class=\"v warn\"><i class=\"dot wait\"></i>Full</span>" : "")
            .Append("<a class=\"button quiet\" href=\"").Append(FilesLimitPath).Append("\">Change…</a></div></div>");
        var shown = state.Files.Where(f => only.Length == 0 || f.Profile == only).ToArray();
        body.Append("<div class=\"box\">");
        if (shown.Length == 0)
            body.Append(Row("No files yet", "Files you and your assistants send each other are kept here.", null, null));
        foreach (var file in shown)
        {
            var under = $"{file.Assistant} · {(file.FromHermes ? "From Hermes" : "From you")} · {FileTime(file.At)} · {ServerStorage.Size(file.Size)}";
            var actions = "<a class=\"button quiet small\" href=\"" + FilesDownloadPath + "?id=" + Uri.EscapeDataString(file.Id) + "\" download aria-label=\""
                + Html("Download " + file.Name) + "\">Download</a>"
                + "<form method=\"post\" action=\"" + FilesDeletePath + "\"><input type=\"hidden\" name=\"form\" value=\"" + Html(token)
                + "\"><input type=\"hidden\" name=\"id\" value=\"" + Html(file.Id) + "\"><button type=\"submit\" class=\"quiet small\" aria-label=\""
                + Html("Delete " + file.Name) + "\">Delete</button></form>";
            body.Append(Row(file.Name, under, null, "<span class=\"acts\">" + actions + "</span>"));
        }
        body.Append("</div></section>");
    }

    // Today's files by the server's own short time, others by their day.
    private string FileTime(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        var today = time.GetUtcNow().ToLocalTime().Date;
        return local.Date == today ? local.ToString("t", CultureInfo.CurrentCulture)
            : local.Year == today.Year ? local.ToString("MMM d", CultureInfo.InvariantCulture) : local.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
    }

    // Always as a download: the type is application/octet-stream whatever the file is, with a sandbox over the page's own policy (which already says nosniff
    // and no-store), so no browser renders it on this origin.
    private async Task DownloadFileAsync(Call call)
    {
        var id = call.Field("id");
        HermesFileContent? file;
        try { file = await HermesFiles!.ReadFileAsync(id, call.Context.RequestAborted).ConfigureAwait(false); }
        catch (Exception failure) when (failure is IOException or SendException)
        {
            Redirect(call.Response, "/manage/hermes?done=files_unreadable");
            return;
        }
        if (file is null)
        {
            Redirect(call.Response, "/manage/hermes?done=file_gone");
            return;
        }
        var response = call.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/octet-stream";
        var disposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(file.Name);
        response.Headers.ContentDisposition = disposition.ToString();
        response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        response.ContentLength = file.Bytes.Length;
        log("server page hermes files outcome=downloaded");
        await response.Body.WriteAsync(file.Bytes, call.Context.RequestAborted).ConfigureAwait(false);
    }

    // Delete asks once on a page of its own (it can't be undone), then deletes.
    private async Task DeleteFileAsync(Call call)
    {
        var id = call.Field("id");
        HermesFilesState state;
        try { state = await HermesFiles!.FilesAsync(call.Context.RequestAborted).ConfigureAwait(false); }
        catch (Exception failure) when (failure is IOException or SendException)
        {
            Redirect(call.Response, "/manage/hermes?done=files_unreadable");
            return;
        }
        if (state.Files.FirstOrDefault(f => f.Id == id) is not { } file)
        {
            Redirect(call.Response, "/manage/hermes?done=file_gone");
            return;
        }
        if (call.Field("sure") != "yes")
        {
            var page = new StringBuilder("<section><h2>Delete ").Append(Html(file.Name)).Append("?</h2><p>")
                .Append(Html($"It's removed from the server. Its message in {file.Assistant}'s conversation stays and says the file was deleted. This can't be undone."))
                .Append("</p><form method=\"post\" action=\"").Append(FilesDeletePath).Append("\"><input type=\"hidden\" name=\"form\" value=\"").Append(Html(call.Token))
                .Append("\"><input type=\"hidden\" name=\"id\" value=\"").Append(Html(id)).Append("\"><input type=\"hidden\" name=\"sure\" value=\"yes\">")
                .Append("<div class=\"buttons\"><button type=\"submit\">Delete</button><a class=\"button quiet\" href=\"/manage/hermes#hermes-files\">Cancel</a></div></form></section>");
            await PageAsync(call.Context, StatusCodes.Status200OK, "Delete file", page.ToString()).ConfigureAwait(false);
            return;
        }
        try
        {
            var deleted = await HermesFiles.DeleteFileAsync(id, call.Context.RequestAborted).ConfigureAwait(false);
            log($"server page hermes files outcome={(deleted ? "deleted" : "gone")}");
            Redirect(call.Response, "/manage/hermes?done=" + (deleted ? "file_deleted" : "file_gone") + "#hermes-files");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or SendException)
        {
            log($"server page hermes files outcome=delete_failed type={failure.GetType().Name}");
            Redirect(call.Response, "/manage/hermes?done=file_delete_failed#hermes-files");
        }
    }

    // The space limit in GB, saved with Hermes's settings once the server's password is given again, as the assistants are.
    private async Task FilesLimitAsync(Call call)
    {
        const string title = "Space for Hermes files";
        HermesFilesState state;
        try { state = await HermesFiles!.FilesAsync(call.Context.RequestAborted).ConfigureAwait(false); }
        catch (Exception failure) when (failure is IOException or SendException)
        {
            Redirect(call.Response, "/manage/hermes?done=files_unreadable");
            return;
        }
        string Form(string? problem, string typed) => new StringBuilder("<section><h2>").Append(title).Append("</h2><p>")
            .Append(Html($"Files you and your assistants send each other share this space. {ServerStorage.Size(state.Used)} is used now. When it's full, new files aren't kept until you delete some."))
            .Append("</p>").Append(problem is null ? "" : "<p class=\"error\" role=\"alert\">" + Html(problem) + "</p>")
            .Append("<form method=\"post\" action=\"").Append(FilesLimitPath).Append("\"><input type=\"hidden\" name=\"form\" value=\"").Append(Html(call.Token)).Append("\">")
            .Append("<label for=\"limit\">Space, in GB</label><input id=\"limit\" name=\"limit\" inputmode=\"decimal\" required value=\"").Append(Html(typed)).Append("\">")
            .Append(PasswordAgainField(call.Context, "hermes_files"))
            .Append("<div class=\"buttons\"><button type=\"submit\">Save</button><a class=\"button quiet\" href=\"/manage/hermes#hermes-files\">Cancel</a></div></form></section>").ToString();
        var shownLimit = (state.Limit / (double)(1L << 30)).ToString("0.##", CultureInfo.InvariantCulture);
        if (!call.Post)
        {
            await PageAsync(call.Context, StatusCodes.Status200OK, title, Form(null, shownLimit)).ConfigureAwait(false);
            return;
        }
        var typed = call.Field("limit").Trim();
        if (!double.TryParse(typed.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var gb) || !double.IsFinite(gb) || gb < 0.01 || gb > 100_000)
        {
            await PageAsync(call.Context, StatusCodes.Status400BadRequest, title, Form("Enter a number of GB, such as 2 or 0.5.", typed)).ConfigureAwait(false);
            return;
        }
        if (!await PasswordAgainAsync(call.Context, call.Form!, "hermes_files", title, problem => Form(problem, typed)).ConfigureAwait(false)) return;
        var bytes = (long)Math.Round(gb * (1L << 30));
        try { await HermesFiles.SetFilesLimitAsync(bytes, call.Context.RequestAborted).ConfigureAwait(false); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            log($"server page hermes files outcome=limit_failed type={failure.GetType().Name}");
            await PageAsync(call.Context, StatusCodes.Status500InternalServerError, title, Form("The server couldn't save the space. Try again.", typed)).ConfigureAwait(false);
            return;
        }
        log("server page hermes files outcome=limit_saved");
        Redirect(call.Response, "/manage/hermes?done=files_limit#hermes-files");
    }
}
