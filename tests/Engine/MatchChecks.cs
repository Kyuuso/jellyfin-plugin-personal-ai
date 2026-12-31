using System.Text.Json;
using Jellyfin.Plugin.PersonalAI.Sync;

// The accounts of the same person, linked without a code because they have the same Trakt.
static class MatchChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        void Shows(Network net, int film, string expected, string why) => check(net.Row(film) == expected, $"{why}: {net.Row(film)}");
        static void Allow(Site site, string peer, bool on = true) => new SyncSetup(site.Store).Match("", peer, on);
        static Network Two(int films, string? a = "me", string? b = "me")
        {
            var net = new Network(films, "A", "B");
            foreach (var (site, other, who) in new[] { (net.Sites["A"], "B", a), (net.Sites["B"], "A", b) })
            {
                Allow(site, other);
                if (who != null) site.Is(who);
            }
            return net;
        }
        static string? State(Site site, string peer) => site.Engine.Matching(site.User.Id, peer);
        static bool Linked(Site a, Site b) => a.Account.Links is [var x] && b.Account.Links is [var y] && x.Id == y.Id && x.Other == b.Node && y.Other == a.Node && x.Auto && y.Auto;

        // Whichever server starts.
        foreach (var first in new[] { "A", "B" })
        {
            using var net = Two(6);
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            var now = DateTime.UtcNow;
            a.Quiet(1, true, 0, now.AddDays(-9));
            b.Quiet(1, false, 30, now.AddDays(-1));
            a.Quiet(2, false, 20, now.AddDays(-5));
            b.Quiet(2, false, 60, now.AddDays(-8));
            a.Quiet(3, false, 20, now.AddDays(-8));
            b.Quiet(3, false, 60, now.AddDays(-5));
            a.Quiet(4, true, 0, now.AddDays(-300));
            b.Quiet(5, false, 45, now.AddDays(-300));
            a.Quiet(6, true, 0, now.AddDays(-3));
            b.Quiet(6, true, 0, now.AddDays(-2));
            await net.Sites[first].Engine.Match(default);
            check(Linked(a, b), "one link, the same on both: " + State(net.Sites[first], first == "A" ? "B" : "A"));
            check(a.Account.Links[0].Policy.Services == 1 && !a.Account.Links[0].Policy.Clears, "with the usual permissions, and what goes to Trakt");
            await net.Poll();
            Shows(net, 1, "A=seen B=seen", first + ": watched wins over half way, although it is older");
            Shows(net, 2, "A=20 B=20", first + ": the last one played, although it is further back");
            Shows(net, 3, "A=60 B=60", first + ": and on the other side");
            Shows(net, 4, "A=seen B=seen", first + ": all the history goes");
            Shows(net, 5, "A=45 B=45", first + ": in both directions");
            Shows(net, 6, "A=seen B=seen", first + ": the same on both");
            check(a.Account.Links[0].Settle == null && b.Account.Links[0].Settle == null, "settled once");
            check(!await a.Tick() || !await a.Tick(), "and the polls rest again");
            // What happens from now on is asked about, as with any other link.
            net.Sites["B"].Online = false;
            a.Play(5, 70);
            b.Play(5, 10);
            b.Online = true;
            await net.Poll();
            check(a.Asks(5) && b.Asks(5), "a later difference is a question");
            check(a.Trakt.Count == 0 && b.Trakt.Count == 0, "nothing is sent to Trakt just for saying who one is");
        }

        // Both decide at the same time: B while it answers the first complete question of A.
        using (var net = Two(3))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Quiet(1, false, 20, DateTime.UtcNow.AddDays(-5));
            b.Quiet(1, false, 60, DateTime.UtcNow.AddDays(-8));
            a.Quiet(2, false, 30, DateTime.UtcNow.AddDays(-5));
            b.Quiet(2, true, 0, DateTime.UtcNow.AddDays(-8));
            a.Quiet(3, false, 10, DateTime.UtcNow.AddDays(-5));
            b.Quiet(3, false, 80, DateTime.UtcNow.AddDays(-5));
            var crossed = 0;
            b.Lies = (action, reply) =>
            {
                if (action != "Read" || reply.Frame == null || reply.Frame.Points.Length == 0 || crossed++ > 0) return reply;
                a.Account.Links.Single();
                b.Poll().GetAwaiter().GetResult();
                return reply;
            };
            await a.Engine.Match(default);
            check(crossed > 0 && Linked(a, b), "both at once");
            await net.Poll(3);
            check(!Enumerable.Range(1, 3).Any(f => a.Asks(f) || b.Asks(f)), "nobody has to choose: " + net.Row(1) + " " + net.Row(2) + " " + net.Row(3));
            Shows(net, 1, "A=20 B=20", "the same decision on both");
            Shows(net, 2, "A=seen B=seen", "also about what was watched");
            check(net.Row(3) is "A=10 B=10" or "A=80 B=80", "and with the same date: " + net.Row(3));
        }

        // Both start at the same time, each before the other one answers.
        using (var net = Two(2))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            var once = 0;
            Task? other = null;
            b.Before = action =>
            {
                if (action == "Match" && once++ == 0) other = b.Engine.Match(default);
            };
            await a.Engine.Match(default);
            await other!;
            check(Linked(a, b), $"a single link when both start: {State(a, "B")} {State(b, "A")}");
            a.Play(1, 25);
            await net.Poll();
            Shows(net, 1, "A=25 B=25", "and it works");
        }
        using (var net = Two(2))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            var once = 0;
            Task? other = null;
            a.Before = action =>
            {
                if (action == "Match" && once++ == 0) other = a.Engine.Match(default);
            };
            await b.Engine.Match(default);
            await other!;
            if (!Linked(a, b)) { a.Engine.Rematch(); b.Engine.Rematch(); await a.Engine.Match(default); }
            check(Linked(a, b), $"nor the other way round: {State(a, "B")} {State(b, "A")}");
        }

        // When it must not happen.
        foreach (var (why, a, b, prepare, state) in new (string, string?, string?, Action<Network>, string?)[]
        {
            ("another person", "me", "other", _ => { }, "Unknown"),
            ("nobody there has said it", "me", null, _ => { }, "Unknown"),
            ("nobody here has said it", null, "me", _ => { }, null),
            ("the other server does not allow it", "me", "me", n => Allow(n.Sites["B"], "A", false), "Off"),
            ("this one does not allow it", "me", "me", n => Allow(n.Sites["A"], "B", false), null),
            ("two users there with the same Trakt", "me", "me", n => n.Sites["B"].Another("me"), "Ambiguous"),
            ("two users here with the same Trakt", "me", "me", n => n.Sites["A"].Another("me"), "Ambiguous"),
            ("the other server is off", "me", "me", n => n.Sites["B"].Online = false, "Offline"),
            ("an earlier version", "me", "me", n => n.Sites["B"].Old = true, "Old"),
        })
        {
            using var net = Two(2, a, b);
            net.Sites["A"].Quiet(1, true, 0, DateTime.UtcNow.AddDays(-3));
            prepare(net);
            await net.Sites["A"].Engine.Match(default);
            check(net.Sites.Values.All(s => s.Account.Links.Count == 0 && s.Account.Drafts.Count == 0 && s.Account.Invites.Count == 0) && State(net.Sites["A"], "B") == state, $"{why}: {State(net.Sites["A"], "B")}");
            check(net.Sites.Values.All(s => s.Account.Local.Count == 0), why + ": and no history is written down");
            check(net.Sites["A"].Asked.All(q => q == "B/Match"), why + ": nor asked for");
        }

        // The administrators allow it later, the same user signs in later, or the server comes back.
        using (var net = Two(2, "me", null))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            await a.Engine.Match(default);
            b.Is("me");
            await a.Engine.Match(default);
            check(a.Account.Links.Count == 0 && a.Asked.Count == 1, "it does not ask again at once");
            b.Engine.Rematch(b.User.Id);
            await b.Engine.Match(default);
            check(Linked(a, b), "but whoever changes does");
            // The user removes it on one side.
            await Task.CompletedTask;
            a.Engine.Decline(a.User.Id, a.Account.Links[0].Id);
            await a.Engine.Disconnect(a.User.Id, a.Account.Links[0].Id, default);
            check(a.Account.Links.Count == 0 && b.Account.Links.Count == 0 && a.Account.Local.Count == 0, "removed on both, without history");
            check(a.Account.Identity?.Id == "me" && b.Account.Identity?.Id == "me", "and they still know who the user is");
            foreach (var site in new[] { a, b }) { site.Engine.Rematch(); await site.Engine.Match(default); }
            check(a.Account.Links.Count == 0 && b.Account.Links.Count == 0 && State(a, "B") == "Declined" && State(b, "A") == "Declined", "it does not come back by itself");
            a.Again(false);
            Check(a.Account.Declined.SequenceEqual(["B"]) && a.Account.Identity?.Id == "me", "not even after a restart");
            a.Engine.Accept(a.User.Id, "B");
            await a.Engine.Match(default);
            check(Linked(a, b), "until the user wants it");
            // An administrator removes the server, and both add it again.
            a.Engine.Decline(a.User.Id, a.Account.Links[0].Id);
            await a.Engine.Disconnect(a.User.Id, a.Account.Links[0].Id, default);
            var (here, there) = (new SyncSetup(a.Store), new SyncSetup(b.Store));
            here.Remove("", "B");
            here.Service("", "Trakt", "id", null);
            await a.Engine.Match(default);
            there.Accept("", here.Add("", "B", "https://b.test", "https://a.test"));
            check(b.Store.Peer("A")!.Match && !a.Store.Peer("B")!.Match, "a new code keeps what the other administrator chose");
            here.Match("", "B", true);
            a.Engine.Rematch();
            await a.Engine.Match(default);
            check(Linked(a, b), "a server that comes back is another start");

            void Check(bool ok, string why) => check(ok, why);
        }

        // A link made with a code stays as it is, and one that is on its way is not disturbed.
        using (var net = Two(2))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Engine.Invite(a.User, "B", "Future", new());
            await b.Engine.Match(default);
            check(State(b, "A") == "Busy" && a.Account.Invites.Single() is { Auto: false }, "a code that somebody is using");
            await net.Link(a, b, mode: "Future");
            a.Engine.Rematch();
            await a.Engine.Match(default);
            check(State(a, "B") == "Linked" && a.Account.Links.Single() is { Auto: false, Settle: null }, "already linked");
        }

        // The answer to the last step is lost, or the server stops before it arrives.
        foreach (var restart in new[] { false, true })
        {
            using var net = Two(2);
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Quiet(1, false, 20, DateTime.UtcNow.AddDays(-5));
            b.Quiet(1, false, 60, DateTime.UtcNow.AddDays(-8));
            b.Lies = (action, reply) =>
            {
                if (action == "Activate") a.Online = false;
                return action == "Activate" ? new(Error: "Lost") : reply;
            };
            await a.Engine.Match(default);
            check(a.Account.Links.Count == 0 && a.Account.Drafts.Single().Prepared != null && b.Account.Links.Count == 1, "the last answer was lost");
            b.Lies = null;
            if (restart) a.Again(false);
            a.Online = true;
            await a.Poll();
            check(Linked(a, b), "and the next poll finds the link");
            await net.Poll();
            Shows(net, 1, "A=20 B=20", "and settles it as always");
        }

        // A third server that is off does not hold it, and what was asked about it before is still a question.
        using (var net = new Network(3, "A", "B", "C"))
        {
            var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
            await net.Link(a, c);
            c.Online = false;
            a.Play(1, 20);
            c.Play(1, 50);
            c.Online = true;
            await net.Poll();
            check(a.Asks(1), "a question from before");
            foreach (var (site, other) in new[] { (a, "B"), (b, "A") }) { Allow(site, other); site.Is("me"); }
            a.Play(2, 15);
            b.Quiet(2, false, 70, DateTime.UtcNow.AddDays(-2));
            await b.Engine.Match(default);
            await net.Poll(3);
            check(a.Asks(1) && c.Asks(1), "is not answered for the user");
            Shows(net, 2, "A=15 B=15 C=15", "and the new link is settled for all");
        }

        // Saying who one is, through the real controller. Nothing of the token is stored.
        using (var net = Two(1, null, "abc-123"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Person = ("abc-123", "Someone");
            check((await a.Service("Identify", new(1))).Status == 200, "a code to type");
            check((await a.Service("Identified", new(1))).Body.GetProperty("Connected").GetBoolean() == false, "too soon");
            a.Skip();
            check((await a.Service("Identified", new(1))).Body.GetProperty("Connected").GetBoolean(), "recognized");
            check(a.Account is { Identity: { Id: "abc-123", Name: "Someone" }, Providers.Count: 0 } && !a.Trakt.Any(t => t.Contains("revoke")), "without connecting the service, or disconnecting it on another server");
            check(!a.Disk().Contains("person-token"), "the token is not on the disk");
            await a.Engine.Match(default);
            check(Linked(a, b), "and it is enough to be linked");
            check(!a.Sent.Any(s => s.Contains("abc-123") || s.Contains("Someone")), "the other server is not told who it is");
            check((await a.Service("Forget", new(1))).Status == 204 && a.Account.Identity == null && a.Account.Links.Count == 1, "forgetting it keeps the link");
        }

        // A connected account says it too, and replaces the other way of saying it.
        using (var net = Two(1, null, "test"))
        {
            var (a, b) = (net.Sites["A"], net.Sites["B"]);
            a.Connect(linked: false);
            a.Person = ("other", "Other");
            await a.Service("Identify", new(1));
            a.Skip();
            check((await a.Service("Identified", new(1))).Status != 200 && a.Account is { Trakt: null, Identity.Id: "test" }, "the connected account decides");
            a.Person = null;
            await a.Engine.Match(default);
            check(Linked(a, b), "the connected account is enough");
            a.Play(1, -1);
            await net.Poll();
            check(a.Trakt.Count(t => t.Contains("/sync/history")) == 1 && b.Trakt.Count == 0, "and what is watched is sent once");
        }

        var (one, two) = (new SyncPeer("B", "https://b.test", Network.Secret("A", "B")), new SyncPeer("C", "https://c.test", Network.Secret("A", "C")));
        check(new PeerChannel("A", one).Mark("me") == new PeerChannel("B", new("A", "https://a.test", one.Secret)).Mark("me")
            && new PeerChannel("A", one).Mark("me") != new PeerChannel("A", two).Mark("me") && new PeerChannel("A", one).Mark("me") != new PeerChannel("A", one).Mark("you"), "a mark only means something between two servers");
    }
}
