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
public sealed class WrappedVideos(IServiceProvider services, IUserManager users, ILibraryManager library, ILogger<WrappedVideos> logger) : IScheduledTask
{
    public string Name => "Crear los vídeos del Wrapped";
    public string Key => "PersonalAIWrappedVideos";
    public string Category => "Personal AI";
    public string Description => "Crea el vídeo del último año terminado a quien tenga activado el Wrapped y aún no lo tenga. "
        + "Se comprueba cada noche: los de un año llegan el 1 de enero. A quien quite el suyo no se le vuelve a crear.";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [new() { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var (store, videos, films) = (services.GetRequiredService<PlayStore>(), services.GetRequiredService<PlayVideos>(), services.GetRequiredService<PlayFilms>());
        var year = DateTime.Now.Year - 1;
        User[] all = [.. users.GetUsers().Where(u => store.Enabled(u.Id))];
        for (var i = 0; i < all.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(100d * i / all.Length);
            var user = all[i];
            // What goes wrong with one does not leave the rest without theirs, and is tried again the next night.
            try
            {
                if (store.Settings(user.Id)?.Filmed >= year || PlayYears.With(store, user.Id, TimeZoneInfo.Local) is not { } years || !years.Contains(year)) continue;
                if (videos.List(user.Id).Any(v => v.Year == year)) store.Filmed(user.Id, year);
                else if (films.Now(user.Id) is null or { Failed: true }) await Make(user, year, year == years.Min(), films, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The interpreter has its own exception for this.
                cancellationToken.ThrowIfCancellationRequested();
                logger.LogWarning("Wrapped could not draw the video of a user ({Kind})", ex.GetType().Name);
            }
        }
        progress.Report(100);
    }

    private async Task Make(User user, int year, bool first, PlayFilms films, CancellationToken ct)
    {
        var summary = services.GetRequiredService<PlaySummary>();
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
