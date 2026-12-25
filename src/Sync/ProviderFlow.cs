using System.Net;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed record DeliveryState(string State, DateTimeOffset At, int Checks = 0, Guid Origin = default, long Sequence = 0);

internal class DeliveryLog
{
    public Dictionary<Guid, DeliveryState> Deliveries { get; set; } = [];
    public Dictionary<Guid, long> Retired { get; set; } = [];

    internal void Remember(ProviderAccount old)
    {
        foreach (var (node, floor) in old.Retired)
            Retired[node] = Math.Max(Retired.GetValueOrDefault(node), floor);
        foreach (var (id, receipt) in old.Deliveries)
            if (receipt.State is "Confirmed" or "Uncertain") Deliveries[id] = receipt;
        Compact(Guid.Empty);
    }

    internal void Compact(Guid keep)
    {
        if (Deliveries.Count <= 4096) return;
        // Forgetting a receipt must never authorize a replay.
        foreach (var old in Deliveries.Where(d => d.Key != keep)
            .OrderBy(d => d.Value.At).ThenBy(d => d.Value.Sequence).Take(Deliveries.Count - 3840).ToArray())
        {
            var row = old.Value;
            if (row.Origin != Guid.Empty)
                Retired[row.Origin] = Math.Max(Retired.GetValueOrDefault(row.Origin), row.Sequence);
            Deliveries.Remove(old.Key);
        }
    }

    internal bool Covers(ProgressPoint p) => p.Sequence <= Retired.GetValueOrDefault(p.Origin) || Deliveries.ContainsKey(p.Id);
}

internal sealed class ProviderAccount : DeliveryLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid Authorization { get; set; } = Guid.NewGuid();
    public int Provider { get; set; }
    public string Name { get; set; } = "";
    public string Account { get; set; } = "";
    // The same one after authorizing it again.
    internal string Owner => Provider + "/" + Account;
    public string Encrypted { get; set; } = "";
    public int Mask { get; set; }
    public bool IncludeLinked { get; set; }
    public int Minutes { get; set; } = 15;
    public Guid[] Exclude { get; set; } = [];
    public Dictionary<Guid, long> Starts { get; set; } = [];
    public DateTimeOffset Next { get; set; }
    public DateTimeOffset RetryAfter { get; set; }
    // A renewal that failed while the token still works is not tried again before this. The last date means that the
    // service refused it, so the user has to authorize the account again.
    public DateTimeOffset RenewAfter { get; set; }
    // With no frequency, the moment when the user asked to send, while there is something left. See ProviderHub.Dispatch.
    public DateTimeOffset? Until { get; set; }
    public string? Error { get; set; }
    // What has been watched again, by entry of the service. See ProviderApi.Repeat.
    public Dictionary<int, SecondView> Again { get; set; } = [];
    // The last thing watched again that was looked at.
    public DateTimeOffset Looked { get; set; }
    // What was left out, or sent to a wrong entry, before there was a table has been looked at with it. See ProviderHub.Aim.
    public bool Mapped { get; set; }

    internal bool Allowed(Guid node, ProgressPoint point) =>
        (Mask & point.Category) != 0 && point.ClearedCategory == 0 && !point.Historical && point.DecisionOrigin == null &&
        Starts.TryGetValue(point.Origin, out var start) && point.Sequence > start &&
        (point.Sequence > Retired.GetValueOrDefault(point.Origin) || Deliveries.ContainsKey(point.Id)) &&
        (point.Handled & Provider) == 0 && (point.Origin == node || (IncludeLinked && (point.Services & Provider) != 0));

    // Save this claim in the same atomic account update BEFORE performing I/O.
    internal string? Claim(ProgressPoint point, DateTimeOffset now)
    {
        var id = point.Id;
        if (!Deliveries.TryGetValue(id, out var previous) || previous.State is "Gap" or "Open" or "Unknown" || (previous.State == "Retry" && previous.At.AddMinutes(15) <= now))
        {
            if (previous == null && Covers(point)) return null;
            // Keep the checks already made. They limit how often a verified absence can lead to another attempt.
            Deliveries[id] = new("Uncertain", now, previous?.Checks ?? 0, point.Origin, point.Sequence);
            Compact(id);
            return "Send";
        }
        if (previous.State != "Uncertain" || previous.Checks >= 3 || previous.At.AddMinutes(10) > now) return null;
        Deliveries[id] = previous with { At = now, Checks = previous.Checks + 1 };
        return "Check";
    }

    // The service could not be asked, so that check does not count.
    internal bool Unasked(Guid id)
    {
        if (Deliveries.GetValueOrDefault(id) is not { State: "Uncertain", Checks: > 0 } claim) return false;
        Deliveries[id] = claim with { Checks = claim.Checks - 1 };
        return true;
    }

    internal void Finish(Guid id, string state, DateTimeOffset now)
    {
        var claim = Deliveries.GetValueOrDefault(id);
        Deliveries[id] = new(state, now, claim?.Checks ?? 0, claim?.Origin ?? default, claim?.Sequence ?? 0);
    }
}

