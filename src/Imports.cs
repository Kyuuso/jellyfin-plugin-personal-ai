using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.PersonalAI;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ImportRequest(ImportInput[] Items, string? Source = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ImportInput(string Type, string? Id = null, Dictionary<string, string>? ProviderIds = null,
    bool? Played = null, bool? Favorite = null, double? Rating = null, bool? Likes = null, bool ClearRating = false,
    string? Title = null, int? Year = null)
{
    internal static string TitleKey(string? value) => string.Join(" ",
        (value ?? "").Normalize().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    internal bool MatchesTitle(string? name, string? original, int? year) => Title != null && Year == year
        && (TitleKey(Title) == TitleKey(name) || TitleKey(Title) == TitleKey(original));

    internal bool Valid(bool edit)
    {
        if (Type is not ("Movie" or "Series" or "Episode") || (Played.HasValue && Type == "Series")) return false;
        if (Id != null && (!Guid.TryParse(Id, out var itemId) || itemId == Guid.Empty)) return false;
        if (ProviderIds != null && (ProviderIds.Count == 0 || Recommendations.ExternalIds(ProviderIds)?.Count != ProviderIds.Count))
            return false;
        if (Title != null || Year != null)
        {
            if (edit || Type != "Movie" || Id != null || ProviderIds != null || Year is not (>= 1870 and <= 2200)
                || string.IsNullOrWhiteSpace(Title) || Title.Length > 300 || Title.Any(char.IsControl)) return false;
        }
        else if (Id == null && ProviderIds == null) return false;
        if (Rating is double value && (!double.IsFinite(value) || value is < 0 or > 10)) return false;
        var votes = (Rating.HasValue ? 1 : 0) + (Likes.HasValue ? 1 : 0) + (ClearRating ? 1 : 0);
        return votes <= 1 && edit == (votes == 1 || Played.HasValue || Favorite.HasValue);
    }

    internal bool Allowed(Scopes scopes) => scopes.Library && (!Played.HasValue || scopes.WritePlayed)
        && (!Favorite.HasValue || scopes.WriteFavorites)
        && (!(Rating.HasValue || Likes.HasValue || ClearRating) || scopes.WriteRatings);
}

// Only the fields the user approved are changed. Playback fields move together.
internal sealed record Taste(double? Rating, bool Favorite, bool Played, int PlayCount, long Position, DateTime? LastPlayed)
{
    // Keep unrelated user data out of the persistent review and undo log.
    internal Taste ForProposal(ImportInput input) => new(
        input.Rating.HasValue || input.Likes.HasValue || input.ClearRating ? Rating : null,
        input.Favorite.HasValue && Favorite, input.Played.HasValue && Played,
        input.Played.HasValue ? PlayCount : 0, input.Played.HasValue ? Position : 0, input.Played.HasValue ? LastPlayed : null);

    internal object ChangesFrom(Taste other)
    {
        var changes = new Dictionary<string, object?>();
        if (Rating != other.Rating) changes["Rating"] = Rating;
        if (Favorite != other.Favorite) changes["Favorite"] = Favorite;
        if (Played != other.Played)
        {
            changes["Played"] = Played;
            changes["PlayCount"] = PlayCount;
            changes["Position"] = Position;
            changes["LastPlayed"] = LastPlayed;
        }
        return changes;
    }

    internal Taste Apply(ImportInput input)
    {
        var next = this with
        {
            Rating = input.ClearRating ? null : input.Rating ?? (input.Likes switch { true => 10, false => 1, _ => Rating }),
            Favorite = input.Favorite ?? Favorite
        };
        if (input.Played is not bool played || played == Played) return next;
        return next with
        {
            Played = played, PlayCount = played ? Math.Max(1, PlayCount) : 0, Position = 0,
            LastPlayed = played ? LastPlayed : null
        };
    }

    internal Taste? Transition(Taste from, Taste to)
    {
        var next = this;
        if (from.Rating != to.Rating)
        {
            if (Rating != from.Rating) return null;
            next = next with { Rating = to.Rating };
        }
        if (from.Favorite != to.Favorite)
        {
            if (Favorite != from.Favorite) return null;
            next = next with { Favorite = to.Favorite };
        }
        if (from.Played != to.Played)
        {
            if (Played != from.Played || Position != from.Position || PlayCount != from.PlayCount || LastPlayed != from.LastPlayed)
                return null;
            next = next with { Played = to.Played, Position = to.Position, PlayCount = to.PlayCount, LastPlayed = to.LastPlayed };
        }
        return next;
    }
}

// Another version of a title, as it was before an import changed it.
internal sealed record VersionState(Guid Id, bool Played, long Position, DateTime? LastPlayed);

// "Versions" are read just before they are changed, so that this can be undone.
internal sealed record ImportRow(Guid Id, string Type, string Title, string Identity, Taste Before, Taste After, VersionState[]? Versions = null)
{
    // What the user saw before. Jellyfin shows a title as played when only another of its versions was.
    internal Taste Shown() => !Before.Played && !After.Played && Versions?.Any(v => v.Played) == true ? Before with { Played = true } : Before;
}

internal static class ProviderImport
{
    internal static ILookup<Guid, (int Number, Guid Id)> Episodes(IEnumerable<Guid> candidates,
        Func<Guid[], IEnumerable<(Guid Series, int Number, Guid Id)>> visible) =>
        candidates.Chunk(500).SelectMany(visible)
            // Two versions of one episode can fall in different visibility batches.
            .GroupBy(e => (e.Series, e.Number)).Where(g => g.Count() == 1).Select(g => g.Single())
            .OrderBy(e => e.Number).ToLookup(e => e.Series, e => (e.Number, e.Id));

    internal static ImportRow[] Changes(List<(Guid Id, string Type, double? Rating)> items,
        Func<ImportInput[], ImportRow[]> resolve, Func<Guid, bool> included)
    {
        // Check duplicate targets across the whole page before splitting the state reads.
        var duplicates = items.CountBy(i => i.Id).Where(p => p.Value > 1).Select(p => p.Key).ToHashSet();
        return items.Where(i => !duplicates.Contains(i.Id))
            .Select(i => new ImportInput(i.Type, i.Id.ToString("N"), Played: i.Rating.HasValue ? null : true, Rating: i.Rating))
            .Chunk(200).SelectMany(chunk =>
            {
                if (chunk.Any(i => !i.Valid(true))) throw new InvalidDataException();
                return resolve(chunk);
            })
            .Where(r => r.Before != r.After && included(r.Id)).Take(200).ToArray();
    }
}

internal sealed record ImportBatch(Guid Id, Guid KeyId, string Agent, string? Source, DateTimeOffset Created,
    int Skipped, ImportRow[] Rows, string Status = "Pending", int Attempted = 0, DateTimeOffset? Reviewed = null,
    Guid? ServiceAuthorization = null, bool OwnerFile = false)
{
    internal bool Expired => Status == "Pending" && Created < DateTimeOffset.UtcNow.AddDays(-7);
    internal ImportRow[] Affected => Status == "Pending" ? Rows : Rows.Take(Attempted).ToArray();

    // A definite refusal is different from a crash with an unknown write outcome.
    internal ImportBatch FailedAt(int index) =>
        this with { Attempted = index, Status = index == 0 ? "Pending" : "Applying" };
}

// Only server-chosen UUIDs are used in paths. Serialize operations per account, including key revocation.
public sealed class ImportStore(string directory)
{
    private readonly object[] _locks = Enumerable.Range(0, 64).Select(_ => new object()).ToArray();
    internal object Gate(Guid owner) => _locks[owner.GetHashCode() & 63];
    private string Folder(Guid owner) => Path.Combine(directory, owner.ToString("N"));
    private string Filename(Guid owner, Guid batch) => Path.Combine(Folder(owner), batch.ToString("N") + ".json");

    internal ImportBatch? Get(Guid owner, Guid id)
    {
        var path = Filename(owner, id);
        return File.Exists(path) ? JsonSerializer.Deserialize<ImportBatch>(File.ReadAllBytes(path)) : null;
    }

    internal ImportBatch[] List(Guid owner)
    {
        if (!Directory.Exists(Folder(owner))) return [];
        var batches = new List<ImportBatch>();
        foreach (var file in Directory.EnumerateFiles(Folder(owner), "*.json"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out var id)) continue;
            ImportBatch? batch;
            // One damaged file must not hide the others.
            try { batch = Get(owner, id); }
            catch (JsonException) { continue; }
            if (batch?.Rows == null) continue;
            if (batch.Expired) Remove(owner, id);
            else batches.Add(batch);
        }
        var finished = 0;
        var kept = new List<ImportBatch>();
        foreach (var batch in batches.OrderByDescending(b => b.Reviewed ?? b.Created))
        {
            if (batch.Status is "Applied" or "Undone" && ++finished > 30) Remove(owner, batch.Id);
            else kept.Add(batch);
        }
        return kept.ToArray();
    }

    internal void Save(Guid owner, ImportBatch batch)
    {
        Directory.CreateDirectory(Folder(owner));
        SafeFile.Write(Filename(owner, batch.Id), JsonSerializer.SerializeToUtf8Bytes(batch));
    }

    internal void Remove(Guid owner, Guid id) => File.Delete(Filename(owner, id));

    internal Guid[] Owners() => SafeFile.Owners(directory);

    internal void Erase(Guid owner)
    {
        lock (Gate(owner)) if (Directory.Exists(Folder(owner))) Directory.Delete(Folder(owner), recursive: true);
    }
}
