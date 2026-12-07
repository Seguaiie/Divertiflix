using Divertiflix.Api.Dtos;
using Divertiflix.Api.Media;
using Divertiflix.Api.Services;
using Divertiflix.Api.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Divertiflix.Api.Controllers;

/// <summary>Synchronisation du catalogue avec Jellyfin à la demande (en plus du passage périodique).</summary>
[ApiController, Route("api/admin/jellyfin-sync"), EnableRateLimiting("sync"), Authorize(Roles = "Admin")]
public class JellyfinSyncController(JellyfinCatalog catalog, JellyfinClient jf) : ControllerBase
{
    [HttpPost("run")]
    public async Task<ActionResult<JellyfinSyncResult>> Run(CancellationToken ct)
    {
        if (!jf.Configured) return this.Err(409, "Jellyfin n'est pas configuré (Jellyfin__ApiKey).");
        List<JellyfinItem> items;
        try { items = await jf.ListItemsAsync(ct); }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        { return this.Err(502, "Jellyfin ne répond pas ou a refusé la clé d'API."); }
        try { return await catalog.UpsertAsync(items, complete: true, ct); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        { return this.Err(409, "Une synchronisation concurrente est en cours, réessayez."); }
    }
}
