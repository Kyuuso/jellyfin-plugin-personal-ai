using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// The folders that each library had. Jellyfin gives a library another ID when it is renamed, and what a user excluded
// must stay excluded. Only a digest of each folder is stored, since paths do not belong in the data of the accounts.
internal sealed class LibraryMap
{
    private readonly string _file;
    private readonly object _gate = new();
    private Dictionary<Guid, string[]> _known = [];
    private Dictionary<Guid, string[]> _current = [];
    private bool _dirty;

    internal LibraryMap(string file)
    {
        _file = file;
        try { if (File.Exists(file)) _known = JsonSerializer.Deserialize<Dictionary<Guid, string[]>>(File.ReadAllBytes(file)) ?? []; }
        // It is filled again with the libraries that exist now.
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private static string Digest(string folder) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.TrimEnd('/', '\\').Replace('\\', '/'))));

    internal void Remember(IEnumerable<(Guid Id, string[] Folders)> libraries)
    {
        lock (_gate)
        {
            // A library that has just been created or renamed may not know its folders yet.
            _current = libraries.Where(l => l.Folders.Length > 0).DistinctBy(l => l.Id)
                .ToDictionary(l => l.Id, l => l.Folders.Select(Digest).Distinct().Order().ToArray());
            foreach (var (id, folders) in _current)
                if (_known.GetValueOrDefault(id)?.SequenceEqual(folders) != true)
                {
                    _known = new(_known) { [id] = folders };
                    _dirty = true;
                }
            if (!_dirty) return;
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            SafeFile.Write(_file, JsonSerializer.SerializeToUtf8Bytes(_known));
            _dirty = false;
        }
    }

    // Whether a file belongs to one of these libraries, even if they have another ID now.
    internal bool Covers(Guid[] libraries, string? path)
    {
        Dictionary<Guid, string[]> known;
        lock (_gate) known = _known;
        var folders = libraries.SelectMany(id => known.GetValueOrDefault(id) ?? []).ToHashSet();
        if (folders.Count == 0) return false;
        for (var at = path?.Replace('\\', '/').TrimEnd('/'); !string.IsNullOrEmpty(at); at = at.LastIndexOf('/') is > 0 and var cut ? at[..cut] : null)
            if (folders.Contains(Digest(at))) return true;
        return false;
    }

    // The same libraries with the ID that they have now. One that does not exist any more keeps the ID it had.
    internal Guid[] Follow(Guid[] libraries)
    {
        lock (_gate)
            return libraries.SelectMany(id =>
            {
                if (_current.ContainsKey(id) || _known.GetValueOrDefault(id) is not { } folders) return [id];
                var now = _current.Where(l => l.Value.Intersect(folders).Any()).Select(l => l.Key).ToArray();
                return now.Length > 0 ? now : [id];
            }).Distinct().ToArray();
    }
}
