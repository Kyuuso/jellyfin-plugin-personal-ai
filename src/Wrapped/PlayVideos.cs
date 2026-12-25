using System.Globalization;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// "Secret" is what makes the ID of the video in Jellyfin, which plays a file for whoever knows its ID.
internal sealed record PlayVideo(int Year, string Secret, int Seconds, string About, DateTime Made);

// DataPath/personal-ai/wrapped/videos/<account>/videos.json, with <secret>.mp4 and <secret>.jpg of each year next to it.
internal sealed class PlayVideos(string folder)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, PlayVideo[]> _known = [];
    private readonly HashSet<string> _open = [];

    private string Folder(Guid owner) => Path.Combine(folder, owner.ToString("N"));
    private string ListFile(Guid owner) => Path.Combine(Folder(owner), "videos.json");
    internal string Film(Guid owner, PlayVideo video) => Path.Combine(Folder(owner), video.Secret + ".mp4");
    internal string Cover(Guid owner, PlayVideo video) => Path.Combine(Folder(owner), video.Secret + ".jpg");

    internal Guid[] Owners() => SafeFile.Owners(folder);

    // A file that cannot be read now throws, and the next call tries again.
    internal PlayVideo[] List(Guid owner)
    {
        lock (_gate)
        {
            if (_known.TryGetValue(owner, out var known)) return known;
            PlayVideo[] found = [];
            try { found = JsonSerializer.Deserialize<PlayVideo[]>(File.ReadAllBytes(ListFile(owner))) ?? []; }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException) { }
            return _known[owner] = [.. found.Where(v => v is { Secret.Length: 32, About: not null } && File.Exists(Film(owner, v)))];
        }
    }

    // Without the ones whose file somebody took away since the list was read.
    internal PlayVideo[] Present(Guid owner) => [.. List(owner).Where(v => File.Exists(Film(owner, v)))];

    // Where one is made, until it is closed.
    internal string Open(Guid owner, string secret)
    {
        var place = Path.Combine(Folder(owner), "making-" + secret);
        lock (_gate)
        {
            Directory.CreateDirectory(place);
            _open.Add(place);
        }
        return place;
    }

    internal void Close(string place)
    {
        lock (_gate)
        {
            _open.Remove(place);
            Discard(place);
            Tidy(Path.GetDirectoryName(place)!);
        }
    }

    // One for each year. The one of before goes.
    internal void Add(Guid owner, PlayVideo video, string film, string cover)
    {
        lock (_gate)
        {
            PlayVideo[] list = [.. List(owner).Where(v => v.Year != video.Year), video];
            File.Move(film, Film(owner, video));
            File.Move(cover, Cover(owner, video));
            Save(owner, list);
        }
    }

    // Without a year, all of them.
    internal bool Remove(Guid owner, int? year = null)
    {
        lock (_gate)
        {
            var list = List(owner);
            PlayVideo[] left = [.. list.Where(v => year != null && v.Year != year)];
            if (left.Length < list.Length || File.Exists(ListFile(owner)) && left.Length == 0) Save(owner, left);
            return left.Length < list.Length;
        }
    }

    // The list first, so that what goes does not come back when Jellyfin starts.
    private void Save(Guid owner, PlayVideo[] list)
    {
        if (list.Length > 0) SafeFile.Write(ListFile(owner), JsonSerializer.SerializeToUtf8Bytes(list));
        else SafeFile.Erase(ListFile(owner));
        _known[owner] = list;
        Clean(owner);
    }

    internal void Clean()
    {
        foreach (var owner in Owners()) lock (_gate) Clean(owner);
    }

    private void Clean(Guid owner)
    {
        if (!Directory.Exists(Folder(owner))) return;
        var keep = List(owner).SelectMany(v => new[] { Film(owner, v), Cover(owner, v) }).Append(ListFile(owner)).ToHashSet();
        foreach (var entry in Directory.GetFileSystemEntries(Folder(owner))) if (!keep.Contains(entry) && !_open.Contains(entry)) Discard(entry);
        Tidy(Folder(owner));
    }

    // Jellyfin has a channel for each folder that it finds when it starts.
    private static void Tidy(string place)
    {
        if (Directory.Exists(place) && !Directory.EnumerateFileSystemEntries(place).Any()) Discard(place);
    }

    private static void Discard(string entry)
    {
        try { if (Directory.Exists(entry)) Directory.Delete(entry, true); else File.Delete(entry); }
        // One that is being played. It is no longer in the list, and Clean takes it away later.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

// What ffmpeg is asked for. The pictures and the music go apart: together, a song that repeats waits in memory for the pictures,
// and can take all of it.
internal static class PlayFilm
{
    internal const int Width = 1920, Height = 1080, Rate = 25;
    // ffmpeg counts the pixels of a picture as if its sides were multiples of 16.
    private const int Most = 1088;
    private const string Fade = "0.4";

    // Enough to read what the screen says.
    internal static int Seconds(string alt) => Math.Clamp(4 + alt.Length / 25, 5, 10);

    // One after another, and the last one twice, because ffmpeg does not wait on the last one.
    internal static string List(int[] seconds) => "ffconcat version 1.0\n"
        + string.Concat(seconds.Select((s, i) => $"file {i}.jpg\nduration {s}\n")) + $"file {seconds.Length - 1}.jpg\n";

    // Few threads, so that it needs little memory and Jellyfin can go on playing. A picture that is not one of ours is not opened.
    internal static string[] Pictures(int[] seconds, int width = Width, int height = Height)
    {
        var filter = $"scale={width}:{height}:out_color_matrix=bt709:out_range=tv,setsar=1,format=yuv420p,fps={Rate}";
        var start = 0;
        foreach (var length in seconds)
        {
            var end = start + length;
            var leave = (end - .4).ToString("0.0", CultureInfo.InvariantCulture);
            filter += $",fade=t=in:st={start}:d={Fade}:enable='between(t,{start},{start}{Fade[1..]})'"
                + $",fade=t=out:st={leave}:d={Fade}:enable='between(t,{leave},{end})'";
            start = end;
        }
        return ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-threads", "1", "-max_pixels", $"{Width * Most}", "-f", "concat", "-i", "list.txt",
            "-filter_threads", "1", "-vf", filter, "-an", "-t", $"{start}", "-c:v", "libx264", "-threads", "2", "-preset", "veryfast", "-tune", "stillimage",
            "-crf", "21", "-profile:v", "high", "-g", $"{Rate * 2}", "pictures.mp4"];
    }

    // Without a song there is silence, because some players expect a sound track.
    internal static string[] Music(string? song, int seconds) => ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", "-i", "pictures.mp4",
        .. song == null ? ["-f", "lavfi", "-t", $"{seconds}", "-i", "anullsrc=r=48000:cl=stereo"]
            : (string[])["-stream_loop", "-1", "-t", $"{seconds}", "-i", "file:" + song],
        "-map", "0:v:0", "-map", "1:a:0", "-map_metadata", "-1", "-c:v", "copy", "-af", $"aresample=48000,afade=t=in:d=1,afade=t=out:st={seconds - 3}:d=3",
        "-c:a", "aac", "-ac", "2", "-b:a", "160k", "-t", $"{seconds}", "-movflags", "+faststart", "film.mp4"];
}
