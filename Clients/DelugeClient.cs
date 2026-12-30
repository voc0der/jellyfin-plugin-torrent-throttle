using System.Text.Json;

namespace Jellyfin.Plugin.TorrentThrottle.Clients;

// Deluge Web's JSON-RPC API. Deluge has one upload and one download limit, in fractional KiB/s
// with a negative value for unlimited, and no alternative limits.
public sealed class DelugeClient : ITorrentClient
{
    private const string UploadKey = "max_upload_speed";
    private const string DownloadKey = "max_download_speed";
    private const int NotAuthenticated = 1;

    private readonly HttpClient _http;
    private readonly ConnectionOptions _options;

    public DelugeClient(ConnectionOptions options)
        : this(options, ClientHttp.CreateHandler(options))
    {
    }

    internal DelugeClient(ConnectionOptions options, HttpMessageHandler handler)
    {
        _options = options;
        _http = ClientHttp.CreateClient(options, handler);
    }

    public async Task<SpeedLimits> GetLimitsAsync(CancellationToken cancellationToken)
    {
        await ConnectDaemonAsync(cancellationToken).ConfigureAwait(false);
        var values = await CallAsync("core.get_config_values", [new[] { UploadKey, DownloadKey }], cancellationToken).ConfigureAwait(false);
        return new SpeedLimits(ReadLimit(values, UploadKey), ReadLimit(values, DownloadKey), 0, 0);
    }

    private static long ReadLimit(JsonElement values, string name)
    {
        if (values.ValueKind != JsonValueKind.Object || !values.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.Number)
        {
            throw new InvalidOperationException("Deluge returned an invalid speed limit.");
        }

        return (long)Math.Round(property.GetDouble() * 1024);
    }

    public async Task SetLimitsAsync(SpeedLimits limits, bool includeDownload, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, double> { [UploadKey] = ToKiB(limits.Upload) };
        if (includeDownload)
        {
            values[DownloadKey] = ToKiB(limits.Download);
        }

        await ConnectDaemonAsync(cancellationToken).ConfigureAwait(false);
        await CallAsync("core.set_config", [values], cancellationToken).ConfigureAwait(false);
    }

    // Two decimals undo the rounding to whole bytes, so 33.3 KiB/s is restored as 33.3.
    private static double ToKiB(long bytes) => Math.Round(bytes / 1024d, 2);

    // Deluge Web is a client of a separate daemon, and stays disconnected after either restarts
    // unless a default daemon is set. With several daemons, only the user knows which one to use.
    private async Task ConnectDaemonAsync(CancellationToken cancellationToken)
    {
        if (await IsConnectedAsync(cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var hosts = await CallAsync("web.get_hosts", [], cancellationToken).ConfigureAwait(false);
        if (hosts.ValueKind == JsonValueKind.Array && hosts.GetArrayLength() == 1)
        {
            // A failed connection is not reported as an error, so ask again.
            await CallAsync("web.connect", [hosts[0][0]], cancellationToken).ConfigureAwait(false);
            if (await IsConnectedAsync(cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        throw new InvalidOperationException("Deluge's Web UI is not connected to a daemon. Connect it in Deluge's Connection Manager.");
    }

    private async Task<bool> IsConnectedAsync(CancellationToken cancellationToken) =>
        (await CallAsync("web.connected", [], cancellationToken).ConfigureAwait(false)).ValueKind == JsonValueKind.True;

    private async Task<JsonElement> CallAsync(string method, object[] parameters, CancellationToken cancellationToken)
    {
        var (result, error) = await SendAsync(method, parameters, cancellationToken).ConfigureAwait(false);
        if (error == NotAuthenticated)
        {
            // Not signed in yet, or the session expired between events.
            var (login, _) = await SendAsync("auth.login", [_options.Password], cancellationToken).ConfigureAwait(false);
            if (login.ValueKind != JsonValueKind.True)
            {
                throw new InvalidOperationException("Deluge rejected the password.");
            }

            (result, error) = await SendAsync(method, parameters, cancellationToken).ConfigureAwait(false);
        }

        return error == null ? result : throw new InvalidOperationException("Deluge could not complete the request. Check that its Web UI is connected to the daemon.");
    }

    // Deluge answers HTTP 200 for failures too, with the reason in "error".
    private async Task<(JsonElement Result, int? Error)> SendAsync(string method, object[] parameters, CancellationToken cancellationToken)
    {
        using var content = ClientHttp.JsonBody(new { method, @params = parameters, id = 1 });
        using var response = await _http.PostAsync("json", content, cancellationToken).ConfigureAwait(false);
        var json = await ClientHttp.ReadObjectAsync(response, _options, cancellationToken).ConfigureAwait(false);
        json.TryGetProperty("result", out var result);
        if (!json.TryGetProperty("error", out var error) || error.ValueKind == JsonValueKind.Null)
        {
            return (result, null);
        }

        return (result, error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var code) && code.TryGetInt32(out var number) ? number : 0);
    }

    public void Dispose() => _http.Dispose();
}
