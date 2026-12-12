"""Run with the packaging scripts and AQ SDK on PYTHONPATH."""

import math
import unittest

from ias_physics.format_v1 import build, parse
from package_model import build_domain_chains
from source_motion import ANGLE, BASE, FLEXIBLE, LENGTH, PITCH, RIGID, YAW


def row(name="a", parent=None, **options):
    p = dict(flags=FLEXIBLE | LENGTH | ANGLE, angleLimit=.6, tipMass=20.,
             yawStiffness=100., pitchStiffness=100., yawDamping=7., pitchDamping=7.)
    return dict(bone=name, parentInExtra=parent, tipBone="tip", sourceJiggle=p | options,
                sourceUnitMeters=.025, sourceLeft=[1, 0, 0], sourceUp=[0, 1, 0], sourceForward=[0, 0, 1])


def compile_motion(rows, domain, hz):
    names = ["driver", *(r["bone"] for r in rows), "tip"]
    rest = {name: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, .1*i] for i, name in enumerate(names)}
    bones = [dict(name=n, parent_slot=i-1, palette_slot=i, rest_head=[0, 0, .1*i],
                  rest_basis=[1, 0, 0, 0, 1, 0, 0, 0, 1]) for i, n in enumerate(names)]
    chains = build_domain_chains(rows, {names[-2]}, domain, 1/hz, rest)
    blob, _ = build(dict(unit_id="0000000000000001", palette_slots=len(names),
                         fixed_dt=1/hz, bones=bones, chains=chains))
    return parse(blob)


class SourceMotionTests(unittest.TestCase):
    def test_invalid_geometry_or_acceleration_does_not_break_other_chains(self):
        rows = [row(), row("b", tipMass=1e12), row("good") | {"tipBone": "end"}]
        warnings = []
        bind = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0]
        chain, = build_domain_chains(rows, {"a", "b", "good"}, "body",
                                     rest_world={"a": bind, "tip": bind}, warnings=warnings)
        self.assertEqual(chain["joints"][0]["bone"], "good")
        self.assertIn("零长度", warnings[0])
        self.assertIn("重力", warnings[1])

    def test_translation_only_joint_keeps_both_neighboring_swings(self):
        rows = [row(), row("base", "a", flags=BASE), row("tail", "base")]
        warnings = []
        chains = build_domain_chains(rows, {"tail"}, "body", warnings=warnings)
        self.assertEqual([[j["bone"] for j in c["joints"]] for c in chains],
                         [["a", "base"], ["tail", "tip"]])
        self.assertIn("base", warnings[0])
        self.assertEqual(len(set(c["name"] for c in chains)), 2)

    def test_each_outgoing_edge_matches_source_step_in_both_domains(self):
        rows = [row(), row("b", "a", yawStiffness=250., pitchStiffness=250.,
                          yawDamping=9., pitchDamping=9., angleLimit=.3)]
        for hz in (60, 120):
            body = compile_motion(rows, "body", hz)
            head = compile_motion(rows, "helmet", hz)
            for key in ("gravity", "stiffness", "damping", "local_bend"):
                self.assertEqual(body["chains"][0][key], head["chains"][0][key])
            for doc in (body, head):
                chain, = doc["chains"]
                self.assertFalse(chain["local_bend"])
                for joint, k, c, angle in zip(doc["joints"][1:], (100, 250), (7, 9), (.6, .3), strict=True):
                    e = math.exp(-chain["stiffness"] * joint["stiffness_scale"] / hz)
                    drag = chain["damping"] * joint["damping_scale"]
                    self.assertAlmostEqual(1-e, k/hz**2)
                    self.assertAlmostEqual(e*(1-drag), 1-c/hz)
                    self.assertAlmostEqual(joint["limit_angle"], angle)

    def test_ellipse_hinge_and_locked_axis_spring(self):
        p = dict(flags=FLEXIBLE | LENGTH | YAW | PITCH | ANGLE, minYaw=-.8, maxYaw=.8,
                 minPitch=-.2, maxPitch=.2, pitchStiffness=500.)
        doc = compile_motion([row(**p)], "body", 60)
        j = doc["joints"][1]
        self.assertEqual(j["limit_kind"], "SPHERICAL")
        self.assertEqual(tuple(j["limit_axis"]), (1, 0, 0))
        self.assertAlmostEqual(j["limit_angle"], .6)
        self.assertAlmostEqual(j["limit_angle2"], .2)
        doc = compile_motion([row(**(p | dict(minPitch=0, maxPitch=0)))], "helmet", 60)
        j = doc["joints"][1]
        self.assertEqual(j["limit_kind"], "HINGE")
        self.assertEqual(tuple(j["limit_axis"]), (0, 1, 0))
        self.assertAlmostEqual(1-math.exp(-doc["chains"][0]["stiffness"]/60), 100/3600)

    def test_rigid_has_only_authored_acceleration(self):
        chain, = build_domain_chains([row(flags=RIGID)], {"a"}, "body")
        self.assertEqual((chain["stiffness"], chain["damping"]), (0, 0))
        self.assertEqual(chain["gravity"], [0, 0, -.5])
        self.assertEqual(chain["joints"][1]["limit_kind"], "NONE")
        self.assertFalse(build_domain_chains([row(flags=BASE)], {"a"}, "body"))
        self.assertFalse(build_domain_chains([row()], set(), "body"))

    def test_missing_frame_and_partial_support_are_reported(self):
        warnings = []
        r = row(flags=FLEXIBLE | YAW | BASE, minYaw=-.1, maxYaw=.2, tipMass=0.)
        chain, = build_domain_chains([r], {"a"}, "helmet", warnings=warnings)
        self.assertEqual(chain["gravity"][2], 0.)
        self.assertEqual(chain["joints"][1]["limit_kind"], "CONE")
        self.assertAlmostEqual(chain["joints"][1]["limit_angle"], .1)
        for loss in ("底座", "伸缩", "不对称", "绑定轴"):
            self.assertIn(loss, warnings[0])

    def test_absent_and_null_source_jiggle_preserve_legacy_behavior(self):
        old = dict(bone="a", tipBone="tip", sourceStiffness=100, sourceDamping=4)
        for domain in ("body", "helmet"):
            before = build_domain_chains([old], {"a"}, domain)
            self.assertEqual(before, build_domain_chains([dict(old, sourceJiggle=None)], {"a"}, domain))
            self.assertEqual(before[0]["gravity"][2], -9.81)

    def test_broken_chains_do_not_fabricate_motion_or_disable_others(self):
        for bad in (None, dict(flags=FLEXIBLE, yawStiffness=math.nan)):
            rows = [row(), row("b", "a") | {"sourceJiggle": bad}, row("good") | {"tipBone": "end"}]
            warnings = []
            chain, = build_domain_chains(rows, {"b", "good"}, "body", warnings=warnings)
            self.assertEqual(chain["joints"][0]["bone"], "good")
            self.assertIn("已跳过", warnings[0])

    def test_long_chain_preserves_authored_rates_and_reports_unreachable_drag(self):
        rows = [row(str(i), str(i-1), pitchDamping=0., yawDamping=0.) for i in range(10)]
        warnings = []
        chain, = build_domain_chains(rows, {"9"}, "helmet", warnings=warnings)
        self.assertEqual(chain["damping"], 0.)
        self.assertAlmostEqual(1-math.exp(-chain["stiffness"]/60), 100/3600)
        self.assertIn("阻尼", warnings[0])
