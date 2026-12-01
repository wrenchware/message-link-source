using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using MessageLink.Core.Services;

namespace MessageLink.Server.Network;

// Hermes files on the server's page (#239, #282; owner, 2026-12-01): a place of its own under Hermes in the side list, a table of every file Hermes and the owner
// sent each other with a checkbox and a ⋯ menu on each row, sortable columns, filters by kind, assistant, sender and name, and the space they share with its limit.
// It reads and changes only the one file store (IHermesFiles), so the bar here and an upload's refusal can't disagree. Which files show, in what order and how
// many is HermesFileQuery's; a filter, a sort, Show more and Details are addresses, so they need no script. The script (FilesScript) adds only what an address
// can't: the selection's count and size, selecting every file the filter matches, keeping the selection across Show more, Download of several (one browser
// download each, one after another) and Select in a row's menu.
// A file is only ever downloaded, never shown on this page's origin: any type is allowed, so nothing Hermes sent may run here.
internal sealed partial class ServerPage
{
    internal const string FilesPath = HermesFileQuery.Path, FilesDownloadPath = "/hermes/files/download", FilesDeletePath = "/hermes/files/delete", FilesLimitPath = "/hermes/files/limit";

    // The window's and the bar's name: the side list's group isn't in view there, and plain "Files" could be any service's (owner, 2026-12-01).
    private const string FilesTitle = "Hermes files";

    // A delete of several carries its ids in one field, 33 characters each: about 31,000 files, far more than the space holds in practice.
    private const int FilesDeleteBody = 1024 * 1024;

    private IHermesFiles? HermesFiles => parts.Hermes as IHermesFiles;

    private static bool HasFiles(ServerPage page) => page.HermesFiles is not null;

    private static IEnumerable<Route> HermesFileRoutes =>
    [
        new(FilesDownloadPath, Verbs.Get, (page, call) => page.DownloadFileAsync(call)) { Present = HasFiles, Place = FilesPath },
        new(FilesDeletePath, Verbs.Both, (page, call) => page.DeleteFilesAsync(call)) { Body = FilesDeleteBody, Present = HasFiles, Place = FilesPath },
        new(FilesLimitPath, Verbs.Both, (page, call) => page.FilesLimitAsync(call)) { Present = HasFiles, Place = FilesPath },
    ];

    // "14 files · 4.2 MB of 2.0 GB used", as the Assistants page's line and the space bar both say it.
    private static string FilesSummary(HermesFilesState state) =>
        (state.Files.Count == 1 ? "1 file" : state.Files.Count.ToString("#,0", CultureInfo.InvariantCulture) + " files")
        + $" · {ServerStorage.Size(state.Used)} of {ServerStorage.Size(state.Limit)} used";

    // The Assistants page's one line about files, leading to Files.
    private async Task HermesFilesLineAsync(StringBuilder body, CancellationToken cancellationToken)
    {
        if (HermesFiles is not { } library) return;
        string under;
        try { under = FilesSummary(await library.FilesAsync(cancellationToken).ConfigureAwait(false)); }
        catch (Exception failure) when (failure is IOException or SendException) { under = "Can't be read right now."; }
        body.Append("<section id=\"hermes-files\"><div class=\"box\">").Append(Go("Files", under, null, FilesPath, FilesTitle)).Append("</div></section>");
    }

    private static readonly string PictureGlyph = Glyph("<rect x=\"3.5\" y=\"4.5\" width=\"17\" height=\"15\" rx=\"2\"/><circle cx=\"9\" cy=\"10\" r=\"1.6\"/><path d=\"m4 18 5.5-5 4 3.5 2.5-2 4 3.5\"/>");
    private static readonly string DocumentGlyph = Glyph("<path d=\"M6.5 3.5h7l4 4v13h-11z\"/><path d=\"M13.5 3.5v4h4M9 12.5h6M9 15.5h6\"/>");
    private static readonly string AudioGlyph = Glyph("<path d=\"M5 10v4M8.5 7v10M12 4.5v15M15.5 8v8M19 10.5v3\"/>");
    private static readonly string OtherGlyph = Glyph("<path d=\"M6.5 3.5h7l4 4v13h-11z\"/><path d=\"M13.5 3.5v4h4\"/>");

