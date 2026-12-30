using Jellyfin.Plugin.TorrentThrottle.Clients;
using Jellyfin.Plugin.TorrentThrottle.Throttling;

namespace Jellyfin.Plugin.TorrentThrottle.Tests;

public class LimitControllerTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "torrent-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeClient _client = new();
    private readonly ConnectionOptions _connection = new("http://localhost:8080/qbit", "admin", "secret", "");
    private LimitRecoveryStore Store => new(Path.Combine(_directory, "limits.json"));
    private LimitController Controller() => new(new FakeFactory(_client), Store);

    [Fact]
    public async Task PreservesBothProfilesAndDoesNotTouchUnmanagedDownloads()
    {
        using var controller = Controller();
        await controller.ApplyAsync(_connection, new(10240, null), CancellationToken.None);
        Assert.Equal(new SpeedLimits(10240, 2000, 10240, 4000), _client.Current);
        await controller.RestoreAsync(_connection, CancellationToken.None);
        Assert.Equal(new SpeedLimits(0, 2000, 3000, 4000), _client.Current);
        Assert.Null(Store.Load());
    }

    [Fact]
    public async Task RepeatedDesiredCapsDoNotWriteAgain()
    {
        using var controller = Controller();
        await controller.ApplyAsync(_connection, new(10240, null), CancellationToken.None);
        await controller.ApplyAsync(_connection, new(10240, null), CancellationToken.None);
        Assert.Single(_client.Writes);
    }

    [Fact]
    public async Task CrashRecoveryRetainsOriginalLimitsInsteadOfCapturingReducedOnes()
    {
        using (var first = Controller())
        {
            await first.ApplyAsync(_connection, new(1024, 2048), CancellationToken.None);
        }

        using var next = Controller();
        await next.ApplyAsync(_connection, new(4096, 4096), CancellationToken.None);
        await next.RestoreAsync(_connection, CancellationToken.None);
        Assert.Equal(new SpeedLimits(0, 2000, 3000, 4000), _client.Current);
    }

    [Fact]
    public async Task DisablingDownloadRestoresItsOriginalSettingsWhileUploadRemainsManaged()
    {
        using var controller = Controller();
        await controller.ApplyAsync(_connection, new(1024, 2048), CancellationToken.None);
        await controller.ApplyAsync(_connection, new(4096, null), CancellationToken.None);
        Assert.Equal(new SpeedLimits(4096, 2000, 4096, 4000), _client.Current);
        Assert.False(Store.Load()!.DownloadOwned);
    }

    [Fact]
    public async Task TakingDownloadOwnershipLaterCapturesTheThenCurrentLimits()
    {
        using var controller = Controller();
        await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        _client.Current = _client.Current with { Download = 9000, AlternativeDownload = 10000 };
        await controller.ApplyAsync(_connection, new(1024, 2048), CancellationToken.None);
        await controller.RestoreAsync(_connection, CancellationToken.None);
        Assert.Equal(new SpeedLimits(0, 9000, 3000, 10000), _client.Current);
    }

    [Fact]
    public async Task FailedMutationKeepsRecoveryAndIsRetried()
    {
        using var controller = Controller();
        _client.FailWrites = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None));
        Assert.NotNull(Store.Load());
        _client.FailWrites = false;
        await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        Assert.Equal(1024, _client.Current.Upload);
    }

    [Fact]
    public async Task FailedRestoreKeepsRecoveryUntilSuccessfulRetry()
    {
        using var controller = Controller();
        await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        _client.FailWrites = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => controller.RestoreAsync(_connection, CancellationToken.None));
        Assert.NotNull(Store.Load());
        _client.FailWrites = false;
        await controller.RestoreAsync(_connection, CancellationToken.None);
        Assert.Null(Store.Load());
    }

    [Fact]
    public async Task DifferentEndpointCannotConsumeAnotherServersRecovery()
    {
        using (var controller = Controller())
        {
            await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        }

        using var next = Controller();
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.ApplyAsync(new("http://other:8080", "", "", "key"), new(2048, null), CancellationToken.None));
        Assert.Single(_client.Writes);
    }

    [Fact]
    public async Task FailedSnapshotWriteMustPreventAllMutationsIncludingRetries()
    {
        Directory.CreateDirectory(_directory);
        var blockingFile = Path.Combine(_directory, "block");
        File.WriteAllText(blockingFile, "not a directory");
        using var controller = new LimitController(new FakeFactory(_client), new LimitRecoveryStore(Path.Combine(blockingFile, "limits.json")));
        await Assert.ThrowsAnyAsync<IOException>(() => controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None));
        await Assert.ThrowsAnyAsync<IOException>(() => controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None));
        Assert.Empty(_client.Writes);
    }

    [Fact]
    public async Task SwitchingEndpointAfterFailedInitialReadUsesNewClient()
    {
        var factory = new SwitchingFactory();
        using var controller = new LimitController(factory, Store);
        await Assert.ThrowsAsync<HttpRequestException>(() => controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None));
        var next = new ConnectionOptions("http://new-server:8080", "", "", "key");
        await controller.ApplyAsync(next, new(2048, null), CancellationToken.None);
        Assert.Equal(2, factory.Created);
        Assert.Equal(2048, factory.Working.Current.Upload);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovingRejectedForeignRecoveryUnblocksWithoutRestart(bool restoreFirst)
    {
        Store.Save(new LimitRecovery("http://old-server:8080/", new(100, 200, 300, 400), false));
        using var controller = Controller();
        if (restoreFirst)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => controller.RestoreAsync(_connection, CancellationToken.None));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None));
        }

        Assert.Empty(_client.Writes);
        Store.Clear();
        await controller.RestoreAsync(_connection, CancellationToken.None);
        await controller.ApplyAsync(_connection, new(2048, null), CancellationToken.None);
        Assert.Equal(2048, _client.Current.Upload);
        Assert.Equal(_connection.BaseUri.AbsoluteUri, Store.Load()!.Endpoint);
    }

    [Fact]
    public async Task RepairingRejectedRecoveryIsReadOnNextApply()
    {
        Store.Save(new LimitRecovery("http://old-server:8080/", new(100, 200, 300, 400), false));
        using var controller = Controller();
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None));
        var original = new SpeedLimits(1000, 2000, 3000, 4000);
        Store.Save(new LimitRecovery(_connection.BaseUri.AbsoluteUri, original, true));
        await controller.ApplyAsync(_connection, new(2048, 4096), CancellationToken.None);
        await controller.RestoreAsync(_connection, CancellationToken.None);
        Assert.Equal(original, _client.Current);
    }

    [Fact]
    public async Task SwitchingAwayFromAnUnreachableServerNamesItUntilTheRecordIsRemoved()
    {
        var replacement = new FakeClient();
        using var controller = new LimitController(new UrlFactory(_client, replacement), Store);
        await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        _client.FailWrites = true;
        var next = new ConnectionOptions("http://new-server:8080", "", "", "key");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => controller.ApplyAsync(next, new(2048, null), CancellationToken.None));
        Assert.Contains("previous Web UI URL", error.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.ApplyAsync(next, new(2048, null), CancellationToken.None));
        Assert.Empty(replacement.Writes);

        Store.Clear();
        await controller.ApplyAsync(next, new(2048, null), CancellationToken.None);
        Assert.Equal(2048, replacement.Current.Upload);
        Assert.Equal(next.BaseUri.AbsoluteUri, Store.Load()!.Endpoint);
    }

    [Fact]
    public async Task ReachableServerIsRestoredFromMemoryEvenIfTheRecordWasRemoved()
    {
        var original = _client.Current;
        using var controller = Controller();
        await controller.ApplyAsync(_connection, new(1024, 2048), CancellationToken.None);
        Store.Clear();
        await controller.RestoreAsync(_connection, CancellationToken.None);
        Assert.Equal(original, _client.Current);
    }

    [Fact]
    public async Task UnreachableServerKeepsItsRecoveryUntilTheRecordIsRemoved()
    {
        using var controller = Controller();
        await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        _client.FailWrites = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => controller.RestoreAsync(_connection, CancellationToken.None));
        Assert.NotNull(Store.Load());

        Store.Clear();
        await controller.RestoreAsync(_connection, CancellationToken.None);
        _client.FailWrites = false;
        await controller.RestoreAsync(_connection, CancellationToken.None);
        Assert.Single(_client.Writes);
    }

    // A new password on the same server is the same server: its saved limits are still the
    // ones to restore, not whatever the reduced caps read as now.
    [Fact]
    public async Task ApplyingWithRotatedCredentialsReconnectsAndKeepsTheSavedLimits()
    {
        var factory = new CountingFactory(_client);
        using var controller = new LimitController(factory, Store);
        var rotated = new ConnectionOptions("http://localhost:8080/qbit", "admin", "rotated", "");

        await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        await controller.ApplyAsync(rotated, new(1024, null), CancellationToken.None);
        await controller.RestoreAsync(rotated, CancellationToken.None);

        Assert.Equal(2, factory.Created);
        Assert.Equal(1, _client.Reads);
        Assert.Equal(2, _client.Writes.Count(write => write.Upload == 1024));
        Assert.Equal(new SpeedLimits(0, 2000, 3000, 4000), _client.Current);
    }

    [Fact]
    public async Task RestoringWithRotatedCredentialsReconnectsFirst()
    {
        var factory = new CountingFactory(_client);
        using var controller = new LimitController(factory, Store);

        await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        await controller.RestoreAsync(new ConnectionOptions("http://localhost:8080/qbit", "admin", "rotated", ""), CancellationToken.None);

        Assert.Equal(2, factory.Created);
        Assert.Equal(new SpeedLimits(0, 2000, 3000, 4000), _client.Current);
        Assert.Null(Store.Load());
    }

    // After a restart the saved record is the only copy of the original limits, so it is kept
    // until the server it belongs to can be reached.
    [Fact]
    public async Task ASavedRecordCannotBeRestoredWithoutAConnection()
    {
        using (var before = Controller())
        {
            await before.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        }

        using var after = Controller();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => after.RestoreAsync(null, CancellationToken.None));

        Assert.Contains("Connect to the saved Web UI URL", error.Message, StringComparison.Ordinal);
        Assert.NotNull(Store.Load());
    }

    // The old client is gone before the new one exists, so a reconnection that fails leaves
    // reduced limits on the server and no client to undo them with. They must still be undone
    // once a connection is available again.
    [Fact]
    public async Task AFailedReconnectionKeepsTheSavedLimitsForTheNextConnection()
    {
        var factory = new FailingSecondFactory(_client);
        using var controller = new LimitController(factory, Store);
        var rotated = new ConnectionOptions("http://localhost:8080/qbit", "admin", "rotated", "");
        await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        await Assert.ThrowsAsync<HttpRequestException>(() => controller.ApplyAsync(rotated, new(1024, null), CancellationToken.None));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => controller.RestoreAsync(null, CancellationToken.None));
        Assert.Contains("Connect to the saved Web UI URL", error.Message, StringComparison.Ordinal);
        Assert.NotNull(Store.Load());

        await controller.RestoreAsync(rotated, CancellationToken.None);
        Assert.Equal(new SpeedLimits(0, 2000, 3000, 4000), _client.Current);
        Assert.Null(Store.Load());
    }

    // Two clients can answer at one address, one after the other. The new one must not be given the
    // old one's limits.
    [Fact]
    public async Task ChangingTheClientAtTheSameUrlRestoresThePreviousClientFirst()
    {
        var replacement = new FakeClient { Current = new(500, 600, 0, 0) };
        using var controller = new LimitController(new TypeFactory(_client, replacement), Store);
        var deluge = new ConnectionOptions("http://localhost:8080/qbit", "admin", "secret", "", TorrentClientType.Deluge);

        await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        await controller.ApplyAsync(deluge, new(2048, null), CancellationToken.None);

        Assert.Equal(new SpeedLimits(0, 2000, 3000, 4000), _client.Current);
        Assert.Equal(2048, replacement.Current.Upload);
        Assert.Equal(TorrentClientType.Deluge, Store.Load()!.Client);
        Assert.Equal(500, Store.Load()!.Original.Upload);
    }

    [Fact]
    public async Task AnotherClientAtTheSameUrlCannotConsumeTheSavedRecord()
    {
        using (var before = Controller())
        {
            await before.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        }

        using var after = Controller();
        var deluge = new ConnectionOptions("http://localhost:8080/qbit", "admin", "secret", "", TorrentClientType.Deluge);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => after.RestoreAsync(deluge, CancellationToken.None));

        Assert.Contains("different torrent client", error.Message, StringComparison.Ordinal);
        Assert.Single(_client.Writes);
        Assert.NotNull(Store.Load());
    }

    [Fact]
    public async Task ARecordSavedBeforeClientsCouldBeChosenIsRestoredToQBittorrent()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "limits.json"),
            "{\"Endpoint\":\"http://localhost:8080/qbit/\",\"Original\":{\"Upload\":1,\"Download\":2,\"AlternativeUpload\":3,\"AlternativeDownload\":4},\"DownloadOwned\":true}");
        using var controller = Controller();

        await controller.RestoreAsync(_connection, CancellationToken.None);

        Assert.Equal(new SpeedLimits(1, 2, 3, 4), _client.Current);
        Assert.Null(Store.Load());
    }

    [Fact]
    public async Task LimitsThatWereSwitchedOffAreSwitchedOffAgain()
    {
        var original = new SpeedLimits(100000, 200000, 50000, 60000) { UploadOff = true, DownloadOff = true };
        _client.Current = original;
        using var controller = Controller();

        await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        Assert.False(_client.Current.UploadOff);
        Assert.True(_client.Current.DownloadOff);
        await controller.ApplyAsync(_connection, new(1024, 2048), CancellationToken.None);
        Assert.False(_client.Current.DownloadOff);
        await controller.ApplyAsync(_connection, new(1024, null), CancellationToken.None);
        Assert.True(_client.Current.DownloadOff);
        Assert.Equal(200000, _client.Current.Download);

        await controller.RestoreAsync(_connection, CancellationToken.None);
        Assert.Equal(original, _client.Current);
    }

    private sealed class TypeFactory(FakeClient current, FakeClient replacement) : ITorrentClientFactory
    {
        public ITorrentClient Create(ConnectionOptions options) => options.Client == TorrentClientType.Deluge ? replacement : current;
    }

    private sealed class FailingSecondFactory(FakeClient client) : ITorrentClientFactory
    {
        private int _created;

        public ITorrentClient Create(ConnectionOptions options) => ++_created == 2 ? throw new HttpRequestException("offline") : client;
    }

    private sealed class CountingFactory(FakeClient client) : ITorrentClientFactory
    {
        public int Created { get; private set; }

        public ITorrentClient Create(ConnectionOptions options)
        {
            Created++;
            return client;
        }
    }

    private sealed class UrlFactory(FakeClient current, FakeClient replacement) : ITorrentClientFactory
    {
        public ITorrentClient Create(ConnectionOptions options) => options.BaseUri.Host == "new-server" ? replacement : current;
    }

    private sealed class SwitchingFactory : ITorrentClientFactory
    {
        public int Created { get; private set; }
        public FakeClient Working { get; } = new();
        public ITorrentClient Create(ConnectionOptions options) => ++Created == 1 ? new UnreachableClient() : Working;
    }

    private sealed class UnreachableClient : ITorrentClient
    {
        public Task<SpeedLimits> GetLimitsAsync(CancellationToken cancellationToken) => throw new HttpRequestException("offline");
        public Task SetLimitsAsync(SpeedLimits limits, bool includeDownload, CancellationToken cancellationToken) => throw new InvalidOperationException("Wrong server!");
        public void Dispose() { }
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, true); }
    }

    internal sealed class FakeFactory(FakeClient client) : ITorrentClientFactory
    {
        public ITorrentClient Create(ConnectionOptions options) => client;
    }

    internal sealed class FakeClient : ITorrentClient
    {
        public SpeedLimits Current { get; set; } = new(0, 2000, 3000, 4000);
        public List<SpeedLimits> Writes { get; } = new();
        public bool FailWrites { get; set; }
        public int Reads { get; private set; }
        public Task<SpeedLimits> GetLimitsAsync(CancellationToken cancellationToken)
        {
            Reads++;
            return Task.FromResult(Current);
        }
        public Task SetLimitsAsync(SpeedLimits limits, bool includeDownload, CancellationToken cancellationToken)
        {
            if (FailWrites) { throw new HttpRequestException("offline"); }
            Current = includeDownload ? limits : limits with { Download = Current.Download, AlternativeDownload = Current.AlternativeDownload, DownloadOff = Current.DownloadOff };
            Writes.Add(Current);
            return Task.CompletedTask;
        }
        public void Dispose() { }
    }
}
