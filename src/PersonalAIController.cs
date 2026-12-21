using Jellyfin.Data;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.PersonalAI;

[ApiController]
[Route("AI")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed partial class PersonalAIController(AccessStore store, ImportStore imports, IUserManager users, ILibraryManager library,
    IUserDataManager userData, INetworkManager network, ITVSeriesManager series,
    IDbContextFactory<JellyfinDbContext> database, SeerrHub seerr) : ControllerBase
{
    [HttpGet("profile.js"), AllowAnonymous]
    public IActionResult Script() => File(typeof(Plugin).Assembly.GetManifestResourceStream(
        "Jellyfin.Plugin.PersonalAI.Web.profile.js")!, "text/javascript; charset=utf-8");

    [Authorize, HttpGet("Keys")]
    public IActionResult ListKeys() => AccessStore.Owner(User) is { } id
        ? Ok(store.List(id)) : StatusCode(403);

    [Authorize, HttpPost("Keys"), RequestSizeLimit(4096)]
    public IActionResult CreateKey([FromBody] KeyRequest request)
    {
        if (AccessStore.Owner(User) is not { } id || ActiveOwner(id) == null) return StatusCode(403);
        if (request.Permissions?.CanRequest == true && !seerr.Enabled) return StatusCode(503, new { Status = "Disabled" });
        return store.TryIssue(id, request.Name, request.Permissions, out var issued)
            ? Ok(issued) : BadRequest("Indica un nombre, al menos un permiso y un máximo de 10 claves.");
    }

    [Authorize, HttpDelete("Keys/{keyId:guid}")]
    public IActionResult RevokeKey(Guid keyId)
    {
        if (AccessStore.Owner(User) is not { } id) return StatusCode(403);
        lock (imports.Gate(id))
        {
            if (!store.Revoke(id, keyId)) return NotFound();
            foreach (var batch in imports.List(id).Where(b => b.KeyId == keyId && b.Status == "Pending"))
                imports.Remove(id, batch.Id);
            return NoContent();
        }
    }

    private User? ActiveOwner(Guid id)
    {
        var owner = users.GetUserById(id);
        if (owner == null || owner.HasPermission(PermissionKind.IsDisabled) || !owner.IsParentalScheduleAllowed()
            || !owner.HasPermission(PermissionKind.EnableAllDevices)) return null;
        if (!owner.HasPermission(PermissionKind.EnableRemoteAccess) &&
            (HttpContext.Connection.RemoteIpAddress is not { } ip || !network.IsInLocalNetwork(ip))) return null;
        return owner;
    }

    [AllowAnonymous]
    [HttpGet("Context"), HttpGet("History"), HttpGet("Progress"), HttpGet("Favorites")]
    [HttpGet("Library"), HttpGet("Stats"), HttpGet("Profile")]
    [HttpGet("RecentlyAdded"), HttpGet("NextUp"), HttpGet("Ratings")]
    public IActionResult Read([FromQuery] int startIndex = 0, [FromQuery] int limit = 100)
    {
        // Never accept credentials or a user ID in the URL. No Jellyfin session is issued here.
        var grant = store.Lookup(Request.Headers["X-AI-Key"].ToString());
        if (grant == null || ActiveOwner(grant.Owner) is not { } owner) return Unauthorized();
        if (startIndex < 0 || startIndex > int.MaxValue - 200 || limit is < 1 or > 200
            || Request.Query.Keys.Any(k => !k.Equals("startIndex", StringComparison.OrdinalIgnoreCase)
                && !k.Equals("limit", StringComparison.OrdinalIgnoreCase))) return BadRequest();

        var route = ControllerContext.ActionDescriptor.AttributeRouteInfo!.Template!.Split('/')[^1];
        if (!grant.Permissions.Allows(route)) return StatusCode(403);
        var feed = new LibraryFeed(library, userData, series, database, owner, startIndex, limit, HttpContext.RequestAborted);
        return Ok(feed.Read(route, grant.Permissions));
    }
}
