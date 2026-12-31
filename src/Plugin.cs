using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using MediaBrowser.Common.Configuration;
using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.PersonalAI.Sync;
using Jellyfin.Plugin.PersonalAI.Wrapped;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI;

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer serializer)
    : BasePlugin<BasePluginConfiguration>(paths, serializer), IHasWebPages
{
    internal static readonly Guid PluginId = Guid.Parse("a4198b25-662f-4296-871b-e40e1fb166a1");
    public override Guid Id => PluginId;
    // Jellyfin writes it over the catalog name once loaded, and removes the previous version by that name. Keep both the same.
    public override string Name => "Personal AI";
    public override string Description => "Sincronización entre cuentas, claves por agente e importaciones con revisión personal.";

    // The first one is in the menu of the dashboard. The profile links to it too.
    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new() { Name = "PersonalSync", DisplayName = "Personal Sync & AI", EnableInMainMenu = true, MenuIcon = "sync", EmbeddedResourcePath = "Jellyfin.Plugin.PersonalAI.Web.setup.html" },
        new() { Name = "personalsync.js", EmbeddedResourcePath = "Jellyfin.Plugin.PersonalAI.Web.setup.js" }
    ];
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton(provider => new AccessStore(Path.Combine(
            provider.GetRequiredService<IApplicationPaths>().DataPath, "personal-ai", "keys.json"), provider.GetRequiredService<ILogger<AccessStore>>()));
        services.AddSingleton(provider => new ImportStore(Path.Combine(
            provider.GetRequiredService<IApplicationPaths>().DataPath, "personal-ai", "imports")));
        services.AddSingleton(provider => new SyncStore(Path.Combine(
            provider.GetRequiredService<IApplicationPaths>().DataPath, "personal-ai")));
        services.AddSingleton(provider => new SeerrHub(
            Path.Combine(provider.GetRequiredService<IApplicationPaths>().DataPath, "personal-ai", "requests"),
            provider.GetRequiredService<AccessStore>(),
            Environment.GetEnvironmentVariable("JELLYFIN_PERSONAL_SEERR_URL"),
            Secrets.Read(Secrets.Seerr),
            allowHttp: bool.TryParse(Environment.GetEnvironmentVariable("JELLYFIN_PERSONAL_SEERR_ALLOW_HTTP"), out var allow) && allow,
            availability: (owner, media, ct) => provider.GetRequiredService<SyncEngine>()
                .Availability(owner, AvailabilityQuery.From(media), ct)));
        services.AddSingleton(provider => new AnimeLists(Path.Combine(
            provider.GetRequiredService<IApplicationPaths>().DataPath, "personal-ai", "anime-lists.json")));
        services.AddSingleton<SyncLibrary>();
        services.AddSingleton<ProviderHub>();
        services.AddSingleton<CompatHub>();
        services.AddSingleton<SyncEngine>();
        services.AddHostedService(provider => provider.GetRequiredService<SyncEngine>());
        services.AddSingleton(provider => new PlayStore(Path.Combine(
            provider.GetRequiredService<IApplicationPaths>().DataPath, "personal-ai", "wrapped")));
        services.AddSingleton(provider => new PlayTracker(provider.GetRequiredService<PlayStore>(), TimeProvider.System));
        services.AddSingleton(provider => new PlayLinks(Path.Combine(
            provider.GetRequiredService<IApplicationPaths>().DataPath, "personal-ai", "wrapped", "links"), TimeProvider.System));
        services.AddSingleton(provider => new PlayVideos(Path.Combine(
            provider.GetRequiredService<IApplicationPaths>().DataPath, "personal-ai", "wrapped", "videos")));
        services.AddSingleton<PlayChannels>();
        services.AddSingleton<PlayFilms>();
        services.AddSingleton<PlaySummary>();
        services.AddSingleton<PlayYearly>();
        AddChannels(services);
        services.AddSingleton<PlayLibrary>();
        services.AddSingleton(provider => new PlayImport(provider.GetRequiredService<PlayStore>(), provider.GetRequiredService<PlayLibrary>().Titles));
        services.AddSingleton(provider => new PlayGuests(provider.GetRequiredService<PlayStore>(), provider.GetRequiredService<PlayLibrary>().Titles));
        services.AddHostedService<PlayRecorder>();
        services.AddHostedService<ProfileLink>();
        services.AddSingleton(provider => new Absences(Path.Combine(
            provider.GetRequiredService<IApplicationPaths>().DataPath, "personal-ai", "missing.json"), TimeProvider.System));
        services.AddSingleton<DeletedUsers>();
        services.AddHostedService<Leftovers>();
        services.AddScoped<IEventConsumer<UserDeletedEventArgs>>(provider => provider.GetRequiredService<DeletedUsers>());
    }

    // One for each account that already has a video. PlayChannels adds the ones that come later.
    private static void AddChannels(IServiceCollection services)
    {
        try
        {
            if (services.LastOrDefault(s => s.ServiceType == typeof(IApplicationPaths))?.ImplementationInstance is not IApplicationPaths paths) return;
            foreach (var owner in SafeFile.Owners(Path.Combine(paths.DataPath, "personal-ai", "wrapped", "videos")))
                services.AddSingleton<IChannel>(provider => new WrappedChannel(owner, provider.GetRequiredService<PlayVideos>(), provider.GetRequiredService<IUserManager>()));
        }
        // Without them the videos are not shown, and Jellyfin starts all the same.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

// Since when Jellyfin does not know the owner of something saved here. It may only have started with a new or an older database,
// and what is erased does not come back with the right one.
internal sealed class Absences(string path, TimeProvider clock)
{
    internal static readonly TimeSpan Grace = TimeSpan.FromDays(30);

    // The ones that have been missing for long enough.
    internal Guid[] Gone(IEnumerable<Guid> owners, IReadOnlySet<Guid> known)
    {
        Dictionary<Guid, DateTimeOffset> before = [];
        try { if (File.Exists(path)) before = JsonSerializer.Deserialize<Dictionary<Guid, DateTimeOffset>>(File.ReadAllBytes(path)) ?? []; }
        // Without the dates, the time starts again.
        catch (JsonException) { }
        var now = clock.GetUtcNow();
        var missing = owners.Where(owner => !known.Contains(owner)).Distinct()
            .ToDictionary(owner => owner, owner => before.TryGetValue(owner, out var since) && since < now ? since : now);
        if (missing.Count == 0) SafeFile.Erase(path);
        else SafeFile.Write(path, JsonSerializer.SerializeToUtf8Bytes(missing));
        return [.. missing.Where(m => now - m.Value >= Grace).Select(m => m.Key)];
    }
}

// Without this, the history and the tokens of a deleted user stay on disk, and nobody can withdraw them.
internal sealed class DeletedUsers(IUserManager users, SyncEngine engine, AccessStore keys, ImportStore imports, SeerrHub requests,
    PlayStore plays, PlayTracker tracker, PlayLinks links, PlayVideos videos, PlayFilms films, Absences absences) : IEventConsumer<UserDeletedEventArgs>
{
    public Task OnEvent(UserDeletedEventArgs eventArgs) => Forget(eventArgs.Argument.Id);

    // The ones that were deleted while the plugin was not loaded.
    internal async Task Sweep()
    {
        // Before the list of users, so that somebody created meanwhile is not taken for a deleted one.
        var owners = engine.Store.Stored().Concat(keys.Owners()).Concat(imports.Owners()).Concat(requests.Owners())
            .Concat(plays.Owners()).Concat(links.Owners()).Concat(videos.Owners()).ToArray();
        var known = users.GetUsersIds().ToHashSet();
        // Jellyfin always has a user, so none means that the list could not be read.
        if (known.Count > 0) await Task.WhenAll(absences.Gone(owners, known).Select(Forget));
        links.Clean();
        videos.Clean();
    }

    // A step that fails, for example with a full disk, must not leave the rest behind. Jellyfin logs the error.
    private Task Forget(Guid owner) => Task.WhenAll(engine.Forget(owner), requests.Erase(owner),
        Task.Run(() => imports.Erase(owner)),
        Task.Run(() => links.Remove(l => l.Owner == owner)),
        Task.Run(() => films.Remove(owner)),
        Task.Run(() => { tracker.Drop(owner); plays.Forget(owner); }),
        Task.Run(() => { foreach (var key in keys.List(owner)) keys.Revoke(owner, key.Id); }));
}

// Jellyfin does not start if one of its services cannot be created, and these need files that may not be readable now.
internal sealed class Leftovers(IServiceProvider services, ILogger<Leftovers> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Jellyfin must not wait for it to start.
        await Task.Yield();
        using var daily = new PeriodicTimer(TimeSpan.FromDays(1));
        do
        {
            try { await services.GetRequiredService<DeletedUsers>().Sweep(); }
            catch (Exception ex)
            {
                logger.LogWarning("Jellyfin Personal Sync & AI could not look for the data of deleted users ({Kind})", ex.GetType().Name);
            }
        } while (await daily.WaitForNextTickAsync(stoppingToken));
    }
}

