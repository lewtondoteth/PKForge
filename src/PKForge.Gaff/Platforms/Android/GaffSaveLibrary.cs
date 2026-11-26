using Android.Content;
using Android.Provider;
using AndroidUri = Android.Net.Uri;

namespace PKForge.Gaff;

internal static class GaffSaveLibrary
{
    private const int MaxDocuments = 1000;
    private const int MaxResults = 100;
    private const int MaxDepth = 5;
    private const string DirectoryMimeType = "vnd.android.document/directory";
    private const int SupportsWrite = 2;
    private static readonly string[] Columns = ["document_id", "_display_name", "mime_type", "_size", "flags"];

    internal sealed record SaveDocument(string Path, string Uri);
    private sealed record Folder(string Id, string Path, int Depth);

    public static SaveDocument[] Scan(ContentResolver resolver, AndroidUri tree)
    {
        try
        {
            if (DocumentsContract.GetTreeDocumentId(tree) is not { } root)
                throw new IOException("Choose a game folder.");
            var pending = new Queue<Folder>();
            pending.Enqueue(new(root, "", 0));
            var visited = new HashSet<string>(StringComparer.Ordinal) { root };
            var results = new List<SaveDocument>();
            int remaining = MaxDocuments;
            while (pending.TryDequeue(out var folder) && remaining > 0 && results.Count < MaxResults)
            {
                using var children = DocumentsContract.BuildChildDocumentsUriUsingTree(tree, folder.Id);
                if (children is null) continue;
                using var rows = resolver.Query(children, Columns, null, null, null);
                if (rows is null) continue;
                while (remaining > 0 && results.Count < MaxResults && rows.MoveToNext())
                {
                    remaining--;
                    var id = rows.GetString(0);
                    var name = rows.GetString(1);
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || !visited.Add(id)) continue;
                    var path = folder.Path + name;
                    if (rows.GetString(2) == DirectoryMimeType)
                    {
                        if (folder.Depth < MaxDepth) pending.Enqueue(new(id, path + "/", folder.Depth + 1));
                        continue;
                    }
                    if ((rows.GetInt(4) & SupportsWrite) == 0 ||
                        (!rows.IsNull(3) && (rows.GetLong(3) is <= 0 or > GaffSave.Maximum)) ||
                        !IsSaveName(name)) continue;
                    using var document = DocumentsContract.BuildDocumentUriUsingTree(tree, id);
                    if (document?.ToString() is { } location) results.Add(new(path, location));
                }
            }
            return results.OrderBy(entry => entry.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Java.Lang.IllegalArgumentException error)
        {
            throw new IOException("Choose a valid game folder.", error);
        }
        catch (Java.Lang.SecurityException error)
        {
            throw new IOException("Android revoked access to this folder. Choose it again.", error);
        }
    }

    private static bool IsSaveName(string name) => name.Equals("main", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("sav.dat", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(name).ToLowerInvariant() is ".sav" or ".srm";
}
