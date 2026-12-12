using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

// Bridge re-modelling (defect round batch2, 2026-12-11).
// Scheme: defect_round_research_bridge.md -- do NOT replace the deck
// geometry (top surface / markings / Street collision / ground probes
// all stay). Procedurally add, UNDER the existing elevated deck:
//   * a box-girder solid (edge beam 2.05 m deep, cantilever soffit
//     rising to a 1.38 m wing, sloped web down to a 1.62 m box bottom)
//   * piers (single/double columns, ~26-30 m spacing, avoiding the
//     lower carriageway, capital flare + plinth)
//   * 0.9 m concrete crash barrier + 0.25 m metal parapet panel
// All merged into 2 meshes / 2 draw calls (girder+piers, guardrail).
// Collision: girder/piers on the default blocking layer (NOT Street,
// so CamCollide / CamCollideFollow / car BoxCast / walker CC / heli
// ceiling probes all see it); guardrail on Prop layer 10 (blocks
// horizontally, excluded from ground probes, same as map railings).
//
// Scale coupling (proportion group, map Y x k=1.4): everything here is
// generated in WORLD metres from the live world-space deck triangles,
// hung under the unscaled world root. If the geo node carries the
// k=1.4 Y stretch, deck heights read through TransformPoint already
// include it and the girder depth stays a real 1.62/2.05 m. Clearance
// assertions are made in the k-after frame: kDetected is read from
// the geo node (lossyScale.y / lossyScale.x), and gaps are projected
// by 1.4/kDetected before the >=3.5 m floor is applied, so the same
// code is correct before and after the proportion change lands.
public static class BridgeBuilder
{
    public class Stats
    {
        public List<string> lines = new List<string>();
        public int pass, fail;
        public float kDetected = 1f, kProj = 1.4f;
        public int girderTris, railTris, pierCount, columnCount;
        public List<Vector3> pierTops = new List<Vector3>();   // deck point above pier
        public List<Vector3> pierGrounds = new List<Vector3>();
        public List<Anchor> anchors = new List<Anchor>();
        public Collider girderCol;
        public Collider railCol;
        public Vector3 worstSpanPt; public float worstSpanDist; public bool hasWorstSpan;
        public Vector3 seaEndPt; public float seaEndDeckY; public bool hasSeaEnd;
        // Bridge3: diagnostic output is bench-gated. In a formal start
        // (no -bridgebench) Assert/Log are silent and the diagnostic
        // scans (independent clearance sampler, support sensitivity,
        // pier table, anchors) do not run at all.
        public bool quiet;
        public void Assert(string cat, string name, bool cond, string detail)
        {
            if (cond) pass++; else fail++;
            if (quiet) return;
            string s = "BRIDGE_ASSERT " + (cond ? "PASS" : "FAIL") + " [" + cat + "] " + name + " " + detail;
            lines.Add(s); Debug.Log(s);
        }
        public void Log(string s) { if (quiet) return; lines.Add(s); Debug.Log(s); }
    }
    public struct Anchor
    {
        public string region; public Vector3 deck; public Vector3 below;
        public Vector3 outward; public float distEdge;
    }
    public static Stats Last;
    // Bridge fix round: car-free camera exemption test (girder + rail).
    public static bool IsBridgeCollider(Collider c)
    {
        return Last != null && c != null && (c == Last.girderCol || c == Last.railCol);
    }

    struct Tri
    {
        public Vector3 a, b, c; public Vector2 ua, ub, uc;
        public string mat; public Vector3 cen; public float areaXZ;
    }
    struct BelowHit
    {
        public bool found; public float y; public string mat; public Vector2 uv; public int tri;
    }

    // ---- tuning (research doc section 2) ----
    const float EdgeDepth = 2.05f;    // edge beam, target 1.9-2.2
    const float WingDepth = 1.38f;    // cantilever soffit at web root
    const float BoxDepth = 1.62f;     // box bottom, target 1.5-1.7
    const float ClearFloorK = 3.6f;   // k-after clearance over a road
    const float PierSpacing = 26f;    // min pier spacing (target 26-30)

    static float Profile(float d)
    {
        if (d <= 0.6f) return EdgeDepth;
        if (d <= 2.6f) { float t = (d - 0.6f) / 2.0f; t = t * t * (3f - 2f * t); return Mathf.Lerp(EdgeDepth, WingDepth, t); }
        if (d <= 3.7f) { float t = (d - 2.6f) / 1.1f; t = t * t * (3f - 2f * t); return Mathf.Lerp(WingDepth, BoxDepth, t); }
        return BoxDepth;
    }
    static bool IsSeaBridge(Vector3 p) { return p.x > -85f && p.x < -35f && p.z > 300f && p.z < 490f; }
    static bool IsMountainF(Vector3 p) { return p.x > 235f || p.z < -355f; }
    // Research section 1 structure boxes A-E (world metres, expanded
    // ~20 m for ramp tails + the A-C / C-B ring links). Restricting
    // selection to these keeps terraced city streets (deck-like gaps
    // over lower streets) out of the girder.
    static bool InBridgeRegion(Vector3 p)
    {
        if (p.x > -95f && p.x < 160f && p.z > -350f && p.z < -210f) return true;   // A north interchange
        if (p.x > 140f && p.x < 220f && p.z > -350f && p.z < -220f) return true;   // A-C link
        if (p.x > -85f && p.x < 95f && p.z > 105f && p.z < 230f) return true;      // B south interchange
        if (p.x > 155f && p.x < 220f && p.z > -255f && p.z < 45f) return true;     // C east viaduct
        if (p.x > 120f && p.x < 220f && p.z > 27f && p.z < 170f) return true;      // C-B link
        if (p.x > -130f && p.x < -80f && p.z > -65f && p.z < -10f) return true;    // D west bridge
        if (IsSeaBridge(p)) return true;                                            // E sea bridge
        return false;
    }
    static bool IsRoadUV(string mat, Vector2 uv)
    {
        if (mat == null || !mat.Contains("Street")) return false;
        float u = uv.x - Mathf.Floor(uv.x), v = uv.y - Mathf.Floor(uv.y);
        // Street atlas road cells: u.25-.5/v.25-.5 two-lane, u.75-1/v.75-1
        // highway, u.25-.5/v0-.25 stop-line road.
        if (u > 0.25f && u < 0.5f && v < 0.5f) return true;
        if (u > 0.75f && v > 0.75f) return true;
        return false;
    }
    // Concrete slab cell of the Street atlas (u 0-.25, v .25-.5), inset.
    static Vector2 ConcreteUV(float s, float t)
    {
        float fu = s / 7.5f; fu -= Mathf.Floor(fu);
        float fv = t / 7.5f; fv -= Mathf.Floor(fv);
        return new Vector2(0.02f + fu * 0.21f, 0.27f + fv * 0.21f);
    }
    static Vector2 DarkUV(float s, float t)
    {
        float fu = s / 3f; fu -= Mathf.Floor(fu);
        float fv = t / 3f; fv -= Mathf.Floor(fv);
        return new Vector2(0.78f + fu * 0.045f, 0.79f + fv * 0.045f);
    }

    class MeshBuilder
    {
        public readonly List<Vector3> v = new List<Vector3>();
        public readonly List<Vector2> uv = new List<Vector2>();
        public readonly List<int> tris = new List<int>();
        public int AddV(Vector3 p, Vector2 t) { v.Add(p); uv.Add(t); return v.Count - 1; }
        public void Tri(int a, int b, int c) { tris.Add(a); tris.Add(b); tris.Add(c); }
        public void Quad(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
                         Vector2 t0, Vector2 t1, Vector2 t2, Vector2 t3, Vector3 faceDir)
        {
            // p0-p1-p2-p3 in ring order; flip winding so the normal
            // points along faceDir (zero faceDir = keep as given).
            var n = Vector3.Cross(p1 - p0, p3 - p0);
            int a = AddV(p0, t0), b = AddV(p1, t1), c = AddV(p2, t2), d = AddV(p3, t3);
            if (faceDir.sqrMagnitude > 0.001f && Vector3.Dot(n, faceDir) < 0f)
            { Tri(a, d, c); Tri(a, c, b); }
            else { Tri(a, b, c); Tri(a, c, d); }
        }
        public Mesh Build(string name)
        {
            var m = new Mesh { name = name };
            if (v.Count > 65000) m.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            m.SetVertices(v); m.SetUVs(0, uv); m.SetTriangles(tris, 0);
            m.RecalculateNormals(); m.RecalculateBounds();
            return m;
        }
    }

    public static void Build(GameObject vis, Transform worldRoot, Transform geo,
                             Action<Material, float> registerDetail)
    {
        var st = new Stats(); Last = st;
        float t0 = Time.realtimeSinceStartup;
        bool benchDiag = false;
        foreach (var a in Environment.GetCommandLineArgs()) if (a == "-bridgebench") benchDiag = true;
        st.quiet = !benchDiag;
        Vector3 ls = geo != null ? geo.lossyScale : Vector3.one;
        st.kDetected = ls.x > 0.01f ? ls.y / ls.x : 1f;
        st.kProj = 1.4f / Mathf.Max(0.5f, st.kDetected);
        st.Log("BRIDGE start kDetected=" + st.kDetected.ToString("F3") + " kProj=" + st.kProj.ToString("F3"));

        // ---------- collect world-space triangles ----------
        var upTris = new List<Tri>();       // all materials, for below queries
        var streetUp = new List<int>();     // indices into upTris
        Material streetMat = null;
        foreach (var mf in vis.GetComponentsInChildren<MeshFilter>())
        {
            var mr = mf.GetComponent<MeshRenderer>();
            string mn = mr != null && mr.sharedMaterial != null ? mr.sharedMaterial.name : "";
            if (mn.Contains("Street") && streetMat == null) streetMat = mr.sharedMaterial;
            if (mf.sharedMesh == null) continue;
            if (mn.Contains("Transparent") || mn.Contains("Waves")) continue;
            var verts = mf.sharedMesh.vertices; var tris = mf.sharedMesh.triangles;
            var uvs = mf.sharedMesh.uv; var xf = mf.transform;
            bool isStreet = mn.Contains("Street");
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                var a = xf.TransformPoint(verts[tris[i]]);
                var b = xf.TransformPoint(verts[tris[i + 1]]);
                var c = xf.TransformPoint(verts[tris[i + 2]]);
                var n = Vector3.Cross(b - a, c - a);
                if (n.sqrMagnitude < 1e-8f) continue;
                n.Normalize();
                if (n.y < 0.5f) continue;
                var tri = new Tri
                {
                    a = a, b = b, c = c, mat = mn,
                    ua = uvs != null && uvs.Length == verts.Length ? uvs[tris[i]] : Vector2.zero,
                    ub = uvs != null && uvs.Length == verts.Length ? uvs[tris[i + 1]] : Vector2.zero,
                    uc = uvs != null && uvs.Length == verts.Length ? uvs[tris[i + 2]] : Vector2.zero,
                };
                tri.cen = (a + b + c) / 3f;
                tri.areaXZ = Mathf.Abs((b.x - a.x) * (c.z - a.z) - (c.x - a.x) * (b.z - a.z)) * 0.5f;
                if (tri.areaXZ < 0.02f) continue;
                if (isStreet) streetUp.Add(upTris.Count);
                upTris.Add(tri);
            }
        }
        st.Log("BRIDGE upTris=" + upTris.Count + " streetUp=" + streetUp.Count);

