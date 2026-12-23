using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// Listens to the players. UserDataSaved is not enough, since it also happens when a title is marked by hand.
internal sealed class PlayRecorder(ISessionManager sessions, ILibraryManager library, IUserManager users, PlayStore store, PlayImport import,
    PlayTracker tracker, ILogger<PlayRecorder> logger)
    : IHostedService, IDisposable
{
    private Timer? _sweeper;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.PlaybackStart += OnStart;
        sessions.PlaybackProgress += OnProgress;
        sessions.PlaybackStopped += OnStop;
        _sweeper = new(_ => Try(tracker.Sweep), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        // Jellyfin must not wait for it to start.
        _ = Task.Run(() =>
        {
            try
            {
                store.Tidy(users.GetUsersIds());
                Import(import, null, logger);
            }
            catch (Exception ex) { logger.LogWarning("Wrapped could not read the import file ({Kind})", ex.GetType().Name); }
        }, cancellationToken);
        return Task.CompletedTask;
    }

    // Only counts in the log, never titles or names.
    internal static void Import(PlayImport import, Guid? user, ILogger logger)
    {
        var counts = import.Run(user);
        if (counts is { Imported: 0, Bad: 0 }) return;
        logger.LogInformation("Wrapped imported {Imported} playbacks: {Matched} found in the library, {Missing} not found, {Bad} lines skipped",
            counts.Imported, counts.Matched, counts.Imported - counts.Matched, counts.Bad);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        sessions.PlaybackStart -= OnStart;
        sessions.PlaybackProgress -= OnProgress;
        sessions.PlaybackStopped -= OnStop;
        _sweeper?.Dispose();
        Try(() => tracker.Finish());
        return Task.CompletedTask;
    }

    public void Dispose() => _sweeper?.Dispose();

    private void OnStart(object? sender, PlaybackProgressEventArgs args) => Try(() =>
    {
        if (Report(args) is { } report) tracker.Start(report, () => Describe(args));
    });

    // Jellyfin invents one each second between the real ones, and goes on for minutes after a player disappears.
    private void OnProgress(object? sender, PlaybackProgressEventArgs args) => Try(() =>
    {
        if (!args.IsAutomated && Report(args) is { } report) tracker.Progress(report, () => Describe(args));
    });

    private void OnStop(object? sender, PlaybackStopEventArgs args) => Try(() =>
    {
        if (Report(args) is { } report) tracker.Stop(report);
    });

    // Jellyfin runs the progress inside the request of the player, so nothing can leave here.
    private void Try(Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            logger.LogWarning("Wrapped could not record a playback ({Kind})", (ex.InnerException ?? ex).GetType().Name);
        }
    }

    // Theme songs and other extras are not something that the user chose to play.
    private static PlayReport? Report(PlaybackProgressEventArgs args) =>
        args is { Item: { ExtraType: null } item, Session.Id: { } session, Users.Count: > 0 }
        && item.GetBaseItemKind() is BaseItemKind.Movie or BaseItemKind.Episode or BaseItemKind.Audio
            ? new(session, item.Id, args.PlaySessionId, args.PlaybackPositionTicks, args.IsPaused, [.. args.Users.Select(u => u.Id).Distinct()])
            : null;

    private PlayRow? Describe(PlaybackProgressEventArgs args)
    {
        var item = args.Item;
        // Every version of a title is the same title here.
        if (item is Video { PrimaryVersionId: { } id } && library.GetItemById(id) is { } main && main.GetType() == item.GetType()) item = main;
        var episode = item as Episode;
        var series = episode?.Series;
        var song = item as Audio;
        var runtime = args.MediaInfo?.RunTimeTicks ?? args.Item.RunTimeTicks;
        return new("", "", item.Id.ToString("N"), item.GetBaseItemKind().ToString(), item.Name ?? "", series?.Name ?? episode?.SeriesName,
            series?.Id.ToString("N"), episode?.ParentIndexNumber, episode?.IndexNumber, item.ProductionYear,
            (episode == null ? item : series)?.Genres ?? [], new(Recommendations.ExternalIds((episode == null ? item : series)?.ProviderIds) ?? []), default, 0,
            runtime > 0 ? (int)(runtime.Value / TimeSpan.TicksPerSecond) : null, false, args.DeviceName,
            song?.Artists?.FirstOrDefault() ?? song?.AlbumArtists?.FirstOrDefault(), song?.Album);
    }
}
