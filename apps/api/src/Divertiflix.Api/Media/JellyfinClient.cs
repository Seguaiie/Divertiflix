using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Divertiflix.Domain;
using Microsoft.Extensions.Options;

namespace Divertiflix.Api.Media;

/// <summary>Connexion au serveur Jellyfin (section « Jellyfin » : Jellyfin__Url, Jellyfin__ApiKey dans .env). Inactif tant que la clé manque.</summary>
public sealed class JellyfinOptions
{
    /// <summary>Adresse de base, publiée par Traefik (certificat Step CA).</summary>
    public string Url { get; set; } = "https://jellyfin.home.arpa";

    /// <summary>Clé d'API (Jellyfin → Tableau de bord → Clés API). Reste côté serveur : jamais envoyée au navigateur.</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>Intervalle de synchronisation automatique du catalogue ; 0 la désactive (le bouton d'administration reste disponible).</summary>
    public int SyncMinutes { get; set; } = 60;

    /// <summary>Débit maximal demandé au transcodage HLS (bits/s).</summary>
    public int MaxBitrate { get; set; } = 20_000_000;

    public bool Configured =>
        ApiKey.Length > 0 && Uri.TryCreate(Url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp);
}

/// <summary>Film ou série de Jellyfin, au format du catalogue.</summary>
public sealed record JellyfinItem(
    string Id, TitleKind Kind, string Name, string Synopsis, int? Year, int Minutes, string? Genre, double? Rating, string? Maturity,
    string? Director, List<string> Cast, List<string> Keywords, bool HasPoster, bool HasBackdrop, DateTime? AddedAt);

/// <summary>
/// Client de l'API REST de Jellyfin. La clé est posée ici, dans l'en-tête Authorization, à chaque requête : le navigateur ne parle jamais
/// à Jellyfin, et la clé n'apparaît dans aucune URL (donc dans aucune liste HLS relayée).
/// </summary>
public sealed partial class JellyfinClient(HttpClient http, IOptions<JellyfinOptions> options)
{
    /// <summary>Source des titres importés (colonne Title.ExternalSource).</summary>
    public const string Source = "Jellyfin";

    /// <summary>Préfixe de Title.StreamUrl pour un film ou une série servis par Jellyfin : « jf:{identifiant} ».</summary>
    public const string StreamPrefix = "jf:";

    /// <summary>Identifiant d'appareil annoncé à Jellyfin (sessions et transcodages).</summary>
    public const string DeviceId = "divertiflix-server";

    public bool Configured => options.Value.Configured;
    public JellyfinOptions Options => options.Value;

    /// <summary>Identifiants Jellyfin : 32 caractères hexadécimaux. Tout le reste est refusé avant d'aller dans une URL.</summary>
    public static bool IsSafeId(string? id) => id is { Length: 32 } && HexId().IsMatch(id);

    [GeneratedRegex("^[0-9a-fA-F]{32}$")] private static partial Regex HexId();
    [GeneratedRegex("<[^>]+>")] private static partial Regex Tags();

    private HttpRequestMessage Request(HttpMethod method, string pathAndQuery)
    {
        var req = new HttpRequestMessage(method, options.Value.Url.TrimEnd('/') + pathAndQuery);
        req.Headers.TryAddWithoutValidation("Authorization",
            $"MediaBrowser Client=\"Divertiflix\", Device=\"Divertiflix\", DeviceId=\"{DeviceId}\", Version=\"1.0.0\", Token=\"{options.Value.ApiKey}\"");
        return req;
    }

