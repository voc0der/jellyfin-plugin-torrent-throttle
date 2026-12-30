<p align="center">
  <img src="icon.png" alt="jellyfin-plugin-torrent-throttle icon" width="180" />
</p>

# Jellyfin Torrent Throttle

<p align="center">
  <a href="https://github.com/voc0der/jellyfin-plugin-torrent-throttle">
    <img src="https://img.shields.io/badge/since-10%2F13%2F2026-2563EB?style=flat-square&logo=github&logoColor=white" alt="Since" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-torrent-throttle/releases/latest">
    <img src="https://img.shields.io/github/v/release/voc0der/jellyfin-plugin-torrent-throttle?label=&style=flat-square&logo=github" alt="Release" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-torrent-throttle/blob/main/manifest.json">
    <img src="https://img.shields.io/badge/dynamic/regex?url=https%3A%2F%2Fraw.githubusercontent.com%2Fvoc0der%2Fjellyfin-plugin-torrent-throttle%2Fmain%2Fmanifest.json&search=%22targetAbi%22%3A%5Cs*%22(%5Cd%2B%5C.%5Cd%2B)&replace=%241%2B&label=jellyfin&color=AA5CC3&style=flat-square&logo=jellyfin" alt="Jellyfin Version" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-torrent-throttle/tree/main/tests">
    <img src="https://img.shields.io/badge/coverage-100%25-brightgreen?style=flat-square&logo=dotnet" alt="Coverage" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-torrent-throttle/actions/workflows/codeql.yml">
    <img src="https://img.shields.io/github/actions/workflow/status/voc0der/jellyfin-plugin-torrent-throttle/codeql.yml?branch=main&label=codeql&style=flat-square&logo=githubactions" alt="CodeQL" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-torrent-throttle/issues">
    <img src="https://img.shields.io/github/issues/voc0der/jellyfin-plugin-torrent-throttle?color=DAA520&style=flat-square&logo=github" alt="Issues" />
  </a>
  <a href="LICENSE">
    <img src="https://img.shields.io/github/license/voc0der/jellyfin-plugin-torrent-throttle?label=&color=97CA00&style=flat-square&logo=opensourceinitiative" alt="License" />
  </a>
</p>

A Jellyfin plugin that keeps remote streams smooth by lowering the speed limits of qBittorrent, Deluge or Transmission while people are watching away from home. It subtracts the combined bitrate of active remote streams from your torrent upload cap, and optionally your download cap, then returns to your configured caps when playback stops and restores the previous limits when disabled.

<p align="center">
  <img src="docs/images/torrent-throttle-settings.png" alt="Torrent Throttle plugin configuration screen in Jellyfin" width="880" />
</p>
<p align="center">
  <em>Configuration page inside the Jellyfin dashboard</em>
</p>

## Features

- Reacts to playback start, pause, resume and stop; no polling
- Reserves bandwidth only for remote streams; LAN playback is ignored using Jellyfin's network settings
- Concurrent streams share one budget, with configurable headroom
- Waits 5 seconds (configurable) before throttling, so brief starts and skips don't touch your limits
- Optional download throttling using the same reservation
- Works with qBittorrent, Deluge (through its Web UI) and Transmission
- Restores your original limits when disabled or when Jellyfin shuts down, and recovers them after a crash
- Test connection button and live status in the settings page

## Installation

### From Plugin Repository

1. In Jellyfin, go to **Dashboard > Plugins > Repositories**
2. Add: `https://raw.githubusercontent.com/voc0der/jellyfin-plugin-torrent-throttle/main/manifest.json`
3. Install **Torrent Throttle** from the catalog

> [!NOTE]
> Full repository of this author's plugins: [voc0der/jellyfin-plugins](https://github.com/voc0der/jellyfin-plugins).

### Manual

1. Download the latest release ZIP
2. Extract to your Jellyfin plugins directory
3. Restart Jellyfin

#### Building from source

```bash
dotnet build --configuration Release
```

## Configuration

Go to **Dashboard > Plugins > Torrent Throttle**:

- **Client** — qBittorrent, Deluge or Transmission; the connection fields change to match
- **Web UI URL** — the client's Web UI as reached from the Jellyfin server or container, e.g. `http://192.168.1.20:8080`. HTTPS certificates are verified, except on private and loopback addresses (e.g. `https://172.30.12.103`), where self-signed certificates are accepted
- **Sign-in** — depends on the client:

  | Client | Default port | Sign-in |
  | --- | --- | --- |
  | qBittorrent | 8080 | Username and password, or an API key (5.2+), which takes precedence |
  | Deluge | 8112 | Web UI password |
  | Transmission | 9091 | Username and password, if RPC authentication is on |

- **Maximum torrent upload** — your normal upload cap in KiB/s, applied while nobody is streaming remotely (default: 1024)
- **Also throttle downloads** / **Maximum torrent download** — subtract the same reservation from the download cap (default: off)
- **Playback settling time** — seconds to wait before a new or resumed stream counts (default: 5)
- **Extra bandwidth reservation** — headroom added to stream bitrates (default: 10%)
- **Fallback stream bitrate** — used when a stream's bitrate is unknown (default: 20 Mbps)

While enabled, the plugin owns the client's global speed limits, including the alternative limits in qBittorrent and Transmission. Disable it before changing those limits in the client, and before uninstalling, so your originals are restored.

### Client notes

- **Deluge** — enter the address of the Web UI, not the daemon. If the Web UI is disconnected and lists exactly one daemon, the plugin connects it; with several, connect it in the Connection Manager or set a default daemon. Deluge's Scheduler plugin applies its own limits during its slow periods, in place of the plugin's caps
- **Transmission** — the RPC whitelist must allow the Jellyfin server. If you changed the RPC path, enter the full address ending in `/rpc`
