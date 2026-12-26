using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.PersonalAI;

internal sealed record SeerrItem(Guid Id, string Agent, DateTimeOffset Created, string Status, SeerrMatch Media, int? SeerrId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Hidden = false);
internal sealed record SeerrEntry(Guid KeyId, int Account, string Endpoint, SeerrItem Item, DateTimeOffset? SubmittedAt = null,
    bool Direct = false);

public sealed class SeerrHub : IDisposable
{
    private readonly string _root;
    private readonly AccessStore _keys;
    private readonly SeerrApi? _api;
    private readonly Func<Guid, SeerrMatch, CancellationToken, Task<AvailabilityReport>>? _availability;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();
    internal bool Enabled => _api != null;

    internal SeerrHub(string root, AccessStore keys, string? url, string? key, HttpMessageHandler? handler = null, bool allowHttp = false,
        Func<Guid, SeerrMatch, CancellationToken, Task<AvailabilityReport>>? availability = null)
    {
        _root = root;
        _keys = keys;
        _availability = availability;
        if (Uri.TryCreate(url?.TrimEnd('/') + "/api/v1/", UriKind.Absolute, out var uri)
            && (uri.Scheme == "https" || allowHttp && uri.Scheme == "http")
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            && !string.IsNullOrWhiteSpace(key) && !key.Any(char.IsControl))
            _api = new(uri, key, handler);
    }

    private string FileName(Guid owner) => Path.Combine(_root, $"{owner:N}.json");
    private SemaphoreSlim Gate(Guid owner) => _gates.GetOrAdd(owner, _ => new(1, 1));
    private List<SeerrEntry> Read(Guid owner)
    {
        var path = FileName(owner);
        if (!File.Exists(path)) return [];
        List<SeerrEntry>? items;
        try { items = JsonSerializer.Deserialize<List<SeerrEntry>>(File.ReadAllBytes(path)); }
        catch (JsonException) { items = null; }
        if (items == null || items.Any(e => e?.Item?.Media == null))
        {
            // Keep it for the administrator. The user could not do anything about it and must still be able to make requests.
            File.Move(path, path + ".damaged", overwrite: true);
            return [];
        }
        var keys = _keys.List(owner).ToDictionary(k => k.Id, k => k.Permissions);
        for (int i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            if (entry.Item.Status != "Pending") continue;
            if (!keys.TryGetValue(entry.KeyId, out var scope) || !(entry.Direct ? scope.SendRequests : scope.ProposeRequests))
                items[i] = entry with { Item = entry.Item with { Status = "Revoked" } };
            else if (entry.Item.Created < DateTimeOffset.UtcNow.AddDays(-7))
                items[i] = entry with { Item = entry.Item with { Status = "Expired" } };
        }
        return items;
    }

    private void Save(Guid owner, List<SeerrEntry> entries, SeerrEntry entry)
    {
        entries.RemoveAll(e => e.Item.Id == entry.Item.Id);
        entries.Insert(0, entry);
        var closed = 0;
        var keep = entries.Where(e => e.Item.Status is "Pending" or "Uncertain" || ++closed <= 30).ToArray();
        Directory.CreateDirectory(_root);
        SafeFile.Write(FileName(owner), JsonSerializer.SerializeToUtf8Bytes(keep));
    }

    internal async Task<SeerrItem[]> List(Guid owner, CancellationToken token)
    {
        var gate = Gate(owner);
        await gate.WaitAsync(token);
        try { return Read(owner).Select(e => e.Item).ToArray(); }
        finally { gate.Release(); }
    }

    // Only out of sight: it still counts to avoid asking twice. What waits for an answer has to be answered instead.
    internal async Task Hide(Guid owner, Guid[] ids, bool hidden, CancellationToken token)
    {
        var gate = Gate(owner);
        await gate.WaitAsync(token);
        try
        {
            var entries = Read(owner);
            var chosen = entries.Where(e => ids.Contains(e.Item.Id) && e.Item.Hidden != hidden
                && e.Item.Status is not ("Pending" or "Uncertain")).ToArray();
            if (chosen.Length == 0) return;
            SafeFile.Write(FileName(owner), JsonSerializer.SerializeToUtf8Bytes(entries.Select(e =>
                chosen.Contains(e) ? e with { Item = e.Item with { Hidden = hidden } } : e)));
        }
        finally { gate.Release(); }
    }

