using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// "As" is the name that this server has there, when it is not the one of the configuration.
// With "AllowHttp", an administrator accepts an address without HTTPS. The messages are encrypted anyway, see PeerChannel.
// With "Join", the other administrator has not used the code yet, and until then nobody else has the secret.
// With "Match", the accounts of the same person on both servers are linked by themselves. See SyncMatch.
internal sealed record SyncPeer(string Name, string Url, string Secret, string? As = null, bool Match = false, bool AllowHttp = false, PeerJoin? Join = null)
{
    internal string Local(SyncConfig config) => As ?? config.Name;

    internal byte[] Key()
    {
        if (Secret is not { Length: >= 43 and <= 256 } || Secret.Any(char.IsWhiteSpace)) return [];
        var text = Secret.Replace('-', '+').Replace('_', '/');
        try { return Convert.FromBase64String(text.PadRight((text.Length + 3) / 4 * 4, '=')); }
        catch (FormatException) { return []; }
    }

    internal static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 64
        && name.All(c => c >= ' ' && c <= '~' && c != ',') && name.Trim() == name;

    internal bool Valid() => ValidName(Name) && Key().Length >= 32 && As != Name && (As == null || ValidName(As))
        && Uri.TryCreate(Url, UriKind.Absolute, out var uri) && (uri.Scheme == "https" || (AllowHttp && uri.Scheme == "http")) && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "";
}

// What this server keeps of a code until it is used, once.
internal sealed record PeerJoin(string Token, string Pair, DateTimeOffset Expires);

