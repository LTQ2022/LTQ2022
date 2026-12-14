#!/usr/bin/env python3
"""Planar bench of GameMain.DriveCar wall contact (M4) -- old vs new corner-yaw path.
Replicates: car steering (carTick latC/dMax/CtlCurve/rates), corner-arc sphere sweep
(r=0.03, skin 0.02), box sweep (stop margin 0.06), collide-and-slide with the
ImpactFeedback impulse (wall e/mu), CarMotion slide decay. Wall = plane x = W.
"""
import math, sys

HL, HW = 4.79 / 2, 1.82 / 2       # M4 collision box
WB, SMAX = 2.87, 0.56
M = 1600.0
DT = 1 / 60.0
W = HW + 0.10                      # wall face x (car centred at x=0)
MU = 0.35

def wall_e(vn):
    if vn < 0.5: return 0.0
    return 0.25 + (0.10 - 0.25) * min(1, max(0, (vn - 2) / 14))

PTS = [(sx, sz) for sx in (-HW, HW) for sz in (HL, -HL, 0.0, HL / 2, -HL / 2)] + [(0.0, HL), (0.0, -HL)]

def basis(h):
    f = (math.sin(h), math.cos(h)); r = (math.cos(h), -math.sin(h)); return f, r

def world(p, h, pos):
    f, r = basis(h); return (pos[0] + r[0] * p[0] + f[0] * p[1], pos[1] + r[1] * p[0] + f[1] * p[1])

def sphere_hit(start, end):
    """sphere r=0.03 moving start->end vs plane x=W (normal -x). returns f, delta, hit?"""
    dx, dz = end[0] - start[0], end[1] - start[1]
    ln = math.hypot(dx, dz)
    if ln < 0.002: return 1.0, (dx, dz), False
    if W - start[0] < 0.03: d = 0.0      # starts overlapping: distance 0
    elif dx <= 0: return 1.0, (dx, dz), False
    else:
        d = (W - 0.03 - start[0]) / (dx / ln)
        if d > ln: return 1.0, (dx, dz), False
    return max(0.0, min(1.0, (d - 0.02) / ln)), (dx, dz), True

def corner_sweep(h, pos, yaw, trans):
    frac = 1.0; hits = []
    if abs(yaw) < 0.0005: return 1.0, hits
    for p in PTS:
        s = world(p, h, pos)
        e = world(p, h + yaw, (pos[0] + trans[0], pos[1] + trans[1]))
        f, delta, hit = sphere_hit(s, e)
        if hit:
            ln = math.hypot(*delta)
            # Unity: a sphere that STARTS overlapping reports distance 0 and normal = -direction
            nrm = (-delta[0] / ln, -delta[1] / ln) if W - s[0] < 0.03 else (-1.0, 0.0)
            frac = min(frac, f); hits.append((nrm, f, delta))
    return frac, hits

def maxx(h, pos):
    return max(world((sx, sz), h, pos)[0] for sx in (-HW, HW) for sz in (-HL, HL))

def box_allow(h, pos, d, length):
    """box cast along unit d, travel length: returns allow, blocked"""
    if d[0] <= 1e-9: return length, False
    dist = (W - maxx(h, pos)) / d[0]
    if dist > length + 0.06: return length, False
    return max(0.0, dist - 0.06), True

def resolve(vel):
    n = (-1.0, 0.0)
    vn = -(vel[0] * n[0] + vel[1] * n[1])
    if vn <= 1e-3: return vel
    e = wall_e(vn); jn = (1 + e) * vn * M
    vt = (vel[0] + n[0] * vn, vel[1] + n[1] * vn)
    vtm = math.hypot(*vt)
    jt = min(MU * jn, vtm * M) if vtm > 1e-3 else 0.0
    t = (vt[0] / vtm, vt[1] / vtm) if vtm > 1e-3 else (0, 0)
    J = (n[0] * jn - t[0] * jt, n[1] * jn - t[1] * jt)
    return (vel[0] + J[0] / M, vel[1] + J[1] / M)

