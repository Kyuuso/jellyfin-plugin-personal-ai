using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed record CompatState(long Value, ProgressPoint? Point, bool Gone = false);
internal sealed class CompatAccount
{
    public Guid Node { get; set; } = Guid.NewGuid();
    public string Server { get; set; } = "";
    public string Url { get; set; } = "";
    public Guid User { get; set; }
    public string Name { get; set; } = "";
    public string Encrypted { get; set; } = "";
    public string Mode { get; set; } = "Future";
    public LinkRules Rules { get; set; } = new(0, 0, false, false);
    public DateTimeOffset Since { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastSync { get; set; }
    public DateTimeOffset Next { get; set; }
    public long Revision { get; set; }
    public Dictionary<Guid, CompatState> Seen { get; set; } = [];
    public HashSet<Guid> Empty { get; set; } = [];
    public Dictionary<Guid, ProgressPoint> InFlight { get; set; } = [];
    public Dictionary<Guid, Guid> Delivered { get; set; } = [];
    public int Sent { get; set; }
    public int Conflicts { get; set; }
    public string? Error { get; set; }
    // Another linked server already uses this account of that Jellyfin. This connection waits until it stops.
    public bool Elsewhere { get; set; }
    // The account that uses it there.
    public Guid? Holder { get; set; }
    // It has just stopped, so what it wrote there is not new activity.
    public bool Rejoined { get; set; }
    // The last poll saw another connection in use too.
    public bool Together { get; set; }

    internal void Observe(IEnumerable<CompatItem> items, bool initial, IReadOnlyCollection<SyncConflict>? conflicts = null,
        Func<CompatItem, ProgressPoint[]>? shared = null)
    {
        var next = new Dictionary<Guid, CompatState>();
        var empty = new HashSet<Guid>();
        items = items.ToArray();
        // A title whose file was replaced by one with another name has another ID there. If that server has not kept
        // its state, the title is as good as new.
        var present = items.Select(i => i.Id).ToHashSet();
        var replaced = Seen.Where(s => s.Value.Point != null && !present.Contains(s.Key)).ToList();
        foreach (var item in items.Where(i => !Seen.ContainsKey(i.Id) && !Empty.Contains(i.Id)))
            if (replaced.FindIndex(s => (item.Value != 0 || s.Value.Value == 0) && item.Media.Compatible(s.Value.Point!.Media)) is >= 0 and var at)
            {
                var (from, state) = replaced[at];
                Seen.Remove(from);
                Seen[item.Id] = state;
                if (Delivered.Remove(from, out var delivered)) Delivered[item.Id] = delivered;
                replaced.RemoveAt(at);
            }
        foreach (var item in items)
        {
            if (InFlight.TryGetValue(item.Id, out var intent) && item.Media.Compatible(intent.Media) && item.Same(intent))
            {
                next[item.Id] = new(item.Value, intent);
                Delivered[item.Id] = intent.Id;
                Sent++;
                continue;
            }
            if (item.Value == 0) empty.Add(item.Id);
            var old = Seen.GetValueOrDefault(item.Id);
            if (old?.Point is { } existing && !item.Media.Compatible(existing.Media)) old = null;
            // This connection takes the place of another one. What others know goes before its own old event, which they may
            // have left behind while it waited.
            var known = item.Value == 0 || shared == null ? [] : shared(item);
            if (known.FirstOrDefault(p => p.ClearedCategory == 0 && item.Same(p)) is { } same)
            {
                next[item.Id] = new(item.Value, same);
                Delivered[item.Id] = same.Id;
                continue;
            }
            // A mark set by hand there keeps the date of the progress that it ends.
            bool Marked(ProgressPoint p) => item.Played && p.Value > 0 && p.PlayedAt == item.At && item.At > DateTimeOffset.UnixEpoch;
            // The other connection had not replaced it yet. That is no activity, and any known event may follow it. Progress
            // that goes further than the later event is not old, whatever its date. The user has to be asked. So is a mark, unless
            // this connection had already read it or it was removed since. Removing only the progress says nothing about a mark.
            if (known.FirstOrDefault(p => p.PlayedAt >= item.At && !Marked(p)
                && (item.Played ? old?.Value == -1 || p.ClearedCategory is 1 or 4 : p.Value <= 0 || p.Position > item.Position)) is { } passed)
            {
                next[item.Id] = new(item.Value, passed with { Id = Guid.NewGuid(), Origin = Guid.Empty, Position = item.Position,
                    Played = item.Played, ClearedCategory = 0, Clock = [] });
                continue;
            }
            // It is being watched again there, as below.
            if (!item.Played && known.FirstOrDefault(p => p.Played) is { } seen && item.At > DateTimeOffset.UnixEpoch)
            {
                next[item.Id] = new(-1, seen);
                continue;
            }
            // Up to 10.11, Jellyfin removes the watched mark when a title is played again. That is not new activity.
            // Removing the mark by hand also removes the date.
            if (old?.Value == item.Value || (old?.Value == -1 && item.At > DateTimeOffset.UnixEpoch))
            {
                next[item.Id] = old with { Gone = false };
                continue;
            }
            if (item.Value == 0)
            {
                // Its next progress follows the known event.
                if (old?.Point != null) next[item.Id] = new(0, old.Point);
                continue;
            }
            var discovered = old == null ? !Empty.Contains(item.Id) : old.Gone;
            var now = DateTimeOffset.UtcNow;
            var dated = item.At > DateTimeOffset.UnixEpoch && item.At <= now;
            // A mark set by hand keeps the old date of the title. Only a date after the last reading belongs to this change.
            var historical = initial || (discovered && (!dated || item.At <= Since));
            // History without a date stays without one, as in SyncAccount.Track.
            var played = dated && (discovered || item.At > LastSync) ? item.At : historical ? DateTimeOffset.UnixEpoch : now;
            var baseline = Mode == "Future" && historical;
            var value = baseline ? null :
                ProgressPoint.New(Node, ++Revision, item.Media, item.Position, item.Played,
                    played,
                    [.. old?.Point is { } prior ? [prior] : Array.Empty<ProgressPoint>(),
                        // Played there after the other connection closed.
                        .. known.Where(p => Marked(p) || (p.PlayedAt < item.At && (item.Played || item.Position > p.Position))),
                        // A mark set by hand keeps its old date. Only playback settles what other servers ask.
                        .. historical || item.At <= LastSync ? [] : ProgressPoint.Passed(conflicts ?? [], item.Media, item.Value)], historical);
            if (value != null) Revision = value.Sequence;
            next[item.Id] = new(item.Value, value);
        }
        // A library may be unavailable for a while. Its titles are not exported, but what was known about them stays.
        foreach (var (id, state) in Seen)
            if (!empty.Contains(id)) next.TryAdd(id, state with { Gone = true });
        InFlight.Clear();
        Empty = empty;
        Seen = next;
    }

    // The title already has the state of this event there. What is played there next follows it, and not the older one that had
    // the same state.
    internal void Agree(Guid item, ProgressPoint point, SyncAccount a)
    {
        Delivered[item] = point.Id;
        if (Seen.GetValueOrDefault(item) is { Point: { } before } seen && seen.Value == point.Value && a.Includes(point, before)) Seen[item] = seen with { Point = point };
    }

    internal void Read(IEnumerable<CompatItem> items, SyncAccount a)
    {
        // One that had to wait has been connected all along, so what was played there meanwhile is not history.
        var first = LastSync == null && !Rejoined;
        var shared = CompatHub.Shared(a);
        // Without a change of turn, only what is already the same there. Anything else is for the user to decide. After the
        // first reading it also needs the same date, as when another connection wrote it while this one was paused.
        Observe(items, first, a.Conflicts, Rejoined ? shared : item => !first && Seen.GetValueOrDefault(item.Id)?.Value == item.Value ? []
            : [.. shared(item).Where(p => p.MayForward && item.Same(p) && (first || (p.PlayedAt == item.At && item.At > DateTimeOffset.UnixEpoch)))]);
        Rejoined = false;
        LastSync = DateTimeOffset.UtcNow;
    }

    internal IEnumerable<ProgressPoint> Points() => Seen.Values.Where(v => v.Value != 0 && !v.Gone).Select(v => v.Point).OfType<ProgressPoint>()
        .Where(p => p.Origin == Node && (p.Category & Rules.Receive) != 0)
        .Select(p => p with { MayForward = p.MayForward && Rules.Forward,
            Services = p.Services & Rules.Services, Handled = p.Handled & Rules.Services, Confirmed = p.Confirmed & Rules.Services });
}

internal sealed class CompatHub(SyncStore store) : IDisposable
{
    private sealed record Ticket(string Url, string Secret, Guid Device, DateTimeOffset Expires, string Mode, string Code);
    private readonly ConcurrentDictionary<(Guid, string), Ticket> _pending = new();
    internal HttpClient Http { get; init; } = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 8 * 1024 * 1024 };
    internal ProviderVault? Vault { get; init; } = ProviderHub.Vault();
    // The timeout of one request does not limit a library of hundreds of pages, nor a hundred writes.
    internal TimeSpan Limit { get; init; } = TimeSpan.FromMinutes(2);
    // One per account, so that a slow server does not hold the others. Signing in has its own.
    private readonly ConcurrentDictionary<(Guid Owner, bool Joining), SemaphoreSlim> _locks = new();
    // Titles that a server did not accept, with the order of their last attempt. They go last on the next poll and take
    // turns, so that they cannot hold back the others.
    private readonly ConcurrentDictionary<(Guid Node, Guid Item), long> _refused = new();
    private long _attempts;
    private SemaphoreSlim Gate(Guid owner, bool joining = false) => _locks.GetOrAdd((owner, joining), _ => new(1, 1));
    public void Dispose()
    {
        Http.Dispose();
        foreach (var gate in _locks.Values) gate.Dispose();
    }

