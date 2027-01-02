"""KKBP export regressions. No Blender install or character assets required."""
import unittest, struct, json, tempfile
from types import SimpleNamespace
import runpy
from pathlib import Path

import numpy as np

root = Path(__file__).resolve().parents[1]
scripts = root / "HD2SourceModel" if (root/"HD2SourceModel").is_dir() else root/"scripts"
layers = runpy.run_path(str(scripts/"kkbp_layers.py"))


class ExportLayers(unittest.TestCase):
    def test_open_panel_checks_geometric_edges_not_uv_seams(self):
        panel=layers["_open_panel"]
        xyz=np.array([[0,0,0],[1,0,0],[0,1,0],[0,0,1],[0,0,0]])
        faces=np.array([[0,1,2],[4,3,1],[1,3,2],[2,3,0]])
        self.assertFalse(panel(xyz,faces))
        self.assertTrue(panel(xyz,faces[:-1]))
        self.assertFalse(panel(xyz,np.array([[0,1,2],[2,1,4]])))

    def test_cloth_matte_keeps_authored_transparency_and_rejects_wrong_uv(self):
        fix=layers["_garment_alpha"]
        baked=np.array([[.08,.08,.35,.45,1.,.9]])
        raw=np.array([[0.,.08,.35,.45,1.,1.]])
        np.testing.assert_array_equal(fix(baked,raw,"alpha",.1),[[0.,.08,.35,.45,1.,.9]])
        np.testing.assert_array_equal(fix(baked,raw,"cutout",.4),[[0,0,0,1,1,1]])
        self.assertIsNone(fix(baked,raw[:,::-1],"cutout",.5))
        self.assertIsNone(fix(baked,None,"alpha",.5))
        self.assertIsNone(fix(baked,raw,"cutout",None))

    def test_skin_clearance_requires_near_outward_wrap(self):
        gap=layers["_skin_clearance"]
        body=np.zeros((128,3))
        body[:,1]=np.linspace(0,1,128)
        normals=np.tile([0,0,1.],(128,1))
        self.assertGreater(gap(body+normals*.0003,normals,body,1.),0)
        self.assertEqual(gap(body-normals*.0003,normals,body,1.),0)
        self.assertEqual(gap(body+normals*.001,normals,body,1.),0)

    def test_black_ornament_needs_original_mask_evidence(self):
        rgba=np.ones((40,40,4))
        rgba[:10,:,:3]=0
        original=np.ones((40,40))
        check=layers["_raw_matte"]
        self.assertIsNone(check(rgba,original))
        original[:10]=0
        original[1,1]=1
        mask=check(rgba,original)
        self.assertTrue(mask[1,2])
        self.assertFalse(mask[1,1])
        self.assertFalse(mask[11,1])
        self.assertIsNone(check(rgba,np.zeros((40,40))))

    def test_hair_matte_requires_corresponding_transparency(self):
        base=np.ones((32,32,4))
        shade=np.full_like(base,.35)
        shade[:,:,3]=.88
        base[:10,:,:3]=0
        shade[:10,:,3]=0
        fixed=layers["_hair_color"](base,shade)
        self.assertTrue(np.all(fixed[:10,:,3]==0))
        self.assertTrue(np.all(fixed[10:]==255))
        # A dark strand covered by both maps cannot be dropped as a black matte.
        shade[:8,:,3]=.88
        self.assertIsNone(layers["_hair_color"](base,shade))

    def test_cutout_preserves_fringe_and_translucent_fabric(self):
        rgba=np.zeros((48,48,4))
        rgba[12:,:,3]=.08
        rgba[24:]=1
        mask=layers["_cutout_noise"](rgba)
        self.assertTrue(mask[17,1])
        self.assertFalse(mask[23,1])
        self.assertFalse(mask[25,1])
        rgba[14:22,:,3]=.4
        self.assertIsNone(layers["_cutout_noise"](rgba))

    def test_preflight_matches_faces_not_just_centroids(self):
        rng=np.random.default_rng(9)
        a=rng.random((50,3,3))
        b=a[:,::-1]+1e-6
        c=a.mean(axis=1,keepdims=True)*2-a
        findings=layers["_coincident_panels"](np.concatenate((a,b,c)),np.repeat([0,1,2],50),
                                              ["cloth","overlay","other"])
        self.assertEqual(len(findings),1)
        self.assertEqual(findings[0]["materials"],["cloth","overlay"])
        self.assertEqual(findings[0]["matched_faces"],50)
        self.assertEqual(findings[0]["status"],"review")

    def test_layer_order_requires_preflight_and_matching_skin(self):
        rng=np.random.default_rng(12)
        xyz=rng.random((300,3))
        uv=rng.random((300,2))
        normal=np.tile([0.,0.,1.],(300,1))
        driver=np.ones(300)
        surface=(xyz,uv,normal,driver)
        full=set(map(tuple,uv))
        accent=set(map(tuple,uv[:90]))
        shells=[("DITHERED",surface,full),("BLENDED",surface,full),("BLENDED",surface,accent)]
        pairs={(0,1),(0,2),(2,1)}
        offsets=layers["_shell_offsets"]
        self.assertEqual(offsets(shells,1.,pairs),{0:.0012,2:.0005})
        self.assertEqual(offsets(shells,1.,set()),{})
        for other in [(xyz+.01,uv,normal,driver),(xyz,uv+.1,normal,driver),
                      (xyz,uv,-normal,driver),(xyz,uv,normal,driver+1)]:
            self.assertEqual(offsets([shells[0],("BLENDED",other,full)],1.,pairs),{})
        self.assertEqual(offsets([shells[1],shells[2]],1.,pairs),{})

    def cuff(self, side, remote, duplicate=False, broken=False):
        names = ["Arm_L_3","Elbow_L_3","Wrist_L_3"] + ["helper"]*255
        origins = [[remote,0,0]]*len(names)
        parents = [-1,0,-1 if broken else 1]+[-1]*255
        for sign, letter in [(1,"L"),(-1,"R")]:
            first = len(names)
            names.extend("cf_j_"+k+"_"+letter for k in ["arm00","forearm01","hand"])
            origins.extend([[sign*x,0,0] for x in [1.,3.,5.]])
            parents.extend([-1,first,first+1])
        if duplicate:
            names[4]="cf_j_hand_L"
        pts = np.array([[side*5,.1,.1],[side*4.8,.1,-.1]])
        return layers["_cuff_joints"](names,parents,np.array(origins),pts,
                      np.array([[1,2,0,0],[2,1,0,0]],dtype="u1"),np.array([[.9,.1,0,0],[.8,.2,0,0]]))

    def test_wrist_uses_location_and_wide_indices(self):
        for side,start in [(1,259),(-1,262)]:
            result = self.cuff(side,30)
            np.testing.assert_array_equal(result[:,:2],[[start,start+1],[start+1,start]])
            self.assertEqual(result.dtype,np.dtype("<u2"))

    def test_local_unknown_or_ambiguous_chain_is_untouched(self):
        self.assertIsNone(self.cuff(1,5))
        self.assertIsNone(self.cuff(1,30,duplicate=True))
        self.assertIsNone(self.cuff(1,30,broken=True))
        self.assertIsNone(self.cuff(0,30))

    def test_cutout_keeps_interior_detail_and_wrap(self):
        alpha=np.zeros((100,100))
        alpha[59,40]=1
        uv=np.array([[.2,.2],[.8,.2],[.2,.8],[.1,.1],[.13,.1],[.1,.13],[-.1,0]])
        indices=np.array([[0,1,2],[3,4,5],[6,4,5]])
        np.testing.assert_array_equal(layers["_visible_faces"](alpha,uv,indices),[True,False,True])
        alpha[88,11]=.12
        self.assertIsNone(layers["_visible_faces"](alpha,uv,indices))

    def test_shared_index_buffer_not_mutated(self):
        for blink in (False, True):
            with self.subTest(blink=blink):
                self.check_cutout(blink)

    def test_other_morph_layouts_stay_protected(self):
        allowed = layers["_supports_layer_fix"]
        mesh = dict(extras=dict(targetNames=["HD2MM_KK_Blink"]))
        self.assertFalse(allowed({}, dict(targets=[{"POSITION": 2}])))
        self.assertFalse(allowed(mesh, dict(targets=[{"POSITION": 2, "NORMAL": 3}])))
        self.assertFalse(allowed(mesh, dict(targets=[{"POSITION": 2}, {"POSITION": 3}])))

    def check_cutout(self, blink):
        # Two materials share geometry. Only the first has a cutout.
        arrays = [np.eye(4,dtype="<f4"),np.arange(6,dtype="<u2"),
                  np.array([[.1,.1],[.2,.1],[.1,.2],[.6,.6],[.7,.6],[.6,.7]],dtype="<f4")]
        binary = b""
        doc = dict(nodes=[dict(mesh=0,skin=0),dict(name="Root")],
                   meshes=[dict(primitives=[dict(material=i,indices=1,attributes=dict(TEXCOORD_0=2)) for i in range(2)])],
                   skins=[dict(joints=[1],inverseBindMatrices=0)],buffers=[{}],
                   materials=[dict(name=n,alphaMode="BLEND",pbrMetallicRoughness=dict(baseColorTexture=dict(index=0)))
                              for n in ("a","b")],bufferViews=[],accessors=[])
        if blink:
            arrays.extend([np.zeros((6,3),dtype="<f4"),np.ones((6,3),dtype="<f4")])
            doc["meshes"][0]["extras"] = dict(targetNames=["HD2MM_KK_Blink"])
            for primitive in doc["meshes"][0]["primitives"]:
                primitive["attributes"]["POSITION"] = 3
                primitive["targets"] = [dict(POSITION=4)]
        for i,(array,kind) in enumerate(zip(arrays,["MAT4","SCALAR","VEC2","VEC3","VEC3"])):
            doc["bufferViews"].append(dict(buffer=0,byteOffset=len(binary),byteLength=array.nbytes))
            binary+=array.tobytes()
            doc["accessors"].append(dict(bufferView=i,componentType=5123 if i==1 else 5126,
                                         count=1 if i==0 else 6,type=kind))
        doc["buffers"][0]["byteLength"]=len(binary)
        header=json.dumps(doc).encode()
        header+=b" "*(-len(header)%4)
        data=struct.pack("<4sIIII",b"glTF",2,28+len(header)+len(binary),len(header),0x4E4F534A)
        data+=header+struct.pack("<II",len(binary),0x004E4942)+binary
        rgba=np.ones((64,64,4),dtype="f")
        rgba[32:,:,3]=0
        image=SimpleNamespace(size=(64,64),channels=4,is_float=False,colorspace_settings=SimpleNamespace(name="sRGB"),
                              pixels=SimpleNamespace(foreach_get=lambda out: np.copyto(out,rgba.ravel())))
        for mode in ("DITHERED","BLENDED"):
            with tempfile.TemporaryDirectory() as directory:
                path=Path(directory)/"case.glb"
                path.write_bytes(data)
                changes=layers["fix_export"](path,{"a":image},{"a":("actor",None,mode)})
                self.assertEqual(changes,[["transparent-faces","a",1]])
                output=path.read_bytes()
                size=struct.unpack_from("<I",output,12)[0]
                result=json.loads(output[20:20+size])
                first,second=result["meshes"][0]["primitives"]
                self.assertEqual(result["accessors"][first["indices"]]["count"],3)
                self.assertEqual(second["indices"],1)
                if blink:
                    self.assertEqual(first["targets"],[dict(POSITION=4)])
                    self.assertEqual(first["attributes"]["POSITION"],3)
                self.assertEqual(output[28+size:28+size+len(binary)],binary)

    def test_body_wrap_and_separate_object(self):
        body=np.random.default_rng(50).random((350,3))
        self.assertTrue(layers["_conforms"](body+.0005,body))
        self.assertFalse(layers["_conforms"](body+.1,body))
        self.assertFalse(layers["_conforms"](body[:12],body))

    def test_wrap_keeps_lace_boundary_and_sheer_alpha(self):
        a=np.ones((32,32))
        a[:20]=.9
        a[5,5]=0
        a[8,8]=.45
        fill=layers["_solid_interior"](a)
        self.assertTrue(fill[12,12])
        self.assertFalse(fill[5,6] or fill[5,5] or fill[8,8])
        self.assertIsNone(layers["_solid_interior"](a*.5))


if __name__=="__main__":
    unittest.main()
