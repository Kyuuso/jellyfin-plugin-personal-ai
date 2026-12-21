"""Host: python -I tests/lab_load.py prepare [1000], after lab_setup.py.
Tester: python -I tests/lab_services.py load [1000], after the other lab checks.
"""
import json
import runpy
import secrets
import shutil
import socket
import sys
import time
import urllib.parse
from contextlib import contextmanager
from pathlib import Path


@contextmanager
def timed(stage, **counts):
    start = time.perf_counter()
    yield
    print(json.dumps(dict(stage=stage, seconds=round(time.perf_counter() - start, 3), **counts)), flush=True)


def tmdb(i):
    return str(900000000 + i)


def prepare(count):
    lab = Path(".work/cluster")
    root = lab / "load"
    seed = lab / "movie.mp4"
    if not seed.is_file() or not (lab / "fake-password").is_file() or root.is_symlink():
        raise RuntimeError("Run lab_setup.py in a fresh disposable lab first")
    root.mkdir(exist_ok=True)
    if any(root.iterdir()):
        raise RuntimeError("Load directory already populated. Use a fresh lab to resize it.")
    copies = 0
    with timed("prepare", movies=count):
        for i in range(count):
            title = f"Load Movie {i:05d}"
            name = f"{title} (2026) [tmdbid-{tmdb(i)}]"
            folder = root / name
            folder.mkdir()
            movie = folder / (name + ".mp4")
            try:
                movie.hardlink_to(seed)
            except OSError:
                # NTFS limits the number of hard links to a file. Start a new group.
                shutil.copyfile(seed, movie)
                seed = movie
                copies += 1
            (folder / "movie.nfo").write_text(
                f'<movie><title>{title}</title><year>2026</year>'
                f'<uniqueid type="tmdb" default="true">{tmdb(i)}</uniqueid>'
                f'<tmdbid>{tmdb(i)}</tmdbid></movie>', encoding="utf-8")
    print(f"Prepared {count - copies} hard links and {copies} copies", flush=True)


