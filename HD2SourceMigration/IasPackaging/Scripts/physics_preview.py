"""Read-only IAS clip worker. Model data is a literal table, never a Lua program."""
import json
import math
import re
import struct
import sys
import zipfile
from copy import deepcopy
from typing import NamedTuple


TOKEN = re.compile(r'\s*("(?:\\.|[^"\\])*"|-?\d+(?:\.\d+)?(?:[eE][+-]?\d+)?|[a-zA-Z_]\w*|[{}=,\[\]])')


def literal(text, *, declaration=False, spans=None):
    pos = 0

    def token():
        nonlocal pos
        m = TOKEN.match(text, pos)
        if not m:
            raise ValueError("不支持的物理定义格式")
        pos = m.end()
        return m[1]

    def expect(value):
        if token() != value:
            raise ValueError("物理定义格式不符")

    def parse(t, depth):
        if depth > 32:
            raise ValueError("物理表嵌套过深")
        if t == "{":
            result = {}
            index = 1
            t = token()
            while t != "}":
                if t == "[":
                    key = json.loads(token())
                    expect("]")
                    expect("=")
                    t = token()
                elif t.isidentifier() and t not in ("true", "false", "nil"):
                    key = t
                    expect("=")
                    t = token()
                else:
                    key = index
                    index += 1
                if key in result:
                    raise ValueError("物理表键重复")
                start = pos - len(t)
                result[key] = parse(t, depth + 1)
                if depth == 0 and spans is not None:
                    spans[key] = (start, pos)
                t = token()
                if t == ",":
                    t = token()
                elif t != "}":
                    raise ValueError("物理表缺少分隔符")
            if depth == 0 and spans is not None:
                spans[None] = pos - 1
            return result
        if t == "nil":
            return None
        value = json.loads(t)
        if isinstance(value, (float, int)) and not math.isfinite(value):
            raise ValueError("物理参数非有限值")
        return value

    expect("return")
    obj = parse(token(), 0)
    if declaration:
        if not isinstance(obj, dict) or not re.match(r"[ \t]*;?[ \t]*(?:--[^\r\n]*)?(?:\r?\n|$)", text[pos:]):
            raise ValueError("外观表结尾不明确")
        return obj
    if text[pos:].strip():
        raise ValueError("物理表包含额外指令")
    return obj


def solver_source(game):
    # Only load the solver closure in the installed client, never an add-on from a mod.
    with zipfile.ZipFile(game) as z:
        patches = {}
        seen = set()
        for entry in z.infolist():
            parts = entry.filename.replace("\\", "/").split("/")
            if parts[0].casefold() == "mdl" or not re.fullmatch(r"\w+\.patch_\d+", parts[-1]):
                continue
            key = entry.filename.replace("\\", "/").casefold()
            if len(parts) > 2 or parts[0] in ("", ".", "..") or ":" in parts[0] or key in seen:
                raise ValueError("IAS 补丁路径无效")
            seen.add(key)
            patches.setdefault(tuple(parts[:-1]), []).append(entry)
        if len(patches) != 1:
            raise ValueError("无法唯一识别 IAS 默认补丁目录")
        if "manifest.json" in z.namelist():
            info = z.getinfo("manifest.json")
            if info.file_size > 1024 * 1024 or z.namelist().count(info.filename) != 1:
                raise ValueError("IAS 引导包清单无效")
            manifest = json.loads(z.read(info))
            options = manifest.get("Options", []) if isinstance(manifest, dict) else None
            folder = list(next(iter(patches)))
            if options != [] or folder:
                if not (folder and isinstance(options, list) and len(options) == 1 and isinstance(options[0], dict)
                        and options[0].get("Default") is True and options[0].get("Include") == folder):
                    raise ValueError("IAS 补丁目录与默认选项不一致")
        payloads = next(iter(patches.values()))
        if sum(entry.file_size for entry in payloads) > 32 * 1024 * 1024:
            raise ValueError("IAS 引导补丁过大")
        matches = []
        for entry in payloads:
            matches.extend(_solver_matches(z.read(entry)))
    if len(matches) != 1:
        raise ValueError("无法唯一识别本机 IAS 求解器")
    return matches[0] + "\nreturn Solver"


def _solver_matches(data):
    if len(data) < 72:
        raise ValueError("IAS 引导补丁头不完整")
    types, count = struct.unpack_from("<II", data, 4)
    if 72 + 32 * types + 80 * count > len(data):
        raise ValueError("IAS 引导补丁条目表不完整")
    matches = []
    for i in range(count):
        row = 72 + 32 * types + 80 * i
        kind, start = struct.unpack_from("<QQ", data, row + 8)
        if kind != 0xa14e8dfa2cd117e2:
            continue
        size, = struct.unpack_from("<I", data, row + 56)
        if size < 8 or start + size > len(data):
            raise ValueError("IAS Lua 资源范围无效")
        code = data[start + 8:start + size].rstrip(b"\0").decode("utf8").replace("\r\n", "\n")
        if "Solver.prepareSnapshots" not in code:
            continue
        m = re.findall(r"(?ms)^local Solver=\(function\(\)\n.*?^return M\s*\nend\)\(\)(?=\nlocal function qmul\()", code)
        matches.extend(m)
    return matches


def _turn(a, b):
    x,y,z,w = a
    i,j,k,s = b
    return [w*i+x*s+y*k-z*j, w*j-x*k+y*s+z*i, w*k+x*j-y*i+z*s, w*s-x*i-y*j-z*k]


def _back(q):
    return [-q[0], -q[1], -q[2], q[3]]


def _spin(q, v):
    return _turn(_turn(q, [*v, 0.]), _back(q))[:3]


def _pose_angles(q):
    """The driver angles of the installed IAS runtime, in degrees."""
    x,y,z,w = q
    r11, r21, r31 = 1-2*(y*y+z*z), 2*(x*y+w*z), 2*(x*z-w*y)
    level = math.hypot(r11, r21)
    if level < 2e-6:
        return [math.degrees(v) for v in (math.atan2(-2*(y*z-w*x), 1-2*(x*x+z*z)), math.atan2(-r31, level), 0.)]
    a, b, c = math.atan2(2*(y*z+w*x), 1-2*(x*x+y*y)), math.atan2(-r31, level), math.atan2(r21, r11)
    other = (a+(-math.pi if a > 0 else math.pi), (math.pi if b >= 0 else -math.pi)-b,
             c+(-math.pi if c > 0 else math.pi))
    if sum(map(abs, other)) < abs(a)+abs(b)+abs(c):
        a, b, c = other
    return [math.degrees(v) for v in (a, b, c)]


def _pose_curve(points, x, kind=0, tangents=None):
    points = list(points.values())
    if x <= points[0][1] or x >= points[-1][1]:
        end = points[0] if x <= points[0][1] else points[-1]
        return [end[2], end[3], end[4]]
    n = next(i for i,p in enumerate(points) if x < p[1])
    a, b = points[n-1], points[n]
    h = b[1]-a[1]
    t = (x-a[1])/h
    ease = t if not kind else t*t*t*(10+t*(6*t-15)) if kind == 4 else t*t*(3-2*t)
    out = [a[i]+ease*(b[i]-a[i]) for i in (2,3,4)]
    if kind in (2,3):
        m, k = tangents[n], tangents[n+1]
        out = [v+h*t*(1-t)**2*m[i]+h*t*t*(t-1)*k[i] for i,v in enumerate(out, 1)]
    return out


