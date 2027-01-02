"""KKBP-only export corrections. Input is Blender's temporary, uncompressed GLB."""
import json
import struct
import re
import zlib


def _png(rgb):
    def chunk(tag, payload):
        return struct.pack(">I",len(payload)) + tag + payload + struct.pack(">I",zlib.crc32(tag+payload))
    header = struct.pack(">IIBBBBB",rgb.shape[1],rgb.shape[0],8,6 if rgb.shape[2]==4 else 2,0,0,0)
    # Blender pixel buffers start at the lower left. PNG scanlines start at the top.
    scanlines = b"".join(b"\0"+row.tobytes() for row in rgb[::-1])
    return b"\x89PNG\r\n\x1a\n"+chunk(b"IHDR",header)+chunk(b"IDAT",zlib.compress(scanlines,3))+chunk(b"IEND",b"")


def _composite(bottom, top):
    import numpy as np
    if bottom.shape != top.shape or not np.all(bottom[:,:,3] == 1):
        return None
    alpha = top[:,:,3:]
    if not (0 < alpha.min() == alpha.max() < 1):
        return None
    # Blender byte-backed sRGB images expose encoded RGB in image.pixels.
    def decode(rgb):
        return np.where(rgb<=.04045,rgb/12.92,((rgb+.055)/1.055)**2.4)
    linear = np.clip(decode(bottom[:,:,:3])*(1-alpha)+decode(top[:,:,:3])*alpha,0,1)
    srgb = np.where(linear <= .0031308, linear*12.92, 1.055*linear**(1/2.4)-.055)
    return np.rint(255*srgb).astype(np.uint8)


def _hair_color(base, overlay):
    """Resolve a duplicated light/shade pair for the fixed-light preview."""
    import numpy as np
    if base.shape != overlay.shape:
        return None
    a,b = base[:,:,3],overlay[:,:,3]
    peak = b.max()
    if not .5 < peak < 1 or a.max()<.99:
        return _composite(base,overlay)
    lit = (a>.95)&(b>=peak-.01)
    if lit.mean()<.02:
        return None
    if ((b>.5)&(a<.1)).mean()>.001:
        return None
    # Prefer the light variant where an almost opaque shade pass suppresses it.
    if np.mean(base[:,:,:3][lit])-np.mean(overlay[:,:,:3][lit]) < .10:
        return _composite(base,overlay)
    rgb=base[:,:,:3].copy()
    if b.min()==peak and a.min()==1:
        return np.rint(255*rgb).astype(np.uint8)
    # A black matte is only removable with independent cutout evidence.
    black=(a>.5)&(rgb.max(axis=2)<.02)
    if black.mean()<.01 or (b[black]<.05).mean()<.98 or (b<.01).mean()<.1:
        return None
    coverage=np.minimum(a,b/peak)
    return np.rint(255*np.dstack((rgb,coverage))).astype(np.uint8)


def _raw_matte(rgba, source):
    """A black fringe can be intentional. Require the matching original to disprove it."""
    import numpy as np
    dark = rgba[:,:,:3].max(axis=2)<.025
    black = dark & (rgba[:,:,3]>.5)
    bright = (rgba[:,:,:3].min(axis=2)>.5) & (rgba[:,:,3]>.5)
    if black.mean()<.005 or bright.mean()<.025:
        return None
    if source is None:
        return True
    if source.shape!=black.shape or (source[black]<.05).mean()<.9 or (source[bright]>.5).mean()<.9:
        return None
    return dark & (source<.05) & (rgba[:,:,3]>0)


def original_masks(bindings, source, dependencies=None):
    """Resolve a companion bundle only when the packed light map matches byte for byte."""
    from pathlib import Path
    import bpy
    result, bundles = {}, {}
    roots = [(d/"KKBP Exports").resolve() for d in list(Path(source).parents)[:3]]
    for mat,image in bindings.items():
        if not mat.get("kkbp_id") or not image.packed_file:
            continue
        try:
            light = Path(bpy.path.abspath(image.filepath)).resolve()
            root = light.parent.parent
            if root.parent not in roots or light.parent.name!="textures":
                continue
            if dependencies is not None:
                dependencies.append(str(light))
            if not light.is_file():
                continue
            if root not in bundles:
                manifest = (root/"materials.json").resolve()
                if manifest.parent!=root:
                    continue
                if dependencies is not None:
                    dependencies.append(str(manifest))
                bundles[root]=json.loads(manifest.read_text("utf-8-sig"))["materials"]
            matches=[m for m in bundles[root] if m["id"]==mat["kkbp_id"] and m.get("blend_mode") in ("cutout","alpha")]
            if len(matches)!=1:
                continue
            maps=[t for t in matches[0]["textures"] if t.get("role")=="main" and t.get("file")]
            original=[t for t in maps if not t.get("variant")]
            baked=[t for t in maps if t.get("variant")=="light"]
            if len(original)!=1 or len(baked)!=1 or (root/baked[0]["file"]).resolve()!=light:
                continue
            if any(original[0].get(k)!=baked[0].get(k) for k in ("scale","offset","raw")):
                continue
            raw=(root/original[0]["file"]).resolve()
            if raw.parent!=light.parent or raw.suffix.lower()!=".png":
                continue
            if dependencies is not None:
                dependencies.append(str(raw))
            if not raw.is_file():
                continue
            if light.stat().st_size!=image.packed_file.size or light.read_bytes()!=image.packed_file.data:
                continue
            result[mat.name]=(raw,tuple(image.size),matches[0]["blend_mode"],
                              matches[0].get("floats",{}).get("_Cutoff"))
        except (KeyError,TypeError,ValueError,OSError,RuntimeError):
            continue
    return result


