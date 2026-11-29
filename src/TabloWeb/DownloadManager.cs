using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TabloWeb.Models;
using TabloWeb.Services;

namespace TabloWeb;

/// <summary>
/// Recordings turned into files to keep on a laptop, tablet or phone and watch where the Tablo
/// cannot be reached: ordinary MP4s — H.264 video and stereo AAC, nothing else — at 1080p or 720p,
/// or the Original, the recording exactly as the Tablo stored it.
///
/// Each one is a job, and jobs run in the background one at a time, in two steps:
///
///  1. **Copy.** The recording comes off the Tablo exactly as it is stored (MPEG-2, as byte ranges
///     of a handful of large files) and goes straight to disk. That is the only part that touches
///     the DVR, and it is quick: the Tablo's 100 Mbps port moves an hour of HD in about six
///     minutes. It is held to <see cref="CopyMbps"/> so live TV still gets through the same port.
///     For an Original that copy is the download, and the job ends here.
///  2. **Convert.** ffmpeg turns the copy into the MP4, with the same decoder, deinterlacer,
///     encoder and quality settings as playback (<see cref="StreamManager"/>), at a lower CPU
///     priority than anything someone is watching. A recording already kept as an Original is
///     converted from that file rather than copied again.
///
/// Every job lives in a folder of its own with a job.json, so the list survives a restart; work
/// that was cut short starts again — from the conversion, if the copy had finished. Finished files
/// are deleted <see cref="RetentionDays"/> after they were made.
/// </summary>
public sealed class DownloadManager : BackgroundService
{
    private const string TabloUserAgent = "Tablo-FAST/1.7.0 (Mobile; iPhone; iOS 18.4)";
    private const string JobFile = "job.json";
    private const string SourceFile = "source.ts";
    private const string VideoFile = "video.mp4";
    private const string OriginalFile = "original.ts";
    private const string OriginalId = "original";

    /// <summary>
    /// The choices on offer. The two sizes borrow a playback quality rather than inventing their
    /// own: 1080p is what a viewer at home gets, 720p is the away-from-home bitrate at a height that
    /// suits it. The Original has none, because nothing is converted: it is the copy itself, MPEG-2
    /// and all, which plays in VLC and the like but not in most built-in players.
    /// </summary>
    public static readonly IReadOnlyList<DownloadPreset> Presets =
    [
        new("1080p", "1080p", "The broadcast's full picture, for laptops, tablets and TVs.", 0, StreamManager.LocalQuality),
        new("720p", "720p", "About half the size. Plenty for a phone.", 720, StreamManager.RemoteQuality),
        new(OriginalId, "Original",
            "Exactly as recorded, captions and all. About 4 GB an hour of HD, and it needs a player such as VLC.",
            0, null)
    ];

    /// <summary>How long a finished file is kept. 0 keeps it until someone deletes it.</summary>
    public static readonly int RetentionDays =
        int.TryParse(Environment.GetEnvironmentVariable("TABLOWEB_DOWNLOAD_DAYS"), out var d) && d >= 0 ? d : 30;

    /// <summary>
    /// Ceiling for the copy off the Tablo, in megabits per second; 0 for none. The Tablo has a
    /// 100 Mbps port and live TV comes through the same one, so the default takes about half.
    /// </summary>
    public static readonly int CopyMbps =
        int.TryParse(Environment.GetEnvironmentVariable("TABLOWEB_DOWNLOAD_MBPS"), out var m) && m >= 0 ? m : 50;

    /// <summary>
    /// Shrinking to 720p is the costliest step of that conversion on a CPU. Bilinear is plenty for
    /// a 1.5x reduction, and measured 3.5 cores against bicubic's 3.9 on an AGX Xavier.
    /// </summary>
    private const string ScaleFlags = "bilinear";

    /// <summary>Keep this much free on the disk beyond what a job itself needs.</summary>
    private const long ReserveBytes = 2L << 30;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly object _enqueueLock = new();
    private readonly TabloSession _tablo;
    private readonly StreamManager _streams;
    private readonly HttpClient _http;
    private readonly ILogger<DownloadManager> _log;
    private readonly string _root;

    /// <summary>
    /// Why downloads are unavailable, or null when they work. A downloads folder that cannot be
    /// written — a mount owned by root, say — turns the feature off rather than the whole site.
    /// </summary>
    public string? Problem { get; }

