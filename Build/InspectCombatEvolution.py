"""Read one committed combat snapshot and print anonymous diagnostic aggregates.

python Build/InspectCombatEvolution.py combat-learning.db --window-minutes 60 --min-samples 8
Optional --since-ms inclusive, --until-ms exclusive, both UTC Unix milliseconds.
Returns 0 on success, 1 for invalid battles, 2 for file/schema or usage errors.
"""
from __future__ import annotations

import argparse
from collections import Counter, defaultdict
from contextlib import closing
from dataclasses import dataclass
from decimal import Decimal
import json
import math
from pathlib import Path
import sqlite3
from statistics import mean, median, variance
from uuid import UUID


STAGES = {"target", "approach", "opening", "melee", "pursuit", "wait", "sequence"}
REASONS = {"unsupported", "unavailable", "unsafe", "duplicate_option", "already_decided", "frozen",
           "capacity", "warmup", "shadow", "budget", "quarantined", "control", "trial", "stable", "holdout",
           "reserved"}
SEQUENCE_REASONS = REASONS | {"observe", "inference_timeout"}
RESULTS = {"planned", "confirmed", "blocked", "aborted", "pending", "no_effect", "interrupted", "kill_pending", "expired"}
LABELS = {"throw", "approach", "chase", "build", "finish", "strike", "brief_wait", "near", "far"}
PAIRS = (("control", "trial"), ("holdout", "stable"))


def require(ok):
    if not ok:
        raise ValueError("invalid record")


def integer(n):
    return type(n) is int and 0 <= n < 2**63


def text(value):
    return isinstance(value, str) and 0 < len(value) <= 512


def validate_action(a, row):
    c = a["Choice"]
    available = c["Candidates"]
    require(UUID(c["BattleId"]) == UUID(row["BattleId"]) and c["Stage"] in STAGES
            and c["Reason"] in REASONS and a["Result"] in RESULTS and text(c["Context"])
            and integer(c["Revision"]) and integer(a["AtMs"]) and a["AtMs"] <= row["DurationMs"]
            and type(c["Probability"]) in (float, int) and 0 < c["Probability"] <= 1
            and isinstance(available, list) and 1 <= len(available) <= 8 and all(map(text, available))
            and len(set(available)) == len(available)
            and all(c[k] in available for k in ("Selected", "Suggested", "Baseline")))
    changed = c["Baseline"] != c["Selected"]
    guided, credits = c.get("Guided", False), c.get("SharedCredits")
    require(type(guided) is bool and (credits is None or c["Stage"] == "sequence" and integer(credits) and credits <= 9))
    if guided:
        require(c["Stage"] == "sequence" and c["Reason"] in ("trial", "control")
                and credits == 9 and c["Probability"] == .5 and len(available) == 2)
    if c["Reason"] == "reserved":
        require(c["Probability"] == 1)
    if c["Stage"] == "sequence":
        require(all(n.isascii() and n.isdecimal() and 0 < int(n) < 2**32 and str(int(n)) == n for n in available))
    require(a["Changed"] is changed and changed == (c["Reason"] in ("trial", "stable"))
            and c["Trial"] is (c["Reason"] == "trial")
            and (not changed or c["Selected"] == c["Suggested"])
            and (c["Reason"] not in ("trial", "control", "holdout", "stable")
                 or len(available) > 1 and c["Probability"] < 1))
    for ms in (c.get("ExpectedMs"), c.get("BaselineMs"), a.get("ObservedMs")):
        require(ms is None or type(ms) in (int, float) and 0 < ms < 2**63)
    a["_confirmed"] = a["Result"] == "confirmed"


@dataclass
class SequenceEvidence:
    trace: dict
    estimates: dict
    submitted: bool
    confirmed: bool
    intervention: bool
    continuation_match: bool | None

    def expected(self, key):
        return self.estimates.get(self.trace[key], {}).get("ExpectedMs")

    def error(self):
        expected = self.expected("Actual")
        observed = self.trace.get("ObservedMs")
        if self.confirmed and expected is not None and observed is not None:
            return abs(expected - observed)

    def comparable_alternative(self):
        # TrySequence considers the fastest predicted alternative, then checks
        # its sample count. Random assignment is evaluated separately.
        base = self.estimates.get(self.trace["Baseline"])
        if not base or base["Samples"] < 3 or base.get("ExpectedMs") is None:
            return None
        best = min((e for e in self.estimates.values() if e is not base and e.get("ExpectedMs") is not None),
                   key=lambda e: e["ExpectedMs"], default=None)
        return best if best and best["Samples"] >= 3 else None


def valid_sequence_step(step):
    if not step["SpellId"] or step.get("Acknowledged") is False or step.get("Exclusion") is not None:
        return False
    for key, low, high in (("Tick", 1, 2**32-1), ("OffsetMs", 0, 2**31-1), ("Health", 1, 1_000_000),
                           ("MaxHealth", 1, 1_000_000), ("Points", 0, 5), ("Energy", 0, 1000)):
        if key in step and (not integer(step[key]) or not low <= step[key] <= high):
            return False
    return step.get("Health", 0) <= step.get("MaxHealth", 1_000_000)


