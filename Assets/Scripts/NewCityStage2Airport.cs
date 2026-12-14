using UnityEngine;

// Stage-2 builder A: airport + east ultra-long runway + ring-road links.
// Coordinates are FIXED by the stage-2 plan (metres, +x east, +z north,
// ground y=0): city x[-460,460] z[-460,460]; ring avenue centre x=580
// w22 z[-620,860]; airport x[700,1780] z[-600,-80]; base x[700,1780]
// z[20,800] (builder B, not built here - only the z=300 avenue is laid
// up to its west gate at x=700); east strip x[1780,1980] with the
// 1400m runway centre x=1900 w60 z[-600,800], numbered 18 north /
// 36 south; airport runway 980x45 centre (1240,-500), 09/27.
// Ground decals sit 2-7mm over the coordinator's y=0 physics slab:
// grass 0.002 < runway/road 0.003..0.0044 < AO 0.005 < paint 0.006
// < number decals 0.007. No physics slab / reserve base is laid here.
// Visual == collision everywhere; overhead items clear 2.4m and are
// registered with AddOverhead. Materials are the coordinator's set.
public partial class NewCityBuilder
{
    const float S2YGrass = 0.002f, S2YSand = 0.0025f, S2YWalk = 0.003f;
    const float S2YRunway = 0.003f, S2YRoad = 0.0035f, S2YApron = 0.0038f;
    const float S2YTaxi = 0.004f, S2YTaxi2 = 0.0044f, S2YJoint = 0.0048f;
    const float S2YPaint = 0.006f, S2YDecal = 0.007f;

    // ---- flat-rect / line helpers (x0<x1, z0<z1) ----
    static void S2Rect(Ctx ctx, string mat, float x0, float z0, float x1, float z1, float y, float uv = 0.05f)
    {
        ctx.B(mat).FlatQuad((x0 + x1) / 2, (z0 + z1) / 2, x1 - x0, z1 - z0, y, uv);
    }
    static void S2LineX(Ctx ctx, string mat, float x0, float x1, float z, float w, float y = S2YPaint)
    {
        ctx.B(mat).FlatQuad((x0 + x1) / 2, z, x1 - x0, w, y, 1f);
    }
    static void S2LineZ(Ctx ctx, string mat, float x, float z0, float z1, float w, float y = S2YPaint)
    {
        ctx.B(mat).FlatQuad(x, (z0 + z1) / 2, w, z1 - z0, y, 1f);
    }
    static void S2DashX(Ctx ctx, string mat, float x0, float x1, float z, float w, float dash, float gap)
    {
        for (float x = x0; x + dash <= x1 + 0.01f; x += dash + gap)
            S2LineX(ctx, mat, x, x + dash, z, w);
    }
    static void S2DashZ(Ctx ctx, string mat, float x, float z0, float z1, float w, float dash, float gap)
    {
        for (float z = z0; z + dash <= z1 + 0.01f; z += dash + gap)
            S2LineZ(ctx, mat, x, z, z + dash, w);
    }

