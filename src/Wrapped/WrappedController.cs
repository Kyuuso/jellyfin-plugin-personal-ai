using System.ComponentModel.DataAnnotations;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

public sealed record WrappedRequest([Required] bool? Enabled);

[ApiController, Route("AI/Wrapped")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WrappedController(IServiceProvider services, IUserManager users, ILibraryManager library, IUserDataManager userData,
    IDbContextFactory<JellyfinDbContext> database, ILogger<WrappedController> logger) : ControllerBase
{
    private PlayStore Store => services.GetRequiredService<PlayStore>();
    private PlayTracker Tracker => services.GetRequiredService<PlayTracker>();

    // Only the web session of a user. An agent key never gets here, not even one of an administrator.
    private Guid? Caller => Request.Query.Count > 0 || Request.Headers.ContainsKey("X-AI-Key") ? null : AccessStore.Owner(User);

    [HttpGet("wrapped.js"), AllowAnonymous]
    public IActionResult Script() => File(typeof(Plugin).Assembly.GetManifestResourceStream(
        "Jellyfin.Plugin.PersonalAI.Web.wrapped.js")!, "text/javascript; charset=utf-8");

    [Authorize, HttpGet]
    public IActionResult Status()
    {
        if (Caller is not { } id) return StatusCode(403);
        return Ok(new { Enabled = Store.Enabled(id), Administrator = User.IsInRole("Administrator"), RecoveryRequired = Store.Settings(id) == null, Years = PlayYears.With(Store, id, TimeZoneInfo.Local) });
    }

    [Authorize, HttpGet("{year:int:range(2000,2200)}")]
    public IActionResult Year(int year) => Caller is { } id && users.GetUserById(id) is { } user ? Wrapped(user, year) : StatusCode(403);

    [Authorize, HttpPost, RequestSizeLimit(1024)]
    public async Task<IActionResult> Change([FromBody] WrappedRequest request)
    {
        if (Caller is not { } id) return StatusCode(403);
        if (Store.Settings(id) == null) return Conflict(new { Status = "RecoveryRequired" });
        if (request.Enabled != true)
        {
            // What is playing now was seen while it was on.
            try { Tracker.Finish(id); }
            catch (AggregateException ex) { logger.LogWarning("Wrapped could not record a playback ({Kind})", ex.InnerException?.GetType().Name); }
            Store.Enable(id, false, DateTime.UtcNow);
            return NoContent();
        }
        Store.Enable(id, true, DateTime.UtcNow);
        try { await Task.Run(() => PlayRecorder.Import(services.GetRequiredService<PlayImport>(), id, logger)); }
        // It is tried again when Jellyfin starts.
        catch (Exception ex) { logger.LogWarning("Wrapped could not read the import file ({Kind})", ex.GetType().Name); }
        return NoContent();
    }

    [Authorize, HttpDelete]
    public IActionResult Erase()
    {
        if (Caller is not { } id) return StatusCode(403);
        Tracker.Drop(id);
        Store.Erase(id, DateTime.UtcNow);
        return NoContent();
    }

    // An administrator can look, and nothing else.
    [Authorize(Policy = Policies.RequiresElevation), HttpGet("Users")]
    public IActionResult People() => Caller == null ? StatusCode(403) : Ok(users.GetUsers().Where(u => Store.Enabled(u.Id)).OrderBy(u => u.Username)
        .Select(u => new { Id = u.Id.ToString("N"), Name = u.Username, Years = PlayYears.With(Store, u.Id, TimeZoneInfo.Local) }).ToArray());

    [Authorize(Policy = Policies.RequiresElevation), HttpGet("Users/{user:guid}/{year:int:range(2000,2200)}")]
    public IActionResult Year(Guid user, int year) => Caller == null ? StatusCode(403)
        : users.GetUserById(user) is { } other && Store.Enabled(user) ? Wrapped(other, year) : NotFound();

    private IActionResult Wrapped(User user, int year)
    {
        if (!Store.Enabled(user.Id)) return NotFound();
        var rows = PlayYears.Rows(Store, user.Id, year);
        var ids = rows.SelectMany(r => new[] { r.Item, r.SeriesItem }).Distinct().Select(i => Guid.TryParse(i, out var id) ? id : Guid.Empty)
            .Where(i => i != Guid.Empty).ToArray();
        // Covers and music only of what the user can see now.
        var visible = new ImportCatalog(library, userData, database, user).Visible(ids, [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Audio]);
        return Ok(new
        {
            Name = user.Username, Year = year, Rows = rows, Later = PlayYears.Later(Store, user.Id, year, rows), Visible = visible.Keys.Select(i => i.ToString("N")).ToArray(),
            Ranking = PlayYears.Ranking(Store, user.Id, users.GetUsersIds(), year, TimeZoneInfo.Local)
        });
    }
}
