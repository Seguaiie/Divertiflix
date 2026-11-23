using Divertiflix.Api.Dtos;
using Divertiflix.Domain;
using Divertiflix.Domain.Recommendations;
using Divertiflix.Infrastructure;

namespace Divertiflix.Api.Services;

/// <summary>
/// Assistant conversationnel en deux couches. Compréhension : <see cref="QueryParser"/> (règles, durées, époques, négations)
/// et, s'il est configuré, un modèle de langage (<see cref="AssistantBrain"/>) qui lit les envies floues et la conversation
/// et les traduit en genres et ambiances du catalogue. Choix : toujours <see cref="RecommendationEngine"/>, avec le goût du profil.
/// L'assistant ne peut citer que des titres du catalogue, par construction : le modèle ne choisit jamais les titres.
/// </summary>
public sealed class AssistantService(DivertiflixDbContext db, CatalogCache cache, AssistantBrain brain)
{
    private const int MaxCards = 5;

    public async Task<ChatResponse> AskAsync(Guid profileId, string message, CancellationToken ct, string? locale = null, IReadOnlyList<string>? history = null)
    {
        var now = DateTime.UtcNow;
        var snap = await cache.GetAsync(db, ct);
        var state = await ProfileState.LoadAsync(db, profileId, ct);
        var ctx = state.Context(now, profileId);
        var cards = new HomeService.CardFactory(snap, state);
        var hasTaste = snap.Engine.HasTaste(ctx);

        var parsed = snap.Parser.Parse(message);
        var past = (history ?? []).Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()).Select(h => h.Length > 300 ? h[..300] : h).TakeLast(4).ToList();
        // Le modèle n'est consulté que si les règles n'ont pas déjà tout compris : « surprends-moi » ou « comme X » n'en ont pas besoin.
        var useBrain = parsed.Intent != Intent.Surprise && !(parsed.Intent == Intent.Similar && past.Count == 0);
        var u = useBrain ? await brain.UnderstandAsync(snap.Engine.Items, past, message, locale, ct) : null;
        if (u is not null) parsed = Merge(parsed, u, snap);

        var steps = new List<ChatStep>();
        if (hasTaste) steps.Add(new ChatStep("taste", ctx.Signals.Count));
        steps.Add(new ChatStep("catalog", snap.Engine.Items.Count(i => i.Playable)));
        if (parsed.Chips.Count > 0) steps.Add(new ChatStep("criteria", parsed.Chips.Count));
        if (u is not null) steps.Add(new ChatStep("llm", null));
        var chips = parsed.Chips.Select(c => new ChipDto(c.Kind, c.Label)).ToList();
        var model = u is not null ? brain.Label : null;

        ChatResponse Reply(string reply, string? param, IEnumerable<Scored> found)
        {
            var list = found.Take(MaxCards).Select(cards.Make).ToList();
            // La phrase du modèle n'accompagne qu'une vraie réponse ; « rien trouvé » ou « critères assouplis » gardent le texte exact du client.
            var say = u?.Reply is { } r && list.Count > 0 && reply is "found" or "similar" ? r : null;
            return new(reply, param, parsed.UnknownTitle, chips, steps, list, say, model);
        }

        if (parsed.Intent == Intent.Help)
        {
            if (parsed.UnknownTitle is not null)
                return Reply("similarUnknown", parsed.UnknownTitle, snap.Engine.Recommend(ctx, MaxCards));
            return Reply("help", null, []);
        }

        if (parsed.Intent == Intent.Surprise)
        {
            var found = snap.Engine.Search(parsed.Spec, ctx, MaxCards);
            return found.Count > 0 ? Reply("surprise", null, found) : Reply("nothing", null, []);
        }

        if (parsed.Intent == Intent.Similar)
        {
            var seedName = snap.ById[parsed.Spec.SimilarTo!.Value].Name;
            var found = snap.Engine.Search(parsed.Spec, ctx, MaxCards);
            return found.Count > 0 ? Reply("similar", seedName, found) : Reply("nothing", null, []);
        }

