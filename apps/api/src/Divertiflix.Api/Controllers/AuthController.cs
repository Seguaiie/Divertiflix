using Divertiflix.Api.Auth;
using Divertiflix.Api.Dtos;
using Divertiflix.Api.Media;
using Divertiflix.Api.Services;
using Divertiflix.Api.Support;
using Divertiflix.Domain;
using Divertiflix.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Divertiflix.Api.Controllers;

[ApiController, Route("api/auth"), EnableRateLimiting("auth")]
public class AuthController(DivertiflixDbContext db, TokenService tokens, LoginThrottle throttle, Audit audit, AccountGuard accounts, AudiobookshelfAccounts absAccounts, ActiveDirectoryAuth ad) : ControllerBase
{
    private static readonly Argon2PasswordHasher<User> Hasher = new();
    // Hash factice : un compte inexistant coûte autant de temps qu'un mauvais mot de passe (pas d'énumération par chronométrage).
    private static readonly string DummyHash = Hasher.HashPassword(new User(), "divertiflix-dummy-password");
    // Deux onglets peuvent rafraîchir en même temps avec le même jeton : le second arrive juste après la rotation du premier.
    // Dans ce délai, ce n'est pas un vol (on refuse sans couper la session) ; au-delà, c'est une chaîne copiée.
    private static readonly TimeSpan ReplayGrace = TimeSpan.FromSeconds(10);

