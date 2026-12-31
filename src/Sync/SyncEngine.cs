using System.Net.Http.Json;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed partial class SyncEngine(SyncStore store, SyncLibrary catalog, IUserDataManager data, ProviderHub providers, CompatHub compat,
    ILogger<SyncEngine> logger) : BackgroundService
{
    internal SyncStore Store => store;
    internal SyncLibrary Catalog => catalog;
    internal ProviderHub Providers => providers;
    internal CompatHub Compat => compat;
    internal ManualSyncLimit Manual { get; } = new();
    internal void WarnPeerFailure(string kind) => logger.LogWarning("Personal Sync peer operation failed ({Kind})", kind);
    private sealed record Lines(SyncConfig Config, IReadOnlyDictionary<string, PeerChannel> Channels);
    private volatile Lines? _lines;
    private readonly object _wiring = new();
    internal IReadOnlyDictionary<string, PeerChannel> Channels
    {
        get
        {
            var config = store.Config;
            if (_lines is { } lines && ReferenceEquals(lines.Config, config)) return lines.Channels;
            lock (_wiring)
            {
                if (_lines is { } now && ReferenceEquals(now.Config, config)) return now.Channels;
                // A server that did not change keeps its session, with the messages it has already accepted.
                var channels = (config.Peers ?? []).ToDictionary(p => p.Name, p =>
                    _lines?.Channels.GetValueOrDefault(p.Name) is { } open && open.Serves(p.Local(config), p) ? open : new PeerChannel(p.Local(config), p));
                _lines = new(config, channels);
                return channels;
            }
        }
    }
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = PeerChannel.MaxEnvelope
    };

    private readonly FrameCache _frames = new();
    private readonly PreviewParts _parts = new();
    private readonly LinkPace _pace = new();
    private readonly PollGate _gate = new();
    private const int MaxTold = 2 * SyncFrame.MaxNodes;
    // With the five seconds of the timer, what a player says on the way is never unsaved for more than a minute.
    private static readonly TimeSpan Unsaved = TimeSpan.FromSeconds(55);

    private void OnSave(object? sender, UserDataSaveEventArgs args)
    {
        if (!store.Config.Enabled) return;
        try { catalog.Observe(args); }
        catch (Exception ex) { logger.LogWarning("Personal Sync could not record playback ({Kind})", ex.GetType().Name); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (store.Config.Broken) logger.LogError("Personal Sync is off because sync.json cannot be read or is not valid");
        while (true)
        {
            // An administrator can turn it on and off from the dashboard.
            await store.Enabled(stoppingToken).ConfigureAwait(false);
            await Run(stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task Run(CancellationToken stoppingToken)
    {
        // Nobody was looking at the library while it was off.
        _gate.Clear();
        data.UserDataSaved += OnSave;
        catalog.Watch(true);
        using var flusher = new Timer(_ => Flush(Unsaved), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        using var polls = new AccountPolls(4, async owner =>
        {
            try
            {
                if (catalog.Owner(owner) is { } user) await Poll(user, stoppingToken).ConfigureAwait(false);
                // What happens while the account cannot exchange is looked at in full when it can again.
                else _gate.Forget(owner);
            }
            catch (Exception ex)
            {
                if (!stoppingToken.IsCancellationRequested)
                    logger.LogWarning("Personal Sync deferred a refresh ({Kind})", ex.GetType().Name);
            }
        });
        var matching = Task.CompletedTask;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false) && store.Config.Enabled)
            {
                store.Expire(stoppingToken, ex =>
                    logger.LogWarning("Personal Sync deferred account cleanup ({Kind})", ex.GetType().Name));
                foreach (var check in new Action[] { catalog.FollowLibraries, () => catalog.Remember() })
                    try { check(); }
                    catch (Exception ex) { logger.LogWarning("Personal Sync could not check the libraries ({Kind})", ex.GetType().Name); }
                polls.Start(store.Active(), stoppingToken);
                // A server that is slow to answer does not delay the polls.
                if (matching.IsCompleted) matching = Quietly(stoppingToken);
            }
        }
        finally
        {
            await polls.Stop().ConfigureAwait(false);
            await matching.ConfigureAwait(false);
            catalog.Watch(false);
            data.UserDataSaved -= OnSave;
            Flush();
        }
    }

    private async Task Quietly(CancellationToken ct)
    {
        try { await Match(ct).ConfigureAwait(false); }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) logger.LogWarning("Personal Sync could not look for the same accounts ({Kind})", ex.GetType().Name);
        }
    }

    // Without a wait, everything that is not saved.
    private void Flush(TimeSpan wait = default)
    {
        store.Flush(ex => logger.LogWarning("Personal Sync deferred a playback flush ({Kind})", ex.GetType().Name), wait);
    }

    public override void Dispose()
    {
        _client.Dispose();
        base.Dispose();
    }

    private async Task<SyncReply> Call(string name, string action, SyncWire wire, CancellationToken ct)
    {
        var peer = store.Peer(name);
        if (peer == null || !Channels.TryGetValue(name, out var channel)) return new(Error: "Offline");
        try
        {
            var session = channel.Remote;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, peer.Url.TrimEnd('/') + "/AI/Sync/Peer/" + action);
                request.Headers.Add("X-Sync-Peer", peer.Local(store.Config));
                request.Headers.Add("X-Sync-Session", session.ToString("N"));
                if (session != Guid.Empty && PeerChannel.Large(action))
                    request.Headers.Add("X-Sync-Proof", channel.Proof(action, session));
                var packet = session == Guid.Empty ? null : channel.Request(action, session, wire);
                request.Content = packet == null ? JsonContent.Create(new { }) :
                    JsonContent.Create(packet, options: JsonSerializerOptions.Default);
                using var response = await _client.SendAsync(request, ct).ConfigureAwait(false);
                // A stale session is rejected before any account operation runs.
                if (response.StatusCode == System.Net.HttpStatusCode.PreconditionRequired && attempt < 2 &&
                    response.Headers.TryGetValues("X-Sync-Session", out var values) &&
                    Guid.TryParseExact(values.FirstOrDefault(), "N", out var next) && next != Guid.Empty && next != session)
                {
                    channel.Remote = session = next;
                    continue;
                }
                // An earlier version does not know this question.
                if (action is "Match" or "Offers" or "Take" && response.StatusCode == System.Net.HttpStatusCode.BadRequest) return new(Error: "Old");
                if (!response.IsSuccessStatusCode || packet == null) return new(Error: "Offline");
                var encrypted = await response.Content.ReadFromJsonAsync<PeerPacket>(JsonSerializerOptions.Default, ct).ConfigureAwait(false);
                var reply = encrypted == null ? null : channel.ReadReply(action, session, packet, encrypted);
                // One event that is not valid does not stop the others of a poll. See SyncFrame.Trusted.
                if (reply == null || !(action == "Read" ? reply.Frame == null || SyncFrame.Shaped(reply.Frame, SyncFrame.MaxBehind) : SyncFrame.Valid(reply.Frame))
                    || !SyncFrame.Valid(reply.Offer?.Frame)) return new(Error: "Invalid");
                return reply;
            }
            return new(Error: "Offline");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            return new(Error: "Offline");
        }
    }

    internal void Configure(User user, Guid link, LinkRules rules)
    {
        catalog.Learn(user, rules.Exclude);
        var asked = store.Read(user.Id, a => a.Links.Find(l => l.Id == link)?.Other is { } other
            ? a.Conflicts.SelectMany(c => c.Options).Where(p => p.Origin == other).ToArray() : []);
        var refused = asked.Select(p => p.Id).Except(In(user, rules, new([], asked, [])).Points.Select(p => p.Id)).ToHashSet();
        store.Update(user.Id, a =>
        {
            var i = a.Links.FindIndex(l => l.Id == link);
            if (i < 0 || !rules.Valid()) throw new InvalidOperationException("Unknown link");
            a.Links[i] = a.Links[i] with { Rules = rules };
            a.PolicyRevision++;
            a.Pending = [];
            a.Reconsider(p => !refused.Contains(p.Id));
            a.Drafts.Clear();
            a.Invites.Clear();
            return true;
        });
    }

    private SyncFrame Out(User user, LinkRules rules, Guid node, SyncFrame frame, int wanted = 15, int services = 0, bool clears = false, Guid? to = null) =>
        catalog.Restrict(user, rules, rules.Outbound(frame, node, wanted, services, clears, to));

    private SyncFrame In(User user, LinkRules rules, SyncFrame frame) =>
        catalog.Restrict(user, rules, rules.Inbound(frame));

    // Walk live account links. Each hop uses its own credentials and original event times.
    // Origin records are durable. A revoked or unreachable path never supplies cached data.
    private async Task<SyncReply> WalkCall(SyncWalk walk, string peer, string operation, SyncWire wire, CancellationToken ct, int share = 1)
    {
        var budget = walk.ChildBudget / share;
        if (budget <= 0) return new(Error: "Offline");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budget + 250);
        try { return await Call(peer, operation, wire with { BudgetMs = budget }, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(Error: "Offline"); }
    }

    internal async Task<Dictionary<Guid, long>?> ProviderBaseline(User user, CancellationToken ct) =>
        (await Gather(user, [], true, ct)).Revisions;

    private async Task<SyncFrame> Gather(User user, Guid[] visited, bool metadataOnly, CancellationToken ct,
        int budget = SyncWalk.Budget, HashSet<Guid>? reached = null, Dictionary<Guid, long>? counters = null,
        Guid[]? sessions = null, Dictionary<Guid, SyncClaim>? claims = null)
    {
        var account = store.Read(user.Id, a => a);
        if (visited.Contains(account.Node)) return new([], [], []);
        claims ??= [];
        counters ??= [];
        // Each Quick Connect session has its own counter. Only the server that holds it asks for it.
        if (visited.Length == 0) sessions = account.Jellyfin.Select(c => c.Node).ToArray();
        var asked = visited.Concat(sessions ?? []).ToArray();
        foreach (var node in asked) counters[node] = account.Highest(node);
        var walk = new SyncWalk(account.Node, visited, account.Links.Select(l => l.Other), budget);
        var frames = new List<SyncFrame> { catalog.Export(user, account, metadataOnly) };
        if (compat.Announced(account) is { Count: > 0 } plain)
            frames.Add(new([], [], [], Plain: plain, Holders: plain.Keys.ToDictionary(s => s, _ => account.Node)));
        if (account.Jellyfin.Count > 0) frames.Add(compat.Export(account, metadataOnly, (rules, data) => catalog.Restrict(user, rules, data)));
        var slow = false;
        var answers = new List<(SyncLink Link, SyncFrame Frame, SyncClaim? Told)>();
        var asking = new Dictionary<Guid, SyncClaim>(claims);
        foreach (var link in account.Links.Where(l => walk.Targets.Contains(l.Other)).OrderBy(l => _pace.Of(l.Id)))
        {
            if (!walk.TryVisit(link.Other, out var path)) { frames.Add(new([], [], [link.Peer])); continue; }
            var held = metadataOnly ? null : _frames.Find(link.Id, path);
            var told = account.Claim(link.Id);
            var all = told == null ? asking : new(asking) { [account.Node] = told };
            var start = _pace.Start();
            var answer = _frames.Restore(link.Id, path, held, await WalkCall(walk, link.Peer, "Read", new(link.Id, link.Token, account.Node, path,
                MetadataOnly: metadataOnly, Wanted: link.Policy.Receive, Services: link.Policy.Services, Clears: link.Policy.Clears,
                Known: held?.Digest, Sessions: sessions, Claims: all.Count > 0 ? all : null), ct));
            slow |= _pace.Stop(link.Id, start, answer.Error == null, !slow || walk.ChildBudget > 0);
            if (answer.Error == "Removed") { store.Unlink(user.Id, link.Id); continue; }
            if (answer.Frame is not { } remote || !remote.Nodes.Contains(link.Other))
            {
                frames.Add(new([], [], [answer.Error == "TooLarge" ? SyncFrame.TooLarge(link.Peer) : link.Peer]));
                continue;
            }
            foreach (var node in asked.Append(account.Node))
                if (answer.Counters?.GetValueOrDefault(node) is > 0 and <= ProgressPoint.MaxRevision and var seenThere)
                    counters[node] = Math.Max(counters.GetValueOrDefault(node), seenThere);
            // Frame nodes also list Quick Connect sessions, which must not use up the account limit.
            walk.Reach(link.Other, answer.Seen is { Length: > 0 and <= 8 } seen && seen.Contains(link.Other) ? seen : remote.Nodes);
            if (!store.Read(user.Id, a => a.Links.Any(l => l.Id == link.Id))) continue;
            answers.Add((link, remote, told));
            // It started a moment ago, or an account behind it did.
            if (SyncClaim.Valid(answer.Claims))
                foreach (var (node, claim) in answer.Claims ?? [])
                    if (node == link.Other || (node != account.Node && account.Links.All(l => l.Other != node))) claims.TryAdd(node, claim);
        }
        // After restoring a backup, continue from the counter the others know. They would ignore lower ones. Before anything
        // else, so that what is played meanwhile already has a higher one.
        if (counters.Remove(account.Node, out var own) && own > account.Revision)
            store.UpdateExisting(user.Id, a => a.Node == account.Node && a.CatchUp(own));
        // One of the accounts that ask, or that have answered, may have lost what this one still has.
        var again = account.Lost(claims) && store.UpdateExisting(user.Id, a => a.Reclaim(claims));
        // The counters of the direct neighbors come from themselves. One that does not answer has at least the one known here.
        var last = account.Jellyfin.ToDictionary(c => c.Node, c => c.Revision);
        last[account.Node] = account.Revision;
        foreach (var link in account.Links) last[link.Other] = account.Highest(link.Other);
        foreach (var (link, remote, _) in answers) last[link.Other] = Math.Max(last[link.Other], remote.Revisions?.GetValueOrDefault(link.Other) ?? 0);
        var offered = answers.SelectMany(x => x.Frame.Points.Where(p => p != null && p.Origin == x.Link.Other && p.Valid())).ToLookup(p => p.Delivery.Id);
        var heard = new HashSet<Guid>();
        foreach (var (link, remote, told) in answers)
        {
            var (trusted, rejected) = remote.Trusted(account, link.Other, last, offered);
            var shared = In(user, link.Policy, trusted.Filter(link));
            frames.Add(shared);
            if (rejected) frames.Add(new([], [], [SyncFrame.Rejected(link.Peer)]));
            if (told == null) continue;
            again |= store.UpdateExisting(user.Id, a => a.Fork(shared.Points, told));
            heard.UnionWith(trusted.Nodes);
        }
        if (again) frames[0] = catalog.Export(user, store.Read(user.Id, a => a), metadataOnly);
        if (!store.Read(user.Id, a => a.PolicyRevision == account.PolicyRevision && a.Node == account.Node))
            throw new InvalidOperationException("Rules changed");
        // The links that did not answer, or not for everyone behind them, are told the next time. So are all of them when
        // only the counters were asked for, since there was no event to compare.
        if (!metadataOnly && heard.Count > 0)
            store.UpdateExisting(user.Id, a =>
            {
                foreach (var (link, _, _) in answers.Where(x => x.Told != null && x.Frame.Complete)) a.Untold.Remove(link.Id);
                if (a.Untold.Count == 0) a.Told.Clear();
                // Far more than the accounts of a real network, so somebody makes them up.
                else if (a.Told.Count + heard.Count > MaxTold) a.Told = heard;
                else a.Told.UnionWith(heard);
                return true;
            });
        foreach (var c in account.Jellyfin)
            if (counters.Remove(c.Node, out var known) && known > c.Revision)
                store.UpdateExisting(user.Id, a => a.Jellyfin.FirstOrDefault(s => s.Node == c.Node) is { } session
                    ? session.Revision = ProgressPoint.Advance(session.Revision, known) : 0);
        reached?.UnionWith(walk.Reached);
        return SyncFrame.Join(frames);
    }

    private async Task<SyncPreview[]> Compare(User user, SyncFrame incoming, Guid[] visited, CancellationToken ct,
        int budget = SyncWalk.Budget, HashSet<Guid>? reached = null, List<string>? offline = null, Guid? id = null, bool names = false)
    {
        var account = store.Read(user.Id, a => a);
        if (visited.Contains(account.Node)) return [];
        var walk = new SyncWalk(account.Node, visited, account.Links.Select(l => l.Other), budget);
        incoming = incoming.Beyond(account.Links.Select(l => l.Other));
        id ??= Guid.NewGuid();
        var counts = new List<SyncPreview> { catalog.Inspect(user, account, _parts.Add(id.Value, user.Id, incoming), names: names).Preview };
        foreach (var link in account.Links.Where(l => walk.Targets.Contains(l.Other)).OrderBy(l => _pace.Of(l.Id)))
        {
            if (!walk.TryVisit(link.Other, out var path))
            {
                if (offline == null) throw new InvalidOperationException("NetworkLimit");
                offline.Add(link.Peer);
                continue;
            }
            var permission = await WalkCall(walk, link.Peer, "Linked", new(link.Id, link.Token, account.Node), ct);
            if (!store.Read(user.Id, a => a.PolicyRevision == account.PolicyRevision && a.Links.Any(l => l.Id == link.Id)))
                throw new InvalidOperationException("Rules changed");
            if (offline != null && permission.Error != null) { offline.Add(link.Peer); continue; }
            var sent = catalog.Restrict(user, link.Policy, link.Policy.ForPreview(incoming.Filter(link), account.Node, permission));
            var reply = await WalkCall(walk, link.Peer, "Compare", new(link.Id, link.Token, account.Node, path,
                Incoming: sent, Walk: id), ct);
            if (reply.Counts == null || reply.Seen is not { Length: > 0 and <= 8 } || !reply.Seen.Contains(link.Other))
            {
                if (offline == null) throw new InvalidOperationException("Offline");
                offline.Add(link.Peer);
                continue;
            }
            walk.Reach(link.Other, reply.Seen);
            counts.AddRange(reply.Counts);
        }
        reached?.UnionWith(walk.Reached);
        return SyncPreview.Merge(counts);
    }

    // Linking two accounts changes nothing for the ones that already have a direct link with the other side.
    private static Guid[] Near(SyncAccount account) => [account.Node, .. account.Links.Select(l => l.Other)];

    // Names the servers that did not answer. Permissions can be changed without them, for example to stop sharing a library.
    internal async Task<(SyncPreview[] Counts, string[] Offline)> PreviewCompat(User user, string server, Guid? session, LinkRules rules, CancellationToken ct)
    {
        // Simulate the first scan on a private copy. Preview never opens a direction or writes user data.
        var account = store.Read(user.Id, a => JsonSerializer.Deserialize<SyncAccount>(JsonSerializer.SerializeToUtf8Bytes(a))!);
        var c = account.Jellyfin.Single(l => l.Server == server && l.Node == session);
        c.Rules = rules;
        if (c.LastSync == null && c.Mode == "Future")
            return ([new(server,0,0,0,0), new(store.Config.Name,0,0,0,0)], []);
        CompatItem[] items;
        try { items = await compat.ReadCatalog(user.Id,c,ct); }
        // A new connection does need to see the other account before it opens.
        catch (Exception) when (c.LastSync != null && !ct.IsCancellationRequested) { return ([], [server]); }
        var offline = new List<string>();
        c.Observe(items,c.LastSync == null,account.Conflicts);
        var imported = In(user,rules,new([c.Node],c.Points().ToArray(),[],new() { [c.Node] = c.Revision }));
        var counts = await Compare(user,imported,[],ct,offline: offline);
        var frame = await Gather(user,[],false,ct);
        if (rules.Send != 0 && c.Mode == "Merge")
        {
            catalog.Prepare(user,true,account);
            if (frame.Complete && rules.Relay) account.Adopt(frame.Nodes);
            frame = SyncFrame.Join([frame,catalog.Export(user,account,false)]);
        }
        if (!store.Read(user.Id,a => a.PolicyRevision == account.PolicyRevision))
            throw new InvalidOperationException("Changed");
        var changes = CompatHub.SelectWrites(c, items, Out(user,rules,account.Node,frame), account);
        return ([..counts, new(server,changes.Jobs.Count,changes.Missing,changes.Conflicts,changes.Ambiguous)],
            offline.Union(frame.Offline.Where(s => s != server)).ToArray());
    }

    // Only with an answer from every server. One that is off has not retired. A link that must not relay what comes from
    // other servers does not receive it as history of this one either.
    private SyncFrame Adopt(User user, LinkRules rules, SyncFrame frame, params Guid[] others) =>
        rules.Relay && frame.Complete && store.UpdateExisting(user.Id, a => a.Adopt(frame.Nodes.Concat(others)))
            ? SyncFrame.Join([frame, catalog.Export(user, store.Read(user.Id, a => a), false)]) : frame;

    // Before a Quick Connect session starts to read or to write.
    internal async Task Open(User user, string server, Guid? session, LinkRules rules, CancellationToken ct)
    {
        var c = store.Read(user.Id, a => a.Jellyfin.Single(l => l.Server == server && l.Node == session));
        var paused = (c.Rules.Send | c.Rules.Receive) == 0;
        if ((rules.Send | rules.Receive) == 0 || (!paused && (c.Rules.Send != 0 || rules.Send == 0))) return;
        // With the points, because which connection has the older reading matters. See SyncAccount.Inherit.
        var frame = await Gather(user, [], false, ct);
        compat.Yield(user.Id, frame, paused ? c.Node : null);
        if (c.Mode == "Merge" && rules.Send != 0) Adopt(user, rules, frame);
    }

    // What the timer does with each account. The other servers are asked for their counters first, which reads neither the
    // library nor the history, here or there. The complete poll only follows when something may have changed. Returns
    // whether it did. See PollGate.
    internal async Task<bool> Poll(User user, CancellationToken ct)
    {
        var last = _gate.Take(user.Id);
        var now = _gate.Now(store.Changes(user.Id), catalog.Changes);
        // An account that waits for a complete poll gets it as before, without a question first.
        if (!PollGate.Quiet(store.Read(user.Id, a => a), last?.Since ?? now.Since, now.Since))
        {
            await Refresh(user, ct).ConfigureAwait(false);
            return true;
        }
        // Before the complete poll, so that the next one notices what changes there meanwhile.
        var started = new Dictionary<Guid, SyncClaim>();
        string? remote = null;
        try { remote = PollGate.Mark(await Gather(user, [], true, ct, claims: started).ConfigureAwait(false)); }
        // The complete poll goes on as if nothing had been asked, and says what is wrong.
        catch (Exception) when (!ct.IsCancellationRequested) { }
        // A server that has started again may have other events under the same counters, until it has been told what the
        // rest knew. Asking can change the account too, when another server says that a link is gone or that something was lost.
        if (remote != null && started.Count == 0 && store.Changes(user.Id) == now.Account && PollGate.Idle(last, now, remote, store.Read(user.Id, a => a)))
        {
            store.Checked(user.Id, DateTimeOffset.UtcNow);
            _gate.Keep(user.Id, last!);
            return false;
        }
        await Refresh(user, ct).ConfigureAwait(false);
        // Only when the account is as it was before asking, and every server has answered as it did then. Otherwise the
        // next poll is complete too.
        if (remote != null && _gate.Heard(user.Id, remote) && store.Changes(user.Id) == now.Account) _gate.Keep(user.Id, now with { Remote = remote });
        return true;
    }

    internal async Task<SyncPreview> Refresh(User user, CancellationToken ct, bool manual = false)
    {
        var pending = store.Read(user.Id, a => a.Drafts.Where(d => d.Prepared != null).ToArray());
        foreach (var draft in pending) await Recover(user, draft, ct);
        catalog.FollowFiles(user);
        // After some time without reading a plain Jellyfin, another server may have been using it. Know that before reading it.
        if (store.Read(user.Id, a => a.Links.Count > 0 && a.Jellyfin.Any(c => c.LastSync < DateTimeOffset.UtcNow.AddMinutes(-15)
            && CompatHub.Due(c, manual))))
            compat.Yield(user.Id, await Gather(user, [], false, ct));
        return store.Read(user.Id, a => a.Jellyfin.Count > 0)
            ? await compat.Refresh(user.Id, manual, () => Inspect(user, ct, manual), (r, f) => catalog.Restrict(user, r, f), ct)
            : (await Inspect(user, ct, manual)).Preview;
    }

    private async Task<(SyncPreview Preview, SyncFrame Frame, long Policy)> Inspect(User user, CancellationToken ct, bool manual)
    {
        var snapshot = store.Read(user.Id, a => a);
        if (snapshot.Links.Count == 0 && snapshot.Jellyfin.Count == 0 && snapshot.Providers.Count == 0) throw new InvalidOperationException("NoLinks");
        _parts.Expire();
        var frame = await Gather(user, [], false, ct);
        _gate.Hear(user.Id, frame);
        ct.ThrowIfCancellationRequested();
        frame = compat.Yield(user.Id, frame);
        var result = store.Reconcile(user.Id, snapshot, current => catalog.Apply(user, current, frame, ct));
        if (snapshot.Links.Any(l => l.Settle != null)) catalog.Settle(user, frame, ct);
        if (snapshot.Providers.Count > 0)
            await providers.Dispatch(user.Id, frame, snapshot.PolicyRevision, manual,
                (rules, data) => catalog.Restrict(user, rules, data), ct, points => catalog.Named(user, points), catalog.Shelf);
        return (result, frame, snapshot.PolicyRevision);
    }

    internal object Invite(User user, string peer, string mode, LinkRules rules)
    {
        if (store.Peer(peer) == null || mode is not ("Merge" or "Future")) throw new InvalidOperationException("Invalid");
        catalog.Learn(user, rules.Exclude);
        catalog.Prepare(user, mode == "Merge");
        var result = store.Update(user.Id, account =>
        {
            if (account.Links.Any(l => l.Peer == peer) || account.Drafts.Any(d => d.Peer == peer && d.Prepared != null))
                throw new InvalidOperationException("Linked");
            account.Invites.RemoveAll(i => i.Peer == peer);
            var invite = new SyncInvite(peer, SyncStore.Secret(), mode, DateTimeOffset.UtcNow.AddMinutes(10), Rules: rules);
            account.Invites.Add(invite);
            return new { invite.Code, invite.Expires, invite.Mode };
        });
        catalog.Prepare(user, mode == "Merge");
        return result;
    }

    internal async Task<object> Preview(User user, string peer, string code, string mode, LinkRules rules, CancellationToken ct)
    {
        if (store.Peer(peer) == null || code.Length != 43 || store.Read(user.Id, a => a.Links.Any(l => l.Peer == peer)))
            throw new InvalidOperationException("Invalid");
        var node = catalog.Prepare(user, mode == "Merge");
        var wire = new SyncWire(Guid.NewGuid(), SyncStore.Secret(), node, Code: code, MetadataOnly: mode == "Future",
            Wanted: rules.Receive, Claimant: user.Username);
        var claim = await Call(peer, "Claim", wire, ct);
        if (claim.Expires == null || claim.Error != null) throw new InvalidOperationException("Unavailable");
        var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
        var waiting = new SyncDraft(wire.Link, peer, wire.Token, Guid.Empty, mode, "", "",
            claim.Expires.Value < deadline ? claim.Expires.Value : deadline, rules, Awaiting: true);
        catalog.Learn(user, rules.Exclude);
        store.Update(user.Id, a =>
        {
            if (a.Node != node || a.Drafts.Any(d => d.Peer == peer && d.Prepared != null) || a.Links.Any(l => l.Peer == peer))
                throw new InvalidOperationException("Changed");
            a.Drafts.RemoveAll(d => d.Peer == peer);
            a.Drafts.Add(waiting);
            return true;
        });
        catalog.Prepare(user, mode == "Merge");
        return new { waiting.Id, AwaitingApproval = true };
    }

    internal void Approve(Guid owner, Guid id, bool accept)
    {
        store.Update(owner, a =>
        {
            var index = a.Invites.FindIndex(i => i.Link == id && i.ClaimedBy != null && !i.Approved && i.Claimant != null);
            if (index < 0) throw new InvalidOperationException("Expired");
            if (accept) a.Invites[index] = a.Invites[index] with { Approved = true };
            else a.Invites.RemoveAt(index);
            return true;
        });
        if (!accept) store.Tidy(owner);
    }

    internal async Task<object> Review(User user, Guid id, CancellationToken ct)
    {
        var account = store.Read(user.Id, a => a);
        var pending = account.Drafts.Single(d => d.Id == id && d.Prepared == null && d.Expires > DateTimeOffset.UtcNow);
        var (peer, mode, node, rules) = (pending.Peer, pending.Mode, account.Node, pending.Rules ?? new());
        var wire = new SyncWire(id, pending.Token, node, MetadataOnly: mode == "Future", Wanted: rules.Receive);
        var claim = await Call(peer, "Offer", wire, ct);
        static string[] Missing(SyncFrame frame, string server) => frame.Offline.Length > 0 ? frame.Offline : frame.Partial ? [SyncFrame.Behind(server)] : [];
        static object Oversized(string server) => new { Partial = true, Offline = new[] { SyncFrame.TooLarge(server) }, Counts = Array.Empty<SyncPreview>() };
        if (claim.Error == "TooLarge") return Oversized(peer);
        var offer = claim.Offer ?? throw new InvalidOperationException(claim.Error ?? "Invalid");
        var accounts = new HashSet<Guid>();
        var gathered = await Gather(user, [], offer.Mode == "Future", ct, reached: accounts);
        if (offer.Mode == "Merge" && mode == "Merge") gathered = Adopt(user, rules, gathered, offer.Frame.Nodes);
        var local = Out(user, rules, node, gathered, offer.Wanted);
        if (local.Points.Length > SyncFrame.Limit) return Oversized(store.Config.Name);
        accounts.UnionWith(claim.Seen ?? offer.Frame.Nodes);
        if (!local.Complete || !offer.Frame.Complete)
            return new { Partial = true, Offline = Missing(gathered, store.Config.Name).Union(Missing(offer.Frame, peer)).ToArray(),
                Counts = new[] { catalog.Inspect(user, account, In(user, rules, offer.Frame)).Preview } };
        if (offer.Node == node || offer.Mode != mode || accounts.Count > 8 || (mode == "Future" && offer.Frame.Points.Length > 0))
            throw new InvalidOperationException("Invalid");
        var walk = Guid.NewGuid();
        var names = pending.Admin != null;
        var counts = await Compare(user, In(user, rules, offer.Frame), claim.Near ?? [], ct, id: walk, names: names);
        var remote = await Call(peer, "Plan", wire with { Code = null, Incoming = local, Visited = Near(account), Walk = walk, Names = names }, ct);
        if (remote.Counts == null) throw new InvalidOperationException("Offline");
        var stamp = local.Stamp() + offer.Frame.Stamp();
        var plan = SyncPreview.Merge(counts.Concat(remote.Counts));
        var draft = pending with { Awaiting = false, Other = offer.Node, Stamp = stamp, Plan = SyncPreview.Stamp(plan), Wanted = offer.Wanted };
        store.Update(user.Id, a =>
        {
            var index = a.Drafts.FindIndex(d => d.Id == id && d.Prepared == null);
            if (index < 0 || a.Node != node || a.PolicyRevision != account.PolicyRevision)
                throw new InvalidOperationException("Changed");
            var current = a.Drafts[index];
            // Confirm uses the draft ID. A second tab must never replace the plan the first tab saw.
            if (!current.Awaiting && (current.Stamp != draft.Stamp || current.Plan != draft.Plan
                || current.Other != draft.Other || current.Wanted != draft.Wanted))
                throw new InvalidOperationException("Changed");
            if (current.Awaiting) a.Drafts[index] = draft;
            return true;
        });
        return new { draft.Id, draft.Mode, draft.Expires, Counts = plan.Select(c =>
            new { c.Server, c.Changes, c.Missing, c.Conflicts, c.Ambiguous, Titles = names ? SyncPreview.Some(c.Titles ?? []) : null }).ToArray() };
    }

    internal async Task Confirm(User user, Guid id, CancellationToken ct)
    {
        var account = store.Read(user.Id, a => a);
        var draft = account.Drafts.SingleOrDefault(d => d.Id == id && !d.Awaiting && d.Expires > DateTimeOffset.UtcNow)
            ?? throw new InvalidOperationException("Expired");
        if (draft.Prepared != null)
        {
            if (!await Recover(user, draft, ct)) throw new InvalidOperationException("Activating");
            await Refresh(user, ct);
            return;
        }
        var rules = draft.Rules ?? new();
        var local = Out(user, rules, account.Node, await Gather(user, [], draft.Mode == "Future", ct), draft.Wanted);
        if (!local.Complete || !draft.Stamp.StartsWith(local.Stamp(), StringComparison.Ordinal))
            throw new InvalidOperationException("Changed");
        var walk = Guid.NewGuid();
        var recheck = await Call(draft.Peer, "Plan", new(id, draft.Token, account.Node, Near(account), Incoming: local, Walk: walk), ct);
        if (recheck.Frame == null || recheck.Counts == null || !recheck.Frame.Complete
            || local.Stamp() + recheck.Frame.Stamp() != draft.Stamp) throw new InvalidOperationException("Changed");
        var review = await Compare(user, In(user, rules, recheck.Frame), recheck.Near ?? [], ct, id: walk);
        if (SyncPreview.Stamp(SyncPreview.Merge(recheck.Counts.Concat(review))) != draft.Plan)
            throw new InvalidOperationException("Changed");
        var start = DateTimeOffset.UtcNow;
        var all = SyncFrame.Join([local, recheck.Frame]);
        var prepared = draft with { Prepared = new(id, draft.Peer, draft.Token, draft.Other, start,
            all.Points.Select(p => p.Id).ToArray(), draft.Mode == "Merge" ? all.Nodes : null, all.Revisions, rules, draft.Auto,
            draft.Auto ? Theirs(recheck.Frame, local) : null, draft.Admin) };
        // Without a way back, there is no link.
        if (draft.Admin != null) catalog.Keep(user, id, draft.Peer, draft.Admin);
        // Persist exactly the reviewed link before the remote side can commit it.
        store.Update(user.Id, a =>
        {
            var index = a.Drafts.FindIndex(d => d.Id == id && d.Prepared == null && d.Stamp == draft.Stamp && d.Plan == draft.Plan);
            if (index < 0 || a.Node != account.Node || a.PolicyRevision != account.PolicyRevision ||
                a.Links.Any(l => l.Peer == draft.Peer)) throw new InvalidOperationException("Changed");
            a.Drafts[index] = prepared;
            return true;
        });
        var reply = await Call(draft.Peer, "Activate", new(id, draft.Token, account.Node, Stamp: draft.Stamp,
            Start: start, Incoming: local), ct);
        if (reply.Frame != null && local.Stamp() + reply.Frame.Stamp() == draft.Stamp)
        {
            if (!Complete(user.Id,prepared)) throw new InvalidOperationException("Cancelled");
        }
        else if (!await Recover(user, prepared, ct)) throw new InvalidOperationException(reply.Error ?? "Activating");
        await Refresh(user, ct);
    }

    private bool Complete(Guid owner, SyncDraft draft) => store.Update(owner, a =>
    {
        if (a.Links.Any(l => l.Id == draft.Id)) return true;
        var active = a.Drafts.SingleOrDefault(d => d.Id == draft.Id && d.Prepared != null);
        if (active == null || a.Links.Any(l => l.Peer == draft.Peer)) return false;
        a.Links.Add(active.Prepared!);
        a.Declined.Remove(draft.Peer);
        a.Proposed.RemoveAll(p => p.Peer == draft.Peer);
        ProviderFlow.Observe(a, active.Prepared!.Floors);
        a.Drafts.Remove(active);
        return true;
    });

    private async Task<bool> Recover(User user, SyncDraft draft, CancellationToken ct)
    {
        var node = store.Read(user.Id, a => a.Node);
        var result = await Call(draft.Peer, "Linked", new(draft.Id, draft.Token, node), ct);
        if (result.Error == null) return Complete(user.Id,draft);
        // A concurrent activation may still be in flight. Never discard an uncertain commit on a timeout.
        if (result.Error == "Removed" && draft.Prepared!.Start.AddMinutes(1) < DateTimeOffset.UtcNow)
        {
            store.Update(user.Id, a => a.Drafts.RemoveAll(d => d.Id == draft.Id));
            store.Tidy(user.Id);
        }
        return false;
    }

    internal async Task<bool> Resolve(User user, Guid item, Guid choice, string version, CancellationToken ct)
    {
        var snapshot = store.Read(user.Id, a => a);
        var frame = compat.Yield(user.Id, await Gather(user, [], false, ct));
        return store.Reconcile(user.Id, snapshot, current => catalog.Resolve(user, current, item, choice, version, frame));
    }

    internal async Task Disconnect(Guid owner, Guid id, CancellationToken ct)
    {
        if (store.Revoke(owner,id) is { } link)
            await Call(link.Peer,link.Operation,new(id,link.Token,link.Node),ct);
    }

    // Everything is removed here before the first answer, so a server that is down does not keep it.
    internal async Task Forget(Guid owner)
    {
        var account = store.Read(owner, a => a);
        try
        {
            await Task.WhenAll([
                ..account.Links.Select(l => l.Id).Concat(account.Drafts.Select(d => d.Id)).Select(id => Disconnect(owner, id, CancellationToken.None)),
                ..account.Providers.Select(p => providers.Remove(owner, p.Provider, p.Authorization)),
                ..account.Jellyfin.Select(c => compat.Manage(owner, c.Server, c.Node, null))]);
        }
        finally { store.Erase(owner); }
    }

    internal async Task<SyncReply> Receive(string peer, string action, SyncWire wire, CancellationToken ct)
    {
        if (wire.Token is not { Length: 43 } || wire.Link == Guid.Empty || wire.Node == Guid.Empty
            || wire.Wanted is < 0 or > 15 || wire.Services is < 0 or > 7 || wire.BudgetMs is <= 0 or > SyncWalk.Budget
            || wire.Visited?.Length > 8 || wire.Sessions?.Length > 16 || !SyncFrame.Valid(wire.Incoming)
            || !SyncClaim.Valid(wire.Claims) || wire.Claims?.Keys.Any(n => wire.Visited?.Contains(n) != true) == true) return new(Error: "Invalid");
        if (action == "Match") return Recognize(peer, wire);
        if (action == "Offers") return Offers(peer);
        if (action == "Take") return Take(peer, wire);
        bool Pending(SyncInvite i) => i.Peer == peer && i.Expires > DateTimeOffset.UtcNow
            && (action == "Claim" ? i.ClaimedBy == null && (i.Mode == "Future") == wire.MetadataOnly && SyncStore.Equal(i.Code, wire.Code)
                : i.ClaimedBy == wire.Node && i.Link == wire.Link && SyncStore.Equal(i.Token, wire.Token));
        if (action is "Claim" or "Offer" or "Plan" or "Activate" or "Cancel")
        {
            var owner = store.Find(a => a.Invites.Any(Pending));
            if (owner == null || catalog.Owner(owner.Value) is not { } user) return new(Error: "Expired");
            var account = store.Read(user.Id, a => a);
            var invite = account.Invites.FirstOrDefault(Pending);
            if (invite == null) return new(Error: "Expired");
            var rules = invite.Rules ?? new();
            if (action == "Cancel")
            {
                store.Update(user.Id, a => a.Invites.RemoveAll(i => Pending(i)));
                store.Tidy(user.Id);
                return new();
            }
            if (action == "Claim")
            {
                if (string.IsNullOrWhiteSpace(wire.Claimant) || wire.Claimant.Length > 128 || wire.Claimant.Any(char.IsControl))
                    return new(Error: "Invalid");
                store.Update(user.Id, a =>
                {
                    var index = a.Invites.FindIndex(Pending);
                    if (index < 0) throw new InvalidOperationException("Expired");
                    a.Invites[index] = invite with { ClaimedBy = wire.Node, Link = wire.Link, Token = wire.Token,
                        Wanted = wire.Wanted, Claimant = wire.Claimant };
                    return true;
                });
                return new(Expires: invite.Expires);
            }
            if (!invite.Approved) return new(Error: "AwaitingApproval");
            if (action == "Offer")
            {
                var reached = new HashSet<Guid>();
                var frame = await Gather(user, [], invite.Mode == "Future", ct, reached: reached);
                if (!store.Read(user.Id, a => a.Invites.Any(i => Pending(i) && i.Approved))) return new(Error: "Expired");
                if (invite.Mode == "Merge") frame = Adopt(user, rules, frame, wire.Node);
                frame = Out(user, rules, account.Node, frame, invite.Wanted);
                if (frame.Points.Length > SyncFrame.Limit) return new(Error: "TooLarge");
                return new(Offer: new(account.Node, frame, invite.Mode, invite.Expires, rules.Receive),
                    Seen: reached.ToArray(), Near: Near(account));
            }
            if (wire.Incoming == null || !wire.Incoming.Nodes.Contains(wire.Node)
                || (invite.Mode == "Future" && wire.Incoming.Points.Length > 0)) return new(Error: "Invalid");
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var current = Out(user, rules, account.Node, await Gather(user, [], invite.Mode == "Future", ct, wire.BudgetMs), invite.Wanted);
            if (action == "Plan") return new(Frame: current, Counts: await Compare(user, In(user, rules, wire.Incoming), wire.Visited ?? [], ct,
                wire.BudgetMs - (int)timer.ElapsedMilliseconds, id: wire.Walk, names: wire.Names && invite is { Auto: true, Claimant: not null }), Near: Near(account));
            if (!current.Complete || wire.Stamp != wire.Incoming.Stamp() + current.Stamp()
                || wire.Start == null || (DateTimeOffset.UtcNow - wire.Start.Value).Duration() > TimeSpan.FromMinutes(10))
                return new(Error: "Changed");
            if (invite is { Auto: true, Claimant: { } who }) catalog.Keep(user, wire.Link, peer, who);
            store.Update(user.Id, a =>
            {
                if (a.Invites.RemoveAll(i => Pending(i)) != 1 || a.Links.Any(l => l.Peer == peer))
                    throw new InvalidOperationException("Changed");
                var all = SyncFrame.Join([current, wire.Incoming]);
                ProviderFlow.Observe(a, all.Revisions);
                a.Links.Add(new(wire.Link, peer, wire.Token, wire.Node, wire.Start.Value,
                    all.Points.Select(p => p.Id).ToArray(), invite.Mode == "Merge" ? all.Nodes : null, all.Revisions, rules, invite.Auto,
                    invite.Auto ? Theirs(wire.Incoming, current) : null, invite.Auto ? invite.Claimant : null));
                a.Declined.Remove(peer);
                a.Proposed.RemoveAll(p => p.Peer == peer);
                return true;
            });
            return new(Frame: current);
        }
        bool Matches(SyncLink l) => l.Peer == peer && l.Id == wire.Link && l.Other == wire.Node && SyncStore.Equal(l.Token, wire.Token);
        var target = store.Find(a => a.Links.Any(Matches));
        if (target == null)
        {
            var waiting = store.Find(a => a.Drafts.Any(d => d.Expires > DateTimeOffset.UtcNow && d.Prepared != null && Matches(d.Prepared)));
            if (waiting == null) return new(Error: store.Damaged ? "Offline" : "Removed");
            if (action == "Remove")
            {
                store.Revoke(waiting.Value,wire.Link);
                return new();
            }
            return new(Error: "Pending");
        }
        if (action == "Remove") { store.Unlink(target.Value, wire.Link); return new(); }
        if (catalog.Owner(target.Value) is not { } local) return new(Error: "Offline");
        var edge = store.Read(target.Value, a => a.Links.FirstOrDefault(Matches));
        if (edge == null) return new(Error: "Removed");
        if (action == "Linked") return new(Wanted: edge.Policy.Receive, Clears: edge.Policy.Clears,
            Availability: edge.Policy.CanAnswer(wire.Wanted, wire.Forwarded));
        var path = wire.Visited ?? [];
        if (action == "Availability")
        {
            if (wire.Lookup is not { } query || !query.Valid() || !path.Contains(wire.Node) ||
                !edge.Policy.CanAnswer(query.Mask, wire.Forwarded)) return new(Error: "Denied");
            return await LookupSites(local, query, path, edge, wire.BudgetMs, ct);
        }
        if (action == "Compare" && wire.Incoming != null)
        {
            var reached = new HashSet<Guid>();
            var counts = await Compare(local, In(local, edge.Policy, wire.Incoming.Filter(edge)), path, ct, wire.BudgetMs, reached, id: wire.Walk);
            return new(Counts: counts, Seen: reached.ToArray());
        }
        if (action != "Read") return new(Error: "Invalid");
        var visited = new HashSet<Guid>();
        var counters = new Dictionary<Guid, long>();
        // As in its answers, it says nothing about the other direct neighbors.
        var claims = (wire.Claims ?? []).Where(c => c.Key == edge.Other || store.Read(target.Value, a => a.Links.All(l => l.Other != c.Key))).ToDictionary();
        var snapshot = await Gather(local, path, wire.MetadataOnly, ct, wire.BudgetMs, visited, counters, wire.Sessions, claims);
        var source = store.Read(target.Value, a => a);
        if (source.Claim(edge.Id) is { } claim) claims[source.Node] = claim;
        if (source.Links.FirstOrDefault(Matches) is not { } active) return new(Error: "Removed");
        var result = ProviderFlow.Mark(source, Out(local, active.Policy, source.Node, snapshot.Filter(active), wire.Wanted, wire.Services, wire.Clears, active.Other),
            (r, f) => catalog.Restrict(local, r, f), providers.Ready);
        if (result.Points.Length > SyncFrame.Limit) return new(Error: "TooLarge");
        var digest = wire.MetadataOnly ? null : FrameCache.Digest(result);
        return new(Frame: digest != null && wire.Known == digest ? null : result, Seen: visited.ToArray(), Digest: digest,
            Counters: counters, Claims: claims.Count > 0 ? claims : null);
    }
}