    public DownloadManager(TabloSession tablo, StreamManager streams, IHttpClientFactory http,
        ILogger<DownloadManager> log, IHostEnvironment env)
    {
        _tablo = tablo;
        _streams = streams;
        _http = http.CreateClient("tablo-copy");
        _log = log;
        _root = Path.GetFullPath(Environment.GetEnvironmentVariable("TABLOWEB_DOWNLOAD_DIR")
                                 ?? Path.Combine(env.ContentRootPath, "downloads"));
        try
        {
            Directory.CreateDirectory(_root);
            var probe = Path.Combine(_root, ".writable");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            Load();
        }
        catch (Exception ex)
        {
            Problem = $"Downloads are unavailable: the folder {_root} cannot be used ({ex.Message}).";
            _log.LogError("{Problem}", Problem);
        }
    }

    // ------------------------------------------------------------------ what the page sees

    public DownloadsDto Snapshot()
    {
        var items = _jobs.Values.OrderByDescending(j => j.CreatedUtc).Select(ToDto).ToList();
        return new DownloadsDto(
            Presets.Select(p => new DownloadPresetDto(p.Id, p.Label, p.Hint)).ToList(),
            RetentionDays, UsedBytes(), FreeBytes(_root), items, Problem);
    }

    /// <summary>
    /// Whether a download still has this recording to copy off the Tablo, or is copying it now.
    /// Converting works from the copy, so by then the recording itself is no longer needed.
    /// </summary>
    public bool NeedsRecording(string recordingPath) =>
        _jobs.Values.Any(j => j.RecordingPath == recordingPath && j.State is DownloadState.Queued or DownloadState.Copying);

    public DownloadDto ToDto(DownloadJob job)
    {
        var queued = _jobs.Values.Where(j => j.State == DownloadState.Queued).OrderBy(j => j.CreatedUtc).ToList();
        var video = OutputOf(job);
        var ready = job.State == DownloadState.Ready;
        var progress = job.State is DownloadState.Copying or DownloadState.Converting ? job.Progress : 0;

        // Projected from this step's own pace, so it only means something once there is a pace.
        double? eta = null;
        if (progress is > 0.02 and < 1)
            eta = (DateTime.UtcNow - job.StageStartedUtc).TotalSeconds * (1 - progress) / progress;

        return new DownloadDto(
            job.Id, job.RecordingPath, job.Preset, job.Title, job.Subtitle, job.Channel, job.Aired,
            job.DurationSeconds, job.ImageId,
            job.State.ToString().ToLowerInvariant(), progress, eta,
            job.State == DownloadState.Queued ? queued.IndexOf(job) + 1 : null,
            ready && File.Exists(video) ? new FileInfo(video).Length : 0,
            job.CreatedUtc, job.CompletedUtc,
            ready && RetentionDays > 0 ? job.CompletedUtc?.AddDays(RetentionDays) : null,
            job.Error,
            ready ? $"/downloads/{job.Id}/{Uri.EscapeDataString(FileName(job))}" : null);
    }

    /// <summary>The finished file, the name to offer it under and its type, or null if there is none.</summary>
    public (string Path, string Name, string ContentType)? FileFor(string id)
    {
        if (!_jobs.TryGetValue(id, out var job) || job.State != DownloadState.Ready) return null;
        var path = OutputOf(job);
        return File.Exists(path) ? (path, FileName(job), KeepsOriginal(job) ? "video/mp2t" : "video/mp4") : null;
    }

    // ------------------------------------------------------------------ what the page asks for

    /// <summary>
    /// Queue a recording at a size, or as its Original. Asking twice for the same thing returns the
    /// job already there, and asking again for one that failed tries it again.
    /// </summary>
    public DownloadJob Enqueue(RecordingAiring recording, DownloadPreset preset)
    {
        if (Problem is not null) throw new InvalidOperationException(Problem);
        lock (_enqueueLock)
        {
            var existing = _jobs.Values.FirstOrDefault(j => j.RecordingPath == recording.Path && j.Preset == preset.Id);
            if (existing is not null)
            {
                if (existing.State == DownloadState.Failed) Retry(existing.Id);
                return existing;
            }

            var r = RecordingDto.From(recording);
            var job = new DownloadJob
            {
                Id = Guid.NewGuid().ToString("n")[..12],
                RecordingPath = r.Path,
                Preset = preset.Id,
                Title = r.Title,
                Subtitle = r.Subtitle,
                Description = r.Description,
                Channel = $"{r.ChannelNumber} {r.ChannelCallSign}".Trim(),
                Aired = r.Start,
                DurationSeconds = r.DurationSeconds,
                ImageId = r.ImageId,
                State = DownloadState.Queued,
                CreatedUtc = DateTime.UtcNow
            };
            Directory.CreateDirectory(DirOf(job));
            _jobs[job.Id] = job;
            Persist(job);
            _log.LogInformation("Download {Id} queued: {Title} at {Preset}", job.Id, DisplayTitle(job), job.Preset);
            _wake.Release();
            return job;
        }
    }

