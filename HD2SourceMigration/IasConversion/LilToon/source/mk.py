import json,sys,copy
R='src/liltoon_hd2_next/native_backend/'
sys.dont_write_bytecode=True
sys.path[:0]=[R,R+'runtime']
from native_identity import *
from compile_policy import normalize
C=json.load(open(R+'runtime/standard_shader_contracts.json',encoding='utf8'))
shader=lambda x: next(k for k in C['shaders'] if k.casefold()==x)
P=json.load(open('src/liltoon_hd2_next/resources/reference_pack/reference_pack.json',encoding='utf8'))['data']
tex='69a3e0620a905624f8bf94be6526ff93'
keys=['_ShadowColor','_Shadow2ndColor','_Shadow3rdColor','_RimColor','_OutlineColor','_MainTexHSVG','_ShadowBorderColor']


def mat(f,c,name):
    base=C['shaders'][name]['defaults']
    m=dict(floats=copy.deepcopy(base['floats']),colors=copy.deepcopy(base['colors']),textures=copy.deepcopy(base['textures']),ints={},transparent=False,
      shader_guid=C['shaders'][name].get('guid','0'*32),shader_name=name,render_queue=-1,serialized_properties=4,source_inheritance=[],path='manager',name='x')
    for k,v in f.items(): assert k in m['floats'],k; m['floats'][k]=float(v)
    for k,v in c.items(): assert k in m['colors'],k; m['colors'][k]=[float(x) for x in v]
    m['textures']['_MainTex']=dict(guid=tex,scale=[1.0,1.0],offset=[0.0,0.0])
    m['textures']['_OutlineTex']=dict(guid=tex,scale=[1.0,1.0],offset=[0.0,0.0])
    return m
COMMON=dict(_UseShadow=1,_ShadowStrength=1,_LightMinLimit=0.05,_LightMaxLimit=1,_MonochromeLighting=0.5)
SETS=json.load(open('presets.json',encoding='utf8'))
opt=normalize(dict(enable_native_outline=True,defer_unsupported_properties=True))
rows=[];NS='hd2-mod-manager-liltoon'
only=sys.argv[1:]
# 镂空版与不透明版参数相同，按底图透明通道裁切，不描边。
for n,s in [*SETS.items(),*((k+'_cutout',v) for k,v in SETS.items())]:
    if only and n not in only: continue
    cut=n.endswith('_cutout')
    f={k:v for k,v in s['floats'].items() if not cut or 'Outline' not in k}
    if cut: f['_Cutoff']=.5
    m=mat({**COMMON,**f},s['colors'],shader('hidden/liltooncutout' if cut else 'hidden/liltoonoutline')); g=digest(('hd2mm/'+n).encode())[:32]
    h=request_content_hash(m,'AUTO',opt)
    roles={r:resource_id(NS,g,h,r,'') for r in requested_roles(m,opt)}
    from compile_policy import project; from texture_defaults import project as pt
    miss=pt(project(m,opt)[0],P['textures'])[1]
    if miss: print('missing',[x['properties'] for x in miss])
    rows.append(dict(missing_texture_fallbacks=miss,file_id=roles['main'],roles=roles,source_guid=g,source_sha256=semantic_hash(m),effective_sha256=h,effective_material=m,native_layout_profile='AUTO',compile_options=opt,Blender_materials=[n]))
import pathlib
PR=pathlib.Path('src/liltoon_hd2_next/resources/reference_pack').resolve()
ab=lambda v:str(PR/v['asset']) if isinstance(v,dict) and set(v)=={'asset'} else v
rec={k:ab(v) for k,v in P['textures'][tex].items()}; rec.update(row_origin='top',view='source_sRGB_view')
json.dump(dict(schema='lhd2-source-texture-library/1',files=[],data=dict(textures={tex:rec},entries=[],default_main_sampler={k:P['textures'][tex]['meta'][k] for k in('filter','wrapU','wrapV','anisotropy','mipBias')})),open('lib.json','w'))
import os
json.dump(dict(source_texture_library=os.path.abspath('lib.json'),schema='lhd2-native-build-requests/1',backend=BACKEND,namespace=NS,materials=rows,source_defaults_preserved=True,per_frame_CPU_callbacks=0,missing_texture_policy='lhd2-missing-texture-defaults/1'),open('req.json','w',encoding='utf8'),ensure_ascii=False)
for r in rows: print(r['Blender_materials'],r['roles'])
