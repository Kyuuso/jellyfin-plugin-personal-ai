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
    }

    private static PlayRow Row(string id, DateTime start) =>
        new(id, id, null, "Movie", "Una", null, null, null, null, null, [], [], start, 100, null, false, null);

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

        File.WriteAllText(Path.Combine(folder, user.ToString("N"), "settings.json"), "{");
        store = new PlayStore(folder);
        var refused = false;
        try { store.Enable(user, true, day); } catch (InvalidOperationException) { refused = true; }
        check(refused && !store.Enabled(user) && store.Settings(user) == null, "wrapped: damaged settings do not turn it on");
        store.Erase(user, day);
        store.Enable(user, true, day);
        check(store.Enabled(user), "wrapped: erasing repairs damaged settings");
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

        store.Forget(other);
        check(!Directory.Exists(Path.Combine(folder, other.ToString("N"))) && !store.Enabled(other) && File.ReadAllLines(store.ImportFile) is ["not json"],
            "wrapped: deleting the account leaves nothing");
    }
}
