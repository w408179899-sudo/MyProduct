"""Run with python Build/TrainRogue/test_train_rogue.py path/to/TrainRogue.dll."""

import contextlib
import gzip
import json
import uuid
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


class TrainerTest(unittest.TestCase):
    def test_sequence_trials(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp)
            path=root/"combat-training.jsonl.gz"
            db=sqlite3.connect(root/"hunt.db")
            db.executescript("CREATE TABLE Samples(Run TEXT,Frame BLOB);CREATE TABLE Runs(Run TEXT,Source TEXT);INSERT INTO Runs VALUES('one','A');")
            rows=[]
            role=str(uuid.uuid4())
            install=str(uuid.uuid4())
            def add(trial,duration,loss,other=False,death=False,pending=False,retry=False,linked=True):
                battle=str(uuid.uuid4())
                selected=6760 if trial else 1757
                accepted=not (death or pending)
                result="kill_pending" if pending else "confirmed"
                steps=self.terminal(300,Feedback=result,SpellId=selected,Points=3)
                action=dict(DecisionGroup=3,Guided=True,Stage="sequence",Probability=.5,Trial=trial,
                    Baseline="1757",Selected=str(selected),Candidates=["1757","6760"],AtMs=950,
                    Reason="trial" if trial else "control",Compared=accepted,Result=result,
                    ObservedMs=duration-950+50 if accepted else None)
                trace=dict(ActionIndex=0,StepIndex=1,TimingOnly=pending,Actual=selected,
                    Baseline=1757,Selected=selected,StateChanged=False,Result=result)
                timeline=dict(GearGroup=1,SkillsGroup=2,Actions=[action],Sequences=[trace],Complete=True,
                    ObservationVersion=None,Observations=[],Effects=[],MaximumHealth=200,HealthLoss=loss,
                    CareMs=50,AddedEnemy=death,Exclusion=None)
                rows.append(dict(Format="combat-training-v2",BattleId=battle,ClassId=4,DurationMs=duration,
                    EndedAt=1700000000000+len(rows)*10000,EntryId=10,PlayerLevel=14,Contested=False,
                    Clean=not death,Outcome="death" if death else "kill",Steps=steps,Timeline=timeline))
                skill=dict(Battle=battle,Step=1,Spell=selected,OffsetMs=1000,Intervened=trial,
                    Acknowledged=True,Feedback=result,Retries=int(retry),Mixed=False,
                    Sequence=dict(AdjacentDraw=True,Baseline=1757,Selected=selected,StateChanged=False))
                frame=dict(ClassId=4,Policy=dict(HuntMode="free"),Map=1,Mode="Adaptive",Skills=[skill],
                    Origin=dict(Installation=install,Role=str(uuid.uuid4()) if other else role,
                                Client="1.0.68.1226",SequenceSha256="A"*64))
                if linked:
                    db.execute("INSERT INTO Samples VALUES('one',?)",(json.dumps(frame).encode(),))
            add(True,1400,20)
            add(False,1900,10)
            add(False,9000,100,other=True)
            add(True,1250,200,death=True)
            add(True,1300,None,pending=True)
            add(True,1500,100,retry=True)
            add(True,2100,200,linked=False,death=True)
            def run():
                db.commit()
                end=dict(Format="combat-training-end-v2",Count=len(rows))
                path.write_bytes(gzip.compress(b"".join(json.dumps(r).encode()+b"\n" for r in rows+[end])))
                return subprocess.run(["dotnet",trainer,"--sequence-trials",path,root/"hunt.db"],capture_output=True)
            with contextlib.closing(db):
                result=run()
                self.assertEqual(result.returncode,0,result.stderr)
                report=json.loads(result.stdout)
                a=report["Adjacent"]
                self.assertEqual((a["MatchedGroups"],a["MatchedWeight"],a["ChangeMs"],a["ChangeBattleLossPoints"]),(1,1,-500,5))
                self.assertEqual((a["Trial"]["Assigned"],a["Trial"]["Verified"],a["Trial"]["PendingKills"]),(4,1,1))
                self.assertEqual((report["UnknownBranch"],report["All"]["Trial"]["Deaths"],a["Trial"]["AddedEnemy"]),(1,2,1))
                self.assertEqual((a["RiskWeight"],a["ChangeDeathPoints"],a["ChangeAddedEnemyPoints"]),(1,25,25))
                rows[0]["Timeline"]["Actions"][0].update(Result="expired",Compared=False)
                rows[0]["Timeline"]["Sequences"][0]["Selected"]=1757
                expired=json.loads(run().stdout)
                self.assertEqual(expired["ExpiredTrials"],1)
                self.assertIsNone(expired["All"]["ChangeMs"])
                rows[0]["Timeline"]["Actions"][0].update(Result="confirmed",Compared=True)
                rows[0]["Timeline"]["Sequences"][0]["Selected"]=6760
                rows[0]["Timeline"]["Actions"][0]["ObservedMs"]+=100
                self.assertEqual(run().returncode,2)
                rows[0]["Timeline"]["Actions"][0]["ObservedMs"]-=100
                rows[0]["Steps"][1]["OffsetMs"]+=1
                self.assertEqual(run().returncode,2)
                rows[0]["Steps"][1]["OffsetMs"]-=1
                db.execute("INSERT INTO Samples SELECT * FROM Samples LIMIT 1")
                self.assertEqual(run().returncode,2)
                db.execute("DELETE FROM Samples")
                empty=json.loads(run().stdout)
                self.assertIsNone(empty["All"]["ChangeMs"])
                self.assertEqual(empty["All"]["Trial"]["Unlinked"],5)

    def test_baseline_opportunities_and_exclusions(self):
        with tempfile.TemporaryDirectory() as tmp:
            path=Path(tmp)/"samples.jsonl.gz"
            rows=[]
            for i,change in enumerate([{},dict(Health=48),dict(Feedback="no_effect"),
                dict(SpellId=1757,Feedback="confirmed"),dict(Candidates=[6760]),dict(Points=4),
                dict(Feedback="confirmed"),dict(Energy=35)]):
                steps=self.terminal(300,**change)
                for s in steps:s["MaxHealth"]=239
                rows.append(dict(Format="combat-training-v1", BattleId=str(uuid.uuid4()), ClassId=4,
                    EndedAt=1700000000000+i*10000, DurationMs=1300, Outcome="kill", Clean=True,
                    Contested=i==6, Timeline=dict(AddedEnemy=False,Exclusion=None), Steps=steps))
            rows.append(dict(Format="combat-training-end-v1",Count=8))
            path.write_bytes(gzip.compress(b"".join(json.dumps(r).encode()+b"\n" for r in rows)))
            result=subprocess.run(["dotnet",trainer,"--baseline-opportunities",path,path],capture_output=True)
            self.assertEqual(result.returncode,0,result.stderr)
            r=json.loads(result.stdout)
            self.assertEqual((r["AdmittedBattles"],r["Steps"],r["BucketSteps"],r["ExactPair"]),(7,14,5,4))
            self.assertEqual((r["TrainedPairSteps"],r["WithinTwentyPercent"],r["TimingOnly"]),(3,2,1))
            self.assertEqual((r["Builders"],r["Finishers"],r["FilteredPairSteps"]),(1,1,1))
            self.assertEqual(r["StepGroups"]["aboveTwentyPercent"],1)
            self.assertEqual(sum(r["StepGroups"].values()),r["Steps"])
            self.assertEqual(r["WindowCoverage"]["Samples"],2)
            self.assertEqual(r["WithinThird"],3)
            self.assertEqual(r["RelativeCoverage"]["Samples"],3)
            self.assertTrue(any(group["MaxMaximum"]==199 for group in r["TrainingCoverage"]["Groups"]))

    def test_sequence_compare_independent_customers(self):
        with tempfile.TemporaryDirectory() as tmp:
            root=Path(tmp)
            db=sqlite3.connect(root/"hunt.db")
            self.addCleanup(db.close)
            db.executescript("CREATE TABLE Runs(Run TEXT,Source TEXT); CREATE TABLE Samples(Run TEXT,Seq INTEGER,Frame BLOB);")
            def cli(*args):
                return subprocess.run(["dotnet",trainer,*args],cwd=root,capture_output=True)
            def batch(alias,duration,count,installation=None,missing=False,points=2):
                run=str(uuid.uuid4())
                db.execute("INSERT INTO Runs VALUES(?,?)",(run,alias))
                install=installation or str(uuid.uuid4())
                rows=[]
                for i in range(count):
                    steps=self.terminal(300,Feedback="confirmed",Points=points)
                    battle=str(uuid.uuid4())
                    rows.append(dict(Format="combat-training-v1",BattleId=battle,ClassId=4,
                        EndedAt=1700000000000+i*10000,DurationMs=duration,Outcome="kill",Clean=True,
                        Contested=False,Timeline=dict(AddedEnemy=False,Exclusion=None),Steps=steps))
                    frame=dict(ClassId=4,Run=run,Origin=dict(Installation=install),
                        Skills=[dict(Battle=battle,Step=j,Spell=s["SpellId"],OffsetMs=s["OffsetMs"]) for j,s in enumerate(steps)])
                    if not missing:
                        db.execute("INSERT INTO Samples VALUES(?,?,?)",(run,i,json.dumps(frame).encode()))
                db.commit()
                rows.append(dict(Format="combat-training-end-v1",Count=count))
                (root/(alias+".jsonl.gz")).write_bytes(gzip.compress(b"".join(json.dumps(r).encode()+b"\n" for r in rows)))
                return install
            a=batch("A",2300,5)
            batch("B",1300,5)
            batch("C",1300,6)
            batch("D",1400,2)
            batch("E",2300,2)
            batch("F",1300,2,a)
            batch("G",1300,2,missing=True)
            batch("H",1300,5,points=3)
            for key in "ABH":
                result=cli("--sequences",key+".json",key+".jsonl.gz")
                self.assertEqual(result.returncode,0,result.stderr)
            def compare(names,expected,model="B",candidate="B"):
                plan=dict(HuntDb="hunt.db",Current=dict(Model="A.json",Files=["A.jsonl.gz"]),
                          Candidate=dict(Model=model+".json",Files=[candidate+".jsonl.gz"]),
                          Tests=[dict(Customer=x,Files=[x+".jsonl.gz"]) for x in names])
                (root/"plan.json").write_text(json.dumps(plan))
                result=cli("--sequence-compare","plan.json")
                self.assertEqual(result.returncode,expected,(result.stdout,result.stderr))
                if expected!=2:return json.loads(result.stdout)
            success=compare("CD",0)
            self.assertEqual(success["ByStep"]["Shared"],16)
            self.assertEqual(success["ByCustomerChangeMs"],-900)
            self.assertEqual(success["Customers"][0]["WithPrefix"]["Shared"],6)
            regression=compare("CE",3)
            self.assertLess(regression["ByStep"]["ChangeMs"],0)
            self.assertTrue(regression["Customers"][1]["NeedsReview"])
            self.assertEqual(compare("CG",3)["Unlinked"],2)
            self.assertEqual(compare("CD",3,"H","H")["ByStep"]["Lost"],8)
            compare("C",3)
            compare("CA",2)
            compare("CF",2)
            compare("CD",2,candidate="A")
            compare("CC",2)
            compare("CD",0)
            normal=json.loads((root/"plan.json").read_text())
            for side,alias in [("Current","unknown"),("Current","C"),("Candidate","A")]:
                plan=json.loads(json.dumps(normal))
                plan[side]["LegacyOwner"]=alias
                (root/"plan.json").write_text(json.dumps(plan))
                blocked=cli("--sequence-compare","plan.json")
                self.assertEqual(blocked.returncode,2)
                self.assertIn(b"Historical",blocked.stderr)
            run=db.execute("SELECT Run FROM Runs WHERE Source='D'").fetchone()[0]
            frame=json.loads(db.execute("SELECT Frame FROM Samples WHERE Run=? AND Seq=0",(run,)).fetchone()[0])
            frame["Skills"][0]["Step"]=7
            frame["Skills"][1]["Step"]=8
            db.execute("UPDATE Samples SET Frame=? WHERE Run=? AND Seq=0",(json.dumps(frame).encode(),run))
            db.commit()
            self.assertEqual(compare("CD",3)["Unlinked"],1)
            db.execute("UPDATE Runs SET Source='C' WHERE Source='B'")
            db.commit()
            compare("CD",2)
            db.close()

    def test_customer_log_filter_dedup_and_truncation(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "customer.jsonl.gz"
            output = Path(tmp) / "candidate.json"
            def run():
                return subprocess.run(["dotnet", trainer, "--sequences", output, path, path],capture_output=True)
            def row(i, **change):
                battle = dict(Format="combat-training-v1", BattleId=str(uuid.uuid4()), ClassId=4,
                              EndedAt=1700000000000+i*10000, DurationMs=1300, Outcome="kill", Clean=True,
                              Contested=False, Timeline=dict(AddedEnemy=False,Exclusion=None), Steps=self.terminal(300))
                battle.update(change)
                return battle
            rows = [row(1),row(1),row(3,Contested=True),row(4,Clean=False),row(5,ClassId=3),
                    row(6,Outcome="death"),row(7,Timeline=dict(AddedEnemy=True,Exclusion=None)),
                    row(8,Steps=self.terminal(300,Acknowledged=False))]
            def pack(items):
                return gzip.compress(b"".join(json.dumps(r).encode()+b"\n" for r in items))
            valid = pack(rows+[dict(Format="combat-training-end-v1",Count=len(rows))])
            path.write_bytes(valid)
            result = run()
            self.assertEqual(result.returncode,0,result.stderr)
            previous=output.read_bytes()
            self.assertEqual(json.loads(previous)["Samples"],4)
            index=Path(tmp)/"private.json"
            def audit():
                return subprocess.run(["dotnet",trainer,"--sequence-audit",index,output,path,path],capture_output=True)
            self.assertEqual(audit().returncode,0)
            evidence=json.loads(index.read_bytes())
            self.assertEqual(len(evidence["Rows"]),4)
            self.assertEqual(sum(r["Timing"] for r in evidence["Rows"]),2)
            self.assertEqual(sum(r["Holdout"] for r in evidence["Rows"]),2)
            self.assertEqual([r["Step"] for r in evidence["Rows"]],[0,1,0,1])
            self.assertNotEqual(audit().returncode,0)
            index.unlink()
            output.write_bytes(previous+b" ")
            self.assertNotEqual(audit().returncode,0)
            self.assertFalse(index.exists())
            self.assertEqual(output.read_bytes(),previous+b" ")
            output.write_bytes(previous)
            missing = row(9)
            del missing["Steps"][0]["Points"]
            invalid = row(10)
            invalid["Steps"][0]["Candidates"] = [6760]
            duplicate_field = gzip.compress(gzip.decompress(valid).replace(b'"Points": 1',b'"Points": 0, "Points": 1',1))
            for bad in [duplicate_field,pack(rows+[invalid,dict(Format="combat-training-end-v1",Count=len(rows)+1)]),
                        pack(rows+[missing,dict(Format="combat-training-end-v1",Count=len(rows)+1)]),valid[:-3],pack(rows),pack(rows+[dict(Format="combat-training-end-v1",Count=9)]),
                        pack([dict(Format="unknown")]),gzip.compress(b"X"*1048577)]:
                path.write_bytes(bad)
                self.assertNotEqual(run().returncode,0)
                self.assertEqual(output.read_bytes(),previous)

    def test_v2_class_stats_and_quality(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp)/"mixed.jsonl.gz"
            model = Path(tmp)/"model.json"
            def row(role):
                steps=self.terminal(300)
                frames=[]
                for i,s in enumerate(steps):
                    before=dict(Tick=s["Tick"],PlayerHealth=100,MaxPlayerHealth=200,TargetHealth=s["Health"],
                                MaxTargetHealth=287,Power=dict(Type=3 if role==4 else 0,Current=60,Maximum=100),
                                EffectsIndex=None,ComboPoints=s["Points"] if role==4 else None)
                    if role!=4:
                        s.update(Energy=None,Points=None)
                    after=dict(before,Tick=s["Tick"]+1,TargetHealth=s["Health"]-5) if i==0 else None
                    s.update(PlayerHealth=100,MaxEnergy=100 if role==4 else None,
                             AfterHealth=after["TargetHealth"] if after else None,
                             AfterPoints=s["Points"] if after else None,AfterEnergy=s["Energy"] if after else None)
                    frames.append(dict(StepIndex=i,Before=before,After=after,ReadySpells=[1757,6760],
                                       SubmittedSpellId=s["SpellId"],RetryCount=0,UnacknowledgedRetries=0,LastRetryTick=None,
                                       TargetHealthLoss=5 if after else None,PlayerHealthLoss=0 if after else None,
                                       NetPowerSpent=0 if after else None,SpellDamage=None,DamageSource="unknown"))
                return dict(Format="combat-training-v2",BattleId=str(uuid.uuid4()),ClassId=role,
                            EntryId=123,PlayerLevel=14,EndedAt=1700000000000,DurationMs=1300,
                            Outcome="kill",Clean=True,Contested=False,Steps=steps,
                            Timeline=dict(AddedEnemy=False,Exclusion=None,ObservationVersion=2,Effects=[],Observations=frames))
            def save(rows):
                with gzip.open(path,"wt") as f:
                    for r in rows+[dict(Format="combat-training-end-v2",Count=len(rows))]:
                        print(json.dumps(r),file=f)
            def run(*args):
                return subprocess.run(["dotnet",trainer,*args,path,path],capture_output=True)
            rows=[row(4),row(4),row(8)]
            rows[2]["Timeline"]["Observations"][0].update(SkillGroup="0123456789ABCDEF",RecentSkillLossPercent=18.5)
            rows[1]["Timeline"]["Observations"][0].update(TargetHealthLossPercent=round(500/287,6),SpellDamagePercent=None,
                                                        RecentLoss=dict(BuilderPercent=12.5,FinisherPercent=None))
            save(rows)
            stats=run("--class-stats")
            self.assertEqual(stats.returncode,0,stats.stderr)
            self.assertEqual([(r["ClassId"],r["Confirmed"]) for r in json.loads(stats.stdout)],[(4,2),(8,1)])
            for change in [dict(SkillGroup="raw name"),dict(RecentSkillLossPercent=103),dict(DelayedCast=1)]:
                bad=row(8)
                bad["Timeline"]["Observations"][0].update(SkillGroup="0123456789ABCDEF")
                bad["Timeline"]["Observations"][0].update(change)
                save([bad])
                self.assertEqual(run("--class-stats").returncode,2)
            save(rows)
            self.assertEqual(run("--sequences",model).returncode,0)
            saved=model.read_bytes()
            self.assertEqual(json.loads(saved)["Samples"],4)
            for field in ("Steps","Skills"):
                bad=row(4)
                if field=="Steps":
                    bad["Steps"][0]["Rank"]=99
                else:
                    bad["Timeline"]["Skills"]=[dict(Id=1757,Rank=1)]
                save(rows+[bad])
                self.assertEqual(run("--class-stats").returncode,2)
                self.assertEqual(run("--sequences",model).returncode,2)
                self.assertEqual(model.read_bytes(),saved)
            for changes in [dict(AddedEnemy=True),dict(Exclusion="additional_attacker")]:
                alternate=dict(rows[0],Timeline=dict(rows[0]["Timeline"],**changes))
                for batch in [rows+[alternate],[alternate]+rows]:
                    save(batch)
                    self.assertEqual(run("--class-stats").returncode,2)
                    self.assertEqual(run("--sequences",model).returncode,2)
                    self.assertEqual(model.read_bytes(),saved)
            conflict=json.loads(json.dumps(rows[0]))
            conflict["Steps"][0]["Candidates"]=[1757]
            save(rows+[conflict])
            self.assertEqual(run("--sequences",model).returncode,2)
            self.assertEqual(run("--class-stats").returncode,2)
            self.assertEqual(model.read_bytes(),saved)
            save(rows)
            db=Path(tmp)/"source.db"
            with contextlib.closing(sqlite3.connect(db)) as con, con:
                con.execute("CREATE TABLE Battles (BattleId,EndedAt,DurationMs,Steps,ClassId,Contested,Outcome)")
                con.execute("CREATE TABLE CombatTimeline (BattleId,EndedAt,Data)")
                con.execute("INSERT INTO Battles VALUES (?,?,?,?,4,0,'kill')",(conflict["BattleId"],conflict["EndedAt"],1300,json.dumps(conflict["Steps"])))
                con.execute("INSERT INTO CombatTimeline VALUES (?,?,?)",(conflict["BattleId"],conflict["EndedAt"],json.dumps(conflict["Timeline"]).encode()))
            self.assertEqual(run("--sequences",model,db).returncode,2)
            self.assertEqual(model.read_bytes(),saved)
            with contextlib.closing(sqlite3.connect(db)) as con, con:
                incomplete=dict(rows[0]["Timeline"],Clean=True)
                del incomplete["ObservationVersion"]
                con.execute("UPDATE Battles SET Steps=?",(json.dumps(rows[0]["Steps"]),))
                con.execute("UPDATE CombatTimeline SET Data=?",(json.dumps(incomplete).encode(),))
            self.assertEqual(run("--sequences",model,db).returncode,2)
            self.assertEqual(model.read_bytes(),saved)
            with contextlib.closing(sqlite3.connect(db)) as con, con:
                con.execute("UPDATE Battles SET Steps=?",(json.dumps(conflict["Steps"]),))
                con.execute("UPDATE CombatTimeline SET Data=?",(b'{"CycleMs":9000}',))
            self.assertEqual(run("--sequences",model,db).returncode,0)
            self.assertEqual(model.read_bytes(),saved)
            with contextlib.closing(sqlite3.connect(db)) as con, con:
                con.execute("UPDATE CombatTimeline SET Data=NULL")
            self.assertEqual(run("--sequences",model,db).returncode,0)
            self.assertEqual(model.read_bytes(),saved)
            for key,value in [("Energy",75),("Points",4),("AfterHealth",100),("AfterPoints",4),("MaxEnergy",200)]:
                bad=row(4)
                bad["Steps"][0][key]=value
                save(rows+[bad])
                self.assertEqual(run("--sequences",model).returncode,2)
                self.assertEqual(run("--class-stats").returncode,2)
                self.assertEqual(model.read_bytes(),saved)
            defense=dict(row(4),Outcome="other",Contested=True,Clean=False)
            save(rows+[defense,dict(defense,Outcome="defense_switch")])
            self.assertEqual(run("--sequences",model).returncode,0)
            self.assertEqual(model.read_bytes(),saved)
            save(rows+[dict(rows[0],EntryId=789)])
            self.assertEqual(run("--class-stats").returncode,2)
            self.assertEqual(run("--sequences",model).returncode,2)
            unverified=row(4)
            unverified["Steps"][0]["Acknowledged"]=None
            save(rows+[unverified])
            self.assertEqual(run("--sequences",model).returncode,0)
            self.assertEqual(model.read_bytes(),saved)
            legacy=row(4)
            for a in legacy["Timeline"]["Observations"]:
                for key in ("SubmittedSpellId","RetryCount","LastRetryTick","UnacknowledgedRetries"):
                    del a[key]
            retry=row(4)
            retry["Timeline"]["Observations"][0].update(RetryCount=2,LastRetryTick=10)
            save([legacy,retry])
            self.assertEqual(run("--sequences",model).returncode,0)
            self.assertEqual(model.read_bytes(),saved)
            for change in [dict(ReadySpells=[0]),dict(ReadySpells=[1757,1757]),dict(ReadySpells=["1757"]),
                           dict(SubmittedSpellId=None),dict(SubmittedSpellId=6760),dict(RetryCount=1,LastRetryTick=11),
                           dict(RetryCount=1,LastRetryTick=9),dict(RetryCount=1,LastRetryTick=10,UnacknowledgedRetries=1),
                           dict(RecentLoss=dict(BuilderPercent=101,FinisherPercent=None)),
                           dict(RecentLoss=dict(BuilderPercent=None,FinisherPercent=None)),
                           dict(TargetHealthLossPercent=5,SpellDamagePercent=None),
                           dict(TargetHealthLossPercent=round(500/287,6),SpellDamagePercent=1),
                           dict(TargetHealthLossPercent=None,SpellDamagePercent=None),
                           dict(RetryCount=100,LastRetryTick=10),dict(After=None),dict(NetPowerSpent=10),dict(TargetHealthLoss=100),dict(SpellDamage=120),dict(StepIndex=1),dict(DamageSource="spell"),
                           dict(Before=dict(rows[0]["Timeline"]["Observations"][0]["Before"],EffectsIndex=4))]:
                bad=row(4)
                bad["Timeline"]["Observations"][0].update(change)
                save(rows+[bad])
                self.assertEqual(run("--sequences",model).returncode,2)
                self.assertEqual(model.read_bytes(),saved)

    def train_sequences(self, battles):
        with tempfile.TemporaryDirectory() as tmp:
            db = Path(tmp) / "sequence history.db"
            result = Path(tmp) / "seed.json"
            con = sqlite3.connect(db)
            with con:
                con.execute("CREATE TABLE Battles (BattleId, EndedAt, DurationMs, Steps, ClassId, Contested, Outcome)")
                for i, steps in enumerate(battles, 1):
                    con.execute("INSERT INTO Battles VALUES (?,?,?,?,?,?,?)", (
                        f"{i:032x}", 1700000000000 + i * 10000, 1300, json.dumps(steps), 4, 0, "kill"))
            con.close()
            original = db.read_bytes()
            run = subprocess.run(["dotnet", trainer, "--sequences", result, db, db],
                                 capture_output=True, text=True)
            self.assertEqual(run.returncode, 0, run.stderr)
            self.assertEqual(original, db.read_bytes())
            return json.loads(result.read_bytes()), run.stdout

    @staticmethod
    def terminal(delay, **changes):
        first = dict(Tick=10, OffsetMs=50, Health=130, MaxHealth=287, SpellId=1757,
                     Energy=60, Points=1, Feedback="confirmed", Builder=1757, Finisher=6760,
                     Candidates=[1757,6760], Exclusion=None, Acknowledged=True)
        last = dict(first, Tick=12, OffsetMs=1300-delay, Health=45, SpellId=6760, Points=2,
                    Feedback="kill_pending", Acknowledged=True)
        last.update(changes)
        return [first, last]

    def test_sequence_terminal_timing_keeps_its_label_in_training_and_holdout(self):
        delays = [1, 1000, 500, 700, 400]
        seed, output = self.train_sequences([self.terminal(ms) for ms in delays])
        self.assertEqual((seed["Samples"], seed["TimingSamples"]), (10, 5))
        first, last = seed["Cells"]
        self.assertEqual((first["Next"], first.get("TimingCount", 0)), ([], 0))
        self.assertEqual((last["Spell"], last["Prefix"], last["Next"]), (6760, [1757], []))
        self.assertEqual((last["Count"], last["TimingCount"]), (5, 5))
        self.assertAlmostEqual(last["Time"], sum(delays)/5)
        self.assertIn("coverage=1/1, prefix=0,", output)
        self.assertIn("timingCoverage=1/1", output)

    def test_sequence_terminal_must_be_fresh_acknowledged_and_actually_last(self):
        missing = self.terminal(100)
        del missing[-1]["Acknowledged"]
        trailing = self.terminal(200)
        trailing.append(dict(trailing[-1], Feedback="blocked", SpellId=0))
        cases = [missing, trailing, self.terminal(0), self.terminal(1001),
                 self.terminal(300, Acknowledged=False), self.terminal(300, Acknowledged=None),
                 self.terminal(300, Tick=10), self.terminal(300, Tick=9), self.terminal(300, Tick=0),
                 self.terminal(300, Feedback="pending"), self.terminal(300, Health=0),
                 self.terminal(300, Points=6)]
        reordered = self.terminal(300)
        reordered[0]["OffsetMs"] = reordered[1]["OffsetMs"]
        cases.append(reordered)
        seed, _ = self.train_sequences(cases)
        self.assertEqual(seed["Samples"], len(cases))
        self.assertEqual(seed.get("TimingSamples", 0), 0)
        self.assertTrue(all(c["Spell"] == 1757 and not c["Next"] for c in seed["Cells"]))

    def test_unsupported_terminal_does_not_enter_sequence_seed(self):
        seed,_=self.train_sequences([self.terminal(500,SpellId=5171,Candidates=[5171]) for _ in range(2)])
        self.assertEqual(seed["Samples"],2)
        self.assertEqual(seed.get("TimingSamples",0),0)
        self.assertEqual([c["Spell"] for c in seed["Cells"]],[1757])

    def test_sequence_terminal_is_not_joined_across_unconfirmed_step(self):
        first, last = self.terminal(500)
        battle = [first, dict(first, Tick=11, OffsetMs=100, Feedback="no_effect"), last]
        seed, _ = self.train_sequences([battle, battle])
        self.assertEqual(seed["TimingSamples"], 2)
        self.assertTrue(all(not c["Prefix"] and not c["Next"] for c in seed["Cells"]))

    def test_sequence_timing_alone_never_reports_a_confirmed_prediction(self):
        seed, output = self.train_sequences([[self.terminal(ms)[-1]] for ms in (700, 500)])
        self.assertEqual((seed["Samples"], seed["TimingSamples"]), (2, 2))
        self.assertIn("coverage=0/0, prefix=0, MAE=unavailable", output)
        self.assertIn("timingCoverage=1/1", output)

    def test_sequences_holdout_and_discontinuities(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            db = root / "history.db"
            result = root / "seed.json"

            def train(*inputs):
                return subprocess.run(["dotnet", trainer, "--sequences", result, *inputs],
                                      capture_output=True, text=True)

            def step(tick, offset, spell, hp, **extra):
                return dict(Tick=tick, OffsetMs=offset, Health=hp, MaxHealth=287,
                            SpellId=spell, Energy=60, Points=1, Feedback="confirmed", **extra)

            con = sqlite3.connect(db)
            with con:
                con.execute("CREATE TABLE Battles (BattleId, EndedAt, DurationMs, Steps, ClassId, Contested, Outcome)")
                for i in [5, 3, 2, 1, 4]:
                    steps = [
                        step(1, 0, 2764, 250), step(2, 100, 1757, 210),
                        step(2, 120, 6760, 200), step(3, 140, 1757, 160),
                        dict(step(4, 160, 6760, 150), Feedback="no_effect"),
                        step(5, 180, 1757, 120), step(6, 190, 6760, 110, Acknowledged=False),
                        step(7, 200, 2098 if i == 5 else 6760, 70),
                        dict(step(8, 300, 6760, 30), Feedback="kill_pending"),
                    ]
                    con.execute("INSERT INTO Battles VALUES (?,?,?,?,?,?,?)", (
                        f"{i:032x}", 1700000000000 + i * 10000, 1300, json.dumps(steps), 4, 0, "kill"))
            con.close()
            run = train(db)
            self.assertEqual(run.returncode, 0, run.stderr)
            self.assertIn("train=4, test=1, coverage=4/5, prefix=1,", run.stdout)
            first = result.read_bytes()
            seed = json.loads(first)
            self.assertEqual(seed["Samples"], 25)
            self.assertEqual([x["Prefix"] for x in seed["Cells"] if x["Prefix"]], [[2764]])
            self.assertEqual([x["Next"] for x in seed["Cells"] if x["Next"]], [[1757]])
            self.assertEqual([x["Count"] for x in seed["Cells"] if x["Spell"] == 2098], [1])
            self.assertEqual(train(db, db).returncode, 0)
            self.assertEqual(result.read_bytes(), first)

    def test_legacy_target_and_feedback(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            archive = folder / "probe.jsonl"
            result = folder / "model.json"
            rows = []

            def emit(second, event, **fields):
                rows.append(json.dumps({
                    "t": f"2026-12-24T09:00:{second:02}+08:00",
                    "eventName": event, "fields": fields,
                }))

            def battle(index, pending, *, other=False, missing=False):
                target = f"00000000-0000-0000-0000-{index:012}"
                details = dict(targetId=target, health=36, energy=53, points=2, spellId=1757)
                if not missing:
                    details["maxHealth"] = 287
                emit(index, "skill.rogue.decision", **details, reason="submitted", gameTick=index)
                if pending:
                    emit(index + 1, "skill.rogue.decision", **details, reason=pending, gameTick=index + 1)
                emit(index + (2 if pending else 1), "hunt.kill.confirmed",
                     targetId="fff" + target[3:] if other else target)

            emit(1, "skill.startup.catalog_ready", boundSpellIds="6760,1757")
            emit(2, "hunt.started")
            battle(3, "confirmed")
            battle(7, "no_effect")
            battle(10, "confirmed", other=True)
            battle(14, "", missing=True)
            battle(17, "")
            battle(20, "confirmed")
            archive.write_text("\n".join(rows), encoding="utf-8-sig")
            sequences = subprocess.run(
                ["dotnet", trainer, "--sequences", result, archive], capture_output=True, text=True
            )
            # Legacy pending submissions have no input receipt.
            self.assertEqual(sequences.returncode, 0, sequences.stderr)
            self.assertEqual(json.loads(result.read_bytes())["Samples"], 2)
            run = subprocess.run(
                ["dotnet", trainer, result, archive, archive], capture_output=True, text=True
            )
            self.assertEqual(run.returncode, 0, run.stderr)
            header, builder, finisher, cell = json.loads(result.read_bytes())
            self.assertEqual(header, [2, 1757, 6760, 2])
            expected=result.read_bytes()
            def inspect(*args):
                return subprocess.run(["dotnet",trainer,*args],capture_output=True)
            report=inspect("--baseline-coverage",result)
            self.assertEqual(report.returncode,0,report.stderr)
            stats=json.loads(report.stdout)
            self.assertEqual((stats["MinimumPerAction"],stats["SupportedGroups"],len(stats["Groups"])),(8,0,160))
            self.assertEqual([sum(g["MaxMaximum"]==limit for g in stats["Groups"])
                              for limit in [199,399,599,799,999,10000000]],[12,16,24,28,32,48])
            self.assertEqual(sum(g["BuildCount"] for g in stats["Groups"]),2)
            self.assertEqual((stats["Groups"][0]["BuildShortfall"],stats["Groups"][0]["FinishShortfall"]),(6,8))
            self.assertNotEqual(inspect("--baseline-audit",result,archive).returncode,0)
            self.assertNotEqual(inspect("--baseline-audit",result,archive,"--later").returncode,0)
            self.assertEqual(result.read_bytes(),expected)
            self.assertEqual(builder[0], 1757)
            self.assertEqual(finisher[0], 6760)
            self.assertTrue(any(builder[-6:]))
            self.assertFalse(any(finisher[-6:]))
            self.assertEqual(cell[-3:], [2, 2000, 0])

            # A new probe may emit its first exclusion marker after the final kill.
            # Importing any part of this file would bypass the SQLite filters.
            saved = result.read_bytes()
            emit(19, "combat.learning.battle", excluded=True)
            mixed = folder / "mixed.jsonl"
            mixed.write_text("\n".join(rows), encoding="utf-8")
            bad = subprocess.run(
                ["dotnet", trainer, result, archive, mixed], capture_output=True, text=True
            )
            self.assertNotEqual(bad.returncode, 0)
            self.assertIn("combat-learning.db", bad.stderr)
            self.assertEqual(saved, result.read_bytes())

    def test_legacy_open_and_late_parse_errors_preserve_existing_output(self):
        with tempfile.TemporaryDirectory() as tmp:
            path=Path(tmp)/"old.jsonl"
            model=Path(tmp)/"model.json"
            previous=b"previous model"
            model.write_bytes(previous)
            for suffix in [None, "{", '{"eventName":"hunt.started"}',
                           '{"eventName":"skill.startup.catalog_ready","fields":{}}']:
                if suffix is not None:
                    path.write_text('{"eventName":"unrelated"}\n'+suffix,encoding="utf8")
                result=subprocess.run(["dotnet",trainer,model,path],capture_output=True)
                self.assertEqual(result.returncode,2,result.stderr)
                self.assertIn(b"Existing output unchanged",result.stderr)
                self.assertEqual(model.read_bytes(),previous)
                self.assertFalse(list(Path(tmp).glob("*.tmp")))

    def test_quality_filters_duplicate_sources_and_atomic_output(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            db = folder / "data.db"
            result = folder / "model.json"

            def train(*inputs):
                return subprocess.run(
                    ["dotnet", trainer, result, *inputs], capture_output=True, text=True
                )

            def step(tick, **changes):
                return {
                    "Tick": tick, "Health": 34, "MaxHealth": 287, "Energy": 50,
                    "Points": 2, "Builder": 1757, "Finisher": 6760, "SpellId": 1757,
                    "Feedback": "confirmed", "OffsetMs": 700, "Candidates": [1757, 6760],
                    **changes,
                }

            con = sqlite3.connect(db)
            with con:
                con.execute("CREATE TABLE Battles (BattleId, EndedAt, DurationMs, Steps, ClassId, Contested, Outcome)")
                for i in range(1, 6):
                    steps = [
                        step(i), step(i), step(i + 1, Feedback="no_effect"),
                        step(i + 2, Candidates=[6760]), step(i + 3, MaxHealth=0),
                        step(i + 4, OffsetMs=-1), step(i + 5, Energy=-1),
                        step(i + 6, Feedback="kill_pending", OffsetMs=900, SpellId=6760),
                        step(i + 7, Candidates=[]),
                        step(i + 8, Candidates=[1757]),
                        step(i + 9, Candidates=[1757, 6760, 5171]),
                        step(i + 10, Acknowledged=False, OffsetMs=950),
                        step(i + 11, Feedback="kill_pending", Acknowledged=True, OffsetMs=1000, SpellId=6760),
                    ]
                    con.execute("INSERT INTO Battles VALUES (?, ?, ?, ?, ?, ?, ?)", (
                        f"{i:032x}", 1700000000000 + i * 10000, 1100, json.dumps(steps),
                        3 if i == 3 else 4, int(i == 4), "kill" if i != 5 else "abandoned",
                    ))
            con.close()
            once = train(db)
            self.assertEqual(once.returncode, 0, once.stderr)
            first = result.read_bytes()
            self.assertEqual(json.loads(first)[0], [2, 1757, 6760, 4])
            twice = train(db, db)
            self.assertEqual(twice.returncode, 0, twice.stderr)
            self.assertEqual(first, result.read_bytes())
            archive = folder / "empty.jsonl"
            archive.write_text("", encoding="utf-8")
            self.assertNotEqual(train(archive).returncode, 0)
            self.assertEqual(first, result.read_bytes())


if __name__ == "__main__":
    trainer = Path(sys.argv.pop(1)).resolve(strict=True)
    unittest.main()
