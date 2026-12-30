"""Try converted hair and cloth in the installed IAS solver and correct what misses the target."""
import math

FPS = 60
TURN, STOP, WALK = "turn", "stop", "walk"
START = 30


def names_of(definition):
    result = {n[1]: n[6] for n in definition.get("localBones", {}).values() if isinstance(n.get(6), str)}
    result.update((g[1], g[2]) for g in definition.get("guards", {}).values() if isinstance(g.get(2), str))
    return result


def slots_of(chain):
    return [j[1][1] for j in chain["j"].values()]


def _yaw(rows, angle, dx=0.):
    c, s, h, k = math.cos(angle), math.sin(angle), math.sin(angle / 2), math.cos(angle / 2)
    return [[c*x-s*y+dx, s*x+c*y, z, k*a-h*b, k*b+h*a, k*l+h*w, k*w-h*l] for x, y, z, a, b, l, w in rows]


def scenes(rest, walk):
    """Body motions as (rows, yaw, travel) per solver tick."""
    turn = [(rest, math.pi / 2 * min(1., max(0., (f - START) / 30)), 0.) for f in range(START + 30 + 150)]
    stop, x, speed = [], 0., 4.
    for f in range(START + 24 + 150):
        stop.append((rest, 0., x))
        # A constant speed is no motion at all to the solver, so it can start running.
        x += speed * min(1., max(0., 1 - (f - START) / 24)) / FPS
    result = {TURN: turn, STOP: stop}
    if walk:
        result[WALK] = [(row, 0., 0.) for row in walk]
    return result


def play(definition, scene, lua, solver, slots):
    """Solved minus animated position of each slot in the frame of the body."""
    sim = solver.new(lua.table_from([definition], recursive=True), False, None, None)
    solver.prepareSnapshots(sim)
    out = []
    for frame, (rows, angle, dx) in enumerate(scene):
        pose = lua.table_from(_yaw(rows, angle, dx), recursive=True)
        solved = solver.step(sim, pose, frame == 0, False, False)
        solver.display(sim, pose, solved, frame == 0, None, 1 / FPS)
        c, s = math.cos(angle), math.sin(angle)
        row = {}
        for slot in slots:
            v = solved[slot]
            if v:
                x, y, z = v[1] - dx, v[2], v[3]
                row[slot] = (c*x + s*y, c*y - s*x, z)
            else:
                row[slot] = tuple(rows[slot-1][:3])
        out.append(row)
    return out


# The limits are ratios, so they hold for a short strand as well as a long skirt.
# Each limit has room to the skirts and ribbons that were approved in the game. What
# misses it is brought well into their range, not just across the line.
STIFF, SUPPLE = .2, .35     # swing of the tip on a hard stop or turn, per length
WILD, CALM = 2.8, 2.5       # speed of the tip while walking, per speed of a pendulum of that length
RESTLESS, SETTLED = .3, .2  # movement per length still left at the end of the trial
MIN_LENGTH = .15    # shorter pieces hardly show
MIN_BEND = math.radians(60.)
MIN_SEGMENTS = 5    # with fewer it is a tab or an ornament and may well be firm
CLIP = .01
TICKS = 1 / FPS


def bend_of(joint):
    if joint.get(12) is not None:
        return max(joint[12], joint[13])
    return math.acos(max(-1., min(1., joint[4])))


class Strand:
    """One authored chain. Several units may carry a copy of it."""

    def __init__(self, key, unit, index, definition, rest):
        chain = definition["chains"][index]
        self.key, self.unit, self.index = key, unit, index
        self.slots = slots_of(chain)
        points = [rest[s-1][:3] for s in self.slots]
        self.length = sum(math.dist(a, b) for a, b in zip(points, points[1:]))
        self.drop = (points[0][2] - points[-1][2]) / self.length if self.length else 0.
        self.ends = points[0], points[-1]
        joints = list(chain["j"].values())[1:]
        self.bend = sum(bend_of(j) for j in joints)
        self.free = any(j[2] > 1e-6 for j in joints)
        self.carrier = False

    def measure(self, played, scene, joints, colliders):
        """Swing, speed and rest of the tip, and how deep the chain sinks into the body."""
        tip, root = self.slots[-1], self.slots[0]
        result = dict(swing=0., speed=0., restless=0., clip=0.)
        for name, rows in played.items():
            pose = scene[name]
            offset = [[a - b for a, b in zip(row[tip], frame[0][tip-1])] for row, frame in zip(rows, pose)]
            if name == WALK:
                # The first steps start from a standing pose.
                # A sleeve that hangs still moves against its stiff pose, and one that
                # follows the arm moves against its mount. Only a wild one does both.
                hung = [[a - b for a, b in zip(row[tip], row[root])] for row in rows]
                speeds = sorted(min(math.dist(a, b), math.dist(c, d)) * FPS for a, b, c, d in
                                zip(offset[90:], offset[91:], hung[90:], hung[91:]))
                result["speed"] = speeds[int(.95 * (len(speeds) - 1))] / math.sqrt(9.81 * self.length) if speeds else 0.
            else:
                last = offset[-1]
                result["swing"] = max(result["swing"], max(math.dist(v, last) for v in offset[START:]) / self.length)
                result["restless"] = max(result["restless"], max(math.dist(v, last) for v in offset[-30:]) / self.length)
            for row, frame in list(zip(rows, pose))[::6]:
                result["clip"] = max(result["clip"], sink(row, frame[0], joints, colliders))
        return result


