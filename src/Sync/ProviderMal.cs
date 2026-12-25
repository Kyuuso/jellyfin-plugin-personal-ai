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

    private async Task<JsonElement> MalCall(string path, ProviderToken token, Dictionary<string, string>? changes, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(changes == null ? HttpMethod.Get : HttpMethod.Patch,
            "https://api.myanimelist.net/v2/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Access);
        if (changes != null) request.Content = new FormUrlEncodedContent(changes);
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
            var movie = Text(node, "media_type") == "movie";
            int progress = (int)Number(list, "num_episodes_watched"), score = (int)Number(list, "score");
            if (kind == "Ratings" ? score is <= 0 or > 10 : progress <= 0) continue;
            result.Add(new(movie ? "Movie" : "Series", new() { ["Mal"] = node.GetProperty("id").ToString() },
                kind == "Ratings" ? score : null, movie ? 0 : progress));
        }
        return result.ToArray();
    }
}
