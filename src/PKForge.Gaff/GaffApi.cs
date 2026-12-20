using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace PKForge.Gaff;

internal sealed class GaffApi : IDisposable
{
    private const string SessionCookie = "pokemon-gaff.session";
    private readonly HttpClient http;
    private readonly CookieContainer cookies = new();
    private readonly IDisposable? trustedRoot;

    public GaffApi(Uri origin, X509Certificate2? root = null)
    {
        if (!origin.IsAbsoluteUri || !TryOrigin(origin.AbsoluteUri, out var validatedOrigin))
            throw new ArgumentException("Expected an HTTPS origin.", nameof(origin));

#if ANDROID
        var handler = new Xamarin.Android.Net.AndroidMessageHandler
        {
            AllowAutoRedirect = false,
            CookieContainer = cookies,
            UseCookies = true,
        };
        if (root is not null)
        {
            using var factory = Java.Security.Cert.CertificateFactory.GetInstance("X.509")
                ?? throw new CryptographicException("Android could not initialize X.509 validation.");
            using var der = new MemoryStream(root.RawData, writable: false);
            var certificate = factory.GenerateCertificate(der)
                ?? throw new CryptographicException("Android could not read the Gaff CA.");
            trustedRoot = certificate;
            handler.TrustedCerts = [certificate];
        }
#else
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            CookieContainer = cookies,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        if (root is not null)
        {
            var trust = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust };
            var certificate = X509CertificateLoader.LoadCertificate(root.RawData);
            trustedRoot = certificate;
            trust.CustomTrustStore.Add(certificate);
            trust.ApplicationPolicy.Add(new("1.3.6.1.5.5.7.3.1")); // TLS server authentication
            handler.SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = trust };
        }
