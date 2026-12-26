"""Import a local ZZMI character folder. Requires numpy and Pillow with DDS support."""
import argparse
import json
import operator
import re
import subprocess
import sys
import zipfile
from pathlib import Path

import numpy as np
from zzmi_glb import Glb


def inside(root, path):
    path = path.resolve(strict=True)
    if not path.is_relative_to(root) or not path.is_file():
        raise ValueError(f"文件超出所选目录或不是普通文件 {path}")
    return path


def sections(path):
    if path.stat().st_size > 16 << 20:
        raise ValueError(f"INI 超过 16 MiB {path}")
    result = {}
    current = []
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        line = line.partition(";")[0].strip()
        if line.startswith("[") and line.endswith("]"):
            key = line[1:-1].strip().lower()
            if key == "constants" and key in result:
                current = result[key]
                continue
            if key in result:
                raise ValueError(f"{path.name} 重复节 {key}")
            result[key] = current = []
        elif line:
            current.append(line)
    return result


def settings(doc):
    return {m[1].lower(): int(m[2]) for lines in doc.values() for line in lines
            if (m := re.fullmatch(r"global\s+(?:persist\s+)?\$(\w+)\s*=\s*(-?\d+)", line, re.I))}


def candidates(root):
    for path in sorted(root.rglob("*.ini")):
        try:
            doc = sections(inside(root, path))
        except (ValueError, OSError) as error:
            print(f"跳过 {path.name} {error}", file=sys.stderr)
            continue
        if any(k.startswith("resource") and k.endswith("position") for k in doc) and any(
                line.lower().startswith("drawindexed") for lines in doc.values() for line in lines):
            yield path, doc


OPS = {"==": operator.eq, "!=": operator.ne, ">": operator.gt,
       "<": operator.lt, ">=": operator.ge, "<=": operator.le}


def condition(expr, values):
    def compare(term):
        m = re.fullmatch(r"\s*\$(\w+)\s*(==|!=|>=|<=|>|<)\s*(-?\d+)\s*", term)
        if not m or m[1].lower() not in values:
            raise ValueError(f"不支持的条件或未声明的变量 {term}")
        return OPS[m[2]](values[m[1].lower()], int(m[3]))
    return any([all([compare(t) for t in group.split("&&")]) for group in expr.split("||")])


def draws(lines, values, extra_endif=None, *, shaders=None, inherited=(None, None), chain=()):
    stack = []
    active = True
    ib, diffuse = inherited
    for line in lines:
        line = line.lower()
        word = line.split()[0]
        if word == "if":
            stack.append([active, False, False])
        if word in ("if", "elif", "else"):
            if not stack or stack[-1][2]:
                raise ValueError(f"条件块不配对 {line}")
            parent, taken, _ = stack[-1]
            active = parent and not taken and (word == "else" or condition(line[len(word):], values))
            stack[-1] = [parent, taken or active, word == "else"]
        elif word == "endif":
            if not stack:
                if extra_endif is not None:
                    extra_endif.append("忽略多余的 endif")
                    continue
                raise ValueError("多余的 endif")
            active = stack.pop()[0]
        elif active:
            key, _, value = line.partition("=")
            key, value = key.strip(), value.strip()
            if key == "ib":
                ib = value
            elif key == r"resource\zzmi\diffuse" or key == "ps-t0":
                diffuse = value.removeprefix("ref ").strip()
            elif key == "run" and shaders and value in shaders:
                if value in chain or len(chain) >= 16:
                    raise ValueError(f"递归调用 {value}")
                yield from draws(shaders[value], values, extra_endif, shaders=shaders,
                                 inherited=(ib, diffuse), chain=(*chain, value))
            elif key == "drawindexed":
                if not re.fullmatch(r"\d+\s*,\s*\d+\s*,\s*-?\d+", value):
                    raise ValueError(f"无法静态求值 {line}")
                count, start, base = map(int, value.split(","))
                if count % 3 or not ib:
                    raise ValueError(f"无 IB 或非三角形绘制 {line}")
                if count:
                    yield ib, diffuse, start, count, base
    if stack:
        raise ValueError("缺少 endif")


