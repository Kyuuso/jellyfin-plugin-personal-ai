using System.Net.Http.Json;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed record CompatServer(string Name, string Url)
{
    internal bool Valid() => SyncPeer.ValidName(Name) && Uri.TryCreate(Url, UriKind.Absolute, out var u)
        && u.Scheme == "https" && u.UserInfo == "" && u.Fragment == "" && u.Query == "";
    internal static bool Valid(SyncConfig config)
    {
        var servers = config.Jellyfin ?? [];
        return servers.Length <= 16 && servers.All(s => s != null && s.Valid() && s.Name != config.Name &&
            !(config.Peers ?? []).Any(p => p.Name == s.Name))
            && servers.DistinctBy(s => s.Name).Count() == servers.Length
            && servers.DistinctBy(s => s.Url.TrimEnd('/')).Count() == servers.Length;
    }
}

internal sealed record CompatItem(Guid Id, MediaKey Media, long Position, bool Played, DateTimeOffset At)
{
    internal long Value => Played ? -1 : Position;
    internal bool Same(ProgressPoint p) => Played == p.Played && (Played || Position == p.Position);
}

internal sealed class CompatApi(HttpClient http, string url, Guid device, string? token = null)
{
    private async Task<JsonElement> Call(HttpMethod method, string path, CancellationToken ct, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url.TrimEnd('/') + "/" + path);
        var auth = $"MediaBrowser Client=\"Jellyfin Personal Sync\", Device=\"Personal Sync\", DeviceId=\"{device:N}\", Version=\"2.0\"";
        if (token != null)
        {
            if (token.Length is < 8 or > 1024 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
                throw new InvalidDataException();
            auth += $", Token=\"{token}\"";
        }
        request.Headers.Add("Authorization", auth);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0) return default;
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    internal async Task<(string Code, string Secret)> Start(CancellationToken ct)
    {
        var data = await Call(HttpMethod.Post, "QuickConnect/Initiate", ct);
        var code = data.GetProperty("Code").GetString();
        var secret = data.GetProperty("Secret").GetString();
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(code) || !code.All(char.IsAsciiDigit))
            throw new InvalidDataException();
        return (code, secret);
    }

    internal async Task<(string Token, Guid User, string Name)?> Poll(string secret, CancellationToken ct)
    {
        var data = await Call(HttpMethod.Get, "QuickConnect/Connect?secret=" + Uri.EscapeDataString(secret), ct);
        if (!data.GetProperty("Authenticated").GetBoolean()) return null;
        // The server opens the session at once. Closing the page now must not lose its token.
        var auth = await Call(HttpMethod.Post, "Users/AuthenticateWithQuickConnect", CancellationToken.None, new { Secret = secret });
        var user = auth.GetProperty("User");
        return (auth.GetProperty("AccessToken").GetString()!, Guid.Parse(user.GetProperty("Id").GetString()!), user.GetProperty("Name").GetString()!);
    }

    internal async Task Logout(CancellationToken ct) => await Call(HttpMethod.Post, "Sessions/Logout", ct);
    private static Dictionary<string,string> Ids(JsonElement row) => row.TryGetProperty("ProviderIds", out var ids)
        ? Recommendations.ExternalIds(ids.Deserialize<Dictionary<string,string>>()) ?? [] : [];

    // The same as LibraryFeed.Order, for the pages of another server.
    private const string Order = "&sortBy=SortName,SeriesSortName,DateCreated";

    // Stock Jellyfin has no peer lookup operation. Limit this opt-in scan to metadata
    // accessible to the verified user, and only request streams for matching titles.
    internal async Task<AvailableSite> Lookup(Guid user, string server, AvailabilityQuery query, CancellationToken ct)
    {
        var me = await Call(HttpMethod.Get, "Users/Me", ct);
        if (Guid.Parse(me.GetProperty("Id").GetString()!) != user) throw new InvalidDataException();
        async Task<List<JsonElement>> Items(string type, string extra, bool streams)
        {
            var rows = new List<JsonElement>();
            while (true)
            {
                var page = await Call(HttpMethod.Get, "Items?recursive=true&enableUserData=false&enableImages=false" +
                    "&excludeLocationTypes=Virtual&collapseBoxSetItems=false&fields=ProviderIds" + (streams ? ",MediaSources" : "") +
                    $"&includeItemTypes={type}{Order}&startIndex={rows.Count}&limit=250" + extra, ct);
                var total = page.GetProperty("TotalRecordCount").GetInt32();
                var batch = page.GetProperty("Items").EnumerateArray().ToArray();
                if (total > 10000 || rows.Count + batch.Length > total || (batch.Length == 0 && rows.Count < total))
                    throw new InvalidDataException();
                rows.AddRange(batch);
                if (rows.Count == total) return rows;
            }
        }
        var titles = (await Items(query.Type, "", false)).Where(r => r.GetProperty("Type").GetString() == query.Type).ToArray();
        var matches = titles.Where(r => query.Matches(Ids(r))).Select(r => Guid.Parse(r.GetProperty("Id").GetString()!)).Distinct().ToArray();
        if (matches.Length > 10) return new(server, "Unknown");
        var videos = new List<AvailableVideo>();
        static int? Number(JsonElement item, string key) =>
            item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : null;
        foreach (var id in matches)
        {
            var movie = query.Type == "Movie";
            var rows = await Items(movie ? "Movie" : "Episode", (movie ? "&ids=" : "&parentId=") + id.ToString("N"), true);
            foreach (var row in rows)
            {
                if (row.GetProperty("Type").GetString() != (movie ? "Movie" : "Episode") ||
                    Guid.Parse(row.GetProperty(movie ? "Id" : "SeriesId").GetString()!) != id) continue;
                var season = Number(row, "ParentIndexNumber");
                if (movie ? !query.Matches(Ids(row)) : season != null && !query.Includes(season)) continue;
                // Each source is one version of the title.
                var sources = row.TryGetProperty("MediaSources", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0
                    ? list.EnumerateArray().ToArray() : [row];
                foreach (var source in sources)
                {
                    string? quality = null;
                    if (source.TryGetProperty("MediaStreams", out var streams) && streams.ValueKind == JsonValueKind.Array)
                        foreach (var stream in streams.EnumerateArray())
                        {
                            if (stream.GetProperty("Type").GetString() != "Video") continue;
                            quality = AvailableSite.Quality(Number(stream,"Width"), Number(stream,"Height"),
                                stream.TryGetProperty("VideoRange",out var range) && range.GetString() == "HDR");
                            break;
                        }
                    videos.Add(new(quality, season, Number(row,"IndexNumber"), Number(row,"IndexNumberEnd"), source.TryGetProperty("RunTimeTicks",
                        out var duration) && duration.ValueKind == JsonValueKind.Number && duration.GetInt64() > 0));
                }
            }
        }
        return AvailableSite.Describe(server, query.Type, videos, titles.Any(r => query.Doubtful(Ids(r))));
    }

    private async Task<List<JsonElement>> Pages(string types, CancellationToken ct)
    {
        var rows = new List<JsonElement>();
        while (true)
        {
            var page = await Call(HttpMethod.Get, "Items?recursive=true&enableUserData=true&enableImages=false&excludeLocationTypes=Virtual&collapseBoxSetItems=false&fields=ProviderIds,Path,OriginalTitle" +
                $"&includeItemTypes={types}{Order}&startIndex={rows.Count}&limit=250", ct);
            var total = page.GetProperty("TotalRecordCount").GetInt32();
            var items = page.GetProperty("Items");
            if (total > 100000 || rows.Count + items.GetArrayLength() > total ||
                (items.GetArrayLength() == 0 && rows.Count < total)) throw new InvalidDataException();
            rows.AddRange(items.EnumerateArray());
            if (rows.Count == total) return rows;
        }
    }

    internal async Task<CompatItem[]> Catalog(Guid user, CancellationToken ct)
    {
        var me = await Call(HttpMethod.Get, "Users/Me", ct);
        if (Guid.Parse(me.GetProperty("Id").GetString()!) != user) throw new InvalidDataException();
        var rows = await Pages("Movie,Episode", ct);
        var shows = rows.Any(r => r.TryGetProperty("SeriesId", out _))
            ? (await Pages("Series", ct)).ToDictionary(r => Guid.Parse(r.GetProperty("Id").GetString()!)) : [];
        var result = new List<CompatItem>();
        static string? Text(JsonElement? item, string field) =>
            item is { } data && data.TryGetProperty(field, out var value) ? value.ToString() : null;
        foreach (var row in rows)
        {
            if (!row.TryGetProperty("RunTimeTicks", out var ticks) || !ticks.TryGetInt64(out var duration) || duration <= 0 ||
                !row.TryGetProperty("UserData", out var state)) continue;
            var kind = row.GetProperty("Type").GetString();
            if (kind is not ("Movie" or "Episode")) continue;
            JsonElement? series = row.TryGetProperty("SeriesId", out var parent) &&
                shows.TryGetValue(Guid.Parse(parent.GetString()!), out var show) ? show : null;
            var edition = MediaKey.EditionOf(Text(row, "Path"), Text(row, "Name"), Text(row, "OriginalTitle"),
                Text(series, "Name"), Text(series, "OriginalTitle"));
            var key = new MediaKey(kind, Ids(row), series is { } known && Ids(known) is { Count: > 0 } ids ? ids : null,
                row.TryGetProperty("ParentIndexNumber", out var season) ? season.GetInt32() : null,
                row.TryGetProperty("IndexNumber", out var episode) ? episode.GetInt32() : null, duration, edition);
            if (row.TryGetProperty("IndexNumberEnd", out var end)) key = key with { Last = MediaKey.LastOf(key.Episode, end.GetInt32()) };
            if (!key.Keys().Any()) continue;
            var item = Parse(Guid.Parse(row.GetProperty("Id").GetString()!), key, state);
            if (item.Played || (item.Position >= 0 && item.Position < duration)) result.Add(item);
        }
        if (result.DistinctBy(i => i.Id).Count() != result.Count) throw new InvalidDataException();
        return result.ToArray();
    }

    private static CompatItem Parse(Guid id, MediaKey key, JsonElement state) =>
        new(id, key, state.GetProperty("PlaybackPositionTicks").GetInt64(), state.GetProperty("Played").GetBoolean(),
            state.TryGetProperty("LastPlayedDate", out var date) && date.TryGetDateTimeOffset(out var value)
                ? value : DateTimeOffset.UnixEpoch);

    internal async Task<bool> Write(CompatItem item, ProgressPoint point, CancellationToken ct)
    {
        var path = $"UserItems/{item.Id:N}/UserData";
        var before = Parse(item.Id, item.Media, await Call(HttpMethod.Get, path, ct));
        if (before.Same(point)) return true;
        if (before.Played || before.Value != item.Value || before.At != item.At) return false;
        await Call(HttpMethod.Post, path, ct, new { ItemId = item.Id, point.Played, PlaybackPositionTicks = point.Position,
            LastPlayedDate = point.PlayedAt == DateTimeOffset.UnixEpoch ? (DateTime?)null : point.PlayedAt.UtcDateTime });
        return Parse(item.Id, item.Media, await Call(HttpMethod.Get, path, ct)).Same(point);
    }
}
