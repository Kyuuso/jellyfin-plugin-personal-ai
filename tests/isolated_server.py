"""Exercise a disposable loopback Jellyfin 12.4 instance. Never target a real server."""
import base64
import json
import secrets
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path

BASE = "http://127.0.0.1:19546"
STATE = Path(".work/test-password")
if not STATE.exists():
    STATE.write_text(secrets.token_urlsafe(18))
password = STATE.read_text()
client = 'MediaBrowser Client="Test", Device="Test", DeviceId="demo", Version="1"'
checks = 0


def api(path, method="GET", body=None, token=None, key=None, expect=(200, 204), auth=None, link=None):
    global checks
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = f'MediaBrowser Token="{token}"'
    if auth:
        headers["Authorization"] = auth
    if key:
        headers["X-AI-Key"] = key
    if link:
        headers["X-Wrapped-Link"] = link
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(BASE + path, data=data, method=method, headers=headers)
    try:
        response = urllib.request.urlopen(req, timeout=20)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        payload = response.read()
        if response.status not in expect:
            raise AssertionError(f"{method} {path.split('?')[0]} returned {response.status}, expected {expect}")
        if path.startswith("/AI/") and response.status == 200:
            assert "no-store" in response.headers.get("Cache-Control", "")
        checks += 1
        return json.loads(payload) if payload and "json" in response.headers.get("Content-Type","") else payload


def login(name):
    auth = client.replace("demo", "demo-" + name)
    result = api("/Users/AuthenticateByName", "POST", {"Username": name, "Pw": password}, auth=auth)
    return result["User"]["Id"], result["AccessToken"]


