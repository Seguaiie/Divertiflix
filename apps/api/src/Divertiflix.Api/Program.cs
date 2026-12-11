using System.Text;
using System.Threading.RateLimiting;
using Divertiflix.Api.Auth;
using Divertiflix.Api.Data;
using Divertiflix.Api.Hubs;
using Divertiflix.Api.Media;
using Divertiflix.Api.Realtime;
using Divertiflix.Api.Services;
using Divertiflix.Api.Support;
using Divertiflix.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

var jwt = builder.Configuration.GetSection("Jwt").Get<JwtOptions>() ?? new JwtOptions();
if (jwt.Key.Length < 32) throw new InvalidOperationException("Jwt:Key doit contenir au moins 32 caractères (variable d'environnement Jwt__Key).");
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection("Jwt"));
// Mots de passe et codes de profil : Argon2id (section « Passwords », défauts OWASP).
Argon2Config.Configure(Argon2Settings.From(builder.Configuration));
builder.Services.AddSingleton<TokenService>();
builder.Services.AddSingleton<StreamSigner>();
// Active Directory : connexion avec l'identifiant et le mot de passe de l'annuaire (inactif tant que ActiveDirectory__Host et __Domain manquent).
builder.Services.Configure<ActiveDirectoryOptions>(builder.Configuration.GetSection("ActiveDirectory"));
builder.Services.AddSingleton<ActiveDirectoryAuth>();
// Audiobookshelf (livres audio) : inactif tant que Audiobookshelf__Url et Audiobookshelf__Token ne sont pas fournis.
builder.Services.Configure<AudiobookshelfOptions>(builder.Configuration.GetSection("Audiobookshelf"));
builder.Services.AddHttpClient<AudiobookshelfClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<AudiobookshelfSessions>();
// Jellyfin (films et séries) : catalogue synchronisé et lecture HLS relayée par l'API ; inactif tant que Jellyfin__ApiKey n'est pas fourni.
builder.Services.Configure<JellyfinOptions>(builder.Configuration.GetSection("Jellyfin"));
// 3 min : la première extraction d'une piste de sous-titres intégrée lit tout le fichier (plus d'une minute sur un MKV de 2 Go).
builder.Services.AddHttpClient<JellyfinClient>(c => c.Timeout = TimeSpan.FromMinutes(3));
builder.Services.AddScoped<JellyfinCatalog>();
builder.Services.AddHostedService<JellyfinSyncService>();
// Station de capteurs (Raspberry Pi « homepi », DHT11 + HC-SR04) : lue par l'API pour la page Capteurs du back-office.
builder.Services.Configure<IotOptions>(builder.Configuration.GetSection("Iot"));
builder.Services.AddHttpClient<HomePiClient>(c => c.Timeout = TimeSpan.FromSeconds(8));

