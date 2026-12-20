using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.PersonalAI;

internal sealed class LibraryFeed(ILibraryManager library, IUserDataManager data, User user,
    int start, int limit, CancellationToken cancellation)
{
    internal object Read(string route, Scopes permissions)
    {
        var result = new Dictionary<string, object> { ["startIndex"] = start, ["limit"] = limit };
        var profile = new List<Media>();
        foreach (var section in new[] { "History", "Favorites", "Progress", "Library" })
        {
            if (!permissions.Allows(section) || (route != section && route != "Context" && route != "Profile")
                || (section == "Library" && route == "Profile")) continue;
            cancellation.ThrowIfCancellationRequested();
            var items = Query(section);
            var rows = Project(items.Items, section, permissions);
            if (section != "Library") profile.AddRange(rows);
            if (route == "Profile") continue;
            result[section] = new
            {
                Total = items.TotalRecordCount,
                Items = route == "Context" ? (object)Recommendations.Group(rows) : rows
            };
        }

        if (permissions.Allows("Profile") && route is "Context" or "Profile")
            result["Profile"] = new { Genres = Recommendations.Genres(profile) };
        if (permissions.Stats && route is "Context" or "Stats")
        {
            var stats = new Dictionary<string, object>
            {
                ["MoviesWatched"] = Query("History", BaseItemKind.Movie).TotalRecordCount,
                ["EpisodesWatched"] = Query("History", BaseItemKind.Episode).TotalRecordCount
            };
            // A statistics-only grant must never identify the titles behind the totals.
            if (permissions.History)
            {
                var top = Project(Query("Ranking").Items, "Ranking", permissions);
                stats["MostPlayed"] = top.Where(i => i.PlayCount > 0)
                    .Select(i => new { i.Id, i.Title, i.Type, i.Year, i.Season, i.Episode, i.PlayCount }).ToArray();
            }
            result["Stats"] = stats;
        }
        return result;
    }

    private MediaBrowser.Model.Querying.QueryResult<BaseItem> Query(string section, BaseItemKind? countType = null)
    {
        // Use the same user root and filters as Jellyfin's ItemsController. Never query as an admin.
        return library.GetUserRootFolder().GetItems(new InternalItemsQuery(user)
        {
            Recursive = true,
            IncludeItemTypes = countType != null ? [countType.Value] : section switch
            {
                "Favorites" => [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode],
                "Library" => [BaseItemKind.Movie, BaseItemKind.Series],
                _ => [BaseItemKind.Movie, BaseItemKind.Episode]
            },
            IsPlayed = section is "History" or "Ranking" ? true : null,
            IsFavorite = section == "Favorites" ? true : null,
            IsResumable = section == "Progress" ? true : null,
            IsVirtualItem = false,
            CollapseBoxSetItems = false,
            OrderBy = section switch
            {
                "Ranking" => [(ItemSortBy.PlayCount, SortOrder.Descending), (ItemSortBy.SortName, SortOrder.Ascending)],
                "History" or "Progress" => [(ItemSortBy.DatePlayed, SortOrder.Descending), (ItemSortBy.SortName, SortOrder.Ascending)],
                _ => [(ItemSortBy.SortName, SortOrder.Ascending)]
            },
            EnableTotalRecordCount = section != "Ranking",
            StartIndex = countType != null || section == "Ranking" ? 0 : start,
            Limit = countType != null ? 1 : section == "Ranking" ? 10 : limit
        });
    }

    private Media[] Project(IReadOnlyList<BaseItem> items, string section, Scopes permissions)
    {
        cancellation.ThrowIfCancellationRequested();
        if (items.Count == 0) return [];
        var ratings = permissions.Ratings && section is "History" or "Progress" or "Favorites";
        var completion = permissions.History && permissions.Progress && section is "History" or "Progress";
        // The parent lookup is separate from the filtered query. Check each show before using it.
        var parents = items.OfType<Episode>().Select(e => e.Series).OfType<Series>()
            .DistinctBy(s => s.Id).Where(s => s.IsVisibleStandalone(user)).ToDictionary(s => s.Id);
        var states = ratings || section is "History" or "Progress" or "Ranking"
            ? data.GetUserDataBatch(ratings ? items.Concat(parents.Values).DistinctBy(i => i.Id).ToArray() : items, user)
            : null;
        var counts = completion && parents.Count > 0
            ? library.GetPlayedAndTotalCountBatch(parents.Keys.ToArray(), user) : null;
        return items.Select(item =>
        {
            cancellation.ThrowIfCancellationRequested();
            var episode = item as Episode;
            var series = episode == null ? null : parents.GetValueOrDefault(episode.SeriesId);
            var state = states?.GetValueOrDefault(item.Id);
            var parentState = series != null && ratings ? states?.GetValueOrDefault(series.Id) : null;
            var progress = series != null && counts != null && counts.TryGetValue(series.Id, out var c)
                ? SeriesProgress.From(c.Played, c.Total) : null;
            int? percent = section == "Progress" && state != null && item.RunTimeTicks is > 0
                ? (int)Math.Clamp(100d * state.PlaybackPositionTicks / item.RunTimeTicks.Value, 0, 100) : null;
            return new Media(item.Id.ToString("N"), series?.Id.ToString("N"), series?.Name ?? item.Name,
                item.GetType().Name, (series ?? item).ProductionYear, (series ?? item).Genres,
                episode?.ParentIndexNumber, episode?.IndexNumber,
                section == "History" ? state?.LastPlayedDate : null, percent,
                section is "History" or "Ranking" ? state?.PlayCount : null,
                ratings ? state?.Rating : null, ratings ? state?.Likes : null,
                parentState?.Rating, parentState?.Likes, progress);
        }).ToArray();
    }
}
