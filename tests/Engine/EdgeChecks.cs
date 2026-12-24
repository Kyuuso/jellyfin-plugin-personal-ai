using System.Diagnostics;
using System.Text.Json;
using Jellyfin.Plugin.PersonalAI.Sync;

// What only goes wrong when several things happen together: a restored backup, a deleted file, a server that lies.
internal static class EdgeChecks
{
    private static long Min(int minutes) => TimeSpan.FromMinutes(minutes).Ticks;
    private static readonly MediaKey First = new("Movie", new() { ["Tmdb"] = "101" }, null, null, null, Min(100), "");

    internal static async Task Run(Action<bool, string> check)
    {
        await Deleted(check);
        await Restored(check);
        await Forged(check);
        await Busy(check);
    }

    private static async Task Deleted(Action<bool, string> check)
    {
        // Its library is excluded for Trakt, which receives the chosen event and not the decision.
        using (var net = new Network(3, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Kids.Add(a.Films[0].Id);
            await net.Link(a, b);
            a.Connect(false, Site.KidsLibrary);
            a.Play(1, -1);
            b.Play(1, 30);
            a.Play(2, -1);
            await net.Poll();
            await a.Choose(1, p => p.Played);
            await net.Poll();
            var before = a.Trakt.Count;
            a.Delete(1);
            await net.Poll();
            check(before == 1 && a.Trakt.Count == 1, $"a title of an excluded library is not sent after deleting it, also when it was chosen: {string.Join(" ", a.Trakt)}");
        }

        // What B did with it is not sent either, although another film has the same number.
        using (var net = new Network(3, "A", "B", "C"))
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, b, new(Services: 7), new(Services: 7));
            a.Kids.Add(a.Films[0].Id);
            await net.Link(a, c, new(Exclude: [Site.KidsLibrary]));
            a.SameNumber(3, 1);
            a.Connect(true, Site.KidsLibrary);
            await net.Poll();
            b.Play(1, -1);
            b.Play(2, -1);
            await net.Poll();
            check(net.Row(1) == "A=seen B=seen C=0" && c.Show(2) == "C=seen" && a.Trakt.Count == 1, $"it is excluded while it is there: {net.Row(1)} {a.Trakt.Count}");
            a.Delete(1);
            await net.Poll();
            check(c.Show(1) == "C=0" && a.Trakt.Count == 1, $"and after deleting it: {net.Row(1)} {string.Join(" ", a.Trakt)}");
            a.Again(1);
            await net.Poll();
            check(c.Show(1) == "C=seen" && a.Trakt.Count == 2, $"but not once it is in a library that is shared: {net.Row(1)} {a.Trakt.Count}");
        }