def confirmed_chain(steps):
    # A failed, excluded or distant step breaks a sequence. Never skip over one
    # to make the forecast appear to match a later skill.
    for i, s in enumerate(steps):
        if s["Feedback"] != "confirmed" or not valid_sequence_step(s):
            return False
        if i:
            previous = steps[i-1]
            if ("OffsetMs" in s and "OffsetMs" in previous and not 0 < s["OffsetMs"]-previous["OffsetMs"] <= 8000
                    or "Tick" in s and "Tick" in previous and not 0 < (s["Tick"]-previous["Tick"]) % 2**32 <= 8000
                    or previous.get("MaxHealth") != s.get("MaxHealth")
                    or "Health" in s and "Health" in previous and s["Health"] > previous["Health"]):
                return False
    return True


def parse_sequences(t, steps, duration, clean_kill):
    def spell(n):
        return integer(n) and 0 < n < 2**32

    def chain(seq, limit):
        return isinstance(seq, list) and len(seq) <= limit and all(map(spell, seq))

    def valid_time(ms):
        return ms is None or type(ms) in (int, float) and 0 < ms < 2**63

    actions = {i: a for i, a in enumerate(t["Actions"]) if a["Choice"]["Stage"] == "sequence"}
    guided = {i for i, a in actions.items() if a["Choice"].get("Guided")}
    if guided:
        # A control assignment consumes the turn even though it keeps the baseline.
        require(sum(a["Choice"]["Reason"] in ("trial", "control", "stable", "holdout")
                    for a in t["Actions"]) == 1)
    for a in actions.values():
        a["_confirmed"] = a["_submitted"] = a["_timing_only"] = False
    if "Sequences" not in t:
        require(not guided)
        return None
    traces = t["Sequences"]
    require(isinstance(traces, list) and len(traces) <= 24)
    evidence, linked, associated = [], set(), set()
    for d in traces:
        require(chain(d["Prefix"], 3) and text(d["Reason"]) and d["Result"] in RESULTS
                and all(spell(d[k]) or type(d[k]) is int and d[k] == 0
                        for k in ("Baseline", "Suggested", "Selected", "Actual"))
                and integer(d["AtMs"]) and d["AtMs"] <= duration and valid_time(d.get("ObservedMs"))
                and isinstance(d["Estimates"], list) and len(d["Estimates"]) <= 8)
        estimates = {}
        for e in d["Estimates"]:
            require(spell(e["SpellId"]) and e["SpellId"] not in estimates
                    and integer(e["Samples"]) and e["Samples"] < 2**31
                    and integer(e.get("MatchedDepth", 0)) and e.get("MatchedDepth", 0) <= len(d["Prefix"])
                    and integer(e.get("LocalSamples", 0)) and e.get("LocalSamples", 0) <= e["Samples"]
                    and integer(e.get("TimingSamples", 0)) and e.get("TimingSamples", 0) <= e["Samples"]
                    and chain(e["Continuation"], 2) and valid_time(e.get("ExpectedMs")))
            estimates[e["SpellId"]] = e
        discovery = d.get("Discovery")
        if discovery is not None:
            require(type(discovery["Eligible"]) is bool
                    and all(integer(discovery[k]) and discovery[k] < 2**31
                            for k in ("LocalBuilders", "LocalFinishers", "Followups"))
                    and discovery["Followups"] <= discovery["LocalFinishers"])
            if discovery["Eligible"]:
                require(discovery["LocalBuilders"] >= 1 and discovery["LocalFinishers"] >= 3
                        and discovery["Followups"] >= 1)
        matches = [i for i, a in actions.items() if a["AtMs"] == d["AtMs"]
                   and a["Choice"]["Baseline"] == str(d["Baseline"])]
        # Earlier traces did not have ActionIndex. A present null explicitly means no authorization.
        key = d.get("ActionIndex", matches[0] if len(matches) == 1 else None)
        if key is not None:
            require(integer(key) and key in matches and key not in associated)
            associated.add(key)
            actions[key]["_prefix"] = tuple(d["Prefix"])
            actions[key]["_discovery_eligible"] = discovery is not None and discovery["Eligible"]
            if key in guided:
                require(actions[key]["_discovery_eligible"])
        action = actions.get(key)
        idx = d.get("StepIndex")
        if idx is not None:
            require(integer(idx) and idx < len(steps) and idx not in linked
                    and steps[idx]["SpellId"] == d["Actual"])
            linked.add(idx)
        submitted = bool(d["Actual"] and idx is not None)
        timing = d.get("TimingOnly", False)
        drift = d.get("StateChanged", False)
        require(type(drift) is bool)
        if action:
            action["_state_changed"] = drift
        if drift:
            require(submitted and not timing and d.get("ObservedMs") is None)
            if action:
                require(action["Result"] in ("aborted", "expired") and action.get("ObservedMs") is None)
        require(type(timing) is bool and (d.get("ObservedMs") is None or timing or d["Result"] == "confirmed"))
        if timing:
            # This labels how soon the fight ended. It cannot confirm that
            # the submitted finisher hit, caused damage or killed the target.
            require(clean_kill and submitted and idx == len(steps)-1
                    and steps[idx]["Feedback"] == d["Result"] == "kill_pending"
                    and steps[idx].get("Acknowledged") is True and valid_sequence_step(steps[idx])
                    and integer(steps[idx]["OffsetMs"])
                    and 1 <= duration-steps[idx]["OffsetMs"] <= 1000
                    and d.get("ObservedMs") == duration-steps[idx]["OffsetMs"])
        confirmed = intervention = False
        match = None
        if submitted:
            step = steps[idx]
            if d.get("ObservedMs") is not None and "OffsetMs" in step:
                # FinishSequences labels remaining combat time from the issued
                # step, independently of the longer stage and cycle clocks.
                require(integer(step["OffsetMs"]) and step["OffsetMs"] <= duration
                        and d["ObservedMs"] == min(20_000, max(1, duration-step["OffsetMs"])))
            prefix = steps[max(0, idx-len(d["Prefix"])):idx]
            verified = [s["SpellId"] for s in prefix] == d["Prefix"] and confirmed_chain(prefix)
            confirmed = verified and d["Result"] == "confirmed" and confirmed_chain(prefix + [step])
            if action:
                c = action["Choice"]
                if (c["Reason"] == d["Reason"] and step.get("Baseline", d["Baseline"]) == d["Baseline"]
                        and c["Selected"] == str(d["Selected"]) and d["Selected"] == d["Actual"]):
                    action["_submitted"] = (action["Result"] not in ("planned", "blocked", "expired")
                                            and (not action["Changed"] or step.get("Intervened") is True))
                    action["_timing_only"] = action["_submitted"] and timing
                    intervention = (verified and action["Changed"] and step.get("Intervened") is True
                                    and action["Result"] == d["Result"])
                    if not action["Changed"] or intervention:
                        action["_confirmed"] = confirmed and action["Result"] == "confirmed"
                    # Keep raw feedback visible even if it cannot be attributed to
                    # this comparison. A later untracked intervention also changes
                    # the observed time to kill.
                    options = {int(x) for x in c["Candidates"]}
                    offered = step.get("Candidates")
                    if (action["_submitted"] and action["_confirmed"] and not drift
                            and action.get("ObservedMs") is not None and d.get("ObservedMs") is not None
                            and step.get("Acknowledged") is True and all(s.get("Acknowledged") is True for s in prefix)
                            and step.get("Intervened", False) is action["Changed"]
                            and not any(s.get("Intervened") for j, s in enumerate(steps) if j != idx)
                            and options == estimates.keys()
                            and (offered is None or isinstance(offered, list)
                                 and all(map(spell, offered)) and set(offered) == options)):
                        action["_sequence_ms"] = d["ObservedMs"]
            continuation = estimates.get(d["Actual"], {}).get("Continuation")
            if confirmed and continuation:
                following = steps[idx+1:idx+1+len(continuation)]
                if len(following) == len(continuation) and confirmed_chain([step] + following):
                    match = [s["SpellId"] for s in following] == continuation
        evidence.append(SequenceEvidence(d, estimates, submitted, confirmed, intervention, match))
    require(guided <= associated)
    return evidence


