using System.Security.Claims;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.PersonalAI;
using Jellyfin.Plugin.PersonalAI.Sync;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

// What an agent proposes and what the user confirms and undoes, through the real controller.
internal static class ImportChecks
{
    private sealed class Movie : MediaBrowser.Controller.Entities.Movies.Movie
    {
        internal bool Hidden;
        public override bool IsVisibleStandalone(User user) => !Hidden;
    }

    internal static void Run(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("imports-").FullName;
        try { Run(check, folder); }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(folder, true);
        }
    }

    private static void Run(Action<bool, string> check, string folder)
    {
        var user = new User("demo", "auth", "reset");
        user.AddDefaultPermissions();
        user.AddDefaultPreferences();
        Movie New(string name, string tmdb, Guid? main = null)
        {
            var film = new Movie { Id = Guid.NewGuid(), Name = name, ProductionYear = 2020, PrimaryVersionId = main, RunTimeTicks = TimeSpan.TicksPerHour };
            film.ProviderIds["Tmdb"] = tmdb;
            return film;
        }
        var main = New("Versions", "87001");
        var other = New("Versions", "87001", main.Id);
        main.LinkedAlternateVersions = [new LinkedChild { ItemId = other.Id }];
        var plain = Enumerable.Range(1, 4).Select(i => New("Film " + i, (100 + i).ToString())).ToArray();
        List<Movie> films = [main, other, .. plain];
        var states = films.ToDictionary(f => f.Id, f => new UserItemData { Key = f.Id.ToString() });
        Action? saved = null;
        var data = Double.Of<IUserDataManager>(
            ("GetUserDataBatch", a => ((IReadOnlyList<BaseItem>)a[0]!).ToDictionary(i => i.Id, i => states[i.Id])),
            ("GetUserData", a => states[((BaseItem)a[1]!).Id]),
            // The version that was played last speaks for the title.
            ("GetResumeUserDataBatch", a => ((IReadOnlyList<BaseItem>)a[0]!).Where(i => i.Id == main.Id && (states[main.Id].Played || states[other.Id].Played)).ToDictionary(i => i.Id,
                _ => new[] { main, other }.Where(f => states[f.Id].Played).MaxBy(f => states[f.Id].LastPlayedDate) is { } last ? new VersionResumeData(last.Id, states[last.Id]) : null!)),
            ("SaveUserData", a =>
            {
                var id = ((BaseItem)a[1]!).Id;
                if (a[2] is UserItemData whole) states[id] = whole;
                else (states[id].Played, states[id].PlaybackPositionTicks) = (((UpdateUserItemDataDto)a[2]!).Played!.Value, ((UpdateUserItemDataDto)a[2]!).PlaybackPositionTicks!.Value);
                saved?.Invoke();
                return null;
            }));
        var library = Double.Of<ILibraryManager>(("GetItemById", a => films.Find(f => f.Id == (Guid)a[0]!)),
            ("GetLinkedAlternateVersions", a => ((BaseItem)a[0]!).Id == main.Id ? new Video[] { other } : []),
            ("GetUserRootFolder", _ => new Folder()),
            ("GetItemsResult", a => new QueryResult<BaseItem>(films.Where(f => ((InternalItemsQuery)a[0]!).ItemIds.Contains(f.Id)).ToArray<BaseItem>())),
            ("ConfigureUserAccess", a => { ((InternalItemsQuery)a[0]!).TopParentIds = [Guid.NewGuid()]; return null; }));
        BaseItem.LibraryManager = library;
        var database = new Database(Path.Combine(folder, "library.db"), films);
        var keys = new AccessStore(Path.Combine(folder, "keys.json"));
        var imports = new ImportStore(Path.Combine(folder, "imports"));
        var sync = new SyncStore(folder);
        var users = Double.Of<IUserManager>(("GetUserById", _ => user));
        using var services = new ServiceCollection().AddSingleton(sync)
            .AddSingleton(new SyncLibrary(users, library, data, Double.Of<ISessionManager>(), database, sync)).BuildServiceProvider();
        using var seerr = new SeerrHub(Path.Combine(folder, "requests"), keys, null, null);
        PersonalAIController Open(string? key = null)
        {
            var http = new DefaultHttpContext { RequestServices = services };
            if (key != null) http.Request.Headers["X-AI-Key"] = key;
            http.User = new(new ClaimsIdentity([new Claim("Jellyfin-UserId", user.Id.ToString("N")), new Claim("Jellyfin-IsApiKey", "False")], "test"));
            return new(keys, imports, users, library, data, Double.Of<INetworkManager>(), Double.Of<ITVSeriesManager>(), database, seerr)
                { ControllerContext = new() { HttpContext = http } };
        }
        static int Status(IActionResult result) => result switch { ObjectResult o => o.StatusCode ?? 200, StatusCodeResult s => s.StatusCode, _ => 0 };
        static JsonElement Body(IActionResult result) => JsonSerializer.SerializeToElement(((ObjectResult)result).Value);
        check(keys.TryIssue(user.Id, "Agent", new(Library: true, WritePlayed: true, WriteRatings: true), out var issued), "a key that can propose");
        string Marks(params Movie[] of) => string.Join(" ", of.Select(f => states[f.Id].Played ? "seen" : "new"));
        string Ratings() => string.Join(" ", plain.Select(f => states[f.Id].Rating?.ToString() ?? "-"));
        JsonElement Propose(params ImportInput[] rows) => Body(Open(issued!.Key).Propose(new(rows)));
        static ImportInput By(Movie film, bool? played = null, double? rating = null) => new("Movie", film.Id.ToString("N"), Played: played, Rating: rating);
        static string Found(JsonElement answer) => string.Join(" ", answer.GetProperty("Items").EnumerateArray().Select(i => i.GetProperty("Status").GetString()));
        string Shown(Guid batch)
        {
            var view = Body(Open().Preview(batch));
            return $"{view.GetProperty("Rows").GetArrayLength()} kept {view.GetProperty("Kept")} hidden {view.GetProperty("Hidden")}";
        }

        // One title of a finished batch is deleted, changes its data in the catalog, changes its rating, or cannot be opened.
        Guid Rate()
        {
            foreach (var film in plain) states[film.Id].Rating = null;
            var batch = Propose([.. plain.Select(p => By(p, rating: 9))]).GetProperty("Id").GetGuid();
            check(Status(Open().Confirm(batch)) == 204 && Ratings() == "9 9 9 9", "a batch is applied");
            return batch;
        }
        var id = Rate();
        films.Remove(plain[3]);
        check(Shown(id) == "3 kept 1 hidden 0", $"a finished batch can be seen after deleting a title: {Shown(id)}");
        check(Status(Open().Undo(id)) == 204 && Ratings() == "- - - 9", $"and the rest is undone: {Ratings()}");
        JsonElement Listed(Guid batch) => Body(Open().ListImports()).EnumerateArray().Single(b => b.GetProperty("Id").GetGuid() == batch);
        check(Shown(id) == "3 kept 0 hidden 0" && Listed(id).GetProperty("Matched").GetInt32() == 3 && Status(Open().Undo(id)) == 409,
            "once, and what was undone stays in the history");
        films.Remove(plain[2]);
        check(Shown(id) == "2 kept 0 hidden 0", "also after deleting another one");
        films.AddRange([plain[2], plain[3]]);

        id = Rate();
        plain[1].ProviderIds["Imdb"] = "tt1234567";
        states[plain[2].Id].Rating = 4;
        check(Shown(id) == "2 kept 2 hidden 0" && Status(Open().Undo(id)) == 204 && Ratings() == "- 9 4 -", $"what changed since then stays: {Ratings()}");

        id = Rate();
        plain[0].Hidden = true;
        foreach (var film in plain[1..]) states[film.Id].Rating = 5;
        check(Shown(id) == "0 kept 3 hidden 1" && Status(Open().Undo(id)) == 409 && imports.Get(user.Id, id) is { Status: "Applied", Rows.Length: 4 },
            "with nothing to undo now, the batch stays as it was");
        states[plain[1].Id].Rating = 9;
        check(Status(Open().Undo(id)) == 204 && Ratings() == "9 - 5 5" && imports.Get(user.Id, id) is { Status: "Applied", Rows.Length: 1 }, "a title that cannot be opened now is left for later");
        plain[0].Hidden = false;
        check(Status(Open().Undo(id)) == 204 && Ratings() == "- - 5 5" && imports.Get(user.Id, id)!.Status == "Undone", "and is undone then");

        // The user plays the second title while the first one is written.
        id = Propose(By(plain[0], true), By(plain[1], true), By(plain[2], true)).GetProperty("Id").GetGuid();
        saved = () => states[plain[1].Id].PlaybackPositionTicks = 5;
        check(Status(Open().Confirm(id)) == 409 && Marks(plain) == "seen new new new", $"an import stops at a title that has just changed: {Marks(plain)}");
        saved = null;
        check(Status(Open().Undo(id)) == 204 && Marks(plain) == "new new new new" && states[plain[1].Id].PlaybackPositionTicks == 5, "and what it had written can be undone");
        states[plain[1].Id].PlaybackPositionTicks = 0;

        // The two versions of a film are in different libraries, so the agent sees both.
        var both = Propose(By(other, true), By(main, true), By(plain[0], true));
        check(Found(both) == "Duplicate Matched Matched" && both.GetProperty("Skipped").GetInt32() == 1, $"a mark is of the whole title: {Found(both)}");
        id = both.GetProperty("Id").GetGuid();
        check(Status(Open().Confirm(id)) == 204 && Marks(main, other, plain[0]) == "seen seen seen", "and the batch can be confirmed");
        check(Status(Open().Undo(id)) == 204 && Marks(main, other, plain[0]) == "new new new", "and undone");
        check(Found(Propose(By(main, true), By(other, false))) == "Duplicate Duplicate", "nobody knows which one is right when they differ");
        check(Found(Propose(By(main, rating: 8), By(other, rating: 6))) == "Matched Matched", "each version has its own rating");

        // Jellyfin shows it as played because of the other version.
        states[other.Id] = new() { Key = "o", Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow.AddDays(-1) };
        sync.Update(user.Id, a => true);
        id = Propose(By(main, false)).GetProperty("Id").GetGuid();
        var row = Body(Open().Preview(id)).GetProperty("Rows")[0];
        check(row.GetProperty("Before").GetProperty("Played").GetBoolean() && !row.GetProperty("After").GetProperty("Played").GetBoolean()
            && Listed(id).GetProperty("Changes").GetInt32() == 1,
            "the change of a title that was only played in another version is shown");
        // Watched again before the user confirms.
        states[other.Id].LastPlayedDate = DateTime.UtcNow;
        check(Status(Open().Confirm(id)) == 204 && Marks(main, other) == "new new", "and done");
        check(Status(Open().Undo(id)) == 204 && Marks(main, other) == "new seen" && sync.Read(user.Id, a => a.Imported[main.Id]) == -1, "and undone, which is no activity");
        // The other version is played in the meantime, which is activity and must not become part of the import.
        var film40 = TimeSpan.FromMinutes(40).Ticks;
        void Pause(long position)
        {
            states[main.Id] = new() { Key = "m", PlaybackPositionTicks = position, PlayCount = 1, LastPlayedDate = DateTime.UtcNow };
            sync.Update(user.Id, a => a.Track(main.Id, new("Movie", new() { ["Tmdb"] = "87001" }, null, null, null, TimeSpan.FromHours(2).Ticks, ""), new(false, position, DateTimeOffset.UtcNow), false));
        }
        bool Kept() => states[main.Id].PlaybackPositionTicks == film40 && sync.Read(user.Id, a => a.Local[main.Id].Value == film40 && !a.Imported.ContainsKey(main.Id));
        id = Propose(By(main, false)).GetProperty("Id").GetGuid();
        Pause(film40);
        check(Status(Open().Confirm(id)) == 409 && Marks(main, other) == "new seen" && Kept(), "a title played since the proposal is newer than it");
        check(Status(Open().Discard(id)) == 204, "which can be rejected");
        states[main.Id] = new() { Key = "m" };
        id = Propose(By(main, false)).GetProperty("Id").GetGuid();
        check(Status(Open().Confirm(id)) == 204 && Marks(main, other) == "new new", "another one is applied");
        Pause(film40);
        check(Shown(id) == "0 kept 1 hidden 0" && Status(Open().Undo(id)) == 409 && Marks(main, other) == "new new" && Kept(), $"what is played after it stays: {Shown(id)}");

        // The access to the service expires while a batch waits, and the user authorizes the same account again.
        var service = new ProviderAccount { Provider = 2, Name = "Test", Account = "77" };
        sync.Update(user.Id, a => { a.Providers.Add(service); return true; });
        Guid Bring()
        {
            states[plain[1].Id].Rating = null;
            var batch = imports.Get(user.Id, Propose(By(plain[1], rating: 7)).GetProperty("Id").GetGuid())!;
            imports.Save(user.Id, batch with { KeyId = Guid.Empty, ServiceAccount = service.Owner });
            return batch.Id;
        }
        id = Bring();
        sync.Update(user.Id, a => { a.Providers[0].Authorization = Guid.NewGuid(); return true; });
        check(Status(Open().Confirm(id)) == 204 && states[plain[1].Id].Rating == 7, "what a service brought can be confirmed after authorizing it again");
        id = Bring();
        sync.Update(user.Id, a => { a.Providers[0].Account = "78"; return true; });
        check(Status(Open().Confirm(id)) == 409, "but not with another account");
        sync.Update(user.Id, a => { a.Providers.Clear(); return true; });
        check(Status(Open().Confirm(id)) == 409 && states[plain[1].Id].Rating == null && Status(Open().Discard(id)) == 204, "nor once it is disconnected");

        // An agent can never confirm.
        id = Propose(By(plain[1], rating: 2)).GetProperty("Id").GetGuid();
        check(Status(Open(issued!.Key).Confirm(id)) == 403 && Status(Open(issued.Key).Undo(id)) == 403 && Status(Open(issued.Key).Discard(id)) == 403
            && Status(Open(issued.Key).ListImports()) == 403, "a key cannot confirm, undo, discard or list");

        // Unless the user allowed the key to apply its changes. Undoing them is still only for the user.
        check(Status(Open().Discard(id)) == 204 && !keys.TryIssue(user.Id, "Nothing", new(Library: true, WriteDirectly: true), out _), "applying needs something to change");
        check(Propose(By(plain[1], rating: 2)).GetProperty("Status").GetString() == "Pending" && states[plain[1].Id].Rating == null, "a proposal says that it waits");
        check(keys.TryIssue(user.Id, "Direct", new(Library: true, WriteRatings: true, WritePlayed: true, WriteDirectly: true), out var direct), "a key that applies its changes");
        JsonElement Apply(params ImportInput[] rows) => Body(Open(direct!.Key).Propose(new(rows)));
        foreach (var film in plain) states[film.Id] = new() { Key = "d" };
        var applied = Apply(By(plain[1], true, 8));
        id = applied.GetProperty("Id").GetGuid();
        check(applied.GetProperty("Status").GetString() == "Applied" && states[plain[1].Id] is { Rating: 8, Played: true }, "what it sends is applied");
        check(Status(Open(direct!.Key).Undo(id)) == 403 && Status(Open(direct.Key).Confirm(id)) == 403, "the key cannot undo or confirm");
        check(Status(Open(direct.Key).Propose(new([new("Movie", plain[1].Id.ToString("N"), Favorite: true)]))) == 403 && !states[plain[1].Id].IsFavorite, "nor change what was not allowed");
        check(Status(Open().Undo(id)) == 204 && states[plain[1].Id] is { Rating: null, Played: false }, "the user undoes it");
        check(Apply(new ImportInput("Movie", Guid.NewGuid().ToString("N"), Rating: 5)).GetProperty("Status").ValueKind == JsonValueKind.Null, "nothing is applied without a match");
        saved = () => states[plain[1].Id].PlaybackPositionTicks = 5;
        applied = Apply(By(plain[0], true), By(plain[1], true));
        saved = null;
        id = applied.GetProperty("Id").GetGuid();
        check(applied.GetProperty("Status").GetString() == "Applying" && Marks(plain) == "seen new new new", "one that is interrupted says so");
        check(Status(Open().Undo(id)) == 204 && Marks(plain) == "new new new new", "and the user undoes what it wrote");

        // A damaged file of keys leaves the rest of the plugin working.
        var path = Path.Combine(folder, "bad.json");
        foreach (var bad in new[] { "[{", "null", "[null]", "[{}]" })
        {
            File.WriteAllText(path, bad);
            var after = new AccessStore(path);
            check(after.Owners().Length == 0 && !File.Exists(path) && File.ReadAllText(path + ".damaged") == bad
                && after.TryIssue(user.Id, "New", new(Library: true), out _) && new AccessStore(path).List(user.Id).Length == 1, $"a damaged file of keys is set aside: {bad}");
        }
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var refused = false;
            try { _ = new AccessStore(path); }
            catch (IOException) { refused = true; }
            check(refused, "one that is in use is not damaged");
        }
        check(new AccessStore(path).List(user.Id).Length == 1, "and works later");
    }
}
