"""Compare a separate head chain and body collider with the IAS native preview on identical inputs."""
import argparse
import math
import sys
from pathlib import Path

from lupa.luajit21 import LuaRuntime

ROOT = Path(__file__).resolve().parents[2]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("tool", type=Path, help="HD2-PhysBoneTool checkout containing physbone/core and bin")
args = parser.parse_args()
sys.path.insert(0, str((args.tool / "physbone").resolve()))
from core.native_preview import NativePreview

lua = LuaRuntime()
compat = lua.execute((ROOT / "HD2PhysBoneCompat/src/physbone_compat.lua").read_text(encoding="utf-8-sig"))
setup = lua.eval("""function(M, collision)
    local chain={anchor="root",swing=false,bend=true,force={0,0,-4},stiffness=6,damping=.25,joints={}}
    local output={chain={},tip={}}
    for i=0,2 do
        local name="n"..i
        chain.joints[i+1]={name=name,slot=i,rest={0,.1*i,0},radius=.002,group=1,mask=1,
            stiffness=1,damping=1,limit=0,angle=0,angle2=0,mode=0,ref={0,1,0},axis={1,0,0},driver=""}
        output.chain[i+1]={name=name}
    end
    local head={step=1/120,source="head",chains={chain},links={},shapes={},poses={}}
    local state=M.bind_ias_graphs({head},{output},function()return 1 end,error)[1]
    local body={g={step=1/120,source="body",links={}},chains={},poses={},shapes={},slots={},drivers={}}
    if collision then
        local a={anchor="root",slot=-1,offset={0,0,-.008},driver=""}
        local b={anchor="root",slot=-1,offset={0,0,1},driver=""}
        body.shapes[1]={s={ordinal=1,kind=2,flags=0,group=1,mask=1,radius=0,a=a,b=b},na=1,nb=1}
    end
    local root
    local function pose()return root end
    local world=M.ias_equipment_world({{state=state,pose=pose},{state=body,pose=pose}})
    return function(x,y,z,angle)
        root={x,y,z,0,0,math.sin(angle/2),math.cos(angle/2)}
        assert(M.advance_ias_world(world,1/60,.25))
        return unpack(state.chains[1].points[3].draw)
    end
end""")

for scenario in ("running", "turn", "contact"):
    doc = {
        "unit_id": 1, "palette_slots": 3, "fixed_dt": 1/120,
        "bones": [dict(name=f"n{i}", palette_slot=i, parent_slot=i-1, rest_head=[0, .1*i, 0]) for i in range(3)],
        "chains": [dict(name="chain", local_bend=True, gravity=[0, 0, -4], stiffness=6, damping=.25,
                        joints=[dict(bone=f"n{i}", radius=.002) for i in range(3)])],
    }
    if scenario == "contact":
        doc["colliders"] = [dict(name="body", kind="PLANE", a=[0, 0, -.008], b=[0, 0, 1], radius=0,
                                 group_mask=1, collision_mask=1)]
    step = setup(compat, scenario == "contact")
    errors, contact_frames = [], 0
    with NativePreview(doc) as preview:
        for frame in range(240):
            t = frame/60
            angle = math.pi/2 * min(1, max(0, (frame-115)/6)) if scenario == "turn" else 0
            x, y, z = 0, 0, 0
            if scenario != "contact":
                x, y, z = .015*math.sin(2*math.pi*2*t), 2*t, .025*math.sin(2*math.pi*3*t)
            co, si = math.cos(angle), math.sin(angle)
            root = [co, -si, 0, x, si, co, 0, y, 0, 0, 1, z]
            pose, _ = preview.step(root, preview.rest, (frame+1)/60)
            px, py, pz = step(x, y, z, angle)
            local = (co*(px-x)+si*(py-y), -si*(px-x)+co*(py-y), pz-z)
            target = tuple(pose[-1][i] for i in (3, 7, 11))
            errors.append(math.dist(local, target)*1000)
            if scenario == "contact" and abs(local[2]+.006)<1e-5:
                contact_frames += 1
    peak = max(errors)
    report = (f"{scenario}: frames={len(errors)} P95={sorted(errors)[227]:.5f} mm "
              f"max={peak:.5f} mm at frame {errors.index(peak)+1}")
    if scenario == "turn":
        window = errors[116:122]
        report += f" six rotating frames: mean={sum(window)/len(window):.5f} mm"
    if scenario == "contact":
        report += f" converted tip on plane + radius: {contact_frames} frames"
    print(report)