internal sealed record SyncConfig(bool Enabled = false, string Name = "", SyncPeer[]? Peers = null, ProviderOptions? Providers = null,
    CompatServer[]? Jellyfin = null)
{
    // The file exists but cannot be used. Links may be configured in it, which is not the same as having none.
    internal bool Broken { get; private init; }

    internal static string File(string folder) => Path.Combine(folder, "sync.json");

    // What the file says, also when it is turned off. Null when it cannot be read.
    internal static SyncConfig? Read(string folder)
    {
        if (!System.IO.File.Exists(File(folder))) return new();
        try { return JsonSerializer.Deserialize<SyncConfig>(System.IO.File.ReadAllBytes(File(folder))); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    internal static SyncConfig Load(string folder) => Read(folder) switch
    {
        null => new() { Broken = true },
        { Enabled: false } => new(),
        var config => config.Valid() ? config : new() { Broken = true }
    };

    internal bool Empty => Peers is not { Length: > 0 } && Providers == null && Jellyfin is not { Length: > 0 };

    internal bool Valid() => Peers is { Length: <= 16 } && !Empty && SyncPeer.ValidName(Name)
        && Peers.All(p => p != null && p.Valid() && p.Name != Name)
        && CompatServer.Valid(this)
        && Peers.DistinctBy(p => p.Name).Count() == Peers.Length
        && Peers.DistinctBy(p => Convert.ToBase64String(p.Key())).Count() == Peers.Length;
}

internal sealed record MediaKey(string Kind, Dictionary<string, string> Ids, Dictionary<string, string>? Series,
    int? Season, int? Episode, long Duration, string Edition, int? Last = null)
{
    // Keep only a known label. File names and paths never leave this server or reach its sync file.
    // The path can come from another Jellyfin on a different operating system.
    internal static string EditionOf(string? path, params string?[] titles)
    {
        static string Words(string? text) =>
            " " + Regex.Replace((text ?? "").Replace("'", "").Replace("’", ""), @"[\W_]+", " ").Trim().ToLowerInvariant() + " ";
        var name = Words(Path.GetFileNameWithoutExtension((path ?? "").Split('/', '\\')[^1]));
        var rest = name;
        // Words of the title are not a label, as in Uncut Gems. Neither is the start of a name in another language.
        foreach (var title in titles.Select(Words).Where(t => t.Length > 2).OrderByDescending(t => t.Length))
            if (rest.IndexOf(title, StringComparison.Ordinal) is >= 0 and var at) rest = rest.Remove(at, title.Length - 1);
        var label = Regex.Match(rest, " (directors cut|extended|theatrical|final cut|unrated|uncut|remastered) ");
        return label.Success && (label.Index > 0 || rest != name) ? label.Value.Trim().Replace("directors", "director's") : "";
    }

    // The last episode of a file that holds several. An unusual range is left out, since peers reject the whole message.
    internal static int? LastOf(int? episode, int? end) => episode is > 0 && end > episode && end - episode < 100 ? end : null;

    // Null without any service in common.
    private static bool? Agree(Dictionary<string, string>? a, Dictionary<string, string>? b)
    {
        if (a == null || b == null) return null;
        bool? same = null;
        foreach (var (service, id) in a)
        {
            if (!b.TryGetValue(service, out var other)) continue;
            if (other != id) return false;
            same = true;
        }
        return same;
    }

    internal bool SameTitle(MediaKey other)
    {
        if (Kind != other.Kind) return false;
        return Agree(Ids, other.Ids) ?? (Kind == "Episode" && Season is >= 0 && Episode is >= 0 && Season == other.Season
            && Episode == other.Episode && Agree(Series, other.Series) == true);
    }

    // A file can hold several episodes. The identifiers of its own are those of the first one.
    internal IEnumerable<MediaKey> Each() => Last is not { } last || Episode is not { } first ? [this]
        : [this, .. Enumerable.Range(first + 1, last - first).Select(n => this with { Episode = n, Last = null, Ids = [] })];

    internal IEnumerable<string> AllKeys() => Each().SelectMany(k => k.Keys());

    // This identification and what is left of an older one. An identifier that a title has lost still says which one it is,
    // unless the ones that it has now contradict the older ones.
    internal MediaKey After(MediaKey old)
    {
        static bool Another(int? a, int? b) => a != null && b != null && a != b;
        static bool Unlike(Dictionary<string, string>? a, Dictionary<string, string>? b) => a != null && b != null
            && a.Keys.Where(b.ContainsKey).ToArray() is { Length: > 0 } shared && !shared.Any(k => a[k] == b[k]);
        static Dictionary<string, string> Fill(Dictionary<string, string>? a, Dictionary<string, string>? b) => (a ?? []).Concat(b ?? []).DistinctBy(i => i.Key).ToDictionary();
        return Kind != old.Kind || Another(Season, old.Season) || Another(Episode, old.Episode) || Unlike(Ids, old.Ids) || Unlike(Series, old.Series) ? this : this with { Ids = Fill(Ids, old.Ids),
            Series = Kind == "Episode" ? Fill(Series, old.Series) : null, Season = Season ?? old.Season, Episode = Episode ?? old.Episode, Last = Episode == null ? old.Last : Last };
    }

    // Only which title it is.
    internal MediaKey Bare() => this with { Duration = 0, Edition = "" };
    // One read from a file may lack anything.
    internal bool Complete() => Kind != null && Edition != null && Ids?.ContainsValue(null!) == false && Series?.ContainsValue(null!) != true;

    internal bool Compatible(MediaKey other) => SameTitle(other) && SameCut(Edition, Duration, other.Edition, other.Duration);

    internal static bool SameCut(string edition, long duration, string otherEdition, long otherDuration) =>
        edition == otherEdition && duration > 0 && otherDuration > 0
        && Math.Abs(duration - otherDuration) <= Math.Min(TimeSpan.TicksPerMinute, Math.Min(duration, otherDuration) / 200);

    internal IEnumerable<string> Keys()
    {
        foreach (var id in Ids) yield return Kind + ":" + id.Key + ":" + id.Value;
        if (Kind == "Episode" && Series != null && Season != null && Episode != null)
            foreach (var id in Series) yield return $"S:{id.Key}:{id.Value}:{Season}:{Episode}";
    }
}

internal sealed record Replay(MediaKey Media, DateTimeOffset At);
internal sealed record ChosenEvent(Guid Id, Guid Origin, long Sequence, DateTimeOffset At);
internal sealed record ProgressPoint(Guid Id, Guid Origin, long Sequence, MediaKey Media, long Position,
    bool Played, DateTimeOffset At, Dictionary<Guid, long> Clock, bool Historical = false,
    bool MayForward = true, Guid? DecisionOrigin = null, int Services = 7, int Handled = 0, int Confirmed = 0,
    int ClearedCategory = 0, ChosenEvent? Chosen = null,
    // A copy of an event whose origin is gone, with the counter that its new origin had in that event. See Adopt and Inherit.
    long? Adopted = null,
    // The new origin has read the same state on its own, as the event that this counter names. See Inherit.
    bool Reread = false,
    // The run of the server that made it. After restoring a backup, two events can have the same counter. See SyncClaim.
    int Run = 0,
    // A decision about an event of a direct neighbor that this server had not seen. See Trusted.
    bool Unproven = false)
{
    // Services receive the event the user chose, not the decision. Its own identity keeps its receipts valid.
    internal ProgressPoint Delivery => Chosen is not { } c ? this :
        this with { Id = c.Id, Origin = c.Origin, Sequence = c.Sequence, At = c.At, DecisionOrigin = null, Chosen = null };
    // When it was played, not when the user resolved the conflict.
    internal DateTimeOffset PlayedAt => Chosen?.At ?? At;
    internal long Value => Played ? -1 : Position;
    internal int Category => ClearedCategory != 0 ? ClearedCategory : (Media.Kind == "Movie" ? 1 : 4) * (Played ? 1 : 2);
    internal bool ValidClear() => !Historical && !Played && Position == 0 &&
        (Media.Kind == "Movie" ? ClearedCategory is 1 or 2 : ClearedCategory is 4 or 8);
    // More than 30,000 years at one event per second. Never increment an unbounded peer value.
    internal const long MaxRevision = 1_000_000_000_000;

    internal static ProgressPoint Decide(Guid node, long revision, ProgressPoint selected, ProgressPoint[] choices)
    {
        // What the user had kept only on this server is now for the linked accounts, but still not a view for the services.
        var kept = selected.Origin == node && selected.DecisionOrigin == node && selected.Chosen == null;
        return New(node, revision, selected.Media, selected.Position, selected.Played, DateTimeOffset.UtcNow, choices,
            selected.Historical && !kept) with { DecisionOrigin = selected.DecisionOrigin ?? selected.Origin,
                MayForward = selected.MayForward || kept, ClearedCategory = selected.ClearedCategory,
                Services = selected.Services, Handled = selected.Handled, Confirmed = selected.Confirmed, Unproven = selected.Unproven,
                Chosen = selected.DecisionOrigin != null && !kept ? selected.Chosen
                    : new(selected.Id, selected.Origin, selected.Sequence, selected.At) };
    }

    // After restoring a backup, a counter continues from the value the others know.
    internal const long MaxGap = 10_000_000;
    internal static long Advance(long own, long seen) =>
        seen > own && seen <= MaxRevision && seen - own <= MaxGap ? seen : own;
    internal static ProgressPoint New(Guid origin, long sequence, MediaKey media, long position, bool played,
        DateTimeOffset at, IEnumerable<ProgressPoint> parents, bool historical = false)
    {
        var clock = parents.SelectMany(p => p.Clock).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Max(p => p.Value));
        sequence = Math.Max(sequence, checked(clock.GetValueOrDefault(origin) + 1));
        if (sequence is <= 0 or > MaxRevision) throw new InvalidOperationException("Invalid local revision");
        clock[origin] = sequence;
        // Peers reject a whole message over one future date. Stored playback dates are not always right.
        if (historical && at > DateTimeOffset.UtcNow) at = DateTimeOffset.UtcNow;
        return new(Guid.NewGuid(), origin, sequence, media, played ? 0 : position, played, at, clock, historical);
    }

    internal bool AllowedAfter(DateTimeOffset? cutoff) => !cutoff.HasValue || (!Historical && At > cutoff.Value);
    internal bool Valid() => Id != Guid.Empty && Origin != Guid.Empty && Sequence > 0 && Clock is { Count: <= 512 }
        && Clock.GetValueOrDefault(Origin) == Sequence && At <= DateTimeOffset.UtcNow.AddMinutes(10)
        && Clock.All(pair => pair.Key != Guid.Empty && pair.Value is > 0 and <= MaxRevision)
        && (Chosen == null || (Chosen.Id != Guid.Empty && Chosen.Origin == DecisionOrigin
            && Chosen.Sequence is > 0 and <= MaxRevision && Chosen.At <= DateTimeOffset.UtcNow.AddMinutes(10)))
        && (Adopted == null ? !Reread : Adopted >= 0 && Adopted <= Sequence)
        && Services is >= 0 and <= 7 && (Handled & ~Services) == 0 && (Confirmed & ~Handled) == 0
        && Media is { Kind: "Movie" or "Episode", Ids.Count: <= 6, Duration: > 0, Edition.Length: <= 128 }
        && (Media.Ids.Count == 0 || Recommendations.ExternalIds(Media.Ids)?.Count == Media.Ids.Count)
        && (Media.Series is not { Count: > 0 } || Recommendations.ExternalIds(Media.Series)?.Count == Media.Series.Count)
        && Media.Last == MediaKey.LastOf(Media.Episode, Media.Last)
        && Media.Keys().Any() && (ClearedCategory != 0 ? ValidClear() : Played ? Position == 0 : Position > 0 && Position < Media.Duration);

    // The same position, to the tick, is the same playback that came by two ways, such as a plain Jellyfin that two servers
    // used or an account that was linked again. A mark or a removal says less, since each server can have its own playback
    // behind it, unless it also has the same date, to the tick.
    internal (long, int, long)? Playback => ClearedCategory == 0 && Value > 0 ? (Value, 0, 0)
        : PlayedAt > DateTimeOffset.UnixEpoch ? (Value, ClearedCategory, PlayedAt.UtcTicks) : null;

    // What goes on from one of those events goes on from all of them, unless the others also went on to this one.
    // What the known event covers can be continued, but never replaces that event, whatever its clock says.
    internal static ProgressPoint[] Heads(IEnumerable<ProgressPoint> values, ProgressPoint? known = null, ProgressPoint[]? covered = null)
    {
        var points = values.DistinctBy(p => p.Id).OrderBy(p => p.Id).ToArray();
        var replaced = points.Select(p => points.Where(q => p.Id != q.Id && p.Dominates(q)).ToArray()).ToArray();
        var playbacks = points.Select(p => p.Playback).ToArray();
        var continued = replaced.Select(r => r.Select(q => q.Playback).Where(v => v != null).ToHashSet()).ToArray();
        bool Below(int q, int p) => points[p].Id == known?.Id && covered?.Any(c => c.Id == points[q].Id) == true;
        bool Replaces(int q, int p) => p != q && !Below(q, p) && (replaced[q].Contains(points[p]) || (continued[q].Contains(playbacks[p])
            && !replaced[p].Contains(points[q]) && !continued[p].Contains(playbacks[q])));
        var all = Enumerable.Range(0, points.Length).ToArray();
        var heads = all.Where(p => !all.Any(q => Replaces(q, p))).Select(p => points[p]).ToArray();
        return heads.Length > 0 ? heads : Last(points);
    }

    // Only by their clocks.
    internal static ProgressPoint[] Last(ProgressPoint[] points) =>
        points.Where(p => !points.Any(q => p.Id != q.Id && q.Dominates(p))).ToArray();

    // Independent changes that end in the same state need no decision. Null means a real conflict.
    internal static ProgressPoint? Agreed(ProgressPoint[] heads, ProgressPoint? current = null) =>
        heads.Length > 0 && heads.All(h => h.Played == heads[0].Played && h.Position == heads[0].Position)
            ? heads.FirstOrDefault(h => h.Id == current?.Id) ?? heads[0] : null;

    // Playing on past the point where another server stopped continues it, so there is nothing left to choose. This is
    // decided where it is played and once that point is known, never by comparing the clocks of two servers.
    internal static IEnumerable<ProgressPoint> Passed(IEnumerable<SyncConflict> conflicts, MediaKey media, long value) =>
        conflicts.SelectMany(c => c.Options).Where(p => p is { Played: false, ClearedCategory: 0 } && p.Media.Compatible(media)
            && (value == -1 || value > p.Position));

    // The clock without what being a copy has added to it.
    internal Dictionary<Guid, long> Original
    {
        get
        {
            var clock = new Dictionary<Guid, long>(Clock);
            if (Adopted is > 0 and var counter) clock[Origin] = counter;
            else if (Adopted == 0) clock.Remove(Origin);
            return clock;
        }
    }

    // What continues the original also continues its copy, although it has not seen it. So does any other state that the
    // new origin reads later, even if it never knew the original.
    internal bool Dominates(ProgressPoint other) => Follows(Clock, other.Clock) || (other.Adopted != null
        && ((Adopted == null && Follows(Clock, other.Original) && !Follows(other.Clock, Clock))
            || (Clock.GetValueOrDefault(other.Origin) > other.Sequence - (other.Reread ? 1 : 0) && (Value != other.Value || ClearedCategory != other.ClearedCategory))));

    private static bool Follows(Dictionary<Guid, long> later, Dictionary<Guid, long> earlier) =>
        earlier.All(k => later.GetValueOrDefault(k.Key) >= k.Value) && later.Any(k => k.Value > earlier.GetValueOrDefault(k.Key));
}

// Movie watched/resume = 1/2, episode watched/resume = 4/8. Services are independent and opt-in.
public sealed record LinkRules(int Send = 15, int Receive = 15, bool Relay = true, bool Forward = true,
    Guid[]? Exclude = null, int Services = 0, bool Clears = false, bool Availability = false,
    int LastSend = 0, int LastReceive = 0)
{
    // Pausing a direction keeps its categories, so that resuming it does not open the others.
    internal LinkRules Remember(LinkRules? saved) => this with
    {
        LastSend = Send != 0 ? 0 : saved is { Send: > 0 } s ? s.Send : saved?.LastSend ?? 0,
        LastReceive = Receive != 0 ? 0 : saved is { Receive: > 0 } r ? r.Receive : saved?.LastReceive ?? 0
    };

    // A library that is not visible now cannot be offered in the profile, so its exclusion stays.
    internal static Guid[] Keep(Guid[]? saved, Guid[]? chosen, ICollection<Guid> visible) =>
        (saved ?? []).Where(id => !visible.Contains(id) || (chosen ?? []).Contains(id)).Union(chosen ?? []).ToArray();
    internal bool CanAsk(int mask) => Availability && (Receive & mask) != 0;
    internal bool CanAnswer(int mask, bool forwarded) => Availability && (Send & mask) != 0 && (!forwarded || Forward);
    internal bool Valid() => Send is >= 0 and <= 15 && Receive is >= 0 and <= 15 && Services is >= 0 and <= 7
        && LastSend is >= 0 and <= 15 && LastReceive is >= 0 and <= 15
        && (Exclude == null || (Exclude.Length <= MaxExcluded && !Exclude.Contains(Guid.Empty)));
    // Far more than the libraries of a server, since one that changes its folders can add to the list by itself.
    internal const int MaxExcluded = 1024;

    internal SyncFrame Outbound(SyncFrame frame, Guid node, int wanted = 15, int services = 0, bool clears = false, Guid? to = null) =>
        Limit(frame, Send & wanted, Services & services, node, clears && Clears, to);

    internal SyncFrame Inbound(SyncFrame frame) => Limit(frame, Receive, Services, null, Clears);

    internal SyncFrame ForPreview(SyncFrame frame, Guid node, SyncReply permission) =>
        permission is { Error: null, Wanted: >= 0 and <= 15 }
            ? Outbound(frame, node, permission.Wanted.Value, clears: permission.Clears)
            : throw new InvalidOperationException("Preview permission unavailable");

    private SyncFrame Limit(SyncFrame frame, int mask, int services, Guid? local, bool clears, Guid? to = null)
    {
        // A decision about an event of the other side goes back to it. That is no relay, unless a third server only says so.
        bool Pass(ProgressPoint p) => local == null || (p.DecisionOrigin ?? p.Origin) is var origin && origin == local
            || (origin == to && !p.Unproven) || (Relay && p.MayForward);
        // What must not be relayed does not count at all, not even to replace another event.
        frame = frame with { Points = frame.Points.Where(Pass).ToArray() };
        // The other side rejects the whole message if one event is not valid. Leave that one out, so that the others arrive.
        frame = frame.Only(p => (local == null || p.Valid()) && (p.ClearedCategory == 0 || clears) && (p.Category & mask) != 0);
        return frame with
        {
            // A paused link exchanges nothing, so both sides can use the same plain Jellyfin.
            Plain = (Send | Receive) == 0 ? null : frame.Plain,
            Holders = (Send | Receive) == 0 ? null : frame.Holders,
            // The names of other servers are only for a link that relays what they share.
            Offline = local == null || (Relay && Send != 0) ? frame.Offline : [],
            Partial = !frame.Complete,
            Points = frame.Points.Select(p => p with { MayForward = p.MayForward && (local == null || Forward),
                    Services = p.Services & services, Handled = p.Handled & services, Confirmed = p.Confirmed & services }).ToArray()
        };
    }
}

internal sealed record SyncLink(Guid Id, string Peer, string Token, Guid Other, DateTimeOffset Start, Guid[] Reviewed,
    Guid[]? MergeNodes = null, Dictionary<Guid, long>? Floors = null, LinkRules? Rules = null, bool Auto = false,
    // Until the first differences are settled without asking, the events that only the other side had. See SyncLibrary.Settle.
    Guid[]? Settle = null,
    // The name of the other account, when the two administrators made the link.
    string? Admin = null)
{
    internal LinkRules Policy => Rules ?? new();
}
internal sealed record SyncInvite(string Peer, string Code, string Mode, DateTimeOffset Expires,
    Guid? ClaimedBy = null, string? Token = null, Guid? Link = null, LinkRules? Rules = null, int Wanted = 15,
    string? Claimant = null, bool Approved = false, bool Auto = false);
internal sealed record SyncDraft(Guid Id, string Peer, string Token, Guid Other, string Mode, string Stamp, string Plan,
    DateTimeOffset Expires, LinkRules? Rules = null, int Wanted = 15, SyncLink? Prepared = null, bool Awaiting = false, bool Auto = false,
    string? Admin = null);
// A user that the administrator proposes to link with a server, and what the other administrator sees of it.
internal sealed record SyncProposal(string Peer, string Id, DateTimeOffset Expires);
internal sealed record SyncProposed(string Id, string Name);
internal sealed record LocalPlayback(bool Played, long Position, DateTimeOffset? At)
{
    internal long Value => Played ? -1 : Position;
}
// The file that had the state of a known event.
internal sealed record PlayedFile(Guid Event, Guid File);
internal enum LocalChange { Playback, Mark, Edit, Start, Import }
internal sealed record SyncConflict(Guid Item, string Title, ProgressPoint[] Options, LocalPlayback? Local = null, bool Watched = false)
{
    // Choosing another server's progress never removes a watched mark here.
    internal IEnumerable<ProgressPoint> Choices() => Options.Where(o => !Watched || o.Played || o.ValidClear());
    public string Version => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new { Item, Options = Options.Select(p => p.Id).Order(), Local })));
}
// Who the user is on Trakt. Without a token, since it is only used to recognize the same person on another server.
internal sealed record TraktIdentity(string Id, string Name);
internal sealed record SyncAccount
{
    public Guid Node { get; set; } = Guid.NewGuid();
    public long Revision { get; set; }
    // Only for a user who said who they are without connecting the service.
    public TraktIdentity? Trakt { get; set; }
    // The servers with which the user does not want a link made by itself.
    public List<string> Declined { get; set; } = [];
    public List<SyncProposal> Proposed { get; set; } = [];
    // What each link that the administrators made has written here. See KeptHistory.
    public Dictionary<Guid, Dictionary<Guid, KeptWrite>> Taken { get; set; } = [];
    internal TraktIdentity? Identity => Providers.Find(p => p.Provider == 1) is { } p ? new(p.Account, p.Name) : Trakt;
    internal void KeepLocal(SyncConflict conflict, MediaKey media, Guid file)
    {
        var state = conflict.Local ?? throw new InvalidOperationException("No local choice");
        ObserveClocks(conflict.Options);
        // Acknowledge the competing clocks privately. Only later playback may publish a successor.
        var decision = ProgressPoint.New(Node, ++Revision, media, state.Position, state.Played,
            state.At ?? DateTimeOffset.UnixEpoch, [.. conflict.Options, .. Included(conflict.Item)], historical: true);
        Applied[conflict.Item] = decision with { MayForward = false, DecisionOrigin = Node, Services = 0 };
        Hold(conflict.Item, file);
        Local.Remove(conflict.Item);
        Covered.Remove(conflict.Item);
        Conflicts.RemoveAll(c => c.Item == conflict.Item);
    }
    internal void Choose(SyncConflict conflict, ProgressPoint chosen)
    {
        ObserveClocks(conflict.Options);
        Local[conflict.Item] = ProgressPoint.Decide(Node, ++Revision, chosen, [.. conflict.Options, .. Included(conflict.Item)]) with { Run = Run };
        Imported.Remove(conflict.Item);
        Baseline.Remove(conflict.Item);
        Applied.Remove(conflict.Item);
        Covered.Remove(conflict.Item);
        Conflicts.RemoveAll(c => c.Item == conflict.Item);
    }
    internal void ObserveClocks(IEnumerable<ProgressPoint> points)
    {
        foreach (var point in points)
        {
            if (point?.Clock == null) throw new InvalidDataException("Missing clock");
            var seen = point.Clock.GetValueOrDefault(Node);
            if (seen is < 0 or > ProgressPoint.MaxRevision) throw new InvalidDataException("Invalid revision");
            Revision = Math.Max(Revision, seen);
        }
    }
    // The highest counter of another account seen here. That server may have lost it by restoring a backup. What a new link
    // said about a direct neighbor does not count.
    internal long Highest(Guid node) =>
        Events().Select(p => p.Clock.GetValueOrDefault(node))
            .Concat(Links.Where(l => l.Other == node || Links.All(o => o.Other != node)).Select(l => l.Floors?.GetValueOrDefault(node) ?? 0))
            .Concat(Providers.Select(p => Math.Max(p.Starts.GetValueOrDefault(node), p.Retired.GetValueOrDefault(node))))
            .Append(0).Max();
    internal bool CatchUp(long seen)
    {
        var before = Revision;
        Revision = ProgressPoint.Advance(Revision, seen);
        return Revision != before;
    }
    // The account is read again after a start. It can be the one of a backup, or the server may have stopped before it saved
    // the latest events. The others may have them.
    internal void Begin(int run)
    {
        foreach (var ended in Runs.Where(r => r.Value == long.MaxValue).Select(r => r.Key).ToArray()) Runs[ended] = Revision;
        if (Untold.Count == 0 || Runs.Count >= SyncClaim.MaxRuns) (Untold, Runs) = ([], []);
        Told.Clear();
        foreach (var link in Links) Untold.TryAdd(link.Id, Revision);
        Runs[run] = long.MaxValue;
    }
    private int Run => Runs.FirstOrDefault(r => r.Value == long.MaxValue).Key;
    // What this link has to be told, once after each start.
    internal SyncClaim? Claim(Guid link) => Untold.TryGetValue(link, out var known) ? new(known, Runs) : null;
    internal bool Lost(IReadOnlyDictionary<Guid, SyncClaim> claims) => Applied.Values.Any(p => claims.TryGetValue(p.Origin, out var claim) && !claim.Knows(p));
    // The origin of these events does not know them, so what it plays next would replace them unseen. They are kept as a
    // decision of this account, which the origin receives like any other. It is no new view for the services.
    internal bool Reclaim(IReadOnlyDictionary<Guid, SyncClaim> claims)
    {
        var lost = Applied.Where(p => claims.TryGetValue(p.Value.Origin, out var claim) && !claim.Knows(p.Value)).ToArray();
        foreach (var (item, old) in lost)
            Replace(item, old, ProgressPoint.Decide(Node, ++Revision, old, [old, .. Included(item)]));
        return lost.Length > 0;
    }
    // What was played here before anyone could say what was missing does not know those events either, whatever its counter.
    // The user has to choose. A later decision between both does know it, and then it has the component that is added here.
    // An account that has already answered since the start knows it too, however late its clock is.
    internal bool Fork(IEnumerable<ProgressPoint> points, SyncClaim claim)
    {
        var returned = points.Where(p => p.Origin != Node && !Told.Contains(p.Origin) && p.Clock.GetValueOrDefault(Node) > claim.Known)
            .SelectMany(p => p.Media.Keys().Select(k => (k, p))).ToLookup(e => e.k, e => e.p);
        var forked = Local.Where(l => l.Value.Media.Keys().SelectMany(k => returned[k]).Any(p => p.Media.Compatible(l.Value.Media)
            && p.Dominates(l.Value) && p.PlayedAt < l.Value.PlayedAt && (p.Chosen == null || p.At < l.Value.At) && (p.Value != l.Value.Value || p.ClearedCategory != l.Value.ClearedCategory))).ToArray();
        foreach (var (item, own) in forked) Local[item] = own with { Clock = new(own.Clock) { [own.Id] = 1 } };
        return forked.Length > 0;
    }
    // An event of another account becomes one of this account.
    private void Replace(Guid item, ProgressPoint old, ProgressPoint own)
    {
        Revision = own.Sequence;
        Local[item] = own with { Run = Run };
        Applied.Remove(item);
        if (Restarted.TryGetValue(item, out var known) && known == old.Id) Restarted[item] = own.Id;
        if (Files.TryGetValue(item, out var played) && played.Event == old.Id) Files[item] = played with { Event = own.Id };
        // A mark removed on a plain Jellyfin must not come back because its event has another ID now.
        foreach (var c in Jellyfin)
            foreach (var there in c.Delivered.Where(d => d.Value == old.Id).Select(d => d.Key).ToArray()) c.Delivered[there] = own.Id;
    }
    // Whether a decision is about an event that exists, as it was. An unproven one is known here only because of itself.
    // One that its own server offers exists too, although it was not known here yet.
    internal Func<ProgressPoint, bool> Chosen(ILookup<Guid, ProgressPoint>? offered = null)
    {
        var known = new Lazy<ILookup<Guid, ProgressPoint>>(() => Events().Where(p => !p.Unproven).ToLookup(p => p.Delivery.Id));
        return p => p.Chosen is { } c && known.Value[c.Id].Concat(offered?[c.Id].Where(e => e.Origin == c.Origin) ?? []).Any(e => e.Delivery.Origin == c.Origin && e.Delivery.Sequence == c.Sequence && e.Value == p.Value
            && e.ClearedCategory == p.ClearedCategory && e.Media.Compatible(p.Media));
    }
    internal IEnumerable<ProgressPoint> Events() => Local.Values.Concat(Applied.Values).Concat(Pending)
        .Concat(Conflicts.SelectMany(c => c.Options)).Concat(Covered.Values.SelectMany(p => p));
    internal ProgressPoint? Known(Guid item) => Applied.GetValueOrDefault(item) ?? Local.GetValueOrDefault(item);
    // After its identification is corrected, or its file replaced by another cut, the known event is about something else.
    internal ProgressPoint? Known(Guid item, MediaKey? media) =>
        Known(item) is { } point && (media == null || point.Media.Compatible(media)) ? point : null;

