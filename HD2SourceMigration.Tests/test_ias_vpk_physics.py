"""使用 Generator 和 AQ SDK 的模块路径运行 VPK 物理编译回归。"""
import math
import unittest

from ias_physics.format_v1 import build, parse
from package_model import build_domain_chains
from pmx_contacts import body_colliders, strip_links


class IasVpkPhysicsTests(unittest.TestCase):
    def test_pmx_collision_keeps_authored_pairs_and_ignores_rest_overlap(self):
        def chain(name):
            return {"name": name, "joints": [{"bone": name}, {"bone": name + "_tip", "radius": .005}]}

        def rest(x):
            return [1., 0., 0., x, 0., 1., 0., 0., 0., 0., 1., 0.]

        chains = [chain("near"), chain("far"), chain("excluded")]
        world = {"near_tip": rest(.02), "far_tip": rest(.2), "excluded_tip": rest(.2)}
        body = {"name": "body", "bone": "hips", "kind": "SPHERE", "radius": .1,
                "a": [0., 0., 0.], "b": [0., 0., 0.], "restA": [0., 0., 0.], "restB": [0., 0., 0.],
                "Group": 0, "Mask": 1 << 3}
        facts = {"colliders": [body], "filters": [
            {"bone": "near", "Group": 3, "Mask": 1},
            {"bone": "far", "Group": 3, "Mask": 1},
            {"bone": "excluded", "Group": 4, "Mask": 1},
        ]}
        collider, = body_colliders(facts, chains, world)
        self.assertNotIn("override_collision_filter", chains[0]["joints"][0])
        self.assertEqual([c["joints"][1]["collision_mask"] for c in chains],
                         [0, collider["group_mask"], 0])
        self.assertEqual(collider["collision_mask"], 1 << 3)

        # Both endpoints clear the sphere, but the IAS edge crosses it.
        world["far"] = rest(-.2)
        self.assertEqual(body_colliders(facts, chains, world), [])
        self.assertEqual(chains[1]["joints"][1]["collision_mask"], 0)

    def test_pmx_collision_prefers_nearby_shapes_over_full_body_group(self):
        def sphere(index, x):
            return {"name": f"body_{index}", "bone": "head", "kind": "SPHERE", "radius": .03,
                    "a": [x, 0., 0.], "b": [x, 0., 0.], "restA": [x, 0., 0.], "restB": [x, 0., 0.],
                    "Group": 0, "Mask": 1 << 3}

        root, tip = {"bone": "hair"}, {"bone": "tip", "radius": .005}
        chains = [{"name": "hair", "joints": [root, tip]}]
        shapes = [sphere(i, .1 + i * .02) for i in reversed(range(20))]
        facts = {"colliders": shapes, "filters": [{"bone": "hair", "Group": 3, "Mask": 1}]}
        world = {"tip": [1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1., 0.]}
        result = body_colliders(facts, chains, world)
        self.assertEqual({c["name"] for c in result}, {f"body_{i}" for i in range(12)})
        self.assertTrue(all(c["group_mask"] & tip["collision_mask"] for c in result))

        close = [sphere(i, .037) for i in range(20)]
        self.assertEqual(len(body_colliders(dict(facts, colliders=close), chains, world)), 20)

    def test_pmx_strip_requires_two_authored_links_between_aligned_levels(self):
        def chain(name, count):
            return {"name": name, "joints": [{"bone": f"{name}{i}"} for i in range(count)]}

        chains = [chain("a", 4), chain("b", 4), chain("c", 4), chain("d", 3)]
        facts = {"joints": [["b0", "a0"], ["a1", "b1"], ["a1", "b1"], ["a1", "c1"],
                            ["a2", "c3"], ["b0", "d0"], ["b1", "d1"]]}
        link, = strip_links(facts, chains)
        self.assertEqual((link["chain_a"], link["chain_b"], link["flags"]), ("a", "b", 1))

    def test_pmx_motion_uses_the_outgoing_edge_and_keeps_an_authored_lock(self):
        joint = {"mode": 2, "minimum": [0., 0., -.4], "maximum": [0., 0., .4],
                 "axes": [[1., 0., 0.], [0., 1., 0.], [0., 0., 1.]],
                 "angularSpring": [0., 0., 0.], "angularDamping": .6}
        row = {"bone": "hair", "tipBone": "tip", "sourceStiffness": 80,
               "sourceDamping": 10, "pmxJoint": joint}
        rest = {"hair": [1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1., 0.],
                "tip": [1., 0., 0., .1, 0., 1., 0., 0., 0., 0., 1., 0.]}
        chain = build_domain_chains([row], {"hair"}, "helmet", rest_world=rest)[0]
        driver, outgoing = chain["joints"]
        self.assertEqual(driver["limit_kind"], "NONE")
        self.assertEqual(outgoing["limit_kind"], "HINGE")
        self.assertAlmostEqual(abs(outgoing["limit_axis"][2]), 1.)
        self.assertAlmostEqual(outgoing["limit_angle"], .4)
        self.assertEqual(chain["stiffness"], 0.)
        self.assertTrue(chain["local_bend"])
        self.assertAlmostEqual(chain["damping"], 1. - .4 ** (1. / 60.))

        tuned = build_domain_chains([row], {"hair"}, "helmet", rest_world=rest,
                                    native_head_motion=True)[0]
        self.assertEqual(tuned, chain)

        rows = [dict(row, bone=f"hair{i}", tipBone=f"hair{i + 1}", parentInExtra=f"hair{i - 1}")
                for i in range(8)]
        long_rest = {f"hair{i}": [1., 0., 0., .1 * i, 0., 1., 0., 0., 0., 0., 1., 0.] for i in range(9)}
        long_chain, = build_domain_chains(rows, {"hair7"}, "helmet", rest_world=long_rest,
                                         native_head_motion=True)
        self.assertTrue(all(j["limit_kind"] == "HINGE" for j in long_chain["joints"][1:]))
        self.assertGreater(long_chain["stiffness"], chain["stiffness"])
        self.assertGreater(long_chain["damping"], chain["damping"])
        self.assertEqual(long_chain["gravity"][2], -3.)

    def test_pmx_skirt_damping_follows_bind_length_and_solver_step(self):
        joint = {"mode": 1, "minimum": [0., 0., -.4], "maximum": [0., 0., .4],
                 "axes": [[1., 0., 0.], [0., 1., 0.], [0., 0., 1.]],
                 "angularSpring": [0., 0., 22.], "angularDamping": .6}

        def chain(name, length, domain="body", fixed_dt=1 / 60):
            row = {"bone": name, "tipBone": "tip", "sourceStiffness": 80,
                   "sourceDamping": 10, "pmxJoint": joint}
            rest = {name: [1., 0., 0., 0., 0., 1., 0., 0., 0., 0., 1., 0.],
                    "tip": [1., 0., 0., length, 0., 1., 0., 0., 0., 0., 1., 0.]}
            result, = build_domain_chains([row], {name}, domain, fixed_dt=fixed_dt, rest_world=rest)
            return result

        baseline = chain("coat", 1.04)
        skirt = chain("pmx_abcd_12_Skirt_00", 1.04)
        self.assertAlmostEqual(skirt["damping"], .29)
        self.assertAlmostEqual(chain("裙摆", .46)["damping"], .20)
        self.assertAlmostEqual(chain("ｽｶｰﾄ", .46, fixed_dt=1 / 120)["damping"], 1 - math.sqrt(.8))
        self.assertEqual(chain("Skirt_00", 1.04, "helmet")["damping"], baseline["damping"])
        self.assertEqual(skirt["stiffness"], baseline["stiffness"])
        self.assertEqual(skirt["gravity"], baseline["gravity"])
        self.assertEqual(skirt["root_swing"], baseline["root_swing"])
        self.assertEqual(skirt["joints"][1], baseline["joints"][1])

    def test_helmet_preserves_source_damping_per_second_at_solver_step(self):
        row = {"bone": "hair", "tipBone": "tip", "sourceStiffness": 100,
               "sourceDamping": 10, "sourceAngularDamping": 7, "angleLimitRad": 0.8}
        for step in (1 / 60, 1 / 120):
            with self.subTest(step=step):
                options = {} if step == 1 / 60 else {"fixed_dt": step}
                chains = build_domain_chains([row], {"hair"}, "helmet", **options)
                bones = [
                    {"name": "head", "parent_slot": -1, "palette_slot": 0, "rest_head": [0, 0, 0]},
                    {"name": "hair", "parent_slot": 0, "palette_slot": 1, "rest_head": [0, 0, 0.1]},
                    {"name": "tip", "parent_slot": 1, "palette_slot": 2, "rest_head": [0, 0, 0.2]},
                ]
                blob, _ = build({"unit_id": "0000000000000001", "palette_slots": 3,
                                 "fixed_dt": step, "bones": bones, "chains": chains})
                compiled = parse(blob)
                self.assertEqual([j["bone"] for j in compiled["joints"]], ["hair", "tip"])
                damping = compiled["chains"][0]["damping"]
                self.assertAlmostEqual(-math.log1p(-damping) / compiled["fixed_dt"], 7, places=5)

    def test_helmet_zero_damping_and_body_existing_mapping(self):
        row = {"bone": "hair", "tipBone": "tip", "sourceStiffness": 100,
               "sourceDamping": 0, "sourceAngularDamping": 0}
        self.assertEqual(build_domain_chains([row], {"hair"}, "helmet")[0]["damping"], 0)
        self.assertEqual(build_domain_chains([row], {"hair"}, "body")[0]["damping"], 0.15)
        row["sourceAngularDamping"] = None
        self.assertNotIn("damping", build_domain_chains([row], {"hair"}, "helmet")[0])