// File Transformation provides the web hook. Never rewrite Jellyfin's index.html on disk.
public sealed class ProfileLink(ILogger<ProfileLink> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var name in Secrets.Exposed())
            logger.LogWarning("Jellyfin writes JELLYFIN_{Name} to this log. Use {Name} instead, with a new key, and delete the old logs", name, name);
        try
        {
            var contract = AssemblyLoadContext.All.SelectMany(c => c.Assemblies)
                .Select(a => a.GetType("Jellyfin.Plugin.FileTransformation.PluginInterface"))
                .FirstOrDefault(t => t != null);
            var register = contract?.GetMethod("RegisterTransformation", BindingFlags.Public | BindingFlags.Static);
            if (register == null)
            {
                logger.LogWarning("Jellyfin Personal Sync & AI requires File Transformation to add the profile button");
                return Task.CompletedTask;
            }

            // Resolve JObject in the other plugin's load context, without shipping another Newtonsoft.Json.
            var payload = JsonSerializer.Serialize(new
            {
                id = Plugin.PluginId,
                fileNamePattern = "index.html",
                callbackAssembly = typeof(ProfileLink).Assembly.FullName,
                callbackClass = typeof(ProfileLink).FullName,
                callbackMethod = nameof(Inject)
            });
            var parse = register.GetParameters()[0].ParameterType.GetMethod("Parse", [typeof(string)])!;
            register.Invoke(null, [parse.Invoke(null, [payload])]);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Jellyfin Personal Sync & AI could not add the web profile button");
        }

        return Task.CompletedTask;
    }

    public sealed class Page
    {
        public string Contents { get; set; } = "";
    }

    public static string Inject(Page page)
    {
        var index = page.Contents.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return index < 0 || page.Contents.Contains("../AI/profile.js", StringComparison.Ordinal)
            ? page.Contents
            : page.Contents.Insert(index, "<script defer src=\"../AI/profile.js?v=local-sync-services\"></script>");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
