using System.Globalization;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// What the library knows about the entries of AniList and MyAnimeList.
internal sealed partial class SyncLibrary
{
    // The titles with any of these identifiers, whoever can see them.
    private Guid[] Identified(JellyfinDbContext db, HashSet<(string Service, string Id)> wanted)
    {
        var values = wanted.Select(w => w.Id).Distinct().ToArray();
        // Two services can have the same number for different titles.
        return values.Length == 0 ? [] : [.. db.Set<BaseItemProvider>().AsNoTracking().WhereOneOrMany(values, p => p.ProviderValue).Select(p => new { p.ItemId, p.ProviderId, p.ProviderValue }).AsEnumerable()
            .Where(p => Recommendations.ExternalIds(new Dictionary<string, string> { [p.ProviderId] = p.ProviderValue })?.Any(i => wanted.Contains((i.Key, i.Value))) == true)
            .Select(p => p.ItemId).Distinct()];
    }

    private static IQueryable<BaseItemEntity> Children(JellyfinDbContext db, Guid[] series) => db.Set<BaseItemEntity>().AsNoTracking().WhereOneOrMany(series.Select(s => (Guid?)s).ToArray(), e => e.SeriesId)
        .Where(e => e.Type == typeof(Episode).FullName && !e.IsVirtualItem && e.ParentIndexNumber != null && e.IndexNumber > 0);

    // The season and the number of every episode of this series, to know which source its numbers follow. Nobody sees them, so
    // it does not matter who can open them.
    internal (int Season, int Episode)[] Shelf(MediaKey title)
    {
        if (title.Series is not { Count: > 0 } ids) return [];
        using var db = database.CreateDbContext();
        var series = Identified(db, [.. ids.Select(i => (i.Key, i.Value))]);
        return series.Length == 0 ? [] : [.. Children(db, series).Select(e => new { e.ParentIndexNumber, e.IndexNumber }).Distinct().AsEnumerable().Select(e => (e.ParentIndexNumber!.Value, e.IndexNumber!.Value))];
    }

