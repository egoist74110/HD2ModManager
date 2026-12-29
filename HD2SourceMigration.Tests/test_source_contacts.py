"""Source MDL rest contacts; run with IasPackaging/Scripts on PYTHONPATH."""

import copy
import unittest

from ias_physics.format_v1 import build, parse
from source_contacts import add_body_contacts


def matrix(x, y, z):
    return [1., 0., 0., x, 0., 1., 0., y, 0., 0., 1., z]


class SourceContacts(unittest.TestCase):
    def setUp(self):
        self.rest = {"hips": matrix(0, 0, 0), "spine": matrix(0, 0, .2),
                     "ribbon": matrix(-.08, 0, .1), "middle": matrix(.08, 0, .1),
                     "tip": matrix(.09, 0, .16)}
        self.rows = [{"bone": name, "sourceJiggle": {"flags": 1}} for name in ("ribbon", "middle")]
        self.units = [{"partSlot": "Hip", "weightedBones": ["hips", "ribbon"],
                       "snapshotNodes": [{"name": name, "world": m} for name, m in self.rest.items()],
                       "sourceBody": [{"Start": "hips", "End": "spine", "Radius": .05}]}]
        self.chain = {"name": "cloth", "root_swing": True, "group_mask": 1, "collision_mask": 1 << 30,
                      "joints": [{"bone": "ribbon", "radius": 0.}, {"bone": "middle", "radius": .005},
                                 {"bone": "tip", "radius": .005}]}
        self.project = {"chains": [self.chain], "colliders": []}
        self.warnings = []

    def apply(self):
        add_body_contacts(self.project, [self.chain], self.rows, self.rest, self.units, self.warnings)

    def test_fixed_driver_excludes_self_contact_but_keeps_other_capsules(self):
        self.chain["root_swing"] = False
        self.chain["joints"].insert(0, {"bone": "hips", "radius": 0.})
        self.apply()
        self.assertEqual(self.project["colliders"], [])
        self.chain["joints"][0]["bone"] = "other"
        self.apply()
        self.assertEqual(len(self.project["colliders"]), 1)
        self.assertNotIn("override_collision_filter", self.chain["joints"][0])
        self.assertTrue(self.chain["joints"][-1]["override_collision_filter"])

    def test_segment_crossing_exempted_without_disabling_the_next_particle(self):
        self.apply()
        bones = [{"name": b, "parent_slot": i - 1, "palette_slot": i, "rest_head": m[3::4]}
                 for i, (b, m) in enumerate(self.rest.items())]
        blob, _ = build(dict(self.project, unit_id="0000000000000001", bones=bones, palette_slots=len(bones)))
        compiled = parse(blob)
        shape, = compiled["colliders"]
        self.assertEqual(shape["palette_slot_b"], 1)
        root, mid, tip = compiled["joints"]
        self.assertFalse(root["override_collision_filter"])
        self.assertFalse(mid["override_collision_filter"])
        self.assertFalse(compiled["chains"][0]["collision_mask"] & shape["group_mask"])
        self.assertTrue(tip["override_collision_filter"])
        self.assertTrue(tip["group_mask"] & shape["collision_mask"])
        self.assertTrue(tip["collision_mask"] & shape["group_mask"])

    def test_patch_segments_survive_the_profile_format(self):
        bones = [dict(name=n, parent_slot=i-1, palette_slot=i, rest_head=[0,0,.1*i]) for i, n in enumerate("abc")]
        joints = [dict(bone=n) for n in "abc"]
        def compiled(**extra):
            return parse(build(dict(unit_id="0000000000000001", palette_slots=3, bones=bones, colliders=[], chain_links=[],
                                    chains=[dict(name="c", joints=joints, **extra)]))[0])["chains"][0]
        self.assertEqual([1, 2], compiled(patch_segments=[1, 2])["patch_segments"])
        self.assertNotIn("patch_segments", compiled())
        for wrong in ([0, 1], [1, 3], [1, 2, 3], [True]):
            with self.assertRaises(Exception):
                compiled(patch_segments=wrong)

    def test_variant_intersection_and_existing_filters(self):
        variant = copy.deepcopy(self.units[0])
        variant["sourceBody"][0]["Radius"] = .03
        self.units.append(variant)
        old = {"name": "auto", "group_mask": 2, "collision_mask": 4}
        self.project["colliders"].append(old.copy())
        self.apply()
        kept, new = self.project["colliders"]
        self.assertEqual(kept, old)
        self.assertEqual(new["radius"], .03)
        self.assertFalse(new["group_mask"] & 6)
        self.assertFalse(new["collision_mask"] & 6)

    def test_missing_inputs_or_exhausted_masks_do_not_change_existing_physics(self):
        for case in ("no-source", "mixed", "no-geometry", "variant-hidden", "missing-anchor", "other-bind",
                     "missing-tip", "other-tip", "mask-budget", "simulated-anchor", "no-weight"):
            with self.subTest(case=case):
                self.setUp()
                if case == "no-source":
                    self.rows = []
                elif case == "mixed":
                    self.rows[-1]["sourceJiggle"] = None
                elif case == "no-geometry":
                    del self.units[0]["sourceBody"]
                elif case == "variant-hidden":
                    self.units.append(dict(self.units[0], sourceBody=None))
                elif case == "missing-anchor":
                    consumer = dict(self.units[0], partSlot="Torso", snapshotNodes=self.units[0]["snapshotNodes"][1:])
                    self.units.append(consumer)
                elif case == "other-bind":
                    self.rest["spine"] = matrix(0, .1, .2)
                elif case == "missing-tip":
                    del self.rest["tip"]
                elif case == "other-tip":
                    variant = copy.deepcopy(self.units[0])
                    variant["snapshotNodes"][-1]["world"] = matrix(0., 0., .16)
                    self.units.append(variant)
                elif case == "mask-budget":
                    self.project["colliders"] = [{"name": "old", "group_mask": 1, "collision_mask": 0xffffffff}]
                elif case == "simulated-anchor":
                    self.project["chains"].append(dict(self.chain, name="other", joints=[{"bone": "spine"}]))
                elif case == "no-weight":
                    self.units[0]["weightedBones"] = ["hips"]
                before = copy.deepcopy(self.project)
                self.apply()
                self.assertEqual(before, self.project)
                if case in ("no-source", "mixed"):
                    self.assertEqual([], self.warnings)
