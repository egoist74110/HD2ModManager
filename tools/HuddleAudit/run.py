"""Run each fixture both unchanged and with condition probes."""
import audit,contextlib,io,runpy,sys
from pathlib import Path

if not __debug__:
    raise RuntimeError("Run without -O to enable assertions")
baseline={}
for audit.measuring in [False,True]:
    sys.modules.pop("runtime",None)
    for name in ["icons","network3","schedule","guest2","learn2","cluster2","probe","meter"]:
        with contextlib.redirect_stdout(io.StringIO()) as buf:
            runpy.run_path(str(Path(__file__).with_name(name+".py")))
        if audit.measuring:
            assert baseline[name]==buf.getvalue(),name
        else:
            baseline[name]=buf.getvalue()
        print("instrumented" if audit.measuring else "baseline", name,buf.getvalue().strip().splitlines()[-1:])
print("total",len(audit.sites),"both",sum(len(x)==2 for x in audit.sites.values()))
for a,b in sorted(audit.ranges):
    groups = {k:v for k,v in audit.sites.items() if a<=int(k.split('.')[0])<=b}
    print(a,b,len(groups),[sum(len(v)==n for v in groups.values()) for n in [2,1,0]])
    for outcome in [set(),{False},{True}]:
        missing=[k for k,v in groups.items() if v==outcome]
        if missing:
            print(str(outcome), " ".join(missing))
expected={"32493.11","32503.9","32654.7","32699.7","32724.5","33661.9"}
assert len(audit.sites)==530
assert all(v=={True,False} or (k in expected and v=={k!="32724.5"}) for k,v in audit.sites.items())
