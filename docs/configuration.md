# Configuration

Everything is an environment variable, and everything has a default that works. Nothing has to be
set to get a working site.

For a systemd install they go in `/opt/tabloweb/.env` (see [`deploy/env.example`](../deploy/env.example));
for Docker they go under `environment:` in the compose file. Running from source, a `.env` file
placed beside the binary is read at startup — that is what makes `dotnet run` convenient.

Environment variables always win over a saved `.env` value.

## Connecting to the DVR

| Variable | Default | |
|---|---|---|
| `TABLO_EMAIL` | — | Tablo account email |
| `TABLO_PASSWORD` | — | Tablo account password |
| `TABLO_SERVER_ID` | — | Which DVR, when the account has several |

Set the email and password to connect without anyone opening a browser. Leave them out and the
site asks on the first visit, which is usually better: the password stays out of your compose
file and your shell history, and the app can remember it for you in encrypted form instead.

`TABLO_SERVER_ID` only matters when more than one of the account's DVRs answers on the network.
An account keeps listing units that were returned or replaced, so the app probes them all and
ignores the ones that do not respond; when exactly one is left it uses it without asking. The id
is the `serverId` shown in the sign-in chooser, and in the log line at startup.

## The site

| Variable | Default | |
|---|---|---|
| `TABLOWEB_URLS` | `http://0.0.0.0:8787` | Listening address(es) |
| `TABLOWEB_CONFIG_DIR` | `config/` beside the binary, `/config` in Docker | Credentials + keys |
| `TABLOWEB_COOKIE_SECURE` | off | Mark the session cookie Secure |
| `TABLOWEB_NO_LOGIN` | off | Run with no sign-in at all, read-only |
| `TABLOWEB_SAVE_CREDENTIALS` | on | Allow credentials to be written to disk |
| `TABLOWEB_GUIDE_HOUR` | `3` | Local hour of the daily guide reload |
| `TABLOWEB_DISCOVERY` | on | Answer network discovery (set `0` to turn off) |
| `TABLOWEB_DISCOVERY_PORT` | `8788` | UDP port for network discovery |
| `TABLOWEB_LOG_DIR` | `logs/` beside the binary on Windows; unset elsewhere | Folder for the log file |
| `TABLOWEB_LOG` | on (Windows) | Set `0` to write no log file |

**The Windows service keeps a log file.** A service has no console, so on Windows the same log
the console would show is written to `logs\tabloweb-<date>.log` beside `TabloWeb.exe`, one file a
day, the last seven kept, and the folder is removed when the product is uninstalled. That is where
to look when multi-view stops or a stream will not start. Linux and Docker installs already have
`journalctl -u tabloweb` and `docker logs`, so no file is written there unless `TABLOWEB_LOG_DIR`
names one.

**`TABLOWEB_GUIDE_HOUR` is when the DVR gets its one hard job of the day.** A full guide load
is hundreds of batch calls, and the box refuses connections outright while it is under that load
— including the ones it needs for its own recordings. The guide is therefore reloaded on a clock
rather than a cache lifetime (a lifetime drifts to whatever time the service last restarted) and
the default 3am is chosen for being the quietest hour. A load that comes back short of what the
device listed is not trusted: the fuller of the old and new guides is kept, and it tries again ten
minutes later.

**`TABLOWEB_CONFIG_DIR` holds two things that matter**: the encrypted Tablo credentials, and the
data-protection keys that both encrypt them and sign session cookies. Lose it and everybody signs
in again and the server forgets the DVR — which is exactly what happens if you run the container
without mounting `/config`.

**`TABLOWEB_COOKIE_SECURE=1` when, and only when, there is TLS in front.** A cookie marked Secure
cannot be set over plain http at all, so setting this on an http site means nobody can ever stay
signed in — the sign-in appears to succeed and then bounces straight back. The default is
`SameAsRequest`, which does the right thing either way; the explicit setting is worth having
behind a proxy, where the app sees http even though the browser used https.

**`TABLOWEB_NO_LOGIN=1` removes the only protection the site has.** Everything — the page, the
artwork, the video segments — becomes public to anything that can reach the port. It is a
reasonable setting for a machine on a home network that is not reachable from outside, and a bad
one for anything else. The app logs a warning at startup when it is on.

