using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace PKForge.Gaff;

public sealed class GaffApp : Application
{
    protected override Window CreateWindow(IActivationState? activationState) => new(new VaultPage());
}

internal sealed class VaultPage : ContentPage
{
    private const string OriginPreference = "gaff.origin";
    private static readonly Assembly AppAssembly = typeof(VaultPage).Assembly;
    private static readonly string? ConfiguredOrigin = AppAssembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(attribute => attribute.Key == "GaffOrigin").Value;
    private static readonly string[] StatNames = ["HP", "Attack", "Defense", "Speed", "Sp. Atk", "Sp. Def"];

    private readonly Entry server = new() { Placeholder = "https://gaff.example", Keyboard = Keyboard.Url };
    private readonly Entry username = new() { Placeholder = "Username", IsTextPredictionEnabled = false };
    private readonly Entry password = new() { Placeholder = "Password", IsPassword = true };
    private readonly Label status = new() { LineBreakMode = LineBreakMode.WordWrap };
    private readonly Label account = new() { FontAttributes = FontAttributes.Bold };
    private readonly Picker boxPicker = new() { Title = "Choose a vault box" };
    private readonly CollectionView list = new()
    {
        SelectionMode = SelectionMode.Single,
        ItemTemplate = new DataTemplate(() =>
        {
            var label = new Label { Padding = new Thickness(8, 12), FontSize = 17 };
            label.SetBinding(Label.TextProperty, Binding.Create(static (VaultRow row) => row.Title));
            return label;
        }),
        EmptyView = new Label { Text = "This box is empty.", Margin = new Thickness(8, 12) },
    };
    private readonly Grid layout = new()
    {
        RowDefinitions = [new(GridLength.Auto), new(GridLength.Auto), new(GridLength.Star), new(GridLength.Auto)],
        Padding = new Thickness(20),
        RowSpacing = 12,
    };
    private readonly VerticalStackLayout login;
    private readonly ScrollView loginScroll;
    private readonly Grid vault;
    private readonly ActivityIndicator loading = new() { IsVisible = false };
    private GaffApi? api;
    private Uri? activeOrigin;
    private GaffBox[] boxes = [];
    private bool busy;

    public VaultPage()
    {
        Title = "Pokémon Gaff";
        server.Text = Preferences.Default.Get(OriginPreference, ConfiguredOrigin ?? "");
        var signIn = new Button { Text = "Sign in" };
        signIn.Clicked += async (_, _) => await RunAsync(SignInAsync);
        password.Completed += async (_, _) => await RunAsync(SignInAsync);
        login = new VerticalStackLayout { Spacing = 8, Children = { server, username, password, signIn } };

        var refresh = new Button { Text = "Refresh" };
        refresh.Clicked += async (_, _) => await RunAsync(RefreshAsync);
        var signOut = new Button { Text = "Sign out" };
        signOut.Clicked += async (_, _) => await RunAsync(SignOutAsync);
        var openWeb = new Button { Text = "Open Gaff website" };
        openWeb.Clicked += async (_, _) => await RunAsync(OpenWebsiteAsync);
        var controls = new FlexLayout
        {
            Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, Children = { refresh, openWeb, signOut },
        };
        var boxHeader = new VerticalStackLayout { Spacing = 8, Children = { account, controls, boxPicker } };
        vault = new Grid
        {
            RowDefinitions = [new(GridLength.Auto), new(GridLength.Star)], RowSpacing = 8,
            IsVisible = false,
        };
        vault.Add(boxHeader);
        vault.Add(list, 0, 1);
        boxPicker.SelectedIndexChanged += (_, _) => ShowBox();
        list.SelectionChanged += async (_, selection) =>
        {
            list.SelectedItem = null;
            if (selection.CurrentSelection.FirstOrDefault() is VaultRow row)
                await RunAsync(() => InspectAsync(row.Pokemon));
        };

        var title = new Label { Text = "Pokémon Gaff", FontSize = 30, FontAttributes = FontAttributes.Bold };
        layout.Add(title);
        var statusLine = new Grid
        {
            ColumnDefinitions = [new(GridLength.Auto), new(GridLength.Star)], ColumnSpacing = 6,
        };
        statusLine.Add(loading);
        statusLine.Add(status, 1);
        layout.Add(statusLine, 0, 1);
        loginScroll = new ScrollView { Content = login };
        layout.Add(loginScroll, 0, 2);
        layout.Add(vault, 0, 2);
        layout.Add(new Label { Text = "Android preview based on the PKForge project", FontSize = 12 }, 0, 3);
        Content = layout;
    }

