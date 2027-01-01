using System.Net.Http.Json;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Locking;
using Jellyfin.Plugin.PersonalAI;
using Jellyfin.Plugin.PersonalAI.Sync;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

// Servers with the real engine, store, library code and encrypted channel, over a Jellyfin that only exists in memory.
// Nothing leaves the process.
internal sealed class Network : IDisposable
{
    internal readonly Dictionary<string, Site> Sites = [];
    internal readonly string Folder = Directory.CreateTempSubdirectory("sync-engine-").FullName;

    internal Network(int films, params string[] names)
    {
        foreach (var name in names) Sites[name] = new(this, name, names.Where(n => n != name).ToArray(), films);
        // Jellyfin looks for the series and the other versions of a title through this static property.
        BaseItem.LibraryManager = Double.Of<ILibraryManager>(("GetItemsResult", q => new QueryResult<BaseItem>(Sites.Values.SelectMany(s => s.Find((InternalItemsQuery)q[0]!).Concat(s.Shows((InternalItemsQuery)q[0]!))).ToArray())),
            ("GetItemById", a => Sites.Values.Select(s => s.Item((Guid)a[0]!)).FirstOrDefault(i => i != null)),
            ("GetLinkedAlternateVersions", a => Sites.Values.SelectMany(s => s.Films).Where(f => f.PrimaryVersionId == ((BaseItem)a[0]!).Id).ToArray()));
    }

    internal static string Secret(string a, string b) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", new[] { a, b }.Order(StringComparer.Ordinal)))));

    // As two users do in their profiles.
    internal async Task Link(Site from, Site to, LinkRules? rules = null, LinkRules? theirs = null, string mode = "Merge")
    {
        static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
        var invite = Json(from.Engine.Invite(from.User, to.Name, mode, rules ?? new()));
        var claim = Json(await to.Engine.Preview(to.User, from.Name, invite.GetProperty("Code").GetString()!, mode, theirs ?? new(), default));
        var id = claim.GetProperty("Id").GetGuid();
        from.Engine.Approve(from.User.Id, id, true);
        var review = Json(await to.Engine.Review(to.User, id, default));
        if (review.TryGetProperty("Partial", out _)) throw new InvalidOperationException("Partial " + review.GetProperty("Offline"));
        await to.Engine.Confirm(to.User, id, default);
    }

    internal async Task Poll(int rounds = 2)
    {
        for (var i = 0; i < rounds; i++)
            foreach (var site in Sites.Values.Where(s => s.Online && s.Account.Links.Count > 0)) await site.Poll();
    }

    // The state of a title on every server. "?" means that the profile asks.
    internal string Row(int film) => string.Join(" ", Sites.Values.Select(s => s.Show(film)));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(Folder, true);
    }
}

internal sealed class Site
{
    private static readonly long Length = TimeSpan.FromMinutes(100).Ticks;
    private readonly Network _network;
    private readonly string _folder;
    private readonly Database _database;
    private readonly ProviderVault _vault = new(RandomNumberGenerator.GetBytes(32));
    private Dictionary<Guid, UserItemData> _states = [];
    private Dictionary<Guid, UserItemData> _saved = [];

    internal readonly string Name;
    internal readonly User User = new("test", "a", "b");
    // The films of a second library.
    internal readonly HashSet<Guid> Kids = [];
    internal static readonly Guid KidsLibrary = Guid.NewGuid(), MainLibrary = Guid.NewGuid();
    // Also the episodes and the other versions of a title, which are numbered as they are added.
    internal readonly List<Video> Films;
    private readonly List<Tape.Series> _shows = [];
    internal SyncStore Store = null!;
    internal SyncEngine Engine = null!;
    private IUserDataManager _data = null!;
    private ILibraryManager _library = null!;
    internal bool Online = true;
    // Its AniList, with the entries that a test adds.
    internal readonly EntryChecks.Services Ani = new();
    private HttpMessageInvoker _ani => new(Ani, false);
    // Films that this server does not have.
    internal readonly HashSet<Guid> Gone = [], Deleted = [];
    // The libraries of an administrator, once they change.
    internal VirtualFolderInfo[]? Folders;
    // What the user is playing now.
    internal Guid? Watching;
    // Called before this server writes a title that comes from another one.
    internal Action? Writing;
    // Requests that left for Trakt, and the servers that this one asked.
    internal readonly List<string> Trakt = [];
    internal readonly List<string> Asked = [];
    // What this server changes in its answers.
    internal Func<string, SyncReply, SyncReply>? Lies;
    // Called before it answers a question.
    internal Action<string>? Before;
    // One that does not know how to link accounts by itself.
    internal bool Old;
    // Who signs in to Trakt on this server.
    internal (string Id, string Name)? Person;
    // What this server says to the others, before it is encrypted.
    internal readonly List<string> Sent = [];
    internal void Is(string who) => Store.Update(User.Id, a => { a.Trakt = new(who, who); return true; });
    internal void Another(string who) => Store.Update(Guid.NewGuid(), a => { a.Trakt = new(who, who); return true; });
    // The seconds that Trakt asks to wait have passed.
    internal void Skip()
    {
        var pending = (System.Collections.IDictionary)typeof(ProviderHub).GetField("_pending", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Engine.Providers)!;
        var (ticket, _) = ((DeviceTicket, DateTimeOffset))pending[User.Id]!;
        pending[User.Id] = (ticket, DateTimeOffset.UnixEpoch);
    }
    internal Task<string> Accept(string code) => new SyncSetup(Store).Accept("", code, false, (url, answer) => Engine.Join(url, answer, default));
    internal string Disk() => string.Join("\n", Directory.GetFiles(_folder, "*", SearchOption.AllDirectories).Select(File.ReadAllText));

