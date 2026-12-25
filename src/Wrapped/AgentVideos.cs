using Jellyfin.Plugin.PersonalAI.Wrapped;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PersonalAI;

// The videos that the owner of a key already has, so that an agent can send one. It cannot make them, take them away or see the ones
// of anybody else, not even with the key of an administrator.
public sealed partial class PersonalAIController
{
    [AllowAnonymous, HttpGet("WrappedVideos")]
    public IActionResult ListWrapped() => WrappedAction((owner, enabled, videos, list) => Ok(new
    {
        Enabled = enabled,
        Videos = list.OrderByDescending(v => v.Year).Select(v => new { v.Year, v.Seconds, Size = new FileInfo(videos.Film(owner, v)).Length, v.Made }).ToArray()
    }));

    [AllowAnonymous, HttpGet("WrappedVideos/{year:int:range(2000,2200)}")]
    public IActionResult DownloadWrapped(int year) => WrappedAction((owner, _, videos, list) =>
    {
        if (Array.Find(list, v => v.Year == year) is not { } video || !System.IO.File.Exists(videos.Film(owner, video))) return NotFound();
        Response.Headers.XContentTypeOptions = "nosniff";
        return PhysicalFile(videos.Film(owner, video), "video/mp4", $"wrapped-{year}.mp4", enableRangeProcessing: true);
    });

    private IActionResult WrappedAction(Func<Guid, bool, PlayVideos, PlayVideo[], IActionResult> answer)
    {
        if (Request.Query.Count > 0) return BadRequest();
        if (store.Lookup(Request.Headers["X-AI-Key"].ToString()) is not { } grant || ActiveOwner(grant.Owner) == null) return Unauthorized();
        if (!grant.Permissions.Wrapped) return StatusCode(403);
        var videos = HttpContext.RequestServices.GetRequiredService<PlayVideos>();
        // What cannot be read now is an error, so that the agent does not say that there is no video.
        try
        {
            var enabled = HttpContext.RequestServices.GetRequiredService<PlayStore>().Settings(grant.Owner)?.Enabled == true;
            return answer(grant.Owner, enabled, videos, enabled ? videos.List(grant.Owner) : []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return StatusCode(503); }
    }
}
