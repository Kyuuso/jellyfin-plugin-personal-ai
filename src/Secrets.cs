namespace Jellyfin.Plugin.PersonalAI;

// Jellyfin writes every environment variable that starts with JELLYFIN_ to its log, with its value. The names of the
// secrets must not start that way. The first development builds used that prefix, so it still works, with a warning.
internal static class Secrets
{
    internal const string Sync = "PERSONAL_SYNC_KEY", Seerr = "PERSONAL_SEERR_KEY";
    private static string? Logged(string name) => Environment.GetEnvironmentVariable("JELLYFIN_" + name);

    internal static string? Read(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : Logged(name);

    internal static string[] Exposed() => new[] { Sync, Seerr }.Where(n => !string.IsNullOrEmpty(Logged(n))).ToArray();
}
