using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using TabloWeb;
using TabloWeb.Services;

// ---------------------------------------------------------------------------------------------
// Tablo web — a browser front end for the Tablo 4th-generation DVR.
//
// Shows the 14-day guide, everything recorded, and what is on live, and plays any of it in the
// browser by transcoding through ffmpeg (see StreamManager for why that is unavoidable). It can
// also record, from the guide or the player, and make downloads, unless it is read-only.
//
// You sign in with the Tablo account itself (see Login.cs); that same sign-in is what connects
// the server to the DVR. The gate covers the page, the artwork and the video segments alike.
// ---------------------------------------------------------------------------------------------

LoadDotEnv();

var builder = WebApplication.CreateBuilder(args);
// A no-op everywhere except when Windows Services Control Manager launches the exe: then it
// swaps in a lifetime that reports status back to the SCM instead of writing to a console nobody
// can see. Safe to call unconditionally on every platform.
builder.Host.UseWindowsService();
builder.WebHost.UseUrls(Environment.GetEnvironmentVariable("TABLOWEB_URLS") ?? "http://0.0.0.0:8787");
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "yyyy-MM-dd HH:mm:ss "; });
// A Windows service's console goes nowhere, so keep the same log in a file there as well.
FileLogProvider.AddTo(builder.Logging);
// Every open tab polls status, and each poll is four framework log lines. Keep the journal to
// our own messages and anything that actually went wrong.
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
// One guide load is hundreds of device calls, and HttpClient narrates every one of them at Info.
builder.Logging.AddFilter("System.Net.Http", LogLevel.Warning);
// Data protection warns on every start that the keys are not themselves encrypted. On Linux
// there is nothing to encrypt them with; the config directory is kept owner-only instead.
builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Error);

builder.Services.AddSingleton<TabloSession>();
builder.Services.AddSingleton<StreamManager>();
builder.Services.AddSingleton<MosaicManager>();
builder.Services.AddSingleton<DownloadManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DownloadManager>());
builder.Services.AddHostedService<Warmer>();
builder.Services.AddHostedService<Discovery>();
builder.Services.AddHttpClient("device").ConfigurePrimaryHttpMessageHandler(
    // Snapshot images come from a raw LAN IP; a system proxy would refuse to route it.
    () => new SocketsHttpHandler { UseProxy = false, Proxy = null });
// Copying a whole recording off the Tablo takes minutes, so no overall timeout: DownloadManager
// gives up on a connection that stalls instead.
builder.Services.AddHttpClient("tablo-copy", c => c.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseProxy = false, Proxy = null });
builder.Services.AddHttpClient("github", c =>
{
    // The GitHub API 403s any request with no User-Agent at all.
    c.DefaultRequestHeaders.UserAgent.ParseAdd($"TabloWeb/{UpdateChecker.CurrentVersion}");
    c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    // Generous on purpose: the same client also pulls the MSI asset itself (tens of MB) when an
    // install is requested, not just the small release-metadata JSON.
    c.Timeout = TimeSpan.FromMinutes(5);
});
builder.Services.AddSingleton<UpdateChecker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateChecker>());
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});
builder.AddTabloLogin();

var app = builder.Build();
app.UseForwardedHeaders();
app.UseTabloLogin();
app.UseDefaultFiles();
// Ask the browser to check back before reusing the page, script or styles. Without a rule it
// guesses how long they stay fresh — a day or more for files that have not changed in weeks — so
// after an upgrade a visitor could run the old script against the new page, or the reverse. An
// unchanged file costs a 304 and nothing more.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache"
});
app.MapLoginEndpoints();

CredentialStore.Use(app.Services.GetRequiredService<IDataProtectionProvider>());

var tablo = app.Services.GetRequiredService<TabloSession>();
var streams = app.Services.GetRequiredService<StreamManager>();
var mosaics = app.Services.GetRequiredService<MosaicManager>();
var downloads = app.Services.GetRequiredService<DownloadManager>();

// Credentials from the environment or from a previous sign-in, so a restart reconnects and
// starts warming the guide without waiting for a browser.
tablo.Restore();