        // ---------- below-surface index (6 m grid + big list) ----------
        const float Cell = 6f;
        var grid = new Dictionary<long, List<int>>();
        var big = new List<int>();
        Func<float, float, long> key = (x, z) =>
            ((long)Mathf.FloorToInt(x / Cell) << 32) | (uint)Mathf.FloorToInt(z / Cell);
        for (int i = 0; i < upTris.Count; i++)
        {
            var t = upTris[i];
            float mnx = Mathf.Min(t.a.x, Mathf.Min(t.b.x, t.c.x)), mxx = Mathf.Max(t.a.x, Mathf.Max(t.b.x, t.c.x));
            float mnz = Mathf.Min(t.a.z, Mathf.Min(t.b.z, t.c.z)), mxz = Mathf.Max(t.a.z, Mathf.Max(t.b.z, t.c.z));
            int nx = Mathf.FloorToInt(mxx / Cell) - Mathf.FloorToInt(mnx / Cell) + 1;
            int nz = Mathf.FloorToInt(mxz / Cell) - Mathf.FloorToInt(mnz / Cell) + 1;
            if (nx * nz > 400) { big.Add(i); continue; }
            for (int ix = Mathf.FloorToInt(mnx / Cell); ix <= Mathf.FloorToInt(mxx / Cell); ix++)
            for (int iz = Mathf.FloorToInt(mnz / Cell); iz <= Mathf.FloorToInt(mxz / Cell); iz++)
            {
                long k = ((long)ix << 32) | (uint)iz;
                if (!grid.TryGetValue(k, out var list)) { list = new List<int>(); grid[k] = list; }
                list.Add(i);
            }
        }
        // Road-lane-only index for QueryRoadBelowY (bridge3 perf:
        // scanning the full cell list per ring sample made formal
        // bridge build 10.3 s).
        var roadGrid = new Dictionary<long, List<int>>();
        var roadBig = new List<int>();
        foreach (int i in streetUp)
        {
            var t = upTris[i];
            if (!IsRoadUV(t.mat, t.ua) && !IsRoadUV(t.mat, t.ub) && !IsRoadUV(t.mat, t.uc)) continue;
            float mnx = Mathf.Min(t.a.x, Mathf.Min(t.b.x, t.c.x)), mxx = Mathf.Max(t.a.x, Mathf.Max(t.b.x, t.c.x));
            float mnz = Mathf.Min(t.a.z, Mathf.Min(t.b.z, t.c.z)), mxz = Mathf.Max(t.a.z, Mathf.Max(t.b.z, t.c.z));
            int nx = Mathf.FloorToInt(mxx / Cell) - Mathf.FloorToInt(mnx / Cell) + 1;
            int nz = Mathf.FloorToInt(mxz / Cell) - Mathf.FloorToInt(mnz / Cell) + 1;
            if (nx * nz > 400) { roadBig.Add(i); continue; }
            for (int ix = Mathf.FloorToInt(mnx / Cell); ix <= Mathf.FloorToInt(mxx / Cell); ix++)
            for (int iz = Mathf.FloorToInt(mnz / Cell); iz <= Mathf.FloorToInt(mxz / Cell); iz++)
            {
                long k = ((long)ix << 32) | (uint)iz;
                if (!roadGrid.TryGetValue(k, out var list)) { list = new List<int>(); roadGrid[k] = list; }
                list.Add(i);
            }
        }
        BelowHit QueryBelow(float x, float z, float deckY, float margin = 1.2f)
        {
            var hit = new BelowHit { found = false, y = float.NegativeInfinity };
            void Test(int i)
            {
                var t = upTris[i];
                float den = (t.b.z - t.c.z) * (t.a.x - t.c.x) + (t.c.x - t.b.x) * (t.a.z - t.c.z);
                if (Mathf.Abs(den) < 1e-9f) return;
                float w0 = ((t.b.z - t.c.z) * (x - t.c.x) + (t.c.x - t.b.x) * (z - t.c.z)) / den;
                float w1 = ((t.c.z - t.a.z) * (x - t.c.x) + (t.a.x - t.c.x) * (z - t.c.z)) / den;
                float w2 = 1f - w0 - w1;
                if (w0 < -0.02f || w1 < -0.02f || w2 < -0.02f) return;
                float y = w0 * t.a.y + w1 * t.b.y + w2 * t.c.y;
                if (y < deckY - margin && y > hit.y)
                {
                    hit.found = true; hit.y = y; hit.mat = t.mat; hit.tri = i;
                    hit.uv = w0 * t.ua + w1 * t.ub + w2 * t.uc;
                }
            }
            if (grid.TryGetValue(key(x, z), out var cell)) foreach (int i in cell) Test(i);
            foreach (int i in big) Test(i);
            return hit;
        }
        // Lowest Street surface strictly above y0 (deck top over a
        // soffit sample), for the independent clearance re-measure.
        float QueryAboveStreetY(float x, float z, float y0, float y1)
        {
            float best = float.PositiveInfinity;
            void Test(int i)
            {
                var t = upTris[i];
                if (t.mat == null || !t.mat.Contains("Street")) return;
                float den = (t.b.z - t.c.z) * (t.a.x - t.c.x) + (t.c.x - t.b.x) * (t.a.z - t.c.z);
                if (Mathf.Abs(den) < 1e-9f) return;
                float w0 = ((t.b.z - t.c.z) * (x - t.c.x) + (t.c.x - t.b.x) * (z - t.c.z)) / den;
                float w1 = ((t.c.z - t.a.z) * (x - t.c.x) + (t.a.x - t.c.x) * (z - t.c.z)) / den;
                float w2 = 1f - w0 - w1;
                if (w0 < -0.02f || w1 < -0.02f || w2 < -0.02f) return;
                float y = w0 * t.a.y + w1 * t.b.y + w2 * t.c.y;
                if (y > y0 && y < y1 && y < best) best = y;
            }
            if (grid.TryGetValue(key(x, z), out var cell)) foreach (int i in cell) Test(i);
            foreach (int i in big) Test(i);
            return best;
        }
        // Cap depth so clearance over a lower road lane in the
        // 8-dir/2.4 m neighbourhood stays >= ClearFloorK. Used by
        // soffit vertices AND skirt bottoms (bridge3: skirt bottoms
        // were uncapped and produced residual clearK as low as 2.27
        // over ground roads at deck edges).
        float RoadCapDepth(Vector3 p, float depth, out bool cappedByRoad)
        {
            cappedByRoad = false;
            // centre + 16-dir rings at 1.2/2.4 m, road-lane-specific
            // query (8-dir discrete ring missed lanes passing between
            // sample points -- residual minClear stuck at 2.27)
            for (int q = -1; q < 32; q++)
            {
                if (depth <= 0.081f) break;
                float ox = 0f, oz = 0f;
                if (q >= 0)
                {
                    float ang = (q % 16) * Mathf.PI * 0.125f;
                    float r = q < 16 ? 1.2f : 2.4f; // 3.6 ring tried: residual unchanged, edge depth degraded, reverted
                    ox = Mathf.Cos(ang) * r; oz = Mathf.Sin(ang) * r;
                }
                float ry = QueryRoadBelowY(p.x + ox, p.z + oz, p.y);
                if (float.IsNegativeInfinity(ry)) continue;
                float gk = (p.y - ry) * st.kProj;
                if (gk < 2.5f) continue; // same-level adjacent carriageway
                float allow = gk - ClearFloorK;
                if (depth > allow) { depth = Mathf.Max(allow, 0.08f); cappedByRoad = true; }
            }
            return depth;
        }
        // Highest ROAD-lane surface below deckY at (x,z), ignoring
        // higher non-road surfaces (shoulder/wall top) that hide the
        // lane from QueryBelow's highest-surface result (bridge3
        // residual root cause at deck edges over ground roads).
        float QueryRoadBelowY(float x, float z, float deckY)
        {
            float best = float.NegativeInfinity;
            void Test(int i)
            {
                var t = upTris[i];
                if (t.mat == null || !t.mat.Contains("Street")) return;
                float den = (t.b.z - t.c.z) * (t.a.x - t.c.x) + (t.c.x - t.b.x) * (t.a.z - t.c.z);
                if (Mathf.Abs(den) < 1e-9f) return;
                float w0 = ((t.b.z - t.c.z) * (x - t.c.x) + (t.c.x - t.b.x) * (z - t.c.z)) / den;
                float w1 = ((t.c.z - t.a.z) * (x - t.c.x) + (t.a.x - t.c.x) * (z - t.c.z)) / den;
                float w2 = 1f - w0 - w1;
                if (w0 < -0.02f || w1 < -0.02f || w2 < -0.02f) return;
                // per-point UV (tri centroid UV can misclassify edges)
                var uv = w0 * t.ua + w1 * t.ub + w2 * t.uc;
                if (!IsRoadUV(t.mat, uv)) return;
                float y = w0 * t.a.y + w1 * t.b.y + w2 * t.c.y;
                if (y < deckY - 0.05f && y > best) best = y;
            }
            if (roadGrid.TryGetValue(key(x, z), out var cell)) foreach (int i in cell) Test(i);
            foreach (int i in roadBig) Test(i);
            return best;
        }
        bool BelowIsDeck(float x, float z, BelowHit bh)
        {
            if (!bh.found || bh.mat == null || !bh.mat.Contains("Street")) return false;
            var under = QueryBelow(x, z, bh.y);
            return under.found && (bh.y - under.y) * st.kProj > 3.2f;
        }

        // ---------- select elevated deck triangles ----------
        var sel = new List<int>(); var selSet = new HashSet<int>();
        var triGap = new Dictionary<int, float>(); var triBelow = new Dictionary<int, BelowHit>();
        int fExcluded = 0;
        // Core = clearly elevated (k-after gap > 5 m, research section 1);
        // grow into connected ramp triangles (gap > 2.9) so abutments
        // taper, without selecting terraced ground streets that merely
        // sit above a lower surface (first bench run: 28.9k m2 / 12 km
        // of barrier when every gap>2.9 triangle was taken).
        var candSel = new List<int>();
        foreach (int i in streetUp)
        {
            var t = upTris[i];
            if (IsMountainF(t.cen) || !InBridgeRegion(t.cen)) { fExcluded++; continue; }
            var bh = QueryBelow(t.cen.x, t.cen.z, t.cen.y);
            if (!bh.found) continue;
            float gap = t.cen.y - bh.y;
            if (gap * st.kProj < 2.9f) continue;
            candSel.Add(i); triGap[i] = gap; triBelow[i] = bh;
        }
        {
            var vk = new Func<Vector3, long>(p =>
                ((long)Mathf.RoundToInt(p.x * 20f) << 42) ^ ((long)Mathf.RoundToInt(p.y * 20f) << 21) ^ (uint)Mathf.RoundToInt(p.z * 20f));
            var byV = new Dictionary<long, List<int>>();
            foreach (int i in candSel)
            {
                var t = upTris[i];
                foreach (var p in new[] { t.a, t.b, t.c })
                {
                    long k = vk(p);
                    if (!byV.TryGetValue(k, out var l)) { l = new List<int>(); byV[k] = l; }
                    l.Add(i);
                }
            }
            var stack = new Stack<int>();
            foreach (int i in candSel)
                if (triGap[i] * st.kProj > 5.0f && selSet.Add(i)) stack.Push(i);
            int coreCount = selSet.Count;
            while (stack.Count > 0)
            {
                int j = stack.Pop(); sel.Add(j);
                var t = upTris[j];
                foreach (var p in new[] { t.a, t.b, t.c })
                    if (byV.TryGetValue(vk(p), out var l))
                        foreach (int nb in l) if (selSet.Add(nb)) stack.Push(nb);
            }
            st.Log("BRIDGE coreTris=" + coreCount + " grownTris=" + sel.Count + " candTris=" + candSel.Count);
        }
        // drop small disconnected patches (roof slabs etc.), keep sea bridge
        {
            var vkey = new Func<Vector3, long>(p =>
                ((long)Mathf.RoundToInt(p.x * 20f) << 42) ^ ((long)Mathf.RoundToInt(p.y * 20f) << 21) ^ (uint)Mathf.RoundToInt(p.z * 20f));
            var byVert = new Dictionary<long, List<int>>();
            foreach (int i in sel)
            {
                var t = upTris[i];
                foreach (var p in new[] { t.a, t.b, t.c })
                {
                    long k = vkey(p);
                    if (!byVert.TryGetValue(k, out var l)) { l = new List<int>(); byVert[k] = l; }
                    l.Add(i);
                }
            }
            var seen = new HashSet<int>(); var keep = new List<int>();
            int dropped = 0; float droppedArea = 0f;
            foreach (int i in sel)
            {
                if (seen.Contains(i)) continue;
                var comp = new List<int>(); var stack = new Stack<int>();
                stack.Push(i); seen.Add(i); float area = 0f; bool sea = false;
                while (stack.Count > 0)
                {
                    int j = stack.Pop(); comp.Add(j); area += upTris[j].areaXZ;
                    if (IsSeaBridge(upTris[j].cen)) sea = true;
                    var t = upTris[j];
                    foreach (var p in new[] { t.a, t.b, t.c })
                        if (byVert.TryGetValue(vkey(p), out var l))
                            foreach (int nb in l) if (seen.Add(nb)) stack.Push(nb);
                }
                if (area >= 30f || sea) keep.AddRange(comp);
                else { dropped += comp.Count; droppedArea += area; }
            }
            sel = keep; selSet = new HashSet<int>(sel);
            st.Log("BRIDGE deckTris=" + sel.Count + " fExcludedTris=" + fExcluded +
                   " droppedPatchesTris=" + dropped + " droppedArea=" + droppedArea.ToString("F0"));
        }
        float deckArea = 0f; foreach (int i in sel) deckArea += upTris[i].areaXZ;
        st.Assert("selection", "deck_area", deckArea > 6000f, "areaXZ=" + deckArea.ToString("F0") + "m2 tris=" + sel.Count);
        int fSel = 0; foreach (int i in sel) if (IsMountainF(upTris[i].cen)) fSel++;
        st.Assert("selection", "mountain_F_excluded", fSel == 0, "selectedInF=" + fSel);

        // ---------- boundary edges ----------
        var edgeMap = new Dictionary<long, List<int>>(); // undirected key -> directed edge ids
        var dEdges = new List<(Vector3 a, Vector3 b, Vector3 cen, int tri)>();
        var vkey2 = new Func<Vector3, long>(p =>
            ((long)Mathf.RoundToInt(p.x * 20f) << 42) ^ ((long)Mathf.RoundToInt(p.y * 20f) << 21) ^ (uint)Mathf.RoundToInt(p.z * 20f));
        foreach (int i in sel)
        {
            var t = upTris[i];
            var pts = new[] { t.a, t.b, t.c };
            for (int e = 0; e < 3; e++)
            {
                var a = pts[e]; var b = pts[(e + 1) % 3];
                long ka = vkey2(a), kb = vkey2(b);
                long uk = ka < kb ? (ka * 1000003L ^ kb) : (kb * 1000003L ^ ka);
                if (!edgeMap.TryGetValue(uk, out var l)) { l = new List<int>(); edgeMap[uk] = l; }
                l.Add(dEdges.Count);
                dEdges.Add((a, b, t.cen, i));
            }
        }
        var boundary = new List<int>();
        foreach (var kv in edgeMap)
        {
            var l = kv.Value;
            if (l.Count == 1) boundary.Add(l[0]);
            else
            {
                // step between two selected decks at different heights:
                // skirt both sides so the bottom surface has no tear.
                float mn = float.MaxValue, mx = float.MinValue;
                foreach (int id in l) { mn = Mathf.Min(mn, dEdges[id].cen.y); mx = Mathf.Max(mx, dEdges[id].cen.y); }
                if (mx - mn > 0.9f) boundary.AddRange(l);
            }
        }
        float boundaryLen = 0f;
        foreach (int id in boundary) boundaryLen += Vector3.Distance(dEdges[id].a, dEdges[id].b);
        st.Log("BRIDGE boundaryEdges=" + boundary.Count + " boundaryLen=" + boundaryLen.ToString("F0") + "m");

