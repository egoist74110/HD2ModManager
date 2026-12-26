"""Independent differential check of the report against static INI branch execution."""
import argparse
import itertools
import json
import re
from pathlib import Path

import numpy as np


def verify(path, doc):
    source = path.read_text(encoding="utf-8-sig").splitlines()
    blocks = {}
    lines = []
    for n, raw in enumerate(source, 1):
        text = raw.split(";", 1)[0].strip().lower()
        if text.startswith("["):
            lines = blocks.setdefault(text.strip("[]"), [])
        elif text:
            lines.append((n, text))
    controls = doc["controls"]
    names = [c["id"] for c in controls]
    default = tuple(c["default"] for c in controls)
    samples = {default}
    groups = {(name,) for name in names}
    for r in doc["rules"]:
        groups.add(tuple(r["when"]))
        groups.add(tuple(sorted(set(re.findall(r"\$(\w+)", r["source"].lower())))))
    for group in groups:
        slots = [names.index(k) for k in group]
        for options in itertools.product(*(controls[i]["values"] for i in slots)):
            state = list(default)
            for index, value in zip(slots, options):
                state[index] = value
            samples.add(tuple(state))
    values = dict(zip(names, np.array(sorted(samples)).T))
    yes = np.ones(len(samples), dtype=bool)
    actual = {}

    def execute(section, active, call=None):
        stack = []
        for n, text in blocks[section]:
            op = text.split()[0]
            if op in ("if", "elif", "else"):
                if op == "if":
                    stack.append((active, active))
                if op == "else":
                    active = stack[-1][1]
                else:
                    check = ~yes
                    for term in text[len(op):].split("||"):
                        flag = yes
                        for test in term.split("&&"):
                            var, operator, x = test.strip().split()
                            vec = values[var[1:]]
                            flag = flag & {"==": np.equal, "!=": np.not_equal, ">":np.greater,
                                           "<":np.less, ">=":np.greater_equal, "<=":np.less_equal}[operator](vec, int(x))
                        check = check | flag
                    parent, remaining = stack[-1]
                    active = remaining & check
                    stack[-1] = (parent, remaining & ~check)
            elif op == "endif":
                if stack:
                    active, _ = stack.pop()
            else:
                key, _, value = text.partition("=")
                key, value = key.strip(), value.strip()
                if key == "run" and value in blocks and value.startswith("customshader"):
                    execute(value, active, n)
                elif (key == "drawindexed" or key.startswith(("resource\\", "ps-t"))
                      or (key == "handling" and (call or stack))):
                    actual[n, call] = active
    for k, rows in blocks.items():
        if k.startswith("textureoverride") and not any("draw_type" in row for _, row in rows):
            execute(k, yes)
    for r in doc["rules"]:
        line = r["line"]
        keys = [k for k in actual if k[0] == line and ("call" not in r or k[1] == r["call"])]
        assert len(keys) == 1, (line, keys)
        enabled = yes
        for var, allowed in r["when"].items():
            enabled = enabled & np.isin(values[var], allowed)
        if r["cases"]:
            enabled = ~yes
            for case in r["cases"]:
                enabled = enabled | np.logical_and.reduce([values[k] == v for k,v in case.items()])
        raw = actual.pop(keys[0])
        assert np.array_equal(raw, enabled), (line, np.count_nonzero(raw != enabled))
    assert not actual, list(actual)
    return {"path": doc["path"], "states":len(samples), "rules":len(doc["rules"]),
            "checks":len(samples)*len(doc["rules"]), "unmatched":0}


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("folder", type=Path)
    parser.add_argument("report", type=Path)
    args = parser.parse_args()
    data = json.loads(args.report.read_text("utf8"))
    for doc in data["files"]:
        print(verify(args.folder/doc["path"], doc))
