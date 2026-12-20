using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace PKForge.Gaff.Tests;

public sealed class GaffApiTests
{
    [Theory]
    [InlineData("https://10.0.0.21:4173", true)]
    [InlineData("https://gaff.example/", true)]
    [InlineData("https://[::1]:4173", true)]
    [InlineData("http://gaff.example", false)]
    [InlineData("https://gaff.example/api", false)]
    [InlineData("https://user:pass@gaff.example", false)]
    [InlineData("https://gaff.example/?account=other", false)]
    [InlineData("https://gaff.example/#fragment", false)]
    public void AcceptsOnlyHttpsOrigins(string value, bool expected) =>
        Assert.Equal(expected, GaffApi.TryOrigin(value, out _));

    [Fact]
    public async Task UsesAnIsolatedSessionAndReadsVaultDetailsOverValidatedHttps()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));

        var pokemonId = Guid.NewGuid();
        var boxId = Guid.NewGuid();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(cert)));
        await using var server = builder.Build();
        server.MapPost("/api/account/login", (HttpContext ctx, GaffLogin login) =>
        {
            if (login.Username == "redirect") return Results.Redirect("/api/account/redirected", preserveMethod: true);
            if (login.Password != "test-password") return Results.Unauthorized();
            ctx.Response.Cookies.Append("pokemon-gaff.session", login.Username, new CookieOptions
            {
                Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict,
                Expires = login.RememberMe ? DateTimeOffset.UtcNow.AddDays(30) : null,
            });
            return Results.Ok(new { login.Username });
        });
        server.MapGet("/api/account", (HttpContext ctx) =>
            ctx.Request.Cookies["pokemon-gaff.session"] is { } name
                ? Results.Ok(new { username = name }) : Results.Unauthorized());
        server.MapPost("/api/account/redirected", () => Results.Ok(new { username = "unexpected" }));
        server.MapPost("/api/account/logout", (HttpContext ctx, GaffLogout input) =>
        {
            if (!input.Confirm) return Results.BadRequest();
            ctx.Response.Cookies.Delete("pokemon-gaff.session", new CookieOptions { Secure = true, Path = "/" });
            return Results.NoContent();
        });
        server.MapGet("/api/boxes", (HttpContext ctx) => ctx.Request.Cookies["pokemon-gaff.session"] switch
        {
            "alice" => Results.Ok(new[] { new GaffBox(boxId, "Box 1", 4,
                [null, new(pokemonId, "Pikachu", 21, true, "Sparky", 25, false, false, 0, 3)]) }),
            "bob" => Results.Ok(Array.Empty<GaffBox>()),
            _ => Results.Unauthorized(),
        });
        server.MapGet("/api/collection/pokemon/{id:guid}", (HttpContext ctx, Guid id) =>
            ctx.Request.Cookies["pokemon-gaff.session"] == "alice" && id == pokemonId
                ? Results.Ok(new GaffSummary(id, "Pikachu", "Sparky",
                    new("Normal", "Emerald", "Jolly", "Static", ["Electric"], ["Thunder Shock"], [46, 31, 22, 47, 28, 23])))
                : Results.NotFound());
        byte[] pokemonArt = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jg1sAAAAASUVORK5CYII=");
        server.MapGet("/api/collection/art", (HttpContext ctx, int species, int form, bool shiny) =>
        {
            if (ctx.Request.Cookies["pokemon-gaff.session"] is null) return Results.Unauthorized();
            Assert.Equal(25, species);
            Assert.False(shiny);
            return form == 0 ? Results.File(pokemonArt, "image/png") : Results.NotFound();
        });
        Guid? parkRequestId = null;
        var park = new GaffParkState(11, 30, [pokemonId], "Night", null,
            [new(pokemonId.ToString(), "Pikachu", "sleeping", "Happy", "Friendly", 4, true),
                new("wild-visitor", "Pidgey", "visiting", "Happy", "Bold", 0, false)], ["Cheri", "Aspear"]);
        server.MapGet("/api/pokepark", (HttpContext ctx) => ctx.Request.Cookies["pokemon-gaff.session"] == "alice"
            ? Results.Ok(park) : Results.Unauthorized());
        server.MapPost("/api/pokepark/actions", (HttpContext ctx, GaffParkCare action) =>
        {
            if (ctx.Request.Cookies["pokemon-gaff.session"] != "alice") return Results.Unauthorized();
            Assert.Equal((11L, "feed", pokemonId, 1), (action.Revision, action.Action, action.PokemonId, action.Berry!.Value));
            if (parkRequestId is null)
            {
                parkRequestId = action.RequestId;
                return Results.StatusCode(503);
            }
            Assert.Equal(parkRequestId, action.RequestId);
            return Results.Ok(park with { Revision = 12, Message = "Fed Aspear." });
        });
        var nativeDevice = Guid.NewGuid();
        server.MapPost("/api/pokewalker/actions", (HttpContext ctx, GaffWalkerAction action) =>
        {
            if (ctx.Request.Cookies["pokemon-gaff.session"] != "alice") return Results.Unauthorized();
            Assert.NotEqual(Guid.Empty, action.RequestId);
            if (action.Action == "steps")
            {
                Assert.Equal(4L, action.Revision);
                Assert.Equal(new GaffSensorReading(nativeDevice, 2, 6_000_000, 1024), action.Sensor);
                return Results.Ok(new GaffWalkerState(5, new("Pikachu", 110, nativeDevice, 0), [], 20, 10, 3, 4, 6,
                    null, null, [], "Synced steps."));
            }
            Assert.Equal((3L, "search", 2), (action.Revision, action.Action, action.Choice!.Value));
            return Results.Ok(new GaffWalkerState(4, new("Pikachu", 100, null, 0), [], 20, 10, 3, 4, 6, null,
                null, [], "Caught Nidoran."));
        });
        server.MapGet("/api/companion-widgets", (HttpContext ctx, string art, string kinds, bool animate) =>
        {
            if (ctx.Request.Cookies["pokemon-gaff.session"] != "alice") return Results.Unauthorized();
            if (kinds == "large") return Results.Text(new string('x', 1_048_577));
            Assert.Equal("wide", art);
            Assert.Equal("egg,walker", kinds);
            Assert.True(animate);
            return Results.Ok(new { art = new { egg = "still", walker = new[] { "one", "two" } } });
        });
        server.MapPut("/api/companion-widgets/egg", (HttpContext ctx, GaffEggWidget egg) =>
        {
            if (ctx.Request.Cookies["pokemon-gaff.session"] != "alice") return Results.Unauthorized();
            Assert.Equal(pokemonId, egg.PokemonId);
            return Results.NoContent();
        });
        var nativeBytes = Enumerable.Repeat((byte)0xff, GaffSave.Maximum).ToArray();
        var patchedBytes = (byte[])nativeBytes.Clone();
        patchedBytes[0] = 0;
        var id = Guid.NewGuid();
        var preparations = 0;
        var verification = 0;
        server.MapPost("/api/save-sessions/inspect", async (HttpContext ctx) =>
        {
            if (ctx.Request.Cookies["pokemon-gaff.session"] != "alice") return Results.Unauthorized();
            var body = await GaffSave.ReadAsync(ctx.Request.Body);
            return Results.Ok(new GaffGame("Black", "Trainer", 5, GaffSave.Hash(body),
                [new("Box 1", new GaffGamePokemon?[30])]));
        });
        server.MapPost("/api/transfers/batch", (HttpContext ctx, GaffTransferRequest request) =>
        {
            if (ctx.Request.Cookies["pokemon-gaff.session"] != "alice") return Results.Unauthorized();
            Assert.Equal(id, request.Id);
            Assert.Equal(nativeBytes, request.Save);
            Assert.Equal(4L, Assert.Single(request.Items).Revision);
            Assert.True(ctx.Request.ContentLength < 701_000);
            preparations++;
            return Results.Ok(new GaffPreparedTransfer(id));
        });
        server.MapGet($"/api/transfers/{id:D}/original", () => Results.File(nativeBytes, "application/octet-stream"));
        server.MapPost($"/api/transfers/{id:D}/download", () => Results.File(patchedBytes, "application/octet-stream"));
        server.MapPost($"/api/transfers/{id:D}/verify-linked", async (HttpContext ctx) =>
        {
            Assert.Equal(patchedBytes, await GaffSave.ReadAsync(ctx.Request.Body));
            return ++verification == 1 ? Results.StatusCode(503) : Results.NoContent();
        });
        await server.StartAsync();
        var origin = new UriBuilder(server.Urls.Single()) { Host = "localhost" }.Uri;

        using var alice = new GaffApi(origin, cert);
        using var bob = new GaffApi(origin, cert);
        using var untrusted = new GaffApi(origin);
        using var mismatched = new GaffApi(new Uri(server.Urls.Single()), cert);

        Assert.Null((await Assert.ThrowsAsync<HttpRequestException>(untrusted.GetBoxesAsync)).StatusCode);
        Assert.Null((await Assert.ThrowsAsync<HttpRequestException>(mismatched.GetBoxesAsync)).StatusCode);
        Assert.Equal(HttpStatusCode.TemporaryRedirect,
            (await Assert.ThrowsAsync<HttpRequestException>(() => alice.SignInAsync("redirect", "test-password"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Assert.ThrowsAsync<HttpRequestException>(() => alice.SignInAsync("alice", "incorrect"))).StatusCode);
        Assert.Equal("alice", await alice.SignInAsync("alice", "test-password", rememberMe: true));
        var ticket = Assert.IsType<GaffSessionTicket>(alice.GetTicket());
        using var restored = new GaffApi(origin, cert);
        restored.RestoreTicket(ticket);
        Assert.Equal("alice", await restored.GetAccountAsync());
        var box = Assert.Single(await alice.GetBoxesAsync());
        Assert.Equal((boxId, 4L), (box.Id, box.Revision));
        Assert.Null(box.Slots[0]);
        Assert.Equal(pokemonId, box.Slots[1]?.Id);
        var pokemon = Assert.IsType<GaffPokemon>(box.Slots[1]);
        Assert.Equal((0, 3), (pokemon.Form, pokemon.Format));
        Assert.Equal(pokemonArt, await alice.GetPokemonArtAsync(pokemon, CancellationToken.None));
        Assert.Null(await alice.GetPokemonArtAsync(pokemon with { Form = 1 }, CancellationToken.None));
        Assert.Null(await alice.GetPokemonArtAsync(pokemon with { Form = null }, CancellationToken.None));
        Assert.Null(await alice.GetPokemonArtAsync(pokemon with { IsEgg = true }, CancellationToken.None));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<HttpRequestException>(
            () => bob.GetPokemonArtAsync(pokemon, CancellationToken.None))).StatusCode);
        var summary = Assert.IsType<GaffSummary>(await alice.GetSummaryAsync(pokemonId));
        var details = Assert.IsType<GaffDetails>(summary.Details);
        Assert.Equal("Electric", Assert.Single(details.Types));
        Assert.Equal(6, details.Stats.Length);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Assert.ThrowsAsync<HttpRequestException>(bob.GetBoxesAsync)).StatusCode);
        Assert.Equal("bob", await bob.SignInAsync("bob", "test-password"));
        Assert.Null(bob.GetTicket());
        Assert.Empty(await bob.GetBoxesAsync());
        Assert.Null(await bob.GetSummaryAsync(pokemonId));
        Assert.Equal("wild-visitor", (await alice.GetParkAsync()).Actors[1].Id);
        Assert.Equal("Fed Aspear.", (await alice.CareAsync(11, pokemonId, "feed", 1)).Message);
        Assert.Equal("Caught Nidoran.", (await alice.WalkerActionAsync(3, "search", 2)).Message);
        var synced = await alice.WalkerActionAsync(4, "steps", sensor: new(nativeDevice, 2, 6_000_000, 1024));
        Assert.Equal((nativeDevice, 110), (synced.Walk!.Device!.Value, synced.Walk.Steps));
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Assert.ThrowsAsync<HttpRequestException>(() => bob.WalkerActionAsync(3, "search", 2))).StatusCode);
        await alice.SetEggWidgetAsync(pokemonId);
        using var art = await alice.GetWidgetArtAsync("egg,walker", "wide", true, default);
        Assert.Equal(2, art.RootElement.GetProperty("art").GetProperty("walker").GetArrayLength());
        await Assert.ThrowsAsync<InvalidDataException>(() => alice.GetWidgetArtAsync("large", "wide", false, default));
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Assert.ThrowsAsync<HttpRequestException>(() => bob.GetWidgetArtAsync("egg", "small", false, default))).StatusCode);
        var inspection = await alice.InspectSaveAsync(nativeBytes);
        Assert.Equal("Black", inspection.Game);
        var scratch = Directory.CreateTempSubdirectory("gaff-native-tests.");
        try
        {
            var journal = new GaffTransferJournal(scratch.FullName);
            await journal.CreateAsync(new(id, origin.GetLeftPart(UriPartial.Authority), "alice", "test-document",
                "deposit", inspection.Sha256, [new(boxId, 1, 4, 0, 0)]), nativeBytes);
            var installed = new byte[nativeBytes.Length];
            var writes = 0;
            Task<byte[]> Read(string doc)
            {
                Assert.Equal("test-document", doc);
                return Task.FromResult(installed);
            }
            Task Write(string doc, byte[] data)
            {
                Assert.Equal("test-document", doc);
                writes++;
                installed = data;
                return Task.CompletedTask;
            }

            var authority = origin.GetLeftPart(UriPartial.Authority);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                journal.ResumeAsync(bob, authority, "bob", Read, Write));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                journal.ResumeAsync(alice, authority, "alice", Read, Write));
            Assert.True(journal.Exists);
            Assert.Equal(0, writes); // The independently changed file was preserved.
            using var backup = new MemoryStream();
            await journal.ExportOriginalAsync(backup);
            Assert.Equal(nativeBytes, backup.ToArray());

            installed = nativeBytes;
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                journal.ResumeAsync(alice, authority, "alice", Read, Write));
            Assert.True(journal.Exists);
            Assert.Equal(1, writes);
            var reopened = new GaffTransferJournal(scratch.FullName);
            await reopened.ResumeAsync(alice, authority, "alice", Read, Write);
            Assert.False(reopened.Exists);
            Assert.Equal(patchedBytes, installed);
            Assert.Equal(1, preparations);
            Assert.Equal(1, writes);
            Assert.Equal(2, verification);
        }
        finally { scratch.Delete(recursive: true); }
        await alice.SignOutAsync();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Assert.ThrowsAsync<HttpRequestException>(alice.GetBoxesAsync)).StatusCode);
    }
}
