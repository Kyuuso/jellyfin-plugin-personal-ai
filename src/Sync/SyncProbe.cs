using System.Net.Http.Json;
using System.Text.Json;

namespace Jellyfin.Plugin.PersonalAI.Sync;

internal sealed record ServerFound(string Url, string State, string? Name = null, string? Version = null, string? Id = null, bool Plugin = false, bool Pairs = false);

internal sealed partial class SyncEngine
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(8);

    // What there is at an address, from its public pages. Only for an administrator.
    internal async Task<ServerFound> Look(string url, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try
        {
            using var answer = await _client.GetAsync(url + "/System/Info/Public", limit.Token).ConfigureAwait(false);
            if (!answer.IsSuccessStatusCode) return new(url, (int)answer.StatusCode >= 500 ? "Offline" : "NotJellyfin");
            var info = await answer.Content.ReadFromJsonAsync<JsonElement>(limit.Token).ConfigureAwait(false);
            if (info.ValueKind != JsonValueKind.Object) return new(url, "NotJellyfin");
            // While it starts, Jellyfin writes the names with a small first letter.
            string? Text(string name) => info.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value is
                { ValueKind: JsonValueKind.String } value && value.GetString() is { Length: > 0 and <= 128 } text ? text : null;
            if (Text("Version") == null || Text("Id") == null) return new(url, "NotJellyfin");
            using var script = await _client.GetAsync(url + "/AI/profile.js", HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            var plugin = script.IsSuccessStatusCode && script.Content.Headers.ContentType?.MediaType == "text/javascript";
            using var pairs = plugin ? await _client.GetAsync(url + "/AI/Pair", limit.Token).ConfigureAwait(false) : null;
            return new(url, "Found", Text("ServerName"), Text("Version"), Text("Id"), plugin, pairs?.StatusCode == System.Net.HttpStatusCode.NoContent);
        }
        catch (HttpRequestException ex)
        {
            return new(url, ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "Unknown", HttpRequestError.SecureConnectionError => "Certificate", _ => "Offline"
            });
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException) { return new(url, "NotJellyfin"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(url, "Offline"); }
    }

    // Whether another configured server answers, and what is missing when it does not.
    internal async Task<string> Check(string name, CancellationToken ct)
    {
        if (store.Config.Jellyfin?.FirstOrDefault(s => s.Name == name) is { } plain)
        {
            var seen = await Look(plain.Url.TrimEnd('/'), ct).ConfigureAwait(false);
            if (seen.State != "Found") return seen.State;
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(Patience);
                return await _client.GetFromJsonAsync<bool>(seen.Url + "/QuickConnect/Enabled", limit.Token).ConfigureAwait(false) ? "Ready" : "NoQuickConnect";
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException
                || (ex is OperationCanceledException && !ct.IsCancellationRequested)) { return "NoQuickConnect"; }
        }
        if (store.Peer(name) is not { } peer) return "Gone";
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Patience);
            // A link that does not exist. Only a server with the same key can answer that, and it changes nothing there.
            var reply = await Call(name, "Linked", new(Guid.NewGuid(), SyncStore.Secret(), Guid.NewGuid()), limit.Token).ConfigureAwait(false);
            if (reply.Error is not ("Offline" or "Invalid")) return "Ready";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "Offline"; }
        var found = await Look(peer.Url.TrimEnd('/'), ct).ConfigureAwait(false);
        return found.State != "Found" ? found.State : !found.Plugin ? "NoPlugin" : found.Pairs ? "Waiting" : "Old";
    }

    // Takes the answer to a code to the server that made it.
    internal async Task<string?> Join(string url, PairRequest request, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try
        {
            using var answer = await _client.PostAsJsonAsync(url + "/AI/Pair", request, JsonSerializerOptions.Default, limit.Token).ConfigureAwait(false);
            if (answer.StatusCode == System.Net.HttpStatusCode.Unauthorized) throw new SetupException("Spent");
            if (!answer.IsSuccessStatusCode) throw new SetupException("NoAnswer");
            return (await answer.Content.ReadFromJsonAsync<PairRequest>(JsonSerializerOptions.Web, limit.Token).ConfigureAwait(false))?.Proof;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested)) { throw new SetupException("NoAnswer"); }
    }
}
