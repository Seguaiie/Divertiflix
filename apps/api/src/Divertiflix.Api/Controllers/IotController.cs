using Divertiflix.Api.Services;
using Divertiflix.Api.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Divertiflix.Api.Controllers;

/// <summary>Capteurs de la maison (Raspberry Pi « homepi ») pour la page Capteurs du back-office : état en direct, 24 h, liens.</summary>
[ApiController, Route("api/admin/iot"), Authorize(Roles = "Admin,Support")]
public class IotController(HomePiClient pi) : ControllerBase
{
    /// <summary>Adresses utiles (tableau du Pi, Grafana, courtier) : affichées en liens, jamais appelées par le navigateur à la place de l'API.</summary>
    [HttpGet("liens")]
    public IActionResult Liens() => Ok(new { tableau = pi.Options.Configured ? pi.Options.Url.TrimEnd('/') + "/" : null, grafana = pi.Options.GrafanaUrl, courtier = pi.Options.Broker });

    /// <summary>État complet du Pi (capteurs, analyse, diagnostic, évènements), sans l'historique brut.</summary>
    [HttpGet("etat")]
    public async Task<IActionResult> Etat(CancellationToken ct)
    {
        try { Response.Headers.CacheControl = "no-store"; return Ok(await pi.EtatAsync(ct)); }
        catch (HomePiException ex) { return this.Err(502, ex.Message); }
    }

    /// <summary>Mesures des 24 dernières heures, une ligne par minute.</summary>
    [HttpGet("serie")]
    public async Task<IActionResult> Serie(CancellationToken ct)
    {
        try { Response.Headers.CacheControl = "private, max-age=30"; return Ok(await pi.SerieAsync(ct)); }
        catch (HomePiException ex) { return this.Err(502, ex.Message); }
    }
}
