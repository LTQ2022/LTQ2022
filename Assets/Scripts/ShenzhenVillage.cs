using System.Collections.Generic;
using UnityEngine;

// =====================================================================
// 深城 urban-village houses (握手楼) and low commercial blocks, built from
// real geometry modules: recessed windows with glass, burglar-bar cages,
// hanging AC units, small balconies, ground-floor shops (5.5 m) with roller
// shutters or lit interiors and sign boards, parapet, stair house and water
// tank. Textures: the shared building atlas Tex/sz_bld_rs (2048 x 1024,
// Tools/shenzhen/prep_tevy.py): swatches from the tevy.dev CC0 models in the
// left half (R_* rects below, measured on the atlas), tiling wall columns
// (ceramic tile / plaster, 4 m x 8 m, wrap vertically) in the right half.
//
// Houses: one shared mesh per variant (bays x depth bays x floors x wall
// style), one renderer per slot inside the 100 m house LOD cell (near);
// beyond it a "lite" version of the same layout (flat walls + flush window
// quads, ~150 tris) merged into the far chunks. Shops/low blocks: the same
// modules merged per LOD cell (near) + lite far.
// =====================================================================
public static partial class ShenzhenBuilder
{
    // ---- atlas rects (u0, v0, u1, v1); left half pixel boxes of the 1024-high atlas: u = x/2048, v = 1 - y/1024
    struct UvR { public float u0, v0, u1, v1; public UvR(float a, float b, float c, float d) { u0 = a; v0 = b; u1 = c; v1 = d; } }
    static UvR Px(int x0, int y0, int x1, int y1)
    {
        const float i = 2f;   // inset (px) against bleeding
        return new UvR((x0 + i) / 2048f, 1f - (y1 - i) / 1024f, (x1 - i) / 2048f, 1f - (y0 + i) / 1024f);
    }
    static readonly UvR R_GlassA = Px(2, 840, 46, 896), R_GlassB = Px(48, 840, 96, 896);
    static readonly UvR R_Curtain = Px(98, 840, 158, 896), R_Curtain2 = Px(160, 840, 188, 896);
    static readonly UvR R_Ac = Px(196, 840, 276, 896), R_AcBig = Px(280, 840, 386, 896);
    static readonly UvR R_Conc = Px(388, 844, 466, 896), R_Dark = Px(526, 844, 576, 896);
    static readonly UvR R_White = Px(688, 844, 740, 896), R_Blue = Px(796, 844, 864, 896);
    static readonly UvR R_Metal = Px(530, 941, 592, 1024), R_ShutterL = Px(460, 941, 528, 1024), R_ShutterD = Px(735, 954, 803, 1024);
    static readonly UvR R_Door = Px(308, 922, 356, 1024), R_Frost = Px(875, 954, 943, 1024);
    static readonly UvR R_ShopIn = Px(448, 698, 556, 790), R_ShopGlass = Px(442, 600, 588, 667), R_DoorDark = Px(602, 700, 648, 781);
    static readonly UvR R_ShutterL2 = Px(16, 585, 86, 667), R_ShutterD2 = Px(232, 597, 302, 667);
    static readonly UvR[] R_Signs =
    {
        Px(292, 485, 450, 509), Px(458, 485, 552, 509), Px(692, 485, 766, 509), Px(774, 485, 850, 509),
        Px(858, 485, 932, 509), Px(940, 485, 1016, 509), Px(740, 605, 866, 663), Px(874, 605, 944, 663)
    };
    static readonly UvR[] R_SignSq = { Px(4, 517, 74, 574), Px(82, 517, 152, 574), Px(160, 517, 230, 574), Px(238, 517, 308, 574), Px(159, 595, 227, 664) };
    static readonly UvR[] R_SignV = { Px(848, 708, 874, 790), Px(884, 708, 908, 790), Px(918, 708, 946, 790), Px(952, 708, 980, 790), Px(986, 708, 1016, 790) };
    const float WallColTile = 0.5f, WallColPlaster = 0.75f, WallColW = 4f, WallColH = 8f;

    // ---- module dimensions (metres, real scale)
    const float VGround = 5.5f;     // ground-floor shops
    const float VFloor = 3.0f;      // upper floors
    const float VParapet = 1.1f;
    const float VBay = 3.2f;

    static Acc s_sink;              // != null: Get() writes here (shared variant meshes)

    class VSpec
    {
        public float hx, hz;            // half footprint
        public int[] bays = new int[4]; // per face (0 back +fwd, 1 front -fwd, 2 right, 3 left)
        public int floors;              // upper floors
        public float wallU;             // wall column (tile / plaster)
        public Color32 wall, accent;
        public int seed;
        public bool shopsAllSides;      // commercial block: shops on every face
        public int shopMask;            // houses: extra faces with ground-floor shops (bit f; face 1 always)
        public bool balconies;
        public float cageP, acP;
    }

