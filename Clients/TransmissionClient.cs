using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.TorrentThrottle.Clients;

// Transmission's RPC API, in the form every release up to 4.x accepts. Limits are whole kB/s
// (1000 bytes). Each normal limit has its own switch, and a limit of zero stops all transfer.
public sealed class TransmissionClient : ITorrentClient
{
    private const string SessionHeader = "X-Transmission-Session-Id";
    private const int BytesPerUnit = 1000;

    private static readonly string[] Fields =
    [
        "speed-limit-up", "speed-limit-up-enabled", "alt-speed-up",
        "speed-limit-down", "speed-limit-down-enabled", "alt-speed-down"
    ];

    private readonly HttpClient _http;
    private readonly ConnectionOptions _options;
    private readonly string _path;
    private string? _sessionId;

    public TransmissionClient(ConnectionOptions options)
        : this(options, ClientHttp.CreateHandler(options))
    {
    }

    internal TransmissionClient(ConnectionOptions options, HttpMessageHandler handler)
    {
        _options = options;
        _http = ClientHttp.CreateClient(options, handler);
        if (options.Username.Length > 0 || options.Password.Length > 0)
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(options.Username + ":" + options.Password)));
        }

        // Accept the server's address, its web interface's, or the RPC address itself.
        _path = options.BaseUri.Segments[^1].TrimEnd('/') switch
        {
            "rpc" or "web" => "../rpc",
            "transmission" => "rpc",
            _ => "transmission/rpc"
        };
    }

    public async Task<SpeedLimits> GetLimitsAsync(CancellationToken cancellationToken)
    {
        var values = await CallAsync("session-get", new { fields = Fields }, cancellationToken).ConfigureAwait(false);
        return new SpeedLimits(ReadLimit(values, "speed-limit-up"), ReadLimit(values, "speed-limit-down"),
            ReadLimit(values, "alt-speed-up"), ReadLimit(values, "alt-speed-down"))
        {
            UploadOff = !ReadSwitch(values, "speed-limit-up-enabled"),
            DownloadOff = !ReadSwitch(values, "speed-limit-down-enabled")
        };
    }

    // 4.1.0 reports these as fractions; every other release uses integers.
    private static long ReadLimit(JsonElement values, string name) =>
        Read(values, name) is { ValueKind: JsonValueKind.Number } property && property.GetDouble() is >= 0 and var value
            ? (long)Math.Round(value) * BytesPerUnit
            : throw InvalidLimit();

    private static bool ReadSwitch(JsonElement values, string name) => Read(values, name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw InvalidLimit()
    };

    private static JsonElement Read(JsonElement values, string name) =>
        values.ValueKind == JsonValueKind.Object && values.TryGetProperty(name, out var property) ? property : default;

    private static InvalidOperationException InvalidLimit() => new("Transmission returned an invalid speed limit.");

    public async Task SetLimitsAsync(SpeedLimits limits, bool includeDownload, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object>
        {
            ["speed-limit-up"] = limits.Upload / BytesPerUnit,
            ["speed-limit-up-enabled"] = !limits.UploadOff,
            ["alt-speed-up"] = limits.AlternativeUpload / BytesPerUnit
        };
        if (includeDownload)
        {
            values["speed-limit-down"] = limits.Download / BytesPerUnit;
            values["speed-limit-down-enabled"] = !limits.DownloadOff;
            values["alt-speed-down"] = limits.AlternativeDownload / BytesPerUnit;
        }

        await CallAsync("session-set", values, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonElement> CallAsync(string method, object arguments, CancellationToken cancellationToken)
    {
        var response = await SendAsync(method, arguments, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict && response.Headers.TryGetValues(SessionHeader, out var ids))
        {
            // The first request, and any after the id expires, is refused with the id to use.
            _sessionId = ids.First();
            response.Dispose();
            response = await SendAsync(method, arguments, cancellationToken).ConfigureAwait(false);
        }

        using (response)
        {
            var json = await ClientHttp.ReadObjectAsync(response, _options, cancellationToken).ConfigureAwait(false);
            if (Read(json, "result") is not { ValueKind: JsonValueKind.String } result || result.GetString() != "success")
            {
                throw new InvalidOperationException("Transmission rejected the request.");
            }

            return Read(json, "arguments");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(string method, object arguments, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _path) { Content = ClientHttp.JsonBody(new { method, arguments }) };
        if (_sessionId != null)
        {
            request.Headers.Add(SessionHeader, _sessionId);
        }

        return await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _http.Dispose();
}