def sink(row, frame, joints, colliders):
    depth = 0.
    for slot, radius, keys in joints:
        p = row[slot]
        for key in keys:
            col = colliders[key]
            a = _point(frame[col[1]-1], col[3], col[4], col[5])
            b = _point(frame[col[2]-1], col[6], col[7], col[8]) if col[10] else a
            axis = [y - x for x, y in zip(a, b)]
            size = sum(x * x for x in axis)
            t = min(1., max(0., sum((x-y) * z for x, y, z in zip(p, a, axis)) / size)) if size > 1e-12 else 0.
            depth = max(depth, radius + col[9] - math.dist(p, [x + t*y for x, y in zip(a, axis)]))
    return depth


def _point(pose, x, y, z):
    a, b, c, i, j, k, w = pose[:7]
    u, v, t = 2*(j*z-k*y), 2*(k*x-i*z), 2*(i*y-j*x)
    return a+x+w*u+j*t-k*v, b+y+w*v+k*u-i*t, c+z+w*t+i*v-j*u


def faults(strand, m, aim=False, loosen=False):
    """What misses the target, with its size. One means just at the limit."""
    loose = max(m["speed"] / (CALM if aim else WILD), m["restless"] / (SETTLED if aim else RESTLESS))
    if loose > 1:
        return {"loose": loose}
    # A trunk that whips throws the strands it carries. Pieces the author bound
    # tightly and hair styled upwards or sideways are meant to keep their shape.
    limit = SUPPLE if aim else STIFF
    # Sources whose dynamic bones were set by the author for another engine: any long hanging
    # chain has to show some swing, however tight its own stops are.
    if loosen and not strand.carrier and strand.drop > .5 and len(strand.slots) > 2 and m["swing"] < limit:
        return {"stiff": limit / max(1e-3, m["swing"])}
    if (not strand.carrier and strand.free and strand.drop > .5 and strand.bend > MIN_BEND
            and len(strand.slots) > MIN_SEGMENTS and m["swing"] < limit):
        return {"stiff": limit / max(1e-3, m["swing"])}
    return {}


STEPS = 5
# Drag comes first. What still whips gets less room to swing.
DRAGS = (.2, .3, .4, .5, .5)
ROOMS = (1., .85, .7, .5, .35)


def adjusted(chain, kind, step, loosen=False):
    """The authored chain changed by one step of the ladder. Step zero changes nothing."""
    if not step:
        return
    joints = list(chain["j"].values())[1:]
    if kind == "stiff":
        for j in joints:
            if 0 < j[2] < 1:
                rate = -math.log(1 - j[2]) * .5 ** step
                j[2] = -math.expm1(-rate)
            # More would hold the end to the animated pose. Less swings up with the steps.
            j[3] = min(j[3], .15)
            if loosen and bend_of(j) < math.radians(8. * step):
                if j.get(12) is not None:
                    j[12] = max(j[12], math.radians(8. * step))
                    j[13] = max(j[13], math.radians(8. * step))
                else:
                    j[4], j[5] = math.cos(math.radians(8. * step)), math.sin(math.radians(8. * step))
        # What no longer pulls the hair into its shape has to be replaced by its weight.
        full = -9.81 * TICKS * TICKS
        force = chain["force"]
        if force.get(3, 0.) > full:
            force[3] += (full - force[3]) * min(1., step / 3)
    else:
        for j in joints:
            j[3] = max(j[3], DRAGS[step-1])
            room = ROOMS[step-1]
            if room < 1 and bend_of(j) > .001:
                if j.get(12) is not None:
                    j[12] *= room
                    j[13] *= room
                else:
                    angle = bend_of(j) * room
                    j[4], j[5] = math.cos(angle), math.sin(angle)


