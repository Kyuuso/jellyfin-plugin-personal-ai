namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed record DeliveryState(string State, DateTimeOffset At, int Checks = 0, DateTimeOffset? EventAt = null);

internal class DeliveryLog
{
    public Dictionary<Guid, DeliveryState> Deliveries { get; set; } = [];
    public DateTimeOffset RetiredThrough { get; set; }

    internal void Remember(ProviderAccount old)
    {
        if (old.RetiredThrough > RetiredThrough) RetiredThrough = old.RetiredThrough;
        foreach (var (id, receipt) in old.Deliveries)
            if (receipt.State is "Confirmed" or "Uncertain") Deliveries[id] = receipt;
        Compact(Guid.Empty);
    }

    internal void Compact(Guid keep)
    {
        if (Deliveries.Count <= 4096) return;
        // Forgetting a receipt must never authorize a replay.
        foreach (var old in Deliveries.Where(d => d.Key != keep)
            .OrderBy(d => d.Value.EventAt ?? d.Value.At).Take(Deliveries.Count - 3840).ToArray())
        {
            var through = old.Value.EventAt ?? old.Value.At.AddMinutes(10);
            if (through > RetiredThrough) RetiredThrough = through;
            Deliveries.Remove(old.Key);
        }
    }

    internal bool Covers(ProgressPoint p) => p.At <= RetiredThrough || Deliveries.ContainsKey(p.Id);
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
    public DateTimeOffset Since { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset Next { get; set; }
    public DateTimeOffset RetryAfter { get; set; }
    public string? Error { get; set; }

    internal bool Allowed(Guid node, ProgressPoint point) =>
        (Mask & point.Category) != 0 && point.ClearedCategory == 0 && !point.Historical && point.DecisionOrigin == null && point.At > Since &&
        (point.At > RetiredThrough || Deliveries.ContainsKey(point.Id)) &&
        (point.Handled & Provider) == 0 && (point.Origin == node || (IncludeLinked && (point.Services & Provider) != 0));

    // Save this claim in the same atomic account update BEFORE performing I/O.
    internal string? Claim(Guid id, DateTimeOffset now, DateTimeOffset? eventAt = null)
    {
        if (!Deliveries.TryGetValue(id, out var previous) || (previous.State == "Retry" && previous.At.AddMinutes(15) <= now))
        {
            if (previous == null && (eventAt ?? now) <= RetiredThrough) return null;
            Deliveries[id] = new("Uncertain", now, EventAt: eventAt ?? previous?.EventAt ?? now);
            Compact(id);
            return "Send";
        }
        if (previous.State != "Uncertain" || previous.Checks >= 3 || previous.At.AddMinutes(10) > now) return null;
        Deliveries[id] = previous with { At = now, Checks = previous.Checks + 1 };
        return "Check";
    }

    internal void Finish(Guid id, string state, DateTimeOffset now)
    {
        var claim = Deliveries.GetValueOrDefault(id);
        Deliveries[id] = new(state, now, claim?.Checks ?? 0, claim?.EventAt);
    }
}

internal static class ProviderFlow
{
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
        foreach (var provider in account.Providers)
        {
            var bit = provider.Provider;
            var eligible = ready(bit) && provider.Mask != 0
                ? restrict(new(Exclude: provider.Exclude), frame).Points.Where(p => provider.Allowed(account.Node, p))
                    .Select(p => p.Id).ToHashSet() : [];
            frame = frame with { Points = frame.Points.Select(p =>
            {
                if ((p.Services & bit) == 0) return p;
                var state = provider.Deliveries.GetValueOrDefault(p.Id)?.State;
                if (state == "Skipped" || (state == null && !eligible.Contains(p.Id) && p.At > provider.RetiredThrough)) return p;
                return p with { Handled = p.Handled | bit, Confirmed = state == "Confirmed" ? p.Confirmed | bit : p.Confirmed };
            }).ToArray() };
        }
        return frame;
    }

    internal static int Supported(int provider) => provider == 1 ? 15 : provider is 2 or 4 ? 4 : 0;
}
