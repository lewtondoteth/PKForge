using Android.App;
using Android.Content;
using AndroidUri = Android.Net.Uri;
using Android.Content.PM;
using Android.Runtime;

namespace PKForge.Gaff;

[Application]
public sealed class MainApplication(nint handle, JniHandleOwnership ownership) : MauiApplication(handle, ownership)
{
    protected override MauiApp CreateMauiApp() =>
        MauiApp.CreateBuilder().UseMauiApp<GaffApp>().Build();
}

[Activity(Theme = "@style/Maui.MainTheme.NoActionBar", MainLauncher = true,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode |
        ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public sealed class MainActivity : MauiAppCompatActivity
{
    internal const string WidgetDestination = "gaff.widget.destination";

    protected override void OnCreate(Android.OS.Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        if (Window is { } window &&
            AndroidX.Core.View.WindowCompat.GetInsetsController(window, window.DecorView) is { } bars)
        {
            bars.AppearanceLightStatusBars = false;
            bars.AppearanceLightNavigationBars = false;
        }
    }

    internal string? TakeWidgetDestination()
    {
        var destination = Intent?.GetStringExtra(WidgetDestination);
        Intent?.RemoveExtra(WidgetDestination);
        return destination;
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        if (intent?.HasExtra(WidgetDestination) != true) return;
        Intent = intent;
        if (Microsoft.Maui.Controls.Application.Current?.Windows.FirstOrDefault()?.Page is VaultPage page)
            page.Dispatcher.Dispatch(() => _ = page.OpenWidgetAsync());
    }

    private const int DocumentRequest = 5751;
    private TaskCompletionSource<AndroidUri?>? pendingDocument;
    private bool createDocument;

    internal Task<AndroidUri?> PickDocumentAsync(bool create = false, bool folder = false)
    {
        GaffSaveAccess.Require();
        if (pendingDocument is not null) throw new InvalidOperationException("A document picker is already open.");
        var completion = new TaskCompletionSource<AndroidUri?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingDocument = completion;
        createDocument = create;
        using var request = new Intent(folder ? Intent.ActionOpenDocumentTree :
            create ? Intent.ActionCreateDocument : Intent.ActionOpenDocument);
        if (!folder)
        {
            request.AddCategory(Intent.CategoryOpenable);
            request.SetType(create ? "application/octet-stream" : "*/*");
        }
        request.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission |
            ActivityFlags.GrantPersistableUriPermission);
        if (create) request.PutExtra(Intent.ExtraTitle, "pokemon-gaff-original.sav");
        try { StartActivityForResult(request, DocumentRequest); }
        catch
        {
            pendingDocument = null;
            throw;
        }
        return completion.Task;
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode != DocumentRequest || pendingDocument is not { } completion) return;
        pendingDocument = null;
        if (!GaffSaveAccess.Enabled || resultCode != Result.Ok || data?.Data is not { } document)
        {
            completion.TrySetResult(null);
            return;
        }
        try
        {
            const ActivityFlags Access = ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission;
            if (!createDocument)
            {
                if ((data.Flags & Access) != Access)
                    throw new IOException("Choose a writable save. This provider only granted read access.");
                (ContentResolver ?? throw new IOException("Android storage is unavailable."))
                    .TakePersistableUriPermission(document, Access);
            }
            completion.TrySetResult(document);
        }
        catch (Java.Lang.SecurityException error)
        {
            completion.TrySetException(new IOException("The provider could not remember access for transfer recovery.", error));
        }
        catch (IOException error) { completion.TrySetException(error); }
    }
}