// En production : journaux JSON (une ligne par évènement, avec RequestId) pour la centralisation des journaux.
if (!builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing")) builder.Logging.AddJsonConsole();

builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddControllers(o => o.Filters.Add(new RejectNulFilter())).AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
// Le générateur OpenAPI lit les options HTTP (pas celles de MVC) : sans ceci, les enums sont décrits comme des entiers.
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();
builder.Services.AddSignalR();

builder.Services.AddSingleton<CatalogCache>();
builder.Services.AddMemoryCache();
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<HubConnections>();
builder.Services.AddSingleton<AccountGuard>();
builder.Services.AddSingleton<LoginThrottle>();
builder.Services.AddSingleton<MqttStatus>();
builder.Services.AddScoped<HomeService>();
builder.Services.AddScoped<AssistantService>();
// Modèle de langage de l'assistant (Assistant:Llm). Sans réglage : analyseur à règles seul, comme avant.
var llm = builder.Configuration.GetSection("Assistant:Llm").Get<AssistantLlmOptions>() ?? new AssistantLlmOptions();
builder.Services.AddSingleton(llm);
builder.Services.AddHttpClient<AssistantBrain>(c => c.Timeout = TimeSpan.FromSeconds(Math.Max(5, llm.TimeoutSeconds) + 5));
builder.Services.AddScoped<Notifier>();
builder.Services.AddScoped<Audit>();
builder.Services.AddScoped<AudiobookshelfCatalog>();
builder.Services.AddScoped<AudiobookshelfAccounts>();
// Onglet « Domingo » : résultats MLB (API publique, sans clé), relayés et mis en cache quelques minutes.
// Services auto-hébergés (Jellyfin, Jellyseerr, Sonarr… sur *.home.arpa) : sondés chaque minute, état montré dans le portail et le back-office.
builder.Services.Configure<HomeServicesOptions>(builder.Configuration.GetSection("HomeServices"));
builder.Services.AddScoped<HomeServiceProber>();
builder.Services.AddSingleton<HomeServicesMonitor>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<HomeServicesMonitor>());
builder.Services.Configure<NtfyOptions>(builder.Configuration.GetSection("Ntfy"));
builder.Services.AddHttpClient(NtfyAlerts.ClientName, c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<NtfyAlerts>();
// Notifications infonuagiques (Web Push) : inactives tant que Push__PublicKey et Push__PrivateKey ne sont pas fournis (clés VAPID).
builder.Services.Configure<PushOptions>(builder.Configuration.GetSection("Push"));
builder.Services.AddHttpClient<WebPushSender>(c => c.Timeout = TimeSpan.FromSeconds(10));
// Jellyseerr : demandes approuvées transmises automatiquement, puis suivies jusqu'à « disponible » (inactif sans Jellyseerr__ApiKey).
builder.Services.Configure<JellyseerrOptions>(builder.Configuration.GetSection("Jellyseerr"));
builder.Services.AddHttpClient<JellyseerrClient>(c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton<JellyseerrSync>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<JellyseerrSync>());
builder.Services.AddHttpClient<AiBenchmarks>(c => { c.Timeout = TimeSpan.FromSeconds(30); c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; Divertiflix/1.0)"); });
// Lecture des fils RSS/Atom, partagée par les onglets « Nicolas » (IA) et « Divertissement » (centres d'intérêt de l'équipe).
builder.Services.AddHttpClient<RssFeeds>(c => { c.Timeout = TimeSpan.FromSeconds(12); c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; Divertiflix/1.0)"); });
builder.Services.AddSingleton<AiNews>();
builder.Services.AddSingleton<HobbyNews>();
builder.Services.AddHttpClient<MlbResults>(c => { c.Timeout = TimeSpan.FromSeconds(15); c.DefaultRequestHeaders.UserAgent.ParseAdd("Divertiflix/1.0"); });

// Pont MQTT -> SignalR (capteurs ESP32 publiés sur Mosquitto). Se reconnecte seul, ne bloque jamais le démarrage.
builder.Services.AddHostedService<MqttBridgeService>();
builder.Services.AddHostedService<RetentionService>();
builder.Services.AddHostedService<AudiobookshelfSyncService>();

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = jwt.Issuer,
            ValidAudience = jwt.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.Key)),
            ClockSkew = TimeSpan.FromSeconds(30),
            RoleClaimType = System.Security.Claims.ClaimTypes.Role,
        };
        // SignalR sur WebSocket ne peut pas poser d'en-tête Authorization : le jeton voyage dans la query string.
        o.Events = new JwtBearerEvents
        {
            OnMessageReceived = ctx =>
            {
                var token = ctx.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(token) && ctx.HttpContext.Request.Path.StartsWithSegments("/api/hubs"))
                    ctx.Token = token;
                return Task.CompletedTask;
            },
            // Signature et durée ne suffisent pas : un compte désactivé ou rétrogradé perd ses droits tout de suite (cache de 5 s, vidé par les écritures).
            OnTokenValidated = async ctx =>
            {
                if (ctx.Principal is null || !await ctx.HttpContext.RequestServices.GetRequiredService<AccountGuard>().IsCurrentAsync(ctx.Principal))
                    ctx.Fail("Compte désactivé ou rôle modifié.");
            },
        };
    });
