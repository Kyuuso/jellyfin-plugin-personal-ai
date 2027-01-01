using System.Collections.Concurrent;
using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// Links the accounts of the same person on two servers without a code, when both administrators allow it.
internal sealed partial class SyncEngine
{
    // As a link made with a code, and the activity may go on to the Trakt that both accounts have in common.
    private static readonly LinkRules Alike = new(Services: 1);
    private static readonly TimeSpan Later = TimeSpan.FromMinutes(10), Soon = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<(Guid Owner, string Peer), (string State, DateTimeOffset Next)> _matches = new();
    // The accounts that are asking now. Both servers can start at the same time, and two links would leave each with its own.
    private readonly HashSet<(Guid Owner, string Peer)> _asking = [];

    // How the last attempt ended. Null before the first one.
    internal string? Matching(Guid owner, string peer) => _matches.TryGetValue((owner, peer), out var last) ? last.State : null;

    // Something has changed, so the next cycle does not wait.
    internal void Rematch(Guid? owner = null)
    {
        foreach (var key in _matches.Keys)
            if (owner == null || key.Owner == owner) _matches.TryRemove(key, out _);
    }

    internal async Task Match(CancellationToken ct)
    {
        var config = store.Config;
        foreach (var owner in store.Owners())
        {
            var account = store.Read(owner, a => a);
            // A server that was removed and comes back is another start.
            if (account.Declined.Any(name => store.Peer(name) == null))
                store.UpdateExisting(owner, a => a.Declined.RemoveAll(name => store.Peer(name) == null));
            if (account.Proposed.Any(p => store.Peer(p.Peer) == null))
                store.UpdateExisting(owner, a => a.Proposed.RemoveAll(p => store.Peer(p.Peer) == null));
            if (account.Identity == null || catalog.Owner(owner) is not { } user) continue;
            foreach (var peer in (config.Peers ?? []).Where(p => p.Match))
            {
                ct.ThrowIfCancellationRequested();
                if (_matches.TryGetValue((owner, peer.Name), out var last) && last.Next > DateTimeOffset.UtcNow) continue;
                string state;
                try { state = await Match(user, peer, ct).ConfigureAwait(false); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("Personal Sync could not link an account by itself ({Kind})", ex.GetType().Name);
                    state = "Failed";
                }
                _matches[(owner, peer.Name)] = (state, DateTimeOffset.UtcNow + (state is "Failed" or "Busy" ? Soon : Later));
            }
        }
    }

    // Something of the user, or of the other server, is already on its way.
    private static bool Meeting(SyncAccount a, string peer) => a.Drafts.Any(d => d.Peer == peer && d.Expires > DateTimeOffset.UtcNow)
        || a.Invites.Any(i => i.Peer == peer && i.Expires > DateTimeOffset.UtcNow);

    private int Alikes(string id) => store.Owners().Count(o => store.Read(o, a => a.Identity?.Id == id));

