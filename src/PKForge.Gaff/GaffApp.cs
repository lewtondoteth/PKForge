using System.ComponentModel;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace PKForge.Gaff;

public sealed class GaffApp : Application
{
    public GaffApp() => UserAppTheme = AppTheme.Dark;

    protected override Window CreateWindow(IActivationState? activationState) => new(new VaultPage());
}

internal static class GaffSaveAccess
{
    internal static bool Enabled => false;

    internal static void Require()
    {
        if (!Enabled) throw new IOException("Game save access is paused.");
    }
}

internal sealed class VaultPage : ContentPage
{
    private const string SessionKey = "gaff.session.v1";
    private const string SaveFolderPreference = "gaff.save-folder";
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
    private readonly Label heading = new() { Text = "Sign in", FontSize = 26, FontAttributes = FontAttributes.Bold,
        TextColor = Color.FromArgb("#D4FC58"), VerticalOptions = LayoutOptions.Center };
    private readonly Picker boxPicker = new() { Title = "Choose a Gaff box", TextColor = Colors.White };
    private readonly Label boxCapacity = new() { TextColor = Color.FromArgb("#B7C7DF") };
    private CancellationTokenSource? artworkRequest;
    private readonly CollectionView list = new()
    {
        SelectionMode = SelectionMode.Single,
        ItemsLayout = new GridItemsLayout(6, ItemsLayoutOrientation.Vertical) { HorizontalItemSpacing = 4, VerticalItemSpacing = 4 },
        ItemTemplate = new DataTemplate(() =>
        {
            var image = new Image { HeightRequest = 46, Aspect = Aspect.AspectFit };
            image.SetBinding(Image.SourceProperty, Binding.Create(static (VaultRow row) => row.Art));
            var label = new Label { FontSize = 11, TextColor = Colors.White,
                HorizontalTextAlignment = TextAlignment.Center, LineBreakMode = LineBreakMode.TailTruncation };
            label.SetBinding(Label.TextProperty, Binding.Create(static (VaultRow row) => row.Caption));
            var tile = new Border { Stroke = Color.FromArgb("#394D72"), StrokeThickness = 1,
                Padding = new Thickness(2), MinimumHeightRequest = 72,
                Content = new VerticalStackLayout { Spacing = 2, Children = { image, label } } };
            tile.SetBinding(BackgroundColorProperty, Binding.Create(static (VaultRow row) => row.Background));
            tile.SetBinding(SemanticProperties.DescriptionProperty, Binding.Create(static (VaultRow row) => row.Title));
            return tile;
        }),
        EmptyView = new Label { Text = "No boxes available.", Margin = new Thickness(8, 12), TextColor = Colors.White },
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
    private readonly GaffTransferJournal transfers = new(Path.Combine(FileSystem.AppDataDirectory, "gaff-transfer"));
    private readonly Button transfer = new() { Text = "Transfer save" };
    private readonly Button backup = new() { Text = "Export pending backup" };
    private readonly ActivityIndicator loading = new() { IsVisible = false };
    private readonly GaffSessionCache cache = new(Path.Combine(FileSystem.AppDataDirectory, "gaff-vault.cache"));
    private GaffSavedSession? savedSession;
    private bool offline;
    private GaffApi? api;
    private Uri? activeOrigin;
    private GaffBox[] boxes = [];
    private GaffParkState? parkSnapshot;
    private GaffWalkerState? walkerSnapshot;
    private bool busy;
    private bool rememberSession;

    public VaultPage()
    {
        Title = "Pokémon Gaff";
        BackgroundColor = Color.FromArgb("#0B1122");
        account.TextColor = Colors.White;
        status.TextColor = Color.FromArgb("#B7C7DF");
        foreach (var entry in new[] { server, username, password })
        {
            entry.TextColor = Colors.White;
            entry.PlaceholderColor = Color.FromArgb("#B7C7DF");
            entry.BackgroundColor = Color.FromArgb("#223353");
        }
        server.Text = Preferences.Default.Get(OriginPreference, ConfiguredOrigin ?? "");
        var signIn = new Button { Text = "Sign in" };
        signIn.Clicked += async (_, _) => { await RunAsync(SignInAsync); await OpenWidgetAsync(); };
        password.Completed += async (_, _) => { await RunAsync(SignInAsync); await OpenWidgetAsync(); };
        var remembered = new Switch();
        remembered.Toggled += (_, args) => rememberSession = args.Value;
        var persistence = new HorizontalStackLayout
        {
            Spacing = 8, Children = { remembered, new Label { Text = "Keep me signed in on this device", TextColor = Colors.White,
                VerticalOptions = LayoutOptions.Center } },
        };
        login = new VerticalStackLayout { Spacing = 8, Children = { server, username, password, persistence, signIn } };

        var refresh = new Button { Text = "Refresh" };
        refresh.Clicked += async (_, _) => await RunAsync(RefreshAsync);
        var signOut = new Button { Text = "Sign out" };
        signOut.Clicked += async (_, _) => await RunAsync(SignOutAsync);
        transfer.Clicked += async (_, _) => await RunAsync(TransferAsync);
        backup.Clicked += async (_, _) => await RunAsync(ExportBackupAsync);
        transfer.IsVisible = GaffSaveAccess.Enabled;
        backup.IsVisible = GaffSaveAccess.Enabled;
        var openWeb = new Button { Text = "Open Gaff website" };
        openWeb.Clicked += async (_, _) => await RunAsync(() => OpenWebsiteAsync());
        var park = new Button { Text = "Poképark" };
        park.Clicked += async (_, _) => await RunAsync(ParkAsync);
        var walker = new Button { Text = "Pokéwalker" };
        walker.Clicked += async (_, _) => await RunAsync(WalkerAsync);
        var controls = new FlexLayout
        {
            Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, Children = { refresh, transfer, park, walker, backup, openWeb, signOut },
        };
        foreach (var button in new[] { signIn, refresh, signOut, park, walker, openWeb, transfer, backup })
        {
            button.BackgroundColor = Color.FromArgb("#223353");
            button.TextColor = Colors.White;
            button.Margin = new Thickness(0, 0, 4, 4);
        }
        signIn.BackgroundColor = Color.FromArgb("#D4FC58");
        signIn.TextColor = Color.FromArgb("#101523");
        var boxHeader = new VerticalStackLayout { Spacing = 8, Children = { account, controls, boxPicker, boxCapacity } };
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
            if (selection.CurrentSelection.FirstOrDefault() is VaultRow { Pokemon: { } pokemon })
                await RunAsync(() => InspectAsync(pokemon));
        };

        var brand = new Image { Source = "gaff_logo.webp", WidthRequest = 74, HeightRequest = 66, Aspect = Aspect.AspectFit };
        layout.Add(new HorizontalStackLayout { Spacing = 12, Children = { brand, heading } });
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
        layout.Add(new Label { Text = "PKForge Android preview", FontSize = 12, TextColor = Color.FromArgb("#B7C7DF") }, 0, 3);
        Content = layout;
        Loaded += RestoreOnLoad;
    }

