using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.PersonalAI;

internal sealed record SeriesProgress(int WatchedEpisodes, int TotalEpisodes, double Percent, bool Completed)
{
    internal static SeriesProgress? From(int played, int total)
    {
        if (total <= 0 || played < 0 || played > total) return null;
        return new(played, total, Math.Floor(1000d * played / total) / 10, played == total);
    }
}

internal sealed record Media(string Id, string? SeriesId, string Title, string Type, int? Year,
    string[] Genres, int? Season, int? Episode, DateTime? LastPlayed, int? Percent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PlayCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Rating = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Likes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? SeriesRating = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? SeriesLikes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SeriesProgress? SeriesProgress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DaysSinceLastPlayed = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? DateAdded = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? ProviderIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? SeriesProviderIds = null);
internal sealed record TitleSummary(string Title, string Type, int? Year, string[] Genres,
    int? Episodes, int? Season, int? Episode, DateTime? LastPlayed, int? Percent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PlayCount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Rating,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Likes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? AverageEpisodeRating,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RatedEpisodes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SeriesProgress? SeriesProgress,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DaysSinceLastPlayed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? DateAdded,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? ProviderIds);
internal sealed record GenreCount(string Genre, int Titles, double SharePercent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? RatedTitles,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? AverageRating,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? LikedTitles,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? DislikedTitles);

internal static class Recommendations
{
    internal static int? DaysSince(DateTime? date, DateTime now) =>
        date.HasValue ? Math.Max(0, (now - date.Value).Days) : null;

    internal static Dictionary<string, string>? ExternalIds(IReadOnlyDictionary<string, string>? source)
    {
        if (source == null || source.Count == 0) return null;
        var ids = new Dictionary<string, string>();
        foreach (var (key, value) in source)
        {
            var name = key.ToUpperInvariant() switch
            {
                "TMDB" => "Tmdb", "IMDB" => "Imdb", "TVDB" => "Tvdb",
                "ANIDB" => "AniDB", "ANILIST" => "AniList", "MAL" or "MYANIMELIST" => "Mal", _ => null
            };
            if (name == null || string.IsNullOrEmpty(value) || value.Length > 16) continue;
            var digits = value;
            if (name == "Imdb")
            {
                if (!value.StartsWith("tt", StringComparison.Ordinal) || value.Length < 9) continue;
                digits = value[2..];
            }
            if (digits.All(char.IsAsciiDigit) && digits.Any(ch => ch != '0')) ids[name] = value;
        }
        return ids.Count > 0 ? ids : null;
    }

    // Rows arrive in date order. Count distinct episodes in the requested window only.
    internal static TitleSummary[] Group(IEnumerable<Media> rows) =>
        rows.GroupBy(item => item.SeriesId ?? item.Id).Select(g =>
        {
            var first = g.First();
            var unique = g.DistinctBy(i => i.Id).ToArray();
            var episodes = unique.Where(i => i.SeriesId != null).ToArray();
            var votes = episodes.Where(i => i.Rating.HasValue).ToArray();
            // A vote for one episode is not a vote for the show.
            var rating = unique.Select(i => i.SeriesId == null ? i.Rating : i.SeriesRating).FirstOrDefault(v => v.HasValue);
            var likes = unique.Select(i => i.SeriesId == null ? i.Likes : i.SeriesLikes).FirstOrDefault(v => v.HasValue);
            return new TitleSummary(first.Title, first.SeriesId == null ? first.Type : "Series",
                first.Year, first.Genres, episodes.Length == 0 ? null : episodes.Length,
                first.Season, first.Episode, first.LastPlayed, first.Percent,
                unique.Any(i => i.PlayCount.HasValue) ? unique.Sum(i => (long)i.PlayCount.GetValueOrDefault()) : null,
                rating, likes, votes.Length == 0 ? null : Math.Round(votes.Average(i => i.Rating!.Value), 2),
                votes.Length == 0 ? null : votes.Length, first.SeriesProgress,
                first.DaysSinceLastPlayed, first.DateAdded, first.SeriesId == null ? first.ProviderIds : first.SeriesProviderIds);
        }).ToArray();

    internal static GenreCount[] Genres(IEnumerable<Media> rows)
    {
        // An episode without a visible parent cannot stand in for the series.
        var titles = Group(rows).Where(t => t.Type != "Episode").ToArray();
        return titles.SelectMany(title => title.Genres.Distinct(StringComparer.OrdinalIgnoreCase),
                (title, genre) => (title, genre))
            .GroupBy(pair => pair.genre, pair => pair.title, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var rated = g.Where(t => t.Rating.HasValue).ToArray();
                var count = g.Count();
                return new GenreCount(g.Key, count, Math.Round(100d * count / titles.Length, 1),
                    rated.Length == 0 ? null : rated.Length,
                    rated.Length == 0 ? null : Math.Round(rated.Average(t => t.Rating!.Value), 2),
                    rated.Length == 0 ? null : rated.Count(t => t.Likes == true),
                    rated.Length == 0 ? null : rated.Count(t => t.Likes == false));
            })
            .OrderByDescending(g => g.Titles).ThenBy(g => g.Genre).Take(20).ToArray();
    }
}
