"""Runs only against the disposable three-server Personal AI lab on loopback."""
import json
import runpy
import shutil
import sys
import time
import urllib.error
import urllib.request
from contextlib import contextmanager
from pathlib import Path

fixture = runpy.run_path("tests/isolated_server.py")
api = fixture["api"]
password = Path(".work/cluster/fake-password").read_text()
tokens = {}
movies = {}


def use(site):
    api.__globals__["BASE"] = "http://127.0.0.1:" + str(19547 + "abcd".index(site[0]))


def call(site, path, method="GET", body=None, expect=(200, 204)):
    use(site)
    return api(path, method, body, token=tokens[site], expect=expect)


def login():
    for site in ("a", "b", "c", "b2"):
        use(site)
        assert api("/System/Info/Public")["ServerName"] == "LocalSync-" + site[0]
        name = ("Other" if site == "b2" else "Test") + site[0]
        auth = fixture["client"].replace("demo", "sync-" + name)
        tokens[site] = api("/Users/AuthenticateByName", "POST", {"Username": name, "Pw": password}, auth=auth)["AccessToken"]
        movies[site] = [m for m in call(site, "/Items?recursive=true&includeItemTypes=Movie&fields=ProviderIds")["Items"]
                        if m.get("ProviderIds",{}).get("Tmdb") == "67890"]
        if site in ("a", "c"):
            assert movies[site][0]["ProviderIds"]["Tmdb"] == "67890"
        state = status(site)
        assert state["Enabled"] or (site == "a" and sys.argv[1:] == ["damaged"] and state["RecoveryRequired"])


def status(site):
    return call(site, "/AI/Sync")


@contextmanager
def agent(site, **permissions):
    issued = call(site,"/AI/Keys","POST",{"Name":"Lookup lab","Permissions":permissions})
    def lookup(path, data, expect=(200,)):
        use(site)
        return api("/AI/"+path,"POST",data,key=issued["Key"],expect=expect)
    try:
        yield lookup
    finally:
        call(site, "/AI/Keys/"+issued["Id"], "DELETE", expect=(204,404))


def sites(result):
    return {entry["Server"]:entry for entry in result["Servers"]}


def availability_lab():
    pending = Path("/tmp/availability-posts")
    def posts():
        return pending.read_text().splitlines() if pending.exists() else []
    def rules(site, peer, enabled=True, **extra):
        link = next(l for l in status(site)["Links"] if l["Peer"] == peer.upper())
        sync(site,"Rules",Id=link["Id"],Rules=dict(Availability=enabled, **extra))
    movie = dict(Type="Movie", ProviderIds={"Tmdb":"86753"})
    before = posts()
    with agent("a",Library=True) as limited:
        limited("Availability", movie, (403,))
    with agent("a",Availability=True,SendRequests=True,ProposeRequests=True) as lookup:
        lookup("Availability",dict(movie,userId="ignored"),(400,))
        lookup("Availability",dict(Type="Movie",Title="Remote Only"),(400,))
        lookup("Availability?UserId=1",movie,(400,))
        lookup("Requests/Send",dict(movie,Force=True),(400,))
        assert set(sites(lookup("Availability",movie))) == {"A"}
        versions = sites(lookup("Availability",dict(Type="Movie",ProviderIds={"Tmdb":"87001"})))["A"]
        assert versions["Status"] == "Available" and versions["Qualities"] == ["720p","SD"], versions
        print("PASS - every version of a film counts for its quality", flush=True)
        use("a")
        admin = api("/Users/AuthenticateByName", "POST", dict(Username="LabAdmin", Pw=password), auth=fixture["client"])["AccessToken"]
        address = "/Items/" + film("a")["Id"]
        saved = api(address, token=admin)
        api(address, "POST", dict(saved, ProviderIds=dict(saved["ProviderIds"], Imdb="tt0087001")), admin)
        try:
            for imdb, expected in (("tt0087001","Available"), ("tt0087002","Unknown")):
                found = sites(lookup("Availability",dict(Type="Movie",ProviderIds={"Tmdb":"87001","Imdb":imdb})))["A"]
                assert found["Status"] == expected, (imdb, found)
        finally:
            use("a")
            api(address, "POST", saved, admin)
        assert film("a")["ProviderIds"] == saved["ProviderIds"]
        time.sleep(2)  # give back the two checks to the account's allowance
        print("PASS - a copy with one outdated ID is not reported as missing", flush=True)
        rules("a","b",Send=1,Receive=4)
        for _ in range(2): rules("a","b",Send=0,Receive=0)
        saved = next(l for l in status("a")["Links"] if l["Peer"] == "B")["Rules"]
        assert (saved["Send"],saved["Receive"],saved["LastSend"],saved["LastReceive"]) == (0,0,1,4), saved
        rules("a","b")
        assert set(sites(lookup("Availability",movie))) == {"A"}
        for src, dst in (("b","a"),("b","c"),("c","b")): rules(src,dst)
        result = lookup("Availability",dict(Type="Movie",Url="https://www.themoviedb.org/movie/86753"))
        rows = sites(result)
        assert result["Status"] == "AvailableElsewhere" and set(rows) == {"A","B","C"}, result
        assert rows["C"]["Status"] == "Available" and rows["C"]["Qualities"] == ["SD"], result
        assert rows["B"]["Status"] == rows["A"]["Status"] == "NotFound" and rows["A"]["Local"]
        assert not any(term in str(result) for term in ("/media/", "UserId", "Token", "Playback", "Agent", "86753"))
        use("a")
        admin = api("/Users/AuthenticateByName", "POST", dict(Username="LabAdmin", Pw=password), auth=fixture["client"])["AccessToken"]
        account = next(u for u in api("/Users", token=admin) if u["Name"] == "Testa")
        for remote in (False, True):
            use("a")
            api("/Users/" + account["Id"] + "/Policy", "POST", dict(account["Policy"], EnableRemoteAccess=remote), token=admin)
            try:
                result = lookup("Availability", movie)
            finally:
                use("a")
                api("/Users/" + account["Id"] + "/Policy", "POST", account["Policy"], token=admin)
            rows = sites(result)
            assert rows["B"]["Status"] == ("NotFound" if remote else "Unknown") and rows["A"]["Status"] == "NotFound", result
            assert result["Status"] == ("AvailableElsewhere" if remote else "AvailabilityUnknown"), result
        time.sleep(2)
        result = lookup("Availability", dict(Type="Movie", ProviderIds={"Tmdb":"86755"}))
        assert sites(result)["C"]["Status"] == "Unknown" and result["Status"] == "AvailabilityUnknown", result
        print("PASS - a film without a known duration is not reported as missing", flush=True)
        print("PASS - an account limited to the local network can still ask, without its linked servers", flush=True)
        with agent("b2",Availability=True) as other:
            assert set(sites(other("Availability",movie))) == {"B"}
        rules("b","a",Relay=False)
        assert set(sites(lookup("Availability",movie))) == {"A","B"}
        rules("b","a")
        rules("c","b",Forward=False)
        assert "C" not in sites(lookup("Availability",movie))
        folder = next(f["Id"] for f in status("c")["Folders"] if f["Name"]=="Local")
        rules("c","b",Exclude=[folder])
        assert lookup("Availability",movie)["Status"] == "NotFound"
        rules("c","b")
        assert lookup("Requests/Search",movie)["Availability"]["Status"] == "AvailableElsewhere"
        local = lookup("Requests/Send",dict(Type="Movie",ProviderIds={"Tmdb":"67890"}))
        assert local["Status"] == "AvailableHere" and posts() == before
        call("a","/AI/Requests/"+local["Item"]["Id"]+"/Reject","POST",{})
        for hidden in (True, False):
            call("a","/AI/Requests/Hide","POST",dict(Ids=[local["Item"]["Id"]],Hidden=hidden))
            item = next(i for i in call("a","/AI/Requests")["Items"] if i["Id"] == local["Item"]["Id"])
            assert item.get("Hidden", False) == hidden, item
        rules("c","b",False)
        proposal = lookup("Requests/Propose",movie)
        assert proposal["Status"] == "Pending"
        rules("c","b")
        proposed = "/AI/Requests/"+proposal["Item"]["Id"]
        assert call("a",proposed+"/Confirm","POST",{})["Status"] == "AvailableElsewhere" and posts() == before
        call("a",proposed+"/Reject","POST",{})
        time.sleep(2)
        blocked = lookup("Requests/Send",movie)
        assert blocked["Status"] == "AvailableElsewhere" and blocked["Item"]["Status"] == "Pending" and not blocked.get("Review")
        path = "Requests/"+blocked["Item"]["Id"]
        review = call("a","/AI/"+path+"/Confirm","POST",{})
        assert review["Status"] == "AvailableElsewhere" and posts() == before
        override = dict(Review=review["Review"])
        lookup(path+"/ConfirmAnyway",override,(401,403))
        call("b","/AI/"+path+"/ConfirmAnyway","POST",override,expect=(404,))
        assert posts() == before
        sent = call("a","/AI/"+path+"/ConfirmAnyway","POST",override)
        assert sent["Status"] == "Submitted" and len(posts()) == len(before)+1 and posts()[-1].endswith(" 86753")
        call("a","/AI/"+path+"/ConfirmAnyway","POST",override,expect=(409,))
        assert len(posts()) == len(before)+1
    sync("c","Confirm",Id=preview("a","c","Future")["Id"])
    rules("a","c")
    time.sleep(3)
    with agent("a",Availability=True) as lookup:
        result = lookup("Availability",movie)
        assert result["Status"] == "AvailableElsewhere" and sites(result)["C"]["Status"] == "Available", result
        rules("c","b",Forward=False)
        assert "C" not in sites(lookup("Availability",movie))
        rules("c","b")
    sync("a","Unlink",Id=next(l["Id"] for l in status("a")["Links"] if l["Peer"] == "C"))
    print("PASS - a server that denies a direct lookup is asked through the route that allows it", flush=True)
    for src, dst in (("a","b"),("b","a"),("b","c"),("c","b")): rules(src,dst,False)
    print("PASS - A -> empty B -> C, explicit scope, both ends, exclusions, relay, quality, owner exception and one Seerr POST",flush=True)


def sync(site, action, expect=(200, 204), **params):
    for attempt in range(5):
        try:
            return call(site, "/AI/Sync/" + action, "POST", params, expect)
        except AssertionError as error:
            if action != "Now" or "returned 429," not in str(error) or attempt == 4:
                raise
            time.sleep(1)


OLD = "2026-01-03T00:00:00Z"


def update(site, position, played=False, date=None):
    item = movies[site][0]["Id"]
    call(site, "/UserItems/" + item + "/UserData", "POST", {
        "ItemId": item, "PlaybackPositionTicks": position, "Played": played,
        "PlayCount": 1 if played else 0, "LastPlayedDate": date or time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())})


def read(site):
    return call(site, "/Items/" + movies[site][0]["Id"])["UserData"]


def preview(left, right, mode, **kwargs):
    code = sync(left, "Invite", Peer=right.upper(), Mode=mode, **kwargs)["Code"]
    sync(right, "Preview", Peer=left.upper(), Code=code, Mode="Future" if mode == "Merge" else "Merge", expect=(409,))
    wait = sync(right, "Preview", Peer=left.upper(), Code=code, Mode=mode, **kwargs)
    assert wait["AwaitingApproval"] and "Counts" not in wait and "Code" not in wait
    sync(right, "Review", Id=wait["Id"], expect=(409,))
    claim = next(i for i in status(left)["Claims"] if i["Id"] == wait["Id"])
    assert claim["Claimant"] and "Token" not in claim and "Code" not in claim
    sync(right, "Approve", Id=wait["Id"], expect=(409,))
    sync(left, "Approve", Id=wait["Id"])
    result = sync(right, "Review", Id=wait["Id"])
    sync(right, "Preview", Peer=left.upper(), Code=code, Mode=mode, expect=(409,))
    assert result["Mode"] == mode
    return result


def reset():
    for site in ("a", "b", "c"):
        for item in status(site).get("Jellyfin",{}).get("Links",[]):
            sync(site,"Jellyfin/Disconnect",Server=item["Server"],Session=item["Session"])
        for draft in status(site).get("Activating",[]):
            sync(site,"Unlink",Id=draft["Id"])
        for item in status(site)["Services"]["Connections"]:
            assert Path("/mock/cert.pem").exists() and item["Name"] in ("TestTrakt", "TestAniList", "TestMAL")
            sync(site, "Services/Disconnect", Provider=item["Provider"], Session=item["Session"])
        for link in status(site)["Links"]:
            sync(site, "Unlink", Id=link["Id"])
    update("a", 28520000000)
    update("c", 0)


def verify_transport():
    # Only the disposable lab. Check that the ordinary login API, agent keys
    # and the previous shared-secret header cannot create a cleartext channel.
    use("a")
    endpoint = api.__globals__["BASE"] + "/AI/Sync/Peer/Read"

    def request(session, legacy=False):
        headers = {"Content-Type": "application/json", "X-Sync-Peer": "B", "X-Sync-Session": session}
        if legacy:
            headers["X-Sync-Key"] = "unused-test-placeholder"
        try:
            urllib.request.urlopen(urllib.request.Request(endpoint, data=b'{"Token":"test"}', headers=headers), timeout=5)
        except urllib.error.HTTPError as error:
            with error:
                return error.code, error.headers.get("X-Sync-Session")
        raise AssertionError("Unexpected acceptance of an unencrypted payload")

    code, current = request("0" * 32)
    assert code == 428 and current and len(current) == 32
    assert request(current)[0] == 401 and request(current, legacy=True)[0] == 401
    try:
        urllib.request.urlopen(urllib.request.Request(endpoint, data=b'{', headers={"Content-Type":"application/json"}),timeout=5)
        raise AssertionError("unidentified peer accepted")
    except urllib.error.HTTPError as error:
        assert error.code == 401, "reject peer before parsing malformed JSON"
    print("PASS - cleartext and legacy transport rejected", flush=True)


def seerr_lab():
    login()
    assert not call("c", "/AI/Requests")["Enabled"]
    call("c", "/AI/Keys", "POST", {"Name":"Disabled","Permissions":{"SendRequests":True}}, expect=(503,))
    assert call("b", "/AI/Requests")["Enabled"]
    issued = []
    def issue(user, scope):
        key = call(user, "/AI/Keys", "POST", {"Name":"Lab", "Permissions":{scope:True}})
        issued.append((user, key["Id"]))
        return key["Key"]
    try:
        old, p, s = issue("b","Library"), issue("b","ProposeRequests"), issue("b","SendRequests")
        other = issue("b2","SendRequests")
        film = dict(Type="Movie", Url="https://www.imdb.com/title/tt1160419/")
        show = dict(Type="Series", ProviderIds={"Tmdb":"73"}, Seasons=[2])
        def action(key, route, data=film, expect=(200,)):
            return api("/AI/Requests/"+route, "POST", data, key=key, expect=expect)
        action(old,"Search",expect=(403,))
        action(s,"Propose",expect=(403,))
        action(p,"Send",expect=(403,))
        action(s,"Send",dict(film,userId=1),expect=(400,))
        action(p,"Search?UserId=1",expect=(400,))
        api("/AI/Context",key=p,expect=(403,))
        api("/AI/Requests/Quota",key=old,expect=(403,))
        api("/AI/Requests/Quota?UserId=1",key=p,expect=(400,))
        assert api("/AI/Requests/Quota",key=p)["Movie"]["Remaining"] == 2
        assert call("b","/AI/Requests/Quota")["Tv"]["Remaining"] == 1
        assert action(s,"Send",dict(show,Seasons=[1,2]))["Status"] == "QuotaExceeded"
        assert action(p,"Search")["Match"]["Tmdb"] == 42
        assert action(s,"Send",dict(Type="Movie", Title="Dune"))["Status"] == "Ambiguous"
        item = action(p,"Propose")["Item"]
        path = "/AI/Requests/"+item["Id"]+"/Confirm"
        assert item["Status"] == "Pending" and not call("b2","/AI/Requests")["Items"]
        api(path,"POST",{},key=s,expect=(401,403))
        api(path,"POST",{},token=tokens["b"],key=p,expect=(403,))
        call("b2",path,"POST",{},expect=(404,))
        race = Path("/tmp/quota-race")
        race.write_text("")
        try:
            assert call("b",path,"POST",{})["Status"] == "QuotaExceeded"
            assert race.read_text() == "12" and call("b","/AI/Requests")["Items"][0]["Status"] == "Pending"
        finally:
            race.unlink(missing_ok=True)
        result = call("b",path,"POST",{})
        assert result["Status"] == "Submitted" and result["Item"]["SeerrId"] == 1242
        print("PASS - quota race preserved the proposal and required a fresh confirmation", flush=True)
        call("b",path,"POST",{},expect=(409,))
        assert action(s,"Send")["Status"] == "Duplicate"
        assert action(other,"Send")["Item"]["SeerrId"] == 1342
        pending = action(p, "Propose", show)["Item"]
        call("b","/AI/Keys/"+issued[1][1],"DELETE")
        issued.pop(1)
        call("b","/AI/Requests/"+pending["Id"]+"/Confirm","POST",{},expect=(403,))
        assert action(s,"Send",show)["Item"]["SeerrId"] == 1273
        rows = call("b","/AI/Requests")
        found = [x for x in ("private@example","fixture-seerr","seerr.pai.test") if x in str(rows)]
        # Compare whole values. Four digits can also appear by chance inside an ID or a date.
        def values(data):
            if isinstance(data, (dict, list)):
                for part in data.values() if isinstance(data, dict) else data: yield from values(part)
            else: yield str(data)
        listed = set(values(rows))
        assert not found and "1342" not in listed and "1242" in listed, (found, rows)
        print("PASS - Seerr TLS, two accounts, confirmation, revocation, strict inputs and direct requests", flush=True)
    finally:
        for user, key_id in issued:
            call(user, "/AI/Keys/"+key_id, "DELETE", expect=(204,404))


