using System.Net;
using System.Text;
using Divertiflix.Api.Dtos;
using Divertiflix.Api.Media;
using Divertiflix.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Divertiflix.Tests;

/// <summary>Faux serveur Jellyfin : mêmes chemins que l'API réelle ; il note chaque appel avec son en-tête Authorization.</summary>
internal sealed class FakeJellyfin(List<string> calls) : HttpMessageHandler
{
    public const string Movie = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa1";
    public const string Show = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb2";
    public const string Ep11 = "ccccccccccccccccccccccccccccccc3";
    public const string Special = "ddddddddddddddddddddddddddddddd4";

    /// <summary>Faux par défaut : le film est présent ; les tests le retirent pour vérifier la sortie du catalogue.</summary>
    public static volatile bool MovieGone;

    private static string Items() => "{\"Items\":[" + string.Join(",", new[]
    {
        MovieGone ? null : $$"""{"Id":"{{Movie}}","Name":"Sintel","Type":"Movie","Overview":"<p>Une jeune femme</p>","ProductionYear":2010,"RunTimeTicks":88800000000,"Genres":["Animation","Fantasy"],"CommunityRating":7.46,"OfficialRating":"PG-13","People":[{"Name":"Colin Levy","Type":"Director"},{"Name":"Halina Reijn","Type":"Actor"}],"ImageTags":{"Primary":"x"},"BackdropImageTags":["y"],"DateCreated":"2025-01-02T03:04:05.0000000Z"}""",
        $$"""{"Id":"{{Show}}","Name":"Série test","Type":"Series","ProductionYear":2020,"OfficialRating":"TV-MA","ImageTags":{},"BackdropImageTags":[]}""",
        """{"Id":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeee5","Name":"Coffret","Type":"BoxSet"}""",
        """{"Id":"../etc","Name":"Piégé","Type":"Movie"}""",
    }.Where(s => s is not null)) + "],\"TotalRecordCount\":4}";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        var auth = request.Headers.TryGetValues("Authorization", out var a) ? string.Join(",", a) : "";
        lock (calls) calls.Add($"{request.Method} {uri.PathAndQuery} {auth}");
        static HttpResponseMessage Bytes(string type, byte[] body) { var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }; r.Content.Headers.ContentType = new(type); return r; }
        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (!auth.Contains("Token=\"jf-secret\"")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var res = uri.AbsolutePath switch
        {
            "/Items" => Json(Items()),
            $"/Shows/{Show}/Episodes" => Json($$"""{"Items":[{"Id":"{{Special}}","ParentIndexNumber":0,"IndexNumber":1},{"Id":"{{Ep11}}","ParentIndexNumber":1,"IndexNumber":1}]}"""),
            $"/Videos/{Movie}/master.m3u8" or $"/Videos/{Ep11}/master.m3u8" =>
                Bytes("application/x-mpegURL", Encoding.UTF8.GetBytes(
                    $"#EXTM3U\n#EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID=\"subs\",NAME=\"Français\",DEFAULT=NO,URI=\"{Movie}/Subtitles/0/subtitles.m3u8?SegmentLength=30&ApiKey=jf-secret\",LANGUAGE=\"fra\"\n" +
                    "#EXT-X-STREAM-INF:BANDWIDTH=1000,SUBTITLES=\"subs\"\nmain.m3u8?DeviceId=d&PlaySessionId=p&api_key=jf-secret&x=1\n")),
            $"/Videos/{Movie}/{Movie}/Subtitles/0/subtitles.m3u8" =>
                Bytes("application/x-mpegURL", Encoding.UTF8.GetBytes("#EXTM3U\n#EXTINF:30,\nstream.vtt?StartPositionTicks=0&ApiKey=jf-secret\n#EXT-X-ENDLIST\n")),
            $"/Videos/{Movie}/{Movie}/Subtitles/0/stream.vtt" => Bytes("text/vtt", Encoding.UTF8.GetBytes("WEBVTT\n\n00:00:01.000 --> 00:00:02.000\nBonjour\n")),
            $"/Videos/{Movie}/main.m3u8" => Bytes("application/x-mpegURL", Encoding.UTF8.GetBytes("#EXTM3U\n#EXTINF:6.0,\nhls1/main/0.ts?PlaySessionId=p&ApiKey=jf-secret\n#EXT-X-ENDLIST\n")),
            $"/Videos/{Movie}/hls1/main/0.ts" => Bytes("video/mp2t", [1, 2, 3]),
            $"/Items/{Movie}/Images/Primary" => Bytes("image/jpeg", [9, 9]),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
        return Task.FromResult(res);
    }
}

