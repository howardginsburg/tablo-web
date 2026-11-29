using System.Text.RegularExpressions;
using TabloWeb.Models;
using TabloWeb.Services;

namespace TabloWeb;

/// <summary>
/// Owns the single connection to the Tablo and everything cached from it.
///
/// The Tablo is a small appliance and it is shared: the phone apps and anything else on the
/// account talk to the same box, and a full guide load is tens of thousands of airings across
/// hundreds of batch calls. Hammering it makes it refuse connections outright, so this class is
/// deliberately stingy — one connection, one in-flight load of any given thing, and generous
/// cache lifetimes. Every browser that opens the site is served from memory.
/// </summary>
public sealed class TabloSession(ILogger<TabloSession> log)
{
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private TabloClient? _client;
    private Credentials? _credentials;

    /// <summary>Human-readable connection state, surfaced to the UI so a cold start explains itself.</summary>
    public string State { get; private set; } = "Starting up…";
    public bool Connected => _client is not null;
    public ServerInfo? ServerInfo => _client?.ServerInfo;
    public TabloDevice? Device => _client?.Device;

    /// <summary>Nobody has signed in and there is nothing saved, so there is no DVR to talk to yet.</summary>
    public bool NeedsCredentials => _credentials is null;
    public string? AccountEmail => _credentials?.Email;

    private readonly Cache<List<GuideChannelWrap>> _channels = new(TimeSpan.FromHours(6));
    // The free streaming channels and their listings come from the cloud, not the device, so
    // they are loaded and cached on their own — a busy DVR has nothing to do with them.
    private readonly Cache<List<GuideAiring>> _fastGuide = new(TimeSpan.FromHours(25));
    private readonly Cache<List<RecordingAiring>> _recordings = new(TimeSpan.FromMinutes(2));
    // The guide's real schedule is the daily reload in WarmAsync (3am local) plus whatever a
    // restart does; this lifetime is only a backstop for a day the schedule somehow misses.
    private readonly Cache<List<GuideAiring>> _guide = new(TimeSpan.FromHours(25));
    private readonly Cache<StorageBox> _storage = new(TimeSpan.FromMinutes(5));

    /// <summary>Progress of a guide load in flight, 0..1, or null when not loading.</summary>
    public double? GuideProgress { get; private set; }

    // ------------------------------------------------------------------ credentials

    /// <summary>
    /// Take whatever credentials are available without a human: the environment first (which is
    /// how a container is configured), then whatever a previous sign-in chose to remember. Either
    /// way the guide starts warming immediately instead of waiting for the first visitor.
    /// </summary>
    public void Restore()
    {
        var email = Environment.GetEnvironmentVariable("TABLO_EMAIL");
        var password = Environment.GetEnvironmentVariable("TABLO_PASSWORD");

        if (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(password))
        {
            _credentials = new Credentials(email.Trim(), password,
                Environment.GetEnvironmentVariable("TABLO_SERVER_ID"));
            log.LogInformation("Using the Tablo credentials from the environment ({Email})", _credentials.Email);
            return;
        }

        if (CredentialStore.Load(log) is { } saved)
        {
            _credentials = saved;
            log.LogInformation("Using the saved Tablo credentials ({Email})", saved.Email);
            return;
        }

        State = "Waiting for a Tablo sign-in.";
        log.LogInformation("No Tablo credentials yet — sign in through the site to connect.");
    }

    /// <summary>
    /// Check credentials against the Tablo cloud and, unless we are already connected with them,
    /// connect the server to the DVR.
    ///
    /// The cloud login is the real authentication: signing in to this site *is* proving you can
    /// sign in to the Tablo account. When the account owns more than one DVR and none was chosen,
    /// this returns the list instead of guessing.
    /// </summary>
    public async Task<SignInResult> SignInAsync(Credentials credentials, CancellationToken ct)
    {
        var client = NewClient();
        await client.LoginAsync(credentials.Email, credentials.Password, ct);

        // Already serving this account and this box? Then the caller has proved who they are and
        // there is nothing to rebuild — leave the live connection and its caches alone. Rebuilding
        // would throw away a guide that took minutes to load, and reload it off a busy device.
        if (_client is { Device: not null } live &&
            string.Equals(_credentials?.Email, credentials.Email, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(credentials.ServerId) || credentials.ServerId == live.Device.ServerId))
        {
            _credentials = _credentials! with { Password = credentials.Password };
            return new SignInResult(null, live.Device.ServerId, live.Device.Name);
        }

        var device = await ChooseDeviceAsync(client, credentials.ServerId, ct);
        if (device is null)
        {
            // Several reachable devices and no choice made — hand back the menu.
            var reachable = await ReachableAsync(client, ct);
            return new SignInResult(
                reachable.Select(d => new DeviceOption(d.ServerId, d.Name, d.Host)).ToList(), null, null);
        }

        await client.SelectDeviceAsync(client.Account!.Profiles.First(), device, ct);

        _credentials = credentials with { ServerId = device.ServerId };
        Install(client, device);
        return new SignInResult(null, device.ServerId, device.Name);
    }