def run():
    login()
    verify_transport()
    reset()
    assert not status("b2")["Links"] and all(m.get("ProviderIds", {}).get("Tmdb") != "67890" for m in movies["b"])
    key = call("a", "/AI/Keys", "POST", {"Name":"Sync isolation", "Permissions":{"Library":True,"WritePlayed":True}})
    api("/AI/Sync", key=key["Key"], expect=(401,403))
    api("/AI/Sync/Invite", "POST", {"Peer":"B","Mode":"Merge"}, key=key["Key"], expect=(401,403))
    api("/AI/Sync/Peer/Read", "POST", {}, key=key["Key"], expect=(401,))
    call("a", "/AI/Keys/" + key["Id"], "DELETE")
    sync("a", "Invite", Peer="Untrusted", Mode="Merge", expect=(409,))
    code = sync("a","Invite",Peer="B", Mode="Merge")["Code"]
    waiting = sync("b2","Preview",Peer="A",Code=code,Mode="Merge")
    claim, = status("a")["Claims"]
    assert claim["Claimant"] == "Otherb" and claim["Id"] == waiting["Id"]
    sync("b2","Confirm",Id=waiting["Id"],expect=(409,))
    sync("a","Decline",Id=waiting["Id"])
    sync("b2","Review",Id=waiting["Id"],expect=(409,))
    sync("b2","Unlink",Id=waiting["Id"])
    assert not status("b2")["Links"] and not status("a")["Claims"]
    print("PASS - auth and administrator allowlist", flush=True)
    ab = preview("a", "b", "Merge")
    assert not status("a")["Links"]
    refreshed = status("b")
    draft, = refreshed["Reviewed"]
    assert not refreshed["Waiting"] and not refreshed["Activating"]
    assert set(draft) == {"Id", "Peer", "Mode", "Expires"} and draft["Peer"] == "A"
    assert draft["Id"] == ab["Id"] and draft["Mode"] == "Merge" and draft["Expires"] == ab["Expires"]
    assert not status("b2")["Reviewed"]
    sync("b2", "Review", Id=ab["Id"], expect=(409,))
    assert sync("b", "Review", Id=ab["Id"]) == ab
    sync("b", "Confirm", Id=ab["Id"])
    assert status("b")["Pending"] == 1 and not status("b")["Reviewed"]
    bc = preview("b", "c", "Merge")
    print("merge preview", bc["Counts"], flush=True)
    assert next(row for row in bc["Counts"] if row["Server"] == "C")["Changes"] == 1
    assert read("c")["PlaybackPositionTicks"] == 0
    sync("c", "Unlink", Id=bc["Id"])
    sync("c", "Confirm", Id=bc["Id"], expect=(409,))
    assert not status("c")["Links"] and not status("c")["Reviewed"]
    bc = preview("b", "c", "Merge")
    update("a", 28600000000)
    sync("c", "Review", Id=bc["Id"], expect=(409,))
    sync("c", "Confirm", Id=bc["Id"], expect=(409,))
    assert read("c")["PlaybackPositionTicks"] == 0
    sync("c", "Unlink", Id=bc["Id"])
    update("a", 28520000000)
    bc = preview("b", "c", "Merge")
    sync("c", "Confirm", Id=bc["Id"])
    assert read("c")["PlaybackPositionTicks"] == 28520000000
    assert read("c")["PlayCount"] == 0 and not status("b2")["Links"]
    sync("c", "Now")
    assert read("c")["PlaybackPositionTicks"] == 28520000000
    print("PASS - A -> B (absent) -> C at 47m32s; cancel, replay and isolation", flush=True)
    update("c", 16500000000)
    sync("a", "Now")
    assert read("a")["PlaybackPositionTicks"] == 16500000000
    update("c", 0, True)
    sync("a", "Now")
    assert read("a")["Played"] and read("a")["PlayCount"] == 0
    print("PASS - intentional rewind and completion C -> B -> A", flush=True)
    reset()
    update("a", 0)
    update("c", 15600000000)
    ab = preview("a", "b", "Merge")
    sync("b", "Confirm", Id=ab["Id"])
    bc = preview("b", "c", "Merge")
    assert next(row for row in bc["Counts"] if row["Server"] == "A")["Changes"] == 1
    sync("c", "Confirm", Id=bc["Id"])
    sync("a", "Now")
    assert read("a")["PlaybackPositionTicks"] == 15600000000
    print("PASS - history from newly added C reaches A through B", flush=True)
    reset()
    ab = preview("a", "b", "Future")
    sync("b", "Confirm", Id=ab["Id"])
    bc = preview("b", "c", "Merge")
    sync("c", "Confirm", Id=bc["Id"])
    item = movies["a"][0]["Id"]
    call("a", "/UserItems/" + item + "/UserData", "POST", {"ItemId":item, "Rating":8})
    sync("c", "Now")
    assert read("c")["PlaybackPositionTicks"] == 0, "rating-only update must not reissue pre-link progress"
    print("PASS - no replay of older activity on a preference-only change", flush=True)
    reset()
    update("a", 0, True)
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    call("a", "/UserPlayedItems/" + item, "DELETE")
    call("a", "/UserPlayedItems/" + item, "POST", {})
    sync("c", "Now")
    assert read("c")["Played"], "a new mark is activity even if the film was already watched before linking"
    print("PASS - a film watched before linking can be marked again", flush=True)
    for scope in ("Future", "Merge"):
        reset()
        sync("b", "Confirm", Id=preview("a", "b", scope)["Id"])
        batch = call("a", "/AI/Letterboxd/Import", "POST", {"Items":[{"Title":"Synthetic","Year":2026}],"Watched":True})
        call("a", "/AI/Imports/" + batch["Id"] + "/Confirm", "POST", {})
        assert read("a")["Played"]
        sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
        assert read("c")["Played"], scope
    print("PASS - merged history includes what was imported after the first link", flush=True)
    reset()
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    update("a", 20520000000)
    # Start it again, stop at once, and import only a rating before C asks.
    body = dict(ItemId=item, MediaSourceId=item, PlaySessionId="rated", CanSeek=True)
    for part, ticks in (("", 0), ("/Progress", 60000000), ("/Stopped", 60000000)):
        call("a", "/Sessions/Playing" + part, "POST", dict(body, PositionTicks=ticks))
    batch = call("a", "/AI/Letterboxd/Import", "POST", {"Items":[{"Title":"Synthetic","Year":2026,"Rating":2.5}]})
    call("a", "/AI/Imports/" + batch["Id"] + "/Confirm", "POST", {})
    sync("c", "Now")
    assert (read("a")["PlaybackPositionTicks"], read("c")["PlaybackPositionTicks"]) == (0, 20520000000), (read("a"), read("c"))
    call("a", "/AI/Imports/" + batch["Id"] + "/Undo", "POST", {})
    print("PASS - importing a rating keeps the progress of a film restarted for a moment", flush=True)
    reset()
    update("c", 0, True)
    pair = preview("a", "c", "Future")
    sync("c", "Confirm", Id=pair["Id"])
    update("a", 26300000000)
    sync("c", "Now")
    local, = status("c")["Conflicts"]
    assert local["Local"]["Played"] and not local["Options"]
    preserve = dict(Item=local["Item"], Choice="00000000-0000-0000-0000-000000000000", Version=local["Version"])
    update("a", 26400000000)
    sync("c","Resolve",expect=(409,),**preserve)
    sync("c","Now")
    preserve["Version"] = status("c")["Conflicts"][0]["Version"]
    sync("c","Resolve",**preserve)
    for site in "cac": sync(site,"Now")
    assert read("c")["Played"] and not status("c")["Conflicts"]
    assert read("a")["PlaybackPositionTicks"] == 26400000000 and not read("a")["Played"]
    print("PASS - stale choice rejected, pre-link watched state kept locally without re-export", flush=True)
    for scope in ("Merge", "Future"):
        reset()
        for site in "ac": update(site, 0, True)
        pair = preview("a", "c", scope)
        assert all(r["Conflicts"] == r["Changes"] == 0 for r in pair["Counts"]), pair
        sync("c", "Confirm", Id=pair["Id"])
        if scope == "Future":
            update("a", 26300000000)
            update("a", 0, True)
        for site in "aca": sync(site, "Now")
        for site in "ac": assert read(site)["Played"] and not status(site)["Conflicts"], (scope, site, status(site)["Conflicts"])
    print("PASS - a title already watched on both servers is not a conflict", flush=True)
    reset()
    update("a", 0, True)
    update("c", 7200000000)
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    sync("a", "Now")
    for site, offered in (("a", [0]), ("c", [0, 7200000000])):
        choice, = status(site)["Conflicts"]
        assert sorted(o["Position"] for o in choice["Options"]) == offered, (site, choice)
    print("PASS - a server never offers a choice that would remove its watched mark", flush=True)
    reset()
    update("a", 18000000000, date=OLD)
    update("c", 30000000000, date=OLD)
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    sync("a", "Now")
    choice, = status("a")["Conflicts"]
    mine = next(o for o in choice["Options"] if o["Position"] == 18000000000)
    sync("a", "Resolve", Item=choice["Item"], Choice=mine["Id"], Version=choice["Version"])
    for site in "ca": sync(site, "Now")
    assert read("c")["PlaybackPositionTicks"] == read("a")["PlaybackPositionTicks"] == 18000000000, read("c")
    assert not status("a")["Conflicts"] and not status("c")["Conflicts"]
    assert read("c")["LastPlayedDate"].startswith("2026-01-03"), read("c")
    print("PASS - a decision about merged history reaches the other server", flush=True)
    reset()
    update("a", 18000000000, date=OLD)
    update("c", 30000000000, date=OLD)
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    sync("a", "Now")
    choice, = status("a")["Conflicts"]
    theirs = next(o for o in choice["Options"] if o["Position"] == 30000000000)
    sync("a", "Resolve", Item=choice["Item"], Choice=theirs["Id"], Version=choice["Version"])
    for site in "ca": sync(site, "Now")
    for site in "ac":
        state = read(site)
        assert state["PlaybackPositionTicks"] == 30000000000 and state["LastPlayedDate"].startswith("2026-01-03"), (site, state)
    print("PASS - resolving a conflict keeps the date of the chosen activity", flush=True)
    reset()
    ab = preview("a", "b", "Merge")
    sync("b", "Confirm", Id=ab["Id"])
    bc = preview("b", "c", "Future")
    assert all(r["Changes"] == 0 for r in bc["Counts"])
    sync("c", "Confirm", Id=bc["Id"])
    sync("c", "Now")
    assert read("c")["PlaybackPositionTicks"] == 0
    update("a", 31000000000)
    sync("c", "Now")
    assert read("c")["PlaybackPositionTicks"] == 31000000000
    print("PASS - future-only excludes older activity and passes new pauses", flush=True)
    update("a", 32000000000)
    update("c", 33000000000)
    sync("c", "Now")
    conflict = status("c")["Conflicts"][0]
    assert read("c")["PlaybackPositionTicks"] == 33000000000
    chosen = next(opt for opt in conflict["Options"] if opt["Position"] == 32000000000)
    update("c", 33500000000)
    sync("c", "Resolve", Item=conflict["Item"], Choice=chosen["Id"], Version=conflict["Version"], expect=(409,))
    assert read("c")["PlaybackPositionTicks"] == 33500000000
    sync("c", "Now")
    conflict = status("c")["Conflicts"][0]
    sync("c", "Resolve", Item=conflict["Item"], Choice=chosen["Id"], Version=conflict["Version"])
    assert read("c")["PlaybackPositionTicks"] == 32000000000
    sync("a", "Now")
    assert not status("a")["Conflicts"]
    ac = preview("a", "c", "Future")
    sync("c", "Confirm", Id=ac["Id"])
    update("a", 34500000000)
    sync("c", "Now")
    assert read("c")["PlaybackPositionTicks"] == 34500000000 and not status("c")["Conflicts"]
    sync("c", "Unlink", Id=ac["Id"])
    sync("a", "Unlink", Id=ab["Id"])
    update("a", 40000000000)
    sync("c", "Now")
    assert read("c")["PlaybackPositionTicks"] == 34500000000
    print("PASS - conflicting activity, explicit resolution, direct route, cycle and unlink", flush=True)