    internal Guid[] Owners() => SafeFile.Owners(_root);

    internal async Task Erase(Guid owner)
    {
        var gate = Gate(owner);
        await gate.WaitAsync();
        try { foreach (var path in new[] { FileName(owner), FileName(owner) + ".damaged" }) SafeFile.Erase(path); }
        finally { gate.Release(); }
    }

    private void Check(Guid owner, Guid key, Func<bool> active)
    {
        if (!active() || !_keys.List(owner).Any(k => k.Id == key)) throw new SeerrFault(403, "Revoked");
    }

    private static bool Overlaps(SeerrMatch a, SeerrMatch b) => a.Type == b.Type && a.Tmdb == b.Tmdb
        && (a.Type == "Movie" || a.Seasons.Intersect(b.Seasons).Any());

    internal async Task<SeerrQuota> Quota(Guid owner, Func<bool> active, CancellationToken token)
    {
        if (_api == null) throw new SeerrFault(503, "Disabled");
        var gate = Gate(owner);
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(5), token)) throw new SeerrFault(429, "Busy");
        try
        {
            if (!active()) throw new SeerrFault(403, "Forbidden");
            var quota = await _api.Quota(await _api.Identify(owner, token), token);
            if (!active()) throw new SeerrFault(403, "Revoked");
            return quota;
        }
        finally { gate.Release(); }
    }

    // What Seerr received has the status it gives now. The rest keeps the one it has here.
    internal async Task<SeerrItem[]> Track(Grant grant, Func<bool> active, CancellationToken token)
    {
        if (_api == null) throw new SeerrFault(503, "Disabled");
        if (!grant.Permissions.TrackRequests) throw new SeerrFault(403, "Forbidden");
        var owner = grant.Owner;
        var gate = Gate(owner);
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(5), token)) throw new SeerrFault(429, "Busy");
        try
        {
            Check(owner, grant.Info.Id, active);
            var user = await _api.Identify(owner, token);
            var progress = await _api.Progress(user, token);
            Check(owner, grant.Info.Id, active);
            return Read(owner).Select(e => e.Item with
            {
                Hidden = false,
                Status = e.Item.SeerrId is { } id && e.Account == user && e.Endpoint == _api.Endpoint ? progress(id) : e.Item.Status
            }).ToArray();
        }
        finally { gate.Release(); }
    }

    internal async Task<SeerrResult> Act(Grant grant, string action, SeerrInput input, Func<bool> active, CancellationToken token)
    {
        if (_api == null) throw new SeerrFault(503, "Disabled");
        if (!(action switch
        {
            "Search" => grant.Permissions.CanRequest,
            "Propose" => grant.Permissions.ProposeRequests,
            "Send" => grant.Permissions.SendRequests,
            _ => false
        })) throw new SeerrFault(403, "Forbidden");
        var query = input.Parse();
        var owner = grant.Owner;
        var gate = Gate(owner);
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(5), token)) throw new SeerrFault(429, "Busy");
        try
        {
            Check(owner, grant.Info.Id, active);
            var user = await _api.Identify(owner, token);
            var result = await _api.Resolve(query, user, token);
            Check(owner, grant.Info.Id, active);
            if (result.Status != "Matched" || result.Match is not { } media) return result;
            if (action == "Search")
            {
                if (!grant.Permissions.Availability || _availability == null) return result;
                var report = await _availability(owner, media, token);
                Check(owner, grant.Info.Id, active);
                return result with { Availability = report };
            }
            var entries = Read(owner);
            var now = DateTimeOffset.UtcNow;
            if (entries.Any(e => e.Account == user && e.Endpoint == _api.Endpoint && Overlaps(e.Item.Media, media)
                && (e.Item.Status is "Pending" or "Uncertain" || e.Item.Status == "Submitted"
                    && (e.SubmittedAt ?? e.Item.Created) > now.AddHours(-1))))
                return new("Duplicate", media);
            if (entries.Count(e => e.Item.Status is "Pending" or "Uncertain") >= 10)
                throw new SeerrFault(429, "ReviewRequired");
            var entry = new SeerrEntry(grant.Info.Id, user, _api.Endpoint, new(Guid.NewGuid(), grant.Info.Name, now, "Pending", media),
                Direct: action == "Send");
            return await Submit(owner, entries, entry, active, token, grant, null);
        }
        finally { gate.Release(); }
    }

    internal async Task<SeerrResult> Review(Guid owner, Guid id, bool confirm, Func<bool> active, CancellationToken token,
        string? review = null)
    {
        var gate = Gate(owner);
        await gate.WaitAsync(token);
        try
        {
            var entries = Read(owner);
            var entry = entries.SingleOrDefault(e => e.Item.Id == id) ?? throw new SeerrFault(404, "NotFound");
            if (!active()) throw new SeerrFault(403, "Forbidden");
            if (!confirm && entry.Item.Status is "Pending" or "Uncertain")
                return Finish(owner, entries, entry, entry.Item.Status == "Pending" ? "Rejected" : "Dismissed");
            if (entry.Item.Status == "Revoked") throw new SeerrFault(403, "Revoked");
            if (entry.Item.Status != "Pending") throw new SeerrFault(409, "NotPending");
            if (_api == null) throw new SeerrFault(503, "Disabled");
            if (entry.Endpoint != _api.Endpoint || await _api.Identify(owner, token) != entry.Account)
                throw new SeerrFault(409, "IdentityMismatch");
            var media = entry.Item.Media;
            var result = await _api.Resolve(media.AsInput().Parse(), entry.Account, token);
            if (result.Status != "Matched") return Finish(owner, entries, entry, result.Status);
            return await Submit(owner, entries, entry with { Item = entry.Item with { Media = result.Match! } },
                active, token, null, review);
        }
        finally { gate.Release(); }
    }

    private async Task<SeerrResult> Submit(Guid owner, List<SeerrEntry> entries, SeerrEntry entry, Func<bool> active,
        CancellationToken token, Grant? agent, string? review)
    {
        var availability = _availability == null ? null : await _availability(owner, entry.Item.Media, token);
        var quota = await _api!.Quota(entry.Account, token);
        Check(owner, entry.KeyId, active);
        if (quota.Check(entry.Item.Media) is { } blocked) return blocked;
        token.ThrowIfCancellationRequested();
        if (availability != null && availability.Status != "NotFound")
        {
            var stamp = availability.Stamp(entry.Item.Id);
            if (agent != null)
            {
                Save(owner, entries, entry);
                return agent.Permissions.Availability
                    ? new(availability.Status, Item: entry.Item, Availability: availability)
                    : new("ReviewRequired", Item: entry.Item);
            }
            if (review != stamp)
                return new(availability.Status, Item: entry.Item, Availability: availability, Review: stamp);
        }
        if (agent != null && !entry.Direct)
        {
            Save(owner, entries, entry);
            return new("Pending", Item: entry.Item);
        }
        // Persist before the POST. A crash or lost response must never trigger a blind retry.
        entry = entry with { Item = entry.Item with { Status = "Uncertain" } };
        Save(owner, entries, entry);
        try
        {
            // Once saved, closing the page must not cut the request. HttpClient limits its duration.
            var id = await _api.Submit(entry.Item.Media, entry.Account, CancellationToken.None);
            return Finish(owner, entries, entry with { SubmittedAt = DateTimeOffset.UtcNow }, "Submitted", id);
        }
        catch (SeerrFault f) when (f.Status < 500)
        {
            if (agent == null && f.Status == 403)
            {
                // Another client may have used the last slot between our check and the POST.
                try
                {
                    if ((await _api.Quota(entry.Account, CancellationToken.None)).Check(entry.Item.Media) is { } exhausted)
                    {
                        Finish(owner, entries, entry, "Pending");
                        return exhausted;
                    }
                }
                catch (SeerrFault) { /* The POST was refused even if the quota lookup failed. */ }
            }
            // A rate limit is temporary, and the request was not created. The owner can confirm it again.
            Finish(owner, entries, entry, agent == null && f.Status == 429 ? "Pending" : f.Code);
            throw;
        }
        catch (SeerrFault) { return new("Uncertain", Item: entry.Item); }
    }

    private SeerrResult Finish(Guid owner, List<SeerrEntry> entries, SeerrEntry entry, string status, int? id = null)
    {
        var item = entry.Item with { Status = status, SeerrId = id };
        Save(owner, entries, entry with { Item = item });
        return new(status, Item: item);
    }

    public void Dispose() => _api?.Dispose();
}
