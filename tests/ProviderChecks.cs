using Jellyfin.Plugin.PersonalAI.Sync;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

internal static class ProviderChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        await MalChecks.Run(check);
        var owner = Guid.NewGuid();
        var key = RandomNumberGenerator.GetBytes(32);
        var vault = new ProviderVault(key);
        var tok = new ProviderToken("only-this-user", "refresh", DateTimeOffset.UtcNow.AddDays(1));
        var stored = vault.Lock(owner, 1, tok);
        check(!stored.Contains(tok.Access) && vault.Unlock(owner, 1, stored) == tok, "encrypted credentials survive restart");
        try { vault.Unlock(Guid.NewGuid(), 1, stored); throw new Exception("cross-user token"); }
        catch (CryptographicException) { check(true, "vault binds owner"); }
        try { vault.Unlock(owner, 2, stored); throw new Exception("cross-service token"); }
        catch (CryptographicException) { check(true, "vault binds provider"); }
        var config = new ProviderOptions("client", "secret", "123");
        var fake = new Mock();
        using var client = new HttpClient(fake);
        var api = new ProviderApi(client, config);
        var ct = CancellationToken.None;
        var ticket = await api.Start(ct);
        check(ticket.UserCode == "ABCD" && ticket.Interval >= 5, "Trakt device code");
        check((await api.Poll(ticket, ct))?.Access == tok.Access, "device approval");
        check((await api.Refresh(tok, ct)).Refresh == "rotated", "rotating refresh token");
        // There is no answer to it here.
        async Task Revoke(ProviderApi from) { try { await from.Revoke(tok, ct); } catch (Exception ex) when (ex.Message.Contains("/oauth/revoke")) { } }
        await Revoke(api);
        check(fake.Auth.Count == 4 && fake.Auth.Skip(1).All(b => b.Contains("\"client_secret\":\"secret\"")), "an application with a secret signs with it");
        // The applications that Trakt creates now have none.
        var bare = new ProviderApi(client, config with { TraktSecret = " " });
        fake.Auth.Clear();
        check((await bare.Poll(await bare.Start(ct), ct))?.Access == tok.Access && (await bare.Refresh(tok, ct)).Refresh == "rotated", "Trakt without a secret");
        await Revoke(bare);
        check(fake.Auth.Count == 4 && fake.Auth.All(b => b.Contains("\"client_id\":\"client\"") && !b.Contains("client_secret")), "and it is not mentioned");
        check(new ProviderOptions("client").Enabled(1) && !new ProviderOptions(TraktSecret: "secret").Enabled(1), "only the identifier is needed");
        fake.Revoked = 0;
        check((await api.Identify(1, tok, ct)).Name == "Tester", "Trakt identity");
        check((await api.Identify(2, tok, ct)).Id == "123", "AniList identity");
        var movie = new MediaKey("Movie", new() { ["Tmdb"] = "900" }, null, null, null, 60000000000, "");
        var played = ProgressPoint.New(owner, 1, movie, 0, true, DateTimeOffset.UtcNow, []);
        check(await api.Send(1, tok, played, false, ct) == "Confirmed", "Trakt watched acknowledgement");
        check(await api.Send(1, tok, played with { Played = false, Position = 30000000000 }, false, ct) == "Confirmed",
            "Trakt resume percent");
        var ep = new MediaKey("Episode", new(), new() { ["AniList"] = "321" }, 1, 3, 12000000000, "");
        check(await api.Send(2, tok, played with { Media = ep }, false, ct) == "Confirmed", "AniList progress");
        check(await api.Send(2, tok, played with { Media = ep with { Season = 2 } }, false, ct) == "Skipped", "ambiguous season");
        check(await api.Send(2, tok, played with { Media = ep with { Episode = 7 } }, false, ct) == "Gap", "no gap filling");
        check(fake.Body.Contains("CURRENT"), "a planned series moves to the ones being watched");
        fake.Status = "PLANNING";
        fake.Episodes = 3;
        check(await api.Send(2, tok, played with { Media = ep }, false, ct) == "Confirmed" && fake.Body.Contains("COMPLETED"), "the last episode completes a series");
        fake.Status = "REPEATING";
        check(await api.Send(2, tok, played with { Media = ep }, false, ct) == "Confirmed" && !fake.Body.Contains("status"), "a series being watched again keeps its status");
        (fake.Status, fake.Episodes) = ("CURRENT", 12);
        fake.Saved = 4;
        check(await api.Send(2, tok, played with { Media = ep with { Last = 4 } }, false, ct) == "Confirmed", "AniList receives the last episode of a file");
        check(await api.Send(2, tok, played with { Media = ep with { Episode = 2, Last = 4 } }, false, ct) == "Confirmed",
            "a file that starts at a known episode still advances");
        check(await api.Send(2, tok, played with { Media = ep with { Episode = 4, Last = 5 } }, false, ct) == "Gap", "no gap before a file with two episodes");
        fake.Saved = 3;
        fake.RejectNext = true;
        check(await api.Send(2, tok, played with { Media = ep }, false, ct) == "Retry", "AniList read failure before writing");
        var writes = fake.Writes;
        check(await api.Send(1, tok, played, true, ct) == "Missing" && writes == fake.Writes, "a check only reads and reports a verified absence");
        fake.History = 100;
        check(await api.Send(1, tok, played, true, ct) == "Uncertain", "a full history page cannot prove an absence");
        fake.History = 0;
        check((await api.Read(1, tok, "42", "Watched", 1, ct)).Single().Ids["Tmdb"] == "900", "Trakt imports");
        check((await api.Read(2, tok, "123", "Ratings", 1, ct)).Single().Score == 8.5, "AniList rating scale");
        fake.Page = """{"mediaId":1,"progress":null,"score":null,"media":null},{"mediaId":2,"progress":4,"score":7,"media":{"format":null}},{"mediaId":3,"progress":1,"score":0,"media":{"format":"MOVIE"}}""";
        check((await api.Read(2, tok, "123", "Watched", 1, ct)).Select(r => (r.Ids["AniList"], r.Kind, r.Episodes)).SequenceEqual([("2", "Series", 4), ("3", "Movie", 0)])
            && (await api.Read(2, tok, "123", "Ratings", 1, ct)).Single().Ids["AniList"] == "2", "an empty field does not stop the rest of the AniList page");
        check(fake.NoLeaks, "Trakt credentials never sent to AniList");
        var sender = new SyncAccount { Node = owner };
        var binding = new ProviderAccount { Provider = 1, Mask = 5, IncludeLinked = true };
        sender.Providers.Add(binding);
        var local = new SyncAccount();
        var offline = Guid.NewGuid();
        var offlinePoint = ProgressPoint.New(offline, 12, movie, 0, true, played.At.AddHours(-1), []);
        check(!binding.Allowed(owner, offlinePoint), "disconnected origin waits for its first snapshot");
        ProviderFlow.Observe(sender, new() { [offline] = 12 });
        ProviderFlow.Observe(sender, new() { [offline] = 13 });
        check(!binding.Allowed(owner, offlinePoint) &&
            binding.Allowed(owner, ProgressPoint.New(offline, 13, movie, 0, true, played.At.AddHours(-1), [])),
            "first observed revision is durable and never advances on routine polls");
        for (var i = 0; i < 20; i++) ProviderFlow.Observe(sender, Enumerable.Range(0, 119).Select(_ => Guid.NewGuid()).Append(offline).Concat(i > 0 ? [] : [owner]).ToDictionary(n => n, _ => 40L));
        check(binding.Starts.Count <= ProviderFlow.MaxStarts + 121 && binding.Starts[offline] == 12 && binding.Starts[owner] == 40,
            "accounts that do not exist any more do not add up, and the others keep their start");
        binding.Starts[owner] = binding.Starts[local.Node] = 0;
        foreach (var bit in new[] { 1, 2, 4 })
        {
            var service = new ProviderAccount { Provider = bit, Mask = 4, IncludeLinked = true };
            service.Starts[local.Node] = 10;
            var late = ProgressPoint.New(local.Node, 11, ep, 0, true, played.At.AddHours(-2), []);
            var early = ProgressPoint.New(local.Node, 10, ep, 0, true, played.At.AddMinutes(6), []);
            check(service.Allowed(owner, late) && !service.Allowed(owner, early),
                $"provider {bit} uses revisions even with a slow or fast remote clock");
            check(!service.Allowed(owner, late with { Historical = true }) && !service.Allowed(owner, played with { Media = ep }),
                $"provider {bit} cannot export initial history or unknown origins");
        }
        var activity = played with { Origin = local.Node, Clock = new() { [local.Node] = played.Sequence } };
        var frame = new SyncFrame([local.Node], [activity], []);
        var pass = new LinkRules(Services: 1);
        var forwarded = pass.Outbound(frame, local.Node, 15, 1);
        check(binding.Allowed(owner, forwarded.Points[0]) && !binding.Allowed(owner, new LinkRules().Inbound(forwarded).Points[0]),
            "only the local connector can submit a permitted incoming event");
        check(pass.Outbound(frame, local.Node).Points[0].Services == 0, "no service data in previews");
        var marked = ProviderFlow.Mark(sender, forwarded, (_, f) => f, _ => true);
        check(marked.Points[0].Handled == 1 && marked.Points[0].Confirmed == 0 &&
            !binding.Allowed(Guid.NewGuid(), marked.Points[0]), "upstream claim stops downstream races");
        check(ProviderFlow.Mark(sender, forwarded, (_, f) => f with { Points = [] }, _ => true).Points[0].Handled == 0,
            "excluded folders do not reserve a provider");
        check(!JsonSerializer.Serialize(marked).Contains(binding.Id.ToString()), "no provider handle on wire");
        check(!binding.Allowed(owner, played with { Historical = true }), "no automatic backlog");
        check(!binding.Allowed(owner, played with { Played = false, Position = 0, ClearedCategory = 1 }),
            "Jellyfin removals must never trigger provider writes");
        var privatePoint = activity with { MayForward = false };
        var decision = ProgressPoint.Decide(owner, 2, privatePoint, [privatePoint, played]);
        check(!binding.Allowed(owner, decision) && pass.Outbound(frame with { Points = [decision] }, owner).Points.Length == 0,
            "conflict resolution cannot turn restricted remote data into local activity");
        check(!binding.Allowed(owner, ProgressPoint.Decide(owner, 3, played, [played])),
            "selecting existing local progress cannot replay the provider write");
        var rejected = played with { Id = Guid.NewGuid() };
        binding.Finish(rejected.Id, "Retry", played.At);
        check(binding.Claim(rejected, played.At.AddSeconds(1)) == null &&
            binding.Claim(rejected, played.At.AddMinutes(16)) == "Send", "known rejection retries after cooldown");
        foreach (var (code, state) in new[] { (400, "Retry"), (401, "Retry"), (403, "Retry"), (412, "Retry"), (420, "Retry"), (423, "Retry"), (426, "Retry"), (429, "Retry"), (503, "Retry"),
            (404, "Skipped"), (422, "Skipped"), (408, null), (409, null), (500, null), (502, null), (504, (string?)null) })
            check(ProviderFlow.Refused(new HttpRequestException(null, null, (HttpStatusCode)code)) == state, "what a write that fails with " + code + " means");
        check(binding.Claim(played, played.At) == "Send" && binding.Claim(played, played.At) == null, "single sender");
        var restarted = JsonSerializer.Deserialize<ProviderAccount>(JsonSerializer.Serialize(binding))!;
        check(restarted.Claim(played, played.At.AddMinutes(20)) == "Check", "unconfirmed write only reconciled after restart");
        restarted.Finish(played.Id, "Confirmed", played.At);
        check(restarted.Claim(played, played.At.AddDays(1)) == null &&
            restarted.Deliveries[played.Id].State == "Confirmed", "receipt suppresses repeated delivery");
        binding.Finish(activity.Id, "Confirmed", played.At);
        var receipt = ProviderFlow.Mark(sender, forwarded, (_, f) => f, _ => true);
        check(new LinkRules().Inbound(receipt).Points.Single().Confirmed == 0 &&
            pass.Inbound(receipt).Points.Single().Confirmed == 1, "confirmation travels only on authorized links");
        check(SyncFrame.Join([forwarded, receipt]).Points.Single().Handled == 1,
            "a second route cannot lose a known receipt");
        restarted.IncludeLinked = false;
        check(!restarted.Allowed(owner, forwarded.Points[0]), "linked imports are opt-in");
        var archive = new ProviderAccount { Provider = 1, Mask = 1, IncludeLinked = true, Starts = new() { [owner] = 0, [local.Node] = 0 } };
        for (var i = 0; i < 4200; i++)
        {
            var id = i == 0 ? played.Id : Guid.NewGuid();
            archive.Claim(played with { Id = id, Sequence = i + 1 }, played.At.AddSeconds(i));
            archive.Finish(id, "Confirmed", played.At.AddSeconds(i));
        }
        check(archive.Deliveries.Count <= 4096 && !archive.Deliveries.ContainsKey(played.Id)
            && !archive.Allowed(owner, played with { At = played.At.AddDays(1) }) && archive.Claim(played, played.At.AddDays(2)) == null,
            "bounded provider history must not replay evicted receipts");
        var fresh = ProgressPoint.New(owner, 4201, movie, 0, true, played.At.AddDays(-1), []);
        var slowPeer = ProgressPoint.New(local.Node, 1, movie, 0, true, played.At.AddHours(-2), []);
        var past = new DeliveryLog();
        past.Remember(archive);
        check(archive.Allowed(owner, fresh) && archive.Allowed(owner, slowPeer) && past.Covers(played)
            && !past.Covers(slowPeer) && !past.Covers(fresh), "compaction follows the origin, not its timestamp or a different peer");
        var afterRestart = JsonSerializer.Deserialize<DeliveryLog>(JsonSerializer.Serialize(past))!;
        var archivedSite = new SyncAccount { Node = owner, PastDeliveries = new() { [1] = afterRestart } };
        var relayed = ProviderFlow.Mark(archivedSite, new([owner, local.Node], [played, slowPeer, fresh], []),
            (_, f) => f, _ => false);
        check(relayed.Points.Select(p => p.Handled).SequenceEqual([1, 0, 0]) && relayed.Points.All(p => p.Confirmed == 0),
            "a compacted receipt still suppresses only that origin after restart without inventing confirmations");
        check(archive.Claim(slowPeer, played.At.AddDays(2)) == "Send", "late new receipt can be claimed after compaction");
        var root = Directory.CreateTempSubdirectory("sync-provider-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "sync.json"), JsonSerializer.Serialize(new SyncConfig(true, "A", [], config)));
            var store = new SyncStore(root.FullName);
            using var hub = new ProviderHub(store, client, vault) { TraktPause = TimeSpan.FromMilliseconds(120) };
            await CheckMissing(check, store, hub, fake, tok, ct);
            await CheckGap(check, store, hub, fake, tok, ct);
            await CheckRenewal(check, store, hub, fake, vault, tok, ct);
            await CheckAgain(check, store, hub, fake, vault, tok, movie, ct);
            await CheckByHand(check, store, hub, fake, tok, ct);
            await CheckOutage(check, store, hub, fake, vault, tok, ct);
            await CheckQueue(check, store, hub, fake, tok, ct);
            await CheckHeads(check, store, hub, fake, tok, movie, ct);
            await CheckRemoval(check, store, hub, fake, vault, tok, movie, ct);
            await CheckSignIn(check, store, hub, fake);
            await hub.Connect(owner, 1, tok, ct);
            var saved = store.Read(owner, a => a.Providers.Single());
            check(saved.Mask == 0 && !saved.IncludeLinked && !JsonSerializer.Serialize(saved).Contains(tok.Access), "connection opts out initially");
            check(!JsonSerializer.Serialize(hub.Status(store.Read(owner, a => a))).Contains(saved.Encrypted), "status never exposes tokens");
            store.Update(owner, a => a.Providers.Single().Encrypted = vault.Lock(owner, 1, tok with { Refresh = "old", Expires = DateTimeOffset.UtcNow }));
            var busyFile = Directory.CreateDirectory(Path.Combine(root.FullName, "sync", owner.ToString("N") + ".json.tmp"));
            var renewals = fake.Renewals;
            for (var i = 0; i < 2; i++) await hub.Read(owner, 1, saved.Authorization, "Watched", 1, ct);
            check(fake.Renewals == renewals + 1, "a renewed token that cannot be saved yet is used and not renewed again");
            busyFile.Delete();
            store.Flush();
            check(vault.Unlock(owner, 1, new SyncStore(root.FullName).Read(owner, a => a.Providers.Single().Encrypted)).Refresh == "rotated",
                "a renewed token is saved when the file is free again");
            var stale = Guid.NewGuid();
            int blocked = 0;
            try { hub.Configure(owner,1,stale,1,true,15,[]); } catch (InvalidOperationException) { blocked++; }
            try { await hub.Remove(owner,1,stale); } catch (InvalidOperationException) { blocked++; }
            try { await hub.Read(owner,1,stale,"Ratings",1,ct); } catch (InvalidOperationException) { blocked++; }
            check(blocked==3 && store.Read(owner,a => !a.Providers.Single().IncludeLinked), "stale tabs cannot manage a replacement connection");
            var other = Guid.NewGuid();
            hub.Configure(owner, 1, saved.Authorization, 1, true, 15, [], new() { [other] = 10 });
            hub.Configure(owner, 1, saved.Authorization, 1, true, 60, [], new() { [other] = 11 });
            var account = store.Read(owner, a => a);
            check(account.Providers.Single().Starts[other] == 10, "changing only the interval preserves queued activity");
            var current = played with { At = DateTimeOffset.UtcNow.AddSeconds(1), Origin = account.Node };
            var work = new SyncFrame([account.Node], [current], []);
            writes = fake.Writes;
            await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => hub.Dispatch(owner, work, account.PolicyRevision, true, (_, f) => f, ct)));
            check(fake.Writes == writes + 1, "concurrent triggers dispatch only once");
            var reloaded = new SyncStore(root.FullName);
            using var resumed = new ProviderHub(reloaded, client, vault);
            await resumed.Dispatch(owner, work, account.PolicyRevision, true, (_, f) => f, ct);
            check(fake.Writes == writes + 1, "durable delivery after restart");
            check(reloaded.Read(other, a => a.Providers.Count) == 0, "another account has no connector");
            var delegated = ProgressPoint.New(other, 11, movie, 0, true, DateTimeOffset.UtcNow.AddMinutes(-13), [])
                with { Services = 1 };
            var old = ProgressPoint.New(other, 10, movie, 0, true, DateTimeOffset.UtcNow.AddMinutes(8), []);
            await resumed.Dispatch(owner, work with { Points = [old] }, account.PolicyRevision, true, (_, f) => f, ct);
            check(fake.Writes == writes + 1, "fast clock does not export pre-authorization watches after restart");
            await resumed.Dispatch(owner, work with { Points = [delegated] }, account.PolicyRevision, true, (_, f) => f, ct);
            check(fake.Writes == writes + 2, "a new linked watch reaches Trakt with the source clock thirteen minutes slow");
            resumed.Configure(owner, 1, saved.Authorization, 1, false, 15, []);
            await resumed.Dispatch(owner, work with { Points = [delegated with { Id = Guid.NewGuid() }] }, account.PolicyRevision, true, (_, f) => f, ct);
            check(fake.Writes == writes + 2, "revocation invalidates stale frames");
            var busy = current with { Id = Guid.NewGuid(), At = DateTimeOffset.UtcNow.AddSeconds(1) };
            fake.RejectNext = true;
            var latest = reloaded.Read(owner, a => a.PolicyRevision);
            await resumed.Dispatch(owner, work with { Points = [busy] }, latest, true, (_, f) => f, ct);
            check(reloaded.Read(owner, a => a.Providers.Single().Deliveries[busy.Id].State == "Retry"),
                "HTTP 429 records a retry instead of an unknown mutation");
            reloaded.Update(owner, a =>
            {
                var connection = a.Providers.Single();
                connection.RetryAfter = default;
                connection.Finish(busy.Id, "Retry", DateTimeOffset.UtcNow.AddMinutes(-16));
                return true;
            });
            await resumed.Dispatch(owner, work with { Points = [busy] }, latest, true, (_, f) => f, ct);
            check(fake.Writes == writes + 3 && reloaded.Read(owner, a =>
                a.Providers.Single().Deliveries[busy.Id].State == "Confirmed"), "approved retry executes once");
            var changed = busy with { Id = Guid.NewGuid(), At = DateTimeOffset.UtcNow.AddSeconds(2) };
            fake.OnWrite = () => reloaded.Update(owner, a =>
            {
                a.Providers.Single().Id = Guid.NewGuid();
                a.Providers.Single().Deliveries.Clear();
                return true;
            });
            await resumed.Dispatch(owner, work with { Points = [changed] }, latest, true, (_, f) => f, ct);
            check(reloaded.Read(owner, a => a.Providers.Single().Deliveries.Count == 0),
                "late receipt must not attach to a replacement connection");
            var replacement = Guid.NewGuid();
            fake.OnWrite = () =>
            {
                reloaded.Update(owner, a =>
                {
                    a.Providers.Single().Authorization = replacement;
                    a.Providers.Single().Deliveries.Clear();
                    return true;
                });
                throw new HttpRequestException("previous session");
            };
            await resumed.Dispatch(owner, work with { Points = [changed with { Id = Guid.NewGuid() }] }, latest, true, (_, f) => f, ct);
            var afterFailure = reloaded.Read(owner, a => a.Providers.Single());
            check(afterFailure.Authorization == replacement && afterFailure.Deliveries.Count == 0 &&
                afterFailure.Error == null && afterFailure.RetryAfter == default,
                "late failure cannot suspend a replacement authorization even if the connection ID matches");
            fake.OnWrite = null;
            var linkId = Guid.NewGuid();
            reloaded.Update(owner, a =>
            {
                a.Links.Add(new(linkId, "B", "test", other, DateTimeOffset.UtcNow, []));
                a.Applied[other] = delegated;
                return true;
            });
            reloaded.Unlink(owner, linkId);
            check(reloaded.Read(owner, a => a.Applied.Count == 0 && a.Providers.Count == 1 &&
                a.Baseline.GetValueOrDefault(other) == -1), "last peer disconnect clears remote state but preserves independent connection");
            reloaded.Update(owner, a =>
            {
                a.Links.Add(new(linkId, "B", "test", other, DateTimeOffset.UtcNow, []));
                a.Providers.Single().Finish(current.Id, "Confirmed", current.At);
                return true;
            });
            await resumed.Remove(owner, 1, replacement);
            var detached = new SyncStore(root.FullName).Read(owner, a => a);
            var seen = ProviderFlow.Mark(detached, work, (_, f) => f, _ => false);
            check(detached.Providers.Count == 0 && !JsonSerializer.Serialize(detached).Contains(saved.Encrypted) &&
                seen.Points.Single().Confirmed == 1, "disconnect revokes credentials but never reopens a delivered event downstream");
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task CheckMissing(Action<bool,string> check, SyncStore store, ProviderHub hub, Mock fake,
        ProviderToken token, CancellationToken ct)
    {
        foreach (var (provider, state) in new[] { (1, HttpStatusCode.NotFound), (1, HttpStatusCode.UnprocessableEntity), (2, HttpStatusCode.NotFound) })
        {
            var owner = Guid.NewGuid();
            await hub.Connect(owner, provider, token, ct);
            hub.Configure(owner, provider, store.Read(owner, a => a.Providers.Single().Authorization), provider == 1 ? 1 : 4, false, 15, []);
            var account = store.Read(owner, a => a);
            ProgressPoint Watched(int sequence, string id) => ProgressPoint.New(account.Node, sequence, provider == 1
                ? new("Movie", new() { ["Tmdb"] = id }, null, null, null, 60000000000, "")
                : new("Episode", new(), new() { ["AniList"] = id }, 1, 3, 12000000000, ""), 0, true, DateTimeOffset.UtcNow, []);
            var missing = Watched(1, "404404");
            var valid = Watched(2, provider == 1 ? "900" : "321");
            fake.Missing = state;
            await hub.Dispatch(owner, new([account.Node], [missing, valid], []), account.PolicyRevision, true, (_, f) => f, ct);
            var after = store.Read(owner, a => a.Providers.Single());
            check(after.Deliveries[missing.Id].State == "Skipped" && after.Deliveries[valid.Id].State == "Confirmed" &&
                after.RetryAfter == default && after.Error == null,
                $"provider {provider} answering {(int)state} for one title cannot hold back the next one");
        }
    }

    // AniList only takes the next episode. One that was sent too soon is sent again when the one before it has gone.
    private static async Task CheckGap(Action<bool,string> check, SyncStore store, ProviderHub hub, Mock fake,
        ProviderToken token, CancellationToken ct)
    {
        var owner = Guid.NewGuid();
        await hub.Connect(owner, 2, token, ct);
        hub.Configure(owner, 2, store.Read(owner, a => a.Providers.Single().Authorization), 4, false, 15, []);
        var account = store.Read(owner, a => a);
        var (sequence, seen) = (0, new Dictionary<int, ProgressPoint>());
        void Watch(params int[] numbers)
        {
            foreach (var number in numbers)
                seen[number] = ProgressPoint.New(account.Node, ++sequence,
                    new("Episode", new(), new() { ["AniList"] = "321" }, 1, number, 14400000000, ""), 0, true, DateTimeOffset.UtcNow, []);
        }
        async Task Cycle()
        {
            store.Update(owner, a => { var p = a.Providers.Single(); p.RetryAfter = p.Next = default; return true; });
            await hub.Dispatch(owner, new([account.Node], [.. seen.Values], []), account.PolicyRevision, false, (_, f) => f, ct);
        }
        string State(int number) => store.Read(owner, a => a.Providers.Single().Deliveries.GetValueOrDefault(seen[number].Id)?.State) ?? "-";
        bool All(string state, params int[] numbers) => numbers.All(n => State(n) == state);
        (fake.Listed, fake.Reads) = (0, 0);
        try
        {
            Watch(1, 2, 3);
            await Cycle();
            // The fifth is finished before the fourth, which stayed a few minutes short.
            Watch(5);
            await Cycle();
            check(fake.Listed == 3 && State(5) == "Gap" && JsonSerializer.Serialize(hub.Status(store.Read(owner, a => a))).Contains("\"Skipped\":1"),
                "an episode sent before the one that comes first is left out, and counted");
            var reads = fake.Reads;
            await Cycle();
            check(fake.Reads == reads, "and the service is not asked about it again while nothing changes");
            Watch(6);
            await Cycle();
            check(State(6) == "Gap" && fake.Reads == reads + 1, "a later one is asked about once");
            check(ProviderFlow.Mark(store.Read(owner, a => a), new([account.Node], [seen[5] with { Services = 2 }], []), (_, f) => f, _ => true)
                .Points.Single().Handled == 0, "what waits is not passed to the other servers as dealt with");
            // The one that was missing fails once. The ones that waited go behind it, not a whole interval later.
            Watch(4);
            fake.RejectNext = true;
            await Cycle();
            check(fake.Listed == 3 && State(4) == "Retry" && All("Gap", 5, 6), "while the missing one cannot be sent, the others wait");
            store.Update(owner, a =>
            {
                var p = a.Providers.Single();
                p.Deliveries[seen[4].Id] = p.Deliveries[seen[4].Id] with { At = DateTimeOffset.UtcNow.AddMinutes(-16) };
                return true;
            });
            await Cycle();
            check(fake.Listed == 6 && All("Confirmed", 4, 5, 6), "once the missing one goes, the ones that waited go after it in the same cycle");
            // A real jump still waits, and an earlier one that jumps too stops the series for that cycle.
            Watch(12);
            await Cycle();
            reads = fake.Reads;
            await Cycle();
            check(State(12) == "Gap" && fake.Reads == reads, "a real jump waits, without asking again");
            Watch(10);
            await Cycle();
            check(All("Gap", 10, 12) && fake.Reads == reads + 1, "an earlier one that also jumps is asked about, and the later one is not");
            // More of them than fit in one cycle.
            foreach (var number in new[] { 8, 9, 11 })
            {
                Watch(number);
                await Cycle();
                await Cycle();
            }
            reads = fake.Reads;
            await Cycle();
            check(fake.Reads == reads, "and nothing is asked again");
            check(fake.Listed == 6 && All("Gap", 8, 9, 10, 11, 12), "each one waits for its turn");
            Watch(7);
            await Cycle();
            check(fake.Listed == 11 && All("Confirmed", 7, 8, 9, 10, 11) && State(12) == "Gap", "five go in one cycle");
            await Cycle();
            check(fake.Listed == 12 && State(12) == "Confirmed", "and the one that did not fit goes in the next one");
            // The user corrects the list there, and no earlier episode is ever going to be sent from here.
            fake.Episodes = 24;
            Watch(20);
            await Cycle();
            fake.Listed = 19;
            await Cycle();
            check(State(20) == "Gap", "nothing says that the list has changed");
            Watch(21);
            await Cycle();
            await Cycle();
            await Cycle();
            check(fake.Listed == 21 && All("Confirmed", 20, 21), "the next one that cannot go makes the first one be asked about again");
        }
        finally { (fake.Listed, fake.Episodes) = (null, 12); }
    }

    // A token is renewed while the one that renews it is still good, also with nothing to send.
    private static async Task CheckRenewal(Action<bool,string> check, SyncStore store, ProviderHub hub, Mock fake, ProviderVault vault,
        ProviderToken token, CancellationToken ct)
    {
        var owner = Guid.NewGuid();
        await hub.Connect(owner, 1, token, ct);
        var session = store.Read(owner, a => a.Providers.Single().Authorization);
        var node = store.Read(owner, a => a.Node);
        async Task<int> Idle(ProviderToken held)
        {
            store.Update(owner, a =>
            {
                var p = a.Providers.Single();
                p.Encrypted = vault.Lock(owner, 1, held);
                p.RetryAfter = p.Next = default;
                p.Error = null;
                return true;
            });
            var before = fake.Renewals;
            for (var i = 0; i < 2; i++)
                await hub.Dispatch(owner, new([node], [], []), store.Read(owner, a => a.PolicyRevision), false, (_, f) => f, ct);
            return fake.Renewals - before;
        }
        var now = DateTimeOffset.UtcNow;
        check(await Idle(token with { Expires = now.AddDays(7), Issued = now }) == 0, "a token of today is left alone");
        check(await Idle(token with { Expires = now.AddDays(5), Issued = now.AddDays(-2) }) == 0, "and one that has not lived half of its time");
        check(await Idle(token with { Expires = now.AddDays(3), Issued = now.AddDays(-4) }) == 1,
            "past the half it is renewed with nothing to send, and with nothing chosen to send, and only once");
        check(vault.Unlock(owner, 1, store.Read(owner, a => a.Providers.Single().Encrypted)).Issued > now.AddMinutes(-1),
            "the new one says when it was issued");
        check(await Idle(token with { Expires = now.AddMinutes(-1), Issued = now.AddHours(-2) }) == 1, "one that has expired is renewed too");
        check(await Idle(token with { Expires = now.AddMinutes(-1) }) == 1 && await Idle(token with { Expires = now.AddDays(20) }) == 0,
            "one saved without its date is renewed only when it expires");
        hub.Configure(owner, 1, session, 1, false, 0, []);
        check(await Idle(token with { Expires = now.AddDays(3), Issued = now.AddDays(-4) }) == 1, "also when it only sends by hand");
        string? Notice() => JsonSerializer.SerializeToElement(hub.Status(store.Read(owner, a => a))).GetProperty("Connections")[0].GetProperty("Error").GetString();
        void Later() => store.Update(owner, a => { var p = a.Providers.Single(); p.RenewAfter = p.RenewAfter.AddMinutes(-16); return true; });
        // The renewal fails while the token still works.
        var held = token with { Expires = now.AddDays(3), Issued = now.AddDays(-4) };
        hub.Configure(owner, 1, session, 1, false, 15, []);
        foreach (var (refused, denied) in new[] { (false, false), (true, false), (true, true) })
        {
            if (denied) fake.Fail = new HttpRequestException(null, null, HttpStatusCode.Unauthorized);
            else if (refused) fake.BadRequest = """{"error":"invalid_grant"}""";
            else fake.Fail = new HttpRequestException(null, null, HttpStatusCode.BadGateway);
            var (count, writes) = (fake.Renewals, fake.Writes);
            var film = ProgressPoint.New(node, store.Read(owner, a => a.Revision) + (denied ? 3 : refused ? 2 : 1), new("Movie", new() { ["Tmdb"] = "900" }, null, null, null, 60000000000, ""), 0, true, DateTimeOffset.UtcNow, []);
            store.Update(owner, a => { var p = a.Providers.Single(); p.Encrypted = vault.Lock(owner, 1, held); p.RetryAfter = p.Next = p.RenewAfter = default; return true; });
            for (var i = 0; i < 2; i++) await hub.Dispatch(owner, new([node], [film], []), store.Read(owner, a => a.PolicyRevision), true, (_, f) => f, ct);
            check(fake.Writes == writes + 1 && store.Read(owner, a => a.Providers.Single().Deliveries[film.Id].State) == "Confirmed", "it is still used to send");
            check(fake.Renewals == count, "and the renewal waits");
            check(Notice() == (refused ? "Vuelve a autorizar la cuenta." : null), "a renewal that is refused says what to do, although the deliveries go");
            if (!refused) Later();
            await hub.Dispatch(owner, new([node], [], []), store.Read(owner, a => a.PolicyRevision), true, (_, f) => f, ct);
            check(fake.Renewals == count + (refused ? 0 : 1), "later it is tried again, unless it was refused");
        }
        store.Update(owner, a => { var p = a.Providers.Single(); p.Encrypted = vault.Lock(owner, 1, token with { Expires = now.AddMinutes(4), Issued = now.AddDays(-7) }); return true; });
        await hub.Dispatch(owner, new([node], [], []), store.Read(owner, a => a.PolicyRevision), true, (_, f) => f, ct);
        check(Notice() == null && store.Read(owner, a => a.Providers.Single().RenewAfter) == default, "when it is about to expire it is tried anyway, and the notice goes");
        fake.BadRequest = """{"error":"invalid_grant"}""";
        await Idle(token with { Expires = now.AddMinutes(4), Issued = now.AddDays(-4) });
        check(store.Read(owner, a => a.Providers.Single().Error) == "Vuelve a autorizar la cuenta.", "with one that is about to expire, a refused renewal stops the deliveries");
        fake.Fail = new HttpRequestException(HttpRequestError.ConnectionError);
        await Idle(token with { Expires = now.AddMinutes(4), Issued = now.AddDays(-4) });
        var after = store.Read(owner, a => a.Providers.Single());
        check(after.Error == "No se pudo renovar la autorización. Se reintentará en 15 minutos." && after.RetryAfter > now,
            "one that could not be asked for says so, and not that a delivery failed");
        store.Update(owner, a => { var p = a.Providers.Single(); p.RetryAfter = p.Next = default; return true; });
        var renewed = fake.Renewals;
        await hub.Dispatch(owner, new([node], [], []), store.Read(owner, a => a.PolicyRevision), false, (_, f) => f, ct);
        check(fake.Renewals == renewed + 1 && store.Read(owner, a => a.Providers.Single().Error) == null, "and the notice goes when it is renewed");
        await hub.Remove(owner, 1, session);
    }

    // The access expired or was revoked, and the user authorizes the same account again.
    private static async Task CheckAgain(Action<bool,string> check, SyncStore store, ProviderHub hub, Mock fake, ProviderVault vault,
        ProviderToken token, MediaKey movie, CancellationToken ct)
    {
        var owner = Guid.NewGuid();
        await hub.Connect(owner, 1, token, ct);
        var folder = Guid.NewGuid();
        hub.Configure(owner, 1, store.Read(owner, a => a.Providers.Single().Authorization), 3, true, 60, [folder], new() { [Guid.NewGuid()] = 3 });
        var before = store.Read(owner, a => a.Providers.Single());
        var node = store.Read(owner, a => a.Node);
        ProgressPoint Film(int n) => ProgressPoint.New(node, n, movie, 0, true, DateTimeOffset.UtcNow.AddSeconds(n), []);
        Task Send(params ProgressPoint[] points) => hub.Dispatch(owner, new([node], points, []), store.Read(owner, a => a.PolicyRevision), true, (_, f) => f, ct);
        var (first, second) = (Film(1), Film(2));
        await Send(first);
        fake.DenyNext = true;
        await Send(first, second);
        check(store.Read(owner, a => a.Providers.Single()) is { Error: "Vuelve a autorizar la cuenta." } denied && denied.RetryAfter > DateTimeOffset.UtcNow, "the access does not work any more");
        await hub.Connect(owner, 1, token with { Refresh = "another" }, ct);
        var after = store.Read(owner, a => a.Providers.Single());
        check(after.Error == null && after.RetryAfter == default && after.Authorization != before.Authorization && vault.Unlock(owner, 1, after.Encrypted).Refresh == "another",
            "the new one takes its place, and a page with the old one cannot change it");
        check(after.Id == before.Id && after.Mask == 3 && after.IncludeLinked && after.Minutes == 60 && after.Exclude.SequenceEqual([folder])
            && after.Starts.OrderBy(s => s.Key).SequenceEqual(before.Starts.OrderBy(s => s.Key)) && after.Deliveries[first.Id].State == "Confirmed", "with the same settings and receipts");
        store.Update(owner, a => { var p = a.Providers.Single(); p.Deliveries[second.Id] = p.Deliveries[second.Id] with { At = DateTimeOffset.UtcNow.AddMinutes(-16) }; return true; });
        var writes = fake.Writes;
        await Send(first, second);
        check(fake.Writes == writes + 1 && store.Read(owner, a => a.Providers.Single().Deliveries[second.Id].State) == "Confirmed", "what was waiting is sent, and only that");
        store.Update(owner, a => { a.Providers.Single().Account = "somebody else"; return true; });
        var other = "";
        try { await hub.Connect(owner, 1, token, ct); } catch (InvalidOperationException ex) { other = ex.Message; }
        check(other == ProviderHub.OtherAccount && store.Read(owner, a => a.Providers.Single().Authorization) == after.Authorization, "another account does not take its place");
        await hub.Remove(owner, 1, after.Authorization);
    }

    // With no frequency, one click sends everything that there was at that moment.
    private static async Task CheckByHand(Action<bool,string> check, SyncStore store, ProviderHub hub, Mock fake, ProviderToken token, CancellationToken ct)
    {
        var owner = Guid.NewGuid();
        await hub.Connect(owner, 1, token, ct);
        check(store.Active().Contains(owner), "an account with a service is looked at, so that its token is renewed");
        hub.Configure(owner, 1, store.Read(owner, a => a.Providers.Single().Authorization), 1, false, 0, []);
        var node = store.Read(owner, a => a.Node);
        var points = Enumerable.Range(1, 12).Select(n => ProgressPoint.New(node, n, new("Movie", new() { ["Tmdb"] = "900" + n }, null, null, null, 60000000000, ""),
            0, true, DateTimeOffset.UtcNow, [])).ToList();
        int Sent() => store.Read(owner, a => a.Providers.Single().Deliveries.Values.Count(d => d.State == "Confirmed"));
        Task Cycle(bool manual = false) => hub.Dispatch(owner, new([node], [.. points], []), store.Read(owner, a => a.PolicyRevision), manual, (_, f) => f, ct);
        await Cycle();
        check(Sent() == 0, "nothing goes by itself");
        await Cycle(manual: true);
        check(Sent() == 5, "a click sends the first ones");
        await Task.Delay(20);
        points.Add(ProgressPoint.New(node, 13, new("Movie", new() { ["Tmdb"] = "90013" }, null, null, null, 60000000000, ""), 0, true, DateTimeOffset.UtcNow, []));
        fake.RejectNext = true;
        await Cycle();
        check(Sent() == 5 && store.Read(owner, a => a.Providers.Single()) is { Until: not null } left && left.RetryAfter > DateTimeOffset.UtcNow, "a failure is tried again later");
        // The next cycles, with the waits over.
        async Task Later()
        {
            for (var i = 0; i < 4; i++)
            {
                store.Update(owner, a =>
                {
                    var p = a.Providers.Single();
                    (p.RetryAfter, p.Next) = (default, default);
                    foreach (var (id, d) in p.Deliveries.Where(d => d.Value.State != "Confirmed").ToArray()) p.Deliveries[id] = d with { At = DateTimeOffset.UtcNow.AddMinutes(-16) };
                    return true;
                });
                await Cycle();
            }
        }
        await Later();
        check(Sent() == 12 && store.Read(owner, a => a.Providers.Single().Until) == null, "the others follow in the next cycles, but not what is watched after the click");
        await Cycle(manual: true);
        check(Sent() == 13, "until the next one");
        void Add(int from, int count) => points.AddRange(Enumerable.Range(from, count).Select(n => ProgressPoint.New(node, n,
            new("Movie", new() { ["Tmdb"] = "900" + n }, null, null, null, 60000000000, ""), 0, true, DateTimeOffset.UtcNow, [])));
        // Also when everything fitted in one time, and the service refused it for now or did not answer.
        foreach (var (from, broken) in new[] { (14, false), (16, true) })
        {
            Add(from, 2);
            fake.RejectNext = !broken;
            if (broken) fake.OnRequest = () => throw new HttpRequestException();
            await Cycle(manual: true);
            fake.OnRequest = null;
            check(Sent() == from - 1, "a service that fails receives nothing");
            await Later();
            check(Sent() == from + 1, "the click still counts after a failure");
        }
        Add(18, 7);
        await Cycle(manual: true);
        hub.Configure(owner, 1, store.Read(owner, a => a.Providers.Single().Authorization), 1, false, 0, []);
        await Cycle();
        check(Sent() == 22, "changing the settings ends what a click had begun");
        await hub.Remove(owner, 1, store.Read(owner, a => a.Providers.Single().Authorization));
    }

    // The service hands over a token only once, so it is either saved or revoked.
    private static async Task CheckSignIn(Action<bool,string> check, SyncStore store, ProviderHub hub, Mock fake)
    {
        var owners = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        foreach (var each in owners) await hub.Start(each, default);
        // A second tab gets the code that the first one shows, so that either of them can finish.
        var codes = fake.Codes;
        check(JsonSerializer.Serialize(await hub.Start(owners[0], default)) == JsonSerializer.Serialize(await hub.Start(owners[0], default))
            && fake.Codes == codes, "asking for a code twice gives the same one");
        await Task.Delay(TimeSpan.FromSeconds(5.1));
        using var closed = new CancellationTokenSource();
        fake.OnRequest = closed.Cancel;
        var connected = false;
        try { connected = await hub.Poll(owners[0], closed.Token); } catch (OperationCanceledException) { }
        fake.OnRequest = null;
        check(connected && store.Read(owners[0], a => a.Providers.Count) == 1, "closing the page does not lose a new authorization");
        var revoked = fake.Revoked;
        var failed = false;
        fake.Unnamed = true;
        try { await hub.Poll(owners[1], default); } catch (HttpRequestException) { failed = true; }
        fake.Unnamed = false;
        check(failed && fake.Revoked == revoked + 1 && store.Read(owners[1], a => a.Providers.Count) == 0,
            "an authorization that cannot be saved is revoked");
        // The user said no in the service. Its code is over, and asking again must bring another one.
        var refused = false;
        fake.Refused = true;
        try { await hub.Poll(owners[2], default); } catch (HttpRequestException) { refused = true; }
        fake.Refused = false;
        var issued = fake.Codes;
        await hub.Start(owners[2], default);
        check(refused && fake.Codes == issued + 1, "a code that the service refused is not given again");
    }

    private static async Task CheckRemoval(Action<bool,string> check, SyncStore store, ProviderHub hub, Mock fake, ProviderVault vault,
        ProviderToken token, MediaKey movie, CancellationToken ct)
    {
        // The user disconnects the service in the middle of a delivery, or while its token is being renewed.
        foreach (var renewing in new[] { false, true })
        {
            var owner = Guid.NewGuid();
            await hub.Connect(owner, 1, token, ct);
            var session = store.Read(owner, a => a.Providers.Single().Authorization);
            hub.Configure(owner, 1, session, 1, false, 15, []);
            // Without any other connection, the whole account is deleted.
            if (!renewing) await hub.Connect(owner, 2, token, ct);
            else store.Update(owner, a => a.Providers.Single().Encrypted = vault.Lock(owner, 1, token with { Expires = DateTimeOffset.UtcNow }));
            var account = store.Read(owner, a => a);
            var points = Enumerable.Range(1, 2).Select(n => ProgressPoint.New(account.Node, account.Revision + n,
                movie with { Ids = new() { ["Tmdb"] = "900" + n } }, 0, true, DateTimeOffset.UtcNow, [])).ToArray();
            var (writes, revoked, prompt) = (fake.Writes, fake.Revoked, false);
            void Remove() => prompt = Task.Run(() => hub.Remove(owner, 1, session)).Wait(2000);
            if (renewing) fake.OnRenew = Remove; else fake.OnWrite = Remove;
            await hub.Dispatch(owner, new([account.Node], points, []), account.PolicyRevision, true, (_, f) => f, ct);
            fake.OnRenew = fake.OnWrite = null;
            var after = store.Read(owner, a => a);
            check(prompt && after.Providers.All(p => p.Provider != 1), "a service is disconnected without waiting for its deliveries");
            check(fake.Writes == writes + (renewing ? 0 : 1) && fake.Revoked == revoked + (renewing ? 2 : 1),
                "after disconnecting nothing else is sent and no session stays open");
            check(renewing || after.PastDeliveries[1].Deliveries.ContainsKey(points[0].Id), "the delivery in progress is remembered");
        }
    }

    private static async Task CheckQueue(Action<bool,string> check, SyncStore store, ProviderHub hub, Mock fake,
        ProviderToken token, CancellationToken ct)
    {
        var owner = Guid.NewGuid();
        await hub.Connect(owner, 2, token, ct);
        hub.Configure(owner, 2, store.Read(owner, a => a.Providers.Single().Authorization), 4, false, 15, []);
        var account = store.Read(owner, a => a);
        ProgressPoint Episode(int sequence, string series, int number) => ProgressPoint.New(account.Node, sequence,
            new("Episode", new(), new() { ["AniList"] = series }, 1, number, 12000000000, ""), 0, true, DateTimeOffset.UtcNow, []);
        Task Send(params ProgressPoint[] points) =>
            hub.Dispatch(owner, new([account.Node], points, []), account.PolicyRevision, true, (_, f) => f, ct);
        string? State(ProgressPoint point) => store.Read(owner, a => a.Providers.Single().Deliveries.GetValueOrDefault(point.Id)?.State);
        void Age(ProgressPoint point, double minutes) => store.Update(owner, a =>
        {
            var p = a.Providers.Single();
            p.RetryAfter = default;
            p.Deliveries[point.Id] = p.Deliveries[point.Id] with { At = DateTimeOffset.UtcNow.AddMinutes(-minutes) };
            return true;
        });

        var broken = Episode(1, "404404", 3);
        var other = Episode(2, "321", 3);
        fake.Missing = HttpStatusCode.InternalServerError;
        await Send(broken, other);
        Age(broken, 16);
        await Send(broken, other);
        check(State(broken) == "Retry" && State(other) == "Confirmed", "a title that always fails does not hold back the others");
        fake.Missing = HttpStatusCode.NotFound;

        store.Update(owner, a => { a.Providers.Single().RetryAfter = default; return true; });
        var third = Episode(3, "555", 3);
        var fourth = Episode(4, "555", 4);
        fake.Fail = new HttpRequestException(null, null, HttpStatusCode.BadGateway);
        await Send(third, fourth);
        // The pause of the service ends a moment before the pause of the episode.
        Age(third, 14.9);
        await Send(third, fourth);
        check(State(third) == "Retry" && State(fourth) == null, "a later episode waits for the one being retried");
        Age(third, 16);
        await Send(third, fourth);
        check(State(third) == "Confirmed", "the pending episode goes first");

        var late = Episode(6, "777", 3);
        var early = Episode(5, "777", 4);
        var idle = store.Read(owner, a => a.Providers.Single());
        check(ProviderFlow.Queue(idle, [early, late], DateTimeOffset.UtcNow, 5).SequenceEqual([late, early]),
            "episodes of one series are sent in order");
        fake.Saved = 2;
        await Send(late, early);
        check(State(late) == "Uncertain" && State(early) == null, "an uncertain episode holds the next one in the same batch");
        fake.Saved = 3;

        store.Update(owner, a =>
        {
            var p = a.Providers.Single();
            p.Minutes = 1440;
            p.RetryAfter = p.Next = default;
            return true;
        });
        fake.Fail = new HttpRequestException(null, null, HttpStatusCode.Forbidden);
        await Send(Episode(7, "888", 3));
        check(store.Read(owner, a => a.Providers.Single()) is { Error: "Envío aplazado. Se reintentará en 15 minutos." } waiting &&
            waiting.Next < DateTimeOffset.UtcNow.AddMinutes(16), "a daily schedule also retries after 15 minutes");

        // AniList answers 400 to an expired or revoked token, and also to other errors.
        async Task<(string? Error, string? State)> Refuse(string message, string series)
        {
            var point = Episode(8, series, 3);
            store.Update(owner, a =>
            {
                a.Providers.Single().RetryAfter = a.Providers.Single().Next = default;
                return true;
            });
            fake.BadRequest = "{\"data\":null,\"errors\":[{\"message\":\"" + message + "\",\"status\":400}]}";
            await Send(point);
            return (store.Read(owner, a => a.Providers.Single().Error), State(point));
        }
        check(await Refuse("Invalid token", "889") == ("Vuelve a autorizar la cuenta.", "Retry"),
            "an expired AniList token asks for a new authorization");
        check(await Refuse("Validation error", "890") == ("Envío aplazado. Se reintentará en 15 minutos.", "Retry"),
            "other AniList errors do not blame the authorization");
    }

    private static async Task CheckOutage(Action<bool,string> check, SyncStore store, ProviderHub hub, Mock fake,
        ProviderVault vault, ProviderToken token, CancellationToken ct)
    {
        var owner = Guid.NewGuid();
        await hub.Connect(owner, 1, token, ct);
        hub.Configure(owner, 1, store.Read(owner, a => a.Providers.Single().Authorization), 1, false, 15, []);
        var account = store.Read(owner, a => a);
        var sequence = 0;
        ProgressPoint Watched() => ProgressPoint.New(account.Node, ++sequence,
            new("Movie", new() { ["Tmdb"] = "900" }, null, null, null, 60000000000, ""), 0, true, DateTimeOffset.UtcNow, []);
        Task Send(ProgressPoint point, CancellationToken stop = default) =>
            hub.Dispatch(owner, new([account.Node], [point], []), account.PolicyRevision, true, (_, f) => f, stop);
        string State(ProgressPoint point) => store.Read(owner, a => a.Providers.Single().Deliveries[point.Id].State);
        void Wait(ProgressPoint point) => store.Update(owner, a =>
        {
            var p = a.Providers.Single();
            p.RetryAfter = default;
            p.Deliveries[point.Id] = p.Deliveries[point.Id] with { At = DateTimeOffset.UtcNow.AddMinutes(-16) };
            return true;
        });

        foreach (var (failure, name) in new (Exception, string)[] {
            (new HttpRequestException(null, null, HttpStatusCode.ServiceUnavailable), "503"),
            (new HttpRequestException(null, null, HttpStatusCode.Forbidden), "403"),
            (new HttpRequestException(HttpRequestError.ConnectionError), "refused connection"),
            (new HttpRequestException(HttpRequestError.NameResolutionError), "DNS failure") })
        {
            var point = Watched();
            var writes = fake.Writes;
            store.Update(owner, a => { a.Providers.Single().RetryAfter = default; return true; });
            fake.Fail = failure;
            await Send(point);
            check(State(point) == "Retry" && fake.Writes == writes, name + " is known not to have been delivered");
            Wait(point);
            await Send(point);
            check(State(point) == "Confirmed" && fake.Writes == writes + 1, name + " is sent once the service returns");
        }

        store.Update(owner, a => { a.Providers.Single().RetryAfter = default; return true; });
        var lost = Watched();
        var before = fake.Writes;
        fake.Fail = new HttpRequestException(HttpRequestError.ResponseEnded);
        await Send(lost);
        check(State(lost) == "Uncertain", "a lost reply is not resent blindly");
        for (var i = 0; i < 5; i++)
        {
            Wait(lost);
            fake.Fail = new HttpRequestException(null, null, HttpStatusCode.BadGateway);
            await Send(lost);
        }
        check(store.Read(owner, a => a.Providers.Single().Deliveries[lost.Id]) is { State: "Uncertain", Checks: 0 } && fake.Writes == before,
            "checks that cannot reach the service are not used up");
        async Task<string?> Compare(string ids)
        {
            var watched = Watched();
            fake.Fail = new HttpRequestException(HttpRequestError.ResponseEnded);
            store.Update(owner, a => { a.Providers.Single().RetryAfter = default; return true; });
            await Send(watched);
            Wait(watched);
            fake.Rows = """[{"type":"movie","watched_at":"AT","movie":{"ids":{IDS}}}]"""
                .Replace("AT", watched.At.UtcDateTime.ToString("O")).Replace("IDS", ids);
            await Send(watched);
            fake.Rows = null;
            return State(watched);
        }
        check(await Compare("\"tmdb\":900,\"imdb\":\"tt7654321\"") == "Confirmed", "a delivered play is recognized by any of its IDs");
        check(await Compare("\"imdb\":\"tt7654321\"") == "Uncertain", "a play that cannot be compared is not sent again");
        check(await Compare("\"tmdb\":901") == "Retry", "another title at the same time does not count as delivered");
        Wait(lost);
        await Send(lost);
        check(State(lost) == "Retry" && fake.Writes == before, "a verified absence schedules another attempt");
        Wait(lost);
        await Send(lost);
        check(State(lost) == "Confirmed" && fake.Writes == before + 1, "a verified absence is delivered");
        var hopeless = Watched();
        for (var i = 0; i < 12; i++)
        {
            fake.Fail = i % 2 == 0 ? new HttpRequestException(HttpRequestError.ResponseEnded) : null;
            await Send(hopeless);
            if (i < 11) Wait(hopeless);
        }
        check(store.Read(owner, a => a.Providers.Single().Deliveries[hopeless.Id]) is { State: "Uncertain", Checks: 3 },
            "verified absences lead to a limited number of attempts");
        fake.Fail = null;

        using var closed = new CancellationTokenSource();
        var closing = Watched();
        store.Update(owner, a => { a.Providers.Single().RetryAfter = default; return true; });
        fake.OnRequest = closed.Cancel;
        try { await Send(closing, closed.Token); } catch (OperationCanceledException) { }
        fake.OnRequest = null;
        check(State(closing) == "Confirmed", "closing the page does not cut a claimed delivery");
        using var gone = new CancellationTokenSource();
        gone.Cancel();
        var untouched = Watched();
        try { await Send(untouched, gone.Token); } catch (OperationCanceledException) { }
        check(!store.Read(owner, a => a.Providers.Single().Deliveries.ContainsKey(untouched.Id)), "a closed page does not claim anything new");

        void Expire() => store.Update(owner, a =>
        {
            var p = a.Providers.Single();
            p.RetryAfter = default;
            p.Encrypted = vault.Lock(owner, 1, token with { Refresh = "old", Expires = DateTimeOffset.UtcNow });
            return true;
        });
        using var rotating = new CancellationTokenSource();
        Expire();
        fake.OnRequest = rotating.Cancel;
        try { await Send(Watched(), rotating.Token); } catch (OperationCanceledException) { }
        fake.OnRequest = null;
        check(vault.Unlock(owner, 1, store.Read(owner, a => a.Providers.Single().Encrypted)).Refresh == "rotated",
            "closing the page during a renewal keeps the new token");
        Expire();
        fake.Fail = new HttpRequestException(null, null, HttpStatusCode.BadRequest);
        await Send(Watched());
        check(store.Read(owner, a => a.Providers.Single().Error) == "Vuelve a autorizar la cuenta.", "a rejected renewal asks to authorize again");
    }

    private static async Task CheckHeads(Action<bool,string> check, SyncStore store, ProviderHub hub, Mock fake,
        ProviderToken token, MediaKey movie, CancellationToken ct)
    {
        var owner = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var quick = new CompatAccount { Rules = new(Receive: 15) };
        await hub.Connect(owner, 1, token, ct);
        hub.Configure(owner, 1, store.Read(owner, s => s.Providers.Single().Authorization), 3, true, 15, [],
            new() { [a] = 0, [b] = 0, [quick.Node] = 0 });
        var account = store.Read(owner, s => s);
        var old = ProgressPoint.New(a, 100, movie, movie.Duration / 10, false, DateTimeOffset.UtcNow, []);
        var latest = ProgressPoint.New(b, 1, movie, movie.Duration / 2, false, old.At, [old]);
        var frame = new SyncFrame([a, b], [old, latest], []);
        Task Dispatch(params ProgressPoint[] points) => hub.Dispatch(owner, frame with { Points = points },
            account.PolicyRevision, true, (_, f) => f, ct);
        var before = fake.Progress.Count;
        await Dispatch(old, latest);
        await Dispatch(latest, old);
        check(fake.Progress.Skip(before).SequenceEqual([50d]) &&
            store.Read(owner, s => s.Providers.Single().Deliveries.Keys.SequenceEqual([latest.Id])),
            "Trakt receives only the causal head and never replays its ancestor on the next poll");
        var marked = ProviderFlow.Mark(account, frame, (_, f) => f, _ => true);
        check(marked.Points.Select(p => p.Handled).SequenceEqual([0, 1]), "reserve only the winning event");

        before = fake.Progress.Count;
        var next = ProgressPoint.New(b, 2, movie, latest.Position, false, latest.At, [latest]);
        await Dispatch(old, next with { Services = 0 });
        await Dispatch(old, next with { Handled = 1 });
        await Dispatch(old, next with { Position = 0, ClearedCategory = 2 });
        await Dispatch(old, next with { DecisionOrigin = a });
        await Dispatch(old, next with { Historical = true });
        await Dispatch(old, ProgressPoint.New(b, 3, movie, latest.Position, false, latest.At, []));
        var bridge = next with { Media = movie with { Ids = new() { ["Tmdb"] = "900", ["Imdb"] = "tt1234567" } } };
        var partial = ProgressPoint.New(b, 3, movie with { Ids = new() { ["Imdb"] = "tt1234567" } },
            latest.Position, false, latest.At, [bridge]);
        await Dispatch(bridge, partial, old);
        await hub.Dispatch(owner, frame with { Points = [old, next] }, account.PolicyRevision, true,
            (_, f) => f with { Points = f.Points.Where(p => p.Id != next.Id).ToArray() }, ct);
        check(fake.Progress.Count == before, "blocked, concurrent or ambiguous heads never expose stale progress");
        var cut = next with { Id = Guid.NewGuid(), Media = movie with { Edition = "extended", Duration = movie.Duration * 2 } };
        await Dispatch(old, cut);
        check(fake.Progress.Skip(before).SequenceEqual([25d]), "another cut has its own progress, and leaves behind what was played before it");
        await Dispatch(cut, ProgressPoint.New(b, 3, movie, 0, true, latest.At.AddMinutes(-5), []));
        check(store.Read(owner, s => s.Providers.Single().Deliveries.Count) == 3, "but a title that was finished is sent, whatever was played later");
        await Dispatch(cut, ProgressPoint.New(b, 4, movie, 0, true, latest.At.AddMinutes(-5), []),
            ProgressPoint.New(b, 5, cut.Media, 0, false, latest.At, [cut]) with { ClearedCategory = 1 });
        check(store.Read(owner, s => s.Providers.Single().Deliveries.Count) == 3, "unless its mark was removed later");
        // The third lasts almost the same as the other two, which are different cuts.
        ProgressPoint Lasts(int seconds) => ProgressPoint.New(Guid.NewGuid(), 1, movie with { Ids = new() { ["Tmdb"] = "902" }, Duration = TimeSpan.FromSeconds(6000 + seconds).Ticks }, 0, true, latest.At, []);
        ProgressPoint[] chain = [Lasts(0), Lasts(50), Lasts(25)];
        check(ProviderFlow.Candidates(account, new([.. chain.Select(p => p.Origin)], chain, [])).Length == 0, "a copy that could be any of two cuts leaves both out");
        before = fake.Progress.Count;

        var item = Guid.NewGuid();
        var visible = new CompatItem(item, movie, latest.Position, false, DateTimeOffset.UtcNow);
        quick.Observe([visible with { Position = 0 }], true);
        quick.Observe([visible], false);
        var remote = quick.Points().Single();
        check(account.Providers.Single().Allowed(account.Node, remote with { Services = 1 }),
            "Quick Connect progress would otherwise qualify for delivery");
        await Dispatch(remote);
        check(fake.Progress.Count == before, "include-linked cannot grant Quick Connect access to Trakt");

        store.Update(owner, s => { s.Conflicts.Add(new(item, "Movie", [next])); return true; });
        await Dispatch(next);
        store.Update(owner, s =>
        {
            s.Conflicts.Clear();
            s.Applied[item] = next with { Historical = true, DecisionOrigin = a };
            return true;
        });
        await Dispatch(old);
        check(fake.Progress.Count == before, "an unresolved conflict or a stored decision blocks stale writes");

        var unrelated = ProgressPoint.New(a, 101, movie with { Ids = new() { ["Tmdb"] = "901" } },
            latest.Position, false, latest.At, []);
        await Dispatch(old, unrelated);
        check(fake.Progress.Count == before + 1 && store.Read(owner, s => s.Providers.Single().Deliveries.ContainsKey(unrelated.Id)),
            "unrelated titles can still advance");

        MediaKey Film(int id) => movie with { Ids = new() { ["Tmdb"] = id.ToString() } };
        var here = ProgressPoint.New(a, 110, Film(930), latest.Position, false, latest.At, []);
        var there = ProgressPoint.New(b, 110, Film(930), latest.Position, false, latest.At.AddMinutes(-1), []);
        before = fake.Progress.Count;
        await Dispatch(here, there);
        await Dispatch(here, there);
        check(fake.Progress.Count == before + 1, "the same state reached on two servers is sent once");
        var solo = ProgressPoint.New(a, 111, Film(931), latest.Position, false, latest.At, []);
        await Dispatch(solo, ProgressPoint.New(b, 111, Film(931), latest.Position, false, latest.At.AddDays(-1), [], true));
        check(fake.Progress.Count == before + 2, "old history with the same state does not hold back new activity");

        var mine = ProgressPoint.New(a, 112, Film(932), latest.Position, false, latest.At, []) with { Services = 1 };
        var rival = ProgressPoint.New(b, 112, Film(932), movie.Duration / 4, false, latest.At, []);
        before = fake.Progress.Count;
        await Dispatch(mine, rival);
        check(fake.Progress.Count == before, "a conflict defers the delivery");
        var decided = ProgressPoint.Decide(a, 113, mine, [mine, rival]);
        check(decided.Valid() && decided.Delivery.Id == mine.Id && decided.Delivery.At == mine.At && decided.Services == 1,
            "a decision keeps the chosen event and its permissions");
        check(ProviderFlow.Mark(store.Read(owner, s => s), frame with { Points = [decided] }, (_, f) => f, _ => true).Points[0].Handled == 1,
            "the chosen event is reserved before it is sent");
        await Dispatch(decided);
        await Dispatch(decided);
        check(fake.Progress.Count == before + 1 && store.Read(owner, s => s.Providers.Single().Deliveries[mine.Id].State) == "Confirmed",
            "resolving the conflict sends the chosen event once");
        await Dispatch(ProgressPoint.Decide(a, 121, old, [old]));
        await Dispatch(ProgressPoint.Decide(b, 122, solo, [solo]));
        check(fake.Progress.Count == before + 1, "choosing something already sent or replaced sends nothing");
        // This server reserved its own event before it knew about the conflict, and the user resolves it on B.
        var reserved = ProgressPoint.New(account.Node, 116, Film(934), latest.Position, false, latest.At, []) with { Handled = 1, Confirmed = 0 };
        store.Update(owner, s => { s.Providers.Single().Starts[account.Node] = 0; return true; });
        await Dispatch(ProgressPoint.Decide(b, 117, reserved, [reserved]));
        check(fake.Progress.Count == before + 2, "a reservation of this server does not block its own event after a decision");
        before++;
        var past = ProgressPoint.New(a, 114, Film(933), latest.Position, false, latest.At, [], true);
        await Dispatch(ProgressPoint.Decide(a, 115, past, [past]));
        check(fake.Progress.Count == before + 1, "choosing old history sends nothing");
        check(!(decided with { Chosen = decided.Chosen! with { Origin = b } }).Valid() && !(mine with { Chosen = decided.Chosen }).Valid(),
            "a peer cannot attach another event to ordinary activity");

        store.Update(owner, s =>
        {
            s.Applied.Clear();
            s.Providers.Single().Minutes = 1440;
            s.Providers.Single().Next = default;
            return true;
        });
        fake.Sent.Clear();
        var backlog = Enumerable.Range(0, 6).Select(n => ProgressPoint.New(a, 200 + n,
            movie with { Ids = new() { ["Tmdb"] = (910 + n).ToString() } }, latest.Position, false, latest.At, [])).ToArray();
        Task Poll() => hub.Dispatch(owner, frame with { Points = backlog }, account.PolicyRevision, false, (_, f) => f, ct);
        before = fake.Progress.Count;
        fake.Slow = 150;
        await Poll();
        await Poll();
        fake.Slow = 0;
        check(fake.Progress.Count == before + 6 && store.Read(owner, s => s.Providers.Single().Next) > DateTimeOffset.UtcNow.AddHours(23),
            "a daily schedule drains its backlog before waiting for the next day");
        var gaps = fake.Sent.Zip(fake.Sent.Skip(1), (x, y) => System.Diagnostics.Stopwatch.GetElapsedTime(x, y).TotalMilliseconds).ToArray();
        check(gaps.Length == 5 && gaps.All(g => g >= 240),
            "Trakt writes respect the one per second limit, counted from its answer, also from one cycle to the next: " + string.Join(' ', gaps.Select(g => (int)g)));

        fake.DenyNext = true;
        await Dispatch(ProgressPoint.New(a, 300, movie with { Ids = new() { ["Tmdb"] = "920" } }, latest.Position, false, latest.At, []));
        check(store.Read(owner, s => s.Providers.Single().Error) == "Vuelve a autorizar la cuenta.",
            "a revoked token asks for a new authorization");
    }

    private sealed class Mock : HttpMessageHandler
    {
        public int Writes;
        public readonly List<double> Progress = [];
        public bool NoLeaks = true;
        public bool RejectNext;
        public string Page = """{"mediaId":321,"progress":3,"score":8.5,"media":{"format":"TV"}}""";
        public bool DenyNext;
        public HttpStatusCode Missing = HttpStatusCode.NotFound;
        public int Saved = 3, Episodes = 12, Renewals, Reads, Codes, Slow;
        public bool Refused;
        public readonly List<string> Auth = [];
        // When set, AniList remembers the progress that it is given.
        public int? Listed;
        public string Status = "CURRENT", Body = "";
        public readonly List<long> Sent = [];
        public Action? OnWrite;
        public Action? OnRequest;
        public Action? OnRenew;
        public int Revoked;
        public bool Unnamed;
        public Exception? Fail;
        public string? BadRequest;
        public int History;
        public string? Rows;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var uri = req.RequestUri!;
            OnRequest?.Invoke();
            ct.ThrowIfCancellationRequested();
            if (Fail is { } failure) { Fail = null; throw failure; }
            if (BadRequest is { } text)
            {
                BadRequest = null;
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(text) };
            }
            if (DenyNext) { DenyNext = false; return new HttpResponseMessage(HttpStatusCode.Unauthorized); }
            if (RejectNext) { RejectNext = false; return new HttpResponseMessage(HttpStatusCode.TooManyRequests); }
            var body = req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct);
            if (body.Contains("404404")) return new HttpResponseMessage(Missing);
            if (uri.Host == "api.trakt.tv" && req.Method == HttpMethod.Post)
            {
                Sent.Add(System.Diagnostics.Stopwatch.GetTimestamp());
                if (Slow > 0) await Task.Delay(Slow, ct);
            }
            if (uri.Host == "auth.trakt.tv") Auth.Add(body);
            if (Refused && uri.AbsolutePath == "/oauth/device/token") return new HttpResponseMessage((HttpStatusCode)418);
            if (uri.Scheme != "https") throw new Exception("non-TLS provider");
            if (uri.Host == "graphql.anilist.co" && (req.Headers.Contains("trakt-api-key") || body.Contains("secret"))) NoLeaks = false;
            if (uri.Host != "auth.trakt.tv" && req.Headers.Authorization?.Parameter != "only-this-user") throw new Exception("authorization");
            if (body.Contains("SaveMediaListEntry")) Body = body;
            if (body.Contains("\"grant_type\":\"refresh_token\"")) { Renewals++; OnRenew?.Invoke(); }
            if (uri.AbsolutePath == "/oauth/revoke") Revoked++;
            if (uri.AbsolutePath == "/oauth/device/code") Codes++;
            if (Unnamed && uri.AbsolutePath == "/users/settings") return new HttpResponseMessage(HttpStatusCode.BadGateway);
            var result = (uri.Host + uri.AbsolutePath) switch
            {
                "auth.trakt.tv/oauth/device/code" => """{"device_code":"test","user_code":"ABCD","verification_url":"https://auth.trakt.tv/activate","expires_in":600,"interval":5}""",
                "auth.trakt.tv/oauth/device/token" or "auth.trakt.tv/oauth/token" => """{"access_token":"only-this-user","refresh_token":"rotated","expires_in":3600}""",
                "api.trakt.tv/users/settings" => """{"user":{"username":"Tester","ids":{"uuid":"42"}}}""",
                "api.trakt.tv/sync/history" when req.Method == HttpMethod.Post && body.Contains("watched_at") && body.Contains("900") => Ack("""{"added":{"movies":1,"episodes":0}}"""),
                "api.trakt.tv/sync/history" when req.Method == HttpMethod.Get && uri.Query.Contains("start_at") =>
                    Rows ?? JsonSerializer.Serialize(Enumerable.Repeat(new { type = "episode" }, History)),
                "api.trakt.tv/sync/history" when req.Method == HttpMethod.Get => """[{"type":"movie","movie":{"ids":{"tmdb":900}}}]""",
                "api.trakt.tv/scrobble/pause" => Pause(body),
                "graphql.anilist.co/" when body.Contains("SaveMediaListEntry") => Ack("""{"data":{"SaveMediaListEntry":{"progress":N}}}""".Replace("N", Save(body).ToString())),
                "graphql.anilist.co/" when body.Contains("mediaListEntry") => """{"data":{"Media":{"episodes":E,"mediaListEntry":{"progress":P,"status":"S"}}}}""".Replace("E,", Episodes + ",").Replace("P,", (Listed ?? 2) + ",").Replace("\"S\"", $"\"{Status}\"").Replace("X", (++Reads).ToString()[..0]),
                "graphql.anilist.co/" when body.Contains("Page") => """{"data":{"Page":{"mediaList":[ROWS]}}}""".Replace("ROWS", Page),
                "graphql.anilist.co/" when body.Contains("Viewer") => """{"data":{"Viewer":{"id":123,"name":"Tester"}}}""",
                _ => throw new Exception("Unexpected API path " + uri.AbsolutePath)
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(result) };
        }
        private int Save(string body)
        {
            if (Listed != null) Listed = JsonSerializer.Deserialize<JsonElement>(body).GetProperty("variables").GetProperty("n").GetInt32();
            return Listed ?? Saved;
        }
        private string Pause(string body)
        {
            var progress = JsonSerializer.Deserialize<JsonElement>(body).GetProperty("progress").GetDouble();
            Progress.Add(progress);
            return Ack(JsonSerializer.Serialize(new { action = "pause", progress }));
        }
        private string Ack(string response) { Writes++; OnWrite?.Invoke(); return response; }
    }
}