    private async Task<JsonDocument> GetJsonAsync(string pathAndQuery, CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, pathAndQuery);
        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        await using var body = await res.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(body, cancellationToken: ct);
    }

    /// <summary>Tous les films et séries de toutes les bibliothèques (pages de 200).</summary>
    public async Task<List<JellyfinItem>> ListItemsAsync(CancellationToken ct)
    {
        var items = new List<JellyfinItem>();
        const int pageSize = 200;
        for (var start = 0; start < 200_000; start += pageSize)
        {
            using var doc = await GetJsonAsync(
                "/Items?IncludeItemTypes=Movie,Series&Recursive=true&IsMissing=false&SortBy=SortName&SortOrder=Ascending" +
                "&Fields=Overview,Genres,People,Tags,OfficialRating,DateCreated,ProductionYear" +
                $"&EnableImageTypes=Primary,Backdrop&ImageTypeLimit=1&StartIndex={start}&Limit={pageSize}", ct);
            var page = doc.RootElement.GetProperty("Items");
            foreach (var e in page.EnumerateArray())
                if (ToItem(e) is { } item) items.Add(item);
            var total = doc.RootElement.TryGetProperty("TotalRecordCount", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : 0;
            if (page.GetArrayLength() < pageSize || start + pageSize >= total) break;
        }
        return items;
    }

    internal static JellyfinItem? ToItem(JsonElement e)
    {
        var id = Text(e, "Id");
        var kind = Text(e, "Type") switch { "Movie" => TitleKind.Movie, "Series" => TitleKind.Series, _ => (TitleKind?)null };
        if (!IsSafeId(id) || kind is null) return null;

        var people = e.TryGetProperty("People", out var p) && p.ValueKind == JsonValueKind.Array ? p.EnumerateArray().ToList() : [];
        string? Person(JsonElement x) => Cut(Text(x, "Name"), 200);
        var ticks = e.TryGetProperty("RunTimeTicks", out var rt) && rt.ValueKind == JsonValueKind.Number ? rt.GetInt64() : 0;
        var genres = Strings(e, "Genres");
        var name = Cut(Text(e, "Name"), 200);

        return new JellyfinItem(
            id!.ToLowerInvariant(),
            kind.Value,
            string.IsNullOrWhiteSpace(name) ? "Sans titre" : name.Trim(),
            Cut(Tags().Replace(Text(e, "Overview") ?? "", " ").Trim(), 4000) ?? "",
            e.TryGetProperty("ProductionYear", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetInt32() : null,
            (int)Math.Clamp(Math.Round(ticks / (double)TimeSpan.TicksPerMinute), 0, 100000),
            genres.FirstOrDefault() is { } g ? Cut(g, 60) : null,
            e.TryGetProperty("CommunityRating", out var r) && r.ValueKind == JsonValueKind.Number ? Math.Round(r.GetDouble(), 1) : null,
            Maturity(Text(e, "OfficialRating")),
            people.Where(x => Text(x, "Type") == "Director").Select(Person).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)),
            people.Where(x => Text(x, "Type") == "Actor").Select(Person).OfType<string>().Where(s => s.Length > 0).Take(8).ToList(),
            genres.Concat(Strings(e, "Tags")).Select(k => Cut(k, 60)!.ToLowerInvariant()).Distinct().Take(12).ToList(),
            e.TryGetProperty("ImageTags", out var it) && it.ValueKind == JsonValueKind.Object && it.TryGetProperty("Primary", out _),
            e.TryGetProperty("BackdropImageTags", out var bt) && bt.ValueKind == JsonValueKind.Array && bt.GetArrayLength() > 0,
            DateTime.TryParse(Text(e, "DateCreated"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var added) ? added : null);
    }

    /// <summary>Classification Jellyfin (MPAA, TV, CNC, Québec…) → niveaux du portail (TP, 8+, 13+, 16+, 18+). Inconnue : null.</summary>
    public static string? Maturity(string? rating)
    {
        if (string.IsNullOrWhiteSpace(rating)) return null;
        var r = rating.Trim().ToUpperInvariant();
        var dash = r.IndexOf('-');
        if (dash > 0 && r[..dash] is "FR" or "CA" or "US" or "DE" or "GB" or "QC") r = r[(dash + 1)..];   // « FR-12 », « CA-13+ »
        return r switch
        {
            "G" or "TV-Y" or "TV-G" or "U" or "TP" or "G-TP" or "0" or "ALL" or "APPROVED" => "TP",
            "PG" or "TV-Y7" or "TV-Y7-FV" or "TV-PG" or "8+" or "6" or "7" or "10" => "8+",
            "PG-13" or "TV-14" or "12" or "13" or "13+" or "12A" or "14A" or "14" => "13+",
            "R" or "15" or "16" or "16+" => "16+",
            "NC-17" or "TV-MA" or "18" or "18+" or "R18" or "X" or "XXX" => "18+",
            _ => null,
        };
    }

    /// <summary>
    /// L'élément à lire pour un titre : le film lui-même, ou, pour une série, le premier épisode (saison 1, épisode 1 ; les épisodes
    /// spéciaux de la saison 0 passent après). Null si la série n'a encore aucun épisode.
    /// </summary>
    public async Task<string?> PlayableIdAsync(string itemId, TitleKind kind, CancellationToken ct)
    {
        if (!IsSafeId(itemId)) return null;
        if (kind != TitleKind.Series) return itemId;
        using var doc = await GetJsonAsync($"/Shows/{itemId}/Episodes?IsMissing=false&Fields=ParentIndexNumber", ct);
        var episodes = doc.RootElement.GetProperty("Items").EnumerateArray()
            .Select(e => (Id: Text(e, "Id"), Season: Num(e, "ParentIndexNumber"), Number: Num(e, "IndexNumber")))
            .Where(e => IsSafeId(e.Id))
            .OrderBy(e => e.Season is 0 or null ? int.MaxValue : e.Season).ThenBy(e => e.Number ?? int.MaxValue)
            .ToList();
        return episodes.Count > 0 ? episodes[0].Id!.ToLowerInvariant() : null;
    }

    /// <summary>
    /// Adresse (côté Jellyfin) de la liste HLS principale d'un élément : H.264 + AAC stéréo, que tous les navigateurs lisent. Jellyfin
    /// copie les flux déjà compatibles et ne transcode que le reste.
    /// </summary>
    /// <remarks>VideoBitrate et AudioBitrate sont indispensables : sans eux, Jellyfin retombe sur 256 kbit/s (416 px de large), quel que soit MaxStreamingBitrate.</remarks>
    public string MasterPlaylistPath(string itemId, string playSessionId)
    {
        const int audioBitrate = 192_000;
        var max = Math.Max(1_000_000, options.Value.MaxBitrate);
        return $"/Videos/{itemId}/master.m3u8?MediaSourceId={itemId}&DeviceId={DeviceId}&PlaySessionId={playSessionId}" +
               $"&VideoCodec=h264&AudioCodec=aac&TranscodingMaxAudioChannels=2&SegmentContainer=ts&MinSegments=1&BreakOnNonKeyFrames=true" +
               $"&MaxStreamingBitrate={max}&VideoBitrate={max - audioBitrate}&AudioBitrate={audioBitrate}" +
               // Sous-titres texte (externes, ex. Bazarr, ou intégrés) annoncés comme pistes HLS WebVTT : le menu du lecteur les propose, aucun n'est incrusté.
               "&SubtitleMethod=Hls";
    }

    /// <summary>GET brut vers Jellyfin (images, listes et segments HLS), réponse lue en flux. L'appelant libère la réponse.</summary>
    public async Task<HttpResponseMessage> GetRawAsync(string pathAndQuery, CancellationToken ct)
    {
        using var req = Request(HttpMethod.Get, pathAndQuery);
        return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Num(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

    private static IEnumerable<string> Strings(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(s => s.Trim().Length > 0)
            : [];

    private static string? Cut(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
