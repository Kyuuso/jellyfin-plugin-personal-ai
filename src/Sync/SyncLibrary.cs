using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed partial class SyncLibrary(IUserManager users, ILibraryManager library, IUserDataManager data,
    ISessionManager sessions, IDbContextFactory<JellyfinDbContext> database, SyncStore store)
{
    internal User? Owner(Guid id)
    {
        var user = users.GetUserById(id);
        return user == null || user.HasPermission(PermissionKind.IsDisabled) || !user.IsParentalScheduleAllowed()
            || !user.HasPermission(PermissionKind.EnableAllDevices) || !user.HasPermission(PermissionKind.EnableRemoteAccess)
            ? null : user;
    }

    private static MediaKey? Describe(BaseItem item) => item.RunTimeTicks is > 0 ? Identify(item) : null;

    // Also for a title whose duration is unknown, such as a .strm file. It cannot be synchronized, but it can be excluded.
    private static MediaKey? Identify(BaseItem item)
    {
        if (item is not (Movie or Episode)) return null;
        var ep = item as Episode;
        var ids = Recommendations.ExternalIds(item.ProviderIds) ?? [];
        var showIds = Recommendations.ExternalIds(ep?.Series?.ProviderIds);
        var key = new MediaKey(ep == null ? "Movie" : "Episode", ids, showIds, ep?.ParentIndexNumber,
            ep?.IndexNumber, item.RunTimeTicks ?? 0, Edition(item), MediaKey.LastOf(ep?.IndexNumber, ep?.IndexNumberEnd));
        return key.Keys().Any() ? key : null;
    }

    // Jellyfin can group several files of one title as versions, each with its own progress.
    // Sync treats them as one title, the main version. For a user who cannot see it, the first of the others, which Jellyfin
    // shows when they are in another library. Different cuts do not share progress.
    private BaseItem? Main(BaseItem item, User user)
    {
        if (item is not Video { PrimaryVersionId: { } id } version) return item;
        var main = library.GetItemById(id) is { } first && first.IsVisibleStandalone(user) ? first
            : Catalog(user).Visible([.. version.GetAllVersions().Select(v => v.Id)]).Values.MinBy(v => v.Id);
        return main != null && SameCut(main, item) ? main : null;
    }

    // Those of these titles that stand for themselves and their other versions. See Main.
    private HashSet<Guid> Whole(User user, IEnumerable<BaseItem> items) => items.GroupBy(ImportCatalog.Group)
        .Select(g => g.Any(i => i.Id == g.Key) || library.GetItemById(g.Key)?.IsVisibleStandalone(user) == true ? g.Key : g.Min(i => i.Id)).ToHashSet();

    // The version of each title that was played last, among those of the same cut. Jellyfin looks for it from the main one,
    // and among all.
    private Dictionary<Guid, VersionResumeData> Latest(User user, BaseItem[] items)
    {
        var latest = data.GetResumeUserDataBatch(items, user).ToDictionary();
        foreach (var item in items.OfType<Video>())
        {
            var apart = item.PrimaryVersionId != null;
            if (latest.TryGetValue(item.Id, out var last) ? last.VersionId == item.Id || (library.GetItemById(last.VersionId) is { } file && SameCut(item, file)) : !apart) continue;
            var versions = item.GetAllVersions().Where(v => SameCut(item, v) && (!apart || v.IsVisibleStandalone(user))).ToArray();
            var states = data.GetUserDataBatch(versions, user);
            latest.Remove(item.Id);
            if (versions.Where(v => states.TryGetValue(v.Id, out var s) && (s.Played || s.PlaybackPositionTicks > 0))
                .MaxBy(v => states[v.Id].LastPlayedDate ?? DateTime.MinValue) is { } version) latest[item.Id] = new(version.Id, states[version.Id]);
        }
        return latest;
    }

    private static string Edition(BaseItem item)
    {
        // The file of an episode usually starts with the name of its series.
        var show = (item as Episode)?.Series;
        return MediaKey.EditionOf(item.Path, item.Name, item.OriginalTitle, show?.Name, show?.OriginalTitle);
    }

    private static bool SameCut(BaseItem a, BaseItem b) =>
        MediaKey.SameCut(Edition(a), a.RunTimeTicks ?? 0, Edition(b), b.RunTimeTicks ?? 0);

    // Like Jellyfin, show the progress of the version played last, unless the main one already holds the known state.
    private Dictionary<Guid, UserItemData> Shown(User user, SyncAccount account, BaseItem[] items, Dictionary<Guid, UserItemData> own)
    {
        var shown = new Dictionary<Guid, UserItemData>(own);
        var versions = Latest(user, items);
        foreach (var item in items)
        {
            if (!versions.TryGetValue(item.Id, out var last) || last.VersionId == item.Id || !own.TryGetValue(item.Id, out var state)) continue;
            var known = account.Known(item.Id, Describe(item));
            if (known == null || !Same(known, state)) shown[item.Id] = last.UserData;
        }
        return shown;
    }

    private static bool Same(ProgressPoint p, UserItemData d) =>
        p.Played == d.Played && (d.Played || p.Position == d.PlaybackPositionTicks);

    internal void Observe(UserDataSaveEventArgs args)
    {
        if (args.SaveReason is not (UserDataSaveReason.PlaybackFinished or UserDataSaveReason.PlaybackProgress
            or UserDataSaveReason.TogglePlayed or UserDataSaveReason.UpdateUserData or UserDataSaveReason.PlaybackStart
            or UserDataSaveReason.Import)) return;
        // Other plugins import too. What this one writes is already known.
        if (args.SaveReason == UserDataSaveReason.Import && store.Applying(args.UserId)) return;
        if (!store.Read(args.UserId, a => a.Recording)) return;
        // An account that cannot exchange now, for example without remote access, shares this when it can again.
        if (LocalOwner(args.UserId) is not { } user || Main(args.Item, user) is not { } item || !item.IsVisibleStandalone(user)) return;
        var empty = args.UserData is { Played: false, PlaybackPositionTicks: 0 };
        // Like Jellyfin, the version played last counts. Rating another one brings neither its old progress nor an empty one.
        if ((empty ? args.SaveReason != UserDataSaveReason.TogglePlayed : args.SaveReason is UserDataSaveReason.UpdateUserData or UserDataSaveReason.Import)
            && Latest(user, [item]).TryGetValue(item.Id, out var last) && last.VersionId != args.Item.Id) return;
        if (args.SaveReason == UserDataSaveReason.PlaybackProgress) store.Progress(user.Id, Save);
        else store.Record(user.Id, Save);

        bool Save(SyncAccount account) => account.Observe(item.Id, Describe(item), Playback(args.UserData), args.SaveReason switch
        {
            UserDataSaveReason.TogglePlayed => LocalChange.Mark,
            UserDataSaveReason.UpdateUserData => LocalChange.Edit,
            UserDataSaveReason.PlaybackStart => LocalChange.Start,
            UserDataSaveReason.Import => LocalChange.Import,
            _ => LocalChange.Playback
        });
    }

    private ImportCatalog Catalog(User user) => new(library, data, database, user);

    internal (ImportRow[] Rows, int Skipped) Review(User user, ProviderRow[] entries, Guid[] excluded)
    {
        var catalog = Catalog(user);
        var source = entries.DistinctBy(e => e.Kind + "/" + string.Join("/", e.Ids.OrderBy(p => p.Key))).ToArray();
        if (source.Length == 0) return ([], 0);
        var matches = catalog.Resolve(source.Select(e => new ImportInput(e.Kind, ProviderIds: e.Ids)).ToArray(), false, partial: true).Results;
        var series = matches.Where(m => m.Id != null && source[m.Index] is { Kind: "Series", Score: null })
            .GroupBy(m => Guid.Parse(m.Id!)).ToDictionary(g => g.Key, g => g.Max(m => source[m.Index].Episodes));
        IEnumerable<Guid> EpisodeIds()
        {
            if (series.Count == 0) yield break;
            using var db = database.CreateDbContext();
            var parents = series.Keys.ToArray();
            var children = db.Set<BaseItemEntity>().AsNoTracking()
                .Where(e => e.SeriesId != null && parents.Contains(e.SeriesId.Value));
            // Keep the per-series safety limit without dropping other series on the same page.
            var allowed = children.GroupBy(e => e.SeriesId).Where(g => g.Count() <= 5000).Select(g => g.Key).ToArray();
            var candidates = children.Where(e => allowed.Contains(e.SeriesId) && e.Type == typeof(Episode).FullName
                && e.ParentIndexNumber == 1 && e.IndexNumber > 0).Select(e => new { e.Id, e.SeriesId, e.IndexNumber });
            foreach (var e in candidates)
                if (e.IndexNumber <= series[e.SeriesId!.Value]) yield return e.Id;
        }
        var episodes = ProviderImport.Episodes(EpisodeIds(), ids => catalog.Visible(ids).Values.OfType<Episode>()
            .Where(e => e.ParentIndexNumber == 1 && e.IndexNumber is > 0)
            .Select(e => (e.SeriesId, MediaKey.LastOf(e.IndexNumber, e.IndexNumberEnd) ?? e.IndexNumber!.Value, e.Id)));
        var inputs = new List<(Guid Id, string Type, double? Rating)>();
        int skipped = 0;
        foreach (var m in matches)
        {
            if (m.Id == null) { skipped++; continue; }
            var entry = source[m.Index];
            if (entry.Kind == "Series" && !entry.Score.HasValue)
            {
                var before = inputs.Count;
                foreach (var ep in episodes[Guid.Parse(m.Id)].TakeWhile(e => e.Number <= entry.Episodes))
                    inputs.Add((ep.Id, "Episode", null));
                if (before == inputs.Count) skipped++;
            }
            else inputs.Add((Guid.Parse(m.Id), entry.Kind, entry.Score));
        }
        var changed = ProviderImport.Changes(inputs, chunk => catalog.Resolve(chunk, true).Rows, id => excluded.Length == 0 ||
            (library.GetItemById(id) is { } item && !Excluded(item, excluded)));
        return (changed, skipped + inputs.Count - changed.Length);
    }

    internal Dictionary<Guid, string> Folders(User user) => library.GetUserRootFolder().GetChildren(user, true)
        .OfType<Folder>().DistinctBy(f => f.Id).ToDictionary(f => f.Id, f => f.Name);

    // An administrator may have renamed an excluded library, which gives it another ID.
    internal void FollowLibraries()
    {
        // This reads the disk. In memory, Jellyfin keeps a renamed library with its old ID until it restarts.
        var folders = library.GetVirtualFolders();
        // One that has just been created or renamed has no ID yet.
        if (folders.Any(f => !Guid.TryParse(f.ItemId, out _) || f.Locations == null)) return;
        var owners = store.Owners();
        var excluded = owners.SelectMany(owner => store.Read(owner, a => a.Excluded())).Distinct().ToArray();
        store.Libraries.Update(folders.Select(f => (Guid.Parse(f.ItemId), f.Locations)), excluded, follow =>
        {
            foreach (var owner in owners)
                if (store.Read(owner, a => a.Excluded()) is { Length: > 0 } ids && !follow(ids).SequenceEqual(ids))
                    store.UpdateExisting(owner, a => a.Exclude(follow));
        });
    }

    internal bool Excluded(BaseItem item, Guid[] excluded) => excluded.Length > 0 &&
        store.Libraries.Excludes(excluded, library.GetCollectionFolders(item).Select(f => f.Id), item.Path);

    // What is known about a title whose file was replaced by one with another name passes to its new ID. When its file is
    // now a version of another one, it passes to the main one, since Jellyfin no longer lists the version on its own.
    internal void FollowFiles(User user)
    {
        var account = store.Read(user.Id, a => a);
        var known = account.Identities();
        if (known.Length == 0) return;
        Dictionary<Guid, Guid?> present;
        using (var db = database.CreateDbContext())
            present = db.Set<BaseItemEntity>().AsNoTracking().WhereOneOrMany(known.Select(k => k.Item).Distinct().ToArray(), e => e.Id)
                .Select(e => new { e.Id, e.PrimaryVersionId }).ToDictionary(e => e.Id, e => e.PrimaryVersionId);
        var gone = known.Where(k => !present.TryGetValue(k.Item, out var main) || main != null).ToArray();
        if (gone.Length == 0) return;
        var recorded = account.Recorded().ToHashSet();
        var titles = Catalog(user).Visible(Known(gone.Select(g => g.Media).ToArray())).Values.ToArray();
        if (titles.Length == 0) return;
        var whole = Whole(user, titles);
        var items = titles.Where(i => whole.Contains(i.Id)).Select(i => (i.Id, Media: Describe(i))).Where(i => i.Media != null).ToArray();
        // Jellyfin keeps the state of a replaced file for some time. Without it, the title is as good as new. This has to be
        // the same reading as in "Inspect", which may be late for a copy that was already there.
        var values = Shown(user, account, titles, data.GetUserDataBatch(titles, user));
        var versions = Latest(user, titles);
        var moves = new List<(Guid From, Guid To, long Shown)>();
        foreach (var (from, media) in gone)
        {
            var fit = items.Where(i => i.Media!.Compatible(media) && (present.GetValueOrDefault(from) is not { } main || i.Id == main))
                .ToLookup(i => recorded.Contains(i.Id), i => i.Id);
            if ((fit[false].Any() ? fit[false] : fit[true]).ToArray() is not [var to]) continue;
            var state = versions.TryGetValue(to, out var last) && last.VersionId == from ? last.UserData : values[to];
            if (account.Movable(from, to, Playback(state).Value)) moves.Add((from, to, Playback(state).Value));
        }
        if (moves.Count > 0) store.UpdateExisting(user.Id, a => moves.Count(m => a.Move(m.From, m.To, m.Shown)));
    }

    internal SyncFrame Restrict(User user, LinkRules rules, SyncFrame frame)
    {
        if (rules.Exclude is not { Length: > 0 } excluded || frame.Points.Length == 0) return frame;
        // Nobody knows any more in which library a deleted title was.
        var account = store.Read(user.Id, a => a);
        var offered = frame.Points.Select(p => p.Id).ToHashSet();
        // The services have the chosen event instead of the decision.
        var deleted = Deleted(account, account.Local.Where(l => offered.Contains(l.Value.Id) || offered.Contains(l.Value.Delivery.Id)).Select(l => l.Key))
            .SelectMany(p => new[] { p.Id, p.Delivery.Id }).ToHashSet();
        if (deleted.Count > 0) frame = frame.Only(p => !deleted.Contains(p.Id));
        var ids = Known(frame.Points.Select(p => p.Media).ToArray());
        // What is played in any version of a title is recorded under the main one, which may be in another library.
        if (ids.Length > 0) using (var db = database.CreateDbContext())
            ids = ids.Union(db.Set<BaseItemEntity>().AsNoTracking().WhereOneOrMany(ids.Select(i => (Guid?)i).ToArray(), e => e.PrimaryVersionId)
                .Select(e => e.Id).ToArray()).ToArray();
        // Without the user's own filter, since an excluded library stays excluded when its owner stops seeing it.
        var items = ids.Length == 0 ? [] : library.GetItemList(new InternalItemsQuery
            {
                ItemIds = ids, IsVirtualItem = false, EnableTotalRecordCount = false, IncludeOwnedItems = true,
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode]
            });
        var blocked = items.Where(item => Excluded(item, excluded))
            .SelectMany(item => item is Video { PrimaryVersionId: { } main } ? new[] { item, library.GetItemById(main) } : [item])
            .OfType<BaseItem>().Select(Identify).OfType<MediaKey>().SelectMany(k => k.Each()).SelectMany(k => k.Keys()).ToHashSet();
        // The same goes for what others did with a title that was here, unless it is here again with another file, and with one
        // that has lost its identifiers, as during a refresh of its metadata.
        var offers = frame.Points.SelectMany(p => p.Media.Keys()).ToHashSet();
        var here = Index(items.Select(Identify).OfType<MediaKey>());
        var absent = account.Titled().Where(r => r.Media.Keys().Any(offers.Contains) && !Has(here, r.Media)).ToArray();
        var stored = Stored(absent.Select(r => r.Item).ToArray());
        var changed = absent.Where(r => stored.Contains(r.Item)).Select(r => library.GetItemById(r.Item)).OfType<BaseItem>().ToArray();
        Correct(user, account, [.. changed, .. items], excluded);
        var unnamed = changed.Where(i => Identify(i) == null && Excluded(i, excluded)).Select(i => i.Id).ToHashSet();
        var gone = Index(absent.Where(r => !stored.Contains(r.Item) || unnamed.Contains(r.Item)).Select(r => r.Media));
        return frame.Only(p => !p.Media.Keys().Any(blocked.Contains) && !Has(gone, p.Media));
    }

    // Remembers which of these titles are identified as another one now, since nobody can tell once they are deleted. Also all
    // the identifiers of an excluded one, when its event came from a server that has fewer. Export does it for the own events.
    private void Correct(User user, SyncAccount account, BaseItem[] items, Guid[] excluded)
    {
        var wrong = new List<Guid>();
        var named = new List<(Guid Item, MediaKey Now)>();
        foreach (var item in items)
        {
            var point = account.Known(item.Id);
            var title = account.Titles.GetValueOrDefault(item.Id);
            if ((point == null && title == null) || Identify(item) is not { } now) continue;
            var same = point?.Media.SameTitle(now) == true;
            if (same && (point!.Media.Covers(now) || !Excluded(item, excluded))) continue;
            if (!same && account.Applied.ContainsKey(item.Id) && !account.Renamed.Contains(point!.Id)) wrong.Add(point.Id);
            if (title?.Covers(now) != true) named.Add((item.Id, now));
        }
        // Those that have their right identification back.
        var right = account.Renamed.Count == 0 ? [] : account.Applied.Where(p => account.Renamed.Contains(p.Value.Id)
            && library.GetItemById(p.Key) is { } item && Identify(item)?.SameTitle(p.Value.Media) == true).Select(p => p.Value.Id).ToArray();
        if (wrong.Count + named.Count + right.Length == 0) return;
        store.UpdateExisting(user.Id, a =>
        {
            a.Renamed.UnionWith(wrong);
            a.Renamed.ExceptWith(right);
            foreach (var (item, now) in named) a.Titles[item] = now;
            return true;
        });
    }

    private static ILookup<string, MediaKey> Index(IEnumerable<MediaKey> titles) => titles.SelectMany(t => t.Keys().Select(k => (k, t))).ToLookup(e => e.k, e => e.t);
    private static bool Has(ILookup<string, MediaKey> titles, MediaKey title) => title.Keys().SelectMany(k => titles[k]).Any(title.SameTitle);

    // One that is hidden from the user, or in a library that is not available now, is still in the database.
    private HashSet<Guid> Stored(Guid[] items)
    {
        if (items.Length == 0) return [];
        using var db = database.CreateDbContext();
        return db.Set<BaseItemEntity>().AsNoTracking().WhereOneOrMany(items, e => e.Id).Select(e => e.Id).ToHashSet();
    }

    // Call it again once the connection is saved. Until then playback goes on and nothing is recorded.
    internal Guid Prepare(User user, bool includeHistory, SyncAccount? preview = null)
    {
        var node = preview?.Node ?? store.Update(user.Id, account => account.Node);
        if (store.Read(user.Id, a => a.Links.Count > 0 && (!includeHistory || (a.Baseline.Count == 0 && a.Imported.Count == 0)))) return node;
        var known = preview ?? store.Read(user.Id, a => a);
        var history = new Dictionary<Guid, BaseItem>();
        foreach (var played in new[] { true, false })
        {
            var result = library.GetUserRootFolder().GetItems(new InternalItemsQuery(user)
            {
                Recursive = true, IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
                IsPlayed = played ? true : null, IsResumable = played ? null : true,
                IsVirtualItem = false, CollapseBoxSetItems = false, EnableTotalRecordCount = false, IncludeOwnedItems = true
            });
            // Owned items are the other versions of a title, and also its extras and further parts.
            foreach (var item in result.Items)
                if ((item.OwnerId == Guid.Empty || item is Video { PrimaryVersionId: not null }) && Main(item, user) is { } main) history[main.Id] = main;
        }
        // Titles that are empty now, or that the user cannot see, are not in that scan. They are not history to share.
        var titles = history.Values.Concat(known.Recorded().Where(id => !history.ContainsKey(id)).Select(library.GetItemById).OfType<BaseItem>()).ToArray();
        var values = Shown(user, known, titles, data.GetUserDataBatch(titles, user));
        var rows = titles.Where(i => values.ContainsKey(i.Id))
            .Select(i => (i.Id, history.ContainsKey(i.Id) ? Describe(i) : null, Playback(values[i.Id]))).ToArray();
        Guid Fill(SyncAccount account)
        {
            account.Resume(known, includeHistory, rows);
            return account.Node;
        }
        return preview != null ? Fill(preview) : store.Update(user.Id, Fill);
    }

    internal SyncFrame Export(User user, SyncAccount account, bool metadataOnly)
    {
        var revisions = new Dictionary<Guid, long> { [account.Node] = account.Revision };
        if (metadataOnly || account.Local.Count == 0) return new([account.Node], [], [], revisions);
        var visible = Catalog(user).Visible(account.Local.Keys.ToArray());
        var titles = visible.ToDictionary(v => v.Key, v => Describe(v.Value));
        // One without identifiers now does not say which title it is.
        var renamed = account.Local.Where(l => titles.TryGetValue(l.Key, out var key) && key != null ? !key.SameTitle(l.Value.Media) : account.Renamed.Contains(l.Value.Id))
            .Select(l => l.Value.Id).ToHashSet();
        if (account.Renamed.Count > 0) renamed.UnionWith(account.Applied.Values.Select(p => p.Id).Where(account.Renamed.Contains));
        var named = account.Local.Where(l => renamed.Contains(l.Value.Id) && titles.GetValueOrDefault(l.Key) is { } now && account.Titles.GetValueOrDefault(l.Key)?.SameTitle(now) != true)
            .Select(l => (Item: l.Key, Now: titles[l.Key]!)).ToArray();
        if (named.Length > 0 || !renamed.SetEquals(account.Renamed))
            store.UpdateExisting(user.Id, a =>
            {
                a.Renamed = renamed;
                foreach (var (item, now) in named) a.Titles[item] = now;
                return true;
            });
        var points = account.Local.Where(pair => !account.Imported.ContainsKey(pair.Key) && titles.TryGetValue(pair.Key, out var key)
            && key != null && key.Compatible(pair.Value.Media)).Select(pair => pair.Value)
            .Concat(Deleted(account, account.Local.Keys.Where(id => !visible.ContainsKey(id)))).ToArray();
        return new([account.Node], points, [], revisions);
    }

    // What the user played here is still true after deleting the file, which many do as soon as they have seen it. The other
    // servers may not have asked yet. When its title came back with another ID, only the last event counts. One that was
    // identified as another title before is not about this one.
    private ProgressPoint[] Deleted(SyncAccount account, IEnumerable<Guid> items)
    {
        var missing = items.Where(id => !account.Imported.ContainsKey(id)).ToArray();
        var present = Stored(missing);
        var deleted = missing.Where(id => !present.Contains(id)).Select(id => account.Local[id]).Where(p => !account.Renamed.Contains(p.Id)).ToArray();
        if (deleted.Length == 0) return [];
        var index = account.Local.Values.SelectMany(p => p.Media.Keys().Select(k => (k, p))).ToLookup(e => e.k, e => e.p);
        return deleted.Where(p => !p.Media.Keys().SelectMany(k => index[k]).Any(q => q.Sequence > p.Sequence && q.Media.SameTitle(p.Media))).ToArray();
    }

    private Dictionary<Guid, BaseItem> Candidates(User user, ProgressPoint[] points) => Catalog(user).Visible(Known(points.Select(p => p.Media).ToArray()));

    // The same titles with the identifiers that this server has too.
    internal ProgressPoint[] Named(User user, ProgressPoint[] points)
    {
        var index = Index(Candidates(user, points).Values.Select(Describe).OfType<MediaKey>());
        static Dictionary<string, string> Fill(Dictionary<string, string>? own, Dictionary<string, string>? more) =>
            (own ?? []).Concat(more ?? []).DistinctBy(i => i.Key).ToDictionary();
        return [.. points.Select(p => p.Media.Keys().SelectMany(k => index[k]).FirstOrDefault(p.Media.SameTitle) is not { } here ? p
            : p with { Media = p.Media with { Ids = Fill(p.Media.Ids, here.Ids), Series = p.Media.Kind == "Episode" ? Fill(p.Media.Series, here.Series) : null } })];
    }

    // Everything on this server with one of the identifiers of these titles.
    private Guid[] Known(MediaKey[] titles)
    {
        if (titles.Length == 0) return [];
        using var db = database.CreateDbContext();
        var values = titles.SelectMany(t => t.Ids.Values.Concat(t.Series?.Values.AsEnumerable() ?? []))
            .Distinct().ToArray();
        // A long history has more values than SQLite accepts as separate parameters.
        var ids = db.Set<BaseItemProvider>().AsNoTracking().WhereOneOrMany(values, p => p.ProviderValue)
            .Select(p => p.ItemId).Distinct().ToArray();
        if (titles.Any(t => t.Kind == "Episode"))
        {
            var episodes = db.Set<BaseItemEntity>().AsNoTracking().WhereOneOrMany(ids.Select(i => (Guid?)i).ToArray(), e => e.SeriesId)
                .Select(e => e.Id).ToArray();
            ids = ids.Union(episodes).ToArray();
        }
        return ids;
    }

    private bool Playing(Guid user, Guid id) =>
        sessions.Sessions.Any(s => s.ContainsUser(user) && s.NowPlayingItem is { } now
            && (now.Id == id || (library.GetItemById(now.Id) is { } other && library.GetItemById(id) is { } title
                && ImportCatalog.Group(other) == ImportCatalog.Group(title))));

    private static LocalPlayback Playback(UserItemData state) =>
        new(state.Played, state.PlaybackPositionTicks, state.LastPlayedDate);

    internal sealed record Inspection(SyncPreview Preview, List<SyncConflict> Conflicts, List<ProgressPoint> Pending,
        List<(BaseItem Item, ProgressPoint Point, LocalPlayback Before, ProgressPoint[] Covered)> Writes, List<(Guid Item, ProgressPoint[] Points)> Covered);

    private bool Write(User user, BaseItem item, ProgressPoint point, UserItemData state)
    {
        if (Playing(user.Id, item.Id) || !item.IsVisibleStandalone(user) ||
            point.Position >= item.RunTimeTicks.GetValueOrDefault()) return false;
        if (state.Played && !point.Played && !point.ValidClear()) return false;
        var updated = new UserItemData
        {
            Key = state.Key, AudioStreamIndex = state.AudioStreamIndex, SubtitleStreamIndex = state.SubtitleStreamIndex,
            IsFavorite = state.IsFavorite, Rating = state.Rating, PlayCount = state.PlayCount,
            Played = point.Played, PlaybackPositionTicks = point.Position,
            LastPlayedDate = point.ValidClear() || point.PlayedAt == DateTimeOffset.UnixEpoch ? state.LastPlayedDate : point.PlayedAt.UtcDateTime
        };
        // A title that already holds this state keeps its own date, unless the user played another version later. Jellyfin offers
        // the one with the last date, which must be this one now.
        var last = Latest(user, [item]).GetValueOrDefault(item.Id) is { } shown && shown.VersionId != item.Id ? shown.UserData : null;
        if (point.Value > 0 && last?.LastPlayedDate is { } at && !(updated.LastPlayedDate > at)) updated.LastPlayedDate = at.AddTicks(1);
        if (!Same(point, state) || last != null)
            data.SaveUserData(user, item, updated, UserDataSaveReason.Import, CancellationToken.None);
        // Like Jellyfin, finishing or clearing a title applies to all its versions. Otherwise an old one would still ask to resume.
        // Another cut keeps its progress, but its mark would still show the whole title as watched.
        if ((point.Played || point.ValidClear()) && item is Video video && (video.PrimaryVersionId != null || data.GetResumeUserData(user, item) != null))
            foreach (var version in video.GetAllVersions())
                if (version.Id != item.Id && data.GetUserData(user, version) is { } old && !Same(point, old) && SameCut(item, version) is var same
                    && (same || (point.ValidClear() && old.Played)))
                    data.SaveUserData(user, version, new UpdateUserItemDataDto { Played = point.Played, PlaybackPositionTicks = same ? 0 : old.PlaybackPositionTicks },
                        UserDataSaveReason.Import);
        return true;
    }

    // Resolve candidates and read the library against an immutable snapshot, before taking the owner's commit lock.
    internal Inspection Inspect(User user, SyncAccount account, SyncFrame frame, bool preview = true)
    {
        var incoming = frame.Points.Where(p => p.Origin != account.Node).ToArray();
        var items = Candidates(user, incoming);
        var whole = Whole(user, items.Values);
        var index = items.Values.Select(i => (Item: i, Key: Describe(i))).Where(p => p.Key != null)
            .SelectMany(p => p.Key!.Keys().Select(k => (Key: k, p.Item, Media: p.Key!))).ToLookup(p => p.Key);
        var groups = new Dictionary<Guid, List<ProgressPoint>>();
        var pending = new List<ProgressPoint>();
        var conflicts = new List<SyncConflict>();
        var writes = new List<(BaseItem, ProgressPoint, LocalPlayback, ProgressPoint[])>();
        var known = new List<(Guid, ProgressPoint[])>();
        int changes = 0, missing = 0, ambiguous = 0;
        foreach (var point in incoming)
        {
            var matches = point.Media.Keys().SelectMany(k => index[k]).DistinctBy(p => p.Item.Id)
                .Where(p => p.Media.SameTitle(point.Media)).ToArray();
            var compatible = matches.Where(p => p.Media.Compatible(point.Media) && whole.Contains(p.Item.Id)).ToArray();
            if (compatible.Length != 1)
            {
                if (matches.Length == 0) missing++; else ambiguous++;
                pending.Add(point);
                continue;
            }
            var id = compatible[0].Item.Id;
            if (!groups.TryGetValue(id, out var list)) groups[id] = list = [];
            list.Add(point);
        }
        var titles = groups.Keys.Select(id => items[id]).ToArray();
        var own = data.GetUserDataBatch(titles, user);
        var states = Shown(user, account, titles, own);
        var versions = Latest(user, titles);
        foreach (var (id, all) in groups)
        {
            var candidates = SyncFrame.Latest(all);
            var current = account.Known(id, Describe(items[id]));
            if (current != null) candidates.Add(current);
            var (heads, head, covered) = account.Weigh(id, Describe(items[id]), candidates);
            var state = states[id];
            // Starting it again and stopping at once empties the title, but is not progress of its own. Neither is what is left
            // in another of its versions from before the known event.
            var older = current != null && !state.Played && versions.ContainsKey(id) && !(state.LastPlayedDate >= current.PlayedAt.UtcDateTime);
            var restarted = account.IsRestarted(id) ? state is { Played: false, PlaybackPositionTicks: 0 }
                : older && account.Expected(id) == current!.Value;
            if (head != null && head.Id == current?.Id)
            {
                known.Add((id, covered));
                continue;
            }
            if (head == null || Playing(user.Id, id) || (!Same(head, state) && ((state.Played && !head.Played && !head.ValidClear())
                || (current != null && !restarted && !Same(current, state)) || (current == null && (state.Played || state.PlaybackPositionTicks > 0)))))
            {
                var local = (state.Played || state.PlaybackPositionTicks > 0) &&
                    (current == null || !Same(current, state) || !heads.Any(h => h.Id == current.Id) ||
                        (current.Historical && current.DecisionOrigin == account.Node)) ? Playback(state) : null;
                conflicts.Add(new(id, items[id].Name, heads, local, state.Played));
                continue;
            }
            if (!Same(head, state)) changes++;
            if (!preview)
            {
                // Save against Jellyfin's canonical item so its user-data cache also sees the change.
                var target = library.GetItemById(id);
                if (target == null || Describe(target) is not { } media || !media.Compatible(head.Media))
                    pending.Add(head);
                else writes.Add((target, head, Playback(own[id]), covered));
            }
        }
        var digest = !preview ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(groups.Keys.Order().Select(id => new
            {
                id, states[id].PlaybackPositionTicks, states[id].Played, items[id].RunTimeTicks,
                Changes = groups[id].Select(p => p.Id).Distinct().Order().ToArray()
            }).ToArray())));
        return new(new(store.Config.Name, changes, missing, conflicts.Count, ambiguous, digest, account.Node), conflicts, pending, writes, known);
    }

    internal SyncPreview Apply(User user, SyncAccount snapshot, SyncFrame frame, CancellationToken ct = default)
    {
        var plan = Inspect(user, snapshot, snapshot.Recall(frame), preview: false);
        var live = frame.Points.Select(p => p.Id).ToHashSet();
        if (Owner(user.Id) == null) throw new InvalidOperationException("Changed");
        // The players of this user wait while titles are written, and a first merge can have thousands of them.
        // Something played between two parts replaces the snapshot, and then what is left is planned again.
        var current = snapshot;
        foreach (var part in plan.Writes.Chunk(WritesAtOnce).SkipLast(1))
        {
            ct.ThrowIfCancellationRequested();
            current = store.Update(user.Id, account =>
            {
                Commit(account, part);
                return account;
            }, current);
        }
        ct.ThrowIfCancellationRequested();
        return store.Update(user.Id, account =>
        {
            Commit(account, plan.Writes.Skip((plan.Writes.Count - 1) / WritesAtOnce * WritesAtOnce));
            foreach (var (item, covered) in plan.Covered) account.Cover(item, covered);
            account.Pending = plan.Pending.ToArray();
            account.Conflicts = plan.Conflicts;
            account.Offline = frame.Offline;
            account.LastSync = DateTimeOffset.UtcNow;
            return plan.Preview;
        }, current);

        void Commit(SyncAccount account, IEnumerable<(BaseItem Item, ProgressPoint Point, LocalPlayback Before, ProgressPoint[] Covered)> part)
        {
            account.ObserveClocks(frame.Points.Where(p => p.Origin != account.Node));
            ProviderFlow.Observe(account, frame.Revisions);
            foreach (var (item, point, before, covered) in part)
            {
                // A recalled option only keeps the question open. Without its server it is not applied.
                if (!live.Contains(point.Id))
                {
                    plan.Conflicts.AddRange(snapshot.Conflicts.Where(c => c.Item == item.Id));
                    continue;
                }
                // The user can rate or play a title while the previous ones are written. Read each one just before its turn.
                if (!data.GetUserDataBatch([item], user).TryGetValue(item.Id, out var state) || Playback(state) != before ||
                    !Write(user, item, point, state))
                {
                    plan.Pending.Add(point);
                    continue;
                }
                account.Accept(item.Id, point, covered);
            }
        }
    }

    internal const int WritesAtOnce = 50;

    internal bool CanSee(User user, Guid item) => library.GetItemById(item)?.IsVisibleStandalone(user) == true;

    internal bool Resolve(User user, SyncAccount snapshot, Guid item, Guid choice, string version, SyncFrame frame)
    {
        // The version covers every option, so a missing one is noticed. Servers that are off and have nothing to do with
        // this title do not prevent the choice. If they bring another change later, it is a new conflict.
        if (!snapshot.Conflicts.Any(c => c.Item == item && c.Version == version)) return false;
        var plan = Inspect(user, snapshot, snapshot.Recall(frame), preview: false);
        // The only option left can be the one of a server that does not answer. "Apply" keeps asking, so accept the choice.
        var conflict = (plan.Writes.Any(w => w.Item.Id == item && !frame.Points.Any(p => p.Id == w.Point.Id)) ? snapshot.Conflicts : plan.Conflicts)
            .FirstOrDefault(c => c.Item == item && c.Version == version);
        if (conflict == null || library.GetItemById(item) is not { } title || !title.IsVisibleStandalone(user)
            || Describe(title) is not { } media || Playing(user.Id, item)) return false;
        return store.Update(user.Id, account =>
        {
            var own = data.GetUserDataBatch([title], user);
            if (conflict.Local != null && Playback(Shown(user, snapshot, [title], own)[item]) != conflict.Local) return false;
            if (choice == Guid.Empty && conflict.Local != null)
            {
                account.KeepLocal(conflict, media);
                return true;
            }
            var chosen = conflict.Options.FirstOrDefault(p => p.Id == choice);
            if (chosen == null || !media.Compatible(chosen.Media) || !Write(user, title, chosen, own[item])) return false;
            account.Choose(conflict, chosen);
            return true;
        }, snapshot);
    }
}
