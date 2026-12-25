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

    // Most lines can be of users with an account, and looking for the word is much faster than reading them.
    private IEnumerable<(string Name, PlayRow Row)> Lines(Guid? only = null)
    {
        var asked = new Dictionary<string, bool>();
        foreach (var line in store.ImportLines())
        {
            if (!line.Contains("\"Person\"", StringComparison.Ordinal) || PlayStore.Person(line) is not { } name) continue;
            if (!asked.TryGetValue(name, out var wanted)) asked[name] = wanted = only == null || Id(name) == only;
            if (wanted && PlayImport.Read(line) is { } row) yield return (name, row);
        }
    }

    internal PlayGuest[] List(TimeZoneInfo zone)
    {
        lock (store.ImportGate)
        {
            if (store.ImportVersion() is not { } version) return [];
            if (_known is { } known && known.Version == version) return known.People;
            var rows = Lines().Select(l => (l.Name, l.Row.Id, l.Row.Group, l.Row.Type, l.Row.Seconds, PlayYears.Local(l.Row.Start, zone).Year)).ToArray();
            var enough = PlayImport.Enough(rows.Select(r => (r.Name, r.Id, r.Group, r.Type, r.Seconds)));
            PlayGuest[] people = [.. rows.Where(r => enough.Contains((r.Name, r.Group))).GroupBy(r => r.Name).OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new PlayGuest(Id(p.Key), p.Key, [.. p.Select(r => r.Year).Distinct().Order()]))];
            _known = (version, people);
            return people;
        }
    }

    internal PlayRow[] Read(Guid person)
    {
        lock (store.ImportGate)
        {
            if (store.ImportVersion() == null) return [];
            var all = Lines(person).ToArray();
            var enough = PlayImport.Enough(all.Select(l => (l.Name, l.Row.Id, l.Row.Group, l.Row.Type, l.Row.Seconds)));
            var rows = all.Where(l => enough.Contains((l.Name, l.Row.Group))).Select(l => l.Row).DistinctBy(r => r.Id).ToArray();
            if (rows.Length == 0) return [];
            var matcher = new PlayMatcher(library());
            return [.. rows.Select(matcher.Match)];
        }
    }
}
