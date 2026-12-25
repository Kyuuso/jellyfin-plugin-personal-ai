using Jellyfin.Plugin.PersonalAI.Sync;

internal static class MalChecks
{
    internal static async Task Run(Action<bool, string> check)
    {
        check(ProviderFlow.Supported(4) == 5, "MAL only supports watched episodes and films");
        var owner = Guid.NewGuid();
        var options = new ProviderOptions(MalId:"client", MalRedirectUri:"http://localhost:8765/callback");
        check(options.Enabled(4) && !(options with { MalRedirectUri="http://public.test/callback" }).Enabled(4), "MAL callback restrictions");
        var auth = new MalAuth();
        var ticket = System.Text.Json.JsonSerializer.SerializeToElement(auth.Start(owner,options));
        check(System.Text.Json.JsonSerializer.Serialize(auth.Start(owner,options)) == ticket.GetRawText(), "MAL a second tab gets the same address, so the first one still works");
        var url = new Uri(ticket.GetProperty("Url").GetString()!);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(url.Query);
        var callback = options.MalRedirectUri + "?code=fixture&state=" + query["state"];
        bool Reject(Guid id, string value)
        {
            try { auth.Complete(id,options,value); return false; }
            catch (InvalidOperationException) { return true; }
        }
        check(Reject(Guid.NewGuid(),callback) && Reject(owner,callback.Replace("localhost","untrusted.test")) &&
            Reject(owner,callback+"&code=other") && Reject(owner,callback+"x"), "MAL reject wrong account, redirect, repeated parameters, state");
        var approved = auth.Complete(owner,options,callback);
        check(approved.Code == "fixture" && approved.Verifier == query["code_challenge"] && Reject(owner,callback), "MAL single use PKCE");
        var handler = new Mock();
        using var http = new HttpClient(handler);
        var api = new ProviderApi(http,options);
        var token = await api.MalToken(null,null,"refresh",default);
        check(token.Refresh=="rotated","MAL refresh");
        var media = new MediaKey("Episode",new(),new() { ["Mal"]="77" },1,3,20000000,"");
        var p = ProgressPoint.New(owner,1,media,0,true,DateTimeOffset.UtcNow,[]);
        try { await api.Send(4,token,p with { Media=media with { Series=new() { ["Mal"]="404404" } } },false,default); throw new Exception("unknown MAL title"); }
        catch (HttpRequestException ex) { check(ex.StatusCode==System.Net.HttpStatusCode.NotFound && handler.Writes==0,"MAL reports an unknown title instead of retrying forever"); }
        check(await api.Send(4,token,p,true,default)=="Missing" && handler.Writes==0,"MAL reconcile read only");
        check(await api.Send(4,token,p with { Media=media with { Episode=5 } },false,default)=="Gap","MAL no episode gaps");
        var both = p with { Media=media with { Series=new() { ["Mal"]="78" }, Last=4 } };
        check(await api.Send(4,token,both,false,default)=="Confirmed" && handler.Writes==0,"MAL receives the last episode of a file");
        var finale = p with { Media=media with { Series=new() { ["Mal"]="79" } } };
        check(await api.Send(4,token,finale,false,default)=="Confirmed","MAL completes a planned series with its last episode");
        check(await api.Send(4,token,p,false,default)=="Confirmed" && handler.Writes==1,"MAL sequential PATCH");
        await api.Read(4,token,"987","Watched",1,default);
        check(handler.List.Contains("nsfw=true"),"MAL returns the whole list");
        handler.Page = """[{"node":{"id":1},"list_status":{"num_episodes_watched":null}},{"node":{"id":2},"list_status":{"num_episodes_watched":4,"score":7}},{"node":{"id":3,"media_type":"movie"},"list_status":{"num_episodes_watched":1,"score":0}}]""";
        check((await api.Read(4,token,"987","Watched",1,default)).Select(r => (r.Ids["Mal"], r.Kind, r.Episodes)).SequenceEqual([("2","Series",4),("3","Movie",0)])
            && (await api.Read(4,token,"987","Ratings",1,default)).Single().Ids["Mal"]=="2","an empty field does not stop the rest of the MAL page");
        check(await api.Send(4,token,p,false,default)=="Confirmed" && handler.Writes==1,"MAL suppress duplicate");
        var frame = new SyncFrame([owner],[p with { Handled=4, Confirmed=4 }],[]);
        var denied = new LinkRules(Services:3).Outbound(frame,owner,services:7);
        var allowed = new LinkRules(Services:4).Outbound(frame,owner,services:4);
        check(denied.Points.Single().Handled==0 && allowed.Points.Single().Confirmed==4,
            "MAL receipts require both permissions");
        // Its token is renewed in time with nothing to send. The one that renews it lasts only a few days more.
        var root = Directory.CreateTempSubdirectory("sync-mal-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "sync.json"), System.Text.Json.JsonSerializer.Serialize(new SyncConfig(true, "A", [], options)));
            var store = new SyncStore(root.FullName);
            var vault = new ProviderVault(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            using var hub = new ProviderHub(store, new HttpClient(handler), vault);
            var now = DateTimeOffset.UtcNow;
            store.Update(owner, a =>
            {
                a.Providers.Add(new() { Provider = 4, Account = "987", Name = "Tester",
                    Encrypted = vault.Lock(owner, 4, new ProviderToken("mal-old", "refresh", now.AddDays(10), now.AddDays(-20))) });
                return true;
            });
            var account = store.Read(owner, a => a);
            await hub.Dispatch(owner, new([account.Node], [], []), account.PolicyRevision, false, (_, f) => f, default);
            check(vault.Unlock(owner, 4, store.Read(owner, a => a.Providers.Single().Encrypted)).Refresh == "rotated",
                "MAL renews its token with nothing to send");
        }
        finally { root.Delete(true); }
    }

    private sealed class Mock : HttpMessageHandler
    {
        internal int Writes;
        internal string List = "", Page = "[]";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var body = req.Content == null ? "" : await req.Content.ReadAsStringAsync(ct);
            if (req.Headers.Contains("trakt-api-key") || req.RequestUri!.Scheme!="https") throw new Exception("MAL credentials");
            object result;
            if (req.RequestUri.AbsolutePath=="/v2/anime/404404") return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            if (req.RequestUri.AbsoluteUri=="https://myanimelist.net/v1/oauth2/token" && body.Contains("refresh_token=refresh"))
                result = new { access_token="mal-fixture", refresh_token="rotated", expires_in=3600 };
            else if (req.Headers.Authorization?.Parameter!="mal-fixture") throw new Exception("MAL authorization");
            else if (req.Method==HttpMethod.Get && req.RequestUri.AbsolutePath=="/v2/anime/77")
                result = new { id=77, media_type="tv", num_episodes=12, my_list_status=new { status="watching", num_episodes_watched=2+Writes } };
            else if (req.Method==HttpMethod.Patch && req.RequestUri.AbsolutePath=="/v2/anime/77/my_list_status" && body=="num_watched_episodes=3&status=watching")
            {
                Writes++;
                result = new { num_episodes_watched=3 };
            }
            else if (req.Method==HttpMethod.Get && req.RequestUri.AbsolutePath=="/v2/anime/78")
                result = new { id=78, media_type="tv", num_episodes=12, my_list_status=new { status="watching", num_episodes_watched=2 } };
            else if (req.Method==HttpMethod.Patch && req.RequestUri.AbsolutePath=="/v2/anime/78/my_list_status" && body=="num_watched_episodes=4&status=watching")
                result = new { num_episodes_watched=4 };
            else if (req.Method==HttpMethod.Get && req.RequestUri.AbsolutePath=="/v2/anime/79")
                result = new { id=79, media_type="tv", num_episodes=3, my_list_status=new { status="plan_to_watch", num_episodes_watched=2 } };
            else if (req.Method==HttpMethod.Patch && req.RequestUri.AbsolutePath=="/v2/anime/79/my_list_status" && body=="num_watched_episodes=3&status=completed")
                result = new { num_episodes_watched=3 };
            else if (req.Method==HttpMethod.Get && req.RequestUri.AbsolutePath=="/v2/users/@me/animelist")
            {
                List = req.RequestUri.Query;
                result = new { data=System.Text.Json.JsonSerializer.Deserialize<object>(Page) };
            }
            else throw new Exception("Unexpected MAL request");
            return new(System.Net.HttpStatusCode.OK) { Content=System.Net.Http.Json.JsonContent.Create(result) };
        }
    }
}