@dataclass
class Fight:
    ended: int
    window: int
    role: str
    monster: int
    gear: str
    conditions: tuple
    outcome: str
    contested: bool
    added: bool
    cycle: int
    spells: tuple
    actions: list
    sequences: list | None

    @property
    def comparable(self):
        cls, level, loadout, _, _, target_level, monster, health = self.conditions
        return all((cls, level, loadout, target_level, monster, health)) and loadout != "unknown"

    def discovery_scope(self, action):
        return bool(self.comparable and self.gear and self.conditions[4] is not None and action.get("_prefix"))

    def eligible(self, action):
        return (self.cycle and action["_confirmed"]
                and (action["Choice"]["Stage"] != "sequence" or "_sequence_ms" in action)
                and (not action["Choice"].get("Guided") or self.discovery_scope(action))
                and not any(a["Changed"] and a is not action for a in self.actions))


def parse(row, width):
    t = json.loads(row["Data"])
    steps = json.loads(row["Steps"])
    require(integer(t["Format"]) and t["Format"] == 1 and t["Version"] == "combat-policy-v1"
            and row["EndedAt"] == row["TimelineAt"] and text(row["Scope"])
            and row["ProfileClass"] == row["ClassId"] and row["ProfileVersion"].startswith(t["Version"] + "-"))
    require(all(integer(row[k]) for k in ("ClassId", "EntryId", "EndedAt", "MaxHealth", "DurationMs"))
            and all(row[k] is None or integer(row[k]) for k in ("PlayerLevel", "TargetLevel"))
            and row["Outcome"] in ("kill", "abandoned", "interrupted", "death", "claimed", "defense_switch",
                                   "stalled", "session_changed", "cancelled", "unsafe_area", "outside_area",
                                   "target_missing", "stopped")
            and row["Contested"] in (0, 1) and isinstance(t["Loadout"], str)
            and (t.get("Equipment") is None or text(t["Equipment"]))
            and (t.get("Map") is None or integer(t["Map"])))
    # End(defer) serializes before the later defense outcome is known.
    # This excluded record has no settled cycle and contributes only to diagnostics.
    deferred = (t.get("Exclusion") == "deferred_defense" and row["Contested"] == 1
                and row["Outcome"] in ("kill", "interrupted") and not t["Clean"] and not t["Complete"]
                and t["CycleMs"] == t["PostMs"] == t.get("CareMs", 0) == t.get("LootMs", 0) == 0
                and (not steps or steps[0].get("Exclusion") == "deferred_defense"))
    require(all(type(t[k]) is bool for k in ("Clean", "Complete", "AddedEnemy"))
            and all(integer(t[k]) for k in ("CycleMs", "SearchMs", "SelectionMs", "PostMs"))
            and (deferred or t["CycleMs"] == t["SearchMs"] + t["SelectionMs"] + row["DurationMs"] + t["PostMs"])
            and isinstance(steps, list) and len(steps) <= 128
            and isinstance(t["Actions"], list) and len(t["Actions"]) <= 8)
    stages = set()
    for a in t["Actions"]:
        validate_action(a, row)
        stage = a["Choice"]["Stage"]
        key = (stage, a["Choice"]["Context"] if stage == "sequence" else None)
        require(key not in stages)
        stages.add(key)
    require(sum(a["Changed"] for a in t["Actions"]) <= 1)
    require(all(integer(s["SpellId"]) and s["Feedback"] in RESULTS
                and (s["Feedback"] != "confirmed" or s["SpellId"]) for s in steps))
    spells = tuple(s["SpellId"] for s in steps if s["Feedback"] == "confirmed")
    gear = t.get("Equipment")
    condition = (row["ClassId"], row["PlayerLevel"], t["Loadout"], gear, t.get("Map"), row["TargetLevel"],
                 row["EntryId"], row["MaxHealth"])
    clean = (t["Clean"] and row["Outcome"] == "kill" and not row["Contested"]
             and not t["AddedEnemy"] and row["DurationMs"] > 0 and not t.get("Exclusion"))
    return Fight(row["EndedAt"], row["EndedAt"] // width, row["Scope"], row["EntryId"], gear, condition,
                 row["Outcome"], bool(row["Contested"]), t["AddedEnemy"], t["CycleMs"] if clean and t["Complete"] else 0,
                 spells, t["Actions"], parse_sequences(t, steps, row["DurationMs"], clean))