    static float VTop(VSpec sp) { return VGround + sp.floors * VFloor; }

    // quad o, o+ax*w, o+ax*w+ay*h, o+ay*h with an atlas rect
    static void RQ(Vector3 o, Vector3 ax, Vector3 ay, float w, float h, UvR r, Vector3 facing, Color32 c)
    {
        if (w < 0.005f || h < 0.005f) return;
        QuadUV(Bucket.Rs, o, o + ax * w, o + ax * w + ay * h, o + ay * h,
               new Vector2(r.u0, r.v0), new Vector2(r.u1, r.v0), new Vector2(r.u1, r.v1), new Vector2(r.u0, r.v1), facing, c);
    }

    // wall rectangle on a face plane: s0..s1 along t, y0..y1, tiled from the wall column (split <= 4 m)
    static void VWall(Vector3 c, Vector3 t, Vector3 n, float s0, float s1, float y0, float y1, VSpec sp, Color32 col)
    {
        if (s1 - s0 < 0.005f || y1 - y0 < 0.005f) return;
        var up = Vector3.up;
        float a = s0;
        while (a < s1 - 0.005f)
        {
            float b = Mathf.Min(s1, a + WallColW - 0.05f);
            float phase = Mathf.Abs(a) % 1.6f;                // breaks the repeat between pieces
            float u0 = sp.wallU + 0.004f + phase / WallColW * 0.25f;
            float u1 = u0 + (b - a) / WallColW * 0.25f;
            if (u1 > sp.wallU + 0.246f) { u0 -= u1 - (sp.wallU + 0.246f); u1 = sp.wallU + 0.246f; }
            QuadUV(Bucket.Rs, c + t * a + up * y0, c + t * b + up * y0, c + t * b + up * y1, c + t * a + up * y1,
                   new Vector2(u0, y0 / WallColH), new Vector2(u1, y0 / WallColH), new Vector2(u1, y1 / WallColH), new Vector2(u0, y1 / WallColH), n, col);
            a = b;
        }
    }

    // box (centre, half extents along t/up/n) with one rect on every face (front = +n face gets 'front')
    static void RBox(Vector3 ctr, Vector3 t, Vector3 n, float ht, float hy, float hn, UvR front, UvR side, Color32 c, bool bottom = true, bool top = true)
    {
        var up = Vector3.up;
        RQ(ctr - t * ht - up * hy + n * hn, t, up, 2 * ht, 2 * hy, front, n, c);
        RQ(ctr + t * ht - up * hy - n * hn, n, up, 2 * hn, 2 * hy, side, t, c);
        RQ(ctr - t * ht - up * hy + n * hn, -n, up, 2 * hn, 2 * hy, side, -t, c);
        if (top) RQ(ctr - t * ht + up * hy - n * hn, t, n, 2 * ht, 2 * hn, side, up, c);
        if (bottom) RQ(ctr - t * ht - up * hy - n * hn, t, n, 2 * ht, 2 * hn, side, -up, c);
    }

    static float VH(VSpec sp, int k) { return Hash01(sp.seed * 977 + k * 131); }

