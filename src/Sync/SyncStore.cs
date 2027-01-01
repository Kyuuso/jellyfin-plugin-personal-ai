using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed class SyncStore
{
    private readonly string _folder;
    // Published snapshots are never mutated. An owner's lock survives cleanup and re-linking.
    private readonly ConcurrentDictionary<Guid, object> _gates = new();
    private object Gate(Guid owner) => _gates.GetOrAdd(owner, static _ => new object());
    private readonly ConcurrentDictionary<Guid, SyncAccount> _accounts = new();
    private readonly ConcurrentDictionary<Guid, byte> _unavailable = new();
    // The accounts with something that is not on the disk yet. With 1, only what a player says while it plays, which can
    // wait. See Flush.
    private readonly ConcurrentDictionary<Guid, byte> _dirty = new();
    private readonly ConcurrentDictionary<Guid, long> _saved = new();
    private readonly ConcurrentDictionary<Guid, byte> _cleanup = new();
    // How many times each account has changed, saved or not. The date of a poll alone does not count. See PollGate.
    private readonly ConcurrentDictionary<Guid, long> _changes = new();
    internal long Changes(Guid owner) => _changes.GetValueOrDefault(owner);
    private void Changed(Guid owner) => _changes.AddOrUpdate(owner, 1, static (_, n) => n + 1);
    internal bool Unavailable(Guid owner) => _unavailable.ContainsKey(owner);
    // A link may belong to an account file we could not read. Its absence does not prove a revocation.
    internal bool Damaged => !_unavailable.IsEmpty;

    internal SyncStore(string folder)
    {
        _root = folder;
        _folder = Path.Combine(folder, "sync");
        _config = SyncConfig.Load(folder);
        Libraries = new(Path.Combine(folder, "libraries.json"));
        Excluded = new(Path.Combine(folder, "excluded.json"));
        Kept = new(Path.Combine(folder, "kept"));
        if (Config.Enabled) _on.SetResult();
        if (Config.Enabled || Config.Broken) ReadAccounts(Config.Enabled);
    }

    private void ReadAccounts(bool usable)
    {
        _read = usable;
        _unavailable.Clear();
        if (!Directory.Exists(_folder)) return;
        var run = RandomNumberGenerator.GetInt32(1, int.MaxValue);
        foreach (var file in Directory.EnumerateFiles(_folder, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) continue;
            // Without the configuration, the links of these accounts are unknown.
            if (!usable) { _unavailable[id] = 0; continue; }
            try
            {
                var account = JsonSerializer.Deserialize<SyncAccount>(File.ReadAllBytes(file));
                if (account is not { Links: not null, Drafts: not null, Invites: not null, Providers: not null,
                    Jellyfin: not null, Local: not null, Applied: not null, Conflicts: not null,
                    Covered: not null, Untold: not null, Runs: not null, Told: not null, Renamed: not null, Imported: not null, Baseline: not null, Restarted: not null, Files: not null, Titles: not null, Replays: not null, Fixes: not null, Plain: not null, Pending: not null, Offline: not null, Declined: not null, Proposed: not null, Taken: not null }
                    || account.Node == Guid.Empty || account.Links.Any(l => l == null || !l.Policy.Valid())
                    || account.Jellyfin.Any(c => c?.Rules == null || !c.Rules.Valid()) || account.Invites.Contains(null!)
                    || account.Drafts.Contains(null!) || account.Providers.Contains(null!)) throw new InvalidDataException();
                if (account.Revision is < 0 or > ProgressPoint.MaxRevision || account.PastDeliveries == null ||
                    account.PastDeliveries.Any(p => p.Key is not (1 or 2 or 4) || p.Value?.Deliveries == null) ||
                    account.Conflicts.Any(c => c?.Options == null) || account.Covered.Values.Contains(null!)
                    || account.Files.Values.Contains(null!) || account.Titles.Values.Any(t => t?.Complete() != true)
                    || account.Replays.Values.Any(r => r?.Media?.Complete() != true) || account.Fixes.Any(f => f?.Ids == null)) throw new InvalidDataException();
                account.ObserveClocks(account.Events());
                account.Begin(run);
                _accounts[id] = account;
                // The server may have stopped before the first connection was saved. Expire removes the accounts without one.
                _cleanup[id] = 0;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
            {
                // Preserve the damaged file for restoration. Other users must still be able to start Jellyfin.
                _unavailable[id] = 0;
            }
        }
    }

    private readonly string _root;
    private readonly object _applying = new();
    private volatile SyncConfig _config;
    // Whether the accounts were read with a configuration that could be used.
    private bool _read;
    private volatile TaskCompletionSource _on = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal SyncConfig Config => _config;
    internal Task Enabled(CancellationToken ct) => _on.Task.WaitAsync(ct);

    // Changes the file and starts using it, without restarting Jellyfin. The change receives what the file says now,
    // which somebody may have edited by hand.
    internal T Configure<T>(Func<SyncConfig, (SyncConfig Next, T Result)> change)
    {
        lock (_applying)
        {
            var before = SyncConfig.Read(_root) ?? throw new SetupException("Broken");
            if (before.Enabled && !before.Valid()) throw new SetupException("Broken");
            var (next, result) = change(before);
            if (!next.Empty && !next.Valid()) throw new SetupException("Invalid");
            if (next.Empty) next = next with { Enabled = false };
            Directory.CreateDirectory(_root);
            SafeFile.WritePrivate(SyncConfig.File(_root), JsonSerializer.SerializeToUtf8Bytes(next, Readable));
            // Before anybody can use them, since an account that is not known here would replace its file.
            if (next.Enabled && !_read) ReadAccounts(true);
            _config = next.Enabled ? next : new();
            if (next.Enabled) _on.TrySetResult();
            else if (_on.Task.IsCompleted) _on = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return result;
        }
    }

    private static readonly JsonSerializerOptions Readable = new()
    {
        WriteIndented = true, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal SyncConfig? Written() => SyncConfig.Read(_root);
    // How many accounts of this server use each of the others.
    internal int Using(string server) => _accounts.Values.Count(a => a.Links.Any(l => l.Peer == server) || a.Jellyfin.Any(c => c.Server == server));
    internal LibraryMap Libraries { get; }
    internal ExcludedTitles Excluded { get; }
    internal KeptStore Kept { get; }
    internal static string Secret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    internal static bool Equal(string? a, string? b) => !string.IsNullOrEmpty(a) && b != null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    internal SyncPeer? Peer(string name) => Config.Peers?.FirstOrDefault(p => p.Name == name);

    // Whether the current call comes from a change that this account is applying.
    internal bool Applying(Guid owner) => Monitor.IsEntered(Gate(owner));

    internal Guid[] Owners() => _accounts.Keys.ToArray();
    // Also the accounts that were not loaded.
    internal Guid[] Stored() => [.. SafeFile.Owners(_folder).Union(Kept.Owners())];
    internal Guid[] Active()
    {
        return _accounts.Where(e => e.Value.Links.Count > 0 || e.Value.Jellyfin.Any(c => (c.Rules.Send | c.Rules.Receive) != 0)
            // A service with nothing to send, or that only sends by hand, still has a token to renew.
            || e.Value.Drafts.Any(d => d.Prepared != null) || e.Value.Providers.Count > 0)
            .Select(e => e.Key).ToArray();
    }

    // Writes an import in Jellyfin. Its events are ignored, see "Applying", and then the account learns the result.
    internal bool Import(Guid owner, Func<bool> write, Action<SyncAccount>? record)
    {
        lock (Gate(owner))
        {
            if (!write()) return false;
            if (record == null || !_accounts.ContainsKey(owner)) return true;
            try
            {
                Record(owner, a =>
                {
                    record(a);
                    return true;
                });
            }
            // The title already changed in Jellyfin. If this file is in use, the next flush saves it.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return true;
        }
    }

    internal Guid? Find(Func<SyncAccount, bool> predicate)
    {
        foreach (var (id, account) in _accounts)
            if (predicate(account)) return id;
        return null;
    }

    internal void Cleanup(Guid owner)
    {
        lock (Gate(owner))
        {
            _cleanup.TryRemove(owner, out _);
            if (!_accounts.TryGetValue(owner, out var a) || a.Links.Count != 0 || a.Jellyfin.Count != 0 || a.Providers.Count != 0
                || a.Invites.Any(i => i.Expires > DateTimeOffset.UtcNow)
                || a.Drafts.Any(d => d.Expires > DateTimeOffset.UtcNow)) return;
            // Who the user is, and what they refused, is not history. Nothing else of the account is needed any more.
            if (a.Trakt != null || a.Declined.Count > 0 || a.Proposed.Count > 0)
            {
                if (a.Revision == 0 && a.Local.Count == 0 && a.Applied.Count == 0 && a.Baseline.Count == 0 && a.PastDeliveries.Count == 0) return;
                var rest = new SyncAccount { Trakt = a.Trakt, Declined = a.Declined, Proposed = a.Proposed };
                try { Persist(owner, JsonSerializer.SerializeToUtf8Bytes(rest)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _cleanup[owner] = 0;
                    throw;
                }
                _accounts[owner] = rest;
                Changed(owner);
                return;
            }
            try { File.Delete(Path.Combine(_folder, owner.ToString("N") + ".json")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _cleanup[owner] = 0;
                throw;
            }
            _accounts.TryRemove(owner, out _);
            _dirty.TryRemove(owner, out _);
        }
    }

    // For a deleted user. Also covers an account that was not loaded, because its file is damaged or the sync is off.
    internal void Erase(Guid owner)
    {
        var file = Path.Combine(_folder, owner.ToString("N") + ".json");
        lock (Gate(owner))
        {
            // Without saving it first, which a full disk would prevent. The other servers find no link when they ask.
            SafeFile.Erase(file);
            Kept.Erase(owner);
            _unavailable.TryRemove(owner, out _);
            _accounts.TryRemove(owner, out _);
            _dirty.TryRemove(owner, out _);
            _cleanup.TryRemove(owner, out _);
        }
    }

    // The change is already saved and Expire will try again. A file in use must not stop what comes next, such as
    // closing the session on the other side.
    internal void Tidy(Guid owner)
    {
        try { Cleanup(owner); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal void Expire(CancellationToken ct = default, Action<Exception>? warn = null)
    {
        foreach (var (owner, link) in Kept.All())
        {
            // Too old, or of a link that was not made in the end.
            if (!Kept.Old(owner, link) && (Kept.Closed(owner, link) || Unavailable(owner)
                || Read(owner, a => a.Links.Any(l => l.Id == link) || a.Drafts.Any(d => d.Id == link) || a.Invites.Any(i => i.Link == link)))) continue;
            try
            {
                Kept.Remove(owner, link);
                UpdateExisting(owner, a => a.Taken.Remove(link));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warn?.Invoke(ex); }
        }
        foreach (var (owner, a) in _accounts)
        {
            ct.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            var expired = a.Invites.Any(i => i.Expires <= now) || a.Drafts.Any(d => d.Expires <= now) || a.Proposed.Any(p => p.Expires <= now);
            if (!expired && !_cleanup.ContainsKey(owner)) continue;
            try
            {
                lock (Gate(owner))
                {
                    if (!ReferenceEquals(_accounts.GetValueOrDefault(owner), a)) continue;
                    if (expired) Update(owner, _ => true);
                    Cleanup(owner);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                warn?.Invoke(ex);
            }
        }
    }

    internal T Read<T>(Guid owner, Func<SyncAccount, T> action)
    {
        return action(_accounts.GetValueOrDefault(owner) ?? new SyncAccount());
    }

    private sealed class StaleSnapshot() : InvalidOperationException("Changed");

    // A concurrent poll or new local playback can replace the snapshot without invalidating the gathered
    // frame, since apply compares it with the current clocks.
    // Only the guard of each commit can request another scan, before the titles of that commit are written. A long merge
    // has many commits, and something can be played during any of them. Titles that were written are progress, not an attempt.
    internal T Reconcile<T>(Guid owner, SyncAccount source, Func<SyncAccount, T> apply)
    {
        var written = new HashSet<Guid>();
        for (var attempt = 0; ; attempt++)
        {
            if (!_accounts.TryGetValue(owner, out var current) || current.Node != source.Node ||
                current.PolicyRevision != source.PolicyRevision ||
                !current.Links.Select(l => l.Id).SequenceEqual(source.Links.Select(l => l.Id)))
                throw new InvalidOperationException("Changed");
            if (current.Applied.Values.Count(p => written.Add(p.Id)) > 0) attempt = 0;
            try { return apply(current); }
            catch (StaleSnapshot) when (attempt < 10) { }
        }
    }

    internal T Update<T>(Guid owner, Func<SyncAccount, T> action, SyncAccount? expected = null)
    {
        lock (Gate(owner))
        {
            if (Unavailable(owner)) throw new InvalidOperationException("Account data unavailable");
            var before = _accounts.GetValueOrDefault(owner);
            if (expected != null && !ReferenceEquals(before, expected)) throw new StaleSnapshot();
            var original = before == null ? null : JsonSerializer.SerializeToUtf8Bytes(before);
            var account = original == null ? new SyncAccount() : JsonSerializer.Deserialize<SyncAccount>(original)!;
            account.Invites.RemoveAll(i => i.Expires <= DateTimeOffset.UtcNow);
            account.Drafts.RemoveAll(d => d.Expires <= DateTimeOffset.UtcNow);
            account.Proposed.RemoveAll(p => p.Expires <= DateTimeOffset.UtcNow);
            var result = action(account);
            // A successful poll updates the live status, but is not itself a durable change.
            var last = account.LastSync;
            account.LastSync = before?.LastSync;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(account);
            account.LastSync = last;
            var changed = original == null || !original.AsSpan().SequenceEqual(bytes);
            // What only playback has left unsaved goes on waiting for its flush, unless this changes something else.
            if (changed || (_dirty.TryGetValue(owner, out var later) && later == 0))
                Persist(owner, last == before?.LastSync ? bytes : JsonSerializer.SerializeToUtf8Bytes(account));
            _accounts[owner] = account;
            if (changed) Changed(owner);
            return result;
        }
    }

    // For work that can end after the user disconnected everything. It must not create the account again.
    internal T? UpdateExisting<T>(Guid owner, Func<SyncAccount, T> action)
    {
        lock (Gate(owner)) return _accounts.ContainsKey(owner) ? Update(owner, action) : default;
    }

    // For data that cannot be asked for again. If the file is in use, it stays in memory and the next flush saves it.
    // Returns false if there is no longer anything to keep.
    internal bool Keep(Guid owner, Func<SyncAccount, bool> change)
    {
        lock (Gate(owner))
        {
            if (!_accounts.TryGetValue(owner, out var before)) return false;
            var account = JsonSerializer.Deserialize<SyncAccount>(JsonSerializer.SerializeToUtf8Bytes(before))!;
            if (!change(account)) return false;
            _accounts[owner] = account;
            _dirty[owner] = 0;
            Changed(owner);
            try { Persist(owner, JsonSerializer.SerializeToUtf8Bytes(account)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return true;
        }
    }

    // Playback ticks touch only these collections. Readers keep an immutable snapshot.
    internal void Progress(Guid owner, Func<SyncAccount, bool> track)
    {
        lock (Gate(owner))
        {
            if (!_accounts.TryGetValue(owner, out var a)) return;
            var next = a with { Local = new(a.Local), Applied = new(a.Applied), Baseline = new(a.Baseline),
                Imported = new(a.Imported), Conflicts = new(a.Conflicts), Restarted = new(a.Restarted), Titles = new(a.Titles),
                Covered = new(a.Covered), Files = new(a.Files), Replays = new(a.Replays) };
            if (!track(next)) return;
            _accounts[owner] = next;
            // Something that does not wait may be unsaved too, and goes on that way.
            _dirty.TryAdd(owner, 1);
            Changed(owner);
        }
    }

    // A poll that found nothing to do. Only its date changes, which is not saved. See Update.
    internal void Checked(Guid owner, DateTimeOffset at)
    {
        lock (Gate(owner))
            if (_accounts.TryGetValue(owner, out var a)) _accounts[owner] = a with { LastSync = at };
    }

    // Marking a whole series changes hundreds of titles in a row. Save the first at once and the rest with the next flush.
    internal void Record(Guid owner, Func<SyncAccount, bool> change)
    {
        lock (Gate(owner))
        {
            Progress(owner, change);
            if (!_dirty.ContainsKey(owner)) return;
            // Unlike what a player says on the way, the start, the end or a mark do not wait for a later flush.
            _dirty[owner] = 0;
            if (Stopwatch.GetElapsedTime(_saved.GetValueOrDefault(owner)) >= TimeSpan.FromSeconds(1))
                Persist(owner, JsonSerializer.SerializeToUtf8Bytes(_accounts[owner]));
        }
    }

    // A player says where it is every few seconds, and the whole account is written each time. With "wait", what only that
    // has changed stays unsaved until the account has gone that long without being saved. Anything else is saved now.
    internal void Flush(Action<Exception>? warn = null, TimeSpan wait = default)
    {
        foreach (var owner in _dirty.Keys)
        {
            try
            {
                lock (Gate(owner))
                    if (_dirty.TryGetValue(owner, out var later) && (later == 0 || Stopwatch.GetElapsedTime(_saved.GetValueOrDefault(owner)) >= wait)
                        && _accounts.TryGetValue(owner, out var a))
                        Persist(owner, JsonSerializer.SerializeToUtf8Bytes(a));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                warn?.Invoke(ex);
            }
        }
    }

    private void Persist(Guid owner, byte[] bytes)
    {
        Directory.CreateDirectory(_folder);
        SafeFile.Write(Path.Combine(_folder, owner.ToString("N") + ".json"), bytes);
        _dirty.TryRemove(owner, out _);
        _saved[owner] = Stopwatch.GetTimestamp();
    }

    internal (Guid Node, string Peer, string Token, string Operation)? Revoke(Guid owner, Guid id)
    {
        lock (Gate(owner))
        {
            if (!_accounts.TryGetValue(owner, out var a)) return null;
            if (a.Links.FirstOrDefault(l => l.Id == id) is { } link)
            {
                Unlink(owner,id);
                return (a.Node,link.Peer,link.Token,"Remove");
            }
            if (a.Drafts.FirstOrDefault(d => d.Id == id) is not { } draft) return null;
            Update(owner,current => current.Drafts.RemoveAll(d => d.Id == id));
            Tidy(owner);
            return (a.Node,draft.Peer,draft.Token,draft.Prepared == null ? "Cancel" : "Remove");
        }
    }

    internal void Unlink(Guid owner, Guid link)
    {
        lock (Gate(owner)) Close(owner, link);
        Tidy(owner);
    }

    private void Close(Guid owner, Guid link)
    {
        Kept.Close(owner, link, Read(owner, a => a.Taken.GetValueOrDefault(link)));
        Update(owner, account =>
        {
            account.Taken.Remove(link);
            var closed = account.Links.Find(l => l.Id == link)?.Other;
            account.Links.RemoveAll(l => l.Id == link);
            account.Untold.Remove(link);
            account.PolicyRevision++;
            account.Pending = [];
            account.Reconsider(p => p.Origin != closed);
            account.Offline = [];
            account.ForgetRemote();
            if (account.Links.Count == 0 && account.Jellyfin.Count == 0 && account.Providers.Count == 0)
            {
                account.Local.Clear();
                account.PastDeliveries.Clear();
                account.Baseline.Clear();
                account.Imported.Clear();
                account.Restarted.Clear();
                account.Files.Clear();
                account.Titles.Clear();
                account.Replays.Clear();
                account.Drafts.Clear();
                account.Invites.Clear();
                account.Node = Guid.NewGuid();
            }
            return true;
        });
    }
}
