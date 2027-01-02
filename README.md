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
- For each stream: user, device, app and address; **direct play, direct stream, repackaging or transcoding** with codecs,
  resolution, bitrate, hardware acceleration, and why it is transcoding (hover the label).
- The **source**: the resolution and codec of the original, whatever the player gets of it. Live TV is read from the stream itself, as
  channels change size between programmes and adverts.
- The **location** of the viewer: on the home network or remote, by the local networks set in Jellyfin, with their address. For remote viewers it can show the town and country instead (**Show the town and country of remote viewers** on the settings page). That is off by default, as it sends their IP address to [api.country.is](https://country.is).
- The **CPU** use of each stream: fetching the channel (for the BBC, Pluto, Plex and Samsung TV plugins) and converting it for the player.
  The monitor's own stream counts too: drawing the pictures and making the video. **~0%** means no ffmpeg is working for the stream, as with direct play: Jellyfin only
  passes the data on, which is too little to measure for each stream.
- Buttons on each line: **pause / resume**, **stop** and **send a message** to that screen (for apps that take
  remote commands), and **stop recording** for recordings in progress.
- When someone stops or changes channel, their line stays for up to 8 seconds, marked **Stopping**, until something new
  starts on that device.
- Counters for Streaming, Live TV, TV recordings, Local media and Transcoding; click one to show only those.
- Total bandwidth, and a CPU bar split into Jellyfin, ffmpeg (transcodes and tuners) and the rest of the system.

**History**, under it: every stream when it ends, with when, how long, how far through, who, which device and how
it played. Search it, filter by type or user, delete entries or clear it. Recordings the server made are included
too (this can be turned off).

Both tables are paginated, 10 rows per page by default (5, 10, 25 or 50; the page remembers your choice).

## Live TV card on Jellyfin's dashboard

Jellyfin's own dashboard page counts films, series, music and books, but not Live TV. The plugin adds a card there with
the number of Live TV **channels** and of **programmes** in their guide (on now or still to come). Turn it off on the Display tab (**Show advanced**).

For this the plugin adds one `<script>` tag to the web client's `index.html` at startup, and takes it out again when the
card is turned off or the plugin is uninstalled. If Jellyfin can't write to that folder (some Docker images), the server
log says so and only the card is missing.

## Stream Monitor channel in Live TV

TV apps (Android TV, webOS, Fire TV, Roku...) have no admin dashboard, so the plugin also adds a **Stream Monitor**
channel to Live TV (number 999 by default). Tune to it from any app to see the same information on the TV: the
counters, the Streaming now list (pages turn every 8 seconds when there are more than five streams), the last few
finished streams, CPU and bandwidth, and the time.

The picture is drawn by the plugin once a second and turned into a normal H.264 stream (5 frames per second after a short burst at 25, with a
silent sound track) by Jellyfin's own ffmpeg. It only runs while someone is watching the channel, and uses very
little CPU even on a Raspberry Pi. The plugin adds the tuner and its guide to Live TV by itself; turn the channel off,
change its number or picture size (720p or 1080p) on the Live TV tab (**Show advanced**), where there is also a preview.

## Cast the monitor to a TV

The **cast button** at the top right of Streaming now plays the monitor on a Google Cast device (Chromecast, Google TV,
a TV with Cast built in). Click it and pick a device: the device plays the monitor straight from the server, so you can
close the page. While casting, the button shows the device and a **Stop casting** option.

- The server finds Cast devices on its own network. If Jellyfin runs in Docker without host networking it can't see
  them; add them by address on the Cast tab (**Show advanced**), e.g. `Living room = 192.168.1.50`. The device must be able to reach the server's local
  address (or the "Server address for Live TV and casting" on the Live TV tab).
- **From Home Assistant or a script**, no sign-in needed (the URLs carry the plugin's access key; the Cast tab shows
  them ready to copy), with GET or POST:
  - start: `http://SERVER:8096/StreamMonitor/tv/cast?key=KEY&device=Living%20Room%20TV`
  - stop: `http://SERVER:8096/StreamMonitor/tv/cast/stop?key=KEY&device=Living%20Room%20TV`

  `device` is the device's name or IP address. The monitor itself is at `/StreamMonitor/tv/live.mp4?key=KEY`, which
  Home Assistant's `media_player.play_media` can also play directly.

  For example, a Home Assistant `rest_command`:

  ```yaml
  rest_command:
    stream_monitor_cast:
      url: "http://192.168.1.10:8096/StreamMonitor/tv/cast?key=KEY&device=Living%20Room%20TV"
  ```

## Refresh all Live TV, one at a time

If you use the BBC TV, Pluto TV, Plex TV or Samsung TV plugins, the scheduled task **Refresh all Live TV, one at a time** runs their
refresh tasks one after another and then Jellyfin's Refresh Guide.

- The order comes from the plugins' duplicate check priority lists, read each time: a plugin goes after the ones its own
  list puts higher, so it checks against their newest results. The Log tab shows the order, how long each took, and a
  warning if the lists contradict each other.
- If one fails, the rest still run. Plugins that aren't installed are skipped. A refresh that is already running is
  waited for.
- It has no schedule to begin with. Add a daily trigger under **Dashboard > Scheduled Tasks**, and remove the daily
  triggers of the plugins' own refresh tasks and of Refresh Guide, or they run twice.

## Hourly guide clear-out

On Jellyfin 12, the scheduled task **Clear ended programmes out of the guide** runs every hour. It deletes programmes that
ended over an hour ago, from every tuner, in bulk. Jellyfin's Refresh Guide would delete the same ones, but one at a time,
which can take over an hour on a small server.

- It deletes 100 at a time with a pause in between, so nothing else waits long for the database.
- It is skipped while the guide or one of the Live TV plugins is refreshing, or Jellyfin is optimizing its database.
- Recordings are not touched.
- Turn it off, change how often it runs (30 minutes to 12 hours) or run it now on the **Guide Management** tab (**Show
  advanced**). That tab sets the task's own trigger, so changing it under **Dashboard > Scheduled Tasks** is the same thing.
- When it is off, "Refresh all Live TV, one at a time" doesn't clear them either. The TV plugins still clear out their own
  after their refresh.

## Stuck streams

When an app crashes or loses its connection, Jellyfin can keep listing what it was playing for a while. The page
marks those lines **Not responding** after five minutes without contact; pressing **Stop** on one asks the app to stop and, if it doesn't, ends the
stream on the server (closing any Live TV tuner stream it held).

## Log

The Log tab shows the last 1000 things the plugin saw or did: streams starting, stopping and pausing, how each is sent
(and a warning when one that was copied starts being re-encoded), recordings, disk space freed, casting and any problems.
It is kept in memory, so it starts again when Jellyfin restarts; the main events are in Jellyfin's own log too.

## Settings

Press **Show advanced** at the top right of the page for the settings tabs: Display, Live TV, Cast, Stream Management and Guide Management.
Save on any of them saves them all.

On the Display tab: how many days of history to keep (90), the most entries kept (5000), plays shorter
than this are left out (10 seconds), whether to add recordings, and how often Streaming now refreshes.

### Stream Management: disk space

Jellyfin saves every live stream in full until it is closed: once as it arrives and, for players that need it repackaged
or re-encoded (browsers), again as HLS segments. Left on, a few streams can fill a disk in hours, and Jellyfin's "Delete
segments" option doesn't cover Live TV. On 64-bit Linux the plugin frees the old part of each stream as it plays:

- **Live TV to keep on disk** (15 minutes) is also how far back Live TV can be rewound. 0 keeps everything.
- A paused viewer gets as much more as they have been paused, for up to two hours; after that the stream is stopped.
- **Always leave free** (5 GB, at most a tenth of the disk) stops anyone filling the disk by opening or pausing lots of
  streams. Below twice that, 5 minutes are kept, even for paused viewers; below it, 2 minutes. If that isn't enough,
  streams are stopped one at a time: paused ones first, then those of the user with the most open. Recordings are never
  stopped, and nothing is stopped when it isn't Live TV that is filling the disk.

The growing file keeps its full size in `ls`, as its old part becomes a hole; `du` shows the space it really takes.

The history is kept in `data/streammonitor/history.json` in Jellyfin's data folder (`/var/lib/jellyfin/data/streammonitor`
on a normal Linux install), so updating the plugin keeps it.

## Installation

1. In Jellyfin, open **Dashboard > Plugins > Repositories** (Catalog settings on 10.11) and add:
   `https://raw.githubusercontent.com/tescophil/jellyfin-plugin-streammonitor/main/manifest.json`
2. Install **Stream Monitor** from the catalogue and restart Jellyfin.
3. Open **Stream Monitor** from the dashboard menu.

**Want the other plugins too?** Use this address instead, in the same place. It lists Stream Monitor together with BBC TV, Pluto TV, Plex TV, Samsung TV, Now and Next and WhisperSubs, so one repository covers them all ([jellyfin-plugins](https://github.com/tescophil/jellyfin-plugins)):

```
https://raw.githubusercontent.com/tescophil/jellyfin-plugins/main/manifest.json
```

Builds are published for Jellyfin 12.x and 10.11.x; Jellyfin picks the right one.

## Building

`./build.sh 1.0.0.12 12` or `./build.sh 1.0.0.11 10.11` (needs the .NET 10 SDK). Tests: `dotnet test tests`. See [docs/releasing.md](docs/releasing.md).

## Licence

MIT. The channel's text uses the Liberation Sans fonts (SIL Open Font License 1.1), converted to outlines with
`scripts/make_font.py`; see NOTICE.
