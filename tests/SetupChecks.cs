using System.Text.Json;
using Jellyfin.Plugin.PersonalAI.Sync;

// What the page of the dashboard does with sync.json.
static class SetupChecks
{
    internal static void Run(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("sync-setup-");
        try
        {
            string Folder(string name) => Directory.CreateDirectory(Path.Combine(root.FullName, name)).FullName;
            void Fails(string code, Action action, string why)
            {
                try { action(); }
                catch (SetupException ex) { check(ex.Message == code, $"{why}: {ex.Message}"); return; }
                check(false, why);
            }

            check(SyncSetup.Address(" jelly.example.test/web/#/home?x=1 ") == "https://jelly.example.test"
                && SyncSetup.Address("https://example.test:8920/jellyfin/web/index.html") == "https://example.test:8920/jellyfin"
                && SyncSetup.Address("https://example.test/jellyfin/") == "https://example.test/jellyfin", "an address copied from the browser");
            Fails("Http", () => SyncSetup.Address("http://example.test"), "plain http");
            foreach (var bad in new[] { null, "", "https://", "ftp://example.test", "https://user:pass@example.test", "a b" })
                Fails("Address", () => SyncSetup.Address(bad), "not an address: " + bad);
            check(SyncSetup.Suggest("Peña, Ñoño y Cía") == "Pena Nono y Cia" && SyncSetup.Suggest("日本") == "Jellyfin"
                && SyncSetup.Suggest("Casa", "casa", "Casa 2") == "Casa 3", "a name that can be used");

            // Two servers that nobody has configured, both with the name of the default installation.
            // The folder of the first one does not exist yet.
            var (a, b) = (new SyncStore(Path.Combine(root.FullName, "a")), new SyncStore(Folder("b")));
            var (here, there) = (new SyncSetup(a), new SyncSetup(b));
            // Where each address leads, and what somebody on the way does.
            var routes = new Dictionary<string, SyncSetup> { ["https://a.test"] = here, ["https://b.test"] = there };
            Func<PairRequest, PairRequest>? tamper = null;
            var asked = 0;
            string Accept(SyncSetup to, string server, string? code, bool http = false) => to.Accept(server, code, http, (url, answer) =>
            {
                asked++;
                return Task.FromResult<string?>(routes[url].Join(tamper?.Invoke(answer) ?? answer));
            }).GetAwaiter().GetResult();
            var waiting = b.Enabled(default);
            check(!a.Config.Enabled && !waiting.IsCompleted, "off until something is configured");
            var code = here.Add("Jellyfin", "Jellyfin 2", "https://b.test/web/", "https://a.test");
            check(a.Config is { Enabled: true, Name: "Jellyfin" } && a.Peer("Jellyfin 2") is { Url: "https://b.test" }, "used at once");
            check(SyncConfig.Load(Path.Combine(root.FullName, "a")) is { Enabled: true, Peers.Length: 1 }, "and after a restart");
            Fails("CodeOwn", () => Accept(here, "Jellyfin", code), "the code pasted in its own server");
            check(asked == 0 && !File.Exists(SyncConfig.File(Path.Combine(root.FullName, "b"))), "and nothing has moved yet");
            // The code carries no key, and somebody on the way cannot put its own.
            var before = a.Peer("Jellyfin 2")!;
            var inside = System.Text.Encoding.UTF8.GetString(Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(code[7..]));
            check(!inside.Contains(before.Secret) && !inside.Contains(before.Join!.Pair) && !inside.Contains(before.Join.Pair[86..]) && !inside.Contains("Secret"), "no key in the code");
            foreach (var (why, change) in new (string, Func<PairRequest, PairRequest>)[]
            {
                ("another half", x => x with { Half = PairKeys.Create().Half }), ("another name", x => x with { Name = "None" }),
                ("no proof", x => x with { Proof = null }), ("half a point", x => x with { Half = x.Half![..40] })
            })
            {
                tamper = change;
                Fails("Spent", () => Accept(there, "Jellyfin", code), why);
            }
            tamper = null;
            Fails("Spent", () => there.Accept("Jellyfin", code, false, (_, _) => Task.FromResult<string?>("forged")).GetAwaiter().GetResult(), "a server that does not prove the key");
            var off = PairKeys.Prove(before.Join.Token, "join", "Jellyfin 2", new string('A', 86));
            Fails("Spent", () => here.Join(new("Jellyfin 2", new string('A', 86), off)), "a half that is not a point of the curve");
            check(!b.Config.Enabled && a.Peer("Jellyfin 2") == before, "nothing changes on either side");
            check(Accept(there, "Jellyfin", code[..20] + "\n " + code[20..]) == "Jellyfin", "a code split by a chat");
            check(b.Config.Name == "Jellyfin 2" && waiting.IsCompleted, "the second server takes the name that it was given");
            Fails("Spent", () => Accept(there, "Jellyfin", code), "the same code twice");
            check(a.Peer("Jellyfin 2") is { Join: null } used && used.Secret != before.Secret && used.Secret == b.Peer("Jellyfin")!.Secret && !inside.Contains(used.Secret), "both have worked out the same key, which was not in the code");
            Fails("CodeOld", () => Accept(there, "Jellyfin", "PSYNC1-e30"), "one of an earlier version, with the key in it");
            foreach (var bad in new[] { null, "", "hello", "PSYNC2-", "PSYNC2-e30", code[..^9] })
                Fails("Code", () => Accept(there, "Jellyfin", bad), "not a code: " + bad);

            static bool Talks(SyncStore from, SyncStore to)
            {
                // As the two servers find each other: by the name that comes in the header, and with a key that depends on both.
                var peer = from.Config.Peers!.FirstOrDefault(p => to.Config.Peers!.Any(q => q.Name == p.Local(from.Config) && q.Local(to.Config) == p.Name));
                if (peer == null) return false;
                var known = to.Peer(peer.Local(from.Config))!;
                var (sender, receiver) = (new PeerChannel(peer.Local(from.Config), peer), new PeerChannel(known.Local(to.Config), known));
                var session = receiver.Session;
                return receiver.Accept("Linked", session, sender.Request("Linked", session, new(Guid.NewGuid(), SyncStore.Secret(), Guid.NewGuid()))) != null;
            }
            check(Talks(a, b) && Talks(b, a), "the two servers understand each other");

            // Its administrator changes the name of a server that is already connected.
            there.Rename("Jellyfin", "Salon");
            check(b.Config.Name == "Salon" && Talks(a, b) && Talks(b, a), "a new name does not break what is connected");
            there.Rename("Jellyfin", "Jellyfin 2");
            check(b.Peer("Jellyfin")!.As == null && Talks(b, a), "nor going back to the first one");
            there.Rename("Jellyfin", "Salon");
            Fails("NameTaken", () => there.Rename("", "jellyfin"), "the name of another server");
            Fails("Name", () => there.Rename("", "Salón"), "a name that cannot travel");

            var again = here.Renew("Jellyfin", "Jellyfin 2", "https://a.test");
            check(!Talks(a, b), "a new code replaces the old one");
            var newest = here.Renew("Jellyfin", "Jellyfin 2", "https://a.test");
            Fails("Spent", () => Accept(there, "", again), "one that another replaces");
            Accept(there, "", newest);
            check(Talks(a, b) && Talks(b, a) && b.Config.Peers!.Length == 1 && b.Config.Name == "Salon", "and the other server only updates it");

            // A third one that calls itself as the first.
            var c = new SyncStore(Folder("c"));
            var third = new SyncSetup(c);
            Accept(third, "Jellyfin", new SyncSetup(b).Add("", "Jellyfin 3", "https://c.test", "https://b.test"));
            check(c.Config.Name == "Jellyfin" && c.Peer("Salon")!.As == "Jellyfin 3" && Talks(b, c) && Talks(c, b) && Talks(a, b), "three in a row");
            Accept(third, "", here.Add("", "Tercero", "https://c.test", "https://a.test"));
            check(c.Config.Name == "Tercero" && Talks(a, c) && Talks(c, a) && Talks(b, c) && Talks(c, b), "the clash of names is solved without touching the rest");

            Fails("NameTaken", () => here.Add("", "tercero", "https://d.test", "https://a.test"), "a name twice");
            Fails("AddressTaken", () => here.Add("", "D", "https://C.test/", "https://a.test"), "an address twice");
            Fails("Self", () => here.Add("", "D", "https://a.test", "https://a.test/web"), "itself");
            Fails("Http", () => here.Add("", "D", "https://d.test", "http://192.168.1.2:8096"), "an address of the local network");
            Fails("AddressTaken", () => here.Move("", "Tercero", "https://b.test"), "moved to the address of another one");
            here.Move("", "Tercero", "https://new.test/web");
            check(a.Peer("Tercero")!.Url == "https://new.test" && Talks(a, c), "a new address keeps the key");
            here.AddPlain("", "Plain", "https://plain.test");
            Fails("AddressTaken", () => here.Move("", "Tercero", "https://plain.test"), "moved to one without the plugin");

            here.Service("", "Trakt", " client ", "secret");
            here.Service("", "Trakt", "client", null);
            check(a.Config.Providers is { TraktId: "client", TraktSecret: "secret" }, "a secret that is not written again stays");
            here.Service("", "Trakt", "other", "");
            check(a.Config.Providers is { TraktId: "other", TraktSecret: null }, "but not with another application");
            here.Service("", "MyAnimeList", "mal", null);
            check(a.Config.Providers!.Enabled(4) && a.Config.Providers.MalRedirectUri == SyncSetup.MalCallback, "the callback is filled in");
            foreach (var bad in new[] { "abc", "0", "-1", "1 2" }) Fails("Service", () => here.Service("", "AniList", bad, null), "AniList: " + bad);
            here.Service("", "MyAnimeList", null, null);
            here.Service("", "Trakt", "", null);
            check(a.Config.Providers == null && a.Config.Peers!.Length == 2, "removing the services leaves the servers");

            here.Match("", "Tercero", true);
            check(a.Peer("Tercero")!.Match && !a.Peer("Jellyfin 2")!.Match && SyncConfig.Load(Path.Combine(root.FullName, "a")).Peers!.Single(p => p.Match).Name == "Tercero" && Talks(a, c), "the accounts of one server are linked by themselves");
            here.Move("", "Tercero", "https://newer.test");
            here.Match("", "Tercero", false);
            check(a.Config.Peers!.All(p => !p.Match) && a.Peer("Tercero")!.Url == "https://newer.test", "and no longer");
            Fails("Gone", () => here.Match("", "None", true), "a server that is not there");

            // A server without HTTPS, only when the administrator accepts it on each side.
            var (e, f) = (new SyncStore(Folder("e")), new SyncStore(Folder("f")));
            var (safe, bare) = (new SyncSetup(e), new SyncSetup(f));
            (routes["https://e.test"], routes["http://f.test:5946"]) = (safe, bare);
            Fails("Http", () => safe.Add("E", "F", "http://f.test:5946", "https://e.test"), "not by default");
            Fails("Address", () => safe.Add("E", "F", "ftp://f.test", "https://e.test", true), "nor anything else");
            var inviting = safe.Add("E", "F", "http://f.test:5946/web/#/home", "https://e.test", true);
            check(e.Peer("F") is { Url: "http://f.test:5946", AllowHttp: true } && SyncConfig.Load(Path.Combine(root.FullName, "e")).Peers!.Single().AllowHttp, "accepted");
            Accept(bare, "F", inviting);
            check(f.Peer("E") is { AllowHttp: false } && Talks(e, f) && Talks(f, e), "the one without HTTPS needs no permission to call the other");
            var back = bare.Renew("", "E", "http://f.test:5946", true);
            Fails("CodeHttp", () => Accept(safe, "", back), "a code says where it leads");
            check(!Talks(e, f), "and nothing changes until it is accepted");
            Accept(safe, "", back, true);
            check(Talks(e, f) && e.Config.Peers!.Length == 1 && e.Peer("F")!.AllowHttp, "then it does");
            Fails("Http", () => safe.AddPlain("", "G", "http://g.test"), "never without the plugin, since a session would travel in the clear");
            safe.Move("", "F", "https://f.test");
            check(e.Peer("F") is { Url: "https://f.test", AllowHttp: false } && Talks(e, f), "with HTTPS the permission goes away");
            Fails("Http", () => safe.Move("", "F", "http://f.test"), "and it is asked for again");
            check(!new SyncPeer("F", "http://f.test", SyncStore.Secret()).Valid(), "by hand it needs the permission too");

            // A code that waited too long, also after a restart.
            var tardy = safe.Add("", "Tardy", "https://t.test", "https://e.test");
            var pending = SyncConfig.File(Path.Combine(root.FullName, "e"));
            var expires = e.Peer("Tardy")!.Join!.Expires;
            check(expires > DateTimeOffset.UtcNow.AddHours(23) && new SyncStore(Path.Combine(root.FullName, "e")).Peer("Tardy")!.Join == e.Peer("Tardy")!.Join, "a day, and it survives a restart");
            var file0 = JsonSerializer.Deserialize<SyncConfig>(File.ReadAllBytes(pending))!;
            File.WriteAllText(pending, JsonSerializer.Serialize(file0 with { Peers = [.. file0.Peers!.Select(p => p.Join == null ? p : p with { Join = p.Join with { Expires = DateTimeOffset.UtcNow.AddMinutes(-1) } })] }));
            routes["https://e.test"] = new SyncSetup(new SyncStore(Path.Combine(root.FullName, "e")));
            Fails("Spent", () => Accept(new SyncSetup(new SyncStore(Folder("t"))), "T", tardy), "one that has expired");
            // What is wrong here is found before the code is spent.
            var full = here.Add("", "Fourth", "https://z.test", "https://a.test");
            var busy = new SyncSetup(new SyncStore(Folder("z")));
            busy.AddPlain("Z", "Plain", "https://a.test");
            Fails("AddressTaken", () => Accept(busy, "Z", full), "an address that is already there");
            check(a.Peer("Fourth")!.Join != null, "the code is still good");
            busy.Remove("Z", "Plain");
            Accept(busy, "Z", full);
            check(a.Peer("Fourth")!.Join == null, "and it can be used after correcting that");

            // What was already in the file, written by hand, does not change.
            var folder = Folder("hand");
            var file = SyncConfig.File(folder);
            var key = Convert.ToBase64String(new byte[32]);
            File.WriteAllText(file, $$$"""{"Enabled":true,"Name":"H","Peers":[{"Name":"P","Url":"https://p.test/jf/","Secret":"{{{key}}}"}],"Providers":{"MalId":"m","MalRedirectUri":"https://h.test/back"}}""");
            var hand = new SyncStore(folder);
            var edit = new SyncSetup(hand);
            edit.AddPlain("", "Q", "https://q.test");
            check(SyncConfig.Load(folder) is { Enabled: true, Name: "H", Jellyfin.Length: 1, Providers: { MalId: "m", MalRedirectUri: "https://h.test/back" } } kept
                && kept.Peers![0] == new SyncPeer("P", "https://p.test/jf/", key), "the rest of the file is kept");
            edit.Turn(false);
            check(!hand.Config.Enabled && !hand.Enabled(default).IsCompleted && SyncConfig.Read(folder)!.Peers!.Length == 1, "off, with everything in place");
            edit.Remove("", "Q");
            check(!hand.Config.Enabled, "a change does not turn it on again");
            edit.Turn(true);
            check(hand.Config is { Enabled: true, Peers.Length: 1 } && hand.Enabled(default).IsCompleted, "on again");
            edit.Service("", "MyAnimeList", null, null);
            edit.Remove("", "P");
            check(!hand.Config.Enabled && SyncConfig.Load(folder) is { Broken: false, Enabled: false }, "without anything left it is off, not broken");
            Fails("Empty", () => edit.Turn(true), "nothing to turn on");
            edit.AddPlain("", "Q", "https://q.test");
            check(hand.Config.Enabled, "and the next server turns it on");
            Fails("Gone", () => edit.Remove("", "P"), "removed twice");

            File.WriteAllText(file, "{");
            Fails("Broken", () => edit.AddPlain("", "R", "https://r.test"), "a file that cannot be read");
            check(File.ReadAllText(file) == "{", "is never overwritten");
            File.WriteAllText(file, """{"Enabled":false,"Name":"H","Peers":[{"Name":"P","Url":"https://p.test","Secret":"short"}]}""");
            Fails("Invalid", () => edit.Turn(true), "a key that is too short");
            check(File.ReadAllText(file).Contains("short"), "is not saved over either");

            // The accounts are read when it is turned on, before anything can write over them.
            var owner = Guid.NewGuid();
            var late = Folder("late");
            Directory.CreateDirectory(Path.Combine(late, "sync"));
            var saved = new SyncAccount { Revision = 7 };
            saved.Links.Add(new(Guid.NewGuid(), "P", SyncStore.Secret(), Guid.NewGuid(), DateTimeOffset.UtcNow, [], null, null, null));
            File.WriteAllText(Path.Combine(late, "sync", owner.ToString("N") + ".json"), JsonSerializer.Serialize(saved));
            File.WriteAllText(SyncConfig.File(late), $$$"""{"Enabled":false,"Name":"H","Peers":[{"Name":"P","Url":"https://p.test","Secret":"{{{key}}}"}]}""");
            var asleep = new SyncStore(late);
            check(asleep.Using("P") == 0 && asleep.Active().Length == 0, "nothing is read while it is off");
            new SyncSetup(asleep).Turn(true);
            check(asleep.Using("P") == 1 && asleep.Read(owner, x => x.Revision) == 7, "the accounts are there when it is turned on");
            File.WriteAllText(SyncConfig.File(late), "{");
            var blind = new SyncStore(late);
            check(blind.Unavailable(owner), "blocked while the file is broken");
            File.WriteAllText(SyncConfig.File(late), $$$"""{"Enabled":true,"Name":"H","Peers":[{"Name":"P","Url":"https://p.test","Secret":"{{{key}}}"}]}""");
            new SyncSetup(blind).Turn(true);
            check(!blind.Unavailable(owner) && blind.Using("P") == 1, "and back once it is corrected, without a restart");
        }
        finally { root.Delete(true); }
    }
}
