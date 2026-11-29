# The Tablo 4th-generation protocol

Notes on how the 4th-generation Tablo API works, written down because there is no public
documentation for it. Everything here was worked out by watching the official apps, and verified
against a **Tablo 4G QUAD on firmware 2.2.58**. The implementation is
[`src/TabloWeb.Core/Services/TabloClient.cs`](../src/TabloWeb.Core/Services/TabloClient.cs).

This is the 4th generation only — the earlier Tablos speak something entirely different.

There are two halves: a cloud service that authenticates you, and the DVR itself, which is on
your network and does all the real work.

## 1. Cloud login

```
POST https://lighthousetv.ewscloud.com/api/v2/login/
{"email": "...", "password": "..."}
→ {"token_type": "Bearer", "access_token": "…"}
```

A failure comes back as `200` with a `code` and a `message` rather than an HTTP error, so check
the body rather than the status.

```
GET /api/v2/account/          Authorization: Bearer …
→ { profiles: [{identifier, name}], devices: [{name, serverId, url}] }
```

`url` is the DVR's address **on your network** — `http://192.168.x.x:8887`. The cloud is
effectively a directory service: it tells you where your DVR is and gives you a token to talk to
it, and after that everything is local.

Accounts keep listing hardware that was returned or replaced, so probe each device before
trusting it (see below) rather than assuming the first one is real.

```
POST /api/v2/account/select/  Authorization: Bearer …
{"pid": "<profile identifier>", "sid": "<serverId>"}
→ {"token": "…"}
```

That token — the *Lighthouse* token — is what the DVR itself wants. It expires; a valid request
suddenly returning 401 or 403 means log in again.

## 2. Talking to the DVR

Everything else is HTTP on port **8887** on your own network, and every request is signed.

```
Date:          Wed, 16 Jul 2025 14:03:22 GMT
User-Agent:    Tablo-FAST/1.7.0 (Mobile; iPhone; iOS 18.4)
Lighthouse:    <token from /account/select/>
Authorization: tablo:<device key>:<hmac>
```

The signature is HMAC-MD5, hex, lower case, over four lines:

```
METHOD \n PATH \n md5(body, or "" when there is none) \n Date
```

keyed with a fixed string. Both that key and the device key in the `Authorization` header are
constants shared by all the Tablo apps — they identify *the app*, not you. The per-account gate
is the Lighthouse token layered on top.

```
HashKey    6l8jU5N43cEilqItmT3U2M2PFM3qPziilXqau9ys
DeviceKey  ljpg6ZkwShVv8aI12E2LP55Ep8vq1uYDPvX0DdTB
```

Four things will bite you here:

- **The `Date` header is part of the signature.** Rebuild it, and the signature, on every retry.
- **The body must actually be sent** for anything signed over `md5(body)` — a `POST` whose body
  you dropped is a 401, not an empty request.
- **A query string stays out of the signature.** `PATH` is the bare path: send `?lh` in the URL
  but sign without it, or the answer is a 401.
- **A missing `User-Agent` is a 403**, even on endpoints that need no authentication at all. .NET's
  `HttpClient` sends none by default, which makes a healthy DVR look like a dead one.

### Probing

```
GET /server/info        (no authentication needed, User-Agent still required)
→ {server_id, name, version, model: {name, tuners, …}}
```

Any answer at all means the box is alive. Some endpoint-security products refuse an unknown
program's *first* connection while they evaluate it, so retry a couple of times before concluding
a device is offline.

### Listing things

The pattern throughout is **paths, then a batch resolve**:

```
GET  /guide/channels        → ["/guide/channels/123", …]
GET  /guide/airings         → ["/guide/airings/456", …]   (12,000-20,000 of them)
GET  /recordings/airings    → ["/recordings/airings/789", …]

POST /batch  ["path", "path", …]   (50 at a time)
→ {"path": {…object…}, …}
```

The guide is the expensive one: 12,000 to 20,000 airings over hundreds of batch calls, and several
minutes when the box is busy. Keep concurrency modest — four in flight is comfortable, more and
the device starts dropping connections — and cache the result for hours, not minutes. A partial
guide is better than none, so let a failed batch fail alone rather than aborting the lot.

### Watching

```
POST /guide/channels/123/watch          → {playlist_url: "http://…/…m3u8", …}
POST /recordings/airings/789/watch      → same
```

The playlist is HLS, and the payload inside it is **MPEG-2 video with AC3 audio** — or AAC 5.1,
in the recordings checked on firmware 2.2.58 — so it is not something a browser can play. The
request needs the same `User-Agent`, or you get a 403.

A recording's playlist is the whole programme at once. `playlist_url` is a master playlist naming
one media playlist, which lists every segment and ends in `#EXT-X-ENDLIST`. Each segment is an
`#EXT-X-BYTERANGE` of one of a handful of large `.ts` files: the recording as it sits on the
DVR's disk. An hour of HD was six files of about 700 MB, carved into 1,718 ranges of one to three
seconds:

