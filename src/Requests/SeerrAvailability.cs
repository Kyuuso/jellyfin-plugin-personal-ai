using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.PersonalAI;

// Peer messages never contain a title, an arbitrary URL, an owner ID or an agent key.
internal sealed record AvailabilityQuery(string Type, Dictionary<string,string> Ids, int[] Seasons)
{
    internal int Mask => Type == "Movie" ? 3 : 12;
    internal static AvailabilityQuery From(SeerrInput input)
    {
        var parsed = input.Parse();
        if (parsed.Ids.Count == 0) throw new SeerrFault(400, "ProviderIdRequired");
        return new(input.Type, parsed.Ids, input.Seasons?.Order().ToArray() ?? []);
    }

    internal static AvailabilityQuery From(SeerrMatch media) => From(media.AsInput());

    internal bool Valid()
    {
        if (Ids is not { Count: >= 1 and <= 3 } || Seasons == null) return false;
        try
        {
            var parsed = From(new SeerrInput(Type, ProviderIds: Ids, Seasons: Seasons.Length == 0 ? null : Seasons));
            return parsed.Ids.Keys.All(Ids.ContainsKey);
        }
        catch (SeerrFault) { return false; }
    }

    internal bool Matches(Dictionary<string,string>? actual)
    {
        if (actual == null) return false;
        var found = false;
        foreach (var (provider, id) in Ids)
        {
            if (!actual.TryGetValue(provider, out var value)) continue;
            if (value != id) return false;
            found = true;
        }
        return found;
    }

    // An ID agrees and another one does not, for example because it is outdated. It may be the same title.
    internal bool Doubtful(Dictionary<string,string>? actual) =>
        actual != null && !Matches(actual) && Ids.Any(p => actual.TryGetValue(p.Key, out var value) && value == p.Value);

    internal bool Includes(int? season) => season is > 0 and <= 9999 && (Seasons.Length == 0 || Seasons.Contains(season.Value));
}

internal sealed record AvailableSeason(int Season, int[] Episodes);
internal sealed record AvailableSite(string Server, string Status, bool Local = false,
    string[]? Qualities = null, AvailableSeason[]? Seasons = null)
{
    [JsonIgnore] internal bool Found => Status is "Available" or "EpisodesAvailable";

    internal bool Valid(AvailabilityQuery query) => !Local && Sync.SyncPeer.ValidName(Server) &&
        (Qualities == null || (Qualities.Length <= 16 && Qualities.All(q => q != null && QualityLabels.Contains(q)))) &&
        (Status switch
        {
            "NotFound" or "Unknown" => Qualities == null && Seasons == null,
            "Available" => query.Type == "Movie" && Seasons == null,
            "EpisodesAvailable" => query.Type == "Series" && Seasons is { Length: > 0 and <= 500 } &&
                Seasons.All(s => s != null && query.Includes(s.Season) && s.Episodes is { Length: > 0 and <= 10000 }
                    && s.Episodes.All(n => n is > 0 and <= 99999)) && Seasons.Sum(s => s.Episodes.Length) <= 10000,
            _ => false
        });

    private static readonly string[] QualityLabels = ["4K", "1080p", "720p", "SD", "4K HDR", "1080p HDR", "720p HDR", "SD HDR"];
    internal static string? Quality(int? width, int? height, bool hdr)
    {
        if (width is not > 0 && height is not > 0) return null;
        var label = width >= 3800 || height >= 2160 ? "4K" : width >= 1900 || height >= 1080 ? "1080p"
            : width >= 1260 || height >= 720 ? "720p" : "SD";
        return hdr ? label + " HDR" : label;
    }

    internal static AvailableSite Describe(string server, string type, IEnumerable<AvailableVideo> videos, bool doubtful = false)
    {
        var copies = videos.Take(10001).ToArray();
        if (copies.Length == 0) return new(server, doubtful ? "Unknown" : "NotFound");
        if (copies.Length > 10000) return new(server, "Unknown");
        // A file Jellyfin could not probe or number says nothing about the others, but is not a missing title either.
        copies = copies.Where(c => c.Timed).ToArray();
        if (type != "Movie") copies = copies.Where(c => c.Season is > 0 and <= 9999 && c.Episode is > 0 and <= 99999 &&
            (c.End == null || (c.End >= c.Episode && c.End <= 99999 && c.End - c.Episode <= 100))).ToArray();
        if (copies.Length == 0) return new(server, "Unknown");
        var qualities = copies.Select(c => c.Quality).OfType<string>().Distinct().Order().ToArray();
        if (type == "Movie") return new(server, "Available", Qualities: qualities);
        var seasons = copies.GroupBy(c => c.Season!.Value).OrderBy(g => g.Key)
            .Select(g => new AvailableSeason(g.Key, g.SelectMany(c => Enumerable.Range(c.Episode!.Value,
                (c.End ?? c.Episode.Value) - c.Episode.Value + 1)).Distinct().Order().ToArray())).ToArray();
        return seasons.Length > 500 || seasons.Sum(s => s.Episodes.Length) > 10000 ? new(server, "Unknown") :
            new(server, "EpisodesAvailable", Qualities: qualities, Seasons: seasons);
    }
}
internal sealed record AvailableVideo(string? Quality, int? Season = null, int? Episode = null, int? End = null, bool Timed = true);

internal sealed record AvailabilityReport(AvailableSite[] Servers)
{
    public string Status => Servers.Any(s => s.Local && s.Found) ? "AvailableHere" :
        Servers.Any(s => s.Found) ? "AvailableElsewhere" : Servers.Any(s => s.Status == "Unknown") ? "AvailabilityUnknown" : "NotFound";

    internal string Stamp(Guid id) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new { id, Sites = Servers.OrderBy(s => s.Server).ThenBy(s => s.Local) })));
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AvailabilityApproval(string Review);
public sealed record HiddenRequests(Guid[] Ids, bool Hidden);
