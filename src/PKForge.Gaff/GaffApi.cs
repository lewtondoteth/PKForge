using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace PKForge.Gaff;

internal sealed class GaffApi : IDisposable
{
    private readonly HttpClient http;
    private readonly IDisposable? trustedRoot;

    public GaffApi(Uri origin, X509Certificate2? root = null)
    {
        if (!origin.IsAbsoluteUri || !TryOrigin(origin.AbsoluteUri, out var validatedOrigin))
            throw new ArgumentException("Expected an HTTPS origin.", nameof(origin));

#if ANDROID
        var handler = new Xamarin.Android.Net.AndroidMessageHandler
        {
            AllowAutoRedirect = false,
            CookieContainer = new CookieContainer(),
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
            CookieContainer = new CookieContainer(),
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

    public async Task<string> SignInAsync(string username, string password)
    {
        using var response = await http.PostAsJsonAsync("/api/account/login", new GaffLogin(username, password),
            GaffJson.Default.GaffLogin);
        var account = await ReadAsync(response, GaffJson.Default.GaffAccount);
        return account.Username;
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

    public async Task<GaffSummary?> GetSummaryAsync(Guid id)
    {
        using var response = await http.GetAsync($"/api/collection/pokemon/{id:D}");
        return response.StatusCode == HttpStatusCode.NotFound ? null :
            await ReadAsync(response, GaffJson.Default.GaffSummary);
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

internal sealed record GaffLogin(string Username, string Password);
internal sealed record GaffLogout(bool Confirm);
internal sealed record GaffAccount(string Username);
internal sealed record GaffBox(Guid Id, string Name, long Revision, GaffPokemon?[] Slots);
internal sealed record GaffPokemon(Guid Id, string Name, int Level, bool Favorite, string? Nickname,
    int? SpeciesId, bool Shiny, bool IsEgg);
internal sealed record GaffSummary(Guid Id, string Species, string? Nickname, GaffDetails? Details);
internal sealed record GaffDetails(string FormName, string Origin, string Nature, string Ability,
    string[] Types, string[] Moves, int[] Stats);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(GaffLogin))]
[JsonSerializable(typeof(GaffLogout))]
[JsonSerializable(typeof(GaffAccount))]
[JsonSerializable(typeof(GaffBox[]))]
[JsonSerializable(typeof(GaffSummary))]
internal sealed partial class GaffJson : JsonSerializerContext;