```
#EXTINF:2.6026,
#EXT-X-PROGRAM-DATE-TIME:2026-11-14T01:59:49.835Z
#EXT-X-BYTERANGE:3424044@2533488
/stream/segw.ts?<token>
```

So a recording can be fetched whole with a few ranged GETs, which is how downloads copy it. The
DVR serves them as fast as its 100 Mbps port allows — about 11.5 MB/s whether over one connection
or several, ten times faster than an HD recording plays — and the token kept working through long
idle gaps.

**Starting a live stream ties up a tuner for as long as something keeps fetching segments.** There
is no explicit "stop" — stop asking and the DVR eventually releases it. Anything long-lived
should reap idle sessions itself.

A tuner that cannot lock the signal answers:

```
503 {"code":"playback_failed","details":"no_signal_lock"}
```

**How long that takes is the useful signal.** A refusal in about a second is a genuine one —
retrying it just repeats the answer. A refusal that takes ~40 seconds means the tuner really did
try, and often means the device itself is unwell rather than the channel being unreceivable. See
[troubleshooting.md](troubleshooting.md).

### Scheduling and other writes

```
PATCH /guide/series/episodes/456  {"scheduled": true}      (any airing's path; false cancels)
PATCH /guide/series/12            {"schedule": {"rule": "all" | "new" | "none"}}
PATCH /recordings/series/episodes/789  {"user_info": {"protected": true}}
DELETE /recordings/series/episodes/789                     (200 or 204; 404 if already gone)
```

An airing's path is whatever `GET /guide/airings` listed, and its shape depends on what it is:
`/guide/series/episodes/…` for an episode, `/guide/movies/airings/…` for a film and
`/guide/sports/events/…` for a game. An episode's `series_path` names its series, which is where a
rule goes; a series object reports its rule as `schedule.rule`. Every airing carries
`schedule.state`:

| State | |
|---|---|
| `none` | Not set to record |
| `scheduled` | Set to record |
| `conflict` | Set to record, but more is set to record at that time than there are tuners |
| `skipped` | An episode its series' rule passes over, as `new` does a rerun |
| `unscheduled` | An episode of a series with a rule, cancelled by itself; cancelling it again makes it `none` |

A change can move other airings' states too, so re-read the ones that could have moved with
`/batch` rather than reloading the guide. Most have moved by the time the `PATCH` returns, but not
an overlapping `conflict` that a cancel frees a tuner for: that becomes `scheduled` a second or
two later (about two seconds on a 4G DUAL), and a re-read straight away still says `conflict`.

Recording something already on starts it there and then: what the tuner was showing a viewer
before is not included. Cancelling it stops the recording, and what was recorded stays, finished.

This site uses the first two to record from the guide and the player, and the `DELETE` to delete a
recording, with a recording's path as `GET /recordings/airings` listed it.

### What is set to record

```
GET /views/guide/upcoming?lh   → [{"key": <day>, "contents": [<airing ID>, …]}, …]
```

The list Tablo's own apps show as upcoming: everything set to record from now on, day by day,
whichever app set it, in one request where the guide would take hundreds. It names airings by
their cloud guide ID, not their path. On a 4G DUAL (2.2.58) an antenna airing reads
`LH-CEP000031286063-S21249_053_01-T1798394400`: `S21249_053_01` is the channel's
`channel_identifier` (on the channel objects from `/guide/channels`, and the cloud lineup's
`identifier`) and `1798394400` the start in Unix seconds, which together find the airing in the
guide. It does not give their state, so this site reads the list every five minutes and re-reads
the airings on it, and the ones it had marked, with `/batch`. Free streaming recordings, which the
`?lh` brings in, are on it too.
[TabloView](https://github.com/JoeDV/TabloView/blob/main/TABLO-API.md) documented the call, as
captured from Tablo's Android app.

### Odds and ends

```
GET /server/harddrives    → recording storage; the shape varies by firmware, so walk it
                            looking for size/free numbers rather than binding a model
GET /server/tuners        → do not trust `in_use`. It has been observed reading "4 of 8"
                            with nothing playing and with three streams running alike
GET /images/<id>          → snapshot artwork, unauthenticated
```

## Rate of fire

The DVR is a small appliance with a small appliance's patience. What it does when overloaded is
not to return errors — it stops answering HTTP entirely while still accepting TCP connections and
replying to pings, which makes it look like a network problem for the fifteen minutes or so it
takes to recover.

Two things reliably provoke it: a full guide load twice in quick succession, and scanning many
channels for signal in a row (each failure holds a tuner for ~40 seconds). Space out anything
that touches tuners by several seconds, and treat the guide as something you load once a day.
