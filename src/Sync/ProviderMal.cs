using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed class MalAuth
{
    private sealed record Ticket(string State, string Verifier, DateTimeOffset Expires);
    private readonly ConcurrentDictionary<Guid, Ticket> _pending = new();

    internal static bool Valid(ProviderOptions options) =>
        !string.IsNullOrWhiteSpace(options.MalId) && Uri.TryCreate(options.MalRedirectUri, UriKind.Absolute, out var u)
        && (u.Scheme == "https" || (u.Scheme == "http" && u.IsLoopback)) &&
        u.UserInfo == "" && u.Fragment == "" && u.Query == "";

    internal object Start(Guid owner, ProviderOptions options)
    {
        foreach (var pair in _pending)
            if (pair.Value.Expires <= DateTimeOffset.UtcNow) _pending.TryRemove(pair);
        // A second tab gets the address of the first one, which would stop working with another.
        if (!_pending.TryGetValue(owner, out var ticket) || ticket.Expires <= DateTimeOffset.UtcNow.AddMinutes(1))
            _pending[owner] = ticket = new Ticket(SyncStore.Secret(), SyncStore.Secret() + SyncStore.Secret(), DateTimeOffset.UtcNow.AddMinutes(10));
        // MyAnimeList accepts only the plain challenge method. The verifier never travels via another Jellyfin.
        var url = QueryHelpers.AddQueryString("https://myanimelist.net/v1/oauth2/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = options.MalId, ["redirect_uri"] = options.MalRedirectUri,
            ["state"] = ticket.State, ["code_challenge"] = ticket.Verifier, ["code_challenge_method"] = "plain"
        });
        return new { Url = url, ticket.Expires };
    }

    internal (string Code, string Verifier) Complete(Guid owner, ProviderOptions options, string callback)
    {
        if (!_pending.TryGetValue(owner, out var ticket) || ticket.Expires <= DateTimeOffset.UtcNow ||
            !Uri.TryCreate(callback, UriKind.Absolute, out var u) || u.Fragment != "" || u.UserInfo != "" ||
            u.GetLeftPart(UriPartial.Path) != new Uri(options.MalRedirectUri!).GetLeftPart(UriPartial.Path))
            throw new InvalidOperationException();
        var query = QueryHelpers.ParseQuery(u.Query);
        if (!query.TryGetValue("state", out var state) || state.Count != 1 || !SyncStore.Equal(ticket.State, state[0]) ||
            !query.TryGetValue("code", out var code) || code.Count != 1 || string.IsNullOrWhiteSpace(code[0]) ||
            query.ContainsKey("error") || !_pending.TryRemove(new(owner, ticket))) throw new InvalidOperationException();
        return (code[0]!, ticket.Verifier);
    }
}

internal sealed partial class ProviderApi
{
    internal async Task<ProviderToken> MalToken(string? code, string? verifier, string? refresh, CancellationToken ct)
    {
        var fields = new Dictionary<string, string> { ["client_id"] = options.MalId! };
        if (!string.IsNullOrWhiteSpace(options.MalSecret)) fields["client_secret"] = options.MalSecret;
        if (refresh != null)
        {
            fields["grant_type"] = "refresh_token";
            fields["refresh_token"] = refresh;
        }
        else
        {
            if (code == null || verifier == null) throw new InvalidOperationException();
            fields["grant_type"] = "authorization_code";
            fields["code"] = code;
            fields["code_verifier"] = verifier;
            fields["redirect_uri"] = options.MalRedirectUri!;
        }
        using var form = new FormUrlEncodedContent(fields);
        using var response = await http.PostAsync("https://myanimelist.net/v1/oauth2/token", form, ct);
        response.EnsureSuccessStatusCode();
        return ReadToken(await response.Content.ReadFromJsonAsync<JsonElement>(ct));
    }

    private async Task<JsonElement> MalCall(string path, ProviderToken token, int? episode, CancellationToken ct, string? list = null)
    {
        using var request = new HttpRequestMessage(episode == null ? HttpMethod.Get : HttpMethod.Patch,
            "https://api.myanimelist.net/v2/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Access);
        if (episode.HasValue) request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            { ["num_watched_episodes"] = episode.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), ["status"] = list! });
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    private async Task<ProviderRow[]> MalRead(ProviderToken token, string kind, int page, CancellationToken ct)
    {
        var data = await MalCall($"users/@me/animelist?fields=list_status,media_type,num_episodes&nsfw=true&limit=50&offset={(page-1)*50}", token, null, ct);
        var result = new List<ProviderRow>();
        foreach (var row in data.GetProperty("data").EnumerateArray())
        {
            var node = row.GetProperty("node");
            var list = row.GetProperty("list_status");
            var movie = node.GetProperty("media_type").GetString() == "movie";
            int progress = list.GetProperty("num_episodes_watched").GetInt32(), score = list.GetProperty("score").GetInt32();
            if (kind == "Ratings" ? score is <= 0 or > 10 : progress <= 0) continue;
            result.Add(new(movie ? "Movie" : "Series", new() { ["Mal"] = node.GetProperty("id").ToString() },
                kind == "Ratings" ? score : null, movie ? 0 : progress));
        }
        return result.ToArray();
    }

    private async Task<string> MalSend(ProviderToken token, ProgressPoint point, bool reconcile, CancellationToken ct)
    {
        var m = point.Media;
        if (!point.Played || m.Kind != "Episode" || m.Season != 1 || m.Episode is not > 0 ||
            !int.TryParse(m.Series?.GetValueOrDefault("Mal"), out var id) || id <= 0) return "Skipped";
        var last = m.Last ?? m.Episode;
        JsonElement anime;
        try { anime = await MalCall($"anime/{id}?fields=my_list_status,num_episodes,media_type", token, null, ct); }
        catch (Exception ex) when (!reconcile && !ct.IsCancellationRequested &&
            ex is HttpRequestException { StatusCode: not (HttpStatusCode.Unauthorized or HttpStatusCode.NotFound) }
                or TaskCanceledException or InvalidDataException or JsonException)
        { return "Retry"; }
        if (anime.GetProperty("id").GetInt32() != id || anime.GetProperty("media_type").GetString() == "movie") return "Skipped";
        var has = anime.TryGetProperty("my_list_status", out var status) && status.ValueKind == JsonValueKind.Object;
        int progress = has ? status.GetProperty("num_episodes_watched").GetInt32() : 0;
        if (progress >= last) return "Confirmed";
        if (reconcile) return "Missing";
        var count = anime.GetProperty("num_episodes").GetInt32();
        if ((count > 0 && last > count) ||
            (has && status.GetProperty("status").GetString() is "on_hold" or "dropped" or "completed")) return "Skipped";
        // The episode before it is missing there. It is sent when that one has gone. See ProviderFlow.Queue.
        if (progress + 1 < m.Episode) return "Gap";
        var result = await MalCall($"anime/{id}/my_list_status", token, last, ct,
            count > 0 && last == count ? "completed" : "watching");
        return result.GetProperty("num_episodes_watched").GetInt32() == last ? "Confirmed" : "Uncertain";
    }
}
