# Encoding

Every viewer costs one ffmpeg process. What that process costs depends almost entirely on whether
it is using a GPU, and this is the single decision that determines what hardware you need.

## Why transcoding is unavoidable

The Tablo serves HLS already, which makes it look as though a browser could just play it. It
cannot. The payload is what came off the aerial: **MPEG-2 video with AC3 audio**, usually
interlaced. No browser decodes either codec. So every playback request starts an ffmpeg that
pulls the Tablo playlist and writes out a fresh H.264/AAC HLS tree:

```
Tablo HLS ──▶ deinterlace (yadif or bwdif, only frames marked interlaced)
          ──▶ optional downscale
          ──▶ H.264  (nvenc / vaapi / nvmpi / libx264)
          ──▶ AAC stereo
          ──▶ HLS on disk ──▶ browser
```

Live streams use a sliding window of six segments and run at 1x. Recordings keep every segment
so the viewer can seek back through what has been transcoded, and run at 3x realtime — enough to
stay comfortably ahead without burning cores rendering hours nobody will watch.

## The choice

`TABLOWEB_ENCODER` takes:

- **`auto`** (default) — try NVENC, then VA-API, then a Jetson's encoder, then software.
- **`cpu`** — software only. The honest choice on a machine with no usable GPU: it skips the
  probes that are going to fail.
