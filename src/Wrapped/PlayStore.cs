using System.Collections.Concurrent;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Wrapped;

// One playback, or a piece of it. No totals, so that new screens can be made later, and no IP.
// In an episode, the provider IDs and the genres are the ones of its series.
internal sealed record PlayRow(string Id, string Group, string? Item, string Type, string Title, string? Series, string? SeriesItem,
    int? Season, int? Episode, int? Year, string[] Genres, Dictionary<string, string> ProviderIds, DateTime Start, int Seconds,
    int? Runtime, bool Finished, string? Device, string? Artist = null, string? Album = null)
{
    // What was seen for less than this does not count.
    internal static int Least(string type) => type == "Audio" ? 30 : 60;
}

internal sealed record PlaySettings(bool Enabled = false, DateTime? ActivatedAt = null, DateTime? ErasedAt = null);

// DataPath/personal-ai/wrapped/<user>/<UTC year>.jsonl, one line for each row.
internal sealed class PlayStore(string folder)
{
    private sealed class Account
    {
        // Null when the file cannot be read. Erasing is then the only way out, since the date of the last one is unknown.
        internal PlaySettings? Settings;
        // The last row of each title, to know what a resumed playback continues.
        internal Dictionary<string, (string Group, bool Finished)>? Last;
    }

    private readonly ConcurrentDictionary<Guid, Lazy<Account>> _accounts = new();
    private readonly Lock _import = new();

    internal string ImportFile => Path.Combine(folder, "import.jsonl");
    private string Folder(Guid owner) => Path.Combine(folder, owner.ToString("N"));
    private string SettingsFile(Guid owner) => Path.Combine(Folder(owner), "settings.json");
    private string RowsFile(Guid owner, int year) => Path.Combine(Folder(owner), year.ToString("0000") + ".jsonl");

    private Account Get(Guid owner) => _accounts.GetOrAdd(owner, id => new(() =>
    {
        try
        {
            return new() { Settings = File.Exists(SettingsFile(id))
                ? JsonSerializer.Deserialize<PlaySettings>(File.ReadAllBytes(SettingsFile(id))) : new() };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return new(); }
    })).Value;

    private void Save(Guid owner, Account account, PlaySettings settings)
    {
        Directory.CreateDirectory(Folder(owner));
        SafeFile.Write(SettingsFile(owner), JsonSerializer.SerializeToUtf8Bytes(settings));
        account.Settings = settings;
    }

    internal PlaySettings? Settings(Guid owner)
    {
        var account = Get(owner);
        lock (account) return account.Settings;
    }

    // Also for users that never opened it. It leaves nothing on disk for them.
    internal bool Enabled(Guid owner) => Settings(owner)?.Enabled == true;

    internal void Enable(Guid owner, bool enabled, DateTime now)
    {
        var account = Get(owner);
        lock (account)
        {
            var old = account.Settings ?? throw new InvalidOperationException("Damaged");
            if (old.Enabled != enabled) Save(owner, account, old with { Enabled = enabled, ActivatedAt = old.ActivatedAt ?? now });
        }
    }

    // Returns false for what the user no longer wants, for example because it was erased while it was playing.
    internal bool Add(Guid owner, PlayRow row, bool resumed)
    {
        var account = Get(owner);
        lock (account)
        {
            if (account.Settings is not { Enabled: true } settings || row.Start < settings.ErasedAt) return false;
            var last = account.Last ??= Latest(owner);
            if (Key(row) is { } key)
            {
                if (resumed && last.TryGetValue(key, out var known) && !known.Finished) row = row with { Group = known.Group };
                last[key] = (row.Group, row.Finished);
            }
            try { Append(RowsFile(owner, row.Start.Year), row); }
            catch
            {
                account.Last = null;
                throw;
            }
            return true;
        }
    }

    private static string? Key(PlayRow row) => row.Item;

    private Dictionary<string, (string, bool)> Latest(Guid owner)
    {
        var last = new Dictionary<string, (string, bool)>();
        foreach (var row in Years(owner).Order().SelectMany(y => Read(owner, y)).OrderBy(r => r.Start))
            if (Key(row) is { } key) last[key] = (row.Group, row.Finished);
        return last;
    }

