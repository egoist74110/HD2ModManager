"""Read and splice one data field of the installed IAS descriptor. Never execute an addon."""
import math
import re

MOUNTS = ("chest", "spine1", "spine2", "r_thigh")
SLOTS = {"backpack", "sling", "support", "support_mg", "pistol", "target_designator",
         "attach_samplepouch", "attach_intelpad", "attach_utility_slot"}


def descriptor(text, literal):
    if re.search(r"(?m)^[ \t]*local[ \t]+layouts\s*=", text):
        raise ValueError("独立布局无法通过默认身体路由验证，保留原挂点")
    matches = list(re.finditer(r"(?m)^[ \t]*local[ \t]+model\s*=\s*", text))
    if len(matches) != 1:
        raise ValueError("无法确认唯一外观声明")
    offset = matches[0].end() - len("return ")
    spans = {}
    data = literal("return " + text[matches[0].end():], declaration=True, spans=spans)
    if data.get("schema") != 1 or not isinstance(data.get("profiles"), dict):
        raise ValueError("无法确认挂点协议")
    return data, spans, offset


def coverage(data):
    routes = data["routes"]
    body = data["model"]["shapes"]["body"]
    options = data["model"]["domains"].get("body", {})
    groups = [[o.get("routes", {}) for o in part["options"].values()] for part in options.values()]
    targets = set()
    guaranteed = set(MOUNTS)
    for shape in body.values():
        keys = set(shape.values())
        if not keys or any(routes[k][2] != "body" for k in keys):
            raise ValueError("身体路由不明确")
        def available(selected, override):
            result = set()
            for key in selected:
                uid = override.get(key, routes[key][1])
                if not re.fullmatch("[0-9a-f]{16}", uid):
                    raise ValueError("身体 Unit 无效")
                targets.add(uid)
                result.update(row[2] for row in data["profiles"][uid].values())
            return result
        supplied = set()
        used = set()
        for choices in groups:
            owned = keys & set().union(*choices)
            if owned & used:
                raise ValueError("多个选项组控制同一身体部件")
            used.update(owned)
            if owned:
                supplied.update(set.intersection(*(available(owned, choice) for choice in choices)))
        guaranteed.intersection_update(supplied | available(keys - used, {}))
    if not targets or not guaranteed:
        raise ValueError("没有各体型均可使用的身体挂点")
    return {uid: {r[2] for r in data["profiles"][uid].values()} for uid in targets}, sorted(guaranteed)


def matrix(a):
    if isinstance(a, dict) and set(a) == set(range(1, 13)):
        a = [a[i] for i in range(1, 13)]
    if not isinstance(a, list) or len(a) != 12 or any(type(x) not in (float, int) or not math.isfinite(x) for x in a):
        raise ValueError("挂点需要有限的 3×4 矩阵")
    x, y, z = a[:3], a[4:7], a[8:11]
    if (any(abs(sum(v*v for v in row)-1) > 1e-4 for row in (x,y,z))
            or abs(sum(i*j for i,j in zip(x,y))) > 1e-4
            or any(abs(x[i-2]*y[i-1]-x[i-1]*y[i-2]-z[i]) > 1e-4 for i in range(3))):
        raise ValueError("挂点含缩放或镜像")
    return a


def array(values):
    return dict(enumerate(values, 1))


def pack(frame):
    parent, offsets = frame["Parent"], frame["Offsets"]
    row = [parent]
    if parent in MOUNTS:
        row.append(array(matrix(frame["Pose"])))
        if frame.get("Driver") is not None:
            if frame["Driver"] not in ("sling", "support"):
                raise ValueError("挂点驱动无效")
            row.extend([frame["Driver"], array(matrix(frame["Motion"]))])
    elif parent != "native" or not offsets:
        raise ValueError("挂点父骨无效")
    if offsets:
        if any(not re.fullmatch("[0-9a-f]{16}", uid) or not int(uid, 16) for uid in offsets):
            raise ValueError("装备 ID 无效")
        row.append({k: array(matrix(v)) for k,v in offsets.items()})
    return array(row)


def unpack(row):
    native = row[1] == "native"
    driven = len(row) >= 4
    offsets = row[len(row)] if native or len(row) in (3,5) else {}
    frame = dict(Parent=row[1], Pose=None if native else matrix(row[2]),
                 Driver=row[3] if driven else None, Motion=matrix(row[4]) if driven else None,
                 Offsets={k: matrix(v) for k,v in offsets.items()})
    if pack(frame) != row:
        raise ValueError("不支持的挂点记录")
    return frame


