using Jellyfin.Plugin.PersonalAI;
using Jellyfin.Plugin.PersonalAI.Sync;
using Jellyfin.Plugin.PersonalAI.Wrapped;
using MediaBrowser.Controller.Library;

var count = 0;
void Check(bool ok, string why)
{
    if (!ok) throw new Exception(why);
    count++;
}
void Shows(Network net, int film, string expected, string why) => Check(net.Row(film) == expected, $"{why}: {net.Row(film)}");

// All of them, or only the ones named, to run several at the same time.
(string Name, Func<Task> Run)[] parts =
[
    ("restored", Restored), ("unsaved", Unsaved), ("forged", Forged), ("broken", Broken), ("hidden", Hidden), ("long", Long), ("deleted", Deleted), ("watched", Watched), ("idle", Idle),
    ("versions", () => { VersionChecks.Run(Check); return Task.CompletedTask; }), ("imports", () => { ImportChecks.Run(Check); return Task.CompletedTask; }),
    ("edges", () => EdgeChecks.Run(Check)), ("titles", () => TitleChecks.Run(Check)), ("years", () => YearChecks.Run(Check)), ("lists", () => ListChecks.Run(Check)), ("setup", Setup), ("match", () => MatchChecks.Run(Check)), ("admin", () => AdminChecks.Run(Check))
];
if (args.Except(parts.Select(p => p.Name)).Any()) throw new ArgumentException("Unknown part");
foreach (var part in parts)
    if (args.Length == 0 || args.Contains(part.Name)) await part.Run();
Console.WriteLine($"{count} checks passed");

// An administrator changes the servers from the dashboard, without restarting anything.
async Task Setup()
{
    using var net = new Network(2, "A", "B", "C");
    var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
    await net.Link(a, b);
    var here = new SyncSetup(a.Store);
    var open = a.Engine.Channels["C"];
    Check(await a.Engine.Check("B", default) == "Ready" && await a.Engine.Check("None", default) == "Gone", "a server that answers");
    b.Online = false;
    Check(await a.Engine.Check("B", default) == "Offline", "one that does not");
    b.Online = true;
    var code = here.Renew("", "B", "https://a.test");
    Check(ReferenceEquals(a.Engine.Channels["C"], open), "the other connections go on with their session");
    Check(await a.Engine.Check("B", default) == "Waiting", "the other administrator has not used the code");
    a.Play(1, 20);
    await net.Poll();
    Shows(net, 1, "A=20 B=0 C=0", "and nothing goes through meanwhile");
    // B knows A by the address where it is, which the code repeats.
    b.Sent.Clear();
    a.Online = false;
    try { await b.Accept(code); Check(false, "the server of the code is off"); } catch (SetupException ex) { Check(ex.Message == "NoAnswer" && a.Store.Peer("B")!.Join != null, "off: " + ex.Message); }
    a.Online = true;
    await b.Accept(code);
    Check(b.Sent.Count == 1 && !b.Sent[0].Contains(b.Store.Peer("A")!.Secret) && b.Store.Peer("A")!.Secret == a.Store.Peer("B")!.Secret, "the key does not travel");
    try { await c.Accept(code); Check(false, "used twice"); } catch (SetupException ex) { Check(ex.Message is "Spent" or "AddressTaken", "used twice: " + ex.Message); }
    Check(await a.Engine.Check("B", default) == "Ready" && await b.Engine.Check("A", default) == "Ready", "with the code");
    await net.Poll();
    Shows(net, 1, "A=20 B=20 C=0", "the accounts were still linked");
    here.Turn(false);
    a.Play(1, 40);
    b.Play(2, 10);
    b.Engine.Channels["A"].Remote = Guid.Empty;
    Check(a.Engine.Channels.Count == 0 && await a.Engine.Check("B", default) == "Gone", "off");
    here.Turn(true);
    Check(await b.Engine.Check("A", default) == "Ready", "on again");
    here.Remove("", "B");
    Check(await b.Engine.Check("A", default) == "Waiting", "a server that was removed cannot get in");
    a.Old = true;
    Check(await b.Engine.Check("A", default) == "Old" && (await b.Engine.Look("https://a.test", default)) is { Plugin: true, Pairs: false }, "one that cannot use the new codes");
    a.Old = false;
    Check(await a.Engine.Check("C", default) == "Ready", "and the others can");
}

