using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PersonalAI.Sync;

public sealed class ListsTask(IServiceProvider services) : IScheduledTask
{
    public string Name => "Actualizar las correspondencias de anime";
    public string Key => "PersonalAIAnimeLists";
    public string Category => "Personal AI";
    public string Description => "Descarga la tabla pública que dice qué ficha de AniList y MyAnimeList es cada temporada, película o especial. "
        + "Solo si alguno de los dos está configurado. No envía ningún título ni datos de nadie.";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [new() { Type = TaskTriggerInfoType.StartupTrigger },
        new() { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(24).Ticks }];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (services.GetRequiredService<SyncStore>().Config.Providers is { } options && (options.Enabled(2) || options.Enabled(4)))
            await services.GetRequiredService<AnimeLists>().Update(cancellationToken);
        progress.Report(100);
    }
}