def _pose_rotation(rule, rows):
    inputs = []
    for source, reference, neutral in (list(r.values()) for r in rule["inputs"].values()):
        relative = _turn(_back(rows[reference-1][3:]), rows[source-1][3:])
        inputs.append(_pose_angles(_turn(_back(list(neutral.values())), relative)))
    total = [0., 0., 0.]
    for i, axis in enumerate(rule["axes"].values()):
        shape = axis[4], axis.get(5) or 0, axis.get(6)
        value = _pose_curve(shape[0], inputs[0][i]*axis[1], *shape[1:])
        if len(inputs) > 1:
            second = _pose_curve(shape[0], inputs[1][int(axis[3])-1]*axis[2], *shape[1:])
            merge = {1: max, 3: lambda u,v: max(-180, min(180, u+v))}.get(rule["mode"], min)
            value = [merge(u, v) for u,v in zip(value, second)]
        total = [u+v for u,v in zip(total, value)]
    x,y,z = ([math.sin(math.radians(v)/2) if i == n else 0. for i in range(3)]+[math.cos(math.radians(v)/2)]
             for n,v in enumerate(total))
    q = _turn(z, _turn(y, x))
    share = rule.get("influence", 1)
    if share < 1:
        half = math.acos(min(1, abs(q[3])))
        if half < 1e-8:
            return [0., 0., 0., 1.]
        scale = math.copysign(math.sin(share*half)/math.sin(half), q[3])
        q = [scale*q[0], scale*q[1], scale*q[2], math.cos(share*half)]
    return q


def driven_poses(definition, poses):
    """Animated poses after the pose rules, as the runtime hands them to the solver.

    A rule that reads a simulated bone sees its animated target here, not the
    solved transform of the same tick.
    """
    rules = definition.get("rules")
    if not rules or not poses:
        return poses
    order = [(n[1]-1, n[2]-1, rules[n[5]] if n.get(5) else None) for n in definition["localBones"].values()]
    result = []
    for rows in poses:
        out = list(rows)
        moved = set()
        for bone, parent, rule in order:
            if rule is None and parent not in moved:
                continue
            old, base = rows[parent], out[parent]
            back = _back(old[3:])
            place = _spin(back, [a-b for a,b in zip(rows[bone][:3], old[:3])])
            local = _turn(back, rows[bone][3:])
            if rule is not None:
                local = _turn(local, _pose_rotation(rule, out))
            out[bone] = [a+b for a,b in zip(base[:3], _spin(base[3:], place))]+_turn(base[3:], local)
            moved.add(bone)
        result.append(out)
    return result


def replay(request, d, motion, lua, solver):
    rest = request["rest"]
    slots = sorted({j[1][1] for chain in d["chains"].values() for j in chain["j"].values()})
    if not slots and not d["chains"]:
        frames = [dict(enumerate(request["poses"][i])) if motion == 3 else {} for i in range(0,241,2)]
        return dict(Frames=frames, Interval=1/30, Chains=0, Bones=0, Colliders=len(d.get("cols", {})))
    if not slots or min(slots) < 1 or max(slots) > len(rest):
        raise ValueError("没有可用的物理骨槽")
    sim = solver.new(lua.table_from([d], recursive=True), False, None, None)
    solver.prepareSnapshots(sim)
    frames = []
    # One fixed step per tick. Strip the imposed rigid motion for a tracking camera.
    step = d.get("fixed_dt", 1 / 60)
    if not 1 / 240 <= step <= 1 / 15:
        raise ValueError("物理时间步超出预览范围")
    stride = max(1, round(1 / (30 * step)))
    for frame in range(round(4 / step) + 1):
        fraction = max(0, min(1, (frame * step - 1) / 0.5))
        dx = 0.4 * fraction if motion == 1 else 0
        angle = math.radians(55) * fraction if motion == 2 else 0
        c, s = math.cos(angle), math.sin(angle)
        a, b = math.cos(angle / 2), math.sin(angle / 2)
        inputs = request["poses"][min(240, round(frame * step * 60))] if motion == 3 else rest
        pose = lua.table_from([[c*x-s*y+dx, s*x+c*y, z, a*i-b*j, b*i+a*j, a*k+b*w, a*w-b*k]
                               for x,y,z,i,j,k,w in inputs], recursive=True)
        solved = solver.step(sim, pose, frame == 0, False, False)
        solver.display(sim, pose, solved, frame == 0, None, step)
        if frame % stride:
            continue
        row = dict(enumerate(inputs)) if motion == 3 else {}
        for slot, v in solved.items():
            if not isinstance(slot, int) or not 1 <= slot <= len(rest):
                raise ValueError("求解结果骨槽越界")
            x,y,z,i,j,k,w = (v[t] for t in range(1, 8))
            row[slot-1] = [c*(x-dx)+s*y, -s*(x-dx)+c*y, z, a*i+b*j, a*j-b*i, a*k-b*w, a*w+b*k]
        frames.append(row)
    if not any(frames):
        raise ValueError("没有求解出有效姿态")
    return dict(Frames=frames, Interval=step * stride, Chains=len(d["chains"]), Bones=len(slots), Colliders=len(d.get("cols", {})))



def default_units(owner, variants=False):
    """Resolve a single default outfit. Never evaluate the owner's code."""
    def declaration(key, optional=False):
        # Use the same bounded data-only parser as physics profiles. A brace
        # inside a quoted label must not terminate a multiline declaration.
        rows = list(re.finditer(r"(?m)^[ \t]*local[ \t]+" + key + r"\s*=\s*", owner))
        if optional and not rows:
            return None
        if len(rows) != 1:
            raise ValueError("无法识别唯一的外观表 " + key)
        return literal("return " + owner[rows[0].end():], declaration=True)
    model = declaration("model")
    appearance = model["model"]
    layouts = declaration("layouts", optional=True)
    def resolve(scope=None, field=None, choice=None, shape_key=None):
        ids = []
        for domain, shapes in (layouts or appearance["shapes"]).items():
            if domain not in ("head", "body") or not shapes:
                continue
            shape = shapes[shape_key if domain == scope and shape_key is not None else min(shapes, key=int)]
            choices = {}
            for part in appearance["domains"].get(domain, {}).values():
                options = [o for o in part["options"].values() if o["id"] == (choice if domain == scope and part["id"] == field else part.get("default"))]
                if len(options) != 1:
                    raise ValueError("默认外观选项不明确")
                choices[part["id"]] = options[0]
            if layouts:
                ids.extend(shape["base"].values())
                for part, option in choices.items():
                    ids.extend(shape["parts"][part][option["id"]].values())
            else:
                routes = {k: v[1] for k, v in model["routes"].items()}
                for option in choices.values():
                    routes.update(option.get("routes", {}))
                for key in shape.values():
                    if key not in routes:
                        raise ValueError(f"{domain} 外观缺少路由 {key}")
                    ids.append(routes[key])
        if any(not isinstance(unit, str) or not unit for unit in ids):
            raise ValueError("外观分件标识无效")
        return list(dict.fromkeys(unit.lower() if re.fullmatch(r"[0-9a-fA-F]{16}", unit) else unit for unit in ids))

    base = resolve()
    if not variants:
        return base
    result = [{"Label": "默认外观", "Units": base, "Family": "base"}]
    for domain, shapes in (layouts or appearance["shapes"]).items():
        if domain not in ("head", "body") or not shapes:
            continue
        for key in sorted(shapes, key=int)[1:]:
            result.append({"Label": ("头部" if domain == "head" else "身体") + f" · 形态 {key}",
                           "Units": resolve(domain, shape_key=key), "Family": "base"})
        for part in appearance["domains"].get(domain, {}).values():
            for opt in part["options"].values():
                if opt["id"] == part.get("default"):
                    continue
                label = f"{part.get('label') or part['id']} · {opt.get('label') or opt['id']}"
                for key in sorted(shapes, key=int):
                    suffix = "" if key == min(shapes, key=int) else f" · 形态 {key}"
                    result.append({"Label": label + suffix,
                                   "Family": json.dumps([domain, part["id"], opt["id"]]),
                                   "Units": resolve(domain, part["id"], opt["id"], key)})
    return [a for a in result if a["Units"]]


