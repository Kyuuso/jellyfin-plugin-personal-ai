namespace Jellyfin.Plugin.PersonalAI;

internal sealed record Media(string Id, string? SeriesId, string Title, string Type, int? Year,
    string[] Genres, int? Season, int? Episode, DateTime? LastPlayed, int? Percent);
internal sealed record TitleSummary(string Title, string Type, int? Year, string[] Genres,
    int? Episodes, int? Season, int? Episode, DateTime? LastPlayed, int? Percent);
internal sealed record GenreCount(string Genre, int Titles);

internal static class Recommendations
{
    // Rows arrive in date order. Count distinct episodes in the requested window only.
    internal static TitleSummary[] Group(IEnumerable<Media> rows) =>
        rows.GroupBy(item => item.SeriesId ?? item.Id).Select(g =>
        {
            var first = g.First();
            var episodes = g.Where(i => i.SeriesId != null).Select(i => i.Id).Distinct().Count();
            return new TitleSummary(first.Title, first.SeriesId == null ? first.Type : "Series",
                first.Year, first.Genres, episodes == 0 ? null : episodes,
                first.Season, first.Episode, first.LastPlayed, first.Percent);
        }).ToArray();

    internal static GenreCount[] Genres(IEnumerable<Media> rows) =>
        Group(rows).SelectMany(title => title.Genres.Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(genre => genre, StringComparer.OrdinalIgnoreCase)
            .Select(g => new GenreCount(g.Key, g.Count()))
            .OrderByDescending(g => g.Titles).ThenBy(g => g.Genre).Take(20).ToArray();
}