def service_lab(resume=False):
    login()
    def permissions(site, peer, **changes):
        link = next(l for l in status(site)["Links"] if l["Peer"] == peer.upper())
        rules = dict(Send=15, Receive=15, Relay=True, Forward=True, Exclude=[], Services=0)
        sync(site, "Rules", Id=link["Id"], Rules={**rules, **changes})

    def service(site, action, provider=1, **values):
        if action in ("Settings","Disconnect","Import"):
            values["Session"] = next(c["Session"] for c in status(site)["Services"]["Connections"] if c["Provider"]==provider)
        return sync(site, "Services/" + action, Provider=provider, **values)

    def writes():
        file = Path("/tmp/writes")
        return file.read_text().splitlines() if file.exists() else []

    if resume:
        expected = int(Path("/tmp/skew-start").read_text()) + 1
        for site in "abaca": sync(site,"Now")
        assert len(writes()) == expected and float(writes()[-1]) == 45
        assert read("a")["PlaybackPositionTicks"] == 27000000000
        assert not status("b")["Services"]["Connections"]
        assert service("a","Disconnect")["Revoked"]
        print("PASS - C event dated 13 minutes behind crosses empty B to A and reaches Trakt once", flush=True)
        service("c","Disconnect",2)
        service("c","Disconnect",4)
        assert not status("c")["Services"]["Connections"]
        print("PASS - A via B to C, one provider write, receipt, revocation and no credential transfer", flush=True)
        return

    assert Path("/mock/cert.pem").exists() and status("c")["Services"]["Trakt"]
    local = {site:next(f["Id"] for f in status(site)["Folders"] if f["Name"]=="Local") for site in "ac"}
    # The second row has no usable identifier. It must not stop the others.
    sample = {"Items":[{"Title":"Synthetic","Year":2026,"Rating":7.5},{"ProviderIds":{"Imdb":"tt0000000"},"Rating":5}]}
    proposal = call("c","/AI/Letterboxd/Import","POST",sample)
    assert (proposal["Matched"], proposal["Skipped"]) == (1, 1), proposal
    call("c","/AI/Letterboxd/Import","POST",{"Items":sample["Items"][1:]},expect=(400,))
    before_csv = read("c").get("Rating")
    csv_batch = "/AI/Imports/"+proposal["Id"]
    call("c",csv_batch+"/Confirm","POST",{})
    assert read("c")["Rating"] == 7.5 and not read("c")["Played"]
    assert not call("c","/AI/Letterboxd/Export","POST",{"Page":1,"Ratings":True})["Items"]
    call("c",csv_batch+"/Undo","POST",{})
    assert read("c").get("Rating") == before_csv
    print("PASS - owner CSV matching, confirmation, watched-only export and undo", flush=True)
    for item in status("c")["Services"]["Connections"]:
        service("c", "Disconnect", item["Provider"])
    permissions("a","b", Send=0)
    update("a", 28600000000)
    sync("c","Now")
    assert read("c")["PlaybackPositionTicks"] == 28520000000, "receive only"
    permissions("a","b", Forward=False)
    sync("c","Now")
    assert read("c")["PlaybackPositionTicks"] == 28520000000, "forward prohibited by origin"
    permissions("a","b", Exclude=[local["a"]])
    sync("c","Now")
    assert read("c")["PlaybackPositionTicks"] == 28520000000, "excluded source folder"
    permissions("a","b")
    permissions("c","b", Receive=1)
    sync("c","Now")
    assert read("c")["PlaybackPositionTicks"] == 28520000000, "only movies marked watched"
    permissions("c","b", Exclude=[local["c"]])
    sync("c","Now")
    assert read("c")["PlaybackPositionTicks"] == 28520000000, "excluded destination folder"
    use("c")
    admin = api("/Users/AuthenticateByName","POST",dict(Username="LabAdmin",Pw=password),auth=fixture["client"])["AccessToken"]
    account = next(u for u in api("/Users",token=admin) if u["Name"]=="Testc")
    hidden = [f["ItemId"] for f in api("/Library/VirtualFolders",token=admin) if f["Name"]!="Local"]
    api("/Users/"+account["Id"]+"/Policy","POST",dict(account["Policy"],EnableAllFolders=False,EnabledFolders=hidden),token=admin)
    try:
        assert local["c"] not in [f["Id"] for f in status("c")["Folders"]]
        sync("c","Now")
        assert status("c")["Pending"] == 0, "an excluded folder stays excluded when the user cannot see it"
    finally:
        use("c")
        api("/Users/"+account["Id"]+"/Policy","POST",account["Policy"],token=admin)
    permissions("c","b")
    sync("c","Now")
    assert read("c")["PlaybackPositionTicks"] == 28600000000
    print("PASS - direction, both library exclusions, resume and forwarding", flush=True)

    service("c", "Connect", 2, Token="lab-ani-token")
    ticket = service("c", "Start", 4)
    state = urllib.parse.parse_qs(urllib.parse.urlsplit(ticket["Url"]).query)["state"][0]
    callback = "http://localhost:8765/callback?code=lab-code&state=" + state
    sync("c", "Services/Connect", (409,), Provider=4, Token=callback+"bad")
    service("c", "Connect", 4, Token=callback)
    sync("c", "Services/Connect", (409,), Provider=4, Token=callback)
    assert service("c","Import",4,Kind="Ratings",Page=1)["Received"] == 1
    assert "fixture-mal" not in str(status("c"))
    ticket = service("c","Start")
    assert ticket["UserCode"] == "MOCK" and "Code" not in ticket
    time.sleep(ticket["Interval"] + 0.1)
    assert service("c","Poll")["Connected"]
    assert len(status("c")["Services"]["Connections"]) == 3
    for action in ("Settings","Disconnect","Import"):
        sync("c","Services/"+action,(409,),Provider=4,Session="00000000-0000-0000-0000-000000000001",Kind="Ratings")
    assert "fixture-access" not in str(status("c")) and "lab-ani-token" not in str(status("c"))
    assert not status("b2")["Services"]["Connections"]
    cid = movies["c"][0]["Id"]
    call("c", "/UserItems/" + cid + "/UserData", "POST", {"ItemId":cid,"Rating":4})
    before = read("c").get("Rating")
    proposal = service("c","Import",Kind="Ratings",Page=1)
    assert proposal["Matched"] == 1 and read("c").get("Rating") == before
    batch = "/AI/Imports/"+proposal["Id"]
    service("c","Settings",Mask=0,Exclude=[local["c"]])
    call("c",batch+"/Confirm","POST",{},expect=(409,))
    assert read("c").get("Rating") == before
    service("c","Settings",Mask=0,Exclude=[])
    call("c",batch+"/Confirm","POST",{})
    assert read("c")["Rating"] == 9
    call("c",batch+"/Undo","POST",{})
    assert read("c").get("Rating") == before and read("c")["PlaybackPositionTicks"] == 28600000000
    print("PASS - test OAuth, identity, encrypted session, rating review, confirm, undo", flush=True)

    service("c","Settings",Mask=2,IncludeLinked=True,Minutes=0)
    sync("a","Now")
    assert "Routes" not in status("a")["Services"] and "Selected" not in status("a")["Services"]
    for site,peer in [("c","b"),("b","c"),("b","a"),("a","b")]:
        permissions(site,peer,Services=1)
    sync("a","Now")
    assert not status("b2")["Services"]["Connections"]
    sync("a","Services/Use",(400,),Provider=1,Mask=2)
    count = len(writes())
    watched = call("a","/AI/Letterboxd/Import","POST",{"Items":[{"Title":"Synthetic","Year":2026}],"Watched":True})
    watched_path = "/AI/Imports/"+watched["Id"]
    call("a",watched_path+"/Confirm","POST",{})
    aid = movies["a"][0]["Id"]
    call("a", "/UserItems/" + aid + "/UserData", "POST", {"ItemId":aid,"Rating":6})
    sync("c","Now")
    assert not read("c")["Played"], "rating-only update must not relay an import"
    call("a",watched_path+"/Undo","POST",{})
    update("a", 30000000000)
    for site in ("c","b","a","c","a"):
        sync(site,"Now")
    assert read("c")["PlaybackPositionTicks"]==30000000000 and len(writes()) == count+1
    assert float(writes()[-1]) == 50 and next(p for p in status("c")["Services"]["Connections"] if p["Provider"]==1)["Confirmed"] == 1
    service("c","Settings",Mask=2,IncludeLinked=False,Minutes=0)
    update("a", 32000000000)
    sync("c","Now")
    sync("a","Now")
    assert len(writes()) == count+1
    ticket = service("a","Start")
    time.sleep(ticket["Interval"] + 0.1)
    assert service("a","Poll")["Connected"]
    service("a","Settings",Mask=2,IncludeLinked=True,Minutes=0)
    update("c", 24000000000)
    sync("a","Now")
    assert len(writes()) == count+1, "origin reserves the provider before its scheduled send"
    for site in "cbaca": sync(site,"Now")
    assert len(writes()) == count+2 and float(writes()[-1]) == 40
    assert service("c","Disconnect")["Revoked"]
    sync("a","Now")
    assert len(writes()) == count+2, "disconnecting C must not cause a second send from A"
    Path("/tmp/skew-start").write_text(str(len(writes())))
    update("c", 27000000000)
    sync("c","Now")
    print("PASS - origin and destination suppress duplicate Trakt sends", flush=True)


def provider_order_lab():
    login()
    reset()
    if movies["b"]:
        update("b",0)
    rules = dict(Services=1)
    for left,right in [("a","b"),("b","c")]:
        draft = preview(left,right,"Future",Rules=rules)
        sync(right,"Confirm",Id=draft["Id"])
    ticket = sync("b","Services/Start",Provider=1)
    time.sleep(ticket["Interval"] + 0.1)
    assert sync("b","Services/Poll",Provider=1)["Connected"]
    session = status("b")["Services"]["Connections"][0]["Session"]
    sync("b","Services/Settings",Provider=1,Session=session,Mask=2,IncludeLinked=True,Minutes=0)
    log = Path("/tmp/writes")
    offset = len(log.read_text().splitlines())
    # A's counter is larger than C's, but C continued watching from A's event.
    for pct in range(5,11):
        update("a",pct*600000000)
    sync("c","Now")
    assert read("c")["PlaybackPositionTicks"] == 6000000000
    update("c",30000000000)
    sync("b","Now")
    sync("b","Now")
    sent = [float(p) for p in log.read_text().splitlines()[offset:]]
    assert sent == [50.0], sent
    assert sync("b","Services/Disconnect",Provider=1,Session=session)["Revoked"]
    print("PASS - A at 10%, C continues to 50%, B submits only 50% to Trakt across two polls",flush=True)


def film(site, tmdb="87001"):
    return next(m for m in call(site, "/Items?recursive=true&includeItemTypes=Movie&fields=ProviderIds,MediaSources")["Items"]
                if m.get("ProviderIds", {}).get("Tmdb") == tmdb)


def progress(site, item):
    data = call(site, "/Items/" + item)["UserData"]
    return data["PlaybackPositionTicks"], data["Played"]


def seek(site, item, ticks):
    call(site, "/UserItems/" + item + "/UserData", "POST", {"ItemId": item, "PlaybackPositionTicks": ticks, "Played": False})


def manage(path, method="POST", body=None):
    """On C. Signing in again ends the earlier session of the administrator."""
    use("c")
    token = api("/Users/AuthenticateByName", "POST", dict(Username="LabAdmin", Pw=password), auth=fixture["client"])["AccessToken"]
    api(path, method, body, token=token)


def scan(done):
    """Until the copies of the film on C are the expected ones."""
    manage("/Library/Refresh")
    for _ in range(240):  # With the films of the load phase it takes over a minute.
        found = [m["Id"] for m in call("c", "/Items?recursive=true&includeItemTypes=Movie&fields=ProviderIds")["Items"]
                 if m.get("ProviderIds", {}).get("Tmdb") == "87001" and m.get("RunTimeTicks")]
        if done(found):
            return found
        time.sleep(1)
    raise AssertionError(("the library was not updated", found))


