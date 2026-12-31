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

if (args is ["setup"])
{
    SetupChecks.Run(Check);
    Console.WriteLine($"{count} checks passed");
    return;
}

// Only what decides and sends the entries of anime, to try it quickly.
if (args is ["anime"])
{
    AnimeChecks.Run(Check);
    await EntryChecks.Run(Check);
    await ProviderChecks.Run(Check);
    Console.WriteLine($"{count} checks passed");
    return;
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
    var v12 = JsonSerializer.Deserialize<Scopes>("""{"Library":true,"Ratings":true,"AllRatings":true,"History":true}""")!;
    Check(!v12.CanPropose, "read-only keys never acquire write access");
    var writer = new Scopes(Library: true, WriteRatings: true);
    Check(writer.CanPropose && !writer.Allows("Ratings") && !writer.Allows("History"), "proposal scopes are separate");
    Check(!db.TryIssue(other, "No catalog", new(WritePlayed: true, Stats: true), out _), "matching requires catalog");
    Check(db.TryIssue(other, "New agent", writer, out var author) && db.Lookup(author!.Key)!.Permissions.CanPropose
        && db.Revoke(other, author.Id), "explicit import permission");
    var movie = new ImportInput("Movie", ProviderIds: new() { ["tmdb"] = "900" }, Rating: 0);
    Check(movie.Valid(true) && movie.Allowed(writer) && !movie.Allowed(v12), "a zero rating is valid");
    Check(!(movie with { Favorite = false }).Allowed(writer) && !(movie with { Played = true }).Allowed(writer),
        "all requested fields require permission");
    Check(!(movie with { Type = "Series", Played = true }).Valid(true)
        && !(movie with { Rating = double.NaN }).Valid(true) && !(movie with { Rating = 11 }).Valid(true)
        && !(movie with { Rating = -1 }).Valid(true), "reject series playback and invalid scores");
    Check(!(movie with { Likes = false }).Valid(true) && !(movie with { ClearRating = true }).Valid(true),
        "reject competing rating commands");
    Check(!(movie with { ProviderIds = null }).Valid(true) && !(movie with { Id = "123" }).Valid(true)
        && !(movie with { ProviderIds = new() { ["Tmdb"] = "bad" } }).Valid(true), "require exact identifiers");
    Check(!movie.Valid(false) && (movie with { Rating = null }).Valid(false), "matching does not accept edits");
    var letterboxd = new ImportInput("Movie", Title: "  El   Padrino ", Year: 1972);
    Check(letterboxd.Valid(false) && !letterboxd.Valid(true), "title and year are only for matching");
    Check(!(letterboxd with { Year = null }).Valid(false) && !(letterboxd with { Type = "Series" }).Valid(false)
        && !(letterboxd with { Title = " " }).Valid(false) && !(letterboxd with { Id = user.ToString() }).Valid(false),
        "title lookup needs movie and year, no alternate selector");
    Check(letterboxd.MatchesTitle("EL PADRINO", null, 1972) && letterboxd.MatchesTitle("The Godfather", "El padrino", 1972)
        && !letterboxd.MatchesTitle("El padrino", null, 1974) && !letterboxd.MatchesTitle("El padrino II", null, 1972),
        "exact year and full localized or original title");
    var before = new Taste(7.5, false, false, 0, 400, DateTime.UtcNow);
    var after = before.Apply(movie);
    Check(after == before with { Rating = 0 }, "ratings preserve playback and favorites");
    Check(before.Apply(movie with { Rating = null, Likes = false }).Rating == 1
        && before.Apply(movie with { Rating = null, ClearRating = true }).Rating == null, "Jellyfin votes and clear");
    var seen = before.Apply(movie with { Rating = null, Played = true });
    Check(seen.Played && seen.PlayCount == 1 && seen.Position == 0 && seen.LastPlayed == before.LastPlayed, "mark watched");
    Check(seen.Apply(movie with { Rating = null, Played = true }) == seen, "do not inflate plays");
    Check(seen.Apply(movie with { Rating = null, Played = false }) is { Played: false, PlayCount: 0, LastPlayed: null },
        "clear watched status explicitly");
    Check((after with { Favorite = true }).Transition(after, before) == before with { Favorite = true },
        "undo preserves unrelated changes");
    Check((after with { Rating = 9 }).Transition(after, before) == null, "conflict preserves newer user rating");
    Check((before with { Position = 401 }).Transition(before, seen) == null, "do not overwrite new progress");
    Check(before.ForProposal(movie) is { Rating: 7.5, LastPlayed: null, Position: 0 },
        "a vote proposal does not persist playback data");
    var episodeIds = Enumerable.Range(0, 1002).Select(_ => Guid.NewGuid()).ToArray();
    var selected = episodeIds.Select(id => (Id: id, Type: "Episode", Rating: (double?)null)).ToList();
    selected.Add(selected[0]);
    var imported = new HashSet<Guid>();
    var reads = 0;
    ImportRow[] ReadChunk(ImportInput[] chunk)
    {
        Check(chunk.Length <= 200, "provider state queries stay bounded");
        reads++;
        return chunk.Select(i => Guid.Parse(i.Id!)).Select(id =>
            new ImportRow(id, "Episode", "Test", "", before, imported.Contains(id) ? before : seen)).ToArray();
    }
    var firstPass = ProviderImport.Changes(selected, ReadChunk, id => id != episodeIds[1]);
    Check(reads == 2 && firstPass.Length == 200 && firstPass.Select(r => r.Id).SequenceEqual(episodeIds.Skip(2).Take(200)),
        "skip duplicate IDs across chunks and excluded items before filling the review");
    imported.UnionWith(firstPass.Select(r => r.Id));
    var nextPass = ProviderImport.Changes(selected, ReadChunk, id => id != episodeIds[1]);
    Check(reads == 5 && nextPass.Select(r => r.Id).SequenceEqual(episodeIds.Skip(202).Take(200)),
        "revisiting the page skips unchanged chunks and returns the next 200 changes");
    var journalPath = path + ".imports";
    var journal = new ImportStore(journalPath);
    var draft = new ImportBatch(Guid.NewGuid(), Guid.NewGuid(), "Demo", null, DateTimeOffset.UtcNow, 0,
        [new(Guid.NewGuid(), "Movie", "Example", "Tmdb=123", before, after)]);
    journal.Save(user, draft);
    Check(journal.Get(other, draft.Id) == null, "separate account journals");
    var interrupted = draft with { Status = "Applying", Attempted = 1 };
    journal.Save(user, interrupted);
    var loaded = new ImportStore(journalPath).Get(user, draft.Id)!;
    Check(loaded.Status == "Applying" && loaded.Attempted == 1 && loaded.Rows[0].Before == before, "recover after restart");
    journal.Save(user, draft with { Id = Guid.NewGuid(), Created = DateTimeOffset.UtcNow.AddDays(-8) });
    Check(journal.List(user).Length == 1, "expire unapproved proposals");
    for (var i = 0; i < 32; ++i)
        journal.Save(user, draft with { Id = Guid.NewGuid(), Status = "Applied", Attempted = 1 });
    Check(journal.List(user).Length == 31 && journal.Get(user, draft.Id) != null, "limit completed history only");
    var lateApproval = draft with { Id = Guid.NewGuid(), Created = draft.Created.AddDays(-1), Status = "Applied",
        Attempted = 1, Reviewed = DateTimeOffset.UtcNow };
    journal.Save(user, lateApproval);
    Check(journal.List(user).Any(b => b.Id == lateApproval.Id), "retention follows confirmation, not original request");
    var broken = Path.Combine(journalPath, user.ToString("N"), Guid.NewGuid().ToString("N") + ".json");
    var readable = journal.List(user).Length;
    File.WriteAllText(broken, "{");
    Check(readable > 0 && journal.List(user).Length == readable && File.Exists(broken), "a damaged import does not hide the others");
    File.Delete(broken);
    Check(interrupted.FailedAt(0) is { Status: "Pending", Attempted: 0 }, "first item failed before writing");
    var partial = (interrupted with { Attempted = 2, Rows = [draft.Rows[0], draft.Rows[0] with { Id = Guid.NewGuid() }] })
        .FailedAt(1);
    Check(partial.Status == "Applying" && partial.Affected.Length == 1 && partial.Affected[0].Id == draft.Rows[0].Id,
        "known failure on second row permits recovery of the first row only");
    Check(db.TryIssue(other, "All votes", new(AllRatings: true), out var votesKey)
        && db.Lookup(votesKey!.Key)!.Permissions.Allows("Ratings") && db.Revoke(other, votesKey.Id), "explicit all ratings");
    Check(!new Scopes(AllRatings: true).Allows("Profile") && !new Scopes(AllRatings: true).Allows("History"),
        "all ratings do not imply profile or history");
    Check(!v12.Wrapped && !JsonSerializer.Deserialize<Scopes>("{}")!.Wrapped, "the Wrapped has to be asked for, and older keys do not have it");
    var recap = new Scopes(Wrapped: true);
    Check(db.TryIssue(other, "Only the Wrapped", recap, out var recapKey) && new AccessStore(path).Lookup(recapKey!.Key)!.Permissions == recap
        && db.Revoke(other, recapKey.Id), "the Wrapped alone is enough for a key, and it is saved");
    Check(!recap.Allows("Context") && !recap.Allows("History") && !recap.Allows("Stats") && !recap.CanPropose && !recap.CanRequest,
        "the Wrapped does not give anything else");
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
    SyncChecks.Run(Check);
    SetupChecks.Run(Check);
    CompatChecks.Run(Check);
    CompatChecks.Shared(Check);
    SyncChecks.Retired(Check);
    SyncChecks.Copies(Check);
    SyncChecks.Restored(Check);
    SyncChecks.Trusted(Check);
    SyncChecks.Secret(Check);
    await CompatChecks.Lookups(Check);
    await CompatChecks.Writes(Check);
    await CompatChecks.Polls(Check);
    await CompatChecks.Closing(Check);
    await CompatChecks.SignIn(Check);
    LoadChecks.Run(Check);
    AnimeChecks.Run(Check);
    await EntryChecks.Run(Check);
    await ProviderChecks.Run(Check);
    await SeerrChecks.Run(Check);
    WrappedChecks.Run(Check);
    Console.WriteLine($"{count} checks passed");
}
finally
{
    File.Delete(path);
    if (Directory.Exists(path + ".imports")) Directory.Delete(path + ".imports", true);
}