    private static string KindGlyph(HermesFileKind kind) => kind switch
    {
        HermesFileKind.Picture => PictureGlyph, HermesFileKind.Document => DocumentGlyph, HermesFileKind.Audio => AudioGlyph, _ => OtherGlyph,
    };

    private static string FromWord(bool fromHermes) => fromHermes ? "Hermes" : "You";

    private static string DownloadHref(string id) => FilesDownloadPath + "?id=" + Uri.EscapeDataString(id);

    // A delete of one file, asked on its own page, coming back to the list as it was.
    private static string DeleteHref(string id, HermesFileQuery back) =>
        FilesDeletePath + "?id=" + Uri.EscapeDataString(id) + string.Concat(back.FiltersOnly.Fields.Select(f => "&" + f.Key + "=" + Uri.EscapeDataString(f.Value)));

    private static string WithDone(string href, string done) => href + (href.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "done=" + done;

    // The list's filters as hidden fields, so a form that comes back here keeps them.
    private static string FilterFields(HermesFileQuery query) =>
        string.Concat(query.FiltersOnly.Fields.Select(f => "<input type=\"hidden\" name=\"" + f.Key + "\" value=\"" + Html(f.Value) + "\">"));

    /// <summary>/manage/hermes/files: the space, the filters, and the table of files.</summary>
    private async Task HermesFilesPageAsync(StringBuilder body, HttpRequest request, string token, CancellationToken cancellationToken)
    {
        var library = HermesFiles!;
        var query = HermesFileQuery.Parse(name => request.Query[name].ToString());
        HermesFilesState state;
        try { state = await library.FilesAsync(cancellationToken).ConfigureAwait(false); }
        catch (Exception failure) when (failure is IOException or SendException)
        {
            body.Append("<section><div class=\"box\">").Append(Row("Files can't be read right now", "Try again in a minute.", null, null)).Append("</div></section>");
            return;
        }
        body.Append("<section class=\"files\">");
        SpaceBox(body, state);
        if (state.Files.Count == 0)
        {
            body.Append("<div class=\"box\">").Append(Row("No files yet", "Files you and your assistants send each other are kept here.", null, null)).Append("</div></section>");
            return;
        }
        var (matching, shown) = query.Apply(state.Files);
        FileTools(body, query, state.Files);

        // The selection, posted to Delete as one field of ids (FilesScript fills it): an id each as fields of their own would pass ASP.NET's 1,024 form values
        // with a large selection. Every file the filter matches that isn't on the page yet is named here, for the header's checkbox, which selects them all.
        body.Append("<form id=\"file-pick\" class=\"fpick\" method=\"post\" action=\"").Append(FilesDeletePath).Append("\" data-download=\"").Append(FilesDownloadPath)
            .Append("?id=\" data-list=\"").Append(Html(query.FiltersOnly.Href())).Append("\" data-shown=\"").Append(query.Shown.ToString(CultureInfo.InvariantCulture)).Append("\" data-count=\"").Append(matching.Count.ToString(CultureInfo.InvariantCulture)).Append("\" data-size=\"")
            .Append(matching.Sum(f => f.Size).ToString(CultureInfo.InvariantCulture)).Append("\" data-rest=\"").Append(Html(string.Join(' ', matching.Skip(shown.Count).Select(f => f.Id))))
            .Append("\"><input type=\"hidden\" name=\"form\" value=\"").Append(Html(token)).Append("\"><input type=\"hidden\" name=\"ids\" id=\"file-ids\">").Append(FilterFields(query))
            .Append("<div class=\"selbar\" id=\"file-sel\" hidden><span class=\"what\" id=\"file-sel-what\" aria-live=\"polite\"></span>")
            .Append("<button type=\"button\" class=\"quiet\" data-files=\"download\">Download</button><button type=\"submit\" class=\"quiet danger\">Delete</button>")
            .Append("<button type=\"button\" class=\"quiet\" data-files=\"clear\">Clear</button></div><div class=\"box ftab\">");
        if (matching.Count == 0)
        {
            body.Append(Row("No matching files", null, null, "<a href=\"" + Html((HermesFileQuery.Default with { Sort = query.Sort, Descending = query.Descending }).Href()) + "\">Clear filters</a>"))
                .Append("</div></form></section>").Append(FilesScripts);
            return;
        }
        FileHeader(body, query);
        foreach (var file in shown) FileRow(body, file, query);
        if (shown.Count < matching.Count && query.CanShowMore)
            body.Append("<a class=\"fmore\" href=\"").Append(Html((query with { Shown = query.Shown + HermesFileQuery.Page, Open = "" }).Href("file-" + matching[shown.Count].Id)))
                .Append("\">Show more</a>");
        body.Append("</div></form></section>").Append(FilesScripts);
    }

    // The page's own script too, which closes a row's menu on a click elsewhere.
    private static readonly string FilesScripts = "<script>" + PageScript + "</script><script>" + FilesScript + "</script>";

    private void SpaceBox(StringBuilder body, HermesFilesState state)
    {
        var percent = state.Limit <= 0 ? 100 : (int)Math.Min(100, Math.Round(state.Used * 100.0 / state.Limit));
        var full = state.Used >= state.Limit;
        body.Append("<div class=\"box fspace\"><div class=\"row run\"><div class=\"g\">Space for files<small>")
            .Append(Html(FilesSummary(state) + (full ? ". New files aren't kept until you delete some." : "")))
            .Append("</small><progress class=\"bar\" max=\"100\" value=\"").Append(percent).Append("\" aria-label=\"Space used\">").Append(percent).Append("%</progress></div>")
            .Append(full ? "<span class=\"v warn\"><i class=\"dot wait\"></i>Full</span>" : "")
            .Append("<a class=\"button quiet\" href=\"").Append(FilesLimitPath).Append("\">Change…</a></div></div>");
    }

    // Above the table: words in the name, the assistant, who sent it (and on a phone the sort, in place of the column headers), then the kinds. A form that
    // goes to its own address, sent by Enter or, through the script, by choosing in a list.
    private static void FileTools(StringBuilder body, HermesFileQuery query, IReadOnlyList<HermesFileRow> files)
    {
        body.Append("<div class=\"ftools\" id=\"file-tools\"><form id=\"file-find\" class=\"ffind\" method=\"get\" action=\"").Append(FilesPath).Append("\" role=\"search\">");
        if (query.Kind is { } kind) body.Append("<input type=\"hidden\" name=\"type\" value=\"").Append(HermesFileQuery.KindWord(kind)).Append("\">");
        body.Append("<input type=\"search\" name=\"q\" value=\"").Append(Html(query.Search)).Append("\" placeholder=\"Search files\" aria-label=\"Search files\" autocomplete=\"off\">");

        var assistants = files.Select(f => (f.Profile, f.Assistant)).Distinct().OrderBy(a => a.Assistant, StringComparer.CurrentCultureIgnoreCase).ToList();
        // One chosen whose files are all gone still shows as chosen.
        if (query.Assistant.Length > 0 && assistants.All(a => a.Profile != query.Assistant)) assistants.Add((query.Assistant, query.Assistant));
        body.Append("<select name=\"assistant\" aria-label=\"Assistant\"><option value=\"\">All assistants</option>");
        foreach (var (profile, assistant) in assistants)
            body.Append("<option value=\"").Append(Html(profile)).Append('"').Append(profile == query.Assistant ? " selected" : "").Append('>').Append(Html(assistant)).Append("</option>");
        body.Append("</select><select name=\"from\" aria-label=\"From\">")
            .Append(Option("", "From anyone", query.FromHermes is null)).Append(Option("you", "From you", query.FromHermes == false)).Append(Option("hermes", "From Hermes", query.FromHermes == true))
            .Append("</select><select name=\"sort\" class=\"fsort\" aria-label=\"Sort\">");
        var sorts = new List<(string Value, string Label)>
        {
            ("date-desc", "Newest first"), ("date-asc", "Oldest first"), ("name-asc", "Name"), ("size-desc", "Largest first"), ("size-asc", "Smallest first"), ("assistant-asc", "Assistant"),
        };
        // A sort chosen from a column header that the list doesn't offer stays chosen.
        if (sorts.All(s => s.Value != query.SortValue)) sorts.Add((query.SortValue, query.SortValue switch
        {
            "name-desc" => "Name, Z to A", "assistant-desc" => "Assistant, Z to A", "from-asc" => "From you first", _ => "From Hermes first",
        }));
        foreach (var (value, label) in sorts) body.Append(Option(value, label, value == query.SortValue));
        body.Append("</select></form><nav class=\"chips\" aria-label=\"Kind of file\">");
        foreach (var (chip, label) in new (HermesFileKind?, string)[] { (null, "All"), (HermesFileKind.Picture, "Pictures"), (HermesFileKind.Document, "Documents"), (HermesFileKind.Audio, "Audio"), (HermesFileKind.Other, "Other") })
            body.Append("<a href=\"").Append(Html((query.FiltersOnly with { Kind = chip }).Href())).Append('"').Append(chip == query.Kind ? " aria-current=\"true\"" : "").Append('>')
                .Append(label).Append("</a>");
        body.Append("</nav></div>");

        static string Option(string value, string label, bool chosen) =>
            "<option value=\"" + value + "\"" + (chosen ? " selected" : "") + ">" + Html(label) + "</option>";
    }

    // The columns' names, each a link that sorts by it (again: the other way).
    private static void FileHeader(StringBuilder body, HermesFileQuery query)
    {
        body.Append("<div class=\"frow fhead\"><label class=\"ck\"><input type=\"checkbox\" id=\"file-all\" aria-label=\"Select every file that matches\"></label>");
        foreach (var (column, name, kind) in new[] { (HermesFileColumn.Name, "Name", "fname"), (HermesFileColumn.Assistant, "Assistant", ""), (HermesFileColumn.From, "From", ""),
            (HermesFileColumn.Date, "Date", ""), (HermesFileColumn.Size, "Size", "num") })
        {
            var current = column == query.Sort;
            body.Append("<a class=\"fh").Append(kind.Length > 0 ? " " + kind : "").Append("\" href=\"").Append(Html((query.FiltersOnly.SortedBy(column)).Href())).Append('"')
                .Append(current ? " aria-current=\"true\"" : "").Append(" aria-label=\"").Append(Html("Sort by " + name)).Append("\">").Append(name)
                .Append(current ? "<span aria-hidden=\"true\">" + (query.Descending ? " ↓" : " ↑") + "</span>" : "").Append("</a>");
        }
        body.Append("<span></span></div>");
    }

    private void FileRow(StringBuilder body, HermesFileRow file, HermesFileQuery query)
    {
        var id = Html(file.Id);
        var size = ServerStorage.Size(file.Size);
        var when = FileTime(file.At);
        var open = query.Open == file.Id;
        var details = (open ? query with { Open = "" } : query with { Open = file.Id }).Href(open ? "file-" + file.Id : "details-" + file.Id);
        var menu = Menu("Actions for " + file.Name, false,
        [
            "<a class=\"item\" href=\"" + Html(DownloadHref(file.Id)) + "\" download>Download</a>",
            "<button type=\"button\" class=\"item\" data-files=\"select\" data-id=\"" + id + "\">Select</button>",
            "<a class=\"item\" href=\"" + Html(details) + "\"" + (open ? " aria-expanded=\"true\"" : "") + ">Details</a>",
            "<hr>",
            "<a class=\"item danger\" href=\"" + Html(DeleteHref(file.Id, query)) + "\">Delete…</a>",
        ]);
        body.Append("<div class=\"frow\" id=\"file-").Append(id).Append("\"><label class=\"ck\"><input type=\"checkbox\" class=\"pick\" id=\"pick-").Append(id)
            .Append("\" value=\"").Append(id).Append("\" data-size=\"").Append(file.Size.ToString(CultureInfo.InvariantCulture)).Append("\" aria-label=\"")
            .Append(Html("Select " + file.Name)).Append("\"></label><span class=\"ti\">").Append(KindGlyph(HermesFileQuery.KindOf(file.MimeType))).Append("</span>")
            // On a narrow window the columns fold into the line under the name.
            .Append("<div class=\"fn\">").Append(Html(file.Name)).Append("<small>").Append(Html($"{file.Assistant} · {FromWord(file.FromHermes)} · {when} · {size}")).Append("</small></div>")
            .Append("<span class=\"fc\">").Append(Html(file.Assistant)).Append("</span><span class=\"fc\">").Append(FromWord(file.FromHermes)).Append("</span><span class=\"fc\">")
            .Append(Html(when)).Append("</span><span class=\"fc num\">").Append(size).Append("</span>").Append(menu).Append("</div>");
        if (!open) return;
        var at = file.At.ToLocalTime();
        body.Append("<div class=\"fdet\" id=\"details-").Append(id).Append("\"><dl><dt>Name</dt><dd>").Append(Html(file.Name)).Append("</dd><dt>Type</dt><dd>").Append(Html(file.MimeType))
            .Append("</dd><dt>Date</dt><dd>").Append(Html(at.ToString("MMMM d, yyyy", CultureInfo.InvariantCulture) + ", " + at.ToString("T", CultureInfo.CurrentCulture)))
            .Append("</dd><dt>Assistant</dt><dd>").Append(Html(file.Assistant)).Append("</dd><dt>Size</dt><dd>")
            .Append(Html(size + " (" + file.Size.ToString("#,0", CultureInfo.InvariantCulture) + (file.Size == 1 ? " byte)" : " bytes)"))).Append("</dd></dl>")
            .Append("<div class=\"btns\"><a class=\"button quiet\" href=\"").Append(Html(DownloadHref(file.Id))).Append("\" download>Download</a>")
            .Append("<a class=\"button quiet danger\" href=\"").Append(Html(DeleteHref(file.Id, query))).Append("\">Delete</a></div></div>");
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
            Redirect(call.Response, WithDone(FilesPath, "files_unreadable"));
            return;
        }
        if (file is null)
        {
            Redirect(call.Response, WithDone(FilesPath, "file_gone"));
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

    // Delete, of one file (a row's menu, its details) or of the selection: asks once on a page of its own (it can't be undone), naming exactly the files it will
    // delete, then deletes those and goes back to the list as it was. Only a POST that says it's sure deletes.
    private async Task DeleteFilesAsync(Call call)
    {
        var back = HermesFileQuery.Parse(call.Field).FiltersOnly;
        var asked = call.Field("ids").Split(' ', StringSplitOptions.RemoveEmptyEntries).Append(call.Field("id")).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        HermesFilesState state;
        try { state = await HermesFiles!.FilesAsync(call.Context.RequestAborted).ConfigureAwait(false); }
        catch (Exception failure) when (failure is IOException or SendException)
        {
            Redirect(call.Response, WithDone(back.Href(), "files_unreadable"));
            return;
        }
        var chosen = state.Files.Where(f => asked.Contains(f.Id)).ToArray();
        if (chosen.Length == 0)
        {
            Redirect(call.Response, WithDone(back.Href(), asked.Count > 1 ? "files_gone" : "file_gone"));
            return;
        }
        if (!call.Post || call.Field("sure") != "yes")
        {
            var (title, ask, said) = chosen is [var one]
                ? ("Delete file", $"Delete {one.Name}?", $"It's removed from the server. Its message in {one.Assistant}'s conversation stays and says the file was deleted. This can't be undone.")
                : ("Delete files", $"Delete {chosen.Length.ToString("#,0", CultureInfo.InvariantCulture)} files?", "Their messages stay and say the file was deleted.");
            var page = new StringBuilder("<section><h2>").Append(Html(ask)).Append("</h2><p>").Append(Html(said)).Append("</p><form method=\"post\" action=\"").Append(FilesDeletePath)
                .Append("\"><input type=\"hidden\" name=\"form\" value=\"").Append(Html(call.Token)).Append("\"><input type=\"hidden\" name=\"sure\" value=\"yes\">").Append(FilterFields(back));
            page.Append("<input type=\"hidden\" name=\"ids\" value=\"").Append(Html(string.Join(' ', chosen.Select(file => file.Id)))).Append("\">")
                .Append("<div class=\"buttons\"><button type=\"submit\">Delete</button><a class=\"button quiet\" href=\"").Append(Html(back.Href())).Append("\">Cancel</a></div></form></section>");
            await PageAsync(call.Context, StatusCodes.Status200OK, title, page.ToString()).ConfigureAwait(false);
            return;
        }
        var (deleted, gone, failed) = (0, 0, 0);
        string? firstFailure = null;
        foreach (var file in chosen)
            try
            {
                // Not the request's token: a confirmed delete finishes even if the browser goes away, rather than stopping part-way.
                if (await HermesFiles.DeleteFileAsync(file.Id, CancellationToken.None).ConfigureAwait(false)) deleted++;
                else gone++;
            }
            // A backend closing under it (the server stopping) fails each file left, quickly, and says so.
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or SendException or ObjectDisposedException)
            {
                failed++;
                firstFailure ??= problem.GetType().Name;
            }
        log($"server page hermes files outcome={(failed > 0 ? "delete_failed" : deleted > 0 ? "deleted" : "gone")} deleted={deleted} gone={gone} failed={failed}"
            + (firstFailure is null ? "" : " type=" + firstFailure));
        var several = chosen.Length > 1;
        Redirect(call.Response, WithDone(back.Href(), failed > 0 ? several ? "files_delete_failed" : "file_delete_failed" : deleted > 0 ? "file_deleted" : several ? "files_gone" : "file_gone"));
    }

    // The space limit in GB, saved with Hermes's settings once the server's password is given again, as the assistants are.
    private async Task FilesLimitAsync(Call call)
    {
        const string title = "Space for Hermes files";
        HermesFilesState state;
        try { state = await HermesFiles!.FilesAsync(call.Context.RequestAborted).ConfigureAwait(false); }
        catch (Exception failure) when (failure is IOException or SendException)
        {
            Redirect(call.Response, WithDone(FilesPath, "files_unreadable"));
            return;
        }
        string Form(string? problem, string typed) => new StringBuilder("<section><h2>").Append(title).Append("</h2><p>")
            .Append(Html($"Files you and your assistants send each other share this space. {ServerStorage.Size(state.Used)} is used now. When it's full, new files aren't kept until you delete some."))
            .Append("</p>").Append(problem is null ? "" : "<p class=\"error\" role=\"alert\">" + Html(problem) + "</p>")
            .Append("<form method=\"post\" action=\"").Append(FilesLimitPath).Append("\"><input type=\"hidden\" name=\"form\" value=\"").Append(Html(call.Token)).Append("\">")
            .Append("<label for=\"limit\">Space, in GB</label><input id=\"limit\" name=\"limit\" inputmode=\"decimal\" required value=\"").Append(Html(typed)).Append("\">")
            .Append(PasswordAgainField(call.Context, "hermes_files"))
            .Append("<div class=\"buttons\"><button type=\"submit\">Save</button><a class=\"button quiet\" href=\"").Append(FilesPath).Append("\">Cancel</a></div></form></section>").ToString();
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
        Redirect(call.Response, WithDone(FilesPath, "files_limit"));
    }

    private const string FilesStyle =
        // The space, then the filters (or, with files selected, what is selected and what can be done with it), then the table.
        "section.files{background:none;border:0;padding:0;container-type:inline-size}.box.fspace{margin:0 0 18px}.ftools{margin:0 0 4px}.ffind{display:flex;flex-wrap:wrap;gap:8px;margin:0 0 10px}"
        + ".ffind input[type=search]{flex:1;min-width:160px;margin:0;font:inherit;color:var(--fg);background:var(--field);border:1px solid var(--fieldline);border-radius:7px;padding:6px 10px}"
        + ".ffind input[type=search]:focus{outline:none;border-color:var(--acc);box-shadow:0 0 0 1px var(--acc)}.ffind select{width:auto;max-width:220px;margin:0}.ffind .fsort{display:none}"
        + ".chips{display:flex;flex-wrap:wrap;gap:4px;margin:0 0 12px}.chips a{padding:3px 12px;border:1px solid transparent;border-radius:999px;color:var(--soft);font-size:13px;text-decoration:none}"
        + ".chips a:hover{background:var(--fieldhover);color:var(--fg)}.chips a[aria-current]{background:var(--here);border-color:var(--fieldline);color:var(--fg);font-weight:600}"
        + ".selbar{display:flex;align-items:center;flex-wrap:wrap;gap:8px;min-height:44px;margin:0 0 12px;padding:6px 8px 6px 14px;border:1px solid var(--acc);border-radius:10px;background:color-mix(in srgb,var(--acc) 12%,transparent)}"
        + ".selbar .what{flex:1;font-weight:600;font-variant-numeric:tabular-nums}.manage>section>form.fpick{display:block;margin:0}"
        // A row: its checkbox, its kind, its name, the columns and its menu. Selected, it takes the selection's tint.
        + ".frow{display:grid;grid-template-columns:18px 28px minmax(0,1fr) minmax(0,120px) 62px 78px 66px 28px;gap:12px;align-items:center;min-height:52px;padding:8px 12px 8px 16px}"
        + ".frow:has(.pick:checked){background:color-mix(in srgb,var(--acc) 12%,transparent)}.fhead{min-height:38px;padding-top:6px;padding-bottom:6px;font-size:12.5px;font-weight:500}.fhead .fname{grid-column:span 2}"
        + "a.fh{color:var(--muted);text-decoration:none;white-space:nowrap}a.fh:hover,a.fh[aria-current]{color:var(--fg)}.num{text-align:right;font-variant-numeric:tabular-nums}"
        + ".ck{display:flex;align-items:center;margin:0}.ck input{width:16px;height:16px;margin:0;accent-color:var(--acc);cursor:pointer}"
        + ".ti{width:28px;height:28px;display:flex;align-items:center;justify-content:center;border:1px solid var(--line);border-radius:6px;background:var(--field);color:var(--soft)}"
        + ".fn{min-width:0;overflow-wrap:anywhere;font-weight:600}.fn small{display:none;margin-top:1px;color:var(--muted);font-size:13px;font-weight:400}"
        + ".fc{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:var(--muted);font-size:13px}"
        + ".fdet{padding:12px 16px 14px 74px}.fdet dl{margin:0}.fdet .btns{margin-top:12px}a.fmore{display:block;padding:12px;text-align:center;color:var(--soft);text-decoration:none}a.fmore:hover{background:var(--rowhover);color:var(--fg)}"
        + ".pop hr{margin:4px 0;border:0;border-top:1px solid var(--fieldline)}"
        // Narrow (by the page's own width, so a window just wide enough to keep the side list folds too): the columns fold into the line under the name, and the
        // sort is a list in place of the headers; the header keeps its checkbox, which alone selects the files not shown yet.
        + "@container(max-width:680px){.frow{grid-template-columns:18px 28px minmax(0,1fr) 28px;gap:10px;padding:10px 8px 10px 12px}.fc,.fhead .fh:not(.fname){display:none}"
        + ".fn small{display:block}.ffind .fsort{display:block}.ffind select{flex:1}.fdet{padding-left:12px}}";

    /// <summary>
    /// The Files page's script: choosing in a filter's list sends it; the selection's count and size in the bar that takes the filters' place while anything is
    /// selected; the header's checkbox, which selects every file the filter matches (those not on the page yet too, named by the form); the selection kept across
    /// Show more; Delete's one field of ids; Download of the selection as one browser download each, one after another (the door takes two connections from an
    /// address at a time, and a download holds one throughout: three at once dropped the third); Clear; and a row menu's Select. Allowed by its hash
    /// (<see cref="FilesScriptHash"/>). Its sizes are ServerStorage.Size's, written again: a sum of the selection is only known here.
    /// </summary>
    internal const string FilesScript = """
(function(){
var find=document.getElementById('file-find');
if(find)find.addEventListener('change',function(e){if(e.target.tagName==='SELECT')find.submit()});
var f=document.getElementById('file-pick');if(!f)return;
var all=document.getElementById('file-all'),bar=document.getElementById('file-sel'),tools=document.getElementById('file-tools'),what=document.getElementById('file-sel-what');
var field=document.getElementById('file-ids'),get=f.querySelector('[data-files=download]'),list=f.getAttribute('data-list'),store=window.sessionStorage,key='server-page-files';
var rest=(f.getAttribute('data-rest')||'').split(' ').filter(Boolean),every=false;
function boxes(){return Array.prototype.slice.call(f.querySelectorAll('input.pick'))}
function on(){return boxes().filter(function(b){return b.checked})}
function sz(b){return b>=1073741824?(b/1073741824).toFixed(1)+' GB':b>=1048576?(b/1048576).toFixed(1)+' MB':Math.max(1,Math.ceil(b/1024))+' KB'}
function show(){
var picked=on(),n=picked.length,s=0;picked.forEach(function(b){s+=+b.getAttribute('data-size')});
if(every){n=+f.getAttribute('data-count');s=+f.getAttribute('data-size')}
bar.hidden=n===0;if(tools)tools.hidden=n>0;
what.textContent=n.toLocaleString('en-US')+' selected · '+sz(s);
if(all){all.checked=every||(n>0&&n===boxes().length&&rest.length===0);all.indeterminate=!all.checked&&n>0}
}
function ids(){return (every?boxes():on()).map(function(b){return b.value}).concat(every?rest:[])}
try{var kept=JSON.parse(store.getItem(key)||'null');store.removeItem(key);
if(kept&&kept.list===list&&kept.shown===+f.getAttribute('data-shown')){every=kept.every;var named={};kept.ids.forEach(function(id){named[id]=1});boxes().forEach(function(b){if(every||named[b.value])b.checked=true})}}catch(e){}
var more=f.querySelector('a.fmore');
if(more)more.addEventListener('click',function(e){if(e.button!==0||e.ctrlKey||e.metaKey||e.shiftKey||e.altKey)return;
try{store.setItem(key,JSON.stringify({list:list,shown:+new URL(more.href).searchParams.get('shown'),every:every,ids:every?[]:ids()}))}catch(x){}});
f.addEventListener('change',function(e){var t=e.target;
if(t===all){every=all.checked;boxes().forEach(function(b){b.checked=every})}
else if(t.classList.contains('pick')&&!t.checked)every=false;
show()});
f.addEventListener('submit',function(){field.value=ids().join(' ')});
function named(r){var m=/filename\*=UTF-8''([^;]+)/i.exec(r.headers.get('Content-Disposition')||'');try{return m?decodeURIComponent(m[1]):''}catch(e){return ''}}
function fetchOne(id){return fetch(f.getAttribute('data-download')+encodeURIComponent(id),{credentials:'same-origin'}).then(function(r){
if(!r.ok||!r.headers.get('Content-Disposition'))throw new Error('not a file');var name=named(r);
return r.blob().then(function(b){var u=URL.createObjectURL(b),a=document.createElement('a');a.href=u;a.download=name;document.body.appendChild(a);a.click();a.remove();setTimeout(function(){URL.revokeObjectURL(u)},2000)})})}
f.addEventListener('click',function(e){var b=e.target.closest?e.target.closest('[data-files]'):null;if(!b)return;var act=b.getAttribute('data-files');
if(act==='clear'){every=false;boxes().forEach(function(x){x.checked=false});show()}
else if(act==='select'){var x=document.getElementById('pick-'+b.getAttribute('data-id'));if(x)x.checked=true;var d=b.closest('details');if(d)d.removeAttribute('open');show()}
else if(act==='download'&&!get.disabled){var queue=ids(),i=0,failed=0;get.disabled=true;
(function next(){if(i>=queue.length){get.disabled=false;if(failed)what.textContent=failed===1?'1 file couldn\'t be downloaded.':failed.toLocaleString('en-US')+' files couldn\'t be downloaded.';return}
fetchOne(queue[i++]).catch(function(){failed++}).then(next)})()}});
show();
})();
""";

    /// <summary>The Content-Security-Policy source that lets <see cref="FilesScript"/> run.</summary>
    internal static readonly string FilesScriptHash = "sha256-" + Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(FilesScript)));
}
