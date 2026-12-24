using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed record ProviderOptions(string? TraktId = null, string? TraktSecret = null, string? AniListId = null,
    string? MalId = null, string? MalSecret = null, string? MalRedirectUri = null)
{
    internal bool Enabled(int provider) => provider switch
    {
        1 => !string.IsNullOrWhiteSpace(TraktId) && !string.IsNullOrWhiteSpace(TraktSecret),
        2 => int.TryParse(AniListId, out var id) && id > 0,
        4 => MalAuth.Valid(this),
        _ => false
    };
}

// "Issued" is missing in a token saved before it existed.
internal sealed record ProviderToken(string Access, string? Refresh, DateTimeOffset Expires, DateTimeOffset? Issued = null);
internal sealed record DeviceTicket(string Code, string UserCode, string Url, DateTimeOffset Expires, int Interval);
internal sealed record ProviderRow(string Kind, Dictionary<string,string> Ids, double? Score, int Episodes = 0);
internal sealed class ProviderVault(byte[] key)
{
    internal string Lock(Guid owner, int provider, ProviderToken token)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(token);
        var buffer = new byte[28 + clear.Length];
        RandomNumberGenerator.Fill(buffer.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        try
        {
            aes.Encrypt(buffer.AsSpan(0, 12), clear, buffer.AsSpan(28), buffer.AsSpan(12, 16),
                Encoding.UTF8.GetBytes($"oauth/{owner:N}/{provider}"));
            return Convert.ToBase64String(buffer);
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    internal ProviderToken Unlock(Guid owner, int provider, string value)
    {
        var buffer = Convert.FromBase64String(value);
        if (buffer.Length <= 28) throw new CryptographicException();
        var clear = new byte[buffer.Length - 28];
        using var aes = new AesGcm(key, 16);
        try
        {
            aes.Decrypt(buffer.AsSpan(0, 12), buffer.AsSpan(28), buffer.AsSpan(12, 16), clear,
                Encoding.UTF8.GetBytes($"oauth/{owner:N}/{provider}"));
            return JsonSerializer.Deserialize<ProviderToken>(clear) ?? throw new CryptographicException();
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}

internal sealed partial class ProviderApi(HttpClient http, ProviderOptions options)
{
    private const string Auth = "https://auth.trakt.tv/oauth/";
    private const string Trakt = "https://api.trakt.tv/";
    private const string Ani = "https://graphql.anilist.co/";

    private async Task<JsonElement> Call(string url, ProviderToken? token, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.UserAgent.ParseAdd("JellyfinPersonalSync/1.0");
        request.Headers.Accept.ParseAdd("application/json");
        if (url != Ani)
        {
            request.Headers.Add("trakt-api-key", options.TraktId);
            request.Headers.Add("trakt-api-version", "2");
        }
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Access);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        // AniList answers 400, not 401, to an expired or revoked token.
        if (url == Ani && response.StatusCode == HttpStatusCode.BadRequest &&
            (await response.Content.ReadAsStringAsync(ct)).Contains("Invalid token", StringComparison.Ordinal))
            throw new HttpRequestException(null, null, HttpStatusCode.Unauthorized);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode == HttpStatusCode.NoContent || response.Content.Headers.ContentLength == 0) return default;
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        if (url != Ani) return result;
        if (result.TryGetProperty("errors", out _)) throw new InvalidDataException("AniList");
        return result.GetProperty("data");
    }

    internal async Task<DeviceTicket> Start(CancellationToken ct)
    {
        var data = await Call(Auth + "device/code", null, new { client_id = options.TraktId }, ct);
        var link = new Uri(data.GetProperty("verification_url").GetString()!);
        if (link.Scheme != "https" || link.Host is not ("auth.trakt.tv" or "trakt.tv" or "www.trakt.tv") || link.UserInfo != "")
            throw new InvalidDataException();
        return new(data.GetProperty("device_code").GetString()!, data.GetProperty("user_code").GetString()!, link.AbsoluteUri,
            DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(data.GetProperty("expires_in").GetInt32(), 1, 1800)),
            Math.Clamp(data.GetProperty("interval").GetInt32(), 5, 120));
    }

    internal static ProviderToken ReadToken(JsonElement data)
    {
        var now = DateTimeOffset.UtcNow;
        var token = new ProviderToken(data.GetProperty("access_token").GetString()!, data.GetProperty("refresh_token").GetString(),
            now.AddSeconds(data.GetProperty("expires_in").GetInt32()), now);
        if (string.IsNullOrWhiteSpace(token.Access) || string.IsNullOrWhiteSpace(token.Refresh)) throw new InvalidDataException();
        return token;
    }

    internal async Task<ProviderToken?> Poll(DeviceTicket ticket, CancellationToken ct)
    {
        try
        {
            return ReadToken(await Call(Auth + "device/token", null, new { code = ticket.Code,
                client_id = options.TraktId, client_secret = options.TraktSecret }, ct));
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.BadRequest) { return null; }
    }

    internal async Task<ProviderToken> Refresh(ProviderToken token, CancellationToken ct) =>
        ReadToken(await Call(Auth + "token", null, new { refresh_token = token.Refresh, grant_type = "refresh_token",
            client_id = options.TraktId, client_secret = options.TraktSecret, redirect_uri = "urn:ietf:wg:oauth:2.0:oob" }, ct));

    internal async Task Revoke(ProviderToken token, CancellationToken ct) =>
        await Call(Auth + "revoke", null, new { token = token.Access, client_id = options.TraktId, client_secret = options.TraktSecret }, ct);

    internal async Task<(string Id, string Name)> Identify(int provider, ProviderToken token, CancellationToken ct)
    {
        if (provider == 2)
        {
            var viewer = (await Call(Ani, token, new { query = "query { Viewer { id name } }" }, ct)).GetProperty("Viewer");
            return (viewer.GetProperty("id").ToString(), viewer.GetProperty("name").GetString()!);
        }
        if (provider == 4)
        {
            var profile = await MalCall("users/@me?fields=id,name", token, null, ct);
            return (profile.GetProperty("id").ToString(), profile.GetProperty("name").GetString()!);
        }
        var user = (await Call(Trakt + "users/settings", token, null, ct)).GetProperty("user");
        var ids = user.GetProperty("ids");
        return ((ids.TryGetProperty("uuid", out var uuid) ? uuid : ids.GetProperty("slug")).ToString(),
            user.GetProperty("username").GetString()!);
    }

    private static Dictionary<string, string> Ids(JsonElement item)
    {
        var ids = item.GetProperty("ids").EnumerateObject().Where(p => p.Name is "imdb" or "tmdb" or "tvdb")
            .ToDictionary(p => p.Name, p => p.Value.ToString());
        return Recommendations.ExternalIds(ids) ?? [];
    }

    // A list can have entries with empty fields. They must not stop the rest of the page.
    private static double Number(JsonElement parent, string name) => parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : 0;
    private static string? Text(JsonElement parent, string name) => parent.ValueKind == JsonValueKind.Object
        && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal async Task<ProviderRow[]> Read(int provider, ProviderToken token, string user, string kind, int page, CancellationToken ct)
    {
        if (page is < 1 or > 10000 || kind is not ("Watched" or "Ratings")) throw new InvalidDataException();
        if (provider == 4) return await MalRead(token, kind, page, ct);
        var result = new List<ProviderRow>();
        if (provider == 2)
        {
            var data = await Call(Ani, token, new {
                query = "query($user:Int!, $page:Int!){Page(page:$page,perPage:50){mediaList(userId:$user,type:ANIME,sort:UPDATED_TIME_DESC){mediaId status progress score(format:POINT_10_DECIMAL) media{format}}}}",
                variables = new { user = int.Parse(user, CultureInfo.InvariantCulture), page } }, ct);
            foreach (var entry in data.GetProperty("Page").GetProperty("mediaList").EnumerateArray())
            {
                var movie = Text(entry.GetProperty("media"), "format") == "MOVIE";
                var progress = (int)Number(entry, "progress");
                var score = Number(entry, "score");
                if (kind == "Ratings" ? score <= 0 : progress <= 0) continue;
                result.Add(new(movie ? "Movie" : "Series", new() { ["AniList"] = entry.GetProperty("mediaId").ToString() },
                    kind == "Ratings" ? score : null, movie ? 0 : progress));
            }
        }
        else
        {
            var path = kind == "Ratings" ? "ratings" : "history";
            var entries = await Call(Trakt + $"sync/{path}?page={page}&limit=100", token, null, ct);
            foreach (var entry in entries.EnumerateArray())
            {
                var type = entry.GetProperty("type").ToString();
                if (type is not ("movie" or "episode" or "show") || (kind == "Watched" && type == "show")) continue;
                var ids = Ids(entry.GetProperty(type));
                if (ids.Count == 0) continue;
                result.Add(new(type == "movie" ? "Movie" : type == "episode" ? "Episode" : "Series", ids,
                    kind == "Ratings" ? entry.GetProperty("rating").GetDouble() : null));
            }
        }
        return result.ToArray();
    }

    internal async Task<string> Send(int provider, ProviderToken token, ProgressPoint point, bool reconcile, CancellationToken ct)
    {
        if (provider == 4) return await MalSend(token, point, reconcile, ct);
        if (provider == 2) return await AniList(token, point, reconcile, ct);
        var media = point.Media;
        var type = media.Kind == "Movie" ? "movie" : "episode";
        var ids = new Dictionary<string,object>();
        foreach (var (key, value) in media.Ids)
        {
            if (key == "Imdb") ids["imdb"] = value;
            if (key is "Tmdb" or "Tvdb" && int.TryParse(value, out var number)) ids[key.ToLowerInvariant()] = number;
        }
        if (ids.Count == 0) return "Skipped";
        var percent = Math.Round(100d * point.Position / media.Duration, 2);
        if (reconcile)
        {
            var start = Uri.EscapeDataString(point.At.UtcDateTime.AddSeconds(-2).ToString("O"));
            var path = point.Played ? "history?limit=100&start_at=" + start : "playback/" + type + "s?limit=100";
            var history = await Call(Trakt + "sync/" + path, token, null, ct);
            var doubtful = false;
            foreach (var row in history.EnumerateArray())
            {
                if (!row.TryGetProperty(type, out var item)) continue;
                var found = Ids(item);
                if (point.Played)
                {
                    if ((row.GetProperty("watched_at").GetDateTimeOffset() - point.At).Duration().TotalSeconds >= 2) continue;
                    // Trakt accepts a title by any of its IDs. The others may differ from the ones stored here.
                    var shared = found.Where(k => media.Ids.ContainsKey(k.Key)).ToArray();
                    if (shared.Any(k => media.Ids[k.Key] == k.Value)) return "Confirmed";
                    doubtful |= shared.Length == 0;
                }
                else if (media.SameTitle(media with { Ids = found, Series = null }) &&
                    Math.Abs(row.GetProperty("progress").GetDouble() - percent) < 0.1) return "Confirmed";
            }
            // Only a complete history page proves an absence. A pause disappears once the title is finished.
            return point.Played && !doubtful && history.GetArrayLength() < 100 ? "Missing" : "Uncertain";
        }
        if (!point.Played)
        {
            var response = await Call(Trakt + "scrobble/pause", token,
                new Dictionary<string,object> { [type] = new { ids }, ["progress"] = percent }, ct);
            return response.GetProperty("action").ToString() == "pause" ? "Confirmed" : "Uncertain";
        }
        var group = type + "s";
        var added = await Call(Trakt + "sync/history", token, new Dictionary<string,object>
            { [group] = new[] { new { watched_at = point.At.UtcDateTime, ids } } }, ct);
        return added.GetProperty("added").GetProperty(group).GetInt32() == 1 ? "Confirmed" : "Skipped";
    }

    private async Task<string> AniList(ProviderToken token, ProgressPoint point, bool reconcile, CancellationToken ct)
    {
        var m = point.Media;
        if (!point.Played || m.Kind != "Episode" || m.Season != 1 || m.Episode is not > 0 ||
            !int.TryParse(m.Series?.GetValueOrDefault("AniList"), out var id)) return "Skipped";
        // A file can hold several episodes. All of them have been watched.
        var last = m.Last ?? m.Episode;
        JsonElement state;
        try
        {
            state = await Call(Ani, token, new {
                query = "query($id:Int!){Media(id:$id,type:ANIME){episodes mediaListEntry{progress status}}}", variables = new { id } }, ct);
        }
        catch (Exception ex) when (!reconcile && !ct.IsCancellationRequested &&
            ex is HttpRequestException { StatusCode: not (HttpStatusCode.Unauthorized or HttpStatusCode.NotFound) }
                or TaskCanceledException or InvalidDataException or JsonException)
        {
            // Only a read was attempted. Retrying cannot duplicate a mutation.
            return "Retry";
        }
        var media = state.GetProperty("Media");
        var entry = media.GetProperty("mediaListEntry");
        var progress = (int)Number(entry, "progress");
        if (progress >= last) return "Confirmed";
        if (reconcile) return "Missing";
        var count = media.GetProperty("episodes");
        if ((count.ValueKind == JsonValueKind.Number && last > count.GetInt32()) ||
            (entry.ValueKind != JsonValueKind.Null && entry.GetProperty("status").ToString() is "DROPPED" or "PAUSED" or "COMPLETED"))
            return "Skipped";
        // The episode before it is missing there. It is sent when that one has gone. See ProviderFlow.Queue.
        if (progress + 1 < m.Episode) return "Gap";
        // Move a planned series to the ones being watched, and complete it at the end. A second viewing keeps its status.
        var s = count.ValueKind == JsonValueKind.Number && last == count.GetInt32() ? "COMPLETED" : "CURRENT";
        var again = entry.ValueKind != JsonValueKind.Null && entry.GetProperty("status").ToString() == "REPEATING";
        var mutation = await Call(Ani, token, again ? new {
            query = "mutation($id:Int!,$n:Int!){SaveMediaListEntry(mediaId:$id,progress:$n){progress}}",
            variables = new { id, n = last } } : new {
            query = "mutation($id:Int!,$n:Int!,$s:MediaListStatus!){SaveMediaListEntry(mediaId:$id,progress:$n,status:$s){progress}}",
            variables = new { id, n = last, s } }, ct);
        return mutation.GetProperty("SaveMediaListEntry").GetProperty("progress").GetInt32() == last ? "Confirmed" : "Uncertain";
    }
}