    // ---------------------------------------------------------------- one face
    static void VFace(int f, Vector3 b, Vector3 right, Vector3 fwd, VSpec sp, bool lite)
    {
        Vector3 c, t, n; float halfW;
        FaceFrame(f, b, right, fwd, sp.hx, sp.hz, out c, out t, out n, out halfW);
        var up = Vector3.up;
        int nb = Mathf.Max(1, sp.bays[f]);
        float bw = 2f * halfW / nb;
        float top = VTop(sp);
        bool front = f == 1;
        bool shops = front || sp.shopsAllSides || ((sp.shopMask >> f) & 1) != 0;
        bool side = f >= 2 && !sp.shopsAllSides;
        float pier = Mathf.Clamp(bw * 0.18f, 0.35f, 0.9f);
        var wallC = sp.wall;
        var white = White;

        // ---------------- ground floor (0 .. VGround)
        for (int i = 0; i < nb; i++)
        {
            float s0 = -halfW + i * bw, s1 = s0 + bw;
            int h = sp.seed * 131 + f * 977 + i * 31;
            if (shops)
            {
                // shop: opening 0..3.6 m (recessed 0.25 m), wall 3.6..VGround, sign board 3.75..4.95 m
                float o0 = s0 + 0.18f, o1 = s1 - 0.18f, oh = 3.6f, rd = lite ? 0f : 0.25f;
                VWall(c, t, n, s0, o0, 0f, VGround, sp, wallC);
                VWall(c, t, n, o1, s1, 0f, VGround, sp, wallC);
                VWall(c, t, n, o0, o1, oh, VGround, sp, wallC);
                float r = Hash01(h + 1);
                Vector3 inner = c - n * rd;
                if (r < 0.35f)
                    RQ(inner + t * o0, t, up, o1 - o0, oh, Hash01(h + 2) < 0.5f ? R_ShutterL : (Hash01(h + 2) < 0.75f ? R_ShutterL2 : R_ShutterD2), n, white);
                else
                {
                    // shopfront: glass with the interior, a door panel in one corner
                    RQ(inner + t * o0, t, up, o1 - o0, oh, r < 0.7f ? R_ShopIn : R_ShopGlass, n, white);
                    if (!lite) RQ(inner + n * 0.01f + t * (o1 - 1.0f), t, up, 0.9f, 2.2f, R_DoorDark, n, white);
                }
                if (!lite)
                {
                    RQ(c + t * o0, -n, up, rd, oh, R_Conc, t, wallC);                    // reveals
                    RQ(c + t * o1, -n, up, rd, oh, R_Conc, -t, wallC);
                    RQ(c + t * o0 + up * oh - n * rd, t, n, o1 - o0, rd, R_Conc, -up, wallC);
                }
                // sign board (protrudes 0.15 m), sometimes a vertical blade sign on the pier
                var sg = R_Signs[(int)(Hash01(h + 3) * R_Signs.Length) % R_Signs.Length];
                if (Hash01(h + 4) < 0.25f) sg = R_SignSq[(int)(Hash01(h + 5) * R_SignSq.Length) % R_SignSq.Length];
                if (lite) RQ(c + n * 0.03f + t * (s0 + 0.1f) + up * 3.75f, t, up, bw - 0.2f, 1.2f, sg, n, white);
                else
                {
                    RBox(c + n * 0.075f + t * ((s0 + s1) * 0.5f) + up * 4.35f, t, n, bw * 0.5f - 0.1f, 0.6f, 0.075f, sg, R_Metal, white);
                    if (Hash01(h + 6) < 0.3f)
                    {
                        var sv = R_SignV[(int)(Hash01(h + 7) * R_SignV.Length) % R_SignV.Length];
                        RBox(c + n * 0.55f + t * s0 + up * 7.2f, n, t, 0.4f, 1.6f, 0.06f, sv, R_Metal, white);
                    }
                }
            }
            else
            {
                VWall(c, t, n, s0, s1, 0f, VGround, sp, wallC);
                if (f == 0 && i == nb / 2)
                    RQ(c + n * 0.02f + t * ((s0 + s1) * 0.5f - 0.5f), t, up, 1.0f, 2.2f, R_Door, n, white);   // back door 1.0 x 2.2 m
                else if (!side && Hash01(h + 8) < 0.5f)
                    RQ(c + n * 0.02f + t * (s0 + 0.5f), t, up, bw - 1.0f, 2.6f, Hash01(h + 9) < 0.5f ? R_ShutterL : R_ShutterD, n, white);
            }
        }
        // slab band over the ground floor
        if (!lite) RBox(c + n * 0.05f + up * (VGround - 0.1f), t, n, halfW, 0.12f, 0.05f, R_Conc, R_Conc, sp.accent);

        // ---------------- upper floors
        float sill = 0.9f, wh = side ? 1.2f : 1.5f;
        for (int i = 0; i < nb; i++)
        {
            float s0 = -halfW + i * bw, s1 = s0 + bw;
            bool winCol = !side || (i % 2 == 1) || nb == 1;
            bool balc = sp.balconies && front && nb >= 3 && i == nb / 2;
            if (!winCol)
            {
                VWall(c, t, n, s0, s1, VGround, top, sp, wallC);
                continue;
            }
            float ow = balc ? Mathf.Min(bw - 0.6f, 2.4f) : Mathf.Min(bw - 2f * pier, side ? 1.0f : 1.6f);
            float o0 = (s0 + s1) * 0.5f - ow * 0.5f, o1 = o0 + ow;
            float sl = balc ? 0f : sill, hh = balc ? 2.3f : wh;
            // piers full height, spandrels merged between floors
            VWall(c, t, n, s0, o0, VGround, top, sp, wallC);
            VWall(c, t, n, o1, s1, VGround, top, sp, wallC);
            float prev = VGround;
            for (int k = 0; k < sp.floors; k++)
            {
                float y0 = VGround + k * VFloor;
                VWall(c, t, n, o0, o1, prev, y0 + sl, sp, wallC);
                prev = y0 + sl + hh;
                int h = sp.seed * 7919 + f * 613 + i * 97 + k * 17;
                var glass = Hash01(h) < 0.45f ? R_GlassA : (Hash01(h) < 0.7f ? R_Curtain : (Hash01(h) < 0.85f ? R_GlassB : R_Curtain2));
                if (lite)
                {
                    RQ(c + n * 0.03f + t * o0 + up * (y0 + sl), t, up, ow, hh, glass, n, white);
                    continue;
                }
                float rd = balc ? 0.1f : 0.14f;
                Vector3 inner = c - n * rd;
                RQ(inner + t * o0 + up * (y0 + sl), t, up, ow, hh, balc ? R_ShopGlass : glass, n, white);
                RQ(c + t * o0 + up * (y0 + sl), -n, up, rd, hh, R_Conc, t, wallC);
                RQ(c + t * o1 + up * (y0 + sl), -n, up, rd, hh, R_Conc, -t, wallC);
                RQ(c + t * o0 + up * (y0 + sl + hh) - n * rd, t, n, ow, rd, R_Conc, -up, wallC);
                if (balc)
                {
                    // 0.9 m balcony slab + 1.05 m railing (front + sides)
                    float bd = 0.9f;
                    RBox(c + n * (bd * 0.5f) + t * ((s0 + s1) * 0.5f) + up * (y0 - 0.06f), t, n, bw * 0.5f - 0.15f, 0.08f, bd * 0.5f, R_Conc, R_Conc, sp.accent);
                    Vector3 rb = c + n * (bd - 0.02f) + up * (y0 + 0.02f);
                    RQ(rb + t * (s0 + 0.15f), t, up, bw - 0.3f, 1.05f, R_Metal, n, white);
                    RQ(rb + t * (s0 + 0.15f), -n, up, bd - 0.02f, 1.05f, R_Metal, -t, white);
                    RQ(rb + t * (s1 - 0.15f), -n, up, bd - 0.02f, 1.05f, R_Metal, t, white);
                    continue;
                }
                // burglar-bar cage (防盗网): bars + top/bottom plates, 0.22 m out
                if (VH(sp, h + 1) < sp.cageP)
                {
                    float cd = 0.22f, ytop = y0 + sl + hh + 0.08f, ybot = y0 + sl - 0.08f;
                    Vector3 cf = c + n * cd;
                    int bars = Mathf.Max(3, Mathf.RoundToInt(ow / 0.4f));
                    for (int q = 0; q <= bars; q++)
                    {
                        float sx = o0 - 0.05f + (ow + 0.1f) * q / bars;
                        RQ(cf + t * (sx - 0.015f) + up * ybot, t, up, 0.03f, ytop - ybot, R_Metal, n, white);
                    }
                    RQ(cf + t * (o0 - 0.05f) + up * (ytop - 0.03f), t, up, ow + 0.1f, 0.03f, R_Metal, n, white);
                    RQ(c + t * (o0 - 0.05f) + up * ytop, t, n, ow + 0.1f, cd, R_Metal, up, white);
                    RQ(c + t * (o0 - 0.05f) + up * ybot, t, n, ow + 0.1f, cd, R_Metal, -up, white);
                }
                // hanging split-AC outdoor unit under the window (0.8 x 0.55 x 0.3 m)
                if (!side && VH(sp, h + 2) < sp.acP)
                {
                    float ax = (VH(sp, h + 3) < 0.5f ? o0 + 0.45f : o1 - 0.45f);
                    RBox(c + n * 0.17f + t * ax + up * (y0 + sl - 0.42f), t, n, 0.4f, 0.27f, 0.15f, R_Ac, R_White, white, true, false);
                }
            }
            VWall(c, t, n, o0, o1, prev, top, sp, wallC);
        }
        // parapet outer face
        VWall(c, t, n, -halfW, halfW, top, top + VParapet, sp, wallC);
    }

