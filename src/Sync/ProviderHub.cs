using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed class ProviderHub : IDisposable
{
    private readonly SyncStore _store;
    private readonly HttpClient _client;
    private readonly ProviderApi _api;
    private readonly ProviderOptions _options;
    private readonly ProviderVault? _vault;
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly ConcurrentDictionary<Guid, (DeviceTicket Ticket, DateTimeOffset Next)> _pending = new();

    public ProviderHub(SyncStore store) : this(store, new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024 }, Vault()) { }

    internal ProviderHub(SyncStore store, HttpClient http, ProviderVault? vault)
    {
        _store = store;
        _client = http;
        _options = store.Config.Providers ?? new();
        _vault = vault;
        _api = new(http, _options);
    }

    internal static ProviderVault? Vault()
    {
        var key = new byte[32];
        var value = Environment.GetEnvironmentVariable("JELLYFIN_PERSONAL_SYNC_KEY");
        return value != null && Convert.TryFromBase64String(value, key, out int size) && size == 32
            ? new ProviderVault(key) : null;
    }

    public void Dispose()
    {
        _client.Dispose();
        foreach (var gate in _locks) gate.Dispose();
    }

    private readonly MalAuth _mal = new();
    internal object StartMal(Guid owner) => Ready(4) ? _mal.Start(owner, _options) : throw new InvalidOperationException();
    internal async Task ConnectMal(Guid owner, string callback, CancellationToken ct)
    {
        if (!Ready(4)) throw new InvalidOperationException();
        var ticket = _mal.Complete(owner, _options, callback);
        await Connect(owner, 4, await _api.MalToken(ticket.Code, ticket.Verifier, null, ct), ct);
    }

    internal bool Ready(int provider) => _vault != null && _options.Enabled(provider);
    private SemaphoreSlim Gate(Guid owner) => _locks[owner.GetHashCode() & 63];
    internal object Status(SyncAccount a) => new
    {
        Mal = Ready(4), Trakt = Ready(1), AniList = Ready(2) ? _options.AniListId : null,
        Connections = a.Providers.Select(p => new
        {
            p.Provider, Session = p.Authorization, p.Name, p.Mask, p.IncludeLinked, p.Minutes, p.Exclude, p.Error, Ready = Ready(p.Provider),
            Confirmed = p.Deliveries.Count(d => d.Value.State == "Confirmed"),
            Uncertain = p.Deliveries.Count(d => d.Value.State == "Uncertain"),
            Skipped = p.Deliveries.Count(d => d.Value.State == "Skipped")
        }).ToArray()
    };

    internal async Task<object> Start(Guid owner, CancellationToken ct)
    {
        if (!Ready(1)) throw new InvalidOperationException();
        foreach (var (id, info) in _pending)
            if (info.Ticket.Expires <= DateTimeOffset.UtcNow) _pending.TryRemove(id, out _);
        var ticket = await _api.Start(ct);
        _pending[owner] = (ticket, DateTimeOffset.UtcNow.AddSeconds(ticket.Interval));
        return new { ticket.UserCode, ticket.Url, ticket.Expires, ticket.Interval };
    }

    internal async Task<bool> Poll(Guid owner, CancellationToken ct)
    {
        if (!_pending.TryGetValue(owner, out var item) || item.Ticket.Expires <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException();
        if (item.Next > DateTimeOffset.UtcNow || !_pending.TryUpdate(owner,
            (item.Ticket, DateTimeOffset.UtcNow.AddSeconds(item.Ticket.Interval)), item)) return false;
        var token = await _api.Poll(item.Ticket, ct);
        if (token == null) return false;
        if (!_pending.TryGetValue(owner, out var now) || item.Ticket != now.Ticket ||
            !_pending.TryRemove(new(owner, now))) throw new InvalidOperationException();
        await Connect(owner, 1, token, ct);
        return true;
    }

    internal async Task Connect(Guid owner, int provider, ProviderToken token, CancellationToken ct)
    {
        if (!Ready(provider) || token.Access.Length is < 8 or > 8192 || token.Access.Any(char.IsWhiteSpace))
            throw new InvalidOperationException();
        var profile = await _api.Identify(provider, token, ct);
        if (string.IsNullOrWhiteSpace(profile.Name) || string.IsNullOrWhiteSpace(profile.Id)) throw new InvalidDataException();
        _store.Update(owner, a =>
        {
            if (a.Providers.Any(p => p.Provider == provider))
                throw new InvalidOperationException();
            a.Providers.Add(new() { Provider = provider, Account = profile.Id, Name = profile.Name,
                Encrypted = _vault!.Lock(owner, provider, token) });
            a.PolicyRevision++;
            return true;
        });
    }

    internal void Configure(Guid owner, int provider, Guid? session, int mask, bool includeLinked, int minutes, Guid[] excluded,
        Dictionary<Guid, long>? revisions = null)
    {
        if (!Ready(provider) || (mask & ~ProviderFlow.Supported(provider)) != 0 ||
            minutes is not (0 or 1 or 15 or 60 or 1440)) throw new InvalidOperationException();
        _store.Update(owner, a =>
        {
            var connection = a.Providers.Single(p => p.Provider == provider && p.Authorization == session);
            if (connection.IncludeLinked && !includeLinked) connection.Id = Guid.NewGuid();
            if (connection.Mask != mask || connection.IncludeLinked != includeLinked || !connection.Exclude.SequenceEqual(excluded))
            {
                connection.Starts = includeLinked && mask != 0 && revisions != null ? new(revisions) : [];
                connection.Starts[a.Node] = a.Revision;
            }
            connection.Mask = mask;
            connection.IncludeLinked = includeLinked;
            connection.Minutes = minutes;
            connection.Exclude = excluded;
            connection.Next = default;
            a.PolicyRevision++;
            return true;
        });
    }

    internal async Task<bool> Remove(Guid owner, int provider, Guid? session, CancellationToken ct)
    {
        await Gate(owner).WaitAsync(ct);
        try
        {
            var removed = _store.Update(owner, a =>
            {
                var old = a.Providers.Single(p => p.Provider == provider && p.Authorization == session);
                if (!a.PastDeliveries.TryGetValue(provider, out var log)) a.PastDeliveries[provider] = log = new();
                log.Remember(old);
                a.Providers.Remove(old);
                a.PolicyRevision++;
                return old;
            });
            _store.Cleanup(owner);
            if (provider != 1 || !Ready(provider)) return false;
            try { await _api.Revoke(_vault!.Unlock(owner, provider, removed.Encrypted), ct); return true; }
            catch (Exception) when (!ct.IsCancellationRequested) { return false; }
        }
        finally { Gate(owner).Release(); }
    }

    private async Task<ProviderToken> Token(Guid owner, ProviderAccount p, CancellationToken ct)
    {
        if (!Ready(p.Provider)) throw new InvalidOperationException();
        var token = _vault!.Unlock(owner, p.Provider, p.Encrypted);
        if (p.Provider is not (1 or 4) || token.Expires > DateTimeOffset.UtcNow.AddMinutes(5)) return token;
        ProviderToken next;
        ct.ThrowIfCancellationRequested();
        try
        {
            // The service replaces the old token at once. Closing the page now must not lose the new one.
            next = p.Provider == 4 ? await _api.MalToken(null, null, token.Refresh, CancellationToken.None)
                : await _api.Refresh(token, CancellationToken.None);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
        {
            // OAuth answers 400 when the refresh token is no longer valid.
            throw new HttpRequestException(null, ex, HttpStatusCode.Unauthorized);
        }
        _store.Update(owner, a => a.Providers.Single(c => c.Authorization == p.Authorization).Encrypted = _vault.Lock(owner, p.Provider, next));
        return next;
    }

    internal async Task<ProviderRow[]> Read(Guid owner, int provider, Guid? session, string kind, int page, CancellationToken ct)
    {
        await Gate(owner).WaitAsync(ct);
        try
        {
            var p = _store.Read(owner, a => a.Providers.Single(c => c.Provider == provider && c.Authorization == session));
            if (p.RetryAfter > DateTimeOffset.UtcNow) throw new InvalidOperationException();
            return await _api.Read(provider, await Token(owner, p, ct), p.Account, kind, page, ct);
        }
        finally { Gate(owner).Release(); }
    }

    private const int BatchSize = 5;
    // Trakt accepts one write per second and account.
    internal TimeSpan TraktPause { get; init; } = TimeSpan.FromSeconds(1.1);

    internal async Task Dispatch(Guid owner, SyncFrame frame, long revision, bool manual,
        Func<LinkRules,SyncFrame,SyncFrame> restrict, CancellationToken ct)
    {
        await Gate(owner).WaitAsync(ct);
        try
        {
            var snapshot = _store.Read(owner, a => a);
            if (snapshot.PolicyRevision != revision) return;
            SyncFrame? candidates = null;
            foreach (var p in snapshot.Providers)
            {
                var now = DateTimeOffset.UtcNow;
                if (p.Mask == 0 || !Ready(p.Provider) || p.RetryAfter > now ||
                    (!manual && (p.Minutes == 0 || p.Next > now))) continue;
                var filtered = restrict(new(Exclude: p.Exclude), candidates ??= ProviderFlow.Candidates(snapshot, frame));
                var previous = snapshot.PastDeliveries.GetValueOrDefault(p.Provider);
                var jobs = filtered.Points.Where(q => previous?.Covers(q) != true && p.Allowed(snapshot.Node, q) &&
                    (!p.Deliveries.TryGetValue(q.Id, out var state) ||
                    (state.State == "Retry" && state.At.AddMinutes(15) <= now) ||
                    (state.State == "Uncertain" && state.Checks < 3 && state.At.AddMinutes(10) <= now)))
                    .DistinctBy(q => q.Id).OrderBy(q => q.Sequence).ThenBy(q => q.Origin).Take(BatchSize).ToArray();
                if (jobs.Length == 0) continue;
                try
                {
                    var token = await Token(owner, p, ct);
                    foreach (var point in jobs)
                    {
                        // Wait before the claim. Shutting down here must not leave an uncertain delivery.
                        if (p.Provider == 1 && point != jobs[0]) await Task.Delay(TraktPause, ct);
                        ct.ThrowIfCancellationRequested();
                        var claim = _store.Update(owner, a =>
                        {
                            var current = a.Providers.SingleOrDefault(x => x.Id == p.Id);
                            if (a.PolicyRevision != revision || current == null || !current.Allowed(a.Node, point)) return null;
                            // A full batch may leave a backlog. Continue on the next cycle, not after the whole interval.
                            current.Next = jobs.Length < BatchSize ? now.AddMinutes(current.Minutes) : now;
                            return current.Claim(point, now);
                        });
                        if (claim == null) continue;
                        string result;
                        var denied = false;
                        // Once claimed, closing the page must not cut the request. HttpClient limits its duration.
                        try { result = await _api.Send(p.Provider, token, point, claim == "Check", CancellationToken.None); }
                        catch (Exception ex) when (claim == "Check" && ProviderFlow.Transient(ex))
                        {
                            _store.Update(owner, a => a.Providers.SingleOrDefault(x => x.Id == p.Id)?.Unasked(point.Id));
                            throw;
                        }
                        catch (HttpRequestException ex) when (claim == "Send" && ProviderFlow.NotSent(ex)) { result = "Retry"; }
                        catch (HttpRequestException ex) when (claim == "Send" &&
                            ex.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized)
                        {
                            result = "Retry";
                            denied = ex.StatusCode == HttpStatusCode.Unauthorized;
                        }
                        catch (HttpRequestException ex) when (claim == "Send" &&
                            ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
                        {
                            // The service does not know this title. Retrying would hold back every later one.
                            result = "Skipped";
                        }
                        if (result == "Missing") result = "Retry";
                        _store.Update(owner, a =>
                        {
                            var current = a.Providers.SingleOrDefault(x => x.Id == p.Id && x.Authorization == p.Authorization);
                            if (current == null) return false;
                            current.Finish(point.Id, result, DateTimeOffset.UtcNow);
                            current.Error = result != "Retry" ? null : denied ? "Vuelve a autorizar la cuenta."
                                : "Envío aplazado. Se reintentará en 15 minutos.";
                            if (result == "Retry") current.RetryAfter = now.AddMinutes(15);
                            return true;
                        });
                        if (result == "Retry") break;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _store.Update(owner, a =>
                    {
                        var current = a.Providers.SingleOrDefault(x => x.Id == p.Id && x.Authorization == p.Authorization);
                        if (current == null) return false;
                        current.Error = ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
                            ? "Vuelve a autorizar la cuenta." : "No se pudo verificar el envío. Se comprobará más tarde.";
                        current.RetryAfter = now.AddMinutes(15);
                        return true;
                    });
                }
            }
        }
        finally { Gate(owner).Release(); }
    }
}
