using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

// Keeps the table of anibridge-mappings on disk, so that a day without its server changes nothing. Asking for it names no
// title and no user.
internal sealed class AnimeLists : IDisposable
{
    private const string Address = "https://github.com/anibridge/anibridge-mappings/releases/download/v3/mappings.min.json";
    private readonly string _path;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Lock _gate = new();
    private AnimeMap? _map;
    private bool _read;
    // Below this, what was downloaded is not the table.
    internal int Least { get; init; } = 1000;
    // It is published once a day.
    internal TimeSpan Fresh { get; init; } = TimeSpan.FromHours(20);

    public AnimeLists(string path) : this(path, new HttpClientHandler { UseCookies = false }) { }

    internal AnimeLists(string path, HttpMessageHandler handler)
    {
        _path = path;
        _client = new(handler) { Timeout = TimeSpan.FromMinutes(2), MaxResponseContentBufferSize = 64 * 1024 * 1024 };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("JellyfinPersonalSync/1.0");
    }

    public void Dispose()
    {
        _client.Dispose();
        _one.Dispose();
    }

    // Null until it is downloaded for the first time.
    internal AnimeMap? Current
    {
        get
        {
            lock (_gate)
            {
                if (_read) return _map;
                _read = true;
                try { if (File.Exists(_path)) _map = AnimeMap.Read(File.ReadAllBytes(_path), File.GetLastWriteTimeUtc(_path)); }
                // The next download replaces a damaged one.
                catch (Exception ex) when (ex is JsonException or InvalidOperationException) { }
                // It may be in use only now.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _read = false; }
                return _map;
            }
        }
    }

    // Returns whether there is a new one. The one that there was stays after any failure.
    internal async Task<bool> Update(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var before = Current;
            if (before != null && DateTimeOffset.UtcNow - before.At is var age && age >= TimeSpan.Zero && age < Fresh) return false;
            var bytes = await _client.GetByteArrayAsync(Address, ct);
            var next = AnimeMap.Read(bytes, DateTimeOffset.UtcNow);
            if (next.Count < Math.Max(Least, (before?.Count ?? 0) / 2)) throw new InvalidDataException("Incomplete table");
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            SafeFile.Write(_path, bytes);
            lock (_gate) (_map, _read) = (next, true);
            return true;
        }
        finally { _one.Release(); }
    }
}
