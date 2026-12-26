using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jellyfin.Plugin.PersonalAI;

internal static class SeerrChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("jellyfin-seerr-").FullName;
        try
        {
            var owner = Guid.NewGuid();
            var other = Guid.NewGuid();
            var keys = new AccessStore(Path.Combine(root, "keys.json"));
            var old = JsonSerializer.Deserialize<Scopes>("""{"Library":true,"WritePlayed":true}""")!;
            check(!old.CanRequest && !old.SendRequests && !old.ProposeRequests, "old keys have no request rights");
            check(!old.Availability && keys.TryIssue(other, "lookup", new(Availability: true), out _) &&
                !new Scopes(Availability: true).CanRequest && !new Scopes(Availability: true).Allows("Context"),
                "availability is an independent opt-in");
            check(keys.TryIssue(owner, "proposer", new(ProposeRequests: true), out var p), "proposal-only key");
            check(keys.TryIssue(owner, "sender", new(SendRequests: true), out var s), "send-only key");
            var propose = keys.Lookup(p!.Key)!;
            var send = keys.Lookup(s!.Key)!;
            check(!propose.Permissions.Allows("Context") && !send.Permissions.CanPropose, "no implicit history or imports");
            check(AvailabilityQuery.From(new SeerrMatch("Movie", 42, "Film", 2020, "", null, [])).Ids.Single().Value == "42",
                "an empty IMDb ID does not block a request");
            var stub = new FakeSeerr(owner);
            SeerrHub Open(string url = "https://seerr.test/sub") =>
                new(root, keys, url, "fixture", stub);
            using var hub = Open();
            using var insecure = Open("http://public.example");
            check(!insecure.Enabled, "cleartext disabled");
            check(new SeerrLimit(null, null, null, false).Allows(10), "Seerr unlimited account");
            check(!new SeerrLimit(2, null, 7, false).Valid, "missing remaining for limited account fails closed");
            check(!new SeerrLimit(5, 6, 7, false).Valid, "inconsistent quota response");
            check(!new SeerrLimit(5, 1, 7, true).Allows(1), "upstream restriction wins");
            try
            {
                JsonSerializer.Deserialize<SeerrInput>("""{"Type":"Movie","Title":"Dune","ignoreQuota":true}""");
                check(false, "quota override is not accepted");
            }
            catch (JsonException) { check(true, "quota override rejected"); }
            var film = new SeerrInput("Movie", Url: "https://www.imdb.com/title/tt1234567/?ref_=abc");
            var show = new SeerrInput("Series", Url: "https://thetvdb.com/dereferrer/series/900", Seasons: [2]);
            Task<SeerrResult> Act(Grant g, string action, SeerrInput i) => hub.Act(g, action, i, () => true, default);
            Task<SeerrResult> Review(Guid id, bool confirm = true) => hub.Review(owner, id, confirm, () => true, default);
            async Task Fails(Func<Task> op, string reason)
            {
                try { await op(); check(false, "expected " + reason); }
                catch (SeerrFault f) { check(f.Code == reason, reason + " got " + f.Code); }
            }

            var lookup = AvailabilityQuery.From(film);
            foreach (var odd in new SeerrMatch[] { new("Movie", 42, new string('x', 300), 2020, null, null, []), new("Movie", 42, "Tab\there", 2020, null, null, []),
                new("Movie", 42, "Film", 1, null, null, []), new("Movie", 42, "Film", 2020, "tt1", null, []) })
                check(AvailabilityQuery.From(odd).Ids["Tmdb"] == "42", "unusual metadata from TMDB does not block a request that has its ID");
            check(lookup.Ids.Single().Value == "tt1234567" && lookup.Matches(new() { ["Imdb"] = "tt1234567" }),
                "canonical external IDs, not user supplied URLs, travel to peers");
            check(!lookup.Matches(new() { ["Tmdb"] = "1234567" }) &&
                !(lookup with { Ids = new() { ["Tmdb"] = "42", ["Imdb"] = "tt1234567" } })
                    .Matches(new() { ["Tmdb"] = "42", ["Imdb"] = "tt9999999" }), "reject different namespaces and contradictory IDs");
            await Fails(() => Task.FromResult(AvailabilityQuery.From(new SeerrInput("Movie",Title:"Dune"))), "ProviderIdRequired");
            var otherCopy = new AvailabilityReport([new("A","NotFound",true),new("C","Available",Qualities:["4K HDR"])]);
            var unknown = new AvailabilityReport([new("C","Unknown")]);
            check(otherCopy.Status == "AvailableElsewhere" && unknown.Status == "AvailabilityUnknown" &&
                new AvailabilityReport([new("A","Available",true)]).Status == "AvailableHere", "availability states");
            var episodes = AvailableSite.Describe("C", "Series", [new("4K HDR", 2, 1, 3), new(null, 2, 3), new(null, 2, 5)]);
            check(episodes.Valid(AvailabilityQuery.From(show)) && episodes.Seasons![0].Episodes.SequenceEqual([1,2,3,5]) &&
                !episodes.Valid(AvailabilityQuery.From(show with { Seasons = [1] })), "exact episode numbers and season filters");
            var partly = AvailableSite.Describe("C", "Series", [new("1080p", 1, 1), new("1080p", 1, null), new("1080p", 1, 4, 3), new("1080p", 1, 2)]);
            check(partly is { Status: "EpisodesAvailable", Seasons.Length: 1 } && partly.Seasons[0].Episodes.SequenceEqual([1, 2])
                && AvailableSite.Describe("C", "Series", [new("1080p", 1, null)]).Status == "Unknown",
                "a file without an episode number does not hide the others");
            check(!episodes.Valid(lookup) && !(episodes with { Qualities = ["/private/movie.mkv"] }).Valid(AvailabilityQuery.From(show))
                && !(episodes with { Local = true }).Valid(AvailabilityQuery.From(show)), "peer cannot forge local status or expose paths");
            check(AvailableSite.Quality(3840, 1600, true) == "4K HDR" && AvailableSite.Quality(1920,1080,false) == "1080p"
                && AvailableSite.Quality(null,null,false) == null, "resolution and HDR require metadata");
            var answer = otherCopy;
            var guardApi = new FakeSeerr(owner);
            using (var guarded = new SeerrHub(Path.Combine(root,"guarded"), keys, "https://seerr.test/sub", "fixture", guardApi,
                availability: (id, m, ct) => Task.FromResult(answer)))
            {
                keys.TryIssue(owner, "checked", new(SendRequests:true,Availability:true), out var issued);
                var scoped = keys.Lookup(issued!.Key)!;
                var warning = await guarded.Act(scoped, "Send", film, () => true, default);
                check(warning.Status == "AvailableElsewhere" && warning.Availability == otherCopy &&
                    warning.Item?.Status == "Pending" && warning.Review == null && guardApi.Posts == 0, "direct send stops before Seerr");
                var blockedId = warning.Item!.Id;
                check((await guarded.List(owner, default)).Single().Status == "Pending", "send-only key can leave an owner-reviewable ticket");
                var prompt = await guarded.Review(owner, blockedId, true, () => true, default);
                check(prompt.Review != null && guardApi.Posts == 0, "ordinary approval must display the warning first");
                answer = unknown;
                var changed = await guarded.Review(owner, blockedId, true, () => true, default, prompt.Review);
                check(changed.Status == "AvailabilityUnknown" && changed.Review != prompt.Review && guardApi.Posts == 0,
                    "stale availability confirmation must not authorize changed results");
                guardApi.MoviesLeft = 0;
                check((await guarded.Review(owner, blockedId, true, () => true, default, changed.Review)).Status == "QuotaExceeded"
                    && guardApi.Posts == 0, "explicit exception never overrides quota");
                guardApi.MoviesLeft = 1;
                check((await guarded.Review(owner, blockedId, true, () => true, default, changed.Review)).Status == "Submitted"
                    && guardApi.Posts == 1, "only an owner reviewing the current warning can submit");
                await Fails(() => guarded.Review(owner, blockedId, true, () => true, default, changed.Review), "NotPending");
                var hidden = await guarded.Act(send, "Send", show, () => true, default);
                check(hidden.Status == "ReviewRequired" && hidden.Availability == null && hidden.Review == null &&
                    guardApi.Posts == 1, "send permission cannot disclose linked catalogs");
            }

            await Fails(() => Act(propose, "Send", film), "Forbidden");
            await Fails(() => Act(send, "Propose", film), "Forbidden");
            foreach (var bad in new[] {
                film with { Url = "https://www.imdb.com.evil.example/title/tt1234567" },
                film with { Url = "https://www.imdb.com/name/title/tt1234567" },
                film with { Url = "http://127.0.0.1/secret" }, film with { Url = "https://themoviedb.org/tv/42" },
                film with { Seasons = [1] }, film with { ProviderIds = new() { ["Imdb"] = "tt9999999" } },
                show with { Seasons = [0] }, show with { Seasons = [2,2] }, new("Movie", Year: 2000) })
                await Fails(() => Act(send, "Send", bad), "InvalidInput");
            check(stub.Calls == 0, "invalid and forbidden requests make no outbound calls");
            stub.WrongUser = true;
            await Fails(() => Act(send, "Send", film), "IdentityMismatch");
            stub.WrongUser = false;
            stub.NoLink = true;
            await Fails(() => Act(send, "Send", film), "IdentityMismatch");
            stub.NoLink = false;
            stub.Unlinked = true;
            await Fails(() => Act(propose, "Search", film), "NotLinked");
            stub.Unlinked = false;
            check((await Act(send, "Send", new("Movie", Title: "Dune"))).Status == "Ambiguous", "homonyms");
            check((await Act(send, "Search", new("Movie", Title: " dune ", Year: 2021))).Match?.Tmdb == 42, "title and year");
            stub.Pages = 2;
            check(await Act(send, "Search", new("Movie", Title: "Dune", Year: 2021)) is { Status: "Ambiguous", Match: null, Candidates.Length: 2 }, "with more pages there could be another one");
            check((await Act(send, "Search", new("Movie", ProviderIds: new() { ["Tmdb"] = "42" }))).Match?.Tmdb == 42, "an ID needs no pages");
            stub.Pages = 1;
            check((await Act(send, "Send", film with { Year = 1984 })).Status == "Mismatch", "mismatched year");
            check((await Act(send, "Send", show with { Url = null, ProviderIds = new() { ["Tmdb"] = "73", ["Tvdb"] = "5" } })).Status == "Mismatch", "contradictory providers");
            check((await Act(send, "Search", film with { ProviderIds = new() { ["Tvdb"] = "5" } })).Status == "Matched",
                "Seerr has no TVDB ID for films, so it does not contradict the others");
            var byTvdb = new SeerrInput("Movie", Url: "https://thetvdb.com/dereferrer/movie/5");
            check((await Act(send, "Send", show with { Url = "https://thetvdb.com/series/900" })).Status == "ChooseMatch"
                && new SeerrInput("Series", Url: "https://thetvdb.com/?tab=series&id=900").Parse().Ids["Tvdb"] == "900",
                "a series called by a number is a name, not an ID");
            check(new[] { "es-es", "es", "fr-ca" }.All(l => (film with { Url = $"https://www.imdb.com/{l}/title/tt1234567/?ref_=abc" }).Parse().Ids["Imdb"] == "tt1234567"),
                "IMDb links carry the language of the page");
            check((await Act(send, "Search", byTvdb with { Title = "Dune", Year = 2021 })).Match?.Tmdb == 42,
                "a film with a TVDB link is found by its title, because Seerr cannot search films by that ID");
            check((await Act(send, "Search", byTvdb)).Status == "NotFound", "a film with only a TVDB ID is not guessed");
            check((await Act(send, "Search", film with { Url = "https://www.imdb.com/title/tt7654321/", ProviderIds = new() { ["Tmdb"] = "42", ["Tvdb"] = "5" } })).Status == "Mismatch",
                "a film with a wrong IMDb ID is still rejected");
            check((await Act(send, "Send", show with { Seasons = [1] })).Status == "Unavailable", "existing season");
            check((await Act(send, "Send", show with { Seasons = [3] })).Status == "InvalidSeasons", "unknown season");
            async Task<string> Finished(int tmdb, int season) => (await Act(send, "Search",
                new("Series", ProviderIds: new() { ["Tmdb"] = tmdb.ToString() }, Seasons: [season]))).Status;
            check(await Finished(76, 2) == "Matched", "a new season of an available series can be requested");
            check(await Finished(76, 1) == "Unavailable", "a season that is available is not requested again");
            check(await Finished(77, 2) == "Unavailable", "an available series without season details stays blocked");
            check(await Finished(78, 2) == "Unavailable", "a series on the block list stays blocked");
            check((await Act(send, "Send", show with { Seasons = null })).Status == "ChooseSeasons", "no implicit all");
            check((await Act(send, "Send", show with { Url = "https://thetvdb.com/series/dune" })).Status == "ChooseMatch", "slug needs ID");
            stub.MoviesLeft = 0;
            var limited = await Act(send, "Send", film);
            check(limited.Status == "QuotaExceeded" && limited.Quota?.Movie.Remaining == 0 && limited.Required == 1, "movie quota");
            check((await Act(propose, "Propose", film)).Status == "QuotaExceeded", "out-of-quota proposal");
            check((await Act(send, "Search", film)).Status == "Matched", "quota does not block search");
            stub.MoviesLeft = 1;
            var proposal = await Act(propose, "Propose", film);
            var id = proposal.Item!.Id;
            check(proposal.Status == "Pending" && stub.Posts == 0, "proposal does not submit");
            check((await hub.List(other, default)).Length == 0, "private review");
            await Fails(() => hub.Review(other, id, true, () => true, default), "NotFound");
            check((await Act(send, "Send", new("Movie", Url: "https://www.themoviedb.org/movie/42-dune"))).Status == "Duplicate", "pending duplicate");
            stub.Account = 11;
            await Fails(() => Review(id), "IdentityMismatch");
            stub.Account = 10;
            stub.MoviesLeft = 0;
            check((await Review(id)).Status == "QuotaExceeded" && (await hub.List(owner, default)).Single().Status == "Pending",
                "recheck at confirmation and retain proposal");
            var raceApi = new FakeSeerr(owner) { SeasonsLeft = 2, DenyPost = true };
            using (var raceHub = new SeerrHub(Path.Combine(root, "quota-race"), keys, "https://seerr.test/sub", "fixture", raceApi))
            {
                var seasons = new SeerrInput("Series", ProviderIds: new() { ["Tmdb"] = "74" }, Seasons: [1, 2]);
                var pendingId = (await raceHub.Act(propose, "Propose", seasons, () => true, default)).Item!.Id;
                Task<SeerrResult> Confirm() => raceHub.Review(owner, pendingId, true, () => true, default);
                raceApi.ConsumeSlot = true;
                var denied = await Confirm();
                check(denied is { Status: "QuotaExceeded", Required: 2, Quota.Tv.Remaining: 1 } && raceApi.Posts == 1
                    && (await raceHub.List(owner, default)).Single() is { Status: "Pending" } retained && retained.Id == pendingId,
                    "a quota race at submission retains the entire proposal without retry");
                raceApi.SeasonsLeft = 2;
                raceApi.ConsumeSlot = false;
                await Fails(Confirm, "SeerrDenied");
                check((await raceHub.List(owner, default)).Single().Status == "SeerrDenied" && raceApi.Posts == 2,
                    "a genuine permission denial closes the proposal");
                var deniedId = (await raceHub.Act(propose, "Propose", film, () => true, default)).Item!.Id;
                raceApi.FailRecheck = true;
                await Fails(() => raceHub.Review(owner, deniedId, true, () => true, default), "SeerrDenied");
                check((await raceHub.List(owner, default))[0].Status == "SeerrDenied" && raceApi.Posts == 3,
                    "an unavailable quota check cannot turn a definitive refusal into uncertain delivery");
            }
            var limitApi = new FakeSeerr(owner) { LimitPost = true };
            using (var limitHub = new SeerrHub(Path.Combine(root, "limit"), keys, "https://seerr.test/sub", "fixture", limitApi))
            {
                var heldId = (await limitHub.Act(propose, "Propose", film, () => true, default)).Item!.Id;
                await Fails(() => limitHub.Review(owner, heldId, true, () => true, default), "RateLimited");
                check((await limitHub.List(owner, default)).Single().Status == "Pending" && limitApi.Posts == 1, "a rate limit keeps the proposal pending without a retry");
                limitApi.LimitPost = false;
                check((await limitHub.Review(owner, heldId, true, () => true, default)).Status == "Submitted", "it can be confirmed again later");
                limitApi.LimitPost = true;
                await Fails(() => limitHub.Act(send, "Send", new SeerrInput("Movie", ProviderIds: new() { ["Tmdb"] = "44" }), () => true, default), "RateLimited");
                check((await limitHub.List(owner, default)).Count(i => i.Status == "Pending") == 0, "a direct request that was limited does not wait for the owner");
            }
            var slowApi = new FakeSeerr(owner);
            using (var slowHub = new SeerrHub(Path.Combine(root, "closed-page"), keys, "https://seerr.test/sub", "fixture", slowApi))
            {
                using var page = new CancellationTokenSource();
                slowApi.OnPost = page.Cancel;
                var sent = await slowHub.Act(send, "Send", film, () => true, page.Token);
                check(sent is { Status: "Submitted", Item.SeerrId: 88 } && slowApi.Posts == 1, "closing the page does not cut a submission");
                slowApi.DenyPost = true;
                var waitingId = (await slowHub.Act(propose, "Propose", show, () => true, default)).Item!.Id;
                using var second = new CancellationTokenSource();
                slowApi.OnPost = second.Cancel;
                slowApi.SeasonsLeft = 1;
                slowApi.ConsumeSlot = true;
                check((await slowHub.Review(owner, waitingId, true, () => true, second.Token)).Status == "QuotaExceeded" &&
                    (await slowHub.List(owner, default)).Single(i => i.Id == waitingId).Status == "Pending",
                    "closing the page does not lose a proposal refused for its quota");
            }
            stub.MoviesLeft = 1;
            stub.Available = true;
            check((await Review(id)).Status == "Unavailable" && stub.Posts == 0, "recheck before approving");
            stub.Available = false;
            var stale = (await Act(propose, "Propose", film)).Item!;
            var file = Path.Combine(root, $"{owner:N}.json");
            void AgeFirst(int days)
            {
                var saved = JsonSerializer.Deserialize<SeerrEntry[]>(File.ReadAllBytes(file))!;
                saved[0] = saved[0] with { Item = saved[0].Item with { Created = DateTimeOffset.UtcNow.AddDays(-days) } };
                File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(saved));
            }
            AgeFirst(8);
            await Fails(() => Review(stale.Id), "NotPending");
            check((await hub.List(owner, default))[0].Status == "Expired" && stub.Posts == 0, "expired proposal");
            var next = (await Act(propose, "Propose", film)).Item!;
            check((await Review(next.Id, false)).Status == "Rejected" && stub.Posts == 0, "reject");
            var pending = (await Act(propose, "Propose", film)).Item!;
            var order = (await hub.List(owner, default)).Select(i => i.Id).ToArray();
            await hub.Hide(owner, [next.Id, stale.Id, pending.Id, Guid.NewGuid()], true, default);
            await hub.Hide(owner, [stale.Id], false, default);
            var listed = await hub.List(owner, default);
            check(listed.Where(i => i.Hidden).Select(i => i.Id).SequenceEqual([next.Id]) && listed.Select(i => i.Id).SequenceEqual(order),
                "only what was already answered is hidden, it can be shown again, and nothing is lost or moved");
            check(!JsonSerializer.Serialize(pending).Contains("Hidden"), "agents are told nothing about it");
            AgeFirst(2);
            using var reopened = Open();
            check((await reopened.Review(owner, pending.Id, true, () => true, default)).Item?.SeerrId == 88, "durable approval");
            await hub.Hide(owner, [pending.Id], true, default);
            check((await Act(send, "Send", film)).Status == "Duplicate", "delay measured from submission, also when it is hidden");
            await Fails(() => Review(pending.Id), "NotPending");
            var sends = await Task.WhenAll(Act(send, "Send", show), Act(send, "Send", show));
            check(stub.Posts == 2 && sends.Count(x => x.Status == "Submitted") == 1, "concurrent direct deduplication");
            check(stub.LastBody == """{"mediaType":"tv","mediaId":73,"seasons":[2],"is4k":false}""", "only selected seasons under X-API-User");
            keys.TryIssue(owner, "tracker", new(TrackRequests: true), out var t);
            var tracker = keys.Lookup(t!.Key)!;
            check(!tracker.Permissions.CanRequest && !tracker.Permissions.Allows("Context"), "following requests gives nothing else");
            await Fails(() => hub.Track(send, () => true, default), "Forbidden");
            await Fails(() => Act(tracker, "Search", film), "Forbidden");
            await Fails(() => hub.Track(tracker, () => false, default), "Revoked");
            async Task<string> Tracked(int? status, int newest = 88)
            {
                stub.Requests = status is { } value ? [(newest, value)] : [];
                return (await hub.Track(tracker, () => true, default)).Single(i => i.Id == pending.Id).Status;
            }
            foreach (var (value, name) in new[] { (1, "AwaitingApproval"), (2, "Approved"), (3, "Declined"), (4, "Failed"), (5, "Completed"), (9, "Submitted") })
                check(await Tracked(value) == name, "status of a request in Seerr: " + name);
            check(await Tracked(null) == "Deleted" && await Tracked(2, 90) == "Deleted", "a request that Seerr no longer has");
            stub.Requests = [.. Enumerable.Range(101, 100).Select(n => (n, 2))];
            var tracked = await hub.Track(tracker, () => true, default);
            check(tracked.Single(i => i.Id == pending.Id).Status == "Submitted", "one older than the page is not taken as deleted");
            check(tracked.Single(i => i.Id == next.Id).Status == "Rejected" && !JsonSerializer.Serialize(tracked).Contains("Hidden"),
                "what never reached Seerr keeps its status, and agents are not told what is hidden");
            stub.Requester = 11;
            await Fails(() => Tracked(2), "SeerrError");
            stub.Requester = null;
            check((await hub.List(owner, default)).Single(i => i.Id == pending.Id).Status == "Submitted", "following a request does not change it");
            var another = new SeerrInput("Movie", ProviderIds: new() { ["Tmdb"] = "55" });
            stub.Timeout = true;
            check((await Act(send, "Send", another)).Status == "Uncertain", "unknown delivery");
            check((await reopened.Act(send, "Send", another, () => true, default)).Status == "Duplicate" && stub.Posts == 3, "no blind retry");
            stub.Timeout = false;
            var revoked = (await Act(propose, "Propose", another with { ProviderIds = new() { ["Tmdb"] = "56" } })).Item!;
            keys.Revoke(owner, p.Id);
            await Fails(() => Review(revoked.Id), "Revoked");
            check(stub.Posts == 3 && !Directory.GetFiles(root).Any(f => File.ReadAllText(f).Contains("fixture")), "no secrets on disk");
            var racing = new SeerrInput("Series", ProviderIds: new() { ["Tmdb"] = "74" }, Seasons: [1,2]);
            stub.SeasonsLeft = 1;
            var tooMany = await Act(send, "Send", racing);
            check(tooMany.Status == "QuotaExceeded" && tooMany.Required == 2 && tooMany.Quota?.Tv.Remaining == 1
                && stub.Posts == 3, "one slot per season, never truncate");
            stub.SeasonsLeft = 2;
            check((await Act(send, "Send", racing)).Status == "Uncertain", "Seerr accepted only some seasons");
            check((await Act(send, "Send", racing)).Status == "Duplicate" && stub.Posts == 4, "partial submission not repeated");
            var failed = racing with { ProviderIds = new() { ["Tmdb"] = "75" } };
            check((await Act(send, "Send", failed)).Status == "Unavailable" && stub.Posts == 4, "Seerr counts failed requests as active");
            foreach (var bad in new[] { "[null]", "[{}]", "null", "[{" })
            {
                File.WriteAllText(file, bad);
                check((await hub.List(owner, default)).Length == 0 && File.ReadAllText(file + ".damaged") == bad && !File.Exists(file),
                    $"a damaged list is set aside and does not block new requests: {bad}");
            }
            check((await Act(send, "Send", failed)).Status == "Unavailable", "requests are answered after a damaged list");
            await hub.Erase(owner);
            check(!Directory.GetFiles(root).Any(f => f.Contains(owner.ToString("N"))), "nothing of a deleted user stays, not even the damaged list");
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class FakeSeerr(Guid owner) : HttpMessageHandler
    {
        public int Calls, Posts, Account = 10;
        public int? MoviesLeft, SeasonsLeft;
        public bool WrongUser, Unlinked, Available, Timeout, NoLink;
        public bool LimitPost, DenyPost, ConsumeSlot, FailRecheck, QuotaUnavailable;
        public string? LastBody;
        public Action? OnPost;
        public int Pages = 1;
        public int? Requester;
        public (int Id, int Status)[] Requests = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Calls++;
            if (req.Method == HttpMethod.Post) OnPost?.Invoke();
            token.ThrowIfCancellationRequested();
            if (req.RequestUri!.Host != "seerr.test" || req.Headers.GetValues("X-Api-Key").Single() != "fixture")
                throw new Exception("unexpected destination");
            var path = req.RequestUri.PathAndQuery;
            HttpResponseMessage Reply(object data, int code = 200) => new((HttpStatusCode)code) { Content = JsonContent.Create(data) };
            if (path == $"/sub/api/v1/user/jellyfin/{owner:N}") return Reply(new { id = Account, jellyfinUserId = owner }, Unlinked ? 404 : 200);
            if (req.Headers.GetValues("X-Api-User").Single() != Account.ToString()) throw new Exception("missing user");
            if (path == "/sub/api/v1/auth/me") return Reply(new { id = WrongUser ? 1 : Account, jellyfinUserId = NoLink ? (Guid?)null : owner });
            if (path == $"/sub/api/v1/user/{Account}/quota" && QuotaUnavailable) return Reply(new { }, 503);
            if (path == $"/sub/api/v1/user/{Account}/quota") return Reply(new {
                movie = new { days = 7, limit = MoviesLeft.HasValue ? 2 : 0, remaining = MoviesLeft, restricted = MoviesLeft == 0 },
                tv = new { days = 30, limit = SeasonsLeft.HasValue ? 4 : 0, remaining = SeasonsLeft, restricted = SeasonsLeft == 0 } });
            if (path == $"/sub/api/v1/user/{Account}/requests?take=100") return Reply(new { results = Requests.Select(r => new {
                id = r.Id, status = r.Status, requestedBy = new { id = Requester ?? Account } }) });
            if (path.StartsWith("/sub/api/v1/search?"))
            {
                var query = Uri.UnescapeDataString(path);
                object dune = new { id = 42, mediaType = "movie", title = "Dune", releaseDate = "2021-09-10" };
                object tv = new { id = 73, mediaType = "tv", name = "Dune", firstAirDate = "2000-01-01" };
                object[] results = query.Contains("imdb:tt1234567") ? [dune] : query.Contains("tvdb:900") ? [tv] : query.Contains("tvdb:") ? [] :
                    [tv, dune, new { id = 43, mediaType = "movie", title = "Dune", releaseDate = "1984-12-01" },
                        new { id = 44, mediaType = "movie", title = "", releaseDate = "" }];
                return Reply(new { totalPages = Pages, results });
            }
            if (path.StartsWith("/sub/api/v1/movie/")) return Reply(new { id = int.Parse(path.Split('/').Last()), title = "Dune",
                releaseDate = "2021-09-10", imdbId = "tt1234567", mediaInfo = new { status = Available ? 5 : 1 } });
            if (path is "/sub/api/v1/tv/74" or "/sub/api/v1/tv/75") return Reply(new { id = int.Parse(path.Split('/').Last()),
                name = "Other", seasons = new[] { new { seasonNumber = 1 }, new { seasonNumber = 2 } },
                mediaInfo = path.EndsWith("74") ? null : new { status = 1, requests = new[] { new { status = 4,
                    seasons = new[] { new { seasonNumber = 1 } } } } } });
            if (path is "/sub/api/v1/tv/76" or "/sub/api/v1/tv/77" or "/sub/api/v1/tv/78") return Reply(new { id = int.Parse(path.Split('/').Last()),
                name = "Finished", seasons = new[] { new { seasonNumber = 1 }, new { seasonNumber = 2 } },
                mediaInfo = new { status = path.EndsWith("78") ? 6 : 5, seasons = path.EndsWith("77") ? null :
                    new[] { new { seasonNumber = 1, status = 5 }, new { seasonNumber = 2, status = 1 } } } });
            if (path == "/sub/api/v1/tv/73") return Reply(new { id = 73, name = "Dune", firstAirDate = "2000-01-01",
                externalIds = new { tvdbId = 900 }, seasons = new[] { new { seasonNumber = 1 }, new { seasonNumber = 2 } },
                mediaInfo = new { status = 4, seasons = new[] { new { seasonNumber = 1, status = 5 } } } });
            if (path == "/sub/api/v1/request" && req.Method == HttpMethod.Post)
            {
                Posts++;
                LastBody = await req.Content!.ReadAsStringAsync(token);
                if (Timeout) throw new TaskCanceledException();
                if (ConsumeSlot) SeasonsLeft--;
                if (FailRecheck) QuotaUnavailable = true;
                if (DenyPost) return Reply(new { }, 403);
                if (LimitPost) return Reply(new { }, 429);
                return Reply(new { id = 88, status = 1, requestedBy = new { id = Account },
                    seasons = LastBody.Contains("\"tv\"") ? new[] { new { seasonNumber = 2 } } : null }, 201);
            }
            throw new Exception("Unexpected API call " + path);
        }
    }
}
