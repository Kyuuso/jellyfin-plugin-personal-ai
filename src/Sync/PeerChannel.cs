using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed record PeerPacket(byte[] Nonce, byte[] Data, byte[] Tag);

// One channel per configured peer. HTTPS is mandatory unless an administrator accepts that peer without it.
// Whoever is on the way, such as a reverse proxy, sees routing metadata, never the shared key, the link credentials
// or the JSON, and cannot change or repeat a message.
internal sealed class PeerChannel(string local, SyncPeer peer, TimeProvider? clock = null)
{
    internal const int MaxBody = 8 * 1024 * 1024;
    // For the questions that carry no history.
    internal const int MaxSmall = 8192;
    internal const int MaxEnvelope = 4 * ((MaxBody + 2) / 3) + 1024;
    private readonly byte[] _key = peer.Key();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
    private Guid _session;
    private long _started;
    private readonly object _gate = new();
    private Guid _remote;
    private readonly SemaphoreSlim _reading = new(2, 2);
    private readonly ManualSyncLimit _large = new(clock);

    internal bool Serves(string name, SyncPeer other) => name == local && other with { Url = peer.Url, Match = peer.Match, AllowHttp = peer.AllowHttp, Join = peer.Join } == peer;

    internal Guid Remote { get { lock (_gate) return _remote; } set { lock (_gate) _remote = value; } }

    // Rotate before dropping replay state, including on restart. The two
    // servers don't need synchronized clocks.
    internal Guid Session
    {
        get
        {
            lock (_gate)
            {
                if (_session == Guid.Empty || _accepted.Count >= 8192 ||
                    _clock.GetElapsedTime(_started) >= TimeSpan.FromMinutes(5))
                {
                    _session = Guid.NewGuid();
                    _started = _clock.GetTimestamp();
                    _accepted.Clear();
                }
                return _session;
            }
        }
    }

    internal static bool Large(string operation) => operation is "Compare" or "Plan" or "Activate";

    // The session is public. Bound in-flight reads and charge failures to this configured
    // peer across operations and session rotations, before allocating a large JSON body.
    internal async Task<(int Status, PeerPacket? Packet)> Handle(string operation, Guid session, Stream body,
        Func<SyncWire, Task<SyncReply>> receive, Action<string> warn, CancellationToken ct)
    {
        var large = Large(operation);
        if (large && !_reading.Wait(0)) return (429, null);
        PeerPacket? packet;
        SyncWire? wire;
        try
        {
            if (large && !_large.TryStart(Guid.Empty)) return (429, null);
            packet = await JsonSerializer.DeserializeAsync<PeerPacket>(body, cancellationToken: ct);
            if (packet == null) return (401, null);
            if ((wire = Accept(operation, session, packet)) == null)
            {
                if (session == Session) return (401, null);
                // The session changed while the body arrived. Nothing has run yet, so the other server can send it again.
                if (large) _large.Refund(Guid.Empty);
                return (428, null);
            }
            if (large) _large.Refund(Guid.Empty);
        }
        catch (JsonException) { return (400, null); }
        catch (InvalidOperationException) { return (400, null); }
        finally { if (large) _reading.Release(); }

        try
        {
            var response = await receive(wire);
            return (200, Reply(operation, session, packet, response));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            warn(ex.GetType().Name);
            return (200, Reply(operation, session, packet, new(Error: "Unavailable")));
        }
    }

    internal PeerPacket Request(string operation, Guid session, SyncWire wire) =>
        Seal(operation, session, null, wire);

    internal SyncWire? Accept(string operation, Guid session, PeerPacket packet)
    {
        if (session != Session) return null;
        var wire = Open<SyncWire>(operation, session, null, packet);
        if (wire == null) return null;
        lock (_gate)
            return session == Session && _accepted.Add(Convert.ToHexString(packet.Nonce)) ? wire : null;
    }

    internal PeerPacket Reply(string operation, Guid session, PeerPacket request, SyncReply result) =>
        Seal(operation, session, request.Nonce, result);

