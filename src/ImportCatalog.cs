using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.PersonalAI;

internal sealed record MatchResult(int Index, string Status, string? Id = null, string? Title = null);

internal sealed class ImportCatalog(ILibraryManager library, IUserDataManager data,
    IDbContextFactory<JellyfinDbContext> database, User user)
{
    internal Dictionary<Guid, BaseItem> Visible(Guid[] ids, BaseItemKind[]? kinds = null)
    {
        if (ids.Length == 0) return [];
        var query = new InternalItemsQuery(user)
        {
            Recursive = true, IsVirtualItem = false, CollapseBoxSetItems = false, EnableTotalRecordCount = false,
            IncludeItemTypes = kinds ?? [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode]
        };
        // As in the ratings feed, scope to this account before adding explicit IDs.
        library.ConfigureUserAccess(query, user);
        if (query.TopParentIds.Length == 0) return [];
        query.ItemIds = ids;
        return library.GetUserRootFolder().GetItems(query).Items
            .Where(item => item.IsVisibleStandalone(user)
                && (item is not Episode episode || episode.Series?.IsVisibleStandalone(user) == true))
            .ToDictionary(item => item.Id);
    }

    // Versions in different libraries appear apart, and are still one title: the main one, or the first of the others when the
    // main one is not among them.
    internal static BaseItem[] Whole(IEnumerable<BaseItem> found) => [.. found.GroupBy(Group)
        .Select(g => g.FirstOrDefault(i => i.Id == g.Key) ?? g.MinBy(i => i.Id)!)];
    internal static Guid Group(BaseItem item) => item is Video { PrimaryVersionId: { } main } ? main : item.Id;

    private static string Title(BaseItem item) => item is Episode ep
        ? $"{ep.Series?.Name} · S{ep.ParentIndexNumber:00}E{ep.IndexNumber:00} · {ep.Name}"
        : item.ProductionYear is int year ? $"{item.Name} ({year})" : item.Name;

    private static string Identity(BaseItem item)
    {
        var ids = Recommendations.ExternalIds(item.ProviderIds);
        var parent = item is Episode episode ? episode.SeriesId.ToString("N") : "";
        return parent + "|" + string.Join("|", (ids ?? []).OrderBy(k => k.Key).Select(k => k.Key + "=" + k.Value));
    }

    private static bool Matches(ImportInput input, BaseItem item, bool partial = false)
    {
        if (input.Type != item.GetType().Name) return false;
        if (input.Title != null) return input.MatchesTitle(item.Name, item.OriginalTitle, item.ProductionYear);
        if (input.ProviderIds == null) return true;
        var ids = Recommendations.ExternalIds(item.ProviderIds);
        if (ids == null) return false;
        var wanted = Recommendations.ExternalIds(input.ProviderIds)!;
        if (!partial) return wanted.All(k => ids.GetValueOrDefault(k.Key) == k.Value);
        var shared = wanted.Where(k => ids.ContainsKey(k.Key)).ToArray();
        return shared.Length > 0 && shared.All(k => ids[k.Key] == k.Value);
    }

    // Services list every ID they know. With partial, a title missing some of them still matches if the shared IDs agree.
    internal (MatchResult[] Results, ImportRow[] Rows) Resolve(ImportInput[] inputs, bool edit, bool partial = false)
    {
        var ids = inputs.Where(i => i.Id != null).Select(i => Guid.Parse(i.Id!)).ToHashSet();
        var titles = inputs.Where(i => i.Title != null).Select(i => (i.Year, ImportInput.TitleKey(i.Title))).ToHashSet();
        if (titles.Count > 0)
        {
            // Metadata only. Check access on the exact candidate IDs before deciding ambiguity.
            var years = titles.Select(t => t.Year).Distinct().ToArray();
            using var db = database.CreateDbContext();
            var candidates = db.Set<BaseItemEntity>().AsNoTracking()
                .Where(m => years.Contains(m.ProductionYear) && m.Type == typeof(MediaBrowser.Controller.Entities.Movies.Movie).FullName)
                .Select(m => new { m.Id, m.Name, m.OriginalTitle, m.ProductionYear }).AsEnumerable()
                .Where(m => titles.Contains((m.ProductionYear, ImportInput.TitleKey(m.Name)))
                    || titles.Contains((m.ProductionYear, ImportInput.TitleKey(m.OriginalTitle))))
                .Select(m => m.Id).Take(5001).ToArray();
            if (candidates.Length > 5000) throw new InvalidDataException("Too many matching titles");
            ids.UnionWith(candidates);
        }
        var values = inputs.Where(i => i.Id == null && i.ProviderIds != null).SelectMany(i => i.ProviderIds!.Values).Distinct().ToArray();
        if (values.Length > 0)
        {
            using var db = database.CreateDbContext();
            // The database supplies candidates only. Resolve provider names, types and access below.
            var candidates = db.Set<BaseItemProvider>().AsNoTracking().Where(p => values.Contains(p.ProviderValue))
                .Select(p => p.ItemId).Distinct().Take(5001).ToArray();
            if (candidates.Length > 5000) throw new InvalidDataException("Too many matching IDs");
            ids.UnionWith(candidates);
        }

        var visible = Visible(ids.ToArray());
        var results = inputs.Select((input, index) =>
        {
            if (input.Id != null)
                return visible.TryGetValue(Guid.Parse(input.Id), out var local) && Matches(input, local)
                    ? new MatchResult(index, "Matched", local.Id.ToString("N"), Title(local))
                    : new MatchResult(index, "Unmatched");
            var found = visible.Values.Where(item => Matches(input, item, partial)).ToArray();
            // Unless the main one has the identifiers of another title.
            if (!found.Any(item => library.GetItemById(Group(item)) is { } main && main.IsVisibleStandalone(user) && !Matches(input, main, partial))) found = Whole(found);
            return found.Length switch
            {
                1 => new MatchResult(index, "Matched", found[0].Id.ToString("N"), Title(found[0])),
                0 => new MatchResult(index, "Unmatched"),
                _ => new MatchResult(index, "Ambiguous")
            };
        }).ToArray();
        if (!edit) return (results, []);

        // A mark is of the whole title, also when two of its versions appear apart.
        foreach (var title in results.Where(r => r.Id != null && inputs[r.Index].Played != null).GroupBy(r => visible[Guid.Parse(r.Id!)] is Video
            { PrimaryVersionId: { } main } ? main.ToString("N") : r.Id!).Where(g => g.Count() > 1).ToArray())
        {
            var one = title.Select(r => inputs[r.Index].Played).Distinct().Count() > 1 ? null : (title.FirstOrDefault(r => r.Id == title.Key) ?? title.First()).Id;
            foreach (var version in title.Where(r => r.Id != one)) results[version.Index] = new(version.Index, "Duplicate");
        }

        var rows = new List<ImportRow>();
        var states = data.GetUserDataBatch(results.Where(r => r.Id != null)
            .Select(r => visible[Guid.Parse(r.Id!)]).DistinctBy(i => i.Id).ToArray(), user);
        foreach (var group in results.Where(r => r.Id != null).GroupBy(r => r.Id!))
        {
            if (group.Count() > 1)
            {
                foreach (var duplicate in group) results[duplicate.Index] = new(duplicate.Index, "Duplicate");
                continue;
            }

            var match = group.Single();
            var item = visible[Guid.Parse(group.Key)];
            var input = inputs[match.Index];
            var before = Snapshot(states[item.Id]).ForProposal(input);
            var row = new ImportRow(item.Id, item.GetType().Name, match.Title!, Identity(item), before, before.Apply(input));
            if (input.Played == false && !before.Played) row = row with { Versions = Versions.Others(data, item, user, false) };
            rows.Add(row);
        }
        return (results, rows.ToArray());
    }

    // Without a change in the mark, nothing changes in the others either. The user may have made that change since the proposal.
    internal ImportRow WithVersions(ImportRow row, BaseItem item)
    {
        var now = row.Shown().Played == row.After.Played ? row : row with { Versions = Versions.Others(data, item, user, row.After.Played) };
        return now.Shown().Played == now.After.Played ? now with { Versions = null } : now;
    }

    internal void WriteVersions(ImportRow row, bool undo)
    {
        foreach (var version in row.Versions ?? []) Versions.Write(data, library, user, version, row.After.Played, undo);
    }

    private UserItemData Current(BaseItem item) => data.GetUserDataBatch([item], user)[item.Id];

    private static Taste Snapshot(UserItemData state) => new(state.Rating, state.IsFavorite, state.Played,
        state.PlayCount, state.PlaybackPositionTicks, state.LastPlayedDate);

    internal static bool SameItem(ImportRow row, BaseItem item) =>
        row.Type == item.GetType().Name && row.Title == Title(item) && row.Identity == Identity(item);

    internal bool Transition(ImportRow row, BaseItem item, bool undo, bool save, bool recovering)
    {
        var current = Current(item);
        var from = undo ? row.After : row.Before;
        var to = undo ? row.Before : row.After;
        var snapshot = Snapshot(current);
        // Only another version changes, so the marks of this one stay the same. It must not have been played since then.
        if (row.Shown() != row.Before && (snapshot.Played, snapshot.Position, snapshot.LastPlayed) != (row.Before.Played, row.Before.Position, row.Before.LastPlayed))
            return false;
        var next = snapshot.Transition(from, to);
        // After a restart a write-ahead entry may not have reached Jellyfin, or may already be undone.
        if (next == null) return recovering && snapshot.Transition(to, from) != null;
        if (!save || next == snapshot) return true;
        var updated = new UserItemData
        {
            Key = current.Key, AudioStreamIndex = current.AudioStreamIndex, SubtitleStreamIndex = current.SubtitleStreamIndex,
            IsFavorite = next.Favorite, Rating = next.Rating, Played = next.Played, PlayCount = next.PlayCount,
            PlaybackPositionTicks = next.Position, LastPlayedDate = next.LastPlayed
        };
        // Jellyfin refreshes UserData on the instance passed to SaveUserData. Use the same
        // cached instance as the item detail page, not a detached search result.
        var target = library.GetItemById(item.Id);
        if (target == null || !SameItem(row, target) || !target.IsVisibleStandalone(user)) return false;
        data.SaveUserData(user, target, updated, UserDataSaveReason.Import, CancellationToken.None);
        return true;
    }
}