    /// <summary>Forget the connection and the credentials — the site goes back to asking for a sign-in.</summary>
    public void Disconnect()
    {
        _client = null;
        _credentials = null;
        _channels.Clear();
        _recordings.Clear();
        _guide.Clear();
        _fastGuide.Clear();
        _storage.Clear();
        ResetHealth(guide: true);
        State = "Waiting for a Tablo sign-in.";
    }

    private void Install(TabloClient client, TabloDevice device)
    {
        var replacing = _client is not null;
        _client = client;
        if (replacing)
        {
            // A different box means everything cached describes the wrong DVR.
            _channels.Clear();
            _recordings.Clear();
            _guide.Clear();
            _fastGuide.Clear();
            _storage.Clear();
        }
        ResetHealth(guide: replacing);
        State = $"Connected to {device.Display}";
        log.LogInformation("Connected to {Device} ({Model})", device.Display, client.ServerInfo?.Model.Name);
    }

    /// <summary>A client whose every device request is counted towards <see cref="Problem"/>.</summary>
    private TabloClient NewClient()
    {
        var client = new TabloClient();
        client.DeviceContact += NoteDeviceContact;
        return client;
    }

    // ------------------------------------------------------------------ connection

    /// <summary>
    /// Get a connected client, connecting on first use. Concurrent callers share one attempt
    /// rather than each starting their own login.
    /// </summary>
    public async Task<TabloClient> ClientAsync(CancellationToken ct = default)
    {
        if (_client is { } ready) return ready;

        await _connectGate.WaitAsync(ct);
        try
        {
            if (_client is { } racedIn) return racedIn;
            _client = await ConnectAsync(ct);
            return _client;
        }
        finally { _connectGate.Release(); }
    }

    private async Task<TabloClient> ConnectAsync(CancellationToken ct)
    {
        if (_credentials is not { } credentials)
        {
            State = "Waiting for a Tablo sign-in.";
            throw new InvalidOperationException("Nobody has signed in to a Tablo account yet.");
        }

        try
        {
            State = "Signing in to the Tablo account…";
            var client = NewClient();
            await client.LoginAsync(credentials.Email, credentials.Password, ct);

            State = "Looking for a Tablo on the network…";
            var device = await ChooseDeviceAsync(client, credentials.ServerId, ct)
                         ?? (await ReachableAsync(client, ct)).First();
            await client.SelectDeviceAsync(client.Account!.Profiles.First(), device, ct);

            State = $"Connected to {device.Display}";
            log.LogInformation("Connected to {Device} ({Model})", device.Display, client.ServerInfo?.Model.Name);
            return client;
        }
        catch (Exception ex)
        {
            State = "Not connected: " + ex.Message;
            // Not reaching the DVR at all is the plainest way of it not answering.
            NoteDeviceContact(false);
            log.LogWarning(ex, "Connect failed");
            throw;
        }
    }

    /// <summary>
    /// Which DVR to talk to. Returns null when the account has several that answer and none was
    /// asked for, so the caller can offer the choice rather than picking one at random.
    /// </summary>
    private static async Task<TabloDevice?> ChooseDeviceAsync(TabloClient client, string? serverId, CancellationToken ct)
    {
        var reachable = await ReachableAsync(client, ct);
        if (!string.IsNullOrWhiteSpace(serverId))
            return reachable.FirstOrDefault(d => d.ServerId == serverId)
                   ?? throw new InvalidOperationException(
                       "The Tablo that was chosen is not answering on this network.");
        return reachable.Count == 1 ? reachable[0] : null;
    }

    /// <summary>
    /// The devices on the account that actually answer. An account keeps listing units that were
    /// returned or replaced, so probe rather than trusting the order the cloud gives them in.
    /// </summary>
    private static async Task<List<TabloDevice>> ReachableAsync(TabloClient client, CancellationToken ct)
    {
        var devices = client.Account!.Devices;
        var probes = await Task.WhenAll(devices.Select(async d =>
            (device: d, info: await TabloClient.ProbeAsync(d, ct))));
        var reachable = probes.Where(p => p.info is not null).Select(p => p.device).ToList();

        if (reachable.Count == 0)
            throw new InvalidOperationException(devices.Count == 0
                ? "That account has no Tablo on it."
                : $"None of the {devices.Count} Tablo(s) on the account answered on this network. " +
                  "This server has to be on the same network as the DVR.");
        return reachable;
    }

    /// <summary>
    /// Drop the connection so the next call signs in again. The Lighthouse token does expire,
    /// and the failure mode is a 401 on an otherwise valid request.
    /// </summary>
    public void Invalidate()
    {
        _client = null;
        State = "Reconnecting…";
    }

    /// <summary>
    /// Run a device call, signing in again once if the token has expired. Anything else
    /// propagates — a caller that gets an error should see the real one.
    /// </summary>
    public async Task<T> WithRetryAsync<T>(Func<TabloClient, Task<T>> work, CancellationToken ct = default)
    {
        try
        {
            return await work(await ClientAsync(ct));
        }
        catch (TabloHttpException ex) when (ex.Status is 401 or 403)
        {
            log.LogInformation("Device returned {Status}; re-authenticating", ex.Status);
            Invalidate();
            return await work(await ClientAsync(ct));
        }
    }