def groups(doc, values, warnings, allow_extra_endif=False):
    shaders = {k: v for k, v in doc.items() if k.startswith("customshader")}
    resources = {}
    for key, lines in doc.items():
        if key.startswith("resource"):
            resources[key] = {a.strip().lower(): b.strip().strip('"') for line in lines
                              for a, sep, b in [line.partition("=")] if sep}
    streams = [k[:-len("position")] for k in resources if k.endswith("position")]
    batches = {}
    for key, lines in doc.items():
        if not key.startswith("textureoverride") or not any(re.match(r"ib\s*=", s, re.I) for s in lines):
            continue
        if not any(s.lower().startswith("drawindexed") or
                   (s.partition("=")[0].strip().lower() == "run" and
                    s.partition("=")[2].strip().lower() in shaders) for s in lines):
            warnings.append(f"{key} 没有显式绘制范围，可能依赖游戏原模型")
            continue
        for ib, tex, start, count, base in draws(lines, values, warnings if allow_extra_endif else None,
                                                 shaders=shaders):
            matches = [p for p in streams if ib.startswith(p) and ib.endswith("ib")]
            if not matches:
                if ib in resources:
                    raise ValueError(f"{key} 无法关联顶点流 {ib}")
                warnings.append(f"{key} 缺少包内几何 {ib}")
                continue
            prefix = max(matches, key=len)
            if not tex:
                raise ValueError(f"{key} 缺少基础色引用")
            batches.setdefault((prefix, ib, tex), []).append((start, count, base))
    return resources, batches


