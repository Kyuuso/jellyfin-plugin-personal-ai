using Jellyfin.Plugin.PersonalAI.Sync;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

// What reaches the lists of AniList and MyAnimeList, with a service that remembers what it is given.
internal static class EntryChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("sync-entries-");
        try
        {
            await Table(check, Path.Combine(root.FullName, "table"));
            foreach (var provider in new[] { 2, 4 })
            {
                await Send(check, new(Path.Combine(root.FullName, "send" + provider), provider));
                await Before(check, new(Path.Combine(root.FullName, "before" + provider), provider));
                await Again(check, provider, name => new(Path.Combine(root.FullName, name + provider), provider));
                await Fixes(check, new(Path.Combine(root.FullName, "fixes" + provider), provider));
            }
        }
        finally { root.Delete(true); }
    }

    // The download and what is kept of it.
    private static async Task Table(Action<bool, string> check, string folder)
    {
        var path = Path.Combine(folder, "anime-lists.json");
        var fake = new Services();
        AnimeLists Open(int least = 5, int hours = 0) => new(path, fake) { Least = least, Fresh = TimeSpan.FromHours(hours) };
        async Task<string> Try(AnimeLists lists)
        {
            try { return await lists.Update(default) ? "new" : "same"; }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException) { return "failed"; }
        }
        using (var lists = Open()) check(lists.Current == null && await Try(lists) == "new" && lists.Current!.Count > 5 && File.Exists(path), "the table is downloaded and kept");
        using (var lists = Open(hours: 20))
            check(lists.Current!.Sources(2, 101).Any() && await Try(lists) == "same" && fake.Downloads == 1, "and used after a restart, without asking for it again on the same day");
        using (var lists = Open())
        {
            var now = lists.Current;
            foreach (var bad in new[] { null, "", "<html>", "{}", AnimeChecks.Table[..^3], """{"tvdb_show:1:s1":{"mal:1":{"1":"1"}}}""" })
            {
                fake.Table = bad;
                check(await Try(lists) == "failed" && lists.Current == now, "a failure or something that is not the table changes nothing");
            }
            fake.Table = AnimeChecks.Table;
            check(new AnimeLists(path, fake).Current != null, "nor on disk");
        }
        using (var lists = Open(least: 1000)) check(await Try(lists) == "failed", "a table with very little is not one");
        File.WriteAllText(path, "{");
        using (var lists = Open()) check(lists.Current == null && await Try(lists) == "new" && lists.Current != null, "a damaged one is replaced");
    }

    // An account with one of the two services, in a server with the table of the other checks.
    private sealed class Lab
    {
        internal readonly Services Fake = new();
        internal readonly SyncStore Store;
        internal readonly ProviderHub Hub;
        internal readonly AnimeLists Lists;
        internal readonly Guid Owner = Guid.NewGuid();
        internal readonly int Provider;
        internal readonly List<ProgressPoint> Seen = [];
        internal (int, int)[] Shelf = [];
        internal int Asked;
        private int _sequence;

        internal Lab(string folder, int provider, bool table = true, int mask = 5)
        {
            Provider = provider;
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "sync.json"), JsonSerializer.Serialize(new SyncConfig(true, "A", [],
                new(AniListId: "1", MalId: "mal", MalRedirectUri: "http://localhost:8765/callback"))));
            Store = new(folder);
            var vault = new ProviderVault(RandomNumberGenerator.GetBytes(32));
            Lists = new(Path.Combine(folder, "anime-lists.json"), Fake) { Least = 5, Fresh = TimeSpan.Zero };
            if (table) Lists.Update(default).GetAwaiter().GetResult();
            Hub = new(Store, new HttpClient(Fake), vault, Lists);
            Store.Update(Owner, a =>
            {
                a.Providers.Add(new() { Provider = provider, Account = "1", Name = "Tester", Mask = mask, Minutes = 1, Starts = new() { [a.Node] = 0 },
                    Encrypted = vault.Lock(Owner, provider, new("fixture-token", "refresh", DateTimeOffset.UtcNow.AddDays(30), DateTimeOffset.UtcNow)) });
                return true;
            });
        }

        internal ProviderAccount Connection => Store.Read(Owner, a => a.Providers.Single());
        internal ProgressPoint Watch(MediaKey media, int days = 0)
        {
            var point = ProgressPoint.New(Store.Read(Owner, a => a.Node), ++_sequence, media, 0, true, DateTimeOffset.UtcNow.AddDays(-days), []);
            Seen.Add(point);
            Store.Update(Owner, a => { a.Local[point.Id] = point; return true; });
            return point;
        }
        // Watched before, and now again.
        internal void Replay(MediaKey media, int minutes = 0) => Store.Update(Owner, a =>
        {
            a.Replays[Guid.NewGuid()] = new(media, DateTimeOffset.UtcNow.AddMinutes(-minutes));
            return true;
        });
        internal async Task Cycle(int times = 1, Func<LinkRules, SyncFrame, SyncFrame>? restrict = null)
        {
            for (var i = 0; i < times; i++)
            {
                Store.Update(Owner, a => { a.Providers.Single().Next = a.Providers.Single().RetryAfter = default; return true; });
                var a = Store.Read(Owner, a => a);
                await Hub.Dispatch(Owner, new([a.Node], [.. Seen], []), a.PolicyRevision, false, restrict ?? ((_, f) => f), default, shelf: _ => { Asked++; return Shelf; });
            }
        }
        internal string State(ProgressPoint point) => Connection.Deliveries.GetValueOrDefault(point.Id)?.State ?? "-";
        internal string List(int entry) => Fake.Lists.TryGetValue(entry, out var e) ? $"{e.Status} {e.Progress}/{e.Count} x{e.Repeat}" : "-";
        internal string Asks => string.Join(" ", JsonSerializer.SerializeToElement(Hub.Status(Store.Read(Owner, a => a))).GetProperty("Connections")[0].GetProperty("Again")
            .EnumerateArray().Select(e => e.GetProperty("Entry") + ":" + e.GetProperty("Title")));
        // The entries of the table for each service.
        internal int Id(int aniList, int mal) => Provider == 2 ? aniList : mal;
    }

    private static readonly (string, string) Tvdb = ("Tvdb", "10");

    private static async Task Send(Action<bool, string> check, Lab lab)
    {
        void Is(string found, string expected, string why) => check(found == expected, $"{why} ({lab.Provider}): {found}");
        var (first, part, film, special) = (lab.Id(101, 201), lab.Id(102, 202), lab.Id(300, 400), lab.Id(190, 290));
        lab.Fake.Add(first, 12);
        lab.Fake.Add(part, 12);
        lab.Fake.Add(film, 1, film: true);
        lab.Fake.Add(special, 1);
        for (var n = 11; n <= 14; n++) lab.Watch(AnimeChecks.Ep(2, n, Tvdb));
        (lab.Fake.Lists[first].Status, lab.Fake.Lists[first].Progress) = ("watching", 10);
        await lab.Cycle();
        Is(lab.List(first) + ", " + lab.List(part), "completed 12/12 x0, watching 2/12 x0", "one season goes to its two entries");
        check(lab.Seen.All(p => lab.State(p) == "Confirmed"), "and all of them arrive");

        var movie = lab.Watch(AnimeChecks.Film(("Tmdb", "30")));
        var extra = lab.Watch(AnimeChecks.Ep(0, 1, Tvdb));
        await lab.Cycle();
        Is(lab.List(film) + ", " + lab.List(special) + $" {lab.State(movie)} {lab.State(extra)}", "completed 1/1 x0, completed 1/1 x0 Confirmed Confirmed", "a film and a special");

        // What is not in the table is never asked about, and waits for the next one.
        var requests = lab.Fake.Requests;
        var other = lab.Watch(AnimeChecks.Ep(1, 1, ("Tvdb", "500")));
        var old = lab.Watch(AnimeChecks.Ep(1, 2, ("Tvdb", "500")), days: 100);
        lab.Watch(AnimeChecks.Film(("Tmdb", "500")));
        await lab.Cycle(2);
        Is($"{lab.State(other)} {lab.State(old)} {lab.Fake.Requests - requests}", "Unknown Skipped 0", "a series that is not there");
        check(ProviderFlow.Mark(lab.Store.Read(lab.Owner, a => a), new([other.Origin], [other with { Services = 7 }], []), (_, f) => f, _ => true).Points.Single().Handled == 0,
            "what waits is not passed to the other servers as dealt with");
        await lab.Lists.Update(default);
        await lab.Cycle();
        Is($"{lab.State(other)} {lab.Fake.Requests - requests - 1}", "Unknown 0", "a new table without it");
        var id = lab.Id(150, 250);
        lab.Fake.Add(id, 12);
        lab.Fake.Table = AnimeChecks.Table.Replace("\"$meta\"", "\"tvdb_show:500:s1\": {\"anilist:150\": {\"1-12\": \"1-12\"}, \"mal:250\": {\"1-12\": \"1-12\"}}, \"$meta\"");
        await lab.Lists.Update(default);
        await lab.Cycle();
        Is($"{lab.State(other)} {lab.State(old)} {lab.List(id)}", "Confirmed Skipped watching 1/12 x0", "and one that has it");

        // Each episode waits for the ones before it in its entry, not in its season.
        var late = lab.Watch(AnimeChecks.Ep(2, 16, Tvdb));
        await lab.Cycle();
        Is(lab.State(late), "Gap", "one too soon");
        lab.Watch(AnimeChecks.Ep(2, 15, Tvdb));
        await lab.Cycle();
        Is(lab.State(late) + " " + lab.List(part), "Confirmed watching 4/12 x0", "goes after the one that was missing");
        var asked = lab.Asked;
        await lab.Cycle(3);
        check(lab.Asked == asked, "with nothing left, the library is not read");

        lab.Store.Update(lab.Owner, a => { a.Providers.Single().Mask = 4; return true; });
        movie = lab.Watch(AnimeChecks.Film(("Tmdb", "30")));
        await lab.Cycle();
        Is(lab.State(movie), "-", "films are apart from episodes");
    }

    // A server without the table, or that comes from the version that did not have it.
    private static async Task Before(Action<bool, string> check, Lab lab)
    {
        void Is(string found, string expected, string why) => check(found == expected, $"{why} ({lab.Provider}): {found}");
        var own = (AnimeTarget.Service(lab.Provider), "999");
        var (first, second) = (lab.Id(100, 200), lab.Id(101, 201));
        foreach (var id in new[] { first, second, 997, 999 }) lab.Fake.Add(id, 12);
        var wrong = lab.Watch(AnimeChecks.Ep(1, 1, Tvdb, own));
        var season = lab.Watch(AnimeChecks.Ep(2, 1, Tvdb, own));
        var right = lab.Watch(AnimeChecks.Ep(1, 1, ("Tvdb", "500"), (own.Item1, "997")));
        var old = lab.Watch(AnimeChecks.Ep(2, 2, Tvdb, own), days: 120);
        lab.Store.Update(lab.Owner, a =>
        {
            var p = a.Providers.Single();
            foreach (var (point, state) in new[] { (wrong, "Confirmed"), (season, "Skipped"), (right, "Confirmed"), (old, "Skipped") })
                p.Deliveries[point.Id] = new(state, DateTimeOffset.UtcNow.AddDays(-1), 0, point.Origin, point.Sequence);
            return true;
        });
        await lab.Cycle(3);
        Is($"{lab.List(first)}, {lab.List(second)}, {lab.List(997)}", "watching 1/12 x0, watching 1/12 x0, - 0/12 x0", "what the version before left out or sent to another entry goes now");
        Is(string.Join(" ", new[] { wrong, season, right, old }.Select(lab.State)), "Confirmed Confirmed Confirmed Skipped", "but not the rest");
        var requests = lab.Fake.Requests;
        lab.Store.Update(lab.Owner, a => { var p = a.Providers.Single(); p.Deliveries[season.Id] = p.Deliveries[season.Id] with { State = "Skipped" }; return true; });
        await lab.Lists.Update(default);
        await lab.Cycle(2);
        Is($"{lab.State(season)} {lab.Fake.Requests - requests - 1}", "Skipped 0", "only once");

        using var folder = new Temp();
        var bare = new Lab(folder.Path, lab.Provider, table: false);
        bare.Fake.Add(999, 12);
        bare.Fake.Add(second, 12);
        var (one, two) = (bare.Watch(AnimeChecks.Ep(1, 1, ("Tvdb", "500"), own)), bare.Watch(AnimeChecks.Ep(2, 1, Tvdb, own)));
        await bare.Cycle(2);
        Is($"{bare.State(one)} {bare.State(two)} {bare.List(999)}", "Confirmed Unknown watching 1/12 x0", "without a table, the first season goes to its own entry");
        await bare.Lists.Update(default);
        await bare.Cycle();
        Is($"{bare.State(two)} {bare.List(second)}", "Confirmed watching 1/12 x0", "and the others when there is one");
        // The identifier of the series is the one of a film.
        bare.Fake.Add(998, 1, film: true);
        var film = bare.Watch(AnimeChecks.Ep(1, 1, ("Tvdb", "501"), (own.Item1, "998")));
        await bare.Cycle();
        Is(bare.State(film) + " " + bare.List(998), "Skipped - 0/1 x0", "an episode is not a film");
    }

    private static async Task Again(Action<bool, string> check, int provider, Func<string, Lab> open)
    {
        void Is(string found, string expected, string why) => check(found == expected, $"{why} ({provider}): {found}");
        var lab = open("again");
        var id = lab.Id(101, 201);
        lab.Fake.Add(id, 12, "completed", 12, repeat: 1);
        lab.Replay(AnimeChecks.Ep(2, 5, Tvdb), 50);
        await lab.Cycle();
        Is(lab.Asks + lab.List(id), "completed 12/12 x1", "one episode alone is not a second viewing");
        lab.Replay(AnimeChecks.Ep(2, 1, Tvdb), 40);
        await lab.Cycle();
        Is(lab.Asks + " " + lab.List(id), $"{id}:Entry {id} completed 12/12 x1", "from the first one the profile asks, and nothing changes there");
        lab.Replay(AnimeChecks.Ep(2, 2, Tvdb), 30);
        var requests = lab.Fake.Requests;
        await lab.Cycle(3);
        Is($"{lab.Asks} {lab.Fake.Requests - requests}", $"{id}:Entry {id} 1", "meanwhile the service is asked only after something new");
        var session = lab.Connection.Authorization;
        lab.Hub.Answer(lab.Owner, provider, session, id, true);
        var twice = false;
        try { lab.Hub.Answer(lab.Owner, provider, session, id, true); } catch (InvalidOperationException) { twice = true; }
        await lab.Cycle();
        Is(lab.Asks + lab.List(id) + twice, "repeating 2/12 x1True", "with a yes it begins, with what was watched since");
        lab.Replay(AnimeChecks.Ep(2, 4, Tvdb), 20);
        await lab.Cycle();
        Is(lab.List(id), "repeating 2/12 x1", "one is missing");
        lab.Replay(AnimeChecks.Ep(2, 3, Tvdb), 10);
        await lab.Cycle();
        // The fifth was watched before the first one.
        Is(lab.List(id), "repeating 5/12 x1", "and with it go all");
        for (var n = 6; n <= 12; n++) lab.Replay(AnimeChecks.Ep(2, n, Tvdb), 1);
        await lab.Cycle(2);
        Is(lab.Asks + lab.List(id), "completed 12/12 x2", "the end counts one more");
        requests = lab.Fake.Requests;
        await lab.Cycle(3);
        check(lab.Fake.Requests == requests, "and nothing else is asked");

        lab = open("no");
        lab.Fake.Add(id, 12, "completed", 12);
        lab.Replay(AnimeChecks.Ep(2, 1, Tvdb), 40);
        await lab.Cycle();
        lab.Hub.Answer(lab.Owner, provider, lab.Connection.Authorization, id, false);
        lab.Store.Update(lab.Owner, a => { a.Replays[Guid.NewGuid()] = new(AnimeChecks.Ep(2, 2, Tvdb), DateTimeOffset.UtcNow.AddSeconds(1)); return true; });
        await lab.Cycle(2);
        Is(lab.Asks + lab.List(id), "completed 12/12 x0", "with a no it stays, also with the next episodes");

        lab = open("there");
        lab.Fake.Add(id, 12, "repeating", 3, repeat: 4);
        lab.Fake.Add(lab.Id(300, 400), 1, "completed", 1, film: true);
        lab.Replay(AnimeChecks.Ep(2, 4, Tvdb), 40);
        lab.Replay(AnimeChecks.Film(("Tmdb", "30")), 40);
        lab.Replay(AnimeChecks.Ep(1, 1, ("Tvdb", "500")), 40);
        await lab.Cycle();
        Is(lab.List(id) + " " + lab.Asks, $"repeating 4/12 x4 {lab.Id(300, 400)}:Entry {lab.Id(300, 400)}", "what is already being watched again there goes on without asking");
        lab.Hub.Answer(lab.Owner, provider, lab.Connection.Authorization, lab.Id(300, 400), true);
        await lab.Cycle();
        Is(lab.List(lab.Id(300, 400)), "completed 1/1 x1", "a film begins and ends");
        lab.Fake.Lists[id].Status = "completed";
        lab.Replay(AnimeChecks.Ep(2, 1, Tvdb));
        await lab.Cycle();
        Is(lab.Asks + lab.List(id), "completed 4/12 x4", "one that the user has closed there is over");

        lab = open("apart");
        lab.Fake.Add(id, 12, "completed", 12);
        lab.Replay(AnimeChecks.Ep(2, 1, Tvdb), 40);
        await lab.Cycle(restrict: (_, f) => f with { Points = [] });
        Is(lab.Asks + lab.Fake.Requests, "1", "an excluded library is not looked at");
        lab = open("late");
        lab.Fake.Add(id, 12, "completed", 12);
        lab.Replay(AnimeChecks.Ep(2, 1, Tvdb), 60 * 24 * 40);
        await lab.Cycle();
        Is(lab.Asks + lab.Fake.Requests, "1", "nor what was watched too long ago");
        // The answer of the service to the change is lost.
        lab = open("lost");
        lab.Fake.Add(id, 12, "completed", 12);
        lab.Replay(AnimeChecks.Ep(2, 1, Tvdb) with { Last = 12 }, 5);
        await lab.Cycle();
        lab.Hub.Answer(lab.Owner, provider, lab.Connection.Authorization, id, true);
        lab.Fake.Lose = true;
        await lab.Cycle();
        await lab.Cycle(2);
        Is(lab.Asks + lab.List(id), "completed 12/12 x2", "an answer that is lost");
    }

    private static async Task Fixes(Action<bool, string> check, Lab lab)
    {
        void Is(string found, string expected, string why) => check(found == expected, $"{why} ({lab.Provider}): {found}");
        var (table, mine) = (lab.Id(101, 201), 700);
        lab.Fake.Add(table, 12);
        lab.Fake.Add(mine, 6);
        var (one, two) = (lab.Watch(AnimeChecks.Ep(2, 1, Tvdb)), lab.Watch(AnimeChecks.Ep(2, 2, Tvdb)));
        await lab.Cycle();
        var session = lab.Connection.Authorization;
        AnimeFix Fix(int entry, int from = 1, int start = 1) => new(lab.Provider, "Episode", new() { ["Tvdb"] = "10" }, 2, from, entry, start, "");
        async Task<string> Try(AnimeFix fix, Guid? with = null)
        {
            try { return await lab.Hub.Fix(lab.Owner, with ?? session, fix, default); } catch (InvalidOperationException ex) { return ex.Message; }
        }
        Is(await Try(Fix(404)) + " " + await Try(Fix(mine, start: 7)) + " " + lab.Store.Read(lab.Owner, a => a.Fixes.Count), "NoEntry NoEntry 0", "an entry that does not exist, or that is shorter");
        check(await Try(Fix(mine), Guid.NewGuid()) != "Entry 700" && lab.Store.Read(lab.Owner, a => a.Fixes.Count) == 0, "a page with an old session cannot correct anything");
        Is(await Try(Fix(mine)), "Entry 700", "the title of the entry comes back");
        await lab.Cycle();
        Is($"{lab.List(mine)}, {lab.List(table)} {lab.State(one)} {lab.State(two)}", "watching 2/6 x0, watching 2/12 x0 Confirmed Confirmed", "what was sent goes to the right one, and the other stays");
        await Try(Fix(0, from: 3));
        var three = lab.Watch(AnimeChecks.Ep(2, 3, Tvdb));
        await lab.Cycle();
        Is(lab.State(three) + " " + lab.List(mine), "Unknown watching 2/6 x0", "from the third nothing is sent");
        await Try(Fix(mine, from: 3, start: 3));
        await lab.Cycle();
        Is(lab.State(three) + " " + lab.List(mine) + " " + lab.Store.Read(lab.Owner, a => a.Fixes.Count), "Confirmed watching 3/6 x0 2", "the same episode has only one correction");
        await lab.Hub.Unfix(lab.Owner, session, Fix(0), default);
        await lab.Cycle();
        Is(lab.List(table) + " " + lab.Store.Read(lab.Owner, a => a.Fixes.Count), "watching 3/12 x0 0", "without them, the table counts again");
        check(new SyncStore(lab.Folder()).Read(lab.Owner, a => a.Providers.Single().Mapped), "and everything is saved");
    }

    private static string Folder(this Lab lab) => Path.GetDirectoryName((string)typeof(SyncStore).GetField("_folder", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(lab.Store)!)!;

    private sealed class Temp : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("sync-entries-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }

    internal sealed class Services : HttpMessageHandler
    {
        internal sealed class Item { internal int Count, Progress, Repeat; internal string Status = "-"; internal bool Film; }
        internal readonly Dictionary<int, Item> Lists = [];
        internal string? Table = AnimeChecks.Table;
        internal int Downloads, Requests;
        internal bool Lose;

        internal void Add(int id, int count, string status = "-", int progress = 0, int repeat = 0, bool film = false) =>
            Lists[id] = new() { Count = count, Status = status, Progress = progress, Repeat = repeat, Film = film };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            static HttpResponseMessage Answer(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
            var uri = request.RequestUri!;
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            if (uri.Scheme != "https") throw new InvalidOperationException("not encrypted");
            if (uri.Host == "github.com")
            {
                Downloads++;
                if (request.Headers.Authorization != null || body != "") throw new InvalidOperationException("the table is asked for with nothing else");
                return Table == null ? new(HttpStatusCode.BadGateway) : Answer(Table);
            }
            if (request.Headers.Authorization?.Parameter != "fixture-token") throw new InvalidOperationException("authorization");
            HttpResponseMessage Saved(string text)
            {
                if (!Lose) return Answer(text);
                Lose = false;
                throw new HttpRequestException(HttpRequestError.ResponseEnded);
            }
            if (uri.Host == "graphql.anilist.co")
            {
                var json = JsonSerializer.Deserialize<JsonElement>(body);
                var values = json.GetProperty("variables");
                if (!Lists.TryGetValue(values.GetProperty("id").GetInt32(), out var item)) return new(HttpStatusCode.NotFound);
                if (json.GetProperty("query").GetString()!.StartsWith("mutation", StringComparison.Ordinal))
                {
                    item.Progress = values.GetProperty("n").GetInt32();
                    if (values.TryGetProperty("s", out var s)) item.Status = s.GetString() switch { "CURRENT" => "watching", "COMPLETED" => "completed", "REPEATING" => "repeating", _ => throw new InvalidOperationException() };
                    if (values.TryGetProperty("r", out var r)) item.Repeat = r.GetInt32();
                    return Saved(JsonSerializer.Serialize(new { data = new { SaveMediaListEntry = new { progress = item.Progress } } }));
                }
                return Answer(JsonSerializer.Serialize(new { data = new { Media = new { episodes = item.Count, format = item.Film ? "MOVIE" : "TV", title = new { userPreferred = "Entry " + values.GetProperty("id") },
                    mediaListEntry = item.Status == "-" ? null : new { progress = item.Progress, status = item.Status == "watching" ? "CURRENT" : item.Status.ToUpperInvariant(), repeat = item.Repeat } } } }));
            }
            if (uri.Host != "api.myanimelist.net" || !Lists.TryGetValue(int.Parse(uri.Segments[3].Trim('/')), out var anime)) return new(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Patch)
            {
                var form = QueryHelpers.ParseQuery(body);
                anime.Progress = int.Parse(form["num_watched_episodes"]!);
                if (form.TryGetValue("status", out var status)) anime.Status = status!;
                if (form.TryGetValue("is_rewatching", out var again))
                {
                    if (anime.Status is not ("completed" or "repeating")) throw new InvalidOperationException("only a completed one");
                    anime.Status = again == "true" ? "repeating" : "completed";
                }
                if (form.TryGetValue("num_times_rewatched", out var times)) anime.Repeat = int.Parse(times!);
                return Saved(JsonSerializer.Serialize(new { num_episodes_watched = anime.Progress }));
            }
            if (!Uri.UnescapeDataString(uri.Query).Contains("my_list_status{is_rewatching,num_times_rewatched}")) throw new InvalidOperationException("fields");
            var id = int.Parse(uri.Segments[3]);
            object data = anime.Status == "-" ? new { id, title = "Entry " + id, media_type = anime.Film ? "movie" : "tv", num_episodes = anime.Count }
                : new { id, title = "Entry " + id, media_type = anime.Film ? "movie" : "tv", num_episodes = anime.Count, my_list_status = new { status = anime.Status == "repeating" ? "completed" : anime.Status,
                    num_episodes_watched = anime.Progress, is_rewatching = anime.Status == "repeating", num_times_rewatched = anime.Repeat } };
            return Answer(JsonSerializer.Serialize(data));
        }
    }
}
