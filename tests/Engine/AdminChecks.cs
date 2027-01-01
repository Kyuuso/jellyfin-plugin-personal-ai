using System.Text.Json;
using Jellyfin.Plugin.PersonalAI.Sync;

// The accounts that the two administrators link for people who will not do it.
static class AdminChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
        static void Offer(Site site, string peer, bool on = true) => site.Engine.Propose(peer, on ? [site.User.Id] : []);
        static async Task<SyncProposed> Seen(Site site, string peer) => (await site.Engine.Proposals(peer, default)).List.Single();
        static async Task<Guid> Weigh(Site site, string peer) => Json(await site.Engine.Weigh(peer, (await Seen(site, peer)).Id, site.User.Id, default)).GetProperty("Id").GetGuid();
        async Task Fails(string code, Func<Task> run, string why)
        {
            try { await run(); check(false, why + ": nothing happened"); }
            catch (SetupException ex) { check(ex.Message == code, why + ": " + ex.Message); }
        }
        void Clean(Network net, string why) => check(net.Sites.Values.All(s => s.Account is { Links.Count: 0, Drafts.Count: 0, Invites.Count: 0, Local.Count: 0, Baseline.Count: 0 }), why + ": and nothing is left behind");

        // From the proposal to the link, whoever proposes.
        foreach (var (first, second) in new[] { ("A", "B"), ("B", "A") })
        {
            using var net = new Network(5, "A", "B");
            var (a, b) = (net.Sites[first], net.Sites[second]);
            var now = DateTime.UtcNow;
            a.Quiet(1, true, 0, now.AddDays(-9));
            b.Quiet(1, false, 30, now.AddDays(-1));
            a.Quiet(2, false, 20, now.AddDays(-5));
            b.Quiet(2, false, 60, now.AddDays(-8));
            b.Quiet(3, true, 0, now.AddDays(-300));
            check((await b.Engine.Proposals(first, default)) is ("Ready", []), "nobody is named before it is proposed");
            Offer(a, second);
            check(a.Engine.People(second).Single().State == "Proposed" && a.Account.Local.Count == 0 && a.Account.Baseline.Count == 0, "a proposal reads no history");
            a.Again(false);
            var seen = await Seen(b, first);
            check(seen.Name == "test" && b.Account.Links.Count == 0, "the other administrator sees the name, after a restart too");
            for (var i = 0; i < 2; i++) await net.Sites[first].Engine.Match(default);
            check(a.Account.Links.Count == 0, "one administrator alone does not link anybody");

            var plan = Json(await b.Engine.Weigh(first, seen.Id, b.User.Id, default));
            check(plan.GetProperty("Who").GetString() == "test" && plan.GetProperty("Counts").EnumerateArray().Sum(c => c.GetProperty("Changes").GetInt32() + c.GetProperty("Conflicts").GetInt32()) > 0, "what would change: " + plan);
            check(a.Account.Links.Count == 0 && b.Account.Links.Count == 0, "looking links nobody");
            net.Sites.Values.ToList().ForEach(s => check(s.Show(1) == (s == a ? first + "=seen" : second + "=30"), "nor changes a title"));
            // Looking again replaces what was there.
            var id = await Weigh(b, first);
            await Fails("Retry", () => b.Engine.Bind(b.User.Id, plan.GetProperty("Id").GetGuid(), default), "what was seen before");
            await b.Engine.Bind(b.User.Id, id, default);
            check(a.Account.Links is [{ Auto: true, Admin: "test" } x] && b.Account.Links is [{ Auto: true, Admin: "test" } y] && x.Id == y.Id, "linked on both, and it says by whom");
            check(a.Account.Links[0].Policy.Services == 0 && b.Account.Links[0].Policy.Services == 0, "nothing goes to an external service");
            check(a.Account.Proposed.Count == 0 && a.Engine.People(second).Single() is { State: "Linked", Who: "test" } && (await b.Engine.Proposals(first, default)).List.Length == 0, "the proposal is over");
            await net.Poll();
            check(a.Show(1).EndsWith("=seen") && b.Show(1).EndsWith("=seen") && a.Show(2).EndsWith("=20") && b.Show(2).EndsWith("=20") && a.Show(3).EndsWith("=seen"), "the histories come together without questions: " + net.Row(1) + " " + net.Row(2) + " " + net.Row(3));
            a.Play(4, 25);
            await net.Poll();
            check(b.Show(4).EndsWith("=25"), "and go on: " + net.Row(4));

            // The person leaves, on either side. Neither administrator can bring them back.
            a.Engine.Decline(a.User.Id, a.Account.Links[0].Id);
            await a.Engine.Disconnect(a.User.Id, a.Account.Links[0].Id, default);
            Offer(a, second);
            check(a.Account.Proposed.Count == 0 && a.Engine.People(second).Single().State == "Refused", "who has left is not proposed");
            Offer(b, first);
            var back = await Seen(a, second);
            await Fails("RefusedHere", () => a.Engine.Weigh(second, back.Id, a.User.Id, default), "nor chosen");
            a.Again(false);
            check(a.Account.Declined.SequenceEqual([second]), "not even after a restart");
            a.Engine.Accept(a.User.Id, second);
            await a.Engine.Bind(a.User.Id, await Weigh(a, second), default);
            check(a.Account.Links.Count == 1 && b.Account.Links.Count == 1, "until they allow it");
        }

        // A link made with a code and removed says the same.
        using (var net = new Network(1, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await net.Link(a, b);
            check(a.Account.Links[0].Admin == null && b.Account.Links[0].Admin == null, "a code is not an administrator");
            Offer(a, "B");
            check(a.Account.Proposed.Count == 0, "who is already linked is not proposed");
            b.Engine.Decline(b.User.Id, b.Account.Links[0].Id);
            await b.Engine.Disconnect(b.User.Id, b.Account.Links[0].Id, default);
            Offer(a, "B");
            var seen = await Seen(b, "A");
            await Fails("RefusedHere", () => b.Engine.Weigh("A", seen.Id, b.User.Id, default), "who left a link of their own");
        }

        // What stops it, before and after looking.
        foreach (var (why, code, before, after) in new (string, string, Action<Network>?, Action<Network>?)[]
        {
            ("the proposal is taken back", "Withdrawn", n => Offer(n.Sites["A"], "B", false), null),
            ("taken back while the other one looks", "Retry", null, n => Offer(n.Sites["A"], "B", false)),
            ("the other server is off", "NoLink", n => n.Sites["A"].Online = false, null),
            ("off while the other one looks", "Retry", null, n => n.Sites["A"].Online = false),
            ("an earlier version", "OldLink", n => n.Sites["A"].Old = true, null),
            ("the person is already using a code there", "Busy", n => n.Sites["A"].Engine.Invite(n.Sites["A"].User, "B", "Merge", new()), null),
            ("or here", "Busy", n => n.Sites["B"].Engine.Invite(n.Sites["B"].User, "A", "Merge", new()), null),
            ("something is watched meanwhile", "Retry", null, n => n.Sites["B"].Play(1, 40)),
        })
        {
            using var net = new Network(2, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Quiet(1, true, 0, DateTime.UtcNow.AddDays(-3));
            Offer(a, "B");
            var seen = await Seen(b, "A");
            before?.Invoke(net);
            if (after == null) await Fails(code, () => b.Engine.Weigh("A", seen.Id, b.User.Id, default), why);
            else
            {
                var id = await Weigh(b, "A");
                after(net);
                await Fails(code, () => b.Engine.Bind(b.User.Id, id, default), why);
                a.Online = true;
                await b.Engine.Drop(b.User.Id, id, default);
            }
            check(a.Account.Links.Count == 0 && b.Account.Links.Count == 0, why + ": nobody is linked");
            if (code != "Busy") { Offer(a, "B", false); Clean(net, why); }
        }

        // Another server, a proposal that is not real, and a server that is removed.
        using (var net = new Network(1, "A", "B", "C"))
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            Offer(a, "B");
            var seen = await Seen(b, "A");
            check((await c.Engine.Proposals("A", default)).List.Length == 0, "a third server does not see the name");
            await Fails("Withdrawn", () => c.Engine.Weigh("A", seen.Id, c.User.Id, default), "nor can use it");
            await Fails("Withdrawn", () => b.Engine.Weigh("A", SyncStore.Secret(), b.User.Id, default), "one that is made up");
            await Fails("Withdrawn", () => b.Engine.Weigh("A", null, b.User.Id, default), "or missing");
            a.Engine.Invite(a.User, "C", "Merge", new());
            var draft = Json(await c.Engine.Preview(c.User, "A", a.Account.Invites.Single().Code, "Merge", new(), default)).GetProperty("Id").GetGuid();
            await Fails("Retry", () => c.Engine.Bind(c.User.Id, draft, default), "what a person has started is not for the administrator");
            await c.Engine.Drop(c.User.Id, draft, default);
            check(c.Account.Drafts.Count == 1, "nor to be cancelled");
            new SyncSetup(a.Store).Remove("", "B");
            a.Engine.Withdraw("B");
            check(a.Account.Proposed.Count == 0, "another server with that name would not see it");
            await Fails("Gone", () => Task.Run(() => a.Engine.Propose("B", [a.User.Id])), "a server that is not there");
        }

        // It was another person, and each administrator goes back.
        static Task<(int Restored, int Left)> Undo(Site site, string peer) => site.Engine.Undo(site.User.Id, site.Engine.People(peer).Single().Undo ?? Guid.Empty, default);
        static async Task Join(Site a, Site b)
        {
            Offer(a, b.Name);
            await b.Engine.Bind(b.User.Id, await Weigh(b, a.Name), default);
        }
        static string Kept(Network net, string name) => Path.Combine(net.Folder, name, "kept");
        foreach (var restart in new[] { false, true })
        {
            using var net = new Network(8, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            var now = DateTime.UtcNow;
            a.Quiet(1, true, 0, now.AddDays(-9));
            b.Quiet(1, false, 30, now.AddDays(-1));
            a.Quiet(2, false, 20, now.AddDays(-5));
            b.Quiet(2, false, 60, now.AddDays(-8));
            a.Quiet(3, true, 0, now.AddDays(-4));
            b.Quiet(4, false, 45, now.AddDays(-3));
            b.Quiet(5, true, 0, now.AddDays(-2));
            a.Quiet(6, true, 0, now.AddDays(-7));
            b.Quiet(6, true, 0, now.AddDays(-6));
            string Rows() => string.Join(" ", Enumerable.Range(1, 6).Select(net.Row));
            var (before, dates) = (Rows(), Enumerable.Range(1, 6).SelectMany(f => new[] { a.Date(f), b.Date(f) }).ToArray());

            Offer(a, "B");
            var counts = Json(await b.Engine.Weigh("A", (await Seen(b, "A")).Id, b.User.Id, default)).GetProperty("Counts").EnumerateArray().ToDictionary(c => c.GetProperty("Server").GetString()!, c => c.GetProperty("Titles").EnumerateArray().Select(t => t.GetString()!).ToArray());
            check(counts["A"].SequenceEqual(["Film 5", "Film 4", "Film 1", "Film 2"]) || counts["A"].Order().SequenceEqual(["Film 1", "Film 2", "Film 4", "Film 5"]), "some titles by their name: " + string.Join(", ", counts["A"]));
            check(counts["B"].Contains("Film 3") && !counts["B"].Contains("Film 6"), "and only those that change: " + string.Join(", ", counts["B"]));
            check(!Directory.Exists(Kept(net, "A")) && !Directory.Exists(Kept(net, "B")), "nothing is kept just for looking");
            await b.Engine.Bind(b.User.Id, await Weigh(b, "A"), default);
            await net.Poll();
            check(Rows() != before && a.Show(5) == "A=seen" && b.Show(3) == "B=seen", "together: " + Rows());
            // Each of them goes on.
            a.Play(5, 10);
            b.Play(7, 35);
            a.Play(8, 15);
            await net.Poll();
            check(a.Show(7) == "A=35" && b.Show(8) == "B=15", "and they share what comes next");
            if (restart) { a.Again(false); b.Again(false); }
            check(a.Engine.People("B").Single() is { State: "Linked", With: "test", Undo: not null }, "it can be undone");
            var (restored, left) = await Undo(a, "B");
            check(a.Account.Links.Count == 0 && b.Account.Links.Count == 0 && a.Engine.People("B").Single() is { State: null, Undo: null }, "the link is over on both, and can be made again with the right one");
            check(b.Engine.People("A").Single() is { State: null, Undo: not null }, "the other one keeps its own");
            check(a.Show(7) == "A=0" && a.Show(8) == "A=15" && a.Show(5) != "A=0", $"what came from the other goes, what was watched here stays: {a.Show(7)} {a.Show(8)} {a.Show(5)}, {restored} {left}");
            await Undo(b, "A");
            check(b.Show(8) == "B=0" && b.Show(7) == "B=35", "the same there: " + b.Show(8) + " " + b.Show(7));
            var after = Enumerable.Range(1, 6).SelectMany(f => new[] { a.Date(f), b.Date(f) }).ToArray();
            check(Rows() == before.Replace("A=0 B=seen", "A=seen B=seen") && left == 1, "as it was: " + Rows() + " / " + before);
            check(Enumerable.Range(0, 12).Where(i => i != 8).All(i => after[i] == dates[i]), "with its dates");
            check(Directory.GetFiles(Kept(net, "A")).Length == 0 && Directory.GetFiles(Kept(net, "B")).Length == 0, "and nothing is kept any more");
            await Fails("Lost", () => Undo(a, "B"), "only once");
            await Join(a, b);
            await net.Poll();
            check(a.Account.Links.Count == 1 && a.Show(3) == "A=seen" && b.Show(3) == "B=seen", "and it can be linked again: " + net.Row(3));
        }

        // The person leaves first. The files of a title get their own state back.
        using (var net = new Network(3, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            var other = a.Version(1);
            a.Quiet(other, false, 25, DateTime.UtcNow.AddDays(-6));
            b.Quiet(1, true, 0, DateTime.UtcNow.AddDays(-1));
            await Join(a, b);
            await net.Poll();
            check(a.Show(1) == "A=seen", "watched there: " + a.Show(1) + " " + a.Show(other));
            a.Engine.Decline(a.User.Id, a.Account.Links[0].Id);
            await a.Engine.Disconnect(a.User.Id, a.Account.Links[0].Id, default);
            check(a.Show(1) == "A=seen" && a.Engine.People("B").Single() is { State: "Refused", Undo: not null }, "leaving takes nothing away");
            a.Watching = a.Films[1].Id;
            await Fails("Watching", () => Undo(a, "B"), "while something is on");
            a.Watching = null;
            await Undo(a, "B");
            check(a.Show(1) == "A=25" && a.Show(other) == "A=25" && a.Account.Declined.SequenceEqual(["B"]), "its version too, and they still do not want to: " + a.Show(1) + " " + a.Show(other));
        }

        // When it cannot be kept, there is no link. What was kept for one that was not made goes away, and so does that of a deleted user.
        using (var net = new Network(1, "A", "B", "C"))
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            a.Quiet(1, true, 0, DateTime.UtcNow.AddDays(-1));
            File.WriteAllText(Kept(net, "B"), "");
            Offer(a, "B");
            var id = await Weigh(b, "A");
            try { await b.Engine.Bind(b.User.Id, id, default); check(false, "linked without a way back"); }
            catch (IOException) { check(a.Account.Links.Count == 0 && b.Account.Links.Count == 0 && b.Show(1) == "B=0", "no way back, no link"); }
            File.Delete(Kept(net, "B"));
            b.Store.Kept.Save(b.User.Id, new(Guid.NewGuid(), "A", "test", DateTimeOffset.UtcNow, []));
            b.Store.Expire();
            check(Directory.GetFiles(Kept(net, "B")).Length == 0, "one that was not made");
            await b.Engine.Bind(b.User.Id, await Weigh(b, "A"), default);
            await net.Poll();
            b.Store.Expire();
            check(Directory.GetFiles(Kept(net, "B")).Length == 1, "one in use stays");
            await net.Link(b, c);
            await Fails("Others", () => Undo(b, "A"), "another server would bring it back");
            check(b.Account.Links.Count == 2, "and nothing has changed");
            var kept = b.Store.Kept.Read(b.User.Id, b.Account.Links[0].Id);
            b.Store.Kept.Save(b.User.Id, kept with { At = DateTimeOffset.UtcNow - KeptStore.Life - TimeSpan.FromDays(1) });
            b.Store.Expire();
            check(b.Account is { Taken.Count: 0, Links.Count: 2 } && b.Engine.People("A").Single() is { State: "Linked", Undo: null }, "after 90 days it is forgotten, and the link goes on");
            check(a.Store.Stored().Contains(a.User.Id) && Directory.GetFiles(Kept(net, "A")).Length == 1, "kept there");
            await a.Engine.Forget(a.User.Id);
            check(Directory.GetFiles(Kept(net, "A")).Length == 0 && a.Store.Stored().Length == 0, "a deleted user leaves nothing");
        }

        // Going back is not something that was watched, so Trakt hears nothing of it.
        using (var net = new Network(4, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Connect(true);
            a.Play(1, 20);
            await a.Poll();
            a.Quiet(2, true, 0, DateTime.UtcNow.AddDays(-3));
            b.Quiet(1, true, 0, DateTime.UtcNow.AddMinutes(1));
            b.Quiet(3, true, 0, DateTime.UtcNow.AddDays(-2));
            await Join(a, b);
            await net.Poll();
            check(a.Show(1) == "A=seen" && a.Show(3) == "A=seen", "together: " + net.Row(1) + " " + net.Row(3));
            var sent = a.Trakt.Count;
            check(sent > 0, "its Trakt is connected");
            await Undo(a, "B");
            for (var i = 0; i < 3; i++) await a.Poll();
            check(a.Show(1) == "A=20" && a.Show(2) == "A=seen" && a.Show(3) == "A=0", "back: " + a.Show(1) + " " + a.Show(2) + " " + a.Show(3));
            check(a.Trakt.Count == sent, "Trakt is told nothing: " + string.Join(" ", a.Trakt.Skip(sent)));
            a.Play(4, -1);
            for (var i = 0; i < 3; i++) await a.Poll();
            check(a.Trakt.Count > sent && a.Trakt.Skip(sent).All(t => t.Contains("104")), "and only what is watched next reaches it: " + string.Join(" ", a.Trakt.Skip(sent)));
        }

        // What was kept is damaged or gone. The person can leave all the same.
        foreach (var gone in new[] { false, true })
        {
            using var net = new Network(1, "A", "B");
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            b.Quiet(1, true, 0, DateTime.UtcNow.AddDays(-1));
            await Join(a, b);
            await net.Poll();
            if (gone) Directory.Delete(Kept(net, "A"), true);
            else File.WriteAllText(Directory.GetFiles(Kept(net, "A")).Single(), "{");
            await a.Engine.Disconnect(a.User.Id, a.Account.Links[0].Id, default);
            check(a.Account.Links.Count == 0 && b.Account.Links.Count == 0 && a.Show(1) == "A=seen", "left: " + gone);
            check(a.Engine.People("B").Single() is { Undo: null }, "and there is nothing to go back to");
        }

        // The last answer is lost, and the polls finish it.
        using (var net = new Network(1, "A", "B"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            Offer(a, "B");
            var id = await Weigh(b, "A");
            a.Lies = (action, reply) =>
            {
                if (action == "Activate") b.Online = false;
                return action == "Activate" ? new(Error: "Lost") : reply;
            };
            await Fails("Linking", () => b.Engine.Bind(b.User.Id, id, default), "it is on its way");
            (a.Lies, b.Online) = (null, true);
            await b.Poll();
            check(a.Account.Links.Count == 1 && b.Account.Links is [{ Admin: "test" }], "and ends by itself");
        }
    }
}