    private ProgressPoint[] Included(Guid item) => Covered.GetValueOrDefault(item) ?? [];

    // The final events of a title, the one that remains if they agree, and what that one covers. See Covered.
    internal (ProgressPoint[] Heads, ProgressPoint? Head, ProgressPoint[] Covered) Weigh(Guid item, MediaKey? media, IEnumerable<ProgressPoint> offered)
    {
        var current = Known(item, media);
        var before = current == null ? [] : Included(item);
        ProgressPoint[] all = [.. offered.Concat(before).Concat(current == null ? [] : [current]).DistinctBy(p => p.Id)];
        var heads = ProgressPoint.Heads(all, current, before).Where(h => before.All(b => b.Id != h.Id)).ToArray();
        if (heads.Length == 0 && current != null) heads = [current];
        if (ProgressPoint.Agreed(heads, current) is not { } head) return (heads, null, before);
        // A mark or a removal of another server that ends in the same state is not known here, and removing this one must ask.
        var same = all.Where(p => p.Id == head.Id || head.Dominates(p) || before.Contains(p)).Select(p => p.Playback).ToHashSet();
        return (heads, head, [.. ProgressPoint.Last([.. all.Where(p => p.Id != head.Id && p.Playback != null && !head.Dominates(p)
                && (p is { Value: > 0, ClearedCategory: 0 } || same.Contains(p.Playback)))])
            .OrderByDescending(p => p.At).ThenBy(p => p.Id).Take(MaxCovered)]);
    }

