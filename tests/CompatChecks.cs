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
            check(agreed.SequenceEqual([(id, also)]), "an event already true on the other server is recorded as delivered");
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

        // Someone plays it again to exactly the same point.
        var level = new CompatAccount { Mode = "Merge", Rules = new() };
        level.InFlight[id] = known;
        level.Observe([halfway with { Position = 18000000000 }], false);
        var twice = ProgressPoint.New(here, 2, key, 18000000000, false, DateTimeOffset.UtcNow, [known]);
        foreach (var (item, same) in CompatHub.SelectWrites(level, [halfway with { Position = 18000000000 }], new([here], [twice], [], null)).Agreed) level.Agree(item, same, new());
        level.Observe([halfway with { Position = 30000000000 }], false);
        check(level.Points().Single() is { Position: 30000000000 } further && further.Dominates(twice), "what is played next follows the last event with the same state");
        var alone = new CompatAccount { Mode = "Merge", Rules = new() };
        alone.InFlight[id] = known;
        alone.Observe([halfway with { Position = 18000000000 }], false);
        alone.Agree(id, ProgressPoint.New(Guid.NewGuid(), 1, key, 18000000000, false, DateTimeOffset.UtcNow, []), new());
        alone.Observe([halfway with { Position = 30000000000 }], false);
        check(alone.Points().Single().Dominates(known), "but an event that does not know the older one does not take its place");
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
                    foreach (var (_, point) in plan.Agreed) account.Agree(id, point, new());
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
            static string Shown(object ticket) => System.Text.Json.JsonSerializer.Serialize(ticket);
            var first = Shown(await hub.Start(owner, "D", "Future", default));
            check(Shown(await hub.Start(owner, "D", "Merge", default)) == first, "a second click shows the same code");
            stock.Unknown = true;
            var refused = false;
            try { await hub.Poll(owner, "D", default); } catch (HttpRequestException) { refused = true; }
            stock.Unknown = false;
            check(refused && Shown(await hub.Start(owner, "D", "Future", default)) != first, "one that is not valid there any more is replaced");
            await hub.Start(owner, "D", "Merge", default);
            try { await hub.Poll(owner, "D", closed.Token); } catch (OperationCanceledException) { }
            check(store.Read(owner, a => a.Jellyfin.Single().Mode) == "Merge", "with what was chosen the last time");
            check(store.Read(owner, a => a.Jellyfin.SingleOrDefault()?.User) == stock.User, "closing the page does not leave an unknown session open");
        }
        finally { root.Delete(true); }
    }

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
                new([], [], offline, new() { [Id(n)] = 1 }, CompatHub.Sessions(new() { Jellyfin = [Session(n)] }));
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
            foreach (var (error, count) in new[] { ("Offline", 1), ("Authorization", 0) })
                check(hub.Announced(new() { Jellyfin = [new() { Node = Id(5), Server = "D", Url = "https://d.test", User = user, Rules = new(), Error = error }] }).Count == count,
                    "a session that was closed there does not keep the others waiting");
            hub.Yield(owner, new([], [], ["A"]));
            check(C().Elsewhere, "it keeps waiting while the other server does not answer");
            hub.Yield(owner, new([], [], [], Partial: true));
            check(C().Elsewhere, "also when nobody says which one it is");
            var resumed = hub.Yield(owner, new([], [], []));
            check(C() is { Elsewhere: false, Rejoined: true } && resumed.Offline.SequenceEqual(["D"]), "it resumes when the other one closes, and still has to read D");
            // A uses D and X is off. Only A matters, once it is known that A has it.
            var waits = Guid.NewGuid();
            store.Update(waits, a => { a.Jellyfin.Add(Session(5)); return true; });
            CompatAccount W() => store.Read(waits, a => a.Jellyfin.Single());
            var uses = From(2, "X") with { Nodes = [Id(70)], Holders = new() { [Id(2)] = Id(70) } };
            hub.Yield(waits, uses);
            check(W() is { Elsewhere: true } w && w.Holder == Id(70), "it knows who has it");
            hub.Yield(waits, new([], [], ["X", "A"]));
            check(W().Elsewhere, "it waits for that server");
            hub.Yield(waits, new([Id(70)], [], ["X"]));
            check(W() is { Elsewhere: false, Rejoined: true, Holder: null }, "but not for the ones that have nothing to do with it");
            check(hub.Announced(store.Read(waits, a => a)).Count == 1 && hub.Announced(new() { Jellyfin = [Session(5)] }).Count == 1, "a session that works is announced");
            // It was closed on D here, and a server with a higher ID uses the same account.
            var closed = Guid.NewGuid();
            store.Update(closed, a => { a.Jellyfin.Add(Session(5)); return true; });
            hub.Yield(closed, From(9));
            check(!store.Read(closed, a => a.Jellyfin.Single().Elsewhere), "the one with the lowest ID keeps it");
            store.Update(closed, a => { a.Jellyfin.Single().Error = "Authorization"; return true; });
            hub.Yield(closed, From(9));
            check(store.Read(closed, a => a.Jellyfin.Single().Elsewhere) && store.Read(closed, a => hub.Export(a, false, (_, f) => f)).Offline.Length == 0,
                "unless it cannot use it any more, and then nobody is told that D does not answer");
            var gone = Session(5);
            gone.Url = "https://old.test";
            check(hub.Announced(new() { Jellyfin = [gone] }).Count == 0, "one whose server was removed from the configuration is not");
            check(new LinkRules(0, 0).Inbound(uses).Holders == null && new LinkRules().Outbound(uses, waits).Holders!.Count == 1
                && SyncFrame.Join([uses, uses]).Holders!.Count == 1, "it travels with the announcement");
            hub.Yield(owner, From(9));
            check(!C().Elsewhere, "with both open, the lowest one stays");
            var movie = new MediaKey("Movie", new() { ["Tmdb"] = "900" }, null, null, null, 60000000000, "");
            var (film, mine) = (Guid.NewGuid(), ProgressPoint.New(Id(5), 1, new("Movie", new() { ["Tmdb"] = "900" }, null, null, null, 60000000000, ""),
                3000000000, false, DateTimeOffset.UtcNow, []));
            store.Update(owner, a => { a.Applied[film] = mine; return true; });
            var left = hub.Yield(owner, From(2) with { Nodes = [Id(5)], Points = [mine] });
            var next = ProgressPoint.New(Id(2), 2, movie, 4000000000, false, DateTimeOffset.UtcNow, []);
            check(C().Elsewhere && left.Points.Length == 0 && store.Read(owner, a => a.Applied[film]) is { Position: 3000000000 } start
                && start.Valid() && start.Id == mine.Id && next.Dominates(start), "what it had read continues with what the other one reads");
            // B has no connection to D. It received that activity through C, and now receives it through A.
            var third = Guid.NewGuid();
            store.Update(third, a => { a.Applied[film] = mine; return true; });
            hub.Yield(third, From(5));
            check(store.Read(third, a => a.Applied[film]).Origin == Id(5), "nothing changes while its session is open");
            hub.Yield(third, new([], [], ["C"]));
            check(store.Read(third, a => a.Applied[film]).Origin == Id(5) && store.Read(third, a => a.Plain.Count) == 1, "nor while nobody replaces it");
            hub.Yield(third, From(2));
            check(next.Dominates(store.Read(third, a => a.Applied[film])) && store.Read(third, a => a.Plain.Keys.Single()) == Id(2),
                "a third server also follows the one that stays");
            // The connection that takes over read D before it knew that it follows the one that closed.
            var fifth = Guid.NewGuid();
            var place = new CompatItem(Guid.NewGuid(), movie, mine.Position, false, mine.At);
            store.Update(fifth, a =>
            {
                a.Applied[film] = mine;
                a.Plain = From(5).Plain!;
                a.Jellyfin.Add(Session(2));
                a.Jellyfin[0].Observe([place], true, null, CompatHub.Shared(a));
                return true;
            });
            hub.Yield(fifth, From(2));
            var taken = store.Read(fifth, a => a);
            var onward = ProgressPoint.New(Id(8), 1, movie, 9000000000, false, DateTimeOffset.UtcNow, [taken.Applied[film]]);
            check(CompatHub.SelectWrites(taken.Jellyfin[0], [place], new([Id(8)], [onward], [])).Jobs.Count == 1, "later progress reaches D");
            // The copy there can be a little shorter. A position past its end would hide the title from the next reading.
            var shorter = place with { Media = movie with { Duration = movie.Duration - movie.Duration / 500 } };
            var nearEnd = ProgressPoint.New(Id(8), 2, movie, movie.Duration - movie.Duration / 1000, false, DateTimeOffset.UtcNow, [onward]);
            var over = ProgressPoint.New(Id(8), 3, movie, 0, true, DateTimeOffset.UtcNow, [nearEnd]);
            check(shorter.Media.Compatible(movie) && CompatHub.SelectWrites(taken.Jellyfin[0], [shorter], new([Id(8)], [nearEnd], [])).Jobs.Count == 0
                && CompatHub.SelectWrites(taken.Jellyfin[0], [shorter], new([Id(8)], [over], [])).Jobs.Count == 1,
                "the last seconds of a copy that is shorter there wait for the end");
            taken.Jellyfin[0].Observe([place with { Position = 12000000000, At = DateTimeOffset.UtcNow }], false);
            check(taken.Jellyfin[0].Points().Single().Dominates(taken.Applied[film]), "and what is played there continues it");
            // The one that stays had read D before the other one did, so what it offers is older.
            foreach (var minutes in new[] { 5, -5 })
            {
                var fourth = Guid.NewGuid();
                store.Update(fourth, a => { a.Applied[film] = mine; return true; });
                hub.Yield(fourth, From(5));
                var offered = ProgressPoint.New(Id(2), 2, movie, 2000000000, false, mine.At.AddMinutes(-minutes), []);
                hub.Yield(fourth, From(2) with { Nodes = [Id(2)], Points = [offered], Revisions = new() { [Id(2)] = 2 } });
                check(offered.Dominates(store.Read(fourth, a => a.Applied[film])) == minutes < 0, "an older reading does not take the place of a newer one");
                var reread = next with { Id = Guid.NewGuid(), Sequence = 3, Clock = new() { [Id(2)] = 3 } };
                hub.Yield(fourth, From(2) with { Nodes = [Id(2)], Points = [reread], Revisions = reread.Clock });
                check(reread.Dominates(store.Read(fourth, a => a.Applied[film])), "the next one does");
            }
            // The event keeps its order with the ones that others already had.
            ProgressPoint At(int node, long sequence, int minutes, params ProgressPoint[] after) =>
                ProgressPoint.New(Id(node), sequence, movie, minutes * 600000000L, false, DateTimeOffset.UtcNow.AddMinutes(minutes - 90), after);
            ProgressPoint Taken(ProgressPoint point, long counter = 1)
            {
                var a = new SyncAccount { Plain = From(5).Plain! };
                a.Applied[film] = point;
                a.Inherit(From(2).Plain!, new([], [], [], new() { [Id(2)] = counter }));
                return a.Applied[film];
            }
            var before = At(8, 3, 5);
            var eight = At(5, 5, 8, before);
            check(Taken(eight) is { } copy && copy.Valid() && copy.Origin == Id(2) && copy.Dominates(before)
                && At(9, 3, 12, eight) is { } beyond && beyond.Dominates(copy) && !copy.Dominates(beyond), "it keeps what it had replaced and what continues it");
            // X went on from what this same session had read long ago.
            var nine = At(8, 3, 9, At(2, 2, 8));
            var twenty = Taken(At(5, 4, 20), 2);
            check(!nine.Dominates(twenty) && !twenty.Dominates(nine) && At(2, 3, 25).Dominates(twenty), "an old event of the same session does not replace it");
            var twice = new SyncAccount { Plain = From(2).Plain! };
            twice.Applied[film] = Taken(eight);
            twice.Inherit(From(6).Plain!, new([], [], [], new() { [Id(6)] = 4 }));
            check(twice.Applied[film] is { } second && second.Valid() && second.Origin == Id(6) && At(9, 3, 12, eight).Dominates(second), "nor does another change forget it");
            check(new SyncFrame([], [Taken(At(5, 5, 8), 9)], []).Filter(new(Guid.NewGuid(), "x", "", Id(9), DateTimeOffset.UtcNow, [], null, new() { [Id(2)] = 3 })).Points.Length == 0,
                "a link from now on does not take it for later activity");
            // An open question stays open through the change, although nothing else came from D.
            var question = Guid.NewGuid();
            var (there15, here12) = (At(5, 5, 15), At(8, 5, 12));
            store.Update(question, a =>
            {
                a.Jellyfin.Add(Session(2));
                a.Jellyfin[0].Elsewhere = true;
                a.Plain = From(5).Plain!;
                a.Conflicts = [new(film, "Film", [there15, here12])];
                return true;
            });
            hub.Yield(question, new([Id(8)], [here12], []));
            store.Update(question, a =>
            {
                a.Jellyfin[0].Observe([new CompatItem(film, movie, there15.Position, false, there15.At)], true, a.Conflicts, CompatHub.Shared(a));
                return true;
            });
            check(store.Read(question, a => a.Jellyfin[0].Points().ToArray()) is [var asks] && asks.Id == there15.Id && asks.Valid()
                && ProgressPoint.Agreed(ProgressPoint.Heads([asks, here12])) == null, "the connection that takes over keeps asking it at once");
            // It waited from the start, and D was played after the other connection last read it.
            foreach (var mode in new[] { "Future", "Merge" })
            {
                var waited = Session(2);
                (waited.Mode, waited.Since, waited.Rejoined) = (mode, DateTimeOffset.UtcNow.AddDays(-1), true);
                var knows = new SyncAccount();
                knows.Applied[film] = eight;
                var old = new CompatItem(Guid.NewGuid(), movie with { Ids = new() { ["Tmdb"] = "901" } }, 3000000000, false, DateTimeOffset.UtcNow.AddDays(-9));
                waited.Read([new(film, movie, 25 * 600000000L, false, DateTimeOffset.UtcNow.AddMinutes(-5)), old], knows);
                check(waited.Points().Single(p => p.Media.Compatible(movie)) is { Historical: false } played && played.Dominates(eight), "what was played there meanwhile is new activity");
                check(waited.Points().Count(p => p.Historical) == (mode == "Merge" ? 1 : 0), "what was there before the connection is still history");
            }
            // D is connected again and still holds what everyone knows.
            var reconnected = Session(2);
            var before8 = new SyncAccount();
            before8.Applied[film] = eight;
            var place8 = new CompatItem(film, movie, eight.Position, false, eight.At);
            reconnected.Read([place8], before8);
            check(reconnected.Seen[film].Point!.Id == eight.Id, "connecting it again does not read the same state as another event");
            reconnected.Observe([place8 with { Position = 12 * 600000000L, At = DateTimeOffset.UtcNow }], false);
            check(reconnected.Points().Single().Dominates(eight), "and what follows continues it");
            foreach (var other in new[] { place8 with { Position = 3000000000, At = eight.At.AddDays(-1) }, place8 with { Position = 0, Played = true, At = eight.At.AddDays(-1) } })
            {
                var apart8 = Session(2);
                apart8.Read([other], before8);
                check(ProgressPoint.Heads([eight, .. apart8.Points()]).Length == 2 && CompatHub.SelectWrites(apart8, [other],
                    new([Id(5)], [eight], [])).Jobs.Count == 0, "a different state in a first reading is still for the user to decide");
            }
            // While the user had this connection paused, another one wrote there what everyone knows.
            var paused = Session(2);
            var written = At(8, 4, 8);
            paused.Read([place8 with { Position = 3000000000, At = eight.At.AddDays(-1) }], new());
            paused.Read([place8 with { At = written.At }], new() { Local = { [film] = written } });
            check(!paused.Points().Any() && paused.Seen[film].Point!.Id == written.Id, "the same state with the same date is the same event");
            paused.Read([place8 with { Position = 12 * 600000000L, At = DateTimeOffset.UtcNow }], new());
            check(paused.Points().Single().Dominates(written), "and what is played there continues it");
            // The one that takes over never received that event, and read the same state by itself.
            var alone = At(2, 2, 8) with { At = eight.At };
            var met = new SyncAccount { Plain = From(5).Plain! };
            met.Applied[film] = eight;
            met.Inherit(From(2).Plain!, new([Id(2)], [alone], [], new() { [Id(2)] = 2 }));
            var joined = met.Applied[film];
            check(joined.Valid() && ProgressPoint.Heads([joined, alone]).Single().Id == eight.Id && ProgressPoint.Heads([joined, alone, before]).Length == 1
                && At(9, 3, 12, joined).Dominates(alone) && At(9, 3, 12, alone).Dominates(joined) && At(2, 3, 12, alone).Dominates(joined)
                && ProgressPoint.Heads([joined, alone, At(9, 3, 12, eight)]).Length == 1, "whoever goes on from either of them continues both");
            check(new LinkRules(0, 0).Inbound(From(2)).Plain == null && new LinkRules(0, 0).Outbound(From(2), third).Plain == null
                && new LinkRules(1, 0).Inbound(From(2)).Plain!.Count == 1, "a paused link announces no sessions");
            var there = ProgressPoint.New(Guid.NewGuid(), 7, movie, 9000000000, false, DateTimeOffset.UtcNow, []);
            var again = Session(5);
            var item = new CompatItem(Guid.NewGuid(), movie, 3000000000, false, DateTimeOffset.UtcNow.AddHours(-1));
            again.Observe([item], true);
            again.Observe([item with { Position = 9000000000, At = DateTimeOffset.UtcNow }], false, null, _ => [there]);
            check(again.Seen[item.Id].Point!.Id == there.Id && !again.Points().Any(), "what the other server wrote there is not new activity");
            again.Observe([item with { Position = 12000000000, At = DateTimeOffset.UtcNow }], false);
            check(again.Points().Single().Dominates(there), "playback that goes on there follows it");
            // A closed its connection with D at 5 minutes, while A was at 15.
            var ahead = new SyncAccount();
            ahead.Applied[film] = there with { At = DateTimeOffset.UtcNow };
            foreach (var behind in new[] { item })
            {
                var takes = Session(5);
                takes.Observe([behind], true, null, CompatHub.Shared(ahead));
                check(!takes.Points().Any() && takes.Seen[behind.Id].Value == behind.Value, "what the other one had not replaced yet is not activity");
                check(CompatHub.SelectWrites(takes, [behind], new([there.Origin], [ahead.Applied[film]], [])).Jobs.Count == (behind.Played ? 0 : 1),
                    "it is replaced now, except for a mark");
                takes.Observe([behind with { Played = false, Position = 20000000000, At = DateTimeOffset.UtcNow.AddMinutes(1) }], false);
                check(takes.Points().Count() == (behind.Played ? 0 : 1), "later playback there counts, unless it was already watched");
            }
            // D was finished, nobody read it, and something else was played later on another server. Nobody may know about the mark.
            var done = item with { Position = 0, Played = true };
            var finished = Session(5);
            finished.Observe([done], false, null, CompatHub.Shared(ahead));
            check(finished.Points().SingleOrDefault() is { Played: true } end && ProgressPoint.Heads([end, ahead.Applied[film]]).Length == 2
                && CompatHub.SelectWrites(finished, [done], new([there.Origin], [ahead.Applied[film]], [])).Jobs.Count == 0, "a mark is not dropped without asking");
            // This connection had read it before it waited, or it was removed since.
            var known1 = Session(5);
            known1.Observe([done], true);
            known1.Observe([done], false, null, CompatHub.Shared(ahead));
            var unmarked = new SyncAccount();
            unmarked.Applied[film] = there with { Position = 0, ClearedCategory = 1, At = DateTimeOffset.UtcNow };
            var known2 = Session(5);
            known2.Observe([done], false, null, CompatHub.Shared(unmarked));
            check(!known1.Points().Any() && !known2.Points().Any(), "one that was already known is not asked again");
            unmarked.Applied[film] = unmarked.Applied[film] with { ClearedCategory = 2 };
            var known3 = Session(5);
            known3.Observe([done], false, null, CompatHub.Shared(unmarked));
            check(known3.Points().SingleOrDefault() is { Played: true }, "removing only the progress does not drop the mark");
            // D is further on than the last known event, which is newer but did not come from there.
            var apart = Session(5);
            var further = item with { Position = 18000000000 };
            apart.Observe([further], true, null, CompatHub.Shared(ahead));
            check(apart.Points().Single().Position == 18000000000 && CompatHub.SelectWrites(apart, [further],
                new([there.Origin], [ahead.Applied[film]], [])).Jobs.Count == 0, "progress there is never taken back without asking");
            // The same while the user was still being asked.
            var asked = new SyncAccount { Conflicts = [new(film, "Film", [ahead.Applied[film], mine])] };
            asked.Local[film] = ahead.Applied[film];
            var open = Session(5);
            open.Observe([item], true, null, CompatHub.Shared(asked));
            check(open.Seen[item.Id].Point!.Id == mine.Id && CompatHub.SelectWrites(open, [item],
                new([there.Origin], [ahead.Applied[film]], [])).Jobs.Count == 0, "an open question is not answered by the change");
            // Played on D after the other connection closed and before this one read it.
            var tomorrow = DateTimeOffset.UtcNow.AddMinutes(1);
            foreach (var later in new[] { item with { Position = 12000000000, At = tomorrow }, item with { Position = 0, Played = true, At = tomorrow } })
            {
                var after = Session(5);
                after.Observe([later], false, null, CompatHub.Shared(ahead));
                check(after.Points().Single().Dominates(there), "what was played there afterwards continues it");
            }
            // Removed on a linked server while D still held it.
            var removed = new SyncAccount();
            removed.Local[film] = ProgressPoint.New(Guid.NewGuid(), 1, movie, 0, false, DateTimeOffset.UtcNow, [there]) with { ClearedCategory = 2 };
            var kept = Session(5);
            kept.Observe([item], true, null, CompatHub.Shared(removed));
            check(!kept.Points().Any(), "progress that was removed does not come back");
            // Marked by hand on D, which keeps the date of the progress.
            var marked = Session(5);
            marked.Observe([item with { Position = 0, Played = true, At = there.At }], false, null, CompatHub.Shared(new() { Applied = { [film] = there } }));
            check(marked.Points().SingleOrDefault() is { Played: true } mark && mark.Dominates(there), "a mark set by hand there continues the progress");
            var watched = new SyncAccount();
            watched.Applied[film] = there with { Position = 0, Played = true };
            var replay = Session(5);
            replay.Observe([item with { At = tomorrow }], false, null, CompatHub.Shared(watched));
            check(!replay.Points().Any() && replay.Seen[item.Id].Value == -1, "watching it there again keeps its mark");
            // C had read 5 minutes in D before it had to wait. Then A read or played further, and closed its connection.
            foreach (var now in new[] { item, item with { Position = 9000000000, At = there.At } })
            {
                var returns = Session(5);
                returns.Observe([item], true);
                var stale = returns.Points().Single();
                returns.Rejoined = true;
                var account = new SyncAccount { Jellyfin = [returns] };
                account.Applied[film] = there with { At = DateTimeOffset.UtcNow };
                var sent = hub.Export(account, false, (_, f) => f);
                check(sent.Points.Length == 0 && sent.Offline.SequenceEqual(["D"]), "what it remembers of D is not shared until it reads it again");
                returns.Observe([now], false, null, CompatHub.Shared(account));
                returns.Rejoined = false;
                sent = hub.Export(account, false, (_, f) => f);
                check(!sent.Points.Any(p => p.Id == stale.Id) && sent.Offline.Length == 0, "its old event does not compete with what came later");
            }
            // Another connection used D while this one was paused, or while this server was off.
            foreach (var active in new[] { false, true })
            {
                var absent = Guid.NewGuid();
                store.Update(absent, a =>
                {
                    a.Jellyfin.Add(Session(5, active));
                    a.Jellyfin.Add(new() { Node = Id(6), Server = "E", Url = "https://e.test", User = Guid.NewGuid(), LastSync = DateTimeOffset.UtcNow });
                    return true;
                });
                CompatAccount Mine() => store.Read(absent, a => a.Jellyfin[0]);
                hub.Yield(absent, From(9));
                check(!Mine().Rejoined, "a connection that has not read D has nothing to correct");
                hub.Yield(absent, new([], [], []));
                store.Update(absent, a => { a.Jellyfin[0].LastSync = DateTimeOffset.UtcNow; a.Jellyfin[0].Next = DateTimeOffset.MaxValue; return true; });
                hub.Yield(absent, From(5));
                check(!Mine().Rejoined, "nor one that was alone");
                hub.Yield(absent, From(9));
                check(Mine() is { Rejoined: true, Elsewhere: false } && Mine().Next == default, "what another connection wrote in D meanwhile is not new activity");
                check(!store.Read(absent, a => a.Jellyfin[1].Rejoined), "which says nothing about another server");
                store.Update(absent, a => a.Jellyfin[0].Rejoined = false);
                hub.Yield(absent, From(9));
                check(!Mine().Rejoined, "it is only read again once, although the other one takes a poll to stop");
                hub.Yield(absent, new([], [], []));
                check(!Mine().Rejoined, "nothing changes when the other one stops");
                hub.Yield(absent, From(9));
                check(Mine().Rejoined, "and again if the other one returns");
            }
            // D still holds what the later progress covers.
            var covers = new SyncAccount();
            covers.Applied[film] = ProgressPoint.New(Guid.NewGuid(), 1, movie, 9500000000, false, DateTimeOffset.UtcNow, []);
            covers.Covered[film] = [there];
            var reads = Session(5);
            reads.Observe([item with { Position = there.Position, At = there.At }], false, null, CompatHub.Shared(covers));
            check(reads.Seen[item.Id].Point!.Id == there.Id && !reads.Points().Any(), "a covered event is recognized there");
            var both = SyncFrame.Join([From(2), From(9), From(2)]);
            check(both.Plain!.Count == 2 && SyncFrame.Join([new([], [], [])]).Plain == null, "announcements are joined");
        }
        finally { root.Delete(true); }
    }

    // What the user changes while a poll of a slow server runs.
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
        internal int Posts, PageDelay, WriteDelay, Pages, Closed, Codes;
        internal Action? OnSignIn;
        internal bool Unknown;
        private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            object State(int n) => new { PlaybackPositionTicks = 0, Played = Played.Contains(n) };
            var path = request.RequestUri!.AbsolutePath;
            object? body = null;
            if (path == "/Users/Me") body = new { Id = User };
            else if (path == "/Sessions/Logout") Closed++;
            else if (path == "/QuickConnect/Initiate") body = new { Code = (123456 + Codes++).ToString(), Secret = "test-secret" };
            else if (path == "/QuickConnect/Connect" && Unknown) return new HttpResponseMessage(HttpStatusCode.NotFound);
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
