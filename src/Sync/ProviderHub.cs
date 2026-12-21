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

    private bool Ready(int provider) => _vault != null && _options.Enabled(provider);
    private SemaphoreSlim Gate(Guid owner) => _locks[owner.GetHashCode() & 63];
    internal object Status(SyncAccount a) => new
    {
        Mal = Ready(4), Trakt = Ready(1), AniList = Ready(2) ? _options.AniListId : null,
        Connections = a.Providers.Select(p => new
        {
            p.Provider, Session = p.Authorization, p.Name, p.Mask, p.Share, p.Minutes, p.Exclude, p.Error, Ready = Ready(p.Provider),
            Confirmed = p.Deliveries.Count(d => d.Value.State == "Confirmed"),
            Uncertain = p.Deliveries.Count(d => d.Value.State == "Uncertain"),
            Skipped = p.Deliveries.Count(d => d.Value.State == "Skipped")
        }).ToArray(),
        Routes = a.Available.Select(r => new { r.Provider, r.Id, r.Mask, r.Host,
            Confirmed = r.Confirmed.Count(id => a.Local.Values.Any(p => p.Id == id)) }).ToArray(),
        Selected = a.Using.ToArray()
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
            if (a.Providers.Any(p => p.Provider == provider) || a.Using.Any(c => c.Provider == provider))
                throw new InvalidOperationException();
            a.Providers.Add(new() { Provider = provider, Account = profile.Id, Name = profile.Name,
                Encrypted = _vault!.Lock(owner, provider, token) });
            a.PolicyRevision++;
            return true;
        });
    }

    internal void Configure(Guid owner, int provider, Guid? session, int mask, bool share, int minutes, Guid[] excluded)
    {
        if (!Ready(provider) || (mask & ~ProviderFlow.Supported(provider)) != 0 ||
            minutes is not (0 or 1 or 15 or 60 or 1440)) throw new InvalidOperationException();
        _store.Update(owner, a =>
        {
            var connection = a.Providers.Single(p => p.Provider == provider && p.Authorization == session);
            if (connection.Share && !share) connection.Id = Guid.NewGuid();
            if (connection.Mask != mask || connection.Share != share || !connection.Exclude.SequenceEqual(excluded))
                connection.Since = DateTimeOffset.UtcNow;
            connection.Mask = mask;
            connection.Share = share;
            connection.Minutes = minutes;
            connection.Exclude = excluded;
            connection.Next = default;
            a.PolicyRevision++;
            return true;
        });
    }

    internal void Choose(Guid owner, int provider, Guid? id, int mask) => _store.Update(owner, a =>
    {
        a.Using.RemoveAll(c => c.Provider == provider);
        if (id.HasValue)
        {
            var route = a.Available.Single(r => r.Provider == provider && r.Id == id);
            if (mask <= 0 || (mask & ~route.Mask) != 0 || a.Providers.Any(p => p.Provider == provider))
                throw new InvalidOperationException();
            a.Using.Add(new(provider, id.Value, mask, DateTimeOffset.UtcNow));
        }
        a.PolicyRevision++;
        return true;
    });

    internal async Task<bool> Remove(Guid owner, int provider, Guid? session, CancellationToken ct)
    {
        await Gate(owner).WaitAsync(ct);
        try
        {
            var removed = _store.Update(owner, a =>
            {
                var old = a.Providers.Single(p => p.Provider == provider && p.Authorization == session);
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
        var next = p.Provider == 4 ? await _api.MalToken(null, null, token.Refresh, ct) : await _api.Refresh(token, ct);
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

    internal async Task Dispatch(Guid owner, SyncFrame frame, long revision, bool manual,
        Func<LinkRules,SyncFrame,SyncFrame> restrict, CancellationToken ct)
    {
        await Gate(owner).WaitAsync(ct);
        try
        {
            var snapshot = _store.Read(owner, a => a);
            if (snapshot.PolicyRevision != revision) return;
            foreach (var p in snapshot.Providers)
            {
                var now = DateTimeOffset.UtcNow;
                if (p.Mask == 0 || !Ready(p.Provider) || p.RetryAfter > now ||
                    (!manual && (p.Minutes == 0 || p.Next > now))) continue;
                var filtered = restrict(new(Exclude: p.Exclude), frame);
                var jobs = filtered.Points.Where(q => p.Allowed(snapshot.Node, q) &&
                    (!p.Deliveries.TryGetValue(q.Id, out var state) ||
                    (state.State == "Retry" && state.At.AddMinutes(15) <= now) ||
                    (state.State == "Uncertain" && state.Checks < 3 && state.At.AddMinutes(10) <= now)))
                    .DistinctBy(q => q.Id).OrderBy(q => q.At).Take(5).ToArray();
                if (jobs.Length == 0) continue;
                try
                {
                    var token = await Token(owner, p, ct);
                    foreach (var point in jobs)
                    {
                        var claim = _store.Update(owner, a =>
                        {
                            var current = a.Providers.SingleOrDefault(x => x.Id == p.Id);
                            if (a.PolicyRevision != revision || current == null || !current.Allowed(a.Node, point)) return null;
                            current.Next = now.AddMinutes(current.Minutes);
                            return current.Claim(point.Id, now);
                        });
                        if (claim == null) continue;
                        string result;
                        try { result = await _api.Send(p.Provider, token, point, claim == "Check", ct); }
                        catch (HttpRequestException ex) when (claim == "Send" &&
                            ex.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized)
                        {
                            result = "Retry";
                        }
                        _store.Update(owner, a =>
                        {
                            var current = a.Providers.SingleOrDefault(x => x.Provider == p.Provider);
                            if (current == null) return false;
                            current.Finish(point.Id, result, DateTimeOffset.UtcNow);
                            current.Error = result == "Retry" ? "Envío aplazado. Se reintentará en 15 minutos." : null;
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
                        var current = a.Providers.SingleOrDefault(x => x.Provider == p.Provider);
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
