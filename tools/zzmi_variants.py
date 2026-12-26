"""Compile ZZMI cycle choices and their conditional effects into an offline report."""
import argparse
import base64
from collections import Counter
import csv
from itertools import combinations, product
import json
from math import prod
from os.path import commonprefix
import re
from pathlib import Path

from zzmi_import import condition, inside


def read_sections(path):
    if path.stat().st_size > 16 << 20:
        raise ValueError(f"INI too large: {path}")
    blocks = {}
    rows = []
    comment = ""
    for number, raw in enumerate(path.read_text(encoding="utf-8-sig").splitlines(), 1):
        text = raw.strip()
        if text.startswith(";"):
            comment = text.lstrip("; -\t").strip()
            continue
        if not re.fullmatch(r"key\s*=\s*;", text, re.I):
            text = text.partition(";")[0].strip()
        if not text:
            continue
        if text.startswith("[") and text.endswith("]"):
            key = text[1:-1].strip().lower()
            if key in blocks and key not in {"constants", "present"}:
                raise ValueError(f"L{number} 重复节 {key}")
            rows = blocks.setdefault(key, [])
        else:
            rows.append((number, text, comment))
        comment = ""
    return blocks


def fields(rows):
    return {key.strip().lower(): value.strip() for _, text, _ in rows
            for key, sep, value in [text.partition("=")] if sep}


def switches(blocks):
    declared, labels, controls, keys = {}, {}, {}, []
    group = ""
    for line, text, label in blocks.get("constants", []):
        m = re.fullmatch(r"global\s+(?:persist\s+)?\$(\w+)\s*=\s*(-?\d+)", text, re.I)
        if m:
            key = m[1].lower()
            declared[key] = int(m[2])
            group = label or group
            labels[key] = group or m[1]
    for section, rows in blocks.items():
        if not section.startswith("key") or not rows:
            continue
        data = fields(rows)
        bindings = {k: v for k, v in data.items() if k.startswith("$")}
        key = dict(section=section, line=rows[0][0], key=data.get("key", ""),
                   condition=data.get("condition", ""), type=data.get("type", ""), bindings=bindings)
        keys.append(key)
        if key["type"].lower() != "cycle":
            continue
        for line, text, _ in rows:
            m = re.fullmatch(r"\$(\w+)\s*=\s*(-?\d+(?:\s*,\s*-?\d+)+)", text)
            if not m:
                continue
            var = m[1].lower()
            if var in controls:
                raise ValueError(f"L{line} 多按键共同控制 {var}，需核对")
            values = list(dict.fromkeys(map(int, m[2].split(","))))
            controls[var] = dict(id=var, variable=m[1], label=labels.get(var, m[1]), line=line,
                                 key=key["key"], condition=key["condition"], values=values,
                                 default=declared.get(var, values[0]))
    for c in controls.values():
        family = [v for v in controls.values() if v["label"] == c["label"]]
        if len(family) > 1:
            prefix = commonprefix([v["variable"] for v in family])
            for n, v in enumerate(family, 1):
                suffix = v["variable"][len(prefix):] or str(n)
                suffix = re.sub(r"Zuo$", " 左", suffix)
                suffix = re.sub(r"You$", " 右", suffix).strip()
                v["label"] += " · " + suffix
    return controls, keys


def compile_guard(terms, controls):
    # An elif includes the negation of every previous sibling, including nested branches.
    ids = sorted(set(re.findall(r"\$(\w+)", " ".join(t for t, _ in terms).lower())))
    missing = set(ids) - controls.keys()
    if missing:
        raise ValueError(f"运行时变量 {sorted(missing)}")
    domains = [list(dict.fromkeys([*controls[k]["values"], controls[k]["default"]])) for k in ids]
    if prod(map(len, domains)) > 100000:
        raise ValueError("条件局部组合超过 100000")
    valid = []
    for values in product(*domains):
        state = dict(zip(ids, values))
        if all(condition(expr, state) == expected for expr, expected in terms):
            valid.append(values)
    if not valid:
        return {}, [], "不可达"
    allowed = [[x for x in domain if any(row[i] == x for row in valid)] for i, domain in enumerate(domains)]
    if prod(map(len, allowed)) == len(valid):
        return {k: a for k, a, d in zip(ids, allowed, domains) if a != d}, [], ""
    return dict(zip(ids, allowed)), [dict(zip(ids, row)) for row in valid], ""


def matches(rule, values):
    return (not rule.get("unknown") and all(values[k] in allowed for k, allowed in rule["when"].items())
            and (not rule.get("cases") or any(all(values[k] == v for k, v in case.items()) for case in rule["cases"])))


