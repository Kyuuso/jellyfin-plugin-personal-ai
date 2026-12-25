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
    // The season and the number of every episode of this series, to know which source its numbers follow. Nobody sees them, so
    // it does not matter who can open them.
    internal (int Season, int Episode)[] Shelf(MediaKey title)
    {
        if (title.Series is not { Count: > 0 } ids) return [];
        using var db = database.CreateDbContext();
        var values = ids.Values.ToArray();
        var named = db.Set<BaseItemProvider>().AsNoTracking().Where(p => values.Contains(p.ProviderValue)).Select(p => new { p.ItemId, p.ProviderId, p.ProviderValue }).AsEnumerable()
            .Where(p => Recommendations.ExternalIds(new Dictionary<string, string> { [p.ProviderId] = p.ProviderValue })?.Any(i => ids.GetValueOrDefault(i.Key) == i.Value) == true)
            .Select(p => (Guid?)p.ItemId).Distinct().ToArray();
        return [.. db.Set<BaseItemEntity>().AsNoTracking().Where(e => named.Contains(e.SeriesId) && !e.IsVirtualItem && e.Type == typeof(Episode).FullName
            && e.ParentIndexNumber != null && e.IndexNumber != null).Select(e => new { e.ParentIndexNumber, e.IndexNumber }).Distinct().AsEnumerable()
            .Select(e => (e.ParentIndexNumber!.Value, e.IndexNumber!.Value))];
    }
}
