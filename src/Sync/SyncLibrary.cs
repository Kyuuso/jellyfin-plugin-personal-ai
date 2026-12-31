using System.Collections.Concurrent;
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
    internal User[] People() => [.. users.GetUsers().OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)];

    internal User? Owner(Guid id)
    {
        var user = users.GetUserById(id);
        return user == null || user.HasPermission(PermissionKind.IsDisabled) || !user.IsParentalScheduleAllowed()
            || !user.HasPermission(PermissionKind.EnableAllDevices) || !user.HasPermission(PermissionKind.EnableRemoteAccess)
            ? null : user;
    }

    // How many times something in the library has changed. A poll that has seen none since the last one does not have to
    // read it again. See PollGate.
    private long _changes;
    internal long Changes => Interlocked.Read(ref _changes);
    internal void Changed(object? sender, ItemChangeEventArgs? args) => Interlocked.Increment(ref _changes);

    internal void Watch(bool on)
    {
        if (on) { library.ItemAdded += Changed; library.ItemUpdated += Changed; library.ItemRemoved += Changed; }
        else { library.ItemAdded -= Changed; library.ItemUpdated -= Changed; library.ItemRemoved -= Changed; }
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
    // shows when they are in another library, and before any other cut. Different cuts do not share progress.
    private BaseItem? Main(BaseItem item, User user)
    {
        if (item is not Video { PrimaryVersionId: { } id } version) return item;
        var main = library.GetItemById(id) is { } first && first.IsVisibleStandalone(user) ? first
            : First(id, Catalog(user).Visible([.. version.GetAllVersions().Select(v => v.Id)]).Values);
        return main != null && SameCut(main, item) ? main : null;
    }

    private BaseItem? First(Guid main, IEnumerable<BaseItem> versions) =>
        versions.OrderBy(v => library.GetItemById(main) is { } file && !SameCut(file, v)).ThenBy(v => v.Id).FirstOrDefault();

    // Those of these titles that stand for themselves and their other versions. See Main.
    private HashSet<Guid> Whole(User user, IEnumerable<BaseItem> items) => items.GroupBy(ImportCatalog.Group)
        .Select(g => g.Any(i => i.Id == g.Key) || library.GetItemById(g.Key)?.IsVisibleStandalone(user) == true ? g.Key : First(g.Key, g)!.Id).ToHashSet();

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

    // Like Jellyfin, show the progress of the version played last, unless the main one already holds the known state, or its
    // mark still shows the title as watched.
    private Dictionary<Guid, VersionResumeData> Shown(User user, SyncAccount account, BaseItem[] items, Dictionary<Guid, UserItemData> own)
    {
        var shown = own.ToDictionary(o => o.Key, o => new VersionResumeData(o.Key, o.Value));
        var versions = Latest(user, items);
        foreach (var item in items)
        {
            if (!versions.TryGetValue(item.Id, out var last) || last.VersionId == item.Id || !own.TryGetValue(item.Id, out var state)
                || (state.Played && !last.UserData.Played)) continue;
            var known = account.Known(item.Id, Describe(item));
            if (known == null || !Same(known, state)) shown[item.Id] = last;
        }
        return shown;
    }

    // Whether a file is one of this title, which shows its state. See Main and Latest.
    private Func<Guid, bool> Within(BaseItem item, User user) => id => library.GetItemById(id) is { } file && Main(file, user)?.Id == item.Id
        && (item is Video { PrimaryVersionId: null } || file.IsVisibleStandalone(user));

    // What is being played now and has got past its half.
    private readonly ConcurrentDictionary<(Guid User, Guid Item), byte> _halfway = new();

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
        // Another file may stand for the title since the last poll, with an old state that would look like all that is known.
        if ((args.SaveReason == UserDataSaveReason.PlaybackStart || (args.SaveReason == UserDataSaveReason.UpdateUserData && !empty))
            && Describe(item) is { } title && !store.Read(user.Id, a => a.Has(item.Id))) FollowFiles(user, title);
        // A mark on the main version counts, whatever was played later.
        var main = args.Item.Id == item.Id;
        var playback = Playback(args.UserData);
        // Like Jellyfin, the version played last counts. Rating another one brings neither its old progress nor an empty one.
        if ((empty ? args.SaveReason != UserDataSaveReason.TogglePlayed : args.SaveReason is UserDataSaveReason.UpdateUserData or UserDataSaveReason.Import && !(main && playback.Played))
            && Latest(user, [item]).TryGetValue(item.Id, out var last) && last.VersionId != args.Item.Id)
        {
            // Without the file that had the known event, the title shows what another one has. An edit may be about to empty that
            // one too.
            if (empty && args.SaveReason != UserDataSaveReason.UpdateUserData)
                Put(account => account.Leave(item.Id, args.Item.Id, last.UserData.Played, last.VersionId));
            return;
        }
        // The title is still watched while its main version is, so playing another one again says nothing new. The mark may be
        // from before the connection.
        var again = !main && !playback.Played && data.GetUserData(user, item) is { Played: true };
        if (again) playback = playback with { Played = true };
        // Seeking to the end is not watching it. What the player says on the way tells them apart.
        var whole = false;
        if (args.SaveReason == UserDataSaveReason.PlaybackStart) _halfway.TryRemove((user.Id, item.Id), out _);
        else if (args.SaveReason == UserDataSaveReason.PlaybackProgress && args.UserData.PlaybackPositionTicks * 2 > args.Item.RunTimeTicks) _halfway[(user.Id, item.Id)] = 0;
        else if (args.SaveReason == UserDataSaveReason.PlaybackFinished) whole = _halfway.TryRemove((user.Id, item.Id), out _);
        Put(account => (whole && !again && account.Repeat(item.Id, Describe(item), playback, DateTimeOffset.UtcNow)) | account.Observe(item.Id, Describe(item), playback, again && args.SaveReason != UserDataSaveReason.Import ? LocalChange.Start : args.SaveReason switch
        {
            UserDataSaveReason.TogglePlayed => LocalChange.Mark,
            UserDataSaveReason.UpdateUserData => LocalChange.Edit,
            UserDataSaveReason.PlaybackStart => LocalChange.Start,
            UserDataSaveReason.Import => LocalChange.Import,
            _ => LocalChange.Playback
        }, args.Item.Id, Within(item, user)));

        void Put(Func<SyncAccount, bool> change)
        {
            if (args.SaveReason == UserDataSaveReason.PlaybackProgress) store.Progress(user.Id, change);
            else store.Record(user.Id, change);
        }
    }

    // Writes what the user has confirmed or undone, which is not activity. The account learns what the titles of the files
    // whose marks change show then. With none of them, as for a rating, there is nothing to learn.
    internal bool Import(User user, BaseItem[] files, bool undo, Func<bool> write) => store.Import(user.Id, write, files.Length == 0 ? null : account =>
    {
        foreach (var item in files.Select(f => Main(f, user)).OfType<BaseItem>().Where(i => i.IsVisibleStandalone(user)).DistinctBy(i => i.Id))
        {
            var shown = Shown(user, account, [item], data.GetUserDataBatch([item], user))[item.Id];
            account.Import(item.Id, Describe(item), Playback(shown.UserData), undo, shown.VersionId, Within(item, user));
        }
    });

    private ImportCatalog Catalog(User user) => new(library, data, database, user);

    internal (ImportRow[] Rows, int Skipped) Review(User user, ProviderRow[] entries, Guid[] excluded)
    {
        var catalog = Catalog(user);
        var source = entries.DistinctBy(e => e.Kind + "/" + string.Join("/", e.Ids.OrderBy(p => p.Key))).ToArray();
        if (source.Length == 0) return ([], 0);
        var matches = catalog.Resolve(source.Select(e => new ImportInput(e.Kind, ProviderIds: e.Ids)).ToArray(), false, partial: true).Results;
        var inputs = new List<(Guid Id, string Type, double? Rating)>();
        int skipped = 0;
        foreach (var m in matches)
        {
            if (m.Id == null) { skipped++; continue; }
            inputs.Add((Guid.Parse(m.Id), source[m.Index].Kind, source[m.Index].Score));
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
            store.Excluded.Follow(follow);
            foreach (var owner in owners)
                if (store.Read(owner, a => a.Excluded()) is { Length: > 0 } ids && !follow(ids).SequenceEqual(ids))
                    store.UpdateExisting(owner, a => a.Exclude(follow));
        });
    }

    internal bool Excluded(BaseItem item, Guid[] excluded) => excluded.Length > 0 &&
        store.Libraries.Excludes(excluded, library.GetCollectionFolders(item).Select(f => f.Id), item.Path);

    // What is known about a title whose file was replaced by one with another name passes to its new ID. When another version
    // stands for it now, it passes to that one. See Main. With a title, only what can be about it.
    internal void FollowFiles(User user, MediaKey? title = null)
    {
        var account = store.Read(user.Id, a => a);
        var known = account.Identities().Where(k => title?.Compatible(k.Media) != false).ToArray();
        if (known.Length == 0) return;
        Dictionary<Guid, Guid?> present;
        HashSet<Guid> mains;
        using (var db = database.CreateDbContext())
        {
            var (files, ids) = (db.Set<BaseItemEntity>().AsNoTracking(), known.Select(k => k.Item).Distinct().ToArray());
            present = files.WhereOneOrMany(ids, e => e.Id).Select(e => new { e.Id, e.PrimaryVersionId }).ToDictionary(e => e.Id, e => e.PrimaryVersionId);
            mains = files.WhereOneOrMany(ids.Select(i => (Guid?)i).ToArray(), e => e.PrimaryVersionId).Select(e => e.PrimaryVersionId!.Value).ToHashSet();
        }
        mains.RemoveWhere(id => library.GetItemById(id)?.IsVisibleStandalone(user) == true);
        // The main version of a file that is not, and of one that the user does not see any more.
        Guid? Main(Guid item) => present.TryGetValue(item, out var main) ? main ?? (mains.Contains(item) ? item : null) : null;
        var gone = known.Where(k => !present.ContainsKey(k.Item) || Main(k.Item) != null).ToArray();
        if (gone.Length == 0) return;
        var recorded = account.Recorded().ToHashSet();
        var titles = Catalog(user).Visible(Known(gone.Select(g => g.Media).ToArray())).Values.ToArray();
        if (titles.Length == 0) return;
        var whole = Whole(user, titles);
        var items = titles.Where(i => whole.Contains(i.Id)).Select(i => (i.Id, Media: Describe(i), Group: ImportCatalog.Group(i))).Where(i => i.Media != null).ToArray();
        // Jellyfin keeps the state of a replaced file for some time. See SyncAccount.Movable. This has to be the same reading as
        // in "Inspect", which may be late for a copy that was already there.
        var values = Shown(user, account, titles, data.GetUserDataBatch(titles, user));
        var versions = Latest(user, titles);
        var moves = new List<(Guid From, Guid To, long Shown, Guid File)>();
        foreach (var (from, media) in gone)
        {
            var fit = items.Where(i => i.Media!.Compatible(media) && (Main(from) is not { } main || i.Group == main))
                .ToLookup(i => recorded.Contains(i.Id), i => i.Id);
            if ((fit[false].Any() ? fit[false] : fit[true]).ToArray() is not [var to]) continue;
            var state = versions.TryGetValue(to, out var last) && last.VersionId == from ? last : values[to];
            if (account.Movable(from, to, Playback(state.UserData).Value)) moves.Add((from, to, Playback(state.UserData).Value, state.VersionId));
        }
        if (moves.Count > 0) store.UpdateExisting(user.Id, a => moves.Count(m => a.Move(m.From, m.To, m.Shown, m.File, Within(titles.First(t => t.Id == m.To), user))));
    }

    internal SyncFrame Restrict(User user, LinkRules rules, SyncFrame frame)
    {
        if (rules.Exclude is not { Length: > 0 } excluded || frame.Points.Length == 0) return frame;
        Learn(user, excluded);
        // A title may have lost identifiers while it was in an excluded library, or it was deleted. Another server may have more
        // identifiers of what is played in one of them, and what is played here has the ones of that moment.
        var offered = frame.Points.SelectMany(p => p.Media.Keys()).ToHashSet();
        var account = store.Read(user.Id, a => a);
        var known = account.Local.Where(l => !account.Renamed.Contains(l.Value.Id)).Concat(account.Applied).Where(p => p.Value.Media.Keys().Any(offered.Contains)).ToDictionary(p => p.Key, p => p.Value.Media);
        var kept = store.Excluded.Find(user.Id, excluded, offered, known.Keys);
        Guid[] ids = [.. Known(frame.Points.Select(p => p.Media).ToArray()).Union(kept.Select(t => t.Item))];
        // What is played in any version of a title is recorded under the main one, and each file may be in another library and
        // have other identifiers.
        if (ids.Length > 0) using (var db = database.CreateDbContext())
        {
            var files = db.Set<BaseItemEntity>().AsNoTracking();
            ids = [.. ids.Union(files.WhereOneOrMany(ids, e => e.Id).Where(e => e.PrimaryVersionId != null).Select(e => e.PrimaryVersionId!.Value))];
            ids = [.. ids.Union(files.WhereOneOrMany(ids.Select(i => (Guid?)i).ToArray(), e => e.PrimaryVersionId).Select(e => e.Id))];
        }
        // Without the user's own filter, since an excluded library stays excluded when its owner stops seeing it.
        var items = ids.Length == 0 ? [] : library.GetItemList(new InternalItemsQuery
            {
                ItemIds = ids, IsVirtualItem = false, EnableTotalRecordCount = false, IncludeOwnedItems = true,
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode]
            });
        var closed = items.Where(item => Excluded(item, excluded)).Select(ImportCatalog.Group).ToHashSet();
        var found = items.ToDictionary(i => i.Id);
        var blocked = items.Where(i => closed.Contains(ImportCatalog.Group(i))).Select(Identify).OfType<MediaKey>().SelectMany(k => k.AllKeys()).ToHashSet();
        // The same goes for what was there, unless it is in another library now.
        var stored = Stored(kept.Select(t => t.Item).ToArray());
        var gone = new HashSet<string>();
        foreach (var (item, media) in kept)
        {
            var file = stored.Contains(item) ? found.GetValueOrDefault(item) ?? library.GetItemById(item) : null;
            // Its library may be another one now.
            if (file != null && !Excluded(file, excluded) && !closed.Contains(ImportCatalog.Group(file))) continue;
            var keys = stored.Contains(item) ? blocked : gone;
            keys.UnionWith(media.AllKeys());
            if (known.TryGetValue(item, out var played) && (account.Local.ContainsKey(item) || played.SameTitle(media))) keys.UnionWith(played.AllKeys());
        }
        var open = Index(items.Where(i => !closed.Contains(ImportCatalog.Group(i))).Select(Identify).OfType<MediaKey>());
        return frame.Only(p => !p.Media.Keys().Any(blocked.Contains) && (!p.Media.Keys().Any(gone.Contains) || Has(open, p.Media)));
    }

    // Before an account excludes a library, even with nothing to share yet. What is deleted from any library before this
    // knows what each one has is taken for one of the excluded ones.
    internal void Learn(User user, Guid[]? excluded)
    {
        if (excluded is { Length: > 0 } && !store.Excluded.Knows(user.Id, excluded)) Remember(user.Id, excluded);
    }

    // Keeps up to date what the excluded libraries have. See ExcludedTitles. The rules of an account may not be saved yet.
    internal void Remember(Guid? user = null, Guid[]? rules = null)
    {
        var owners = store.Owners();
        var rows = owners.SelectMany(o => store.Read(o, a => a.Excluded()).Select(l => (Library: l, Owner: o))).ToList();
        if (user is { } mine) rows.AddRange((rules ?? []).Select(l => (l, mine)));
        // An account whose file could not be read may be restored later.
        var absent = store.Excluded.Current.Libraries.SelectMany(l => l.Value.Except(owners).Select(o => (l.Key, o))).ToArray();
        if (absent.Length > 0 && store.Stored() is var stored) rows.AddRange(absent.Where(r => stored.Contains(r.o)));
        var excluded = rows.GroupBy(r => r.Library).ToDictionary(g => g.Key, g => g.Select(r => r.Owner).Distinct().ToArray());
        store.Excluded.Update(excluded, (from, since) => Contents([.. excluded.Keys], from, since), owner =>
        {
            var titles = store.Read(owner, a => a.Titled().ToArray());
            var present = Stored(titles.Select(t => t.Item).ToArray());
            return titles.Where(t => !present.Contains(t.Item));
        }, id => store.Libraries.Current.Folders.GetValueOrDefault(id) ?? []);
    }

    // The series whose episodes have been read since they were saved. Only used while the list is updated.
    private Dictionary<Guid, DateTime> _series = [];

    // What there is in one of these libraries, or in all of them, or what was saved in any of them since a date.
    private IEnumerable<(Guid Item, Guid[] Libraries, MediaKey Media)> Contents(Guid[] excluded, Guid? from, DateTime since)
    {
        IReadOnlyList<BaseItem> Read(Action<InternalItemsQuery> only)
        {
            var query = new InternalItemsQuery { Recursive = true, IsVirtualItem = false, EnableTotalRecordCount = false, IncludeOwnedItems = true, GroupByPresentationUniqueKey = false,
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode] };
            only(query);
            return library.GetItemList(query);
        }
        // A library that does not exist any more only says where its folders are.
        var items = Read(q => { if (from == null) q.MinDateLastSaved = since == default ? null : since; else if (library.GetItemById(from.Value) != null) q.ParentId = from.Value; });
        if (items.Count == 0) yield break;
        // Jellyfin does not save the episodes again when the identifiers of their series change.
        var saved = since == default ? [] : items.OfType<Series>().DistinctBy(s => s.Id).ToDictionary(s => s.Id);
        var changed = saved.Values.Where(s => !_series.TryGetValue(s.Id, out var last) || last != s.DateLastSaved).Select(s => s.Id).ToHashSet();
        // After a refresh of the whole library, reading all of it takes less than asking for so many.
        if (changed.Where(id => Excluded(saved[id], excluded)).ToArray() is { Length: > 0 } inside) items = [.. items, .. Read(q => q.AncestorIds = inside.Length > 100 ? [] : inside)];
        ILookup<Guid, Guid> versions;
        // Those of an open series may be grouped with others.
        Guid[] grouped;
        using (var db = database.CreateDbContext())
        {
            var stored = db.Set<BaseItemEntity>().AsNoTracking();
            var rows = stored.Where(e => e.PrimaryVersionId != null).Select(e => new { e.Id, Main = e.PrimaryVersionId!.Value, e.SeriesId,
                MainSeries = stored.Where(m => m.Id == e.PrimaryVersionId).Select(m => m.SeriesId).FirstOrDefault() }).ToArray();
            versions = rows.ToLookup(e => e.Main, e => e.Id);
            grouped = [.. rows.Where(e => changed.Contains(e.SeriesId ?? default) || changed.Contains(e.MainSeries ?? default)).Select(e => e.Main)];
        }
        var read = items.DistinctBy(i => i.Id).ToDictionary(i => i.Id);
        // One version in an excluded library is enough for all of them, and Jellyfin only saves the one that changes.
        foreach (var main in read.Values.Select(ImportCatalog.Group).Union(grouped))
        {
            var files = versions[main].Prepend(main).Select(id => read.GetValueOrDefault(id) ?? library.GetItemById(id)).OfType<BaseItem>().ToArray();
            Guid[] libraries = [.. excluded.Where(l => files.Any(f => Excluded(f, [l])))];
            if (libraries.Length == 0) continue;
            foreach (var file in files)
                if (Identify(file) is { } media) yield return (file.Id, libraries, media);
        }
        _series = saved.ToDictionary(s => s.Key, s => s.Value.DateLastSaved);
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
        // What is shared from now on is what there is in this moment, under the files that there are now.
        if (preview == null) FollowFiles(user);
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
        // A title that is behind what is known has nothing to say about it.
        var rows = titles.Where(i => values.ContainsKey(i.Id) && !known.IsBehind(i.Id, Describe(i), Playback(values[i.Id].UserData), values[i.Id].VersionId, Within(i, user)))
            .Select(i => (i.Id, history.ContainsKey(i.Id) ? Describe(i) : null, Playback(values[i.Id].UserData), values[i.Id].VersionId)).ToArray();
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
        var hidden = account.Local.Keys.Where(id => !visible.ContainsKey(id)).ToArray();
        var present = Stored(hidden);
        var kept = present.Count == 0 ? [] : library.GetItemList(new InternalItemsQuery
            {
                ItemIds = [.. present], EnableTotalRecordCount = false, IncludeOwnedItems = true, GroupByPresentationUniqueKey = false,
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode]
            }).ToDictionary(i => i.Id, Describe);
        // One without identifiers now does not say which title it is.
        var renamed = account.Local.Where(l => (titles.GetValueOrDefault(l.Key) ?? kept.GetValueOrDefault(l.Key)) is { } key ? !key.SameTitle(l.Value.Media) : account.Renamed.Contains(l.Value.Id))
            .Select(l => l.Value.Id).ToHashSet();
        if (!renamed.SetEquals(account.Renamed))
            store.UpdateExisting(user.Id, a =>
            {
                // Only what this copy of the account has seen.
                a.Renamed.ExceptWith(account.Renamed.Concat(account.Local.Values.Select(p => p.Id)).Except(renamed));
                a.Renamed.UnionWith(renamed);
                return true;
            });
        var points = account.Local.Where(pair => !account.Imported.ContainsKey(pair.Key) && titles.TryGetValue(pair.Key, out var key)
            && key != null && key.Compatible(pair.Value.Media)).Select(pair => pair.Value)
            .Concat(Deleted(account, hidden.Where(id => !present.Contains(id)))).ToArray();
        return new([account.Node], points, [], revisions);
    }

    // What the user played here is still true after deleting the file, which many do as soon as they have seen it. The other
    // servers may not have asked yet. When its title came back with another ID, only the last event counts. One that was
    // identified as another title before is not about this one.
    private static ProgressPoint[] Deleted(SyncAccount account, IEnumerable<Guid> items)
    {
        var deleted = items.Where(id => !account.Imported.ContainsKey(id)).Select(id => account.Local[id]).Where(p => !account.Renamed.Contains(p.Id)).ToArray();
        if (deleted.Length == 0) return [];
        var index = account.Local.Values.SelectMany(p => p.Media.Keys().Select(k => (k, p))).ToLookup(e => e.k, e => e.p);
        return deleted.Where(p => !p.Media.Keys().SelectMany(k => index[k]).Any(q => q.Sequence > p.Sequence && q.Media.Compatible(p.Media))).ToArray();
    }

    private Dictionary<Guid, BaseItem> Candidates(User user, ProgressPoint[] points) => Catalog(user).Visible(Known(points.Select(p => p.Media).ToArray()));

    // The same titles with the identifiers that this server has too.
    internal ProgressPoint[] Named(User user, ProgressPoint[] points)
    {
        var index = Index(Candidates(user, points).Values.Select(Describe).OfType<MediaKey>());
        return [.. points.Select(p => p with { Media = p.Media.Keys().SelectMany(k => index[k]).Where(p.Media.SameTitle).Aggregate(p.Media, (all, here) => all.After(here)) })];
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

    private bool Write(User user, SyncAccount account, BaseItem item, ProgressPoint point, UserItemData state)
    {
        if (Playing(user.Id, item.Id) || !item.IsVisibleStandalone(user) ||
            point.Position >= item.RunTimeTicks.GetValueOrDefault()) return false;
        if (state.Played && !point.Played && !point.ValidClear()) return false;
        var (link, before) = (Remembered(user, account, point), Kept(state));
        // The clock of the other server can be ahead, and what is played here next would seem to be older.
        var now = DateTime.UtcNow;
        var updated = new UserItemData
        {
            Key = state.Key, AudioStreamIndex = state.AudioStreamIndex, SubtitleStreamIndex = state.SubtitleStreamIndex,
            IsFavorite = state.IsFavorite, Rating = state.Rating, PlayCount = state.PlayCount,
            Played = point.Played, PlaybackPositionTicks = point.Position,
            LastPlayedDate = point.ValidClear() || point.PlayedAt == DateTimeOffset.UnixEpoch ? state.LastPlayedDate
                : point.PlayedAt.UtcDateTime < now ? point.PlayedAt.UtcDateTime : now
        };
        // Jellyfin offers the version with the last date, which must be this one now, although the user played another one later.
        var last = Latest(user, [item]).GetValueOrDefault(item.Id);
        if (point.Value > 0 && last != null && item is Video title && data.GetUserDataBatch([.. title.GetAllVersions().Where(v => v.Id != item.Id && SameCut(item, v))], user)
            .Values.Where(s => s.Played || s.PlaybackPositionTicks > 0).Max(s => s.LastPlayedDate) is { } at && !(updated.LastPlayedDate > at)) updated.LastPlayedDate = at.AddTicks(1);
        // A title that already holds this state keeps its own date, unless it is another version that shows it.
        if (!Same(point, state) || (last != null && last.VersionId != item.Id))
            data.SaveUserData(user, item, updated, UserDataSaveReason.Import, CancellationToken.None);
        if (link is { } first) Note(user, account, first, item, before);
        // Like Jellyfin, finishing or clearing a title applies to all its versions. Otherwise an old one would still ask to resume.
        // Another cut keeps its progress, but its mark would still show the whole title as watched.
        if ((point.Played || point.ValidClear()) && item is Video video && (video.PrimaryVersionId != null || data.GetResumeUserData(user, item) != null))
            foreach (var version in video.GetAllVersions())
                if (version.Id != item.Id && data.GetUserData(user, version) is { } old && !Same(point, old) && SameCut(item, version) is var same
                    && (same || (point.ValidClear() && old.Played)))
                {
                    var had = Kept(old);
                    data.SaveUserData(user, version, new UpdateUserItemDataDto { Played = point.Played, PlaybackPositionTicks = same ? 0 : old.PlaybackPositionTicks },
                        UserDataSaveReason.Import);
                    if (link is { } also) Note(user, account, also, version, had);
                }
        return true;
    }

    // Resolve candidates and read the library against an immutable snapshot, before taking the owner's commit lock.
    internal Inspection Inspect(User user, SyncAccount account, SyncFrame frame, bool preview = true, bool names = false)
    {
        var changed = new List<(BaseItem Item, DateTimeOffset At)>();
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
            var state = states[id].UserData;
            // Starting it again and stopping at once empties the title, but is not progress of its own. Neither is what is left
            // from before the known event, in another of its versions or in the one that has taken its place.
            var behind = account.IsBehind(id, Describe(items[id]), Playback(state), states[id].VersionId, Within(items[id], user));
            var older = behind || (current != null && !state.Played && versions.ContainsKey(id) && state.LastPlayedDate < current.PlayedAt.UtcDateTime);
            var restarted = account.IsRestarted(id) ? behind || state is { Played: false, PlaybackPositionTicks: 0 }
                : older && account.Expected(id) == current!.Value;
            // The file that has taken its place still needs what others had played.
            var again = behind && restarted && account.Applied.ContainsKey(id) && account.HasLost(id, Within(items[id], user)) && !account.IsRestarted(id) && !Playing(user.Id, id);
            if (head != null && head.Id == current?.Id && (!again || Same(head, state)))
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
                changed.Add((items[id], heads.Max(h => h.PlayedAt)));
                continue;
            }
            if (!Same(head, state))
            {
                changes++;
                changed.Add((items[id], head.PlayedAt));
            }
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
                id, states[id].UserData.PlaybackPositionTicks, states[id].UserData.Played, items[id].RunTimeTicks,
                Changes = groups[id].Select(p => p.Id).Distinct().Order().ToArray()
            }).ToArray())));
        return new(new(store.Config.Name, changes, missing, conflicts.Count, ambiguous, digest, account.Node, names ? SyncPreview.Some(changed.OrderByDescending(c => c.At).Select(c => c.Item is Episode e ? e.SeriesName : c.Item.Name)) : null), conflicts, pending, writes, known);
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
            // A decision that arrived before what it is about.
            var proven = frame.Points.Where(p => p.DecisionOrigin != null && !p.Unproven).Select(p => p.Id).ToHashSet();
            foreach (var (item, p) in account.Applied.Where(p => p.Value.Unproven && proven.Contains(p.Value.Id)).ToArray()) account.Applied[item] = p with { Unproven = false };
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
                // A recalled option only keeps the question open. Without its server it is not applied. What is already known
                // here is only written again.
                if (!live.Contains(point.Id) && account.Known(item.Id)?.Id != point.Id)
                {
                    plan.Conflicts.AddRange(snapshot.Conflicts.Where(c => c.Item == item.Id));
                    continue;
                }
                // The user can rate or play a title while the previous ones are written. Read each one just before its turn.
                if (!data.GetUserDataBatch([item], user).TryGetValue(item.Id, out var state) || Playback(state) != before ||
                    !Write(user, account, item, point, state))
                {
                    plan.Pending.Add(point);
                    continue;
                }
                account.Accept(item.Id, point, covered);
            }
        }
    }

    internal const int WritesAtOnce = 50;

    // The first differences between two accounts that were linked by themselves, without asking. What was watched wins over
    // what is half way, and then what was played last. The other server decides the same, even at the same time. Something
    // played since then, that the other server cannot see, or that one of the sides was already asking about, is still a question.
    internal void Settle(User user, SyncFrame frame, CancellationToken ct)
    {
        var snapshot = store.Read(user.Id, a => a);
        var links = snapshot.Links.Where(l => l.Settle != null && frame.Nodes.Contains(l.Other)).ToArray();
        if (links.Length == 0) return;
        static bool Agreed(IEnumerable<ProgressPoint> side) => side.Select(p => (p.Value, p.ClearedCategory)).Distinct().Count() < 2;
        var sides = links.Select(l => (Known: l.Reviewed.ToHashSet(), Theirs: l.Settle!.ToHashSet())).ToArray();
        var open = snapshot.Conflicts.Where(c => c.Local == null && sides.Any(s => c.Options.All(o => s.Known.Contains(o.Id))
            && Agreed(c.Options.Where(o => s.Theirs.Contains(o.Id))) && Agreed(c.Options.Where(o => !s.Theirs.Contains(o.Id))))).ToArray();
        foreach (var part in open.Chunk(WritesAtOnce))
        {
            ct.ThrowIfCancellationRequested();
            store.Update(user.Id, account =>
            {
                var titles = part.Select(c => library.GetItemById(c.Item)).OfType<BaseItem>().Where(t => t.IsVisibleStandalone(user)).ToArray();
                var own = data.GetUserDataBatch(titles, user);
                var shown = Shown(user, account, titles, own);
                foreach (var title in titles)
                {
                    if (account.Conflicts.Find(c => c.Item == title.Id) is not { Local: null } conflict || Describe(title) is not { } media
                        || conflict.Version != part.First(c => c.Item == title.Id).Version) continue;
                    var known = account.Known(title.Id, media);
                    var state = shown[title.Id].UserData;
                    if (known == null ? state.Played || state.PlaybackPositionTicks > 0 : !Same(known, state) || conflict.Options.All(o => o.Id != known.Id)) continue;
                    var chosen = conflict.Choices().OrderByDescending(p => p.Played).ThenByDescending(p => p.PlayedAt).ThenBy(p => p.Id).FirstOrDefault();
                    if (chosen != null && media.Compatible(chosen.Media) && Write(user, account, title, chosen, own[title.Id])) account.Choose(conflict, chosen);
                }
                return true;
            });
        }
        store.Update(user.Id, a =>
        {
            for (var i = 0; i < a.Links.Count; i++)
                if (links.Any(l => l.Id == a.Links[i].Id)) a.Links[i] = a.Links[i] with { Settle = null };
            return true;
        });
    }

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
            var shown = Shown(user, snapshot, [title], own)[item];
            if (conflict.Local != null && Playback(shown.UserData) != conflict.Local) return false;
            if (choice == Guid.Empty && conflict.Local != null)
            {
                account.KeepLocal(conflict, media, shown.VersionId);
                return true;
            }
            var chosen = conflict.Options.FirstOrDefault(p => p.Id == choice);
            if (chosen == null || !media.Compatible(chosen.Media) || !Write(user, account, title, chosen, own[item])) return false;
            account.Choose(conflict, chosen);
            return true;
        }, snapshot);
    }
}
