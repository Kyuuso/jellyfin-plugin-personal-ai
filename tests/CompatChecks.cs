using System.Net;
using Jellyfin.Plugin.PersonalAI.Sync;
using Jellyfin.Plugin.PersonalAI;

internal static class CompatChecks
{
    internal static void Run(Action<bool,string> check)
    {
        var last = new SyncAccount();
        var applied = Guid.NewGuid();
        last.Applied[applied] = ProgressPoint.New(Guid.NewGuid(), 1, new("Movie", new() { ["Tmdb"] = "900" }, null, null, null,
            60000000000, ""), 0, true, DateTimeOffset.UtcNow, []);
        last.Jellyfin.Add(new());
        last.ForgetRemote();
        check(last.Applied.Count == 1, "remaining sessions keep remote state");
        last.Jellyfin.Clear();
        last.ForgetRemote();
        check(last.Applied.Count == 0 && last.Baseline[applied] == -1, "last Quick Connect session leaves only a local baseline");
        var paused = new CompatAccount { Rules = new(Send: 0, Receive: 0) };
        check(!new SyncAccount { Jellyfin = [paused] }.Recording, "a connection that has not been opened records nothing");
        paused.LastSync = DateTimeOffset.UtcNow;
        check(new SyncAccount { Jellyfin = [paused] }.Recording, "a paused connection holds what is played here, like a paused link");
        var plain = new Plain();
        var films = new CompatApi(new HttpClient(plain), "https://d.test", Guid.NewGuid()).Catalog(plain.User, default).GetAwaiter().GetResult();
        check(films.Take(4).Select(f => f.Media.Edition).SequenceEqual(["extended", "director's cut", "", ""]),
            "a plain Jellyfin reports its edition only through the file name");
        check(films[4].Media is { Kind: "Episode", Edition: "", Series: { } series } && series["Tvdb"] == "77",
            "the name of a series in an episode's file is not an edition");
        check(!System.Text.Json.JsonSerializer.Serialize(films).Contains("media"), "remote paths are not kept");
        check(plain.Queries.All(q => q.Contains("excludeLocationTypes=Virtual") && !q.Contains("isVirtualItem")),
            "missing episodes are excluded with a parameter Jellyfin knows");
        check(!new CompatServer("D", "http://example.test/").Valid(), "plain Jellyfin always requires https");
        check(!new CompatServer("D", "https://foo@example.test/").Valid(), "no credentials in server url");
        var key = new MediaKey("Movie", new() { ["Tmdb"] = "900" }, null, null, null, 60000000000, "");
        var id = Guid.NewGuid();
        var c = new CompatAccount { Mode = "Future", Rules = new(Receive: 15) };
        var first = new CompatItem(id, key, 10000000000, false, DateTimeOffset.UtcNow);
        c.Observe([first], true);
        check(!c.Points().Any(), "future only baseline");
        c.Observe([first with { Position = 20000000000 }], false);
        var point = c.Points().Single();
        check(point.Origin == c.Node && point.Position == 20000000000 && point.Valid(), "remote playback observation");
        check(point.Services == 0, "Quick Connect requires a separate grant for providers");
        var relay = new LinkRules(Services: 7).Outbound(new([c.Node], [point], []), Guid.NewGuid(), services: 7);
        check(relay.Points.Single().Services == 0, "a relay cannot grant services to Quick Connect activity");
        var observed = c.Seen[id];
        c.Seen[id] = observed with { Point = point with { Services = 3, Handled = 3, Confirmed = 3 } };
        c.Rules = new(Services: 5);
        check(c.Points().Single() is { Services: 1, Handled: 1, Confirmed: 1 }, "service grants and receipts intersect");
        c.Rules = new();
        c.Seen[id] = observed;
        c.Observe([first with { Position = 20000000000 }], false);
        check(c.Points().Single().Id == point.Id, "stable replay");
        c.Rules = new(Receive: 1);
        check(!c.Points().Any(), "watched-only compatibility");
        c.Rules = new(Forward: false);
        check(!c.Points().Single().MayForward, "no relay without consent");
        c.Observe([], false);
        check(!c.Points().Any(), "removed or inaccessible item suppressed");
        var old = first with { At=c.Since.AddDays(-1) };
        c.Observe([old],false);
        check(!c.Points().Any(), "future hides old progress when access is restored");
        c.Observe([],false);
        c.Observe([old with { At=DateTimeOffset.UnixEpoch }],false);
        check(!c.Points().Any(), "future hides undated progress on a newly visible title");
        c.Observe([old with { Position=0 }],false);
        c.Observe([old],false);
        check(c.Points().Count()==1,"detect real changes on visible zero-position items without relying on timestamps");
        c.Observe([],false);
        c.Observe([first with { At=DateTimeOffset.UtcNow }],false);
        check(c.Points().Count()==1,"dated activity after the cutoff on an added item");
        var sent = ProgressPoint.New(Guid.NewGuid(),1,key,first.Position,false,DateTimeOffset.UtcNow,[]);
        c.InFlight[id] = sent;
        c.Observe([first],false);
        check(c.Sent == 1 && c.Delivered[id] == sent.Id && !c.Points().Any(), "lost write acknowledgement reconciled without echo");
        c.Observe([first with { Position = 0 }],false);
        check(CompatHub.SelectWrites(c,[first with { Position = 0 }],new([sent.Origin],[sent],[],null)).Jobs.Count == 0,
            "do not reapply a confirmed progress change after a remote reset");

        // Up to 10.11, Jellyfin removes the watched mark as soon as a title is played again.
        foreach (var mode in new[] { "Merge", "Future" })
        {
            var again = new CompatAccount { Mode = mode, Rules = new(Receive: 15) };
            var seen = new CompatItem(id, key, 0, true, DateTimeOffset.UtcNow.AddDays(-1));
            again.Observe([seen], true);
            var watched = again.Points().SingleOrDefault()?.Id;
            foreach (var position in new[] { 0L, 10000000000, 20000000000 })
                again.Observe([seen with { Played = false, Position = position, At = DateTimeOffset.UtcNow }], false);
            again.Observe([seen with { At = DateTimeOffset.UtcNow }], false);
            check(watched.HasValue == (mode == "Merge") && again.Points().SingleOrDefault()?.Id == watched,
                "playing a watched title again keeps its mark in " + mode);
            // Removing the mark by hand also removes the date.
            again.Observe([seen with { Played = false, At = DateTimeOffset.UnixEpoch }], false);
            again.Observe([seen with { Played = false, Position = 10000000000, At = DateTimeOffset.UtcNow }], false);
            check(again.Points().Single() is { Played: false, Position: 10000000000 }, "playback after removing the mark counts in " + mode);
        }

        // The watched mark is kept, but the progress of the replay belongs to that server.
        var undated = new CompatAccount { Mode = "Merge", Rules = new(Receive: 15) };
        undated.Observe([first with { At = DateTimeOffset.UnixEpoch }], true);
        undated.Observe([first with { At = DateTimeOffset.UnixEpoch }, first with { Id = Guid.NewGuid(), At = DateTimeOffset.UnixEpoch }], false);
        check(undated.Points().Count() == 2 && undated.Points().All(p => p.Historical && p.At == DateTimeOffset.UnixEpoch),
            "history without a date does not look as if it was played now");
        var replay = new CompatAccount { Mode = "Merge", Rules = new() };
        var done = new CompatItem(id, key, 0, true, DateTimeOffset.UtcNow.AddDays(-1));
        replay.Observe([done], true);
        var halfway = done with { Played = false, Position = 24000000000, At = DateTimeOffset.UtcNow };
        replay.Observe([halfway], false);
        var here = Guid.NewGuid();
        (int Jobs, int Conflicts) Push(CompatAccount account, CompatItem item, ProgressPoint point)
        {
            var plan = CompatHub.SelectWrites(account, [item], new([point.Origin], [point], [], null));
            return (plan.Jobs.Count, plan.Conflicts);
        }
        var newer = ProgressPoint.New(here, 1, key, 6000000000, false, DateTimeOffset.UtcNow, [replay.Points().Single()]);
        var also = ProgressPoint.New(here, 1, key, 0, true, DateTimeOffset.UtcNow, []);
        check(Push(replay, halfway, newer) == (0, 1), "network progress does not overwrite the progress of a replay");
        check(Push(replay, halfway, also) == (0, 0), "a title watched on both sides is not a conflict while it is replayed");
        replay.Observe([halfway with { Position = 0 }], false);
        check(Push(replay, halfway with { Position = 0 }, newer) == (1, 0) &&
            Push(replay, halfway with { Position = 0 }, ProgressPoint.New(here, 1, key, 6000000000, false, DateTimeOffset.UtcNow, [])) == (0, 1),
            "a replay at its start accepts only progress that knows its watched mark");

        // A library that is unavailable during one reading keeps what was known about its titles.
        foreach (var mode in new[] { "Merge", "Future" })
        {
            var away = new CompatAccount { Mode = mode, Rules = new() };
            away.Observe([halfway with { Position = 0 }], true);
            away.Observe([halfway], false);
            var shown = away.Points().Single();
            away.Observe([], false);
            check(!away.Points().Any(), "a title that is not listed is not exported");
            away.Observe([], false);
            away.Observe([halfway], false);
            check(away.Points().Single().Id == shown.Id, "a title that returns unchanged is not new activity in " + mode);
            away.Observe([], false);
            away.Observe([halfway with { Position = 30000000000, At = DateTimeOffset.UtcNow }], false);
            check(away.Points().Single() is { Position: 30000000000 } more && more.Dominates(shown), "new progress on it follows the known event");
        }

        PlainHistory(check, key);

        // A server that was unreachable for days reports when each title was really played.
        var late = new CompatAccount { Mode = "Future", Rules = new(), Since = DateTimeOffset.UtcNow.AddDays(-9) };
        late.Observe([halfway with { At = DateTimeOffset.UtcNow.AddDays(-8) }], true);
        late.LastSync = DateTimeOffset.UtcNow.AddDays(-4);
        var evening = DateTimeOffset.UtcNow.AddDays(-3);
        late.Observe([halfway with { Position = 30000000000, At = evening }], false);
        check(late.Points().Single().At == evening, "activity found late keeps the date it had");
        late.LastSync = DateTimeOffset.UtcNow.AddDays(-2);
        // Marking a title by hand keeps its old date.
        late.Observe([halfway with { Position = 0, Played = true, At = evening }], false);
        check(late.Points().Single() is { Played: true } marked && marked.At > DateTimeOffset.UtcNow.AddMinutes(-1), "a mark with an old date is dated when it is found");

        // Both sides had watched it. Removing the mark there is a decision of that server.
        var third = ProgressPoint.New(Guid.NewGuid(), 1, key, 0, true, DateTimeOffset.UtcNow, []);
        foreach (var state in new[] { done, halfway })
        {
            var agreed = CompatHub.SelectWrites(replay, [state], new([here], [also], [], null)).Agreed;
            check(agreed.SequenceEqual([(id, also.Id)]), "an event already true on the other server is recorded as delivered");
        }
        replay.Delivered[id] = also.Id;
        var unmarked = done with { Played = false, At = DateTimeOffset.UnixEpoch };
        replay.Observe([unmarked], false);
        check(Push(replay, unmarked, also) == (0, 0) &&
            CompatHub.SelectWrites(replay, [unmarked], new([here], [third, also], [], null)).Jobs.Count == 0 &&
            Push(replay, unmarked, newer) == (1, 0), "a mark removed on a plain Jellyfin does not come back without new activity");

        // Starting again from the beginning continues the known history.
        var restarted = new CompatAccount { Mode = "Merge", Rules = new() };
        var known = ProgressPoint.New(here, 1, key, 18000000000, false, DateTimeOffset.UtcNow, []);
        restarted.InFlight[id] = known;
        restarted.Observe([halfway with { Position = 18000000000 }], false);
        restarted.Observe([halfway with { Position = 0 }], false);
        check(!restarted.Points().Any() && Push(restarted, halfway with { Position = 0 },
            ProgressPoint.New(Guid.NewGuid(), 1, key, 12000000000, false, DateTimeOffset.UtcNow, [])) == (1, 0),
            "a title without progress exports nothing and accepts what arrives");
        restarted.Observe([halfway with { Position = 0 }], false);
        restarted.Observe([halfway with { Position = 30000000000 }], false);
        check(restarted.Points().Single() is { Position: 30000000000 } next && next.Dominates(known),
            "playback after a restart follows the event known before it");
    }

