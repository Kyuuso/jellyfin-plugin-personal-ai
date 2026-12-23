namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// What a player reports. Without a position, the last known one still counts.
internal sealed record PlayReport(string Session, Guid Item, string? Play, long? Position, bool Paused, Guid[] Users);

// Counts what is really watched. Jellyfin is not needed here, so that the tests can run it.
internal sealed class PlayTracker(PlayStore store, TimeProvider clock)
{
    // Jellyfin closes a playback by itself about five minutes after the last report. This is only in case it does not.
    internal static readonly TimeSpan Idle = TimeSpan.FromMinutes(10);
    // The start of a playback and its first progress can arrive in the opposite order.
    private static readonly TimeSpan Late = TimeSpan.FromSeconds(5);

    private sealed class Open(PlayRow row, string? play, long from, long now)
    {
        internal readonly PlayRow Row = row;
        internal readonly string? Play = play;
        internal readonly bool Resumed = from > 0;
        internal readonly long Opened = now;
        internal long At = now;
        internal long Position = from;
        internal bool Paused;
        internal TimeSpan Watched;
    }

    private readonly Dictionary<(string Session, Guid Item, Guid User), Open> _open = [];
    private readonly Lock _gate = new();

    // "describe" gives the title, without the fields that depend on the playback.
    internal void Start(PlayReport report, Func<PlayRow?> describe) => Save(Report(report, describe, start: true));
    internal void Progress(PlayReport report, Func<PlayRow?> describe) => Save(Report(report, describe, start: false));

    private List<(Guid, Open)> Report(PlayReport report, Func<PlayRow?> describe, bool start)
    {
        var closed = new List<(Guid, Open)>();
        var users = report.Users.Where(store.Enabled).ToArray();
        lock (_gate)
        {
            PlayRow? title = null;
            foreach (var user in users)
            {
                var key = (report.Session, report.Item, user);
                var open = _open.GetValueOrDefault(key);
                if (open != null && (!start || clock.GetElapsedTime(open.Opened) < Late))
                {
                    Count(open, report.Position, report.Paused);
                    continue;
                }
                // Before closing the previous one, which must not be lost if this fails.
                title ??= describe();
                if (title == null) break;
                if (open != null) closed.Add((user, open));
                _open[key] = new(title with { Start = Second(clock.GetUtcNow().UtcDateTime) }, report.Play, report.Position ?? 0, clock.GetTimestamp())
                    { Paused = report.Paused };
            }
        }
        return closed;
    }

    internal void Stop(PlayReport report)
    {
        var closed = new List<(Guid, Open)>();
        lock (_gate)
            foreach (var user in report.Users)
                if (_open.TryGetValue((report.Session, report.Item, user), out var open)
                    // The end of the previous playback of this title can arrive after the start of this one.
                    && (string.IsNullOrEmpty(open.Play) || string.IsNullOrEmpty(report.Play) || open.Play == report.Play))
                {
                    Count(open, report.Position, open.Paused);
                    _open.Remove((report.Session, report.Item, user));
                    closed.Add((user, open));
                }
        Save(closed);
    }

    // The shorter of the real time and the advance, so that neither pauses nor jumps count, nor does a faster speed count twice.
    private void Count(Open open, long? position, bool paused)
    {
        var elapsed = clock.GetElapsedTime(open.At);
        if (position is { } now)
        {
            var advance = TimeSpan.FromTicks(Math.Max(0, now - open.Position));
            if (!open.Paused) open.Watched += advance < elapsed ? advance : elapsed;
            open.Position = now;
        }
        open.At = clock.GetTimestamp();
        open.Paused = paused;
    }

    internal void Sweep() => Close(o => clock.GetElapsedTime(o.Value.At) >= Idle);
    // When Jellyfin stops, or when the user turns it off.
    internal void Finish(Guid? user = null) => Close(o => user == null || o.Key.User == user);
    internal void Drop(Guid user)
    {
        lock (_gate) foreach (var key in _open.Keys.Where(k => k.User == user).ToArray()) _open.Remove(key);
    }

    private void Close(Func<KeyValuePair<(string Session, Guid Item, Guid User), Open>, bool> which)
    {
        var closed = new List<(Guid, Open)>();
        lock (_gate)
            foreach (var pair in _open.Where(which).ToArray())
            {
                _open.Remove(pair.Key);
                closed.Add((pair.Key.User, pair.Value));
            }
        Save(closed);
    }

    // Outside the lock, since it waits for the disk. One that fails must not lose the others.
    private void Save(List<(Guid User, Open Play)> closed)
    {
        List<Exception>? failed = null;
        foreach (var (user, open) in closed)
        {
            var seconds = (int)open.Watched.TotalSeconds;
            if (open.Row.Runtime is { } runtime) seconds = Math.Min(seconds, runtime);
            if (seconds < PlayRow.Least(open.Row.Type)) continue;
            var id = Guid.NewGuid().ToString("N");
            // Jellyfin takes a playback that ends without a position as finished, so its own answer is not used.
            var finished = open.Row.Runtime is > 0 and var length && open.Position >= length * 0.9 * TimeSpan.TicksPerSecond;
            try { store.Add(user, open.Row with { Id = id, Group = id, Seconds = seconds, Finished = finished }, open.Resumed); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { (failed ??= []).Add(ex); }
        }
        if (failed != null) throw new AggregateException(failed);
    }

    private static DateTime Second(DateTime time) => new(time.Ticks - time.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
}
