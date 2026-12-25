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

// "Imported" is the version of the import file that was already read.
// "Filmed" is the last year whose video is no longer made without asking, because it was already made or withdrawn.
internal sealed record PlaySettings(bool Enabled = false, DateTime? ActivatedAt = null, DateTime? ErasedAt = null, long? Imported = null, int? Filmed = null);

// DataPath/personal-ai/wrapped/<user>/<UTC year>.jsonl, one line for each row.
internal sealed class PlayStore(string folder)
{
    private sealed class Account
    {
        internal bool Loaded;
        // Null when the file is damaged. Erasing is then the only way out, since the date of the last one is unknown.
        internal PlaySettings? Settings;
        // The last row of each title, to know what a resumed playback continues.
        internal Dictionary<string, (string Group, bool Finished)>? Last;
        // The years with something, so that opening the profile does not read the whole history again.
        internal (TimeZoneInfo Zone, int[] Years)? Seen;
    }

    private readonly ConcurrentDictionary<Guid, Account> _accounts = new();
    // Held while the import file is read or rewritten. Never wait for it while holding an account.
    internal readonly Lock ImportGate = new();

    internal string ImportFile => Path.Combine(folder, "import.jsonl");
    private string Folder(Guid owner) => Path.Combine(folder, owner.ToString("N"));
    private string SettingsFile(Guid owner) => Path.Combine(Folder(owner), "settings.json");
    private string RowsFile(Guid owner, int year) => Path.Combine(Folder(owner), year.ToString("0000") + ".jsonl");

    private Account Get(Guid owner) => _accounts.GetOrAdd(owner, static _ => new());