def times(values):
    x = sorted(values)
    n = len(x)
    return dict(count=n, total=round(sum(x), 2), mean=round(mean(x), 2) if n else None,
                median=round(median(x), 2) if n else None, p95=round(x[math.ceil(.95*n)-1], 2) if n else None,
                slowest_decile_mean=round(mean(x[-math.ceil(n/10):]), 2) if n else None)


def timing_only_summary(evidence):
    pending = [s for s in evidence if s.trace.get("TimingOnly")]
    errors = [abs(s.expected("Actual") - s.trace["ObservedMs"])
              for s in pending if s.expected("Actual") is not None]
    return dict(timing_only_labels=len(pending),
                timing_only_observed_ms=times(s.trace["ObservedMs"] for s in pending),
                timing_only_prediction_errors_ms=times(errors))


def accuracy(fights):
    errors = []
    for f in fights:
        for a in f.actions:
            c = a["Choice"]
            expected = c.get("ExpectedMs" if c["Selected"] == c["Suggested"] else "BaselineMs")
            if f.eligible(a) and expected is not None and a.get("ObservedMs") is not None:
                errors.append(abs(expected - a["ObservedMs"]))
    return dict(battles=len(fights), missing_equipment=sum(not f.gear for f in fights),
                **timing_only_summary(s for f in fights for s in f.sequences or []),
                cycle_ms=times(f.cycle for f in fights if f.cycle), prediction_errors_ms=times(errors),
                sequence_prediction_errors_ms=times(s.error() for f in fights if f.cycle
                                                    for s in f.sequences or [] if s.error() is not None))


def split_time(fights):
    # Whole battles in timestamp order. Move a tie as one block into the later slice.
    cut = len(fights)*4 // 5
    while cut and fights[cut-1].ended == fights[cut].ended:
        cut -= 1
    early, late = fights[:cut], fights[cut:]
    unseen = {}
    for name, attr in (("equipment", "gear"), ("monster", "monster"), ("role", "role")):
        seen = {getattr(f, attr) for f in early if getattr(f, attr)}
        unseen[name] = accuracy([f for f in late if getattr(f, attr) and getattr(f, attr) not in seen] if seen else [])
        unseen[name]["reference_available"] = bool(seen)
    prefixes = {(f.role, tuple(s.trace["Prefix"])) for f in early for s in f.sequences or []}
    novel = [(i, f, s) for i, f in enumerate(late) for s in f.sequences or []
             if prefixes and (f.role, tuple(s.trace["Prefix"])) not in prefixes]
    unseen["prefix"] = dict(reference_available=bool(prefixes), battles=len({i for i, _, _ in novel}),
                            **timing_only_summary(s for _, _, s in novel),
                            decisions=len(novel), prediction_errors_ms=times(
                                s.error() for _, f, s in novel if f.cycle and s.error() is not None))
    return dict(earlier=accuracy(early), later=accuracy(late), unseen=unseen)


