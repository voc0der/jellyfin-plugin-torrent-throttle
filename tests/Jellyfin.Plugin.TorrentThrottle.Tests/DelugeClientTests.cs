using System.Net;
using System.Text.Json;
using Jellyfin.Plugin.TorrentThrottle.Clients;
using Jellyfin.Plugin.TorrentThrottle.Throttling;

namespace Jellyfin.Plugin.TorrentThrottle.Tests;

public class DelugeClientTests
{
    private const string OneHost = "[[\"host-id\",\"127.0.0.1\",58846,\"localclient\"]]";
    private static readonly ConnectionOptions Options = new("http://example.test/deluge", "ignored", "secret", "", TorrentClientType.Deluge);

    [Fact]
    public async Task SignsInWithThePasswordAloneAndReadsFractionalLimits()
    {
        var server = new DelugeWeb { Upload = 33.3, Download = -1 };
        using var client = server.Connect();

        var limits = await client.GetLimitsAsync(CancellationToken.None);

        Assert.Equal(new SpeedLimits(34099, -1024, 0, 0), limits);
        Assert.Equal(["web.connected", "auth.login", "web.connected", "core.get_config_values"], server.Calls);
    }

    [Fact]
    public async Task RequestsGoToTheJsonPathWithAPlainContentType()
    {
        using var client = new DelugeClient(Options, new StubHandler((request, _) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("http://example.test/deluge/json", request.RequestUri!.AbsoluteUri);
            Assert.Equal("application/json", request.Content!.Headers.ContentType!.ToString());
            return new(HttpStatusCode.NotFound);
        }));

        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetLimitsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task AnExpiredSessionSignsInAgain()
    {
        var server = new DelugeWeb();
        using var client = server.Connect();
        await client.GetLimitsAsync(CancellationToken.None);
        server.SignedIn = false;

        await client.SetLimitsAsync(new(2048, 0, 0, 0), false, CancellationToken.None);

        Assert.Equal(2, server.Upload);
        Assert.Equal(2, server.Calls.Count(call => call == "auth.login"));
    }

    [Fact]
    public async Task AWrongPasswordIsTriedOnce()
    {
        var server = new DelugeWeb { Password = "other" };
        using var client = server.Connect();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLimitsAsync(CancellationToken.None));

