"""Extract traceable direct references from the checked archive, without copying source."""
from pathlib import Path
import re
from audit import original, ranges

docs=Path("docs/agent/external")
pattern=re.compile(r'^\|(\d+)–(\d+)\|\d+\|\d+\|(X\.[\w.]+)\|')
nodes={}
for row in (docs/"huddle-093-functions.md").read_text("utf8").splitlines():
    match=pattern.search(row)
    if not match:
        continue
    a,b,name=match.groups()
    a,b=int(a),int(b)
    if any(lo<=a<=hi for lo,hi in ranges) or 33182<=a<=33247 or 33364<=a<=33494:
        assert name in original[a],name
        nodes[name]=(a,b)
references={name:[] for name in nodes}
for n in range(16,51611):
    code=re.sub(r"""'(?:\\.|[^'\\])*'|"(?:\\.|[^"\\])*"|--.*""","",original[n])
    for name in set(re.findall(r"\bX\.\w+(?:\.\w+)*",code)):
        if name in nodes and n!=nodes[name][0]:
            references[name].append(n)
out=["# 导航函数与引用位置","","从固定版本正文和[编译索引](huddle-093-functions.md)提取。行号包括直接调用、作为回调传入和其他字面引用。动态索引、局部别名及间接回调需要结合[侦察审阅](huddle-093-scout.md)阅读。空行仅表示未发现直接引用。条件追踪列只指函数体位于统计区间。","","|定义|函数|直接引用行号|条件追踪|","|---|---|---|---|"]
for name,(a,b) in sorted(nodes.items(),key=lambda item:item[1]):
    hits="、".join(map(str,references[name])) or "—"
    measured="是" if any(lo<=a<=b<=hi for lo,hi in ranges) else "否"
    out.append(f"|{a}–{b}|{name}|{hits}|{measured}|")
print("\n".join(out))