// ------------------------------------------------------------------------------------ updates

var updateChecker = app.Services.GetRequiredService<UpdateChecker>();

app.MapGet("/api/update", () =>
{
    var s = updateChecker.State;
    return Results.Ok(new
    {
        supported = OperatingSystem.IsWindows(),
        enabled = UpdateChecker.Enabled,
        currentVersion = UpdateChecker.CurrentVersion.ToString(),
        latestVersion = s.LatestVersion?.ToString(),
        available = s.Available,
        assetName = s.AssetName,
        assetSize = s.AssetSize,
        releaseUrl = s.ReleaseUrl,
        checkedUtc = s.CheckedUtc,
        error = s.Error,
        installing = s.Installing,
        installError = s.InstallError
    });
});

// Kicks off the download + msiexec and returns immediately — see UpdateChecker.InstallAsync for
// why this deliberately does not wait for the install to finish (msiexec stops this very
// service partway through, on purpose).
app.MapPost("/api/update/install", () =>
{
    // It restarts the service for everyone, so not at a visitor's say-so.
    if (Login.ReadOnly)
        return Results.Json(new { error = "This site is read-only: run the new installer on the server itself." },
            statusCode: StatusCodes.Status403Forbidden);
    if (!OperatingSystem.IsWindows())
        return Results.BadRequest(new { error = "The installer only exists for Windows; update this install the way you deployed it (git pull, or a new Docker image)." });
    if (!updateChecker.State.Available)
        return Results.BadRequest(new { error = "No update is available." });
    if (!updateChecker.State.Installing)
        _ = updateChecker.InstallAsync(CancellationToken.None);
    return Results.Ok(new { ok = true });
});

// ------------------------------------------------------------------------------------ status

app.MapGet("/api/status", async (CancellationToken ct) =>
{
    // Storage is a device call, so a box that has gone away must not make the status endpoint
    // hang or throw — the UI relies on this to explain that very situation.
    StorageBox? storage = null;
    if (tablo.Connected)
    {
        try { storage = await tablo.StorageAsync(ct); } catch { /* reported as zero below */ }
    }

    return new StatusDto(
        tablo.Connected, tablo.State,
        tablo.Device?.Name, tablo.Device?.Host,
        tablo.ServerInfo?.Model.Name, tablo.ServerInfo?.Version,
        tablo.ServerInfo?.Model.Tuners ?? 0,
        tablo.GuideReady, tablo.GuideProgress,
        storage?.Info?.TotalBytes ?? 0, storage?.Info?.FreeBytes ?? 0,
        streams.Sessions.Count,
        tablo.NeedsCredentials,
        tablo.Problem());
});

// ---------------------------------------------------------------------------------- content

app.MapGet("/api/channels", async (bool? refresh, CancellationToken ct) =>
    (await tablo.ChannelsAsync(refresh == true, ct)).Select(ChannelDto.From).ToList());

app.MapGet("/api/recordings", async (bool? refresh, CancellationToken ct) =>
    (await tablo.RecordingsAsync(refresh == true, ct)).Select(RecordingDto.From).ToList());

// Delete a recording from the Tablo, for good. Only a path the Tablo lists among its recordings
// is passed on, and never from a read-only site. Not while it is still recording, nor while a
// download still has it to copy; what downloads have already made from it stays.
app.MapDelete("/api/recordings", async (string? path, CancellationToken ct) =>
{
    if (Login.ReadOnly)
        return Results.Json(new { error = "This site is read-only: nothing can be deleted from it." },
            statusCode: StatusCodes.Status403Forbidden);
    var recording = (await tablo.RecordingsAsync(false, ct)).FirstOrDefault(r => r.Path == path);
    if (recording is null)
        return Results.NotFound(new { error = "The Tablo has no such recording; it may have gone already." });
    if (recording.VideoDetails.State == "recording")
        return Results.Conflict(new { error = "It is still recording. It can be deleted once it has finished." });
    if (downloads.NeedsRecording(recording.Path))
        return Results.Conflict(new { error = "A download is still copying it off the Tablo. Let that finish first." });

    var shown = RecordingDto.From(recording);
    try
    {
        await tablo.DeleteRecordingAsync(recording.Path,
            string.IsNullOrWhiteSpace(shown.Subtitle) ? shown.Title : $"{shown.Title} · {shown.Subtitle}", ct);
        return Results.Ok(new { });
    }
    catch (Exception ex) { return RecordingFailed(ex, app.Logger, recording.Path); }
});

