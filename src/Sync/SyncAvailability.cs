using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed partial class SyncEngine
{
    private readonly ManualSyncLimit _lookups = new(capacity: 12, refillSeconds: 1);

    internal async Task<AvailabilityReport> Availability(Guid owner, AvailabilityQuery query, CancellationToken ct)
    {
        if (!query.Valid()) throw new SeerrFault(400, "InvalidInput");
        if (!_lookups.TryStart(owner)) throw new SeerrFault(429, "Busy");
        var user = Catalog.LocalOwner(owner) ?? throw new SeerrFault(403, "Forbidden");
        var reply = await LookupSites(user, query, [], null, SyncWalk.Budget, ct);
        if (reply.Sites == null) throw new SeerrFault(409, "AvailabilityChanged");
        return new(reply.Sites);
    }

    private async Task<SyncReply> LookupSites(User user, AvailabilityQuery query, Guid[] visited,
        SyncLink? incoming, int budget, CancellationToken ct)
    {
        var account = Store.Read(user.Id, a => a);
        if (visited.Contains(account.Node) || incoming != null &&
            (!account.Links.Any(l => l.Id == incoming.Id && l.Policy == incoming.Policy) || !_lookups.TryStart(user.Id)))
            return new(Error: "Unavailable");
        var local = incoming == null;
        var name = Store.Config.Enabled ? Store.Config.Name : "Local";
        var asks = Store.Config.Enabled && (local || incoming!.Policy.Relay);
        var relay = asks && Catalog.Owner(user.Id) != null;
        var links = account.Links.Where(l => relay && l.Policy.CanAsk(query.Mask)).ToArray();
        var walk = new SyncWalk(account.Node, visited, links.Select(l => l.Other), budget);
        var sites = new List<AvailableSite>();
        ct.ThrowIfCancellationRequested();
        try { sites.Add(Catalog.Lookup(user, query, name, incoming?.Policy.Exclude) with { Local = local }); }
        catch (Exception) when (!ct.IsCancellationRequested) { sites.Add(new(name, "Unknown", local)); }

        // The links of this account are in a file that could not be read. Nobody has asked the other servers.
        if (local && Store.Unavailable(user.Id)) sites.Add(new(name + " (vínculos)", "Unknown"));

        // This account may not use its links now, for example without remote access. Nobody has asked them either.
        if (local && asks && !relay)
            sites.AddRange(account.Links.Where(l => l.Policy.CanAsk(query.Mask)).Select(l => l.Peer)
                .Concat(account.Jellyfin.Where(c => c.Rules.CanAsk(query.Mask)).Select(c => c.Server)).Select(s => new AvailableSite(s, "Unknown")));

        // Do not even transmit a title identifier until the other account permits this lookup. All are asked at once
        // and in half of the time, so that one that does not answer leaves time for the others.
        var direct = links.Where(l => walk.Targets.Contains(l.Other)).ToArray();
        var permissions = await Task.WhenAll(direct.Select(l => WalkCall(walk, l.Peer, "Linked",
            new(l.Id, l.Token, account.Node, Wanted: query.Mask, Forwarded: !local), ct, 2)));
        // The rules of another route may allow what a direct link denies.
        foreach (var (link, permission) in direct.Zip(permissions))
            if (permission is { Error: null, Availability: false }) walk.Release(link.Other);

        foreach (var (link, permission) in direct.Zip(permissions))
        {
            if (permission is { Error: null, Availability: false }) continue;
            if (permission.Error != null || !walk.TryVisit(link.Other, out var path)) { sites.Add(new(link.Peer, "Unknown")); continue; }
            if (!Current()) return new(Error: "Changed");
            var reply = await WalkCall(walk, link.Peer, "Availability", new(link.Id, link.Token, account.Node, path,
                Wanted: query.Mask, Forwarded: !local, Lookup: query), ct);
            if (reply.Error != null || reply.Sites is not { Length: > 0 and <= 128 } rows ||
                rows.Any(s => s == null || !s.Valid(query)) || rows[0].Server != link.Peer ||
                reply.Seen is not { Length: > 0 and <= 8 } seen || !seen.Contains(link.Other))
            {
                sites.Add(new(link.Peer, "Unknown"));
                continue;
            }
            walk.Include(seen);
            sites.AddRange(rows);
        }

        foreach (var plain in account.Jellyfin.Where(c => relay && c.Rules.CanAsk(query.Mask) && (local || c.Rules.Forward)))
        {
            if (!Current()) return new(Error: "Changed");
            if (walk.ChildBudget == 0) { sites.Add(new(plain.Server, "Unknown")); continue; }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Math.Min(4000, walk.ChildBudget));
            try { sites.Add(await Compat.Lookup(user.Id, plain, query, timeout.Token)); }
            catch (Exception) when (!ct.IsCancellationRequested) { sites.Add(new(plain.Server, "Unknown")); }
        }
        ct.ThrowIfCancellationRequested();
        return Current() ? new(Seen: walk.Reached, Sites: sites.ToArray()) : new(Error: "Changed");

        bool Current() => (local && (!relay || (account.Links.Count == 0 && account.Jellyfin.Count == 0))) ||
            (Catalog.Owner(user.Id) != null && Store.Read(user.Id, a => a.Node == account.Node &&
                a.PolicyRevision == account.PolicyRevision && a.Links.Select(l => l.Id).SequenceEqual(account.Links.Select(l => l.Id))));
    }
}

