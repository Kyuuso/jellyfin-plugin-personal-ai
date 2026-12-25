using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// "Alt" says in words what the picture shows.
internal sealed record PlayLinkPage(string Key, string Alt);

// "Guest" is somebody without an account, and then "Owner" is the administrator who shared it. "Music" says whether its video has
// any, and it is null when there is no video.
internal sealed record PlayLink(Guid Id, string Token, Guid Owner, Guid? Guest, string Name, int Year, DateTime Expires, PlayLinkPage[] Pages, bool? Music = null);

// DataPath/personal-ai/wrapped/links/<id>/link.json, with the picture of each screen and the video next to it. A link has nothing else:
// Jellyfin plays a song without a password for whoever knows its ID, so no ID of the library can go out with them.
internal sealed class PlayLinks(string folder, TimeProvider clock)
{
    internal static readonly TimeSpan Life = TimeSpan.FromDays(30);
    private readonly Lock _gate = new();
    private List<PlayLink>? _known;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private string Folder(Guid id) => Path.Combine(folder, id.ToString("N"));
    private string LinkFile(Guid id) => Path.Combine(Folder(id), "link.json");
    private string ImageFile(Guid id, int page) => Path.Combine(Folder(id), page + ".jpg");

    // Call it holding the lock. A file that cannot be read now throws, and the next call tries again.
    private List<PlayLink> Load()
    {
        if (_known != null) return _known;
        var found = new List<PlayLink>();
        foreach (var id in SafeFile.Owners(folder))
            try
            {
                if (JsonSerializer.Deserialize<PlayLink>(File.ReadAllBytes(LinkFile(id))) is { Token.Length: > 0, Name: not null, Pages: not null } link
                    && link.Id == id) found.Add(link);
            }
            // Half of one that was being made or withdrawn. Clean takes it away.
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException) { }
        return _known = found;
    }

    // One for each person and year. Making it again changes the pictures and the date, and the address already sent still works.
    internal PlayLink Create(Guid owner, Guid? guest, string name, int year, IReadOnlyList<(PlayLinkPage Page, byte[] Image)> pages)
    {
        lock (_gate)
        {
            var known = Load();
            var old = known.Find(l => l.Year == year && l.Guest == guest && (guest != null || l.Owner == owner));
            var token = old?.Expires > Now ? old.Token : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            if (old != null) Drop(old);
            var link = new PlayLink(Guid.NewGuid(), token, owner, guest, name, year, Now + Life, [.. pages.Select(p => p.Page)]);
            Directory.CreateDirectory(Folder(link.Id));
            for (var i = 0; i < pages.Count; i++) File.WriteAllBytes(ImageFile(link.Id, i), pages[i].Image);
            // The last one, because without it there is no link.
            SafeFile.Write(LinkFile(link.Id), JsonSerializer.SerializeToUtf8Bytes(link));
            known.Add(link);
            return link;
        }
    }

    internal PlayLink[] List()
    {
        lock (_gate) return [.. Load().Where(l => l.Expires > Now)];
    }

    internal Guid[] Owners()
    {
        lock (_gate) return [.. Load().Select(l => l.Owner).Distinct()];
    }

    internal PlayLink? Find(string token)
    {
        var asked = Encoding.UTF8.GetBytes(token);
        lock (_gate) return Load().Find(l => l.Expires > Now && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(l.Token), asked));
    }

    // Null when it was withdrawn meanwhile.
    internal byte[]? Image(PlayLink link, int page)
    {
        if (page < 0 || page >= link.Pages.Length) return null;
        try { return File.ReadAllBytes(ImageFile(link.Id, page)); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    // Where its video is made, next to the pictures. Null when it was withdrawn meanwhile.
    internal string? Place(Guid id)
    {
        lock (_gate) return Load().Exists(l => l.Id == id) ? Folder(id) : null;
    }

    internal string Film(PlayLink link) => Path.Combine(Folder(link.Id), "film.mp4");

    // The video is ready.
    internal void Filmed(Guid id, bool music)
    {
        lock (_gate)
        {
            var at = Load().FindIndex(l => l.Id == id);
            if (at < 0) return;
            var link = _known![at] with { Music = music };
            SafeFile.Write(LinkFile(id), JsonSerializer.SerializeToUtf8Bytes(link));
            _known[at] = link;
        }
    }

    // One that cannot be withdrawn now does not leave the rest working.
    internal bool Remove(Predicate<PlayLink> which)
    {
        lock (_gate)
        {
            var found = Load().FindAll(which);
            Exception? failed = null;
            foreach (var link in found)
                try { Drop(link); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = ex; }
            return failed == null ? found.Count > 0 : throw failed;
        }
    }

    private void Drop(PlayLink link)
    {
        // Before the rest, so that it does not come back when Jellyfin starts.
        if (Directory.Exists(Folder(link.Id))) File.Delete(LinkFile(link.Id));
        _known!.Remove(link);
        Discard(link.Id);
    }

    private void Discard(Guid id)
    {
        try { if (Directory.Exists(Folder(id))) Directory.Delete(Folder(id), true); }
        // A picture that is being sent. Nobody can ask for it any more, and Clean takes it away.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal void Clean()
    {
        Remove(l => l.Expires <= Now);
        lock (_gate)
            foreach (var id in SafeFile.Owners(folder).Except(Load().Select(l => l.Id))) Discard(id);
    }
}
