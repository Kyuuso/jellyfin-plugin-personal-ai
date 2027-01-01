using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// Links accounts for the people who will not do it: one administrator proposes some of its users, and the other one says who
// each of them is there. Neither can do it alone, and each only sees the names that the other one has chosen.
internal sealed partial class SyncEngine
{
    private static readonly TimeSpan Standing = TimeSpan.FromDays(30);
    private const int MaxProposed = 100;

    private static bool Open(SyncProposal p, string peer) => p.Peer == peer && p.Expires > DateTimeOffset.UtcNow;
    private static bool Named(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 128 && !name.Any(char.IsControl);

    // The users of this server, for its administrator.
    internal sealed record Person(Guid Id, string Name, string? State, string? Who, Guid? Undo, string? With, DateTimeOffset? Since);
    internal Person[] People(string peer) => [.. catalog.People().Select(u => store.Read(u.Id, a =>
        store.Kept.Last(u.Id, peer) is var kept ? new Person(u.Id, u.Username, a.Links.Any(l => l.Peer == peer) ? "Linked" : a.Declined.Contains(peer) ? "Refused" : store.Unavailable(u.Id) || catalog.Owner(u.Id) == null ? "Unable"
            : a.Proposed.Any(p => Open(p, peer)) ? "Proposed" : null, a.Links.Find(l => l.Peer == peer)?.Admin, kept?.Link, kept?.Who, kept?.At) : null!))];

    // Exactly these users are proposed from now on. Those who are linked, or do not want to be, are left alone.
    internal void Propose(string peer, Guid[] users)
    {
        if (store.Peer(peer) == null) throw new SetupException("Gone");
        var people = People(peer);
        if (people.Count(p => users.Contains(p.Id) && p.State is null or "Proposed") > MaxProposed) throw new SetupException("Many");
        foreach (var person in people)
        {
            var (id, state) = (person.Id, person.State);
            if (users.Contains(id) && state == null)
                store.Update(id, a =>
                {
                    a.Proposed.RemoveAll(p => p.Peer == peer);
                    a.Proposed.Add(new(peer, SyncStore.Secret(), DateTimeOffset.UtcNow + Standing));
                    return true;
                });
            else if (!users.Contains(id) && state == "Proposed") Withdraw(id, peer);
        }
    }

    // Also what the other administrator is looking at, so that it cannot be confirmed any more.
    private void Withdraw(Guid owner, string peer)
    {
        store.UpdateExisting(owner, a => a.Proposed.RemoveAll(p => p.Peer == peer) + a.Invites.RemoveAll(i => i.Peer == peer && i is { Auto: true, Claimant: not null }));
        store.Tidy(owner);
    }

    // Another server could take the name of one that was removed.
    internal void Withdraw(string peer)
    {
        foreach (var owner in store.Owners())
            if (store.Read(owner, a => a.Proposed.Any(p => p.Peer == peer))) Withdraw(owner, peer);
    }

    // What the other administrator proposes.
    internal async Task<(string State, SyncProposed[] List)> Proposals(string name, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try
        {
            var answer = await Call(name, "Offers", new(Guid.NewGuid(), SyncStore.Secret(), Guid.NewGuid()), limit.Token).ConfigureAwait(false);
            return answer.Error != null || answer.Proposed == null ? (answer.Error ?? "Failed", [])
                : ("Ready", [.. answer.Proposed.Where(p => p is { Id.Length: 43 } && Named(p.Name)).Take(MaxProposed)]);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ("Offline", []); }
    }

    private SyncReply Offers(string name) => new(Proposed: [.. store.Owners().Select(o => (User: catalog.Owner(o), Account: store.Read(o, a => a)))
        .Where(o => o.User != null && o.Account.Links.All(l => l.Peer != name) && !o.Account.Declined.Contains(name))
        .SelectMany(o => o.Account.Proposed.Where(p => Open(p, name)).Select(p => new SyncProposed(p.Id, o.User!.Username))).OrderBy(p => p.Name).Take(MaxProposed)]);

    // The other administrator has chosen who a proposed user is there. It is only linked when that one confirms.
    private SyncReply Take(string name, SyncWire wire)
    {
        if (!Named(wire.Claimant) || wire.MetadataOnly) return new(Error: "Invalid");
        bool Mine(SyncProposal p) => Open(p, name) && SyncStore.Equal(p.Id, wire.Code);
        if (store.Find(a => a.Proposed.Any(Mine)) is not { } owner || catalog.Owner(owner) is not { } user) return new(Error: "Expired");
        lock (_asking)
        {
            var account = store.Read(owner, a => a);
            if (account.Links.Any(l => l.Peer == name)) return new(Error: "Linked");
            if (account.Declined.Contains(name)) return new(Error: "Declined");
            if (_asking.Contains((owner, name)) || account.Drafts.Any(d => d.Peer == name) || account.Invites.Any(i => i.Peer == name && !i.Auto)) return new(Error: "Busy");
            var node = catalog.Prepare(user, true);
            var expires = DateTimeOffset.UtcNow.AddMinutes(10);
            store.Update(owner, a =>
            {
                if (a.Node != node || !a.Proposed.Any(Mine)) throw new InvalidOperationException("Changed");
                a.Invites.RemoveAll(i => i.Peer == name);
                a.Invites.Add(new(name, SyncStore.Secret(), "Merge", expires, wire.Node, wire.Token, wire.Link, new(), wire.Wanted, wire.Claimant, Approved: true, Auto: true));
                return true;
            });
            catalog.Prepare(user, true);
            return new(Expires: expires, Proposed: [new(wire.Code!, user.Username)]);
        }
    }

    // What would change if this user is the one proposed there. Nothing is linked yet.
    internal async Task<object> Weigh(string name, string? proposal, Guid owner, CancellationToken ct)
    {
        if (store.Peer(name) == null) throw new SetupException("Gone");
        if (store.Unavailable(owner) || catalog.Owner(owner) is not { } user) throw new SetupException("Unable");
        var (key, link) = ((owner, name), Guid.Empty);
        SyncDraft[] before;
        lock (_asking)
        {
            var account = store.Read(owner, a => a);
            if (account.Links.Any(l => l.Peer == name)) throw new SetupException("LinkedHere");
            if (account.Declined.Contains(name)) throw new SetupException("RefusedHere");
            before = [.. account.Drafts.Where(d => d is { Admin: not null, Prepared: null } && d.Peer == name)];
            if (Meeting(account with { Drafts = [.. account.Drafts.Except(before)] }, name) || !_asking.Add(key)) throw new SetupException("Busy");
        }
        try
        {
            foreach (var draft in before) await Disconnect(owner, draft.Id, ct).ConfigureAwait(false);
            var node = store.Update(owner, a => a.Node);
            var rules = new LinkRules();
            var wire = new SyncWire(Guid.NewGuid(), SyncStore.Secret(), node, Code: proposal, Wanted: rules.Receive, Claimant: user.Username);
            var answer = await Call(name, "Take", wire, ct).ConfigureAwait(false);
            if (answer.Error != null || answer.Expires == null || answer.Proposed is not [{ Name: var who }] || !Named(who))
                throw new SetupException(answer.Error switch { "Old" => "OldLink", "Expired" => "Withdrawn", "Linked" => "LinkedThere", "Declined" => "RefusedThere", "Busy" => "Busy", _ => "NoLink" });
            link = wire.Link;
            if (catalog.Prepare(user, true) != node) throw new SetupException("Retry");
            var limit = DateTimeOffset.UtcNow.AddMinutes(10);
            store.Update(owner, a =>
            {
                if (a.Node != node || a.Declined.Contains(name) || a.Links.Any(l => l.Peer == name) || Meeting(a, name)) throw new InvalidOperationException("Changed");
                a.Drafts.Add(new(link, name, wire.Token, Guid.Empty, "Merge", "", "", answer.Expires.Value < limit ? answer.Expires.Value : limit, rules, Awaiting: true, Auto: true, Admin: who));
                return true;
            });
            catalog.Prepare(user, true);
            var plan = JsonSerializer.SerializeToElement(await Review(user, link, ct).ConfigureAwait(false));
            if (plan.TryGetProperty("Partial", out _))
                throw new SetupException(plan.GetProperty("Offline").EnumerateArray().Any(o => o.GetString() == SyncFrame.TooLarge(name) || o.GetString() == SyncFrame.TooLarge(store.Config.Name)) ? "TooLarge" : "NoLink");
            var result = new { Id = link, Name = user.Username, Who = who, Counts = plan.GetProperty("Counts") };
            link = Guid.Empty;
            return result;
        }
        catch (InvalidOperationException) { throw new SetupException("Retry"); }
        finally
        {
            if (link != Guid.Empty) await Disconnect(owner, link, CancellationToken.None).ConfigureAwait(false);
            lock (_asking) _asking.Remove(key);
            store.Tidy(owner);
        }
    }

    // Only what an administrator has started. What the person has on its way is theirs to confirm.
    private bool Weighed(Guid owner, Guid id) => store.Read(owner, a => a.Drafts.Any(d => d.Id == id && d.Admin != null));

    internal async Task Bind(Guid owner, Guid id, CancellationToken ct)
    {
        if (catalog.Owner(owner) is not { } user) throw new SetupException("Unable");
        if (!Weighed(owner, id)) throw new SetupException("Retry");
        try { await Confirm(user, id, ct).ConfigureAwait(false); }
        catch (InvalidOperationException)
        {
            var account = store.Read(owner, a => a);
            // It is linked, and only the first exchange is missing.
            if (account.Links.Any(l => l.Id == id)) return;
            throw new SetupException(account.Drafts.Any(d => d.Id == id && d.Prepared != null) ? "Linking" : "Retry");
        }
    }

    // It was another person. The link ends on both servers, and each administrator gives their own user back what they had.
    internal async Task<(int Restored, int Left)> Undo(Guid owner, Guid link, CancellationToken ct)
    {
        if (store.Unavailable(owner) || catalog.LocalOwner(owner) is not { } user) throw new SetupException("Unable");
        if (!store.Kept.Has(owner, link)) throw new SetupException("Lost");
        // These would bring the same titles again.
        if (store.Read(owner, a => a.Links.Any(l => l.Id != link) || a.Jellyfin.Count > 0)) throw new SetupException("Others");
        if (catalog.Watching(user)) throw new SetupException("Watching");
        await Disconnect(owner, link, ct).ConfigureAwait(false);
        if (!store.Kept.Closed(owner, link)) throw new SetupException(store.Kept.Has(owner, link) ? "Retry" : "Lost");
        try
        {
            var result = catalog.Restore(user, store.Kept.Read(owner, link));
            store.Kept.Remove(owner, link);
            return result;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException) { throw new SetupException("Lost"); }
    }

    internal async Task Drop(Guid owner, Guid id, CancellationToken ct)
    {
        if (Weighed(owner, id) && store.Read(owner, a => a.Drafts.Any(d => d.Id == id && d.Prepared == null))) await Disconnect(owner, id, ct).ConfigureAwait(false);
    }
}