    internal void Cover(Guid item, ProgressPoint[] covered)
    {
        if (covered.Length == 0) Covered.Remove(item);
        else Covered[item] = covered;
    }

    // The session that this event came from had read the same state on its own. Its new origin says nothing about that
    // reading, and what another server plays may go on from it.
    private void Remember(Guid item, ProgressPoint old)
    {
        if (!old.Reread || Included(item).Any(p => p.Playback == old.Playback && p.Clock.GetValueOrDefault(old.Origin) >= old.Sequence)) return;
        Covered[item] = [.. Included(item), old with { Id = Guid.NewGuid(), Clock = new() { [old.Origin] = old.Sequence }, Adopted = null, Reread = false }];
    }

    // Whether an event includes another one, as far as this account knows.
    internal bool Includes(ProgressPoint later, ProgressPoint earlier) => later.Dominates(earlier) || Covered.Any(c =>
        Known(c.Key) is { } known && (known.Id == later.Id || later.Dominates(known)) && c.Value.Any(p => Replaced(p, earlier)));
    private static bool Replaced(ProgressPoint covered, ProgressPoint point) =>
        covered.Id == point.Id || (covered.Media.Compatible(point.Media) && covered.Dominates(point));

    // Without what the known events cover, which is not another opinion for a service or a plain Jellyfin.
    internal SyncFrame Settle(SyncFrame frame)
    {
        var covered = Covered.SelectMany(c => c.Value.Where(p => Known(c.Key) is { } known && p.Value != known.Value))
            .SelectMany(p => p.Media.Keys().Select(k => (k, p))).ToLookup(e => e.k, e => e.p);
        return covered.Count == 0 ? frame
            : frame with { Points = frame.Points.Where(p => !p.Media.Keys().SelectMany(k => covered[k]).Any(c => Replaced(c, p))).ToArray() };
    }

    // A server that does not answer takes its events with it. The options that it had in a conflict still count,
    // or the title would look decided until it returns.
    internal SyncFrame Recall(SyncFrame frame) => frame.Complete ? frame : frame with
    {
        Points = frame.Points.Concat(Conflicts.SelectMany(c => c.Options).Where(p => p.Origin != Node && !frame.Nodes.Contains(p.Origin)))
            .DistinctBy(p => p.Id).ToArray()
    };

    // After a change in the permissions or the links, only closes what no server may ask any more. One that does not
    // answer could not ask it again, and the title would look decided until it returns.
    internal void Reconsider(Func<ProgressPoint, bool> allowed) => Conflicts = Links.Count == 0 && Jellyfin.Count == 0 ? []
        : [.. Conflicts.Select(c => c with { Options = [.. c.Options.Where(p => p.Origin == Node || allowed(p))] })
            .Where(c => c.Options.Any(p => p.Origin != Node))];