def encode(value):
    if isinstance(value, dict):
        if list(value) == list(range(1, len(value) + 1)):
            items = (encode(v) for v in value.values())
        else:
            items = ("[" + encode(k) + "]=" + encode(v) for k, v in value.items())
        return "{" + ",".join(items) + "}"
    if value is None:
        return "nil"
    return json.dumps(value, ensure_ascii=False, allow_nan=False)


def measure(result, continuous=False, include=None):
    frames, dt = result["Frames"], result["Interval"]
    stop = 0 if continuous else math.ceil(1.5 / dt)
    slots = set.intersection(*(set(row) for row in frames))
    if include is not None:
        slots.intersection_update(include)
        if not slots:
            return None
    if not slots:
        raise ValueError("没有连续的有效骨槽")
    def distance(a, b):
        return max(math.dist(a[i][:3], b[i][:3]) for i in slots) * 1000
    jumps = [distance(a, b) for a, b in zip(frames, frames[1:])]
    offsets = [distance(frame, frames[-1]) for frame in frames]
    jump_index = max(range(stop, len(jumps)), key=jumps.__getitem__)
    return dict(Peak=max(offsets[stop:]), Jump=jumps[jump_index],
                JumpFrame=min(120,round((jump_index+1)*dt*30)),
                Tail=max(offsets[math.ceil(3 / dt):]), Travel=sum(jumps[stop:]),
                Swing=max(offsets[round(1 / dt):]), Auc=sum(offsets[stop:])*dt)


def driven_paths(d):
    """The first slot is the fixed support. Convert to the zero-based mesh palette here."""
    parents = {n[1]: n[2] for n in d.get("localBones", {}).values()}
    paths = []
    for chain in d["chains"].values():
        slots = [j[1][1] for j in chain["j"].values()]
        if not slots:
            continue
        if chain.get("root_swing") and parents.get(slots[0], 0) > 0:
            slots.insert(0, parents[slots[0]])
        paths.append([s-1 for s in slots])
    return paths


def weighted_measure(signal, paths, weighted, continuous=False):
    # Palette slots in the frame are zero-based. The compiled solver and
    # the exported weight set use one-based slots. Exclude the support as
    # well as unweighted control rods from the movement shown in the UI.
    if not weighted:
        return None
    selected = {s for path in paths for s in path[1:] if s+1 in weighted}
    return measure(signal, continuous, selected) if selected else None


def linked_slots(definitions):
    """Find repeated dynamic bindings independently of palette numbering.

    Never equate two attachments just because they both use a fixed head
    or chest. A shared name and its parent must agree across units. For an
    anonymous path require at least two successive matching local offsets.
    """
    owners = {}
    result = [set() for _ in definitions]
    for index,d in enumerate(definitions):
        nodes = {n[1]: n for n in d.get("localBones", {}).values()}
        labels = {n[1]:n.get(2) for n in d.get("guards", {}).values()}
        labels.update({s:n.get(6) for s,n in nodes.items()})
        for s,n in nodes.items():
            name, parent = labels.get(s), labels.get(n[2])
            if name and parent:
                key = (name, parent)
            else:
                if n[2] not in nodes:
                    continue
                def offset(node):
                    return tuple(round(node[3][i], 5) for i in (1,2,3))
                key = (offset(nodes[n[2]]), offset(n))
            owners.setdefault(key, []).append((index, s))
    for refs in owners.values():
        if len({i for i,_ in refs}) > 1:
            for i,s in refs:
                result[i].add(s)
    return [sorted(slots) for slots in result]


def restricted_chain(chain):
    """Recognise a strip whose every swing uses the minimum angular range.

    The first record describes the support. PMX locked axes are exported
    with a small positive half-angle because IAS needs a finite ellipse.
    A single pinned attachment does not lock the rest of a strip.
    """
    def restricted(joint):
        if joint.get(11) not in ("SPHERICAL", "HINGE"):
            return False
        return all(isinstance(joint.get(k), (float,int)) and 0 < joint[k] <= .00010001 for k in (12,13))
    joints = list(chain["j"].values())[1:]
    return bool(joints) and all(restricted(j) for j in joints)


def guides(d, weighted=None):
    caps = []
    for c in d.get("cols", {}).values():
        if c[10] not in (0, 1) or c.get(11) or c[9] <= 0:
            continue
        caps.append(dict(Start=c[1]-1, End=(c[2] if c[10] else c[1])-1, Radius=c[9],
                         A=[c[i] for i in (3,4,5)], B=[c[i] for i in ((6,7,8) if c[10] else (3,4,5))]))
    paths = driven_paths(d)
    parents = {n[2]-1 for n in d.get("localBones", {}).values()}
    levers = sorted({p[-1] for p in paths if weighted is not None and len(p) > 1
                     and p[-1] + 1 not in weighted and p[-1] not in parents})
    return dict(Paths=paths, Capsules=caps, Levers=levers,
                Restricted=sum(restricted_chain(c) for c in d["chains"].values()))


def local_offset(point, reference):
    """Express a world position in its moving support frame."""
    a,b,c,i,j,k,w = reference
    x,y,z = point[:3]
    x,y,z = x-a,y-b,z-c
    u,v,t = 2*(j*z-k*y), 2*(k*x-i*z), 2*(i*y-j*x)
    return x-w*u+j*t-k*v, y-w*v+k*u-i*t, z-w*t+i*v-j*u


def relative_motion(result, definition, poses):
    """Measure only solver displacement in the input joint's moving coordinate frame."""
    slots = {s for path in driven_paths(definition) for s in path[1:]}
    frames = []
    for index, frame in enumerate(result["Frames"]):
        source = poses[min(len(poses)-1, round(index * result["Interval"] * 60))]
        row = {}
        for slot in slots:
            if slot not in frame:
                continue
            row[slot] = local_offset(frame[slot], source[slot])
        frames.append(row)
    return dict(Frames=frames, Interval=result["Interval"])


