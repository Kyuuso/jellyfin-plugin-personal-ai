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

    private static MediaKey? Describe(BaseItem item)
    {
        if (item is not (Movie or Episode) || item.RunTimeTicks is not > 0) return null;
        var ep = item as Episode;
        var ids = Recommendations.ExternalIds(item.ProviderIds) ?? [];
        var showIds = Recommendations.ExternalIds(ep?.Series?.ProviderIds);
        var key = new MediaKey(ep == null ? "Movie" : "Episode", ids, showIds, ep?.ParentIndexNumber,
            ep?.IndexNumber, item.RunTimeTicks.Value, Edition(item));
        return key.Keys().Any() ? key : null;
    }

    // Jellyfin can group several files of one title as versions, each with its own progress.
    // Sync treats them as one title, the main version. Different cuts do not share progress.
    private BaseItem? Main(BaseItem item) => item is not Video { PrimaryVersionId: { } id } ? item
        : library.GetItemById(id) is { } main && SameCut(main, item) ? main : null;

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
        var versions = data.GetResumeUserDataBatch(items, user);
        foreach (var item in items)
        {
            if (!versions.TryGetValue(item.Id, out var last) || last.VersionId == item.Id || !own.TryGetValue(item.Id, out var state)) continue;
            var known = account.Applied.GetValueOrDefault(item.Id) ?? account.Local.GetValueOrDefault(item.Id);
            if (known != null && Same(known, state)) continue;
            if (library.GetItemById(last.VersionId) is { } file && SameCut(item, file)) shown[item.Id] = last.UserData;
        }
        return shown;
    }

    private static bool Same(ProgressPoint p, UserItemData d) =>
        p.Played == d.Played && (d.Played || p.Position == d.PlaybackPositionTicks);

    private static bool Track(SyncAccount account, BaseItem item, UserItemData state, bool seed, bool explicitEdit = false)
    {
        var media = Describe(item);
        var previous = account.Applied.GetValueOrDefault(item.Id) ?? account.Local.GetValueOrDefault(item.Id);
        var clear = explicitEdit && previous != null && previous.ClearedCategory == 0 && !state.Played && state.PlaybackPositionTicks == 0;
        if (media == null || (!clear && !state.Played && (state.PlaybackPositionTicks <= 0 || state.PlaybackPositionTicks >= media.Duration)))
            return false;
        // Merging history includes imported titles. As history, they never reach external services.
        if (!seed && account.Imported.TryGetValue(item.Id, out var fromImport)
            && fromImport == (state.Played ? -1 : state.PlaybackPositionTicks)) return false;
        // UpdateUserData also fires on a rating-only edit. Keep a local baseline for
        // future-only pairings so an old resume position cannot become a new event.
        if (!seed && previous == null && account.Baseline.TryGetValue(item.Id, out var saved)
            && saved == (state.Played ? -1 : state.PlaybackPositionTicks)) return false;
        if (previous != null && (Same(previous, state) || (previous.Played && !state.Played && !clear))) return false;
        var point = ProgressPoint.New(account.Node, ++account.Revision, media, state.PlaybackPositionTicks, state.Played,
            seed ? state.LastPlayedDate ?? DateTime.UnixEpoch : DateTimeOffset.UtcNow, previous == null ? [] : [previous], seed);
        if (clear) point = point with { ClearedCategory = previous!.Category };
        account.Local[item.Id] = point;
        account.Revision = point.Sequence;
        account.Imported.Remove(item.Id);
        account.Baseline.Remove(item.Id);
        account.Applied.Remove(item.Id);
        account.Conflicts.RemoveAll(c => c.Item == item.Id);
        return true;
    }

    internal void Observe(UserDataSaveEventArgs args)
    {
        if (args.SaveReason is not (UserDataSaveReason.PlaybackFinished or UserDataSaveReason.PlaybackProgress
            or UserDataSaveReason.TogglePlayed or UserDataSaveReason.UpdateUserData)) return;
        if (!store.Read(args.UserId, a => a.Links.Count > 0 || a.Jellyfin.Any(c => (c.Rules.Send | c.Rules.Receive) != 0)
            || a.Providers.Any(p => p.Mask != 0) || a.Invites.Count > 0 || a.Drafts.Count > 0)) return;
        if (Owner(args.UserId) is not { } user || Main(args.Item) is not { } item || !item.IsVisibleStandalone(user)) return;
        var empty = args.UserData is { Played: false, PlaybackPositionTicks: 0 };
        // Rating a version that was never played must not clear the progress of another one.
        if (empty && args.SaveReason != UserDataSaveReason.TogglePlayed && data.GetResumeUserData(user, item) != null) return;
        if (args.SaveReason == UserDataSaveReason.PlaybackProgress) store.Progress(user.Id, Save);
        else store.Update(user.Id, Save);

        bool Save(SyncAccount account)
        {
            if (empty && args.SaveReason is UserDataSaveReason.PlaybackProgress or UserDataSaveReason.PlaybackFinished)
                return account.Forget(item.Id) | account.Restart(item.Id);
            // The title was already empty. This edit changed something else, such as its rating.
            if (empty && args.SaveReason == UserDataSaveReason.UpdateUserData && account.IsRestarted(item.Id)) return false;
            var ended = account.Restarted.Remove(item.Id) | (empty && account.Forget(item.Id));
            return Track(account, item, args.UserData, false,
                args.SaveReason is UserDataSaveReason.TogglePlayed or UserDataSaveReason.UpdateUserData) || ended;
        }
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
            .Select(e => (e.SeriesId, e.IndexNumber!.Value, e.Id)));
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
            (library.GetItemById(id) is { } item && !library.GetCollectionFolders(item).Any(f => excluded.Contains(f.Id))));
        return (changed, skipped + inputs.Count - changed.Length);
    }

    internal Dictionary<Guid, string> Folders(User user) => library.GetUserRootFolder().GetChildren(user, true)
        .OfType<Folder>().DistinctBy(f => f.Id).ToDictionary(f => f.Id, f => f.Name);

    internal SyncFrame Restrict(User user, LinkRules rules, SyncFrame frame)
    {
        if (rules.Exclude is not { Length: > 0 } excluded || frame.Points.Length == 0) return frame;
        var blocked = Candidates(user, frame.Points).Values
            .Where(item => library.GetCollectionFolders(item).Any(f => excluded.Contains(f.Id)))
            .Select(Describe).OfType<MediaKey>().SelectMany(k => k.Keys()).ToHashSet();
        return frame with { Points = frame.Points.Where(p => !p.Media.Keys().Any(blocked.Contains)).ToArray() };
    }

    internal Guid Prepare(User user, bool includeHistory, SyncAccount? preview = null)
    {
        var node = preview?.Node ?? store.Update(user.Id, account => account.Node);
        if (store.Read(user.Id, a => a.Links.Count > 0 && (!includeHistory || (a.Baseline.Count == 0 && a.Imported.Count == 0)))) return node;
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
                if ((item.OwnerId == Guid.Empty || item is Video { PrimaryVersionId: not null }) && Main(item) is { } main) history[main.Id] = main;
        }
        var titles = history.Values.ToArray();
        var values = Shown(user, preview ?? store.Read(user.Id, a => a), titles, data.GetUserDataBatch(titles, user));
        Guid Fill(SyncAccount account)
        {
            foreach (var item in history.Values)
            {
                if (!values.TryGetValue(item.Id, out var state)) continue;
                if (includeHistory) Track(account, item, state, true);
                else account.Baseline[item.Id] = state.Played ? -1 : state.PlaybackPositionTicks;
            }
            return account.Node;
        }
        return preview != null ? Fill(preview) : store.Update(user.Id, Fill);
    }

    internal SyncFrame Export(User user, SyncAccount account, bool metadataOnly)
    {
        var revisions = new Dictionary<Guid, long> { [account.Node] = account.Revision };
        if (metadataOnly || account.Local.Count == 0) return new([account.Node], [], [], revisions);
        var visible = Catalog(user).Visible(account.Local.Keys.ToArray());
        var points = account.Local.Where(pair => !account.Imported.ContainsKey(pair.Key) && visible.TryGetValue(pair.Key, out var item)
            && Describe(item) is { } key && key.Compatible(pair.Value.Media)).Select(pair => pair.Value).ToArray();
        return new([account.Node], points, [], revisions);
    }

    private Dictionary<Guid, BaseItem> Candidates(User user, ProgressPoint[] points)
    {
        if (points.Length == 0) return [];
        using var db = database.CreateDbContext();
        var values = points.SelectMany(p => p.Media.Ids.Values.Concat(p.Media.Series?.Values.AsEnumerable() ?? []))
            .Distinct().ToArray();
        // A long history has more values than SQLite accepts as separate parameters.
        var ids = db.Set<BaseItemProvider>().AsNoTracking().WhereOneOrMany(values, p => p.ProviderValue)
            .Select(p => p.ItemId).Distinct().ToArray();
        if (points.Any(p => p.Media.Kind == "Episode"))
        {
            var episodes = db.Set<BaseItemEntity>().AsNoTracking().WhereOneOrMany(ids.Select(i => (Guid?)i).ToArray(), e => e.SeriesId)
                .Select(e => e.Id).ToArray();
            ids = ids.Union(episodes).ToArray();
        }
        return Catalog(user).Visible(ids);
    }

    private bool Playing(Guid user, Guid id) =>
        sessions.Sessions.Any(s => s.ContainsUser(user) && s.NowPlayingItem is { } now
            && (now.Id == id || (library.GetItemById(now.Id) is Video { PrimaryVersionId: { } main } && main == id)));

    private static LocalPlayback Playback(UserItemData state) =>
        new(state.Played, state.PlaybackPositionTicks, state.LastPlayedDate);

    internal sealed record Inspection(SyncPreview Preview, List<SyncConflict> Conflicts, List<ProgressPoint> Pending,
        List<(BaseItem Item, ProgressPoint Point, LocalPlayback Before)> Writes);

    private bool Write(User user, BaseItem item, ProgressPoint point, UserItemData state)
    {
        if (Playing(user.Id, item.Id) || !item.IsVisibleStandalone(user) ||
            point.Position >= item.RunTimeTicks.GetValueOrDefault()) return false;
        if (Same(point, state)) return true;
        if (state.Played && !point.Played && !point.ValidClear()) return false;
        var updated = new UserItemData
        {
            Key = state.Key, AudioStreamIndex = state.AudioStreamIndex, SubtitleStreamIndex = state.SubtitleStreamIndex,
            IsFavorite = state.IsFavorite, Rating = state.Rating, PlayCount = state.PlayCount,
            Played = point.Played, PlaybackPositionTicks = point.Position,
            LastPlayedDate = point.ValidClear() || point.At == DateTimeOffset.UnixEpoch ? state.LastPlayedDate : point.At.UtcDateTime
        };
        data.SaveUserData(user, item, updated, UserDataSaveReason.Import, CancellationToken.None);
        // Like Jellyfin, finishing or clearing a title applies to all its versions. Otherwise an old one would still ask to resume.
        if ((point.Played || point.ValidClear()) && item is Video video && data.GetResumeUserData(user, item) != null)
            foreach (var version in video.GetAllVersions())
                if (version.Id != item.Id && SameCut(item, version) && data.GetUserData(user, version) is { } old && !Same(point, old))
                    data.SaveUserData(user, version, new UpdateUserItemDataDto { Played = point.Played, PlaybackPositionTicks = 0 },
                        UserDataSaveReason.Import);
        return true;
    }

    // Resolve candidates and read the library against an immutable snapshot, before taking the owner's commit lock.
    internal Inspection Inspect(User user, SyncAccount account, SyncFrame frame, bool preview = true)
    {
        var incoming = frame.Points.Where(p => p.Origin != account.Node).ToArray();
        var items = Candidates(user, incoming);
        var index = items.Values.Select(i => (Item: i, Key: Describe(i))).Where(p => p.Key != null)
            .SelectMany(p => p.Key!.Keys().Select(k => (Key: k, p.Item, Media: p.Key!))).ToLookup(p => p.Key);
        var groups = new Dictionary<Guid, List<ProgressPoint>>();
        var pending = new List<ProgressPoint>();
        var conflicts = new List<SyncConflict>();
        var writes = new List<(BaseItem, ProgressPoint, LocalPlayback)>();
        int changes = 0, missing = 0, ambiguous = 0;
        foreach (var point in incoming)
        {
            var matches = point.Media.Keys().SelectMany(k => index[k]).DistinctBy(p => p.Item.Id)
                .Where(p => p.Media.SameTitle(point.Media)).ToArray();
            var compatible = matches.Where(p => p.Media.Compatible(point.Media)).ToArray();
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
        foreach (var (id, candidates) in groups)
        {
            var current = account.Applied.GetValueOrDefault(id) ?? account.Local.GetValueOrDefault(id);
            if (current != null) candidates.Add(current);
            var heads = ProgressPoint.Heads(candidates);
            var head = ProgressPoint.Agreed(heads, current);
            var state = states[id];
            // Starting it again and stopping at once empties the title, but is not progress of its own.
            var restarted = state is { Played: false, PlaybackPositionTicks: 0 } && account.IsRestarted(id);
            if (heads.Length == 0 || (head != null && head.Id == current?.Id)) continue;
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
                else writes.Add((target, head, Playback(own[id])));
            }
        }
        var digest = !preview ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(groups.Keys.Order().Select(id => new
            {
                id, states[id].PlaybackPositionTicks, states[id].Played, items[id].RunTimeTicks,
                Changes = groups[id].Select(p => p.Id).Distinct().Order().ToArray()
            }).ToArray())));
        return new(new(store.Config.Name, changes, missing, conflicts.Count, ambiguous, digest), conflicts, pending, writes);
    }

    internal SyncPreview Apply(User user, SyncAccount snapshot, SyncFrame frame)
    {
        var plan = Inspect(user, snapshot, frame, preview: false);
        var latest = data.GetUserDataBatch(plan.Writes.Select(w => w.Item).ToArray(), user);
        if (Owner(user.Id) == null) throw new InvalidOperationException("Changed");
        return store.Update(user.Id, account =>
        {
            account.ObserveClocks(frame.Points.Where(p => p.Origin != account.Node));
            ProviderFlow.Observe(account, frame.Revisions);
            foreach (var (item, point, before) in plan.Writes)
            {
                if (!latest.TryGetValue(item.Id, out var state) || Playback(state) != before ||
                    !Write(user, item, point, state))
                {
                    plan.Pending.Add(point);
                    continue;
                }
                account.Applied[item.Id] = point;
                account.Local.Remove(item.Id);
            }
            account.Pending = plan.Pending.ToArray();
            account.Conflicts = plan.Conflicts;
            account.Offline = frame.Offline;
            account.LastSync = DateTimeOffset.UtcNow;
            return plan.Preview;
        }, snapshot);
    }

    internal bool CanSee(User user, Guid item) => library.GetItemById(item)?.IsVisibleStandalone(user) == true;

    internal bool Resolve(User user, SyncAccount snapshot, Guid item, Guid choice, string version, SyncFrame frame)
    {
        if (frame.Offline.Length != 0 || !snapshot.Conflicts.Any(c => c.Item == item && c.Version == version)) return false;
        var conflict = Inspect(user, snapshot, frame, preview: false).Conflicts
            .FirstOrDefault(c => c.Item == item && c.Version == version);
        if (conflict == null || library.GetItemById(item) is not { } title || !title.IsVisibleStandalone(user)
            || Describe(title) is not { } media || Playing(user.Id, item)) return false;
        var own = data.GetUserDataBatch([title], user);
        var state = own[item];
        if (conflict.Local != null && Playback(Shown(user, snapshot, [title], own)[item]) != conflict.Local) return false;
        return store.Update(user.Id, account =>
        {
            if (choice == Guid.Empty && conflict.Local != null)
            {
                account.KeepLocal(conflict, media);
                return true;
            }
            var chosen = conflict.Options.FirstOrDefault(p => p.Id == choice);
            if (chosen == null || !media.Compatible(chosen.Media) || !Write(user, title, chosen, state)) return false;
            account.ObserveClocks(conflict.Options);
            account.Local[item] = ProgressPoint.Decide(account.Node, ++account.Revision, chosen, conflict.Options);
            account.Imported.Remove(item);
            account.Applied.Remove(item);
            account.Conflicts.RemoveAll(c => c.Item == item);
            return true;
        }, snapshot);
    }
}
