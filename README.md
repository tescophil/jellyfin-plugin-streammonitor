# Stream Monitor for Jellyfin

<p align="center"><img src="assets/logo.png" alt="Stream Monitor logo" width="480"></p>

<p align="center"><a href="https://jellywatch.app/hub/stream-monitor"><img src="https://jellywatch.app/hub/stream-monitor/badge.svg" alt="Listed on JellyWatch Hub"></a></p>

A Jellyfin plugin that adds a **Stream Monitor** page to the admin dashboard menu: everything streaming from your
server on one page, **one line per stream**, plus a **playback history** underneath. It replaces squinting at the
built-in Devices cards.

**And it's on your TV too.** The plugin adds its own **Stream Monitor channel to Live TV**, so the same live view
plays on any TV app (Android TV, webOS, Fire TV...), which have no admin dashboard. Just tune to channel 999. The
picture is drawn by the plugin itself and only runs while someone is watching.

It uses the same "Streaming now" layout as the [Plex TV](https://github.com/tescophil/jellyfin-plugin-plextv),
[Pluto TV](https://github.com/tescophil/jellyfin-plugin-plutotv) and
[BBC Live TV](https://github.com/tescophil/jellyfin-plugin-bbc-livetv) plugins, but covers every kind of stream.

**The dashboard page**

<p align="center"><img src="docs/images/dashboard.png" alt="Stream Monitor dashboard page: Streaming now and History" width="900"></p>

**The Stream Monitor channel in Live TV**

<p align="center"><img src="docs/images/tv-channel.png" alt="The Stream Monitor Live TV channel on a TV" width="900"></p>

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

## Stream Monitor channel in Live TV

TV apps (Android TV, webOS, Fire TV, Roku...) have no admin dashboard, so the plugin also adds a **Stream Monitor**
channel to Live TV (number 999 by default). Tune to it from any app to see the same information on the TV: the
counters, the Streaming now list (pages turn every 8 seconds when there are more than five streams), the last few
finished streams, CPU and bandwidth, and the time.

The picture is drawn by the plugin once a second and turned into a normal H.264 stream (5 frames per second, with a
silent sound track) by Jellyfin's own ffmpeg. It only runs while someone is watching the channel, and uses very
little CPU even on a Raspberry Pi. The plugin adds the tuner and its guide to Live TV by itself; turn the channel off,
change its number or picture size (720p or 1080p) on the Settings tab, where there is also a preview.

## Cast a channel to a TV

The page's **Cast** tab plays a Live TV channel (the Stream Monitor channel or any other) on a Google Cast device
(Chromecast, Google TV, a TV with Cast built in) without watching it yourself. Pick the channel and the device and
press **Cast**: the server starts Jellyfin's own Cast app on the device and tells it what to play, just as the Jellyfin
apps do when you cast from them. The device then plays straight from the server, so you can close the page.
**Stop casting** closes the app on the device.

- The server finds Cast devices on its own network. If Jellyfin runs in Docker without host networking (or the
  devices are on another network) it can't see them; add them on the tab by address, e.g. `Living room = 192.168.1.50`.
- **Server address the device plays from**: the address the Cast device uses to reach Jellyfin. Jellyfin's Cast app
  usually needs your https address, the same one that works when you cast from Chrome.
- The device signs in as the admin who pressed Cast, and the cast shows in Streaming now like any other stream.

## Stuck streams

When an app crashes or loses its connection, Jellyfin can keep listing what it was playing for a while. The page
marks those lines **Not responding** after five minutes without contact; pressing **Stop** on one asks the app to stop and, if it doesn't, ends the
stream on the server (closing any Live TV tuner stream it held).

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

MIT. The channel's text uses the Liberation Sans fonts (SIL Open Font License 1.1), converted to outlines with
`scripts/make_font.py`; see NOTICE.
