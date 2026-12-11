using Divertiflix.Api.Auth;
using System.ComponentModel.DataAnnotations;
using Divertiflix.Api.Dtos;
using Divertiflix.Api.Media;
using Divertiflix.Api.Services;
using Divertiflix.Api.Support;
using Divertiflix.Domain;
using Divertiflix.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Divertiflix.Api.Controllers;

[ApiController, Route("api/profiles"), Authorize]
public class ProfilesController(DivertiflixDbContext db, CatalogCache cache, AudiobookshelfClient abs, AudiobookshelfAccounts absAccounts, ILogger<ProfilesController> log) : ControllerBase
{
    private const int MaxProfiles = 5;

    private Guid UserId => User.UserId();

    [HttpGet]
    public async Task<List<ProfileDto>> List() =>
        await db.Profiles.AsNoTracking().Where(p => p.UserId == UserId).OrderBy(p => p.Name)
            .Select(p => new ProfileDto(p.Id, p.Name, p.PinHash != null, p.MaturityLimit)).ToListAsync();

    [HttpPost]
    public async Task<ActionResult<ProfileDto>> Create(ProfileUpsert req)
    {
        if (await db.Profiles.CountAsync(p => p.UserId == UserId) >= MaxProfiles)
            return this.Err(409, $"Maximum {MaxProfiles} profils.");
        var p = new Profile { UserId = UserId, Name = req.Name.Trim() };
        db.Profiles.Add(p);
        await db.SaveChangesAsync();
        return CreatedAtAction(nameof(List), new ProfileDto(p.Id, p.Name));
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<ProfileDto>> Rename(Guid id, ProfileUpsert req)
    {
        var p = await db.Profiles.FirstOrDefaultAsync(p => p.Id == id && p.UserId == UserId);
        if (p is null) return NotFound();
        p.Name = req.Name.Trim();
        await db.SaveChangesAsync();
        return new ProfileDto(p.Id, p.Name, p.PinHash != null, p.MaturityLimit);
    }

    // ------------------------------------------------------------------ Code et contrôle parental

    private static readonly Argon2PasswordHasher<Profile> PinHasher = new();

    /// <summary>Pose ou retire le code du profil, et règle sa restriction d'âge. Géré par le compte, pas par le profil : pas besoin de l'ancien code.</summary>
    [HttpPut("{id:guid}/lock")]
    public async Task<ActionResult<ProfileDto>> SetLock(Guid id, ProfileLockUpdate req)
    {
        var p = await db.Profiles.FirstOrDefaultAsync(p => p.Id == id && p.UserId == UserId);
        if (p is null) return NotFound();
        if (req.MaturityLimit is { } m && !MaturityRank.Levels.Contains(m, StringComparer.OrdinalIgnoreCase))
            return this.Err(400, "Classification inconnue.");
        p.PinHash = string.IsNullOrWhiteSpace(req.Pin) ? null : PinHasher.HashPassword(p, req.Pin.Trim());
        p.MaturityLimit = string.IsNullOrWhiteSpace(req.MaturityLimit) ? null : req.MaturityLimit;
        await db.SaveChangesAsync();
        return new ProfileDto(p.Id, p.Name, p.PinHash != null, p.MaturityLimit);
    }

    /// <summary>Vérifie le code d'un profil avant de l'ouvrir (choix côté client, pas une session serveur).</summary>
    [HttpPost("{id:guid}/unlock")]
    public async Task<IActionResult> Unlock(Guid id, ProfileUnlock req)
    {
        var p = await db.Profiles.FirstOrDefaultAsync(p => p.Id == id && p.UserId == UserId);
        if (p is null) return NotFound();
        if (p.PinHash is null) return this.Err(409, "Ce profil n'a pas de code.");
        var verdict = PinHasher.VerifyHashedPassword(p, p.PinHash, req.Pin);
        if (verdict == Microsoft.AspNetCore.Identity.PasswordVerificationResult.Failed) return this.Err(403, "Code incorrect.");
        if (verdict == Microsoft.AspNetCore.Identity.PasswordVerificationResult.SuccessRehashNeeded)
        {
            p.PinHash = PinHasher.HashPassword(p, req.Pin.Trim());   // ancien code PBKDF2 : passe en Argon2id
            await db.SaveChangesAsync();
        }
        return NoContent();
    }

    // ------------------------------------------------------------------ Historique

    /// <summary>Tout ce que le profil a déjà lancé, du plus récent au plus ancien (pas seulement les lectures en cours).</summary>
    [HttpGet("{id:guid}/history")]
    public async Task<ActionResult<List<CardDto>>> History(Guid id, CancellationToken ct)
    {
        if (!await Owns(id)) return NotFound();
        var snap = await cache.GetAsync(db, ct);
        var state = await ProfileState.LoadAsync(db, id, ct);
        var cards = new HomeService.CardFactory(snap, state);
        return state.Progress.Values.Where(p => snap.ById.ContainsKey(p.TitleId)).OrderByDescending(p => p.UpdatedAt)
            .Take(100).Select(p => cards.Make(p.TitleId)).ToList();
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var profiles = await db.Profiles.Where(p => p.UserId == UserId).ToListAsync();
        var p = profiles.FirstOrDefault(p => p.Id == id);
        if (p is null) return NotFound();
        if (profiles.Count == 1) return this.Err(409, "Impossible de supprimer le dernier profil.");
        db.Profiles.Remove(p);
        await db.SaveChangesAsync();
        return NoContent();
    }

    // ------------------------------------------------------------------ Ma liste

    [HttpGet("{id:guid}/watchlist")]
    public async Task<ActionResult<List<CardDto>>> Watchlist(Guid id, CancellationToken ct)
    {
        if (!await Owns(id)) return NotFound();
        var snap = await cache.GetAsync(db, ct);
        var state = await ProfileState.LoadAsync(db, id, ct);
        var cards = new HomeService.CardFactory(snap, state);
        return state.Watchlist.OrderByDescending(w => w.Value).Where(w => snap.ById.ContainsKey(w.Key)).Select(w => cards.Make(w.Key)).ToList();
    }

    [HttpPut("{id:guid}/watchlist/{titleId:guid}")]
    public async Task<IActionResult> AddToWatchlist(Guid id, Guid titleId)
    {
        if (!await Owns(id)) return NotFound();
        if (!await db.Titles.AnyAsync(t => t.Id == titleId)) return NotFound();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO "Watchlist" ("ProfileId","TitleId","AddedAt") VALUES ({id},{titleId},{DateTime.UtcNow}) ON CONFLICT DO NOTHING""");
        return NoContent();
    }

    [HttpDelete("{id:guid}/watchlist/{titleId:guid}")]
    public async Task<IActionResult> RemoveFromWatchlist(Guid id, Guid titleId)
    {
        if (!await Owns(id)) return NotFound();
        await db.Watchlist.Where(w => w.ProfileId == id && w.TitleId == titleId).ExecuteDeleteAsync();
        return NoContent();
    }

    // ------------------------------------------------------------------ Reprise de lecture

    /// <summary>Enregistré toutes les ~10 s par le lecteur. Un upsert atomique évite les conflits entre onglets.</summary>
    [HttpPut("{id:guid}/progress/{titleId:guid}")]
    public async Task<IActionResult> SaveProgress(Guid id, Guid titleId, ProgressUpsert req)
    {
        if (!await Owns(id)) return NotFound();
        var title = await db.Titles.AsNoTracking().Where(t => t.Id == titleId).Select(t => new { t.DurationMinutes, t.StreamUrl }).FirstOrDefaultAsync();
        if (title is null) return NotFound();
        var duration = req.DurationSeconds > 0 ? req.DurationSeconds : title.DurationMinutes * 60;
        if (duration <= 0) return this.Err(400, "Durée inconnue.");
        var position = Math.Clamp(req.PositionSeconds, 0, duration);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Progress" ("ProfileId","TitleId","PositionSeconds","DurationSeconds","UpdatedAt")
            VALUES ({id},{titleId},{position},{duration},{DateTime.UtcNow})
            ON CONFLICT ("ProfileId","TitleId") DO UPDATE SET "PositionSeconds" = EXCLUDED."PositionSeconds",
              "DurationSeconds" = EXCLUDED."DurationSeconds", "UpdatedAt" = EXCLUDED."UpdatedAt"
            """);
        if (title.StreamUrl?.StartsWith(AudiobookshelfClient.StreamPrefix, StringComparison.Ordinal) == true)
            await MirrorToAudiobookshelfAsync(title.StreamUrl[AudiobookshelfClient.StreamPrefix.Length..], position, duration);
        return NoContent();
    }

