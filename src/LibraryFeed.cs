using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Querying;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.PersonalAI;

internal sealed class LibraryFeed(ILibraryManager library, IUserDataManager data, ITVSeriesManager tv,
    IDbContextFactory<JellyfinDbContext> database, User user,
    int start, int limit, CancellationToken cancellation)
{
    internal object Read(string route, Scopes permissions)
    {
        var result = new Dictionary<string, object> { ["startIndex"] = start, ["limit"] = limit };
        var profile = new List<Media>();
        foreach (var section in new[] { "History", "Favorites", "Progress", "Library", "NextUp", "RecentlyAdded", "Ratings" })
        {
            var personal = section is "History" or "Favorites" or "Progress";
            if (!permissions.Allows(section) || (route != section && route != "Context" && !(route == "Profile" && personal))) continue;
            cancellation.ThrowIfCancellationRequested();
            var items = Query(section);
            var rows = Project(items.Items, section, permissions);
            if (personal) profile.AddRange(rows);
            if (route == "Profile") continue;
            result[section] = new
            {
                Total = items.TotalRecordCount,
                Items = route == "Context" && (personal || section == "Library") ? (object)Recommendations.Group(rows) : rows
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

    private QueryResult<BaseItem> Query(string section, BaseItemKind? countType = null)
    {
        if (section == "NextUp")
        {
            var next = tv.GetNextUp(new NextUpQuery
            {
                User = user, EnableTotalRecordCount = false,
                NextUpDateCutoff = DateTime.MinValue, EnableResumable = true, EnableRewatching = false
            }, new DtoOptions());
            // A series key may span libraries. Check the actual episode selected by Jellyfin
            // before counting or paging, even when the series itself is visible.
            var visible = next.Items.Where(item =>
            {
                cancellation.ThrowIfCancellationRequested();
                return item is Episode episode && episode.IsVisibleStandalone(user)
                    && episode.Series?.IsVisibleStandalone(user) == true;
            }).ToArray();
            return new QueryResult<BaseItem>(start, visible.Length, visible.Skip(start).Take(limit).ToArray());
        }

        Guid[] ids = [];
        if (section == "Ratings")
        {
            // Jellyfin 12.4's IsLiked=false includes unrated items. Select candidates only,
            // then let Jellyfin apply the user's current library and parental filters before paging.
            using var db = database.CreateDbContext();
            ids = db.UserData.AsNoTracking().Where(d => d.UserId == user.Id && d.Rating != null)
                .Select(d => d.ItemId).Distinct().ToArray();
            // An empty ItemIds filter means "all items" to Jellyfin.
            if (ids.Length == 0) return new QueryResult<BaseItem>();
            cancellation.ThrowIfCancellationRequested();
        }

        // Use the same user root and filters as Jellyfin's ItemsController. Never query as an admin.
        var query = new InternalItemsQuery(user)
        {
            Recursive = true,
            IncludeItemTypes = countType != null ? [countType.Value] : section switch
            {
                "Favorites" or "Ratings" => [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode],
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
                "RecentlyAdded" => Order((ItemSortBy.DateCreated, SortOrder.Descending)),
                "Ranking" => Order((ItemSortBy.PlayCount, SortOrder.Descending)),
                "History" or "Progress" => Order((ItemSortBy.DatePlayed, SortOrder.Descending)),
                _ => Order()
            },
            EnableTotalRecordCount = section != "Ranking",
            StartIndex = countType != null || section == "Ranking" ? 0 : start,
            Limit = countType != null ? 1 : section == "Ranking" ? 10 : limit
        };
        if (section == "Ratings")
        {
            // Jellyfin skips library scoping when ItemIds is already set. Resolve access FIRST.
            library.ConfigureUserAccess(query, user);
            if (query.TopParentIds.Length == 0) return new QueryResult<BaseItem>();
            query.ItemIds = ids;
        }
        return library.GetUserRootFolder().GetItems(query);
    }

    // Jellyfin leaves titles that tie in no fixed order, so a page could repeat one and skip another.
    // Many episodes share their sort name with those of other series.
    internal static (ItemSortBy, SortOrder)[] Order(params (ItemSortBy, SortOrder)[] first) => [.. first,
        (ItemSortBy.SortName, SortOrder.Ascending), (ItemSortBy.SeriesSortName, SortOrder.Ascending), (ItemSortBy.DateCreated, SortOrder.Ascending)];

    private Media[] Project(IReadOnlyList<BaseItem> items, string section, Scopes permissions)
    {
        cancellation.ThrowIfCancellationRequested();
        if (items.Count == 0) return [];
        var ratings = permissions.Ratings && section is "History" or "Progress" or "Favorites";
        var votes = section == "Ratings";
        var now = DateTime.UtcNow;
        var completion = permissions.History && permissions.Progress && section is "History" or "Progress";
        // The parent lookup is separate from the filtered query. Check each show before using it.
        var parents = items.OfType<Episode>().Select(e => e.Series).OfType<Series>()
            .DistinctBy(s => s.Id).Where(s => s.IsVisibleStandalone(user)).ToDictionary(s => s.Id);
        var states = votes || ratings || section is "History" or "Progress" or "Ranking"
            ? data.GetUserDataBatch(ratings ? items.Concat(parents.Values).DistinctBy(i => i.Id).ToArray() : items, user)
            : null;
        var counts = completion && parents.Count > 0
            ? library.GetPlayedAndTotalCountBatch(parents.Keys.ToArray(), user) : null;
        return items.Where(item => !votes || states?.GetValueOrDefault(item.Id)?.Rating != null).Select(item =>
        {
            cancellation.ThrowIfCancellationRequested();
            var episode = item as Episode;
            var series = episode == null ? null : parents.GetValueOrDefault(episode.SeriesId);
            var state = states?.GetValueOrDefault(item.Id);
            var lastPlayed = section == "History" || (section == "Progress" && permissions.History)
                ? state?.LastPlayedDate : null;
            var parentState = series != null && ratings ? states?.GetValueOrDefault(series.Id) : null;
            var progress = series != null && counts != null && counts.TryGetValue(series.Id, out var c)
                ? SeriesProgress.From(c.Played, c.Total) : null;
            int? percent = section == "Progress" && state != null && item.RunTimeTicks is > 0
                ? (int)Math.Clamp(100d * state.PlaybackPositionTicks / item.RunTimeTicks.Value, 0, 100) : null;
            return new Media(item.Id.ToString("N"), series?.Id.ToString("N"), series?.Name ?? item.Name,
                item.GetType().Name, (series ?? item).ProductionYear, (series ?? item).Genres,
                episode?.ParentIndexNumber, episode?.IndexNumber,
                lastPlayed, percent,
                section is "History" or "Ranking" ? state?.PlayCount : null,
                ratings || votes ? state?.Rating : null, ratings || votes ? state?.Likes : null,
                parentState?.Rating, parentState?.Likes, progress,
                section == "Progress" ? Recommendations.DaysSince(lastPlayed, now) : null,
                section is "Library" or "RecentlyAdded" ? item.DateCreated : null,
                Recommendations.ExternalIds(item.ProviderIds), Recommendations.ExternalIds(series?.ProviderIds));
        }).ToArray();
    }
}