        // Nor the option of B in a question, but what B plays is when the film of A was never that one.
        foreach (var renamed in new[] { false, true })
        {
            using var net = new Network(3, "A", "B", "C");
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, b);
            a.Kids.Add(a.Films[0].Id);
            await net.Link(a, c, new(Exclude: [Site.KidsLibrary]));
            b.Online = false;
            a.Play(1, 60);
            if (renamed) a.Films[0].ProviderIds["Tmdb"] = "999";
            b.Play(1, 30);
            b.Online = true;
            await net.Poll();
            if (!renamed) check(a.Asks(1) && c.Show(1) == "C=0", $"it is a question that C does not know: {net.Row(1)}");
            a.Delete(1);
            if (renamed) b.Play(1, 45);
            await net.Poll(3);
            check(c.Show(1) == (renamed ? "C=45" : "C=0"), $"what others did with an excluded film, renamed {renamed}: {net.Row(1)}");
        }

        // The same while the file is still there, once its identification is corrected.
        using (var net = new Network(3, "A", "B", "C"))
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, b);
            a.Kids.Add(a.Films[0].Id);
            await net.Link(a, c, new(Exclude: [Site.KidsLibrary]));
            b.Play(1, 30);
            await net.Poll();
            check(net.Row(1) == "A=30 B=30 C=0", $"it is excluded: {net.Row(1)}");
            a.Films[0].ProviderIds["Tmdb"] = "999";
            await net.Poll();
            check(c.Show(1) == "C=30", $"a film that was never in the excluded library is not excluded: {net.Row(1)}");
        }

        async Task Relink(Network net)
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            // With a service, the account stays.
            a.Connect(false);
            foreach (var link in a.Account.Links) await a.Engine.Disconnect(a.User.Id, link.Id, default);
            await net.Link(a, b);
            await net.Link(a, c, new(Exclude: [Site.KidsLibrary]));
        }

        // What counts is the last identification that A had for the file in the excluded library. At the end, B plays the film,
        // and the one that A took it for.
        foreach (var (steps, shared) in new[]
        {
            ("main B poll none poll", true), ("B poll 999 poll A2 poll delete", true), ("B poll 999 poll delete relink", true), ("B poll delete relink", false),
            ("B poll none poll", false), ("B poll none delete", false), ("A poll none poll", false), ("B poll 999 poll delete", true), ("A 999 poll delete", true),
            ("had 999 B poll delete", true), ("had delete", false), ("B poll 999 poll 101 poll delete", false), ("B poll 999 A 101 poll delete", false),
            ("had B 999 poll none 101 poll delete", false), ("B poll 999 poll none poll delete", true), ("B poll 999 poll relink delete", true)
        })
        {
            using var net = new Network(3, "A", "B", "C");
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            a.Kids.Add(a.Films[0].Id);
            b.Number(3, "Tmdb", "999");
            c.Number(3, "Tmdb", "999");
            var had = steps.StartsWith("had");
            if (had) a.Play(1, -1);
            await net.Link(a, b, mode: had ? "Future" : "Merge");
            await net.Link(a, c, new(Exclude: [Site.KidsLibrary]), mode: had ? "Future" : "Merge");
            await net.Poll();
            await Task.Delay(20);
            var minute = 10;
            foreach (var step in steps.Split(' '))
                if (step == "poll") await net.Poll();
                else if (step is "A" or "B") net.Sites[step].Play(1, ++minute);
                else if (step == "delete") a.Delete(1);
                else if (step == "relink") await Relink(net);
                else if (step == "main") a.Kids.Clear();
                else if (step == "A2") a.Play(2, 5);
                else if (step != "had") a.Number(1, "Tmdb", step == "none" ? null : step);
            await net.Poll();
            b.Play(1, 45);
            b.Play(3, 46);
            await net.Poll(3);
            check(c.Account.Events().Any(p => p.Position == Min(45)) == shared, $"a film of an excluded library after \"{steps}\": {net.Row(1)}");
            check(c.Account.Events().Any(p => p.Position == Min(46)) != (shared && !steps.Contains("main")), $"the other film after \"{steps}\": {net.Row(3)}");
        }

        // B only knows its number in one service, and D in another one.
        foreach (var how in new[] { "there", "deleted", "deleted and linked again" })
        {
            using var net = new Network(3, "A", "B", "C", "D");
            var (a, b, c, d) = (net.Sites["A"], net.Sites["B"], net.Sites["C"], net.Sites["D"]);
            a.Kids.Add(a.Films[0].Id);
            foreach (var site in new[] { a, b }) site.Number(1, "Imdb", "tt0000101");
            b.Number(1, "Tmdb", null);
            await net.Link(a, b);
            await net.Link(a, d);
            await net.Link(a, c, new(Exclude: [Site.KidsLibrary]));
            b.Play(1, 30);
            await net.Poll();
            if (how != "there") a.Delete(1);
            await net.Poll();
            if (how.Contains("linked"))
            {
                await Relink(net);
                await net.Link(a, d);
            }
            d.Play(1, 45);
            await net.Poll(3);
            check(c.Show(1) == "C=0" && d.Show(1) == "D=45", $"every identifier of an excluded film counts, {how}: {net.Row(1)}");
        }

        // A saw it before linking, or unlinked everything since then. There is no event of it, but it is known.
        foreach (var how in new[] { "Future", "relinked", "relinked, Future" })
        {
            using var net = new Network(3, "A", "B", "C");
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            var mode = how.Contains("Future") ? "Future" : "Merge";
            a.Kids.Add(a.Films[0].Id);
            if (how == "Future") a.Play(1, -1);
            a.Connect(true, Site.KidsLibrary);
            await net.Link(a, b, new(Services: 7), new(Services: 7), mode: how == "Future" ? mode : "Merge");
            if (how != "Future")
            {
                b.Play(1, 30);
                await net.Poll();
                a.Delete(1);
                await a.Engine.Disconnect(a.User.Id, a.Account.Links.Single().Id, default);
                await net.Link(a, b, new(Services: 7), new(Services: 7), mode: mode);
            }
            await net.Link(a, c, new(Exclude: [Site.KidsLibrary]), mode: mode);
            await net.Poll();
            await Task.Delay(20);
            b.Play(1, 40);
            await net.Poll();
            if (how == "Future") a.Delete(1);
            await net.Poll(3);
            check(c.Show(1) == "C=0" && a.Trakt.Count == 0, $"a deleted film that A only knows from before ({how}): {net.Row(1)} {string.Join(" ", a.Trakt)}");
        }

        // It came back with another file, and B, which had the older part, is not linked any more.
        using (var net = new Network(3, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b);
            a.Connect(false);
            b.Play(1, 10);
            await net.Poll();
            a.Play(1, 40);
            await net.Poll();
            await a.Engine.Disconnect(a.User.Id, a.Account.Links.Single().Id, default);
            a.Delete(1);
            a.Again(1);
            a.Play(1, -1);
            await a.Poll();
            check(a.Trakt.Count == 2 && a.Trakt[1].Contains("history"), $"what was finished in the new file is sent: {string.Join(" ", a.Trakt)}");
        }

        // The mark that it removed must not come back from the one that made it.
        using (var net = new Network(3, "A", "B", "C"))
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, b, new(Clears: true), new(Receive: 0, Clears: true));
            await net.Link(a, c, new(Exclude: [Site.KidsLibrary], Clears: true), new(Clears: true));
            c.Online = false;
            b.Play(1, -1);
            await net.Poll();
            a.Mark(1, false);
            a.Delete(1);
            await net.Poll();
            c.Online = true;
            await net.Poll(3);
            check(c.Show(1) == "C=0", $"what is withheld does not let an older mark pass: {net.Row(1)}");
        }

        // It was identified as another film when it was seen.
        using (var net = new Network(3, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b);
            a.Connect(false);
            b.Online = false;
            a.Play(1, -1);
            a.Play(2, -1);
            a.Films[0].ProviderIds["Tmdb"] = "999";
            await a.Poll();
            a.Delete(1);
            a.Delete(2);
            a.Trakt.Clear();
            await a.Poll();
            a.Start();
            b.Online = true;
            await net.Poll(3);
            check(b.Show(1) == "B=0" && b.Show(2) == "B=seen" && !a.Trakt.Any(t => t.Contains("101")),
                $"a corrected identification is not shared after deleting the file: {net.Row(1)} {net.Row(2)} {string.Join(" ", a.Trakt)}");
        }
        // Nor when that one was removed afterwards.
        using (var net = new Network(3, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b);
            b.Online = false;
            a.Play(1, -1);
            a.Films[0].ProviderIds["Tmdb"] = "999";
            await a.Poll();
            a.Films[0].ProviderIds.Clear();
            await a.Poll();
            a.Delete(1);
            b.Online = true;
            await net.Poll(3);
            check(b.Show(1) == "B=0", "a film that was corrected and then left without identification was not that one");
        }
        // Losing the identification is not having another one.
        using (var net = new Network(3, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b);
            b.Online = false;
            a.Play(1, -1);
            a.Films[0].ProviderIds.Clear();
            await a.Poll();
            a.Delete(1);
            b.Online = true;
            await net.Poll(3);
            check(b.Show(1) == "B=seen", "a film that nobody can identify any more is still the one that was seen");
        }
        // The same with the right one back in place before deleting it.
        using (var net = new Network(3, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b);
            b.Online = false;
            a.Play(1, -1);
            a.Films[0].ProviderIds["Tmdb"] = "999";
            await a.Poll();
            a.Films[0].ProviderIds["Tmdb"] = "101";
            await a.Poll();
            check(a.Account.Renamed.Count == 0, "nothing is left of an identification that was wrong for a while");
            a.Delete(1);
            b.Online = true;
            await net.Poll(3);
            check(b.Show(1) == "B=seen", "and then it is shared");
        }
    }

    private static async Task Restored(Action<bool, string> check)
    {
        // The user of B chose before A was restored, so that choice says nothing about what is played on A afterwards.
        using (var net = new Network(3, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b);
            a.Play(1, 10);
            await net.Poll();
            a.Backup();
            b.Online = false;
            a.Play(3, 4);
            a.Play(3, 5);
            a.Play(1, 80);
            b.Play(1, 50);
            b.Online = true;
            await net.Poll();
            await b.Choose(1, p => p.Position == Min(50));
            await net.Poll();
            check(net.Row(1) == "A=50 B=50", $"the choice is everywhere: {net.Row(1)}");
            a.Restore();
            b.Online = false;
            a.Play(1, 12);
            await net.Poll();
            b.Online = true;
            await net.Poll(3);
            check(a.Asks(1) && a.Show(1) == "A=12?", $"an old choice does not replace what was played after restoring: {net.Row(1)}");
        }

        // The first contact only asks for the counters, as when a service is connected.
        using (var net = new Network(3, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b);
            a.Play(1, 10);
            await net.Poll();
            a.Backup();
            a.Play(3, 5);
            a.Play(3, 6);
            a.Play(1, 80);
            await net.Poll();
            a.Restore();
            b.Online = false;
            a.Play(1, 12);
            await net.Poll();
            b.Online = true;
            await a.Engine.ProviderBaseline(a.User, default);
            check(a.Account.Untold.Count == 1, "counting is not comparing");
            await net.Poll(3);
            check(a.Asks(1) && a.Account.Untold.Count == 0, $"and the question still comes: {net.Row(1)}");
        }

        // C is off, B is some minutes late, and A only started again. Nothing was lost.
        using (var net = new Network(3, "A", "B", "C"))
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, b);
            await net.Link(b, c);
            a.Play(1, 5);
            await net.Poll();
            c.Online = false;
            a.Start();
            await net.Poll(4);
            a.Play(1, 12);
            await net.Poll();
            b.Play(1, 50);
            b.Store.Update(b.User.Id, x => { var id = b.Films[0].Id; x.Local[id] = x.Local[id] with { At = x.Local[id].At.AddMinutes(-3) }; return true; });
            await net.Poll(3);
            check(a.Show(1) == "A=50" && b.Show(1) == "B=50" && a.Account is { Untold.Count: 1, Told.Count: > 0 }, $"a late clock is no reason to ask: {net.Row(1)}");
            c.Online = true;
            await net.Poll(3);
            check(net.Row(1) == "A=50 B=50 C=50" && a.Account is { Untold.Count: 0, Told.Count: 0 }, $"and nothing is left to remember: {net.Row(1)}");
        }
    }

    // B can lie about itself and about whoever is behind it, but not about C, which is linked to A.
    private static async Task Forged(Action<bool, string> check)
    {
        using (var net = new Network(3, "A", "B", "C"))
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, b);
            await net.Link(a, c);
            c.Play(1, 20);
            await net.Poll();
            var link = a.Account.Links.Single(l => l.Other == b.Node);
            var reply = await a.Engine.Receive("B", "Read", new(link.Id, link.Token, b.Node, [b.Node, c.Node], Claims: new() { [c.Node] = new(0, []) }), default);
            check(reply.Error == null && a.Account.Local.Count == 0 && a.Account.Applied.Values.Any(p => p.Origin == c.Node), "B cannot say that C has lost its events");
            c.Play(1, 15);
            await net.Poll(3);
            check(net.Row(1) == "A=15 B=15 C=15", $"and what C plays next goes on as always: {net.Row(1)}");
        }

        foreach (var how in new[] { "again", "new", "invented", "known" })
        {
            using var net = new Network(3, "A", "B", "C");
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, b);
            await net.Link(a, c, new(Relay: false));
            if (how == "known")
            {
                // A real choice about what C played goes back to it, although A relays nothing.
                b.Online = false;
                c.Play(1, 40);
                b.Play(1, 30);
                b.Online = true;
                await net.Poll();
                await b.Choose(1, p => p.Origin == c.Node);
                await net.Poll();
                check(net.Row(1) == "A=40 B=40 C=40" && c.Account.Applied.Values.Any(p => p.Origin == b.Node), $"C knows that it was chosen: {net.Row(1)}");
                continue;
            }
            ProgressPoint Lie() => ProgressPoint.New(b.Node, 500, First, 0, true, DateTimeOffset.UtcNow, []) with
                { DecisionOrigin = c.Node, Chosen = new(Guid.NewGuid(), c.Node, 7, DateTimeOffset.UtcNow) };
            var same = Lie();
            // As if B had it from C, which is not what C says.
            ProgressPoint[] invented = how != "invented" ? [] : [ProgressPoint.New(c.Node, 7, First, 0, true, DateTimeOffset.UtcNow, []) with { Id = same.Chosen!.Id }];
            b.Lies = (action, reply) => action != "Read" || reply.Frame is not { } frame ? reply : reply with
            {
                Digest = null, Frame = frame with
                {
                    Points = [.. frame.Points, .. invented, how == "new" ? Lie() : same], Nodes = [.. frame.Nodes.Union([c.Node])],
                    Revisions = new(frame.Revisions!) { [b.Node] = 1000, [c.Node] = 1000 }
                }
            };
            await net.Poll(3);
            // Once it is known here, it proves nothing by itself.
            check(a.Show(1) == "A=seen" && c.Show(1) == "C=0", $"an event of B does not reach C as a choice about something that C never played ({how}): {net.Row(1)}");
            a.Play(2, 5);
            await net.Poll(2);
            check(c.Show(2) == "C=5", "and the rest goes on");
        }

        // Nor does the choice of B say that A did what C played, which the Trakt of A would receive.
        foreach (var honest in new[] { true, false })
        {
            using var net = new Network(1, "A", "B", "C");
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            foreach (var other in new[] { b, c }) await net.Link(a, other, new(Services: 7), new(Services: 7));
            a.Connect(false);
            c.Play(1, -1);
            await net.Poll();
            var real = a.Account.Applied.Values.Single();
            var by = honest ? c.Node : a.Node;
            var choice = ProgressPoint.New(b.Node, 500, real.Media, real.Position, real.Played, DateTimeOffset.UtcNow, [real]) with
                { DecisionOrigin = by, Chosen = new(real.Id, by, real.Sequence, real.At), Services = 7 };
            b.Lies = (action, reply) => action != "Read" || reply.Frame is not { } frame ? reply : reply with
                { Digest = null, Frame = frame with { Points = [.. frame.Points, choice], Revisions = new(frame.Revisions!) { [b.Node] = 1000 } } };
            await net.Poll(3);
            check(a.Show(1) == "A=seen" && a.Trakt.Count == 0, $"what C did is not sent as something of A, honest {honest}: {string.Join(" ", a.Trakt)}");
        }

        // Nor when the user of A chooses that event.
        using (var net = new Network(3, "A", "B", "C"))
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, b);
            await net.Link(a, c, new(Relay: false, Forward: false));
            var lie = ProgressPoint.New(b.Node, 500, First, Min(33), false, DateTimeOffset.UtcNow, []) with
                { DecisionOrigin = c.Node, Chosen = new(Guid.NewGuid(), c.Node, 7, DateTimeOffset.UtcNow) };
            a.Play(1, 20);
            await net.Poll();
            b.Lies = (action, reply) => action != "Read" || reply.Frame is not { } frame ? reply : reply with
                { Digest = null, Frame = frame with { Points = [.. frame.Points, lie], Revisions = new(frame.Revisions!) { [b.Node] = 1000 } } };
            await a.Poll();
            await a.Choose(1, p => p.Origin == b.Node);
            await net.Poll(3);
            check(a.Show(1) == "A=33" && c.Show(1) == "C=20", $"choosing here what B did is no relay to C: {net.Row(1)}");
        }

        // A was off when B chose what C had played, so it has not seen that event. It is still something that C did.
        using (var net = new Network(3, "A", "B", "C"))
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            foreach (var (one, two) in new[] { (a, b), (a, c), (b, c) }) await net.Link(one, two, new(Services: 7), new(Services: 7));
            a.Connect(true);
            await net.Poll();
            a.Online = false;
            c.Play(1, 40);
            b.Play(1, 30);
            await net.Poll();
            await b.Choose(1, p => p.Origin == c.Node);
            await net.Poll();
            a.Online = true;
            await net.Poll(3);
            check(net.Row(1) == "A=40 B=40 C=40" && a.Trakt.Count == 1, $"what was chosen while A was off reaches its services: {net.Row(1)} {string.Join(" ", a.Trakt)}");
        }

        // The answers of B are never complete, and each one names other accounts.
        using (var net = new Network(3, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b);
            a.Play(1, 5);
            await net.Poll();
            a.Start();
            b.Lies = (action, reply) => action != "Read" || reply.Frame is not { } frame ? reply : reply with
                { Digest = null, Frame = frame with { Offline = ["X"], Nodes = [.. frame.Nodes, .. Enumerable.Range(0, 100).Select(_ => Guid.NewGuid())] } };
            for (var i = 0; i < 12; i++) await a.Poll();
            check(a.Account.Told.Count is > 0 and <= 2 * SyncFrame.MaxNodes, $"the accounts that were told have a limit: {a.Account.Told.Count}");
        }

        // B says, when it links, that C has an impossible counter, and then uses it.
        using (var net = new Network(3, "A", "B", "C"))
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, c);
            c.Play(3, 5);
            await net.Poll();
            var code = JsonSerializer.SerializeToElement(a.Engine.Invite(a.User, "B", "Merge", new())).GetProperty("Code").GetString();
            var node = b.Store.Update(b.User.Id, x => x.Node);
            var wire = new SyncWire(Guid.NewGuid(), SyncStore.Secret(), node, Code: code, Claimant: "b");
            await a.Engine.Receive("B", "Claim", wire, default);
            a.Engine.Approve(a.User.Id, wire.Link, true);
            var offer = (await a.Engine.Receive("B", "Offer", wire with { Code = null }, default)).Offer!;
            var mine = new SyncFrame([node, c.Node], [], [], new() { [node] = 1, [c.Node] = ProgressPoint.MaxRevision });
            var start = DateTimeOffset.UtcNow;
            var linked = await a.Engine.Receive("B", "Activate", wire with { Code = null, Incoming = mine, Start = start, Stamp = mine.Stamp() + offer.Frame.Stamp() }, default);
            b.Store.Update(b.User.Id, x => { x.Links.Add(new(wire.Link, "A", wire.Token, a.Node, start, [], [node, a.Node], new(), new())); return true; });
            check(linked.Error == null && a.Account.Highest(c.Node) < 100, $"the counter of C is the one that C has: {a.Account.Highest(c.Node)}");
            b.Lies = (action, reply) => action != "Read" || reply.Frame is not { } frame ? reply : reply with
            {
                Digest = null, Frame = frame with
                {
                    Points = [.. frame.Points, ProgressPoint.New(b.Node, 500, First, Min(7), false, DateTimeOffset.UtcNow, []) with
                        { Clock = new() { [b.Node] = 500, [c.Node] = ProgressPoint.MaxRevision } }],
                    Revisions = new(frame.Revisions!) { [b.Node] = 1000 }
                }
            };
            await a.Poll();
            c.Play(1, 40);
            await a.Poll();
            check(a.Show(1) == "A=40", $"so nothing hides what C plays: {net.Row(1)}");
        }

        // Many events of one film, each with an identifier that only it has. The last one is watched, which A may not want from B.
        foreach (var watched in new[] { true, false })
        {
            using var net = new Network(3, "A", "B", "C");
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, b, new(Services: 7, Receive: watched ? 15 : 2), new(Services: 7));
            await net.Link(a, c, new(Exclude: [Site.KidsLibrary]));
            a.Connect(true, Site.KidsLibrary);
            var many = Enumerable.Range(1, 20000).Select(i => ProgressPoint.New(b.Node, i, First with { Ids = new() { ["AniDB"] = $"{i}", ["Tmdb"] = "101" } }, i % 2 == 0 ? 0 : i, i % 2 == 0,
                DateTimeOffset.UtcNow, []) with { Clock = new() { [b.Node] = i } }).ToArray();
            b.Lies = (action, reply) => action != "Read" || reply.Frame is not { } frame ? reply : reply with
                { Digest = null, Frame = frame with { Points = many, Revisions = new(frame.Revisions!) { [b.Node] = many.Length } } };
            var time = Stopwatch.StartNew();
            await a.Poll();
            await c.Poll();
            check(time.Elapsed < TimeSpan.FromSeconds(8) && net.Row(1) == (watched ? "A=seen B=0 C=seen" : "A=0 B=0 C=0") && a.Account.Offline.Length == 1,
                $"only the last events of a title are compared: {time.ElapsedMilliseconds} ms, {net.Row(1)}");
            time.Restart();
            var film = new CompatItem(Guid.NewGuid(), First, 0, false, DateTimeOffset.UtcNow);
            var (jobs, _, _, _, _) = CompatHub.SelectWrites(new() { Rules = new(), Mode = "Merge" }, [film], new([b.Node], many, [], new() { [b.Node] = many.Length }));
            check(time.Elapsed < TimeSpan.FromSeconds(4) && jobs.Single().Item2.Id == many[^1].Id, $"also for a plain Jellyfin: {time.ElapsedMilliseconds} ms");
            SyncFrame Some(int count) => new([b.Node], many[..count], [], new() { [b.Node] = many.Length });
            check(SyncFrame.Valid(Some(SyncFrame.MaxShared)) && !SyncFrame.Valid(Some(SyncFrame.MaxShared + 1)), "and a message of the first merge has the same limit");
        }

        // Different films that carry one identifier by mistake, as the one of their collection.
        foreach (var late in new[] { false, true })
        {
            const int films = 40;
            using var net = new Network(films, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            foreach (var site in net.Sites.Values)
                for (var i = 1; i <= films; i++) site.Number(i, "Imdb", "tt0000500");
            for (var i = 1; i <= films && !late; i++) a.Play(i, -1);
            await net.Link(a, b);
            for (var i = 1; i <= films && late; i++) a.Play(i, -1);
            await net.Poll(3);
            var seen = Enumerable.Range(1, films).Count(i => b.Show(i) == "B=seen");
            check(seen == films && b.Account.Offline.Length == 0, $"films that share a wrong identifier, played after linking {late}: {seen} {string.Join(" ", b.Account.Offline)}");
        }
    }

    // Somebody plays something during each part of a very long merge.
    private static async Task Busy(Action<bool, string> check)
    {
        // A plain Jellyfin that is not going to be read is no reason to ask everyone twice.
        foreach (var (what, session) in new (string, CompatAccount)[]
        {
            ("paused", new() { Rules = new(0, 0) }), ("used by another server", new() { Rules = new(), Elsewhere = true }),
            ("off", new() { Rules = new(), Next = DateTimeOffset.UtcNow.AddMinutes(4) }), ("read now", new() { Rules = new() })
        })
        {
            using var plain = new Network(1, "A", "B");
            var (one, two) = (plain.Sites["A"], plain.Sites["B"]);
            await plain.Link(one, two);
            (session.Server, session.Url, session.LastSync) = ("D", "https://d.test", DateTimeOffset.UtcNow.AddHours(-1));
            one.Store.Update(one.User.Id, x => { x.Jellyfin.Add(session); return true; });
            one.Asked.Clear();
            await one.Engine.Refresh(one.User, default);
            check(one.Asked.Count(x => x == "B/Read") == (what == "read now" ? 2 : 1), $"questions with a plain Jellyfin that is {what}: {string.Join(" ", one.Asked)}");
        }

        foreach (var known in new[] { false, true })
        {
            const int parts = 25, all = parts * SyncLibrary.WritesAtOnce + 1;
            using var net = new Network(all, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b);
            for (var film = 2; film <= all && known; film++) a.Play(film, 10);
            if (known) await net.Poll();
            for (var film = 2; film <= all; film++) a.Play(film, -1);
            var written = 0;
            b.Writing = () =>
            {
                if (++written % SyncLibrary.WritesAtOnce != SyncLibrary.WritesAtOnce / 2) return;
                var minute = written / SyncLibrary.WritesAtOnce + 1;
                Task.Run(() => b.Play(1, minute));
                Thread.Sleep(30);
            };
            await b.Poll();
            check(written == all - 1 && b.Account.Applied.Count == all - 1 && b.Account.Pending.Length == 0, $"a long merge ends although somebody is playing, known titles {known}: {written}");
        }
    }
}