internal sealed partial class SyncLibrary
{
    internal User? LocalOwner(Guid owner) => users.GetUserById(owner);

    internal AvailableSite Lookup(User user, AvailabilityQuery query, string server, Guid[]? exclude)
    {
        using var db = database.CreateDbContext();
        var values = query.Ids.Values.ToArray();
        var ids = db.Set<BaseItemProvider>().AsNoTracking().Where(p => values.Contains(p.ProviderValue))
            .Select(p => p.ItemId).Distinct().Take(5001).ToArray();
        if (ids.Length > 5000) return new(server, "Unknown");
        bool Included(BaseItem item) => exclude is not { Length: > 0 } ||
            !library.GetCollectionFolders(item).Any(f => exclude.Contains(f.Id));
        var catalog = Catalog(user);
        var titles = catalog.Visible(ids).Values.Where(i => (query.Type == "Movie" ? i is Movie : i is Series) && Included(i)).ToArray();
        var matches = titles.Where(i => query.Matches(Recommendations.ExternalIds(i.ProviderIds))).ToArray();
        IEnumerable<BaseItem> videos = matches;
        if (query.Type == "Series" && matches.Length > 0)
        {
            var parents = matches.Select(s => s.Id).ToArray();
            var children = db.Set<BaseItemEntity>().AsNoTracking()
                .Where(e => e.SeriesId != null && parents.Contains(e.SeriesId.Value))
                .Select(e => e.Id).Take(10001).ToArray();
            if (children.Length > 10000) return new(server, "Unknown");
            videos = catalog.Visible(children).Values.OfType<Episode>()
                .Where(e => parents.Contains(e.SeriesId) && Included(e) && (e.ParentIndexNumber == null || query.Includes(e.ParentIndexNumber)));
        }

        // Other versions of a title may have another quality, or be in a library this account cannot see.
        IEnumerable<BaseItem> Versions(BaseItem item) => item is Video video
            ? video.GetAllVersions().Where(v => v.Id == item.Id || (v.IsVisibleStandalone(user) && Included(v))) : [item];
        return AvailableSite.Describe(server, query.Type, videos.SelectMany(Versions, (main, i) =>
        {
            var ep = main as Episode;
            var stream = i.GetMediaStreams().FirstOrDefault(s => s.Type == MediaStreamType.Video && !s.IsExternal);
            var quality = AvailableSite.Quality(stream?.Width, stream?.Height, stream?.VideoRange.ToString() == "HDR");
            return new AvailableVideo(quality, ep?.ParentIndexNumber, ep?.IndexNumber, ep?.IndexNumberEnd, i.RunTimeTicks > 0);
        }), titles.Any(i => query.Doubtful(Recommendations.ExternalIds(i.ProviderIds))));
    }
}
