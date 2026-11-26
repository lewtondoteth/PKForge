using System.Text.Json;

namespace PKForge.Gaff;

internal sealed class ParkWatchPage : ContentPage
{
    private readonly Image view = new() { Aspect = Aspect.AspectFit };
    private readonly byte[][] frames;
    private readonly int interval;
    private IDispatcherTimer? playback;

    private ParkWatchPage(byte[][] frames, int interval)
    {
        this.frames = frames;
        this.interval = interval;
        var close = new Button { Text = "Close" };
        close.Clicked += async (_, _) => await Navigation.PopModalAsync();
        var layout = new Grid
        {
            Padding = new Thickness(14), RowSpacing = 8,
            RowDefinitions = [new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto)],
        };
        layout.Add(new Label { Text = "Living Poképark", FontSize = 24, FontAttributes = FontAttributes.Bold });
        layout.Add(view, 0, 1);
        layout.Add(new VerticalStackLayout
        {
            Children = { new Label { Text = "Artwork by PMDCollab contributors", FontSize = 12 }, close },
        }, 0, 2);
        Content = layout;
    }

    public static async Task<ParkWatchPage> LoadAsync(GaffApi api)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var art = await api.GetWidgetArtAsync("livePark", "large", true, deadline.Token);
        if (!art.RootElement.TryGetProperty("art", out var set) || !set.TryGetProperty("livePark", out var value))
            throw new InvalidDataException("Poképark artwork is temporarily unavailable.");
        var frames = value.ValueKind switch
        {
            JsonValueKind.String => [Convert.FromBase64String(value.GetString()!)],
            JsonValueKind.Array when value.GetArrayLength() is > 0 and <= 12
                => value.EnumerateArray().Select(frame => Convert.FromBase64String(frame.GetString()!)).ToArray(),
            _ => throw new InvalidDataException("Poképark artwork is temporarily unavailable."),
        };
        var delay = set.TryGetProperty("intervals", out var intervals) && intervals.TryGetProperty("livePark", out var frameTime)
            && frameTime.TryGetInt32(out int milliseconds) ? Math.Clamp(milliseconds, 150, 5000) : 450;
        return new(frames, delay);
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        Draw(0);
        if (frames.Length < 2 || playback is not null) return;
        var index = 0;
        playback = Dispatcher.CreateTimer();
        playback.Interval = TimeSpan.FromMilliseconds(interval);
        playback.Tick += (_, _) => { index = (index + 1) % frames.Length; Draw(index); };
        playback.Start();
    }

    protected override void OnDisappearing()
    {
        playback?.Stop();
        playback = null;
        base.OnDisappearing();
    }

    private void Draw(int index) => view.Source = ImageSource.FromStream(() => new MemoryStream(frames[index], writable: false));
}