// A returns to a state in which it does not know what it had already shared.
async Task Restored()
{
    foreach (var links in new[] { "both", "sends", "alone", "relayed" })
    {
        using var net = new Network(3, "A", "B", "C");
        var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
        // A only sends, or B must not relay what it receives from A.
        await net.Link(a, b, links == "sends" ? new(Receive: 0) : links == "alone" ? new(Forward: false) : null, links == "alone" ? new(Relay: false) : null);
        if (links == "relayed") await net.Link(b, c);
        a.Connect(linked: true);
        b.Connect(linked: false);
        a.Play(1, 10);
        await net.Poll();
        a.Backup();
        a.Play(1, 80);
        a.Play(2, -1);
        await net.Poll();
        var sent = a.Trakt.Count;
        Check(sent > 0 && a.Trakt.Any(t => t.Contains("/sync/history")), "what A plays reaches its Trakt");
        a.Restore();
        var behind = links == "relayed" ? " C=80" : " C=0";
        Shows(net, 1, "A=10 B=80" + behind, "restored");
        await net.Poll(3);
        if (links == "sends")
        {
            Shows(net, 1, "A=10 B=80 C=0", "a server that only sends does not take anything back");
            a.Play(1, 12);
            await net.Poll();
            Shows(net, 1, "A=12 B=80? C=0", "but the other one does not go back without asking");
            continue;
        }
        Shows(net, 1, "A=80 B=80" + behind, "A recovers its progress from the other server");
        Shows(net, 2, "A=seen B=seen" + (links == "relayed" ? " C=seen" : " C=0"), "and what it had finished");
        Check(a.Trakt.Count == sent && b.Trakt.Count == 0, "nothing of that is a new view for the services");
        Check(a.Account.Untold.Count == 0 && a.Account.Offline.Length == 0, "the other server is told only once");
        a.Play(1, 12);
        await net.Poll(3);
        Shows(net, 1, "A=12 B=12" + (links == "relayed" ? " C=12" : " C=0"), "it already knows it when it is played again");
        Check(b.Trakt.Count == 0, "the services of B still receive only what is played on B");
        b.Play(1, 30);
        await net.Poll(3);
        Shows(net, 1, "A=30 B=30" + (links == "relayed" ? " C=30" : " C=0"), "and everything goes on as before");
    }

    // One question to B is enough, and B can be the first one to ask.
    foreach (var first in new[] { "A", "B" })
    {
        using var net = new Network(3, "A", "B");
        var (a, b) = (net.Sites["A"], net.Sites["B"]);
        await net.Link(a, b, new(Clears: true), new(Clears: true));
        a.Play(1, 10);
        await net.Poll();
        a.Backup();
        a.Play(1, 80);
        a.Play(2, -1);
        await net.Poll();
        a.Restore();
        if (first == "A")
        {
            await a.Poll();
            Shows(net, 1, "A=80 B=80", "the answer already brings what was lost");
            continue;
        }
        foreach (var minutes in new[] { 1, 2, 3, 4, 5 }) a.Play(3, minutes);
        a.Play(1, 12);
        a.Play(2, -1);
        await b.Poll();
        Shows(net, 1, "A=12 B=80?", "what it plays now does not replace what it does not know, although its counter is higher");
        await net.Poll(3);
        Shows(net, 1, "A=12? B=80?", "and both ask");
        Shows(net, 2, "A=seen B=seen", "the same state is no question");
        Check(b.Account.Applied.Values.Count(p => p.Origin == a.Node) > 0, "what was played after the restore is still of A");
    }

    // B does not have the film and C is off, so nobody can say yet what is missing.
    {
        using var net = new Network(2, "A", "B", "C");
        var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
        b.Gone.Add(b.Films[0].Id);
        await net.Link(a, b);
        await net.Link(b, c);
        a.Play(1, 10);
        await net.Poll();
        a.Backup();
        a.Play(1, 80);
        await net.Poll();
        Shows(net, 1, "A=80 B=0 C=80", "C receives it through B");
        a.Restore();
        a.Play(1, 12);
        c.Online = false;
        await net.Poll();
        Shows(net, 1, "A=12 B=0 C=80", "C is off");
        c.Online = true;
        await net.Poll(3);
        Shows(net, 1, "A=12? B=0 C=80?", "it says so when it returns");
        // The answer of B is not complete while C is off, so this start is told again. The choice still counts.
        await c.Choose(1, p => p.Position == TimeSpan.FromMinutes(80).Ticks);
        await net.Poll(3);
        Shows(net, 1, "A=80 B=0 C=80", "and the choice settles it");
    }
    {
        using var net = new Network(2, "A", "B", "C");
        var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
        await net.Link(a, b);
        await net.Link(b, c);
        a.Play(1, 10);
        await net.Poll();
        a.Backup();
        a.Play(1, 80);
        await net.Poll();
        a.Restore();
        a.Play(1, 12);
        c.Online = false;
        await net.Poll(3);
        Shows(net, 1, "A=12? B=80? C=80", "B asks although C is off");
        await b.Choose(1, p => p.Position == TimeSpan.FromMinutes(80).Ticks);
        await net.Poll(3);
        Check(a.Account.Untold.Count == 1, "the answer of B is not complete yet");
        Shows(net, 1, "A=80 B=80 C=80", "but its choice is not asked again");
        a.Start();
        Check(a.Account.Untold.Count == 1 && a.Account.Runs.Count == 2, "several starts are told together");
        b.Start();
        var (gone, kept) = (b.Account.Links[0].Id, b.Account.Links[1].Id);
        await b.Engine.Disconnect(b.User.Id, gone, default);
        Check(b.Account.Untold.Keys.Single() == kept, "a link that is removed has nothing to be told");
    }

    // Before the first contact, it plays the same title further back.
    foreach (var minutes in new[] { 12, 90 })
    {
        using var net = new Network(3, "A", "B");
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
        a.Play(1, minutes);
        await net.Poll();
        b.Online = true;
        await net.Poll(3);
        Shows(net, 1, $"A={minutes}? B=80?", "two independent changes of the same server are a question");
        await a.Choose(1, p => p.Position == TimeSpan.FromMinutes(minutes).Ticks);
        await net.Poll(3);
        Shows(net, 1, $"A={minutes} B={minutes}", "which is settled like any other");
        Shows(net, 3, "A=6 B=6", "a title that was not played again is recovered");
    }

    // One of the others was off when A noticed.
    foreach (var played in new[] { false, true })
    {
        using var net = new Network(3, "A", "B", "C");
        var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
        await net.Link(a, b);
        await net.Link(a, c);
        a.Play(1, 10);
        await net.Poll();
        a.Backup();
        a.Play(2, 40);
        await net.Poll();
        b.Online = false;
        a.Play(1, 80);
        await net.Poll();
        a.Restore();
        (b.Online, c.Online) = (true, false);
        await net.Poll(3);
        Shows(net, 2, "A=40 B=40 C=40", "B returns what it has");
        Shows(net, 1, "A=10 B=10 C=80", "and does not have the rest");
        Check(a.Account.Untold.Count == 1, "C has not been told yet");
        foreach (var film in new[] { 3, 3, 3, 3 }) a.Play(film, 20);
        if (played) a.Play(1, 15);
        c.Online = true;
        await net.Poll(3);
        Shows(net, 1, played ? "A=15? B=10? C=80?" : "A=80 B=80 C=80", "C is told when it returns");
        Check(a.Account.Untold.Count == 0, "then all of them know");
        if (!played) continue;
        await c.Choose(1, p => p.Position == TimeSpan.FromMinutes(80).Ticks);
        await net.Poll(3);
        Shows(net, 1, "A=80 B=80 C=80", "and the choice settles it everywhere");
    }
}

