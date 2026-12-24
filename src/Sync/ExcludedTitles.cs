using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// What the excluded libraries have and had, with the last identification of each title. Once its file is gone, or a refresh
// has removed its identifiers, nobody else could tell that it was there, and what others play of it must still stay here.
internal sealed class ExcludedTitles
{
    // "Doubts" are about a title that may have been in a library, for one account. See Update.
    internal sealed record Entry(Guid[] Libraries, MediaKey Media, Doubt[]? Doubts = null);
    internal sealed record Doubt(Guid Owner, Guid Library);
    // Everything that was saved before this date has been read, in these libraries and folders. Each library has the accounts
    // that exclude it.
    internal sealed record Saved(DateTime Until, Dictionary<Guid, Guid[]> Libraries, Dictionary<Guid, Entry> Titles, Dictionary<Guid, string[]>? Folders = null)
    {
        private ILookup<string, Guid>? _keys;
        internal ILookup<string, Guid> Keys => _keys ??= Titles.SelectMany(t => t.Value.Media.AllKeys().Select(k => (k, t.Key))).ToLookup(e => e.k, e => e.Key);
    }

    private readonly string? _file;
    private readonly Lock _lock = new();
    private volatile Saved? _saved;
    private DateTime _written;
    private bool _late;

    // Without a file, it only lasts as long as this object.
    internal ExcludedTitles(string? file = null) => _file = file;

    // Something else may have the file open. As with the libraries, nothing can be said until it can be read.
    internal Saved Current
    {
        get
        {
            if (_saved is { } known) return known;
            lock (_lock) return _saved ??= Read();
        }
    }