internal static class ProviderFlow
{
    // The state after a failed write that certainly did not happen: there was no connection, or the service refused it.
    // Null for any other failure, which may hide a write that did arrive.
    internal static string? Refused(Exception ex) => ex switch
    {
        // The service does not know this title. Retrying would not help.
        HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity } => "Skipped",
        // Any other answer of this kind also comes before the write, such as a locked account. A conflict may be a write that
        // had arrived, and with a timeout nobody knows.
        HttpRequestException { StatusCode: (>= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
            and not HttpStatusCode.RequestTimeout and not HttpStatusCode.Conflict) or HttpStatusCode.ServiceUnavailable } => "Retry",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError } => "Retry",
        _ => null
    };

    internal static bool Transient(Exception ex) => ex is TaskCanceledException or HttpRequestException
        { StatusCode: null or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
            or >= HttpStatusCode.InternalServerError };

    // Still to be sent, one way or another. "Open" is what goes again after a change of the entries, and "Unknown" what had none.
    internal static bool Pending(DeliveryState? state) => state is null or { State: "Retry" or "Open" or "Unknown" } or { State: "Uncertain", Checks: < 3 };

    // AniList and MyAnimeList count episodes and only accept the next one of each entry. Trakt records each title on its own.
    internal static string Title(ProgressPoint point, AnimeTarget? to) => to == null ? point.Id.ToString("N") : to.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    internal static ProgressPoint[] Queue(ProviderAccount account, IEnumerable<ProgressPoint> points, DateTimeOffset now, int size,
        Func<ProgressPoint, AnimeTarget?>? aim = null)
    {
        aim ??= p => account.Provider == 1 ? null : AnimeTarget.OwnOf(account.Provider, p.Media);
        DeliveryState? State(ProgressPoint p) => account.Deliveries.GetValueOrDefault(p.Id);
        int? Episode(ProgressPoint p) => aim(p)?.Episode ?? p.Media.Episode;
        bool Due(ProgressPoint p) => State(p) is not { } s || s.State is "Gap" or "Open" or "Unknown" || s.At.AddMinutes(s.State == "Retry" ? 15 : 10) <= now;
        // An episode waits for the earlier ones of its series. Sent before them, the service leaves it out ("Gap"), and it
        // is not asked about again until an earlier one of that series is still to be sent, or has been sent since. If a later
        // one is left out too, the first of them is asked about once more, since the user may have changed the list there.
        // Titles that already failed go last, so one that always fails cannot hold back the others.
        bool Filled(ProgressPoint gap, DeliveryState left, IEnumerable<ProgressPoint> series) => series.Any(p =>
            Episode(p) < Episode(gap) && (Pending(State(p)) || (State(p) is { State: "Confirmed" } sent && sent.At > left.At)))
            || (series.Any(p => Episode(p) > Episode(gap) && State(p) is { State: "Gap" } later && later.At > left.At)
                && !series.Any(p => Episode(p) < Episode(gap) && State(p)?.State == "Gap"));
        return points.DistinctBy(p => p.Id).GroupBy(p => Title(p, aim(p)))
            .Select(g => g.Where(p => Pending(State(p)) || (State(p) is { State: "Gap" } left && Filled(p, left, g)))
                .OrderBy(Episode).ThenBy(p => p.Sequence).TakeWhile(Due).ToArray())
            .Where(g => g.Length > 0)
            .OrderBy(g => State(g[0])?.At ?? DateTimeOffset.MinValue).ThenBy(g => g[0].Sequence).ThenBy(g => g[0].Origin)
            .SelectMany(g => g).Take(size).ToArray();
    }

    internal const int MaxStarts = 4 * SyncFrame.MaxNodes;
    // An origin missing at authorization (or from a pre-revision account file) needs a
    // baseline before we can distinguish new activity from its existing history.
    internal static void Observe(SyncAccount account, Dictionary<Guid, long>? revisions)
    {
        if (revisions == null) return;
        foreach (var service in account.Providers.Where(p => p.Mask != 0))
        {
            // An account that is linked again has another ID. Forget the old ones before the list grows without end.
            if (service.Starts.Count > MaxStarts)
                service.Starts = service.Starts.Where(s => s.Key == account.Node || revisions.ContainsKey(s.Key)).ToDictionary();
            foreach (var (node, revision) in revisions)
                if (node == account.Node || service.IncludeLinked) service.Starts.TryAdd(node, revision);
        }
    }

    // Resolve the complete title before filtering permissions or receipts. Stored
    // decisions can supersede an event, but only the frame can authorize a write.
    // Independent changes can reach the same state without a conflict, so a title may have several final events.
    internal static ProgressPoint[][] Candidates(SyncAccount account, SyncFrame frame)
    {
        frame = account.Settle(frame);
        if (frame.Points.Length == 0) return [];
        var blocked = account.Conflicts.SelectMany(c => c.Options).SelectMany(p => p.Media.Keys()).ToHashSet();
        // When a title came back with another ID, only the last event of this account counts.
        var own = account.Local.Values.SelectMany(p => p.Media.Keys().Select(k => (k, p))).ToLookup(e => e.k, e => e.p);
        var last = account.Local.Values.Where(p => !p.Media.Keys().SelectMany(k => own[k]).Any(q => q.Sequence > p.Sequence && q.Media.SameTitle(p.Media)));
        var index = frame.Points.Concat(last).Concat(account.Applied.Values)
            .DistinctBy(p => p.Id).SelectMany(p => p.Media.Keys().Select(k => (k, p))).ToLookup(e => e.k, e => e.p);
        var visible = frame.Points.Select(p => p.Id).ToHashSet();
        var seen = new HashSet<Guid>();
        var winners = new List<ProgressPoint[]>();
        foreach (var point in frame.Points)
        {
            if (!seen.Add(point.Id)) continue;
            var group = new List<ProgressPoint> { point };
            var members = new HashSet<Guid> { point.Id };
            var visited = new HashSet<string>();
            var ambiguous = false;
            // Another cut of the title has its own progress, and is another delivery.
            var cuts = new List<ProgressPoint>();
            bool Cut(ProgressPoint other) => group.All(p => p.Media.SameTitle(other.Media) && !p.Media.Compatible(other.Media));
            // Partial ID sets may bridge two incompatible editions or titles.
            for (var i = 0; i < group.Count; i++)
                foreach (var key in group[i].Media.Keys())
                {
                    if (!visited.Add(key)) continue;
                    if (blocked.Contains(key)) ambiguous = true;
                    foreach (var match in index[key])
                    {
                        if (members.Contains(match.Id)) continue;
                        if (Cut(match)) { cuts.Add(match); continue; }
                        members.Add(match.Id);
                        seen.Add(match.Id);
                        if (!ambiguous && group.Any(p => !p.Media.Compatible(match.Media))) ambiguous = true;
                        group.Add(match);
                    }
                }
            if (ambiguous || !cuts.All(Cut)) continue;
            var heads = ProgressPoint.Heads(group);
            // The service does not tell the cuts apart. Progress in one must not go after what was played later in another.
            bool Passed(ProgressPoint p) => cuts.Any(c => (!p.Played || c.ClearedCategory != 0) && (c.PlayedAt > p.PlayedAt || c.Dominates(p)));
            if (ProgressPoint.Agreed(heads) != null)
                // A decision can bring back an event of this server with its own earlier reservation.
                winners.Add(heads.Where(h => visible.Contains(h.Id) && !Passed(h)).Select(h =>
                    h.Chosen?.Origin == account.Node ? h.Delivery with { Handled = 0, Confirmed = 0 } : h.Delivery).ToArray());
        }
        return winners.ToArray();
    }

    // One delivery per title. If any of its final events was already handled, it stands for the others.
    internal static SyncFrame Eligible(SyncAccount account, ProviderAccount provider, SyncFrame frame, ProgressPoint[][] titles)
    {
        var past = account.PastDeliveries.GetValueOrDefault(provider.Provider);
        bool Allowed(ProgressPoint p) => past?.Covers(p) != true && provider.Allowed(account.Node, p);
        return frame with { Points = titles.Select(heads => heads.FirstOrDefault(h => (h.Handled & provider.Provider) != 0
                || provider.Covers(h) || past?.Covers(h) == true) ?? heads.Where(Allowed).MinBy(h => (h.At, h.Id)))
            .OfType<ProgressPoint>().Where(Allowed).ToArray() };
    }

    // Another server may know a title by fewer identifiers than this one. Without the one of the service, it would be left out.
    internal static ProgressPoint[] Named(ProviderAccount account, ProgressPoint[] points, Func<ProgressPoint[], ProgressPoint[]> complete)
    {
        // A series can be found by the numbers of these two or by its own, and which one wins depends on having them all.
        bool Known(MediaKey m) => (account.Provider == 1 || m.Kind == "Movie" ? m.Ids : m.Series) is { } ids && (account.Provider == 1 || m.Kind == "Movie"
            ? ids.Keys.Any(k => k is "Imdb" or "Tmdb" or "Tvdb") : ids.ContainsKey(AnimeTarget.Service(account.Provider)) || (ids.ContainsKey("Tvdb") && ids.ContainsKey("Tmdb")));
        var partial = points.Where(p => !Known(p.Media) && account.Deliveries.GetValueOrDefault(p.Id)?.State != "Skipped").ToArray();
        if (partial.Length == 0) return points;
        var named = complete(partial).ToDictionary(p => p.Id);
        return [.. points.Select(p => named.GetValueOrDefault(p.Id, p))];
    }

    // Only the server holding the authorization dispatches. A receipt can suppress a
    // duplicate downstream, but never names or grants access to a connector.
    internal static SyncFrame Mark(SyncAccount account, SyncFrame frame,
        Func<LinkRules, SyncFrame, SyncFrame> restrict, Func<int, bool> ready)
    {
        foreach (var (bit, log) in account.PastDeliveries)
        {
            frame = frame with { Points = frame.Points.Select(p =>
                (p.Services & bit) == 0 || !log.Covers(p.Delivery) ? p : p with { Handled = p.Handled | bit,
                    Confirmed = log.Deliveries.GetValueOrDefault(p.Delivery.Id)?.State == "Confirmed" ? p.Confirmed | bit : p.Confirmed }
            ).ToArray() };
        }
        ProgressPoint[][]? titles = null;
        foreach (var provider in account.Providers)
        {
            var bit = provider.Provider;
            var eligible = ready(bit) && provider.Mask != 0
                ? restrict(new(Exclude: provider.Exclude), Eligible(account, provider, frame, titles ??= Candidates(account, frame)))
                    .Points.Select(p => p.Id).ToHashSet() : [];
            frame = frame with { Points = frame.Points.Select(p =>
            {
                if ((p.Services & bit) == 0) return p;
                var sent = p.Delivery;
                var state = provider.Deliveries.GetValueOrDefault(sent.Id)?.State;
                if (state is "Skipped" or "Gap" or "Unknown" || (state == null && !eligible.Contains(sent.Id) && !provider.Covers(sent))) return p;
                return p with { Handled = p.Handled | bit, Confirmed = state == "Confirmed" ? p.Confirmed | bit : p.Confirmed };
            }).ToArray() };
        }
        return frame;
    }

    internal static int Supported(int provider) => provider == 1 ? 15 : provider is 2 or 4 ? 5 : 0;
}