def groups_of(strands, definitions):
    """Equal chains on one parent, mirrored chains and linked chains are changed together."""
    parent = {s.key: s.key for s in strands}

    def find(key):
        while parent[key] != key:
            key = parent[key]
        return key
    seen = {}
    for s in strands:
        d = definitions[s.unit]
        chain = d["chains"][s.index]
        above = {n[1]: n[2] for n in d.get("localBones", {}).values()}
        look = (above.get(s.slots[0]), round(chain["force"].get(3, 0.), 6),
                tuple((round(j[2], 3), round(j[3], 3), round(bend_of(j), 1)) for j in list(chain["j"].values())[1:]))
        parent[find(s.key)] = find(seen.setdefault((s.unit, look), s.key))
        for link in (d.get("links") or {}).values():
            pair = [next((o.key for o in strands if o.unit == s.unit and o.index == link[i]), None) for i in (1, 2)]
            if None not in pair:
                parent[find(pair[0])] = find(pair[1])
    # The two sleeves of a coat often belong to different units.
    for i, s in enumerate(strands):
        for o in strands[i+1:]:
            if len(o.slots) == len(s.slots) and abs(s.ends[0][0]) > .01 and all(
                    math.dist((-a[0], a[1], a[2]), b) < .02 for a, b in zip(s.ends, o.ends)):
                parent[find(s.key)] = find(o.key)
    result = {}
    for s in strands:
        result.setdefault(find(s.key), []).append(s)
    return list(result.values())


def verdict(group, measured, aim=False, loosen=False):
    """Faults of a group. One column of a skirt touching a leg does not condemn the sheet."""
    rows = [faults(s, measured[s.key], aim, loosen) for s in group]
    needed = max(1, math.ceil(len(rows) / 4))
    found = {}
    for kind in ("loose", "stiff"):
        sizes = sorted((r[kind] for r in rows if kind in r), reverse=True)
        if len(sizes) >= needed:
            found[kind] = sizes[needed-1]
    return found


