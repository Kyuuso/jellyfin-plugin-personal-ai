using Jellyfin.Plugin.PersonalAI.Sync;
using System.Text;
using System.Text.Json;

// Which entry of AniList or MyAnimeList each episode or film is.
internal static class AnimeChecks
{
    internal const string Table = """
        {
          "$meta": {"version": "3", "list": [1, {"a": "b"}]},
          "anilist:100": {"mal:200": {"1-12": "1-12"}},
          "tvdb_show:10:s0": {"anilist:190": {"1": "1"}, "mal:290": {"1": "1"}, "anilist:191": {"2-3": "1-2"}},
          "tvdb_show:10:s1": {"anilist:100": {"1-12": "1-12"}, "mal:200": {"1-12": "1-12"}, "anidb:1:R": {"1-12": "1-12"}},
          "tvdb_show:10:s2": {"anilist:101": {"1-12": "1-12"}, "anilist:102": {"13-24": "1-12"}, "mal:201": {"1-12": "1-12"}, "mal:202": {"13-24": "1-12"}},
          "tvdb_show:10:s3": {"anilist:103": {"1-": "1-"}},
          "tmdb_show:20:s0": {"anilist:190": {"1": "1"}, "anilist:192": {"2-3": "1-2"}},
          "tmdb_show:20:s1": {"anilist:100": {"1-12": "1-12"}, "anilist:101": {"13-24": "1-12"}},
          "tmdb_show:20:s2": {"anilist:101": {"1-12": "1-12"}, "anilist:109": {"13-24": "1-12"}},
          "tvdb_show:11:s1": {"anilist:110": {"1-26": "1-52|-2"}, "anilist:111": {"27-28": "1-3"}, "anilist:112": {"30-31": "1-2", "31-32": "4-5"}, "anilist:113": {"40": null}},
          "tvdb_show:12:s1": {"mal:220": {"1-12": "1-12"}},
          "tvdb_show:13:s1": {"anilist:130": {"1-10": "1-10"}},
          "tmdb_show:23:s1": {"anilist:130": {"1-10": "1-10"}, "anilist:131": {"11-20": "1-10"}},
          "tmdb_movie:30": {"anilist:300": {"1": "1"}, "mal:400": {"1": "1"}},
          "imdb_movie:tt0000030": {"anilist:300": {"1": "1"}},
          "tvdb_movie:31": {"anilist:301": {"1": "1"}},
          "imdb_movie:tt0000032": {"anilist:302": {"1": "1-6|-6"}}
        }
        """;

    internal static MediaKey Ep(int? season, int? number, params (string, string)[] ids) =>
        new("Episode", [], ids.ToDictionary(i => i.Item1, i => i.Item2), season, number, TimeSpan.TicksPerHour, "");
    internal static MediaKey Film(params (string, string)[] ids) => new("Movie", ids.ToDictionary(i => i.Item1, i => i.Item2), null, null, null, TimeSpan.TicksPerHour, "");

