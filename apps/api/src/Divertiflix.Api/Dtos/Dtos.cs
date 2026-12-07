using System.ComponentModel.DataAnnotations;
using Divertiflix.Api.Support;
using Divertiflix.Domain;

namespace Divertiflix.Api.Dtos;

// ------------------------------------------------------------------ Authentification

// Courriel : 200 caractères au plus à l'inscription, ce que le journal d'audit garde en entier (l'annuaire peut aller jusqu'à 256, la colonne).
public record RegisterRequest([Required, EmailAddress, MaxLength(200)] string Email, [Required, MinLength(8), MaxLength(128)] string Password, [Required, MaxLength(50)] string ProfileName);
public record LoginRequest([Required, MaxLength(256)] string Email, [Required, MaxLength(128)] string Password);
public record RefreshRequest([Required, MaxLength(256)] string RefreshToken);
public record LogoutRequest([Required, MaxLength(256)] string RefreshToken);
public record AuthResponse(string AccessToken, string RefreshToken, UserDto User);
public record UserDto(Guid Id, string Email, Role Role);

// ------------------------------------------------------------------ Catalogue

/// <summary>Nature de la source de lecture : permet au client de choisir hls.js, la balise vidéo, la balise audio ou un lien.</summary>
public enum StreamKind { Hls, Video, Audio, External }

/// <summary>Vue publique d'un titre : jamais l'URL de lecture (délivrée, signée, par /playback).</summary>
public record TitleDto(
    Guid Id, string Name, string Synopsis, int Year, TitleKind Kind, string Genre, int DurationMinutes,
    string? PosterUrl, string? BackdropUrl, string? Author, string? Narrator, string? ExternalSource,
    IReadOnlyList<string> Keywords, IReadOnlyList<string> Cast, string? Director, double? Rating, string? Maturity,
    DateTime AddedAt, bool IsPlayable, StreamKind? StreamKind, string? Credits, string? TrailerUrl = null);

/// <summary>Vue d'administration : ajoute la source de lecture brute (réservé Admin/Support).</summary>
public record AdminTitleDto(
    Guid Id, string Name, string Synopsis, int Year, TitleKind Kind, string Genre, int DurationMinutes,
    string? PosterUrl, string? BackdropUrl, string? StreamUrl, string? Author, string? Narrator, string? ExternalSource,
    IReadOnlyList<string> Keywords, IReadOnlyList<string> Cast, string? Director, double? Rating, string? Maturity,
    DateTime AddedAt, bool IsPlayable, StreamKind? StreamKind, string? Credits, string? TrailerUrl = null);

public record TitleUpsert(
    [Required, MaxLength(200)] string Name,
    [MaxLength(4000)] string Synopsis,
    [Range(1, 2200)] int Year,   // les livres audio peuvent être très anciens (Candide, 1759)
    TitleKind Kind,
    [Required, MaxLength(60)] string Genre,
    [Range(0, 6000)] int DurationMinutes,
    [MaxLength(500), SafeUrl(SitePath = true)] string? PosterUrl,
    [MaxLength(1000), SafeUrl] string? StreamUrl,
    [MaxLength(200)] string? Author = null,
    [MaxLength(200)] string? Narrator = null,
    [MaxLength(500), SafeUrl(SitePath = true)] string? BackdropUrl = null,
    List<string>? Keywords = null,
    List<string>? Cast = null,
    [MaxLength(200)] string? Director = null,
    [Range(0, 10)] double? Rating = null,
    [MaxLength(10)] string? Maturity = null,
    [MaxLength(300)] string? Credits = null,
    [MaxLength(500), SafeUrl] string? TrailerUrl = null);

public record PagedResult<T>(IReadOnlyList<T> Items, int Total, int Page, int PageSize);
public record GenreCount(string Genre, int Count);

// ------------------------------------------------------------------ Profils, progression, notes

public record ProfileDto(Guid Id, string Name, bool HasPin = false, string? MaturityLimit = null);
public record ProgressUpsert([Range(0, 360000)] int PositionSeconds, [Range(0, 360000)] int DurationSeconds);   // jusqu'à 100 h : certains livres audio dépassent 24 h
public record RatingUpsert([Range(-1, 1)] int Value);