    // ---------------------------------------------------------------- roof
    static void VRoof(Vector3 b, Vector3 right, Vector3 fwd, VSpec sp, bool lite)
    {
        var up = Vector3.up;
        float top = VTop(sp);
        Vector3 rc = b + up * top;
        float hx = sp.hx, hz = sp.hz;
        RQ(rc - right * hx - fwd * hz + up * 0.02f, right, fwd, 2 * hx, 2 * hz, R_Conc, up, sp.wall);
        if (lite) return;
        const float T = 0.18f;
        // parapet cap + inner faces
        RQ(rc - right * hx - fwd * hz + up * VParapet, right, fwd, 2 * hx, T, R_Conc, up, sp.accent);
        RQ(rc - right * hx + fwd * (hz - T) + up * VParapet, right, fwd, 2 * hx, T, R_Conc, up, sp.accent);
        RQ(rc - right * hx - fwd * hz + up * VParapet, fwd, right, 2 * hz, T, R_Conc, up, sp.accent);
        RQ(rc + right * (hx - T) - fwd * hz + up * VParapet, fwd, right, 2 * hz, T, R_Conc, up, sp.accent);
        RQ(rc - right * hx - fwd * (hz - T), right, up, 2 * hx, VParapet, R_Conc, fwd, sp.wall);
        RQ(rc - right * hx + fwd * (hz - T), right, up, 2 * hx, VParapet, R_Conc, -fwd, sp.wall);
        RQ(rc - right * (hx - T) - fwd * hz, fwd, up, 2 * hz, VParapet, R_Conc, right, sp.wall);
        RQ(rc + right * (hx - T) - fwd * hz, fwd, up, 2 * hz, VParapet, R_Conc, -right, sp.wall);
        if (sp.shopsAllSides) return;
        // stair house (2.6 m) with a door, water tank on a stand (stainless or blue PE)
        float sx = Mathf.Min(1.6f, hx * 0.35f), sz = Mathf.Min(1.8f, hz * 0.4f);
        Vector3 sc = rc + right * (hx * 0.35f) + fwd * (hz * 0.25f) + up * 1.3f;
        RBox(sc, right, -fwd, sx, 1.3f, sz, R_Conc, R_Conc, sp.wall, false);
        RQ(sc - right * 0.45f - up * 1.3f - fwd * (sz + 0.02f), right, up, 0.9f, 2.1f, R_Door, -fwd, White);
        bool steel = Hash01(sp.seed + 41) < 0.6f;
        var tk = steel ? R_Metal : R_Blue;
        float tr = 0.75f, th = 1.6f;
        Vector3 tc = sc + up * 1.3f + right * (sx * 0.2f);
        const int seg = 8;
        for (int k = 0; k < seg; k++)
        {
            float a0 = k * Mathf.PI * 2f / seg, a1 = (k + 1) * Mathf.PI * 2f / seg;
            Vector3 d0 = right * Mathf.Cos(a0) + fwd * Mathf.Sin(a0), d1 = right * Mathf.Cos(a1) + fwd * Mathf.Sin(a1);
            QuadUV(Bucket.Rs, tc + d0 * tr, tc + d1 * tr, tc + d1 * tr + up * th, tc + d0 * tr + up * th,
                   new Vector2(tk.u0, tk.v0), new Vector2(tk.u1, tk.v0), new Vector2(tk.u1, tk.v1), new Vector2(tk.u0, tk.v1), (d0 + d1).normalized, White);
            Tri(Bucket.Rs, tc + up * th, tc + d0 * tr + up * th, tc + d1 * tr + up * th, up, White);
        }
    }

