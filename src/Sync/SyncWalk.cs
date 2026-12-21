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

    internal void Include(IEnumerable<Guid> nodes)
    {
        _seen.UnionWith(nodes);
        _reached.UnionWith(nodes);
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
