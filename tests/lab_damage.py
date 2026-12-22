"""Host only, on stopped lab A. Simulates a damaged account file, an interrupted import and an old backup."""
import json
import shutil
import sys
import uuid
from pathlib import Path

root = Path(__file__).resolve().parents[1] / ".work" / "cluster"
keys = root / "a" / "keys"
if (keys.resolve() != keys or not json.loads((root / "compose.json").read_text())["name"].startswith("jpsync-local-")
        or json.loads((keys / "sync.json").read_text())["Providers"]["TraktId"] != "fixture-client"):
    raise RuntimeError("Not the disposable test cluster")
saved = root / "a" / "sync-backup.json"


def linked():
    files = [f for f in (keys / "sync").glob("*.json") if json.loads(f.read_text())["Links"]]
    if len(files) != 1 or files[0].resolve() != files[0]:
        raise RuntimeError("Expected exactly one linked account on A")
    return files[0]


step = sys.argv[1]
if step == "save":
    account = linked()
    shutil.copyfile(account, saved)
    saved.with_suffix(".name").write_text(account.name)
elif step == "break":
    linked().write_text("{")
    batches = [(f, json.loads(f.read_text())) for f in (keys / "imports").rglob("*.json")]
    file, batch = max((b for b in batches if b[1]["Agent"] == "Letterboxd" and b[1]["Status"] == "Applied"),
                      key=lambda b: b[1]["Created"])
    # The second title was applied before the interruption and then deleted from the library.
    gone = dict(batch["Rows"][0], Id=str(uuid.uuid4()), Title="Deleted")
    batch.update(Status="Undoing", Rows=[batch["Rows"][0], gone], Attempted=2)
    file.write_text(json.dumps(batch))
elif step == "restore":
    shutil.copyfile(saved, keys / "sync" / saved.with_suffix(".name").read_text())
else:
    raise SystemExit("Use save, break or restore")
