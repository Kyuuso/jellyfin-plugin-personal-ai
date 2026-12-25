using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// How an entry is in the list of the user, with the same words for both services. "Count" is zero while it has no end.
internal sealed record ListEntry(string Title, bool Film, int Count, int Progress, string State, int Repeats);

// What happens with an entry that is being watched again. "Ask" waits for the user, "Yes" is still to be started there and
// "Going" is in progress. With "Idle", what was watched until "Since" does not count any more. "Seen" is the last thing
// watched again that was looked at.
internal sealed record SecondView(string Title, string State, DateTimeOffset Since, DateTimeOffset Seen);

internal sealed partial class ProviderApi
{
    // Null when the service answers about another one.
    internal async Task<ListEntry?> Entry(int provider, ProviderToken token, int id, CancellationToken ct)
    {
        if (provider == 4)
        {
            var anime = await MalCall($"anime/{id}?fields=my_list_status%7Bis_rewatching,num_times_rewatched%7D,num_episodes,media_type", token, null, ct);
            if (anime.GetProperty("id").GetInt32() != id) return null;
            var list = anime.TryGetProperty("my_list_status", out var status) ? status : default;
            var again = list.ValueKind == JsonValueKind.Object && list.TryGetProperty("is_rewatching", out var rewatching) && rewatching.ValueKind == JsonValueKind.True;
            return new(Text(anime, "title") ?? "", Text(anime, "media_type") == "movie", (int)Number(anime, "num_episodes"), (int)Number(list, "num_episodes_watched"),
                Text(list, "status") switch { "completed" when again => "Repeating", "completed" => "Completed", "on_hold" => "Paused", "dropped" => "Dropped", _ => "" },
                (int)Number(list, "num_times_rewatched"));
        }
        var media = (await Call(Ani, token, new {
            query = "query($id:Int!){Media(id:$id,type:ANIME){episodes format title{userPreferred} mediaListEntry{progress status repeat}}}", variables = new { id } }, ct)).GetProperty("Media");
        var entry = media.GetProperty("mediaListEntry");
        return new(media.TryGetProperty("title", out var title) ? Text(title, "userPreferred") ?? "" : "", Text(media, "format") == "MOVIE", (int)Number(media, "episodes"), (int)Number(entry, "progress"),
            Text(entry, "status") switch { "COMPLETED" => "Completed", "REPEATING" => "Repeating", "PAUSED" => "Paused", "DROPPED" => "Dropped", _ => "" }, (int)Number(entry, "repeat"));
    }

    // Without a state, the one that it has stays. Returns the progress that the service has now.
    private async Task<int> Save(int provider, ProviderToken token, int id, int progress, string? state, int? repeats, CancellationToken ct)
    {
        if (provider == 4)
        {
            var changes = new Dictionary<string, string> { ["num_watched_episodes"] = progress.ToString(CultureInfo.InvariantCulture) };
            if (state != null) changes["status"] = state == "Watching" ? "watching" : "completed";
            if (state == "Repeating" || repeats != null) changes["is_rewatching"] = state == "Repeating" ? "true" : "false";
            if (repeats is { } count) changes["num_times_rewatched"] = count.ToString(CultureInfo.InvariantCulture);
            return (await MalCall($"anime/{id}/my_list_status", token, changes, ct)).GetProperty("num_episodes_watched").GetInt32();
        }
        var variables = new Dictionary<string, object> { ["id"] = id, ["n"] = progress };
        var (types, values) = ("$id:Int!,$n:Int!", "mediaId:$id,progress:$n");
        if (state != null)
        {
            (types, values) = (types + ",$s:MediaListStatus!", values + ",status:$s");
            variables["s"] = state switch { "Completed" => "COMPLETED", "Repeating" => "REPEATING", _ => "CURRENT" };
        }
        if (repeats is { } times)
        {
            (types, values) = (types + ",$r:Int!", values + ",repeat:$r");
            variables["r"] = times;
        }
        var saved = await Call(Ani, token, new { query = $"mutation({types}){{SaveMediaListEntry({values}){{progress}}}}", variables }, ct);
        return saved.GetProperty("SaveMediaListEntry").GetProperty("progress").GetInt32();
    }

    private async Task<string> SendAnime(int provider, ProviderToken token, ProgressPoint point, AnimeTarget? to, bool reconcile, CancellationToken ct)
    {
        if (!point.Played || to == null) return "Skipped";
        ListEntry? entry;
        try { entry = await Entry(provider, token, to.Id, ct); }
        catch (Exception ex) when (!reconcile && !ct.IsCancellationRequested &&
            ex is HttpRequestException { StatusCode: not (HttpStatusCode.Unauthorized or HttpStatusCode.NotFound) }
                or TaskCanceledException or InvalidDataException or JsonException)
        {
            // Only a read was attempted. Retrying cannot duplicate a mutation.
            return "Retry";
        }
        // The identifier that a series has in the library may be the one of a film.
        if (entry == null || (to.Own && entry.Film)) return "Skipped";
        // A file can hold several episodes. All of them have been watched.
        if (entry.Progress >= to.Last) return "Confirmed";
        if (reconcile) return "Missing";
        if ((entry.Count > 0 && to.Last > entry.Count) || entry.State is "Paused" or "Dropped" or "Completed") return "Skipped";
        // The episode before it is missing there. It is sent when that one has gone. See ProviderFlow.Queue.
        if (entry.Progress + 1 < to.Episode) return "Gap";
        // Move a planned series to the ones being watched, and complete it at the end. A second viewing keeps its status.
        var state = entry.State == "Repeating" ? null : to.Last == entry.Count ? "Completed" : "Watching";
        return await Save(provider, token, to.Id, to.Last, state, null, ct) == to.Last ? "Confirmed" : "Uncertain";
    }

    // How far these episodes go without leaving any out after this one.
    private static int Reach(IEnumerable<AnimeTarget> watched, int from)
    {
        foreach (var one in watched.OrderBy(w => w.Episode))
            if (one.Episode <= from + 1 && one.Last > from) from = one.Last;
        return from;
    }

    // Something of an entry has been watched again. Only the user can say whether a completed one starts again, there or here.
    // What is written depends on what was just read, so repeating it after a lost answer changes nothing.
    internal async Task<SecondView> Repeat(int provider, ProviderToken token, int id, SecondView? known, (AnimeTarget To, DateTimeOffset At)[] watched, CancellationToken ct)
    {
        var (since, seen) = (known?.Since ?? default, watched.Max(w => w.At));
        ListEntry? entry;
        try { entry = await Entry(provider, token, id, ct); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { entry = null; }
        if (entry == null) return new("", "Idle", seen, seen);
        var fresh = watched.Where(w => w.At > since).Select(w => w.To).ToArray();
        var going = entry.State == "Repeating";
        // The user has ended it there, or it was never completed.
        if (!going && (entry.State != "Completed" || known?.State == "Going")) return new(entry.Title, "Idle", seen, seen);
        var from = going ? entry.Progress : 0;
        var to = Reach(fresh, from);
        if (to == from || (entry.Count > 0 && to > entry.Count)) return new(entry.Title, going ? "Going" : "Idle", since, seen);
        if (!going && known?.State != "Yes") return new(entry.Title, "Ask", since, seen);
        var done = to == entry.Count;
        await Save(provider, token, id, to, done ? "Completed" : "Repeating", done ? entry.Repeats + 1 : null, ct);
        return new(entry.Title, done ? "Idle" : "Going", done ? seen : since, seen);
    }
}