// It stopped before saving the last seconds, but the others had already read them.
async Task Unsaved()
{
    using var net = new Network(2, "A", "B");
    var (a, b) = (net.Sites["A"], net.Sites["B"]);
    await net.Link(a, b);
    a.Play(1, 10);
    await net.Poll();
    a.Backup();
    a.Play(1, 50);
    await b.Poll();
    Shows(net, 1, "A=50 B=50", "B reads it before it is saved");
    a.Restore();
    a.Play(2, 5);
    await net.Poll(3);
    Shows(net, 1, "A=50 B=50", "it returns");
    Shows(net, 2, "A=5 B=5", "with what was played after that");
    Check(b.Account.Applied.Values.Single(p => p.Media.Ids["Tmdb"] == "102").Origin == a.Node, "which is still of A");
    // A wrong claim, about B or about somebody that is not asking.
    var link = a.Account.Links.Single();
    foreach (var claims in new Dictionary<Guid, SyncClaim>[] { new() { [Guid.NewGuid()] = new(1, []) }, new() { [a.Node] = new(-1, []) }, new() { [a.Node] = null! } })
        Check((await b.Engine.Receive("A", "Read", new(link.Id, link.Token, a.Node, [a.Node], Claims: claims), default)).Error == "Invalid", "a claim has to be valid, and of an account that asks");
    Check((await b.Engine.Receive("A", "Read", new(link.Id, link.Token, a.Node, [a.Node], Claims: new() { [a.Node] = new(1, []) }), default)).Error == null, "one that is right is accepted");
}

