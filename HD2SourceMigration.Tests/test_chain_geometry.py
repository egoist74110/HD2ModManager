import math
import unittest

from chain_geometry import active_paths, bound_curvature, edge_lengths, local_response, supported_response, supported_slope
from test_ias_source_motion import row
from package_model import build_domain_chains
from pmx_contacts import GROUND_BIT, body_colliders, close_gaps, cloth_links, ground_plane, share_bits
from physics_preview import _turn, driven_poses
from pmx_swing import HAIR_BEND, THIGH_HOLD, WAIST_HOLD, accessory_drag, apply_firmness, follow_thighs, panel_swing, free_strands, quaternion, steady_cloth, steady_sleeves


def transform(x, y=0.):
    return [1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, 0]


class ChainGeometryTests(unittest.TestCase):
    def test_firmness_moves_every_setting_the_same_way_and_leaves_the_default_alone(self):
        def tuned(value):
            chain = {"stiffness": 4., "damping": .2, "joints": [{"bone": "root"}, {"bone": "a", "limit_angle": .4}]}
            apply_firmness(chain, {"root": {} if value is None else {"firmness": value}})
            return chain["stiffness"], chain["damping"], chain["joints"][1]["limit_angle"]

        plain = tuned(None)
        self.assertEqual(plain, (4., .2, .4))
        self.assertEqual(tuned(1.), plain)
        soft, stiff = tuned(.5), tuned(2.)
        self.assertTrue(soft[0] < plain[0] < stiff[0])
        self.assertTrue(soft[1] < plain[1] < stiff[1])
        self.assertTrue(soft[2] > plain[2] > stiff[2])

    def test_panel_rejects_invalid_neighbours_without_partially_changing_a_chain(self):
        names = list("abcde")
        rows = {n: dict(panelNeighbours=[n+"L",n+"R"]) for n in names[:-1]}
        rest = {n: transform(i) for i,n in enumerate(names)}
        for i,n in enumerate(names[:-1]):
            rest[n+"L"] = transform(i,-.2)
            rest[n+"R"] = transform(i,.2)
        rest["coincident"] = rest["d"]
        for pair in [["dL","dL"], ["d","dR"], ["dL","coincident"], ["absent","dR"]]:
            rows["d"]["panelNeighbours"] = pair
            limit = dict(reference_direction=(1.,0.,0.), limit_angle=.6, limit_angle2=.6)
            limits = [dict(limit) for _ in range(4)]
            panel_swing(names,rows,rest,[1.]*4,limits)
            self.assertEqual(limits,[limit]*4)
        panel_swing([],{}, {},[],[])
        panel_swing(names,rows,rest,[1.]*4,limits[:-1])
        self.assertEqual(limits,[limit]*4)

    def test_confirmed_panel_uses_the_visible_width_only_along_the_row(self):
        def fit(scale, lever, gap=False, ellipse=False, reversed_order=False):
            names = [str(i) for i in range(5)]
            rest = {name: transform(scale * i) for i, name in enumerate(names)}
            rest[names[-1]] = transform(scale * (3 + lever))
            rows = {}
            for n in names[:-1]:
                rest['l'+n] = transform(scale * int(n), -.4 * scale)
                rest['r'+n] = transform(scale * int(n), .2 * scale)
                rows[n] = dict(panelNeighbours=['l'+n, 'r'+n][::-1 if reversed_order else 1])
            if gap:
                del rows['2']['panelNeighbours']
            limits = [dict(reference_direction=(1.,0.,0.), limit_angle=.55,
                           limit_angle2=.22 if ellipse and i == 2 else .54) for i in range(4)]
            panel_swing(names, rows, rest, [scale]*3 + [lever*scale], limits)
            return limits

        for joints in (fit(1, 1), fit(.2, 150), fit(4, .2, reversed_order=True)):
            for j in joints:
                self.assertAlmostEqual(.54, j['limit_angle'])
                self.assertAlmostEqual(math.atan2(.15, 3), j['limit_angle2'])
                self.assertAlmostEqual(1., abs(j['limit_axis'][2]))
        for joints in (fit(1, 1, gap=True), fit(1, 1, ellipse=True)):
            for j in joints:
                self.assertNotIn('limit_axis', j)
                self.assertEqual(.55, j['limit_angle'])

    def test_forked_head_strips_share_a_restoring_time_scale_without_erasing_source_limits(self):
        def fit(prefix, domain="helmet", dt=1/60., spring=0., angle=.1, short=False,
                pinned=False, head=False, automatic=True, fork=True, stiff_leaf=False):
            joint = dict(mode=1, minimum=[-angle]*3, maximum=[angle]*3,
                         axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]],angularSpring=[0.,0.,spring],angularDamping=.93)
            rows = []
            rest = {}
            step = .06 if short else .16
            for i,(parent,x,y) in enumerate([(-1,0,0),(0,1,0),(1,2,0),(2,3,0),(1,1,1),(4,1,2)]):
                name = prefix+str(i)
                j = joint
                if i == 1 and pinned:
                    j = dict(joint,minimum=[0.]*3,maximum=[0.]*3)
                if i == 4 and stiff_leaf:
                    j = dict(joint,angularSpring=[0.,0.,30.])
                rows.append(dict(bone=name,tipBone=name+"t",parentInExtra=prefix+str(parent),
                                 sourceStiffness=0.,sourceDamping=0.,pmxJoint=j,headRoot=head and i==0))
                rest[name] = transform(x*step,y*step)
                rest[name+"t"] = transform((x+1)*step,y*step)
            return build_domain_chains(rows, {r["bone"] for r in rows[:6 if fork else 4]},
                                       domain, dt, rest, native_head_motion=automatic)
        for label in ("A", "匿名结构"):
            a,b = fit(label)
            self.assertEqual([0.,0.],[c["gravity"][2] for c in (a,b)])
            self.assertAlmostEqual(1/.48,a["stiffness"])
            self.assertEqual(a["stiffness"], b["stiffness"])
            self.assertEqual(a["damping"], b["damping"])
            self.assertGreater(a["damping"], .15)
            self.assertAlmostEqual(.1,b["joints"][1]["limit_angle"])
            self.assertAlmostEqual(1-a["damping"], (1-fit(label,dt=1/120)[0]["damping"])**2)
        self.assertEqual(0., fit("u",domain="body",head=True)[0]["gravity"][2])
        for kw in (dict(domain="body"),dict(spring=4.),dict(short=True),dict(pinned=True),
                   dict(fork=False),dict(automatic=False),dict(stiff_leaf=True)):
            self.assertTrue(all(c["gravity"][2] < 0. for c in fit("x",**kw)))

    def test_wide_lateral_attachment_needs_a_real_reach_and_weak_authored_damping(self):
        def fitted(delta=.18, height=0, lever=1., damping=.4, small=.4, auto=True, head=False, skirt=False):
            joint = dict(mode=1, minimum=[0.,-small,-.5], maximum=[0.,small,.5],
                         axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]],
                         angularSpring=[0.,0.,14.],angularDamping=damping)
            rows = [dict(bone=str(i), tipBone=str(i+1), parentInExtra=str(i-1), isSkirt=skirt,
                         sourceStiffness=0.,sourceDamping=0.,pmxJoint=joint,headRoot=head) for i in range(5)]
            rest = {str(i):transform(i*delta) for i in range(6)}
            for i in range(6):
                rest[str(i)][11] = -height*i
            rest["5"][3] = rest["4"][3]+lever
            return build_domain_chains(rows, {"4"}, "body", 1/60, rest, native_head_motion=auto)[0]
        for sign in (1,-1):
            result = fitted(delta=.18*sign)
            self.assertFalse(result["local_bend"])
            self.assertAlmostEqual(result["gravity"][2], -9.81)
            self.assertAlmostEqual(result["stiffness"], 1.4)
            angles = [j["limit_angle"] for j in result["joints"][1:]]
            self.assertAlmostEqual(.5, angles[0])
            self.assertAlmostEqual(math.radians(60), angles[-1])
        # A sash hanging straight down is cloth as well.
        self.assertFalse(fitted(.01,.2)["local_bend"])
        for r in [fitted(.02,lever=4.), fitted(damping=1.), fitted(small=0.),
                  fitted(auto=False),fitted(head=True),fitted(skirt=True)]:
            self.assertTrue(r["local_bend"])

    def test_serial_damping_accounts_for_short_spans_and_does_not_unlock_hinges(self):
        def fitted(width, n=4, last=.01, kind="SPHERICAL", angle=.4, small=.35, spring=.3):
            limits = [dict(limit_kind=kind, limit_angle=angle, limit_angle2=small) for _ in range(n)]
            return accessory_drag([width]*(n-1)+[last], limits, [spring]*n, -9.81)
        self.assertEqual(fitted(.10), fitted(.10,last=1.2))
        self.assertGreater(fitted(.05), fitted(.10))
        self.assertGreater(fitted(.23,spring=1.5), fitted(.23))
        self.assertLessEqual(fitted(.0001), .35)
        self.assertEqual(fitted(.05,n=2,angle=1.), 0.)
        self.assertEqual(fitted(.05,angle=.2), 0.)
        self.assertEqual(fitted(.05,kind="HINGE"), 0.)
        self.assertEqual(fitted(.05,small=.0001), 0.)

    def test_panel_fit_requires_a_confirmed_grid_without_an_authored_spring(self):
        def panel(count, complete=True, spring=0., half=.5, auto=True, dt=1/60., short_axis=.30):
            joint = dict(mode=1, minimum=[0.,-short_axis,-half], maximum=[0.,short_axis,half],
                         axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]],
                         angularSpring=[0.,0.,spring],angularDamping=.5)
            rows = [dict(bone=str(i), tipBone=str(i+1), parentInExtra=str(i-1),
                         sourceStiffness=0.,sourceDamping=0.,pmxJoint=joint,
                         isSkirt=complete or i != 1) for i in range(count)]
            rest = {str(i): transform(i*.08) for i in range(count+1)}
            chain, = build_domain_chains(rows, {str(count-1)}, "body", dt, rest, native_head_motion=auto)
            return chain
        for n in [5, 11]:
            result = panel(n)
            self.assertFalse(result["local_bend"])
            self.assertGreater(result["stiffness"], 0.)
            self.assertAlmostEqual(result["damping"], 1.-(1.-panel(n,dt=1/120.)["damping"])**2)
            self.assertEqual(-9.81,result["gravity"][2])
            for j in result["joints"][1:]:
                self.assertEqual("SPHERICAL", j["limit_kind"])
                self.assertAlmostEqual(j["limit_angle"],.5)
                self.assertAlmostEqual(j["limit_angle2"],.30)
        for normal in [panel(3), panel(8, complete=False), panel(8, spring=1.), panel(8, auto=False),
                       panel(8, short_axis=0.), panel(8, half=.1, short_axis=.1)]:
            self.assertTrue(normal["local_bend"])

    def test_long_hinges_follow_animated_frames_preserving_axes_stops_and_authored_floors(self):
        def chain(length, prefix="s", step=1/60., half=.2, width=.1, lever=.1,
                  spring=0., head=True, elliptical=False, locked=None):
            data = dict(mode=1, minimum=[0.,0.,-half], maximum=[0.,0.,half],
                        axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]],
                        angularSpring=[0.,0.,spring], angularDamping=.3)
            names = [prefix+str(i) for i in range(length+1)]
            rows = [dict(bone=n, tipBone=names[i+1], parentInExtra=names[i-1] if i else None,
                         sourceStiffness=0, sourceDamping=0, pmxJoint=data, headRoot=head)
                    for i,n in enumerate(names[:-1])]
            if elliptical:
                rows[0]["pmxJoint"] = dict(data, minimum=[0.,-.1,-half], maximum=[0.,.1,half])
            if locked is not None:
                rows[locked]["pmxJoint"] = dict(data, minimum=[0.,0.,0.], maximum=[0.,0.,0.])
            rest = {name: transform(i*width) for i,name in enumerate(names)}
            rest[names[-1]] = transform((length-1)*width+lever)
            result, = build_domain_chains(rows, {names[-2]}, "body", step, rest, native_head_motion=True)
            return result
        for prefix, count in [("h.", 8),("別名",17)]:
            result = chain(count, prefix)
            self.assertFalse(result["local_bend"])
            for i, target in enumerate(result["joints"][1:], 1):
                self.assertEqual("HINGE", target["limit_kind"])
                # The stops of the hinges above add up, as they do in MMD.
                self.assertAlmostEqual(min(HAIR_BEND, .2 * i), target["limit_angle"])
                self.assertAlmostEqual(1., abs(target["limit_axis"][2]))
                self.assertEqual("EXPLICIT_LOCAL", target["reference_mode"])
            self.assertAlmostEqual(result["stiffness"], chain(count, lever=10.)["stiffness"])
            self.assertGreater(result["stiffness"], chain(count, width=.2)["stiffness"])
            self.assertAlmostEqual(result["damping"], 1.-(1.-chain(count, step=1/120.)["damping"])**2)
        self.assertAlmostEqual(12., chain(10,spring=120.)["stiffness"])
        for locked in (0, 4):
            pinned = chain(12, locked=locked)
            self.assertFalse(pinned["local_bend"])
            self.assertEqual("SPHERICAL", pinned["joints"][locked+1]["limit_kind"])
            self.assertAlmostEqual(.0001, pinned["joints"][locked+1]["limit_angle"])
        self.assertTrue(chain(7, locked=0)["local_bend"])
        self.assertTrue(chain(12, locked=1, elliptical=True)["local_bend"])
        for original in [chain(6), chain(12, head=False), chain(14, elliptical=True)]:
            self.assertTrue(original["local_bend"])

    def test_flat_pmx_strip_hangs_like_other_long_hair(self):
        def chain(count=8, spacing=.08, lever=.05, half=.32, step=1/60., spring=0., locks=0,
                  head=True, prefix="strand"):
            names = [prefix+str(i) for i in range(count+1)]
            rows = []
            for i, name in enumerate(names[:-1]):
                angles = [0., 0., 0.] if i < locks else [0., half*.25, half]
                joint = dict(mode=1, minimum=[-x for x in angles], maximum=angles,
                             axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]],
                             angularSpring=[0.,spring if i == 1 else 0.,0.], angularDamping=.1)
                rows.append(dict(bone=name, tipBone=names[i+1], parentInExtra=names[i-1] if i else None,
                                 sourceStiffness=0, sourceDamping=0, pmxJoint=joint, headRoot=head))
            rest = {n:transform(i*spacing) for i,n in enumerate(names)}
            rest[names[-1]] = transform((count-1)*spacing+lever)
            result, = build_domain_chains(rows, {names[-2]}, "body", step, rest, native_head_motion=True)
            return result

        output = chain()
        self.assertFalse(output["local_bend"])
        self.assertEqual(-3., output["gravity"][2])
        angles = [j["limit_angle"] for j in output["joints"][1:]]
        self.assertAlmostEqual(.32, angles[0])
        self.assertAlmostEqual(.64, angles[1])
        self.assertAlmostEqual(math.radians(40), angles[-1])
        self.assertAlmostEqual(2., output["stiffness"])
        self.assertAlmostEqual(output["damping"], 1.-(1.-chain(step=1/120.)["damping"])**2)
        self.assertAlmostEqual(27., chain(spring=270.)["stiffness"])
        # A locked attachment stays put. A strip that is mostly locked sways as a whole.
        self.assertAlmostEqual(.0001, chain(locks=1)["joints"][1]["limit_angle"])
        mostly = [j["limit_angle"] for j in chain(count=12, locks=8)["joints"][1:]]
        self.assertGreater(mostly[0], .05)
        self.assertEqual(mostly, sorted(mostly))
        # Body-only horizontal attachments have their own reference-frame
        # rule for reach >= .35 m. Keep this one below that threshold.
        for other in (chain(count=6), chain(head=False, spacing=.04)):
            self.assertTrue(other["local_bend"])

    def test_long_hair_hangs_softly_and_adds_up_its_authored_bends(self):
        def chain(half=.05, count=9, spring=0., prefix="h"):
            joint = dict(mode=1, minimum=[-half]*3, maximum=[half]*3,
                         axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]], angularSpring=[spring]*3, angularDamping=.1)
            names = [prefix+str(i) for i in range(count+1)]
            rows = [dict(bone=n, tipBone=names[i+1], parentInExtra=names[i-1] if i else None, sourceStiffness=0,
                         sourceDamping=0, pmxJoint=joint, headRoot=True) for i, n in enumerate(names[:-1])]
            rest = {n: transform(i*.05) for i, n in enumerate(names)}
            result, = build_domain_chains(rows, {names[-2]}, "body", 1/60, rest, native_head_motion=True)
            return result
        output = chain()
        # Local limits turn with every parent and shake; animated ones trail.
        self.assertFalse(output["local_bend"])
        self.assertEqual(2., output["stiffness"])
        self.assertLess(output["gravity"][2], 0.)
        self.assertLess(output["damping"], .2)
        angles = [j["limit_angle"] for j in output["joints"][1:]]
        self.assertAlmostEqual(.05, angles[0])
        self.assertAlmostEqual(.45, angles[-1])
        self.assertAlmostEqual(math.radians(40.), max(j["limit_angle"] for j in chain(half=.3)["joints"]
                                                      if "limit_angle" in j))
        self.assertEqual(output["stiffness"], chain(prefix="任意")["stiffness"])
        self.assertAlmostEqual(20., chain(spring=200.)["stiffness"])

    def test_very_long_hair_is_pulled_back_less_than_short_hair(self):
        def chain(spacing, spring=0., down=1., air=.1):
            joint = dict(mode=1, minimum=[-.1]*3, maximum=[.1]*3,
                         axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]], angularSpring=[spring]*3, angularDamping=air)
            names = [str(i) for i in range(13)]
            rows = [dict(bone=n, tipBone=names[i+1], parentInExtra=names[i-1] if i else None, sourceStiffness=0,
                         sourceDamping=0, pmxJoint=joint, headRoot=True) for i, n in enumerate(names[:-1])]
            rest = {n: transform(.6*i*spacing) for i, n in enumerate(names)}
            for i, n in enumerate(names):
                rest[n][11] = -.8*i*spacing*down
            result, = build_domain_chains(rows, {"11"}, "body", 1/60, rest, native_head_motion=True)
            free_strands([result], [dict(name=n, parent=names[i-1] if i else None) for i, n in enumerate(names)], rest, 1/60)
            return result
        short, normal, long = (chain(v) for v in (.02, .05, .1))
        self.assertEqual((2., 2.), (short["stiffness"], normal["stiffness"]))
        self.assertAlmostEqual(2 * (.6/1.1)**4, long["stiffness"])
        self.assertAlmostEqual(.1, chain(1.)["stiffness"])
        self.assertEqual(normal["damping"], long["damping"])
        self.assertAlmostEqual(.15, chain(1., air=1.)["damping"])
        self.assertGreater(chain(.05, air=1.)["damping"], .2)
        # Its weight replaces the pull, although it is styled at an angle.
        self.assertLess(long["gravity"][2], normal["gravity"][2])
        self.assertAlmostEqual(-9.81, chain(1.)["gravity"][2])
        self.assertAlmostEqual(20., chain(.1, spring=200.)["stiffness"])
        self.assertEqual(2., chain(.1, down=-1.)["stiffness"])

    def test_short_pendants_stay_slower_than_the_steps(self):
        def chain(length, skirt=False, spring=0.):
            joint = dict(mode=1, minimum=[-.4]*3, maximum=[.4]*3,
                         axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]], angularSpring=[spring]*3, angularDamping=.1)
            data = dict(bone="p", tipBone="t", parentInExtra=None, sourceStiffness=0, sourceDamping=0,
                        pmxJoint=joint, isSkirt=skirt)
            result, = build_domain_chains([data], {"p"}, "body", 1/60, {"p": transform(0.), "t": transform(length)},
                                          native_head_motion=True)
            return result
        short = chain(.05)
        self.assertAlmostEqual(-(2*math.pi*1.4)**2*.05, short["gravity"][2])
        self.assertAlmostEqual(.35, short["damping"])
        self.assertEqual((12., False), (short["stiffness"], short["local_bend"]))
        self.assertEqual(-9.81, chain(.3)["gravity"][2])
        for other in (chain(.05, skirt=True), chain(.05, spring=30.)):
            self.assertEqual(-9.81, other["gravity"][2])

    def test_hanging_cloth_ignores_the_sway_of_the_hips_but_follows_a_fall(self):
        from hd2_system import clothing_pose
        def about(axis, degrees):
            half = math.radians(degrees)/2
            return [*(math.sin(half)*(i == axis) for i in range(3)), math.cos(half)]
        def matrix(q, at):
            columns = [_turn(_turn(q, [*(float(i == c) for i in range(3)), 0.]), [-q[0], -q[1], -q[2], q[3]])
                       for c in range(3)]
            return [v for r in range(3) for v in (columns[0][r], columns[1][r], columns[2][r], at[r])]
        names = ["root", "hips", "skirt", "hem"]
        parents = {"hips": "root", "skirt": "hips", "hem": "skirt"}
        turns = [about(0, 0), about(1, -90), _turn(about(2, 35), about(0, 170)), about(1, 20)]
        points = [(0,0,0), (0,.1,1.2), (.2,.1,1.), (.3,.4,.1)]
        rest = {n: matrix(q, p) for n,q,p in zip(names, turns, points)}
        for q in turns:
            w,x,y,z = quaternion([matrix(q, (0,0,0))[r:r+3] for r in (0,4,8)])
            self.assertAlmostEqual(1, abs(sum(a*b for a,b in zip(q, (x,y,z,w)))))
        rest.update(l_thigh=transform(.1), r_thigh=transform(-.1))
        bones = [dict(name=n, parent=parents.get(n)) for n in names]
        chain = dict(cloth=True, root_swing=True, joints=[dict(bone="skirt"), dict(bone="hem")])
        def build(chain=chain, trunk=("root", "hips"), available=(set(names),)):
            return steady_cloth([chain], bones, rest, set(trunk), available)
        (rule,), skipped = build()
        self.assertEqual([], skipped)
        self.assertEqual(("skirt", "hips", "root"), (rule["target"], rule["source"], rule["reference"]))
        clothing_pose.validate_author(dict(shared_bones=bones, chains=[chain], clothing_pose=dict(
            schema=clothing_pose.CAPABILITY_V2, rules=[rule])))
        self.assertEqual(([], []), build({**chain, "cloth": False}))
        self.assertEqual(([], []), build(trunk=("root",)))
        self.assertEqual(([], ["skirt"]), build(available=({"hips", "skirt", "hem"},)))

        w,*xyz = rule["neutral"]
        lua = dict(mode=0, influence=1., target=3, inputs={1: {1: 2, 2: 1, 3: dict(enumerate([*xyz, w], 1))}},
                   axes={i: {1: 1, 2: 1, 3: i, 4: {k: dict(enumerate([x, *out], 1)) for k,(x,out) in
                             enumerate(axis["points"], 1)}, 5: 0} for i,axis in enumerate(rule["axes"], 1)})
        definition = dict(rules={1: lua}, localBones={1: {1: 3, 2: 2, 5: 1}, 2: {1: 4, 2: 3, 5: False}})
        base = [[*p, *q] for p,q in zip(points, turns)]
        def play(turn):
            rows = [base[0]]
            for p,q in zip(points[1:], turns[1:]):
                arm = [p[i]-points[1][i] for i in range(3)]
                moved = _turn(_turn(turn, [*arm, 0.]), [-turn[0], -turn[1], -turn[2], turn[3]])
                rows.append([*(points[1][i]+moved[i] for i in range(3)), *_turn(turn, q)])
            return rows, driven_poses(definition, [rows])[0]
        def off(rows):
            return 2*math.degrees(math.acos(min(1, abs(sum(a*b for a,b in zip(rows[2][3:], turns[2]))))))
        for axis in (1, 2):
            rows, out = play(about(axis, 14))
            self.assertAlmostEqual(0, math.dist(rows[2][:3], out[2][:3]))
            self.assertLess(off(out), 1)
            # The hem keeps its place below the waist instead of sweeping.
            self.assertLess(math.dist([out[3][i]-out[2][i] for i in range(3)],
                                      [points[3][i]-points[2][i] for i in range(3)]), .02)
        self.assertLess(off(play(_turn(about(2, 9), about(1, -6)))[1]), 2)
        # The waistband keeps leaning with the body while the sway is removed.
        self.assertAlmostEqual(10, off(play(about(0, 10))[1]), places=4)
        rows, out = play(about(2, 120))
        self.assertAlmostEqual(0, math.dist(rows[3][:3], out[3][:3]))

    def test_strip_of_pmx_locks_yields_progressively_but_single_locks_hold(self):
        def chain(count=8, spacing=.06, spring=0., free=(), mobile=.3, auto=True, warnings=None):
            names = ["n"+str(i) for i in range(count+1)]
            def joint(i):
                a = mobile if i in free else 0.
                return dict(mode=2, minimum=[0.,-a,-a], maximum=[0.,a,a], axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]],
                            angularSpring=[spring]*3, angularDamping=.99)
            rows = [dict(bone=n, tipBone=names[i+1], parentInExtra=names[i-1] if i else None,
                         sourceStiffness=0, sourceDamping=0, pmxJoint=joint(i)) for i,n in enumerate(names[:-1])]
            rest = {n:transform(i*spacing) for i,n in enumerate(names)}
            return build_domain_chains(rows, {names[-2]}, "body", 1/60, rest, native_head_motion=auto,
                                       warnings=warnings)[0]

        for count in (3, 8, 14):
            notes = []
            result = chain(count, warnings=notes)
            angles = [j["limit_angle"] for j in result["joints"][1:]]
            self.assertEqual(angles, sorted(angles))
            self.assertAlmostEqual(math.radians(36.)/count, angles[0])
            self.assertAlmostEqual(math.radians(36.), angles[-1])
            self.assertFalse(result["local_bend"])
            self.assertEqual(0., result["gravity"][2])
            self.assertGreaterEqual(result["stiffness"], 4.)
            self.assertEqual([], notes)
        # Free attachments contribute their own range once, within the same total.
        mixed = [j["limit_angle"] for j in chain(12, free=(0,1))["joints"][1:]]
        self.assertAlmostEqual(.3, mixed[0])
        self.assertAlmostEqual(.6, mixed[1])
        self.assertLessEqual(max(mixed), math.radians(36.)+1e-9)
        # A degree per joint is a lock as well. In MMD only the slack moves such hair.
        nearly = [j["limit_angle"] for j in chain(5, free=range(5), mobile=.02)["joints"][1:]]
        self.assertAlmostEqual(math.radians(36.), nearly[-1])
        self.assertAlmostEqual(math.radians(36.), chain(2)["joints"][-1]["limit_angle"])
        for held in (chain(1), chain(2, spacing=.03), chain(8, spring=1e5), chain(8, auto=False)):
            self.assertTrue(all(j["limit_angle"] <= .0001 for j in held["joints"][1:]))
        self.assertAlmostEqual(.0001, chain(8, free=range(1,8))["joints"][1]["limit_angle"])
        notes = []
        chain(2, warnings=notes)
        self.assertEqual([], notes)
        chain(8, auto=False, warnings=notes)
        self.assertIn("几乎不能动", notes[0])

    @staticmethod
    def sheet(columns=5, links=5, hem=0., missing=()):
        """Hanging cloth columns below a locked, unweighted ornament."""
        locked = dict(mode=1, minimum=[0.]*3, maximum=[0.]*3, axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]],
                      angularSpring=[0.]*3, angularDamping=.99)
        def at(x, z): return [1,0,0,x, 0,1,0,0., 0,0,1,z]
        common = dict(sourceStiffness=0, sourceDamping=0, pmxJoint=locked)
        rest = {"o": at(0,2.), "o_tip": at(0,1.9)}
        rows = [dict(common, bone="o", parentInExtra=None, tipBone="o_tip")]
        weighted = set()
        laterals = []
        for c in range(columns):
            for i in range(links + 1):
                rest[f"c{c}_{i}"] = at(.1*c, hem + .3*(links-i))
            for i in range(links):
                rows.append(dict(common, bone=f"c{c}_{i}", parentInExtra=f"c{c}_{i-1}" if i else "o",
                                 tipBone=f"c{c}_{links}", cloth=True))
                weighted.add(f"c{c}_{i}")
                if c and (c-1, c) not in missing:
                    laterals.append((f"c{c-1}_{i}", f"c{c}_{i}"))
        chains = build_domain_chains(rows, weighted, "body", 1/60, rest, native_head_motion=True)
        return chains, rest, dict(laterals=laterals)

    def test_cloth_hangs_under_gravity_and_never_continues_an_ornament(self):
        chains, _, _ = self.sheet()
        # The ornament has no vertices, but it carries the cloth and is still solved.
        self.assertEqual([["o","o_tip"]], [[j["bone"] for j in c["joints"]] for c in chains if not c.get("cloth")])
        cloth = [c for c in chains if c.get("cloth")]
        self.assertEqual(5, len(cloth))
        for chain in cloth:
            self.assertEqual(-9.81, chain["gravity"][2])
            limits = [j["limit_angle"] for j in chain["joints"][1:]]
            self.assertEqual(limits, sorted(limits))
            self.assertGreater(limits[-1], math.radians(60))

    def test_cloth_columns_hold_their_neighbours_but_not_across_a_slit(self):
        chains, _, facts = self.sheet(missing={(1,2)})
        column = {c["name"]: int(c["joints"][0]["bone"][1]) for c in chains if c.get("cloth")}
        links = cloth_links(facts, chains)
        self.assertEqual({(0,1),(2,3),(3,4),(2,4)},
                         {tuple(sorted((column[l["chain_a"]], column[l["chain_b"]]))) for l in links})

    def test_a_leg_cannot_slip_between_cloth_columns(self):
        chains, rest, facts = self.sheet(missing={(1,2)})
        points = [[rest[j["bone"]][k] for k in (3,7,11)] for c in chains if c["joints"][0]["bone"] == "c0_0" for j in c["joints"]]
        other = [[rest[j["bone"]][k] for k in (3,7,11)] for c in chains if c["joints"][0]["bone"] == "c1_0" for j in c["joints"]]
        gap = math.dist(points[2], other[2])
        def leg(z): return dict(restA=[0.,0.,z+.3], restB=[0.,0.,z], radius=.02)
        facts["colliders"] = [leg(points[2][2]), leg(points[0][2] + 1)]
        # Above the cloth there is nothing to slip through, and the open slit does not count as a gap.
        self.assertEqual([0], list(close_gaps(facts, chains, rest)))
        self.assertAlmostEqual(math.hypot(.02, gap/2), close_gaps(facts, chains, rest)[0], places=6)
        self.assertEqual({}, close_gaps(dict(facts, laterals=[]), chains, rest))

    @staticmethod
    def contacts(drop, bodies, cloth, links=4, step=.25, top=1.1, light=False):
        """One chain beside the given (bone, xz top, xz bottom, radius) shapes; returns it with the bones each joint meets."""
        at = lambda x, z: [1,0,0,x, 0,1,0,0., 0,0,1,z]
        rest = {f"b{i}": at(drop, top - step*i) for i in range(links + 1)}
        chain = dict(name="c", cloth=cloth, patch_segments=list(range(1, links + 1)),
                     joints=[dict(bone=b, radius=.005) for b in rest])
        shapes = [dict(name=f"s{i}", bone=bone, kind="CAPSULE", a=[0.]*3, b=[0.]*3, radius=radius, Group=0, Mask=2,
                       restA=[a[0],0.,a[1]], restB=[b[0],0.,b[1]]) for i, (bone, a, b, radius) in enumerate(bodies)]
        facts = dict(colliders=shapes, filters=[dict(bone=b, Group=1, Mask=1) for b in rest], laterals=[])
        made = body_colliders(facts, [chain], rest, light)
        return chain, [[c["name"] for c in made if c["group_mask"] & j["collision_mask"]] for j in chain["joints"][1:]]

    def test_whole_links_only_collide_where_a_limb_fits_between_two_joints(self):
        thigh = [("l_thigh", (0,.9), (0,.5), .08)]
        chain, met = self.contacts(.15, thigh, cloth=True)
        self.assertTrue(all(names == ["s0"] for names in met), met)
        self.assertIn("patch_segments", chain)
        chain, met = self.contacts(.12, [("head", (0,1.1), (0,1.), .1)], cloth=False, links=8, step=.03)
        self.assertTrue(all(names == ["s0"] for names in met), met)
        self.assertNotIn("patch_segments", chain)

    def test_light_physics_only_keeps_the_nearest_shapes_and_none_for_cloth(self):
        bodies = [("spine", (-.02*i,1.1), (-.02*i,.1), .08) for i in range(7)]
        def bones(cloth, light):
            chain, met = self.contacts(.2, bodies, cloth=cloth, light=light)
            return {name for names in met for name in names}, chain
        self.assertEqual({f"s{i}" for i in range(4)}, bones(False, True)[0])
        self.assertEqual({f"s{i}" for i in range(7)}, bones(False, False)[0])
        met, chain = bones(True, True)
        self.assertEqual(set(), met)
        self.assertNotIn("patch_segments", chain)
        # The floor still holds the hem, everything else has to be switched off explicitly.
        self.assertTrue(all(j["override_collision_filter"] and not j["collision_mask"] for j in chain["joints"][1:]))

    def skirt(self):
        """A front and a back column below turned hips, next to both thighs."""
        from hd2_system import clothing_pose
        def about(axis, degrees):
            half = math.radians(degrees)/2
            return [*(math.sin(half)*(i == axis) for i in range(3)), math.cos(half)]
        def matrix(q, at):
            inverse = [-q[0], -q[1], -q[2], q[3]]
            columns = [_turn(_turn(q, [*(float(i == c) for i in range(3)), 0.]), inverse) for c in range(3)]
            return [v for r in range(3) for v in (columns[0][r], columns[1][r], columns[2][r], at[r])]
        # IAS figures look along +Y with their left side at -X.
        body = {"root": (None, (0,0,0), about(0, 0)), "hips": ("root", (0,0,1.1), about(1, -90)),
                "l_thigh": ("hips", (-.1,0,1.), _turn(about(1, 90), about(0, 15))), "l_knee": ("l_thigh", (-.1,0,.55), about(1, 90)),
                "r_thigh": ("hips", (.1,0,1.), about(1, 80)), "r_knee": ("r_thigh", (.1,0,.55), about(1, 90))}
        chains = []
        for name, x, y in (("front", -.05, .15), ("back", .05, -.15)):
            for i in range(5):
                body[f"{name}{i}"] = (f"{name}{i-1}" if i else "hips", (x, y, 1.15-.25*i), about(2, 25*i))
            chains.append(dict(name=name, cloth=True, root_swing=True, joints=[
                dict(bone=f"{name}{i}", limit_angle=math.radians(75), limit_angle2=math.radians(75)) for i in range(5)]))
        rest = {n: matrix(q, p) for n, (_, p, q) in body.items()}
        bones = [dict(name=n, parent=parent) for n, (parent, _, _) in body.items()]
        steady, _ = steady_cloth(chains, bones, rest, {"root", "hips"}, [set(body)])
        return clothing_pose, about, body, chains, rest, bones, steady

    def test_a_light_skirt_opens_with_the_near_thigh_and_still_ignores_the_hips(self):
        clothing_pose, about, body, chains, rest, bones, steady = self.skirt()
        rules, skipped = follow_thighs(chains, {"front", "back"}, bones, rest, steady, [set(body)])
        self.assertEqual([], skipped)
        self.assertEqual({"front0": "l_thigh", "front1": "hips", "back0": "r_thigh", "back1": "hips"},
                         {r["target"]: r["source"] for r in rules})
        clothing_pose.validate_author(dict(shared_bones=bones, chains=chains, clothing_pose=dict(
            schema=clothing_pose.CAPABILITY_V2, rules=rules)))
        for chain in chains:
            angles = [j["limit_angle"] for j in chain["joints"][1:]]
            self.assertEqual([WAIST_HOLD, THIGH_HOLD], angles[:2])
            self.assertAlmostEqual(math.radians(75), angles[-1])

        order = list(body)
        slot = {n: i for i, n in enumerate(order, 1)}
        compiled = {}
        for index, rule in enumerate(rules, 1):
            w, *xyz = rule["neutral"]
            compiled[index] = dict(mode=0, influence=1., target=slot[rule["target"]], inputs={1: {
                1: slot[rule["source"]], 2: slot[rule["reference"]], 3: dict(enumerate([*xyz, w], 1))}},
                axes={i: {1: 1, 2: 1, 3: i, 4: {k: dict(enumerate([x, *out], 1)) for k, (x, out) in
                      enumerate(axis["points"], 1)}, 5: 0} for i, axis in enumerate(rule["axes"], 1)})
        targets = {rule["target"]: i for i, rule in enumerate(rules, 1)}
        definition = dict(rules=compiled, localBones={i: {1: slot[n], 2: slot[body[n][0]], 5: targets.get(n, False)}
                                                      for i, n in enumerate(order[1:], 1)})
        def play(turned, turn):
            """Turn one bone with everything below it and return the driven joints."""
            pivot, rows = body[turned][1], []
            for n in order:
                parent, inside = n, False
                while parent:
                    inside |= parent == turned
                    parent = body[parent][0]
                _, p, q = body[n]
                if inside:
                    moved = _turn(_turn(turn, [*(a-b for a, b in zip(p, pivot)), 0.]), [-turn[0], -turn[1], -turn[2], turn[3]])
                    p, q = [a+b for a, b in zip(pivot, moved)], _turn(turn, q)
                rows.append([*p, *q])
            out = driven_poses(definition, [rows])[0]
            return {n: out[slot[n]-1][:3] for n in order}
        def moved(pose, name):
            return pose[name][1] - body[name][1][1]
        lifted = play("l_thigh", about(0, 40))
        self.assertGreater(lifted["l_knee"][1], .2)
        self.assertGreater(moved(lifted, "front2"), .25)
        self.assertAlmostEqual(0, moved(lifted, "back2"))
        # Light cloth sinks onto its stops. Where it lies on the body they lean outwards by the
        # hold. Where there is room, all links together sink no further than to the body.
        for room in (.0, .04, .13):
            _, _, _, tight, _, _, _ = self.skirt()
            for chain in tight:
                chain["rooms"] = [room] * 4
            follow_thighs(tight, {"front", "back"}, bones, rest, [], [set(body)])
            for chain, side in zip(tight, (1., -1.)):
                points = [[rest[j["bone"]][i] for i in (3, 7, 11)] for j in chain["joints"]]
                inward = []
                for index, joint in enumerate(chain["joints"][1:4]):
                    lean = 0.
                    if "reference_direction" in joint:
                        parent = rest[chain["joints"][index]["bone"]]
                        way = [sum(parent[row + c] * joint["reference_direction"][c] for c in range(3)) for row in (0, 4, 8)]
                        self.assertGreaterEqual(side * way[1], 0.)
                        lean = math.atan2(math.hypot(*way[:2]), -way[2])
                    inward.append(joint["limit_angle"] - lean)
                sunk = sum(math.sin(angle) * math.dist(points[index], points[3]) for index, angle in enumerate(inward))
                self.assertLess(sunk, room + .014)
                self.assertGreater(sunk, .8 * room)
        trailing = play("r_thigh", about(0, -30))
        self.assertLess(moved(trailing, "back2"), -.2)
        self.assertAlmostEqual(0, moved(trailing, "front2"))
        # The outer side makes room for a leg moved aside, never for one moved inwards.
        aside = lambda name, degrees: play(name, about(1, degrees))
        self.assertLess(aside("l_thigh", 25)["l_knee"][0], -.2)
        self.assertLess(aside("l_thigh", 25)["front2"][0] - body["front2"][1][0], -.05)
        self.assertAlmostEqual(0, aside("l_thigh", -25)["front2"][0] - body["front2"][1][0])
        self.assertGreater(aside("r_thigh", -25)["back2"][0] - body["back2"][1][0], .05)
        # A front column does not swing into the legs when its own thigh goes back.
        self.assertAlmostEqual(0, moved(play("l_thigh", about(0, -30)), "front2"))
        # Turning hips carry only the waistband. The links below stay as they hang.
        swayed = play("hips", about(2, 14))
        for name in ("front", "back"):
            for i in (2, 3, 4):
                drift = [(swayed[f"{name}{i}"][k] - swayed[f"{name}1"][k]) - (body[f"{name}{i}"][1][k] - body[f"{name}1"][1][k])
                         for k in range(3)]
                self.assertLess(math.hypot(*drift), .03)

    def test_a_skirt_that_cannot_follow_the_thighs_is_reported_and_left_alone(self):
        _, _, body, chains, rest, bones, steady = self.skirt()
        rules, skipped = follow_thighs(chains, {"front", "back"}, bones, rest, steady, [set(body) - {"r_thigh"}])
        self.assertEqual(["back"], skipped)
        self.assertEqual({"front0", "front1", "back0"}, {r["target"] for r in rules})
        self.assertAlmostEqual(math.radians(75), chains[1]["joints"][1]["limit_angle"])
        _, _, body, chains, rest, bones, steady = self.skirt()
        del rest["l_knee"]
        self.assertEqual((steady, ["front", "back"]), follow_thighs(chains, {"front", "back"}, bones, rest, steady, [set(body)]))
        # Ribbons without neighbours never follow a leg.
        self.assertEqual((steady, []), follow_thighs(chains, set(), bones, {**rest, "l_knee": rest["r_knee"]}, steady, [set(body)]))

    def test_contact_groups_share_bits_instead_of_dropping_a_limb(self):
        allowed = {i: set(range(GROUND_BIT + 3)) for i in range(GROUND_BIT + 3)}
        groups = {tuple(range(i + 1)): [(0., i)] for i in range(GROUND_BIT + 3)}
        shared = share_bits(groups, allowed)
        self.assertEqual(GROUND_BIT, len(shared))
        self.assertEqual(set(allowed), {body for choices in shared.values() for _, body in choices})
        for members, choices in shared.items():
            for _, body in choices:
                self.assertLessEqual(set(range(body + 1)), set(members))
        # A pair the author disabled is never joined, even when bits run out.
        apart = {i: {i} for i in allowed}
        self.assertEqual(len(allowed), len(share_bits({(i,): [(0., i)] for i in apart}, apart)))

    def test_a_shorter_middle_column_does_not_split_the_front_of_a_skirt(self):
        chains, _, facts = self.sheet(columns=3)
        chains = [{**c, "joints": c["joints"][:-1]} if c["joints"][0]["bone"] == "c1_0" else c for c in chains]
        column = {c["name"]: int(c["joints"][0]["bone"][1]) for c in chains if c.get("cloth")}
        links = {tuple(sorted((column[l["chain_a"]], column[l["chain_b"]]))): l["flags"] for l in cloth_links(facts, chains)}
        self.assertEqual({(0,2): 1, (0,1): 0, (1,2): 0}, links)

    def test_cloth_collides_between_its_joints(self):
        chains, _, _ = self.sheet(columns=2)
        for chain in chains:
            if chain.get("cloth"):
                self.assertEqual(list(range(1, len(chain["joints"]))), chain["patch_segments"])

    def test_a_leg_may_lift_a_skirt_within_a_plain_cone(self):
        locked = dict(mode=1, minimum=[0.]*3, maximum=[0.]*3, axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]],
                      angularSpring=[0.]*3, angularDamping=.99)
        rest = {f"c{i}": [1,0,0,0., 0,1,0,.2, 0,0,1,1.-.19*i] for i in range(6)}
        rest.update(l_thigh=transform(.1), r_thigh=transform(-.1))
        rows = [dict(bone=f"c{i}", parentInExtra=f"c{i-1}" if i else None, tipBone="c5", cloth=True, sourceStiffness=0,
                     sourceDamping=0, pmxJoint=locked, laterals=["other"]) for i in range(5)]
        chain, = build_domain_chains(rows, set(rest), "body", 1/60, rest, native_head_motion=True)
        moving = chain["joints"][1:]
        # An elliptical stop on every cloth joint nearly doubles the cost of a skirt in IAS.
        self.assertEqual({"CONE"}, {j["limit_kind"] for j in moving})
        self.assertAlmostEqual(math.radians(90.), moving[1]["limit_angle"])
        self.assertAlmostEqual(math.radians(90.), moving[2]["limit_angle"])
        # The part on the floor spreads freely.
        self.assertAlmostEqual(math.radians(75.), moving[4]["limit_angle"])

    def test_only_hanging_hair_that_carries_nothing_gets_its_full_weight(self):
        def strand(name, fall):
            joints = [dict(bone=f"{name}{i}") for i in range(3)]
            rest.update({f"{name}{i}": [1,0,0,0, 0,1,0,.1*i*(1-fall), 0,0,1,2-.1*i*fall] for i in range(3)})
            parents.extend(dict(name=f"{name}{i}", parent=f"{name}{i-1}" if i else "head") for i in range(3))
            return dict(name=name, hanging=True, root_swing=True, damping=.1, gravity=[0.,0.,-3.], joints=joints)
        rest, parents = {}, [dict(name="head", parent=None)]
        free, braid, style = strand("free", 1), strand("braid", 1), strand("style", 0)
        parents.append(dict(name="r0", parent="braid2"))
        ribbon = dict(name="ribbon", cloth=True, root_swing=True, damping=.1, gravity=[0.,0.,-9.81], joints=[dict(bone="r0")])
        skirt = dict(name="skirt", cloth=True, root_swing=True, damping=.1, gravity=[0.,0.,-9.81], joints=[dict(bone="s0")])
        parents.append(dict(name="s0", parent="hips"))
        free_strands([free, braid, style, ribbon, skirt], parents, rest, 1/60)
        self.assertAlmostEqual(-9.81, free["gravity"][2])
        self.assertEqual([-3., -3.], [braid["gravity"][2], style["gravity"][2]])
        self.assertLess(ribbon["damping"], skirt["damping"])

    def test_only_cloth_which_can_reach_the_floor_gets_one(self):
        for hem, touches in ((0.,True), (-.4,True), (.5,False)):
            chains, rest, _ = self.sheet(hem=hem)
            planes = ground_plane(chains, rest)
            self.assertEqual(int(touches), len(planes))
            for chain in chains:
                for joint in chain["joints"][1:]:
                    floor = bool(joint.get("collision_mask", 0) & 1 << GROUND_BIT) and bool(joint.get("override_collision_filter"))
                    self.assertEqual(touches and bool(chain.get("cloth")), floor)

    def test_slanted_cloth_rests_on_its_lower_edge(self):
        chains, rest, _ = self.sheet(columns=2)
        cloth = [c for c in chains if c.get("cloth")]
        cloth[0]["drops"] = [0.,0.,0.,.03,.09]
        planes = {p["group_mask"]: p["a"][2] for p in ground_plane(chains, rest)}
        def floors(chain):
            return [planes[j["collision_mask"] & 15 << GROUND_BIT] for j in chain["joints"][1:]]
        for floor, needed in zip(floors(cloth[0]), [0.,0.,.03,.09,.09]):
            self.assertGreaterEqual(floor, needed - 1e-6)
            self.assertLess(floor, needed + .03)
        self.assertEqual([0.]*5, floors(cloth[1]))

    def test_yielding_columns_move_at_most_half_of_the_authored_gap(self):
        def tip(gap, joined=True):
            names = [f"a{i}" for i in range(9)]
            locked = dict(mode=2, minimum=[0.]*3, maximum=[0.]*3, axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]],
                          angularSpring=[0.]*3, angularDamping=.99)
            rest = {n: transform(.08*i) for i,n in enumerate(names)}
            rest |= {f"b{i}": transform(.08*i, gap) for i in range(9)}
            rows = [dict(bone=n, tipBone=names[i+1], parentInExtra=names[i-1] if i else None, sourceStiffness=0,
                         sourceDamping=0, pmxJoint=locked, laterals=[f"b{i}"] if joined else []) for i,n in enumerate(names[:-1])]
            notes = []
            chain, = build_domain_chains(rows, {"a7"}, "body", 1/60, rest, native_head_motion=True, warnings=notes)
            self.assertEqual([], notes)
            self.assertEqual(joined, chain.get("sheet_column", False))
            from pmx_contacts import body_colliders
            leg = dict(name="leg", bone="leg", kind="SPHERE", a=[0.]*3, b=[0.]*3, restA=[.3,.3,0.], restB=[.3,.3,0.],
                       radius=.05, sourceShape=0, Group=1, Mask=65535)
            facts = dict(filters=[dict(bone=n, Group=0, Mask=65535) for n in names], colliders=[leg])
            self.assertEqual(not joined, bool(body_colliders(facts, [chain], rest)))
            self.assertEqual(joined, all(j["collision_mask"] == 0 for j in chain["joints"][1:]))
            return sum(.08*math.sin(j["limit_angle"]) for j in chain["joints"][1:-1])
        for gap in (.04, .1):
            self.assertLessEqual(tip(gap), .5*gap*1.05)
            self.assertGreater(tip(gap), .4*gap)
        self.assertAlmostEqual(tip(5.), tip(.04, joined=False))

    def test_locked_mount_of_a_longer_free_branch_stays_put(self):
        def fitted(branch):
            def pmx(a):
                return dict(mode=1, minimum=[0.,-a,-a], maximum=[0.,a,a], axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]],
                            angularSpring=[0.]*3, angularDamping=.5)
            names = ["m0","m1","m2","m3","m4"]
            rest = {n: transform(.05*i) for i,n in enumerate(names)}
            rows = [dict(bone=n, tipBone=names[i+1], parentInExtra=names[i-1] if i else None,
                         sourceStiffness=0, sourceDamping=0, pmxJoint=pmx(0.)) for i,n in enumerate(names[:-1])]
            for i in range(3):
                rest[f"r{i}"] = transform(.05, branch*(i+1))
                rows.append(dict(bone=f"r{i}", tipBone=f"r{i+1}", parentInExtra=f"r{i-1}" if i else "m1",
                                 sourceStiffness=0, sourceDamping=0, pmxJoint=pmx(.5)))
            rest["r3"] = transform(.05, branch*4)
            notes = []
            chains = build_domain_chains(rows, {"m3","r2"}, "body", 1/60, rest, native_head_motion=True, warnings=notes)
            self.assertEqual([], notes)
            return max(j["limit_angle"] for c in chains if c["joints"][0]["bone"] == "m0" for j in c["joints"][1:])
        self.assertLessEqual(fitted(.12), .0001)
        self.assertGreater(fitted(.02), .5)

    def test_sleeve_hangs_despite_a_lock_and_its_target_ignores_the_arm(self):
        def pmx(half):
            return dict(mode=1, minimum=[0.,-half,-half], maximum=[0.,half,half],
                        axes=[[1.,0.,0.],[0.,1.,0.],[0.,0.,1.]], angularSpring=[0.]*3, angularDamping=.5)
        bends = [math.radians(v) for v in (10, 5, 0, 30, 30, 30, 30)]
        rest = {f"s{i}": transform(.1*i) for i in range(8)}
        rows = [dict(bone=f"s{i}", tipBone=f"s{i+1}", parentInExtra=f"s{i-1}" if i else None, sourceStiffness=0,
                     sourceDamping=0, pmxJoint=pmx(v)) for i, v in enumerate(bends)]
        for i in range(5):
            rest[f"f{i}"] = transform(.1*(i+3), .05*(i+1))
            if i < 4:
                rows.append(dict(bone=f"f{i}", tipBone=f"f{i+1}", parentInExtra=f"f{i-1}" if i else "s2",
                                 sourceStiffness=0, sourceDamping=0, pmxJoint=pmx(math.radians(30))))
        chains = build_domain_chains(rows, {"s6", "f3"}, "body", 1/60, rest, native_head_motion=True)
        sleeve, fork = sorted(chains, key=lambda c: c["joints"][0]["bone"], reverse=True)
        self.assertFalse(sleeve["local_bend"])
        self.assertGreater(sleeve["damping"], .2)
        self.assertEqual(-9.81, sleeve["gravity"][2])
        self.assertAlmostEqual(math.radians(60), sleeve["joints"][-1]["limit_angle"])
        bones = [dict(name="chest", parent=None), dict(name="r_elbow", parent="chest"), dict(name="s0", parent="r_elbow")]
        bones += [dict(name=r["bone"], parent=r["parentInExtra"]) for r in rows[1:]]
        rest.update(chest=transform(0), r_elbow=transform(0))
        rules, skipped = steady_sleeves(chains, bones, rest, {"chest", "r_elbow"}, [])
        self.assertEqual([], skipped)
        # The cuff follows the arm up to the first wide joint, on the fork as well.
        self.assertEqual({"s3", "f0"} if fork.get("draped") else {"s3"}, {r["target"] for r in rules})
        self.assertEqual({("r_elbow", "chest")}, {(r["source"], r["reference"]) for r in rules})
        turned = [axis["points"][2] for axis in rules[0]["axes"]]
        for i, (angle, value) in enumerate(turned):
            self.assertAlmostEqual(-angle, value[i])
        # A part that holds the sleeve without the arm cannot use the rule.
        self.assertEqual(([], [c["name"] for c in chains if c.get("draped")]),
                         steady_sleeves(chains, bones, rest, {"chest", "r_elbow"}, [{r["target"] for r in rules}]))

    def test_a_braid_trunk_is_steadier_than_the_strands_it_carries(self):
        def strip(name, bones, parent):
            return dict(name=name, root_swing=True, hanging=True, damping=.15, stiffness=2., gravity=[0., 0., -3.],
                        joints=[dict(bone=b, limit_angle=.5, damping_scale=1.) for b in bones])
        rest = {n: transform(0, .1*i) for i, n in enumerate("abcxyz")}
        bones = [dict(name=n, parent=p) for n, p in zip("abcxyz", [None, "a", "b", "b", "x", "y"])]
        trunk, strand = strip("trunk", "abc", None), strip("strand", "xyz", "b")
        free_strands([trunk, strand], bones, rest, 1/60)
        self.assertGreater(trunk["damping"], .5)
        self.assertEqual(.15, strand["damping"])
        self.assertEqual((2., .7), (trunk["stiffness"], strand["stiffness"]))

    def test_supported_strips_taper_by_physical_reach_and_ignore_one_long_edge(self):
        self.assertAlmostEqual(supported_slope([.08]*5+[1.],.4), supported_slope([.08]*6,.4))
        self.assertLess(supported_slope([.07]*7,.4), supported_slope([.12]*7,.4))
        self.assertLessEqual(supported_slope([.5]*4,.4),.12)
        self.assertLess(supported_response([.08]*6)[1], supported_response([.12]*7)[1])
        self.assertLess(supported_response([.08]*6)[1],.35)
        self.assertGreater(supported_response([.08]*6)[0],4.)

    def test_local_response_is_scale_invariant_and_saturates(self):
        self.assertEqual(local_response([1, 1, 1]), (6., .30))
        self.assertEqual(local_response([1]*4), local_response([.125]*4))
        self.assertEqual(local_response([1]*20), local_response([1]*200))
        self.assertLess(local_response([.1]*3+[9])[1], local_response([.1]*4)[1])

    def test_fork_uses_bind_direction_not_suffix_order_or_scale(self):
        for names, scale in [(list("abcd"), 1.), (["9", "7", "5", "3"], 100.)]:
            a, b, c, d = names
            rows = {n: dict(parentInExtra=p) for n, p in zip(names, [None, a, b, b])}
            rest = {a: transform(0), b: transform(scale), c: transform(2*scale), d: transform(scale, scale)}
            for order in [rows, dict(reversed(list(rows.items())))]:
                self.assertCountEqual(list(active_paths(order, {c, d}, rest)), [[a, b, c], [d]])

    def test_cycle_and_unused_siblings_do_not_hide_valid_branch(self):
        rows = {n: dict(parentInExtra=p) for n, p in zip("abcde", ["b", "a", None, "c", "c"])}
        self.assertEqual(list(active_paths(rows, {"a", "d"}, None)), [["c", "d"]])

    def test_arc_allocation_preserves_axis_aspect_and_tighter_limits(self):
        limits = [dict(limit_kind="SPHERICAL", limit_angle=1., limit_angle2=.5) for _ in range(4)]
        limits[2].update(limit_kind="HINGE", limit_angle=.1)
        limits[3].update(limit_angle=.01, limit_angle2=.005)
        bound_curvature(limits, [1, 2, 2, 200])
        self.assertAlmostEqual(limits[1]["limit_angle"], 2*limits[0]["limit_angle"])
        self.assertAlmostEqual(limits[1]["limit_angle2"], limits[0]["limit_angle"])
        self.assertEqual(limits[2]["limit_angle"], .1)
        self.assertEqual(limits[3]["limit_angle"], .01)
        self.assertFalse(edge_lengths(["a", "b"], {"a": transform(0), "b": transform(math.nan)}))

    def test_body_strip_uses_animated_goals_and_ignores_virtual_rod_length(self):
        names = list("abcdef")
        rows = [row(n, names[i-1] if i else None) for i, n in enumerate(names)]
        rest = {n: transform(.1*i) for i, n in enumerate(names)}
        rest["tip"] = transform(8.)
        chain, = build_domain_chains(rows, {"f"}, "body", rest_world=rest)
        self.assertFalse(chain["local_bend"])
        angles = [j["limit_angle"] for j in chain["joints"][1:]]
        self.assertAlmostEqual(sum(angles), math.radians(36.))
        self.assertAlmostEqual(angles[-1], 2*angles[0])
        rest.update({n: transform(.01*i) for i, n in enumerate(names)})
        short, = build_domain_chains(rows, {"f"}, "body", rest_world=rest)
        self.assertLess(short["gravity"][2], 0.)