def analyze(path, root):
    blocks = read_sections(path)
    controls, keys = switches(blocks)
    warnings, rules = [], []
    resources = {name: fields(rows) for name, rows in blocks.items() if name.startswith("resource")}
    cache = {}
    def emit(kind, label, section, line, raw, terms, **meta):
        token = tuple(terms)
        if token not in cache:
            try:
                cache[token] = compile_guard(terms, controls)
            except ValueError as error:
                cache[token] = ({}, [], str(error))
        when, cases, unknown = cache[token]
        if unknown:
            warnings.append(f"L{line} {unknown}")
        source = " && ".join(("" if expected else "!") + f"({expr})" for expr, expected in terms)
        rules.append(dict(kind=kind, label=label, section=section, line=line, raw=raw, source=source,
                          when=when, cases=cases, unknown=unknown, **meta))

    def walk(section, parents=(), inherited=(), ib="", call=None, caller_label=""):
        if section in parents or len(parents) >= 16:
            raise ValueError(f"递归调用 {section}")
        rows = blocks[section]
        info = fields(rows)
        terms = list(inherited)
        stack = []
        blend = {k: v for k, v in info.items() if k.startswith(("blend", "depth_"))}
        for line, text, label in rows:
            word = text.split()[0].lower()
            if word in ("if", "elif", "else"):
                if word == "if":
                    stack.append((len(terms), []))
                if not stack or stack[-1][1] is None:
                    raise ValueError(f"L{line} {word} 缺少 if")
                start, siblings = stack[-1]
                terms[start:] = [(expr, False) for expr in siblings]
                if word != "else":
                    expr = text[len(word):].strip()
                    siblings.append(expr)
                    terms.append((expr, True))
                else:
                    stack[-1] = (start, None)
                continue
            if word == "endif":
                if not stack:
                    warnings.append(f"L{line} 多余 endif，按当前层级继续")
                else:
                    start, _ = stack.pop()
                    del terms[start:]
                continue
            lhs, sep, rhs = text.partition("=")
            lhs, rhs = lhs.strip().lower(), rhs.strip()
            if not sep:
                continue
            if lhs == "ib":
                ib = rhs.lower()
                if terms:
                    emit("索引", rhs, section, line, text, terms)
            elif lhs == "run":
                target = rhs.lower()
                if target in blocks and target.startswith(("customshader", "commandlist")):
                    walk(target, (*parents, section), terms, ib, line, label)
                elif "\\" not in target:
                    warnings.append(f"L{line} 未解析调用 {rhs}")
            elif lhs == "drawindexed":
                if not re.fullmatch(r"\d+\s*,\s*\d+\s*,\s*-?\d+", rhs):
                    warnings.append(f"L{line} 无法求值 {rhs}")
                    continue
                count, start, base = map(int, rhs.split(","))
                spec = resources.get(ib, {})
                filename = spec.get("filename", "").strip('"')
                size = {"R32_UINT": 4, "R16_UINT": 2}.get(spec.get("format", "").upper().removeprefix("DXGI_FORMAT_"))
                try:
                    file = inside(root, path.parent / filename.replace("\\", "/"))
                    if not size or count % 3 or (start+count)*size > file.stat().st_size:
                        warnings.append(f"L{line} 检查索引范围或格式 {ib}")
                except (ValueError, OSError):
                    warnings.append(f"L{line} 索引文件不可用 {ib}")
                part = re.sub(r"\s*\(\d+\)\s*$", "", caller_label or label).strip()
                emit("透明绘制" if blend else "绘制", part or f"{ib} @ {start}", section, line, text,
                     terms, call=call, ib=ib, draw=[count, start, base], file=filename,
                     blend=" · ".join(f"{k}={v}" for k, v in blend.items()))
            elif lhs.startswith(("resource\\", "ps-t")):
                ref = re.sub(r"^ref\s+", "", rhs, flags=re.I)
                filename = resources.get(ref.lower(), {}).get("filename", "").strip('"')
                slot = lhs.split("\\")[-1]
                if filename:
                    try:
                        inside(root, path.parent / filename.replace("\\", "/"))
                    except (ValueError, OSError):
                        warnings.append(f"L{line} 贴图不可用 {filename}")
                else:
                    warnings.append(f"L{line} 未找到本地贴图声明 {ref}")
                emit("贴图", f"{slot} · {ref}", section, line, text, terms, slot=slot, texture=filename)
            elif lhs == "handling" and terms:
                emit("渲染", f"{section} · {rhs}", section, line, text, terms)
        if stack:
            raise ValueError(f"{section} 未闭合的 if，不能可靠判定联动")

    for section, rows in blocks.items():
        if section.startswith("textureoverride"):
            walk(section)
    pairs = Counter()
    for idx, rule in enumerate(rules):
        rule["index"] = idx
        for a, b in combinations(rule["when"], 2):
            pairs[a, b] += 1
    for key, control in controls.items():
        affected = [i for i, rule in enumerate(rules) if key in rule["when"]]
        control["related"] = sorted({other for i in affected for other in rules[i]["when"]} - {key})
        control["effects"] = {str(v): [i for i in affected if v in rules[i]["when"][key]] for v in control["values"]}
        control["names"] = {}
        for value, indices in control["effects"].items():
            if not indices:
                control["names"][value] = "无附加项"
                continue
            labels = {rules[i]["label"] for i in indices if "draw" in rules[i] and len(rules[i]["when"]) == 1}
            if len(labels) == 1:
                control["names"][value] = re.sub(r"^\d+(?!\d)\s*", "", next(iter(labels)))
        if not affected:
            warnings.append(f"L{control['line']} {key} 无直接模型规则")
    headers = {name: {k: v for k, v in fields(rows).items()
                      if k in {"hash", "match_index_count", "match_first_index", "ib"}}
               for name, rows in blocks.items() if name.startswith("textureoverride")}
    raw_draws = {n for rows in blocks.values() for n, s, _ in rows if re.match(r"drawindexed\s*=", s, re.I)}
    unmapped = sorted(raw_draws - {r["line"] for r in rules if "draw" in r})
    if unmapped:
        warnings.append(f"未关联的绘制行 {unmapped}")
    return dict(path=path.relative_to(root).as_posix(), controls=list(controls.values()), keys=keys, rules=rules,
                headers=headers, drawLines=len(raw_draws), unmapped=unmapped,
                pairs=[dict(a=a, b=b, count=n) for (a, b), n in pairs.items()], warnings=warnings)


