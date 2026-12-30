# 打包 final/ 里的着色器、抖动图、中性图和前置。参数：中性图目录（BC7 DDS）、前置文件、输出文件
import sys,json,struct
from pathlib import Path
textures,prerequisite,output=map(Path,sys.argv[1:4])
items=[]
for layer in ('main','FA','outline','cutout_main','cutout_FA'):
    for part in ('skin','face','hair','cloth'):
        toc,gpu=(Path(f'final/{part}_{layer}.{e}').read_bytes() for e in ('toc','gpu'))
        assert len(toc)==2028 and struct.unpack_from('<QQ',toc,16)==(len(gpu),0) and gpu.count(gpu[4:8])==2
        items.append((f'{part}_{layer}',toc,gpu))
root=next(Path('out').glob('compile_attempt_*'))
library=json.loads((root/'compiled_library.json').read_text(encoding='utf8'))
dither=next(x for x in library['resources'] if int(x['id'])==0xcdc150e1a5822c8b)['parts']
items.append(('dither',*[(root/dither[k]['file']).read_bytes() for k in ('toc','gpu')]))
for name in ('atlas','zero','alb','nar','tg'):
    data=(textures/f'{name}.dds').read_bytes(); assert struct.unpack_from('<I',data,128)[0]==98
    items.append((name,data[:148],data[148:]))
items.append(('prerequisite',prerequisite.read_bytes(),b''))
pack=struct.pack('<I',len(items))+b''.join(struct.pack('<B',len(n))+n.encode()+struct.pack('<II',len(t),len(g)) for n,t,g in items)
output.write_bytes(pack+b''.join(t+g for _,t,g in items))
