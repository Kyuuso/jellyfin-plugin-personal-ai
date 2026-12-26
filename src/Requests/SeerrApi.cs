using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI;

internal sealed class SeerrApi : IDisposable
{
    private readonly HttpClient _client;
    internal string Endpoint => _client.BaseAddress!.AbsoluteUri;

    internal SeerrApi(Uri uri, string key, HttpMessageHandler? handler)
    {
        _client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = uri, Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
        _client.DefaultRequestHeaders.Add("X-Api-Key", key);
    }

    private sealed record Account(int Id, string? JellyfinUserId);
    private sealed record SearchPage(int TotalPages, Media[] Results);
    private sealed record External(string? ImdbId, int? TvdbId);
    private sealed record Season(int SeasonNumber, int Status, int? EpisodeCount);
    private sealed record Ticket(int Id, int Status, Season[]? Seasons, Account? RequestedBy, bool Is4k);
    private sealed record TicketPage(Ticket[] Results);
    private sealed record Info(int Status, Season[]? Seasons, Ticket[]? Requests);
    private sealed record Media(int Id, string? MediaType, string? Title, string? OriginalTitle, string? Name,
        string? OriginalName, string? ReleaseDate, string? FirstAirDate, External? ExternalIds, string? ImdbId,
        Season[]? Seasons, Info? MediaInfo)
    {
        internal bool Named(string type) => Id > 0 && (type == "Movie" ? Title : Name) is { Length: <= 500 } title && !string.IsNullOrWhiteSpace(title);

        internal SeerrMatch Describe(string type)
        {
            var date = type == "Movie" ? ReleaseDate : FirstAirDate;
            int? year = date?.Length >= 4 && int.TryParse(date.AsSpan(0, 4), out var y) ? y : null;
            if (!Named(type)) throw BadResponse();
            return new(type, Id, (type == "Movie" ? Title : Name)!, year, ExternalIds?.ImdbId ?? ImdbId, ExternalIds?.TvdbId,
                (Seasons ?? []).Where(s => s.SeasonNumber > 0 && s.EpisodeCount != 0).Select(s => s.SeasonNumber).ToArray());
        }

        internal bool Blocked(int[] seasons)
        {
            if (MediaInfo is not { } info) return false;
            // Seerr keeps a series as available (5) when a new season is announced, and accepts a request for it.
            if (info.Status is not (1 or 2 or 3 or 4 or 7) && (info.Status != 5 || seasons.Length == 0)) return true;
            if (seasons.Length == 0 && info.Status is 2 or 3 or 4) return true;
            if (info.Seasons?.Any(s => seasons.Contains(s.SeasonNumber) && s.Status is not (1 or 7)) == true) return true;
            var active = (info.Requests ?? []).Where(r => !r.Is4k && r.Status is not (3 or 5)).ToArray();
            if (active.Any(r => seasons.Length == 0 || r.Seasons is not { Length: > 0 }
                || r.Seasons.Any(s => seasons.Contains(s.SeasonNumber)))) return true;
            return info.Seasons is not { Length: > 0 } && (info.Status == 5 || (info.Status is 2 or 3 && active.Length == 0));
        }
    }

    private static SeerrFault BadResponse() => new(502, "SeerrError");

    private async Task<T> Call<T>(string path, int? user, CancellationToken token, object? body = null) where T : class
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (user.HasValue) request.Headers.Add("X-Api-User", user.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (body != null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await _client.SendAsync(request, token).ConfigureAwait(false);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK when body == null:
                case HttpStatusCode.Created when body != null:
                    return await response.Content.ReadFromJsonAsync<T>(token).ConfigureAwait(false) ?? throw BadResponse();
                case HttpStatusCode.NotFound when user == null: throw new SeerrFault(409, "NotLinked");
                case HttpStatusCode.NotFound when body == null: throw new SeerrFault(404, "NotFound");
                case HttpStatusCode.Forbidden: throw new SeerrFault(403, "SeerrDenied");
                case HttpStatusCode.TooManyRequests: throw new SeerrFault(429, "RateLimited");
                case HttpStatusCode.Conflict:
                case HttpStatusCode.Accepted: throw new SeerrFault(409, "Unavailable");
                case HttpStatusCode.BadRequest: throw new SeerrFault(400, "SeerrRejected");
                default: throw BadResponse();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or IOException or InvalidOperationException)
        {
            throw BadResponse();
        }
    }

    internal async Task<int> Identify(Guid owner, CancellationToken token)
    {
        static bool Matches(Account a, Guid owner) => a.Id > 0 &&
            Guid.TryParse(a.JellyfinUserId, out var guid) && guid == owner;
        // Only this lookup runs with the server key alone. Seerr otherwise defaults to its administrator.
        var linked = await Call<Account>($"user/jellyfin/{owner:N}", null, token);
        if (!Matches(linked, owner)) throw new SeerrFault(409, "IdentityMismatch");
        var me = await Call<Account>("auth/me", linked.Id, token);
        if (me.Id != linked.Id || !Matches(me, owner)) throw new SeerrFault(409, "IdentityMismatch");
        return linked.Id;
    }

