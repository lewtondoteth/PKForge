using System.Security.Cryptography;
using Xunit;

namespace PKForge.Gaff.Tests;

public sealed class GaffSessionCacheTests
{
    [Fact]
    public async Task OfflineSnapshotRequiresAnUnexpiredSessionForTheSameAccountAndOrigin()
    {
        var temp = Directory.CreateTempSubdirectory("gaff-cache.");
        try
        {
            var origin = new Uri("https://gaff.example:4173");
            var ticket = new GaffSessionTicket("valid-ticket", DateTimeOffset.UtcNow.AddDays(1));
            var session = new GaffSavedSession(origin.GetLeftPart(UriPartial.Authority), "alice",
                ticket, RandomNumberGenerator.GetBytes(32));
            var path = Path.Combine(temp.FullName, "vault");
            var cache = new GaffSessionCache(path);
            var id = Guid.NewGuid();
            await cache.WriteAsync(session, new([new(id, "Private Pokémon", 1, [])],
                new(11, 30, [id], "Night", null, [], [])));
            Assert.True(session.Matches(origin));
            Assert.False(session.Matches(new Uri("https://gaff.example")));
            var snapshot = Assert.IsType<GaffOfflineSnapshot>(await cache.ReadAsync(session));
            Assert.Equal(id, Assert.Single(snapshot.Boxes).Id);
            Assert.Equal("Night", snapshot.Park?.Phase);
            Assert.Null(await cache.ReadAsync(session with { Account = "bob" }));
            Assert.Null(await cache.ReadAsync(session with { Origin = "https://other.example" }));
            Assert.Null(await cache.ReadAsync(session with { Key = RandomNumberGenerator.GetBytes(32) }));
            Assert.Null(await cache.ReadAsync(session with { Ticket = ticket with { Expires = DateTimeOffset.UtcNow } }));
            Assert.DoesNotContain("Private Pokémon", await File.ReadAllTextAsync(path));
            var tampered = await File.ReadAllBytesAsync(path);
            tampered[^1] ^= 1;
            await File.WriteAllBytesAsync(path, tampered);
            Assert.Null(await cache.ReadAsync(session));
            cache.Delete();
            Assert.Null(await cache.ReadAsync(session));
        }
        finally { temp.Delete(recursive: true); }
    }
}
