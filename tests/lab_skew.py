"""Backdate only the synthetic progress event on stopped lab C. Never change host time."""
from datetime import datetime, timedelta
import json
from pathlib import Path

root = Path(__file__).resolve().parents[1] / ".work" / "cluster"
keys = root / "c" / "keys"
if (keys.resolve() != keys or json.loads((root / "compose.json").read_text())["name"] != "jpsync-local-check"
        or json.loads((keys / "sync.json").read_text())["Providers"]["TraktId"] != "fixture-client"):
    raise RuntimeError("Not the disposable test cluster")
matches = []
for file in (keys / "sync").glob("*.json"):
    if file.resolve() != file:
        raise RuntimeError("Unexpected lab path")
    account = json.loads(file.read_text())
    for point in account["Local"].values():
        if (point["Origin"] == account["Node"] and point["Media"]["Ids"].get("Tmdb") == "67890"
                and point["Position"] == 27000000000 and not point["Historical"]):
            matches.append((file, account, point))
if len(matches) != 1:
    raise RuntimeError("Expected exactly one synthetic resume point on C")
file, account, point = matches[0]
point["At"] = (datetime.fromisoformat(point["At"]) - timedelta(minutes=13)).isoformat()
file.write_text(json.dumps(account))