    private async void RestoreOnLoad(object? sender, EventArgs args)
    {
        Loaded -= RestoreOnLoad;
        await RunAsync(RestoreSessionAsync);
        await OpenWidgetAsync();
    }

    internal async Task OpenWidgetAsync()
    {
        if (api is null || busy || Platform.CurrentActivity is not MainActivity activity) return;
        var destination = activity.TakeWidgetDestination();
        switch (destination)
        {
            case "park" or "livePark":
                await RunAsync(ParkAsync);
                break;
            case "walker":
                await RunAsync(WalkerAsync);
                break;
            case "egg":
                status.Text = "Select an Egg in your Vault to assign it to the widget.";
                break;
            case "partner":
                status.Text = "Select a Pokémon in your Vault to manage your home-screen partner.";
                break;
        }
    }

    internal static async Task<GaffSavedSession?> ReadWidgetSessionAsync()
    {
        var configured = Preferences.Default.Get(OriginPreference, ConfiguredOrigin ?? "");
        if (!GaffApi.TryOrigin(configured, out var origin) || origin is null) return null;
        var stored = await SecureStorage.Default.GetAsync(SessionKey);
        if (stored is null) return null;
        var session = JsonSerializer.Deserialize(stored, GaffJson.Default.GaffSavedSession);
        return session?.Matches(origin) == true ? session : null;
    }

