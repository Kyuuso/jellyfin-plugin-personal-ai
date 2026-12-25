using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// Where something watched goes in AniList or MyAnimeList: one of their entries, and the first and last episode in it. "Own"
// means that the entry is the identifier that the series has in the library.
internal sealed record AnimeTarget(int Id, int Episode, int Last, bool Own = false)
{
    internal static readonly TimeSpan Patience = TimeSpan.FromDays(90);

    internal static string Service(int provider) => provider == 2 ? "AniList" : "Mal";

    // All that can be done without a table. An identifier of the series says nothing about its other seasons.
    internal static AnimeTarget? OwnOf(int provider, MediaKey m) => m is { Kind: "Episode", Season: 1, Episode: { } first and > 0 }
        && int.TryParse(m.Series?.GetValueOrDefault(Service(provider)), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
        ? new(id, first, m.Last ?? first, true) : null;
}

// What the user has corrected: from this episode of a season, or this film, the entry is another one. Without an entry,
// nothing is sent.
internal sealed record AnimeFix(int Provider, string Kind, Dictionary<string, string> Ids, int? Season, int From, int Entry, int Start, string Title)
{
    internal bool Covers(MediaKey m) => Kind == m.Kind && Season == m.Season && (Kind == "Movie" || m.Episode >= From) && Same(Kind == "Movie" ? m.Ids : m.Series);
    internal bool Same(Dictionary<string, string>? ids) => ids != null && Ids.Any(i => ids.GetValueOrDefault(i.Key) == i.Value)
        && Ids.All(i => !ids.TryGetValue(i.Key, out var other) || other == i.Value);
}

// The table of anibridge-mappings. AniList and MyAnimeList have one entry for each season or part of it, and Jellyfin numbers
// the episodes as TVDB or TMDB do.
internal sealed class AnimeMap
{
    // A film has no season.
    internal const int Film = -1;
    internal readonly record struct Place(string Service, string Id, int Season);
    private readonly record struct Range(int Entry, int From, int Until, int Start);

    private static readonly string[] Shows = ["Tvdb", "Tmdb"], Films = ["Tmdb", "Imdb", "Tvdb"];
    private readonly Dictionary<(int Provider, Place Place), List<Range>> _ranges = [];
    // The seasons of each series that the table has for a service, also those with nothing that can be used.
    private readonly Dictionary<(int Provider, string Service, string Id), HashSet<int>> _known = [];
    private readonly Dictionary<(int Provider, int Entry), HashSet<Place>> _sources = [];

    internal DateTimeOffset At { get; private init; }
    internal int Count => _ranges.Count;