// B speaks for A.
async Task Forged()
{
    foreach (var lie in new[] { "", "origin", "decision", "decision without event", "another film", "another counter", "neighbor", "claim" })
    {
        using var net = new Network(5, "A", "B", "C");
        var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
        await net.Link(a, b);
        await net.Link(a, c, new(Relay: false));
        // Played before the service was connected.
        a.Play(4, 15);
        a.Connect(linked: false);
        a.Play(2, 40);
        c.Play(5, 12);
        await net.Poll();
        a.Trakt.Clear();
        var (real, earlier) = (a.Account.Local.Values.Single(p => p.Media.Ids["Tmdb"] == "102"), a.Account.Local.Values.Single(p => p.Media.Ids["Tmdb"] == "104"));
        b.Lies = (action, reply) =>
        {
            if (action != "Read" || reply.Frame is not { } frame || lie == "") return reply;
            if (lie == "claim") return reply with { Claims = new() { [c.Node] = new(0, []), [a.Node] = new(0, []) } };
            var media = new MediaKey("Movie", new() { ["Tmdb"] = "101" }, null, null, null, TimeSpan.FromMinutes(100).Ticks, "");
            var point = ProgressPoint.New(b.Node, 500, media, 0, true, DateTimeOffset.UtcNow, []);
            point = lie switch
            {
                "origin" => ProgressPoint.New(a.Node, 500, media, 0, true, DateTimeOffset.UtcNow, []),
                "neighbor" => ProgressPoint.New(c.Node, 500, media, 0, true, DateTimeOffset.UtcNow, []),
                "decision" => point with { DecisionOrigin = a.Node, Chosen = new(Guid.NewGuid(), a.Node, 7, DateTimeOffset.UtcNow) },
                "decision without event" => point with { DecisionOrigin = a.Node },
                "another counter" => ProgressPoint.New(b.Node, 500, earlier.Media, earlier.Position, false, DateTimeOffset.UtcNow, [earlier]) with { DecisionOrigin = a.Node, Chosen = new(earlier.Id, a.Node, 700, DateTimeOffset.UtcNow) },
                _ => point with { DecisionOrigin = a.Node, Chosen = new(real.Id, a.Node, real.Sequence, real.At) }
            };
            return reply with { Digest = null, Frame = frame with { Nodes = [.. frame.Nodes.Union([point.Origin])], Points = [.. frame.Points, point],
                Revisions = new(frame.Revisions!) { [point.Origin] = 1000 } } };
        };
        await net.Poll(3);
        Check(a.Trakt.Count == 0, $"it does not reach the services of A ({lie}): {string.Join(" ", a.Trakt)}");
        // B can still say what it has seen. It is an event of B, so this link takes it and the other one does not relay it.
        Shows(net, 1, lie is "" or "origin" or "neighbor" or "another counter" or "claim" ? "A=0 B=0 C=0" : "A=seen B=0 C=0", $"nor C as something of A ({lie})");
        Check(a.Account.Offline.Length == (lie is "origin" or "neighbor" ? 1 : 0), $"the profile names the server that sends it ({lie}): {string.Join(", ", a.Account.Offline)}");
        Check(a.Account.Offline.All(s => s.StartsWith("B (")) && c.Account.Offline.Length == 0, "and only that one");
        Shows(net, 5, "A=12 B=12 C=12", "what C plays is there");
        Check(a.Account.Applied.Values.Any(p => p.Origin == c.Node && p.Media.Ids["Tmdb"] == "105"), "and is still of C, whatever B says about it");
        a.Play(3, 25);
        await net.Poll();
        Shows(net, 3, "A=25 B=25 C=25", "the rest goes on");
        Check(a.Trakt.Count == 1, "and what is played on A does reach its Trakt");
    }

    // The user of B chooses what was really played on A.
    using (var net = new Network(2, "A", "B"))
    {
        var (a, b) = (net.Sites["A"], net.Sites["B"]);
        // B does not relay, but what A did is not something else for A.
        await net.Link(a, b, theirs: new(Relay: false));
        a.Connect(linked: false);
        a.Play(1, 60);
        b.Play(1, 30);
        await net.Poll();
        Shows(net, 1, "A=60? B=30?", "independent changes");
        Check(a.Trakt.Count == 0, "nothing is sent while it is a question");
        await b.Choose(1, p => p.Origin == a.Node);
        await net.Poll(3);
        Shows(net, 1, "A=60 B=60", "the choice reaches its origin");
        Check(a.Trakt.Count == 1, "and its services receive it once: " + string.Join(" ", a.Trakt));
    }
}

// What B sends is not valid. The others must not notice.
async Task Broken()
{
    foreach (var fault in new[] { "counter of C", "counter of A", "claims", "far future", "nodes", "no revisions", "null", "names", "seen", "copies" })
    {
        using var net = new Network(3, "A", "B", "C");
        var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
        await net.Link(a, b);
        await net.Link(a, c);
        b.Play(2, 20);
        await net.Poll();
        ProgressPoint Bad(int film) => ProgressPoint.New(b.Node, 500, new("Movie", new() { ["Tmdb"] = (100 + film).ToString() }, null, null, null,
            TimeSpan.FromMinutes(100).Ticks, ""), 0, true, DateTimeOffset.UtcNow, []);
        b.Lies = (action, reply) =>
        {
            if (action != "Read" || reply.Frame is not { } frame) return reply;
            frame = frame with { Revisions = new(frame.Revisions!) { [b.Node] = 1000 } };
            var points = fault switch
            {
                "counter of C" => [Bad(1) with { Clock = new() { [b.Node] = 500, [c.Node] = ProgressPoint.MaxRevision } }],
                "counter of A" => [Bad(1) with { Clock = new() { [b.Node] = 500, [a.Node] = ProgressPoint.MaxRevision } }],
                "far future" => [Bad(1) with { At = DateTimeOffset.UtcNow.AddHours(1) }],
                "null" => [null!, Bad(1) with { Media = null! }, Bad(1) with { Clock = null! }],
                "copies" => Enumerable.Range(0, 5000).Select(_ => Bad(1) with { Id = Guid.NewGuid() }).ToArray(),
                _ => Array.Empty<ProgressPoint>()
            };
            return reply with
            {
                Digest = null, Claims = fault == "claims" ? new() { [b.Node] = null! } : reply.Claims, Seen = fault == "seen" ? [b.Node, c.Node] : reply.Seen,
                Frame = frame with
                {
                    Points = [.. frame.Points, .. points],
                    Nodes = fault == "nodes" ? [.. frame.Nodes, .. Enumerable.Range(0, 255).Select(_ => Guid.NewGuid())] : frame.Nodes,
                    Revisions = fault == "no revisions" ? null : frame.Revisions,
                    Offline = fault == "names" ? [new string('x', 100_000)] : frame.Offline
                }
            };
        };
        a.Play(3, 45);
        a.Asked.Clear();
        await net.Poll(3);
        Shows(net, 3, "A=45 B=45 C=45", $"the others go on ({fault})");
        Check(a.Asked.Contains("C/Read"), $"C is asked ({fault})");
        Check(a.Account.Offline.All(s => s.StartsWith("B")) && a.Account.Offline.Length == (fault is "seen" or "claims" ? 0 : 1), $"A names B ({fault}): {string.Join(", ", a.Account.Offline)}");
        Check(c.Account.Offline.All(s => s.StartsWith("B")), $"C does not blame A ({fault}): {string.Join(", ", c.Account.Offline)}");
        if (fault != "copies") Shows(net, 1, "A=0 B=0 C=0", $"what is not valid is not applied ({fault})");
        if (fault is not ("nodes" or "no revisions" or "names")) Shows(net, 2, "A=20 B=20 C=20", $"and the rest of B is ({fault})");
        b.Lies = null;
        await net.Poll(2);
        Check(a.Account.Offline.Length == 0 && c.Account.Offline.Length == 0, $"it is over when B is right again ({fault})");
        c.Play(1, 33);
        await net.Poll(3);
        Shows(net, 1, fault == "copies" ? net.Row(1) : "A=33 B=33 C=33", $"and nothing stays blocked ({fault})");
    }
}

