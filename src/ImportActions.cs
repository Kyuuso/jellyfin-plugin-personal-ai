using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PersonalAI;

public sealed partial class PersonalAIController
{
    [AllowAnonymous, HttpPost("Match"), RequestSizeLimit(262144)]
    public IActionResult Match([FromBody] ImportRequest request) => Resolve(request, false);

    [AllowAnonymous, HttpPost("Imports"), RequestSizeLimit(262144)]
    public IActionResult Propose([FromBody] ImportRequest request) => Resolve(request, true);

    private IActionResult Resolve(ImportRequest request, bool edit)
    {
        var key = Request.Headers["X-AI-Key"].ToString();
        if (store.Lookup(key) is not { } grant || ActiveOwner(grant.Owner) is not { } owner) return Unauthorized();
        if (!grant.Permissions.Library || (edit && !grant.Permissions.CanPropose)) return StatusCode(403);
        if (Request.Query.Count > 0 || request.Items is not { Length: >= 1 and <= 200 }
            || request.Source is { Length: > 60 } || request.Source?.Any(char.IsControl) == true
            || request.Items.Any(i => i == null || !i.Valid(edit))) return BadRequest();
        if (request.Items.Any(i => !i.Allowed(grant.Permissions))) return StatusCode(403);

        lock (imports.Gate(owner.Id))
        {
            if (store.Lookup(key) == null) return Unauthorized();
            if (edit && imports.List(owner.Id).Count(b => b.Status is "Pending" or "Applying" or "Undoing") >= 10)
                return StatusCode(429, "Review your pending imports first.");
            var catalog = new ImportCatalog(library, userData, database, owner);
            MatchResult[] matches;
            ImportRow[] rows;
            try { (matches, rows) = catalog.Resolve(request.Items, edit); }
            catch (InvalidDataException) { return BadRequest("Use a smaller batch or local IDs."); }
            if (!edit) return Ok(new { Items = matches });

            // Never disclose whether an item was already rated, watched or a favorite.
            Guid? id = rows.Length == 0 ? null : Guid.NewGuid();
            var skipped = matches.Length - rows.Length;
            string? status = null;
            if (id.HasValue)
            {
                imports.Save(owner.Id, new(id.Value, grant.Info.Id, grant.Info.Name, request.Source?.Trim(),
                    DateTimeOffset.UtcNow, skipped, rows));
                // What cannot be applied now stays in the profile for the owner to review.
                if (grant.Permissions.WriteDirectly) Review(owner, id.Value, "Confirm");
                status = imports.Get(owner.Id, id.Value)!.Status;
            }
            return Ok(new { Id = id, Status = status, Matched = rows.Length, Skipped = skipped, Items = matches });
        }
    }

    private User? SessionOwner() => Request.Query.Count == 0 && !Request.Headers.ContainsKey("X-AI-Key")
        && AccessStore.Owner(User) is { } id ? ActiveOwner(id) : null;

    [Authorize, HttpGet("Imports")]
    public IActionResult ListImports()
    {
        if (SessionOwner() is not { } owner) return StatusCode(403);
        lock (imports.Gate(owner.Id))
            return Ok(imports.List(owner.Id).Select(b => new
            {
                b.Id, b.Agent, b.Source, b.Status, b.Created, b.Reviewed, b.Skipped,
                Matched = b.Rows.Length, Changes = b.Affected.Count(r => r.Shown() != r.After)
            }).ToArray());
    }

    [Authorize, HttpGet("Imports/{id:guid}")]
    public IActionResult Preview(Guid id) => Review(id, "Preview");

    [Authorize, HttpPost("Imports/{id:guid}/Confirm")]
    public IActionResult Confirm(Guid id) => Review(id, "Confirm");

    [Authorize, HttpPost("Imports/{id:guid}/Undo")]
    public IActionResult Undo(Guid id) => Review(id, "Undo");

    [Authorize, HttpDelete("Imports/{id:guid}")]
    public IActionResult Discard(Guid id)
    {
        if (SessionOwner() is not { } owner) return StatusCode(403);
        lock (imports.Gate(owner.Id))
        {
            if (imports.Get(owner.Id, id) is not { } batch) return NotFound();
            if (batch.Status is "Applying" or "Undoing") return Conflict();
            imports.Remove(owner.Id, id);
            return NoContent();
        }
    }

    private IActionResult Review(Guid id, string action) =>
        SessionOwner() is { } owner ? Review(owner, id, action) : StatusCode(403);

