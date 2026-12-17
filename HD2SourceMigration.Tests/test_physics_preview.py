import io
import json
import os
import struct
import unittest
import zipfile
from physics_preview import solver_source
from physics_preview import literal, encode, default_units, supplement, acceptable, contact_depth, balanced, enough_swing, hair_groups, hair_response, preserves_motion


class SolverSourceTests(unittest.TestCase):
    @unittest.skipUnless(os.environ.get("HD2_IAS_COMPONENT_FIXTURE"), "Requires official Game.zip")
    def test_official_solver_exposes_replay_api(self):
        from lupa.luajit21 import LuaRuntime
        lua = LuaRuntime(register_eval=False, register_builtins=False, unpack_returned_tuples=True)
        solver = lua.execute(solver_source(os.environ["HD2_IAS_COMPONENT_FIXTURE"]))
        for name in ("new", "prepareSnapshots", "step", "display"):
            self.assertTrue(callable(solver[name]), name)
        with zipfile.ZipFile(os.environ["HD2_IAS_COMPONENT_FIXTURE"]) as z:
            if "MDL/manifest.json" not in z.namelist():
                return
            selected = io.BytesIO()
            with zipfile.ZipFile(selected, "w") as mdl:
                for entry in z.namelist():
                    if not entry.startswith("MDL/"):
                        override = "MDL/" + entry
                        mdl.writestr(entry, z.read(override if override in z.namelist() else entry))
            solver = lua.execute(solver_source(selected))
            for name in ("new", "prepareSnapshots", "step", "display"):
                self.assertTrue(callable(solver[name]), name)

    @staticmethod
    def archive(*names):
        game = io.BytesIO()
        with zipfile.ZipFile(game, "w") as z:
            for name in names:
                if name.endswith("empty.patch_0"):
                    z.writestr(name, bytes(72))
                    continue
                lua = (b"local Solver=(function()\nlocal M={}\nreturn M\nend)()\n"
                       b"local function qmul() end\nSolver.prepareSnapshots()")
                header = bytearray(72 + 32 + 80)
                struct.pack_into("<II", header, 4, 1, 1)
                struct.pack_into("<QQ", header, 112, 0xa14e8dfa2cd117e2, len(header))
                struct.pack_into("<I", header, 160, len(lua) + 8)
                z.writestr(name, header + bytes(8) + lua)
        return game

    def test_only_default_patches_supply_solver(self):
        for prefix in ("", "default/", "other\\"):
            with self.subTest(prefix=prefix):
                game = self.archive("MDL/" + prefix + "a.patch_0", prefix + "empty.patch_0",
                                    prefix + "a.patch_0", prefix + "a.patch_0.stream")
                self.assertTrue(solver_source(game).endswith("\nreturn Solver"))

    def test_missing_or_ambiguous_solver_fails(self):
        for names in [("MDL/a.patch_0",), ("a.patch_0", "b.patch_1"),
                      ("one/a.patch_0", "two/empty.patch_0"),
                      ("a.patch_0", "one/empty.patch_0"), ("../a.patch_0",)]:
            with self.subTest(names=names), self.assertRaises(ValueError):
                solver_source(self.archive(*names))

    def test_declared_default_must_match_the_loaded_patch(self):
        for default, name in ((True, "Parts"), (False, "Parts"), (True, "Other")):
            game = self.archive("Parts/main.patch_1")
            with zipfile.ZipFile(game, "a") as z:
                z.writestr("manifest.json", json.dumps({"Options": [{"Include": [name], "Default": default}]}))
            if default and name == "Parts":
                self.assertIn("return Solver", solver_source(game))
            else:
                with self.assertRaises(ValueError):
                    solver_source(game)


