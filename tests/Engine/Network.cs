using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Data;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Locking;
using Jellyfin.Plugin.PersonalAI.Sync;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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
        // Jellyfin looks for the other versions of a title through this static property.
        BaseItem.LibraryManager = Double.Of<ILibraryManager>(("GetItemsResult", q => new QueryResult<BaseItem>(Sites.Values.SelectMany(s => s.Films.Where(f => !s.Gone.Contains(f.Id)))
            .Where(f => ((InternalItemsQuery)q[0]!).ItemIds.Contains(f.Id)).ToArray<BaseItem>())));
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
    internal readonly Film[] Films;
    internal SyncStore Store = null!;
    internal SyncEngine Engine = null!;
    internal bool Online = true;
    // Films that this server does not have.
    internal readonly HashSet<Guid> Gone = [], Deleted = [];
    // Called before this server writes a title that comes from another one.
    internal Action? Writing;
    // Requests that left for Trakt, and the servers that this one asked.
    internal readonly List<string> Trakt = [];
    internal readonly List<string> Asked = [];
    // What this server changes in its answers.
    internal Func<string, SyncReply, SyncReply>? Lies;

    internal sealed class Film : Movie { public override bool IsVisibleStandalone(User user) => true; }

    private sealed class Library(Site site) : Folder
    {
        protected override QueryResult<BaseItem> GetItemsInternal(InternalItemsQuery query) => new(site.Films.Where(f => !site.Gone.Contains(f.Id))
            .Where(f => query.ItemIds is not { Length: > 0 } ids || ids.Contains(f.Id))
            .Where(f => query.IsPlayed != true || site.Read(f.Id).Played)
            .Where(f => query.IsResumable != true || site.Read(f.Id).PlaybackPositionTicks > 0).ToArray<BaseItem>());
    }

    private sealed class Wire(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request);
    }

    internal Site(Network network, string name, string[] peers, int films)
    {
        (_network, Name) = (network, name);
        _folder = Directory.CreateDirectory(Path.Combine(network.Folder, name)).FullName;
        File.WriteAllText(Path.Combine(_folder, "sync.json"), JsonSerializer.Serialize(new SyncConfig(true, name,
            peers.Select(p => new SyncPeer(p, $"https://{p.ToLowerInvariant()}.test", Network.Secret(name, p))).ToArray(), new("id", "secret"))));
        User.AddDefaultPermissions();
        User.AddDefaultPreferences();
        Films = Enumerable.Range(1, films).Select(n =>
        {
            var film = new Film { Id = Guid.NewGuid(), Name = "Film " + n, RunTimeTicks = Length, Path = $"/media/{n}.mkv" };
            film.ProviderIds["Tmdb"] = (100 + n).ToString();
            return film;
        }).ToArray();
        _database = new Database(Path.Combine(network.Folder, name + ".db"), Films);
        Start();
    }

    internal void Start()
    {
        Store = new(_folder);
        var data = Double.Of<IUserDataManager>(
            ("GetUserDataBatch", a => ((IReadOnlyList<BaseItem>)a[0]!).DistinctBy(i => i.Id).ToDictionary(i => i.Id, i => Read(i.Id))),
            ("GetUserData", a => Read(((BaseItem)a[1]!).Id)),
            ("SaveUserData", a => { if (a[3] is UserDataSaveReason.Import) Writing?.Invoke(); Save(((BaseItem)a[1]!).Id, (UserItemData)a[2]!, (UserDataSaveReason)a[3]!); return null; }));
        var library = Double.Of<ILibraryManager>(("GetItemById", a => Films.FirstOrDefault(f => f.Id == (Guid)a[0]! && !Deleted.Contains(f.Id))),
            ("GetUserRootFolder", _ => new Library(this)),
            ("GetCollectionFolders", a => new List<Folder> { new() { Id = Kids.Contains(((BaseItem)a[0]!).Id) ? KidsLibrary : MainLibrary } }),
            ("GetItemList", a => Films.Where(f => !Gone.Contains(f.Id) && ((InternalItemsQuery)a[0]!).ItemIds.Contains(f.Id)).ToArray<BaseItem>()),
            ("ConfigureUserAccess", a => { ((InternalItemsQuery)a[0]!).TopParentIds = [Guid.NewGuid()]; return null; }));
        var catalog = new SyncLibrary(Double.Of<IUserManager>(("GetUserById", _ => User)), library, data, Double.Of<ISessionManager>(), _database, Store);
        var services = new HttpClient(new Wire(async request =>
        {
            Trakt.Add($"{request.Method} {request.RequestUri!.AbsolutePath} {(request.Content == null ? "" : await request.Content.ReadAsStringAsync())}");
            return new(HttpStatusCode.Created) { Content = new StringContent("{\"action\":\"pause\",\"added\":{\"movies\":1,\"episodes\":0}}", null, "application/json") };
        }));
        Engine = new(Store, catalog, data, new ProviderHub(Store, services, _vault) { TraktPause = TimeSpan.Zero }, new CompatHub(Store), NullLogger<SyncEngine>.Instance);
        typeof(SyncEngine).GetField("_client", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(Engine, new HttpClient(new Wire(Send)));
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage request)
    {
        var to = _network.Sites.Values.Single(s => request.RequestUri!.Host.Equals(s.Name + ".test", StringComparison.OrdinalIgnoreCase));
        if (!Online || !to.Online) throw new HttpRequestException("Off");
        var (action, channel) = (request.RequestUri!.Segments[^1], to.Engine.Channels[Name]);
        var session = Guid.ParseExact(request.Headers.GetValues("X-Sync-Session").Single(), "N");
        if (session != channel.Session)
        {
            var renew = new HttpResponseMessage(HttpStatusCode.PreconditionRequired);
            renew.Headers.Add("X-Sync-Session", channel.Session.ToString("N"));
            return renew;
        }
        Asked.Add(to.Name + "/" + action);
        var answer = await channel.Handle(action, session, await request.Content!.ReadAsStreamAsync(), async wire =>
        {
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
        await Engine.Refresh(User, default, manual: true);
        var account = Account;
        if (account.Local.Keys.Any(account.Applied.ContainsKey)) throw new Exception("a title has one known event, of this server or of another");
        if (account.Covered.Keys.Any(id => !account.Applied.ContainsKey(id) && !account.Local.ContainsKey(id))) throw new Exception("nothing is covered without a known event");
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
    }

    internal void Mark(int film, bool played)
    {
        var id = Films[film - 1].Id;
        var state = Read(id);
        (state.Played, state.PlaybackPositionTicks, state.LastPlayedDate) = (played, 0, played ? DateTime.UtcNow : null);
        Save(id, state, UserDataSaveReason.TogglePlayed);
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
        var next = new Film { Id = Guid.NewGuid(), Name = old.Name, RunTimeTicks = Length, Path = $"/media/again/{film}.mkv" };
        next.ProviderIds["Tmdb"] = old.ProviderIds["Tmdb"];
        Films[film - 1] = next;
        _database.Add([next]);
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
    internal string Show(int film)
    {
        var state = Read(Films[film - 1].Id);
        return $"{Name}={(state.Played ? "seen" : state.PlaybackPositionTicks / TimeSpan.TicksPerMinute)}{(Asks(film) ? "?" : "")}";
    }

    internal async Task Choose(int film, Func<ProgressPoint, bool> option)
    {
        var conflict = Account.Conflicts.Single(c => c.Item == Films[film - 1].Id);
        if (!await Engine.Resolve(User, conflict.Item, conflict.Choices().Single(option).Id, conflict.Version, default)) throw new InvalidOperationException("Not resolved");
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
            db.Set<BaseItemEntity>().AddRange(titles.Select(t => new BaseItemEntity { Id = t.Id, Type = "Movie" }));
            db.SaveChanges();
        }
        foreach (var title in titles) Identify(title.Id, "Tmdb", title.ProviderIds["Tmdb"]);
    }

    // Without a value, the service does not know it any more.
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
