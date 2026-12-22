namespace Jellyfin.Plugin.PersonalAI.Sync;

// Reserve direct neighbors first. Descendants return the nodes they reached so
// the next sibling can skip the entire visited subtree, even in a dense mesh.
internal sealed class SyncWalk
{
    internal const int Budget = 11000;
    private readonly HashSet<Guid> _seen;
    private readonly HashSet<Guid> _reached;
    private readonly TimeProvider _clock;
    private readonly long _start;
    private readonly int _budget;

    internal SyncWalk(Guid self, Guid[] visited, IEnumerable<Guid> neighbors, int budget, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _start = _clock.GetTimestamp();
        _budget = Math.Clamp(budget, 0, Budget);
        _seen = [.. visited, self];
        _reached = [self];
        Targets = neighbors.Where(n => !_seen.Contains(n)).Distinct().ToArray();
        _seen.UnionWith(Targets);
    }

    internal Guid[] Targets { get; }
    internal Guid[] Reached => _reached.ToArray();
    internal int Remaining => Math.Max(0, _budget - (int)_clock.GetElapsedTime(_start).TotalMilliseconds);
    internal int ChildBudget => Math.Max(0, Remaining - 500);

    internal bool TryVisit(Guid target, out Guid[] visited)
    {
        visited = _seen.Where(n => n != target).ToArray();
        return !_reached.Contains(target) && visited.Length < 8 && ChildBudget > 0;
    }

    // A direct neighbor that was not asked may still be reached through another one.
    internal void Release(Guid target) => _seen.Remove(target);

    internal void Include(IEnumerable<Guid> nodes)
    {
        _seen.UnionWith(nodes);
        _reached.UnionWith(nodes);
    }
}

// Links are asked one after another within one time budget. The ones that took long last time go last, so
// that a server that is off does not leave the others without time on every poll. Links that were not asked
// in time count as fast. Short times count the same, to keep the usual order and the frames cached for it.
internal sealed class LinkPace(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> _slow = new();

    internal long Start() => _clock.GetTimestamp();
    internal int Of(Guid link) => _slow.GetValueOrDefault(link);
    internal void Skipped(Guid link) => _slow.TryRemove(link, out _);
    internal void Stop(Guid link, long start)
    {
        var steps = (int)(_clock.GetElapsedTime(start).TotalSeconds / 2);
        if (steps == 0) Skipped(link);
        else _slow[link] = steps;
    }
}

// Most polls find nothing new. The caller names the snapshot it already holds and the origin still
// builds the current one, but only sends it if it changed. Without that live answer nothing is reused.
internal sealed class FrameCache(TimeProvider? clock = null)
{
    internal sealed record Held(Guid Link, string Path, string Digest, SyncFrame Frame, long Used);

    // The same link returns a different frame for each set of accounts the walk has already visited.
    internal const int Limit = 4;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly List<Held> _rows = [];

    internal static string Digest(SyncFrame frame) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(frame)));

    private static string Key(Guid[] path) => string.Join(',', path.Order());

    internal Held? Find(Guid link, Guid[] path)
    {
        var key = Key(path);
        lock (_rows) return _rows.Find(r => r.Link == link && r.Path == key);
    }

    // Uses the row named in the request, since another poll may have replaced it meanwhile.
    internal SyncReply Restore(Guid link, Guid[] path, Held? named, SyncReply reply)
    {
        if (reply is not { Error: null, Digest.Length: 64 }) return reply;
        var frame = reply.Frame ?? (named?.Digest == reply.Digest ? named.Frame : null);
        if (frame == null) return reply;
        var key = Key(path);
        lock (_rows)
        {
            var now = _clock.GetTimestamp();
            _rows.RemoveAll(r => (r.Link == link && r.Path == key) || _clock.GetElapsedTime(r.Used, now) > TimeSpan.FromMinutes(10));
            _rows.Add(new(link, key, reply.Digest, frame, now));
            if (_rows.Count(r => r.Link == link) > Limit) _rows.Remove(_rows.First(r => r.Link == link));
        }
        return reply with { Frame = frame };
    }
}

internal sealed class ManualSyncLimit(TimeProvider? time = null, int capacity = 4, int refillSeconds = 3)
{
    private readonly TimeProvider _clock = time ?? TimeProvider.System;
    private readonly Dictionary<Guid, (long At, double Tokens)> _limits = [];

    internal void Refund(Guid owner)
    {
        lock (_limits)
            if (_limits.TryGetValue(owner, out var state))
                _limits[owner] = (state.At, Math.Min(capacity, state.Tokens + 1));
    }

    internal bool TryStart(Guid owner)
    {
        lock (_limits)
        {
            var now = _clock.GetTimestamp();
            var tokens = _limits.TryGetValue(owner, out var state)
                ? Math.Min(capacity, state.Tokens + _clock.GetElapsedTime(state.At, now).TotalSeconds / refillSeconds) : capacity;
            if (tokens < 1) return false;
            _limits[owner] = (now, tokens - 1);
            return true;
        }
    }
}