def settling_chains(definition, weighted, stops, locked=()):
    """Which branches continue moving relative to their own attachment?

    A stable branch can travel far when its parent swings. Skip rigid
    branches, invisible levers, missing samples and inherited motion.
    Each stop has already had its imposed rigid translation/turn removed.
    """
    if not weighted:
        return set()
    target = set()
    indices = [i for i,c in definition["chains"].items() if c["j"]]
    for i,path in zip(indices, driven_paths(definition), strict=True):
        chain = definition["chains"][i]
        if i in locked or chain.get("shareKey") or restricted_chain(chain):
            continue
        support = path[0]
        slots = [s for s in path[1:] if s+1 in weighted]
        if not slots or not any(0 < j[3] < 1 for j in list(chain["j"].values())[1:]):
            continue
        for result in stops:
            dt = result["Interval"]
            frames = result["Frames"][round(1/dt):]
            has_support = support in frames[-1]
            if any((support in f) != has_support or any(s not in f for s in slots) for f in frames):
                continue
            def position(f, s):
                return local_offset(f[s], f[support]) if has_support else f[s][:3]
            rest = [position(frames[-1], s) for s in slots]
            def distance(f):
                return max(math.dist(position(f, s), v) for s,v in zip(slots, rest)) * 1000
            residual = max(map(distance, frames[math.ceil(3/dt)-round(1/dt):]))
            if residual > 3 and residual > .10 * max(map(distance, frames)):
                target.add(i)
                break
    return target


def contact_peaks(d, frames, rest):
    """Per-slot maximum overlap in mm. Absence and measured zero are distinct."""
    pairs = [(j[1][1]-1, j[6], d["cols"][key])
             for chain in d["chains"].values() for i, j in chain["j"].items() if i > 1
             for key in j.get(7, {}).values() if key in d.get("cols", {})]
    pairs = [(slot, radius, col) for slot, radius, col in pairs
             if col[10] in (0, 1) and not col.get(11) and slot in frames[-1]]
    if not pairs:
        return {}

    def point(pose, x, y, z):
        a,b,c,i,j,k,w = pose
        u,v,t = 2*(j*z-k*y), 2*(k*x-i*z), 2*(i*y-j*x)
        return a+x+w*u+j*t-k*v, b+y+w*v+k*u-i*t, c+z+w*t+i*v-j*u

    peaks = {slot+1: 0. for slot, _, _ in pairs}
    for frame in frames:
        cache = {}
        for slot, radius, col in pairs:
            if slot not in frame:
                continue
            if id(col) not in cache:
                a = point(frame.get(col[1]-1, rest[col[1]-1]), col[3], col[4], col[5])
                b = a if not col[10] else point(frame.get(col[2]-1, rest[col[2]-1]), col[6], col[7], col[8])
                axis = tuple(y-x for x,y in zip(a,b))
                cache[id(col)] = a, axis, max(1e-12, sum(x*x for x in axis))
            a, axis, length2 = cache[id(col)]
            v = frame[slot]
            x,y,z = v[0]-a[0],v[1]-a[1],v[2]-a[2]
            i,j,k = axis
            t = min(1, max(0, (x*i+y*j+z*k)/length2))
            depth = radius + col[9] - math.hypot(x-t*i, y-t*j, z-t*k)
            peaks[slot+1] = max(peaks[slot+1], depth*1000.)
    return peaks


def contact_depth(d, frames, rest, slots=None):
    peaks = contact_peaks(d, frames, rest)
    return max((v for s,v in peaks.items() if slots is None or s in slots), default=None)


def contacts_ok(before, after):
    return all(x.get(k) is None or (y.get(k) is not None and y[k] <= x[k] + 0.5)
               for x,y in zip(before, after, strict=True) for k in ("Overlap", "SkinOverlap", "LeverOverlap"))


def stable(before, after):
    # All tests are mandatory. A quieter result bought by immobilising the chain is rejected.
    for old, new in zip(before, after, strict=True):
        if (new["Jump"] > old["Jump"] * 1.05 + 0.2 or new["Tail"] > old["Tail"] * 1.05 + 0.2
                or new["Peak"] > old["Peak"] * 1.06 + 0.5 or new["Auc"] > old["Auc"] * 1.04 + 0.2
                or new["Swing"] + 0.1 < old["Swing"] * 0.68):
            return False
    return contacts_ok(before, after)


def acceptable(before, after):
    return stable(before, after) and score(after) < score(before) * 0.95


def score(tests):
    return sum(t["Auc"] + t["Tail"] + 0.25*t["Travel"] + t["Jump"] for t in tests)


def balanced(response, sibling):
    return response + 2 >= sibling * 0.55 and sibling + 2 >= response * 0.55


def enough_swing(slots, rest, swing):
    length = sum(math.dist(rest[i-1][:3], rest[j-1][:3]) for i,j in zip(slots,slots[1:]))
    return swing >= max(0.5, length * 45)  # 4.5% of length, measured in mm


def hair_response(length, segments, peers):
    """Authoring units. Arc length excludes the offset from the head to the first root."""
    if length < 0.25:
        return 4.0, 0.40, -4.0, 7.5, 22.5
    if peers >= 3:
        return 3.2, 0.22, -5.2, 51.0, 69.0
    if segments >= 7 and length < 0.75:
        return 4.0, 0.40, -4.0, 40.0, 45.0
    return 5.0, 0.30, 0.0, 7.5, 30.0


def hair_groups(definition, weighted=None):
    nodes = {r[1]:r for r in definition.get("localBones", {}).values()}
    parents = {r[2] for r in nodes.values()}
    groups = {}
    heads = {r[1] for r in definition.get("guards", {}).values() if r.get(2) == "head"}
    for index, chain in definition["chains"].items():
        if chain.get("shareKey"):
            continue
        slots = [j[1][1] for j in chain["j"].values()]
        if len(slots) < 3:
            continue
        end = slots[-1]
        # The official and imported formats use different names for the solver lever.
        # When weights are available, use leaf ownership rather than a suffix.
        lever = end in nodes and (nodes[end].get(6, "").endswith("_HD2PB_Tip") if weighted is None
                                  else end not in weighted and end not in parents and slots[-2] in weighted)
        anchored = len(slots) >= 4 and slots[0] in heads and lever
        if chain.get("root_swing"):
            # Imported PMX and Source chains start at the first driven bone.
            # The terminal control rod has no skin and can dwarf the hair.
            if len(slots) < 4 or any(s not in nodes for s in slots):
                continue
            root = nodes[slots[0]][2]
            if (root not in heads or not lever
                    or nodes[slots[-1]][2] != slots[-2]):
                continue
            slots = [root, *slots[:-1]]
        elif not chain.get("bend"):
            continue
        elif lever:
            # An intermediate support can be fixed to the head without
            # being the semantic head itself. Its lever still has no skin.
            if nodes[slots[-1]][2] != slots[-2]:
                continue
            slots = slots[:-1]
        if len(slots)<3 or any(s not in nodes or nodes[s][2]!=p for p,s in zip(slots, slots[1:])):
            continue
        if not anchored and not chain.get("root_swing") and not re.search(r"hair|ponytail|twintail|髪|头发|马尾", nodes[slots[1]].get(6,""), re.I):
            continue
        length = sum(math.hypot(*nodes[s][3].values()) for s in slots[2:])
        if length >= 0.25:
            groups[index] = (slots, length)
    return groups