        var results = snap.Engine.Search(parsed.Spec, ctx, MaxCards);
        if (results.Count > 0) return Reply("found", null, results);
        // Les mots libres que le catalogue ne connaît pas vident la recherche : si le modèle a traduit l'envie en critères, on s'y fie.
        if (u is not null && (parsed.Spec.BoostGenres.Count > 0 || parsed.Spec.BoostTags.Count > 0) && parsed.Spec.Text != "")
        {
            parsed = parsed with { Spec = parsed.Spec with { Text = "" } };
            results = snap.Engine.Search(parsed.Spec, ctx, MaxCards);
            if (results.Count > 0) return Reply("found", null, results);
        }

        // Rien de strict : on relâche durée et époque (jamais les exclusions), en le disant.
        // Les libellés de contraintes ne décrivent que la durée et l'époque : levés, ils ne doivent plus apparaître dans la raison des cartes.
        var c = parsed.Spec.Constraints;
        if (c.MaxMinutes is not null || c.MinMinutes is not null || c.YearFrom is not null || c.YearTo is not null)
        {
            var relaxed = parsed.Spec with { ConstraintLabels = [], Constraints = c with { MaxMinutes = null, MinMinutes = null, YearFrom = null, YearTo = null } };
            results = snap.Engine.Search(relaxed, ctx, MaxCards);
            if (results.Count > 0) return Reply("relaxed", null, results);
        }
        return Reply("nothing", null, []);
    }

    /// <summary>
    /// Fusion des deux lectures. Règles : durées, époques, types, négations explicites (précises sur les nombres).
    /// Modèle : genres et ambiances déduits d'une envie floue, évitements nuancés, « comme X » décrit, suite de conversation.
    /// Un critère évité n'est jamais aussi recherché.
    /// </summary>
    private static ParsedQuery Merge(ParsedQuery p, Understanding u, CatalogSnapshot snap)
    {
        var s = p.Spec;
        var avoidTags = s.AvoidTags.Concat(u.AvoidTags).Distinct(StringComparer.Ordinal).ToList();
        var avoidGenres = s.AvoidGenres.Concat(u.AvoidGenres).Distinct(StringComparer.Ordinal).ToList();
        var avoidKeys = avoidTags.Select(RecommendationEngine.KeywordKey).ToHashSet();
        var avoidGenreKeys = avoidGenres.Select(Text.Normalize).ToHashSet();
        var tags = s.BoostTags.Concat(u.Tags).Where(t => !avoidKeys.Contains(RecommendationEngine.KeywordKey(t))).Distinct(StringComparer.Ordinal).ToList();
        var genres = s.BoostGenres.Concat(u.Genres).Where(g => !avoidGenreKeys.Contains(Text.Normalize(g))).Distinct(StringComparer.Ordinal).ToList();

        var chips = p.Chips.ToList();
        void Add(string kind, string label) { if (!chips.Any(c => c.Kind == kind && Text.Normalize(c.Label) == Text.Normalize(label))) chips.Add(new Chip(kind, label)); }
        foreach (var g in u.Genres.Where(genres.Contains)) Add("genre", g);
        foreach (var t in u.Tags.Where(tags.Contains)) Add("tag", t);
        foreach (var a in u.AvoidGenres.Concat(u.AvoidTags)) Add("avoid", a);

        var intent = p.Intent;
        var similar = s.SimilarTo;
        var unknown = p.UnknownTitle;
        if (similar is null && u.Like is { } like && snap.ById.ContainsKey(like))
        {
            similar = like; intent = Intent.Similar; unknown = null; Add("similar", u.LikeName ?? snap.ById[like].Name);
        }
        if (intent == Intent.Help && (genres.Count > 0 || tags.Count > 0)) intent = Intent.Recommend;

        return p with
        {
            Intent = intent, UnknownTitle = unknown, Chips = chips,
            Spec = s with { BoostTags = tags, BoostGenres = genres, AvoidTags = avoidTags, AvoidGenres = avoidGenres, SimilarTo = similar },
        };
    }
}
