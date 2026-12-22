using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// Jellyfin derives the ID of a library from its name, so a renamed library gets another one, and a new library with the
// old name gets the old ID. What a user excluded is recognized by its folders. Only a digest of each folder is stored,
// since paths do not belong in the data of the accounts.
internal sealed class LibraryMap
{
    // The folders that each library had, and the libraries that did not exist last time.
    internal sealed record Saved(Dictionary<Guid, string[]> Folders, Guid[] Absent);
    private readonly string? _file;
    private volatile Saved _saved = new([], []);

    // Without a file, it only lasts as long as this object.
    internal LibraryMap(Saved saved) => _saved = saved;
    internal Saved Current => _saved;
    internal LibraryMap(string file)
    {
        _file = file;
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Saved>(File.ReadAllBytes(file)) is { Folders: not null, Absent: not null } saved
                && !saved.Folders.ContainsValue(null!)) _saved = saved;
        }
        // It is filled again with the libraries that exist now.
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private static string Digest(string folder) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.Replace('\\', '/').TrimEnd('/'))));

    // Compares the libraries with the last ones. "apply" changes the exclusions of the accounts, and the new folders are
    // only kept once it has saved them. Only the poll loop calls this.
    internal void Update(IEnumerable<(Guid Id, string[] Folders)> libraries, Guid[] excluded, Action<Func<Guid[], Guid[]>> apply)
    {
        var now = libraries.DistinctBy(l => l.Id).ToDictionary(l => l.Id, l => l.Folders.Select(Digest).Distinct().Order().ToArray());
        var saved = _saved;
        var known = new Dictionary<Guid, string[]>(saved.Folders);
        var places = new Dictionary<Guid, Guid[]>();
        Guid[] Place(Guid id)
        {
            if (places.TryGetValue(id, out var place)) return place;
            if (!saved.Folders.TryGetValue(id, out var folders)) return [id];
            var here = now.GetValueOrDefault(id);
            // A name that was free belongs to another library now, unless that one has the same folders.
            var same = here != null && (saved.Absent.Contains(id) ? here.SequenceEqual(folders) : here.Intersect(folders).Any() || folders.Length == 0);
            var heir = same ? default : now.FirstOrDefault(l => folders.Length > 0 && l.Value.SequenceEqual(folders)).Key;
            if (heir != default) return places[id] = [heir];
            if (here == null) return places[id] = [id];
            // What was excluded stays so when it leaves its library. The library itself may have been moved to another disk,
            // unless its new folders come from another one or the old ones are there.
            var left = folders.Except(here).ToArray();
            if (left.Length == 0 && same) return places[id] = [id];
            // The same one if this is tried again.
            var own = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(id + string.Concat(same ? left : folders)))[..16]);
            known[own] = same ? left : folders;
            return places[id] = same || !(now.Any(l => l.Key != id && l.Value.Intersect(folders).Any())
                || saved.Folders.Any(k => k.Key != id && k.Value.Intersect(here).Any())) ? [id, own] : [own];
        }
        // An account must never point to folders that are not saved.
        foreach (var id in excluded) Place(id);
        Save(new(new(known), saved.Absent));
        apply(ids => ids.SelectMany(Place).Distinct().ToArray());
        foreach (var (id, folders) in now) known[id] = folders;
        Save(new(known, known.Keys.Where(id => !now.ContainsKey(id)).Order().ToArray()));
    }

    private void Save(Saved next)
    {
        if (next.Absent.SequenceEqual(_saved.Absent) && next.Folders.Count == _saved.Folders.Count
            && next.Folders.All(n => _saved.Folders.TryGetValue(n.Key, out var folders) && folders.SequenceEqual(n.Value))) return;
        if (_file != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            SafeFile.Write(_file, JsonSerializer.SerializeToUtf8Bytes(next));
        }
        _saved = next;
    }

    // Whether a file belongs to one of these libraries, also while they have another ID.
    internal bool Excludes(Guid[] excluded, IEnumerable<Guid> libraries, string? path)
    {
        if (excluded.Length == 0) return false;
        if (libraries.Any(excluded.Contains)) return true;
        var known = _saved.Folders;
        var folders = excluded.SelectMany(id => known.GetValueOrDefault(id) ?? []).ToHashSet();
        if (folders.Count == 0) return false;
        for (var at = path?.Replace('\\', '/').TrimEnd('/'); !string.IsNullOrEmpty(at); at = at.LastIndexOf('/') is > 0 and var cut ? at[..cut] : null)
            if (folders.Contains(Digest(at))) return true;
        return false;
    }
}
