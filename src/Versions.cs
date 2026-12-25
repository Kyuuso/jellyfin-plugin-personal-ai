using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.PersonalAI;

// Jellyfin groups several files of a title as versions, each with its own data, and shows them as one title.
internal static class Versions
{
    // As Jellyfin shows them: a title is played when another of its versions was, on the later of both dates.
    internal static Dictionary<Guid, UserItemData> Shown(IUserDataManager data, IReadOnlyList<BaseItem> items, User user)
    {
        var states = new Dictionary<Guid, UserItemData>(data.GetUserDataBatch(items, user));
        foreach (var (id, last) in data.GetResumeUserDataBatch(items, user))
            if (last.VersionId != id && states.TryGetValue(id, out var own)) states[id] = Merge(own, last.UserData);
        return states;
    }

    private static UserItemData Merge(UserItemData own, UserItemData last) => new()
    {
        Key = own.Key, Rating = own.Rating, IsFavorite = own.IsFavorite, Played = own.Played || last.Played,
        PlayCount = Math.Max(own.PlayCount, last.PlayCount),
        PlaybackPositionTicks = last is { Played: true, PlaybackPositionTicks: 0 } ? 0 : own.PlaybackPositionTicks,
        LastPlayedDate = last.LastPlayedDate > (own.LastPlayedDate ?? DateTime.MinValue) ? last.LastPlayedDate : own.LastPlayedDate
    };

    // The other versions that change when this title is marked or cleared, as they are now. Like Jellyfin, all of them.
    internal static VersionState[] Others(IUserDataManager data, BaseItem item, User user, bool played) => item is not Video video ? []
        : [.. video.GetAllVersions().Where(v => v.Id != item.Id).Select(v => (v.Id, State: data.GetUserData(user, v)))
            .Where(v => v.State != null && (v.State.Played != played || v.State.PlaybackPositionTicks != 0))
            .Select(v => new VersionState(v.Id, v.State!.Played, v.State.PlaybackPositionTicks, v.State.LastPlayedDate))];

    // What was played since then in one of them stays.
    internal static void Write(IUserDataManager data, ILibraryManager library, User user, VersionState old, bool played, bool undo)
    {
        if (library.GetItemById(old.Id) is not Video version || data.GetUserData(user, version) is not { } now || now.LastPlayedDate != old.LastPlayed) return;
        var (from, to) = ((old.Played, old.Position), (played, 0L));
        if (undo) (from, to) = (to, from);
        if ((now.Played, now.PlaybackPositionTicks) == from)
            data.SaveUserData(user, version, new UpdateUserItemDataDto { Played = to.Item1, PlaybackPositionTicks = to.Item2 }, UserDataSaveReason.Import);
    }
}
