# Stream Monitor for Jellyfin

<p align="center"><img src="assets/logo.png" alt="Stream Monitor logo" width="480"></p>

A Jellyfin plugin that adds a **Stream Monitor** page to the admin dashboard menu: everything streaming from your
server on one page, **one line per stream**, plus a **playback history** underneath. It replaces squinting at the
built-in Devices cards.

It uses the same "Streaming now" layout as the [Plex TV](https://github.com/tescophil/jellyfin-plugin-plextv),
[Pluto TV](https://github.com/tescophil/jellyfin-plugin-plutotv) and
[BBC Live TV](https://github.com/tescophil/jellyfin-plugin-bbc-livetv) plugins, but covers every kind of stream.

## What it shows

**Streaming now**, refreshed every few seconds (5 by default):

- **Live TV**: channel, the programme on now (from the guide), who is watching and on what.
- **TV recordings**: recordings the server is making right now (with the time they finish) and recorded
  programmes being watched.
- **Local media**: films, episodes, music, audiobooks and other videos, with a progress bar.
- For each stream: user, device, app and address; **direct play, direct stream or transcoding** with codecs,
  resolution, bitrate, hardware acceleration, and why it is transcoding (hover the label).
- Buttons on each line: **pause / resume**, **stop** and **send a message** to that screen (for apps that take
  remote commands), and **stop recording** for recordings in progress.
- Counters for Streaming, Live TV, TV recordings, Local media and Transcoding; click one to show only those.
- Total bandwidth, and a CPU bar split into Jellyfin, ffmpeg (transcodes and tuners) and the rest of the system.

**History**, under it: every stream when it ends, with when, how long, how far through, who, which device and how
it played. Search it, filter by type or user, delete entries or clear it. Recordings the server made are included
too (this can be turned off).

Both tables are paginated, 10 rows per page by default (5, 10, 25 or 50; the page remembers your choice).

## Settings

On the page's Settings tab: how many days of history to keep (90), the most entries kept (5000), plays shorter
than this are left out (10 seconds), whether to add recordings, and how often Streaming now refreshes.

The history is kept in `data/streammonitor/history.json` in Jellyfin's data folder (`/var/lib/jellyfin/data/streammonitor`
on a normal Linux install), so updating the plugin keeps it.

## Installation

1. In Jellyfin, open **Dashboard > Plugins > Repositories** (Catalog settings on 10.11) and add:
   `https://raw.githubusercontent.com/tescophil/jellyfin-plugin-streammonitor/main/manifest.json`
2. Install **Stream Monitor** from the catalogue and restart Jellyfin.
3. Open **Stream Monitor** from the dashboard menu.

Builds are published for Jellyfin 12.x and 10.11.x; Jellyfin picks the right one.

## Building

`./build.sh 1.0.0.12 12` or `./build.sh 1.0.0.11 10.11` (needs the .NET 10 SDK). See [docs/releasing.md](docs/releasing.md).

## Licence

MIT