    internal sealed class Movie(Site site) : MediaBrowser.Controller.Entities.Movies.Movie { public override bool IsVisibleStandalone(User user) => !site.Gone.Contains(Id); }

    private sealed class Library(Site site) : Folder
    {
        protected override QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query) => new(site.Find(query).ToArray());
    }

    internal BaseItem? Item(Guid id) => id == KidsLibrary || id == MainLibrary ? new Folder { Id = id } : Deleted.Contains(id) ? null : (BaseItem?)Films.Find(f => f.Id == id) ?? _shows.Find(s => s.Id == id);
    // What the user can see. Jellyfin only shows a version when its main one is in another library.
    internal IEnumerable<BaseItem> Find(InternalItemsQuery query) => Films.Where(f => !Gone.Contains(f.Id))
        .Where(f => query.ItemIds is not { Length: > 0 } ids || ids.Contains(f.Id))
        .Where(f => query.IncludeOwnedItems || f.PrimaryVersionId is not { } main || Item(main) == null || Kids.Contains(main) != Kids.Contains(f.Id))
        .Where(f => query.IsPlayed != true || Read(f.Id).Played)
        .Where(f => query.IsResumable != true || Read(f.Id).PlaybackPositionTicks > 0);
    internal IEnumerable<BaseItem> Shows(InternalItemsQuery query) => _shows.Where(s => query.ItemIds.Contains(s.Id) && !Gone.Contains(s.Id));
    // A series is where its episodes are.
    private bool Kid(Guid id) => Kids.Contains(id) || Films.Any(f => f is Episode e && e.SeriesId == id && Kids.Contains(f.Id));
    // What a query without a user finds in the database, where a title that has changed has another date.
    private readonly Dictionary<Guid, string> _dates = [];
    // How many times the episodes of some series were read.
    internal int Chapters;
    private BaseItem[] Query(InternalItemsQuery query)
    {
        if (query.AncestorIds.Length > 0) Chapters++;
        var first = _dates.Count == 0;
        foreach (var item in Films.Concat<BaseItem>(_shows))
        {
            var now = $"{(item as Video)?.PrimaryVersionId} {item.IndexNumber} {string.Join(" ", item.ProviderIds.OrderBy(i => i.Key))}";
            if (_dates.TryGetValue(item.Id, out var last) && last == now) continue;
            item.DateLastSaved = first ? DateTime.UnixEpoch : DateTime.UtcNow;
            _dates[item.Id] = now;
        }
        return [.. Films.Concat<BaseItem>(_shows).Where(i => !Deleted.Contains(i.Id) && (query.ItemIds.Length == 0 || query.ItemIds.Contains(i.Id))
            && (query.MinDateLastSaved is not { } since || i.DateLastSaved >= since)
            && (query.ParentId == default || Kid(i.Id) == (query.ParentId == KidsLibrary))
            && (query.AncestorIds.Length == 0 || (i is Episode e && query.AncestorIds.Contains(e.SeriesId))))];
    }
    // Some hours later, nothing of what there is has been saved recently.
    internal void Age()
    {
        Query(new());
        foreach (var item in Films.Concat<BaseItem>(_shows)) item.DateLastSaved = DateTime.UnixEpoch;
    }
    // An administrator groups a file with another one, or takes it out of its group.
    internal void Join(int film, int? main)
    {
        Films[film - 1].PrimaryVersionId = main is { } m ? Films[m - 1].Id : null;
        _database.Group(Films[film - 1].Id, Films[film - 1].PrimaryVersionId);
    }
    // Its file is deleted, and Jellyfin makes the first of its versions the main one.
    internal void Lose(int film)
    {
        var others = Enumerable.Range(1, Films.Count).Where(n => Films[n - 1].PrimaryVersionId == Films[film - 1].Id).ToArray();
        foreach (var other in others) Join(other, other == others[0] ? null : others[0]);
        Delete(film);
    }
    private static Guid Group(BaseItem item) => (item as Video)?.PrimaryVersionId ?? item.Id;
    // As Jellyfin does, the version played last speaks for the title.
    private VersionResumeData? Last(BaseItem item) => item is Video { PrimaryVersionId: null } && item.Id is var id && Films.Where(f => Group(f) == id && !Deleted.Contains(f.Id)).ToArray() is { Length: > 1 } all
        && all.Where(f => Read(f.Id) is { } s && (s.Played || s.PlaybackPositionTicks > 0)).MaxBy(f => Read(f.Id).LastPlayedDate ?? DateTime.MinValue) is { } last ? new(last.Id, Read(last.Id)) : null;

    private sealed class Wire(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    internal Site(Network network, string name, string[] peers, int films)
    {
        (_network, Name) = (network, name);
        _folder = Directory.CreateDirectory(Path.Combine(network.Folder, name)).FullName;
        File.WriteAllText(Path.Combine(_folder, "sync.json"), JsonSerializer.Serialize(new SyncConfig(true, name,
            peers.Select(p => new SyncPeer(p, $"https://{p.ToLowerInvariant()}.test", Network.Secret(name, p))).ToArray(), new("id", "secret", "1"))));
        User.AddDefaultPermissions();
        User.AddDefaultPreferences();
        Films = Enumerable.Range(1, films).Select(n =>
        {
            var film = new Movie(this) { Id = Guid.NewGuid(), Name = "Film " + n, RunTimeTicks = Length, Path = $"/media/{n}.mkv" };
            film.ProviderIds["Tmdb"] = (100 + n).ToString();
            return film;
        }).ToList<Video>();
        _database = new Database(Path.Combine(network.Folder, name + ".db"), Films);
        Start();
    }

    internal void Start()
    {
        Store = new(_folder);
        var data = Double.Of<IUserDataManager>(
            ("GetUserDataBatch", a => ((IReadOnlyList<BaseItem>)a[0]!).DistinctBy(i => i.Id).ToDictionary(i => i.Id, i => Read(i.Id))),
            ("GetUserData", a => Read(((BaseItem)a[1]!).Id)),
            ("GetResumeUserData", a => Last((BaseItem)a[1]!)),
            ("GetResumeUserDataBatch", a => ((IReadOnlyList<BaseItem>)a[0]!).Where(i => Last(i) != null).ToDictionary(i => i.Id, i => Last(i)!)),
            ("SaveUserData", a =>
            {
                if (a[3] is UserDataSaveReason.Import) Writing?.Invoke();
                var id = ((BaseItem)a[1]!).Id;
                var state = a[2] as UserItemData ?? Read(id);
                if (a[2] is UpdateUserItemDataDto some) (state.Played, state.PlaybackPositionTicks) = (some.Played!.Value, some.PlaybackPositionTicks!.Value);
                Save(id, state, (UserDataSaveReason)a[3]!);
                return null;
            }));
        var library = Double.Of<ILibraryManager>(("GetItemById", a => Item((Guid)a[0]!)),
            ("GetUserRootFolder", _ => new Library(this)),
            ("GetVirtualFolders", _ => Folders!.ToList()),
            ("GetCollectionFolders", a => new List<Folder> { new() { Id = Kid(((BaseItem)a[0]!).Id) ? KidsLibrary : MainLibrary } }),
            ("GetItemList", a => Query((InternalItemsQuery)a[0]!)),
            ("ConfigureUserAccess", a => { ((InternalItemsQuery)a[0]!).TopParentIds = [Guid.NewGuid()]; return null; }));
        (_data, _library) = (data, library);
        var catalog = new SyncLibrary(Double.Of<IUserManager>(("GetUserById", _ => User), ("GetUsers", _ => new[] { User })), library, data, Double.Of<ISessionManager>(("get_Sessions", _ => Watching is not { } now ? []
            : new[] { new SessionInfo(Double.Of<ISessionManager>(), NullLogger.Instance) { UserId = User.Id, NowPlayingItem = new BaseItemDto { Id = now } } })), _database, Store);
        var services = new HttpClient(new Wire(async request =>
        {
            if (request.RequestUri!.Host == "graphql.anilist.co") return await _ani.SendAsync(request, default);
            Trakt.Add($"{request.Method} {request.RequestUri!.AbsolutePath} {(request.Content == null ? "" : await request.Content.ReadAsStringAsync())}");
            if (Person is { } who && request.RequestUri.AbsolutePath switch
            {
                var p when p.EndsWith("/device/code") => """{"device_code":"device","user_code":"ABCD","verification_url":"https://trakt.tv/activate","expires_in":600,"interval":5}""",
                var p when p.EndsWith("/device/token") => $$"""{"access_token":"person-token","refresh_token":"person-token-2","expires_in":86400,"created_at":{{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}}}""",
                var p when p.EndsWith("/users/settings") => JsonSerializer.Serialize(new { user = new { username = who.Name, ids = new { slug = "x", uuid = who.Id } } }),
                var p when p.EndsWith("/revoke") => "{}",
                _ => null
            } is { } json) return new(HttpStatusCode.OK) { Content = new StringContent(json, null, "application/json") };
            return new(HttpStatusCode.Created) { Content = new StringContent("{\"action\":\"pause\",\"added\":{\"movies\":1,\"episodes\":1}}", null, "application/json") };
        }));
        Engine = new(Store, catalog, data, new ProviderHub(Store, services, _vault, new(Path.Combine(_folder, "anime-lists.json"), new Wire(_ => throw new HttpRequestException("Off")))) { TraktPause = TimeSpan.Zero }, new CompatHub(Store), NullLogger<SyncEngine>.Instance);
        typeof(SyncEngine).GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(Engine, new HttpClient(new Wire(Send)));
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request)
    {
        var to = _network.Sites.Values.Single(s => request.RequestUri!.Host.Equals(s.Name + ".test", StringComparison.OrdinalIgnoreCase));
        if (!Online || !to.Online) throw new HttpRequestException("Off");
        // What anybody can see of a server.
        if (request.Method == HttpMethod.Get)
            return request.RequestUri!.AbsolutePath == "/AI/Pair" ? new(to.Old ? HttpStatusCode.NotFound : HttpStatusCode.NoContent)
                : request.RequestUri!.AbsolutePath == "/AI/profile.js" ? new(HttpStatusCode.OK) { Content = new StringContent("", null, "text/javascript") }
                : new(HttpStatusCode.OK) { Content = new StringContent($$"""{"ServerName":"{{to.Name}}","Version":"12.4.0","Id":"{{to.Name}}"}""", null, "application/json") };
        if (request.RequestUri!.AbsolutePath == "/AI/Pair")
        {
            var said = await request.Content!.ReadAsStringAsync();
            Sent.Add(said);
            try { return new(HttpStatusCode.OK) { Content = JsonContent.Create(new PairRequest(Proof: new SyncSetup(to.Store).Join(JsonSerializer.Deserialize<PairRequest>(said)!))) }; }
            catch (SetupException) { return new(HttpStatusCode.Unauthorized); }
        }
        if (!to.Engine.Channels.TryGetValue(request.Headers.GetValues("X-Sync-Peer").Single(), out var channel)) return new(HttpStatusCode.Unauthorized);
        var action = request.RequestUri!.Segments[^1];
        var session = Guid.ParseExact(request.Headers.GetValues("X-Sync-Session").Single(), "N");
        if (session != channel.Session)
        {
            var renew = new HttpResponseMessage(HttpStatusCode.PreconditionRequired);
            renew.Headers.Add("X-Sync-Session", channel.Session.ToString("N"));
            return renew;
        }
        Asked.Add(to.Name + "/" + action);
        if (to.Old && (action is "Match" or "Offers" or "Take")) return new(HttpStatusCode.BadRequest);
        var answer = await channel.Handle(action, session, await request.Content!.ReadAsStreamAsync(), async wire =>
        {
            Sent.Add(JsonSerializer.Serialize(wire));
            to.Before?.Invoke(action);
            // A server that lies does not answer that nothing has changed.
            var reply = await to.Engine.Receive(Name, action, to.Lies == null ? wire : wire with { Known = null }, default);
            return to.Lies?.Invoke(action, reply) ?? reply;
        }, fault => throw new InvalidOperationException(fault), default);
        return new((HttpStatusCode)answer.Status) { Content = new StringContent(JsonSerializer.Serialize(answer.Packet), null, "application/json") };
    }

    private static UserItemData Copy(UserItemData d) => new() { Key = d.Key, Played = d.Played, PlaybackPositionTicks = d.PlaybackPositionTicks,
        LastPlayedDate = d.LastPlayedDate, PlayCount = d.PlayCount, Rating = d.Rating, IsFavorite = d.IsFavorite };

    private UserItemData Read(Guid id)
    {
        lock (_states) return _states.TryGetValue(id, out var state) ? Copy(state) : new() { Key = id.ToString() };
    }

    private void Save(Guid id, UserItemData state, UserDataSaveReason reason)
    {
        lock (_states) _states[id] = Copy(state);
        Engine.Catalog.Observe(new UserDataSaveEventArgs { UserId = User.Id, Item = Films.Single(f => f.Id == id), UserData = Copy(state), SaveReason = reason });
    }

    internal SyncAccount Account => Store.Read(User.Id, a => a);
    internal Guid Node => Account.Node;
    internal async Task Poll()
    {
        // As the timer does before the polls.
        if (Folders != null) Engine.Catalog.FollowLibraries();
        Engine.Catalog.Remember();
        await Engine.Refresh(User, default, manual: true);
        var account = Account;
        if (account.Local.Keys.Any(account.Applied.ContainsKey)) throw new Exception("a title has one known event, of this server or of another");
        if (account.Covered.Keys.Any(id => !account.Applied.ContainsKey(id) && !account.Local.ContainsKey(id))) throw new Exception("nothing is covered without a known event");
    }

    // What the timer does every half minute. It asks the other servers first, and says whether it had to go on.
    internal async Task<bool> Tick()
    {
        if (Folders != null) Engine.Catalog.FollowLibraries();
        Engine.Catalog.Remember();
        return await Engine.Poll(User, default);
    }

    // Minutes of a film of 100, or -1 to finish it.
    internal void Play(int film, int minutes)
    {
        var id = Films[film - 1].Id;
        var state = Read(id);
        state.LastPlayedDate = DateTime.UtcNow;
        Save(id, state, UserDataSaveReason.PlaybackStart);
        (state.Played, state.PlaybackPositionTicks) = (state.Played || minutes < 0, minutes < 0 ? 0 : TimeSpan.FromMinutes(minutes).Ticks);
        state.LastPlayedDate = DateTime.UtcNow;
        Save(id, state, UserDataSaveReason.PlaybackFinished);
        if (minutes < 0) Rest(film, true);
    }

    // From the beginning to the end, with what the player says on the way. Jellyfin may take the mark off meanwhile.
    internal void Watch(int film, bool skip = false, bool unmark = false)
    {
        var id = Films[film - 1].Id;
        var state = Read(id);
        state.LastPlayedDate = DateTime.UtcNow;
        state.Played &= !unmark;
        Save(id, state, UserDataSaveReason.PlaybackStart);
        foreach (var minutes in skip ? [5] : new[] { 5, 40, 60, 80 })
        {
            state.PlaybackPositionTicks = TimeSpan.FromMinutes(minutes).Ticks;
            Save(id, state, UserDataSaveReason.PlaybackProgress);
        }
        (state.Played, state.PlaybackPositionTicks) = (true, 0);
        Save(id, state, UserDataSaveReason.PlaybackFinished);
    }

    // Jellyfin marks all the versions of a title, whatever their cut.
    private void Rest(int film, bool played)
    {
        foreach (var other in Films.Where(f => f.Id != Films[film - 1].Id && Group(f) == Group(Films[film - 1])).ToArray())
        {
            var state = Read(other.Id);
            (state.Played, state.PlaybackPositionTicks) = (played, 0);
            if (!played) state.LastPlayedDate = null;
            Save(other.Id, state, UserDataSaveReason.TogglePlayed);
        }
    }

    internal void Rate(int film, double rating)
    {
        var state = Read(Films[film - 1].Id);
        state.Rating = rating;
        Save(Films[film - 1].Id, state, UserDataSaveReason.UpdateUserData);
    }

    internal DateTime? Date(int film) => Read(Films[film - 1].Id).LastPlayedDate;
    // What the file already had, or a change that this server did not record.
    internal void Quiet(int film, bool played, int minutes, DateTime? at)
    {
        lock (_states) _states[Films[film - 1].Id] = new() { Key = "quiet", Played = played, PlaybackPositionTicks = TimeSpan.FromMinutes(minutes).Ticks, LastPlayedDate = at };
    }

    // What an agent proposes and the user confirms, through the real controller. Returns how to undo it.
    internal Action Import(int film, bool? played = null, double? rating = null, Action? meanwhile = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_folder, "imports", Guid.NewGuid().ToString("N"))).FullName;
        var (keys, imports) = (new AccessStore(Path.Combine(folder, "keys.json")), new ImportStore(Path.Combine(folder, "batches")));
        if (!keys.TryIssue(User.Id, "Agent", new(Library: true, WritePlayed: true, WriteRatings: true), out var key)) throw new InvalidOperationException("No key");
        IActionResult Call(Func<PersonalAIController, IActionResult> action, bool agent = false)
        {
            using var services = new ServiceCollection().AddSingleton(Store).AddSingleton(Engine.Catalog).BuildServiceProvider();
            using var seerr = new SeerrHub(Path.Combine(folder, "requests"), keys, null, null);
            var http = new DefaultHttpContext { RequestServices = services };
            if (agent) http.Request.Headers["X-AI-Key"] = key!.Key;
            http.User = new(new ClaimsIdentity([new Claim("Jellyfin-UserId", User.Id.ToString("N")), new Claim("Jellyfin-IsApiKey", "False")], "test"));
            return action(new(keys, imports, Double.Of<IUserManager>(("GetUserById", _ => User)), _library, _data, Double.Of<INetworkManager>(), Double.Of<ITVSeriesManager>(), _database, seerr)
                { ControllerContext = new() { HttpContext = http } });
        }
        void Done(IActionResult result) { if (result is not NoContentResult) throw new InvalidOperationException("Not imported"); }
        var answer = (ObjectResult)Call(c => c.Propose(new([new(Films[film - 1].GetType().Name, Films[film - 1].Id.ToString("N"), Played: played, Rating: rating)])), agent: true);
        var id = JsonSerializer.SerializeToElement(answer.Value).GetProperty("Id").GetGuid();
        meanwhile?.Invoke();
        Done(Call(c => c.Confirm(id)));
        return () => Done(Call(c => c.Undo(id)));
    }

    // The user opens the title, without any progress yet.
    internal void Begin(int film) => Save(Films[film - 1].Id, Read(Films[film - 1].Id), UserDataSaveReason.PlaybackStart);

    // A program empties this file through the API.
    internal void Erase(int film) => Save(Films[film - 1].Id, new() { Key = "edit" }, UserDataSaveReason.UpdateUserData);

    // Another plugin empties the title.
    internal void Clear(int film) => Save(Films[film - 1].Id, new() { Key = "import" }, UserDataSaveReason.Import);

    // What another plugin saves with the date of its service.
    internal void Bring(int film, DateTime at, int minutes = 0) => Save(Films[film - 1].Id,
        new() { Key = "import", Played = minutes == 0, PlaybackPositionTicks = TimeSpan.FromMinutes(minutes).Ticks, LastPlayedDate = at }, UserDataSaveReason.Import);

    // The state that Jellyfin kept from the file that this one replaces.
    internal void Keep(int film, int minutes)
    {
        lock (_states) _states[Films[film - 1].Id] = new() { Key = "kept", PlaybackPositionTicks = TimeSpan.FromMinutes(minutes).Ticks, LastPlayedDate = DateTime.UtcNow };
    }

    // Another file of a title, which an administrator grouped with it. The number of the new one.
    internal int Version(int film, int minutes = 100, string label = "", bool kids = false)
    {
        var main = Films[film - 1];
        var file = new Movie(this) { Id = Guid.NewGuid(), Name = main.Name, RunTimeTicks = TimeSpan.FromMinutes(minutes).Ticks, Path = $"/media/{film} v{Films.Count}{label}.mkv", PrimaryVersionId = main.Id };
        file.ProviderIds["Tmdb"] = main.ProviderIds["Tmdb"];
        if (kids) Kids.Add(file.Id);
        return Add(file);
    }

    // A second file of the same film that nobody has grouped.
    internal int Other(int film, int minutes, string label)
    {
        Join(Version(film, minutes, label), null);
        return Films.Count;
    }

    internal Tape.Series Series(params (string Service, string Id)[] ids)
    {
        var show = new Tape.Series(this) { Id = Guid.NewGuid(), Name = "Show" };
        foreach (var (service, id) in ids) show.ProviderIds[service] = id;
        _shows.Add(show);
        _database.Add([show]);
        return show;
    }

    internal int Episode(Tape.Series show, int number, int? last = null, bool kids = false, int season = 1, params (string Service, string Id)[] ids)
    {
        var episode = new Tape.Episode(this) { Id = Guid.NewGuid(), Name = "Episode " + number, SeriesId = show.Id, SeriesName = show.Name, ParentIndexNumber = season, IndexNumber = number,
            IndexNumberEnd = last, RunTimeTicks = Length, Path = $"/media/Show/{(season == 1 ? "" : season + "x")}{number}.mkv" };
        foreach (var (service, id) in ids) episode.ProviderIds[service] = id;
        if (kids) Kids.Add(episode.Id);
        return Add(episode);
    }

    private int Add(Video file)
    {
        Films.Add(file);
        _database.Add([file]);
        return Films.Count;
    }

    internal void Mark(int film, bool played)
    {
        var id = Films[film - 1].Id;
        var state = Read(id);
        (state.Played, state.PlaybackPositionTicks, state.LastPlayedDate) = (played, 0, played ? DateTime.UtcNow : null);
        Save(id, state, UserDataSaveReason.TogglePlayed);
        Rest(film, played);
    }

    // Its file and its place in the database. Without the second, the title is only hidden from the user.
    internal void Delete(int film, bool hide = false)
    {
        Gone.Add(Films[film - 1].Id);
        if (hide) return;
        Deleted.Add(Films[film - 1].Id);
        _database.Delete(Films[film - 1].Id);
    }

    // Its file comes back with another name, in the main library and without its state.
    internal void Again(int film)
    {
        var old = Films[film - 1];
        var next = new Movie(this) { Id = Guid.NewGuid(), Name = old.Name, RunTimeTicks = Length, Path = $"/media/again/{film}.mkv" };
        next.ProviderIds["Tmdb"] = old.ProviderIds["Tmdb"];
        Films[film - 1] = next;
        _database.Add([next]);
    }
    // The server starts again, with the list of excluded titles or without it.
    internal void Again(bool damaged)
    {
        Store.Flush();
        if (damaged) File.WriteAllText(Path.Combine(_folder, "excluded.json"), "{\"Until\":\"2020-01-01T00:00:00Z\",\"Libraries\":{\"" + KidsLibrary + "\":null},\"Titles\":{}}");
        Start();
    }
    // The server starts with a file of the account that it cannot read.
    internal string Damage()
    {
        Store.Flush();
        var file = Directory.GetFiles(Path.Combine(_folder, "sync"), "*.json").Single();
        File.WriteAllText(file, "{");
        Start();
        return file;
    }
    internal void Identify(Tape.Series show, string? tvdb)
    {
        if (tvdb == null) show.ProviderIds.Remove("Tvdb");
        else show.ProviderIds["Tvdb"] = tvdb;
        _database.Identify(show.Id, "Tvdb", tvdb);
    }
    // Another service gives this film the number that the other one has in Tmdb.
    internal void SameNumber(int film, int other) => _database.Identify(Films[film - 1].Id, "Tvdb", Films[other - 1].ProviderIds["Tmdb"]);
    internal void Number(int film, string provider, string? value)
    {
        if (value == null) Films[film - 1].ProviderIds.Remove(provider);
        else Films[film - 1].ProviderIds[provider] = value;
        _database.Identify(Films[film - 1].Id, provider, value);
    }

    internal bool Asks(int film) => Store.Read(User.Id, a => a.Conflicts.Any(c => c.Item == Films[film - 1].Id));
    // What is in this file, for a version. Of a title with several, what Jellyfin shows.
    internal string Show(int film)
    {
        var state = Last(Films[film - 1])?.UserData ?? Read(Films[film - 1].Id);
        return $"{Name}={(state.Played ? "seen" : state.PlaybackPositionTicks / TimeSpan.TicksPerMinute)}{(Asks(film) ? "?" : "")}";
    }

    internal async Task Choose(int film, Func<ProgressPoint, bool> option)
    {
        var conflict = Account.Conflicts.Single(c => c.Item == Films[film - 1].Id);
        if (!await Engine.Resolve(User, conflict.Item, conflict.Choices().Single(option).Id, conflict.Version, default)) throw new InvalidOperationException("Not resolved");
    }

    // Its own account of AniList, with the table that these checks use.
    internal Guid List(int mask = 5, params Guid[] exclude)
    {
        File.WriteAllText(Path.Combine(_folder, "anime-lists.json"), AnimeChecks.Table);
        return Store.Update(User.Id, a =>
        {
            a.Providers.Add(new() { Provider = 2, Name = "Test", Account = "test", Mask = mask, Minutes = 1, Exclude = exclude, Starts = new() { [a.Node] = a.Revision },
                Encrypted = _vault.Lock(User.Id, 2, new("fixture-token", null, DateTimeOffset.MaxValue)) });
            return a.Providers[^1].Authorization;
        });
    }

    // What the profile does with it, through the real controller.
    internal async Task<(int Status, JsonElement Body)> Service(string operation, ServiceRequest request)
    {
        using var services = new ServiceCollection().AddSingleton(Engine).BuildServiceProvider();
        var http = new DefaultHttpContext { User = new(new ClaimsIdentity([new Claim("Jellyfin-UserId", User.Id.ToString("N")), new Claim("Jellyfin-IsApiKey", "False")], "test")) };
        var imports = new ImportStore(Path.Combine(_folder, "service-imports"));
        var answer = await new ServiceController(services, imports) { ControllerContext = new() { HttpContext = http } }.Manage(operation, request, default);
        return answer switch { ObjectResult o => (o.StatusCode ?? 200, JsonSerializer.SerializeToElement(o.Value)), StatusCodeResult s => (s.StatusCode, default), _ => (0, default) };
    }

    internal void Connect(bool linked, params Guid[] exclude)
    {
        Store.Update(User.Id, a =>
        {
            a.Providers.Add(new() { Provider = 1, Name = "Test", Account = "test", Mask = 15, IncludeLinked = linked, Minutes = 1, Exclude = exclude, Starts = new() { [a.Node] = a.Revision },
                Encrypted = _vault.Lock(User.Id, 1, new("test-access-token", "test-refresh-token", DateTimeOffset.UtcNow.AddDays(60), DateTimeOffset.UtcNow)) });
            return true;
        });
    }

    // Everything that this server has on its disk, as a copy of the whole machine would keep it.
    internal void Backup()
    {
        Store.Flush();
        Copy(Path.Combine(_folder, "sync"), _folder + "-backup");
        lock (_states) _saved = _states.ToDictionary(s => s.Key, s => Copy(s.Value));
    }

    internal void Restore()
    {
        Copy(_folder + "-backup", Path.Combine(_folder, "sync"));
        lock (_states) _states = _saved.ToDictionary(s => s.Key, s => Copy(s.Value));
        Start();
    }

    private static void Copy(string from, string to)
    {
        if (Directory.Exists(to)) Directory.Delete(to, true);
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
    }
}

