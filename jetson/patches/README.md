# nvmpi patches

`Dockerfile.jetson` builds ffmpeg with [jetson-ffmpeg](https://github.com/Keylost/jetson-ffmpeg)'s
nvmpi codecs, pinned to a commit, and applies every `*.patch` here to that tree with `patch -p1`
before anything is built from it.

| Patch | What it does |
|---|---|
| `0001-nvmpi-captions-aspect-ratio-lazy-load.patch` | Closed captions, the sample aspect ratio and the colour description through `h264_nvmpi`; libnvmpi loaded on demand; a clean error when the encoder device cannot be opened |

Without it, `h264_nvmpi` drops the A/53 closed captions that libx264, `h264_nvenc` and `h264_vaapi`
all carry from the broadcast into the H.264 stream (so the player's CC button never appears), and
it never writes a sample aspect ratio, so anamorphic SD channels play stretched or squashed. The
encoder's own header writer cannot carry the colour description either (it labels everything
BT.601), so the patch writes both through FFmpeg's `h264_metadata` filter instead. And
because ffmpeg was linked against libnvmpi, and through it the L4T libraries, ffmpeg would not start
at all without the Jetson's devices: no software fallback, not even `ffmpeg -version`. The patch
loads libnvmpi when an nvmpi codec is opened instead.

## Moving to a newer jetson-ffmpeg

1. Change `JETSON_FFMPEG_COMMIT` and `JETSON_FFMPEG_SHA256` in `Dockerfile.jetson`.
2. Check the patch still applies: `patch -p1 --dry-run -d <jetson-ffmpeg checkout> < 0001-*.patch`.
3. If it does not, re-apply the changes by hand in a checkout of the new commit and regenerate the
   patch with `git diff`, keeping the description at the top.
4. Rebuild, then confirm the captions, aspect ratio and colour description still come through.
   `docs/encoding.md` has the checks.
