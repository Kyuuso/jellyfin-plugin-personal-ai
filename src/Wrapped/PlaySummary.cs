using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// What wrapped.js needs to count and draw a year, for the profile and for the videos that are made without it.
internal sealed class PlaySummary(PlayStore store, PlayGuests guests, PlayLibrary titles, IUserManager users, ILibraryManager library, IUserDataManager userData,
    IDbContextFactory<JellyfinDbContext> database)
{
    // Null for somebody who does not have it on.
    internal object? Of(User user, int year)
    {
        if (!store.Enabled(user.Id)) return null;
        var rows = PlayYears.Rows(store, user.Id, year);
        return Answer(user.Username, year, rows, PlayYears.Finished(store, user.Id, year, rows), user,
            PlayYears.Ranking(store, user.Id, users.GetUsersIds(), year, TimeZoneInfo.Local));
    }

    // Of somebody without an account, with the covers and the music that "viewer" can see.
    internal object Of(PlayGuest guest, int year, User viewer)
    {
        var all = guests.Read(guest.Id);
        var rows = PlayYears.Rows(all, year);
        return Answer(guest.Name, year, rows, PlayYears.Finished(all, rows), viewer, null);
    }

    private object Answer(string name, int year, PlayRow[] rows, PlayRow[] finished, User viewer, PlayRanking? ranking)
    {
        var ids = rows.SelectMany(r => new[] { r.Item, r.SeriesItem }).Distinct().Select(i => Guid.TryParse(i, out var id) ? id : Guid.Empty)
            .Where(i => i != Guid.Empty).ToArray();
        // Covers and music only of what this account can see now.
        var visible = new ImportCatalog(library, userData, database, viewer).Visible(ids, [BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Audio]);
        var themes = titles.Themes(visible.Keys.ToHashSet());
        return new
        {
            Name = name, Year = year, Rows = rows, Finished = finished, Visible = visible.Keys.Select(i => i.ToString("N")).ToArray(), Ranking = ranking,
            Themes = themes.ToDictionary(t => t.Key.ToString("N"), t => t.Value.ToString("N"))
        };
    }

    // The file of the first of these songs that this account can see. A theme song is seen by who sees its title.
    internal string? Song(IEnumerable<Guid>? tracks, User user) => tracks?.Select(track => library.GetItemById(track) is Audio { Path: { Length: > 0 } path } song
        && (song.OwnerId == Guid.Empty ? song : library.GetItemById(song.OwnerId))?.IsVisibleStandalone(user) == true && File.Exists(path) ? path : null)
        .FirstOrDefault(path => path != null);
}