    // Random sequences on one title of a plain Jellyfin, with events from the network that may or may not know its own.
    private static void PlainHistory(Action<bool,string> check, MediaKey key)
    {
        var random = new Random(20261222);
        var failures = new Dictionary<string, string>();
        for (var run = 0; run < 40000; run++)
        {
            var since = DateTimeOffset.UtcNow.AddDays(-2);
            var account = new CompatAccount { Mode = random.Next(2) == 0 ? "Merge" : "Future", Rules = new(), Since = since };
            var old = random.Next(2) == 0;
            var id = Guid.NewGuid();
            var item = new CompatItem(id, key, 0, false, DateTimeOffset.UnixEpoch);
            if (random.Next(2) == 0) item = item with { Played = true, At = since.AddDays(-1) };
            else if (random.Next(2) == 0) item = item with { Position = 10000000000, At = since.AddDays(-1) };
            var log = new List<string> { account.Mode + (old ? " 10.11" : " 12.4") + " start " + item.Value };
            void Expect(bool ok, string rule) { if (!ok) failures.TryAdd(rule, string.Join(", ", log)); }
            var node = Guid.NewGuid();
            long sequence = 0;
            ProgressPoint? network = null;
            // The state of the title that is only a replay of a watched one, and the last event known for it.
            var replay = false;
            account.Observe([item], true);
            for (var step = 0; step < 8; step++)
            {
                var (before, revision, was) = (item.Value, account.Revision, account.Seen.GetValueOrDefault(id)?.Point);
                var action = random.Next(7);
                if (action == 0)
                {
                    log.Add("gone and back");
                    account.Observe([], false);
                    Expect(!account.Points().Any(), "a missing title is not exported");
                    account.Observe([item], false);
                    Expect(account.Revision == revision, "returning is not activity");
                }
                else if (action is 1 or 2)
                {
                    var position = random.Next(4) * 10000000000;
                    var finished = random.Next(4) == 0;
                    var watched = item.Played || replay;
                    item = item with { At = DateTimeOffset.UtcNow, Played = finished || (item.Played && !old), Position = finished ? 0 : position };
                    replay = watched && !item.Played;
                    log.Add((finished ? "finish " : "play ") + item.Value);
                    account.Observe([item], false);
                    if (watched || item.Value is 0 || item.Value == before) Expect(account.Revision == revision || (item.Value != before && !watched), "a replay is not activity");
                    else Expect(account.Points().SingleOrDefault() is { } made && (made.Played ? -1 : made.Position) == item.Value
                        && (was == null || made.Id == was.Id || made.Dominates(was)), "new progress is shared and follows the known event");
                }
                else if (action == 3)
                {
                    item = item.Played || replay ? item with { Played = false, Position = 0, At = DateTimeOffset.UnixEpoch }
                        : item with { Played = true, Position = 0, At = DateTimeOffset.UtcNow };
                    replay = false;
                    log.Add("mark " + item.Value);
                    account.Observe([item], false);
                    if (item.Played) Expect(account.Points().SingleOrDefault() is { Played: true }, "a new mark is shared");
                    else Expect(account.Revision == revision && !account.Points().Any(), "a removed mark is not exported");
                }
                else
                {
                    var known = account.Seen.GetValueOrDefault(id)?.Point;
                    var fresh = network == null || random.Next(2) == 0;
                    if (fresh)
                    {
                        var parents = new[] { network, random.Next(2) == 0 ? known : null }.OfType<ProgressPoint>().ToArray();
                        var played = random.Next(3) == 0;
                        network = ProgressPoint.New(node, ++sequence, key, played ? 0 : random.Next(1, 4) * 10000000000, played, DateTimeOffset.UtcNow, parents);
                    }
                    var value = network!.Played ? -1 : network.Position;
                    log.Add((fresh ? "receive " : "again ") + value + (known != null && network.Dominates(known) ? " knowing it" : ""));
                    var plan = CompatHub.SelectWrites(account, [item], new([node], [network], [], null));
                    foreach (var (_, point) in plan.Agreed) account.Delivered[id] = point;
                    if (plan.Jobs.Count == 0) { Expect(item.Value == value || replay || plan.Conflicts == 1 || !fresh, "what is not written is reported"); continue; }
                    Expect(!item.Played && !(replay && item.Value != 0), "a watched mark or a replay is never overwritten");
                    Expect(item.Value == 0 || (known != null && network.Dominates(known)), "progress is only overwritten by an event that knows it");
                    Expect(fresh || account.Delivered.GetValueOrDefault(id) != network.Id, "nothing is written twice");
                    account.InFlight[id] = network;
                    item = item with { Played = network.Played, Position = network.Position, At = network.At };
                    replay = false;
                    account.Observe([item], false);
                    Expect(account.Revision == revision && account.Delivered[id] == network.Id && !account.Points().Any(), "a write is not activity");
                }
            }
        }
        if (Environment.GetEnvironmentVariable("HISTORY") != null)
            foreach (var (rule, steps) in failures) Console.WriteLine(rule + " | " + steps);
        check(failures.Count == 0, failures.Count == 0 ? "random history of a plain Jellyfin" : failures.First().Key + ": " + failures.First().Value);
    }

