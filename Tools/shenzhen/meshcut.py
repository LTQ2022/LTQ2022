"""Triangle-soup mesh clipping by axis-aligned planes (attributes interpolated)."""
import numpy as np


def soup(v, n, uv, f):
    """indexed -> soup dict: P (T,3,3), N (T,3,3), U (T,3,2)"""
    if uv is None:
        uv = np.zeros((len(v), 2))
    return dict(P=v[f].astype(np.float64), N=n[f].astype(np.float64), U=uv[f].astype(np.float64))


def cat(*ss):
    ss = [s for s in ss if s is not None and len(s['P'])]
    if not ss:
        return dict(P=np.zeros((0, 3, 3)), N=np.zeros((0, 3, 3)), U=np.zeros((0, 3, 2)))
    return {k: np.concatenate([s[k] for s in ss]) for k in ('P', 'N', 'U')}


def clip(s, axis, value, keep_below):
    """Keep the part of each triangle with P[axis] <= value (keep_below) or >= value."""
    P, N, U = s['P'], s['N'], s['U']
    if len(P) == 0:
        return s
    d = P[:, :, axis] - value
    if not keep_below:
        d = -d
    inside = d <= 1e-9
    cnt = inside.sum(1)
    out_P = [P[cnt == 3]]; out_N = [N[cnt == 3]]; out_U = [U[cnt == 3]]
    part = np.nonzero((cnt == 1) | (cnt == 2))[0]
    for t in part:
        polyP, polyN, polyU = [], [], []
        for a in range(3):
            b = (a + 1) % 3
            da, db = d[t, a], d[t, b]
            if da <= 1e-9:
                polyP.append(P[t, a]); polyN.append(N[t, a]); polyU.append(U[t, a])
            if (da <= 1e-9) != (db <= 1e-9):
                k = da / (da - db)
                polyP.append(P[t, a] + (P[t, b] - P[t, a]) * k)
                polyN.append(N[t, a] + (N[t, b] - N[t, a]) * k)
                polyU.append(U[t, a] + (U[t, b] - U[t, a]) * k)
        for i in range(1, len(polyP) - 1):
            out_P.append(np.array([[polyP[0], polyP[i], polyP[i + 1]]]))
            out_N.append(np.array([[polyN[0], polyN[i], polyN[i + 1]]]))
            out_U.append(np.array([[polyU[0], polyU[i], polyU[i + 1]]]))
    P2 = np.concatenate(out_P); N2 = np.concatenate(out_N); U2 = np.concatenate(out_U)
    # snap the cut coordinate exactly onto the plane (seams between pieces stay watertight)
    near = np.abs(P2[:, :, axis] - value) < 1e-6
    P2[:, :, axis][near] = value
    # drop slivers
    a = np.linalg.norm(np.cross(P2[:, 1] - P2[:, 0], P2[:, 2] - P2[:, 0]), axis=1)
    keep = a > 1e-10
    return dict(P=P2[keep], N=N2[keep], U=U2[keep])


def slab(s, axis, lo, hi):
    if lo is not None:
        s = clip(s, axis, lo, keep_below=False)
    if hi is not None:
        s = clip(s, axis, hi, keep_below=True)
    return s


def to_indexed(s, eps=1e-5):
    """weld identical corners (pos+normal+uv) -> v, n, uv, f"""
    P = s['P'].reshape(-1, 3); N = s['N'].reshape(-1, 3); U = s['U'].reshape(-1, 2)
    if len(P) == 0:
        return np.zeros((0, 3)), np.zeros((0, 3)), np.zeros((0, 2)), np.zeros((0, 3), np.int64)
    Nn = N / (np.linalg.norm(N, axis=1, keepdims=True) + 1e-12)
    key = np.concatenate([np.round(P / eps), np.round(Nn * 1000), np.round(U * 1e5)], 1).astype(np.int64)
    _, idx, inv = np.unique(key, axis=0, return_index=True, return_inverse=True)
    inv = inv.reshape(-1)
    return P[idx], Nn[idx], U[idx], inv.reshape(-1, 3)


def tris(s):
    return len(s['P'])
