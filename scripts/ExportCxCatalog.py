"""Export complete plain-index Cx parameter sets from the local reference catalogue."""
from pathlib import Path
import json
import sqlite3
import base64

root = Path(__file__).resolve().parents[1]
database = root / "docs/引擎库/引擎库.sqlite3"
profiles = {}
neko_profiles = {}
with sqlite3.connect(database.as_uri() + "?mode=ro&immutable=1", uri=True) as db:
    def node(ref):
        row = db.execute("SELECT metadata FROM graph_node WHERE file='GameData/Formats.dat' AND id=?", (ref,)).fetchone()
        return json.loads(row[0])

    for title, details in db.execute("SELECT title, details FROM scheme_case WHERE tag='XP3' AND field='KnownSchemes' ORDER BY id"):
        value = json.loads(details).get("value", {})
        if isinstance(value, dict) and value.get("class") == "GameRes.Formats.KiriKiri.NekoWorksCrypt":
            seed, startup, obscured = node(value["ref"])["values"]
            key = base64.b64decode(node(seed["ref"])["rawLE"], validate=True)
            if len(key) >= 31 and not startup and not obscured:
                neko_profiles.setdefault(base64.b64encode(key[:31]).decode("ascii"), []).append(title)
        if not isinstance(value, dict) or value.get("class") != "GameRes.Formats.KiriKiri.CxEncryption":
            continue
        mask, offset, leaves, pairs, singles, table, _, startup, obscured = node(value["ref"])["values"]
        if not table or startup or obscured:
            continue
        key = (mask, offset, *(node(item["ref"])["rawLE"] for item in (leaves, pairs, singles, table)))
        profiles.setdefault(key, []).append(title)

data = [dict(mask=k[0], offset=k[1], leaves=k[2], pairs=k[3], singles=k[4], table=k[5], titles=v)
        for k, v in profiles.items()]
target = root / "src/BlueBox.Core/Profiles/Xp3Cx.json"
target.write_text(json.dumps(data, ensure_ascii=False, separators=(",", ":")), "utf-8")
target.with_name("Xp3Neko.json").write_text(json.dumps([dict(seed=k,titles=v) for k,v in neko_profiles.items()],ensure_ascii=False,separators=(",",":")),"utf-8")
print(len(data), "Cx and", len(neko_profiles), "NekoWorks parameter sets")