    // ------------------------------------------------------------------ cached content

    /// <summary>
    /// Every channel: the antenna ones the device scanned, plus the account's free streaming
    /// (FAST) channels, which only the cloud lineup knows about. A cloud hiccup costs the FAST
    /// channels, never the antenna ones.
    /// </summary>
    public Task<List<GuideChannelWrap>> ChannelsAsync(bool force = false, CancellationToken ct = default) =>
        _channels.GetAsync(force, () => WithRetryAsync(async c =>
        {
            var all = await c.GetAllChannelsAsync(ct);
            var fast = all.Count(x => TabloClient.IsFast(x.Path));
            log.LogInformation("Channels: {Ota} antenna + {Fast} free streaming", all.Count - fast, fast);
            return all;
        }, ct));

    public Task<List<RecordingAiring>> RecordingsAsync(bool force = false, CancellationToken ct = default) =>
        _recordings.GetAsync(force, () => WithRetryAsync(c => c.GetRecordingsAsync(ct), ct));

    /// <summary>
    /// Delete a recording from the Tablo for good, then drop the cached list so the next look at
    /// the recordings asks the Tablo afresh.
    /// </summary>
    public async Task DeleteRecordingAsync(string path, string title, CancellationToken ct = default)
    {
        await WithRetryAsync(async c => { await c.DeleteRecordingAsync(path, ct); return true; }, ct);
        log.LogInformation("Deleted the recording {Title} ({Path})", title, path);
        _recordings.Clear();
    }

    /// <summary>
    /// The guide: loaded at startup, once a day at <see cref="GuideHour"/>, and on an explicit
    /// refresh — never on a visitor's page load.
    ///
    /// A load that lost batches to a busy device is NOT trusted: it expires in minutes rather
    /// than hours, and if it came back smaller than what we already have, the older, fuller
    /// guide is kept. A 3am refresh that only managed 7,050 of 19,951 airings otherwise
    /// replaced a complete guide with a mostly-empty one for the next six hours.
    /// </summary>
    public async Task<List<GuideAiring>> GuideAsync(bool force = false, CancellationToken ct = default)
    {
        var device = await DeviceGuideAsync(force, ct);
        var fast = await FastGuideAsync(force, ct);
        return fast.Count == 0 ? device : device.Concat(fast).ToList();
    }

    /// <summary>
    /// Listings for the free streaming channels, from the cloud. One call per channel per day,
    /// so it is loaded on the same daily schedule as the DVR's own guide — but it is cheap for
    /// the DVR (it never sees it) and a failure here leaves the antenna guide untouched.
    /// </summary>
    private Task<List<GuideAiring>> FastGuideAsync(bool force, CancellationToken ct) =>
        _fastGuide.GetAsync(force, async () =>
        {
            try
            {
                var fastChannels = (await ChannelsAsync(false, ct))
                    .Where(c => TabloClient.IsFast(c.Path)).ToList();
                if (fastChannels.Count == 0) return new List<GuideAiring>();

                var airings = await WithRetryAsync(
                    c => c.GetFastGuideAiringsAsync(fastChannels, ct: ct), ct);
                log.LogInformation("Free streaming guide loaded: {Count} airings across {Channels} channels",
                    airings.Count, fastChannels.Count);
                return airings;
            }
            catch (Exception ex)
            {
                log.LogWarning("Free streaming guide failed ({Message})", ex.Message);
                return new List<GuideAiring>();
            }
        }, list => list.Count > 0);

    private Task<List<GuideAiring>> DeviceGuideAsync(bool force, CancellationToken ct) =>
        _guide.GetAsync(force, async previous =>
        {
            var progress = new Progress<double>(p => GuideProgress = p);
            GuideProgress = 0;
            try
            {
                var stats = new GuideLoadStats();
                var airings = await WithRetryAsync(
                    c => c.GetGuideAiringsAsync(progress, ct, stats), ct);

                if (stats.Complete)
                {
                    log.LogInformation("Guide loaded: {Count} airings ({Recovered} batches needed the " +
                        "slow sweep)", airings.Count, stats.RecoveredBatches);
                    Volatile.Write(ref _guideCompleteTicks, DateTime.UtcNow.Ticks);
                    return (airings, true);
                }

                log.LogWarning(
                    "Guide loaded PARTIALLY: {Count} of {Expected} airings ({Failed} of {Batches} " +
                    "batches never answered — the device is busy). Retrying in {Retry}.",
                    airings.Count, stats.Expected, stats.FailedBatches, stats.Batches, GuideRetry);

                if (previous is not null && previous.Count > airings.Count)
                {
                    log.LogWarning("Keeping the previous guide ({Count} airings) — it is fuller.",
                        previous.Count);
                    return (previous, false);
                }
                return (airings, false);
            }
            finally { GuideProgress = null; }
        }, GuideRetry);