    private CompatServer? Find(string name) => Vault == null ? null : store.Config.Jellyfin?.SingleOrDefault(s => s.Name == name);
    private CompatApi Client(Guid owner, CompatAccount link)
    {
        if (Find(link.Server)?.Url != link.Url) throw new InvalidOperationException();
        var token = Vault!.Unlock(owner, 8, link.Encrypted);
        if (token.Refresh != Binding(link)) throw new CryptographicException();
        return new(Http, link.Url, link.Node, token.Access);
    }
    private static string Binding(CompatAccount c) => $"{c.Node:N}/{c.User:N}/{c.Url}";
    internal Task<AvailableSite> Lookup(Guid owner, CompatAccount link, AvailabilityQuery query, CancellationToken ct) =>
        Client(owner, link).Lookup(link.User, link.Server, query, ct);
    internal object Status(SyncAccount a) => new
    {
        Servers = Vault == null ? [] : (store.Config.Jellyfin ?? []).Select(s => s.Name).ToArray(),
        Links = a.Jellyfin.Select(c => new { c.Server, Session = c.Node, c.Name, c.Mode, c.Rules, c.LastSync, c.Sent, c.Conflicts,
            Received = c.Points().Count(), Error = Find(c.Server)?.Url != c.Url ? "Disabled" : c.Elsewhere && Open(c) ? "Elsewhere" : c.Error }).ToArray()
    };

