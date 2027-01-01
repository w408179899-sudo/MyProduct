"""Verify the handbook in isolation. No project is written outside the temporary directory."""
import argparse, hashlib, json, os, re, sqlite3, subprocess, tempfile
from pathlib import Path
from xml.etree import ElementTree as ET
root = Path(__file__).resolve().parent
def read(name):
    return (root / name).read_text(encoding="utf8")
def handbook():
    doc=next(p for p in root.parent.glob("*V1.0.md")
             if "implementation-v1/check.py" in p.read_text(encoding="utf8"))
    body=doc.read_text(encoding="utf8")
    for link in re.findall(r"\]\(([^)]+)\)",body):
        assert (root.parent/link).is_file(),link
    table=body.split("### 12.1")[1].split("**")[0]
    ids=[row.split("|")[1].strip() for row in table.splitlines() if re.match(r"^\| [A-E]\d\d ",row)]
    assert len(set(ids))==len(ids)==14
    tests=[int(n) for row in table.splitlines() if re.match(r"^\| [A-E]\d\d ",row)
           for n in re.findall(r"T(\d\d)",row.split("|")[2])]
    assert sorted(tests)==list(range(1,39))
    print("Handbook links, 14 tickets, 38 unique primary assignments OK")
    return body.split("```sql\n")[1].split("```")[0]
def run(path, validate):
    permit,advance=[s for s in handbook().split(";") if s.strip()]
    rows = list(map(json.loads, read("golden.jsonl").splitlines()))
    m = json.loads(read("m1.json"))
    if validate:
        from jsonschema import Draft202012Validator as Validator, FormatChecker
        s=json.loads(read("event.schema.json"))
        Validator.check_schema(s)
        v=Validator(s,format_checker=FormatChecker())
        for r in rows:
            v.validate(r)
        for bad in [dict(rows[0],seq=0),dict(rows[3],payload={}),
                    dict(rows[3],payload=dict(rows[3]["payload"],probability=0)),
                    dict(rows[3],unexpected=True)]:
            assert not v.is_valid(bad)
        print("Schema: 10 valid, 4 invalid as expected")
    assert [r["seq"] for r in rows]==list(range(1,11))
    assert all(r["manifest"]==m["id"] and r["profile"]==m["profile"]["id"] for r in rows)
    s,d,a,n,f=[r["payload"] for r in rows[2:7]]
    assert d["snapshot"]==s["snapshot"] and n["snapshot"]==f["nextSnapshot"]
    assert a["action"]==d["selected"]==d["baseline"]!=d["suggestion"]
    assert f["decision"]==a["decision"]==d["decision"]
    assert f["actionId"]==a["actionId"] and d["candidates"]==m["actions"]
    assert rows[-2]["payload"]["result"]=="truncated"
    assert rows[5]["mono"]-rows[4]["mono"]==f["costMs"]==rows[7]["payload"]["value"]
    def deny(c,sql):
        try:
            c.execute(sql)
        except sqlite3.IntegrityError:
            return
        raise AssertionError(sql)
    c=sqlite3.connect(path/"data.db")
    c.executescript(read("001-experience.sql"))
    for _ in range(2):
        for raw,r in zip(read("golden.jsonl").splitlines(),rows):
            digest=hashlib.sha256(raw.encode()).hexdigest()
            key=r["project"],r["eid"]
            hit=c.execute("select digest from events where project=? and eid=?",key).fetchone()
            if hit:
                assert hit==(digest,)
                continue
            c.execute("INSERT INTO events VALUES(?,?,?,?,?,?,?,?,?,?)",
                (*key,r["instance"],r["session"],r["stream"],r["seq"],r["episode"],r["event"],raw,digest))
    assert c.execute("SELECT count(*) FROM events").fetchone()==(10,)
    c.execute("INSERT INTO manifests VALUES('sandbox','m1',?,?)",(read("m1.json"),hashlib.sha256(read("m1.json").encode()).hexdigest()))
    c.execute("INSERT INTO datasets VALUES('sandbox','ds','m1','2027-01-01T00:01:00Z')")
    c.execute("INSERT INTO splits VALUES('sandbox','ds','map001','train')")
    deny(c,"INSERT INTO splits VALUES('sandbox','ds','map001','test')")
    c.execute("INSERT INTO samples VALUES('sandbox','ds','row1','map001','transition','ok','{}')")
    deny(c,"INSERT INTO lineage VALUES('sandbox','ds','row1','bad')")
    for r in rows[2:7]:
        c.execute("INSERT INTO lineage VALUES('sandbox','ds','row1',?)",(r["eid"],))
    assert len(c.execute("SELECT * FROM lineage").fetchall())==5
    assert not c.execute("PRAGMA foreign_key_check").fetchall()
    c.commit()
    c.close()
    h=sqlite3.connect(path/"host.db")
    h.executescript(read("002-host.sql"))
    h.execute("INSERT INTO control VALUES('sandbox','route',3,2,1)")
    for stmt in ["INSERT INTO consumed_permits VALUES('sandbox','p','route',3)",
                 "INSERT INTO ledger VALUES('sandbox','i1','s','route',3,'d1','a1','{}','Submitting',0)"]:
        h.execute(stmt)
        deny(h,stmt)
    h.commit()
    args=dict(project="sandbox",permit="safe",scope="route",epoch=3,target=3,
              source=2,revision=1,cap=2)
    def promote():
        try:
            h.execute(permit,args)
            if h.execute(advance,args).rowcount != 1:
                h.rollback()
                return False
            h.commit()
            return True
        except sqlite3.IntegrityError:
            h.rollback()
            return False
    assert not promote()
    args["cap"]=3
    assert promote() and not promote()
    assert h.execute("SELECT epoch,level FROM control").fetchone()==(4,3)
    h.close()
    h=sqlite3.connect(path/"host.db")
    assert h.execute("SELECT status FROM ledger").fetchone()==("Submitting",)
    h.close()
    print("Golden trace, double import, split, lineage, permit and ledger OK")