    /// <summary>
    /// Recording space. Wrapped because the cache holds reference types and the endpoint may
    /// legitimately have nothing to report on some firmware.
    /// </summary>
    public Task<StorageBox> StorageAsync(CancellationToken ct = default) =>
        _storage.GetAsync(false, async () =>
        {
            var info = await WithRetryAsync(c => c.GetStorageAsync(ct), ct);
            if (info is null)
            {
                // GetStorageAsync swallows everything and returns null, which used to leave the
                // page reporting zero bytes with nothing in the log to explain it.
                var raw = await WithRetryAsync(c => c.DeviceRawGetAsync("/server/harddrives", ct), ct);
                log.LogWarning("No storage figures: /server/harddrives answered {Status}: {Body}",
                    raw.Status, raw.Body.Length > 300 ? raw.Body[..300] : raw.Body);
            }
            return new StorageBox(info?.Normalized());
        }, box => box.Info is not null);

    // ------------------------------------------------------------------ recording

    /// <summary>
    /// Record one guide airing, or stop recording it, and bring the cached guide's record marks
    /// up to date. Returns every airing whose mark was re-read, so a page can redraw them.
    /// </summary>
    public async Task<List<GuideAiring>> ScheduleAiringAsync(string airingPath, bool record, CancellationToken ct = default)
    {
        var cached = _guide.Peek()?.FirstOrDefault(a => a.Path == airingPath);
        List<GuideAiring> recording = cached is not null && Records(cached.Schedule.State) ? [cached] : [];

        await WithRetryAsync(async c => { await c.ScheduleAiringAsync(airingPath, record, ct); return true; }, ct);

        log.LogInformation("{Action} {Title} ({Path})", record ? "Recording" : "Not recording",
            cached?.Title ?? "an airing", airingPath);
        // Something on now starts, or stops, recording straight away: Recordings has to look again.
        if (cached is null || IsOnNow(cached)) _recordings.Clear();

        return await RefreshScheduleAsync([airingPath], recording, ct);
    }

    /// <summary>Whether the cached guide has this airing finishing in the past.</summary>
    public bool AiringEnded(string airingPath) =>
        _guide.Peek()?.FirstOrDefault(a => a.Path == airingPath) is { } airing &&
        TabloClient.ParseDate(airing.AiringDetails.Datetime) != DateTime.MinValue &&
        EndOf(airing) <= DateTime.UtcNow;

    /// <summary>
    /// Whether this is an airing in the DVR's own guide: an episode, a film or a sports event,
    /// whose paths differ in shape. Only those can be recorded, and only those are passed on.
    /// </summary>
    public bool IsGuideAiring(string path) => _guide.Peek()?.Any(a => a.Path == path) == true;

    /// <summary>Whether this is the series of an airing in the DVR's own guide.</summary>
    public bool IsGuideSeries(string path) => _guide.Peek()?.Any(a => a.SeriesPath == path) == true;

    /// <summary>A series' recording rule: "all", "new" or "none".</summary>
    public async Task<string> SeriesRuleAsync(string seriesPath, CancellationToken ct = default)
    {
        var series = await WithRetryAsync(c => c.GetSeriesAsync(seriesPath, ct), ct);
        return series?.Schedule.Rule ?? series?.ScheduleRule ?? "none";
    }

    /// <summary>
    /// Set a series' recording rule, then re-read its airings in the cached guide, which the DVR
    /// schedules or unschedules to match.
    /// </summary>
    public async Task<List<GuideAiring>> SetSeriesRuleAsync(string seriesPath, string rule, CancellationToken ct = default)
    {
        var episodes = (_guide.Peek() ?? []).Where(a => a.SeriesPath == seriesPath).ToList();
        var recording = episodes.Where(a => Records(a.Schedule.State)).ToList();

        await WithRetryAsync(async c => { await c.SetSeriesRuleAsync(seriesPath, rule, ct); return true; }, ct);

        log.LogInformation("Series {Title} ({Path}) set to record {Rule}",
            episodes.FirstOrDefault()?.Title ?? "a series", seriesPath, rule);
        if (episodes.Any(IsOnNow)) _recordings.Clear();

        return await RefreshScheduleAsync(episodes.Select(a => a.Path), recording, ct);
    }

    /// <summary>
    /// Correct the cached guide's record marks without reloading it. Re-reads the airings a change
    /// was about, plus every upcoming one already marked: one more recording can push another into
    /// conflict, and one fewer can bring it back. That is a batch call per 50 airings, where a full
    /// guide load is hundreds. Changes made in Tablo's own apps still wait for the nightly reload.
    /// <paramref name="recording"/> is what was set to record before the change.
    /// </summary>
    private async Task<List<GuideAiring>> RefreshScheduleAsync(
        IEnumerable<string> paths, IReadOnlyCollection<GuideAiring> recording, CancellationToken ct)
    {
        var guide = _guide.Peek();
        if (guide is null) return [];

        var now = DateTime.UtcNow;
        var cached = new Dictionary<string, GuideAiring>();
        var wanted = new HashSet<string>(paths);
        foreach (var airing in guide)
        {
            cached.TryAdd(airing.Path, airing);
            if (IsMarked(airing.Schedule.State) && EndOf(airing) > now) wanted.Add(airing.Path);
        }

        var updated = new List<GuideAiring>();
        foreach (var latest in await WithRetryAsync(c => c.GetAiringsAsync(wanted, ct), ct))
        {
            if (!cached.TryGetValue(latest.Path, out var airing)) continue;
            airing.Schedule = latest.Schedule;
            updated.Add(airing);
        }

        await AwaitFreedTunerAsync(recording, updated, ct);
        return updated;
    }

