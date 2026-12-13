"""Private IAS regression runner and portable, path-free release attestation."""
import argparse
import csv
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time
import urllib.request
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
REPORT = ".github/ias-verification.json"
LATEST = "https://api.github.com/repos/Estecsky/HD2-Integrated-Armor-System/releases/latest"
TESTS = ["HD2ModCore.Tests.IasArchiveRegression.ImportArchives",
         "HD2ModCore.Tests.IasSourceMatrixRegression.SourcesReachPublishedPackage",
         "HD2ModCore.Tests.IasOfficialUpdateRegression.PackagedRolesCompleteOfficialConversion"]
BOTH = ["repi", "springfield"]
CASES = {"forward": BOTH, "reverse": BOTH, "batch": BOTH, "repi": ["repi"],
         "springfield": ["springfield"], "rollback": ["repi"]}
MANUAL = ("motion", "physics", "game", "f4")
WEEK = 7 * 24 * 3600


def require(ok, message):
    if not ok:
        raise ValueError(message)


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write(path, data):
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


def sha(data):
    return hashlib.sha256(data).hexdigest()


def file_hash(path):
    with path.open("rb") as stream:
        require(os.fstat(stream.fileno()).st_size > 0, f"Empty file: {path}")
        return hashlib.file_digest(stream, "sha256").hexdigest()


def digest(value):
    require(isinstance(value, str) and re.fullmatch("[a-fA-F0-9]{64}", value), "Invalid SHA-256")
    return value.lower()


def latest():
    request = urllib.request.Request(LATEST, headers={"User-Agent": "HD2ModManager-IAS-validation"})
    with urllib.request.urlopen(request, timeout=30) as response:
        release = json.load(response)
    version = release["tag_name"].lstrip("Vv")
    require(not release["draft"] and not release["prerelease"] and
            re.fullmatch(r"\d+\.\d+\.\d+", version), "Invalid latest IAS release")
    return version


def tree_hash(records):
    return sha(b"\0".join(row for row in records.split(b"\0") if not row.endswith(b"\t" + REPORT.encode())))


def source():
    def git(*args):
        return subprocess.check_output(["git", "--no-optional-locks", *args], cwd=ROOT)

    tree = tree_hash(git("ls-tree", "-r", "-z", "HEAD"))
    changes = git("status", "--porcelain", "--untracked-files=normal", "--", ".", ":(exclude)" + REPORT)
    return {"tree": tree, "clean": not changes}


def check_trx(path):
    rows = ET.parse(path).findall(".//{*}UnitTestResult")
    require(sorted(row.get("testName") for row in rows) == sorted(TESTS)
            and all(row.get("outcome") == "Passed" for row in rows),
            "Expected all three IAS tests exactly once with Passed outcome")


def differential(path, version):
    data = read(path)
    require(data["status"] == "matched" and data["version"] == version and data["differences"] == []
            and data["adapted"]["status"] == data["baseline"]["status"] == "verified"
            and data["adapted"]["assets"] and data["adapted"]["assets"] == data["baseline"]["assets"],
            f"Unverified differential: {path}")
    return {"main": digest(data["mainSha256"]), "companion": digest(data["companionSha256"]),
            "matched": file_hash(path)}


def review_degradations(root, case, approvals, unapproved):
    reasons = read(root / "degradations.json")
    require(isinstance(reasons, list) and all(isinstance(r, str) and r.strip() for r in reasons),
            f"{case}: invalid degradation evidence")
    approved = {}
    for reason in reasons:
        key = sha(reason.encode())
        note = approvals.get(case, {}).get(key, "")
        if not isinstance(note, str) or not note.strip():
            unapproved.append(f"{case} {key}: {reason}")
        else:
            approved[key] = sha(note.encode())
    return reasons, approved


