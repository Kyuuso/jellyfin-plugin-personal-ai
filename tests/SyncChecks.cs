using System.Text.Json;
using Jellyfin.Plugin.PersonalAI;
using Jellyfin.Plugin.PersonalAI.Sync;

internal static class SyncChecks
{
    private sealed class TestClock : TimeProvider
    {
        internal long Now { get; set; }
        public override long GetTimestamp() => Now;
        internal long Rate { get; init; } = 1;
        public override long TimestampFrequency => Rate;
    }

    // C is retired and A keeps another connection. A new server must still receive what C had sent.
    internal static void Retired(Action<bool,string> check)
    {
        var (retired, present, plain) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        MediaKey Film(int n) => new("Movie", new() { ["Tmdb"] = n.ToString() }, null, null, null, 60000000000, "");
        ProgressPoint From(Guid node, int n, bool played = true) =>
            ProgressPoint.New(node, n, Film(n), played ? 0 : 5000000000, played, DateTimeOffset.UtcNow.AddDays(-n), []);
        var ids = Enumerable.Range(0, 9).Select(_ => Guid.NewGuid()).ToArray();
        var a = new SyncAccount { Revision = 40, Jellyfin = [new() { Node = plain, Delivered = new() { [ids[8]] = Guid.NewGuid() } }] };
        var seen = From(retired, 1);
        a.Applied[ids[0]] = seen;
        a.Applied[ids[1]] = From(present, 2);
        a.Applied[ids[2]] = From(plain, 3);
        a.Applied[ids[3]] = From(retired, 4) with { MayForward = false };
        a.Applied[ids[4]] = From(retired, 5) with { Played = false, ClearedCategory = 1 };
        a.Applied[ids[5]] = From(retired, 6);
        a.Imported[ids[5]] = 0;
        a.Applied[ids[6]] = From(retired, 7);
        a.Conflicts.Add(new(ids[6], "", [a.Applied[ids[6]], From(present, 7, false)]));
        a.Applied[ids[7]] = From(retired, 8, false);
        a.Restart(ids[7]);
        a.Jellyfin[0].Delivered[ids[0]] = seen.Id;
        check(a.Adopt([present]) && a.Local.Keys.ToHashSet().SetEquals([ids[0], ids[7]]) && a.Applied.Count == 6,
            "only what a retired origin allowed to forward, and nobody disputes, becomes own history");
        var own = a.Local[ids[0]];
        check(own.Valid() && own.Origin == a.Node && own is { Historical: true, Played: true } && own.At == seen.At && own.Dominates(seen)
            && a.Revision == 42, "it follows the event it replaces, with its date");
        var on = ProgressPoint.New(retired, 9, Film(1), 7000000000, false, DateTimeOffset.UtcNow, [seen]);
        var other = new SyncAccount { Applied = new() { [ids[0]] = seen } };
        check(other.Adopt([]) && ProgressPoint.Heads([own, other.Local[ids[0]]]).Length == 2 && ProgressPoint.Heads([own, seen]).Single().Id == own.Id,
            "two copies of the same event do not cancel each other");
        check(ProgressPoint.Heads([own, other.Local[ids[0]], on]).Single().Id == on.Id, "its origin can come back further on");
        var here = ProgressPoint.New(a.Node, own.Sequence + 1, Film(1), 8000000000, false, DateTimeOffset.UtcNow, [own]);
        check(ProgressPoint.Heads([here, on]).Length == 2 && ProgressPoint.Heads([here, own]).Single().Id == here.Id,
            "playback after the copy is independent of what its origin does later");
        check(a.IsRestarted(ids[7]) && a.Jellyfin[0].Delivered[ids[0]] == own.Id, "a restarted title and a delivered mark are still recognized");
        var service = new ProviderAccount { Provider = 1, Mask = 15, IncludeLinked = true, Starts = new() { [a.Node] = 0 } };
        check(!service.Allowed(a.Node, own), "it is not a new view for the services");
        check(!a.Adopt([present]), "a second time changes nothing");
        var link = new SyncLink(Guid.NewGuid(), "B", "", Guid.NewGuid(), DateTimeOffset.UtcNow, [own.Id], [a.Node], new() { [a.Node] = a.Revision });
        var old = link with { Reviewed = [] };
        var frame = new SyncFrame([a.Node], [own], []);
        check(frame.Filter(link).Points.Length == 1 && frame.Filter(old).Points.Length == 0, "only the new link shares it");
    }

    // Two servers can hold the same playback as events that do not know each other: they used the same plain Jellyfin before
    // they were linked, or one of them was linked again. Going on from it is not a second opinion.
    // What an account says after each start of its server, and what the others do with it.
    internal static void Restored(Action<bool,string> check)
    {
        MediaKey Film(int n) => new("Movie", new() { ["Tmdb"] = n.ToString() }, null, null, null, 60000000000, "");
        SyncLink To(Guid other) => new(Guid.NewGuid(), "P", "", other, DateTimeOffset.UnixEpoch, []);
        var (b, c) = (To(Guid.NewGuid()), To(Guid.NewGuid()));
        var account = new SyncAccount { Links = [b, c] };
        var item = Enumerable.Range(0, 9).Select(n => new Guid(n, 1, 1, new byte[8])).ToArray();
        ProgressPoint Play(int n, long seconds = 100)
        {
            account.Track(item[n], Film(n), new(false, seconds * TimeSpan.TicksPerSecond, null), false);
            return account.Local[item[n]];
        }
        bool Knows(SyncLink link, ProgressPoint p) => account.Claim(link.Id)!.Knows(p);
        void Told(params SyncLink[] links) { foreach (var link in links) account.Untold.Remove(link.Id); }

        account.Begin(11);
        var first = Play(1);
        Told(b, c);
        check(first.Run == 11 && account.Claim(b.Id) == null, "each link is told once");
        account.Choose(new(item[1], "", [first, first with { Id = Guid.NewGuid(), Origin = b.Other }]), first);
        check(account.Local[item[1]].Run == 11, "a choice is marked too");
        first = account.Local[item[1]];
        account.Begin(12);
        check(account.Runs.Keys.SequenceEqual([12]) && Knows(b, first), "after a normal start there is nothing else to remember");
        // Only B answers during this run. The next one starts from the last thing that was saved.
        Told(b);
        var second = Play(2);
        var saved = System.Text.Json.JsonSerializer.Serialize(account);
        var lost = Play(3);
        account = System.Text.Json.JsonSerializer.Deserialize<SyncAccount>(saved)!;
        account.Begin(13);
        var third = Play(4);
        check(third.Sequence == lost.Sequence && third.Run == 13, "the same counter can be two events");
        foreach (var link in new[] { b, c })
            check(Knows(link, first) && Knows(link, second) && !Knows(link, lost) && Knows(link, third), "what was lost is told from what was played later");
        check(!Knows(b, third with { Run = 0 }) && !Knows(b, third with { Run = 12 }) && Knows(b, first with { Run = 7 }), "by its counter, and its run after that");
        // C has been off since the second start, and that is still what it is told.
        Told(b);
        var late = Play(5);
        account.Told.Add(b.Other);
        account.Begin(14);
        check(account.Told.Count == 0, "what was compared before a start says nothing about the next one");
        check(account.Untold[c.Id] < account.Untold[b.Id] && !Knows(c, lost) && Knows(c, late), "a link that was off is told about all the starts");
        for (var run = 100; run < 300; run++) account.Begin(run);
        check(SyncClaim.Valid(new() { [account.Node] = account.Claim(c.Id)! }) && Knows(c, late), "after many of them it is still a message that the other side accepts");
        // What B said when it was linked, about itself, about C and about somebody behind it.
        var behind = Guid.NewGuid();
        var floors = new SyncAccount { Links = [b with { Floors = new() { [b.Other] = 5, [c.Other] = 700, [behind] = 9 } }, c with { Floors = new() { [c.Other] = 7 } }] };
        check(floors.Highest(b.Other) == 5 && floors.Highest(c.Other) == 7 && floors.Highest(behind) == 9, "only a direct neighbor says which counter it has");
        var claim = new SyncClaim(3, new() { [1] = 2 });
        check(SyncClaim.Valid(null) && SyncClaim.Valid(new() { [item[1]] = claim }) && !SyncClaim.Valid(new() { [item[1]] = claim with { Known = -1 } })
            && !SyncClaim.Valid(new() { [item[1]] = null! }) && !SyncClaim.Valid(new() { [item[1]] = claim with { Runs = null! } })
            && !SyncClaim.Valid(new() { [item[1]] = claim with { Runs = Enumerable.Range(0, 65).ToDictionary(n => n, _ => 1L) } })
            && !SyncClaim.Valid(item.ToDictionary(n => n, _ => claim)), "one that is too long, or makes no sense, is refused");

        // B holds two events of this account, and one of them covers a copy.
        var copy = ProgressPoint.New(Guid.NewGuid(), 5, Film(3), lost.Position, false, DateTimeOffset.UtcNow, []);
        var other = new SyncAccount { Applied = new() { [item[2]] = second, [item[3]] = lost }, Covered = new() { [item[3]] = [copy] } };
        other.Begin(50);
        Dictionary<Guid, SyncClaim> Claims() => new() { [account.Node] = new(second.Sequence, new() { [13] = long.MaxValue }) };
        check(!other.Lost(new Dictionary<Guid, SyncClaim>()) && other.Lost(Claims()) && other.Reclaim(Claims()) && !other.Lost(Claims()) && !other.Reclaim(Claims()), "what the origin lost is taken over once");
        var kept = other.Local.Single().Value;
        check(other.Applied.Keys.SequenceEqual([item[2]]) && kept.Dominates(lost) && kept.Dominates(copy) && kept.Value == lost.Value && kept.Run == 50
            && kept.Delivery.Id == lost.Id && kept.PlayedAt == lost.PlayedAt, "as the same playback, with its date and its receipts");
        check(other.Adopt([]) && other.Local.Values.All(p => p.Run == 50), "what it inherits is marked with its own run too");

        // The origin played film 4 before it was told. The clock of an event that it lost looks later.
        var asked = new SyncClaim(second.Sequence, []);
        ProgressPoint Back(long seconds, long counter, double hours = -1) => ProgressPoint.New(other.Node, 9, Film(4), seconds * TimeSpan.TicksPerSecond, false,
            DateTimeOffset.UtcNow.AddHours(hours), []) with { Clock = new() { [other.Node] = 9, [account.Node] = counter } };
        var ahead = Back(300, third.Sequence + 4);
        var mine = account.Local[item[4]];
        ProgressPoint Chosen(double hours) => ahead with { At = DateTimeOffset.UtcNow.AddHours(hours), Chosen = new(Guid.NewGuid(), other.Node, 3, DateTimeOffset.UtcNow.AddHours(-2)) };
        check(!account.Fork([Back(300, third.Sequence - 1)], asked) && !account.Fork([Back(100, third.Sequence + 4)], asked)
            && !account.Fork([Back(300, third.Sequence + 4, 1)], asked) && !account.Fork([ahead with { Origin = account.Node }], asked)
            && !account.Fork([Chosen(1)], asked)
            && !account.Fork([ahead], new(third.Sequence + 4, [])) && account.Local[item[4]] == mine,
            "one that does not include it, says the same, is later, was chosen there or knew nothing new changes nothing");
        account.Told.Add(other.Node);
        check(!account.Fork([ahead], asked), "nor does what an account plays after it has answered");
        account.Told.Clear();
        check((account with { Local = new(account.Local) }).Fork([Chosen(-1)], asked), "a choice from before that playback does not know it");
        check(account.Fork([ahead], asked) && !ahead.Dominates(account.Local[item[4]]) && !account.Local[item[4]].Dominates(ahead)
            && account.Local[item[4]] with { Clock = mine.Clock } == mine, "but the two become independent");
        var decided = ProgressPoint.Decide(other.Node, 10, ahead, [ahead, account.Local[item[4]]]) with { Chosen = null };
        check(!account.Fork([ahead, decided], asked) && decided.Dominates(account.Local[item[4]]), "until somebody chooses");
    }

    // What a linked server says, seen by the account that asked.
    internal static void Trusted(Action<bool,string> check)
    {
        MediaKey Film(int n) => new("Movie", new() { ["Tmdb"] = n.ToString() }, null, null, null, 60000000000, "");
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var now = DateTimeOffset.UtcNow;
        ProgressPoint At(Guid node, long sequence, int film, long seconds = 100, params ProgressPoint[] after) =>
            ProgressPoint.New(node, sequence, Film(film), Math.Max(seconds, 0) * TimeSpan.TicksPerSecond, seconds < 0, now, after);
        var mine = At(a, 7, 1);
        var account = new SyncAccount { Node = a, Local = new() { [Guid.NewGuid()] = mine } };
        // This account is linked with B, which answers, and with C. D is behind B.
        var counters = new Dictionary<Guid, long> { [a] = 20, [b] = 30, [c] = 40 };
        SyncFrame From(params ProgressPoint[] points) => new([a, b, c, d], points, [], new() { [a] = 20, [b] = 30, [c] = 40, [d] = 50 },
            new[] { a, c, d }.ToDictionary(n => n, _ => new string('0', 64)), new() { [a] = b, [c] = b, [d] = d });
        (SyncFrame Frame, bool Rejected) Read(params ProgressPoint[] points) => From(points).Trusted(account, b, counters);
        var clean = Read(At(b, 1, 2), At(d, 50, 3));
        check(clean.Frame.Points.Length == 2 && !clean.Rejected && clean.Frame.Nodes.SequenceEqual([b, d]) && clean.Frame.Revisions!.Keys.SequenceEqual([b, d])
            && clean.Frame.Plain!.Keys.SequenceEqual([d]) && clean.Frame.Holders!.Keys.SequenceEqual([d]), "a server speaks for itself and for the ones behind it");
        check((From() with { Plain = new() { [a] = "x" }, Holders = new() { [c] = b } }).Trusted(account, b, counters).Frame is { Plain: null, Holders: null }, "and for nobody else");
        foreach (var bad in new[] { At(a, 1, 2), At(c, 1, 2), At(b, 31, 2), At(Guid.NewGuid(), 1, 2), At(b, 1, 2) with { Media = Film(2) with { Ids = [] } },
            At(b, 1, 2) with { Clock = new() { [b] = 1, [c] = 40 + ProgressPoint.MaxGap + 1 } }, At(b, 1, 2) with { Clock = new() { [b] = 1, [d] = 50 + ProgressPoint.MaxGap + 1 } }, null! })
            check(Read(bad, At(b, 2, 3)) is { Rejected: true, Frame.Points: [var rest] } && rest.Media.SameTitle(Film(3)), "one event that is not valid does not stop the others");
        check(!Read(At(b, 1, 2) with { Clock = new() { [b] = 1, [c] = 45, [a] = 25, [Guid.NewGuid()] = 3 } }).Rejected, "a counter can be a little ahead, or of an account that is gone");
        var old = At(b, 1, 2);
        check(Read(old, At(b, 9, 2, 200, old) with { Clock = new() { [b] = 9, [d] = 50 + ProgressPoint.MaxGap + 1 } }).Frame.Points.Length == 0, "what the rejected one had replaced is not true either");
        // The user of B chose what was played here.
        var chosen = ProgressPoint.Decide(b, 5, mine, [mine, At(b, 3, 1, 30)]);
        check(chosen.DecisionOrigin == a && Read(chosen).Frame.Points.Single() == chosen, "a real choice stays as it is");
        foreach (var lie in new[] { chosen with { Chosen = chosen.Chosen! with { Sequence = 19 } }, chosen with { Position = 5 }, chosen with { Media = Film(2) },
            chosen with { Chosen = chosen.Chosen! with { Id = Guid.NewGuid() } }, chosen with { Position = 0, ClearedCategory = 2 }, chosen with { Chosen = null } })
            check(lie.Valid() && Read(lie) is { Rejected: false, Frame.Points: [var said] } && said.DecisionOrigin == b && said.Chosen == null && said.PlayedAt == lie.PlayedAt && said.Id == lie.Id,
                "one about something that was not played here is only an opinion of B");
        var cleared = new SyncAccount { Node = a, Local = new() { [Guid.NewGuid()] = mine with { Position = 0, ClearedCategory = 1 } } };
        var unmark = chosen with { Position = 0, ClearedCategory = 1 };
        check(From(unmark).Trusted(cleared, b, counters).Frame.Points.Single() == unmark
            && From(unmark with { ClearedCategory = 2 }).Trusted(cleared, b, counters).Frame.Points.Single().Chosen == null, "the category that was removed counts too");
        // The form of the message.
        var good = From(At(b, 1, 2));
        check(SyncFrame.Shaped(good) && SyncFrame.Valid(good) && !SyncFrame.Shaped(null) && SyncFrame.Valid(null), "a normal answer");
        foreach (var wrong in new[] { good with { Nodes = null! }, good with { Points = null! }, good with { Offline = null! }, good with { Revisions = null },
            good with { Offline = [new string('x', 257)] }, good with { Offline = [null!] }, good with { Offline = Enumerable.Repeat("x", 257).ToArray() },
            good with { Nodes = [b] }, good with { Revisions = new() { [b] = -1 } }, good with { Revisions = new() { [b] = ProgressPoint.MaxRevision + 1 } },
            good with { Nodes = [Guid.Empty], Revisions = new() { [Guid.Empty] = 1 } }, good with { Plain = new() { [d] = "x" } },
            good with { Nodes = Enumerable.Range(0, 257).Select(_ => Guid.NewGuid()).ToArray(), Revisions = [] } })
            check(!SyncFrame.Shaped(wrong), "a message without the right form is refused");
        check(SyncFrame.Shaped(good) && !SyncFrame.Shaped(good, 3) && SyncFrame.Shaped(new([a], [], [])), "with the limit of nodes of each case");
    }