    /// <summary>
    /// A tuner freed by cancelling a recording goes to a conflict that overlaps it, but a second
    /// or two after the cancel rather than at once (seen on a 4G DUAL), so the first re-read still
    /// has the conflict. Look at those conflicts again, briefly, until the DVR moves one.
    /// </summary>
    private async Task AwaitFreedTunerAsync(
        IReadOnlyCollection<GuideAiring> recording, List<GuideAiring> updated, CancellationToken ct)
    {
        var freed = recording.Where(a => !Records(a.Schedule.State)).ToList();
        var waiting = updated.Where(a => a.Schedule.State == "conflict" && freed.Any(f => Overlap(f, a))).ToList();
        for (var look = 0; look < 4 && waiting.Count > 0; look++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5), ct);
            var moved = false;
            foreach (var latest in await WithRetryAsync(c => c.GetAiringsAsync(waiting.Select(a => a.Path), ct), ct))
            {
                var airing = waiting.FirstOrDefault(a => a.Path == latest.Path);
                if (airing is null || airing.Schedule.State == latest.Schedule.State) continue;
                airing.Schedule = latest.Schedule;
                moved = true;
            }
            if (moved) return;
        }
    }

    /// <summary>
    /// Set to record: <c>scheduled</c>, or <c>recording</c>, taken to mean the same should a DVR
    /// report it. The other states are <c>none</c>, <c>conflict</c> (set to record, but no tuner
    /// is free), and for an episode of a series that has a rule, <c>skipped</c> (the rule passes
    /// over it, as "new" does a rerun) and <c>unscheduled</c> (cancelled by itself).
    /// </summary>
    internal static bool Records(string state) => state is "scheduled" or "recording";

    private static bool IsMarked(string state) => Records(state) || state == "conflict";

    private static bool Overlap(GuideAiring a, GuideAiring b) =>
        TabloClient.ParseDate(a.AiringDetails.Datetime) < EndOf(b) &&
        TabloClient.ParseDate(b.AiringDetails.Datetime) < EndOf(a);

    private static DateTime EndOf(GuideAiring airing) =>
        TabloClient.ParseDate(airing.AiringDetails.Datetime).AddSeconds(airing.AiringDetails.Duration);

    private static bool IsOnNow(GuideAiring airing)
    {
        var now = DateTime.UtcNow;
        return TabloClient.ParseDate(airing.AiringDetails.Datetime) <= now && EndOf(airing) > now;
    }

    // ------------------------------------------------------------------ from memory

    /// <summary>
    /// Everything set to record from now on, conflicts included, soonest first. Straight from the
    /// cached guide, so it costs the Tablo nothing; its marks are kept in line with the Tablo's own
    /// upcoming list every five minutes (see <see cref="CheckUpcomingAsync"/>). Null until a guide
    /// has loaded.
    /// </summary>
    public List<GuideAiring>? Upcoming()
    {
        if (_guide.Peek() is not { } guide) return null;
        var now = DateTime.UtcNow;
        return guide.Where(a => IsMarked(a.Schedule.State) && EndOf(a) > now)
            .OrderBy(a => TabloClient.ParseDate(a.AiringDetails.Datetime))
            .ToList();
    }

    /// <summary>
    /// Every airing that has not finished, for the guide search: the DVR's own, and the free
    /// streaming channels' unless they are left out. Null until a guide has loaded. Unlike
    /// <see cref="GuideAsync"/> this never starts a load, however old the guide is.
    /// </summary>
    public IEnumerable<GuideAiring>? AiringsAhead(bool antennaOnly)
    {
        if (_guide.Peek() is not { } guide) return null;
        var now = DateTime.UtcNow;
        var all = antennaOnly ? guide : guide.Concat(_fastGuide.Peek() ?? []);
        return all.Where(a => EndOf(a) > now);
    }

    // ------------------------------------------------------------ the Tablo's upcoming list

    /// <summary>How often to ask the Tablo what it has set to record.</summary>
    private static readonly TimeSpan UpcomingEvery = TimeSpan.FromMinutes(5);
    /// <summary>How soon someone may ask again, with the Refresh button.</summary>
    private static readonly TimeSpan UpcomingAgain = TimeSpan.FromSeconds(30);
    /// <summary>A cloud guide airing ID, "LH-…-&lt;channel identifier&gt;-T&lt;start, Unix seconds&gt;".</summary>
    private static readonly Regex CloudAiringId = new(@"^LH-.+-(?<channel>[A-Za-z0-9_]+)-T(?<start>\d+)$");
    private readonly SemaphoreSlim _upcomingGate = new(1, 1);
    private DateTime _upcomingDueUtc = DateTime.MinValue;
    private DateTime? _upcomingCheckedUtc;
    // The last failure logged, so one that lasts is logged once rather than every five minutes.
    private string? _upcomingFailure;

    /// <summary>When the Tablo's own upcoming list was last read, or null if it has not been.</summary>
    public DateTime? UpcomingCheckedUtc => _upcomingCheckedUtc;

    /// <summary>
    /// Bring the cached guide's record marks into line with what the Tablo has set to record,
    /// whichever app set it. Reads the Tablo's own upcoming list, then re-reads the airings on it
    /// and the ones the cache has marked: a request and a batch call or two, where learning the
    /// same from the guide would mean reloading all of it. Every five minutes from the warm-up,
    /// or <paramref name="now"/> when someone asks, though not twice in 30 seconds. Never while a
    /// guide load has the Tablo busy, and not before there is a guide to correct.
    /// </summary>
    public async Task CheckUpcomingAsync(bool now, CancellationToken ct)
    {
        if (_guide.Peek() is null || GuideProgress is not null) return;
        // The warm-up passes by if a check is already under way; someone asking waits for it.
        if (now) await _upcomingGate.WaitAsync(ct);
        else if (!await _upcomingGate.WaitAsync(0, ct)) return;
        try
        {
            var due = now ? (_upcomingCheckedUtc ?? DateTime.MinValue) + UpcomingAgain : _upcomingDueUtc;
            if (DateTime.UtcNow < due || _guide.Peek() is not { } guide) return;
            // A failed look waits its five minutes like any other.
            _upcomingDueUtc = DateTime.UtcNow + UpcomingEvery;

            var ids = await WithRetryAsync(c => c.GetUpcomingAsync(ct), ct);

            // The list names an antenna airing by its cloud guide ID, "LH-<id>-<channel>-T<start>":
            // the channel's identifier and the start in Unix seconds, which find it in the cache.
            // A path or a number is taken as it comes. Anything else (a free streaming recording,
            // or an airing beyond the guide) is left out.
            var byPath = new Dictionary<string, GuideAiring>();
            var byId = new Dictionary<long, GuideAiring>();
            var bySlot = new Dictionary<(string, long), GuideAiring>();
            var channelIds = (_channels.Peek() ?? [])
                .Where(c => !string.IsNullOrEmpty(c.Channel.Identifier))
                .GroupBy(c => c.Path).ToDictionary(g => g.Key, g => g.First().Channel.Identifier!);
            foreach (var airing in guide)
            {
                byPath.TryAdd(airing.Path, airing);
                byId.TryAdd(airing.ObjectId, airing);
                var channel = airing.AiringDetails.Channel?.Channel?.Identifier
                    ?? (airing.AiringDetails.ChannelPath is { } path && channelIds.TryGetValue(path, out var known) ? known : null);
                var start = TabloClient.ParseDate(airing.AiringDetails.Datetime);
                if (channel is not null && start != DateTime.MinValue)
                    bySlot.TryAdd((channel, (long)(start - DateTime.UnixEpoch).TotalSeconds), airing);
            }
            var listed = new HashSet<string>();
            string? unknown = null;
            foreach (var id in ids)
            {
                var path = id.Split('?')[0];
                if (byPath.ContainsKey(path)) listed.Add(path);
                else if (long.TryParse(id, out var number) && byId.TryGetValue(number, out var found)) listed.Add(found.Path);
                else if (CloudAiringId.Match(id) is { Success: true } m &&
                         bySlot.TryGetValue((m.Groups["channel"].Value, long.Parse(m.Groups["start"].Value)), out var slot))
                    listed.Add(slot.Path);
                else unknown ??= id;
            }

            var ahead = DateTime.UtcNow;
            var before = guide.Where(a => listed.Contains(a.Path) || (IsMarked(a.Schedule.State) && EndOf(a) > ahead))
                .GroupBy(a => a.Path).ToDictionary(g => g.Key, g => g.First().Schedule.State);
            var changed = (await RefreshScheduleAsync(listed, [], ct))
                .Count(a => before.TryGetValue(a.Path, out var state) && state != a.Schedule.State);

            if (_upcomingCheckedUtc is null || _upcomingFailure is not null || changed > 0)
                log.LogInformation(
                    "The Tablo's upcoming list: {Listed} set to record{Changed}{Unknown}",
                    listed.Count,
                    changed > 0 ? $"; {changed} marks changed since the last look" : "",
                    unknown is null ? "" : $"; {ids.Count - listed.Count} not in the guide, e.g. {unknown}");
            _upcomingCheckedUtc = DateTime.UtcNow;
            _upcomingFailure = null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (ex.Message != _upcomingFailure)
                log.LogWarning("Could not read the Tablo's upcoming list ({Message}). Recordings set " +
                    "in other apps show after the nightly guide reload until it can.", ex.Message);
            _upcomingFailure = ex.Message;
        }
        finally { _upcomingGate.Release(); }
    }

    // ------------------------------------------------------------------ health

    // When the DVR last answered a request, when it last did not, and when the guide last loaded
    // in full: ticks, 0 for never, since every thread that talks to the Tablo notes them.
    private long _answeredTicks, _unansweredTicks, _guideCompleteTicks;
    // Start-up, or the last sign-in or sign-out: what the grace periods count from.
    private long _sinceTicks = DateTime.UtcNow.Ticks;

    /// <summary>How long the DVR may go unanswering before that is a problem.</summary>
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromMinutes(5);
    /// <summary>How long a first guide load may take, retries and all, before that is one.</summary>
    private static readonly TimeSpan GuideGrace = TimeSpan.FromMinutes(30);
    /// <summary>
    /// How old the guide may get: a day, plus the hours a failed nightly reload spends retrying
    /// every ten minutes before it is worth telling anyone.
    /// </summary>
    private static readonly TimeSpan GuideMaxAge = TimeSpan.FromHours(27);

    private void NoteDeviceContact(bool answered)
    {
        if (answered) Volatile.Write(ref _answeredTicks, DateTime.UtcNow.Ticks);
        else Volatile.Write(ref _unansweredTicks, DateTime.UtcNow.Ticks);
    }

    /// <param name="guide">Forget the last full guide load too: it was of another DVR, or none.</param>
    private void ResetHealth(bool guide)
    {
        Volatile.Write(ref _sinceTicks, DateTime.UtcNow.Ticks);
        Volatile.Write(ref _unansweredTicks, 0);
        if (guide) Volatile.Write(ref _guideCompleteTicks, 0);
    }

    /// <summary>When the DVR last answered anything, or null if it has not.</summary>
    public DateTime? LastAnswerUtc => FromTicks(Volatile.Read(ref _answeredTicks));

    /// <summary>When the guide last loaded with every airing in it, or null if it has not.</summary>
    public DateTime? GuideCompleteUtc => FromTicks(Volatile.Read(ref _guideCompleteTicks));

    /// <summary>
    /// What is wrong with the DVR as far as this server can tell, or null when nothing is: it has
    /// stopped answering, or the guide has not loaded in full for over a day. Worked out from the
    /// calls the server makes anyway, so it asks the Tablo nothing and can be polled freely.
    /// </summary>
    public string? Problem()
    {
        if (NeedsCredentials) return "Nobody has signed in to a Tablo account yet.";

        var now = DateTime.UtcNow.Ticks;
        var since = Volatile.Read(ref _sinceTicks);
        // Quiet is not the same as unwell: only going unanswered after asking counts, and the
        // warm-up asks for the recordings every two minutes whatever anyone is doing.
        var heard = Math.Max(Volatile.Read(ref _answeredTicks), since);
        if (Volatile.Read(ref _unansweredTicks) > heard && now - heard > SilenceLimit.Ticks)
            return _client is null
                ? $"Not connected to the Tablo for {Span(now - heard)}."
                : $"The Tablo has not answered for {Span(now - heard)}.";

        var guide = Volatile.Read(ref _guideCompleteTicks);
        if (guide == 0)
            return now - since > GuideGrace.Ticks
                ? $"The guide has not loaded completely in {Span(now - since)} of trying."
                : null;
        return now - guide > GuideMaxAge.Ticks
            ? $"The guide was last loaded completely {Span(now - guide)} ago."
            : null;
    }

    private static DateTime? FromTicks(long ticks) => ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);

    private static string Span(long ticks)
    {
        var span = TimeSpan.FromTicks(ticks);
        return span.TotalMinutes < 120 ? $"{(int)span.TotalMinutes} minutes"
            : span.TotalHours < 48 ? $"{(int)span.TotalHours} hours"
            : $"{(int)span.TotalDays} days";
    }

    /// <summary>
    /// How long to wait before another go at a guide that came back incomplete. Long enough
    /// that a busy device is left alone — a guide load is hundreds of calls and hammering it is
    /// what wedges the box — but short enough that the listings heal within one sitting.
    /// </summary>
    private static readonly TimeSpan GuideRetry = TimeSpan.FromMinutes(10);

    /// <summary>True while the guide has never finished loading — the UI shows a progress bar.</summary>
    public bool GuideReady => _channels.HasValue && _guide.HasValue;

    /// <summary>
    /// Local hour of the daily guide refresh — 3am by default, overridable with
    /// TABLOWEB_GUIDE_HOUR. Nothing is watching the DVR then, and a full load is hundreds of
    /// calls that the device would rather not field while someone is using it.
    /// </summary>
    private static int GuideHour =>
        int.TryParse(Environment.GetEnvironmentVariable("TABLOWEB_GUIDE_HOUR"), out var h)
        && h is >= 0 and <= 23 ? h : 3;

    /// <summary>The next <see cref="GuideHour"/> strictly after <paramref name="after"/>, local time.</summary>
    private static DateTime NextGuideRefresh(DateTime after)
    {
        var today = after.Date.AddHours(GuideHour);
        return today > after ? today : today.AddDays(1);
    }

    /// <summary>
    /// Warm the caches in the background at startup so the first visitor doesn't wait out a
    /// full guide load, and reload the guide once a day. Failures are logged and retried,
    /// never fatal.
    ///
    /// The guide is on a clock rather than a cache lifetime: a lifetime makes the reload drift
    /// into whatever time of day the service last restarted, and the reload is the single most
    /// expensive thing done to the device.
    /// </summary>
    public async Task WarmAsync(CancellationToken ct)
    {
        var nextGuide = NextGuideRefresh(DateTime.Now);
        log.LogInformation("Daily guide refresh at {Hour:00}:00 local; next at {Next}",
            GuideHour, nextGuide);

        while (!ct.IsCancellationRequested)
        {
            // Nothing to warm until somebody has signed in. Wait quietly rather than logging a
            // failure a minute forever on a fresh install.
            if (!NeedsCredentials)
            {
                var due = DateTime.Now >= nextGuide;
                try
                {
                    await ChannelsAsync(ct: ct);
                    await RecordingsAsync(ct: ct);

                    // Reschedule before loading, not after: a load that throws must not leave
                    // the loop trying again every minute.
                    if (due)
                    {
                        nextGuide = NextGuideRefresh(DateTime.Now);
                        log.LogInformation("Daily guide refresh starting; next at {Next}", nextGuide);
                    }
                    await GuideAsync(due, ct);
                    // What other apps have set to record since: the guide only reloads nightly.
                    await CheckUpcomingAsync(false, ct);
                }
                // Only a real shutdown ends the loop. An HttpClient timeout also surfaces as a
                // TaskCanceledException, and treating that as shutdown silently killed the warmer —
                // leaving the guide, which nothing else loads, spinning forever in the browser.
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    log.LogWarning("Warm-up failed ({Message}); will retry", ex.Message);

                    // A daily refresh that blew up should not leave yesterday's listings for
                    // another 24 hours — try again shortly instead.
                    if (due && nextGuide - DateTime.Now > GuideRetry)
                        nextGuide = DateTime.Now + GuideRetry;
                }
            }

            // Poll often enough to notice an expired cache promptly, but the caches themselves
            // decide when real work happens.
            try { await Task.Delay(TimeSpan.FromMinutes(1), ct); }
            catch (OperationCanceledException) { return; }
        }

        log.LogInformation("Warm-up loop stopped");
    }
}