def run():
    info = api("/System/Info/Public")
    assert info["Version"] == "12.4.0"
    assert b"../AI/profile.js" in api("/web/index.html")
    assert b"personalAIProfile" in api("/AI/profile.js")
    assert b"AllRatings" in api("/AI/profile.js")
    assert b"WriteRatings" in api("/AI/profile.js") and b"Confirmar cambios" in api("/AI/profile.js")
    if not info["StartupWizardCompleted"]:
        api("/Startup/Configuration", "POST", {"ServerName": "PersonalAI-Test", "UICulture": "es",
            "MetadataCountryCode": "ES", "PreferredMetadataLanguage": "es"})
        api("/Startup/User")
        api("/Startup/User", "POST", {"Name": "LocalAdmin", "Password": password})
        api("/Startup/Complete", "POST")
    else:
        assert info["ServerName"] == "PersonalAI-Test", "Refusing to modify any other instance"
    admin_id, admin = login("LocalAdmin")
    if "Demo" not in [u["Name"] for u in api("/Users", token=admin)]:
        api("/Users/New", "POST", {"Name": "Demo", "Password": password}, admin)
    uid, token = login("Demo")
    assert uid != admin_id
    folders = api("/Library/VirtualFolders", token=admin)
    for name in ("Visible", "Private"):
        if name not in [f["Name"] for f in folders]:
            query = urllib.parse.urlencode(dict(name=name, collectionType="movies", refreshLibrary="false",
                                               paths="/media/" + name))
            api("/Library/VirtualFolders?" + query, "POST", {"LibraryOptions": {
                "EnableInternetProviders": False, "EnableRealtimeMonitor": False,
                "TypeOptions": [{"Type":"Movie","MetadataFetchers":[],"ImageFetchers":[]}] }}, admin)
    folders = api("/Library/VirtualFolders", token=admin)
    visible = next(f["ItemId"] for f in folders if f["Name"] == "Visible")
    policy = api("/Users/" + uid, token=admin)["Policy"]
    policy.update(EnableAllFolders=False, EnabledFolders=[visible], EnableAllDevices=True)
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    api("/Library/Refresh", "POST", token=admin)
    for _ in range(45):
        movies = api("/Items?recursive=true&includeItemTypes=Movie", token=admin)["Items"]
        if len(movies) == 2:
            break
        time.sleep(1)
    assert len(movies) == 2, "test fixtures missing"
    allowed = api("/Items?recursive=true&includeItemTypes=Movie", token=token)["Items"]
    assert len(allowed) == 1 and allowed[0]["Name"] == "Example", "library baseline"
    movie = allowed[0]["Id"]
    for entry in api("/AI/Keys", token=token):
        api("/AI/Keys/" + entry["Id"], "DELETE", token=token)
    progress = api("/AI/Keys", "POST", {"Name":"Resume", "Permissions":{"Progress":True}}, token)
    api("/UserItems/" + movie + "/UserData", "POST", {"ItemId":movie, "PlaybackPositionTicks":3000000000,
        "Played":False,"LastPlayedDate":"2025-01-02T03:04:05Z"}, token)
    ongoing = api("/AI/Progress", key=progress["Key"])["Progress"]["Items"]
    assert len(ongoing) == 1 and ongoing[0]["Percent"] == 50, "missing playback progress"
    assert not ongoing[0].get("LastPlayed"), "progress-only key leaked playback date"
    assert "DaysSinceLastPlayed" not in ongoing[0]
    api("/AI/NextUp", key=progress["Key"], expect=(403,))
    both = api("/AI/Keys", "POST", {"Name":"Continue", "Permissions":{"Progress":True,"History":True}}, token)
    for path in ("/AI/Progress", "/AI/Context"):
        row = api(path, key=both["Key"])["Progress"]["Items"][0]
        assert row["LastPlayed"].startswith("2025-01-02T03:04:05") and row["DaysSinceLastPlayed"] >= 0
    api("/AI/Keys/" + both["Id"], "DELETE", token=token)
    api("/AI/Keys/" + progress["Id"], "DELETE", token=token)
    votes = api("/AI/Keys", "POST", {"Name":"Votes", "Permissions":{"AllRatings":True}}, token)
    api("/UserItems/" + movie + "/UserData", "POST", {"ItemId":movie, "Rating":0, "Played":False,
        "PlaybackPositionTicks":0, "PlayCount":0, "IsFavorite":False}, token)
    votes_ctx = api("/AI/Context", key=votes["Key"])
    assert set(votes_ctx) == {"Ratings","startIndex","limit"} and votes_ctx["Ratings"]["Total"] == 1
    vote = votes_ctx["Ratings"]["Items"][0]
    assert vote["Rating"] == 0 and vote["Likes"] is False
    own = api("/AI/Keys", "POST", {"Name":"Empty", "Permissions":{"AllRatings":True}}, admin)
    assert api("/AI/Ratings", key=own["Key"])["Ratings"] == {"Total": 0, "Items": []}
    api("/AI/Keys/" + own["Id"], "DELETE", token=admin)
    assert not any(vote.get(k) is not None for k in ("PlayCount","Percent","LastPlayed","DaysSinceLastPlayed","DateAdded"))
    for section in ("History","Favorites","Profile","Stats","Library","Progress","NextUp","RecentlyAdded"):
        api("/AI/" + section, key=votes["Key"], expect=(403,))
    api("/UserPlayedItems/" + movie, "POST", token=token)
    api("/UserFavoriteItems/" + movie, "POST", token=token)

    api("/AI/Keys", expect=(401,403))
    api("/AI/History", token=token, expect=(401,))
    api("/AI/Context?api_key=fake", expect=(401,))
    assert len(api("/AI/Keys", token=token)) == 1
    api("/AI/Keys", "POST", {"Name": "None", "Permissions": {}}, token, expect=(400,))
    api("/AI/Keys", "POST", {"Name": "Catalog only", "Permissions": {"Library":True,"Ratings":True}}, token, expect=(400,))
    def issue(**permissions):
        return api("/AI/Keys", "POST", {"Name": "Test", "UserId": admin_id, "Permissions": permissions}, token)
    first = issue(History=True)
    key = first["Key"]
    assert key not in str(api("/AI/Keys", token=token))
    assert not api("/AI/Keys", token=admin)
    api("/AI/Keys/" + first["Id"], "DELETE", token=admin, expect=(404,))
    api("/AI/Keys", key=key, expect=(401,403))
    api("/AI/History?userId=" + admin_id, key=key, expect=(400,))
    api("/AI/History?limit=201", key=key, expect=(400,))
    api("/AI/Library", key=key, expect=(403,))
    api("/AI/Favorites", key=key, expect=(403,))
    api("/AI/Stats", key=key, expect=(403,))
    api("/AI/Progress", key=key, expect=(403,))
    api("/Items", key=key, expect=(401,403))
    ctx = api("/AI/Context", key=key)
    assert set(ctx) == {"History", "Profile", "startIndex", "limit"}, ctx.keys()
    assert ctx["History"]["Items"][0]["Title"] == "Example"
    assert api("/AI/History", key=key)["History"]["Total"] == 1
    assert "Profile" in api("/AI/Profile", key=key)
    api("/UserItems/" + movie + "/UserData", "POST", {"ItemId":movie, "Rating":8.0,
        "PlayCount":5, "Played":True, "IsFavorite":True}, token)
    assert api("/AI/History", key=key)["History"]["Items"][0]["PlayCount"] == 5
    rated = issue(History=True, Favorites=True, Progress=True, Stats=True, Ratings=True, Library=True)
    rich = api("/AI/Context", key=rated["Key"])
    assert "Ratings" not in rich and "NextUp" in rich and "RecentlyAdded" in rich
    api("/AI/Ratings", key=rated["Key"], expect=(403,))
    api("/AI/NextUp", key=key, expect=(403,))
    api("/AI/RecentlyAdded", key=key, expect=(403,))
    assert rich["Library"]["Items"][0]["DateAdded"] == rich["RecentlyAdded"]["Items"][0]["DateAdded"]
    assert api("/AI/Library", key=rated["Key"])["Library"]["Items"][0]["DateAdded"]
    assert "Rating" not in str(rich["RecentlyAdded"]) and "PlayCount" not in str(rich["RecentlyAdded"])
    assert rich["History"]["Items"][0]["Likes"] is True and rich["Favorites"]["Items"][0]["Rating"] == 8
    assert "Rating" not in str(rich["Library"]) and "PlayCount" not in str(rich["Library"])
    assert rich["Stats"]["MostPlayed"][0]["PlayCount"] == 5
    stats_only = issue(Stats=True)
    totals = api("/AI/Stats", key=stats_only["Key"])["Stats"]
    assert "MostPlayed" not in totals and "Example" not in str(totals)
    fav = issue(Favorites=True, Ratings=True)
    assert "PlayCount" not in str(api("/AI/Context", key=fav["Key"]))
    full = issue(History=True, Favorites=True, Library=True, Stats=True, Progress=True)
    result = api("/AI/Context", key=full["Key"])
    assert "Secret" not in str(result) and "/media/" not in str(result)
    assert result["Library"]["Total"] == 1 and result["Stats"]["MoviesWatched"] == 1
    assert result["Favorites"]["Items"][0]["Title"] == "Example"
    assert "Rating" not in str(result) and "Likes" not in str(result) and "LikedTitles" not in str(result)
    assert "Progress" in result
    assert api("/AI/Library?startIndex=1&limit=1", key=full["Key"])["Library"]["Items"] == []
    cat = issue(Library=True)
    assert not set(api("/AI/Context", key=cat["Key"])) & {"Profile","History","Progress","Favorites","Stats"}
    api("/AI/Profile", key=cat["Key"], expect=(403,))
    check_series(api, uid, admin, token, policy, visible, rated["Key"], key, full["Key"], votes["Key"])
    all_votes = api("/AI/Ratings", key=votes["Key"])["Ratings"]
    assert all_votes["Total"] == len(all_votes["Items"]) == 4
    assert sorted(row["Rating"] for row in all_votes["Items"]) == [3, 7, 8, 9]
    page = api("/AI/Ratings?startIndex=1&limit=1", key=votes["Key"])["Ratings"]
    assert page["Total"] == 4 and page["Items"] == all_votes["Items"][1:2]
    policy.update(EnabledFolders=[visible])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    assert api("/AI/Ratings", key=votes["Key"])["Ratings"]["Total"] == 1
    policy.update(EnabledFolders=[])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    assert api("/AI/Library", key=cat["Key"])["Library"]["Total"] == 0
    hidden = api("/AI/Context", key=rated["Key"])
    assert hidden["RecentlyAdded"]["Total"] == 0 and hidden["NextUp"]["Total"] == 0
    assert api("/AI/Ratings", key=votes["Key"])["Ratings"]["Total"] == 0
    assert hidden["Stats"]["MostPlayed"] == [] and hidden["History"]["Total"] == 0
    policy.update(EnabledFolders=[visible], IsDisabled=True)
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    api("/AI/Context", key=key, expect=(401,))
    policy.update(IsDisabled=False)
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    _, token = login("Demo")
    for issued in (first, full, cat, rated, stats_only, fav, votes):
        api("/AI/Keys/" + issued["Id"], "DELETE", token=token)
        api("/AI/Context", key=issued["Key"], expect=(401,))
    check_imports(uid, admin, token, policy, visible, movie, next(m["Id"] for m in movies if m["Id"] != movie))
    check_wrapped(admin_id, admin, uid, movie, policy)
    print(f"PASS - {checks} HTTP checks including permissions, imports, conflicts, undo and Wrapped")


