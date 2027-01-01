using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// How a person goes back to what they had before two administrators linked the account. See KeptStore.
internal sealed partial class SyncLibrary
{
    private static KeptState Kept(UserItemData? d) => d == null ? new(false, 0, null) : new(d.Played, d.PlaybackPositionTicks, d.LastPlayedDate);

    internal void Keep(User user, Guid link, string peer, string who)
    {
        var states = new Dictionary<Guid, KeptState>();
        foreach (var played in new[] { true, false })
        {
            var items = library.GetUserRootFolder().GetItems(new InternalItemsQuery(user)
            {
                Recursive = true, IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
                IsPlayed = played ? true : null, IsResumable = played ? null : true,
                IsVirtualItem = false, CollapseBoxSetItems = false, EnableTotalRecordCount = false, IncludeOwnedItems = true
            }).Items;
            // Jellyfin says that a title is played when another of its versions is, and each file has to get its own state back.
            foreach (var part in items.SelectMany(i => i is Video v ? v.GetAllVersions().Append(i) : [i]).DistinctBy(i => i.Id).Where(i => !states.ContainsKey(i.Id)).Chunk(500))
                foreach (var (id, state) in data.GetUserDataBatch(part, user))
                    if (state.Played || state.PlaybackPositionTicks > 0 || state.LastPlayedDate != null) states[id] = Kept(state);
        }
        store.Kept.Save(user.Id, new(link, peer, who, DateTimeOffset.UtcNow, states));
    }

    // The link through which this event arrived, if what it changes has to be remembered.
    private Guid? Remembered(User user, SyncAccount account, ProgressPoint point) => point.Origin == account.Node ? null
        : account.Links.Find(l => l.Admin != null && (account.Links.Count == 1 || l.Other == point.Origin) && store.Kept.Has(user.Id, l.Id))?.Id;

    private void Note(User user, SyncAccount account, Guid link, BaseItem file, KeptState before)
    {
        if (!account.Taken.TryGetValue(link, out var taken)) account.Taken[link] = taken = [];
        var now = Kept(data.GetUserData(user, file));
        taken[file.Id] = !taken.TryGetValue(file.Id, out var last) ? new(now, before == now && !account.Local.ContainsKey(file.Id) ? null : before)
            // What the person has played since then is theirs.
            : last.After == before ? last with { After = now } : new(now, before);
    }

    // Something that is on would be saved again when it stops.
    internal bool Watching(User user) => sessions.Sessions.Any(s => s.ContainsUser(user.Id) && s.NowPlayingItem != null);

    // Only the files that still have what the link left in them. Whatever the person has watched since then stays.
    internal (int Restored, int Left) Restore(User user, KeptHistory kept)
    {
        var (restored, left) = (0, 0);
        var written = kept.Written ?? [];
        foreach (var part in written.Chunk(WritesAtOnce))
        {
            var files = part.Select(w => library.GetItemById(w.Key)).OfType<BaseItem>().ToArray();
            Import(user, files, true, () =>
            {
                foreach (var file in files)
                {
                    var (after, before) = (written[file.Id].After, written[file.Id].Before ?? kept.States.GetValueOrDefault(file.Id) ?? new(false, 0, null));
                    if (before == after || data.GetUserData(user, file) is not { } now) continue;
                    if (Kept(now) != after) { left++; continue; }
                    data.SaveUserData(user, file, new UserItemData
                    {
                        Key = now.Key, AudioStreamIndex = now.AudioStreamIndex, SubtitleStreamIndex = now.SubtitleStreamIndex, IsFavorite = now.IsFavorite, Rating = now.Rating,
                        PlayCount = now.PlayCount, Played = before.Played, PlaybackPositionTicks = before.Position, LastPlayedDate = before.At
                    }, UserDataSaveReason.Import, CancellationToken.None);
                    restored++;
                }
                return true;
            });
        }
        return (restored, left);
    }
}
