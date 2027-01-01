"""Offline checks for the AIEngine V1.2 design snippets. Trusted local docs only."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import re
import sqlite3
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parent

def blocks(doc, lang):
    return re.findall("^```" + lang + r"\n(.*?)^```", doc, re.M | re.S)

def read_docs():
    docs = [f.read_text(encoding="utf-8") for f in ROOT.glob("*V1.2.md")]
    assert len(docs) == 2
    for doc in docs:
        assert re.findall(r"^\| T(\d+) ", doc, re.M) == [f"{i:02}" for i in range(1,39)]
        for link in re.findall(r"\]\(([^)]+)\)",doc):
            assert (ROOT / link).is_file(), link
    spec, impl = sorted(docs, key=lambda s: "CREATE TABLE" in s)
    cfg, envelope = map(json.loads, blocks(impl,"json"))
    rows = [json.loads(x) for x in blocks(spec,"jsonl")[0].splitlines()]
    obs,d,a,post,feedback=rows
    assert [e["seq"] for e in rows] == list(range(1,6))
    assert envelope["project"] == cfg["projectId"]
    assert envelope["payload"] == {k:v for k,v in obs.items() if k not in ("seq","event")}
    assert obs["snapshot"] == d["snapshot"] and post["snapshot"] == feedback["nextSnapshot"]
    assert feedback["actionId"] == a["actionId"]
    assert feedback["decision"] == a["decision"] == d["decision"]
    assert a["action"] == d["selected"] == d["baseline"] != d["suggestion"]
    assert set(d["candidates"]) == {x["id"] for x in cfg["actions"]}
    print("T01-T38 mapping, links, JSON and event references OK")
    return impl, rows

def check_db(path, impl, rows):
    ddl,claim,evaluate,publish = blocks(impl,"sql")
    finish,release = [s for s in publish.split(";") if s.strip()]
    a,b = sqlite3.connect(path),sqlite3.connect(path)
    try:
        a.executescript(ddl)
        insert="INSERT INTO events VALUES(?,?,?,?,?,?,?,?,?,?)"
        for e in rows:
            raw=json.dumps(e,sort_keys=True)
            values=("p",str(e["seq"]),"i","s","host",e["seq"],"ep",e["event"],raw,
                    hashlib.sha256(raw.encode()).hexdigest())
            a.execute(insert,values)
        for bad in (values,("p","other",*values[2:])):
            try:
                a.execute(insert,bad)
            except sqlite3.IntegrityError:
                continue
            raise AssertionError("duplicate accepted")
        a.execute(insert,("q",*values[1:]))
        a.execute("INSERT INTO releases VALUES('p','x',0,'mechanical',NULL)")
        add="INSERT INTO jobs(id,project,dedup,status,config) VALUES(?,'p','k','Ready','{}')"
        a.execute(add,("job",))
        try:
            a.execute(add,("job2",))
        except sqlite3.IntegrityError:
            pass
        else:
            raise AssertionError("duplicate live job")
        a.commit()
        x=dict(id="job",project="p",scope="x",now=1,until=10,worker="a",generation=1,
               checkpoint="cp",candidate="m",expected=0)
        y=dict(x,worker="b",generation=2,until=20)
        def apply(db,sql,params):
            with db:
                return db.execute(sql,params).rowcount
        assert apply(a,claim,x)==1
        assert apply(b,claim,y)==0
        y["now"]=x["now"]=10
        assert apply(a,evaluate,x)==0
        assert apply(b,claim,y)==1
        assert apply(a,evaluate,x)==0
        assert apply(b,evaluate,y)==1
        def promote(db,params):
            db.execute("BEGIN IMMEDIATE")
            for sql in (finish,release):
                if db.execute(sql,params).rowcount != 1:
                    db.rollback()
                    return False
            db.commit()
            return True
        assert not promote(a,x)
        assert not promote(b,dict(y,expected=42))
        assert a.execute("SELECT status FROM jobs").fetchone()==("Evaluating",)
        assert promote(b,y)
        assert a.execute("SELECT revision,current_bundle,previous_bundle FROM releases").fetchone()==(1,"m","mechanical")
        assert not promote(b,y)
        assert a.execute("PRAGMA integrity_check").fetchone()==("ok",)
        print("SQLite",sqlite3.sqlite_version,"dedup, two connections, lease expiry, rollback and CAS OK")
    finally:
        a.close()
        b.close()

def metrics():
    def entropy(p):
        return -sum(x*math.log2(x) for x in p if x)
    def js(p,q):
        return entropy([(a+b)/2 for a,b in zip(p,q)])-(entropy(p)+entropy(q))/2
    assert js([.5,.5],[.5,.5])==0 and js([1,0],[0,1])==1
    for route,cost in [("RLURRRRD",8),("URRRRD",6),("DRRRRU",6)]:
        x,y=0,1
        for step in route:
            x+=int(step=="R")-int(step=="L")
            y+=int(step=="D")-int(step=="U")
            assert 0<=x<5 and 0<=y<3 and (x,y)!=(2,1)
        assert (x,y)==(4,1) and len(route)==cost
    print("Entropy examples and route costs 8/6/6 OK (no training)")

def dotnet(tmp,impl):
    line=subprocess.check_output(["dotnet","--list-sdks"],text=True).splitlines()[-1]
    sdk=Path(line.split("[",1)[1].rstrip("]"))/line.split()[0]
    nuget=Path(os.getenv("NUGET_PACKAGES",str(Path.home()/".nuget/packages")))
    bases=[sdk.parent.parent/"packs/Microsoft.NETCore.App.Ref",nuget/"microsoft.netcore.app.ref"]
    refs=[x for base in bases for x in base.glob("8.0.*/ref/net8.0") if (x/"System.Runtime.dll").exists()]
    if not refs:
        raise RuntimeError("Local .NET 8 reference assemblies required")
    ref=max(refs,key=lambda x:int(x.parent.parent.name.split(".")[-1]))
    (tmp/"Program.cs").write_text("\n".join(blocks(impl,"csharp")),encoding="utf-8")
    (tmp/"refs.rsp").write_text("\n".join(f'-r:"{f}"' for f in ref.glob("*.dll")),encoding="utf-8")
    (tmp/"Test.runtimeconfig.json").write_text(json.dumps({"runtimeOptions":{"tfm":"net8.0",
        "framework":{"name":"Microsoft.NETCore.App","version":"8.0.0"}}}),encoding="utf-8")
    subprocess.run(["dotnet",str(sdk/"Roslyn/bincore/csc.dll"),"-nologo","-nostdlib",
        "-langversion:12","-nullable:enable","-out:Test.dll","@refs.rsp","Program.cs"],cwd=tmp,check=True)
    subprocess.run(["dotnet","Test.dll"],cwd=tmp,check=True)
    print("net8.0 reference pack",ref.parent.parent.name,"SDK",sdk.name)

if __name__=="__main__":
    if not __debug__:
        raise RuntimeError("Run Python without -O")
    cli=argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--dotnet",action="store_true")
    args=cli.parse_args()
    impl,rows=read_docs()
    metrics()
    with tempfile.TemporaryDirectory() as folder:
        tmp=Path(folder)
        check_db(tmp/"test.db",impl,rows)
        if args.dotnet:
            dotnet(tmp,impl)
