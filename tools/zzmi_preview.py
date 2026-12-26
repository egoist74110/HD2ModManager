"""Offline preview assets for the wardrobe. Never execute code from mod directories."""
import argparse
import base64
import json
from pathlib import Path
import re

import numpy as np
from PIL import Image

from zzmi_import import sections, read_batch, inside, supplement
from zzmi_variants import fields, analyze


def textures(root, ini, doc, assets):
    paths = sorted({r["texture"] for r in doc["rules"] if r.get("slot") == "diffuse"})
    names = {}
    for index, path in enumerate(paths):
        source = inside(root, ini.parent/path.replace("\\", "/"))
        dest = assets/f"base{index}.jpg"
        names[path] = dest.name
        if dest.exists() and dest.stat().st_mtime_ns >= source.stat().st_mtime_ns:
            continue
        with Image.open(source, formats=["DDS"]) as image:
            if max(image.size) > 8192:
                raise ValueError(source)
            rgb = image.convert("RGB")
            rgb.thumbnail((2048, 2048), Image.Resampling.LANCZOS)
            rgb.save(dest, quality=93, subsampling=0)
        print(index+1, len(paths), dest.name, flush=True)
    return names


def encode(mesh):
    data = np.column_stack((mesh["pos"], mesh["normals"], mesh["uv"])).astype("<f4")
    return [base64.b64encode(a.tobytes()).decode("ascii") for a in (data, mesh["tri"].astype("<u4"))]


def geometry(root, ini, doc, additions, assets):
    resources = {n: fields([(0, line, "") for line in lines])
                 for n, lines in sections(ini).items() if n.startswith("resource")}
    prefixes = [k[:-8] for k in resources if k.endswith("position")]
    sources = {}
    for section, header in doc["headers"].items():
        if header.get("ib"):
            sources[header["ib"].lower()] = section
    face_sources = [k for k in sources.values() if "face" in k and
                    any(r["section"] == k and r.get("slot") == "diffuse" for r in doc["rules"])]
    files = []
    def store(name, mesh, section, spans):
        filename = f"mesh{len(files)}.js"
        files.append(filename)
        obj = dict(name=name, section=section, spans=spans, buffers=encode(mesh))
        (assets/filename).write_text("wardrobeMesh("+json.dumps(obj, ensure_ascii=True)+");", encoding="ascii")
    for ib in sorted({r["ib"] for r in doc["rules"] if "draw" in r}):
        section = sources[ib]
        diffuse = next(r for r in doc["rules"] if r["section"] == section and r.get("slot") == "diffuse")
        prefix = max((k for k in prefixes if ib.startswith(k)), key=len)
        spans, ranges, offsets = [], [], {}
        total = 0
        for r in doc["rules"]:
            if r.get("ib") != ib or "draw" not in r:
                continue
            n, start, base = r["draw"]
            key = (start, n, base)
            if key not in offsets:
                offsets[key] = total
                ranges.append(key)
                total += n
            factor = re.search(r"blend_factor\[0\]\s*=\s*([\d.]+)", r["blend"])
            spans.append([r["index"], offsets[key], n, float(factor[1]) if factor else 1.0])
        ref = re.sub(r"^ref\s+", "", diffuse["raw"].partition("=")[2].strip().lower())
        mesh, _ = read_batch(root, ini.parent, resources, (prefix, ib, ref), ranges)
        store(ib, mesh, section, spans)
    for path in additions:
        mesh = supplement(path)
        store(path.stem, mesh, face_sources[0], [[-1, 0, mesh["tri"].size, 1]])
    return files


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("root", type=Path)
    parser.add_argument("out", type=Path)
    parser.add_argument("--ini", required=True)
    parser.add_argument("--supplement", action="append", default=[], type=Path)
    parser.add_argument("--name")
    parser.add_argument("--assets-only", action="store_true")
    args = parser.parse_args()
    root = args.root.resolve(strict=True)
    ini = inside(root, root/args.ini)
    doc = analyze(ini, root)
    assets = args.out/"assets"
    assets.mkdir(parents=True, exist_ok=True)
    files = geometry(root, ini, doc, args.supplement, assets)
    images = textures(root, ini, doc, assets)
    for key, filename in images.items():
        path = assets/filename
        script = path.with_suffix(".js")
        script.write_text('wardrobeTexture("' + script.name + '","data:image/jpeg;base64,' +
                          base64.b64encode(path.read_bytes()).decode("ascii") + '");', encoding="ascii")
        images[key] = script.name
    if args.assets_only:
        return
    data = dict(model=doc, images=images, meshes=files, name=args.name or root.name)
    template = Path(__file__).with_name("zzmi_preview.html").read_text(encoding="utf8")
    html = template.replace("/*MODEL*/", json.dumps(data, ensure_ascii=False).replace("<", r"\u003c"))
    (args.out/"preview.html").write_text(html, encoding="utf8")
    index = args.out/"index.html"
    if index.exists():
        rules = index.read_text(encoding="utf8")
        marker = '<strong>换装工作台</strong>'
        if marker in rules and 'href="preview.html"' not in rules:
            link = '<a href="preview.html" style="color:#76edce">打开 3D 试衣间 ↗</a>'
            index.write_text(rules.replace(marker, marker + link, 1), encoding="utf8")


if __name__ == "__main__":
    main()
