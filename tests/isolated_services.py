"""Offline design experiment, not a provider connector. Run after isolated_sync.py prepare.

Reads only the local synthetic cluster. No service URLs, OAuth tokens or HTTP.
"""
import json
import sqlite3
import tempfile
import threading
import uuid
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path


def observations():
    root = Path(".work/cluster")
    assert (root / "fake-password").exists()
    points = []
    for site, field in zip("abc", ["Local", "Pending", "Applied"]):
        files = list((root / site / "keys" / "sync").glob("*.json"))
        assert len(files) == 1, "Expected one linked test account per site"
        account = json.loads(files[0].read_text())
        data = account[field]
        point, = data if field == "Pending" else data.values()
        assert point["Media"]["Ids"]["Tmdb"] == "67890" and point["Position"] == 28520000000
        assert point["Origin"] == (account["Node"] if site == "a" else points[0]["Origin"])
        points.append(point)
    assert len({p["Id"] for p in points}) == 1
    return points


class Provider:
    def __init__(self):
        self.writes = []

    def send(self, key, lose_response):
        self.writes.append(key)
        if lose_response:
            raise TimeoutError


class Sender:
    """One credential holder per external account. Other sites only route requests."""
    def __init__(self, path, provider):
        self.db = sqlite3.connect(path, check_same_thread=False)
        self.lock = threading.Lock()
        self.provider = provider
        self.db.execute("""CREATE TABLE IF NOT EXISTS operations (
            destination TEXT, event TEXT, action TEXT, state TEXT,
            PRIMARY KEY(destination, event, action))""")
        self.allowed = set()

    def request(self, site, destination, point, action, lose_response=False):
        if (site, destination, action) not in self.allowed:
            return "denied"
        key = (destination, point["Id"], action)
        with self.lock:
            with self.db:
                inserted = self.db.execute("INSERT OR IGNORE INTO operations VALUES (?,?,?,'uncertain')", key)
            if inserted.rowcount == 0:
                return self.state(key)
        try:
            self.provider.send(key, lose_response)
        except TimeoutError:
            return "uncertain"
        self.confirm(key)
        return "confirmed"

    def state(self, key):
        return self.db.execute("SELECT state FROM operations WHERE (destination,event,action)=(?,?,?)", key).fetchone()[0]

    def confirm(self, key):
        with self.lock, self.db:
            self.db.execute("UPDATE operations SET state='confirmed' WHERE (destination,event,action)=(?,?,?)", key)


def run():
    points = observations()
    service = Provider()
    with tempfile.TemporaryDirectory() as folder:
        path = Path(folder) / "lab.sqlite"
        owner = Sender(path, service)
        episode = {"Id": str(uuid.uuid4()), "Episode": 9}
        grant = ("manuel-b", "anilist-1", "episode-count")
        def delegated(user="manuel-b", action="episode-count"):
            return owner.request(user, "anilist-1", episode, action)

        assert delegated() == "denied"
        owner.allowed.add(grant)
        assert delegated() == "confirmed"
        assert delegated(action="rating") == delegated(user="other-user-b") == "denied"
        owner.allowed.remove(grant)
        assert delegated() == "denied" and len(service.writes) == 1
        print("PASS - mock AniList delegation limited to one user and action, then revoked.")
        service.writes.clear()
        owner.allowed.update((site, "trakt-1", "progress") for site in "abc")
        with ThreadPoolExecutor(3) as pool:
            jobs = [pool.submit(owner.request, site, "trakt-1", point, "progress", True)
                    for site, point in zip("abc", points)]
            assert all(job.result() == "uncertain" for job in jobs)
        assert len(service.writes) == 1
        owner.db.close()
        restarted = Sender(path, service)
        restarted.allowed.update(owner.allowed)
        assert restarted.request("c", "trakt-1", points[2], "progress") == "uncertain"
        # A lookup confirms the provider accepted it. No blind resend.
        restarted.confirm(service.writes[0])
        assert all(restarted.request(site, "trakt-1", point, "progress") == "confirmed"
                   for site, point in zip("abc", points))
        assert len(service.writes) == 1
        print("PASS - A, B and C share one progress ID. One mock write despite response loss and restart.")
        restarted.allowed.add(("c", "trakt-2", "progress"))
        assert restarted.request("c", "trakt-2", points[2], "progress") == "confirmed"
        replay = dict(points[0], Id=str(uuid.uuid4()))
        assert restarted.request("a", "trakt-1", replay, "progress") == "confirmed"
        assert len(service.writes) == 3
        restarted.db.close()
        print("PASS - another external account and a new viewing remain independent.")


if __name__ == "__main__":
    run()