// The guide is the expensive one: ~19k airings, minutes to load on a busy box. It is loaded
// once in the background and served from memory, so rather than block a page load we answer
// 202 with progress until it is there.
app.MapGet("/api/guide", async (HttpContext http, string? start, double? hours, bool? refresh, CancellationToken ct) =>
{
    if (!tablo.GuideReady && refresh != true) return GuideLoading();

    var from = DateTime.TryParse(start, null,
        System.Globalization.DateTimeStyles.AdjustToUniversal |
        System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
        ? parsed : DateTime.UtcNow;
    var to = from.AddHours(hours is > 0 and <= 48 ? hours.Value : 4);

    var airings = await tablo.GuideAsync(refresh == true, ct);
    var window = airings
        .Select(AiringDto.From)
        .Where(a => a is not null && a.StartUtc < to && a.EndUtc > from)
        .Select(a => a!)
        .OrderBy(a => a.StartUtc)
        .ToList();

    return Results.Ok(new
    {
        loading = false,
        start = from,
        end = to,
        channels = (await tablo.ChannelsAsync(false, ct)).Select(ChannelDto.From).ToList(),
        airings = window
    });
});

// What is on right now, per channel. Derived from the same cached guide, so it costs nothing.
app.MapGet("/api/now", async (CancellationToken ct) =>
{
    var channels = (await tablo.ChannelsAsync(false, ct)).Select(ChannelDto.From).ToList();
    if (!tablo.GuideReady)
        return Results.Ok(channels.Select(c => new NowDto(c, null, 0)).ToList());

    var now = DateTime.UtcNow;
    var byChannel = (await tablo.GuideAsync(false, ct))
        .Select(AiringDto.From)
        .Where(a => a is not null && a!.StartUtc <= now && a.EndUtc > now)
        .GroupBy(a => a!.ChannelPath)
        .ToDictionary(g => g.Key, g => g.First()!);

    return Results.Ok(channels.Select(c =>
    {
        byChannel.TryGetValue(c.Path, out var airing);
        var progress = airing is { DurationSeconds: > 0 }
            ? Math.Clamp((now - airing.StartUtc).TotalSeconds / airing.DurationSeconds, 0, 1)
            : 0;
        return new NowDto(c, airing, progress);
    }).ToList());
});

// Everything set to record from now on, conflicts included: Recordings › Upcoming. From the
// cached guide, whose marks are checked against the Tablo's own upcoming list every five minutes
// (see TabloSession.CheckUpcomingAsync); ?refresh=true checks now.
app.MapGet("/api/upcoming", async (bool? refresh, CancellationToken ct) =>
{
    if (refresh == true) await tablo.CheckUpcomingAsync(true, ct);
    return tablo.Upcoming() is { } marked
        ? Results.Ok(new
        {
            loading = false,
            @checked = tablo.UpcomingCheckedUtc,
            airings = marked.Select(AiringDto.From).OfType<AiringDto>().ToList()
        })
        : GuideLoading();
});

// The guide search: the next two weeks, by words in the title or what is under it, or by kind.
// From memory as well. See GuideSearch.
app.MapGet("/api/guide/search", (string? q, string? kind, bool? antennaOnly) =>
{
    var text = (q ?? "").Trim();
    if (text.Length > 100) text = text[..100];
    kind = GuideSearch.Kinds.Contains(kind) ? kind : null;
    if (text.Length < 2 && kind is null)
        return Results.BadRequest(new { error = "Type at least two letters, or pick Movies, Sports or New." });
    if (tablo.AiringsAhead(antennaOnly == true) is not { } airings) return GuideLoading();

    var (total, found) = GuideSearch.Find(airings, text, kind);
    return Results.Ok(new { loading = false, total, airings = found });
});

// Until the first guide load is done there is nothing to look in: answer 202 with its progress,
// which the page shows rather than blocking.
IResult GuideLoading() => Results.Json(
    new { loading = true, progress = tablo.GuideProgress ?? 0, state = tablo.State },
    statusCode: StatusCodes.Status202Accepted);

// Snapshot images are served unauthenticated by the device, but proxying them keeps the page
// working from anywhere the site itself is reachable — including behind nginx later, where the
// browser may have no route to the Tablo at all.
app.MapGet("/api/image/{id:long}", async (long id, IHttpClientFactory factory, CancellationToken ct) =>
{
    if (!tablo.Connected) return Results.NotFound();
    var client = factory.CreateClient("device");
    var url = (await tablo.ClientAsync(ct)).SnapshotUrl(id);

    using var req = new HttpRequestMessage(HttpMethod.Get, url);
    req.Headers.TryAddWithoutValidation("User-Agent", "Tablo-FAST/1.7.0 (Mobile; iPhone; iOS 18.4)");
    using var res = await client.SendAsync(req, ct);
    if (!res.IsSuccessStatusCode) return Results.NotFound();

    var bytes = await res.Content.ReadAsByteArrayAsync(ct);
    return Results.File(bytes, res.Content.Headers.ContentType?.MediaType ?? "image/jpeg");
});

// ---------------------------------------------------------------------------------- playback

app.MapPost("/api/play", async (HttpContext http, PlayRequest request, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(request.Path))
        return Results.BadRequest(new { error = "No program was given." });
    try
    {
        // A free streaming channel is already adaptive H.264/AAC on a public CDN, which every
        // browser plays as-is. Hand the URL over and skip ffmpeg entirely — no tuner, no
        // transcode, and the player picks its own bitrate for the connection it has.
        if (TabloClient.IsFast(request.Path))
        {
            var watch = await tablo.WithRetryAsync(c => c.WatchAsync(request.Path, ct), ct);
            if (string.IsNullOrWhiteSpace(watch?.PlaylistUrl))
                return Results.Json(new { error = "That channel has no stream." },
                    statusCode: StatusCodes.Status502BadGateway);
            return Results.Ok(new PlayDto("", watch!.PlaylistUrl!, true, 0, 0));
        }

        // Encode for the road the video has to travel: full quality inside the house, a lower
        // bitrate when it is going out through the uplink.
        var remote = Caller.IsRemote(http);
        var session = await streams.StartAsync(request.Path, request.Live, request.Position ?? 0, remote, ct);
        return Results.Ok(new PlayDto(
            session.Id, $"/stream/{session.Id}/index.m3u8",
            session.Live, session.OffsetSeconds, request.Duration ?? 0));
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "Play failed for {Path}", request.Path);
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
    }
});