def _original_alpha(entry, size):
    import bpy
    import numpy as np
    path,original_size=entry[:2]
    raw=None
    try:
        raw=bpy.data.images.load(str(path),check_existing=False)
        if tuple(raw.size)!=original_size or raw.channels!=4:
            return None
        if tuple(raw.size)!=tuple(size):
            raw.scale(*size)
        pixels=np.empty(len(raw.pixels),dtype=np.float32)
        raw.pixels.foreach_get(pixels)
        return pixels.reshape(size[1],size[0],4)[:,:,3].copy()
    except (RuntimeError,OSError,ValueError):
        return None
    finally:
        if raw is not None:
            bpy.data.images.remove(raw)


def _garment_alpha(alpha, source, mode, cutoff):
    """Validate coverage before using an external matte. Some KKBP variants repack UVs."""
    import numpy as np
    if source is None or source.shape!=alpha.shape or not np.isfinite(source).all():
        return None
    solid = alpha >= .5
    original = source >= .5
    union = np.count_nonzero(solid | original)
    if not union or np.count_nonzero(solid & original) < .85*union:
        return None
    if mode=="cutout" and isinstance(cutoff,(int,float)) and 0 < cutoff < 1:
        return (alpha >= cutoff).astype(alpha.dtype)
    if mode=="alpha":
        # Reject the low-opacity baked fringe ONLY where the original was transparent.
        noise = (source==0) & (alpha>0) & (alpha<=.15)
        if noise.any():
            return np.where(noise,0,alpha)
    return None


def _cutout_noise(rgba):
    """Keep soft edges and translucent panels. Reject low black haze on binary cutouts."""
    import numpy as np
    a=rgba[:,:,3]
    if (a<.01).mean()<.25 or (a>.99).mean()<.05 or ((a>.25)&(a<.95)).mean()>.012:
        return None
    noise=(a>0)&(a<.25)&(rgba[:,:,:3].max(axis=2)<.025)
    if noise.mean()<.03:
        return None
    solid=a>=.25
    for axis in (0,1):
        solid=solid | np.roll(solid,1,axis) | np.roll(solid,-1,axis)
    return noise & ~solid


def _iris_depth(iris, white, faces):
    """Project an intersecting iris just in front of the sclera in KKBP Y-up space."""
    import numpy as np
    width = np.ptp(white[:,0])
    if not .01 < width < .09 or len(faces)>4096 or len(iris)>4096:
        return None
    depth = np.full(len(iris),-np.inf)
    for a,b,c in white[faces]:
        u,v = b-a,c-a
        det = u[0]*v[1]-v[0]*u[1]
        if abs(det)<1e-11:
            continue
        p = iris-a
        x = (p[:,0]*v[1]-p[:,1]*v[0])/det
        y = (p[:,1]*u[0]-p[:,0]*u[1])/det
        inside = (x>=0)&(y>=0)&(x+y<=1)
        depth[inside] = np.maximum(depth[inside],a[2]+x[inside]*u[2]+y[inside]*v[2])
    hit = np.isfinite(depth)
    delta = depth-iris[:,2]
    if hit.sum()<len(iris)*.2 or (delta>0).sum()<3 or np.max(delta)>width*.2:
        return None
    result = iris.copy()
    result[:,2] += np.maximum(0,delta+width*.008)
    return result


def _pairs_match(a,b,read,bind):
    import numpy as np
    if a.get("targets") or b.get("targets") or a.get("mode",4)!=4 or b.get("mode",4)!=4:
        return False
    left,right = a["attributes"],b["attributes"]
    if left.keys()!=right.keys() or not {"POSITION","TEXCOORD_0","WEIGHTS_0","JOINTS_0"} <= left.keys():
        return False
    if not np.array_equal(read(a["indices"]),read(b["indices"])):
        return False
    for key in left:
        x,y=read(left[key]),read(right[key])
        if key=="JOINTS_0":
            live=read(left["WEIGHTS_0"])>0
            if not np.array_equal(bind[x[live]],bind[y[live]]):
                return False
        elif not np.array_equal(x,y):
            return False
    return True



