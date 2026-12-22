using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Model.Querying;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.PersonalAI;

public sealed record FileMovie(string? Title = null, int? Year = null, double? Rating = null,
    Dictionary<string, string>? ProviderIds = null);
public sealed record MovieFile(FileMovie[] Items, bool Watched = false);
public sealed record MovieExport(int Page, bool Ratings = false);

public sealed partial class PersonalAIController
{
    [Authorize, HttpPost("Letterboxd/Import"), RequestSizeLimit(262144)]
    public IActionResult ImportFile([FromBody] MovieFile request)
    {
        if (SessionOwner() is not { } owner) return StatusCode(403);
        if (request.Items is not { Length: > 0 and <= 200 } || request.Items.Any(i => i == null ||
            (request.Watched ? i.Rating.HasValue : i.Rating is not (>= 1 and <= 10)))) return BadRequest();
        var lookup = request.Items.Select(i => new ImportInput("Movie", ProviderIds: i.ProviderIds,
            Title: i.Title, Year: i.Year)).ToArray();
        // One odd row does not stop the others. It counts as skipped.
        var rows = request.Items.Where((_, n) => lookup[n].Valid(false)).ToArray();
        lookup = lookup.Where(i => i.Valid(false)).ToArray();
        if (rows.Length == 0) return BadRequest();
        lock (imports.Gate(owner.Id))
        {
            if (imports.List(owner.Id).Count(b => b.Status is "Pending" or "Applying" or "Undoing") >= 10)
                return StatusCode(429);
            var catalog = new ImportCatalog(library, userData, database, owner);
            try
            {
                var matches = catalog.Resolve(lookup, false).Results;
                var verified = matches.Where(m => m.Id != null).Select(m => new ImportInput("Movie", m.Id,
                    Played: request.Watched ? true : null, Rating: rows[m.Index].Rating)).ToArray();
                var changed = verified.Length == 0 ? [] :
                    catalog.Resolve(verified, true).Rows.Where(r => r.Before != r.After).ToArray();
                var skipped = request.Items.Length - changed.Length;
                Guid? id = changed.Length > 0 ? Guid.NewGuid() : null;
                if (id.HasValue)
                    imports.Save(owner.Id, new(id.Value, Guid.Empty, "Letterboxd", request.Watched ? "watched.csv" : "ratings.csv",
                        DateTimeOffset.UtcNow, skipped, changed, OwnerFile: true));
                return Ok(new { Id = id, Matched = changed.Length, Skipped = skipped,
                    Ambiguous = matches.Count(m => m.Status == "Ambiguous") });
            }
            catch (InvalidDataException) { return BadRequest(); }
        }
    }

    [Authorize, HttpPost("Letterboxd/Export"), RequestSizeLimit(1024)]
    public IActionResult ExportFile([FromBody] MovieExport request)
    {
        if (SessionOwner() is not { } owner) return StatusCode(403);
        if (request.Page is < 1 or > 10000) return BadRequest();
        var query = new InternalItemsQuery(owner)
        {
            Recursive = true, IncludeItemTypes = [BaseItemKind.Movie], IsPlayed = true, IsVirtualItem = false,
            CollapseBoxSetItems = false, OrderBy = LibraryFeed.Order(),
            EnableTotalRecordCount = true, StartIndex = (request.Page - 1) * 200, Limit = 200
        };
        var results = library.GetUserRootFolder().GetItems(query);
        var visible = results.Items.Where(i => i.IsVisibleStandalone(owner)).ToArray();
        var states = userData.GetUserDataBatch(visible, owner);
        var items = visible.Where(i => states.TryGetValue(i.Id, out var s) && s.Played).Select(i =>
        {
            var ids = Recommendations.ExternalIds(i.ProviderIds);
            return new { Title = i.Name, Year = i.ProductionYear, Imdb = ids?.GetValueOrDefault("Imdb"),
                Tmdb = ids?.GetValueOrDefault("Tmdb"), Rating = request.Ratings ? states[i.Id].Rating : null };
        }).ToArray();
        return Ok(new { Items = items, More = request.Page * 200 < results.TotalRecordCount });
    }
}
