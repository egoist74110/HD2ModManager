"""Local trial exporter. Only numerical wardrobe values are accepted from the preset."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile
from collections import Counter

from zzmi_import import inside, run
from zzmi_variants import analyze, matches


def choices(preset, model):
    if not isinstance(preset, list):
        raise ValueError("请选择换装工作台保存的搭配 JSON")
    rows = [row for row in preset if isinstance(row, dict) and row.get("path") == model["path"]]
    if len(rows) != 1:
        raise ValueError("搭配与本地模型不匹配")
    state = rows[0].get("values")
    controls = model["controls"]
    if not isinstance(state, dict) or set(state) != {c["id"] for c in controls}:
        raise ValueError("搭配开关不完整或版本不匹配")
    for c in controls:
        v = state[c["id"]]
        if type(v) is not int or (v not in c["values"] and v != c["default"]):
            raise ValueError(f"无效档位 {c['variable']}")
    return state


def export(config, preset):
    root = Path(config["root"]).resolve(strict=True)
    ini = inside(root, root/config["ini"])
    model = analyze(ini, root)
    state = choices(preset, model)
    active = [r for r in model["rules"] if matches(r, state)]
    face = {r["texture"] for r in active if r.get("slot") == "diffuse" and "face" in r["section"]}
    if len(face) != 1 or not all(face):
        raise ValueError("无法唯一确定补脸贴图")
    texture = inside(root, ini.parent/next(iter(face)))
    output = Path(config["output"]).resolve()
    output.mkdir(parents=True, exist_ok=True)
    work = Path(tempfile.mkdtemp(prefix="look-", dir=output))
    print("输出目录", work, flush=True)
    glb = work/"model.glb"
    (work/"outfit.json").write_text(json.dumps(preset, ensure_ascii=False, indent=2), encoding="utf8")
    run(argparse.Namespace(folder=root, ini=[config["ini"]], output=glb, list=False,
                           set=[f"{k}={v}" for k,v in state.items()], allow_extra_endif=True,
                           texture_limit=4096, supplement=[(Path(p),texture) for p in config["face_meshes"]],
                           pack=None, face_library=None))
    meshes = json.loads(glb.with_suffix(".json").read_text(encoding="utf8"))["meshes"]
    expected = Counter((r["ib"], *r["draw"]) for r in active if "draw" in r)
    actual = Counter((m["name"], count, start, base) for m in meshes
                     for start, count, base in m.get("draws", []))
    if not expected or actual != expected:
        raise ValueError("模型绘制与搭配规则不一致，停止打包")
    print(f"已核对 {sum(actual.values())} 条绘制。仅导出当前固定搭配，透明混合效果可能不同。", flush=True)
    cli = Path(config["cli"]).resolve(strict=True)
    with tempfile.TemporaryDirectory(dir=output) as tmp:
        env = dict(os.environ, TEMP=tmp, TMP=tmp)
        def call(step, *args):
            log = work/(step+".json")
            with log.open("wb") as out:
                result = subprocess.run([cli,"ias",step,*args,"--json"], stdout=out, env=env)
            try:
                report = json.loads(log.read_text("utf-8-sig"))
            except ValueError as e:
                raise ValueError(f"请检查日志 {log}") from e
            if result.returncode:
                raise ValueError(f"{step} 失败 {report}，日志 {log}")
            return report
        stage = work/"pack"
        info = call("pack","source",glb,"--output",stage,"--game-data",Path(config["game"])/"data",
                    "--ias",config["client"],"--aqsdk",config["sdk"],"--name",config["name"]+" "+work.name,
                    "--body-archive",config["body"],"--helmet-archive",config["helmet"],
                    "--rig-gender",config["gender"],"--auto-ias-physics")
        for warning in info.get("warnings", []):
            if warning.startswith("[GLB_FINGERS_UNRESOLVED]"):
                raise ValueError(f"手指绑定失败，停止导出。{warning}")
        settings = ["--manager-root",config["manager"],"--game-root",config["game"],"--client",config["client"]]
        package = work/"IAS.zip"
        call("convert2",info["mainModZip"],"--rig",info["companionZip"],"--output",package,*settings)
        with zipfile.ZipFile(package) as archive:
            if archive.testzip() is not None:
                raise ValueError("ZIP 校验失败")
        checked = call("inspect2",package,*settings)
        if len(checked) != 1 or checked[0]["kind"] != "ready":
            raise ValueError(f"IAS 未确认可用，请检查 {work}")
        return package


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("config", type=Path)
    parser.add_argument("preset", type=Path, nargs="?")
    args = parser.parse_args()
    if not args.preset:
        import tkinter as tk
        from tkinter import filedialog
        window = tk.Tk()
        window.withdraw()
        selected = filedialog.askopenfilename(title="选择换装工作台保存的 outfit.json",
                                             filetypes=[("搭配 JSON", "*.json")])
        window.destroy()
        if not selected:
            sys.exit(0)
        args.preset = Path(selected)
    try:
        if args.preset.stat().st_size > 1024*1024:
            raise ValueError("搭配文件过大")
        print("导出完成", export(json.loads(args.config.read_text(encoding="utf-8-sig")),
                                json.loads(args.preset.read_text(encoding="utf-8-sig"))))
    except (ValueError, OSError, zipfile.BadZipFile) as error:
        sys.exit(str(error))
