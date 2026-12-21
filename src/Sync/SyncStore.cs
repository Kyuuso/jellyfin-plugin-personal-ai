using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed class SyncStore
{
    private readonly string _folder;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, SyncAccount> _accounts = [];
    private readonly HashSet<Guid> _unavailable = [];
    internal bool Unavailable(Guid owner) => _unavailable.Contains(owner);

    internal SyncStore(string folder)
    {
        _folder = Path.Combine(folder, "sync");
        Config = SyncConfig.Load(folder);
        if (!Config.Enabled || !Directory.Exists(_folder)) return;
        foreach (var file in Directory.EnumerateFiles(_folder, "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) continue;
            try
            {
                var account = JsonSerializer.Deserialize<SyncAccount>(File.ReadAllBytes(file));
                if (account is not { Links: not null, Drafts: not null, Invites: not null, Providers: not null,
                    Jellyfin: not null, Local: not null, Applied: not null, Using: not null, Conflicts: not null,
                    Imported: not null, Available: not null, Baseline: not null, Pending: not null, Offline: not null }
                    || account.Node == Guid.Empty || account.Links.Any(l => l == null || !l.Policy.Valid())
                    || account.Jellyfin.Any(c => c?.Rules == null || !c.Rules.Valid()) || account.Invites.Contains(null!)
                    || account.Drafts.Contains(null!) || account.Providers.Contains(null!)) throw new InvalidDataException();
                _accounts[id] = account;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException)
            {
                // Preserve the damaged file for restoration. Other users must still be able to start Jellyfin.
                _unavailable.Add(id);
            }
        }
    }

    internal SyncConfig Config { get; }
    internal static string Secret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    internal static bool Equal(string? a, string? b) => !string.IsNullOrEmpty(a) && b != null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    internal SyncPeer? Peer(string name) => Config.Peers?.FirstOrDefault(p => p.Name == name);

    internal Guid[] Active()
    {
        lock (_gate) return _accounts.Where(e => e.Value.Links.Count > 0 || e.Value.Jellyfin.Any(c => (c.Rules.Send | c.Rules.Receive) != 0)
            || e.Value.Drafts.Any(d => d.Prepared != null) || e.Value.Providers.Any(p => p.Mask != 0 && p.Minutes > 0))
            .Select(e => e.Key).ToArray();
    }

    internal void RecordImport(Guid owner, Guid item, Taste state)
    {
        lock (_gate)
        {
            if (!_accounts.ContainsKey(owner)) return;
            Update(owner, a =>
            {
                var previous = a.Applied.GetValueOrDefault(item) ?? a.Local.GetValueOrDefault(item);
                var value = state.Played ? -1 : state.Position;
                if (previous != null && (previous.Played ? -1 : previous.Position) == value) a.Imported.Remove(item);
                else a.Imported[item] = value;
                return true;
            });
        }
    }

    internal Guid? Find(Func<SyncAccount, bool> predicate)
    {
        lock (_gate)
            foreach (var (id, account) in _accounts)
                if (predicate(account)) return id;
        return null;
    }

    internal void Cleanup(Guid owner)
    {
        lock (_gate)
        {
            if (!_accounts.TryGetValue(owner, out var a) || a.Links.Count != 0 || a.Jellyfin.Count != 0 || a.Providers.Count != 0
                || a.Invites.Any(i => i.Expires > DateTimeOffset.UtcNow)
                || a.Drafts.Any(d => d.Expires > DateTimeOffset.UtcNow)) return;
            File.Delete(Path.Combine(_folder, owner.ToString("N") + ".json"));
            _accounts.Remove(owner);
        }
    }

    internal void Expire()
    {
        lock (_gate)
        {
            foreach (var owner in _accounts.Keys.ToArray())
            {
                var a = _accounts[owner];
                if (!a.Invites.Any(i => i.Expires <= DateTimeOffset.UtcNow)
                    && !a.Drafts.Any(d => d.Expires <= DateTimeOffset.UtcNow)) continue;
                Update(owner, _ => true);
                Cleanup(owner);
            }
        }
    }

    internal T Read<T>(Guid owner, Func<SyncAccount, T> action)
    {
        lock (_gate) return action(_accounts.GetValueOrDefault(owner) ?? new SyncAccount());
    }

    internal T Update<T>(Guid owner, Func<SyncAccount, T> action)
    {
        lock (_gate)
        {
            if (Unavailable(owner)) throw new InvalidOperationException("Account data unavailable");
            var before = _accounts.GetValueOrDefault(owner);
            var account = before == null ? new SyncAccount() :
                JsonSerializer.Deserialize<SyncAccount>(JsonSerializer.SerializeToUtf8Bytes(before))!;
            account.Invites.RemoveAll(i => i.Expires <= DateTimeOffset.UtcNow);
            account.Drafts.RemoveAll(d => d.Expires <= DateTimeOffset.UtcNow);
            var result = action(account);
            Directory.CreateDirectory(_folder);
            var file = Path.Combine(_folder, owner.ToString("N") + ".json");
            File.WriteAllBytes(file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(account));
            File.Move(file + ".tmp", file, true);
            _accounts[owner] = account;
            return result;
        }
    }

    internal (Guid Node, string Peer, string Token, string Operation)? Revoke(Guid owner, Guid id)
    {
        lock (_gate)
        {
            if (!_accounts.TryGetValue(owner, out var a)) return null;
            if (a.Links.FirstOrDefault(l => l.Id == id) is { } link)
            {
                Unlink(owner,id);
                return (a.Node,link.Peer,link.Token,"Remove");
            }
            if (a.Drafts.FirstOrDefault(d => d.Id == id) is not { } draft) return null;
            Update(owner,current => current.Drafts.RemoveAll(d => d.Id == id));
            Cleanup(owner);
            return (a.Node,draft.Peer,draft.Token,draft.Prepared == null ? "Cancel" : "Remove");
        }
    }

    internal void Unlink(Guid owner, Guid link)
    {
        Update(owner, account =>
        {
            account.Links.RemoveAll(l => l.Id == link);
            account.PolicyRevision++;
            account.Available = [];
            account.Pending = [];
            account.Conflicts.Clear();
            account.Offline = [];
            if (account.Links.Count == 0) account.Using.Clear();
            if (account.Links.Count == 0 && account.Jellyfin.Count == 0)
            {
                foreach (var (item, point) in account.Applied)
                    account.Baseline[item] = point.Played ? -1 : point.Position;
                account.Applied.Clear();
                account.LastSync = null;
            }
            if (account.Links.Count == 0 && account.Jellyfin.Count == 0 && account.Providers.Count == 0)
            {
                account.Local.Clear();
                account.Baseline.Clear();
                account.Imported.Clear();
                account.Drafts.Clear();
                account.Invites.Clear();
                account.Node = Guid.NewGuid();
            }
            return true;
        });
        Cleanup(owner);
    }
}
