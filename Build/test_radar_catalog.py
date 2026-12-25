"""Portable site merge regression. Run with python Build/test_radar_catalog.py."""
import runpy
import json
import gzip
import sqlite3
import tempfile
import unittest
import uuid
from pathlib import Path


class SiteMerge(unittest.TestCase):
    def setUp(self):
        self.module = runpy.run_path(str(Path(__file__).with_name("Export-RadarCatalog.py")))
        self.db = sqlite3.connect(":memory:")
        self.addCleanup(self.db.close)
        self.db.execute("CREATE TABLE sites(payload TEXT)")

    def test_legacy_tables(self):
        self.db.execute("CREATE TABLE taxi_stations(map, entry, slot, label)")
        self.db.execute("INSERT INTO taxi_stations VALUES (0, 1573, 33, 'Ironforge, Dun Morogh')")
        stations = self.export()["Stations"]
        self.assertEqual(next(s for s in stations if s["Entry"] == 1573)["Slot"], 33)

    def test_relocated_override(self):
        path = self.module["NPCS"]
        original = next(s for s in json.loads(gzip.decompress(path.read_bytes())) if s["EntryId"] == 8720)
        moved = dict(original, ObjectId=str(uuid.uuid4()), Position=dict(original["Position"], X=-4943))
        self.db.execute("CREATE TABLE npc_overrides(map,seed)")
        self.db.execute("INSERT INTO npc_overrides VALUES (?,?)", (original["MapId"], uuid.UUID(original["ObjectId"]).hex))
        self.db.execute("INSERT INTO sites VALUES (?)", (json.dumps(moved),))
        rows = json.loads(gzip.decompress(self.module["merge"](self.db)[path]))
        self.assertEqual([s["Position"] for s in rows if s["EntryId"] == 8720], [moved["Position"]])

    def export(self):
        return json.loads(self.module["merge"](self.db)[self.module["TAXIS"]])

    def test_reexport(self):
        self.db.executescript("""
            CREATE TABLE taxi_stations(map, entry, slot, label, landing);
            CREATE TABLE taxi_icons(map, slot, label, x, y, width, height);
            CREATE TABLE taxi_hover(map, entry, slot, label, x, y, width, height);
            CREATE TABLE taxi_durations(map, origin, destination, seconds);
            INSERT INTO taxi_stations VALUES (0,1573,4,'Ironforge,Dun Morogh','{"X":999}');
            INSERT INTO taxi_stations VALUES (0,888888,8,'Lost station',NULL);
            INSERT INTO taxi_icons VALUES (0,4,'Ironforge,Dun Morogh',321,218,15,15);
            INSERT INTO taxi_hover VALUES (0,1573,4,'铁炉堡，丹莫罗',9999,9999,15,15);
        """)
        data = self.export()
        city = next(s for s in data["Stations"] if s["Entry"] == 1573)
        self.assertEqual(city["Label"], "铁炉堡，丹莫罗")
        self.assertEqual(city["Bounds"], [321,218,15,15])
        self.assertLess(city["Landing"][0], -4800)
        self.assertFalse(any(s["Entry"] == 888888 for s in data["Stations"]))
        merge = self.module["merge"]
        with tempfile.TemporaryDirectory() as tmp:
            for key in ("NPCS", "TAXIS"):
                p = Path(tmp, key)
                p.write_bytes(self.module[key].read_bytes())
                merge.__globals__[key] = p
            first = merge(self.db)
            for path, contents in first.items():
                path.write_bytes(contents)
            self.assertEqual(merge(self.db), first)

    def test_rotated_spawn(self):
        module = runpy.run_path(str(Path(__file__).with_name("Export-RadarCatalog.py")))
        old = dict(ObjectId=str(uuid.uuid4()), EntryId=8720, MapId=0, Name="雷姆斯",
                   Position=dict(X=-4963.188, Y=-904.619, Z=505.0868), Services="Auction",
                   ObservedAt="2026-12-24T02:23:54+00:00")
        new = dict(old, ObjectId=str(uuid.uuid4()), Position=dict(old["Position"], Z=505.0867),
                   ObservedAt="2026-12-25T00:49:59+00:00")
        combine = module["merge_sites"]
        self.assertEqual(combine([old], [new]), [module["portable_site"](new)])
        self.assertEqual(len(combine([], [old, new])), 2)  # both present in one survey
        self.assertEqual(len(combine([old], [dict(new, MapId=1)])), 2)


if __name__ == "__main__":
    unittest.main()
