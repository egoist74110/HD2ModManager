"""Independent ZIP slice verifier. No generated HUDdle source is checked in."""
from pathlib import Path
import sys
root=Path(__file__).resolve().parent
sys.path.insert(0,str(root.parent/"HuddleAudit"))
from audit import original,LuaRuntime
adapter=(root/"huddle.lua").read_text("utf8")
blocks=[]
for span in adapter.split("-- HUDDLE_RANGES ")[1].splitlines()[0].split():
    lo,hi=map(int,span.split("-"))
    blocks.append("-- upstream "+span+"\n"+"\n".join(original[lo:hi+1])+"\n")
source=adapter.replace("-- HUDDLE_CORE","".join(blocks))
if __name__=="__main__":
    lua=LuaRuntime()
    lua.execute((root/"fake_host.lua").read_text("utf8"))
    lua.execute(source+"""
local s={clock=0,scoutEpoch=1,session=7,me="me"}
local X=huddle(s,print)
for i=1,150 do s.clock=i*.25; X.network(); X.refresh(1,10,20,30) end
print(#X.TY.probe,X.watch.generation)
""")