def archive_cases(directory, version, approvals):
    with (directory / "summary.tsv").open(encoding="utf-8-sig", newline="") as stream:
        rows = list(csv.DictReader(stream, delimiter="\t"))
    require(sorted(row["case"] for row in rows) == sorted(CASES), "Incomplete archive scenario set")
    cases = {}
    unapproved = []
    for row in rows:
        case = row["case"]
        root = directory / case
        roles = CASES[case]
        require(row["status"] == "PASS" and sorted(row["verifiedExports"].split()) == sorted(roles),
                f"{case}: missing verified export")
        reasons, approved = review_degradations(root, case, approvals, unapproved)
        outcome = row["outcome"]
        allowed = ["预期拒绝"] if case == "rollback" else (["带降级完成"] if reasons else ["首次成功", "恢复后成功"])
        require(outcome in allowed, f"{case}: unexpected outcome {outcome}")
        cases[case] = {"outcome": outcome, "approved": approved,
                       "roles": {role: differential(root / role / "differential.json", version) for role in roles}}
    require(not unapproved, "Unapproved degradation(s):\n" + "\n".join(unapproved))
    return cases


def prepare_matrix(config_path, config, output):
    require(isinstance(config.get("sourceMatrix"), str) and config["sourceMatrix"], "Missing sourceMatrix")
    matrix = read(config_path.parent / config["sourceMatrix"])
    samples = matrix["samples"]
    require(isinstance(samples, list) and samples, "No original source samples")
    names = set()
    for sample in samples:
        name = sample["name"]
        require(re.fullmatch("[a-zA-Z0-9_-]+", name) and name.lower() not in names, "Invalid sample name")
        names.add(name.lower())
        path = Path(sample["path"])
        require(path.is_absolute() and path.exists() and not output.is_relative_to(path.resolve()),
                f"{name}: missing or unsafe original source")
        require(sample["kind"] in ("patch", "model"), f"{name}: invalid source kind")
        # IasSourceMatrixRegression.Digest also checks full directory trees in ordinal path order.
        expected = digest(sample["sha256"])
        if path.is_file():
            require(file_hash(path) == expected, f"{name}: original source digest mismatch")
    for key in ("client", "gameData", "version", "sdk", "boneHashes"):
        if key in config:
            matrix[key] = config[key]
    matrix["output"] = str(output / "sources")
    return matrix


def source_cases(matrix, worker, approvals):
    directory = Path(matrix["output"])
    inputs = read(directory / "inputs.json")
    version = matrix["version"]
    require(inputs["version"] == version and digest(inputs["Worker"]) == worker, "Source worker changed")
    samples = matrix["samples"]
    require([(s["Name"], digest(s["Sha256"])) for s in inputs["Samples"]]
            == [(s["name"], digest(s["sha256"])) for s in samples], "Source matrix changed")
    results, unapproved = [], []
    for sample in samples:
        name = sample["name"]
        root = directory / name
        data = read(root / "source.json")
        evidence = data["evidence"]
        require(data["status"] == "passed" and data["version"] == version and data["error"] is None
                and data["sample"]["name"] == name and data["sample"]["kind"] == sample["kind"]
                and digest(data["digest"]) == digest(sample["sha256"]), f"{name}: source not verified")
        require(evidence["triangles"] >= sample["minTriangles"] > 0
                and evidence["materials"] >= sample["minMaterials"] > 0
                and len(evidence["units"]) >= sample["minUnits"] > 0
                and sorted(evidence["groups"]) == sorted(sample["groups"]), f"{name}: source evidence mismatch")
        original = evidence["source"]
        if sample["kind"] == "model":
            require(original["original"] == sample["sourceTriangles"] > 0, f"{name}: source triangles mismatch")
        else:
            require(original["matchedUnits"] > 0 and original["sourceGeometry"], f"{name}: source geometry missing")
        reasons, approved = review_degradations(root, "source:" + name, approvals, unapproved)
        results.append({"kind": sample["kind"], "input": digest(data["digest"]),
                        "inspection": file_hash(root / "source.json"), "degraded": bool(reasons),
                        "approved": approved, "package": differential(root / "differential.json", version)})
    require(not unapproved, "Unapproved degradation(s):\n" + "\n".join(unapproved))
    return results


