using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// The page translates the code. It never carries a secret.
internal sealed class SetupException(string code) : Exception(code);

// What the administrator of the other server pastes there. It can be used once, and it carries no key: each server
// creates half of a pair, and only the two of them can work out the shared one. Who reads the code learns nothing with it.
internal sealed record PairingCode(string From, string Url, string To, string Token, string Half)
{
    private const string Prefix = "PSYNC2-";
    internal static readonly TimeSpan Life = TimeSpan.FromHours(24);

    internal string Write() => Prefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(this));

    internal static PairingCode Read(string? text, bool http = false)
    {
        // A chat may split a long line.
        var packed = string.Concat((text ?? "").Where(c => !char.IsWhiteSpace(c)));
        // These carried the shared key.
        if (packed.StartsWith("PSYNC1-", StringComparison.Ordinal)) throw new SetupException("CodeOld");
        try
        {
            if (packed.Length is > 7 and <= 2048 && packed.StartsWith(Prefix, StringComparison.Ordinal)
                && JsonSerializer.Deserialize<PairingCode>(WebEncoders.Base64UrlDecode(packed[Prefix.Length..])) is { Token.Length: 43, Half: not null } code
                && SyncSetup.Peer(code.From, SyncSetup.Address(code.Url, true), SyncStore.Secret(), code.To) is var peer && peer.Valid())
                return peer.AllowHttp && !http ? throw new SetupException("CodeHttp") : code with { Url = peer.Url };
        }
        catch (Exception ex) when (ex is FormatException or JsonException or SetupException { Message: not "CodeHttp" }) { }
        throw new SetupException("Code");
    }
}

// The answer to a code. "Name" is the one that this server has there.
public sealed record PairRequest(string? Name = null, string? Half = null, string? Proof = null);

// An ephemeral pair of P-256. The public half is X and Y, and what is kept adds D.
internal static class PairKeys
{
    internal static (string Half, string Pair) Create()
    {
        using var own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var p = own.ExportParameters(true);
        byte[] half = [.. p.Q.X!, .. p.Q.Y!];
        return (WebEncoders.Base64UrlEncode(half), WebEncoders.Base64UrlEncode([.. half, .. p.D!]));
    }

    internal static string Half(string pair) => WebEncoders.Base64UrlEncode(WebEncoders.Base64UrlDecode(pair).AsSpan(0, 64));

    private static ECDiffieHellman Open(string text, int length)
    {
        var raw = WebEncoders.Base64UrlDecode(text);
        if (raw.Length != length) throw new CryptographicException();
        return ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = raw[..32], Y = raw[32..64] }, D = length > 64 ? raw[64..] : null
        });
    }

    // The same on both servers. The names and both halves are part of it, so nobody can change them on the way.
    internal static string Agree(string pair, string other, PairingCode code, string answer)
    {
        try
        {
            using var own = Open(pair, 96);
            using var there = Open(other, 64);
            var shared = own.DeriveRawSecretAgreement(there.PublicKey);
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, Encoding.UTF8.GetBytes(code.Token),
                JsonSerializer.SerializeToUtf8Bytes(new[] { "personal-sync/2 pair", code.From, code.To, code.Half, answer }));
            CryptographicOperations.ZeroMemory(shared);
            return WebEncoders.Base64UrlEncode(key);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException or PlatformNotSupportedException) { throw new SetupException("Spent"); }
    }

    internal static string Prove(string key, params string[] parts) => WebEncoders.Base64UrlEncode(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), JsonSerializer.SerializeToUtf8Bytes(parts)));
}

// Everything that can be changed from the dashboard. Each change is saved and used at once.
internal sealed class SyncSetup(SyncStore store)
{
    internal const string MalCallback = "http://localhost:8765/callback";

    internal static SyncPeer Peer(string name, string url, string secret, string? alias = null) =>
        new(name, url, secret, alias, AllowHttp: url.StartsWith("http://", StringComparison.Ordinal));

    // Accepts what people copy from the browser, such as https://server/web/#/home. Without HTTPS, only if the administrator says so.
    internal static string Address(string? text, bool http = false)
    {
        text = (text ?? "").Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (text.Length > 1024 || !Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Host.Length == 0 || uri.UserInfo != "")
            throw new SetupException("Address");
        if (uri.Scheme != "https" && !(http && uri.Scheme == "http")) throw new SetupException(uri.Scheme == "http" ? "Http" : "Address");
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/index.html", StringComparison.OrdinalIgnoreCase)) path = path[..^"/index.html".Length];
        if (path.EndsWith("/web", StringComparison.OrdinalIgnoreCase)) path = path[..^"/web".Length];
        return uri.Scheme + "://" + uri.Authority + path;
    }

    // A name that can travel in a header and that nobody else has here.
    internal static string Suggest(string? text, params IEnumerable<string> taken)
    {
        var plain = string.Concat((text ?? "").Normalize(NormalizationForm.FormD)
            .Where(c => c is >= ' ' and <= '~' and not ',' && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)).Trim();
        if (plain.Length > 56) plain = plain[..56].Trim();
        if (plain.Length == 0) plain = "Jellyfin";
        var used = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = plain;
        for (var n = 2; used.Contains(name); n++) name = $"{plain} {n}";
        return name;
    }

