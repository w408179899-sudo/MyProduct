"""Merge reusable radar observations from a trusted local database into the shipped catalogs.

Usage: python Build/Export-RadarCatalog.py [--database PATH] [--check]
The input database is opened read-only. Account slots and player evidence stay local.
"""

import argparse
import gzip
import json
import math
import os
from pathlib import Path
import sqlite3
import uuid

WOW = Path(__file__).resolve().parents[1] / "Wow"
NPCS = WOW / "Infrastructure/Paths/CampNpcs.json.gz"
TAXIS = WOW / "Core/Hunting/TaxiStations.json"


def position(point):
    xyz = [point[k] for k in "XYZ"]
    if not any(xyz) or not all(type(v) in (float, int) and abs(v) < 20000 for v in xyz):
        raise ValueError(f"Invalid site position {xyz}")
    return xyz


def portable_site(row):
    # The runtime schema needs a stable key for reimport, never a live object handle.
    key = uuid.UUID(row["ObjectId"])
    if key.version != 5:
        key = uuid.uuid5(uuid.NAMESPACE_URL, f"wowwow/site/{row['MapId']}/{key}")
    if not row["EntryId"] or not row["Name"].strip():
        raise ValueError("Invalid NPC")
    return dict(ObjectId=str(key), EntryId=row["EntryId"], Name=row["Name"], MapId=row["MapId"],
                Position=dict(zip("XYZ", position(row["Position"]))), Services=row["Services"],
                ObservedAt=row.get("ObservedAt"))


def label_key(label):
    return ",".join(part.strip() for part in label.replace("，", ",").split(",")).casefold()


def merge_sites(packaged, observed):
    sites = {s["ObjectId"]: s for s in map(portable_site, packaged)}
    local = {s["ObjectId"]: s for s in map(portable_site, observed)}
    # A respawn can replace the object key. Only collapse a unique old position
    # absent from the new survey. Never merge two simultaneously visible NPCs.
    missing = {}
    for key in sites.keys() - local.keys():
        old = sites[key]
        missing.setdefault((old["MapId"], old["EntryId"]), []).append(old)
    for site in local.values():
        key = site["ObjectId"]
        stale = [s for s in missing.get((site["MapId"], site["EntryId"]), [])
                 if math.dist(position(s["Position"]), position(site["Position"])) <= 0.35]
        if len(stale) == 1 and (stale[0]["ObservedAt"] or "") < (site["ObservedAt"] or ""):
            sites.pop(stale[0]["ObjectId"], None)
        if key not in sites or (site["ObservedAt"] or "") > (sites[key]["ObservedAt"] or ""):
            sites[key] = site
    return sorted(sites.values(), key=lambda s: (s["MapId"], s["EntryId"], s["ObjectId"]))


def merge(db):
    tables = {r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='table'")}

    def read(table, columns):
        if table not in tables:
            return ()
        if table == "taxi_stations" and "landing" not in {r[1] for r in db.execute("PRAGMA table_info(taxi_stations)")}:
            columns = columns.replace("landing", "NULL")
        return db.execute(f"SELECT {columns} FROM {table}")

    replaced = {(m, str(uuid.UUID(seed))) for m, seed in read("npc_overrides", "map,seed")}
    packaged = json.loads(gzip.decompress(NPCS.read_bytes()))
    rows = merge_sites((s for s in packaged if (s["MapId"], s["ObjectId"]) not in replaced),
                       (json.loads(payload) for (payload,) in read("sites", "payload")))
    catalog = json.loads(TAXIS.read_text(encoding="utf-8"))
    stations = {(s["Map"], s["Entry"]): s for s in catalog["Stations"]}
    icons = {(i["Map"], i["Slot"], label_key(i["Label"])): i for i in catalog["Icons"]}
    flights = {(d["Map"], d["From"], d["To"]): d for d in catalog["Durations"]}
    for site in sorted(rows, key=lambda r: r["ObservedAt"] or ""):
        if "Flight" not in site["Services"]:
            continue
        m, entry = site["MapId"], site["EntryId"]
        station = stations.setdefault((m, entry), dict(Map=m, Entry=entry, Slot=0, Label="", English="",
                                                      Master=None, Landing=None, Bounds=None))
        station["Master"] = position(site["Position"])
    for m, entry, slot, label, landing in read("taxi_stations", "map,entry,slot,label,landing"):
        if (m, entry) not in stations:
            continue  # no known master to bind the observation to
        station = stations[m, entry]
        if slot > 0 and label and label.strip():
            same = label_key(label) in (label_key(station["Label"]), label_key(station["English"]))
            if not same or slot != station["Slot"]:
                station["Bounds"] = None
            station["Slot"] = slot
            if not same:
                station["Label"] = label
        if landing:
            try:
                station["Landing"] = position(json.loads(landing))
            except (KeyError, TypeError, ValueError):
                pass  # keep any complete packaged landing
    for table in ("taxi_icons", "taxi_hover"):
        for m, slot, label, x, y, w, h in read(table, "map,slot,label,x,y,width,height"):
            if (slot > 0 and label and label.strip() and 8 <= w <= 24 and 8 <= h <= 24 and
                    0 <= x <= 1280 - w and 0 <= y <= 720 - h):
                icons[m, slot, label_key(label)] = dict(Map=m, Slot=slot, Label=label, Bounds=[x,y,w,h])
    for station in stations.values():
        for label in (station["English"], station["Label"]):
            key = station["Map"], station["Slot"], label_key(label)
            if key in icons:
                station["Bounds"] = icons.pop(key)["Bounds"]
    for m, src, dst, sec in read("taxi_durations", "map,origin,destination,seconds"):
        if src != dst and 5 <= sec <= 1800:
            flights[m, src, dst] = dict(Map=m, From=src, To=dst, Seconds=sec)

    packed = gzip.compress(json.dumps(rows, ensure_ascii=False, separators=(",", ":")).encode(), mtime=0)
    groups = dict(Stations=stations, Icons=icons, Durations=flights)
    blocks = []
    for name, entries in groups.items():
        lines = [json.dumps(entries[k], ensure_ascii=False) for k in sorted(entries)]
        blocks.append('  "' + name + '": [\n    ' + ',\n    '.join(lines) + '\n  ]')
    print(f"{len(rows)} sites, {len(stations)} stations, {len(icons)} unbound icons, {len(flights)} flights")
    return {NPCS: packed, TAXIS: ('{\n' + ',\n'.join(blocks) + '\n}\n').encode()}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--database", type=Path, default=Path(os.getenv("LOCALAPPDATA", ".")) / "WOWwow/config/camp-npcs.db")
    parser.add_argument("--check", action="store_true", help="Fail if the package lacks observations")
    args = parser.parse_args()
    with sqlite3.connect(args.database.resolve().as_uri() + "?mode=ro", uri=True) as conn:
        conn.execute("BEGIN")
        files = merge(conn)
    for file, data in files.items():
        if file.read_bytes() == data:
            continue
        if args.check:
            raise SystemExit(f"Needs update: {file}")
        file.write_bytes(data)