    // Records a change made on this server, in this file of the title. Returns whether the account changed. See IsBehind.
    internal bool Observe(Guid item, MediaKey? media, LocalPlayback state, LocalChange change, Guid? file = null, Func<Guid, bool>? within = null)
    {
        // The state is from before the known event, so this edit changed something else, such as its rating. An import that
        // leaves the file empty, or starting it and stopping at once, says nothing about what was played in the other one.
        if ((change == LocalChange.Edit || (state.Value == 0 && change != LocalChange.Mark)) && IsBehind(item, media, state, file ?? item, within))
            return state.Value == 0 && Expected(item) != 0 && Clean(item);
        var settled = Imported.TryGetValue(item, out var last) || Baseline.TryGetValue(item, out last);
        var known = settled || Known(item) != null;
        // Nothing is known about a title played long ago, so this edit changed something else, such as its rating.
        if (change == LocalChange.Edit && (!known || (!settled && Known(item, media) == null)) && state.At < DateTimeOffset.UtcNow.AddDays(-1))
            change = LocalChange.Start;
        if (change is LocalChange.Start or LocalChange.Import)
        {
            if (!settled) last = Known(item)?.Value ?? 0;
            if (media == null || last == state.Value || (known && change == LocalChange.Start)) return false;
            // A title that appeared after linking can bring an old state. Keep it before this playback changes it.
            if (change == LocalChange.Start) Baseline[item] = state.Value;
            else Import(item, state.Value);
            if (Known(item) == null) Titles[item] = media;
            return true;
        }
        var empty = state.Value == 0;
        // The title was already empty. This edit changed something else, such as its rating.
        if (empty && change == LocalChange.Edit && IsRestarted(item)) return false;
        var changed = empty && Forget(item);
        if (empty && change == LocalChange.Playback) changed |= Restart(item);
        else changed |= Restarted.Remove(item) | Track(item, media, state, false, change != LocalChange.Playback, file);
        if (empty) changed |= Settle(Imported, item) | Settle(Baseline, item);
        return changed;
    }

    internal bool Track(Guid item, MediaKey? media, LocalPlayback state, bool seed, bool explicitEdit = false, Guid? file = null)
    {
        var previous = Known(item, media);
        var clear = explicitEdit && previous != null && previous.ClearedCategory == 0 && state.Value == 0;
        if (media == null || (!clear && !state.Played && (state.Position <= 0 || state.Position >= media.Duration)))
            return false;
        // UpdateUserData also fires on a rating-only edit. A state that came from an import or from before
        // the connection is not activity. Merging history does include it, but as history it never reaches external services.
        var settled = Imported.TryGetValue(item, out var value) || Baseline.TryGetValue(item, out value);
        if (!seed && settled && value == state.Value) return false;
        var changed = Clean(item);
        // Playing a watched title again keeps its mark, unless it had already lost it that way.
        var replay = previous?.Played == true && !state.Played && !clear && !(settled && value != -1);
        // The title had left the known state without this account, so coming back to it is new.
        if (replay || (previous?.Value == state.Value && (seed || !settled))) return changed;
        var point = ProgressPoint.New(Node, ++Revision, media, state.Position, state.Played,
            seed ? state.At ?? DateTimeOffset.UnixEpoch : DateTimeOffset.UtcNow, [.. previous == null ? Array.Empty<ProgressPoint>() : [previous, .. Included(item)],
                .. seed || explicitEdit ? [] : ProgressPoint.Passed(Conflicts.Where(c => c.Item == item), media, state.Value)], seed);
        if (clear) point = point with { ClearedCategory = previous!.Category };
        Local[item] = point with { Run = Run };
        Revision = point.Sequence;
        Applied.Remove(item);
        Covered.Remove(item);
        Hold(item, file ?? item);
        // What this does not settle stays open. The server that has the other option may not answer for a while.
        Conflicts = [.. Conflicts.Select(c => c.Item != item ? c : c with { Local = null, Watched = state.Played,
            Options = ProgressPoint.Heads([.. c.Options.Where(o => o.Media.Compatible(media)), Local[item]]) })
            .Where(c => c.Item != item || ProgressPoint.Agreed(c.Options) == null)];
        return true;
    }

    internal static readonly TimeSpan Memory = TimeSpan.FromDays(30);
    // A title that was already watched has been played to its end again. Before Observe, which forgets what an import left.
    internal bool Repeat(Guid item, MediaKey? media, LocalPlayback state, DateTimeOffset now)
    {
        if (media == null || state is not { Played: true, Position: 0 } || !Providers.Any(p => p.Provider != 1 && p.Mask != 0)) return false;
        var known = Known(item, media);
        if (Imported.TryGetValue(item, out var last) || Baseline.TryGetValue(item, out last) ? last != -1 : known?.Played != true) return false;
        // Closed in the credits and finished later is still the first time.
        if (known?.PlayedAt > now.AddDays(-1)) return false;
        foreach (var old in Replays.Where(r => r.Value.At < now - Memory).ToArray()) Replays.Remove(old.Key);
        Replays[item] = new(media, now);
        return true;
    }

    // What an import had left in the title is not there any more.
    private bool Clean(Guid item) => Imported.Remove(item) | Baseline.Remove(item);

    // The same for an import of this plugin, or for undoing one, which can leave this file behind the known event again.
    internal void Import(Guid item, MediaKey? media, LocalPlayback state, bool undone, Guid file, Func<Guid, bool>? within = null)
    {
        if (undone && IsBehind(item, media, state, file, within)) Clean(item);
        else Import(item, state.Value);
        if (media != null && Known(item) == null && Has(item)) Titles[item] = media;
    }

    // An import changes the title without being activity of this account.
    internal void Import(Guid item, long value)
    {
        var same = Known(item)?.Value == value;
        if (same) Restarted.Remove(item);
        // A restarted title is empty in Jellyfin, but its known progress is still shared.
        if (same || (value == 0 && IsRestarted(item))) Imported.Remove(item);
        else Imported[item] = value;
        Baseline.Remove(item);
    }

    // A paused link holds what is played until it resumes. Nothing is recorded before the first one opens, or with only
    // paused services, which never receive what was played before.
    internal bool Recording => Links.Count > 0 || Jellyfin.Any(c => (c.Rules.Send | c.Rules.Receive) != 0 || c.LastSync != null)
        || Providers.Any(p => p.Mask != 0) || Invites.Count > 0 || Drafts.Count > 0;

    internal bool Has(Guid item) => Known(item) != null || Imported.ContainsKey(item) || Baseline.ContainsKey(item);
    // The titles with something recorded, those with an event first and the last one before the others.
    internal (Guid Item, MediaKey Media)[] Identities() => [.. Local.Concat(Applied).Where(p => !Renamed.Contains(p.Value.Id))
        .OrderByDescending(p => p.Value.At).Select(p => (p.Key, p.Value.Media))
        .Concat(Titles.Where(t => Known(t.Key) == null && Has(t.Key)).Select(t => (t.Key, t.Value)))];

    // Every title that was ever here, as far as this account knows.
    internal IEnumerable<(Guid Item, MediaKey Media)> Titled() => Local.Concat(Applied).Where(p => !Renamed.Contains(p.Value.Id)).Select(p => (p.Key, p.Value.Media))
        .Concat(Titles.Where(t => Known(t.Key) == null).Select(t => (t.Key, t.Value)));

    internal Guid[] Recorded() => [.. Local.Keys.Concat(Applied.Keys).Concat(Imported.Keys).Concat(Baseline.Keys).Distinct()];

    // Brings the account up to date with these titles, read from Jellyfin after this copy of the account. What changed
    // while nothing was recorded is not activity. What has been recorded since that copy is newer than the titles.
    internal void Resume(SyncAccount seen, bool history, (Guid Item, MediaKey? Media, LocalPlayback State, Guid File)[] titles)
    {
        static (Guid?, Guid, long?, long?) Record(SyncAccount a, Guid item) => (a.Known(item)?.Id, a.Restarted.GetValueOrDefault(item),
            a.Imported.TryGetValue(item, out var i) ? i : null, a.Baseline.TryGetValue(item, out var b) ? b : null);
        var newer = titles.Select(t => t.Item).Concat(Baseline.Keys).Where(i => Record(this, i) != Record(seen, i)).ToHashSet();
        if (!history) foreach (var item in Baseline.Keys.Where(i => !newer.Contains(i)).ToArray()) Baseline.Remove(item);
        foreach (var (item, media, state, file) in titles.Where(t => !newer.Contains(t.Item)))
        {
            var held = Imported.TryGetValue(item, out var last);
            if ((!held || last != state.Value) && !(state.Value == 0 && Forget(item)) && (held || Known(item) != null)) Import(item, state.Value);
            if (state.Value != 0 && history) Track(item, media, state, true, file: file);
            else if (state.Value != 0) Baseline[item] = state.Value;
            if (media != null && Known(item) == null && Has(item)) Titles[item] = media;
        }
    }