/// <summary>Code et restriction d'âge d'un profil. Code vide ou null : retire le code. MaturityLimit null : aucune restriction.</summary>
public record ProfileLockUpdate([MaxLength(20)] string? Pin, [MaxLength(10)] string? MaturityLimit);
public record ProfileUnlock([Required, MaxLength(20)] string Pin);

// ------------------------------------------------------------------ Notifications infonuagiques (Web Push)

public record PushPublicKeyDto(string PublicKey);
public record PushSubscribeRequest([Required, MaxLength(500)] string Endpoint, [Required, MaxLength(255)] string P256dh, [Required, MaxLength(255)] string Auth);

// ------------------------------------------------------------------ Accueil et recommandations

public record ProgressDto(int PositionSeconds, int DurationSeconds, double Fraction, DateTime UpdatedAt);
public record ReasonDto(string Type, Guid? TitleId, string? Title, string? Genre, IReadOnlyList<string>? Tags);

/// <summary>Un titre prêt à afficher : fiche, état du profil (reprise, liste, note) et raison de la recommandation.</summary>
public record CardDto(TitleDto Title, ProgressDto? Progress, bool InWatchlist, int MyRating, ReasonDto? Reason, int Match);

public record RequestCardDto(Guid Id, string Name, TitleKind Kind, int? Year, RequestStatus Status, DateTime UpdatedAt, bool Mine, Guid? TitleId);

/// <summary>Type : continue, watchlist, forYou, because, trending, recent, genre, audiobooks, requests.</summary>
public record RowDto(string Id, string Type, string? Seed, Guid? SeedTitleId, IReadOnlyList<CardDto> Items, IReadOnlyList<RequestCardDto>? Requests = null);
/// <summary>Mode : continue, recommended, featured.</summary>
public record HeroDto(CardDto Card, string Mode);
public record HomeDto(IReadOnlyList<HeroDto> Hero, IReadOnlyList<RowDto> Rows, DateTime GeneratedAt, bool HasTaste);

public record TitleDetailDto(CardDto Card, IReadOnlyList<CardDto> Similar, RequestCardDto? Request);
/// <summary>Chapitre d'un livre audio : début et fin en secondes depuis le début du livre.</summary>
public record ChapterDto(string Title, double StartSeconds, double EndSeconds);
public record PlaybackDto(Guid TitleId, string Url, StreamKind Kind, int StartSeconds, DateTime ExpiresAt, List<ChapterDto>? Chapters = null);

// ------------------------------------------------------------------ Assistant

/// <summary>History : messages précédents de la personne dans la conversation (les plus récents en dernier), pour que « plutôt court » précise la demande d'avant. Rien n'est conservé côté serveur.</summary>
public record ChatRequest([Required] Guid ProfileId, [Required, MaxLength(500)] string Message, [MaxLength(5)] string? Locale, [MaxLength(6)] List<string>? History = null);
public record ChipDto(string Kind, string Label);
public record ChatStep(string Key, int? Count);
/// <summary>
/// Réponse structurée : le client rédige la phrase (FR/EN) à partir de Reply et de ses paramètres.
/// Reply : found, relaxed, nothing, similar, similarUnknown, surprise, help.
/// Message : phrase rédigée par le modèle de langage (si configuré et si la réponse contient des titres), sinon null et le client rédige.
/// Model : modèle de langage consulté pour comprendre la demande, sinon null (analyseur à règles seul).
/// </summary>
public record ChatResponse(string Reply, string? Param, string? UnknownTitle, IReadOnlyList<ChipDto> Understood, IReadOnlyList<ChatStep> Steps, IReadOnlyList<CardDto> Cards, string? Message = null, string? Model = null);

// ------------------------------------------------------------------ Demandes, notifications, support

public record RequestCreate([Required, MaxLength(200)] string Name, TitleKind Kind, [Range(1, 2200)] int? Year, [MaxLength(500)] string? Note, Guid? TitleId);
/// <summary>Jellyseerr : état du suivi automatique (sent, notfound, error) et son explication ; null si la demande n'est pas passée par Jellyseerr.</summary>
public record AdminRequestDto(Guid Id, string Name, TitleKind Kind, int? Year, string? Note, RequestStatus Status, Guid? TitleId, string RequestedBy, DateTime CreatedAt, DateTime UpdatedAt, string? SeerrState = null, string? SeerrNote = null);
public record RequestStatusUpdate(RequestStatus Status, Guid? TitleId, [MaxLength(300)] string? Reason);

