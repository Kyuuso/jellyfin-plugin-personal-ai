using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// What the excluded libraries have and had, with the last identification of each title. Once its file is gone, or a refresh
// has removed its identifiers, nobody else could tell that it was there, and what others play of it must still stay here.
internal sealed class ExcludedTitles
{
    internal sealed record Entry(Guid[] Libraries, MediaKey Media);
    // Everything that was saved before this date has been read, in these libraries. Each one has the accounts that exclude it.
    internal sealed record Saved(DateTime Until, Dictionary<Guid, Guid[]> Libraries, Dictionary<Guid, Entry> Titles)
    {
        private ILookup<string, Guid>? _keys;
        internal ILookup<string, Guid> Keys => _keys ??= Titles.SelectMany(t => t.Value.Media.AllKeys().Select(k => (k, t.Key))).ToLookup(e => e.k, e => e.Key);
    }

    private readonly string? _file;
    private readonly Lock _lock = new();
    private volatile Saved _saved = new(default, [], []);
    private DateTime _written;

    // Without a file, it only lasts as long as this object.
    internal ExcludedTitles(string? file = null)
    {
        _file = file;
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(file)) is { Libraries: not null, Titles: not null } saved
                && !saved.Libraries.ContainsValue(null!) && saved.Titles.Values.All(t => t is { Libraries: not null, Media: not null } && t.Media.Complete())) _saved = saved;
        }
        // The libraries are read again.
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    internal Saved Current => _saved;
    internal bool Knows(Guid owner, Guid[] excluded) => _saved.Libraries is var known && excluded.All(l => known.TryGetValue(l, out var owners) && owners.Contains(owner));

    // "excluded" has the accounts that exclude each library. "read" gives the titles of one of them, or those of any that were
    // saved since a date. "before" gives the titles that an account knew and were already deleted when it excluded a library,
    // since nobody can tell in which one they were.
    internal void Update(Dictionary<Guid, Guid[]> excluded, Func<Guid?, DateTime, IEnumerable<(Guid Item, Guid[] Libraries, MediaKey Media)>> read,
        Func<Guid, IEnumerable<(Guid Item, MediaKey Media)>> before)
    {
        lock (_lock)
        {
            var saved = _saved;
            if (excluded.Count == 0 && saved.Libraries.Count == 0) return;
            var start = DateTime.UtcNow;
            var titles = saved.Titles.Select(t => (t.Key, Value: t.Value with { Libraries = [.. t.Value.Libraries.Where(excluded.ContainsKey)] }))
                .Where(t => t.Value.Libraries.Length > 0).ToDictionary(t => t.Key, t => t.Value);
            var changed = excluded.Count != saved.Libraries.Count
                || excluded.Any(e => !saved.Libraries.TryGetValue(e.Key, out var owners) || !owners.ToHashSet().SetEquals(e.Value));
            void Add(Guid item, Guid[] libraries, MediaKey media)
            {
                var old = titles.GetValueOrDefault(item);
                var next = new Entry([.. libraries.Union(old?.Libraries ?? []).Order()], old == null ? media.Bare() : media.Bare().After(old.Media));
                if (old != null && old.Libraries.SequenceEqual(next.Libraries) && old.Media.AllKeys().ToHashSet().SetEquals(next.Media.AllKeys())) return;
                titles[item] = next;
                changed = true;
            }
            foreach (var (library, owners) in excluded)
                foreach (var owner in owners.Except(saved.Libraries.GetValueOrDefault(library) ?? []))
                    foreach (var (item, media) in before(owner)) Add(item, [library], media);
            foreach (var library in excluded.Keys.Where(l => !saved.Libraries.ContainsKey(l)))
                foreach (var (item, libraries, media) in read(library, default)) Add(item, libraries, media);
            // Some minutes more, in case the clock was moved.
            if (excluded.Keys.Any(saved.Libraries.ContainsKey))
                foreach (var (item, libraries, media) in read(null, (saved.Until < start ? saved.Until : start).AddMinutes(-5))) Add(item, libraries, media);
            // The date alone is not worth a write every time. Reading a little more after a restart does no harm.
            Save(new(start, excluded, titles), changed || start - _written > TimeSpan.FromHours(1));
        }
    }

    // An administrator has renamed or moved a library, and it has another ID now. The old one also counts until every account
    // has the new one. See Update.
    internal void Follow(Func<Guid[], Guid[]> follow)
    {
        lock (_lock)
        {
            var saved = _saved;
            Guid[] Both(Guid[] ids) => [.. ids.Union(follow(ids)).Order()];
            Guid[] ids = [.. saved.Libraries.Keys];
            if (follow(ids).SequenceEqual(ids)) return;
            Save(saved with { Titles = saved.Titles.ToDictionary(t => t.Key, t => t.Value with { Libraries = Both(t.Value.Libraries) }),
                Libraries = saved.Libraries.SelectMany(l => Both([l.Key]).Select(id => (Id: id, l.Value))).GroupBy(l => l.Id)
                    .ToDictionary(g => g.Key, g => g.SelectMany(l => l.Value).Distinct().ToArray()) }, true);
        }
    }

    private void Save(Saved next, bool write)
    {
        if (write && _file != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            if (next.Libraries.Count == 0) File.Delete(_file); else SafeFile.Write(_file, JsonSerializer.SerializeToUtf8Bytes(next));
            _written = DateTime.UtcNow;
        }
        _saved = next;
    }

    // The titles of these libraries that share an identifier with any of these, and those of these items.
    internal (Guid Item, MediaKey Media)[] Find(Guid[] excluded, IEnumerable<string> keys, IEnumerable<Guid> items)
    {
        var saved = _saved;
        return [.. keys.SelectMany(k => saved.Keys[k]).Concat(items.Where(saved.Titles.ContainsKey)).Distinct().Select(i => (Item: i, Entry: saved.Titles[i]))
            .Where(t => t.Entry.Libraries.Any(excluded.Contains)).Select(t => (t.Item, t.Entry.Media))];
    }
}