    internal static async Task Lookups(Action<bool,string> check)
    {
        var shelf = new Shelf();
        var api = new CompatApi(new HttpClient(shelf), "https://d.test", Guid.NewGuid());
        async Task<string> Status(string type, string tmdb, params int[] seasons) => (await api.Lookup(shelf.User, "D",
            AvailabilityQuery.From(new SeerrInput(type, ProviderIds: new() { ["Tmdb"] = tmdb }, Seasons: seasons.Length > 0 ? seasons : null)), default)).Status;
        check(await Status("Movie", "1") == "Available", "a film inside a collection is found on a server that groups them");
        check((await api.Catalog(shelf.User, default)).Any(i => i.Media.Ids["Tmdb"] == "1"), "a film inside a collection is synchronized");
        var alone = (await api.Catalog(shelf.User, default)).Single(i => i.Media.Ids.GetValueOrDefault("Tmdb") == "51");
        check(alone.Media.Series == null, "a series without IDs is not sent as an empty list");
        var cuts = await api.Lookup(shelf.User, "D", AvailabilityQuery.From(new SeerrInput("Movie", ProviderIds: new() { ["Tmdb"] = "1" })), default);
        check(cuts.Qualities!.SequenceEqual(["1080p", "4K"]), "every version of a film counts for its quality");
        var target = (await api.Catalog(shelf.User, default)).Single(i => i.Media.Ids.GetValueOrDefault("Tmdb") == "1");
        var seen = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        check(await api.Write(target, ProgressPoint.New(Guid.NewGuid(), 1, target.Media, 9000000000, false, seen, []), default)
            && shelf.Saved!.LastPlayedDate == seen, "a plain Jellyfin receives the date of the activity");
        await api.Write(target with { Position = 9000000000, At = seen }, ProgressPoint.New(Guid.NewGuid(), 1, target.Media, 9100000000, false, DateTimeOffset.UnixEpoch, []), default);
        check(shelf.Saved is { PlaybackPositionTicks: 9100000000, LastPlayedDate: null }, "an unknown date does not replace the one it has");
        foreach (var historical in new[] { false, true })
        {
            var option = ProgressPoint.New(Guid.NewGuid(), 1, target.Media, 9200000000 + (historical ? 1 : 0), false, seen, [], historical);
            var decision = ProgressPoint.Decide(Guid.NewGuid(), 1, option, [option]);
            await api.Write(target with { Position = shelf.Saved!.PlaybackPositionTicks, At = shelf.Saved.LastPlayedDate ?? DateTimeOffset.UnixEpoch }, ProgressPoint.Decide(Guid.NewGuid(), 1, decision, [decision]), default);
            check(decision.Valid() && shelf.Saved!.PlaybackPositionTicks == option.Position && shelf.Saved.LastPlayedDate == seen,
                "resolving a conflict keeps the date of the chosen activity");
        }
        check(await Status("Movie", "2") == "Unknown", "a film without a known duration is not reported as missing");
        check(await Status("Series", "3", 1) == "Unknown", "a series whose files have no season is not reported as missing");
        check(await Status("Series", "4", 1) == "EpisodesAvailable" && await Status("Series", "4", 2) == "NotFound",
            "a season with no files is missing");
        check(await Status("Movie", "9") == "NotFound", "a title that is not in the catalog is missing");
        async Task<string> Both(string tmdb, string imdb) => (await api.Lookup(shelf.User, "D",
            AvailabilityQuery.From(new SeerrInput("Movie", ProviderIds: new() { ["Tmdb"] = tmdb, ["Imdb"] = imdb })), default)).Status;
        check(await Both("8", "tt0000008") == "Available" && await Both("9", "tt0000009") == "NotFound", "two IDs identify a film");
        check(await Both("8", "tt0000009") == "Unknown" && await Both("9", "tt0000008") == "Unknown",
            "a copy that only shares one of the IDs is not reported as missing");
    }

