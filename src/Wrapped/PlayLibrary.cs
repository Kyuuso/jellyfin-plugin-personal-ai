using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// The whole library, whatever each user can see now: the history is theirs. The covers are the ones that depend on their access.
internal sealed class PlayLibrary(IDbContextFactory<JellyfinDbContext> database)
{
    internal IEnumerable<PlayTitle> Titles()
    {
        string movie = typeof(Movie).FullName!, series = typeof(Series).FullName!, episode = typeof(Episode).FullName!, song = typeof(Audio).FullName!;
        using var db = database.CreateDbContext();
        var rows = db.Set<BaseItemEntity>().AsNoTracking()
            .Where(e => (e.Type == movie || e.Type == series || e.Type == episode || e.Type == song)
                && !e.IsVirtualItem && e.PrimaryVersionId == null && e.ExtraType == null)
            .Select(e => new { e.Id, e.Type, e.Name, e.OriginalTitle, e.ProductionYear, e.Genres, e.SeriesId, e.ParentIndexNumber, e.IndexNumber,
                e.Artists, e.AlbumArtists, e.Album }).ToArray();
        // An episode is found by its number, so its own IDs are not needed.
        var ids = db.Set<BaseItemProvider>().AsNoTracking()
            .Where(p => p.Item.Type == movie || p.Item.Type == series)
            .Select(p => new { p.ItemId, p.ProviderId, p.ProviderValue }).ToArray().ToLookup(p => p.ItemId);
        return [.. rows.Select(e => new PlayTitle(e.Id, e.Type == movie ? "Movie" : e.Type == series ? "Series" : e.Type == episode ? "Episode" : "Audio",
            e.Name ?? "", e.OriginalTitle, e.ProductionYear, List(e.Genres),
            Recommendations.ExternalIds(ids[e.Id].DistinctBy(p => p.ProviderId).ToDictionary(p => p.ProviderId, p => p.ProviderValue)) ?? [],
            e.SeriesId, e.ParentIndexNumber, e.IndexNumber, [.. List(e.Artists), .. List(e.AlbumArtists)], e.Album))];
    }

    // The theme song of each title that has one, by the ID of the title.
    internal Dictionary<Guid, Guid> Themes(IReadOnlySet<Guid> titles)
    {
        if (titles.Count == 0) return [];
        using var db = database.CreateDbContext();
        return db.Set<BaseItemEntity>().AsNoTracking().Where(e => e.ExtraType == BaseItemExtraType.ThemeSong && e.OwnerId != null)
            .Select(e => new { e.Id, Owner = e.OwnerId!.Value }).ToArray()
            .Where(e => titles.Contains(e.Owner)).OrderBy(e => e.Id).DistinctBy(e => e.Owner).ToDictionary(e => e.Owner, e => e.Id);
    }

    private static string[] List(string? value) => value?.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
}