def distribution(labels):
    counts = Counter(labels)
    total = sum(counts.values())
    entropy = sum(-n/total * math.log2(n/total) for n in counts.values())
    return dict(count=total, distinct=len(counts), entropy_bits=round(entropy, 4), distribution=counts)


def discovery_progress(actions, minimum, alias, first_window):
    # Scope matches the binary comparison report. Never use a passive estimate,
    # a different assignment probability, or an unrelated context as a control.
    groups = {}
    missing = 0
    for f, a in actions:
        c = a["Choice"]
        guided = c.get("Guided", False)
        if not guided and (c["Reason"] not in ("warmup", "shadow", "budget", "reserved")
                           or c["Probability"] != 1 or not f.eligible(a)):
            continue
        if not f.discovery_scope(a):
            missing += int(guided)
            continue
        cohort = (f.conditions, c["Context"], tuple(sorted(c["Candidates"])), a["_prefix"])
        key = (f.role, f.window, c["Revision"], c["Baseline"], cohort)
        arms = groups.setdefault(key, defaultdict(list))
        label = c["Reason"] if guided else "observed_baseline"
        # A rejected or unconfirmed assignment still identifies an open comparison.
        samples = arms[label]
        if f.eligible(a):
            samples.append(a)

    def arm(actions, randomized=True):
        n = len(actions)
        stats = dict(count=n, mean_remaining_ms=round(mean(a["_sequence_ms"] for a in actions), 2) if n else None,
                     mean_stage_ms=round(mean(a["ObservedMs"] for a in actions), 2) if n else None)
        if randomized:
            stats["needed"] = max(0, minimum-n)
        return stats

    details = []
    for (role, window, revision, baseline, cohort), arms in groups.items():
        if "trial" not in arms and "control" not in arms:
            continue
        details.append(dict(role=alias("role", role), window=window-first_window, revision=revision,
                            cohort=alias("cohort", cohort), baseline=alias("option", baseline),
                            trial=arm(arms["trial"]), control=arm(arms["control"]),
                            observed_baseline=arm(arms["observed_baseline"], False)))
    balances = [min(g["trial"]["count"], g["control"]["count"]) for g in details]
    return dict(groups=details, missing_scope=missing,
                with_reference=sum(g["observed_baseline"]["count"] > 0 for g in details),
                with_both_arms=sum(n > 0 for n in balances), at_minimum=sum(n >= minimum for n in balances))


def discovery_report(fights, minimum, alias, first_window):
    # History and credits are snapshots. Summing them would count the same prior
    # fight repeatedly, even when no new training occurred.
    history = [s.trace["Discovery"] for f in fights for s in f.sequences or []
               if s.trace.get("Discovery") is not None]
    actions = [(f, a) for f in fights for a in f.actions if a["Choice"]["Stage"] == "sequence"]
    credits = Counter(str(a["Choice"]["SharedCredits"]) for _, a in actions
                      if a["Choice"].get("SharedCredits") is not None)
    eligible = sum(d["Eligible"] for d in history)
    balances = [a["Choice"]["SharedCredits"] for _, a in actions
                if a.get("_discovery_eligible") and a["Choice"].get("SharedCredits") is not None]
    guided = [(f, a) for f, a in actions if a["Choice"].get("Guided")]

    def samples(key):
        counts = [d[key] for d in history]
        return dict(min=min(counts, default=None), median=median(counts) if counts else None,
                    max=max(counts, default=None))

    def arm(reason):
        assigned = [(f, a) for f, a in guided if a["Choice"]["Reason"] == reason]
        return dict(**risk(assigned), results=Counter(a["Result"] for _, a in assigned),
                    submitted=sum(a["_submitted"] for _, a in assigned),
                    confirmed=sum(a["_confirmed"] for _, a in assigned),
                    state_changed=sum(a["_state_changed"] for _, a in assigned),
                    clean_confirmed=sum(bool(f.eligible(a)) for f, a in assigned),
                    timing_only=sum(a["_timing_only"] for _, a in assigned))

    return dict(evaluated=len(history), eligible=eligible, shared_credits=credits,
                eligible_with_credits=balances.count(9), eligible_without_credit_snapshot=eligible-len(balances),
                local_builders=samples("LocalBuilders"), local_finishers=samples("LocalFinishers"),
                followups=samples("Followups"), guided_assignments=len(guided), trial=arm("trial"), control=arm("control"),
                progress=discovery_progress(actions, minimum, alias, first_window))


