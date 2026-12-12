using Jellyfin.Plugin.TorrentThrottle.Clients;
using Jellyfin.Plugin.TorrentThrottle.Throttling;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.TorrentThrottle.Tests;

[Collection("Plugin instance")]
public sealed class PluginTests : IDisposable
{
    private readonly Plugin? _previous = Plugin.Instance;
    private readonly string _directory = Directory.CreateTempSubdirectory("torrent-throttle-plugin-").FullName;

    public void Dispose()
    {
        typeof(Plugin).GetProperty(nameof(Plugin.Instance))!.SetValue(null, _previous);
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void Identity_IsTheCatalogueIdentity()
    {
        var plugin = new Plugin(new TestApplicationPaths(_directory), new Serializer());

        Assert.Equal(Plugin.PluginId, plugin.Id);
        Assert.Equal("Torrent Throttle", plugin.Name);
        Assert.False(string.IsNullOrWhiteSpace(plugin.Description));
        Assert.Same(plugin, Plugin.Instance);
    }

    [Fact]
    public void TheConfigurationPage_IsEmbedded()
    {
        var plugin = new Plugin(new TestApplicationPaths(_directory), new Serializer());

        var page = Assert.Single(plugin.GetPages());

        Assert.Equal("Torrent Throttle", page.Name);
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(page.EmbeddedResourcePath);
        Assert.NotNull(stream);
    }

    // The limit controller and the status the API reports are only meaningful as one
    // instance each: a second controller would restore limits the first one set.
    [Fact]
    public void RegisterServices_RegistersOneOfEachServiceAndTheMonitor()
    {
        var services = new ServiceCollection();

        new PluginServiceRegistrator().RegisterServices(services, null!);

        foreach (var type in new[] { typeof(ITorrentClientFactory), typeof(LimitRecoveryStore), typeof(LimitController), typeof(ThrottleStatus) })
        {
            Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, service => service.ServiceType == type).Lifetime);
        }

        Assert.Equal(typeof(PlaybackMonitor), Assert.Single(services, service => service.ServiceType == typeof(IHostedService)).ImplementationType);
    }

    private sealed class Serializer : IXmlSerializer
    {
        public void SerializeToFile(object obj, string file) { }
        public object DeserializeFromFile(Type type, string file) => throw new NotSupportedException();
        public object DeserializeFromStream(Type type, Stream stream) => throw new NotSupportedException();
        public object DeserializeFromBytes(Type type, byte[] buffer) => throw new NotSupportedException();
        public void SerializeToStream(object obj, Stream stream) => throw new NotSupportedException();
    }
}