def amplitude(result, slots):
    frames = result["Frames"]
    return max((math.dist(row[s-1][:3], frames[-1][s-1][:3]) for s in slots
                if s-1 in frames[-1] for row in frames if s-1 in row), default=0)


def motion_groups(definition, weighted=None):
    """Guard independent motion even on unnamed attachments outside the head."""
    nodes = {n[1]: n for n in definition.get("localBones", {}).values()}
    groups = {}
    for index, chain in definition["chains"].items():
        if chain.get("shareKey"):
            continue
        slots = [j[1][1] for j in chain["j"].values()]
        if len(slots) < 2:
            continue
        # A synthetic lever can mask the loss of motion of the skinned
        # pivots. Single-edge swings only have the lever as an observable.
        if weighted is not None and any(s in weighted for s in slots[1:]):
            slots = [slots[0]] + [s for s in slots[1:] if s in weighted]
        elif len(slots) > 2 and nodes.get(slots[-1], {}).get(6, "").endswith("_HD2PB_Tip"):
            slots.pop()
        groups[index] = (slots, None)
    return groups


def preserves_motion(before, after, groups):
    # A moving long strand must not hide a newly immobilised neighbour.
    for slots, length in groups.values():
        for old, new in zip(before, after, strict=True):
            a, b = amplitude(old, slots[1:]), amplitude(new, slots[1:])
            if b + 0.001 < a*(.95 if length else .84) or b > a*1.1 + 0.003:
                return False
    return True


def strand_report(result, groups, motion):
    if not groups or motion not in (1, 2):
        return ""
    # Ignore the first second of solver settling.
    moving = {"Frames": result["Frames"][round(1/result["Interval"]):]}
    values = [1000*amplitude(moving, slots[1:]) for slots, _ in groups.values()]
    return f"发束 {len(values)} 链摆幅 {min(values):.1f}–{max(values):.1f} mm · "


def mirror_path(rest, driver, members, other, tolerance=.004):
    """Match a unique reflected bind path in HD2 space, not labels or palette indices."""
    if (not rest or len(other) != len(members) or min([driver,*other,*members]) < 1
            or max([driver,*other,*members]) > len(rest)):
        return False
    center = rest[driver-1][0]
    separated = False
    for a,b in zip(members,other):
        x,y,z = rest[a-1][:3]
        xx,yy,zz = rest[b-1][:3]
        separated |= abs(x-xx) > .02
        if math.dist((2*center-x,y,z), (xx,yy,zz)) > tolerance:
            return False
    return separated


def mirror_joint(joint, node):
    # A direction not following the local bind edge encodes an intentional
    # rest offset. Simply substituting the opposite edge would lose it.
    if set(joint) == set(range(1,8)):
        return True
    if node is None or set(joint) != set(range(1,11)):
        return False
    delta = [node[3][i] for i in (1,2,3)]
    size = math.hypot(*delta)
    return size > 1e-6 and math.dist([joint[i] for i in (8,9,10)], [v/size for v in delta]) < 1e-4


def supplement(definition, weighted, pairs=None, linked=(), rest=None):
    """Only isolated skinned paths with a fixed root, a real lever and attachment evidence."""
    nodes = {row[1]: row for row in definition.get("localBones", {}).values()}
    occupied = {j[1][1] for c in definition["chains"].values() for j in c["j"].values()}
    occupied.update(linked)
    roots = {row[1] for row in definition.get("guards", {}).values()}
    children = {}
    for slot, row in nodes.items():
        children.setdefault(row[2], []).append(slot)
    if (definition.get("rules") or definition.get("dynamic") or definition.get("poseChainOrder")
            or definition.get("links") or len(nodes) != len(definition.get("localBones", {}))):
        return 0
    made = 0
    authored = list(definition["chains"].values())
    for start, row in nodes.items():
        if row[2] not in roots or start in occupied:
            continue
        branch = [start]
        while len(children.get(branch[-1], [])) == 1 and len(branch) <= 12:
            branch.append(children[branch[-1]][0])
        if (len(branch) < 3 or len(branch) > 12 or children.get(branch[-1])
                or occupied.intersection(branch) or not set(branch[:-1]).issubset(weighted)
                or branch[-1] in weighted or any(nodes[i].get(5) for i in branch)):
            continue
        if any(not 0.002 < math.hypot(*nodes[i][3].values()) < 1.5 for i in branch[1:]):
            continue
        matches = []
        uncertain = False
        for chain in authored:
            slots = [j[1][1] for j in chain["j"].values()]
            if not slots:
                continue
            root = chain.get("root_swing")
            parent = nodes.get(slots[0], {}).get(2) if root else slots[0]
            path = slots if root else slots[1:]
            if parent != row[2] or not mirror_path(rest, row[2], branch, path, .012):
                continue
            if not root and mirror_path(rest, row[2], branch, path):
                matches.append(chain)
            else:
                uncertain = True
        if uncertain or len(matches) > 1:
            continue
        template = matches[0] if matches else None
        if template:
            # Subsets of colliders, world forces along the reflection axis,
            # oriented joints and custom behaviour require author intent.
            sibling = [j[1][1] for j in template["j"].values()][1:]
            if (set(template) - {"j","force","bend","root_swing"} or template["force"].get(1)
                    or any(t not in nodes or nodes[t][2] != parent or nodes[t].get(5)
                           or (s in weighted) != (t in weighted) or t in linked
                           for parent,t,s in zip([row[2]]+sibling,sibling,branch))
                    or any(not mirror_joint(j, nodes.get(j[1][1])) or
                           j[7] and set(j[7].values()) != set(definition.get("cols",{}))
                           for j in template["j"].values())):
                continue
            if pairs is not None:
                pairs.append((branch, sibling))
        elif (not re.search(r"hair|ponytail|ribbon|tail|髪|头发|马尾|飘带|尾巴", row.get(6, ""), re.I)
              or any(math.hypot(*nodes[i][3].values()) >= .35 for i in branch[1:])):
            continue
        joints = {}
        hair = re.search(r"hair|ponytail|twintail|髪|头发|马尾", row.get(6,""), re.I)
        length = sum(math.hypot(*nodes[s][3].values()) for s in branch[1:])
        response = hair_response(length, len(branch)-1, 1) if hair and not template else None
        dt = definition.get("fixed_dt", 1/60)
        for i, slot in enumerate([row[2]] + branch, 1):
            angle = math.radians(12 + 18 * (i-1) / len(branch))
            radius = 0 if i == 1 else min(0.012, math.hypot(*nodes[slot][3].values()) * 0.16)
            if template:
                j = template["j"][i]
                joint = {1: {1: slot}, **{k: j[k] for k in range(2, 7)}, 7: j[7].copy()}
                if 8 in j and i > 1:
                    axis = [nodes[slot][3][k] for k in (1,2,3)]
                    length = math.hypot(*axis)
                    joint.update({8+k: v/length for k,v in enumerate(axis)})
            else:
                if response:
                    stiffness, damping, gravity, lo, hi = response
                    angle = math.pi if i == 1 else math.radians(lo+(hi-lo)*(i-2)/(len(branch)-1))
                joint = {1: {1: slot}, 2: 1-math.exp(-stiffness*dt) if response else 0.13,
                         3: damping if response else 0.32, 4: math.cos(angle), 5: math.sin(angle),
                         6: radius, 7: {}}
            if response and i > 1:
                axis = [nodes[slot][3][k] for k in (1,2,3)]
                norm = math.hypot(*axis)
                if norm > 1e-6:
                    joint.update({8+k:v/norm for k,v in enumerate(axis)})
            joints[i] = joint
        chain = {"j": joints, "force": template["force"].copy() if template else {1: 0, 2: 0, 3: -0.00035}}
        if response:
            chain["force"][3] = gravity*dt*dt
        if not template or template.get("bend"):
            chain["bend"] = True
        definition["chains"][len(definition["chains"])+1] = chain
        occupied.update(branch)
        made += 1
    return made