    // far LOD face (beyond the 100 m house cells): ONE wall quad (the wall column stretched
    // across the face; at this range the tile pattern is below a pixel, only its colour shows)
    // + window / shopfront / sign quads 3 cm proud of it. ~100-200 tris per house.
    static void VFaceLite(int f, Vector3 b, Vector3 right, Vector3 fwd, VSpec sp)
    {
        Vector3 c, t, n; float halfW;
        FaceFrame(f, b, right, fwd, sp.hx, sp.hz, out c, out t, out n, out halfW);
        var up = Vector3.up;
        int nb = Mathf.Max(1, sp.bays[f]);
        float bw = 2f * halfW / nb;
        float top = VTop(sp) + VParapet;
        bool shops = f == 1 || sp.shopsAllSides || ((sp.shopMask >> f) & 1) != 0;
        bool side = f >= 2 && !sp.shopsAllSides;
        float u0 = sp.wallU + 0.004f, u1 = sp.wallU + 0.246f;
        QuadUV(Bucket.Rs, c - t * halfW, c + t * halfW, c + t * halfW + up * top, c - t * halfW + up * top,
               new Vector2(u0, 0f), new Vector2(u1, 0f), new Vector2(u1, top / WallColH), new Vector2(u0, top / WallColH), n, sp.wall);
        var white = White;
        Vector3 cf = c + n * 0.03f;
        float pier = Mathf.Clamp(bw * 0.18f, 0.35f, 0.9f);
        for (int i = 0; i < nb; i++)
        {
            float s0 = -halfW + i * bw, s1 = s0 + bw;
            int h = sp.seed * 131 + f * 977 + i * 31;
            if (shops)
            {
                float o0 = s0 + 0.18f, o1 = s1 - 0.18f;
                float r = Hash01(h + 1);
                UvR fr = r < 0.35f ? (Hash01(h + 2) < 0.5f ? R_ShutterL : (Hash01(h + 2) < 0.75f ? R_ShutterL2 : R_ShutterD2)) : (r < 0.7f ? R_ShopIn : R_ShopGlass);
                RQ(cf + t * o0, t, up, o1 - o0, 3.6f, fr, n, white);
                var sg = R_Signs[(int)(Hash01(h + 3) * R_Signs.Length) % R_Signs.Length];
                if (Hash01(h + 4) < 0.25f) sg = R_SignSq[(int)(Hash01(h + 5) * R_SignSq.Length) % R_SignSq.Length];
                RQ(cf + n * 0.05f + t * (s0 + 0.1f) + up * 3.75f, t, up, bw - 0.2f, 1.2f, sg, n, white);
            }
            else if (!side && f == 0 && i == nb / 2)
                RQ(cf + t * ((s0 + s1) * 0.5f - 0.5f), t, up, 1.0f, 2.2f, R_Door, n, white);
            // upper floors: one window per bay and floor (same layout as the near mesh)
            bool winCol = !side || (i % 2 == 1) || nb == 1;
            if (!winCol) continue;
            bool balc = sp.balconies && f == 1 && nb >= 3 && i == nb / 2;
            float ow = balc ? Mathf.Min(bw - 0.6f, 2.4f) : Mathf.Min(bw - 2f * pier, side ? 1.0f : 1.6f);
            float w0 = (s0 + s1) * 0.5f - ow * 0.5f;
            float sl = balc ? 0f : 0.9f, hh = balc ? 2.3f : (side ? 1.2f : 1.5f);
            for (int k = 0; k < sp.floors; k++)
            {
                float y0 = VGround + k * VFloor;
                int hk = sp.seed * 7919 + f * 613 + i * 97 + k * 17;
                var glass = balc ? R_ShopGlass : (Hash01(hk) < 0.45f ? R_GlassA : (Hash01(hk) < 0.7f ? R_Curtain : (Hash01(hk) < 0.85f ? R_GlassB : R_Curtain2)));
                RQ(cf + t * w0 + up * (y0 + sl), t, up, ow, hh, glass, n, white);
            }
        }
    }

