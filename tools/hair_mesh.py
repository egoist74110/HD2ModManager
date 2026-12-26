"""Prepare a Z-up static hair primitive (NPZ, per-vertex attributes and tri).

Only join a hanging strand, narrow band and shorter tuft when the match is
unique. Keeping overlapping layers is the default. Requires numpy and scipy.
"""
import argparse
from pathlib import Path

import numpy as np
from scipy.sparse import coo_matrix
from scipy.sparse.csgraph import connected_components
from scipy.spatial import cKDTree


def prepare(mesh, *, braids_only=False):
    p, tri = mesh["pos"], mesh["tri"]
    if not len(tri) or not np.isfinite(p).all() or np.ptp(p[:, 2]) == 0:
        return dict(mesh), []
    # Normalize before grouping to keep unit changes out of seam detection.
    u = (p.astype(float) - p.min(0)) / np.ptp(p[:, 2])
    sites, ids = np.unique(u, axis=0, return_inverse=True)
    ids = ids.ravel()
    f = ids[tri]
    graph = coo_matrix((np.ones(f.size), (f.ravel(), np.roll(f, 1, axis=1).ravel())),
                       shape=(len(sites), len(sites)))
    _, labels = connected_components(graph, directed=False)
    groups = labels[ids]
    parts = {i: np.flatnonzero(labels == i) for i in np.unique(groups[tri])}
    lo = {i: sites[v].min(0) for i, v in parts.items()}
    hi = {i: sites[v].max(0) for i, v in parts.items()}
    height = {i: hi[i][2] - lo[i][2] for i in parts}
    width = {i: max((hi[i] - lo[i])[:2]) for i in parts}
    candidates = []
    for band in parts:
        w = width[band]
        if not 0 < height[band] <= w / 2:
            continue
        tree = cKDTree(sites[parts[band]])
        above, below = [], []
        for i, rows in parts.items():
            if i == band or not 0 < width[i] <= 4 * w:
                continue
            if height[i] > 3 * width[i] and abs(lo[i][2] - lo[band][2]) < w / 2:
                matches = above
            elif height[i] > width[i] and abs(hi[i][2] - hi[band][2]) < w / 2:
                matches = below
            else:
                continue
            dist, near = tree.query(sites[rows])
            j = dist.argmin()
            if dist[j] < w / 5:
                matches.append((i, rows[j], parts[band][near[j]]))
        if len(above) == len(below) == 1 and height[above[0][0]] > height[below[0][0]]:
            candidates.append((band, above[0], below[0]))
    used = [k for b, a, t in candidates for k in (b, a[0], t[0])]
    q = p.copy()
    normals = mesh["normals"].copy() if "normals" in mesh else None
    remove, matches = set(), []
    for band, shaft, tip in candidates:
        s, t = shaft[0], tip[0]
        if any(used.count(k) != 1 for k in (band, s, t)):
            continue
        mask = np.isin(groups, [s, band, t])
        for _, src, dst in (shaft, tip):
            q[ids == src] = p[np.flatnonzero(ids == dst)[0]]
        if normals is not None:
            # Match seam normals only inside this connected strand.
            _, inv = np.unique(q[mask], axis=0, return_inverse=True)
            inv = inv.ravel()
            total = np.zeros((inv.max()+1, 3))
            np.add.at(total, inv, normals[mask])
            length = np.linalg.norm(total, axis=1)
            # Opposing faces can cancel. Choose the most outward normal,
            # breaking ties geometrically so vertex order cannot decide.
            for j in np.flatnonzero(length < .1 * np.bincount(inv)):
                rows = np.flatnonzero(mask)[inv == j]
                center = (lo[groups[rows[0]]] + hi[groups[rows[0]]]) / 2
                radial = u[rows[0]] - center
                radial[2] = 0
                total[j] = max(normals[rows], key=lambda n: (n @ radial, *n))
                length[j] = np.linalg.norm(total[j])
            valid = length[inv] > 1e-6
            normals[np.flatnonzero(mask)[valid]] = (total[inv[valid]] / length[inv[valid], None])
        matches.append((s, band, t))
        if braids_only:
            # Only discard a unique broader overlay spanning the entire braid.
            layers = [i for i in parts if i not in used and width[i] > 1.5 * width[s]
                      and lo[i][2] <= lo[t][2] and hi[i][2] >= hi[s][2] - width[band]
                      and np.all(hi[i][:2] >= lo[s][:2]) and np.all(lo[i][:2] <= hi[s][:2])]
            if len(layers) == 1:
                remove.add(layers[0])
    result = dict(mesh, pos=q)
    if normals is not None:
        result["normals"] = normals
    if remove:
        keep = ~np.isin(groups, list(remove))
        result = {k: v[keep] for k, v in result.items() if k != "tri"}
        result["tri"] = (keep.cumsum()-1)[tri[keep[tri[:, 0]]]].astype(tri.dtype)
    return result, matches


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--braids-only", action="store_true")
    args = parser.parse_args()
    with np.load(args.source) as data:
        result, matches = prepare(data, braids_only=args.braids_only)
        print(f"matched strands: {len(matches)}, removed faces: {len(data['tri']) - len(result['tri'])}")
        with args.output.open("xb") as stream:
            np.savez(stream, **result)