def _cuff_joints(names, parents, origins, positions, joints, weights):
    """Recover a remote accessory arm chain only at one unambiguous wrist."""
    import numpy as np
    active = np.unique(joints[weights > 0])
    if not 2 <= len(active) <= 3 or not np.isfinite(positions).all():
        return None
    roles = {}
    suffixes = set()
    for k in active:
        m = re.fullmatch(r"(arm|elbow|wrist)(_[lr](?:_\d+)?)", names[k].lower())
        if not m or m[1] in roles:
            return None
        roles[m[1]] = int(k)
        suffixes.add(m[2])
    if len(suffixes) != 1 or not {"elbow","wrist"} <= roles.keys():
        return None
    if parents[roles["wrist"]] != roles["elbow"] or ("arm" in roles and parents[roles["elbow"]] != roles["arm"]):
        return None
    candidates = []
    for side in ("L","R"):
        keys = ["cf_j_"+k+"_"+side for k in ("arm00","forearm01","hand")]
        if any(names.count(k) != 1 for k in keys):
            continue
        arm, elbow, hand = [names.index(k) for k in keys]
        if parents[hand] != elbow or parents[elbow] != arm:
            continue
        length = np.linalg.norm(origins[hand]-origins[elbow])
        if length < 1e-6:
            continue
        distance = np.linalg.norm(positions-origins[hand],axis=1)
        if distance.max() > .85*length or np.median(distance) > .45*length:
            continue
        if np.min(np.linalg.norm(origins[active]-origins[hand],axis=1)) < 2*length:
            continue
        candidates.append(dict(arm=arm,elbow=elbow,wrist=hand))
    if len(candidates) != 1:
        return None
    result = joints.astype("<u2")
    for role, old in roles.items():
        result[joints==old] = candidates[0][role]
    return result


def _conforms(points, body, min_span=.25):
    """Compare vertex positions, not UVs. Body wraps may use a different atlas."""
    import numpy as np
    if len(points)<128 or len(body)<128:
        return False
    span = np.ptp(body[:,1])
    if span <= 0 or np.ptp(points[:,1]) < min_span*span:
        return False
    # Bounded sample, with a small tolerance for the cloth's outward offset.
    samples = points[np.linspace(0,len(points)-1,128,dtype=int)]
    limit = (.0015*span)**2
    return sum(np.min(np.sum((body-x)**2,axis=1)) < limit for x in samples) >= 104


def _skin_clearance(points, normals, body, height):
    import numpy as np
    if height<=0 or len(points)<128 or not len(body):
        return 0.
    sample = np.linspace(0,len(points)-1,64,dtype=int)
    nearest = np.array([body[np.argmin(np.sum((body-x)**2,axis=1))] for x in points[sample]])
    delta = points[sample]-nearest
    signed = (delta*normals[sample]).sum(axis=1)
    near = (np.linalg.norm(delta,axis=1)<height*.0015) & (signed>=-height*.00002)
    if near.sum()<52 or np.median(signed[near])>=height*.0006:
        return 0.
    return height*.00065


def _solid_interior(alpha):
    """Only fill near-solid interiors, never the transition into cutouts or lace."""
    import numpy as np
    dense = alpha >= .86
    if dense.mean() < .15 or (alpha >= .99).mean() < .1:
        return None
    inside = dense.copy()
    for axis in (0,1):
        inside &= np.roll(dense,1,axis) & np.roll(dense,-1,axis)
    return inside & (alpha < 1)


def _visible_faces(alpha, uv, faces):
    """Conservatively reject only UV boxes below the target dither floor."""
    import numpy as np
    # The temporary glTF UVs and PNG rows start at the top; Blender buffers start below.
    alpha = alpha[::-1]
    h,w = alpha.shape
    if not np.isfinite(uv).all() or not np.isfinite(alpha).all():
        return None
    # Include nearby bilinear samples and the entire triangle interior, not just corners.
    boxes = uv[faces] * [w,h]
    lo = np.floor(boxes.min(axis=1)).astype(np.int64)-2
    hi = np.ceil(boxes.max(axis=1)).astype(np.int64)+2
    safe = ((lo >= 0) & (hi <= [w,h])).all(axis=1)
    if not safe.any():
        return None
    integral = np.zeros((h+1,w+1),dtype=np.int32)
    integral[1:,1:] = alpha > 13/255
    integral.cumsum(axis=0,out=integral)
    integral.cumsum(axis=1,out=integral)
    x,y = lo[safe].T
    X,Y = hi[safe].T
    keep = ~safe
    keep[safe] = integral[Y,X]-integral[y,X]-integral[Y,x]+integral[y,x] > 0
    return keep if keep.any() and not keep.all() else None