    internal async Task<SeerrQuota> Quota(int user, CancellationToken token)
    {
        var quota = await Call<SeerrQuota>($"user/{user}/quota", user, token);
        if (quota.Movie?.Valid != true || quota.Tv?.Valid != true) throw BadResponse();
        return quota;
    }

    internal async Task<Func<int, string>> Progress(int user, CancellationToken token)
    {
        const int Latest = 100;
        var page = await Call<TicketPage>($"user/{user}/requests?take={Latest}", user, token);
        if (page.Results == null || page.Results.Any(r => r?.RequestedBy?.Id != user)) throw BadResponse();
        var known = page.Results.ToDictionary(r => r.Id, r => r.Status switch
        {
            1 => "AwaitingApproval", 2 => "Approved", 3 => "Declined", 4 => "Failed", 5 => "Completed", _ => "Submitted"
        });
        // One older than the page may still exist.
        return id => known.GetValueOrDefault(id) ?? (known.Count < Latest || id > known.Keys.Min() ? "Deleted" : "Submitted");
    }

    internal async Task<SeerrResult> Resolve(SeerrQuery query, int user, CancellationToken token)
    {
        var input = query.Input;
        int tmdb;
        if (query.Ids.TryGetValue("Tmdb", out var direct)) tmdb = int.Parse(direct);
        else
        {
            string term = query.Ids.TryGetValue("Imdb", out var imdb) ? "imdb:" + imdb :
                // Seerr only finds series by their TVDB ID.
                query.Ids.TryGetValue("Tvdb", out var tvdb) && (input.Type != "Movie" || input.Title == null) ? "tvdb:" + tvdb
                : query.Hint ?? input.Title!.Trim();
            var page = await Call<SearchPage>("search?query=" + Uri.EscapeDataString(term) + "&page=1", user, token);
            if (page.Results == null) throw BadResponse();
            var candidates = page.Results.Where(c => c?.MediaType == input.MediaType && c.Named(input.Type)).DistinctBy(c => c.Id).Take(20).ToArray();
            var choices = candidates.Select(c => c.Describe(input.Type)).ToArray();
            if (query.Hint != null) return new("ChooseMatch", Candidates: choices);
            var exact = candidates.Where(c => query.Matches(input.Type == "Movie" ? c.Title : c.Name,
                input.Type == "Movie" ? c.OriginalTitle : c.OriginalName, c.Describe(input.Type).Year)).ToArray();
            if (exact.Length == 0) return new(choices.Length == 0 ? "NotFound" : "Mismatch", Candidates: choices);
            if (exact.Length != 1 || page.TotalPages > 1 || page.Results.Length > 20)
                return new("Ambiguous", Candidates: choices);
            tmdb = exact[0].Id;
        }

        var media = await Call<Media>($"{input.MediaType}/{tmdb}", user, token);
        var match = media.Describe(input.Type);
        if (match.Tmdb != tmdb || media.MediaType != null && media.MediaType != input.MediaType
            || !query.Matches(match.Title, input.Type == "Movie" ? media.OriginalTitle : media.OriginalName, match.Year)
            || query.Ids.TryGetValue("Imdb", out var expectedImdb) && match.Imdb != expectedImdb
            || query.Ids.TryGetValue("Tvdb", out var expectedTvdb) && match.Tvdb?.ToString() != expectedTvdb
                // Seerr has no TVDB ID for films. Another ID or the title has to identify them.
                && (input.Type != "Movie" || match.Tvdb != null || (query.Ids.Count == 1 && input.Title == null)))
            return new("Mismatch");
        if (input.Type == "Series" && input.Seasons == null) return new("ChooseSeasons", match);
        var seasons = input.Seasons ?? [];
        if (seasons.Except(match.Seasons).Any()) return new("InvalidSeasons", match);
        if (media.Blocked(seasons)) return new("Unavailable", match);
        return new("Matched", match with { Seasons = seasons.Order().ToArray() });
    }

    internal async Task<int> Submit(SeerrMatch match, int user, CancellationToken token)
    {
        object body = match.Type == "Movie" ? new { mediaType = "movie", mediaId = match.Tmdb, is4k = false }
            : new { mediaType = "tv", mediaId = match.Tmdb, seasons = match.Seasons, is4k = false };
        var ticket = await Call<Ticket>("request", user, token, body);
        if (ticket.Id <= 0 || ticket.Is4k || ticket.RequestedBy?.Id != user) throw BadResponse();
        // Seerr can return 201 after filtering out seasons requested concurrently by someone else.
        if (match.Type == "Series" && (ticket.Seasons == null
            || !ticket.Seasons.Select(s => s.SeasonNumber).Order().SequenceEqual(match.Seasons))) throw BadResponse();
        return ticket.Id;
    }

    public void Dispose() => _client.Dispose();
}
