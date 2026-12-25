using System.Globalization;
using System.Text.Json;
using Jellyfin.Plugin.PersonalAI.Wrapped;

internal static class WrappedChecks
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new(2026, 12, 23, 20, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Now.Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    private sealed class Player(PlayTracker tracker, Clock clock, params Guid[] users)
    {
        internal Guid Item = Guid.NewGuid();
        internal string Session = "tv", Type = "Movie", Play = "p1";
        internal int? Runtime = 6000;

        private PlayReport Report(double? at, bool paused = false) =>
            new(Session, Item, Play, at is { } s ? TimeSpan.FromSeconds(s).Ticks : null, paused, users);
        private PlayRow Row() => new("", "", Item.ToString("N"), Type, "Título", null, null, null, null, 2020, ["Drama"],
            new() { ["Imdb"] = "tt1" }, default, 0, Runtime, false, "TV");
        internal void Start(double? at = 0) => tracker.Start(Report(at), Row);
        internal void Progress(double at, bool paused = false) => tracker.Progress(Report(at, paused), Row);
        internal void Stop(double? at) => tracker.Stop(Report(at));
        // Real seconds, seconds of advance, and a report every ten.
        internal double Watch(double from, int seconds, double speed = 1)
        {
            for (var i = 0; i < seconds; i += 10)
            {
                clock.Now += TimeSpan.FromSeconds(10);
                Progress(from += 10 * speed);
            }
            return from;
        }
    }

    internal static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), $"jfai-wrapped-{Guid.NewGuid():N}");
        try
        {
            Recording(check, Path.Combine(root, "a"));
            Files(check, Path.Combine(root, "b"));
            Erasing(check, Path.Combine(root, "c"));
            Matching(check);
            Lines(check);
            Importing(check, Path.Combine(root, "d"));
            Years(check, Path.Combine(root, "e"));
            Blocked(check, Path.Combine(root, "f"));
            Links(check, Path.Combine(root, "g"));
            Videos(check, Path.Combine(root, "v"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static void Recording(Action<bool, string> check, string folder)
    {
        var clock = new Clock();
        var store = new PlayStore(folder);
        var tracker = new PlayTracker(store, clock);
        var (user, off) = (Guid.NewGuid(), Guid.NewGuid());
        Player New(params Guid[] users) => new(tracker, clock, users.Length == 0 ? [user] : users);
        PlayRow Last() => store.Read(user, 2026)[^1];
        int Count() => store.Read(user, 2026).Length;

        var silent = New(off);
        silent.Start();
        silent.Stop(silent.Watch(0, 600));
        check(!Directory.Exists(folder), "wrapped: a user that did not turn it on leaves nothing on disk");
        store.Enable(user, true, clock.Now.UtcDateTime);
        check(!Directory.Exists(Path.Combine(folder, off.ToString("N"))) && !store.Enabled(off), "wrapped: it is off by default");

        var p = New();
        var begun = clock.Now.UtcDateTime;
        p.Start();
        p.Stop(p.Watch(0, 600));
        check(Count() == 1 && Last() is { Seconds: 600, Finished: false, Title: "Título", Runtime: 6000 } && Last().Start == begun
            && Last().Start.Kind == DateTimeKind.Utc, "wrapped: a playback leaves one row with its time");

        p = New();
        p.Start();
        var at = p.Watch(0, 120);
        p.Progress(at, paused: true);
        clock.Now += TimeSpan.FromMinutes(9);
        p.Progress(at, paused: true);
        clock.Now += TimeSpan.FromMinutes(9);
        p.Progress(at);
        p.Stop(p.Watch(at, 60));
        check(Last().Seconds == 180, "wrapped: a pause does not count");

        p = New();
        p.Start();
        at = p.Watch(0, 100);
        clock.Now += TimeSpan.FromSeconds(4);
        p.Progress(at + 3000);
        p.Stop(p.Watch(at + 3000, 100));
        check(Last().Seconds == 204, "wrapped: a jump forward counts only the real time");

        p = New();
        p.Start();
        at = p.Watch(0, 200);
        clock.Now += TimeSpan.FromSeconds(5);
        p.Progress(20);
        p.Stop(p.Watch(20, 100));
        check(Last().Seconds == 300, "wrapped: a jump back does not subtract or add");

        p = New();
        p.Start();
        p.Stop(p.Watch(0, 300, speed: 2));
        check(Last().Seconds == 300, "wrapped: double speed counts the real time");
        p = New();
        p.Start();
        p.Stop(p.Watch(0, 300, speed: 0.5));
        check(Last().Seconds == 150, "wrapped: stalls do not count");

        var before = Count();
        p = New();
        p.Start();
        p.Stop(p.Watch(0, 50));
        check(Count() == before, "wrapped: less than a minute is not kept");
        p = New();
        (p.Type, p.Runtime) = ("Audio", 200);
        p.Start();
        p.Stop(p.Watch(0, 40));
        check(Count() == before + 1 && Last() is { Type: "Audio", Seconds: 40 }, "wrapped: a song counts from half a minute");
        p = New();
        (p.Type, p.Runtime) = ("Audio", 200);
        p.Start();
        p.Stop(p.Watch(0, 20));
        check(Count() == before + 1, "wrapped: a shorter song is not kept");

        // Stopped and resumed, then seen again.
        p = New();
        p.Start();
        p.Stop(p.Watch(0, 1000));
        var first = Last();
        p.Start(1000);
        p.Stop(p.Watch(1000, 4800));
        check(Last().Group == first.Group && Last().Id != first.Id && Last().Finished && !first.Finished, "wrapped: a resumed playback keeps its group");
        // The player went quiet in the last tenth and then went on, so the end is not another time.
        p = New();
        p.Start();
        p.Stop(p.Watch(0, 5460));
        first = Last();
        p.Start(5460);
        p.Stop(p.Watch(5460, 300));
        check(first.Finished && Last().Group == first.Group && Last().Id != first.Id, "wrapped: the end of a finished playback is the same time");
        p.Start(1000);
        p.Stop(p.Watch(1000, 100));
        check(Last().Group != first.Group, "wrapped: going back to the middle of a finished one is another time");
        p.Start();
        p.Stop(p.Watch(0, 100));
        check(Last().Group != first.Group, "wrapped: seeing it again is another group");
        first = Last();
        p.Start();
        p.Stop(p.Watch(0, 100));
        check(Last().Group != first.Group, "wrapped: starting over is another group");
        first = Last();
        tracker = new PlayTracker(store = new PlayStore(folder), clock);
        var again = New();
        again.Item = p.Item;
        again.Progress(500);
        again.Stop(again.Watch(500, 100));
        check(Last().Group == first.Group && Last().Seconds == 100, "wrapped: a progress without a start counts from there, also after a restart");

        before = Count();
        p = New();
        p.Start();
        p.Watch(0, 200);
        clock.Now += TimeSpan.FromMinutes(9);
        tracker.Sweep();
        check(Count() == before, "wrapped: a quiet playback stays open for a while");
        clock.Now += TimeSpan.FromMinutes(1);
        tracker.Sweep();
        tracker.Sweep();
        check(Count() == before + 1 && Last().Seconds == 200, "wrapped: a playback without reports closes by itself, without the silence");
        p.Stop(200);
        check(Count() == before + 1, "wrapped: a late stop does not write it twice");

        p = New();
        p.Start();
        p.Watch(0, 90);
        tracker.Finish();
        check(Count() == before + 2 && Last().Seconds == 90, "wrapped: stopping Jellyfin keeps what was open");

        // Jellyfin raises starts and stops in another thread, so they can arrive late.
        p = New();
        p.Progress(0);
        p.Start();
        p.Stop(p.Watch(0, 100));
        check(Count() == before + 3 && Last().Seconds == 100, "wrapped: a start after its progress is the same playback");
        p.Start();
        p.Watch(0, 100);
        p.Play = "p2";
        p.Start();
        p.Play = "p1";
        p.Stop(100);
        p.Play = "p2";
        p.Stop(p.Watch(0, 70));
        check(Count() == before + 5 && store.Read(user, 2026)[^2].Seconds == 100 && Last().Seconds == 70,
            "wrapped: the late stop of the previous playback does not close the next one");

        var friend = Guid.NewGuid();
        store.Enable(friend, true, clock.Now.UtcDateTime);
        p = New(user, friend, off);
        p.Start();
        p.Stop(p.Watch(0, 100));
        check(Count() == before + 6 && store.Read(friend, 2026).Length == 1 && !Directory.Exists(Path.Combine(folder, off.ToString("N"))),
            "wrapped: one row for each user that turned it on");

        p = New();
        p.Runtime = 100;
        p.Start();
        p.Watch(0, 100);
        p.Progress(0);
        p.Stop(p.Watch(0, 100));
        check(Last() is { Seconds: 100, Finished: true }, "wrapped: never more than the length of the title");
        p = New();
        p.Start();
        p.Watch(0, 100);
        p.Stop(null);
        check(Last() is { Seconds: 100, Finished: false }, "wrapped: a stop without a position is not taken as finished");

        clock.Now = new(2026, 12, 31, 23, 59, 0, TimeSpan.Zero);
        p = New();
        p.Start();
        p.Stop(p.Watch(0, 300));
        check(Last().Seconds == 300 && store.Read(user, 2027).Length == 0 && store.Years(user).SequenceEqual([2026]),
            "wrapped: a playback belongs to the UTC year in which it starts");

        // A failure does not lose the other user's row.
        clock.Now += TimeSpan.FromHours(1);
        Directory.CreateDirectory(Path.Combine(folder, user.ToString("N"), "2027.jsonl"));
        p = New(user, friend);
        p.Start();
        at = p.Watch(0, 100);
        var failed = false;
        try { p.Stop(at); } catch (AggregateException) { failed = true; }
        check(failed && store.Read(friend, 2027).Length == 1, "wrapped: a failed write is reported and does not affect the others");
        tracker.Sweep();
        Directory.Delete(Path.Combine(folder, user.ToString("N"), "2027.jsonl"));
        check(store.Read(user, 2027).Length == 0, "wrapped: it cannot be written yet");
        tracker.Sweep();
        tracker.Sweep();
        var written = Path.Combine(folder, user.ToString("N"), "2027.jsonl");
        check(store.Read(user, 2027) is [{ Seconds: 100 }] && store.Read(friend, 2027).Length == 1 && File.ReadAllLines(written).Length == 1,
            "wrapped: it is written, once, as soon as it can be");
        // A write can fail after the line is already in the file, and then it is there twice.
        File.AppendAllLines(written, File.ReadAllLines(written));
        check(store.Read(user, 2027).Length == 1, "wrapped: and it counts once");

        // The user erased everything before it could be written.
        Directory.CreateDirectory(Path.Combine(folder, user.ToString("N"), "2028.jsonl"));
        clock.Now = new(2028, 1, 5, 0, 0, 0, TimeSpan.Zero);
        p = New();
        p.Start();
        at = p.Watch(0, 100);
        try { p.Stop(at); } catch (AggregateException) { }
        Directory.Delete(Path.Combine(folder, user.ToString("N"), "2028.jsonl"));
        clock.Now += TimeSpan.FromSeconds(1);
        store.Erase(user, clock.Now.UtcDateTime);
        store.Enable(user, true, clock.Now.UtcDateTime);
        tracker.Sweep();
        check(store.Years(user).Length == 0, "wrapped: what was erased meanwhile is not written");

        // The user was deleted before it could be written.
        Directory.CreateDirectory(Path.Combine(folder, user.ToString("N"), "2028.jsonl"));
        p = New();
        p.Start();
        at = p.Watch(0, 100);
        try { p.Stop(at); } catch (AggregateException) { }
        Directory.Delete(Path.Combine(folder, user.ToString("N"), "2028.jsonl"));
        tracker.Drop(user);
        tracker.Sweep();
        check(store.Years(user).Length == 0, "wrapped: nor what belongs to a deleted user");
    }

    private static PlayRow Row(string id, DateTime start) =>
        new(id, id, null, "Movie", "Una", null, null, null, null, null, [], [], start, 100, null, false, null);

    private static void Videos(Action<bool, string> check, string folder)
    {
        var (user, other) = (Guid.NewGuid(), Guid.NewGuid());
        var videos = new PlayVideos(folder);
        PlayVideo Make(Guid owner, int year, byte mark)
        {
            var video = new PlayVideo(year, Convert.ToHexStringLower(Guid.NewGuid().ToByteArray()), 12, "Resumen", new(2026, 1, 2));
            var place = videos.Open(owner, video.Secret);
            File.WriteAllBytes(Path.Combine(place, "film.mp4"), [mark]);
            File.WriteAllBytes(Path.Combine(place, "0.jpg"), [mark]);
            // The daily cleaning can come while it is made.
            videos.Clean();
            videos.Add(owner, video, Path.Combine(place, "film.mp4"), Path.Combine(place, "0.jpg"));
            videos.Close(place);
            return video;
        }
        string Home(Guid owner) => Path.Combine(folder, owner.ToString("N"));
        check(videos.List(user).Length == 0 && videos.Owners().Length == 0 && !videos.Remove(user) && !Directory.Exists(folder), "videos: nothing at first");
        var given = videos.Open(user, new string('a', 32));
        videos.Close(given);
        check(!Directory.Exists(Home(user)), "videos: one that is not finished leaves nothing, not even a channel for the next start");
        var first = Make(user, 2025, 1);
        check(videos.List(user) is [var one] && one == first && File.ReadAllBytes(videos.Film(user, first)) is [1] && Directory.GetFileSystemEntries(Home(user)).Length == 3,
            "videos: the video, its cover and the list");
        var second = Make(user, 2025, 2);
        check(videos.List(user) is [var two] && two == second && !File.Exists(videos.Film(user, first)) && !File.Exists(videos.Cover(user, first)), "videos: one for each year");
        var older = Make(user, 2024, 3);
        var lost = Make(user, 2023, 5);
        File.Delete(videos.Film(user, lost));
        check(videos.Present(user).Select(v => v.Year).Order().SequenceEqual([2024, 2025]), "videos: one whose file somebody took away does not hide the others");
        videos.Remove(user, 2023);
        var hers = Make(other, 2025, 4);
        videos = new(folder);
        check(videos.List(user).Length == 2 && videos.List(other) is [var she] && she == hers && videos.Owners().Length == 2, "videos: they outlive a restart, each one with its owner");
        check(videos.Remove(user, 2025) && !videos.Remove(user, 2025) && videos.List(user) is [var left] && left == older && !File.Exists(videos.Film(user, second)), "videos: withdrawn");
        // Half of one, after a power cut.
        Directory.CreateDirectory(Path.Combine(Home(user), "making-" + new string('b', 32)));
        File.WriteAllText(Path.Combine(Home(user), new string('c', 32) + ".mp4"), "x");
        videos = new(folder);
        videos.Clean();
        check(Directory.GetFileSystemEntries(Home(user)).Length == 3 && File.Exists(videos.Film(user, older)), "videos: what is left of an interrupted one goes");
        File.Delete(videos.Film(other, hers));
        check(new PlayVideos(folder).List(other).Length == 0, "videos: without its file there is no video");
        File.WriteAllText(Path.Combine(Home(user), "videos.json"), "{");
        videos = new(folder);
        check(videos.List(user).Length == 0, "videos: a damaged list is an empty one");
        videos.Clean();
        videos.Remove(other);
        check(videos.Remove(user) == false && videos.Owners().Length == 0, "videos: and nothing stays");

        check(PlayFilm.Seconds("") == 5 && PlayFilm.Seconds(new('a', 100)) == 8 && PlayFilm.Seconds(new('a', 2000)) == 10, "videos: more time for what has more to read");
        check(PlayFilm.List([5, 10]) == "ffconcat version 1.0\nfile 0.jpg\nduration 5\nfile 1.jpg\nduration 10\nfile 1.jpg\n", "videos: the screens in their order");
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new("es-ES");
        var pictures = PlayFilm.Pictures([5, 10]);
        CultureInfo.CurrentCulture = before;
        check(pictures[Array.IndexOf(pictures, "-vf") + 1].EndsWith(",fade=t=in:st=5:d=0.4:enable='between(t,5,5.4)',fade=t=out:st=14.6:d=0.4:enable='between(t,14.6,15)'", StringComparison.Ordinal)
            && pictures[Array.IndexOf(pictures, "-t") + 1] == "15", "videos: each screen comes and goes, whatever the language of the server");
        check(!pictures.Contains("-stream_loop") && Array.IndexOf(pictures, "-max_pixels") < Array.IndexOf(pictures, "-i"), "videos: with no music next to the pictures, and no picture larger than ours");
        check(PlayFilm.Pictures([5], PlayFilm.Height, PlayFilm.Width).Any(a => a.StartsWith("scale=1080:1920:", StringComparison.Ordinal)), "videos: as tall as a phone for a link");
        var music = PlayFilm.Music("/media/a.mp3", 15);
        check(music[(Array.IndexOf(music, "-stream_loop"))..].Take(6).SequenceEqual(["-stream_loop", "-1", "-t", "15", "-i", "file:/media/a.mp3"]), "videos: a song that repeats has an end");
        check(!PlayFilm.Music(null, 15).Contains("-stream_loop") && PlayFilm.Music(null, 15).Contains("anullsrc=r=48000:cl=stereo"), "videos: or silence");
    }

    private static void Links(Action<bool, string> check, string folder)
    {
        var clock = new Clock();
        PlayLinks Open() => new(folder, clock);
        var links = Open();
        var (user, other, guest) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        (PlayLinkPage, byte[])[] Screens(params byte[] marks) => [.. marks.Select(m => (new PlayLinkPage("intro", "Año " + m), new byte[] { 0xFF, 0xD8, 0xFF, m }))];
        check(links.List().Length == 0 && links.Find("") == null && !Directory.Exists(folder), "links: nothing at first");
        var first = links.Create(user, null, "Yo", 2025, Screens(1, 2));
        check(first.Token.Length == 32 && first.Expires == clock.Now.UtcDateTime.AddDays(30) && links.Find(first.Token) == first, "links: the secret opens it");
        check(links.Image(first, 1) is [.., 2] && links.Image(first, 2) == null && links.Image(first, -1) == null, "links: only its pictures");
        check(links.Find(first.Token[..31]) == null && links.Find(first.Token + "0") == null && links.Find(first.Id.ToString("N")) == null, "links: and nothing else does");
        clock.Now = clock.Now.AddDays(10);
        var again = links.Create(user, null, "Yo", 2025, Screens(3));
        check(again.Token == first.Token && again.Expires > first.Expires && links.List().Length == 1 && links.Image(links.Find(first.Token)!, 0) is [.., 3],
            "links: made again, the address already sent shows the new one");
        check(Directory.GetDirectories(folder).Length == 1, "links: and the pictures of before are gone");
        check(links.Place(first.Id) == null && links.Place(again.Id) == Path.GetDirectoryName(links.Film(again)), "links: a video of the ones of before has no place");
        links.Filmed(first.Id, true);
        check(links.List() is [{ Music: null }] && Directory.GetDirectories(folder).Length == 1, "links: and one that ends late changes nothing");
        File.WriteAllText(Path.Combine(links.Place(again.Id)!, "film.mp4"), "x");
        links.Filmed(again.Id, false);
        check(links.Find(first.Token) is { Music: false } filmed && File.Exists(links.Film(filmed)) && Open().Find(first.Token) is { Music: false }, "links: with a video, also after a restart");
        var others = new[] { links.Create(user, null, "Yo", 2024, Screens(4)), links.Create(other, null, "Otra", 2025, Screens(5)), links.Create(user, guest, "Ana", 2025, Screens(6)) };
        check(others.Append(again).Select(l => l.Token).Distinct().Count() == 4, "links: one for each person and year");
        check(links.Create(other, guest, "Ana", 2025, Screens(7)).Token == others[2].Token && links.List().Length == 4, "links: another administrator does not make a second one");
        links = Open();
        check(links.List().Length == 4 && links.Image(links.Find(first.Token)!, 0) is [.., 3] && links.Find(first.Token)!.Pages is [{ Key: "intro", Alt: "Año 3" }], "links: they outlive a restart");
        check(links.Remove(l => l.Owner == user && l.Guest == null) && links.Find(first.Token) == null && links.Find(others[1].Token) != null, "links: withdrawn, it no longer opens");
        check(!links.Remove(l => l.Owner == user) && Open().Find(first.Token) == null, "links: nor after a restart");
        check(links.Create(user, null, "Yo", 2025, Screens(8)).Token != first.Token, "links: and a new one has another address");
        // A power cut left one without its file, and another one was damaged.
        Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N")));
        var broken = Path.Combine(folder, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "link.json"), "{");
        links = Open();
        check(links.List().Length == 3, "links: half of one is not a link");
        links.Clean();
        check(Directory.GetDirectories(folder).Length == 3, "links: and goes");
        // One that cannot be withdrawn now is said, and the others are withdrawn all the same.
        var held = links.List()[0];
        using (new FileStream(Path.Combine(folder, held.Id.ToString("N"), "link.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var said = false;
            try { links.Remove(_ => true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { said = true; }
            if (OperatingSystem.IsWindows()) check(said && links.List() is [var left] && left == held, "links: a failure does not look like a success");
        }
        links.Remove(_ => true);
        check(links.List().Length == 0 && Directory.GetDirectories(folder).Length == 0, "links: and it can be tried again");
        var late = links.Create(user, null, "Yo", 2025, Screens(9));
        clock.Now = clock.Now.AddDays(30);
        check(links.Find(late.Token) == null && links.List().Length == 0, "links: it ends after thirty days");
        links.Clean();
        check(Directory.GetDirectories(folder).Length == 0 && links.Owners().Length == 0, "links: and leaves nothing");
    }

    private static void Files(Action<bool, string> check, string folder)
    {
        var user = Guid.NewGuid();
        var day = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var store = new PlayStore(folder);
        store.Enable(user, true, day);
        store.Add(user, Row("a", day), false);
        store.Add(user, Row("b", day), false);
        var path = Path.Combine(folder, user.ToString("N"), "2026.jsonl");
        File.AppendAllText(path, "{\"Id\":\"cut");
        check(store.Read(user, 2026).Select(r => r.Id).SequenceEqual(["a", "b"]), "wrapped: a line cut by a power loss is ignored");
        store.Add(user, Row("c", day), false);
        check(store.Read(user, 2026).Select(r => r.Id).SequenceEqual(["a", "b", "c"]) && !File.ReadAllText(path).Contains("cut"),
            "wrapped: the cut line goes away before adding the next one");
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, [.. "null\n{}\nnot json\n"u8, 0xff, 0xfe, 0xff, (byte)'\n', .. bytes]);
        check(store.Read(user, 2026).Select(r => r.Id).SequenceEqual(["a", "b", "c"]), "wrapped: a bad line does not hide the others");
        File.WriteAllText(path, "{\"Id\":\"only");
        check(store.Read(user, 2026).Length == 0, "wrapped: a file with only a cut line is empty");
        store.Add(user, Row("d", day), false);
        check(store.Read(user, 2026).Single().Id == "d", "wrapped: it is usable again after that");

        store.Enable(user, false, day.AddDays(1));
        check(!store.Add(user, Row("e", day), false) && store.Read(user, 2026).Length == 1, "wrapped: turning it off keeps the rows and adds none");
        store.Enable(user, true, day.AddDays(2));
        check(new PlayStore(folder).Settings(user) is { Enabled: true } kept && kept.ActivatedAt == day, "wrapped: the first activation is the one that counts");

        store.Filmed(user, 2025);
        store.Filmed(user, 2023);
        check(new PlayStore(folder).Settings(user) is { Enabled: true, Filmed: 2025 }, "wrapped: the video of a year is made only once without asking");
        store.Enable(user, true, day.AddDays(3));
        check(store.Settings(user)!.Filmed == 2025, "wrapped: turning on what was on changes nothing");
        store.Enable(user, false, day.AddDays(4));
        store.Filmed(user, 2025);
        store.Enable(user, true, day.AddDays(5));
        check(store.Settings(user)!.Filmed == null, "wrapped: and turned off and on, there is a new one");

        File.WriteAllText(Path.Combine(folder, user.ToString("N"), "settings.json"), "{");
        store = new PlayStore(folder);
        var refused = false;
        try { store.Enable(user, true, day); } catch (InvalidOperationException) { refused = true; }
        check(refused && !store.Enabled(user) && store.Settings(user) == null, "wrapped: damaged settings do not turn it on");
        store.Erase(user, day);
        store.Enable(user, true, day);
        check(store.Enabled(user), "wrapped: erasing repairs damaged settings");
    }

    // Something else has the files open for a moment: a backup, an antivirus.
    private static void Blocked(Action<bool, string> check, string folder)
    {
        var day = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
        var store = new PlayStore(folder);
        var (user, busy, third, gone) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var library = new PlayTitle[] { Title("Movie", "Verity", 2026) };
        string Of(Guid id, string file) => Path.Combine(folder, id.ToString("N"), file);
        FileStream Lock(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.None);
        string Line(Guid id, string row, int seconds = 4561, string group = "g") => Good.Replace("\"User\":\"x\"", $"\"User\":\"{id:N}\"")
            .Replace("\"Group\":\"tautulli:1\"", $"\"Group\":\"{group}\"").Replace("tautulli:1", row).Replace("4561", seconds.ToString());
        bool Fails(Action action) { try { action(); } catch (IOException) { return true; } return false; }
        store.Erase(busy, day.AddYears(-2));
        foreach (var id in new[] { user, busy, third, gone })
        {
            store.Enable(id, true, day);
            store.Add(id, Row("own", day), false);
        }

        var settings = File.ReadAllBytes(Of(busy, "settings.json"));
        store = new(folder);
        using (Lock(Of(busy, "settings.json")))
        {
            check(!store.Enabled(busy) && Fails(() => store.Settings(busy)) && Fails(() => store.Enable(busy, true, day)),
                "wrapped: settings that cannot be read now are not damaged settings");
            check(PlayYears.Ranking(store, user, [user, busy, third, gone], 2026, TimeZoneInfo.Utc) == null, "wrapped: no ranking when it is not known who takes part");
            store.Erase(gone, day);
            File.WriteAllLines(store.ImportFile, [Line(busy, "b1"), Line(user, "u1"), Line(gone, "g1")]);
            store.Tidy();
            check(File.ReadAllLines(store.ImportFile) is [var one, var two] && one.Contains("b1") && two.Contains("u1"),
                "wrapped: the account that cannot be read does not stop the cleaning, and keeps its lines");
            check(new PlayImport(store, () => library).Run().Imported == 1 && store.Read(user, 2025).Length == 1, "wrapped: nor the import of the others");
        }
        check(File.ReadAllBytes(Of(busy, "settings.json")).SequenceEqual(settings) && store.Settings(busy) is { Enabled: true } read && read.ErasedAt == day.AddYears(-2),
            "wrapped: it works again as soon as the file can be read");
        using (Lock(Of(busy, "2026.jsonl")))
        {
            check(PlayYears.With(store, busy, TimeZoneInfo.Utc) == null && PlayYears.With(store, user, TimeZoneInfo.Utc) is [2025, 2026], "wrapped: a history that cannot be read only affects its user");
            check(PlayYears.Ranking(store, user, [user, busy, third], 2026, TimeZoneInfo.Utc) == null
                && PlayYears.Ranking(store, user, [user, busy, third], 2024, TimeZoneInfo.Utc) != null, "wrapped: and there is no ranking of that year meanwhile");
            store.Enable(third, false, day);
            store.Enable(third, true, day);
            File.WriteAllLines(store.ImportFile, [Line(busy, "b1"), Line(third, "t1")]);
            File.SetLastWriteTimeUtc(store.ImportFile, day.AddYears(1));
            check(Fails(() => new PlayImport(store, () => library).Run()) && store.Read(third, 2025).Length == 1 && store.Settings(busy)!.Imported == null
                && store.Settings(third)!.Imported != null, "wrapped: the import goes on with the others, and is tried again for that one");
        }
        check(new PlayImport(store, () => library).Run().Imported == 1 && store.Read(busy, 2025).Length == 1, "wrapped: later it gets its rows");

        // The temporary file of the cleaning cannot be written.
        File.WriteAllLines(store.ImportFile, [Line(gone, "g1"), Line(user, "u2")]);
        File.SetLastWriteTimeUtc(store.ImportFile, day.AddYears(2));
        Directory.CreateDirectory(store.ImportFile + ".tmp");
        new PlayImport(store, () => library).Start(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        check(store.Read(user, 2025).Length == 2, "wrapped: a cleaning that fails does not stop the import");
        Directory.Delete(store.ImportFile + ".tmp");

        // Nothing to take out, so there is nothing to write either. The file can be long, and this is done on every start.
        File.WriteAllLines(store.ImportFile, [Line(user, "u2"), "not json"]);
        Directory.CreateDirectory(store.ImportFile + ".tmp");
        check(!Fails(() => { try { store.Tidy(); } catch (UnauthorizedAccessException ex) { throw new IOException("", ex); } })
            && File.ReadAllLines(store.ImportFile).Length == 2, "wrapped: a clean import file is not written again");
        Directory.Delete(store.ImportFile + ".tmp");

        // The years of an account are read once, and again only after something changes in it.
        check(PlayYears.With(store, third, TimeZoneInfo.Utc) is [2025, 2026], "wrapped: the years of an account");
        using (Lock(Of(third, "2026.jsonl")))
            check(PlayYears.With(store, third, TimeZoneInfo.Utc) is [2025, 2026], "wrapped: are not read from the disk each time");
        store.Add(third, Row("next", new(2028, 1, 1, 5, 0, 0, DateTimeKind.Utc)), false);
        check(PlayYears.With(store, third, TimeZoneInfo.Utc) is [2025, 2026, 2028], "wrapped: a playback of another year is seen at once");
        check(PlayYears.With(store, third, TimeZoneInfo.CreateCustomTimeZone("late", TimeSpan.FromHours(-14), "late", "late")) is [2025, 2026, 2027],
            "wrapped: and so is another time zone");

        // What belongs to nobody. The rest of the folder is not touched.
        Directory.CreateDirectory(Path.Combine(folder, "notes"));
        File.WriteAllText(Of(gone, "2025.jsonl"), "");
        var listed = Guid.NewGuid();
        File.WriteAllLines(store.ImportFile, [Line(listed, "x1"), Line(user, "u3"), "not json"]);
        check(store.Owners().ToHashSet().SetEquals([user, busy, third, gone, listed]), "wrapped: everyone that has something here, also only in the import file");
        store.Forget(gone);
        store.Forget(listed);
        check(File.ReadAllLines(store.ImportFile) is [_, "not json"], "wrapped: nothing of them stays in the import file");
        check(Directory.GetDirectories(folder).Select(Path.GetFileName).Order().SequenceEqual(new[] { user, busy, third }.Select(u => u.ToString("N")).Append("notes").Order()),
            "wrapped: an account that was deleted while the plugin was off leaves nothing either");

        // What was seen for less than the minimum does not count, as in what the plugin records.
        File.WriteAllLines(store.ImportFile, [Line(third, "s1", 59, "s"), Line(third, "s1", 59, "s"), Line(third, "p1", 30, "p"), Line(third, "p2", 30, "p"), Line(user, "s2", 59, "s"),
            .. new[] { Line(third, "s3", 59, "s"), Line(third, "l1", 60, "l") }.Select(l => l.Replace($"\"User\":\"{third:N}\"", "\"Person\":\"Ana\""))]);
        File.SetLastWriteTimeUtc(store.ImportFile, day.AddYears(3));
        check(new PlayImport(store, () => library).Run() is { Imported: 2, Bad: 0 } && store.Read(third, 2025).Select(r => r.Id).SequenceEqual(["t1", "p1", "p2"]),
            "wrapped: the pieces of a playback count together, and a short one does not count");
        var guests = new PlayGuests(store, () => library);
        check(guests.List(TimeZoneInfo.Utc) is [var ana] && guests.Read(ana.Id) is [{ Id: "l1" }], "wrapped: nor of a person without an account");
        File.WriteAllLines(store.ImportFile, [Line(third, "s3", 59, "s").Replace($"\"User\":\"{third:N}\"", "\"Person\":\"Ana\"")]);
        File.SetLastWriteTimeUtc(store.ImportFile, day.AddYears(4));
        check(guests.List(TimeZoneInfo.Utc).Length == 0, "wrapped: who has nothing else is not in the list");
    }

    private static void Erasing(Action<bool, string> check, string folder)
    {
        var clock = new Clock();
        var store = new PlayStore(folder);
        var tracker = new PlayTracker(store, clock);
        var (user, other) = (Guid.NewGuid(), Guid.NewGuid());
        var now = clock.Now.UtcDateTime;
        foreach (var id in new[] { user, other })
        {
            store.Enable(id, true, now.AddYears(-1));
            store.Add(id, Row("old", now.AddYears(-1)), false);
            store.Add(id, Row("new", now.AddDays(-1)), false);
        }
        string Line(Guid id, string start) => JsonSerializer.Serialize(new { User = id.ToString("N"), Id = "x", Start = start });
        File.WriteAllLines(store.ImportFile, [Line(user, "2024-01-01T00:00:00Z"), Line(other, "2024-01-01T00:00:00Z"), "not json", Line(user, "nonsense")]);

        var p = new Player(tracker, clock, user, other);
        p.Start();
        var at = p.Watch(0, 100);
        tracker.Drop(user);
        store.Erase(user, clock.Now.UtcDateTime);
        p.Stop(at);
        check(Directory.GetFiles(Path.Combine(folder, user.ToString("N"))).Select(Path.GetFileName).SequenceEqual(["settings.json"])
            && store.Settings(user) is { Enabled: false, ActivatedAt: null } left && left.ErasedAt == clock.Now.UtcDateTime,
            "wrapped: erasing leaves only the settings, off and with its date");
        check(store.Years(user).Length == 0 && store.Read(other, 2026).Length == 2, "wrapped: erasing does not touch another user, and drops what was open");
        check(File.ReadAllLines(store.ImportFile) is [var kept, "not json"] && kept.Contains(other.ToString("N")) && !File.Exists(store.ImportFile + ".tmp"),
            "wrapped: erasing removes the user's rows from the import file, even one with a bad date");

        // A playback that was open while it was erased and turned on again.
        clock.Now += TimeSpan.FromMinutes(1);
        store.Enable(user, true, clock.Now.UtcDateTime);
        check(!store.Add(user, Row("late", now), false) && store.Settings(user)?.ActivatedAt == clock.Now.UtcDateTime,
            "wrapped: nothing from before the erasure comes back, and the activation is a new one");

        // Erased, turned on again and playing within the same second.
        clock.Now += TimeSpan.FromSeconds(0.2);
        store.Erase(user, clock.Now.UtcDateTime);
        clock.Now += TimeSpan.FromSeconds(0.1);
        store.Enable(user, true, clock.Now.UtcDateTime);
        clock.Now += TimeSpan.FromSeconds(0.5);
        p = new Player(tracker, clock, user);
        p.Start();
        p.Stop(p.Watch(0, 100));
        check(store.Read(user, 2026) is [{ Seconds: 100 }], "wrapped: what starts right after erasing and turning it on again counts");

        store.Forget(other);
        check(!Directory.Exists(Path.Combine(folder, other.ToString("N"))) && !store.Enabled(other) && File.ReadAllLines(store.ImportFile) is ["not json"],
            "wrapped: deleting the account leaves nothing");

        // An import file that cannot be read now, for example while it is being copied.
        var busy = Guid.NewGuid();
        store.Enable(busy, true, now.AddYears(-1));
        store.Add(busy, Row("old", now.AddDays(-1)), false);
        File.WriteAllLines(store.ImportFile, [Line(busy, "2024-01-01T00:00:00Z"), "not json"]);
        bool clean;
        using (new FileStream(store.ImportFile, FileMode.Open, FileAccess.Read, FileShare.None))
            clean = store.Erase(busy, clock.Now.UtcDateTime);
        check(!clean && store.Years(busy).Length == 0 && store.Settings(busy) is { Enabled: false, ErasedAt: not null }
            && File.ReadAllLines(store.ImportFile).Length == 2 && !File.Exists(store.ImportFile + ".tmp"),
            "wrapped: an import file that cannot be read does not stop the erasure, and leaves nothing behind");
        store.Tidy();
        check(File.ReadAllLines(store.ImportFile) is ["not json"], "wrapped: what stayed in the import file goes when Jellyfin starts");
    }

    private static PlayTitle Title(string type, string name, int? year = null, Dictionary<string, string>? ids = null, Guid? series = null,
        int? season = null, int? episode = null, string? artist = null, string? album = null) =>
        new(Guid.NewGuid(), type, name, null, year, ["Biblioteca"], ids ?? [], series, season, episode, artist == null ? [] : [artist], album);

    private static void Matching(Action<bool, string> check)
    {
        var film = Title("Movie", "Una  Película", 2020, new() { ["Imdb"] = "tt0000001", ["Tmdb"] = "11" });
        var remake = Title("Movie", "Una Película", 2024, new() { ["Tmdb"] = "12" });
        var twins = new[] { Title("Movie", "Gemela", 2021), Title("Movie", "Gemela", 2021) };
        var copies = new[] { Title("Movie", "Copia", 2022, new() { ["Tmdb"] = "13" }), Title("Movie", "Copia B", 2022, new() { ["Tmdb"] = "13" }) };
        var show = Title("Series", "Serie", 2010, new() { ["Tvdb"] = "77" });
        var second = Title("Episode", "Dos", 2011, series: show.Id, season: 1, episode: 2);
        var office = new[] { Title("Series", "Oficina", 2001), Title("Series", "Oficina", 2005) };
        var song = Title("Audio", "Canción", artist: "Grupo", album: "Disco");
        var cover = Title("Audio", "Canción", artist: "Otros", album: "Disco");
        var matcher = new PlayMatcher([film, remake, .. twins, .. copies, show, second, .. office, song, cover]);
        var row = Row("x", new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)) with { Genres = ["Archivo"] };
        string N(PlayTitle t) => t.Id.ToString("N");
        PlayRow Film(string title, int? year, Dictionary<string, string>? ids = null, string? item = null) =>
            matcher.Match(row with { Title = title, Year = year, ProviderIds = ids ?? [], Item = item });

        var found = Film("otro nombre", null, item: N(film));
        check(found.Item == N(film) && found.Genres is ["Biblioteca"] && found.Title == "otro nombre", "wrapped: a Jellyfin ID is enough, and brings the library's genres");
        check(Film("otro", null, item: N(show)) is { Item: null, Genres: ["Archivo"] }, "wrapped: a Jellyfin ID of another type is not used");
        check(Film("otro", 1999, new() { ["Imdb"] = "tt0000001" }).Item == N(film), "wrapped: a film is found by its IDs");
        check(Film("una película", 2024).Item == N(remake) && Film("una película", 2020).Item == N(film), "wrapped: a film is found by title and year");
        check(Film("Una Película", null).Item == null && Film("Una Película", 2021).Item == null, "wrapped: a title without its exact year is not enough");
        check(Film("Una Película", 2020, new() { ["Tmdb"] = "99" }).Item == null, "wrapped: a title whose IDs disagree is another one");
        check(Film("Gemela", 2021).Item == null && Film("Copia", 2022, new() { ["Tmdb"] = "13" }).Item == null, "wrapped: two candidates are none");
        check(Film("Borrada", 2020, item: Guid.NewGuid().ToString("N")) is { Item: null, Title: "Borrada" }, "wrapped: a deleted title stays without a link");

        var chapter = row with { Type = "Episode", Title = "Dos", Series = "Serie", Season = 1, Episode = 2, Year = 2011 };
        check(matcher.Match(chapter) is var byName && byName.Item == N(second) && byName.SeriesItem == N(show) && byName.Genres is ["Biblioteca"],
            "wrapped: a series without IDs is found by name, and the episode by its number");
        check(matcher.Match(chapter with { Series = "x", ProviderIds = new() { ["Tvdb"] = "77" } }).Item == N(second), "wrapped: a series is found by its IDs");
        check(matcher.Match(chapter with { Series = "x", SeriesItem = N(show), Item = N(film) }).Item == N(second), "wrapped: a series is found by its Jellyfin ID");
        check(matcher.Match(chapter with { SeriesItem = N(film), Series = "x", Item = N(second) }) is { Item: null, SeriesItem: null },
            "wrapped: neither a film nor an episode is a series");
        check(matcher.Match(chapter with { Episode = 9 }) is { Item: null } lost && lost.SeriesItem == N(show), "wrapped: a missing episode still belongs to its series");
        check(matcher.Match(chapter with { ProviderIds = new() { ["Tvdb"] = "78" } }).SeriesItem == null
            && matcher.Match(chapter with { Series = "Oficina" }).SeriesItem == null, "wrapped: a series with other IDs or with a repeated name is not guessed");

        var tune = row with { Type = "Audio", Title = "canción", Artist = "grupo", Album = "disco" };
        check(matcher.Match(tune).Item == N(song) && matcher.Match(tune with { Artist = "Otros" }).Item == N(cover), "wrapped: a song is found by artist, album and title");
        check(matcher.Match(tune with { Artist = null }).Item == null && matcher.Match(tune with { Album = "Directo" }).Item == null, "wrapped: a song needs the three");
    }

    private const string Good = """{"Id":"tautulli:1","Group":"tautulli:1","Item":null,"Type":"Movie","Title":"Verity","Series":null,"SeriesItem":null,"Season":null,"Episode":null,"Year":2026,"Genres":["Drama"],"ProviderIds":{"imdb":"tt0000001","plex":"x"},"Start":"2025-12-21T10:08:56+02:00","Seconds":4561,"Runtime":4800,"Finished":true,"Device":"Android TV","User":"x"}""";

    private static void Lines(Action<bool, string> check)
    {
        check(PlayImport.Read(Good) is { Seconds: 4561, Finished: true } row && row.Start == new DateTime(2025, 12, 21, 8, 8, 56, DateTimeKind.Utc)
            && row.ProviderIds is { Count: 1 } ids && ids["Imdb"] == "tt0000001", "wrapped: a good line is read, in UTC and with the known IDs");
        foreach (var (from, to, why) in new[]
        {
            ("\"Movie\"", "\"Trailer\"", "type"), ("\"Verity\"", "\" \"", "empty title"), ("\"Verity\"", "null", "no title"), ("\"Verity\"", $"\"{new string('x', 501)}\"", "long title"),
            ("4561", "4801", "more than its length"), ("4561", "-1", "negative time"), ("4561", "\"4561\"", "time as text"), ("4561", "45.5", "broken seconds"), ("4800", "0", "no length"),
            ("+02:00", "", "no time zone"), ("2025-12-21T10:08:56+02:00", "ayer", "date"), ("2025-12", "0001-12", "old date"), ("2026,", "99999,", "year"),
            ("[\"Drama\"]", "null", "no genres"), ("[\"Drama\"]", "[null]", "empty genre"), ("{\"imdb\":\"tt0000001\",\"plex\":\"x\"}", "{\"imdb\":null}", "empty ID"),
            ("\"tautulli:1\",\"Group\"", "\"\",\"Group\"", "empty ID of the row")
        }) check(Good.Contains(from) && PlayImport.Read(Good.Replace(from, to)) == null, $"wrapped: a bad line is skipped ({why})");
        check(PlayImport.Read("[]") == null && PlayImport.Read("null") == null && PlayImport.Read("{") == null, "wrapped: something else is skipped");
        var unknown = Good.Replace("4800", "null");
        check(PlayImport.Read(unknown) != null && PlayImport.Read(unknown.Replace("4561", "14401")) == null, "wrapped: without a length, four hours at most");
    }

    private static void Importing(Action<bool, string> check, string folder)
    {
        var store = new PlayStore(folder);
        var library = new List<PlayTitle> { Title("Movie", "Verity", 2026) };
        var reads = 0;
        PlayImport New() => new(store, () => { reads++; return library; });
        var import = New();
        var (user, other, off) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var active = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var time = active;
        string Line(Guid id, string row, string start, int? year = 2026) =>
            Good.Replace("\"User\":\"x\"", $"\"User\":\"{id:N}\"").Replace("tautulli:1", row).Replace("2025-12-21T10:08:56+02:00", start).Replace("2026,", (year?.ToString() ?? "null") + ",");
        void Leave(params string[] lines)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(store.ImportFile, lines);
            File.SetLastWriteTimeUtc(store.ImportFile, time = time.AddHours(1));
        }
        string[] Ids(Guid id) => [.. store.Years(id).SelectMany(y => store.Read(id, y)).Select(r => r.Id).Order()];

        store.Enable(user, true, active);
        check(import.Run() == new PlayCounts(0, 0, 0), "wrapped: without a file there is nothing to import");
        string[] lines = [Line(user, "a", "2024-05-01T00:00:00Z"), "roto", Line(user, "b", "2025-12-31T23:30:00Z", null), Line(user, "a", "2024-05-01T00:00:00Z"),
            Line(user, "c", "2026-06-01T00:00:00Z"), Line(other, "d", "2024-05-01T00:00:00Z"), Line(off, "e", "2024-05-01T00:00:00Z"), Line(user, "f", "2024-05-01T00:00:00Z").Replace("4561", "99999")];
        Leave(lines);
        check(import.Run() == new PlayCounts(2, 1, 2) && Ids(user).SequenceEqual(["a", "b"]) && store.Years(user).SequenceEqual([2024, 2025]),
            "wrapped: the rows from before the activation are imported once, each one in its year");
        check(store.Read(user, 2024)[0].Item == library[0].Id.ToString("N") && store.Read(user, 2025)[0].Item == null, "wrapped: with their link when there is one");
        check(!Directory.Exists(Path.Combine(folder, other.ToString("N"))) && !Directory.Exists(Path.Combine(folder, off.ToString("N"))), "wrapped: nothing of who did not turn it on");
        check(import.Run() == new PlayCounts(0, 0, 1) && reads == 1 && Ids(user).Length == 2, "wrapped: the same file is imported once, and its unreadable line is still reported");
        store = new PlayStore(folder);
        import = New();
        Leave([.. lines, Line(user, "g", "2023-08-12T00:00:00Z")]);
        check(import.Run().Imported == 1 && Ids(user).SequenceEqual(["a", "b", "g"]), "wrapped: a newer file adds only what is missing, also after a restart");
        store.Enable(other, true, active);
        check(import.Run(other).Imported == 1 && Ids(other).SequenceEqual(["d"]), "wrapped: who turns it on later gets theirs");

        // Erased, and brought again by a newer file.
        store.Erase(user, active.AddDays(10));
        check(!File.ReadAllText(store.ImportFile).Contains(user.ToString("N")), "wrapped: erasing takes the rows out of the file");
        Leave([.. lines, Line(user, "h", "2026-06-10T23:00:00Z"), Line(user, "i", "2026-06-11T01:00:00Z")]);
        store.Enable(user, true, active.AddDays(20));
        check(import.Run().Imported == 1 && Ids(user).SequenceEqual(["i"]), "wrapped: a newer file does not bring back what was erased");
        store.Tidy();
        var left = File.ReadAllText(store.ImportFile);
        check(left.Contains("\"i\"") && !left.Contains("\"h\"") && !left.Contains("\"a\"") && left.Contains(other.ToString("N")) && left.Contains(off.ToString("N")),
            "wrapped: at the start, erased rows leave the file");

        // The row belongs to the ID of the account, whatever its name is now.
        var renamed = Guid.NewGuid();
        store.Enable(renamed, true, active);
        Leave(Line(off, "j", "2024-05-01T00:00:00Z").Replace("Verity", "Nombre antiguo"), Good.Replace("\"User\":\"x\"", "\"User\":\"Nombre antiguo\""));
        check(import.Run() is { Imported: 0, Bad: 1 } && Ids(renamed).Length == 0, "wrapped: a name does not give the history of another account");

        // People without an account: only in the file, and only for administrators.
        string Of(string name, string id, string start) => Line(off, id, start).Replace($"\"User\":\"{off:N}\"", $"\"Person\":\"{name}\"");
        var guests = new PlayGuests(store, () => library);
        Leave(Of("Ana", "k1", "2025-05-01T00:00:00Z"), Of("Ana", "k2", "2025-12-31T23:30:00Z"), Of("Ana", "k1", "2025-05-01T00:00:00Z"),
            Of("Luis", "k3", "2024-05-01T00:00:00Z"), Of(" ", "k4", "2024-05-01T00:00:00Z"), Of("Ana", "k5", "2024-05-01T00:00:00Z").Replace("4561", "99999"),
            Line(renamed, "k6", "2024-05-01T00:00:00Z").Replace("{", "{\"Person\":\"Trampa\","));
        var people = guests.List(TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid"));
        check(people.Select(p => p.Name).SequenceEqual(["Ana", "Luis"]) && people[0].Years.SequenceEqual([2025, 2026]), "wrapped: people without an account come from the file");
        check(guests.Read(people[0].Id) is [{ Id: "k1" }, { Id: "k2" }] own && own[0].Item == library[0].Id.ToString("N")
            && guests.Read(Guid.NewGuid()).Length == 0 && guests.Read(renamed).Length == 0, "wrapped: each one has only their rows, linked to the library");
        check(import.Run() is { Imported: 1, Bad: 1 } && Ids(renamed).SequenceEqual(["k6"]) && !Directory.EnumerateDirectories(folder).Any(d => d.EndsWith(people[0].Id.ToString("N"))),
            "wrapped: they are not imported nor reported as bad lines, and a user's line stays theirs");
        store.Tidy();
        check(guests.List(TimeZoneInfo.Utc).Length == 2, "wrapped: tidying the file keeps them");
        Leave(Of("Luis", "k3", "2024-05-01T00:00:00Z"));
        check(guests.List(TimeZoneInfo.Utc).Single().Name == "Luis" && guests.Read(people[0].Id).Length == 0, "wrapped: without their lines they are gone");
        File.Delete(store.ImportFile);
        check(guests.List(TimeZoneInfo.Utc).Length == 0 && guests.Read(people[1].Id).Length == 0, "wrapped: without a file there is nobody");

        var many = Guid.NewGuid();
        store.Enable(many, true, active);
        Leave([.. Enumerable.Range(0, 5000).Select(i => Line(many, "m" + i, "2025-05-01T00:00:00Z"))]);
        var before = reads;
        check(import.Run().Imported == 5000 && Ids(many).Length == 5000 && reads == before + 1, "wrapped: a long history is read in parts, and the library once");
        check(PlayYears.With(store, many, TimeZoneInfo.Utc) is [2025], "wrapped: its years are known");
        // The same rows again far away in the file, in another part of it, and some new ones.
        Leave([.. Enumerable.Range(0, 5000).Concat(Enumerable.Range(4000, 1500)).Concat(Enumerable.Range(0, 5500)).Select(i => Line(many, "m" + i, i < 5000 ? "2025-05-01T00:00:00Z" : "2024-05-01T00:00:00Z"))]);
        check(import.Run().Imported == 500 && Ids(many).Length == 5500 && store.Years(many).Sum(y => File.ReadAllLines(Path.Combine(folder, many.ToString("N"), y + ".jsonl")).Length) == 5500,
            "wrapped: a row that comes twice, however far, is written once");
        check(PlayYears.With(store, many, TimeZoneInfo.Utc) is [2024, 2025], "wrapped: what is imported changes the years");
        store.Erase(many, active.AddDays(30));
        check(PlayYears.With(store, many, TimeZoneInfo.Utc) is [], "wrapped: and so does erasing");
    }

    private static void Years(Action<bool, string> check, string folder)
    {
        var store = new PlayStore(folder);
        var madrid = TimeZoneInfo.FindSystemTimeZoneById("Europe/Madrid");
        var people = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var (user, second, third, off, unknown) = (people[0], people[1], people[2], people[3], people[4]);
        DateTime At(string time) => DateTime.Parse(time, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        void Add(Guid id, string time, int seconds, string type = "Movie") =>
            store.Add(id, Row(Guid.NewGuid().ToString("N"), At(time)) with { Seconds = seconds, Type = type }, false);
        foreach (var id in people) store.Enable(id, true, At("2027-02-01T00:00:00Z"));
        Add(user, "2025-12-30T22:00:00Z", 100);
        Add(user, "2025-12-31T23:30:00Z", 3600);
        Add(user, "2026-07-01T00:00:00Z", 7200, "Episode");
        Add(user, "2026-07-02T00:00:00Z", 90000, "Audio");
        Add(user, "2026-12-31T23:30:00Z", 36000);
        Add(user, "2027-01-02T00:00:00Z", 100);
        check(PlayYears.Rows(store, user, 2026).Select(r => r.Seconds).SequenceEqual([3600, 7200, 90000, 36000]), "wrapped: a year goes with a day more on each side");
        check(PlayYears.With(store, user, madrid) is [2025, 2026, 2027] && PlayYears.With(store, second, madrid) is [], "wrapped: only the years with something");

        store.Add(user, Row("begun", At("2026-11-01T00:00:00Z")) with { Title = "Empezada", Item = "f1", Seconds = 0 }, false);
        foreach (var (id, title, item, done) in new[] { ("done", "Otra", "f1", true), ("again", "empezada", null, true), ("half", "Empezada", "f1", false), ("no", "Distinta", "f2", true) })
            store.Add(user, Row(id, At("2027-01-20T00:00:00Z")) with { Title = title, Item = item, Finished = done }, false);
        check(PlayYears.Finished(store, user, 2026, PlayYears.Rows(store, user, 2026)).Select(r => r.Id).SequenceEqual(["done", "again"]),
            "wrapped: what was finished after the year goes apart, only for what began in it");
        foreach (var (id, item, done, time) in new[] { ("before", "f1", true, "2023-03-01T00:00:00Z"), ("not", "f1", false, "2023-04-01T00:00:00Z"), ("other", "f3", true, "2023-05-01T00:00:00Z") })
            store.Add(user, Row(id, At(time)) with { Title = id, Item = item, Finished = done }, false);
        check(PlayYears.Finished(store, user, 2026, PlayYears.Rows(store, user, 2026)).Select(r => r.Id).SequenceEqual(["before", "done", "again"]),
            "wrapped: and what was finished in an earlier one");
        store.Add(user, Row("same", At("2026-11-20T00:00:00Z")) with { Title = "Empezada", Item = "f1", Finished = true, Seconds = 0 }, false);
        check(!PlayYears.Finished(store, user, 2026, PlayYears.Rows(store, user, 2026)).Any(r => r.Id == "same"), "wrapped: a row of the year does not go twice");

        Add(second, "2026-03-01T00:00:00Z", 20000);
        Add(off, "2026-03-01T00:00:00Z", 99999);
        store.Enable(off, false, At("2027-02-01T00:00:00Z"));
        check(PlayYears.Ranking(store, user, [user, second, off], 2026, madrid) == null, "wrapped: no ranking with two people");
        Add(third, "2026-03-01T00:00:00Z", 1800);
        var ranking = PlayYears.Ranking(store, user, [user, second, third, off], 2026, madrid)!;
        check(ranking.Hours.SequenceEqual([5.6, 3, 0.5]) && ranking.Place == 2, "wrapped: the ranking counts video hours, of the local year, of who has it on");
        check(JsonSerializer.Serialize(ranking) == """{"Hours":[5.6,3,0.5],"Place":2}""", "wrapped: the ranking says nothing about the others");
        check(PlayYears.Ranking(store, third, [user, second, third, unknown], 2024, madrid) is { Place: 1, Hours: [0, 0, 0, 0] }, "wrapped: a tie");
        check(PlayYears.Ranking(store, off, people, 2026, madrid) == null, "wrapped: who does not take part does not see it");
    }
}
