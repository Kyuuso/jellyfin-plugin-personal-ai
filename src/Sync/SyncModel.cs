using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed record SyncPeer(string Name, string Url, string Secret)
{
    internal byte[] Key()
    {
        if (Secret is not { Length: >= 43 and <= 256 } || Secret.Any(char.IsWhiteSpace)) return [];
        var text = Secret.Replace('-', '+').Replace('_', '/');
        try { return Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '=')); }
        catch (FormatException) { return []; }
    }

    internal static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 64
        && name.All(c => c >= ' ' && c <= '~' && c != ',') && name.Trim() == name;

    internal bool Valid() => ValidName(Name) && Key().Length >= 32 && Uri.TryCreate(Url, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "";
}

internal sealed record SyncConfig(bool Enabled = false, string Name = "", SyncPeer[]? Peers = null, ProviderOptions? Providers = null,
    CompatServer[]? Jellyfin = null)
{
    internal static SyncConfig Load(string folder)
    {
        var path = Path.Combine(folder, "sync.json");
        if (!File.Exists(path)) return new();
        SyncConfig? config;
        try { config = JsonSerializer.Deserialize<SyncConfig>(File.ReadAllBytes(path)); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
        if (config is not { Enabled: true, Peers.Length: <= 16 } || (config.Peers.Length == 0 && config.Providers == null && config.Jellyfin is not { Length: > 0 })
            || !SyncPeer.ValidName(config.Name)
            || config.Peers.Any(p => p == null || !p.Valid() || p.Name == config.Name)
            || !CompatServer.Valid(config)
            || config.Peers.DistinctBy(p => p.Name).Count() != config.Peers.Length
            || config.Peers.DistinctBy(p => Convert.ToBase64String(p.Key())).Count() != config.Peers.Length) return new();
        return config;
    }
}

internal sealed record MediaKey(string Kind, Dictionary<string, string> Ids, Dictionary<string, string>? Series,
    int? Season, int? Episode, long Duration, string Edition)
{
    private static bool Agree(Dictionary<string, string>? a, Dictionary<string, string>? b)
    {
        if (a == null || b == null) return false;
        var shared = a.Keys.Intersect(b.Keys).ToArray();
        return shared.Length != 0 && shared.All(k => a[k] == b[k]);
    }

    internal bool SameTitle(MediaKey other)
    {
        if (Kind != other.Kind) return false;
        if (Ids.Keys.Intersect(other.Ids.Keys).Any()) return Agree(Ids, other.Ids);
        return Kind == "Episode" && Season is >= 0 && Episode is > 0 && Season == other.Season
            && Episode == other.Episode && Agree(Series, other.Series);
    }

    internal bool Compatible(MediaKey other) => SameTitle(other) && Edition == other.Edition
        && Duration > 0 && other.Duration > 0
        && Math.Abs(Duration - other.Duration) <= Math.Min(TimeSpan.TicksPerMinute, Math.Min(Duration, other.Duration) / 200);

    internal IEnumerable<string> Keys()
    {
        foreach (var id in Ids) yield return Kind + ":" + id.Key + ":" + id.Value;
        if (Kind == "Episode" && Series != null && Season != null && Episode != null)
            foreach (var id in Series) yield return $"S:{id.Key}:{id.Value}:{Season}:{Episode}";
    }
}

internal sealed record ProgressPoint(Guid Id, Guid Origin, long Sequence, MediaKey Media, long Position,
    bool Played, DateTimeOffset At, Dictionary<Guid, long> Clock, bool Historical = false,
    bool MayForward = true, Guid? Trakt = null, Guid? AniList = null, Guid? DecisionOrigin = null, Guid? Mal = null)
{
    internal int Category => (Media.Kind == "Movie" ? 1 : 4) * (Played ? 1 : 2);

    internal static ProgressPoint Decide(Guid node, long revision, ProgressPoint selected, ProgressPoint[] choices) =>
        New(node, revision, selected.Media, selected.Position, selected.Played, DateTimeOffset.UtcNow, choices,
            selected.Historical) with { DecisionOrigin = selected.DecisionOrigin ?? selected.Origin, MayForward = selected.MayForward };
    internal static ProgressPoint New(Guid origin, long sequence, MediaKey media, long position, bool played,
        DateTimeOffset at, IEnumerable<ProgressPoint> parents, bool historical = false)
    {
        var clock = parents.SelectMany(p => p.Clock).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Max(p => p.Value));
        clock[origin] = sequence;
        return new(Guid.NewGuid(), origin, sequence, media, played ? 0 : position, played, at, clock, historical);
    }

    internal bool AllowedAfter(DateTimeOffset? cutoff) => !cutoff.HasValue || (!Historical && At > cutoff.Value);
    internal bool Valid() => Id != Guid.Empty && Origin != Guid.Empty && Sequence > 0 && Clock is { Count: <= 64 }
        && Clock.GetValueOrDefault(Origin) == Sequence && At <= DateTimeOffset.UtcNow.AddMinutes(2)
        && Media is { Kind: "Movie" or "Episode", Ids.Count: <= 6, Duration: > 0, Edition.Length: <= 128 }
        && (Media.Ids.Count == 0 || Recommendations.ExternalIds(Media.Ids)?.Count == Media.Ids.Count)
        && (Media.Series == null || Recommendations.ExternalIds(Media.Series)?.Count == Media.Series.Count)
        && Media.Keys().Any() && (Played ? Position == 0 : Position > 0 && Position < Media.Duration);

    internal static ProgressPoint[] Heads(IEnumerable<ProgressPoint> values)
    {
        var points = values.DistinctBy(p => p.Id).ToArray();
        return points.Where(p => !points.Any(q => p.Id != q.Id && q.Clock.GetValueOrDefault(p.Origin) >= p.Sequence))
            .OrderBy(p => p.Id).ToArray();
    }
}