    // Street lamp: pole+base carry the collider, arm/head are overhead.
    static void S2Lamp(Ctx ctx, float x, float z, float armDx, float armDz, float h = 7f)
    {
        ctx.Cylinder("s2_lamp_pole", "lamp", new Vector3(x, h / 2, z), 0.14f, h, "pole", 6, rTop: 0.09f);
        ctx.Cylinder("s2_lamp_base", "lamp", new Vector3(x, 0.3f, z), 0.26f, 0.6f, "darkMetal", 6);
        ctx.AoDisc(x, z, 0.8f);
        var top = new Vector3(x, h - 0.05f, z);
        var end = new Vector3(x + armDx * 2.4f, h + 0.15f, z + armDz * 2.4f);
        ctx.Tube(top, new Vector3(x + armDx * 1.2f, h + 0.28f, z + armDz * 1.2f), 0.07f, 0.055f, "pole", 4);
        ctx.Tube(new Vector3(x + armDx * 1.2f, h + 0.28f, z + armDz * 1.2f), end, 0.055f, 0.045f, "pole", 4);
        var hs = armDx != 0f ? new Vector3(1.2f, 0.16f, 0.45f) : new Vector3(0.45f, 0.16f, 1.2f);
        ctx.Box("s2_lamp_head", "lamp", end + new Vector3(0, -0.06f, 0), hs,
                "darkMetal", "darkMetal", 0.1f, 0.1f, collider: false);
        // glowing underside, normal facing down
        var arm = new Vector3(armDx, 0, armDz);
        var rgt = new Vector3(-armDz, 0, armDx);
        var c = end + new Vector3(0, -0.145f, 0);
        ctx.B("lampHead").Quad(c - arm * 0.5f - rgt * 0.17f, c + arm * 0.5f - rgt * 0.17f,
                               c + arm * 0.5f + rgt * 0.17f, c - arm * 0.5f + rgt * 0.17f,
                               new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1));
        ctx.AddOverhead("s2_lamp_head", end, hs);
    }

    // Runway/taxiway edge light: short post (collider) + glowing head
    // sitting inside the post's envelope, so no overhead entry.
    static void S2EdgeLight(Ctx ctx, float x, float z)
    {
        ctx.Cylinder("s2_edge_post", "prop", new Vector3(x, 0.28f, z), 0.07f, 0.56f, "pole", 6);
        ctx.Box("s2_edge_head", "prop", new Vector3(x, 0.65f, z), new Vector3(0.3f, 0.2f, 0.3f),
                "lampHead", "lampHead", 0.5f, 0.5f, collider: false);
    }

    // Axis-aligned fence run: posts + double-sided mesh + rails, one
    // collider per <=90m segment (posts/rails inside its envelope).
    // Stage-4 far-view fix: fence_mesh alpha coverage is 15% and the
    // coordinator material cutoff is 0.03, so distant mips (mean alpha
    // 0.15) pass everywhere and the fence reads as a solid dark band.
    // Geometry side: coarser 2.5m texture tile (was 2.0m) pushes the
    // solid-mip onset ~25% farther out, 8m post rhythm + mid rail give
    // a readable structure at distance. The material-side cure (cutoff
    // ~0.13, lighter tint, same _ALPHATEST_ON variant) is flagged to
    // the coordinator in the stage-4 east report.
    // 2026-12-14: knockable sections. Posts stay every 8 m (look above);
    // the chain-link screen + rails are cut into 2.67 m sections (three
    // per post bay), one Breakables instance each. Real mass: 2.1 m of
    // 3.8 mm chain-link ~3.5 kg/m^2 + three rails ~2.5 kg/m -> ~15 kg/m
    // -> ~40 kg per section, +15 kg for the 2.5 m post a section carries.
    // Clips/ties let go at ~15 km/h approach (PropKind.Fence); slower it
    // holds like a wall. Collider: the old envelope, cut per section.
    static void S2FenceRun(Ctx ctx, string name, float x0, float z0, float x1, float z1)
    {
        float dx = x1 - x0, dz = z1 - z0;
        float len = Mathf.Sqrt(dx * dx + dz * dz);
        bool alongX = Mathf.Abs(dx) >= Mathf.Abs(dz);
        int posts = Mathf.Max(1, Mathf.CeilToInt(len / 8f));
        int nSeg = posts * 3;
        float sl = len / nSeg;
        float yawX = alongX ? (dx >= 0f ? 0f : 180f) : (dz >= 0f ? -90f : 90f);
        for (int i = 0; i < nSeg; i++)
        {
            float t0 = (float)i / nSeg, t1 = (float)(i + 1) / nSeg;
            var a0 = new Vector3(x0 + dx * t0, 0f, z0 + dz * t0);
            var a1 = new Vector3(x0 + dx * t1, 0f, z0 + dz * t1);
            var mid = (a0 + a1) * 0.5f;
            ctx.BeginBreakable(ImpactFeedback.PropKind.Fence, mid, yawX, 2.4f);
            int carried = 0;
            if (i % 3 == 0)
            {
                ctx.Cylinder(name + "_post", "fence", new Vector3(a0.x, 1.25f, a0.z), 0.075f, 2.5f, "pole", 6, collider: false);
                carried++;
            }
            if (i == nSeg - 1)
            {
                ctx.Cylinder(name + "_post", "fence", new Vector3(a1.x, 1.25f, a1.z), 0.075f, 2.5f, "pole", 6, collider: false);
                carried++;
            }
            var mb = ctx.B("fenceMesh");
            var qa = new Vector3(a0.x, 0.25f, a0.z); var qb = new Vector3(a1.x, 0.25f, a1.z);
            var qc = new Vector3(a1.x, 2.35f, a1.z); var qd = new Vector3(a0.x, 2.35f, a0.z);
            float u0 = len * t0 * 0.4f, u1 = len * t1 * 0.4f;   // same texture phase as the old single quad
            mb.Quad(qa, qb, qc, qd, new Vector2(u0, 0), new Vector2(u1, 0), new Vector2(u1, 0.84f), new Vector2(u0, 0.84f));
            mb.Quad(qb, qa, qd, qc, new Vector2(u0, 0), new Vector2(u1, 0), new Vector2(u1, 0.84f), new Vector2(u0, 0.84f));
            var railS = alongX ? new Vector3(sl, 0.1f, 0.1f) : new Vector3(0.1f, 0.1f, sl);
            ctx.Box(name + "_rail_top", "fence", mid + new Vector3(0, 2.38f, 0), railS,
                    "pole", "pole", 0.2f, 0.2f, collider: false);
            var railM = alongX ? new Vector3(sl, 0.06f, 0.06f) : new Vector3(0.06f, 0.06f, sl);
            ctx.Box(name + "_rail_mid", "fence", mid + new Vector3(0, 1.3f, 0), railM,
                    "pole", null, 0.2f, 0.2f, collider: false);
            ctx.Box(name + "_rail_bot", "fence", mid + new Vector3(0, 0.22f, 0), railM,
                    "pole", null, 0.2f, 0.2f, collider: false);
            var ss = alongX ? new Vector3(sl, 2.4f, 0.3f) : new Vector3(0.3f, 2.4f, sl);
            ctx.AddBoxCollider(name, "fence", mid + new Vector3(0, 1.2f, 0), ss);
            var inst = ctx.CurrentBreakable;
            if (inst != null) { inst.length = sl; inst.mass = 15f * sl + 15f * carried; }
            ctx.EndBreakable();
        }
    }

    static void S2GatePillar(Ctx ctx, float x, float z)
    {
        ctx.Box("s2_gate_pillar", "prop", new Vector3(x, 1.8f, z), new Vector3(1.2f, 3.6f, 1.2f),
                "stone", "stone", 0.25f, 0.25f);
        ctx.Box("s2_gate_cap", "prop", new Vector3(x, 3.75f, z), new Vector3(1.5f, 0.3f, 1.5f),
                "darkMetal", "darkMetal", 0.25f, 0.25f, collider: false);
        ctx.Box("s2_gate_lamp", "prop", new Vector3(x, 4.1f, z), new Vector3(0.4f, 0.4f, 0.4f),
                "lampHead", "lampHead", 0.5f, 0.5f, collider: false);
        ctx.AddOverhead("s2_gate_cap", new Vector3(x, 3.95f, z), new Vector3(1.5f, 0.7f, 1.5f));
        ctx.AoAround(x, z, 1.2f, 1.2f, 0.8f);
    }

    // Coastal guardrail: visible posts every 8 m + two rails (0.30 m
    // upper beam, 0.24 m lower). 2026-12-14: knockable 2.67 m sections
    // (three per post bay). Real mass: two 3 mm steel beams ~10 kg/m +
    // ~20 kg per post carried -> ~27-47 kg. Bolts shear at ~18 km/h
    // approach (PropKind.GuardRail); slower it is a rigid barrier.
    static void S2Guardrail(Ctx ctx, float x0, float x1, float z)
    {
        float len = x1 - x0;
        int bays = Mathf.Max(1, Mathf.FloorToInt((len + 0.01f) / 8f));
        int nSeg = bays * 3;
        float sl = len / nSeg;
        for (int i = 0; i < nSeg; i++)
        {
            float sx0 = x0 + sl * i, sx1 = sx0 + sl, cx = (sx0 + sx1) * 0.5f;
            ctx.BeginBreakable(ImpactFeedback.PropKind.GuardRail, new Vector3(cx, 0f, z), 0f, 0.97f);
            int carried = 0;
            // the old posts stood at x0 + 8k; keep them where they were
            for (float px = x0 + Mathf.Ceil((sx0 - x0) / 8f - 1e-4f) * 8f; px < sx1 - 1e-3f || (i == nSeg - 1 && px <= x1 + 0.01f); px += 8f)
            {
                ctx.Cylinder("s2_rail_post", "prop", new Vector3(px, 0.45f, z), 0.09f, 0.9f, "pole", 6, collider: false);
                carried++;
            }
            ctx.Box("s2_rail_top", "prop", new Vector3(cx, 0.82f, z), new Vector3(sl, 0.3f, 0.08f),
                    "pole", "pole", 0.2f, 0.2f, collider: false);
            ctx.Box("s2_rail_low", "prop", new Vector3(cx, 0.45f, z), new Vector3(sl, 0.24f, 0.08f),
                    "pole", null, 0.2f, 0.2f, collider: false);
            ctx.AddBoxCollider("s2_guardrail", "prop", new Vector3(cx, 0.45f, z), new Vector3(sl, 0.9f, 0.28f));
            var inst = ctx.CurrentBreakable;
            if (inst != null) { inst.length = sl; inst.mass = 10f * sl + 20f * carried; }
            ctx.EndBreakable();
        }
    }

    // East-west runway with full markings. skipNorthX: connector centres
    // whose north edge lights are omitted so taxi routes stay clear.
    static void S2RunwayEW(Ctx ctx, float cx, float cz, float len, float wid,
                           string numWest, string numEast, float[] skipNorthX)
    {
        float x0 = cx - len / 2, x1 = cx + len / 2;
        S2Rect(ctx, "concreteDark", x0 - 2, cz - wid / 2 - 3, x1 + 2, cz + wid / 2 + 3, 0.0028f, 0.04f);
        S2Rect(ctx, "runwayMat", x0, cz - wid / 2, x1, cz + wid / 2, S2YRunway, 0.04f);
        S2LineX(ctx, "paintWhite", x0 + 2, x1 - 2, cz - wid / 2 + 1.5f, 0.9f);
        S2LineX(ctx, "paintWhite", x0 + 2, x1 - 2, cz + wid / 2 - 1.5f, 0.9f);
        S2DashX(ctx, "paintWhite", x0 + 100, x1 - 100, cz, 0.9f, 36f, 24f);
        int stripes = wid >= 55f ? 10 : 8;
        for (int end = 0; end < 2; end++)
        {
            float dir = end == 0 ? 1f : -1f;          // into the runway
            float thr = end == 0 ? x0 : x1;
            for (int i = 0; i < stripes; i++)
            {
                float off = (i - (stripes - 1) / 2f) * (wid * 0.72f / stripes);
                S2Rect(ctx, "paintWhite", Mathf.Min(thr + dir * 6, thr + dir * 36), cz + off - 0.9f,
                       Mathf.Max(thr + dir * 6, thr + dir * 36), cz + off + 0.9f, S2YPaint, 1f);
            }
            // touchdown-zone bars + aiming point, both sides of centreline
            foreach (float dist in new[] { 120f, 180f, 240f })
                for (int s = -1; s <= 1; s += 2)
                    S2Rect(ctx, "paintWhite", thr + dir * dist - 11, cz + s * wid * 0.17f - 0.9f,
                           thr + dir * dist + 11, cz + s * wid * 0.17f + 0.9f, S2YPaint, 1f);
            for (int s = -1; s <= 1; s += 2)
                S2Rect(ctx, "paintWhite", thr + dir * 320 - 22, cz + s * wid * 0.20f - 1.5f,
                       thr + dir * 320 + 22, cz + s * wid * 0.20f + 1.5f, S2YPaint, 1f);
        }
        // numbers: 09 read heading east (yaw 90), 27 heading west (yaw 270)
        ctx.B(numWest).FlatQuad01(x0 + 65, cz, wid * 0.34f, 22f, S2YDecal, 90f);
        ctx.B(numEast).FlatQuad01(x1 - 65, cz, wid * 0.34f, 22f, S2YDecal, 270f);
        for (float x = x0; x <= x1 + 0.01f; x += 60f)
        {
            S2EdgeLight(ctx, x, cz - wid / 2 - 2f);
            bool skip = false;
            foreach (float sx in skipNorthX) if (Mathf.Abs(x - sx) < 16f) skip = true;
            if (!skip) S2EdgeLight(ctx, x, cz + wid / 2 + 2f);
        }
        for (int i = 0; i < 6; i++) // threshold light rows
        {
            float off = -wid / 2 + wid * i / 5f;
            S2EdgeLight(ctx, x0 - 1.5f, cz + off);
            S2EdgeLight(ctx, x1 + 1.5f, cz + off);
        }
    }

    // North-south runway. skipWestZ: taxi crossings on the west side.
    static void S2RunwayNS(Ctx ctx, float cx, float cz, float len, float wid,
                           string numNorth, string numSouth, float[] skipWestZ)
    {
        float z0 = cz - len / 2, z1 = cz + len / 2;
        S2Rect(ctx, "concreteDark", cx - wid / 2 - 3, z0 - 2, cx + wid / 2 + 3, z1 + 2, 0.0028f, 0.04f);
        S2Rect(ctx, "runwayMat", cx - wid / 2, z0, cx + wid / 2, z1, S2YRunway, 0.04f);
        S2LineZ(ctx, "paintWhite", cx - wid / 2 + 1.5f, z0 + 2, z1 - 2, 0.9f);
        S2LineZ(ctx, "paintWhite", cx + wid / 2 - 1.5f, z0 + 2, z1 - 2, 0.9f);
        S2DashZ(ctx, "paintWhite", cx, z0 + 110, z1 - 110, 0.9f, 36f, 24f);
        int stripes = wid >= 55f ? 10 : 8;
        for (int end = 0; end < 2; end++)
        {
            float dir = end == 0 ? -1f : 1f;          // north end heads south
            float thr = end == 0 ? z1 : z0;
            for (int i = 0; i < stripes; i++)
            {
                float off = (i - (stripes - 1) / 2f) * (wid * 0.72f / stripes);
                S2Rect(ctx, "paintWhite", cx + off - 0.9f, Mathf.Min(thr + dir * 6, thr + dir * 36),
                       cx + off + 0.9f, Mathf.Max(thr + dir * 6, thr + dir * 36), S2YPaint, 1f);
            }
            foreach (float dist in new[] { 140f, 210f, 280f })
                for (int s = -1; s <= 1; s += 2)
                    S2Rect(ctx, "paintWhite", cx + s * wid * 0.17f - 0.9f, thr + dir * dist - 11,
                           cx + s * wid * 0.17f + 0.9f, thr + dir * dist + 11, S2YPaint, 1f);
            for (int s = -1; s <= 1; s += 2)
                S2Rect(ctx, "paintWhite", cx + s * wid * 0.20f - 1.5f, thr + dir * 360 - 22,
                       cx + s * wid * 0.20f + 1.5f, thr + dir * 360 + 22, S2YPaint, 1f);
        }
        // numbers per plan: 18 at the north end (read heading south,
        // yaw 180), 36 at the south end (read heading north, yaw 0)
        ctx.B(numNorth).FlatQuad01(cx, z1 - 70, wid * 0.34f, 26f, S2YDecal, 180f);
        ctx.B(numSouth).FlatQuad01(cx, z0 + 70, wid * 0.34f, 26f, S2YDecal, 0f);
        for (float z = z0; z <= z1 + 0.01f; z += 70f)
        {
            S2EdgeLight(ctx, cx + wid / 2 + 2f, z);
            bool skip = false;
            foreach (float sz in skipWestZ) if (Mathf.Abs(z - sz) < 28f) skip = true;
            if (!skip) S2EdgeLight(ctx, cx - wid / 2 - 2f, z);
        }
        for (int i = 0; i < 6; i++)
        {
            float off = -wid / 2 + wid * i / 5f;
            S2EdgeLight(ctx, cx + off, z0 - 1.5f);
            S2EdgeLight(ctx, cx + off, z1 + 1.5f);
        }
    }

    // Taxiway strips with yellow centreline + edge lines.
    static void S2TaxiEW(Ctx ctx, float x0, float x1, float cz, float wid, float y)
    {
        S2Rect(ctx, "concrete", x0, cz - wid / 2, x1, cz + wid / 2, y, 0.04f);
        S2LineX(ctx, "taxiYellow", x0, x1, cz, 0.3f);
        S2LineX(ctx, "taxiYellow", x0, x1, cz - wid / 2 + 1f, 0.2f);
        S2LineX(ctx, "taxiYellow", x0, x1, cz + wid / 2 - 1f, 0.2f);
    }
    static void S2TaxiNS(Ctx ctx, float cx, float z0, float z1, float wid, float y)
    {
        S2Rect(ctx, "concrete", cx - wid / 2, z0, cx + wid / 2, z1, y, 0.04f);
        S2LineZ(ctx, "taxiYellow", cx, z0, z1, 0.3f);
        S2LineZ(ctx, "taxiYellow", cx - wid / 2 + 1f, z0, z1, 0.2f);
        S2LineZ(ctx, "taxiYellow", cx + wid / 2 - 1f, z0, z1, 0.2f);
    }

    // Urban avenue markings on an EW road (centre zc, 16m carriageway).
    static void S2AvenueEW(Ctx ctx, float x0, float x1, float zc)
    {
        S2LineX(ctx, "paintYellow", x0, x1, zc - 0.16f, 0.15f);
        S2LineX(ctx, "paintYellow", x0, x1, zc + 0.16f, 0.15f);
        S2DashX(ctx, "paintWhite", x0 + 3, x1 - 3, zc - 4f, 0.15f, 3f, 3f);
        S2DashX(ctx, "paintWhite", x0 + 3, x1 - 3, zc + 4f, 0.15f, 3f, 3f);
        S2LineX(ctx, "paintWhite", x0, x1, zc - 7.7f, 0.15f);
        S2LineX(ctx, "paintWhite", x0, x1, zc + 7.7f, 0.15f);
    }
    static void S2AvenueNS(Ctx ctx, float xc, float z0, float z1)
    {
        S2LineZ(ctx, "paintYellow", xc - 0.16f, z0, z1, 0.15f);
        S2LineZ(ctx, "paintYellow", xc + 0.16f, z0, z1, 0.15f);
        S2DashZ(ctx, "paintWhite", xc - 4f, z0 + 3, z1 - 3, 0.15f, 3f, 3f);
        S2DashZ(ctx, "paintWhite", xc + 4f, z0 + 3, z1 - 3, 0.15f, 3f, 3f);
        S2LineZ(ctx, "paintWhite", xc - 7.7f, z0, z1, 0.15f);
        S2LineZ(ctx, "paintWhite", xc + 7.7f, z0, z1, 0.15f);
    }
    // Zebra across an EW road at x (stripes along z), and across NS at z.
    static void S2ZebraEW(Ctx ctx, float x, float zc, float half)
    {
        for (float off = -half + 0.8f; off < half; off += 1.6f)
            S2Rect(ctx, "paintWhite", x - 1.25f, zc + off - 0.4f, x + 1.25f, zc + off + 0.4f, S2YPaint, 1f);
    }
    static void S2ZebraNS(Ctx ctx, float xc, float z, float half)
    {
        for (float off = -half + 0.8f; off < half; off += 1.6f)
            S2Rect(ctx, "paintWhite", xc + off - 0.4f, z - 1.25f, xc + off + 0.4f, z + 1.25f, S2YPaint, 1f);
    }

    // Parking lot: asphalt, two stall rows, centre aisle dashes.
    static void S2ParkingLot(Ctx ctx, float x0, float x1, float z0, float z1)
    {
        S2Rect(ctx, "asphalt", x0, z0, x1, z1, S2YRoad, 0.125f);
        S2LineX(ctx, "paintWhite", x0, x1, z0 + 0.3f, 0.15f);
        S2LineX(ctx, "paintWhite", x0, x1, z1 - 0.3f, 0.15f);
        for (float x = x0 + 3f; x < x1 - 1f; x += 3f)
        {
            S2LineZ(ctx, "paintWhite", x, z0 + 0.3f, z0 + 5.8f, 0.12f);
            S2LineZ(ctx, "paintWhite", x, z1 - 5.8f, z1 - 0.3f, 0.12f);
        }
        S2DashX(ctx, "paintWhite", x0 + 6, x1 - 6, (z0 + z1) / 2, 0.15f, 3f, 3f);
        // olive hedge islands + topiary at the lot corners
        for (int i = 0; i < 4; i++)
        {
            float hx = x0 + (x1 - x0) * (i + 0.5f) / 4f;
            ctx.Box("s2_hedge", "prop", new Vector3(hx, 0.45f, (z0 + z1) / 2),
                    new Vector3(6f, 0.9f, 1.6f), "olive", "olive", 0.3f, 0.3f);
        }
    }

    static void S2Windsock(Ctx ctx, float x, float z)
    {
        ctx.Cylinder("s2_sock_pole", "prop", new Vector3(x, 3f, z), 0.09f, 6f, "pole", 6);
        ctx.AoDisc(x, z, 0.7f);
        var p = new Vector3(x, 5.8f, z);
        string[] band = { "yellow", "white", "yellow" };
        float[] rr = { 0.45f, 0.34f, 0.24f, 0.14f };
        for (int i = 0; i < 3; i++)
        {
            var q = p + new Vector3(1.1f, -0.12f, 0);
            ctx.Tube(p, q, rr[i], rr[i + 1], band[i], 8);
            p = q;
        }
        ctx.AddOverhead("s2_windsock", new Vector3(x + 1.65f, 5.6f, z), new Vector3(3.4f, 1f, 1f));
    }

    // ---- stage-4 helpers (airport detail pass) ----
    static void S4Tree(Ctx ctx, float x, float z, float s, int seed)
    {
        // stage-4 fix: east blob canopies read as green diamonds;
        // reuse the city leaf-card tree (same partial class, low cost:
        // ~20 call sites, cards merge into chunk leafcard meshes)
        Tree(ctx, x, z, s * 1.05f);
    }

    static void S4Cone(Ctx ctx, float x, float z)
    {
        ctx.Cylinder("s4_cone", "prop", new Vector3(x, 0.31f, z), 0.19f, 0.62f, "cone", 8, rTop: 0.05f);
        ctx.Cylinder("s4_cone_band", "prop", new Vector3(x, 0.36f, z), 0.125f, 0.16f, "white", 8,
                     collider: false, rTop: 0.105f);
        ctx.Cylinder("s4_cone_base", "prop", new Vector3(x, 0.025f, z), 0.19f, 0.05f, "cone", 8,
                     collider: false);
    }

    // Small wheel pair visual; the host vehicle's envelope collider
    // (added by the caller) covers the wheels' footprint.
    static void S4Wheels(Ctx ctx, float cx, float cz, float dx, float dz, float r)
    {
        foreach (float sx in new[] { -dx, dx })
            foreach (float sz in new[] { -dz, dz })
                ctx.Box("s4_wheel", "prop", new Vector3(cx + sx, r, cz + sz),
                        new Vector3(r * 2f, r * 2f, 0.24f), "tyre", "tyre", 0.3f, 0.3f, collider: false);
    }

    // Baggage tractor + two dollies in a row along +x, suitcases aboard.
    static void S4BaggageTrain(Ctx ctx, float x, float z)
    {
        ctx.AddBoxCollider("s4_tractor", "prop", new Vector3(x, 0.85f, z), new Vector3(2.8f, 1.7f, 1.5f));
        ctx.Box("s4_tractor_body", "prop", new Vector3(x, 0.72f, z), new Vector3(2.8f, 0.85f, 1.45f),
                "yellow", "yellow", 0.2f, 0.2f, collider: false);
        ctx.Box("s4_tractor_cab", "prop", new Vector3(x + 0.55f, 1.42f, z), new Vector3(1.25f, 0.62f, 1.3f),
                "terminalGlass", "darkMetal", 0.3f, 0.3f, collider: false);
        S4Wheels(ctx, x, z, 0.95f, 0.68f, 0.34f);
        ctx.AoDisc(x, z, 2.0f);
        string[] caseMats = { "accent", "binGreen", "tlRedOff", "pavilionRoof", "yellow", "darkMetal" };
        for (int d = 0; d < 2; d++)
        {
            float dx = x - 4.1f - d * 4.4f;
            ctx.AddBoxCollider("s4_dolly", "prop", new Vector3(dx, 1.0f, z), new Vector3(3.4f, 2.0f, 1.9f));
            ctx.Box("s4_dolly_deck", "prop", new Vector3(dx, 0.62f, z), new Vector3(3.4f, 0.22f, 1.9f),
                    "pole", "darkMetal", 0.2f, 0.2f, collider: false);
            foreach (float px in new[] { -1.55f, 1.55f })
                foreach (float pz in new[] { -0.82f, 0.82f })
                    ctx.Cylinder("s4_dolly_post", "prop", new Vector3(dx + px, 1.32f, z + pz),
                                 0.05f, 1.2f, "pole", 5, collider: false);
            ctx.Box("s4_dolly_roof", "prop", new Vector3(dx, 1.98f, z), new Vector3(3.5f, 0.1f, 2.0f),
                    "white", "white", 0.2f, 0.2f, collider: false);
            for (int i = 0; i < 5; i++)
                ctx.Box("s4_suitcase", "prop",
                        new Vector3(dx - 1.25f + i * 0.62f, 0.98f + (i % 2) * 0.42f, z + (i % 3 - 1) * 0.38f),
                        new Vector3(0.55f, 0.42f, 0.72f), caseMats[(d * 5 + i) % caseMats.Length],
                        caseMats[(d * 5 + i) % caseMats.Length], 0.3f, 0.3f, collider: false);
            S4Wheels(ctx, dx, z, 1.25f, 0.82f, 0.3f);
            ctx.Tube(new Vector3(dx + 1.7f, 0.45f, z), new Vector3(dx + 2.35f, 0.45f, z),
                     0.045f, 0.045f, "pole", 5);
            ctx.AoDisc(dx, z, 2.1f);
        }
    }

    // Ground power unit + cable to the fuselage belly.
    static void S4Gpu(Ctx ctx, float x, float z, float cableToX, float cableToZ)
    {
        ctx.Box("s4_gpu", "prop", new Vector3(x, 0.72f, z), new Vector3(2.3f, 1.15f, 1.45f),
                "yellow", "darkMetal", 0.2f, 0.2f);
        ctx.Box("s4_gpu_panel", "prop", new Vector3(x, 0.85f, z - 0.74f), new Vector3(1.5f, 0.7f, 0.05f),
                "darkMetal", "darkMetal", 0.3f, 0.3f, collider: false);
        S4Wheels(ctx, x, z, 0.8f, 0.66f, 0.3f);
        ctx.Tube(new Vector3(x, 0.35f, z), new Vector3((x + cableToX) / 2, 0.12f, (z + cableToZ) / 2),
                 0.05f, 0.05f, "tyre", 5);
        ctx.Tube(new Vector3((x + cableToX) / 2, 0.12f, (z + cableToZ) / 2),
                 new Vector3(cableToX, 1.15f, cableToZ), 0.05f, 0.05f, "tyre", 5);
        ctx.AoDisc(x, z, 1.7f);
    }

    // Catering truck: chassis collider low, raised body overhead
    // (underside y=3.0, clear of people/cars passing beneath).
    static void S4CateringTruck(Ctx ctx, float x, float z)
    {
        ctx.AddBoxCollider("s4_catering_chassis", "prop", new Vector3(x, 0.8f, z), new Vector3(7.6f, 1.6f, 2.5f));
        ctx.Box("s4_catering_cab", "prop", new Vector3(x + 3.1f, 1.15f, z), new Vector3(1.7f, 1.9f, 2.3f),
                "white", "white", 0.2f, 0.2f);
        ctx.Box("s4_catering_glass", "prop", new Vector3(x + 3.98f, 1.55f, z), new Vector3(0.06f, 0.8f, 2.0f),
                "terminalGlass", "terminalGlass", 0.3f, 0.3f, collider: false);
        ctx.Box("s4_catering_frame", "prop", new Vector3(x - 0.6f, 0.95f, z), new Vector3(5.6f, 0.5f, 2.3f),
                "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
        S4Wheels(ctx, x + 0.4f, z, 2.6f, 1.08f, 0.46f);
        foreach (float lx in new[] { x - 2.9f, x + 1.7f }) // scissor lift legs
        {
            ctx.Tube(new Vector3(lx, 1.2f, z - 0.95f), new Vector3(lx + 0.9f, 3.0f, z - 0.95f), 0.07f, 0.07f, "pole", 5);
            ctx.Tube(new Vector3(lx + 0.9f, 1.2f, z - 0.95f), new Vector3(lx, 3.0f, z - 0.95f), 0.07f, 0.07f, "pole", 5);
            ctx.Tube(new Vector3(lx, 1.2f, z + 0.95f), new Vector3(lx + 0.9f, 3.0f, z + 0.95f), 0.07f, 0.07f, "pole", 5);
            ctx.Tube(new Vector3(lx + 0.9f, 1.2f, z + 0.95f), new Vector3(lx, 3.0f, z + 0.95f), 0.07f, 0.07f, "pole", 5);
        }
        ctx.Box("s4_catering_body", "prop", new Vector3(x - 0.6f, 4.2f, z), new Vector3(6.2f, 2.4f, 2.5f),
                "white", "white", 0.15f, 0.15f, collider: false);
        ctx.Box("s4_catering_stripe", "prop", new Vector3(x - 0.6f, 3.55f, z), new Vector3(6.24f, 0.42f, 2.54f),
                "pavilionRoof", "pavilionRoof", 0.2f, 0.2f, collider: false);
        ctx.AddOverhead("s4_catering_body_oh", new Vector3(x - 0.6f, 4.2f, z), new Vector3(6.24f, 2.4f, 2.54f));
        ctx.AoDisc(x, z, 4.2f);
    }

    // Belt loader parked level beside the rear hold (belt underside
    // y=2.45, registered overhead; chassis carries the collider).
    static void S4BeltLoader(Ctx ctx, float x, float z)
    {
        ctx.AddBoxCollider("s4_belt_chassis", "prop", new Vector3(x, 1.45f, z), new Vector3(4.6f, 2.9f, 1.7f));
        ctx.Box("s4_belt_body", "prop", new Vector3(x, 0.78f, z), new Vector3(4.6f, 0.95f, 1.65f),
                "yellow", "yellow", 0.2f, 0.2f, collider: false);
        ctx.Box("s4_belt_seat", "prop", new Vector3(x - 1.7f, 1.45f, z), new Vector3(0.7f, 0.5f, 0.8f),
                "darkMetal", "darkMetal", 0.3f, 0.3f, collider: false);
        S4Wheels(ctx, x, z, 1.7f, 0.74f, 0.36f);
        foreach (float px in new[] { x - 1.9f, x + 1.9f })
            ctx.Cylinder("s4_belt_post", "prop", new Vector3(px, 1.85f, z), 0.07f, 1.2f, "pole", 5,
                         collider: false);
        ctx.Box("s4_belt", "prop", new Vector3(x, 2.62f, z), new Vector3(6.4f, 0.34f, 1.05f),
                "darkMetal", "tyre", 0.15f, 0.15f, collider: false);
        foreach (float pz in new[] { z - 0.56f, z + 0.56f })
            ctx.Box("s4_belt_rail", "prop", new Vector3(x, 2.86f, pz), new Vector3(6.4f, 0.16f, 0.07f),
                    "yellow", "yellow", 0.2f, 0.2f, collider: false);
        ctx.AddOverhead("s4_belt_oh", new Vector3(x, 2.7f, z), new Vector3(6.4f, 0.55f, 1.2f));
        ctx.AoDisc(x, z, 2.8f);
    }

    // Pushback tug + towbar toward the nose gear.
    static void S4PushbackTug(Ctx ctx, float x, float z, float gearX, float gearZ)
    {
        ctx.AddBoxCollider("s4_tug", "prop", new Vector3(x, 0.75f, z), new Vector3(3.1f, 1.5f, 1.85f));
        ctx.Box("s4_tug_body", "prop", new Vector3(x, 0.55f, z), new Vector3(3.1f, 0.85f, 1.85f),
                "yellow", "darkMetal", 0.2f, 0.2f, collider: false);
        ctx.Box("s4_tug_cab", "prop", new Vector3(x - 0.4f, 1.22f, z), new Vector3(1.3f, 0.55f, 1.5f),
                "terminalGlass", "darkMetal", 0.3f, 0.3f, collider: false);
        S4Wheels(ctx, x, z, 1.05f, 0.8f, 0.4f);
        ctx.Tube(new Vector3(x - 1.6f, 0.35f, z), new Vector3(gearX, 0.35f, gearZ), 0.06f, 0.06f, "pole", 5);
        ctx.AoDisc(x, z, 2.2f);
    }

    // Boarding pier stub + jet bridge to the L1 door of a nose-east
    // airliner parked at z=-248 (door centre doorX, sill y~3.3).
    // Tunnel floor y=3.4: 3.4m clear over the equipment road it
    // crosses; support column stands north of that road (z=-225).
    static void S4JetBridge(Ctx ctx, float doorX)
    {
        // pier stub z[-208,-174] against the terminal south face; it
        // interrupts the south service road like a real finger pier.
        ctx.Box("s4_pier", "building", new Vector3(doorX, 5.5f, -191f), new Vector3(18f, 11f, 34f),
                "terminalWall", "roof", 0.04f, 0.04f);
        if (doorX > 1300f) // east pier sits past the terminal end wall:
        {                  // link block ties it back to the corner
            ctx.Box("s4_pier_link", "building", new Vector3(1331.5f, 5.5f, -180f),
                    new Vector3(7f, 11f, 12f), "terminalWall", "roof", 0.04f, 0.04f);
            ctx.WallQuad(new Vector3(1331.5f, 7.6f, -186.06f), 6f, 3.4f, 0f, "terminalGlass");
            ctx.AoAround(1331.5f, -180f, 7f, 12f, 1.2f);
        }
        ctx.AoAround(doorX, -191f, 18f, 34f, 1.4f);
        ctx.Box("s4_pier_roof", "building", new Vector3(doorX, 11.25f, -191f), new Vector3(19f, 0.5f, 35f),
                "roof", "roof", 0.05f, 0.05f, collider: false);
        ctx.AddOverhead("s4_pier_roof_oh", new Vector3(doorX, 11.25f, -191f), new Vector3(19f, 0.5f, 35f));
        ctx.WallQuad(new Vector3(doorX, 7.6f, -208.06f), 15f, 3.4f, 0f, "terminalGlass");
        ctx.WallQuad(new Vector3(doorX - 9.06f, 7.6f, -191f), 30f, 3.4f, 270f, "terminalGlass");
        ctx.WallQuad(new Vector3(doorX + 9.06f, 7.6f, -191f), 30f, 3.4f, 90f, "terminalGlass");
        ctx.Box("s4_pier_band", "building", new Vector3(doorX, 10.1f, -208.1f), new Vector3(18.2f, 0.7f, 0.25f),
                "yellow", "yellow", 0.1f, 0.1f, collider: false);
        ctx.AddOverhead("s4_pier_band_oh", new Vector3(doorX, 10.1f, -208.1f), new Vector3(18.2f, 0.7f, 0.3f));
        foreach (float dx in new[] { doorX - 4.5f, doorX + 4.5f }) // ground doors
            ctx.WallQuad(new Vector3(dx, 1.6f, -208.06f), 3.2f, 3.2f, 0f, "darkMetal");
        for (float x = doorX - 7.5f; x <= doorX + 7.6f; x += 3f) // pier mullions
            ctx.Box("s4_pier_mullion", "building", new Vector3(x, 7.6f, -208f), new Vector3(0.22f, 3.4f, 0.3f),
                    "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);

        // rotunda column at the pier's south-east corner
        float rx = doorX + 5f, rz = -210.5f;
        ctx.Cylinder("s4_bridge_rotunda", "building", new Vector3(rx, 2.9f, rz), 3.1f, 5.8f, "stone", 12);
        ctx.Cylinder("s4_bridge_rotunda_cap", "building", new Vector3(rx, 5.95f, rz), 3.35f, 0.3f,
                     "darkMetal", 12, collider: false);
        ctx.AddOverhead("s4_bridge_rotunda_cap_oh", new Vector3(rx, 5.95f, rz), new Vector3(6.7f, 0.3f, 6.7f));
        ctx.AoDisc(rx, rz, 3.8f);

        // tunnel: two telescoping sections rotunda -> cab
        var from = new Vector3(rx, 4.55f, rz);
        var to = new Vector3(doorX, 4.55f, -243.6f);
        var dir = to - from; dir.y = 0f;
        float tlen = dir.magnitude; dir /= tlen;
        float yaw = Mathf.Atan2(-dir.z, dir.x) * Mathf.Rad2Deg; // local +x -> dir
        var perp = new Vector3(-dir.z, 0f, dir.x);
        for (int s = 0; s < 2; s++)
        {
            float t0 = s == 0 ? 0f : 0.46f, t1 = s == 0 ? 0.54f : 1f;
            var c = from + dir * (tlen * (t0 + t1) / 2f);
            float sl = tlen * (t1 - t0) + 0.6f;
            float wid = s == 0 ? 2.35f : 2.1f;
            float cy = s == 0 ? 4.62f : 4.48f;
            ctx.RotBox("s4_bridge_tunnel", "building", new Vector3(c.x, cy, c.z),
                       new Vector3(sl, 2.3f, wid), yaw, "white", "roof", 0.06f, 0.06f, collider: false);
            foreach (float ps in new[] { -1f, 1f }) // window strips
            {
                var wc = c + perp * (ps * (wid / 2f + 0.03f));
                ctx.RotBox("s4_bridge_windows", "building", new Vector3(wc.x, cy + 0.32f, wc.z),
                           new Vector3(sl * 0.94f, 0.72f, 0.06f), yaw, "terminalGlass", "terminalGlass",
                           0.1f, 0.1f, collider: false);
            }
            ctx.RotBox("s4_bridge_skirt", "building", new Vector3(c.x, cy - 1.22f, c.z),
                       new Vector3(sl, 0.16f, wid - 0.3f), yaw, "darkMetal", "darkMetal",
                       0.1f, 0.1f, collider: false);
        }
        var midT = from + dir * (tlen / 2f);
        ctx.AddOverhead("s4_bridge_tunnel_oh", new Vector3(midT.x, 4.55f, midT.z),
                        new Vector3(Mathf.Abs(dir.x) * tlen + 3.4f, 2.7f, Mathf.Abs(dir.z) * tlen + 3.4f));

        // support column + wheel bogie, north of the equipment road
        var colP = from + dir * (tlen * 0.42f);
        ctx.Box("s4_bridge_column", "building", new Vector3(colP.x, 1.7f, colP.z),
                new Vector3(0.75f, 3.4f, 0.75f), "pole", "pole", 0.2f, 0.2f);
        ctx.RotBox("s4_bridge_bogie", "building", new Vector3(colP.x, 0.42f, colP.z),
                   new Vector3(2.6f, 0.55f, 1.05f), yaw, "darkMetal", "darkMetal", 0.2f, 0.2f);
        ctx.AoDisc(colP.x, colP.z, 1.8f);

        // cab + bellows against the fuselage (surface z=-246.0 at door
        // height; bellows face at -246.0 touches, never penetrates)
        ctx.Box("s4_bridge_cab", "building", new Vector3(doorX, 4.6f, -243.35f),
                new Vector3(3.7f, 2.7f, 3.1f), "white", "roof", 0.08f, 0.08f, collider: false);
        ctx.Box("s4_bridge_cab_glass", "building", new Vector3(doorX, 5.05f, -241.78f),
                new Vector3(3.2f, 0.85f, 0.06f), "terminalGlass", "terminalGlass", 0.1f, 0.1f, collider: false);
        ctx.Box("s4_bridge_bellows", "building", new Vector3(doorX, 4.45f, -245.78f),
                new Vector3(2.3f, 2.45f, 0.45f), "darkMetal", "darkMetal", 0.15f, 0.15f, collider: false);
        // accordion ribs so the bellows reads as a folded canopy
        // against the fuselage in the head-on frame (stage-4 fix)
        foreach (float ribZ in new[] { -245.95f, -245.78f, -245.61f })
            ctx.Box("s4_bridge_bellows_rib", "building", new Vector3(doorX, 4.45f, ribZ),
                    new Vector3(2.42f, 2.57f, 0.09f), "tyre", "tyre", 0.15f, 0.15f, collider: false);
        ctx.AddOverhead("s4_bridge_cab_oh", new Vector3(doorX, 4.6f, -244.3f), new Vector3(3.7f, 2.7f, 3.9f));
    }

    static void BuildStage2Airport(Ctx ctx)
    {
        string prevChunk = ctx.chunk;

        // ================= ringroad chunk =================
        // Ring avenue, approach road, city-base avenue, coastal road,
        // beach and sea, plus the grass corridors between city/airport.
        ctx.chunk = "ringroad";
        S2Rect(ctx, "grass", 460, -600, 700, 860, S2YGrass, 0.08f);       // city<->airport/base corridor
        S2Rect(ctx, "grass", -460, -600, 460, -460, S2YGrass, 0.08f);     // south of the city
        S2Rect(ctx, "grass", -460, -665, 1980, -600, S2YGrass, 0.08f);    // coastal strip

        // --- ring avenue x=580 w22 (16 carriageway + 3+3 sidewalk) ---
        S2Rect(ctx, "sidewalk", 569, -620, 572, 860, S2YWalk, 1f / 6f);
        S2Rect(ctx, "sidewalk", 588, -620, 591, 860, S2YWalk, 1f / 6f);
        S2Rect(ctx, "asphalt", 572, -620, 588, 860, S2YRoad, 0.125f);
        // markings segmented clear of the junctions (incl. the stage-4
        // base-south connector T-junction at z=-30, built in Base file)
        S2AvenueNS(ctx, 580, -620, -166);
        S2AvenueNS(ctx, 580, -134, -46);
        S2AvenueNS(ctx, 580, -14, 284);
        S2AvenueNS(ctx, 580, 316, 860);
        S2ZebraNS(ctx, 580, -172, 8f); S2ZebraNS(ctx, 580, -128, 8f);
        S2ZebraNS(ctx, 580, -52, 8f); S2ZebraNS(ctx, 580, -8, 8f);
        S2ZebraNS(ctx, 580, 278, 8f); S2ZebraNS(ctx, 580, 322, 8f);
        for (float z = -580; z <= 840; z += 80f)
        {
            if (Mathf.Abs(z + 150) < 30 || Mathf.Abs(z - 300) < 30 || Mathf.Abs(z + 30) < 30) continue;
            bool west = ((int)((z + 580) / 80) % 2) == 0;
            S2Lamp(ctx, west ? 567.5f : 592.5f, z, west ? 1f : -1f, 0f, 8f);
        }

        // --- approach road z=-150: ring avenue -> terminal forecourt ---
        S2Rect(ctx, "sidewalk", 455, -161, 947, -158, S2YWalk, 1f / 6f);
        S2Rect(ctx, "sidewalk", 455, -142, 947, -139, S2YWalk, 1f / 6f);
        S2Rect(ctx, "asphalt", 455, -158, 947, -142, S2YRoad, 0.125f);
        S2AvenueEW(ctx, 594, 928, -150);
        S2ZebraEW(ctx, 602, -150, 8f);
        S2ZebraEW(ctx, 918, -150, 8f);
        for (float x = 630; x <= 910; x += 70f)
        {
            bool south = ((int)((x - 630) / 70) % 2) == 0;
            S2Lamp(ctx, x, south ? -162.5f : -137.5f, 0f, south ? 1f : -1f, 8f);
        }

        // --- city-base avenue z=300, x460 -> base west gate x700 ---
        // (road only; the gate itself is builder B's)
        S2Rect(ctx, "sidewalk", 455, 289, 700, 292, S2YWalk, 1f / 6f);
        S2Rect(ctx, "sidewalk", 455, 308, 700, 311, S2YWalk, 1f / 6f);
        S2Rect(ctx, "asphalt", 455, 292, 700, 308, S2YRoad, 0.125f);
        S2AvenueEW(ctx, 460, 566, 300);
        S2AvenueEW(ctx, 594, 686, 300);
        S2ZebraEW(ctx, 602, 300, 8f);
        S2LineZ(ctx, "paintWhite", 692, 300, 308, 0.45f); // stop line at the gate
        for (float x = 500; x <= 680; x += 60f)
        {
            if (Mathf.Abs(x - 580) < 25) continue;
            bool south = ((int)((x - 500) / 60) % 2) == 0;
            S2Lamp(ctx, x, south ? 287.5f : 312.5f, 0f, south ? 1f : -1f, 8f);
        }

        // --- coastal road z=-650 w14 + ring connector + beach + sea ---
        S2Rect(ctx, "asphalt", 572, -657, 588, -612, S2YRoad, 0.125f);   // ring south connector
        S2Rect(ctx, "sidewalk", -460, -643, 1980, -640, S2YWalk, 1f / 6f);
        S2Rect(ctx, "asphalt", -460, -657, 1980, -643, S2YRoad, 0.125f);
        S2Rect(ctx, "concrete", -460, -660, 1980, -657, S2YWalk, 0.08f); // south shoulder
        S2LineX(ctx, "paintWhite", -460, 1980, -644.2f, 0.15f);
        S2LineX(ctx, "paintWhite", -460, 1980, -655.8f, 0.15f);
        S2DashX(ctx, "paintYellow", -455, 564, -650, 0.15f, 4f, 4f);
        S2DashX(ctx, "paintYellow", 596, 1975, -650, 0.15f, 4f, 4f);
        S2Guardrail(ctx, -460, 1980, -661.5f);
        for (float x = -400; x <= 1940; x += 120f)
        {
            if (Mathf.Abs(x - 580) < 40) continue;
            S2Lamp(ctx, x, -638.5f, 0f, -1f, 7f);
        }
        S2Rect(ctx, "sand", -460, -700, 1980, -665, S2YSand, 0.06f);
        // sand slope down to the waterline, then the sea (no collider)
        ctx.B("sand").Quad(new Vector3(-460, S2YSand, -700), new Vector3(1980, S2YSand, -700),
                           new Vector3(1980, -0.75f, -735), new Vector3(-460, -0.75f, -735),
                           new Vector2(0, 0), new Vector2(146f, 0), new Vector2(146f, 2f), new Vector2(0, 2f));
        S2Rect(ctx, "sea", -700, -1600, 2200, -700, -0.75f, 0.008f);
        for (int i = 0; i < 8; i++) // beach umbrellas + towels
        {
            float ux = -300 + i * 300f, uz = -682f;
            ctx.Cylinder("s2_umbrella_pole", "prop", new Vector3(ux, 1.45f, uz), 0.05f, 2.9f, "pole", 6);
            ctx.Cylinder("s2_umbrella_top", "prop", new Vector3(ux, 2.95f, uz), 1.7f, 0.55f,
                         i % 2 == 0 ? "yellow" : "white", 8, collider: false, rTop: 0.18f);
            ctx.AddOverhead("s2_umbrella_top", new Vector3(ux, 2.95f, uz), new Vector3(3.4f, 0.55f, 3.4f));
            S2Rect(ctx, i % 2 == 0 ? "paintWhite" : "paintYellow",
                   ux + 2.2f, uz - 0.9f, ux + 4.0f, uz + 0.9f, 0.004f, 1f);
        }

        // ================= airport chunk =================
        ctx.chunk = "airport";
        S2Rect(ctx, "grass", 700, -600, 1780, -80, S2YGrass, 0.08f);
        // mowing stripes on the clear south infield
        for (float x = 710; x < 1770; x += 108f)
            S2Rect(ctx, "grassBase", x, -596, x + 54, -536, 0.0024f, 0.08f);
        for (float x = 1340; x < 1770; x += 108f) // north-east field
            S2Rect(ctx, "grassBase", x, -140, x + 54, -86, 0.0024f, 0.08f);

        // --- runway 09/27, parallel taxiway, connectors, apron ---
        S2RunwayEW(ctx, 1240, -500, 980, 45, "num09", "num27",
                   new[] { 800f, 1240f, 1680f });
        // blast pads with yellow chevrons beyond both thresholds
        foreach (float bx in new[] { 720f, 1730f })
        {
            S2Rect(ctx, "concreteDark", bx, -522.5f, bx + 30, -477.5f, 0.0028f, 0.04f);
            for (int i = 0; i < 4; i++)
                ctx.B("paintYellow").FlatQuad01(bx + 15, -514 + i * 9.5f, 16f, 2.2f, S2YPaint, 35f);
        }
        S2TaxiEW(ctx, 750, 1730, -430, 23, S2YTaxi);                    // parallel taxiway
        foreach (float cx in new[] { 800f, 1240f, 1680f })              // runway connectors
            S2TaxiNS(ctx, cx, -500, -430, 23, S2YTaxi2);
        foreach (float cx in new[] { 1000f, 1200f, 1400f })             // apron connectors
            S2TaxiNS(ctx, cx, -430, -360, 23, S2YTaxi2);
        S2TaxiNS(ctx, 1700, -430, -300, 23, S2YTaxi2);                  // east link taxiway
        S2Rect(ctx, "apronMat", 850, -400, 1500, -215, S2YApron, 0.04f); // apron
        for (float x = 900; x < 1500; x += 50f)                         // slab joints
            S2LineZ(ctx, "concreteDark", x, -400, -215, 0.15f, S2YJoint);
        for (float z = -350; z < -215; z += 50f)
            S2LineX(ctx, "concreteDark", 850, 1500, z, 0.15f, S2YJoint);
        // east taxiway: apron -> east gate (continues in eaststrip)
        S2TaxiEW(ctx, 1500, 1780, -300, 46, S2YTaxi);
        S2LineX(ctx, "taxiYellow", 870, 1500, -300, 0.3f);              // apron taxi lane
        S2LineX(ctx, "taxiYellow", 870, 1500, -322, 0.2f);
        S2LineX(ctx, "taxiYellow", 870, 1500, -278, 0.2f);
        // aircraft stands: lead-in line, stop bar, stand box
        for (float sx = 950; sx <= 1450; sx += 100f)
        {
            S2LineZ(ctx, "taxiYellow", sx, -365, -300, 0.3f);
            S2LineX(ctx, "taxiYellow", sx - 3, sx + 3, -365, 0.45f);
            S2LineZ(ctx, "paintWhite", sx - 22, -392, -332, 0.2f);
            S2LineZ(ctx, "paintWhite", sx + 22, -392, -332, 0.2f);
            S2LineX(ctx, "paintWhite", sx - 22, sx + 22, -392, 0.2f);
            S2LineX(ctx, "paintWhite", sx - 22, sx + 22, -332, 0.2f);
        }
        S2LineX(ctx, "paintWhite", 860, 1490, -242, 0.2f);              // equipment road
        S2LineX(ctx, "paintWhite", 860, 1490, -228, 0.2f);
        S2DashX(ctx, "paintWhite", 866, 1486, -235, 0.15f, 4f, 4f);
        // taxiway edge lights, clear of every crossing
        for (float x = 770; x <= 1720; x += 80f)
        {
            bool cross = false;
            foreach (float cx in new[] { 800f, 1000f, 1200f, 1240f, 1400f, 1680f, 1700f })
                if (Mathf.Abs(x - cx) < 16f) cross = true;
            if (cross) continue;
            S2EdgeLight(ctx, x, -443.5f);
            if (x < 1560f || x > 1680f) S2EdgeLight(ctx, x, -416.5f); // clear of hangar pad
        }
        for (float x = 1540; x <= 1760; x += 55f)
        {
            if (Mathf.Abs(x - 1700) < 20f) continue;
            S2EdgeLight(ctx, x, -325.5f);
            S2EdgeLight(ctx, x, -274.5f);
        }
        // PAPI units beside both touchdown zones
        foreach (float px in new[] { 1050f, 1430f })
            for (int i = 0; i < 4; i++)
            {
                ctx.Box("s2_papi", "prop", new Vector3(px + i * 3f, 0.45f, -470),
                        new Vector3(0.8f, 0.9f, 0.6f), "darkMetal", "darkMetal", 0.3f, 0.3f);
                ctx.WallQuad(new Vector3(px + i * 3f, 0.55f, -470.32f), 0.6f, 0.5f, 0f, "lampHead");
            }
        S2Windsock(ctx, 1100, -459);

        // --- terminal (1150,-150) 360x48 h18, glass + sign band south ---
        S2Rect(ctx, "concrete", 947, -196, 1330, -174, 0.0032f, 0.06f); // south forecourt
        S2Rect(ctx, "concrete", 947, -126, 1330, -112, 0.0032f, 0.06f); // north forecourt
        S2Rect(ctx, "asphalt", 940, -212, 1520, -196, S2YRoad, 0.125f); // south service road
        S2DashX(ctx, "paintWhite", 950, 1510, -204, 0.15f, 3f, 3f);
        S2Rect(ctx, "concrete", 850, -215, 1520, -212, 0.0032f, 0.06f); // service road -> apron link
        S2Rect(ctx, "asphalt", 933, -204, 947, -98, S2YRoad, 0.125f);   // west loop road
        S2Rect(ctx, "asphalt", 940, -112, 1640, -98, S2YRoad, 0.125f);  // north drop-off road
        S2Rect(ctx, "sidewalk", 940, -98, 1640, -95, S2YWalk, 1f / 6f);
        S2DashX(ctx, "paintWhite", 960, 1620, -105, 0.15f, 3f, 3f);
        S2Rect(ctx, "asphalt", 1613, -148, 1627, -98, S2YRoad, 0.125f); // tower access
        ctx.Box("s2_terminal", "building", new Vector3(1150, 9, -150), new Vector3(360, 18, 48),
                "terminalWall", "roof", 0.04f, 0.04f);
        ctx.AoAround(1150, -150, 360, 48, 1.6f);
        // glass curtain walls (south faces the apron, north the drop-off)
        ctx.WallQuad(new Vector3(1150, 8, -174.06f), 350, 12, 0f, "terminalGlass");
        ctx.WallQuad(new Vector3(1150, 8, -125.94f), 350, 12, 180f, "terminalGlass");
        ctx.WallQuad(new Vector3(969.94f, 8, -150), 40, 12, 270f, "terminalGlass");
        ctx.WallQuad(new Vector3(1330.06f, 8, -150), 40, 12, 90f, "terminalGlass");
        for (float x = 982; x <= 1318; x += 12f) // curtain mullions, embedded in the wall
        {
            ctx.Box("s2_mullion", "building", new Vector3(x, 8, -174), new Vector3(0.25f, 12, 0.3f),
                    "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
            ctx.Box("s2_mullion", "building", new Vector3(x, 8, -126), new Vector3(0.25f, 12, 0.3f),
                    "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
        }
        // sign band on the south facade
        ctx.Box("s2_sign_back", "building", new Vector3(1150, 15.5f, -174.1f),
                new Vector3(184, 3.9f, 0.25f), "darkMetal", "darkMetal", 0.1f, 0.1f, collider: false);
        ctx.WallQuad(new Vector3(1150, 13.8f, -174.26f), 64, 8f, 0f, "signAirport");
        ctx.AddOverhead("s2_terminal_sign", new Vector3(1150, 15.5f, -174.15f),
                        new Vector3(184, 3.9f, 0.4f));
        // roof slab overhang + rooftop plant
        ctx.Box("s2_terminal_roof", "building", new Vector3(1150, 18.3f, -150),
                new Vector3(366, 0.6f, 54), "roof", "roof", 0.05f, 0.05f, collider: false);
        ctx.AddOverhead("s2_terminal_roof", new Vector3(1150, 18.3f, -150),
                        new Vector3(366, 0.6f, 54));
        for (int i = 0; i < 6; i++)
            ctx.Box("s2_roof_plant", "roofprop", new Vector3(1010 + i * 56f, 19.4f, -150),
                    new Vector3(10, 1.6f, 7), "concreteDark", "concreteDark", 0.15f, 0.15f);
        // colonnade canopies south (apron side) and north (drop-off)
        ctx.Box("s2_canopy_s", "building", new Vector3(1150, 7.2f, -182), new Vector3(340, 0.35f, 16),
                "darkMetal", "roof", 0.05f, 0.05f, collider: false);
        ctx.AddOverhead("s2_canopy_s", new Vector3(1150, 7.2f, -182), new Vector3(340, 0.35f, 16));
        ctx.Box("s2_canopy_n", "building", new Vector3(1150, 7.2f, -122), new Vector3(340, 0.35f, 8),
                "darkMetal", "roof", 0.05f, 0.05f, collider: false);
        ctx.AddOverhead("s2_canopy_n", new Vector3(1150, 7.2f, -122), new Vector3(340, 0.35f, 8));
        for (float x = 990; x <= 1310; x += 20f)
        {
            ctx.Cylinder("s2_column_s", "building", new Vector3(x, 3.5f, -188), 0.32f, 7f, "stone", 8);
            ctx.Cylinder("s2_column_n", "building", new Vector3(x, 3.5f, -120), 0.32f, 7f, "stone", 8);
        }
        foreach (float dx in new[] { 1050f, 1150f, 1250f }) // entrance doors
        {
            ctx.WallQuad(new Vector3(dx, 2.2f, -174.12f), 10, 4.4f, 0f, "glass");
            ctx.WallQuad(new Vector3(dx, 2.2f, -125.88f), 10, 4.4f, 180f, "glass");
        }
        // stage-4 facade layering: stone plinth, floor bands across the
        // glass, end piers, roof skylight strips (all flat decals or
        // overhead-registered, terminal collider unchanged)
        ctx.Box("s4_terminal_plinth", "building", new Vector3(1150, 0.35f, -150),
                new Vector3(361f, 0.7f, 49f), "stone", "stone", 0.08f, 0.08f);
        foreach (float by in new[] { 2.05f, 8.0f, 13.95f })
        {
            ctx.WallQuad(new Vector3(1150, by, -174.14f), 352f, 0.55f, 0f, "stone");
            ctx.WallQuad(new Vector3(1150, by, -125.86f), 352f, 0.55f, 180f, "stone");
        }
        foreach (float px in new[] { 972f, 1328f }) // end piers proud of the glass
        {
            ctx.Box("s4_terminal_pier", "building", new Vector3(px, 9f, -150), new Vector3(3.2f, 18f, 50f),
                    "terminalWall", "roof", 0.06f, 0.06f);
            ctx.WallQuad(new Vector3(px, 8f, -175.06f), 2.2f, 12f, 0f, "terminalGlass");
            ctx.WallQuad(new Vector3(px, 8f, -124.94f), 2.2f, 12f, 180f, "terminalGlass");
        }
        for (int i = 0; i < 5; i++) // skylight strips on the roof slab
        {
            float sx = 1020f + i * 65f;
            ctx.Box("s4_skylight", "roofprop", new Vector3(sx, 18.85f, -150), new Vector3(34f, 0.5f, 9f),
                    "terminalGlass", "terminalGlass", 0.1f, 0.1f, collider: false);
            ctx.AddOverhead("s4_skylight_oh", new Vector3(sx, 18.85f, -150), new Vector3(34f, 0.5f, 9f));
        }
        // boarding piers + jet bridges to both airliners (L1 doors at
        // centre+13.6, aircraft parked z=-248 in the Vehicles file)
        S4JetBridge(ctx, 1033.6f);
        S4JetBridge(ctx, 1343.6f);
        // apron floodlight masts along the apron north edge
        foreach (float mx in new[] { 900f, 1100f, 1300f, 1480f })
        {
            ctx.Cylinder("s2_flood_mast", "lamp", new Vector3(mx, 9, -222), 0.22f, 18f, "pole", 6, rTop: 0.14f);
            ctx.Box("s2_flood_head", "lamp", new Vector3(mx, 18.2f, -222), new Vector3(3.2f, 0.7f, 0.4f),
                    "lampHead", "darkMetal", 0.3f, 0.3f, collider: false);
            ctx.AddOverhead("s2_flood_head", new Vector3(mx, 18.2f, -222), new Vector3(3.2f, 0.7f, 0.4f));
            ctx.AoDisc(mx, -222, 1f);
        }

        // --- stage-4 apron equipment around both airliners (parked
        //     nose-east at z=-248, wingtips z[-265.6,-230.4]; everything
        //     stays north of the apron taxi-lane edge line z=-278) ---
        foreach (float cx in new[] { 1020f, 1330f })
        {
            S4BaggageTrain(ctx, cx - 6f, -258f);            // south side, rear hold
            S4Gpu(ctx, cx + 10f, -241f, cx + 8f, -245.8f);  // north side, nose
            S4PushbackTug(ctx, cx + 23.5f, -248f, cx + 15.5f, -248f);
            S4Cone(ctx, cx, -266.8f); S4Cone(ctx, cx, -229.2f);          // wingtips
            S4Cone(ctx, cx + 8.6f, -253.5f); S4Cone(ctx, cx + 8.6f, -242.5f); // engines
            S4Cone(ctx, cx - 19.9f, -248f);                              // tail
            foreach (float gz in new[] { -245.1f, -250.9f })             // chocks
                ctx.Box("s4_chock", "prop", new Vector3(cx + 1f, 0.15f, gz),
                        new Vector3(0.55f, 0.3f, 0.32f), "yellow", "yellow", 0.3f, 0.3f);
            ctx.Cylinder("s4_extinguisher", "prop", new Vector3(cx + 12.2f, 0.55f, -240.2f),
                         0.22f, 1.1f, "tlRed", 8);
            // equipment staging box north of the stand
            S2LineX(ctx, "paintWhite", cx - 18, cx + 18, -226, 0.2f);
            S2LineX(ctx, "paintWhite", cx - 18, cx + 18, -218, 0.2f);
            S2LineZ(ctx, "paintWhite", cx - 18, -226, -218, 0.2f);
            S2LineZ(ctx, "paintWhite", cx + 18, -226, -218, 0.2f);
        }
        // stage-4 fix: moved 1.8m south so the raised body clears the
        // fuselage silhouette with a visible gap (frame review: grey
        // box read as piercing/merged with the rear fuselage)
        S4CateringTruck(ctx, 1006.4f, -254.2f);   // plane A rear door, south
        S4BeltLoader(ctx, 1319f, -253.5f);        // plane B rear hold, south
        S4BaggageTrain(ctx, 1326f, -222f);        // plane B staging row, north
        // east apron staging: ULD containers + parked air-stairs truck
        foreach (var (ux, uy, um) in new[] { (1455f, 1.05f, "stone"), (1462.5f, 1.05f, "pavilionRoof"),
                                              (1458.7f, 3.15f, "white") })
            ctx.Box("s4_uld", "prop", new Vector3(ux, uy, -256f), new Vector3(3.2f, 2.1f, 2.4f),
                    um, um, 0.15f, 0.15f);
        ctx.AoDisc(1458.7f, -256f, 4.6f);
        ctx.AddBoxCollider("s4_stairs_chassis", "prop", new Vector3(1420f, 0.7f, -222f),
                           new Vector3(7.2f, 1.4f, 2.4f));
        ctx.Box("s4_stairs_cab", "prop", new Vector3(1423.2f, 1.1f, -222f), new Vector3(1.6f, 1.8f, 2.2f),
                "white", "white", 0.2f, 0.2f, collider: false);
        S4Wheels(ctx, 1420f, -222f, 2.5f, 1.05f, 0.44f);
        for (int i = 0; i < 7; i++) // stair flight up to the platform
            ctx.Box("s4_stair_step", "prop", new Vector3(1417.4f + i * 0.62f, 0.55f + i * 0.42f, -222f),
                    new Vector3(0.66f, 0.14f, 1.5f), "pole", "darkMetal", 0.2f, 0.2f, collider: false);
        ctx.Box("s4_stairs_platform", "prop", new Vector3(1422.2f, 3.55f, -222f),
                new Vector3(2.2f, 0.16f, 1.9f), "pole", "darkMetal", 0.2f, 0.2f, collider: false);
        ctx.AddOverhead("s4_stairs_oh", new Vector3(1420.5f, 3.1f, -222f), new Vector3(6.4f, 1.1f, 1.9f));
        ctx.AddBoxCollider("s4_stairs_low", "prop", new Vector3(1417.9f, 0.75f, -222f), new Vector3(1.9f, 1.5f, 1.6f));
        ctx.AddBoxCollider("s4_stairs_mid", "prop", new Vector3(1419.4f, 1.2f, -222f), new Vector3(1.6f, 2.4f, 1.6f));
        ctx.AddBoxCollider("s4_stairs_high", "prop", new Vector3(1420.9f, 1.65f, -222f), new Vector3(1.6f, 3.3f, 1.6f));
        ctx.AoDisc(1420f, -222f, 4.4f);
        // fuel tanker staged on the west apron
        ctx.AddBoxCollider("s4_tanker_chassis", "prop", new Vector3(895f, 1.5f, -262f),
                           new Vector3(9.6f, 3.0f, 2.6f));
        ctx.Box("s4_tanker_cab", "prop", new Vector3(899.2f, 1.25f, -262f), new Vector3(1.8f, 2.1f, 2.4f),
                "white", "white", 0.2f, 0.2f, collider: false);
        ctx.Tube(new Vector3(891f, 1.85f, -262f), new Vector3(897.6f, 1.85f, -262f),
                 1.12f, 1.12f, "white", 12);
        ctx.Box("s4_tanker_stripe", "prop", new Vector3(894.3f, 1.85f, -262f), new Vector3(6.6f, 0.5f, 2.3f),
                "yellow", "yellow", 0.2f, 0.2f, collider: false);
        S4Wheels(ctx, 895f, -262f, 3.4f, 1.12f, 0.5f);
        ctx.AoDisc(895f, -262f, 5.2f);
        // glide-slope mast between runway and parallel taxiway
        ctx.Cylinder("s4_glideslope_mast", "prop", new Vector3(900f, 6f, -460f), 0.16f, 12f, "pole", 6);
        foreach (float ay in new[] { 4.5f, 8.5f, 11.5f })
            ctx.Box("s4_glideslope_ant", "prop", new Vector3(900f, ay, -460f), new Vector3(1.6f, 0.5f, 0.25f),
                    "white", "white", 0.3f, 0.3f, collider: false);
        ctx.AddOverhead("s4_glideslope_oh", new Vector3(900f, 8f, -460f), new Vector3(1.6f, 7.5f, 0.4f));
        ctx.AoDisc(900f, -460f, 1.2f);
        // radar tower on the north-east field
        ctx.Cylinder("s4_radar_shaft", "building", new Vector3(1700f, 8f, -150f), 1.5f, 16f,
                     "stone", 10, rTop: 1.1f);
        ctx.Cylinder("s4_radar_deck", "building", new Vector3(1700f, 16.2f, -150f), 2.6f, 0.5f,
                     "darkMetal", 12, collider: false);
        ctx.Blob(new Vector3(1700f, 18.6f, -150f), 3.1f, "white", 99, 9, 3, 0.85f);
        ctx.AddOverhead("s4_radar_dome_oh", new Vector3(1700f, 18.2f, -150f), new Vector3(6.4f, 5.4f, 6.4f));
        ctx.AoDisc(1700f, -150f, 3.4f);
        // landside trees, flag poles and a bus shelter (north drop-off)
        int treeSeed = 1;
        for (float x = 640f; x <= 920f; x += 56f)
            S4Tree(ctx, x, -136.5f, 1.05f, treeSeed++);
        S4Tree(ctx, 620f, -163.5f, 1.1f, treeSeed++); S4Tree(ctx, 680f, -163.5f, 1f, treeSeed++);
        foreach (var (tx, tz) in new[] { (728f, -114f), (912f, -114f), (728f, -186f), (912f, -186f),
                                         (960f, -92f), (1400f, -92f), (1550f, -92f) })
            S4Tree(ctx, tx, tz, 1.1f, treeSeed++);
        foreach (float fx in new[] { 1050f, 1150f, 1250f })
        {
            ctx.Cylinder("s4_flagpole", "prop", new Vector3(fx, 5.5f, -92f), 0.10f, 11f, "pole", 6, rTop: 0.06f);
            // stage-4 fix: solid red box read as a floating red dot on
            // the terminal facade at distance; white hoist band + gold
            // stripe make it read as a flag on its pole
            ctx.Box("s4_flag", "sign", new Vector3(fx + 1.35f, 10.1f, -92f), new Vector3(2.6f, 1.6f, 0.07f),
                    "tlRed", "tlRed", 0.3f, 0.3f, collider: false);
            ctx.Box("s4_flag_band", "sign", new Vector3(fx + 0.28f, 10.1f, -92f), new Vector3(0.45f, 1.62f, 0.09f),
                    "white", "white", 0.3f, 0.3f, collider: false);
            ctx.Box("s4_flag_stripe", "sign", new Vector3(fx + 1.55f, 9.75f, -92f), new Vector3(2.2f, 0.28f, 0.09f),
                    "yellow", "yellow", 0.3f, 0.3f, collider: false);
            ctx.AddOverhead("s4_flag_oh", new Vector3(fx + 1.35f, 10.1f, -92f), new Vector3(2.6f, 1.6f, 0.07f));
            ctx.Cylinder("s4_flag_base", "prop", new Vector3(fx, 0.3f, -92f), 0.55f, 0.6f, "stone", 8);
        }
        ctx.AddBoxCollider("s4_shelter_back", "prop", new Vector3(1080f, 1.25f, -95.6f),
                           new Vector3(7f, 2.5f, 0.25f));
        ctx.Box("s4_shelter_glass", "prop", new Vector3(1080f, 1.35f, -95.6f), new Vector3(7f, 2.3f, 0.08f),
                "glass", "glass", 0.3f, 0.3f, collider: false);
        ctx.Box("s4_shelter_roof", "prop", new Vector3(1080f, 2.65f, -96.6f), new Vector3(7.6f, 0.16f, 2.4f),
                "darkMetal", "roof", 0.15f, 0.15f, collider: false);
        ctx.AddOverhead("s4_shelter_roof_oh", new Vector3(1080f, 2.65f, -96.6f), new Vector3(7.6f, 0.16f, 2.4f));
        foreach (float px in new[] { 1076.8f, 1083.2f })
            ctx.Cylinder("s4_shelter_post", "prop", new Vector3(px, 1.3f, -97.6f), 0.06f, 2.6f, "pole", 5);
        ctx.Box("s4_shelter_bench", "prop", new Vector3(1080f, 0.55f, -96.1f), new Vector3(5.6f, 0.14f, 0.55f),
                "olive", "olive", 0.2f, 0.2f);
        ctx.AoDisc(1080f, -96.4f, 3.6f);

        // --- parking precinct NW of the terminal, split by the approach ---
        S2ParkingLot(ctx, 735, 905, -136, -92);
        S2ParkingLot(ctx, 735, 905, -208, -164);
        foreach (float gx in new[] { 795f, 865f }) // driveway throats to the approach road
        {
            S2Rect(ctx, "asphalt", gx, -164, gx + 30, -158, S2YRoad, 0.125f);
            S2Rect(ctx, "asphalt", gx, -142, gx + 30, -136, S2YRoad, 0.125f);
        }
        S2Lamp(ctx, 780, -114, 0f, 1f, 7f); S2Lamp(ctx, 860, -114, 0f, -1f, 7f);
        S2Lamp(ctx, 780, -186, 0f, -1f, 7f); S2Lamp(ctx, 860, -186, 0f, 1f, 7f);

        // --- control tower (1620,-160), 45m to the antenna tip ---
        ctx.Box("s2_tower_base", "building", new Vector3(1620, 3, -160), new Vector3(36, 6, 24),
                "terminalWall", "roof", 0.05f, 0.05f);
        ctx.AoAround(1620, -160, 36, 24, 1.4f);
        ctx.WallQuad(new Vector3(1620, 3.2f, -172.06f), 30, 3.6f, 0f, "terminalGlass");
        ctx.WallQuad(new Vector3(1620, 3.2f, -147.94f), 30, 3.6f, 180f, "terminalGlass");
        ctx.Cylinder("s2_tower_shaft", "building", new Vector3(1620, 20, -160), 4.2f, 28f,
                     "stone", 12, rTop: 3.2f);
        ctx.Cylinder("s2_tower_balcony", "building", new Vector3(1620, 34, -160), 7.6f, 0.4f,
                     "darkMetal", 14, collider: false);
        ctx.AddOverhead("s2_tower_balcony", new Vector3(1620, 34, -160), new Vector3(15.2f, 0.4f, 15.2f));
        ctx.Cylinder("s2_tower_cab", "building", new Vector3(1620, 36.75f, -160), 6.5f, 5.5f,
                     "terminalGlass", 14);
        for (int i = 0; i < 8; i++) // cab mullions inside the cab collider
        {
            float ang = i * 45f, rad = ang * Mathf.Deg2Rad;
            ctx.RotBox("s2_cab_mullion", "building",
                       new Vector3(1620 + Mathf.Sin(rad) * 6.45f, 36.75f, -160 - Mathf.Cos(rad) * 6.45f),
                       new Vector3(0.28f, 5.5f, 0.28f), ang, "darkMetal", "darkMetal",
                       0.2f, 0.2f, collider: false);
        }
        ctx.Cylinder("s2_tower_roof", "building", new Vector3(1620, 39.9f, -160), 7.8f, 0.8f,
                     "darkMetal", 14, collider: false);
        ctx.AddOverhead("s2_tower_roof", new Vector3(1620, 39.9f, -160), new Vector3(15.6f, 0.8f, 15.6f));
        ctx.Cylinder("s2_tower_antenna", "prop", new Vector3(1620, 42.65f, -160), 0.08f, 4.7f,
                     "pole", 5, collider: false);
        ctx.Box("s2_tower_beacon", "prop", new Vector3(1620, 44.6f, -160), new Vector3(0.35f, 0.35f, 0.35f),
                "lampHead", "lampHead", 0.5f, 0.5f, collider: false);
        ctx.AddOverhead("s2_tower_antenna", new Vector3(1620, 42.65f, -160), new Vector3(0.4f, 4.7f, 0.4f));
        S2Rect(ctx, "concrete", 1596, -184, 1644, -174, 0.0032f, 0.06f); // tower apron

        // --- hangar (1620,-370): clear of the parallel taxiway (z=-430)
        //     and the east taxiway (z[-323,-277]); 14m door faces south ---
        S2Rect(ctx, "concrete", 1570, -419, 1670, -400, S2YTaxi, 0.04f); // hangar pad
        S2LineZ(ctx, "taxiYellow", 1620, -430, -402, 0.3f);
        ctx.Box("s2_hangar", "building", new Vector3(1620, 7, -370), new Vector3(90, 14, 60),
                "hangarWall", "hangarRoof", 0.04f, 0.04f);
        ctx.AoAround(1620, -370, 90, 60, 1.6f);
        // two-slope roof: ridge y19 along x, eaves y14.2 (custom quads,
        // RotBox only yaws) + gable triangles + envelope collider
        var roofMb = ctx.B("hangarRoof");
        roofMb.Quad(new Vector3(1574.5f, 14.2f, -400.5f), new Vector3(1574.5f, 19f, -370),
                    new Vector3(1665.5f, 19f, -370), new Vector3(1665.5f, 14.2f, -400.5f),
                    new Vector2(0, 0), new Vector2(0, 1.6f), new Vector2(4.6f, 1.6f), new Vector2(4.6f, 0));
        roofMb.Quad(new Vector3(1574.5f, 14.2f, -339.5f), new Vector3(1665.5f, 14.2f, -339.5f),
                    new Vector3(1665.5f, 19f, -370), new Vector3(1574.5f, 19f, -370),
                    new Vector2(0, 0), new Vector2(4.6f, 0), new Vector2(4.6f, 1.6f), new Vector2(0, 1.6f));
        var gableMb = ctx.B("hangarWall");
        gableMb.Tri(new Vector3(1575, 14, -400), new Vector3(1575, 14, -340), new Vector3(1575, 19, -370),
                    new Vector2(0, 0), new Vector2(3f, 0), new Vector2(1.5f, 0.25f));
        gableMb.Tri(new Vector3(1665, 14, -340), new Vector3(1665, 14, -400), new Vector3(1665, 19, -370),
                    new Vector2(0, 0), new Vector2(3f, 0), new Vector2(1.5f, 0.25f));
        ctx.AddBoxCollider("s2_hangar_roof", "building", new Vector3(1620, 16.5f, -370),
                           new Vector3(91, 5, 61));
        ctx.Box("s2_hangar_ridge", "building", new Vector3(1620, 19.1f, -370),
                new Vector3(91, 0.35f, 0.6f), "darkMetal", "darkMetal", 0.1f, 0.1f, collider: false);
        // 64x14 door on the south face: four shutter panels + seams.
        // Stage-4: horizontal shutter ribs, top track with hangers,
        // side guide rails, hazard band and a personnel door so the
        // door no longer reads as a flat black slab.
        for (int i = 0; i < 4; i++)
            ctx.WallQuad(new Vector3(1596 + i * 16f, 7, -400.07f), 15.8f, 13.8f, 0f,
                         i % 2 == 0 ? "concreteDark" : "pole");
        for (int i = 0; i <= 4; i++)
            ctx.Box("s2_hangar_door_seam", "building", new Vector3(1588 + i * 16f, 7, -400.12f),
                    new Vector3(0.34f, 14, 0.24f), "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
        for (float ry = 1.55f; ry < 13.6f; ry += 1.55f) // shutter ribs
            ctx.Box("s4_hangar_rib", "building", new Vector3(1620, ry, -400.1f),
                    new Vector3(63.6f, 0.17f, 0.14f), "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
        ctx.Box("s4_hangar_track", "building", new Vector3(1620, 14.05f, -400.35f),
                new Vector3(66f, 0.55f, 0.7f), "darkMetal", "darkMetal", 0.15f, 0.15f, collider: false);
        ctx.AddOverhead("s4_hangar_track_oh", new Vector3(1620, 13.7f, -400.35f),
                        new Vector3(66f, 1.3f, 0.7f));
        for (float hx = 1592f; hx <= 1648f; hx += 8f) // track hangers
            ctx.Box("s4_hangar_hanger", "building", new Vector3(hx, 13.55f, -400.3f),
                    new Vector3(0.28f, 0.7f, 0.4f), "pole", "pole", 0.2f, 0.2f, collider: false);
        foreach (float gx in new[] { 1587.6f, 1652.4f }) // guide rails + hazard posts
        {
            ctx.Box("s4_hangar_guide", "building", new Vector3(gx, 7, -400.3f),
                    new Vector3(0.5f, 14, 0.6f), "darkMetal", "darkMetal", 0.2f, 0.2f);
            ctx.Cylinder("s4_hangar_bollard", "prop", new Vector3(gx, 0.55f, -401.6f), 0.16f, 1.1f, "yellow", 8);
            ctx.Cylinder("s4_hangar_bollard_band", "prop", new Vector3(gx, 0.85f, -401.6f), 0.165f, 0.22f,
                         "darkMetal", 8, collider: false);
        }
        for (int i = 0; i < 32; i++) // hazard band along the door foot
            ctx.Box("s4_hangar_hazard", "building", new Vector3(1589f + i * 2f, 0.42f, -400.16f),
                    new Vector3(1.95f, 0.84f, 0.1f), i % 2 == 0 ? "yellow" : "darkMetal",
                    i % 2 == 0 ? "yellow" : "darkMetal", 0.3f, 0.3f, collider: false);
        ctx.WallQuad(new Vector3(1581f, 1.5f, -400.07f), 1.6f, 3f, 0f, "darkMetal"); // personnel door
        ctx.WallQuad(new Vector3(1581f, 3.6f, -400.07f), 2.4f, 0.8f, 0f, "glass");
        ctx.Box("s4_hangar_lamp", "building", new Vector3(1581f, 4.35f, -400.3f),
                new Vector3(1.1f, 0.2f, 0.45f), "lampHead", "darkMetal", 0.4f, 0.4f, collider: false);
        ctx.AddOverhead("s4_hangar_lamp_oh", new Vector3(1581f, 4.35f, -400.3f), new Vector3(1.1f, 0.2f, 0.45f));
        S2LineX(ctx, "paintYellow", 1586, 1654, -402.5f, 0.5f); // door threshold stripe
        for (float hx = 1590f; hx <= 1650f; hx += 6f) // threshold hatch ticks
            ctx.B("paintYellow").FlatQuad01(hx, -404.2f, 3.4f, 0.45f, S2YPaint, 35f);
        ctx.WallQuad(new Vector3(1620, 10.5f, -339.94f), 76, 3.4f, 180f, "terminalGlass");
        ctx.WallQuad(new Vector3(1574.94f, 10.5f, -370), 48, 3.4f, 270f, "terminalGlass");
        ctx.WallQuad(new Vector3(1665.06f, 10.5f, -370), 48, 3.4f, 90f, "terminalGlass");

        // --- fire station west of the apron, doors facing east ---
        ctx.Box("s2_fire_station", "building", new Vector3(775, 4.5f, -300), new Vector3(50, 9, 30),
                "white", "roof", 0.05f, 0.05f);
        ctx.AoAround(775, -300, 50, 30, 1.3f);
        ctx.Box("s2_fire_band", "building", new Vector3(775, 7.6f, -300), new Vector3(50.3f, 1.1f, 30.3f),
                "yellow", "yellow", 0.1f, 0.1f, collider: false);
        ctx.AddOverhead("s2_fire_band", new Vector3(775, 7.6f, -300), new Vector3(50.3f, 1.1f, 30.3f));
        foreach (float dz in new[] { -310f, -300f, -290f })
            ctx.WallQuad(new Vector3(800.06f, 2.8f, dz), 7, 5.6f, 90f, "darkMetal");
        ctx.WallQuad(new Vector3(775, 6.2f, -315.06f), 40, 2.2f, 0f, "glass");
        ctx.WallQuad(new Vector3(775, 6.2f, -284.94f), 40, 2.2f, 180f, "glass");
        S2Rect(ctx, "concrete", 800, -332, 850, -268, S2YTaxi, 0.04f); // fire apron to main apron
        ctx.Cylinder("s2_fire_mast", "prop", new Vector3(758, 6, -322), 0.09f, 12f, "pole", 6);
        ctx.AddOverhead("s2_fire_mast_top", new Vector3(758, 11.8f, -322), new Vector3(0.4f, 0.5f, 0.4f));

        // --- airport perimeter fence, true gate openings ---
        // west gate: approach road passes, net opening z[-161,-139]
        S2FenceRun(ctx, "s2_fence_w", 700, -600, 700, -161);
        S2FenceRun(ctx, "s2_fence_w", 700, -139, 700, -80);
        S2GatePillar(ctx, 700, -161.6f);
        S2GatePillar(ctx, 700, -138.4f);
        // east gate: east taxiway passes, net opening z[-335,-265] (70m),
        // pillar inner faces exactly on -335 / -265
        S2FenceRun(ctx, "s2_fence_e", 1780, -600, 1780, -335);
        S2FenceRun(ctx, "s2_fence_e", 1780, -265, 1780, -80);
        S2GatePillar(ctx, 1780, -335.6f);
        S2GatePillar(ctx, 1780, -264.4f);
        // East-gate gantry: tall posts outside clear width + beam/sign
        // overhead at y13 (above airliner tail), nothing in the opening.
        foreach (float gz in new[] { -337f, -263f })
            ctx.Cylinder("s2_eastgate_post", "prop", new Vector3(1780, 6.5f, gz), 0.35f, 13f, "pole", 8);
        ctx.Box("s2_eastgate_beam", "sign", new Vector3(1780, 13.2f, -300f), new Vector3(0.5f, 0.6f, 76f),
                "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
        ctx.AddOverhead("s2_eastgate_beam_oh", new Vector3(1780, 13.2f, -300f), new Vector3(0.5f, 0.6f, 76f));
        ctx.WallQuad(new Vector3(1779.6f, 11.8f, -300f), 24f, 3f, 270f, "signAirport");
        ctx.WallQuad(new Vector3(1780.4f, 11.8f, -300f), 24f, 3f, 90f, "signAirport");
        ctx.AddOverhead("s2_eastgate_sign_oh", new Vector3(1780, 11.8f, -300f), new Vector3(0.8f, 3f, 24f));
        S2FenceRun(ctx, "s2_fence_s", 700, -600, 1780, -600);
        S2FenceRun(ctx, "s2_fence_n", 700, -80, 1780, -80);

        // ================= eaststrip chunk =================
        // East strip + 1400m runway 18/36 + east taxiway continuation.
        ctx.chunk = "eaststrip";
        S2Rect(ctx, "grass", 1780, -600, 1980, 860, S2YGrass, 0.08f);
        for (float z = -590; z < 850; z += 108f) // mowing stripes, clear of the runway
        {
            S2Rect(ctx, "grassBase", 1786, z, 1858, z + 54, 0.0024f, 0.08f);
            S2Rect(ctx, "grassBase", 1942, z, 1974, z + 54, 0.0024f, 0.08f);
        }
        // west edge lights skipped at the airport taxi crossing (z=-300)
        // and at z=300, left clear for builder B's base east taxiway z=660
        S2RunwayNS(ctx, 1900, 100, 1400, 60, "num18", "num36", new[] { -300f, 660f });
        foreach (float bz in new[] { -632f, 800f }) // blast pads + chevrons
        {
            S2Rect(ctx, "concreteDark", 1870, bz, 1930, bz + 32, 0.0028f, 0.04f);
            for (int i = 0; i < 5; i++)
                ctx.B("paintYellow").FlatQuad01(1882 + i * 9f, bz + 16, 2.2f, 16f, S2YPaint, 35f);
        }
        // east taxiway through the gate to the ultra runway centreline
        S2TaxiEW(ctx, 1780, 1900, -300, 46, S2YTaxi);
        for (float x = 1810; x <= 1860; x += 25f)
        {
            S2EdgeLight(ctx, x, -325.5f);
            S2EdgeLight(ctx, x, -274.5f);
        }
        S2Windsock(ctx, 1848, -120);
        // olive windbreak hedge along the strip's east edge
        for (float z = -560; z <= 820; z += 46f)
        {
            if (Mathf.Abs(z + 300) < 40 || Mathf.Abs(z - 660) < 40) continue;
            ctx.Box("s2_windbreak", "prop", new Vector3(1968, 0.9f, z),
                    new Vector3(2.2f, 1.8f, 46f), "olive", "olive", 0.3f, 0.3f);
        }

        ctx.chunk = prevChunk;
    }
}