def sequence_report(fights, minimum, alias, first_window):
    def source(part, total, none, all_samples):
        if part is None:
            return "unknown"
        if not part:
            return none
        return all_samples if part == total else "mixed"

    counts = Counter({name: 0 for name in (
        "decisions", "state_changed", "alternate_proposals", "selected_changes", "submitted", "unlinked_submissions",
        "confirmed", "executed_interventions", "confirmed_interventions", "clean_confirmed_interventions",
        "ranked_alternatives", "ranked_alternatives_with_prefix", "confirmed_ranking_changes",
        "confirmed_ranking_changes_with_prefix", "insufficient_samples", "below_audit_threshold",
        "no_forecast", "only_one_forecast", "continuations_checked", "continuations_matched")})
    reasons, results, depths, sources = Counter(), Counter(), Counter(), Counter()
    timing_sources = Counter()
    prefixes, groups, predicted, comparable, supported = set(), set(), set(), set(), set()
    next_spells = defaultdict(Counter)
    savings, errors, prefix_errors, sequences = [], [], [], []
    for f in fights:
        for s in f.sequences or []:
            d = s.trace
            prefix = tuple(d["Prefix"])
            prefixes.add(prefix)
            group = (f.role, f.conditions, prefix, d["Baseline"], tuple(sorted(s.estimates)))
            reasons[d["Reason"] if d["Reason"] in SEQUENCE_REASONS else "other"] += 1
            results[d["Result"]] += 1
            counts["decisions"] += 1
            counts["state_changed"] += d.get("StateChanged", False)
            alternate = bool(d["Suggested"] and d["Suggested"] != d["Baseline"])
            counts["alternate_proposals"] += alternate
            counts["selected_changes"] += bool(d["Selected"] and d["Selected"] != d["Baseline"])
            counts["submitted"] += s.submitted
            counts["unlinked_submissions"] += bool(d["Actual"] and not s.submitted)
            counts["confirmed"] += s.confirmed
            counts["executed_interventions"] += s.intervention
            changed = s.intervention and s.confirmed
            counts["confirmed_interventions"] += changed
            counts["clean_confirmed_interventions"] += bool(changed and f.cycle)
            if s.confirmed and prefix:
                sequences.append(alias("sequence", prefix + (d["Actual"],)))
                if f.cycle and f.comparable:
                    next_spells[group][d["Actual"]] += 1
            error = s.error()
            if f.cycle and error is not None:
                errors.append(error)
                if s.estimates[d["Actual"]].get("MatchedDepth", 0) > 0:
                    prefix_errors.append(error)
            if f.cycle and s.continuation_match is not None:
                counts["continuations_checked"] += 1
                counts["continuations_matched"] += s.continuation_match
            best = s.comparable_alternative()
            counts["insufficient_samples"] += best is None
            if best and best["ExpectedMs"] + 100 < s.expected("Baseline"):
                savings.append(s.expected("Baseline") - best["ExpectedMs"])
                used_prefix = best.get("MatchedDepth", 0) > 0
                counts["ranked_alternatives"] += 1
                counts["ranked_alternatives_with_prefix"] += used_prefix
                if changed and d["Actual"] == d["Suggested"] == best["SpellId"]:
                    counts["confirmed_ranking_changes"] += 1
                    counts["confirmed_ranking_changes_with_prefix"] += used_prefix
            available = [e for e in s.estimates.values() if e.get("ExpectedMs") is not None]
            counts["no_forecast"] += not available
            counts["only_one_forecast"] += len(available) == 1
            for e in available:
                local, depth = e.get("LocalSamples"), e.get("MatchedDepth")
                sources[source(local, e["Samples"], "seed", "local")] += 1
                timing_sources[source(e.get("TimingSamples"), e["Samples"], "confirmed_only", "timing_only")] += 1
                depths["unknown" if depth is None else "none" if not depth else
                       "full" if depth == len(prefix) else "suffix"] += 1
            adequate = sum(e["Samples"] >= minimum for e in available) >= 2
            counts["below_audit_threshold"] += not adequate
            if f.comparable:
                groups.add(group)
                if available:
                    predicted.add(group)
                if best:
                    comparable.add(group)
                if adequate:
                    supported.add(group)
    # Condition on the same character, encounter, prefix and available options.
    # Seeing many different monsters must not inflate the apparent choice diversity.
    total = weighted_bits = 0
    for choices in next_spells.values():
        n = sum(choices.values())
        total += n
        weighted_bits += sum(count * math.log2(n/count) for count in choices.values())
    return dict(**counts, legacy_battles=sum(f.sequences is None for f in fights),
                discovery=discovery_report(fights, minimum, alias, first_window),
                **timing_only_summary(s for f in fights for s in f.sequences or []),
                battles_with_decisions=sum(bool(f.sequences) for f in fights), distinct_prefixes=len(prefixes),
                groups=len(groups), groups_with_predictions=len(predicted), groups_with_support=len(supported),
                groups_with_comparable_forecasts=len(comparable),
                clean_next_spells=total, mixed_next_spell_groups=sum(len(c) > 1 for c in next_spells.values()),
                conditional_entropy_bits=round(weighted_bits/total, 4) if total else None,
                reasons=reasons, results=results, estimate_depths=depths, estimate_sources=sources,
                estimate_timing_sources=timing_sources,
                prediction_errors_ms=times(errors), prefix_prediction_errors_ms=times(prefix_errors),
                predicted_saving_ms=times(savings), confirmed_sequences=distribution(sequences))