    private static IEnumerable<string> Names(SyncConfig config) =>
        (config.Peers ?? []).Select(p => p.Name).Concat((config.Jellyfin ?? []).Select(s => s.Name));

    private static SyncConfig Fresh(SyncConfig config, string server)
    {
        config = config with { Peers = config.Peers ?? [], Jellyfin = config.Jellyfin ?? [] };
        return SyncPeer.ValidName(config.Name) ? config : config with { Name = Suggest(server, Names(config)) };
    }

    // The first thing that is configured turns it on. If an administrator turned it off, it stays off.
    private T Save<T>(string server, Func<SyncConfig, (SyncConfig, T)> change) => store.Configure(before =>
    {
        var (next, result) = change(Fresh(before, server));
        return (next with { Enabled = before.Enabled || before.Empty, Jellyfin = next.Jellyfin is { Length: > 0 } some ? some : null }, result);
    });

    private void Save(string server, Func<SyncConfig, SyncConfig> change) => Save(server, c => (change(c), true));

    private static void Room(SyncConfig config, string name, string url)
    {
        if (!SyncPeer.ValidName(name)) throw new SetupException("Name");
        if (name.Equals(config.Name, StringComparison.OrdinalIgnoreCase)
            || Names(config).Contains(name, StringComparer.OrdinalIgnoreCase)) throw new SetupException("NameTaken");
        if (config.Peers!.Select(p => p.Url).Concat(config.Jellyfin!.Select(s => s.Url))
            .Any(u => u.TrimEnd('/').Equals(url, StringComparison.OrdinalIgnoreCase))) throw new SetupException("AddressTaken");
        if (config.Peers!.Length >= 16 || config.Jellyfin!.Length >= 16) throw new SetupException("Full");
    }

    private static int Find(SyncConfig config, string? name)
    {
        var index = Array.FindIndex(config.Peers!, p => p.Name == name);
        return index >= 0 ? index : throw new SetupException("Gone");
    }

    private static SyncConfig With(SyncConfig config, int index, SyncPeer peer)
    {
        var peers = config.Peers!.ToArray();
        peers[index] = peer;
        return config with { Peers = peers };
    }

    internal string Add(string server, string? name, string? url, string? own, bool http = false)
    {
        var (there, here) = (Address(url, http), Address(own, http));
        if (there.Equals(here, StringComparison.OrdinalIgnoreCase)) throw new SetupException("Self");
        name = (name ?? "").Trim();
        return Save(server, config =>
        {
            Room(config, name, there);
            var (peer, code) = Invite(config, Peer(name, there, ""), here);
            return (config with { Peers = [.. config.Peers!, peer] }, code);
        });
    }

    // Until the code is used, the secret is one that nobody else has.
    private static (SyncPeer Peer, string Code) Invite(SyncConfig config, SyncPeer peer, string here)
    {
        var (half, pair) = PairKeys.Create();
        var token = SyncStore.Secret();
        return (peer with { Secret = SyncStore.Secret(), Join = new(token, pair, DateTimeOffset.UtcNow + PairingCode.Life) },
            new PairingCode(peer.Local(config), here, peer.Name, token, half).Write());
    }

    // The other server has the code. Returns the proof that this one has worked out the same key.
    internal string Join(PairRequest request)
    {
        (SyncPeer Peer, string Key) Open(SyncConfig config)
        {
            var peer = config.Enabled ? config.Peers?.FirstOrDefault(p => p.Name == request.Name) : null;
            if (peer?.Join is not { } join || join.Expires <= DateTimeOffset.UtcNow || request.Half is not { Length: 86 }
                || !SyncStore.Equal(PairKeys.Prove(join.Token, "join", peer.Name, request.Half), request.Proof)) throw new SetupException("Spent");
            return (peer, PairKeys.Agree(join.Pair, request.Half, new(peer.Local(config), "", peer.Name, join.Token, PairKeys.Half(join.Pair)), request.Half));
        }
        // Without touching the file for those who do not have it.
        Open(store.Config);
        return store.Configure(config =>
        {
            var (peer, key) = Open(config);
            return (With(config, Find(config, peer.Name), peer with { Secret = key, Join = null }), PairKeys.Prove(key, "joined"));
        });
    }

    // The previous code and the connection that used it stop working.
    internal string Renew(string server, string? name, string? own, bool http = false)
    {
        var here = Address(own, http);
        return Save(server, config =>
        {
            var index = Find(config, name);
            var (peer, code) = Invite(config, config.Peers![index], here);
            return (With(config, index, peer), code);
        });
    }

