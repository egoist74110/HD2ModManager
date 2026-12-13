import io
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import ias_verify as gate


class SourceTests(unittest.TestCase):
    def test_only_release_report_is_excluded(self):
        file = b"100644 blob aaa\tsrc/main.cs\0"
        report = b"100644 blob bbb\t.github/ias-verification.json\0"
        self.assertEqual(gate.tree_hash(file), gate.tree_hash(report + file))
        self.assertNotEqual(gate.tree_hash(file), gate.tree_hash(report + file.replace(b"aaa", b"ccc")))
        self.assertNotEqual(gate.tree_hash(file), gate.tree_hash(report.replace(b".github", b"src") + file))


class VerificationTests(unittest.TestCase):
    def setUp(self):
        tmp = TemporaryDirectory(prefix="IAS 测试 ")
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.output = self.root / "artifacts" / "run"
        self.tree = {"clean": True, "tree": "a" * 64}
        self.fixture = self.root / "fixture"
        for path in ("client/app/Assets/Patch/Worker.zip", "game/data/file", "sdk/file", "game.zip",
                     "fixture/IAS_MainMod.zip", "fixture/IAS_Companion.hd2irpack.zip"):
            file = self.root / path
            file.parent.mkdir(parents=True, exist_ok=True)
            file.write_text(path)
        self.config = self.root / "config.json"
        raw = self.root / "original.vpk"
        raw.write_bytes(b"input")
        self.sample = {"name": "example", "kind": "model", "path": str(raw), "sha256": gate.file_hash(raw),
                       "minUnits": 1, "minTriangles": 12, "sourceTriangles": 13, "minMaterials": 1, "groups": []}
        gate.write(self.root / "samples.json", {"samples": [self.sample]})
        gate.write(self.config, {"sourceMatrix": "samples.json",
                                 "gameData": str(self.root / "game/data"), "sdk": str(self.root / "sdk"),
                                 "client": str(self.root / "client"), "version": "1.2.3",
                                 "bootstrap": str(self.root / "game.zip"),
                                 "repi": {"sha256": "1" * 64}, "springfield": {"sha256": "2" * 64}})
        (self.root / ".github").mkdir()
        for mock in (patch.object(gate, "ROOT", self.root), patch.object(gate, "latest", return_value="1.2.3"),
                     patch.object(gate, "source", return_value=self.tree),
                     patch.object(gate.subprocess, "run", side_effect=self.make_results),
                     patch.object(gate.subprocess, "check_output", return_value=b'{"processes":[],"version":"1.2.3"}'),
                     patch("sys.stdout", new_callable=io.StringIO)):
            mock.start()
            self.addCleanup(mock.stop)

    def make_results(self, args, cwd, env, check):
        self.assertEqual(args[:2], ["dotnet", "test"])
        self.assertEqual(args[-3:], ["--", "xUnit.ParallelizeTestCollections=false", "xUnit.MaxParallelThreads=1"])
        self.assertTrue(check)
        self.assertEqual(env["HD2_IAS_PACKAGE_FIXTURES"], str(self.fixture))
        rows = "".join(f'<UnitTestResult testName="{test}" outcome="Passed"/>' for test in gate.TESTS)
        (self.output / "ias.trx").write_text(f'<TestRun xmlns="urn:test"><Results>{rows}</Results></TestRun>')
        directory = self.output / "archives/ias-1"
        directory.mkdir(parents=True)
        gate.write(directory / "inputs.json", {"version": "1.2.3", "Worker": gate.file_hash(
            self.root / "client/app/Assets/Patch/Worker.zip"), "Bootstrap": gate.file_hash(self.root / "game.zip")})
        summary = "case\tstatus\tverifiedExports\toutcome\n"
        matrix = gate.read(Path(env["HD2_IAS_SOURCE_MATRIX"]))
        sources = Path(matrix["output"])
        sample = sources / "example"
        sample.mkdir(parents=True)
        gate.write(sources / "inputs.json", {"version": matrix["version"], "Samples": [
            {"Name": s["name"], "Sha256": s["sha256"]} for s in matrix["samples"]],
            "Worker": gate.file_hash(self.root / "client/app/Assets/Patch/Worker.zip")})
        gate.write(sample / "degradations.json", [])
        gate.write(sample / "source.json", {"status": "passed", "error": None, "sample": self.sample,
                                           "version": matrix["version"], "digest": self.sample["sha256"],
                                           "evidence": {"source": {"original": 13}, "triangles": 12,
                                                        "units": {"1": {}}, "materials": 1, "groups": []}})
        folders = [self.output / "packages/0001", sample]
        for case, roles in gate.CASES.items():
            folders.extend(directory / case / role for role in roles)
            (directory / case).mkdir()
            gate.write(directory / case / "degradations.json", [])
            outcome = "预期拒绝" if case == "rollback" else "首次成功"
            summary += f"{case}\tPASS\t{' '.join(roles)}\t{outcome}\n"
        (directory / "summary.tsv").write_text(summary, encoding="utf-8")
        result = {"status": "verified", "assets": {"a": "b"}}
        for folder in folders:
            folder.mkdir(parents=True, exist_ok=True)
            gate.write(folder / "differential.json", {
                "status": "matched", "version": "1.2.3", "baseline": result, "adapted": result, "differences": [],
                "mainSha256": gate.file_hash(self.fixture / "IAS_MainMod.zip"),
                "companionSha256": gate.file_hash(self.fixture / "IAS_Companion.hd2irpack.zip")})

    def test_release(self):
        gate.run(self.config, self.output, [self.fixture])
        with self.assertRaises(ValueError):
            gate.seal(self.output)
        evidence = gate.read(self.output / "evidence.json")
        for row in evidence["checks"].values():
            row.update(passed=True, sample=gate.file_hash(self.fixture / "IAS_MainMod.zip"),
                       notes="private notes", file="private.txt")
        (self.output / "private.txt").write_text("private evidence")
        gate.write(self.output / "evidence.json", evidence)
        gate.seal(self.output)
        path = self.root / gate.REPORT
        self.assertNotIn("private", path.read_text(encoding="utf-8"))
        report = gate.read(path)
        now = report["tested"]
        gate.validate(report, self.tree, "1.2.3", now)
        with self.assertRaisesRegex(ValueError, "original source"):
            gate.validate(dict(report, sources=[]), self.tree, "1.2.3", now)
        for source, version, when in ((self.tree, "1.2.4", now), (self.tree, "1.2.3", now + gate.WEEK + 1),
                                      (dict(self.tree, clean=False), "1.2.3", now),
                                      (dict(self.tree, tree="b" * 64), "1.2.3", now)):
            with self.assertRaises(ValueError):
                gate.validate(report, source, version, when)
        del report["manual"]["f4"]
        with self.assertRaises(ValueError):
            gate.validate(report, self.tree, "1.2.3", now)

    def test_skip_and_degradation(self):
        gate.run(self.config, self.output, [self.fixture])
        path = self.output / "ias.trx"
        path.write_text(path.read_text().replace("Passed", "NotExecuted"))
        with self.assertRaises(ValueError):
            gate.check_trx(path)
        root = self.output / "archives/ias-1"
        summary = root / "summary.tsv"
        summary.write_text(summary.read_text(encoding="utf-8").replace("首次成功", "带降级完成", 1), encoding="utf-8")
        gate.write(root / "forward/degradations.json", ["reason"])
        key = gate.sha(b"reason")
        for approvals in ({}, {"reverse": {key: "approved"}}, {"forward": {"wrong": "approved"}}):
            with self.assertRaisesRegex(ValueError, "Unapproved"):
                gate.archive_cases(root, "1.2.3", approvals)
        gate.archive_cases(root, "1.2.3", {"forward": {key: "approved"}})
        summary.write_text(summary.read_text(encoding="utf-8").replace("PASS", "SKIPPED", 1), encoding="utf-8")
        with self.assertRaises(ValueError):
            gate.archive_cases(root, "1.2.3", {"forward": {key: "approved"}})

    def test_source_digest_and_approval(self):
        gate.run(self.config, self.output, [self.fixture])
        matrix = gate.read(self.output / "matrix.json")
        worker = gate.file_hash(self.root / "client/app/Assets/Patch/Worker.zip")
        source = self.output / "sources/example"
        gate.write(source / "degradations.json", ["warning"])
        approval = {gate.sha(b"warning"): "reviewed details"}
        with self.assertRaisesRegex(ValueError, "source:example"):
            gate.source_cases(matrix, worker, {"forward": approval})
        actual, = gate.source_cases(matrix, worker, {"source:example": approval})
        self.assertTrue(actual["degraded"])
        report = gate.read(source / "source.json")
        gate.write(source / "source.json", dict(report, digest="f" * 64))
        with self.assertRaisesRegex(ValueError, "source not verified"):
            gate.source_cases(matrix, worker, {"source:example": approval})
        gate.write(self.root / "samples.json", {"samples": []})
        with self.assertRaisesRegex(ValueError, "original source"):
            gate.prepare_matrix(self.config, gate.read(self.config), self.output)

    def test_patch_directory_requires_matching_geometry_and_final_differential(self):
        gate.run(self.config, self.output, [self.fixture])
        matrix = gate.read(self.output / "matrix.json")
        worker = gate.file_hash(self.root / "client/app/Assets/Patch/Worker.zip")
        root = self.output / "sources/example"
        report = gate.read(root / "source.json")
        matrix["samples"][0]["kind"] = report["sample"]["kind"] = "patch"
        geometry = {"matchedUnits": 1, "sourceGeometry": ["a" * 64]}
        report["evidence"]["source"] = geometry
        gate.write(root / "source.json", report)
        item, = gate.source_cases(matrix, worker, {})
        self.assertEqual(item["kind"], "patch")
        geometry["matchedUnits"] = 0
        gate.write(root / "source.json", report)
        with self.assertRaisesRegex(ValueError, "geometry missing"):
            gate.source_cases(matrix, worker, {})
        geometry["matchedUnits"] = 1
        gate.write(root / "source.json", report)
        gate.write(root / "differential.json", {"status": "mismatch"})
        with self.assertRaisesRegex(ValueError, "Unverified differential"):
            gate.source_cases(matrix, worker, {})


if __name__ == "__main__":
    unittest.main()