def check_imports(uid, admin, token, policy, visible, movie, secret):
    def issue(**scopes):
        return api("/AI/Keys", "POST", {"Name":"Demo agent", "Permissions":dict(Library=True, **scopes)}, token)

    def remove(entry):
        api("/AI/Keys/" + entry["Id"], "DELETE", token=token)

    def state():
        return api("/Items/" + movie, token=token)["UserData"]

    def submit(entry, *items, expect=(200,)):
        return api("/AI/Imports", "POST", {"Source":"MovieLens", "Items":items}, key=entry["Key"], expect=expect)

    def listed(entry):
        return "/AI/Imports/" + entry["Id"]

    read = issue(History=True, Favorites=True, AllRatings=True, Ratings=True, Progress=True)
    ratings = issue(WriteRatings=True)
    all_fields = issue(WriteRatings=True, WritePlayed=True, WriteFavorites=True)
    base = {"Type":"Movie", "Id":movie}
    hidden = {"Type":"Movie", "Id":secret}
    ids = api("/Items/" + movie + "?fields=ProviderIds", token=token).get("ProviderIds", {})
    external = {"Type":"Movie", "ProviderIds":{"tmdb":ids["Tmdb"]}} if "Tmdb" in ids else base
    change = dict(external, Rating=0, Played=False, Favorite=False)
    submit(read, change, expect=(403,))
    submit(ratings, change, expect=(403,))
    submit(ratings, dict(base, Rating=11), expect=(400,))
    submit(ratings, dict(base, Rating=1, Likes=True), expect=(400,))
    submit(all_fields, dict(base, Type="Series", Played=True), expect=(400,))
    submit(all_fields, dict(base, Played=False, UserId=uid), expect=(400,))
    submit(all_fields, *[change]*201, expect=(400,))
    submit(all_fields, expect=(400,))
    api("/AI/Imports", "POST", {"Items":[change]}, token=token, expect=(401,))
    api("/AI/Imports?userId=" + uid, "POST", {"Items":[change]}, key=all_fields["Key"], expect=(400,))
    found = api("/AI/Match", "POST", {"Items":[external, hidden, dict(base, Type="Series")]}, key=read["Key"])
    assert found["Items"][0]["Id"] == movie and "Rating" not in str(found)
    assert all(r["Status"] == "Unmatched" for r in found["Items"][1:]) and "Secret" not in str(found)
    title = {"Type":"Movie", "Title":"  EXAMPLE  ", "Year":2023}
    by_name = api("/AI/Match", "POST", {"Items":[title, dict(title, Year=2021),
        dict(title, Title="Secret", Year=2024)]}, key=read["Key"])["Items"]
    assert by_name[0]["Id"] == movie and all(r["Status"] == "Unmatched" for r in by_name[1:])
    submit(all_fields, dict(title, Rating=7), expect=(400,))
    duplicate = submit(all_fields, change, dict(base, Rating=2))
    assert duplicate["Matched"] == 0 and not duplicate.get("Id")
    before = state()
    assert before["Rating"] == 8 and before["Played"] and before["IsFavorite"]
    receipt = submit(all_fields, change, dict(hidden, Rating=9))
    assert receipt["Matched"] == 1 and receipt["Skipped"] == 1 and "Secret" not in str(receipt)
    assert "Before" not in receipt and "Rating" not in str(receipt) and state() == before
    path = listed(receipt)
    api("/AI/Imports", key=all_fields["Key"], expect=(401,403))
    api(path, key=all_fields["Key"], expect=(401,403))
    api(path + "/Confirm", "POST", key=all_fields["Key"], expect=(401,403))
    api(path, token=admin, expect=(404,))
    api(path + "/Confirm", "POST", token=admin, expect=(404,))
    assert any(b["Id"] == receipt["Id"] for b in api("/AI/Imports", token=token))
    preview = api(path, token=token)
    assert preview["Status"] == "Pending" and len(preview["Rows"]) == 1
    assert preview["Rows"][0]["Before"]["Rating"] == 8 and preview["Rows"][0]["After"]["Rating"] == 0
    policy.update(EnabledFolders=[])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    api(path, token=token, expect=(409,))
    api(path + "/Confirm", "POST", token=token, expect=(409,))
    policy.update(EnabledFolders=[visible])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    assert state() == before
    api(path + "/Confirm", "POST", token=token)
    new = state()
    assert new["Rating"] == 0 and not new["Played"] and not new["IsFavorite"] and new["PlayCount"] == 0
    reads = api("/AI/Context", key=read["Key"])
    assert reads["Ratings"]["Items"][0]["Rating"] == 0 and reads["History"]["Total"] == reads["Favorites"]["Total"] == 0
    api(path + "/Confirm", "POST", token=token, expect=(409,))
    api(path + "/Undo", "POST", token=admin, expect=(404,))
    assert api(path, token=token)["Status"] == "Applied"
    remove(all_fields)
    api(path + "/Undo", "POST", token=token)
    assert state() == before and api(path, token=token)["Status"] == "Undone"
    api(path + "/Undo", "POST", token=token, expect=(409,))
    path = listed(submit(ratings, dict(base, Likes=False)))
    api("/UserItems/" + movie + "/UserData", "POST", {"ItemId":movie,"Rating":6}, token)
    api(path + "/Confirm", "POST", token=token, expect=(409,))
    api(path, "DELETE", token=token)
    assert state()["Rating"] == 6
    path = listed(submit(ratings, dict(base, ClearRating=True)))
    api(path + "/Confirm", "POST", token=token)
    assert state().get("Rating") is None
    api("/UserItems/" + movie + "/UserData", "POST", {"ItemId":movie,"Rating":8}, token)
    api(path + "/Undo", "POST", token=token, expect=(409,))
    assert state()["Rating"] == 8
    path = listed(submit(ratings, dict(base, Rating=2)))
    remove(ratings)
    api(path + "/Confirm", "POST", token=token, expect=(404,409))
    assert state()["Rating"] == 8
    remove(read)

    # A key that applies its changes without the owner, who is still the only one that can undo them.
    api("/AI/Keys", "POST", {"Name":"Direct", "Permissions":{"Library":True, "WriteDirectly":True}}, token, expect=(400,))
    direct = issue(WriteRatings=True, WriteDirectly=True)
    submit(direct, dict(base, Rating=3, Favorite=False), expect=(403,))
    assert not submit(direct, dict(hidden, Rating=3)).get("Status") and state()["Rating"] == 8
    receipt = submit(direct, dict(base, Rating=3), dict(hidden, Rating=3))
    path = listed(receipt)
    assert receipt["Status"] == "Applied" and receipt["Matched"] == receipt["Skipped"] == 1 and state()["Rating"] == 3
    assert "Rating" not in str(receipt) and "Secret" not in str(receipt)
    api(path + "/Undo", "POST", key=direct["Key"], expect=(401,403))
    api("/AI/Requests/Status", key=direct["Key"], expect=(503,))
    remove(direct)
    submit(direct, dict(base, Rating=5), expect=(401,))
    api("/AI/Requests/Status", key=direct["Key"], expect=(401,))
    api("/AI/Requests/Status", token=token, expect=(401,))
    api(path + "/Undo", "POST", token=token)
    assert state()["Rating"] == 8


