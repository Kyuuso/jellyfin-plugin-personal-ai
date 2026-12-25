using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

internal sealed record PlayGuest(Guid Id, string Name, int[] Years);

// People without an account here, whose history only comes in the import file, with "Person" instead of "User".
// Nothing of them is kept apart: without their lines in the file, they are gone.
internal sealed class PlayGuests(PlayStore store, Func<IEnumerable<PlayTitle>> library)
{
    private (long Version, PlayGuest[] People)? _known;

    private static Guid Id(string name) => new(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 16));

    private IEnumerable<(string Name, PlayRow Row)> Lines(Guid? only = null)
    {
        var enough = PlayImport.Enough(All(only));
        return All(only).Where(l => enough.Contains((l.Name, l.Row.Group)));
    }

    private IEnumerable<(string Name, PlayRow Row)> All(Guid? only)
    {
        foreach (var line in store.ImportLines())
            if (PlayStore.Person(line) is { } name && (only == null || Id(name) == only) && PlayImport.Read(line) is { } row) yield return (name, row);
    }

    internal PlayGuest[] List(TimeZoneInfo zone)
    {
        lock (store.ImportGate)
        {
            if (store.ImportVersion() is not { } version) return [];
            if (_known is { } known && known.Version == version) return known.People;
            var years = new SortedDictionary<string, HashSet<int>>(StringComparer.Ordinal);
            foreach (var (name, row) in Lines())
            {
                if (!years.TryGetValue(name, out var seen)) years[name] = seen = [];
                seen.Add(PlayYears.Local(row.Start, zone).Year);
            }
            PlayGuest[] people = [.. years.Select(p => new PlayGuest(Id(p.Key), p.Key, [.. p.Value.Order()]))];
            _known = (version, people);
            return people;
        }
    }

    internal PlayRow[] Read(Guid person)
    {
        lock (store.ImportGate)
        {
            if (store.ImportVersion() == null) return [];
            var rows = Lines(person).Select(p => p.Row).DistinctBy(r => r.Id).ToArray();
            if (rows.Length == 0) return [];
            var matcher = new PlayMatcher(library());
            return [.. rows.Select(matcher.Match)];
        }
    }
}