def calibrate(definitions, rests, walks, weighted, lua, solver, progress=None, loosen=False):
    """Change the definitions in place and report each chain that missed the target."""
    copies, strands = {}, []
    order = sorted(range(len(definitions)), key=lambda i: -len(definitions[i]["chains"]))
    for unit in order:
        d = definitions[unit]
        names = names_of(d)
        for index, chain in d["chains"].items():
            slots = slots_of(chain)
            key = tuple(names.get(s, f"{unit}:{s}") for s in slots[1:])
            copies.setdefault(key, []).append((unit, index))
            if len(copies[key]) > 1 or len(slots) < 3:
                continue
            strand = Strand(key, unit, index, d, rests[unit])
            if strand.length >= MIN_LENGTH and any(s in weighted[unit] for s in slots[1:]):
                strands.append(strand)
    for s in strands:
        d = definitions[s.unit]
        above = {n[1]: n[2] for n in d.get("localBones", {}).values()}
        own = set(s.slots[1:])
        for other in d["chains"].values():
            bone = slots_of(other)[0]
            for _ in range(len(above)):
                if bone in own:
                    s.carrier = s.carrier or slots_of(other)[1] not in own
                    break
                bone = above.get(bone, 0)
    if not strands:
        return dict(Chains=0, Changes=[], Trials=0)

    original = [{i: _copy(c) for i, c in d["chains"].items()} for d in definitions]
    scene = {u: scenes(rests[u], walks[u]) for u in {s.unit for s in strands}}
    trials = 0

    def run(chosen):
        nonlocal trials
        measured = {}
        for unit in sorted({s.unit for s in chosen}):
            own = [s for s in strands if s.unit == unit]
            d = definitions[unit]
            slots = {x for s in own for x in s.slots}
            played = {name: play(d, rows, lua, solver, slots) for name, rows in scene[unit].items()}
            trials += 1
            for s in own:
                joints = [(j[1][1], j[6], [k for k in j.get(7, {}).values()
                                           if k in d.get("cols", {}) and d["cols"][k][10] in (0, 1) and not d["cols"][k].get(11)])
                          for j in list(d["chains"][s.index]["j"].values())[1:]]
                measured[s.key] = s.measure(played, scene[unit], joints, d.get("cols", {}))
        return measured

    def write(group, kind, step):
        for s in group:
            for unit, index in copies[s.key]:
                chain = _copy(original[unit][index])
                adjusted(chain, kind, step, loosen)
                definitions[unit]["chains"][index] = chain

    before = run(strands)
    open_groups, report = [], []
    for group in groups_of(strands, definitions):
        found = verdict(group, before, loosen=loosen)
        if found:
            kind, = found
            open_groups.append(dict(group=group, kind=kind, done=False))
    for g in open_groups:
        g["size"] = verdict(g["group"], before, aim=True, loosen=loosen)[g["kind"]]
        g["best"] = g["size"], 0
    for step in range(1, STEPS + 1):
        active = [g for g in open_groups if not g["done"]]
        if not active:
            break
        if progress:
            progress(f"第 {step} 轮 · 还有 {sum(len(g['group']) for g in active)} 条未达标")
        for g in active:
            write(g["group"], g["kind"], step)
        after = run([s for g in active for s in g["group"]])
        for g in active:
            clip = max(after[s.key]["clip"] - max(CLIP, before[s.key]["clip"]) for s in g["group"])
            if clip > CLIP or set(verdict(g["group"], after, loosen=loosen)) - {g["kind"]}:
                # This would trade one fault for another. The next step may still do.
                continue
            size = verdict(g["group"], after, aim=True, loosen=loosen).get(g["kind"], 0.)
            if size < g["best"][0]:
                g["best"], g["after"] = (size, step), after
            g["done"] = not size
    for g in open_groups:
        size, step = g["best"]
        # A change nobody can see is not worth leaving the authored values.
        if size > .8 * g["size"]:
            step = 0
        write(g["group"], g["kind"], step)
        for s in g["group"]:
            a, b = before[s.key], (g["after"] if step else before)[s.key]
            report.append(dict(Bone=s.key[0], Kind=g["kind"], Step=step, Solved=False,
                               Before=_shown(a), After=_shown(b)))
    if open_groups:
        # Everything together once more. Chains may touch, so the parts could differ from the whole.
        final = run(strands)
        for g in open_groups:
            rows = [r for r in report if r["Step"] and any(s.key[0] == r["Bone"] for s in g["group"])]
            worse = verdict(g["group"], final, loosen=loosen)
            if rows and verdict(g["group"], final, aim=True, loosen=loosen).get(g["kind"], 0.) >= g["size"]:
                write(g["group"], g["kind"], 0)
                for r in rows:
                    r.update(Step=0, Solved=False, After=r["Before"])
            for r in rows:
                if r["Step"]:
                    r["Solved"] = not worse
    return dict(Chains=len(strands), Changes=report, Trials=trials)


def _shown(m):
    return {k.capitalize(): round(v, 3) for k, v in m.items()}


def _copy(value):
    return {k: _copy(v) for k, v in value.items()} if isinstance(value, dict) else value


def process(request, progress=None):
    from lupa.luajit21 import LuaRuntime
    from physics_preview import driven_poses, encode, literal, solver_source
    units = request["calibrate"]
    profiles = [literal(u["profile"]) for u in units]
    definitions = [p["definition"] for p in profiles]
    for unit, profile in zip(units, profiles):
        if profile["unit"].lower() != unit["unit"] or profile["definition"]["count"] != len(unit["rest"]):
            raise ValueError("物理定义与成品骨架不匹配")
        if abs(profile["definition"].get("fixed_dt", TICKS) - TICKS) > 1e-6:
            raise ValueError("物理时间步不是每秒 60 次")
    texts = [encode(p) for p in profiles]
    lua = LuaRuntime(register_eval=False, register_builtins=False, unpack_returned_tuples=True)
    solver = lua.execute(solver_source(request["game"]))
    result = calibrate(definitions, [u["rest"] for u in units],
                       [driven_poses(d, u["poses"]) if u.get("poses") else None for d, u in zip(definitions, units)],
                       [set(u["weighted"]) for u in units], lua, solver, progress, request.get("loosen", False))
    payloads = []
    for before, profile in zip(texts, profiles):
        after = encode(profile)
        if literal("return " + after) != profile:
            raise ValueError("校准后的物理定义未通过回读")
        payloads.append(None if after == before else "return " + after)
    return dict(result, Payloads=payloads)