    private async Task<string> Match(User user, SyncPeer peer, CancellationToken ct)
    {
        var key = (user.Id, peer.Name);
        SyncAccount account;
        lock (_asking)
        {
            account = store.Read(user.Id, a => a);
            if (account.Links.Any(l => l.Peer == peer.Name)) return "Linked";
            if (account.Declined.Contains(peer.Name)) return "Declined";
            if (Meeting(account, peer.Name)) return "Busy";
            if (!_asking.Add(key)) return "Busy";
        }
        try
        {
            if (account.Identity is not { } me || !Channels.TryGetValue(peer.Name, out var channel)) return "Failed";
            if (Alikes(me.Id) > 1) return "Ambiguous";
            var wire = new SyncWire(Guid.NewGuid(), SyncStore.Secret(), account.Node, Wanted: Alike.Receive, Match: channel.Mark(me.Id));
            var answer = await Call(peer.Name, "Match", wire, ct).ConfigureAwait(false);
            if (answer.Error != null || answer.Expires == null) return answer.Error is "Off" or "Old" or "Unknown" or "Ambiguous" or "Declined" or "Linked" or "Busy" or "Offline"
                ? answer.Error : "Failed";
            // Nothing is read from the history before the other server has recognized the account.
            var node = catalog.Prepare(user, true);
            var limit = DateTimeOffset.UtcNow.AddMinutes(10);
            store.Update(user.Id, a =>
            {
                if (a.Node != node || node != wire.Node || a.Identity != me || a.Declined.Contains(peer.Name) || a.Links.Any(l => l.Peer == peer.Name) || Meeting(a, peer.Name))
                    throw new InvalidOperationException("Changed");
                a.Drafts.Add(new(wire.Link, peer.Name, wire.Token, Guid.Empty, "Merge", "", "", answer.Expires.Value < limit ? answer.Expires.Value : limit, Alike, Awaiting: true, Auto: true));
                return true;
            });
            catalog.Prepare(user, true);
            var linked = false;
            try
            {
                var plan = JsonSerializer.SerializeToElement(await Review(user, wire.Link, ct).ConfigureAwait(false));
                if (plan.TryGetProperty("Partial", out _))
                    return plan.GetProperty("Offline").EnumerateArray().Any(o => o.GetString() == SyncFrame.TooLarge(peer.Name) || o.GetString() == SyncFrame.TooLarge(store.Config.Name)) ? "TooLarge" : "Offline";
                await Confirm(user, wire.Link, ct).ConfigureAwait(false);
                linked = true;
                return "Linked";
            }
            finally
            {
                // One that may have been activated there is recovered by the polls.
                if (!linked && store.Read(user.Id, a => a.Drafts.Any(d => d.Id == wire.Link && d.Prepared == null)))
                    await Disconnect(user.Id, wire.Link, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_asking) _asking.Remove(key);
            store.Tidy(user.Id);
        }
    }

    // The other server asks whether somebody here is the same person. It proves nothing else about them.
    private SyncReply Recognize(string name, SyncWire wire)
    {
        if (store.Peer(name) is not { Match: true } peer) return new(Error: "Off");
        // Only whether it is allowed here.
        if (wire.Match == null) return new(Error: "Ready");
        if (wire.Match.Length != 43 || !Channels.TryGetValue(name, out var channel)) return new(Error: "Invalid");
        var same = store.Owners().Where(o => store.Read(o, a => a.Identity) is { } known && SyncStore.Equal(channel.Mark(known.Id), wire.Match)).ToArray();
        if (same.Length != 1) return new(Error: same.Length == 0 ? "Unknown" : "Ambiguous");
        if (catalog.Owner(same[0]) is not { } user) return new(Error: "Unknown");
        lock (_asking)
        {
            var account = store.Read(user.Id, a => a);
            if (account.Links.Any(l => l.Peer == name)) return new(Error: "Linked");
            if (account.Declined.Contains(name)) return new(Error: "Declined");
            // Both know these two names, so they agree on who goes on.
            if (_asking.Contains((user.Id, name)) && string.CompareOrdinal(peer.Local(store.Config), name) < 0) return new(Error: "Busy");
            if (account.Drafts.Any(d => d.Peer == name) || account.Invites.Any(i => i.Peer == name && !i.Auto)) return new(Error: "Busy");
            var node = catalog.Prepare(user, true);
            var expires = DateTimeOffset.UtcNow.AddMinutes(10);
            store.Update(user.Id, a =>
            {
                if (a.Node != node || a.Identity != account.Identity) throw new InvalidOperationException("Changed");
                a.Invites.RemoveAll(i => i.Peer == name);
                a.Invites.Add(new(name, SyncStore.Secret(), "Merge", expires, wire.Node, wire.Token, wire.Link, Alike, wire.Wanted, Approved: true, Auto: true));
                return true;
            });
            catalog.Prepare(user, true);
            return new(Expires: expires);
        }
    }

    private static Guid[] Theirs(SyncFrame there, SyncFrame here) => [.. there.Points.Select(p => p.Id).Except(here.Points.Select(p => p.Id))];

    // Whether the other server allows it too.
    internal async Task<string> Allows(string name, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try { return (await Call(name, "Match", new(Guid.NewGuid(), SyncStore.Secret(), Guid.NewGuid()), limit.Token).ConfigureAwait(false)).Error ?? "Failed"; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "Offline"; }
    }

    // The user removed this link, so it must not come back by itself or through the administrators.
    internal void Decline(Guid owner, Guid link) => store.UpdateExisting(owner, a =>
    {
        if (a.Links.Find(l => l.Id == link)?.Peer is not { } peer || a.Declined.Contains(peer)) return false;
        a.Declined.Add(peer);
        return true;
    });

    internal void Accept(Guid owner, string peer)
    {
        store.UpdateExisting(owner, a => a.Declined.Remove(peer));
        store.Tidy(owner);
        Rematch(owner);
    }
}