def _coincident_panels(triangles, slots, names):
    """Report coincident material surfaces independently of texture or face order."""
    import numpy as np
    from collections import Counter, defaultdict
    from itertools import combinations
    if not len(triangles) or len(names)<2:
        return []
    scale = np.ptp(triangles.reshape(-1,3),axis=0).max()
    if not np.isfinite(scale) or scale<=0:
        return []
    # Use centroids only for broad phase. Check all corners, including opposite winding.
    tol = scale * 3e-5
    buckets = defaultdict(list)
    counts = Counter(map(int,slots))
    hits = Counter()
    for shift in (0.,.5):
        buckets.clear()
        seen = set()
        keys = np.floor(triangles.mean(axis=1)/(tol*8)+shift).astype(np.int64)
        for i,key in enumerate(map(tuple,keys)):
            bucket = buckets[key]
            for j in bucket:
                if slots[i]==slots[j]:
                    continue
                pair = tuple(sorted((int(slots[i]),int(slots[j]))))
                if (i,pair) in seen or (j,pair) in seen:
                    continue
                delta = triangles[i,:,None,:]-triangles[j,None,:,:]
                close = (delta*delta).sum(axis=2)<=tol*tol
                if close.any(0).all() and close.any(1).all():
                    seen.update(((i,pair),(j,pair)))
            if len(bucket)<16:
                bucket.append(i)
        for pair,n in Counter(pair for _,pair in seen).items():
            hits[pair]=max(hits[pair],n//2)
    return [dict(materials=[names[a],names[b]],matched_faces=n,
                 smaller_fraction=round(n/min(counts[a],counts[b]),5),status="review")
            for (a,b),n in sorted(hits.items()) if n>=8 and n>=.05*min(counts[a],counts[b])]


def inspect_layers(objects):
    """Run on the original KKBP meshes before any material or texture changes."""
    import numpy as np
    findings = []
    for obj in objects:
        if obj.type!="MESH" or not obj.get("kkbp_key"):
            continue
        mesh = obj.data
        names = [s.name for s in obj.material_slots]
        if len(names)<2 or not mesh.polygons:
            continue
        mesh.calc_loop_triangles()
        points = np.empty(len(mesh.vertices)*3,dtype=np.float32)
        mesh.vertices.foreach_get("co",points)
        indices = np.empty(len(mesh.loop_triangles)*3,dtype=np.int32)
        slots = np.empty(len(mesh.loop_triangles),dtype=np.int32)
        mesh.loop_triangles.foreach_get("vertices",indices)
        mesh.loop_triangles.foreach_get("material_index",slots)
        valid = (slots>=0)&(slots<len(names))
        triangles = points.reshape(-1,3)[indices.reshape(-1,3)[valid]]
        for item in _coincident_panels(triangles,slots[valid],names):
            findings.append(dict(mesh=obj.name,**item))
    return findings


def _shell_matches(outer, inner, height):
    """Require the same UV layout, surface, normals and primary skin driver."""
    import numpy as np
    pos, uv, normal, driver = outer
    other, coords, direction, joint = inner
    if len(other)<128 or height<=0:
        return False
    lookup = {tuple(x):i for i,x in enumerate(uv)}
    pairs = [(lookup[tuple(x)],j) for j,x in enumerate(coords) if tuple(x) in lookup]
    if len(pairs)<.8*len(other):
        return False
    a,b = np.asarray(pairs).T
    close = np.linalg.norm(pos[a]-other[b],axis=1)<height*3e-5
    same = (normal[a]*direction[b]).sum(axis=1)>.95
    return np.count_nonzero(close & same & (driver[a]==joint[b])) >= .8*len(other)


def _shell_offsets(shells, height, pairs):
    """Separate a cutout garment over blended skin wraps. Keep each editable."""
    import numpy as np
    result = {}
    for i,(mode,surface,used) in enumerate(shells):
        if mode!="DITHERED":
            continue
        layers = [j for j,(blend,other,coverage) in enumerate(shells)
                  if blend=="BLENDED" and (i,j) in pairs and _shell_matches(surface,other,height)
                  and len(used & coverage)>=max(64,.15*min(len(used),len(coverage)))]
        if not layers:
            continue
        result[i] = height*.0012
        # An accent with a much smaller footprint may sit on a larger blended panel.
        for j in layers:
            _,detail,small = shells[j]
            if any((j,k) in pairs and len(small)<.6*len(shells[k][2]) and
                   len(small & shells[k][2])>.55*len(small) and
                   _shell_matches(shells[k][1],detail,height) for k in layers if k!=j):
                result[j] = height*.0005
    return result


def _open_panel(points, faces):
    """Ignore split UV/normal seams and test boundaries after transparent faces are removed."""
    import numpy as np
    if not len(faces) or not np.isfinite(points).all():
        return False
    ids = np.unique(points,axis=0,return_inverse=True)[1].reshape(-1)[faces]
    edges = np.concatenate([ids[:,[0,1]],ids[:,[1,2]],ids[:,[2,0]]])
    edges.sort(axis=1)
    edges = edges[edges[:,0]!=edges[:,1]]
    counts = np.unique(edges,axis=0,return_counts=True)[1]
    return np.count_nonzero(counts==1)>=3


def _supports_layer_fix(mesh, primitive):
    # The export-only blink stores relative POSITION deltas. Filtering indices
    # leaves vertex IDs intact, and a base iris offset carries through the blink.
    targets = primitive.get("targets")
    return (not targets or
            (mesh.get("extras", {}).get("targetNames") == ["HD2MM_KK_Blink"]
             and len(targets) == 1 and set(targets[0]) == {"POSITION"}))


def fix_export(path, images, roles=None, conflicts=(), originals=None, garments=(), panels=None):
    import numpy as np
    data=path.read_bytes()
    end=20+struct.unpack_from("<I",data,12)[0]
    doc=json.loads(data[20:end])
    binary=bytearray(data[end+8:])
    changes=[]
    def read(index):
        a=doc["accessors"][index]
        v=doc["bufferViews"][a["bufferView"]]
        dtype={5121:"u1",5123:"<u2",5125:"<u4",5126:"<f4"}.get(a["componentType"])
        if not dtype or "byteStride" in v or "sparse" in a:
            raise ValueError("unsupported accessor")
        n={"SCALAR":1,"VEC2":2,"VEC3":3,"VEC4":4,"MAT4":16}[a["type"]]
        offset=v.get("byteOffset",0)+a.get("byteOffset",0)
        return np.frombuffer(binary,dtype,count=a["count"]*n,offset=offset).reshape(-1,n).copy()

    def append(payload):
        binary.extend(b"\0"*(-len(binary)%4))
        doc["bufferViews"].append(dict(buffer=0,byteOffset=len(binary),byteLength=len(payload)))
        binary.extend(payload)
        return len(doc["bufferViews"])-1

    def name(p):
        return doc["materials"][p["material"]].get("name","") if "material" in p else ""

    def pixels(image):
        w,h=image.size
        a=np.empty(w*h*4,dtype=np.float32)
        image.pixels.foreach_get(a)
        return a.reshape(h,w,4)

    roles = roles or {}
    parent = {child:i for i,node in enumerate(doc["nodes"]) for child in node.get("children",[])}
    bodies = {}
    for mesh in doc.get("meshes",[]):
        for p in mesh["primitives"]:
            key,role,mode = roles.get(name(p),(None,None,None))
            if key and role=="body" and name(p) in images:
                bodies.setdefault(key,[]).append(p)

    for mi,mesh in enumerate(doc.get("meshes",[])):
        owners=[n for n in doc["nodes"] if n.get("mesh")==mi]
        if len(owners)!=1 or "skin" not in owners[0]:
            continue
        skin=doc["skins"][owners[0]["skin"]]
        parts=mesh["primitives"]
        if "inverseBindMatrices" not in skin:
            continue
        bind=read(skin["inverseBindMatrices"])
        joint_names = [doc["nodes"][i].get("name","") for i in skin["joints"]]
        local = {node:i for i,node in enumerate(skin["joints"])}
        parents = [local.get(parent.get(i),-1) for i in skin["joints"]]
        origins = None
        original_indices = {id(p):p.get("indices") for p in parts}
        for p in parts.copy():
            key,role,mode = roles.get(name(p),(None,None,None))
            if not key or name(p) not in images or not _supports_layer_fix(mesh,p) or p.get("mode",4)!=4:
                continue
            image = images[name(p)]
            at = p["attributes"]
            if role != "body" and {"WEIGHTS_0","JOINTS_0"} <= at.keys() and "JOINTS_1" not in at:
                if origins is None:
                    matrices = bind.reshape(-1,4,4)
                    if np.all(np.abs(np.linalg.det(matrices))>1e-12):
                        origins = np.linalg.inv(matrices)[:,3,:3]
                if origins is not None:
                    old = at["JOINTS_0"]
                    remap = _cuff_joints(joint_names,parents,origins,read(at["POSITION"]),read(old),read(at["WEIGHTS_0"]))
                    if remap is not None:
                        acc = dict(doc["accessors"][old],bufferView=append(remap.tobytes()),byteOffset=0,componentType=5123)
                        acc.pop("min",None)
                        acc.pop("max",None)
                        doc["accessors"].append(acc)
                        at["JOINTS_0"] = len(doc["accessors"])-1
                        changes.append(["accessory-arm",name(p)])
            if image.channels!=4 or min(image.size)<1 or max(image.size)>2048 or image.is_float:
                continue
            mat = doc["materials"][p["material"]]
            if mat.get("alphaMode","OPAQUE")=="OPAQUE" or role=="body":
                continue
            rgba = pixels(image)
            alpha = rgba[:,:,3]
            if not alpha.any() and len(parts)>1:
                parts.remove(p)
                changes.append(["invisible-layer",name(p)])
                continue
            entry = (originals or {}).get(name(p))
            info = mat.get("pbrMetallicRoughness",{}).get("baseColorTexture")
            corrected = None
            if (name(p) in garments and entry and info and image.colorspace_settings.name=="sRGB" and
                    (mode,entry[2]) in (("DITHERED","cutout"),("BLENDED","alpha")) and
                    ((alpha>0)&(alpha<=.15)).mean()>.005):
                source = _original_alpha(entry,image.size)
                corrected = _garment_alpha(alpha,source,*entry[2:])
                if corrected is not None:
                    changes.append(["garment-alpha",name(p),int((alpha!=corrected).sum())])
                    alpha[:] = corrected
            if mode=="DITHERED" and image.colorspace_settings.name=="sRGB":
                noise=_cutout_noise(rgba)
                if entry and entry[2]=="cutout" and _raw_matte(rgba,None):
                    source=_original_alpha(originals[name(p)],image.size)
                    matte=_raw_matte(rgba,source) if source is not None else None
                    if matte is not None:
                        noise=matte if noise is None else noise|matte
                        changes.append(["verified-matte",name(p),int(matte.sum())])
                if noise is not None and noise.any() and info:
                    alpha[noise]=0
                    corrected=alpha
                    changes.append(["cutout-noise",name(p),int(noise.sum())])
            if corrected is not None:
                view=append(_png(np.rint(np.clip(rgba,0,1)*255).astype(np.uint8)))
                doc["images"].append(dict(bufferView=view,mimeType="image/png",name="mask_"+name(p)))
                doc["textures"].append(dict(doc["textures"][info["index"]],source=len(doc["images"])-1))
                info["index"]=len(doc["textures"])-1
            if mode in ("DITHERED","BLENDED") and "indices" in p and "TEXCOORD_0" in at and alpha.min() <= 13/255:
                info = mat.get("pbrMetallicRoughness",{}).get("baseColorTexture",{})
                if not info or info.get("texCoord",0)!=0 or info.get("extensions"):
                    continue
                old = p["indices"]
                faces = read(old).reshape(-1,3)
                keep = _visible_faces(alpha,read(at["TEXCOORD_0"]),faces)
                if keep is not None:
                    kept = faces[keep]
                    acc = dict(doc["accessors"][old],bufferView=append(kept.tobytes()),byteOffset=0,
                               count=kept.size,min=[int(kept.min())],max=[int(kept.max())])
                    doc["accessors"].append(acc)
                    p["indices"] = len(doc["accessors"])-1
                    changes.append(["transparent-faces",name(p),int((~keep).sum())])
            if mode!="BLENDED" or len(bodies.get(key,[]))!=1 or image.colorspace_settings.name!="sRGB":
                continue
            tex = mat.get("pbrMetallicRoughness",{}).get("baseColorTexture")
            if not tex or sum(q.get("material")==p["material"] for m in doc["meshes"] for q in m["primitives"])!=1:
                continue
            fill = _solid_interior(alpha)
            if fill is None or not fill.any() or not _conforms(read(at["POSITION"]),read(bodies[key][0]["attributes"]["POSITION"])):
                continue
            alpha[fill] = 1
            view = append(_png(np.rint(np.clip(rgba,0,1)*255).astype(np.uint8)))
            doc["images"].append(dict(bufferView=view,mimeType="image/png",name="wrap_"+name(p)))
            doc["textures"].append(dict(doc["textures"][tex["index"]],source=len(doc["images"])-1))
            tex["index"]=len(doc["textures"])-1
            changes.append(["wrap-interior",name(p),int(fill.sum())])
        # Only compare pieces of the same skinned outfit, after transparent faces are culled.
        shells = {}
        for p in parts:
            key,role,mode = roles.get(name(p),(None,None,None))
            at = p["attributes"]
            if (not key or role=="body" or len(bodies.get(key,[]))!=1 or "indices" not in p
                    or p.get("targets") or p.get("mode",4)!=4 or mode not in ("DITHERED","BLENDED")
                    or not {"NORMAL","TEXCOORD_0","JOINTS_0","WEIGHTS_0"} <= at.keys()):
                continue
            pos = read(at["POSITION"])
            if len(pos)<128:
                continue
            body = read(bodies[key][0]["attributes"]["POSITION"])
            if not _conforms(pos, body, min_span=.15):
                continue
            uv = read(at["TEXCOORD_0"])
            weights = read(at["WEIGHTS_0"])
            driver = read(at["JOINTS_0"])[np.arange(len(pos)),weights.argmax(axis=1)]
            active = set(map(tuple,uv[np.unique(read(p["indices"]))]))
            shells.setdefault(key,[]).append((p,mode,(pos,uv,read(at["NORMAL"]),driver),active))
        if panels is not None:
            fitted = {id(item[0]) for items in shells.values() for item in items}
            for p in parts:
                indices = p.get("indices")
                if (name(p) not in garments or id(p) in fitted or indices is None or p.get("targets")
                        or p.get("mode",4)!=4 or not doc["materials"][p["material"]].get("doubleSided")):
                    continue
                if _open_panel(read(p["attributes"]["POSITION"]),read(indices).reshape(-1,3)):
                    panels.add(name(p))
        for key,items in shells.items():
            body = read(bodies[key][0]["attributes"]["POSITION"])
            height = np.ptp(body[:,1])
            pairs = {(i,j) for i,first in enumerate(items) for j,second in enumerate(items)
                     if i!=j and any(set(c["materials"])=={name(first[0]),name(second[0])}
                                     for c in conflicts)}
            offsets = _shell_offsets([item[1:] for item in items],height,pairs)
            for i,(piece,_,(pos,_,normal,_),_) in enumerate(items):
                if name(piece) not in garments:
                    continue
                # Keep the whole stack together. Only raise fitted layers already facing
                # outwards within the skin's depth tolerance, never loose garment panels.
                lift = _skin_clearance(pos,normal,body,height)
                if lift:
                    offsets[i] = offsets.get(i,0) + lift
            for i,gap in offsets.items():
                p,_,(pos,_,normal,_),_ = items[i]
                moved = (pos+normal*gap).astype("<f4")
                at = p["attributes"]
                acc = dict(doc["accessors"][at["POSITION"]],bufferView=append(moved.tobytes()),
                           byteOffset=0,min=moved.min(0).tolist(),max=moved.max(0).tolist())
                doc["accessors"].append(acc)
                at["POSITION"] = len(doc["accessors"])-1
                changes.append(["shell-spacing",name(p),float(gap)])
        for conflict in conflicts:
            pair = [p for p in parts if name(p) in conflict["materials"] and name(p) in images
                    and "hair" in name(p).lower() and "indices" in p]
            if len(pair)!=2 or conflict["smaller_fraction"]<.99:
                continue
            a,b=pair
            base,over=images[name(a)],images[name(b)]
            if tuple(base.size)!=tuple(over.size) or max(base.size)>2048 or min(base.size)<1:
                continue
            if any(i.channels!=4 or i.is_float or i.colorspace_settings.name!="sRGB" for i in (base,over)):
                continue
            if not _pairs_match(dict(a,indices=original_indices[id(a)]),
                                dict(b,indices=original_indices[id(b)]),read,bind):
                continue
            if sum(q.get("material")==a["material"] for m in doc["meshes"] for q in m["primitives"])!=1:
                continue
            rgb=_hair_color(pixels(base),pixels(over))
            if rgb is None:
                continue
            mat=doc["materials"][a["material"]]
            tex=mat.get("pbrMetallicRoughness",{}).get("baseColorTexture")
            if not tex:
                continue
            view=append(_png(rgb))
            doc["images"].append(dict(bufferView=view,mimeType="image/png",name="baked_"+name(a)))
            doc["textures"].append(dict(doc["textures"][tex["index"]],source=len(doc["images"])-1))
            tex["index"]=len(doc["textures"])-1
            mat["alphaMode"]="OPAQUE" if rgb.shape[2]==3 else "BLEND"
            parts.remove(b)
            conflict["status"]="hair-composite"
            changes.append(["hair-composite",name(a),name(b)])

        whites=[p for p in parts if name(p).startswith("cf_m_sirome") and name(p) in images]
        for p in parts:
            if not name(p).startswith("cf_m_hitomi") or name(p) not in images or not _supports_layer_fix(mesh,p):
                continue
            old=p["attributes"]["POSITION"]
            eye=read(old)
            matches=[w for w in whites if np.linalg.norm(read(w["attributes"]["POSITION"]).mean(0)-eye.mean(0))<.015]
            if len(matches)!=1:
                continue
            white=matches[0]
            moved=_iris_depth(eye,read(white["attributes"]["POSITION"]),read(white["indices"]).reshape(-1,3))
            if moved is None:
                continue
            view=append(moved.tobytes())
            doc["accessors"].append(dict(doc["accessors"][old],bufferView=view,byteOffset=0,
                                         min=moved.min(0).tolist(),max=moved.max(0).tolist()))
            p["attributes"]["POSITION"]=len(doc["accessors"])-1
            changes.append(["iris-depth",name(p),float(np.max(moved[:,2]-eye[:,2]))])
    offsets = {c[1]:c[2] for c in changes if c[0]=="shell-spacing"}
    hidden = {c[1] for c in changes if c[0]=="invisible-layer"}
    for conflict in conflicts:
        a,b = conflict["materials"]
        if a in hidden or b in hidden:
            conflict["status"]="invisible-layer"
        elif offsets.get(a,0)!=offsets.get(b,0):
            conflict.update(status="spaced",offsets=[offsets.get(a,0),offsets.get(b,0)])
    if changes:
        doc["buffers"][0]["byteLength"]=len(binary)
        binary.extend(b"\0"*(-len(binary)%4))
        header=json.dumps(doc,separators=(",",":")).encode()
        header+=b" "*(-len(header)%4)
        path.write_bytes(struct.pack("<4sIIII",b"glTF",2,28+len(header)+len(binary),len(header),0x4E4F534A)
                         +header+struct.pack("<II",len(binary),0x004E4942)+binary)
    return changes



def _coverage(mask, width, height):
    import numpy as np
    # Red controls visibility in KK/KKS. Treat mask values as data, never tint the RGB.
    h,w = mask.shape[:2]
    coverage = mask[:,:,0]*mask[:,:,3]
    if (w,h)==(width,height):
        return coverage
    if w%width == 0 and h%height == 0:
        return coverage.reshape(height,h//height,width,w//width).mean(axis=(1,3))
    x = np.minimum(w-1, ((np.arange(width)+.5)*w/width).astype(int))
    y = np.minimum(h-1, ((np.arange(height)+.5)*h/height).astype(int))
    return coverage[np.ix_(y,x)]


def apply_outfit_masks(visible, export_nodes):
    """Only touch temporary export nodes for a single visible outfit of the same character."""
    import numpy as np
    changes=[]
    for obj in visible:
        key=obj.get("kkbp_key")
        if not key or obj.get("kkbp_role")!="body" or obj.get("kkbp_game") not in ("KK","KKS"):
            continue
        outfits={int(o["kkbp_outfit"]) for o in visible if o.get("kkbp_key")==key
                 and o.get("kkbp_role")=="outfit" and str(o.get("kkbp_outfit")).isdigit()}
        if len(outfits)!=1:
            changes.append(["skip","ambiguous-outfit"])
            continue
        number=next(iter(outfits))
        for slot in obj.material_slots:
            mat=slot.material
            if mat not in export_nodes or mat.get("kkbp_role")!="body":
                continue
            node=mat.node_tree.nodes.get("tex.alpha_mask")
            mask=node.image if node and node.type=="TEX_IMAGE" else None
            stored=mat.get("kkbp_outfit_textures")
            if stored:
                variants=stored.get("slots",{}).get("alpha_mask",{})
                if variants:
                    entry=variants.get(f"{number:02d}") or variants.get(str(number))
                    if not entry or tuple(entry.get("offset",(0,0)))!=(0,0) or tuple(entry.get("scale",(1,1)))!=(1,1):
                        changes.append(["skip",mat.name,"unknown-mapping"])
                        continue
                    mask=entry.get("image")
            if mask is None or mask.source!="FILE" or mask.channels!=4 or not 0<max(mask.size)<=4096:
                continue
            base=export_nodes[mat].image
            w,h=base.size
            if base.channels!=4 or min(w,h)<1 or max(w,h)>4096:
                continue
            raw=np.empty(len(mask.pixels),dtype=np.float32)
            mask.pixels.foreach_get(raw)
            coverage=_coverage(raw.reshape(mask.size[1],mask.size[0],4),w,h)
            del raw
            if coverage.min()>=.999 or coverage.max()<.5:
                changes.append(["skip",mat.name,"empty-or-constant"])
                continue
            rgba=np.empty(len(base.pixels),dtype=np.float32)
            base.pixels.foreach_get(rgba)
            rgba[3::4]*=coverage.ravel()
            image=base.copy()
            if tuple(image.size)!=(w,h):
                image.scale(w,h)
            image.alpha_mode="STRAIGHT"
            image.file_format="PNG"
            image.pixels.foreach_set(rgba)
            image.update()
            image.pack()
            export_nodes[mat].image=image
            changes.append(["body-mask",mat.name,number,mask.name,int((coverage<.5).sum())])
    return changes
