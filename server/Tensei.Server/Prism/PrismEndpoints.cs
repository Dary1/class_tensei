using System.Text.RegularExpressions;
using Tensei.Server.Infra;

namespace Tensei.Server.Prism;

/// <summary>Teacher-only endpoints of the prism print page (REQ-0018): sheet-count preview, job status, the PDF
/// (inline or download) and unit thumbnails. Avatar images and PDFs are never public.</summary>
public static class PrismEndpoints
{
    static readonly Regex IdRe = new("^[a-z][a-z0-9_]{1,19}$");
    static readonly Regex JobRe = new("^[0-9a-f]{12}$");

    public static PrismOptions OptionsFrom(IQueryCollection q) => new PrismOptions(
        Margin: double.TryParse(q["margin"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m) ? m : 5,
        Gap: double.TryParse(q["gap"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var g) ? g : 3,
        Guide: q["guide"] != "off", Paper: q["paper"].ToString() is { Length: > 0 } p ? p : "auto", ShareCuts: q["share"] != "off").Clamp();

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/admin/prism");
        g.MapGet("/plan", async (HttpContext ctx, PrismService prism) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            var ids = ctx.Request.Query["ids"].ToString();
            if (ids.Length > 2000) return Results.BadRequest();
            var res = await prism.PlanAsync(ids, OptionsFrom(ctx.Request.Query), ctx.RequestAborted);
            return Results.Text(res.ToJsonString(), "application/json");
        }).RequireTeacher();
        g.MapGet("/jobs/{id}/status", (string id, PrismService prism, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "private, no-store";
            return JobRe.IsMatch(id) && prism.Get(id) is { Kind: "pdf" } j ? Results.Text(j.ToJson().ToJsonString(), "application/json") : Results.NotFound();
        }).RequireTeacher();
        g.MapGet("/jobs/{id}/pdf", (string id, HttpContext ctx, PrismService prism) =>
        {
            if (!JobRe.IsMatch(id) || prism.Get(id) is not { Status: "done", Kind: "pdf" } j || !File.Exists(j.PdfPath)) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "private, no-store";
            var name = $"koma-{DateTime.Now:yyyyMMdd-HHmm}-{id[..6]}.pdf";
            return ctx.Request.Query["download"] == "1"
                ? Results.File(j.PdfPath, "application/pdf", name)
                : Results.File(j.PdfPath, "application/pdf");   // inline (opens in the browser's viewer)
        }).RequireTeacher();
        g.MapGet("/face/{id}.png", (string id, PrismService prism, HttpContext ctx) =>
        {
            if (!IdRe.IsMatch(id)) return Results.NotFound();
            var f = Path.Combine(prism.FacesDir, id + ".png");
            ctx.Response.Headers.CacheControl = "private, no-store";   // REQ-0019 D3: derived from (possibly private) avatars
            return File.Exists(f) ? Results.File(f, "image/png") : Results.NotFound();
        }).RequireTeacher();
    }
}
