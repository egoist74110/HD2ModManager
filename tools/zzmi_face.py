"""Extract static Z-up face supplements from an explicit local FrameAnalysis capture."""
import argparse
import json
import re
from pathlib import Path

import numpy as np


def header(path):
    with path.with_suffix(".txt").open(encoding="utf-8-sig") as stream:
        return stream.read(8192)


def number(text, key):
    m = re.search(r"(?mi)^\s*" + re.escape(key) + r":\s*(\d+)", text)
    if not m:
        raise ValueError(f"Missing metadata {key}")
    return int(m[1])


def files_at(folder):
    draws = {}
    for path in sorted(folder.iterdir()):
        m = re.match(r"^(\d+)-(ib|vb[012]|ps-t3)=([a-f0-9]+)-.*\.(buf|dds)$", path.name, re.I)
        if m and path.is_file() and not path.is_symlink():
            slots = draws.setdefault(int(m[1]), {})
            slot = m[2].lower()
            if slot in slots:
                raise ValueError(f"Ambiguous draw {path.name}")
            slots[slot] = (m[3].lower(), path)
    return draws


def decode(vb0, vb1, ib, intervals):
    position = header(vb0)
    layout = header(vb1)
    stride = number(layout, "stride")
    uv = re.search(r"SemanticName: TEXCOORD\s+SemanticIndex: 0\s+Format: R32G32_FLOAT\s+"
                   r"InputSlot: 1\s+AlignedByteOffset: (\d+)", layout)
    if (number(position, "stride") != 40 or "topology: pointlist" not in position
            or not uv or stride < int(uv[1])+8 or stride % 4 or int(uv[1]) % 4):
        raise ValueError(f"Unsupported layout {vb1.name}")
    if max(p.stat().st_size for p in (vb0, vb1, ib)) > 128 << 20:
        raise ValueError("Oversized capture buffer")
    pos = np.fromfile(vb0, "<f4").reshape(-1, 10)[:, :3]
    offset = int(uv[1]) // 4
    coords = np.fromfile(vb1, "<f4").reshape(-1, stride//4)[:, offset:offset+2].copy()
    if len(coords) != len(pos) or not np.isfinite(coords).all() or not np.isfinite(pos).all():
        raise ValueError("Incompatible vertex streams")
    coords[:, 1] = 1 - coords[:, 1]
    meta = header(ib)
    dtype = next((t for key, t in (("R16_UINT", "<u2"), ("R32_UINT", "<u4"))
                  if "format: DXGI_FORMAT_"+key in meta), None)
    if not dtype or "topology: trianglelist" not in meta:
        raise ValueError("Unsupported index layout")
    indices = np.fromfile(ib, dtype)
    selected = np.zeros(len(indices), dtype=bool)
    for start, count in intervals:
        if start % 3 or count % 3 or start+count > len(indices):
            raise ValueError("Invalid index interval")
        selected[start:start+count] = True
    ids, inverse = np.unique(indices[selected], return_inverse=True)
    if not len(ids) or ids[-1] >= len(pos):
        raise ValueError("Invalid face indices")
    return dict(pos=pos[ids], uv=coords[ids], tri=inverse.reshape(-1, 3))


def extract(folder, face_hash, output):
    draws = files_at(folder)
    # Post-processing can retain a stale index binding without an indexed draw.
    anchor = [s for s in draws.values() if {"ib", "vb1", "ps-t3"} <= s.keys()
              and s["ib"][0] == face_hash and "index count:" in header(s["ib"][1])]
    textures = {s["ps-t3"][0] for s in anchor}
    if len(textures) != 1:
        raise ValueError(f"Expected one matching diffuse texture, found {textures}")
    texture = textures.pop()
    groups = {}
    for index, slots in draws.items():
        if "ib" not in slots or "vb1" not in slots or slots.get("ps-t3", ("",))[0] != texture:
            continue
        if "index count:" not in header(slots["ib"][1]):
            continue
        key = slots["ib"][0], slots["vb1"][0]
        groups.setdefault(key, []).append(index)
    results = []
    for (ib_hash, uv_hash), records in groups.items():
        slots = draws[records[0]]
        vb1 = slots["vb1"][1]
        ib = slots["ib"][1]
        sources = [(i, d["vb0"][1]) for i, d in draws.items()
                   if i < records[0] and {"vb0", "vb1", "vb2"} <= d.keys()
                   and d["vb1"][0] == uv_hash and d["vb1"][1].read_bytes() == vb1.read_bytes()]
        if len(sources) != 1:
            raise ValueError(f"Ambiguous pre-skin source for {ib_hash}: {len(sources)}")
        intervals = set()
        for i in records:
            path = draws[i]["ib"][1]
            if path.read_bytes() != ib.read_bytes() or draws[i]["vb1"][1].read_bytes() != vb1.read_bytes():
                raise ValueError("Conflicting repeated draw")
            info = header(path)
            intervals.add((number(info, "first index"), number(info, "index count")))
        mesh = decode(sources[0][1], vb1, ib, intervals)
        results.append((mesh, dict(ib=ib_hash, source=sources[0][0], draws=records,
                                   ranges=sorted(intervals), vertices=len(mesh["pos"]), faces=len(mesh["tri"]))))
    if not any(item["ib"] == face_hash for _, item in results):
        raise ValueError("No matching face geometry")
    output.mkdir(parents=True, exist_ok=False)
    for mesh, item in results:
        np.savez(output / f"{item['ib']}-{item['source']}.npz", **mesh)
    report = dict(capture=folder.name, diffuse=texture, parts=[item for _, item in results])
    (output/"capture.json").write_text(json.dumps(report, indent=2), encoding="utf8")
    return report


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("ib_hash", type=str.lower)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    print(extract(args.folder, args.ib_hash, args.output))
