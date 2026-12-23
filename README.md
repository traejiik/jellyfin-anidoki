<h1 align="center">AniDōki</h1>
<h2 align="center">A Jellyfin Plugin</h2>

<p align="center"><img src="docs/assets/branding/anidoki-banner.svg" width="100%" alt="AniDōki logo: interwoven A and D with synchronization arrows"></p>

> [!IMPORTANT]
> ***Credit:***  
> *The original code and concept for this plugin came from [vosmiic/jellyfin-ani-sync](https://github.com/vosmiic/jellyfin-ani-sync) and AniDōki is a fork that builds on the upstream project as its own evolution.*

## About

AniDōki syncs your anime watch progress between Jellyfin and anime trackers.

*dōki* (同期) is Japanese for synchronization.

## Installation

### Requirements

- [Jellyfin 12.4](https://github.com/jellyfin/jellyfin/releases/tag/v12.4) or newer. Jellyfin 12.2 servers keep being offered AniDōki 1.x.
- Optional: [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) for toasts and the progress popup, and [Plugin Pages](https://github.com/IAmParadox27/jellyfin-plugin-pages) 3.0.x for each user's settings page.

### From the TJK Plugins repository (recommended)

1. In Jellyfin, open **Dashboard > Plugins > Repositories** and add:

   ```link
   https://raw.githubusercontent.com/traejiik/tjk-plugins/main/jellyfin-manifest.json
   ```

2. Open **Catalogue**, install **AniDōki** and restart Jellyfin.

### Manual

Download the ZIP from [Releases](https://github.com/traejiik/jellyfin-anidoki/releases), extract its three files into `plugins/anidoki` ([where that is](https://jellyfin.org/docs/general/server/plugins/#manual)) and restart Jellyfin.

Upgrading from an earlier version? See [Upgrading](docs/guide.md#upgrading).

## Features

- **Trackers:** MyAnimeList, AniList, Kitsu (beta), Annict (limited), Shikimori and Simkl.
- **Automatic sync:** trackers update when you [actually watch](docs/guide.md#what-counts-as-watched) an episode or movie, on player exit or at a completion percentage you choose, and you decide [how much skipping still counts](docs/guide.md#seek-protection).
- **[Progress popup](docs/guide.md#progress-popup):** see and edit each tracker's status, progress, rating, dates and rewatches, and sync Jellyfin to a tracker, with a preview before anything is unplayed.
- **[Manual sync](docs/guide.md#manual-sync):** sync either way, previewing and picking the changes first.
- **[Matches](docs/guide.md#matches):** shared and personal corrections when a tracker splits a season.
- **[Notifications](docs/guide.md#playback-update-notifications):** toasts with Undo and Edit progress, [watched-mark confirmations](docs/guide.md#manual-watched-confirmations) and optional [Discord posts](docs/guide.md#discord-notifications).
- **[Retries and history](docs/guide.md#retries-history-and-attention):** failed updates retry on their own, and Sync History offers Retry now and Undo.
- **[Library control](docs/guide.md#admin-and-user-pages):** administrators choose which libraries hold anime.

The [guide](docs/guide.md) covers every feature in detail.

## Troubleshooting

AniDōki writes its own log, `anidoki_yyyyMMdd.log`, next to Jellyfin's; open **Dashboard > Logs** to read it. When you [open an issue](https://github.com/traejiik/jellyfin-anidoki/issues), include the AniDōki and Jellyfin versions, the tracker, what you did, and that operation's log lines. See [Troubleshooting](docs/guide.md#troubleshooting) for more.

## Build

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), Python 3 and git:

```sh
python3 scripts/release.py local
```

Copy the three files from `bin/anidoki/` into `plugins/anidoki` and restart Jellyfin. Without the SDK, Docker builds the same files:

```sh
docker build -t anidoki-build .
docker run --rm -v "$PWD/bin/anidoki:/out" anidoki-build
```

---

[License (GPL-3.0)](LICENSE.md) · [Nunito font license](docs/assets/branding/OFL-Nunito.txt) · [Contributing](CONTRIBUTING.md) · [Roadmap](ROADMAP.md)
