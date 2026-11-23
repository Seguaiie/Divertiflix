using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Divertiflix.Api.Dtos;
using Divertiflix.Api.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Divertiflix.Tests;

/// <summary>Faux serveur Ollama : rend la réponse JSON prévue et garde les requêtes reçues.</summary>
public sealed class FakeOllama : HttpMessageHandler
{
    public string Content { get; set; } = "{}";
    public bool Fail { get; set; }
    public List<string> Bodies { get; } = [];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        Bodies.Add(await req.Content!.ReadAsStringAsync(ct));
        if (Fail) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var body = new JsonObject { ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = Content }, ["done"] = true };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}

public class LlmApiFactory : ApiFactory
{
    public FakeOllama Llm { get; } = new();
    protected override Dictionary<string, string> Settings => new(base.Settings)
    {
        ["Assistant:Llm:Provider"] = "ollama", ["Assistant:Llm:Url"] = "http://llm.test", ["Assistant:Llm:Model"] = "qwen2.5:3b",
    };
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(s => s.AddHttpClient<AssistantBrain>().ConfigurePrimaryHttpMessageHandler(() => Llm));
    }
}

public class AssistantLlmTests(LlmApiFactory f) : IClassFixture<LlmApiFactory>
{
    private static async Task<ChatResponse> AskAsync(HttpClient c, Guid pid, string msg, List<string>? history = null)
    {
        var res = await c.PostAsync("/api/assistant/chat", new ChatRequest(pid, msg, "fr", history));
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadAsync<ChatResponse>())!;
    }

    [Fact]
    public async Task Model_understanding_is_merged_values_outside_catalog_are_dropped_and_titles_come_from_engine()
    {
        f.Llm.Fail = false;
        f.Llm.Content = """{"veut_genres":["Science-fiction","Western spaghetti"],"veut_ambiances":["robot","licorne"],"evite":["gore"],"comme":"Titre inventé","reponse":"Place aux robots et au futur."}""";
        var (c, _) = await f.RegisterAsync();
        var pid = await ApiFactory.ProfileIdAsync(c);
        var known = (await c.GetAsync<PagedResult<TitleDto>>("/api/titles?pageSize=100"))!.Items.Select(t => t.Id).ToHashSet();

        var r = await AskAsync(c, pid, "un truc qui me fait voyager dans le temps, sans sang", ["un film d'horreur"]);

        Assert.Equal("found", r.Reply);
        Assert.Equal("qwen2.5:3b", r.Model);
        Assert.Equal("Place aux robots et au futur.", r.Message);
        Assert.Contains(r.Steps, s => s.Key == "llm");
        Assert.Contains(r.Understood, ch => ch.Kind == "genre" && ch.Label == "Science-fiction");
        Assert.Contains(r.Understood, ch => ch.Kind == "avoid" && ch.Label == "gore");
        Assert.DoesNotContain(r.Understood, ch => ch.Label is "Western spaghetti" or "licorne" or "Titre inventé");
        Assert.NotEmpty(r.Cards);
        Assert.All(r.Cards, k => { Assert.Contains(k.Title.Id, known); Assert.DoesNotContain("gore", k.Title.Keywords); });
        // La conversation précédente est transmise au modèle, rien n'est gardé côté serveur.
        Assert.Contains("un film d", f.Llm.Bodies.Last()); Assert.Contains("horreur", f.Llm.Bodies.Last());
    }

    [Fact]
    public async Task Model_down_falls_back_to_rules_without_error()
    {
        var (c, _) = await f.RegisterAsync();
        var pid = await ApiFactory.ProfileIdAsync(c);
        f.Llm.Fail = true;
        try
        {
            var r = await AskAsync(c, pid, "un film d'horreur sans gore, version panne");
            Assert.Equal("found", r.Reply);
            Assert.Null(r.Model);
            Assert.Null(r.Message);
            Assert.DoesNotContain(r.Steps, s => s.Key == "llm");
        }
        finally
        {
            f.Llm.Fail = false;
            f.Services.GetRequiredService<AssistantLlmOptions>().DownUntil = DateTime.MinValue;
        }
    }
}
