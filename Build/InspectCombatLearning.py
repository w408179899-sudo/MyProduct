"""Inspect aggregate counts in one committed, read-only snapshot per SQLite file.

python Build/InspectCombatLearning.py combat-learning.db
python Build/InspectCombatLearning.py trial.db --compare baseline.db

Exit 0 on valid data (including an empty database), 1 on invalid records, 2 on file/schema errors.
"""
import argparse
from collections import Counter, defaultdict
from contextlib import closing
import json
import math
from pathlib import Path
import re
import sqlite3
from statistics import median


def valid_step(step, previous, duration):
    keys = ("OffsetMs", "Tick", "Health", "MaxHealth", "Points", "Energy",
            "Builder", "Finisher", "Baseline", "Suggested", "SpellId")
    if not isinstance(step, dict) or any(type(step.get(k)) is not int or step[k] < 0 for k in keys):
        return False
    candidates = step.get("Candidates", [])
    distance = step.get("Distance")
    delay = step.get("FeedbackMs")
    return (previous <= step["OffsetMs"] <= duration and step["Points"] <= 5
            and (not step["MaxHealth"] or step["Health"] <= step["MaxHealth"])
            and step.get("Feedback") in ("confirmed", "no_effect", "pending", "blocked", "kill_pending", "interrupted")
            and (step["SpellId"] > 0 or step["Feedback"] == "blocked")
            and isinstance(step.get("Reason"), str)
            and isinstance(step.get("Intervened", False), bool)
            and (delay is None or type(delay) is int and delay >= 0)
            and isinstance(candidates, list) and all(type(x) is int and x > 0 for x in candidates)
            and (distance is None or type(distance) in (int, float) and 0 <= distance < math.inf))


def parse_steps(row):
    if (row["Outcome"] not in ("kill", "abandoned", "interrupted", "death", "claimed", "defense_switch",
                               "stalled", "session_changed", "cancelled", "unsafe_area", "outside_area",
                               "target_missing", "stopped")
            or row["Contested"] not in (0, 1)
            or any(type(row[k]) is not int or row[k] < 0 for k in
                   ("ClassId", "EntryId", "MaxHealth", "DurationMs", "EndedAt"))
            or any(row[k] is not None and type(row[k]) is not int for k in ("TargetLevel", "PlayerLevel"))):
        return None
    try:
        steps = json.loads(row["Steps"])
    except (TypeError, ValueError, RecursionError):
        return None
    if not isinstance(steps, list):
        return None
    previous = 0
    for step in steps:
        if not valid_step(step, previous, row["DurationMs"]):
            return None
        previous = step["OffsetMs"]
    return steps


def times(values):
    return {"count": len(values), "min": min(values, default=None), "median": median(values) if values else None}


def label(value):
    return value if isinstance(value, str) and re.fullmatch("[A-Za-z_]{1,48}", value) else "other"


def inspect(path):
    outcomes, feedback, reasons, ranks, points, predictions = (Counter() for _ in range(6))
    invalid = contested = interventions = confirmed = alternatives = rows = 0
    groups = defaultdict(list)
    clean, delays = [], []
    observed, covered = set(), set()
    with closing(sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        db.row_factory = sqlite3.Row
        db.execute("PRAGMA query_only=ON")
        db.execute("PRAGMA trusted_schema=OFF")
        db.execute("BEGIN")  # Include committed WAL records without copying the live database.
        profiles = db.execute("SELECT COUNT(*) FROM MonsterProfiles").fetchone()[0]
        for row in db.execute("""SELECT EndedAt,ClassId,PlayerLevel,EntryId,TargetLevel,MaxHealth,
                                        DurationMs,Outcome,Contested,Steps,
                                        EXISTS(SELECT 1 FROM MonsterProfiles p WHERE p.EntryId=b.EntryId
                                            AND p.TargetLevel=b.TargetLevel) AS Covered FROM Battles b"""):
            rows += 1
            steps = parse_steps(row)
            if steps is None:
                invalid += 1
                continue
            outcomes[row["Outcome"]] += 1
            contested += row["Contested"]
            if row["EntryId"] and row["TargetLevel"]:
                key = row["EntryId"], row["TargetLevel"]
                observed.add(key)
                if row["Covered"]:
                    covered.add(key)
            if row["Outcome"] == "kill" and not row["Contested"] and row["DurationMs"] > 0:
                clean.append(row["DurationMs"])
                group = tuple(row[k] for k in ("ClassId", "PlayerLevel", "EntryId", "TargetLevel", "MaxHealth"))
                if all(x and x > 0 for x in group):
                    groups[group].append(row["DurationMs"])
            for step in steps:
                ranks[f'{step["Builder"]}/{step["Finisher"]}'] += 1
                points[str(step["Points"])] += 1
                feedback[step["Feedback"]] += 1
                reasons[label(step["Reason"])] += 1
                if step.get("Prediction"):
                    predictions[label(step["Prediction"])] += 1
                if step["Feedback"] == "confirmed" and step.get("FeedbackMs") is not None:
                    delays.append(step["FeedbackMs"])
                if step["Suggested"] and step["Suggested"] != step["Baseline"]:
                    alternatives += 1
                    if step.get("Intervened") and step["SpellId"] == step["Suggested"] and step["Feedback"] != "blocked":
                        interventions += 1
                        confirmed += step["Feedback"] == "confirmed"
    return dict(battles=rows, invalid_battles=invalid, outcomes=outcomes, contested=contested,
                profiles=profiles, observed_groups=len(observed), covered_groups=len(covered),
                clean_kill_ms=times(clean), confirmed_feedback_ms=times(delays), steps=sum(ranks.values()),
                predictions=predictions,
                ranks=ranks, points=points, feedback=feedback, reasons=reasons,
                alternate_proposals=alternatives, interventions=interventions,
                confirmed_interventions=confirmed), groups


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("database", type=Path)
    parser.add_argument("--compare", type=Path)
    args = parser.parse_args()
    try:
        current, a = inspect(args.database)
        report = {"current": current, "note": "Observed encounter times only. No causal efficiency estimate."}
        invalid = current["invalid_battles"]
        if args.compare:
            report["reference"], b = inspect(args.compare)
            invalid += report["reference"]["invalid_battles"]
            matched = a.keys() & b.keys()
            report["comparison"] = dict(
                matched_groups=len(matched),
                matched_on="class, player level, entry, target level, maximum health",
                current_ms=times([v for k in matched for v in a[k]]),
                reference_ms=times([v for k in matched for v in b[k]]))
    except (OSError, sqlite3.Error) as error:
        parser.error(f"Cannot inspect combat schema ({type(error).__name__}).")
    print(json.dumps(report, indent=2, sort_keys=True))
    return int(invalid > 0)


if __name__ == "__main__":
    raise SystemExit(main())
