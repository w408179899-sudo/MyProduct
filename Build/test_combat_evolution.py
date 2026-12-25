"""Synthetic WAL fixtures for InspectCombatEvolution.py. Run with python Build/test_combat_evolution.py."""
import json
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from uuid import UUID


class EvolutionAudit(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.path = Path(tmp.name) / "private #1.db"
        self.db = sqlite3.connect(self.path)
        self.addCleanup(self.db.close)
        self.db.executescript("""
            PRAGMA journal_mode=WAL;
            CREATE TABLE Battles(BattleId TEXT PRIMARY KEY, EndedAt, ClassId, PlayerLevel, EntryId,
                TargetLevel, MaxHealth, DurationMs, Outcome, Contested, Steps);
            CREATE TABLE CombatTimeline(BattleId TEXT PRIMARY KEY, Scope, EndedAt, Data);
            CREATE TABLE CombatProfiles(Scope TEXT PRIMARY KEY, ClassId, Version);
        """)
        self.n = 0

    def add(self, reason="control", role="private-1", gear="private-gear", monster=51772,
            at=None, duration=1000, outcome="kill", result="confirmed", contested=0, spell=1757,
            stage="opening", patch=None, steps=None, **choice):
        self.n += 1
        battle = UUID(int=self.n)
        at = self.n if at is None else at
        if steps is None:
            steps = [dict(SpellId=spell, Feedback="confirmed"), dict(SpellId=self.n, Feedback="no_effect")]
        changed = reason in ("trial", "stable")
        selected = "approach" if changed else "throw"
        c = dict(BattleId=str(battle), Stage=stage, Context="private-context", Baseline="throw",
                 Candidates=["throw", "approach"], Selected=selected, Suggested=selected, Trial=reason == "trial",
                 Revision=0, ExpectedMs=900, BaselineMs=1100, Reason=reason,
                 Probability={"control": .9, "trial": .1, "stable": .8, "holdout": .2}.get(reason, 1))
        c.update(choice)
        action = dict(Choice=c, Result=result, Changed=changed, AtMs=100, ObservedMs=duration-100)
        t = dict(Format=1, Version="combat-policy-v1", Loadout="private-kit", Equipment=gear, Map=1,
                 Complete=True, Clean=outcome == "kill" and not contested, AddedEnemy=False,
                 CycleMs=duration+50, SelectionMs=0, SearchMs=50, PostMs=0, CareMs=0, Actions=[action])
        if patch:
            patch(t)
        self.db.execute("INSERT OR IGNORE INTO CombatProfiles VALUES (?,4,'combat-policy-v1-private')", (role,))
        self.db.execute("INSERT INTO Battles VALUES (?,?,4,13,?,12,250,?,?,?,?)",
                        (battle.hex, at, monster, duration, outcome, contested, json.dumps(steps)))
        self.db.execute("INSERT INTO CombatTimeline VALUES (?,?,?,?)", (battle.hex, role, at, json.dumps(t).encode()))
        self.db.commit()

    def audit(self, *args, status=0):
        process = subprocess.run([sys.executable, "-B", Path(__file__).with_name("InspectCombatEvolution.py"),
                                  self.path, *args], capture_output=True, text=True)
        self.assertEqual(process.returncode, status, process.stderr)
        for secret in ("private", "51772", "902244", "803355", str(UUID(int=1))):
            self.assertNotIn(secret, process.stdout + process.stderr)
        if status != 2:
            return json.loads(process.stdout)

    def combo(self, reason="trial", prefix=(902244,), result="confirmed", submitted=True,
              feedback=None, intervened=None, continuation=(803355,), edit=None, edit_steps=None, **kwargs):
        changed = reason in ("trial", "stable")
        selected = 6760 if changed else 1757
        actual = selected if submitted else 0
        steps = [dict(SpellId=n, Feedback="confirmed", Acknowledged=True) for n in prefix]
        steps.append(dict(SpellId=actual, Feedback=feedback or result,
                          Acknowledged=submitted,
                          Intervened=changed and submitted if intervened is None else intervened))
        steps += [dict(SpellId=n, Feedback="confirmed", Acknowledged=True) for n in continuation]
        if edit_steps:
            edit_steps(steps)
        estimates = [dict(SpellId=1757, Samples=18, ExpectedMs=1200, Continuation=[]),
                     dict(SpellId=6760, Samples=10, ExpectedMs=800, Continuation=[803355])]
        trace = dict(Prefix=list(prefix), Baseline=1757, Suggested=6760, Selected=selected,
                     Actual=actual, Reason=reason, Result=result, AtMs=100, Estimates=estimates,
                     ObservedMs=900 if result == "confirmed" else None, StepIndex=len(prefix) if submitted else None)

        def configure(t):
            t["Sequences"] = [trace]
            if reason == "observe":
                t["Actions"] = []
            if edit:
                edit(t, trace)

        self.add(reason, stage="sequence", Candidates=["1757", "6760"], Baseline="1757", Selected=str(selected),
                 Suggested=str(selected), result=result, patch=configure, steps=steps, **kwargs)

    def test_sequence_proposal_execution_confirmation_and_holdout(self):
        self.add()
        self.combo("shadow")
        self.combo("observe")
        self.combo()
        self.combo(result="blocked", submitted=False)
        self.combo(result="no_effect")
        self.combo("stable", continuation=(1757,))
        self.combo("holdout")
        report = self.audit()
        sequence = report["sequence_learning"]
        self.assertEqual((sequence["legacy_battles"], sequence["decisions"]), (1, 7))
        self.assertEqual((sequence["alternate_proposals"], sequence["selected_changes"]), (7, 4))
        self.assertEqual((sequence["submitted"], sequence["confirmed"]), (6, 5))
        self.assertEqual((sequence["executed_interventions"], sequence["confirmed_interventions"]), (3, 2))
        self.assertEqual(sequence["predicted_saving_ms"]["mean"], 400)
        self.assertEqual(sequence["prediction_errors_ms"]["count"], 5)
        self.assertEqual(sequence["prediction_errors_ms"]["median"], 300)
        self.assertEqual((sequence["continuations_checked"], sequence["continuations_matched"]), (2, 1))
        self.assertEqual(sequence["confirmed_sequences"]["distinct"], 2)
        self.assertEqual(report["roles"][0]["stages"]["sequence"]["decisions"], 6)
        self.assertEqual(report["roles"][0]["sequence_learning"]["decisions"], 7)
        self.assertEqual(report["comparison_status"], "insufficient")

    def guided(self, reason="trial", eligible=True, credits=9, edit=None, **kwargs):
        def configure(t, trace):
            trace.update(ActionIndex=0, Discovery=dict(
                LocalBuilders=5, LocalFinishers=3, Followups=3 if eligible else 0, Eligible=eligible))
            if edit:
                edit(t, trace)

        randomized = reason in ("control", "trial")
        self.combo(reason, Guided=randomized, SharedCredits=credits,
                   Probability=.5 if randomized else 1, edit=configure, **kwargs)

    def test_guided_credits_execution_confirmation_and_legacy(self):
        self.combo()  # No discovery fields on old decisions.
        self.guided("warmup", credits=8)
        self.guided("shadow", eligible=False)
        self.guided("control")
        self.guided()
        self.guided(result="blocked", submitted=False)
        self.guided(result="pending")
        self.guided(result="no_effect")
        self.guided(result="kill_pending", continuation=(),
                    edit_steps=lambda steps: steps[1].update(Acknowledged=True, OffsetMs=700),
                    edit=lambda t, s: s.update(ObservedMs=300, TimingOnly=True))
        report = self.audit()
        discovery = report["sequence_learning"]["discovery"]
        self.assertEqual(report["roles"][0]["sequence_learning"]["discovery"], discovery)
        self.assertEqual((discovery["evaluated"], discovery["eligible"], discovery["eligible_with_credits"]), (8, 7, 6))
        self.assertEqual(discovery["shared_credits"], {"8": 1, "9": 7})
        self.assertEqual(discovery["guided_assignments"], 6)
        self.assertEqual(discovery["local_builders"]["median"], 5)
        self.assertEqual(discovery["local_finishers"]["median"], 3)
        self.assertEqual(discovery["followups"]["median"], 3)
        self.assertEqual(discovery["control"]["confirmed"], 1)
        trial = discovery["trial"]
        self.assertEqual((trial["assigned"], trial["submitted"], trial["confirmed"]), (5, 4, 1))
        self.assertEqual((trial["timing_only"], trial["clean_confirmed"]), (1, 1))
        self.assertEqual(report["sequence_learning"]["confirmed_interventions"], 2)

    def test_guided_expiry_or_missing_intervention_does_not_count_as_execution(self):
        def expire(t, s):
            t["Actions"][0].update(Result="expired", ObservedMs=None)
            s.update(Reason="inference_timeout", Selected=1757, Actual=1757)
        self.guided(edit=expire, edit_steps=lambda steps: steps[1].update(SpellId=1757, Intervened=False))
        self.guided(intervened=False)
        self.guided(edit=lambda t, s: s.update(StepIndex=None))
        trial = self.audit()["sequence_learning"]["discovery"]["trial"]
        self.assertEqual((trial["assigned"], trial["submitted"], trial["confirmed"]), (3, 0, 0))
        self.assertEqual(trial["results"]["expired"], 1)

    def test_guidance_distinguishes_eligibility_credit_visibility_and_state_drift(self):
        def drift(t, trace):
            t["Actions"][0].update(Result="aborted", ObservedMs=None)
            trace.update(StateChanged=True, ObservedMs=None)

        self.guided("control", edit=drift)
        self.guided("shadow")
        self.guided("warmup", credits=None, edit=lambda t, s: s["Estimates"][0].update(ExpectedMs=800))
        self.guided("warmup", credits=0)
        self.combo("warmup", edit=lambda t, s: s.update(Discovery=None))
        report = self.audit()["sequence_learning"]["discovery"]
        self.assertEqual((report["evaluated"], report["eligible"], report["eligible_with_credits"]), (4, 4, 2))
        self.assertEqual((report["guided_assignments"], report["eligible_without_credit_snapshot"]), (1, 1))
        self.assertEqual(report["shared_credits"], {"0": 1, "9": 2})
        self.assertEqual(report["control"]["state_changed"], 1)
        self.assertEqual(report["control"]["submitted"], 1)
        self.assertEqual(report["control"]["confirmed"], 0)

    def test_guided_and_ordinary_allocations_never_share_control_samples(self):
        for _ in range(2):
            self.combo("control")
            self.guided("trial")
        report = self.audit("--min-samples", "2")
        self.assertEqual(report["comparison_status"], "insufficient")
        self.assertEqual(len(report["comparisons"]), 2)
        for _ in range(2):
            self.guided("control")
            self.combo("trial")
        groups = self.audit("--min-samples", "2")["comparisons"]
        self.assertEqual({(x["guided"], x["alternative_probability"]) for x in groups},
                         {(True, .5), (False, .1)})
        for group in groups:
            self.assertEqual(group["status"], "descriptive_only")
            self.assertEqual((group["control"]["assigned"], group["alternative"]["assigned"]), (2, 2))

    def test_progress_separates_observed_reference_from_randomized_evidence(self):
        for _ in range(2):
            self.guided("trial", edit=lambda t, s: t["Actions"][0].update(ObservedMs=1250))
            self.combo("warmup")
            self.combo("control")
        report = self.audit("--min-samples", "2")
        progress = report["sequence_learning"]["discovery"]["progress"]
        self.assertEqual(progress, report["roles"][0]["sequence_learning"]["discovery"]["progress"])
        self.assertEqual(report["comparison_status"], "insufficient")
        self.assertEqual((progress["with_reference"], progress["with_both_arms"], progress["at_minimum"]), (1, 0, 0))
        group, = progress["groups"]
        self.assertEqual(group["trial"], dict(count=2, needed=0, mean_remaining_ms=900, mean_stage_ms=1250))
        self.assertEqual(group["control"], dict(count=0, needed=2, mean_remaining_ms=None, mean_stage_ms=None))
        self.assertEqual(group["observed_baseline"]["count"], 2)
        self.assertNotIn("needed", group["observed_baseline"])
        self.assertEqual(group["cohort"], next(c["cohort"] for c in report["comparisons"] if c["guided"]))
        self.guided("control")
        self.guided("control")
        progress = self.audit("--min-samples", "2")["sequence_learning"]["discovery"]["progress"]
        self.assertEqual((progress["with_both_arms"], progress["at_minimum"]), (1, 1))
        self.assertEqual(progress["groups"][0]["control"]["needed"], 0)

    def test_progress_matching_respects_full_scope_and_window(self):
        self.guided()
        for other in (dict(gear="private-other"), dict(role="private-other"), dict(monster=100),
                      dict(Revision=2), dict(prefix=(1757,)), dict(Context="private-other"),
                      dict(at=3_600_001), dict(edit=lambda t, s: t.update(Loadout="private-other")),
                      dict(edit=lambda t, s: t.update(Map=2))):
            self.combo("warmup", **other)
            self.guided("control", **other)
        self.combo("warmup", edit=lambda t, s: t["Actions"][0]["Choice"].update(Candidates=["1757", "2098"]))
        self.combo("warmup")
        self.db.execute("UPDATE Battles SET PlayerLevel=14 WHERE BattleId=?", (UUID(int=self.n).hex,))
        self.db.commit()
        self.guided("control", gear=None)
        self.guided("control", edit=lambda t, s: t.update(Map=None))
        report = self.audit()
        self.assertEqual(report["unmatched_assignments"], 2)
        progress = report["sequence_learning"]["discovery"]["progress"]
        self.assertEqual((len(progress["groups"]), progress["missing_scope"]), (10, 2))
        self.assertEqual(progress["with_both_arms"], 0)
        trial, = [g for g in progress["groups"] if g["trial"]["count"]]
        self.assertEqual((trial["observed_baseline"]["count"], trial["control"]["count"]), (0, 0))

    def test_progress_excludes_incomplete_unconfirmed_and_intervened_fights(self):
        def drift(t, trace):
            t["Actions"][0].update(Result="aborted", ObservedMs=None)
            trace.update(StateChanged=True, ObservedMs=None)

        self.guided("trial")
        for reason in ("warmup", "control"):
            self.guided(reason, edit=drift)
            self.guided(reason, contested=1)
            self.guided(reason, edit=lambda t, s: t.update(Complete=False))
            self.guided(reason, edit=lambda t, s: t.update(AddedEnemy=True))
            self.guided(reason, result="blocked", submitted=False)
            self.guided(reason, result="no_effect")
            self.guided(reason, feedback="pending")
            self.guided(reason, edit_steps=lambda steps: steps[0].pop("Acknowledged"))
            self.guided(reason, edit_steps=lambda steps: steps[1].pop("Acknowledged"))
            self.guided(reason, edit_steps=lambda steps: steps[1].update(Acknowledged=False))
            self.guided(reason, edit_steps=lambda steps: steps[1].update(Intervened=True))
            self.guided(reason, edit_steps=lambda steps: steps[2].update(Intervened=True))
            self.guided(reason, edit_steps=lambda steps: steps[1].update(Candidates=[1757, 2098]))
            self.guided(reason, edit=lambda t, s: s.update(StepIndex=None))
            self.guided(reason, edit=lambda t, s: s.update(ObservedMs=None))
            self.guided(reason, result="kill_pending", continuation=(),
                        edit_steps=lambda steps: steps[1].update(OffsetMs=700),
                        edit=lambda t, s: s.update(ObservedMs=300, TimingOnly=True))
        report = self.audit()
        group, = report["sequence_learning"]["discovery"]["progress"]["groups"]
        self.assertEqual((group["observed_baseline"]["count"], group["control"]["count"]), (0, 0))
        self.assertEqual(report["comparisons"][0]["control"]["cycle_ms"]["count"], 0)

    def test_mismatched_probabilities_and_multi_arm_controls_are_not_pooled(self):
        for _ in range(2):
            self.add("control", Probability=.75)
            self.add("trial", Probability=.1)
        self.add("control", Candidates=["throw", "approach", "private-option"])
        report = self.audit("--min-samples", "2")
        self.assertEqual(report["comparison_status"], "insufficient")
        self.assertEqual(report["unmatched_assignments"], 1)
        self.assertEqual({x["alternative_probability"] for x in report["comparisons"]}, {.1, .25})

    def test_guided_malformed_or_duplicate_assignments_are_rejected(self):
        def duplicate(t, s):
            a = t["Actions"][0]
            t["Actions"].append(dict(a, AtMs=200, Choice=dict(a["Choice"], Context="private-another")))
            t["Sequences"].append(dict(s, AtMs=200, Prefix=[902244, 1757], ActionIndex=1, StepIndex=2))

        self.guided(credits=8)
        self.guided(credits=10)
        self.guided("warmup", credits=-1)
        self.guided("control", eligible=False)
        self.guided("control", continuation=(1757,), edit=duplicate)
        self.guided(edit=lambda t, s: s["Discovery"].update(LocalBuilders=True))
        self.guided(edit=lambda t, s: s["Discovery"].update(Followups=-1))
        self.guided(edit=lambda t, s: s["Discovery"].update(Followups=4))
        self.guided(edit=lambda t, s: s["Discovery"].update(Eligible=1))
        self.guided(edit=lambda t, s: t["Actions"][0]["Choice"].update(Probability=.1))
        self.guided(edit=lambda t, s: t["Actions"][0]["Choice"].update(Guided=1))
        self.add("trial", Guided=True, SharedCredits=9, Probability=.5)
        self.combo("stable", Guided=True, SharedCredits=9, Probability=.5)
        self.assertEqual(self.audit(status=1)["invalid_battles"], 13)

    def test_guidance_needs_personal_history_and_the_only_randomized_turn(self):
        def consumed(t, s):
            action = t["Actions"][0]
            choice = dict(action["Choice"], Stage="opening", Baseline="throw", Selected="throw",
                          Suggested="throw", Candidates=["throw", "approach"], Reason="control",
                          Trial=False, Guided=False, SharedCredits=None, Probability=.9)
            t["Actions"].insert(0, dict(action, AtMs=10, Choice=choice, Changed=False))
            s.update(ActionIndex=1)

        self.guided(edit=consumed)
        self.guided("control", edit=consumed)
        self.guided(edit=lambda t, s: s["Discovery"].update(LocalBuilders=0))
        self.guided(edit=lambda t, s: s["Discovery"].update(LocalFinishers=2, Followups=1))
        self.guided(edit=lambda t, s: s["Discovery"].update(Followups=0))
        self.guided(edit=lambda t, s: s["Discovery"].update(LocalBuilders=1, LocalFinishers=3, Followups=1))
        report = self.audit(status=1)
        self.assertEqual(report["invalid_battles"], 5)
        self.assertEqual(report["sequence_learning"]["discovery"]["guided_assignments"], 1)

    def test_deferred_defense_retains_risk_without_a_completed_cycle(self):
        def defer(t, s):
            t.update(Exclusion="deferred_defense", AddedEnemy=True, Clean=False, Complete=False, CycleMs=0)
            s.update(ObservedMs=None)
            t["Actions"][0].update(ObservedMs=None)
        self.guided(contested=1, edit=defer, edit_steps=lambda steps: steps[0].update(Exclusion="deferred_defense"))
        report = self.audit()
        trial = report["sequence_learning"]["discovery"]["trial"]
        self.assertEqual((trial["assigned"], trial["contested"], trial["additional_enemies"]), (1, 1, 1))
        self.assertEqual(trial["clean_confirmed"], 0)
        self.assertEqual(report["comparisons"][0]["alternative"]["cycle_ms"]["count"], 0)
        self.guided(edit=defer)  # No contest flag.
        self.guided(contested=1, edit=lambda t, s: (defer(t, s), t.update(Exclusion=None)))
        self.guided(contested=1, edit=lambda t, s: (defer(t, s), t.update(CycleMs=1)))
        self.guided(contested=1, edit=defer)  # No corresponding exclusion on the steps.
        self.assertEqual(self.audit(status=1)["invalid_battles"], 4)

    def test_reserved_does_not_create_randomized_evidence_or_block_guided_assignment(self):
        self.add("reserved")
        self.combo("reserved")  # An earlier sequence context may also yield its turn.
        report = self.audit()
        self.assertEqual(report["comparison_status"], "no_randomized_decisions")
        self.assertEqual(report["roles"][0]["stages"]["opening"]["reasons"]["reserved"]["assigned"], 1)
        self.assertEqual(report["roles"][0]["stages"]["sequence"]["reasons"]["reserved"]["assigned"], 1)
        self.assertEqual(report["sequence_learning"]["discovery"]["guided_assignments"], 0)

        def reserve(t, trace):
            action = t["Actions"][0]
            choice = dict(action["Choice"], Stage="opening", Baseline="throw", Selected="throw", Suggested="throw",
                          Candidates=["throw", "approach"], Reason="reserved", Probability=1,
                          Trial=False, Guided=False, SharedCredits=None)
            t["Actions"].insert(0, dict(action, AtMs=10, Choice=choice, Changed=False))
            trace.update(ActionIndex=1)

        self.guided(edit=reserve)
        report = self.audit()
        group, = report["comparisons"]
        self.assertTrue(group["guided"])
        self.assertEqual(group["alternative"]["cycle_ms"]["count"], 1)
        self.assertEqual(report["sequence_learning"]["discovery"]["trial"]["confirmed"], 1)
        self.add("reserved", Probability=.5)
        self.add("reserved", Trial=True)
        self.assertEqual(self.audit(status=1)["invalid_battles"], 2)

    def test_sequence_control_changed_before_issue(self):
        def drift(t, trace):
            trace.update(StateChanged=True, ObservedMs=None)
            t["Actions"][0].update(Result="aborted", ObservedMs=None)

        self.combo("shadow", edit=drift)
        result = self.audit()["sequence_learning"]
        self.assertEqual((result["state_changed"], result["confirmed"]), (1, 1))
        self.assertEqual(result["prediction_errors_ms"]["count"], 0)

    def test_sequence_temporal_prefix_coverage_and_sampling(self):
        def cold(t, trace):
            trace["Suggested"] = trace["Baseline"]
            for e in trace["Estimates"]:
                e.update(Samples=0, ExpectedMs=None)

        self.combo("observe", edit=cold)
        self.combo("observe")
        self.combo("observe", role="private-2")
        self.combo("observe", prefix=(1757,), gear="private-kit2")
        self.combo("observe", prefix=(902244, 1757))
        report = self.audit()
        sequence = report["sequence_learning"]
        self.assertEqual(sequence["insufficient_samples"], 1)
        self.assertEqual(sequence["groups"], 4)
        self.assertEqual(sequence["groups_with_predictions"], 4)
        self.assertEqual(sequence["distinct_prefixes"], 3)
        self.assertEqual(report["time_split"]["unseen"]["prefix"]["decisions"], 1)
        self.assertEqual(report["time_split"]["later"]["sequence_prediction_errors_ms"]["median"], 300)
        self.assertEqual(self.audit("--min-samples", "12")["sequence_learning"]["below_audit_threshold"], 5)

    def test_sequence_model_ranking_is_separate_from_trial_and_stable_assignment(self):
        def score(samples, ms):
            return lambda t, s: s["Estimates"][1].update(Samples=samples, ExpectedMs=ms, MatchedDepth=1)

        self.combo("trial", edit=score(2, 800))
        self.combo("stable", edit=score(3, 1100))
        self.combo("trial", edit=score(3, 1099))
        self.combo("control", edit=score(3, 1099))
        report = self.audit()["sequence_learning"]
        self.assertEqual(report["insufficient_samples"], 1)
        self.assertEqual(report["below_audit_threshold"], 4)
        self.assertEqual(report["ranked_alternatives"], 2)
        self.assertEqual(report["confirmed_interventions"], 3)
        self.assertEqual(report["confirmed_ranking_changes_with_prefix"], 1)
        self.assertEqual(report["mixed_next_spell_groups"], 1)
        self.assertEqual(report["conditional_entropy_bits"], .8113)

    def test_sequence_comparison_never_pools_different_three_spell_prefixes(self):
        for _ in range(2):
            self.combo("trial", prefix=(1757, 902244, 1757))
            self.combo("control", prefix=(6760, 902244, 1757))
        report = self.audit("--min-samples", "2")
        self.assertEqual(report["comparison_status"], "insufficient")
        self.assertEqual(report["sequence_learning"]["mixed_next_spell_groups"], 0)
        self.assertEqual(report["sequence_learning"]["conditional_entropy_bits"], 0)

    def test_sequence_depth_seed_local_and_unranked_exploration(self):
        def match(depth, samples):
            def update(t, trace):
                for e in trace["Estimates"]:
                    e.update(MatchedDepth=depth, LocalSamples=e["Samples"] if samples is None else samples)
            return update

        self.combo(edit=match(1, 0))
        self.combo(prefix=(1757, 902244), edit=match(1, 3))
        self.combo(edit=match(0, None))
        self.combo(edit=lambda t, s: s.update(Suggested=s["Baseline"]))
        report = self.audit()["sequence_learning"]
        self.assertEqual(report["estimate_depths"], {"full": 2, "suffix": 2, "none": 2, "unknown": 2})
        self.assertEqual(report["estimate_sources"], {"seed": 2, "mixed": 2, "local": 2, "unknown": 2})
        self.assertEqual(report["confirmed_interventions"], 4)
        self.assertEqual(report["confirmed_ranking_changes"], 3)
        self.assertEqual(report["confirmed_ranking_changes_with_prefix"], 2)
        self.assertEqual(report["prefix_prediction_errors_ms"]["count"], 2)
        self.combo(edit=match(2, 3))
        self.combo(edit=match(1, 40))
        self.assertEqual(self.audit(status=1)["invalid_battles"], 2)

    def test_sequence_continuity_requires_consecutive_confirmed_steps(self):
        self.combo(edit_steps=lambda steps: steps[0].update(Acknowledged=False))
        self.combo(edit_steps=lambda steps: steps[0].update(Exclusion="private-gap"))
        self.combo(edit_steps=lambda steps: steps.insert(2, dict(SpellId=1757, Feedback="no_effect")))
        self.combo(edit_steps=lambda steps: (steps[1].update(OffsetMs=101), steps[2].update(OffsetMs=9000)),
                   duration=10000, edit=lambda t, s: s.update(ObservedMs=9899))
        self.combo(edit=lambda t, s: t["Actions"][0].update(Result="blocked"))
        report = self.audit()["sequence_learning"]
        self.assertEqual(report["confirmed_interventions"], 2)
        self.assertEqual(report["continuations_checked"], 1)

    def test_sequence_single_estimate_and_observed_time_integrity(self):
        def seed_only(t, s):
            s.update(ActionIndex=0, Suggested=1757, ObservedMs=20000)
            s["Estimates"][0].update(LocalSamples=0, MatchedDepth=1)
            s["Estimates"][1].update(ExpectedMs=None, Samples=0, LocalSamples=0, MatchedDepth=0)

        self.combo("shadow", duration=30000, edit=seed_only, edit_steps=lambda steps: steps[1].update(OffsetMs=101))
        report = self.audit()["sequence_learning"]
        self.assertEqual(report["only_one_forecast"], 1)
        self.assertEqual(report["no_forecast"], 0)
        self.assertEqual(report["groups_with_comparable_forecasts"], 0)
        self.assertEqual(report["prediction_errors_ms"]["mean"], 18800)
        self.combo(edit_steps=lambda steps: steps[1].update(OffsetMs=880))
        self.assertEqual(self.audit(status=1)["invalid_battles"], 1)

    def pending_kill(self, delay, ack=True, feedback="kill_pending", tail=(), timing=True, tick=5, **kwargs):
        self.combo(result="kill_pending", feedback=feedback, continuation=tail, duration=1000+delay,
                   edit_steps=lambda steps: steps[1].update(OffsetMs=1000, Acknowledged=ack, Tick=tick),
                   edit=lambda t, s: s.update(TimingOnly=timing, ObservedMs=delay), **kwargs)

    def test_pending_kill_timing_labels_never_confirm_a_hit_or_enter_comparisons(self):
        self.pending_kill(1)
        self.pending_kill(1000)
        self.combo(result="kill_pending")  # Legacy trace with no permitted timing label.
        report = self.audit()
        sequence = report["sequence_learning"]
        self.assertEqual(sequence["timing_only_labels"], 2)
        self.assertEqual(sequence["timing_only_observed_ms"]["total"], 1001)
        self.assertEqual(sequence["timing_only_prediction_errors_ms"]["mean"], 499.5)
        self.assertEqual(sequence["prediction_errors_ms"]["count"], 0)
        self.assertEqual(sequence["confirmed"], 0)
        self.assertEqual(sequence["confirmed_sequences"]["count"], 0)
        self.assertEqual(sequence["confirmed_interventions"], 0)
        self.assertEqual(report["roles"][0]["stages"]["sequence"]["confirmed_changes"], 0)
        self.assertEqual(report["comparisons"][0]["alternative"]["cycle_ms"]["count"], 0)
        self.assertEqual(report["time_split"]["earlier"]["timing_only_labels"], 2)

    def test_pending_kill_rejects_uncertain_equivocal_and_stale_timing(self):
        self.pending_kill(0)
        self.pending_kill(1001)
        self.pending_kill(300, ack=None)
        self.pending_kill(300, ack=False)
        self.pending_kill(300, feedback="confirmed")
        self.pending_kill(300, tail=(803355,))
        self.pending_kill(300, contested=1)
        self.pending_kill(300, outcome="interrupted")
        self.pending_kill(300, timing=False)
        self.pending_kill(300, tick=0)
        self.combo(edit=lambda t, s: s.update(TimingOnly=True))
        self.combo(result="kill_pending", edit=lambda t, s: s.update(TimingOnly=True))
        report = self.audit(status=1)
        self.assertEqual(report["invalid_battles"], 12)
        self.assertEqual(report["sequence_learning"]["timing_only_labels"], 0)

    def test_estimate_timing_samples_are_forecast_sources_not_additional_training_rows(self):
        def data(t, trace):
            trace["Estimates"][0].update(TimingSamples=3)
            trace["Estimates"][1].update(TimingSamples=10)

        self.combo("shadow", edit=data)
        self.combo("control", edit=data)
        self.combo("control", edit=lambda t, s: s["Estimates"][1].update(TimingSamples=11))
        report = self.audit(status=1)
        self.assertEqual(report["invalid_battles"], 1)
        self.assertEqual(report["sequence_learning"]["estimate_timing_sources"], {"mixed": 2, "timing_only": 2})
        self.assertEqual(report["sequence_learning"]["timing_only_labels"], 0)

    def test_sequence_stage_link_requires_distinct_context_and_action_index(self):
        def two(t, s):
            a = t["Actions"][0]
            s["ActionIndex"] = 0
            t["Actions"].append(dict(a, AtMs=200, Choice=dict(a["Choice"], Context="private-another")))
            t["Sequences"].append(dict(s, AtMs=200, Prefix=[902244, 1757], ActionIndex=1, StepIndex=2))

        self.combo("control", continuation=(1757,), edit=two)
        self.combo(edit=lambda t, s: s.update(ActionIndex=None))
        report = self.audit()
        self.assertEqual(report["roles"][0]["stages"]["sequence"]["decisions"], 3)
        self.assertEqual(report["sequence_learning"]["confirmed_interventions"], 0)
        self.assertEqual(sum(c["control"]["cycle_ms"]["count"] for c in report["comparisons"]), 2)
        self.combo(edit=lambda t, s: s.update(ActionIndex=1))
        self.combo(edit=lambda t, s: s.update(ActionIndex=0, AtMs=99))
        self.combo("control", continuation=(1757,), edit=lambda t, s: (
            two(t, s), t["Actions"][1]["Choice"].update(Context="private-context")))
        self.assertEqual(self.audit(status=1)["invalid_battles"], 3)

    def test_sequence_unverified_or_contaminated_never_proves_intervention_or_benefit(self):
        self.combo(feedback="pending")
        self.combo(intervened=False)
        self.combo(result="kill_pending")
        self.combo(contested=1)
        self.combo(edit=lambda t, s: s.update(StepIndex=None))
        self.combo(edit=lambda t, s: t.update(Actions=[]))
        report = self.audit()
        sequence = report["sequence_learning"]
        self.assertEqual(sequence["unlinked_submissions"], 1)
        self.assertEqual(sequence["confirmed_interventions"], 1)
        self.assertEqual(sequence["clean_confirmed_interventions"], 0)
        self.assertEqual(report["comparisons"][0]["alternative"]["cycle_ms"]["count"], 0)

    def test_sequence_invalid_data_excluded_and_unknown_reasons_redacted(self):
        for edit in (lambda t, s: s.update(Prefix=[1, 2, 3, 4]),
                     lambda t, s: s.update(StepIndex=2),
                     lambda t, s: s.update(Actual=-1),
                     lambda t, s: s.update(ObservedMs=float("nan")),
                     lambda t, s: s["Estimates"][1].update(Continuation=[1, 2, 3]),
                     lambda t, s: s["Estimates"][1].update(Samples=True),
                     lambda t, s: s["Estimates"][1].update(SpellId=1757),
                     lambda t, s: t["Sequences"].append(s)):
            self.combo(edit=edit)
        self.combo("observe", edit=lambda t, s: s.update(Reason="private-extra"))
        report = self.audit(status=1)
        self.assertEqual(report["invalid_battles"], 8)
        self.assertEqual(report["sequence_learning"]["reasons"], {"other": 1})

    def test_aborted_battles_are_retained(self):
        for result in ("claimed", "defense_switch", "stalled", "session_changed", "cancelled",
                       "unsafe_area", "outside_area", "target_missing", "stopped"):
            self.add(outcome=result, contested=1, result="expired")
        self.assertEqual(self.audit()["invalid_battles"], 0)

    def test_read_only_coverage_and_wal(self):
        self.assertEqual(self.audit()["battles"], 0)
        self.add("shadow", Suggested="approach")
        self.add()
        self.db.execute("DELETE FROM CombatTimeline WHERE BattleId=?", (UUID(int=2).hex,))
        self.db.commit()
        self.db.execute("DELETE FROM Battles")
        before = self.path.read_bytes()
        report = self.audit()
        self.assertEqual(self.path.read_bytes(), before)
        self.assertEqual((report["battles"], report["missing_timeline"]), (2, 1))
        stage = report["roles"][0]["stages"]["opening"]
        self.assertEqual((stage["alternate_proposals"], stage["confirmed_changes"]), (1, 0))
        self.assertFalse(report["comparisons"])
        self.assertEqual(report["comparison_status"], "no_randomized_decisions")
        self.audit("--min-samples", "1", status=2)
        self.audit("--window-minutes", "0", status=2)

    def test_comparable_and_diversity(self):
        for i in range(10):
            self.add(duration=2000 + i, spell=1757)
            self.add("trial", duration=1500 + i, spell=6760, Candidates=["approach", "throw"])
        report = self.audit()
        group, = report["comparisons"]
        self.assertEqual(group["status"], "descriptive_only")
        self.assertEqual(group["cycle_mean_saved_ms"], 500)
        self.assertEqual(group["control"]["cycle_ms"]["slowest_decile_mean"], 2059)
        self.assertEqual(group["alternative"]["cycle_ms"]["count"], 10)
        self.assertEqual(list(group["alternative"]["monsters"].values()), [10])
        self.assertEqual(len(group["approx_95pct_ms"]), 2)
        diversity, = report["roles"][0]["conditions"]
        self.assertEqual(diversity["sequences"]["entropy_bits"], 1)
        self.assertEqual(diversity["sequences"]["distinct"], 2)
        self.assertEqual(diversity["actions"]["opening"]["entropy_bits"], 1)
        self.assertEqual(report["time_split"]["later"]["battles"], 4)
        self.assertEqual(report["time_split"]["later"]["prediction_errors_ms"]["count"], 4)

    def test_target_pair_matches_offer_instead_of_the_monster_killed(self):
        for i in range(2):
            options = ["type_51772", "type_900"]
            for reason in ("holdout", "stable"):
                stable = reason == "stable"
                self.add(reason, monster=900 if stable else 51772, stage="target",
                         Candidates=options, Baseline=options[0], Selected=options[int(stable)],
                         Suggested=options[1], ExpectedMs=500, BaselineMs=900)
        report = self.audit("--min-samples", "2")
        group, = report["comparisons"]
        self.assertEqual(group["status"], "descriptive_only")
        self.assertNotEqual(group["control"]["monsters"], group["alternative"]["monsters"])
        self.assertEqual(report["time_split"]["earlier"]["prediction_errors_ms"]["median"], 0)
        self.assertEqual(report["time_split"]["later"]["prediction_errors_ms"]["median"], 400)

    def test_missing_comparison_fields_and_multiple_changes(self):
        self.add()
        self.add("trial")
        self.db.execute("UPDATE Battles SET TargetLevel=NULL")
        self.db.commit()
        self.assertEqual(self.audit()["comparison_status"], "unmatched")
        self.add("trial", patch=lambda t: t["Actions"].append(
            dict(t["Actions"][0], Choice=dict(t["Actions"][0]["Choice"], Stage="pursuit"))))
        self.add("trial", role="private-extra")
        self.db.execute("DELETE FROM CombatProfiles WHERE Scope='private-extra'")
        self.db.commit()
        self.assertEqual(self.audit(status=1)["invalid_battles"], 2)

    def test_no_cross_scope_context_or_period_and_no_false_confirmation(self):
        self.add()
        self.add("trial", role="private-2")
        self.add("trial", gear="private-kit2")
        self.add("trial", monster=2)
        self.add("trial", Context="private-other")
        self.add("trial", Revision=2)
        self.add("trial", result="pending")
        self.add("trial", result="blocked")
        self.add("trial", contested=1)
        self.add("trial", patch=lambda t: t.update(Complete=False))
        self.add("trial", outcome="death")
        self.add("holdout", Suggested="approach")
        self.add("trial", at=100000)
        report = self.audit("--window-minutes", "1")
        self.assertEqual(len(report["roles"]), 2)
        self.assertEqual(len(report["roles"][0]["windows"]), 2)
        self.assertTrue(all(c["status"] == "insufficient" and c["cycle_mean_saved_ms"] is None
                            for c in report["comparisons"]))
        self.assertEqual(sum(bool(c["control"]["cycle_ms"]["count"]) and bool(c["alternative"]["cycle_ms"]["count"])
                             for c in report["comparisons"]), 0)
        trial = report["roles"][0]["stages"]["opening"]["reasons"]["trial"]
        self.assertEqual((trial["deaths"], trial["contested"], trial["unconfirmed"]), (1, 1, 2))
        self.assertEqual(self.audit("--since-ms", "2", "--until-ms", "4")["battles"], 2)

    def test_unseen_and_tied_timestamps(self):
        self.add()
        self.add()
        self.add(at=10, gear=None)
        self.add(at=10, gear="private-new", role="private-2", monster=77)
        split = self.audit()["time_split"]
        self.assertEqual(split["earlier"]["battles"], 2)
        self.assertEqual(split["later"]["battles"], 2)
        for key in ("equipment", "monster", "role"):
            self.assertEqual(split["unseen"][key]["battles"], 1)
        self.assertEqual(split["later"]["missing_equipment"], 1)

    def test_corrupt_records_and_mismatch_never_become_samples(self):
        self.add(Probability=0)
        self.add(BattleId="private-bad")
        self.add("trial", patch=lambda t: t["Actions"].append(t["Actions"][0]))
        self.add("trial", Selected="private-bad")
        self.add("trial", role="private-other")
        self.add(Revision=True)
        self.add()
        self.db.execute("UPDATE CombatProfiles SET ClassId=2 WHERE Scope='private-other'")
        self.db.execute("UPDATE CombatTimeline SET Data='{' WHERE BattleId=?", (UUID(int=7).hex,))
        self.db.commit()
        report = self.audit(status=1)
        self.assertEqual(report["invalid_battles"], 7)
        self.assertFalse(report["roles"])
        self.db.execute("DROP TABLE CombatTimeline")
        self.db.commit()
        self.audit(status=2)


if __name__ == "__main__":
    unittest.main()