def verify_morph(morph):
    """Check the existing native declaration before splicing sockets. Never synthesize bindings."""
    if (not isinstance(morph, dict) or morph.get("version") != 3
            or morph.get("backend") != "native_vertex_morph_v1"
            or morph.get("native_face_preserved") is not True):
        raise ValueError("无法确认原生形态键协议，已取消挂点保存")
    channels = set()
    for row in morph["channels"].values():
        key = row["id"]
        lo, hi, value = row["min"], row["max"], row["default"]
        if (not re.fullmatch("[A-Za-z0-9_-]+", key) or key in channels
                or not row["name"].strip() or not row["name"].isprintable()
                or not all(type(x) in (float, int) and math.isfinite(x) for x in (lo, hi, value))
                or not (lo < hi and lo <= value <= hi and math.isfinite(hi-lo))):
            raise ValueError("形态键滑块定义无效")
        channels.add(key)
    used = set()
    allowed = {"glitch_amount", "glitch_speed", "glitch_gridsize", "glitch_color_power",
               "glitch_center_offset", "self_light", "hd2cl_morph_weight7",
               "hd2cl_morph_weight8", "hd2cl_morph_weight9"}
    for uid, profile in morph["profiles"].items():
        controls = profile["controls"]
        materials = list(profile["materials"].values())
        if (not re.fullmatch("[0-9a-f]{16}", uid) or not controls or controls.keys() - channels
                or len(set(controls.values())) != len(controls) or set(controls.values()) - allowed
                or not materials or len(set(materials)) != len(materials)
                or not all(re.fullmatch("[0-9a-f]{16}", mid) for mid in materials)):
            raise ValueError("形态键绑定无效")
        used.update(controls)
    blink = morph.get("blink", False)
    if not used or used != channels or (blink is not False and blink not in used):
        raise ValueError("形态键或眨眼通道未绑定")


def process(request, literal, encode):
    text = request["equipmentOwner"]
    data, spans, offset = descriptor(text, literal)
    targets, mounts = coverage(data)
    sockets = data.get("equipmentSockets", {})
    if not isinstance(sockets, dict) or sockets.keys() - targets.keys():
        raise ValueError("挂点与身体路由不匹配")
    frames, protected = {}, set()
    for rows in sockets.values():
        for name, row in rows.items():
            if name not in SLOTS:
                continue
            try:
                frame = unpack(row)
            except (ValueError, AttributeError, TypeError, KeyError, IndexError):
                protected.add(name)
                continue
            if frames.setdefault(name, frame) != frame:
                protected.add(name)
    for name, frame in frames.items():
        for uid, bones in targets.items():
            if (frame["Parent"] == "native" or frame["Parent"] in bones) and name not in sockets.get(uid, {}):
                protected.add(name)
    result = dict(Frames=frames, Protected=sorted(protected), Mounts=mounts, Units=sorted(targets))
    if "changes" not in request:
        return result
    if "morph" in data or "morph" in data["model"]:
        if "morph" in data and "morph" in data["model"]:
            raise ValueError("形态键声明不唯一，已取消挂点保存")
        try:
            verify_morph(data.get("morph", data["model"].get("morph")))
        except (TypeError, AttributeError, KeyError, OverflowError) as error:
            raise ValueError("形态键数据不完整，已取消挂点保存") from error
    for name, frame in request["changes"].items():
        if name not in SLOTS or name in protected:
            raise ValueError("不同体型的挂点设置不一致，保留作者数据")
        if frame is not None and frame["Parent"] not in mounts + ["native"]:
            raise ValueError("部分体型缺少挂点父骨")
        for uid, bones in sorted(targets.items()):
            if frame is not None and (frame["Parent"] == "native" or frame["Parent"] in bones):
                sockets.setdefault(uid, {})[name] = pack(frame)
            elif uid in sockets:
                sockets[uid].pop(name, None)
                if not sockets[uid]:
                    del sockets[uid]
    payload = encode(sockets)
    if "equipmentSockets" in spans:
        a, b = spans["equipmentSockets"]
    else:
        a = b = spans[None]
        payload = ("" if text[:offset+a].rstrip().endswith(",") else ",") + '["equipmentSockets"]=' + payload
    updated = text[:offset+a] + payload + text[offset+b:]
    data["equipmentSockets"] = sockets
    if len(updated.encode()) > 4*1024*1024-8 or descriptor(updated, literal)[0] != data:
        raise ValueError("挂点改写后外观表校验失败")
    return updated