- **`nvenc`** — NVIDIA.
- **`vaapi`** — Intel Quick Sync or AMD on Linux.
- **`jetson`** — an NVIDIA Jetson's own encoder (`h264_nvmpi`), using the ffmpeg that
  `Dockerfile.jetson` builds. See [below](#nvidia-jetson).

Each is confirmed by actually encoding thirty frames of colour bars at startup. This matters more
than it sounds: `ffmpeg -encoders` will happily list `h264_nvenc` on a machine with no NVIDIA
driver, and inside a container the render node may exist but not be readable. A failed probe logs
one line explaining why and falls back to software, so a bad guess degrades rather than breaks.

## What it costs

Measured on one 720p59.94 channel — the expensive case, because of the frame rate — with an
NVIDIA Quadro P620:

| Configuration | CPU | Bitrate |
|---|---|---|
| `libx264 -preset veryfast` | **217% of a core** | 2.2 Mbps |
| `h264_nvenc`, software decode | **25%** | 3.7 Mbps |
| `h264_nvenc` + `mpeg2_cuvid` + `yadif_cuda` | **9%** | 2.9 Mbps |

The middle row is the default when NVENC is available: about eight times cheaper than software,
while keeping the *software* MPEG-2 decoder, which is noticeably more forgiving of a weak
over-the-air signal than nvdec is. `TABLOWEB_HWDECODE=1` moves decoding to the GPU as well — try
it, and turn it back off if a marginal channel starts breaking up.

VA-API has not been measured here, but sits in the same territory: a fixed-function encoder, a
few percent of a core, essentially free.

## NVIDIA Jetson

Measured 2026-11-13 on a Jetson AGX Xavier (JetPack 5.1 / L4T R35.6) in its `MODE_30W_ALL` power
mode, which holds all eight Carmel cores to 1.19 GHz (MAXN allows 2.27), in the Jetson image
(`Dockerfile.jetson`, ffmpeg 8.1.3). One transcode each, to H.264 plus AAC stereo, from synthetic
broadcast-like MPEG-2 at 15 Mbps with AC3 audio: CPU per second of video, and how far above
realtime it ran flat out.

| Source | Pipeline | CPU | Speed |
|---|---|---|---|
| 1080i | software decode, `yadif`, `h264_nvmpi` | 201% of a core | 1.8x |
| 1080i | software decode, **`bwdif`**, `h264_nvmpi` (the default here) | **96%** | 2.8x |
| 1080i | `mpeg2_nvmpi` decode, `bwdif` on every frame, `h264_nvmpi` | 171% | 1.3x |
| 1080i | software decode, `bwdif`, `libx264 veryfast` | 459% | **0.9x** |
| 720p60 | software decode, `h264_nvmpi` | 76% | 2.5x |
| 720p60 | `mpeg2_nvmpi` decode, `h264_nvmpi` | 153% | 1.3x |
| 720p60 | software decode, `libx264 veryfast` | 346% | 1.1x |

What that says:

- **The encoder is the win:** about a fifth of the CPU of x264, which on these cores cannot
  quite keep a single 1080i channel at realtime.
- **The deinterlacer is the next biggest thing.** FFmpeg has NEON code for `bwdif` and none for
  `yadif`, so on ARM `bwdif` costs half as much. The Jetson overlay sets
  `TABLOWEB_DEINTERLACER=bwdif`.
- **Hardware decoding is a loss here.** `mpeg2_nvmpi` hands frames back through a CPU copy, which
  costs more than decoding MPEG-2 in software. It also marks every frame progressive, so the
  deinterlacer has to process everything blind, and it drops the closed captions. So decoding
  stays in software and `TABLOWEB_HWDECODE` is not wired up for the Jetson.

The Jetson's encoder has no constant-quality mode, so it runs VBR at an average of
`TABLOWEB_BITRATE` (4 Mbps on the LAN, 1.5 Mbps remote) under the usual `maxrate` ceiling, as
High profile, level 4.1. nvmpi would otherwise signal level 5.1, which some TV browsers refuse.
There are no B-frames: nvmpi stamps each packet's decode time with its presentation time, which
reordered frames would break.

On real channels, from a Tablo 4G DUAL over Ethernet, in the same power mode:

| Stream | Output | CPU (ffmpeg) | Bitrate |
|---|---|---|---|
| Live 1080i (a CBS station) | 1920x1080, 29.97 fps | 85–100% of a core | 2–5 Mbps |
| Live 480i subchannel, anamorphic 16:9 | 720x480, SAR 32:27 | 51–57% | 4–4.5 Mbps |
| A 1080i recording, transcoding ahead at 3x realtime | 1920x1080, 29.97 fps | 230–265% | 4–5 Mbps |
| Multi-view: two antenna panes and one free streaming pane | 1920x1080, 30 fps | about 240% | 4–5 Mbps |

The bitrate target does not scale with the picture, so SD channels get the same average as HD:
more than they need on the LAN. Lower `TABLOWEB_BITRATE` if that matters.

**Downloads** ([configuration.md](configuration.md#downloads)) at 1080p and 720p convert with the
same encoder and settings, flat out rather than at 3x; an Original is not converted at all.
Measured 2026-11-28 on real recordings, one at a time:

| Source | Download | Speed | CPU | Size |
|---|---|---|---|---|
| 1080i (CBS) | 1080p, 4 Mbps | 3.7x realtime, 16 min per hour | about 210% | 1.6 GB per hour |
| 1080i (CBS) | 720p, 1.5 Mbps | 3.5–4x | about 350% (the scaling) | 0.6 GB per hour |
| 720p60 (CW) | 1080p (stays 720p), 4 Mbps | 2.7x, 22 min per hour | | 1.9 GB per hour |
| 720p60 (CW) | 720p, 1.5 Mbps | 2.5x, 24 min per hour | about 200% | 0.7 GB per hour |

One conversion is limited by how quickly a single encoder session turns frames around, not by the
CPU (decoding alone runs at 8–9x) or the encoder's capacity: two at once ran at 2.2–2.3x each and
three at 1.9x each. The nvmpi presets (`fast`, `ultrafast`) and deeper buffers made no
difference. Splitting a recording across parallel sessions would be the way to go faster.

Captions, aspect ratio and colour description come through by way of a patch to nvmpi
(`jetson/patches/`). The encoder's own VUI writer cannot be told the colorimetry and labels every
picture BT.601, so the patch leaves it off and has FFmpeg's `h264_metadata` filter write the
frames' sample aspect ratio and colour description into the SPS instead; colour a source does not
state is left unstated, as libx264 leaves it. To check after changing anything there, transcode a
captioned anamorphic SD clip, such as FFmpeg's `fate-suite/sub/Closedcaption_rollup.m2v`, and an
HD clip tagged BT.709, then compare:

```bash
ffprobe -v error -select_streams v -show_entries stream=profile,level,sample_aspect_ratio out.ts
ffprobe -v error -select_streams v -show_frames -show_entries frame_side_data=side_data_type out.ts | grep -c A53
ffmpeg -i out.ts -map 0:v -frames:v 1 -c copy -bsf:v trace_headers -f null - 2>&1 | grep -E 'colour_primaries|matrix_coefficients'
```

The captions count should match the source's (135 frames for that clip), and the BT.709 clip
should show `colour_primaries` and `matrix_coefficients` of 1.

## Windows

Measured 2026-09-15 on the Windows Service install (v1.1.0), software encoding only — the build
VM used has no GPU, so NVENC/VA-API could not be compared on Windows.

| Test | Hardware | CPU | Bitrate |
|---|---|---|---|
| Live, 1 channel (4.1 KDFW, 720p59.94) | Xeon Silver 4210 @ 2.2GHz, 4 vCPUs | ~130% of a core (two 15s samples: 118%, 145%) | ~1.75 Mbps |
| Multi-view, 3 panes (4.1 KDFW + 5.1 KXAS + 8.8 WFAA, mixed 720p/1080i) | same | ~142% of a core | ~2.84 Mbps |

For context, the single-channel Linux number in the table above (`libx264 veryfast`, same
channel) is **217% of a core** — measured on the *same physical CPU model*: the Windows test ran
as a KVM guest on `home.saye.org`, which is itself a dual-socket Xeon Silver 4210. Take the
comparison as a data point, not a verdict — a live broadcast's content changes shot to shot and
`crf`/`veryfast` is content-adaptive, so both CPU and bitrate genuinely drift run to run even on
identical hardware; the Windows guest was also otherwise idle, while the Linux host was running
its full service fleet at the time the 217% figure was recorded. Re-measure before sizing a
Windows box around this.

**FAST (free streaming) channels can fail on a newer ffmpeg.** Some partner CDNs (Amagi, at
least) sign ad-stitched segment URLs with a trailing query string that confuses the HLS demuxer's
`allowed_segment_extensions` safety check, added in a recent ffmpeg version — it rejects the
segment as an unrecognized extension and the whole input fails to open (`Error binding
filtergraph inputs/outputs: Invalid argument` if it's one pane of a multi-view). Reproduced with
ffmpeg 9.0.1 (the current gyan.dev Windows *essentials* build) against three different FAST
channels; antenna channels and the Tablo's own HLS are unaffected — their segment URLs are plain.
The Linux deployment's documented `ffmpeg 6.1.1` predates this check, which is presumably why it
hasn't shown up there. Not yet fixed in code; the likely fix is passing `-allowed_extensions ALL`
on FAST-channel inputs. If FAST channels break after an ffmpeg upgrade, this is why.

## Sizing without a GPU

Roughly two cores per concurrent 720p60 viewer at `veryfast`. If that does not fit, in the order
worth trying:

1. **`TABLOWEB_MAX_HEIGHT=480`.** Encoding cost falls roughly with the pixel count, so capping
   720p and 1080i at 480p is close to a halving, and on a phone it is genuinely hard to see. Only
   ever scales down; an SD channel passes through untouched.
2. **`TABLOWEB_MAX_STREAMS=1` or `2`.** Fewer people at once, rather than everyone stuttering.
3. **`TABLOWEB_X264_PRESET=superfast`** or `ultrafast`. Cheaper, at a visibly higher bitrate for
   the same picture — which matters if anyone watches from outside the house.
4. **`TABLOWEB_THREADS`.** Leave it at `0` (ffmpeg decides) unless you are deliberately keeping
   one transcode from crowding out everything else on the machine.

## Tuning the bitrate

The two profiles — local and remote — are described in
[configuration.md](configuration.md#bitrate). Two things are worth knowing before turning the
dials:

**NVENC's `cq` is a much gentler dial than x264's `crf`.** The same number means a much higher
bitrate. `-cq 23` with a 6M cap sat at 6.2 Mbps flat, nearly triple what libx264 produced for a
comparable picture. Measured ladder on that 720p60 channel:

| Setting | Average |
|---|---|
| `cq 23`, uncapped | 7.5 Mbps |
| `cq 26`, maxrate 8M | 4.0 Mbps |
| `cq 28`, maxrate 6M | 4.7 Mbps |
| **`cq 30`, maxrate 6M** (default) | **3.2 Mbps** |
| `constqp 24` | 2.4 Mbps |

**`-b:v 0` is required with NVENC**, or the quality target is ignored entirely and you get
whatever the bitrate says. It is set for you; it is only worth knowing if you go editing
`StreamManager`.

## GOP and seeking

Every profile fixes the GOP at 120 frames with scene-cut detection off. That keeps each HLS
segment starting on a keyframe and independently decodable, which is what makes seeking work at
all. Seeking within the transcoded region is a normal seek; seeking past it restarts the
transcode at the new offset, which takes about four seconds.