    // What the list of the user says about titles of this library: everything whose entry, found as when something is sent, is
    // one of these. A rating of an entry is of the whole series only when it is the one of its first season.
    internal (ImportRow[] Rows, int Skipped) Review(User user, int provider, AnimeMap? map, ProviderRow[] entries, Guid[] excluded)
    {
        var service = AnimeTarget.Service(provider);
        var wanted = entries.Select((e, order) => (Id: int.TryParse(e.Ids.GetValueOrDefault(service), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0, Entry: e, Order: order))
            .Where(e => e.Id > 0).DistinctBy(e => e.Id).ToDictionary(e => e.Id);
        if (wanted.Count == 0) return ([], entries.Length);
        var fixes = store.Read(user.Id, a => a.Fixes);
        var shelf = ProviderHub.Once(Shelf);
        AnimeTarget? Find(MediaKey media) => AnimeMap.Find(map, provider, media, fixes, shelf) is { } to && wanted.ContainsKey(to.Id) ? to : null;
        bool Watched(AnimeTarget to) => wanted[to.Id].Entry is { Score: null } entry && to.Last <= Math.Max(1, entry.Episodes);
        HashSet<(string, string)> places = [.. wanted.Keys.Select(id => (service, id.ToString(CultureInfo.InvariantCulture))),
            .. wanted.Keys.SelectMany(id => map?.Sources(provider, id) ?? []).Select(p => (p.Service, p.Id)),
            .. fixes.Where(f => f.Provider == provider && wanted.ContainsKey(f.Entry)).SelectMany(f => f.Ids).Select(i => (i.Key, i.Value))];

        var catalog = Catalog(user);
        var found = new List<(BaseItem Item, AnimeTarget To)>();
        using (var db = database.CreateDbContext())
        {
            var titles = catalog.Visible(Identified(db, places)).Values;
            found.AddRange(titles.OfType<Movie>().Select(m => (Item: (BaseItem)m, To: Identify(m) is { } media ? Find(media)! : null!)));
            var series = titles.OfType<Series>().ToDictionary(s => s.Id, s => Recommendations.ExternalIds(s.ProviderIds) ?? []);
            MediaKey Episode(Guid of, int season, int number) => new("Episode", [], series[of], season, number, 0, "");
            found.AddRange(titles.OfType<Series>().Select(s => (Item: (BaseItem)s, To: Find(Episode(s.Id, 1, 1)) is { Episode: 1 } to ? to : null!)));
            // Most episodes are of other entries, or have not been watched, and there is no need to open them.
            var episodes = Children(db, [.. series.Keys]).Select(e => new { e.Id, e.SeriesId, e.ParentIndexNumber, e.IndexNumber }).AsEnumerable()
                .Where(e => Find(Episode(e.SeriesId!.Value, e.ParentIndexNumber!.Value, e.IndexNumber!.Value)) is { } to && Watched(to)).Select(e => e.Id);
            foreach (var some in episodes.Chunk(500).ToArray())
                found.AddRange(catalog.Visible(some).Values.OfType<Episode>().Select(e => (Item: (BaseItem)e, To: Identify(e) is { } media ? Find(media)! : null!)));
        }
        var whole = ImportCatalog.Whole(found.Where(f => f.To != null && (wanted[f.To.Id].Entry.Score != null ? f.Item is not MediaBrowser.Controller.Entities.TV.Episode : f.Item is not Series && Watched(f.To)))
            .Select(f => f.Item)).ToHashSet();
        // Of two titles with the same place, such as two copies of a series, nobody knows which one it is.
        var usable = found.Where(f => f.To != null && whole.Contains(f.Item)).ToArray();
        var inputs = usable.GroupBy(f => (f.To.Id, f.To.Episode)).Where(g => g.Count() == 1).Select(g => g.Single())
            .OrderBy(f => wanted[f.To.Id].Order).ThenBy(f => f.To.Episode).ToArray();
        var changed = ProviderImport.Changes([.. inputs.Select(f => (f.Item.Id, f.Item.GetType().Name, wanted[f.To.Id].Entry.Score))], chunk => catalog.Resolve(chunk, true).Rows,
            id => excluded.Length == 0 || (library.GetItemById(id) is { } item && !Excluded(item, excluded)));
        return (changed, entries.Length - usable.Select(f => f.To.Id).Distinct().Count() + usable.Length - changed.Length);
    }

    // The film or the season of an item, for the user to say which entry it is. The numbers of TVDB and TMDB stay when the
    // identifier of the service is corrected.
    internal AnimeFix? Correct(User user, int provider, Guid item)
    {
        if (library.GetItemById(item) is not { } title || !title.IsVisibleStandalone(user) || Identify(title) is not { } media) return null;
        var all = (media.Kind == "Movie" ? media.Ids : media.Series) ?? [];
        var ids = all.Where(i => i.Key is "Tvdb" or "Tmdb" or "Imdb").ToDictionary();
        if (ids.Count == 0) ids = all;
        return ids.Count == 0 || (media.Kind == "Episode" && media.Season == null) ? null : new(provider, media.Kind, ids, media.Season, 1, 0, 1, "");
    }

    // The seasons and films that this account has watched, with the entry that each one has now.
    internal object[] Titles(User user, ProviderAccount p, AnimeMap? map)
    {
        var account = store.Read(user.Id, a => a);
        var shelf = ProviderHub.Once(Shelf);
        return [.. account.Local.Concat(account.Applied).Where(l => l.Value.Played && (p.Mask & l.Value.Category) != 0
                && (p.Deliveries.ContainsKey(l.Value.Delivery.Id) || p.Allowed(account.Node, l.Value.Delivery)))
            .Select(l => (Item: library.GetItemById(l.Key), l.Value.Media, At: l.Value.PlayedAt)).Where(l => l.Item is Movie or Episode && l.Item.IsVisibleStandalone(user) && !Excluded(l.Item, p.Exclude))
            .GroupBy(l => l.Item is Episode e ? (e.SeriesId, l.Media.Season) : (l.Item!.Id, null)).OrderByDescending(g => g.Max(l => l.At)).Take(200).Select(g =>
            {
                var one = g.First();
                var targets = g.OrderBy(l => l.Media.Episode).Select(l => (l.Media.Episode, To: AnimeMap.Find(map, p.Provider, l.Media, account.Fixes, shelf))).ToArray();
                var fixes = account.Fixes.Where(f => f.Provider == p.Provider && f.Covers(one.Media with { Episode = int.MaxValue })).OrderBy(f => f.From).ToArray();
                return (object)new
                {
                    Item = one.Item!.Id, one.Media.Kind, one.Media.Season, Name = one.Item is Episode episode ? episode.SeriesName ?? episode.Series?.Name ?? "" : one.Item.Name,
                    Anime = fixes.Length > 0 || targets.Any(t => t.To != null) || map?.Knows(p.Provider, one.Media) == true,
                    Entries = targets.Where(t => t.To != null).GroupBy(t => t.To!.Id).Select(e => new { Id = e.Key, From = e.First().Episode }).ToArray(),
                    Missing = targets.Count(t => t.To == null),
                    Fixes = fixes.Select(f => new { f.Entry, f.Title, f.From, f.Start }).ToArray()
                };
            })];
    }
}