    // The title now holds an event from another server.
    internal void Accept(Guid item, ProgressPoint point, ProgressPoint[]? covered = null)
    {
        Applied[item] = point;
        Cover(item, covered ?? []);
        Files.Remove(item);
        Local.Remove(item);
        Imported.Remove(item);
        Baseline.Remove(item);
    }

    private static bool Settle(Dictionary<Guid, long> states, Guid item)
    {
        if (states.GetValueOrDefault(item) == 0) return false;
        states[item] = 0;
        return true;
    }

    // An empty title without known events has left behind its state from before the link or from an import.
    internal bool Forget(Guid item) => !Applied.ContainsKey(item) && !Local.ContainsKey(item)
        && Clean(item);
    // Playback stopped at the start empties a title without clearing its known progress. With a file, only if the title had that
    // progress in it.
    internal bool Restart(Guid item, Guid? file = null)
    {
        if (Known(item) is not { } known || IsRestarted(item) || (file != null && (file != Holder(item) || Expected(item) != known.Value))) return false;
        Restarted[item] = known.Id;
        return true;
    }
    // A file was emptied, and the title shows what another one has. If that is the mark that was known, the other file has it now.
    // Anything else is from before, so the title was started again.
    internal bool Leave(Guid item, Guid file, bool played, Guid other)
    {
        if (!played || Known(item) is not { Played: true }) return Restart(item, file);
        if (file != Holder(item)) return false;
        Hold(item, other);
        return true;
    }
    // A point received or created later ends it.
    internal bool IsRestarted(Guid item) => Restarted.TryGetValue(item, out var known)
        && Known(item)?.Id == known;
    // What the title shows, which is in this file, is from before the known event, or from before the user chose it. That is so
    // when another file still has older progress, and when nothing is left in any of them because the one that was played is gone.
    // See HasLost.
    internal bool IsBehind(Guid item, MediaKey? media, LocalPlayback state, Guid file, Func<Guid, bool>? within = null) => Known(item, media) is { } known
        && (state.Value == 0 ? HasLost(item, within) : !state.Played && !(state.At >= (known.At > known.PlayedAt ? known.At : known.PlayedAt)) && Holder(item) != file);
    // The file that had the known event is not one of the title any more. While it is, which "within" says, somebody emptied it.
    internal bool HasLost(Guid item, Func<Guid, bool>? within = null) => Holder(item) is var holder && holder != item && within?.Invoke(holder) != true;
    // The file that had the state of the known event.
    private Guid Holder(Guid item) => Files.TryGetValue(item, out var played) && played.Event == Known(item)?.Id ? played.File : item;
    private void Hold(Guid item, Guid file)
    {
        if (file == item) Files.Remove(item);
        else if (Known(item) is { } known) Files[item] = new(known.Id, file);
    }
    // The state that Jellyfin had when this account last saw the title.
    internal long Expected(Guid item) => IsRestarted(item) ? 0
        : Imported.TryGetValue(item, out var value) || Baseline.TryGetValue(item, out value) ? value : Known(item)?.Value ?? 0;

    // The title goes on from the known event. Without one, and without the state that this account expects, it is as good as
    // new. One with a record of its own only takes a later event, when it shows the state of that event.
    internal bool Movable(Guid from, Guid to, long shown) => Has(from) && (!Has(to) ? shown != 0 || Expected(from) == 0 || Known(from) != null
        : Known(from) is { } later && shown == Expected(from) && Known(to)?.Id != later.Id
            && (Known(to) is not { } earlier || later.Dominates(earlier)) && !Conflicts.Any(c => c.Item == to));

    // Jellyfin gives a title another ID when its file is replaced by one with another name. "file" is the one with the state
    // that the title shows now. A title that was started again still is while the file that was emptied is one of its files, which
    // "within" says, whatever another one shows.
    internal bool Move(Guid from, Guid to, long shown, Guid file, Func<Guid, bool>? within = null)
    {
        if (!Movable(from, to, shown)) return false;
        var holder = Holder(from);
        var again = IsRestarted(from) && holder != file && within?.Invoke(holder) == true;
        var kept = again || shown == Expected(from);
        if (kept && !again) holder = file;
        void Rekey<T>(Dictionary<Guid, T> values)
        {
            values.Remove(to);
            if (values.Remove(from, out var value)) values[to] = value;
        }
        Rekey(Local);
        Rekey(Applied);
        Rekey(Baseline);
        Rekey(Imported);
        Rekey(Restarted);
        Files.Remove(from);
        Rekey(Titles);
        Rekey(Covered);
        Conflicts = [.. Conflicts.Where(c => c.Item != to).Select(c => c.Item == from ? c with { Item = to } : c)];
        Hold(to, holder);
        // What an import left there, or what it had before the link, is over when the title does not show it any more.
        if (Known(to) != null)
            foreach (var states in new[] { Imported, Baseline })
                if (states.TryGetValue(to, out var state) && state != shown) states.Remove(to);
        if (kept) return true;
        // This file has a state of its own. What others played is written there again. See SyncLibrary.Inspect.
        if (Known(to) != null) Restarted.Remove(to);
        else if (Baseline.ContainsKey(to)) Baseline[to] = shown;
        else Imported[to] = shown;
        return true;
    }

    internal Guid[] Excluded() => Links.Select(l => l.Rules).Concat(Invites.Select(i => i.Rules)).Concat(Jellyfin.Select(c => c.Rules))
        .Concat(Drafts.SelectMany(d => new[] { d.Rules, d.Prepared?.Rules })).SelectMany(r => r?.Exclude ?? [])
        .Concat(Providers.SelectMany(p => p.Exclude)).Distinct().ToArray();

    // Updates the excluded libraries that have another ID now. Nothing else about the rules changes.
    internal bool Exclude(Func<Guid[], Guid[]> follow)
    {
        LinkRules? Rules(LinkRules? rules) => rules?.Exclude is { Length: > 0 } ids ? rules with { Exclude = follow(ids) } : rules;
        SyncLink Link(SyncLink link) => link with { Rules = Rules(link.Rules) };
        Links = [.. Links.Select(Link)];
        Invites = [.. Invites.Select(i => i with { Rules = Rules(i.Rules) })];
        Drafts = [.. Drafts.Select(d => d with { Rules = Rules(d.Rules), Prepared = d.Prepared is { } link ? Link(link) : null })];
        foreach (var c in Jellyfin) c.Rules = Rules(c.Rules)!;
        foreach (var p in Providers) p.Exclude = follow(p.Exclude);
        return true;
    }

    // After the last Jellyfin connection closes, remote state becomes a plain local baseline.
    internal void ForgetRemote()
    {
        if (Links.Count != 0 || Jellyfin.Count != 0) return;
        foreach (var (item, point) in Applied) (Baseline[item], Titles[item]) = (IsRestarted(item) ? 0 : point.Value, point.Media);
        Applied.Clear();
        Covered.Clear();
        LastSync = null;
    }

    // Only one of the connections to the same account of a plain Jellyfin is in use. When another one takes its place, what
    // was read there through the first becomes the start of what the second reads. Otherwise they would look independent.
    // The event keeps its clock, so that what it had replaced and what already continues it stay in order. It takes the place
    // of the last event of the second session, or the one before if that session has read the title again since.
    internal bool Inherit(Dictionary<Guid, string> open, SyncFrame frame)
    {
        var offered = frame.Points.Where(p => open.ContainsKey(p.Origin)).SelectMany(p => p.Media.Keys().Select(k => ((p.Origin, k), p)))
            .ToLookup(e => e.Item1, e => e.p);
        var known = Plain.Concat(open).DistinctBy(p => p.Key).ToDictionary();
        var changed = false;
        ProgressPoint Heir(ProgressPoint p)
        {
            if (open.ContainsKey(p.Origin) || !known.TryGetValue(p.Origin, out var there)
                || open.Where(o => o.Value == there).Select(o => o.Key).Order().ToArray() is not [var heir, ..]) return p;
            var session = Jellyfin.Find(c => c.Node == heir);
            if (session != null) session.Revision = Math.Max(session.Revision, 1);
            // On another server, wait until it has read that Jellyfin.
            if ((session?.Revision ?? frame.Revisions?.GetValueOrDefault(heir)) is not (> 0 and var last)) return p;
            changed = true;
            var readings = p.Media.Keys().SelectMany(k => offered[(heir, k)]).Where(q => q.Media.Compatible(p.Media)).ToArray();
            if (readings.FirstOrDefault(q => q.Id == p.Id) is { } same)
                return p with { Origin = heir, Sequence = same.Sequence, Clock = same.Clock, Adopted = same.Adopted, Reread = same.Reread };
            var clock = p.Original;
            var before = clock.GetValueOrDefault(heir);
            var later = readings.Where(q => q.At >= p.At).MaxBy(q => q.Sequence);
            // With the same state there, what goes on from either of them continues both.
            var reread = later != null && later.Sequence >= before && later.Value == p.Value && later.ClearedCategory == p.ClearedCategory;
            if (later != null) last = reread ? later.Sequence : later.Sequence - 1;
            clock[heir] = Math.Max(Math.Max(last, before), 1);
            return p with { Origin = heir, Sequence = clock[heir], Clock = clock, Adopted = before, Reread = reread };
        }
        var before = Applied.ToArray();
        foreach (var (item, p) in before) Applied[item] = Heir(p);
        // Every copy has to say the same, or what comes later would only follow one of them. A question that is open stays so.
        foreach (var c in Jellyfin)
            foreach (var (item, state) in c.Seen.ToArray())
                if (state.Point is { } p) c.Seen[item] = state with { Point = Heir(p) };
        Pending = [.. Pending.Select(Heir)];
        Conflicts = [.. Conflicts.Select(c => c with { Options = [.. c.Options.Select(Heir)] })];
        foreach (var (item, points) in Covered.ToArray()) Covered[item] = [.. points.Select(Heir)];
        foreach (var (item, p) in before.Where(p => Applied[p.Key].Origin != p.Value.Origin)) Remember(item, p);
        var origins = Events().Concat(Jellyfin.SelectMany(c => c.Seen.Values).Select(s => s.Point).OfType<ProgressPoint>())
            .Select(p => p.Origin).ToHashSet();
        var kept = known.Where(k => open.ContainsKey(k.Key) || origins.Contains(k.Key)).ToDictionary();
        if (kept.Count == Plain.Count && kept.Keys.All(Plain.ContainsKey)) return changed;
        Plain = kept;
        return true;
    }