def validate(report, current, stable, now, manual=True):
    required = {"schema", "source", "tested", "version", "worker", "bootstrap", "trx",
                "archives", "cases", "fixtures", "sources"}
    if manual:
        required.add("manual")
    require(set(report) == required and report["schema"] == 2, "Unexpected report schema")
    require(report["source"] == current and current["clean"] is True, "Dirty or different source tree")
    require(type(report["tested"]) is int and 0 <= now - report["tested"] <= WEEK, "Expired or future report")
    require(report["version"] == stable, "IAS version is no longer current")
    for key in ("worker", "bootstrap", "trx"):
        digest(report[key])
    require(set(report["archives"]) == set(BOTH) and set(report["cases"]) == set(CASES), "Missing archive cases")
    for value in report["archives"].values():
        digest(value)
    require(isinstance(report["fixtures"], list) and report["fixtures"], "No package fixtures")
    pairs = list(report["fixtures"])
    require(isinstance(report["sources"], list) and report["sources"], "No original source evidence")
    for item in report["sources"]:
        require(set(item) == {"kind", "input", "inspection", "degraded", "approved", "package"}
                and item["kind"] in ("model", "patch") and item["degraded"] is bool(item["approved"]),
                "Invalid original source evidence")
        digest(item["input"])
        digest(item["inspection"])
        for reason, note in item["approved"].items():
            digest(reason)
            digest(note)
        pairs.append(item["package"])
    for case, roles in CASES.items():
        item = report["cases"][case]
        require(set(item) == {"outcome", "approved", "roles"} and set(item["roles"]) == set(roles),
                f"Missing roles: {case}")
        approvals = item["approved"]
        expected = ["预期拒绝"] if case == "rollback" else (["带降级完成"] if approvals else ["首次成功", "恢复后成功"])
        require(item["outcome"] in expected, f"Unapproved outcome: {case}")
        for reason, note in approvals.items():
            digest(reason)
            digest(note)
        pairs.extend(item["roles"].values())
    for pair in pairs:
        require(set(pair) == {"main", "companion", "matched"}, "Incomplete differential")
        for value in pair.values():
            digest(value)
    if manual:
        require(set(report["manual"]) == set(MANUAL), "Missing manual checks")
        for item in report["manual"].values():
            require(set(item) == {"passed", "sample", "evidence", "notes"} and item["passed"] is True
                    and item["sample"] in [p["main"] for p in pairs], "Invalid manual evidence")
            digest(item["evidence"])
            digest(item["notes"])


