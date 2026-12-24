using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.PersonalAI;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;

// A film with two files, which Jellyfin shows as one title.
internal static class VersionChecks
{
    private sealed class Film : MediaBrowser.Controller.Entities.Movies.Movie { public override bool IsVisibleStandalone(User user) => true; }

    internal static void Run(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("versions-").FullName;
        try { Run(check, Path.Combine(folder, "library.db")); }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(folder, true);
        }
    }

    private static void Run(Action<bool, string> check, string database)
    {
        var user = new User("demo", "auth", "reset");
        user.AddDefaultPermissions();
        user.AddDefaultPreferences();
        Film New(Guid? main = null)
        {
            var film = new Film { Id = Guid.NewGuid(), Name = "Versions", ProductionYear = 2020, PrimaryVersionId = main };
            film.ProviderIds["Tmdb"] = "87001";
            return film;
        }
        var main = New();
        var (other, third, twin) = (New(main.Id), New(main.Id), New());
        main.LinkedAlternateVersions = [new LinkedChild { ItemId = other.Id }, new LinkedChild { ItemId = third.Id }];
        var films = new List<Film> { main, other, third };
        var states = films.ToDictionary(f => f.Id, f => new UserItemData { Key = f.Id.ToString() });
        var saved = new List<Guid>();
        Guid? last = null;
        var data = Double.Of<IUserDataManager>(
            ("GetUserDataBatch", a => ((IReadOnlyList<BaseItem>)a[0]!).ToDictionary(i => i.Id, i => states[i.Id])),
            ("GetUserData", a => states[((BaseItem)a[1]!).Id]),
            ("GetResumeUserDataBatch", a => ((IReadOnlyList<BaseItem>)a[0]!).Where(i => i.Id == main.Id && last != null)
                .ToDictionary(i => i.Id, _ => new VersionResumeData(last!.Value, states[last.Value]))),
            ("SaveUserData", a =>
            {
                var id = ((BaseItem)a[1]!).Id;
                saved.Add(id);
                if (a[2] is UserItemData whole) states[id] = whole;
                else (states[id].Played, states[id].PlaybackPositionTicks) = (((UpdateUserItemDataDto)a[2]!).Played!.Value, ((UpdateUserItemDataDto)a[2]!).PlaybackPositionTicks!.Value);
                return null;
            }));
        var library = Double.Of<ILibraryManager>(("GetItemById", a => films.Find(f => f.Id == (Guid)a[0]!)),
            ("GetLinkedAlternateVersions", a => ((BaseItem)a[0]!).Id == main.Id ? new Video[] { other, third } : []),
            ("GetUserRootFolder", _ => new Folder()),
            ("GetItemsResult", a => new QueryResult<BaseItem>(films.Where(f => ((InternalItemsQuery)a[0]!).ItemIds.Contains(f.Id)).ToArray<BaseItem>())),
            ("ConfigureUserAccess", a => { ((InternalItemsQuery)a[0]!).TopParentIds = [Guid.NewGuid()]; return null; }));
        BaseItem.LibraryManager = library;
        var catalog = new ImportCatalog(library, data, new Database(database, [.. films, twin]), user);
        void Set(Film film, bool played, long position, DateTime? at = null) =>
            states[film.Id] = new() { Key = film.Id.ToString(), Played = played, PlaybackPositionTicks = position, LastPlayedDate = at, PlayCount = played ? 1 : 0, Rating = film == main ? 8 : null };
        string Now() => string.Join(" ", films.Select(f => (states[f.Id].Played ? "seen" : "new") + states[f.Id].PlaybackPositionTicks));
        ImportRow Row(bool played) => catalog.Resolve([new("Film", main.Id.ToString("N"), Played: played)], true).Rows.Single();
        // The same steps as when a batch is confirmed.
        ImportRow Confirm(bool played)
        {
            var row = catalog.WithVersions(Row(played), main);
            check(catalog.Transition(row, main, false, true, false), "the title is written");
            catalog.WriteVersions(row, false);
            return System.Text.Json.JsonSerializer.Deserialize<ImportRow>(System.Text.Json.JsonSerializer.Serialize(row))!;
        }
        void Undo(ImportRow row, bool recovering = false)
        {
            check(catalog.Transition(row, main, true, true, recovering), "the title goes back");
            catalog.WriteVersions(row, true);
        }

        var day = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        Set(main, false, 0);
        Set(other, false, 500, day);
        Set(third, true, 0, day);
        var again = catalog.WithVersions(Row(true), main);
        states[third.Id].PlaybackPositionTicks = 400;
        check(again.Versions!.Length == 1 && catalog.WithVersions(Row(true), main).Versions!.Length == 2, "one that is played and still asks to resume changes too");
        states[third.Id].PlaybackPositionTicks = 0;
        var done = Confirm(true);
        check(Now() == "seen0 seen0 seen0" && states[other.Id].LastPlayedDate == day, "a title marked by an import is marked in all its versions, or an old one would still ask to resume");
        check(done.Versions is [{ Position: 500 }] && saved.Count(i => i == third.Id) == 0, "one that already was like that is not touched");
        Undo(done);
        check(Now() == "new0 new500 seen0", "undoing gives each version what it had");
        // The user played one of them after the import, or it had not been written yet.
        done = Confirm(true);
        states[other.Id].LastPlayedDate = day.AddDays(1);
        Undo(done);
        check(Now() == "new0 seen0 seen0", "what was played after the import stays");
        Set(other, false, 500, day);
        var interrupted = catalog.WithVersions(Row(true), main);
        Undo(interrupted, recovering: true);
        check(Now() == "new0 new500 seen0", "an import that stopped before writing has nothing to undo");
        states[other.Id].PlaybackPositionTicks = 700;
        catalog.WriteVersions(interrupted, false);
        check(Now() == "new0 new700 seen0", "a version that changed after it was read stays too");

        Set(main, true, 0);
        Set(other, true, 0, day);
        Set(third, false, 0);
        done = Confirm(false);
        check(Now() == "new0 new0 new0", "removing the mark does it in all of them, or Jellyfin would still show it as played");
        Undo(done);
        check(Now() == "seen0 seen0 new0", "and it can be undone");
        saved.Clear();
        var rating = catalog.Resolve([new("Film", main.Id.ToString("N"), Rating: 9)], true).Rows.Single();
        check(catalog.WithVersions(rating, main).Versions == null, "a rating belongs to the title");
        check(catalog.WithVersions(Row(true), main).Versions == null, "nothing to do for a title that is already played");

        // What Jellyfin shows when another version was the last one.
        Set(main, false, 300, day.AddDays(-5));
        Set(other, true, 0, day);
        states[other.Id].PlayCount = 2;
        check(Versions.Shown(data, [main], user)[main.Id] is { Played: false, PlaybackPositionTicks: 300 }, "a title with nothing else keeps its own data");
        last = other.Id;
        check(Versions.Shown(data, [main, third], user) is { Count: 2 } shown && shown[main.Id] is { Played: true, PlaybackPositionTicks: 0, PlayCount: 2, Rating: 8 } seen
            && seen.LastPlayedDate == day && states[main.Id].PlaybackPositionTicks == 300, "a title is played when another of its versions was");
        Set(other, false, 200, day.AddDays(-9));
        check(Versions.Shown(data, [main], user)[main.Id] is { Played: false, PlaybackPositionTicks: 300 } half && half.LastPlayedDate == day.AddDays(-5),
            "but progress stays on its own version");
        Set(main, true, 0, day.AddDays(-20));
        check(Versions.Shown(data, [main], user)[main.Id] is { Played: true } both && both.LastPlayedDate == day.AddDays(-9), "and its own mark stays");
        last = main.Id;
        check(ReferenceEquals(Versions.Shown(data, [main], user)[main.Id], states[main.Id]), "its own data needs no change");

        // The versions are in two libraries, so a search finds both.
        MatchResult Found() => catalog.Resolve([new("Film", ProviderIds: new() { ["Tmdb"] = "87001" })], false).Results.Single();
        check(Found() is { Status: "Matched" } whole && whole.Id == main.Id.ToString("N"), "the versions of one title are not an ambiguous match");
        films.Remove(main);
        check(Found() is { Status: "Matched" } rest && rest.Id == new[] { other, third }.Min(f => f.Id).ToString("N"), "nor for a user who cannot see the main one");
        films.Add(main);
        main.ProviderIds["Tmdb"] = "87002";
        check(Found().Status == "Ambiguous", "nor when the title is another one");
        main.ProviderIds["Tmdb"] = "87001";
        films.Add(twin);
        check(Found().Status == "Ambiguous", "two titles are still two");
    }
}
