"""Emit an evidence index for the particular historical journal used in the report."""
from audit import original
from pathlib import Path
from hashlib import sha256
import re,os
log=(Path(os.environ["APPDATA"])/"Arrowhead/Helldivers2/minimal_hud.log").read_bytes()
if sha256(log).hexdigest()!="fe0295d4af66bc3c942b12692c859478dde023dc64375ff33d49f79c035d6c58":
    raise ValueError("Historical journal changed. Keep the prior report and review new sessions separately.")
lines=log.decode("utf8","replace").splitlines()
types={}
for i in range(5742,7702):
    row=original[i].split()
    if row[-1:]==["ob"]:
        k,alias,label,cat=row
        assert k not in types
        types[k]=(i,alias,label)
declarations,states,active={},{},{}
for i,line in enumerate(lines,1):
    m=re.search(r'objective fields: type (\w+) (\w+) declares .*named: ([^;]+)',line)
    if m:
        key=m[1]
        if key in types:
            assert types[key][2]==m[2]
        declarations.setdefault(key,(i,"、".join(sorted(set(re.findall(r'=(objective_state|hidden|active|enabled|progress|destroyed)\b',m[3]))))))
    m=re.search(r'obj (\w+) type (\w+) (\w+) objective_state \(0b7b56cc\): \d+ > ([23])\s*$',line)
    if m:
        obj,key,label,state=m.groups()
        if key in types:
            assert label==types[key][2]
        cleared=i<len(lines) and f"objective obj {obj} type {key} {label} done" in lines[i] and "off the compass" in lines[i]
        states.setdefault(key,[]).append(f"{i}→{state}"+("✓" if cleared else ""))
    m=re.search(r'obj \w+ type (\w+) \w+ active \(b19ad128\): false > true',line)
    if m:
        active.setdefault(m[1],[]).append(str(i))
print("# 网络任务字段证据索引\n")
print("对照 0.9.3 原文 5742–7701 的 ob 条目与[历史日志](huddle-093-evidence3.md)。共",len(types),"条，旧局有字段声明",len(types.keys() & declarations.keys()),"类，有终态变化",len(types.keys() & states.keys()),"类。这里的类别按网络类型 ID 计数。")
print("\n第二列为类型与别名。字段列只列首次声明中的相关字段。终态列为旧日志行号及新值，✓ 表示紧接下一行明确撤下同一对象。active 只记录从假到真的行号，不能作为完成证据。空白表示这两局未观察到。0.9.3 客机中途加入仍需独立实测。\n")
print("|原文行|类型与别名|标签|旧局字段|旧局终态|旧局 active|\n|---|---|---|---|---|---|")
for k,(i,alias,label) in types.items():
    field=" ".join(map(str,declarations.get(k,())))
    print(f"|{i}|{k} {alias}|{label}|{field}|{'、'.join(states.get(k,[]))}|{'、'.join(active.get(k,[]))}|")
