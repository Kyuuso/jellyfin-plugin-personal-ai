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
            var rows = items.Items.Select(i => Project(i, section)).ToArray();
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
            result["Stats"] = new
            {
                MoviesWatched = Query("History", BaseItemKind.Movie).TotalRecordCount,
                EpisodesWatched = Query("History", BaseItemKind.Episode).TotalRecordCount
            };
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
            IsPlayed = section == "History" ? true : null,
            IsFavorite = section == "Favorites" ? true : null,
            IsResumable = section == "Progress" ? true : null,
            IsVirtualItem = false,
            CollapseBoxSetItems = false,
            OrderBy = section is "History" or "Progress"
                ? [(ItemSortBy.DatePlayed, SortOrder.Descending), (ItemSortBy.SortName, SortOrder.Ascending)]
                : [(ItemSortBy.SortName, SortOrder.Ascending)],
            EnableTotalRecordCount = true,
            StartIndex = countType == null ? start : 0,
            Limit = countType == null ? limit : 1
        });
    }

    private Media Project(BaseItem item, string section)
    {
        cancellation.ThrowIfCancellationRequested();
        var episode = item as Episode;
        // Episode.Series resolves by ID outside the user-filtered query.
        var series = episode?.Series is { } parent && parent.IsVisibleStandalone(user) ? parent : null;
        var state = section is "History" or "Progress" ? data.GetUserData(user, item) : null;
        int? percent = section == "Progress" && state != null && item.RunTimeTicks is > 0
            ? (int)Math.Clamp(100d * state.PlaybackPositionTicks / item.RunTimeTicks.Value, 0, 100) : null;
        return new Media(item.Id.ToString("N"), series?.Id.ToString("N"), series?.Name ?? item.Name,
            item.GetType().Name, (series ?? item).ProductionYear, (series ?? item).Genres,
            episode?.ParentIndexNumber, episode?.IndexNumber,
            section == "History" ? state?.LastPlayedDate : null, percent);
    }
}