public record NotificationDto(Guid Id, string Kind, string Title, string? Body, string? Link, DateTime CreatedAt, bool Read);
public record NotificationsDto(IReadOnlyList<NotificationDto> Items, int Unread);
public record MarkReadRequest(List<Guid>? Ids);

public record TicketCreate([Required, MaxLength(120)] string Subject, TicketCategory Category, [Required, MaxLength(4000)] string Message);
public record TicketReply([Required, MaxLength(4000)] string Body);
public record TicketMessageDto(Guid Id, bool FromStaff, string Body, DateTime At);
public record TicketSummaryDto(Guid Id, string Subject, TicketCategory Category, TicketStatus Status, DateTime CreatedAt, DateTime UpdatedAt);
public record TicketDetailDto(TicketSummaryDto Ticket, IReadOnlyList<TicketMessageDto> Messages);
public record AdminTicketDto(TicketSummaryDto Ticket, string Requester, int Messages);
public record TicketStatusUpdate(TicketStatus Status);

// ------------------------------------------------------------------ Administration

public record AdminUserDto(Guid Id, string Email, Role Role, AccountSource Source, bool IsActive, DateTime CreatedAt, int Profiles);
public record AdminUserUpdate(Role? Role, bool? IsActive);
public record StatsDto(
    int Titles, int Playable, int Movies, int Series, int Audiobooks, IReadOnlyList<GenreCount> ByGenre,
    int Users, int ActiveUsers, int Staff,
    int RequestsPending, int RequestsInProgress, int TicketsOpen, int ActiveProfiles7d, int Plays24h);

public record ServiceStatus(string Id, string State, int? LatencyMs);
public record StatusDto(string Version, string State, IReadOnlyList<ServiceStatus> Services, DateTime At);

// ------------------------------------------------------------------ Synchronisations machine à machine

/// <summary>Courriel et nom sont contrôlés par la synchronisation, compte par compte : un compte invalide ne fait pas échouer le lot.</summary>
public record DirectoryAccountDto(string? Email, string? DisplayName, List<string>? Groups);
public record DirectorySyncRequest([Required, MaxLength(5000)] List<DirectoryAccountDto> Accounts);
/// <summary>Errors : comptes ignorés parce que leur courriel est invalide (les autres sont traités).</summary>
public record DirectorySyncResult(int Created, int Updated, int Deactivated, int Conflicts, int Errors = 0);

public record AudiobookItemDto(
    [Required, MaxLength(200)] string ExternalId,
    [Required, MaxLength(200)] string Name,
    [MaxLength(4000)] string? Synopsis,
    [MaxLength(200)] string? Author,
    [MaxLength(200)] string? Narrator,
    [Range(0, 100000)] int DurationMinutes,
    [MaxLength(500), SafeUrl(SitePath = true)] string? CoverUrl,
    [Required, MaxLength(1000), SafeUrl] string StreamUrl,
    [MaxLength(60)] string? Genre);
public record AudiobookshelfSyncRequest([Required, MaxLength(5000)] List<AudiobookItemDto> Items);
public record AudiobookshelfSyncResult(int Created, int Updated);
/// <summary>Synchronisation Jellyfin : titres créés, mis à jour, et retirés de la lecture (plus dans Jellyfin).</summary>
public record JellyfinSyncResult(int Created, int Updated, int Removed);