def make(path):
    projects=json.loads(read("projects.json"))
    for name,conf in projects.items():
        folder=path/("AIEngine."+name)
        folder.mkdir()
        project=ET.Element("Project",Sdk="Microsoft.NET.Sdk")
        props=ET.SubElement(project,"PropertyGroup")
        settings={"TargetFramework":"net8.0","Nullable":"enable","LangVersion":"12.0",
                  "ImplicitUsings":"enable","TreatWarningsAsErrors":"true","RestorePackagesWithLockFile":"true"}
        if name=="Desktop":
            settings.update(TargetFramework="net8.0-windows",UseWindowsForms="true")
        if name=="Tests":
            settings.update(IsTestProject="true",IsPackable="false")
        if "output" in conf:
            settings["OutputType"]=conf["output"]
            (folder/"Program.cs").write_text("return 0;",encoding="utf8")
        for k,v in settings.items():
            ET.SubElement(props,k).text=v
        items=ET.SubElement(project,"ItemGroup")
        for r in conf.get("refs",[]):
            ET.SubElement(items,"ProjectReference",Include=f"../AIEngine.{r}/AIEngine.{r}.csproj")
        for p,v in conf.get("packages",{}).items():
            el=ET.SubElement(items,"PackageReference",Include=p,Version=f"[{v}]")
            if p=="xunit.runner.visualstudio":
                el.set("PrivateAssets","all")
        ET.indent(project)
        ET.ElementTree(project).write(folder/(folder.name+".csproj"),encoding="utf-8")
    (path/"AIEngine.Core/Contracts.cs").write_text(read("Contracts.cs"),encoding="utf8")
    (path/"AIEngine.Tests/GuardTests.cs").write_text("""
using AIEngine.Core;
using Xunit;
using Microsoft.Data.Sqlite;
public sealed class GuardTests {
    [Fact] public void StaleAndLate() {
        var b=new Binding("p","i","s","ep","route","m","profile","model",3);
        var r=new Request("d",b,new Snapshot("s1",0,1000,"c","{}",true),
            [new Candidate("r","right","{}",[],true)],10);
        var a=new Advice("d",b,"s1","r",Reject.None,null,null);
        Assert.Equal(Reject.None,Guard.Check(r,a,b,9));
        Assert.Equal(Reject.Timeout,Guard.Check(r,a,b,10));
        Assert.Equal(Reject.Stale,Guard.Check(r,a,b with {Profile="other"},9));
        Assert.Equal(Reject.Stale,Guard.Check(r,a,b with {Epoch=4},9));
        Assert.Equal(Reject.Illegal,Guard.Check(r,a with {Id="x"},b,9));
    }
    [Fact] public void NativeSqlite() {
        SQLitePCL.Batteries_V2.Init();
        using var db=new SqliteConnection("Data Source=:memory:");
        db.Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT 42";
        Assert.Equal(42L,cmd.ExecuteScalar());
    }
}
""",encoding="utf8")
def build(path):
    make(path)
    def dot(*args):
        subprocess.run(["dotnet",*args],cwd=path,check=True)
    dot("new","sln","--format","sln","-n","AIEngine")
    dot("sln","AIEngine.sln","add",*map(str,path.glob("*/*.csproj")))
    cache=os.environ.get("NUGET_PACKAGES",str(Path.home()/".nuget/packages"))
    dot("restore","AIEngine.sln","--source",cache,"-p:NuGetAudit=false")
    dot("build","AIEngine.sln","--no-restore","-c","Release","-v:q")
    dot("test","AIEngine.Tests","--no-build","-c","Release")
if __name__=="__main__":
    if not __debug__:
        raise SystemExit("Run without -O")
    p=argparse.ArgumentParser()
    p.add_argument("--schema", action="store_true")
    p.add_argument("--dotnet", action="store_true")
    args=p.parse_args()
    with tempfile.TemporaryDirectory() as tmp:
        run(Path(tmp),args.schema)
        if args.dotnet:
            build(Path(tmp))