// The database of Jellyfin, with only the IDs of these titles.
internal sealed class Database : IDbContextFactory<JellyfinDbContext>
{
    private readonly string _connection;

    internal Database(string path, IEnumerable<BaseItem> titles)
    {
        _connection = "Data Source=" + path;
        using (var db = CreateDbContext()) db.Database.EnsureCreated();
        Add(titles);
    }

    internal void Add(IEnumerable<BaseItem> titles)
    {
        using (var db = CreateDbContext())
        {
            db.Set<BaseItemEntity>().AddRange(titles.Select(t => new BaseItemEntity { Id = t.Id, Type = t.GetType().BaseType!.FullName!,
                SeriesId = (t as Episode)?.SeriesId, ParentIndexNumber = t.ParentIndexNumber, IndexNumber = t.IndexNumber, PrimaryVersionId = (t as Video)?.PrimaryVersionId }));
            db.SaveChanges();
        }
        foreach (var title in titles)
            foreach (var (service, id) in title.ProviderIds) Identify(title.Id, service, id);
    }

    // Without a value, the service does not know it any more.
    internal void Group(Guid title, Guid? main)
    {
        using var db = CreateDbContext();
        db.Set<BaseItemEntity>().Where(e => e.Id == title).ExecuteUpdate(e => e.SetProperty(i => i.PrimaryVersionId, main));
    }