def versions_lab():
    """A holds two versions of one film. Jellyfin keeps separate progress for each file."""
    login()
    reset()
    main, copy = film("a"), film("c")["Id"]
    alternate = next(s["Id"] for s in main["MediaSources"] if s["Id"] != main["Id"])
    main = main["Id"]

    def play(item, ticks):
        body = dict(ItemId=item, MediaSourceId=item, PlaySessionId="versions", PositionTicks=0, CanSeek=True)
        call("a", "/Sessions/Playing", "POST", body)
        call("a", "/Sessions/Playing/Progress", "POST", dict(body, PositionTicks=ticks))
        call("a", "/Sessions/Playing/Stopped", "POST", dict(body, PositionTicks=ticks))
        time.sleep(1)

    def settled(ticks, played=False):
        sync("c", "Now")
        sync("a", "Now")
        assert progress("c", copy) == (ticks, played), (progress("c", copy), ticks, played)
        assert not status("a")["Conflicts"] and not status("c")["Conflicts"], (status("a")["Conflicts"], status("c")["Conflicts"])

    def forget():
        for site, item in (("a", main), ("c", copy)):
            call(site, "/UserPlayedItems/" + item, "DELETE")

    forget()
    ticket = sync("a", "Services/Start", Provider=1)
    time.sleep(ticket["Interval"] + 0.1)
    assert sync("a", "Services/Poll", Provider=1)["Connected"]
    session = status("a")["Services"]["Connections"][0]["Session"]
    sync("a", "Services/Settings", Provider=1, Session=session, Mask=1, IncludeLinked=False, Minutes=0)
    log = Path("/tmp/history")
    before = log.read_text().split() if log.exists() else []
    call("a", "/UserPlayedItems/" + main, "POST", {})
    sync("a", "Now")
    sync("a", "Now")
    sent = log.read_text().split()[len(before):] if log.exists() else []
    assert sent == ["87001"], sent
    print("PASS - finishing a film with two versions reaches Trakt once", flush=True)
    # Nothing is recorded while the connection is paused. A title emptied meanwhile is new when it is watched again,
    # whether its first mark had been sent or came from an import.
    def mask(value):
        sync("a", "Services/Settings", Provider=1, Session=session, Mask=value, IncludeLinked=False, Minutes=0)
    titles = main, movies["a"][0]["Id"]
    mask(0)
    found = sync("a", "Services/Import", Provider=1, Session=session, Kind="Watched", Page=1)
    call("a", "/AI/Imports/" + found["Id"] + "/Confirm", "POST", {})
    assert read("a")["Played"]
    for item in titles:
        call("a", "/UserPlayedItems/" + item, "DELETE")
    mask(1)
    for item in titles:
        call("a", "/UserPlayedItems/" + item, "POST", {})
    for _ in range(3):
        sync("a", "Now")
    sent = sorted(log.read_text().split()[len(before):])
    assert sent == ["67890", "87001", "87001"], sent
    call("a", "/UserPlayedItems/" + titles[1], "DELETE")
    update("a", 28520000000)
    print("PASS - titles emptied while Trakt was paused reach it when watched again", flush=True)
    sync("a", "Services/Disconnect", Provider=1, Session=session)
    def stored():
        # That somebody removed a link is remembered, so that nobody else makes it again. Nothing of what they watched is.
        def history(a):
            return [k for k, v in a.items() if v and k not in ("Node", "Revision", "PolicyRevision", "Run", "Runs", "Trakt", "Declined", "Proposed", "LastSync")]
        return [(f.name, history(json.loads(f.read_text()))) for f in Path("/accounts/sync").glob("*.json") if history(json.loads(f.read_text()))]
    assert not stored(), stored()
    sync("a", "Services/Settings", (409,), Provider=1, Session=session, Mask=1, IncludeLinked=False, Minutes=0)
    assert not stored(), "saving a connection removed from another page leaves the history on disk"
    print("PASS - a rejected change leaves nothing on disk", flush=True)
    forget()
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    play(alternate, 24000000000)
    settled(24000000000)
    call("a", "/UserItems/" + main + "/UserData", "POST", {"ItemId": main, "Rating": 8})
    settled(24000000000)
    seek("c", copy, 27000000000)
    settled(27000000000)
    assert progress("a", main) == (27000000000, False)
    play(alternate, 30000000000)
    settled(30000000000)
    call("c", "/UserPlayedItems/" + copy, "POST", {})
    settled(0, True)
    assert progress("a", main) == progress("a", alternate) == (0, True)
    print("PASS - two versions of one film share their progress with the other server", flush=True)
    reset()
    forget()
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    play(main, 24000000000)
    settled(24000000000)
    # C resumes the film before the last moments played on A arrive. Its own poll may bring them just before.
    body = dict(ItemId=copy, MediaSourceId=copy, PlaySessionId="elsewhere", CanSeek=True)
    for start in range(24000000000, 29000000000, 1000000000):
        play(main, start + 200000000)
        for part, ticks in (("", start), ("/Progress", start + 100000000)):
            call("c", "/Sessions/Playing" + part, "POST", dict(body, PositionTicks=ticks))
        time.sleep(1)
        sync("c", "Now")
        if status("c")["Conflicts"]:
            break
        call("c", "/Sessions/Playing/Stopped", "POST", dict(body, PositionTicks=start + 300000000))
        time.sleep(1)
        settled(start + 300000000)
    assert len(status("c")["Conflicts"]) == 1, status("c")["Conflicts"]
    for part, ticks in (("/Progress", start + 300000000), ("/Stopped", 30000000000)):
        call("c", "/Sessions/Playing" + part, "POST", dict(body, PositionTicks=ticks))
    time.sleep(1)
    settled(30000000000)
    assert progress("a", main) == (30000000000, False), progress("a", main)
    print("PASS - a film resumed on another server at once continues there without asking", flush=True)
    reset()
    forget()
    play(alternate, 9000000000)
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    settled(9000000000)
    print("PASS - merged history includes the version played last", flush=True)
    forget()
    reset()
    sync("c", "Confirm", Id=preview("a", "c", "Merge", Rules=dict(Clears=True))["Id"])
    play(alternate, 24000000000)
    settled(24000000000)
    assert progress("a", main) == (0, False)
    call("c", "/UserPlayedItems/" + copy, "DELETE")
    settled(0)
    assert progress("a", main) == progress("a", alternate) == (0, False), (progress("a", main), progress("a", alternate))
    print("PASS - clearing a film elsewhere clears all its versions", flush=True)
    for method, played in (("POST", True), ("DELETE", False)):
        call("c", "/UserPlayedItems/" + copy, method)
        settled(0, played)
        assert progress("a", main) == progress("a", alternate) == (0, played), (played, progress("a", main), progress("a", alternate))
    print("PASS - marks made elsewhere reach all versions, even if none was started", flush=True)
    reset()
    use("a")
    admin = api("/Users/AuthenticateByName", "POST", dict(Username="LabAdmin", Pw=password), auth=fixture["client"])["AccessToken"]
    account = next(u for u in api("/Users", token=admin) if u["Name"] == "Testa")
    mine, theirs = movies["a"][0]["Id"], movies["c"][0]["Id"]
    call("c", "/UserPlayedItems/" + theirs, "DELETE")
    update("a", 0, True, date=OLD)
    use("a")
    api("/Users/" + account["Id"] + "/Policy", "POST", dict(account["Policy"], EnableAllFolders=False, EnabledFolders=[]), token=admin)
    try:
        sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    finally:
        use("a")
        api("/Users/" + account["Id"] + "/Policy", "POST", account["Policy"], token=admin)
    call("a", "/UserItems/" + mine + "/UserData", "POST", {"ItemId": mine, "Rating": 6})
    sync("c", "Now")
    assert read("a")["Played"] and not read("c")["Played"], (read("a"), read("c"))
    print("PASS - rating a title that was watched before it became visible is not a new view", flush=True)
    body = dict(ItemId=mine, MediaSourceId=mine, PlaySessionId="late", CanSeek=True)
    for part, ticks in (("", 0), ("/Progress", 60000000), ("/Stopped", 60000000)):
        call("a", "/Sessions/Playing" + part, "POST", dict(body, PositionTicks=ticks))
    time.sleep(1)
    sync("c", "Now")
    assert read("a")["Played"] and not read("c")["Played"], (read("a"), read("c"))
    print("PASS - playing a title that was watched before it became visible is not a new view", flush=True)
    forget()
    use("a")
    api("/Users/" + account["Id"] + "/Policy", "POST", dict(account["Policy"], EnableRemoteAccess=False), token=admin)
    try:
        call("a", "/UserPlayedItems/" + main, "POST", {})
        sync("c", "Now")
        assert not progress("c", copy)[1], "an account without remote access must not exchange anything"
    finally:
        use("a")
        api("/Users/" + account["Id"] + "/Policy", "POST", account["Policy"], token=admin)
    settled(0, True)
    print("PASS - what is watched without remote access is shared once it returns", flush=True)
    reset()
    forget()
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    use("a")
    details = api("/Items/" + main, token=admin)

    def identify(ids):
        use("a")
        api("/Items/" + main, "POST", dict(details, ProviderIds=ids), token=admin)
    identify({"Tmdb": "1"})
    try:
        call("a", "/UserPlayedItems/" + main, "POST", {})
        settled(0)
    finally:
        identify(details["ProviderIds"])
    call("a", "/UserPlayedItems/" + main, "POST", {})
    settled(0, True)
    print("PASS - a film is shared again after its identification is corrected", flush=True)
    reset()
    forget()
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    identify({"Tmdb": "1"})
    try:
        call("a", "/UserPlayedItems/" + main, "POST", {})
    finally:
        identify(details["ProviderIds"])
    call("a", "/UserPlayedItems/" + main, "DELETE")
    seek("c", copy, 9000000000)
    settled(9000000000)
    assert progress("a", main) == (9000000000, False), progress("a", main)
    print("PASS - what was recorded for the wrong film does not conflict with the right one", flush=True)
    # C has this film as a .strm file, whose duration is unknown. B does not have it.
    for excluded in ([], [next(f["Id"] for f in status("c")["Folders"] if f["Name"] == "Local")]):
        reset()
        forget()
        sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
        sync("c", "Confirm", Id=preview("b", "c", "Future")["Id"])
        link = next(l for l in status("c")["Links"] if l["Peer"] == "B")
        sync("c", "Rules", Id=link["Id"], Rules=dict(Send=15, Receive=15, Relay=True, Forward=True, Exclude=excluded, Services=0))
        identify({"Tmdb": "86755"})
        try:
            call("a", "/UserPlayedItems/" + main, "POST", {})
            for site in "cbcb":
                sync(site, "Now")
            assert status("b")["Pending"] == (0 if excluded else 1), (excluded, status("b")["Pending"])
        finally:
            identify(details["ProviderIds"])
    print("PASS - a title without a known duration in an excluded library is not passed on", flush=True)
    reset()
    forget()
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    call("a", "/UserPlayedItems/" + main, "POST", {})
    settled(0, True)
    call("c", "/UserPlayedItems/" + copy, "DELETE")
    sync("c", "Now")

    file = next(Path("/replace").glob("Versions*/*.mp4"))

    @contextmanager
    def replaced(edition):
        other = file.with_name(file.stem + " - " + edition + ".mp4")
        file.rename(other)
        try:
            yield scan(lambda found: len(found) == 1 and found != [copy])[0]
        finally:
            other.rename(file)
            scan(lambda found: found == [copy])

    def agreed(item, here, there):
        for site in "acac":
            sync(site, "Now")
        assert (progress("a", main), progress("c", item)) == (here, there), (progress("a", main), progress("c", item))
        assert not status("a")["Conflicts"] and not status("c")["Conflicts"], (status("a")["Conflicts"], status("c")["Conflicts"])
    with replaced("2160p") as item:
        agreed(item, (0, True), (0, False))
    print("PASS - a mark removed here does not come back when the file is replaced", flush=True)
    issued = call("c", "/AI/Keys", "POST", {"Name": "Upgrade", "Permissions": {"Library": True, "WriteRatings": True, "WritePlayed": True}})

    def imported():
        use("c")
        batch = api("/AI/Imports", "POST", {"Items": [{"Type": "Movie", "Id": copy, "Played": True}]}, key=issued["Key"])
        call("c", "/AI/Imports/" + batch["Id"] + "/Confirm", "POST", {})
        assert progress("c", copy) == (0, True), progress("c", copy)
    for before in (0, 9000000000):
        reset()
        forget()
        sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
        if before:
            seek("a", main, before)
            agreed(copy, (before, False), (before, False))
        imported()
        sync("c", "Now")
        with replaced("1080p" if before else "720p") as item:
            agreed(item, (before, False), (0, True))
            call("c", "/UserItems/" + item + "/UserData", "POST", {"ItemId": item, "Rating": 7})
            agreed(item, (before, False), (0, True))
    print("PASS - an imported mark is still not activity when the file is replaced", flush=True)
    reset()
    forget()
    # Another version of the film, not identified and in a library of its own.
    twin = Path("/private/Unidentified (2026)")
    twin.mkdir()
    shutil.copy(file, twin / "Unidentified (2026).mp4")
    manage("/Library/VirtualFolders?" + urllib.parse.urlencode(dict(name="Private", collectionType="movies", refreshLibrary="true", paths="/editions")),
        body={"LibraryOptions": {"EnableInternetProviders": False, "EnableRealtimeMonitor": False, "TypeOptions": []}})
    versions = [copy]
    try:
        for _ in range(60):
            other = [m["Id"] for m in call("c", "/Items?recursive=true&includeItemTypes=Movie")["Items"] if m["Name"].startswith("Unidentified") and m.get("RunTimeTicks")]
            if other:
                break
            time.sleep(1)
        versions += other
        assert len(versions) == 2, versions
        manage("/Videos/MergeVersions?ids=" + ",".join(versions))
        ids = {f["Name"]: f["Id"] for f in status("c")["Folders"]}
        for version in versions:
            for excluded in ([ids["Local" if version == copy else "Private"]], []):
                reset()
                forget()
                for item in versions:
                    call("c", "/UserPlayedItems/" + item, "DELETE")
                sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
                sync("c", "Rules", Id=status("c")["Links"][0]["Id"],
                     Rules=dict(Send=15, Receive=15, Relay=True, Forward=True, Exclude=excluded, Services=0))
                call("c", "/UserPlayedItems/" + version, "POST", {})
                for site in "acac":
                    sync(site, "Now")
                assert progress("a", main)[1] == (not excluded), (version == copy, excluded, progress("a", main))
    finally:
        for item in versions:
            manage("/Videos/" + item + "/AlternateSources", "DELETE")
        manage("/Library/VirtualFolders?name=Private&refreshLibrary=true", "DELETE")
        shutil.rmtree(twin)
        scan(lambda found: found == [copy])
    print("PASS - a version in an excluded library is not shared through the main one", flush=True)
    reset()
    forget()
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    sync("a", "Confirm", Id=preview("b", "a", "Future")["Id"])
    seek("a", main, 9000000000)
    seek("c", copy, 12000000000)
    sync("a", "Now")
    assert len(status("a")["Conflicts"]) == 1, status("a")["Conflicts"]
    lost = Path("/faults/c/AI/Sync/Peer/Read")
    lost.parent.mkdir(parents=True, exist_ok=True)
    lost.touch()
    try:
        for _ in range(2):
            sync("a", "Now")
            assert status("a")["Offline"] == ["C"] and len(status("a")["Conflicts"]) == 1, (status("a")["Offline"], status("a")["Conflicts"])
            link = next(l for l in status("a")["Links"] if l["Peer"] == "B")
            sync("a", "Rules", Id=link["Id"], Rules=dict(Send=1, Receive=15, Relay=True, Forward=True, Exclude=[], Services=0))
    finally:
        lost.unlink()
    print("PASS - changing a permission does not close what an offline server asks", flush=True)
    def last_option():
        reset()
        forget()
        plain_login()
        third = film("d")["Id"]
        sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
        ticket = sync("a", "Jellyfin/Start", Server="D", Mode="Future")
        call("d", "/QuickConnect/Authorize?code=" + ticket["Code"], "POST")
        assert sync("a", "Jellyfin/Poll", Server="D")["Connected"]
        plain_session = status("a")["Jellyfin"]["Links"][0]["Session"]
        sync("a", "Jellyfin/Settings", Server="D", Session=plain_session, Rules=dict(Send=15, Receive=15, Relay=True, Forward=True, Exclude=[], Services=0))
        sync("a", "Now")
        # C's answers get lost from here, so that both changes arrive at once.
        lost.touch()
        try:
            seek("d", third, 15000000000)
            seek("c", copy, 12000000000)
            lost.unlink()
            sync("a", "Now")
            lost.touch()
            both = status("a")["Conflicts"]
            if progress("a", main)[0]:
                # The poll that A does by itself came first and applied one of them before it read the other.
                return False
            assert len(both) == 1 and sorted(o["Position"] for o in both[0]["Options"]) == [12000000000, 15000000000], both
            sync("a", "Jellyfin/Disconnect", Server="D", Session=plain_session)
            sync("a", "Now")
            left = status("a")["Conflicts"]
            assert status("a")["Offline"] == ["C"] and [[o["Position"] for o in c["Options"]] for c in left] == [[12000000000]], (
                left, progress("a", main), {k: status("a")[k] for k in ("Offline", "Pending", "LastSync")})
            sync("a", "Resolve", Item=main, Choice=left[0]["Options"][0]["Id"], Version=left[0]["Version"])
            assert not status("a")["Conflicts"] and progress("a", main) == (12000000000, False), (status("a")["Conflicts"], progress("a", main))
        finally:
            lost.unlink(missing_ok=True)
            call("d", "/UserPlayedItems/" + third, "DELETE")
        return True
    assert last_option() or last_option()
    print("PASS - the last option of an offline server can be chosen", flush=True)
    reset()
    forget()
    # A better file joins the film. Jellyfin makes it the main version, with an ID of its own.
    with replaced("480p") as item:
        # Jellyfin may remember this file from an earlier run.
        call("c", "/UserPlayedItems/" + item, "DELETE")
        sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
        better = file.with_name(file.stem + " - 4320p.mp4")
        lost.touch()
        try:
            call("c", "/UserPlayedItems/" + item, "POST", {})
            shutil.copy(file.with_name(file.stem + " - 480p.mp4"), better)
            better_id = scan(lambda found: len(found) == 1 and found != [item])[0]
            sync("c", "Now")
            lost.unlink()
            sync("a", "Now")
            assert progress("a", main) == (0, True), progress("a", main)
            sync("c", "Now")
            assert progress("c", better_id) == (0, True) and not status("c")["Conflicts"], (progress("c", better_id), status("c")["Conflicts"])
        finally:
            lost.unlink(missing_ok=True)
            better.unlink(missing_ok=True)
    print("PASS - a watched film stays shared when a better version joins it", flush=True)
    reset()
    forget()
    # Two copies become versions of one film. The main one had been started before the link and the other is watched after it.
    second = file.parent.with_name("Copy " + file.parent.name)
    shutil.copytree(file.parent, second)
    pair = [copy]
    try:
        pair += [i for i in scan(lambda found: len(found) == 2 and copy in found) if i != copy]
        seek("c", copy, 6000000000)
        sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
        lost.touch()
        call("c", "/UserPlayedItems/" + pair[1], "POST", {})
        manage("/Videos/MergeVersions?ids=" + ",".join(pair))
        assert film("c")["Id"] == copy
        sync("c", "Now")
        lost.unlink()
        sync("a", "Now")
        assert progress("a", main) == (0, True), progress("a", main)
    finally:
        lost.unlink(missing_ok=True)
        for item in pair:
            manage("/Videos/" + item + "/AlternateSources", "DELETE")
        shutil.rmtree(second)
        scan(lambda found: found == [copy])
    print("PASS - a watched copy stays shared when it becomes a version of another one", flush=True)
    reset()
    forget()
    # Rating the version that was left behind, by hand or through an agent, is not progress.
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    play(main, 6000000000)
    settled(6000000000)
    play(alternate, 30000000000)
    settled(30000000000)
    call("a", "/UserItems/" + main + "/UserData", "POST", {"ItemId": main, "Rating": 7})
    settled(30000000000)
    hidden = Path("/faults/a/AI/Sync/Peer/Read")
    hidden.parent.mkdir(parents=True, exist_ok=True)
    hidden.touch()
    try:
        play(alternate, 36000000000)
        issued = call("a", "/AI/Keys", "POST", {"Name": "Versions", "Permissions": {"Library": True, "WriteRatings": True}})
        use("a")
        batch = api("/AI/Imports", "POST", {"Items": [{"Type": "Movie", "Id": main, "Rating": 4}]}, key=issued["Key"])
        call("a", "/AI/Imports/" + batch["Id"] + "/Confirm", "POST", {})
    finally:
        hidden.unlink()
    settled(36000000000)
    print("PASS - rating an earlier version does not bring back its progress", flush=True)
    reset()
    forget()
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    # Only another copy of the film is left. Jellyfin gives it the same state.
    second = file.parent.with_name("Copy " + file.parent.name)
    shutil.copytree(file.parent, second)
    aside = Path("/replace/.aside")
    try:
        both = scan(lambda found: len(found) == 2 and copy in found)
        call("c", "/UserPlayedItems/" + copy, "POST", {})
        for site in "ca":
            sync(site, "Now")
        assert progress("a", main) == (0, True), progress("a", main)
        file.parent.rename(aside)
        left = scan(lambda found: len(found) == 1 and found != [copy])[0]
        assert left in both and progress("c", left) == (0, True), (left, both, progress("c", left))
        for site in "ca":
            sync(site, "Now")
        call("a", "/UserPlayedItems/" + main, "DELETE")
        seek("a", main, 9000000000)
        for site in "ca":
            sync(site, "Now")
        # Jellyfin may still read this copy as never played. Otherwise it is watched here, and only the user removes that mark.
        asked = status("c")["Conflicts"]
        assert all(q["Item"] == left and (q["Local"] or {}).get("Played") for q in asked), asked
        assert progress("c", left) == ((0, True) if asked else (9000000000, False)), (asked, progress("c", left))
    finally:
        if aside.exists():
            aside.rename(file.parent)
        shutil.rmtree(second)
        scan(lambda found: found == [copy])
    print("PASS - the only copy left of a film only asks about its watched mark", flush=True)
    reset()
    forget()
    use("a")
    folders = {f["Name"]: f["ItemId"] for f in api("/Library/VirtualFolders", token=admin)}
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    def exclude(*ids):
        sync("a", "Rules", Id=status("a")["Links"][0]["Id"], Rules=dict(Send=15, Receive=15, Relay=True, Forward=True, Exclude=ids, Services=0))
    exclude(folders["Local"])

    def rename(name, new, another=None):
        """Jellyfin keeps the library with its old ID in memory until it restarts."""
        use("a")
        api("/Library/VirtualFolders/Name?" + urllib.parse.urlencode(dict(name=name, newName=new, refreshLibrary="true")), "POST", token=admin)
        if another:
            api("/Library/VirtualFolders?" + urllib.parse.urlencode(dict(name=another, collectionType="movies", refreshLibrary="true", paths="/editions")),
                "POST", {"LibraryOptions": {"EnableInternetProviders": False, "EnableRealtimeMonitor": False, "TypeOptions": []}}, token=admin)
        time.sleep(5)
        api("/System/Restart", "POST", token=admin)
        time.sleep(5)
        for _ in range(60):
            try:
                now = {f["Name"]: f.get("ItemId") for f in api("/Library/VirtualFolders", token=admin)}
                if now.get(new):
                    return now[new]
            except (OSError, ValueError):
                pass
            time.sleep(1)
        raise AssertionError("the library was not renamed")
    try:
        # Another library takes the old name, and with it the old ID.
        new = rename("Local", "Private", "Local")
        call("a", "/UserPlayedItems/" + main, "POST", {})
        for _ in range(9):
            sync("c", "Now")
            assert not progress("c", copy)[1], "an excluded library that was renamed is shared"
            time.sleep(5)
        saved = status("a")["Links"][0]["Rules"]["Exclude"]
        assert saved == [new] != [folders["Local"]], (saved, new, folders)
        assert {f["Name"]: f["Id"] for f in status("a")["Folders"]}["Local"] == folders["Local"].replace("-", ""), status("a")["Folders"]
    finally:
        use("a")
        api("/Library/VirtualFolders?name=Local&refreshLibrary=true", "DELETE", token=admin)
        assert rename("Private", "Local") == folders["Local"]
    exclude()
    print("PASS - a renamed library stays excluded", flush=True)
    forget()
    ticket = sync("a", "Services/Start", Provider=1)
    time.sleep(ticket["Interval"] + 0.1)
    assert sync("a", "Services/Poll", Provider=1)["Connected"]
    plain_login()
    ticket = sync("a", "Jellyfin/Start", Server="D", Mode="Future")
    call("d", "/QuickConnect/Authorize?code=" + ticket["Code"], "POST")
    assert sync("a", "Jellyfin/Poll", Server="D")["Connected"]
    use("a")
    api("/Users/" + account["Id"] + "/Policy", "POST", dict(account["Policy"], EnableRemoteAccess=False), token=admin)
    try:
        info = status("a")
        assert info["Restricted"] and not {"Folders", "Peers", "Conflicts"} & set(info), info
        service, remote = info["Services"]["Connections"][0]["Session"], info["Jellyfin"]["Links"][0]["Session"]
        sync("a", "Now", (403,))
        sync("a", "Services/Settings", (403,), Provider=1, Session=service, Mask=1, IncludeLinked=False, Minutes=0)
        sync("a", "Jellyfin/Settings", (403,), Server="D", Session=remote, Rules=dict(Send=15, Receive=15))
        assert sync("a", "Services/Disconnect", Provider=1, Session=service)["Revoked"]
        assert sync("a", "Jellyfin/Disconnect", Server="D", Session=remote)["Revoked"]
        for link in info["Links"]: sync("a", "Unlink", Id=link["Id"])
        assert len(info["Links"]) == 1 and not stored() and not status("c")["Links"], (info["Links"], stored(), status("c")["Links"])
    finally:
        use("a")
        api("/Users/" + account["Id"] + "/Policy", "POST", account["Policy"], token=admin)
    print("PASS - an account without remote access can only withdraw its connections", flush=True)
    reset()
    own = tokens["a"]
    use("a")
    leaver = api("/Users/New", "POST", dict(Name="Leaver", Password=password), admin)["Id"]
    tokens["a"] = api("/Users/AuthenticateByName", "POST", dict(Username="Leaver", Pw=password),
                      auth=fixture["client"].replace("demo", "leaver"))["AccessToken"]
    ticket = sync("a", "Services/Start", Provider=1)
    time.sleep(ticket["Interval"] + 0.1)
    assert sync("a", "Services/Poll", Provider=1)["Connected"]
    ticket = sync("a", "Jellyfin/Start", Server="D", Mode="Future")
    call("d", "/QuickConnect/Authorize?code=" + ticket["Code"], "POST")
    assert sync("a", "Jellyfin/Poll", Server="D")["Connected"]
    sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
    issued = call("a", "/AI/Keys", "POST", {"Name": "Leaver", "Permissions": {"Library": True, "WriteRatings": True}})
    api("/AI/Imports", "POST", {"Items": [{"Type": "Movie", "Id": movies["a"][0]["Id"], "Rating": 3}]}, key=issued["Key"])

    def kept():
        owner = leaver.replace("-", "")
        return [str(p) for p in Path("/accounts").rglob("*") if owner in p.name] + \
            [g["Info"]["Name"] for g in json.loads(Path("/accounts/keys.json").read_text()) if g["Owner"].replace("-", "") == owner]
    assert len(kept()) == 3 and [l["Peer"] for l in status("c")["Links"]] == ["A"], (kept(), status("c")["Links"])
    use("a")
    api("/Users/" + leaver, "DELETE", token=admin, expect=(204,))
    tokens["a"] = own
    assert not kept() and not status("c")["Links"], (kept(), status("c")["Links"])
    print("PASS - deleting a user withdraws its connections and leaves nothing on disk", flush=True)