app.MapPost("/api/stop/{id}", (string id) => { streams.Stop(id); return Results.Ok(); });

// The page polls this so it can tell "still transcoding" apart from "the transcoder died",
// and so it knows when a recording has been fully transcoded and is freely seekable.
app.MapGet("/api/session/{id}", (string id) =>
{
    var s = streams.Get(id);
    return s is null
        ? Results.NotFound(new { error = "That playback session has ended." })
        : Results.Ok(new
        {
            id = s.Id, live = s.Live, offset = s.OffsetSeconds,
            finished = s.Finished, exitCode = s.ExitCode, lastError = s.LastError
        });
});

// Serve the transcoder's output. Each fetch is what keeps the session (and, for live, the
// tuner) alive — stop asking for segments and the reaper shuts it down.
app.MapGet("/stream/{id}/{file}", (string id, string file) =>
{
    var session = streams.Get(id);
    if (session is null) return Results.NotFound();

    // Only ever serve the plain names ffmpeg writes; never anything a caller composed.
    if (file is not "index.m3u8" && !(file.StartsWith('s') && file.EndsWith(".ts") && file.Length == 9))
        return Results.NotFound();

    var path = Path.Combine(session.Dir, file);
    if (!File.Exists(path)) return Results.NotFound();
    session.Touch();

    var type = file.EndsWith(".m3u8") ? "application/vnd.apple.mpegurl" : "video/mp2t";
    return Results.File(File.OpenRead(path), type, enableRangeProcessing: !file.EndsWith(".m3u8"));
});

