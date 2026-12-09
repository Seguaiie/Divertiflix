using System.Net;
using System.Text;
using System.Text.Json;
using Divertiflix.Api.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Divertiflix.Tests;

/// <summary>Faux Raspberry Pi : mêmes chemins et même forme que l'API réelle de « homepi ».</summary>
internal sealed class FakeHomePi : HttpMessageHandler
{
    public static volatile bool Down;
    public static int EtatCalls;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        // Stations secondaires : la photorésistance répond, l'autre est éteinte.
        if (request.RequestUri!.Host == "dead.test") throw new HttpRequestException("No route to host");
        if (request.RequestUri!.Host == "ldr.test")
            return Task.FromResult(request.RequestUri.AbsolutePath switch
            {
                "/api/etat" => Json("""{"appareil":"homepi","capteurs":[{"nom":"photoresistance","proprietaire":"Émilien","etat":"ok","mesures":{"luminosite_pct":63.2,"tension_v":2.085}}]}"""),
                "/api/serie" => Json("""{"colonnes":["ts","luminosite_pct"],"lignes":[[1796581500,40.5],[1796581530,99.9]]}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        if (Down) throw new HttpRequestException("Connection refused");
        return Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/etat" => Json(Etat()),
            "/api/serie" => Json("""{"colonnes":["ts","temperature_c","humidite_pct","distance_cm","presence"],"lignes":[[1796581440,24.1,13.0,95.8,0],[1796581500,null,null,95.8,1]]}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
    }

    private static string Etat()
    {
        Interlocked.Increment(ref EtatCalls);
        var events = string.Join(",", Enumerable.Range(0, 30).Select(i => $$"""{"type":"presence","horodatage":{{1796666369 - i}}}"""));
        return $$$"""
            {"appareil":"homepi","version":"2.0","mqtt":{"connecte":true,"hote":"192.168.6.81"},"presence":false,
             "capteurs":[{"nom":"dht11","proprietaire":"Alexi","etat":"ok","mesures":{"temperature_c":22.6,"humidite_pct":30.0,"point_rosee_c":4.1,"humidex":21.6}}],
             "analyse":{"score":100,"verdict":"Excellent","niveau":"ok"},
             "evenements":[{{{events}}}],
             "historique":{"dht11.temperature_c":[[1796667510.03,22.7]]}}
            """;
    }
}

public class IotFactory : ApiFactory
{
    protected override Dictionary<string, string> Settings => new(base.Settings) { ["Iot:Url"] = "http://pi.test:8080", ["Iot:Responsables:dht11"] = "Émilien",
        ["Iot:Stations:0"] = "http://ldr.test:8081", ["Iot:Stations:1"] = "http://dead.test:8081" };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.AddHttpClient<HomePiClient>().ConfigurePrimaryHttpMessageHandler(() => new FakeHomePi()));
    }
}

public class IotTests(IotFactory f) : IClassFixture<IotFactory>
{
    [Fact]
    public async Task Staff_reads_the_live_state_without_raw_history_and_with_bounded_events()
    {
        HomePiClient.ResetCache();
        FakeHomePi.Down = false;
        var (admin, _) = await f.LoginAdminAsync();
        var res = await admin.GetAsync("/api/admin/iot/etat");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal(22.6, root.GetProperty("capteurs")[0].GetProperty("mesures").GetProperty("temperature_c").GetDouble());
        Assert.Equal("Émilien", root.GetProperty("capteurs")[0].GetProperty("proprietaire").GetString());   // remplace « Alexi » annoncé par le Pi
        Assert.False(root.TryGetProperty("historique", out _));   // ~25 Ko de moins à chaque lecture
        Assert.Equal(20, root.GetProperty("evenements").GetArrayLength());
    }

    [Fact]
    public async Task Secondary_stations_add_their_sensors_and_columns_and_a_dead_one_is_reported()
    {
        HomePiClient.ResetCache();
        FakeHomePi.Down = false;
        var (admin, _) = await f.LoginAdminAsync();
        using var etat = JsonDocument.Parse(await admin.GetStringAsync("/api/admin/iot/etat"));
        var capteurs = etat.RootElement.GetProperty("capteurs").EnumerateArray().ToList();
        Assert.Equal(new[] { "dht11", "photoresistance" }, capteurs.Select(c => c.GetProperty("nom").GetString()));
        Assert.Equal("Émilien", capteurs[1].GetProperty("proprietaire").GetString());
        Assert.Equal(63.2, capteurs[1].GetProperty("mesures").GetProperty("luminosite_pct").GetDouble());
        var stations = etat.RootElement.GetProperty("stations").EnumerateArray().ToList();
        Assert.True(stations[0].GetProperty("ok").GetBoolean());
        Assert.False(stations[1].GetProperty("ok").GetBoolean());
        Assert.Contains("injoignable", stations[1].GetProperty("erreur").GetString());

        // La colonne de luminosité s'aligne sur la minute de la station principale (95.8 cm et 40,5 % à 1796581500).
        using var serie = JsonDocument.Parse(await admin.GetStringAsync("/api/admin/iot/serie"));
        Assert.Equal("luminosite_pct", serie.RootElement.GetProperty("colonnes")[5].GetString());
        var lignes = serie.RootElement.GetProperty("lignes");
        Assert.Equal(JsonValueKind.Null, lignes[0][5].ValueKind);
        Assert.Equal(99.9, lignes[1][5].GetDouble());   // même minute que 1796581500 : la dernière valeur de la minute
    }

    [Fact]
    public async Task Two_reads_within_two_seconds_hit_the_pi_once()
    {
        HomePiClient.ResetCache();
        FakeHomePi.Down = false;
        var (admin, _) = await f.LoginAdminAsync();
        var before = FakeHomePi.EtatCalls;
        await admin.GetAsync("/api/admin/iot/etat");
        await admin.GetAsync("/api/admin/iot/etat");
        Assert.Equal(before + 1, FakeHomePi.EtatCalls);
    }

    [Fact]
    public async Task Series_and_links_are_served()
    {
        FakeHomePi.Down = false;
        var (admin, _) = await f.LoginAdminAsync();
        using var serie = JsonDocument.Parse(await admin.GetStringAsync("/api/admin/iot/serie"));
        Assert.Equal(2, serie.RootElement.GetProperty("lignes").GetArrayLength());
        using var liens = JsonDocument.Parse(await admin.GetStringAsync("/api/admin/iot/liens"));
        Assert.Equal("http://pi.test:8080/", liens.RootElement.GetProperty("tableau").GetString());
        Assert.Contains("divertiflix-iot", liens.RootElement.GetProperty("grafana").GetString());
    }

    [Fact]
    public async Task A_down_pi_is_a_readable_502_and_subscribers_are_refused()
    {
        HomePiClient.ResetCache();
        FakeHomePi.Down = true;
        try
        {
            var (admin, _) = await f.LoginAdminAsync();
            var res = await admin.GetAsync("/api/admin/iot/etat");
            Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
            Assert.Contains("injoignable", await res.Content.ReadAsStringAsync());
        }
        finally { FakeHomePi.Down = false; }

        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().GetAsync("/api/admin/iot/etat")).StatusCode);
        var (user, _) = await f.RegisterAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/admin/iot/etat")).StatusCode);
    }
}