    private Saved Read()
    {
        try
        {
            if (File.Exists(_file) && JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(_file)) is { Libraries: not null, Titles: not null } saved
                && !saved.Libraries.ContainsValue(null!) && saved.Titles.Values.All(t => t is { Libraries: not null, Media: not null } && t.Media.Complete()
                    && t.Doubts?.Contains(null!) != true)) return saved;
        }
        // It is damaged, and the libraries are read again.
        catch (JsonException) { }
        return new(default, [], []);
    }

    internal bool Knows(Guid owner, Guid[] excluded) => Current.Libraries is var known && excluded.All(l => known.TryGetValue(l, out var owners) && owners.Contains(owner));

    // "excluded" has the accounts that exclude each library. "read" gives the titles of one of them, or those of any that were
    // saved since a date, if there is one. "place" gives the folders of a library, since Jellyfin does not save the titles
    // again when an administrator passes their folder to another one. "before" gives the titles that an account knew and were
    // already deleted when it excluded a library. Nobody can tell in which one they were, and only that account doubts.
    internal void Update(Dictionary<Guid, Guid[]> excluded, Func<Guid?, DateTime, IEnumerable<(Guid Item, Guid[] Libraries, MediaKey Media)>> read,
        Func<Guid, IEnumerable<(Guid Item, MediaKey Media)>> before, Func<Guid, string[]> place)
    {
        lock (_lock)
        {
            var saved = Current;
            if (excluded.Count == 0 && saved.Libraries.Count == 0 && !_late) return;
            var start = DateTime.UtcNow;
            var titles = saved.Titles.Select(t => (t.Key, Value: t.Value with { Libraries = [.. t.Value.Libraries.Where(excluded.ContainsKey)],
                    Doubts = Some(t.Value.Doubts?.Where(d => excluded.GetValueOrDefault(d.Library)?.Contains(d.Owner) == true)) }))
                .Where(t => t.Value.Libraries.Length > 0 || t.Value.Doubts != null).ToDictionary(t => t.Key, t => t.Value);
            var changed = excluded.Count != saved.Libraries.Count
                || excluded.Any(e => !saved.Libraries.TryGetValue(e.Key, out var owners) || !owners.ToHashSet().SetEquals(e.Value));
            var folders = excluded.Keys.ToDictionary(l => l, place);
            string[] Old(Guid library) => saved.Folders?.GetValueOrDefault(library) ?? [];
            changed |= folders.Any(f => !f.Value.ToHashSet().SetEquals(Old(f.Key)));
            void Add(Guid item, Guid[] libraries, MediaKey media, params Doubt[] doubts)
            {
                var old = titles.GetValueOrDefault(item);
                var next = new Entry([.. libraries.Union(old?.Libraries ?? []).Order()], old == null ? media.Bare() : media.Bare().After(old.Media),
                    Some((old?.Doubts ?? []).Union(doubts)));
                if (old != null && old.Libraries.SequenceEqual(next.Libraries) && old.Doubts?.Length == next.Doubts?.Length && old.Media.AllKeys().ToHashSet().SetEquals(next.Media.AllKeys())) return;
                titles[item] = next;
                changed = true;
            }
            foreach (var (library, owners) in excluded)
                foreach (var owner in owners.Except(saved.Libraries.GetValueOrDefault(library) ?? []))
                    // What the account knows of it can be older than its last identification in one of these libraries.
                    foreach (var (item, media) in before(owner))
                        Add(item, [], titles.TryGetValue(item, out var there) ? there.Media.After(media.Bare()) : media, new Doubt(owner, library));
            foreach (var library in excluded.Keys.Where(l => !saved.Libraries.ContainsKey(l)))
                foreach (var (item, libraries, media) in read(library, default)) Add(item, libraries, media);
            // Some minutes more, in case the clock was moved.
            var known = excluded.Keys.Where(saved.Libraries.ContainsKey).ToArray();
            DateTime Since() => known.Any(l => folders[l].Except(Old(l)).Any()) ? default : (saved.Until < start ? saved.Until : start).AddMinutes(-5);
            if (known.Length > 0) foreach (var (item, libraries, media) in read(null, Since())) Add(item, libraries, media);
            // The date alone is not worth a write every time. Reading a little more after a restart does no harm.
            Save(new(start, excluded, titles, folders), changed || start - _written > TimeSpan.FromHours(1));
        }
    }

    // An administrator has renamed or moved a library, and it has another ID now. The old one also counts until every account
    // has the new one. See Update.
    internal void Follow(Func<Guid[], Guid[]> follow)
    {
        lock (_lock)
        {
            var saved = Current;
            Guid[] Both(Guid[] ids) => [.. ids.Union(follow(ids)).Order()];
            Guid[] ids = [.. saved.Libraries.Keys];
            if (follow(ids).SequenceEqual(ids)) return;
            Save(saved with { Titles = saved.Titles.ToDictionary(t => t.Key, t => t.Value with { Libraries = Both(t.Value.Libraries),
                    Doubts = t.Value.Doubts?.SelectMany(d => Both([d.Library]).Select(l => d with { Library = l })).Distinct().ToArray() }),
                Libraries = saved.Libraries.SelectMany(l => Both([l.Key]).Select(id => (Id: id, l.Value))).GroupBy(l => l.Id)
                    .ToDictionary(g => g.Key, g => g.SelectMany(l => l.Value).Distinct().ToArray()) }, true);
        }
    }

    private static Doubt[]? Some(IEnumerable<Doubt>? doubts) => doubts?.ToArray() is { Length: > 0 } some ? some : null;

    // What has just been read counts from now on, although the file cannot be written yet. The next time writes it.
    private void Save(Saved next, bool write)
    {
        _saved = next;
        _late |= write;
        if (!_late || _file == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        if (next.Libraries.Count == 0) File.Delete(_file); else SafeFile.Write(_file, JsonSerializer.SerializeToUtf8Bytes(next));
        (_written, _late) = (DateTime.UtcNow, false);
    }

    // The titles of these libraries, which this account excludes, that share an identifier with any of these, and those of these items.
    internal (Guid Item, MediaKey Media)[] Find(Guid owner, Guid[] excluded, IEnumerable<string> keys, IEnumerable<Guid> items)
    {
        var saved = Current;
        return [.. keys.SelectMany(k => saved.Keys[k]).Concat(items.Where(saved.Titles.ContainsKey)).Distinct().Select(i => (Item: i, Entry: saved.Titles[i]))
            .Where(t => t.Entry.Libraries.Any(excluded.Contains) || t.Entry.Doubts?.Any(d => d.Owner == owner && excluded.Contains(d.Library)) == true).Select(t => (t.Item, t.Entry.Media))];
    }
}