// Movie watched/resume = 1/2, episode watched/resume = 4/8. Services are independent and opt-in.
public sealed record LinkRules(int Send = 15, int Receive = 15, bool Relay = true, bool Forward = true,
    Guid[]? Exclude = null, int Services = 0)
{
    internal bool Valid() => Send is >= 0 and <= 15 && Receive is >= 0 and <= 15 && Services is >= 0 and <= 7
        && (Exclude == null || (Exclude.Length <= 64 && !Exclude.Contains(Guid.Empty)));

    internal SyncFrame Outbound(SyncFrame frame, Guid node, int wanted = 15, int services = 0) =>
        Limit(frame, Send & wanted, Services & services, node);

    internal SyncFrame Inbound(SyncFrame frame) => Limit(frame, Receive, Services, null);

    internal SyncFrame ForPreview(SyncFrame frame, Guid node, SyncReply permission) =>
        permission is { Error: null, Wanted: >= 0 and <= 15 }
            ? Outbound(frame, node, permission.Wanted.Value)
            : throw new InvalidOperationException("Preview permission unavailable");

    private SyncFrame Limit(SyncFrame frame, int mask, int services, Guid? local)
    {
        bool Pass(Guid origin, bool forward) => local == null || origin == local || (Relay && forward);
        return frame with
        {
            Points = frame.Points.Where(p => (p.Category & mask) != 0 && Pass(p.DecisionOrigin ?? p.Origin, p.MayForward))
                .Select(p => p with { MayForward = p.MayForward && (local == null || Forward),
                    Trakt = (services & 1) != 0 ? p.Trakt : null, AniList = (services & 2) != 0 ? p.AniList : null,
                    Mal = (services & 4) != 0 ? p.Mal : null }).ToArray(),
            Routes = (frame.Routes ?? []).Where(r => (services & r.Provider) != 0 && Pass(r.Node, r.MayForward))
                .Select(r => r with { MayForward = r.MayForward && (local == null || Forward) }).ToArray()
        };
    }
}

internal sealed record SharedRoute(Guid Node, Guid Id, int Provider, int Mask, Guid[] Confirmed, bool MayForward = true,
    string Host = "");
internal sealed record SyncLink(Guid Id, string Peer, string Token, Guid Other, DateTimeOffset Start, Guid[] Reviewed,
    Guid[]? MergeNodes = null, Dictionary<Guid, long>? Floors = null, LinkRules? Rules = null)
{
    internal LinkRules Policy => Rules ?? new();
}
internal sealed record SyncInvite(string Peer, string Code, string Mode, DateTimeOffset Expires,
    Guid? ClaimedBy = null, string? Token = null, Guid? Link = null, LinkRules? Rules = null, int Wanted = 15);
