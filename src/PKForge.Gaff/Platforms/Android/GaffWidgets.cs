using Android.App;
using Android.Appwidget;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Widget;
using System.Net;
using System.Text.Json;
using Application = Android.App.Application;

namespace PKForge.Gaff;

public abstract class GaffWidgetProvider : AppWidgetProvider
{
    private sealed record Kind(string Key, string Title, Type Type, int Layout);
    private sealed record Tile(int Id, Kind Kind, string Size);
    private sealed record FrameSet(string[] Pictures, int Interval);
    private sealed record Session(Uri Origin, GaffSessionTicket Ticket);

    private static readonly Kind[] Kinds =
    [
        new("partner", "Partner", typeof(GaffPartnerWidget), Resource.Layout.gaff_partner_widget),
        new("park", "Poképark", typeof(GaffParkWidget), Resource.Layout.gaff_park_widget),
        new("walker", "Pokéwalker", typeof(GaffWalkerWidget), Resource.Layout.gaff_walker_widget),
        new("egg", "Egg progress", typeof(GaffEggProgressWidget), Resource.Layout.gaff_egg_widget),
        new("livePark", "Living Poképark", typeof(GaffLivingParkWidget), Resource.Layout.gaff_live_park_widget),
    ];
    private static readonly HashSet<string> AnimationHosts =
    [
        "com.android.launcher3", "com.google.android.apps.nexuslauncher", "com.sec.android.app.launcher",
    ];
    private static readonly object Gate = new();
    private static readonly Dictionary<(string Kind, string Size), FrameSet> Pictures = new();
    private static Session? active;
    private static int generation;
    private static int updating;
    private static int refreshPending;

    internal static void SetSession(Uri? origin, GaffSessionTicket? ticket)
    {
        lock (Gate)
        {
            var next = origin is not null && ticket?.IsUsable == true ? new Session(origin, ticket) : null;
            if (next is not null && active == next) return;
            active = next;
            Pictures.Clear();
            generation++;
        }
        Refresh();
    }

    internal static void Refresh() => _ = RefreshAsync(Application.Context);

    public override void OnReceive(Context? context, Intent? intent)
    {
        base.OnReceive(context, intent);
        if (context is null || intent?.Action is not (AppWidgetManager.ActionAppwidgetUpdate or
            AppWidgetManager.ActionAppwidgetOptionsChanged)) return;
        var result = GoAsync();
        _ = CompleteAsync(context.ApplicationContext ?? context, result);
    }

    private static async Task CompleteAsync(Context context, PendingResult? result)
    {
        try { await RefreshAsync(context); }
        finally { result?.Finish(); }
    }

