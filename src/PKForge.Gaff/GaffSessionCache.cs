using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PKForge.Gaff;

internal sealed record GaffSavedSession(string Origin, string Account, GaffSessionTicket Ticket, byte[] Key)
{
    public bool Matches(Uri origin) => Origin == origin.GetLeftPart(UriPartial.Authority) &&
        !string.IsNullOrEmpty(Account) && Ticket?.IsUsable == true && Key is { Length: 32 };
}

internal sealed record GaffOfflineSnapshot(GaffBox[] Boxes, GaffParkState? Park = null, GaffWalkerState? Walker = null);

internal sealed class GaffSessionCache(string path)
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int Limit = 4 * 1024 * 1024;

    public async Task WriteAsync(GaffSavedSession session, GaffOfflineSnapshot snapshot)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, GaffJson.Default.GaffOfflineSnapshot);
        if (bytes.Length > Limit) return;
        var blob = new byte[NonceSize + TagSize + bytes.Length];
        RandomNumberGenerator.Fill(blob.AsSpan(0, NonceSize));
        using var cipher = new AesGcm(session.Key, TagSize);
        cipher.Encrypt(blob.AsSpan(0, NonceSize), bytes, blob.AsSpan(NonceSize + TagSize),
            blob.AsSpan(NonceSize, TagSize), Scope(session));
        var temporary = path + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, blob);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public async Task<GaffOfflineSnapshot?> ReadAsync(GaffSavedSession session)
    {
        if (!session.Ticket.IsUsable) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= NonceSize + TagSize or > Limit + NonceSize + TagSize) return null;
            var blob = await File.ReadAllBytesAsync(path);
            var bytes = new byte[blob.Length - NonceSize - TagSize];
            using var cipher = new AesGcm(session.Key, TagSize);
            cipher.Decrypt(blob.AsSpan(0, NonceSize), blob.AsSpan(NonceSize + TagSize),
                blob.AsSpan(NonceSize, TagSize), bytes, Scope(session));
            if (bytes.Length > 0 && bytes[0] == (byte)'[')
                return new(JsonSerializer.Deserialize(bytes, GaffJson.Default.GaffBoxArray) ?? []);
            return JsonSerializer.Deserialize(bytes, GaffJson.Default.GaffOfflineSnapshot);
        }
        catch (Exception error) when (error is IOException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    public void Delete() => File.Delete(path);

    private static byte[] Scope(GaffSavedSession session) => Encoding.UTF8.GetBytes(
        session.Origin + "\n" + session.Account);
}
