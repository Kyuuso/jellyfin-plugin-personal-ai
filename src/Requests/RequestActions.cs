using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PersonalAI;

public sealed partial class PersonalAIController
{
    [AllowAnonymous, HttpPost("Availability"), RequestSizeLimit(8192)]
    public async Task<IActionResult> Availability([FromBody] SeerrInput input)
    {
        if (Request.Query.Count > 0) return BadRequest();
        if (store.Lookup(Request.Headers["X-AI-Key"].ToString()) is not { } grant || ActiveOwner(grant.Owner) == null)
            return Unauthorized();
        if (!grant.Permissions.Availability) return StatusCode(403);
        try
        {
            var engine = HttpContext.RequestServices.GetRequiredService<Sync.SyncEngine>();
            var result = await engine.Availability(grant.Owner, AvailabilityQuery.From(input), HttpContext.RequestAborted);
            if (ActiveOwner(grant.Owner) == null || !store.List(grant.Owner).Any(k => k.Id == grant.Info.Id)) return StatusCode(403);
            return Ok(result);
        }
        catch (SeerrFault f) { return StatusCode(f.Status, new { Status = f.Code }); }
    }

    [AllowAnonymous, HttpPost("Requests/Search"), RequestSizeLimit(4096)]
    public Task<IActionResult> SearchRequests([FromBody] SeerrInput input) => RequestAction("Search", input);

    [AllowAnonymous, HttpPost("Requests/Propose"), RequestSizeLimit(4096)]
    public Task<IActionResult> ProposeRequest([FromBody] SeerrInput input) => RequestAction("Propose", input);

    [AllowAnonymous, HttpPost("Requests/Send"), RequestSizeLimit(4096)]
    public Task<IActionResult> SendRequest([FromBody] SeerrInput input) => RequestAction("Send", input);

    private async Task<IActionResult> RequestAction(string action, SeerrInput input)
    {
        if (Request.Query.Count > 0) return BadRequest();
        if (store.Lookup(Request.Headers["X-AI-Key"].ToString()) is not { } grant || ActiveOwner(grant.Owner) == null)
            return Unauthorized();
        try
        {
            return Ok(await seerr.Act(grant, action, input, () => ActiveOwner(grant.Owner) != null, HttpContext.RequestAborted));
        }
        catch (SeerrFault f) { return StatusCode(f.Status, new { Status = f.Code }); }
    }

    [AllowAnonymous, HttpGet("Requests/Quota")]
    public async Task<IActionResult> RequestQuota()
    {
        if (Request.Query.Count > 0) return BadRequest();
        Guid owner;
        var agent = Request.Headers.ContainsKey("X-AI-Key");
        var key = Request.Headers["X-AI-Key"].ToString();
        if (agent)
        {
            if (store.Lookup(key) is not { } grant) return Unauthorized();
            if (!grant.Permissions.CanRequest) return StatusCode(403);
            owner = grant.Owner;
        }
        else if (SessionOwner() is { } session) owner = session.Id;
        else return Unauthorized();
        bool Active() => ActiveOwner(owner) != null && (!agent || store.Lookup(key)?.Owner == owner);
        try { return Ok(await seerr.Quota(owner, Active, HttpContext.RequestAborted)); }
        catch (SeerrFault f) { return StatusCode(f.Status, new { Status = f.Code }); }
    }

    [AllowAnonymous, HttpGet("Requests/Status")]
    public async Task<IActionResult> RequestStatus()
    {
        if (Request.Query.Count > 0) return BadRequest();
        if (store.Lookup(Request.Headers["X-AI-Key"].ToString()) is not { } grant || ActiveOwner(grant.Owner) == null)
            return Unauthorized();
        try { return Ok(new { Items = await seerr.Track(grant, () => ActiveOwner(grant.Owner) != null, HttpContext.RequestAborted) }); }
        catch (SeerrFault f) { return StatusCode(f.Status, new { Status = f.Code }); }
    }

    [Authorize, HttpGet("Requests")]
    public async Task<IActionResult> ListRequests()
    {
        if (SessionOwner() is not { } owner) return StatusCode(403);
        return Ok(new { seerr.Enabled, Items = await seerr.List(owner.Id, HttpContext.RequestAborted) });
    }

    [Authorize, HttpPost("Requests/{id:guid}/Confirm")]
    public Task<IActionResult> ConfirmRequest(Guid id) => ReviewRequest(id, true);

    [Authorize, HttpPost("Requests/{id:guid}/ConfirmAnyway"), RequestSizeLimit(1024)]
    public Task<IActionResult> ConfirmAnyway(Guid id, [FromBody] AvailabilityApproval approval) =>
        ReviewRequest(id, true, approval.Review);

    [Authorize, HttpPost("Requests/{id:guid}/Reject")]
    public Task<IActionResult> RejectRequest(Guid id) => ReviewRequest(id, false);

    [Authorize, HttpPost("Requests/Hide"), RequestSizeLimit(8192)]
    public async Task<IActionResult> HideRequests([FromBody] HiddenRequests input)
    {
        if (SessionOwner() is not { } owner) return StatusCode(403);
        if (input.Ids is not { Length: > 0 and <= 100 }) return BadRequest();
        await seerr.Hide(owner.Id, input.Ids, input.Hidden, HttpContext.RequestAborted);
        return NoContent();
    }

    private async Task<IActionResult> ReviewRequest(Guid id, bool confirm, string? review = null)
    {
        if (SessionOwner() is not { } owner) return StatusCode(403);
        try
        {
            return Ok(await seerr.Review(owner.Id, id, confirm, () => ActiveOwner(owner.Id) != null, HttpContext.RequestAborted, review));
        }
        catch (SeerrFault f) { return StatusCode(f.Status, new { Status = f.Code }); }
    }
}
