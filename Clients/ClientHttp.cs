using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.TorrentThrottle.Clients;

internal static class ClientHttp
{
    private static readonly IPNetwork[] PrivateNetworks =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10")
    ];

    private static bool AllowUntrustedCertificates =>
        string.Equals(Environment.GetEnvironmentVariable("JELLYFIN_ALLOW_UNTRUSTED_CERTIFICATES"), "true", StringComparison.OrdinalIgnoreCase);

    internal static HttpClientHandler CreateHandler(ConnectionOptions options) => new()
    {
        CookieContainer = new CookieContainer(),
        UseCookies = true,
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = AllowUntrustedCertificates || IsPrivateAddress(options.BaseUri)
            ? HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            : null
    };

    internal static HttpClient CreateClient(ConnectionOptions options, HttpMessageHandler handler) =>
        new(handler) { BaseAddress = options.BaseUri, Timeout = TimeSpan.FromSeconds(10) };

    internal static bool IsPrivateAddress(Uri uri)
    {
        if (!IPAddress.TryParse(uri.DnsSafeHost, out var address))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        return PrivateNetworks.Any(network => network.Contains(address));
    }

    internal static void EnsureSuccess(HttpResponseMessage response, ConnectionOptions options)
    {
        if (!response.IsSuccessStatusCode)
        {
            // Never include response bodies, URLs, cookies, or credentials in errors.
            throw new HttpRequestException(options.ClientName + " Web API returned HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + ". Check the URL, credentials and Web UI access settings.", null, response.StatusCode);
        }
    }

    // Deluge has compared the whole header with "application/json", so no charset is added.
    internal static HttpContent JsonBody(object value) =>
        new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, new MediaTypeHeaderValue("application/json"));

    internal static async Task<JsonElement> ReadObjectAsync(HttpResponseMessage response, ConnectionOptions options, CancellationToken cancellationToken)
    {
        EnsureSuccess(response, options);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = JsonSerializer.Deserialize<JsonElement>(body);
            if (json.ValueKind == JsonValueKind.Object)
            {
                return json;
            }
        }
        catch (JsonException)
        {
            // Another application or a proxy's sign-in page answered.
        }

        throw new InvalidOperationException(options.ClientName + " did not answer at this Web UI URL. Check the URL and the selected client.");
    }
}