// ------------------------------------------------------------------ MLB (onglet « Domingo »)
public record MlbTeamDto(int Id, string Name, string Abbreviation, int? Score, bool IsWinner, string? Record, string LogoUrl, int? Hits = null, int? Errors = null);
/// <summary>Une manche de la feuille de match : points de chaque équipe (null : manche non jouée, ex. fin de la 9e quand l'équipe locale mène).</summary>
public record MlbInningDto(int Number, int? AwayRuns, int? HomeRuns);
/// <summary>Status : « Final » ou « Live ». GameType : R (saison), F/D/L/W (séries : wild card, division, ligue, Série mondiale)…</summary>
public record MlbGameDto(long Id, string Status, string DetailedState, string GameType, string? SeriesDescription, int? SeriesGameNumber, DateTime? StartTime, string? Venue, int? Inning, string? InningHalf, MlbTeamDto Away, MlbTeamDto Home, List<MlbInningDto>? Innings = null);
public record MlbDayDto(string Date, List<MlbGameDto> Games);
public record MlbResultsDto(List<MlbDayDto> Days, DateTime UpdatedAt);
/// <summary>Fait saillant vidéo : MP4 hébergé par la MLB (mlb-cuts-diamond.mlb.com), vignette sur img.mlbstatic.com.</summary>
public record MlbHighlightDto(string Id, string Title, string? Description, int DurationSeconds, DateTime? Date, string VideoUrl, string? PosterUrl, string Matchup, long GameId);

// ------------------------------------------------------------------ Nouvelles de l'IA (onglet « Nicolas »)
/// <summary>Article : texte seul (jamais de HTML), lien vers le site d'origine, image relayée par le portail. Feed : le fil d'où il vient ; Source : le média.</summary>
/// <summary>Coverage : nombre de médias différents qui couvrent le même sujet (mesure de popularité, 1 = un seul).</summary>
public record NewsItemDto(string Id, string Title, string? Summary, string Url, string Source, string Feed, string Language, DateTime PublishedAt, string? ImageUrl, int Coverage = 1);
public record NewsSourceDto(string Name, string Language, int Count, bool Ok);
/// <summary>WindowHours : 24 d'habitude, 72 un jour creux (trop peu d'articles dans les dernières 24 h).</summary>
public record AiNewsDto(List<NewsItemDto> Items, List<NewsSourceDto> Sources, int WindowHours, DateTime UpdatedAt);
/// <summary>Modèle classé. Score : ECI pour le classement général, pourcentage (0-100) pour un banc d'essai. Effort : niveau de raisonnement évalué (max, high…).</summary>
public record BenchModelDto(string Name, string? Effort, string Organization, string? Date, double Score, double? Low, double? High);
/// <summary>Entrée d'un banc d'essai (score en %). Types distincts par liste : le générateur OpenAPI de .NET 9 décrit sinon un type répété comme vide.</summary>
public record BenchEntryDto(string Name, string? Effort, string Organization, string? Date, double Score);
/// <summary>Dernier modèle évalué (indice ECI).</summary>
public record BenchLatestDto(string Name, string Organization, string? Date, double Score);
public record BenchmarkDto(string Id, string Name, List<BenchEntryDto> Top);
/// <summary>Données d'Epoch AI, sous licence CC BY 4.0 : la source et la licence sont affichées avec le classement.</summary>
public record AiBenchmarksDto(List<BenchModelDto> Leaderboard, List<BenchLatestDto> Latest, List<BenchmarkDto> Benchmarks, string Source, string SourceUrl, string License, DateTime UpdatedAt);

// ------------------------------------------------------------------ Centres d'intérêt de l'équipe (onglet « Divertissement »)
/// <summary>Un membre de l'équipe, chacun avec ses propres centres d'intérêt.</summary>
public enum Teammate { Emilien, Alexi, Abdoullah, Maxence }
/// <summary>Une rubrique (ex. « OSRS ») : ses nouvelles et l'état de ses fils.</summary>
public record HobbySectionDto(string Key, string Label, List<NewsItemDto> Items, List<NewsSourceDto> Sources);
public record HobbyNewsDto(List<HobbySectionDto> Sections, DateTime UpdatedAt);

// ------------------------------------------------------------------ Services auto-hébergés (onglet « Services », page « Infrastructure »)
/// <summary>
/// État d'un service. State : up, degraded, down, unknown (pas encore sondé), noui (pas d'interface web). Tls : verified, untrusted
/// (autorité inconnue de ce serveur), name-mismatch, expired, traefik-default (route absente). Since : depuis quand l'état n'a pas changé.
/// </summary>
public record ServiceProbeDto(string Key, string Name, string? Url, bool Portal, string State, int? LatencyMs, int? HttpCode, string? Tls,
    DateTime? CertNotAfter, string? CertIssuer, string? Error, DateTime? CheckedAt, DateTime? Since = null);
