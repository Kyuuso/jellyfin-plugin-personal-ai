"""Exercise a disposable loopback Jellyfin 12.4 instance. Never target a real server."""
import json
import secrets
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

BASE = "http://127.0.0.1:19546"
STATE = Path(".work/test-password")
if not STATE.exists():
    STATE.write_text(secrets.token_urlsafe(18))
password = STATE.read_text()
client = 'MediaBrowser Client="Test", Device="Test", DeviceId="demo", Version="1"'
checks = 0


def api(path, method="GET", body=None, token=None, key=None, expect=(200, 204), auth=None):
    global checks
    headers = {"Content-Type": "application/json"}
    if token:
        headers["Authorization"] = f'MediaBrowser Token="{token}"'
    if auth:
        headers["Authorization"] = auth
    if key:
        headers["X-AI-Key"] = key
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
    api("/AI/Keys/" + progress["Id"], "DELETE", token=token)
    api("/UserPlayedItems/" + movie, "POST", token=token)
    api("/UserFavoriteItems/" + movie, "POST", token=token)

    api("/AI/Keys", expect=(401,403))
    api("/AI/History", token=token, expect=(401,))
    api("/AI/Context?api_key=fake", expect=(401,))
    assert not api("/AI/Keys", token=token)
    api("/AI/Keys", "POST", {"Name": "None", "Permissions": {}}, token, expect=(400,))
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
    full = issue(History=True, Favorites=True, Library=True, Stats=True, Progress=True)
    result = api("/AI/Context", key=full["Key"])
    assert "Secret" not in str(result) and "/media/" not in str(result)
    assert result["Library"]["Total"] == 1 and result["Stats"]["MoviesWatched"] == 1
    assert result["Favorites"]["Items"][0]["Title"] == "Example"
    assert "Progress" in result
    assert api("/AI/Library?startIndex=1&limit=1", key=full["Key"])["Library"]["Items"] == []
    cat = issue(Library=True)
    assert not set(api("/AI/Context", key=cat["Key"])) & {"Profile","History","Progress","Favorites","Stats"}
    api("/AI/Profile", key=cat["Key"], expect=(403,))
    policy.update(EnabledFolders=[])
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    assert api("/AI/Library", key=cat["Key"])["Library"]["Total"] == 0
    policy.update(EnabledFolders=[visible], IsDisabled=True)
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    api("/AI/Context", key=key, expect=(401,))
    policy.update(IsDisabled=False)
    api("/Users/" + uid + "/Policy", "POST", policy, admin)
    _, token = login("Demo")
    for issued in (first, full, cat):
        api("/AI/Keys/" + issued["Id"], "DELETE", token=token)
        api("/AI/Context", key=issued["Key"], expect=(401,))
    print(f"PASS - {checks} HTTP checks, two users and two isolated libraries")


if __name__ == "__main__":
    run()
