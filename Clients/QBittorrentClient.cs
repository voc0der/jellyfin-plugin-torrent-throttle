using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Jellyfin.Plugin.TorrentThrottle.Clients;

public sealed class QBittorrentClient : ITorrentClient
{
    private readonly HttpClient _http;
    private readonly ConnectionOptions _options;
    private bool _authenticated;

    public QBittorrentClient(ConnectionOptions options)
        : this(options, ClientHttp.CreateHandler(options))
    {
    }

    internal QBittorrentClient(ConnectionOptions options, HttpMessageHandler handler)
    {
        _options = options;
        _http = ClientHttp.CreateClient(options, handler);
        _http.DefaultRequestHeaders.Referrer = options.BaseUri;
        _http.DefaultRequestHeaders.Add("Origin", options.BaseUri.GetLeftPart(UriPartial.Authority));
        if (options.ApiKey.Length > 0)
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
        }
    }

    public async Task<SpeedLimits> GetLimitsAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync("app/preferences", null, cancellationToken).ConfigureAwait(false);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var root = json.RootElement;
        return new SpeedLimits(ReadLimit(root, "up_limit"), ReadLimit(root, "dl_limit"), ReadLimit(root, "alt_up_limit"), ReadLimit(root, "alt_dl_limit"));
    }

    private static long ReadLimit(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var property) || !property.TryGetInt64(out var value) || value < -1)
        {
            throw new InvalidOperationException("qBittorrent returned an invalid speed limit.");
        }

        return Math.Max(0, value);
    }

    public async Task SetLimitsAsync(SpeedLimits limits, bool includeDownload, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, long> { ["up_limit"] = limits.Upload, ["alt_up_limit"] = limits.AlternativeUpload };
        if (includeDownload)
        {
            values["dl_limit"] = limits.Download;
            values["alt_dl_limit"] = limits.AlternativeDownload;
        }

        var form = new Dictionary<string, string> { ["json"] = JsonSerializer.Serialize(values) };
        using var response = await SendAsync("app/setPreferences", form, cancellationToken).ConfigureAwait(false);
    }

    private async Task LoginAsync(CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = _options.Username,
            ["password"] = _options.Password
        });
        using var response = await _http.PostAsync("api/v2/auth/login", content, cancellationToken).ConfigureAwait(false);
        ClientHttp.EnsureSuccess(response, _options);
        // Before 5.2 a login answers 200 "Ok." or "Fails."; 5.2 answers 204
        // with no body on success and 401 on failure.
        var result = (await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)).Trim();
        if (result.Length > 0 && result != "Ok.")
        {
            throw new InvalidOperationException("qBittorrent rejected the username or password.");
        }

        _authenticated = true;
    }

    private async Task<HttpResponseMessage> SendAsync(string path, Dictionary<string, string>? form, CancellationToken cancellationToken)
    {
        if (_options.ApiKey.Length == 0 && !_authenticated)
        {
            await LoginAsync(cancellationToken).ConfigureAwait(false);
        }

        // A cookie can expire between events. Re-authenticate once, without ever
        // hardcoding its name (SID and QBT_SID are both used by released builds).
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, "api/v2/" + path);
            if (form != null)
            {
                request.Content = new FormUrlEncodedContent(form);
            }

            var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
                && _options.ApiKey.Length == 0 && attempt == 0)
            {
                response.Dispose();
                _authenticated = false;
                await LoginAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            try
            {
                ClientHttp.EnsureSuccess(response, _options);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }

    public void Dispose() => _http.Dispose();
}
