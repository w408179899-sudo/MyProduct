"""Run with python Build/test_combat_learning.py."""
import json
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


class CombatAudit(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.path = Path(temp.name) / "test db.db"
        self.db = sqlite3.connect(self.path)
        self.addCleanup(self.db.close)
        self.db.executescript("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE Battles(BattleId, EndedAt, ClassId, PlayerLevel, EntryId, TargetLevel,
                MaxHealth, DurationMs, Outcome, Contested, Steps);
            CREATE TABLE MonsterProfiles(EntryId,TargetLevel,Samples,MinHealth,MaxHealth,HealthSum,LastSeen);
            INSERT INTO MonsterProfiles VALUES (51772,12,1,250,250,250,127);
        """)
        self.step = dict(OffsetMs=5, Tick=1, Health=25, MaxHealth=250, Points=2, Energy=80,
                         Builder=1757, Finisher=6760, Candidates=[1757, 6760], Baseline=1757,
                         Suggested=6760, SpellId=6760, Reason="Finish", Feedback="confirmed",
                         Prediction="supported", Intervened=True, FeedbackMs=30)

    def insert(self, contested=0, **changes):
        self.db.execute("""INSERT INTO Battles VALUES (hex(randomblob(16)),127,4,13,51772,12,
                         250,1000,'kill',?,?)""", (contested, json.dumps([self.step | changes])))
        self.db.commit()

    def audit(self, *args, status=0):
        process = subprocess.run([sys.executable, Path(__file__).with_name("InspectCombatLearning.py"),
                                  self.path, *args], capture_output=True, text=True)
        self.assertEqual(process.returncode, status, process.stderr)
        self.assertNotIn("51772", process.stdout)
        return json.loads(process.stdout)

    def test_wal_snapshot_and_comparison(self):
        self.insert()
        self.insert(contested=1, Feedback="blocked", SpellId=0, Intervened=False, FeedbackMs=None)
        self.db.execute("DELETE FROM Battles")  # Uncommitted changes stay invisible.
        report = self.audit("--compare", self.path)
        self.assertEqual(report["current"]["outcomes"], {"kill": 2})
        self.assertEqual(report["current"]["interventions"], 1)
        self.assertEqual(report["current"]["confirmed_feedback_ms"]["median"], 30)
        self.assertEqual(report["current"]["predictions"]["supported"], 2)
        self.assertEqual(report["current"]["clean_kill_ms"], {"count": 1, "min": 1000, "median": 1000})
        self.assertEqual(report["current"]["profiles"], 1)
        self.assertEqual(report["current"]["covered_groups"], 1)
        self.assertEqual(report["comparison"]["matched_groups"], 1)

    def test_failed_qc_and_empty_snapshot(self):
        self.assertIsNone(self.audit()["current"]["clean_kill_ms"]["min"])
        self.insert(Feedback="interrupted", FeedbackMs=30, Intervened=False,
                    MaxHealth=0, Health=0, Builder=0, Finisher=0)
        self.assertEqual(self.audit()["current"]["feedback"], {"interrupted": 1})
        self.insert(Points=10)
        self.insert(OffsetMs=1001)
        self.insert(Health=260)
        self.insert(Feedback="other")
        self.assertEqual(self.audit(status=1)["current"]["invalid_battles"], 4)


if __name__ == "__main__":
    unittest.main()
