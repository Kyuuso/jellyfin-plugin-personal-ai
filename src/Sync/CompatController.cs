using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PersonalAI.Sync;

public sealed record CompatRequest(string Server, string? Mode = null, LinkRules? Rules = null, Guid? Session = null);

[ApiController, Authorize, Route("AI/Sync/Jellyfin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CompatController(IServiceProvider services) : ControllerBase
{
    [HttpPost("{operation}"), RequestSizeLimit(8192)]
    public async Task<IActionResult> Manage(string operation, [FromBody] CompatRequest request, CancellationToken ct)
    {
        var engine = services.GetRequiredService<SyncEngine>();
        if (Request.Query.Count > 0 || Request.Headers.ContainsKey("X-AI-Key") || !engine.Store.Config.Enabled ||
            AccessStore.Owner(User) is not { } id || (operation == "Disconnect" ? engine.Catalog.LocalOwner(id)
            : engine.Catalog.Owner(id)) is not { } user) return StatusCode(403);
        var hub = engine.Compat;
        try
        {
            switch (operation)
            {
                case "Start" when request.Mode is "Future" or "Merge":
                    return Ok(await hub.Start(id, request.Server, request.Mode, ct));
                case "Poll":
                    return Ok(await hub.Poll(id, request.Server, ct));
                case "Preview" or "Settings" when request.Rules is { Services: 0 } rules && rules.Valid():
                    var folders = engine.Catalog.Folders(user).Keys;
                    if ((rules.Exclude ?? []).Except(folders).Any()) return BadRequest();
                    var saved = engine.Store.Read(id, a => a.Jellyfin.Find(c => c.Server == request.Server && c.Node == request.Session)?.Rules);
                    rules = rules.Remember(saved) with { Exclude = LinkRules.Keep(saved?.Exclude, rules.Exclude, folders) };
                    if (!rules.Valid()) return BadRequest();
                    if (operation == "Preview")
                    {
                        var (counts, offline) = await engine.PreviewCompat(user,request.Server,request.Session,rules,ct);
                        return Ok(counts.Select(object (c) => new { c.Server, c.Changes, c.Conflicts, c.Missing, c.Ambiguous })
                            .Concat(offline.Select(s => new { Server = s, Offline = true })));
                    }
                    var mode = engine.Store.Read(id, a => a.Jellyfin.Single(c => c.Server == request.Server && c.Node == request.Session).Mode);
                    if ((rules.Send | rules.Receive) != 0) engine.Catalog.Prepare(user, mode == "Merge");
                    await engine.Open(user, request.Server, request.Session, rules, ct);
                    engine.Catalog.Learn(user, rules.Exclude);
                    await hub.Manage(id, request.Server, request.Session, rules);
                    if ((rules.Send | rules.Receive) != 0) engine.Catalog.Prepare(user, mode == "Merge");
                    return NoContent();
                case "Disconnect":
                    return Ok(new { Revoked = await hub.Manage(id, request.Server, request.Session, null) });
                default: return BadRequest();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
            or InvalidOperationException or InvalidDataException or KeyNotFoundException or FormatException or System.Security.Cryptography.CryptographicException)
        { return Conflict("Quick Connect unavailable or expired."); }
        // As in ServiceController.
        finally { if (operation == "Settings") engine.Store.Tidy(id); }
    }
}
