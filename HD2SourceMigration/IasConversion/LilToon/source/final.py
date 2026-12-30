import sys,json,struct,hashlib,zlib,lzma
from pathlib import Path
R=Path(__file__).resolve().parent/'src/liltoon_hd2_next/native_backend'
sys.path[:0]=[str(R),str(R/'runtime')]; sys.dont_write_bytecode=True
import types
for _n in ('bpy','bmesh','mathutils'): sys.modules[_n]=types.ModuleType(_n)
import mod_completion_core as M, world_light_order as W
from world_transparent_faces import authored_back
from liltoon_hd2_bridge.native_pixel_inputs import validate_material as vp

root=next(Path('out').glob('compile_attempt_*')); L=json.load(open(root/'compiled_library.json',encoding='utf8')); req=json.load(open(root/'requests.json',encoding='utf8'))
res={(r['id'],r['type']):{k:(root/v['file']).read_bytes() for k,v in r['parts'].items()} for r in L['resources']}
MT=str(M.CONFIG_TYPE); o=Path('final'); o.mkdir(exist_ok=True); v=M.DeviceValidator(); cache={}
try:
  for b in req['materials']:
    n=b['Blender_materials'][0]; ro={k:i for k,i in b['roles'].items() if (i,'16915718763308572383') in res}
    raw={k:res[i,'16915718763308572383'] for k,i in ro.items()}
    can={k:W.original(x['gpu'],k,0) for k,x in raw.items()}; pair=W.supports_binding(can,0); back=authored_back(can,0)
    ent=[]
    for k,x in raw.items():
        g,proof,c=M.ready_material(x['gpu'],k,v,cache,3,0,pair,can[k],True,back)
        toc=bytearray(x['toc']); struct.pack_into('<Q',toc,16,len(g)); vp(g,set())
        ent.append(dict(id=int(ro[k]),type=16915718763308572383,toc=bytes(toc),gpu=g,stream=b''))
        (o/f'{n}_{k}.toc').write_bytes(toc);(o/f'{n}_{k}.gpu').write_bytes(g)
        q=struct.unpack_from('<I',toc,64)[0]; ks=struct.unpack_from(f'<{q}I',toc,136); vs=struct.unpack_from(f'<{q}Q',toc,136+4*q); hi=struct.pack('<I',int(ro[k])>>32)
        print(n,k,len(toc),len(g),'pair',pair,'VS',proof['transport'].get('changed_VS_instances'),{f'{a:08x}':f'{z:x}' for a,z in zip(ks,vs)},'idpos',[p for p in range(0,len(g)-3,4) if g[p:p+4]==hi])
    M.validate_native_entries(ent)
finally: v.close()
print('OK')