    private static void Append(string path, PlayRow row)
    {
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        file.SetLength(Whole(file));
        file.Seek(0, SeekOrigin.End);
        file.Write([.. JsonSerializer.SerializeToUtf8Bytes(row), (byte)'\n']);
        file.Flush(flushToDisk: true);
    }

    // The length without a last line that a power cut left unfinished.
    private static long Whole(FileStream file)
    {
        for (var end = file.Length; end > 0; end--)
        {
            file.Seek(end - 1, SeekOrigin.Begin);
            if (file.ReadByte() == '\n') return end;
        }
        return 0;
    }

    internal int[] Years(Guid owner) => !Directory.Exists(Folder(owner)) ? [] : [.. Directory.EnumerateFiles(Folder(owner), "????.jsonl")
        .Select(f => int.TryParse(Path.GetFileNameWithoutExtension(f), out var year) ? year : 0).Where(y => y > 0).Order()];

    internal PlayRow[] Read(Guid owner, int year)
    {
        var account = Get(owner);
        lock (account)
        {
            var path = RowsFile(owner, year);
            return File.Exists(path) ? [.. Lines(path).Select(Parse).OfType<PlayRow>()] : [];
        }
    }

    // Leaves out a last line without its end.
    private static IEnumerable<string> Lines(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (file.Length == 0) yield break;
        file.Seek(-1, SeekOrigin.End);
        var whole = file.ReadByte() == '\n';
        file.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(file);
        for (var line = reader.ReadLine(); line != null;)
        {
            var next = reader.ReadLine();
            if (next != null || whole) yield return line;
            line = next;
        }
    }

    private static PlayRow? Parse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<PlayRow>(line) is { Id: not null, Group: not null, Type: not null, Title: not null,
                Genres: not null, ProviderIds: not null } row ? row : null;
        }
        catch (JsonException) { return null; }
    }

    // Everything of this user. The date stays, so that a newer import file does not bring it back.
    internal void Erase(Guid owner, DateTime now)
    {
        var account = Get(owner);
        try
        {
            lock (account)
            {
                // First, so that nothing is imported again if the rest fails.
                Save(owner, account, new(ErasedAt: now));
                account.Last = null;
                foreach (var year in Years(owner)) SafeFile.Erase(RowsFile(owner, year));
            }
        }
        finally { Withdraw(owner); }
    }

    // The user was deleted from Jellyfin.
    internal void Forget(Guid owner)
    {
        var account = Get(owner);
        try
        {
            lock (account)
            {
                account.Settings = new();
                account.Last = null;
                if (Directory.Exists(Folder(owner))) Directory.Delete(Folder(owner), true);
            }
        }
        finally { Withdraw(owner); }
    }

    private void Withdraw(Guid owner) => Prune((user, _) => user != owner);

    // Rewrites the import file without the rows that do not pass. A line without a readable user stays, since it may be of anyone.
    internal void Prune(Func<Guid, DateTime?, bool> keep)
    {
        lock (_import)
        {
            if (!File.Exists(ImportFile)) return;
            var temp = ImportFile + ".tmp";
            var removed = false;
            using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write))
            {
                using (var writer = new StreamWriter(file, leaveOpen: true) { NewLine = "\n" })
                    foreach (var line in File.ReadLines(ImportFile))
                        if (Origin(line) is not { } origin || keep(origin.User, origin.Start)) writer.WriteLine(line);
                        else removed = true;
                file.Flush(flushToDisk: true);
            }
            if (removed) File.Move(temp, ImportFile, overwrite: true);
            else File.Delete(temp);
        }
    }

    private sealed record Imported(string? User, JsonElement Start);

    private static (Guid User, DateTime? Start)? Origin(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<Imported>(line) is { } row && Guid.TryParse(row.User, out var id)
                ? (id, row.Start.ValueKind == JsonValueKind.String && row.Start.TryGetDateTimeOffset(out var start) ? start.UtcDateTime : null) : null;
        }
        catch (JsonException) { return null; }
    }
}
