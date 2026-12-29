"""Bind-space decisions common to authored joints and procedural springs."""

import math
from statistics import median


def edge_lengths(names, rest):
    if not rest or any(n not in rest for n in names):
        return ()
    points = [rest[n][3:12:4] for n in names]
    lengths = tuple(math.dist(a, b) for a, b in zip(points, points[1:]))
    if any(not math.isfinite(s) or s < 1e-6 for s in lengths):
        return ()
    return lengths


def bend_shares(lengths):
    """Partition a total turn by arc length, robust to a virtual control rod."""
    typical = median(lengths)
    spans = [min(2 * typical, s) for s in lengths]
    total = math.fsum(spans)
    return [s / total for s in spans]


def drag_per_step(fraction, dt):
    return -math.expm1(60 * dt * math.log1p(-fraction))


def local_response(lengths):
    """Return paired spring and 60 Hz drag floors for serial local bends.

    Inverse concentration counts equal-length spans. A single unusually
    long lever does not turn a short chain into a dense one. Increase return
    with drag so reduced jitter does not come at the cost of a slow recovery.
    """
    count = 1 / math.fsum(s*s for s in bend_shares(lengths))
    short = min(1., max(0., count - 3.))
    dense = min(1., max(0., (count - 4.) / 8.))
    return 6. + 2.4 * short + 3.3 * dense, .30 + .12 * short + .13 * dense


def _supported_spacing(spans):
    # A very short edge at a seam must not inflate the joint density.
    arc = math.fsum(spans)
    effective = arc * arc / math.fsum(x*x for x in spans)
    density = min(1., max(0., (effective/arc - 5.) / 3.))
    return arc, effective, density


def supported_taper(spans, expected, actual):
    """Allocate some return to the tip when long distal bends hit a cap.

    Short strips lack independent interior bends. Closely spaced joints
    already receive a separate damping correction in supported_response.
    """
    _, effective, density = _supported_spacing(spans)
    lost = 1. - math.fsum(actual) / math.fsum(expected)
    return min(.25, max(0., lost)) * max(0., 1. - 3./effective) * (1. - density)


def supported_rates(stem, spans, spring, taper):
    """Interpolate bending compliance along the centre of each link.

    Angular displacement under a given load is proportional to 1/k.
    The free control rod rotates the last bone but has no visible length,
    so estimate that final span from the real ones.
    """
    if taper <= 0.:
        return [spring] * (len(spans)+2)
    lengths = [stem, *spans, median(spans)]
    distance = math.fsum(lengths) - .5*(lengths[0]+lengths[-1])
    progress = -.5*lengths[0]
    rates = []
    for length in lengths:
        u = (progress+.5*length) / distance
        rates.append(spring / ((1.-u)/(1.-taper) + u/(1.+taper)))
        progress += length
    return rates


def supported_response(spans):
    """Restoring rate and drag at 60 Hz for a fixed driver and skinned links.

    Exclude the stem and unskinned lever. Closely spaced local bends in a
    long strip can amplify one another, whereas a short fringe needs little
    additional damping. These are continuous floors in target metres.
    """
    def ramp(value, lo, hi):
        return min(1., max(0., (value-lo) / (hi-lo)))
    arc, effective, density = _supported_spacing(spans)
    serial = ramp(effective, 3., 5.)
    # Closely spaced joints on short locks benefit from slightly more
    # return, but not the high drag of a long, dense strip. Taper that
    # extra drag with the squared reach of the moving section.
    dense = serial * density * ramp(arc, .35, .8)**2
    reach = ramp(arc, .5, .8)
    spring = 4. + .5*serial*(1-reach) + (2. - dense) * reach
    drag = .21 + .04*ramp(effective, 2., 3.) + .05*serial + .20*dense
    return spring, drag


def supported_slope(spans, cap):
    # Ramp up over physical distance, never just by the number of
    # interpolated joints. A virtual lever is not a skinned span.
    return cap * min(.30, median(spans)/.45)


def bound_curvature(limits, lengths, budget=math.radians(36.)):
    """Limit accumulated turn, never loosening a joint or flattening its ellipse."""
    for limit, share in zip(limits, bend_shares(lengths), strict=True):
        if limit["limit_kind"] in ("CONE", "SPHERICAL") and limit["limit_angle"] > 0:
            factor = min(1., budget * share / limit["limit_angle"])
            limit["limit_angle"] *= factor
            limit["limit_angle2"] *= factor


def active_paths(rows, weighted, rest):
    """Partition a forest without discarding indirectly driven parents.

    One child can continue a solved joint. Prefer a weighted continuation
    collinear with the incoming edge, then the longest supported subtree.
    Other siblings retain independent root swings. Ignore rootless cycles.
    """
    children = {n: [] for n in rows}
    roots = []
    for n, row in rows.items():
        parent = row.get("parentInExtra")
        # A cloth strip never continues the ornament it is sewn to.
        if parent in rows and bool(row.get("cloth")) == bool(rows[parent].get("cloth")):
            children[parent].append(n)
        else:
            roots.append(n)
    # The ornament is solved down to the bone which carries the cloth, even
    # where that bone has no vertices of its own.
    carriers = set()
    for n in weighted:
        while n in rows and rows[n].get("cloth"):
            n = rows[n].get("parentInExtra")
            if n in rows and not rows[n].get("cloth"):
                carriers.add(n)
    order = list(roots)
    for n in order:
        order.extend(children[n])
    support = {}
    continuation = {}
    for n in reversed(order):
        branches = [c for c in children[n] if c in support]
        if not branches and n not in weighted and n not in carriers:
            continue
        support[n] = int(n in weighted) + sum(support[c] for c in branches)
        if not branches:
            continue
        parent = rows[n].get("parentInExtra")

        def rank(c):
            direction = 0.
            sides = edge_lengths([parent, n, c], rest)
            if sides:
                a, b, d = (rest[k][3:12:4] for k in (parent, n, c))
                direction = sum((y-x)*(z-y) for x,y,z in zip(a,b,d)) / math.prod(sides)
            return c in weighted, round(direction, 6), support[c], tuple(rest[c][3:12:4]) if rest and c in rest else ()

        continuation[n] = max(branches, key=rank)
    starts = sorted(support.keys() - set(continuation.values()))
    for root in starts:
        path = [root]
        while path[-1] in continuation:
            path.append(continuation[path[-1]])
        yield path
