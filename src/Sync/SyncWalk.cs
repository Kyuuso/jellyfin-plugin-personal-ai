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

    // The next routes skip these accounts.
    internal void Include(IEnumerable<Guid> nodes)
    {
        _seen.UnionWith(nodes);
        _reached.UnionWith(nodes);
    }

    // The next routes ask these accounts again, since the rules of each route let different activity through.
    // A direct neighbor is still asked only once, so eight accounts need at most 22 requests. Only its own link can say that
    // it was asked.
    internal void Reach(Guid from, IEnumerable<Guid> nodes) => _reached.UnionWith(nodes.Where(n => !Targets.Contains(n)).Append(from));
}

// The preview of a link can reach an account through several routes, each with part of the activity. This joins the
// parts, as a poll does, so the last count of an account is the complete one.
internal sealed class PreviewParts(TimeProvider? clock = null)
{
    internal const int Limit = 16;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly List<(Guid Walk, Guid Owner, SyncFrame Frame, long At)> _rows = [];

    internal SyncFrame Add(Guid walk, Guid owner, SyncFrame part)
    {
        lock (_rows)
        {
            Expire();
            var i = _rows.FindIndex(r => r.Walk == walk && r.Owner == owner);
            if (i >= 0)
            {
                part = SyncFrame.Join([_rows[i].Frame, part]);
                // By all the routes together, only what each side of the new link has.
                if (part.Points.Length > 2 * SyncFrame.Limit || part.Nodes.Length > 2 * SyncFrame.MaxNodes) throw new InvalidOperationException("TooLarge");
                _rows.RemoveAt(i);
            }
            else if (_rows.Count == Limit) _rows.RemoveAt(0);
            _rows.Add((walk, owner, part, _clock.GetTimestamp()));
            return part;
        }
    }

    internal void Expire()
    {
        lock (_rows) _rows.RemoveAll(r => _clock.GetElapsedTime(r.At) > TimeSpan.FromMinutes(1));
    }
}

// Links are asked one after another within one time budget. The ones that answer slowly go after the others, and
// the ones that do not answer go last. Among equals, the one that has waited longest goes first. A link that ran
// out of time because of others keeps its place. Without this, a server that is off could block the rest on every poll.
internal sealed class LinkPace(TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (int Group, long At)> _slow = new();

    internal long Start() => _clock.GetTimestamp();
    internal (int Group, long At) Of(Guid link) => _slow.GetValueOrDefault(link);

    // Seven links of less than a second always fit. Returns whether this one left less time for the next.
    internal bool Stop(Guid link, long start, bool answered, bool conclusive)
    {
        var slow = _clock.GetElapsedTime(start) >= TimeSpan.FromSeconds(1);
        if (answered && !slow) _slow.TryRemove(link, out _);
        else if (answered) _slow[link] = (1, _clock.GetTimestamp());
        else if (slow && conclusive) _slow[link] = (2, _clock.GetTimestamp());
        else if (slow) _slow.TryAdd(link, (1, 0));
        return slow;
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

// Polls every account at its own pace. One that waits for a slow server must not delay the others, nor run twice at once.
internal sealed class AccountPolls(int parallel, Func<Guid, Task> poll) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(parallel);
    private readonly Dictionary<Guid, Task> _running = [];

    internal void Start(IEnumerable<Guid> owners, CancellationToken ct)
    {
        foreach (var owner in owners)
            if (!_running.TryGetValue(owner, out var last) || last.IsCompleted)
                _running[owner] = Task.Run(() => Run(owner, ct), CancellationToken.None);
    }

    internal Task Stop() => Task.WhenAll(_running.Values);
    public void Dispose() => _slots.Dispose();

    private async Task Run(Guid owner, CancellationToken ct)
    {
        try { await _slots.WaitAsync(ct); }
        catch (OperationCanceledException) { return; }
        try { await poll(owner); }
        finally { _slots.Release(); }
    }
}
