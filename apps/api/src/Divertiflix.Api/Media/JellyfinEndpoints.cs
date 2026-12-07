using System.Text.RegularExpressions;
using Divertiflix.Api.Auth;
using Divertiflix.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Divertiflix.Api.Media;

/// <summary>
/// Relais vers Jellyfin : affiches et fonds publics (comme les visuels du catalogue), flux HLS derrière un jeton signé.
/// Le navigateur ne voit jamais l'adresse de Jellyfin ni sa clé ; il n'a pas non plus besoin d'approuver l'autorité Step CA.
/// </summary>
public static partial class JellyfinEndpoints
{
    /// <summary>
    /// Fichiers HLS que Jellyfin produit : la liste maîtresse, la liste de la variante, ses segments (hls1/main/0.ts) et, pour chaque piste de
    /// sous-titres texte (SRT de Bazarr, ASS intégré…), sa liste et ses segments WebVTT ({id}/Subtitles/{index}/subtitles.m3u8, stream.vtt).
    /// </summary>
    [GeneratedRegex(@"^(master\.m3u8|main\.m3u8|hls1/[A-Za-z0-9_-]{1,40}/[0-9]{1,6}\.(ts|mp4|m4s)|(?<sub>[0-9a-fA-F]{32})/Subtitles/[0-9]{1,3}/(subtitles\.m3u8|stream\.vtt))$")]
    private static partial Regex HlsFile();

    /// <summary>
    /// Une clé d'API dans une URL (Jellyfin la recopie dans ses listes, y compris dans les attributs URI="…" des sous-titres) : retirée avant
    /// d'atteindre le navigateur. Le guillemet arrête la valeur, pour ne pas manger la fin de l'attribut.
    /// </summary>
    [GeneratedRegex(@"([?&])(?:api_key|ApiKey)=[^&\s""]*(&?)", RegexOptions.IgnoreCase)]
    private static partial Regex KeyParam();

    /// <summary>Retire le paramètre sans laisser de « ? » ou « & » orphelin.</summary>
    private static string StripKey(string s) =>
        KeyParam().Replace(s, m => m.Groups[1].Value == "?" ? (m.Groups[2].Value == "&" ? "?" : "") : m.Groups[2].Value);

    private static string ContentType(string file) => Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".m3u8" => "application/vnd.apple.mpegurl",
        ".ts" => "video/mp2t",
        ".m4s" => "video/iso.segment",
        ".mp4" => "video/mp4",
        ".vtt" => "text/vtt",
        _ => "application/octet-stream",
    };

    public static void Map(WebApplication app)
    {
        // Affiche ou fond : seulement pour un titre déjà au catalogue (le relais n'ouvre pas tout Jellyfin).
        app.MapGet("/api/media/jf/image/{id}/{type}", async Task<IResult> (string id, string type, DivertiflixDbContext db, JellyfinClient jf, HttpContext http, CancellationToken ct) =>
        {
            var (kind, width) = type switch { "primary" => ("Primary", 600), "backdrop" => ("Backdrop", 1600), _ => ("", 0) };
            if (!jf.Configured || width == 0 || !JellyfinClient.IsSafeId(id)) return Results.NotFound();
            id = id.ToLowerInvariant();
            if (!await db.Titles.AsNoTracking().AnyAsync(t => t.ExternalSource == JellyfinClient.Source && t.ExternalId == id, ct)) return Results.NotFound();
            try
            {
                var res = await jf.GetRawAsync($"/Items/{id}/Images/{kind}?maxWidth={width}&quality=85", ct);
                http.Response.RegisterForDispose(res);
                var mediaType = res.Content.Headers.ContentType?.MediaType;
                if (!res.IsSuccessStatusCode || mediaType is null || !mediaType.StartsWith("image/", StringComparison.Ordinal)) return Results.NotFound();
                http.Response.Headers.CacheControl = "public, max-age=86400";
                return Results.Stream(await res.Content.ReadAsStreamAsync(ct), mediaType);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { return Results.StatusCode(StatusCodes.Status502BadGateway); }
        }).RequireRateLimiting("media");

        // Flux HLS. Le jeton (lié à l'utilisateur et à l'élément Jellyfin) est dans le chemin : les URL relatives des listes en héritent.
        // La chaîne de requête (PlaySessionId, débit…) est celle que Jellyfin a écrite dans ses listes : elle lui est rendue telle quelle.
        app.MapGet("/api/media/jf/hls/{token}/{itemId}/{**file}", async Task<IResult> (string token, string itemId, string file, StreamSigner signer, AccountGuard accounts, JellyfinClient jf, HttpContext http, CancellationToken ct) =>
        {
            if (!JellyfinClient.IsSafeId(itemId) || HlsFile().Match(file) is not { Success: true } match) return Results.NotFound();
            itemId = itemId.ToLowerInvariant();
            // Sous-titres : seulement ceux de l'élément du jeton.
            if (match.Groups["sub"].Success && !match.Groups["sub"].Value.Equals(itemId, StringComparison.OrdinalIgnoreCase)) return Results.NotFound();
            if (signer.Verify(token, JellyfinClient.StreamPrefix + itemId) is not { } userId) return Results.Unauthorized();
            if (!await accounts.IsActiveAsync(userId)) return Results.Unauthorized();
            if (!jf.Configured) return Results.NotFound();

            var query = StripKey(http.Request.QueryString.Value ?? "").TrimEnd('&', '?');
            try
            {
                var res = await jf.GetRawAsync($"/Videos/{itemId}/{file}{query}", ct);
                http.Response.RegisterForDispose(res);
                if (!res.IsSuccessStatusCode)
                {
                    if (file.EndsWith(".m3u8", StringComparison.Ordinal) && res.StatusCode == System.Net.HttpStatusCode.NotFound) return Results.NotFound();
                    // Segment pas encore prêt ou transcodage relancé : 503, que hls.js réessaie (un 404 l'arrêterait net).
                    http.Response.Headers.RetryAfter = "2";
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                }
                if (file.EndsWith(".m3u8", StringComparison.Ordinal))
                {
                    var text = StripKey(await res.Content.ReadAsStringAsync(ct));
                    http.Response.Headers.CacheControl = "private, no-cache";
                    return Results.Text(text, ContentType(file));
                }
                http.Response.Headers.CacheControl = "private, max-age=3600";
                return Results.Stream(await res.Content.ReadAsStreamAsync(ct), ContentType(file));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { return Results.StatusCode(StatusCodes.Status502BadGateway); }
        }).RequireRateLimiting("media");
    }
}