// A first merge with many titles, while somebody plays on that server.
async Task Long()
{
    const int films = 280;
    using var net = new Network(films, "A", "B");
    var (a, b) = (net.Sites["A"], net.Sites["B"]);
    for (var film = 2; film <= films; film++) a.Play(film, -1);
    var (written, seen) = (0, 0);
    Task? playing = null;
    b.Writing = () =>
    {
        written++;
        Thread.Sleep(3);
        // The notice of the player has to wait for the titles that are being written now, but not for all of them.
        playing ??= Task.Run(() => { b.Play(1, 25); seen = written; });
    };
    await net.Link(a, b);
    await net.Poll();
    await playing!;
    // On a busy computer the merge can start another part before the player gets its turn.
    Check(seen is > 0 and <= 4 * SyncLibrary.WritesAtOnce, $"a player does not wait for the whole merge: {seen}");
    Check(written == films - 1, $"each title is written once: {written}");
    Check(b.Account.Applied.Count == films - 1 && b.Account.Conflicts.Count == 0 && b.Account.Pending.Length == 0, "nothing is left out");
    await net.Poll();
    Shows(net, 1, "A=25 B=25", "what was played meanwhile is shared");
    Shows(net, films, "A=seen B=seen", "as the last title is");

    // Stopping Jellyfin in the middle keeps what was written, and the rest comes later.
    const int all = 4 * SyncLibrary.WritesAtOnce;
    using var again = new Network(all, "A", "B");
    (a, b) = (again.Sites["A"], again.Sites["B"]);
    await again.Link(a, b);
    for (var film = 1; film <= all; film++) a.Play(film, 30);
    foreach (var (at, parts) in new[] { (30, 1), (130, 3) })
    {
        using var stop = new CancellationTokenSource();
        written = b.Account.Applied.Count;
        b.Writing = () => { if (++written == at) stop.Cancel(); };
        var stopped = false;
        try { await b.Engine.Refresh(b.User, stop.Token, manual: true); } catch (OperationCanceledException) { stopped = true; }
        Check(stopped && written == parts * SyncLibrary.WritesAtOnce, $"it stops between two parts: {written}");
        b.Start();
        Check(b.Account.Applied.Count == written, "what was written is known");
    }
    await b.Poll();
    Check(written == all && b.Account.Applied.Count == all && b.Account.Pending.Length == 0
        && Enumerable.Range(1, all).All(film => again.Row(film) == "A=30 B=30"), $"and it goes on after starting again: {written}");

    // All the parts in one go, also when the last one is full.
    for (var film = 1; film <= all; film++) a.Play(film, 60);
    written = 0;
    b.Writing = () => written++;
    await b.Poll();
    Check(written == all && b.Account.Pending.Length == 0 && Enumerable.Range(1, all).All(film => b.Show(film) == "B=60"), $"no part is left out or repeated: {written}");

    // Disconnecting in the middle stops the rest.
    for (var film = 1; film <= all; film++) a.Play(film, 80);
    written = 0;
    Task? leaving = null;
    b.Writing = () =>
    {
        written++;
        Thread.Sleep(3);
        leaving ??= Task.Run(() => b.Engine.Disconnect(b.User.Id, b.Account.Links.Single().Id, default));
    };
    var changed = false;
    try { await b.Poll(); } catch (InvalidOperationException) { changed = true; }
    await leaving!;
    Check(changed && written < all && b.Account.Links.Count == 0, $"what was not written yet when the link was removed stays as it was: {written}");
}