    // Call it holding the account. A file that cannot be read now, for example while a backup has it, is not damaged:
    // this throws, and the next call tries again. File.Exists would also say no to a folder without permission.
    private PlaySettings? Load(Guid owner, Account account)
    {
        if (account.Loaded) return account.Settings;
        try { account.Settings = JsonSerializer.Deserialize<PlaySettings>(File.ReadAllBytes(SettingsFile(owner))); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { account.Settings = new(); }
        catch (JsonException) { }
        account.Loaded = true;
        return account.Settings;
    }

    private void Save(Guid owner, Account account, PlaySettings settings)
    {
        Directory.CreateDirectory(Folder(owner));
        SafeFile.Write(SettingsFile(owner), JsonSerializer.SerializeToUtf8Bytes(settings));
        account.Settings = settings;
        account.Loaded = true;
    }

    internal PlaySettings? Settings(Guid owner)
    {
        var account = Get(owner);
        lock (account) return Load(owner, account);
    }

    // Null also when they cannot be read now, so that one user does not stop what is done for all of them.
    internal PlaySettings? Known(Guid owner)
    {
        try { return Settings(owner); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // Also for users that never opened it. It leaves nothing on disk for them.
    internal bool Enabled(Guid owner) => Known(owner)?.Enabled == true;

    internal void Enable(Guid owner, bool enabled, DateTime now)
    {
        var account = Get(owner);
        lock (account)
        {
            var old = Load(owner, account) ?? throw new InvalidOperationException("Damaged");
            // Turning it off also takes the videos away, and with it on again there is a new one.
            if (old.Enabled != enabled) Save(owner, account, old with { Enabled = enabled, ActivatedAt = old.ActivatedAt ?? now, Filmed = null });
        }
    }

    internal void Filmed(Guid owner, int year)
    {
        var account = Get(owner);
        lock (account)
            if (Load(owner, account) is { Enabled: true } old && !(old.Filmed >= year)) Save(owner, account, old with { Filmed = year });
    }

    // Returns false for what the user no longer wants, for example because it was erased while it was playing.
    internal bool Add(Guid owner, PlayRow row, bool resumed, bool ending = false)
    {
        var account = Get(owner);
        lock (account)
        {
            if (Load(owner, account) is not { Enabled: true } settings || row.Start < settings.ErasedAt) return false;
            var last = account.Last ??= Latest(owner);
            if (Key(row) is { } key)
            {
                if (resumed && last.TryGetValue(key, out var known) && (ending || !known.Finished)) row = row with { Group = known.Group };
                last[key] = (row.Group, row.Finished);
            }
            if (account.Seen is { } seen && !seen.Years.Contains(PlayYears.Local(row.Start, seen.Zone).Year)) account.Seen = null;
            try { Append(RowsFile(owner, row.Start.Year), [row], flush: true); }
            catch
            {
                account.Last = null;
                throw;
            }
            return true;
        }
    }

    internal HashSet<string> Ids(Guid owner) => [.. Years(owner).SelectMany(y => Read(owner, y)).Select(r => r.Id)];

    // Adds the rows whose ID is not in "known", which are the ones of before, and returns them. A long history comes in many
    // parts, so MarkImported is what makes sure that they are on the disk. If it stops halfway, the next time adds the rest.
    internal PlayRow[] Import(Guid owner, IEnumerable<PlayRow> rows, HashSet<string> known, Func<PlayRow, PlayRow> complete)
    {
        var account = Get(owner);
        lock (account)
        {
            if (Load(owner, account) is not { Enabled: true } settings) return [];
            var added = rows.Where(r => !(r.Start <= settings.ErasedAt) && known.Add(r.Id)).Select(complete).ToArray();
            account.Last = null;
            account.Seen = null;
            foreach (var year in added.GroupBy(r => r.Start.Year)) Append(RowsFile(owner, year.Key), year, flush: false);
            return added;
        }
    }

    internal void MarkImported(Guid owner, long version)
    {
        var account = Get(owner);
        lock (account)
        {
            if (Load(owner, account) is not { Enabled: true } settings) return;
            foreach (var year in Years(owner))
                using (var file = new FileStream(RowsFile(owner, year), FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) file.Flush(flushToDisk: true);
            Save(owner, account, settings with { Imported = version });
        }
    }

    // Changes when the file does. Null without a file.
    internal long? ImportVersion() => File.Exists(ImportFile) ? File.GetLastWriteTimeUtc(ImportFile).Ticks : null;

    internal IEnumerable<string> ImportLines() => File.ReadLines(ImportFile);

    private static string? Key(PlayRow row) => row.Item;

    private Dictionary<string, (string, bool)> Latest(Guid owner)
    {
        var last = new Dictionary<string, (string, bool)>();
        foreach (var row in Years(owner).Order().SelectMany(y => Read(owner, y)).OrderBy(r => r.Start))
            if (Key(row) is { } key) last[key] = (row.Group, row.Finished);
        return last;
    }

    private static void Append(string path, IEnumerable<PlayRow> rows, bool flush)
    {
        using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        file.SetLength(Whole(file));
        file.Seek(0, SeekOrigin.End);
        using var lines = new MemoryStream();
        foreach (var row in rows)
        {
            JsonSerializer.Serialize(lines, row);
            lines.WriteByte((byte)'\n');
        }
        file.Write(lines.GetBuffer(), 0, (int)lines.Length);
        file.Flush(flushToDisk: flush);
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

    internal int[] LocalYears(Guid owner, TimeZoneInfo zone)
    {
        var account = Get(owner);
        lock (account)
        {
            if (account.Seen is { } seen && seen.Zone.Equals(zone)) return seen.Years;
            int[] years = [.. Years(owner).SelectMany(y => Read(owner, y)).Select(r => PlayYears.Local(r.Start, zone).Year).Distinct().Order()];
            account.Seen = (zone, years);
            return years;
        }
    }

    internal PlayRow[] Read(Guid owner, int year)
    {
        var account = Get(owner);
        lock (account)
        {
            var path = RowsFile(owner, year);
            return File.Exists(path) ? [.. Lines(path).Select(Parse).OfType<PlayRow>().DistinctBy(r => r.Id)] : [];
        }
    }

    // A row can be twice, when the disk failed after writing it. Leaves out a last line without its end.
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
    // False when the import file could not be read or written now, for example while it is being copied. What the user
    // had there never comes back, because of the date, and goes when Jellyfin starts.
    internal bool Erase(Guid owner, DateTime now)
    {
        var account = Get(owner);
        var clean = false;
        try
        {
            lock (account)
            {
                // First, so that nothing is imported again if the rest fails.
                Save(owner, account, new(ErasedAt: now));
                account.Last = null;
                account.Seen = null;
                foreach (var year in Years(owner)) SafeFile.Erase(RowsFile(owner, year));
            }
        }
        finally
        {
            try
            {
                Withdraw(owner);
                clean = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return clean;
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
                account.Loaded = true;
                account.Last = null;
                account.Seen = null;
                if (Directory.Exists(Folder(owner))) Directory.Delete(Folder(owner), true);
            }
        }
        finally { Withdraw(owner); }
    }

    private void Withdraw(Guid owner) => Prune((user, _) => user != owner);

    // What a newer import file brought back after it was erased.
    internal void Tidy() => Prune((user, start) => !(Known(user)?.ErasedAt is { } erased && !(start > erased)));

    internal Guid[] Accounts() => SafeFile.Owners(folder);

    // Also the ones that only have lines in the import file.
    internal Guid[] Owners()
    {
        lock (ImportGate)
            return [.. Accounts(), .. File.Exists(ImportFile) ? ImportLines().Select(l => Origin(l)?.User).OfType<Guid>().Distinct() : []];
    }

    // Rewrites the import file without the rows that do not pass. A line without a readable user stays, since it may be of anyone.
    // It can be long, so it is only written when there is something to take out.
    internal void Prune(Func<Guid, DateTime?, bool> keep)
    {
        lock (ImportGate)
        {
            if (!File.Exists(ImportFile)) return;
            var temp = ImportFile + ".tmp";
            // Half a copy that a power cut left.
            if (File.Exists(temp)) File.Delete(temp);
            if (!ImportLines().Any(Goes)) return;
            try
            {
                using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write))
                {
                    using (var writer = new StreamWriter(file, leaveOpen: true) { NewLine = "\n" })
                        foreach (var line in ImportLines())
                            if (!Goes(line)) writer.WriteLine(line);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temp, ImportFile, overwrite: true);
            }
            // Also when it stops halfway, so that half a copy never stays next to the file.
            finally { File.Delete(temp); }
        }

        bool Goes(string line) => Origin(line) is { } origin && !keep(origin.User, origin.Start);
    }

    private sealed record Imported(string? User, JsonElement Start, string? Person = null);

    // The name of someone without an account. Null for a line that belongs to a user, or that cannot be read.
    internal static string? Person(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<Imported>(line) is { User: null, Person: { } name } && name.Trim() is { Length: > 0 and <= 100 } person
                && !person.Any(char.IsControl) ? person : null;
        }
        catch (JsonException) { return null; }
    }

    internal static (Guid User, DateTime? Start)? Origin(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<Imported>(line) is { } row && Guid.TryParse(row.User, out var id)
                ? (id, row.Start.ValueKind == JsonValueKind.String && row.Start.TryGetDateTimeOffset(out var start) ? start.UtcDateTime : null) : null;
        }
        catch (JsonException) { return null; }
    }
}