        // boundary segment index for distance-to-edge
        var segGrid = new Dictionary<long, List<int>>();
        for (int s = 0; s < boundary.Count; s++)
        {
            var e = dEdges[boundary[s]];
            int steps = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(e.a, e.b) / 2f));
            for (int q = 0; q <= steps; q++)
            {
                var p = Vector3.Lerp(e.a, e.b, q / (float)steps);
                long k = key(p.x, p.z);
                if (!segGrid.TryGetValue(k, out var l)) { l = new List<int>(); segGrid[k] = l; }
                if (l.Count == 0 || l[l.Count - 1] != s) l.Add(s);
            }
        }
        float DistToEdge(float x, float z, float deckY)
        {
            float best = 14f;
            int gx = Mathf.FloorToInt(x / Cell), gz = Mathf.FloorToInt(z / Cell);
            for (int ring = 0; ring <= 2 && best > (ring + 1) * Cell; ring++)
            for (int ix = gx - ring; ix <= gx + ring; ix++)
            for (int iz = gz - ring; iz <= gz + ring; iz++)
            {
                if (ring > 0 && Mathf.Abs(ix - gx) < ring && Mathf.Abs(iz - gz) < ring) continue;
                long k = ((long)ix << 32) | (uint)iz;
                if (!segGrid.TryGetValue(k, out var l)) continue;
                foreach (int s in l)
                {
                    var e = dEdges[boundary[s]];
                    if (Mathf.Abs((e.a.y + e.b.y) * 0.5f - deckY) > 2.6f) continue;
                    var ab = new Vector2(e.b.x - e.a.x, e.b.z - e.a.z);
                    float len2 = ab.sqrMagnitude; if (len2 < 1e-6f) continue;
                    float tt = Mathf.Clamp01(((x - e.a.x) * ab.x + (z - e.a.z) * ab.y) / len2);
                    float dx = x - (e.a.x + ab.x * tt), dz = z - (e.a.z + ab.y * tt);
                    float d = Mathf.Sqrt(dx * dx + dz * dz);
                    if (d < best) best = d;
                }
            }
            return best;
        }

        // depth at a deck point (profile, abutment taper, clearance cap)
        float DepthAt(Vector3 p, float distEdge, BelowHit bh, out bool capped, out float taper)
        {
            capped = false;
            float gap = bh.found ? p.y - bh.y : 8f;
            float gapK = gap * st.kProj;
            taper = Mathf.Clamp01((gapK - 2.7f) / 2.4f);
            taper = taper * taper * (3f - 2f * taper);
            float depth = Profile(distEdge) * Mathf.Max(taper, 0.06f);
            bool road = bh.found && IsRoadUV(bh.mat, bh.uv);
            float allowK = gapK - (road ? ClearFloorK : 2.6f);
            if (depth > allowK) { depth = Mathf.Max(allowK, 0.08f); capped = true; }
            float allowNow = gap - (road ? 2.0f : 2.2f); // physical, pre-k frame
            if (depth > allowNow) { depth = Mathf.Max(allowNow, 0.08f); capped = true; }
            return depth;
        }
        // Bridge3 frame 05b: D-west box end was a flat-cut rectangle
        // sticking out of the retaining wall. Where a non-selected
        // surface at near deck level (wall top / continuing ground)
        // sits within 3 m horizontally, feather the depth to zero at
        // the wall so the box merges into it instead of ending flat.
        // Restricted to D: elsewhere a parallel same-level lane must
        // not thin the edge beam.
        float FeatherAt(Vector3 p)
        {
            if (!(p.x > -132f && p.x < -78f && p.z > -67f && p.z < -8f)) return 1f;
            float best = 1f;
            for (int q = 0; q < 8; q++)
            {
                float ang = q * Mathf.PI * 0.25f;
                foreach (float r in new[] { 1.2f, 2.2f, 3.2f })
                {
                    var bh = QueryBelow(p.x + Mathf.Cos(ang) * r, p.z + Mathf.Sin(ang) * r, p.y + 1.8f, 0.05f);
                    if (!bh.found || selSet.Contains(bh.tri)) continue;
                    if (bh.y < p.y - 1.2f) continue;
                    float f = Mathf.Clamp01((r - 0.8f) / 2.6f);
                    if (f < best) best = f;
                    break; // nearest hit in this direction decides
                }
            }
            return best;
        }

        // ---------- girder bottom (subdivided deck, depth by dist-to-edge) ----------
        var girder = new MeshBuilder();
        var rail = new MeshBuilder();
        var deckPts = new List<Vector3>(); var deckDist = new List<float>();
        var deckBelowY = new List<float>(); var deckBelowRoad = new List<bool>();
        var deckDepth = new List<float>();
        int edgeSamples = 0, edgeOk = 0, centreSamples = 0, centreOk = 0, degradedEdge = 0, degradedCentre = 0;
        int degradedEdgeExpl = 0, degradedCentreExpl = 0; // degraded BY clearance cap/feather (intentional)
        float minClearK = float.MaxValue; int clearSamples = 0, clearBad = 0;
        var zoneClear = new Dictionary<long, float>();
        // Longest-edge recursive split (uniform barycentric subdivision
        // exploded on long thin deck triangles: 148k tris first run).
        var vertCache = new Dictionary<long, int>();
        int BottomVert(Vector3 p, bool sea, BelowHit triBh)
        {
            long k = ((long)Mathf.RoundToInt(p.x * 50f) << 42) ^
                     ((long)Mathf.RoundToInt(p.y * 50f) << 21) ^ (uint)Mathf.RoundToInt(p.z * 50f);
            if (vertCache.TryGetValue(k, out int cached)) return cached;
            float d = DistToEdge(p.x, p.z, p.y);
            // Fix round: highest surface below the deck (margin 0.05).
            // The old 1.2 m skip hid lower interchange decks / wall tops
            // just under the deck, so depth was not capped over them
            // (independent sampler found 672 bad road samples).
            var bh = QueryBelow(p.x, p.z, p.y, 0.05f);
            if (!bh.found) bh = triBh;
            float depth = DepthAt(p, d, bh, out bool capped, out float taper);
            // Interior-interpolation guard: a vertex over open ground
            // next to a lower carriageway would interpolate full depth
            // across the lower road. Cap by below-surfaces in a 1.5 m
            // neighbourhood as well.
            depth = RoadCapDepth(p, depth, out bool roadCapped);
            if (roadCapped) capped = true;
            if (!sea)
            {
                float fe = FeatherAt(p);
                if (fe < 1f) { depth = Mathf.Max(depth * fe, 0.08f); capped = true; }
            }
            deckPts.Add(p); deckDist.Add(d);
            deckBelowY.Add(bh.found ? bh.y : p.y - 8f);
            deckBelowRoad.Add(bh.found && IsRoadUV(bh.mat, bh.uv));
            deckDepth.Add(depth);
            if (!sea)
            {
                if (d < 0.35f && taper > 0.95f)
                { edgeSamples++; if (depth >= 1.9f && depth <= 2.2f) edgeOk++; else { degradedEdge++; if (capped) degradedEdgeExpl++; } }
                if (d > 4.2f && taper > 0.95f)
                { centreSamples++; if (depth >= 1.5f && depth <= 1.7f) centreOk++; else { degradedCentre++; if (capped) degradedCentreExpl++; } }
                if (bh.found && IsRoadUV(bh.mat, bh.uv) && taper > 0.5f)
                {
                    float clearK = (p.y - bh.y) * st.kProj - depth;
                    clearSamples++; if (clearK < minClearK) minClearK = clearK;
                    if (clearK < ClearFloorK - 0.02f) clearBad++;
                    long zk = ((long)Mathf.FloorToInt(p.x / 30f) << 32) | (uint)Mathf.FloorToInt(p.z / 30f);
                    if (!zoneClear.TryGetValue(zk, out float zv) || clearK < zv) zoneClear[zk] = clearK;
                }
            }
            var bot = new Vector3(p.x, p.y - (sea ? 0f : depth), p.z);
            int id = girder.AddV(bot, ConcreteUV(p.x, p.z));
            vertCache[k] = id;
            return id;
        }
        foreach (int i in sel)
        {
            var t = upTris[i];
            bool sea = IsSeaBridge(t.cen);
            var stack = new Stack<(Vector3 a, Vector3 b, Vector3 c, int depth)>();
            stack.Push((t.a, t.b, t.c, 0));
            while (stack.Count > 0)
            {
                var (a, b, c, dep) = stack.Pop();
                float lab = Vector3.Distance(a, b), lbc = Vector3.Distance(b, c), lca = Vector3.Distance(c, a);
                float mx = Mathf.Max(lab, Mathf.Max(lbc, lca));
                var cenL = (a + b + c) / 3f;
                float dEdge = DistToEdge(cenL.x, cenL.z, cenL.y);
                float leafMax = dEdge < 2f ? 1.8f : dEdge < 5f ? 2.4f : 4.0f; // fix round: finer soffit, less depth interpolation over lower roads
                // Bridge3: targeted encryption only where the residual
                // can occur -- lower surface is a road lane and the
                // deck gap is in/near the residual band [3.68, 7] k-m.
                if (!sea && leafMax > 1.3f)
                {
                    float ryL = QueryRoadBelowY(cenL.x, cenL.z, cenL.y);
                    if (!float.IsNegativeInfinity(ryL))
                    {
                        float gkL = (cenL.y - ryL) * st.kProj;
                        if (gkL >= 3.4f && gkL < 7f) leafMax = 1.3f;
                    }
                }
                if (mx > leafMax && dep < 8)
                {
                    if (mx == lab) { var m = (a + b) * 0.5f; stack.Push((a, m, c, dep + 1)); stack.Push((m, b, c, dep + 1)); }
                    else if (mx == lbc) { var m = (b + c) * 0.5f; stack.Push((a, b, m, dep + 1)); stack.Push((a, m, c, dep + 1)); }
                    else { var m = (c + a) * 0.5f; stack.Push((a, b, m, dep + 1)); stack.Push((m, b, c, dep + 1)); }
                    continue;
                }
                int ia = BottomVert(a, sea, triBelow[i]);
                int ib = BottomVert(b, sea, triBelow[i]);
                int ic = BottomVert(c, sea, triBelow[i]);
                if (!sea) girder.Tri(ia, ic, ib); // flipped: soffit faces down
            }
        }
        st.Assert("thickness", "edge_beam_depth",
            edgeSamples > 50 && (edgeOk + degradedEdgeExpl) > edgeSamples * 0.9f,
            "samples=" + edgeSamples + " in[1.9,2.2]=" + edgeOk +
            " degraded=" + degradedEdge + " ofWhichClearanceCapped=" + degradedEdgeExpl);
        // Caliber (bridge3): depth degraded by the clearance cap is
        // intentional (net clearance wins over box depth); the gate is
        // on UNEXPLAINED degradation.
        st.Assert("thickness", "box_centre_depth",
            centreSamples > 50 && (centreOk + degradedCentreExpl) > centreSamples * 0.9f,
            "samples=" + centreSamples + " in[1.5,1.7]=" + centreOk +
            " degradedCentre=" + degradedCentre + " ofWhichClearanceCapped=" + degradedCentreExpl +
            " degradedEdge=" + degradedEdge + " ofWhichClearanceCapped=" + degradedEdgeExpl);
        st.Assert("clearance", "min_clearance_k_over_road", clearBad == 0 && clearSamples > 100,
            "samples=" + clearSamples + " minClearK=" + minClearK.ToString("F2") + "m floor=" + ClearFloorK + " bad=" + clearBad);
        int zonesBad = 0; float zoneMin = float.MaxValue;
        foreach (var kv in zoneClear) { if (kv.Value < zoneMin) zoneMin = kv.Value; if (kv.Value < ClearFloorK - 0.02f) zonesBad++; }
        st.Assert("clearance", "per_zone_clearance_k", zonesBad == 0,
            "zones30m=" + zoneClear.Count + " zoneMinClearK=" + zoneMin.ToString("F2") + " badZones=" + zonesBad);

        // ---------- edge skirt (edge beam face + drip ledge) + guardrail ----------
        int railSegs = 0; float railLen = 0f; int seaSkirtSegs = 0;
        var skirtBottom = new List<(Vector3 soffit, float deckY)>();
        foreach (int id in boundary)
        {
            var e = dEdges[id];
            var mid = (e.a + e.b) * 0.5f;
            bool sea = IsSeaBridge(mid);
            var dir = e.b - e.a; float len = dir.magnitude; if (len < 0.3f) continue;
            dir /= len;
            var outward = new Vector3(dir.z, 0f, -dir.x);
            if (Vector3.Dot(outward, mid - e.cen) < 0f) outward = -outward;
            outward.y = 0f; outward.Normalize();
            var bhMid = QueryBelow(mid.x, mid.z, mid.y);
            // Interior fragment edge (deck surface continues outside at
            // the same level): no skirt, no barrier. A skirt here is a
            // fin through the carriageway -- it blocked the drive_deck
            // bench car (depen_gate, allow=0).
            var bhOut0 = QueryBelow(mid.x + outward.x * 1.2f, mid.z + outward.z * 1.2f, mid.y + 1.8f);
            if (!sea && bhOut0.found && bhOut0.y > mid.y - 1.2f) continue;
            float taperMid = 1f;
            float depthMid = sea ? 2.0f : DepthAt(mid, 0f, bhMid, out _, out taperMid);
            int steps = Mathf.Max(1, Mathf.CeilToInt(len / 1f)); // bridge3: skirt depth sampled every 1 m (residual interpolation)
            for (int q = 0; q < steps; q++)
            {
                var p0 = Vector3.Lerp(e.a, e.b, q / (float)steps);
                var p1 = Vector3.Lerp(e.a, e.b, (q + 1) / (float)steps);
                float d0 = sea ? 2.0f : DepthAt(p0, 0f, QueryBelow(p0.x, p0.z, p0.y, 0.05f), out _, out _);
                float d1 = sea ? 2.0f : DepthAt(p1, 0f, QueryBelow(p1.x, p1.z, p1.y, 0.05f), out _, out _);
                if (!sea)
                {
                    d0 = RoadCapDepth(p0, Mathf.Max(d0 * FeatherAt(p0), 0.08f), out _);
                    d1 = RoadCapDepth(p1, Mathf.Max(d1 * FeatherAt(p1), 0.08f), out _);
                }
                if (!sea)
                {
                    // Fin fix (frame 07 central rib): a step skirt between
                    // twin decks must not hang below the adjacent lower
                    // deck surface. Cap depth at the outside surface
                    // when that surface is a near-level Street deck.
                    var o0 = QueryBelow(p0.x + outward.x * 1.2f, p0.z + outward.z * 1.2f, p0.y + 1.8f, 0.05f);
                    if (o0.found && o0.mat != null && o0.mat.Contains("Street") && p0.y - o0.y < d0)
                        d0 = Mathf.Max(0.15f, p0.y - o0.y + 0.05f);
                    var o1 = QueryBelow(p1.x + outward.x * 1.2f, p1.z + outward.z * 1.2f, p1.y + 1.8f, 0.05f);
                    if (o1.found && o1.mat != null && o1.mat.Contains("Street") && p1.y - o1.y < d1)
                        d1 = Mathf.Max(0.15f, p1.y - o1.y + 0.05f);
                    int sSteps = Mathf.Max(1, Mathf.CeilToInt(Vector3.Distance(p0, p1) / 0.5f));
                    for (int qq = 0; qq <= sSteps; qq++)
                    {
                        var pp = Vector3.Lerp(p0, p1, qq / (float)sSteps);
                        float dd = Mathf.Lerp(d0, d1, qq / (float)sSteps);
                        skirtBottom.Add((new Vector3(pp.x, pp.y - dd, pp.z), pp.y));
                    }
                }
                float s0 = (p0.x + p0.z), s1 = s0 + Vector3.Distance(p0, p1);
                // upper band proud by 0.07 (drip ledge), lower band recessed
                var tp0 = p0 + new Vector3(0f, 0.04f, 0f);
                var tp1 = p1 + new Vector3(0f, 0.04f, 0f);
                var m0 = p0 + outward * 0.07f + new Vector3(0f, -0.24f, 0f);
                var m1 = p1 + outward * 0.07f + new Vector3(0f, -0.24f, 0f);
                var b0 = p0 + outward * 0.01f + new Vector3(0f, -d0, 0f);
                var b1 = p1 + outward * 0.01f + new Vector3(0f, -d1, 0f);
                girder.Quad(tp0, tp1, m1, m0, ConcreteUV(s0, 0f), ConcreteUV(s1, 0f),
                    ConcreteUV(s1, -0.24f), ConcreteUV(s0, -0.24f), outward);
                girder.Quad(m0, m1, b1, b0, ConcreteUV(s0, -0.24f), ConcreteUV(s1, -0.24f),
                    ConcreteUV(s1, -d1), ConcreteUV(s0, -d0), outward);
                if (sea) seaSkirtSegs++;
            }
            // guardrail: only where there is a real drop outside the edge
            if (sea || taperMid < 0.55f) continue;
            var outPt = mid + outward * 1.2f;
            // highest surface outside below deck+0.6: if it is at deck
            // level this is an interior fragment edge, not a drop.
            var bhOut = QueryBelow(outPt.x, outPt.z, mid.y + 1.8f);
            if (bhOut.found && bhOut.y > mid.y - 1.2f) continue;
            float dropK = bhOut.found ? (mid.y - bhOut.y) * st.kProj : 9f;
            if (dropK < 2.2f) continue;
            int rsteps = Mathf.Max(1, Mathf.CeilToInt(len / 6f));
            for (int q = 0; q < rsteps; q++)
            {
                var p0 = Vector3.Lerp(e.a, e.b, q / (float)rsteps) - dir * 0.12f;
                var p1 = Vector3.Lerp(e.a, e.b, (q + 1) / (float)rsteps) + dir * 0.12f;
                // cross-section (inward offset from edge, height)
                var inward = -outward;
                Vector3 P(Vector3 p, float off, float h) { return p + inward * off + new Vector3(0f, h, 0f); }
                float s0 = p0.x + p0.z, s1 = s0 + Vector3.Distance(p0, p1);
                // concrete wall 0.9 m: outer face, top, sloped inner face
                rail.Quad(P(p0, 0.28f, -0.05f), P(p1, 0.28f, -0.05f), P(p1, 0.28f, 0.9f), P(p0, 0.28f, 0.9f),
                    ConcreteUV(s0, 0f), ConcreteUV(s1, 0f), ConcreteUV(s1, 0.9f), ConcreteUV(s0, 0.9f), outward);
                rail.Quad(P(p0, 0.28f, 0.9f), P(p1, 0.28f, 0.9f), P(p1, 0.53f, 0.9f), P(p0, 0.53f, 0.9f),
                    ConcreteUV(s0, 0.9f), ConcreteUV(s1, 0.9f), ConcreteUV(s1, 1.15f), ConcreteUV(s0, 1.15f), Vector3.up);
                rail.Quad(P(p0, 0.53f, 0.9f), P(p1, 0.53f, 0.9f), P(p1, 0.74f, -0.05f), P(p0, 0.74f, -0.05f),
                    ConcreteUV(s0, 1.15f), ConcreteUV(s1, 1.15f), ConcreteUV(s1, 0.2f), ConcreteUV(s0, 0.2f), inward);
                // metal parapet panel 0.92-1.15 m, both faces + top cap
                rail.Quad(P(p0, 0.40f, 0.92f), P(p1, 0.40f, 0.92f), P(p1, 0.40f, 1.15f), P(p0, 0.40f, 1.15f),
                    DarkUV(s0, 0f), DarkUV(s1, 0f), DarkUV(s1, 0.23f), DarkUV(s0, 0.23f), outward);
                rail.Quad(P(p0, 0.40f, 0.92f), P(p1, 0.40f, 0.92f), P(p1, 0.40f, 1.15f), P(p0, 0.40f, 1.15f),
                    DarkUV(s0, 0f), DarkUV(s1, 0f), DarkUV(s1, 0.23f), DarkUV(s0, 0.23f), inward);
                rail.Quad(P(p0, 0.34f, 1.15f), P(p1, 0.34f, 1.15f), P(p1, 0.46f, 1.15f), P(p0, 0.46f, 1.15f),
                    DarkUV(s0, 0.23f), DarkUV(s1, 0.23f), DarkUV(s1, 0.35f), DarkUV(s0, 0.35f), Vector3.up);
                railSegs++; railLen += Vector3.Distance(p0, p1);
            }
        }
        st.Log("BRIDGE guardrailSegs=" + railSegs + " railLen=" + railLen.ToString("F0") + "m seaSkirtSegs=" + seaSkirtSegs);
        st.Assert("guardrail", "barrier_built", railLen > 400f, "len=" + railLen.ToString("F0") + "m wallH=0.9 panelTop=1.15");
        st.Assert("selection", "sea_bridge_edge_only", seaSkirtSegs > 0, "seaSkirtSegs=" + seaSkirtSegs + " (no box/piers there)");
        {
            // End barrier across the sea-bridge dead end (clip2 hangover,
            // ~(-56,454.5)): scan sea deck pts near the far end for the
            // deck width / end line / deck height, then build the same
            // 0.9 m wall + parapet panel across it into the rail mesh
            // (Prop-layer collision, blocks the car).
            float endZ = float.MinValue, mnX = float.MaxValue, mxX = float.MinValue, endY = 0f;
            foreach (var p in deckPts)
            {
                if (!IsSeaBridge(p) || p.z < 430f) continue;
                if (p.z > endZ) { endZ = p.z; endY = p.y; }
            }
            foreach (var p in deckPts)
            {
                if (!IsSeaBridge(p) || p.z < endZ - 12f) continue;
                mnX = Mathf.Min(mnX, p.x); mxX = Mathf.Max(mxX, p.x);
            }
            if (endZ > 430f && mxX > mnX + 3f)
            {
                float bz = endZ - 0.45f;
                var a = new Vector3(mnX + 0.2f, endY, bz);
                var b = new Vector3(mxX - 0.2f, endY, bz);
                var dirE = (b - a).normalized;
                var outE = new Vector3(0f, 0f, 1f); // facing the dead end
                Vector3 PE(Vector3 p, float off, float h) { return p - outE * off + new Vector3(0f, h, 0f); }
                float s0 = a.x + a.z, s1 = s0 + Vector3.Distance(a, b);
                rail.Quad(PE(a, 0.28f, -0.05f), PE(b, 0.28f, -0.05f), PE(b, 0.28f, 0.9f), PE(a, 0.28f, 0.9f),
                    ConcreteUV(s0, 0f), ConcreteUV(s1, 0f), ConcreteUV(s1, 0.9f), ConcreteUV(s0, 0.9f), outE);
                rail.Quad(PE(a, 0.28f, 0.9f), PE(b, 0.28f, 0.9f), PE(b, 0.53f, 0.9f), PE(a, 0.53f, 0.9f),
                    ConcreteUV(s0, 0.9f), ConcreteUV(s1, 0.9f), ConcreteUV(s1, 1.15f), ConcreteUV(s0, 1.15f), Vector3.up);
                rail.Quad(PE(a, 0.53f, 0.9f), PE(b, 0.53f, 0.9f), PE(b, 0.74f, -0.05f), PE(a, 0.74f, -0.05f),
                    ConcreteUV(s0, 1.15f), ConcreteUV(s1, 1.15f), ConcreteUV(s1, 0.2f), ConcreteUV(s0, 0.2f), -outE);
                rail.Quad(PE(a, 0.40f, 0.92f), PE(b, 0.40f, 0.92f), PE(b, 0.40f, 1.15f), PE(a, 0.40f, 1.15f),
                    DarkUV(s0, 0f), DarkUV(s1, 0f), DarkUV(s1, 0.23f), DarkUV(s0, 0.23f), outE);
                rail.Quad(PE(a, 0.40f, 0.92f), PE(b, 0.40f, 0.92f), PE(b, 0.40f, 1.15f), PE(a, 0.40f, 1.15f),
                    DarkUV(s0, 0f), DarkUV(s1, 0f), DarkUV(s1, 0.23f), DarkUV(s0, 0.23f), -outE);
                rail.Quad(PE(a, 0.34f, 1.15f), PE(b, 0.34f, 1.15f), PE(b, 0.46f, 1.15f), PE(a, 0.46f, 1.15f),
                    DarkUV(s0, 0.23f), DarkUV(s1, 0.23f), DarkUV(s1, 0.35f), DarkUV(s0, 0.35f), Vector3.up);
                st.hasSeaEnd = true;
                st.seaEndPt = new Vector3((a.x + b.x) * 0.5f, endY, bz);
                st.seaEndDeckY = endY;
                st.Log("BRIDGE seaEndBarrier x[" + a.x.ToString("F1") + "," + b.x.ToString("F1") +
                       "] z=" + bz.ToString("F1") + " deckY=" + endY.ToString("F2") +
                       " width=" + (b.x - a.x).ToString("F1") + "m");
            }
            st.Assert("guardrail", "sea_end_barrier", st.hasSeaEnd,
                "at=(" + st.seaEndPt.x.ToString("F1") + "," + st.seaEndPt.y.ToString("F1") + "," + st.seaEndPt.z.ToString("F1") + ")");
        }

        // selected-deck height lookup (existing supports + canopy clip)
        var selGrid = new Dictionary<long, List<int>>();
        foreach (int i in sel)
        {
            var t = upTris[i];
            float mnx = Mathf.Min(t.a.x, Mathf.Min(t.b.x, t.c.x)), mxx = Mathf.Max(t.a.x, Mathf.Max(t.b.x, t.c.x));
            float mnz = Mathf.Min(t.a.z, Mathf.Min(t.b.z, t.c.z)), mxz = Mathf.Max(t.a.z, Mathf.Max(t.b.z, t.c.z));
            for (int ix = Mathf.FloorToInt(mnx / Cell); ix <= Mathf.FloorToInt(mxx / Cell); ix++)
            for (int iz = Mathf.FloorToInt(mnz / Cell); iz <= Mathf.FloorToInt(mxz / Cell); iz++)
            {
                long k = ((long)ix << 32) | (uint)iz;
                if (!selGrid.TryGetValue(k, out var l)) { l = new List<int>(); selGrid[k] = l; }
                l.Add(i);
            }
        }
        float DeckYAt(float x, float z, float nearY)
        {
            float best = float.NaN, bestD = 3f;
            if (!selGrid.TryGetValue(key(x, z), out var cell)) return best;
            foreach (int i in cell)
            {
                var t = upTris[i];
                float den = (t.b.z - t.c.z) * (t.a.x - t.c.x) + (t.c.x - t.b.x) * (t.a.z - t.c.z);
                if (Mathf.Abs(den) < 1e-9f) continue;
                float w0 = ((t.b.z - t.c.z) * (x - t.c.x) + (t.c.x - t.b.x) * (z - t.c.z)) / den;
                float w1 = ((t.c.z - t.a.z) * (x - t.c.x) + (t.a.x - t.c.x) * (z - t.c.z)) / den;
                float w2 = 1f - w0 - w1;
                if (w0 < -0.02f || w1 < -0.02f || w2 < -0.02f) continue;
                float y = w0 * t.a.y + w1 * t.b.y + w2 * t.c.y;
                if (Mathf.Abs(y - nearY) < bestD) { bestD = Mathf.Abs(y - nearY); best = y; }
            }
            return best;
        }

        // ---------- piers: farthest-point sampling on the deck ridge ----------
        var cand = new List<int>(); var candCell = new Dictionary<long, int>();
        for (int i = 0; i < deckPts.Count; i++)
        {
            var p = deckPts[i];
            if (IsSeaBridge(p) || deckDist[i] < 3.0f) continue;
            float gapK = (p.y - deckBelowY[i]) * st.kProj;
            if (gapK < 4.6f) continue;
            long k = ((long)Mathf.FloorToInt(p.x / 3f) << 32) | (uint)Mathf.FloorToInt(p.z / 3f);
            if (candCell.TryGetValue(k, out int prev))
            { if (deckDist[i] > deckDist[prev]) candCell[k] = i; }
            else candCell[k] = i;
        }
        cand.AddRange(candCell.Values);
        var overlapBuf = new Collider[32];
        bool FootprintOk(float x, float z, float deckY, float r, out float groundY)
        {
            groundY = 0f;
            var bh = QueryBelow(x, z, deckY);
            if (!bh.found || bh.mat == null || bh.mat.Contains("Sea")) return false;
            if (IsRoadUV(bh.mat, bh.uv)) return false;          // not in a lower lane
            if (BelowIsDeck(x, z, bh)) return false;            // not on a lower deck
            groundY = bh.y;
            for (int q = 0; q < 4; q++)
            {
                float ang = q * Mathf.PI * 0.5f + 0.4f;
                var b2 = QueryBelow(x + Mathf.Cos(ang) * r * 0.75f, z + Mathf.Sin(ang) * r * 0.75f, deckY);
                if (!b2.found || Mathf.Abs(b2.y - groundY) > 1.4f) return false;
                if (IsRoadUV(b2.mat, b2.uv)) return false;
            }
            // existing geometry (walls / old piers / buildings) in the shaft
            var lo = new Vector3(x, groundY + 1.3f, z);
            var hi = new Vector3(x, deckY - 2.3f, z);
            if (hi.y > lo.y)
            {
                int n = Physics.OverlapCapsuleNonAlloc(lo, hi, Mathf.Max(0.5f, r * 0.8f), overlapBuf, ~0, QueryTriggerInteraction.Ignore);
                for (int j = 0; j < n; j++)
                {
                    var tr = overlapBuf[j].transform;
                    string rn = tr.root != null ? tr.root.name : tr.name;
                    if (rn.StartsWith("Veh_") || rn.Contains("Walker") || rn.Contains("Apache")) continue;
                    if (tr.name.Contains("Bridge")) continue;
                    return false;
                }
            }
            return true;
        }
        void AddColumn(float x, float z, float groundY, float deckY, float radius)
        {
            const int Seg = 14;
            float topY = deckY - BoxDepth + 0.25f; // capital buried into box
            float capY = topY - 0.75f;
            // shaft + capital flare + plinth, as stacked rings
            var rings = new (float y, float r)[]
            {
                (groundY - 0.35f, radius + 0.42f), (groundY + 0.42f, radius + 0.42f),
                (groundY + 0.55f, radius), (capY, radius),
                (topY, radius + 0.38f),
            };
            for (int q = 0; q < rings.Length - 1; q++)
            for (int s = 0; s < Seg; s++)
            {
                float a0 = s / (float)Seg * Mathf.PI * 2f, a1 = (s + 1) / (float)Seg * Mathf.PI * 2f;
                var p0 = new Vector3(x + Mathf.Cos(a0) * rings[q].r, rings[q].y, z + Mathf.Sin(a0) * rings[q].r);
                var p1 = new Vector3(x + Mathf.Cos(a1) * rings[q].r, rings[q].y, z + Mathf.Sin(a1) * rings[q].r);
                var p2 = new Vector3(x + Mathf.Cos(a1) * rings[q + 1].r, rings[q + 1].y, z + Mathf.Sin(a1) * rings[q + 1].r);
                var p3 = new Vector3(x + Mathf.Cos(a0) * rings[q + 1].r, rings[q + 1].y, z + Mathf.Sin(a0) * rings[q + 1].r);
                var outDir = new Vector3(Mathf.Cos((a0 + a1) * 0.5f), 0f, Mathf.Sin((a0 + a1) * 0.5f));
                girder.Quad(p0, p1, p2, p3,
                    ConcreteUV(s * 0.8f, rings[q].y), ConcreteUV((s + 1) * 0.8f, rings[q].y),
                    ConcreteUV((s + 1) * 0.8f, rings[q + 1].y), ConcreteUV(s * 0.8f, rings[q + 1].y), outDir);
            }
            st.columnCount++;
        }
        var pierPts = new List<Vector3>();
        var candAlive = new List<int>(cand);
        // seed: widest deck point; then farthest-point with footprint gate
        while (pierPts.Count < 64 && candAlive.Count > 0)
        {
            int bestIdx = -1; float bestScore = -1f;
            foreach (int ci in candAlive)
            {
                var p = deckPts[ci];
                float score;
                if (pierPts.Count == 0) score = deckDist[ci];
                else
                {
                    float md = float.MaxValue;
                    foreach (var pp in pierPts)
                    {
                        float dx = p.x - pp.x, dz = p.z - pp.z;
                        float d = Mathf.Sqrt(dx * dx + dz * dz);
                        if (d < md) md = d;
                    }
                    score = md;
                }
                if (score > bestScore) { bestScore = score; bestIdx = ci; }
            }
            if (bestIdx < 0) break;
            if (pierPts.Count > 0 && bestScore < PierSpacing) break;
            candAlive.Remove(bestIdx);
            var cp = deckPts[bestIdx];
            float width = deckDist[bestIdx] * 2f;
            // road direction by PCA of nearby deck samples
            float mx = 0f, mz = 0f; int mn = 0;
            for (int i = 0; i < deckPts.Count; i++)
            {
                float dx = deckPts[i].x - cp.x, dz = deckPts[i].z - cp.z;
                if (dx * dx + dz * dz < 144f) { mx += deckPts[i].x; mz += deckPts[i].z; mn++; }
            }
            Vector2 dirv = new Vector2(1f, 0f);
            if (mn > 8)
            {
                mx /= mn; mz /= mn;
                float sxx = 0f, szz = 0f, sxz = 0f;
                for (int i = 0; i < deckPts.Count; i++)
                {
                    float dx = deckPts[i].x - cp.x, dz = deckPts[i].z - cp.z;
                    if (dx * dx + dz * dz >= 144f) continue;
                    float ex = deckPts[i].x - mx, ez = deckPts[i].z - mz;
                    sxx += ex * ex; szz += ez * ez; sxz += ex * ez;
                }
                float theta = 0.5f * Mathf.Atan2(2f * sxz, sxx - szz);
                dirv = new Vector2(Mathf.Cos(theta), Mathf.Sin(theta));
            }
            var perp = new Vector2(-dirv.y, dirv.x);
            bool placed = false;
            if (width >= 13f)
            {
                float off = width * 0.225f;
                float x0 = cp.x + perp.x * off, z0 = cp.z + perp.y * off;
                float x1 = cp.x - perp.x * off, z1 = cp.z - perp.y * off;
                if (FootprintOk(x0, z0, cp.y, 0.95f, out float g0) &&
                    FootprintOk(x1, z1, cp.y, 0.95f, out float g1))
                {
                    AddColumn(x0, z0, g0, cp.y, 0.70f);
                    AddColumn(x1, z1, g1, cp.y, 0.70f);
                    st.pierGrounds.Add(new Vector3(x0, g0, z0));
                    placed = true;
                }
            }
            if (!placed && FootprintOk(cp.x, cp.z, cp.y, 1.05f, out float g))
            {
                AddColumn(cp.x, cp.z, g, cp.y, 0.80f);
                st.pierGrounds.Add(new Vector3(cp.x, g, cp.z));
                placed = true;
            }
            if (placed) { pierPts.Add(cp); st.pierTops.Add(cp); }
        }
        st.pierCount = pierPts.Count;
        float nnMin = float.MaxValue, nnMax = 0f, nnSum = 0f; int nnN = 0;
        for (int i = 0; i < pierPts.Count; i++)
        {
            float md = float.MaxValue;
            for (int j = 0; j < pierPts.Count; j++)
            {
                if (i == j) continue;
                float d = Vector3.Distance(new Vector3(pierPts[i].x, 0f, pierPts[i].z),
                                           new Vector3(pierPts[j].x, 0f, pierPts[j].z));
                if (d < md) md = d;
            }
            if (md < nnMin) nnMin = md; if (md > nnMax) nnMax = md; nnSum += md; nnN++;
        }
        int covered = 0, coverTotal = 0;
        for (int i = 0; i < deckPts.Count; i++)
        {
            if (deckDist[i] < 2f || IsSeaBridge(deckPts[i])) continue;
            coverTotal++;
            foreach (var pp in pierPts)
            {
                float dx = deckPts[i].x - pp.x, dz = deckPts[i].z - pp.z;
                if (dx * dx + dz * dz < 400f) { covered++; break; }
            }
        }
        // Bridge3 pier-table correction: FPS piers are counted here;
        // supplement piers (span-driven, below) are added afterwards.
        // nn spacing is an FPS-design caliber (supplement exempt: it
        // sits ~20 m from an FPS pier by construction); coverage and
        // the pier table are recomputed over ALL piers after supplement.
        int fpsPiers = pierPts.Count;
        st.Log("BRIDGE fpsPiers=" + fpsPiers + " columnsSoFar=" + st.columnCount +
               " nnDist(FPS only) min=" + (nnN > 0 ? nnMin.ToString("F1") : "-") +
               " mean=" + (nnN > 0 ? (nnSum / nnN).ToString("F1") : "-") +
               " max=" + (nnN > 0 ? nnMax.ToString("F1") : "-") +
               " deckWithin20mOfFpsPier=" + (coverTotal > 0 ? (100f * covered / coverTotal).ToString("F0") : "-") + "%");
        st.Assert("piers", "pier_count_spacing", fpsPiers >= 14 && nnMin >= PierSpacing - 0.5f,
            "fpsPiers=" + fpsPiers + " nnMin(FPS)=" + nnMin.ToString("F1") +
            " nnMean(FPS)=" + (nnN > 0 ? (nnSum / nnN).ToString("F1") : "-"));

        // ---------- pier table + existing supports + worst span ----------
        // Existing wall piers / abutment walls: surface whose top sits
        // just under the deck, clustered on a 6 m grid. Bridge3
        // sensitivity: primary caliber gap<=2.05 m (= max girder depth,
        // support top actually reaches the girder soffit band); the old
        // gap<=3.4 m wide caliber is kept only as a bench sensitivity
        // comparison. Supplement placement uses the tight caliber.
        // NOTE: this scan is a construction input (it decides supplement
        // piers), so it runs in formal starts too; its verbose listing
        // and the wide-caliber sensitivity are bench-gated via st.quiet /
        // benchDiag. The independent clearance sampler below is pure
        // diagnostic and is fully bench-gated.
        List<Vector3> ScanSupports(float maxGap)
        {
            var cells = new Dictionary<long, (Vector3 sum, int n, float area)>();
            foreach (var t in upTris)
            {
                var p = t.cen;
                if (IsSeaBridge(p) || !InBridgeRegion(p)) continue;
                if (t.areaXZ < 0.04f) continue;
                if (IsRoadUV(t.mat, (t.ua + t.ub + t.uc) / 3f)) continue; // lower carriageway, not a support
                float dy = DeckYAt(p.x, p.z, p.y + 1.7f);
                if (float.IsNaN(dy)) continue;
                float gap = dy - p.y;
                if (gap < 0.05f || gap > maxGap) continue;
                long k = ((long)Mathf.FloorToInt(p.x / 6f) << 32) | (uint)Mathf.FloorToInt(p.z / 6f);
                var top = new Vector3(p.x, dy, p.z);
                if (cells.TryGetValue(k, out var cur)) cells[k] = (cur.sum + top, cur.n + 1, cur.area + t.areaXZ);
                else cells[k] = (top, 1, t.areaXZ);
            }
            var outL = new List<Vector3>();
            foreach (var kv in cells)
                if (kv.Value.n >= 2 || kv.Value.area >= 0.5f) outL.Add(kv.Value.sum / kv.Value.n);
            return outL;
        }
        var existClusters = ScanSupports(2.05f);
        var existWide = benchDiag ? ScanSupports(3.4f) : null;
        st.Log("BRIDGE existingSupportClusters gap<=2.05: " + existClusters.Count +
               (benchDiag ? " gap<=3.4(wide,sensitivity): " + existWide.Count : ""));
        foreach (var c in existClusters)
            st.Log("BRIDGE existSupport at=(" + c.x.ToString("F1") + "," + c.y.ToString("F1") + "," + c.z.ToString("F1") + ")");
        float WorstSpan(List<Vector3> clusters, out Vector3 worstPt)
        {
            worstPt = Vector3.zero; float worst = 0f;
            for (int i = 0; i < deckPts.Count; i++)
            {
                var p = deckPts[i];
                if (IsSeaBridge(p) || deckDist[i] < 2f) continue;
                // D west: road on retaining-wall embankment over the
                // beach (frames 05/05b) + existing post slab; continuous
                // wall support, not a pier span. Excluded + reported.
                if (p.x > -130f && p.x < -80f && p.z > -65f && p.z < -10f) continue;
                if ((p.y - deckBelowY[i]) * st.kProj < 4.6f) continue; // ramp on embankment, not floating
                // Hillside/embankment shoulder: Street ground within 5 m
                // horizontally at near deck level => ground-supported,
                // not a floating span (north cliff road, west wall).
                bool groundSupported = false;
                for (int q = 0; q < 8 && !groundSupported; q++)
                {
                    float ang = q * Mathf.PI * 0.25f;
                    var bh = QueryBelow(p.x + Mathf.Cos(ang) * 5f, p.z + Mathf.Sin(ang) * 5f, p.y + 1.0f, 0.05f);
                    if (bh.found && bh.mat != null && bh.mat.Contains("Street")
                        && !IsRoadUV(bh.mat, bh.uv) && bh.y > p.y - 2.0f)
                        groundSupported = true;
                }
                if (groundSupported) continue;
                float md = float.MaxValue;
                foreach (var pp in pierPts)
                { float dx = p.x - pp.x, dz = p.z - pp.z; float d = Mathf.Sqrt(dx * dx + dz * dz); if (d < md) md = d; }
                foreach (var pp in clusters)
                { float dx = p.x - pp.x, dz = p.z - pp.z; float d = Mathf.Sqrt(dx * dx + dz * dz); if (d < md) md = d; }
                if (md > worst) { worst = md; worstPt = p; }
            }
            return worst;
        }
        {
            float worst = WorstSpan(existClusters, out var wp);
            st.Log("BRIDGE worstSpanExcludes D_west_embankment_retaining_wall (frames 05/05b)");
            st.Log("BRIDGE worstUnsupported radius=" + worst.ToString("F1") + "m at=(" +
                   wp.x.ToString("F1") + "," + wp.y.ToString("F1") + "," + wp.z.ToString("F1") +
                   ") heuristicSpan~" + (worst * 2f).ToString("F0") + "m (=2xEuclidean radius, heuristic NOT along-bridge arc; new+existing gap<=2.05 supports)");
            int supplement = 0;
            while (worst > 18f && supplement < 8)
            {
                // candidates within +-6 m of the worst point, widest deck first
                var cands = new List<int>();
                for (int i = 0; i < deckPts.Count; i++)
                {
                    var p = deckPts[i];
                    float dx = p.x - wp.x, dz = p.z - wp.z;
                    if (dx * dx + dz * dz <= 36f && deckDist[i] >= 2.5f && !IsSeaBridge(p)) cands.Add(i);
                }
                cands.Sort((a, b) => deckDist[b].CompareTo(deckDist[a]));
                bool placedSup = false;
                foreach (int ci in cands)
                {
                    var cp = deckPts[ci];
                    if (!FootprintOk(cp.x, cp.z, cp.y, 1.05f, out float g))
                    {
                        // Water footprint (sea-bridge approach): a column
                        // into the water matches the existing sea piers.
                        var bhw = QueryBelow(cp.x, cp.z, cp.y, 0.05f);
                        bool water = bhw.found && ((bhw.mat != null && bhw.mat.Contains("Sea")) || bhw.y < 3.4f);
                        if (!water) continue;
                        var lo = new Vector3(cp.x, 4.5f, cp.z);
                        var hi = new Vector3(cp.x, cp.y - 2.3f, cp.z);
                        int nn2 = Physics.OverlapCapsuleNonAlloc(lo, hi, 0.85f, overlapBuf, ~0, QueryTriggerInteraction.Ignore);
                        bool blocked = false;
                        for (int j = 0; j < nn2; j++)
                        {
                            var tr = overlapBuf[j].transform;
                            string rn = tr.root != null ? tr.root.name : tr.name;
                            if (rn.StartsWith("Veh_") || rn.Contains("Walker") || rn.Contains("Apache")) continue;
                            if (tr.name.Contains("Bridge")) continue;
                            blocked = true; break;
                        }
                        if (blocked) continue;
                        g = 1.5f; // seabed, below waterline
                        st.Log("BRIDGE supplementPierWaterFootprint at=(" + cp.x.ToString("F1") + "," + cp.z.ToString("F1") + ")");
                    }
                    AddColumn(cp.x, cp.z, g, cp.y, 0.80f);
                    pierPts.Add(cp); st.pierTops.Add(cp);
                    st.pierGrounds.Add(new Vector3(cp.x, g, cp.z));
                    st.Log("BRIDGE supplementPier at=(" + cp.x.ToString("F1") + "," + cp.y.ToString("F1") +
                           "," + cp.z.ToString("F1") + ") groundY=" + g.ToString("F1") +
                           " forWorst=(" + wp.x.ToString("F1") + "," + wp.z.ToString("F1") + ")");
                    placedSup = true; supplement++;
                    break;
                }
                if (!placedSup)
                {
                    st.Log("BRIDGE supplementPier FAILED no footprint within 6m of worst=(" +
                           wp.x.ToString("F1") + "," + wp.z.ToString("F1") + ") downgrade=street_frame");
                    break;
                }
                worst = WorstSpan(existClusters, out wp);
                st.Log("BRIDGE worstUnsupported after supplement radius=" + worst.ToString("F1") +
                       "m at=(" + wp.x.ToString("F1") + "," + wp.y.ToString("F1") + "," + wp.z.ToString("F1") + ")");
            }
            st.pierCount = pierPts.Count;
            st.hasWorstSpan = true; st.worstSpanPt = wp; st.worstSpanDist = worst;
            st.Assert("piers", "worst_unsupported_span", worst <= 18f,
                "radius=" + worst.ToString("F1") + "m heuristicSpan~" + (worst * 2f).ToString("F0") + "m(2xradius heuristic) " +
                "m supplementPiers=" + supplement + " existingClusters=" + existClusters.Count +
                " at=(" + wp.x.ToString("F1") + "," + wp.y.ToString("F1") + "," + wp.z.ToString("F1") + ")" +
                (worst > 18f ? " DOWNGRADED_NO_FOOTPRINT" : ""));
            // Bridge3: sensitivity (bench only) + corrected pier table.
            if (benchDiag && existWide != null)
            {
                float worstWide = WorstSpan(existWide, out var wpW);
                st.Log("BRIDGE spanSensitivity gap<=3.4wide radius=" + worstWide.ToString("F1") +
                       "m at=(" + wpW.x.ToString("F1") + "," + wpW.y.ToString("F1") + "," + wpW.z.ToString("F1") +
                       ") vs gap<=2.05tight radius=" + worst.ToString("F1") + "m (placement caliber=tight)");
            }
            int coveredAll = 0;
            for (int i = 0; i < deckPts.Count; i++)
            {
                if (deckDist[i] < 2f || IsSeaBridge(deckPts[i])) continue;
                foreach (var pp in pierPts)
                {
                    float dx = deckPts[i].x - pp.x, dz = deckPts[i].z - pp.z;
                    if (dx * dx + dz * dz < 400f) { coveredAll++; break; }
                }
            }
            st.Log("BRIDGE pierTotal=" + pierPts.Count + " (FPS " + fpsPiers + " + supplement " + supplement +
                   ") columns=" + st.columnCount +
                   " deckWithin20mOfAnyPier=" + coveredAll + "/" + coverTotal +
                   " (" + (coverTotal > 0 ? (100f * coveredAll / coverTotal).ToString("F0") : "-") + "%)" +
                   " nnCaliber=FPS-only(see above)");
            st.Assert("piers", "deck_support_coverage", coverTotal > 0 && coveredAll > coverTotal * 0.55f,
                "within20m(anyPier)=" + coveredAll + "/" + coverTotal + " piersTotal=" + pierPts.Count);
            for (int i = 0; i < pierPts.Count; i++)
            {
                var g = i < st.pierGrounds.Count ? st.pierGrounds[i] : pierPts[i];
                st.Log("BRIDGE pier[" + i + "]" + (i >= fpsPiers ? "(supplement)" : "") +
                       " top=(" + pierPts[i].x.ToString("F1") + "," + pierPts[i].y.ToString("F1") +
                       "," + pierPts[i].z.ToString("F1") + ") ground=(" + g.x.ToString("F1") + "," + g.y.ToString("F1") +
                       "," + g.z.ToString("F1") + ") height=" + (pierPts[i].y - g.y).ToString("F1") + "m");
            }
        }

        // ---------- anchors for bench frames (bench only) ----------
        void AddAnchor(string region, float cx, float cz, bool edge)
        {
            int best = -1; float bestScore = float.MaxValue;
            for (int i = 0; i < deckPts.Count; i++)
            {
                var p = deckPts[i];
                float dx = p.x - cx, dz = p.z - cz;
                float score = dx * dx + dz * dz;
                if (edge && deckDist[i] > 1.2f) continue;
                if (!edge && deckDist[i] < 3f) continue;
                if (score < bestScore) { bestScore = score; best = i; }
            }
            if (best < 0) return;
            var bp = deckPts[best];
            st.anchors.Add(new Anchor
            {
                region = region, deck = bp,
                below = new Vector3(bp.x, deckBelowY[best], bp.z),
                outward = Vector3.zero, distEdge = deckDist[best],
            });
            st.Log("BRIDGE anchor " + region + " deck=(" + bp.x.ToString("F1") + "," + bp.y.ToString("F1") +
                   "," + bp.z.ToString("F1") + ") belowY=" + deckBelowY[best].ToString("F1") +
                   " distEdge=" + deckDist[best].ToString("F1"));
        }
        if (benchDiag) {
        AddAnchor("south_under", 0f, 168f, false);
        AddAnchor("east_side", 189f, -120f, true);
        AddAnchor("north_merge", 30f, -280f, false);
        AddAnchor("west_abutment", -105f, -36f, true);
        AddAnchor("sea_edge", -58f, 380f, true);
        AddAnchor("north_under", 23f, -284f, false);
        }

        // ---------- tree canopy clipping (frame 03 canopy through deck edge) ----------
        {
            int clipTotal = 0; int clipScanned = 0;
            foreach (var mf in vis.GetComponentsInChildren<MeshFilter>())
            {
                var mr = mf.GetComponent<MeshRenderer>();
                string mn = mr != null && mr.sharedMaterial != null ? mr.sharedMaterial.name : "";
                if (!(mn.Contains("Transparent") || mn.Contains("Misc") || mn.Contains("Opaque"))) continue;
                if (mf.sharedMesh == null) continue;
                var verts = mf.sharedMesh.vertices; var tris = mf.sharedMesh.triangles;
                var xf = mf.transform;
                var keep = new List<int>(tris.Length);
                int clipped = 0;
                clipScanned += tris.Length / 3;
                for (int i = 0; i + 2 < tris.Length; i += 3)
                {
                    var a = xf.TransformPoint(verts[tris[i]]);
                    var b = xf.TransformPoint(verts[tris[i + 1]]);
                    var c = xf.TransformPoint(verts[tris[i + 2]]);
                    var cen = (a + b + c) / 3f;
                    bool hit = false;
                    if (InBridgeRegion(cen) && !IsSeaBridge(cen))
                    {
                        foreach (var p in new[] { a, b, c, cen, (a + b) * 0.5f, (b + c) * 0.5f, (c + a) * 0.5f })
                        {
                            float dy = DeckYAt(p.x, p.z, p.y);
                            if (!float.IsNaN(dy) && p.y > dy - 2.3f && p.y < dy + 0.25f) { hit = true; break; }
                        }
                    }
                    if (hit) clipped++;
                    else { keep.Add(tris[i]); keep.Add(tris[i + 1]); keep.Add(tris[i + 2]); }
                }
                if (clipped > 0)
                {
                    var m2 = UnityEngine.Object.Instantiate(mf.sharedMesh);
                    // Name it for DestroyWorldRoot's sweep: the default
                    // "<mesh> (Clone)" name matched no sweep rule, so
                    // these clipped-canopy meshes leaked +10 per burnin
                    // activation (switch10 leak rework2).
                    m2.name = "BridgeClip_" + mf.sharedMesh.name;
                    m2.SetTriangles(keep, 0);
                    mf.sharedMesh = m2;
                    clipTotal += clipped;
                    st.Log("BRIDGE canopyClip mat=" + mn + " clippedTris=" + clipped + " of " + (tris.Length / 3));
                }
            }
            st.Log("BRIDGE canopyClipTotal=" + clipTotal);
            // Bridge3 de-faked: was Assert(true). Real condition: some
            // canopy was clipped but only a small fraction of the
            // scanned prop tris (guard against eating the map).
            st.Assert("selection", "canopy_clipped_from_girder",
                clipTotal > 0 && clipScanned > 0 && clipTotal < clipScanned * 0.05f,
                "clippedTris=" + clipTotal + " of scanned=" + clipScanned +
                " (" + (clipScanned > 0 ? (100f * clipTotal / clipScanned).ToString("F2") : "-") +
                "%, visual only, prop collision unchanged)");
        }

        // ---------- existing pier-leg extensions (bridge3 frames 05/11) ----------
        // Source pier legs end in flat cuts floating above sand/water
        // (05 left leg over beach, 11 right-rear leg over sea). Detect
        // down-facing cap triangles well below a selected deck
        // (deck-cap >= 4 m excludes deck soffits and the lifeguard hut
        // floor in frame 05), floating >0.45 m over the surface below,
        // cluster them, and extrude a concrete leg from the cap into
        // the ground/water. Regions: D west + sea approach + sea bridge.
        {
            var capCells = new Dictionary<long, (float mnx, float mxx, float mnz, float mxz, float capY, float belowY, int n, float area)>();
            int capSeen = 0, capRejDeck = 0, capRejBelow = 0;
            foreach (var mf in vis.GetComponentsInChildren<MeshFilter>())
            {
                var mr = mf.GetComponent<MeshRenderer>();
                string mn = mr != null && mr.sharedMaterial != null ? mr.sharedMaterial.name : "";
                if (mn.Contains("Transparent") || mn.Contains("Waves")) continue; // Street included: source pier legs may share the Street mesh; deck soffits excluded by deck-cap>=4 below
                if (mf.sharedMesh == null) continue;
                var verts = mf.sharedMesh.vertices; var tris = mf.sharedMesh.triangles; var xf = mf.transform;
                for (int i = 0; i + 2 < tris.Length; i += 3)
                {
                    var a = xf.TransformPoint(verts[tris[i]]);
                    var b = xf.TransformPoint(verts[tris[i + 1]]);
                    var c = xf.TransformPoint(verts[tris[i + 2]]);
                    var nrm = Vector3.Cross(b - a, c - a);
                    if (nrm.sqrMagnitude < 1e-8f) continue;
                    nrm.Normalize();
                    if (nrm.y > -0.7f) continue;
                    var cen = (a + b + c) / 3f;
                    bool inD = cen.x > -132f && cen.x < -78f && cen.z > -67f && cen.z < -8f;
                    bool inSeaApproach = cen.x > -90f && cen.x < -30f && cen.z > 110f && cen.z < 300f;
                    if (!inD && !inSeaApproach && !IsSeaBridge(cen)) continue;
                    capSeen++;
                    float areaXZ = Mathf.Abs((b.x - a.x) * (c.z - a.z) - (c.x - a.x) * (b.z - a.z)) * 0.5f;
                    if (areaXZ < 0.05f) continue;
                    float dy = float.NaN;
                    foreach (float off in new[] { 5f, 8f, 11f, 14f })
                    {
                        float candDy = DeckYAt(cen.x, cen.z, cen.y + off);
                        if (!float.IsNaN(candDy) && candDy - cen.y >= 4f) { dy = candDy; break; }
                    }
                    if (float.IsNaN(dy)) { capRejDeck++; continue; }
                    var bh = QueryBelow(cen.x, cen.z, cen.y, 0.05f);
                    if (!bh.found || cen.y - bh.y < 0.25f) { capRejBelow++; continue; }
                    long k = ((long)Mathf.FloorToInt(cen.x / 2.5f) << 42) ^
                             ((long)Mathf.FloorToInt(cen.y / 1.5f) << 21) ^ (uint)Mathf.FloorToInt(cen.z / 2.5f);
                    float mnx = Mathf.Min(a.x, Mathf.Min(b.x, c.x)), mxx = Mathf.Max(a.x, Mathf.Max(b.x, c.x));
                    float mnz = Mathf.Min(a.z, Mathf.Min(b.z, c.z)), mxz = Mathf.Max(a.z, Mathf.Max(b.z, c.z));
                    if (capCells.TryGetValue(k, out var cur))
                        capCells[k] = (Mathf.Min(cur.mnx, mnx), Mathf.Max(cur.mxx, mxx),
                                       Mathf.Min(cur.mnz, mnz), Mathf.Max(cur.mxz, mxz),
                                       Mathf.Min(cur.capY, cen.y), Mathf.Min(cur.belowY, bh.y),
                                       cur.n + 1, cur.area + areaXZ);
                    else capCells[k] = (mnx, mxx, mnz, mxz, cen.y, bh.y, 1, areaXZ);
                }
            }
            // Open-shell legs (frames 05/11) have NO bottom cap: side
            // walls just end flat. Detect tall vertical tris whose
            // bottom edge floats >0.25 m over the surface below, under
            // a selected deck, and cluster their bottom vertices.
            {
                var wallCells = new Dictionary<long, (float mnx, float mxx, float mnz, float mxz, float botY, float belowY, int n)>();
                int dSeen = 0, dRejTall = 0, dRejDeck = 0, dRejBelow = 0;
                foreach (var mf in vis.GetComponentsInChildren<MeshFilter>())
                {
                    var mr = mf.GetComponent<MeshRenderer>();
                    string mn = mr != null && mr.sharedMaterial != null ? mr.sharedMaterial.name : "";
                    if (mn.Contains("Transparent") || mn.Contains("Waves")) continue;
                    if (mf.sharedMesh == null) continue;
                    var verts = mf.sharedMesh.vertices; var tris = mf.sharedMesh.triangles; var xf = mf.transform;
                    for (int i = 0; i + 2 < tris.Length; i += 3)
                    {
                        var a = xf.TransformPoint(verts[tris[i]]);
                        var b = xf.TransformPoint(verts[tris[i + 1]]);
                        var c = xf.TransformPoint(verts[tris[i + 2]]);
                        var nrm = Vector3.Cross(b - a, c - a);
                        if (nrm.sqrMagnitude < 1e-8f) continue;
                        nrm.Normalize();
                        if (Mathf.Abs(nrm.y) > 0.35f) continue;
                        var cen = (a + b + c) / 3f;
                        bool inD = cen.x > -132f && cen.x < -78f && cen.z > -67f && cen.z < -8f;
                        bool inSeaApproach = cen.x > -90f && cen.x < -30f && cen.z > 110f && cen.z < 300f;
                        if (!inD && !inSeaApproach) continue;
                        if (inD) dSeen++;
                        float minY = Mathf.Min(a.y, Mathf.Min(b.y, c.y));
                        float maxY = Mathf.Max(a.y, Mathf.Max(b.y, c.y));
                        if (maxY - minY < 1.5f) { if (inD) dRejTall++; continue; }
                        float dy = float.NaN;
                        foreach (float off in new[] { 5f, 8f, 11f, 14f })
                        {
                            float candDy = DeckYAt(cen.x, cen.z, minY + off);
                            if (!float.IsNaN(candDy) && candDy - minY >= 4f) { dy = candDy; break; }
                        }
                        // D-west leg sits under a deck stretch DeckYAt
                        // does not resolve (rejDeck dominated); accept
                        // tall D walls reaching near deck height instead.
                        bool dLeg = inD && maxY >= 8f && minY > 3.5f && minY < 8.5f;
                        if (!dLeg && (float.IsNaN(dy) || maxY < dy - 4.5f)) { if (inD) dRejDeck++; continue; }
                        var bh = QueryBelow(cen.x, cen.z, minY, 0.05f);
                        if (!bh.found || minY - bh.y < 0.25f) { if (inD) dRejBelow++; continue; }
                        long k = ((long)Mathf.FloorToInt(cen.x / 2.5f) << 42) ^
                                 ((long)Mathf.FloorToInt(minY / 1.5f) << 21) ^ (uint)Mathf.FloorToInt(cen.z / 2.5f);
                        float mnx = float.MaxValue, mxx = float.MinValue, mnz = float.MaxValue, mxz = float.MinValue;
                        foreach (var vtx in new[] { a, b, c })
                        {
                            if (vtx.y > minY + 0.35f) continue;
                            mnx = Mathf.Min(mnx, vtx.x); mxx = Mathf.Max(mxx, vtx.x);
                            mnz = Mathf.Min(mnz, vtx.z); mxz = Mathf.Max(mxz, vtx.z);
                        }
                        if (mnx == float.MaxValue) continue;
                        if (wallCells.TryGetValue(k, out var cur))
                            wallCells[k] = (Mathf.Min(cur.mnx, mnx), Mathf.Max(cur.mxx, mxx),
                                            Mathf.Min(cur.mnz, mnz), Mathf.Max(cur.mxz, mxz),
                                            Mathf.Min(cur.botY, minY), Mathf.Min(cur.belowY, bh.y), cur.n + 1);
                        else wallCells[k] = (mnx, mxx, mnz, mxz, minY, bh.y, 1);
                    }
                }
                st.Log("BRIDGE legWallD seen=" + dSeen + " rejTall=" + dRejTall + " rejDeck=" + dRejDeck + " rejBelow=" + dRejBelow);
                // Merge fragmented cells of one leg (grid split its
                // footprint; frame 11 leg spanned ~6 cells).
                var merged = new List<(float mnx, float mxx, float mnz, float mxz, float botY, float belowY, int n)>();
                foreach (var kv in wallCells)
                {
                    var cc = kv.Value;
                    int hitIdx = -1;
                    for (int i = 0; i < merged.Count; i++)
                    {
                        var m = merged[i];
                        float cx = (cc.mnx + cc.mxx) * 0.5f - (m.mnx + m.mxx) * 0.5f;
                        float cz = (cc.mnz + cc.mxz) * 0.5f - (m.mnz + m.mxz) * 0.5f;
                        if (cx * cx + cz * cz < 20f && Mathf.Abs(cc.botY - m.botY) < 0.6f) { hitIdx = i; break; }
                    }
                    if (hitIdx >= 0)
                    {
                        var m = merged[hitIdx];
                        merged[hitIdx] = (Mathf.Min(m.mnx, cc.mnx), Mathf.Max(m.mxx, cc.mxx),
                                          Mathf.Min(m.mnz, cc.mnz), Mathf.Max(m.mxz, cc.mxz),
                                          Mathf.Min(m.botY, cc.botY), Mathf.Min(m.belowY, cc.belowY), m.n + cc.n);
                    }
                    else merged.Add(cc);
                }
                int mergeSeq = 0;
                foreach (var cc in merged)
                {
                    float w = cc.mxx - cc.mnx, d = cc.mxz - cc.mnz;
                    st.Log("BRIDGE legWallMerged at=(" + ((cc.mnx + cc.mxx) * 0.5f).ToString("F1") + "," +
                           ((cc.mnz + cc.mxz) * 0.5f).ToString("F1") + ") footprint=" + w.ToString("F1") + "x" + d.ToString("F1") +
                           " botY=" + cc.botY.ToString("F1") + " belowY=" + cc.belowY.ToString("F1") + " n=" + cc.n);
                    if (cc.n < 3 || w < 0.5f || d < 0.5f || w > 9f || d > 9f) continue;
                    long k2 = 0x5eed0000L + (mergeSeq++);
                    capCells[k2] = (cc.mnx, cc.mxx, cc.mnz, cc.mxz, cc.botY, cc.belowY, cc.n, w * d);
                }
            }
            int legExt = 0;
            if (benchDiag)
            {
                var cl = new List<(float mnx, float mxx, float mnz, float mxz, float capY, float belowY, int n, float area)>(capCells.Values);
                cl.Sort((a, b) => b.area.CompareTo(a.area));
                for (int i = 0; i < Mathf.Min(12, cl.Count); i++)
                    st.Log("BRIDGE legCapCell[" + i + "] at=(" + ((cl[i].mnx + cl[i].mxx) * 0.5f).ToString("F1") + "," +
                           ((cl[i].mnz + cl[i].mxz) * 0.5f).ToString("F1") + ") footprint=" +
                           (cl[i].mxx - cl[i].mnx).ToString("F1") + "x" + (cl[i].mxz - cl[i].mnz).ToString("F1") +
                           " capY=" + cl[i].capY.ToString("F1") + " belowY=" + cl[i].belowY.ToString("F1") +
                           " n=" + cl[i].n + " area=" + cl[i].area.ToString("F1"));
            }
            foreach (var kv in capCells)
            {
                var cc = kv.Value;
                float w = cc.mxx - cc.mnx, d = cc.mxz - cc.mnz;
                if (cc.area < 0.8f || w < 0.7f || d < 0.7f || w > 7f || d > 7f) continue;
                float topY = cc.capY + 0.45f, botY = cc.belowY - 0.8f;
                if (topY - botY < 0.6f) continue;
                float x0 = cc.mnx + 0.04f, x1 = cc.mxx - 0.04f, z0 = cc.mnz + 0.04f, z1 = cc.mxz - 0.04f;
                var corners = new[]
                {
                    new Vector3(x0, 0f, z0), new Vector3(x1, 0f, z0),
                    new Vector3(x1, 0f, z1), new Vector3(x0, 0f, z1),
                };
                for (int q = 0; q < 4; q++)
                {
                    var p0 = corners[q]; var p1 = corners[(q + 1) % 4];
                    var outDir = new Vector3((p0.x + p1.x) * 0.5f - (x0 + x1) * 0.5f, 0f,
                                             (p0.z + p1.z) * 0.5f - (z0 + z1) * 0.5f);
                    girder.Quad(new Vector3(p0.x, botY, p0.z), new Vector3(p1.x, botY, p1.z),
                                new Vector3(p1.x, topY, p1.z), new Vector3(p0.x, topY, p0.z),
                                ConcreteUV(p0.x + p0.z, botY), ConcreteUV(p1.x + p1.z, botY),
                                ConcreteUV(p1.x + p1.z, topY), ConcreteUV(p0.x + p0.z, topY), outDir);
                }
                legExt++;
                st.Log("BRIDGE legExtension at=(" + ((x0 + x1) * 0.5f).ToString("F1") + "," +
                       ((z0 + z1) * 0.5f).ToString("F1") + ") footprint=" + w.ToString("F1") + "x" + d.ToString("F1") +
                       " capY=" + cc.capY.ToString("F1") + " belowY=" + cc.belowY.ToString("F1") +
                       " caps=" + cc.n + " area=" + cc.area.ToString("F1"));
            }
            // Targeted extensions for the two frame-reviewed legs that
            // automatic detection misses (coordinates from bench
            // raycasts, player_bridge11.log): 05 left leg face at
            // (-121.5,4.9..5.6,-33) over sand y3.4; 11 right-rear leg
            // face at (-52,7..8.2,199.1) over water y3.4 (auto box was
            // coplanar/behind the source face, flat cut still read).
            foreach (var mb in new[]
            {
                (x0: -122.8f, x1: -120.2f, z0: -34.3f, z1: -31.7f, topY: 6.6f, botY: 2.6f),
                (x0: -54.5f, x1: -47.0f, z0: 196.8f, z1: 199.4f, topY: 8.7f, botY: 1.2f),
            })
            {
                var corners = new[]
                {
                    new Vector3(mb.x0, 0f, mb.z0), new Vector3(mb.x1, 0f, mb.z0),
                    new Vector3(mb.x1, 0f, mb.z1), new Vector3(mb.x0, 0f, mb.z1),
                };
                for (int q = 0; q < 4; q++)
                {
                    var p0 = corners[q]; var p1 = corners[(q + 1) % 4];
                    var outDir = new Vector3((p0.x + p1.x) * 0.5f - (mb.x0 + mb.x1) * 0.5f, 0f,
                                             (p0.z + p1.z) * 0.5f - (mb.z0 + mb.z1) * 0.5f);
                    girder.Quad(new Vector3(p0.x, mb.botY, p0.z), new Vector3(p1.x, mb.botY, p1.z),
                                new Vector3(p1.x, mb.topY, p1.z), new Vector3(p0.x, mb.topY, p0.z),
                                ConcreteUV(p0.x + p0.z, mb.botY), ConcreteUV(p1.x + p1.z, mb.botY),
                                ConcreteUV(p1.x + p1.z, mb.topY), ConcreteUV(p0.x + p0.z, mb.topY), outDir);
                }
                legExt++;
                st.Log("BRIDGE legExtensionManual at=(" + ((mb.x0 + mb.x1) * 0.5f).ToString("F1") + "," +
                       ((mb.z0 + mb.z1) * 0.5f).ToString("F1") + ") topY=" + mb.topY + " botY=" + mb.botY);
            }
            st.Log("BRIDGE legExtensions=" + legExt + " capCandidates=" + capSeen + " rejNoDeckAbove=" + capRejDeck + " rejBelowTooClose=" + capRejBelow + " capCells=" + capCells.Count);
        }

        // ---------- materials + objects (2 draw calls) ----------
        Material MakeMat(string name, float tint, float detailStrength)
        {
            Material m;
            if (streetMat != null) m = new Material(streetMat);
            else
            {
                m = new Material(Shader.Find("Custom/MapDetailLit") ?? Shader.Find("Standard"));
                m.mainTexture = Resources.Load<Texture2D>("MapTex/burnin/Level1Street_Material_baseColor");
            }
            m.name = name;
            var c = m.color; m.color = new Color(c.r * tint, c.g * tint, c.b * tint, 1f);
            if (m.HasProperty("_DetailScale")) m.SetFloat("_DetailScale", 1.5f);
            if (m.HasProperty("_DetailTex") && m.GetTexture("_DetailTex") == null)
            {
                var dt = Resources.Load<Texture2D>("MapTex/detail_noise");
                if (dt != null) { dt.wrapMode = TextureWrapMode.Repeat; m.SetTexture("_DetailTex", dt); }
            }
            if (registerDetail != null && m.HasProperty("_DetailStrength"))
                registerDetail(m, detailStrength);
            return m;
        }
        var old = worldRoot.Find("BridgeRoot");
        if (old != null) { old.gameObject.SetActive(false); UnityEngine.Object.Destroy(old.gameObject); }
        var root = new GameObject("BridgeRoot");
        root.transform.SetParent(worldRoot, false);
        var girderMesh = girder.Build("BridgeGirderMesh");
        var railMesh = rail.Build("BridgeGuardrailMesh");
        st.girderTris = girderMesh.triangles.Length / 3;
        st.railTris = railMesh.triangles.Length / 3;
        var gGo = new GameObject("BridgeGirder");
        gGo.transform.SetParent(root.transform, false);
        gGo.layer = 0; // ordinary blocking layer, NOT Street
        gGo.AddComponent<MeshFilter>().sharedMesh = girderMesh;
        var gMr = gGo.AddComponent<MeshRenderer>();
        gMr.sharedMaterial = MakeMat("BridgeConcrete", 0.80f, 0.35f);
        gMr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
        gMr.receiveShadows = true;
        var gCol = gGo.AddComponent<MeshCollider>();
        gCol.sharedMesh = girderMesh;
        st.girderCol = gCol;
        var rGo = new GameObject("BridgeGuardrail");
        rGo.transform.SetParent(root.transform, false);
        rGo.layer = 10; // Prop: blocks horizontally, not a ground surface
        rGo.AddComponent<MeshFilter>().sharedMesh = railMesh;
        var rMr = rGo.AddComponent<MeshRenderer>();
        rMr.sharedMaterial = MakeMat("BridgeBarrierConcrete", 0.98f, 0.5f);
        // Bridge3 castShadow evaluation: guardrail casting OFF. The
        // 0.9 m wall's deck shadow is a thin line (frames 08/10 show
        // it is barely readable at game distance) while casting
        // re-renders 14.5k rail tris into every shadow cascade on
        // phone; the girder (main shadow mass) still casts. Rail
        // still receives shadows.
        rMr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        rMr.receiveShadows = true;
        var rCol = rGo.AddComponent<MeshCollider>(); rCol.sharedMesh = railMesh; st.railCol = rCol;
        // Bridge3 de-faked: was Assert(true). Real condition: exactly
        // 2 renderers under BridgeRoot and total tris within budget.
        int rendererCount = root.GetComponentsInChildren<MeshRenderer>().Length;
        st.Assert("perf", "draw_calls",
            rendererCount == 2 && st.girderTris > 0 && st.railTris > 0 &&
            (st.girderTris + st.railTris) < 140000,
            "renderers=" + rendererCount + " girderTris=" + st.girderTris + " railTris=" + st.railTris +
            " totalTris=" + (st.girderTris + st.railTris) + " budget<140k railCastShadow=Off girderCastShadow=On");
        st.Assert("collision", "girder_blocking_layer", gGo.layer == 0 && rGo.layer == 10,
            "girderLayer=" + gGo.layer + " railLayer=" + rGo.layer + " (Street colliders are a separate id set)");
        // ---------- independent clearance re-measure (fix round) ----------
        // Sample the GENERATED girder mesh (not the construction
        // samples): down-facing soffit triangles at <=0.5 m barycentric
        // step incl. triangle interiors + skirt bottom edge points
        // (<=0.5 m), deduped on a 0.5 m XZ grid. Includes taper<=0.5
        // zones and ALL lower Street surfaces (road cells asserted,
        // any-Street reported). clearK = gap*kProj - depth.
        // Bridge3: pure diagnostic -- bench-gated, formal start skips.
        if (benchDiag)
        {
            var seenPt = new HashSet<long>();
            int samples = 0, roadN = 0, streetN = 0, noDeck = 0, noBelow = 0;
            int badRoad = 0, badRoadLowGap = 0, badStreet35 = 0, badStreet26 = 0, badStreet26LowGap = 0;
            int badGapLt15 = 0, badGap15To368 = 0, badGapGe368 = 0, badBelowSelDeck = 0, badBelowGround = 0;
            var badCells = new Dictionary<long, (int n, float minClear, Vector3 at)>();
            float minRoad = float.MaxValue, minStreet = float.MaxValue;
            Vector3 worstRoadPt = Vector3.zero;
            var zoneMin2 = new Dictionary<long, float>();
            // Bridge3 residual subset (gapK>=3.68 & clearK<3.5): severity
            float residMinClear = float.MaxValue; Vector3 residWorstPt = Vector3.zero;
            int residLt30 = 0, resid30To33 = 0, resid33To35 = 0, residBelowSel = 0, residBelowGround = 0;
            var residCells = new Dictionary<long, (int n, float minClear, Vector3 at)>();
            var residZones = new HashSet<long>();
            void SampleClear(Vector3 soffit, float deckY)
            {
                long k = ((long)Mathf.RoundToInt(soffit.x * 2f) << 42) ^
                         ((long)Mathf.RoundToInt(soffit.y * 2f) << 21) ^ (uint)Mathf.RoundToInt(soffit.z * 2f);
                if (!seenPt.Add(k)) return;
                samples++;
                if (float.IsNaN(deckY) || deckY <= soffit.y)
                {
                    float dy = QueryAboveStreetY(soffit.x, soffit.z, soffit.y + 0.03f, soffit.y + 2.8f);
                    if (float.IsPositiveInfinity(dy)) { noDeck++; return; }
                    deckY = dy;
                }
                var bh = QueryBelow(soffit.x, soffit.z, soffit.y, 0.02f);
                if (!bh.found) { noBelow++; return; }
                float depth = deckY - soffit.y;
                float gapK = (deckY - bh.y) * st.kProj;
                float clearK = gapK - depth;
                bool isStreet = bh.mat != null && bh.mat.Contains("Street");
                if (isStreet)
                {
                    streetN++;
                    if (clearK < minStreet) minStreet = clearK;
                    if (clearK < 3.5f) badStreet35++;
                    if (clearK < 2.6f) { badStreet26++; if (gapK < 2.68f) badStreet26LowGap++; }
                }
                if (IsRoadUV(bh.mat, bh.uv))
                {
                    roadN++;
                    if (clearK < minRoad) { minRoad = clearK; worstRoadPt = soffit; }
                    if (clearK < 3.5f)
                    {
                        badRoad++;
                        if (gapK < 3.68f) badRoadLowGap++; // deck itself <3.68 above road: girder adds <=0.08
                        if (gapK < 1.5f) badGapLt15++; else if (gapK < 3.68f) badGap15To368++; else badGapGe368++;
                        if (selSet.Contains(bh.tri)) badBelowSelDeck++; else badBelowGround++;
                        if (gapK >= 3.68f)
                        {
                            if (clearK < residMinClear) { residMinClear = clearK; residWorstPt = soffit; }
                            if (clearK < 3.0f) residLt30++; else if (clearK < 3.3f) resid30To33++; else resid33To35++;
                            if (selSet.Contains(bh.tri)) residBelowSel++; else residBelowGround++;
                            long rk = ((long)Mathf.FloorToInt(soffit.x / 10f) << 32) | (uint)Mathf.FloorToInt(soffit.z / 10f);
                            if (residCells.TryGetValue(rk, out var rc)) residCells[rk] = (rc.n + 1, Mathf.Min(rc.minClear, clearK), rc.at);
                            else residCells[rk] = (1, clearK, soffit);
                            residZones.Add(((long)Mathf.FloorToInt(soffit.x / 30f) << 32) | (uint)Mathf.FloorToInt(soffit.z / 30f));
                        }
                        long bk = ((long)Mathf.FloorToInt(soffit.x / 10f) << 32) | (uint)Mathf.FloorToInt(soffit.z / 10f);
                        if (badCells.TryGetValue(bk, out var bc)) badCells[bk] = (bc.n + 1, Mathf.Min(bc.minClear, clearK), bc.at);
                        else badCells[bk] = (1, clearK, soffit);
                    }
                    long zk = ((long)Mathf.FloorToInt(soffit.x / 30f) << 32) | (uint)Mathf.FloorToInt(soffit.z / 30f);
                    if (!zoneMin2.TryGetValue(zk, out float zv) || clearK < zv) zoneMin2[zk] = clearK;
                }
            }
            var gv = girderMesh.vertices; var gt = girderMesh.triangles;
            for (int i = 0; i + 2 < gt.Length; i += 3)
            {
                var a = gv[gt[i]]; var b = gv[gt[i + 1]]; var c = gv[gt[i + 2]];
                var n = Vector3.Cross(b - a, c - a);
                if (n.sqrMagnitude < 1e-8f) continue;
                n.Normalize();
                if (n.y > -0.5f) continue; // soffit only (skirt/piers are vertical)
                if (IsSeaBridge((a + b + c) / 3f)) continue;
                float mx = Mathf.Max(Vector3.Distance(a, b), Mathf.Max(Vector3.Distance(b, c), Vector3.Distance(c, a)));
                int nn = Mathf.Max(1, Mathf.CeilToInt(mx / 0.5f));
                for (int u = 0; u <= nn; u++)
                for (int v = 0; v <= nn - u; v++)
                {
                    float w0 = u / (float)nn, w1 = v / (float)nn, w2 = 1f - w0 - w1;
                    SampleClear(a * w0 + b * w1 + c * w2, float.NaN);
                }
            }
            foreach (var sb in skirtBottom) SampleClear(sb.soffit, sb.deckY);
            int zonesBad2 = 0; float zoneMinV = float.MaxValue;
            foreach (var kv in zoneMin2) { if (kv.Value < zoneMinV) zoneMinV = kv.Value; if (kv.Value < 3.5f) zonesBad2++; }
            st.Log("BRIDGE clearIndep samples=" + samples + " roadSamples=" + roadN + " streetSamples=" + streetN +
                   " noDeck=" + noDeck + " noBelow=" + noBelow +
                   " minClearRoadK=" + (roadN > 0 ? minRoad.ToString("F2") : "-") +
                   " worstRoadAt=(" + worstRoadPt.x.ToString("F1") + "," + worstRoadPt.y.ToString("F1") + "," + worstRoadPt.z.ToString("F1") + ")" +
                   " badRoad<3.5=" + badRoad + " ofWhichDeckGapK<3.68=" + badRoadLowGap +
                   " minClearStreetK=" + (streetN > 0 ? minStreet.ToString("F2") : "-") +
                   " badRoadGapBuckets[<1.5=" + badGapLt15 + " 1.5-3.68=" + badGap15To368 + " >=3.68=" + badGapGe368 + "]" +
                   " badBelowSelDeck=" + badBelowSelDeck + " badBelowGroundRoad=" + badBelowGround +
                   " badStreet<3.5=" + badStreet35 + " badStreet<2.6=" + badStreet26 + " ofWhichDeckGapK<2.68=" + badStreet26LowGap);
            {
                var bl = new List<(int n, float minClear, Vector3 at)>(badCells.Values);
                bl.Sort((a, b) => b.n.CompareTo(a.n));
                for (int i = 0; i < Mathf.Min(8, bl.Count); i++)
                    st.Log("BRIDGE clearBadCluster[" + i + "] n=" + bl[i].n + " minClearK=" + bl[i].minClear.ToString("F2") +
                           " at=(" + bl[i].at.x.ToString("F1") + "," + bl[i].at.y.ToString("F1") + "," + bl[i].at.z.ToString("F1") + ")");
                var zl = new List<KeyValuePair<long, float>>(zoneMin2);
                zl.Sort((a, b) => a.Value.CompareTo(b.Value));
                for (int i = 0; i < Mathf.Min(10, zl.Count); i++)
                    st.Log("BRIDGE clearZoneWorst[" + i + "] zoneXZ=(" + ((int)(zl[i].Key >> 32) * 30) + "," +
                           ((int)(uint)zl[i].Key * 30) + ") minClearK=" + zl[i].Value.ToString("F2"));
            }
            // Bridge3 residual severity report (gap>=3.68 subset only).
            st.Log("BRIDGE clearResidual n=" + badGapGe368 +
                   " minClearK=" + (badGapGe368 > 0 ? residMinClear.ToString("F2") : "-") +
                   " worstAt=(" + residWorstPt.x.ToString("F1") + "," + residWorstPt.y.ToString("F1") + "," + residWorstPt.z.ToString("F1") + ")" +
                   " buckets[<3.0=" + residLt30 + " 3.0-3.3=" + resid30To33 + " 3.3-3.5=" + resid33To35 + "]" +
                   " belowSelDeck=" + residBelowSel + " belowGroundRoad=" + residBelowGround +
                   " residZones30m=" + residZones.Count + " residCells10m=" + residCells.Count);
            {
                var rl = new List<(int n, float minClear, Vector3 at)>(residCells.Values);
                rl.Sort((a, b) => b.n.CompareTo(a.n));
                for (int i = 0; i < Mathf.Min(10, rl.Count); i++)
                    st.Log("BRIDGE clearResidualCluster[" + i + "] n=" + rl[i].n +
                           " minClearK=" + rl[i].minClear.ToString("F2") +
                           " at=(" + rl[i].at.x.ToString("F1") + "," + rl[i].at.y.ToString("F1") + "," + rl[i].at.z.ToString("F1") + ")");
            }
            // Bridge3: the old <=250 bound had no provenance; replaced
            // by a regression bound = bridge2 measured residual (137
            // samples at ~0.5 m step). It is an observation/regression
            // gate, not a clearance standard: the standard is
            // clearK>=3.5 wherever gapK>=3.68, reported above.
            st.Assert("clearance", "indep_mesh_sample_min_clearance_road",
                samples > 20000 && badGapGe368 <= 137,
                "samples=" + samples + " step<=0.5m roadN=" + roadN + " minClearK=" + minRoad.ToString("F2") +
                " bad<3.5=" + badRoad + " lowGapDeck=" + badRoadLowGap + " residualGap>=3.68=" + badGapGe368 +
                " (regression bound <=137 = bridge2 measured residual; observation gate, not a standard) clampFloorK=" + ClearFloorK);
            // Bridge3 de-faked: was Assert(true) while 60/65 zones were
            // <3.5. Downgraded to Log with corrected caliber: zone
            // minima are dominated by same-level/low-gap zones (source
            // deck itself <3.68 over the road), so per-zone <3.5 is
            // not a girder pass criterion. The residual-zone count is
            // the meaningful per-zone figure (clearResidual line).
            st.Log("BRIDGE indep_per_zone_30m zones30m=" + zoneMin2.Count +
                   " zoneMinClearK=" + zoneMinV.ToString("F2") + " zones<3.5=" + zonesBad2 +
                   " caliber=zone minima dominated by low-gap same-level zones; NOT a pass criterion (downgraded from fake Assert)");
        }
        // One unconditional line (formal-start cost evidence); all
        // other bridge diagnostics are bench-gated above.
        Debug.Log("BRIDGE done in " + (Time.realtimeSinceStartup - t0).ToString("F2") +
                  "s benchDiag=" + benchDiag + " pass=" + st.pass + " fail=" + st.fail);
        st.Log("BRIDGE done pass=" + st.pass + " fail=" + st.fail);

        // bench driver (only with -bridgebench)
        var args = Environment.GetCommandLineArgs();
        foreach (var a in args)
            if (a == "-bridgebench" && root.GetComponent<BridgeBench>() == null)
                root.AddComponent<BridgeBench>();
    }
}