    internal SyncReply? ReadReply(string operation, Guid session, PeerPacket request, PeerPacket packet) =>
        Open<SyncReply>(operation, session, request.Nonce, packet);

    // Shows that the caller holds the shared key before its large body is read. Without it, anyone who knows
    // the peer's name could use up its turns.
    internal string Proof(string operation, Guid session) => Convert.ToHexString(Prove(operation, session, true));

    internal bool Proven(string operation, Guid session, string proof)
    {
        if (proof.Length != 64 || !proof.All(char.IsAsciiHexDigit)) return false;
        return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(proof), Prove(operation, session, false));
    }

    // The same on both servers for the same account, and different for any other pair of servers.
    internal string Mark(string account)
    {
        Span<byte> key = stackalloc byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, key, [], "personal-sync/1 match"u8);
        var mark = HMACSHA256.HashData(key, System.Text.Encoding.UTF8.GetBytes(account));
        CryptographicOperations.ZeroMemory(key);
        return Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(mark);
    }

    private byte[] Prove(string operation, Guid session, bool sending)
    {
        var proof = new byte[32];
        Derive(proof, session, operation, sending, "proof");
        return proof;
    }

    private void Derive(Span<byte> key, Guid session, string operation, bool sending, string purpose) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, key, session.ToByteArray(), JsonSerializer.SerializeToUtf8Bytes(
            new[] { "personal-sync/1", sending ? local : peer.Name, sending ? peer.Name : local, operation, purpose }));

    private AesGcm Cipher(Guid session, string operation, bool sending, bool response)
    {
        Span<byte> key = stackalloc byte[32];
        Derive(key, session, operation, sending, response ? "reply" : "request");
        try { return new AesGcm(key, 16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private const int MaxClear = 64 * 1024 * 1024;

    private static byte[] Pack(byte[] json)
    {
        if (json.Length > MaxClear) throw new InvalidOperationException("Sync message too large.");
        using var packed = new MemoryStream();
        using (var stream = new BrotliStream(packed, CompressionLevel.Fastest, leaveOpen: true)) stream.Write(json);
        CryptographicOperations.ZeroMemory(json);
        return packed.ToArray();
    }

    private static ReadOnlySpan<byte> Unpack(byte[] packed, int limit)
    {
        using var stream = new BrotliStream(new MemoryStream(packed), CompressionMode.Decompress);
        using var json = new MemoryStream();
        var buffer = new byte[64 * 1024];
        // Stop at the limit. A small message can expand to a very large one.
        for (int read; (read = stream.Read(buffer)) > 0; json.Write(buffer, 0, read))
            if (json.Length + read > limit) throw new InvalidDataException();
        return json.GetBuffer().AsSpan(0, (int)json.Length);
    }

    private PeerPacket Seal<T>(string operation, Guid session, byte[]? request, T value)
    {
        // A long history repeats the same names and identifiers. Compressed, it fits within the limit.
        var clear = Pack(JsonSerializer.SerializeToUtf8Bytes(value));
        try
        {
            if (clear.Length > MaxBody) throw new InvalidOperationException("Sync message too large.");
            var packet = new PeerPacket(RandomNumberGenerator.GetBytes(12), new byte[clear.Length], new byte[16]);
            using var cipher = Cipher(session, operation, true, request != null);
            cipher.Encrypt(packet.Nonce, clear, packet.Data, packet.Tag, request);
            return packet;
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private T? Open<T>(string operation, Guid session, byte[]? request, PeerPacket packet) where T : class
    {
        if (packet is not { Nonce.Length: 12, Tag.Length: 16, Data.Length: > 0 and <= MaxBody }) return null;
        var clear = new byte[packet.Data.Length];
        try
        {
            using var cipher = Cipher(session, operation, false, request != null);
            cipher.Decrypt(packet.Nonce, packet.Data, packet.Tag, clear, request);
            return JsonSerializer.Deserialize<T>(Unpack(clear, request == null && !Large(operation) ? 64 * 1024 : MaxClear));
        }
        catch (AuthenticationTagMismatchException) { return null; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return null; }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }
}