**It also makes the site read-only**, since whoever can reach the port is using it. Everything
still plays and the guide still shows what is set to record, but nothing can be
[recorded](#recording) or deleted, and [Downloads](#downloads) is switched off. Nobody can make the
server forget its Tablo account either, or install an [update](#updates). The server refuses those
requests as well as the page leaving them out.

**Network discovery lets apps on your network find the server by themselves.** An app broadcasts
`TABLOWEB_DISCOVER` to UDP 8788 and the server answers it with a small JSON note: the site's port,
its version, which Tablo it is connected to, and that it can do multi-view. The
[Tablo for Fire TV](https://github.com/ksaye/tablo-firetv) app uses this to offer multi-view — it
signs in to the server with the same Tablo account it already has. The answer holds nothing that
the sign-in page does not already show, and broadcasts do not cross routers, so this is local to
your network. In Docker it needs host networking (see [Docker](docker.md#networking)).

## Playback

| Variable | Default | |
|---|---|---|
| `TABLOWEB_MAX_STREAMS` | `3` | Concurrent transcodes |
| `TABLOWEB_FFMPEG` | `ffmpeg` | Path to the binary |
| `TABLOWEB_FFMPEG_DOWNLOAD` | on (Windows) | Fetch ffmpeg when there is none (set `0` to turn off) |
| `TABLOWEB_STREAM_DIR` | `stream/` beside the binary | Where segments are written |
| `TABLOWEB_LAN_NETWORKS` | private ranges + `100.64.0.0/10` | What counts as "local" |

**On Windows, ffmpeg is fetched for you.** When `TABLOWEB_FFMPEG` is not set and there is no
`ffmpeg` on `PATH`, the service downloads a pinned build — ffmpeg 8.1.2 "essentials" from
[gyan.dev's GitHub releases](https://github.com/GyanD/codexffmpeg/releases/tag/8.1.2), checked
against its published SHA-256 — into an `ffmpeg` folder beside `TabloWeb.exe`, in the background
right after the service starts (usually well under a minute). Playing something before it is ready
says so. Uninstalling removes that folder; upgrading keeps it. The build is GPL-licensed and is not
part of the TabloWeb installer.

**Avoid ffmpeg 9.0 for multi-view.** Measured on Windows 11 with the same two broadcast channels and
the same command, ffmpeg 9.0.1 ran multi-view at 0.47× real time once the panes' audio was included,
while 6.1.1, 7.1.1 and 8.1.2 all held real time (1.05×). TabloWeb logs a warning at startup if it
finds ffmpeg 9 or later.

**`TABLOWEB_MAX_STREAMS` is about tuners as much as CPU.** Each live viewer holds one of the
DVR's tuners for as long as their browser keeps pulling segments. When the cap is reached, the
least recently watched session is stopped to make room. Sessions with nobody fetching segments
are reaped after 75 seconds, so a closed tab releases its tuner within about a minute.

**`TABLOWEB_STREAM_DIR` can get large.** A recording is transcoded as an *event* playlist — every
segment produced is kept so the viewer can seek back through it — so allow a few GB per
concurrent viewer. Live streams use a sliding window and stay small. The directory is wiped at
startup, since anything in it belongs to ffmpeg processes that died with the last run.

**`TABLOWEB_LAN_NETWORKS`** decides who gets the higher bitrate: a comma-separated list of CIDRs.
The default includes `100.64.0.0/10`, which is carrier-grade NAT in general but on a home server
is far more likely to be a Tailscale or headscale tailnet — the same household reached another
way. Behind a reverse proxy this is compared against the address in `X-Forwarded-For`, so make
sure the proxy sets it, or every viewer will look remote.

## Multi-view

![Four channels in multi-view](images/multi-view.png)

Pick the channels from the **Multi-view** tab — the order you pick them in is the order the panes
are laid out:

![Choosing the channels](images/multi-view-picker.png)

While it plays, the bar under the picture moves the sound between panes and controls the
auto-cycle. The yellow border follows the sound — here on pane 3. **Tapping or clicking a pane in
the picture does the same thing**, and the bar follows the picture into full screen, where it
floats along the bottom. On a keyboard the arrow keys step through the panes, and up or down hands
the sound back to the auto-cycle.

![The player, with the pane controls](images/multi-view-player.png)

| Variable | Default | |
|---|---|---|
| `TABLOWEB_MOSAIC_DIR` | `mosaic/` beside the binary | Where the tiled segments are written |
| `TABLOWEB_MOSAIC_DEINT` | on | Deinterlace each pane (`0` to skip) |
| `TABLOWEB_MOSAIC_LOWRES` | `0` | Decode MPEG-2 at half (`1`) or quarter (`2`) resolution |
| `TABLOWEB_MOSAIC_BOX_THICKNESS` | `8` | Pixel width of the "this pane has the sound" border |

**One mosaic at a time, and it takes every tuner it can get.** Starting one stops any plain live
stream to free a tuner, because a pane that cannot tune just shows black. Recordings are left
alone: a recording in progress simply means one fewer pane locks. Like a live stream it is reaped
90 seconds after the last segment request, which is what gives the tuners back.

**It is one stream, not four.** ffmpeg lays the channels on a 1080p canvas and encodes a single
H.264 HLS output whose audio renditions are the individual panes, so moving the sound is a track
switch in the player and costs nothing. That is also why the yellow border marking the active
pane is drawn *into* the video: in full screen the picture is all there is, and a border in the
page would not be on screen. It is repositioned by a runtime command to the running ffmpeg — no
restart, no retune — and so it trails the (instant) audio switch by however far behind the live
edge the player is sitting. Segments are 2 seconds rather than live TV's 4 to keep that short.

**Budget for it.** Four panes means four simultaneous decodes plus one 1080p30 encode. On a
GPU-encoding machine the encoder is a rounding error and the decoding is what you feel;
**in software, a four-pane mosaic measured about six cores** (615% CPU, 1.6 GB, holding exactly
realtime — 30.0s of video per 30s of wall clock — in the Docker image with `TABLOWEB_ENCODER=cpu`
and four H.264 streaming channels). Antenna channels cost more again, because broadcast MPEG-2 is
the expensive thing to decode. If the transcode cannot hold realtime the picture stalls every few
seconds — reach for `TABLOWEB_MOSAIC_LOWRES=1` (visibly softer, roughly four times cheaper to
decode) or pick fewer panes. Check the *network* first, though: four panes pull around 45 Mbps in
bursts, and a DVR on a 100 Mbps link or weak Wi-Fi will starve the transcoder long before the CPU
runs out.

**A mosaic that starts slowly plays a long way behind live**, which matters only because the
yellow border is burned into the video: the further behind the player sits, the longer the border
trails a pane change you made instantly. Software encoding on a busy machine is the usual cause.

**`TABLOWEB_MOSAIC_DEINT=0` is rarely what you want.** Deinterlacing is per-frame — `yadif` only
touches frames flagged interlaced — so the progressive channels pass through untouched either
way, and turning it off leaves visible motion judder on the 1080i ones. It looks acceptable on a
phone and bad on a television.

## Recording

The Tablo does the recording, as it does for Tablo's own apps; this site only asks it to. There are
no settings for it.

- **From the guide.** Pick a programme that has not finished and press **● Record**, or
  **Don't record** to cancel it. A programme in a series also offers the series: **All episodes**,
  **New episodes** or **Off**, the Tablo's own three rules, with the one in force pressed.
- **From the player.** While a channel plays live, **● Record** at the top of the player records
  the programme on it, from then to its end: what you had already watched is not included. It
  turns red while it records. Pressing it again stops the recording, and what was recorded until
  then stays under Recordings.

Free streaming channels cannot be recorded from here, nor can a channel without listings, and
neither can anything on a read-only site (`TABLOWEB_NO_LOGIN`).

**Conflicts.** The Tablo records as many programmes at once as it has tuners. One more is a
conflict: amber in the guide, **● No tuner free** in the player. It does not record unless
something that overlaps it is cancelled; then the Tablo gives it the freed tuner a second or two
later, and the guide shows it set to record.

**Upcoming.** Recordings › **Upcoming** lists everything set to record over the next two weeks,
soonest first, a day at a time, with conflicts in amber and a count of them at the top. Pick one
for the same choices as in the guide. It is there on a read-only site too, without the choices.

**Deleting a recording.** **🗑** on a recording's artwork deletes it from the Tablo, after asking,
for good: there is no bin to fetch it back from. That includes one marked to keep, which only
protects it from the Tablo's own clearing out when space runs low. Downloads already made from it
stay. It cannot be deleted while it is still recording, or while a download is still copying it
off the Tablo, and not at all on a read-only site.

**Finding things in the guide.** The search box above the guide looks through all two weeks at
once, by words in the title or in the line under it (the episode, a film's year, the teams), and
**Movies**, **Sports** and **New** narrow it to those, with words or without. Results replace the
grid, a day at a time, the first 200 of them; clear the search and **All** to get the grid back.
That is the server's memory too: typing asks the Tablo nothing.

**Keeping up with Tablo's own apps.** The guide is loaded once a day (see `TABLOWEB_GUIDE_HOUR`),
so on its own it would not know what other apps have set to record since. Every five minutes the
server asks the Tablo for its own upcoming list, the one Tablo's apps show, and re-reads the
programmes on it and the ones the guide had marked: a request and a batch call, not a reload. So
something set to record or cancelled in another app shows in the guide and under Upcoming within
five minutes, and **↻ Refresh** under Recordings asks straight away. After a change made here the
site also asks the Tablo about every programme the change can affect, since one more recording can
push another into conflict.

The recordings themselves the server re-reads every two minutes. The Recordings tab asks for them
each time it is opened, and **↻ Refresh** asks the Tablo there and then.

## Downloads

A finished recording can be made into a file to save onto a laptop, tablet or phone and watch
where the Tablo cannot be reached — on a plane, say. Under **Recordings**, press **⬇** on a
recording and pick 1080p, 720p or Original. The file is made in the background, and the
**Downloads** side of the Recordings tab lists it with its progress, then a **Download** button
once it is ready. Everyone signed in sees the same list.

| Variable | Default | |
|---|---|---|
| `TABLOWEB_DOWNLOAD_DIR` | `downloads/` beside the binary, `/downloads` in Docker | Where the files are made and kept |
| `TABLOWEB_DOWNLOAD_DAYS` | `30` | Days a finished file is kept (`0` keeps it until someone deletes it) |
| `TABLOWEB_DOWNLOAD_MBPS` | `50` | Ceiling for copying a recording off the Tablo, in Mbps (`0` for none) |

**Two sizes, and the Original.** *1080p* has the picture and bitrate of watching at home (see
[Bitrate](#bitrate)), which came to about 1.6 GB per hour of a 1080i channel and 1.9 GB of a 720p
one, which has twice the frames. *720p* is the away-from-home bitrate at 720 lines, about
0.6–0.7 GB per hour. A channel broadcast in 720p stays 720p either way; nothing is scaled up. Both
are H.264 video with stereo AAC sound in an MP4, which plays on Windows, macOS, iOS and Android
without anything installed. Just the picture and the sound: no captions.

*Original* is the recording exactly as the Tablo stored it, in a `.ts` file: MPEG-2 video with the
broadcast's own sound and its captions, nothing converted, at about 4 GB per hour of HD. It is the
quickest to make and loses nothing, but few built-in players take MPEG-2. VLC plays it anywhere;
Windows' Media Player needs Microsoft's free *MPEG-2 Video Extension*, and most phones need an
app such as VLC.

**One at a time, in two steps.** First the recording is copied off the Tablo exactly as it is
stored. That is the only part that involves the DVR, and its port is 100 Mbps and shared with live
TV, so the copy is held to `TABLOWEB_DOWNLOAD_MBPS`: at 50, an hour of HD takes about eleven
minutes. For an Original that is all. For 1080p and 720p it is then converted with the same
encoder and settings as playback, at a lower CPU priority than anyone watching (`nice` 10). On a
Jetson AGX Xavier that took about 16 minutes per hour of a 1080i channel and 22–24 for a 720p
one; see [encoding.md](encoding.md#nvidia-jetson). A recording is copied once for everything
asked of it before the first is done, and a kept Original is converted from rather than copied
again.

**Disk.** A finished file is deleted `TABLOWEB_DOWNLOAD_DAYS` after it was made. While an MP4 is
being made it also needs room for the copy — about 4 GB per hour of HD — which goes as soon as the
conversion is done; a download does not start without the room it needs plus 2 GB to spare. The
Downloads side shows what is in use and what is free.

Downloads survive a restart. Anything that was in progress starts again, from the conversion if
the copy had finished.

**Not on a read-only site.** With `TABLOWEB_NO_LOGIN`, Downloads is switched off: there are no ⬇
buttons and no Downloads side to the Recordings tab, nothing new is made, and the downloads
already made are hidden. They stay on the server, are still deleted when their time is up, and
come back when the sign-in does.

## Encoding

| Variable | Default | |
|---|---|---|
| `TABLOWEB_ENCODER` | `auto` | `auto`, `cpu`, `nvenc`, `vaapi`, `jetson` |
| `TABLOWEB_X264_PRESET` | `veryfast` | Software speed/quality trade |
| `TABLOWEB_THREADS` | `0` (ffmpeg decides) | Cores per software transcode |
| `TABLOWEB_MAX_HEIGHT` | — | Cap the picture height, e.g. `480` |
| `TABLOWEB_DEINTERLACER` | `yadif` | `yadif` or `bwdif` (the Jetson overlay uses `bwdif`) |
| `TABLOWEB_GPU` | first PCI device | NVIDIA card, as a UUID |
| `TABLOWEB_HWDECODE` | off | Decode on the GPU too (NVIDIA) |
| `TABLOWEB_VAAPI_DEVICE` | `/dev/dri/renderD128` | VA-API render node |

Whatever you choose is verified at startup by encoding a second of colour bars — an encoder being
listed by ffmpeg says nothing about a driver being loaded or a device being reachable inside a
container. If the test fails the app says why, in one line, and carries on in software.

**`TABLOWEB_HWDECODE` costs you closed captions.** Broadcast captions are EIA-608 data buried
in the MPEG-2 video, and the software decoder is the only one that hands them on: `mpeg2_cuvid`
drops them, so there is nothing for the encoder to re-embed and the CC button never appears. Every
encoder here (x264, NVENC, VA-API and the Jetson's) preserves them by default, so a GPU *encode* is
free of this — it is GPU decoding alone that loses them.

`TABLOWEB_GPU` takes the UUID from `nvidia-smi -L`, not an index. Indexes move the day a card is
added, and CUDA's default ordering is by capability rather than slot, so an index can quietly
select a different card from the one you meant.

**`TABLOWEB_DEINTERLACER`** picks the software deinterlacer for live TV, recordings and multi-view
alike. Both run in mode `0:-1:1`: one frame out per frame in, and only the frames flagged
interlaced are touched. `bwdif` builds on yadif with better interpolation. On ARM it is also much
the cheaper, because FFmpeg has NEON code for it and none for `yadif` (measured on a Jetson: 96% of
a core against 201% for a 1080i channel). Both have x86 SIMD code, so elsewhere `yadif` stays the
default.

Details, measurements and how to size a machine: **[encoding.md](encoding.md)**.

## Bitrate

| Local | Remote | Default (local / remote) | |
|---|---|---|---|
| `TABLOWEB_CQ` | `TABLOWEB_REMOTE_CQ` | `30` / `34` | NVENC quality target |
| `TABLOWEB_CRF` | `TABLOWEB_REMOTE_CRF` | `22` / `26` | x264 and VA-API quality target |
| `TABLOWEB_BITRATE` | `TABLOWEB_REMOTE_BITRATE` | `4M` / `1500k` | Jetson average bitrate |
| `TABLOWEB_MAXRATE` | `TABLOWEB_REMOTE_MAXRATE` | `6M` / `2500k` | Bitrate ceiling |

Two profiles, chosen per viewer by their address. The "local" one assumes there is more bandwidth
than a broadcast channel needs; the "remote" one assumes the stream is climbing a domestic upload
link shared with everything else in the house.

Higher numbers mean lower quality in every one of these dials. The quality target is what usually
drives the bitrate; `maxrate` only catches the spikes. A Jetson's encoder has no quality target,
so there it is `TABLOWEB_BITRATE` that drives it, as an average, with `maxrate` as the ceiling.

## Updates

| Variable | Default | |
|---|---|---|
| `TABLOWEB_UPDATE_CHECK` | on (Windows) / off (elsewhere) | Poll GitHub for a newer release |
| `TABLOWEB_UPDATE_CHECK_HOURS` | `24` | How often to poll |
| `TABLOWEB_UPDATE_REPO` | `ksaye/tablo-web` | `owner/repo` to check against |

Only the **Windows installer** can act on this: it downloads the newer release's MSI and runs
`msiexec /qn` when you click *Update now* in the web UI, and the MSI's own service control stops
TabloWeb, replaces the files and starts it again. A Docker deployment updates by pulling a new
image; a Linux checkout updates with `git pull`; neither wants a background job phoning GitHub on
their behalf, so the check defaults off on both and the banner never appears — `available` in
`GET /api/update` is always `false` there even with the check turned on, since there is nothing
for it to install. See [the Windows section of the README](../README.md#quick-start-windows).

A read-only site (`TABLOWEB_NO_LOGIN`) shows no banner and refuses the install, since it would
restart the service at any visitor's say-so; run the new MSI on the server instead.