    /// <summary>
    /// Livre Audiobookshelf : la position est aussi enregistrée dans Audiobookshelf, au nom de l'utilisateur lié au compte (son application la
    /// retrouve). Au mieux et borné : la sauvegarde du portail ne dépend jamais d'Audiobookshelf.
    /// </summary>
    private async Task MirrorToAudiobookshelfAsync(string itemId, double position, double duration)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            if (await absAccounts.TokenAsync(User.UserId(), cts.Token) is { } token)
                await abs.SaveProgressAsync(token, itemId, position, duration, cts.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        { log.LogDebug(ex, "Progression non recopiée dans Audiobookshelf ({ItemId}).", itemId); }
    }

    /// <summary>« Retirer de Continuer à regarder ».</summary>
    [HttpDelete("{id:guid}/progress/{titleId:guid}")]
    public async Task<IActionResult> ClearProgress(Guid id, Guid titleId)
    {
        if (!await Owns(id)) return NotFound();
        await db.Progress.Where(p => p.ProfileId == id && p.TitleId == titleId).ExecuteDeleteAsync();
        return NoContent();
    }

    // ------------------------------------------------------------------ Pouces

    /// <summary>1 = pouce haut, -1 = pouce bas, 0 = retire la note.</summary>
    [HttpPut("{id:guid}/ratings/{titleId:guid}")]
    public async Task<IActionResult> Rate(Guid id, Guid titleId, RatingUpsert req)
    {
        if (!await Owns(id)) return NotFound();
        if (!await db.Titles.AnyAsync(t => t.Id == titleId)) return NotFound();
        if (req.Value == 0)
            await db.Ratings.Where(r => r.ProfileId == id && r.TitleId == titleId).ExecuteDeleteAsync();
        else
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "Ratings" ("ProfileId","TitleId","Value","At") VALUES ({id},{titleId},{(short)Math.Sign(req.Value)},{DateTime.UtcNow})
                ON CONFLICT ("ProfileId","TitleId") DO UPDATE SET "Value" = EXCLUDED."Value", "At" = EXCLUDED."At"
                """);
        return NoContent();
    }

    private Task<bool> Owns(Guid profileId) => db.Profiles.AnyAsync(p => p.Id == profileId && p.UserId == UserId);
}

public record ProfileUpsert([Required, MaxLength(50)] string Name);