def run(new, steer_seq, v0=16.67):
    pos = [0.0, 0.0]; h = 0.0; speed = v0; slide = (0.0, 0.0); steer = 0.0
    t = 0.0; log = []; pushes = limits = 0; min_gap = 9.0; step = 0; wallStep = -99; wallN = None
    for (dur, sin) in steer_seq:
        tend = t + dur
        while t < tend - 1e-9:
            v = speed
            latC = 10 + 0.12 * min(abs(v), 40); vv = max(4, abs(v))
            dmax = min(SMAX, math.atan(latC * WB / (vv * vv)) + 0.01)
            e = 1 + 0.6 * min(1, max(0, (abs(v) - 12) / 30))
            ss = 0 if abs(sin) < 1e-4 else math.copysign(min(1, abs(sin)) ** e, sin)
            tgt = ss * dmax
            ret = abs(tgt) < abs(steer) or tgt * steer < 0
            steer += (tgt - steer) * min(1, DT * (9 if ret else 6))
            yawrate = v * math.tan(steer) / WB
            # throttle holds speed (calibrated top ~ above 60): keep v, wall friction removes some
            # slide decay (CarMotion.Step)
            sm = math.hypot(*slide)
            if sm > 0:
                ns = max(0, sm - 7.8 * DT); slide = (0, 0) if ns < 0.01 else (slide[0] * ns / sm, slide[1] * ns / sm)
            f, r = basis(h)
            yaw = yawrate * DT
            trans = (f[0] * v * DT + slide[0] * DT, f[1] * v * DT + slide[1] * DT)
            frac, _ = corner_sweep(h, pos, yaw, trans)
            pushed = False
            if frac < 0.999 and new:
                frac, hits = corner_sweep(h, pos, yaw, (0, 0))
                if frac < 0.999:
                    n = wallN if step - wallStep <= 6 else None
                    if n is not None and yaw * (r[0] * n[0] + r[1] * n[1]) > 0:
                        swing = max([-(d[0] * n[0] + d[1] * n[1]) for (_, _, d) in hits] + [0.0])
                        push = swing + 0.06; ok = False
                        for k in range(3):
                            if push > 0.25: break
                            save = pos[:]; pos[0] += n[0] * push; pos[1] += n[1] * push
                            f2, _ = corner_sweep(h, pos, yaw, (0, 0))
                            if f2 >= 0.999: ok = True; break
                            pos = save; push *= 1.8
                        if ok: frac = 1.0; pushes += 1; pushed = True
                        else: limits += 1
                    else: limits += 1
            corner_frac = frac
            h += yaw * frac
            f, r = basis(h)
            vel = (f[0] * speed + slide[0], f[1] * speed + slide[1])
            disp = (vel[0] * DT, vel[1] * DT)
            rem = disp
            for sweep in range(2):
                ln = math.hypot(*rem)
                if ln < 1e-5: break
                d = (rem[0] / ln, rem[1] / ln)
                allow, blocked = box_allow(h, pos, d, ln)
                if not new and sweep == 0 and corner_frac < 0.999: allow = min(allow, ln * corner_frac)
                pos[0] += d[0] * allow; pos[1] += d[1] * allow
                if allow >= ln - 1e-4 or not blocked: break
                wallN = (-1.0, 0.0); wallStep = step
                vel = resolve((f[0] * speed + slide[0], f[1] * speed + slide[1]))
                speed = vel[0] * f[0] + vel[1] * f[1]
                slide = (vel[0] - f[0] * speed, vel[1] - f[1] * speed)
                remv = (d[0] * (ln - allow), d[1] * (ln - allow))
                if remv[0] > 0: remv = (0.0, remv[1])
                rem = remv
            gap = W - maxx(h, pos)
            min_gap = min(min_gap, gap)
            t += DT; step += 1
            log.append((t, pos[0], pos[1], math.degrees(h), gap, speed * 3.6, frac, pushed))
    return log, pushes, limits, min_gap

def summary(tag, new, away):
    seq = [(0.3, 0.25), (0.5, -1.0 if away else 1.0)]
    log, pushes, limits, mg = run(new, seq)
    i0 = int(round(0.3 / DT)) - 1
    t0, x0, z0, h0, g0, v0, _, _ = log[i0]
    tleave = None
    for (t, x, z, h, g, v, fr, p) in log[i0 + 1:]:
        if tleave is None and g > 0.15 and (h0 - h) > 2: tleave = t - t0
    t1, x1, z1, h1, g1, v1, _, _ = log[-1]
    frozen = sum(1 for k in range(i0 + 1, len(log)) if abs(log[k][2] - log[k - 1][2]) < 1e-4)
    print(f"{tag:26s} gapPressed={g0:.3f} gapEnd={g1:.3f} minGap={mg:.3f} dHeading(away+)={h0 - h1:+.1f}deg "
          f"dz(0.5s)={z1 - z0:.2f}m vEnd={v1:.0f}km/h tLeave={tleave if tleave is None else round(tleave, 3)} "
          f"frozenSubsteps={frozen} pushes={pushes} limits={limits}")

if __name__ == "__main__":
    print("M4 60 km/h, wall 0.10 m right of the body; 0.3 s steer +0.25 into it, then 0.5 s:")
    for new in (False, True):
        for away in (True, False):
            summary(("NEW " if new else "OLD ") + ("steer away(left)" if away else "steer toward(right)"), new, away)

def timeline():
    log, pushes, limits, mg = run(True, [(0.3, 0.25), (0.5, -1.0)])
    i0 = int(round(0.3 / DT)) - 1
    h0 = log[i0][3]; last_contact = None
    for k in range(i0 + 1, len(log)):
        if log[k][4] < 0.02: last_contact = log[k][0] - log[i0][0]
    print("NEW away timeline (t after steer flip, heading away deg, gap m):")
    for k in range(i0 + 1, len(log), 3):
        t, x, z, h, g, v, fr, p = log[k]
        print(f"  t={t - log[i0][0]:.3f} hd={h0 - h:+5.1f} gap={g:.3f} v={v:.0f}")
    print("last substep with gap<0.02 m (in contact):", None if last_contact is None else round(last_contact, 3))

if __name__ == "__main__" and "-t" in sys.argv: timeline()
