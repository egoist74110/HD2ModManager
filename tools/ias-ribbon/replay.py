"""Replay the calibrated ribbon experiment on the user's original IAS archive."""
import hashlib
import json
import subprocess
import sys
import tempfile
from copy import deepcopy
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parents[1] / "HD2SourceMigration/IasPackaging/Scripts"))
import physics_preview as profiles

DLL = HERE / "bin/Debug/net10.0-windows/HD2SourceMigration.Tests.dll"


def table(values):
    return dict(enumerate(values, 1))


def split(source, fit):
    profile = profiles.literal(source)
    data = profile["definition"]
    nodes = {node[6]: node for node in data["localBones"].values()}
    rows = []
    for spec in fit:
        if spec["Tip"] not in nodes:
            continue
        middle = nodes[spec["Tip"]]
        mid, root = middle[1], middle[2]
        chain, = [c for c in data["chains"].values() if c["j"][1][1][1] == root]
        if len(chain["j"]) != 2 or chain["j"][2][1][1] != mid:
            raise ValueError("Expected one unweighted terminal segment")
        data["count"] += 1
        tip = data["count"]
        end = deepcopy(middle)
        middle[6] = spec["Mid"]
        end[1], end[2] = tip, mid
        middle[3] = end[3] = table(spec["local"])
        data["localBones"][len(data["localBones"]) + 1] = end
        chain["j"][3] = deepcopy(chain["j"][2])
        chain["j"][3][1][1] = tip
        chain["force"] = table(spec["force"])
        chain["shareInputs"] = table([root, mid, tip])
        chain["shareKey"] = hashlib.sha256((chain["shareKey"] + "-split-3").encode()).hexdigest()
        rows.append(dict(spec, R=root - 1, M=mid - 1, T=tip - 1))
    if rows:
        text = "return " + profiles.encode(profile)
        if profiles.literal(text) != profile:
            raise ValueError("Profile did not round-trip")
        return dict(Source=source, Profile=text, Rows=rows)


def build(src, dest):
    fit = json.loads((HERE / "fit.json").read_text())
    with tempfile.TemporaryDirectory() as tmp, ZipFile(src) as original:
        work = Path(tmp)
        files = [item for item in original.namelist() if item.startswith("Addon/")]
        patch, = [path for path in files if path.endswith(".patch_1")]
        for suffix in ("", ".gpu_resources", ".stream"):
            original.extract(patch + suffix, tmp)
        command = ["dotnet", str(DLL), str(work / patch)]
        subprocess.run(command + ["profiles"], cwd=tmp, check=True)
        inputs = json.loads((work / "profiles.json").read_text(encoding="utf-8-sig"))
        plan = {key: entry for key, text in inputs.items() if (entry := split(text, fit))}
        if len(plan) != 8 or sum(len(e["Rows"]) for e in plan.values()) != 12:
            raise ValueError("Expected four variants of each ribbon")
        (work / "plan.json").write_text(json.dumps(plan))
        subprocess.run(command, cwd=tmp, check=True)
        # Golden payloads from the package checked against all 121 Blender frames.
        for suffix, expected in (
            ("", "a3f730610f548dc8917c1948ede6953b18204f6571d9943c2bf5bc771e5e6bd1"),
            (".gpu_resources", "25c6e9dbe526abf21a196de45bb0e3e2f26a9484ea89af27920d597262f82fce"),
        ):
            payload = work / "stage" / (Path(patch).name + suffix)
            if hashlib.sha256(payload.read_bytes()).hexdigest() != expected:
                raise ValueError(f"Rebuilt {payload.name} differs from the verified sample")
        manifest = json.loads(original.read("manifest.json"))
        manifest["Name"] = "小熊泳装_帽子 · 三节飘带物理 Patch"
        with ZipFile(dest, "x", ZIP_DEFLATED, compresslevel=2) as output:
            output.writestr("manifest.json", json.dumps(manifest, ensure_ascii=False))
            output.writestr("credits.json", original.read("credits.json"))
            for path in sorted(files):
                updated = work / "stage" / Path(path).name
                if updated.is_file():
                    output.write(updated, path)
                else:
                    output.writestr(path, original.read(path))


if __name__ == "__main__":
    build(*sys.argv[1:])