    static void VBuild(Vector3 b, Vector3 right, Vector3 fwd, VSpec sp, bool lite)
    {
        if (lite)
        {
            for (int f = 0; f < 4; f++) VFaceLite(f, b, right, fwd, sp);
            RQ(b + Vector3.up * (VTop(sp) + 0.02f) - right * sp.hx - fwd * sp.hz, right, fwd, 2 * sp.hx, 2 * sp.hz, R_Conc, Vector3.up, sp.wall);
            return;
        }
        for (int f = 0; f < 4; f++) VFace(f, b, right, fwd, sp, lite);
        VRoof(b, right, fwd, sp, lite);
    }

    // Tri() maps uv through UvOf (world metres); inside the Rs bucket a tri needs atlas uvs:
    // the tank lids use the concrete swatch centre.
    static Vector2 RsTriUv { get { return new Vector2((R_Conc.u0 + R_Conc.u1) * 0.5f, (R_Conc.v0 + R_Conc.v1) * 0.5f); } }

    // ---------------------------------------------------------------- specs
    static readonly Color32[] VWallTints =
    {
        new Color32(255, 255, 255, 255), new Color32(250, 240, 224, 255), new Color32(246, 232, 226, 255),
        new Color32(232, 236, 238, 255), new Color32(252, 246, 230, 255)
    };
    static readonly Color32[] VAccents =
    {
        new Color32(196, 196, 192, 255), new Color32(170, 120, 100, 255), new Color32(120, 140, 160, 255), new Color32(214, 206, 190, 255)
    };

    static VSpec HouseSpec(int nbF, int nbD, int floors, int style, int shopMask)
    {
        var sp = new VSpec();
        sp.shopMask = shopMask;
        sp.hx = nbF * VBay * 0.5f; sp.hz = nbD * VBay * 0.5f;
        sp.bays[0] = nbF; sp.bays[1] = nbF; sp.bays[2] = nbD; sp.bays[3] = nbD;
        sp.floors = floors;
        sp.seed = nbF * 1000 + nbD * 100 + floors * 10 + style;
        sp.wallU = (style & 1) == 0 ? WallColTile : WallColPlaster;
        sp.wall = White;                               // per-house tint comes from the variant's style below
        sp.wall = VWallTints[(style * 3 + nbF) % VWallTints.Length];
        sp.accent = VAccents[(style + nbD) % VAccents.Length];
        sp.balconies = (style & 2) != 0;
        sp.cageP = 0.55f; sp.acP = 0.5f;
        return sp;
    }

    // urban-village house: 6-9 storeys (5.5 m shop floor + 3.0 m floors), height overrides the layout's
    public static float VillageHeight(int slotId)
    {
        int floors = 5 + Mathf.Min(3, (int)(Hash01(slotId * 53 + 11) * 4f));
        return VGround + floors * VFloor + VParapet;
    }

    class VVariant { public Mesh mesh; }
    static Dictionary<int, VVariant> s_vVariants;
    static int s_vTris;

