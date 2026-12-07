using Divertiflix.Api.Dtos;
using Divertiflix.Api.Hubs;
using Divertiflix.Api.Media;
using Divertiflix.Domain;
using Divertiflix.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Divertiflix.Api.Services;

/// <summary>
/// Enregistre les films et séries de Jellyfin dans le catalogue (clé : source + identifiant Jellyfin). Un titre qui n'est plus dans
/// Jellyfin perd sa source de lecture (il reste au catalogue, « à demander ») ; il la retrouve s'il revient.
/// </summary>
public class JellyfinCatalog(DivertiflixDbContext db, IHubContext<NotificationsHub> hub, CatalogCache cache, Audit audit)
{
    private const string ExternalSource = JellyfinClient.Source;

    /// <summary><paramref name="complete"/> : la liste est tout Jellyfin (les absents sont alors retirés de la lecture).</summary>
    public async Task<JellyfinSyncResult> UpsertAsync(IEnumerable<JellyfinItem> source, bool complete, CancellationToken ct = default)
    {
        var items = source.GroupBy(i => i.Id).Select(g => g.Last()).ToList();
        var existing = await db.Titles.Where(t => t.ExternalSource == ExternalSource).ToDictionaryAsync(t => t.ExternalId!, ct);

        // Titres de démonstration ou saisis à la main, pas encore lisibles : un film Jellyfin du même nom (même type, année à un an près)
        // les adopte au lieu de créer un doublon ; listes, notes et demandes qui les visaient suivent.
        var adoptable = existing.Count == 0 || items.Any(i => !existing.ContainsKey(i.Id))
            ? await db.Titles.Where(t => (t.ExternalSource == null || t.ExternalSource == "demo") && t.Kind != TitleKind.Audiobook).ToListAsync(ct)
            : [];

        int created = 0, updated = 0, removed = 0;
        var now = DateTime.UtcNow;
        foreach (var item in items)
        {
            if (!existing.TryGetValue(item.Id, out var t))
            {
                var name = Text.Normalize(item.Name);
                t = adoptable.FirstOrDefault(x => x.Kind == item.Kind && Text.Normalize(x.Name) == name
                                                  && (item.Year is null || Math.Abs(x.Year - item.Year.Value) <= 1)
                                                  && !x.IsPlayable);
                if (t is not null) { adoptable.Remove(t); updated++; }
                else
                {
                    t = new Title { AddedAt = item.AddedAt is { } a && a <= now ? a : now };
                    db.Titles.Add(t);
                    created++;
                }
                t.ExternalSource = ExternalSource;
                t.ExternalId = item.Id;
                existing[item.Id] = t;
            }
            else updated++;
            t.Kind = item.Kind;
            t.Name = item.Name;
            t.Synopsis = item.Synopsis;
            t.Year = item.Year ?? (t.Year == 0 ? now.Year : t.Year);
            t.Genre = item.Genre ?? (item.Kind == TitleKind.Series ? "Série" : "Film");
            t.DurationMinutes = item.Minutes;
            t.Rating = item.Rating;
            t.Maturity = item.Maturity;
            t.Director = item.Director;
            t.Cast = item.Cast;
            t.Keywords = item.Keywords;
            t.PosterUrl = item.HasPoster ? $"/api/media/jf/image/{item.Id}/primary" : null;
            t.BackdropUrl = item.HasBackdrop ? $"/api/media/jf/image/{item.Id}/backdrop" : null;
            t.StreamUrl = JellyfinClient.StreamPrefix + item.Id;
            t.RefreshSearchText();
        }

        if (complete)
        {
            var present = items.Select(i => i.Id).ToHashSet();
            foreach (var t in existing.Values.Where(t => !present.Contains(t.ExternalId!) && t.StreamUrl is not null))
            {
                t.StreamUrl = null;
                removed++;
            }
        }

        audit.Record(null, "jellyfin.sync", ExternalSource, $"created={created} updated={updated} removed={removed}");
        await db.SaveChangesAsync(ct);
        cache.Invalidate();
        await hub.Clients.Group(NotificationsHub.StaffGroup).SendAsync("jellyfinSynced", new { created, updated, removed, at = DateTime.UtcNow }, ct);
        return new JellyfinSyncResult(created, updated, removed);
    }
}

/// <summary>
/// Importe périodiquement les films et séries de Jellyfin (Jellyfin__SyncMinutes, 60 par défaut, 0 = désactivé). Inactif sans
/// Jellyfin__ApiKey. Une panne de Jellyfin est journalisée, jamais fatale.
/// </summary>
public sealed class JellyfinSyncService(IServiceScopeFactory scopes, IOptions<JellyfinOptions> options, ILogger<JellyfinSyncService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var o = options.Value;
        if (!o.Configured) { log.LogInformation("Jellyfin non configuré (Jellyfin__ApiKey) : catalogue vidéo non synchronisé."); return; }
        if (o.SyncMinutes <= 0) { log.LogInformation("Synchronisation Jellyfin automatique désactivée (SyncMinutes = 0)."); return; }
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(25), stop);   // laisse l'API finir de démarrer
            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(5, o.SyncMinutes)));
            do { await RunOnceAsync(stop); }
            while (await timer.WaitForNextTickAsync(stop));
        }
        catch (OperationCanceledException) { /* arrêt de l'API */ }
    }

    private async Task RunOnceAsync(CancellationToken stop)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var items = await scope.ServiceProvider.GetRequiredService<JellyfinClient>().ListItemsAsync(stop);
            var r = await scope.ServiceProvider.GetRequiredService<JellyfinCatalog>().UpsertAsync(items, complete: true, stop);
            log.LogInformation("Synchronisation Jellyfin : {Created} créés, {Updated} mis à jour, {Removed} retirés.", r.Created, r.Updated, r.Removed);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
        catch (Exception ex) { log.LogWarning(ex, "Synchronisation Jellyfin échouée (nouvel essai au prochain passage)."); }
    }
}
