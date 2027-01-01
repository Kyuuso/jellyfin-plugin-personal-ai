using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PersonalAI.Sync;

public sealed record LinkRequest(string? Peer = null, string? Code = null, string? Mode = null,
    Guid? Id = null, Guid? Item = null, Guid? Choice = null, string? Version = null, LinkRules? Rules = null);

[ApiController, Route("AI/Sync")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SyncController(IServiceProvider services) : ControllerBase
{
    private SyncEngine Engine => services.GetRequiredService<SyncEngine>();

    [Authorize, HttpGet]
    public IActionResult Status()
    {
        if (AccessStore.Owner(User) is not { } id || Request.Query.Count > 0 || Request.Headers.ContainsKey("X-AI-Key"))
            return StatusCode(403);
        if (!Engine.Store.Config.Enabled) return Ok(new { Enabled = false, Administrator = User.IsInRole("Administrator") });
        if (Engine.Store.Unavailable(id)) return Ok(new { Enabled = false, RecoveryRequired = true });
        var config = Engine.Store.Config;
        // An account that can no longer take part still sees its connections, to be able to withdraw them.
        if (Engine.Catalog.Owner(id) is not { } user)
            return Engine.Store.Read(id, a => Ok(new
            {
                config.Enabled, config.Name, Restricted = true, Services = Engine.Providers.Status(a), Jellyfin = Engine.Compat.Status(a),
                Links = a.Links.Select(l => new { l.Id, l.Peer }).ToArray()
            }));
        return Engine.Store.Read(id, a => Ok(new
        {
            config.Enabled, config.Name, Peers = config.Peers!.Select(p => p.Name).ToArray(),
            Administrator = User.IsInRole("Administrator"), Services = Engine.Providers.Status(a), Jellyfin = Engine.Compat.Status(a),
            Folders = Engine.Catalog.Folders(user).Select(f => new { Id = f.Key, Name = f.Value }).ToArray(),
            Links = a.Links.Select(l => new { l.Id, l.Peer, l.Start, Rules = l.Policy, l.Auto, l.Admin }).ToArray(),
            Match = new
            {
                Trakt = a.Identity?.Name, Only = a.Trakt != null && a.Identity == a.Trakt, Ready = Engine.Providers.Identifies,
                Peers = config.Peers!.Where(p => p.Match).Select(p => new { p.Name, State = a.Links.Any(l => l.Peer == p.Name) ? "Linked"
                    : a.Declined.Contains(p.Name) ? "Refused" : a.Identity == null ? null : Engine.Matching(id, p.Name) }).ToArray()
            },
            Refused = a.Declined.Where(n => config.Peers!.Any(p => p.Name == n && !p.Match) && a.Links.All(l => l.Peer != n)).ToArray(),
            Claims = a.Invites.Where(i => !i.Approved && i.Claimant != null && i.Expires > DateTimeOffset.UtcNow)
                .Select(i => new { Id = i.Link, i.Peer, i.Claimant, i.Mode, i.Expires }).ToArray(),
            Waiting = a.Drafts.Where(d => d.Awaiting && d.Expires > DateTimeOffset.UtcNow)
                .Select(d => new { d.Id, d.Peer, d.Mode, d.Expires }).ToArray(),
            Reviewed = a.Drafts.Where(d => !d.Awaiting && d.Prepared == null && d.Expires > DateTimeOffset.UtcNow)
                .Select(d => new { d.Id, d.Peer, d.Mode, d.Expires }).ToArray(),
            Activating = a.Drafts.Where(d => d.Prepared != null).Select(d => new { d.Id, d.Peer, d.Expires }).ToArray(),
            a.LastSync, a.Offline, Pending = a.Pending.Length,
            Conflicts = a.Conflicts.Where(c => Engine.Catalog.CanSee(user, c.Item)).Select(c => new { c.Item, c.Title, c.Version, c.Local,
                Options = c.Choices().Select(o => new { o.Id, o.Position, o.Played, o.At, Cleared = o.ValidClear() }).ToArray() }).ToArray()
        }));
    }

    [Authorize, HttpPost("{actionName}"), RequestSizeLimit(8192)]
    public async Task<IActionResult> Manage(string actionName, [FromBody] LinkRequest request, CancellationToken ct)
    {
        if (Request.Query.Count > 0 || Request.Headers.ContainsKey("X-AI-Key") || !Engine.Store.Config.Enabled
            || AccessStore.Owner(User) is not { } id
            || (actionName == "Unlink" ? Engine.Catalog.LocalOwner(id) : Engine.Catalog.Owner(id)) is not { } user) return StatusCode(403);
        try
        {
            var rules = request.Rules ?? new LinkRules();
            if (!rules.Valid() || (rules.Exclude is { Length: > 0 } excluded &&
                excluded.Except(Engine.Catalog.Folders(user).Keys).Any())) return BadRequest();
            switch (actionName)
            {
                case "Invite" when request is { Peer: not null, Mode: not null }:
                    return Ok(Engine.Invite(user, request.Peer, request.Mode, rules));
                case "Preview" when request is { Peer: not null, Code: not null, Mode: "Merge" or "Future" }:
                    return Ok(await Engine.Preview(user, request.Peer, request.Code, request.Mode, rules, ct));
                case "Approve" or "Decline" when request.Id.HasValue:
                    Engine.Approve(id, request.Id.Value, actionName == "Approve");
                    return NoContent();
                case "Review" when request.Id.HasValue:
                    return Ok(await Engine.Review(user, request.Id.Value, ct));
                case "Rules" when request.Id.HasValue && request.Rules != null:
                    var saved = Engine.Store.Read(id, a => a.Links.Find(l => l.Id == request.Id)?.Policy);
                    Engine.Configure(user, request.Id.Value,
                        rules.Remember(saved) with { Exclude = LinkRules.Keep(saved?.Exclude, rules.Exclude, Engine.Catalog.Folders(user).Keys) });
                    return NoContent();
                case "Confirm" when request.Id.HasValue:
                    await Engine.Confirm(user, request.Id.Value, ct);
                    return NoContent();
                case "Rematch" when request.Peer != null:
                    Engine.Accept(id, request.Peer);
                    return NoContent();
                case "Unlink" when request.Id.HasValue:
                    Engine.Decline(user.Id, request.Id.Value);
                    await Engine.Disconnect(user.Id, request.Id.Value, ct);
                    return NoContent();
                case "Now":
                    if (!Engine.Manual.TryStart(id))
                    {
                        Response.Headers.RetryAfter = "3";
                        return StatusCode(429);
                    }
                    return Ok(await Engine.Refresh(user, ct, true));
                case "Resolve" when request.Item.HasValue && request.Choice.HasValue && request.Version != null:
                    return await Engine.Resolve(user, request.Item.Value, request.Choice.Value, request.Version, ct)
                        ? NoContent() : Conflict();
                default: return BadRequest();
            }
        }
        catch (InvalidOperationException) { return Conflict("The proposed link is unavailable, expired or changed."); }
        // A rejected request must not leave behind the history that it had read.
        finally { if (actionName is "Preview" or "Invite") Engine.Store.Tidy(id); }
    }

    [AllowAnonymous, HttpPost("Peer/{operation}"), RequestSizeLimit(PeerChannel.MaxEnvelope)]
    public async Task<IActionResult> Bridge(string operation, CancellationToken ct)
    {
        var peer = Request.Headers["X-Sync-Peer"].ToString();
        if (!Engine.Store.Config.Enabled || Request.Query.Count != 0 || Request.Headers.ContainsKey("X-AI-Key")
            || Request.Headers.ContainsKey("X-Sync-Key") || !Engine.Channels.TryGetValue(peer, out var channel)
            || !Guid.TryParseExact(Request.Headers["X-Sync-Session"].ToString(), "N", out var session)) return Unauthorized();
        var current = channel.Session;
        if (session != current)
        {
            Response.Headers["X-Sync-Session"] = current.ToString("N");
            return StatusCode(428);
        }
        var large = PeerChannel.Large(operation);
        if (!large && operation is not ("Read" or "Match" or "Offers" or "Take" or "Availability" or "Claim" or "Offer" or "Linked" or "Cancel" or "Remove")) return BadRequest();
        if (large && !channel.Proven(operation, session, Request.Headers["X-Sync-Proof"].ToString())) return Unauthorized();
        var limit = large ? PeerChannel.MaxEnvelope : PeerChannel.MaxSmall;
        if (Request.ContentLength > limit) return StatusCode(413);
        var feature = HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (feature is { IsReadOnly: false }) feature.MaxRequestBodySize = limit;
        var result = await channel.Handle(operation, session, Request.Body,
            wire => Engine.Receive(peer, operation, wire, ct), Engine.WarnPeerFailure, ct);
        if (result.Status == 429) Response.Headers.RetryAfter = "3";
        if (result.Status == 428) Response.Headers["X-Sync-Session"] = channel.Session.ToString("N");
        return result.Packet == null ? StatusCode(result.Status) : Content(JsonSerializer.Serialize(result.Packet), "application/json");
    }
}