class PhysicsPreviewDataTests(unittest.TestCase):
    def test_only_local_weighted_motion_marks_a_branch_for_settling(self):
        from physics_preview import settling_chains
        def chain(s):
            return dict(j={1:{1:{1:1},3:0}, 2:{1:{1:s},3:.10}, 3:{1:{1:s+1},3:.15}})
        d = dict(chains={11:chain(2),7:chain(4),5:chain(6)})
        for hz in (15,30,60):
            rest = {0:[0,0,0,0,0,0,1], 1:[.1,0,0], 3:[.1,0,0], 5:[.1,0,0]}
            poses = [rest.copy() for _ in range(4*hz+1)]
            # Parent translated and rotated by 180 degrees. Only branch
            # 7 has local motion. The large unweighted lever is irrelevant.
            poses[3*hz] = {0:[.3,0,0,0,0,1,0], 1:[.2,0,0], 2:[.8,0,0], 3:[.21,0,0], 5:[.202,0,0]}
            r = dict(Frames=poses, Interval=1/hz)
            def picked(w, locked=()):
                return settling_chains(d, w, [r], locked)
            self.assertEqual({7}, picked({1,2,4,6}))
            self.assertFalse(picked({1,2,4,6},{7}))
            self.assertFalse(picked({2,6}))
            self.assertFalse(picked(None))
            poses[2*hz][3] = [.35,0,0]
            self.assertFalse(picked({4}))  # less than 10% of peak
            poses[2*hz].pop(3)
            self.assertFalse(picked({4}))  # incomplete signal

    def test_local_plan_leaves_unrelated_joints_authored_axes_and_support_intact(self):
        from physics_preview import adjusted_profile, Adjustment, search_plans, refine
        def chain(s):
            return dict(j={1:{1:{1:1},3:.03},2:{1:{1:s},2:.2,3:.1,11:"HINGE",12:.5,13:.5},
                           3:{1:{1:s+1},3:.65},4:{1:{1:s+2},3:0.}},force={3:-.01})
        saved = dict(definition=dict(chains={1:chain(2), 2:chain(5)}))
        plan = Adjustment(drag=2,region="settle")
        self.assertNotIn(plan, search_plans({}))
        self.assertIn(plan, search_plans({},settling={2}))
        self.assertTrue(all(p.drag > 1 and p.spring == 1 for p in refine(plan)))
        result = adjusted_profile(saved,{},plan,settling={2})
        self.assertEqual(.2, result["definition"]["chains"][2]["j"][2][3])
        result["definition"]["chains"][2]["j"][2][3] = .1
        self.assertEqual(saved,result)
        self.assertEqual(saved,adjusted_profile(saved,{},plan,locked={2},settling={2}))

    def test_restricted_chains_do_not_receive_new_forces_or_damping(self):
        from physics_preview import restricted_chain, adjusted_profile, Adjustment, guides
        def joint(slot, limit):
            return {1:{1:slot},2:0.,3:.11,4:-1,5:0,6:.005,7:{},11:"SPHERICAL",12:limit,13:limit}
        fixed = dict(j={1:joint(1,0),2:joint(2,.0001),3:joint(3,.000099999997)},force={1:0.,2:0.,3:-.002})
        free = dict(j={1:joint(4,0),2:joint(5,.0001),3:joint(6,.02)})
        self.assertTrue(restricted_chain(fixed))
        self.assertFalse(restricted_chain(free))
        for changes in ({11:"unknown"}, {13:.25}, {12:0}, {12:None}):
            self.assertFalse(restricted_chain(dict(j={1:joint(1,0),2:joint(2,.0001)|changes})))
        for a,b in ((1,2),(2,1)):
            profile = dict(definition=dict(chains={a:fixed,b:free}))
            self.assertEqual(1,guides(profile["definition"])["Restricted"])
            tested = adjusted_profile(profile, {}, Adjustment(1,1.3,gravity=.9))["definition"]["chains"]
            self.assertEqual(fixed,tested[a])
            self.assertNotEqual(free,tested[b])

    def test_weighted_jump_excludes_support_and_long_lever_and_uses_mesh_slot_numbers(self):
        from physics_preview import weighted_measure
        poses = [{j: [0.,0.,0.] for j in (0,1,2,3)} for _ in range(121)]
        poses[59][0][0] = .95
        poses[71][1][0] = .04
        poses[22][1][0] = .08
        poses[61][2][0] = .7
        poses[78][3][0] = .9
        sample = dict(Frames=poses, Interval=1/30)
        paths = [[0,1,2]]
        r = weighted_measure(sample,paths,{1,2,4})
        self.assertEqual((40,71), (r["Jump"], r["JumpFrame"]))
        self.assertEqual(22, weighted_measure(sample,paths,{2},True)["JumpFrame"])
        self.assertIsNone(weighted_measure(sample,paths,{1,4}))
        self.assertIsNone(weighted_measure(sample,paths,None))
        poses[70].pop(1)
        self.assertIsNone(weighted_measure(sample,paths,{2}))

    def test_jump_frame_targets_the_later_display_frame_and_keeps_the_whole_walk(self):
        from physics_preview import measure
        for hz in (15,30,60):
            poses = [{0:[0.,0.,0.]} for _ in range(4*hz+1)]
            poses[hz][0][0] = .2
            poses[2*hz][0][0] = .04
            r = dict(Frames=poses,Interval=1/hz)
            self.assertEqual(measure(r)["JumpFrame"], 60)
            self.assertEqual(measure(r)["Jump"], 40)
            self.assertEqual(measure(r,True)["JumpFrame"], 30)
            self.assertEqual(measure(r,True)["Jump"], 200)

    def test_walk_removes_animation_but_preserves_relative_offsets(self):
        from physics_preview import relative_motion, driven_paths, guides
        d = dict(chains={1: dict(root_swing=True, j={1:{1:{1:2}},2:{1:{1:3}}})},
                 localBones={1:{1:2,2:1}}, cols={1:{1:1,2:2,3:1,4:2,5:3,6:4,7:5,8:6,9:.04,10:0}})
        self.assertEqual(driven_paths(d), [[0,1,2]])
        self.assertEqual(guides(d)["Capsules"][0]["B"], [1,2,3])
        poses = [[[4,0,0,0,0,1,0]]*3, [[10,0,0,0,0,0,1]]*3]
        result = dict(Frames=[{0:[20,0,0],1:[3,0,0],2:[4,0,0]}, {0:[80,0,0],1:[11,0,0],2:[10,0,0]}], Interval=1/60)
        signal = relative_motion(result,d,poses)["Frames"]
        self.assertEqual(signal[0], {1:(1,0,0),2:(0,0,0)})
        self.assertEqual(signal[0], signal[1])
    def test_unnamed_body_chain_cannot_hide_motion_loss_behind_a_long_rod(self):
        from physics_preview import motion_groups
        chain = dict(j={i: {1: {1: i}} for i in (1, 2, 3)})
        definition = dict(localBones={3: {1: 3, 6: "x_HD2PB_Tip"}},
                          chains={1: chain, 2: dict(chain, shareKey="external")})
        groups = motion_groups(definition)
        self.assertEqual(list(groups), [1])
        def sample(x):
            return [dict(Frames=[{1: [x,0,0], 2: [1,0,0]}, {1: [0,0,0], 2: [0,0,0]}])]
        self.assertFalse(preserves_motion(sample(.04), sample(.002), groups))
        self.assertTrue(preserves_motion(sample(.04), sample(.035), groups))

    def test_both_export_forms(self):
        for key in ('definition', '["definition"]'):
            data = literal('return {unit="1234",' + key + '={["chains"]={{j={{{7},0.1,-1e-5,false}}}}}}')
            row = data["definition"]["chains"][1]["j"][1]
            self.assertEqual(row, {1: {1: 7}, 2: 0.1, 3: -1e-5, 4: False})

    def test_reject_executable_or_ambiguous_content(self):
        for text in ('return {a=os.time()}', 'return {}; print(1)', 'return {a=1,["a"]=2}',
                     'return {1e999}', 'return {' * 40, 'return ' + '{' * 40 + '}' * 40):
            with self.subTest(text=text), self.assertRaises(ValueError):
                literal(text)

    def test_multiline_layouts_and_missing_routes(self):
        owner = '  local  model = \n{model={domains={},\nshapes={body={{"a","b"}}}},routes={a={"ABCDEF0123456789"},b={"two"}}};\n'
        self.assertEqual(default_units(owner), ["abcdef0123456789", "two"])
        self.assertEqual(default_units(owner+'  local layouts = {\nbody={{base={"a}b"}}}}'), ["a}b"])
        for invalid in (owner.replace(',b={"two"}', ''), owner + owner,
                        owner.replace(";", " or run()"), owner + "local layouts = run()"):
            with self.assertRaises(ValueError):
                default_units(invalid)

    def test_routes_and_layout_select_one_outfit(self):
        model = 'local model = {model={domains={head={{id="style",default="a",options={{id="a",routes={hair="chosen"}},{id="b"}}}}},shapes={head={{"hair","face"},{"other"}}}},routes={hair={"old"},face={"face1"},other={"extra"}}}'
        self.assertEqual(default_units(model), ["chosen", "face1"])
        routes = default_units(model, variants=True)
        self.assertIn(["old", "face1"], [a["Units"] for a in routes])
        self.assertNotEqual(routes[0]["Family"], routes[-1]["Family"])
        variants = default_units(model.replace('{"other"}','{"face","hair"}'), variants=True)
        self.assertEqual(variants[0]["Family"], variants[1]["Family"])
        self.assertEqual(variants[2]["Family"], variants[3]["Family"])
        layout = 'local layouts={head={{base={"face1"},parts={style={a={"new"},b={"ignored"}}}}}}'
        self.assertEqual(default_units(model+"\n"+layout), ["face1", "new"])
        self.assertEqual([a["Units"] for a in default_units(model+"\n"+layout, variants=True)],
                         [["face1", "new"], ["face1", "ignored"]])
        with self.assertRaises(ValueError):
            default_units(model.replace('default="a"', 'default="bad"'))

    def test_improvement_must_preserve_swing_and_contact(self):
        base = dict(Peak=10, Jump=5, Tail=3, Swing=12, Travel=50, Auc=20, Overlap=0)
        better = dict(base, Auc=10)
        self.assertTrue(acceptable([base], [better]))
        for trial in (base, dict(better, Swing=0), dict(better, Tail=4), dict(better, Overlap=1)):
            self.assertFalse(acceptable([base], [trial]))

    def test_hair_groups_follow_structure_not_unit_id(self):
        d = dict(localBones={i:{1:i, 2:i-1, 3:{1:0,2:0.2,3:0}, 6:"hair"} for i in (2,3,4)},
                 chains={1:dict(bend=True,j={i:{1:{1:i}} for i in range(1,5)})})
        self.assertAlmostEqual(hair_groups(d)[1][1],0.4)
        d["chains"][1]["shareKey"]="shared"
        self.assertEqual(hair_groups(d),{})
        del d["chains"][1]["shareKey"]
        d["localBones"][3][2]=1
        self.assertEqual(hair_groups(d),{})
        self.assertLess(hair_response(.85,4,5)[1],hair_response(.85,4,2)[1])
        self.assertGreater(hair_response(.65,7,2)[1],hair_response(.9,4,2)[1])

    def test_imported_long_strand_ignores_control_rod(self):
        d = dict(guards={1:{1:1, 2:"head"}},
                 localBones={i:{1:i, 2:i-1, 3:{1:0,2:.2,3:0}, 6:""} for i in range(2,6)},
                 chains={1:dict(root_swing=True,j={i:{1:{1:i}} for i in range(2,6)})})
        d["localBones"][5].update({6:"a_HD2PB_Tip", 3:{1:0,2:.9,3:0}})
        self.assertEqual(hair_groups(d)[1], ([1,2,3,4], .4))
        d["chains"][1] = dict(bend=True, j={i:{1:{1:i}} for i in range(1,6)})
        self.assertEqual(hair_groups(d)[1], ([1,2,3,4], .4))
        d["guards"][1][2] = "chest"
        self.assertEqual(hair_groups(d), {})
        d["guards"][1][2] = "other"
        d["localBones"][2][6] = "hair"
        d["localBones"][5][6] = "unknown"
        self.assertEqual(hair_groups(d,{2,3,4})[1], ([1,2,3,4], .4))

    def test_quiet_neighbour_cannot_mask_a_frozen_strand(self):
        def frames(x):
            return [{"Frames":[{1:[x,0,0],2:[1,0,0]},{1:[0,0,0],2:[0,0,0]}]}]
        groups = {1:([1,2],0.4),2:([1,3],0.5)}
        self.assertTrue(preserves_motion(frames(.2),frames(.19),groups))
        self.assertFalse(preserves_motion(frames(.2),frames(.18),groups))
        self.assertFalse(preserves_motion(frames(.2),frames(.01),groups))

    def test_leaf_weight_decides_whether_a_short_control_rod_counts(self):
        from physics_preview import guides
        d = dict(guards={1:{1:1,2:"head"}},localBones={
            i:{1:i,2:i-1,3:{1:0,2:.30,3:0},6:"hair"} for i in (2,3,4)},
            chains={1:dict(bend=True,j={i:{1:{1:i}} for i in range(1,5)})})
        for name in ("", "other", "hidden_HD2PB_Tip"):
            d["localBones"][4][6] = name
            self.assertEqual(hair_groups(d,{2,3})[1], ([1,2,3], .3))
            self.assertEqual(guides(d,{2,3})["Levers"], [3])
            self.assertEqual(hair_groups(d,{2,3,4})[1], ([1,2,3,4], .6))
            self.assertEqual(guides(d,{2,3,4})["Levers"], [])

    def test_matching_local_bone_in_two_palettes_never_changes_on_one_side(self):
        from physics_preview import linked_slots, adjusted_profile, Adjustment
        def part(start, label):
            root = start-1
            nodes = {i:{1:i,2:i-1,3:{1:.10,2:.08,3:0},6:label+str(i-start)}
                     for i in range(start, start+2)}
            return dict(localBones=nodes,guards={1:{1:root,2:"head"}})
        a,b,c = part(10,"x"),part(90,"x"),part(10,"z")
        self.assertEqual(linked_slots([a,b,c]), [[10,11],[90,91],[]])
        b["unrelated"]=123
        self.assertEqual(linked_slots([c,b,a]), [[],[90,91],[10,11]])
        for d in (a,b):
            for row in d["localBones"].values():
                row[6] = ""
        self.assertEqual(linked_slots([a,b]), [[11],[91]])
        b["localBones"][91][3][2]=.12
        self.assertEqual(linked_slots([a,b]), [[],[]])
        def chain(s):
            return dict(j={i:{1:{1:s+i},2:.1,3:.4,4:-1,5:0,6:.003,7:{}} for i in (1,2)})
        a["chains"]={1:chain(9),2:chain(25),3:dict(chain(35),shareKey="linked")}
        d=adjusted_profile(dict(definition=a), {}, Adjustment(1,1.25), locked={1})["definition"]
        self.assertEqual(d["chains"][1],a["chains"][1])
        self.assertEqual(d["chains"][3],a["chains"][3])
        self.assertEqual(d["chains"][2]["j"][2][3],.5)
        self.assertEqual(a["chains"][2]["j"][2][3],.4)

    def test_orientation_constraint_preserves_aspect_and_unknown_modes(self):
        from physics_preview import adjusted_profile, Adjustment
        row = {1:{1:1}, 2:.2, 3:.3, 4:-1, 5:0, 6:.01, 7:{1:4}, 8:0., 9:0., 10:1.,
               11:"SPHERICAL", 12:.2, 13:.03, 14:1.,15:0.,16:0.}
        for update in ({}, {11:"HINGE"}, {11:"UNKNOWN"}, {13:0.}, {13:.0001}, {11:"SPHERICAL",16:0.,17:2}):
            j = row | update
            p = dict(definition=dict(chains={1:dict(j={1:row,2:j})}))
            trial = adjusted_profile(p, {}, Adjustment(angle=.9))["definition"]["chains"][1]["j"][2]
            if j[11]=="SPHERICAL" and j[13]>.0001:
                self.assertAlmostEqual(trial[12],.18)
                self.assertAlmostEqual(trial[12]/trial[13],j[12]/j[13])
                self.assertEqual(trial | {12:j[12],13:j[13]}, j)
            else:
                self.assertEqual(trial,j)

    def test_reject_asymmetric_restoration(self):
        self.assertFalse(balanced(21, 270))
        self.assertFalse(balanced(270, 21))
        self.assertTrue(balanced(10, 12))
        rest = [[0,0,0],[0,0,0.1],[0,0,1]]
        self.assertTrue(enough_swing([1,2],rest,11))
        self.assertFalse(enough_swing([1,2,3],rest,11))

    def test_capsule_and_disabled_contact(self):
        col = dict(enumerate([1,2,0,0,0,0,0,0,0.1,1,False],1))
        d = {"cols": {1:col}, "chains": {1:{"j":{2:{1:{1:3},6:0.02,7:{1:1}}}}}}
        rest = [[0,0,z,0,0,0,1] for z in (0,1,2)]
        frame = {2:[0.11,0,0.5]}
        self.assertAlmostEqual(contact_depth(d,[frame],rest), 10)
        col[11] = True
        self.assertIsNone(contact_depth(d,[frame],rest))

    def test_supplement_requires_connected_exclusive_chain(self):
        d = dict(chains={}, guards={1:{1:1}}, localBones={
            i:{1:i, 2:i-1, 3:{1:0,2:0.05,3:0}, 6:"hair"} for i in (2,3,4)})
        for weights in ({2},{2,3,4}):
            self.assertEqual(supplement(d,weights), 0)
        self.assertEqual(supplement(d,{2,3}), 1)
        self.assertEqual(supplement(d,{2,3}), 0)
        self.assertEqual(literal("return "+encode(d)), d)

    def test_restore_only_a_unique_compatible_reflected_attachment(self):
        from copy import deepcopy
        rest = [[0,0,0]] + [[side*.08,0,-.12*k] for side in (-1,1) for k in range(3)]
        weights = {2,3,5,6}
        def local(s):
            parent = 1 if s in (2,5) else s-1
            delta = {i+1:x-y for i,(x,y) in enumerate(zip(rest[s-1],rest[parent-1]))}
            return {1:s,2:parent,3:delta,6:""}
        joints = {i:{1:{1:s},2:.075,3:.27,4:-1,5:0,6:.01,7:{}}
                  for i,s in enumerate((1,2,3,4),1)}
        joints[2].update({8:-1.,9:0.,10:0.})
        chain = dict(j=joints, force={1:0.,2:0.,3:-.0003}, bend=True)
        d = dict(chains={1:chain}, guards={1:{1:1,2:"head"}},
                 localBones={s:local(s) for s in range(2,8)})
        for label in ("", "strand", "hair"):
            trial = deepcopy(d)
            trial["localBones"][5][6] = label
            trial["metadata"] = 99
            pairs = []
            self.assertEqual(supplement(trial,weights,pairs,(),rest),1)
            self.assertEqual(trial["chains"][1],chain)
            self.assertEqual(trial["chains"][2]["j"][2][8],1.)
            self.assertEqual(trial["chains"][2]["j"][2][3],.27)
            self.assertEqual(pairs,[([5,6,7],[2,3,4])])
            self.assertEqual(supplement(trial,weights,rest=rest),0)
        for issue in ("biased", "partial", "ambiguous", "unknown", "linked", "missing", "tilted", "near"):
            trial = deepcopy(d)
            trial["localBones"][5][6] = "hair"
            ref = trial["chains"][1]
            pos = deepcopy(rest)
            if issue=="biased": ref["force"][1] = .01
            if issue=="partial":
                trial["cols"] = {1:{},2:{}}
                ref["j"][2][7] = {1:1}
            if issue=="ambiguous": trial["chains"][2] = deepcopy(ref)
            if issue=="unknown": ref["j"][2][11] = "HINGE"
            if issue=="tilted": ref["j"][2][8] = -.9
            if issue=="near": pos[4][1] = .006
            before = deepcopy(trial)
            with self.subTest(issue=issue):
                self.assertEqual(supplement(trial,weights-{3} if issue=="missing" else weights,
                                            linked={3} if issue=="linked" else (),rest=pos),0)
                self.assertEqual(trial,before)
