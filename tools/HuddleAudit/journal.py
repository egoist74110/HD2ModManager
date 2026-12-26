"""Read-only HUDdle journal check. Output contains counts and line numbers, no peer IDs."""
from collections import Counter
from pathlib import Path
import re, os, sys

def sessions(lines):
    version = None
    world = None
    for i,line in enumerate(lines,1):
        v = re.search(r"HUDdle (\d+\.\d+\.\d+) on Chef",line)
        if v or ("objects sorted:" in line and " s into this world)" in line):
            if world and world["events"]:
                yield world
            if v:
                version = v[1]
                world = None
            else:
                world = dict(version=version,start=i,events=Counter(),zones={},beacons=set(),
                             active={},shows=[],role="unknown",end=None)
        if not world:
            continue
        m = re.search(r"NEW objective obj (\d+) \(type \w+ ([\w_]+),.*?\) at (-?[\d.]+) (-?[\d.]+)",line)
        if m:
            name=m[2]
            world["events"][name]+=1
            xy=(float(m[3]),float(m[4]))
            if name.startswith("landing_zone"):
                world["zones"].setdefault(m[1],set()).add(xy)
            elif name=="hellpod_extraction_beacon":
                world["beacons"].add(xy)
        m = re.search(r"t=([\d.]+) obj (\d+) type \w+ landing_zone\w* active \(\w+\): false > true",line)
        if m:
            world["active"].setdefault(m[2],[]).append((i,float(m[1])))
        m = re.search(r"\[([\d.]+) s\] compass: the extraction shown",line)
        if m:
            world["shows"].append((i,float(m[1])))
        if "mission end journal:" in line and "other players" in line and "the shuttle" in line:
            world["role"]=("host-or-solo" if "the host or alone" in line else
                           "guest" if "a guest in " in line else "check-summary")
            world["end"]=i
            yield world
            world=None
    if world and world["events"]:
        yield world

def summary(w):
    locations=set().union(*w["zones"].values())
    transitions=[v for k,values in w["active"].items() if k in w["zones"] for v in values]
    delta=None
    if len(w["zones"])==len(locations)==len(transitions)==len(w["shows"])==1:
        delta=round(w["shows"][0][1]-transitions[0][1],2)
    return dict(version=w['version'],world_line=w["start"],end_line=w["end"],role=w["role"],
                zones=len(locations),active_transitions=len(transitions),
                beacon_matches=len(locations & w["beacons"]),shown_minus_active_seconds=delta,
                new_objective_labels=dict(w["events"]))

if __name__=="__main__":
    path=Path(sys.argv[1]) if len(sys.argv)>1 else Path(os.environ["APPDATA"])/"Arrowhead/Helldivers2/minimal_hud.log"
    with path.open(encoding="utf8",errors="replace") as stream:
        rows=[summary(s) for s in sessions(stream)]
    for row in rows:
        print(row)
    print("0.9.3 complete journal segments:",sum(r["version"]=="0.9.3" and r["end_line"] is not None for r in rows))
