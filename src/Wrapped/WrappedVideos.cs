using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// Every user who has the Wrapped on gets the video of a year when it ends, without asking. Jellyfin has no yearly tasks, so this one
// looks every night for who has none: the first night of the year it is everybody. Public, because Jellyfin only finds those.
public sealed class WrappedVideos(IServiceProvider services) : IScheduledTask
{
    public string Name => "Crear los vídeos del Wrapped";
    public string Key => "PersonalAIWrappedVideos";
    public string Category => "Personal AI";
    public string Description => "Crea el vídeo del último año terminado a quien tenga activado el Wrapped y aún no lo tenga. "
        + "Se comprueba cada noche: los de un año llegan el 1 de enero. A quien quite el suyo no se le vuelve a crear.";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [new() { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }];

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) =>
        services.GetRequiredService<PlayYearly>().Run(past: false, progress, cancellationToken);
}

// For an administrator who wants the years of before too. It only runs when asked.
public sealed class WrappedPastVideos(IServiceProvider services) : IScheduledTask
{
    public string Name => "Crear los vídeos del Wrapped de todos los años";
    public string Key => "PersonalAIWrappedPastVideos";
    public string Category => "Personal AI";
    public string Description => "Crea los vídeos que falten de todos los años terminados a quien tenga activado el Wrapped, también los que alguien haya quitado. "
        + "No tiene horario: ejecútala cuando quieras.";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) =>
        services.GetRequiredService<PlayYearly>().Run(past: true, progress, cancellationToken);
}

internal sealed class PlayYearly(PlayStore store, PlayVideos videos, PlayFilms films, PlaySummary summary, IUserManager users, ILibraryManager library,
    ILogger<PlayYearly> logger)
{
    // Both tasks can be asked for at the same time, and each account has one video in the making.
    private readonly SemaphoreSlim _one = new(1, 1);

    // The last finished year of whoever was not given it yet or, with "past", every finished year without a video.
    internal async Task Run(bool past, IProgress<double> progress, CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var last = DateTime.Now.Year - 1;
            User[] all = [.. users.GetUsers().Where(u => store.Enabled(u.Id))];
            for (var i = 0; i < all.Length; i++)
            {
                var user = all[i];
                int[] years = [.. (PlayYears.With(store, user.Id, TimeZoneInfo.Local) ?? []).Order()];
                int[] wanted = past ? [.. years.Where(y => y <= last)] : store.Settings(user.Id)?.Filmed >= last ? [] : [.. years.Where(y => y == last)];
                for (var j = 0; j < wanted.Length; j++)
                {
                    ct.ThrowIfCancellationRequested();
                    progress.Report(100d * (i + (double)j / wanted.Length) / all.Length);
                    await Give(user, wanted[j], wanted[j] == years[0], ct);
                }
            }
            progress.Report(100);
        }
        finally { _one.Release(); }
    }

    // What goes wrong with one does not leave the rest without theirs, and is tried again the next night.
    private async Task Give(User user, int year, bool first, CancellationToken ct)
    {
        try
        {
            if (videos.List(user.Id).Any(v => v.Year == year)) store.Filmed(user.Id, year);
            else if (films.Now(user.Id) is null or { Failed: true }) await Make(user, year, first, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The interpreter has its own exception for this.
            ct.ThrowIfCancellationRequested();
            logger.LogWarning("Wrapped could not draw the video of a user ({Kind})", ex.GetType().Name);
        }
    }

    private async Task Make(User user, int year, bool first, CancellationToken ct)
    {
        if (summary.Of(user, year) is not { } data) return;
        // Playing something goes first.
        var (pages, tracks) = await Task.Factory.StartNew(() =>
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            return PlayScreens.Draw(JsonSerializer.Serialize(data), first, Cover, TimeZoneInfo.Local, ct);
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (films.Start(user.Id, year, [.. pages.Select(p => (p.Alt, p.Image))], summary.Song(tracks.Take(3), user), ct) is { } made) await made;
    }

    private string? Cover(Guid id) => library.GetItemById(id)?.GetImageInfo(ImageType.Primary, 0) is { IsLocalFile: true, Path: var path } && File.Exists(path) ? path : null;
}