    private async Task RestoreSessionAsync()
    {
        if (!GaffApi.TryOrigin(server.Text, out var origin) || origin is null) return;
        GaffSavedSession? session;
        try
        {
            var stored = await SecureStorage.Default.GetAsync(SessionKey);
            if (stored is null) return;
            session = JsonSerializer.Deserialize(stored, GaffJson.Default.GaffSavedSession);
            if (session?.Matches(origin) != true)
            {
                ClearSavedSession();
                return;
            }
        }
        catch (Exception error) when (error is JsonException or CryptographicException or Java.Lang.Exception)
        {
            ClearSavedSession();
            return;
        }
        using var root = ReadRoot(origin);
        var connection = new GaffApi(origin, root);
        try
        {
            connection.RestoreTicket(session.Ticket);
        }
        catch
        {
            connection.Dispose();
            ClearSavedSession();
            throw;
        }
        savedSession = session;
        var snapshot = await cache.ReadAsync(session);
        parkSnapshot = snapshot?.Park;
        walkerSnapshot = snapshot?.Walker;
        ShowSession(connection, origin, session.Account);
        await RefreshAsync();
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
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
        {
            status.Text = "Gaff changed on another device. Reopen this screen and try again.";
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
        catch (IOException error)
        {
            status.Text = error.Message;
        }
        catch (InvalidOperationException error)
        {
            status.Text = error.Message;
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
            account.Text = await connection.SignInAsync(name, secret, rememberSession);
            // Fetch with the new cookie before showing any account data.
            boxes = await connection.GetBoxesAsync();
        }
        catch
        {
            connection.Dispose();
            throw;
        }
        ClearSavedSession();
        if (rememberSession && connection.GetTicket() is { IsUsable: true } ticket)
            savedSession = new(origin.GetLeftPart(UriPartial.Authority), account.Text, ticket, RandomNumberGenerator.GetBytes(32));
        ShowSession(connection, origin, account.Text);
        await SaveSnapshotAsync();
    }

    private void ShowSession(GaffApi connection, Uri origin, string accountName)
    {
        api = connection;
        activeOrigin = origin;
        account.Text = accountName;
        Preferences.Default.Set(OriginPreference, origin.GetLeftPart(UriPartial.Authority));
        GaffWidgetProvider.SetSession(origin, connection.GetTicket());
        username.Text = "";
        loginScroll.IsVisible = false;
        heading.Text = "The Gaff";
        vault.IsVisible = true;
        BindBoxes();
    }

    internal static X509Certificate2? ReadRoot(Uri origin)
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
        try
        {
            if (await api.GetAccountAsync() != account.Text)
            {
                ResetSession();
                status.Text = "The server returned a different account. Sign in again.";
                return;
            }
            boxes = await api.GetBoxesAsync();
            offline = false;
            await SaveSnapshotAsync();
        }
        catch (Exception error) when (savedSession is not null &&
            (error is HttpRequestException { StatusCode: null } or OperationCanceledException))
        {
            var snapshot = await cache.ReadAsync(savedSession);
            boxes = snapshot?.Boxes ?? [];
            parkSnapshot = snapshot?.Park;
            walkerSnapshot = snapshot?.Walker;
            offline = true;
            status.Text = snapshot is null ? "Offline. Connect to load your Vault." : "Offline · last synced Vault";
        }
        BindBoxes(selected);
    }

    private async Task SaveSnapshotAsync()
    {
        if (savedSession is null || api?.GetTicket() is not { IsUsable: true } ticket) return;
        savedSession = savedSession with { Ticket = ticket };
        GaffWidgetProvider.SetSession(activeOrigin, ticket);
        try
        {
            await SecureStorage.Default.SetAsync(SessionKey,
                JsonSerializer.Serialize(savedSession, GaffJson.Default.GaffSavedSession));
            await cache.WriteAsync(savedSession, new(boxes, parkSnapshot, walkerSnapshot));
        }
        catch (Exception error) when (error is IOException or CryptographicException or Java.Lang.Exception)
        {
            ClearSavedSession();
            status.Text = "Vault loaded. Android could not save this session for offline viewing.";
        }
    }

    private void ClearSavedSession()
    {
        savedSession = null;
        try { SecureStorage.Default.Remove(SessionKey); }
        catch (Exception error) when (error is CryptographicException or Java.Lang.Exception) { }
        try { cache.Delete(); }
        catch (IOException) { }
    }

    private bool RequireOnline()
    {
        if (!offline) return true;
        status.Text = "Offline · refresh the Vault before continuing.";
        return false;
    }

    private void BindBoxes(Guid? selected = null)
    {
        boxPicker.SelectedIndex = -1;
        boxPicker.ItemsSource = boxes.Select(box => $"{box.Name} · {box.Slots.Count(slot => slot is not null)}/{box.Slots.Length}").ToArray();
        if (boxes.Length == 0) { ShowBox(); return; }
        boxPicker.SelectedIndex = Math.Max(0, Array.FindIndex(boxes, box => box.Id == selected));
    }

    private void ShowBox()
    {
        artworkRequest?.Cancel();
        artworkRequest = null;
        int index = boxPicker.SelectedIndex;
        var box = index >= 0 && index < boxes.Length ? boxes[index] : null;
        boxCapacity.Text = box is null ? "No box selected" : offline ? "Offline · last synced box" :
            box.Slots.All(slot => slot is null) ? "Empty box" : "";
        boxCapacity.IsVisible = boxCapacity.Text.Length > 0;
        var rows = box?.Slots.Select((pokemon, slot) => new VaultRow(slot + 1, pokemon)).ToArray() ?? [];
        list.ItemsSource = rows;
        if (!offline && api is { } connection && rows.Length > 0)
        {
            artworkRequest = new CancellationTokenSource();
            _ = LoadArtworkAsync(connection, rows, artworkRequest);
        }
    }