    // What came from an account that no link reaches any more would never get to a new connection that merges history.
    // It becomes history of this server, which follows the event it replaces and is not a new view for the services.
    // What its origin did not allow to forward stays here.
    internal bool Adopt(IEnumerable<Guid> reachable)
    {
        var present = reachable.Concat(Jellyfin.Select(c => c.Node)).Append(Node).ToHashSet();
        var retired = Applied.Where(p => p.Value is { MayForward: true, ClearedCategory: 0 } && !present.Contains(p.Value.Origin)
            && !Imported.ContainsKey(p.Key) && !Baseline.ContainsKey(p.Key) && !Conflicts.Any(c => c.Item == p.Key)).ToArray();
        foreach (var (item, old) in retired)
        {
            var own = ProgressPoint.New(Node, ++Revision, old.Media, old.Position, old.Played, old.PlayedAt, [old with { Clock = old.Original }], true) with { Adopted = old.Clock.GetValueOrDefault(Node) };
            Replace(item, old, own);
            Remember(item, old);
        }
        return retired.Length > 0;
    }
    public long PolicyRevision { get; set; }
    public List<CompatAccount> Jellyfin { get; set; } = [];
    // The Quick Connect sessions seen here or on other servers, as in SyncFrame.
    public Dictionary<Guid, string> Plain { get; set; } = [];
    public List<ProviderAccount> Providers { get; set; } = [];
    public Dictionary<int, DeliveryLog> PastDeliveries { get; set; } = [];
    public List<SyncLink> Links { get; set; } = [];
    public List<SyncInvite> Invites { get; set; } = [];
    public List<SyncDraft> Drafts { get; set; } = [];
    public Dictionary<Guid, ProgressPoint> Local { get; set; } = [];
    public Dictionary<Guid, long> Baseline { get; set; } = [];
    public Dictionary<Guid, long> Imported { get; set; } = [];
    // What the titles of those two are, since they have no event that says it.
    public Dictionary<Guid, MediaKey> Titles { get; set; } = [];
    public Dictionary<Guid, ProgressPoint> Applied { get; set; } = [];
    // What the known event of a title includes although its clock does not say so, because it goes on from a copy of it.
    public Dictionary<Guid, ProgressPoint[]> Covered { get; set; } = [];
    // One for each server that had the same position, with room for accounts that were linked again.
    internal const int MaxCovered = 32;
    // The links that have not been told what this account knew when the server started, which is its counter at that moment
    // and the last one of each run since. See Begin.
    public Dictionary<Guid, long> Untold { get; set; } = [];
    public Dictionary<int, long> Runs { get; set; } = [];
    // The accounts that have answered since then, while there are links that have not.
    public HashSet<Guid> Told { get; set; } = [];
    // Own events whose title had another identification the last time that it was here. Once its file is deleted, nobody could tell.
    public HashSet<Guid> Renamed { get; set; } = [];
    // Titles that playback stopped at the start left empty, with the point known at that moment.
    public Dictionary<Guid, Guid> Restarted { get; set; } = [];
    // Titles whose known event was in another file than the one that stands for them.
    public Dictionary<Guid, PlayedFile> Files { get; set; } = [];
    public List<SyncConflict> Conflicts { get; set; } = [];
    // What has been watched again here. For the other servers and for Trakt it is no activity, since the title stays the same,
    // but a second viewing counts in AniList and MyAnimeList. See ProviderHub.Repeats.
    public Dictionary<Guid, Replay> Replays { get; set; } = [];
    // The entries of those two that the user has corrected.
    public List<AnimeFix> Fixes { get; set; } = [];
    public ProgressPoint[] Pending { get; set; } = [];
    public DateTimeOffset? LastSync { get; set; }
    public string[] Offline { get; set; } = [];
}