public sealed record StorageBox(StorageInfo? Info);

/// <summary>
/// The outcome of a sign-in: either the DVR that is now connected, or — when the account has
/// several and none was chosen — the list to choose from.
/// </summary>
public sealed record SignInResult(List<DeviceOption>? Devices, string? ServerId, string? DeviceName);

public sealed record DeviceOption(string ServerId, string Name, string Host);

/// <summary>
/// A value with a lifetime, refreshed by at most one caller at a time. While a refresh is in
/// flight other callers get the stale value if there is one, so a slow guide reload never
/// stalls a page load.
/// </summary>
internal sealed class Cache<T>(TimeSpan lifetime) where T : class
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private T? _value;
    private DateTime _loadedUtc = DateTime.MinValue;

    public bool HasValue => _value is not null;
    public bool Fresh => _value is not null && DateTime.UtcNow - _loadedUtc < lifetime;

    /// <summary>Whatever is held now, fresh or not. Never loads.</summary>
    public T? Peek() => _value;

    /// <summary>How soon to try again after a load that came back empty.</summary>
    private static readonly TimeSpan RetrySoon = TimeSpan.FromSeconds(30);

    /// <param name="valid">
    /// Optional test for "this load actually worked". A value that fails it is still returned,
    /// but expires in seconds rather than being trusted for the full lifetime — which is what
    /// a device call that lost a race with the guide load deserves.
    /// </param>
    public Task<T> GetAsync(bool force, Func<Task<T>> load, Func<T, bool>? valid = null) =>
        GetAsync(force, async _ =>
        {
            var v = await load();
            return (v, valid is null || valid(v));
        }, RetrySoon);

    /// <summary>
    /// As above, but the loader is handed whatever is cached now and says for itself whether
    /// the load is trustworthy — which lets it fall back to the previous value. An untrusted
    /// value expires after <paramref name="retryAfter"/> instead of the full lifetime.
    /// </summary>
    public async Task<T> GetAsync(
        bool force, Func<T?, Task<(T Value, bool Valid)>> load, TimeSpan retryAfter)
    {
        if (!force && Fresh) return _value!;

        // Someone else is already refreshing. If we have anything at all, hand back the stale
        // copy instead of queueing — a page load must never wait out a guide reload.
        if (!_gate.Wait(0))
        {
            if (_value is not null && !force) return _value;
            await _gate.WaitAsync();
        }

        try
        {
            if (!force && Fresh) return _value!;
            var (value, valid) = await load(_value);
            _value = value;
            _loadedUtc = valid ? DateTime.UtcNow : DateTime.UtcNow - lifetime + retryAfter;
            return _value;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Throw the value away — the DVR it described is no longer the one we talk to.</summary>
    public void Clear()
    {
        _value = null;
        _loadedUtc = DateTime.MinValue;
    }
}
