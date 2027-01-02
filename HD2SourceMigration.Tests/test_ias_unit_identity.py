"""Run with the AQ SDK on PYTHONPATH, like test_ias_vpk_physics."""
import inspect
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "HD2SourceMigration/IasPackaging/Scripts"))
from ias_unit_identity import compile_part_physics


class Identities(unittest.TestCase):
    def run_case(self, uid, profile=None, fixed=False, change=False):
        from hd2_system import physics_compiler as sdk
        part = "helmet"
        project = dict(project_id="test", chains=[], shared_bones=[], unit_bindings=[
            dict(part_slot=part, weighted_bones=[], identities=[dict(unit_id=str(uid), kind="test")])])
        rig = dict(profiles=[dict(unit_id=f"{profile or uid:016x}")])
        original = sdk._unit_number

        def parse(value, where):
            if fixed and where.endswith(".identities"):
                return int(value)
            return original(value, where)

        with patch.multiple(sdk, build_armor_physics_project=lambda *_: project,
                            published_unit_rows=lambda _: [dict(unit_id=uid, part_slot=part)],
                            build_rig=lambda _: (b"rig", {}), _runtime_stem=lambda _: ("test", "test"),
                            consumer_bones_by_part=lambda *a, **kw: {part: set()}, _unit_number=parse):
            if change:
                source = inspect.getsource(sdk.compile_physics_pack)
                updated = source + "\n# unrelated" if change == "unrelated" else "changed"
                with patch("ias_unit_identity.inspect.getsource", return_value=updated):
                    return compile_part_physics(sdk, {}, {}, {}, rig, None)
            result = compile_part_physics(sdk, {}, {}, {}, rig, None)
            self.assertEqual(result["manifest"]["units"][0]["unit_id"], f"{uid:016x}")

    def test_decimal_and_normal(self):
        for uid in (3706322556596024, 1234567890101112, 1234567, 123456789010111213):
            self.run_case(uid)
        self.run_case(3706322556596024, fixed=True)
        result = self.run_case(1234567890101112, change="unrelated")
        self.assertEqual(result["manifest"]["units"][0]["unit_id"], f"{1234567890101112:016x}")

    def test_missing_and_unknown_code(self):
        from hd2_system import physics_compiler as sdk
        with self.assertRaises(sdk.PhysicsCompileError):
            self.run_case(3706322556596024, profile=1234)
        if sdk._unit_number("3706322556596024", "helmet.identities") != 3706322556596024:
            with self.assertRaises(sdk.PhysicsCompileError):
                self.run_case(3706322556596024, change=True)


if __name__ == "__main__":
    unittest.main()
