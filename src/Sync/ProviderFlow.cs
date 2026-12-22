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
    public string Encrypted { get; set; } = "";
    public int Mask { get; set; }
    public bool IncludeLinked { get; set; }
    public int Minutes { get; set; } = 15;
    public Guid[] Exclude { get; set; } = [];
    public Dictionary<Guid, long> Starts { get; set; } = [];
    public DateTimeOffset Next { get; set; }
    public DateTimeOffset RetryAfter { get; set; }
    public string? Error { get; set; }

    internal bool Allowed(Guid node, ProgressPoint point) =>
        (Mask & point.Category) != 0 && point.ClearedCategory == 0 && !point.Historical && point.DecisionOrigin == null &&
        Starts.TryGetValue(point.Origin, out var start) && point.Sequence > start &&
        (point.Sequence > Retired.GetValueOrDefault(point.Origin) || Deliveries.ContainsKey(point.Id)) &&
        (point.Handled & Provider) == 0 && (point.Origin == node || (IncludeLinked && (point.Services & Provider) != 0));

    // Save this claim in the same atomic account update BEFORE performing I/O.
    internal string? Claim(ProgressPoint point, DateTimeOffset now)
    {
        var id = point.Id;
        if (!Deliveries.TryGetValue(id, out var previous) || (previous.State == "Retry" && previous.At.AddMinutes(15) <= now))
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
    // The write certainly did not happen: there was no connection, or the service was not taking requests.
    // Any other failure may hide a write that did arrive.
    internal static bool NotSent(HttpRequestException ex) => ex.StatusCode == HttpStatusCode.ServiceUnavailable ||
        ex.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError;

    internal static bool Transient(Exception ex) => ex is TaskCanceledException or HttpRequestException
        { StatusCode: null or HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError };

    // An origin missing at authorization (or from a pre-revision account file) needs a
    // baseline before we can distinguish new activity from its existing history.
    internal static void Observe(SyncAccount account, Dictionary<Guid, long>? revisions)
    {
        if (revisions == null) return;
        foreach (var service in account.Providers.Where(p => p.Mask != 0))
            foreach (var (node, revision) in revisions)
                if (node == account.Node || service.IncludeLinked) service.Starts.TryAdd(node, revision);
    }

    // Resolve the complete title before filtering permissions or receipts. Stored
    // decisions can supersede an event, but only the frame can authorize a write.
    internal static SyncFrame Candidates(SyncAccount account, SyncFrame frame)
    {
        if (frame.Points.Length == 0) return frame;
        var blocked = account.Conflicts.SelectMany(c => c.Options).SelectMany(p => p.Media.Keys()).ToHashSet();
        var index = frame.Points.Concat(account.Local.Values).Concat(account.Applied.Values)
            .DistinctBy(p => p.Id).SelectMany(p => p.Media.Keys().Select(k => (k, p))).ToLookup(e => e.k, e => e.p);
        var visible = frame.Points.Select(p => p.Id).ToHashSet();
        var seen = new HashSet<Guid>();
        var visited = new HashSet<string>();
        var winners = new List<ProgressPoint>();
        foreach (var point in frame.Points)
        {
            if (!seen.Add(point.Id)) continue;
            var group = new List<ProgressPoint> { point };
            var ambiguous = false;
            // Partial ID sets may bridge two incompatible editions or titles.
            for (var i = 0; i < group.Count; i++)
                foreach (var key in group[i].Media.Keys())
                {
                    if (!visited.Add(key)) continue;
                    if (blocked.Contains(key)) ambiguous = true;
                    foreach (var match in index[key])
                    {
                        if (!seen.Add(match.Id)) continue;
                        if (!ambiguous && group.Any(p => !p.Media.Compatible(match.Media))) ambiguous = true;
                        group.Add(match);
                    }
                }
            if (!ambiguous && ProgressPoint.Heads(group) is [var head] && visible.Contains(head.Id))
                winners.Add(head);
        }
        return frame with { Points = winners.ToArray() };
    }

    // Only the server holding the authorization dispatches. A receipt can suppress a
    // duplicate downstream, but never names or grants access to a connector.
    internal static SyncFrame Mark(SyncAccount account, SyncFrame frame,
        Func<LinkRules, SyncFrame, SyncFrame> restrict, Func<int, bool> ready)
    {
        foreach (var (bit, log) in account.PastDeliveries)
        {
            frame = frame with { Points = frame.Points.Select(p =>
                (p.Services & bit) == 0 || !log.Covers(p) ? p : p with { Handled = p.Handled | bit,
                    Confirmed = log.Deliveries.GetValueOrDefault(p.Id)?.State == "Confirmed" ? p.Confirmed | bit : p.Confirmed }
            ).ToArray() };
        }
        SyncFrame? candidates = null;
        foreach (var provider in account.Providers)
        {
            var bit = provider.Provider;
            var eligible = ready(bit) && provider.Mask != 0
                ? restrict(new(Exclude: provider.Exclude), candidates ??= Candidates(account, frame))
                    .Points.Where(p => provider.Allowed(account.Node, p))
                    .Select(p => p.Id).ToHashSet() : [];
            frame = frame with { Points = frame.Points.Select(p =>
            {
                if ((p.Services & bit) == 0) return p;
                var state = provider.Deliveries.GetValueOrDefault(p.Id)?.State;
                if (state == "Skipped" || (state == null && !eligible.Contains(p.Id) && !provider.Covers(p))) return p;
                return p with { Handled = p.Handled | bit, Confirmed = state == "Confirmed" ? p.Confirmed | bit : p.Confirmed };
            }).ToArray() };
        }
        return frame;
    }

    internal static int Supported(int provider) => provider == 1 ? 15 : provider is 2 or 4 ? 4 : 0;
}
