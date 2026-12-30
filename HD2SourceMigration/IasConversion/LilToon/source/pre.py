# 用工坊的生成器在游戏原版渲染配置上新增绘制通道。参数：原版配置文件、输出目录
import sys
from pathlib import Path
R=Path('src/liltoon_hd2_next/native_backend').resolve()
sys.dont_write_bytecode=True; sys.path[:0]=[str(R),str(R/'runtime')]
import types
for n in ("bpy","bmesh","mathutils"): sys.modules[n]=types.ModuleType(n)
import shared_prerequisite as s
from native_archive import write
from native_static_pipeline import prepare_render_config
stock=Path(sys.argv[1]).read_bytes(); out=Path(sys.argv[2]); out.mkdir(parents=True,exist_ok=True)
toc,proof=prepare_render_config(stock,[dict(routes=[],required_nodes=s.requirements(),viewport_inputs=[m.RESOURCE for m in s.viewport_config.MODULES])],
    source_queues=set(s.queue_config.QUEUES),dof_methods=s.MASK_METHODS)
r=s.inspect_config(toc,s.hud_contract(s.decode(stock))); assert r['compatible'] and r['hud_matches_stock'] and not r['missing']
s.assert_preserves(stock,toc)
patch=out/(s.BASE+'.patch_0'); write(patch,[dict(id=s.CONFIG_ID,type=s.CONFIG_TYPE,toc=toc,gpu=b'',stream=b'')])
print('version',r['version'],patch.stat().st_size,s.sha(patch.read_bytes()))