    internal void Identify(Guid title, string provider, string? value)
    {
        using var open = new SqliteConnection(_connection);
        open.Open();
        using var insert = open.CreateCommand();
        insert.CommandText = "PRAGMA foreign_keys=OFF; DELETE FROM BaseItemProviders WHERE ItemId=$item AND ProviderId=$provider;"
            + (value == null ? "" : "INSERT INTO BaseItemProviders (ItemId, ProviderId, ProviderValue) VALUES ($item,$provider,$value)");
        insert.Parameters.AddWithValue("$item", title.ToString().ToUpperInvariant());
        insert.Parameters.AddWithValue("$provider", provider);
        insert.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
        insert.ExecuteNonQuery();
    }

    internal void Delete(Guid title)
    {
        using var db = CreateDbContext();
        db.Set<BaseItemProvider>().Where(p => p.ItemId == title).ExecuteDelete();
        db.Set<BaseItemEntity>().Where(e => e.Id == title).ExecuteDelete();
    }

    public JellyfinDbContext CreateDbContext() => new(new DbContextOptionsBuilder<JellyfinDbContext>().UseSqlite(_connection).Options,
        NullLogger<JellyfinDbContext>.Instance, Double.Of<IJellyfinDatabaseProvider>(), new NoLockBehavior(NullLogger<NoLockBehavior>.Instance));
}

