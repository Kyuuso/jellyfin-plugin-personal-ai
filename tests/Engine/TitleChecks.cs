using Jellyfin.Plugin.PersonalAI.Sync;

// Titles with several files and episodes, on servers that do not have the same ones.
internal static class TitleChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        await Libraries(check);
        await Hidden(check);
        await Cuts(check);
        await Older(check);
        await Episodes(check);
        await Services(check);
    }

    private static string Files(Site site, params int[] files) => string.Join(" ", files.Select(site.Show).Select(s => s[(s.IndexOf('=') + 1)..]));

    // A is linked to B, and both have the first film.
    private static async Task<(Network Net, Site A, Site B)> Two(int films = 1)
    {
        var net = new Network(films, "A", "B");
        await net.Link(net.Sites["A"], net.Sites["B"], new(Services: 7, Clears: true), new(Services: 7, Clears: true));
        return (net, net.Sites["A"], net.Sites["B"]);
    }

    // Jellyfin shows both versions when they are in different libraries.
    private static async Task Libraries(Action<bool, string> check)
    {
        var (net, a, b) = await Two();
        using var _ = net;
        var other = a.Version(1, kids: true);
        a.Play(other, 30);
        await net.Poll();
        b.Play(1, 60);
        await net.Poll();
        check(net.Row(1) == "A=60 B=60" && a.Account.Pending.Length == 0, "versions in two libraries are one title: " + net.Row(1));
        b.Play(1, -1);
        await net.Poll();
        check(net.Row(1) == "A=seen B=seen" && Files(a, other) == "seen", "the end reaches both");
        a.Watching = a.Films[1].Id;
        b.Play(1, 20);
        b.Mark(1, false);
        await net.Poll();
        check(Files(a, 1, other) == "seen? seen", "nothing is written while any of them is playing");
        a.Watching = null;
        await net.Poll();
        check(Files(a, 1, other) == "0 0", "but afterwards");

        // The file is replaced by two, in two libraries.
        a.Play(1, 30);
        await net.Poll();
        var known = a.Account.Known(a.Films[0].Id)!.Id;
        a.Delete(1);
        a.Delete(other);
        var next = a.Other(1, 100, "");
        a.Keep(next, 30);
        a.Version(next, kids: true);
        await net.Poll();
        check(a.Account.Known(a.Films[next - 1].Id)?.Id == known, "what is known passes to the main one of the new files");
    }

    // The user cannot see the main version.
    private static async Task Hidden(Action<bool, string> check)
    {
        foreach (var files in new[] { 1, 2 })
        foreach (var first in new[] { 0, files - 1 }.Distinct())
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var versions = Enumerable.Range(0, files).Select(_ => a.Version(1, kids: true)).ToArray();
            a.Delete(1, hide: true);
            a.Play(versions[first], 30);
            await net.Poll();
            check(b.Show(1) == "B=30", $"what is played in a version is shared without its main one, {files} {first}");
            b.Play(1, 60);
            await net.Poll();
            check(Files(a, versions).Split(' ').Contains("60") && a.Account.Conflicts.Count == 0, "and it receives what others play");
            a.Play(versions[^1], 70);
            await net.Poll();
            check(b.Show(1) == "B=70" && a.Account.Conflicts.Count == 0, "any of them goes on");
            b.Play(1, -1);
            await net.Poll();
            check(versions.All(v => Files(a, v) == "seen"), "the end reaches all of them");
            b.Mark(1, false);
            await net.Poll();
            check(versions.All(v => Files(a, v) == "0") && a.Account.Conflicts.Count == 0, "and so does a removed mark");
        }
    }

    private static async Task Cuts(Action<bool, string> check)
    {
        // What the user played in the main version before losing it.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1, kids: true);
            a.Play(1, 50);
            await net.Poll();
            a.Delete(1, hide: true);
            b.Play(1, 60);
            await net.Poll();
            check(Files(a, other) == "60" && a.Account.Conflicts.Count == 0, "a version that the user cannot see says nothing");
        }
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var longer = a.Version(1, 130, " - Extended");
            a.Play(1, -1);
            await net.Poll();
            b.Mark(1, false);
            await net.Poll();
            check(net.Row(1) == "A=0 B=0" && Files(a, longer) == "0", "a removed mark also leaves the other cuts, or Jellyfin would still show it: " + net.Row(1));
            a.Play(longer, 50);
            b.Mark(1, true);
            await net.Poll();
            b.Mark(1, false);
            await net.Poll();
            check(Files(a, longer) == "50" && b.Show(1) == "B=0", "but not their progress");
            a.Mark(1, true);
            a.Play(longer, 70);
            await net.Poll();
            b.Mark(1, false);
            await net.Poll();
            check(Files(a, longer) == "70" && b.Show(1) == "B=0", "nor the one of a replay");
        }
        // Also when the other cut appears apart, because it is in another library.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var longer = a.Version(1, 130, " - Extended", kids: true);
            var there = b.Other(1, 130, " - Extended");
            b.Play(there, 60);
            await net.Poll();
            a.Play(longer, 80);
            await net.Poll();
            check(Files(b, 1, there) == "0 60" && Files(a, longer) == "80" && a.Account.Conflicts.Count == 0, "a cut that is grouped with the main one is not exchanged");
            a.Play(longer, -1);
            await net.Poll();
            check(Files(b, 1, there) == "seen 60", "but Jellyfin marks the main one when it is finished");
        }
    }

    // Old progress in another version of the title is not a change.
    private static async Task Older(Action<bool, string> check)
    {
        foreach (var how in new[] { "restart", "cut" })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1);
            a.Play(1, 20);
            await net.Poll();
            a.Play(other, 30);
            await net.Poll();
            a.Play(how == "restart" ? other : a.Version(1, 130, " - Extended"), how == "restart" ? 0 : 50);
            await net.Poll();
            b.Play(1, 60);
            await net.Poll();
            check(b.Show(1) == "B=60" && a.Account.Conflicts.Count == 0, "what is left in another version does not ask: " + how);
        }
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1);
            a.Play(1, 20);
            await net.Poll();
            a.Play(other, 30);
            await net.Poll();
            // The title has a state that an import wrote.
            a.Store.Update(a.User.Id, x => { x.Imported[a.Films[0].Id] = 1; return true; });
            a.Play(other, 0);
            b.Play(1, 60);
            await net.Poll();
            check(a.Account.Conflicts.Count == 1, "an imported state still does");
        }
        // The user chooses an event that is older than what this server played in another version.
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var other = a.Version(1);
            b.Play(1, 60);
            a.Play(other, 30);
            await net.Poll();
            await a.Choose(1, p => p.Origin == b.Node);
            await net.Poll();
            check(net.Row(1) == "A=60 B=60", "Jellyfin offers what the user has chosen: " + net.Row(1));
        }
    }

    private static async Task Episodes(Action<bool, string> check)
    {
        {
            using var net = new Network(1, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            var (here, there) = (a.Episode(a.Series(("Tvdb", "9")), 0), b.Episode(b.Series(("Tvdb", "9")), 0));
            await net.Link(a, b);
            a.Play(here, 20);
            await net.Poll();
            check(b.Show(there) == "B=20", "an episode can have the number zero");
        }
        // B has two episodes in one file of an excluded library, and the others have them apart.
        {
            using var net = new Network(1, "A", "B", "C");
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            var (fromA, fromC) = (a.Series(("Tvdb", "9")), c.Series(("Tvdb", "9")));
            var (third, fourth, fifth) = (a.Episode(fromA, 3), a.Episode(fromA, 4), a.Episode(fromA, 5));
            foreach (var n in new[] { 3, 4, 5 }) c.Episode(fromC, n);
            var both = b.Episode(b.Series(("Tvdb", "9")), 3, 4, kids: true);
            await net.Link(a, b);
            await net.Link(b, c, new(Exclude: [Site.KidsLibrary]));
            b.Play(both, 10);
            await net.Poll();
            foreach (var e in new[] { third, fourth, fifth }) a.Play(e, 20);
            await net.Poll();
            check(Files(c, third, fourth, fifth) == "0 0 20", "every episode of an excluded file stays here: " + Files(c, third, fourth, fifth));
        }
    }

    private static async Task Services(Action<bool, string> check)
    {
        static string Sent(Site site) => string.Join(" ", site.Trakt.Select(t => t.Contains("sync/history") ? "seen" : "pause"));
        // The copy of B is another release, and it was started there before.
        foreach (var linked in new[] { false, true })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var there = b.Other(1, 130, " - Extended");
            b.Delete(1);
            a.Connect(linked);
            await net.Poll();
            b.Play(there, 10);
            await net.Poll();
            a.Play(1, -1);
            await net.Poll();
            check(Sent(a).Split(' ')[^1] == "seen", $"another cut on a linked server does not stop the services, linked {linked}: {Sent(a)}");
        }
        // Two cuts on the same server.
        foreach (var (first, sent) in new[] { (40, "seen"), (-1, "seen seen") })
        {
            var (net, a, b) = await Two();
            using var _ = net;
            var longer = a.Other(1, 130, " - Extended");
            a.Connect(false);
            await net.Poll();
            a.Play(1, first);
            a.Play(longer, -1);
            await net.Poll();
            check(Sent(a) == sent, $"each cut is sent, without progress from before the last one: {Sent(a)}");
        }
        // Only A knows the identifier that Trakt needs.
        {
            using var net = new Network(1, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Episode(a.Series(("Tvdb", "9")), 1, ids: ("Tvdb", "901"));
            var there = b.Episode(b.Series(("Tvdb", "9")), 1);
            await net.Link(a, b, new(Services: 7), new(Services: 7));
            a.Connect(true);
            await net.Poll();
            b.Play(there, -1);
            await net.Poll();
            check(Sent(a) == "seen" && a.Trakt[0].Contains("901"), "a service receives the identifiers of the server that has its account: " + Sent(a));
        }
    }
}
