namespace Jellyfin.Plugin.TorrentThrottle.Clients;

// Values are bytes per second. A saved value is only ever given back to the client that reported
// it, so it keeps that client's meaning of unlimited; calculated caps are always positive.
public sealed record SpeedLimits(long Upload, long Download, long AlternativeUpload, long AlternativeDownload)
{
    // Transmission remembers a limit's value while the limit itself is switched off.
    public bool UploadOff { get; init; }
    public bool DownloadOff { get; init; }
}

public sealed record DesiredLimits(long Upload, long? Download);

public interface ITorrentClient : IDisposable
{
    Task<SpeedLimits> GetLimitsAsync(CancellationToken cancellationToken);

    // Leaves the download limits alone unless includeDownload is set. A client without
    // alternative limits ignores those values.
    Task SetLimitsAsync(SpeedLimits limits, bool includeDownload, CancellationToken cancellationToken);
}

public interface ITorrentClientFactory
{
    ITorrentClient Create(ConnectionOptions options);
}

public sealed class TorrentClientFactory : ITorrentClientFactory
{
    public ITorrentClient Create(ConnectionOptions options) => options.Client switch
    {
        TorrentClientType.QBittorrent => new QBittorrentClient(options),
        TorrentClientType.Deluge => new DelugeClient(options),
        TorrentClientType.Transmission => new TransmissionClient(options),
        _ => throw new ArgumentException("Choose a supported torrent client.")
    };
}