    static Mesh VillageMesh(int nbF, int nbD, int floors, int style, int shopMask)
    {
        int key = (((nbF * 8 + nbD) * 16 + floors) * 8 + style) * 16 + shopMask;
        VVariant vv;
        if (s_vVariants.TryGetValue(key, out vv)) return vv.mesh;
        var sp = HouseSpec(nbF, nbD, floors, style, shopMask);
        s_sink = new Acc();
        VBuild(Vector3.zero, Vector3.right, Vector3.forward, sp, false);
        var a = s_sink;
        s_sink = null;
        var m = Reg(new Mesh());
        m.name = "SZ_village_" + key;
        if (a.v.Count > 65000) m.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
        m.SetVertices(a.v);
        m.SetNormals(a.n);
        m.SetUVs(0, a.uv);
        m.SetColors(a.c);
        m.SetTriangles(a.t, 0);
        m.RecalculateBounds();
        m.RecalculateTangents();
        m.UploadMeshData(true);
        s_vVariants[key] = new VVariant { mesh = m };
        s_vTris += a.t.Count / 3;
        return m;
    }

    // ---- which face of a house gets the shops: the one looking onto the most open space
    // (a street rather than the 2 m gap to the next house). Footprints of every slot in the
    // layout, collected before the slots are built (the layout's slots are axis-aligned, yaw 0).
    struct Foot { public float x, z, hw, hd; }
    static List<Foot> s_foot;
    static void CollectFootprints(string[] lines)
    {
        s_foot = new List<Foot>(2400);
        foreach (var raw in lines)
        {
            if (raw.Length < 2 || raw[0] != 'S' || raw[1] != ' ') continue;
            var p = raw.TrimEnd('\r').Split(' ');
            if (p.Length < 7) continue;
            try { s_foot.Add(new Foot { x = F(p[3]), z = F(p[4]), hw = F(p[5]) * 0.5f, hd = F(p[6]) * 0.5f }); }
            catch (System.Exception) { }
        }
    }

    // clear distance (m, capped at 40) from the footprint's face in direction (dx, dz) to the next slot
    static float Clearance(float x, float z, float hw, float hd, int dx, int dz)
    {
        float best = 40f;
        if (s_foot == null) return best;
        for (int i = 0; i < s_foot.Count; i++)
        {
            var o = s_foot[i];
            if (Mathf.Abs(o.x - x) < 0.01f && Mathf.Abs(o.z - z) < 0.01f) continue;      // itself
            float gap;
            if (dx != 0)
            {
                if (Mathf.Abs(o.z - z) >= o.hd + hd - 0.5f) continue;                 // no overlap along z
                gap = dx > 0 ? (o.x - o.hw) - (x + hw) : (x - hw) - (o.x + o.hw);
            }
            else
            {
                if (Mathf.Abs(o.x - x) >= o.hw + hw - 0.5f) continue;
                gap = dz > 0 ? (o.z - o.hd) - (z + hd) : (z - hd) - (o.z + o.hd);
            }
            if (gap > -0.5f && gap < best) best = Mathf.Max(0f, gap);
        }
        return best;
    }

    // yaw (deg, about the slot) that turns the variant's front (local -z) to the most open side;
    // shopMask: the most open other face, when it looks onto a street (>= 8 m clear), gets shops too (corner houses)
    static float FrontYaw(BuildingSlot s, out int shopMask)
    {
        float hw = s.size.x * 0.5f, hd = s.size.y * 0.5f;
        // world directions: 0 = -z, 1 = +z, 2 = +x, 3 = -x
        float[] yaw = { 0f, 180f, 270f, 90f };
        int[] dx = { 0, 0, 1, -1 }, dz = { -1, 1, 0, 0 };
        var cl = new float[4];
        int bi = 0; float bc = -1f;
        for (int k = 0; k < 4; k++)
        {
            cl[k] = Clearance(s.basePos.x, s.basePos.z, hw, hd, dx[k], dz[k]);
            if (cl[k] > bc + 1.5f) { bc = cl[k]; bi = k; }
        }
        // local face -> world direction for each turn: face 0 (+z local), 2 (+x local), 3 (-x local)
        int[,] map = { { 1, 2, 3 }, { 0, 3, 2 }, { 3, 1, 0 }, { 2, 0, 1 } };   // rows: turn 0, 180, 270, 90
        int[] faces = { 0, 2, 3 };
        shopMask = 0;
        int bj = -1; float bv = 8f;                     // at most one extra shop face (keeps the variant count down)
        for (int j = 0; j < 3; j++) if (cl[map[bi, j]] >= bv) { bv = cl[map[bi, j]]; bj = j; }
        if (bj >= 0) shopMask = 1 << faces[bj];
        return yaw[bi];
    }