    private static async Task RefreshAsync(Context context)
    {
        try
        {
            var manager = AppWidgetManager.GetInstance(context)!;
            var tiles = FindTiles(context, manager);
            if (tiles.Length == 0) return;
            Session? session;
            int epoch;
            lock (Gate)
            {
                session = active;
                if (session?.Ticket.IsUsable == false) Pictures.Clear();
                epoch = generation;
            }
            var animate = CanAnimate(context);
            Paint(context, manager, tiles, animate, epoch);
            if (Interlocked.Exchange(ref updating, 1) != 0)
            {
                Volatile.Write(ref refreshPending, 1);
                return;
            }
            try
            {
                session ??= await VaultPage.ReadWidgetSessionAsync() is { } saved &&
                    GaffApi.TryOrigin(saved.Origin, out var uri) && uri is not null
                    ? new Session(uri, saved.Ticket) : null;
                if (session?.Ticket.IsUsable != true)
                {
                    lock (Gate) { if (generation == epoch) Pictures.Clear(); }
                    Paint(context, manager, tiles, animate, epoch);
                    return;
                }

                using var root = VaultPage.ReadRoot(session.Origin);
                using var api = new GaffApi(session.Origin, root);
                api.RestoreTicket(session.Ticket);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                foreach (var size in tiles.GroupBy(tile => tile.Size))
                {
                    string kinds = string.Join(",", size.Select(tile => tile.Kind.Key).Distinct(StringComparer.Ordinal));
                    try
                    {
                        using var response = await api.GetWidgetArtAsync(kinds, size.Key, animate, deadline.Token);
                        var art = response.RootElement.GetProperty("art");
                        JsonElement intervals = art.TryGetProperty("intervals", out var timing) ? timing : default;
                        lock (Gate)
                        {
                            if (generation != epoch) return;
                            foreach (var tile in size)
                            {
                                var key = (tile.Kind.Key, size.Key);
                                if (art.TryGetProperty(tile.Kind.Key, out var image))
                                    Pictures[key] = ParsePictures(image, intervals, tile.Kind.Key);
                                else
                                    Pictures.Remove(key);
                            }
                        }
                    }
                    catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        lock (Gate) { if (generation == epoch) Pictures.Clear(); }
                        break;
                    }
                    catch (Exception error) when (error is HttpRequestException or OperationCanceledException or
                        InvalidDataException or JsonException or InvalidOperationException or KeyNotFoundException)
                    { /* Keep the last rendering available during refresh. */ }
                }
                Paint(context, manager, tiles, animate, epoch);
            }
            finally
            {
                Volatile.Write(ref updating, 0);
                if (Interlocked.Exchange(ref refreshPending, 0) != 0) Refresh();
            }
        }
        catch (Exception error) when (error is Java.Lang.Exception or IOException or InvalidOperationException or JsonException or
            System.Security.Cryptography.CryptographicException) { /* Android may remove a tile while refreshing. */ }
    }

    private static Tile[] FindTiles(Context context, AppWidgetManager manager)
    {
        var tiles = new List<Tile>();
        foreach (var kind in Kinds)
        {
            using var component = new ComponentName(context, Java.Lang.Class.FromType(kind.Type));
            foreach (int id in manager.GetAppWidgetIds(component) ?? [])
            {
                using var options = manager.GetAppWidgetOptions(id);
                int width = options?.GetInt(AppWidgetManager.OptionAppwidgetMinWidth, 110) ?? 110;
                int height = options?.GetInt(AppWidgetManager.OptionAppwidgetMaxHeight, 110) ?? 110;
                tiles.Add(new(id, kind, width < 200 ? "small" : height >= 220 ? "large" : "wide"));
            }
        }
        return [.. tiles];
    }

    private static FrameSet ParsePictures(JsonElement image, JsonElement intervals, string key)
    {
        var pictures = image.ValueKind switch
        {
            JsonValueKind.String => [image.GetString()!],
            JsonValueKind.Array when image.GetArrayLength() <= 12 => image.EnumerateArray()
                .Where(frame => frame.ValueKind == JsonValueKind.String).Select(frame => frame.GetString()!).ToArray(),
            _ => Array.Empty<string>(),
        };
        int interval = intervals.ValueKind == JsonValueKind.Object && intervals.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int delay)
            ? Math.Clamp(delay, 150, 5000) : 450;
        return new(pictures, interval);
    }

    private static bool CanAnimate(Context context)
    {
        using var home = new Intent(Intent.ActionMain).AddCategory(Intent.CategoryHome);
        using var result = context.PackageManager?.ResolveActivity(home, PackageInfoFlags.MatchDefaultOnly);
        return result?.ActivityInfo?.PackageName is { } package && AnimationHosts.Contains(package) &&
            result.ActivityInfo.Name?.Contains("ResolverActivity", StringComparison.Ordinal) != true;
    }

    private static void Paint(Context context, AppWidgetManager manager, Tile[] tiles, bool animate, int epoch)
    {
        foreach (var tile in tiles)
        {
            FrameSet? set;
            lock (Gate)
            {
                if (generation != epoch) return;
                Pictures.TryGetValue((tile.Kind.Key, tile.Size), out set);
            }
            try { Publish(context, manager, tile, set, animate, epoch); }
            catch (Exception error) when (error is Java.Lang.Exception or OutOfMemoryException)
            {
                try { Publish(context, manager, tile, null, false, epoch); }
                catch (Java.Lang.Exception) { }
            }
        }
    }

    private static void Publish(Context context, AppWidgetManager manager, Tile tile, FrameSet? set, bool animate, int epoch)
    {
        var bitmaps = new List<Bitmap>();
        try
        {
            int budget = 1_500_000;
            if (set is { Pictures.Length: > 0 })
            {
                var source = animate ? set.Pictures :
                    [set.Pictures[(int)(Android.OS.SystemClock.ElapsedRealtime() / 30_000 % set.Pictures.Length)]];
                foreach (string frame in source)
                {
                    var bitmap = Decode(frame, budget);
                    if (bitmap is null) break;
                    bitmaps.Add(bitmap);
                    budget -= bitmap.AllocationByteCount;
                }
            }

            bool film = animate && bitmaps.Count > 1;
            using var views = new RemoteViews(context.PackageName,
                film ? Resource.Layout.gaff_widget_film : tile.Kind.Layout);
            int root = film ? Resource.Id.gaff_widget_film : Resource.Id.gaff_widget_art;
            if (film)
            {
                views.RemoveAllViews(root);
                foreach (var bitmap in bitmaps)
                {
                    using var frame = new RemoteViews(context.PackageName, Resource.Layout.gaff_widget_frame);
                    frame.SetImageViewBitmap(Resource.Id.gaff_widget_frame, bitmap);
                    views.AddView(root, frame);
                }
                views.SetInt(root, "setFlipInterval", set!.Interval);
            }
            else if (bitmaps.Count > 0) views.SetImageViewBitmap(root, bitmaps[0]);
            string credit = tile.Kind.Key == "livePark" ? " Artwork by PMDCollab contributors." : "";
            views.SetContentDescription(root, tile.Kind.Title + ". Open Pokémon Gaff." + credit);
            using var launch = new Intent(context, typeof(MainActivity)).AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
            launch.PutExtra(MainActivity.WidgetDestination, tile.Kind.Key);
            var flags = OperatingSystem.IsAndroidVersionAtLeast(23) ? PendingIntentFlags.Immutable : 0;
            using var click = PendingIntent.GetActivity(context, tile.Id, launch, flags | PendingIntentFlags.UpdateCurrent);
            views.SetOnClickPendingIntent(root, click);
            lock (Gate)
            {
                if (generation == epoch) manager.UpdateAppWidget(tile.Id, views);
            }
        }
        finally
        {
            foreach (var bitmap in bitmaps) bitmap.Dispose();
        }
    }

    private static Bitmap? Decode(string text, int budget)
    {
        if (text.Length is 0 or > 1_048_576 || budget < 4) return null;
        try
        {
            byte[] bytes = Convert.FromBase64String(text);
            using var options = new BitmapFactory.Options { InJustDecodeBounds = true };
            BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options);
            if (options.OutWidth is <= 0 or > 768 || options.OutHeight is <= 0 or > 768 ||
                4L * options.OutWidth * options.OutHeight > budget) return null;
            options.InJustDecodeBounds = false;
            var bitmap = BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, options);
            if (bitmap is not null && bitmap.AllocationByteCount > budget)
            {
                bitmap.Dispose();
                return null;
            }
            return bitmap;
        }
        catch (FormatException) { return null; }
    }
}

[BroadcastReceiver(Exported = false, Label = "Gaff Native Partner")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/gaff_partner_widget")]
public sealed class GaffPartnerWidget : GaffWidgetProvider;

[BroadcastReceiver(Exported = false, Label = "Gaff Native Poképark")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/gaff_park_widget")]
public sealed class GaffParkWidget : GaffWidgetProvider;

[BroadcastReceiver(Exported = false, Label = "Gaff Native Pokéwalker")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/gaff_walker_widget")]
public sealed class GaffWalkerWidget : GaffWidgetProvider;

[BroadcastReceiver(Exported = false, Label = "Gaff Native Egg progress")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/gaff_egg_widget")]
public sealed class GaffEggProgressWidget : GaffWidgetProvider;

[BroadcastReceiver(Exported = false, Label = "Gaff Native Living Poképark")]
[IntentFilter([AppWidgetManager.ActionAppwidgetUpdate])]
[MetaData("android.appwidget.provider", Resource = "@xml/gaff_live_park_widget")]
public sealed class GaffLivingParkWidget : GaffWidgetProvider;
