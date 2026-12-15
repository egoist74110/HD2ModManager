import math
import unittest

from chain_geometry import active_paths, bound_curvature, edge_lengths, local_response, supported_response, supported_slope
from test_ias_source_motion import row
from package_model import build_domain_chains
from pmx_swing import accessory_drag, ellipse_rates, panel_swing, strip_curvature


def transform(x, y=0.):
    return [1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, 0]


class ChainGeometryTests(unittest.TestCase):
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
            self.assertTrue(all(c["gravity"][2] == -9.81 for c in fit("x",**kw)))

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
            self.assertAlmostEqual(sum(j["limit_angle"] for j in result["joints"][1:]),math.radians(60))
            for j in result["joints"][1:]:
                self.assertAlmostEqual(j["limit_angle2"]/j["limit_angle"],.8)
        for r in [fitted(.02,lever=4.), fitted(.01,.2), fitted(damping=1.), fitted(small=0.),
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
            for target in result["joints"][1:]:
                self.assertEqual("HINGE", target["limit_kind"])
                self.assertAlmostEqual(.2, target["limit_angle"])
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
        for original in [chain(6), chain(8, half=.02), chain(12, head=False), chain(14, elliptical=True)]:
            self.assertTrue(original["local_bend"])

    def test_free_pmx_strip_keeps_two_authored_axes_and_counts_only_movable_pivots(self):
        def chain(count=8, spacing=.12, lever=.05, half=.32, step=1/60., spring=0., locks=0,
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
        self.assertEqual(0., output["gravity"][2])
        for joint in output["joints"][1:]:
            self.assertEqual("SPHERICAL", joint["limit_kind"])
            self.assertEqual("EXPLICIT_LOCAL", joint["reference_mode"])
            self.assertAlmostEqual(.32, joint["limit_angle"])
            self.assertAlmostEqual(.08, joint["limit_angle2"])
        self.assertAlmostEqual(2./.12, output["stiffness"])
        rates = [joint["stiffness_scale"]*output["stiffness"] for joint in output["joints"][1:]]
        self.assertTrue(all(a > b for a,b in zip(rates, rates[1:])))
        self.assertAlmostEqual(.5/(.12*7), rates[-1])
        self.assertAlmostEqual(output["stiffness"], chain(lever=9., prefix="别称")["stiffness"])
        self.assertAlmostEqual(output["stiffness"]*.5, chain(spacing=.24)["stiffness"])
        self.assertAlmostEqual(output["damping"], 1.-(1.-chain(step=1/120.)["damping"])**2)
        strong = chain(spring=270.)
        self.assertAlmostEqual(27., strong["stiffness"]*strong["joints"][2]["stiffness_scale"])
        self.assertAlmostEqual(output["stiffness"], strong["stiffness"]*strong["joints"][1]["stiffness_scale"])
        pinned = chain(locks=1)
        self.assertFalse(pinned["local_bend"])
        self.assertAlmostEqual(.0001, pinned["joints"][1]["limit_angle"])
        # Body-only horizontal attachments have their own reference-frame
        # rule for reach >= .35 m. Keep this one below that threshold.
        for other in (chain(locks=2), chain(locks=8), chain(half=.02), chain(count=6), chain(head=False, spacing=.04)):
            self.assertTrue(other["local_bend"])

    def test_ellipse_return_uses_arc_length_not_link_index_or_virtual_span(self):
        lengths = [.1, .2, .1, .2, .1, .1, .2, 900.]
        rates = ellipse_rates(lengths)
        self.assertEqual(rates, ellipse_rates([*lengths[:-1], .01]))
        self.assertAlmostEqual(2./.16, rates[0])
        self.assertAlmostEqual(.5, rates[-1])
        self.assertAlmostEqual(.5 + (rates[0]-.5)*.7**4, rates[2])
        self.assertAlmostEqual(28., ellipse_rates([.005]*8)[0])
        self.assertAlmostEqual(6., ellipse_rates([.005]*8)[-1])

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

    def test_elliptical_root_transfers_only_unused_neighbour_capacity(self):
        from copy import deepcopy
        for scale in (.08, 1., 12.):
            limits = [dict(limit_kind="SPHERICAL", limit_angle=.8, limit_angle2=.75,
                           limit_axis=(0, 1, 0)) for _ in range(8)]
            limits[0]["limit_angle2"] = .12
            lengths = [scale]*8
            limits[1].update(limit_angle=.081, limit_angle2=.070)
            before = deepcopy(limits)
            ordinary = deepcopy(limits)
            bound_curvature(ordinary, lengths)
            strip_curvature(limits, lengths)
            self.assertLess(limits[0]["limit_angle"], ordinary[0]["limit_angle"])
            self.assertAlmostEqual(limits[1]["limit_angle"], .081)
            self.assertAlmostEqual(sum(j["limit_angle"] for j in limits), math.radians(36))
            for a,b in zip(before, limits):
                self.assertEqual(a["limit_axis"], b["limit_axis"])
                self.assertAlmostEqual(a["limit_angle2"]/a["limit_angle"], b["limit_angle2"]/b["limit_angle"])
                for key in ("limit_angle", "limit_angle2"):
                    self.assertLessEqual(b[key], a[key]+1e-9)

    def test_locked_hinged_or_freely_swinging_root_keeps_its_allocation(self):
        from copy import deepcopy
        for change in [dict(limit_angle2=.0001), dict(limit_kind="HINGE"), dict(limit_angle2=.7)]:
            rows = [dict(limit_kind="SPHERICAL",limit_angle=.8,limit_angle2=.7) for _ in range(7)]
            rows[0].update(change)
            expected = deepcopy(rows)
            if rows[0]["limit_kind"] == "SPHERICAL":
                bound_curvature(expected, [1.]*7)
            strip_curvature(rows, [1.]*7)
            self.assertEqual(rows, expected)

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
