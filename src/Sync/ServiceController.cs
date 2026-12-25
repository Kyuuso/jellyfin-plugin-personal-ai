using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PersonalAI.Sync;

public sealed record ServiceRequest(int Provider, string? Token = null, int Mask = 0, bool IncludeLinked = false,
    int Minutes = 15, Guid[]? Exclude = null, string? Kind = null, int Page = 1, Guid? Session = null);

[ApiController, Authorize, Route("AI/Sync/Services")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ServiceController(IServiceProvider services, ImportStore imports) : ControllerBase
{
    [HttpPost("{operation}"), RequestSizeLimit(16384)]
    public async Task<IActionResult> Manage(string operation, [FromBody] ServiceRequest request, CancellationToken ct)
    {
        var engine = services.GetRequiredService<SyncEngine>();
        if (Request.Query.Count > 0 || Request.Headers.ContainsKey("X-AI-Key") || !engine.Store.Config.Enabled ||
            AccessStore.Owner(User) is not { } id || (operation == "Disconnect" ? engine.Catalog.LocalOwner(id)
            : engine.Catalog.Owner(id)) is not { } user) return StatusCode(403);
        var hub = engine.Providers;
        var provider = request.Provider;
        if (provider is not (1 or 2 or 4)) return BadRequest();
        try
        {
            switch (operation)
            {
                case "Start" when provider == 4:
                    return Ok(hub.StartMal(id));
                case "Connect" when provider == 4 && request.Token is { Length: >= 8 and <= 8192 } callback:
                    await hub.ConnectMal(id, callback.Trim(), ct);
                    return NoContent();
                case "Start" when provider == 1:
                    return Ok(await hub.Start(id, ct));
                case "Poll" when provider == 1:
                    return Ok(new { Connected = await hub.Poll(id, ct) });
                case "Connect" when provider == 2 && request.Token is { Length: >= 8 and <= 8192 } token:
                    await hub.Connect(id, provider, new(token.Trim(), null, DateTimeOffset.MaxValue), ct);
                    return NoContent();
                case "Settings":
                    var excluded = request.Exclude ?? [];
                    var folders = engine.Catalog.Folders(user).Keys;
                    if (excluded.Except(folders).Any()) return BadRequest();
                    excluded = LinkRules.Keep(engine.Store.Read(id, a => a.Providers
                        .Find(p => p.Provider == provider && p.Authorization == request.Session)?.Exclude), excluded, folders);
                    if (excluded.Length > LinkRules.MaxExcluded) return BadRequest();
                    if (request.Mask != 0) engine.Catalog.Prepare(user, false);
                    var revisions = request.Mask != 0 && request.IncludeLinked
                        ? await engine.ProviderBaseline(user, ct) : null;
                    engine.Catalog.Learn(user, excluded);
                    lock (imports.Gate(id)) hub.Configure(id, provider, request.Session, request.Mask, request.IncludeLinked, request.Minutes, excluded, revisions);
                    if (request.Mask != 0) engine.Catalog.Prepare(user, false);
                    return NoContent();
                case "Disconnect":
                    return Ok(new { Revoked = await hub.Remove(id, provider, request.Session) });
                case "Import" when request.Kind is "Watched" or "Ratings" && request.Page is >= 1 and <= 10000:
                    var connection = engine.Store.Read(id, a => a.Providers.Single(p => p.Provider == provider && p.Authorization == request.Session));
                    var entries = await hub.Read(id, provider, request.Session, request.Kind, request.Page, ct);
                    lock (imports.Gate(id))
                    {
                        var current = engine.Store.Read(id, a => a.Providers.SingleOrDefault(p => p.Authorization == connection.Authorization));
                        if (engine.Catalog.Owner(id) is not { } active || current == null)
                            return StatusCode(403);
                        if (imports.List(id).Count(b => b.Status is "Pending" or "Applying" or "Undoing") >= 10)
                            return StatusCode(429);
                        var (rows, skipped) = engine.Catalog.Review(active, entries, current.Exclude);
                        var name = provider switch { 1 => "Trakt", 2 => "AniList", _ => "MyAnimeList" };
                        Guid? batch = rows.Length > 0 ? Guid.NewGuid() : null;
                        if (batch.HasValue)
                            imports.Save(id, new(batch.Value, Guid.Empty, name, name + " · " + connection.Name,
                                DateTimeOffset.UtcNow, skipped, rows, ServiceAccount: connection.Owner));
                        return Ok(new { Id = batch, Matched = rows.Length, Skipped = skipped, Received = entries.Length });
                    }
                default: return BadRequest();
            }
        }
        catch (HttpRequestException e) when ((int?)e.StatusCode == 429) { return StatusCode(429); }
        catch (InvalidOperationException e) when (e.Message == ProviderHub.OtherAccount) { return StatusCode(422); }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or HttpRequestException
            or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException
            or KeyNotFoundException or FormatException or TaskCanceledException)
        {
            return Conflict("Service unavailable or authorization expired.");
        }
        // The connection may have been removed from another page. Do not leave behind the history read for it.
        finally { if (operation == "Settings") engine.Store.Tidy(id); }
    }
}
