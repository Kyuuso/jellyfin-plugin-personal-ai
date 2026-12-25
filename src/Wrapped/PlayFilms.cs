using System.Diagnostics;
using System.Security.Cryptography;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// Makes the videos with the ffmpeg of Jellyfin, one at a time in the whole server, and one for each account.
internal sealed class PlayFilms(PlayVideos videos, PlayChannels channels, PlayStore store, PlayLinks links, IMediaEncoder encoder,
    IHostApplicationLifetime life, ILogger<PlayFilms> logger)
{
    private sealed class Job(int year)
    {
        internal int Year => year;
        internal bool Failed;
        internal readonly CancellationTokenSource Stop = new();
    }

    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(20);
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Job> _jobs = [];
    // The links whose video is being made.
    private readonly HashSet<Guid> _linked = [];
    private readonly SemaphoreSlim _one = new(1);

    // The year that is being made, or that could not be made.
    internal (int Year, bool Failed)? Now(Guid owner)
    {
        lock (_gate) return _jobs.TryGetValue(owner, out var job) ? (job.Year, job.Failed) : null;
    }

    // Null while the one of before is not ready.
    internal Task? Start(Guid owner, int year, (string Alt, byte[] Image)[] pages, string? song, CancellationToken ct = default)
    {
        var job = new Job(year);
        lock (_gate)
        {
            if (_jobs.TryGetValue(owner, out var before) && !before.Failed) return null;
            _jobs[owner] = job;
        }
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        string? place = null;
        try
        {
            place = videos.Open(owner, secret);
            for (var i = 0; i < pages.Length; i++) File.WriteAllBytes(Path.Combine(place, i + ".jpg"), pages[i].Image);
        }
        catch
        {
            lock (_gate) if (_jobs.GetValueOrDefault(owner) == job) _jobs.Remove(owner);
            if (place != null) videos.Close(place);
            throw;
        }
        int[] seconds = [.. pages.Select(p => PlayFilm.Seconds(p.Alt))];
        var video = new PlayVideo(year, secret, seconds.Sum(), pages[^1].Alt, DateTime.UtcNow);
        return Task.Run(() => Make(owner, job, place, video, seconds, song, ct));
    }

    // The same screens of a link and their music, as tall as a phone. Whoever opens it has no account to see the other one.
    internal void Start(PlayLink link, string? song)
    {
        lock (_gate) _linked.Add(link.Id);
        _ = Task.Run(async () =>
        {
            try
            {
                int[] seconds = [.. link.Pages.Select(p => PlayFilm.Seconds(p.Alt))];
                if (await Film(() => links.Place(link.Id), seconds, song, PlayFilm.Height, PlayFilm.Width, life.ApplicationStopping) is { } music) links.Filmed(link.Id, music);
            }
            // Withdrawn meanwhile, and its folder with it.
            catch (Exception) when (links.Place(link.Id) == null) { }
            catch (Exception ex) { Warn(ex); }
            finally { lock (_gate) _linked.Remove(link.Id); }
        });
    }

    internal bool Working(PlayLink link)
    {
        lock (_gate) return _linked.Contains(link.Id);
    }

    // Leaves "film.mp4" where the pictures are, and says whether it has music. Null when there is no longer a place for it.
    private async Task<bool?> Film(Func<string?> where, int[] seconds, string? song, int width, int height, CancellationToken stop)
    {
        await _one.WaitAsync(stop);
        try
        {
            if (where() is not { } place) return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(Limit);
            var (list, silent) = (Path.Combine(place, "list.txt"), Path.Combine(place, "pictures.mp4"));
            await File.WriteAllTextAsync(list, PlayFilm.List(seconds), limit.Token);
            await Run(place, PlayFilm.Pictures(seconds, width, height), limit.Token);
            var music = song != null;
            try { await Run(place, PlayFilm.Music(song, seconds.Sum()), limit.Token); }
            // A song that ffmpeg cannot read does not leave the user without the video.
            catch (InvalidOperationException) when (music)
            {
                music = false;
                await Run(place, PlayFilm.Music(null, seconds.Sum()), limit.Token);
            }
            File.Delete(list);
            File.Delete(silent);
            return music;
        }
        finally { _one.Release(); }
    }

    private void Warn(Exception ex) => logger.LogWarning("Wrapped could not make a video ({Reason})", ex is InvalidOperationException ? ex.Message : ex.GetType().Name);

    private async Task Make(Guid owner, Job job, string place, PlayVideo video, int[] seconds, string? song, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(job.Stop.Token, life.ApplicationStopping, ct);
        try
        {
            await Film(() => place, seconds, song, PlayFilm.Width, PlayFilm.Height, stop.Token);
            lock (_gate)
            {
                // The user withdrew it meanwhile.
                if (_jobs.GetValueOrDefault(owner) != job) return;
                // Or turned the Wrapped off while the server was drawing it.
                if (!store.Enabled(owner)) { _jobs.Remove(owner); return; }
                videos.Add(owner, video, Path.Combine(place, "film.mp4"), Path.Combine(place, "0.jpg"));
            }
            // Without this it is only looked at again the next night.
            try { store.Filmed(owner, video.Year); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Warn(ex); }
            await channels.Refresh(owner);
            lock (_gate) if (_jobs.GetValueOrDefault(owner) == job) _jobs.Remove(owner);
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (_jobs.GetValueOrDefault(owner) != job) return;
                job.Failed = true;
            }
            Warn(ex);
        }
        finally { videos.Close(place); }
    }

    private async Task Run(string place, string[] arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo(encoder.EncoderPath) { WorkingDirectory = place, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        try
        {
            // Playing something goes first.
            try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            // Read, because ffmpeg stops when nobody does. It can name the songs of the user, so it does not go to the log.
            var said = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            await process.WaitForExitAsync(ct);
            await said;
            if (process.ExitCode != 0) throw new InvalidOperationException("ffmpeg ended with " + process.ExitCode);
        }
        finally
        {
            try { if (!process.HasExited) { process.Kill(true); process.WaitForExit(5000); } }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    // Without a year, all of them, and also what is being made now.
    internal async Task<bool> Remove(Guid owner, int? year = null)
    {
        bool found;
        lock (_gate)
        {
            var stopped = _jobs.TryGetValue(owner, out var job) && (year == null || job.Year == year) && _jobs.Remove(owner);
            if (stopped) job!.Stop.Cancel();
            found = videos.Remove(owner, year) || stopped;
        }
        await channels.Refresh(owner);
        return found;
    }
}
