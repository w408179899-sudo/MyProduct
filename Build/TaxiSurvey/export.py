"""Export two matching hover sessions into a NEW, anonymous evidence file."""
import json
import re
import sys
from pathlib import Path


def require(ok, why):
    if not ok:
        raise ValueError(why)


def read(path):
    raw = Path(path).read_bytes()
    text = raw.decode("utf-16" if raw.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig")
    header, *rows = [json.loads(x) for x in text.splitlines() if x.strip()]
    require(header["OnTaxi"] is False and not header["Blocked"], "invalid start")
    scans = [x["scan"] for x in rows if x.get("scan", {}).get("mapOpen")
             and x["scan"]["outcome"] == "published" and x["scan"]["taxiButtonCount"]]
    require(scans, "no published map")
    scan = scans[-1]
    require(scan["viewportBounds"] == "{X=0,Y=0,Width=1280,Height=720}", "unexpected viewport")
    require(len({s["mapBounds"] for s in scans}) == 1 and
            len({s["sessionGeneration"] for s in scans}) == 1 and
            all(s["processId"] == header["ProcessId"] and not s["blocked"] for s in scans),
            "map or session changed")
    x, y, w, h = map(int, re.findall(r"-?\d+", scan["mapBounds"]))
    require(0 <= x < x+w <= 1280 and 0 <= y < y+h <= 720, "invalid map bounds")
    nodes = {}
    points = {}
    origins = set()
    for row in rows:
        if "Slot" not in row:
            continue
        slot = row["Slot"]
        origins.add(row["EntryId"])
        left, top, width, height = (row["Bounds"][k] for k in ("X","Y","Width","Height"))
        px, py = (row["Position"][k] for k in ("X","Y"))
        require(x <= left <= px < left+width <= x+w and y <= top <= py < top+height <= y+h, "cursor outside")
        require(slot > 0 and slot not in nodes and row["Label"].strip(), "duplicate or missing label")
        detail = row["Detail"]
        coins = re.compile(r"(\d+)\|A:coin-(gold|silver|copper):14:14:2:0\|a")
        fare = None
        if detail.strip().rstrip(".。") not in ("你在这里","You are here","You Are Here"):
            require(coins.findall(detail) and not coins.sub("", detail).strip(), "unverified tooltip")
            fare = sum(int(n)*{"gold":10000,"silver":100,"copper":1}[unit] for n,unit in coins.findall(detail))
        nodes[slot] = dict(slot=slot, label=row["Label"], bounds=[left,top,width,height],
                           relativeCenter=[left+width//2-x,top+height//2-y], fareCopper=fare)
        points[slot] = [px,py]
    require(len(origins) == 1 and len(nodes) == scan["taxiButtonCount"] and
            set(nodes) == set(map(int,scan["taxiButtonSlots"].split(","))), "incomplete sweep")
    require(len({node["label"] for node in nodes.values()}) == len(nodes), "ambiguous tooltip")
    return (header, scan, dict(layout=header["layout"], mapId=header["Map"], origin=origins.pop(),
            viewport=[1280,720], mapBounds=[x,y,w,h], nodes=[nodes[k] for k in sorted(nodes)]), points)


def export(first, second, output):
    a, s, data, p = read(first)
    b, t, other, q = read(second)
    require(a["Player"] == b["Player"] and a["at"] != b["at"] and
            s["sessionGeneration"] != t["sessionGeneration"], "need two distinct runs for one character")
    require(data == other, "different observations, retain logs for review")
    data["observedAt"] = [a["at"], b["at"]]
    for node in data["nodes"]:
        node["hoverPoints"] = [p[node["slot"]], q[node["slot"]]]
    with open(output, "x", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False, indent=2)
        f.write("\n")


if __name__ == "__main__":
    export(*sys.argv[1:])
