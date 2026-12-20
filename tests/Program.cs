using Jellyfin.Plugin.PersonalAI;
using System.Security.Claims;
using System.Text.Json;

var path = Path.Combine(Path.GetTempPath(), $"jfai-test-{Guid.NewGuid():N}.json");
var count = 0;
void Check(bool ok, string why)
{
    if (!ok) throw new Exception(why);
    count++;
}

try
{
    var user = Guid.NewGuid();
    var other = Guid.NewGuid();
    var db = new AccessStore(path);
    var scope = new Scopes(History: true);
    Check(db.List(user).Length == 0 && db.Lookup("") == null, "opt-in");
    Check(!db.TryIssue(user, " ", scope, out _), "empty agent name");
    Check(!db.TryIssue(user, "Sumomo", new(), out _), "no consent");
    Check(!db.TryIssue(Guid.Empty, "Sumomo", scope, out _), "no user");
    Check(!JsonSerializer.Deserialize<Scopes>("{}")!.Ratings, "legacy keys default to private ratings");
    var legacy = JsonSerializer.Deserialize<Scopes>("""{"Ratings":true,"History":true}""")!;
    Check(!legacy.AllRatings && !legacy.Allows("Ratings"), "1.1 cannot read the full ratings feed");
    Check(db.TryIssue(other, "All votes", new(AllRatings: true), out var votesKey)
        && db.Lookup(votesKey!.Key)!.Permissions.Allows("Ratings") && db.Revoke(other, votesKey.Id), "explicit all ratings");
    Check(!new Scopes(AllRatings: true).Allows("Profile") && !new Scopes(AllRatings: true).Allows("History"),
        "all ratings do not imply profile or history");
    Check(new Scopes(History: true, Progress: true).Allows("NextUp")
        && !scope.Allows("NextUp") && !new Scopes(Progress: true).Allows("NextUp"), "next up needs both scopes");
    Check(new Scopes(Library: true).Allows("RecentlyAdded") && !scope.Allows("RecentlyAdded"), "new releases need library");
    Check(!db.TryIssue(user, "Ratings", new(Ratings: true), out _), "ratings need a personal section");
    Check(!db.TryIssue(user, "Catalog", new(Library: true, Ratings: true), out _), "catalog cannot expose ratings");
    Check(!db.TryIssue(user, "Stats", new(Stats: true, Ratings: true), out _), "stats cannot expose ratings");
    Check(db.TryIssue(other, "With ratings", new(Favorites: true, Ratings: true), out var ratedKey)
        && db.Lookup(ratedKey!.Key)!.Permissions.Ratings && db.Revoke(other, ratedKey.Id), "explicit ratings opt-in");
    Check(db.TryIssue(user, "Sumomo", scope, out var first), "create");
    Check(db.TryIssue(user, "Second", new(Favorites: true), out var second), "independent keys");
    Check(!File.ReadAllText(path).Contains(first!.Key), "secret persisted");
    Check(!JsonSerializer.Serialize(db.List(user)).Contains(first.Key), "secret in list");
    Check(db.List(other).Length == 0 && !db.Revoke(other, first.Id), "cross-account revoke");
    Check(db.Lookup(first.Key + "x") == null, "invalid secret");
    db = new AccessStore(path);
    Check(db.Lookup(first.Key)?.Owner == user, "restart");
    Check(db.Lookup(second!.Key)?.Permissions.History == false, "scope escalation");
    Check(db.Revoke(user, first.Id) && db.Lookup(first.Key) == null, "revoke");
    Check(new AccessStore(path).Lookup(first.Key) == null && db.Lookup(second.Key) != null, "durable isolation");
    Parallel.For(0, 25, i => db.TryIssue(user, $"Agent {i}", scope, out _));
    Check(new AccessStore(path).List(user).Length == 10, "concurrent key limit");
    ClaimsPrincipal Principal(string api) => new(new ClaimsIdentity(new[] {
        new Claim("Jellyfin-UserId", user.ToString("N")), new Claim("Jellyfin-IsApiKey", api) }, "test"));
    Check(AccessStore.Owner(Principal("False")) == user, "session identity");
    Check(AccessStore.Owner(Principal("True")) == null && AccessStore.Owner(Principal("")) == null, "server API key");
    Check(!scope.Allows("Favorites") && !scope.Allows("Library") && !scope.Allows("Stats"), "least privilege");
    Check(scope.Allows("History") && scope.Allows("Profile") && scope.Allows("Context"), "history context");
    Check(!new Scopes(Library: true).Allows("Profile"), "no personal information from catalog");
    Check(!scope.Allows("Users") && !scope.Allows("Keys"), "read routes only");

    var episodes = new[] {
        new Media("A", "B", "Serie", "Episode", 2024, ["Drama"], 1, 2, null, null),
        new Media("C", "B", "Serie", "Episode", 2024, ["Drama"], 1, 1, null, null),
        new Media("D", null, "Serie", "Movie", 2002, ["Drama"], null, null, null, null)
    };
    var groups = Recommendations.Group(episodes);
    var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
    Check(Recommendations.DaysSince(now.AddHours(-47), now) == 1, "full days since last play");
    Check(Recommendations.DaysSince(now.AddHours(1), now) == 0 && Recommendations.DaysSince(null, now) == null,
        "future and missing playback dates");
    var ids = Recommendations.ExternalIds(new Dictionary<string, string> {
        ["tmdb"] = "123", ["IMDb"] = "tt1234567", ["TvDb"] = "42", ["Custom"] = "/media/path",
        ["AniDB"] = "https://private", ["AniList"] = "765" });
    Check(ids is { Count: 4 } && ids["Tmdb"] == "123" && ids["Imdb"] == "tt1234567"
        && ids["Tvdb"] == "42" && ids["AniList"] == "765", "trusted external IDs only");
    Check(Recommendations.ExternalIds(new Dictionary<string, string> { ["Imdb"] = "bad", ["Tmdb"] = "0" }) == null,
        "omit invalid IDs");
    var showIds = new Dictionary<string, string> { ["Tvdb"] = "99" };
    var detailed = episodes[0] with { ProviderIds = ids, SeriesProviderIds = showIds, DaysSinceLastPlayed = 8 };
    var show = Recommendations.Group([detailed]).Single();
    Check(show.ProviderIds == showIds && show.DaysSinceLastPlayed == 8, "group represents the visible series");
    var catalog = Recommendations.Group([episodes[2] with { ProviderIds = ids, DateAdded = now }]).Single();
    Check(catalog.DateAdded == now && catalog.ProviderIds == ids, "catalog summary retains date and IDs");
    Check(groups.Length == 2 && groups[0].Episodes == 2 && groups[0].Episode == 2, "group by series identity");
    Check(Recommendations.Genres(episodes).Single().Titles == 2, "genre counts must not overweight long series");
    var parent = new Media("B", null, "Serie", "Series", 2024, ["Drama"], null, null, null, null);
    Check(Recommendations.Group([parent, episodes[0]])[0].Episodes == 1, "series plus favorite episode");
    Check(Recommendations.Group([episodes[0], parent])[0].Episodes == 1, "favorite counts ignore parent");
    var half = SeriesProgress.From(1, 2)!;
    Check(half.Percent == 50 && !half.Completed && half.TotalEpisodes == 2, "series in progress");
    Check(SeriesProgress.From(2, 2) is { Percent: 100, Completed: true }, "completed series");
    Check(SeriesProgress.From(0, 0) == null, "unknown total isn't complete");
    Check(SeriesProgress.From(19999, 20000)!.Percent < 100, "rounding cannot complete a series");
    var part = episodes[0] with { PlayCount = 3, Rating = 2, Likes = false, SeriesProgress = half };
    var otherPart = episodes[1] with { PlayCount = 1, Rating = 9, Likes = true };
    var film = episodes[2] with { PlayCount = 4, Rating = 7, Likes = true };
    var summary = Recommendations.Group([part, otherPart, part, film]);
    Check(summary[0].PlayCount == 4 && summary[0].SeriesProgress == half, "group plays without duplicates");
    Check(summary[0].Rating == null && summary[0].Likes == null, "episode vote is not a series vote");
    Check(summary[0].AverageEpisodeRating == 5.5 && summary[0].RatedEpisodes == 2, "episode ratings by distinct episode");
    Check(summary[1].Rating == 7 && summary[1].Likes == true, "movie rating");
    var ratedSeries = part with { SeriesRating = 3, SeriesLikes = false };
    var genre = Recommendations.Genres([ratedSeries, otherPart, film, film]).Single();
    Check(genre.Titles == 2 && genre.RatedTitles == 2 && genre.AverageRating == 5
        && genre.LikedTitles == 1 && genre.DislikedTitles == 1 && genre.SharePercent == 100, "explicit genre preferences");
    Check(Recommendations.Genres(episodes).Single().AverageRating == null, "unrated must stay unknown");
    Check(!JsonSerializer.Serialize(Recommendations.Group(episodes)).Contains("Rating"), "no absent ratings serialized");
    Check(!JsonSerializer.Serialize(Recommendations.Genres(episodes)).Contains("LikedTitles"), "no preference leak");
    var orphan = part with { SeriesId = null, Genres = ["Drama", "Suspense"] };
    var onlyFilm = Recommendations.Genres([orphan, film]).Single();
    Check(onlyFilm.Titles == 1 && onlyFilm.AverageRating == 7 && onlyFilm.SharePercent == 100,
        "episodes with no accessible series must not change genre preferences");
    Check(Recommendations.Group([orphan]).Single().Rating == 2, "visible orphan retains its own rating");
    Console.WriteLine($"{count} checks passed");
}
finally
{
    File.Delete(path);
}