public class JellyfinFactory : ApiFactory
{
    public List<string> Calls { get; } = [];

    protected override Dictionary<string, string> Settings => new(base.Settings)
    {
        ["Jellyfin:Url"] = "https://jf.test",
        ["Jellyfin:ApiKey"] = "jf-secret",
        ["Jellyfin:SyncMinutes"] = "0",   // pas de synchronisation de fond : les tests déclenchent la leur
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.AddHttpClient<JellyfinClient>().ConfigurePrimaryHttpMessageHandler(() => new FakeJellyfin(Calls)));
    }
}

public class JellyfinTests(JellyfinFactory f) : IClassFixture<JellyfinFactory>
{
    private async Task<JellyfinSyncResult> SyncAsync()
    {
        var (admin, _) = await f.LoginAdminAsync();
        var res = await admin.PostAsync("/api/admin/jellyfin-sync/run", new { });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadAsync<JellyfinSyncResult>())!;
    }

    [Fact]
    public async Task Sync_imports_movies_and_series_with_their_metadata_and_never_exposes_the_key()
    {
        FakeJellyfin.MovieGone = false;
        var r = await SyncAsync();
        Assert.Equal(2, r.Created + r.Updated);   // ni le coffret, ni l'identifiant piégé

        var (user, _) = await f.RegisterAsync();
        var movie = await ApiFactory.TitleAsync(user, "Sintel");
        Assert.Equal(TitleKind.Movie, movie.Kind);
        Assert.Equal((2010, 148, "Animation", "13+", "Colin Levy"), (movie.Year, movie.DurationMinutes, movie.Genre, movie.Maturity, movie.Director));
        Assert.Equal(7.5, movie.Rating);
        Assert.Equal(["Halina Reijn"], movie.Cast);
        Assert.Equal("Une jeune femme", movie.Synopsis);
        Assert.Equal($"/api/media/jf/image/{FakeJellyfin.Movie}/primary", movie.PosterUrl);
        Assert.Equal(StreamKind.Hls, movie.StreamKind);
        Assert.True(movie.IsPlayable);

        var show = await ApiFactory.TitleAsync(user, "Série test");
        Assert.Equal((TitleKind.Series, "18+"), (show.Kind, show.Maturity));
        Assert.Null(show.PosterUrl);

        var poster = await f.CreateClient().GetAsync(movie.PosterUrl);
        Assert.Equal(HttpStatusCode.OK, poster.StatusCode);
        Assert.Equal(new byte[] { 9, 9 }, await poster.Content.ReadAsByteArrayAsync());
        lock (f.Calls) Assert.DoesNotContain(f.Calls, c => c.Contains("api_key") || c.Contains("ApiKey"));   // clé en en-tête seulement
    }

    [Fact]
    public async Task Movie_plays_through_the_signed_hls_relay_without_leaking_the_key()
    {
        FakeJellyfin.MovieGone = false;
        await SyncAsync();
        var (user, _) = await f.RegisterAsync();
        var movie = await ApiFactory.TitleAsync(user, "Sintel");

        var pb = (await user.GetAsync<PlaybackDto>($"/api/titles/{movie.Id}/playback"))!;
        Assert.Equal(StreamKind.Hls, pb.Kind);
        Assert.StartsWith("/api/media/jf/hls/", pb.Url);
        Assert.Contains($"/{FakeJellyfin.Movie}/master.m3u8?", pb.Url);
        Assert.Contains("&VideoBitrate=19808000&AudioBitrate=192000", pb.Url);   // sans eux, Jellyfin descend à 256 kbit/s
        Assert.DoesNotContain("jf.test", pb.Url);

        var anonymous = f.CreateClient();
        var master = await (await anonymous.GetAsync(pb.Url)).Content.ReadAsStringAsync();
        Assert.Contains("\nmain.m3u8?DeviceId=d&PlaySessionId=p&x=1\n", master);   // relative, sans clé
        var basePath = pb.Url[..pb.Url.IndexOf("master.m3u8", StringComparison.Ordinal)];
        var main = await anonymous.GetAsync(basePath + "main.m3u8?PlaySessionId=p");
        var text = await main.Content.ReadAsStringAsync();
        Assert.Equal("application/vnd.apple.mpegurl", main.Content.Headers.ContentType?.MediaType);
        Assert.Contains("\nhls1/main/0.ts?PlaySessionId=p\n", text);
        Assert.DoesNotContain("jf-secret", text);

        var seg = await anonymous.GetAsync(basePath + "hls1/main/0.ts?PlaySessionId=p&api_key=forged");
        Assert.Equal(new byte[] { 1, 2, 3 }, await seg.Content.ReadAsByteArrayAsync());
        lock (f.Calls) Assert.DoesNotContain(f.Calls, c => c.Contains("forged"));   // la clé passée par le client n'est pas transmise
    }

    [Fact]
    public async Task Subtitles_are_announced_as_hls_tracks_and_relayed_without_the_key()
    {
        FakeJellyfin.MovieGone = false;
        await SyncAsync();
        var (user, _) = await f.RegisterAsync();
        var movie = await ApiFactory.TitleAsync(user, "Sintel");
        var pb = (await user.GetAsync<PlaybackDto>($"/api/titles/{movie.Id}/playback"))!;
        Assert.Contains("&SubtitleMethod=Hls", pb.Url);

        var anonymous = f.CreateClient();
        var master = await (await anonymous.GetAsync(pb.Url)).Content.ReadAsStringAsync();
        // La clé disparaît de l'attribut URI sans en emporter le guillemet ni la langue.
        Assert.Contains($"URI=\"{FakeJellyfin.Movie}/Subtitles/0/subtitles.m3u8?SegmentLength=30\",LANGUAGE=\"fra\"", master);
        Assert.DoesNotContain("jf-secret", master);

        var basePath = pb.Url[..pb.Url.IndexOf("master.m3u8", StringComparison.Ordinal)];
        var list = await (await anonymous.GetAsync($"{basePath}{FakeJellyfin.Movie}/Subtitles/0/subtitles.m3u8?SegmentLength=30")).Content.ReadAsStringAsync();
        Assert.Contains("\nstream.vtt?StartPositionTicks=0\n", list);
        var vtt = await anonymous.GetAsync($"{basePath}{FakeJellyfin.Movie}/Subtitles/0/stream.vtt?StartPositionTicks=0");
        Assert.Equal("text/vtt", vtt.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Bonjour", await vtt.Content.ReadAsStringAsync());

        // Les sous-titres d'un autre élément ne passent pas par ce jeton.
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"{basePath}{FakeJellyfin.Ep11}/Subtitles/0/stream.vtt")).StatusCode);
    }

    [Fact]
    public async Task Series_starts_at_season_one_episode_one_and_relay_rejects_forged_or_foreign_tokens()
    {
        FakeJellyfin.MovieGone = false;
        await SyncAsync();
        var (user, _) = await f.RegisterAsync();
        var show = await ApiFactory.TitleAsync(user, "Série test");
        var pb = (await user.GetAsync<PlaybackDto>($"/api/titles/{show.Id}/playback"))!;
        Assert.Contains($"/{FakeJellyfin.Ep11}/master.m3u8?", pb.Url);   // pas l'épisode spécial de la saison 0

        var anonymous = f.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(pb.Url)).StatusCode);
        // Le jeton de l'épisode ne vaut pas pour un autre élément ; un jeton inventé non plus ; ni un fichier hors liste blanche.
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(pb.Url.Replace(FakeJellyfin.Ep11, FakeJellyfin.Movie))).StatusCode);
        var token = pb.Url.Split('/')[5];
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(pb.Url.Replace(token, "1.2.3"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(pb.Url[..pb.Url.IndexOf("master", StringComparison.Ordinal)] + "stream.mkv")).StatusCode);
    }

    [Fact]
    public async Task A_title_removed_from_jellyfin_stops_being_playable_and_comes_back()
    {
        FakeJellyfin.MovieGone = false;
        await SyncAsync();
        FakeJellyfin.MovieGone = true;
        try
        {
            Assert.Equal(1, (await SyncAsync()).Removed);
            var (user, _) = await f.RegisterAsync();
            Assert.False((await ApiFactory.TitleAsync(user, "Sintel")).IsPlayable);
        }
        finally { FakeJellyfin.MovieGone = false; }
        await SyncAsync();
        var (u2, _) = await f.RegisterAsync();
        Assert.True((await ApiFactory.TitleAsync(u2, "Sintel")).IsPlayable);
    }

    [Fact]
    public async Task Sync_is_reserved_to_admins()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().PostAsync("/api/admin/jellyfin-sync/run", new { })).StatusCode);
        var (user, _) = await f.RegisterAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsync("/api/admin/jellyfin-sync/run", new { })).StatusCode);
    }

    [Theory]
    [InlineData("PG-13", "13+"), InlineData("TV-MA", "18+"), InlineData("FR-12", "13+"), InlineData("G", "TP"), InlineData("R", "16+"), InlineData("??", null), InlineData(null, null)]
    public void Ratings_map_to_portal_levels(string? rating, string? expected) => Assert.Equal(expected, JellyfinClient.Maturity(rating));
}
