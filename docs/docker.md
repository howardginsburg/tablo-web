# Running in Docker

```bash
docker compose up -d
docker compose logs -f
```

Then open <http://localhost:8787>. The first page is the sign-in; use your Tablo account.

The image is built from the `Dockerfile` here — a two-stage build that publishes the app with the
.NET SDK and runs it on the ASP.NET runtime image, with Debian's ffmpeg installed alongside.

## What to mount

| Path | Why |
|---|---|
| `/config` | The encrypted Tablo credentials and the data-protection keys. **Mount this.** Without it, every `docker compose up --build` signs everyone out and forgets the DVR. |
| `/var/tmp/tabloweb-stream` | Transcoded segments. Fine inside the container; mount a disk if the container filesystem is small. Allow a few GB per concurrent viewer — a recording keeps every segment it has transcoded so that seeking works. |
| `/var/tmp/tabloweb-mosaic` | Multi-view's tiled output. Nothing to mount in practice: it is a 40-second sliding window, so it stays small. |
| `/downloads` | Recordings made downloadable (see [Downloads](configuration.md#downloads)). **Mount this** if you use them, or rebuilding the container deletes them. Allow about 1.6–1.9 GB per hour kept at 1080p or 4 GB per hour of HD kept as Original, and 4 GB per hour of HD more while an MP4 is being made. |

Do not put the stream directory on tmpfs unless you have RAM to spare: a two-hour recording at
3 Mbps is about 2.7 GB, and it is all held while someone is watching.

## Networking

The default is a normal bridge network with port 8787 published. The DVR is found through Tablo's
cloud API, which hands back its address on your network, so outbound NAT is all the container
needs — no discovery protocol is involved in finding the DVR.

The one thing a bridge network cannot carry is **network discovery** (UDP broadcasts on port 8788),
which is how apps like [Tablo for Fire TV](https://github.com/ksaye/tablo-firetv) find the server to
offer multi-view. If you want that, run the container with host networking instead of publishing
ports:

```yaml
services:
  tabloweb:
    network_mode: host
    # and remove the `ports:` section
```

## NVIDIA

Needs the NVIDIA driver on the host and the
[NVIDIA Container Toolkit](https://docs.nvidia.com/datacenter/cloud-native/container-toolkit/latest/install-guide.html).

```bash
docker compose -f docker-compose.yml -f docker-compose.nvidia.yml up -d
```

The overlay asks for the `video` capability as well as `compute`. That is the one that carries
NVENC — without it the card appears inside the container but the encoder does not exist, which
looks exactly like a missing driver.

Confirm it took:

```bash
docker compose logs | grep -i encoding
# → Encoding on the GPU (h264_nvenc, CUDA_VISIBLE_DEVICES=…)
nvidia-smi     # while something is playing: an ffmpeg using the encoder
```

With more than one card, set `TABLOWEB_GPU` to a UUID from `nvidia-smi -L`. Not an index: CUDA
orders devices by capability by default, so an index can select a different card from the one you
meant, and quietly take an encoder away from whatever else was using it.

## NVIDIA Jetson

A Jetson has NVIDIA's video encoder but not the desktop driver stack, so the NVIDIA overlay above
does not apply: `h264_nvenc` needs CUDA's video SDK, and a Jetson's encoder is reached through the
L4T Multimedia API instead. `Dockerfile.jetson` builds ffmpeg with
[jetson-ffmpeg](https://github.com/Keylost/jetson-ffmpeg)'s `h264_nvmpi` encoder for that, patched
to keep closed captions, the aspect ratio and the colour description (see
[jetson/patches](../jetson/patches/README.md)).
The L4T libraries and device nodes are not in the image: the NVIDIA container runtime mounts the
host's when the container starts, so the image follows whatever L4T the host has.

Built and measured on a Jetson AGX Xavier with JetPack 5.1 (L4T R35.6), which installs the NVIDIA
container runtime. Other JetPack 5 Jetsons with a hardware encoder may work the same way, untested.

```bash
git clone https://github.com/ksaye/tablo-web.git
cd tablo-web
cp .env.example .env      # then set TABLOWEB_DATA_DIR and TZ
sudo mkdir -p /srv/tablo-web/config /srv/tablo-web/scratch /srv/tablo-web/downloads
sudo chown -R 1000:1000 /srv/tablo-web && sudo chmod 700 /srv/tablo-web/config
docker compose up -d --build
```

`.env` names the compose files, so plain `docker compose`, run in the checkout, picks up the Jetson
overlay. The first build compiles ffmpeg, which takes a while on a Jetson. After that only what
changed is rebuilt, and ffmpeg only when `Dockerfile.jetson` or `jetson/patches/` change, so most
[updates](#updating) take minutes.

Confirm it took:

```bash
docker compose logs | grep -i encod
# → Encoding on the Jetson's video encoder (h264_nvmpi)
sudo tegrastats    # while something is playing: NVENC appears, with its clock
```

What is different from the other GPU paths:

- **Only the encode is on the Jetson.** Decoding and deinterlacing stay in software:
  `mpeg2_nvmpi` measured *more* CPU than the software decoder (it copies every frame back), loses
  the interlaced flag so the deinterlacer cannot tell what to touch, and drops the captions.
  `TABLOWEB_HWDECODE` does nothing here.
- **`bwdif`, not `yadif`.** FFmpeg's `bwdif` has ARM NEON code and `yadif` has none, which halves
  the CPU on a 1080i channel. The overlay sets `TABLOWEB_DEINTERLACER=bwdif`.
- **A bitrate, not a quality target.** The encoder has no CQ/CRF mode, so it encodes at an average
  of `TABLOWEB_BITRATE` (4 Mbps local, 1.5 Mbps remote) under the usual `maxrate` ceiling.
- **Not root.** The container runs as uid 1000 with the host's `video` group (gid 44 on L4T), which
  owns the encoder's device nodes, on a read-only root filesystem. That is why the data directory
  has to exist, owned by 1000, before the first start.

Without the runtime, or without access to the devices, the startup test encode fails and says
why (`NvRmMemInitNvmap failed with Permission denied` means the `video` group is missing), and
the app carries on in software. On a Jetson's CPU that is slow: x264 could not quite keep one
1080i channel at realtime.

`NUGET_SOURCE` in `.env` points the image build at a NuGet mirror or proxy feed, for where
nuget.org is not reachable or not allowed.

## Intel Quick Sync and AMD (VA-API)

```bash
docker compose -f docker-compose.yml -f docker-compose.vaapi.yml up -d
```

This only needs `/dev/dri` passed through. If `renderD128` is not the right node — a machine with
integrated *and* discrete graphics usually has `renderD129` too — set `TABLOWEB_VAAPI_DEVICE`.
`vainfo --display drm --device /dev/dri/renderD128` on the host tells you which is which.

The container runs as root, which can open the render node. If you run it as a normal user
instead, that user needs the host's `render` group by numeric gid (`group_add: ["993"]` or
whatever `getent group render` says) — group *names* inside the container mean nothing.

## Putting it on the internet

The sign-in is the only thing between the internet and your recordings. If you expose this:

- **Terminate TLS in front of it** and set `TABLOWEB_COOKIE_SECURE=1`.
- **Pass through `X-Forwarded-For` and `X-Forwarded-Proto`.** The app honours both. Without the
  first, every viewer looks local and gets the high-bitrate profile through your upload link;
  without the second, the app cannot tell that the browser is on https.
- **Turn off proxy buffering and raise the timeouts.** This is carrying HLS segments, and a fresh
  transcode takes several seconds to produce its first playlist.

An nginx location that does all of that:

```nginx
location / {
    proxy_pass http://127.0.0.1:8787;
    proxy_http_version 1.1;
    proxy_set_header Host              $host;
    proxy_set_header X-Real-IP         $remote_addr;
    proxy_set_header X-Forwarded-For   $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
    proxy_buffering off;
    proxy_read_timeout 300s;
    proxy_send_timeout 300s;
}
```

Consider also whether the internet needs to reach it at all: a VPN back into the house (Tailscale,
WireGuard, headscale) gives the same result with nothing exposed, and addresses in
`100.64.0.0/10` are already treated as local, so VPN viewers get full quality.

## Updating

```bash
git pull
docker compose up -d --build
```

Sessions survive if `/config` is mounted. Anything that was playing stops — the container is
replaced, and with it every ffmpeg.

**Restart once and leave it.** Each start kicks off a full guide load in the background, which is
hundreds of calls to a small appliance. Doing that twice in quick succession has been enough to
make a Tablo stop answering altogether for ten minutes.

## Health

`/healthz` answers `{"ok":true}` as soon as the web server is up, without asking the DVR
anything. That is deliberate: a Tablo that is unreachable, or still loading its guide, is not the
container being unhealthy, and a health check that fails then would restart the app into exactly
the loop it should be avoiding.

`/healthz/tablo` is the DVR's health, for a monitor such as Uptime Kuma rather than the
container's healthcheck. It answers 200 while all is well and 503 when:

- the Tablo has not answered anything for 5 minutes (a request that gets no reply, or a reply of
  500 or more, is not an answer), or the server has not been able to connect to it for as long;
- the guide has not loaded completely within 30 minutes of the server starting, or its last
  complete load is more than 27 hours old: a day, plus the hours a failed nightly reload spends
  retrying;
- nobody has signed in to a Tablo account.

```json
{
  "ok": false,
  "problem": "The Tablo has not answered for 7 minutes.",
  "lastAnswer": "2026-12-27T17:55:02Z",
  "guideLoaded": "2026-12-27T08:02:09Z"
}
```

It asks the Tablo nothing itself. It goes by the calls the server makes anyway, which include
fetching the recordings list every two minutes, so it can be polled as often as a monitor likes.
Like `/healthz` it needs no sign-in, and it gives away nothing but those times and the reason. The
page shows the same reason in a banner, with the status dot red.