        Assert.Equal("Deluge rejected the password.", error.Message);
        Assert.Equal(1, server.Calls.Count(call => call == "auth.login"));
    }

    [Fact]
    public async Task ASessionThatIsNeverAcceptedFailsInsteadOfLooping()
    {
        var logins = 0;
        using var client = new DelugeClient(Options, new StubHandler((_, body) =>
        {
            if (body.GetProperty("method").GetString() != "auth.login") { return DelugeWeb.Failure(1); }
            logins++;
            return DelugeWeb.Result("true");
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLimitsAsync(CancellationToken.None));
        Assert.Equal(1, logins);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DownloadsAreSetOnlyWhenIncluded(bool includeDownload)
    {
        var server = new DelugeWeb { Upload = 10, Download = 20 };
        using var client = server.Connect();

        await client.SetLimitsAsync(new(1024, 1536, 0, 0), includeDownload, CancellationToken.None);

        Assert.Equal(1, server.Upload);
        Assert.Equal(includeDownload ? 1.5 : 20, server.Download);
    }

    [Theory]
    [InlineData(-1, -1)]
    [InlineData(0, 0)]
    [InlineData(33.3, 512.25)]
    public async Task ThrottlingRestoresExactlyWhatWasSet(double upload, double download)
    {
        var server = new DelugeWeb { Upload = upload, Download = download };
        var directory = Directory.CreateTempSubdirectory("torrent-deluge-").FullName;
        try
        {
            using var controller = new LimitController(server, new LimitRecoveryStore(Path.Join(directory, "limits.json")));
            await controller.ApplyAsync(Options, new(10240, 20480), CancellationToken.None);
            Assert.Equal((10, 20), (server.Upload, server.Download));

            await controller.RestoreAsync(Options, CancellationToken.None);
            Assert.Equal((upload, download), (server.Upload, server.Download));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ADisconnectedWebUiIsConnectedToItsOnlyDaemon()
    {
        var server = new DelugeWeb { Connected = false };
        using var client = server.Connect();

        await client.GetLimitsAsync(CancellationToken.None);

        Assert.Equal("host-id", server.ConnectedHost);
    }

    [Theory]
    [InlineData("[]", true)]
    [InlineData("null", true)]
    [InlineData("[[\"a\",\"127.0.0.1\",58846,\"\"],[\"b\",\"10.0.0.2\",58846,\"\"]]", true)]
    [InlineData(OneHost, false)]
    public async Task WithoutOneReachableDaemonTheUserIsAskedToConnectIt(string hosts, bool daemonRunning)
    {
        var server = new DelugeWeb { Connected = false, Hosts = hosts, DaemonRunning = daemonRunning };
        using var client = server.Connect();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.SetLimitsAsync(new(1024, 0, 0, 0), false, CancellationToken.None));

        Assert.Contains("Connection Manager", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("core.set_config", server.Calls);
    }

    [Theory]
    [InlineData("{\"result\":null,\"error\":{\"message\":\"private detail\",\"code\":2},\"id\":1}")]
    [InlineData("{\"result\":null,\"error\":{\"message\":\"private detail\"},\"id\":1}")]
    [InlineData("{\"result\":null,\"error\":\"private detail\",\"id\":1}")]
    public async Task ReportedErrorsFailWithoutRepeatingTheServersText(string response)
    {
        using var client = new DelugeClient(Options, new StubHandler((_, _) => StubHandler.Json(response)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLimitsAsync(CancellationToken.None));

        Assert.DoesNotContain("private", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<html>Sign in</html>")]
    [InlineData("")]
    [InlineData("[]")]
    public async Task AnotherApplicationAtTheUrlIsNamedAsTheProblem(string response)
    {
        using var client = new DelugeClient(Options, new StubHandler((_, _) => StubHandler.Json(response)));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLimitsAsync(CancellationToken.None));

        Assert.StartsWith("Deluge did not answer", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{\"max_upload_speed\":1}")]
    [InlineData("{\"max_upload_speed\":\"1\",\"max_download_speed\":1}")]
    public async Task MalformedLimitsCannotBecomeASnapshot(string values)
    {
        using var client = new DelugeClient(Options, new StubHandler((_, body) =>
            DelugeWeb.Result(body.GetProperty("method").GetString() == "web.connected" ? "true" : values)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetLimitsAsync(CancellationToken.None));
    }

    private sealed class DelugeWeb : ITorrentClientFactory
    {
        public string Password { get; init; } = "secret";
        public string Hosts { get; init; } = OneHost;
        public bool DaemonRunning { get; init; } = true;
        public bool Connected { get; set; } = true;
        public bool SignedIn { get; set; }
        public string? ConnectedHost { get; private set; }
        public double Upload { get; set; } = -1;
        public double Download { get; set; } = -1;
        public List<string> Calls { get; } = [];

        public DelugeClient Connect() => new(Options, new StubHandler(Respond));
        public ITorrentClient Create(ConnectionOptions options) => Connect();

        public static HttpResponseMessage Result(string value) => StubHandler.Json($"{{\"result\":{value},\"error\":null,\"id\":1}}");
        public static HttpResponseMessage Failure(int code) => StubHandler.Json($"{{\"result\":null,\"error\":{{\"message\":\"\",\"code\":{code}}},\"id\":1}}");

        private HttpResponseMessage Respond(HttpRequestMessage request, JsonElement body)
        {
            var method = body.GetProperty("method").GetString()!;
            var parameters = body.GetProperty("params");
            Calls.Add(method);
            if (method == "auth.login")
            {
                SignedIn = parameters[0].GetString() == Password;
                return Result(SignedIn ? "true" : "false");
            }

            if (!SignedIn) { return Failure(1); }
            switch (method)
            {
                case "web.connected":
                    return Result(Connected ? "true" : "false");
                case "web.get_hosts":
                    return Result(Hosts);
                case "web.connect":
                    ConnectedHost = parameters[0].GetString();
                    Connected = DaemonRunning;
                    return Result("null");
                case "core.get_config_values":
                    Assert.Equal(["max_upload_speed", "max_download_speed"], parameters[0].EnumerateArray().Select(key => key.GetString()));
                    return Result(JsonSerializer.Serialize(new { max_upload_speed = Upload, max_download_speed = Download }));
                case "core.set_config":
                    foreach (var setting in parameters[0].EnumerateObject())
                    {
                        if (setting.Name == "max_upload_speed") { Upload = setting.Value.GetDouble(); }
                        else if (setting.Name == "max_download_speed") { Download = setting.Value.GetDouble(); }
                        else { return Failure(3); }
                    }

                    return Result("null");
                default:
                    return Failure(2);
            }
        }
    }
}
