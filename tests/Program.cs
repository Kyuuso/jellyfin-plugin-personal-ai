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
    Check(groups.Length == 2 && groups[0].Episodes == 2 && groups[0].Episode == 2, "group by series identity");
    Check(Recommendations.Genres(episodes).Single().Titles == 2, "genre counts must not overweight long series");
    var parent = new Media("B", null, "Serie", "Series", 2024, ["Drama"], null, null, null, null);
    Check(Recommendations.Group([parent, episodes[0]])[0].Episodes == 1, "series plus favorite episode");
    Check(Recommendations.Group([episodes[0], parent])[0].Episodes == 1, "favorite counts ignore parent");
    Console.WriteLine($"{count} checks passed");
}
finally
{
    File.Delete(path);
}
