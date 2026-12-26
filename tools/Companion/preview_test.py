"""Exercise the preview renderer and export selected poses for Blender."""
import json,sys
from pathlib import Path
from motion_sample import source,lua,initial,sample

start,advance,display,items=lua.execute(source+"\nreturn previewGesture,advance,previewPose,previews")
floor=lua.eval("function() return 0 end")
clear=lua.eval("function() return true end")
for fps in (30,60,120):
    rows=[]
    pet=initial()
    start(pet,items[40],0,0,0)
    seen=set()
    for frame in range(120*fps):
        pet.clock+=1/fps
        advance(pet,1/fps,0,0,0,floor,floor,None,clear)
        if not pet.preview: break
        p=pet.preview
        seen.add(p.name)
        d=display(pet,floor,clear)
        assert not pet.dead and not pet.combat and not pet.reaction
        if fps==60 and p.name in ("sleep","wake","cover","panic","rejoin","stars"):
            rows.append(dict(sample(d),action=p.name))
    assert len(seen)==39 and not pet.preview and not pet.orbit
    print(fps,len(seen),round(pet.clock,2))
    if rows and len(sys.argv)>1:
        Path(sys.argv[1]).write_text(json.dumps(rows,allow_nan=False),"utf8")
        print([(i+1,r['action']) for i,r in enumerate(rows) if i==0 or r['action']!=rows[i-1]['action']])