    private IActionResult Review(User owner, Guid id, string action)
    {
        lock (imports.Gate(owner.Id))
        {
            if (imports.Get(owner.Id, id) is not { } batch || batch.Expired) return NotFound();
            var undo = action == "Undo";
            var recovering = batch.Status is "Applying" or "Undoing";
            var sync = HttpContext.RequestServices.GetRequiredService<Sync.SyncStore>();
            var libraries = HttpContext.RequestServices.GetRequiredService<Sync.SyncLibrary>();
            if (action == "Confirm" && (batch.Status != "Pending" ||
                (batch.ServiceAccount == null && !(batch.OwnerFile && batch.KeyId == Guid.Empty)
                    && !store.List(owner.Id).Any(k => k.Id == batch.KeyId)))) return Conflict();
            if (undo && batch.Status != "Applied" && !recovering) return Conflict();

            var rows = batch.Affected;
            var catalog = new ImportCatalog(library, userData, database, owner);
            var items = catalog.Visible(rows.Select(r => r.Id).ToArray());
            var kept = 0;
            ImportRow[] hidden = [];
            // Undoing leaves alone the titles deleted or changed since then, and an interrupted batch can always be closed.
            if (recovering || batch.Status == "Applied")
            {
                // Titles in a library this account cannot open now can still be undone later.
                hidden = rows.Where(r => !items.ContainsKey(r.Id) && library.GetItemById(r.Id) is { } item
                    && ImportCatalog.SameItem(r, item) && catalog.Transition(r, item, true, false, false)).ToArray();
                var open = rows.Where(r => items.TryGetValue(r.Id, out var item) && ImportCatalog.SameItem(r, item)
                    && catalog.Transition(r, item, true, false, recovering)).ToArray();
                kept = rows.Length - open.Length - hidden.Length;
                rows = open;
                if (undo && !recovering && rows.Length == 0) return Conflict("Nothing left to undo.");
            }
            else if (batch.Status == "Undone") rows = rows.Where(r => items.TryGetValue(r.Id, out var item) && ImportCatalog.SameItem(r, item)).ToArray();
            if (rows.Any(r => !items.TryGetValue(r.Id, out var item) || !ImportCatalog.SameItem(r, item)))
                return Conflict("Library access or title changed.");
            if (action == "Confirm" && batch.ServiceAccount is { } account)
            {
                var provider = sync.Read(owner.Id, a => a.Providers.SingleOrDefault(p => p.Owner == account));
                if (provider == null || items.Values.Any(i => libraries.Excluded(i, provider.Exclude))) return Conflict();
            }
            if (action == "Preview")
                return Ok(new { batch.Id, batch.Agent, batch.Source, batch.Status, batch.Skipped, Kept = kept, Hidden = hidden.Length,
                    Rows = rows.Select(r => new { r.Title, r.Type, Before = r.Shown().ChangesFrom(r.After),
                        After = r.After.ChangesFrom(r.Shown()) }).ToArray() });

            // Check the entire batch before touching anything. Recheck each item at write time.
            if (rows.Any(r => !catalog.Transition(r, items[r.Id], undo, false, recovering)))
                return Conflict("Newer user data detected.");
            // Another file may stand for one of the titles since the last poll.
            if (rows.Any(r => r.Shown().Played != r.After.Played))
                try { libraries.FollowFiles(owner); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (undo)
            {
                batch = batch with { Status = "Undoing" };
                imports.Save(owner.Id, batch);
            }
            for (var index = 0; index < rows.Length; index++)
            {
                var row = rows[index];
                if (!undo)
                {
                    // Persist the attempted prefix before each write. On interruption the owner
                    // can undo that prefix, including after a server restart or key revocation.
                    rows[index] = row = catalog.WithVersions(row, items[row.Id]);
                    batch = batch with { Status = "Applying", Attempted = index + 1, Rows = rows };
                    imports.Save(owner.Id, batch);
                }
                bool Write()
                {
                    if (!catalog.Transition(row, items[row.Id], undo, true, recovering)) return false;
                    catalog.WriteVersions(row, undo);
                    return true;
                }
                BaseItem[] changed = row.Shown().Played == row.After.Played ? []
                    : [items[row.Id], .. (row.Versions ?? []).Select(v => library.GetItemById(v.Id)).OfType<BaseItem>()];
                if (!libraries.Import(owner, changed, undo, Write))
                {
                    if (!undo) imports.Save(owner.Id, batch.FailedAt(index));
                    return Conflict("Data changed during import.");
                }
            }
            sync.Flush();
            // What could not be reached stays as an applied import, which can be undone or deleted.
            imports.Save(owner.Id, hidden.Length > 0
                ? batch with { Rows = hidden, Attempted = hidden.Length, Status = "Applied", Reviewed = DateTimeOffset.UtcNow }
                : batch with { Rows = rows, Attempted = rows.Length, Status = undo ? "Undone" : "Applied", Reviewed = DateTimeOffset.UtcNow });
            return NoContent();
        }
    }
}
