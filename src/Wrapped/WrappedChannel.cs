using System.Reflection;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// The videos of one account, as one more library in every app of Jellyfin. There is a channel for each account, because Jellyfin keeps
// one list for each channel: with a shared one, what one user opens would delete what the others have.
internal sealed class WrappedChannel(Guid owner, PlayVideos videos, IUserManager users) : IChannel, IHasCacheKey
{
    private string _user = owner.ToString("N")[..8];
    private long _asked = long.MinValue;

    internal Guid Owner => owner;

    // Jellyfin finds the channel by its name, and asks for it many times to draw the home page.
    public string Name
    {
        get
        {
            if (Environment.TickCount64 - 60000 > _asked)
            {
                // Without a name, the home page of everybody would fail.
                try { _user = users.GetUserById(owner)?.Username ?? _user; } catch (Exception) { }
                _asked = Environment.TickCount64;
            }
            return "Wrapped de " + _user;
        }
    }

    public string Description => "Tu resumen del año. Solo lo ves tú.";
    // Jellyfin keeps the list for hours, until this changes.
    public string DataVersion => string.Join('-', Mine().Select(v => v.Secret));
    public string HomePageUrl => "";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;
    public string GetCacheKey(string? userId) => userId ?? "";
    public bool IsEnabledFor(string userId) => Guid.TryParse(userId, out var id) && id == owner && Mine().Length > 0;

    private PlayVideo[] Mine()
    {
        try { return videos.List(owner); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video],
        ContentTypes = [ChannelMediaContentType.Clip]
    };

    public IEnumerable<ImageType> GetSupportedChannelImages() => [ImageType.Primary];

    // The same for everybody, since Jellyfin shows pictures without a session.
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken) => Task.FromResult(new DynamicImageResponse
    {
        HasImage = true,
        Format = ImageFormat.Jpg,
        Stream = typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.PersonalAI.Web.channel.jpg")!
    });

    public Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        // Not an empty list: Jellyfin would take it for the new one, and delete the videos of the owner.
        if (query.UserId != Guid.Empty && query.UserId != owner) throw new UnauthorizedAccessException("This Wrapped belongs to another account");
        // Here a file that cannot be read has to fail, for the same reason.
        ChannelItemInfo[] items = [.. videos.List(owner).OrderByDescending(v => v.Year).Select(Item)];
        return Task.FromResult(new ChannelItemResult { Items = items, TotalRecordCount = items.Length });
    }

    private ChannelItemInfo Item(PlayVideo video)
    {
        var film = new FileInfo(videos.Film(owner, video));
        var ticks = video.Seconds * TimeSpan.TicksPerSecond;
        return new()
        {
            Id = video.Secret,
            Name = "Wrapped " + video.Year,
            Overview = video.About,
            ProductionYear = video.Year,
            DateCreated = video.Made,
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = ChannelMediaContentType.Clip,
            ImageUrl = videos.Cover(owner, video),
            RunTimeTicks = ticks,
            MediaSources =
            [
                new()
                {
                    // Without an ID, Jellyfin gives it the one of the video. It does not play one with an ID that it does not know.
                    Id = null,
                    Path = film.FullName,
                    Protocol = MediaProtocol.File,
                    Container = "mp4",
                    Size = film.Length,
                    RunTimeTicks = ticks,
                    Bitrate = (int)(film.Length * 8 / Math.Max(1, video.Seconds)),
                    MediaStreams =
                    [
                        new() { Type = MediaStreamType.Video, Index = 0, Codec = "h264", Profile = "High", Level = 40, Width = PlayFilm.Width, Height = PlayFilm.Height,
                            PixelFormat = "yuv420p", BitDepth = 8, AverageFrameRate = PlayFilm.Rate, RealFrameRate = PlayFilm.Rate, IsDefault = true },
                        new() { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Channels = 2, SampleRate = 48000, IsDefault = true }
                    ]
                }
            ]
        };
    }
}

internal sealed class PlayChannels(PlayVideos videos, IUserManager users, IChannelManager channels, ILibraryManager library, ILogger<PlayChannels> logger)
{
    private readonly Lock _gate = new();

    // Jellyfin reads its channels only when it starts, and has no way to add one later. If this one stops working with another version,
    // the channel appears when Jellyfin restarts.
    private FieldInfo? Known => channels.GetType().GetField("<Channels>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic) is { } found
        && found.FieldType == typeof(IChannel[]) ? found : null;

    internal WrappedChannel? Find(Guid owner) => (Known?.GetValue(channels) as IChannel[])?.OfType<WrappedChannel>().FirstOrDefault(c => c.Owner == owner);

    private WrappedChannel? Attach(Guid owner)
    {
        lock (_gate)
        {
            if (Find(owner) is { } channel) return channel;
            if (Known is not { } place || place.GetValue(channels) is not IChannel[] known) return null;
            channel = new(owner, videos, users);
            place.SetValue(channels, (IChannel[])[.. known, channel]);
            return channel;
        }
    }

    // Now, and not when the user opens it, so that what was withdrawn leaves Jellyfin and what is new is already there.
    internal async Task Refresh(Guid owner)
    {
        try
        {
            var any = videos.List(owner).Length > 0;
            if ((any ? Attach(owner) : Find(owner)) is not { } channel) return;
            var id = library.GetNewItemId("Channel " + channel.Name, typeof(Channel));
            if (!any)
            {
                if (library.GetItemById(id) is Channel old) library.DeleteItem(old, new DeleteOptions { DeleteFileLocation = false });
                return;
            }
            if (users.GetUserById(owner) is not { } user) return;
            await channels.GetChannelsInternalAsync(new ChannelQuery { UserId = owner });
            if (library.GetItemById(id) is Channel)
                await channels.GetChannelItemsInternal(new InternalItemsQuery(user) { ChannelIds = [id] }, new Progress<double>(), CancellationToken.None);
        }
        // Jellyfin does the same when somebody opens it.
        catch (Exception ex) { logger.LogWarning("Wrapped could not update its channel ({Kind})", ex.GetType().Name); }
    }
}
