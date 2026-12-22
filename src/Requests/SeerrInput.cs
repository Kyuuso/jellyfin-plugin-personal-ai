using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.PersonalAI;

internal sealed class SeerrFault(int status, string code) : Exception(code)
{
    internal int Status => status;
    internal string Code => Message;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SeerrInput(string Type, string? Title = null, int? Year = null, string? Url = null,
    Dictionary<string, string>? ProviderIds = null, int[]? Seasons = null)
{
    private static SeerrFault Invalid() => new(400, "InvalidInput");
    internal string MediaType => Type == "Movie" ? "movie" : "tv";

    internal SeerrQuery Parse()
    {
        if (Type is not ("Movie" or "Series") || Year is < 1870 or > 2200
            || Title != null && (string.IsNullOrWhiteSpace(Title) || Title.Length > 250 || Title.Any(char.IsControl))
            || Seasons != null && (Type != "Series" || Seasons.Length is < 1 or > 200
                || Seasons.Any(s => s is < 1 or > 9999) || Seasons.Distinct().Count() != Seasons.Length))
            throw Invalid();

        var ids = Recommendations.ExternalIds(ProviderIds) ?? [];
        if (ProviderIds != null && (ids.Count == 0 || ids.Count != ProviderIds.Count
            || ids.Any(p => p.Key is not ("Imdb" or "Tmdb" or "Tvdb")
                || p.Key != "Imdb" && (!int.TryParse(p.Value, out _) || p.Value.StartsWith('0'))))) throw Invalid();

        void Add(string provider, string value)
        {
            if (provider != "Imdb" && (!int.TryParse(value, out var n) || n <= 0 || value.StartsWith('0'))
                || ids.TryGetValue(provider, out var supplied) && supplied != value) throw Invalid();
            ids[provider] = value;
        }

        // Links are parsed locally. Never follow a URL supplied by an agent.
        string? hint = null;
        if (Url != null)
        {
            if (Url.Length > 1024 || !Uri.TryCreate(Url, UriKind.Absolute, out var uri)
                || uri.Scheme != "https" || uri.UserInfo.Length != 0 || !uri.IsDefaultPort) throw Invalid();
            var host = uri.IdnHost.ToLowerInvariant();
            if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
            var path = uri.AbsolutePath.TrimEnd('/');
            // IMDb adds the language of the page, as in /es-es/title/.
            if (host is "imdb.com" or "m.imdb.com" && Regex.Match(path, @"^(?:/[a-z]{2}(?:-[a-z]{2})?)?/title/(tt[0-9]{7,14})$") is { Success: true } imdb)
                Add("Imdb", imdb.Groups[1].Value);
            else if (host is "themoviedb.org" or "tmdb.org"
                && Regex.Match(path, @"^/(movie|tv)/([0-9]+)(?:-[^/]+)?$") is { Success: true } tmdb && tmdb.Groups[1].Value == MediaType)
                Add("Tmdb", tmdb.Groups[2].Value);
            else if (host == "thetvdb.com")
            {
                var kind = Type == "Series" ? "series" : "movies";
                var query = QueryHelpers.ParseQuery(uri.Query);
                // Elsewhere the last part is a name, even if it is a number, as in the series 1923.
                if (Regex.Match(path, "^/dereferrer/(series|movies?)/([0-9]+)$") is { Success: true } tvdb
                    && tvdb.Groups[1].Value.TrimEnd('s') == kind.TrimEnd('s'))
                    Add("Tvdb", tvdb.Groups[2].Value);
                else if (path.Length == 0 && query.TryGetValue("tab", out var tab) && tab == kind
                    && query.TryGetValue("id", out var id) && Regex.IsMatch(id.ToString(), "^[0-9]+$")) Add("Tvdb", id.ToString());
                else if (Regex.Match(path, $"^/{kind}/([a-zA-Z0-9-]+)$") is { Success: true } slug
                    && ids.Count == 0)
                    hint = slug.Groups[1].Value.Replace('-', ' ');
                else throw Invalid();
            }
            else throw Invalid();
        }
        if (ids.Count == 0 && hint == null && Title == null) throw Invalid();
        return new(this, ids, hint);
    }
}

internal sealed record SeerrQuery(SeerrInput Input, Dictionary<string, string> Ids, string? Hint)
{
    internal bool Matches(string? title, string? original, int? year) =>
        (Input.Year == null || Input.Year == year) &&
        (Input.Title == null || ImportInput.TitleKey(Input.Title) == ImportInput.TitleKey(title)
            || ImportInput.TitleKey(Input.Title) == ImportInput.TitleKey(original));
}

internal sealed record SeerrMatch(string Type, int Tmdb, string Title, int? Year, string? Imdb, int? Tvdb, int[] Seasons)
{
    internal SeerrInput AsInput()
    {
        var ids = new Dictionary<string, string> { ["Tmdb"] = Tmdb.ToString() };
        // TMDB can return an empty IMDb ID.
        if (!string.IsNullOrEmpty(Imdb)) ids.Add("Imdb", Imdb);
        if (Tvdb > 0) ids.Add("Tvdb", Tvdb.Value.ToString());
        // The ID identifies the title. Leave out metadata that a request could not contain.
        return new(Type, Title.Length > 250 || Title.Any(char.IsControl) ? null : Title, Year is < 1870 or > 2200 ? null : Year,
            ProviderIds: Recommendations.ExternalIds(ids), Seasons: Type == "Series" ? Seasons : null);
    }

    public string Url => $"https://www.themoviedb.org/{(Type == "Movie" ? "movie" : "tv")}/{Tmdb}";
}

internal sealed record SeerrLimit(int? Limit, int? Remaining, int? Days, bool? Restricted)
{
    internal bool Valid => Restricted.HasValue && Limit is not < 0 && Days is not < 0 && Remaining is not < 0
        && (Limit is not > 0 || Remaining is not null && Remaining <= Limit);
    internal bool Allows(int count) => Restricted == false && (Remaining == null || Remaining >= count);
}

internal sealed record SeerrQuota(SeerrLimit Movie, SeerrLimit Tv)
{
    internal SeerrResult? Check(SeerrMatch media)
    {
        var movie = media.Type == "Movie";
        var needed = movie ? 1 : media.Seasons.Length;
        return (movie ? Movie : Tv).Allows(needed) ? null : new("QuotaExceeded", media, Quota: this, Required: needed);
    }
}

internal sealed record SeerrResult(string Status, SeerrMatch? Match = null, SeerrMatch[]? Candidates = null,
    SeerrItem? Item = null, SeerrQuota? Quota = null, int? Required = null, AvailabilityReport? Availability = null,
    string? Review = null);