def read_batch(root, folder, resources, batch, ranges):
    prefix, ib, tex = batch

    def file(key, stride=None):
        spec = resources.get(key, {})
        if not spec.get("filename"):
            raise ValueError(f"没有文件声明 {key}")
        if stride and spec.get("stride") != str(stride):
            raise ValueError(f"{key} 需要 stride {stride}")
        path = inside(root, folder / spec["filename"].replace("\\", "/"))
        size = path.stat().st_size
        if size == 0 or size > 256 << 20 or stride and size % stride:
            raise ValueError(f"数据长度无效 {path}")
        return path

    if resources.get(ib, {}).get("format", "").upper().removeprefix("DXGI_FORMAT_") != "R32_UINT":
        raise ValueError(f"不支持的索引格式 {ib}")
    ip = file(ib)
    if ip.stat().st_size % 4 or sum(n for _, n, _ in ranges) > 12_000_000:
        raise ValueError(f"索引数据长度异常 {ib}")
    raw = np.memmap(ip, "<u4", "r")
    chunks = []
    for start, count, base in ranges:
        if start+count > len(raw) or not -(1 << 31) <= base < (1 << 31):
            raise ValueError(f"绘制越界 {ib} {start} + {count}")
        chunks.append(raw[start:start+count].astype(np.int64) + base)
    ids, inverse = np.unique(np.concatenate(chunks), return_inverse=True)
    pos = np.memmap(file(prefix+"position", 40), "<f4", "r").reshape(-1, 10)
    stride = int(resources.get(prefix+"texcoord", {}).get("stride", "0"))
    if stride not in (20, 24):
        raise ValueError(f"不支持的 TexCoord stride {stride}")
    uv = np.memmap(file(prefix+"texcoord", stride), "<f2", "r").reshape(-1, stride//2)
    blend = file(prefix+"blend", 32)
    if len(uv) != len(pos) or blend.stat().st_size != len(pos)*32 or ids[0] < 0 or ids[-1] >= len(pos):
        raise ValueError(f"流长度不一致或顶点索引越界 {prefix}")
    if len(ids) > 2_000_000:
        raise ValueError("顶点过多")
    vertices = pos[ids, :6]
    coords = uv[ids, 2:4].astype("<f4")
    if not np.isfinite(vertices).all() or not np.isfinite(coords).all():
        raise ValueError(f"非有限坐标 {prefix}")
    return dict(pos=vertices[:, :3], normals=vertices[:, 3:6], uv=coords,
                tri=inverse.reshape(-1, 3).astype("<u4")), file(tex)


def supplement(path):
    # Explicit user-supplied static mesh, Z up, V=0 at the bottom (Blender UVs).
    with zipfile.ZipFile(path) as archive:
        if sum(entry.file_size for entry in archive.infolist()) > 256 << 20:
            raise ValueError("补充网格过大")
    with np.load(path, allow_pickle=False) as source:
        if not {"pos", "uv", "tri"}.issubset(source.files):
            raise ValueError("补充网格需要 pos / uv / tri")
        pos = source["pos"].astype("<f4")
        uv = source["uv"].astype("<f4")
        tri = source["tri"]
    if (pos.ndim != 2 or pos.shape[1] != 3 or uv.shape != (len(pos), 2)
            or tri.ndim != 2 or tri.shape[1] != 3 or not len(tri) or tri.dtype.kind not in "iu"
            or tri.min() < 0 or tri.max() >= len(pos) or not np.isfinite(pos).all()
            or not np.isfinite(uv).all() or len(pos) > 2_000_000 or len(tri) > 4_000_000):
        raise ValueError("补充网格属性或索引无效")
    uv[:, 1] = 1 - uv[:, 1]
    normals = np.zeros_like(pos)
    a, b, c = pos[tri[:, 0]], pos[tri[:, 1]], pos[tri[:, 2]]
    face = np.cross(b - a, c - a)
    for column in tri.T:
        np.add.at(normals, column, face)
    return dict(pos=pos, uv=uv, normals=normals, tri=tri)


def library_face(library, selected):
    library = library.resolve(strict=True)
    hashes = {m[1].lower() for _, doc in selected for section, lines in doc.items()
              if section.startswith("textureoverride") and "face" in section
              for line in lines if (m := re.fullmatch(r"hash\s*=\s*([0-9a-f]{8})", line, re.I))}
    matches = [p for key in hashes for p in (library/key).glob("FrameAnalysis-*/capture.json")]
    if len(matches) != 1:
        raise ValueError(f"脸库匹配到 {len(matches)} 份记录，需要唯一匹配，或手动使用 --supplement")
    manifest = inside(library, matches[0])
    directory = manifest.parent
    report = json.loads(manifest.read_text(encoding="utf8"))
    if report["capture"] != directory.name or directory.parent.name not in hashes or not any(
            part["ib"] == directory.parent.name for part in report["parts"]):
        raise ValueError("脸库目录与记录不一致")
    texture = inside(library, directory/"base.dds")
    meshes = []
    for part in report["parts"]:
        name = f"{part['ib']}-{part['source']}.npz"
        if not re.fullmatch(r"[a-f0-9]{8}-\d+\.npz", name):
            raise ValueError("脸库部件标识无效")
        meshes.append((inside(library, directory/name), texture))
    return meshes


def run(args):
    root = args.folder.resolve(strict=True)
    if not root.is_dir():
        raise ValueError("请选择 Mod 文件夹")
    if args.ini:
        paths = [inside(root, root / p) for p in args.ini]
        if len(set(paths)) != len(paths) or any(p.suffix.lower() != ".ini" for p in paths):
            raise ValueError("请选择不同的 INI")
        selected = [(p, sections(p)) for p in paths]
    else:
        selected = list(candidates(root))
    if not selected:
        raise ValueError("目录内没有可识别的 ZZMI 模型声明")
    if args.list or (not args.ini and len(selected) != 1):
        print(json.dumps([dict(ini=str(p.relative_to(root)), defaults=settings(doc))
                          for p, doc in selected], ensure_ascii=False, indent=2))
        if args.list:
            return
        raise ValueError("多个候选，请用 --ini 指定相对路径，可重复")
    if not args.output or args.output.suffix.lower() != ".glb":
        raise ValueError("请指定 --output 文件.glb")
    output = args.output.resolve()
    report = output.with_suffix(".json")
    if output.is_relative_to(root) or output.exists() or report.exists():
        raise ValueError("输出需位于 Mod 目录外且不能覆盖已有文件")
    options = {}
    for item in args.set:
        key, sep, value = item.partition("=")
        if not sep or not re.fullmatch(r"-?\d+", value):
            raise ValueError(f"需要 开关名=整数 {item}")
        options[key.lower()] = int(value)
    unknown = options.keys() - set().union(*(settings(d) for _, d in selected))
    if unknown:
        raise ValueError(f"未声明的开关 {sorted(unknown)}")
    result = dict(inputs=[], meshes=[], warnings=["只还原包内绘制，游戏原生脸部可能缺失。基础色使用 RGB，静态模型由公共绑骨器处理。"])
    glb = Glb(args.texture_limit)
    result["resizes"] = glb.resizes
    pending = []
    vertices = triangles = 0
    for path, doc in selected:
        values = settings(doc)
        values.update({k: options[k] for k in options if k in values})
        warnings = []
        resources, batches = groups(doc, values, warnings, args.allow_extra_endif)
        if not batches:
            raise ValueError(f"{path.name} 当前配置没有可还原的绘制")
        result["inputs"].append(dict(path=str(path.relative_to(root)), values=values, warnings=warnings))
        for batch, ranges in batches.items():
            mesh, tex = read_batch(root, path.parent, resources, batch, ranges)
            name = batch[1]
            vertices += len(mesh["pos"])
            triangles += len(mesh["tri"])
            if vertices > 2_000_000 or triangles > 4_000_000:
                raise ValueError("总网格超过公共导入器限制")
            pending.append((name, mesh, tex))
            result["meshes"].append(dict(name=name, vertices=len(mesh["pos"]), triangles=len(mesh["tri"]),
                                         diffuse=str(tex.relative_to(root)), draws=ranges))
    supplements = args.supplement
    if args.face_library:
        if supplements:
            raise ValueError("不能同时使用脸库和手工补充网格，以免叠脸")
        supplements = library_face(args.face_library, selected)
        result["face_capture"] = supplements[0][0].parent.name
    for source, texture in supplements:
        mesh = supplement(source)
        vertices += len(mesh["pos"])
        triangles += len(mesh["tri"])
        if vertices > 2_000_000 or triangles > 4_000_000:
            raise ValueError("总网格超过公共导入器限制")
        pending.append((source.stem, mesh, texture.resolve(strict=True)))
        result["meshes"].append(dict(name=source.stem, vertices=len(mesh["pos"]), triangles=len(mesh["tri"]),
                                     supplement=source.name, diffuse=texture.name))
    glb.budget(tex for _, _, tex in pending)
    for item in pending:
        glb.add(*item)
    output.parent.mkdir(parents=True, exist_ok=True)
    glb.save(output)
    with report.open("x", encoding="utf-8") as stream:
        json.dump(result, stream, ensure_ascii=False, indent=2)
    print(f"{output} | {vertices} vertices | {triangles} triangles | {len(glb.textures)} textures",
          file=sys.stderr, flush=True)
    for item in result["inputs"]:
        for warning in dict.fromkeys(item["warnings"]):
            print(item["path"], warning, file=sys.stderr)
    if args.pack is not None:
        subprocess.run([str(args.hd2mod.resolve(strict=True)), "ias", "pack", "source",
                        str(output), *args.pack], check=True)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("folder", type=Path)
    cli.add_argument("--list", action="store_true")
    cli.add_argument("--ini", action="append", help="relative path, repeat to combine")
    cli.add_argument("--set", action="append", default=[], help="variable=integer")
    cli.add_argument("--allow-extra-endif", action="store_true")
    cli.add_argument("--face-library", type=Path, help="match a unique captured face using the selected INI")
    cli.add_argument("--supplement", nargs=2, type=Path, action="append", default=[],
                     metavar=("MESH.npz", "BASE.png"), help="Z-up mesh with bottom-origin UV, repeatable")
    cli.add_argument("--output", type=Path)
    cli.add_argument("--texture-limit", type=int, choices=(1024, 2048, 4096, 8192), default=4096)
    cli.add_argument("--hd2mod", type=Path)
    cli.add_argument("--pack", nargs=argparse.REMAINDER, help="pass remaining options to ias pack source")
    args = cli.parse_args()
    if args.pack is not None and not args.hd2mod:
        cli.error("--pack 需要 --hd2mod 指定本地 CLI")
    try:
        run(args)
    except (ValueError, OSError, subprocess.CalledProcessError, NotImplementedError, zipfile.BadZipFile) as error:
        cli.error(str(error))
