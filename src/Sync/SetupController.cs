using MediaBrowser.Common.Api;
using MediaBrowser.Controller;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI.Sync;

public sealed record SetupRequest(string? Name = null, string? Url = null, string? Own = null, string? Code = null,
    string? Service = null, string? Id = null, string? Secret = null, bool? On = null, bool Http = false,
    Guid[]? Users = null, Guid? User = null, string? Proposal = null, Guid? Link = null);

// The page of the dashboard. Secrets go in and none comes out. A pairing code carries none either.
[ApiController, Route("AI/Setup"), Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SetupController(IServiceProvider services, IServerApplicationHost host, IConfiguration settings, ITaskManager tasks,
    ILogger<SetupController> logger) : ControllerBase
{
    private SyncEngine Engine => services.GetRequiredService<SyncEngine>();
    private bool Refused => AccessStore.Owner(User) == null || Request.Query.Count > 0 || Request.Headers.ContainsKey("X-AI-Key");

    [HttpGet]
    public IActionResult Status()
    {
        if (Refused) return StatusCode(403);
        var store = Engine.Store;
        var file = store.Written();
        if (file == null || (file.Enabled && !file.Valid())) return Ok(new { Broken = true });
        var now = file.Providers ?? new();
        string? own = null;
        try { own = SyncSetup.Address(settings["PublishedServerUrl"]); }
        catch (SetupException) { }
        return Ok(new
        {
            Broken = false, store.Config.Enabled, file.Empty, Own = own, Key = ProviderHub.Vault() != null,
            Name = SyncPeer.ValidName(file.Name) ? file.Name : SyncSetup.Suggest(host.FriendlyName),
            Peers = (file.Peers ?? []).Where(p => p != null).Select(p => new { p.Name, p.Url, p.Match, Accounts = store.Using(p.Name) }).ToArray(),
            Plain = (file.Jellyfin ?? []).Where(s => s != null).Select(s => new { s.Name, s.Url, Accounts = store.Using(s.Name) }).ToArray(),
            Services = new
            {
                Trakt = new { Id = now.TraktId, Secret = !string.IsNullOrEmpty(now.TraktSecret), Ready = now.Enabled(1), Callback = "urn:ietf:wg:oauth:2.0:oob" },
                AniList = new { Id = now.AniListId, Secret = false, Ready = now.Enabled(2), Callback = "https://anilist.co/api/v2/oauth/pin" },
                MyAnimeList = new { Id = now.MalId, Secret = !string.IsNullOrEmpty(now.MalSecret), Ready = now.Enabled(4), Callback = now.MalRedirectUri ?? SyncSetup.MalCallback }
            }
        });
    }

    [HttpPost("{operation}"), RequestSizeLimit(65536)]
    public async Task<IActionResult> Change(string operation, [FromBody] SetupRequest request, CancellationToken ct)
    {
        if (Refused) return StatusCode(403);
        var setup = new SyncSetup(Engine.Store);
        var server = host.FriendlyName;
        try
        {
            switch (operation)
            {
                case "Look":
                    var file = Engine.Store.Written();
                    var found = await Engine.Look(SyncSetup.Address(request.Url, request.Http), ct);
                    if (found.Id == host.SystemId) throw new SetupException("Self");
                    var taken = (file?.Peers ?? []).Select(p => p.Name).Concat((file?.Jellyfin ?? []).Select(s => s.Name))
                        .Append(SyncPeer.ValidName(file?.Name ?? "") ? file!.Name : SyncSetup.Suggest(server));
                    return Ok(new { found.Url, found.State, found.Version, found.Plugin, found.Pairs, Name = SyncSetup.Suggest(found.Name, taken) });
                case "Check":
                    var state = await Engine.Check(request.Name ?? "", ct);
                    var (links, proposed) = state == "Ready" ? await Engine.Proposals(request.Name!, ct) : (null, []);
                    return Ok(new { State = state, Links = links, Proposed = proposed, Match = state == "Ready" && Engine.Store.Peer(request.Name!) is { Match: true } ? await Engine.Allows(request.Name!, ct) : null });
                case "Match" when request.On is { } match:
                    setup.Match(server, request.Name, match);
                    Engine.Rematch();
                    break;
                case "Add": return Ok(new { Code = setup.Add(server, request.Name, request.Url, request.Own, request.Http) });
                case "Renew":
                    // The connection stops until the new code is used, and an earlier version cannot use it.
                    if (Engine.Store.Written()?.Peers?.FirstOrDefault(p => p.Name == request.Name) is { } known
                        && await Engine.Look(known.Url.TrimEnd('/'), ct) is { Plugin: true, Pairs: false }) throw new SetupException("Old");
                    return Ok(new { Code = setup.Renew(server, request.Name, request.Own, request.Http) });
                case "Accept": return Ok(new { Name = await setup.Accept(server, request.Code, request.Http, (url, answer) => Engine.Join(url, answer, ct)) });
                case "AddPlain": setup.AddPlain(server, request.Name, request.Url); break;
                case "Move": setup.Move(server, request.Name, request.Url, request.Http); break;
                case "Remove":
                    setup.Remove(server, request.Name);
                    Engine.Withdraw(request.Name!);
                    break;
                case "People" when request.Name != null:
                    return Ok(Engine.People(request.Name).ToArray());
                case "Undo" when request is { User: not null, Link: not null }:
                    var (restored, left) = await Engine.Undo(request.User.Value, request.Link.Value, ct);
                    return Ok(new { Restored = restored, Left = left });
                case "Propose" when request is { Name: not null, Users: not null }: Engine.Propose(request.Name, request.Users); break;
                case "Weigh" when request is { Name: not null, User: not null }: return Ok(await Engine.Weigh(request.Name, request.Proposal, request.User.Value, ct));
                case "Bind" when request is { User: not null, Link: not null }: await Engine.Bind(request.User.Value, request.Link.Value, ct); break;
                case "Drop" when request is { User: not null, Link: not null }: await Engine.Drop(request.User.Value, request.Link.Value, ct); break;
                case "Rename": setup.Rename(server, request.Name); break;
                case "Service":
                    setup.Service(server, request.Service, request.Id, request.Secret);
                    // The table of anime is only downloaded when one of its services is configured.
                    if (request is { Service: not "Trakt", Id.Length: > 0 }) tasks.CancelIfRunningAndQueue<ListsTask>();
                    break;
                case "Turn" when request.On is { } on: setup.Turn(on); break;
                default: return BadRequest();
            }
            return NoContent();
        }
        catch (SetupException ex) { return Conflict(new { Error = ex.Message }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) 
        {
            logger.LogError("Personal Sync could not save sync.json ({Kind})", ex.GetType().Name);
            return Conflict(new { Error = "Disk" });
        }
    }
}