    // "Ask" takes the answer to the server that made the code, and returns its proof.
    internal async Task<string> Accept(string server, string? text, bool http, Func<string, PairRequest, Task<string?>> ask)
    {
        var code = PairingCode.Read(text, http);
        var (half, pair) = PairKeys.Create();
        var key = PairKeys.Agree(pair, code.Half, code, half);
        (SyncConfig, string) Change(SyncConfig config)
        {
            // The code that was made here.
            if (config.Peers!.Any(p => SyncStore.Equal(p.Join?.Token, code.Token))) throw new SetupException("CodeOwn");
            var peer = Peer(code.From, code.Url, key, code.To);
            // A new code for a server that is already here. Its accounts stay linked.
            if (Array.FindIndex(config.Peers!, p => p.Name == code.From && p.Url.TrimEnd('/') == code.Url) is >= 0 and var known)
                return (With(config, known, Tidy(config, peer with { Match = config.Peers![known].Match })), peer.Name);
            // Two servers that call themselves the same. The other one has already chosen another name for this one.
            if (config.Name.Equals(code.From, StringComparison.OrdinalIgnoreCase)) config = Named(config, Suggest(code.To, Names(config).Append(code.From)));
            Room(config, peer.Name, peer.Url);
            return (config with { Peers = [.. config.Peers!, Tidy(config, peer)] }, peer.Name);
        }
        // The code can be used only once, so what is wrong here is found before.
        Change(Fresh(store.Written() ?? throw new SetupException("Broken"), server));
        var proof = await ask(code.Url, new(code.To, half, PairKeys.Prove(code.Token, "join", code.To, half))).ConfigureAwait(false);
        if (!SyncStore.Equal(PairKeys.Prove(key, "joined"), proof)) throw new SetupException("Spent");
        return Save(server, Change);
    }

    private static SyncPeer Tidy(SyncConfig config, SyncPeer peer) => peer.As == config.Name ? peer with { As = null } : peer;

    // The others keep knowing this server by the name they have for it.
    private static SyncConfig Named(SyncConfig config, string name) => config with
    {
        Name = name, Peers = [.. config.Peers!.Select(p => Tidy(config with { Name = name }, p with { As = p.Local(config) }))]
    };

    internal void Rename(string server, string? name) => Save(server, config =>
    {
        name = (name ?? "").Trim();
        if (!SyncPeer.ValidName(name)) throw new SetupException("Name");
        if (Names(config).Contains(name, StringComparer.OrdinalIgnoreCase)) throw new SetupException("NameTaken");
        return Named(config, name);
    });

    internal void Move(string server, string? name, string? url, bool http = false) => Save(server, config =>
    {
        var there = Address(url, http);
        var index = Find(config, name);
        var peer = config.Peers![index];
        if (Names(config).Any(n => n != name && Url(config, n).Equals(there, StringComparison.OrdinalIgnoreCase))) throw new SetupException("AddressTaken");
        return With(config, index, peer with { Url = there, AllowHttp = Peer(peer.Name, there, "").AllowHttp });
    });

    // Links the accounts of the same person by themselves, when the other server allows it too.
    internal void Match(string server, string? name, bool on) => Save(server, config =>
    {
        var index = Find(config, name);
        return With(config, index, config.Peers![index] with { Match = on });
    });

    private static string Url(SyncConfig config, string name) => (config.Peers!.FirstOrDefault(p => p.Name == name)?.Url
        ?? config.Jellyfin!.First(s => s.Name == name).Url).TrimEnd('/');

    internal void AddPlain(string server, string? name, string? url) => Save(server, config =>
    {
        var there = Address(url);
        name = (name ?? "").Trim();
        Room(config, name, there);
        return config with { Jellyfin = [.. config.Jellyfin!, new CompatServer(name, there)] };
    });

    internal void Remove(string server, string? name) => Save(server, config =>
    {
        if (!Names(config).Contains(name)) throw new SetupException("Gone");
        return config with
        {
            Peers = [.. config.Peers!.Where(p => p.Name != name)], Jellyfin = [.. config.Jellyfin!.Where(s => s.Name != name)]
        };
    });

    // An empty identifier removes the service. A secret that is not sent stays as it was, unless the application changes.
    internal void Service(string server, string? service, string? id, string? secret) => Save(server, config =>
    {
        id = Text(id);
        secret = Text(secret);
        var now = config.Providers ?? new();
        string? Kept(string? before, string? old) => id == null ? null : secret ?? (id == before ? old : null);
        now = service switch
        {
            "Trakt" => now with { TraktId = id, TraktSecret = Kept(now.TraktId, now.TraktSecret) },
            "AniList" when id == null || (int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0) => now with { AniListId = id },
            "MyAnimeList" => now with { MalId = id, MalSecret = Kept(now.MalId, now.MalSecret), MalRedirectUri = id == null ? null : now.MalRedirectUri ?? MalCallback },
            _ => throw new SetupException("Service")
        };
        return config with { Providers = now == new ProviderOptions() ? null : now };
    });

    private static string? Text(string? value)
    {
        value = (value ?? "").Trim();
        if (value.Length > 256 || value.Any(c => c is <= ' ' or > '~')) throw new SetupException("Service");
        return value.Length == 0 ? null : value;
    }

    internal void Turn(bool on) => store.Configure(before => before.Empty ? throw new SetupException("Empty") : (before with { Enabled = on }, on));
}