builder.Services.AddAuthorization();

// Limitation de débit : par adresse IP (préfixe /64 en IPv6) pour l'authentification et les synchronisations, par utilisateur pour le reste.
// Les plafonds se règlent par configuration (RateLimit:*), les tests les relèvent.
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.OnRejected = async (ctx, ct) =>
    {
        ctx.HttpContext.Response.ContentType = "application/problem+json";
        if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry)) ctx.HttpContext.Response.Headers.RetryAfter = ((int)retry.TotalSeconds).ToString();
        await ctx.HttpContext.Response.WriteAsJsonAsync(new { type = "about:blank", title = "Too Many Requests", status = 429, detail = "Trop de requêtes, réessayez dans un instant.", error = "Trop de requêtes, réessayez dans un instant." }, ct);
    };
    int Limit(string key, int fallback) => builder.Configuration.GetValue<int?>($"RateLimit:{key}") ?? fallback;
    static string Ip(HttpContext c) => ClientAddress.Key(c.Connection.RemoteIpAddress);
    static string Who(HttpContext c) => c.User.Identity?.IsAuthenticated == true ? c.User.UserId().ToString() : Ip(c);
    o.AddPolicy("auth", c => RateLimitPartition.GetFixedWindowLimiter("auth:" + Ip(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = Limit("AuthPerMinute", 20), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy("sync", c => RateLimitPartition.GetFixedWindowLimiter("sync:" + Ip(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = Limit("SyncPerMinute", 30), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy("write", c => RateLimitPartition.GetFixedWindowLimiter("write:" + Who(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = Limit("WritePerMinute", 30), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy("assistant", c => RateLimitPartition.GetFixedWindowLimiter("assistant:" + Who(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = Limit("AssistantPerMinute", 40), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    o.AddPolicy("media", c => RateLimitPartition.GetFixedWindowLimiter("media:" + Ip(c), _ => new FixedWindowRateLimiterOptions { PermitLimit = Limit("MediaPerMinute", 3000), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

// nginx est local : on fait confiance à X-Forwarded-* de la boucle locale seulement (adresse IP réelle pour la limitation).
builder.Services.Configure<ForwardedHeadersOptions>(o => o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto);

// React (5173) et Angular (4200) en dev ; à restreindre via Cors:Origins en prod. Pas de cookies : pas de credentials.
var origins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:5173", "http://localhost:4200"];
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();

using (var scope = app.Services.CreateScope())
    await Seeder.SeedAsync(scope.ServiceProvider, app.Configuration);

app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment()) app.UseExceptionHandler();
app.UseStatusCodePages();

// En-têtes de sécurité de l'API (nginx ajoute CSP et HSTS pour les pages).
app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["Referrer-Policy"] = "no-referrer";
    h["X-Frame-Options"] = "DENY";
    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
    await next();
});

if (app.Environment.IsDevelopment()) app.MapOpenApi();

app.UseCors();
MediaEndpoints.Map(app);
AudiobookshelfEndpoints.Map(app);
JellyfinEndpoints.Map(app);
MlbMediaEndpoints.Map(app);
// Un service auto-hébergé tombe ou revient : alerte ntfy (si un sujet est configuré).
app.Services.GetRequiredService<HomeServicesMonitor>().Changed += app.Services.GetRequiredService<NtfyAlerts>().ServiceChangedAsync;
NewsMediaEndpoints.Map(app);
app.UseAuthentication();
app.UseRateLimiter();   // après l'authentification : les plafonds « write » et « assistant » sont par utilisateur
app.UseAuthorization();
app.MapControllers();
app.MapHub<NotificationsHub>("/api/hubs/notifications", o => o.CloseOnAuthenticationExpiration = true);
app.Run();

public partial class Program; // visibilité pour les tests d'intégration
