using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// A title of the library, with only what is needed to recognize it.
internal sealed record PlayTitle(Guid Id, string Type, string Name, string? Original, int? Year, string[] Genres, Dictionary<string, string> ProviderIds,
    Guid? Series = null, int? Season = null, int? Episode = null, string[]? Artists = null, string? Album = null);

// Finds each row in the library. Without a single match the row keeps its title and no link. Nothing is guessed.
internal sealed class PlayMatcher
{
    private readonly Dictionary<Guid, PlayTitle> _titles;
    private readonly ILookup<(string Type, string Provider, string Value), PlayTitle> _ids;
    private readonly ILookup<(string Type, string Name), PlayTitle> _names;
    private readonly ILookup<(Guid Series, int? Season, int? Episode), PlayTitle> _episodes;

    internal PlayMatcher(IEnumerable<PlayTitle> titles)
    {
        _titles = titles.DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        _ids = _titles.Values.SelectMany(t => t.ProviderIds.Select(p => (Key: (t.Type, p.Key, p.Value), Title: t))).ToLookup(p => p.Key, p => p.Title);
        _names = _titles.Values.Where(t => t.Type != "Episode")
            .SelectMany(t => new[] { ImportInput.TitleKey(t.Name), ImportInput.TitleKey(t.Original) }.Where(n => n != "").Distinct()
                .Select(n => (Key: (t.Type, n), Title: t))).ToLookup(p => p.Key, p => p.Title);
        _episodes = _titles.Values.Where(t => t is { Type: "Episode", Series: not null, Episode: not null })
            .ToLookup(t => (t.Series!.Value, t.Season, t.Episode));
    }

    // The library's genres replace the ones of the file, because each server names them in its own way.
    internal PlayRow Match(PlayRow row)
    {
        if (row.Type != "Episode")
        {
            var found = Find(row.Type, row.Item, row.ProviderIds, row.Title, row);
            return row with { Item = found?.Id.ToString("N"), SeriesItem = null, Genres = found?.Genres ?? row.Genres };
        }
        var series = Find("Series", row.SeriesItem, row.ProviderIds, row.Series, row);
        var episode = series == null || row.Episode == null ? null : Single(_episodes[(series.Id, row.Season, row.Episode)]);
        return row with { Item = episode?.Id.ToString("N"), SeriesItem = series?.Id.ToString("N"), Genres = series?.Genres ?? row.Genres };
    }

    private PlayTitle? Find(string type, string? item, Dictionary<string, string> ids, string? name, PlayRow row)
    {
        if (Guid.TryParse(item, out var id) && _titles.TryGetValue(id, out var known) && known.Type == type) return known;
        var same = ids.SelectMany(p => _ids[(type, p.Key, p.Value)]).Distinct().Where(t => !Conflict(ids, t)).ToArray();
        if (same.Length > 0) return Single(same);
        // The year of a series does not come in the row, so its name is enough only when there is nothing better.
        if (type == "Series" && ids.Count > 0) return null;
        return Single(_names[(type, ImportInput.TitleKey(name))].Where(t => !Conflict(ids, t) && type switch
        {
            "Movie" => row.Year != null && t.Year == row.Year,
            "Audio" => ImportInput.TitleKey(t.Album) == ImportInput.TitleKey(row.Album) && !string.IsNullOrWhiteSpace(row.Artist)
                && t.Artists?.Any(a => ImportInput.TitleKey(a) == ImportInput.TitleKey(row.Artist)) == true,
            _ => true
        }));
    }

    private static bool Conflict(Dictionary<string, string> ids, PlayTitle title) =>
        ids.Any(p => title.ProviderIds.TryGetValue(p.Key, out var value) && value != p.Value);

    private static PlayTitle? Single(IEnumerable<PlayTitle> found) => found.Take(2).ToArray() is [var one] ? one : null;
}

internal sealed record PlayCounts(int Imported, int Matched, int Bad);

// Brings the history that another program left in import.jsonl. It only writes the rows of the Wrapped.
internal sealed class PlayImport(PlayStore store, Func<IEnumerable<PlayTitle>> library)
{
    private const int Batch = 2000;

    // The import does not need the cleaning: it leaves out by itself what was erased.
    internal void Start(ILogger logger)
    {
        try { store.Tidy(); }
        catch (Exception ex) { logger.LogWarning("Wrapped could not remove what was erased ({Kind})", ex.GetType().Name); }
        Run(null, logger);
    }

    // Only counts in the log, never titles or names.
    internal void Run(Guid? only, ILogger logger)
    {
        try
        {
            var counts = Run(only);
            if (counts is { Imported: 0, Bad: 0 }) return;
            logger.LogInformation("Wrapped imported {Imported} playbacks: {Matched} found in the library, {Missing} not found, {Bad} lines skipped",
                counts.Imported, counts.Matched, counts.Imported - counts.Matched, counts.Bad);
        }
        // It is tried again when Jellyfin starts.
        catch (Exception ex) { logger.LogWarning("Wrapped could not finish the import ({Kind})", ex.GetType().Name); }
    }

