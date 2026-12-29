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
    def test_stem_uses_verified_contact_without_adding_another_full_angle(self):
        from source_motion import support_contact_stems
        import copy
        for names in (list("abc"), ["无关", "8", "X"]):
            rows = [row(n, names[i-1] if i else None) | dict(headRoot=i==0,slenderRoot=i==0)
                    for i,n in enumerate(names)]
            rest = {n:[1,0,0,.13 if i else 0,0,1,0,0,0,0,1,-.25*max(0,i-1)]
                    for i,n in enumerate(["head", *names, "tip"])}
            rest[names[-1]][7] = .06
            base, = build_domain_chains(rows,set(names),"helmet",rest_world=rest)
            self.assertTrue(base["root_swing"])
            capsule = dict(kind="CAPSULE",bone="neck",bone_b="head",group_mask=16,collision_mask=8)
            base["joints"][1].update(override_collision_filter=True,group_mask=8,collision_mask=16)
            def fit(c=base, shape=capsule, weighted=set(names), src=rows):
                candidate = copy.deepcopy(c)
                changed = support_contact_stems({"colliders":[shape]}, [candidate], src, rest, weighted)
                if not changed:
                    self.assertEqual(candidate,c)
                return candidate
            adjusted = fit()
            self.assertFalse(adjusted["root_swing"])
            self.assertEqual(fit(adjusted),adjusted)
            self.assertEqual(["head",*names,"tip"],[j["bone"] for j in adjusted["joints"]])
            a,b,c,*others = adjusted["joints"]
            self.assertEqual(0,a["radius"])
            self.assertNotIn("override_collision_filter",b)
            self.assertEqual(16,c["collision_mask"])
            self.assertGreater(b["limit_angle"], c["limit_angle"])
            self.assertGreater(c["limit_angle"],0.)
            self.assertLessEqual(b["limit_angle"] + c["limit_angle"],base["joints"][1]["limit_angle"])
            self.assertEqual(others,base["joints"][2:])
            self.assertEqual(base,fit(shape=dict(capsule, bone_b="other")))
            self.assertEqual(base,fit(shape=dict(capsule, group_mask=32)))
            self.assertEqual(base,fit(shape=dict(capsule, collision_mask=4)))
            self.assertEqual(base,fit(shape={"kind":"CAPSULE","bone":"head"}))
            self.assertEqual(0,support_contact_stems({"colliders":[capsule,capsule.copy()]},
                                                      [copy.deepcopy(base)], rows, rest, set(names)))
            self.assertEqual(base,fit(weighted=set(names[1:])))
            self.assertEqual(base,fit(src=rows+[row("fork",names[0])]))
            self.assertEqual(base,fit(src=rows+[rows[0]]))
            hinge = copy.deepcopy(base)
            hinge["joints"][2].update(limit_kind="HINGE")
            self.assertEqual(hinge,fit(hinge))
            rest[names[-1]][7] = .35
            self.assertEqual(base,fit())

    def test_long_supported_strip_shifts_return_without_relaxing_limits(self):
        from chain_geometry import supported_response
        for names in (list("abcdefg"), list("7619834")):
            rows = [row(n, names[i-1] if i else None, angleLimit=.45) |
                    dict(headRoot=i == 0, slenderRoot=i == 0) for i, n in enumerate(names)]
            rest = {n: [1,0,0,0,0,1,0,0,0,0,1,-.18*i] for i,n in enumerate(["head", *names, "tip"])}
            def fit():
                r, = build_domain_chains(rows, set(names), "helmet", rest_world=rest)
                self.assertFalse(r["root_swing"])
                return [(j["stiffness_scale"]*r["stiffness"], j["limit_angle"]) for j in r["joints"][1:]]
            base = fit()
            springs, angles = zip(*base)
            self.assertTrue(all(a < b for a,b in zip(springs,springs[1:])))
            self.assertAlmostEqual((springs[0]+springs[-1])/2, supported_response([.18]*6)[0])
            for a,b,c in zip(springs,springs[1:],springs[2:]):
                self.assertAlmostEqual(1/a+1/c, 2/b)
            self.assertAlmostEqual(max(angles), .45)
            rest["tip"][11] -= 2.
            self.assertEqual(base, fit())
            rows[0]["sourceJiggle"].update(yawStiffness=600., pitchStiffness=600.)
            self.assertGreaterEqual(fit()[0][0], 10.)
            for r in rows:
                r["sourceJiggle"].update(angleLimit=1.5, yawStiffness=100., pitchStiffness=100.)
            self.assertEqual(1, len(set(v for v,a in fit())))
            for r in rows:
                r.update(refinedStrand=True)
                r["sourceJiggle"].update(angleLimit=.45)
            self.assertGreater(len(set(v for v,a in fit())), 1)
            for matrix in rest.values():
                matrix[11] *= .5
            self.assertEqual(1, len(set(v for v,a in fit())))

    def test_anchor_depends_on_continuous_weighted_hanging_span(self):
        for names in (list("abcd"), ["12", "3", "aaa", "f"]):
            rows = [row(n, names[i-1] if i else None) | dict(headRoot=i==0,slenderRoot=i==0)
                    for i,n in enumerate(names)]
            rest = {n:[1,0,0,0,0,1,0,0,0,0,1,-.23*i] for i,n in enumerate(["head", *names, "tip"])}
            def make(weighted=None):
                return build_domain_chains(rows,set(names) if weighted is None else weighted,
                                           "helmet",rest_world=rest)[0]
            self.assertFalse(make()["root_swing"])
            rows[0]["slenderRoot"]=False
            self.assertTrue(make()["root_swing"])
            rows[0]["slenderRoot"]=True
            rows[2]["irrelevant"] = "unchanged"
            self.assertEqual(make()["joints"][0]["bone"],"head")
            self.assertTrue(make({names[-1]})["root_swing"])
            self.assertTrue(make(set(names+["tip"]))["root_swing"])
            rows.append(row("sibling",names[0]))
            self.assertTrue(make()["root_swing"])
            rows.pop()
            rows[2]["sourceJiggle"].update(flags=FLEXIBLE|LENGTH|ANGLE|PITCH,minPitch=0.,maxPitch=0.)
            self.assertTrue(make()["root_swing"])
            rows[2]["sourceJiggle"]["flags"]=FLEXIBLE|LENGTH|ANGLE
            for v in rest.values():
                v[11]=-v[11]
            self.assertTrue(make()["root_swing"])

    def test_short_supported_strand_retains_source_pivot_and_does_not_count_rod(self):
        for names in (list("abc"), ["third", "first", "last"]):
            rows = [row(n, names[i-1] if i else None) | dict(headRoot=i==0,slenderRoot=i==0)
                    for i,n in enumerate(names)]
            for rod in (.36,1.25):
                rest = {n:[1,0,0,0,0,1,0,0,0,0,1,z] for n,z in
                        zip(["head", *names, "tip"],(0.,-.09,-.4,-.72,-.72-rod))}
                chain, = build_domain_chains(rows,set(names),"helmet",rest_world=rest)
                self.assertTrue(chain["root_swing"])
                self.assertEqual([j["bone"] for j in chain["joints"]], [*names,"tip"])
                self.assertGreater(chain["joints"][1]["stiffness_scale"],chain["joints"][2]["stiffness_scale"])
                for j in chain["joints"][1:]:
                    self.assertGreaterEqual(chain["stiffness"]*j["stiffness_scale"],4.)
                    self.assertGreaterEqual(chain["damping"]*j["damping_scale"],.299)

    def test_long_head_joints_keep_motion_with_one_sided_limits(self):
        for prefix in ("anonymous", "strand"):
            names = [prefix + str(i) for i in range(3)]
            rows = [row(n, names[i-1] if i else None, flags=FLEXIBLE | ANGLE | PITCH,
                        minPitch=0., maxPitch=1.) for i,n in enumerate(names)]
            rest = {n:[1,0,0,.3*i,0,1,0,0,0,0,1,0] for i,n in enumerate(names+["tip"])}
            def make():
                return build_domain_chains(rows, {names[-1]}, "body", rest_world=rest)[0]
            self.assertFalse(make()["local_bend"])
            rows[0]["headRoot"] = True
            chain = make()
            self.assertTrue(chain["local_bend"])
            self.assertAlmostEqual(chain["joints"][1]["limit_angle"], .3)
            self.assertEqual(chain["gravity"][2], 0.)
            rows[0]["sourceJiggle"]["maxPitch"] = 0.
            self.assertEqual(make()["joints"][1]["limit_angle"], 0.)
            rest.pop("tip")
            self.assertFalse(make()["local_bend"])

    def test_recovered_skin_has_one_fixed_head_and_progressive_caps(self):
        names = list("abcdefg")
        rows = [row(n, names[i-1] if i else None) | dict(refinedStrand=True, headRoot=(i == 0))
                for i,n in enumerate(names)]
        rest = {n:[1,0,0,0,0,1,0,0,0,0,1,.2*i] for i,n in enumerate(["head", *names, "tip"])}
        def make():
            return build_domain_chains(rows, {"g"}, "helmet", rest_world=rest)[0]
        chain = make()
        self.assertEqual([j["bone"] for j in chain["joints"]], ["head", *names, "tip"])
        self.assertFalse(chain["root_swing"])
        caps = [j["limit_angle"] for j in chain["joints"][1:]]
        self.assertEqual(caps, sorted(caps))
        self.assertLessEqual(max(caps), .6)
        rows[3]["refinedStrand"] = False
        self.assertTrue(make()["root_swing"])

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

    def test_one_sided_stops_swing_to_their_open_side(self):
        def dirs(j):
            r = j["reference_direction"]
            return math.atan2(r[0], r[2]), math.atan2(r[1], r[2])
        quarter = dict(flags=FLEXIBLE | LENGTH | YAW | PITCH | ANGLE, angleLimit=.3,
                       minYaw=-1.5, maxYaw=0., minPitch=0., maxPitch=1.5)
        for domain in ("body", "helmet"):
            doc = compile_motion([row(**quarter)], domain, 60)
            chain, j = doc["chains"][0], doc["joints"][1]
            y, z = dirs(j)
            self.assertLess(y, 0.)
            self.assertGreater(z, 0.)
            offset = math.acos(j["reference_direction"][2])
            # Bind stays strictly inside, and the far side stays in the cone.
            self.assertLess(offset, j["limit_angle"])
            self.assertLessEqual(offset + j["limit_angle"], .3 + 1e-6)
            self.assertGreater(j["limit_angle"], .1)
            self.assertAlmostEqual(1-math.exp(-chain["stiffness"]/60), 100/3600)
            self.assertGreater(chain["damping"], 0.)
        half = compile_motion([row(**quarter | dict(minYaw=-1.5, maxYaw=1.5))], "body", 60)["joints"][1]
        self.assertEqual(half["limit_kind"], "SPHERICAL")
        self.assertAlmostEqual(dirs(half)[0], 0.)
        self.assertGreater(half["limit_angle"], half["limit_angle2"])
        for closed, axis in ((dict(minYaw=0., maxYaw=0.), 0), (dict(minPitch=0., maxPitch=0.), 1)):
            hinge = compile_motion([row(**quarter | closed)], "body", 60)["joints"][1]
            self.assertEqual(hinge["limit_kind"], "HINGE")
            self.assertAlmostEqual(dirs(hinge)[axis], 0.)
            self.assertAlmostEqual(abs(hinge["limit_axis"][axis]), 1.)
        locked = row(**quarter | dict(minYaw=0., maxYaw=0., minPitch=0., maxPitch=0.))
        self.assertEqual(compile_motion([locked], "body", 60)["joints"][1]["limit_angle"], 0.)
        warnings = []
        rest = {n: [1,0,0,0,0,1,0,0,0,0,1,z] for n, z in (("a", 0.), ("tip", .1))}
        build_domain_chains([row(**quarter)], {"a"}, "body", rest_world=rest, warnings=warnings)
        self.assertNotIn("几乎不能动", "".join(warnings))
        unframed, = build_domain_chains([row(**quarter) | dict(sourceLeft=None)], {"a"}, "body", rest_world=rest)
        self.assertAlmostEqual(unframed["joints"][1]["limit_angle"], .1875)

    def test_motionless_check_flags_lost_motion_only(self):
        from package_model import motionless_chains
        chain, = build_domain_chains([row()], {"a"}, "body")
        rows = {"a": row()}
        self.assertEqual(motionless_chains([chain], rows, {}), [])
        chain["joints"][1]["limit_angle"] = 0.
        self.assertEqual(motionless_chains([chain], rows, {}), [chain["name"]])
        pinned = {"a": row(angleLimit=0.)}
        self.assertEqual(motionless_chains([chain], pinned, {}), [])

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