    internal static AnimeMap Read(ReadOnlySpan<byte> json, DateTimeOffset at)
    {
        var map = new AnimeMap { At = at };
        var reader = new Utf8JsonReader(json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var place = PlaceOf(reader.GetString()!);
            reader.Read();
            if (place == null || reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); continue; }
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var entry = reader.GetString()!.Split(':');
                reader.Read();
                var provider = entry[0] switch { "anilist" => 2, "mal" => 4, _ => 0 };
                if (provider == 0 || entry.Length != 2 || Number(entry[1]) is not { } id || id <= 0 || reader.TokenType != JsonTokenType.StartObject) { reader.Skip(); continue; }
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var from = reader.GetString()!;
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String) map.Add(provider, place.Value, id, from, reader.GetString()!);
                    else reader.Skip();
                }
            }
        }
        return map;
    }

    private static int? Number(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static Place? PlaceOf(string key) => key.Split(':') switch
    {
        ["tvdb_show" or "tmdb_show", var id, ['s', .. var season]] when Number(season) is { } number => new(key[1] == 'v' ? "Tvdb" : "Tmdb", id, number),
        ["tvdb_movie" or "tmdb_movie" or "imdb_movie", var id] => new(key[0] == 'i' ? "Imdb" : key[1] == 'v' ? "Tvdb" : "Tmdb", id, Film),
        _ => null
    };

    // "3", "1-12" or "13-", which has no end yet.
    private static (int From, int Until)? RangeOf(string text) => text.Split('-') switch
    {
        [var one] when Number(one) is { } n => (n, n),
        [var first, ""] when Number(first) is { } n => (n, int.MaxValue),
        [var first, var last] when Number(first) is { } a && Number(last) is { } b && b >= a => (a, b),
        _ => null
    };

    private void Add(int provider, Place place, int entry, string from, string to)
    {
        var show = (provider, place.Service, place.Id);
        if (!_known.TryGetValue(show, out var seasons)) _known[show] = seasons = [];
        seasons.Add(place.Season);
        // Other forms join or split episodes, and then they cannot be counted one by one.
        if (RangeOf(from) is not { } a || RangeOf(to) is not { From: > 0 } b
            || (a.Until == int.MaxValue ? b.Until != int.MaxValue : b.Until == int.MaxValue || a.Until - a.From != b.Until - b.From)) return;
        if (!_ranges.TryGetValue((provider, place), out var list)) _ranges[(provider, place)] = list = [];
        list.Add(new(entry, a.From, a.Until, b.From));
        if (!_sources.TryGetValue((provider, entry), out var places)) _sources[(provider, entry)] = places = [];
        places.Add(place);
    }

    // The series and films with something of this entry.
    internal IEnumerable<Place> Sources(int provider, int entry) => _sources.GetValueOrDefault((provider, entry)) ?? [];

    private bool Knows(int provider, string service, Dictionary<string, string>? ids, bool film) => ids?.GetValueOrDefault(service) is { } id
        && _known.TryGetValue((provider, service, id), out var seasons) && (film ? seasons.Contains(Film) : seasons.Any(s => s != Film));
    // Whether it is anime, as far as the table knows.
    internal bool Knows(int provider, MediaKey m) => m.Kind == "Movie" ? Films.Any(s => Knows(provider, s, m.Ids, true)) : Shows.Any(s => Knows(provider, s, m.Series, false));

    private AnimeTarget? Locate(int provider, Place place, int first, int last)
    {
        if (!_ranges.TryGetValue((provider, place), out var list)) return null;
        // Two entries for one episode, or a file that begins in one and ends in another, say nothing.
        var found = list.Where(r => r.From <= first && first <= r.Until).Select(r => (r.Entry, Episode: r.Start + first - r.From, Fits: last <= r.Until)).Distinct().Take(2).ToArray();
        return found is [{ Fits: true } one] ? new(one.Entry, one.Episode, one.Episode + last - first) : null;
    }

    // "Shelf" gives the season and the number of every episode of the series in the library.
    internal static AnimeTarget? Find(AnimeMap? map, int provider, MediaKey m, IEnumerable<AnimeFix> fixes, Func<MediaKey, (int Season, int Episode)[]> shelf)
    {
        var film = m.Kind == "Movie";
        var (first, last) = film ? (1, 1) : (m.Episode ?? 0, m.Last ?? m.Episode ?? 0);
        if (first <= 0) return null;
        if (fixes.Where(f => f.Provider == provider && f.Covers(m)).MaxBy(f => f.From) is { } fix)
            return fix.Entry <= 0 || fixes.Any(f => f != fix && f.Provider == provider && f.From > first && f.From <= last && f.Covers(m with { Episode = last })) ? null
                : new(fix.Entry, film ? 1 : fix.Start + first - fix.From, film ? 1 : fix.Start + last - fix.From);
        if (map == null) return AnimeTarget.OwnOf(provider, m);
        return film ? map.FilmOf(provider, m.Ids) : map.EpisodeOf(provider, m, first, last, shelf);
    }

    private AnimeTarget? FilmOf(int provider, Dictionary<string, string> ids)
    {
        var found = Films.Where(s => Knows(provider, s, ids, true)).Select(s => Locate(provider, new(s, ids[s], Film), 1, 1)).Distinct().Take(2).ToArray();
        return found is [{ } one] ? one : null;
    }

    private AnimeTarget? EpisodeOf(int provider, MediaKey m, int first, int last, Func<MediaKey, (int Season, int Episode)[]> shelf)
    {
        if (m.Season is not { } season || season < 0) return null;
        var own = AnimeTarget.OwnOf(provider, m);
        var known = Shows.Where(s => Knows(provider, s, m.Series, false)).ToArray();
        if (known.Length == 0) return own;
        Place In(string service, int number) => new(service, m.Series![service], number);
        (int Season, int Episode)[]? all = null;
        (int Season, int Episode)[] Shelf() => all ??= [.. shelf(m).Where(e => e is { Season: > 0, Episode: > 0 }).Distinct()];
        if (own != null && Apart(own.Id)) return own;

        var found = known.Select(s => (Service: s, Target: Locate(provider, In(s, season), first, last))).ToArray();
        var hits = found.Where(f => f.Target != null).ToArray();
        if (hits.Length == 0 || hits.Select(h => h.Target).Distinct().Count() > 1) return null;
        if (hits.Length == found.Length) return hits[0].Target;
        // The other one knows the series and not this episode. A special can be anything, and the seasons of the library follow
        // one of the two, which is the one that recognizes nearly everything.
        if (season == 0 || Shelf().Length == 0) return null;
        double Part(string service) => Shelf().Count(e => Locate(provider, In(service, e.Season), e.Episode, e.Episode) != null) / (double)Shelf().Length;
        return Part(hits[0].Service) is >= 0.9 and var part && found.Where(f => f.Target == null).All(f => Part(f.Service) <= part) ? hits[0].Target : null;

        // Each season is a series of its own in the library, all of them with the identifiers of the first one except this.
        bool Apart(int entry)
        {
            if (season != 1) return false;
            bool Has(int number) => known.Any(s => _ranges.GetValueOrDefault((provider, In(s, number)))?.Any(r => r.Entry == entry) == true);
            var later = known.SelectMany(s => _known[(provider, s, m.Series![s])]).Where(n => n > 1).Distinct().Where(Has).ToArray();
            if (later.Length == 0 || Has(1) || Shelf().Length == 0 || Shelf().Any(e => e.Season != 1)) return false;
            var size = known.SelectMany(s => later.SelectMany(n => _ranges.GetValueOrDefault((provider, In(s, n))) ?? []))
                .Where(r => r.Entry == entry).Max(r => r.Until == int.MaxValue ? int.MaxValue : r.Start + r.Until - r.From);
            return Math.Max(last, Shelf().Max(e => e.Episode)) <= size;
        }
    }
}