// ---------------------------------------------------------------------------------- recording

// Record from the guide or the player: one airing, or a series by rule. Not on a read-only site
// (TABLOWEB_NO_LOGIN). The paths go to the DVR as they are, so only airings and series from its
// own guide are accepted.
app.MapPost("/api/record/airing", async (RecordAiringRequest request, CancellationToken ct) =>
{
    if (Login.ReadOnly) return ReadOnlyRefusal();
    var path = request.Path ?? "";
    if (TabloClient.IsFast(path))
        return Results.BadRequest(new { error = "Free streaming channels can be watched but not recorded." });
    if (!tablo.IsGuideAiring(path))
        return Results.BadRequest(new { error = "That is not in the Tablo's guide, so it cannot be recorded." });
    if (request.Record && tablo.AiringEnded(path))
        return Results.Conflict(new { error = "That has already finished." });
    try
    {
        var marks = await tablo.ScheduleAiringAsync(path, request.Record, ct);
        return Results.Ok(new { airings = marks.Select(ScheduleDto.From).ToList() });
    }
    catch (Exception ex) { return RecordingFailed(ex, app.Logger, path); }
});

app.MapGet("/api/record/series", async (string? path, CancellationToken ct) =>
{
    if (Login.ReadOnly) return ReadOnlyRefusal();
    if (path is null || !tablo.IsGuideSeries(path)) return NotASeries();
    try { return Results.Ok(new { path, rule = await tablo.SeriesRuleAsync(path, ct) }); }
    catch (Exception ex) { return RecordingFailed(ex, app.Logger, path); }
});

app.MapPost("/api/record/series", async (RecordSeriesRequest request, CancellationToken ct) =>
{
    if (Login.ReadOnly) return ReadOnlyRefusal();
    if (request.Path is not { } path || !tablo.IsGuideSeries(path)) return NotASeries();
    if (request.Rule is not ("all" or "new" or "none"))
        return Results.BadRequest(new { error = "Record all episodes, new ones, or none." });
    try
    {
        var marks = await tablo.SetSeriesRuleAsync(path, request.Rule, ct);
        // How the rule landed on the episodes still to come, so the page can say so.
        var now = DateTime.UtcNow;
        var ahead = marks.Where(a => a.SeriesPath == path &&
            TabloClient.ParseDate(a.AiringDetails.Datetime).AddSeconds(a.AiringDetails.Duration) > now).ToList();
        return Results.Ok(new
        {
            rule = request.Rule,
            scheduled = ahead.Count(a => TabloSession.Records(a.Schedule.State)),
            conflicts = ahead.Count(a => a.Schedule.State == "conflict"),
            airings = marks.Select(ScheduleDto.From).ToList()
        });
    }
    catch (Exception ex) { return RecordingFailed(ex, app.Logger, path); }
});

// ---------------------------------------------------------------------------------- downloads

// Finished recordings made into files in the background (MP4s, or the recording as it was
// broadcast), to take away and watch offline. See DownloadManager for how. A read-only site has
// none of it: nothing is listed, made or served, and the files already made wait, hidden.
app.MapGet("/api/downloads", () => Login.ReadOnly ? DownloadsOff() : Results.Ok(downloads.Snapshot()));

