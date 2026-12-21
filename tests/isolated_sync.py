"""Runs only against the disposable three-server Personal AI lab on loopback."""
import runpy
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

fixture = runpy.run_path("tests/isolated_server.py")
api = fixture["api"]
password = Path(".work/cluster/fake-password").read_text()
tokens = {}
movies = {}


def use(site):
    api.__globals__["BASE"] = "http://127.0.0.1:" + str(19547 + "abc".index(site[0]))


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
        movies[site] = call(site, "/Items?recursive=true&includeItemTypes=Movie&fields=ProviderIds")["Items"]
        if site in ("a", "c"):
            assert movies[site][0]["ProviderIds"]["Tmdb"] == "67890"
        assert status(site)["Enabled"]


def status(site):
    return call(site, "/AI/Sync")


def sync(site, action, expect=(200, 204), **params):
    return call(site, "/AI/Sync/" + action, "POST", params, expect)


def update(site, position, played=False):
    item = movies[site][0]["Id"]
    call(site, "/UserItems/" + item + "/UserData", "POST", {
        "ItemId": item, "PlaybackPositionTicks": position, "Played": played,
        "PlayCount": 1 if played else 0, "LastPlayedDate": "2026-01-03T00:00:00Z"})


def read(site):
    return call(site, "/Items/" + movies[site][0]["Id"])["UserData"]


def preview(left, right, mode):
    code = sync(left, "Invite", Peer=right.upper(), Mode=mode)["Code"]
    sync(right, "Preview", Peer=left.upper(), Code=code, Mode="Future" if mode == "Merge" else "Merge", expect=(409,))
    result = sync(right, "Preview", Peer=left.upper(), Code=code, Mode=mode)
    sync(right, "Preview", Peer=left.upper(), Code=code, Mode=mode, expect=(409,))
    assert result["Mode"] == mode
    return result


def reset():
    for site in ("a", "b", "c"):
        for item in status(site)["Services"]["Connections"]:
            assert Path("/mock/cert.pem").exists() and item["Name"] in ("TestTrakt", "TestAniList")
            sync(site, "Services/Disconnect", Provider=item["Provider"])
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
    print("PASS - cleartext and legacy transport rejected", flush=True)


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
    print("PASS - auth and administrator allowlist", flush=True)
    ab = preview("a", "b", "Merge")
    assert not status("a")["Links"]
    sync("b", "Confirm", Id=ab["Id"])
    assert status("b")["Pending"] == 1
    bc = preview("b", "c", "Merge")
    print("merge preview", bc["Counts"], flush=True)
    assert next(row for row in bc["Counts"] if row["Server"] == "C")["Changes"] == 1
    assert read("c")["PlaybackPositionTicks"] == 0
    sync("c", "Unlink", Id=bc["Id"])
    sync("c", "Confirm", Id=bc["Id"], expect=(409,))
    assert not status("c")["Links"]
    bc = preview("b", "c", "Merge")
    update("a", 28600000000)
    sync("c", "Confirm", Id=bc["Id"], expect=(409,))
    assert read("c")["PlaybackPositionTicks"] == 0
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


