"""Bind sparse, final Unit-local blink deltas to every render LOD."""
import hashlib
import json

import numpy as np

CHANNEL = hashlib.sha256(b"HD2ModManager/KKBP/Eye Closed").hexdigest()[:32]


def records_for(mesh, row, gpu):
    count = len(mesh["vertices"])
    if count != row["vertexCount"]:
        raise ValueError("写出后的顶点数与形态键映射不一致")
    data = np.frombuffer(gpu, dtype=np.dtype(dict(names=["p","n"], formats=["3<f4","<u4"],
                         offsets=[4,16], itemsize=56)), count=count, offset=mesh["vertex_start"])
    points = data["p"].astype(float)
    closed = points.copy()
    for i, x, y, z, dx, dy, dz in row["blink"]:
        if i != int(i) or not 0 <= i < count or not np.allclose(points[int(i)], (x,y,z), atol=2e-6, rtol=0):
            raise ValueError("写出后的顶点顺序与形态键映射不一致")
        closed[int(i)] += (dx,dy,dz)
    faces = np.array([f for section in mesh["sections"] for f in section["faces"]], dtype=int)
    def normals(p):
        a,b,c = p[faces].transpose(1,0,2)
        result = np.zeros_like(p)
        cross = np.cross(b-a,c-a)
        for col in faces.T:
            np.add.at(result, col, cross)
        return result / np.maximum(np.linalg.norm(result, axis=1, keepdims=True), 1e-15)
    before, after = normals(points), normals(closed)
    # Rotate the authored shading normal with its local surface, retaining custom smoothing.
    from native_morph_companion import _normal
    records = []
    for i in np.flatnonzero(np.any(points != closed, axis=1) |
                            (np.linalg.norm(after-before, axis=1)>1e-5)):
        n = np.array(_normal(int(data["n"][i])))
        axis = np.cross(before[i],after[i])
        cosine = before[i] @ after[i]
        dn = np.zeros(3)
        if cosine > -0.99999:
            v = np.cross(axis,n)
            dn = v + np.cross(axis,v)/(1+cosine)
        records.append([int(i), *(closed[i]-points[i]).tolist(), *dn.tolist()])
    return records


def build(project, archive, rows, entries, materials):
    from ias_geometry import Unit
    import native_morph_companion as native
    from sdk_morph import bindings_for, MATERIAL
    from hd2_system import morph_format
    channel = dict(id=CHANNEL, name="Blink", source_object="KKBP", relative_key="Basis",
                   min=0, max=1, default=0, baseline=0, normal_sample_weight=1, muted=False, has_driver=False)
    meshes = []
    used = set()
    digest = hashlib.sha256()
    for number,row in sorted(rows.items()):
        entry = entries[number]
        uid = f"{number:016x}"
        resource = dict(toc=bytes(entry.TocData), gpu=bytes(entry.GpuData), stream=bytes(entry.StreamData))
        gpu = resource["gpu"]
        # The geometry reader needs no bone names. Keep the real BonesRef in the fingerprint.
        toc = resource["toc"]
        unit = Unit(uid, dict(resource, toc=toc[:8]+bytes(8)+toc[16:]), {}, allow_unnamed=True)
        unit.resource = resource
        group = []
        digest.update(json.dumps(row["blink"], allow_nan=False).encode())
        for m in unit.meshes:
            if m["culling"] or m["lod"] < 0:
                continue
            s = unit.streams[m["stream"]]
            if s["stride"] != 56:
                raise ValueError("IAS 原生形态键不支持此顶点布局")
            vb, size = s["vb"], s["vb_size"]
            sections, indices = [], hashlib.sha256()
            for section in m["sections"]:
                start, count = section["index_offset"], section["indices"]
                indices.update(gpu[start:start+count*s["index_stride"]])
                sections.append(dict(index_byte_offset=start, index_count=count))
            closed = records_for(m,row,gpu)
            p = np.array([v[0,0] for v in m["vertices"]])
            q = p.copy()
            for i,x,y,z,*_ in closed:
                q[i] += (x,y,z)
            group.append(dict(unit_id=uid, mesh_index=m["index"], lod_index=m["lod"], stream_index=m["stream"],
                unit_version=unit.version, vertex_count=len(p), stream_vertex_count=s["vertices"], stride=s["stride"],
                vertex_offset=(m["vertex_start"]-vb)//s["stride"], vertex_buffer_offset=vb, vertex_buffer_size=size,
                index_stride=s["index_stride"], sections=sections, index_sha256=indices.hexdigest(),
                stream_sha256=hashlib.sha256(gpu[vb:vb+size]).hexdigest(), unit_sha256=native._fingerprint(resource),
                components=[dict(zip(("type","format","index","offset","size"),c)) for c in native._LAYOUT56],
                bounds_min=np.minimum(p,q).min(0).tolist(), bounds_max=np.maximum(p,q).max(0).tolist(),
                deltas=[dict(channel_id=CHANNEL, records=closed)]))
        _, _, mids = bindings_for(unit,{CHANNEL:channel},group)
        used.update(mids)
        meshes.extend(group)
    doc = dict(schema="HD2Morph1", coordinate_space="mesh_local_pre_skinning", normal_mode="normalized_linear_delta",
               project_id=project, archive_id=archive, source_sha256=digest.hexdigest(), channels=[channel], meshes=meshes)
    blob = morph_format.encode(doc)
    # Validate the isolated IDs after remapping. Never rewrite a shared
    # material to make a shader appear capable of native morphs.
    available = {e.FileID for e in materials if e.TypeID == MATERIAL and e.GpuData}
    if not used.issubset(available):
        raise ValueError("形态键材质缺少独立顶点程序")
    return blob