    // Of one user, or of everyone that turned it on. A file that was already read is not read again.
    internal PlayCounts Run(Guid? only = null)
    {
        lock (store.ImportGate)
        {
            if (store.ImportVersion() is not { } version) return new(0, 0, 0);
            PlayMatcher? matcher = null;
            var wanted = new Dictionary<Guid, PlaySettings?>();
            var waiting = new Dictionary<Guid, List<PlayRow>>();
            var had = new Dictionary<Guid, HashSet<string>>();
            var (count, imported, matched, bad) = (0, 0, 0, 0);
            Exception? failed = null;
            var enough = Enough(Rows().Select(r => (r.User, r.Row.Id, r.Row.Group, r.Row.Type, r.Row.Seconds)));
            // On most starts everyone has it already.
            if (wanted.Values.All(settings => settings == null)) return new(0, 0, bad);
            bad = 0;
            foreach (var (user, row) in Rows())
            {
                if (!enough.Contains((user, row.Group))) continue;
                if (!waiting.TryGetValue(user, out var rows)) waiting[user] = rows = [];
                rows.Add(row);
                if (++count >= Batch) Flush();
            }
            Flush();
            foreach (var (user, settings) in wanted.ToArray()) if (settings != null) Try(user, () => store.MarkImported(user, version));
            return failed == null ? new(imported, matched, bad) : throw failed;

            IEnumerable<(Guid User, PlayRow Row)> Rows()
            {
                foreach (var line in store.ImportLines())
                {
                    if (PlayStore.Origin(line) is not { } origin)
                    {
                        if (!string.IsNullOrWhiteSpace(line) && PlayStore.Person(line) == null) bad++;
                        continue;
                    }
                    if (only != null && origin.User != only) continue;
                    if (!wanted.TryGetValue(origin.User, out var settings))
                        wanted[origin.User] = settings = store.Known(origin.User) is { Enabled: true } on && on.Imported != version ? on : null;
                    if (settings == null) continue;
                    if (Read(line) is not { } row) bad++;
                    // What came later was recorded by the plugin itself.
                    else if (!(row.Start >= settings.ActivatedAt || row.Start <= settings.ErasedAt)) yield return (origin.User, row);
                }
            }

            void Flush()
            {
                foreach (var (user, rows) in waiting)
                    Try(user, () =>
                    {
                        if (!had.TryGetValue(user, out var known)) had[user] = known = store.Ids(user);
                        var added = store.Import(user, rows, known, row => (matcher ??= new(library())).Match(row));
                        imported += added.Length;
                        matched += added.Count(r => r.Type == "Episode" ? r.SeriesItem != null : r.Item != null);
                    });
                waiting.Clear();
                count = 0;
            }

            void Try(Guid user, Action action)
            {
                try { action(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The files of this user cannot be read or written now. The others go on, and this one is tried again another time.
                    failed = ex;
                    wanted[user] = null;
                }
            }
        }
    }

    // The playbacks that lasted long enough to count. One with pauses can come in several rows, and one row can come twice.
    internal static HashSet<(T Owner, string Group)> Enough<T>(IEnumerable<(T Owner, string Id, string Group, string Type, int Seconds)> rows) =>
        [.. rows.DistinctBy(r => (r.Owner, r.Id))
            .GroupBy(r => (r.Owner, r.Group)).Where(g => g.Sum(r => (long)r.Seconds) >= PlayRow.Least(g.First().Type)).Select(g => g.Key)];

    // Null when something in the line is not as expected.
    internal static PlayRow? Read(string line)
    {
        PlayRow? row;
        try { row = JsonSerializer.Deserialize<PlayRow>(line); }
        catch (JsonException) { return null; }
        if (row is not { Id: not null, Group: not null, Title: not null, Genres: not null, ProviderIds: not null, Type: "Movie" or "Episode" or "Audio" }
            || !Text(row.Id, 200) || !Text(row.Group, 200) || !Text(row.Title, 500)
            || new[] { row.Series, row.Artist, row.Album, row.Device, row.Item, row.SeriesItem }.Any(t => t != null && !Text(t, 500, empty: true))
            || row.Genres.Length > 50 || row.Genres.Any(g => g == null || !Text(g, 100))
            || row.ProviderIds.Count > 20 || row.ProviderIds.Any(p => p.Value == null || !Text(p.Key, 50) || !Text(p.Value, 200))
            || row.Season is < 0 or > 100_000 || row.Episode is < 0 or > 100_000 || row.Year is < 1800 or > 2200
            || row.Start.Kind == DateTimeKind.Unspecified || row.Start.Year is < 2000 or > 2200
            || row.Runtime is <= 0 or > 7 * 86400 || row.Seconds < 0 || row.Seconds > (row.Runtime ?? 4 * 3600)) return null;
        return row with { Start = row.Start.ToUniversalTime(), ProviderIds = Recommendations.ExternalIds(row.ProviderIds) ?? [] };
    }

    private static bool Text(string value, int most, bool empty = false) =>
        value.Length <= most && (empty || !string.IsNullOrWhiteSpace(value)) && !value.Any(char.IsControl);
}
