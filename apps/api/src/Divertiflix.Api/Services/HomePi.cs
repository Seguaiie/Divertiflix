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
            var node = await GetAsync("/api/etat", ct);
            if (node is not JsonObject obj || obj["capteurs"] is not JsonArray) throw new HomePiException("Réponse inattendue de la station de capteurs.");
            obj.Remove("historique");
            foreach (var capteur in ((JsonArray)obj["capteurs"]!).OfType<JsonObject>())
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

    /// <summary>Série des 24 dernières heures (une ligne par minute) : { colonnes, lignes }.</summary>
    public async Task<JsonNode> SerieAsync(CancellationToken ct)
    {
        var node = await GetAsync("/api/serie", ct);
        return node is JsonObject { } o && o["colonnes"] is JsonArray && o["lignes"] is JsonArray ? o : throw new HomePiException("Réponse inattendue de la station de capteurs.");
    }

    private async Task<JsonNode?> GetAsync(string path, CancellationToken ct)
    {
        if (!options.Value.Configured) throw new HomePiException("Station de capteurs non configurée (Iot__Url).");
        try
        {
            using var res = await http.GetAsync(options.Value.Url.TrimEnd('/') + path, ct);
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
