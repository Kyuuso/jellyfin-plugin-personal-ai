namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed record ProviderChoice(int Provider, Guid Id, int Mask, DateTimeOffset Since);
internal sealed record DeliveryState(string State, DateTimeOffset At, int Checks = 0);

internal sealed class ProviderAccount
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid Authorization { get; set; } = Guid.NewGuid();
    public int Provider { get; set; }
    public string Name { get; set; } = "";
    public string Account { get; set; } = "";
    public string Encrypted { get; set; } = "";
    public int Mask { get; set; }
    public bool Share { get; set; }
    public int Minutes { get; set; } = 15;
    public Guid[] Exclude { get; set; } = [];
    public DateTimeOffset Since { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset Next { get; set; }
    public DateTimeOffset RetryAfter { get; set; }
    public string? Error { get; set; }
    public Dictionary<Guid, DeliveryState> Deliveries { get; set; } = [];

    internal SharedRoute? Route(Guid node, string host) => !Share || Mask == 0 ? null :
        new(node, Id, Provider, Mask, Deliveries.Where(d => d.Value.State == "Confirmed")
            .OrderByDescending(d => d.Value.At).Take(128).Select(d => d.Key).ToArray(), Host: host);

    internal bool Allowed(Guid node, ProgressPoint point) =>
        (Mask & point.Category) != 0 && !point.Historical && point.DecisionOrigin == null && point.At > Since &&
        (point.Origin == node || (Share && (Provider switch { 1 => point.Trakt, 2 => point.AniList, 4 => point.Mal, _ => null }) == Id));

    // Save this claim in the same atomic account update BEFORE performing I/O.
    internal string? Claim(Guid id, DateTimeOffset now)
    {
        if (!Deliveries.TryGetValue(id, out var previous) || (previous.State == "Retry" && previous.At.AddMinutes(15) <= now))
        {
            Deliveries[id] = new("Uncertain", now);
            return "Send";
        }
        if (previous.State != "Uncertain" || previous.Checks >= 3 || previous.At.AddMinutes(10) > now) return null;
        Deliveries[id] = previous with { At = now, Checks = previous.Checks + 1 };
        return "Check";
    }

    internal void Finish(Guid id, string state, DateTimeOffset now) =>
        Deliveries[id] = new(state, now, Deliveries.GetValueOrDefault(id)?.Checks ?? 0);
}

internal static class ProviderFlow
{
    internal static SyncFrame Publish(SyncAccount account, SyncFrame local, string host)
    {
        Guid? Destination(ProgressPoint p, int provider) => p.Historical || p.DecisionOrigin != null || p.Origin != account.Node ? null :
            account.Using.FirstOrDefault(c => c.Provider == provider && (c.Mask & p.Category) != 0 && p.At > c.Since)?.Id;
        return local with
        {
            Points = local.Points.Select(p => p with { Trakt = Destination(p, 1), AniList = Destination(p, 2), Mal = Destination(p, 4) }).ToArray(),
            Routes = account.Providers.Select(p => p.Route(account.Node, host)).OfType<SharedRoute>().ToArray()
        };
    }

    internal static int Supported(int provider) => provider == 1 ? 15 : provider is 2 or 4 ? 4 : 0;
}