def service_lab():
    login()
    def permissions(site, peer, **changes):
        link = next(l for l in status(site)["Links"] if l["Peer"] == peer.upper())
        rules = dict(Send=15, Receive=15, Relay=True, Forward=True, Exclude=[], Services=0)
        sync(site, "Rules", Id=link["Id"], Rules={**rules, **changes})

    def service(site, action, provider=1, **values):
        return sync(site, "Services/" + action, Provider=provider, **values)

    def writes():
        file = Path("/tmp/writes")
        return file.read_text().splitlines() if file.exists() else []

    assert Path("/mock/cert.pem").exists() and status("c")["Services"]["Trakt"]
    assert status("a")["Folders"] and status("a")["Folders"][0]["Name"] == "Local"
    sample = {"Items":[{"Title":"Synthetic","Year":2026,"Rating":7.5}]}
    proposal = call("c","/AI/Letterboxd/Import","POST",sample)
    assert proposal["Matched"] == 1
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
    permissions("a","b", Exclude=[status("a")["Folders"][0]["Id"]])
    sync("c","Now")
    assert read("c")["PlaybackPositionTicks"] == 28520000000, "excluded source folder"
    permissions("a","b")
    permissions("c","b", Receive=1)
    sync("c","Now")
    assert read("c")["PlaybackPositionTicks"] == 28520000000, "only movies marked watched"
    permissions("c","b", Exclude=[status("c")["Folders"][0]["Id"]])
    sync("c","Now")
    assert read("c")["PlaybackPositionTicks"] == 28520000000, "excluded destination folder"
    permissions("c","b")
    sync("c","Now")
    assert read("c")["PlaybackPositionTicks"] == 28600000000
    print("PASS - direction, both library exclusions, resume and forwarding", flush=True)

    service("c", "Connect", 2, Token="lab-ani-token")
    ticket = service("c","Start")
    assert ticket["UserCode"] == "MOCK" and "Code" not in ticket
    time.sleep(ticket["Interval"] + 0.1)
    assert service("c","Poll")["Connected"]
    assert len(status("c")["Services"]["Connections"]) == 2
    assert "fixture-access" not in str(status("c")) and "lab-ani-token" not in str(status("c"))
    assert not status("b2")["Services"]["Connections"]
    cid = movies["c"][0]["Id"]
    call("c", "/UserItems/" + cid + "/UserData", "POST", {"ItemId":cid,"Rating":4})
    before = read("c").get("Rating")
    proposal = service("c","Import",Kind="Ratings",Page=1)
    assert proposal["Matched"] == 1 and read("c").get("Rating") == before
    batch = "/AI/Imports/"+proposal["Id"]
    service("c","Settings",Mask=0,Exclude=[status("c")["Folders"][0]["Id"]])
    call("c",batch+"/Confirm","POST",{},expect=(409,))
    assert read("c").get("Rating") == before
    service("c","Settings",Mask=0,Exclude=[])
    call("c",batch+"/Confirm","POST",{})
    assert read("c")["Rating"] == 9
    call("c",batch+"/Undo","POST",{})
    assert read("c").get("Rating") == before and read("c")["PlaybackPositionTicks"] == 28600000000
    print("PASS - test OAuth, identity, encrypted session, rating review, confirm, undo", flush=True)

    service("c","Settings",Mask=2,Share=True,Minutes=0)
    sync("a","Now")
    assert not status("a")["Services"]["Routes"], "default isolation"
    for site,peer in [("c","b"),("b","c"),("b","a"),("a","b")]:
        permissions(site,peer,Services=1)
    sync("a","Now")
    route, = status("a")["Services"]["Routes"]
    assert route["Host"]=="C" and route["Provider"]==1 and not status("b2")["Services"]["Routes"]
    service("a","Use",Destination=route["Id"],Mask=2)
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
    assert float(writes()[-1]) == 50 and status("a")["Services"]["Routes"][0]["Confirmed"] == 1
    service("c","Settings",Mask=2,Share=False,Minutes=0)
    update("a", 32000000000)
    sync("c","Now")
    sync("a","Now")
    assert len(writes()) == count+1 and not status("a")["Services"]["Routes"]
    service("a","Use")
    assert service("c","Disconnect")["Revoked"]
    service("c","Disconnect",2)
    assert not status("c")["Services"]["Connections"]
    print("PASS - A via B to C, one provider write, receipt, revocation and no credential transfer", flush=True)


def outage(step):
    """Run each step from a separate process while the lab disconnects B's WAN gateway."""
    login()
    if step == "prepare":
        reset()
        for left, right in (("a", "b"), ("b", "c")):
            plan = preview(left, right, "Merge")
            sync(right, "Confirm", Id=plan["Id"])
        assert read("c")["PlaybackPositionTicks"] == 28520000000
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
    elif sys.argv[1] == "services":
        service_lab()
    else:
        outage(sys.argv[1])