app.MapPost("/api/downloads", async (DownloadRequest request, CancellationToken ct) =>
{
    if (Login.ReadOnly) return DownloadsOff();
    var preset = DownloadManager.Presets.FirstOrDefault(p => p.Id == request.Preset);
    if (preset is null || string.IsNullOrWhiteSpace(request.Path))
        return Results.BadRequest(new { error = "Pick a recording and what to make of it." });
    try
    {
        // The cached list first. A recording that has only just finished may still be listed as
        // recording there, so look again at the Tablo before refusing it.
        var recording = (await tablo.RecordingsAsync(false, ct)).FirstOrDefault(r => r.Path == request.Path);
        if (recording?.VideoDetails.State != "finished")
            recording = (await tablo.RecordingsAsync(true, ct)).FirstOrDefault(r => r.Path == request.Path);
        if (recording is null)
            return Results.NotFound(new { error = "The Tablo no longer has that recording." });
        if (recording.VideoDetails.State != "finished")
            return Results.Conflict(new { error = "That is still recording. It can be made downloadable once it has finished." });
        return Results.Ok(downloads.ToDto(downloads.Enqueue(recording, preset)));
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "Could not queue a download of {Path}", request.Path);
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
    }
});

app.MapPost("/api/downloads/{id}/retry", (string id) =>
    Login.ReadOnly ? DownloadsOff()
    : downloads.Retry(id)
        ? Results.Ok(new { })
        : Results.NotFound(new { error = "That download is not waiting to be tried again." }));

app.MapDelete("/api/downloads/{id}", (string id) =>
    Login.ReadOnly ? DownloadsOff()
    : downloads.Delete(id) ? Results.Ok(new { }) : Results.NotFound(new { error = "That download has already gone." }));

// The file itself, offered as an attachment so a browser saves it rather than playing it. The name
// in the URL is only there for the browser's benefit; the id is what is looked up. HEAD as well as
// GET: download managers and some players ask for the size before they fetch.
app.MapMethods("/downloads/{id}/{name}", [HttpMethods.Get, HttpMethods.Head], (string id) =>
    !Login.ReadOnly && downloads.FileFor(id) is { } file
        ? Results.File(file.Path, file.ContentType, file.Name, enableRangeProcessing: true)
        : Results.NotFound());

// ---------------------------------------------------------------------------------- multi-view

// Several live channels tiled into one stream, composited by ffmpeg on the server (see
// MosaicManager for why it is not done in the client). One session at a time — there is one couch.
// Every pane is a tuner; this deliberately does not check for a recording conflict ("always allow,
// never yield").

static async Task<List<ChannelDto>> ResolveChannels(TabloSession t, IEnumerable<string> paths, CancellationToken ct)
{
    var all = (await t.ChannelsAsync(false, ct)).ToDictionary(w => w.Path, ChannelDto.From);
    return paths.Select(p => all.TryGetValue(p, out var c)
        ? c : new ChannelDto(p, "", "", p, null, null, TabloClient.IsFast(p))).ToList();
}

app.MapGet("/api/mosaic", async (CancellationToken ct) =>
{
    var s = mosaics.Current;
    if (s is null) return Results.Ok(new { running = false });
    return Results.Ok(new
    {
        running = true,
        id = s.Id,
        url = $"/mosaic/{s.Id}/master.m3u8",
        channels = await ResolveChannels(tablo, s.Channels, ct)
    });
});

app.MapPost("/api/mosaic", async (HttpContext http, MosaicRequest request, CancellationToken ct) =>
{
    var paths = (request.Channels ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
    if (paths.Count is < 2 or > 4)
        return Results.BadRequest(new { error = "Pick between 2 and 4 channels for multi-view." });

    try
    {
        var s = await mosaics.StartAsync(paths, Caller.IsRemote(http), ct);
        return Results.Ok(new
        {
            id = s.Id,
            url = $"/mosaic/{s.Id}/master.m3u8",
            channels = await ResolveChannels(tablo, s.Channels, ct)
        });
    }
    catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "Mosaic start failed");
        return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway);
    }
});

// Health, so the page can tell "still running" from "gone". No keepalive is sent: a mosaic holds
// tuners and is left to the server's idle reaper, exactly like a plain live stream.
app.MapGet("/api/mosaic/{id}", (string id) =>
{
    var s = mosaics.Get(id);
    return s is null
        ? Results.NotFound(new { error = "That multi-view session has ended." })
        : Results.Ok(new { id = s.Id, alive = s.Alive, finished = s.Finished, lastError = s.LastError });
});

app.MapPost("/api/mosaic/{id}/stop", (string id) => { mosaics.Stop(id); return Results.Ok(new { }); });