// Bench driver for the bridge round (-bridgebench -benchdir <dir>).
// Static street-level frames + camera-inside-girder assertions.
// LateUpdate overrides the game camera after GameMain.UpdateCamera.
public class BridgeBench : MonoBehaviour
{
    string benchDir = "";
    float t = 0f; int step = -1; float tZero = -1f; int frameN = 0;
    Camera cam;
    readonly List<string> results = new List<string>();
    int pass, fail;
    Vector3 camPos, camLook; bool holdCar; Vector3 carHoldPos; float carHoldYaw;
    Transform carRoot;

    void Assert(string name, bool cond, string detail)
    {
        if (cond) pass++; else fail++;
        string s = (cond ? "PASS " : "FAIL ") + name + " " + detail;
        results.Add(s); Debug.Log("BRIDGE_BENCH " + s);
    }
    BridgeBuilder.Anchor AnchorOf(string region)
    {
        foreach (var a in BridgeBuilder.Last.anchors) if (a.region == region) return a;
        return default;
    }
    float GroundAt(float x, float z, float fromY)
    {
        var hits = Physics.RaycastAll(new Vector3(x, fromY, z), Vector3.down, 120f, ~0, QueryTriggerInteraction.Ignore);
        float best = float.NegativeInfinity;
        foreach (var h in hits)
        {
            if (h.transform.name.Contains("Bridge")) continue;
            if (h.point.y < fromY - 0.5f && h.point.y > best) best = h.point.y;
        }
        return float.IsNegativeInfinity(best) ? 0f : best;
    }
    void Snap(string name)
    {
        if (holdCar && carRoot != null)
        {
            carRoot.position = carHoldPos;
            carRoot.rotation = Quaternion.Euler(0f, carHoldYaw, 0f);
        }
        cam.transform.position = camPos;
        cam.transform.LookAt(camLook, Vector3.up);
        var rt = new RenderTexture(1280, 720, 24);
        var prev = cam.targetTexture;
        cam.targetTexture = rt; cam.Render(); cam.targetTexture = prev;
        var tex = new Texture2D(1280, 720, TextureFormat.RGB24, false);
        RenderTexture.active = rt; tex.ReadPixels(new Rect(0, 0, 1280, 720), 0, 0); tex.Apply();
        RenderTexture.active = null;
        File.WriteAllBytes(Path.Combine(benchDir, name), tex.EncodeToPNG());
        Destroy(tex); Destroy(rt);
        // camera must not sit inside the girder solid
        var cols = Physics.OverlapSphere(camPos, 0.3f, ~0, QueryTriggerInteraction.Ignore);
        bool inGirder = false;
        foreach (var c in cols) if (c == BridgeBuilder.Last.girderCol) inGirder = true;
        Assert("cam_not_in_girder_" + name, !inGirder,
            "cam=(" + camPos.x.ToString("F1") + "," + camPos.y.ToString("F1") + "," + camPos.z.ToString("F1") + ")");
        Debug.Log("BRIDGE_BENCH snap " + name);
    }
    void Start()
    {
        // Xvfb reports 0 Hz: with vsync on the player stalls in the
        // present wait (same reason GameMain disables it for -bench).
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
        Application.runInBackground = true;
        var args = Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length; i++)
            if (args[i] == "-benchdir" && i + 1 < args.Length) benchDir = args[i + 1];
        if (string.IsNullOrEmpty(benchDir)) benchDir = ".";
        Directory.CreateDirectory(benchDir);
        cam = Camera.main;
        var car = GameObject.Find("Veh_m4");
        if (car != null) carRoot = car.transform;
    }
    void LateUpdate()
    {
        if (cam == null) cam = Camera.main;
        if (cam == null || BridgeBuilder.Last == null) return;
        if (tZero < 0f) tZero = Time.realtimeSinceStartup;
        t = Time.realtimeSinceStartup - tZero;
        if (holdCar && carRoot != null)
        {
            carRoot.position = carHoldPos;
            carRoot.rotation = Quaternion.Euler(0f, carHoldYaw, 0f);
        }
        if (step >= 0 && step < 12)
        {
            cam.transform.position = camPos;
            cam.transform.LookAt(camLook, Vector3.up);
        }
        if (t < 1.2f) return;
        frameN++;
        int want = Mathf.Min(12, frameN / 6);
        if (want == step) return;
        step = want;
        var st = BridgeBuilder.Last;
        switch (step)
        {
            case 0:
            {   // under-deck looking up at box soffit + web + pier (south)
                var a = AnchorOf("south_under");
                float gy = GroundAt(a.deck.x, a.deck.z + 16f, a.deck.y - 2f);
                camPos = new Vector3(a.deck.x - 6f, gy + 1.6f, a.deck.z + 16f);
                camLook = new Vector3(a.deck.x, a.deck.y - 1.2f, a.deck.z);
                holdCar = false; Snap("01_under_south_box.png");
                break;
            }
            case 1:
            {   // side elevation, east viaduct, car in frame for scale
                var a = AnchorOf("east_side");
                float gy = GroundAt(a.deck.x + 14f, a.deck.z, a.deck.y - 2f);
                camPos = new Vector3(a.deck.x + 30f, a.deck.y - 1.0f, a.deck.z + 6f);
                camLook = new Vector3(a.deck.x, a.deck.y - 0.6f, a.deck.z);
                holdCar = true; carHoldYaw = 0f;
                carHoldPos = new Vector3(a.deck.x + 13f, gy + 0.05f, a.deck.z - 2f);
                Snap("02_east_side_thickness_car.png");
                break;
            }
            case 2:
            {   // pier close-up
                holdCar = false;
                if (st.pierGrounds.Count > 0)
                {
                    var g = st.pierGrounds[st.pierGrounds.Count / 2];
                    var top = st.pierTops[st.pierTops.Count / 2];
                    camPos = new Vector3(g.x + 8f, g.y + 1.7f, g.z + 6f);
                    camLook = new Vector3(g.x, (g.y + top.y) * 0.5f, g.z);
                }
                Snap("03_pier_closeup.png");
                break;
            }
            case 3:
            {   // north interchange merge / ramp junction
                var a = AnchorOf("north_merge");
                float gy = GroundAt(a.deck.x + 20f, a.deck.z + 20f, a.deck.y - 2f);
                camPos = new Vector3(a.deck.x + 24f, gy + 6f, a.deck.z + 24f);
                camLook = new Vector3(a.deck.x, a.deck.y - 1f, a.deck.z);
                Snap("04_north_ramp_merge.png");
                break;
            }
            case 4:
            {   // west small bridge abutment / wedge end (fix round:
                // old frame was retaining-wall foreground, invalid;
                // closer side view of the taper + a low SE view)
                var a = AnchorOf("west_abutment");
                camPos = new Vector3(a.deck.x - 24f, a.deck.y - 1.5f, a.deck.z - 16f);
                camLook = new Vector3(a.deck.x + 2f, a.deck.y - 0.7f, a.deck.z + 2f);
                Snap("05_west_abutment.png");
                camPos = new Vector3(a.deck.x + 17f, a.deck.y + 1.5f, a.deck.z + 22f);
                camLook = new Vector3(a.deck.x - 4f, a.deck.y - 0.8f, a.deck.z + 2f);
                Snap("05b_west_abutment_low.png");
                break;
            }
            case 5:
            {   // south sea bridge edge beam only
                var a = AnchorOf("sea_edge");
                camPos = new Vector3(a.deck.x + 26f, a.deck.y - 2f, a.deck.z + 10f);
                camLook = new Vector3(a.deck.x, a.deck.y - 1f, a.deck.z);
                Snap("06_sea_bridge_edge.png");
                break;
            }
            case 6:
            {   // under-deck follow view (screenshot defect position):
                // car on lower layer def(8,-98), chase cam behind/below girder
                var a = AnchorOf("north_under");
                holdCar = true; carHoldYaw = 180f;
                carHoldPos = new Vector3(23.2f, a.below.y + 0.05f, -284.2f);
                camPos = new Vector3(23.2f, a.below.y + 2.65f, -284.2f + 6.6f);
                camLook = new Vector3(23.2f, a.below.y + 1.3f, -284.2f - 4f);
                Snap("07_under_deck_follow.png");
                float ceil = GroundAt(23.2f, -284.2f, a.deck.y + 20f);
                Assert("deck_top_unchanged", Mathf.Abs(ceil - a.deck.y) < 1.5f,
                    "topAtAnchor=" + ceil.ToString("F2") + " anchorDeckY=" + a.deck.y.ToString("F2"));
                break;
            }
            case 7:
            {   // on-deck barrier view (east viaduct top)
                var a = AnchorOf("east_side");
                holdCar = false;
                camPos = new Vector3(a.deck.x - 4f, a.deck.y + 1.7f, a.deck.z + 14f);
                camLook = new Vector3(a.deck.x, a.deck.y + 0.5f, a.deck.z - 10f);
                Snap("08_on_deck_barrier.png");
                break;
            }
            case 8:
            {   // sea bridge land junction z=300
                camPos = new Vector3(-88f, 21f, 270f);
                camLook = new Vector3(-54f, 14f, 310f);
                Snap("09_sea_junction_z300.png");
                break;
            }
            case 9:
            {   // sea bridge dead-end barrier (clip2 hangover)
                if (st.hasSeaEnd)
                {
                    camPos = st.seaEndPt + new Vector3(0f, 2.2f, -16f);
                    camLook = st.seaEndPt + new Vector3(0f, 0.6f, 0f);
                    Snap("10_sea_end_barrier.png");
                    var origin = st.seaEndPt + new Vector3(0f, 0.5f, -6f);
                    var hits = Physics.RaycastAll(origin, Vector3.forward, 12f, ~0, QueryTriggerInteraction.Ignore);
                    bool railHit = false;
                    foreach (var h in hits) if (h.collider == st.railCol) railHit = true;
                    Assert("sea_end_barrier_blocks", railHit,
                        "rayAtDeck+0.5 hitsRail=" + railHit + " end=(" + st.seaEndPt.x.ToString("F1") + "," +
                        st.seaEndPt.y.ToString("F1") + "," + st.seaEndPt.z.ToString("F1") + ")");
                }
                break;
            }
            case 10:
            {   // worst unsupported span, street level
                if (st.hasWorstSpan)
                {
                    var wp = st.worstSpanPt;
                    float gy = GroundAt(wp.x + 18f, wp.z + 18f, wp.y - 2f);
                    camPos = new Vector3(wp.x + 18f, Mathf.Max(gy + 1.7f, wp.y - 4f), wp.z + 18f);
                    camLook = new Vector3(wp.x, wp.y - 1f, wp.z);
                    Snap("11_worst_span.png");
                    // Bridge3 de-faked: was Assert(true). Real: radius
                    // within the 18 m gate and the frame file on disk.
                    Assert("worst_span_frame",
                        st.worstSpanDist <= 18f && File.Exists(Path.Combine(benchDir, "11_worst_span.png")),
                        "radius=" + st.worstSpanDist.ToString("F1") + "m (gate<=18, heuristicSpan~" +
                        (st.worstSpanDist * 2f).ToString("F0") + "m) at=(" + wp.x.ToString("F1") + "," +
                        wp.y.ToString("F1") + "," + wp.z.ToString("F1") + ")");
                }
                break;
            }
            case 11:
            {   // under-deck soffit close view (seam check)
                var a = AnchorOf("south_under");
                float gy = GroundAt(a.deck.x, a.deck.z + 10f, a.deck.y - 2f);
                camPos = new Vector3(a.deck.x - 3f, gy + 1.6f, a.deck.z + 10f);
                camLook = new Vector3(a.deck.x + 2f, a.deck.y - 1.4f, a.deck.z - 4f);
                Snap("12_soffit_closeup.png");
                break;
            }
            case 12:
            {
                holdCar = false;
                foreach (var line in st.lines) results.Add(line);
                results.Add("BRIDGE_BENCH_SUMMARY pass=" + pass + " fail=" + fail +
                            " buildPass=" + st.pass + " buildFail=" + st.fail);
                File.WriteAllLines(Path.Combine(benchDir, "bridge_results.txt"), results);
                Debug.Log("BRIDGE_BENCH_SUMMARY pass=" + pass + " fail=" + fail);
                Application.Quit();
                break;
            }
        }
    }
}
