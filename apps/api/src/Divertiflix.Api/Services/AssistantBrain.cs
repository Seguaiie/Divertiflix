using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Divertiflix.Domain;
using Divertiflix.Domain.Recommendations;

namespace Divertiflix.Api.Services;

/// <summary>
/// Réglages du modèle de langage de l'assistant (section « Assistant:Llm » ou variables Assistant__Llm__*).
/// Provider : « ollama » (modèle local, rien ne sort du réseau), « anthropic » (API Claude, clé requise) ou « none ».
/// </summary>
public sealed class AssistantLlmOptions
{
    public string Provider { get; set; } = "none";
    public string Url { get; set; } = "";
    public string Model { get; set; } = "qwen2.5:3b";
    public string ApiKey { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 25;
    public bool Enabled => Provider is "ollama" or "anthropic" && (Provider != "ollama" || Url != "") && (Provider != "anthropic" || ApiKey != "");
    public string Label => Provider == "anthropic" ? $"Claude ({Model})" : Model;
    /// <summary>Disjoncteur : après une panne, le modèle n'est réessayé qu'au bout d'une minute (l'assistant répond par les règles entre-temps).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public DateTime DownUntil { get; set; } = DateTime.MinValue;
}

/// <summary>Ce que le modèle a compris, déjà ramené au vocabulaire du catalogue (aucune valeur inventée ne survit).</summary>
public sealed record Understanding(
    IReadOnlyList<string> Genres, IReadOnlyList<string> Tags, IReadOnlyList<string> AvoidGenres, IReadOnlyList<string> AvoidTags,
    Guid? Like, string? LikeName, string? Reply);

/// <summary>
/// Couche « compréhension » de l'assistant : un modèle de langage traduit une demande libre (et la conversation qui la précède)
/// en critères du catalogue. Le modèle ne choisit jamais les titres : le moteur de recommandation le fait, avec le goût du profil.
/// Sorties contraintes : avec Ollama, un schéma JSON à énumérations (décodage contraint), avec Claude, une validation stricte.
/// Toute valeur hors vocabulaire est jetée. En cas de panne ou de délai, l'assistant retombe sur l'analyseur à règles.
/// </summary>
public sealed class AssistantBrain(HttpClient http, AssistantLlmOptions opt, ILogger<AssistantBrain> log)
{
    private static readonly ConcurrentDictionary<string, (Understanding U, DateTime At)> Cache = new();

    public bool Available => opt.Enabled && DateTime.UtcNow >= _downUntilFor;
    public string Label => opt.Label;
    private DateTime _downUntilFor { get => opt.DownUntil; set => opt.DownUntil = value; }   // disjoncteur porté par les réglages (singleton)

    public async Task<Understanding?> UnderstandAsync(IReadOnlyList<CatalogItem> catalog, IReadOnlyList<string> history, string message, string? locale, CancellationToken ct)
    {
        if (!Available) return null;
        var vocab = Vocabulary.From(catalog);
        var key = $"{opt.Provider}|{opt.Url}|{opt.Model}|{vocab.Version}|{locale}|{string.Join('␞', history)}|{message}";
        if (Cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(30)) return hit.U;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(opt.TimeoutSeconds));
        try
        {
            var started = DateTime.UtcNow;
            var raw = opt.Provider == "anthropic"
                ? await AskClaudeAsync(vocab, history, message, locale, cts.Token)
                : await AskOllamaAsync(vocab, history, message, locale, cts.Token);
            var u = vocab.Validate(raw);
            log.LogInformation("Assistant LLM {Model} : {Ms} ms, genres={G} ambiances={T} evite={A}", opt.Label,
                (int)(DateTime.UtcNow - started).TotalMilliseconds, u.Genres.Count, u.Tags.Count, u.AvoidGenres.Count + u.AvoidTags.Count);
            if (Cache.Count > 500) Cache.Clear();
            Cache[key] = (u, DateTime.UtcNow);
            return u;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw;
            _downUntilFor = DateTime.UtcNow.AddMinutes(1);
            log.LogWarning("Assistant LLM indisponible ({Error}) : retour à l'analyseur à règles pendant une minute", e.GetType().Name);
            return null;
        }
    }

    // ------------------------------------------------------------------ Invite