    public bool Retry(string id)
    {
        if (!_jobs.TryGetValue(id, out var job) || job.State != DownloadState.Failed) return false;
        job.Error = null;
        // To the back of the line, as if it had just been asked for.
        job.CreatedUtc = DateTime.UtcNow;
        Directory.CreateDirectory(DirOf(job));
        SetState(job, DownloadState.Queued);
        _wake.Release();
        return true;
    }

    /// <summary>Cancel a job if it is running, and remove it and its files either way.</summary>
    public bool Delete(string id)
    {
        if (!_jobs.TryRemove(id, out var job)) return false;
        job.Cancel?.Cancel();
        _log.LogInformation("Download {Id} deleted: {Title} at {Preset}", job.Id, DisplayTitle(job), job.Preset);
        // A cancelled ffmpeg may take a moment to let go of its files, and on Windows a kept Original
        // cannot go while another download is being converted from it. Its job.json goes first, so
        // a folder still here at the next start is cleared away then rather than read back in.
        TryDelete(Path.Combine(DirOf(job), JobFile));
        _ = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 10; attempt++)
            {
                try
                {
                    if (Directory.Exists(DirOf(job))) Directory.Delete(DirOf(job), recursive: true);
                    return;
                }
                catch (Exception) when (attempt < 9) { await Task.Delay(1000); }
                catch (Exception ex) { _log.LogWarning("Could not remove {Dir}: {Message}", DirOf(job), ex.Message); }
            }
        });
        return true;
    }

    // ------------------------------------------------------------------ the worker

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (Problem is not null) return;
        if (Login.ReadOnly)
        {
            // Hidden, not lost: they are back when the sign-in is, and still expire on time.
            _log.LogInformation("Downloads are off: the site is read-only (TABLOWEB_NO_LOGIN). " +
                                "Made earlier and kept, hidden: {Count}.", _jobs.Count);
            await ExpireLoopAsync(stopping);
            return;
        }
        _ = ExpireLoopAsync(stopping);
        while (!stopping.IsCancellationRequested)
        {
            var job = _jobs.Values.Where(j => j.State == DownloadState.Queued).MinBy(j => j.CreatedUtc);
            if (job is null)
            {
                try { await _wake.WaitAsync(stopping); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            await RunAsync(job, stopping);
        }
    }

    private async Task RunAsync(DownloadJob job, CancellationToken stopping)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        job.Cancel = cts;
        var dir = DirOf(job);
        var source = Path.Combine(dir, SourceFile);
        try
        {
            var original = KeepsOriginal(job);
            // No point copying gigabytes off the Tablo to find there is nothing to convert them with.
            if (!original) _streams.EnsureFfmpeg();

            // What to work from: this job's own copy, which another download of the same recording
            // may have handed on, or else a kept Original of it, which serves as well as a fresh one.
            var input = File.Exists(source) ? source : null;
            if (input is null && !original && KeptOriginalOf(job.RecordingPath) is { } kept)
            {
                _log.LogInformation("Download {Id}: converting from the Original already kept", job.Id);
                input = kept;
            }
            if (input is null)
            {
                SetState(job, DownloadState.Copying);
                await CopyAsync(job, source, cts.Token);
                input = source;
            }

            if (original)
            {
                File.Move(source, OutputOf(job), overwrite: true);
            }
            else
            {
                SetState(job, DownloadState.Converting);
                await ConvertAsync(job, input, cts.Token);
            }

            job.CompletedUtc = DateTime.UtcNow;
            SetState(job, DownloadState.Ready);
            _log.LogInformation("Download {Id} ready: {Title} at {Preset}, {Size:F2} GB", job.Id,
                DisplayTitle(job), job.Preset, new FileInfo(OutputOf(job)).Length / 1e9);
            if (File.Exists(source)) PassOnOrDelete(job, source);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            // Shutting down. Leave it queued, so it starts again next time.
            DeletePartials(dir);
            SetState(job, DownloadState.Queued);
        }
        catch (OperationCanceledException)
        {
            // Deleted by a viewer; Delete has the folder in hand.
        }
        catch (Exception ex)
        {
            job.Error = Explain(ex);
            _log.LogWarning("Download {Id} failed: {Title} at {Preset}: {Error}", job.Id, DisplayTitle(job),
                job.Preset, ex.Message);
            DeletePartials(dir);
            TryDelete(source);
            SetState(job, DownloadState.Failed);
        }
        finally
        {
            job.Cancel = null;
        }
    }

    // ------------------------------------------------------------------ step 1: copy

    private async Task CopyAsync(DownloadJob job, string target, CancellationToken ct)
    {
        var plan = await PlanAsync(job, ct);
        var total = plan.Pieces.Sum(p => p.Length ?? 0);
        var known = plan.Pieces.All(p => p.Length is not null);

        // The copy plus a converted file well under the copy's size (or just the copy, when that is
        // the download), and room to spare after both.
        var need = (long)(total * (KeepsOriginal(job) ? 1.0 : 1.5)) + ReserveBytes;
        var free = FreeBytes(_root);
        if (known && free < need)
            throw new IOException(
                $"Not enough disk space: this needs about {need / 1e9:F1} GB and {free / 1e9:F1} GB is free.");

        _log.LogInformation("Download {Id}: copying {Size:F2} GB off the Tablo in {Pieces} piece(s)",
            job.Id, total / 1e9, plan.Pieces.Count);

        var partial = target + ".part";
        var pacer = new Pacer(CopyMbps * 1_000_000 / 8.0);
        long done = 0;
        await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.Read,
                         1 << 20, useAsync: true))
        {
            for (var i = 0; i < plan.Pieces.Count; i++)
            {
                long written = 0;
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        await FetchAsync(plan.Pieces[i], () => written, n =>
                        {
                            written += n;
                            done += n;
                            job.Progress = known && total > 0 ? (double)done / total : (double)i / plan.Pieces.Count;
                        }, output, pacer, ct);
                        break;
                    }
                    catch (Exception ex) when (attempt < 5 && !ct.IsCancellationRequested && IsTransient(ex))
                    {
                        _log.LogInformation("Download {Id}: piece {Piece} of {Count} interrupted ({Message}); retrying",
                            job.Id, i + 1, plan.Pieces.Count, ex.Message);
                        await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);

                        // The Tablo may have let the stream lapse. Ask again for a fresh one; it is
                        // the same recording, so its pieces line up with the ones already copied.
                        if (ex is CopyHttpException { Status: 401 or 403 or 404 or 410 })
                        {
                            var fresh = await PlanAsync(job, ct);
                            if (fresh.Pieces.Count != plan.Pieces.Count ||
                                fresh.Pieces.Zip(plan.Pieces).Any(p => p.First.Length != p.Second.Length))
                                throw new InvalidOperationException("The recording changed while it was being copied.");
                            plan = fresh;
                        }
                    }
                }
            }
        }

        File.Move(partial, target, overwrite: true);
    }

    /// <summary>Ask the Tablo to play the recording, and turn its playlist into what to fetch.</summary>
    private async Task<CopyPlan> PlanAsync(DownloadJob job, CancellationToken ct)
    {
        var watch = await _tablo.WithRetryAsync(c => c.WatchAsync(job.RecordingPath, ct), ct);
        if (string.IsNullOrWhiteSpace(watch?.PlaylistUrl))
            throw new InvalidOperationException("The Tablo returned no playlist for this recording.");

        var uri = new Uri(watch.PlaylistUrl);
        var text = await GetTextAsync(uri, ct);

        // A master playlist names the media playlists; the Tablo offers exactly one.
        if (text.Contains("#EXT-X-STREAM-INF"))
        {
            var variant = text.Split('\n').Select(l => l.Trim())
                              .SkipWhile(l => !l.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
                              .Skip(1).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'))
                          ?? throw new InvalidDataException("The Tablo's playlist names no stream.");
            uri = new Uri(uri, variant);
            text = await GetTextAsync(uri, ct);
        }

        return CopyPlan.Parse(text, uri);
    }

    private async Task<string> GetTextAsync(Uri uri, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        // The Tablo answers 403 to anything that does not look like its own app.
        req.Headers.TryAddWithoutValidation("User-Agent", TabloUserAgent);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var res = await _http.SendAsync(req, timeout.Token);
        if (!res.IsSuccessStatusCode) throw new CopyHttpException((int)res.StatusCode);
        return await res.Content.ReadAsStringAsync(timeout.Token);
    }

    /// <summary>
    /// Copy one piece, from wherever an earlier attempt got to. A Tablo that goes quiet for a
    /// minute counts as a dropped connection rather than a slow one.
    /// </summary>
    private async Task FetchAsync(Piece piece, Func<long> written, Action<int> wrote, Stream output,
        Pacer pacer, CancellationToken ct)
    {
        var from = written();
        using var req = new HttpRequestMessage(HttpMethod.Get, piece.Uri);
        req.Headers.TryAddWithoutValidation("User-Agent", TabloUserAgent);
        if (piece.Length is long length)
            req.Headers.Range = new RangeHeaderValue(piece.Offset + from, piece.Offset + length - 1);
        else if (from > 0)
            req.Headers.Range = new RangeHeaderValue(from, null);

        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            if (!res.IsSuccessStatusCode) throw new CopyHttpException((int)res.StatusCode);
            if (req.Headers.Range is not null && res.StatusCode != HttpStatusCode.PartialContent)
                throw new InvalidDataException("The Tablo ignored the byte range it was asked for.");

            await using var body = await res.Content.ReadAsStreamAsync(stall.Token);
            var buffer = new byte[256 * 1024];
            while (true)
            {
                stall.CancelAfter(TimeSpan.FromSeconds(60));
                var n = await body.ReadAsync(buffer, stall.Token);
                if (n == 0) break;
                await output.WriteAsync(buffer.AsMemory(0, n), ct);
                wrote(n);
                await pacer.WaitAsync(n, ct);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The Tablo stopped sending.");
        }

        if (piece.Length is long expected && written() != expected)
            throw new IOException($"The Tablo sent {written()} of {expected} bytes.");
    }

    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or IOException or TimeoutException or CopyHttpException;

    // ------------------------------------------------------------------ step 2: convert

    private async Task ConvertAsync(DownloadJob job, string source, CancellationToken ct)
    {
        var preset = Presets.FirstOrDefault(p => p.Id == job.Preset)
                     ?? throw new InvalidOperationException($"Unknown size '{job.Preset}'.");
        var quality = preset.Quality
                      ?? throw new InvalidOperationException($"'{preset.Label}' is not converted.");
        var dir = DirOf(job);
        var output = Path.Combine(dir, VideoFile);
        var partial = output + ".part";

        // Below everything else on the box: the people watching TV come first. On Linux that has
        // to be nice(1) — renicing after the start would miss the threads ffmpeg has already made.
        var nice = OperatingSystem.IsLinux() && File.Exists("/usr/bin/nice");
        var psi = new ProcessStartInfo(nice ? "/usr/bin/nice" : _streams.FfmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        if (nice)
        {
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add("10");
            psi.ArgumentList.Add(_streams.FfmpegPath);
        }

        var args = new List<string> { "-hide_banner", "-nostdin", "-loglevel", "error", "-nostats", "-progress", "pipe:1", "-y" };
        args.AddRange(_streams.DecodeArgs());
        args.AddRange(["-i", source, "-map", "0:v:0", "-map", "0:a:0", "-sn", "-dn"]);

        // Just the picture and the sound. The broadcast's captions ride along with every decoded
        // frame and the encoders would write them back into the video; drop them first. (Frames
        // decoded on an NVIDIA card arrive without them.)
        var filters = _streams.VideoFilters(preset.MaxHeight, ScaleFlags);
        if (!_streams.DecodesOnGpu) filters = "sidedata=mode=delete:type=A53_CC," + filters;
        args.AddRange(["-vf", filters]);
        args.AddRange(StreamManager.VideoEncoderArgs(_streams.Encoder, quality));
        if (_streams.WantsPixelFormat) args.AddRange(["-pix_fmt", "yuv420p"]);
        args.AddRange(["-c:a", "aac", "-ac", "2", "-b:a", quality.AudioRate]);

        // What a file browser or a player shows for it, rather than a bare file name.
        args.AddRange(["-metadata", $"title={DisplayTitle(job)}", "-metadata", $"show={job.Title}"]);
        if (!string.IsNullOrWhiteSpace(job.Channel)) args.AddRange(["-metadata", $"network={job.Channel}"]);
        if (TabloClient.ParseDate(job.Aired) is var aired && aired != DateTime.MinValue)
            args.AddRange(["-metadata", $"date={aired.ToLocalTime():yyyy-MM-dd}"]);
        if (!string.IsNullOrWhiteSpace(job.Description)) args.AddRange(["-metadata", $"description={job.Description}"]);

        // The index at the front, so a player can start and seek before reading the whole file.
        args.AddRange(["-movflags", "+faststart", "-f", "mp4", partial]);
        foreach (var a in args) psi.ArgumentList.Add(a);
        _streams.PrepareGpu(psi);

        using var proc = new Process { StartInfo = psi };
        var errors = new StringBuilder();
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (errors)
            {
                errors.AppendLine(e.Data);
                if (errors.Length > 8000) errors.Remove(0, errors.Length - 4000);
            }
        };

        proc.Start();
        if (!nice)
        {
            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception ex) { _log.LogDebug("Could not lower ffmpeg's priority: {Message}", ex.Message); }
        }
        proc.BeginErrorReadLine();

        var duration = Math.Max(1, job.DurationSeconds);
        var lastAdvance = DateTime.UtcNow;
        double position = 0;
        var reader = Task.Run(async () =>
        {
            while (await proc.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                if (!line.StartsWith("out_time_us=", StringComparison.Ordinal) ||
                    !long.TryParse(line.AsSpan(12), out var us) || us <= 0) continue;
                var seconds = us / 1e6;
                if (seconds > position)
                {
                    position = seconds;
                    lastAdvance = DateTime.UtcNow;
                    job.Progress = Math.Min(0.999, seconds / duration);
                }
            }
        }, ct);

        try
        {
            // A wedged encoder spins rather than exits, so watch for progress, not just for an end.
            while (!proc.HasExited)
            {
                await Task.WhenAny(proc.WaitForExitAsync(ct), Task.Delay(TimeSpan.FromSeconds(15), ct));
                ct.ThrowIfCancellationRequested();
                if (!proc.HasExited && DateTime.UtcNow - lastAdvance > TimeSpan.FromMinutes(5))
                    throw new TimeoutException("The converter stopped making progress.");
            }
            await proc.WaitForExitAsync(ct);
        }
        finally
        {
            if (!proc.HasExited)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            }
        }

        try { await reader; } catch (OperationCanceledException) { /* the exit already said it all */ }

        if (proc.ExitCode != 0)
        {
            string tail;
            lock (errors) tail = errors.ToString().Trim();
            var last = tail.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
            throw new InvalidOperationException("Converting failed: " + (last ?? $"ffmpeg exited with {proc.ExitCode}."));
        }

        File.Move(partial, output, overwrite: true);
    }

    // ------------------------------------------------------------------ bookkeeping

    /// <summary>
    /// Another download of the same recording (the other size, or its Original) may be waiting its
    /// turn; hand it this copy rather than fetching the same gigabytes off the Tablo again.
    /// </summary>
    private void PassOnOrDelete(DownloadJob job, string source)
    {
        var heir = _jobs.Values
            .Where(j => j.State == DownloadState.Queued && j.RecordingPath == job.RecordingPath &&
                        !File.Exists(Path.Combine(DirOf(j), SourceFile)))
            .MinBy(j => j.CreatedUtc);
        if (heir is not null)
        {
            try
            {
                File.Move(source, Path.Combine(DirOf(heir), SourceFile));
                return;
            }
            catch (Exception ex)
            {
                _log.LogInformation("Could not pass the copy on to download {Id}: {Message}", heir.Id, ex.Message);
            }
        }
        TryDelete(source);
    }

    private async Task ExpireLoopAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            do
            {
                try { Expire(); }
                catch (Exception ex) { _log.LogWarning("Clearing out old downloads failed: {Message}", ex.Message); }
            }
            while (await timer.WaitForNextTickAsync(stopping));
        }
        catch (OperationCanceledException) { /* shutting down */ }
    }

    private void Expire()
    {
        if (RetentionDays <= 0) return;
        var cutoff = DateTime.UtcNow.AddDays(-RetentionDays);
        foreach (var job in _jobs.Values)
        {
            var old = job.State switch
            {
                DownloadState.Ready => job.CompletedUtc < cutoff,
                DownloadState.Failed => job.CreatedUtc < cutoff,
                _ => false
            };
            if (old && Delete(job.Id))
                _log.LogInformation("Download {Id} was older than {Days} days", job.Id, RetentionDays);
        }
    }

    /// <summary>Read the jobs back in. Anything that was mid-way when the server stopped starts again.</summary>
    private void Load()
    {
        foreach (var dir in Directory.EnumerateDirectories(_root))
        {
            var name = Path.GetFileName(dir);
            // Only folders this created: twelve hex digits. Anything else in here is not ours to judge.
            if (name.Length != 12 || !name.All(Uri.IsHexDigit)) continue;

            DownloadJob? job = null;
            try { job = JsonSerializer.Deserialize<DownloadJob>(File.ReadAllText(Path.Combine(dir, JobFile)), Json); }
            catch (Exception ex) when (ex is IOException or JsonException) { /* handled below */ }

            if (job is null || job.Id != name ||
                (job.State == DownloadState.Ready && !File.Exists(OutputOf(job))))
            {
                _log.LogInformation("Removing unusable download folder {Dir}", dir);
                try { Directory.Delete(dir, recursive: true); } catch { /* try again next start */ }
                continue;
            }

            if (job.State is DownloadState.Copying or DownloadState.Converting)
            {
                DeletePartials(dir);
                job.State = DownloadState.Queued;
                _jobs[job.Id] = job;
                Persist(job);
                continue;
            }
            if (job.State == DownloadState.Failed) TryDelete(Path.Combine(dir, SourceFile));
            _jobs[job.Id] = job;
        }

        var waiting = _jobs.Values.Count(j => j.State == DownloadState.Queued);
        if (_jobs.Count > 0)
            _log.LogInformation("Downloads in {Root}: {Count}, {Waiting} waiting", _root, _jobs.Count, waiting);
    }

    private void SetState(DownloadJob job, DownloadState state)
    {
        job.State = state;
        job.Progress = 0;
        job.StageStartedUtc = DateTime.UtcNow;
        Persist(job);
    }

    private void Persist(DownloadJob job)
    {
        // A job deleted while it was running must not write its folder back into existence.
        if (!_jobs.ContainsKey(job.Id) || !Directory.Exists(DirOf(job))) return;
        try
        {
            var temp = Path.Combine(DirOf(job), JobFile + ".tmp");
            File.WriteAllText(temp, JsonSerializer.Serialize(job, Json));
            File.Move(temp, Path.Combine(DirOf(job), JobFile), overwrite: true);
        }
        catch (Exception ex) { _log.LogWarning("Could not save download {Id}: {Message}", job.Id, ex.Message); }
    }

    private string DirOf(DownloadJob job) => Path.Combine(_root, job.Id);

    private static bool KeepsOriginal(DownloadJob job) => job.Preset == OriginalId;

    /// <summary>Where the finished file is, or will be: the MP4, or for an Original the copy itself.</summary>
    private string OutputOf(DownloadJob job) => Path.Combine(DirOf(job), KeepsOriginal(job) ? OriginalFile : VideoFile);

    /// <summary>A finished Original of the recording, if one is being kept.</summary>
    private string? KeptOriginalOf(string recordingPath) =>
        _jobs.Values
            .Where(j => j.State == DownloadState.Ready && KeepsOriginal(j) && j.RecordingPath == recordingPath)
            .Select(OutputOf)
            .FirstOrDefault(File.Exists);

    private static void DeletePartials(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, "*.part")) TryDelete(file);
    }

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { /* the next start tidies up */ }
    }

    private long UsedBytes()
    {
        try
        {
            return Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
                            .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
        }
        catch { return 0; }
    }

    /// <summary>Free space on whichever mounted filesystem holds <paramref name="path"/>.</summary>
    private static long FreeBytes(string path)
    {
        try
        {
            var drive = DriveInfo.GetDrives()
                .Where(d => d.IsReady && Contains(d.RootDirectory.FullName, path))
                .MaxBy(d => d.RootDirectory.FullName.Length);
            return drive?.AvailableFreeSpace ?? 0;
        }
        catch { return 0; }

        static bool Contains(string root, string path) =>
            path.Equals(root, StringComparison.Ordinal) ||
            path.StartsWith(root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static string Explain(Exception ex) => ex switch
    {
        TabloHttpException { Status: 404 } => "The Tablo no longer has this recording.",
        CopyHttpException { Status: 404 or 410 } => "The Tablo no longer has this recording.",
        CopyHttpException c => $"The Tablo refused the copy (HTTP {c.Status}).",
        HttpRequestException or TimeoutException => $"Could not reach the Tablo: {ex.Message}",
        _ => ex.Message
    };

    /// <summary>"Fire Country - S5E6 - Church and State".</summary>
    private static string DisplayTitle(DownloadJob job) =>
        string.IsNullOrWhiteSpace(job.Subtitle) ? job.Title : $"{job.Title} - {job.Subtitle.Replace(" · ", " - ")}";

    /// <summary>
    /// The name a browser saves it under: the title and size (or "Original"), made safe for
    /// Windows, Android and iOS alike, which between them object to a good deal of punctuation.
    /// </summary>
    private static string FileName(DownloadJob job)
    {
        var label = Presets.FirstOrDefault(p => p.Id == job.Preset)?.Label ?? job.Preset;
        var name = new StringBuilder();
        foreach (var c in $"{DisplayTitle(job)} - {label}")
        {
            name.Append(c switch
            {
                ':' => " -",
                '/' or '\\' or '|' => "-",
                '"' => "'",
                '?' or '*' or '<' or '>' => "",
                _ when char.IsControl(c) => "",
                _ => c.ToString()
            });
        }
        var clean = string.Join(' ', name.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        if (clean.Length > 150) clean = clean[..150].TrimEnd('.', ' ');
        return (clean.Length > 0 ? clean : "Recording") + (KeepsOriginal(job) ? ".ts" : ".mp4");
    }

    // ------------------------------------------------------------------ small types

    /// <summary>One request's worth of the recording: a whole file, or a byte range of one.</summary>
    private sealed record Piece(string Uri, long Offset, long? Length);

    private sealed record CopyPlan(IReadOnlyList<Piece> Pieces)
    {
        /// <summary>
        /// Read an HLS media playlist into the requests that fetch all of it. The Tablo's lists each
        /// recording as a couple of thousand byte ranges over a handful of ~700 MB files; runs of
        /// ranges that follow on in the same file are merged, so that is a handful of requests.
        /// </summary>
        public static CopyPlan Parse(string playlist, Uri baseUri)
        {
            var pieces = new List<Piece>();
            var ends = new Dictionary<string, long>();
            long? length = null, offset = null;
            var finished = false;

            foreach (var raw in playlist.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;

                if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
                {
                    var spec = line["#EXT-X-BYTERANGE:".Length..];
                    var at = spec.IndexOf('@');
                    length = long.Parse(at < 0 ? spec : spec[..at], CultureInfo.InvariantCulture);
                    offset = at < 0 ? null : long.Parse(spec[(at + 1)..], CultureInfo.InvariantCulture);
                }
                else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) &&
                         !line.Contains("METHOD=NONE", StringComparison.Ordinal))
                {
                    throw new NotSupportedException("This recording is encrypted, so it cannot be copied.");
                }
                else if (line == "#EXT-X-ENDLIST")
                {
                    finished = true;
                }
                else if (!line.StartsWith('#'))
                {
                    var uri = new Uri(baseUri, line).AbsoluteUri;
                    if (length is long len)
                    {
                        // A range with no offset carries on from where the last one in that file ended.
                        var start = offset ?? ends.GetValueOrDefault(uri);
                        ends[uri] = start + len;
                        if (pieces.Count > 0 && pieces[^1] is { Length: long previous } last &&
                            last.Uri == uri && last.Offset + previous == start)
                            pieces[^1] = last with { Length = previous + len };
                        else
                            pieces.Add(new Piece(uri, start, len));
                    }
                    else
                    {
                        pieces.Add(new Piece(uri, 0, null));
                    }
                    length = offset = null;
                }
            }

            if (!finished) throw new InvalidOperationException("This recording is still in progress.");
            if (pieces.Count == 0) throw new InvalidDataException("The Tablo's playlist was empty.");
            return new CopyPlan(pieces);
        }
    }

    /// <summary>Holds a copy to an average rate by sleeping whenever it gets ahead of it.</summary>
    private sealed class Pacer(double bytesPerSecond)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private long _bytes;

        public Task WaitAsync(int bytes, CancellationToken ct)
        {
            if (bytesPerSecond <= 0) return Task.CompletedTask;
            _bytes += bytes;
            var ahead = TimeSpan.FromSeconds(_bytes / bytesPerSecond) - _clock.Elapsed;
            return ahead > TimeSpan.FromMilliseconds(20) ? Task.Delay(ahead, ct) : Task.CompletedTask;
        }
    }

    private sealed class CopyHttpException(int status) : Exception($"HTTP {status}")
    {
        public int Status { get; } = status;
    }
}

/// <summary>
/// A choice on the download menu. <paramref name="Quality"/> is the playback quality it converts
/// at; null for the Original, which is not converted at all.
/// </summary>
public sealed record DownloadPreset(string Id, string Label, string Hint, int MaxHeight, Quality? Quality);

public enum DownloadState { Queued, Copying, Converting, Ready, Failed }

/// <summary>One download, as kept in its job.json.</summary>
public sealed class DownloadJob
{
    public string Id { get; init; } = "";
    public string RecordingPath { get; init; } = "";
    public string Preset { get; init; } = "";

    // What it was, as the Tablo described it when it was asked for. Kept here because the
    // recording may well be deleted from the DVR long before this file is.
    public string Title { get; init; } = "";
    public string? Subtitle { get; init; }
    public string? Description { get; init; }
    public string? Channel { get; init; }
    public string? Aired { get; init; }
    public int DurationSeconds { get; init; }
    public long? ImageId { get; init; }

    public DownloadState State { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }

    // Where the work in hand has got to. Not saved: a restart starts the step again anyway.
    [JsonIgnore] public double Progress { get; set; }
    [JsonIgnore] public DateTime StageStartedUtc { get; set; }
    [JsonIgnore] public CancellationTokenSource? Cancel { get; set; }
}
