using System.Text;
using Microsoft.AspNetCore.Http;

namespace MessageLink.Server.Network;

// Light or dark (owner, 2026-11-29): the page follows the browser's own setting (prefers-color-scheme), and About's Theme line overrides it for that browser alone,
// kept in a cookie of its own, since a phone in dark mode and a PC in light mode are each their person's choice. The page draws every colour from the properties on
// `html` (Style); the light set is the same names again, applied under the browser's setting unless `html.t-dark`, and always under `html.t-light`. Nothing about it
// is kept on the server.
internal sealed partial class ServerPage
{
    /// <summary>The cookie the Theme line sets: <c>light</c> or <c>dark</c>; none follows the browser.</summary>
    public const string ThemeCookie = "__Host-messages-theme";

    private static readonly (string Id, string Name)[] Themes = [("system", "Use system setting"), ("light", "Light"), ("dark", "Dark")];

    private static IEnumerable<Route> ThemeRoutes => [new("/theme", Verbs.Post, (page, call) => page.ThemeAsync(call))];

    // The browser's override, as the page is drawn with it: only the two words are taken.
    private static string? ThemeOf(HttpRequest request) => request.Cookies[ThemeCookie] switch { "light" => "light", "dark" => "dark", _ => null };

    private Task ThemeAsync(Call call)
    {
        var chosen = call.Field("theme");
        if (!Themes.Any(theme => theme.Id == chosen)) return PlainAsync(call.Context, StatusCodes.Status400BadRequest, "That isn't a theme the page has.");
        // A year, refreshed by every choice: the browser keeps it, nothing on the server does.
        var options = new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true, Expires = time.GetUtcNow().AddYears(1) };
        if (chosen == "system") call.Response.Cookies.Delete(ThemeCookie, options);
        else call.Response.Cookies.Append(ThemeCookie, chosen, options);
        Redirect(call.Response, "/#row-theme");
        return Task.CompletedTask;
    }

    // About's Theme line: the three choices as one row of buttons, the one in use pressed.
    private static string ThemeRow(HttpRequest request, string token)
    {
        var current = ThemeOf(request) ?? "system";
        var form = new StringBuilder("<form class=\"plain seg\" method=\"post\" action=\"/theme\"><input type=\"hidden\" name=\"form\" value=\"").Append(Html(token)).Append("\">");
        foreach (var (id, name) in Themes)
            form.Append("<button type=\"submit\" name=\"theme\" value=\"").Append(id).Append('"').Append(id == current ? " aria-pressed=\"true\"" : " class=\"quiet\" aria-pressed=\"false\"")
                .Append('>').Append(Html(name)).Append("</button>");
        return Row("Theme", "Light or dark, for this browser only.", null, "<span class=\"acts\">" + form.Append("</form></span>"), id: "row-theme");
    }

    // The light set of the page's colours: the same properties as Style's dark set on `html`.
    private const string LightColors =
        "color-scheme:light;--bg:#f3f3f3;--side:#ebebeb;--sideline:#dadada;--here:#dfdfdf;--fg:#1b1b1b;--soft:#3d3d3d;--muted:#5f5f5f;--faint:#6e6e6e;--box:#fff;--rowhover:#f6f6f6;"
        + "--line:#e0e0e0;--hair:#ebebeb;--field:#fff;--fieldhover:#f4f4f4;--fieldline:#c9c9c9;--pop:#fff;--popshadow:rgba(0,0,0,.16);--switchoff:#c4c4c4;--knob:#fff;--knoboff:#fff;"
        + "--acc:#2f62d8;--acchover:#2755c2;--link:#1d4fc4;--warn:#9a5b00;--warnbg:rgba(245,165,36,.12);--warnline:rgba(186,120,0,.45);--danger:#c42b1c;--dangerhover:#ad2517;--danger-ink:#b3261e;"
        + "--on-danger:#fff;--on-accent:#fff;--inset:#f4f4f4;--good:#2d7a4b";

    // Under the browser's light setting unless the browser chose dark, and always when it chose light. The buttons of a choice sit together.
    private const string ThemeStyle =
        "@media(prefers-color-scheme:light){html:not(.t-dark){" + LightColors + "}}html.t-light{" + LightColors + "}"
        + "form.seg{display:inline-flex;flex-wrap:wrap;gap:6px}form.seg button[aria-pressed=true]{cursor:default}";
}