    private async Task LoadArtworkAsync(GaffApi connection, VaultRow[] rows, CancellationTokenSource request)
    {
        try
        {
            await Parallel.ForEachAsync(rows.Where(row => row.Pokemon is not null),
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = request.Token },
                async (row, cancel) =>
                {
                    try
                    {
                        var bytes = await connection.GetPokemonArtAsync(row.Pokemon!, cancel);
                        if (bytes is null) return;
                        await MainThread.InvokeOnMainThreadAsync(() =>
                        {
                            if (artworkRequest == request && api == connection && !offline)
                                row.SetArt(bytes);
                        });
                    }
                    catch (Exception error) when (error is HttpRequestException or IOException or ObjectDisposedException) { }
                });
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (artworkRequest == request) artworkRequest = null;
            request.Dispose();
        }
    }

    private async Task InspectAsync(GaffPokemon pokemon)
    {
        if (api is null) return;
        if (offline)
        {
            status.Text = "Offline · last synced Vault";
            await DisplayAlertAsync(pokemon.IsEgg ? "Egg" : pokemon.Nickname ?? pokemon.Name,
                pokemon.IsEgg ? "Last synced Egg" : $"Level {pokemon.Level}" + (pokemon.Shiny ? " · Shiny" : ""), "Close");
            return;
        }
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
        var title = summary.Nickname is { Length: > 0 } nickname ? nickname : summary.Species;
        if (pokemon.IsEgg)
        {
            if (await DisplayAlertAsync(title, string.Join("\n", lines), "Use Egg widget", "Close"))
            {
                await api.SetEggWidgetAsync(pokemon.Id);
                GaffWidgetProvider.Refresh();
                status.Text = "Egg widget updated.";
            }
            return;
        }
        if (!await DisplayAlertAsync(title, string.Join("\n", lines), "Companion actions", "Close")) return;
        switch (await DisplayActionSheetAsync(title, "Cancel", null,
                     "Set as partner", "Invite to Poképark", "Start a walk"))
        {
            case "Set as partner":
                await api.SetPartnerAsync(pokemon.Id);
                GaffWidgetProvider.Refresh();
                status.Text = title + " is your Gaff partner.";
                break;
            case "Invite to Poképark":
                status.Text = await api.InviteToParkAsync(pokemon.Id)
                    ? title + " joined Poképark." : title + " is already a resident.";
                GaffWidgetProvider.Refresh();
                break;
            case "Start a walk":
                var walker = await api.GetWalkerAsync();
                if (walker.Walk is { } active)
                {
                    status.Text = $"{active.Name} is already walking ({active.Steps} steps).";
                    break;
                }
                var course = await ChooseAsync("Pokéwalker course", walker.Courses.Where(course => course.Unlocked)
                    .Select(course => new Choice(course.Index, course.Name)).ToArray());
                if (course is { } courseId)
                {
                    var mode = GaffStepService.HasCounter()
                        ? await DisplayActionSheetAsync("Count steps", "Cancel", null, "Use phone steps", "Start a stroll")
                        : "Start a stroll";
                    if (mode is not ("Use phone steps" or "Start a stroll")) return;
                    var sample = mode == "Use phone steps" ? await GaffStepService.SampleAsync(requestPermission: true) : null;
                    await api.StartWalkAsync(walker.Revision, pokemon.Id, courseId, sample);
                    GaffWidgetProvider.Refresh();
                    status.Text = sample is null ? title + " started a stroll." : GaffStepService.Track(true)
                        ? title + " started a walk." : "Walk started. Reopen Pokéwalker to resume background step tracking.";
                }
                break;
        }
    }

    private async Task ParkAsync()
    {
        if (api is null) return;
        if (offline)
        {
            if (parkSnapshot is null)
                status.Text = "Offline · no synced Poképark snapshot.";
            else
                await ShowParkJournalAsync(parkSnapshot, offline: true);
            return;
        }
        var park = await api.GetParkAsync();
        parkSnapshot = park;
        await SaveSnapshotAsync();
        var view = await DisplayActionSheetAsync(park.Phase is null ? "Poképark" : "Poképark · " + park.Phase,
            "Close", null, "Watch Poképark", "Care for a resident", "Journal and bonds", "Open full Poképark");
        if (view == "Open full Poképark")
        {
            await OpenWebsiteAsync("pokepark");
            return;
        }
        if (view == "Journal and bonds")
        {
            await ShowParkJournalAsync(park);
            return;
        }
        if (view == "Watch Poképark")
        {
            await Navigation.PushModalAsync(await ParkWatchPage.LoadAsync(api));
            return;
        }
        if (view != "Care for a resident") return;
        var residents = park.Actors.Where(actor => actor.Member && Guid.TryParse(actor.Id, out _)).ToArray();
        if (residents.Length == 0)
        {
            status.Text = "Invite a Pokémon from its Vault companion actions to start Poképark.";
            return;
        }

        var selected = await ChooseAsync("Residents",
            residents.Select((actor, index) => new Choice(index, $"{index + 1}. {actor.Name}")).ToArray());
        if (selected is not int index) return;
        var resident = residents[index];
        var action = await DisplayActionSheetAsync(
            $"{resident.Name} · {resident.Hearts} hearts · {resident.Personality} · {resident.Mood}", "Close", null,
            "Pet", "Talk", "Feed a berry", "Let rest", "Brush", "Race", "Remove from Poképark");
        if (action == "Remove from Poképark")
        {
            if (await DisplayAlertAsync("Remove " + resident.Name + "?", "Their care and bonds stay with their Vault record.",
                    "Remove", "Cancel"))
                await RecordParkAsync(await api.SetParkRosterAsync(park.Revision,
                    park.Residents.Where(id => id != Guid.Parse(resident.Id)).ToArray()), "Poképark roster updated.");
            return;
        }
        if (action is "Brush" or "Race")
        {
            await PlayParkGameAsync(api, park, resident, action);
            return;
        }
        var operation = action switch
        {
            "Pet" => "pet",
            "Talk" => "talk",
            "Feed a berry" => "feed",
            "Let rest" => "rest",
            _ => null,
        };
        if (operation is null) return;
        int? berry = null;
        if (operation == "feed")
        {
            berry = await ChooseAsync("Choose a berry", park.Berries
                .Select((name, index) => new Choice(index, name)).ToArray());
            if (berry is null) return;
        }
        await RecordParkAsync(await api.CareAsync(park.Revision, Guid.Parse(resident.Id), operation, berry),
            resident.Name + " is " + resident.Activity + ".");
    }

    private async Task ShowParkJournalAsync(GaffParkState park, bool offline = false)
    {
        var residents = park.Actors.Where(actor => actor.Member).ToDictionary(actor => actor.Id);
        var lines = new List<string> { park.Phase ?? "Poképark" };
        lines.AddRange(residents.Values.Select(actor => $"{actor.Name} · {actor.Hearts} hearts · {actor.Mood}"));
        foreach (var bond in park.Relationships ?? [])
            if (residents.TryGetValue(bond.FirstId, out var first) && residents.TryGetValue(bond.SecondId, out var second))
                lines.Add($"{first.Name} and {second.Name} · Friendship {bond.Friendship} · Rivalry {bond.Rivalry}");
        lines.AddRange((park.Journal ?? []).Reverse().Select(entry => entry.Text));
        await DisplayAlertAsync(offline ? "Poképark journal · last sync" : "Poképark journal", string.Join("\n", lines), "Close");
    }

    private async Task PlayParkGameAsync(GaffApi connection, GaffParkState park, GaffParkActor resident, string kind)
    {
        var pokemonId = Guid.Parse(resident.Id);
        if (park.Game is null or { Stage: "Over" })
            park = await connection.CareAsync(park.Revision, pokemonId, "start-game", game: kind);
        while (park.Game is { Stage: not "Over" } game && game.Kind == kind && game.HostId == resident.Id)
        {
            var title = kind == "Brush" ? "Brush " + resident.Name : resident.Name + "'s race";
            var prompt = kind == "Brush" ? $"Progress {game.Progress:P0}" :
                game.Stage == "Playing" ? "Cheer to give your racer a short boost." : "The racers are getting ready.";
            var command = kind == "Brush" ? "Brush" : game.Stage == "Playing" ? "Cheer" : "Check race";
            if (!await DisplayAlertAsync(title, prompt, command, "Leave game"))
            {
                park = await connection.CareAsync(park.Revision, pokemonId, "end-game");
                break;
            }
            park = command switch
            {
                "Brush" => await connection.CareAsync(park.Revision, pokemonId, "brush", stroke: 40),
                "Cheer" => await connection.CareAsync(park.Revision, pokemonId, "cheer"),
                _ => await connection.GetParkAsync(),
            };
        }
        await RecordParkAsync(park, park.Game?.Result ?? "Poképark updated.");
    }

    private async Task RecordParkAsync(GaffParkState result, string fallback)
    {
        parkSnapshot = result;
        await SaveSnapshotAsync();
        GaffWidgetProvider.Refresh();
        status.Text = result.Message ?? fallback;
    }

    private async Task WalkerAsync()
    {
        if (api is null) return;
        if (offline)
        {
            if (walkerSnapshot is null)
                status.Text = "Offline · no synced Pokéwalker snapshot.";
            else
                await DisplayAlertAsync("Pokéwalker · last sync", $"{walkerSnapshot.Watts:N0} W" + "\n" +
                    string.Join("\n", walkerSnapshot.History.Select(home => $"{home.Name} · {home.Steps:N0} steps")), "Close");
            return;
        }
        var walker = await api.GetWalkerAsync();
        walkerSnapshot = walker;
        await SaveSnapshotAsync();
        var title = $"Pokéwalker · {walker.Watts:N0} W";
        if (walker.Walk is not { } walk)
        {
            GaffStepService.Track(false);
            var last = walker.History.FirstOrDefault();
            status.Text = last is null ? "Choose a Vault Pokémon to start a stroll." :
                $"{last.Name} came home after {last.Steps:N0} steps.";
            return;
        }
        var ownWalk = walk.Device == GaffStepService.Device;
        if (ownWalk) GaffStepService.Track(true);
        else GaffStepService.Track(false);
        title += $" · {walk.Name} · {walk.Steps:N0} steps";
        var choices = new List<string>();
        if (walk.Device is null || ownWalk) choices.Add("Come home");
        if (ownWalk)
        {
            choices.Add("Sync phone steps");
            choices.Add("Switch to stroll");
        }
        if (walker.Radar is not null) choices.Add("Search bushes");
        else if (walker.Dowsing is not null) choices.Add("Search patches");
        else
        {
            if (walker.Watts >= walker.RadarCost) choices.Add("Poké Radar");
            if (walker.Watts >= walker.DowsingCost) choices.Add("Dowsing");
        }
        if (choices.Count == 0)
        {
            status.Text = "Open Pokéwalker on the Android installation that started this walk to sync phone steps.";
            return;
        }
        var selected = await DisplayActionSheetAsync(title, "Close", null, choices.ToArray());
        int? choice = null;
        var action = selected switch
        {
            "Come home" => "return",
            "Sync phone steps" => "steps",
            "Switch to stroll" => "stroll",
            "Poké Radar" => "radar",
            "Dowsing" => "dowsing",
            "Search bushes" => "search",
            "Search patches" => "dig",
            _ => null,
        };
        if (action is null) return;
        if (walker.Radar is { } radar && action == "search")
            choice = await ChooseAsync("Pick a bush", Enumerable.Range(0, walker.Bushes)
                .Select(i => new Choice(i, $"Bush {i + 1}" + (i == radar.Bush ? $" · Rustling ({radar.Marks})" : ""))).ToArray());
        if (walker.Dowsing is { } dowsing && action == "dig")
            choice = await ChooseAsync($"Choose a patch · {dowsing.TriesLeft} tries left", Enumerable.Range(0, walker.Patches)
                .Select(i => new Choice(i, $"Patch {i + 1}")).ToArray());
        if (action is "dig" or "search" && choice is null) return;
        GaffSensorReading? reading = null;
        if (ownWalk && action is ("steps" or "return" or "stroll"))
        {
            try { reading = await GaffStepService.SampleAsync(requestPermission: true); }
            catch (InvalidOperationException error) when (action is "return" or "stroll")
            {
                if (!await DisplayAlertAsync("Use last synced steps?", error.Message, "Continue", "Cancel")) return;
            }
        }
        var result = await api.WalkerActionAsync(walker.Revision, action, choice, reading);
        if (result.Walk?.Device != GaffStepService.Device) GaffStepService.Track(false);
        walkerSnapshot = result;
        await SaveSnapshotAsync();
        GaffWidgetProvider.Refresh();
        status.Text = result.Message ?? "Pokéwalker updated.";
    }

    private async Task TransferAsync()
    {
        GaffSaveAccess.Require();
        if (api is null || activeOrigin is null || !RequireOnline()) return;
        var origin = activeOrigin.GetLeftPart(UriPartial.Authority);
        if (transfers.Exists)
        {
            if (!await DisplayAlertAsync("Pending transfer", "Resume the saved transfer. Close the game or emulator first.",
                    "Resume", "Cancel")) return;
            await transfers.ResumeAsync(api, origin, account.Text, ReadDocumentAsync, WriteDocumentAsync);
            await RefreshAsync();
            GaffWidgetProvider.Refresh();
            status.Text = "Transfer verified.";
            return;
        }
        var document = await ChooseSaveAsync();
        if (document is null) return;
        var location = document.ToString() ?? throw new IOException("The save location is invalid.");
        var bytes = await ReadDocumentAsync(location);
        var game = await api.InspectSaveAsync(bytes);

        var direction = await DisplayActionSheetAsync(game.Game + " · " + game.Trainer, "Cancel", null,
            "Deposit to Vault", "Withdraw into save");
        if (direction is not ("Deposit to Vault" or "Withdraw into save")) return;
        var deposit = direction == "Deposit to Vault";
        var boxIndex = boxPicker.SelectedIndex;
        if (boxIndex < 0 || boxIndex >= boxes.Length) throw new InvalidDataException("Choose a Vault box first.");
        var box = boxes[boxIndex];
        var gameBox = await ChooseAsync("Game PC box", game.Boxes.Select((entry, index) => new Choice(index,
            $"{index + 1}. {entry.Name}")).ToArray());
        if (gameBox is null) return;

        var gameSlots = game.Boxes[gameBox.Value].Slots.Select((mon, index) => (mon, index))
            .Where(entry => deposit ? entry.mon is not null : entry.mon is null)
            .Select(entry => new Choice(entry.index, $"{entry.index + 1}. " + (entry.mon?.Nickname is { Length: > 0 } name ? name :
                entry.mon?.Species ?? "Empty slot"))).ToList();
        var vaultSlots = box.Slots.Select((mon, index) => (mon, index))
            .Where(entry => deposit ? entry.mon is null : entry.mon is not null)
            .Select(entry => new Choice(entry.index, $"{entry.index + 1}. " + (entry.mon?.Nickname is { Length: > 0 } name ? name :
                entry.mon?.Name ?? "Empty slot"))).ToList();
        if (gameSlots.Count == 0 || vaultSlots.Count == 0)
        {
            status.Text = "One of the boxes has no eligible slots.";
            return;
        }
        var slots = new List<GaffTransferSlot>();
        do
        {
            var gameSlot = await ChooseAsync(deposit ? "Pokémon to deposit" : "Empty game slot",
                !deposit && game.Generation <= 2 ? [gameSlots[0]] : [.. gameSlots]);
            if (gameSlot is null) break;
            var destination = await ChooseAsync(deposit ? "Empty Vault slot" : "Pokémon to withdraw", [.. vaultSlots]);
            if (destination is null) break;
            slots.Add(new(box.Id, destination.Value + 1, box.Revision, gameBox.Value, gameSlot.Value));
            gameSlots.RemoveAll(slot => slot.Index == gameSlot.Value);
            vaultSlots.RemoveAll(slot => slot.Index == destination.Value);
        } while (gameSlots.Count != 0 && vaultSlots.Count != 0 &&
            await DisplayAlertAsync("Transfer batch", $"{slots.Count} staged.", "Add another", "Review"));
        if (slots.Count == 0 || !await DisplayAlertAsync($"Apply {slots.Count} change(s)?",
                "Close the game or emulator. Gaff keeps the original, checks the live file, and verifies the write before changing the Vault.",
                "Apply", "Cancel")) return;
        await transfers.CreateAsync(new(Guid.NewGuid(), origin, account.Text, location,
            deposit ? "deposit" : "withdraw", game.Sha256, [.. slots]), bytes);
        await transfers.ResumeAsync(api, origin, account.Text, ReadDocumentAsync, WriteDocumentAsync);
        await RefreshAsync();
        GaffWidgetProvider.Refresh();
        status.Text = "Transfer verified.";
    }

    private async Task<Android.Net.Uri?> ChooseSaveAsync()
    {
        GaffSaveAccess.Require();
        var activity = Platform.CurrentActivity as MainActivity ?? throw new IOException("Android storage is unavailable.");
        using var folder = Android.Net.Uri.Parse(Preferences.Default.Get(SaveFolderPreference, ""));
        var options = folder?.Scheme == "content"
            ? new[] { "Browse remembered folder", "Choose a different folder", "Choose one file" }
            : new[] { "Choose a game folder", "Choose one file" };
        var source = await DisplayActionSheetAsync("Game saves", "Cancel", null, options);
        if (source == "Choose one file") return await activity.PickDocumentAsync();
        Android.Net.Uri? tree;
        if (source == "Browse remembered folder")
            tree = folder;
        else if (source is "Choose a game folder" or "Choose a different folder")
            tree = await activity.PickDocumentAsync(folder: true);
        else return null;
        if (tree is null) return null;

        var resolver = Resolver;
        var documents = await Task.Run(() =>
        {
            GaffSaveAccess.Require();
            return GaffSaveLibrary.Scan(resolver, tree);
        });
        Preferences.Default.Set(SaveFolderPreference, tree.ToString()!);
        if (documents.Length == 0)
        {
            status.Text = "No writable raw Pokémon save files were found.";
            return null;
        }

        var selected = await ChooseAsync("Choose a save", documents.Select((entry, index) =>
            new Choice(index, entry.Path)).ToArray());
        return selected is int index ? Android.Net.Uri.Parse(documents[index].Uri) : null;
    }

    private sealed record Choice(int Index, string Label);

    private async Task<int?> ChooseAsync(string title, Choice[] choices)
    {
        if (choices.Length == 0)
        {
            status.Text = "This box has no available entries.";
            return null;
        }
        var selected = await DisplayActionSheetAsync(title, "Cancel", null, choices.Select(choice => choice.Label).ToArray());
        return choices.FirstOrDefault(choice => choice.Label == selected)?.Index;
    }

    private async Task ExportBackupAsync()
    {
        GaffSaveAccess.Require();
        if (!RequireOnline()) return;
        if (!transfers.Exists || activeOrigin is null)
        {
            status.Text = "There is no pending transfer.";
            return;
        }
        var pending = await transfers.LoadAsync();
        if (pending.Origin != activeOrigin.GetLeftPart(UriPartial.Authority) || pending.Account != account.Text)
            throw new InvalidDataException("Sign in to the account and server that started this transfer.");
        var activity = Platform.CurrentActivity as MainActivity ?? throw new IOException("Android storage is unavailable.");
        var document = await activity.PickDocumentAsync(create: true);
        if (document is null) return;
        GaffSaveAccess.Require();
        if (document.ToString() == pending.Document) throw new IOException("Export to a different file.");
        await using var output = Resolver.OpenOutputStream(document, "rwt") ?? throw new IOException("Could not create the backup.");
        await transfers.ExportOriginalAsync(output);
        status.Text = "Original save exported.";
    }

    private static Android.Content.ContentResolver Resolver =>
        Platform.CurrentActivity?.ContentResolver ?? throw new IOException("Android storage is unavailable.");

    private static async Task<byte[]> ReadDocumentAsync(string document)
    {
        GaffSaveAccess.Require();
        try
        {
            using var uri = Android.Net.Uri.Parse(document) ?? throw new IOException("The save location is invalid.");
            await using var input = Resolver.OpenInputStream(uri) ?? throw new IOException("Could not read the save.");
            return await GaffSave.ReadAsync(input);
        }
        catch (Java.Lang.SecurityException error) { throw new IOException("Android revoked access to this save.", error); }
        catch (Java.IO.IOException error) { throw new IOException("Could not read the save.", error); }
    }

    private static async Task WriteDocumentAsync(string document, byte[] bytes)
    {
        GaffSaveAccess.Require();
        try
        {
            using var uri = Android.Net.Uri.Parse(document) ?? throw new IOException("The save location is invalid.");
            await using var output = Resolver.OpenOutputStream(uri, "rwt") ?? throw new IOException("Could not write the save.");
            await output.WriteAsync(bytes);
            await output.FlushAsync();
        }
        catch (Java.Lang.SecurityException error) { throw new IOException("Android revoked write access. The backup is available.", error); }
        catch (Java.IO.IOException error) { throw new IOException("Could not write the save. The backup is available.", error); }
    }

    private async Task OpenWebsiteAsync(string? companion = null)
    {
        if (activeOrigin is null) return;
        var destination = companion is null ? activeOrigin : new UriBuilder(activeOrigin) { Query = "companion=" + companion }.Uri;
        if (!await Launcher.Default.TryOpenAsync(destination))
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
        ClearSavedSession();
        GaffWidgetProvider.SetSession(null, null);
        GaffStepService.Track(false);
        offline = false;
        artworkRequest?.Cancel();
        artworkRequest = null;
        api?.Dispose();
        api = null;
        activeOrigin = null;
        boxes = [];
        parkSnapshot = null;
        walkerSnapshot = null;
        boxPicker.ItemsSource = null;
        list.ItemsSource = null;
        account.Text = "";
        vault.IsVisible = false;
        heading.Text = "Sign in";
        loginScroll.IsVisible = true;
    }

    internal sealed class VaultRow(int slot, GaffPokemon? pokemon) : INotifyPropertyChanged
    {
        public GaffPokemon? Pokemon { get; } = pokemon;
        private string Name => Pokemon is null ? "Empty" : Pokemon.IsEgg ? "Egg" :
            string.IsNullOrWhiteSpace(Pokemon.Nickname) ? Pokemon.Name : Pokemon.Nickname;
        public string Caption => Pokemon is null ? slot.ToString() : Name;
        public string Title => $"Slot {slot} · {Name}" + (Pokemon is { IsEgg: false } ? $" · Level {Pokemon.Level}" : "") +
            (Pokemon?.Shiny == true ? " · Shiny" : "") + (Pokemon?.Favorite == true ? " · Favorite" : "");
        public Color Background => Color.FromArgb(Pokemon is null ? "#0B1122" : "#223353");
        private ImageSource? art;
        public ImageSource? Art => art;
        public event PropertyChangedEventHandler? PropertyChanged;
        public void SetArt(byte[] bytes)
        {
            art = ImageSource.FromStream(() => new MemoryStream(bytes, writable: false));
            PropertyChanged?.Invoke(this, new(nameof(Art)));
        }
    }
}