def run(config_path, output, fixtures):
    config = read(config_path)
    matrix = prepare_matrix(config_path, config, output)
    version = latest()
    require(config["version"] == version and not config.get("injectFailure"), "Wrong configured IAS version or failure injection")
    require(not output.is_relative_to(ROOT) or output.is_relative_to(ROOT / "artifacts"),
            "Keep private evidence outside the repository or under artifacts/")
    require(all(";" not in str(f) for f in fixtures), "Fixture paths cannot contain semicolons")
    client = Path(config["client"])
    for directory in (client, Path(config["gameData"]).parent, Path(config["sdk"]), *fixtures):
        require(directory.is_absolute() and directory.is_dir() and not output.is_relative_to(directory.resolve()),
                f"Unsafe or missing input directory: {directory}")
    before = source()
    started = int(time.time())
    worker = file_hash(client / "app/Assets/Patch/Worker.zip")
    bootstrap = file_hash(Path(config["bootstrap"]))
    expected = [(file_hash(f / "IAS_MainMod.zip"), file_hash(f / "IAS_Companion.hd2irpack.zip")) for f in fixtures]
    output.mkdir(parents=True)
    config["output"] = str(output / "archives")
    write(output / "config.json", config)
    write(output / "matrix.json", matrix)
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith("HD2_IAS_")}
    env.update(HD2_IAS_ARCHIVE_CONFIG=str(output / "config.json"), HD2_IAS_CLIENT=str(client),
               HD2_IAS_SOURCE_MATRIX=str(output / "matrix.json"),
               HD2_IAS_GAME_DATA=config["gameData"], HD2_IAS_PACKAGE_FIXTURES=";".join(map(str, fixtures)),
               HD2_IAS_DIFFERENTIAL_OUTPUT=str(output / "packages"))

    def snapshot(name):
        info = subprocess.check_output(["pwsh", "-NoProfile", "-NonInteractive", "-File",
                                        str(ROOT / "tools/ias_environment.ps1"), str(client)], cwd=ROOT)
        (output / name).write_bytes(info)
        state = json.loads(info)
        require(state["version"] == version, "Installed IAS client does not match official stable release")
        return {(item["ProcessId"], item["CreationDate"]) for item in state["processes"]}

    initial = snapshot("before.json")
    try:
        subprocess.run(["dotnet", "test", "HD2ModCore.Tests/HD2ModCore.Tests.csproj", "-c", "Debug",
                        "-m:2", "--disable-build-servers", "--filter", "|".join("FullyQualifiedName=" + t for t in TESTS),
                        "--logger", "trx;LogFileName=ias.trx", "--results-directory", str(output),
                        "--", "xUnit.ParallelizeTestCollections=false", "xUnit.MaxParallelThreads=1"],
                       env=env, cwd=ROOT, check=True)
    finally:
        remaining = snapshot("after.json") - initial
        if remaining:
            time.sleep(2)
            remaining = snapshot("after.json") - initial
        require(not remaining, f"Inspect new .NET PIDs in after.json before retrying: {sorted(remaining)}")
    check_trx(output / "ias.trx")
    archive, = (output / "archives").glob("ias-*")
    inputs = read(archive / "inputs.json")
    require(inputs["version"] == version and digest(inputs["Worker"]) == worker
            and digest(inputs["Bootstrap"]) == bootstrap, "Archive client or worker changed")
    pairs = [differential(output / "packages" / f"{i:04d}" / "differential.json", version)
             for i in range(1, len(fixtures) + 1)]
    require([(p["main"], p["companion"]) for p in pairs] == expected, "Package fixture mismatch")
    approvals = config.get("approvedDegradations", {})
    sources = source_cases(matrix, worker, approvals)
    cases = archive_cases(archive, version, approvals)
    require(before == source(), "Source state changed during tests")
    auto = {"schema": 2, "sources": sources, "source": before, "tested": started, "version": version,
            "worker": worker, "bootstrap": bootstrap, "trx": file_hash(output / "ias.trx"),
            "archives": {role: digest(config[role]["sha256"]) for role in BOTH},
            "cases": cases, "fixtures": pairs}
    write(output / "automated.json", auto)
    write(output / "evidence.json", {"automated": file_hash(output / "automated.json"),
          "checks": {key: {"passed": False, "sample": "", "file": "", "notes": ""} for key in MANUAL}})
    print("Automated checks passed. Manual evidence pending.", output)
    if not before["clean"]:
        print("Dirty tree: local results only. Rerun from a clean commit before sealing.")


def seal(output):
    auto = read(output / "automated.json")
    evidence = read(output / "evidence.json")
    require(evidence["automated"] == file_hash(output / "automated.json"), "Evidence from another run")
    auto["manual"] = {}
    for key in MANUAL:
        row = evidence["checks"][key]
        require(row["passed"] is True and row["notes"].strip() and row["file"], f"Missing evidence: {key}")
        auto["manual"][key] = {"passed": True, "sample": digest(row["sample"]),
                               "evidence": file_hash(output / row["file"]), "notes": sha(row["notes"].encode())}
    validate(auto, source(), latest(), time.time())
    write(ROOT / REPORT, auto)
    print("Created", REPORT)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    actions = parser.add_subparsers(dest="command", required=True)
    local = actions.add_parser("run")
    local.add_argument("config", type=Path)
    local.add_argument("output", type=Path)
    local.add_argument("fixtures", type=Path, nargs="+")
    actions.add_parser("seal").add_argument("output", type=Path)
    actions.add_parser("check")
    args = parser.parse_args()
    if args.command == "run":
        run(args.config, args.output.resolve(), [f.resolve() for f in args.fixtures])
    elif args.command == "seal":
        seal(args.output.resolve())
    else:
        validate(read(ROOT / REPORT), source(), latest(), time.time())
        print("IAS release evidence verified.")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, TypeError, ET.ParseError, subprocess.CalledProcessError) as error:
        sys.exit(f"IAS validation failed: {error}")
