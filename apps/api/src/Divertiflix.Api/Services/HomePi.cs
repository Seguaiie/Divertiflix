using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace Divertiflix.Api.Services;

/// <summary>
/// Station de capteurs de la maison (Raspberry Pi « homepi » : DHT11, HC-SR04), section « Iot » de la configuration.
/// Son API HTTP est lue côté serveur : le navigateur du personnel ne lui parle jamais (pas de contenu mixte ni de CORS).
/// </summary>
public sealed class IotOptions
{
    /// <summary>Adresse de l'API du Pi (tableau de bord, /api/etat, /api/serie). Vide : intégration désactivée.</summary>
    public string Url { get; set; } = "http://192.168.6.95:8080";
    /// <summary>Tableau Grafana des capteurs (lien seulement).</summary>
    public string GrafanaUrl { get; set; } = "http://192.168.6.82:3000/d/divertiflix-iot";
    /// <summary>Courtier MQTT où le Pi publie (affichage seulement).</summary>
    public string Broker { get; set; } = "192.168.6.81:8883 (TLS)";
    /// <summary>
    /// Responsable de chaque capteur (nom du capteur → personne), ex. Iot__Responsables__dht11=Émilien dans .env.
    /// Remplace le responsable annoncé par le Pi ; un capteur absent de la liste garde celui du Pi.
    /// </summary>
    public Dictionary<string, string> Responsables { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// Stations secondaires au même format (/api/etat, /api/serie), ex. la photorésistance : Iot__Stations__0=http://192.168.6.95:8081.
    /// Leurs capteurs et leurs colonnes s'ajoutent à ceux de la station principale ; une station muette n'empêche pas l'affichage du reste.
    /// </summary>
    public List<string> Stations { get; set; } = [];

    internal IEnumerable<string> ValidStations => Stations.Where(s => Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme is "http" or "https").Distinct();

    public bool Configured => Uri.TryCreate(Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";
}

/// <summary>Erreur lisible pour le personnel (Pi injoignable, réponse inattendue).</summary>
public sealed class HomePiException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Client de l'API du Pi. L'état complet pèse ~30 Ko, dont l'historique brut de chaque mesure : il est retiré (la série minute par
/// minute de /api/serie le remplace). Un cache de 2 s évite qu'un onglet par membre du personnel multiplie les lectures du Pi.
/// </summary>
public sealed class HomePiClient(HttpClient http, IOptions<IotOptions> options, TimeProvider clock)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static (DateTimeOffset At, JsonNode Node)? _etat;

    public IotOptions Options => options.Value;

    public async Task<JsonNode> EtatAsync(CancellationToken ct)
    {
        if (_etat is { } c && clock.GetUtcNow() - c.At < TimeSpan.FromSeconds(2)) return c.Node.DeepClone();
        await Gate.WaitAsync(ct);
        try
        {
            if (_etat is { } c2 && clock.GetUtcNow() - c2.At < TimeSpan.FromSeconds(2)) return c2.Node.DeepClone();
            var extras = options.Value.ValidStations.Select(u => (Url: u, Task: TryGetAsync(u, "/api/etat", ct))).ToList();
            var node = await GetAsync(options.Value.Url, "/api/etat", ct);
            if (node is not JsonObject obj || obj["capteurs"] is not JsonArray capteurs) throw new HomePiException("Réponse inattendue de la station de capteurs.");
            obj.Remove("historique");
            // Stations secondaires : leurs capteurs rejoignent la liste ; une station en panne est signalée, sans masquer le reste.
            var stations = new JsonArray();
            foreach (var (url, task) in extras)
            {
                var (extra, error) = await task;
                if (extra is JsonObject eo && eo["capteurs"] is JsonArray ec)
                {
                    foreach (var sc in ec.OfType<JsonObject>()) capteurs.Add(sc.DeepClone());
                    stations.Add(new JsonObject { ["url"] = url, ["appareil"] = eo["appareil"]?.DeepClone(), ["ok"] = true });
                }
                else stations.Add(new JsonObject { ["url"] = url, ["ok"] = false, ["erreur"] = error ?? "Réponse inattendue." });
            }
            obj["stations"] = stations;
            foreach (var capteur in capteurs.OfType<JsonObject>())
                if (capteur["nom"]?.GetValueKind() == System.Text.Json.JsonValueKind.String
                    && options.Value.Responsables.TryGetValue(capteur["nom"]!.GetValue<string>(), out var who) && !string.IsNullOrWhiteSpace(who))
                    capteur["proprietaire"] = who.Trim();
            if (obj["evenements"] is JsonArray ev && ev.Count > 20)
                obj["evenements"] = new JsonArray(ev.Take(20).Select(e => e?.DeepClone()).ToArray());
            _etat = (clock.GetUtcNow(), obj);
            return obj.DeepClone();
        }
        finally { Gate.Release(); }
    }

    /// <summary>
    /// Série des 24 dernières heures (une ligne par minute) : { colonnes, lignes }. Les colonnes des stations secondaires s'ajoutent à
    /// droite, alignées sur la minute (null là où une station n'a rien mesuré).
    /// </summary>
    public async Task<JsonNode> SerieAsync(CancellationToken ct)
    {
        var extras = options.Value.ValidStations.Select(u => TryGetAsync(u, "/api/serie", ct)).ToList();
        var node = await GetAsync(options.Value.Url, "/api/serie", ct);
        if (node is not JsonObject o || o["colonnes"] is not JsonArray cols || o["lignes"] is not JsonArray rows)
            throw new HomePiException("Réponse inattendue de la station de capteurs.");
        foreach (var task in extras)
        {
            if ((await task).Node is not JsonObject e || e["colonnes"] is not JsonArray ecols || e["lignes"] is not JsonArray erows) continue;
            var names = ecols.Select(c => c?.GetValue<string>()).ToList();
            var ts = names.IndexOf("ts");
            var added = names.Select((n, i) => (n, i)).Where(x => x.i != ts && x.n is not null && !cols.Any(c => c?.GetValue<string>() == x.n)).ToList();
            if (ts < 0 || added.Count == 0) continue;
            var byMinute = new Dictionary<long, JsonArray>();
            foreach (var r in erows.OfType<JsonArray>())
                if (r.Count > ts && r[ts] is JsonValue v && v.TryGetValue<double>(out var t)) byMinute[(long)t / 60 * 60] = r;
            foreach (var (n, _) in added) cols.Add(n);
            foreach (var r in rows.OfType<JsonArray>())
            {
                var minute = r.Count > 0 && r[0] is JsonValue tv && tv.TryGetValue<double>(out var t0) ? (long)t0 / 60 * 60 : long.MinValue;
                byMinute.TryGetValue(minute, out var match);
                foreach (var (_, i) in added) r.Add(match is not null && match.Count > i ? match[i]?.DeepClone() : null);
            }
        }
        return o;
    }

    /// <summary>Station secondaire : (réponse, null) ou (null, erreur lisible), jamais d'exception ; 4 s au plus.</summary>
    private async Task<(JsonNode? Node, string? Error)> TryGetAsync(string baseUrl, string path, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(4));
        try { return (await GetAsync(baseUrl, path, cts.Token), null); }
        catch (HomePiException ex) { return (null, ex.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (null, "La station ne répond pas."); }
    }

    private async Task<JsonNode?> GetAsync(string baseUrl, string path, CancellationToken ct)
    {
        if (!options.Value.Configured) throw new HomePiException("Station de capteurs non configurée (Iot__Url).");
        try
        {
            using var res = await http.GetAsync(baseUrl.TrimEnd('/') + path, ct);
            if (!res.IsSuccessStatusCode) throw new HomePiException($"La station de capteurs a répondu {(int)res.StatusCode}.");
            await using var body = await res.Content.ReadAsStreamAsync(ct);
            return await JsonNode.ParseAsync(body, cancellationToken: ct);
        }
        catch (HttpRequestException ex) { throw new HomePiException("Station de capteurs injoignable.", ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new HomePiException("La station de capteurs ne répond pas.", ex); }
        catch (System.Text.Json.JsonException ex) { throw new HomePiException("Réponse illisible de la station de capteurs.", ex); }
    }

    /// <summary>Pour les tests : oublie l'état en cache.</summary>
    public static void ResetCache() => _etat = null;
}
