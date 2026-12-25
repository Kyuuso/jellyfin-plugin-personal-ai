using System.Net;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// What AniList and MyAnimeList need besides Trakt: the entry of each title, what the user corrects, and second viewings.
internal sealed partial class ProviderHub
{
    internal const string NoEntry = "NoEntry";
    internal AnimeMap? Map => _lists?.Current;

    // The episodes of a series are asked about once, however many of them there are.
    internal static Func<MediaKey, (int Season, int Episode)[]> Once(Func<MediaKey, (int Season, int Episode)[]> shelf)
    {
        var known = new Dictionary<string, (int, int)[]>();
        return m =>
        {
            var key = string.Join("|", (m.Series ?? []).OrderBy(i => i.Key).Select(i => i.Key + ":" + i.Value));
            return known.TryGetValue(key, out var all) ? all : known[key] = shelf(m);
        };
    }

    // The entry of each of these titles, for those that still have something to do. What has none waits for a newer table,
    // since a new season takes some days to be in it.
    private (ProgressPoint[] Points, Dictionary<Guid, AnimeTarget> Targets) Aim(Guid owner, long revision, SyncAccount account, ProviderAccount p, ProgressPoint[] points,
        Func<ProgressPoint[], ProgressPoint[]> complete, Func<MediaKey, (int Season, int Episode)[]> shelf, DateTimeOffset now)
    {
        var map = Map;
        DeliveryState? State(ProgressPoint q) => p.Deliveries.GetValueOrDefault(q.Id);
        bool Old(ProgressPoint q) => q.PlayedAt < now - AnimeTarget.Patience;
        // The first time with a table, also what was decided without it.
        var first = map != null && !p.Mapped;
        bool Look(ProgressPoint q) => State(q) switch
        {
            { State: "Unknown" } left => map?.At > left.At,
            { State: "Skipped" or "Confirmed" } => first && !Old(q),
            { State: "Gap" } => true,
            var state => ProviderFlow.Pending(state)
        };
        if (!first && !points.Any(Look)) return ([], []);
        points = ProviderFlow.Named(p, [.. points.Where(q => Look(q) || State(q)?.State is not ("Skipped" or "Unknown"))], complete);
        shelf = Once(shelf);
        var targets = new Dictionary<Guid, AnimeTarget>();
        var changes = new Dictionary<ProgressPoint, string>();
        foreach (var q in points)
        {
            var decided = State(q)?.State is "Skipped" or "Confirmed";
            if (AnimeMap.Find(map, p.Provider, q.Media, account.Fixes, shelf) is { } to)
            {
                targets[q.Id] = to;
                if (decided && Look(q) && to.Id != AnimeTarget.OwnOf(p.Provider, q.Media)?.Id) changes[q] = "Open";
            }
            else if (!decided && Look(q)) changes[q] = Old(q) ? "Skipped" : "Unknown";
        }
        if (first || changes.Count > 0) _store.UpdateExisting(owner, a =>
        {
            if (a.PolicyRevision != revision || a.Providers.SingleOrDefault(x => x.Id == p.Id) is not { } current) return false;
            foreach (var (q, state) in changes) current.Deliveries[q.Id] = new(state, now, 0, q.Origin, q.Sequence);
            current.Compact(Guid.Empty);
            current.Mapped |= first;
            return true;
        });
        return ([.. points.Where(q => targets.ContainsKey(q.Id))], targets);
    }

    private sealed record Second(int Entry, SecondView? Known, (AnimeTarget To, DateTimeOffset At)[] Watched);

    // The entries of what has been watched again since the last time, and those that the user has just answered about.
    private Second[] Repeats(Guid owner, SyncAccount account, ProviderAccount p, Func<LinkRules, SyncFrame, SyncFrame> restrict,
        Func<MediaKey, (int Season, int Episode)[]> shelf, DateTimeOffset now)
    {
        if (p.Provider == 1 || (account.Replays.Values.All(r => r.At <= p.Looked) && p.Again.Values.All(s => s.State != "Yes"))) return [];
        var points = account.Replays.Values.Where(r => r.At > now - SyncAccount.Memory).Select(r => new ProgressPoint(Guid.NewGuid(), account.Node, 1, r.Media, 0, true, r.At, []))
            .Where(q => (p.Mask & q.Category) != 0).ToArray();
        shelf = Once(shelf);
        var found = restrict(new(Exclude: p.Exclude), new([account.Node], points, [])).Points
            .Select(q => (To: AnimeMap.Find(Map, p.Provider, q.Media, account.Fixes, shelf)!, q.At)).Where(w => w.To != null)
            .GroupBy(w => w.To.Id).Select(g => new Second(g.Key, p.Again.GetValueOrDefault(g.Key), [.. g]))
            .Where(s => s.Known?.State == "Yes" || s.Watched.Any(w => w.At > (s.Known?.Seen ?? default))).ToArray();
        if (found.Length == 0) Look(owner, account, p);
        return found;
    }