    // House slot: shared variant mesh near (100 m LOD cell), lite version merged far.
    static void PlaceVillageHouse(BuildingSlot s, GameObject go)
    {
        int shopMask;
        float turn = FrontYaw(s, out shopMask);
        bool across = turn == 90f || turn == 270f;
        float wF = across ? s.size.y : s.size.x, wD = across ? s.size.x : s.size.y;   // along / across the front
        float yw = (s.yawDeg + turn) * Mathf.Deg2Rad;
        var fwd = new Vector3(Mathf.Sin(yw), 0f, Mathf.Cos(yw));
        var right = new Vector3(fwd.z, 0f, -fwd.x);
        int nbF = Mathf.Clamp(Mathf.RoundToInt(wF / VBay), 2, 6);
        int nbD = Mathf.Clamp(Mathf.RoundToInt(wD / VBay), 2, 5);
        int floors = Mathf.RoundToInt((s.height - VGround - VParapet) / VFloor);
        floors = Mathf.Clamp(floors, 1, 10);
        int style = (int)(Hash01(s.id * 17 + 5) * 4f) & 3;
        if (shopMask != 0) style &= 1;                  // corner houses: no balcony variant (keeps the shared-mesh count down)
        // a shop side on the left (face 3) is the right-side variant mirrored (negative x scale;
        // the atlas material draws both faces, Unity flips the winding for mirrored transforms)
        bool mirror = shopMask == (1 << 3);
        if (mirror) { shopMask = 1 << 2; right = -right; }
        var mesh = VillageMesh(nbF, nbD, floors, style, shopMask);
        float sx = wF / (nbF * VBay), sz = wD / (nbD * VBay);
        var child = new GameObject("SZ_Model_" + s.id.ToString("0000"));
        child.transform.SetParent(go.transform, false);
        child.transform.localRotation = Quaternion.Euler(0f, turn, 0f);
        child.transform.localScale = new Vector3(mirror ? -sx : sx, 1f, sz);
        child.AddComponent<MeshFilter>().sharedMesh = mesh;
        var mr = child.AddComponent<MeshRenderer>();
        mr.sharedMaterial = s_mats[(int)Bucket.Rs];
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
        mr.receiveShadows = true;
        mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbesAndSkybox;
        Cell(s.basePos, LodHouse).near.Add(mr);
        s_res.meshObjects++;
        s_modelRenderers++;
        // far: the same layout, lite, merged into the far chunk of this LOD cell
        var sp = HouseSpec(nbF, nbD, floors, style, shopMask);
        sp.hx = wF * 0.5f; sp.hz = wD * 0.5f;
        s_lodType = LodHouse; s_lodAt = s.basePos;
        VBuild(s.basePos, right, fwd, sp, true);
        s_lodType = 0;
        s_villageHouses++;
    }
    static int s_villageHouses;

    // Low commercial block / podium (shop slots) and the residential fallback: shops on every face,
    // whole floors above, merged per LOD cell (near) + lite far.
    static void VillageBlock(BuildingSlot s, bool residential)
    {
        var fwd = new Vector3(Mathf.Sin(s.yawDeg * Mathf.Deg2Rad), 0f, Mathf.Cos(s.yawDeg * Mathf.Deg2Rad));
        var right = new Vector3(fwd.z, 0f, -fwd.x);
        var sp = new VSpec();
        sp.hx = s.size.x * 0.5f; sp.hz = s.size.y * 0.5f;
        for (int f = 0; f < 4; f++)
        {
            float w = f < 2 ? s.size.x : s.size.y;
            sp.bays[f] = Mathf.Max(1, Mathf.RoundToInt(w / (residential ? VBay : 4.5f)));
        }
        sp.floors = Mathf.Max(1, Mathf.RoundToInt((s.height - VGround - VParapet) / VFloor));
        sp.seed = s.id * 31 + 7;
        int style = (int)(Hash01(s.id * 17 + 5) * 4f) & 3;
        sp.wallU = (style & 1) == 0 ? WallColTile : WallColPlaster;
        sp.wall = VWallTints[(style * 3 + s.id) % VWallTints.Length];
        sp.accent = VAccents[(style + s.id) % VAccents.Length];
        sp.shopsAllSides = !residential;
        sp.balconies = residential;
        sp.cageP = residential ? 0.15f : 0.1f; sp.acP = residential ? 0.5f : 0.35f;
        // near (merged in the house LOD cell) and lite far
        s_lodType = LodHouse; s_lodAt = s.basePos; s_lodNear = true;
        VBuild(s.basePos, right, fwd, sp, false);
        s_lodNear = false;
        VBuild(s.basePos, right, fwd, sp, true);
        s_lodType = 0;
        Cell(s.basePos, LodHouse);
    }
    static bool s_lodNear;
}
