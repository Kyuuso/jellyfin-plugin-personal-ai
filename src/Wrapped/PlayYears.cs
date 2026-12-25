namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// Hours only, and the place of who asks. Nothing here can say who the others are.
internal sealed record PlayRanking(double[] Hours, int Place);

internal static class PlayYears
{
    internal static DateTime Local(DateTime time, TimeZoneInfo zone) => TimeZoneInfo.ConvertTimeFromUtc(time, zone);

    // The files go by UTC, so the first and last hours of a year can be in the one next to it.
    private static IEnumerable<PlayRow> Near(PlayStore store, Guid owner, int year) =>
        Enumerable.Range(year - 1, 3).Where(y => y is > 0 and < 10000).SelectMany(y => store.Read(owner, y));

    // The browser cuts the year in its own time zone, so it needs a day more on each side.
    internal static PlayRow[] Rows(PlayStore store, Guid owner, int year) => Rows(Near(store, owner, year), year);

    internal static PlayRow[] Rows(IEnumerable<PlayRow> all, int year)
    {
        var (from, to) = (new DateTime(year, 1, 1).AddDays(-1), new DateTime(year, 12, 31).AddDays(2));
        return [.. all.Where(r => r.Start >= from && r.Start < to).OrderBy(r => r.Start)];
    }

    // What was finished before or after that. Without it, a film finished in January would look abandoned.
    internal static PlayRow[] Finished(PlayStore store, Guid owner, int year, PlayRow[] rows) =>
        Finished(store.Years(owner).SelectMany(y => store.Read(owner, y)), rows);

    internal static PlayRow[] Finished(IEnumerable<PlayRow> all, PlayRow[] rows)
    {
        var started = rows.Where(r => !r.Finished && r.Type != "Audio").SelectMany(Names).ToHashSet();
        var known = rows.Select(r => r.Id).ToHashSet();
        return started.Count == 0 ? [] : [.. all.Where(r => r.Finished && !known.Contains(r.Id) && r.Type != "Audio" && Names(r).Any(started.Contains))];
    }

    private static IEnumerable<string> Names(PlayRow row)
    {
        if (row.Item != null) yield return row.Item;
        yield return row.Type == "Episode" ? $"{row.Type}/{row.Season}/{row.Episode}" : $"{row.Type}/{ImportInput.TitleKey(row.Title)}";
        foreach (var id in row.Type == "Episode" ? [] : row.ProviderIds) yield return id.Key + "/" + id.Value;
    }

    // Null when it cannot be read now.
    internal static int[]? With(PlayStore store, Guid owner, TimeZoneInfo zone)
    {
        try { return [.. store.Years(owner).SelectMany(y => store.Read(owner, y)).Select(r => Local(r.Start, zone).Year).Distinct().Order()]; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // With fewer than three people, each one would know who the others are. If one of them cannot be read now, the place would be wrong.
    internal static PlayRanking? Ranking(PlayStore store, Guid owner, IEnumerable<Guid> users, int year, TimeZoneInfo zone)
    {
        try { return Places(store, owner, users, year, zone); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static PlayRanking? Places(PlayStore store, Guid owner, IEnumerable<Guid> users, int year, TimeZoneInfo zone)
    {
        var all = users.Distinct().Where(user => store.Settings(user)?.Enabled == true).Select(user => (User: user, Seconds: Near(store, user, year)
            .Where(r => r.Type != "Audio" && Local(r.Start, zone).Year == year).Sum(r => (long)r.Seconds)))
            // Who asks goes first in a tie. The order never depends on who the others are.
            .OrderByDescending(u => u.Seconds).ThenByDescending(u => u.User == owner).ToArray();
        var place = Array.FindIndex(all, u => u.User == owner);
        return all.Length < 3 || place < 0 ? null : new([.. all.Select(u => Math.Round(u.Seconds / 3600d, 1))], place + 1);
    }
}