    private async Task RunAsync(Func<Task> operation)
    {
        if (busy) return;
        busy = true;
        loading.IsRunning = true;
        loading.IsVisible = true;
        login.IsEnabled = false;
        vault.IsEnabled = false;
        status.Text = "";
        try
        {
            await operation();
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
        {
            status.Text = api is null ? "Check your username and password." : "Session expired. Sign in again.";
            ResetSession();
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.TooManyRequests)
        {
            status.Text = "Too many requests. Try again in a minute.";
        }
        catch (HttpRequestException error)
        {
            status.Text = error.StatusCode is null
                ? "Could not connect securely to the Gaff server."
                : $"Gaff returned HTTP {(int)error.StatusCode}.";
        }
        catch (OperationCanceledException)
        {
            status.Text = "The connection timed out.";
        }
        catch (JsonException)
        {
            status.Text = "The server returned an unexpected response.";
        }
        catch (CryptographicException)
        {
            status.Text = "The configured Gaff CA certificate could not be read.";
        }
        finally
        {
            loading.IsRunning = false;
            loading.IsVisible = false;
            login.IsEnabled = true;
            vault.IsEnabled = true;
            busy = false;
        }
    }

    private async Task SignInAsync()
    {
        if (!GaffApi.TryOrigin(server.Text, out var origin) || origin is null)
        {
            status.Text = "Enter an HTTPS server address without a path.";
            return;
        }
        var name = username.Text?.Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(password.Text))
        {
            status.Text = "Enter your username and password.";
            return;
        }

        using var root = ReadRoot(origin);
        var connection = new GaffApi(origin, root);
        try
        {
            var secret = password.Text;
            password.Text = "";
            account.Text = await connection.SignInAsync(name, secret);
            // Fetch with the new cookie before showing any account data.
            boxes = await connection.GetBoxesAsync();
        }
        catch
        {
            connection.Dispose();
            throw;
        }
        api = connection;
        activeOrigin = origin;
        Preferences.Default.Set(OriginPreference, origin.GetLeftPart(UriPartial.Authority));
        username.Text = "";
        loginScroll.IsVisible = false;
        vault.IsVisible = true;
        BindBoxes();
    }

    private static X509Certificate2? ReadRoot(Uri origin)
    {
        if (!GaffApi.TryOrigin(ConfiguredOrigin, out var configured) || origin != configured)
            return null;
        using var stream = AppAssembly.GetManifestResourceStream("GaffCa.pem");
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return X509Certificate2.CreateFromPem(reader.ReadToEnd());
    }

    private async Task RefreshAsync()
    {
        if (api is null) return;
        Guid? selected = boxPicker.SelectedIndex >= 0 && boxPicker.SelectedIndex < boxes.Length
            ? boxes[boxPicker.SelectedIndex].Id : null;
        boxes = await api.GetBoxesAsync();
        BindBoxes(selected);
    }

    private void BindBoxes(Guid? selected = null)
    {
        boxPicker.SelectedIndex = -1;
        boxPicker.ItemsSource = boxes.Select(box => box.Name).ToArray();
        if (boxes.Length == 0) return;
        boxPicker.SelectedIndex = Math.Max(0, Array.FindIndex(boxes, box => box.Id == selected));
    }

    private void ShowBox()
    {
        int index = boxPicker.SelectedIndex;
        list.ItemsSource = index >= 0 && index < boxes.Length
            ? boxes[index].Slots.Select((pokemon, slot) => (pokemon, slot))
                .Where(entry => entry.pokemon is not null).Select(entry => new VaultRow(entry.slot + 1, entry.pokemon!)).ToArray()
            : null;
    }

    private async Task InspectAsync(GaffPokemon pokemon)
    {
        if (api is null) return;
        var summary = await api.GetSummaryAsync(pokemon.Id);
        if (summary is null)
        {
            await RefreshAsync();
            status.Text = "This Pokémon has left the vault.";
            return;
        }
        var lines = new List<string> { summary.Species, $"Level {pokemon.Level}" };
        if (pokemon.Shiny) lines.Add("Shiny");
        if (summary.Details is { } details)
        {
            foreach (var field in new[] { details.FormName, details.Origin, details.Nature, details.Ability })
                if (!string.IsNullOrWhiteSpace(field)) lines.Add(field);
            if (details.Types.Length > 0) lines.Add(string.Join(" / ", details.Types));
            if (details.Moves.Length > 0) lines.Add("Moves  " + string.Join(", ", details.Moves));
            lines.AddRange(StatNames.Zip(details.Stats, (name, value) => $"{name}  {value}"));
        }
        await DisplayAlertAsync(summary.Nickname is { Length: > 0 } nickname ? nickname : summary.Species,
            string.Join("\n", lines), "Close");
    }

    private async Task OpenWebsiteAsync()
    {
        if (activeOrigin is not null && !await Launcher.Default.TryOpenAsync(activeOrigin))
            status.Text = "Could not open the Gaff website.";
    }

    private async Task SignOutAsync()
    {
        if (api is null) return;
        try
        {
            await api.SignOutAsync();
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
        {
            // An expired session can already be discarded.
        }
        finally
        {
            ResetSession();
        }
    }

    private void ResetSession()
    {
        api?.Dispose();
        api = null;
        activeOrigin = null;
        boxes = [];
        boxPicker.ItemsSource = null;
        list.ItemsSource = null;
        account.Text = "";
        vault.IsVisible = false;
        loginScroll.IsVisible = true;
    }

    internal sealed record VaultRow(int Slot, GaffPokemon Pokemon)
    {
        private string Name => Pokemon.IsEgg ? "Egg" : string.IsNullOrWhiteSpace(Pokemon.Nickname)
            ? Pokemon.Name : Pokemon.Nickname;

        public string Title => $"{Slot}.  {Name}   Lv. {Pokemon.Level}" +
            (Pokemon.Shiny ? "  ✨" : "") + (Pokemon.Favorite ? "  ♥" : "");
    }
}
