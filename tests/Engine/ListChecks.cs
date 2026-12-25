using System.Text.Json;
using Jellyfin.Plugin.PersonalAI;
using Jellyfin.Plugin.PersonalAI.Sync;

// Seasons, second viewings and corrections, from what is played in Jellyfin to the list of AniList and back.
internal static class ListChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        void Is(string found, string expected, string why) => check(found == expected, $"{why}: {found}");
        using var net = new Network(1, "A");
        var a = net.Sites["A"];
        a.Films[0].ProviderIds["Tmdb"] = "30";
        a.Number(1, "Tmdb", "30");
        var show = a.Series(("Tvdb", "10"), ("AniList", "999"));
        int First(int n) => a.Films.FindIndex(f => f.ParentIndexNumber == 1 && f.IndexNumber == n) + 1;
        int Second(int n) => a.Films.FindIndex(f => f.ParentIndexNumber == 2 && f.IndexNumber == n) + 1;
        for (var n = 1; n <= 3; n++) a.Episode(show, n);
        for (var n = 1; n <= 14; n++) a.Episode(show, n, season: 2);
        var plain = a.Series(("Tvdb", "77"));
        var other = a.Episode(plain, 1);
        foreach (var (id, count) in new[] { (100, 12), (101, 12), (102, 12), (300, 1), (700, 12) }) a.Ani.Add(id, count);
        string List(int id) => a.Ani.Lists[id] is var e ? $"{e.Status} {e.Progress} x{e.Repeat}" : "";

        a.Quiet(First(3), true, 0, DateTime.UtcNow.AddYears(-1));
        var session = a.List();
        a.Engine.Catalog.Prepare(a.User, false);
        async Task Poll()
        {
            a.Store.Update(a.User.Id, s => { foreach (var p in s.Providers) p.Next = p.RetryAfter = default; return true; });
            await a.Poll();
        }

        // The first time.
        a.Watch(Second(1));
        a.Watch(Second(2));
        a.Watch(1);
        a.Watch(other);
        await Poll();
        Is($"{List(101)}, {List(300)}, {List(100)}", "watching 2 x0, completed 1 x0, - 0 x0", "a second season and a film arrive");
        check(a.Account.Replays.Count == 0, "the first time is not a second one");
        a.Watch(Second(1));
        check(a.Account.Replays.Count == 0, "nor what is finished on the same day");
        void Older() => a.Store.Update(a.User.Id, s =>
        {
            foreach (var (id, p) in s.Local.ToArray()) s.Local[id] = p with { At = p.At.AddDays(-3) };
            return true;
        });
        Older();
        var revision = a.Account.Revision;
        a.Watch(Second(1), skip: true);
        a.Mark(Second(1), true);
        check(a.Account.Replays.Count == 0, "seeking to the end or marking it is not watching it");
        a.Watch(Second(1));
        a.Watch(Second(2), unmark: true);
        a.Watch(First(3));
        check(a.Account.Replays.Count == 3 && a.Account.Revision == revision, "watching it whole is, also something from before the connection, and the other servers have nothing new");
        a.Ani.Add(101, 12, "completed", 12);
        await Poll();
        var status = JsonSerializer.SerializeToElement(a.Engine.Providers.Status(a.Account)).GetProperty("Connections")[0];
        Is(status.GetProperty("Again").ToString() + List(101), """[{"Entry":101,"Title":"Entry 101"}]completed 12 x0""", "the profile asks");
        Is($"{(await a.Service("Again", new(2, Session: session, Entry: 5, Yes: true))).Status} {(await a.Service("Again", new(2, Session: session, Entry: 101, Yes: true))).Status}", "409 204", "and answers");
        await Poll();
        Is(List(101), "repeating 2 x0", "the second viewing begins");
        a.Again(damaged: false);
        check(a.Account.Replays.Count == 3 && a.Account.Providers[0].Again[101].State == "Going", "and it is still there after a restart");

        // What the profile shows, and what the user corrects.
        async Task<string> Titles()
        {
            var (code, body) = await a.Service("Titles", new(2, Session: session));
            return code != 200 ? code.ToString() : string.Join(" | ", body.EnumerateArray().Select(t => $"{t.GetProperty("Kind").GetString()![0]}{t.GetProperty("Season")} {t.GetProperty("Anime")} "
                + string.Join(",", t.GetProperty("Entries").EnumerateArray().Select(e => $"{e.GetProperty("Id")}@{e.GetProperty("From")}")) + $" -{t.GetProperty("Missing")}"
                + string.Concat(t.GetProperty("Fixes").EnumerateArray().Select(f => $" {f.GetProperty("From")}>{f.GetProperty("Entry")}:{f.GetProperty("Start")} {f.GetProperty("Title")}"))).Order());
        }
        Is(await Titles(), "E1 False  -1 | E2 True 101@1 -0 | M True 300@ -0", "the titles that have been watched");
        var item = a.Films[Second(1) - 1].Id;
        ServiceRequest Match(int entry, int from = 1, int start = 1, Guid? of = null) => new(2, Session: session, Item: of ?? item, Entry: entry, From: from, Start: start);
        Is($"{(await a.Service("Match", Match(404))).Status} {(await a.Service("Match", Match(700, from: 0))).Status} {(await a.Service("Match", Match(700, of: Guid.NewGuid()))).Status} "
            + $"{(await a.Service("Match", Match(700) with { Session = Guid.NewGuid() })).Status} {(await a.Service("Match", Match(700) with { Provider = 1 })).Status}", "404 400 400 409 400", "what cannot be corrected");
        Is((await a.Service("Match", Match(700, from: 2, start: 5))).Body.ToString(), """{"Title":"Entry 700"}""", "a correction");
        Is(await Titles(), "E1 False  -1 | E2 True 101@1,700@2 -0 2>700:5 Entry 700 | M True 300@ -0", "is shown with the rest");
        a.Ani.Lists[700].Status = "watching";
        a.Ani.Lists[700].Progress = 4;
        await Poll();
        Is(List(700), "watching 5 x0", "and what had gone to the other entry goes to this one");
        Is($"{(await a.Service("Unmatch", Match(0))).Status} {a.Account.Fixes.Count}", "204 0", "it can be taken back");
        a.Gone.Add(item);
        Is((await a.Service("Match", Match(700))).Status.ToString(), "400", "not for a title that the user cannot see");
        a.Gone.Remove(item);

        // What the list of the user brings.
        (string Rows, int Skipped) Bring(params ProviderRow[] rows)
        {
            var (changes, skipped) = a.Engine.Catalog.Review(a.User, 2, a.Engine.Providers.Map, rows, []);
            return (string.Join(" ", changes.Select(c => c.Type[0] + (a.Films.Find(f => f.Id == c.Id) is { } film ? $"{film.ParentIndexNumber}x{film.IndexNumber}" : "") + (c.After.Rating is { } r ? "=" + r : ""))), skipped);
        }
        static ProviderRow Row(int id, int episodes, double? score = null, string kind = "Series") => new(kind, new() { ["AniList"] = id.ToString() }, score, episodes);
        Is(Bring(Row(101, 4)).ToString(), "(E2x3 E2x4, 2)", "the episodes of a second season that were not marked here");
        Is(Bring(Row(102, 1), Row(100, 2)).ToString(), "(E2x13 E1x1 E1x2, 0)", "the second part of a season, and the first one");
        Is(Bring(Row(999, 3), Row(555, 3)).ToString(), "(, 2)", "not by the wrong identifier of the series");
        Is(Bring(Row(300, 0, kind: "Movie")).ToString(), "(, 1)", "a film that is already marked");
        Is(Bring(Row(100, 0, 8), Row(101, 0, 6), Row(300, 0, 9, "Movie")).ToString(), "(S=8 Mx=9, 1)", "a rating is of the series only when it is the one of its first season");
        await a.Service("Match", Match(700, from: 3));
        Is(Bring(Row(700, 2)).ToString(), "(E2x3 E2x4, 0)", "with what the user has corrected");
        await a.Service("Unmatch", Match(0));
        var copy = a.Series(("Tvdb", "10"));
        a.Episode(copy, 1);
        Is(Bring(Row(100, 2)).ToString(), "(E1x2, 2)", "of two copies nobody knows which one it is");

        // Another account of the same server has its own list, or none.
        check((await a.Service("Titles", new(2, Session: Guid.NewGuid()))).Status == 409 && (await a.Service("Titles", new(1, Session: session))).Status == 400, "each connection only sees its own");
        using var apart = new Network(1, "A");
        var b = apart.Sites["A"];
        b.Quiet(1, true, 0, DateTime.UtcNow.AddYears(-1));
        b.Connect(linked: false);
        b.Engine.Catalog.Prepare(b.User, false);
        b.Watch(1);
        check(b.Account.Replays.Count == 0, "Trakt has nothing to do with second viewings");
    }
}