    // One poll of a linked Jellyfin where some titles cannot be written.
    internal static async Task Writes(Action<bool,string> check)
    {
        async Task Run(int films, Func<int, HttpStatusCode?> refuse, Action<Stock, CompatAccount, int> verify, int polls = 2,
            Stock? slow = null)
        {
            var root = Directory.CreateTempSubdirectory("sync-writes-");
            try
            {
                File.WriteAllText(Path.Combine(root.FullName, "sync.json"), System.Text.Json.JsonSerializer.Serialize(
                    new SyncConfig(true, "B", [], Jellyfin: [new("D", "https://d.test")])));
                var store = new SyncStore(root.FullName);
                var stock = slow ?? new Stock(films, refuse);
                var vault = new ProviderVault(new byte[32]);
                using var hub = new CompatHub(store) { Http = new HttpClient(stock), Vault = vault,
                    Limit = slow == null ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(1) };
                var (owner, other) = (Guid.NewGuid(), Guid.NewGuid());
                var link = new CompatAccount { Server = "D", Url = "https://d.test", Mode = "Merge", User = stock.User, Name = "Test", Rules = new() };
                link.Encrypted = vault.Lock(owner, 8, new("test-token", $"{link.Node:N}/{link.User:N}/{link.Url}", DateTimeOffset.MaxValue));
                store.Update(owner, a => { a.Jellyfin.Add(link); return true; });
                var points = Enumerable.Range(1, films).Select(n => ProgressPoint.New(other, n, new("Movie", new() { ["Tmdb"] = n.ToString() },
                    null, null, null, Stock.Hour, ""), 0, true, DateTimeOffset.UtcNow.AddHours(-1), [])).ToArray();
                for (var poll = 1; poll <= polls; poll++)
                {
                    await hub.Refresh(owner, true, () => Task.FromResult((new SyncPreview("B", 0, 0, 0, 0), new SyncFrame([other], points, []),
                        store.Read(owner, a => a.PolicyRevision))), (_, f) => f, default);
                    verify(stock, store.Read(owner, a => a.Jellyfin.Single()), poll);
                }
            }
            finally { root.Delete(true); }
        }
        await Run(4, n => n == 1 ? HttpStatusCode.InternalServerError : null, (stock, link, _) =>
            check(stock.Played.SetEquals([2, 3, 4]) && link.Error == null && link.Conflicts == 1, "a title that cannot be written does not stop the others"));
        await Run(5, n => n < 5 ? 0 : null, (stock, link, poll) =>
            check(stock.Played.Contains(5) == (poll == 2) && link.Error == null, "titles without an answer go last on the next poll"));
        // Three titles never answer. Another one fails once and is accepted from then on.
        var asked = new List<int>();
        var once = true;
        await Run(4, n =>
        {
            if (!asked.Contains(n)) asked.Add(n);
            if (asked.IndexOf(n) < 3) return 0;
            if (!once) return null;
            once = false;
            return HttpStatusCode.InternalServerError;
        }, (stock, link, poll) => check(poll < 4 || (stock.Played.Count == 1 && link.Error == null), "refused titles take turns"), 4);
        await Run(150, _ => null, (stock, link, _) => check(link.Error == "Offline" && stock.Posts == 0,
            "a server that is slow but answers cannot hold a poll for minutes"), 1, new Stock(150, _ => null) { PageDelay = 50 });
        var written = 0;
        await Run(40, _ => null, (stock, link, _) =>
        {
            check(stock.Played.Count > written && stock.Played.Count < 40 && link.Error == null, "slow writes continue on the next poll");
            written = stock.Played.Count;
        }, 2, new Stock(40, _ => null) { WriteDelay = 100 });
        await Run(3, _ => HttpStatusCode.Unauthorized, (stock, link, _) =>
            check(stock.Posts <= 2 && link.Error == "Authorization", "an invalid session stops the writes"));
    }

