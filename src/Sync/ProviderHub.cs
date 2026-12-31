using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed partial class ProviderHub : IDisposable
{
    private readonly SyncStore _store;
    private readonly HttpClient _client;
    // An administrator can change them while the server runs.
    private ProviderOptions Options => _store.Config.Providers ?? new();
    private ProviderApi Api => new(_client, Options);
    private readonly ProviderVault? _vault;
    private readonly AnimeLists? _lists;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<Guid, (DeviceTicket Ticket, DateTimeOffset Next)> _pending = new();

    public ProviderHub(SyncStore store, AnimeLists lists) : this(store, new HttpClient(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024 }, Vault(), lists) { }

    internal ProviderHub(SyncStore store, HttpClient http, ProviderVault? vault, AnimeLists? lists = null)
    {
        _lists = lists;
        _store = store;
        _client = http;
        _vault = vault;
    }

    internal static ProviderVault? Vault()
    {
        var key = new byte[32];
        var value = Secrets.Read(Secrets.Sync);
        return value != null && Convert.TryFromBase64String(value, key, out int size) && size == 32
            ? new ProviderVault(key) : null;
    }

    public void Dispose()
    {
        _client.Dispose();
        foreach (var gate in _locks.Values) gate.Dispose();
    }

    private readonly MalAuth _mal = new();
    internal object StartMal(Guid owner) => Ready(4) ? _mal.Start(owner, Options) : throw new InvalidOperationException();
    internal async Task ConnectMal(Guid owner, string callback, CancellationToken ct)
    {
        if (!Ready(4)) throw new InvalidOperationException();
        var ticket = _mal.Complete(owner, Options, callback);
        // The code works only once. Closing the page now must not lose the token.
        ct.ThrowIfCancellationRequested();
        await Connect(owner, 4, await Api.MalToken(ticket.Code, ticket.Verifier, null, CancellationToken.None), CancellationToken.None);
    }

    internal bool Ready(int provider) => _vault != null && Options.Enabled(provider);
    private SemaphoreSlim Gate(Guid owner) => _locks.GetOrAdd(owner, _ => new(1, 1));
    internal object Status(SyncAccount a) => new
    {
        Mal = Ready(4), Trakt = Ready(1), AniList = Ready(2) ? Options.AniListId : null, Lists = Ready(2) || Ready(4) ? _lists?.Current?.At : null,
        Connections = a.Providers.Select(p => new
        {
            p.Provider, Session = p.Authorization, p.Name, p.Mask, p.IncludeLinked, p.Minutes, p.Exclude,
            Error = p.Error ?? (p.RenewAfter == DateTimeOffset.MaxValue ? Unauthorized : null), Ready = Ready(p.Provider),
            Confirmed = p.Deliveries.Count(d => d.Value.State == "Confirmed"),
            Uncertain = p.Deliveries.Count(d => d.Value.State == "Uncertain"),
            Skipped = p.Deliveries.Count(d => d.Value.State is "Skipped" or "Gap" or "Unknown"),
            Again = Asking(p)
        }).ToArray()
    };

    // Saying who one is needs no key, since nothing secret is stored.
    internal bool Identifies => Options.Enabled(1);
    internal async Task<object> Start(Guid owner, CancellationToken ct, bool identify = false)
    {
        if (!(identify ? Identifies : Ready(1))) throw new InvalidOperationException();
        foreach (var (id, info) in _pending)
            if (info.Ticket.Expires <= DateTimeOffset.UtcNow) _pending.TryRemove(id, out _);
        // A second tab gets the code of the first one. With another, the first could be authorized and never be asked about.
        if (!_pending.TryGetValue(owner, out var open) || open.Ticket.Expires <= DateTimeOffset.UtcNow.AddMinutes(1))
        {
            var issued = await Api.Start(ct);
            _pending[owner] = open = (issued, DateTimeOffset.UtcNow.AddSeconds(issued.Interval));
        }
        var ticket = open.Ticket;
        return new { ticket.UserCode, ticket.Url, ticket.Expires, ticket.Interval };
    }

    internal async Task<bool> Poll(Guid owner, CancellationToken ct, bool identify = false)
    {
        if (!_pending.TryGetValue(owner, out var item) || item.Ticket.Expires <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException();
        if (item.Next > DateTimeOffset.UtcNow || !_pending.TryUpdate(owner,
            (item.Ticket, DateTimeOffset.UtcNow.AddSeconds(item.Ticket.Interval)), item)) return false;
        ct.ThrowIfCancellationRequested();
        // Trakt hands over the token only once. Closing the page now must not lose it.
        ProviderToken? token;
        try { token = await Api.Poll(item.Ticket, CancellationToken.None); }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.Gone
            or (HttpStatusCode)418)
        {
            // The code is unknown, used, expired or denied there. Asking again must bring another one.
            if (_pending.TryGetValue(owner, out var over) && over.Ticket == item.Ticket) _pending.TryRemove(new(owner, over));
            throw;
        }
        if (token == null) return false;
        try
        {
            if (!_pending.TryGetValue(owner, out var now) || item.Ticket != now.Ticket ||
                !_pending.TryRemove(new(owner, now))) throw new InvalidOperationException();
            if (!identify) await Connect(owner, 1, token, CancellationToken.None);
            // The token is forgotten and expires. Giving it back could disconnect the same Trakt application on another server.
            else await Identify(owner, token);
            return true;
        }
        catch
        {
            // Nobody else knows this token.
            if (!identify) try { await Api.Revoke(token, CancellationToken.None); } catch (Exception) { }
            throw;
        }
    }

    private async Task Identify(Guid owner, ProviderToken token)
    {
        var (id, name) = await Api.Identify(1, token, CancellationToken.None);
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(id)) throw new InvalidDataException();
        _store.Update(owner, a =>
        {
            // The connected account already says it.
            if (a.Providers.Any(p => p.Provider == 1)) throw new InvalidOperationException();
            a.Trakt = new(id, name);
            return true;
        });
    }

    internal void Forget(Guid owner)
    {
        _store.UpdateExisting(owner, a => { a.Trakt = null; return true; });
        _store.Tidy(owner);
    }

    internal const string OtherAccount = "OtherAccount";
    internal async Task Connect(Guid owner, int provider, ProviderToken token, CancellationToken ct)
    {
        if (!Ready(provider) || token.Access.Length is < 8 or > 8192 || token.Access.Any(char.IsWhiteSpace))
            throw new InvalidOperationException();
        var profile = await Api.Identify(provider, token, ct);
        if (string.IsNullOrWhiteSpace(profile.Name) || string.IsNullOrWhiteSpace(profile.Id)) throw new InvalidDataException();
        _store.Update(owner, a =>
        {
            var encrypted = _vault!.Lock(owner, provider, token);
            if (a.Providers.Find(p => p.Provider == provider) is { } known)
            {
                // The same account, authorized again. Its settings and what is still to be sent stay.
                if (known.Account != profile.Id) throw new InvalidOperationException(OtherAccount);
                (known.Authorization, known.Name, known.Encrypted, known.Error) = (Guid.NewGuid(), profile.Name, encrypted, null);
                known.Next = known.RetryAfter = known.RenewAfter = default;
            }
            else a.Providers.Add(new() { Provider = provider, Account = profile.Id, Name = profile.Name, Encrypted = encrypted });
            if (provider == 1) a.Trakt = null;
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
            connection.Until = null;
            a.PolicyRevision++;
            return true;
        });
    }

    // Takes effect at once, even during a delivery, which stops when it sees the new revision.
    internal async Task<bool> Remove(Guid owner, int provider, Guid? session)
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
        _store.Tidy(owner);
        if (provider != 1 || !Ready(provider)) return false;
        // The token is already forgotten here, so closing the page must not leave it valid there.
        try { await Api.Revoke(_vault!.Unlock(owner, provider, removed.Encrypted), CancellationToken.None); return true; }
        catch (Exception) { return false; }
    }

    private async Task<ProviderToken> Token(Guid owner, ProviderAccount p, CancellationToken ct)
    {
        if (!Ready(p.Provider)) throw new InvalidOperationException();
        var token = _vault!.Unlock(owner, p.Provider, p.Encrypted);
        // Renewed past the half of its life, and not only when it is about to expire. The token that renews it expires too,
        // in MyAnimeList a few days after this one, and then the account has to be authorized again. Not more often than
        // that, since each renewal replaces both tokens and an answer that is lost leaves none.
        var now = DateTimeOffset.UtcNow;
        var halfway = token.Issued is { } issued && now - issued >= (token.Expires - issued) / 2;
        var early = token.Expires > now.AddMinutes(5);
        if (p.Provider is not (1 or 4) || (early && (!halfway || p.RenewAfter > now))) return token;
        ProviderToken next;
        ct.ThrowIfCancellationRequested();
        try
        {
            // The service replaces the old token at once. Closing the page now must not lose the new one.
            next = p.Provider == 4 ? await Api.MalToken(null, null, token.Refresh, CancellationToken.None)
                : await Api.Refresh(token, CancellationToken.None);
        }
        // OAuth answers 400 when the refresh token is no longer valid, and some services 401.
        catch (Exception ex) when (early)
        {
            // This one still works. The profile asks for another authorization if it cannot be renewed any more.
            var refused = ex is HttpRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized };
            _store.UpdateExisting(owner, a =>
            {
                if (a.Providers.SingleOrDefault(c => c.Authorization == p.Authorization) is not { } current) return false;
                current.RenewAfter = refused ? DateTimeOffset.MaxValue : now.AddMinutes(15);
                return true;
            });
            return token;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new HttpRequestException(null, ex, HttpStatusCode.Unauthorized);
        }
        if (_store.Keep(owner, a =>
        {
            if (a.Providers.SingleOrDefault(c => c.Authorization == p.Authorization) is not { } current) return false;
            current.Encrypted = _vault.Lock(owner, p.Provider, next);
            current.RenewAfter = default;
            return true;
        })) return next;
        // The user disconnected the service meanwhile. Nobody else knows this token.
        if (p.Provider == 1) await Api.Revoke(next, CancellationToken.None);
        throw new InvalidOperationException("Changed");
    }

    internal async Task<ProviderRow[]> Read(Guid owner, int provider, Guid? session, string kind, int page, CancellationToken ct)
    {
        await Gate(owner).WaitAsync(ct);
        try
        {
            var p = _store.Read(owner, a => a.Providers.Single(c => c.Provider == provider && c.Authorization == session));
            if (p.RetryAfter > DateTimeOffset.UtcNow) throw new InvalidOperationException();
            return await Api.Read(provider, await Token(owner, p, ct), p.Account, kind, page, ct);
        }
        finally { Gate(owner).Release(); }
    }

    private const int BatchSize = 5;
    private const string Unauthorized = "Vuelve a autorizar la cuenta.";
    private const string Unrenewed = "No se pudo renovar la autorización. Se reintentará en 15 minutos.";
    // Trakt accepts one write per second and account, whichever cycle it comes from.
    internal TimeSpan TraktPause { get; init; } = TimeSpan.FromSeconds(1.1);
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _written = new();

    internal async Task Dispatch(Guid owner, SyncFrame frame, long revision, bool manual,
        Func<LinkRules,SyncFrame,SyncFrame> restrict, CancellationToken ct, Func<ProgressPoint[], ProgressPoint[]>? complete = null,
        Func<MediaKey, (int Season, int Episode)[]>? shelf = null)
    {
        await Gate(owner).WaitAsync(ct);
        try
        {
            var snapshot = _store.Read(owner, a => a);
            if (snapshot.PolicyRevision != revision) return;
            ProgressPoint[][]? titles = null;
            foreach (var p in snapshot.Providers)
            {
                var now = DateTimeOffset.UtcNow;
                if (!Ready(p.Provider) || p.RetryAfter > now) continue;
                // Sending by hand goes on in the next cycles until nothing is left of what there was at that moment.
                var until = p.Minutes > 0 ? DateTimeOffset.MaxValue : manual ? now : p.Until;
                var waiting = p.Mask == 0 || until == null || (!manual && p.Next > now);
                var points = waiting ? [] : restrict(new(Exclude: p.Exclude),
                    ProviderFlow.Eligible(snapshot, p, frame, titles ??= ProviderFlow.Candidates(snapshot, frame))).Points.Where(e => e.At <= until).ToArray();
                Dictionary<Guid, AnimeTarget> targets = [];
                if (p.Provider == 1) points = ProviderFlow.Named(p, points, complete ?? (all => all));
                else (points, targets) = Aim(owner, revision, snapshot, p, points, complete ?? (all => all), shelf ?? (_ => []), now);
                AnimeTarget? To(ProgressPoint point) => targets.GetValueOrDefault(point.Id);
                // With what has just been decided about them.
                var jobs = ProviderFlow.Queue(p.Provider == 1 ? p : _store.Read(owner, a => a.Providers.Find(x => x.Id == p.Id)) ?? p, points, now, BatchSize, To);
                var again = waiting ? [] : Repeats(owner, snapshot, p, restrict, shelf ?? (_ => []), now);
                bool Leave(DateTimeOffset? left) => p.Minutes == 0 && _store.UpdateExisting(owner, a =>
                {
                    if (a.PolicyRevision != revision || a.Providers.SingleOrDefault(x => x.Id == p.Id) is not { } current || current.Until == left) return false;
                    current.Until = left;
                    return true;
                });
                if (!waiting) Leave(jobs.Length < BatchSize ? null : until);
                // With nothing to send, a token that can be renewed is still looked at, so that it is renewed in time.
                if (jobs.Length == 0 && again.Length == 0 && p.Provider is not (1 or 4)) continue;
                string? held = null;
                var failed = false;
                try
                {
                    var token = await Token(owner, p, ct);
                    if (p.Error == Unrenewed) _store.UpdateExisting(owner, a =>
                    {
                        var current = a.Providers.SingleOrDefault(x => x.Id == p.Id && x.Authorization == p.Authorization);
                        if (current?.Error != Unrenewed) return false;
                        current.Error = null;
                        return true;
                    });
                    foreach (var point in jobs)
                    {
                        if (ProviderFlow.Title(point, To(point)) == held) continue;
                        // Wait before the claim. Shutting down here must not leave an uncertain delivery.
                        if (p.Provider == 1 && _written.TryGetValue(owner, out var last) && last + TraktPause - DateTimeOffset.UtcNow is var left
                            && left > TimeSpan.Zero) await Task.Delay(left, ct);
                        ct.ThrowIfCancellationRequested();
                        var claim = _store.UpdateExisting(owner, a =>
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
                        try { result = await Api.Send(p.Provider, token, point, claim == "Check", CancellationToken.None, To(point)); }
                        catch (Exception ex) when (claim == "Check" && ProviderFlow.Transient(ex))
                        {
                            _store.UpdateExisting(owner, a => a.Providers.SingleOrDefault(x => x.Id == p.Id)?.Unasked(point.Id));
                            throw;
                        }
                        catch (Exception ex) when (claim == "Send" && ProviderFlow.Refused(ex) != null)
                        {
                            result = ProviderFlow.Refused(ex)!;
                            denied = ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized };
                        }
                        // The pause counts from the answer, however it ended, and not from when the request left.
                        finally { if (p.Provider == 1) _written[owner] = DateTimeOffset.UtcNow; }
                        if (result == "Missing") result = "Retry";
                        _store.UpdateExisting(owner, a =>
                        {
                            var current = a.Providers.SingleOrDefault(x => x.Id == p.Id && x.Authorization == p.Authorization);
                            if (current == null) return false;
                            current.Finish(point.Id, result, DateTimeOffset.UtcNow);
                            current.Error = result != "Retry" ? null : denied ? Unauthorized
                                : "Envío aplazado. Se reintentará en 15 minutos.";
                            if (result == "Retry") current.Next = current.RetryAfter = now.AddMinutes(15);
                            return true;
                        });
                        if (result == "Retry") { Leave(until); failed = true; break; }
                        // The later episodes of a series cannot go before this one.
                        if (result is "Uncertain" or "Gap") held = ProviderFlow.Title(point, To(point));
                    }
                    if (!failed) await Repeat(owner, revision, snapshot, p, token, again, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    if (jobs.Length > 0) Leave(until);
                    _store.UpdateExisting(owner, a =>
                    {
                        var current = a.Providers.SingleOrDefault(x => x.Id == p.Id && x.Authorization == p.Authorization);
                        if (current == null) return false;
                        // Nothing was being sent when only the token was looked at.
                        current.Error = ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } ? Unauthorized
                            : jobs.Length > 0 || again.Length > 0 ? "No se pudo verificar el envío. Se comprobará más tarde." : Unrenewed;
                        current.RetryAfter = now.AddMinutes(15);
                        return true;
                    });
                }
            }
        }
        finally { Gate(owner).Release(); }
    }
}