// Move the yellow "this pane has the sound" box. Cheap — a runtime command to the running
// ffmpeg, no restart. Called by the page on every audio-pane change (including the auto-cycle).
app.MapPost("/api/mosaic/{id}/audio", (string id, MosaicAudioRequest req) =>
{
    mosaics.SetAudioBox(id, req.Pane);
    return Results.Ok(new { });
});

// Serve the mosaic transcoder's output. Same strict rule as /stream: only the plain names ffmpeg
// writes, never anything a caller composed.
app.MapGet("/mosaic/{id}/{file}", (string id, string file) =>
{
    var session = mosaics.Get(id);
    if (session is null) return Results.NotFound();

    var ok = file == "master.m3u8"
        || System.Text.RegularExpressions.Regex.IsMatch(file, @"^index-[A-Za-z0-9]+\.m3u8$")
        || System.Text.RegularExpressions.Regex.IsMatch(file, @"^index-[A-Za-z0-9]+-s\d{5}\.ts$");
    if (!ok) return Results.NotFound();

    var path = Path.Combine(session.Dir, file);
    if (!File.Exists(path)) return Results.NotFound();
    session.Touch();

    var type = file.EndsWith(".m3u8") ? "application/vnd.apple.mpegurl" : "video/mp2t";
    return Results.File(File.OpenRead(path), type, enableRangeProcessing: !file.EndsWith(".m3u8"));
});

app.Run();

// ------------------------------------------------------------------------------------ helpers

/// <summary>
/// Read a .env sitting next to the binary when the variables aren't already in the environment.
/// Under systemd EnvironmentFile does this; this is what makes `dotnet run` work by hand.
/// </summary>
static void LoadDotEnv()
{
    var file = Path.Combine(AppContext.BaseDirectory, ".env");
    if (!File.Exists(file)) return;
    foreach (var raw in File.ReadAllLines(file))
    {
        var line = raw.Trim();
        if (line.Length == 0 || line.StartsWith('#')) continue;
        var eq = line.IndexOf('=');
        if (eq <= 0) continue;
        var key = line[..eq].Trim();
        var value = line[(eq + 1)..].Trim().Trim('"');
        if (Environment.GetEnvironmentVariable(key) is null)
            Environment.SetEnvironmentVariable(key, value);
    }
}

static IResult NotASeries() =>
    Results.BadRequest(new { error = "That is not a series in the Tablo's guide." });

static IResult ReadOnlyRefusal() =>
    Results.Json(new { error = "This site is read-only: nothing can be recorded from it." },
        statusCode: StatusCodes.Status403Forbidden);

static IResult DownloadsOff() =>
    Results.NotFound(new { error = "Downloads are switched off on a read-only site." });

/// <summary>Why a recording change did not happen, in words the page can show.</summary>
static IResult RecordingFailed(Exception ex, ILogger log, string path)
{
    log.LogWarning("Recording change for {Path} failed: {Message}", path, ex.Message);
    return ex switch
    {
        // A free streaming channel: the DVR has nothing it could record.
        NotSupportedException => Results.BadRequest(new { error = ex.Message }),
        TabloHttpException { Status: 404 } => Results.NotFound(new { error = "The Tablo no longer lists that." }),
        TabloHttpException t => Results.Json(new { error = $"The Tablo refused that (HTTP {t.Status})." },
            statusCode: StatusCodes.Status502BadGateway),
        _ => Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status502BadGateway)
    };
}

public sealed record PlayRequest(string Path, bool Live, double? Position, int? Duration);

public sealed record RecordAiringRequest(string? Path, bool Record);

public sealed record RecordSeriesRequest(string? Path, string? Rule);

public sealed record DownloadRequest(string? Path, string? Preset);

public sealed record MosaicRequest(string[]? Channels);

public sealed record MosaicAudioRequest(int Pane);

/// <summary>Loads the guide and recordings in the background so the first visitor isn't the one who waits.</summary>
public sealed class Warmer(TabloSession session) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => session.WarmAsync(stoppingToken);
}
