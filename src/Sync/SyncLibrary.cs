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
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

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
        // Never put file names, paths or untrusted metadata in a remote frame.
        var edition = Regex.Match(Path.GetFileNameWithoutExtension(item.Path) ?? "",
            @"\b(director['’]?s cut|extended|theatrical|final cut|unrated|uncut|remastered)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Value.ToLowerInvariant();
        var key = new MediaKey(ep == null ? "Movie" : "Episode", ids, showIds, ep?.ParentIndexNumber,
            ep?.IndexNumber, item.RunTimeTicks.Value, edition);
        return key.Keys().Any() ? key : null;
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
        if (account.Imported.TryGetValue(item.Id, out var fromImport)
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
        if (Owner(args.UserId) is not { } user || !args.Item.IsVisibleStandalone(user)) return;
        if (args.SaveReason == UserDataSaveReason.PlaybackProgress)
            store.Progress(user.Id, account => Track(account, args.Item, args.UserData, false));
        else store.Update(user.Id, account => Track(account, args.Item, args.UserData, false,
            args.SaveReason is UserDataSaveReason.TogglePlayed or UserDataSaveReason.UpdateUserData));
    }

    private ImportCatalog Catalog(User user) => new(library, data, database, user);

    internal (ImportRow[] Rows, int Skipped) Review(User user, ProviderRow[] entries, Guid[] excluded)
    {
        var catalog = Catalog(user);
        var source = entries.DistinctBy(e => e.Kind + "/" + string.Join("/", e.Ids.OrderBy(p => p.Key))).ToArray();
        if (source.Length == 0) return ([], 0);
        var matches = catalog.Resolve(source.Select(e => new ImportInput(e.Kind, ProviderIds: e.Ids)).ToArray(), false).Results;
        var inputs = new List<ImportInput>();
        int skipped = 0;
        foreach (var m in matches)
        {
            if (m.Id == null) { skipped++; continue; }
            var entry = source[m.Index];
            if (entry.Kind == "Series" && !entry.Score.HasValue)
            {
                var series = Guid.Parse(m.Id);
                using var db = database.CreateDbContext();
                var ids = db.Set<BaseItemEntity>().AsNoTracking().Where(e => e.SeriesId == series)
                    .Select(e => e.Id).Take(5001).ToArray();
                if (ids.Length > 5000) { skipped++; continue; }
                var episodes = catalog.Visible(ids).Values.OfType<Episode>()
                    .Where(e => e.ParentIndexNumber == 1 && e.IndexNumber is > 0 && e.IndexNumber <= entry.Episodes)
                    .GroupBy(e => e.IndexNumber).Where(g => g.Count() == 1).Select(g => g.First()).OrderBy(e => e.IndexNumber);
                var before = inputs.Count;
                foreach (var ep in episodes) inputs.Add(new("Episode", ep.Id.ToString("N"), Played: true));
                if (before == inputs.Count) skipped++;
            }
            else inputs.Add(new(entry.Kind, m.Id, Played: entry.Score.HasValue ? null : true, Rating: entry.Score));
        }
        if (inputs.Count == 0) return ([], skipped);
        if (inputs.Any(i => !i.Valid(true))) throw new InvalidDataException();
        var rows = catalog.Resolve(inputs.ToArray(), true).Rows;
        var changed = rows.Where(r => r.Before != r.After && (excluded.Length == 0 ||
            (library.GetItemById(r.Id) is { } item && !library.GetCollectionFolders(item).Any(f => excluded.Contains(f.Id)))))
            .Take(200).ToArray();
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
        if (store.Read(user.Id, a => a.Links.Count > 0 && (!includeHistory || a.Baseline.Count == 0))) return node;
        var history = new Dictionary<Guid, BaseItem>();
        foreach (var played in new[] { true, false })
        {
            var result = library.GetUserRootFolder().GetItems(new InternalItemsQuery(user)
            {
                Recursive = true, IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
                IsPlayed = played ? true : null, IsResumable = played ? null : true,
                IsVirtualItem = false, CollapseBoxSetItems = false, EnableTotalRecordCount = false
            });
            foreach (var item in result.Items) history[item.Id] = item;
        }
        var values = data.GetUserDataBatch(history.Values.ToArray(), user);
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
        var ids = db.Set<BaseItemProvider>().AsNoTracking().Where(p => values.Contains(p.ProviderValue))
            .Select(p => p.ItemId).Distinct().ToArray();
        if (points.Any(p => p.Media.Kind == "Episode"))
        {
            var episodes = db.Set<BaseItemEntity>().AsNoTracking().Where(e => e.SeriesId != null && ids.Contains(e.SeriesId.Value))
                .Select(e => e.Id).ToArray();
            ids = ids.Union(episodes).ToArray();
        }
        return Catalog(user).Visible(ids);
    }

    private bool Playing(Guid user, Guid id) =>
        sessions.Sessions.Any(s => s.ContainsUser(user) && s.NowPlayingItem?.Id == id);

    private bool Write(User user, Guid id, ProgressPoint point)
    {
        var item = library.GetItemById(id);
        if (item == null || !item.IsVisibleStandalone(user) || Playing(user.Id, id)
            || Describe(item) is not { } media || !media.Compatible(point.Media)
            || point.Position >= media.Duration) return false;
        var state = data.GetUserDataBatch([item], user)[id];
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
        return true;
    }

    internal SyncPreview Inspect(User user, SyncAccount account, SyncFrame frame, bool apply, List<SyncConflict>? check = null)
    {
        var incoming = frame.Points.Where(p => p.Origin != account.Node).ToArray();
        if (apply) account.ObserveClocks(incoming);
        var items = Candidates(user, incoming);
        var index = items.Values.Select(i => (Item: i, Key: Describe(i))).Where(p => p.Key != null)
            .SelectMany(p => p.Key!.Keys().Select(k => (Key: k, p.Item, Media: p.Key!))).ToLookup(p => p.Key);
        var groups = new Dictionary<Guid, List<ProgressPoint>>();
        var pending = new List<ProgressPoint>();
        var conflicts = new List<SyncConflict>();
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
        var states = data.GetUserDataBatch(groups.Keys.Select(id => items[id]).ToArray(), user);
        foreach (var (id, candidates) in groups)
        {
            var current = account.Applied.GetValueOrDefault(id) ?? account.Local.GetValueOrDefault(id);
            if (current != null) candidates.Add(current);
            var heads = ProgressPoint.Heads(candidates);
            var state = states[id];
            if (heads.Length == 0 || (heads.Length == 1 && heads[0].Id == current?.Id)) continue;
            if (heads.Length > 1 || Playing(user.Id, id) || (state.Played && !heads[0].Played && !heads[0].ValidClear())
                || (current != null && !Same(current, state)) || (current == null && (state.Played || state.PlaybackPositionTicks > 0)))
            {
                conflicts.Add(new(id, items[id].Name, heads));
                continue;
            }
            if (!Same(heads[0], state)) changes++;
            if (apply && Write(user, id, heads[0]))
            {
                account.Applied[id] = heads[0];
                // A disconnected origin must not make us advertise a superseded local value again.
                account.Local.Remove(id);
            }
            else if (apply) pending.Add(heads[0]);
        }
        check?.AddRange(conflicts);
        if (apply)
        {
            account.Pending = pending.ToArray();
            account.Conflicts = conflicts;
            account.Offline = frame.Offline;
            account.LastSync = DateTimeOffset.UtcNow;
        }
        var digest = apply ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(groups.Keys.Order().Select(id => new
            {
                id, states[id].PlaybackPositionTicks, states[id].Played, items[id].RunTimeTicks,
                Changes = groups[id].Select(p => p.Id).Distinct().Order().ToArray()
            }).ToArray())));
        return new(store.Config.Name, changes, missing, conflicts.Count, ambiguous, digest);
    }

    internal bool CanSee(User user, Guid item) => library.GetItemById(item)?.IsVisibleStandalone(user) == true;

    internal bool Resolve(User user, SyncAccount account, Guid item, Guid choice, string version, SyncFrame frame)
    {
        if (frame.Offline.Length != 0 || !account.Conflicts.Any(c => c.Item == item && c.Version == version)) return false;
        var current = new List<SyncConflict>();
        Inspect(user, account, frame, false, current);
        var conflict = current.FirstOrDefault(c => c.Item == item && c.Version == version);
        var chosen = conflict?.Options.FirstOrDefault(p => p.Id == choice);
        if (conflict == null || chosen == null || !Write(user, item, chosen)) return false;
        account.ObserveClocks(conflict.Options);
        account.Local[item] = ProgressPoint.Decide(account.Node, ++account.Revision, chosen, conflict.Options);
        account.Imported.Remove(item);
        account.Applied.Remove(item);
        account.Conflicts.RemoveAll(c => c.Item == item);
        return true;
    }
}