    internal async Task<object> Start(Guid owner, string server, string mode, CancellationToken ct)
    {
        var host = Find(server) ?? throw new InvalidOperationException();
        if (store.Read(owner, a => a.Jellyfin.Any(c => c.Server == server))) throw new InvalidOperationException();
        foreach (var pair in _pending)
            if (pair.Value.Expires <= DateTimeOffset.UtcNow) _pending.TryRemove(pair);
        // A second click, or another tab, gets the same code. With another, the first one could be entered there for nothing.
        if (_pending.TryGetValue((owner, server), out var open) && open.Expires > DateTimeOffset.UtcNow.AddMinutes(1)
            && (open.Mode == mode || _pending.TryUpdate((owner, server), open with { Mode = mode }, open))) return new { open.Code, open.Expires };
        var device = Guid.NewGuid();
        var (code, secret) = await new CompatApi(Http, host.Url, device).Start(ct);
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        _pending[(owner, server)] = new(host.Url, secret, device, expires, mode, code);
        return new { Code = code, Expires = expires };
    }

    internal async Task<object> Poll(Guid owner, string server, CancellationToken ct)
    {
        await Gate(owner, joining: true).WaitAsync(ct);
        try
        {
            if (!_pending.TryGetValue((owner,server), out var t) || t.Expires <= DateTimeOffset.UtcNow ||
                Find(server)?.Url != t.Url) throw new InvalidOperationException();
            (string, Guid, string)? result;
            try { result = await new CompatApi(Http, t.Url, t.Device).Poll(t.Secret, ct); }
            catch (HttpRequestException ex) when (ex.StatusCode is >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError)
            {
                // The code is not valid there any more. Asking again must bring another one.
                _pending.TryRemove(new((owner, server), t));
                throw;
            }
            if (result == null) return new { Connected = false };
            var (token, user, name) = result.Value;
            var link = new CompatAccount { Node = t.Device, Server = server, Url = t.Url, Mode = t.Mode, User = user, Name = name, Revision = 1 };
            try
            {
                if (!_pending.TryRemove(new((owner,server), t)) || user == Guid.Empty || string.IsNullOrWhiteSpace(name))
                    throw new InvalidOperationException();
                link.Encrypted = Vault!.Lock(owner, 8, new(token, Binding(link), DateTimeOffset.MaxValue));
                store.Update(owner, a =>
                {
                    if (a.Jellyfin.Any(c => c.Server == server)) throw new InvalidOperationException();
                    a.Jellyfin.Add(link);
                    return ++a.PolicyRevision;
                });
            }
            catch
            {
                await new CompatApi(Http, t.Url, t.Device, token).Logout(CancellationToken.None);
                throw;
            }
            // Require explicit local confirmation of the authenticated remote identity before either direction opens.
            return new { Connected = true, Name = name };
        }
        finally { Gate(owner, joining: true).Release(); }
    }

