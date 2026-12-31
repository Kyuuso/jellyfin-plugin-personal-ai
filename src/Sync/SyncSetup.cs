using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// The page translates the code. It never carries a secret.
internal sealed class SetupException(string code) : Exception(code);

// What the administrator of the other server pastes there. It carries everything that server needs, so it is as private
// as the shared key.
internal sealed record PairingCode(string From, string Url, string To, string Secret)
{
    private const string Prefix = "PSYNC1-";

    internal string Write() => Prefix + WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(this));

    internal static PairingCode Read(string? text, bool http = false)
    {
        // A chat may split a long line.
        var packed = string.Concat((text ?? "").Where(c => !char.IsWhiteSpace(c)));
        try
        {
            if (packed.Length is > 7 and <= 2048 && packed.StartsWith(Prefix, StringComparison.Ordinal)
                && JsonSerializer.Deserialize<PairingCode>(WebEncoders.Base64UrlDecode(packed[Prefix.Length..])) is { } code
                && SyncSetup.Peer(code.From, SyncSetup.Address(code.Url, true), code.Secret, code.To) is var peer && peer.Valid())
                return peer.AllowHttp && !http ? throw new SetupException("CodeHttp") : code with { Url = peer.Url };
        }
        catch (Exception ex) when (ex is FormatException or JsonException or SetupException { Message: not "CodeHttp" }) { }
        throw new SetupException("Code");
    }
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
            var peer = Peer(name, there, SyncStore.Secret());
            return (config with { Peers = [.. config.Peers!, peer] }, new PairingCode(config.Name, here, name, peer.Secret).Write());
        });
    }

    // The previous code and the connection that used it stop working.
    internal string Renew(string server, string? name, string? own, bool http = false)
    {
        var here = Address(own, http);
        return Save(server, config =>
        {
            var index = Find(config, name);
            var peer = config.Peers![index] with { Secret = SyncStore.Secret() };
            return (With(config, index, peer), new PairingCode(peer.Local(config), here, peer.Name, peer.Secret).Write());
        });
    }

    internal string Accept(string server, string? text, bool http = false)
    {
        var code = PairingCode.Read(text, http);
        return Save(server, config =>
        {
            // The same code twice, or the code that was made here.
            if (config.Peers!.FirstOrDefault(p => SyncStore.Equal(p.Secret, code.Secret)) is { } same)
                throw new SetupException(same.Name == code.From && same.Url == code.Url ? "CodeUsed" : "CodeOwn");
            var peer = Peer(code.From, code.Url, code.Secret, code.To);
            // A new code for a server that is already here. Its accounts stay linked.
            if (Array.FindIndex(config.Peers!, p => p.Name == code.From && p.Url.TrimEnd('/') == code.Url) is >= 0 and var known)
                return (With(config, known, Tidy(config, peer with { Match = config.Peers![known].Match })), peer.Name);
            // Two servers that call themselves the same. The other one has already chosen another name for this one.
            if (config.Name.Equals(code.From, StringComparison.OrdinalIgnoreCase)) config = Named(config, Suggest(code.To, Names(config).Append(code.From)));
            Room(config, peer.Name, peer.Url);
            return (config with { Peers = [.. config.Peers!, Tidy(config, peer)] }, peer.Name);
        });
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