internal sealed class Later : TimeProvider
{
    internal int Days;
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => _now.AddDays(Days);
}

// An object of an interface of Jellyfin that only knows how to do these things. The rest answers nothing.
internal class Double : DispatchProxy
{
    private readonly Dictionary<string, Func<object?[], object?>> _calls = [];

    internal static T Of<T>(params (string Name, Func<object?[], object?> Call)[] calls) where T : class
    {
        var proxy = Create<T, Double>();
        foreach (var (name, call) in calls) ((Double)(object)proxy)._calls[name] = call;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (_calls.TryGetValue(method!.Name, out var call)) return call(args ?? []);
        var type = method.ReturnType;
        if (type == typeof(void)) return null;
        if (type.IsValueType) return Activator.CreateInstance(type);
        if (!type.IsGenericType) return null;
        var arguments = type.GetGenericArguments();
        return arguments.Length == 2 && type.Name.Contains("Dictionary") ? Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(arguments))
            : type.IsInterface ? Array.CreateInstance(arguments[0], 0) : null;
    }
}

// Imports look at the name of the type.
internal static class Tape
{
    internal sealed class Series(Site site) : MediaBrowser.Controller.Entities.TV.Series { public override bool IsVisibleStandalone(User user) => !site.Gone.Contains(Id); }
    internal sealed class Episode(Site site) : MediaBrowser.Controller.Entities.TV.Episode { public override bool IsVisibleStandalone(User user) => !site.Gone.Contains(Id); }
}
