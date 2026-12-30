using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.TorrentThrottle.Clients;
using Jellyfin.Plugin.TorrentThrottle.Throttling;

namespace Jellyfin.Plugin.TorrentThrottle.Tests;

public class TransmissionClientTests
{
    private const string SessionHeader = "X-Transmission-Session-Id";
    private static ConnectionOptions Options(string url = "http://example.test:9091", string username = "user", string password = "pässword") =>
        new(url, username, password, "", TorrentClientType.Transmission);

    [Fact]
    public async Task ReadsLimitsAndWhetherEachIsSwitchedOn()
    {
        var server = new TransmissionRpc();
        using var client = server.Connect();

        var limits = await client.GetLimitsAsync(CancellationToken.None);

        Assert.Equal(new SpeedLimits(100000, 200000, 50000, 60000) { UploadOff = true }, limits);
    }

    [Fact]
    public async Task ANewSessionIdIsAdoptedAndThenReused()
    {
        var server = new TransmissionRpc();
        using var client = server.Connect();

        await client.GetLimitsAsync(CancellationToken.None);
        await client.GetLimitsAsync(CancellationToken.None);
        Assert.Equal(3, server.Requests);

        server.SessionId = "second";
        await client.GetLimitsAsync(CancellationToken.None);
        Assert.Equal(5, server.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARepeatedOrUnexplainedConflictFailsInsteadOfLooping(bool sendsId)
    {
        var requests = 0;
        using var client = new TransmissionClient(Options(), new StubHandler((_, _) =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.Conflict);
            if (sendsId) { response.Headers.Add(SessionHeader, "id-" + requests); }
            return response;
        }));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetLimitsAsync(CancellationToken.None));
        Assert.Equal(sendsId ? 2 : 1, requests);
    }

    [Theory]
    [InlineData("user", "pässword", "user:pässword")]
    [InlineData("", "secret", ":secret")]
    [InlineData("", "", null)]
    public async Task CredentialsAreSentAsBasicAuthenticationWhenGiven(string username, string password, string? expected)
    {
        using var client = new TransmissionClient(Options(username: username, password: password), new StubHandler((request, _) =>
        {
            var header = request.Headers.Authorization;
            Assert.Equal(expected, header == null ? null : Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter!)));
            Assert.True(header == null || header.Scheme == "Basic");
            return new(HttpStatusCode.Unauthorized);
        }));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetLimitsAsync(CancellationToken.None));
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
    }

    [Theory]
    [InlineData("http://example.test:9091", "/transmission/rpc")]
    [InlineData("http://example.test:9091/transmission", "/transmission/rpc")]
    [InlineData("http://example.test:9091/transmission/web/", "/transmission/rpc")]
    [InlineData("http://example.test:9091/transmission/rpc", "/transmission/rpc")]
    [InlineData("https://example.test/torrents/", "/torrents/transmission/rpc")]
    [InlineData("https://example.test/custom/rpc", "/custom/rpc")]
    public async Task FindsTheRpcPathFromAnyOfTheServersAddresses(string url, string expected)
    {
        string? path = null;
        using var client = new TransmissionClient(Options(url), new StubHandler((request, _) =>
        {
            path = request.RequestUri!.AbsolutePath;
            return new(HttpStatusCode.NotFound);
        }));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetLimitsAsync(CancellationToken.None));
        Assert.Equal(expected, path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapsAreSwitchedOnInWholeKilobytesAndDownloadsOnlyWhenIncluded(bool includeDownload)
    {
        var server = new TransmissionRpc();
        var before = server.Settings.DeepClone();
        using var client = server.Connect();

        await client.SetLimitsAsync(new(1024, 2560, 1024, 2560), includeDownload, CancellationToken.None);

        AssertSettings(server, 1, true, 1);
        if (includeDownload)
        {
            Assert.Equal(2, server.Settings["speed-limit-down"]!.GetValue<long>());
            Assert.True(server.Settings["speed-limit-down-enabled"]!.GetValue<bool>());
            Assert.Equal(2, server.Settings["alt-speed-down"]!.GetValue<long>());
        }
        else
        {
            foreach (var name in new[] { "speed-limit-down", "speed-limit-down-enabled", "alt-speed-down" })
            {
                Assert.Equal(before[name]!.ToJsonString(), server.Settings[name]!.ToJsonString());
            }
        }
    }

    // Zero blocks all transfer in Transmission, so it must come back as zero and switched on.
    [Theory]
    [InlineData(100, false)]
    [InlineData(0, true)]
    [InlineData(750, true)]
    public async Task ThrottlingRestoresExactlyWhatWasSet(long upload, bool enabled)
    {
        var server = new TransmissionRpc();
        server.Settings["speed-limit-up"] = upload;
        server.Settings["speed-limit-up-enabled"] = enabled;
        var original = server.Settings.ToJsonString();
        var directory = Directory.CreateTempSubdirectory("torrent-transmission-").FullName;
        try
        {
            var store = new LimitRecoveryStore(Path.Join(directory, "limits.json"));
            using (var crashed = new LimitController(server, store))
            {
                await crashed.ApplyAsync(Options(), new(1024000, 2048000), CancellationToken.None);
                AssertSettings(server, 1024, true, 1024);
            }

            using var restarted = new LimitController(server, store);
            await restarted.RestoreAsync(Options(), CancellationToken.None);
            Assert.Equal(original, server.Settings.ToJsonString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task AcceptsTheFractionalLimitsOf410()
    {
        var server = new TransmissionRpc();
        server.Settings["speed-limit-up"] = 100.0;
        server.Settings["alt-speed-up"] = 49.999999;
        using var client = server.Connect();

        var limits = await client.GetLimitsAsync(CancellationToken.None);

        Assert.Equal((100000, 50000), (limits.Upload, limits.AlternativeUpload));
    }

    [Theory]
    [InlineData("speed-limit-up", "\"100\"")]
    [InlineData("speed-limit-down", "-1")]
    [InlineData("alt-speed-up", null)]
    [InlineData("speed-limit-up-enabled", "1")]
    [InlineData("speed-limit-down-enabled", null)]
    public async Task MalformedLimitsCannotBecomeASnapshot(string name, string? value)
    {
        var server = new TransmissionRpc();
        server.Settings.Remove(name);
        if (value != null) { server.Settings[name] = JsonNode.Parse(value); }
        using var client = server.Connect();

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLimitsAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("{\"result\":\"private detail\"}", "Transmission rejected the request.")]
    [InlineData("{\"result\":1}", "Transmission rejected the request.")]
    [InlineData("{}", "Transmission rejected the request.")]
    [InlineData("{\"result\":\"success\"}", "Transmission returned an invalid speed limit.")]
    [InlineData("<html></html>", "Transmission did not answer at this Web UI URL. Check the URL and the selected client.")]
    public async Task UnusableAnswersFailWithoutRepeatingTheServersText(string response, string expected)
    {
        using var client = new TransmissionClient(Options(), new StubHandler((_, _) => StubHandler.Json(response)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLimitsAsync(CancellationToken.None));

        Assert.Equal(expected, error.Message);
    }

    private static void AssertSettings(TransmissionRpc server, long upload, bool enabled, long alternative)
    {
        Assert.Equal(upload, server.Settings["speed-limit-up"]!.GetValue<long>());
        Assert.Equal(enabled, server.Settings["speed-limit-up-enabled"]!.GetValue<bool>());
        Assert.Equal(alternative, server.Settings["alt-speed-up"]!.GetValue<long>());
    }

    private sealed class TransmissionRpc : ITorrentClientFactory
    {
        public string SessionId { get; set; } = "first";
        public int Requests { get; private set; }

        public JsonObject Settings { get; } = new()
        {
            ["speed-limit-up"] = 100L,
            ["speed-limit-up-enabled"] = false,
            ["alt-speed-up"] = 50L,
            ["speed-limit-down"] = 200L,
            ["speed-limit-down-enabled"] = true,
            ["alt-speed-down"] = 60L
        };

        public TransmissionClient Connect() => new(Options(), new StubHandler(Respond));
        public ITorrentClient Create(ConnectionOptions options) => Connect();

        private HttpResponseMessage Respond(HttpRequestMessage request, JsonElement body)
        {
            Requests++;
            if (!request.Headers.TryGetValues(SessionHeader, out var ids) || ids.Single() != SessionId)
            {
                var conflict = new HttpResponseMessage(HttpStatusCode.Conflict);
                conflict.Headers.Add(SessionHeader, SessionId);
                return conflict;
            }

            var arguments = JsonNode.Parse(body.GetProperty("arguments").GetRawText())!;
            if (body.GetProperty("method").GetString() == "session-get")
            {
                var values = arguments["fields"]!.AsArray().Select(field => field!.GetValue<string>())
                    .Where(Settings.ContainsKey).Select(field => KeyValuePair.Create(field, Settings[field]?.DeepClone()));
                return StubHandler.Json(new JsonObject { ["result"] = "success", ["arguments"] = new JsonObject(values) }.ToJsonString());
            }

            Assert.Equal("session-set", body.GetProperty("method").GetString());
            foreach (var (name, value) in arguments.AsObject())
            {
                Assert.True(Settings.ContainsKey(name));
                Settings[name] = value!.DeepClone();
            }

            return StubHandler.Json("{\"result\":\"success\",\"arguments\":{}}");
        }
    }
}