def plain_login():
    use("d")
    tokens["d"] = api("/Users/AuthenticateByName", "POST", {"Username": "Testd", "Pw": password},
                      auth=fixture["client"].replace("demo", "plain-test"))["AccessToken"]


def plain(ticks):
    """Playback on the server without the plugin must reach C through A."""
    seek("d", film("d")["Id"], ticks)
    sync("a", "Now")
    sync("c", "Now")
    assert progress("c", film("c")["Id"]) == (ticks, False), (progress("c", film("c")["Id"]), ticks)


def restore_lab(step):
    login()
    absent = dict(Type="Movie", ProviderIds={"Tmdb":"86754"})
    if step == "backup":
        reset()
        rated = call("a", "/AI/Letterboxd/Import", "POST", {"Items":[{"Title":"Synthetic","Year":2026,"Rating":7.5}]})
        call("a", "/AI/Imports/" + rated["Id"] + "/Confirm", "POST", {})
        update("a", 9000000000)
        sync("c", "Confirm", Id=preview("a", "c", "Future")["Id"])
        update("a", 10000000000)
        sync("c", "Now")
        assert read("c")["PlaybackPositionTicks"] == 10000000000
        plain_login()
        ticket = sync("a", "Jellyfin/Start", Server="D", Mode="Future")
        call("d", "/QuickConnect/Authorize?code=" + ticket["Code"], "POST")
        assert sync("a", "Jellyfin/Poll", Server="D")["Connected"]
        sync("a", "Jellyfin/Settings", Server="D", Session=status("a")["Jellyfin"]["Links"][0]["Session"],
             Rules=dict(Send=0, Receive=15))
        sync("a", "Now")
        plain(600000000)
    elif step == "advance":
        for minute in range(20, 28): update("a", minute * 600000000)
        sync("c", "Now")
        assert read("c")["PlaybackPositionTicks"] == 16200000000
        plain_login()
        for minute in range(2, 7): plain(minute * 600000000)
    elif step == "damaged":
        sync("c", "Now")
        assert status("c")["Offline"] == ["A"] and [l["Peer"] for l in status("c")["Links"]] == ["A"], status("c")
        with agent("a", Availability=True) as lookup:
            result = lookup("Availability", absent)
            assert result["Status"] == "AvailabilityUnknown", result
        stuck = next(b for b in call("a", "/AI/Imports") if b["Status"] == "Undoing")
        path = "/AI/Imports/" + stuck["Id"]
        rows = call("a", path)
        assert len(rows["Rows"]) == 1 and rows["Kept"] == 1 and rows["Hidden"] == 0, rows
        use("a")
        admin = api("/Users/AuthenticateByName", "POST", dict(Username="LabAdmin", Pw=password), auth=fixture["client"])["AccessToken"]
        account = next(u for u in api("/Users", token=admin) if u["Name"] == "Testa")

        def access(allowed):
            use("a")
            api("/Users/" + account["Id"] + "/Policy", "POST", dict(account["Policy"], EnableAllFolders=allowed, EnabledFolders=[]), token=admin)

        access(False)
        try:
            rows = call("a", path)
            assert not rows["Rows"] and rows["Kept"] == 1 and rows["Hidden"] == 1, rows
            call("a", path + "/Undo", "POST", {})
        finally:
            access(True)
        assert read("a").get("Rating") == 7.5
        left = next(b for b in call("a", "/AI/Imports") if b["Id"] == stuck["Id"])
        assert left["Status"] == "Applied" and left["Changes"] == 1, left
        call("a", path + "/Undo", "POST", {})
        assert read("a").get("Rating") != 7.5
        assert not any(b["Status"] == "Undoing" for b in call("a", "/AI/Imports"))
    else:
        assert [l["Peer"] for l in status("a")["Links"]] == ["C"]
        sync("a", "Now")
        update("a", 21000000000)
        sync("c", "Now")
        assert read("c")["PlaybackPositionTicks"] == 21000000000, read("c")
        assert not status("c")["Offline"] and not status("c")["Conflicts"]
        # The Quick Connect session has its own counter, and the backup lowered it too.
        plain_login()
        plain(4200000000)
        reset()
        for site in "acd":
            call(site, "/UserPlayedItems/" + film(site)["Id"], "DELETE")
    print("PASS - damaged file and restored backup", step, flush=True)


def plain_lab():
    login()
    reset()
    update("a",0)
    use("d")
    tokens["d"] = api("/Users/AuthenticateByName","POST",{"Username":"Testd","Pw":password},
                      auth=fixture["client"].replace("demo","plain-test"))["AccessToken"]
    movies["d"] = call("d","/Items?recursive=true&includeItemTypes=Movie&fields=ProviderIds")["Items"]
    update("d",16000000000)
    item = movies["d"][0]["Id"]
    call("d","/UserItems/"+item+"/UserData","POST",{"ItemId":item,"Rating":8,"IsFavorite":True,"PlayCount":3})
    before = read("d")
    assert before["PlaybackPositionTicks"] == 16000000000
    def connect(mode):
        assert status("b")["Jellyfin"]["Servers"] == ["D"]
        sync("b","Jellyfin/Start",(409,),Server="https://invalid.test",Mode=mode)
        ticket = sync("b","Jellyfin/Start",Server="D",Mode=mode)
        assert set(ticket)=={"Code","Expires"}
        sync("b2","Jellyfin/Poll",(409,),Server="D")
        call("d","/QuickConnect/Authorize?code="+ticket["Code"],"POST")
        result = sync("b","Jellyfin/Poll",Server="D")
        assert result["Connected"] and result["Name"]=="Testd"
        sync("b","Jellyfin/Poll",(409,),Server="D")
        assert not status("b2")["Jellyfin"]["Links"]
        link = status("b")["Jellyfin"]["Links"][0]
        assert link["Rules"]["Send"] == link["Rules"]["Receive"] == 0
        assert not any(key in str(link) for key in ["Encrypted","AccessToken","Secret","Url"])
        return link["Session"]
    def settings(send,receive,forward=True):
        rules = dict(Send=send,Receive=receive,Relay=True,Forward=forward,Availability=receive!=0)
        previous = read("d")
        counts = sync("b","Jellyfin/Preview",Server="D",Rules=rules,Session=session)
        assert any(row["Server"]=="D" for row in counts)
        assert previous == read("d")
        sync("b","Jellyfin/Settings",Server="D",Rules=rules,Session=session)
        sync("b","Now")
        assert not status("b")["Jellyfin"]["Links"][0].get("Error"), status("b")["Jellyfin"]["Links"][0].get("Error")
    session = connect("Merge")
    settings(0,15,False)
    ticket = sync("b","Services/Start",Provider=1)
    time.sleep(ticket["Interval"] + 0.1)
    assert sync("b","Services/Poll",Provider=1)["Connected"]
    auth = status("b")["Services"]["Connections"][0]["Session"]
    sync("b","Services/Settings",Provider=1,Session=auth,Mask=2,IncludeLinked=True,Minutes=0)
    before_writes = Path("/tmp/writes").read_text()
    update("d",16500000000)
    sync("b","Now")
    assert status("b")["Jellyfin"]["Links"][0]["Received"] >= 1
    assert Path("/tmp/writes").read_text() == before_writes
    assert sync("b","Services/Disconnect",Provider=1,Session=auth)["Revoked"]
    print("PASS - Quick Connect playback reached B and produced no Trakt POST", flush=True)
    with agent("b", Availability=True) as lookup:
        cuts = sites(lookup("Availability", dict(Type="Movie", ProviderIds={"Tmdb":"87003"})))["D"]
        assert cuts["Status"] == "Available" and cuts["Qualities"] == ["720p","SD"], cuts
        available = lookup("Availability", dict(Type="Movie", ProviderIds={"Tmdb":"67890"}))
        assert available["Status"] == "AvailableElsewhere" and sites(available)["D"]["Status"] == "Available", available
        print("PASS - stock Jellyfin D, opt-in availability with its own Quick Connect identity", flush=True)
    ab = preview("a","b","Merge")
    sync("b","Confirm",Id=ab["Id"])
    sync("a","Now")
    assert read("a")["PlaybackPositionTicks"] == 0
    update("d",17000000000,date=OLD)
    settings(0,15)
    use("a")
    admin = api("/Users/AuthenticateByName","POST",dict(Username="LabAdmin",Pw=password),auth=fixture["client"])["AccessToken"]
    account = next(u for u in api("/Users",token=admin) if u["Name"] == "Testa")
    rules = dict(Send=0,Receive=15,Relay=True,Forward=True,Availability=True)
    api("/Users/"+account["Id"]+"/Policy","POST",dict(account["Policy"],EnableRemoteAccess=False),token=admin)
    try:
        rows = sync("b","Jellyfin/Preview",Server="D",Rules=rules,Session=session)
        assert [r["Server"] for r in rows if r.get("Offline")] == ["A"] and any(r["Server"] == "D" and "Changes" in r for r in rows), rows
        sync("b","Jellyfin/Settings",Server="D",Rules=rules,Session=session)
    finally:
        use("a")
        api("/Users/"+account["Id"]+"/Policy","POST",account["Policy"],token=admin)
    sync("b","Now")
    print("PASS - permissions of a plain Jellyfin can change while another server does not answer", flush=True)
    sync("a","Now")
    assert read("a")["PlaybackPositionTicks"] == 17000000000 and not movies["b"], (status("a"),status("b")["Jellyfin"])
    update("a",20000000000)
    sync("b","Now")
    assert read("d")["PlaybackPositionTicks"] == 17000000000
    before = read("d")
    settings(15,0)
    after = read("d")
    assert after["PlaybackPositionTicks"] == 20000000000, status("b")["Jellyfin"]
    assert all(after.get(k)==before.get(k) for k in ("Rating","PlayCount","IsFavorite"))
    assert before["LastPlayedDate"].startswith("2026-01-03") and after["LastPlayedDate"] > before["LastPlayedDate"], (before,after)
    print("PASS - D receives the date of the activity", flush=True)
    sync("b","Now")
    assert status("b")["Jellyfin"]["Links"][0]["Sent"] == 1
    assert sync("b","Jellyfin/Disconnect",Server="D",Session=session)["Revoked"]
    assert not status("b")["Jellyfin"]["Links"]
    update("d",23100000000)
    stale = session
    session = connect("Future")
    for action in ("Settings","Preview","Disconnect"):
        sync("b","Jellyfin/"+action,(409,),Server="D",Rules=dict(Send=15,Receive=15),Session=stale)
    assert status("b")["Jellyfin"]["Links"][0]["Rules"]["Send"] == 0
    settings(0,15)
    sync("a","Now")
    assert read("a")["PlaybackPositionTicks"] == 20000000000
    update("d",24300000000)
    sync("b","Now")
    assert status("b")["Jellyfin"]["Links"][0]["Received"] == 1
    assert sync("b","Jellyfin/Disconnect",Server="D",Session=session)["Revoked"]
    reset()
    for site in "ad": update(site,0,True)
    use("d")
    admin = api("/Users/AuthenticateByName","POST",dict(Username="LabAdmin", Pw=password),auth=fixture["client"])["AccessToken"]
    api("/Collections?name=Shelf&ids="+item,"POST",token=admin)
    options = api("/System/Configuration",token=admin)
    api("/System/Configuration","POST",dict(options,EnableGroupingMoviesIntoCollections=True),token=admin)
    assert item not in [m["Id"] for m in call("d","/Items?recursive=true&includeItemTypes=Movie")["Items"]]
    sync("b","Confirm",Id=preview("a","b","Merge")["Id"])
    session = connect("Merge")
    settings(15,15)
    assert status("b")["Jellyfin"]["Links"][0]["Received"] == 1, "a film inside a collection is synchronized"
    call("d","/UserPlayedItems/"+item,"DELETE")
    for _ in range(2): sync("b","Now")
    assert not read("d")["Played"] and read("a")["Played"], (read("d"), read("a"))
    print("PASS - a mark removed on D does not come back from another server", flush=True)
    assert sync("b","Jellyfin/Disconnect",Server="D",Session=session)["Revoked"]
    reset()
    update("a",0,True)
    ticket = sync("a","Jellyfin/Start",Server="D",Mode="Future")
    call("d","/QuickConnect/Authorize?code="+ticket["Code"],"POST")
    assert sync("a","Jellyfin/Poll",Server="D")["Connected"]
    session = status("a")["Jellyfin"]["Links"][0]["Session"]
    sync("a","Jellyfin/Settings",Server="D",Rules=dict(Send=0,Receive=15),Session=session)
    # Until the first reading, saving the settings also restarts the period.
    sync("a","Now")
    mine = movies["a"][0]["Id"]
    call("a","/UserItems/"+mine+"/UserData","POST",{"ItemId":mine,"Rating":7})
    sync("a","Jellyfin/Settings",Server="D",Rules=dict(Send=15,Receive=15),Session=session)
    sync("a","Now")
    assert read("a")["Played"] and not read("d")["Played"], (read("a"), read("d"))
    print("PASS - rating an old title on a receive-only link is not activity", flush=True)
    for send, receive in ((1,4),(0,0),(0,0)):
        sync("a","Jellyfin/Settings",Server="D",Rules=dict(Send=send,Receive=receive),Session=session)
    saved = status("a")["Jellyfin"]["Links"][0]["Rules"]
    assert (saved["Send"],saved["Receive"],saved["LastSend"],saved["LastReceive"]) == (0,0,1,4), saved
    print("PASS - a paused link remembers its categories", flush=True)
    # C keeps sending the mark that A removed, because this link does not share removals.
    for site in "ac":
        call(site,"/UserPlayedItems/"+movies[site][0]["Id"],"DELETE")
    sync("c","Confirm",Id=preview("a","c","Future")["Id"])
    call("c","/UserPlayedItems/"+movies["c"][0]["Id"],"POST",{})
    sync("a","Now")
    assert read("a")["Played"], read("a")
    call("a","/UserPlayedItems/"+mine,"DELETE")
    sync("a","Jellyfin/Settings",Server="D",Rules=dict(Send=15,Receive=15),Session=session)
    for _ in range(2): sync("a","Now")
    assert (read("a")["Played"],read("c")["Played"],read("d")["Played"]) == (False,True,False), [read(s)["Played"] for s in "acd"]
    print("PASS - a mark that was removed here does not reach a third server", flush=True)
    assert sync("a","Jellyfin/Disconnect",Server="D",Session=session)["Revoked"]
    reset()
    print("PASS - stock Jellyfin D, Quick Connect, opt-in, D ↔ empty B ↔ A, account isolation, permissions, logout and Future")


