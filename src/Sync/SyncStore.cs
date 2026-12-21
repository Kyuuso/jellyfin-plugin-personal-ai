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

    internal SyncStore(string folder)
    {
        _folder = Path.Combine(folder, "sync");
        Config = SyncConfig.Load(folder);
        if (!Config.Enabled || !Directory.Exists(_folder)) return;
        foreach (var file in Directory.EnumerateFiles(_folder, "*.json"))
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id))
                _accounts[id] = JsonSerializer.Deserialize<SyncAccount>(File.ReadAllBytes(file)) ?? throw new InvalidDataException();
    }

    internal SyncConfig Config { get; }
    internal static string Secret() => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
    internal static bool Equal(string? a, string? b) => !string.IsNullOrEmpty(a) && b != null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    internal SyncPeer? Peer(string name) => Config.Peers?.FirstOrDefault(p => p.Name == name);

    internal Guid[] Active()
    {
        lock (_gate) return _accounts.Where(e => e.Value.Links.Count > 0 || e.Value.Providers.Any(p => p.Mask != 0 && p.Minutes > 0))
            .Select(e => e.Key).ToArray();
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
            if (!_accounts.TryGetValue(owner, out var a) || a.Links.Count != 0 || a.Providers.Count != 0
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
            if (account.Links.Count == 0 && account.Providers.Count == 0)
            {
                account.Applied.Clear();
                account.Local.Clear();
                account.Baseline.Clear();
                account.Drafts.Clear();
                account.Invites.Clear();
                account.Node = Guid.NewGuid();
                account.LastSync = null;
            }
            return true;
        });
        Cleanup(owner);
    }
}