class Adjustment(NamedTuple):
    spring: float = 1
    drag: float = 1
    region: str = "all"
    angle: float = 1
    gravity: float = 1
    radius: float = 1

    def describe(self):
        parts = [{"all":"独立链", "strand":"发束", "reference":"结构参考 35%", "tip":"渐进阻尼",
                  "contact":"带权接触链", "other":"其余独立链", "settle":"局部回摆链"}[self.region]]
        for name, factor in (("回正",self.spring), ("阻尼",self.drag), ("角度",self.angle),
                             ("重力",self.gravity), ("接触半径",self.radius)):
            if factor != 1:
                parts.append(f"{name} ×{factor:.3g}")
        return "，".join(parts)


def adjusted_profile(profile, groups, plan, contacts=(), locked=(), settling=()):
    """Preserve shared solvers, disabled channels, joint axes and authored collision masks."""
    candidate = deepcopy(profile)
    d = candidate["definition"]
    for index, chain in d["chains"].items():
        if (index in locked or chain.get("shareKey") or restricted_chain(chain)
                or plan.region in ("strand", "reference") and index not in groups):
            continue
        if plan.region == "other" and index in groups:
            continue
        if plan.region == "contact" and index not in contacts:
            continue
        if plan.region == "settle" and index not in settling:
            continue
        if plan.region == "reference":
            slots, length = groups[index]
            peers = sum(other[0] == slots[0] and .75*length <= size <= 1.33*length
                        for other,size in groups.values())
            stiffness, drag, *_ = hair_response(length, len(slots)-2, peers)
            dt = d.get("fixed_dt", 1/60)
        force = chain.get("force", {})
        if plan.gravity != 1 and force.get(3) and force.get(1) == force.get(2) == 0:
            force[3] *= plan.gravity
        for step, j in enumerate(chain["j"].values()):
            if plan.region == "settle":
                if step and 0 < j[3] < 1:
                    j[3] = max(j[3], min(.5, j[3]*plan.drag))
                continue
            if plan.region == "reference":
                if 0 < j[2] < 1:
                    j[2] = .65*j[2]+.35*(1-math.exp(-stiffness*plan.spring*dt))
                if 0 < j[3] < 1:
                    j[3] = .65*j[3]+.35*drag*plan.drag
                continue
            blend = step/max(1,len(chain["j"])-1) if plan.region == "tip" else 1
            for key, factor in ((2, plan.spring), (3, plan.drag)):
                if 0 < j[key] < 1:
                    j[key] = min(.9999, j[key] * (1+(factor-1)*blend))
            if step == 0:
                continue
            if plan.angle < 1 and -1 < j[4] < 1 and j.get(11, "CONE") == "CONE":
                angle = math.acos(j[4]) * plan.angle
                j[4], j[5] = math.cos(angle), math.sin(angle)
            elif (plan.angle < 1 and j.get(11) == "SPHERICAL" and
                  all(isinstance(j.get(k), (float,int)) and 0.0001 < j[k] <= math.pi for k in (12,13))
                  and all(k in j for k in (8,9,10,14,15,16))):
                # The two half-angles are in radians. Keep the ellipse aspect
                # ratio, the authored axis, hinge limits and locked channels.
                j[12] *= plan.angle
                j[13] *= plan.angle
            # Never lower a radius to improve an overlap statistic.
            if plan.radius > 1 and j[6] > 0 and j.get(7):
                j[6] *= plan.radius
    return candidate


def search_plans(groups, contacts=(), settling=()):
    plans = [Adjustment(k,d) for k,d in ((1,1.2), (1.15,1.35), (.9,1.15), (1.2,.92),
                                         (1,1.04), (.98,1.06), (1.05,1.08))]
    plans.extend([Adjustment(1,1.35,"tip"), Adjustment(1,1.06,angle=.93),
                  Adjustment(.88,1.04), Adjustment(1.04,.97), Adjustment(.96,1.09,"tip"),
                  Adjustment(gravity=.93), Adjustment(radius=1.15)])
    if groups:
        plans.extend([Adjustment(1,1.15,"reference"), Adjustment(.95,1.3,"reference"),
                      Adjustment(1,1.04,"strand"), Adjustment(.98,1.06,"strand"),
                      Adjustment(1,1.18,"strand"), Adjustment(.95,1.28,"strand",.95),
                      Adjustment(1,1.04,"strand",radius=1.18), Adjustment(region="strand",angle=.96),
                      Adjustment(1,1.14,"other"), Adjustment(.95,1.3,"other")])
    if contacts:
        plans.extend([Adjustment(region="contact",angle=.98), Adjustment(region="contact",angle=.92),
                      Adjustment(1.03,1.01,"contact"), Adjustment(.98,1.02,"contact",radius=1.10)])
    if settling:
        plans.extend(Adjustment(drag=d,region="settle") for d in (1.15,1.5,2.,2.5))
    return plans


def refine(plan):
    # Evaluate neighbours of the best *measured* result, always relative to the original.
    if plan.region == "settle":
        return [plan._replace(drag=plan.drag*scale) for scale in (.90,.95,1.05,1.1) if plan.drag*scale > 1]
    return [plan._replace(drag=plan.drag*scale) for scale in (.94,1.09)] + [
        plan._replace(spring=plan.spring*scale) for scale in (.96,1.04)] + [
        plan._replace(drag=plan.drag*1.04, spring=plan.spring*.98)]