def played(site, item, first, last):
    """Minutes, as a player reports them."""
    body = dict(ItemId=item, MediaSourceId=item, PlaySessionId="lab", PositionTicks=first * 600000000, CanSeek=True)
    call(site, "/Sessions/Playing", "POST", body)
    body["PositionTicks"] = last * 600000000
    call(site, "/Sessions/Playing/Progress", "POST", body)
    call(site, "/Sessions/Playing/Stopped", "POST", body)


def quick(site, send=15, receive=15, mode="Merge"):
    ticket = sync(site, "Jellyfin/Start", Server="D", Mode=mode)
    call("d", "/QuickConnect/Authorize?code=" + ticket["Code"], "POST")
    assert sync(site, "Jellyfin/Poll", Server="D")["Connected"]
    session = status(site)["Jellyfin"]["Links"][0]["Session"]
    sync(site, "Jellyfin/Settings", Server="D", Session=session, Rules=dict(Send=send, Receive=receive, Relay=True, Forward=True))
    sync(site, "Now")
    return session


def fresh(names):
    login()
    reset()
    plain_login()
    items = {s: film(s)["Id"] for s in names}
    for s, item in items.items():
        call(s, "/UserPlayedItems/" + item, "POST", {})
        call(s, "/UserPlayedItems/" + item, "DELETE")
    return items


def disputed(site, item):
    return [c for c in status(site)["Conflicts"] if c["Item"].replace("-", "") == item]


