using System.Security.Cryptography;
using System.Text.Json;

namespace PKForge.Gaff;

internal static class GaffSave
{
    public const int Maximum = 0x80000;

    public static async Task<byte[]> ReadAsync(Stream stream, CancellationToken token = default)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, token);
            if (count == 0) break;
            if (output.Length + count > Maximum)
                throw new InvalidDataException("The selected file exceeds the supported save size.");
            output.Write(buffer, 0, count);
        }
        if (output.Length is not (0x8000 or 0x802c or 0x8030 or 0x20000 or 0x80000 or
            0x65600 or 0x76000 or 0x6be00 or 0x6cc00))
            throw new InvalidDataException("Choose a supported raw Pokémon save.");
        return output.ToArray();
    }

    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}

internal sealed record GaffPendingTransfer(Guid Id, string Origin, string Account, string Document,
    string Kind, string OriginalSha256, GaffTransferSlot[] Slots);

internal sealed class GaffTransferJournal(string directory)
{
    private string Metadata => Path.Combine(directory, "pending.json");
    private string Original => Path.Combine(directory, "original.sav");
    private string Patched => Path.Combine(directory, "patched.sav");
    public bool Exists => File.Exists(Metadata);

    public async Task<GaffPendingTransfer> LoadAsync()
    {
        await using var stream = File.OpenRead(Metadata);
        if (stream.Length > 16 * 1024) throw new InvalidDataException("The transfer record is too large.");
        return await JsonSerializer.DeserializeAsync(stream, GaffJson.Default.GaffPendingTransfer)
            ?? throw new InvalidDataException("The transfer record is missing.");
    }

    public async Task CreateAsync(GaffPendingTransfer pending, byte[] original)
    {
        if (Exists) throw new InvalidOperationException("Resume the pending save transfer first.");
        Directory.CreateDirectory(directory);
        if (File.Exists(Patched)) File.Delete(Patched);
        await SaveAsync(Original, original);
        await SaveAsync(Metadata, JsonSerializer.SerializeToUtf8Bytes(pending, GaffJson.Default.GaffPendingTransfer));
    }

    public async Task ResumeAsync(GaffApi api, string origin, string account,
        Func<string, Task<byte[]>> read, Func<string, byte[], Task> write)
    {
        var pending = await LoadAsync();
        if (pending.Origin != origin || pending.Account != account)
            throw new InvalidDataException("Sign in to the account and server that started this transfer.");
        await using var source = File.OpenRead(Original);
        var original = await GaffSave.ReadAsync(source);
        if (GaffSave.Hash(original) != pending.OriginalSha256)
            throw new InvalidDataException("The local recovery backup does not match the recorded original.");

        byte[] patched;
        var recovering = File.Exists(Patched);
        if (recovering)
        {
            // The same file may have been installed and confirmed before a response was interrupted.
            await using var staged = File.OpenRead(Patched);
            patched = await GaffSave.ReadAsync(staged);
        }
        else
        {
            try
            {
                await api.PrepareTransferAsync(pending.Id, pending.Kind, original, pending.Slots);
            }
            catch (HttpRequestException error) when (error.StatusCode is System.Net.HttpStatusCode.BadRequest
                or System.Net.HttpStatusCode.Conflict)
            {
                if ((await read(pending.Document)).AsSpan().SequenceEqual(original))
                    File.Delete(Metadata); // No patch was downloaded and the original is still installed.
                throw;
            }
            if (!(await api.DownloadTransferAsync(pending.Id, false)).AsSpan().SequenceEqual(original))
                throw new InvalidDataException("The server's original does not match the local backup.");
            patched = await api.DownloadTransferAsync(pending.Id, true);
            if (patched.Length != original.Length || patched.AsSpan().SequenceEqual(original))
                throw new InvalidDataException("Gaff returned an invalid save patch.");
            await SaveAsync(Patched, patched);
        }

        var installed = await read(pending.Document);
        if (!installed.AsSpan().SequenceEqual(patched))
        {
            if (!installed.AsSpan().SequenceEqual(original))
                throw new InvalidDataException("The live file changed. Keep your backup and restore the original before resuming.");
            if (recovering && (!(await api.DownloadTransferAsync(pending.Id, false)).AsSpan().SequenceEqual(original) ||
                !(await api.DownloadTransferAsync(pending.Id, true)).AsSpan().SequenceEqual(patched)))
                throw new InvalidDataException("The recovery files differ from the server's staged transfer.");
            await write(pending.Document, patched);
            installed = await read(pending.Document);
            if (!installed.AsSpan().SequenceEqual(patched))
                throw new InvalidDataException("The installed bytes did not verify. The transfer can still be recovered.");
        }
        await api.VerifyTransferAsync(pending.Id, installed);
        File.Delete(Metadata);
        File.Delete(Patched);
        // Keep the most recent exact original for manual device recovery.
    }

    public async Task ExportOriginalAsync(Stream output)
    {
        await using var source = File.OpenRead(Original);
        await source.CopyToAsync(output);
    }

    private static async Task SaveAsync(string path, byte[] bytes)
    {
        var temporary = path + ".partial";
        try
        {
            await using (var file = File.Create(temporary))
            {
                await file.WriteAsync(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
