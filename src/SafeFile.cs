namespace Jellyfin.Plugin.PersonalAI;

internal static class SafeFile
{
    // Replaces the whole file. Without the flush, a power cut just after the rename can leave it empty.
    internal static void Write(string path, byte[] bytes)
    {
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write))
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }

    // The accounts that have a file or a folder with their ID here, also a damaged one or half of an interrupted write.
    internal static Guid[] Owners(string folder) => !Directory.Exists(folder) ? [] : Directory.GetFileSystemEntries(folder)
        .Select(p => Guid.TryParseExact(Path.GetFileName(p).Split('.')[0], "N", out var owner) ? owner : Guid.Empty)
        .Where(owner => owner != Guid.Empty).Distinct().ToArray();

    // Also what an interrupted write left behind.
    internal static void Erase(string path)
    {
        foreach (var file in new[] { path, path + ".tmp" }) if (File.Exists(file)) File.Delete(file);
    }
}
