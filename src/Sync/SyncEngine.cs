using System.Net.Http.Json;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed class SyncEngine(SyncStore store, SyncLibrary catalog, IUserDataManager data,
    ILogger<SyncEngine> logger) : BackgroundService
{
    internal SyncStore Store => store;
    internal SyncLibrary Catalog => catalog;
    internal IReadOnlyDictionary<string, PeerChannel> Channels { get; } = (store.Config.Peers ?? [])
        .ToDictionary(p => p.Name, p => new PeerChannel(store.Config.Name, p));
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = PeerChannel.MaxEnvelope
    };

    private void OnSave(object? sender, UserDataSaveEventArgs args)
    {
        try { catalog.Observe(args); }
        catch (Exception ex) { logger.LogWarning("Personal Sync could not record playback ({Kind})", ex.GetType().Name); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!store.Config.Enabled) return;
        data.UserDataSaved += OnSave;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                store.Expire();
                foreach (var owner in store.Active())
                {
                    if (catalog.Owner(owner) is not { } user) continue;
                    try { await Refresh(user, stoppingToken).ConfigureAwait(false); }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning("Personal Sync deferred a refresh ({Kind})", ex.GetType().Name);
                    }
                }
            }
        }
        finally { data.UserDataSaved -= OnSave; }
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
            for (int attempt = 0; attempt < 2; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, peer.Url.TrimEnd('/') + "/AI/Sync/Peer/" + action);
                request.Headers.Add("X-Sync-Peer", store.Config.Name);
                request.Headers.Add("X-Sync-Session", session.ToString("N"));
                var packet = session == Guid.Empty ? null : channel.Request(action, session, wire);
                request.Content = packet == null ? JsonContent.Create(new { }) :
                    JsonContent.Create(packet, options: JsonSerializerOptions.Default);
                using var response = await _client.SendAsync(request, ct).ConfigureAwait(false);
                // A stale session is rejected before any account operation runs.
                if (response.StatusCode == System.Net.HttpStatusCode.PreconditionRequired && attempt == 0 &&
                    response.Headers.TryGetValues("X-Sync-Session", out var values) &&
                    Guid.TryParseExact(values.FirstOrDefault(), "N", out var next) && next != Guid.Empty && next != session)
                {
                    channel.Remote = session = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode || packet == null) return new(Error: "Offline");
                var encrypted = await response.Content.ReadFromJsonAsync<PeerPacket>(JsonSerializerOptions.Default, ct).ConfigureAwait(false);
                var reply = encrypted == null ? null : channel.ReadReply(action, session, packet, encrypted);
                if (reply == null || !Valid(reply.Frame) || !Valid(reply.Offer?.Frame)) return new(Error: "Invalid");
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

    private static bool Valid(SyncFrame? frame) => frame == null || (frame.Nodes is { Length: <= 64 }
        && frame.Offline is { Length: <= 64 } && frame.Points is { Length: <= 30000 }
        && frame.Points.All(p => p != null && p.Valid() && frame.Nodes.Contains(p.Origin)));

    // Walk live account links. Each hop uses its own credentials and original event times.
    // Origin records are durable. A revoked or unreachable path never supplies cached data.
    private async Task<SyncFrame> Gather(User user, Guid[] visited, bool metadataOnly, CancellationToken ct)
    {
        var account = store.Read(user.Id, a => a);
        var frames = new List<SyncFrame> { catalog.Export(user, account, metadataOnly) };
        if (visited.Contains(account.Node)) return new([], [], []);
        var path = visited.Append(account.Node).ToArray();
        foreach (var link in account.Links.Where(l => !path.Contains(l.Other)))
        {
            if (path.Length >= 8) { frames.Add(new([], [], [link.Peer])); continue; }
            var answer = await Call(link.Peer, "Read", new(link.Id, link.Token, account.Node, path, MetadataOnly: metadataOnly), ct);
            if (answer.Error == "Removed") { store.Unlink(user.Id, link.Id); continue; }
            if (answer.Frame is not { } remote || !remote.Nodes.Contains(link.Other))
            {
                frames.Add(new([], [], [link.Peer]));
                continue;
            }
            if (store.Read(user.Id, a => a.Links.Any(l => l.Id == link.Id))) frames.Add(remote.Filter(link));
        }
        return SyncFrame.Join(frames);
    }

    private async Task<SyncPreview[]> Compare(User user, SyncFrame incoming, Guid[] visited, CancellationToken ct)
    {
        var account = store.Read(user.Id, a => a);
        if (visited.Contains(account.Node)) return [];
        var path = visited.Append(account.Node).ToArray();
        var counts = new List<SyncPreview> { catalog.Inspect(user, account, incoming, false) };
        foreach (var link in account.Links.Where(l => !path.Contains(l.Other)))
        {
            if (path.Length >= 8) throw new InvalidOperationException("NetworkLimit");
            var reply = await Call(link.Peer, "Compare", new(link.Id, link.Token, account.Node, path,
                Incoming: incoming.Filter(link)), ct);
            if (reply.Counts == null) throw new InvalidOperationException("Offline");
            counts.AddRange(reply.Counts);
        }
        return counts.Distinct().ToArray();
    }

    internal async Task<SyncPreview> Refresh(User user, CancellationToken ct)
    {
        var snapshot = store.Read(user.Id, a => a);
        if (snapshot.Links.Count == 0) throw new InvalidOperationException("NoLinks");
        var frame = await Gather(user, [], false, ct);
        return store.Update(user.Id, account =>
        {
            if (!account.Links.Select(l => l.Id).SequenceEqual(snapshot.Links.Select(l => l.Id))
                || account.Node != snapshot.Node || catalog.Owner(user.Id) == null)
                throw new InvalidOperationException("Changed");
            return catalog.Inspect(user, account, frame, true);
        });
    }

    internal object Invite(User user, string peer, string mode)
    {
        if (store.Peer(peer) == null || mode is not ("Merge" or "Future")) throw new InvalidOperationException("Invalid");
        catalog.Prepare(user, mode == "Merge");
        return store.Update(user.Id, account =>
        {
            if (account.Links.Any(l => l.Peer == peer)) throw new InvalidOperationException("Linked");
            account.Invites.RemoveAll(i => i.Peer == peer);
            var invite = new SyncInvite(peer, SyncStore.Secret(), mode, DateTimeOffset.UtcNow.AddMinutes(10));
            account.Invites.Add(invite);
            return new { invite.Code, invite.Expires, invite.Mode };
        });
    }

    internal async Task<object> Preview(User user, string peer, string code, string mode, CancellationToken ct)
    {
        if (store.Peer(peer) == null || code.Length != 43 || store.Read(user.Id, a => a.Links.Any(l => l.Peer == peer)))
            throw new InvalidOperationException("Invalid");
        var node = catalog.Prepare(user, mode == "Merge");
        var wire = new SyncWire(Guid.NewGuid(), SyncStore.Secret(), node, Code: code, MetadataOnly: mode == "Future");
        var claim = await Call(peer, "Claim", wire, ct);
        var offer = claim.Offer ?? throw new InvalidOperationException(claim.Error ?? "Invalid");
        var local = await Gather(user, [], offer.Mode == "Future", ct);
        if (local.Offline.Length > 0 || offer.Frame.Offline.Length > 0) throw new InvalidOperationException("Offline");
        if (offer.Node == node || offer.Mode != mode || local.Nodes.Union(offer.Frame.Nodes).Count() > 8)
            throw new InvalidOperationException("Invalid");
        var counts = await Compare(user, offer.Frame, [], ct);
        var remote = await Call(peer, "Plan", wire with { Code = null, Incoming = local }, ct);
        if (remote.Counts == null) throw new InvalidOperationException("Offline");
        var stamp = local.Stamp() + offer.Frame.Stamp();
        var plan = counts.Concat(remote.Counts).Distinct().ToArray();
        var draft = new SyncDraft(wire.Link, peer, wire.Token, offer.Node, offer.Mode, stamp, SyncPreview.Stamp(plan), offer.Expires);
        store.Update(user.Id, a =>
        {
            a.Drafts.RemoveAll(d => d.Peer == peer);
            a.Drafts.Add(draft);
            return true;
        });
        return new { draft.Id, draft.Mode, draft.Expires, Counts = plan.Select(c =>
            new { c.Server, c.Changes, c.Missing, c.Conflicts, c.Ambiguous }).ToArray() };
    }

    internal async Task Confirm(User user, Guid id, CancellationToken ct)
    {
        var account = store.Read(user.Id, a => a);
        var draft = account.Drafts.SingleOrDefault(d => d.Id == id && d.Expires > DateTimeOffset.UtcNow)
            ?? throw new InvalidOperationException("Expired");
        var local = await Gather(user, [], draft.Mode == "Future", ct);
        if (local.Offline.Length > 0 || !draft.Stamp.StartsWith(local.Stamp(), StringComparison.Ordinal))
            throw new InvalidOperationException("Changed");
        var recheck = await Call(draft.Peer, "Plan", new(id, draft.Token, account.Node, Incoming: local), ct);
        if (recheck.Frame == null || recheck.Counts == null || recheck.Frame.Offline.Length > 0
            || local.Stamp() + recheck.Frame.Stamp() != draft.Stamp) throw new InvalidOperationException("Changed");
        var review = await Compare(user, recheck.Frame, [], ct);
        if (SyncPreview.Stamp(review.Concat(recheck.Counts).Distinct()) != draft.Plan)
            throw new InvalidOperationException("Changed");
        var start = DateTimeOffset.UtcNow;
        var reply = await Call(draft.Peer, "Activate", new(id, draft.Token, account.Node, Stamp: draft.Stamp,
            Start: start, Incoming: local), ct);
        if (reply.Frame == null || local.Stamp() + reply.Frame.Stamp() != draft.Stamp)
            throw new InvalidOperationException(reply.Error ?? "Changed");
        var approved = local.Points.Concat(reply.Frame.Points).Select(p => p.Id).Distinct().ToArray();
        store.Update(user.Id, a =>
        {
            if (a.Node != account.Node || a.Drafts.RemoveAll(d => d.Id == id) != 1
                || a.Links.Any(l => l.Peer == draft.Peer)) throw new InvalidOperationException("Changed");
            var all = SyncFrame.Join([local, reply.Frame]);
            a.Links.Add(new(id, draft.Peer, draft.Token, draft.Other, start, approved,
                draft.Mode == "Merge" ? all.Nodes : null, all.Revisions));
            return true;
        });
        await Refresh(user, ct);
    }

    internal async Task<bool> Resolve(User user, Guid item, Guid choice, string version, CancellationToken ct)
    {
        var links = store.Read(user.Id, a => a.Links.Select(l => l.Id).ToArray());
        var frame = await Gather(user, [], false, ct);
        return store.Update(user.Id, a => links.SequenceEqual(a.Links.Select(l => l.Id))
            && catalog.Resolve(user, a, item, choice, version, frame));
    }

    internal async Task Disconnect(User user, Guid id, CancellationToken ct)
    {
        var account = store.Read(user.Id, a => a);
        var link = account.Links.FirstOrDefault(l => l.Id == id);
        if (link == null)
        {
            var draft = account.Drafts.FirstOrDefault(d => d.Id == id);
            store.Update(user.Id, a => a.Drafts.RemoveAll(d => d.Id == id));
            store.Cleanup(user.Id);
            if (draft != null) await Call(draft.Peer, "Cancel", new(id, draft.Token, account.Node), ct);
            return;
        }
        store.Unlink(user.Id, id);
        await Call(link.Peer, "Remove", new(link.Id, link.Token, account.Node), ct);
    }

    internal async Task<SyncReply> Receive(string peer, string action, SyncWire wire, CancellationToken ct)
    {
        if (wire.Token is not { Length: 43 } || wire.Link == Guid.Empty || wire.Node == Guid.Empty
            || wire.Visited?.Length > 8 || !Valid(wire.Incoming)) return new(Error: "Invalid");
        bool Pending(SyncInvite i) => i.Peer == peer && i.Expires > DateTimeOffset.UtcNow
            && (action == "Claim" ? i.ClaimedBy == null && (i.Mode == "Future") == wire.MetadataOnly && SyncStore.Equal(i.Code, wire.Code)
                : i.ClaimedBy == wire.Node && i.Link == wire.Link && SyncStore.Equal(i.Token, wire.Token));
        if (action is "Claim" or "Plan" or "Activate" or "Cancel")
        {
            var owner = store.Find(a => a.Invites.Any(Pending));
            if (owner == null || catalog.Owner(owner.Value) is not { } user) return new(Error: "Expired");
            var account = store.Read(user.Id, a => a);
            var invite = account.Invites.FirstOrDefault(Pending);
            if (invite == null) return new(Error: "Expired");
            if (action == "Cancel")
            {
                store.Update(user.Id, a => a.Invites.RemoveAll(i => Pending(i)));
                store.Cleanup(user.Id);
                return new();
            }
            if (action == "Claim")
            {
                store.Update(user.Id, a =>
                {
                    var index = a.Invites.FindIndex(Pending);
                    if (index < 0) throw new InvalidOperationException("Expired");
                    a.Invites[index] = invite with { ClaimedBy = wire.Node, Link = wire.Link, Token = wire.Token };
                    return true;
                });
                var frame = await Gather(user, [], invite.Mode == "Future", ct);
                return new(Offer: new(account.Node, frame, invite.Mode, invite.Expires));
            }
            if (wire.Incoming == null || !wire.Incoming.Nodes.Contains(wire.Node)
                || (invite.Mode == "Future" && wire.Incoming.Points.Length > 0)) return new(Error: "Invalid");
            var current = await Gather(user, [], invite.Mode == "Future", ct);
            if (action == "Plan") return new(Frame: current, Counts: await Compare(user, wire.Incoming, [], ct));
            if (current.Offline.Length > 0 || wire.Stamp != wire.Incoming.Stamp() + current.Stamp()
                || wire.Start == null || (DateTimeOffset.UtcNow - wire.Start.Value).Duration() > TimeSpan.FromMinutes(1))
                return new(Error: "Changed");
            store.Update(user.Id, a =>
            {
                if (a.Invites.RemoveAll(i => Pending(i)) != 1 || a.Links.Any(l => l.Peer == peer))
                    throw new InvalidOperationException("Changed");
                var all = SyncFrame.Join([current, wire.Incoming]);
                a.Links.Add(new(wire.Link, peer, wire.Token, wire.Node, wire.Start.Value,
                    all.Points.Select(p => p.Id).ToArray(), invite.Mode == "Merge" ? all.Nodes : null, all.Revisions));
                return true;
            });
            return new(Frame: current);
        }
        bool Matches(SyncLink l) => l.Peer == peer && l.Id == wire.Link && l.Other == wire.Node && SyncStore.Equal(l.Token, wire.Token);
        var target = store.Find(a => a.Links.Any(Matches));
        if (target == null) return new(Error: "Removed");
        if (action == "Remove") { store.Unlink(target.Value, wire.Link); return new(); }
        if (catalog.Owner(target.Value) is not { } local) return new(Error: "Offline");
        var edge = store.Read(target.Value, a => a.Links.FirstOrDefault(Matches));
        if (edge == null) return new(Error: "Removed");
        var path = wire.Visited ?? [];
        if (action == "Compare" && wire.Incoming != null)
            return new(Counts: await Compare(local, wire.Incoming.Filter(edge), path, ct));
        if (action != "Read") return new(Error: "Invalid");
        var snapshot = await Gather(local, path, wire.MetadataOnly, ct);
        return store.Read(target.Value, a => a.Links.Any(Matches)) ? new(Frame: snapshot.Filter(edge)) : new(Error: "Removed");
    }
}