def risk(assignments):
    return dict(assigned=len(assignments), deaths=sum(f.outcome == "death" for f, _ in assignments),
                additional_enemies=sum(f.added for f, _ in assignments),
                contested=sum(f.contested for f, _ in assignments),
                unconfirmed=sum(not a["_confirmed"] for _, a in assignments),
                probability=Counter(str(round(a["Choice"]["Probability"], 6)) for _, a in assignments))


def stage_report(assignments):
    arms = defaultdict(list)
    for f, a in assignments:
        arms[a["Choice"]["Reason"]].append((f, a))
    return dict(decisions=len(assignments), results=Counter(a["Result"] for _, a in assignments),
                alternate_proposals=sum(a["Choice"]["Suggested"] != a["Choice"]["Baseline"]
                                        for _, a in assignments),
                changes=sum(a["Changed"] for _, a in assignments),
                confirmed_changes=sum(a["Changed"] and a["_confirmed"] for _, a in assignments),
                reasons={reason: risk(items) for reason, items in arms.items()})


def compare(control, alternative, minimum, alias):
    def arm(assignments):
        costs = [f.cycle for f, a in assignments if f.eligible(a)]
        return costs, dict(**risk(assignments), cycle_ms=times(costs),
                           monsters=Counter(alias("monster", f.monster) for f, _ in assignments))

    x, left = arm(control)
    y, right = arm(alternative)
    result = dict(control=left, alternative=right, status="insufficient", cycle_mean_saved_ms=None, approx_95pct_ms=None)
    if min(len(x), len(y)) >= minimum:
        delta = mean(x) - mean(y)
        margin = 1.96 * math.sqrt(variance(x)/len(x) + variance(y)/len(y))
        result.update(status="descriptive_only", cycle_mean_saved_ms=round(delta, 2),
                      approx_95pct_ms=[round(delta-margin, 2), round(delta+margin, 2)])
    return result


def summarize(fights, minimum):
    # Labels are local ordinals only. Neither arbitrary payload strings nor identifiers are emitted.
    aliases = defaultdict(dict)
    first_window = fights[0].window if fights else 0

    def alias(kind, value):
        table = aliases[kind]
        return table.setdefault(value, f"{kind}_{len(table)+1}")

    def action_label(name):
        return name if name in LABELS else alias("option", name)

    roles, pairs = defaultdict(list), defaultdict(lambda: defaultdict(list))
    unmatched = 0
    for f in fights:
        roles[alias("role", f.role)].append(f)
    reports = []
    for role, battles in roles.items():
        stages, windows, conditions = defaultdict(list), defaultdict(list), defaultdict(list)
        for f in battles:
            window = f.window - first_window
            windows[window].append(f)
            if f.cycle and f.comparable:
                conditions[alias("condition", f.conditions)].append(f)
            for a in f.actions:
                c = a["Choice"]
                stage = c["Stage"]
                stages[stage].append((f, a))
                for control, alternative in PAIRS:
                    if c["Reason"] not in (control, alternative):
                        continue
                    # Only binary draws identify both assignment probabilities.
                    # A multi-arm baseline cannot serve as a control for every arm.
                    choices = tuple(sorted(c["Candidates"]))
                    if not f.comparable or len(choices) != 2 or c.get("Guided") and not f.discovery_scope(a):
                        unmatched += 1
                        continue
                    p = Decimal(str(c["Probability"]))
                    alternative_probability = float(1-p if c["Reason"] == control else p)
                    # For a target-type choice the killed monster is an outcome of assignment.
                    target = stage in ("approach", "target") and all(s.startswith("type_") for s in choices)
                    condition = f.conditions[:-2] if target else f.conditions
                    key = (role, window, stage, c["Revision"], control, alternative, c["Baseline"],
                           c.get("Guided", False), alternative_probability,
                           alias("cohort", (condition, c["Context"], choices, a.get("_prefix"))))
                    option = next(opt for opt in choices if opt != c["Baseline"])
                    pairs[key + (option,)][c["Reason"]].append((f, a))
        periods, diversity = [], []
        for window, group in windows.items():
            periods.append(dict(window=window, monsters=Counter(alias("monster", f.monster) for f in group),
                                **accuracy(group)))
        for label, group in conditions.items():
            actions = defaultdict(list)
            for f in group:
                for a in f.actions:
                    if a["_confirmed"]:
                        actions[a["Choice"]["Stage"]].append(action_label(a["Choice"]["Selected"]))
            diversity.append(dict(condition=label, battles=len(group),
                                  sequences=distribution(alias("sequence", f.spells) for f in group if f.spells),
                                  actions={k: distribution(v) for k, v in actions.items()}))
        reports.append(dict(role=role, battles=len(battles), windows=periods, conditions=diversity,
                            sequence_learning=sequence_report(battles, minimum, alias, first_window),
                            stages={k: stage_report(v) for k, v in stages.items()}))
    comparisons = []
    for (role, window, stage, revision, ctrl, alt, base, guided, probability, cohort, option), arms in pairs.items():
        comparisons.append(dict(role=role, window=window, stage=stage, revision=revision, cohort=cohort,
                                guided=guided, alternative_probability=probability,
                                control_policy=ctrl, alternative_policy=alt, baseline=action_label(base),
                                option=action_label(option), **compare(arms[ctrl], arms[alt], minimum, alias)))
    status = "unmatched" if unmatched else "no_randomized_decisions"
    if comparisons:
        status = "descriptive_only" if any(c["status"] == "descriptive_only" for c in comparisons) else "insufficient"
    return dict(roles=reports, comparisons=comparisons, time_split=split_time(fights),
                sequence_learning=sequence_report(fights, minimum, alias, first_window),
                comparison_status=status, unmatched_assignments=unmatched)


