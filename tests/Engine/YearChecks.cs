using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.PersonalAI.Wrapped;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

// The screens that the server draws, and who gets a video without asking.
internal static class YearChecks
{
    private static PlayRow Row(string title, DateTime start, string type = "Movie", string? item = null) =>
        new(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), item, type, title, null, null, null, null, 2020, ["Drama"], [], start, 5400, 6000, true, "TV");

    internal static async Task Run(Action<bool, string> check)
    {
        Screens(check);
        await Yearly(check);
        await Admitted(check);
    }

    private static void Screens(Action<bool, string> check)
    {
        var cover = Guid.NewGuid();
        // At 2:10 in Madrid, and with letters that are not in the plugin.
        PlayRow[] rows = [.. Enumerable.Range(1, 6).Select(i => Row("Película " + i, new(2025, 5, 4, 0, 10, 0, DateTimeKind.Utc), item: cover.ToString("N"))),
            Row("千と千尋の神隠し", new(2025, 5, 4, 18, 0, 0, DateTimeKind.Utc)), Row("🎬", new(2025, 6, 4, 18, 0, 0, DateTimeKind.Utc))];
        var data = JsonSerializer.Serialize(new
        {
            Name = "Ana", Year = 2025, Rows = rows, Finished = Array.Empty<PlayRow>(), Visible = new[] { cover.ToString("N") }, Themes = new Dictionary<string, string>(),
            Ranking = new { Hours = new[] { 1234.5, 12 }, Place = 2 }
        });
        var asked = new List<Guid>();
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new("en-US");
        var (pages, tracks) = PlayScreens.Draw(data, true, id => { asked.Add(id); return null; }, zone, default);
        System.Globalization.CultureInfo.CurrentCulture = before;
        var words = string.Join('\n', pages.Select(p => p.Alt));
        check(pages.Length > 4 && pages[0].Key == "intro" && pages[^1].Key == "summary" && tracks.Length == 0, "screens: all of them");
        check(pages.All(p => p.Image is [0xFF, 0xD8, 0xFF, ..] && p.Image.Length > 10_000), "screens: each one with its picture");
        using (var image = SkiaSharp.SKBitmap.Decode(pages[0].Image)) check(image is { Width: 1920, Height: 1080 }, "screens: as wide as a television");
        check(words.Contains("el domingo, 4 de mayo", StringComparison.Ordinal) && words.Contains("Búho nocturno: 6", StringComparison.Ordinal), "screens: with the dates in Spanish and the time of the server: " + words);
        check(asked.Distinct().SequenceEqual([cover]), "screens: they only ask for the covers that the account can see");
        var stopped = false;
        try { PlayScreens.Draw(data, true, _ => null, zone, new(true)); } catch (Exception) { stopped = true; }
        check(stopped, "screens: they can be stopped");
    }

    private static async Task Yearly(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("pai-year-").FullName;
        try
        {
            var year = DateTime.Now.Year - 1;
            var (last, older) = (new DateTime(year, 6, 1, 12, 0, 0, DateTimeKind.Utc), new DateTime(year - 1, 6, 1, 12, 0, 0, DateTimeKind.Utc));
            User[] all = [.. new[] { "one", "off", "removed", "none", "has", "two" }.Select(name => new User(name, "auth", "reset"))];
            var (one, off, removed, none, has, two) = (all[0].Id, all[1].Id, all[2].Id, all[3].Id, all[4].Id, all[5].Id);
            var store = new PlayStore(folder);
            foreach (var user in all)
            {
                store.Enable(user.Id, true, older);
                store.Add(user.Id, Row("Una", user.Id == none ? older : last), false);
            }
            store.Enable(off, false, last);
            store.Filmed(removed, year);
            var videos = new PlayVideos(Path.Combine(folder, "videos"));
            var place = videos.Open(has, new string('a', 32));
            foreach (var name in new[] { "film.mp4", "0.jpg" }) File.WriteAllText(Path.Combine(place, name), "x");
            videos.Add(has, new(year, new string('a', 32), 5, "", last), Path.Combine(place, "film.mp4"), Path.Combine(place, "0.jpg"));
            videos.Close(place);

            var users = Double.Of<IUserManager>(("GetUsers", _ => all), ("GetUsersIds", _ => all.Select(u => u.Id).ToArray()));
            var library = Double.Of<ILibraryManager>();
            // There is no such program, so whoever gets a video is left with one that failed.
            var films = new PlayFilms(videos, new PlayChannels(videos, users, Double.Of<IChannelManager>(), library, NullLogger<PlayChannels>.Instance), store,
                new PlayLinks(Path.Combine(folder, "links"), TimeProvider.System), Double.Of<IMediaEncoder>(("get_EncoderPath", _ => Path.Combine(folder, "none"))),
                Double.Of<IHostApplicationLifetime>(), NullLogger<PlayFilms>.Instance);
            var database = Double.Of<IDbContextFactory<JellyfinDbContext>>();
            var summary = new PlaySummary(store, new PlayGuests(store, () => []), new PlayLibrary(database), users, library, Double.Of<IUserDataManager>(), database);
            using var services = new ServiceCollection().AddSingleton(new PlayYearly(store, videos, films, summary, users, library, NullLogger<PlayYearly>.Instance)).BuildServiceProvider();
            var task = new WrappedVideos(services);
            var said = new List<double>();
            await task.ExecuteAsync(new Told(said), default);
            check(films.Now(one) is { Failed: true } job && job.Year == year && films.Now(two) != null, "yearly: whoever has the year and no video, one after another");
            check(new[] { off, removed, none, has }.All(u => films.Now(u) == null), "yearly: nobody who has it off, removed theirs, has nothing of that year or already has it");
            check(store.Settings(has)!.Filmed == year && store.Settings(one)!.Filmed == null, "yearly: what failed is tried again the next night, and what is made is not made again");
            check(said[^1] == 100 && said.SequenceEqual(said.Order()), "yearly: with its progress");
            await films.Remove(one);
            store.Filmed(one, year);
            await task.ExecuteAsync(new Told(said), default);
            check(films.Now(one) == null, "yearly: once for each year");
            var stopped = false;
            try { await task.ExecuteAsync(new Told(said), new(true)); } catch (OperationCanceledException) { stopped = true; }
            check(stopped, "yearly: it can be stopped");
            // Every year of before, only when asked. The last one that was tried is the one that is left as failed.
            var past = new WrappedPastVideos(services);
            foreach (var user in all) await films.Remove(user.Id);
            store.Enable(two, false, last);
            store.Add(one, Row("Una", older), false);
            store.Add(one, Row("Una", new(year + 1, 1, 2, 12, 0, 0, DateTimeKind.Utc)), false);
            said.Clear();
            await past.ExecuteAsync(new Told(said), default);
            check(films.Now(one)?.Year == year && said.Count == 6 && said[^1] == 100 && said.SequenceEqual(said.Order()), "yearly: with every finished year, and not the one of now");
            check(films.Now(none)?.Year == year - 1 && films.Now(removed)?.Year == year, "yearly: also the older ones, and the one that was removed");
            check(films.Now(two) == null && films.Now(off) == null, "yearly: but nothing of who has it off");
            check(!past.GetDefaultTriggers().Any() && past.Key != task.Key && past.Name != task.Name, "yearly: and it has no hour");
            check(task.GetDefaultTriggers().Single() is { TimeOfDayTicks: > 0 }, "yearly: every night, because Jellyfin has no yearly tasks");
        }
        finally { Directory.Delete(folder, true); }
    }

    // The dashboard only lists the channels of the administrator, so the profile is where the others get theirs.
    private static async Task Admitted(Action<bool, string> check)
    {
        var folder = Directory.CreateTempSubdirectory("pai-admit-").FullName;
        try
        {
            var made = new DateTime(DateTime.Now.Year - 1, 6, 1, 12, 0, 0, DateTimeKind.Utc);
            User[] all = [.. new[] { "admin", "shut", "every", "none", "off" }.Select(name => new User(name, "auth", "reset"))];
            var (admin, shut, every, none, off) = (all[0], all[1], all[2], all[3], all[4]);
            var store = new PlayStore(folder);
            var videos = new PlayVideos(Path.Combine(folder, "videos"));
            foreach (var user in all)
            {
                store.Enable(user.Id, user != off, made);
                if (user == none) continue;
                var place = videos.Open(user.Id, new string('a', 32));
                foreach (var name in new[] { "film.mp4", "0.jpg" }) File.WriteAllText(Path.Combine(place, name), "x");
                videos.Add(user.Id, new(made.Year, new string('a', 32), 5, "", made), Path.Combine(place, "film.mp4"), Path.Combine(place, "0.jpg"));
                videos.Close(place);
            }
            var other = Guid.NewGuid();
            shut.SetPreference(PreferenceKind.EnabledChannels, [other]);
            every.SetPermission(PermissionKind.EnableAllChannels, true);

            static Guid Channel(string name) => new(MD5.HashData(Encoding.UTF8.GetBytes(name)));
            var saved = new List<User>();
            var users = Double.Of<IUserManager>(("GetUsers", _ => all), ("GetUserById", a => all.FirstOrDefault(u => u.Id == (Guid)a[0]!)),
                ("UpdateUserAsync", a => { saved.Add((User)a[0]!); return Task.CompletedTask; }));
            var library = Double.Of<ILibraryManager>(("GetNewItemId", a => Channel((string)a[0]!)));
            var channels = new PlayChannels(videos, users, Double.Of<IChannelManager>(), library, NullLogger<PlayChannels>.Instance);
            using var services = new ServiceCollection().AddSingleton(store).AddSingleton(videos).AddSingleton(channels)
                .AddSingleton(new PlayFilms(videos, channels, store, new PlayLinks(Path.Combine(folder, "links"), TimeProvider.System), Double.Of<IMediaEncoder>(),
                    Double.Of<IHostApplicationLifetime>(), NullLogger<PlayFilms>.Instance)).BuildServiceProvider();
            WrappedController Open(string? key = null)
            {
                var http = new DefaultHttpContext { RequestServices = services };
                if (key != null) http.Request.Headers["X-AI-Key"] = key;
                http.User = new(new ClaimsIdentity([new Claim("Jellyfin-UserId", admin.Id.ToString("N")), new Claim("Jellyfin-IsApiKey", "False")], "test"));
                return new(services, users, library, NullLogger<WrappedController>.Instance) { ControllerContext = new() { HttpContext = http } };
            }
            static int Status(IActionResult result) => result switch { ObjectResult o => o.StatusCode ?? 200, StatusCodeResult s => s.StatusCode, _ => 0 };
            string Hidden() => string.Join(' ', JsonSerializer.SerializeToElement(((ObjectResult)Open().AllRecorded()).Value).EnumerateArray()
                .Where(p => p.GetProperty("Hidden").GetBoolean() && p.GetProperty("Videos").GetArrayLength() > 0).Select(p => p.GetProperty("Name").GetString()));

            check(Hidden() == "admin shut", "access: who cannot see the channels is said: " + Hidden());
            check(Status(await Open("key").Admit(shut.Id)) == 403 && saved.Count == 0, "access: an agent cannot give it");
            check(Status(await Open().Admit(shut.Id)) == 204 && saved.SequenceEqual([shut]), "access: an administrator can");
            check(shut.GetPreferenceValues<Guid>(PreferenceKind.EnabledChannels).SequenceEqual([other, Channel("Channel Wrapped de shut")])
                && !shut.HasPermission(PermissionKind.EnableAllChannels), "access: only to its own one, and the others stay");
            check(Hidden() == "admin", "access: and it is no longer said, also before Jellyfin has the channel: " + Hidden());
            check(Status(await Open().Admit(shut.Id)) == 204 && shut.GetPreferenceValues<Guid>(PreferenceKind.EnabledChannels).Length == 2, "access: once");
            check(Status(await Open().Admit(every.Id)) == 204 && every.GetPreferenceValues<Guid>(PreferenceKind.EnabledChannels).Length == 0, "access: who has all of them needs nothing");
            saved.Clear();
            foreach (var id in new[] { none.Id, off.Id, Guid.NewGuid() })
                check(Status(await Open().Admit(id)) == 404 && saved.Count == 0, "access: nothing for who has no video, has it off or does not exist");
        }
        finally { Directory.Delete(folder, true); }
    }

    private sealed class Told(List<double> said) : IProgress<double> { public void Report(double value) => said.Add(value); }
}