    // Takes effect at once, even during a poll, which stops when it sees the new revision.
    internal async Task<bool> Manage(Guid owner, string server, Guid? session, LinkRules? rules)
    {
        var link = store.Update(owner, a =>
        {
            var old = a.Jellyfin.Single(c => c.Server == server && c.Node == session);
            if (rules == null)
            {
                a.Jellyfin.Remove(old);
                a.ForgetRemote();
            }
            else
            {
                if (Find(server)?.Url != old.Url) throw new InvalidOperationException();
                old.Rules = rules;
                old.Next = default;
                if (old.LastSync == null) old.Since = DateTimeOffset.UtcNow;
            }
            a.Reconsider(p => p.Origin != old.Node || (rules != null && (p.Category & rules.Receive) != 0));
            a.Pending = []; a.Drafts.Clear(); a.Invites.Clear();
            a.PolicyRevision++;
            return old;
        });
        if (rules != null) return false;
        store.Tidy(owner);
        // The token is already forgotten here, so closing the page must not leave the session open there.
        try { await Client(owner,link).Logout(CancellationToken.None); return true; }
        catch (Exception) { return false; }
    }

    private static bool Open(CompatAccount c) => (c.Rules.Send | c.Rules.Receive) != 0;
    // Whether the next poll reads it.
    internal static bool Due(CompatAccount c, bool manual) => Open(c) && !c.Elsewhere && (manual || c.Next <= DateTimeOffset.UtcNow);
    // The ID of a user is random, so only a server connected to the same account recognizes it.
    private static string Identity(CompatAccount c) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"personal-sync/plain/{c.User:N}")));
    internal static Dictionary<Guid, string> Sessions(SyncAccount a) =>
        a.Jellyfin.Where(c => Open(c) && !c.Elsewhere).ToDictionary(c => c.Node, Identity);
    // One that this server cannot use any more, for example because it was closed there, must not keep the others waiting.
    internal Dictionary<Guid, string> Announced(SyncAccount a) => Sessions(a).Where(s => a.Jellyfin.Any(c => c.Node == s.Key
        && c.Error != "Authorization" && Find(c.Server)?.Url == c.Url)).ToDictionary();

    // Two linked servers cannot use the same account of a plain Jellyfin. Each one would take what the other wrote there
    // for new activity of that Jellyfin, and the user would be asked to choose between two points of the same playback.
    // The connection that was open stays. If both were, the one with the lowest ID, unless it was closed there.
    internal SyncFrame Yield(Guid owner, SyncFrame frame, Guid? opening = null)
    {
        Guid[] Others(SyncAccount a, CompatAccount c) => [.. (frame.Plain ?? []).Where(p => p.Value == Identity(c) && a.Jellyfin.All(o => o.Node != p.Key)
            && (c.Elsewhere || c.Node == opening || (Open(c) && (c.Error == "Authorization" || p.Key.CompareTo(c.Node) < 0)))).Select(p => p.Key).Order()];
        bool? Taken(SyncAccount a, CompatAccount c) => Others(a, c).Length > 0 ? true
            // The other connection may be on a server that does not answer now. Any other server that is off does not matter.
            : frame.Complete || (c.Holder is { } holder && frame.Nodes.Contains(holder)) ? false : null;
        bool Changes(SyncAccount a, CompatAccount c) => Taken(a, c) is { } taken && taken != c.Elsewhere;
        if (store.Read(owner, a => a.Jellyfin.Any(c => Changes(a, c)))) store.UpdateExisting(owner, a =>
        {
            foreach (var c in a.Jellyfin.Where(c => Changes(a, c)).ToArray())
            {
                c.Rejoined = c.Elsewhere;
                c.Elsewhere = !c.Elsewhere;
                c.Next = default;
            }
            return true;
        });
        Guid? Holder(SyncAccount a, CompatAccount c) => !c.Elsewhere ? null
            : Others(a, c) is [var other, ..] ? frame.Holders?.TryGetValue(other, out var account) == true ? account : null : c.Holder;
        if (store.Read(owner, a => a.Jellyfin.Any(c => Holder(a, c) != c.Holder))) store.UpdateExisting(owner, a =>
        {
            foreach (var c in a.Jellyfin) c.Holder = Holder(a, c);
            return true;
        });
        // Another connection may have been in use while this one was paused, or while this server was off. What it wrote there
        // is not new activity either.
        bool InUse(SyncAccount a, CompatAccount c) => (frame.Plain ?? []).Any(p => p.Value == Identity(c) && a.Jellyfin.All(o => o.Node != p.Key));
        if (store.Read(owner, a => a.Jellyfin.Any(c => InUse(a, c) != c.Together))) store.UpdateExisting(owner, a =>
        {
            foreach (var c in a.Jellyfin.Where(c => InUse(a, c) != c.Together).ToArray())
            {
                c.Together = !c.Together;
                if (c.Together && c.LastSync != null) (c.Rejoined, c.Next) = (true, default);
            }
            return true;
        });
        // What this poll had already read there.
        var waiting = store.Read(owner, a => a.Jellyfin.Where(c => c.Elsewhere).Select(c => c.Node).ToHashSet());
        // One that has just resumed was not announced yet.
        var open = (frame.Plain ?? []).Concat(store.Read(owner, Announced)).DistinctBy(p => p.Key).Where(p => !waiting.Contains(p.Key)).ToDictionary();
        if (open.Count > 0 || store.Read(owner, a => a.Plain.Count > 0)) store.UpdateExisting(owner, a =>
        {
            // Not known before they were announced for the first time.
            foreach (var c in a.Jellyfin) a.Plain.TryAdd(c.Node, Identity(c));
            return a.Inherit(open, frame);
        });
        // One that has just resumed has not answered yet, so what it may ask stays open. See SyncAccount.Recall.
        var resumed = store.Read(owner, a => a.Jellyfin.Where(c => c.Rejoined && Shares(c)).Select(c => c.Server).ToArray());
        if (resumed.Length > 0) frame = frame with { Offline = frame.Offline.Union(resumed).ToArray() };
        return waiting.Count == 0 ? frame : frame with { Points = frame.Points.Where(p => !waiting.Contains(p.Origin)).ToArray() };
    }

    // What is known here about a title of that server, including what the user has not decided yet.
    internal static Func<CompatItem, ProgressPoint[]> Shared(SyncAccount a)
    {
        var index = a.Events().SelectMany(p => p.Media.Keys().Select(k => (k, p))).ToLookup(e => e.k, e => e.p);
        return item => item.Media.Keys().SelectMany(k => index[k]).DistinctBy(p => p.Id).Where(p => item.Media.Compatible(p.Media)).ToArray();
    }

    private bool Shares(CompatAccount c) => c.Rules.Receive != 0 && !c.Elsewhere && Find(c.Server)?.Url == c.Url;

    internal SyncFrame Export(SyncAccount a, bool metadata, Func<LinkRules,SyncFrame,SyncFrame> restrict)
    {
        var frames = new List<SyncFrame>();
        foreach (var c in a.Jellyfin.Where(Shares))
        {
            // What it remembers from before it had to wait may be out of date. It has to read it again first.
            if (c.Error != null || c.Rejoined) { frames.Add(new([], [], [c.Server])); continue; }
            frames.Add(restrict(c.Rules, new([c.Node], metadata ? [] : c.Points().ToArray(), [], new() { [c.Node] = c.Revision })));
        }
        return SyncFrame.Join(frames);
    }

    private void Failed(Guid owner, Guid node, Exception error) => store.UpdateExisting(owner, a =>
    {
        if (a.Jellyfin.SingleOrDefault(s => s.Node == node) is not { } c) return null;
        c.Next = DateTimeOffset.UtcNow.AddMinutes(5);
        return c.Error = error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }
            ? "Authorization" : "Offline";
    });

    internal async Task<SyncPreview> Refresh(Guid owner, bool manual, Func<Task<(SyncPreview Preview, SyncFrame Frame, long Policy)>> inspect,
        Func<LinkRules, SyncFrame, SyncFrame> restrict, CancellationToken ct)
    {
        await Gate(owner).WaitAsync(ct);
        try
        {
            var catalogs = new Dictionary<Guid, CompatItem[]>();
            var (links, started) = store.Read(owner, a => (a.Jellyfin.ToArray(), a.PolicyRevision));
            foreach (var c in links)
            {
                if (!Due(c, manual)) continue;
                try
                {
                    var items = await ReadCatalog(owner, c, ct);
                    if (!store.UpdateExisting(owner, a =>
                    {
                        // The user changed the connections during the reading. The next poll reads them again.
                        if (a.PolicyRevision != started) return false;
                        var active = a.Jellyfin.Single(s => s.Node == c.Node);
                        active.Read(items, a);
                        active.Next = active.LastSync!.Value.AddMinutes(5);
                        active.Error = null;
                        active.Conflicts = 0;
                        return true;
                    })) break;
                    if (c.Rules.Send != 0) catalogs.Add(c.Node, items);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { Failed(owner, c.Node, ex); }
            }
            var (preview, frame, policy) = await inspect();
            foreach (var (node, items) in catalogs)
            {
                var account = store.Read(owner, a => a);
                if (account.PolicyRevision != policy) break;
                if (account.Jellyfin.SingleOrDefault(l => l.Node == node) is not { Elsewhere: false } c) continue;
                try { await Push(owner, c, account, items, restrict(c.Rules, c.Rules.Outbound(frame, account.Node)), ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { Failed(owner, node, ex); }
            }
            return preview;
        }
        finally { Gate(owner).Release(); }
    }

    internal async Task<CompatItem[]> ReadCatalog(Guid owner, CompatAccount c, CancellationToken ct)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limited.CancelAfter(Limit);
        return await Client(owner,c).Catalog(c.User, limited.Token);
    }

    internal static (List<(CompatItem, ProgressPoint)> Jobs, int Conflicts, int Missing, int Ambiguous, List<(Guid, ProgressPoint)> Agreed) SelectWrites(
        CompatAccount c, CompatItem[] items, SyncFrame frame, SyncAccount? account = null)
    {
        frame = account?.Settle(frame) ?? frame;
        var jobs = new List<(CompatItem,ProgressPoint)>();
        var agreed = new List<(Guid, ProgressPoint)>();
        var index = items.SelectMany(i => i.Media.Keys().Select(k => (k,i))).ToLookup(e => e.k, e => e.i);
        var groups = new Dictionary<Guid, List<ProgressPoint>>();
        var byId = items.ToDictionary(i => i.Id);
        int conflicts = 0, missing = 0, ambiguous = 0;
        // What an event that this connection does not take has replaced must not be written either.
        foreach (var p in frame.Only(p => c.Mode == "Merge" || p.AllowedAfter(c.Since)).Points.Where(p => p.ClearedCategory == 0 && p.Origin != c.Node))
        {
            var candidates = p.Media.Keys().SelectMany(k => index[k]).DistinctBy(i => i.Id).ToArray();
            var matches = candidates.Where(i => i.Media.Compatible(p.Media)).ToArray();
            if (matches.Length != 1) { if (candidates.Length > 0) ambiguous++; else missing++; continue; }
            if (!groups.TryGetValue(matches[0].Id, out var group)) groups[matches[0].Id] = group = [];
            group.Add(p);
        }
        foreach (var (id, group) in groups)
        {
            var item = byId[id];
            var heads = ProgressPoint.Heads(SyncFrame.Latest(group));
            // The user has not decided yet. One of the options may be missing here because of the rules or of a server that does not answer.
            if (account?.Conflicts.Any(u => u.Options.Any(o => o.Media.Compatible(item.Media))) == true) { conflicts++; continue; }
            if (ProgressPoint.Agreed(heads) is not { } p) { conflicts++; continue; }
            // Removing the mark there later must not bring back an event that was already true there.
            if (item.Same(p)) { agreed.Add((id, p)); continue; }
            if (c.Delivered.TryGetValue(id, out var delivered) && heads.Any(h => h.Id == delivered)) continue;
            var known = c.Seen.GetValueOrDefault(id);
            // The title is being watched again there. Its mark still counts and its new progress is only its own.
            var replay = known?.Value == -1 && !item.Played;
            if (replay && p.Played) { agreed.Add((id, p)); continue; }
            if (item.Played || (item.Value != 0 && replay) ||
                ((item.Value != 0 || replay) && (known?.Point == null || !(account?.Includes(p, known.Point) ?? p.Dominates(known.Point)))))
            { conflicts++; continue; }
            // The copy there can be a few seconds shorter. A position past its end would hide the title from the next
            // reading, and nothing more could be written to it. The end of the title, which comes next, is written.
            if (!p.Played && p.Position >= item.Media.Duration) continue;
            jobs.Add((item,p));
        }
        return (jobs, conflicts, missing, ambiguous, agreed);
    }

    private async Task Push(Guid owner, CompatAccount c, SyncAccount account, CompatItem[] items, SyncFrame frame, CancellationToken ct)
    {
        var client = Client(owner,c);
        var (jobs, conflicts, _, ambiguous, agreed) = SelectWrites(c, items, frame, account);
        var silent = 0;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        foreach (var (item,p) in jobs.OrderBy(j => _refused.GetValueOrDefault((c.Node, j.Item1.Id))).Take(100))
        {
            var id = item.Id;
            if (silent == 3 || System.Diagnostics.Stopwatch.GetElapsedTime(start) > Limit) break;
            if (!store.UpdateExisting(owner, a =>
            {
                if (a.PolicyRevision != account.PolicyRevision) return false;
                a.Jellyfin.Single(s => s.Node == c.Node).InFlight[id] = p;
                return true;
            })) break;
            var written = false;
            try { written = await client.Write(item,p,ct); }
            // One title must not stop the others, nor hide what was read before. An invalid session does stop them.
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized })
            {
                if (ex is not HttpRequestException { StatusCode: not null }) silent++;
            }
            if (!written) { _refused[(c.Node, id)] = Interlocked.Increment(ref _attempts); conflicts++; continue; }
            _refused.TryRemove((c.Node, id), out _);
            store.UpdateExisting(owner, a =>
            {
                if (a.Jellyfin.SingleOrDefault(s => s.Node == c.Node) is not { } active) return 0;
                active.InFlight.Remove(id);
                active.Delivered[id] = p.Id;
                active.Seen[id] = new(p.Played ? -1 : p.Position, p);
                return ++active.Sent;
            });
        }
        store.UpdateExisting(owner, a =>
        {
            if (a.Jellyfin.SingleOrDefault(s => s.Node == c.Node) is not { } active) return 0;
            foreach (var (id, point) in agreed) active.Agree(id, point, a);
            return active.Conflicts = conflicts + ambiguous;
        });
    }
}
