using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.TorrentThrottle.Clients;

// Saved by name in the configuration and the recovery file. qBittorrent stays the default, for
// files written before there was a choice.
[JsonConverter(typeof(JsonStringEnumConverter<TorrentClientType>))]
public enum TorrentClientType
{
    QBittorrent,
    Deluge,
    Transmission
}