    // Quick Connect hands over a session only once.
    internal static async Task SignIn(Action<bool,string> check)
    {
        var root = Directory.CreateTempSubdirectory("sync-signin-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "sync.json"), System.Text.Json.JsonSerializer.Serialize(
                new SyncConfig(true, "B", [], Jellyfin: [new("D", "https://d.test")])));
            var store = new SyncStore(root.FullName);
            using var closed = new CancellationTokenSource();
            var stock = new Stock(1, _ => null) { OnSignIn = closed.Cancel };
            using var hub = new CompatHub(store) { Http = new HttpClient(stock), Vault = new ProviderVault(new byte[32]) };
            var owner = Guid.NewGuid();
            await hub.Start(owner, "D", "Merge", default);
            try { await hub.Poll(owner, "D", closed.Token); } catch (OperationCanceledException) { }
            check(store.Read(owner, a => a.Jellyfin.SingleOrDefault()?.User) == stock.User, "closing the page does not leave an unknown session open");
        }
        finally { root.Delete(true); }
    }

    // What the user changes while a poll of a slow server runs.
    // A and C are linked, and both are connected to the same account of D.
    internal static void Shared(Action<bool,string> check)
    {
        var root = Directory.CreateTempSubdirectory("sync-shared-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "sync.json"), System.Text.Json.JsonSerializer.Serialize(
                new SyncConfig(true, "C", [], Jellyfin: [new("D", "https://d.test")])));
            var store = new SyncStore(root.FullName);
            using var hub = new CompatHub(store) { Vault = new ProviderVault(new byte[32]) };
            var (owner, user) = (Guid.NewGuid(), Guid.NewGuid());
            Guid Id(int n) => new(n, 0, 0, new byte[8]);
            CompatAccount Session(int n, bool open = true) => new() { Node = Id(n), Server = "D", Url = "https://d.test", User = user,
                Mode = "Merge", Rules = open ? new() : new(0, 0) };
            store.Update(owner, a => { a.Jellyfin.Add(Session(5, false)); return true; });
            CompatAccount C() => store.Read(owner, a => a.Jellyfin.Single());
            SyncFrame From(int n, params string[] offline) =>
                new([], [], offline, Plain: CompatHub.Sessions(new() { Jellyfin = [Session(n)] }));
            check(CompatHub.Sessions(store.Read(owner, a => a)).Count == 0 && From(9).Plain!.Values.Single().Length == 64
                && !From(9).Plain!.Values.Single().Contains(user.ToString("N"), StringComparison.OrdinalIgnoreCase),
                "only open sessions are announced, without the user's ID");
            hub.Yield(owner, From(9));
            check(!C().Elsewhere, "a paused connection takes no turn");
            hub.Yield(owner, From(9), Id(5));
            check(C().Elsewhere, "a connection that opens waits for the one that another server already has");
            store.Update(owner, a => { a.Jellyfin.Single().Rules = new(); return true; });
            check(CompatHub.Sessions(store.Read(owner, a => a)).Count == 0 && System.Text.Json.JsonSerializer.Serialize(
                hub.Status(store.Read(owner, a => a))).Contains("\"Elsewhere\""), "it is not announced and the profile says why");
            hub.Yield(owner, new([], [], ["A"]));
            check(C().Elsewhere, "it keeps waiting while the other server does not answer");
            hub.Yield(owner, new([], [], []));
            check(C() is { Elsewhere: false, Rejoined: true }, "it resumes when the other one closes");
            hub.Yield(owner, From(9));
            check(!C().Elsewhere, "with both open, the lowest one stays");
            var movie = new MediaKey("Movie", new() { ["Tmdb"] = "900" }, null, null, null, 60000000000, "");
            var (film, mine) = (Guid.NewGuid(), ProgressPoint.New(Id(5), 1, new("Movie", new() { ["Tmdb"] = "900" }, null, null, null, 60000000000, ""),
                3000000000, false, DateTimeOffset.UtcNow, []));
            store.Update(owner, a => { a.Applied[film] = mine; return true; });
            var left = hub.Yield(owner, From(2) with { Nodes = [Id(5)], Points = [mine] });
            check(C().Elsewhere && left.Points.Length == 0 && store.Read(owner, a => a.Applied.Count == 0 && a.Baseline[film] == 3000000000),
                "the one that yields takes back what it had read, since the other brings it too");
            var there = ProgressPoint.New(Guid.NewGuid(), 7, movie, 9000000000, false, DateTimeOffset.UtcNow, []);
            var again = Session(5);
            var item = new CompatItem(Guid.NewGuid(), movie, 3000000000, false, DateTimeOffset.UtcNow.AddHours(-1));
            again.Observe([item], true);
            again.Observe([item with { Position = 9000000000, At = DateTimeOffset.UtcNow }], false, null, i => i.Same(there) ? there : null);
            check(again.Seen[item.Id].Point!.Id == there.Id && !again.Points().Any(), "what the other server wrote there is not new activity");
            again.Observe([item with { Position = 12000000000, At = DateTimeOffset.UtcNow }], false);
            check(again.Points().Single().Dominates(there), "playback that goes on there follows it");
            var both = SyncFrame.Join([From(2), From(9), From(2)]);
            check(both.Plain!.Count == 2 && SyncFrame.Join([new([], [], [])]).Plain == null, "announcements are joined");
        }
        finally { root.Delete(true); }
    }

    internal static async Task Closing(Action<bool,string> check)
    {
        async Task Run(Stock stock, Func<Stock, bool> ready, LinkRules? rules, Action<Stock, SyncAccount, int> verify)
        {
            var root = Directory.CreateTempSubdirectory("sync-closing-");
            try
            {
                File.WriteAllText(Path.Combine(root.FullName, "sync.json"), System.Text.Json.JsonSerializer.Serialize(
                    new SyncConfig(true, "B", [], Jellyfin: [new("D", "https://d.test")])));
                var store = new SyncStore(root.FullName);
                var fresh = Guid.NewGuid();
                check(store.Update(fresh, a => a.Node) == store.Read(fresh, a => a.Node), "preparing a link gives the account its identity");
                var vault = new ProviderVault(new byte[32]);
                using var hub = new CompatHub(store) { Http = new HttpClient(stock), Vault = vault };
                var (owner, other) = (Guid.NewGuid(), Guid.NewGuid());
                var link = new CompatAccount { Server = "D", Url = "https://d.test", Mode = "Merge", User = stock.User, Name = "Test", Rules = new() };
                link.Encrypted = vault.Lock(owner, 8, new("test-token", $"{link.Node:N}/{link.User:N}/{link.Url}", DateTimeOffset.MaxValue));
                store.Update(owner, a => { a.Jellyfin.Add(link); return true; });
                var points = Enumerable.Range(1, 60).Select(n => ProgressPoint.New(other, n, new("Movie", new() { ["Tmdb"] = n.ToString() },
                    null, null, null, Stock.Hour, ""), 0, true, DateTimeOffset.UtcNow.AddHours(-1), [])).ToArray();
                Task Poll(Guid account) => hub.Refresh(account, true, () => Task.FromResult((new SyncPreview("B", 0, 0, 0, 0),
                    new SyncFrame([other], points, []), store.Read(account, a => a.PolicyRevision))), (_, f) => f, default);
                var poll = Task.Run(() => Poll(owner));
                while (!ready(stock)) await Task.Delay(5);
                Guid neighbour;
                do neighbour = Guid.NewGuid(); while ((neighbour.GetHashCode() & 63) != (owner.GetHashCode() & 63));
                var quick = Task.WhenAll(hub.Manage(owner, "D", link.Node, rules), Poll(neighbour));
                check(await Task.WhenAny(quick, Task.Delay(1000)) == quick, "a slow server does not hold a change of its connection, nor other accounts");
                await quick;
                var posts = stock.Posts;
                await poll;
                verify(stock, store.Read(owner, a => a), posts);
                check(File.Exists(Path.Combine(root.FullName, "sync", owner.ToString("N") + ".json")) == (rules != null),
                    "a poll that ends later does not create a deleted account again");
            }
            finally { root.Delete(true); }
        }
        await Run(new Stock(60, _ => null) { WriteDelay = 50 }, s => s.Posts > 1, null, (stock, account, posts) =>
            check(account.Jellyfin.Count == 0 && stock.Posts <= posts + 1 && stock.Closed == 1, "disconnecting stops the writes and closes the session"));
        await Run(new Stock(60, _ => null) { PageDelay = 50 }, s => s.Pages > 1, null, (stock, account, _) =>
            check(account.Jellyfin.Count == 0 && stock.Posts == 0, "a poll ends well if its connection is removed while it reads"));
        await Run(new Stock(60, _ => null) { PageDelay = 50 }, s => s.Pages > 1, new(Send: 0, Receive: 0), (stock, account, _) =>
            check(account.Jellyfin.Single() is { LastSync: null, Error: null } && stock.Posts == 0, "what was read with the previous rules is discarded"));
    }

    internal static async Task Polls(Action<bool,string> check)
    {
        var (slow, quick) = (Guid.NewGuid(), Guid.NewGuid());
        var counts = new System.Collections.Concurrent.ConcurrentDictionary<Guid, int>();
        var release = new TaskCompletionSource();
        Task Poll(Guid owner)
        {
            counts.AddOrUpdate(owner, 1, (_, n) => n + 1);
            return owner == quick ? Task.CompletedTask : release.Task;
        }
        using var polls = new AccountPolls(2, Poll);
        for (var i = 0; i < 200 && counts.GetValueOrDefault(quick) < 3; i++)
        {
            polls.Start([slow, quick], default);
            await Task.Delay(10);
        }
        check(counts[quick] >= 3 && counts[slow] == 1, "an account with a slow server does not delay the others, nor runs twice at once");
        polls.Start([Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()], default);
        await Task.Delay(100);
        check(counts.Count == 3, "only some accounts run at the same time");
        release.SetResult();
        await polls.Stop();
        check(counts.Count == 5, "the accounts that wait run when others end");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        polls.Start([Guid.NewGuid()], stop.Token);
        await polls.Stop();
        check(counts.Count == 5, "nothing starts during shutdown");
    }

    private sealed class Stock(int films, Func<int, HttpStatusCode?> refuse) : HttpMessageHandler
    {
        internal const long Hour = 36000000000;
        internal readonly Guid User = Guid.NewGuid();
        internal readonly HashSet<int> Played = [];
        internal int Posts, PageDelay, WriteDelay, Pages, Closed;
        internal Action? OnSignIn;
        private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object State(int n) => new { PlaybackPositionTicks = 0, Played = Played.Contains(n) };
            var path = request.RequestUri!.AbsolutePath;
            object? body = null;
            if (path == "/Users/Me") body = new { Id = User };
            else if (path == "/Sessions/Logout") Closed++;
            else if (path == "/QuickConnect/Initiate") body = new { Code = "123456", Secret = "test-secret" };
            else if (path == "/QuickConnect/Connect") body = new { Authenticated = true };
            else if (path == "/Users/AuthenticateWithQuickConnect")
            {
                OnSignIn?.Invoke();
                await Task.Delay(20, ct);
                body = new { AccessToken = "test-token", User = new { Id = User, Name = "Test" } };
            }
            else if (path.StartsWith("/UserItems/"))
            {
                var n = Enumerable.Range(1, films).Single(n => path.Contains(Id(n).ToString("N")));
                if (request.Method == HttpMethod.Post)
                {
                    Posts++;
                    await Task.Delay(WriteDelay, ct);
                    if (refuse(n) is { } code) return code == 0 ? throw new TaskCanceledException() : new HttpResponseMessage(code);
                    Played.Add(n);
                }
                body = State(n);
            }
            else
            {
                var rows = request.RequestUri.Query.Contains("includeItemTypes=Series") ? [] : Enumerable.Range(1, films).Select(n => (object)new { Id = Id(n), Type = "Movie",
                    Name = "Film", ProviderIds = new { Tmdb = n.ToString() }, RunTimeTicks = Hour, UserData = State(n) }).ToArray();
                // Titles that tie have no fixed order from one page to the next.
                if (Pages % 2 == 1 && !request.RequestUri.Query.Contains("DateCreated")) Array.Reverse(rows);
                Pages++;
                await Task.Delay(PageDelay, ct);
                var first = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["startIndex"]!);
                body = new { TotalRecordCount = rows.Length, Items = PageDelay == 0 ? rows : rows.Skip(first).Take(1).ToArray() };
            }
            return new HttpResponseMessage { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body)) };
        }
    }

    // A Jellyfin that groups films into collections unless the query says otherwise.
    private sealed class Shelf : HttpMessageHandler
    {
        internal readonly Guid User = Guid.NewGuid();
        internal sealed record State(bool Played, long PlaybackPositionTicks, DateTimeOffset? LastPlayedDate);
        internal State? Saved;
        private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object Row(int id, string type, string? tmdb, long? ticks, int? parent = null, int? season = null, int? episode = null)
            {
                var row = new Dictionary<string, object> { ["Id"] = Id(id), ["Type"] = type, ["Name"] = "Title " + id,
                    ["ProviderIds"] = tmdb == null ? new() : id == 8 ? new Dictionary<string, string> { ["Tmdb"] = tmdb, ["Imdb"] = "tt0000008" }
                        : new Dictionary<string, string> { ["Tmdb"] = tmdb },
                    ["UserData"] = new { PlaybackPositionTicks = 0, Played = false } };
                if (ticks != null) row["RunTimeTicks"] = ticks;
                if (parent is { } show) row["SeriesId"] = Id(show);
                if (season != null) row["ParentIndexNumber"] = season;
                if (episode != null) row["IndexNumber"] = episode;
                object[] Video(int width) => [new { Type = "Audio" }, new { Type = "Video", Width = width, VideoRange = "SDR" }];
                if (id == 1) row["MediaStreams"] = Video(1920);
                if (id == 1 && request.RequestUri!.Query.Contains("MediaSources"))
                    row["MediaSources"] = new[] { new { RunTimeTicks = ticks, MediaStreams = Video(1920) }, new { RunTimeTicks = ticks, MediaStreams = Video(3840) } };
                return row;
            }
            if (request.RequestUri!.AbsolutePath.StartsWith("/UserItems/"))
            {
                // Like Jellyfin, accept names in any case and leave out empty values.
                if (request.Method == HttpMethod.Post)
                    Saved = System.Text.Json.JsonSerializer.Deserialize<State>(request.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult(),
                        System.Text.Json.JsonSerializerOptions.Web);
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(Saved ?? new(false, 0, null),
                    new System.Text.Json.JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull })) });
            }
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            const long hour = 36000000000;
            object[] rows = (query["includeItemTypes"], query["parentId"]) switch
            {
                ("Series", _) => [Row(3, "Series", "3", null), Row(4, "Series", "4", null), Row(5, "Series", null, null)],
                ("Episode", { } parent) when parent == Id(3).ToString("N") => [Row(31, "Episode", null, hour, 3)],
                ("Episode", _) => [Row(41, "Episode", null, hour, 4, 1, 1)],
                ("Movie,Episode", _) when query["collapseBoxSetItems"] == "false" => [Row(1, "Movie", "1", hour), Row(51, "Episode", "51", hour, 5, 1, 1)],
                _ => [query["collapseBoxSetItems"] == "false" ? Row(1, "Movie", "1", hour) : Row(7, "BoxSet", null, null), Row(2, "Movie", "2", null), Row(8, "Movie", "8", hour)]
            };
            if (query["ids"] is { } only) rows = rows.Where(r => ((Dictionary<string, object>)r)["Id"].Equals(Guid.Parse(only))).ToArray();
            object body = request.RequestUri.AbsolutePath == "/Users/Me" ? new { Id = User } : new { TotalRecordCount = rows.Length, Items = rows };
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body)) });
        }
    }

    private sealed class Plain : HttpMessageHandler
    {
        internal readonly Guid User = Guid.NewGuid(), Show = Guid.NewGuid();
        internal readonly List<string> Queries = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object body;
            if (request.RequestUri!.AbsolutePath == "/Users/Me") body = new { Id = User };
            else if (request.RequestUri.Query.Contains("includeItemTypes=Series"))
                body = new { TotalRecordCount = 1, Items = new[] { new { Id = Show, Type = "Series", Name = "Extended Family",
                    ProviderIds = new { Tvdb = "77" } } } };
            else
            {
                Queries.Add(request.RequestUri.Query);
                var paths = new[] { "/media/Film (2020)/Film - Extended.mkv", @"D:\media\Film\Film - Director's Cut.mkv", "/media/Extended Family/Film.mkv", null };
                object episode = new { Id = Guid.NewGuid(), Type = "Episode", Name = "Pilot", Path = "/media/Extended Family - S01E01 - Pilot.mkv",
                    SeriesId = Show, ParentIndexNumber = 1, IndexNumber = 1, RunTimeTicks = 12000000000,
                    UserData = new { PlaybackPositionTicks = 0, Played = false } };
                body = new { TotalRecordCount = paths.Length + 1, Items = paths.Select((p, n) =>
                {
                    var row = new Dictionary<string, object> { ["Id"] = Guid.NewGuid(), ["Type"] = "Movie", ["RunTimeTicks"] = 60000000000,
                        ["ProviderIds"] = new { Tmdb = (900 + n).ToString() }, ["UserData"] = new { PlaybackPositionTicks = 0, Played = false } };
                    if (p != null) row["Path"] = p;
                    return (object)row;
                }).Append(episode).ToArray() };
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(body, options: new()) });
        }
    }
}