def analyze(request, progress=None):
    from lupa.luajit21 import LuaRuntime
    lua = LuaRuntime(register_eval=False, register_builtins=False, unpack_returned_tuples=True)
    solver = lua.execute(solver_source(request["game"]))
    profile = literal(request["profile"])
    if profile["unit"].lower() != request["unit"] or profile["definition"]["count"] != len(request["rest"]):
        raise ValueError("物理定义与成品骨架不匹配")
    if request.get("poses"):
        request = {**request, "poses": driven_poses(profile["definition"], request["poses"])}
    motion = request["motion"]
    weighted = set(request["weighted"]) if "weighted" in request else None
    touching = set()
    def run(p, m):
        result = replay(request, p["definition"], m, lua, solver)
        signal = relative_motion(result, p["definition"], request["poses"]) if m == 3 else result
        result["Metrics"] = measure(signal, m == 3) if signal["Frames"][0] and result["Chains"] else dict.fromkeys(
            ("Peak", "Jump", "Tail", "Travel", "Swing", "Auc"), 0.0)
        result["Guides"] = guides(p["definition"], weighted)
        if m == motion:
            result["Metrics"]["Driven"] = weighted_measure(signal, result["Guides"]["Paths"], weighted, m == 3)
        peaks = contact_peaks(p["definition"], result["Frames"], request["rest"])
        result["Metrics"]["Overlap"] = max(peaks.values(), default=None)
        if weighted is not None and peaks:
            result["Metrics"]["SkinOverlap"] = max((v for s,v in peaks.items() if s in weighted), default=None)
            levers = {i+1 for i in result["Guides"]["Levers"]}
            result["Metrics"]["LeverOverlap"] = max((v for s,v in peaks.items() if s in levers), default=None)
            if p is profile:
                touching.update(s for s,v in peaks.items() if s in weighted and v > .5)
        return result
    base = run(profile, motion)
    groups = hair_groups(profile["definition"], weighted)
    report = strand_report(base, groups, motion)
    if not request.get("optimize"):
        metrics = base["Metrics"].get("Driven") or base["Metrics"]
        if not base["Chains"]:
            note = "没有驱动链，可尝试补齐"
        elif motion == 3:
            note = "步行已扣除主动骨骼运动，按同动作比较"
        elif metrics["Swing"] < 0.5 and motion != 0:
            note = "急停摆幅不足 0.5 mm，检查驱动与蒙皮"
        elif metrics["Tail"] > max(3, metrics["Peak"] * 0.10):
            note = "末秒仍有明显位移，可尝试优化"
        elif metrics["Jump"] > 50:
            note = "帧间位移超过 50 mm，建议对照急停回放"
        else:
            note = "末秒趋稳" if metrics["Tail"] < 3 else "可检查末秒回摆"
        return dict(Base=base, Note=report+note)
    original = profile["definition"]
    tests = [0, 1, 2] + ([3] if request.get("poses") else [])
    def suite(p, existing=None):
        return [(existing if existing is not None and m == motion else run(p, m)) for m in tests]
    references = suite(profile, base)
    linked = set(request.get("linked") or ())
    shared = {i for i,c in original["chains"].items()
              if c.get("shareKey") or any(j[1][1] in linked for n,j in c["j"].items()
                                         if n > 1 or c.get("root_swing"))}
    restricted = {i for i,c in original["chains"].items() if restricted_chain(c)}
    locked = shared | restricted
    settling = settling_chains(original, weighted, references[1:3], locked)
    contact_chains = {i for i,c in original["chains"].items()
                      if i not in locked and any(j[1][1] in touching for j in c["j"].values())}
    protected = motion_groups(original, weighted) | groups
    def moving(results):
        return [{"Frames": r["Frames"][round(1/r["Interval"]):]} for r in results[1:3]]
    reference_motion = moving(references)
    before = [r["Metrics"] for r in references]
    candidates = []
    note = "没有满足约束的改善，保留原版"
    times = request.get("checkTimes")
    def probes(results):
        return [r["Frames"][min(len(r["Frames"])-1, round(t/r["Interval"]))]
                for m,r in zip(tests, results)
                for t in (times[m] if times else ((0.5, 3.5) if m == 0 else (0.95, 1.35, 1.5, 1.6, 1.8, 2.1, 2.5, 3.5)))]

    context = f"{len(shared)} 条跨分件驱动保持原样 · " if shared else ""
    if restricted:
        context += f"{len(restricted)} 条链角限接近锁定，保留原约束 · "

    def offer(p, trials, reason, rank, needs_surface=False, family="fill", mirror=False):
        payload = "return " + encode(p)
        restored = literal(payload)
        if restored != p:
            raise ValueError("候选物理定义未通过回读")
        preview = trials[tests.index(motion)]
        strands = hair_groups(p["definition"], weighted) if family == "fill" else groups
        candidates.append((rank, family, dict(Candidate=preview, Payload=payload,
                                      Ratio=rank, NeedsSurface=needs_surface, ExactMirror=mirror,
                                      MotionNote=strand_report(preview, strands, motion),
                                      Note=context+reason, Checks=probes(trials))))

    seen = {encode(original["chains"])}
    measured = []
    def evaluate(plan, stage):
        candidate = adjusted_profile(profile, groups, plan, contact_chains, locked, settling)
        key = encode(candidate["definition"]["chains"])
        if key in seen:
            return
        seen.add(key)
        if progress and len(seen)%3 == 2:
            progress(f"第 {stage} 轮 · 已试 {len(seen)-2} 组 · {plan.describe()}")
        trials = [run(candidate, m) for m in tests[:3]]
        after = [r["Metrics"] for r in trials]
        if not stable(before[:3], after) or not preserves_motion(reference_motion, moving(trials), protected):
            return
        # Ignore walking travel when checking idle silhouette.
        idle, changed = references[0]["Frames"][-1], trials[0]["Frames"][-1]
        if idle.keys() != changed.keys() or any(math.dist(v[:3], changed[k][:3]) >
                max(0.002, max(t["Swing"] for t in before[:3])*0.00002) for k, v in idle.items()):
            return
        ratio = (score(after) + 1e-6) / (score(before[:3]) + 1e-6)
        if ratio > 1.01:
            return
        if len(tests) > 3:
            trials.append(run(candidate, 3))
            walk = trials[-1]["Metrics"]
            if (walk["Jump"] > before[3]["Jump"] * 1.05 + .5 or walk["Peak"] > before[3]["Peak"] * 1.05 + .5
                    or not contacts_ok([before[3]], [walk])):
                return
        # Allow a real reduction at a skin-weighted joint to compete with
        # settling improvements. Individual contact radii never decrease.
        old_depth = max((r.get("SkinOverlap") or 0. for r in before), default=0.)
        new_depth = max((r["Metrics"].get("SkinOverlap") or 0. for r in trials), default=0.)
        reduced = old_depth-new_depth > max(.5, .1*old_depth)
        rank = ratio - (.15*(1-new_depth/old_depth) if reduced else 0.)
        measured.append((rank, plan))
        change = (f"带权关节重叠 {old_depth:.1f} → {new_depth:.1f} mm" if reduced else
                  f"振荡评分降低 {1-ratio:.1%}" if ratio < .95 else "须通过网格改善检查")
        family = "接触" if reduced else plan.region if plan.angle == 1 else "角限"
        offer(candidate, trials, f"第 {stage} 轮 · {plan.describe()}，{change}", rank, not reduced and ratio >= .95, family)

    rounds = filled_attempts = count = 0
    if request.get("fill"):
        candidate = deepcopy(profile)
        pairs = []
        if not any(c.get("shareKey") for c in original["chains"].values()):
            count = supplement(candidate["definition"], set(request["weighted"]), pairs, linked, request["rest"])
        if not count:
            context += "未找到可安全补齐的独立链 · "
    if original["chains"] and len(locked) == len(original["chains"]) and not count:
        return dict(Base=base, Checks=probes(references), Note=(report+context).removesuffix(" · "))
    if len(original["chains"]) > len(locked) and not count:
        plans = search_plans(groups, contact_chains, settling)
        for stage in range(1, 4):
            rounds = stage
            previous = min((r for r,_ in measured), default=1)
            for plan in plans:
                evaluate(plan, stage)
            if not measured:
                break
            best, center = min(measured, key=lambda x: x[0])
            if stage > 1 and best > previous - .005:
                break
            plans = refine(center)
    if count:
        rounds = 1
        if progress:
            progress(f"检查 {count} 条可补齐骨链的摆幅与接触")
        # Keep every author joint untouched. Retry only the generated chains with
        # a smaller excursion if a surface check rejects the first candidate.
        def swing(result, slots):
            return 1000*amplitude(result, slots)

        first = len(original["chains"])
        generated = [chain for i,chain in candidate["definition"]["chains"].items() if i > first]
        gains = (1., 1.04, .96, 1.08, .92, 1.12, .88) if pairs else (1., .75, 1.2, 1.45, 1.6, 1.9, 2.5)
        variants = [(False, g, generated) for g in gains]
        short = [c for c in generated if len(c["j"]) < 5]
        if len(short) < len(generated) and not pairs:
            variants.extend((True, g, generated) for g in (0.7, 1.0, 1.5, 2.5))
            if short:
                variants.extend((False, g, short) for g in (1.0, 1.45))
        for rank, (fixed, gain, subset) in enumerate(variants):
            adjusted = deepcopy(profile)
            adjusted["definition"]["chains"].update(enumerate(deepcopy(subset), first+1))
            for i, chain in adjusted["definition"]["chains"].items():
                if i <= len(original["chains"]):
                    continue
                # For long chains try a fixed first weighted bone instead of turning
                # the whole accessory around its parent.
                if fixed and len(chain["j"]) >= 5:
                    chain["j"] = {i-1:j for i,j in chain["j"].items() if i > 1}
                    chain["j"][1] = {1: chain["j"][1][1], 2:0, 3:0, 4:-1, 5:0, 6:0, 7:{}}
                if gain == 1:
                    continue
                for joint in chain["j"].values():
                    for key in (2,3):
                        if 0 < joint[key] < 1:
                            joint[key] = min(.9999, joint[key] * gain)
                    if not pairs and gain > 1 and joint[4] > -1:
                        angle = math.acos(max(-1, min(1, joint[4]))) / (gain * gain)
                        joint[4], joint[5] = math.cos(angle), math.sin(angle)
            filled_attempts += 1
            if progress:
                progress(f"补链回放 {filled_attempts} / {len(variants)} · 检查对称与稳定性")
            trials = suite(adjusted)
            # Measure motion of skin-bearing nodes. A long control rod has
            # no vertices and can mask a stationary branch or a settled tip.
            new_slots = {s for s in trials[1]["Frames"][-1]
                         if s+1 in weighted and s not in references[1]["Frames"][-1]}
            if not new_slots:
                continue
            added = [[j[1][1] for j in c["j"].values()] for i,c in adjusted["definition"]["chains"].items()
                     if i > len(original["chains"])]
            def moving_enough(path):
                slots = [s for s in path[1:] if s in weighted]
                sibling = next((b for a,b in pairs if a[-1] == path[-1]), None)
                if not sibling:
                    return enough_swing(slots, request["rest"], swing(trials[1], slots))
                # For a unique verified sibling the reference is its actual
                # horizontal response, including genuinely restrained strips.
                peer = [s for s in sibling if s in weighted]
                a,b = swing(trials[1], slots), swing(references[1], peer)
                if min(a,b) < .5 or min(a,b)+1 < .8*max(a,b):
                    return False
                return balanced(swing(trials[2],slots), swing(references[2],peer))
            if not all(moving_enough(path) for path in added):
                continue
            movement = [measure(dict(Interval=r["Interval"], Frames=[
                {k:v for k,v in frame.items() if k in new_slots} for frame in r["Frames"]])) for r in trials[:3]]
            if (contacts_ok(before, [r["Metrics"] for r in trials]) and movement[0]["Tail"] < 1 and all(0.5 < t["Swing"] < 450 and t["Tail"] < 3
                    and t["Jump"] < 90 for t in movement[1:])):
                mode = "长链固定首骨" if fixed else "固定父骨"
                if pairs:
                    mode += f"，{len(pairs)} 条采用对侧约束"
                if gain != 1:
                    mode += f"，新链回正和阻尼 ×{gain:g}"
                offer(adjusted, trials, f"补齐 {len(subset)}/{count} 条独立骨链，{mode}，平移摆幅 {movement[1]['Swing']:.1f} mm，保留已有参数",
                      rank-len(variants), mirror=not fixed and gain == 1 and len(pairs) == count)
        note = "补链的摆幅、稳定性或接触检查未通过，保留原版"
    ordered = sorted(candidates, key=lambda item: item[0])
    # Near-identical damping variants must not crowd out a useful contact
    # or limit change before the first real surface test.
    finalists = []
    families = set()
    for _, family, entry in ordered:
        if family not in families and len(finalists) < 6:
            families.add(family)
            finalists.append(entry)
    for _, _, entry in ordered:
        if len(finalists) >= 6:
            break
        if not any(entry is row for row in finalists):
            finalists.append(entry)
    return dict(Base=base, Options=finalists, Checks=probes(references), Note=report+context+note,
                Attempts=len(seen)-1+filled_attempts, Rounds=rounds)


if __name__ == "__main__":
    try:
        request = json.load(sys.stdin.buffer)
        def progress(message):
            sys.stderr.buffer.write(("@progress " + message + "\n").encode("utf8", "replace"))
            sys.stderr.buffer.flush()
        if "equipmentOwner" in request:
            from pathlib import Path
            sys.path.insert(0, str(Path(__file__).resolve().parent))
            from ias_equipment_edit import process
            result = process(request, literal, encode)
        elif "calibrate" in request:
            from pathlib import Path
            sys.path.insert(0, str(Path(__file__).resolve().parent))
            from physics_calibration import process
            result = process(request, progress)
        elif "owner" in request:
            result = default_units(request["owner"], request.get("variants", False))
        elif "profiles" in request:
            result = linked_slots([literal(p)["definition"] for p in request["profiles"]])
        else:
            result = analyze(request, progress)
        print(json.dumps(result, allow_nan=False, separators=(",", ":")))
    except Exception as exc:
        sys.stderr.buffer.write(str(exc).encode("utf8", "replace"))
        sys.exit(1)
