using Jellyfin.Plugin.PersonalAI.Sync;

internal static class SyncChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var a = Guid.NewGuid();
        var c = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow;
        var movie = new MediaKey("Movie", new() { ["Tmdb"] = "123" }, null, null, null, 60000000000, "");
        var first = ProgressPoint.New(a, 1, movie, 28520000000, false, t, []);
        var later = ProgressPoint.New(c, 1, movie, 12000000000, false, t.AddSeconds(1), [first]);
        var rival = ProgressPoint.New(a, 2, movie, 23000000000, false, t.AddSeconds(2), [first]);
        check(ProgressPoint.Heads([later, first, later]).Single().Id == later.Id, "rewind and delayed duplicate");
        check(ProgressPoint.Heads([later, rival]).Length == 2, "independent changes conflict");
        var resolved = ProgressPoint.New(c, 2, movie, 0, true, t.AddSeconds(3), [later, rival]);
        check(ProgressPoint.Heads([rival, later, resolved, first]).Single().Id == resolved.Id, "resolution dominates both branches");
        check(!first.AllowedAfter(t) && later.AllowedAfter(t) && first.AllowedAfter(null), "future cutoffs use original time");
        check(!(later with { Historical = true }).AllowedAfter(t), "discovered history cannot cross a future-only link");
        var b = Guid.NewGuid();
        var edge = new SyncLink(Guid.NewGuid(), "B", "test", b, t, [], [a, b]);
        var historical = later with { Historical = true };
        var frame = new SyncFrame([b, c], [historical, first], []);
        check(frame.Filter(edge).Points.Single().Origin == c, "old merge link relays newly reviewed third-account history");
        check(frame.Filter(edge with { MergeNodes = null }).Points.Length == 0, "future-only still excludes new historical origins");
        var ahead = first with { At = t.AddSeconds(20) };
        check((frame with { Points = [ahead] }).Filter(edge with { MergeNodes = null, Floors = new() { [a] = 1 } }).Points.Length == 0,
            "future-only rejects a prior revision from a fast clock");
        check(movie.SameTitle(movie with { Ids = new() { ["Tmdb"] = "123", ["Imdb"] = "tt1234567" } }), "common provider");
        check(!movie.SameTitle(movie with { Ids = new() { ["Tvdb"] = "123" } }), "namespace is significant");
        check(!movie.Compatible(movie with { Duration = 57000000000 }) && !movie.Compatible(movie with { Edition = "extended" }),
            "different cut cannot be applied automatically");
        var ep = new MediaKey("Episode", new(), new() { ["Tvdb"] = "12" }, 1, 3, 12000000000, "");
        check(ep.SameTitle(ep with { Ids = new() { ["Tmdb"] = "4" } }) && !ep.SameTitle(ep with { Episode = 4 }),
            "episode fallback needs same show and numbering");
        check(!ep.SameTitle(ep with { Series = null }) && !movie.SameTitle(ep), "orphan and media kinds");
        check(!new SyncConfig().Enabled && !new SyncPeer("A", "http://localhost/", new string('a', 43)).Valid(),
            "network opt-in and HTTPS only");
        check(!new SyncPeer("A", "https://x@y/", new string('a', 43)).Valid(), "no credentials in peer URLs");
    }
}