#endif
        http = new HttpClient(handler) { BaseAddress = validatedOrigin, Timeout = TimeSpan.FromSeconds(20) };
    }

    public static bool TryOrigin(string? input, out Uri? origin)
    {
        origin = null;
        if (!Uri.TryCreate(input?.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.HostNameType == UriHostNameType.Unknown ||
            uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            return false;

        origin = new Uri(uri.GetLeftPart(UriPartial.Authority));
        return true;
    }

    public async Task<string> SignInAsync(string username, string password, bool rememberMe = false)
    {
        using var response = await http.PostAsJsonAsync("/api/account/login", new GaffLogin(username, password, rememberMe),
            GaffJson.Default.GaffLogin);
        var account = await ReadAsync(response, GaffJson.Default.GaffAccount);
        return account.Username;
    }

    public async Task<string> GetAccountAsync()
    {
        using var response = await http.GetAsync("/api/account");
        return (await ReadAsync(response, GaffJson.Default.GaffAccount)).Username;
    }

    public GaffSessionTicket? GetTicket()
    {
        var cookie = cookies.GetCookies(http.BaseAddress!)[SessionCookie];
        return cookie is { Secure: true, HttpOnly: true } && cookie.Expires > DateTime.Now
            ? new(cookie.Value, new DateTimeOffset(cookie.Expires.ToUniversalTime())) : null;
    }

    public void RestoreTicket(GaffSessionTicket ticket)
    {
        if (!ticket.IsUsable) throw new InvalidDataException("The saved session has expired.");
        cookies.Add(http.BaseAddress!, new Cookie(SessionCookie, ticket.Value, "/")
        {
            Expires = ticket.Expires.UtcDateTime,
            Secure = true,
            HttpOnly = true,
        });
    }

    public async Task SignOutAsync()
    {
        using var response = await http.PostAsJsonAsync("/api/account/logout", new GaffLogout(true),
            GaffJson.Default.GaffLogout);
        response.EnsureSuccessStatusCode();
    }

    public async Task<GaffBox[]> GetBoxesAsync()
    {
        using var response = await http.GetAsync("/api/boxes");
        return await ReadAsync(response, GaffJson.Default.GaffBoxArray);
    }

    public async Task<byte[]?> GetPokemonArtAsync(GaffPokemon pokemon, CancellationToken cancel)
    {
        if (pokemon.IsEgg || pokemon.SpeciesId is not > 0 || pokemon.Form is not >= 0) return null;
        const int limit = 256 * 1024;
        using var response = await http.GetAsync(
            $"/api/collection/art?species={pokemon.SpeciesId}&form={pokemon.Form}&shiny={pokemon.Shiny.ToString().ToLowerInvariant()}",
            HttpCompletionOption.ResponseHeadersRead, cancel);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "image/png" || response.Content.Headers.ContentLength > limit)
            return null;
        await using var source = await response.Content.ReadAsStreamAsync(cancel);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int count = await source.ReadAsync(buffer, cancel);
            if (count == 0) break;
            if (output.Length + count > limit) return null;
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    public async Task<GaffSummary?> GetSummaryAsync(Guid id)
    {
        using var response = await http.GetAsync($"/api/collection/pokemon/{id:D}");
        return response.StatusCode == HttpStatusCode.NotFound ? null :
            await ReadAsync(response, GaffJson.Default.GaffSummary);
    }

    public async Task<GaffGame> InspectSaveAsync(byte[] save)
    {
        using var content = BinarySave(save);
        using var response = await http.PostAsync("/api/save-sessions/inspect", content);
        var game = await ReadAsync(response, GaffJson.Default.GaffGame);
        var hash = Convert.ToHexStringLower(SHA256.HashData(save));
        if (game.Sha256 != hash || game.Generation is < 1 or > 7 ||
            game.Boxes.Length is < 1 or > 32 || game.Boxes.Any(box => box.Slots.Length is not (20 or 30)))
            throw new InvalidDataException("Gaff returned an invalid save inspection.");
        return game;
    }

    public async Task PrepareTransferAsync(Guid id, string kind, byte[] original, GaffTransferSlot[] slots)
    {
        using var content = TransferContent(id, kind, original, slots);
        using var response = await http.PostAsync("/api/transfers/batch", content);
        if ((await ReadAsync(response, GaffJson.Default.GaffPreparedTransfer)).Id != id)
            throw new InvalidDataException("Gaff returned a different transfer ID.");
    }

    private static ByteArrayContent TransferContent(Guid id, string kind, byte[] original, GaffTransferSlot[] slots)
    {
        // The default JSON encoder can expand '+' in Base64 beyond the API's upload limit.
        // The request contains only GUIDs, numeric slots, a fixed operation, and native save bytes.
        var request = new GaffTransferRequest(id, kind, original, slots);
        using var output = new MemoryStream();
        using (var writer = new Utf8JsonWriter(output, new JsonWriterOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }))
            JsonSerializer.Serialize(writer, request, GaffJson.Default.GaffTransferRequest);
        var content = new ByteArrayContent(output.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    public async Task<byte[]> DownloadTransferAsync(Guid id, bool patched)
    {
        using var request = new HttpRequestMessage(patched ? HttpMethod.Post : HttpMethod.Get,
            $"/api/transfers/{id:D}/" + (patched ? "download" : "original"));
        if (patched) request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/octet-stream")
            throw new InvalidDataException("Gaff returned an invalid transfer download.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        return await GaffSave.ReadAsync(stream, deadline.Token);
    }

    public async Task VerifyTransferAsync(Guid id, byte[] installed)
    {
        using var content = BinarySave(installed);
        using var response = await http.PostAsync($"/api/transfers/{id:D}/verify-linked", content);
        response.EnsureSuccessStatusCode();
    }

    public async Task SetPartnerAsync(Guid id)
    {
        using var read = await http.GetAsync("/api/pokewalker");
        var revision = await ReadAsync(read, GaffJson.Default.GaffWalkerRevision);
        using var response = await http.PostAsJsonAsync("/api/pokewalker/actions", new GaffPartnerAction(
            "partner", revision.Revision, Guid.NewGuid(), id), GaffJson.Default.GaffPartnerAction);
        response.EnsureSuccessStatusCode();
    }

    public async Task<bool> InviteToParkAsync(Guid id)
    {
        var park = await GetParkAsync();
        if (park.Residents.Contains(id)) return false;
        if (park.Residents.Length >= park.ResidentLimit)
            throw new InvalidOperationException("Poképark is full. Manage the roster from the Gaff website.");
        await SetParkRosterAsync(park.Revision, [.. park.Residents, id]);
        return true;
    }

    public Task<GaffParkState> SetParkRosterAsync(long revision, Guid[] residents) =>
        SendCompanionAsync("/api/pokepark/actions", new GaffParkRoster("roster", revision, Guid.NewGuid(), residents),
            GaffJson.Default.GaffParkRoster, GaffJson.Default.GaffParkState);

    public async Task<GaffParkState> GetParkAsync()
    {
        using var response = await http.GetAsync("/api/pokepark");
        return await ReadAsync(response, GaffJson.Default.GaffParkState);
    }

    public Task<GaffParkState> CareAsync(long revision, Guid pokemonId, string action, int? berry = null, string? game = null, int? stroke = null) =>
        SendCompanionAsync("/api/pokepark/actions", new GaffParkCare(action, revision, Guid.NewGuid(), pokemonId, berry, game, stroke),
            GaffJson.Default.GaffParkCare, GaffJson.Default.GaffParkState);

    public Task<GaffWalkerState> WalkerActionAsync(long revision, string action, int? choice = null, GaffSensorReading? sensor = null) =>
        SendCompanionAsync("/api/pokewalker/actions", new GaffWalkerAction(action, revision, Guid.NewGuid(), choice, sensor),
            GaffJson.Default.GaffWalkerAction, GaffJson.Default.GaffWalkerState);

    private async Task<TState> SendCompanionAsync<TRequest, TState>(string route, TRequest action,
        JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TState> stateType)
    {
        try
        {
            return await SendAsync();
        }
        catch (HttpRequestException error) when (error.StatusCode is null or
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout)
        {
            return await SendAsync();
        }

        async Task<TState> SendAsync()
        {
            using var response = await http.PostAsJsonAsync(route, action, requestType);
            return await ReadAsync(response, stateType);
        }
    }

    public async Task<GaffWalkerState> GetWalkerAsync()
    {
        using var response = await http.GetAsync("/api/pokewalker");
        return await ReadAsync(response, GaffJson.Default.GaffWalkerState);
    }

    public async Task StartWalkAsync(long revision, Guid pokemonId, int course, GaffSensorReading? sensor)
    {
        using var response = await http.PostAsJsonAsync("/api/pokewalker/actions",
            new GaffWalkerStart("start", revision, Guid.NewGuid(), pokemonId, course, sensor),
            GaffJson.Default.GaffWalkerStart);
        response.EnsureSuccessStatusCode();
    }

    public async Task<JsonDocument> GetWidgetArtAsync(string kind, string size, bool animate, CancellationToken cancel)
    {
        const int limit = 1_048_576;
        using var response = await http.GetAsync(
            $"/api/companion-widgets?art={size}&kinds={kind}&animate={animate.ToString().ToLowerInvariant()}&budget=1500000",
            HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Widget art is too large.");
        await using var source = await response.Content.ReadAsStreamAsync(cancel);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            int count = await source.ReadAsync(buffer, cancel);
            if (count == 0) break;
            if (output.Length + count > limit) throw new InvalidDataException("Widget art is too large.");
            output.Write(buffer, 0, count);
        }
        output.Position = 0;
        return await JsonDocument.ParseAsync(output, cancellationToken: cancel);
    }

    public async Task SetEggWidgetAsync(Guid pokemon)
    {
        using var response = await http.PutAsJsonAsync("/api/companion-widgets/egg", new GaffEggWidget(pokemon),
            GaffJson.Default.GaffEggWidget);
        response.EnsureSuccessStatusCode();
    }

    private static ByteArrayContent BinarySave(byte[] bytes)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync(type) ?? throw new JsonException("Empty Gaff response.");
    }

    public void Dispose()
    {
        http.Dispose();
        trustedRoot?.Dispose();
    }
}

internal sealed record GaffLogin(string Username, string Password, bool RememberMe);
internal sealed record GaffSessionTicket(string Value, DateTimeOffset Expires)
{
    public bool IsUsable => Expires > DateTimeOffset.UtcNow && Value is { Length: > 0 and <= 3800 } &&
        Value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
internal sealed record GaffLogout(bool Confirm);
internal sealed record GaffAccount(string Username);
internal sealed record GaffBox(Guid Id, string Name, long Revision, GaffPokemon?[] Slots);
internal sealed record GaffPokemon(Guid Id, string Name, int Level, bool Favorite, string? Nickname,
    int? SpeciesId, bool Shiny, bool IsEgg, int? Form = null, int? Format = null);
internal sealed record GaffSummary(Guid Id, string Species, string? Nickname, GaffDetails? Details);
internal sealed record GaffDetails(string FormName, string Origin, string Nature, string Ability,
    string[] Types, string[] Moves, int[] Stats);

internal sealed record GaffGame(string Game, string Trainer, int Generation, string Sha256, GaffGameBox[] Boxes);
internal sealed record GaffGameBox(string Name, GaffGamePokemon?[] Slots);
internal sealed record GaffGamePokemon(string Species, string Nickname, int Level, bool IsEgg);
internal sealed record GaffTransferSlot(Guid BoxId, int Position, long Revision, int GameBox, int GamePosition);
internal sealed record GaffTransferRequest(Guid Id, string Kind, byte[] Save, GaffTransferSlot[] Items);
internal sealed record GaffPreparedTransfer(Guid Id);
internal sealed record GaffEggWidget(Guid PokemonId);
internal sealed record GaffWalkerRevision(long Revision);
internal sealed record GaffPartnerAction(string Action, long Revision, Guid RequestId, Guid PokemonId);

internal sealed record GaffParkState(long Revision, int ResidentLimit, Guid[] Residents,
    string? Phase, string? Message, GaffParkActor[] Actors, string[] Berries,
    GaffParkJournal[]? Journal = null, GaffParkBond[]? Relationships = null, GaffParkGame? Game = null);
internal sealed record GaffParkJournal(string Text);
internal sealed record GaffParkBond(string FirstId, string SecondId, int Friendship, int Rivalry);
internal sealed record GaffParkGame(string Kind, string HostId, string Stage, float Progress, string? Result);
internal sealed record GaffParkActor(string Id, string Name, string Activity, string Mood, string Personality, int Hearts, bool Member);
internal sealed record GaffParkCare(string Action, long Revision, Guid RequestId, Guid PokemonId, int? Berry, string? Game, int? Stroke);
internal sealed record GaffParkRoster(string Action, long Revision, Guid RequestId, Guid[] Residents);
internal sealed record GaffWalkerState(long Revision, GaffWalk? Walk, GaffWalkerCourse[] Courses,
    int Watts, int RadarCost, int DowsingCost, int Bushes, int Patches, GaffRadar? Radar, GaffDowsing? Dowsing,
    GaffHomecoming[] History, string? Message);
internal sealed record GaffWalk(string Name, int Steps, Guid? Device, int Course);
internal sealed record GaffRadar(int Bush, int Marks);
internal sealed record GaffDowsing(int TriesLeft);
internal sealed record GaffHomecoming(string Name, int Steps, string[] Catches, string[] Items);
internal sealed record GaffWalkerAction(string Action, long Revision, Guid RequestId, int? Choice, GaffSensorReading? Sensor);
internal sealed record GaffSensorReading(Guid Device, int Boot, long Sample, long Count);
internal sealed record GaffWalkerCourse(int Index, string Name, bool Unlocked);
internal sealed record GaffWalkerStart(string Action, long Revision, Guid RequestId, Guid PokemonId, int Course, GaffSensorReading? Sensor);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(GaffParkState))]
[JsonSerializable(typeof(GaffParkRoster))]
[JsonSerializable(typeof(GaffParkCare))]
[JsonSerializable(typeof(GaffWalkerAction))]
[JsonSerializable(typeof(GaffWalkerState))]
[JsonSerializable(typeof(GaffWalkerStart))]
[JsonSerializable(typeof(GaffGame))]
[JsonSerializable(typeof(GaffTransferRequest))]
[JsonSerializable(typeof(GaffPreparedTransfer))]
[JsonSerializable(typeof(GaffWalkerRevision))]
[JsonSerializable(typeof(GaffEggWidget))]
[JsonSerializable(typeof(GaffPartnerAction))]
[JsonSerializable(typeof(GaffPendingTransfer))]
[JsonSerializable(typeof(GaffLogin))]
[JsonSerializable(typeof(GaffSavedSession))]
[JsonSerializable(typeof(GaffOfflineSnapshot))]
[JsonSerializable(typeof(GaffLogout))]
[JsonSerializable(typeof(GaffAccount))]
[JsonSerializable(typeof(GaffBox[]))]
[JsonSerializable(typeof(GaffSummary))]
internal sealed partial class GaffJson : JsonSerializerContext;