    private static string System(Vocabulary v, string? locale)
    {
        var en = locale?.StartsWith("en", StringComparison.OrdinalIgnoreCase) == true;
        var sb = new StringBuilder();
        sb.Append("Tu es le module de compréhension de l'assistant de Divertiflix, une plateforme de courts films, de séries et de livres audio. ");
        sb.Append("Lis la demande de la personne (et les messages précédents : la dernière demande précise, corrige ou remplace les précédentes) ");
        sb.Append("et traduis son envie en critères, en utilisant SEULEMENT les valeurs permises.\n");
        sb.Append("veut_genres / veut_ambiances : ce qu'elle a envie de voir ou d'écouter (déduis l'ambiance d'une envie floue : « pour me détendre » -> contemplatif, réconfortant). ");
        sb.Append("evite : genres ou ambiances qu'elle ne veut pas, y compris « pas trop » (« pas trop sombre » -> evite sombre). Ne mets jamais la même valeur dans veut et evite. ");
        sb.Append("Si la dernière demande dit « plutôt », « finalement », « en fait », ne garde pas les genres qu'elle remplace. ");
        sb.Append("comme : titre du catalogue cité ou clairement décrit, sinon null. ");
        sb.Append(en
            ? "reponse: one warm sentence in English, 15 words max, that says what you are looking for, without naming any title.\n"
            : "reponse : une phrase chaleureuse de 15 mots maximum, au vouvoiement, qui dit ce que vous cherchez, sans nommer de titre.\n");
        sb.Append("Genres permis : ").Append(string.Join(", ", v.Genres)).Append('\n');
        sb.Append("Ambiances permises : ").Append(string.Join(", ", v.Tags)).Append('\n');
        sb.Append("Exemples :\n");
        sb.Append("« un truc qui fait peur mais pas trop » -> {\"veut_genres\":[\"Horreur\"],\"veut_ambiances\":[\"mystère\",\"tension\"],\"evite\":[\"gore\"],\"comme\":null,\"reponse\":\"Des frissons sans excès : de quoi sursauter en douceur.\"}\n");
        sb.Append("« quelque chose de doux pour finir la soirée » -> {\"veut_genres\":[],\"veut_ambiances\":[\"tendresse\",\"réconfortant\",\"contemplatif\"],\"evite\":[\"tension\",\"gore\"],\"comme\":null,\"reponse\":\"Pour finir la soirée en douceur, je cherche du réconfort.\"}\n");
        sb.Append("« de l'horreur » puis « en fait plutôt des robots » -> {\"veut_genres\":[\"Science-fiction\"],\"veut_ambiances\":[\"robot\",\"futur\"],\"evite\":[],\"comme\":null,\"reponse\":\"Changement de cap : place aux robots et au futur.\"}\n");
        sb.Append("Les valeurs des exemples qui ne sont pas dans les listes permises ne doivent pas être utilisées.");
        return sb.ToString();
    }

    private static List<object> Messages(IReadOnlyList<string> history, string message) =>
        [.. history.TakeLast(4).Select(h => (object)new { role = "user", content = h }), new { role = "user", content = message }];

