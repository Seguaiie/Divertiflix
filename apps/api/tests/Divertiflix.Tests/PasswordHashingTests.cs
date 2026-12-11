using System.Diagnostics;
using System.Net;
using Divertiflix.Api.Auth;
using Divertiflix.Api.Dtos;
using Divertiflix.Domain;
using Divertiflix.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Divertiflix.Tests;

public class Argon2HasherTests(ITestOutputHelper output)
{
    private static readonly Argon2PasswordHasher<User> Hasher = new();

    [Fact]
    public void Hash_is_salted_argon2id_in_phc_format_and_verifies_only_the_right_password()
    {
        var a = Hasher.HashPassword(new User(), "Correct horse 42!");
        var b = Hasher.HashPassword(new User(), "Correct horse 42!");
        Assert.StartsWith("$argon2id$v=19$m=", a);
        Assert.Equal(5, a.Split('$', StringSplitOptions.RemoveEmptyEntries).Length);   // argon2id, v, paramètres, sel, hash
        Assert.NotEqual(a, b);                                                             // sel aléatoire : même mot de passe, hash différents
        Assert.NotEqual(PasswordVerificationResult.Failed, Hasher.VerifyHashedPassword(new User(), a, "Correct horse 42!"));
        Assert.Equal(PasswordVerificationResult.Failed, Hasher.VerifyHashedPassword(new User(), a, "correct horse 42!"));
    }

    [Fact]
    public void Old_pbkdf2_hashes_still_verify_but_ask_to_be_rehashed()
    {
        var legacy = new PasswordHasher<User>().HashPassword(new User(), "ancien-mot-de-passe");
        Assert.StartsWith("AQAAAA", legacy);
        Assert.Equal(PasswordVerificationResult.SuccessRehashNeeded, Hasher.VerifyHashedPassword(new User(), legacy, "ancien-mot-de-passe"));
        Assert.Equal(PasswordVerificationResult.Failed, Hasher.VerifyHashedPassword(new User(), legacy, "autre"));
    }

    [Fact]
    public void Weaker_parameters_ask_for_rehash_and_corrupted_hashes_fail_safely()
    {
        var current = Argon2Config.Settings;
        try
        {
            Argon2Config.Configure(new Argon2Settings(8_192, 1, 1));
            var weak = Hasher.HashPassword(new User(), "pw");
            Argon2Config.Configure(new Argon2Settings(8_192, 2, 1));
            Assert.Equal(PasswordVerificationResult.SuccessRehashNeeded, Hasher.VerifyHashedPassword(new User(), weak, "pw"));
            Assert.Equal(PasswordVerificationResult.Success, Hasher.VerifyHashedPassword(new User(), Hasher.HashPassword(new User(), "pw"), "pw"));
        }
        finally { Argon2Config.Configure(current); }

        foreach (var bad in new[] { "", "$argon2id$v=19$m=99999999,t=1,p=1$c2FsdHNhbHQ$aGFzaGhhc2hoYXNoaGFzaA", "$argon2id$v=19$garbage", "$argon2id$v=19$m=8192,t=1,p=1$!!$!!" })
            Assert.Equal(PasswordVerificationResult.Failed, Hasher.VerifyHashedPassword(new User(), bad, "pw"));
    }

    [Fact]
    public void Production_parameters_are_the_owasp_minimum_and_take_a_measurable_time()
    {
        var prod = new Argon2Settings();
        Assert.Equal((19_456, 2, 1), (prod.MemoryKiB, prod.Iterations, prod.Parallelism));
        var current = Argon2Config.Settings;
        try
        {
            Argon2Config.Configure(prod);
            var h = Hasher.HashPassword(new User(), "mesure");   // premier appel : compilation JIT, non mesuré
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < 3; i++) Hasher.HashPassword(new User(), "mesure");
            output.WriteLine($"Argon2id 19 Mio / 2 passes : {sw.ElapsedMilliseconds / 3} ms par hash ; {h[..40]}…");
            Assert.StartsWith("$argon2id$v=19$m=19456,t=2,p=1$", h);
        }
        finally { Argon2Config.Configure(current); }
    }
}

public class PasswordUpgradeTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Logging_in_with_an_old_pbkdf2_hash_upgrades_it_to_argon2id()
    {
        var email = $"u{Guid.NewGuid():N}@test.com";
        await f.RegisterAsync(email);
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DivertiflixDbContext>();
            var u = await db.Users.SingleAsync(x => x.Email == email);
            Assert.StartsWith("$argon2id$", u.PasswordHash);                       // nouveaux comptes : Argon2id d'emblée
            u.PasswordHash = new PasswordHasher<User>().HashPassword(u, "Passw0rd!");   // comme un compte d'avant la migration
            await db.SaveChangesAsync();
        }

        var res = await f.CreateClient().PostAsync("/api/auth/login", new LoginRequest(email, "Passw0rd!"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using (var scope = f.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DivertiflixDbContext>();
            Assert.StartsWith("$argon2id$v=19$", (await db.Users.AsNoTracking().SingleAsync(x => x.Email == email)).PasswordHash);
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().PostAsync("/api/auth/login", new LoginRequest(email, "mauvais"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.CreateClient().PostAsync("/api/auth/login", new LoginRequest(email, "Passw0rd!"))).StatusCode);
    }
}