def run(count):
    if socket.create_connection.__name__ != "proxy" or not Path("/mock/cert.pem").is_file():
        raise RuntimeError("Use the disposable tester via tests/lab_services.py load")
    lab = runpy.run_path("tests/isolated_sync.py")
    api, use, tokens = lab["api"], lab["use"], lab["tokens"]
    call, sync, status = lab["call"], lab["sync"], lab["status"]
    password = lab["password"]
    client = lab["fixture"]["client"]
    run_id = secrets.token_hex(4)
    expected_ids = {tmdb(i) for i in range(count)}

    def login(site, name):
        use(site)
        auth = client.replace("demo", "load-" + name)
        tokens[site] = api("/Users/AuthenticateByName", "POST", {"Username": name, "Pw": password},
                           auth=auth)["AccessToken"]

    # Start both scans before waiting. The load library is absent from B.
    for site in "abc":
        use(site)
        assert api("/System/Info/Public")["ServerName"] == "LocalSync-" + site
        admin = site + "-admin"
        login(admin, "LabAdmin")
        folders = call(admin, "/Library/VirtualFolders")
        assert any(row["Name"] == "Local" for row in folders), "Run the lab setup stage first"
        existing = [row for row in folders if row["Name"] == "Load"]
        if site == "b":
            assert not existing
        elif not existing:
            query = urllib.parse.urlencode(dict(name="Load", collectionType="movies", refreshLibrary="false",
                                                paths="/load"))
            options = dict(EnableInternetProviders=False, EnableRealtimeMonitor=False,
                           TypeOptions=[dict(Type="Movie", MetadataFetchers=[], ImageFetchers=[])])
            call(admin, "/Library/VirtualFolders?" + query, "POST", {"LibraryOptions": options})
            call(admin, "/Library/Refresh", "POST")
        for user in ([site, "c-control"] if site == "c" else [site]):
            name = "Load-" + user + "-" + run_id
            call(admin, "/Users/New", "POST", {"Name": name, "Password": password})
            login(user, name)
            assert status(user)["Enabled"] and not status(user)["Links"]

    movies = "/Items?recursive=true&includeItemTypes=Movie&enableTotalRecordCount=true"

    def catalog(site):
        result = {}
        start = 0
        while True:
            page = call(site, movies + f"&fields=ProviderIds&enableUserData=true&sortBy=SortName"
                                       f"&sortOrder=Ascending&limit=200&startIndex={start}")
            for item in page["Items"]:
                key = item.get("ProviderIds", {}).get("Tmdb")
                if key in expected_ids:
                    assert key not in result, ("duplicate movie", site, key)
                    result[key] = item
            start += len(page["Items"])
            if start >= page["TotalRecordCount"]:
                return result
            assert page["Items"], ("unexpected empty page", site, start)

    def wait_ready(site):
        deadline = time.monotonic() + 1800
        reported = -1
        while time.monotonic() < deadline:
            found = call(site, movies + "&limit=1")["TotalRecordCount"]
            if found >= count + 1:  # Includes Local/Synthetic.
                items = catalog(site)
                if len(items) == count and all(row.get("RunTimeTicks", 0) > 0 for row in items.values()):
                    return items
            if found // 250 != reported:
                print(f"Scanning {site.upper()} {found}/{count + 1}", flush=True)
                reported = found // 250
            time.sleep(3)
        raise TimeoutError(f"{site}: expected {count} load movies with unique TMDb IDs and positive durations")

    with timed("scan_wait", movies_per_server=count):
        source = wait_ready("a")
        wait_ready("c")
        assert not catalog("b")

    def snapshot(site):
        items = catalog(site)
        assert items.keys() == expected_ids, (site, len(items), count)
        return {key: (data["Played"], data["PlaybackPositionTicks"], data["PlayCount"])
                for key, row in items.items() for data in [row["UserData"]]}

    def write(i, played):
        item = source[tmdb(i)]["Id"]
        ticks = 0 if played else (600 + i * 37 % 4200) * 10_000_000
        call("a", "/UserItems/" + item + "/UserData", "POST", dict(
            ItemId=item, PlaybackPositionTicks=ticks, Played=played, PlayCount=int(played),
            LastPlayedDate=f"2026-01-{i % 28 + 1:02d}T12:00:00Z"))
        return played, ticks, 0  # Replication must preserve C's play counts.

    def verify(site, expected):
        actual = snapshot(site)
        for key, state in expected.items():
            assert actual[key] == state, (site, key, actual[key], state)
        info = status(site)
        assert not info["Offline"] and not info["Pending"] and not info["Conflicts"]

    def link(left, right, missing, changes):
        with timed(left + right + "_preview", missing=missing, changes=changes):
            code = sync(left, "Invite", Peer=right.upper(), Mode="Merge")["Code"]
            draft = sync(right, "Preview", Peer=left.upper(), Code=code, Mode="Merge")
            row = next(r for r in draft["Counts"] if r["Server"] == right.upper())
            assert (row["Missing"], row["Changes"], row["Conflicts"], row["Ambiguous"]) == (
                missing, changes, 0, 0), row
        with timed(left + right + "_confirm"):
            sync(right, "Confirm", Id=draft["Id"])
        return draft["Id"]

    empty = dict.fromkeys(expected_ids, (False, 0, 0))
    expected = empty.copy()
    history = range(0, count, 4)
    with timed("seed_history", events=len(history)):
        for i in history:
            expected[tmdb(i)] = write(i, i % 12 == 0)
    link("a", "b", len(history), 0)
    assert status("b")["Pending"] == len(history)
    bc = link("b", "c", 0, len(history))
    verify("c", expected)

    sync("c", "Rules", Id=bc, Rules={"Receive": 1})
    held = {}
    with timed("watched_only", events=16):
        for i in range(1, 32, 2):
            played = i % 4 == 1
            (expected if played else held)[tmdb(i)] = write(i, played)
        sync("c", "Now")
    verify("c", expected)
    sync("c", "Rules", Id=bc, Rules={"Receive": 15})
    with timed("catch_up", resumes=len(held)):
        sync("c", "Now")
    expected.update(held)
    verify("c", expected)
    for site in "bcc":
        with timed("repeat_" + site, expected_changes=0):
            row = sync(site, "Now")
            assert row["Changes"] == row["Ambiguous"] == row["Conflicts"] == 0, row
            assert row["Missing"] == (len(history) + 16 if site == "b" else 0), row
    verify("c", expected)
    verify("c-control", empty)
    assert not status("c-control")["Links"] and not catalog("b")
    for site in "ca":
        for peer in status(site)["Links"]:
            sync(site, "Unlink", Id=peer["Id"])
    print(f"PASS load {count} movies, {len(history) + 16} activities, missing in B, permissions, isolation, replay")


if __name__ == "__main__":
    if not __debug__ or len(sys.argv) not in (2, 3) or sys.argv[1] not in ("prepare", "load"):
        raise SystemExit("Use prepare [count] on the host or load [count] via the lab tester, without -O")
    size = int(sys.argv[2]) if len(sys.argv) == 3 else 1000
    if not 32 <= size <= 10000:
        raise SystemExit("Choose 32 to 10000 synthetic movies")
    (prepare if sys.argv[1] == "prepare" else run)(size)
