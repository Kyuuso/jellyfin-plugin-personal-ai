using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI;

public sealed record Scopes(bool History = false, bool Favorites = false, bool Progress = false,
    bool Library = false, bool Stats = false, bool Ratings = false, bool AllRatings = false,
    bool WritePlayed = false, bool WriteFavorites = false, bool WriteRatings = false,
    bool ProposeRequests = false, bool SendRequests = false, bool Availability = false,
    bool Wrapped = false, bool WriteDirectly = false, bool TrackRequests = false)
{
    internal bool CanPropose => WritePlayed || WriteFavorites || WriteRatings;
    internal bool CanRequest => ProposeRequests || SendRequests;

    internal bool Allows(string route) => route switch
    {
        "History" => History,
        "Favorites" => Favorites,
        "Progress" => Progress,
        "Library" or "RecentlyAdded" => Library,
        "NextUp" => History && Progress,
        "Ratings" => AllRatings,
        "Stats" => Stats,
        "Profile" => History || Favorites || Progress,
        "Context" => History || Favorites || Progress || Library || Stats || AllRatings,
        _ => false
    };
}

public sealed record KeyRequest(string Name, Scopes Permissions);
internal sealed record KeyInfo(Guid Id, string Name, Scopes Permissions, DateTimeOffset Created);
internal sealed record Issued(Guid Id, string Key);
internal sealed record Grant(Guid Owner, KeyInfo Info, string Hash)
{
    internal Scopes Permissions => Info.Permissions;
}

public sealed class AccessStore
{
    private readonly string _path;
    private readonly object _gate = new();
    private Grant[] _grants;

    // Everything else needs this one, so a damaged file is set aside for the administrator. Its keys stop working.
    // One that cannot be read now is not damaged, and the next request tries again.
    public AccessStore(string path, ILogger? logger = null)
    {
        _path = path;
        if (!File.Exists(path)) { _grants = []; return; }
        Grant[]? grants = null;
        try { grants = JsonSerializer.Deserialize<Grant[]>(File.ReadAllBytes(path)); }
        catch (JsonException) { }
        if (grants?.All(g => g is { Info.Permissions: not null, Hash: not null }) != true)
        {
            grants = [];
            File.Move(path, path + ".damaged", overwrite: true);
            logger?.LogError("The file with the keys of the agents was damaged. It is now {File}, and every user has to create new keys", Path.GetFileName(path) + ".damaged");
        }
        _grants = grants;
    }

    // Only the authenticated Jellyfin session can select the owner, never the request body.
    internal static Guid? Owner(ClaimsPrincipal principal) =>
        principal.Identity?.IsAuthenticated == true
        && bool.TryParse(principal.FindFirst("Jellyfin-IsApiKey")?.Value, out var api) && !api
        && Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty
            ? id : null;

    internal KeyInfo[] List(Guid owner)
    {
        lock (_gate) return _grants.Where(g => g.Owner == owner).Select(g => g.Info).ToArray();
    }

    internal Guid[] Owners()
    {
        lock (_gate) return _grants.Select(g => g.Owner).Distinct().ToArray();
    }

    internal bool TryIssue(Guid owner, string? name, Scopes? permissions, out Issued? issued)
    {
        issued = null;
        name = name?.Trim();
        if (owner == Guid.Empty || string.IsNullOrEmpty(name) || name.Length > 60 || name.Any(char.IsControl)
            || permissions == null || (!permissions.Allows("Context") && !permissions.CanRequest && !permissions.Availability && !permissions.Wrapped
                && !permissions.TrackRequests)
            || (permissions.CanPropose && !permissions.Library)
            || (permissions.WriteDirectly && !permissions.CanPropose)
            || (permissions.Ratings && !permissions.Allows("Profile"))) return false;

        lock (_gate)
        {
            if (_grants.Count(g => g.Owner == owner) >= 10) return false;
            var key = "jfai_" + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
            var info = new KeyInfo(Guid.NewGuid(), name, permissions, DateTimeOffset.UtcNow);
            Save([.. _grants, new Grant(owner, info, Hash(key))]);
            issued = new Issued(info.Id, key);
            return true;
        }
    }

    internal Grant? Lookup(string? key)
    {
        if (key is not { Length: 48 } || !key.StartsWith("jfai_", StringComparison.Ordinal)) return null;
        var hash = Hash(key);
        lock (_gate) return _grants.FirstOrDefault(g => g.Hash == hash);
    }

    internal bool Revoke(Guid owner, Guid id)
    {
        lock (_gate)
        {
            var next = _grants.Where(g => g.Owner != owner || g.Info.Id != id).ToArray();
            if (next.Length == _grants.Length) return false;
            Save(next);
            return true;
        }
    }

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private void Save(Grant[] next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        SafeFile.Write(_path, JsonSerializer.SerializeToUtf8Bytes(next));
        _grants = next;
    }
}
