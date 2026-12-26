"""Collect static face supplements from FrameAnalysis directories, keyed by IB and capture."""
import argparse
import json
import re
import shutil
import tempfile
from pathlib import Path

import numpy as np

from zzmi_face import files_at, extract, header, number
from zzmi_import import supplement
from zzmi_glb import Glb


def face_candidates(draws):
    # Only propose pre-skinned, centred head-sized geometry. Never select by draw number.
    sources = {}
    for i, slots in draws.items():
        if {"vb0", "vb1", "vb2"} <= slots.keys():
            sources.setdefault(slots["vb1"][0], []).append((i, slots))
    seen = set()
    for i, slots in draws.items():
        if not {"ib", "ps-t3", "vb1"} <= slots.keys():
            continue
        key = slots["ib"][0]
        if key in seen:
            continue
        seen.add(key)
        for j, source in sources.get(slots["vb1"][0], []):
            path = source["vb0"][1]
            size = path.stat().st_size
            if j >= i or not 40000 <= size <= 4000000 or size % 40 or number(header(path), "stride") != 40:
                continue
            xyz = np.fromfile(path, "<f4").reshape(-1, 10)[:, :3]
            lo, hi = xyz.min(0), xyz.max(0)
            w, d, h = hi-lo
            if (lo[2] > .8 and abs(lo[0]+hi[0]) < .05 and .1 < w < .23 and
                    .05 < d < .18 and .13 < h < .27 and h > w):
                yield key
                break


def import_capture(folder, output):
    draws = files_at(folder)
    keys = list(face_candidates(draws))
    if len(keys) != 1:
        raise ValueError(f"Expected one face candidate, got {keys}")
    key = keys[0]
    target = output/key/folder.name
    if target.exists():
        if (target/"face.glb").is_file() and (target/"capture.json").is_file():
            return key
        raise ValueError(f"Incomplete destination {target}")
    target.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=target.parent) as temp:
        stage = Path(temp)/"entry"
        report = extract(folder, key, stage)
        texture = stage/"base.dds"
        source = next(s["ps-t3"][1] for s in draws.values()
                      if {"ps-t3", "ib"} <= s.keys() and s["ps-t3"][0] == report["diffuse"] and s["ib"][0] == key)
        shutil.copyfile(source, texture)
        glb = Glb()
        glb.budget([texture])
        for npz in sorted(stage.glob("*.npz")):
            glb.add(npz.stem, supplement(npz), texture)
        glb.save(stage/"face.glb")
        stage.rename(target)
    return key


def labels(mods):
    result = {}
    for path in mods.rglob("*.ini"):
        if path.is_symlink() or path.stat().st_size > 16 << 20:
            continue
        relative = path.relative_to(mods)
        if any(s.lower().startswith("disabled") for s in relative.parts):
            continue
        for key in re.findall(r"(?im)^\s*hash\s*=\s*([a-f0-9]{8})\b",
                              path.read_text("utf8", errors="ignore")):
            result.setdefault(key.lower(), set()).add(relative.as_posix())
    return result


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("root", type=Path)
    cli.add_argument("output", type=Path)
    cli.add_argument("--date", required=True)
    args = cli.parse_args()
    if not re.fullmatch(r"\d{4}-\d\d-\d\d", args.date):
        cli.error("Use YYYY-MM-DD")
    mods = labels(args.root/"Mods")
    args.output.mkdir(parents=True, exist_ok=True)
    failed = []
    for folder in sorted(args.root.glob(f"FrameAnalysis-{args.date}-*")):
        if not folder.is_dir() or folder.is_symlink():
            continue
        try:
            key = import_capture(folder, args.output)
            print(folder.name[-6:], key, sorted(mods.get(key, []))[:1], flush=True)
        except (ValueError, OSError, KeyError, NotImplementedError) as e:
            failed.append(folder.name)
            print(folder.name, str(e), flush=True)
    index = []
    for entry in sorted(args.output.glob("????????/FrameAnalysis-*/capture.json")):
        key = entry.parent.parent.name
        index.append(dict(ib=key, path=entry.parent.relative_to(args.output).as_posix(),
                          references=sorted(mods.get(key, []))))
    (args.output/"index.json").write_text(json.dumps(index, ensure_ascii=False, indent=2), encoding="utf8")
    if failed:
        raise SystemExit(failed)