    private void Look(Guid owner, SyncAccount account, ProviderAccount p) => _store.UpdateExisting(owner, a =>
    {
        if (a.Providers.SingleOrDefault(x => x.Id == p.Id) is not { } current) return false;
        if (account.Replays.Count > 0) current.Looked = account.Replays.Values.Max(r => r.At);
        // What was answered too late has nothing left to start with.
        foreach (var (entry, _) in current.Again.Where(e => (e.Value.State == "Yes" && p.Again.GetValueOrDefault(e.Key) == e.Value)
            || (e.Value.State == "Idle" && e.Value.Seen < DateTimeOffset.UtcNow - 2 * SyncAccount.Memory)).ToArray()) current.Again.Remove(entry);
        return true;
    });

    private async Task Repeat(Guid owner, long revision, SyncAccount account, ProviderAccount p, ProviderToken token, Second[] again, CancellationToken ct)
    {
        foreach (var second in again.Take(BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            if (!_store.Read(owner, a => a.PolicyRevision == revision && a.Providers.Any(x => x.Id == p.Id && x.Authorization == p.Authorization))) return;
            var next = await _api.Repeat(p.Provider, token, second.Entry, second.Known, second.Watched, CancellationToken.None);
            _store.UpdateExisting(owner, a =>
            {
                // The user may have answered meanwhile, and that counts more.
                if (a.Providers.SingleOrDefault(x => x.Id == p.Id) is not { } current || current.Again.GetValueOrDefault(second.Entry) != second.Known) return false;
                current.Again[second.Entry] = next;
                return true;
            });
        }
        if (again.Length is > 0 and <= BatchSize) Look(owner, account, p);
    }

    private static object[] Asking(ProviderAccount p) => [.. p.Again.Where(e => e.Value.State == "Ask" && e.Value.Seen > DateTimeOffset.UtcNow - SyncAccount.Memory)
        .OrderBy(e => e.Value.Seen).Select(e => new { Entry = e.Key, e.Value.Title })];

    internal void Answer(Guid owner, int provider, Guid? session, int entry, bool yes) => _store.Update(owner, a =>
    {
        var p = a.Providers.Single(c => c.Provider == provider && c.Authorization == session);
        if (p.Again.GetValueOrDefault(entry) is not { State: "Ask" } asked) throw new InvalidOperationException();
        p.Again[entry] = yes ? asked with { State = "Yes" } : asked with { State = "Idle", Since = DateTimeOffset.UtcNow };
        p.Next = default;
        return true;
    });

    // What was sent to another entry stays there, since nobody knows what else the user did with it.
    internal async Task<string> Fix(Guid owner, Guid? session, AnimeFix fix, CancellationToken ct)
    {
        await Gate(owner).WaitAsync(ct);
        try
        {
            var p = _store.Read(owner, a => a.Providers.Single(c => c.Provider == fix.Provider && c.Authorization == session));
            if (fix.Entry > 0)
            {
                ListEntry? entry;
                try { entry = await _api.Entry(p.Provider, await Token(owner, p, ct), fix.Entry, ct); }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { entry = null; }
                if (entry == null || (entry.Count > 0 && fix.Start > entry.Count)) throw new InvalidOperationException(NoEntry);
                fix = fix with { Title = entry.Title };
            }
            _store.Update(owner, a =>
            {
                var current = a.Providers.Single(c => c.Provider == fix.Provider && c.Authorization == session);
                a.Fixes.RemoveAll(f => Alike(f, fix) && f.From == fix.From);
                if (a.Fixes.Count >= 1000) throw new InvalidOperationException();
                a.Fixes.Add(fix);
                Reopen(a, current, fix);
                return true;
            });
            return fix.Title;
        }
        finally { Gate(owner).Release(); }
    }

    // All the corrections of a film or of a season.
    internal async Task Unfix(Guid owner, Guid? session, AnimeFix title, CancellationToken ct)
    {
        await Gate(owner).WaitAsync(ct);
        try
        {
            _store.Update(owner, a =>
            {
                var current = a.Providers.Single(c => c.Provider == title.Provider && c.Authorization == session);
                foreach (var fix in a.Fixes.Where(f => Alike(f, title)).ToArray())
                {
                    a.Fixes.Remove(fix);
                    Reopen(a, current, fix);
                }
                return true;
            });
        }
        finally { Gate(owner).Release(); }
    }

    private static bool Alike(AnimeFix a, AnimeFix b) => a.Provider == b.Provider && a.Kind == b.Kind && a.Season == b.Season && a.Same(b.Ids);

    private static void Reopen(SyncAccount a, ProviderAccount p, AnimeFix fix)
    {
        foreach (var id in a.Local.Values.Concat(a.Applied.Values).Where(q => fix.Covers(q.Media)).Select(q => q.Delivery.Id))
            if (p.Deliveries.GetValueOrDefault(id) is { State: "Unknown" or "Skipped" or "Gap" or "Confirmed" } old)
                p.Deliveries[id] = old with { State = "Open", At = DateTimeOffset.UtcNow, Checks = 0 };
        p.Next = default;
    }
}