// Titles that are deleted as soon as they have been seen.
async Task Watched()
{
    using var net = new Network(4, "A", "B", "C");
    var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
    await net.Link(a, b);
    await net.Link(a, c, new(Exclude: [Guid.NewGuid()]));
    a.Play(1, 40);
    await net.Poll();
    a.Connect(linked: false);
    a.Play(1, -1);
    a.Play(2, 30);
    a.Play(3, -1);
    a.Delete(1);
    a.Delete(2, hide: true);
    a.Delete(3);
    await net.Poll();
    Check(b.Show(1) == "B=seen" && b.Show(3) == "B=seen", $"what was seen before deleting it is shared: {b.Show(1)} {b.Show(3)}");
    Check(a.Trakt.Count(t => t.Contains("/sync/history")) == 2, $"also with the services: {string.Join(" ", a.Trakt)}");
    Check(b.Show(2) == "B=0", "a title that is only hidden is not");
    Check(c.Show(1) == "C=seen" && c.Show(3) == "C=seen", $"another library that is excluded has nothing to do with it: {c.Show(1)} {c.Show(3)}");
    b.Mark(1, false);
    b.Mark(3, false);
    b.Play(3, 20);
    await net.Poll();
    Check(b.Show(1) == "B=0" && b.Show(3) == "B=20", $"and it does not bring back a mark that the other has removed: {b.Show(1)} {b.Show(3)}");
    Check(a.Account.Conflicts.Count == 0 && b.Account.Conflicts.Count == 0, "and nobody has to choose");
    a.Play(4, 40);
    a.Store.Import(a.User.Id, () => true, x => x.Import(a.Films[3].Id, -1));
    a.Delete(4);
    await net.Poll();
    Check(b.Show(4) == "B=0", "nor is it shared when an import changed the title afterwards");

    // Its file was replaced by another one, which was played before anyone knew that they are the same title.
    using var other = new Network(4, "A", "B", "C");
    (a, b, c) = (other.Sites["A"], other.Sites["B"], other.Sites["C"]);
    await other.Link(a, b);
    b.Play(3, 10);
    await other.Poll();
    a.Play(3, 40);
    a.Delete(3);
    a.Films[3].ProviderIds["Tmdb"] = a.Films[2].ProviderIds["Tmdb"];
    a.Play(4, -1);
    await other.Link(a, c, new(Relay: false));
    await other.Poll();
    Check(c.Show(3) == "C=seen", $"only the last event of the title counts: {c.Show(3)}");
}

// Users deleted while the plugin was not loaded leave nothing.
async Task Deleted()
{
    using var net = new Network(2, "A", "B");
    var (a, b) = (net.Sites["A"], net.Sites["B"]);
    await net.Link(a, b);
    var folder = Path.Combine(net.Folder, "A");
    var (gone, stays, damaged) = (a.User.Id, Guid.NewGuid(), Guid.NewGuid());
    var keys = new AccessStore(Path.Combine(folder, "keys.json"));
    var imports = new ImportStore(Path.Combine(folder, "imports"));
    using var requests = new SeerrHub(Path.Combine(folder, "requests"), keys, null, null);
    var plays = new PlayStore(Path.Combine(folder, "wrapped"));
    foreach (var owner in new[] { gone, stays })
    {
        Check(keys.TryIssue(owner, "Agent", new Scopes(Library: true), out _), "a key of each user");
        imports.Save(owner, new(Guid.NewGuid(), Guid.Empty, "File", "File", DateTimeOffset.UtcNow, 0, []));
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "requests")).FullName, $"{owner:N}.json"), "[]");
    }
    // One thing of each of these other users is all that is left.
    var (agent, requested) = (Guid.NewGuid(), Guid.NewGuid());
    Check(keys.TryIssue(agent, "Agent", new Scopes(Library: true), out _), "a key of a user with nothing else");
    File.WriteAllText(Path.Combine(folder, "requests", $"{requested:N}.json.damaged"), "?");
    File.WriteAllText(Path.Combine(folder, "sync", $"{damaged:N}.json"), "?");
    a.Start();
    string[] Left(Guid owner) => [.. Directory.GetFileSystemEntries(folder, $"{owner:N}*", SearchOption.AllDirectories).Select(Path.GetFileName)!,
        .. keys.List(owner).Select(k => k.Name)];
    // This one only has lines in the import file of the Wrapped.
    var listed = Guid.NewGuid();
    Directory.CreateDirectory(Path.Combine(folder, "wrapped"));
    void List() => File.WriteAllText(plays.ImportFile, $"{{\"User\":\"{listed:N}\",\"Start\":\"2025-01-01T00:00:00Z\"}}\n");
    List();
    var clock = new Later();
    var links = new PlayLinks(Path.Combine(folder, "wrapped", "links"), clock);
    var videos = new PlayVideos(Path.Combine(folder, "wrapped", "videos"));
    var films = new PlayFilms(videos, new PlayChannels(videos, Double.Of<IUserManager>(), Double.Of<MediaBrowser.Controller.Channels.IChannelManager>(),
        Double.Of<ILibraryManager>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<PlayChannels>.Instance), plays, links,
        Double.Of<MediaBrowser.Controller.MediaEncoding.IMediaEncoder>(),
        Double.Of<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<PlayFilms>.Instance);
    async Task Sweep(params Guid[] users) => await new DeletedUsers(Double.Of<IUserManager>(("GetUsersIds", _ => users)), a.Engine, keys, imports,
        requests, plays, new PlayTracker(plays, TimeProvider.System), links, videos, films, new Absences(Path.Combine(folder, "missing.json"), clock)).Sweep();
    bool Whole() => Left(gone).Length == 4 && new[] { damaged, agent, requested }.All(u => Left(u).Length == 1) && plays.Owners().Contains(listed);
    clock.Days = -40;
    await Sweep();
    clock.Days = 0;
    await Sweep();
    Check(Whole(), "nothing is deleted when the users cannot be read");
    // Jellyfin started with a new database, which has another user.
    await Sweep(Guid.NewGuid());
    clock.Days = 29;
    await Sweep(Guid.NewGuid());
    Check(Whole() && Left(stays).Length == 3, "nor when Jellyfin starts with another database");
    await Sweep(stays, gone, damaged, agent, requested, listed);
    Check(!File.Exists(Path.Combine(folder, "missing.json")), "with the right one nobody is missing");
    // The clock of the server was years ahead for a while.
    clock.Days = 5000;
    await Sweep(stays);
    clock.Days = 40;
    await Sweep(stays);
    clock.Days = 69;
    await Sweep(stays);
    Check(Whole(), "the time starts again when they go missing again");
    foreach (var owner in new[] { gone, stays })
    {
        links.Create(owner, null, "Nombre", 2025, [(new PlayLinkPage("intro", ""), [1])]);
        var video = new PlayVideo(2025, Guid.NewGuid().ToString("N"), 5, "", DateTime.UtcNow);
        var place = videos.Open(owner, video.Secret);
        foreach (var name in new[] { "film.mp4", "0.jpg" }) File.WriteAllText(Path.Combine(place, name), "x");
        videos.Add(owner, video, Path.Combine(place, "film.mp4"), Path.Combine(place, "0.jpg"));
        videos.Close(place);
    }
    clock.Days = 70;
    await Sweep(stays);
    Check(links.Owners() is [var sharer] && sharer == stays, "the links of a deleted user go too");
    Check(videos.Owners() is [var watcher] && watcher == stays && videos.List(stays).Length == 1, "and the videos");
    Check(new[] { gone, damaged, agent, requested }.All(u => Left(u).Length == 0) && plays.Owners().Length == 0 && Left(stays).Length == 4,
        "only what belonged to deleted users goes, a month later");
    Check(b.Account.Links.Count == 0, "and the other server knows that the link ended");
    clock.Days = 100;
    await Sweep(stays);
    Check(Directory.GetDirectories(Path.Combine(folder, "wrapped", "links")).Length == 0, "the links that have ended leave the disk");
}

