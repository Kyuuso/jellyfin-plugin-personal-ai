using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// Where another server answers to a code. Without the code it says nothing, not even whether there is one.
[ApiController, Route("AI/Pair"), AllowAnonymous]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PairController(IServiceProvider services) : ControllerBase
{
    // Earlier versions do not have it, and their codes carried the key.
    [HttpGet]
    public IActionResult Known() => NoContent();

    [HttpPost, RequestSizeLimit(2048)]
    public IActionResult Join([FromBody] PairRequest request)
    {
        if (Request.Query.Count > 0 || Request.Headers.ContainsKey("X-AI-Key")) return Unauthorized();
        try { return Ok(new PairRequest(Proof: new SyncSetup(services.GetRequiredService<SyncEngine>().Store).Join(request))); }
        catch (SetupException) { return Unauthorized(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return StatusCode(503); }
    }
}