    internal static void Copies(Action<bool,string> check)
    {
        MediaKey Film(int n) => new("Movie", new() { ["Tmdb"] = n.ToString() }, null, null, null, 60000000000, "");
        var movie = Film(1);
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var turn = 0;
        ProgressPoint At(Guid node, long seconds, params ProgressPoint[] after) => ProgressPoint.New(node, ++turn, after.Length > 0 ? after[0].Media : movie,
            Math.Max(seconds, 0) * TimeSpan.TicksPerSecond, seconds < 0, DateTimeOffset.UtcNow.AddTicks(turn), after);
        Guid[] Heads(params ProgressPoint[] points) => ProgressPoint.Heads(points).Select(p => p.Id).ToArray();
        bool Only(ProgressPoint p, params ProgressPoint[] points) => Heads(points).SequenceEqual([p.Id]);
        ProgressPoint Cleared(ProgressPoint p) => At(p.Origin, 0, p) with { ClearedCategory = p.Category };

        var (here, there) = (At(a, 43), At(c, 43));
        var (more, back, end) = (At(a, 52, here), At(a, 10, here), At(a, -1, here));
        check(Heads(here, there).Length == 2 && !here.Dominates(there), "two copies of one playback do not know each other");
        foreach (var next in new[] { more, back, end, Cleared(here) })
            check(Only(next, here, there, next) && Only(next, there, next, here), "what goes on from one copy replaces both");
        check(Heads(there, more).Length == 2, "without the copy that it goes on from, nothing says so");
        var rival = At(c, 50, there);
        check(Heads(here, there, more, rival).ToHashSet().SetEquals([more.Id, rival.Id]), "playing on from both copies is still a question");
        var (seen, alsoSeen) = (At(a, -1), At(c, -1));
        check(Heads(seen, alsoSeen, Cleared(seen)).Length == 2, "a mark of another server has its own playback behind it");
        var copied = seen with { Id = Guid.NewGuid(), Origin = c, Clock = new() { [c] = 1 } };
        check(Heads(seen, copied, Cleared(seen)).Length == 1 && Heads(seen, copied).Length == 2, "unless it is the same one, with the same date");
        var again = ProgressPoint.Decide(b, ++turn, here, [here, end]);
        check(Only(again, here, there, end, again),
            "choosing the position again goes after the mark that had replaced it");
        // One goes from 43 to 52 and the other from 52 to 43. Neither of them is the later one.
        var (high, low) = (At(c, 52), At(a, 43));
        var (up, down) = (At(a, 52, low), At(c, 43, high));
        var alien = At(b, 30);
        check(Heads(high, low, up, down, alien).ToHashSet().SetEquals([up.Id, down.Id, alien.Id]), "copies that cross do not hide each other");
        var (ten, twenty, thirty) = (At(a, 10), At(b, 20), At(c, 30));
        ProgressPoint[] ring = [At(a, 20, ten), At(b, 30, twenty), At(c, 10, thirty)];
        check(Heads([ten, twenty, thirty, .. ring]).Length == 3, "nor do three of them");

        // B holds the event of C, and A has a copy of it. A never hears of the one of C.
        var item = Guid.NewGuid();
        SyncAccount Holding(ProgressPoint known) => new() { Node = b, Applied = new() { [item] = known } };
        var account = Holding(there);
        var first = account.Weigh(item, movie, [there, here]);
        check(first.Head?.Id == there.Id && first.Covered.Single().Id == here.Id, "a copy of the known event is remembered");
        account.Cover(item, first.Covered);
        var second = account.Weigh(item, movie, [there, more]);
        check(second.Head?.Id == more.Id && second.Covered.Single().Id == there.Id, "the copy is gone when its server goes on, and that is no question");
        check(Holding(there).Weigh(item, movie, [there, more]) is { Head: null, Heads.Length: 2 }, "unless this server never saw it");
        account.Accept(item, more, second.Covered);
        check(account.Covered[item].Single().Id == there.Id, "it is kept with the event that replaced it");
        var fresh = Holding(there);
        fresh.Cover(item, [here]);
        fresh.Accept(item, rival);
        check(fresh.Covered.Count == 0, "and forgotten with an event that has nothing to do with it");
        check(Holding(seen).Weigh(item, movie, [alsoSeen]) is { Head: not null, Covered.Length: 0 }, "a mark never covers another mark");
        check(Holding(seen).Weigh(item, movie, [copied]) is { Head: not null, Covered: [var twin] } && twin.Id == copied.Id, "unless it is a copy of it");
        var replayed = At(a, 20, seen);
        check(Holding(seen).Weigh(item, movie, [copied, replayed]) is { Head: { } newest, Covered: [var older2] } && newest.Id == replayed.Id && older2.Id == copied.Id,
            "or of something that the new event replaces");
        var later2 = Holding(replayed);
        later2.Cover(item, [copied]);
        check(later2.Weigh(item, movie, []).Covered.Single().Id == copied.Id, "and it is still remembered when nobody offers it");
        var (undated, alsoUndated) = (seen with { At = DateTimeOffset.UnixEpoch }, copied with { At = DateTimeOffset.UnixEpoch });
        check(Heads(undated, alsoUndated, Cleared(undated)).Length == 2, "without a date nothing says that it is the same one");
        // Both had 43 minutes, D and A went to 45, and D went on.
        var (d43, a45, d45) = (At(Guid.NewGuid(), 43), At(a, 45, here), At(b, 45));
        check(Holding(At(b, 52, d45)).Weigh(item, movie, [d43, here, there, a45, d45]).Covered.Select(p => p.Id).ToHashSet().SetEquals([d43.Id, there.Id, a45.Id]),
            "every copy that can come back alone is remembered");
        var turned = Holding(here);
        turned.Cover(item, [more]);
        check(turned.Weigh(item, movie, []).Head?.Id == here.Id, "a title always keeps an event");
        // C is late, so it still offers the old one, and another server something even older.
        var older = At(Guid.NewGuid(), 20);
        there = At(c, 43, older);
        account.Cover(item, [there]);
        var third = account.Weigh(item, movie, [there, older, more]);
        check(third.Head?.Id == more.Id && third.Covered.Single().Id == there.Id, "what was replaced does not come back while its server is late");
        var apart = account.Weigh(item, movie, [At(c, 45, there), more]);
        check(apart is { Head: null, Heads.Length: 2 } && apart.Covered.Single().Id == there.Id, "new playback there is a question");
        var on = At(a, 55, more);
        check(account.Weigh(item, movie, [there, on]) is { Head: { } last, Covered: [var still] } && last.Id == on.Id && still.Id == there.Id,
            "the next event of the same playback covers the same");
        check(account.Weigh(item, Film(2), []) is { Heads.Length: 0, Covered.Length: 0 }, "another film in the same place starts afresh");
        check(new SyncAccount().Weigh(item, movie, [here, At(c, 43)]) is { Head: not null, Covered.Length: 1 }, "two copies that arrive together leave one event");
        check(Holding(here).Weigh(item, movie, Enumerable.Range(0, 50).Select(_ => At(Guid.NewGuid(), 43))).Covered.Length == SyncAccount.MaxCovered,
            "the copies that are remembered have a limit");

        // For a service or a plain Jellyfin, what is covered is not there.
        var second2 = At(c, 43) with { Media = Film(2) };
        var frame = new SyncFrame([a, b, c], [there, older, more, second2], []);
        check(account.Settle(frame).Points.Select(p => p.Id).SequenceEqual([more.Id, second2.Id]), "covered events are left out of what is sent");
        check(account.Includes(more, there) && account.Includes(on, older) && !account.Includes(there, more) && !more.Dominates(there)
            && !account.Includes(second2, there), "this account knows what the event includes");
        var equal = Holding(there);
        equal.Cover(item, [here]);
        check(equal.Settle(new([a], [here], [])).Points.Length == 1, "a copy of the known event is as good as the known one");
        var plain = new CompatAccount { Mode = "Merge", Rules = new() };
        var title = new CompatItem(Guid.NewGuid(), movie, there.Position, false, there.At);
        plain.Seen[title.Id] = new(title.Value, there);
        check(CompatHub.SelectWrites(plain, [title], frame, account).Jobs.Single().Item2.Id == more.Id
            && CompatHub.SelectWrites(plain, [title], frame).Jobs.Count == 0, "a plain Jellyfin with the covered event takes the later one");
        account.Providers.Add(new() { Provider = 1, Mask = 15 });
        check(ProviderFlow.Candidates(account, frame with { Points = [there, more] }).Single().Single().Id == more.Id, "a service receives the later one");

        // What this server adds knows everything that it covers.
        SyncAccount Copy() => JsonSerializer.Deserialize<SyncAccount>(JsonSerializer.Serialize(account))!;
        var played = Copy();
        check(played.Covered[item].Single().Id == there.Id && played.Track(item, movie, new(false, 58 * TimeSpan.TicksPerSecond, DateTimeOffset.UtcNow), false)
            && played.Local[item].Dominates(there) && played.Local[item].Dominates(more) && played.Covered.Count == 0, "playback here replaces all of it by itself");
        var question = new SyncConflict(item, "Film", [more, rival], new(false, 58 * TimeSpan.TicksPerSecond, DateTimeOffset.UtcNow));
        var chosen = Copy();
        chosen.Conflicts.Add(question);
        chosen.Choose(question, rival);
        check(chosen.Local[item] is { Position: 50 * TimeSpan.TicksPerSecond } choice && choice.Dominates(there) && choice.Dominates(more) && choice.Dominates(rival)
            && chosen is { Applied.Count: 0, Covered.Count: 0, Conflicts.Count: 0 }, "a choice replaces the options and what they covered");
        var kept = Copy();
        kept.KeepLocal(question, movie, question.Item);
        check(kept.Applied[item].Dominates(there) && kept.Applied[item].Dominates(rival) && kept.Covered.Count == 0, "keeping this server's state does too");
        var moved = Copy();
        var to = Guid.NewGuid();
        check(moved.Move(item, to, more.Position, to) && moved.Covered.Keys.SequenceEqual([to]), "it follows a file that was replaced");
        var alone = Copy();
        alone.ForgetRemote();
        check(alone.Covered.Count == 0, "nothing is remembered without connections");
        check(account.Highest(c) == there.Sequence, "the counters of what is covered count too");
        var heir = Holding(At(b, 5));
        heir.Cover(item, [there]);
        heir.Plain[c] = "D";
        var takes = Guid.NewGuid();
        check(heir.Inherit(new() { [takes] = "D" }, new([], [], [], new() { [takes] = 7 })) && heir.Covered[item].Single() is { Sequence: 7 } copy
            && copy.Origin == takes && copy.Valid() && heir.Plain.Keys.SequenceEqual([takes]), "a session that takes over also inherits what is covered");

        // Two servers read the same position in D, each through its own session. Then one session takes the place of the other,
        // and it returns, or its event becomes history of this server. What goes on from either reading is still no question.
        foreach (var returns in new[] { true, false })
        {
            var (mine, other) = (Guid.NewGuid(), Guid.NewGuid());
            var (read, theirs) = (At(mine, 43), At(other, 43));
            var turns = new SyncAccount { Node = b, Plain = new() { [mine] = "D" }, Applied = new() { [item] = read } };
            SyncFrame Offers(Guid session, params ProgressPoint[] points) => new([session], points, [], new() { [session] = 1000 });
            check(turns.Inherit(new() { [other] = "D" }, Offers(other, theirs)) && turns.Applied[item] is { Reread: true } held && held.Origin == other
                && turns.Covered.Count == 0, "the other session read the same state");
            turns.Inherit(new() { [other] = "D" }, Offers(other, theirs));
            check(turns.Covered.Count == 0, "its event still says so while that session is open");
            var next = At(c, 52, theirs);
            if (returns)
            {
                check(turns.Inherit(new() { [mine] = "D" }, Offers(mine)) && turns.Applied[item].Origin == mine && turns.Covered[item].Length == 1, "the first session is back");
                turns.Inherit(new() { [other] = "D" }, Offers(other, theirs));
                turns.Inherit(new() { [mine] = "D" }, Offers(mine));
                check(turns.Covered[item].Length == 1, "taking turns does not add up");
            }
            else check(turns.Adopt([a, c]) && turns.Local[item].Position == read.Position && turns.Covered[item].Length == 1, "its event is history of this server now");
            check(turns.Covered[item].Single() is { Reread: false } reading && reading.Valid() && theirs.Clock.All(k => reading.Clock[k.Key] == k.Value)
                && !reading.Clock.ContainsKey(b) && reading.Id != turns.Applied.GetValueOrDefault(item)?.Id, "that reading is an event of its own");
            check(turns.Weigh(item, movie, [next]) is { Head: { } winner } && winner.Id == next.Id,
                "what goes on from the reading of the other session is no question");
            check(turns.Weigh(item, movie, [At(Guid.NewGuid(), 20)]) is { Head: null, Heads.Length: 2 }, "an event of somebody else still is");
        }
        var marked = new SyncAccount { Node = b, Applied = new() { [item] = At(c, -1) with { Adopted = 0, Reread = true } } };
        check(marked.Adopt([a]) && marked.Covered[item].Single() is { Played: true, Reread: false }, "the reading of a mark is remembered too");
        check(marked.Track(item, movie, new(false, 0, null), false, true) && marked.Local[item].Dominates(At(c, -1) with { Clock = new() { [c] = 1 } }), "so removing it is no question there");
        // The two cases of the review: both had the same position before they were linked, or they were linked, unlinked and linked again.
        foreach (var relinked in new[] { false, true })
            foreach (var goes in new[] { 70, -1 })
            {
                var (left, right) = (new SyncAccount(), new SyncAccount());
                void Play(SyncAccount s, int minutes, bool seed = false) => s.Track(item, movie, new(minutes < 0, Math.Max(minutes, 0) * TimeSpan.TicksPerMinute, DateTimeOffset.UtcNow), seed);
                bool Poll()
                {
                    foreach (var (to, from) in new[] { (left, right), (right, left), (left, right) })
                    {
                        var (heads, head, covered) = to.Weigh(item, movie, from.Local.Values);
                        if (head == null) return false;
                        to.Cover(item, covered);
                        if (to.Local.GetValueOrDefault(item)?.Id != head.Id && to.Applied.GetValueOrDefault(item)?.Id != head.Id) to.Accept(item, head, covered);
                    }
                    return true;
                }
                Play(left, 50, true);
                if (!relinked) Play(right, 50, true);
                check(Poll(), "the same position is no question");
                if (relinked)
                {
                    foreach (var s in new[] { left, right }) { s.ForgetRemote(); if (s.Baseline.Count > 0) Play(s, 50, true); }
                    check(right.Local.Count == 1 && !right.Local[item].Dominates(left.Local[item]) && Poll(), "linked again, each one has its own event");
                }
                Play(right, goes);
                check(Poll() && left.Applied[item].Value == right.Local[item].Value, "going on from there is no question on either side");
            }

        var root = Directory.CreateTempSubdirectory("sync-copies-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "sync.json"), JsonSerializer.Serialize(new SyncConfig(true, "A",
                [new("B", "https://b.test/", Convert.ToBase64String(new byte[32]))])));
            var folder = root.CreateSubdirectory("sync").FullName;
            var owners = Enumerable.Range(0, 9).Select(_ => Guid.NewGuid()).ToArray();
            string Saved(Guid owner) => Path.Combine(folder, owner.ToString("N") + ".json");
            var text = JsonSerializer.Serialize(account);
            var node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
            File.WriteAllText(Saved(owners[0]), text);
            node["Covered"] = System.Text.Json.Nodes.JsonNode.Parse($"{{\"{item}\":null}}");
            File.WriteAllText(Saved(owners[1]), node.ToJsonString());
            node["Covered"] = null;
            File.WriteAllText(Saved(owners[2]), node.ToJsonString());
            foreach (var (owner, name) in new[] { (owners[3], "Untold"), (owners[4], "Runs"), (owners[5], "Told"), (owners[6], "Renamed") })
            {
                node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
                node[name] = null;
                File.WriteAllText(Saved(owner), node.ToJsonString());
            }
            foreach (var (owner, bad) in new[] { (owners[7], "null"), (owners[8], "{\"Kind\":\"Movie\",\"Ids\":null,\"Duration\":1,\"Edition\":\"\"}") })
            {
                node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
                node["Titles"] = System.Text.Json.Nodes.JsonNode.Parse($"{{\"{item}\":{bad}}}");
                File.WriteAllText(Saved(owner), node.ToJsonString());
            }
            var store = new SyncStore(root.FullName);
            check(owners.Select(store.Unavailable).SequenceEqual([false, true, true, true, true, true, true, true, true]), "a damaged list only stops its own account");
            var before = store.Read(owners[0], x => x);
            store.Progress(owners[0], x => x.Track(item, movie, new(false, 58 * TimeSpan.TicksPerSecond, DateTimeOffset.UtcNow), false));
            check(before.Covered.Count == 1 && store.Read(owners[0], x => x.Covered.Count) == 0, "playback does not change an account that is being read");
            store.Progress(owners[0], x => x.Observe(item, movie, new(false, 59 * TimeSpan.TicksPerSecond, DateTimeOffset.UtcNow), LocalChange.Playback, Guid.NewGuid()));
            check(before.Files.Count == 0 && store.Read(owners[0], x => x.Files.Count) == 1, "nor the file where it was");
        }
        finally { root.Delete(true); }
    }

    internal static void Secret(Action<bool,string> check)
    {
        var saved = new[] { "", "JELLYFIN_" }.ToDictionary(p => p, p => Environment.GetEnvironmentVariable(p + Secrets.Sync));
        void Set(string prefix, string? value) => Environment.SetEnvironmentVariable(prefix + Secrets.Sync, value);
        try
        {
            Set("", null);
            Set("JELLYFIN_", "old");
            check(Secrets.Read(Secrets.Sync) == "old" && Secrets.Exposed().Contains(Secrets.Sync), "the name that Jellyfin logs still works, with a warning");
            Set("", "new");
            check(Secrets.Read(Secrets.Sync) == "new", "the private name goes first");
            Set("JELLYFIN_", null);
            check(!Secrets.Exposed().Contains(Secrets.Sync), "the private name needs no warning");
        }
        finally { foreach (var (prefix, value) in saved) Set(prefix, value); }

        var root = Directory.CreateTempSubdirectory("sync-damaged-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "sync.json"), JsonSerializer.Serialize(
                new SyncConfig(true, "A", [new("B", "https://b.test", SyncStore.Secret())])));
            var (gone, other) = (Guid.NewGuid(), Guid.NewGuid());
            Directory.CreateDirectory(Path.Combine(root.FullName, "sync"));
            foreach (var id in new[] { gone, other }) File.WriteAllText(Path.Combine(root.FullName, "sync", id.ToString("N") + ".json"), "{");
            var store = new SyncStore(root.FullName);
            store.Erase(gone);
            check(!store.Unavailable(gone) && store.Damaged, "another damaged account still counts");
            store.Erase(other);
            check(!store.Damaged, "a deleted user leaves no damaged account behind");
        }
        finally { root.Delete(true); }
    }

    internal static void Run(Action<bool, string> check)
    {
        var a = Guid.NewGuid();
        var limiterClock = new TestClock();
        var throttle = new ManualSyncLimit(limiterClock);
        check(Enumerable.Range(0, 4).All(_ => throttle.TryStart(a)) && !throttle.TryStart(a)
            && throttle.TryStart(Guid.NewGuid()), "manual sync burst is bounded per owner");
        limiterClock.Now = 3;
        check(throttle.TryStart(a) && !throttle.TryStart(a), "manual sync refills from monotonic elapsed time");
        var nodes = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
        var calls = 0;
        Guid[] Walk(Guid node, Guid[] visited, Func<Guid, IEnumerable<Guid>> neighbors)
        {
            var walk = new SyncWalk(node, visited, neighbors(node), 10000, limiterClock);
            foreach (var target in walk.Targets)
            {
                if (!walk.TryVisit(target, out var path)) continue;
                calls++;
                walk.Include(Walk(target, path, neighbors));
            }
            return walk.Reached;
        }
        check(Walk(nodes[0], [], n => nodes.Where(o => n != o)).Length == 8 && calls == 7,
            "eight fully connected servers need only seven reads");
        calls = 0;
        check(Walk(nodes[0], [], n => nodes.Where(o => Math.Abs(Array.IndexOf(nodes,n)-Array.IndexOf(nodes,o)) == 1)).Length == 8
            && calls == 7, "eight-node chain remains reachable");
        var small = nodes.Take(5).ToArray();
        var edges = small.SelectMany((left, i) => small.Skip(i + 1).Select(right => (left, right))).ToArray();
        var validMeshes = 0;
        for (var mask = 0; mask < (1 << edges.Length); mask++)
        {
            var adjacent = small.ToDictionary(n => n, _ => new List<Guid>());
            for (var i = 0; i < edges.Length; i++)
            {
                if ((mask & (1 << i)) == 0) continue;
                var (left, right) = edges[i];
                adjacent[left].Add(right);
                adjacent[right].Add(left);
            }
            var expected = new HashSet<Guid> { small[0] };
            var queue = new Queue<Guid>(expected);
            while (queue.TryDequeue(out var here))
                foreach (var neighbor in adjacent[here])
                    if (expected.Add(neighbor)) queue.Enqueue(neighbor);
            calls = 0;
            if (expected.SetEquals(Walk(small[0], [], n => adjacent[n])) && calls == expected.Count - 1) validMeshes++;
        }
        check(validMeshes == 1024, "every five-node topology reaches each connected account once");
        // Every route has rules of its own. What arrives must not depend on which one is asked first, and the preview of a
        // new link must count what it will bring to each account.
        var random = new Random(20261222);
        int steady = 0, complete = 0, exact = 0, apart = 0, exactApart = 0, most = 0, networks = 0;
        for (var mask = 0; mask < (1 << edges.Length); mask++)
        {
            var open = edges.Where((_, i) => (mask & (1 << i)) != 0).SelectMany(e => new[] { e, (left: e.right, right: e.left) }).ToHashSet();
            // Its first edge is the new link, which joins the first two accounts.
            if (!open.Contains((small[0], small[1]))) continue;
            networks++;
            LinkRules Pick() => new(random.Next(3) == 0 ? random.Next(16) : 15, random.Next(3) == 0 ? random.Next(16) : 15,
                random.Next(4) != 0, random.Next(4) != 0, Services: random.Next(8));
            var rules = open.ToDictionary(e => e, _ => Pick());
            var own = small.ToDictionary(n => n, n => new SyncFrame([n], new[] { "Movie", "Episode" }.SelectMany((kind, k) => new[] { 0L, 5 }
                .Select((position, p) => ProgressPoint.New(n, k * 2 + p + 1, new(kind, new() { ["Imdb"] = "tt" + (1000000 + Array.IndexOf(small, n) * 10 + k * 2 + p) }, null, null, null, 6000000000, ""),
                    position, position == 0, DateTimeOffset.UtcNow, []))).ToArray(), []));
            SyncFrame Pull(Guid node, Guid[] visited, HashSet<(Guid, Guid)> links, Func<Guid[], Guid[]> order)
            {
                calls++;
                var walk = new SyncWalk(node, visited, small.Where(n => links.Contains((node, n))), 10000, limiterClock);
                var frames = new List<SyncFrame> { own[node] };
                foreach (var target in order(walk.Targets))
                {
                    if (!walk.TryVisit(target, out var path)) continue;
                    var (theirs, mine) = (rules[(target, node)], rules[(node, target)]);
                    var answer = Pull(target, path, links, order);
                    frames.Add(mine.Inbound(theirs.Outbound(answer, target, mine.Receive, mine.Services)));
                    walk.Reach(target, answer.Nodes);
                }
                return SyncFrame.Join(frames);
            }
            string[] Seen(SyncFrame frame) => frame.Points.Select(p => $"{p.Id} {p.MayForward} {p.Services}").ToArray();
            Guid[] Shuffle(Guid[] targets) => targets.OrderBy(_ => random.Next()).ToArray();
            var without = open.Where(e => e != (small[0], small[1]) && e != (small[1], small[0])).ToHashSet();
            var parts = new PreviewParts(limiterClock);
            var totals = new Dictionary<Guid, HashSet<Guid>>();
            var id = Guid.NewGuid();
            void Push(Guid node, SyncFrame incoming, Guid[] visited)
            {
                incoming = incoming.Beyond(small.Where(n => without.Contains((node, n))));
                totals[node] = parts.Add(id, node, incoming).Points.Select(p => p.Id).ToHashSet();
                var walk = new SyncWalk(node, visited, small.Where(n => without.Contains((node, n))), 10000, limiterClock);
                foreach (var target in Shuffle(walk.Targets))
                {
                    if (!walk.TryVisit(target, out var path)) continue;
                    var (mine, theirs) = (rules[(node, target)], rules[(target, node)]);
                    Push(target, theirs.Inbound(mine.Outbound(incoming, node, theirs.Receive)), path);
                }
            }
            foreach (var (from, to) in new[] { (small[0], small[1]), (small[1], small[0]) })
                Push(to, rules[(to, from)].Inbound(rules[(from, to)].Outbound(Pull(from, [], without, Shuffle), from, rules[(to, from)].Receive)),
                    [from, .. small.Where(n => without.Contains((from, n)))]);
            bool same = true, all = true, only = true;
            foreach (var node in small)
            {
                calls = 0;
                var after = Pull(node, [], open, t => t);
                most = Math.Max(most, calls - 1);
                same &= Seen(after).SequenceEqual(Seen(Pull(node, [], open, Shuffle)));
                var known = Pull(node, [], without, t => t).Points.Select(p => p.Id).ToHashSet();
                var brings = after.Points.Select(p => p.Id).Where(p => !known.Contains(p)).ToHashSet();
                var shown = totals.GetValueOrDefault(node, []).Where(p => !known.Contains(p)).ToHashSet();
                all &= brings.IsSubsetOf(shown);
                only &= shown.IsSubsetOf(brings);
            }
            if (same) steady++;
            if (all) complete++;
            if (only) exact++;
            // Without the new link, no route joins the two sides.
            if (Walk(small[0], [], n => small.Where(o => without.Contains((n, o)))).Contains(small[1])) continue;
            apart++;
            if (only) exactApart++;
        }
        check(networks == 512 && steady == networks, $"what arrives does not depend on which route is asked first ({steady} of {networks})");
        check(complete == networks, $"the preview counts everything that the new link will bring ({complete} of {networks})");
        check(apart > 0 && exactApart == apart, $"the preview counts nothing else when the link joins two networks ({exactApart} of {apart})");
        check(exact >= 500, $"when the link closes a circle, the preview seldom counts too much ({exact} of {networks})");
        check(most == 6, $"five accounts need at most six requests ({most})");
        // The worst network of eight accounts: each one of these groups is linked to the next.
        int Group(Guid n) => (Array.IndexOf(nodes, n) + 1) / 2;
        int Requests(Guid node, Guid[] visited)
        {
            var walk = new SyncWalk(node, visited, nodes.Where(n => Math.Abs(Group(n) - Group(node)) == 1), 10000, limiterClock);
            return walk.Targets.Sum(target => walk.TryVisit(target, out var path) ? 1 + Requests(target, path) : 0);
        }
        check(Requests(nodes[0], []) == 22, "eight accounts need at most 22 requests");
        var rows = new SyncPreview[] { new("B", 0, 0, 0, 0, "", a), new("C", 5, 1, 0, 0, "x", nodes[1]), new("C", 2, 0, 0, 0, "", nodes[2]), new("C", 7, 1, 0, 0, "y", nodes[1]) };
        check(SyncPreview.Merge(rows).Select(p => p.Changes).Order().SequenceEqual([0, 2, 7]), "the last count of an account includes all its routes");
        check(SyncPreview.Stamp([rows[0] with { Server = "C" }, rows[2]]) == SyncPreview.Stamp([rows[2], rows[0] with { Server = "C" }])
            && SyncPreview.Stamp([new("C", 0, 0, 0, 0, "", a), new("C", 0, 0, 0, 0, "", nodes[1])]) == SyncPreview.Stamp([new("C", 0, 0, 0, 0, "", nodes[1]), new("C", 0, 0, 0, 0, "", a)]),
            "the order of the routes does not change the plan");
        var denied = new SyncWalk(nodes[0], [], nodes.Skip(1).Take(2), 10000, limiterClock);
        check(denied.TryVisit(nodes[1], out var reserved) && reserved.Contains(nodes[2]), "a direct neighbor is not visited through another");
        denied.Release(nodes[2]);
        check(denied.TryVisit(nodes[1], out reserved) && !reserved.Contains(nodes[2]) && reserved.Contains(nodes[0]),
            "a neighbor that denies a direct lookup can be reached through another");
        // One poll of a server with these links. A time of 99 seconds is a server that never answers.
        var fine = new TestClock { Rate = 1000, Now = 1000 };
        List<int> Poll(LinkPace pace, double[] times)
        {
            var round = new SyncWalk(a, [], nodes.Take(times.Length), SyncWalk.Budget, fine);
            var served = new List<int>();
            var slow = false;
            foreach (var i in Enumerable.Range(0, times.Length).OrderBy(i => pace.Of(nodes[i])).ToArray())
            {
                if (!round.TryVisit(nodes[i], out _)) continue;
                var (start, limit) = (pace.Start(), round.ChildBudget / 1000.0 + 0.25);
                fine.Now += (long)(Math.Min(times[i], limit) * 1000);
                if (times[i] < limit) served.Add(i);
                slow |= pace.Stop(nodes[i], start, times[i] < limit, !slow || round.ChildBudget > 0);
            }
            fine.Now += 20000;
            return served;
        }
        bool Reaches(int polls, params double[] times)
        {
            var pace = new LinkPace(fine);
            for (var i = 0; i < 8; i++) Poll(pace, times);
            return Enumerable.Range(0, polls).SelectMany(_ => Poll(pace, times)).Distinct().Count() == times.Count(t => t < 99);
        }
        check(Reaches(1, 99, 0.1) && Reaches(1, 99, 99, 0.1) && Reaches(1, 99, 0.1, 99) && Reaches(1, 0.9, 0.9, 0.9, 99, 0.1, 99, 0.1),
            "servers that do not answer never block the ones that do");
        check(Reaches(1, 10, 0.1) && Reaches(2, 6, 6) && Reaches(2, 4, 7) && Reaches(2, 99, 4, 7), "slow servers take turns when they do not fit in one poll");
        var dice = new Random(7);
        for (var i = 0; i < 3000; i++)
        {
            var times = Enumerable.Range(0, dice.Next(1, 8)).Select(_ => dice.Next(3) switch
                { 0 => 99, 1 => dice.NextDouble() * 0.9, _ => 1 + dice.NextDouble() * 3 }).ToArray();
            check(Reaches(8, times), "every server that answers gets its turn: " + string.Join(' ', times.Select(t => t.ToString("0.0"))));
        }
        var stable = new LinkPace(fine);
        var fits = Poll(stable, [2, 0.2, 3, 0.3]);
        fits = Poll(stable, [2, 0.2, 3, 0.3]);
        check(Enumerable.Range(0, 5).All(_ => Poll(stable, [2.1, 0.3, 2.9, 0.1]).SequenceEqual(fits)), "links that fit in one poll keep their order");
        var budget = new SyncWalk(a, [], nodes.Take(2), 5000, limiterClock);
        limiterClock.Now += 3;
        check(budget.Remaining == 2000 && budget.ChildBudget < 2000 && budget.ChildBudget > 0, "return time reserved per hop");
        limiterClock.Now += 2;
        check(budget.ChildBudget == 0, "exhausted budget does not restart at a downstream hop");
        var c = Guid.NewGuid();
        var t = DateTimeOffset.UtcNow;
        var movie = new MediaKey("Movie", new() { ["Tmdb"] = "123" }, null, null, null, 60000000000, "");
        var first = ProgressPoint.New(a, 1, movie, 28520000000, false, t, []);
        var later = ProgressPoint.New(c, 1, movie, 12000000000, false, t.AddSeconds(1), [first]);
        var rival = ProgressPoint.New(a, 2, movie, 23000000000, false, t.AddSeconds(2), [first]);
        check(ProgressPoint.Heads([later, first, later]).Single().Id == later.Id, "rewind and delayed duplicate");
        var pair = new MediaKey("Episode", new() { ["Tvdb"] = "5" }, null, 1, 1, 60000000000, "", MediaKey.LastOf(1, 2));
        check(pair.Last == 2 && (first with { Media = pair }).Valid() && !(first with { Media = pair with { Last = 1 } }).Valid()
            && MediaKey.LastOf(1, null) == null && MediaKey.LastOf(1, 1) == null && MediaKey.LastOf(1, 5000) == null && MediaKey.LastOf(null, 2) == null,
            "a file with several episodes keeps the last one");
        check((first with { Media = new("Episode", new() { ["Tvdb"] = "5" }, [], 1, 1, 60000000000, "") }).Valid(),
            "an episode with its own ID is valid when its series has none");
        check(ProgressPoint.Heads([later, rival]).Length == 2, "independent changes conflict");
        // Every new link or Quick Connect session is another origin, and an event keeps those of the ones before it.
        ProgressPoint Relinked(int times) => Enumerable.Range(0, times).Aggregate(first, (last, i) =>
            ProgressPoint.New(Guid.NewGuid(), 1, movie, 12000000000 + i, false, t, [last]));
        var crowded = Relinked(1000);
        check(Relinked(100).Valid() && !crowded.Valid(), "a title linked many times keeps syncing, within a limit");
        var separate = ProgressPoint.New(a, 6, movie with { Ids = new() { ["Tmdb"] = "124" } }, 0, true, t, []);
        check(new LinkRules().Outbound(new([a, crowded.Origin], [separate, first, crowded], []), a).Points.Single().Id == separate.Id,
            "an event that the other side would reject does not stop the others");
        check(!(later with { Clock = new() { [c] = 1, [a] = long.MaxValue } }).Valid() &&
            !(later with { Clock = new() { [c] = 1, [a] = -1 } }).Valid() &&
            !(later with { Clock = new() { [c] = 1, [Guid.Empty] = 1 } }).Valid(), "invalid vector components rejected");
        var restored = ProgressPoint.New(a, 1, movie, 500, false, t.AddMinutes(-7), [later]);
        check(restored.Sequence == 2 && ProgressPoint.Heads([later, restored]).Single().Id == restored.Id,
            "restored counter advances past the local component in a remote parent");
        var fork = first with { Id = Guid.NewGuid(), Position = 200 };
        check(ProgressPoint.Heads([first, fork]).Length == 2, "equal clocks with distinct ids must not annihilate each other");
        var skew = later with { At = t.AddMinutes(6) };
        check(!(skew with { At = t.AddDays(1) }).Valid(), "grossly wrong future date rejected");
        check(ProgressPoint.Heads([rival with { At = t.AddDays(-40) }, skew]).Length == 2,
            "an unsynchronized wall clock cannot decide a concurrent update");
        check(skew.Valid() && ProgressPoint.Heads([skew, restored]).Single().Id == restored.Id,
            "causal rewind wins even with clocks thirteen minutes apart");
        var resolved = ProgressPoint.New(c, 2, movie, 0, true, t.AddSeconds(3), [later, rival]);
        check(ProgressPoint.Heads([rival, later, resolved, first]).Single().Id == resolved.Id, "resolution dominates both branches");
        var seenHere = ProgressPoint.New(a, 3, movie, 0, true, t.AddYears(-1), [], historical: true);
        var seenThere = ProgressPoint.New(c, 3, movie, 0, true, t, []);
        var both = ProgressPoint.Heads([seenHere, seenThere]);
        check(both.Length == 2 && ProgressPoint.Agreed(both, seenHere)?.Id == seenHere.Id &&
            ProgressPoint.Agreed(both, seenThere)?.Id == seenThere.Id && ProgressPoint.Agreed(both, first)?.Id == both[0].Id,
            "a title watched on both servers is not a conflict and keeps the known event");
        check(ProgressPoint.Agreed([later, rival]) == null && ProgressPoint.Agreed([later, seenThere]) == null &&
            ProgressPoint.Agreed([]) == null, "different states still need a decision");
        check(ProgressPoint.New(a, 1, movie, 0, true, t.AddYears(5), [], historical: true).Valid(),
            "a wrong stored date cannot invalidate the whole history");
        FrameChecks(check, movie, a);
        GateChecks(check, movie, a);
        var localState = new LocalPlayback(true, 0, t);
        var conflict = new SyncConflict(Guid.NewGuid(), "Local", [later, rival], localState);
        check(conflict.Version != (conflict with { Local = localState with { Played = false, Position = 12 } }).Version &&
            conflict.Version != (conflict with { Local = localState with { At = t.AddMinutes(1) } }).Version,
            "a stale choice cannot keep a different local state");
        check((conflict with { Local = null }).Choices().Count() == 2 &&
            (conflict with { Local = null, Options = [later, seenHere], Watched = true }).Choices().SequenceEqual([seenHere]),
            "a title watched here does not offer choices that would remove its mark");
        Guid[] saved = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        var added = Guid.NewGuid();
        check(LinkRules.Keep(saved, [added, saved[2]], [added, saved[1], saved[2]]).SequenceEqual([saved[0], saved[2], added]) &&
            LinkRules.Keep(null, null, []).Length == 0,
            "saving permissions keeps the exclusion of a library that is not visible now");
        var earlier = new SyncAccount { Node = a, Baseline = new() { [conflict.Item] = -1 }, Imported = new() { [conflict.Item] = -1 } };
        earlier.Local[conflict.Item] = first;
        check(!earlier.Forget(conflict.Item) && earlier.Baseline.Count == 1, "a title with known events keeps its earlier state");
        earlier.Local.Clear();
        check(earlier.Forget(conflict.Item) && earlier.Baseline.Count == 0 && earlier.Imported.Count == 0 && !earlier.Forget(conflict.Item),
            "emptying a title forgets its state from before the link or from an import");
        var begun = new SyncAccount { Node = a };
        var film = Guid.NewGuid();
        check(!begun.Restart(film) && !begun.IsRestarted(film), "a title without history cannot be restarted");
        begun.Local[film] = first;
        check(begun.Restart(film) && begun.IsRestarted(film) && !begun.Restart(film), "a restart is recorded once");
        begun.Applied[film] = later;
        check(!begun.IsRestarted(film), "a later event ends the restart");
        Undecided(check, movie);
        UnknownEdits(check, movie);
        Continued(check, movie);
        Relabelled(check, movie);
        Handovers(check, movie);
        Kept(check, movie);
        Reconsidered(check, movie);
        Renamed(check, movie);
        Administered(check);
        AccountHistory(check, movie);
        var keep = new SyncAccount { Node = a };
        keep.Conflicts.Add(conflict);
        keep.KeepLocal(conflict, movie, conflict.Item);
        var kept = keep.Applied[conflict.Item];
        check(kept.Played && kept.Historical && kept.Services == 0 && !kept.MayForward &&
            keep.Local.Count == 0 && keep.Conflicts.Count == 0 && kept.Dominates(later) && kept.Dominates(rival),
            "keeping a baseline dominates both clocks without publishing old history");
        var resumed = ProgressPoint.New(a, ++keep.Revision, movie, 0, true, t, [kept]);
        check(resumed.Dominates(kept) && !resumed.Historical, "a new local event can continue the private decision");
        check(!first.AllowedAfter(t) && later.AllowedAfter(t) && first.AllowedAfter(null), "future cutoffs use original time");
        check(!(later with { Historical = true }).AllowedAfter(t), "discovered history cannot cross a future-only link");
        var b = Guid.NewGuid();
        var edge = new SyncLink(Guid.NewGuid(), "B", "test", b, t, [], [a, b]);
        var historical = later with { Historical = true };
        var frame = new SyncFrame([b, c], [historical, first], []);
        var defaults = new LinkRules();
        var paused = new LinkRules(Send: 0, Receive: 0).Remember(new(Send: 1, Receive: 4));
        check(paused is { LastSend: 1, LastReceive: 4 } && paused.Remember(paused) is { LastSend: 1, LastReceive: 4 }
            && new LinkRules(Send: 2, Receive: 0).Remember(paused) is { LastSend: 0, LastReceive: 4 }, "a paused direction remembers its categories");
        check(!new LinkRules(LastSend: 16).Valid(), "remembered categories are validated");
        var permission = defaults with { Availability = true };
        check(!defaults.CanAsk(3) && !defaults.CanAnswer(3, false) && permission.CanAsk(3) && permission.CanAnswer(12, true),
            "availability requires opt-in on each account");
        check(!(permission with { Receive = 12 }).CanAsk(3) && !(permission with { Send = 3 }).CanAnswer(12, false) &&
            !(permission with { Forward = false }).CanAnswer(3, true), "availability respects direction, category and forwarding");
        var tombstone = ProgressPoint.New(a, 2, movie, 0, false, t.AddMinutes(-2), [first]) with { ClearedCategory = 2 };
        var deletion = new SyncFrame([a], [tombstone], []);
        var allowClear = new LinkRules(Clears: true);
        check(tombstone.Valid() && !first.ValidClear() && tombstone.ValidClear() && !(tombstone with { Position = 12 }).Valid(),
            "only explicit zero-position markers may clear progress");
        check(defaults.Inbound(deletion).Points.Length == 0 && defaults.Outbound(deletion, a, clears:true).Points.Length == 0 &&
            allowClear.Outbound(deletion, a).Points.Length == 0 && allowClear.Outbound(deletion, a, clears:true).Points.Length == 1,
            "destructive markers need consent at both ends");
        // B watched the film and this server removed the mark. B still sends its event.
        var watchedThere = ProgressPoint.New(b, 7, movie, 0, true, t, []);
        var removed = ProgressPoint.New(a, 9, movie, 0, false, t.AddMinutes(1), [watchedThere]) with { ClearedCategory = 1 };
        var another = ProgressPoint.New(b, 3, movie with { Ids = new() { ["Tmdb"] = "124" } }, 0, true, t, []);
        var unmarked = new SyncFrame([a, b], [watchedThere, removed, another], []);
        Guid[] Sent(SyncFrame sent) => sent.Points.Select(p => p.Id).ToArray();
        check(Sent(defaults.Outbound(unmarked, a)).SequenceEqual([another.Id]) && Sent(defaults.Inbound(unmarked)).SequenceEqual([another.Id]),
            "a title that was unmarked here is not marked elsewhere by the event it replaced");
        var shelf = new CompatAccount { Mode = "Merge" };
        var untouched = new CompatItem(Guid.NewGuid(), movie, 0, false, DateTimeOffset.UnixEpoch);
        check(CompatHub.SelectWrites(shelf, [untouched], defaults.Outbound(unmarked, a)).Jobs.Count == 0, "nor on a plain Jellyfin");
        var pausedThere = ProgressPoint.New(b, 4, movie, 6000000000, false, t, []);
        var finished = ProgressPoint.New(a, 5, movie, 0, true, t.AddMinutes(1), [pausedThere]);
        check((defaults with { Send = 2 }).Outbound(new([a, b], [pausedThere, finished], []), a).Points.Length == 0,
            "a pause is not sent once the film was finished, even if only pauses are shared");
        check(Sent((defaults with { Relay = false }).Outbound(new([a, b], [first, ProgressPoint.New(b, 8, movie, 0, true, t, [first])], []), a))
            .SequenceEqual([first.Id]), "activity that must not be relayed does not hide the local one");
        var longer = ProgressPoint.New(a, 9, movie with { Edition = "extended", Duration = 70000000000 }, 6000000000, false, t, []);
        var cinema = ProgressPoint.New(a, 3, movie, 0, true, t, []);
        check(Sent((defaults with { Send = 1 }).Outbound(new([a], [cinema, longer], []), a)).SequenceEqual([cinema.Id]),
            "another edition with the same ID does not replace this one");
        var joined = edge with { MergeNodes = [a], Floors = new() { [a] = 9 } };
        check(Sent(unmarked.Filter(joined)).SequenceEqual([another.Id]), "a server that returns later does not bring back what was unmarked before the link");
        check(ProgressPoint.Heads([first, tombstone, first]).Single().Id == tombstone.Id &&
            ProgressPoint.Heads([tombstone, later]).Length == 2, "stale replica cannot resurrect progress, concurrent viewing conflicts");
        var clearChoice = ProgressPoint.Decide(a, 3, tombstone, [later, tombstone]);
        check(clearChoice.ValidClear() && ProgressPoint.Heads([later, tombstone, clearChoice]).Single().Id == clearChoice.Id,
            "choosing a deletion resolves both concurrent clocks");
        check(defaults.Services == 0 && defaults.Send == 15 && defaults.Receive == 15, "legacy links isolate services");
        check((defaults with { Send = 0 }).Outbound(frame, a).Points.Length == 0, "import only");
        check((defaults with { Receive = 0 }).Inbound(frame).Points.Length == 0, "export only");
        check((defaults with { Send = 1 }).Outbound(frame, a).Points.Length == 0, "played only excludes pauses");
        check((defaults with { Relay = false }).Outbound(frame, a).Points.Single().Origin == a, "local activity only");
        var terminal = (defaults with { Forward = false }).Outbound(frame, a);
        check(terminal.Points.Length == 2 && defaults.Outbound(terminal, b).Points.Length == 0, "recipient only");
        check(!new LinkRules(Send: 16).Valid() && !new LinkRules(Receive: -1).Valid(), "unknown permission bits");
        check(new LinkRules(Send: 2).Outbound(frame, a, 1).Points.Length == 0, "peer declines resume");
        check(defaults.ForPreview(frame,a,new(Wanted:0)).Points.Length == 0, "preview honors paused neighbor before sending");
        check(defaults.ForPreview(frame,a,new(Wanted:1)).Points.Length == 0, "preview honors remote watched-only rules");
        check(defaults.ForPreview(frame,a,new(Wanted:15)).Points.Length == 2, "preview honors approved categories");
        var noConsent = false;
        try { defaults.ForPreview(frame,a,new()); } catch (InvalidOperationException) { noConsent=true; }
        check(noConsent,"missing policy fails closed during preview");
        check(frame.Filter(edge).Points.Single().Origin == c, "old merge link relays newly reviewed third-account history");
        check(frame.Filter(edge with { MergeNodes = null }).Points.Length == 0, "future-only still excludes new historical origins");
        var ahead = first with { At = t.AddSeconds(20) };
        var behind = restored with { At = t.AddMinutes(-7) };
        check((frame with { Points = [behind] }).Filter(edge with { MergeNodes = null, Floors = new() { [a] = 1 } }).Points.Length == 1,
            "known origin uses activation revision even without NTP");
        var recovered = new SyncAccount { Node = a, Revision = 1 };
        recovered.ObserveClocks([later with { Clock = new() { [c] = 1, [a] = 200 } }]);
        check(recovered.Revision == 200, "restore observes a peer's remembered local counter");
        var afterRestore = ProgressPoint.New(a, ++recovered.Revision, movie, 42, false, t.AddMinutes(-8), [later]);
        check(afterRestore.Sequence == 201 && ProgressPoint.Heads([later, afterRestore]).Single().Id == afterRestore.Id,
            "next local progress survives re-polling an earlier remote value");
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
        foreach (var (file, titles, label) in new (string, string?[], string)[] {
            ("Uncut Gems (2019).mkv", ["Diamantes en bruto", "Uncut Gems"], ""), ("Uncut.Gems.2019.1080p.mkv", ["Uncut Gems", null], ""),
            ("Uncut Gems (2019).mkv", ["Diamantes en bruto", null], ""), ("The Final Cut (2004).mkv", ["The Final Cut", null], ""),
            ("Uncut Gems (2019) - Extended.mkv", ["Uncut Gems", null], "extended"), ("Show S02E03 Uncut.mkv", ["Uncut", null], ""),
            ("Blade.Runner.The.Final.Cut.1982.mkv", ["Blade Runner", null], "final cut"), ("Film - Director's Cut.mkv", ["Film", null], "director's cut"),
            ("Film.2020.Directors.Cut.mkv", ["Película", "Film"], "director's cut"), ("Film - Extended.mkv", [], "extended"),
            ("Extended Family - S01E01 - Pilot.mkv", ["Pilot", null, "Extended Family", null], ""),
            ("Uncut - S01E01 - Uncut.mkv", ["Uncut", null, "Uncut", null], "") })
            check(MediaKey.EditionOf("/media/" + file, titles) == label, "edition label in " + file);
        var secret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        check(!new SyncConfig().Enabled && !new SyncPeer("A", "http://localhost/", secret).Valid(),
            "network opt-in and HTTPS only");
        var pastA = ProgressPoint.New(a, 1, movie, 100, false, t.AddYears(-1), [], historical: true);
        var pastB = ProgressPoint.New(b, 1, movie, 200, false, t.AddYears(-1), [], historical: true);
        var choice = new SyncFrame([a], [ProgressPoint.Decide(a, 2, pastA, [pastA, pastB])], []);
        var merged = edge with { Reviewed = [pastA.Id, pastB.Id], Floors = new() { [a] = 1, [b] = 1 } };
        check(choice.Filter(merged).Points.Length == 1 && choice.Points[0].Dominates(pastB), "a decision about merged history reaches the other side");
        check(choice.Filter(merged with { MergeNodes = null }).Points.Length == 0, "a decision about old history does not cross a future-only link");
        check(choice.Filter(merged with { Floors = new() { [a] = 2 } }).Points.Length == 0, "a decision left out of the review stays out");
        // The other side of a link that does not relay does not get the names of the others, but it knows that one is missing.
        var away = new SyncFrame([a], [], ["X"]);
        foreach (var rule in new[] { new LinkRules(Relay: false), new(Send: 0) })
            check(new LinkRules().Inbound(rule.Outbound(away, a)) is { Offline: [], Partial: true, Complete: false } hidden && !SyncFrame.Join([hidden, choice]).Complete
                && new LinkRules().Outbound(hidden, b).Partial && new LinkRules().Outbound(SyncFrame.Join([choice, choice]), b).Complete, "an answer without names is still not complete");
        check(new LinkRules().Outbound(away, a).Offline.SequenceEqual(["X"]), "one that relays says which one");
        var pendingOption = ProgressPoint.New(c, 9, movie, 700, false, t, []);
        var unsettled = new SyncAccount { Node = b, Conflicts = [new(Guid.NewGuid(), "", [pendingOption, pastA])] };
        check(unsettled.Recall(new([a], [], [], Partial: true)).Points.Single().Id == pendingOption.Id && unsettled.Recall(new([a], [], [])).Points.Length == 0,
            "the options of a server that does not answer still count, also without its name");
        var before = new SyncAccount { Node = a, Revision = 30 };
        var witness = new SyncAccount { Node = b, Applied = new() { [Guid.NewGuid()] = ProgressPoint.New(a, 50, movie, 100, false, t, []) } };
        var ignored = ProgressPoint.New(a, before.Revision + 1, movie, 300, false, t, []);
        check(ProgressPoint.Heads([witness.Applied.Values.Single(), ignored]).Single().Position == 100 && witness.Highest(a) == 50 &&
            witness.Highest(c) == 0, "a restored counter would be ignored, and the other server knows the highest one");
        var caught = before.CatchUp(witness.Highest(a));
        var heard = ProgressPoint.New(a, ++before.Revision, movie, 300, false, t, []);
        check(caught && ProgressPoint.Heads([witness.Applied.Values.Single(), heard]).Single().Id == heard.Id,
            "a restored server continues from the counter the others know");
        var quick = new CompatAccount { Revision = 30 };
        witness.Applied[Guid.NewGuid()] = ProgressPoint.New(quick.Node, 50, movie, 100, false, t, []);
        check(witness.Highest(quick.Node) == 50 && ProgressPoint.Advance(quick.Revision, 50) == 50 &&
            ProgressPoint.Advance(50, 30) == 50 && ProgressPoint.Advance(50, 10_000_051) == 50, "Quick Connect counters follow the same rule");
        check(!before.CatchUp(40) && !before.CatchUp(before.Revision + 10_000_001) && !before.CatchUp(-1) && before.Revision == 51,
            "a peer cannot lower the counter or push it too far");
        check(!new SyncPeer("A", "https://x@y/", secret).Valid(), "no credentials in peer URLs");
        var ab = new SyncPeer("B", "https://b.test/", secret);
        var ba = new SyncPeer("A", "https://a.test/", secret);
        var bc = new SyncPeer("C", "https://c.test/", Convert.ToBase64String(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        check(ab.Valid() && !(ab with { Secret = new string('a', 32) }).Valid(), "require 32 decoded key bytes");
        var sender = new PeerChannel("A", ab);
        var clock = new TestClock();
        var middle = new PeerChannel("B", ba, clock);
        var session = middle.Session;
        BridgeChecks(sender, ba, check).GetAwaiter().GetResult();
        var wire = new SyncWire(Guid.NewGuid(), new string('x', 43), a, Code: "only-for-B", Incoming: frame);
        var packet = sender.Request("Plan", session, wire);
        var json = System.Text.Json.JsonSerializer.Serialize(packet);
        check(!json.Contains(wire.Token) && !json.Contains("only-for-B") && !json.Contains(secret) &&
            !json.Contains("Position") && !json.Contains(first.Id.ToString()), "proxy sees no link or progress");
        var received = System.Text.Json.JsonSerializer.Deserialize<PeerPacket>(json)!;
        check(middle.Accept("Read", session, received) == null, "operation binding");
        check(middle.Accept("Plan", session, received with { Tag = new byte[16] }) == null, "invalid tag");
        check(middle.Accept("Plan", session, received with { Nonce = [] }) == null, "invalid nonce");
        check(middle.Accept("Plan", session, received with { Data = null! }) == null, "missing ciphertext");
        check(middle.Accept("Plan", session, received with { Data = [1, 2, 3] }) == null, "modified ciphertext");
        Guid[] Ids(int count) => Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        var started = new Random(5);
        var longest = new SyncWire(Guid.NewGuid(), SyncStore.Secret(), Guid.NewGuid(), Ids(7), Services: 7, Known: new string('A', 64), Sessions: Ids(16),
            Claims: Ids(8).ToDictionary(id => id, _ => new SyncClaim(started.Next(100000), Enumerable.Range(0, SyncClaim.MaxRuns)
                .ToDictionary(_ => started.Next(1, int.MaxValue), _ => started.NextInt64(ProgressPoint.MaxRevision)))));
        check(JsonSerializer.SerializeToUtf8Bytes(sender.Request("Read", session, longest)).Length < PeerChannel.MaxSmall, "the largest question fits in a small message");
        var wrong = new PeerChannel("A", ab with { Secret = bc.Secret });
        var proof = sender.Proof("Plan", session);
        check(middle.Proven("Plan", session, proof) && !middle.Proven("Compare", session, proof) &&
            !middle.Proven("Plan", Guid.NewGuid(), proof) && !middle.Proven("Plan", session, wrong.Proof("Plan", session)) &&
            !middle.Proven("Plan", session, middle.Proof("Plan", session)), "only the peer that holds the key can use its large message turns");
        check(new[] { "", "x", new string('z', 64), new string('0', 64), proof + "00" }.All(p => !middle.Proven("Plan", session, p)),
            "a missing or malformed proof is rejected");
        check(middle.Accept("Plan", session, wrong.Request("Plan", session, wire)) == null, "different pair key");
        check(middle.Accept("Plan", session, new PeerChannel("C", ab).Request("Plan", session, wire)) == null,
            "sender binding");
        var clear = middle.Accept("Plan", session, received);
        check(clear?.Token == wire.Token && clear.Incoming?.Points.Last().Id == first.Id, "B can process A's activity");
        check(middle.Accept("Plan", session, received) == null, "duplicate cannot execute twice");
        var reply = middle.Reply("Plan", session, received, new SyncReply(Frame: clear!.Incoming));
        check(sender.ReadReply("Plan", session, packet, reply)?.Frame?.Points.Last().Id == first.Id, "protected response");
        check(sender.ReadReply("Plan", session, sender.Request("Plan", session, wire), reply) == null,
            "response cannot be attached to a different request");
        check(sender.ReadReply("Plan", session, packet, packet) == null, "reflection rejected");
        var onward = new PeerChannel("B", bc);
        var last = new PeerChannel("C", bc with { Name = "B" });
        var next = onward.Request("Plan", last.Session, wire with { Incoming = clear.Incoming, Token = new string('y', 43) });
        check(last.Accept("Plan", last.Session, packet) == null &&
            last.Accept("Plan", last.Session, next)?.Incoming?.Points.Last().Id == first.Id, "independent protection B to C");
        var restart = new PeerChannel("B", ba);
        check(restart.Session != session && restart.Accept("Plan", session, packet) == null, "restart closes old session");
        var concurrent = sender.Request("Plan", session, wire);
        check(Enumerable.Range(0, 8).AsParallel().Count(_ => middle.Accept("Plan", session, concurrent) != null) == 1,
            "only one concurrent delivery");
        clock.Now += 300;
        var fresh = middle.Session;
        check(fresh != session && middle.Accept("Plan", session, packet) == null &&
            middle.Accept("Plan", fresh, packet) == null, "expiry rejects a previous packet under either session");
        check(middle.Accept("Plan", fresh, sender.Request("Plan", fresh, wire))?.Code == wire.Code,
            "new session recovers without changing the user link");
        var directory = Directory.CreateTempSubdirectory("sync-config-");
        try
        {
            var file = Path.Combine(directory.FullName, "sync.json");
            void Save(SyncPeer other) => File.WriteAllText(file,
                System.Text.Json.JsonSerializer.Serialize(new SyncConfig(true, "A", [ab, other])));
            Save(bc);
            check(SyncConfig.Load(directory.FullName).Enabled, "separate configured pair keys");
            Save(bc with { Secret = ab.Secret.TrimEnd('=').Replace('/', '_').Replace('+', '-') });
            check(!SyncConfig.Load(directory.FullName).Enabled, "base64 aliases must not allow shared pair keys");
            File.WriteAllText(file,"{");
            check(SyncConfig.Load(directory.FullName) is { Enabled: false, Broken: true },"invalid configuration disables only sync");
            var folder = Directory.CreateDirectory(Path.Combine(directory.FullName,"sync"));
            var known = Path.Combine(folder.FullName, c.ToString("N") + ".json");
            File.WriteAllText(known, "{}");
            var blind = new SyncStore(directory.FullName);
            check(blind.Unavailable(c) && !blind.Unavailable(a), "an unreadable configuration does not pass for an account without links");
            File.WriteAllText(file, "{\"Enabled\":false}");
            check(SyncConfig.Load(directory.FullName) is { Enabled: false, Broken: false } && !new SyncStore(directory.FullName).Unavailable(c),
                "turning sync off is not an error");
            File.Delete(known);
            Save(bc);
            var damaged = Path.Combine(folder.FullName, a.ToString("N") + ".json");
            File.WriteAllText(damaged,"{");
            var store = new SyncStore(directory.FullName);
            check(store.Unavailable(a) && !store.Unavailable(b), "isolated corrupt account");
            check(store.Damaged && !new SyncStore(Path.Combine(directory.FullName, "none")).Damaged,
                "peers are told to wait instead of dropping a link that may be in the unreadable file");
            var rejected = false;
            try { store.Update(a, account => ++account.Revision); }
            catch (InvalidOperationException) { rejected=true; }
            check(rejected && File.ReadAllText(damaged)=="{" && store.Update(b, account => ++account.Revision)==1,
                "never overwrite a corrupt account or block its peers");
            var healthy = Path.Combine(folder.FullName, b.ToString("N") + ".json");
            File.SetLastWriteTimeUtc(healthy, DateTime.UnixEpoch);
            store.Update(b, _ => false);
            check(File.GetLastWriteTimeUtc(healthy) == DateTime.UnixEpoch, "no-op does not rewrite account file");
            store.Update(b, acc => acc.LastSync = t);
            check(File.GetLastWriteTimeUtc(healthy) == DateTime.UnixEpoch && store.Read(b, acc => acc.LastSync) == t,
                "idle inspection keeps live status without disk churn");
            for (var i = 0; i < 50; i++) store.Progress(b, acc => { acc.Revision++; return true; });
            check(File.GetLastWriteTimeUtc(healthy) == DateTime.UnixEpoch && store.Read(b, acc => acc.Revision) == 51,
                "progress ticks coalesce before disk flush");
            store.Flush();
            check(new SyncStore(directory.FullName).Read(b, acc => acc.Revision) == 51, "flush persists latest playback tick");
            StoreIsolation(store, folder.FullName, b, check);
            var busy = Guid.NewGuid();
            var busyFile = Path.Combine(folder.FullName, busy.ToString("N") + ".json");
            store.Update(busy, acc => acc.Revision = 1);
            Thread.Sleep(1100);
            store.Record(busy, acc => { acc.Revision++; return true; });
            var stored = File.ReadAllText(busyFile);
            check(stored.Contains("\"Revision\":2,"), "a single change is saved at once");
            for (var i = 0; i < 500; i++) store.Record(busy, acc => { acc.Revision++; return true; });
            check(store.Read(busy, acc => acc.Revision) == 502 && !File.ReadAllText(busyFile).Contains("\"Revision\":502,"),
                "marking a whole series does not rewrite the account for each episode");
            store.Flush();
            check(new SyncStore(directory.FullName).Read(busy, acc => acc.Revision) == 502, "the next flush saves the rest");
            // A player says where it is every few seconds. Only that waits for its turn to be saved.
            var playing = Guid.NewGuid();
            var hour = TimeSpan.FromHours(1);
            long OnDisk() => new SyncStore(directory.FullName).Read(playing, acc => acc.Revision);
            void Tick() => store.Progress(playing, acc => { acc.Revision++; return true; });
            store.Update(playing, acc => acc.Revision = 1);
            var changes = store.Changes(playing);
            Tick();
            store.Flush(null, hour);
            store.Update(playing, _ => false);
            check(OnDisk() == 1 && store.Read(playing, acc => acc.Revision) == 2,
                "what a player says on the way waits for its flush, also when a poll that changes nothing saves the account");
            check(store.Changes(playing) == changes + 1, "the account has changed once, saved or not");
            Thread.Sleep(60);
            store.Flush(null, TimeSpan.FromMilliseconds(50));
            check(OnDisk() == 2 && store.Changes(playing) == changes + 1, "it is saved once the account has gone that long without being saved");
            Tick();
            store.Record(playing, acc => { acc.Revision++; return true; });
            store.Flush(null, hour);
            check(OnDisk() == 4, "the start, the end or a mark are saved by the next flush, with what was played before them");
            Tick();
            var full = Directory.CreateDirectory(Path.Combine(folder.FullName, playing.ToString("N") + ".json.tmp"));
            store.Keep(playing, acc => { acc.Revision++; return true; });
            full.Delete();
            check(OnDisk() == 4, "the disk was full");
            store.Flush(null, hour);
            check(OnDisk() == 6, "what could not be saved does not wait either");
            Tick();
            store.Update(playing, acc => acc.PolicyRevision++);
            check(OnDisk() == 7, "any other change saves the playback with it");
            Tick();
            store.Flush();
            check(OnDisk() == 8 && store.Changes(playing) == changes + 8, "and the last flush saves everything");
            var asked = DateTimeOffset.UtcNow.AddDays(1);
            store.Checked(playing, asked);
            check(store.Read(playing, acc => acc.LastSync) == asked && store.Changes(playing) == changes + 8
                && new SyncStore(directory.FullName).Read(playing, acc => acc.LastSync) != asked, "a poll with nothing to do leaves its date, only in memory");
        }
        finally { directory.Delete(recursive: true); }
    }

    private static void Undecided(Action<bool, string> check, MediaKey movie)
    {
        var now = DateTimeOffset.UtcNow;
        var (here, there, third) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var mine = ProgressPoint.New(here, 1, movie, 10000000000, false, now, []);
        var theirs = ProgressPoint.New(there, 1, movie, 0, true, now, []);
        var account = new SyncAccount { Node = here, Conflicts = [new(Guid.NewGuid(), "Film", [mine, theirs])] };
        SyncFrame Seen(string[] offline, Guid[] nodes, params ProgressPoint[] points) => new(nodes, points, offline);
        check(account.Recall(Seen(["B"], [here], mine)).Points.SequenceEqual([mine, theirs]),
            "a conflict stays while the server with the other option does not answer");
        check(account.Recall(Seen([], [here], mine)).Points.SequenceEqual([mine]) &&
            account.Recall(Seen(["C"], [here, there], mine)).Points.SequenceEqual([mine]),
            "an option that its own server no longer offers is forgotten");
        var decided = ProgressPoint.Decide(third, 1, theirs, [mine, theirs]);
        check(ProgressPoint.Heads(account.Recall(Seen(["B"], [here, third], mine, decided)).Points).SequenceEqual([decided]),
            "a decision made on another server still closes the conflict");
        var item = new CompatItem(Guid.NewGuid(), movie, 0, false, DateTimeOffset.UnixEpoch);
        var plain = new CompatAccount { Mode = "Merge", Rules = new() };
        // The user chose an old position here. A connection for new activity does not take it, nor what it replaced.
        var (decider, played) = (Guid.NewGuid(), ProgressPoint.New(Guid.NewGuid(), 2, movie, 12000000000, false, DateTimeOffset.UtcNow, []));
        var before = ProgressPoint.New(decider, 1, movie, 30000000000, false, DateTimeOffset.UtcNow.AddDays(-9), [], historical: true);
        var picked = ProgressPoint.Decide(decider, 2, before, [before, played]);
        var recent = new CompatAccount { Mode = "Future", Since = DateTimeOffset.UtcNow.AddHours(-1) };
        var blank = new CompatItem(Guid.NewGuid(), movie, 0, false, DateTimeOffset.UnixEpoch);
        check(picked.Historical && CompatHub.SelectWrites(recent, [blank], new([decider, played.Origin], [played], [])).Jobs.Single().Item2 == played
            && CompatHub.SelectWrites(recent, [blank], new([decider, played.Origin], [picked, played], [])).Jobs.Count == 0,
            "a position that the user rejected is not written on a plain Jellyfin");
        check(CompatHub.SelectWrites(plain, [item], Seen([], [here], mine), new()).Jobs.Count == 1 &&
            CompatHub.SelectWrites(plain, [item], Seen([], [here], mine), account) is { Jobs.Count: 0, Conflicts: 1 },
            "a title waiting for a decision is not written on a plain Jellyfin");
    }

    // The film is stopped on another server and resumed here before its last moments arrive.
    private static void Continued(Action<bool, string> check, MediaKey movie)
    {
        var (item, there, now) = (Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var known = ProgressPoint.New(there, 1, movie, 24000000000, false, now, []);
        var stopped = ProgressPoint.New(there, 3, movie, 24200000000, false, now, [known]);
        SyncAccount Here(ProgressPoint other)
        {
            var account = new SyncAccount();
            account.Accept(item, known);
            account.Observe(item, movie, new(false, 24100000000, now), LocalChange.Playback);
            var mine = account.Local[item];
            check(ProgressPoint.Heads([mine, other]).Length == 2, "nothing is assumed about an event that has not arrived");
            account.Conflicts.Add(new(item, "Film", [mine, other]));
            return account;
        }
        bool Follows(ProgressPoint other, LocalPlayback state, LocalChange change)
        {
            var account = Here(other);
            account.Observe(item, movie, state, change);
            return account.Local[item].Dominates(other);
        }
        check(Follows(stopped, new(false, 24300000000, now), LocalChange.Playback) && Follows(stopped, new(true, 0, now), LocalChange.Playback),
            "playing on past the point where another server stopped continues it");
        check(!Follows(stopped, new(false, 24150000000, now), LocalChange.Playback), "playback that is still behind keeps the question");
        // The other server is off, so its event does not come back until later.
        var alone = Here(stopped);
        alone.Observe(item, movie, new(false, 24150000000, now), LocalChange.Playback);
        check(alone.Conflicts.Single() is var open && open.Options.Select(p => p.Id).ToHashSet().SetEquals([alone.Local[item].Id, stopped.Id]),
            "a question that playback has not settled yet stays open with the new position");
        alone.Observe(item, movie, new(true, 0, now), LocalChange.Playback);
        check(alone.Conflicts.Count == 0 && alone.Local[item].Dominates(stopped), "finishing the title settles it even if the other server is off");
        var agreed = Here(ProgressPoint.New(there, 3, movie, 0, true, now, [known]));
        agreed.Observe(item, movie, new(true, 0, now), LocalChange.Mark);
        check(agreed.Conflicts.Count == 0, "the same state on both sides leaves nothing to ask");
        check(!Follows(stopped, new(false, 24300000000, now), LocalChange.Edit) && !Follows(stopped, new(true, 0, now), LocalChange.Mark),
            "only playback continues it, not an edit");
        var finished = ProgressPoint.New(there, 3, movie, 0, true, now, [known]);
        var cleared = ProgressPoint.New(there, 3, movie, 0, false, now, [known]) with { ClearedCategory = 2 };
        check(!Follows(finished, new(false, 24300000000, now), LocalChange.Playback) && !Follows(cleared, new(false, 24300000000, now), LocalChange.Playback),
            "progress does not replace a watched mark or a removal");
        var remote = new CompatAccount { Mode = "Merge", Rules = new(Receive: 15) };
        remote.Observe([new(item, movie, 24100000000, false, now)], false);
        var away = remote.Points().Single();
        remote.LastSync = now.AddMinutes(-5);
        SyncConflict[] asked = [new(item, "Film", [away, stopped])];
        foreach (var (at, initial) in new[] { (now.AddYears(-2), true), (now, true), (now.AddYears(-2), false) })
        {
            var old = new CompatAccount { Mode = "Merge", Rules = new(Receive: 15), LastSync = remote.LastSync };
            if (!initial) old.Observe([new(item, movie, 24100000000, false, at)], false);
            old.Observe([new(item, movie, 0, true, at)], initial, asked);
            check(!old.Points().Single().Dominates(stopped), "an old mark there, or one made by hand, does not settle what other servers ask");
        }
        remote.Observe([new(item, movie, 24150000000, false, now)], false, asked);
        check(!remote.Points().Single().Dominates(stopped), "a server without the plugin that is still behind keeps the question");
        remote.Observe([new(item, movie, 24300000000, false, now)], false, asked);
        check(remote.Points().Single() is var more && more.Dominates(stopped) && more.Dominates(away), "it also continues what another server stopped");
    }

    // A server that does not answer cannot repeat its option, so changing a permission must not forget it.
    private static void Reconsidered(Action<bool, string> check, MediaKey movie)
    {
        var (item, other, now) = (Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var (b, c) = (Guid.NewGuid(), Guid.NewGuid());
        ProgressPoint At(Guid node, long position) => ProgressPoint.New(node, 1, movie, position, false, now, []);
        SyncLink Link(string name, Guid node) => new(Guid.NewGuid(), name, "t", node, now, []);
        SyncAccount Asked()
        {
            var a = new SyncAccount { Links = [Link("B", b), Link("C", c)] };
            a.Local[item] = At(a.Node, 24000000000);
            a.Conflicts = [new(item, "Film", [a.Local[item], At(c, 30000000000)]), new(other, "Other", [At(b, 9000000000), At(c, 12000000000)])];
            return a;
        }
        var account = Asked();
        account.Reconsider(p => p.Origin != b);
        check(account.Conflicts.Count == 2 && account.Conflicts[1].Options.Single().Origin == c
            && account.Recall(new([b], [], [new("C")])).Points.Count(p => p.Origin == c) == 2, "changing one link does not close what another server still asks");
        account.Reconsider(p => p.Origin != c);
        check(account.Conflicts.Count == 0, "what no server may ask any more is closed");
        account = Asked();
        account.Links.RemoveAt(1);
        account.Reconsider(p => p.Origin != c);
        check(account.Conflicts.Count == 1 && account.Conflicts[0].Options.Single().Origin == b, "a closed link takes its options with it");
        account.Links.Clear();
        account.Reconsider(_ => true);
        check(account.Conflicts.Count == 0, "nothing is asked without links");
    }

    // What the user kept on this server is private until they choose it for the others.
    private static void Kept(Action<bool, string> check, MediaKey movie)
    {
        var (item, now) = (Guid.NewGuid(), DateTimeOffset.UtcNow);
        var a = new SyncAccount();
        var (other, seen) = (Guid.NewGuid(), now.AddDays(-3));
        var theirs = ProgressPoint.New(other, 1, movie, 9000000000, false, now, []);
        a.KeepLocal(new(item, "Film", [theirs], new(false, 24000000000, seen)), movie, item);
        var kept = a.Applied[item];
        check(kept is { MayForward: false, Services: 0, Historical: true } && !kept.AllowedAfter(now.AddDays(-30)), "a state kept here is private");
        var next = ProgressPoint.New(other, 2, movie, 12000000000, false, now, [theirs]);
        var shared = ProgressPoint.Decide(a.Node, ++a.Revision, kept, [kept, next]);
        var passed = new LinkRules().Inbound(new([a.Node], [shared], []));
        check(shared.Valid() && shared.Dominates(next) && shared.Dominates(kept) && shared.Position == 24000000000 && shared.AllowedAfter(now.AddMinutes(-1))
            && new LinkRules().Outbound(passed, Guid.NewGuid()).Points.Length == 1, "choosing it for the linked accounts reaches also those behind another server");
        check(shared.PlayedAt == seen && shared.Services == 0, "it keeps its own date and is not a new view for the services");
        var again = ProgressPoint.Decide(a.Node, ++a.Revision, shared, [shared]);
        check(again.MayForward && again.PlayedAt == seen && again.Valid(), "and it can be chosen again");
        var forwarded = ProgressPoint.Decide(Guid.NewGuid(), 1, kept, [kept]);
        check(!forwarded.MayForward, "a private event of another server stays private");
    }

    private sealed class Library(string name, bool secret, params string[] folders)
    {
        internal string Name = name;
        internal bool Secret = secret;
        internal readonly HashSet<string> Folders = [.. folders];
    }

    // Every short sequence of what an administrator can do with the libraries, while a user excludes the first one.
    // P is its folder. Jellyfin keeps a renamed library in memory until it restarts or another one takes its name.
    private static void Administered(Action<bool, string> check)
    {
        const int steps = 5, actions = 10;
        var ids = new[] { "m", "f", "x", "y", "z" }.ToDictionary(n => n, _ => Guid.NewGuid());
        string leaked = "", extended = "", lost = "";
        for (var code = 0; code < (int)Math.Pow(actions, steps) * 4; code++)
        {
            var (ghosts, polled) = ((code & 1) != 0, (code & 2) != 0);
            var disk = new List<Library> { new("m", true, "P"), new("f", false, "F") };
            var memory = new Dictionary<Guid, HashSet<string>>();
            void Load() { memory.Clear(); foreach (var l in disk) memory[ids[l.Name]] = [.. l.Folders]; }
            Guid[] rules = [ids["m"]];
            var map = new LibraryMap(new LibraryMap.Saved([], []));
            void Poll() => map.Update(disk.Select(l => (ids[l.Name], l.Folders.Select(f => "/" + f).ToArray())), rules, follow => rules = follow(rules));
            bool Excluded(string folder) => map.Excludes(rules, memory.Where(l => l.Value.Contains(folder)).Select(l => l.Key), "/" + folder + "/a.mkv");
            void Show(Library l) => memory[ids[l.Name]] = [.. l.Folders];
            Load();
            Poll();
            var did = "";
            // What has been in an excluded library stays excluded.
            var tainted = false;
            string[] deleted = [];
            for (int step = 0, rest = code / 4; step < steps; step++, rest /= actions)
            {
                var secret = disk.Find(l => l.Secret);
                var films = disk.Find(l => l.Folders.Contains("F"))!;
                var free = ids.Keys.First(n => disk.All(l => l.Name != n));
                bool Unused(string folder) => disk.All(l => !l.Folders.Contains(folder));
                void Rename(Library l) { if (!ghosts) memory.Remove(ids[l.Name]); l.Name = free; Show(l); }
                void Add(Library l) { disk.Add(l); Show(l); }
                void Extend(Library l, string folder) { l.Folders.Add(folder); Show(l); }
                switch (rest % actions)
                {
                    case 0 when secret != null: Rename(secret); did += "rename-secret "; break;
                    case 1: Rename(films); did += "rename-films "; break;
                    // With the name of the excluded one and without its folders elsewhere, it may be the same one on another disk.
                    case 2 when Unused("G"): Add(new(free, rules.Contains(ids[free]) && deleted.All(Unused), "G")); did += "create-G "; break;
                    case 3 when secret != null: memory.Remove(ids[secret.Name]); disk.Remove(secret); deleted = [.. secret.Folders]; did += "delete-secret "; break;
                    case 4 when Unused("P"): Extend(films, "P"); did += "P-to-films "; break;
                    case 5 when secret != null && Unused("E"): Extend(secret, "E"); did += "E-to-secret "; break;
                    case 6: Load(); map = new(map.Current); did += "restart "; break;
                    case 7 when Unused("P"): Add(new(free, true, "P")); did += "create-P "; break;
                    case 8 when secret?.Folders.Count > 1 && secret.Folders.Remove("P"): Show(secret); Extend(films, "P"); did += "P-from-secret-to-films "; break;
                    case 9 when secret != null && Unused("Q"): secret.Folders.Clear(); Extend(secret, "Q"); did += "secret-to-another-disk "; break;
                    default: step = steps; continue;
                }
                tainted |= disk.Any(l => l.Secret && l.Folders.Contains("G"));
                if (!Excluded("P") && !Unused("P")) leaked = did;
                if (polled || rest % actions == 6) Poll();
                if (!Excluded("P") && !Unused("P")) leaked = did;
            }
            Load();
            map = new(map.Current);
            if (!Excluded("P") && !Unused2("P")) leaked = did;
            Poll();
            if (!Excluded("P") && !Unused2("P")) leaked = did;
            bool Unused2(string folder) => disk.All(l => !l.Folders.Contains(folder));
            if (!polled) continue;
            if (Excluded("F") || (!tainted && !Unused2("G") && Excluded("G"))) extended = did;
            if (disk.Find(l => l.Secret) is { } still && !did.Contains("delete-secret") && still.Folders.Any(f => !Excluded(f))) lost = did;
        }
        check(leaked == "", "nothing that an administrator does with the libraries shares an excluded folder: " + leaked);
        check(extended == "", "an exclusion does not pass to other libraries: " + extended);
        check(lost == "", "an excluded library stays whole when it is renamed: " + lost);
    }

    // The known event was in another file than the one that stands for the title now.
    private static void Behind(Action<bool, string> check, MediaKey movie)
    {
        var (from, to, file, now) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        LocalPlayback State(long position, DateTimeOffset? at, bool played = false) => new(played, position, at);
        var (minute, old) = (TimeSpan.TicksPerMinute, now.AddDays(-9));
        SyncAccount Moved(long shown = 0, Action<SyncAccount>? first = null)
        {
            var a = new SyncAccount();
            a.Accept(from, ProgressPoint.New(Guid.NewGuid(), 1, movie, 40 * minute, false, now, []));
            first?.Invoke(a);
            check(a.Move(from, to, shown, to) && a.Known(to)?.Position == 40 * minute, "what is known passes to the new file, whatever it has");
            return a;
        }
        bool Edit(SyncAccount a, LocalPlayback state) => a.Observe(to, movie, state, LocalChange.Edit) && a.Known(to)!.Value == state.Value;
        check(!Edit(Moved(), State(0, null)) && !Edit(Moved(30 * minute), State(30 * minute, old)) && !Edit(Moved(30 * minute), State(30 * minute, null)), "rating the new file changes nothing");
        check(Edit(Moved(30 * minute), State(35 * minute, now.AddMinutes(1))) && Edit(Moved(), State(0, old, played: true)), "but what is set in it counts");
        // Another event is known now, so this file is not behind.
        var decided = Moved(30 * minute);
        decided.KeepLocal(new(to, "Film", [decided.Known(to)!], State(30 * minute, now)), movie, to);
        check(Edit(decided, State(20 * minute, old)), "a decision is about the file that there is");
        decided = Moved(30 * minute);
        decided.KeepLocal(new(to, "Film", [decided.Known(to)!], State(30 * minute, now)), movie, file);
        check(!Edit(decided, State(20 * minute, old)), "or about another version, when it has what the user kept");
        // Whatever leaves an empty file empty.
        foreach (var change in new[] { LocalChange.Playback, LocalChange.Import, LocalChange.Mark })
        {
            var a = Moved();
            check(a.Observe(to, movie, State(0, now), change) == (change == LocalChange.Mark) && a.Expected(to) == (change == LocalChange.Mark ? 0 : 40 * minute),
                "only removing the mark empties a title that has another file, " + change);
        }
        // Its identification is another one now.
        check(!Moved().IsBehind(to, movie with { Ids = new() { ["Imdb"] = "tt7654321" } }, State(0, null), to) && Moved().IsBehind(to, movie, State(0, null), to), "nothing is known about another title");
        check(!Moved().IsBehind(to, movie, State(0, null), to, id => id == from) && Moved().IsBehind(to, movie, State(0, null), to, id => id == to), "while the file that was played is one of the title, somebody has emptied it");
        check(Moved().IsBehind(to, movie, State(20 * minute, old), to, id => id == from) && !Moved().IsBehind(to, movie, State(20 * minute, old), from, id => id == from)
            && !Moved().IsBehind(to, movie, State(20 * minute, DateTimeOffset.UtcNow.AddMinutes(1)), to, id => id == from), "but older progress in another one is from before");
        // A file was emptied, and the title shows what another one has.
        foreach (var (known, shown) in new[] { (true, true), (true, false), (false, true), (false, false) })
        {
            var a = new SyncAccount();
            a.Accept(to, ProgressPoint.New(Guid.NewGuid(), 1, movie, known ? 0 : 40 * minute, known, now, []));
            check(!a.Leave(to, from, shown, to) && !a.IsRestarted(to) && !a.HasLost(to), $"nothing was known in the file that was emptied, {known} {shown}");
            check(a.Leave(to, to, shown, from) && a.IsRestarted(to) == !(known && shown) && a.HasLost(to, _ => false) == (known && shown),
                $"only the mark that was known is in the other file now, {known} {shown}");
        }
        // The title gets another ID while the file that had the known event is still one of its files.
        foreach (var (restarted, other) in new[] { (true, true), (true, false), (false, true) })
        {
            var (a, holder) = (new SyncAccount(), Guid.NewGuid());
            a.Accept(from, ProgressPoint.New(Guid.NewGuid(), 1, movie, 40 * minute, false, now, []));
            a.Files[from] = new(a.Known(from)!.Id, holder);
            if (restarted) check(a.Restart(from, holder), "it is started again");
            a.Imported[from] = 10 * minute;
            check(a.Move(from, to, -1, other ? file : holder, id => id == holder) && a.IsRestarted(to) == (restarted && other)
                && a.Files.Single() is { } left && left.Key == to && left.Value.File == holder && a.Imported.Count == 0,
                $"it is still started again only if another file shows the title, {restarted} {other}");
        }
        // An import counts while the title shows it.
        foreach (var shown in new[] { -1, 0, 20 * minute })
        {
            var a = new SyncAccount();
            a.Accept(from, ProgressPoint.New(Guid.NewGuid(), 1, movie, 40 * minute, false, now, []));
            check(a.Restart(from), "it is started again");
            a.Imported[from] = a.Baseline[from] = -1;
            check(a.Move(from, to, shown, to) && a.Imported.ContainsKey(to) == (shown == -1) && a.Baseline.ContainsKey(to) == (shown == -1) && a.Expected(to) == (shown == -1 ? -1 : shown == 0 ? 0 : 40 * minute),
                $"an import is over when the title that gets another ID does not show it, {shown}");
        }
        var linked = new SyncAccount();
        linked.Baseline[from] = 10 * minute;
        check(linked.Move(from, to, 20 * minute, to) && linked.Baseline.GetValueOrDefault(to) == 20 * minute && linked.Imported.Count == 0, "without a known event, it is what the title had before the link");
        // The clock of the server where the user chose may be behind, or what was chosen is older than the choice.
        foreach (var dates in new (int Choice, int Event)[] { (5, 0), (0, 5) })
        {
            var a = Moved();
            var known = a.Known(to)!;
            a.Accept(to, known with { At = old.AddMinutes(dates.Choice), DecisionOrigin = known.Origin, Chosen = new(Guid.NewGuid(), known.Origin, 1, old.AddMinutes(dates.Event)) });
            check(a.IsBehind(to, movie, State(20 * minute, old.AddMinutes(4)), from) && !a.IsBehind(to, movie, State(20 * minute, old.AddMinutes(6)), from), $"progress from before a choice, or from before what was chosen, {dates}");
        }
        check(Moved(30 * minute).Observe(to, movie with { Ids = new() { ["Imdb"] = "tt7654321" } }, State(30 * minute, now.AddHours(-1)), LocalChange.Edit), "so what is set in it counts");
        // The user chooses what the others have, which is written in the file that there is.
        var chosen = Moved(30 * minute);
        chosen.Choose(new(to, "Film", [chosen.Known(to)!], null), chosen.Known(to)!);
        check(Edit(chosen, State(0, old)), "a choice is about the file that there is");
        // An import had emptied it before.
        foreach (var change in new[] { LocalChange.Playback, LocalChange.Import, LocalChange.Edit, LocalChange.Start })
        {
            var a = Moved();
            a.Import(to, 0);
            check(!a.Observe(to, movie, State(0, now), change) && a.Imported[to] == 0, "a title that an import has emptied stays so, " + change);
        }
        var merged = new SyncAccount();
        merged.Resume(merged with { }, true, [(from, movie, State(40 * minute, old), file)]);
        check(merged.Local.Count == 1 && !merged.Observe(from, movie, State(30 * minute, old.AddDays(-1)), LocalChange.Edit, from), "history knows its file too");
        // It becomes an event of this account, because its server has lost it.
        var taken = Moved(30 * minute);
        var origin = taken.Known(to)!.Origin;
        check(taken.Reclaim(new Dictionary<Guid, SyncClaim> { [origin] = new(0, []) }) && taken.Local.ContainsKey(to) && !Edit(taken, State(30 * minute, old)), "also after taking over the event");
        // It was played in another version, which is the one that stands for the title later.
        var version = new SyncAccount();
        version.Observe(from, movie, State(40 * minute, now), LocalChange.Playback, file);
        check(!version.Observe(from, movie, State(30 * minute, old), LocalChange.Edit) && version.Move(from, file, 40 * minute, file)
            && version.Observe(file, movie, State(35 * minute, old), LocalChange.Edit, file), "the file that was played is not behind");
        // That version is still there, and another file stands for the title now.
        version = new();
        version.Observe(from, movie, State(40 * minute, now), LocalChange.Playback, file);
        check(version.Move(from, to, 30 * minute, to) && version.Files.Single() is var (moved, played) && moved == to && played.File == file, "the file that was played is remembered when another one is replaced");
        version.Observe(to, movie, State(50 * minute, now), LocalChange.Playback, to);
        check(version.Files.Count == 0 && !version.IsBehind(to, movie, State(0, null), to), "nothing has to be remembered about what is played in the main file");
        // A better file stands for the title, and the one that was played is another version of it. Then it is deleted.
        foreach (var shown in new[] { 40, 0 })
        {
            var a = new SyncAccount();
            a.Observe(from, movie, State(40 * minute, now), LocalChange.Playback);
            check(a.Move(from, to, 40 * minute, from) && !Edit(a, State(0, null)) && a.Move(to, file, shown * minute, file)
                && a.Observe(file, movie, State(0, null), LocalChange.Edit, file) == (shown == 40),
                $"the file that was played stays known, {shown} in the last one");
        }
        // What was only about the file that is gone.
        foreach (var how in new[] { "restarted", "imported", "baseline" })
        {
            var a = Moved(30 * minute, a =>
            {
                if (how == "restarted") a.Observe(from, movie, State(0, now), LocalChange.Playback);
                else if (how == "imported") a.Observe(from, movie, State(0, now, played: true), LocalChange.Import);
                else a.Baseline[from] = -1;
            });
            check(a.Expected(to) == 40 * minute && Edit(a, State(0, now, played: true)), "nothing else is left of the file that is gone: " + how);
        }
        foreach (var import in new[] { false, true })
        {
            var a = new SyncAccount();
            a.Observe(from, movie, State(40 * minute, old), import ? LocalChange.Import : LocalChange.Start);
            check(a.Move(from, to, 30 * minute, to) && !a.Observe(to, movie, State(30 * minute, old), LocalChange.Edit) && a.Local.Count == 0 && a.Expected(to) == 30 * minute,
                "what the new file had is no activity either, import " + import);
        }
    }

    // Jellyfin changes the ID of a library when it is renamed, and of a title when its file has another name.
    private static void Renamed(Action<bool, string> check, MediaKey movie)
    {
        var folder = Directory.CreateTempSubdirectory("jellyfin-libraries-").FullName;
        try
        {
            var file = Path.Combine(folder, "libraries.json");
            var (secret, films, renamed, unknown) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var map = new LibraryMap(file);
            Guid[] Follow(Guid[] ids, params (Guid, string[])[] libraries)
            {
                map.Update(libraries, ids, follow => ids = follow(ids));
                return ids;
            }
            bool Covers(Guid id, string? path) => map.Excludes([id], [], path);
            Follow([], (secret, ["/media/private", "/more/private/"]), (films, ["/media/films"]));
            check(!File.ReadAllText(file).Contains("media"), "the folders of a library are not stored in clear");
            map = new LibraryMap(file);
            check(Covers(secret, "/media/private/Film (2020)/film.mkv") && Covers(secret, "/more/private/film.mkv") &&
                !Covers(secret, "/media/films/film.mkv") && !Covers(secret, "/media/private films/film.mkv") && !Covers(secret, null) &&
                !Covers(unknown, "/media/private/film.mkv") && !map.Excludes([], [secret], "/media/private/film.mkv") &&
                map.Excludes([unknown], [films, unknown], "/media/films/film.mkv"), "a file is recognized by its library or by its folder");
            check(Follow([secret], (secret, []), (films, ["/media/films"])).Any(id => Covers(id, "/media/private/film.mkv")), "a library left without folders stays excluded");
            check(Follow([films], (secret, ["/media/private"]), (films, ["/media/films"]), (unknown, ["/media/films", "/media/other"])).SequenceEqual([films])
                && Follow([films], (secret, ["/media/private"]), (unknown, ["/media/films", "/media/other"])).SequenceEqual([films]),
                "an exclusion does not extend to a library that shares a folder");
            check(Follow([secret, films], (renamed, ["/media/private"]), (films, ["/media/films"])).SequenceEqual([renamed, films]),
                "a renamed library keeps its exclusion with its new ID");
            var rules = new LinkRules(Exclude: [secret, films]);
            var link = new SyncLink(Guid.NewGuid(), "B", "t", Guid.NewGuid(), DateTimeOffset.UtcNow, [], Rules: rules);
            var account = new SyncAccount { Links = [link], Invites = [new("C", "code", "Future", DateTimeOffset.UtcNow, Rules: rules)],
                Drafts = [new(link.Id, "B", "t", link.Other, "Future", "", "", DateTimeOffset.UtcNow, rules, Prepared: link)],
                Jellyfin = [new() { Rules = rules }], Providers = [new() { Provider = 1, Exclude = [secret] }] };
            check(account.Excluded().SequenceEqual([secret, films]), "every exclusion of the account is checked");
            account.Exclude(ids => [.. ids.Select(id => id == secret ? renamed : id)]);
            check(account.Excluded().ToHashSet().SetEquals([renamed, films]) && account.Links[0].Policy.Exclude!.Length == 2
                && account.Links[0] with { Rules = null } == link with { Rules = null }, "every exclusion follows the library and the rest does not change");
            var before = File.ReadAllText(file);
            try { map.Update([(secret, ["/media/private"]), (films, ["/media/films"])], [renamed], _ => throw new IOException()); }
            catch (IOException) { }
            check(File.ReadAllText(file) == before && Follow([renamed], (secret, ["/media/private"]), (films, ["/media/films"])).SequenceEqual([secret]),
                "a change that could not be saved in the accounts is tried again");
            // The server stops after the account is saved and before the libraries are.
            (Guid, string[])[] taken = [(secret, ["/media/films"]), (films, ["/media/private", "/media/other"])];
            Guid[] kept = [], again = [];
            try { map.Update(taken, [secret], follow => { kept = follow([secret]); throw new IOException(); }); }
            catch (IOException) { }
            map = new LibraryMap(file);
            check(map.Excludes(kept, [], "/media/private/film.mkv") && !kept.Contains(secret), "a saved exclusion is never ahead of the folders");
            map.Update(taken, [secret, .. kept], follow => again = follow([secret, .. kept]));
            check(again.SequenceEqual(kept) && map.Excludes(again, [films], "/media/private/film.mkv") && !map.Excludes(again, [secret], "/media/films/film.mkv"),
                "trying it again does not add another exclusion");
            // An antivirus or a copy may have the file open while Jellyfin starts.
            var text = File.ReadAllText(file);
            using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                map = new LibraryMap(file);
                var stopped = 0;
                foreach (var use in new Action[] { () => Covers(kept[0], "/media/private/film.mkv"), () => Follow([], (films, ["/media/films"])) })
                    try { use(); }
                    catch (IOException) { stopped++; }
                check(stopped == 2, "libraries that cannot be read are not taken for new ones");
            }
            check(map.Excludes(kept, [], "/media/private/film.mkv") && File.ReadAllText(file) == text, "and they are read later");
            File.WriteAllText(file, "{\"Folders\":{\"" + secret + "\":null},\"Absent\":[]}");
            map = new LibraryMap(file);
            check(Follow([secret], (secret, ["/media/private"])).SequenceEqual([secret]) && Covers(secret, "/media/private/a.mkv"), "a damaged file is filled again");
        }
        finally { Directory.Delete(folder, true); }

        var (old, item, now) = (Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var there = ProgressPoint.New(Guid.NewGuid(), 1, movie, 0, true, now, []);
        var upgraded = new SyncAccount();
        upgraded.Accept(old, there);
        upgraded.Observe(old, movie, new(false, 0, now), LocalChange.Mark);
        upgraded.Conflicts.Add(new(old, "Film", [there]));
        var cleared = upgraded.Local[old];
        check(upgraded.Move(old, item, upgraded.Expected(old), item) && upgraded.Local[item] == cleared && upgraded.Conflicts.Single().Item == item
            && !upgraded.Recorded().Contains(old) && ProgressPoint.Heads([there, upgraded.Known(item, movie)!]).Single() == cleared,
            "a mark removed here does not come back when the file is replaced");
        upgraded.Local[old] = there;
        check(!upgraded.Move(old, item, upgraded.Expected(old), item) && upgraded.Local[item] == cleared && !upgraded.Move(Guid.NewGuid(), Guid.NewGuid(), 0, Guid.Empty),
            "a title that already has its own events keeps them");
        Behind(check, movie);
        // Jellyfin groups two files that this account knew as separate titles.
        var watched = ProgressPoint.New(upgraded.Node, 8, movie, 0, true, now, []);
        foreach (var main in new[] { "baseline", "import", "earlier event" })
        {
            var grouped = new SyncAccount { Node = upgraded.Node };
            grouped.Local[old] = watched;
            if (main == "baseline") grouped.Baseline[item] = 9000000000;
            else if (main == "import") grouped.Imported[item] = 9000000000;
            else grouped.Local[item] = ProgressPoint.New(upgraded.Node, 3, movie, 9000000000, false, now, []);
            check(!grouped.Movable(old, item, 9000000000) && grouped.Move(old, item, -1, item) && grouped.Known(item, movie) == watched && grouped.Expected(item) == -1
                && grouped.Recorded().SequenceEqual([item]) && !grouped.Movable(item, item, -1), "the later event passes to the main version, which had an " + main);
        }
        var rival = new SyncAccount { Node = upgraded.Node };
        rival.Local[old] = watched;
        rival.Applied[item] = there;
        check(!rival.Movable(old, item, -1), "an independent event of the main version is not replaced");
        rival.Applied.Remove(item);
        rival.Baseline[item] = 5;
        rival.Conflicts.Add(new(item, "Film", [there]));
        check(!rival.Movable(old, item, -1), "nor is a question about it");
        foreach (var origin in new[] { "imported", "before the link", "from a closed link" })
        {
            var plain = new SyncAccount();
            if (origin == "imported") plain.Observe(old, movie, new(true, 0, null), LocalChange.Import);
            else if (origin == "before the link") plain.Resume(new SyncAccount(), false, [(old, movie, new(true, 0, null), old)]);
            else { plain.Accept(old, there); plain.ForgetRemote(); }
            check(plain.Identities().Single() == (old, movie) && plain.Expected(old) == -1 && plain.Move(old, item, plain.Expected(old), item)
                && plain.Identities().Single() == (item, movie) && !plain.Observe(item, movie, new(true, 0, null), LocalChange.Edit) && plain.Local.Count == 0,
                "rating a title after its file was replaced is not a new view: " + origin);
        }
        var mixed = new SyncAccount();
        mixed.Accept(old, ProgressPoint.New(Guid.NewGuid(), 1, movie, 30000000000, false, now, []));
        mixed.Observe(old, movie, new(true, 0, null), LocalChange.Import);
        check(mixed.Expected(old) == -1 && mixed.Identities().Length == 1 && mixed.Move(old, item, mixed.Expected(old), item) && mixed.Expected(item) == -1
            && mixed.Applied[item].Position == 30000000000, "an import over a known event keeps both when the file is replaced");
        mixed.Observe(item, movie, new(false, 0, now), LocalChange.Playback);
        check(mixed.IsRestarted(item) && mixed.Expected(item) == 0 && mixed.Move(item, old, mixed.Expected(item), old) && mixed.IsRestarted(old), "a restarted title is empty and stays restarted");
        var history = new SyncAccount();
        history.Resume(new SyncAccount(), true, [(old, movie, new(true, 0, now), old), (item, movie, new(false, 0, null), item)]);
        check(history.Local.Count == 1 && history.Titles.Count == 0, "a title with an event does not store its identity twice");
        var remote = new CompatAccount { Mode = "Merge", Rules = new(Receive: 15) };
        remote.Observe([new(old, movie, 24000000000, false, now)], false);
        var first = remote.Points().Single();
        remote.Observe([new(item, movie, 24000000000, false, now)], false);
        check(remote.Points().Single().Id == first.Id && remote.Seen.Count == 1, "a replaced file on a server without the plugin is not new activity");
        remote.Observe([new(old, movie, 25000000000, false, now)], false);
        check(remote.Points().Single() is var next && next.Dominates(first), "and its next progress follows the known event");
        var (sent, cut) = (Guid.NewGuid(), Guid.NewGuid());
        var refused = new CompatAccount { Mode = "Merge", Rules = new(Receive: 15), LastSync = now };
        refused.Seen[old] = new(0, there);
        refused.Delivered[old] = there.Id;
        refused.Delivered[sent] = cut;
        refused.Observe([new(item, movie, 0, false, DateTimeOffset.UnixEpoch)], false);
        check(refused.Delivered.GetValueOrDefault(item) == there.Id && refused.Delivered[sent] == cut && !refused.Delivered.ContainsKey(old),
            "a mark removed on a server without the plugin is not sent again when the file is replaced");
        var emptied = new CompatAccount { Mode = "Merge", Rules = new(Receive: 15), LastSync = now };
        emptied.Seen[old] = new(-1, there);
        emptied.Delivered[old] = there.Id;
        emptied.Observe([new(item, movie, 0, false, DateTimeOffset.UnixEpoch)], false);
        check(!emptied.Delivered.ContainsKey(item), "a title that comes back without its state receives it again");
        var copies = new CompatAccount { Mode = "Merge", Rules = new(Receive: 15), Since = now.AddDays(-1) };
        CompatItem[] two = [new(old, movie, 0, true, now), new(item, movie, 0, false, DateTimeOffset.UnixEpoch)];
        copies.Observe(two, false);
        var seen = copies.Points().Single();
        copies.Observe(two[1..], false);
        copies.Observe(two, false);
        check(copies.Points().Single().Id == seen.Id, "another copy does not take the place of one that is unavailable for a while");
    }

    // Every short sequence of playback and polls between two servers, also while one of them does not answer.
    private static void Handovers(Action<bool, string> check, MediaKey movie)
    {
        var item = Guid.NewGuid();
        // As SyncLibrary.Inspect and Apply do for one title.
        static void Poll(SyncAccount me, SyncAccount other, Guid item, bool answers, long[] shown, int at)
        {
            var frame = me.Recall(new([me.Node, .. answers ? [other.Node] : Array.Empty<Guid>()],
                answers && other.Local.TryGetValue(item, out var theirs) ? [theirs] : [], answers ? [] : ["B"]));
            if (frame.Points.Length == 0) { me.Conflicts = []; return; }
            var current = me.Known(item, frame.Points[0].Media);
            var heads = ProgressPoint.Heads(current == null ? frame.Points : [.. frame.Points, current]);
            me.Conflicts = [];
            if (ProgressPoint.Agreed(heads, current) is not { } head) me.Conflicts = [new(item, "Film", heads)];
            else if (head.Id != current?.Id && answers) { me.Accept(item, head); shown[at] = head.Value; }
        }
        static SyncAccount Copy(SyncAccount a) =>
            System.Text.Json.JsonSerializer.Deserialize<SyncAccount>(System.Text.Json.JsonSerializer.Serialize(a))!;
        // 0-1 plays on for a moment, 2-3 polls, 4-5 polls without an answer.
        bool asked = false, settled = true, lost = false;
        for (var code = 0; code < Math.Pow(6, 6); code++)
        {
            SyncAccount[] both = [new(), new()];
            var shown = new long[2];
            var known = new bool[2];
            for (int step = 0, rest = code; step < 6; step++, rest /= 6)
            {
                var (kind, at) = (rest % 6 / 2, rest % 2);
                if (kind == 0)
                {
                    // Two servers never stop at exactly the same point on their own.
                    shown[at] += TimeSpan.TicksPerMinute + at * TimeSpan.TicksPerMillisecond;
                    both[at].Observe(item, movie, new(false, shown[at], DateTimeOffset.UtcNow), LocalChange.Playback);
                    (known[at], known[1 - at]) = (known[at], false);
                }
                else
                {
                    Poll(both[at], both[1 - at], item, kind == 1, shown, at);
                    if (kind == 1) known[at] = true;
                }
            }
            asked |= both.Any(a => a.Conflicts.Count > 0);
            foreach (var last in new[] { 0, 1 }.Where(i => known[i]))
            {
                // This server knows all that was played on the other one, which is now off, and the film ends here.
                var (here, there) = (Copy(both[last]),
                    Copy(both[1 - last]));
                var ends = new[] { shown[0], shown[1] };
                here.Observe(item, movie, new(false, ends[last] += TimeSpan.TicksPerSecond, DateTimeOffset.UtcNow), LocalChange.Playback);
                Poll(here, there, item, false, ends, last);
                here.Observe(item, movie, new(true, 0, DateTimeOffset.UtcNow), LocalChange.Playback);
                for (var i = 0; i < 2; i++) { Poll(there, here, item, true, ends, 1 - last); Poll(here, there, item, true, ends, last); }
                settled &= here.Conflicts.Count == 0 && there.Conflicts.Count == 0 && ends[1 - last] == -1;
            }
            // Whatever was played further on one side is still there or is asked about.
            var top = both.Max(a => a.Known(item, movie)?.Position ?? 0);
            for (var i = 0; i < 2; i++) { Poll(both[0], both[1], item, true, shown, 0); Poll(both[1], both[0], item, true, shown, 1); }
            lost |= both.Any(a => a.Conflicts.Count == 0 && (a.Known(item, movie)?.Position ?? 0) < top);
        }
        check(asked && settled, "finishing a film on a server that knew the other's progress never asks again");
        check(!lost, "no progress that was further on is dropped without asking");
    }

    // The identification of a watched film is corrected, or its file is replaced by another cut. The item keeps its ID.
    private static void Relabelled(Action<bool, string> check, MediaKey movie)
    {
        var (item, now) = (Guid.NewGuid(), DateTimeOffset.UtcNow);
        var right = movie with { Ids = new() { ["Tmdb"] = "999" } };
        SyncAccount Watched(DateTimeOffset at)
        {
            var account = new SyncAccount();
            account.Observe(item, movie, new(true, 0, at), LocalChange.Playback);
            return account;
        }
        var merged = Watched(now);
        merged.Resume(merged, true, [(item, right, new(true, 0, now), item)]);
        check(merged.Local[item] is { Played: true, Historical: true } shared && shared.Media.Compatible(right), "merging history shares it with its new identity");
        var again = Watched(now);
        again.Observe(item, right, new(true, 0, now), LocalChange.Start);
        again.Observe(item, right, new(true, 0, now), LocalChange.Playback);
        check(again.Local[item] is { Played: true, Historical: false } view && view.Media.Compatible(right), "watching it again shares it with its new identity");
        var rated = Watched(now);
        check(!rated.Observe(item, right, new(true, 0, now.AddDays(-2)), LocalChange.Edit) && rated.Local[item].Media.Compatible(movie),
            "rating it is not a new view");
    }

    private static void UnknownEdits(Action<bool, string> check, MediaKey movie)
    {
        foreach (var (date, shared) in new (DateTimeOffset?, bool)[] { (DateTimeOffset.UtcNow.AddYears(-3), false),
            (DateTimeOffset.UtcNow.AddMinutes(-5), true), (null, true) })
        {
            var account = new SyncAccount();
            account.Observe(Guid.NewGuid(), movie, new(true, 0, date), LocalChange.Edit);
            check(account.Local.Count == (shared ? 1 : 0), "an edit of an unknown title is activity unless it was played long ago");
        }
    }

    // Random sequences of what can happen to one title. Each step states what the account must know afterwards.
    private static void AccountHistory(Action<bool, string> check, MediaKey movie)
    {
        var random = new Random(20261222);
        var failures = new Dictionary<string, string>();
        for (var run = 0; run < 40000; run++)
        {
            var account = new SyncAccount();
            var item = Guid.NewGuid();
            long state = random.Next(3) switch { 0 => 0, 1 => -1, _ => 10000000000 }, before = 0, beforeImport = 0;
            var heldBefore = false;
            var peer = Guid.NewGuid();
            var peerCount = 0;
            var log = new List<string> { "start " + state };
            LocalPlayback Now() => new(state == -1, Math.Max(state, 0), DateTimeOffset.UtcNow.AddDays(-2));
            ProgressPoint? Known() => account.Applied.GetValueOrDefault(item) ?? account.Local.GetValueOrDefault(item);
            void Expect(bool ok, string rule) { if (!ok) failures.TryAdd(rule, string.Join(", ", log)); }
            // A title that appears after linking may bring an old state that the account does not know.
            var late = random.Next(4) == 0;
            if (late) log.Add("late");
            else if (random.Next(2) == 0) account.Track(item, movie, Now(), true);
            else if (state != 0) account.Baseline[item] = state;
            for (var step = 0; step < 6; step++)
            {
                before = state;
                var (known, revision) = (Known(), account.Revision);
                var action = random.Next(10);
                var settled = account.Imported.ContainsKey(item) || account.Baseline.ContainsKey(item);
                var held = account.Imported.ContainsKey(item);
                if (action is 1 or 2 or 3)
                {
                    account.Observe(item, movie, Now(), LocalChange.Start);
                    Expect(account.Revision == revision && Known()?.Id == known?.Id, "starting to play is not activity");
                }
                late &= action == 6;
                if (action == 0)
                {
                    log.Add("rate");
                    account.Observe(item, movie, Now(), LocalChange.Edit);
                    Expect(account.Revision == revision && Known()?.Id == known?.Id, "an edit that keeps the progress is not activity");
                }
                else if (action == 1)
                {
                    // Jellyfin 12.4 keeps the mark of a watched title while it is played again.
                    if (state != -1) state = 0;
                    log.Add("restart");
                    account.Observe(item, movie, Now(), LocalChange.Playback);
                    Expect(account.Revision == revision && Known()?.Id == known?.Id, "a restart is not activity");
                }
                else if (action is 2 or 3)
                {
                    if (state != -1) state = random.Next(4) == 0 ? -1 : random.Next(1, 4) * 10000000000;
                    log.Add("play " + state);
                    account.Observe(item, movie, Now(), LocalChange.Playback);
                    if (state != before) Expect(Known()?.Value == state && !account.Imported.ContainsKey(item)
                        && ((!settled && known?.Value == state) || Known()?.Id != known?.Id), "playback is shared");
                }
                else if (action == 4)
                {
                    state = state == -1 ? 0 : -1;
                    log.Add("mark " + state);
                    account.Observe(item, movie, Now(), LocalChange.Mark);
                    if (state == -1) Expect(Known()?.Value == -1 && !account.Imported.ContainsKey(item)
                        && ((!settled && known?.Value == -1) || Known()?.Id != known?.Id), "a new mark is shared");
                    else if (known != null && known.Value != 0)
                        Expect(Known()!.ValidClear() && !account.Imported.ContainsKey(item), "removing a mark clears what was known");
                }
                else if (action == 5)
                {
                    (beforeImport, heldBefore) = (state, held);
                    state = state == -1 ? 0 : -1;
                    log.Add("import " + state);
                    if (random.Next(2) == 0) account.Import(item, state);
                    else account.Observe(item, movie, Now(), LocalChange.Import);
                    Expect(account.Revision == revision && Known()?.Id == known?.Id, "an import is not activity");
                }
                else if (action == 6 && log[^1].StartsWith("import"))
                {
                    state = beforeImport;
                    log.Add("undo " + state);
                    account.Import(item, state);
                    Expect(known == null || heldBefore || !account.Imported.ContainsKey(item), "undoing an import shares again what was shared");
                }
                else if (action == 8)
                {
                    log.Add("rate by import");
                    account.Observe(item, movie, Now(), LocalChange.Import);
                    Expect(known == null || account.Imported.ContainsKey(item) == held, "importing a rating does not hide what was shared");
                }
                else if (action == 9)
                {
                    // Nothing is recorded while every connection is paused. This is what resuming one does.
                    if (random.Next(3) != 0) state = random.Next(3) switch { 0 => 0, 1 => -1, _ => random.Next(1, 4) * 10000000000 };
                    var history = random.Next(2) == 0;
                    log.Add((history ? "resume with history " : "resume ") + state);
                    (Guid, MediaKey?, LocalPlayback, Guid)[] scan = state != 0 || account.Recorded().Contains(item) ? [(item, movie, Now(), item)] : [];
                    var seen = account with { Local = new(account.Local), Applied = new(account.Applied), Baseline = new(account.Baseline),
                        Imported = new(account.Imported), Restarted = new(account.Restarted) };
                    account.Resume(seen, history, scan);
                    Expect(history || Known()?.Id == known?.Id, "what changed during a pause is not activity");
                    (known, seen, revision) = (Known(), account with { Baseline = new(account.Baseline) }, account.Revision);
                    account.Resume(account, history, scan);
                    Expect(account.Revision == revision && Known()?.Id == known?.Id && account.Baseline.Count == seen.Baseline.Count,
                        "looking again changes nothing");
                    if (random.Next(3) == 0)
                    {
                        // Something is played after the library was read and before that is recorded.
                        seen = account with { Local = new(account.Local), Applied = new(account.Applied), Baseline = new(account.Baseline),
                            Imported = new(account.Imported), Restarted = new(account.Restarted) };
                        var start = random.Next(2) == 0;
                        if (start) { account.Baseline.Remove(item); seen.Baseline.Remove(item); }
                        else state = state == -1 ? 0 : -1;
                        log.Add((start ? "meanwhile start " : "meanwhile ") + state);
                        account.Observe(item, movie, Now(), start ? LocalChange.Start : LocalChange.Mark);
                        var (latest, count, kept) = (Known(), account.Revision, account.Baseline.ContainsKey(item));
                        account.Resume(seen, history, scan);
                        Expect((start && history && !kept) || (count == account.Revision && Known()?.Id == latest?.Id
                            && account.Baseline.GetValueOrDefault(item, state) == state && (!kept || account.Baseline.ContainsKey(item))),
                            "what is played meanwhile is newer than what was read");
                    }
                    Expect(state != 0 || Known() is not { } last || last.Value == 0 || account.Imported.ContainsKey(item) || account.IsRestarted(item),
                        "a title emptied during a pause is not shared");
                }
                else if (action == 7)
                {
                    state = random.Next(3) == 0 ? -1 : random.Next(1, 4) * 10000000000;
                    log.Add("receive " + state);
                    var point = ProgressPoint.New(peer, ++peerCount, movie, Math.Max(state, 0), state == -1, DateTimeOffset.UtcNow,
                        known == null ? [] : [known]);
                    account.ObserveClocks([point]);
                    account.Accept(item, point);
                    Expect(!account.Imported.ContainsKey(item), "a received event replaces an import");
                }
            }
        }
        if (Environment.GetEnvironmentVariable("HISTORY") != null)
            foreach (var (rule, steps) in failures) Console.WriteLine(rule + " | " + steps);
        check(failures.Count == 0, failures.Count == 0 ? "random local history" : failures.First().Key + ": " + failures.First().Value);
    }

    private static void FrameChecks(Action<bool, string> check, MediaKey movie, Guid node)
    {
        var clock = new TestClock();
        var cache = new FrameCache(clock);
        var link = Guid.NewGuid();
        Guid[] path = [Guid.NewGuid(), Guid.NewGuid()];
        SyncFrame Frame(int sequence) => new([node], [ProgressPoint.New(node, sequence, movie, 0, true, DateTimeOffset.UtcNow, [])], [],
            new() { [node] = sequence });
        // Same rule as the Read operation.
        SyncReply Answer(SyncFrame frame, FrameCache.Held? held)
        {
            var digest = FrameCache.Digest(frame);
            return new(Frame: held?.Digest == digest ? null : frame, Digest: digest);
        }
        var frame = Frame(1);
        check(cache.Find(link, path) == null && cache.Restore(link, path, null, Answer(frame, null)).Frame == frame,
            "the first poll receives the full history");
        var held = cache.Find(link, [path[1], path[0]])!;
        var idle = Answer(frame, held);
        check(idle.Frame == null && cache.Restore(link, path, held, idle).Frame == frame, "an idle poll confirms the held snapshot without sending it");
        check(cache.Find(Guid.NewGuid(), path) == null && cache.Find(link, [path[0]]) == null, "a snapshot never crosses to another link or route");
        check(cache.Restore(link, path, held, new(Error: "Removed")).Frame == null &&
            cache.Restore(link, path, held, new(Digest: new string('0', 64))).Frame == null, "a revoked or unknown answer never returns held data");
        foreach (var changed in new[] { frame with { Offline = ["C"] }, frame with { Revisions = new() { [node] = 2 } },
            frame with { Points = [frame.Points[0] with { Services = 0, MayForward = !frame.Points[0].MayForward }] }, frame with { Points = [] } })
            check(Answer(changed, held).Frame == changed, "any change in the answer sends the new snapshot");
        var next = Frame(2);
        cache.Restore(link, path, held, Answer(next, held));
        check(cache.Find(link, path)!.Frame == next && cache.Restore(link, path, held, idle).Frame == frame,
            "a new snapshot replaces the old one without breaking a poll already in progress");
        for (var i = 0; i < 6; i++) cache.Restore(link, [Guid.NewGuid()], null, Answer(frame, null));
        check(cache.Find(link, path) == null, "held snapshots are bounded per link");
        cache.Restore(link, path, null, Answer(frame, null));
        clock.Now += 601;
        cache.Restore(Guid.NewGuid(), path, null, Answer(frame, null));
        check(cache.Find(link, path) == null, "snapshots of an unused link expire");
    }

    // What decides whether the timer reads everything again or only asks the other servers.
    private static void GateChecks(Action<bool, string> check, MediaKey movie, Guid node)
    {
        var clock = new TestClock();
        var gate = new PollGate(clock);
        var (owner, other) = (Guid.NewGuid(), Guid.NewGuid());
        var calm = new SyncAccount();
        check(gate.Take(owner) == null && !PollGate.Idle(null, gate.Now(3, 7), "x", calm), "the first poll after a start is complete");
        var done = gate.Now(3, 7) with { Remote = "x" };
        gate.Keep(owner, done);
        check(gate.Take(other) == null, "what is known of an account says nothing about another one");
        var last = gate.Take(owner);
        check(last == done && gate.Take(owner) == null, "a poll that does not end well leaves nothing, so the next one is complete");
        check(PollGate.Idle(last, gate.Now(3, 7), "x", calm), "with nothing new here or there, asking the other servers is enough");
        check(!PollGate.Idle(last, gate.Now(4, 7), "x", calm) && !PollGate.Idle(last, gate.Now(3, 8), "x", calm)
            && !PollGate.Idle(last, gate.Now(3, 7), "y", calm), "a change in the account, in the library or on another server asks for a complete poll");
        gate.Keep(owner, done);
        clock.Now += 599;
        check(gate.Take(owner) == done, "what the last complete poll left counts for a while");
        gate.Keep(owner, done);
        clock.Now += 1;
        check(gate.Take(owner) == null, "ten minutes after a complete poll there is another one, whatever the signs say");
        gate.Keep(owner, done);
        gate.Forget(owner);
        check(gate.Take(owner) == null, "an account that could not exchange starts again");

        var now = DateTimeOffset.UtcNow;
        var since = now.AddMinutes(-5);
        bool Quiet(Action<SyncAccount> with)
        {
            var account = new SyncAccount();
            with(account);
            return PollGate.Quiet(account, since, now);
        }
        var link = new SyncLink(Guid.NewGuid(), "B", "", Guid.NewGuid(), now, []);
        var point = ProgressPoint.New(node, 1, movie, 0, true, now, []);
        SyncDraft Draft(SyncLink? prepared) => new(link.Id, "B", "", link.Other, "Merge", "", "", now.AddMinutes(5), Prepared: prepared);
        check(Quiet(_ => { }) && Quiet(x => x.Links.Add(link)) && Quiet(x => x.Pending = [point]) && Quiet(x => x.Applied[Guid.NewGuid()] = point)
            && Quiet(x => x.Drafts.Add(Draft(null))) && Quiet(x => x.Invites.Add(new("B", "code", "Merge", now.AddMinutes(5)))),
            "links, titles that are not here and what waits for the user do not ask for a complete poll by themselves");
        check(!Quiet(x => x.Drafts.Add(Draft(link))), "a link that is being activated does");
        check(!Quiet(x => x.Untold[link.Id] = 1), "and a server that has not been told what this one knew when it started");
        check(!Quiet(x => x.Conflicts.Add(new(Guid.NewGuid(), "Film", [point]))), "and a question, which may only be a title that was playing");
        check(!Quiet(x => x.Jellyfin.Add(new() { Rules = new(15, 15) })) && Quiet(x => x.Jellyfin.Add(new() { Rules = new(15, 15), Next = now.AddMinutes(5) }))
            && Quiet(x => x.Jellyfin.Add(new())) && Quiet(x => x.Jellyfin.Add(new() { Rules = new(15, 15), Elsewhere = true })),
            "and a plain Jellyfin whose turn has come, unless it is paused or waits for another server");
        check(!Quiet(x => x.Providers.Add(new() { Provider = 1, Minutes = 0, Until = now })) && Quiet(x => x.Providers.Add(new() { Provider = 1, Minutes = 0 }))
            && Quiet(x => x.Providers.Add(new() { Provider = 1, Until = now })), "and a service that goes on sending what was asked by hand");
        foreach (var at in new[] { since.AddSeconds(1), now })
            check(!Quiet(x => x.Providers.Add(new() { Provider = 1, Next = at })) && !Quiet(x => x.Providers.Add(new() { Provider = 1, RetryAfter = at }))
                && !Quiet(x => x.Providers.Add(new() { Provider = 1, RenewAfter = at })), "and a service that had to wait until a moment that has passed since the last one");
        foreach (var at in new[] { default(DateTimeOffset), since, now.AddSeconds(1), DateTimeOffset.MaxValue })
            check(Quiet(x => x.Providers.Add(new() { Provider = 1, Next = at, RetryAfter = at, RenewAfter = at })),
                "but not one that the last poll already looked at, or whose moment has not come");

        var (b, c) = (Guid.NewGuid(), Guid.NewGuid());
        SyncFrame Answer(params (Guid Node, long Counter)[] counters) =>
            new([.. counters.Select(n => n.Node).Order()], [], [], counters.ToDictionary(n => n.Node, n => n.Counter));
        var answer = Answer((b, 4), (c, 9));
        var mark = PollGate.Mark(answer);
        check(mark == PollGate.Mark(Answer((c, 9), (b, 4))) && mark == PollGate.Mark(answer with { }), "the same answer, whichever link gave its part first");
        foreach (var changed in new[] { Answer((b, 5), (c, 9)), Answer((b, 4)), answer with { Offline = ["C"] }, answer with { Partial = true },
            answer with { Plain = new() { [b] = new string('0', 64) } }, answer with { Holders = new() { [b] = c } } })
            check(mark != PollGate.Mark(changed), "a counter, a server that answers or not and a session of a plain Jellyfin change it");
        gate.Hear(owner, answer with { Points = [point] });
        check(!gate.Heard(other, mark) && gate.Heard(owner, mark) && !gate.Heard(owner, mark),
            "a complete poll that is answered like the question before it has seen everything, and that counts once");
        gate.Hear(owner, answer with { Offline = [SyncFrame.TooLarge("B")] });
        check(!gate.Heard(owner, mark), "one in which a server did not give its history has not");
    }

    private static void StoreIsolation(SyncStore store, string folder, Guid healthy, Action<bool, string> check)
    {
        var blocked = Guid.NewGuid();
        using var writing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var slow = Task.Run(() => store.Update(blocked, a =>
        {
            writing.Set();
            release.Wait(TimeSpan.FromSeconds(8));
            a.Invites.Add(new("B", "expired", "Future", DateTimeOffset.UtcNow.AddMinutes(-1)));
            return true;
        }));
        check(writing.Wait(TimeSpan.FromSeconds(4)), "slow account entered its update");
        var other = Task.Run(() =>
        {
            store.Progress(healthy, a => { a.Revision++; return true; });
            return store.Read(healthy, a => a.Revision);
        });
        var independent = other.Wait(TimeSpan.FromSeconds(2));
        release.Set();
        Task.WaitAll(slow, other);
        check(independent && other.Result == 52, "another account's progress and reads cannot wait for a slow writer");
        var snapshot = store.Read(healthy, a => a);
        store.Progress(healthy, a => { a.Revision++; return true; });
        var invoked = false;
        try { store.Update(healthy, a => invoked = true, snapshot); }
        catch (InvalidOperationException) { }
        check(!invoked && store.Read(healthy, a => a.Revision) == 53, "stale catalog work is discarded before applying writes");
        var basis = store.Read(healthy, a => a);
        var scans = 0;
        var commits = 0;
        var result = store.Reconcile(healthy, basis, current =>
        {
            if (++scans == 1) store.Update(healthy, a => a.LastSync = DateTimeOffset.UtcNow);
            return store.Update(healthy, a => ++commits, current);
        });
        check(scans == 2 && result == 1 && commits == 1, "overlapping refreshes may replan but cannot repeat side effects");
        store.Progress(healthy, a => { a.Revision++; return true; });
        check(store.Reconcile(healthy, basis, current => current.Revision) == basis.Revision + 1,
            "playback during a slow poll does not discard the poll and is part of the comparison");
        // Something is played during each part of a very long merge.
        var parts = 0;
        SyncAccount Part(SyncAccount current) => store.Update(healthy, a => { a.Applied[Guid.NewGuid()] = ProgressPoint.New(Guid.NewGuid(), 1,
            new("Movie", new() { ["Tmdb"] = "1" }, null, null, null, TimeSpan.TicksPerHour, ""), 0, true, DateTimeOffset.UtcNow, []); return a; }, current);
        void Meanwhile() => store.Update(healthy, a => a.LastSync = DateTimeOffset.UtcNow);
        store.Reconcile(healthy, basis, current =>
        {
            if (parts == 30) return 0;
            var next = Part(current);
            parts++;
            Meanwhile();
            return store.Update(healthy, a => 0, next);
        });
        check(parts == 30, "titles that were written are progress");
        parts = 0;
        var gaveUp = false;
        try { store.Reconcile(healthy, basis, current => { parts++; Meanwhile(); return store.Update(healthy, a => 0, current); }); }
        catch (InvalidOperationException) { gaveUp = true; }
        check(gaveUp && parts == 11, "without any, it leaves it for the next poll");
        store.Update(healthy, a => { a.Applied.Clear(); return true; });
        store.Update(healthy, a => { a.Revision--; return ++a.PolicyRevision; });
        try { store.Reconcile(healthy, basis, current => ++commits); }
        catch (InvalidOperationException) { }
        check(commits == 1, "a policy change invalidates the entire gathered frame");
        var expired = Guid.NewGuid();
        store.Update(expired, a => { a.Invites.Add(new("B", "expired", "Future", DateTimeOffset.UnixEpoch)); return true; });
        var obstruction = Directory.CreateDirectory(Path.Combine(folder, blocked.ToString("N") + ".json.tmp"));
        store.Progress(blocked, a => { a.Revision++; return true; });
        var flushFailures = 0;
        store.Flush(_ => flushFailures++);
        var persisted = new SyncStore(Directory.GetParent(folder)!.FullName);
        check(flushFailures == 1 && persisted.Read(healthy, a => a.Revision) == 53 &&
            persisted.Read(blocked, a => a.Revision) == 0, "a failed playback flush allows other owners to persist");
        var failures = 0;
        store.Expire(default, _ => failures++);
        check(failures == 1 && store.Read(blocked, a => a.Invites.Count == 1) && !File.Exists(Path.Combine(folder, expired.ToString("N") + ".json")),
            "expiry isolates an unwritable account and retains its invitation for retry");
        obstruction.Delete();
        store.Flush();
        check(new SyncStore(Directory.GetParent(folder)!.FullName).Read(blocked, a => a.Revision) == 1,
            "a failed playback flush stays dirty until the disk recovers");
        store.Expire();
        check(!File.Exists(Path.Combine(folder, blocked.ToString("N") + ".json")), "expiration retries after storage recovers");
        store.Update(blocked, a => a.Revision++);
        var file = Path.Combine(folder, blocked.ToString("N") + ".json");
        File.Delete(file);
        var badPath = Directory.CreateDirectory(file);
        store.Tidy(blocked);
        store.Expire(default, _ => failures++);
        check(failures == 2 && store.Read(blocked, a => a.Revision) == 1, "failed deletion remains queued");
        badPath.Delete();
        store.Expire();
        check(store.Read(blocked, a => a.Revision) == 0, "queued cleanup runs even after expired drafts are gone");
        var (stray, connected) = (Guid.NewGuid(), Guid.NewGuid());
        store.Update(stray, a => ++a.Revision);
        store.Update(connected, a => { a.Providers.Add(new() { Provider = 1 }); return true; });
        new SyncStore(Directory.GetParent(folder)!.FullName).Expire();
        check(!File.Exists(Path.Combine(folder, stray.ToString("N") + ".json")) && File.Exists(Path.Combine(folder, connected.ToString("N") + ".json")),
            "an account left without any connection is removed after a restart");
        store.Tidy(stray);
        store.Update(connected, a => { a.Invites.Add(new("B", SyncStore.Secret(), "Future", DateTimeOffset.UtcNow.AddMinutes(10))); return true; });
        // With a full disk the account cannot be saved, but it can still be deleted.
        var full = Directory.CreateDirectory(Path.Combine(folder, connected.ToString("N") + ".json.tmp"));
        store.Erase(connected);
        full.Delete();
        check(store.Read(connected, a => a.Providers.Count + a.Invites.Count) == 0, "a deleted user is also forgotten in memory");
        File.WriteAllText(Path.Combine(folder, stray.ToString("N") + ".json"), "{");
        new SyncStore(Directory.GetParent(folder)!.FullName).Erase(stray);
        check(new[] { connected, stray }.All(id => !File.Exists(Path.Combine(folder, id.ToString("N") + ".json"))),
            "nothing of a deleted user stays on disk, even if its file was damaged");
        var (importer, title) = (Guid.NewGuid(), Guid.NewGuid());
        store.Update(importer, a => ++a.Revision);
        var reopened = new SyncStore(Directory.GetParent(folder)!.FullName);
        var busy = Directory.CreateDirectory(Path.Combine(folder, importer.ToString("N") + ".json.tmp"));
        reopened.Import(importer, () => true, a => a.Import(title, -1));
        busy.Delete();
        reopened.Flush();
        check(new SyncStore(Directory.GetParent(folder)!.FullName).Read(importer, a => a.Imported.GetValueOrDefault(title)) == -1,
            "an import goes on while the sync file is in use, and is saved later");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { store.Expire(cancel.Token); throw new Exception("expiry ignored shutdown"); }
        catch (OperationCanceledException) { check(true, "expiry respects shutdown cancellation"); }
    }

    private static async Task BridgeChecks(PeerChannel sender, SyncPeer peer, Action<bool, string> check)
    {
        var clock = new TestClock();
        var target = new PeerChannel("B", peer, clock);
        var session = target.Session;
        var wire = new SyncWire(Guid.NewGuid(), "test", Guid.NewGuid());
        static MemoryStream Body(PeerPacket packet) => new(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(packet));
        static Task<SyncReply> Ok(SyncWire _) => Task.FromResult(new SyncReply());
        var warnings = new List<string>();
        foreach (var ex in new Exception[] { new HttpRequestException("private URL"), new KeyNotFoundException("secret"),
            new InvalidOperationException(), new OperationCanceledException(), new System.Text.Json.JsonException() })
        {
            var request = sender.Request("Plan", session, wire);
            var result = await target.Handle("Plan", session, Body(request), _ => throw ex, warnings.Add, default);
            var reply = result.Packet == null ? null : sender.ReadReply("Plan", session, request, result.Packet);
            check(result.Status == 200 && reply == new SyncReply(Error: "Unavailable") && warnings.Last() == ex.GetType().Name,
                "authenticated handler failure is sealed and sanitized: " + ex.GetType().Name);
        }
        using var cancel = new CancellationTokenSource();
        try
        {
            await target.Handle("Plan", session, Body(sender.Request("Plan", session, wire)),
                _ => { cancel.Cancel(); throw new OperationCanceledException(cancel.Token); }, warnings.Add, cancel.Token);
            throw new Exception("client cancellation swallowed");
        }
        catch (OperationCanceledException) { check(warnings.Count == 5, "a disconnected caller is not an internal error"); }
        foreach (var operation in new[] { "Plan", "Compare", "Activate", "Plan" })
        {
            var invalid = await target.Handle(operation, session, new MemoryStream("{}"u8.ToArray()), Ok, warnings.Add, default);
            check(invalid.Status == 401 && invalid.Packet == null, "unauthenticated packets never reach the handler");
        }
        using var unread = new MemoryStream("{"u8.ToArray());
        var time = new TestClock();
        var rotating = new PeerChannel("B", peer, time);
        for (var turn = 0; turn < 6; turn++)
        {
            var old = rotating.Session;
            var late = Body(sender.Request("Plan", old, wire));
            time.Now += 300;
            check((await rotating.Handle("Plan", old, late, Ok, warnings.Add, default)).Status == 428 && rotating.Session != old,
                "a request that arrives while the session changes can be sent again");
        }
        check((await target.Handle("Activate", session, unread, Ok, warnings.Add, default)).Status == 429 && unread.Position == 0,
            "shared peer budget blocks before reading JSON");
        check((await target.Handle("Read", session, Body(sender.Request("Read", session, wire)), Ok, warnings.Add, default)).Status == 200,
            "small operations keep working when the large message budget is spent");
        clock.Now += 3;
        for (var n = 0; n < 8; n++)
            check((await target.Handle("Compare", session, Body(sender.Request("Compare", session, wire)), Ok, warnings.Add, default)).Status == 200,
                "valid peer traffic returns its slot immediately");
        check((await target.Handle("Plan", session, unread, Ok, warnings.Add, default)).Status == 400 && unread.Position > 0,
            "budget replenishes from elapsed time, malformed bodies consume it");
        var independent = new PeerChannel("B", peer with { Name = "C" }, clock);
        var pipe1 = new System.IO.Pipelines.Pipe();
        var pipe2 = new System.IO.Pipelines.Pipe();
        var active1 = independent.Handle("Plan", independent.Session, pipe1.Reader.AsStream(), Ok, warnings.Add, default);
        var active2 = independent.Handle("Activate", independent.Session, pipe2.Reader.AsStream(), Ok, warnings.Add, default);
        using var waiting = new MemoryStream("{}"u8.ToArray());
        check(!active1.IsCompleted && !active2.IsCompleted &&
            (await independent.Handle("Compare", independent.Session, waiting, Ok, warnings.Add, default)).Status == 429
            && waiting.Position == 0, "another peer has its own budget and at most two concurrent large reads");
        await pipe1.Writer.CompleteAsync();
        await pipe2.Writer.CompleteAsync();
        await Task.WhenAll(active1, active2);
        check((await independent.Handle("Plan", independent.Session, waiting, Ok, warnings.Add, default)).Status == 401,
            "partial bodies release the large message slots");
    }
}
