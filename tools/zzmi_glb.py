"""Self-contained GLB 2.0 output for Z-up static meshes with top-origin UVs."""
import io
import json
import struct

import numpy as np
from PIL import Image


class Glb:
    def __init__(self, texture_limit=4096):
        self.texture_limit = texture_limit
        self.resizes = []
        self.data = bytearray()
        self.textures = {}
        self.doc = dict(asset={"version": "2.0"}, scene=0, scenes=[{"nodes": []}],
                        nodes=[], meshes=[], materials=[], textures=[], images=[],
                        accessors=[], bufferViews=[])

    def budget(self, paths):
        # The shared GLB reader retains decoded RGBA and a second RGBA material.
        sizes = {}
        for path in set(paths):
            with Image.open(path, formats=["DDS", "PNG"]) as image:
                sizes[path] = image.size
        self.limits = {p: min(max(size), self.texture_limit) for p, size in sizes.items()}
        def pixels(path):
            w, h = sizes[path]
            return self.limits[path] ** 2 * min(w, h) / max(w, h)
        while sum(map(pixels, sizes)) * 8 > 256 << 20:
            largest = max(sorted(sizes), key=pixels)
            self.limits[largest] //= 2
            if not self.limits[largest]:
                raise ValueError("贴图数量超过公共读取器预算")

    def append(self, key, item):
        self.doc[key].append(item)
        return len(self.doc[key])-1

    def view(self, payload):
        if len(self.data)+len(payload) > 250 << 20:
            raise ValueError("GLB 超过公共导入器容量")
        idx = self.append("bufferViews", dict(buffer=0, byteOffset=len(self.data), byteLength=len(payload)))
        self.data.extend(payload)
        self.data.extend(b"\0" * (-len(self.data) % 4))
        return idx

    def accessor(self, data, kind, bounds=False):
        component = 5125 if kind == "SCALAR" else 5126
        raw = np.asarray(data, dtype="<u4" if component == 5125 else "<f4")
        item = dict(bufferView=self.view(raw.tobytes()), componentType=component, count=len(raw), type=kind)
        if bounds:
            item.update(min=raw.min(0).tolist(), max=raw.max(0).tolist())
        return self.append("accessors", item)

    def material(self, path):
        if path not in self.textures:
            with Image.open(path, formats=["DDS", "PNG"]) as image:
                if max(image.size) > 8192:
                    raise ValueError(f"贴图尺寸过大 {path}")
                stream = io.BytesIO()
                # ZZMI diffuse alpha can contain shader masks. Keep RGB opaque.
                rgb = image.convert("RGB")
                limit = self.limits[path]
                if max(rgb.size) > limit:
                    rgb.thumbnail((limit, limit), Image.Resampling.LANCZOS)
                    self.resizes.append(dict(image=path.name, original=image.size, output=rgb.size))
                rgb.save(stream, "PNG", compress_level=1)
            view = self.view(stream.getvalue())
            img = self.append("images", dict(bufferView=view, mimeType="image/png"))
            tex = self.append("textures", dict(source=img))
            pbr = dict(baseColorTexture=dict(index=tex), metallicFactor=0, roughnessFactor=1)
            self.textures[path] = self.append("materials", dict(name=f"base_{tex}", doubleSided=True,
                                                               pbrMetallicRoughness=pbr))
        return self.textures[path]

    def add(self, name, mesh, texture):
        def rotate(data):
            return np.column_stack((data[:, 0], data[:, 2], -data[:, 1]))
        normals = rotate(mesh["normals"]).astype(float)
        length = np.linalg.norm(normals, axis=1)
        attrs = dict(POSITION=self.accessor(rotate(mesh["pos"]), "VEC3", True),
                     TEXCOORD_0=self.accessor(mesh["uv"], "VEC2"))
        if np.all(length > 1e-8):
            attrs["NORMAL"] = self.accessor(normals / length[:, None], "VEC3")
        primitive = dict(attributes=attrs, indices=self.accessor(mesh["tri"].ravel(), "SCALAR"),
                         material=self.material(texture))
        index = self.append("meshes", dict(name=name, primitives=[primitive]))
        self.doc["scenes"][0]["nodes"].append(self.append("nodes", dict(name=name, mesh=index)))

    def save(self, path):
        self.doc["buffers"] = [dict(byteLength=len(self.data))]
        header = json.dumps(self.doc, separators=(",", ":"), allow_nan=False).encode()
        header += b" " * (-len(header) % 4)
        with path.open("xb") as stream:
            stream.write(struct.pack("<4sIII4s", b"glTF", 2, 28+len(header)+len(self.data), len(header), b"JSON"))
            stream.write(header)
            stream.write(struct.pack("<I4s", len(self.data), b"BIN\0"))
            stream.write(self.data)