// The names of the other servers of A.
async Task Hidden()
{
    foreach (var rules in new[] { new LinkRules(), new(Relay: false), new(Send: 0) })
    {
        using var net = new Network(2, "A", "B", "C");
        var (a, b, c) = (net.Sites["A"], net.Sites["B"], net.Sites["C"]);
        await net.Link(a, b);
        await net.Link(a, c, rules);
        b.Online = false;
        await net.Poll();
        Check(a.Account.Offline.SequenceEqual(["B"]), "A says which server is off");
        Check(c.Account.Offline.SequenceEqual(rules is { Relay: true, Send: not 0 } ? ["B"] : []), "C only knows it if A relays what B shares");
    }
}

// The timer asks the other servers for their counters first, and only reads the library and the history again when
// something may have changed.
async Task Idle()
{
    using var net = new Network(3, "A", "B");
    var (a, b) = (net.Sites["A"], net.Sites["B"]);
    await net.Link(a, b);
    // A complete poll that changes the account is followed by another one.
    async Task Settle()
    {
        for (var i = 0; i < 3; i++)
        {
            await a.Tick();
            await b.Tick();
        }
    }
    Check(await a.Tick() && await b.Tick(), "the first poll of an account is complete");
    await Settle();
    var (asked, at) = (a.Asked.Count, a.Account.LastSync);
    Check(!await a.Tick() && !await b.Tick() && a.Asked.Count == asked + 1, "with nothing new, a poll only asks the other server once");
    Check(a.Account.LastSync > at, "and the profile still says when it was");

    b.Play(1, 30);
    Check(await a.Tick(), "what is played on the other server is noticed by the next poll");
    Shows(net, 1, "A=30 B=30", "and it arrives with it");
    Check(await a.Tick() && !await a.Tick(), "the poll after one that changed the account is complete too, and then they rest again");
    a.Play(2, 10);
    Check(await a.Tick() && await b.Tick(), "what is played here asks for a complete poll, here and there");
    Shows(net, 2, "A=10 B=10", "played here");
    await Settle();

    // A film that B does not have yet.
    b.Gone.Add(b.Films[2].Id);
    a.Play(3, 20);
    await Settle();
    Shows(net, 3, "A=20 B=0", "a title that is not there waits");
    Check(!await b.Tick() && b.Account.Pending.Length == 1, "and the polls rest meanwhile");
    b.Gone.Remove(b.Films[2].Id);
    b.Engine.Catalog.Changed(null, null);
    Check(await b.Tick(), "a change in the library is looked at by the next poll");
    Shows(net, 3, "A=20 B=20", "which brings what was waiting for the title");
    await Settle();

    b.Online = false;
    Check(await a.Tick() && a.Account.Offline.SequenceEqual(["B"]), "a server that stops answering is noticed by the next poll");
    await a.Tick();
    Check(!await a.Tick(), "while it is off there is nothing new to read");
    b.Online = true;
    Check(await a.Tick() && a.Account.Offline.Length == 0, "and so is its return");
    await Settle();

    // Jellyfin stops after the other server has said that there is something new, while it gives its history.
    b.Play(1, 50);
    using var stop = new CancellationTokenSource();
    b.Lies = (_, reply) =>
    {
        if (reply.Frame is { Points.Length: > 0 }) stop.Cancel();
        return reply;
    };
    var cancelled = false;
    try { await a.Engine.Poll(a.User, stop.Token); }
    catch (OperationCanceledException) { cancelled = true; }
    b.Lies = null;
    Shows(net, 1, "A=30 B=50", "a poll that was cancelled");
    Check(cancelled && await a.Tick(), "is not taken for done");
    Shows(net, 1, "A=50 B=50", "and the next one brings what it left");
    await Settle();
    // Or the title cannot be written.
    b.Play(1, 60);
    a.Writing = () => throw new InvalidOperationException("Full");
    var failed = false;
    try { await a.Tick(); }
    catch (InvalidOperationException) { failed = true; }
    a.Writing = null;
    Shows(net, 1, "A=50 B=60", "a poll that failed");
    Check(failed && await a.Tick(), "is not taken for done either");
    Shows(net, 1, "A=60 B=60", "and the next one tries again");
    await Settle();

    // The question itself fails, because the rules of the account change while B answers it.
    b.Play(1, 65);
    var once = true;
    b.Lies = (_, reply) =>
    {
        if (once) a.Store.Update(a.User.Id, account => ++account.PolicyRevision);
        once = false;
        return reply;
    };
    Check(await a.Tick(), "a question that fails is followed by the complete poll, as before");
    b.Lies = null;
    Shows(net, 1, "A=65 B=65", "which brings what there was");
    await Settle();

    // B says that it has something new, and then its history does not arrive.
    b.Lies = (_, reply) => reply.Frame is { Points.Length: > 0 } ? new(Error: "TooLarge") : reply;
    b.Play(2, 40);
    Check(await a.Tick() && await a.Tick() && await a.Tick(), "a poll that a server did not answer in full is repeated");
    Shows(net, 2, "A=10 B=40", "without its history");
    b.Lies = null;
    Check(await a.Tick(), "until it answers");
    Shows(net, 2, "A=40 B=40", "and what it had arrives");
    await Settle();
    Check(!await a.Tick(), "and the polls rest again");

    // What a player says on the way waits longer to be saved, so more of it can be lost when the server stops badly.
    a.Backup();
    a.Play(1, 70);
    Check(await b.Tick(), "B reads it before it is saved");
    a.Restore();
    Check(await a.Tick(), "the first poll after a start is complete");
    await Settle();
    Shows(net, 1, "A=70 B=70", "and what was not saved comes back");
    Check(a.Account.Untold.Count == 0 && !await a.Tick() && !await b.Tick(), "once the other server has been told, the polls rest again");

    // A starts again with everything saved. Until it asks, B cannot know whether its counters still stand for the same events.
    a.Again(false);
    Check(await b.Tick(), "a server that has started again is asked in full");
    await Settle();
    Check(a.Account.Untold.Count == 0 && !await a.Tick() && !await b.Tick(), "until it has been told what the other one knew");

    // It starts while the other server is off, which has to be told when it returns.
    b.Online = false;
    a.Again(false);
    await Settle();
    Check(a.Account.Untold.Count == 1 && await a.Tick(), "a server that has not been told what this one knew is asked in full every time");
    b.Online = true;
    await Settle();
    Check(a.Account.Untold.Count == 0 && !await a.Tick(), "until it answers");

    a.Connect(linked: false);
    Check(await a.Tick(), "a service that has just been connected is looked at by the next poll");
    await Settle();
    var sent = a.Trakt.Count;
    Check(!await a.Tick() && a.Trakt.Count == sent, "and nothing is asked of it while there is nothing to send");
    a.Play(2, -1);
    Check(await a.Tick() && a.Trakt.Count > sent, "what is played then goes to it with the next poll");
    var link = a.Account.Links.Single().Id;
    await a.Engine.Disconnect(a.User.Id, link, default);
    Check(b.Account.Links.Count == 0 && await a.Tick(), "a link that is withdrawn is noticed by the next poll");

    // C is behind B. What it plays reaches A through the counters that B passes on.
    using var far = new Network(2, "A", "B", "C");
    var (x, y, z) = (far.Sites["A"], far.Sites["B"], far.Sites["C"]);
    await far.Link(x, y);
    await far.Link(y, z);
    for (var i = 0; i < 3; i++)
        foreach (var site in far.Sites.Values) await site.Tick();
    Check(!await x.Tick() && !await y.Tick() && !await z.Tick(), "three servers in a row rest too");
    z.Play(1, 20);
    Check(await x.Tick(), "what is played two servers away is noticed by the next poll");
    Shows(far, 1, "A=20 B=0 C=20", "and comes through the one in between");
    Check(await y.Tick() && await z.Tick(), "also by the others");
    Shows(far, 1, "A=20 B=20 C=20", "played far away");
    z.Online = false;
    Check(await x.Tick() && x.Account.Offline.Length > 0, "and a server that stops answering behind another one");
}