internal sealed record SyncDraft(Guid Id, string Peer, string Token, Guid Other, string Mode, string Stamp, string Plan,
    DateTimeOffset Expires, LinkRules? Rules = null, int Wanted = 15, SyncLink? Prepared = null);
internal sealed record SyncConflict(Guid Item, string Title, ProgressPoint[] Options)
{
    public string Version => string.Join("-", Options.Select(p => p.Id.ToString("N")).Order());
}
internal sealed class SyncAccount
{
    public Guid Node { get; set; } = Guid.NewGuid();
    public long Revision { get; set; }
    public long PolicyRevision { get; set; }
    public List<CompatAccount> Jellyfin { get; set; } = [];
    public List<ProviderAccount> Providers { get; set; } = [];
    public List<ProviderChoice> Using { get; set; } = [];
    public SharedRoute[] Available { get; set; } = [];
    public List<SyncLink> Links { get; set; } = [];
    public List<SyncInvite> Invites { get; set; } = [];
    public List<SyncDraft> Drafts { get; set; } = [];
    public Dictionary<Guid, ProgressPoint> Local { get; set; } = [];
    public Dictionary<Guid, long> Baseline { get; set; } = [];
    public Dictionary<Guid, long> Imported { get; set; } = [];
    public Dictionary<Guid, ProgressPoint> Applied { get; set; } = [];
    public List<SyncConflict> Conflicts { get; set; } = [];
    public ProgressPoint[] Pending { get; set; } = [];
    public DateTimeOffset? LastSync { get; set; }
    public string[] Offline { get; set; } = [];
}

internal sealed record SyncFrame(Guid[] Nodes, ProgressPoint[] Points, string[] Offline, Dictionary<Guid, long>? Revisions = null,
    SharedRoute[]? Routes = null)
{
    internal SyncFrame Filter(SyncLink edge)
    {
        var approved = edge.Reviewed.ToHashSet();
        return this with { Points = Points.Where(p => approved.Contains(p.Id)
            || (edge.MergeNodes != null && !edge.MergeNodes.Contains(p.Origin))
            || (p.AllowedAfter(edge.Start) && p.Sequence > (edge.Floors?.GetValueOrDefault(p.Origin) ?? 0))).ToArray() };
    }
    internal static SyncFrame Join(IEnumerable<SyncFrame> frames)
    {
        var pieces = frames.ToArray();
        return new(pieces.SelectMany(f => f.Nodes).Distinct().Order().ToArray(),
            pieces.SelectMany(f => f.Points).DistinctBy(p => p.Id).OrderBy(p => p.Id).ToArray(),
            pieces.SelectMany(f => f.Offline).Distinct().Order().ToArray(),
            pieces.SelectMany(f => f.Revisions ?? []).GroupBy(k => k.Key).ToDictionary(g => g.Key, g => g.Max(p => p.Value)),
            pieces.SelectMany(f => f.Routes ?? []).DistinctBy(r => r.Id).ToArray());
    }
    internal string Stamp() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join(',', Nodes.Order()) + "/" + string.Join(',', Points.Select(p => p.Id).Order()))));
}

internal sealed record SyncPreview(string Server, int Changes, int Missing, int Conflicts, int Ambiguous, string Digest = "")
{
    internal static string Stamp(IEnumerable<SyncPreview> counts) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(counts.OrderBy(c => c.Server).ThenBy(c => c.Digest).ToArray())));
}
internal sealed record SyncOffer(Guid Node, SyncFrame Frame, string Mode, DateTimeOffset Expires, int Wanted = 15);
internal sealed record SyncWire(Guid Link, string Token, Guid Node, Guid[]? Visited = null, string? Code = null,
    string? Stamp = null, DateTimeOffset? Start = null, SyncFrame? Incoming = null, bool MetadataOnly = false,
    int Wanted = 15, int Services = 0);
internal sealed record SyncReply(SyncFrame? Frame = null, SyncOffer? Offer = null, SyncPreview[]? Counts = null,
    string? Error = null, int? Wanted = null);