// "Plain" names the open Quick Connect sessions, each with a digest of its account, and "Holders" the
// account that uses each one. See CompatHub.Yield.
internal sealed record SyncFrame(Guid[] Nodes, ProgressPoint[] Points, string[] Offline, Dictionary<Guid, long>? Revisions = null,
    Dictionary<Guid, string>? Plain = null, Dictionary<Guid, Guid>? Holders = null, bool Partial = false)
{
    internal const int Limit = 30000;
    // Up to eight accounts, each with sixteen peers and sixteen Jellyfin servers without the plugin.
    internal const int MaxNodes = 256;
    // Behind one link there are seven accounts at most, each with its own sessions. More than that would not fit in the
    // answer of this server, and the next one would blame it.
    internal const int MaxBehind = 7 * 17;
    // A library can hold a title more than once, but not many times.
    internal const int MaxCopies = 16;
    // Different titles can have a wrong identifier in common, such as the one of their series. The whole message counts here.
    internal const int MaxShared = 2000;
    // The other server answers, but its history does not fit in one message. Retrying does not help, so say why.
    internal static string TooLarge(string server) => $"{server} (más de {Limit / 1000}.000 eventos)";
    internal static string Rejected(string server) => $"{server} (envía cambios que no son válidos)";
    internal static string Behind(string server) => $"{server} (le falta por responder otro servidor)";

    // "Partial" says that a server does not answer, without its name. See LinkRules.Limit.
    [System.Text.Json.Serialization.JsonIgnore] public bool Complete => Offline.Length == 0 && !Partial;

    internal static bool Shaped(SyncFrame? frame, int nodes = MaxNodes) => frame is { Nodes: { } all, Points.Length: <= Limit, Offline: { Length: <= MaxNodes } names }
        && all.Length <= nodes && names.All(n => n is { Length: <= 256 }) && (frame.Revisions != null || frame.Points.Length == 0)
        && (frame.Revisions == null || (frame.Revisions.Count <= nodes && frame.Revisions.All(r =>
            r.Key != Guid.Empty && all.Contains(r.Key) && r.Value is >= 0 and <= ProgressPoint.MaxRevision)))
        && (frame.Plain == null || (frame.Plain.Count <= MaxNodes && frame.Plain.Values.All(v => v is { Length: 64 })))
        && (frame.Holders == null || frame.Holders.Count <= MaxNodes);

    private bool Declared(ProgressPoint? p) => p != null && p.Valid() && p.Sequence <= Revisions?.GetValueOrDefault(p.Origin);
    internal static bool Valid(SyncFrame? frame) => frame == null || (Shaped(frame) && frame.Points.All(frame.Declared)
        && Few(frame.Points).Count() == frame.Points.Length);
    // Without the oldest events of a title that repeats too much, which would only cost time. A title is recognized by the
    // identifier that it shares with fewer events. See also Latest, for those that are the same title on this server.
    private static IEnumerable<ProgressPoint> Few(IEnumerable<ProgressPoint> points)
    {
        var copies = new Dictionary<(Guid, string), int>();
        var shared = new Dictionary<string, int>();
        foreach (var p in points.OrderByDescending(p => p.Sequence))
        {
            var keys = p.Media.Keys().ToArray();
            if (keys.Select(k => copies[(p.Origin, k)] = copies.GetValueOrDefault((p.Origin, k)) + 1).ToArray().Min() <= MaxCopies
                & keys.Select(k => shared[k] = shared.GetValueOrDefault(k) + 1).ToArray().Max() <= MaxShared) yield return p;
        }
    }
    // The events of one title here. An account cannot have many, and the last ones are those that count.
    internal static List<ProgressPoint> Latest(List<ProgressPoint> title) => title.Count <= MaxCopies ? title
        : [.. title.GroupBy(p => p.Origin).SelectMany(g => g.OrderByDescending(p => p.Sequence).Take(MaxCopies))];

    // What a linked server answers, without what it cannot say or know. An event that is not valid does not stop the others,
    // but then the answer is not complete. "counters" are those of this account, of its sessions and of its direct neighbors.
    // "offered" are the events that each of those neighbors says that it has, by their ID.
    internal (SyncFrame Frame, bool Rejected) Trusted(SyncAccount account, Guid from, IReadOnlyDictionary<Guid, long> counters, ILookup<Guid, ProgressPoint>? offered = null)
    {
        // It never asks this server or its other neighbors, so it has nothing from them. See SyncWalk.
        var others = counters.Keys.Where(n => n != from).ToHashSet();
        var revisions = (Revisions ?? []).Where(r => !others.Contains(r.Key)).ToDictionary();
        // A counter far above the one that its account has would block that title for ever. After a restored backup the
        // difference is small. See ProgressPoint.Advance.
        bool Known(Guid node, long counter) => !(revisions.TryGetValue(node, out var last) || counters.TryGetValue(node, out last)) || counter - last <= ProgressPoint.MaxGap;
        // The user of another server can choose an event of this account. It has to be one that existed.
        var chosen = account.Chosen(offered);
        var formed = this with { Points = [.. Few(Points.Where(Declared))] };
        var allowed = formed.Points.Where(p => !others.Contains(p.Origin) && p.Clock.All(k => Known(k.Key, k.Value))).Select(p => p.Id).ToHashSet();
        // As a decision of the other server, it can neither pass for activity of this account nor reach its services. About
        // another neighbor it can be true, if this server was off, but it does not go to that one as something of its own.
        ProgressPoint Proven(ProgressPoint p) => p.DecisionOrigin is not { } by || (by != account.Node && !others.Contains(by)) || chosen(p) ? p with { Unproven = false }
            : by != account.Node ? p with { Unproven = true } : p with { DecisionOrigin = p.Origin, Chosen = null, At = p.PlayedAt, Unproven = false };
        return (this with
        {
            Points = [.. formed.Only(p => allowed.Contains(p.Id)).Points.Select(Proven)],
            Nodes = [.. Nodes.Where(n => !others.Contains(n))],
            Revisions = revisions,
            Plain = Plain?.Where(p => !others.Contains(p.Key)).ToDictionary() is { Count: > 0 } plain ? plain : null,
            Holders = Holders?.Where(h => !others.Contains(h.Key)).ToDictionary() is { Count: > 0 } holders ? holders : null
        }, allowed.Count < Points.Length);
    }

    // Keeps the events that pass. One that does not may have replaced an older one, which is no longer true and stays behind
    // too. Otherwise a title that was unmarked here would be marked elsewhere.
    internal SyncFrame Only(Func<ProgressPoint, bool> passes)
    {
        var rejected = Points.Where(p => !passes(p)).SelectMany(p => p.Media.Keys().Select(k => (k, p))).ToLookup(e => e.k, e => e.p);
        return this with { Points = Points.Where(p => passes(p) && !p.Media.Keys().SelectMany(k => rejected[k])
            .Any(q => q.Media.Compatible(p.Media) && q.Dominates(p))).ToArray() };
    }

    internal SyncFrame Filter(SyncLink edge)
    {
        var approved = edge.Reviewed.ToHashSet();
        return Only(p => approved.Contains(p.Id)
            || (p.ClearedCategory == 0 && edge.MergeNodes != null && !edge.MergeNodes.Contains(p.Origin))
            // The counter of an inherited event says nothing about when it was played.
            || (!p.Historical && (p.Adopted == null && edge.Floors != null && edge.Floors.TryGetValue(p.Origin, out var floor)
                ? p.Sequence > floor : p.AllowedAfter(edge.Start)))
            // A decision about merged history is itself historical, but the other side is waiting for it.
            || (edge.MergeNodes != null && p.DecisionOrigin != null && p.ClearedCategory == 0
                && p.Sequence > (edge.Floors?.GetValueOrDefault(p.Origin) ?? 0)));
    }
    // What a direct neighbor shares only arrives from it, whatever the other routes allow.
    internal SyncFrame Beyond(IEnumerable<Guid> neighbors)
    {
        var direct = neighbors.ToHashSet();
        return this with { Points = Points.Where(p => !direct.Contains(p.Origin)).ToArray() };
    }

    internal static SyncFrame Join(IEnumerable<SyncFrame> frames)
    {
        var pieces = frames.ToArray();
        return new(pieces.SelectMany(f => f.Nodes).Distinct().Order().ToArray(),
            pieces.SelectMany(f => f.Points).GroupBy(p => p.Id).Select(g => g.Aggregate((x, y) => x with
            {
                MayForward = x.MayForward || y.MayForward, Services = x.Services | y.Services, Handled = x.Handled | y.Handled, Confirmed = x.Confirmed | y.Confirmed
            })).OrderBy(p => p.Id).ToArray(),
            pieces.SelectMany(f => f.Offline).Distinct().Order().ToArray(),
            pieces.SelectMany(f => f.Revisions ?? []).GroupBy(k => k.Key).ToDictionary(g => g.Key, g => g.Max(p => p.Value)),
            pieces.SelectMany(f => f.Plain ?? []).DistinctBy(k => k.Key).OrderBy(k => k.Key).ToDictionary() is { Count: > 0 } plain ? plain : null,
            pieces.SelectMany(f => f.Holders ?? []).DistinctBy(k => k.Key).OrderBy(k => k.Key).ToDictionary() is { Count: > 0 } holders ? holders : null,
            pieces.Any(f => f.Partial));
    }
    internal string Stamp() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        string.Join(',', Nodes.Order()) + "/" + string.Join(',', Points.Select(p => p.Id).Order()))));
}

internal sealed record SyncPreview(string Server, int Changes, int Missing, int Conflicts, int Ambiguous, string Digest = "",
    Guid Node = default, string[]? Titles = null)
{
    // A few names, to notice that it is another person. Each series once.
    internal static string[] Some(IEnumerable<string?> names) => [.. names.OfType<string>().Select(n => new string([.. n.Where(c => !char.IsControl(c)).Take(100)]).Trim()).Where(n => n.Length > 0).Distinct().Take(5)];
    // An account gives one row for each route that reaches it. The last one counts what all of them bring.
    internal static SyncPreview[] Merge(IEnumerable<SyncPreview> rows) => rows.GroupBy(r => (r.Server, r.Node))
        .Select(g => g.Last()).ToArray();
    internal static string Stamp(IEnumerable<SyncPreview> counts) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(counts.Select(c => c with { Titles = null }).OrderBy(c => c.Server).ThenBy(c => c.Digest).ThenBy(c => c.Node).ToArray())));
}
internal sealed record SyncOffer(Guid Node, SyncFrame Frame, string Mode, DateTimeOffset Expires, int Wanted = 15);
internal sealed record SyncWire(Guid Link, string Token, Guid Node, Guid[]? Visited = null, string? Code = null,
    string? Stamp = null, DateTimeOffset? Start = null, SyncFrame? Incoming = null, bool MetadataOnly = false,
    int Wanted = 15, int Services = 0, int BudgetMs = SyncWalk.Budget, string? Claimant = null, bool Clears = false,
    AvailabilityQuery? Lookup = null, bool Forwarded = false, string? Known = null,
    Guid[]? Sessions = null, Guid? Walk = null,
    Dictionary<Guid, SyncClaim>? Claims = null, string? Match = null, bool Names = false);
internal sealed record SyncReply(SyncFrame? Frame = null, SyncOffer? Offer = null, SyncPreview[]? Counts = null,
    string? Error = null, int? Wanted = null, Guid[]? Seen = null, DateTimeOffset? Expires = null, bool Clears = false,
    bool Availability = false, AvailableSite[]? Sites = null, string? Digest = null,
    Dictionary<Guid, long>? Counters = null, Guid[]? Near = null, Dictionary<Guid, SyncClaim>? Claims = null,
    SyncProposed[]? Proposed = null);
// The events of its own that an account knows, so that the others can tell if it has lost some: up to a counter, and those of
// each run of its server since then.
internal sealed record SyncClaim(long Known, Dictionary<int, long> Runs)
{
    // The claims of eight accounts, with all their runs, have to fit in one small message. See SyncController.Bridge.
    internal const int MaxRuns = 32;
    internal bool Knows(ProgressPoint point) => point.Sequence <= Known || (Runs.TryGetValue(point.Run, out var last) && point.Sequence <= last);
    internal static bool Valid(Dictionary<Guid, SyncClaim>? claims) => claims == null
        || (claims.Count <= 8 && claims.Values.All(c => c is { Known: >= 0, Runs.Count: <= MaxRuns }));
}
