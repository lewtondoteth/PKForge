using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Hardware;
using Android.OS;
using Android.Provider;
using Application = Android.App.Application;

namespace PKForge.Gaff;

[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeHealth)]
public sealed class GaffStepService : Service
{
    private const string ActivityPermission = "android.permission.ACTIVITY_RECOGNITION";
    private const string Channel = "gaff-walker-steps";
    private const int NotificationId = 32;
    private SensorManager? sensors;
    private StepListener? listener;
    private static GaffStepSample? latest;

    internal static Guid Device
    {
        get
        {
            const string key = "gaff.walker-device";
            if (Guid.TryParse(Preferences.Default.Get(key, ""), out var device)) return device;
            device = Guid.NewGuid();
            Preferences.Default.Set(key, device.ToString("D"));
            return device;
        }
    }

    internal static bool HasCounter()
    {
        var context = Application.Context;
        using var counter = (context.GetSystemService(Context.SensorService) as SensorManager)?.GetDefaultSensor(SensorType.StepCounter);
        return counter is not null;
    }

    private static bool Permitted => !OperatingSystem.IsAndroidVersionAtLeast(29) ||
        Application.Context.CheckSelfPermission(ActivityPermission) == Permission.Granted;

    internal static async Task<GaffSensorReading> SampleAsync(bool requestPermission = false)
    {
        if (!HasCounter()) throw new InvalidOperationException("This device has no step counter. Choose a stroll.");
        if (!Permitted && requestPermission && OperatingSystem.IsAndroidVersionAtLeast(29))
            await Permissions.RequestAsync<ActivityRecognitionPermission>();
        if (!Permitted) throw new InvalidOperationException("Allow physical activity access to sync your steps.");

        var context = Application.Context;
        var sample = Volatile.Read(ref latest);
        if (sample is null)
        {
            var manager = (context.GetSystemService(Context.SensorService) as SensorManager)!;
            using var counter = manager.GetDefaultSensor(SensorType.StepCounter)!;
            var signal = new TaskCompletionSource<GaffStepSample>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var once = new StepListener(reading => signal.TrySetResult(reading));
            if (!manager.RegisterListener(once, counter, SensorDelay.Normal))
                throw new InvalidOperationException("Android could not start the step counter.");
            try { sample = await signal.Task.WaitAsync(TimeSpan.FromSeconds(4)); }
            catch (TimeoutException) { throw new InvalidOperationException("No step reading yet. Try again or choose a stroll."); }
            finally { manager.UnregisterListener(once); }
        }
        int boot = Settings.Global.GetInt(context.ContentResolver, "boot_count", 0);
        return new(Device, boot, sample.Timestamp, sample.Count);
    }

    internal static bool Track(bool enabled)
    {
        var context = Application.Context;
        using var intent = new Intent(context, typeof(GaffStepService));
        if (!enabled)
        {
            context.StopService(intent);
            return true;
        }
        if (!Permitted || !HasCounter()) return false;
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(26)) context.StartForegroundService(intent);
            else context.StartService(intent);
            return true;
        }
        catch (Exception error) when (error is Java.Lang.IllegalStateException or Java.Lang.SecurityException)
        {
            return false;
        }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (!Permitted || !HasCounter())
        {
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        var notice = (NotificationManager)GetSystemService(NotificationService)!;
        using var launch = new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        launch.PutExtra(MainActivity.WidgetDestination, "walker");
        using var destination = PendingIntent.GetActivity(this, NotificationId, launch,
            OperatingSystem.IsAndroidVersionAtLeast(23) ? PendingIntentFlags.Immutable : 0);
        if (OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            using var channel = new NotificationChannel(Channel, "Pokéwalker steps", NotificationImportance.Low);
            notice.CreateNotificationChannel(channel);
        }
#pragma warning disable CS0618
        using var builder = OperatingSystem.IsAndroidVersionAtLeast(26)
            ? new Notification.Builder(this, Channel) : new Notification.Builder(this);
#pragma warning restore CS0618
        using var notification = builder.SetSmallIcon(Android.Resource.Drawable.IcMenuDirections)
            .SetContentTitle("Pokéwalker is counting steps")
            .SetContentText("Open Pokémon Gaff to sync the walk.")
            .SetContentIntent(destination).SetOngoing(true).Build();
        StartForeground(NotificationId, notification);
        if (listener is null)
        {
            sensors = (SensorManager)GetSystemService(SensorService)!;
            using var counter = sensors.GetDefaultSensor(SensorType.StepCounter)!;
            listener = new StepListener(reading => Volatile.Write(ref latest, reading));
            if (!sensors.RegisterListener(listener, counter, SensorDelay.Normal))
            {
                StopSelf();
                return StartCommandResult.NotSticky;
            }
        }
        return StartCommandResult.Sticky;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
        if (listener is not null)
        {
            sensors?.UnregisterListener(listener);
            listener.Dispose();
        }
        Volatile.Write(ref latest, null);
        base.OnDestroy();
    }

    private sealed record GaffStepSample(long Count, long Timestamp);

    private sealed class StepListener(Action<GaffStepSample> read) : Java.Lang.Object, ISensorEventListener
    {
        public void OnAccuracyChanged(Sensor? sensor, SensorStatus accuracy) { }

        public void OnSensorChanged(SensorEvent? sensor)
        {
            if (sensor?.Values is { Count: > 0 } values && float.IsFinite(values[0]) && values[0] >= 0)
                read(new((long)values[0], sensor.Timestamp / 1000));
        }
    }

    public sealed class ActivityRecognitionPermission : Permissions.BasePlatformPermission
    {
        public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
            [(ActivityPermission, true)];
    }
}