def shared_lab():
    """A and C are linked, and both connect to the same account of D."""
    items = fresh("acd")
    def state():
        return {s: (progress(s, items[s])[0] // 600000000, progress(s, items[s])[1]) for s in "acd"}
    def rounds(*order):
        for s in order:
            sync(s, "Now")
        found = {s: disputed(s, items[s]) for s in "ac"}
        assert not any(found.values()), (found, state())
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    first = quick("a")
    quick("c")
    def errors():
        return [status(s)["Jellyfin"]["Links"][0].get("Error") for s in "ac"]
    assert errors() == [None, "Elsewhere"], errors()
    played("a", items["a"], 0, 5)
    rounds("a")
    assert state()["d"] == (5, False), state()
    played("a", items["a"], 5, 8)
    rounds("c", "a", "c", "a")
    assert set(state().values()) == {(8, False)}, state()
    played("d", items["d"], 8, 12)
    rounds("a", "c", "a")
    assert set(state().values()) == {(12, False)}, state()
    print("PASS - a plain Jellyfin connected from two linked servers causes no conflict", flush=True)
    sync("a", "Jellyfin/Disconnect", Server="D", Session=first)
    rounds("c", "c", "a")
    assert not status("c")["Jellyfin"]["Links"][0].get("Error"), status("c")["Jellyfin"]["Links"]
    played("a", items["a"], 12, 15)
    rounds("c", "a")
    played("d", items["d"], 15, 20)
    rounds("c", "a", "c")
    assert set(state().values()) == {(20, False)}, state()
    call("a", "/UserPlayedItems/" + items["a"], "POST", {})
    rounds("c", "a", "c")
    assert all(done for _, done in state().values()), state()
    reset()
    print("PASS - the connection that waited takes over when the other one closes", flush=True)


def match_lab():
    """The same Trakt account on A and B links them, without codes."""
    items = fresh("ab")
    played("a", items["a"], 0, 5)
    call("b", "/UserPlayedItems/" + items["b"], "POST", {})
    log = {name: Path(name).read_text() if Path(name).exists() else "" for name in ("/tmp/writes", "/tmp/history")}
    admins = {}
    for site in "ab":
        use(site)
        admins[site] = api("/Users/AuthenticateByName", "POST", dict(Username="LabAdmin", Pw=password), auth=fixture["client"])["AccessToken"]

    def setup(site, action, **values):
        use(site)
        return api("/AI/Setup/" + action, "POST", values, token=admins[site])

    def matching(site, peer):
        return next((p for p in status(site)["Match"]["Peers"] if p["Name"] == peer), None)

    def until(label, test, limit=80):
        end = time.time() + limit
        while not test():
            assert time.time() < end, (label, [(status(s)["Links"], status(s)["Match"]) for s in "ab"])
            time.sleep(2)
        print("PASS -", label, flush=True)

    def linked():
        found = [[l for l in status(s)["Links"] if l["Peer"] == p] for s, p in ("aB", "bA")]
        return all(len(f) == 1 and f[0]["Auto"] for f in found) and found[0][0]["Id"] == found[1][0]["Id"]

    call("a", "/AI/Setup/Match", "POST", dict(Name="B", On=True), expect=(403,))
    assert not status("a")["Match"]["Peers"]
    setup("a", "Match", Name="B", On=True)
    assert setup("a", "Check", Name="B")["Match"] == "Off"
    setup("b", "Match", Name="A", On=True)
    assert setup("a", "Check", Name="B")["Match"] == "Ready"
    for site in "ab":
        sync(site, "Services/Identify", Provider=1)
        assert not sync(site, "Services/Identified", Provider=1)["Connected"]
        time.sleep(6)
        assert sync(site, "Services/Identified", Provider=1)["Connected"]
        assert status(site)["Match"]["Trakt"] == "TestTrakt" and not status(site)["Services"]["Connections"]
    # The links of the phases before were made with a code, and removed.
    left = [(s, p) for s, p in ("aB", "bA") if matching(s, p).get("State") == "Refused"]
    time.sleep(35)
    assert left and not status("a")["Links"] and not status("b")["Links"], left
    print("PASS - who removed a link made with a code is not linked again by Trakt either", flush=True)
    for site, peer in left:
        sync(site, "Rematch", Peer=peer)
    until("two accounts with the same Trakt are linked by themselves", linked)
    until("what was watched on one side is watched on both, without questions",
          lambda: all(progress(s, items[s])[1] and not disputed(s, items[s]) for s in "ab"))
    assert log == {name: Path(name).read_text() if Path(name).exists() else "" for name in log}, "nothing is sent to Trakt"
    sync("a", "Unlink", Id=status("a")["Links"][0]["Id"])
    assert not status("a")["Links"] and not status("b")["Links"] and matching("a", "B")["State"] == "Refused"
    time.sleep(65)
    assert not status("a")["Links"] and not status("b")["Links"]
    print("PASS - an account that was unlinked is not linked again by itself", flush=True)
    sync("a", "Rematch", Peer="B")
    until("until the user wants it", linked)
    for site, peer in ("aB", "bA"):
        setup(site, "Match", Name=peer, On=False)
        sync(site, "Services/Forget", Provider=1)
    assert linked() and not status("a")["Match"]["Peers"] and not status("a")["Match"].get("Trakt")
    reset()
    print("PASS - turning it off keeps the links", flush=True)


def handover_lab():
    """The same as shared_lab, when the servers do not hold the same state at the moment of the change."""
    items = {}
    def state(names="abcd"):
        return {s: (progress(s, items[s])[0] // 600000000, progress(s, items[s])[1]) for s in names}
    def rounds(*order):
        for s in order:
            sync(s, "Now")
        time.sleep(1)
    def calm(label, value):
        found = {s: disputed(s, items[s]) for s in "abc"}
        good = not any(found.values()) and set(state().values()) == {value}
        print("PASS" if good else "FAIL", "-", label, "" if good else (state(), [len(v) for v in found.values()]), flush=True)
        return good
    def errors():
        return [status(s)["Jellyfin"]["Links"][0].get("Error") for s in "ac"]
    results = []
    # Both were connected to D before they were linked, and B already had what C read there.
    items.update(fresh("abcd"))
    sync("b", "Confirm", Id=preview("c", "b", "Merge")["Id"])
    sessions = {s: quick(s) for s in "ac"}
    played("d", items["d"], 0, 5)
    rounds("a", "c", "b")
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    rounds("a", "c", "b", "a", "c")
    assert sorted(map(str, errors())) == ["Elsewhere", "None"], errors()
    played("d", items["d"], 5, 8)
    rounds("a", "c", "a", "c", "b")
    results.append(calm("a third server follows D through the connection that stays", (8, False)))
    # The one in use closes before it has sent the last minutes to D.
    active, other = ("a", "c") if errors()[0] is None else ("c", "a")
    played(active, items[active], 8, 12)
    rounds(other, "b")
    sync(active, "Jellyfin/Disconnect", Server="D", Session=sessions[active])
    # The others ask it before it has read D again.
    rounds(other, active, "b", other, active, "b", other)
    results.append(calm("the one that takes over knows that D is behind", (12, False)))
    # D never receives anything, so it still holds what the one that waited had read there.
    items.update(fresh("abcd"))
    sessions = {s: quick(s, send=0) for s in "ac"}
    played("d", items["d"], 0, 5)
    rounds("a", "c")
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    rounds("a", "c", "a", "c")
    active, other = ("a", "c") if errors()[0] is None else ("c", "a")
    played(active, items[active], 5, 9)
    rounds(other)
    sync(active, "Jellyfin/Disconnect", Server="D", Session=sessions[active])
    rounds(other, active, other, active, other)
    found = {s: len(disputed(s, items[s])) for s in "ac"}
    results.append(not any(found.values()) and set(state("ac").values()) == {(9, False)} and state("d")["d"] == (5, False))
    print("PASS" if results[-1] else "FAIL", "- what it had read in D before is not newer", state("acd"), found, flush=True)
    # D is played after one connection closes and before the other one reads it.
    items.update(fresh("abcd"))
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    session = quick("a")
    quick("c")
    played("a", items["a"], 0, 6)
    rounds("a", "c")
    sync("a", "Jellyfin/Disconnect", Server="D", Session=session)
    played("d", items["d"], 6, 10)
    rounds("c", "c", "a", "c")
    found = {s: len(disputed(s, items[s])) for s in "ac"}
    results.append(not any(found.values()) and set(state("acd").values()) == {(10, False)})
    print("PASS" if results[-1] else "FAIL", "- what is played in D meanwhile continues", state("acd"), found, flush=True)
    # The same with something set by hand: a mark on D, which keeps the date of the progress, or progress removed on C.
    for label, site, method, end in (("a mark set by hand in D meanwhile counts", "d", "POST", dict.fromkeys("acd", (0, True))),
            ("progress removed on the other server does not come back", "c", "DELETE", dict(a=(6, False), c=(0, False), d=(6, False)))):
        items.update(fresh("abcd"))
        sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
        session = quick("a")
        quick("c")
        played("d", items["d"], 0, 6)
        rounds("a", "c", "a")
        assert set(state("acd").values()) == {(6, False)}, state("acd")
        sync("a", "Jellyfin/Disconnect", Server="D", Session=session)
        call(site, "/UserPlayedItems/" + items[site], method, {} if method == "POST" else None)
        rounds("c", "c", "a", "c")
        found = {s: len(disputed(s, items[s])) for s in "ac"}
        results.append(not any(found.values()) and state("acd") == end)
        print("PASS" if results[-1] else "FAIL", "-", label, state("acd"), found, flush=True)
    # C only wants what is played from now on, and has waited since it was connected.
    items.update(fresh("abcd"))
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    session = quick("a")
    quick("c", mode="Future")
    played("d", items["d"], 0, 6)
    rounds("a", "c")
    sync("a", "Jellyfin/Disconnect", Server="D", Session=session)
    played("d", items["d"], 6, 10)
    rounds("c", "c", "a", "c")
    found = {s: len(disputed(s, items[s])) for s in "ac"}
    results.append(not any(found.values()) and set(state("acd").values()) == {(10, False)})
    print("PASS" if results[-1] else "FAIL", "- a first reading after waiting is not history", state("acd"), found, flush=True)
    # D is connected again while it still holds what everyone knows, and then goes on there or here.
    for site in "da":
        items.update(fresh("abcd"))
        sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
        session = quick("a")
        played("d", items["d"], 0, 6)
        rounds("a", "c", "a")
        sync("a", "Jellyfin/Disconnect", Server="D", Session=session)
        quick("a")
        rounds("a", "c", "a")
        played(site, items[site], 6, 10)
        rounds("a", "c", "a")
        found = {s: len(disputed(s, items[s])) for s in "ac"}
        results.append(not any(found.values()) and set(state("acd").values()) == {(10, False)})
        print("PASS" if results[-1] else "FAIL", "- D connected again goes on from", site, state("acd"), found, flush=True)
    # D is marked after one connection closes, and something is played on C before it reads D.
    items.update(fresh("abcd"))
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    session = quick("a")
    quick("c")
    played("d", items["d"], 0, 6)
    rounds("a", "c", "a")
    sync("a", "Jellyfin/Disconnect", Server="D", Session=session)
    call("d", "/UserPlayedItems/" + items["d"], "POST", {})
    played("c", items["c"], 6, 9)
    rounds("c", "c", "a", "c")
    results.append(state("d")["d"] == (0, True) and state("c")["c"] == (9, False) and len(disputed("c", items["c"])) == 1)
    print("PASS" if results[-1] else "FAIL", "- a mark in D is not dropped without asking", state("acd"), len(disputed("c", items["c"])), flush=True)
    # A never shared what D holds. C has something newer that goes less far.
    items.update(fresh("abcd"))
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    session = quick("a", receive=0)
    quick("c")
    played("d", items["d"], 0, 30)
    played("c", items["c"], 0, 6)
    rounds("a", "c")
    sync("a", "Jellyfin/Disconnect", Server="D", Session=session)
    rounds("c", "c", "a", "c")
    results.append(state("d")["d"] == (30, False) and state("c")["c"] == (6, False) and len(disputed("c", items["c"])) == 1)
    print("PASS" if results[-1] else "FAIL", "- progress in D is not taken back without asking", state("acd"), len(disputed("c", items["c"])), flush=True)
    # A paused link exchanges nothing, so nobody has to wait.
    items.update(fresh("abcd"))
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    quick("a")
    quick("c")
    assert errors() == [None, "Elsewhere"], errors()
    sync("a", "Rules", Id=status("a")["Links"][0]["Id"], Rules=dict(Send=0, Receive=0, Relay=True, Forward=True))
    rounds("c", "a", "c")
    results.append(errors() == [None, None])
    print("PASS" if results[-1] else "FAIL", "- a paused link makes nobody wait", errors(), flush=True)
    # C is retired from A but keeps B, and comes back further on. A had shared its history with another server.
    items.update(fresh("abcd"))
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    quick("c", send=0, receive=0)
    quick("a", send=0)
    played("c", items["c"], 0, 5)
    rounds("a")
    sync("a", "Unlink", Id=status("a")["Links"][0]["Id"])
    sync("b", "Confirm", Id=preview("a", "b", "Merge")["Id"])
    played("c", items["c"], 5, 8)
    sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    rounds("a", "b", "c", "a")
    found = {s: len(disputed(s, items[s])) for s in "abc"}
    results.append(not any(found.values()) and set(state("abc").values()) == {(8, False)})
    print("PASS" if results[-1] else "FAIL", "- a retired server comes back further on", state("abc"), found, flush=True)
    assert all(results)
    reset()


def waiting_lab(step):
    """C waits for A to leave D. B is linked to C, has nothing to do with D, and does not answer when A leaves."""
    if step == "waiting":
        items = fresh("abcd")
        sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
        sync("b", "Confirm", Id=preview("c", "b", "Merge")["Id"])
        quick("a")
        quick("c")
        played("d", items["d"], 0, 6)
        for s in "aca":
            sync(s, "Now")
        assert status("c")["Jellyfin"]["Links"][0].get("Error") == "Elsewhere", status("c")["Jellyfin"]["Links"]
        return
    login()
    plain_login()
    items = {s: film(s)["Id"] for s in "acd"}
    def now(*order):
        for s in order:
            sync(s, "Now", expect=(200, 204, 409))
    now("c")
    before = status("c")
    assert "B" in before["Offline"] and before["Jellyfin"]["Links"][0].get("Error") == "Elsewhere", (before["Offline"], before["Jellyfin"]["Links"])
    sync("a", "Jellyfin/Disconnect", Server="D", Session=status("a")["Jellyfin"]["Links"][0]["Session"])
    played("d", items["d"], 6, 10)
    now("c", "c", "a", "c")
    after = status("c")
    assert "B" in after["Offline"] and not after["Jellyfin"]["Links"][0].get("Error"), (after["Offline"], after["Jellyfin"]["Links"])
    assert all(progress(s, items[s]) == (6000000000, False) for s in "acd"), {s: progress(s, items[s]) for s in "acd"}
    assert not disputed("c", items["c"]) and not disputed("a", items["a"])
    print("PASS - a server that has nothing to do with D does not keep the other connection waiting", flush=True)


def deleted_lab():
    """What is seen on C and deleted there before anyone asks still reaches A, unless C keeps some library for itself."""
    items = fresh("ac")
    folders = {f["Name"]: f["Id"] for f in status("c")["Folders"]}
    file = next(Path("/replace").glob("Versions*/*.mp4"))
    hidden = file.with_suffix(".off")
    link = preview("a", "c", "Merge")["Id"]
    sync("c", "Confirm", Id=link)
    def rules(site, **changes):
        sync(site, "Rules", Id=link, Rules=dict(dict(Send=15, Receive=15, Relay=True, Forward=True, Exclude=[], Services=0), **changes))
    played("c", items["c"], 0, 20)
    sync("a", "Now")
    assert progress("a", items["a"]) == (12000000000, False), progress("a", items["a"])
    rules("a", Receive=0)
    call("c", "/UserPlayedItems/" + items["c"], "POST", {})
    file.rename(hidden)
    try:
        scan(lambda found: not found)
        rules("c", Exclude=[next(i for name, i in folders.items() if name != "Local")])
        rules("a")
        sync("a", "Now")
        assert progress("a", items["a"]) == (12000000000, False), "a deleted title is offered although some library is excluded"
        rules("c")
        sync("a", "Now")
        assert progress("a", items["a"]) == (0, True), ("what was seen before deleting it is lost", progress("a", items["a"]))
    finally:
        hidden.rename(file)
        scan(lambda found: found == [items["c"]])
    for site in "caca":
        sync(site, "Now")
    assert progress("a", items["a"]) == (0, True) and not disputed("a", items["a"]) and not disputed("c", items["c"])
    print("PASS - what was seen before deleting the file is shared", flush=True)
    # It was already deleted when C excluded a library, so C doubts about it until it looks at its libraries again without
    # the exclusion, which it does every 30 seconds.
    reset()
    time.sleep(32)
    # C knows in which library it was when the exclusion came before.
    for name, i in folders.items():
        items = fresh("ac")
        link = preview("a", "c", "Merge")["Id"]
        sync("c", "Confirm", Id=link)
        rules("c", Exclude=[i])
        sync("a", "Now")
        call("c", "/UserPlayedItems/" + items["c"], "POST", {})
        file.rename(hidden)
        try:
            scan(lambda found: not found)
            sync("a", "Now")
            assert progress("a", items["a"]) == (0, name != "Local"), (name, progress("a", items["a"]))
        finally:
            hidden.rename(file)
            scan(lambda found: found == [items["c"]])
    reset()
    print("PASS - what was deleted from an excluded library is not shared, and the rest is", flush=True)


def relinked_lab():
    """A and C know the same playback from D before they are linked, and are linked again later."""
    items = fresh("acd")
    def agree(minutes, *order):
        for site in order:
            sync(site, "Now")
        seen = {s: progress(s, items[s]) for s in "acd"}
        assert set(seen.values()) == {(minutes * 600000000, False) if minutes else (0, True)}, (minutes, seen)
        assert not disputed("a", items["a"]) and not disputed("c", items["c"]), (minutes, status("a")["Conflicts"], status("c")["Conflicts"])
    def link():
        sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
    quick("a")
    played("a", items["a"], 0, 20)
    sync("a", "Now")
    quick("c")
    agree(20, "c", "a")
    link()
    agree(20, "a", "c", "a", "c")
    played("c", items["c"], 20, 30)
    agree(30, "a", "c", "a", "c")
    sync("a", "Unlink", Id=status("a")["Links"][0]["Id"])
    agree(30, "a", "c", "a", "c")
    played("a", items["a"], 30, 35)
    agree(35, "a", "c", "a")
    link()
    agree(35, "a", "c", "a", "c")
    played("d", items["d"], 35, 40)
    agree(40, "a", "c", "a", "c")
    call("c", "/UserPlayedItems/" + items["c"], "POST", {})
    agree(0, "a", "c", "a", "c")
    reset()
    print("PASS - linking again asks nothing about what both already had", flush=True)


def replaced_lab():
    """C is retired and B replaces it. What A received from C must reach B, whatever else A is connected to."""
    for other in (True, False):
        items = fresh("abcd")
        if other:
            quick("a", send=0)
        sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
        call("c", "/UserPlayedItems/" + items["c"], "POST", {})
        sync("a", "Now")
        assert progress("a", items["a"])[1] and not progress("b", items["b"])[1]
        sync("a", "Unlink", Id=status("a")["Links"][0]["Id"])
        if other:
            private = preview("a", "b", "Merge", Rules=dict(Send=15, Receive=15, Relay=False, Forward=True))
            assert not any(row["Changes"] for row in private["Counts"]), private["Counts"]
            sync("b", "Unlink", Id=private["Id"])
        draft = preview("a", "b", "Merge")
        assert any(row["Changes"] for row in draft["Counts"]), (other, draft["Counts"])
        sync("b", "Confirm", Id=draft["Id"])
        sync("b", "Now")
        assert progress("a", items["a"])[1] and progress("b", items["b"])[1], (other, progress("b", items["b"]))
        assert not disputed("a", items["a"]) and not disputed("b", items["b"])
        # Linking C again brings nothing to choose.
        sync("c", "Confirm", Id=preview("a", "c", "Merge")["Id"])
        for site in "acb":
            sync(site, "Now")
        assert not any(disputed(site, items[site]) for site in "abc")
    reset()
    print("PASS - a new server receives what came from the one it replaces", flush=True)


def anime_lab():
    assert Path("/mock/cert.pem").is_file()
    import secrets
    unique = secrets.token_hex(4)
    episode, edition, double = {}, {}, {}
    for site in 'abc':
        use(site)
        admin = api("/Users/AuthenticateByName","POST",dict(Username="LabAdmin", Pw=password),auth=fixture["client"])["AccessToken"]
        name = "Episode-"+site+"-"+unique
        api("/Users/New","POST",dict(Name=name,Password=password),admin)
        auth = fixture["client"].replace("demo","episode-"+name)
        tokens[site] = api("/Users/AuthenticateByName","POST",dict(Username=name,Pw=password),auth=auth)["AccessToken"]
        if site == 'b':continue
        folders = api("/Library/VirtualFolders",token=admin)
        for folder,kind,path,types in [('Shows','tvshows','/anime',['Series','Season','Episode']),
                                      ('Variants','movies','/editions',['Movie'])]:
            if any(f['Name']==folder for f in folders):continue
            query=urllib.parse.urlencode(dict(name=folder,collectionType=kind,refreshLibrary='false',paths=path))
            api("/Library/VirtualFolders?"+query,"POST",{"LibraryOptions":{"EnableRealtimeMonitor":False,
                "EnableInternetProviders":False,"TypeOptions":[{"Type":t,"MetadataFetchers":[],"ImageFetchers":[]} for t in types]}},admin)
        api("/Library/Refresh","POST",token=admin)
        for _ in range(90):
            episodes = call(site,"/Items?recursive=true&includeItemTypes=Episode&fields=ProviderIds")["Items"]
            films = call(site,"/Items?recursive=true&includeItemTypes=Movie&searchTerm=Edition&fields=ProviderIds")["Items"]
            if len(episodes) == 2 and films and all(i.get("RunTimeTicks") for i in [*episodes,films[0]]):break
            time.sleep(1)
        assert len(episodes) == 2 and films, (site,len(episodes),len(films))
        episodes.sort(key=lambda e: e["IndexNumber"])
        assert (episodes[1]["IndexNumber"],episodes[1]["IndexNumberEnd"]) == (2,3), episodes[1]
        assert films[0]['ProviderIds']['Tmdb']=='86123'
        episode[site],double[site],edition[site] = episodes[0]["Id"],episodes[1]["Id"],films[0]["Id"]
        series = '/Items/'+episodes[0]["SeriesId"]
        profile = api(series,token=admin)
        if not {"AniList","Mal"} <= set(profile["ProviderIds"]):
            profile["ProviderIds"].update(AniList="222", Mal="52")
            api(series,"POST",profile,admin)
        assert api(series,token=admin)["ProviderIds"].get("Mal")=="52"
    def post(site,operation,provider,**options):
        if operation in ("Settings","Disconnect","Import"):
            options["Session"] = next(c["Session"] for c in status(site)["Services"]["Connections"] if c["Provider"]==provider)
        return sync(site,"Services/"+operation,Provider=provider,**options)
    for svc in ("ani","mal"):
        Path("/tmp/"+svc+"-write").unlink(missing_ok=True)
    post("c","Connect",2,Token="lab-ani-token")
    ticket = post("c","Start",4)
    state = urllib.parse.parse_qs(urllib.parse.urlsplit(ticket["Url"]).query)["state"][0]
    post("c","Connect",4,Token="http://localhost:8765/callback?code=lab-code&state="+state)
    imported = post("c","Import",4,Kind="Watched",Page=1)
    assert imported["Matched"] == 1 and imported["Received"] == 1, imported
    assert not call("c","/Items/"+episode["c"])["UserData"]["Played"]
    print("PASS - batched MyAnimeList episode import found the visible episode for review", flush=True)
    for provider in [2,4]:post("c","Settings",provider,Mask=4,IncludeLinked=True,Minutes=0)
    rules=dict(Services=6,Availability=True)
    for left,right in [('a','b'),('b','c')]:
        plan = preview(left, right, "Merge", Rules=rules)
        sync(right,"Confirm",Id=plan["Id"])
    sync("a","Now")
    assert "Routes" not in status("a")["Services"]
    with agent("b", Availability=True) as lookup:
        show = dict(Type="Series",ProviderIds={"Tvdb":"77521"},Seasons=[1])
        catalog = lookup("Availability", show)
        assert catalog["Status"] == "AvailableElsewhere", catalog
        for server in ("A","C"):
            assert sites(catalog)[server]["Seasons"] == [{"Season":1,"Episodes":[1,2,3]}], catalog
        assert lookup("Availability", dict(show,Seasons=[2]))["Status"] == "NotFound"
        print("PASS - TVDB series lookup returns only the authorized seasons and actual episodes", flush=True)
    def set_item(item,played):
        call("a","/UserItems/"+item+"/UserData","POST",dict(ItemId=item,PlaybackPositionTicks=0 if played else 18000000000,Played=played))
    set_item(edition["a"],False)
    set_item(episode["a"],False)
    outcome=sync("c","Now")
    assert outcome["Ambiguous"]==1 and outcome["Changes"]==1, outcome
    assert call("c","/Items/"+edition["c"])["UserData"]["PlaybackPositionTicks"]==0
    assert call("c","/Items/"+episode["c"])["UserData"]["PlaybackPositionTicks"]==18000000000
    set_item(episode["a"],True)
    for site in "cbacac":sync(site,"Now")
    assert call("c","/Items/"+episode["c"])["UserData"]["Played"]
    assert all(r["Confirmed"]==1 for r in status("c")["Services"]["Connections"] if r["Provider"] in (2,4))
    for svc in ("ani","mal"):
        assert Path("/tmp/"+svc+"-write").read_text().splitlines()==["1"]
    set_item(double["a"],True)
    for site in "cbacac":sync(site,"Now")
    assert call("c","/Items/"+double["c"])["UserData"]["Played"]
    for svc in ("ani","mal"):
        assert Path("/tmp/"+svc+"-write").read_text().splitlines()==["1","3"]
    print("PASS - a file with two episodes sends the last one to AniList and MAL", flush=True)
    for provider in [2,4]:post("c","Disconnect",provider)
    for site in "ac":
        sync(site,"Unlink",Id=status(site)["Links"][0]["Id"])
    print("PASS - blocked wrong edition, episode pause and completion, one write each to local AniList and MAL")


def lists_lab():
    """Seasons and second viewings, with what a real server says while something is played."""
    assert Path("/mock/cert.pem").is_file()
    import secrets
    use('c')
    admin = api("/Users/AuthenticateByName","POST",dict(Username="LabAdmin", Pw=password),auth=fixture["client"])["AccessToken"]
    task = next(t for t in api("/ScheduledTasks",token=admin) if t["Key"] == "PersonalAIAnimeLists")
    assert task["LastExecutionResult"]["Status"] == "Failed", "there is no Internet here"
    name = "Lists-"+secrets.token_hex(4)
    api("/Users/New","POST",dict(Name=name,Password=password),admin)
    tokens['c'] = api("/Users/AuthenticateByName","POST",dict(Username=name,Pw=password),auth=fixture["client"].replace("demo","lists-"+name))["AccessToken"]
    if not any(f['Name']=='Lists' for f in api("/Library/VirtualFolders",token=admin)):
        query = urllib.parse.urlencode(dict(name='Lists',collectionType='tvshows',refreshLibrary='false',paths='/lists'))
        api("/Library/VirtualFolders?"+query,"POST",{"LibraryOptions":{"EnableRealtimeMonitor":False,"EnableInternetProviders":False,
            "TypeOptions":[{"Type":t,"MetadataFetchers":[],"ImageFetchers":[]} for t in ('Series','Season','Episode')]}},admin)
        api("/Library/Refresh","POST",token=admin)
    for _ in range(240):
        items = [e for e in call('c',"/Items?recursive=true&includeItemTypes=Episode&fields=ProviderIds")["Items"] if e.get("SeriesName", "").startswith("Seasons")]
        if len(items) == 3 and all(e.get(k) for e in items for k in ("RunTimeTicks", "ParentIndexNumber", "IndexNumber")): break
        time.sleep(1)
    episodes = {(e["ParentIndexNumber"],e["IndexNumber"]):e["Id"] for e in items}
    assert set(episodes) == {(2,1),(2,2),(3,1)}, episodes
    lists = Path('/tmp/ani-lists.json')
    lists.write_text(json.dumps({"333":dict(episodes=2,progress=2,status="COMPLETED",repeat=0),"444":dict(episodes=12,progress=0,status=None,repeat=0)}))
    entry = lambda n: (lambda e: (e["status"],e["progress"],e["repeat"]))(json.loads(lists.read_text())[str(n)])

    def play(which, *minutes):
        item = episodes[which]
        body = dict(ItemId=item, MediaSourceId=item, PlaySessionId=secrets.token_hex(8), CanSeek=True)
        call('c',"/Sessions/Playing","POST",dict(body,PositionTicks=0))
        for at in minutes: call('c',"/Sessions/Playing/Progress","POST",dict(body,PositionTicks=at*600000000))
        call('c',"/Sessions/Playing/Stopped","POST",dict(body,PositionTicks=99*600000000))
        for _ in range(40):
            if call('c',"/Items/"+item)["UserData"]["Played"]: break
            time.sleep(.25)
        assert call('c',"/Items/"+item)["UserData"]["Played"]

    def service(action, expect=(200,204), **values):
        connected = status('c')["Services"]["Connections"]
        return sync('c',"Services/"+action,expect,Provider=2,**(dict(Session=connected[0]["Session"]) if connected else {}),**values)

    def again():
        sync('c',"Now")
        return status('c')["Services"]["Connections"][0]["Again"]

    # Watched before there was an account to send it to.
    for n in (1,2): call('c',"/UserPlayedItems/"+episodes[2,n],"POST")
    service("Connect",Token="lab-ani-token")
    service("Settings",Mask=5,Minutes=0)
    play((3,1),10,60,95)
    assert again() == [] and entry(444) == ("CURRENT",1,0), entry(444)
    print("PASS - the first episode of a third season goes to the entry of that season", flush=True)
    play((2,1),5)
    assert again() == [], "seeking to the end is not watching it"
    play((2,1),5,40,60,80)
    asked = again()
    assert asked == [dict(Entry=333,Title="Season")] and entry(333) == ("COMPLETED",2,0), (asked, entry(333))
    service("Again",(409,),Entry=444,Yes=True)
    service("Again",Entry=333,Yes=True)
    assert again() == [] and entry(333) == ("REPEATING",1,0), entry(333)
    play((2,2),5,40,60,80)
    assert again() == [] and entry(333) == ("COMPLETED",2,1), entry(333)
    print("PASS - a second viewing is asked about once, begins, ends and counts one more", flush=True)
    found = {t["Season"]:t for t in service("Titles")}
    assert [e["Id"] for e in found[3]["Entries"]] == [444], found
    service("Match",(404,),Item=episodes[3,1],Entry=333,Start=3)
    service("Match",Item=episodes[3,1],Entry=333)
    assert {t["Season"]:t for t in service("Titles")}[3]["Fixes"][0]["Entry"] == 333
    service("Unmatch",Item=episodes[3,1])
    lists.write_text(json.dumps({"333":dict(episodes=2,progress=2,status="COMPLETED",repeat=1),"444":dict(episodes=12,progress=1,status="CURRENT",repeat=0)}))
    service("Disconnect")
    print("PASS - entries are listed and corrected through the real controller", flush=True)


def activation(step):
    login()
    folder = Path("/faults/a/AI/Sync/Peer")
    assert Path("/mock/cert.pem").is_file()
    folder.mkdir(parents=True,exist_ok=True)
    if step == "activation":
        reset()
        plan = preview("a","b","Merge")
        for op in ("Activate","Linked"):
            (folder/op).touch()
        sync("b","Confirm",(409,),Id=plan["Id"])
        assert len(status("a")["Links"]) == 1 and not status("b")["Links"]
        sync("a","Now",expect=(200,409))
        assert len(status("a")["Links"]) == 1, "peer discarded committed link after a lost response"
        assert status("b")["Activating"][0]["Id"] == plan["Id"]
    else:
        for op in ("Activate","Linked"):
            (folder/op).unlink(missing_ok=True)
        sync("b","Now")
        assert len(status("a")["Links"]) == len(status("b")["Links"]) == 1
        assert not status("b")["Activating"] and status("b")["Pending"] == 1
        assert not status("b2")["Links"] and not status("b2")["Activating"]
        reset()
    print("PASS - lost activation reply",step,flush=True)


def outage(step):
    """Run each step from a separate process while the lab disconnects B's WAN gateway."""
    if step == "slow_c":
        from concurrent.futures import ThreadPoolExecutor
        use("a")
        tokens["a"] = api("/Users/AuthenticateByName","POST",dict(Username="Testa",Pw=password),auth=fixture["client"])["AccessToken"]
        start = time.monotonic()
        # A manual refresh can overlap the periodic one during an outage.
        with ThreadPoolExecutor(2) as pool:
            list(pool.map(lambda _: sync("a", "Now"), range(2)))
        elapsed = time.monotonic() - start
        assert elapsed < 14 and status("a")["Offline"] == ["C"], (elapsed, status("a")["Offline"])
        print(f"PASS - two concurrent refreshes, stalled C, healthy B, partial results at A after {elapsed:.1f}s", flush=True)
        return
    if step == "stalled":
        use("a")
        tokens["a"] = api("/Users/AuthenticateByName","POST",dict(Username="Testa",Pw=password),auth=fixture["client"])["AccessToken"]
        assert [l["Peer"] for l in status("a")["Links"]] == ["C","B"]
        # C takes the whole budget of the first refresh. The next one asks B before.
        for _ in range(2): sync("a", "Now")
        assert status("a")["Offline"] == ["C"], status("a")["Offline"]
        print("PASS - a stalled server does not block the next one", flush=True)
        return
    if step == "stalled_choice":
        for site in "ac":
            use(site)
            tokens[site] = api("/Users/AuthenticateByName","POST",dict(Username="Test"+site,Pw=password),auth=fixture["client"])["AccessToken"]
            movies[site] = [film(site,"67890")]
        update("c", 22200000000)
        update("a", 21100000000)
        for _ in range(2): sync("a", "Now")
        assert status("a")["Offline"] == ["B"], status("a")["Offline"]
        conflict, = status("a")["Conflicts"]
        chosen, = [o for o in conflict["Options"] if o["Position"] == 22200000000]
        sync("a", "Resolve", Item=conflict["Item"], Choice=chosen["Id"], Version=conflict["Version"])
        assert read("a")["PlaybackPositionTicks"] == 22200000000 and not status("a")["Conflicts"]
        print("PASS - a conflict is resolved while another server does not answer", flush=True)
        # The next step freezes C, which has the other option.
        update("c", 23300000000)
        update("a", 21500000000)
        for _ in range(2): sync("a", "Now")
        conflict, = status("a")["Conflicts"]
        assert sorted(o["Position"] for o in conflict["Options"]) == [21500000000, 23300000000], conflict
        return
    if step == "stalled_conflict":
        use("a")
        tokens["a"] = api("/Users/AuthenticateByName","POST",dict(Username="Testa",Pw=password),auth=fixture["client"])["AccessToken"]
        movies["a"] = [film("a","67890")]
        for _ in range(2): sync("a", "Now")
        assert status("a")["Offline"] == ["C"], status("a")["Offline"]
        conflict, = status("a")["Conflicts"]
        assert read("a")["PlaybackPositionTicks"] == 21500000000
        chosen, = [o for o in conflict["Options"] if o["Position"] == 23300000000]
        sync("a", "Resolve", Item=conflict["Item"], Choice=chosen["Id"], Version=conflict["Version"])
        assert read("a")["PlaybackPositionTicks"] == 23300000000 and not status("a")["Conflicts"]
        sync("a", "Now")
        assert read("a")["PlaybackPositionTicks"] == 23300000000 and not status("a")["Conflicts"], status("a")["Conflicts"]
        print("PASS - a conflict stays while the server with the other option does not answer, and can be resolved", flush=True)
        return
    login()
    if step == "stalled_prepare":
        reset()
        for right in ("c", "b"): sync(right, "Confirm", Id=preview("a", right, "Merge")["Id"])
        return
    if step == "prepare":
        reset()
        for left, right in (("a", "b"), ("b", "c")):
            plan = preview(left, right, "Merge")
            sync(right, "Confirm", Id=plan["Id"])
        assert read("c")["PlaybackPositionTicks"] == 28520000000
    elif step == "clear_prepare":
        reset()
        for left, right in (("a", "b"), ("b", "c")):
            plan = preview(left, right, "Merge", Rules=dict(Clears=True))
            sync(right, "Confirm", Id=plan["Id"])
        item = movies["a"][0]["Id"]

        def restart():
            body = dict(ItemId=item, MediaSourceId=item, PlaySessionId="again", CanSeek=True)
            for part, ticks in (("", 0), ("/Progress", 60000000), ("/Stopped", 60000000)):
                call("a", "/Sessions/Playing" + part, "POST", dict(body, PositionTicks=ticks))
            for _ in range(2):
                call("a", "/UserItems/" + item + "/UserData", "POST", {"ItemId": item, "IsFavorite": False})
            sync("c", "Now")

        update("a", 20520000000)
        sync("c", "Now")
        assert read("c")["PlaybackPositionTicks"] == 20520000000, read("c")
        restart()
        assert (read("a")["PlaybackPositionTicks"], read("c")["PlaybackPositionTicks"]) == (0, 20520000000), (read("a"), read("c"))
        update("c", 22520000000)
        sync("a", "Now")
        assert read("a")["PlaybackPositionTicks"] == 22520000000 and not status("a")["Conflicts"], (read("a"), status("a")["Conflicts"])
        print("PASS - progress made elsewhere after a restart is not a conflict", flush=True)
        restart()
        call("a", "/UserPlayedItems/" + item, "DELETE")
        sync("c", "Now")
        assert not read("c")["PlaybackPositionTicks"], read("c")
        print("PASS - only removing the mark clears a film restarted for a moment", flush=True)
        update("a", 0, True)
        sync("c", "Now")
        assert read("c")["Played"]
        restart()
        assert read("a")["Played"] and read("c")["Played"] and not status("c")["Conflicts"]
        print("PASS - starting a watched film again and editing its data keep the mark everywhere", flush=True)
    elif step == "availability":
        availability_lab()
    elif step == "clear_offline":
        update("a", 0)
        sync("c", "Now")
        assert read("c")["Played"] and status("c")["Offline"] == ["B"]
    elif step == "clear_back":
        for site in "acac":
            sync(site, "Now")
        assert not read("a")["Played"] and not read("c")["Played"]
        assert not read("c")["PlaybackPositionTicks"] and not status("c")["Conflicts"]
        update("c", 18500000000)
        sync("a","Now")
        assert read("a")["PlaybackPositionTicks"] == 18500000000
    elif step == "c_offline":
        for site in ("a","b","c"):
            for link in status(site)["Links"]:
                sync(site, "Rules", Id=link["Id"], Rules=dict(Availability=True))
        with agent("a", Availability=True, SendRequests=True) as lookup:
            absent = dict(Type="Movie",ProviderIds={"Tmdb":"86754"})
            result = lookup("Availability", absent)
            assert result["Status"] == "AvailabilityUnknown" and sites(result)["C"]["Status"] == "Unknown", result
            held = lookup("Requests/Send", absent)
            assert held["Status"] == "AvailabilityUnknown" and held["Item"]["Status"] == "Pending"
            call("a","/AI/Requests/"+held["Item"]["Id"]+"/Reject","POST",{})
            assert all("86754" not in row for row in Path("/tmp/availability-posts").read_text().splitlines())
            print("PASS - offline C is unknown and cannot trigger an automatic Seerr submission", flush=True)
        update("a",31500000000)
        sync("b","Now")
        assert status("b")["Offline"] == ["C"] and status("b")["Pending"] == 1
        assert read("c")["PlaybackPositionTicks"] == 28520000000
    elif step == "c_back":
        sync("c","Now")
        assert read("c")["PlaybackPositionTicks"] == 31500000000 and not status("c")["Offline"]
        assert len(status("b")["Links"]) == 2 and not status("b2")["Links"]
    elif step == "later":
        assert not movies["b"] and status("b")["Pending"] == 1
        # Bypass the test client's polite retry to exercise the actual HTTP throttle.
        use("a")
        endpoint = api.__globals__["BASE"] + "/AI/Sync/"
        headers = {"Authorization": 'MediaBrowser Token="' + tokens["a"] + '"', "Content-Type":"application/json"}
        codes = []
        for _ in range(6):
            try:
                with urllib.request.urlopen(urllib.request.Request(endpoint+"Now", data=b'{}', headers=headers),timeout=15) as result:
                    codes.append(result.status)
            except urllib.error.HTTPError as error:
                assert error.code == 429 and error.headers.get("Retry-After") == "3"
                codes.append(error.code)
        assert 429 in codes and 200 in codes, codes
        peer = {"X-Sync-Peer":"B", "X-Sync-Session":"0"*32, "Content-Type":"application/json"}
        for payload, expected in ((b'{}',428), (b' '*9000,413)):
            try:
                urllib.request.urlopen(urllib.request.Request(endpoint+"Peer/Read",data=payload,headers=peer),timeout=5)
                raise AssertionError("invalid control packet accepted")
            except urllib.error.HTTPError as error:
                assert error.code == expected, error.code
                if expected == 428: peer["X-Sync-Session"] = error.headers["X-Sync-Session"]
        print("PASS - manual rate limit and small peer control body limit", flush=True)
        for operation, expected in (("Plan",401), ("Compare",401), ("Activate",401), ("Plan",401), ("Compare",401)):
            try:
                urllib.request.urlopen(urllib.request.Request(endpoint+"Peer/"+operation,data=b'{}',headers=peer),timeout=5)
                raise AssertionError("invalid peer packet accepted")
            except urllib.error.HTTPError as error:
                assert error.code == expected, (operation, error.code)
        print("PASS - large operations without the shared key are rejected and do not use up the peer's turns", flush=True)
        use("b")
        admin = api("/Users/AuthenticateByName","POST",dict(Username="LabAdmin", Pw=password),auth=fixture["client"])["AccessToken"]
        query = urllib.parse.urlencode(dict(name="Late",collectionType="movies",refreshLibrary="false",paths="/later"))
        api("/Library/VirtualFolders?"+query,"POST",{"LibraryOptions":{"EnableInternetProviders":False,
            "EnableRealtimeMonitor":False,"TypeOptions":[{"Type":"Movie","MetadataFetchers":[],"ImageFetchers":[]}]}},admin)
        api("/Library/Refresh","POST",token=admin)
        for _ in range(60):
            entries = api("/Items?recursive=true&includeItemTypes=Movie&fields=ProviderIds",token=tokens["b"])["Items"]
            if any(row.get("ProviderIds",{}).get("Tmdb")=="67890" and row.get("RunTimeTicks") for row in entries): break
            time.sleep(1)
        login()
        sync("b","Now")
        assert read("b")["PlaybackPositionTicks"] == 31500000000 and status("b")["Pending"] == 0
        assert read("b2")["PlaybackPositionTicks"] == 0 and not status("b2")["Links"]
    elif step == "offline":
        update("a", 30200000000)
        sync("c", "Now")
        assert status("c")["Offline"] and read("c")["PlaybackPositionTicks"] == 28520000000
    elif step == "catchup":
        sync("c", "Now")
        assert not status("c")["Offline"] and read("c")["PlaybackPositionTicks"] == 30200000000
        assert len(status("b")["Links"]) == 2 and not status("b2")["Links"]
    elif step == "automatic":
        update("c", 33400000000)
        for _ in range(45):
            if read("a")["PlaybackPositionTicks"] == 33400000000:
                break
            time.sleep(1)
        assert read("a")["PlaybackPositionTicks"] == 33400000000
    elif step == "revoke":
        update("a", 35500000000)
        sync("a", "Unlink", Id=status("a")["Links"][0]["Id"])
        assert not status("a")["Links"]
    elif step == "check_revoked":
        sync("b", "Now", expect=(200,409))
        sync("c", "Now")
        assert read("c")["PlaybackPositionTicks"] == 33400000000
        assert all(link["Peer"] != "A" for link in status("b")["Links"])
    else:
        raise ValueError(step)
    print("PASS - network outage test", step, flush=True)


if __name__ == "__main__":
    if len(sys.argv) == 1:
        run()
    elif sys.argv[1] == "seerr":
        seerr_lab()
    elif sys.argv[1] in ("services", "services_skew"):
        service_lab(sys.argv[1] == "services_skew")
    elif sys.argv[1] == "plain":
        plain_lab()
    elif sys.argv[1] == "shared":
        shared_lab()
    elif sys.argv[1] == "handover":
        handover_lab()
    elif sys.argv[1] == "match":
        match_lab()
    elif sys.argv[1] in ("waiting", "waited"):
        waiting_lab(sys.argv[1])
    elif sys.argv[1] == "replaced":
        replaced_lab()
    elif sys.argv[1] == "deleted":
        deleted_lab()
    elif sys.argv[1] == "relinked":
        relinked_lab()
    elif sys.argv[1] in ("backup", "advance", "damaged", "restored"):
        restore_lab(sys.argv[1])
    elif sys.argv[1] == "provider_order":
        provider_order_lab()
    elif sys.argv[1] == "versions":
        versions_lab()
    elif sys.argv[1] == "anime":
        anime_lab()
    elif sys.argv[1] == "lists":
        lists_lab()
    elif sys.argv[1] in ("activation","recover"):
        activation(sys.argv[1])
    else:
        outage(sys.argv[1])