def check_series(api, uid, admin, token, policy, visible, rated, history, private, votes):
    folders = api("/Library/VirtualFolders", token=admin)
    if not any(f["Name"] == "Series" for f in folders):
        types = [{"Type": t, "MetadataFetchers": [], "ImageFetchers": []} for t in ("Series","Season","Episode")]
        api("/Library/VirtualFolders?name=Series&collectionType=tvshows&paths=%2Fmedia%2FSeries&refreshLibrary=false",
            "POST", {"LibraryOptions":{"EnableRealtimeMonitor": False, "TypeOptions":types}}, admin)
        api("/Library/Refresh","POST",token=admin)
    folders = api("/Library/VirtualFolders", token=admin)
    policy.update(EnabledFolders=[visible, next(f["ItemId"] for f in folders if f["Name"] == "Series")])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    for _ in range(35):
        episodes = api("/Items?recursive=true&includeItemTypes=Episode", token=token)["Items"]
        if len(episodes) == 2:
            break
        time.sleep(1)
    assert len(episodes) == 2, "expected two synthetic episodes"
    first, second = [ep["Id"] for ep in episodes]
    series = episodes[0]["SeriesId"]
    def update(item, **fields):
        api("/UserItems/" + item + "/UserData", "POST", {"ItemId":item, **fields}, token)
    update(second, Played=False, PlayCount=0)
    update(first, Played=True, PlayCount=2, Rating=3, LastPlayedDate="2026-10-01T10:00:00Z")
    update(series, Rating=9)
    rows = api("/AI/History", key=rated)["History"]["Items"]
    episode = next(row for row in rows if row["Type"] == "Episode")
    assert episode["Likes"] is False and episode["Rating"] == 3 and episode["SeriesRating"] == 9
    assert episode["SeriesProgress"]["Percent"] == 50 and not episode["SeriesProgress"]["Completed"]
    assert "SeriesProgress" not in str(api("/AI/Context", key=history))
    upcoming = api("/AI/NextUp", key=rated)["NextUp"]
    native = api("/Shows/NextUp", token=token)["Items"]
    assert upcoming["Total"] == len(native) == 1
    nxt = upcoming["Items"][0]
    assert nxt["Id"] == native[0]["Id"] == second and nxt["SeriesId"] == series
    assert nxt["Season"] == 1 and nxt["Episode"] == 2 and "Rating" not in nxt
    show = api("/Items/" + series + "?fields=ProviderIds", token=token)
    if "Tmdb" in show.get("ProviderIds", {}):
        assert nxt["SeriesProviderIds"]["Tmdb"] == show["ProviderIds"]["Tmdb"]
    assert api("/AI/NextUp?startIndex=1&limit=1", key=rated)["NextUp"] == {"Total": 1, "Items": []}
    current = api("/AI/Context", key=rated)
    assert current["NextUp"] == upcoming
    fresh = current["RecentlyAdded"]["Items"]
    assert len(fresh) == 3 and {row["Id"] for row in fresh} >= {first, second}
    dates = [row["DateAdded"] for row in fresh]
    assert dates == sorted(dates, reverse=True)
    assert api("/AI/RecentlyAdded?limit=1", key=rated)["RecentlyAdded"]["Items"] == fresh[:1]
    assert all("Rating" not in row and not row.get("LastPlayed") for row in fresh)
    policy.update(EnabledFolders=[visible])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    assert api("/AI/NextUp", key=rated)["NextUp"] == {"Total": 0, "Items": []}
    assert api("/AI/Ratings", key=votes)["Ratings"]["Total"] == 1
    policy.update(EnabledFolders=[visible, next(f["ItemId"] for f in folders if f["Name"] == "Series")])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    update(second, Played=True, PlayCount=1, Rating=7)
    summary = api("/AI/Context", key=rated)
    assert summary["NextUp"]["Total"] == 0
    grouped = next(x for x in summary["History"]["Items"] if x["Type"] == "Series")
    assert grouped["Rating"] == 9 and grouped["AverageEpisodeRating"] == 5
    assert grouped["PlayCount"] == 3 and grouped["Episodes"] == 2
    assert grouped["SeriesProgress"]["Completed"] and grouped["SeriesProgress"]["TotalEpisodes"] == 2
    page = next(x for i in range(3) for x in api("/AI/Context?limit=1&startIndex="+str(i),key=rated)["History"]["Items"]
                if x["Type"] == "Series")
    assert page["Episodes"] == 1 and page["SeriesProgress"]["WatchedEpisodes"] == 2
    assert [row["PlayCount"] for row in summary["Stats"]["MostPlayed"]] == [5,2,1]
    assert "Rating" not in str(api("/AI/Context", key=private))
    assert api("/AI/Profile", key=rated)["Profile"]["Genres"][0]["RatedTitles"] >= 1
    writer = api("/AI/Keys", "POST", {"Name":"Batch","Permissions":{
        "Library":True,"WritePlayed":True,"WriteFavorites":True,"WriteRatings":True}}, token)
    mixed = {"Items":[{"Type":"Series","Id":series,"Rating":2},
                       {"Type":"Episode","Id":second,"Played":False,"Favorite":True}]}
    path = "/AI/Imports/" + api("/AI/Imports", "POST", mixed, key=writer["Key"])["Id"]
    update(second, Played=True, PlayCount=2, Rating=7)
    api(path + "/Confirm", "POST", token=token, expect=(409,))
    assert api("/Items/" + series, token=token)["UserData"]["Rating"] == 9
    api(path, "DELETE", token=token)
    update(second, Played=True, PlayCount=1, Rating=7)
    path = "/AI/Imports/" + api("/AI/Imports", "POST", mixed, key=writer["Key"])["Id"]
    assert len(api(path, token=token)["Rows"]) == 2
    api(path + "/Confirm", "POST", token=token)
    assert api("/Items/" + series, token=token)["UserData"]["Rating"] == 2
    changed = api("/Items/" + second, token=token)["UserData"]
    assert not changed["Played"] and changed["IsFavorite"]
    update(second, Rating=6)
    api(path + "/Undo", "POST", token=token)
    restored = api("/Items/" + second, token=token)["UserData"]
    assert restored["Played"] and restored["Rating"] == 6 and not restored["IsFavorite"]
    assert api("/Items/" + series, token=token)["UserData"]["Rating"] == 9
    update(second, Rating=7)
    api(path, "DELETE", token=token)
    api("/AI/Keys/" + writer["Id"], "DELETE", token=token)


