using System.ComponentModel.DataAnnotations;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Data;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

public sealed record WrappedRequest([Required] bool? Enabled);
public sealed record WrappedScreen([Required, RegularExpression("^[a-z]{1,20}$")] string? Key, [Required, StringLength(2000)] string? Alt,
    [Required, MaxLength(2 * 1024 * 1024)] byte[]? Image);
public sealed record WrappedLink([Required, MinLength(1), MaxLength(16)] WrappedScreen[]? Pages);
public sealed record WrappedVideo([Required, MinLength(1), MaxLength(16)] WrappedScreen[]? Pages, [MaxLength(3)] Guid[]? Tracks);

[ApiController, Route("AI/Wrapped")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WrappedController(IServiceProvider services, IUserManager users, ILibraryManager library, IUserDataManager userData,
    IDbContextFactory<JellyfinDbContext> database, ILogger<WrappedController> logger) : ControllerBase
{
    private PlayStore Store => services.GetRequiredService<PlayStore>();
    private PlayTracker Tracker => services.GetRequiredService<PlayTracker>();
    private PlayLinks Links => services.GetRequiredService<PlayLinks>();
    private PlayFilms Films => services.GetRequiredService<PlayFilms>();

    // Only the web session of a user. An agent key never gets here, not even one of an administrator.
    private Guid? Caller => Request.Query.Count > 0 || Request.Headers.ContainsKey("X-AI-Key") ? null : AccessStore.Owner(User);

    [HttpGet("wrapped.js"), AllowAnonymous]
    public IActionResult Script() => Web("wrapped.js", "text/javascript; charset=utf-8");

    private FileStreamResult Web(string name, string type) => File(typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.PersonalAI.Web." + name)!, type);

    [Authorize, HttpGet]
    public IActionResult Status()
    {
        if (Caller is not { } id) return StatusCode(403);
        // What cannot be read now is an error, so that it does not look like an empty history or damaged settings.
        var settings = Store.Settings(id);
        if (PlayYears.With(Store, id, TimeZoneInfo.Local) is not { } years) return StatusCode(503);
        return Ok(new { Enabled = settings?.Enabled == true, Administrator = User.IsInRole("Administrator"), RecoveryRequired = settings == null, Years = years });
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
            Links.Remove(Own(id));
            await Films.Remove(id);
            Store.Enable(id, false, DateTime.UtcNow);
            return NoContent();
        }
        Store.Enable(id, true, DateTime.UtcNow);
        await Task.Run(() => services.GetRequiredService<PlayImport>().Run(id, logger));
        return NoContent();
    }

    [Authorize, HttpDelete]
    public async Task<IActionResult> Erase()
    {
        if (Caller is not { } id) return StatusCode(403);
        Tracker.Drop(id);
        try
        {
            try { Links.Remove(Own(id)); }
            finally { await Films.Remove(id); }
        }
        finally
        {
            if (!Store.Erase(id, DateTime.UtcNow)) logger.LogWarning("Wrapped could not take the erased rows out of the import file. They are not used, and go when Jellyfin starts");
        }
        return NoContent();
    }

    private static Predicate<PlayLink> Own(Guid user) => link => link.Owner == user && link.Guest == null;

    // The screens arrive already drawn, because the browser is what counts the year, in its own time zone.
    [Authorize, HttpPost("{year:int:range(2000,2200)}/Link"), RequestSizeLimit(16 * 1024 * 1024)]
    public IActionResult Share(int year, [FromBody] WrappedLink request)
    {
        if (Caller is not { } id || users.GetUserById(id) is not { } user) return StatusCode(403);
        if (!Store.Enabled(id) || PlayYears.With(Store, id, TimeZoneInfo.Local)?.Contains(year) != true) return NotFound();
        return Share(id, null, user.Username, year, request);
    }

    [Authorize(Policy = Policies.RequiresElevation), HttpPost("Guests/{person:guid}/{year:int:range(2000,2200)}/Link"), RequestSizeLimit(16 * 1024 * 1024)]
    public IActionResult Share(Guid person, int year, [FromBody] WrappedLink request)
    {
        if (Caller is not { } id) return StatusCode(403);
        return Guest(person) is { } guest && guest.Years.Contains(year) ? Share(id, person, guest.Name, year, request) : NotFound();
    }

    private IActionResult Share(Guid owner, Guid? guest, string name, int year, WrappedLink request)
    {
        // Only pictures, since anybody can open them.
        if (!Drawn(request.Pages!)) return BadRequest();
        return Ok(Shown(Links.Create(owner, guest, name, year, [.. request.Pages!.Select(p => (new PlayLinkPage(p.Key!, p.Alt!), p.Image!))])));
    }

    private static bool Drawn(WrappedScreen[] pages) => pages.All(p => p?.Image is [0xFF, 0xD8, 0xFF, ..]);

    private static object Shown(PlayLink link) => new { Id = link.Id.ToString("N"), link.Token, link.Name, Guest = link.Guest != null, link.Year, link.Expires };

    // An administrator sees all of them, to know what can be opened from outside and to withdraw it.
    [Authorize, HttpGet("Links")]
    public IActionResult Shared() => Caller is not { } id ? StatusCode(403) : Ok(Links.List().Where(l => l.Owner == id || User.IsInRole("Administrator"))
        .OrderByDescending(l => l.Year).ThenBy(l => l.Name).Select(Shown).ToArray());

    [Authorize, HttpDelete("Links/{link:guid}")]
    public IActionResult Withdraw(Guid link) => Caller is not { } id ? StatusCode(403)
        : Links.Remove(l => l.Id == link && (l.Owner == id || User.IsInRole("Administrator"))) ? NoContent() : NotFound();

    // A video of the same screens, for the apps of Jellyfin that cannot open the profile.
    [Authorize, HttpPost("{year:int:range(2000,2200)}/Video"), RequestSizeLimit(16 * 1024 * 1024)]
    public IActionResult Film(int year, [FromBody] WrappedVideo request) => Caller is { } id ? Record(id, year, request) : StatusCode(403);

    // An administrator can make the one of somebody whose Wrapped they can see. The video is only in the account of that person.
    [Authorize(Policy = Policies.RequiresElevation), HttpPost("Users/{user:guid}/{year:int:range(2000,2200)}/Video"), RequestSizeLimit(16 * 1024 * 1024)]
    public IActionResult Film(Guid user, int year, [FromBody] WrappedVideo request) => Caller == null ? StatusCode(403) : Record(user, year, request);

    private IActionResult Record(Guid owner, int year, WrappedVideo request)
    {
        if (users.GetUserById(owner) is not { } user || !Store.Enabled(owner)
            || PlayYears.With(Store, owner, TimeZoneInfo.Local)?.Contains(year) != true) return NotFound();
        if (!Drawn(request.Pages!)) return BadRequest();
        return Films.Start(owner, year, [.. request.Pages!.Select(p => (p.Alt!, p.Image!))], request.Tracks?.Select(t => Song(t, user)).FirstOrDefault(s => s != null))
            ? Accepted() : Conflict(new { Status = "Working" });
    }

    // The file of a song that this account can see. A theme song is seen by who sees its title.
    private string? Song(Guid track, User user) => library.GetItemById(track) is Audio { Path: { Length: > 0 } path } song
        && (song.OwnerId == Guid.Empty ? song : library.GetItemById(song.OwnerId))?.IsVisibleStandalone(user) == true && System.IO.File.Exists(path) ? path : null;

    [Authorize, HttpGet("Videos")]
    public IActionResult Recorded() => Caller is { } id && users.GetUserById(id) is { } user ? Ok(Recorded(user)) : StatusCode(403);

    // Of everybody, so that an administrator knows who has none.
    [Authorize(Policy = Policies.RequiresElevation), HttpGet("Users/Videos")]
    public IActionResult AllRecorded() => Caller == null ? StatusCode(403)
        : Ok(users.GetUsers().Where(u => Store.Enabled(u.Id)).OrderBy(u => u.Username).Select(Recorded).ToArray());

    // "Restart" when Jellyfin has to start again to show the channel, and "Hidden" when the account cannot see the channels.
    private object Recorded(User user)
    {
        var channel = services.GetRequiredService<PlayChannels>().Find(user.Id);
        var now = Films.Now(user.Id);
        var made = services.GetRequiredService<PlayVideos>().List(user.Id).Where(v => v.Year != now?.Year).Select(v => new { v.Year, State = "Ready" });
        if (now is { } job) made = made.Append(new { job.Year, State = job.Failed ? "Failed" : "Working" });
        return new
        {
            Id = user.Id.ToString("N"), Name = user.Username, Channel = channel?.Name ?? "Wrapped de " + user.Username, Restart = channel == null,
            Hidden = !user.HasPermission(PermissionKind.EnableAllChannels) && !(channel != null && Allowed(user, channel.Name)),
            Videos = made.OrderByDescending(v => v.Year).ToArray()
        };
    }

    private bool Allowed(User user, string channel) =>
        library.GetItemById(library.GetNewItemId("Channel " + channel, typeof(MediaBrowser.Controller.Channels.Channel)))?.IsVisible(user) == true;

    [Authorize, HttpDelete("Videos/{year:int:range(2000,2200)}")]
    public async Task<IActionResult> Discard(int year) => Caller is not { } id ? StatusCode(403) : await Films.Remove(id, year) ? NoContent() : NotFound();

    // Without an account. The secret of the link goes after the "#", so the browser does not send it with this address and no log
    // has it. The page asks for the rest with a header.
    [AllowAnonymous, HttpGet("Shared")]
    public IActionResult Open()
    {
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; img-src blob:; connect-src 'self'; "
            + "base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        return Web("shared.html", "text/html; charset=utf-8");
    }

    [AllowAnonymous, HttpGet("shared.js")]
    public IActionResult Opener() => Web("shared.js", "text/javascript; charset=utf-8");

    [AllowAnonymous, HttpGet("Shared/Data")]
    public IActionResult Opened() => Asked is { } link ? Ok(new { link.Name, link.Year, link.Expires, link.Pages }) : NotFound();

    [AllowAnonymous, HttpGet("Shared/{page:int}")]
    public IActionResult Opened(int page)
    {
        if (Asked is not { } link || Links.Image(link, page) is not { } image) return NotFound();
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(image, "image/jpeg");
    }

    // The link stops with what it shows: when the user turns the Wrapped off, when the account is disabled, or when the lines of
    // somebody without an account leave the import file.
    private PlayLink? Asked => Links.Find(Request.Headers["X-Wrapped-Link"].ToString()) is { } link
        && users.GetUserById(link.Owner) is { } owner && !owner.HasPermission(PermissionKind.IsDisabled)
        && (link.Guest is { } person ? Guest(person) != null : Store.Enabled(link.Owner)) ? link : null;

    // An administrator can look, and make the video, and nothing else.
    [Authorize(Policy = Policies.RequiresElevation), HttpGet("Users")]
    public IActionResult People() => Caller == null ? StatusCode(403) : Ok(users.GetUsers().Where(u => Store.Enabled(u.Id)).OrderBy(u => u.Username)
        .Select(u => new { Id = u.Id.ToString("N"), Name = u.Username, Years = PlayYears.With(Store, u.Id, TimeZoneInfo.Local) }).ToArray());

    [Authorize(Policy = Policies.RequiresElevation), HttpGet("Users/{user:guid}/{year:int:range(2000,2200)}")]
    public IActionResult Year(Guid user, int year) => Caller == null ? StatusCode(403)
        : users.GetUserById(user) is { } other && Store.Enabled(user) ? Wrapped(other, year) : NotFound();

    // People without an account, so that an administrator can send them their images.
    [Authorize(Policy = Policies.RequiresElevation), HttpGet("Guests")]
    public IActionResult Guests() => Caller == null ? StatusCode(403) : Ok(services.GetRequiredService<PlayGuests>().List(TimeZoneInfo.Local)
        .Select(p => new { Id = p.Id.ToString("N"), p.Name, p.Years }).ToArray());

    [Authorize(Policy = Policies.RequiresElevation), HttpGet("Guests/{person:guid}/{year:int:range(2000,2200)}")]
    public IActionResult Guest(Guid person, int year)
    {
        if (Caller is not { } id || users.GetUserById(id) is not { } viewer) return StatusCode(403);
        if (Guest(person) is not { } known) return NotFound();
        var all = services.GetRequiredService<PlayGuests>().Read(person);
        var rows = PlayYears.Rows(all, year);
        return Answer(known.Name, year, rows, PlayYears.Finished(all, rows), viewer, null);
    }

    private PlayGuest? Guest(Guid person) => Array.Find(services.GetRequiredService<PlayGuests>().List(TimeZoneInfo.Local), p => p.Id == person);

    private IActionResult Wrapped(User user, int year)
    {
        if (!Store.Enabled(user.Id)) return NotFound();
        var rows = PlayYears.Rows(Store, user.Id, year);
        return Answer(user.Username, year, rows, PlayYears.Finished(Store, user.Id, year, rows), user,
            PlayYears.Ranking(Store, user.Id, users.GetUsersIds(), year, TimeZoneInfo.Local));
    }

    private OkObjectResult Answer(string name, int year, PlayRow[] rows, PlayRow[] finished, User viewer, PlayRanking? ranking)
    {
        var ids = rows.SelectMany(r => new[] { r.Item, r.SeriesItem }).Distinct().Select(i => Guid.TryParse(i, out var id) ? id : Guid.Empty)
            .Where(i => i != Guid.Empty).ToArray();
        // Covers and music only of what this account can see now.
        var visible = new ImportCatalog(library, userData, database, viewer).Visible(ids, [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Audio]);
        var themes = services.GetRequiredService<PlayLibrary>().Themes(visible.Keys.ToHashSet());
        return Ok(new
        {
            Name = name, Year = year, Rows = rows, Finished = finished, Visible = visible.Keys.Select(i => i.ToString("N")).ToArray(), Ranking = ranking,
            Themes = themes.ToDictionary(t => t.Key.ToString("N"), t => t.Value.ToString("N"))
        });
    }
}