    internal static void Run(Action<bool, string> check)
    {
        var at = DateTimeOffset.UtcNow;
        var map = AnimeMap.Read(Encoding.UTF8.GetBytes(Table), at);
        (int, int)[] shelf = [];
        string Of(int provider, MediaKey m, params AnimeFix[] fixes) => AnimeMap.Find(map, provider, m, fixes, _ => shelf) is { } t
            ? $"{t.Id}:{t.Episode}{(t.Last != t.Episode ? "-" + t.Last : "")}{(t.Own ? " own" : "")}" : "-";
        void Is(string found, string expected, string why) => check(found == expected, $"{why}: {found}");
        (string, string) tvdb = ("Tvdb", "10"), tmdb = ("Tmdb", "20");

        check(map.At == at && map.Count > 10, "the table is read, whatever else it has");
        Is(Of(2, Ep(1, 3, tvdb, tmdb)), "100:3", "the first season");
        Is(Of(4, Ep(1, 3, tvdb, tmdb)), "200:3", "in the other service, only one source has it");
        Is(Of(2, Ep(2, 5, tvdb, tmdb)), "101:5", "a later season");
        Is(Of(2, Ep(2, 15, tvdb)), "102:3", "the second part of a season is another entry");
        Is(Of(4, Ep(2, 15, tvdb)), "202:3", "in both services");
        Is(Of(2, Ep(3, 40, tvdb)), "103:40", "a season that has not ended");
        Is(Of(2, Ep(2, 15, tvdb, tmdb)), "-", "two sources that differ say nothing");
        Is(Of(2, Ep(1, 3, tvdb, tmdb, ("AniList", "999"))), "100:3", "the table corrects a wrong identifier");
        Is(Of(2, Ep(1, 3, ("Tvdb", "77"), ("AniList", "999"))), "999:3 own", "a series that the table does not know uses its own");
        Is(Of(2, Ep(2, 3, ("Tvdb", "77"), ("AniList", "999"))), "-", "which only says what its first season is");
        Is(Of(2, Ep(1, 3, ("Tvdb", "12"), ("AniList", "999"))), "999:3 own", "and also one that the table only knows for the other service");
        Is(Of(2, Ep(1, 3, ("Tvdb", "77"))), "-", "without identifiers there is nothing");
        foreach (var (season, number) in new (int?, int?)[] { (null, 3), (1, null), (1, 0), (-1, 3) }) Is(Of(2, Ep(season, number, tvdb)), "-", "without a number");
        Is(Of(2, Ep(1, 13, tvdb)), "-", "an episode beyond the end of its entry");

        Is(Of(2, Ep(2, 11, tvdb) with { Last = 12 }), "101:11-12", "a file with two episodes");
        Is(Of(2, Ep(2, 12, tvdb) with { Last = 13 }), "-", "a file that begins in one entry and ends in another");
        Is(Of(2, Ep(1, 5, ("Tvdb", "11"))), "-", "episodes that are joined cannot be counted");
        Is(Of(2, Ep(1, 27, ("Tvdb", "11"))), "-", "ranges of different length neither");
        Is(Of(2, Ep(1, 30, ("Tvdb", "11"))) + " " + Of(2, Ep(1, 31, ("Tvdb", "11"))), "112:1 -", "an episode in two ranges");

        // The library follows TMDB, which has in the first season what TVDB has in two.
        shelf = [.. Enumerable.Range(1, 20).Select(n => (1, n))];
        Is(Of(2, Ep(1, 13, ("Tvdb", "13"), ("Tmdb", "23"))), "131:3", "the source that knows the whole library");
        shelf = [.. shelf, .. Enumerable.Range(1, 10).Select(n => (2, n))];
        Is(Of(2, Ep(1, 13, ("Tvdb", "13"), ("Tmdb", "23"))), "-", "unless it leaves out too many");
        shelf = [];
        Is(Of(2, Ep(1, 13, ("Tvdb", "13"), ("Tmdb", "23"))), "-", "or nobody knows");

        Is(Of(2, Ep(0, 1, tvdb, tmdb)), "190:1", "a special that both have");
        Is(Of(4, Ep(0, 1, tvdb, tmdb)), "290:1", "a special in the only source that has the series");
        Is(Of(2, Ep(0, 2, tvdb, tmdb)), "-", "a special that they number differently");
        Is(Of(2, Ep(0, 2, tvdb)), "191:1", "with only one of them");
        shelf = [.. Enumerable.Range(1, 10).Select(n => (1, n))];
        Is(Of(2, Ep(0, 9, tvdb, tmdb)), "-", "a special that nobody has");

        // Folders with one season each, all as season 1.
        shelf = [.. Enumerable.Range(1, 12).Select(n => (1, n))];
        Is(Of(2, Ep(1, 3, tvdb, ("AniList", "101"))), "101:3 own", "a series that is only the second season");
        Is(Of(2, Ep(1, 3, tvdb, ("AniList", "102"))), "102:3 own", "or its second part");
        shelf = [.. shelf, (1, 13)];
        Is(Of(2, Ep(1, 3, tvdb, ("AniList", "101"))), "100:3", "with more episodes than that, the identifier is wrong");
        shelf = [(1, 1), (2, 1)];
        Is(Of(2, Ep(1, 3, tvdb, ("AniList", "101"))), "100:3", "and with other seasons too");

        Is(Of(2, Film(("Tmdb", "30"), ("Imdb", "tt0000030"))), "300:1", "a film");
        Is(Of(4, Film(("Tmdb", "30"), ("Imdb", "tt0000030"))), "400:1", "a film that one of them knows");
        Is(Of(2, Film(("Tmdb", "30"), ("Tvdb", "31"))), "-", "a film with identifiers of two");
        Is(Of(2, Film(("Imdb", "tt0000032"))), "-", "several parts in one");
        Is(Of(2, Film(("Tmdb", "20"), ("AniList", "999"))), "-", "the number of a series is not the one of a film");
        Is(Of(2, Ep(1, 1, ("Tmdb", "30"))), "-", "nor the other way");

        AnimeFix Fix(int season, int from, int entry, int start = 1) => new(2, "Episode", new() { ["Tvdb"] = "10" }, season, from, entry, start, "x");
        Is(Of(2, Ep(2, 15, tvdb, tmdb), Fix(2, 13, 555)), "555:3", "what the user corrects goes first");
        Is(Of(2, Ep(2, 5, tvdb, tmdb), Fix(2, 13, 555)), "101:5", "from that episode on");
        Is(Of(2, Ep(2, 15, tvdb, tmdb), Fix(2, 1, 554), Fix(2, 13, 555, 4)), "555:6", "the last one that applies");
        Is(Of(2, Ep(2, 12, tvdb) with { Last = 13 }, Fix(2, 1, 554), Fix(2, 13, 555)), "-", "a file between two corrections");
        Is(Of(2, Ep(1, 3, tvdb), Fix(1, 1, 0)), "-", "nothing is sent of what the user leaves out");
        Is(Of(4, Ep(1, 3, tvdb), Fix(1, 1, 555)), "200:3", "each service has its own");
        Is(Of(2, Ep(1, 3, ("Tvdb", "12"), tmdb), Fix(1, 1, 555)), "100:3", "a correction of another series");
        Is(Of(2, Film(("Tmdb", "30")), new AnimeFix(2, "Movie", new() { ["Tmdb"] = "30" }, null, 1, 556, 1, "x")), "556:1", "also for films");

        check(AnimeMap.Find(null, 2, Ep(1, 3, tvdb, ("AniList", "999")), [], _ => []) == new AnimeTarget(999, 3, 3, true)
            && AnimeMap.Find(null, 2, Ep(2, 3, tvdb), [], _ => []) == null && AnimeMap.Find(null, 2, Film(("Tmdb", "30")), [], _ => []) == null,
            "without a table, only the first season with its own identifier");
        check(map.Sources(2, 101).Order(Comparer<AnimeMap.Place>.Create((a, b) => (a.Service, a.Season).CompareTo((b.Service, b.Season))))
            .SequenceEqual([new("Tmdb", "20", 1), new("Tmdb", "20", 2), new("Tvdb", "10", 2)]) && map.Sources(2, 300).Count() == 2 && !map.Sources(2, 5).Any(), "where an entry is");
        check(map.Knows(2, Ep(9, 9, tvdb)) && map.Knows(2, Film(("Tmdb", "30"))) && !map.Knows(2, Ep(1, 1, ("Tvdb", "77"))) && !map.Knows(2, Film(tvdb)), "what is anime");
        foreach (var bad in new[] { "", "[]", "{", Table[..^3], "null" })
        {
            var refused = false;
            try { AnimeMap.Read(Encoding.UTF8.GetBytes(bad), at); } catch (JsonException) { refused = true; }
            check(refused, "a table that is cut is not used");
        }
    }
}