def write_catalog(path, documents):
    with path.open("w", encoding="utf-8-sig", newline="") as stream:
        out = csv.writer(stream)
        out.writerow(["配置", "名称", "变量", "档位", "默认", "快捷键", "档位说明", "可能触发的规则行", "关联变量"])
        for doc in documents:
            for c in doc["controls"]:
                for v in c["values"]:
                    rules = [doc["rules"][i] for i in c["effects"][str(v)]]
                    row = [doc["path"], c["label"], "$"+c["variable"], v, "是" if v == c["default"] else "",
                           c["key"], c["names"].get(str(v), ""), " ".join("L"+str(r["line"]) for r in rules),
                           " ".join(c["related"])]
                    out.writerow(["'"+x if isinstance(x, str) and x.lstrip().startswith(("=", "+", "-", "@"))
                                  else x for x in row])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--photo", type=Path)
    parser.add_argument("--name")
    parser.add_argument("--ini", action="append")
    args = parser.parse_args()
    root = args.root.resolve(strict=True)
    paths = [root/p for p in args.ini] if args.ini else sorted(root.rglob("*.ini"))
    files, auxiliary = [], []
    for path in paths:
        path = inside(root, path)
        blocks = read_sections(path)
        if not any(k.startswith("textureoverride") for k in blocks):
            _, keys = switches(blocks)
            auxiliary.append(dict(path=path.relative_to(root).as_posix(), keys=keys))
            continue
        doc = analyze(path, root)
        if doc["controls"] and doc["rules"]:
            files.append(doc)
            print(doc["path"], len(doc["controls"]), len(doc["pairs"]), Counter(r["kind"] for r in doc["rules"]), doc["warnings"][:8])
        else:
            auxiliary.append(dict(path=doc["path"], keys=doc["keys"], warnings=doc["warnings"]))
    if not files:
        parser.error("未找到可分析的模型切换配置")
    files.sort(key=lambda d: -len(d["controls"]))
    data = dict(name=args.name or root.name, version=root.name, files=files, auxiliary=auxiliary)
    args.output.mkdir(parents=True, exist_ok=True)
    write_catalog(args.output/"catalog.csv", files)
    (args.output/"variants.json").write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf8")
    template = Path(__file__).resolve().parents[1]/"docs/agent/zzmi-variants-design.html"
    html = template.read_text(encoding="utf8")
    if args.photo:
        data["photo"] = "data:image/png;base64," + base64.b64encode(args.photo.read_bytes()).decode()
    content = json.dumps(data, ensure_ascii=False).replace("<", r"\u003c")
    start = html.index(">", html.index('<script type="application/json"'))+1
    end = html.index("</script>", start)
    (args.output/"index.html").write_text(html[:start]+content+html[end:], encoding="utf8")


if __name__ == "__main__":
    main()
