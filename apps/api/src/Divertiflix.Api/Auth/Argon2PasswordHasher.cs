using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;
using Microsoft.AspNetCore.Identity;

namespace Divertiflix.Api.Auth;

/// <summary>
/// Paramètres Argon2id (section « Passwords » : Passwords__MemoryKiB, Passwords__Iterations, Passwords__Parallelism).
/// Défauts : minimum recommandé par l'OWASP (19 Mio, 2 passes, 1 fil). Appliqués une fois au démarrage par <see cref="Argon2Config.Configure"/>.
/// </summary>
public sealed record Argon2Settings(int MemoryKiB = 19_456, int Iterations = 2, int Parallelism = 1)
{
    public static Argon2Settings From(IConfiguration config) => new(
        Math.Max(8_192, config.GetValue("Passwords:MemoryKiB", 19_456)),
        Math.Max(1, config.GetValue("Passwords:Iterations", 2)),
        Math.Clamp(config.GetValue("Passwords:Parallelism", 1), 1, 16));
}

/// <summary>Paramètres Argon2id en vigueur, communs à tous les types hachés (comptes, codes de profil).</summary>
public static class Argon2Config
{
    private static Argon2Settings _settings = new();
    public static Argon2Settings Settings => _settings;
    /// <summary>Réglés au démarrage (Program.cs) ; les tests les abaissent pour rester rapides.</summary>
    public static void Configure(Argon2Settings settings) => _settings = settings;
}

/// <summary>
/// Hachage des mots de passe et des codes de profil en Argon2id, au format PHC :
/// <c>$argon2id$v=19$m=19456,t=2,p=1$&lt;sel&gt;$&lt;hash&gt;</c> (sel aléatoire de 128 bits par mot de passe, hash de 256 bits, base64 sans « = »).
/// Les anciens hash (PBKDF2-HMAC-SHA512 d'ASP.NET Identity, « AQAAAA… ») sont encore acceptés et signalés
/// <see cref="PasswordVerificationResult.SuccessRehashNeeded"/> : l'appelant les remplace à la connexion suivante, sans réinitialisation.
/// Un hash Argon2id aux paramètres plus faibles que les paramètres actuels est signalé de la même façon.
/// </summary>
public sealed class Argon2PasswordHasher<T> : IPasswordHasher<T> where T : class
{
    private const string Prefix = "$argon2id$v=19$";
    private const int SaltBytes = 16, HashBytes = 32;
    private static readonly PasswordHasher<T> Legacy = new();

    public string HashPassword(T user, string password)
    {
        var s = Argon2Config.Settings;
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Compute(password, salt, s.MemoryKiB, s.Iterations, s.Parallelism);
        return $"{Prefix}m={s.MemoryKiB},t={s.Iterations},p={s.Parallelism}${B64(salt)}${B64(hash)}";
    }

    public PasswordVerificationResult VerifyHashedPassword(T user, string hashedPassword, string providedPassword)
    {
        if (string.IsNullOrEmpty(hashedPassword)) return PasswordVerificationResult.Failed;
        if (!hashedPassword.StartsWith(Prefix, StringComparison.Ordinal))
            // Ancien hash PBKDF2 : vérifié une dernière fois, puis à remplacer.
            return Legacy.VerifyHashedPassword(user, hashedPassword, providedPassword) == PasswordVerificationResult.Failed
                ? PasswordVerificationResult.Failed : PasswordVerificationResult.SuccessRehashNeeded;

        if (!TryParse(hashedPassword, out var m, out var t, out var p, out var salt, out var expected)) return PasswordVerificationResult.Failed;
        var actual = Compute(providedPassword, salt, m, t, p, expected.Length);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected)) return PasswordVerificationResult.Failed;
        var s = Argon2Config.Settings;
        return m < s.MemoryKiB || t < s.Iterations || p != s.Parallelism
            ? PasswordVerificationResult.SuccessRehashNeeded : PasswordVerificationResult.Success;
    }

    private static byte[] Compute(string password, byte[] salt, int memoryKiB, int iterations, int parallelism, int length = HashBytes)
    {
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt, MemorySize = memoryKiB, Iterations = iterations, DegreeOfParallelism = parallelism,
        };
        return argon.GetBytes(length);
    }

    /// <summary>Lit « $argon2id$v=19$m=…,t=…,p=…$sel$hash ». Bornes larges mais finies : un hash corrompu ne doit pas réserver des Go.</summary>
    private static bool TryParse(string phc, out int m, out int t, out int p, out byte[] salt, out byte[] hash)
    {
        m = t = p = 0; salt = hash = [];
        var parts = phc[Prefix.Length..].Split('$');
        if (parts.Length != 3) return false;
        foreach (var kv in parts[0].Split(','))
        {
            var pair = kv.Split('=');
            if (pair.Length != 2 || !int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var v)) return false;
            switch (pair[0]) { case "m": m = v; break; case "t": t = v; break; case "p": p = v; break; default: return false; }
        }
        if (m is < 8 or > 1_048_576 || t is < 1 or > 64 || p is < 1 or > 16) return false;
        try { salt = FromB64(parts[1]); hash = FromB64(parts[2]); }
        catch (FormatException) { return false; }
        return salt.Length >= 8 && hash.Length >= 16;
    }

    private static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=');

    private static byte[] FromB64(string s) => Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
}
