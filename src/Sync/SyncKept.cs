using System.Collections.Concurrent;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed record KeptState(bool Played, long Position, DateTime? At);
// What the link left in a file, and what the person had there. Without it, what they had before the link.
internal sealed record KeptWrite(KeptState After, KeptState? Before = null);
// What a person had watched here just before two administrators linked the account, to be able to go back if it was somebody else.
internal sealed record KeptHistory(Guid Link, string Peer, string Who, DateTimeOffset At, Dictionary<Guid, KeptState> States, Dictionary<Guid, KeptWrite>? Written = null);

// One file for each of those links. It never leaves this server.
internal sealed class KeptStore
{
    internal static readonly TimeSpan Life = TimeSpan.FromDays(90);
    private readonly string _folder;
    private readonly ConcurrentDictionary<(Guid Owner, Guid Link), (string Peer, string Who, DateTimeOffset At, bool Closed)> _known = new();

    internal KeptStore(string folder)
    {
        _folder = folder;
        if (!Directory.Exists(folder)) return;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
            if (Path.GetFileNameWithoutExtension(path).Split('.') is [var a, var b] && Guid.TryParseExact(a, "N", out var owner) && Guid.TryParseExact(b, "N", out var link))
                try { Learn(owner, Read(owner, link)); }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException) { }
    }

    private string File(Guid owner, Guid link) => Path.Combine(_folder, $"{owner:N}.{link:N}.json");
    private void Learn(Guid owner, KeptHistory h) => _known[(owner, h.Link)] = (h.Peer, h.Who, h.At, h.Written != null);

    internal KeptHistory Read(Guid owner, Guid link) => JsonSerializer.Deserialize<KeptHistory>(System.IO.File.ReadAllBytes(File(owner, link))) is { Peer: not null, Who: not null, States: not null } h
        && h.Link == link ? h : throw new InvalidDataException();

    internal void Save(Guid owner, KeptHistory history)
    {
        Directory.CreateDirectory(_folder);
        SafeFile.WritePrivate(File(owner, history.Link), JsonSerializer.SerializeToUtf8Bytes(history));
        Learn(owner, history);
    }

    internal bool Has(Guid owner, Guid link) => _known.ContainsKey((owner, link));
    internal (Guid Owner, Guid Link)[] All() => [.. _known.Keys];
    internal bool Old(Guid owner, Guid link) => _known.TryGetValue((owner, link), out var k) && k.At + Life < DateTimeOffset.UtcNow;
    internal bool Closed(Guid owner, Guid link) => _known.TryGetValue((owner, link), out var k) && k.Closed;

    // The last one with this server.
    internal (Guid Link, string Who, DateTimeOffset At)? Last(Guid owner, string peer) => _known.Where(k => k.Key.Owner == owner && k.Value.Peer == peer)
        .OrderByDescending(k => k.Value.At).Select(k => ((Guid, string, DateTimeOffset)?)(k.Key.Link, k.Value.Who, k.Value.At)).FirstOrDefault();

    // The link is over, and its account may be about to forget everything.
    internal void Close(Guid owner, Guid link, Dictionary<Guid, KeptWrite>? written)
    {
        if (!Has(owner, link) || Closed(owner, link)) return;
        KeptHistory kept;
        try { kept = Read(owner, link); }
        // It is damaged or gone. The person can leave all the same.
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
        {
            _known.TryRemove((owner, link), out _);
            return;
        }
        Save(owner, kept with { Written = written ?? [] });
    }

    internal void Remove(Guid owner, Guid link)
    {
        SafeFile.Erase(File(owner, link));
        _known.TryRemove((owner, link), out _);
    }

    internal Guid[] Owners() => SafeFile.Owners(_folder);

    // Also the ones that could not be read.
    internal void Erase(Guid owner)
    {
        if (Directory.Exists(_folder)) foreach (var path in Directory.GetFiles(_folder, owner.ToString("N") + ".*")) System.IO.File.Delete(path);
        foreach (var key in _known.Keys.Where(k => k.Owner == owner)) _known.TryRemove(key, out _);
    }
}