def inspect(path, window_minutes, minimum, since, until):
    fights = []
    total = missing = invalid = 0
    with closing(sqlite3.connect(path.resolve().as_uri()+"?mode=ro", uri=True)) as db:
        db.row_factory = sqlite3.Row
        db.execute("PRAGMA query_only=ON")
        db.execute("PRAGMA trusted_schema=OFF")
        db.execute("BEGIN")
        for row in db.execute("""
            SELECT b.BattleId,b.EndedAt,b.ClassId,b.PlayerLevel,b.EntryId,b.TargetLevel,b.MaxHealth,
                   b.DurationMs,b.Outcome,b.Contested,t.Scope,t.EndedAt AS TimelineAt,t.Data IS NULL AS Missing,
                   CASE WHEN length(CAST(b.Steps AS BLOB))<=524288 THEN b.Steps END AS Steps,
                   CASE WHEN length(CAST(t.Data AS BLOB))<=524288 THEN t.Data END AS Data,
                   p.ClassId AS ProfileClass,p.Version AS ProfileVersion
              FROM Battles b LEFT JOIN CombatTimeline t ON t.BattleId=b.BattleId
              LEFT JOIN CombatProfiles p ON p.Scope=t.Scope
             WHERE b.EndedAt>=? AND b.EndedAt<? ORDER BY b.EndedAt,b.BattleId""", (since, until)):
            total += 1
            if row["Missing"]:
                missing += 1
                continue
            try:
                fights.append(parse(row, window_minutes*60000))
            except (KeyError, ValueError, AttributeError, TypeError, RecursionError):
                invalid += 1
    return dict(battles=total, missing_timeline=missing, invalid_battles=invalid, window_minutes=window_minutes,
                min_per_arm=minimum, **summarize(fights, minimum),
                note="Observed complete clean kills and confirmed actions only for timing comparisons. "
                     "Binary comparisons separate guided draws and allocation probabilities. "
                     "Discovery eligibility and credit balances are not submissions or confirmations. "
                     "Progress counts matched confirmed samples in this audit window only. "
                     "Observed baselines are nonrandom references excluded from both arms. "
                     "Remaining time starts at submission. Stage time starts at the decision and includes care. "
                     "Risks cover all assignments. Windows are UTC buckets relative to the first. "
                     "Approximate normal intervals assume independent cycles and are descriptive only. "
                     "Time slices summarize logged predictions before each update, without refitting. "
                     "Sequence counts cover decisions. Confirmed sequences use the confirmed prefix plus actual spell. "
                     "Timing-only labels measure time until death and never count as confirmed hits or arm outcomes. "
                     "Ranking requires three samples per option and over 100 ms predicted advantage. "
                     "Matching a prefix shows use of that evidence, not a counterfactual effect. "
                     "Support counts require two predicted candidates with min_per_arm samples each. "
                     "Unseen is relative to earlier rows in this snapshot. No causal or promotion decision.")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("database", type=Path)
    parser.add_argument("--window-minutes", type=int, default=60)
    parser.add_argument("--min-samples", type=int, default=8)
    parser.add_argument("--since-ms", type=int, default=0)
    parser.add_argument("--until-ms", type=int, default=2**63-1)
    args = parser.parse_args()
    if args.window_minutes < 1 or args.min_samples < 2 or not 0 <= args.since_ms < args.until_ms < 2**63:
        parser.error("Invalid window, sample count or time range.")
    try:
        report = inspect(args.database, args.window_minutes, args.min_samples, args.since_ms, args.until_ms)
    except (OSError, sqlite3.Error, IndexError) as error:
        parser.error(f"Cannot inspect combat schema ({type(error).__name__}).")
    print(json.dumps(report, indent=2, sort_keys=True))
    return int(report["invalid_battles"] > 0)


if __name__ == "__main__":
    raise SystemExit(main())