def check_wrapped(admin_id, admin, uid, movie, policy):
    """It needs more than a minute, because only the time that really passes counts."""
    folders = api("/Library/VirtualFolders", token=admin)
    if not any(f["Name"] == "Music" for f in folders):
        types = [{"Type": t, "MetadataFetchers": [], "ImageFetchers": []} for t in ("Audio","MusicAlbum","MusicArtist")]
        api("/Library/VirtualFolders?name=Music&collectionType=music&paths=%2Fmedia%2FMusic&refreshLibrary=true",
            "POST", {"LibraryOptions":{"EnableRealtimeMonitor": False, "TypeOptions":types}}, admin)
    policy.update(EnableAllFolders=True, EnabledFolders=[])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)

    class Player:
        def __init__(self, device, item, length):
            auth = client.replace("demo", "wrapped-" + device)
            self.auth = auth + f', Token="{api("/Users/AuthenticateByName", "POST", {"Username": "Demo", "Pw": password}, auth=auth)["AccessToken"]}"'
            self.item, self.length, self.play = item, length, secrets.token_hex(8)

        def report(self, kind, position, **more):
            api("/Sessions/Playing" + kind, "POST", {"ItemId": self.item, "MediaSourceId": self.item, "PlaySessionId": self.play,
                "PositionTicks": int(position * 10**7), "CanSeek": True, "PlayMethod": "DirectPlay", **more}, auth=self.auth)

    _, token = login("Demo")
    for _ in range(45):
        songs = api("/Items?recursive=true&includeItemTypes=Audio", token=token)["Items"]
        if songs and songs[0].get("RunTimeTicks"):
            break
        time.sleep(1)
    song = songs[0]["Id"]
    year = time.gmtime().tm_year
    assert b"PersonalAIWrapped" in api("/AI/Wrapped/wrapped.js")
    api("/AI/Wrapped", expect=(401, 403))
    api("/AI/Wrapped", "DELETE", token=token)
    state = api("/AI/Wrapped", token=token)
    assert state["Enabled"] is False and state["RecoveryRequired"] is False and state["Years"] == []
    api(f"/AI/Wrapped/{year}", token=token, expect=(404,))
    api("/AI/Wrapped", "POST", {}, token, expect=(400,))
    api("/AI/Wrapped", "POST", {"Enabled": True}, token)
    assert api("/AI/Wrapped", token=token)["Enabled"] is True

    # Marking by hand, a whole film with a pause, and a song at the same time.
    api("/UserPlayedItems/" + movie, "DELETE", token=token)
    api("/UserPlayedItems/" + movie, "POST", token=token)
    film, tune = Player("film", movie, 80), Player("song", song, 40)
    begun = time.time()
    film.report("", 0)
    tune.report("", 0)
    while (now := time.time() - begun) < 80:
        time.sleep(5)
        now = time.time() - begun
        film.report("/Progress", now)
        if tune and now < 40:
            tune.report("/Progress", now)
        elif tune:
            tune.report("/Stopped", now)
            tune = None
    film.report("/Stopped", 595)
    time.sleep(2)
    rows = api(f"/AI/Wrapped/{year}", token=token)
    assert sorted(r["Type"] for r in rows["Rows"]) == ["Audio", "Movie"], "expected one row for the film and one for the song"
    watched = next(r for r in rows["Rows"] if r["Type"] == "Movie")
    assert watched["Item"] == movie and watched["Finished"] is True and 70 <= watched["Seconds"] <= 90
    assert next(r for r in rows["Rows"] if r["Type"] == "Audio")["Item"] == song
    assert rows["Name"] == "Demo" and set(rows["Visible"]) == {movie, song} and rows["Finished"] == [] and not rows.get("Ranking")
    assert state["Administrator"] is False and api("/AI/Wrapped", token=admin)["Administrator"] is True

    # The background music of the Wrapped is only a file for Jellyfin.
    assert len(api(f"/Audio/{song}/stream?static=true", token=token, expect=(200, 206))) > 1000
    time.sleep(2)
    assert not any(s.get("NowPlayingItem") for s in api("/Sessions", token=admin))
    assert len(api(f"/AI/Wrapped/{year}", token=token)["Rows"]) == 2

    # Nobody but the user and an administrator, and never an agent.
    api("/AI/Wrapped/Users", token=token, expect=(403,))
    api("/AI/Wrapped/Guests", token=token, expect=(403,))
    api(f"/AI/Wrapped/Guests/{uid}/{year}", token=token, expect=(403,))
    api(f"/AI/Wrapped/Guests/{uid}/{year}", token=admin, expect=(404,))
    api(f"/AI/Wrapped/Users/{uid}/{year}", token=token, expect=(403,))
    api(f"/AI/Wrapped/Users/{admin_id}/{year}", token=token, expect=(403,))
    people = api("/AI/Wrapped/Users", token=admin)
    assert [(p["Id"], p["Name"], p["Years"]) for p in people] == [(uid, "Demo", [time.localtime().tm_year])]
    assert api(f"/AI/Wrapped/Users/{uid}/{year}", token=admin) == api(f"/AI/Wrapped/{year}", token=token)
    api(f"/AI/Wrapped/Users/{admin_id}/{year}", token=admin, expect=(404,))
    agent = api("/AI/Keys", "POST", {"Name": "Agent", "Permissions": {"History": True}}, admin)
    recap = api("/AI/Keys", "POST", {"Name": "Recap", "Permissions": {"Wrapped": True}}, admin)
    for path in ("/AI/Wrapped", f"/AI/Wrapped/{year}", "/AI/Wrapped/Users", f"/AI/Wrapped/Users/{uid}/{year}",
                 "/AI/Wrapped/Guests", f"/AI/Wrapped/Guests/{uid}/{year}", "/AI/Wrapped/Links", "/AI/Wrapped/Videos",
                 "/AI/Wrapped/Users/Videos"):
        for allowed in (agent, recap):
            api(path, key=allowed["Key"], expect=(401, 403))
            api(path, token=admin, key=allowed["Key"], expect=(403,))
    api("/AI/WrappedVideos", key=agent["Key"], expect=(403,))
    api(f"/AI/WrappedVideos/{year}", key=agent["Key"], expect=(403,))
    # The one of an administrator does not reach the others either. This one has the Wrapped off.
    assert api("/AI/WrappedVideos", key=recap["Key"]) == {"Enabled": False, "Videos": []}
    api(f"/AI/WrappedVideos/{year}", key=recap["Key"], expect=(404,))
    for unused in (agent, recap):
        api("/AI/Keys/" + unused["Id"], "DELETE", token=admin)
    api("/Auth/Keys?app=wrapped-test", "POST", token=admin)
    server = next(k["AccessToken"] for k in api("/Auth/Keys", token=admin)["Items"] if k["AppName"] == "wrapped-test")
    api("/AI/Wrapped/Users", token=server, expect=(403,))
    api("/Auth/Keys/" + server, "DELETE", token=admin)

    # A link shows the pictures to whoever has its secret, without an account, and nothing else.
    picture = b"\xff\xd8\xff\xe0 picture"
    screen = {"Key": "intro", "Alt": "Uno", "Image": base64.b64encode(picture).decode()}
    screens, create = {"Pages": [screen, {**screen, "Key": "summary", "Alt": "Dos"}]}, f"/AI/Wrapped/{year}/Link"
    api(create, "POST", screens, expect=(401, 403))
    api(create, "POST", screens, token=admin, expect=(404,))
    api(f"/AI/Wrapped/{year - 1}/Link", "POST", screens, token, expect=(404,))
    api(f"/AI/Wrapped/Guests/{uid}/{year}/Link", "POST", screens, token, expect=(403,))
    api(f"/AI/Wrapped/Guests/{uid}/{year}/Link", "POST", screens, admin, expect=(404,))
    for wrong in ({}, {"Pages": []}, {"Pages": [None]}, {"Pages": [screen] * 17}, {"Pages": [{**screen, "Key": "../x"}]},
                  {"Pages": [{**screen, "Image": base64.b64encode(b"<svg onload=x>").decode()}]}, {"Pages": [{**screen, "Image": None}]}):
        api(create, "POST", wrong, token, expect=(400,))
    assert api("/AI/Wrapped/Links", token=token) == []
    first = api(create, "POST", screens, token)["Token"]
    link = api(create, "POST", screens, token)
    assert link["Token"] == first and link["Name"] == "Demo" and link["Guest"] is False, "the address already sent still works"
    with urllib.request.urlopen(BASE + "/AI/Wrapped/Shared?x=1", timeout=20) as page:
        assert "text/html" in page.headers["Content-Type"] and "default-src 'none'" in page.headers["Content-Security-Policy"]
        assert page.headers["Referrer-Policy"] == "no-referrer" and b"shared.js" in page.read()
    assert b"X-Wrapped-Link" in api("/AI/Wrapped/shared.js")
    seen = api("/AI/Wrapped/Shared/Data", link=first)
    assert (seen["Name"], seen["Year"], [p["Alt"] for p in seen["Pages"]]) == ("Demo", year, ["Uno", "Dos"])
    assert set(seen) == {"Name", "Year", "Expires", "Pages", "Film", "Music", "Working"}, "nothing else goes out"
    assert api("/AI/Wrapped/Shared/1", link=first) == picture
    for page, secret in (("Data", None), ("Data", "0" * 32), ("Data", first[:-1]), ("Data", link["Id"]), ("2", first), ("0", None), ("Data?link=" + first, None)):
        api("/AI/Wrapped/Shared/" + page, link=secret, expect=(404,))
    for path in (f"/AI/Wrapped/{year}", "/AI/Wrapped/Links", "/AI/Wrapped/Users"):
        api(path, link=first, expect=(401, 403))
    assert [l["Id"] for l in api("/AI/Wrapped/Links", token=token)] == [l["Id"] for l in api("/AI/Wrapped/Links", token=admin)] == [link["Id"]]
    api("/AI/Wrapped/Links/" + link["Id"], "DELETE", expect=(401, 403))
    api("/AI/Wrapped/Links/" + link["Id"], "DELETE", token=token)
    api("/AI/Wrapped/Links/" + link["Id"], "DELETE", token=token, expect=(404,))
    api("/AI/Wrapped/Shared/Data", link=first, expect=(404,))
    link = api(create, "POST", screens, token)
    assert link["Token"] != first
    api("/AI/Wrapped/Links/" + link["Id"], "DELETE", token=admin)
    api("/AI/Wrapped/Shared/Data", link=link["Token"], expect=(404,))
    off = api(create, "POST", screens, token)["Token"]

    # A video of the same screens, that Jellyfin shows as one more library of that account, and of no other.
    one = ("/9j/4AAQSkZJRgABAQEASABIAAD/2wBDAP//////////////////////////////////////////////////////////////////////////////////////"
           "wgALCAABAAEBAREA/8QAFBABAAAAAAAAAAAAAAAAAAAAAP/aAAgBAQABPxA=")
    frames, film = {"Pages": [{**screen, "Image": one}], "Tracks": [str(uuid.uuid4())]}, f"/AI/Wrapped/{year}/Video"
    # Also for whoever has the link, without an account. Here nothing has music, and pictures that cannot be read leave no video.
    api(create, "POST", {**frames, "Tracks": ["x"]}, token, expect=(400,))
    raw = base64.b64decode(one)
    size = raw.index(b"\xff\xc2") + 5
    tall = {"Pages": [{**screen, "Image": base64.b64encode(raw[:size] + bytes((1920 >> 8, 1920 & 255, 1080 >> 8, 1080 & 255)) + raw[size + 4:]).decode()}]}
    for sent, ready in ((screens, False), (frames, True), (tall, True)):
        off = api(create, "POST", sent, token)["Token"]
        for _ in range(120):
            seen = api("/AI/Wrapped/Shared/Data", link=off)
            if not seen["Working"]:
                break
            time.sleep(0.25)
        assert (seen["Film"], seen["Music"], seen["Working"]) == (ready, False, False)
        movie = api("/AI/Wrapped/Shared/Film", link=off, expect=(200 if ready else 404,))
        assert not ready or movie[4:8] == b"ftyp" and len(movie) > 1000
    api("/AI/Wrapped/Shared/Film", expect=(404,))
    api("/AI/Wrapped/Shared/Film", token=token, expect=(404,))
    channel = lambda who: [v for v in api("/UserViews", token=who)["Items"] if v["Type"] == "Channel"]
    state = lambda: [(v["Year"], v["State"]) for v in api("/AI/Wrapped/Videos", token=token)["Videos"]]

    def made(path=film, who=token):
        api(path, "POST", frames, who, expect=(202,))
        for _ in range(120):
            if state() != [(year, "Working")]:
                break
            time.sleep(0.25)
        assert state() == [(year, "Ready")], state()
        view = channel(token)
        assert [v["Name"] for v in view] == ["Wrapped de Demo"] and channel(admin) == [], "without a restart"
        return view[0]["Id"], api(f"/Items?parentId={view[0]['Id']}&userId={uid}", token=token)["Items"]

    api(film, "POST", frames, expect=(401, 403))
    api(film, "POST", frames, token=admin, expect=(404,))
    api(f"/AI/Wrapped/{year - 1}/Video", "POST", frames, token, expect=(404,))
    for wrong in ({}, {"Pages": []}, {"Pages": [screen] * 17}, {**frames, "Tracks": ["x"]}, {**frames, "Tracks": [str(uuid.uuid4())] * 4},
                  {"Pages": [{**screen, "Image": base64.b64encode(b"<svg onload=x>").decode()}]}):
        api(film, "POST", wrong, token, expect=(400,))
    assert state() == [] and channel(token) == []
    bot = api("/AI/Keys", "POST", {"Name": "Recap", "Permissions": {"Wrapped": True}}, token)
    others_bot = api("/AI/Keys", "POST", {"Name": "Recap", "Permissions": {"Wrapped": True}}, admin)
    mine, file = lambda: api("/AI/WrappedVideos", key=bot["Key"]), f"/AI/WrappedVideos/{year}"
    assert mine() == {"Enabled": True, "Videos": []}
    api(file, key=bot["Key"], expect=(404,))
    place, videos = made()
    # An agent with the permission gets the file of its user, and only that.
    listed = mine()["Videos"]
    assert [(v["Year"], v["Seconds"]) for v in listed] == [(year, 5)] and set(listed[0]) == {"Year", "Seconds", "Size", "Made"}
    sent = api(file, key=bot["Key"])
    assert sent[4:8] == b"ftyp" and len(sent) == listed[0]["Size"]
    with urllib.request.urlopen(urllib.request.Request(BASE + file, headers={"X-AI-Key": bot["Key"], "Range": "bytes=4-7"}), timeout=20) as part:
        assert part.status == 206 and part.read() == b"ftyp" and part.headers["Content-Type"] == "video/mp4"
        assert f"wrapped-{year}.mp4" in part.headers["Content-Disposition"] and "no-store" in part.headers["Cache-Control"]
    for path in ("/AI/WrappedVideos", file):
        api(path, expect=(401,))
        api(path, token=token, expect=(401,))
        api(path, key="jfai_" + "x" * 43, expect=(401,))
        api(path + "?userId=" + uid, key=bot["Key"], expect=(400,))
        api(path, "DELETE", key=bot["Key"], expect=(404, 405))
        api(path, "POST", {}, key=bot["Key"], expect=(404, 405))
    api(f"/AI/WrappedVideos/{year - 1}", key=bot["Key"], expect=(404,))
    api("/AI/Context", key=bot["Key"], expect=(403,))
    api(file, key=others_bot["Key"], expect=(404,))
    api("/AI/Keys/" + others_bot["Id"], "DELETE", token=admin)
    assert [v["Name"] for v in videos] == [f"Wrapped {year}"] and videos[0]["RunTimeTicks"] == 5 * 10**7
    assert len(api(f"/Videos/{videos[0]['Id']}/stream?static=true", token=token)) > 1000
    own = api(f"/Items?parentId={place}&userId={admin_id}", token=admin, expect=(200, 401, 403, 404))
    assert not isinstance(own, dict) or not own.get("Items"), "nobody else lists it"
    assert len(api(f"/Items?parentId={place}&userId={uid}", token=token)["Items"]) == 1, "and asking does not take it away"
    again = made()[1]
    assert len(again) == 1 and again[0]["Id"] != videos[0]["Id"]
    api(f"/Items/{videos[0]['Id']}?userId={uid}", token=token, expect=(404,))
    api(f"/AI/Wrapped/Videos/{year}", "DELETE", expect=(401, 403))
    api(f"/AI/Wrapped/Videos/{year}", "DELETE", token=admin, expect=(404,))
    api(f"/AI/Wrapped/Videos/{year}", "DELETE", token=token)
    api(f"/AI/Wrapped/Videos/{year}", "DELETE", token=token, expect=(404,))
    assert state() == [] and channel(token) == []
    api(f"/Items/{again[0]['Id']}?userId={uid}", token=token, expect=(404,))
    # A picture that cannot be read is said, and does not stay.
    api(film, "POST", {"Pages": [screen]}, token, expect=(202,))
    for _ in range(120):
        if state() != [(year, "Working")]:
            break
        time.sleep(0.25)
    assert state() == [(year, "Failed")] and channel(token) == []

    # An administrator can make the one of somebody who has it on. It goes to the account of that person.
    others = f"/AI/Wrapped/Users/{uid}/{year}/Video"
    everyone = lambda: [(v["Id"], v["Name"], [(m["Year"], m["State"]) for m in v["Videos"]]) for v in api("/AI/Wrapped/Users/Videos", token=admin)]
    assert everyone() == [(uid, "Demo", [(year, "Failed")])]
    api("/AI/Wrapped/Users/Videos", token=token, expect=(403,))
    api(others, "POST", frames, expect=(401, 403))
    api(others, "POST", frames, token=token, expect=(403,))
    api(others, "POST", {"Pages": [{**screen, "Image": base64.b64encode(b"<svg onload=x>").decode()}]}, token=admin, expect=(400,))
    api(f"/AI/Wrapped/Users/{uid}/{year - 1}/Video", "POST", frames, token=admin, expect=(404,))
    for stranger in (admin_id, uuid.uuid4().hex):
        api(f"/AI/Wrapped/Users/{stranger}/{year}/Video", "POST", frames, token=admin, expect=(404,))
    made(others, admin)
    assert everyone() == [(uid, "Demo", [(year, "Ready")])]
    api(f"/AI/Wrapped/Videos/{year}", "DELETE", token=admin, expect=(404,))
    api(f"/AI/Wrapped/Videos/{year}", "DELETE", token=token)
    assert state() == [] and channel(token) == [], "and that person can take it away"
    made(others, admin)

    # The dashboard only lists the channels of the administrator, so the access to this one is given from the profile.
    admit = f"/AI/Wrapped/Users/{uid}/Channel"
    shut = lambda: next(v["Hidden"] for v in api("/AI/Wrapped/Users/Videos", token=admin) if v["Id"] == uid)
    other = uuid.uuid4().hex
    policy.update(EnableAllChannels=False, EnabledChannels=[other])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    assert shut() and channel(token) == [] and [c["Name"] for c in api("/Channels", token=admin)["Items"]] == []
    api(admit, "POST", expect=(401, 403))
    api(admit, "POST", token=token, expect=(403,))
    api(f"/AI/Wrapped/Users/{admin_id}/Channel", "POST", token=admin, expect=(404,))
    assert shut() and channel(token) == []
    for _ in range(2):
        api(admit, "POST", token=admin)
        assert not shut() and [v["Name"] for v in channel(token)] == ["Wrapped de Demo"] and channel(admin) == []
    given = api("/Users/" + uid, token=admin)["Policy"]
    assert not given["EnableAllChannels"] and given["EnabledChannels"] == [other, channel(token)[0]["Id"]], "only its own one"
    assert {k: v for k, v in given.items() if k != "EnabledChannels"} == {k: v for k, v in policy.items() if k != "EnabledChannels"}, "and nothing else changes"
    assert len(api(f"/Items?parentId={channel(token)[0]['Id']}&userId={uid}", token=token)["Items"]) == 1
    policy.update(EnableAllChannels=True, EnabledChannels=[])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)

    # The task that makes the videos of the last finished year. This account has none.
    task = next(t for t in api("/ScheduledTasks", token=admin) if t["Key"] == "PersonalAIWrappedVideos")
    assert task["Category"] == "Personal AI" and [t["Type"] for t in task["Triggers"]] == ["DailyTrigger"]
    api("/ScheduledTasks/Running/" + task["Id"], "POST", token=admin)
    for _ in range(120):
        task = api("/ScheduledTasks/" + task["Id"], token=admin)
        if task["State"] == "Idle" and task.get("LastExecutionResult"):
            break
        time.sleep(0.25)
    assert task["LastExecutionResult"]["Status"] == "Completed" and state() == [(year, "Ready")]

    past = next(t for t in api("/ScheduledTasks", token=admin) if t["Key"] == "PersonalAIWrappedPastVideos")
    assert past["Category"] == "Personal AI" and past["Triggers"] == [], "the one of every year only runs when asked"

    # A title that the user can no longer see keeps its row, without its cover.
    policy.update(EnableAllFolders=False, EnabledFolders=[])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    hidden = api(f"/AI/Wrapped/{year}", token=token)
    assert len(hidden["Rows"]) == 2 and hidden["Visible"] == []
    api("/AI/Wrapped", "POST", {"Enabled": False}, token)
    assert api("/AI/Wrapped", token=token)["Years"] and api("/AI/Wrapped/Users", token=admin) == [] and everyone() == []
    api(others, "POST", frames, token=admin, expect=(404,))
    assert mine() == {"Enabled": False, "Videos": []}
    api(file, key=bot["Key"], expect=(404,))
    api("/AI/Wrapped", "POST", {"Enabled": True}, token)
    api("/AI/Wrapped/Shared/Data", link=off, expect=(404,))
    assert state() == [] and channel(token) == [], "off takes the videos away"
    assert mine() == {"Enabled": True, "Videos": []}
    assert everyone() == [(uid, "Demo", [])]
    made()
    api(file, key=bot["Key"])
    api("/AI/Keys/" + bot["Id"], "DELETE", token=token)
    api(file, key=bot["Key"], expect=(401,))
    erased = api(create, "POST", screens, token)["Token"]
    api("/AI/Wrapped/Shared/Data", link=erased)
    api("/AI/Wrapped", "DELETE", token=token)
    assert api("/AI/Wrapped", token=token)["Years"] == [] and api("/AI/Wrapped/Links", token=admin) == []
    api("/AI/Wrapped/Shared/Data", link=erased, expect=(404,))
    assert state() == [] and channel(token) == [], "and so does erasing"


if __name__ == "__main__":
    run()
