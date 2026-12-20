import hashlib
import io
import json
import unittest
import zipfile
from unittest.mock import patch

import ias_socket_fit as sockets


def pose(x, y, z):
    return [1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z]


def profile():
    return dict(target_bones=[dict(name="chest", parent=-1, flags=["source_parent_space"],
                                   rest_local=[0, -1, 0, .1, 1, 0, 0, 0, 0, 0, 1, 1.3])])


def surface(radius):
    return [[.1 + x * .01, -radius, 1.3 + z * .01] for x in range(-2, 3) for z in range(-2, 3)]


class SocketFitTests(unittest.TestCase):
    rest = {"chest": ["spine2", False, pose(0, 0, 1.3)],
            "backpack": ["chest", True, pose(0, -.16, 1.3)]}

    def fit(self, samples, *profiles):
        return sockets.fit(self.rest, sockets.RIGID, profiles or [profile()], samples)

    def test_surface_and_rotated_parent(self):
        for radius in (.10, .18):
            parent, local = self.fit(surface(radius) + [[.1, -.3, 1.3]])["backpack"]
            self.assertEqual(parent, "chest")
            self.assertAlmostEqual(local[3], -radius - .012)
            self.assertAlmostEqual(local[7], 0)
            self.assertEqual(local[:3], [0, 1, 0])

    def test_no_override_for_missing_parent_or_weak_evidence(self):
        self.assertFalse(self.fit(surface(.1), profile(), dict(target_bones=[])))
        self.assertFalse(self.fit(surface(.1)[:5] * 10))
        self.assertFalse(self.fit(surface(.148)))
        self.assertFalse(self.fit(surface(.29)))
        self.assertFalse(self.fit([[0, float("nan"), 0]] + surface(.1)))

    def test_unrelated_additions_and_changed_parent(self):
        with patch.dict(self.rest, unrelated=[1], attach_samplepouch=["spine1", True, [0]]):
            self.assertIn("backpack", self.fit(surface(.1)))
        with patch.dict(self.rest, backpack=["neck", True, pose(0, -.16, 1.3)]):
            self.assertFalse(self.fit(surface(.1)))

    def test_waist_uses_whole_torso_with_short_spine(self):
        bones = [dict(name=name, parent=-1, flags=["source_parent_space"], rest_local=pose(.1, 0, z))
                 for name, z in [("hips", 1), ("spine1", 1.01), ("spine2", 1.02), ("chest", 1.3)]]
        rest = {"spine1": ["boss", False, pose(0, 0, 1)], "chest": self.rest["chest"],
                "attach_samplepouch": ["spine1", True, pose(0, -.16, 1.1)]}
        samples = [[x, y, z - .2] for x, y, z in surface(.12)]
        result = sockets.fit(rest, sockets.RIGID, [dict(target_bones=bones)], samples)
        parent, frame = result["attach_samplepouch"]
        self.assertEqual(parent, "spine1")
        self.assertAlmostEqual(frame[7], -.132)
        self.assertAlmostEqual(frame[11], .09)

    def test_no_worker_keeps_original_package(self):
        warnings = []
        with patch.dict("sys.modules", equipment_sockets=None):
            self.assertEqual(sockets.generate("", "", {}, [{"socketSurface": surface(.1)}], warnings), {})
        self.assertIn("跳过", warnings[0])
        self.assertEqual(sockets.generate("", "", {}, [], warnings), {})
        self.assertEqual(len(warnings), 1)

    def test_real_worker_reads_generated_body_and_maps_private_ids(self):
        try:
            import equipment_sockets as worker
            from hd2_system.ias_pure import equipment_sockets as sdk
        except ModuleNotFoundError as exc:
            self.skipTest(f"Requires IAS Worker and AQ SDK on PYTHONPATH: {exc}")
        project, archive, uid = "1" * 32, "2" * 16, "3" * 16
        rig = dict(profiles=[dict(profile(), unit_id=uid)])
        warnings = []
        files = sockets.generate(project, archive, rig, [{"socketSurface": surface(.1)}], warnings)
        self.assertEqual(warnings, [])
        (name, data), = files.items()
        frames = sdk.decode(data, name)["sockets"]
        self.assertEqual(set(frames), {"backpack"})
        path = "HD2IndependentRig/" + name
        record = dict(path=path, sha256=hashlib.sha256(data).hexdigest())
        member = dict(project=project, archive=archive, files=[record])
        with zipfile.ZipFile(io.BytesIO(), "w") as side:
            side.writestr(path, data)
            side.writestr("mod_group.json", json.dumps(dict(members=[member])))
            self.assertEqual(worker.read_equipment_sockets(side, {uid: "private"}, archive), {"private": frames})
            with self.assertRaises(ValueError):
                worker.read_equipment_sockets(side, {}, archive)