    private async Task<JsonObject> AskOllamaAsync(Vocabulary v, IReadOnlyList<string> history, string message, string? locale, CancellationToken ct)
    {
        static JsonObject Arr(IEnumerable<string> e) => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. e.Select(x => (JsonNode)x!)]) } };
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["veut_genres"] = Arr(v.Genres),
                ["veut_ambiances"] = Arr(v.Tags),
                ["evite"] = Arr(v.Tags.Concat(v.Genres)),
                ["comme"] = new JsonObject { ["anyOf"] = new JsonArray(new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. v.Titles.Select(x => (JsonNode)x!)]) }, new JsonObject { ["type"] = "null" }) },
                ["reponse"] = new JsonObject { ["type"] = "string" },
            },
            ["required"] = new JsonArray("veut_genres", "veut_ambiances", "evite", "comme", "reponse"),
        };
        var msgs = new List<object> { new { role = "system", content = System(v, locale) } };
        msgs.AddRange(Messages(history, message));
        var body = new { model = opt.Model, stream = false, keep_alive = "24h", format = schema, messages = msgs, options = new { temperature = 0.1, num_ctx = 2048, num_predict = 140 } };
        using var res = await http.PostAsJsonAsync(opt.Url.TrimEnd('/') + "/api/chat", body, ct);
        res.EnsureSuccessStatusCode();
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new JsonException("réponse vide");
        var content = doc["message"]?["content"]?.GetValue<string>() ?? throw new JsonException("pas de contenu");
        return JsonNode.Parse(content)?.AsObject() ?? throw new JsonException("JSON invalide");
    }

    private async Task<JsonObject> AskClaudeAsync(Vocabulary v, IReadOnlyList<string> history, string message, string? locale, CancellationToken ct)
    {
        var body = new
        {
            model = opt.Model,
            max_tokens = 300,
            temperature = 0.1,
            system = System(v, locale) + "\nRéponds uniquement par l'objet JSON, sans texte autour. Titres permis pour comme : " + string.Join(" | ", v.Titles),
            messages = Messages(history, message),
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, (opt.Url == "" ? "https://api.anthropic.com" : opt.Url.TrimEnd('/')) + "/v1/messages") { Content = JsonContent.Create(body) };
        req.Headers.Add("x-api-key", opt.ApiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");
        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        var doc = await res.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new JsonException("réponse vide");
        var text = doc["content"]?.AsArray().Select(c => c?["text"]?.GetValue<string>()).FirstOrDefault(t => t is not null) ?? throw new JsonException("pas de texte");
        var start = text.IndexOf('{'); var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) throw new JsonException("pas d'objet JSON");
        return JsonNode.Parse(text[start..(end + 1)])?.AsObject() ?? throw new JsonException("JSON invalide");
    }

    // ------------------------------------------------------------------ Vocabulaire du catalogue

    /// <summary>Genres, ambiances et titres réellement présents dans le catalogue : la seule langue que le modèle a le droit de parler.</summary>
    internal sealed class Vocabulary
    {
        public required string[] Genres { get; init; }
        public required string[] Tags { get; init; }
        public required string[] Titles { get; init; }
        public required Dictionary<string, Guid> TitleIds { get; init; }
        public required string Version { get; init; }

        private static Vocabulary? _last;
        private static IReadOnlyList<CatalogItem>? _lastCatalog;

        public static Vocabulary From(IReadOnlyList<CatalogItem> catalog)
        {
            if (ReferenceEquals(catalog, _lastCatalog) && _last is not null) return _last;
            var playable = catalog.Where(c => c.Playable).ToList();
            var genres = playable.Select(c => c.Genre).Where(g => g != "").Distinct().OrderBy(g => g, StringComparer.Ordinal).ToArray();
            var tags = playable.SelectMany(c => c.Keywords).GroupBy(RecommendationEngine.KeywordKey).Select(g => g.First()).OrderBy(t => t, StringComparer.Ordinal).ToArray();
            var titles = playable.GroupBy(c => c.Name).Select(g => g.First()).OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
            var v = new Vocabulary
            {
                Genres = genres, Tags = tags, Titles = [.. titles.Select(t => t.Name)],
                TitleIds = titles.ToDictionary(t => Text.Normalize(t.Name), t => t.Id),
                Version = $"{genres.Length}.{tags.Length}.{titles.Count}.{string.Join(',', titles.Select(t => t.Id)).GetHashCode()}",
            };
            _lastCatalog = catalog; _last = v;
            return v;
        }

        /// <summary>Ramène la sortie du modèle au vocabulaire : correspondance par clé normalisée, le reste est ignoré.</summary>
        public Understanding Validate(JsonObject o)
        {
            var genreByKey = Genres.ToDictionary(Text.Normalize);
            var tagByKey = Tags.GroupBy(RecommendationEngine.KeywordKey).ToDictionary(g => g.Key, g => g.First());
            List<string> Read(string name) => o[name] is JsonArray a ? [.. a.Select(x => x?.GetValue<string>() ?? "").Where(x => x != "")] : [];
            var genres = Read("veut_genres").Select(Text.Normalize).Where(genreByKey.ContainsKey).Select(k => genreByKey[k]).Distinct().Take(3).ToList();
            var tags = Read("veut_ambiances").Select(RecommendationEngine.KeywordKey).Where(tagByKey.ContainsKey).Select(k => tagByKey[k]).Distinct().Take(5).ToList();
            var avoid = Read("evite");
            var avoidGenres = avoid.Select(Text.Normalize).Where(genreByKey.ContainsKey).Select(k => genreByKey[k]).Distinct().ToList();
            var avoidTags = avoid.Select(RecommendationEngine.KeywordKey).Where(tagByKey.ContainsKey).Select(k => tagByKey[k]).Distinct().ToList();
            // Une valeur à la fois voulue et évitée est une hésitation du modèle : l'évitement l'emporte (prudence).
            genres.RemoveAll(avoidGenres.Contains); tags.RemoveAll(avoidTags.Contains);
            Guid? like = null; string? likeName = null;
            if (o["comme"] is JsonValue cv && cv.TryGetValue<string>(out var c) && TitleIds.TryGetValue(Text.Normalize(c), out var id))
            { like = id; likeName = Titles.First(t => Text.Normalize(t) == Text.Normalize(c)); }
            var reply = o["reponse"] is JsonValue rv && rv.TryGetValue<string>(out var r) ? Clean(r) : null;
            return new Understanding(genres, tags, avoidGenres, avoidTags, like, likeName, reply);
        }

        /// <summary>Phrase du modèle : une seule ligne, courte, sans titre inventé ni balise.</summary>
        private string? Clean(string s)
        {
            s = s.Replace('\n', ' ').Replace("—", ",").Replace("–", ",").Trim().Trim('"');
            if (s.Length < 4) return null;
            if (s.Length > 160) s = s[..160].TrimEnd() + "…";
            return s.Contains('<') || s.Contains("http", StringComparison.OrdinalIgnoreCase) ? null : s;
        }
    }
}