    [HttpPost("register")]
    public async Task<ActionResult<AuthResponse>> Register(RegisterRequest req)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        if (PasswordPolicy.Reject(req.Password, email) is { } why) return this.Err(400, why);
        if (await db.Users.AnyAsync(u => u.Email == email)) return this.Err(409, "Courriel déjà utilisé.");
        var user = new User { Email = email };
        user.PasswordHash = Hasher.HashPassword(user, req.Password);
        user.Profiles.Add(new Profile { Name = req.ProfileName.Trim() });
        db.Users.Add(user);
        ActionResult<AuthResponse> issued;
        try { issued = await IssueAsync(user); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        { return this.Err(409, "Courriel déjà utilisé."); }
        // Utilisateur Audiobookshelf du nouveau compte (progression des livres à son nom). Au mieux et borné dans le temps : si Audiobookshelf
        // ne répond pas, l'inscription réussit quand même et le compte sera créé à la première écoute.
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted))
        {
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            try { await absAccounts.TokenAsync(user.Id, cts.Token); }
            catch (OperationCanceledException) { /* trop lent : ce sera à la première écoute */ }
        }
        return issued;
    }

    [HttpPost("login")]
    public async Task<ActionResult<AuthResponse>> Login(LoginRequest req)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        var source = ClientAddress.Key(HttpContext.Connection.RemoteIpAddress);
        // La tentative est réservée avant de lire le compte et de vérifier le mot de passe (~50 ms) : des appels simultanés ne passent pas
        // tous le contrôle avant le premier échec. Sans verdict (erreur de base), la réservation est libérée à la sortie sans compter d'échec.
        using var attempt = throttle.Begin(email, source, out var wait);
        if (attempt is null)
        {
            Response.Headers.RetryAfter = ((int)Math.Ceiling(wait.TotalSeconds)).ToString();
            return this.Err(429, "Trop d'échecs de connexion, réessayez dans un instant.");
        }
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email);
        // Compte de l'annuaire : l'identifiant ne désigne aucun compte local (« root » reste local), et il est du domaine AD (« jdupont »,
        // « jdupont@ad.home.arpa », « AD\jdupont »). Le mot de passe est vérifié par l'AD lui-même.
        if ((user is null || user.Source == AccountSource.ActiveDirectory) && ad.Identity(req.Email) is { } upn)
        {
            var account = user ?? await db.Users.FirstOrDefaultAsync(u => u.Email == upn);
            if (account is null || account.Source == AccountSource.ActiveDirectory)
            {
                var ok = await ad.VerifyAsync(upn, req.Password, HttpContext.RequestAborted);
                if (ok is null) return this.Err(503, "L'annuaire Active Directory ne répond pas. Réessayez dans un instant.");   // pas un échec de la personne
                if (ok == false || account is { IsActive: false })
                {
                    attempt.Failed();
                    return this.Err(401, "Identifiants invalides.");
                }
                attempt.Succeeded();
                if (account is null)
                {
                    account = new User { Email = upn, Source = AccountSource.ActiveDirectory, Role = ad.DefaultRole };
                    account.PasswordHash = Hasher.HashPassword(account, Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));   // jamais utilisé : l'AD fait foi
                    account.Profiles.Add(new Profile { Name = upn.Split('@')[0].Truncate(50) });
                    db.Users.Add(account);
                    audit.Record(null, "directory.login.created", upn, $"role={account.Role}");
                }
                account.DirectorySyncedAt = DateTime.UtcNow;
                try { return await IssueAsync(account); }
                catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
                { return this.Err(409, "Première connexion déjà en cours pour ce compte, réessayez."); }
            }
        }
        var verdict = Hasher.VerifyHashedPassword(user ?? new User(), user?.PasswordHash ?? DummyHash, req.Password);
        if (user is null || !user.IsActive || verdict == PasswordVerificationResult.Failed)
        {
            attempt.Failed();
            return this.Err(401, "Identifiants invalides.");
        }
        attempt.Succeeded();
        // Ancien hash (PBKDF2) ou paramètres Argon2id dépassés : refait maintenant que le mot de passe est connu ; enregistré par IssueAsync.
        if (verdict == PasswordVerificationResult.SuccessRehashNeeded) user.PasswordHash = Hasher.HashPassword(user, req.Password);
        return await IssueAsync(user);
    }

    [HttpPost("refresh")]
    public async Task<ActionResult<AuthResponse>> Refresh(RefreshRequest req)
    {
        var hash = TokenService.Hash(req.RefreshToken);
        var now = DateTime.UtcNow;
        // Rotation atomique : une seule requête concurrente peut consommer le jeton. La session a aussi une fin absolue.
        var consumed = await db.RefreshTokens.Where(r => r.TokenHash == hash && r.RevokedAt == null && r.ExpiresAt > now && r.SessionExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.RevokedAt, now));
        if (consumed == 0)
        {
            await CutFamilyOnReplayAsync(hash, now);
            return this.Err(401, "Jeton de rafraîchissement invalide.");
        }
        var old = await db.RefreshTokens.Where(r => r.TokenHash == hash).Select(r => new { r.UserId, r.FamilyId, r.SessionExpiresAt }).FirstAsync();
        var user = await db.Users.FindAsync(old.UserId);
        return user is null || !user.IsActive ? this.Err(401, "Compte désactivé.") : await IssueAsync(user, old.FamilyId, old.SessionExpiresAt);
    }

    /// <summary>
    /// Un jeton déjà remplacé que l'on présente plus tard que le délai de grâce n'a pu être gardé que par une seconde personne :
    /// toute la famille (la chaîne issue de lui) est révoquée, le titulaire se reconnecte et le voleur perd la session. Rien si la famille est déjà morte (déconnexion, désactivation).
    /// </summary>
    private async Task CutFamilyOnReplayAsync(string hash, DateTime now)
    {
        var t = await db.RefreshTokens.AsNoTracking().Where(r => r.TokenHash == hash).Select(r => new { r.UserId, r.FamilyId, r.RevokedAt }).FirstOrDefaultAsync();
        if (t?.RevokedAt is not { } revokedAt || now - revokedAt < ReplayGrace) return;
        var cut = await db.RefreshTokens.Where(r => r.FamilyId == t.FamilyId && r.RevokedAt == null && r.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.RevokedAt, now));
        if (cut == 0) return;
        audit.Record(t.UserId, "auth.replay", t.UserId.ToString("N"), $"famille={t.FamilyId:N} jetons révoqués={cut}");
        await db.SaveChangesAsync();
    }

    /// <summary>Révoque le jeton de rafraîchissement : « se déconnecter » coupe réellement la session côté serveur.</summary>
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(LogoutRequest req)
    {
        var hash = TokenService.Hash(req.RefreshToken);
        var now = DateTime.UtcNow;
        await db.RefreshTokens.Where(r => r.TokenHash == hash && r.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(r => r.RevokedAt, now));
        return NoContent();
    }

    /// <summary>
    /// Coupe toutes les sessions du compte (appareil perdu, jeton volé) et ses connexions temps réel. Les jetons d'accès déjà émis restent
    /// valables jusqu'à leur échéance (15 min) mais ne peuvent plus être renouvelés ; les URL de flux déjà émises (6 h) ne sont liées à aucune
    /// session et restent valables jusqu'à leur échéance.
    /// </summary>
    [HttpPost("logout-all"), Authorize]
    public async Task<IActionResult> LogoutAll()
    {
        var me = User.UserId();
        var now = DateTime.UtcNow;
        await db.RefreshTokens.Where(r => r.UserId == me && r.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(r => r.RevokedAt, now));
        audit.Record(me, "auth.logoutAll", me.ToString("N"));
        await db.SaveChangesAsync();
        accounts.Changed(me);   // connexions temps réel coupées ; un client qui détient encore un jeton d'accès valable peut se reconnecter jusqu'à son échéance
        return NoContent();
    }

    private async Task<ActionResult<AuthResponse>> IssueAsync(User user, Guid? family = null, DateTime? sessionEnd = null)
    {
        var (raw, entity) = tokens.CreateRefreshToken(user.Id, family, sessionEnd);
        db.RefreshTokens.Add(entity);
        await db.SaveChangesAsync();
        return new AuthResponse(tokens.CreateAccessToken(user), raw, new UserDto(user.Id, user.Email, user.Role));
    }
}
