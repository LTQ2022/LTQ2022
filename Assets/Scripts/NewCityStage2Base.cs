using System;
using UnityEngine;

// Stage-2 military base (builder B). Base rect x[700,1780] z[20,800],
// +x east, +z north, ground y=0. Gates: west x=700 z=300 clear 16m,
// south z=20 x=1100 clear 16m, east x=1780 z=660 clear 70m (z[625,695],
// fighter taxi-out: pillars only, no lintel/barrier/air wall in the gap).
// Fighter apron x[1380,1740] z[540,780], nose-east slots (1520,610) and
// (1520,710) left empty for models; taxiway z=660 w=46 runs apron ->
// east gate -> x=1870 (runway edge, airport builder owns beyond).
// Ground visuals only, y 0.002..0.0066 graded (physics slab is the
// coordinator's). Layering by material polygonOffset, stage-1 stack:
// grassBase/sidewalk -1 < grass/courtyard/concrete/sand -2 <
// apronMat/concreteDark -3 < asphalt -4 < AO -5 < paint/taxi -7 <
// helipadH -8. Overlapping pairs below respect that order (pads on
// grass/courtyard use apronMat/concreteDark, never concrete-on-grass).
// Visual == collision: every solid box/cylinder carries its collider;
// no-collider items are either flat ground paint or registered via
// AddOverhead with underside > 2.4m (fence strip on the 3m wall, gate
// lintels, lamp heads, hangar gables, canopies, camo nets, cornices).
public partial class NewCityBuilder
{
    static void BuildStage2Base(Ctx ctx)
    {
        ctx.chunk = "base";
        const float YB = 0.002f;    // base grass
        const float YZ = 0.0028f;   // zone ground (grass/courtyard/sand/concrete)
        const float YA = 0.0036f;   // apronMat / concreteDark pads
        const float YR = 0.0042f;   // asphalt roads / taxiway surface
        const float YP = 0.0058f;   // paint lines
        const float YD = 0.0066f;   // decals (helipad H)
        int seq = 0;
        string N(string p) => p + (seq++);

        void Flat(string mat, float cx, float cz, float w, float d, float y, float uv = 0.08f)
            => ctx.B(mat).FlatQuad(cx, cz, w, d, y, uv);
        void LineX(string mat, float x0, float x1, float z, float wid, float y)
            => Flat(mat, (x0 + x1) / 2f, z, Mathf.Abs(x1 - x0), wid, y, 1f);
        void LineZ(string mat, float x, float z0, float z1, float wid, float y)
            => Flat(mat, x, (z0 + z1) / 2f, wid, Mathf.Abs(z1 - z0), y, 1f);
        void RectOutline(string mat, float x0, float z0, float x1, float z1, float wid, float y)
        {
            LineX(mat, x0, x1, z0, wid, y); LineX(mat, x0, x1, z1, wid, y);
            LineZ(mat, x0, z0, z1, wid, y); LineZ(mat, x1, z0, z1, wid, y);
        }
        void DiscEllipse(string mat, float cx, float cz, float rx, float rz, float y, int seg = 36)
        {
            var mb = ctx.B(mat);
            var c = new Vector3(cx, y, cz);
            for (int i = 0; i < seg; i++)
            {
                float a0 = i * Mathf.PI * 2f / seg, a1 = (i + 1) * Mathf.PI * 2f / seg;
                var p0 = new Vector3(cx + Mathf.Cos(a0) * rx, y, cz + Mathf.Sin(a0) * rz);
                var p1 = new Vector3(cx + Mathf.Cos(a1) * rx, y, cz + Mathf.Sin(a1) * rz);
                mb.Tri(c, p1, p0, new Vector2(0.5f, 0.5f),
                       new Vector2(0.5f + Mathf.Cos(a1) * 0.5f, 0.5f + Mathf.Sin(a1) * 0.5f),
                       new Vector2(0.5f + Mathf.Cos(a0) * 0.5f, 0.5f + Mathf.Sin(a0) * 0.5f));
            }
        }
        void RingEllipse(string mat, float cx, float cz, float rx0, float rz0, float rx1, float rz1, float y, int seg = 40)
        {
            var mb = ctx.B(mat);
            for (int i = 0; i < seg; i++)
            {
                float a0 = i * Mathf.PI * 2f / seg, a1 = (i + 1) * Mathf.PI * 2f / seg;
                var o0 = new Vector3(cx + Mathf.Cos(a0) * rx1, y, cz + Mathf.Sin(a0) * rz1);
                var i0 = new Vector3(cx + Mathf.Cos(a0) * rx0, y, cz + Mathf.Sin(a0) * rz0);
                var i1 = new Vector3(cx + Mathf.Cos(a1) * rx0, y, cz + Mathf.Sin(a1) * rz0);
                var o1 = new Vector3(cx + Mathf.Cos(a1) * rx1, y, cz + Mathf.Sin(a1) * rz1);
                mb.Quad(o0, i0, i1, o1, new Vector2(i * 0.25f, 0), new Vector2(i * 0.25f, 1),
                        new Vector2((i + 1) * 0.25f, 1), new Vector2((i + 1) * 0.25f, 0));
            }
        }
        bool NearGap(float v, float[] gaps)
        {
            if (gaps == null) return false;
            foreach (float g in gaps) if (Mathf.Abs(v - g) < 11f) return true;
            return false;
        }
        // Asphalt road along X / Z with edge lines + dashed centre line.
        // gaps = crossing-road centres where dashes are suppressed.
        void RoadX(float cz, float x0, float x1, float w, float[] gaps = null)
        {
            Flat("asphalt", (x0 + x1) / 2f, cz, x1 - x0, w, YR, 0.125f);
            LineX("paintWhite", x0, x1, cz - w / 2f + 0.35f, 0.18f, YP);
            LineX("paintWhite", x0, x1, cz + w / 2f - 0.35f, 0.18f, YP);
            for (float x = x0 + 7f; x < x1 - 4f; x += 12f)
                if (!NearGap(x, gaps)) Flat("paintWhite", x, cz, 4f, 0.18f, YP, 1f);
        }
        void RoadZ(float cx, float z0, float z1, float w, float[] gaps = null)
        {
            Flat("asphalt", cx, (z0 + z1) / 2f, w, z1 - z0, YR, 0.125f);
            LineZ("paintWhite", cx - w / 2f + 0.35f, z0, z1, 0.18f, YP);
            LineZ("paintWhite", cx + w / 2f - 0.35f, z0, z1, 0.18f, YP);
            for (float z = z0 + 7f; z < z1 - 4f; z += 12f)
                if (!NearGap(z, gaps)) Flat("paintWhite", cx, z, 0.18f, 4f, YP, 1f);
        }
        // Speed-bump MARKINGS (flat paint only, no physical bump).
        void BumpX(float x, float z0, float z1) // across a lane running along X
        {
            int i = 0;
            for (float z = z0; z < z1 - 0.1f; z += 1.6f, i++)
                Flat(i % 2 == 0 ? "paintYellow" : "paintWhite", x, z + 0.8f, 0.9f, 1.6f, YP, 1f);
        }
        void BumpZ(float z, float x0, float x1) // across a lane running along Z
        {
            int i = 0;
            for (float x = x0; x < x1 - 0.1f; x += 1.6f, i++)
                Flat(i % 2 == 0 ? "paintYellow" : "paintWhite", x + 0.8f, z, 1.6f, 0.9f, YP, 1f);
        }
        void Lamp(float x, float z, float dx, float dz, float h = 7f)
        {
            ctx.Cylinder(N("base_lamp_pole"), "lamp", new Vector3(x, h / 2f, z), 0.14f, h, "pole", 6, rTop: 0.09f);
            ctx.Cylinder(N("base_lamp_base"), "lamp", new Vector3(x, 0.3f, z), 0.28f, 0.6f, "darkMetal", 6);
            var top = new Vector3(x, h - 0.15f, z);
            var head = new Vector3(x + dx * 2.2f, h - 0.05f, z + dz * 2.2f);
            ctx.Tube(top, head, 0.06f, 0.05f, "pole", 5);
            var hs = dx != 0f ? new Vector3(1.3f, 0.16f, 0.45f) : new Vector3(0.45f, 0.16f, 1.3f);
            ctx.Box(N("base_lamp_head"), "sign", head, hs, "lampHead", "darkMetal", 0.5f, 0.5f, collider: false);
            ctx.AddOverhead(N("base_lamp_head_oh"), head, hs);
            ctx.AoDisc(x, z, 0.9f);
        }
        void Crate(float x, float z, float yaw, string mat)
        {
            ctx.RotBox(N("base_crate"), "prop", new Vector3(x, 0.55f, z), new Vector3(2.2f, 1.1f, 1.4f), yaw, mat, mat, 0.25f, 0.25f);
            ctx.RotBox(N("base_crate_top"), "prop", new Vector3(x, 1.55f, z), new Vector3(1.6f, 0.9f, 1.1f), yaw, mat, mat, 0.25f, 0.25f);
            ctx.AoDisc(x, z, 1.7f);
        }
        void Barrels(float x, float z)
        {
            ctx.Cylinder(N("base_barrel"), "prop", new Vector3(x, 0.45f, z), 0.32f, 0.9f, "olive", 8);
            ctx.Cylinder(N("base_barrel"), "prop", new Vector3(x + 0.75f, 0.45f, z + 0.2f), 0.32f, 0.9f, "darkMetal", 8);
            ctx.Cylinder(N("base_barrel"), "prop", new Vector3(x + 0.35f, 0.45f, z + 0.7f), 0.32f, 0.9f, "yellow", 8);
            ctx.AoDisc(x + 0.35f, z + 0.3f, 1.1f);
        }
        void Sandbags(float x, float z, float yaw)
        {
            ctx.RotBox(N("base_sandbags"), "prop", new Vector3(x, 0.28f, z), new Vector3(3.6f, 0.55f, 0.7f), yaw, "sand", "sand", 0.3f, 0.3f);
            ctx.RotBox(N("base_sandbags_top"), "prop", new Vector3(x, 0.8f, z), new Vector3(3.0f, 0.5f, 0.6f), yaw, "sand", "sand", 0.3f, 0.3f);
            ctx.AoDisc(x, z, 2.1f);
        }
        void Hedge(float x, float z, float len, bool alongX)
        {
            var s = alongX ? new Vector3(len, 0.75f, 0.8f) : new Vector3(0.8f, 0.75f, len);
            ctx.Box(N("base_hedge"), "prop", new Vector3(x, 0.38f, z), s, "olive", "olive", 0.3f, 0.3f);
        }
        void SignBoard(float x, float z, float yaw)
        {
            ctx.Cylinder(N("base_sign_pole"), "prop", new Vector3(x, 1.3f, z), 0.07f, 2.6f, "pole", 5);
            ctx.RotBox(N("base_sign_back"), "sign", new Vector3(x, 2.15f, z), new Vector3(2.6f, 1.4f, 0.12f), yaw, "darkMetal", "darkMetal", 0.3f, 0.3f);
            float rad = yaw * Mathf.Deg2Rad;
            var nrm = new Vector3(Mathf.Sin(rad), 0f, -Mathf.Cos(rad));
            ctx.WallQuad(new Vector3(x, 2.15f, z) + nrm * 0.08f, 2.5f, 1.3f, yaw, "signBase");
            ctx.WallQuad(new Vector3(x, 2.15f, z) - nrm * 0.08f, 2.5f, 1.3f, yaw + 180f, "signBase");
        }
        void Bollard(float x, float z)
        {
            ctx.Cylinder(N("base_bollard"), "prop", new Vector3(x, 0.4f, z), 0.12f, 0.8f, "yellow", 7);
            ctx.Cylinder(N("base_bollard_band"), "prop", new Vector3(x, 0.62f, z), 0.125f, 0.14f, "darkMetal", 7, collider: false);
        }

        // ================= ground partition (no bare base) =================
        Flat("grassBase", 1240f, 410f, 1080f, 780f, YB, 0.05f);                 // whole base
        Flat("grass", 1135f, 637f, 470f, 235f, YZ, 0.08f);                        // north-central field x[900,1370] z[520,755]
        Flat("grass", 1302f, 400f, 375f, 160f, YZ, 0.08f);                        // central-east field x[1115,1490] z[320,480]
        Flat("courtyard", 922f, 402f, 325f, 145f, YZ, 1f / 6f);                   // parade ground x[760,1085] z[330,475]
        Flat("courtyard", 1585f, 250f, 270f, 340f, YZ, 1f / 6f);                  // barracks zone x[1450,1720] z[80,420]
        Flat("sand", 855f, 722f, 210f, 64f, YZ, 0.08f);                           // oil depot x[750,960] z[690,754]
        Flat("grassBase", 1825f, 612f, 90f, 26f, YB, 0.05f);                      // east-gate shoulders outside wall
        Flat("grassBase", 1825f, 708f, 90f, 26f, YB, 0.05f);
        // parade-ground drill markings
        RectOutline("paintWhite", 790f, 350f, 1055f, 455f, 0.25f, YP);
        for (float x = 830f; x <= 1020f; x += 38f) LineZ("paintWhite", x, 350f, 455f, 0.15f, YP);
        LineX("paintYellow", 790f, 1055f, 402f, 0.25f, YP + 0.0004f);

        // ================= internal road network =================
        // EW roads (gaps at NS crossings), NS roads (gaps at EW crossings).
        RoadX(55f, 735f, 1745f, 10f, new[] { 735f, 1100f, 1320f, 1500f, 1745f });   // south perimeter
        RoadX(300f, 700f, 1500f, 14f, new[] { 735f, 1100f, 1320f, 1500f });          // west-gate main
        RoadX(500f, 735f, 1745f, 12f, new[] { 735f, 860f, 1100f, 1320f, 1500f, 1745f }); // mid / apron-south
        RoadX(765f, 735f, 1380f, 10f, new[] { 735f });                               // north perimeter
        RoadZ(735f, 55f, 765f, 12f, new[] { 55f, 300f, 500f, 765f });                // west perimeter
        RoadZ(1100f, 20f, 500f, 14f, new[] { 55f, 300f, 500f });                     // south-gate main
        RoadZ(1320f, 55f, 500f, 12f, new[] { 55f, 300f, 500f });                     // central spine
        RoadZ(1500f, 55f, 500f, 10f, new[] { 55f, 300f, 500f });                     // barracks west
        RoadZ(1745f, 55f, 500f, 12f, new[] { 55f, 500f });                           // east perimeter (stops at apron)
        RoadZ(860f, 500f, 622f, 10f, new[] { 500f });                                // helipad spur
        RoadZ(850f, 260f, 300f, 12f, new[] { 300f });                                // parking connector
        // gate thresholds outside the wall (flat tie-ins for outside roads)
        Flat("asphalt", 692f, 300f, 16f, 16f, YR, 0.125f);
        Flat("asphalt", 1100f, 12f, 16f, 16f, YR, 0.125f);
        // east inner patrol strip (flat, split by the taxiway corridor)
        Flat("concrete", 1763f, 322f, 8f, 606f, YZ, 0.06f);                          // z[19,625]
        Flat("concrete", 1763f, 747.5f, 8f, 105f, YZ, 0.06f);                        // z[695,800]

        // ================= perimeter wall + fence =================
        // Wall h=3 t=0.4; segments split at the three gate openings.
        // Fence strip (fenceMesh, cutout double-sided) sits ON the wall
        // y[3.0,3.76], no collider beyond the wall, registered overhead.
        void WallSeg(float x0, float z0, float x1, float z1, string name)
        {
            bool alongX = Mathf.Abs(x1 - x0) > Mathf.Abs(z1 - z0);
            float len = alongX ? Mathf.Abs(x1 - x0) : Mathf.Abs(z1 - z0);
            float cx = (x0 + x1) / 2f, cz = (z0 + z1) / 2f;
            var size = alongX ? new Vector3(len, 3f, 0.4f) : new Vector3(0.4f, 3f, len);
            ctx.Box(name, "fence", new Vector3(cx, 1.5f, cz), size, "wallConcrete", "concreteDark", 1f / 8f, 1f / 3f);
            // fence-mesh strip, one quad per segment with the same 2.5m
            // texture tile as the airport fence (stage-4: the old 16m
            // WallQuad chunks stretched diamonds 16m x 5cm and read as a
            // solid band; material cutoff cure flagged to coordinator)
            var fmb = ctx.B("fenceMesh");
            fmb.Quad(new Vector3(x0, 3.0f, z0), new Vector3(x1, 3.0f, z1),
                     new Vector3(x1, 3.76f, z1), new Vector3(x0, 3.76f, z0),
                     new Vector2(0f, 0f), new Vector2(len * 0.4f, 0f),
                     new Vector2(len * 0.4f, 0.304f), new Vector2(0f, 0.304f));
            // fence posts on the wall top every 16m, inside the overhead
            // envelope registered below (wall collider carries the base)
            for (float pd = 8f; pd < len - 2f; pd += 16f)
            {
                float t = pd / len;
                ctx.Cylinder(N("base_wall_fence_post"), "fence",
                             new Vector3(Mathf.Lerp(x0, x1, t), 3.38f, Mathf.Lerp(z0, z1, t)),
                             0.05f, 0.8f, "pole", 5, collider: false);
            }
            ctx.Tube(new Vector3(x0, 3.78f, z0), new Vector3(x1, 3.78f, z1), 0.03f, 0.03f, "pole", 4);
            ctx.AddOverhead(name + "_fence_oh", new Vector3(cx, 3.39f, cz),
                            alongX ? new Vector3(len, 0.78f, 0.4f) : new Vector3(0.4f, 0.78f, len));
            // buttress pillars every ~80m, kept 6m clear of segment ends (gates)
            for (float d = 80f; d < len - 6f; d += 80f)
            {
                float t = d / len;
                float px = Mathf.Lerp(x0, x1, t), pz = Mathf.Lerp(z0, z1, t);
                ctx.Box(N("base_wall_pillar"), "fence", new Vector3(px, 1.7f, pz),
                        new Vector3(0.9f, 3.4f, 0.9f), "wallConcrete", "concreteDark", 0.2f, 0.3f);
            }
        }
        WallSeg(700f, 20f, 700f, 292f, "base_wall_west_s");      // west, south of gate z[292,308]
        WallSeg(700f, 308f, 700f, 800f, "base_wall_west_n");
        WallSeg(700f, 20f, 1092f, 20f, "base_wall_south_w");     // south, west of gate x[1092,1108]
        WallSeg(1108f, 20f, 1780f, 20f, "base_wall_south_e");
        WallSeg(1780f, 20f, 1780f, 625f, "base_wall_east_s");    // east, south of gate z[625,695]
        WallSeg(1780f, 695f, 1780f, 800f, "base_wall_east_n");
        WallSeg(700f, 800f, 1780f, 800f, "base_wall_north");
        foreach (var cnr in new[] { (700f, 20f), (1780f, 20f), (700f, 800f), (1780f, 800f) })
            ctx.Box(N("base_wall_corner"), "fence", new Vector3(cnr.Item1, 1.8f, cnr.Item2),
                    new Vector3(1.1f, 3.6f, 1.1f), "wallConcrete", "concreteDark", 0.2f, 0.3f);

        // ================= gates: pillars / booths / barriers =================
        void GatePillar(float x, float z, float sx, float sz, float h)
        {
            ctx.Box(N("base_gate_pillar"), "prop", new Vector3(x, h / 2f, z),
                    new Vector3(sx, h, sz), "wallConcrete", "stone", 0.2f, 0.25f);
            ctx.Box(N("base_gate_pillar_cap"), "prop", new Vector3(x, h + 0.15f, z),
                    new Vector3(sx + 0.4f, 0.3f, sz + 0.4f), "stone", "stone", 0.2f, 0.2f);
            ctx.AoDisc(x, z, Mathf.Max(sx, sz) * 0.9f);
        }
        void Booth(float x, float z, float doorYaw)
        {
            Flat("concreteDark", x, z, 5.5f, 5.5f, YA, 0.06f);
            ctx.Box(N("base_booth_base"), "prop", new Vector3(x, 0.5f, z), new Vector3(3f, 1f, 3f), "olive", "olive", 0.25f, 0.25f);
            ctx.Box(N("base_booth_glass"), "prop", new Vector3(x, 1.8f, z), new Vector3(2.9f, 1.6f, 2.9f), "glass", "darkMetal", 0.3f, 0.3f);
            ctx.Box(N("base_booth_roof"), "sign", new Vector3(x, 2.72f, z), new Vector3(3.7f, 0.24f, 3.7f), "darkMetal", "roof", 0.2f, 0.2f, collider: false);
            ctx.AddOverhead(N("base_booth_roof_oh"), new Vector3(x, 2.72f, z), new Vector3(3.7f, 0.24f, 3.7f));
            float rad = doorYaw * Mathf.Deg2Rad;
            var nrm = new Vector3(Mathf.Sin(rad), 0f, -Mathf.Cos(rad));
            ctx.WallQuad(new Vector3(x, 1.05f, z) + nrm * 1.52f, 0.95f, 2.1f, doorYaw, "darkMetal");
            ctx.AoAround(x, z, 3f, 3f, 0.9f);
        }
        void Barrier(float x, float z) // arm fully raised (vertical), lane clear
        {
            ctx.Box(N("base_barrier_pivot"), "prop", new Vector3(x, 0.55f, z),
                    new Vector3(0.55f, 1.1f, 0.55f), "yellow", "darkMetal", 0.4f, 0.4f);
            ctx.Box(N("base_barrier_arm"), "prop", new Vector3(x, 3.2f, z),
                    new Vector3(0.14f, 4.2f, 0.14f), "white", "white", 0.5f, 0.5f, collider: false);
            ctx.AddBoxCollider(N("base_barrier_arm_col"), "prop", new Vector3(x, 3.2f, z), new Vector3(0.16f, 4.2f, 0.16f));
            foreach (float by in new[] { 2.0f, 3.2f, 4.4f })
                ctx.Box(N("base_barrier_band"), "prop", new Vector3(x, by, z),
                        new Vector3(0.16f, 0.55f, 0.16f), "tlRed", "tlRed", 0.5f, 0.5f, collider: false);
            ctx.AoDisc(x, z, 0.8f);
        }
        // West gate (clear z[292,308] = 16m): pillars inner faces flush with opening
        GatePillar(700f, 291.1f, 1.4f, 1.8f, 4.4f);
        GatePillar(700f, 308.9f, 1.4f, 1.8f, 4.4f);
        ctx.Box("base_gate_west_lintel", "sign", new Vector3(700f, 4.95f, 300f),
                new Vector3(0.35f, 1.9f, 17.8f), "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
        ctx.AddOverhead("base_gate_west_lintel_oh", new Vector3(700f, 4.95f, 300f), new Vector3(0.35f, 1.9f, 17.8f));
        ctx.WallQuad(new Vector3(699.8f, 4.95f, 300f), 11f, 1.75f, 270f, "signBaseGate");
        ctx.WallQuad(new Vector3(700.2f, 4.95f, 300f), 11f, 1.75f, 90f, "signBaseGate");
        Booth(714f, 316f, 0f);
        Barrier(708f, 310.6f);
        BumpX(720f, 292f, 308f);
        LineZ("paintWhite", 726f, 292f, 308f, 0.45f, YP); // stop line
        Bollard(706f, 290.2f); Bollard(706f, 309.8f);
        Sandbags(718f, 284f, 90f); Sandbags(718f, 316f, 90f);
        // South gate (clear x[1092,1108] = 16m)
        GatePillar(1091.1f, 20f, 1.8f, 1.4f, 4.4f);
        GatePillar(1108.9f, 20f, 1.8f, 1.4f, 4.4f);
        ctx.Box("base_gate_south_lintel", "sign", new Vector3(1100f, 4.95f, 20f),
                new Vector3(17.8f, 1.9f, 0.35f), "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
        ctx.AddOverhead("base_gate_south_lintel_oh", new Vector3(1100f, 4.95f, 20f), new Vector3(17.8f, 1.9f, 0.35f));
        ctx.WallQuad(new Vector3(1100f, 4.95f, 19.8f), 11f, 1.75f, 0f, "signBaseGate");
        ctx.WallQuad(new Vector3(1100f, 4.95f, 20.2f), 11f, 1.75f, 180f, "signBaseGate");
        Booth(1118f, 36f, 270f);
        Barrier(1110.6f, 30f);
        BumpZ(40f, 1092f, 1108f);
        LineX("paintWhite", 1092f, 1108f, 46f, 0.45f, YP);
        Bollard(1090.2f, 28f); Bollard(1109.8f, 28f);
        Sandbags(1082f, 38f, 0f); Sandbags(1118f, 52f, 0f);
        // East fighter gate (clear z[625,695] = 70m): pillars ONLY, inner
        // faces at z=625 / z=695, nothing spans or blocks the opening.
        GatePillar(1780f, 623.8f, 1.6f, 2.4f, 5.5f);
        GatePillar(1780f, 696.2f, 1.6f, 2.4f, 5.5f);
        ctx.WallQuad(new Vector3(1779.15f, 3.6f, 623.8f), 2.2f, 2.6f, 270f, "signBase");
        ctx.WallQuad(new Vector3(1779.15f, 3.6f, 696.2f), 2.2f, 2.6f, 270f, "signBase");
        ctx.Box(N("base_gate_beacon"), "sign", new Vector3(1780f, 5.95f, 623.8f), new Vector3(0.35f, 0.3f, 0.35f), "tlRed", "tlRed", 0.5f, 0.5f, collider: false);
        ctx.Box(N("base_gate_beacon"), "sign", new Vector3(1780f, 5.95f, 696.2f), new Vector3(0.35f, 0.3f, 0.35f), "tlRed", "tlRed", 0.5f, 0.5f, collider: false);
        ctx.AddOverhead(N("base_gate_beacon_oh"), new Vector3(1780f, 5.95f, 623.8f), new Vector3(0.35f, 0.3f, 0.35f));
        ctx.AddOverhead(N("base_gate_beacon_oh"), new Vector3(1780f, 5.95f, 696.2f), new Vector3(0.35f, 0.3f, 0.35f));
        Booth(1752f, 608f, 180f);   // guard booths clear of z[625,695]
        Booth(1752f, 712f, 0f);
        Bollard(1770f, 621.5f); Bollard(1770f, 698.5f);

        // East-gate gantry sign (beam y8 above fighter tail, overhead).
        foreach (float gz in new[] { 623f, 697f })
            ctx.Cylinder("base_eastgate_post", "prop", new Vector3(1780, 4f, gz), 0.35f, 8f, "pole", 8);
        ctx.Box("base_eastgate_beam", "sign", new Vector3(1780, 8.2f, 660f), new Vector3(0.5f, 0.6f, 76f),
                "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
        ctx.AddOverhead("base_eastgate_beam_oh", new Vector3(1780, 8.2f, 660f), new Vector3(0.5f, 0.6f, 76f));
        ctx.WallQuad(new Vector3(1779.6f, 6.9f, 660f), 20f, 2.5f, 270f, "signBaseGate");
        ctx.WallQuad(new Vector3(1780.4f, 6.9f, 660f), 20f, 2.5f, 90f, "signBaseGate");
        ctx.AddOverhead("base_eastgate_sign_oh", new Vector3(1780, 6.9f, 660f), new Vector3(0.8f, 2.5f, 20f));

        // ================= fighter apron + east taxiway =================
        // Apron x[1380,1740] z[540,780]; taxiway z[637,683] (centre 660,
        // w=46) from apron through east gate to x=1870. Corridor
        // z[625,695] x[1380,1870] carries flat paint only - no props.
        Flat("apronMat", 1560f, 660f, 360f, 240f, YA, 0.05f);
        Flat("apronMat", 1805f, 660f, 130f, 70f, YA, 0.05f);            // x[1740,1870] z[625,695]
        // expansion joints (asphalt-dark thin strips over apronMat)
        for (float x = 1410f; x <= 1710f; x += 30f) LineZ("asphalt", x, 540f, 780f, 0.18f, YR);
        for (float z = 570f; z <= 750f; z += 30f) LineX("asphalt", 1380f, 1740f, z, 0.18f, YR);
        RectOutline("paintWhite", 1384f, 544f, 1736f, 776f, 0.3f, YP);  // apron edge
        LineX("paintWhite", 1740f, 1870f, 637f, 0.3f, YP);              // taxiway edges
        LineX("paintWhite", 1740f, 1870f, 683f, 0.3f, YP);
        LineX("taxiYellow", 1380f, 1870f, 660f, 0.35f, YP + 0.0004f);             // taxi centreline
        // nose-east parking slots (models park here - keep empty)
        foreach (float sz in new[] { 610f, 710f })
        {
            RectOutline("paintWhite", 1492f, sz - 18f, 1558f, sz + 18f, 0.3f, YP);
            LineX("taxiYellow", 1492f, 1680f, sz, 0.3f, YP + 0.0004f);            // lead-out line
            Flat("taxiYellow", 1548f, sz, 6f, 0.5f, YP + 0.0004f, 1f);            // nose stop bar
            for (float x = 1430f; x <= 1470f; x += 10f)                 // lead-in ticks
                Flat("taxiYellow", x, sz, 4f, 0.3f, YP + 0.0004f, 1f);
        }
        LineZ("taxiYellow", 1680f, 610f, 710f, 0.3f, YP + 0.0004f);               // slot -> centreline link
        // gate threshold bars + runway-end chevrons (flat)
        for (float z = 633f; z <= 687f; z += 9f) Flat("paintWhite", 1780f, z, 5f, 2.2f, YP, 1f);
        for (int i = 0; i < 4; i++)
        {
            ctx.B("taxiYellow").FlatQuad01(1848f, 644f + i * 10.5f, 7f, 1.1f, YP, 35f);
            ctx.B("taxiYellow").FlatQuad01(1848f, 644f + i * 10.5f, 7f, 1.1f, YP, -35f);
        }
        // apron floodlights + edge equipment (all clear of slots/corridor)
        Lamp(1400f, 560f, 1f, 0f, 12f); Lamp(1400f, 760f, 1f, 0f, 12f);
        Lamp(1720f, 560f, -1f, 0f, 12f); Lamp(1720f, 760f, -1f, 0f, 12f);
        Crate(1425f, 562f, 0f, "olive"); Crate(1680f, 562f, 15f, "camo");
        Crate(1425f, 758f, -10f, "camo"); Crate(1680f, 758f, 0f, "olive");
        Barrels(1460f, 556f); Barrels(1640f, 764f);
        Sandbags(1560f, 552f, 0f); Sandbags(1560f, 768f, 0f);
        SignBoard(1392f, 600f, 90f);

        // ================= Apache helipad (860,650) d=40 =================
        Flat("concrete", 860f, 650f, 56f, 56f, YZ, 0.06f);              // square pad apron
        DiscEllipse("concreteDark", 860f, 650f, 20f, 20f, YA, 40);      // round pad
        RingEllipse("paintWhite", 860f, 650f, 18.4f, 18.4f, 19.4f, 19.4f, YP, 40);
        RingEllipse("taxiYellow", 860f, 650f, 14.6f, 14.6f, 15.2f, 15.2f, YP, 40);
        ctx.B("helipadH").FlatQuad01(860f, 650f, 26f, 26f, YD);         // H decal
        LineZ("taxiYellow", 860f, 596f, 630f, 0.3f, YP + 0.0004f);                // lead-in from spur
        for (int i = 0; i < 8; i++)                                     // edge light markers (flat)
        {
            float a = i * Mathf.PI / 4f;
            Flat("paintYellow", 860f + Mathf.Cos(a) * 21.5f, 650f + Mathf.Sin(a) * 21.5f, 0.8f, 0.8f, YP, 1f);
        }
        // windsock east of pad
        ctx.Cylinder("base_windsock_pole", "prop", new Vector3(898f, 3f, 650f), 0.09f, 6f, "pole", 6);
        ctx.Tube(new Vector3(898f, 5.9f, 650f), new Vector3(901.2f, 5.75f, 650f), 0.34f, 0.13f, "yellow", 7);
        ctx.Tube(new Vector3(899.4f, 5.83f, 650f), new Vector3(900.3f, 5.79f, 650f), 0.26f, 0.20f, "white", 7);
        ctx.AddOverhead("base_windsock_oh", new Vector3(899.6f, 5.82f, 650f), new Vector3(3.2f, 0.7f, 0.7f));
        Crate(828f, 614f, 20f, "olive"); Barrels(894f, 618f);
        SignBoard(842f, 618f, 0f);

        // ================= hangars x3 (90x60, door h7.5 north) =================
        void Hangar(float cx, string name)
        {
            float cz = 180f, x0 = cx - 45f, x1 = cx + 45f;
            Flat("apronMat", cx, 234f, 96f, 48f, YA, 0.05f);            // front apron z[210,258]
            RoadZ(cx, 258f, 300f, 16f, new[] { 300f });                 // apron -> main road
            Flat("apronMat", cx, 134f, 96f, 32f, YA, 0.05f);            // rear service strip z[118,150]
            RoadZ(cx, 55f, 118f, 12f, new[] { 55f });                   // rear -> south road
            ctx.Box(name, "building", new Vector3(cx, 5f, cz), new Vector3(90f, 10f, 60f),
                    "hangarWall", "hangarRoof", 1f / 15f, 1f / 10f);
            ctx.AoAround(cx, cz, 90f, 60f, 1.6f);
            // gable roof: ridge y=13 along X, eaves y=10 (over box top)
            var roof = ctx.B("hangarRoof");
            roof.Quad(new Vector3(x1 + 1f, 10f, 149f), new Vector3(x0 - 1f, 10f, 149f),
                      new Vector3(x0 - 1f, 13f, 180f), new Vector3(x1 + 1f, 13f, 180f),
                      new Vector2(0f, 0f), new Vector2(7.4f, 0f), new Vector2(7.4f, 2.6f), new Vector2(0f, 2.6f));
            roof.Quad(new Vector3(x0 - 1f, 10f, 211f), new Vector3(x1 + 1f, 10f, 211f),
                      new Vector3(x1 + 1f, 13f, 180f), new Vector3(x0 - 1f, 13f, 180f),
                      new Vector2(0f, 0f), new Vector2(7.4f, 0f), new Vector2(7.4f, 2.6f), new Vector2(0f, 2.6f));
            var gable = ctx.B("hangarWall");
            gable.Tri(new Vector3(x0, 10f, 150f), new Vector3(x0, 10f, 210f), new Vector3(x0, 13f, 180f),
                      new Vector2(0f, 1f), new Vector2(4f, 1f), new Vector2(2f, 1.3f));
            gable.Tri(new Vector3(x1, 10f, 210f), new Vector3(x1, 10f, 150f), new Vector3(x1, 13f, 180f),
                      new Vector2(0f, 1f), new Vector2(4f, 1f), new Vector2(2f, 1.3f));
            ctx.AddOverhead(name + "_gable_oh", new Vector3(cx, 11.5f, cz), new Vector3(92f, 3f, 62f));
            foreach (float vx in new[] { cx - 28f, cx, cx + 28f })      // roof vents
                ctx.Cylinder(N("base_hangar_vent"), "roofprop", new Vector3(vx, 13.6f, cz), 0.55f, 1.4f, "darkMetal", 8);
            // north door: 8 closed panels, total 64 wide x 7.5 high.
            // Stage-4: shutter ribs, panel seams, top track + hangers,
            // guide rails, hazard band, personnel door (was flat black).
            for (int i = 0; i < 8; i++)
                ctx.WallQuad(new Vector3(cx - 28f + i * 8f, 3.75f, 210.07f), 7.9f, 7.5f, 180f,
                             i % 2 == 0 ? "concreteDark" : "pole");
            for (int i = 0; i <= 8; i++) // vertical panel seams
                ctx.Box(N("base_hangar_seam"), "building", new Vector3(cx - 32f + i * 8f, 3.75f, 210.12f),
                        new Vector3(0.3f, 7.5f, 0.22f), "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
            for (float ry = 1.25f; ry < 7.4f; ry += 1.25f) // shutter ribs
                ctx.Box(N("base_hangar_rib"), "building", new Vector3(cx, ry, 210.1f),
                        new Vector3(63.6f, 0.15f, 0.14f), "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
            ctx.Box(N("base_hangar_track"), "building", new Vector3(cx, 7.95f, 210.32f),
                    new Vector3(66f, 0.5f, 0.64f), "darkMetal", "darkMetal", 0.15f, 0.15f, collider: false);
            ctx.AddOverhead(N("base_hangar_track_oh"), new Vector3(cx, 7.75f, 210.32f),
                            new Vector3(66f, 0.95f, 0.64f));
            for (float hx = cx - 28f; hx <= cx + 28f; hx += 8f) // hangers
                ctx.Box(N("base_hangar_hanger"), "building", new Vector3(hx, 7.55f, 210.28f),
                        new Vector3(0.26f, 0.55f, 0.36f), "pole", "pole", 0.2f, 0.2f, collider: false);
            foreach (float gx in new[] { cx - 32.4f, cx + 32.4f }) // guide rails
                ctx.Box(N("base_hangar_guide"), "building", new Vector3(gx, 3.75f, 210.28f),
                        new Vector3(0.5f, 7.5f, 0.56f), "darkMetal", "darkMetal", 0.2f, 0.2f);
            for (int i = 0; i < 32; i++) // hazard band at the door foot
                ctx.Box(N("base_hangar_hazard"), "building", new Vector3(cx - 31f + i * 2f, 0.4f, 210.14f),
                        new Vector3(1.95f, 0.8f, 0.1f), i % 2 == 0 ? "yellow" : "darkMetal",
                        i % 2 == 0 ? "yellow" : "darkMetal", 0.3f, 0.3f, collider: false);
            ctx.WallQuad(new Vector3(cx - 38f, 1.4f, 210.07f), 1.5f, 2.8f, 180f, "darkMetal");
            ctx.WallQuad(new Vector3(cx - 38f, 3.35f, 210.07f), 2.2f, 0.7f, 180f, "glass");
            for (float hx = cx - 30f; hx <= cx + 30f; hx += 6f) // apron hatch ticks
                ctx.B("taxiYellow").FlatQuad01(hx, 213.2f, 3.2f, 0.42f, YP, 35f);
            ctx.Box(N("base_hangar_lintel"), "prop", new Vector3(cx, 7.72f, 210.18f),
                    new Vector3(66f, 0.45f, 0.36f), "pole", "pole", 0.2f, 0.2f);
            ctx.WallQuad(new Vector3(cx, 8.9f, 210.07f), 13.6f, 1.7f, 180f, "signBase");
            foreach (float wx in new[] { cx - 38f, cx + 38f })
                ctx.WallQuad(new Vector3(wx, 8.9f, 210.07f), 5f, 1.4f, 180f, "glass");
            // side window bands (east/west faces)
            foreach (float wz in new[] { 162f, 180f, 198f })
            {
                ctx.WallQuad(new Vector3(x0 - 0.07f, 7.4f, wz), 9f, 1.6f, 270f, "glass");
                ctx.WallQuad(new Vector3(x1 + 0.07f, 7.4f, wz), 9f, 1.6f, 90f, "glass");
            }
            // apron markings + door-corner bollards + wall lamps
            RectOutline("taxiYellow", cx - 34f, 214f, cx + 34f, 252f, 0.28f, YP);
            LineZ("taxiYellow", cx, 210f, 292f, 0.3f, YP);
            Bollard(cx - 33.5f, 212.5f); Bollard(cx + 33.5f, 212.5f);
            foreach (float lx in new[] { cx - 20f, cx + 20f })
            {
                ctx.Box(N("base_hangar_lamp"), "sign", new Vector3(lx, 8.1f, 210.35f),
                        new Vector3(1.1f, 0.22f, 0.5f), "lampHead", "darkMetal", 0.5f, 0.5f, collider: false);
                ctx.AddOverhead(N("base_hangar_lamp_oh"), new Vector3(lx, 8.1f, 210.35f), new Vector3(1.1f, 0.22f, 0.5f));
            }
            Crate(cx - 40f, 238f, 0f, "olive"); Crate(cx + 40f, 238f, 0f, "camo");
            Barrels(cx + 41f, 224f);
        }
        Hangar(1000f, "base_hangar_1");
        Hangar(1220f, "base_hangar_2");
        Hangar(1440f, "base_hangar_3");
        // rear service strip linking hangar backs (under connectors)
        Flat("apronMat", 1220f, 134f, 560f, 32f, YA - 0.0002f, 0.05f);

        // ================= military vehicle parking (SW) =================
        // Zone x[760,1080] z[60,260]; hangar 1 occupies its NE corner, so
        // paved L: main x[760,945] z[60,260] + south x[945,1085] z[60,135].
        Flat("concrete", 852f, 160f, 186f, 200f, YZ, 0.06f);
        Flat("concrete", 1015f, 97f, 140f, 76f, YZ, 0.06f);
        for (float x = 790f; x <= 920f; x += 26f) LineZ("asphalt", x, 60f, 260f, 0.16f, YR);
        for (float z = 86f; z <= 234f; z += 26f) LineX("asphalt", 760f, 945f, z, 0.16f, YR);
        // truck bays 6m wide x 13m deep: west row, centre back-to-back, east row
        void BayStripX(float xEdge, float dir) // bays along Z, depth dir*13 in X
        {
            LineZ("paintWhite", xEdge + dir * 13f, 66f, 254f, 0.22f, YP);
            for (float z = 66f; z <= 254f; z += 6f)
                LineX("paintWhite", Mathf.Min(xEdge, xEdge + dir * 13f), Mathf.Max(xEdge, xEdge + dir * 13f), z, 0.18f, YP);
        }
        BayStripX(763f, 1f); BayStripX(830f, 1f); BayStripX(856f, -1f); BayStripX(942f, -1f);
        // south-strip bays along X (south + north edges)
        foreach (float zEdge in new[] { 63f, 132f })
        {
            float dir = zEdge < 100f ? 1f : -1f;
            LineX("paintWhite", 950f, 1080f, zEdge + dir * 13f, 0.22f, YP);
            for (float x = 950f; x <= 1080f; x += 6f)
                LineZ("paintWhite", x, Mathf.Min(zEdge, zEdge + dir * 13f), Mathf.Max(zEdge, zEdge + dir * 13f), 0.18f, YP);
        }
        for (float z = 72f; z <= 248f; z += 12f) // wheel stops, west row
            ctx.Box(N("base_wheel_stop"), "prop", new Vector3(764.5f, 0.09f, z),
                    new Vector3(0.22f, 0.18f, 2.2f), "stone", "stone", 0.3f, 0.3f);
        Lamp(782f, 82f, 1f, 0f, 9f); Lamp(922f, 238f, -1f, 0f, 9f); Lamp(1062f, 82f, -1f, 0f, 9f);
        Crate(920f, 76f, 0f, "olive"); Barrels(780f, 246f);
        SignBoard(852f, 268f, 0f);
        Hedge(852f, 263f, 60f, true);

        // ================= barracks / HQ / training (SE) =================
        // Stage-4: variant breaks the repeated barracks facade -
        // 0 bands+pilasters+AC, 1 pitched roof+balconies+paired
        // windows, 2 parapet+roof water tank+AC, 3 HQ portico.
        void Barracks(string name, float cx, float cz, float w, float d, float h, int floors, bool doorWest, int variant = 0)
        {
            ctx.Box(name, "building", new Vector3(cx, h / 2f, cz), new Vector3(w, h, d),
                    "barracksWall", "roof", 1f / 12f, 1f / 12f);
            ctx.AoAround(cx, cz, w, d, 1.4f);
            ctx.Box(name + "_plinth", "building", new Vector3(cx, 0.4f, cz),
                    new Vector3(w + 0.5f, 0.8f, d + 0.5f), "stone", "stone", 0.08f, 0.08f);
            bool alongX = w >= d;
            if (variant == 1)
            {
                // pitched roof: ridge along the long axis, eaves y=h+0.1
                float ridgeY = h + 3.4f, eaveY = h + 0.1f;
                var roofMb = ctx.B("hangarRoof");
                var gableMb = ctx.B("barracksWall");
                if (alongX)
                {
                    roofMb.Quad(new Vector3(cx - w / 2f - 1f, eaveY, cz - d / 2f - 1f),
                                new Vector3(cx + w / 2f + 1f, eaveY, cz - d / 2f - 1f),
                                new Vector3(cx + w / 2f + 1f, ridgeY, cz),
                                new Vector3(cx - w / 2f - 1f, ridgeY, cz),
                                new Vector2(0f, 0f), new Vector2(9f, 0f), new Vector2(9f, 1.1f), new Vector2(0f, 1.1f));
                    roofMb.Quad(new Vector3(cx + w / 2f + 1f, eaveY, cz + d / 2f + 1f),
                                new Vector3(cx - w / 2f - 1f, eaveY, cz + d / 2f + 1f),
                                new Vector3(cx - w / 2f - 1f, ridgeY, cz),
                                new Vector3(cx + w / 2f + 1f, ridgeY, cz),
                                new Vector2(0f, 0f), new Vector2(9f, 0f), new Vector2(9f, 1.1f), new Vector2(0f, 1.1f));
                    gableMb.Tri(new Vector3(cx - w / 2f, h, cz - d / 2f), new Vector3(cx - w / 2f, h, cz + d / 2f),
                                new Vector3(cx - w / 2f, ridgeY, cz),
                                new Vector2(0f, 0f), new Vector2(2f, 0f), new Vector2(1f, 0.3f));
                    gableMb.Tri(new Vector3(cx + w / 2f, h, cz + d / 2f), new Vector3(cx + w / 2f, h, cz - d / 2f),
                                new Vector3(cx + w / 2f, ridgeY, cz),
                                new Vector2(0f, 0f), new Vector2(2f, 0f), new Vector2(1f, 0.3f));
                }
                ctx.AddOverhead(name + "_roof_oh", new Vector3(cx, (h + ridgeY) / 2f, cz),
                                new Vector3(w + 2f, ridgeY - h + 0.4f, d + 2f));
                foreach (float vx in new[] { cx - w * 0.3f, cx, cx + w * 0.3f })
                    ctx.Cylinder(N("base_roof_vent"), "roofprop", new Vector3(vx, ridgeY + 0.35f, cz),
                                 0.45f, 0.9f, "darkMetal", 8);
            }
            else
            {
                ctx.Box(name + "_cornice", "sign", new Vector3(cx, h + 0.18f, cz),
                        new Vector3(w + 0.8f, 0.36f, d + 0.8f), "white", "roof", 0.15f, 0.15f, collider: false);
                ctx.AddOverhead(name + "_cornice_oh", new Vector3(cx, h + 0.18f, cz), new Vector3(w + 0.8f, 0.36f, d + 0.8f));
                ctx.Box(name + "_plant", "roofprop", new Vector3(cx + w * 0.22f, h + 1.0f, cz),
                        new Vector3(7f, 2f, 5f), "concreteDark", "roof", 0.12f, 0.12f);
                ctx.Box(name + "_roofac", "roofprop", new Vector3(cx - w * 0.28f, h + 0.45f, cz + d * 0.2f),
                        new Vector3(1.8f, 0.9f, 1.1f), "stone", "stone", 0.4f, 0.4f);
            }
            if (variant == 2)
            {
                // parapet ring + roof water tank
                foreach (float pz in new[] { cz - d / 2f - 0.1f, cz + d / 2f + 0.1f })
                    ctx.Box(name + "_parapet", "building", new Vector3(cx, h + 0.55f, pz),
                            new Vector3(w + 0.6f, 1.1f, 0.35f), "barracksWall", "stone", 0.1f, 0.1f, collider: false);
                foreach (float px in new[] { cx - w / 2f - 0.1f, cx + w / 2f + 0.1f })
                    ctx.Box(name + "_parapet", "building", new Vector3(px, h + 0.55f, cz),
                            new Vector3(0.35f, 1.1f, d + 0.6f), "barracksWall", "stone", 0.1f, 0.1f, collider: false);
                ctx.AddOverhead(name + "_parapet_oh", new Vector3(cx, h + 0.55f, cz),
                                new Vector3(w + 0.8f, 1.1f, d + 0.8f));
                float tankZ = alongX ? cz : cz - d * 0.28f;
                float tankX = alongX ? cx - w * 0.32f : cx;
                ctx.Cylinder(name + "_watertank", "roofprop", new Vector3(tankX, h + 1.9f, tankZ),
                             2.6f, 3.2f, "white", 14);
                ctx.Cylinder(name + "_watertank_top", "roofprop", new Vector3(tankX, h + 3.85f, tankZ),
                             2.65f, 0.7f, "darkMetal", 14, collider: false, rTop: 0.35f);
                ctx.AddOverhead(name + "_watertank_top_oh", new Vector3(tankX, h + 3.85f, tankZ),
                                new Vector3(5.4f, 0.7f, 5.4f));
            }
            // window bands per floor on both long faces; spacing/size,
            // AC units, balconies and pilasters vary by variant
            float spacing = variant == 1 ? 6.5f : variant == 3 ? 7f : 8f;
            float winW = variant == 1 ? 2.6f : variant == 3 ? 3.4f : variant == 2 ? 3.2f : 3.6f;
            float winH = variant == 3 ? 2.0f : variant == 1 ? 1.6f : 1.5f;
            float longLen = alongX ? w : d;
            int bays = Mathf.Max(2, Mathf.FloorToInt((longLen - 12f) / spacing));
            for (int f = 0; f < floors; f++)
            {
                float wy = 2.0f + f * (h / floors) + (variant == 3 ? 0.25f : 0f);
                for (int i = 0; i <= bays; i++)
                {
                    float off = -bays * spacing / 2f + i * spacing;
                    if (Mathf.Abs(off) < 4.5f && f == 0) continue; // entrance bay
                    foreach (float s in new[] { -1f, 1f })
                    {
                        float wx = alongX ? cx + off : cx + s * (w / 2f + 0.07f);
                        float wz = alongX ? cz + s * (d / 2f + 0.07f) : cz + off;
                        float yaw = alongX ? (s < 0 ? 0f : 180f) : (s < 0 ? 270f : 90f);
                        ctx.WallQuad(new Vector3(wx, wy, wz), winW, winH, yaw, "glass");
                        // AC unit under every other upper window
                        if (f >= 1 && variant != 1 && (i + f) % 2 == 0)
                        {
                            float ax = alongX ? wx : cx + s * (w / 2f + 0.27f);
                            float az = alongX ? cz + s * (d / 2f + 0.27f) : wz;
                            var acSize = alongX ? new Vector3(0.95f, 0.62f, 0.4f) : new Vector3(0.4f, 0.62f, 0.95f);
                            ctx.Box(N("base_ac"), "sign", new Vector3(ax, wy - winH / 2f - 0.42f, az),
                                    acSize, "acunit", "stone", 0.5f, 0.5f, collider: false);
                        }
                        // balconies on the south face of variant 1
                        if (variant == 1 && alongX && s < 0 && f >= 1 && i % 2 == 0)
                        {
                            float fz = cz - d / 2f;
                            ctx.Box(N("base_balcony_slab"), "sign", new Vector3(wx, wy - 1.08f, fz - 0.68f),
                                    new Vector3(4.3f, 0.18f, 1.36f), "stone", "stone", 0.15f, 0.15f, collider: false);
                            ctx.Box(N("base_balcony_rail"), "sign", new Vector3(wx, wy - 0.55f, fz - 1.32f),
                                    new Vector3(4.3f, 0.9f, 0.08f), "pole", "pole", 0.2f, 0.2f, collider: false);
                            foreach (float bx in new[] { wx - 2.11f, wx + 2.11f })
                                ctx.Box(N("base_balcony_side"), "sign", new Vector3(bx, wy - 0.55f, fz - 0.68f),
                                        new Vector3(0.08f, 0.9f, 1.36f), "pole", "pole", 0.2f, 0.2f, collider: false);
                        }
                    }
                }
            }
            if (variant != 1) // AC overhead envelopes on both long faces
            {
                float acBot = 2.0f + h / floors - winH / 2f - 0.75f + (variant == 3 ? 0.25f : 0f);
                foreach (float s in new[] { -1f, 1f })
                {
                    var ec = alongX ? new Vector3(cx, (acBot + h) / 2f, cz + s * (d / 2f + 0.27f))
                                    : new Vector3(cx + s * (w / 2f + 0.27f), (acBot + h) / 2f, cz);
                    var es = alongX ? new Vector3(w, h - acBot, 0.45f) : new Vector3(0.45f, h - acBot, d);
                    ctx.AddOverhead(name + "_ac_oh", ec, es);
                }
            }
            else // balcony overhead envelope, south face
            {
                float balBot = 2.0f + h / floors - 1.2f;
                ctx.AddOverhead(name + "_balcony_oh", new Vector3(cx, (balBot + h) / 2f, cz - d / 2f - 0.7f),
                                new Vector3(w, h - balBot, 1.45f));
            }
            // floor bands + pilaster strips (flat decals on the wall)
            string bandMat = variant == 1 ? "white" : "stone";
            for (int f = 1; f < floors; f++)
            {
                float by = 0.9f + f * (h / floors);
                if (alongX)
                {
                    ctx.WallQuad(new Vector3(cx, by, cz - d / 2f - 0.08f), w - 1f, 0.42f, 0f, bandMat);
                    ctx.WallQuad(new Vector3(cx, by, cz + d / 2f + 0.08f), w - 1f, 0.42f, 180f, bandMat);
                }
                else
                {
                    ctx.WallQuad(new Vector3(cx - w / 2f - 0.08f, by, cz), d - 1f, 0.42f, 270f, bandMat);
                    ctx.WallQuad(new Vector3(cx + w / 2f + 0.08f, by, cz), d - 1f, 0.42f, 90f, bandMat);
                }
            }
            if (variant == 0 || variant == 3)
                for (int i = 0; i <= bays; i++)
                {
                    float off = -bays * spacing / 2f + i * spacing + spacing / 2f;
                    if (Mathf.Abs(off) > longLen / 2f - 3f) continue;
                    if (alongX)
                    {
                        ctx.WallQuad(new Vector3(cx + off, h / 2f, cz - d / 2f - 0.08f), 0.85f, h - 1f, 0f, "stone");
                        ctx.WallQuad(new Vector3(cx + off, h / 2f, cz + d / 2f + 0.08f), 0.85f, h - 1f, 180f, "stone");
                    }
                    else
                    {
                        ctx.WallQuad(new Vector3(cx - w / 2f - 0.08f, h / 2f, cz + off), 0.85f, h - 1f, 270f, "stone");
                        ctx.WallQuad(new Vector3(cx + w / 2f + 0.08f, h / 2f, cz + off), 0.85f, h - 1f, 90f, "stone");
                    }
                }
            // entrance: door + canopy on posts + steps + sign
            string canopyMat = variant == 1 ? "pavilionRoof" : variant == 2 ? "darkMetal"
                             : variant == 3 ? "stone" : "olive";
            if (!doorWest)
            {
                float fz = cz - d / 2f;
                ctx.WallQuad(new Vector3(cx, 1.5f, fz - 0.07f), 3.2f, 3f, 0f, "darkMetal");
                ctx.WallQuad(new Vector3(cx, 3.9f, fz - 0.07f), 10.4f, 1.3f, 0f, "signBase");
                ctx.Box(name + "_canopy", "sign", new Vector3(cx, 3.35f, fz - 1.6f),
                        new Vector3(8f, 0.22f, 3.2f), canopyMat, canopyMat, 0.2f, 0.2f, collider: false);
                ctx.AddOverhead(name + "_canopy_oh", new Vector3(cx, 3.35f, fz - 1.6f), new Vector3(8f, 0.22f, 3.2f));
                foreach (float px in new[] { cx - 3.6f, cx + 3.6f })
                    ctx.Cylinder(N("base_canopy_post"), "prop", new Vector3(px, 1.62f, fz - 2.9f), 0.09f, 3.24f, "pole", 5);
                ctx.Box(name + "_steps", "prop", new Vector3(cx, 0.09f, fz - 0.9f),
                        new Vector3(5f, 0.18f, 1.8f), "stone", "stone", 0.2f, 0.2f);
                if (variant == 3) // HQ portico: columns + entablature + flags
                {
                    foreach (float px in new[] { cx - 7.2f, cx - 2.4f, cx + 2.4f, cx + 7.2f })
                        ctx.Cylinder(N("base_portico_col"), "prop", new Vector3(px, 2.6f, fz - 3.4f),
                                     0.3f, 5.2f, "stone", 10);
                    ctx.Box(name + "_portico_roof", "sign", new Vector3(cx, 5.45f, fz - 1.9f),
                            new Vector3(17.5f, 0.5f, 4.4f), "stone", "roof", 0.12f, 0.12f, collider: false);
                    ctx.AddOverhead(name + "_portico_oh", new Vector3(cx, 5.45f, fz - 1.9f),
                                    new Vector3(17.5f, 0.5f, 4.4f));
                    ctx.Box(name + "_portico_steps", "prop", new Vector3(cx, 0.09f, fz - 2.2f),
                            new Vector3(13f, 0.18f, 4.6f), "stone", "stone", 0.15f, 0.15f);
                    foreach (float fx in new[] { cx - 11f, cx + 11f })
                    {
                        ctx.Cylinder(N("base_hq_flagpole"), "prop", new Vector3(fx, 5f, fz - 6f),
                                     0.07f, 10f, "pole", 6, rTop: 0.045f);
                        ctx.Box(N("base_hq_flag"), "sign", new Vector3(fx + 1.25f, 9.2f, fz - 6f),
                                new Vector3(2.4f, 1.5f, 0.07f), "tlRed", "tlRed", 0.3f, 0.3f, collider: false);
                        ctx.AddOverhead(N("base_hq_flag_oh"), new Vector3(fx + 1.25f, 9.2f, fz - 6f),
                                        new Vector3(2.4f, 1.5f, 0.07f));
                    }
                }
            }
            else
            {
                float fx = cx - w / 2f;
                ctx.WallQuad(new Vector3(fx - 0.07f, 1.5f, cz), 3.2f, 3f, 270f, "darkMetal");
                ctx.WallQuad(new Vector3(fx - 0.07f, 3.9f, cz), 10.4f, 1.3f, 270f, "signBase");
                ctx.Box(name + "_canopy", "sign", new Vector3(fx - 1.6f, 3.35f, cz),
                        new Vector3(3.2f, 0.22f, 8f), canopyMat, canopyMat, 0.2f, 0.2f, collider: false);
                ctx.AddOverhead(name + "_canopy_oh", new Vector3(fx - 1.6f, 3.35f, cz), new Vector3(3.2f, 0.22f, 8f));
                foreach (float pz in new[] { cz - 3.6f, cz + 3.6f })
                    ctx.Cylinder(N("base_canopy_post"), "prop", new Vector3(fx - 2.9f, 1.62f, pz), 0.09f, 3.24f, "pole", 5);
                ctx.Box(name + "_steps", "prop", new Vector3(fx - 0.9f, 0.09f, cz),
                        new Vector3(1.8f, 0.18f, 5f), "stone", "stone", 0.2f, 0.2f);
            }
        }
        Barracks("base_barracks_1", 1610f, 365f, 120f, 24f, 10.8f, 3, false, 0);
        Barracks("base_barracks_2", 1610f, 285f, 120f, 24f, 10.8f, 3, false, 1);
        Barracks("base_barracks_3", 1565f, 175f, 24f, 110f, 10.8f, 3, true, 2);
        Barracks("base_hq", 1610f, 448f, 100f, 24f, 7.2f, 2, false, 3);
        // warehouse west of HQ (vehicle shed block)
        ctx.Box("base_warehouse", "building", new Vector3(1415f, 3.5f, 448f), new Vector3(76f, 7f, 26f),
                "hangarWall", "hangarRoof", 1f / 12f, 1f / 8f);
        ctx.AoAround(1415f, 448f, 76f, 26f, 1.4f);
        for (int i = 0; i < 4; i++)
        {
            float dx = 1388f + i * 18f;
            ctx.WallQuad(new Vector3(dx, 2.6f, 434.93f), 12f, 5.2f, 0f,
                         i % 2 == 0 ? "concreteDark" : "pole");
            for (float ry = 1.05f; ry < 5.1f; ry += 1.05f) // shutter ribs
                ctx.Box(N("base_wh_rib"), "building", new Vector3(dx, ry, 434.9f),
                        new Vector3(11.8f, 0.14f, 0.12f), "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
            foreach (float gx in new[] { dx - 6.2f, dx + 6.2f }) // guide rails
                ctx.Box(N("base_wh_guide"), "building", new Vector3(gx, 2.6f, 434.82f),
                        new Vector3(0.4f, 5.2f, 0.45f), "darkMetal", "darkMetal", 0.2f, 0.2f);
            for (int k = 0; k < 6; k++) // hazard band
                ctx.Box(N("base_wh_hazard"), "building", new Vector3(dx - 5f + k * 2f, 0.38f, 434.88f),
                        new Vector3(1.95f, 0.76f, 0.1f), k % 2 == 0 ? "yellow" : "darkMetal",
                        k % 2 == 0 ? "yellow" : "darkMetal", 0.3f, 0.3f, collider: false);
            Bollard(dx - 7.2f, 432.8f); Bollard(dx + 7.2f, 432.8f);
        }
        ctx.WallQuad(new Vector3(1415f, 6.1f, 434.93f), 10.4f, 1.3f, 0f, "signBase");
        Flat("concreteDark", 1415f, 422f, 84f, 20f, YA, 0.06f);
        // flag plaza NW of barracks + drill square east of barracks 1/2
        Flat("concreteDark", 1524f, 372f, 36f, 76f, YA, 0.06f);
        ctx.Cylinder("base_flagpole", "prop", new Vector3(1524f, 7f, 392f), 0.09f, 14f, "pole", 6, rTop: 0.05f);
        ctx.Box("base_flag", "sign", new Vector3(1525.6f, 13.1f, 392f), new Vector3(3.1f, 1.9f, 0.08f),
                "tlRed", "tlRed", 0.3f, 0.3f, collider: false);
        ctx.AddOverhead("base_flag_oh", new Vector3(1525.6f, 13.1f, 392f), new Vector3(3.1f, 1.9f, 0.08f));
        ctx.Cylinder("base_flag_base", "prop", new Vector3(1524f, 0.35f, 392f), 0.7f, 0.7f, "stone", 8);
        RectOutline("paintWhite", 1510f, 340f, 1538f, 404f, 0.22f, YP);
        SignBoard(1512f, 352f, 270f);
        Flat("concreteDark", 1706f, 325f, 52f, 150f, YA, 0.06f);       // drill / court slab
        RectOutline("paintWhite", 1688f, 262f, 1724f, 388f, 0.22f, YP);
        RingEllipse("paintWhite", 1706f, 325f, 6.6f, 6.6f, 7f, 7f, YP, 24);
        LineX("paintWhite", 1688f, 1724f, 325f, 0.2f, YP);
        Hedge(1610f, 348f, 90f, true); Hedge(1610f, 268f, 90f, true);
        // running track (SE): grass infield, dark ring, lane lines
        DiscEllipse("grass", 1655f, 155f, 63f, 49f, YZ + 0.0006f, 44);
        RingEllipse("concreteDark", 1655f, 155f, 54f, 40f, 62f, 48f, YA, 44);
        RingEllipse("paintWhite", 1655f, 155f, 57.8f, 43.8f, 58.2f, 44.2f, YP, 44);
        RingEllipse("paintWhite", 1655f, 155f, 60.8f, 46.8f, 61.2f, 47.2f, YP, 44);
        LineZ("paintWhite", 1655f, 107f, 115f, 0.4f, YP);               // finish line
        // obstacle course strip south of track / barracks 3
        Flat("sand", 1610f, 93f, 210f, 18f, YZ + 0.0006f, 0.08f);
        for (int i = 0; i < 5; i++)                                     // low walls
            ctx.Box(N("base_obstacle_wall"), "prop", new Vector3(1540f + i * 36f, 0.55f, 93f),
                    new Vector3(4.5f, 1.1f, 0.4f), "stone", "stone", 0.25f, 0.25f);
        for (int i = 0; i < 4; i++)                                     // hurdles
        {
            float hx = 1558f + i * 36f;
            ctx.Cylinder(N("base_hurdle_post"), "prop", new Vector3(hx - 1.4f, 0.5f, 88f), 0.05f, 1f, "pole", 5);
            ctx.Cylinder(N("base_hurdle_post"), "prop", new Vector3(hx + 1.4f, 0.5f, 88f), 0.05f, 1f, "pole", 5);
            ctx.Tube(new Vector3(hx - 1.4f, 0.98f, 88f), new Vector3(hx + 1.4f, 0.98f, 88f), 0.045f, 0.045f, "white", 5);
        }
        ctx.Box("base_balance_beam", "prop", new Vector3(1610f, 0.45f, 99f),
                new Vector3(14f, 0.18f, 0.35f), "olive", "olive", 0.25f, 0.25f);
        foreach (float bx in new[] { 1604f, 1616f })
            ctx.Box(N("base_beam_leg"), "prop", new Vector3(bx, 0.18f, 99f),
                    new Vector3(0.4f, 0.36f, 0.8f), "darkMetal", "darkMetal", 0.3f, 0.3f);
        SignBoard(1512f, 240f, 270f);

        // ================= oil depot (NW) =================
        // Bund rect x[758,952] z[696,748], gap in south wall at x[845,865].
        void Bund(float x0, float z0, float x1, float z1)
        {
            bool alongX = Mathf.Abs(x1 - x0) > Mathf.Abs(z1 - z0);
            var s = alongX ? new Vector3(Mathf.Abs(x1 - x0), 1f, 0.4f) : new Vector3(0.4f, 1f, Mathf.Abs(z1 - z0));
            ctx.Box(N("base_oil_bund"), "prop", new Vector3((x0 + x1) / 2f, 0.5f, (z0 + z1) / 2f),
                    s, "concreteDark", "concreteDark", 0.12f, 0.4f);
        }
        Bund(758f, 696f, 845f, 696f); Bund(865f, 696f, 952f, 696f);
        Bund(758f, 748f, 952f, 748f); Bund(758f, 696f, 758f, 748f); Bund(952f, 696f, 952f, 748f);
        foreach (float tx in new[] { 812f, 900f })
        {
            ctx.Cylinder(N("base_oil_tank"), "building", new Vector3(tx, 4f, 722f), 15f, 8f, "white", 20);
            ctx.Cylinder(N("base_oil_tank_band"), "building", new Vector3(tx, 6.4f, 722f), 15.08f, 0.7f, "olive", 20, collider: false);
            ctx.Cylinder(N("base_oil_tank_hatch"), "roofprop", new Vector3(tx, 8.35f, 722f), 1.6f, 0.7f, "darkMetal", 10);
            ctx.AoDisc(tx, 722f, 16.5f);
        }
        ctx.Tube(new Vector3(827f, 1.2f, 722f), new Vector3(885f, 1.2f, 722f), 0.28f, 0.28f, "pole", 6);
        ctx.Tube(new Vector3(855f, 1.2f, 722f), new Vector3(855f, 0.35f, 700f), 0.24f, 0.24f, "pole", 6);
        ctx.Box("base_oil_pump", "prop", new Vector3(855f, 0.65f, 706f), new Vector3(2.4f, 1.3f, 1.6f),
                "olive", "darkMetal", 0.3f, 0.3f);
        ctx.Box("base_fire_cabinet", "prop", new Vector3(838f, 0.75f, 690f), new Vector3(1.8f, 1.5f, 0.7f),
                "tlRed", "tlRed", 0.4f, 0.4f);
        SignBoard(855f, 688f, 0f);
        Barrels(940f, 688f);

        // ================= dispersal pads + camo canopies (N-central) =================
        void CamoPad(float cx, float cz, float w, float d)
        {
            Flat("apronMat", cx, cz, w, d, YA, 0.05f);
            RectOutline("taxiYellow", cx - w / 2f + 2f, cz - d / 2f + 2f, cx + w / 2f - 2f, cz + d / 2f - 2f, 0.25f, YP);
            foreach (float px in new[] { cx - w / 2f + 3f, cx, cx + w / 2f - 3f })
                foreach (float pz in new[] { cz - d / 2f + 3f, cz + d / 2f - 3f })
                    ctx.Cylinder(N("base_camo_post"), "prop", new Vector3(px, 2.4f, pz), 0.09f, 4.8f, "pole", 5);
            ctx.Box(N("base_camo_net"), "sign", new Vector3(cx, 4.85f, cz), new Vector3(w - 4f, 0.12f, d - 4f),
                    "camo", "camo", 0.12f, 0.12f, collider: false);     // net roof, underside 4.79
            ctx.AddOverhead(N("base_camo_net_oh"), new Vector3(cx, 4.85f, cz), new Vector3(w - 4f, 0.12f, d - 4f));
            Crate(cx - w / 2f + 6f, cz + d / 2f - 6f, 0f, "camo");
        }
        CamoPad(1050f, 620f, 72f, 42f);
        CamoPad(1235f, 620f, 72f, 42f);
        CamoPad(1142f, 712f, 84f, 38f);
        // open vehicle sheds on central-east field
        void Shed(float cx, float cz, float w, float d)
        {
            Flat("concreteDark", cx, cz, w + 6f, d + 8f, YA, 0.06f);
            foreach (float px in new[] { cx - w / 2f + 2f, cx - w / 6f, cx + w / 6f, cx + w / 2f - 2f })
                foreach (float pz in new[] { cz - d / 2f + 1f, cz + d / 2f - 1f })
                    ctx.Cylinder(N("base_shed_post"), "prop", new Vector3(px, 2.6f, pz), 0.14f, 5.2f, "darkMetal", 6);
            ctx.Box(N("base_shed_roof"), "sign", new Vector3(cx, 5.35f, cz), new Vector3(w, 0.3f, d),
                    "olive", "camo", 0.15f, 0.15f, collider: false);
            ctx.AddOverhead(N("base_shed_roof_oh"), new Vector3(cx, 5.35f, cz), new Vector3(w, 0.3f, d));
            ctx.Box(N("base_shed_back"), "prop", new Vector3(cx, 1.1f, cz + d / 2f - 0.25f),
                    new Vector3(w, 2.2f, 0.35f), "olive", "olive", 0.15f, 0.3f);
            Crate(cx - w / 2f + 5f, cz + d / 2f - 4f, 0f, "olive");
            Barrels(cx + w / 2f - 5f, cz + d / 2f - 4f);
        }
        Shed(1210f, 405f, 64f, 20f);
        Shed(1405f, 372f, 56f, 20f);

        // ================= parade reviewing stand + flag =================
        ctx.Box("base_review_stand", "prop", new Vector3(778f, 0.6f, 402f), new Vector3(6f, 1.2f, 22f),
                "stone", "stone", 0.15f, 0.3f);
        ctx.Box("base_review_top", "prop", new Vector3(778f, 1.35f, 402f), new Vector3(5f, 0.3f, 20f),
                "concreteDark", "concreteDark", 0.15f, 0.3f);
        foreach (float pz in new[] { 392f, 402f, 412f })
            ctx.Cylinder(N("base_review_post"), "prop", new Vector3(775.5f, 3.1f, pz), 0.09f, 3.2f, "pole", 5);
        ctx.Box("base_review_roof", "sign", new Vector3(778f, 4.85f, 402f), new Vector3(7.5f, 0.25f, 24f),
                "olive", "olive", 0.2f, 0.2f, collider: false);
        ctx.AddOverhead("base_review_roof_oh", new Vector3(778f, 4.85f, 402f), new Vector3(7.5f, 0.25f, 24f));
        ctx.Cylinder("base_parade_flagpole", "prop", new Vector3(1062f, 6f, 402f), 0.08f, 12f, "pole", 6, rTop: 0.05f);
        ctx.Box("base_parade_flag", "sign", new Vector3(1063.5f, 11.2f, 402f), new Vector3(2.8f, 1.7f, 0.08f),
                "tlRed", "tlRed", 0.3f, 0.3f, collider: false);
        ctx.AddOverhead("base_parade_flag_oh", new Vector3(1063.5f, 11.2f, 402f), new Vector3(2.8f, 1.7f, 0.08f));
        Hedge(922f, 479f, 200f, true);
        SignBoard(760f, 330f, 90f);

        // ================= watch towers (4 corners) =================
        void Tower(float x, float z)
        {
            Flat("concreteDark", x, z, 8f, 8f, YA, 0.06f);
            foreach (float ox in new[] { -2.2f, 2.2f })
                foreach (float oz in new[] { -2.2f, 2.2f })
                    ctx.Cylinder(N("base_tower_leg"), "prop", new Vector3(x + ox, 3.5f, z + oz), 0.18f, 7f, "darkMetal", 6);
            foreach (float oy in new[] { 2.2f, 4.6f })                  // cross braces
            {
                ctx.Tube(new Vector3(x - 2.2f, oy, z - 2.2f), new Vector3(x + 2.2f, oy + 1.6f, z - 2.2f), 0.05f, 0.05f, "pole", 4);
                ctx.Tube(new Vector3(x - 2.2f, oy, z + 2.2f), new Vector3(x + 2.2f, oy + 1.6f, z + 2.2f), 0.05f, 0.05f, "pole", 4);
                ctx.Tube(new Vector3(x - 2.2f, oy, z - 2.2f), new Vector3(x - 2.2f, oy + 1.6f, z + 2.2f), 0.05f, 0.05f, "pole", 4);
                ctx.Tube(new Vector3(x + 2.2f, oy, z - 2.2f), new Vector3(x + 2.2f, oy + 1.6f, z + 2.2f), 0.05f, 0.05f, "pole", 4);
            }
            ctx.Box(N("base_tower_floor"), "building", new Vector3(x, 7.1f, z), new Vector3(5.4f, 0.25f, 5.4f),
                    "darkMetal", "darkMetal", 0.2f, 0.2f);
            ctx.Box(N("base_tower_cabin_low"), "building", new Vector3(x, 7.75f, z), new Vector3(4.8f, 1.05f, 4.8f),
                    "olive", "olive", 0.2f, 0.3f);
            ctx.Box(N("base_tower_cabin_glass"), "building", new Vector3(x, 8.95f, z), new Vector3(4.8f, 1.35f, 4.8f),
                    "glass", "darkMetal", 0.3f, 0.3f);
            ctx.Box(N("base_tower_roof"), "sign", new Vector3(x, 9.85f, z), new Vector3(5.8f, 0.28f, 5.8f),
                    "olive", "roof", 0.2f, 0.2f, collider: false);
            ctx.AddOverhead(N("base_tower_roof_oh"), new Vector3(x, 9.85f, z), new Vector3(5.8f, 0.28f, 5.8f));
            ctx.Box(N("base_tower_lamp"), "sign", new Vector3(x, 9.55f, z), new Vector3(0.5f, 0.28f, 0.5f),
                    "lampHead", "darkMetal", 0.5f, 0.5f, collider: false);
            ctx.AddOverhead(N("base_tower_lamp_oh"), new Vector3(x, 9.55f, z), new Vector3(0.5f, 0.28f, 0.5f));
            ctx.AoDisc(x, z, 3.6f);
        }
        Tower(722f, 44f); Tower(1760f, 44f); Tower(722f, 776f); Tower(1760f, 776f);

        // ================= road lamps + misc props =================
        foreach (float x in new[] { 780f, 920f, 1040f, 1180f, 1280f, 1460f }) Lamp(x, 310f, 0f, -1f);
        foreach (float x in new[] { 820f, 1000f, 1200f, 1400f, 1600f, 1700f }) Lamp(x, 490f, 0f, 1f);
        foreach (float x in new[] { 860f, 1150f, 1240f, 1540f, 1640f }) Lamp(x, 65f, 0f, -1f);
        foreach (float z in new[] { 160f, 430f, 660f }) Lamp(746f, z, -1f, 0f);
        foreach (float z in new[] { 160f, 360f }) Lamp(1756f, z, 1f, 0f);
        Lamp(960f, 756f, 0f, -1f); Lamp(1200f, 756f, 0f, -1f);
        Lamp(1530f, 330f, 1f, 0f); Lamp(1690f, 240f, 0f, 1f);
        // hedges / crates / sandbags dressing (clear of lanes & slots)
        Hedge(1089f, 360f, 50f, false);
        Hedge(1450f, 345f, 50f, false);
        Crate(760f, 520f, 0f, "olive"); Crate(1345f, 520f, 10f, "camo");
        Crate(760f, 280f, 0f, "camo"); Barrels(1480f, 80f);
        Sandbags(760f, 640f, 90f); Sandbags(1360f, 700f, 90f);
        SignBoard(1112f, 512f, 0f); SignBoard(1332f, 312f, 90f);

        // ================= stage-4: south-gate connector + patrol road ====
        // The south gate (x=1100, z=20) used to open onto bare grass.
        // NS connector x=1100 z[-30,4] (gate threshold flat covers
        // z[4,20]) meets an EW patrol road z=-30 running west to the
        // ring avenue T-junction (x=580, markings segmented in the
        // Airport file) and east to a turnaround at x=1680, in the
        // grass strip between the base south wall (z=20) and the
        // airport north fence (z=-80). All flat decals on the y=0 east
        // slab: no step, no new physics, gate clear width untouched.
        Flat("concrete", 1123f, -30f, 1154f, 19f, YZ, 0.06f);        // shoulders x[546,1700] z[-39.5,-20.5]
        Flat("asphalt", 1123f, -30f, 1146f, 14f, YR, 0.125f);        // carriageway x[550,1696]
        Flat("sidewalk", 1123f, -18.8f, 1146f, 3.4f, YZ, 1f / 6f);   // north sidewalk
        DiscEllipse("asphalt", 1680f, -30f, 12f, 12f, YR + 0.0002f, 28); // east turnaround
        RingEllipse("paintWhite", 1680f, -30f, 10.6f, 10.6f, 11f, 11f, YP, 28);
        DiscEllipse("asphalt", 1093f, -23f, 6f, 6f, YR + 0.0002f, 20);   // junction corner fillets
        DiscEllipse("asphalt", 1107f, -23f, 6f, 6f, YR + 0.0002f, 20);
        // NS connector carriageway + shoulders (abuts gate threshold)
        Flat("concrete", 1100f, -13f, 19f, 34f, YZ, 0.06f);          // z[-30,4]
        Flat("asphalt", 1100f, -13f, 14f, 34f, YR, 0.125f);
        LineZ("paintWhite", 1093.4f, -23f, 18f, 0.18f, YP);
        LineZ("paintWhite", 1106.6f, -23f, 18f, 0.18f, YP);
        for (float z = -18f; z < 14f; z += 12f) Flat("paintWhite", 1100f, z, 0.18f, 4f, YP, 1f);
        LineX("paintWhite", 1093f, 1100f, -19f, 0.45f, YP);          // stop line, southbound
        BumpZ(-8f, 1093f, 1107f);                                    // speed-bump paint
        // EW markings, segmented clear of both junctions
        foreach (var (mx0, mx1) in new[] { (596f, 1084f), (1116f, 1668f) })
        {
            LineX("paintWhite", mx0, mx1, -36.6f, 0.18f, YP);
            LineX("paintWhite", mx0, mx1, -23.4f, 0.18f, YP);
            for (float x = mx0 + 7f; x < mx1 - 4f; x += 12f)
                Flat("paintWhite", x, -30f, 4f, 0.18f, YP, 1f);
        }
        LineZ("paintWhite", 1086f, -37f, -30f, 0.45f, YP);           // stop line, eastbound
        for (float off = -6.4f; off < 7f; off += 1.6f)               // zebra east of junction
            Flat("paintWhite", 1122f, -30f + off, 2.5f, 0.8f, YP, 1f);
        // lamps, trees, hedges, signs along the connector/patrol road
        int s4seed = 41;
        for (float x = 650f; x <= 1630f; x += 90f)
        {
            if (Mathf.Abs(x - 1100f) < 60f) continue;
            bool north = ((int)((x - 650f) / 90f) % 2) == 0;
            Lamp(x, north ? -19.6f : -40.4f, 0f, north ? -1f : 1f, 8f);
        }
        Lamp(1088.6f, -2f, 1f, 0f, 8f); Lamp(1111.4f, -14f, -1f, 0f, 8f);
        for (float x = 640f; x <= 1660f; x += 85f)
        {
            if (Mathf.Abs(x - 1100f) < 45f) continue;
            S4Tree(ctx, x, -13.2f, 1.1f, s4seed++);
        }
        for (float x = 720f; x <= 1620f; x += 115f)
        {
            if (Mathf.Abs(x - 1100f) < 45f) continue;
            S4Tree(ctx, x, -47f, 1.15f, s4seed++);
        }
        for (float x = 760f; x <= 1600f; x += 160f) Hedge(x, -54f, 120f, true);
        Flat("concreteDark", 1150f, -60f, 1150f, 1.4f, YZ, 0.06f);   // drainage ditch line
        SignBoard(1084f, -15f, 180f); SignBoard(1117f, -44f, 0f); SignBoard(1662f, -15f, 180f);
        foreach (float bz in new[] { -38f, -30f, -22f }) Bollard(1691f, bz);
        foreach (float rz in new[] { -12f, 0f, 12f })
        {
            Bollard(1091.2f, rz); Bollard(1108.8f, rz);
        }

        // ================= stage-4: fighter apron / court / trees ========
        // GPU carts + cables west of the fighter slots (corridor
        // z[625,695] stays flat-paint only), cones at wingtips/nose.
        foreach (float fz in new[] { 610f, 710f })
        {
            float gz = fz < 660f ? 588f : 732f;
            ctx.Box(N("base_gpu"), "prop", new Vector3(1472f, 0.68f, gz), new Vector3(2.3f, 1.1f, 1.45f),
                    "yellow", "darkMetal", 0.2f, 0.2f);
            ctx.Tube(new Vector3(1473f, 0.3f, gz), new Vector3(1496f, 0.12f, (gz + fz) / 2f),
                     0.05f, 0.05f, "tyre", 5);
            ctx.Tube(new Vector3(1496f, 0.12f, (gz + fz) / 2f), new Vector3(1516f, 0.9f, fz - 3f),
                     0.05f, 0.05f, "tyre", 5);
            ctx.AoDisc(1472f, gz, 1.7f);
            S4Cone(ctx, 1517f, fz - 6.6f); S4Cone(ctx, 1517f, fz + 6.6f);
            S4Cone(ctx, 1530.5f, fz);
            foreach (float cz2 in new[] { fz - 1.9f, fz + 1.9f })
                ctx.Box(N("base_chock"), "prop", new Vector3(1518f, 0.14f, cz2),
                        new Vector3(0.5f, 0.28f, 0.3f), "yellow", "yellow", 0.3f, 0.3f);
        }
        S4Cone(ctx, 1460f, 546.5f); S4Cone(ctx, 1460f, 589.5f);      // C-130 wingtips
        Crate(1445f, 585f, 0f, "olive"); Crate(1445f, 735f, 10f, "camo");
        Barrels(1438f, 600f); Barrels(1438f, 720f);
        // basketball hoops + benches on the drill/court slab
        foreach (var (hz, hdir) in new[] { (274f, 1f), (376f, -1f) })
        {
            ctx.Cylinder(N("base_hoop_pole"), "prop", new Vector3(1706f, 1.95f, hz), 0.11f, 3.9f, "pole", 7);
            ctx.Tube(new Vector3(1706f, 3.85f, hz), new Vector3(1706f, 3.62f, hz + hdir * 1.1f),
                     0.06f, 0.06f, "pole", 5);
            ctx.Box(N("base_backboard"), "sign", new Vector3(1706f, 3.45f, hz + hdir * 1.15f),
                    new Vector3(1.8f, 1.05f, 0.08f), "white", "white", 0.3f, 0.3f, collider: false);
            ctx.WallQuad(new Vector3(1706f, 3.35f, hz + hdir * 1.2f), 0.6f, 0.45f,
                         hdir > 0 ? 180f : 0f, "tlRed");
            ctx.Cylinder(N("base_hoop_rim"), "prop", new Vector3(1706f, 3.02f, hz + hdir * 1.48f),
                         0.24f, 0.05f, "tlRed", 10, collider: false);
            ctx.AddOverhead(N("base_hoop_oh"), new Vector3(1706f, 3.45f, hz + hdir * 1.3f),
                            new Vector3(1.9f, 1.15f, 0.9f));
            ctx.AoDisc(1706f, hz, 1.1f);
        }
        foreach (var (bx, bz, byaw) in new[] { (1684f, 300f, 90f), (1684f, 350f, 90f),
                                                (1560f, 428f, 0f), (1660f, 428f, 0f),
                                                (1524f, 330f, 0f), (1062f, 330f, 0f) })
        {
            ctx.AddBoxCollider(N("base_bench_col"), "prop", new Vector3(bx, 0.48f, bz),
                               new Vector3(2.4f, 0.96f, 0.65f), byaw);
            ctx.RotBox(N("base_bench"), "prop", new Vector3(bx, 0.48f, bz),
                       new Vector3(2.4f, 0.14f, 0.6f), byaw, "olive", "olive", 0.2f, 0.2f, collider: false);
            float brad = byaw * Mathf.Deg2Rad;
            ctx.RotBox(N("base_bench_back"), "prop",
                       new Vector3(bx + Mathf.Sin(brad) * 0.26f, 0.85f, bz + Mathf.Cos(brad) * 0.26f),
                       new Vector3(2.4f, 0.5f, 0.1f), byaw, "olive", "olive", 0.2f, 0.2f, collider: false);
            foreach (float lx in new[] { -0.95f, 0.95f })
                ctx.RotBox(N("base_bench_leg"), "prop",
                           new Vector3(bx + Mathf.Cos(brad) * lx, 0.22f, bz - Mathf.Sin(brad) * lx),
                           new Vector3(0.14f, 0.44f, 0.55f), byaw, "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
            ctx.AoDisc(bx, bz, 1.6f);
        }
        foreach (var (tx, tz) in new[] { (1742f, 280f), (1742f, 340f), (1742f, 400f),
                                         (1548f, 428f), (1672f, 428f), (1508f, 416f),
                                         (770f, 486f), (1074f, 486f), (760f, 318f) })
            S4Tree(ctx, tx, tz, 1.1f, s4seed++);

        // ================= stage-4: oil depot detail =====================
        foreach (float tx in new[] { 812f, 900f })
        {
            // roof railing ring + posts (tank r=15, top y=8)
            for (int i = 0; i < 16; i++)
            {
                float a0 = i * Mathf.PI * 2f / 16f, a1 = (i + 1) * Mathf.PI * 2f / 16f;
                ctx.Tube(new Vector3(tx + Mathf.Cos(a0) * 14.5f, 8.95f, 722f + Mathf.Sin(a0) * 14.5f),
                         new Vector3(tx + Mathf.Cos(a1) * 14.5f, 8.95f, 722f + Mathf.Sin(a1) * 14.5f),
                         0.035f, 0.035f, "pole", 4);
                if (i % 2 == 0)
                    ctx.Cylinder(N("base_tank_rail_post"), "prop",
                                 new Vector3(tx + Mathf.Cos(a0) * 14.5f, 8.45f, 722f + Mathf.Sin(a0) * 14.5f),
                                 0.04f, 0.95f, "pole", 4, collider: false);
            }
            ctx.AddOverhead(N("base_tank_rail_oh"), new Vector3(tx, 8.6f, 722f), new Vector3(29.4f, 1.1f, 29.4f));
            // access ladder on the south face + safety hoops hint
            foreach (float lx in new[] { tx - 0.35f, tx + 0.35f })
                ctx.Tube(new Vector3(lx, 0.2f, 706.6f), new Vector3(lx, 8.6f, 706.6f), 0.045f, 0.045f, "pole", 5);
            for (float ry = 0.6f; ry < 8.4f; ry += 0.55f)
                ctx.Box(N("base_ladder_rung"), "prop", new Vector3(tx, ry, 706.6f),
                        new Vector3(0.7f, 0.06f, 0.06f), "pole", "pole", 0.3f, 0.3f, collider: false);
            ctx.AddBoxCollider(N("base_ladder_col"), "prop", new Vector3(tx, 4.3f, 706.6f),
                               new Vector3(0.85f, 8.6f, 0.3f));
            // level gauge board + hazard sign on the bund wall
            ctx.WallQuad(new Vector3(tx + 10.6f, 4.2f, 711.4f), 0.7f, 6.4f, 45f, "white");
            ctx.WallQuad(new Vector3(tx, 0.62f, 695.75f), 1.6f, 0.85f, 0f, "signBase");
        }
        // elevated pipe bridge between the tanks + valve wheels + monitor
        ctx.Tube(new Vector3(826f, 2.7f, 716f), new Vector3(886f, 2.7f, 716f), 0.22f, 0.22f, "pole", 7);
        foreach (float px in new[] { 838f, 856f, 874f })
            ctx.Cylinder(N("base_pipe_support"), "prop", new Vector3(px, 1.35f, 716f), 0.11f, 2.7f, "darkMetal", 6);
        ctx.AddOverhead("base_pipe_bridge_oh", new Vector3(856f, 2.7f, 716f), new Vector3(60f, 0.5f, 0.5f));
        foreach (float vx in new[] { 848f, 862f })
        {
            ctx.Cylinder(N("base_valve_stem"), "prop", new Vector3(vx, 0.55f, 703f), 0.09f, 1.1f, "pole", 6);
            ctx.Cylinder(N("base_valve"), "prop", new Vector3(vx, 1.15f, 703f), 0.34f, 0.09f, "tlRed", 10, collider: false);
        }
        ctx.Cylinder("base_foam_monitor", "prop", new Vector3(855f, 0.8f, 694f), 0.14f, 1.6f, "tlRed", 7);
        ctx.Tube(new Vector3(855f, 1.6f, 694f), new Vector3(855f, 1.95f, 695.6f), 0.09f, 0.06f, "tlRed", 6);
    }
}
