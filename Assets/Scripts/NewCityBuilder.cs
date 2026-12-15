using System;
using System.Collections.Generic;
using UnityEngine;

// Stage-1 self-built city (design v2 approved), finish round 2026-12-11.
// City 920x920 local coords centred on origin. 6x6 blocks: net block 130m +
// road redline 20m (14m carriageway = 4 lanes x 3.5m + 3m sidewalks/side).
//
// FINISH-ROUND RULES (P1):
//  * Ground visual == physics top: every ground/marking/decal quad sits
//    1.0-3.5mm above the y=0 physics slab (<=5mm) and layering is done with
//    material polygonOffset, not height. Wheels/feet are never buried.
//  * Layers follow GameMain's masks: BlockMask=~(1<<9) horizontal,
//    GroundMask=~((1<<9)|(1<<10)) ground probes, walker CC excludes 9.
//      11 CityGround   slab/base        -> blocks + ground (street ids)
//      12 CityBuilding buildings/venues -> blocks + ground (roofs landable)
//      10 Prop         trunk/lamp/bench/hedge/fence/bin... -> blocks only,
//                      never a ground surface (no mounting bench tops)
//       9 Foliage      canopy/AO/sign/awning visuals, NO colliders
//                      -> camera/walker/car pass through leaves & overhead
//  * Visual == collision: round things get capsule colliders, rotated
//    things get rotated box colliders, the fountain rim is 12 rotated
//    segments. Overhead items (signs/awnings/canopies/lamp heads) have no
//    collider only when their underside clears 2.4m; every one is listed
//    in BuildResult.overhead with its clearance for audit.
//  * Textures baked by newcity_stage1/bake_textures.py into
//    Resources/NewCity (real Chinese signage, Noto Sans CJK SC, OFL);
//    procedural fallbacks keep the builder self-contained if a tex is lost.
public partial class NewCityBuilder : MonoBehaviour
{
    public const float CityHalf = 460f;
    public const float BlockNet = 130f;
    public const float Pitch = 150f;
    public const float RoadHalf = 7f;
    public static readonly float[] RoadLines = { -450f, -300f, -150f, 0f, 150f, 300f, 450f };
    public static readonly float[] BlockCenters = { -375f, -225f, -75f, 75f, 225f, 375f };

    public const int LayerFoliage = 9;    // GameMain FoliageLayer
    public const int LayerProp = 10;      // GameMain PropLayer
    public const int LayerGround = 11;    // CityGround (TagManager)
    public const int LayerBuilding = 12;  // CityBuilding (TagManager)

    // Plaza block col2,row3; spawn faces east across the plaza.
    public static readonly Vector3 PlayerSpawn = new Vector3(-75f, 0f, 75f);
    public static readonly float PlayerSpawnYawDeg = 90f;
    public static readonly Vector3[] CarSlots =
    {
        new Vector3(-105f, 0f, 32f), new Vector3(-90f, 0f, 32f), new Vector3(-75f, 0f, 32f),
        new Vector3(-60f, 0f, 32f), new Vector3(-45f, 0f, 32f),
    };
    public static readonly Vector3 ParkedSlot = new Vector3(-97.5f, 0f, 32f); // own bay in plaza asphalt row (was z=16 on plaza bricks), facing north like fleet

    // Venue forecourts / parking rects (x,z,w,d) for the finish probe sweep.
    public static readonly Vector4[] VenueFronts =
    {
        new Vector4(225f, -372f, 44f, 16f),    // nightclub front (entrance z=-365)
        new Vector4(50f, 79f, 34f, 14f),       // billiard front (hall centre (50,95), entrance z=85)
        new Vector4(-395f, -366f, 42f, 16f),   // modshop front
    };
    public static readonly Vector4[] ParkingRects =
    {
        new Vector4(-75f, 32f, 84f, 14f),      // plaza slots
        new Vector4(225f, -383f, 60f, 12f),    // nightclub lot
        new Vector4(50f, 73f, 44f, 12f),       // billiard lot
        new Vector4(-395f, -373f, 52f, 12f),   // modshop lot
    };

    [Serializable]
    public class RegistryEntry
    {
        public string name; public string kind; public Bounds bounds;
        public int layer; public string shape; // box / rotbox / capsule / overhead
    }

    public class BuildResult
    {
        public GameObject root;
        public List<RegistryEntry> registry = new List<RegistryEntry>();
        public List<RegistryEntry> overhead = new List<RegistryEntry>();
        public List<int> groundColliderIds = new List<int>();
        public int meshObjects; public int triangles; public int colliders; public int materials;
        // Every runtime Mesh/Material/Texture created for this world, so
        // the owner can Destroy them with the root (Destroy(GO) alone
        // leaks them across map switches - rework M2).
        public List<UnityEngine.Object> runtimeAssets = new List<UnityEngine.Object>();
    }

    void Awake() { BuildCity(transform); }

    static List<UnityEngine.Object> s_runtime;
    static T Reg<T>(T o) where T : UnityEngine.Object
    {
        if (o != null && s_runtime != null && !s_runtime.Contains(o)) s_runtime.Add(o);
        return o;
    }

    // ---------------- textures / materials ----------------
    static Texture2D Tex(string name)
    {
        var t = Resources.Load<Texture2D>("NewCity/" + name);
        if (t != null) { t.anisoLevel = 8; }
        return t;
    }
    static float Noise(int x, int y, int seed)
    {
        unchecked { int n = x * 374761393 + y * 668265263 + seed * 1274126177; n = (n ^ (n >> 13)) * 1274126177; return ((n ^ (n >> 16)) & 0xffff) / 65535f; }
    }
    static Texture2D FallbackTex(Color c)
    {
        var t = Reg(new Texture2D(64, 64, TextureFormat.RGBA32, true)); t.name = "NC_RT_fallback";
        var cols = new Color[64 * 64];
        for (int y = 0; y < 64; y++) for (int x = 0; x < 64; x++)
        {
            float f = 0.9f + Noise(x, y, 3) * 0.18f;
            cols[y * 64 + x] = new Color(c.r * f, c.g * f, c.b * f, 1f);
        }
        t.SetPixels(cols); t.Apply(true);
        t.wrapMode = TextureWrapMode.Repeat;
        return t;
    }

    static Material StdMat(Texture2D tex, Color tint, float gloss = 0.08f, float polyOffset = 0f)
    {
        // Ground/marking layers use Custom/NewCityGround (real ShaderLab
        // Offset); built-in Standard silently ignores polygon-offset props.
        var sh = polyOffset != 0f
            ? (Shader.Find("Custom/NewCityGround") ?? Shader.Find("Standard"))
            : Shader.Find("Standard");
        var m = Reg(new Material(sh)); m.name = "NC_RT_mat";
        if (tex != null) m.mainTexture = tex;
        m.color = tint; m.SetFloat("_Glossiness", gloss); m.SetFloat("_Metallic", 0f);
        if (polyOffset != 0f) { m.SetFloat("_OffsetFactor", polyOffset); m.SetFloat("_OffsetUnits", polyOffset * 2f); }
        return m;
    }
    static Material EmissiveMat(Texture2D tex, Color tint, Color emission)
    {
        var m = StdMat(tex, tint, 0.4f);
        m.EnableKeyword("_EMISSION");
        m.SetColor("_EmissionColor", emission);
        if (tex != null) m.SetTexture("_EmissionMap", tex);
        return m;
    }
    static Material TransparentMat(Texture2D tex, Color tint, float polyOffset = -3f)
    {
        if (polyOffset != 0f)
        {
            var dm = Reg(new Material(Shader.Find("Custom/NewCityDecal") ?? Shader.Find("Standard"))); dm.name = "NC_RT_decal";
            if (tex != null) dm.mainTexture = tex;
            dm.color = tint;
            dm.SetFloat("_OffsetFactor", polyOffset); dm.SetFloat("_OffsetUnits", polyOffset * 2f);
            dm.renderQueue = 3000;
            return dm;
        }
        var m = StdMat(tex, tint, 0.1f, polyOffset);
        m.SetFloat("_Mode", 3f); // transparent
        m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
        m.SetInt("_ZWrite", 0);
        m.DisableKeyword("_ALPHATEST_ON");
        m.EnableKeyword("_ALPHABLEND_ON");
        m.renderQueue = 3000;
        return m;
    }

    static Material CutoutMat(Texture2D tex, Color tint)
    {
        var m = StdMat(tex, tint, 0.02f);
        m.SetFloat("_Mode", 1f); // cutout
        m.SetFloat("_Cutoff", 0.42f);
        m.SetInt("_Cull", 0); // double-sided: one quad per leaf card
        m.EnableKeyword("_ALPHATEST_ON");
        m.renderQueue = 2450;
        return m;
    }

    // ---------------- mesh combiner ----------------
    class MB
    {
        public List<Vector3> v = new List<Vector3>();
        public List<Vector3> n = new List<Vector3>();
        public List<Vector2> uv = new List<Vector2>();
        public List<int> t = new List<int>();
        public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector2 ua, Vector2 ub, Vector2 uc, Vector2 ud)
        {
            int i = v.Count;
            Vector3 nor = Vector3.Cross(b - a, d - a).normalized;
            v.Add(a); v.Add(b); v.Add(c); v.Add(d);
            for (int k = 0; k < 4; k++) n.Add(nor);
            uv.Add(ua); uv.Add(ub); uv.Add(uc); uv.Add(ud);
            t.Add(i); t.Add(i + 1); t.Add(i + 2); t.Add(i); t.Add(i + 2); t.Add(i + 3);
        }
        public void Tri(Vector3 a, Vector3 b, Vector3 c, Vector2 ua, Vector2 ub, Vector2 uc)
        {
            int i = v.Count;
            Vector3 nor = Vector3.Cross(b - a, c - a).normalized;
            v.Add(a); v.Add(b); v.Add(c);
            n.Add(nor); n.Add(nor); n.Add(nor);
            uv.Add(ua); uv.Add(ub); uv.Add(uc);
            t.Add(i); t.Add(i + 1); t.Add(i + 2);
        }
        public void QuadN(Vector3 a, Vector3 b, Vector3 c, Vector3 d,
                          Vector3 na, Vector3 nb, Vector3 nc, Vector3 nd,
                          Vector2 ua, Vector2 ub, Vector2 uc, Vector2 ud)
        {
            int i = v.Count;
            v.Add(a); v.Add(b); v.Add(c); v.Add(d);
            n.Add(na); n.Add(nb); n.Add(nc); n.Add(nd);
            uv.Add(ua); uv.Add(ub); uv.Add(uc); uv.Add(ud);
            t.Add(i); t.Add(i + 1); t.Add(i + 2); t.Add(i); t.Add(i + 2); t.Add(i + 3);
        }
        // Horizontal quad, world-planar UV (uvScale per metre).
        public void FlatQuad(float cx, float cz, float w, float d, float y, float uvScale)
        {
            float x0 = cx - w / 2, x1 = cx + w / 2, z0 = cz - d / 2, z1 = cz + d / 2;
            Quad(new Vector3(x0, y, z0), new Vector3(x0, y, z1), new Vector3(x1, y, z1), new Vector3(x1, y, z0),
                 new Vector2(x0 * uvScale, z0 * uvScale), new Vector2(x0 * uvScale, z1 * uvScale),
                 new Vector2(x1 * uvScale, z1 * uvScale), new Vector2(x1 * uvScale, z0 * uvScale));
        }
        // Horizontal quad, local 0..1 UV (decals, AO discs, carpets).
        public void FlatQuad01(float cx, float cz, float w, float d, float y, float yawDeg = 0f)
        {
            float hw = w / 2, hd = d / 2;
            float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
            Vector3 P(float lx, float lz) => new Vector3(cx + lx * cs + lz * sn, y, cz - lx * sn + lz * cs);
            Quad(P(-hw, -hd), P(-hw, hd), P(hw, hd), P(hw, -hd),
                 new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0));
        }
    }

    class Ctx
    {
        public BuildResult res = new BuildResult();
        public Dictionary<string, Material> mats = new Dictionary<string, Material>();
        public Dictionary<string, MB> builders = new Dictionary<string, MB>();
        public Dictionary<string, GameObject> chunkRoots = new Dictionary<string, GameObject>();
        public string chunk = "global";
        public System.Random rng = new System.Random(20261211);
        public int shopSeq = 0; // deterministic shopfront sequence (rework3 dedup)

        public MB B(string mat)
        {
            if (brk != null)
            {
                // breakable capture: this prop's geometry goes to its own
                // instance (Breakables batches it per cell at Finish)
                string bk = mat + "|" + brkGroup;
                MB bmb;
                if (!brkMB.TryGetValue(bk, out bmb)) { bmb = new MB(); brkMB[bk] = bmb; }
                return bmb;
            }
            string key = chunk + "|" + mat;
            if (!builders.TryGetValue(key, out var mb)) { mb = new MB(); builders[key] = mb; }
            return mb;
        }
        public GameObject ChunkRoot()
        {
            if (!chunkRoots.TryGetValue(chunk, out var go))
            {
                go = new GameObject("chunk_" + chunk);
                go.transform.SetParent(res.root.transform, false);
                chunkRoots[chunk] = go;
            }
            return go;
        }
        static int LayerFor(string kind)
        {
            switch (kind)
            {
                case "ground": return LayerGround;
                case "building": case "venue": case "roofprop": return LayerBuilding;
                default: return LayerProp; // prop/tree/lamp/hedge/fence/bin/...
            }
        }
        // ---- knockable props (collision-feel round, see Breakables.cs) ----
        Breakables.Instance brk;
        Dictionary<string, MB> brkMB;
        int brkGroup;
        readonly List<KeyValuePair<Breakables.Instance, Dictionary<string, MB>>> brkDone
            = new List<KeyValuePair<Breakables.Instance, Dictionary<string, MB>>>();
        public Breakables.Instance CurrentBreakable { get { return brk; } }
        public void BeginBreakable(ImpactFeedback.PropKind kind, Vector3 pivot, float yawDeg, float height)
        {
            brk = Breakables.Begin(kind, pivot, yawDeg, height);
            brkMB = new Dictionary<string, MB>();
            brkGroup = 0;
        }
        public void BreakGroup(int g, Vector3 headAnchorLocal)
        {
            brkGroup = g;
            if (brk != null) brk.headAnchor = headAnchorLocal;
        }
        public void EndBreakable()
        {
            if (brk != null) brkDone.Add(new KeyValuePair<Breakables.Instance, Dictionary<string, MB>>(brk, brkMB));
            brk = null; brkMB = null; brkGroup = 0;
        }
        void FinishBreakables()
        {
            foreach (var kv in brkDone)
                foreach (var m in kv.Value)
                {
                    var bits = m.Key.Split('|');
                    string matName = bits[0];
                    if (m.Value.t.Count == 0 || !mats.ContainsKey(matName)) continue;
                    kv.Key.parts.Add(new Breakables.Part
                    {
                        mat = mats[matName],
                        v = m.Value.v.ToArray(), n = m.Value.n.ToArray(), uv = m.Value.uv.ToArray(),
                        t = m.Value.t.ToArray(),
                        group = int.Parse(bits[1]),
                        emissive = matName == "lampHead" || matName == "tlRed" || matName == "tlGreen",   // lit lenses go dark when knocked
                        shadows = !NoCast.Contains(matName),
                    });
                }
            brkDone.Clear();
            // builder space == world (World_<id>/MapGeo at the origin, scale 1 for newcity)
            res.meshObjects += Breakables.FinishBuild(res.root.transform, 100f, null);
            res.triangles += Breakables.LastBuildTris;
        }

        GameObject ColliderGo(string name, string kind, Vector3 center, float yawDeg)
        {
            var go = new GameObject("col_" + name);
            go.transform.SetParent(ChunkRoot().transform, false);
            go.transform.localPosition = center;
            go.transform.localRotation = Quaternion.Euler(0f, yawDeg, 0f);
            go.layer = LayerFor(kind);
            return go;
        }
        public void AddBoxCollider(string name, string kind, Vector3 center, Vector3 size, float yawDeg = 0f)
        {
            var go = ColliderGo(name, kind, center, yawDeg);
            var bc = go.AddComponent<BoxCollider>();
            bc.center = Vector3.zero; bc.size = size;
            if (brk != null) Breakables.AddCollider(brk, bc);
            var ext = new Vector3(
                Mathf.Abs(Mathf.Cos(yawDeg * Mathf.Deg2Rad)) * size.x + Mathf.Abs(Mathf.Sin(yawDeg * Mathf.Deg2Rad)) * size.z,
                size.y,
                Mathf.Abs(Mathf.Sin(yawDeg * Mathf.Deg2Rad)) * size.x + Mathf.Abs(Mathf.Cos(yawDeg * Mathf.Deg2Rad)) * size.z);
            res.registry.Add(new RegistryEntry
            {
                name = name, kind = kind, bounds = new Bounds(center, ext),
                layer = go.layer, shape = yawDeg == 0f ? "box" : "rotbox"
            });
            if (kind == "ground") res.groundColliderIds.Add(bc.GetInstanceID());
            res.colliders++;
        }
        public void AddCapsuleCollider(string name, string kind, Vector3 center, float r, float h)
        {
            var go = ColliderGo(name, kind, center, 0f);
            var cc = go.AddComponent<CapsuleCollider>();
            cc.center = Vector3.zero; cc.radius = r; cc.height = Mathf.Max(h, r * 2f); cc.direction = 1;
            if (brk != null) Breakables.AddCollider(brk, cc);
            res.registry.Add(new RegistryEntry
            {
                name = name, kind = kind, bounds = new Bounds(center, new Vector3(r * 2, h, r * 2)),
                layer = go.layer, shape = "capsule"
            });
            res.colliders++;
        }
        public void AddOverhead(string name, Vector3 center, Vector3 size)
        {
            res.overhead.Add(new RegistryEntry
            {
                name = name, kind = "overhead", bounds = new Bounds(center, size),
                layer = LayerFoliage, shape = "overhead"
            });
        }

        // Axis-aligned box: sides sideMat (u=faceWidth*uScale+uOff, v=h*vScale+vOff),
        // top topMat (world-planar), no bottom. Collider == visual box.
        public void Box(string name, string kind, Vector3 c, Vector3 s, string sideMat, string topMat,
                        float uScale, float vScale, float uOff = 0f, float vOff = 0f, bool collider = true,
                        string xMat = null)
        {
            float x0 = c.x - s.x / 2, x1 = c.x + s.x / 2, y0 = c.y - s.y / 2, y1 = c.y + s.y / 2, z0 = c.z - s.z / 2, z1 = c.z + s.z / 2;
            var mb = B(sideMat);
            float vB = vOff, vT = vOff + s.y * vScale;
            // UV u increases toward the viewer's right on every face
            // (signage must not mirror): south +x, north -x, west -z, east +z.
            mb.Quad(new Vector3(x1, y0, z0), new Vector3(x0, y0, z0), new Vector3(x0, y1, z0), new Vector3(x1, y1, z0),
                    new Vector2(uOff + s.x * uScale, vB), new Vector2(uOff, vB), new Vector2(uOff, vT), new Vector2(uOff + s.x * uScale, vT));
            mb.Quad(new Vector3(x0, y0, z1), new Vector3(x1, y0, z1), new Vector3(x1, y1, z1), new Vector3(x0, y1, z1),
                    new Vector2(uOff + s.x * uScale, vB), new Vector2(uOff, vB), new Vector2(uOff, vT), new Vector2(uOff + s.x * uScale, vT));
            var mbx = xMat != null ? B(xMat) : mb;
            mbx.Quad(new Vector3(x0, y0, z0), new Vector3(x0, y0, z1), new Vector3(x0, y1, z1), new Vector3(x0, y1, z0),
                    new Vector2(uOff + s.z * uScale, vB), new Vector2(uOff, vB), new Vector2(uOff, vT), new Vector2(uOff + s.z * uScale, vT));
            mbx.Quad(new Vector3(x1, y0, z1), new Vector3(x1, y0, z0), new Vector3(x1, y1, z0), new Vector3(x1, y1, z1),
                    new Vector2(uOff + s.z * uScale, vB), new Vector2(uOff, vB), new Vector2(uOff, vT), new Vector2(uOff + s.z * uScale, vT));
            if (topMat != null) B(topMat).FlatQuad(c.x, c.z, s.x, s.z, y1, 0.08f);
            if (collider) AddBoxCollider(name, kind, c, s);
        }

        // Yaw-rotated box (lake rim stones, fountain segments): visual and
        // collider share the same rotation - no axis-aligned air corners.
        public void RotBox(string name, string kind, Vector3 c, Vector3 s, float yawDeg,
                           string sideMat, string topMat, float uScale = 0.1f, float vScale = 0.1f, bool collider = true)
        {
            float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
            Vector3 P(float lx, float ly, float lz) =>
                new Vector3(c.x + lx * cs + lz * sn, c.y + ly, c.z - lx * sn + lz * cs);
            float hx = s.x / 2, hy = s.y / 2, hz = s.z / 2;
            var mb = B(sideMat);
            float vT = s.y * vScale;
            mb.Quad(P(hx, -hy, -hz), P(-hx, -hy, -hz), P(-hx, hy, -hz), P(hx, hy, -hz),
                    new Vector2(s.x * uScale, 0), new Vector2(0, 0), new Vector2(0, vT), new Vector2(s.x * uScale, vT));
            mb.Quad(P(-hx, -hy, hz), P(hx, -hy, hz), P(hx, hy, hz), P(-hx, hy, hz),
                    new Vector2(s.x * uScale, 0), new Vector2(0, 0), new Vector2(0, vT), new Vector2(s.x * uScale, vT));
            mb.Quad(P(-hx, -hy, -hz), P(-hx, -hy, hz), P(-hx, hy, hz), P(-hx, hy, -hz),
                    new Vector2(s.z * uScale, 0), new Vector2(0, 0), new Vector2(0, vT), new Vector2(s.z * uScale, vT));
            mb.Quad(P(hx, -hy, hz), P(hx, -hy, -hz), P(hx, hy, -hz), P(hx, hy, hz),
                    new Vector2(s.z * uScale, 0), new Vector2(0, 0), new Vector2(0, vT), new Vector2(s.z * uScale, vT));
            if (topMat != null)
                B(topMat).Quad(P(-hx, hy, -hz), P(-hx, hy, hz), P(hx, hy, hz), P(hx, hy, -hz),
                    new Vector2(0, 0), new Vector2(0, s.z * 0.08f), new Vector2(s.x * 0.08f, s.z * 0.08f), new Vector2(s.x * 0.08f, 0));
            if (collider) AddBoxCollider(name, kind, c, s, yawDeg);
        }

        // Vertical cylinder (tapered). Capsule collider == round visual.
        public void Cylinder(string name, string kind, Vector3 c, float r, float h, string mat,
                             int seg = 10, bool collider = true, float rTop = -1f)
        {
            if (rTop < 0) rTop = r;
            var mb = B(mat);
            float y0 = c.y - h / 2, y1 = c.y + h / 2;
            for (int i = 0; i < seg; i++)
            {
                float a0 = i * Mathf.PI * 2 / seg, a1 = (i + 1) * Mathf.PI * 2 / seg;
                var p00 = new Vector3(c.x + Mathf.Cos(a0) * r, y0, c.z + Mathf.Sin(a0) * r);
                var p10 = new Vector3(c.x + Mathf.Cos(a1) * r, y0, c.z + Mathf.Sin(a1) * r);
                var p11 = new Vector3(c.x + Mathf.Cos(a1) * rTop, y1, c.z + Mathf.Sin(a1) * rTop);
                var p01 = new Vector3(c.x + Mathf.Cos(a0) * rTop, y1, c.z + Mathf.Sin(a0) * rTop);
                mb.Quad(p10, p00, p01, p11, new Vector2(i * 0.25f, 0), new Vector2((i + 1) * 0.25f, 0),
                        new Vector2((i + 1) * 0.25f, h * 0.25f), new Vector2(i * 0.25f, h * 0.25f));
            }
            for (int i = 0; i < seg; i++)
            {
                float a0 = i * Mathf.PI * 2 / seg, a1 = (i + 1) * Mathf.PI * 2 / seg;
                mb.Tri(new Vector3(c.x, y1, c.z),
                       new Vector3(c.x + Mathf.Cos(a1) * rTop, y1, c.z + Mathf.Sin(a1) * rTop),
                       new Vector3(c.x + Mathf.Cos(a0) * rTop, y1, c.z + Mathf.Sin(a0) * rTop),
                       new Vector2(0.5f, 0.5f), new Vector2(0.5f + Mathf.Cos(a1) * 0.5f, 0.5f + Mathf.Sin(a1) * 0.5f),
                       new Vector2(0.5f + Mathf.Cos(a0) * 0.5f, 0.5f + Mathf.Sin(a0) * 0.5f));
            }
            if (collider)
            {
                if (r > h * 0.5f)
                {
                    // Fat cylinder (oil tank): capsule would become a
                    // sphere. Two crossed boxes approximate the circle.
                    AddBoxCollider(name, kind, c, new Vector3(r * 2f, h, r * 1.24f));
                    AddBoxCollider(name + "_x", kind, c, new Vector3(r * 1.24f, h, r * 2f));
                }
                else AddCapsuleCollider(name, kind, c, r, h);
            }
        }

        // Tapered tube between two points (branches, lamp arms, ropes). No collider:
        // callers keep these above 2.4m or inside a trunk/post collider envelope.
        public void Tube(Vector3 a, Vector3 b, float r0, float r1, string mat, int seg = 6)
        {
            var mb = B(mat);
            Vector3 axis = (b - a).normalized;
            Vector3 side = Vector3.Cross(axis, Vector3.up);
            if (side.sqrMagnitude < 0.01f) side = Vector3.Cross(axis, Vector3.right);
            side.Normalize();
            Vector3 up2 = Vector3.Cross(side, axis).normalized;
            for (int i = 0; i < seg; i++)
            {
                float t0 = i * Mathf.PI * 2 / seg, t1 = (i + 1) * Mathf.PI * 2 / seg;
                Vector3 d0 = side * Mathf.Cos(t0) + up2 * Mathf.Sin(t0);
                Vector3 d1 = side * Mathf.Cos(t1) + up2 * Mathf.Sin(t1);
                mb.Quad(a + d1 * r0, a + d0 * r0, b + d0 * r1, b + d1 * r1,
                        new Vector2(i * 0.25f, 0), new Vector2((i + 1) * 0.25f, 0),
                        new Vector2((i + 1) * 0.25f, 0.5f), new Vector2(i * 0.25f, 0.5f));
            }
        }

        // Jittered low-poly blob (canopy cluster). No collider (foliage layer).
        public void Blob(Vector3 c, float r, string mat, int seed, int seg = 7, int rings = 2, float squashY = 0.82f)
        {
            var mb = B(mat);
            var jr = new System.Random(seed);
            // Jitter wraps at the seam (i % seg) and fades at the poles:
            // the old non-wrapping jitter tore a triangular spike out of
            // every canopy at the seam and left open pole holes (frame
            // rework #2, visible in 05/player_06/12).
            float[] jit = new float[seg * (rings + 1)];
            for (int i = 0; i < jit.Length; i++) jit[i] = 0.88f + (float)jr.NextDouble() * 0.24f;
            Vector3 P(int i, int j)
            {
                float a = i * Mathf.PI * 2 / seg;
                float p = Mathf.PI * j / rings;
                float fade = Mathf.Clamp01(Mathf.Sin(p) * 2.2f);
                float rr = r * Mathf.Lerp(1f, jit[j * seg + (i % seg)], fade);
                return c + new Vector3(Mathf.Cos(a) * Mathf.Sin(p) * rr, Mathf.Cos(p) * rr * squashY, Mathf.Sin(a) * Mathf.Sin(p) * rr);
            }
            Vector3 Nrm(Vector3 p) { var d = p - c; d.y /= Mathf.Max(0.2f, squashY); return d.normalized; }
            for (int j = 0; j < rings; j++)
                for (int i = 0; i < seg; i++)
                {
                    var pa = P(i, j); var pb = P(i + 1, j); var pc = P(i + 1, j + 1); var pd = P(i, j + 1);
                    mb.QuadN(pa, pb, pc, pd, Nrm(pa), Nrm(pb), Nrm(pc), Nrm(pd),
                            new Vector2(i * 0.35f, j * 0.35f), new Vector2((i + 1) * 0.35f, j * 0.35f),
                            new Vector2((i + 1) * 0.35f, (j + 1) * 0.35f), new Vector2(i * 0.35f, (j + 1) * 0.35f));
                }
        }

        // Vertical textured quad (sign face / poster / door / blade).
        // yawDeg: 0 faces -z (south), 90 faces +x, 180 +z, 270 -x. UV 0..1.
        public void WallQuad(Vector3 center, float w, float h, float yawDeg, string mat)
        {
            float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
            // facing dir f = (sin, 0, -cos); right r = (cos, 0, sin) gives u left->right seen from front
            Vector3 r = new Vector3(cs, 0, sn);
            Vector3 a = center - r * (w / 2) - Vector3.up * (h / 2);
            Vector3 b = center + r * (w / 2) - Vector3.up * (h / 2);
            Vector3 c2 = center + r * (w / 2) + Vector3.up * (h / 2);
            Vector3 d2 = center - r * (w / 2) + Vector3.up * (h / 2);
            // Winding: normal must point along facing dir.
            B(mat).Quad(b, a, d2, c2, new Vector2(1, 0), new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1));
        }

        // Contact-shadow AO: gradient strips hugging a footprint + discs under trees/props.
        public void AoAround(float cx, float cz, float w, float d, float strip = 1.3f)
        {
            var mb = B("aoStrip");
            float y = 0.005f;
            // south strip: dark edge at wall (v=0 at wall -> texture alpha max at v0? ao tex alpha max at PIL top = v=1)
            // Texture: PIL top rows darkest => v=1 darkest. So wall edge gets v=1, outer v=0.
            mb.Quad(new Vector3(cx - w / 2 - strip, y, cz - d / 2 - strip), new Vector3(cx + w / 2 + strip, y, cz - d / 2 - strip),
                    new Vector3(cx + w / 2 + strip, y, cz - d / 2), new Vector3(cx - w / 2 - strip, y, cz - d / 2),
                    new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1));
            mb.Quad(new Vector3(cx + w / 2 + strip, y, cz + d / 2 + strip), new Vector3(cx - w / 2 - strip, y, cz + d / 2 + strip),
                    new Vector3(cx - w / 2 - strip, y, cz + d / 2), new Vector3(cx + w / 2 + strip, y, cz + d / 2),
                    new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1));
            mb.Quad(new Vector3(cx - w / 2 - strip, y, cz + d / 2 + strip), new Vector3(cx - w / 2 - strip, y, cz - d / 2 - strip),
                    new Vector3(cx - w / 2, y, cz - d / 2), new Vector3(cx - w / 2, y, cz + d / 2),
                    new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1));
            mb.Quad(new Vector3(cx + w / 2 + strip, y, cz - d / 2 - strip), new Vector3(cx + w / 2 + strip, y, cz + d / 2 + strip),
                    new Vector3(cx + w / 2, y, cz + d / 2), new Vector3(cx + w / 2, y, cz - d / 2),
                    new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1));
        }
        public void AoDisc(float cx, float cz, float r)
        {
            B("aoDisc").FlatQuad01(cx, cz, r * 2, r * 2, 0.005f);
        }

        static readonly HashSet<string> NoCast = new HashSet<string>
        {
            "asphalt", "sidewalk", "plaza", "plazaBlock", "grass", "grassBase", "courtyard",
            "paintWhite", "paintYellow", "curb", "ringStone", "ringCurb", "soil",
            "aoStrip", "aoDisc", "arrow", "manhole", "drain", "carpet", "water", "waterJet", "foam", "glass", "plazaAlt", "diagPath",
            "concrete", "concreteDark", "runwayMat", "apronMat", "sand", "sea", "fenceMesh",
            "num09", "num27", "num18", "num36", "helipadH", "taxiYellow", "signAirport", "signBase",
            // stage-3 venue interior lining/floor/ceiling: never cast
            "clubWallIn", "poolWallIn", "clubCeil", "poolCeil", "clubFloor", "poolFloor",
            // stage-4 merge: small props / emissive flat signs whose shadow
            // is negligible; each saves a shadow-caster draw per chunk.
            // (Buildings, trees, awnings, hedges, terminal glass still cast.)
            "lampHead", "tlRed", "tlRedOff", "tlAmberOff", "tlGreen", "tlGreenOff",
            "neonPink", "neonCyan", "signNight", "signBill", "signMod", "signGas",
            "bladeNight", "bladeBill", "bladeMod", "posterPool", "posterClub",
            "posterMod", "infoBoard", "busad", "streetA", "streetB", "flag",
            "acunit", "cone", "binGreen", "tyre", "flowers"
        };
        static readonly HashSet<string> FoliageMats = new HashSet<string>
        {
            "leafA", "leafB", "leafC", "leafcardA", "leafcardB", "leafcardC",
            "aoStrip", "aoDisc", "arrow", "manhole", "drain", "glass", "waterJet", "foam",
            "fenceMesh", "sea", "num09", "num27", "num18", "num36", "helipadH"
        };

        public void Finish()
        {
            foreach (var kv in builders)
            {
                string chunkName = kv.Key.Split('|')[0], matName = kv.Key.Split('|')[1];
                string saved = chunk; chunk = chunkName;
                var go = new GameObject("mesh_" + matName);
                go.transform.SetParent(ChunkRoot().transform, false);
                if (FoliageMats.Contains(matName)) go.layer = LayerFoliage;
                var mf = go.AddComponent<MeshFilter>();
                var mesh = Reg(new Mesh { name = "NC_RT_newcity_" + kv.Key });
                if (kv.Value.v.Count > 65000) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                mesh.SetVertices(kv.Value.v); mesh.SetNormals(kv.Value.n);
                mesh.SetUVs(0, kv.Value.uv); mesh.SetTriangles(kv.Value.t, 0);
                mesh.RecalculateBounds();
                mf.sharedMesh = mesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mats[matName];
                mr.shadowCastingMode = NoCast.Contains(matName)
                    ? UnityEngine.Rendering.ShadowCastingMode.Off
                    : UnityEngine.Rendering.ShadowCastingMode.On;
                mr.receiveShadows = true;
                res.meshObjects++; res.triangles += kv.Value.t.Count / 3;
                chunk = saved;
            }
            res.materials = mats.Count;
            FinishBreakables();
        }
    }

    // ---------------- layout helpers ----------------
    static string BlockKind(int col, int row)
    {
        if (col == 2 && row == 3) return "plaza";
        if (col == 3 && row == 3) return "billiard";
        if (col == 3 && row == 2) return "landmark";
        if (col == 4 && row == 0) return "nightclub";
        if (col == 0 && row == 0) return "modshop";
        if ((col == 2 || col == 3) && row == 5) return "park";
        if (col <= 1 && row >= 4) return "shopstreet";
        if (col == 5 && row == 2) return "gasstation";
        return "mixed";
    }

    public static BuildResult BuildCity(Transform parent)
    {
        s_runtime = new List<UnityEngine.Object>();
        Breakables.Clear();
        var ctx = new Ctx();
        ctx.res.root = new GameObject("NewCityRoot");
        if (parent != null) ctx.res.root.transform.SetParent(parent, false);

        var M = ctx.mats;
        // Ground stack (rework M3): polygonOffset strictly graded so
        // EVERY overlapping pair differs, heights 2-7mm over y=0 slab:
        // slab/sidewalk -1 < block ground -2 < plaza inner/path/curb -3
        // < asphalt/lake/plazaAlt -4 < AO -5 < carpet/rings -6
        // < diagonal path -6.5 < paint -7 < decal -8.
        // (rework4: plazaAlt was -5, tied with AO where discs cross the
        // quadrants; diagonal paths shared plazaAlt and tied AO too.)
        // (Old stack collided: sidewalk -1 vs block -1, plaza inner -2 vs
        // plaza -2, ring stone 0 under plaza -2, AO -3 vs carpet -3.)
        M["asphalt"] = StdMat(Tex("asphalt") ?? FallbackTex(new Color(0.16f, 0.16f, 0.17f)), new Color(0.92f, 0.92f, 0.94f), 0.05f, -4f);
        M["sidewalk"] = StdMat(Tex("sidewalk") ?? FallbackTex(new Color(0.46f, 0.46f, 0.44f)), new Color(0.80f, 0.80f, 0.79f), 0.05f, -1f);
        M["plazaBlock"] = StdMat(Tex("plaza") ?? FallbackTex(new Color(0.56f, 0.50f, 0.42f)), new Color(0.86f, 0.86f, 0.86f), 0.05f, -2f);
        M["plaza"] = StdMat(Tex("plaza") ?? FallbackTex(new Color(0.56f, 0.50f, 0.42f)), Color.white, 0.05f, -3f);
        M["plazaAlt"] = StdMat(Tex("plaza"), new Color(0.76f, 0.72f, 0.68f), 0.05f, -4f); // pattern quadrants (below AO -5)
        M["diagPath"] = StdMat(Tex("plaza"), new Color(0.66f, 0.62f, 0.58f), 0.05f, -6.5f); // plaza diagonal paths, own level (no tie with rings -6 / AO -5)
        M["grass"] = StdMat(Tex("grass") ?? FallbackTex(new Color(0.30f, 0.48f, 0.24f)), new Color(0.82f, 0.88f, 0.82f), 0.02f, -2f);
        M["grassBase"] = StdMat(Tex("grass") ?? FallbackTex(new Color(0.30f, 0.48f, 0.24f)), new Color(0.80f, 0.86f, 0.80f), 0.02f, -1f);
        M["courtyard"] = StdMat(Tex("courtyard") ?? FallbackTex(new Color(0.48f, 0.48f, 0.46f)), new Color(0.84f, 0.84f, 0.84f), 0.05f, -2f);
        M["roof"] = StdMat(Tex("roof") ?? FallbackTex(new Color(0.44f, 0.44f, 0.46f)), Color.white, 0.05f);
        M["curb"] = StdMat(Tex("sidewalk"), new Color(0.66f, 0.66f, 0.64f), 0.05f, -3f);
        M["ringStone"] = StdMat(Tex("courtyard"), new Color(0.62f, 0.60f, 0.56f), 0.08f, -6f);
        M["ringCurb"] = StdMat(Tex("sidewalk"), new Color(0.72f, 0.70f, 0.66f), 0.08f, -6f);
        M["soil"] = StdMat(Tex("soil") ?? FallbackTex(new Color(0.30f, 0.23f, 0.16f)), Color.white, 0.02f, -3f);
        M["facadeA"] = StdMat(Tex("facadeA") ?? FallbackTex(new Color(0.72f, 0.62f, 0.52f)), Color.white, 0.12f);
        M["facadeB"] = StdMat(Tex("facadeB") ?? FallbackTex(new Color(0.64f, 0.58f, 0.54f)), Color.white, 0.12f);
        M["facadeC"] = StdMat(Tex("facadeC") ?? FallbackTex(new Color(0.70f, 0.66f, 0.60f)), Color.white, 0.12f);
        M["office"] = StdMat(Tex("office") ?? FallbackTex(new Color(0.36f, 0.52f, 0.64f)), Color.white, 0.55f);
        M["officeB"] = StdMat(Tex("officeB") ?? FallbackTex(new Color(0.32f, 0.48f, 0.60f)), new Color(0.92f, 0.96f, 1.0f), 0.55f);
        M["shopA"] = StdMat(Tex("shopA") ?? FallbackTex(new Color(0.66f, 0.30f, 0.26f)), Color.white, 0.35f);
        M["shopB"] = StdMat(Tex("shopB") ?? FallbackTex(new Color(0.22f, 0.42f, 0.66f)), Color.white, 0.35f);
        M["shopC"] = StdMat(Tex("shopC") ?? FallbackTex(new Color(0.20f, 0.54f, 0.38f)), Color.white, 0.35f);
        M["shopD"] = StdMat(Tex("shopD") ?? FallbackTex(new Color(0.45f, 0.28f, 0.58f)), Color.white, 0.35f);
        M["shopE"] = StdMat(Tex("shopE") ?? FallbackTex(new Color(0.72f, 0.44f, 0.16f)), Color.white, 0.35f);
        M["shopF"] = StdMat(Tex("shopF") ?? FallbackTex(new Color(0.18f, 0.44f, 0.48f)), Color.white, 0.35f);
        foreach (char ch in "GHIJKLMNOPQR")
            M["shop" + ch] = StdMat(Tex("shop" + ch) ?? FallbackTex(new Color(0.4f, 0.4f, 0.42f)), Color.white, 0.35f);
        M["white"] = StdMat(null, new Color(0.88f, 0.88f, 0.86f), 0.1f);
        M["yellow"] = StdMat(null, new Color(0.88f, 0.68f, 0.14f), 0.1f);
        M["paintWhite"] = StdMat(Tex("paint"), new Color(0.86f, 0.86f, 0.84f), 0.05f, -7f);
        M["paintYellow"] = StdMat(Tex("paint"), new Color(0.92f, 0.70f, 0.16f), 0.05f, -7f);
        M["carpet"] = StdMat(null, new Color(0.55f, 0.10f, 0.14f), 0.02f, -6f);
        M["trunk"] = StdMat(Tex("bark") ?? FallbackTex(new Color(0.40f, 0.30f, 0.22f)), Color.white, 0.02f);
        M["leafA"] = StdMat(Tex("leafA") ?? FallbackTex(new Color(0.34f, 0.54f, 0.26f)), Color.white, 0.02f);
        M["leafB"] = StdMat(Tex("leafB") ?? FallbackTex(new Color(0.28f, 0.48f, 0.22f)), Color.white, 0.02f);
        M["leafC"] = StdMat(Tex("leafC") ?? FallbackTex(new Color(0.42f, 0.60f, 0.28f)), Color.white, 0.02f);
        M["leafcardA"] = CutoutMat(Tex("leafcardA"), new Color(0.96f, 1.0f, 0.96f));
        M["leafcardB"] = CutoutMat(Tex("leafcardB"), new Color(0.92f, 0.98f, 0.92f));
        M["leafcardC"] = CutoutMat(Tex("leafcardC"), new Color(1.0f, 1.02f, 0.98f));
        M["hedge"] = StdMat(Tex("hedge") ?? FallbackTex(new Color(0.24f, 0.42f, 0.20f)), Color.white, 0.02f);
        M["flowers"] = StdMat(Tex("flowers") ?? FallbackTex(new Color(0.40f, 0.36f, 0.24f)), new Color(0.90f, 0.90f, 0.90f), 0.02f);
        M["flowers"].SetInt("_Cull", 0); // flower cards seen from both sides (rework4)
        M["pole"] = StdMat(null, new Color(0.34f, 0.36f, 0.38f), 0.45f);
        M["darkMetal"] = StdMat(null, new Color(0.16f, 0.17f, 0.19f), 0.4f);
        M["stone"] = StdMat(Tex("courtyard"), new Color(0.74f, 0.72f, 0.68f), 0.1f);
        // rework3: dark reflective water (opaque, sun glint), not a cyan disc.
        // Offset -4 so it wins over grass/plaza ground offsets (lake was
        // depth-buried by the -2 grass offset at grazing angles).
        M["water"] = StdMat(Tex("water"), new Color(0.36f, 0.52f, 0.62f), 0.78f, -4f);
        M["water"].SetFloat("_Metallic", 0.06f);
        M["waterJet"] = TransparentMat(Tex("waterjet"), new Color(0.92f, 0.98f, 1.0f, 0.92f), 0f);
        M["waterJet"].SetInt("_Cull", 0);
        M["waterJet"].SetFloat("_Glossiness", 0.7f);
        M["foam"] = TransparentMat(Tex("ao_disc"), new Color(1f, 1f, 1f, 0.5f), -5f);
        M["accent"] = StdMat(null, new Color(0.55f, 0.25f, 0.65f), 0.3f);
        M["binGreen"] = StdMat(null, new Color(0.16f, 0.38f, 0.28f), 0.25f);
        M["tyre"] = StdMat(null, new Color(0.08f, 0.08f, 0.09f), 0.15f);
        M["cone"] = StdMat(null, new Color(0.90f, 0.42f, 0.10f), 0.2f);
        M["lampHead"] = EmissiveMat(null, new Color(1.0f, 0.96f, 0.84f), new Color(0.55f, 0.50f, 0.38f));
        M["tlRed"] = EmissiveMat(null, new Color(0.85f, 0.12f, 0.10f), new Color(0.75f, 0.08f, 0.06f));
        M["tlRedOff"] = StdMat(null, new Color(0.32f, 0.08f, 0.07f), 0.4f);
        M["tlAmberOff"] = StdMat(null, new Color(0.36f, 0.24f, 0.06f), 0.4f);
        M["tlGreen"] = EmissiveMat(null, new Color(0.12f, 0.80f, 0.30f), new Color(0.06f, 0.65f, 0.20f));
        M["tlGreenOff"] = StdMat(null, new Color(0.07f, 0.30f, 0.13f), 0.4f);
        M["gaspump"] = StdMat(Tex("gaspump"), Color.white, 0.35f);
        M["gasfascia"] = EmissiveMat(Tex("gasfascia"), Color.white, new Color(0.30f, 0.30f, 0.30f));
        M["flag"] = StdMat(Tex("flag"), Color.white, 0.15f);
        M["flag"].SetInt("_Cull", 0);
        M["sidesignNight"] = EmissiveMat(Tex("sidesign_night"), Color.white, new Color(0.4f, 0.4f, 0.4f));
        M["sidesignBill"] = StdMat(Tex("sidesign_bill"), Color.white, 0.25f);
        M["sidesignMod"] = StdMat(Tex("sidesign_mod"), Color.white, 0.25f);
        M["pavilionRoof"] = StdMat(null, new Color(0.16f, 0.34f, 0.36f), 0.3f);
        M["neonPink"] = EmissiveMat(null, new Color(1.0f, 0.45f, 0.85f), new Color(0.85f, 0.30f, 0.70f));
        M["neonCyan"] = EmissiveMat(null, new Color(0.45f, 0.90f, 1.0f), new Color(0.25f, 0.65f, 0.85f));
        M["signNight"] = EmissiveMat(Tex("sign_nightclub"), Color.white, new Color(0.55f, 0.55f, 0.55f));
        M["signBill"] = EmissiveMat(Tex("sign_billiard"), Color.white, new Color(0.38f, 0.38f, 0.38f));
        M["signMod"] = EmissiveMat(Tex("sign_modshop"), Color.white, new Color(0.38f, 0.38f, 0.38f));
        M["signGas"] = EmissiveMat(Tex("sign_gas"), Color.white, new Color(0.38f, 0.38f, 0.38f));
        M["bladeNight"] = EmissiveMat(Tex("blade_nightclub"), Color.white, new Color(0.5f, 0.5f, 0.5f));
        M["bladeBill"] = EmissiveMat(Tex("blade_billiard"), Color.white, new Color(0.35f, 0.35f, 0.35f));
        M["bladeMod"] = EmissiveMat(Tex("blade_modshop"), Color.white, new Color(0.35f, 0.35f, 0.35f));
        M["wallNight"] = StdMat(Tex("wall_nightclub") ?? FallbackTex(new Color(0.24f, 0.21f, 0.30f)), Color.white, 0.25f);
        M["wallBill"] = StdMat(Tex("wall_billiard") ?? FallbackTex(new Color(0.78f, 0.74f, 0.66f)), Color.white, 0.15f);
        // Stage-3 enterable venues: interior lining / ceiling / floor
        // (procedural colour only, Standard shader already in package).
        M["clubWallIn"] = StdMat(null, new Color(0.17f, 0.13f, 0.24f), 0.35f);
        M["poolWallIn"] = StdMat(null, new Color(0.30f, 0.38f, 0.34f), 0.20f);
        M["clubCeil"] = StdMat(null, new Color(0.10f, 0.09f, 0.14f), 0.15f);
        M["poolCeil"] = StdMat(null, new Color(0.56f, 0.54f, 0.49f), 0.10f);
        M["clubFloor"] = StdMat(null, new Color(0.13f, 0.11f, 0.17f), 0.60f);
        M["poolFloor"] = StdMat(null, new Color(0.34f, 0.25f, 0.16f), 0.30f);
        M["wallMod"] = StdMat(Tex("wall_modshop") ?? FallbackTex(new Color(0.58f, 0.58f, 0.60f)), Color.white, 0.2f);
        M["doorNight"] = StdMat(Tex("door_nightclub"), Color.white, 0.55f);
        M["doorBill"] = StdMat(Tex("door_billiard"), Color.white, 0.55f);
        M["doorMod"] = StdMat(Tex("door_modshop"), Color.white, 0.55f);
        M["shutter"] = StdMat(Tex("shutter"), Color.white, 0.35f);
        M["garageIn"] = EmissiveMat(Tex("garage_interior"), Color.white, new Color(0.42f, 0.40f, 0.36f));
        M["infoBoard"] = StdMat(Tex("info_board"), Color.white, 0.25f);
        M["posterPool"] = StdMat(Tex("poster_pool"), Color.white, 0.2f);
        M["posterClub"] = StdMat(Tex("poster_club"), Color.white, 0.2f);
        M["posterMod"] = StdMat(Tex("poster_mod"), Color.white, 0.2f);
        M["awningA"] = StdMat(Tex("awningA"), Color.white, 0.1f);
        M["awningB"] = StdMat(Tex("awningB"), Color.white, 0.1f);
        M["awningC"] = StdMat(Tex("awningC"), Color.white, 0.1f);
        M["awningD"] = StdMat(Tex("awningD"), Color.white, 0.1f);
        M["acunit"] = StdMat(Tex("acunit"), Color.white, 0.2f);
        M["streetA"] = StdMat(Tex("street_a"), Color.white, 0.2f);
        M["streetB"] = StdMat(Tex("street_b"), Color.white, 0.2f);
        M["busad"] = StdMat(Tex("busad"), Color.white, 0.25f);
        M["aoStrip"] = TransparentMat(Tex("ao_strip"), Color.white, -5f);
        M["aoDisc"] = TransparentMat(Tex("ao_disc"), Color.white, -5f);
        M["arrow"] = TransparentMat(Tex("arrow"), new Color(0.92f, 0.92f, 0.90f, 0.94f), -8f);
        M["manhole"] = TransparentMat(Tex("manhole"), Color.white, -8f);
        M["drain"] = TransparentMat(Tex("drain"), Color.white, -8f);
        M["glass"] = TransparentMat(null, new Color(0.62f, 0.78f, 0.88f, 0.34f), 0f);
        M["glass"].SetFloat("_Glossiness", 0.85f);
        // ---- Stage 2 (airport / base / east super-runway) materials ----
        // Textures baked by stage-2 worker C into Resources/NewCity.
        M["concrete"] = StdMat(Tex("concrete") ?? FallbackTex(new Color(0.62f, 0.62f, 0.60f)), Color.white, 0.05f, -2f);
        M["concreteDark"] = StdMat(Tex("concrete") ?? FallbackTex(new Color(0.45f, 0.45f, 0.44f)), new Color(0.72f, 0.72f, 0.72f), 0.05f, -3f);
        M["runwayMat"] = StdMat(Tex("runway_asphalt") ?? FallbackTex(new Color(0.13f, 0.13f, 0.14f)), Color.white, 0.05f, -4f);
        M["apronMat"] = StdMat(Tex("concrete") ?? FallbackTex(new Color(0.58f, 0.58f, 0.56f)), new Color(0.94f, 0.94f, 0.94f), 0.05f, -3f);
        M["terminalWall"] = StdMat(Tex("facadeC") ?? FallbackTex(new Color(0.70f, 0.68f, 0.64f)), Color.white, 0.15f);
        M["terminalGlass"] = StdMat(Tex("terminal_glass") ?? Tex("office") ?? FallbackTex(new Color(0.30f, 0.46f, 0.58f)), Color.white, 0.6f);
        M["hangarWall"] = StdMat(Tex("hangar_wall") ?? FallbackTex(new Color(0.55f, 0.58f, 0.56f)), Color.white, 0.25f);
        M["hangarRoof"] = StdMat(Tex("roof") ?? FallbackTex(new Color(0.42f, 0.46f, 0.48f)), new Color(0.85f, 0.90f, 0.92f), 0.2f);
        M["wallConcrete"] = StdMat(Tex("wall_concrete") ?? FallbackTex(new Color(0.66f, 0.64f, 0.58f)), Color.white, 0.05f);
        M["barracksWall"] = StdMat(Tex("barracks_wall") ?? Tex("facadeA") ?? FallbackTex(new Color(0.72f, 0.66f, 0.54f)), Color.white, 0.1f);
        M["olive"] = StdMat(null, new Color(0.32f, 0.36f, 0.24f), 0.15f);
        M["camo"] = StdMat(Tex("camo") ?? FallbackTex(new Color(0.36f, 0.42f, 0.28f)), Color.white, 0.05f);
        M["sand"] = StdMat(Tex("soil") ?? FallbackTex(new Color(0.78f, 0.70f, 0.52f)), new Color(1.05f, 1.0f, 0.9f), 0.02f, -2f);
        M["sea"] = StdMat(Tex("water"), new Color(0.30f, 0.50f, 0.66f), 0.8f, -4f);
        M["sea"].SetFloat("_Metallic", 0.06f);
        M["fenceMesh"] = CutoutMat(Tex("fence_mesh"), new Color(0.74f, 0.77f, 0.79f));
        // Stage-4 east report: alpha coverage is ~15%, so cutoff 0.03 made
        // distant mips a solid dark band; 0.13 keeps a semi-transparent
        // grey mesh at range without vanishing into an air-wall look.
        // Fix round: 0.20 erased the mesh at player height 10-15m;
        // 0.16 + brighter tint keeps diamonds readable there while
        // far mips (alpha~0.15) still drop out instead of solid band.
        M["fenceMesh"].SetFloat("_Cutoff", 0.16f);
        M["signAirport"] = EmissiveMat(Tex("sign_airport"), Color.white, new Color(0.45f, 0.45f, 0.45f));
        M["signBase"] = EmissiveMat(Tex("sign_base"), Color.white, new Color(0.4f, 0.4f, 0.4f));
        // Gate-lintel variant: sign_base text occupies only the centre
        // ~40% of the 2048x256 plate, so gate quads crop the UV window
        // to the star+text band and the characters render ~1.8x larger
        // (stage-4 fix; small SignBoards keep the full plate).
        M["signBaseGate"] = EmissiveMat(Tex("sign_base"), Color.white, new Color(0.4f, 0.4f, 0.4f));
        M["signBaseGate"].mainTextureScale = new Vector2(0.56f, 1f);
        M["signBaseGate"].mainTextureOffset = new Vector2(0.20f, 0f);
        M["signBaseGate"].SetTextureScale("_EmissionMap", new Vector2(0.56f, 1f));
        M["signBaseGate"].SetTextureOffset("_EmissionMap", new Vector2(0.20f, 0f));
        M["num09"] = TransparentMat(Tex("num09"), Color.white, -8f);
        M["num27"] = TransparentMat(Tex("num27"), Color.white, -8f);
        M["num18"] = TransparentMat(Tex("num18"), Color.white, -8f);
        M["num36"] = TransparentMat(Tex("num36"), Color.white, -8f);
        M["helipadH"] = TransparentMat(Tex("helipad_h"), Color.white, -8f);
        M["taxiYellow"] = StdMat(Tex("paint"), new Color(0.95f, 0.72f, 0.12f), 0.05f, -7f);

        BuildGroundAndRoads(ctx);
        for (int col = 0; col < 6; col++)
            for (int row = 0; row < 6; row++)
                BuildBlock(ctx, col, row);
        BuildStreetFurniture(ctx);
        // Stage 2: airport + east super-runway + ring road, military base,
        // parked aircraft/vehicles (partial-class files).
        BuildStage2Airport(ctx);
        BuildStage2Base(ctx);
        BuildStage2Vehicles(ctx);
        ctx.Finish();
        ctx.res.runtimeAssets = s_runtime; s_runtime = null;
        Debug.Log($"NEWCITY built meshes={ctx.res.meshObjects} tris={ctx.res.triangles} colliders={ctx.res.colliders} mats={ctx.res.materials} registry={ctx.res.registry.Count} overhead={ctx.res.overhead.Count}");
        return ctx.res;
    }

    // Ground visual heights (all <= 3.5mm over the y=0 physics slab):
    const float YBlock = 0.002f, YRoad = 0.003f, YPlaza = 0.004f, YPaint = 0.006f, YDecal = 0.007f;

    static void BuildGroundAndRoads(Ctx ctx)
    {
        ctx.chunk = "ground";
        // Full-map reserve base (stage2: 3000x2100 centred (650,50),
        // top y=-1.0 below seaY -0.75 so sea/rescue logic still trips
        // off-land): no void anywhere.
        ctx.Box("reserve_base", "ground", new Vector3(650, -1.5f, 50), new Vector3(3000, 1, 2100), "grassBase", "grassBase", 0.02f, 0.02f);
        // City slab: physics top y=0, visual top y=0 (sidewalk texture).
        ctx.Box("city_slab", "ground", new Vector3(0, -0.25f, 0), new Vector3(980, 0.5f, 980), "sidewalk", "sidewalk", 1f / 6f, 1f / 6f);
        // Stage-2 east land slab: physics top y=0 covering ring road,
        // airport, base, east strip and coastal road. Visual grass;
        // stage-2 builders lay concrete/asphalt decals 2-7mm above.
        // x[450,1990] z[-710,870].
        ctx.Box("east_slab", "ground", new Vector3(1220, -0.25f, 85), new Vector3(1540, 0.5f, 1570), "grassBase", "grassBase", 0.02f, 0.02f);
        // South-west land slab (coastal road west segment + city-south
        // grass + beach): same y=0 top, south edge at waterline z=-700.
        ctx.Box("south_slab", "ground", new Vector3(-20, -0.25f, -575), new Vector3(940, 0.5f, 250), "grassBase", "grassBase", 0.02f, 0.02f);

        var asphalt = ctx.B("asphalt");
        var white = ctx.B("paintWhite");
        var yellow = ctx.B("paintYellow");
        var curb = ctx.B("curb");
        foreach (float rx in RoadLines)
        {
            for (int i = 0; i < 6; i++)
            {
                float cz = BlockCenters[i];
                asphalt.FlatQuad(rx, cz, 14, BlockNet, YRoad, 0.125f);
                asphalt.FlatQuad(cz, rx, BlockNet, 14, YRoad, 0.125f);
            }
            foreach (float rz in RoadLines)
                asphalt.FlatQuad(rx, rz, 14, 14, YRoad, 0.125f);
            // painted curb strips at carriageway edges (flush, no raised curb:
            // a 12cm box curb would wall the car; paint + drain reads as curb)
            for (int i = 0; i < 6; i++)
            {
                float c = BlockCenters[i];
                curb.FlatQuad(rx - 7.18f, c, 0.36f, BlockNet, YBlock, 1f / 6f);
                curb.FlatQuad(rx + 7.18f, c, 0.36f, BlockNet, YBlock, 1f / 6f);
                curb.FlatQuad(c, rx - 7.18f, BlockNet, 0.36f, YBlock, 1f / 6f);
                curb.FlatQuad(c, rx + 7.18f, BlockNet, 0.36f, YBlock, 1f / 6f);
            }
        }
        // Markings, China urban standard layout for 4x3.5m lanes:
        // centre double-yellow solid (2x0.15, centres +-0.16), lane lines
        // dashed white at +-3.5 (lane boundaries), edge lines solid at +-6.7,
        // crosswalks just outside the intersection box, stop lines on the
        // approach (right-hand traffic) side before each crosswalk, arrows.
        foreach (float rx in RoadLines)
        {
            for (int i = 0; i < 6; i++)
            {
                float c = BlockCenters[i];
                // double yellow, continuous between crosswalks (segment only)
                yellow.FlatQuad(rx - 0.16f, c, 0.15f, BlockNet - 8f, YPaint, 1f);
                yellow.FlatQuad(rx + 0.16f, c, 0.15f, BlockNet - 8f, YPaint, 1f);
                yellow.FlatQuad(c, rx - 0.16f, BlockNet - 8f, 0.15f, YPaint, 1f);
                yellow.FlatQuad(c, rx + 0.16f, BlockNet - 8f, 0.15f, YPaint, 1f);
                // edge lines
                white.FlatQuad(rx - 6.7f, c, 0.15f, BlockNet - 4f, YPaint, 1f);
                white.FlatQuad(rx + 6.7f, c, 0.15f, BlockNet - 4f, YPaint, 1f);
                white.FlatQuad(c, rx - 6.7f, BlockNet - 4f, 0.15f, YPaint, 1f);
                white.FlatQuad(c, rx + 6.7f, BlockNet - 4f, 0.15f, YPaint, 1f);
            }
            for (float p = -448; p <= 448; p += 6)
            {
                bool nearInter = false;
                foreach (float rz in RoadLines) if (Mathf.Abs(p - rz) < 13) nearInter = true;
                if (nearInter) continue;
                // dashed lane lines (3m dash / 3m gap) at lane boundaries +-3.5
                white.FlatQuad(rx - 3.5f, p, 0.15f, 3f, YPaint, 1f);
                white.FlatQuad(rx + 3.5f, p, 0.15f, 3f, YPaint, 1f);
                white.FlatQuad(p, rx - 3.5f, 3f, 0.15f, YPaint, 1f);
                white.FlatQuad(p, rx + 3.5f, 3f, 0.15f, YPaint, 1f);
            }
            foreach (float rz in RoadLines)
            {
                // zebra crosswalks: band centre 8.8m from intersection centre
                // (carriageway edge 7.0 + 0.2 gap + 1.6 half-band), stripes
                // 0.5m wide along walking dir... stripes long across band.
                for (int s = -5; s <= 5; s++)
                {
                    float off = s * 1.25f;
                    if (Mathf.Abs(off) > 6.4f) continue;
                    white.FlatQuad(rx + off, rz - 8.45f, 0.6f, 2.5f, YPaint, 1f);
                    white.FlatQuad(rx + off, rz + 8.45f, 0.6f, 2.5f, YPaint, 1f);
                    white.FlatQuad(rx - 8.45f, rz + off, 2.5f, 0.6f, YPaint, 1f);
                    white.FlatQuad(rx + 8.45f, rz + off, 2.5f, 0.6f, YPaint, 1f);
                }
                // stop lines (approach side, right-hand traffic):
                // south approach drives north on east half; north approach
                // drives south on west half; west approach drives east on
                // south half; east approach drives west on north half.
                white.FlatQuad(rx + 3.5f, rz - 10.6f, 6.4f, 0.4f, YPaint, 1f);
                white.FlatQuad(rx - 3.5f, rz + 10.6f, 6.4f, 0.4f, YPaint, 1f);
                white.FlatQuad(rx - 10.6f, rz - 3.5f, 0.4f, 6.4f, YPaint, 1f);
                white.FlatQuad(rx + 10.6f, rz + 3.5f, 0.4f, 6.4f, YPaint, 1f);
                // direction arrows in approach lanes, 6m before stop line
                var arrow = ctx.B("arrow");
                arrow.FlatQuad01(rx + 1.75f, rz - 17.5f, 1.6f, 4.2f, YDecal, 0f);
                arrow.FlatQuad01(rx + 5.25f, rz - 17.5f, 1.6f, 4.2f, YDecal, 0f);
                arrow.FlatQuad01(rx - 1.75f, rz + 17.5f, 1.6f, 4.2f, YDecal, 180f);
                arrow.FlatQuad01(rx - 5.25f, rz + 17.5f, 1.6f, 4.2f, YDecal, 180f);
                arrow.FlatQuad01(rx - 17.5f, rz - 1.75f, 1.6f, 4.2f, YDecal, 90f);
                arrow.FlatQuad01(rx - 17.5f, rz - 5.25f, 1.6f, 4.2f, YDecal, 90f);
                arrow.FlatQuad01(rx + 17.5f, rz + 1.75f, 1.6f, 4.2f, YDecal, 270f);
                arrow.FlatQuad01(rx + 17.5f, rz + 5.25f, 1.6f, 4.2f, YDecal, 270f);
            }
            // manholes in lane + drains at edge, staggered
            var mh = ctx.B("manhole"); var dr = ctx.B("drain");
            for (float p = -425; p <= 425; p += 50)
            {
                mh.FlatQuad01(rx + 1.75f, p + 12.5f, 0.85f, 0.85f, YDecal);
                mh.FlatQuad01(p - 12.5f, rx - 5.25f, 0.85f, 0.85f, YDecal);
                dr.FlatQuad01(rx + 6.55f, p, 0.55f, 1.1f, YDecal);
                dr.FlatQuad01(p, rx - 6.55f, 1.1f, 0.55f, YDecal);
            }
        }
    }

    static readonly string[] Facades = { "facadeA", "facadeB", "facadeC" };
    static readonly string[] Shops = { "shopA", "shopB", "shopC", "shopD", "shopE", "shopF",
        "shopG", "shopH", "shopI", "shopJ", "shopK", "shopL", "shopM", "shopN", "shopO", "shopP", "shopQ", "shopR" };

    // One building: 4.2m shop podium (real shopfront texture, sign band
    // 3.2-4.2m, 2.4m doors) + upper floors. AO strip at the base.
    static void Building(Ctx ctx, string name, float cx, float cz, float w, float d, int floors, bool office, bool shopPodium)
    {
        float uOff = (float)ctx.rng.NextDouble() * 4f;
        float baseY = 0f;
        if (shopPodium)
        {
            // rework3 shop dedup: one segment = one 12m shopfront tile
            // (2 named shops), assigned from a single deterministic
            // sequence with step 5 (coprime with 18 tiles), so no name
            // repeats within any 18 consecutive segments = any street
            // frontage in one view. Ends are plain facade, not shops.
            bool alongX = w >= d;
            float plen = alongX ? w : d;
            int segs = Mathf.Max(1, Mathf.RoundToInt(plen / 12f));
            for (int i = 0; i < segs; i++)
            {
                float segLen = plen / segs;
                float off = -plen / 2 + segLen * (i + 0.5f);
                var sc = alongX ? new Vector3(cx + off, 2.1f, cz) : new Vector3(cx, 2.1f, cz + off);
                var ss = alongX ? new Vector3(segLen, 4.2f, d) : new Vector3(w, 4.2f, segLen);
                string shop = Shops[(ctx.shopSeq++ * 5) % Shops.Length];
                // stage4: podium end walls rotate facadeA/B/C too (was
                // always facadeC, every street corner read identical)
                string endFac = Facades[(ctx.shopSeq + i) % Facades.Length];
                if (alongX)
                    ctx.Box(name + "_podium", "building", sc, ss, shop, "roof",
                            1f / segLen, 1f / 4.2f, collider: false, xMat: endFac);
                else
                    ctx.Box(name + "_podium", "building", sc, ss, endFac, "roof",
                            1f / segLen, 1f / 4.2f, collider: false, xMat: shop);
            }
            ctx.AddBoxCollider(name + "_podium", "building", new Vector3(cx, 2.1f, cz),
                               new Vector3(w, 4.2f, d));
            ctx.AoAround(cx, cz, w, d);
            baseY = 4.2f;
        }
        if (floors > 0)
        {
            float fh = office ? 3.6f : 3.0f;
            float h = floors * fh;
            float inset = shopPodium ? 1.2f : 0f;
            float uw = w - inset * 2, ud = d - inset * 2;
            // stage4 facade de-repetition: the upper block is split
            // into ~30m segments along its long axis, each segment
            // rotating facadeA/B/C (office/officeB) with a QUANTIZED
            // UV offset. The facade tile is 12m = 4 window bays x
            // 4 floors (3m pitch), so offsets in 0.25 steps keep
            // window columns on a known 1.5+3k grid from the face's
            // left edge and floor rows on 3m lines - that is what
            // lets FacadeDetail hang balconies/AC units exactly
            // under real texture windows. (Old code: continuous
            // uOff and an integer vOff, which mod 1 was always 0,
            // so every building showed the same vertical pattern.)
            int bh = HashSeed(cx * 1.7f + w, cz * 1.3f - d) ^ (int)(uOff * 7919f);
            int facIdx = ((bh % 3) + 3) % 3;
            bool alongX = uw >= ud;
            float ulen = alongX ? uw : ud;
            int segs = Mathf.Max(1, Mathf.RoundToInt(ulen / 30f));
            for (int i = 0; i < segs; i++)
            {
                float segLen = ulen / segs;
                float off = -ulen / 2 + segLen * (i + 0.5f);
                string fac = office
                    ? (((bh + i) & 1) == 0 ? "office" : "officeB")
                    : Facades[(facIdx + i) % Facades.Length];
                // u phase compensates the segment's start offset so
                // the window grid is continuous across joints on the
                // south/east faces (base offset quantized to bays);
                // FacadeDetail shifts its bay start on north/west
                // faces by the residual (ulen-segLen) mod 3.
                float su = ((bh & 3) * 0.25f) - i * segLen / 12f;
                float sv = (((bh >> (5 + i)) & 3) * 0.25f);
                var sc = alongX ? new Vector3(cx + off, baseY + h / 2, cz)
                                : new Vector3(cx, baseY + h / 2, cz + off);
                var ss = alongX ? new Vector3(segLen, h, ud) : new Vector3(uw, h, segLen);
                ctx.Box(name + "_upper", "building", sc, ss, fac, "roof",
                        1f / 12f, 1f / 12f, su, sv, collider: false, xMat: fac);
            }
            ctx.AddBoxCollider(name + "_upper", "building",
                               new Vector3(cx, baseY + h / 2, cz), new Vector3(uw, h, ud));
            FacadeDetail(ctx, cx, cz, uw, ud, baseY, h, floors, office, shopPodium, bh, segs);
            if (!shopPodium) ctx.AoAround(cx, cz, w, d);
            // stage4 roof variation: plant box position, AC count and
            // an occasional water tank vary by building hash (was an
            // identical plant + 3 AC in a row on every roof)
            float plantOff = (((bh >> 9) & 3) - 1.5f) * 0.08f;
            ctx.Box(name + "_plant", "roofprop",
                    new Vector3(cx + w * (0.18f + plantOff), baseY + h + 1.1f, cz + d * plantOff),
                    new Vector3(Mathf.Min(8f, w * 0.3f), 2.2f, Mathf.Min(6f, d * 0.3f)), "courtyard", "roof", 0.1f, 0.1f);
            int roofAc = 2 + (((bh >> 11) & 3) % 3);
            for (int i = 0; i < roofAc; i++)
            {
                float ax = cx - w * 0.3f + i * w * 0.22f + (((bh >> (13 + i)) & 3) - 1.5f) * 0.8f;
                float az = cz + d * (0.24f - ((bh >> 17) & 1) * 0.48f);
                ctx.Box(name + "_roofac", "roofprop", new Vector3(ax, baseY + h + 0.45f, az),
                        new Vector3(1.6f, 0.9f, 1.0f), "acunit", "stone", 0.6f, 1.0f);
            }
            if ((bh % 3) == 0 && w >= 18f && d >= 16f)
                ctx.Cylinder(name + "_watertank", "roofprop",
                             new Vector3(cx - w * 0.32f, baseY + h + 0.9f, cz - d * 0.28f),
                             0.8f, 1.8f, "stone", 8);
        }
        else if (shopPodium)
        {
            // podium-only block (landmark): still gets the sign-band
            // fascia so its shopfronts match the rest of the city
            FacadeFascia(ctx, cx, cz, w, d);
        }
    }

    // ---- stage4 facade detail (all reuse existing materials, so the
    // chunk|mat merged meshes - and draw calls - do not grow) ----
    // Vertical quad with an explicit outward normal. right =
    // outward x up is the viewer's right on that face.
    static void FaceQuad(Ctx ctx, Vector3 centre, Vector3 outward, float w, float h, string mat)
    {
        Vector3 right = Vector3.Cross(outward, Vector3.up).normalized;
        Vector3 a = centre - right * (w / 2) - Vector3.up * (h / 2);
        Vector3 b = centre + right * (w / 2) - Vector3.up * (h / 2);
        Vector3 c = centre + right * (w / 2) + Vector3.up * (h / 2);
        Vector3 d = centre - right * (w / 2) + Vector3.up * (h / 2);
        ctx.B(mat).Quad(b, a, d, c, new Vector2(1, 0), new Vector2(0, 0),
                        new Vector2(0, 1), new Vector2(1, 1));
    }

    static int DetailHash(int seed, int a, int b, int c)
    {
        unchecked
        {
            int n = seed ^ (a * 374761393) ^ (b * 668265263) ^ (c * 1274126177);
            n = (n ^ (n >> 13)) * 1274126177;
            return (n ^ (n >> 16)) & 0x7fffffff;
        }
    }

    // Dark sign-band fascia framing the top of the 4.2m shop podium
    // on its two long (shopfront) faces.
    static void FacadeFascia(Ctx ctx, float cx, float cz, float w, float d)
    {
        if (w >= d)
        {
            FaceQuad(ctx, new Vector3(cx, 4.10f, cz - d / 2 - 0.04f), new Vector3(0, 0, -1), w, 0.20f, "darkMetal");
            FaceQuad(ctx, new Vector3(cx, 4.10f, cz + d / 2 + 0.04f), new Vector3(0, 0, 1), w, 0.20f, "darkMetal");
        }
        else
        {
            FaceQuad(ctx, new Vector3(cx - w / 2 - 0.04f, 4.10f, cz), new Vector3(-1, 0, 0), d, 0.20f, "darkMetal");
            FaceQuad(ctx, new Vector3(cx + w / 2 + 0.04f, 4.10f, cz), new Vector3(1, 0, 0), d, 0.20f, "darkMetal");
        }
        ctx.AddOverhead("facade_fascia", new Vector3(cx, 4.10f, cz),
                        new Vector3(w + 0.08f, 0.20f, d + 0.08f));
    }

    // Balconies / wall AC units (residential) or vertical fins +
    // mid band (office) on the two long faces, stone cornice under
    // the roof on all four, pilasters at segment joints. Everything
    // is flush against or protruding from the upper-box collider
    // envelope and above the 4.2m podium (or, without a podium,
    // above 3m), so no new colliders: these are overhead items in
    // the same sense as signs/awnings, registered below. Density is
    // probability-scaled by grid size so a tall wide block gets
    // about as many elements as a small one (tri budget).
    static void FacadeDetail(Ctx ctx, float cx, float cz, float uw, float ud,
                             float baseY, float h, int floors, bool office,
                             bool shopPodium, int bh, int segs)
    {
        if (shopPodium) FacadeFascia(ctx, cx, cz, uw + 2.4f, ud + 2.4f);
        // cornice band just under the roof, all four faces
        float cy = baseY + h - 0.30f;
        FaceQuad(ctx, new Vector3(cx, cy, cz - ud / 2 - 0.09f), new Vector3(0, 0, -1), uw + 0.18f, 0.36f, "stone");
        FaceQuad(ctx, new Vector3(cx, cy, cz + ud / 2 + 0.09f), new Vector3(0, 0, 1), uw + 0.18f, 0.36f, "stone");
        FaceQuad(ctx, new Vector3(cx - uw / 2 - 0.09f, cy, cz), new Vector3(-1, 0, 0), ud + 0.18f, 0.36f, "stone");
        FaceQuad(ctx, new Vector3(cx + uw / 2 + 0.09f, cy, cz), new Vector3(1, 0, 0), ud + 0.18f, 0.36f, "stone");
        ctx.AddOverhead("facade_cornice", new Vector3(cx, cy, cz),
                        new Vector3(uw + 0.18f, 0.36f, ud + 0.18f));

        bool alongX = uw >= ud;
        float len = alongX ? uw : ud;
        // detail starts over the podium roof, or at 3m without one:
        // nothing protrudes into pedestrian space without a collider
        float detailY0 = shopPodium ? baseY : Mathf.Min(3f, baseY + h);
        float detailH = baseY + h - detailY0;
        float halfThick = (alongX ? ud : uw) / 2f;
        // pilasters at segment joints (long faces)
        for (int i = 1; i < segs; i++)
        {
            float off = -len / 2 + len * i / segs;
            foreach (float sd in new[] { -1f, 1f })
            {
                var outw = alongX ? new Vector3(0, 0, sd) : new Vector3(sd, 0, 0);
                var ctr = alongX ? new Vector3(cx + off, detailY0 + detailH / 2, cz + sd * (halfThick + 0.05f))
                                 : new Vector3(cx + sd * (halfThick + 0.05f), detailY0 + detailH / 2, cz + off);
                FaceQuad(ctx, ctr, outw, 0.6f, detailH, "stone");
            }
        }

        foreach (float sd in new[] { -1f, 1f })
        {
            var outw = alongX ? new Vector3(0, 0, sd) : new Vector3(sd, 0, 0);
            Vector3 right = Vector3.Cross(outw, Vector3.up).normalized;
            // face centre at wall plane; bay centres measured from the
            // viewer's left edge: 1.5 + 3k (quantized-UV window grid)
            var faceC = alongX ? new Vector3(cx, 0, cz + sd * halfThick)
                               : new Vector3(cx + sd * halfThick, 0, cz);
            Vector3 Bay(float fromLeft, float y, float outDist) =>
                faceC - right * (len / 2) + right * fromLeft + outw * outDist + Vector3.up * y;

            if (office)
            {
                // vertical fins every 6m, a few skipped by hash
                for (float p = 3f; p < len - 1f; p += 6f)
                {
                    if (DetailHash(bh, (int)p, (int)sd, 7) % 4 == 0) continue;
                    FaceQuad(ctx, Bay(p, detailY0 + detailH / 2, 0.30f), outw, 0.35f, detailH - 0.7f, "stone");
                    FaceQuad(ctx, Bay(p - 0.175f, detailY0 + detailH / 2, 0.15f), -right, 0.30f, detailH - 0.7f, "stone");
                    FaceQuad(ctx, Bay(p + 0.175f, detailY0 + detailH / 2, 0.15f), right, 0.30f, detailH - 0.7f, "stone");
                }
                if (floors >= 8)
                    FaceQuad(ctx, Bay(len / 2, baseY + h / 2, 0.06f), outw, len, 0.30f, "stone");
                continue;
            }

            int bays = Mathf.Max(1, Mathf.FloorToInt((len - 1.2f) / 3f));
            float segLen = len / segs;
            bool alignedFace = alongX ? sd < 0 : sd > 0; // south / east
            float bayStart = alignedFace ? 1.5f
                : 1.5f + ((len - segLen) % 3f);
            float grid = Mathf.Max(1f, floors * bays * 2f);
            float pBalcony = Mathf.Clamp(3.5f / grid, 0.015f, 0.30f);
            float pAc = Mathf.Clamp(3.5f / grid, 0.015f, 0.30f);
            for (int f = 0; f < floors; f++)
            {
                float fy = baseY + f * 3.0f; // floor line (3m storey)
                for (int k = 0; k < bays; k++)
                {
                    float p = bayStart + k * 3f;
                    if (p < 1.3f || p > len - 1.3f) continue;
                    int hh = DetailHash(bh, f * 31 + k, (int)(sd + 1), 3);
                    // balcony: slab + fascia + solid rail, 2.4w x 0.9d,
                    // rail top 1.15m over the floor line. Skipped on
                    // the podium-roof floor (the ledge is the terrace).
                    if (f > 0 && (hh % 1000) < pBalcony * 1000f)
                    {
                        var slabC = Bay(p, fy + 0.06f, 0.45f);
                        if (alongX) ctx.B("stone").FlatQuad(slabC.x, slabC.z, 2.4f, 0.9f, fy + 0.10f, 0.3f);
                        else ctx.B("stone").FlatQuad(slabC.x, slabC.z, 0.9f, 2.4f, fy + 0.10f, 0.3f);
                        FaceQuad(ctx, Bay(p, fy + 0.02f, 0.90f), outw, 2.4f, 0.16f, "stone");
                        FaceQuad(ctx, Bay(p, fy + 0.62f, 0.87f), outw, 2.4f, 1.05f, "darkMetal");
                        FaceQuad(ctx, Bay(p - 1.2f, fy + 0.62f, 0.45f), -right, 0.9f, 1.05f, "darkMetal");
                        FaceQuad(ctx, Bay(p + 1.2f, fy + 0.62f, 0.45f), right, 0.9f, 1.05f, "darkMetal");
                        // planter strip on some rails
                        if (hh % 3 == 0)
                            FaceQuad(ctx, Bay(p, fy + 1.08f, 0.90f), outw, 2.0f, 0.26f, "flowers");
                    }
                    // wall AC unit beside the window, over the spot
                    // the texture paints one: 0.85 x 0.6 x 0.28
                    if ((shopPodium || f > 0) && ((hh / 1000) % 1000) < pAc * 1000f && p + 1.45f < len - 0.4f)
                    {
                        float ap = p + 1.05f, ay = fy + 0.62f;
                        FaceQuad(ctx, Bay(ap, ay, 0.28f), outw, 0.85f, 0.60f, "acunit");
                        var topC = Bay(ap, ay + 0.30f, 0.14f);
                        if (alongX) ctx.B("stone").FlatQuad(topC.x, topC.z, 0.85f, 0.28f, ay + 0.30f, 0.3f);
                        else ctx.B("stone").FlatQuad(topC.x, topC.z, 0.28f, 0.85f, ay + 0.30f, 0.3f);
                        FaceQuad(ctx, Bay(ap - 0.425f, ay, 0.14f), -right, 0.28f, 0.60f, "stone");
                        FaceQuad(ctx, Bay(ap + 0.425f, ay, 0.14f), right, 0.28f, 0.60f, "stone");
                    }
                }
            }
        }
        // one overhead entry per building for the whole detail set.
        // Lowest underside: podium-floor AC base at 4.52m, or the
        // second-floor balcony slab at 3.02m without a podium -
        // both over the 2.4m overhead clearance standard. Bounds
        // bottom is that underside, not the building base.
        float lowY = shopPodium ? 4.5f : 3.0f;
        float topY = baseY + h;
        ctx.AddOverhead("facade_detail", new Vector3(cx, (lowY + topY) / 2, cz),
                        new Vector3(uw + 1.8f, topY - lowY, ud + 1.8f));
    }

    static void ParkingBays(Ctx ctx, float cx, float cz, int count, bool alongX)
    {
        var white = ctx.B("paintWhite");
        for (int i = 0; i <= count; i++)
        {
            float off = (i - count / 2f) * 2.6f;
            if (alongX) white.FlatQuad(cx + off, cz, 0.14f, 5.2f, YPaint, 1f);
            else white.FlatQuad(cx, cz + off, 5.2f, 0.14f, YPaint, 1f);
        }
        // wheel stops at bay ends
        for (int i = 0; i < count; i++)
        {
            float off = (i - (count - 1) / 2f) * 2.6f;
            if (alongX) ctx.Box("wheel_stop", "prop", new Vector3(cx + off, 0.08f, cz + 2.2f), new Vector3(1.4f, 0.13f, 0.15f), "stone", "stone", 0.2f, 0.2f);
            else ctx.Box("wheel_stop", "prop", new Vector3(cx + 2.2f, 0.08f, cz + off), new Vector3(0.15f, 0.13f, 1.4f), "stone", "stone", 0.2f, 0.2f);
        }
    }

    // ---------------- street props (visual == collider, Prop layer) ----------------
    static int HashSeed(float x, float z) => (int)(x * 73856093) ^ (int)(z * 19349663);

    // Real tree, 3 crown shapes mixed by position hash (round / umbrella /
    // columnar) so streets do not read as one cloned model: tapered trunk
    // (capsule collider), 4-5 branches, jittered canopy clusters in 3 leaf
    // shades + alpha-cutout leaf cards on the canopy surface for leaf
    // clumping at close range. Stone-edged soil tree pit, not a wood disc.
    static void LeafCluster(Ctx ctx, Vector3 c, float r, int seed, int cards, float sizeMul = 1f, float tiltMul = 1f, float minY = 0f)
    {
        // Crossed cutout leaf cards: the whole canopy is cards +
        // branch structure, no blob volumes (rework3: blob canopies
        // read as faceted blocks with seam spikes).
        // Stage4 near-range pass, same card count: cards sit on a
        // spherical shell (bias outward, y-squashed) instead of a
        // box volume whose corners went sparse and whose centre
        // clumped; each card faces roughly outward from the cluster
        // centre with jitter, instead of fully random orientation
        // where ~1/3 of cards were near edge-on (invisible) and the
        // rest read as flat billboards. Cards are ~25% smaller with
        // wider size variance; callers add a card or two per cluster
        // to hold coverage. Inner cards take the darker leafcardB,
        // outer cards A/C, for depth colour variation.
        var rng = new System.Random(seed);
        var cardMats = new[] { "leafcardA", "leafcardB", "leafcardC" };
        for (int i = 0; i < cards; i++)
        {
            float th = (float)rng.NextDouble() * Mathf.PI * 2f;
            float ph = Mathf.Acos(1f - (float)rng.NextDouble() * 1.7f); // bias upper hemisphere
            float rr = 0.38f + 0.62f * Mathf.Pow((float)rng.NextDouble(), 0.6f);
            var dir = new Vector3(Mathf.Sin(ph) * Mathf.Cos(th),
                                  Mathf.Cos(ph) * 0.78f,
                                  Mathf.Sin(ph) * Mathf.Sin(th));
            var pos = c + dir * (r * rr);
            if (pos.y < minY) pos.y = minY; // tree canopy cards stay above head height (rework4: 2.2m)
            float sz = r * sizeMul * (0.85f + (float)rng.NextDouble() * 0.85f);
            // card normal ~ outward dir (flattened for shrubs/hedges
            // via tiltMul), plus jitter so no two cards align
            var nrm = Vector3.Lerp(Vector3.up, dir.normalized, Mathf.Clamp01(tiltMul)).normalized;
            var q = Quaternion.LookRotation(nrm) * Quaternion.Euler(
                        ((float)rng.NextDouble() - 0.5f) * 55f * tiltMul,
                        ((float)rng.NextDouble() - 0.5f) * 40f,
                        (float)rng.NextDouble() * 360f);
            var right = q * Vector3.right; var up = q * Vector3.up;
            var mb = ctx.B(rr < 0.62f ? "leafcardB" : cardMats[rng.Next(3)]);
            bool flip = rng.Next(2) == 0;
            mb.Quad(pos - right * sz / 2 - up * sz / 2, pos + right * sz / 2 - up * sz / 2,
                    pos + right * sz / 2 + up * sz / 2, pos - right * sz / 2 + up * sz / 2,
                    new Vector2(flip ? 1 : 0, 0), new Vector2(flip ? 0 : 1, 0),
                    new Vector2(flip ? 0 : 1, 1), new Vector2(flip ? 1 : 0, 1));
        }
    }

    // Real tree: bent tapered trunk + root flare, forked branches with
    // sub-branches, leaf-card clusters at branch ends. 3 crown shapes.
    // Stone-curbed soil pit with real thickness.
    static void Tree(Ctx ctx, float x, float z, float scale = 1f)
    {
        var rng = new System.Random(HashSeed(x, z));
        int shape = ((HashSeed(x, z) % 3) + 3) % 3; // 0 round 1 umbrella 2 columnar
        float trunkH = (shape == 2 ? 2.3f : 2.8f) * scale;
        float bend = ((float)rng.NextDouble() - 0.5f) * 0.35f * scale;
        var baseP = new Vector3(x, 0f, z);
        var midP = new Vector3(x + bend * 0.4f, trunkH * 0.55f, z + bend * 0.3f);
        var forkP = new Vector3(x + bend, trunkH, z + bend * 0.6f);
        ctx.Tube(baseP, midP, 0.24f * scale, 0.165f * scale, "trunk", 6);
        ctx.Tube(midP, forkP, 0.165f * scale, 0.105f * scale, "trunk", 6);
        ctx.Cylinder("tree_rootflare", "tree", new Vector3(x, 0.16f, z), 0.36f * scale, 0.34f,
                     "trunk", 6, collider: false, rTop: 0.24f * scale);
        ctx.AddCapsuleCollider("tree_trunk", "tree", new Vector3(x, trunkH / 2, z), 0.24f * scale, trunkH);
        ctx.AoDisc(x, z, 1.6f * scale);
        // tree pit: soil bed with thickness + stone curb bars (foot level)
        float pit = 1.6f * scale;
        ctx.Box("tree_pit_soil", "prop", new Vector3(x, 0.035f, z), new Vector3(pit, 0.07f, pit),
                "soil", "soil", 0.7f, 0.7f, collider: false);
        foreach (float sd in new[] { -1f, 1f })
        {
            // x curb: same lean solid as z curb below (stage4: the
            // full Box cost 4 extra tris x ~500 trees)
            float xc = x + sd * (pit / 2 + 0.08f), hlx = (pit + 0.32f) / 2f;
            var curbMbX = ctx.B("stone");
            curbMbX.FlatQuad(xc, z, 0.16f, pit + 0.32f, 0.12f, 0.4f);
            foreach (float fs in new[] { 1f, -1f })
            {
                float fx2 = xc + fs * sd * 0.08f;
                var q0 = new Vector3(fx2, 0f, z + hlx * fs * sd);
                var q1 = new Vector3(fx2, 0f, z - hlx * fs * sd);
                curbMbX.Quad(q0, q1, q1 + Vector3.up * 0.12f, q0 + Vector3.up * 0.12f,
                            new Vector2(0, 0), new Vector2(hlx * 0.8f, 0),
                            new Vector2(hlx * 0.8f, 0.05f), new Vector2(0, 0.05f));
            }
            // z curb as a lean solid (top + both sides, 6 tris; a full
            // Box cost +8.5k tris city-wide - rework4)
            float zc = z + sd * (pit / 2 + 0.08f), hl = (pit + 0.32f) / 2f;
            var curbMb = ctx.B("stone");
            curbMb.FlatQuad(x, zc, pit + 0.32f, 0.16f, 0.12f, 0.4f);
            foreach (float fs in new[] { 1f, -1f })
            {
                float fz = zc + fs * sd * 0.08f;
                var p0 = new Vector3(x - hl * fs * sd, 0f, fz);
                var p1 = new Vector3(x + hl * fs * sd, 0f, fz);
                curbMb.Quad(p0, p1, p1 + Vector3.up * 0.12f, p0 + Vector3.up * 0.12f,
                            new Vector2(0, 0), new Vector2(hl * 0.8f, 0),
                            new Vector2(hl * 0.8f, 0.05f), new Vector2(0, 0.05f));
            }
        }
        int branches = shape == 1 ? 6 : shape == 2 ? 4 : 5;
        for (int i = 0; i < branches; i++)
        {
            float a = i * Mathf.PI * 2f / branches + (float)rng.NextDouble() * 0.9f;
            float reach = (shape == 1 ? 1.85f : shape == 2 ? 0.62f : 1.3f) * scale
                          * (0.82f + (float)rng.NextDouble() * 0.45f);
            float rise = (shape == 1 ? 0.62f : shape == 2 ? 1.7f : 1.15f) * scale
                         * (0.78f + (float)rng.NextDouble() * 0.55f);
            var start = Vector3.Lerp(midP, forkP, 0.35f + 0.6f * i / branches);
            var elbow = start + new Vector3(Mathf.Cos(a) * reach * 0.55f, rise * 0.55f, Mathf.Sin(a) * reach * 0.55f);
            var end = forkP + new Vector3(Mathf.Cos(a) * reach, rise, Mathf.Sin(a) * reach);
            ctx.Tube(start, elbow, 0.085f * scale, 0.05f * scale, "trunk", 3);
            ctx.Tube(elbow, end, 0.05f * scale, 0.022f * scale, "trunk", 3);
            float cr = (shape == 1 ? 1.05f : shape == 2 ? 0.72f : 0.92f) * scale
                       * (0.85f + (float)rng.NextDouble() * 0.4f);
            LeafCluster(ctx, end + Vector3.up * 0.28f * scale, cr, HashSeed(x + i * 7, z - i * 3), 4, 1f, 1f, 2.2f);
            LeafCluster(ctx, elbow + Vector3.up * 0.42f * scale, cr * 0.78f, HashSeed(x - i * 3, z + i * 11), 2, 1f, 1f, 2.2f);
        }
        // leader + crown top
        var topEnd = forkP + Vector3.up * (shape == 2 ? 2.3f : 1.75f) * scale;
        ctx.Tube(forkP, topEnd, 0.09f * scale, 0.03f * scale, "trunk", 4);
        LeafCluster(ctx, topEnd + Vector3.up * 0.25f * scale,
                    (shape == 1 ? 1.35f : shape == 2 ? 0.85f : 1.2f) * scale, HashSeed(x + 5, z - 5), 6, 1f, 1f, 2.2f);
        LeafCluster(ctx, forkP + Vector3.up * (shape == 2 ? 1.35f : 1.0f) * scale,
                    (shape == 1 ? 1.2f : 1.0f) * scale, HashSeed(x - 5, z + 5), 4, 1f, 1f, 2.2f);
        // stage4: low groundcover cards in the pit of large
        // plaza/park trees (scale>=1.05, a few dozen) so the soil
        // bed is not bare at close range; foot-level, inside the
        // trunk capsule's visual footprint, no collider (same
        // written acceptance as the 4cm soil disc).
        if (scale >= 1.05f)
            LeafCluster(ctx, new Vector3(x, 0.22f, z), pit * 0.42f,
                        HashSeed(x * 5, z * 5), 3, 0.55f, 0.35f);
    }

    // Rounded shrub: low leaf-textured core + leaf-card shell (no blob).
    static void Shrub(Ctx ctx, float x, float z, float r, float baseY = 0f)
    {
        ctx.Cylinder("shrub_core", "prop", new Vector3(x, baseY + r * 0.42f, z), r * 0.78f, r * 0.85f,
                     "hedge", 10, collider: false, rTop: r * 0.48f);
        if (baseY < 0.1f) ctx.AddCapsuleCollider("shrub", "prop", new Vector3(x, r * 0.5f, z), r * 0.72f, r * 1.1f);
        LeafCluster(ctx, new Vector3(x, baseY + r * 0.72f, z), r * 0.95f, HashSeed(x * 3, z * 3), 8, 0.72f, 0.5f);
    }

    // Breakaway lamp (collision-feel round): pole + base housing + arm/
    // head (+ the corner street-name blades it carries) are one
    // Breakables instance; a 5 cm base plate stays static as the stub.
    static void Lamp(Ctx ctx, float x, float z, float armDx, float armDz, bool blades = false)
    {
        ctx.Cylinder("lamp_plate", "lamp", new Vector3(x, 0.025f, z), 0.30f, 0.05f, "darkMetal", 6, collider: false);
        ctx.AoDisc(x, z, 0.8f);
        ctx.BeginBreakable(ImpactFeedback.PropKind.LampSmall, new Vector3(x, 0f, z), 0f, 6.3f);
        ctx.Cylinder("lamp_pole", "lamp", new Vector3(x, 3f, z), 0.15f, 6f, "pole", 6, rTop: 0.09f);
        ctx.Cylinder("lamp_base", "lamp", new Vector3(x, 0.3f, z), 0.26f, 0.6f, "darkMetal", 6);
        if (blades)
        {
            ctx.WallQuad(new Vector3(x - 1.55f, 3.58f, z), 3.1f, 0.62f, 0f, "streetA");
            ctx.WallQuad(new Vector3(x - 1.55f, 3.58f, z), 3.1f, 0.62f, 180f, "streetA");
            ctx.WallQuad(new Vector3(x, 2.92f, z - 1.55f), 3.1f, 0.62f, 90f, "streetB");
            ctx.WallQuad(new Vector3(x, 2.92f, z - 1.55f), 3.1f, 0.62f, 270f, "streetB");
        }
        ctx.BreakGroup(1, new Vector3(0f, 5.95f, 0f));
        if (ctx.CurrentBreakable != null)
            ctx.CurrentBreakable.armEnd = new Vector3(armDx * 2.9f, 6.09f, armDz * 2.9f);
        var top = new Vector3(x, 5.95f, z);
        var mid = new Vector3(x + armDx * 1.2f, 6.25f, z + armDz * 1.2f);
        var end = new Vector3(x + armDx * 2.3f, 6.15f, z + armDz * 2.3f);
        ctx.Tube(top, mid, 0.07f, 0.055f, "pole", 4);
        ctx.Tube(mid, end, 0.055f, 0.045f, "pole", 4);
        ctx.Box("lamp_head", "sign", end + new Vector3(0, -0.06f, 0), new Vector3(1.15f, 0.16f, 0.42f),
                "darkMetal", "darkMetal", 0.1f, 0.1f, collider: false);
        float hy = end.y - 0.145f;
        ctx.B("lampHead").Quad(new Vector3(end.x - 0.48f, hy, end.z - 0.15f), new Vector3(end.x + 0.48f, hy, end.z - 0.15f),
            new Vector3(end.x + 0.48f, hy, end.z + 0.15f), new Vector3(end.x - 0.48f, hy, end.z + 0.15f),
            new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1));
        ctx.EndBreakable();
        ctx.AddOverhead("lamp_head", end, new Vector3(1.15f, 0.16f, 0.42f));
    }

    static void Bin(Ctx ctx, float x, float z)
    {
        ctx.BeginBreakable(ImpactFeedback.PropKind.Bin, new Vector3(x, 0f, z), 0f, 0.97f);
        ctx.Cylinder("trash_bin", "prop", new Vector3(x, 0.43f, z), 0.32f, 0.86f, "binGreen", 7, rTop: 0.28f);
        ctx.Cylinder("trash_bin_lid", "prop", new Vector3(x, 0.92f, z), 0.35f, 0.1f, "darkMetal", 7, collider: false);
        ctx.EndBreakable();
        ctx.AoDisc(x, z, 0.55f);
    }

    // Breakaway bollard (collision-feel round): knocked over above
    // ~15 km/h approach, a rigid post below that.
    static void Bollard(Ctx ctx, float x, float z)
    {
        ctx.BeginBreakable(ImpactFeedback.PropKind.Bollard, new Vector3(x, 0f, z), 0f, 0.76f);
        ctx.Cylinder("bollard", "prop", new Vector3(x, 0.38f, z), 0.09f, 0.76f, "darkMetal", 7);
        ctx.Cylinder("bollard_band", "prop", new Vector3(x, 0.62f, z), 0.095f, 0.12f, "yellow", 7, collider: false);
        ctx.EndBreakable();
        ctx.AoDisc(x, z, 0.35f);
    }

    // Continuous trimmed hedge / planting mound (rework3): jittered
    // profile strip with height variation + leaf cards on the surface.
    // Replaces the equidistant green-ball rows. One envelope collider.
    static void ShrubRow(Ctx ctx, float cx, float cz, float w, float d, float height,
                         string coreMat, bool flowerCards, float baseY = 0.10f)
    {
        bool alongX = w >= d;
        float len = alongX ? w : d;
        float thick = alongX ? d : w;
        var rng = new System.Random(HashSeed(cx, cz));
        // cross-section profile: (across -0.5..0.5, height frac)
        // bottom profile points sit BELOW the curb/soil top (rework4:
        // hedge bottom edge floated ~2cm over its stone curb)
        float[,] prof = { { -0.46f, -0.05f }, { -0.49f, 0.55f }, { -0.30f, 0.92f },
                          { 0.0f, 1.0f }, { 0.30f, 0.92f }, { 0.49f, 0.55f }, { 0.46f, -0.05f } };
        int np = prof.GetLength(0);
        int n = Mathf.Max(2, Mathf.RoundToInt(len / 1.8f)); // stage4: 1.4->1.8m stations, leaf cards still break the silhouette
        float seedPh = (float)rng.NextDouble() * 20f;
        var stations = new Vector3[n + 1][];
        for (int i = 0; i <= n; i++)
        {
            float t = -len / 2 + len * i / n;
            float hf = height * (0.90f + 0.10f * Mathf.Sin(i * 1.35f + seedPh)
                                 + ((float)rng.NextDouble() - 0.5f) * 0.13f);
            float lat = ((float)rng.NextDouble() - 0.5f) * 0.07f;
            stations[i] = new Vector3[np];
            for (int k = 0; k < np; k++)
            {
                float across = prof[k, 0] * thick + lat;
                float y = baseY + prof[k, 1] * hf;
                stations[i][k] = alongX ? new Vector3(cx + t, y, cz + across)
                                        : new Vector3(cx + across, y, cz + t);
            }
        }
        var mb = ctx.B(coreMat);
        for (int i = 0; i < n; i++)
            for (int k = 0; k < np - 1; k++)
            {
                var a = stations[i][k]; var b = stations[i + 1][k];
                var c2 = stations[i + 1][k + 1]; var d2 = stations[i][k + 1];
                if (alongX)
                    mb.Quad(a, b, c2, d2, new Vector2(i * 0.55f, k * 0.3f), new Vector2((i + 1) * 0.55f, k * 0.3f),
                            new Vector2((i + 1) * 0.55f, (k + 1) * 0.3f), new Vector2(i * 0.55f, (k + 1) * 0.3f));
                else
                    mb.Quad(b, a, d2, c2, new Vector2(i * 0.55f, k * 0.3f), new Vector2((i + 1) * 0.55f, k * 0.3f),
                            new Vector2((i + 1) * 0.55f, (k + 1) * 0.3f), new Vector2(i * 0.55f, (k + 1) * 0.3f));
            }
        // End caps: winding must face OUTWARD at each end (rework4:
        // one fixed winding left the west end of alongX rows and the
        // north end of alongZ rows backface-culled / see-through).
        // Base order (cen,k+1,k) faces +x for alongX, -z for alongZ.
        foreach (int ei in new[] { 0, n })
        {
            var st = stations[ei];
            var cen = (st[0] + st[np - 1]) / 2 + Vector3.up * height * 0.35f;
            bool flip = alongX ? ei == 0 : ei == n;
            for (int k = 0; k < np - 1; k++)
                if (flip)
                    mb.Tri(cen, st[k], st[k + 1], new Vector2(0.5f, 0.5f),
                           new Vector2((k + 1) * 0.2f, 0), new Vector2(k * 0.2f, 0));
                else
                    mb.Tri(cen, st[k + 1], st[k], new Vector2(0.5f, 0.5f),
                           new Vector2(k * 0.2f, 0), new Vector2((k + 1) * 0.2f, 0));
        }
        // leaf cards breaking the silhouette, alternating sides/top,
        // irregular spacing and size; flower cards sprinkled if asked
        float p = -len / 2 + 0.5f;
        int ci = 0;
        while (p < len / 2 - 0.3f)
        {
            float side = (ci % 3 == 2) ? 0f : (ci % 2 == 0 ? -1f : 1f);
            float across = side * thick * 0.34f + ((float)rng.NextDouble() - 0.5f) * 0.15f;
            float y = baseY + height * (side == 0f ? 0.98f : 0.72f);
            var pos = alongX ? new Vector3(cx + p, y, cz + across)
                             : new Vector3(cx + across, y, cz + p);
            LeafCluster(ctx, pos, 0.42f + (float)rng.NextDouble() * 0.2f,
                        HashSeed(pos.x, pos.z), 2, 0.62f, 0.45f);
            if (flowerCards && ci % 2 == 0)
            {
                var fmb = ctx.B("flowers");
                float fsz = 0.38f + (float)rng.NextDouble() * 0.22f;
                var fq = Quaternion.Euler(-35f + (float)rng.NextDouble() * 25f,
                                          (float)rng.NextDouble() * 360f, 0f);
                var fr = fq * Vector3.right; var fu = fq * Vector3.up;
                var fp = pos + Vector3.up * 0.12f;
                fmb.Quad(fp - fr * fsz / 2 - fu * fsz / 2, fp + fr * fsz / 2 - fu * fsz / 2,
                         fp + fr * fsz / 2 + fu * fsz / 2, fp - fr * fsz / 2 + fu * fsz / 2,
                         new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1));
            }
            p += 1.25f + (float)rng.NextDouble() * 0.9f;
            ci++;
        }
    }

    static void Hedge(Ctx ctx, float cx, float cz, float w, float d)
    {
        ctx.Box("hedge_curb", "prop", new Vector3(cx, 0.09f, cz),
                new Vector3(w + 0.22f, 0.18f, d + 0.22f), "stone", "soil", 0.25f, 0.25f, collider: false);
        ShrubRow(ctx, cx, cz, w, d, 0.98f, "hedge", false);
        ctx.AddBoxCollider("hedge", "prop", new Vector3(cx, 0.54f, cz),
                           new Vector3(w, 1.08f, d));
        ctx.AoAround(cx, cz, w, d, 0.55f);
    }

    static void FlowerBed(Ctx ctx, float cx, float cz, float w, float d)
    {
        ctx.Box("flower_bed", "prop", new Vector3(cx, 0.22f, cz), new Vector3(w, 0.44f, d), "stone", "soil", 0.3f, 0.3f);
        bool alongX = w >= d;
        float mw = alongX ? w - 0.7f : Mathf.Max(0.8f, w - 0.9f);
        float md = alongX ? Mathf.Max(0.8f, d - 0.9f) : d - 0.7f;
        ShrubRow(ctx, cx, cz, mw, md, 0.40f, "leafB", true, 0.38f);
        ctx.AoAround(cx, cz, w, d, 0.6f);
    }

    // 2026-12-14: one knockable section per post span (~3 m). Real mass:
    // two 70x50 rails ~3.5 kg/m each + a 90 mm post ~4.5 kg -> ~26 kg per
    // 3 m panel. Clips let go at ~15 km/h approach (PropKind.Fence);
    // slower it holds like a wall. Same posts/rails/collider envelope as
    // before, cut per span.
    static void Fence(Ctx ctx, float x0, float z0, float x1, float z1)
    {
        float len = Mathf.Sqrt((x1 - x0) * (x1 - x0) + (z1 - z0) * (z1 - z0));
        if (len < 0.5f) return;
        bool alongX = Mathf.Abs(x1 - x0) > Mathf.Abs(z1 - z0);
        int posts = Mathf.Max(2, Mathf.RoundToInt(len / 3f) + 1);
        int spans = posts - 1;
        float sl = len / spans;
        // prop frame: local +X along the fence (Euler(0,-90) * X = +Z)
        float yawX = alongX ? (x1 >= x0 ? 0f : 180f) : (z1 >= z0 ? -90f : 90f);
        for (int i = 0; i < spans; i++)
        {
            float t0 = i / (float)spans, t1 = (i + 1) / (float)spans;
            float ax = Mathf.Lerp(x0, x1, t0), az = Mathf.Lerp(z0, z1, t0);
            float bx = Mathf.Lerp(x0, x1, t1), bz = Mathf.Lerp(z0, z1, t1);
            var mid = new Vector3((ax + bx) / 2, 0f, (az + bz) / 2);
            ctx.BeginBreakable(ImpactFeedback.PropKind.Fence, mid, yawX, 1.1f);
            int carried = 1;
            ctx.Box("fence_post", "prop", new Vector3(ax, 0.55f, az),
                    new Vector3(0.09f, 1.1f, 0.09f), "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
            if (i == spans - 1)
            {
                ctx.Box("fence_post", "prop", new Vector3(bx, 0.55f, bz),
                        new Vector3(0.09f, 1.1f, 0.09f), "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
                carried++;
            }
            foreach (float ry in new[] { 0.45f, 0.95f })
                ctx.Box("fence_rail", "prop", new Vector3(mid.x, ry, mid.z),
                        alongX ? new Vector3(sl, 0.07f, 0.05f) : new Vector3(0.05f, 0.07f, sl),
                        "pole", "pole", 0.2f, 0.2f, collider: false);
            ctx.AddBoxCollider("fence", "prop", new Vector3(mid.x, 0.55f, mid.z),
                alongX ? new Vector3(sl, 1.1f, 0.12f) : new Vector3(0.12f, 1.1f, sl));
            var inst = ctx.CurrentBreakable;
            if (inst != null) { inst.length = sl; inst.mass = 7f * sl + 4.5f * carried; }
            ctx.EndBreakable();
        }
    }

    static void Bench(Ctx ctx, float cx, float cz, float yawDeg)
    {
        // seat + back + legs, rotated as one rotbox collider envelope
        float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
        Vector3 Off(float lx, float lz) => new Vector3(cx + lx * cs + lz * sn, 0, cz - lx * sn + lz * cs);
        var seat = Off(0, 0); seat.y = 0.46f;
        ctx.BeginBreakable(ImpactFeedback.PropKind.Bench, new Vector3(cx, 0f, cz), yawDeg, 1.03f);
        ctx.RotBox("bench_seat", "prop", seat, new Vector3(2.2f, 0.09f, 0.55f), yawDeg, "trunk", "trunk", 0.3f, 0.3f, collider: false);
        var back = Off(0, 0.3f); back.y = 0.78f;
        ctx.RotBox("bench_back", "prop", back, new Vector3(2.2f, 0.5f, 0.08f), yawDeg, "trunk", "trunk", 0.3f, 0.3f, collider: false);
        foreach (float lx in new[] { -0.95f, 0.95f })
        {
            var leg = Off(lx, 0); leg.y = 0.22f;
            ctx.RotBox("bench_leg", "prop", leg, new Vector3(0.09f, 0.44f, 0.5f), yawDeg, "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
        }
        ctx.AddBoxCollider("bench", "prop", new Vector3(cx, 0.5f, cz), new Vector3(2.2f, 1.0f, 0.7f), yawDeg);
        ctx.EndBreakable();
        ctx.AoDisc(cx, cz, 1.5f);
    }

    static void AcGround(Ctx ctx, float x, float z, float yawDeg)
    {
        ctx.RotBox("ac_unit", "prop", new Vector3(x, 0.38f, z), new Vector3(0.95f, 0.76f, 0.38f), yawDeg,
                   "stone", "stone", 0.3f, 0.3f);
        float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
        // front face quad (facing -z local, rotated): centre offset toward facing
        var fc = new Vector3(x - sn * 0.2f, 0.38f, z - cs * 0.2f);
        ctx.WallQuad(fc, 0.9f, 0.7f, yawDeg, "acunit");
        ctx.AoDisc(x, z, 0.8f);
    }

    static void BikeRack(Ctx ctx, float cx, float cz, float yawDeg)
    {
        float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
        Vector3 Off(float lx, float ly, float lz) => new Vector3(cx + lx * cs + lz * sn, ly, cz - lx * sn + lz * cs);
        for (int i = 0; i < 4; i++)
        {
            float lx = -1.35f + i * 0.9f;
            ctx.Tube(Off(lx, 0f, -0.35f), Off(lx, 0.75f, -0.35f), 0.035f, 0.035f, "pole", 5);
            ctx.Tube(Off(lx, 0.75f, -0.35f), Off(lx, 0.75f, 0.35f), 0.035f, 0.035f, "pole", 5);
            ctx.Tube(Off(lx, 0.75f, 0.35f), Off(lx, 0f, 0.35f), 0.035f, 0.035f, "pole", 5);
        }
        ctx.AddBoxCollider("bike_rack", "prop", new Vector3(cx, 0.38f, cz), new Vector3(3.4f, 0.76f, 0.8f), yawDeg);
    }

    static void Cone(Ctx ctx, float x, float z)
    {
        ctx.BeginBreakable(ImpactFeedback.PropKind.Cone, new Vector3(x, 0f, z), 0f, 0.6f);
        ctx.Cylinder("cone", "prop", new Vector3(x, 0.3f, z), 0.19f, 0.6f, "cone", 8, collider: false, rTop: 0.035f);
        ctx.AddCapsuleCollider("cone", "prop", new Vector3(x, 0.3f, z), 0.13f, 0.6f);
        ctx.Cylinder("cone_band", "prop", new Vector3(x, 0.34f, z), 0.125f, 0.14f, "white", 8, collider: false, rTop: 0.10f);
        ctx.Box("cone_base", "prop", new Vector3(x, 0.025f, z), new Vector3(0.42f, 0.05f, 0.42f), "cone", "cone", 0.2f, 0.2f, collider: false);
        ctx.EndBreakable();
    }


    // rework3 #7: blocky parked cars deleted city-wide (they clashed
    // with the real fleet models at street distance). Parking bays stay
    // empty or gain planter islands / bike racks / benches instead.

    // Traffic light: pole (capsule collider) + arm over the corner +
    // 3-lamp head facing outward toward approaching traffic.
    // faceYawDeg uses WallQuad convention (0 faces -z, 90 +x...).
    // 2026-12-14: knockable (PropKind.TrafficLight). Mast + flange/door
    // section + arm + head are one Breakables instance; a 5 cm base plate
    // stays as the stub. Real mass from the size: 0.18 m heavy-wall mast
    // ~33 kg/m x 4.7 m, flange/door section 40 kg, 2.6 m arm ~10 kg/m,
    // 3-lamp head 30 kg -> ~251 kg. Shears at ~40 km/h; the lit lens
    // goes dark after the fall.
    static void TrafficLight(Ctx ctx, float x, float z, float faceYawDeg, bool greenLit)
    {
        ctx.Cylinder("traffic_plate", "lamp", new Vector3(x, 0.025f, z), 0.26f, 0.05f, "darkMetal", 5, collider: false);
        ctx.AoDisc(x, z, 0.55f);
        float fr = faceYawDeg * Mathf.Deg2Rad;
        var f = new Vector3(Mathf.Sin(fr), 0, -Mathf.Cos(fr)); // facing dir
        // prop frame: local +Z along the arm (-f): Euler(0, -faceYaw) * Z = (-sin fr, 0, cos fr)
        ctx.BeginBreakable(ImpactFeedback.PropKind.TrafficLight, new Vector3(x, 0f, z), -faceYawDeg, 5.2f);
        ctx.Cylinder("traffic_pole", "lamp", new Vector3(x, 2.6f, z), 0.09f, 5.2f, "pole", 5, rTop: 0.07f);
        ctx.Cylinder("traffic_base", "lamp", new Vector3(x, 0.25f, z), 0.20f, 0.5f, "darkMetal", 5);
        var headC = new Vector3(x, 4.55f, z) - f * 2.6f;      // arm reaches back over road
        ctx.Tube(new Vector3(x, 5.15f, z), new Vector3(headC.x, 5.15f, headC.z), 0.055f, 0.055f, "pole", 4);
        ctx.Tube(new Vector3(headC.x, 5.15f, headC.z), new Vector3(headC.x, 5.02f, headC.z), 0.04f, 0.04f, "pole", 5);
        ctx.RotBox("traffic_head", "sign", headC, new Vector3(0.40f, 1.08f, 0.34f),
                   faceYawDeg, "darkMetal", "darkMetal", 0.1f, 0.1f, collider: false);
        string[] lampMats = greenLit
            ? new[] { "tlRedOff", "tlAmberOff", "tlGreen" }
            : new[] { "tlRed", "tlAmberOff", "tlGreenOff" };
        for (int i = 0; i < 3; i++)
        {
            var lc = headC + f * 0.19f + Vector3.up * (0.34f - i * 0.34f);
            // lamp disc: 8-gon fan facing traffic
            var right = new Vector3(Mathf.Cos(fr), 0, Mathf.Sin(fr));
            var mb = ctx.B(lampMats[i]);
            for (int k = 0; k < 8; k++)
            {
                float a0 = k * Mathf.PI / 4, a1 = (k + 1) * Mathf.PI / 4;
                var p0 = lc + right * Mathf.Cos(a0) * 0.125f + Vector3.up * Mathf.Sin(a0) * 0.125f;
                var p1 = lc + right * Mathf.Cos(a1) * 0.125f + Vector3.up * Mathf.Sin(a1) * 0.125f;
                mb.Tri(lc, p1, p0, new Vector2(0.5f, 0.5f),
                       new Vector2(0.5f + Mathf.Cos(a1) * 0.5f, 0.5f + Mathf.Sin(a1) * 0.5f),
                       new Vector2(0.5f + Mathf.Cos(a0) * 0.5f, 0.5f + Mathf.Sin(a0) * 0.5f));
            }
        }
        var inst = ctx.CurrentBreakable;
        if (inst != null)
        {
            float mMast = 33f * 4.7f, mBase = 40f, mArm = 10f * 2.6f, mHead = 30f;
            float mTot = mMast + mBase + mArm + mHead;
            inst.mass = mTot;
            inst.hasCom = true;
            inst.comLocal = new Vector3(0f, (mMast * 2.85f + mBase * 0.25f + mArm * 5.15f + mHead * 4.55f) / mTot,
                                        (mArm * 1.3f + mHead * 2.6f) / mTot);
            inst.armEnd = new Vector3(0f, 5.15f, 2.6f);
        }
        ctx.EndBreakable();
        ctx.AddOverhead("traffic_head", headC, new Vector3(0.6f, 1.1f, 0.6f));
    }

    static void InfoBoard(Ctx ctx, float x, float z, float yawDeg)
    {
        foreach (float sd in new[] { -0.55f, 0.55f })
        {
            float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
            ctx.Cylinder("info_post", "prop",
                new Vector3(x + sd * cs, 0.55f, z + sd * sn), 0.05f, 1.1f, "pole", 6);
        }
        ctx.RotBox("info_board_back", "prop", new Vector3(x, 1.35f, z),
                   new Vector3(1.5f, 1.9f, 0.10f), yawDeg, "darkMetal", "darkMetal", 0.1f, 0.1f);
        float fr = yawDeg * Mathf.Deg2Rad;
        var f = new Vector3(Mathf.Sin(fr), 0, -Mathf.Cos(fr));
        ctx.WallQuad(new Vector3(x, 1.35f, z) + f * 0.06f, 1.38f, 1.78f, yawDeg, "infoBoard");
        ctx.AoDisc(x, z, 1.0f);
    }


    // Market stall: counter + crates + striped canopy on posts.
    static void Stall(Ctx ctx, float x, float z, float yawDeg, string canopyMat = null)
    {
        ctx.RotBox("stall_counter", "prop", new Vector3(x, 0.55f, z), new Vector3(3.4f, 1.1f, 1.6f),
                   yawDeg, "trunk", "flowers", 0.3f, 0.3f);
        float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
        foreach (float lx in new[] { -1.6f, 1.6f })
            foreach (float lz in new[] { -0.85f, 0.85f })
                ctx.Cylinder("stall_post", "prop",
                    new Vector3(x + lx * cs + lz * sn, 1.3f, z - lx * sn + lz * cs),
                    0.045f, 2.6f, "pole", 5);
        // canopyMat override lets mixed-block stalls reuse "trunk"
        // (already merged in every chunk) instead of introducing an
        // awning material into chunks that never had one (draw calls)
        var canopy = ctx.B(canopyMat ?? (HashSeed(x, z) % 2 == 0 ? "awningA" : "awningB"));
        Vector3 P(float lx, float ly, float lz) =>
            new Vector3(x + lx * cs + lz * sn, ly, z - lx * sn + lz * cs);
        canopy.Quad(P(-1.95f, 2.85f, -1.15f), P(1.95f, 2.85f, -1.15f), P(1.95f, 2.55f, 1.15f), P(-1.95f, 2.55f, 1.15f),
                    new Vector2(0, 0), new Vector2(1.3f, 0), new Vector2(1.3f, 1), new Vector2(0, 1));
        canopy.Quad(P(1.95f, 2.85f, -1.15f), P(-1.95f, 2.85f, -1.15f), P(-1.95f, 2.55f, 1.15f), P(1.95f, 2.55f, 1.15f),
                    new Vector2(1.3f, 0), new Vector2(0, 0), new Vector2(0, 1), new Vector2(1.3f, 1));
        ctx.AddOverhead("stall_canopy", new Vector3(x, 2.7f, z), new Vector3(3.9f, 0.4f, 2.3f));
        ctx.Box("stall_crate", "prop", new Vector3(x + 2.3f * cs, 0.3f, z - 2.3f * sn),
                new Vector3(0.6f, 0.6f, 0.6f), "trunk", "flowers", 0.3f, 0.3f);
        ctx.AoDisc(x, z, 2.4f);
    }

    // Plaza lamp: tapered pole, twin globe heads (emissive), cap.
    static void PlazaLamp(Ctx ctx, float x, float z)
    {
        ctx.Cylinder("plaza_lamp_pole", "lamp", new Vector3(x, 2.1f, z), 0.11f, 4.2f, "darkMetal", 6, rTop: 0.07f);
        ctx.Cylinder("plaza_lamp_base", "lamp", new Vector3(x, 0.3f, z), 0.24f, 0.6f, "darkMetal", 6);
        ctx.AoDisc(x, z, 0.8f);
        foreach (float sd in new[] { -1f, 1f })
        {
            ctx.Tube(new Vector3(x, 4.05f, z), new Vector3(x + sd * 0.75f, 4.35f, z), 0.04f, 0.035f, "darkMetal", 4);
            ctx.Blob(new Vector3(x + sd * 0.85f, 4.42f, z), 0.21f, "lampHead", HashSeed(x + sd, z), 8, 3, 1f);
            ctx.Cylinder("plaza_lamp_cap", "sign", new Vector3(x + sd * 0.85f, 4.66f, z), 0.10f, 0.14f,
                         "darkMetal", 6, collider: false, rTop: 0.26f);
        }
        ctx.AddOverhead("plaza_lamp_head", new Vector3(x, 4.45f, z), new Vector3(2.2f, 0.6f, 0.6f));
    }

    // ---- stage4 plaza / courtyard fill props (existing materials
    // only; every solid part registers its own collider) ----

    // Abstract plaza sculpture: stone plinth (capsule collider),
    // twin posts inside the plinth footprint, a vertical ring of
    // tube segments whose underside clears 2.5m (overhead), and a
    // gilt sphere in the ring. Real scale: 5.1m overall.
    static void Sculpture(Ctx ctx, float x, float z, float yawDeg)
    {
        ctx.Cylinder("sculpture_plinth", "prop", new Vector3(x, 0.30f, z), 1.15f, 0.60f, "stone", 12);
        ctx.Cylinder("sculpture_plinth_top", "prop", new Vector3(x, 0.66f, z), 0.85f, 0.12f,
                     "darkMetal", 12, collider: false);
        ctx.AoDisc(x, z, 1.9f);
        float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
        // ring plane contains the local x axis; posts at +-0.55m
        foreach (float sd in new[] { -1f, 1f })
        {
            ctx.Tube(new Vector3(x + sd * 0.55f * cs, 0.6f, z - sd * 0.55f * sn),
                     new Vector3(x + sd * 0.55f * cs, 3.1f, z - sd * 0.55f * sn),
                     0.09f, 0.07f, "darkMetal", 6);
            ctx.AddCapsuleCollider("sculpture_post", "prop",
                new Vector3(x + sd * 0.55f * cs, 1.85f, z - sd * 0.55f * sn), 0.09f, 2.5f);
        }
        var centre = new Vector3(x, 3.85f, z);
        const int ringSeg = 14;
        for (int i = 0; i < ringSeg; i++)
        {
            float a0 = i * Mathf.PI * 2 / ringSeg, a1 = (i + 1) * Mathf.PI * 2 / ringSeg;
            Vector3 P(float a) => centre + new Vector3(Mathf.Cos(a) * 1.30f * cs,
                                                       Mathf.Sin(a) * 1.30f,
                                                       -Mathf.Cos(a) * 1.30f * sn);
            ctx.Tube(P(a0), P(a1), 0.085f, 0.085f, "stone", 5);
        }
        ctx.Blob(centre, 0.52f, "yellow", HashSeed(x, z), 10, 4, 1f);
        ctx.AddOverhead("sculpture_ring", centre, new Vector3(2.8f, 2.8f, 2.8f));
    }

    // Stone chess table with two stools (小区棋桌): table box
    // collider == visual, stools capsule colliders.
    static void ChessTable(Ctx ctx, float cx, float cz, float yawDeg)
    {
        float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
        Vector3 Off(float lx, float lz) => new Vector3(cx + lx * cs + lz * sn, 0, cz - lx * sn + lz * cs);
        ctx.RotBox("chess_table_top", "prop", new Vector3(cx, 0.74f, cz),
                   new Vector3(0.95f, 0.09f, 0.95f), yawDeg, "stone", "ringCurb", 0.4f, 0.4f, collider: false);
        ctx.Cylinder("chess_table_leg", "prop", new Vector3(cx, 0.36f, cz), 0.16f, 0.72f, "stone", 8, collider: false);
        ctx.AddBoxCollider("chess_table", "prop", new Vector3(cx, 0.40f, cz),
                           new Vector3(0.95f, 0.80f, 0.95f), yawDeg);
        foreach (float sd in new[] { -1f, 1f })
        {
            var sp = Off(0, sd * 0.85f);
            ctx.Cylinder("chess_stool", "prop", new Vector3(sp.x, 0.24f, sp.z), 0.21f, 0.48f, "stone", 8);
        }
        ctx.AoDisc(cx, cz, 1.3f);
    }

    // Pergola （凉棚）: 4 posts (capsule colliders), beams + slats
    // overhead with 2.55m underside clearance, bench inside.
    static void Pergola(Ctx ctx, float cx, float cz, float yawDeg)
    {
        float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
        Vector3 Off(float lx, float ly, float lz) =>
            new Vector3(cx + lx * cs + lz * sn, ly, cz - lx * sn + lz * cs);
        foreach (float lx in new[] { -2.0f, 2.0f })
            foreach (float lz in new[] { -1.4f, 1.4f })
            {
                var p = Off(lx, 1.35f, lz);
                ctx.Cylinder("pergola_post", "prop", p, 0.09f, 2.7f, "trunk", 6);
            }
        foreach (float lz in new[] { -1.4f, 1.4f })
        {
            var bc = Off(0, 2.62f, lz);
            ctx.RotBox("pergola_beam", "sign", bc, new Vector3(4.6f, 0.14f, 0.12f),
                       yawDeg, "trunk", "trunk", 0.3f, 0.3f, collider: false);
        }
        for (int i = 0; i < 6; i++)
        {
            var sc2 = Off(-2.1f + i * 0.84f, 2.76f, 0);
            ctx.RotBox("pergola_slat", "sign", sc2, new Vector3(0.14f, 0.08f, 3.4f),
                       yawDeg, "trunk", "trunk", 0.3f, 0.3f, collider: false);
        }
        ctx.AddOverhead("pergola_top", new Vector3(cx, 2.69f, cz), new Vector3(4.6f, 0.28f, 3.4f));
        Bench(ctx, cx, cz, yawDeg);
        ctx.AoDisc(cx, cz, 2.6f);
    }

    // ---------------- stage-3 enterable venue shell ----------------
    // Hollow replacement for the old solid venue Box: 0.4m walls (N/E/W
    // full, S split around a centred door opening with lintel above),
    // roof slab whose top is flush with the old shell top (walkable,
    // layer 12 via kind "venue"), interior lining quads 1cm inside the
    // wall inner faces, ceiling underside quad, floor visual 8mm over
    // the y=0 physics slab (no extra floor collider: ground slab is
    // the physics floor, threshold stays flush). Exterior faces keep
    // the wallNight/wallBill texture with u/v offsets so the south
    // facade texture stays continuous across the door split.
    // Colliders (all ctx-registered, visual == collision): wall_n,
    // wall_e, wall_w, wall_s_l, wall_s_r, door_lintel, roof = 7.
    // The door corridor (x in cx+-doorW/2, y<doorH, through the south
    // wall) contains NO collider and NO visual quad.
    static void VenueShell(Ctx ctx, string name, float cx, float cz, float w, float h, float d,
                           string wallMat, string inMat, string ceilMat, string floorMat,
                           float uScale, float vScale, float doorW, float doorH)
    {
        const float T = 0.4f; // wall thickness
        float segW = (w - doorW) / 2f;
        float southZ = cz - d / 2f + T / 2f;
        // north / east / west full walls (E/W inset between N/S so no
        // coplanar corner faces z-fight on the facade)
        ctx.Box(name + "_wall_n", "venue", new Vector3(cx, h / 2f, cz + d / 2f - T / 2f),
                new Vector3(w, h, T), wallMat, wallMat, uScale, vScale);
        ctx.Box(name + "_wall_e", "venue", new Vector3(cx + w / 2f - T / 2f, h / 2f, cz),
                new Vector3(T, h, d - 2f * T), wallMat, wallMat, uScale, vScale, uOff: T * uScale);
        ctx.Box(name + "_wall_w", "venue", new Vector3(cx - w / 2f + T / 2f, h / 2f, cz),
                new Vector3(T, h, d - 2f * T), wallMat, wallMat, uScale, vScale, uOff: T * uScale);
        // south wall: two segments + lintel over the door opening
        ctx.Box(name + "_wall_s_l", "venue", new Vector3(cx - doorW / 2f - segW / 2f, h / 2f, southZ),
                new Vector3(segW, h, T), wallMat, wallMat, uScale, vScale);
        ctx.Box(name + "_wall_s_r", "venue", new Vector3(cx + doorW / 2f + segW / 2f, h / 2f, southZ),
                new Vector3(segW, h, T), wallMat, wallMat, uScale, vScale, uOff: (segW + doorW) * uScale);
        ctx.Box(name + "_door_lintel", "venue",
                new Vector3(cx, doorH + (h - doorH) / 2f, southZ),
                new Vector3(doorW, h - doorH, T), wallMat, wallMat, uScale, vScale,
                uOff: segW * uScale, vOff: doorH * vScale);
        // roof slab: top flush with old shell top (cornice still caps
        // it), underside at h-0.3, inset 2cm so its side band never
        // z-fights the wall faces; collider == visual, landable.
        ctx.Box(name + "_roof", "venue", new Vector3(cx, h - 0.15f, cz),
                new Vector3(w - 0.04f, 0.3f, d - 0.04f), ceilMat, "roof", 0.1f, 0.1f);
        // interior lining (visual only, 1cm proud of inner wall faces;
        // the wall colliders behind them are the collision)
        float inH = h - 0.3f, inCy = inH / 2f;
        ctx.WallQuad(new Vector3(cx, inCy, cz + d / 2f - T - 0.01f), w - 2f * T, inH, 0f, inMat);
        ctx.WallQuad(new Vector3(cx + w / 2f - T - 0.01f, inCy, cz), d - 2f * T, inH, 270f, inMat);
        ctx.WallQuad(new Vector3(cx - w / 2f + T + 0.01f, inCy, cz), d - 2f * T, inH, 90f, inMat);
        foreach (float s in new[] { -1f, 1f })
            ctx.WallQuad(new Vector3(cx + s * (doorW / 2f + (segW - T) / 2f), inCy, cz - d / 2f + T + 0.01f),
                         segW - T, inH, 180f, inMat);
        ctx.WallQuad(new Vector3(cx, doorH + (inH - doorH) / 2f, cz - d / 2f + T + 0.01f),
                     doorW, inH - doorH, 180f, inMat);
        // door jamb reveals (lining colour, not facade texture)
        ctx.WallQuad(new Vector3(cx - doorW / 2f + 0.01f, doorH / 2f, southZ), T, doorH, 90f, inMat);
        ctx.WallQuad(new Vector3(cx + doorW / 2f - 0.01f, doorH / 2f, southZ), T, doorH, 270f, inMat);
        // ceiling underside (downward quad just below roof slab) + floor
        float ix = w / 2f - T, iz = d / 2f - T, ceilY = h - 0.31f;
        ctx.B(ceilMat).Quad(
            new Vector3(cx - ix, ceilY, cz - iz), new Vector3(cx + ix, ceilY, cz - iz),
            new Vector3(cx + ix, ceilY, cz + iz), new Vector3(cx - ix, ceilY, cz + iz),
            new Vector2(0f, 0f), new Vector2(w / 4f, 0f),
            new Vector2(w / 4f, d / 4f), new Vector2(0f, d / 4f));
        ctx.B(floorMat).FlatQuad(cx, cz, w - 2f * T, d - 2f * T, 0.008f, 0.25f);
    }

    // ---------------- venue entrances (south-facing, frontZ = facade plane) ----------------
    // Big real-character sign board + blade sign + portal + glass doors +
    // canopy on columns + carpet/path + posters + planters. Sign/canopy are
    // overhead (underside >= 3.0m, audited); columns/planters collide (Prop).
    // openDoor (stage-3 enterable venues): no glass quad across the
    // opening; instead the two door leaves stand open flat against the
    // interior south wall flanking the doorway, each a thin glass box
    // WITH its own registered collider (visual == collision) and the
    // door texture (matching half) on its room-facing side. Portal
    // pillars sit at cx+-3.3 (inner edge 2.975) and canopy columns at
    // cx+-4.7, both clear of the doorW<=3.6 corridor.
    static void VenueEntrance(Ctx ctx, float cx, float frontZ, string signMat, string bladeMat,
                              string doorMat, string posterMat, float signW, float signY, string carpetMat,
                              bool openDoor = false, float doorW = 3.6f, float doorH = 2.6f)
    {
        // sign backing + face
        ctx.Box("venue_sign_back", "sign", new Vector3(cx, signY, frontZ - 0.28f),
                new Vector3(signW, 2.1f, 0.5f), "darkMetal", "darkMetal", 0.1f, 0.1f, collider: false);
        ctx.WallQuad(new Vector3(cx, signY, frontZ - 0.545f), signW - 0.2f, 1.95f, 0f, signMat);
        ctx.AddOverhead("venue_sign", new Vector3(cx, signY, frontZ - 0.28f), new Vector3(signW, 2.1f, 0.5f));
        // blade sign perpendicular at left end
        float bx = cx - signW / 2 - 0.4f;
        ctx.Box("venue_blade_back", "sign", new Vector3(bx, signY - 0.9f, frontZ - 0.85f),
                new Vector3(0.22f, 2.9f, 1.5f), "darkMetal", "darkMetal", 0.1f, 0.1f, collider: false);
        ctx.WallQuad(new Vector3(bx - 0.12f, signY - 0.9f, frontZ - 0.85f), 1.4f, 2.8f, 270f, bladeMat);
        ctx.WallQuad(new Vector3(bx + 0.12f, signY - 0.9f, frontZ - 0.85f), 1.4f, 2.8f, 90f, bladeMat);
        ctx.AddOverhead("venue_blade", new Vector3(bx, signY - 0.9f, frontZ - 0.85f), new Vector3(0.22f, 2.9f, 1.5f));
        // portal pillars + lintel
        foreach (float s in new[] { -1f, 1f })
            ctx.Box("venue_pillar", "prop", new Vector3(cx + s * 3.3f, 1.8f, frontZ - 0.35f),
                    new Vector3(0.65f, 3.6f, 0.7f), "stone", "stone", 0.3f, 0.3f);
        ctx.Box("venue_lintel", "sign", new Vector3(cx, 3.75f, frontZ - 0.35f),
                new Vector3(7.3f, 0.5f, 0.7f), "stone", "stone", 0.3f, 0.3f, collider: false);
        ctx.AddOverhead("venue_lintel", new Vector3(cx, 3.75f, frontZ - 0.35f), new Vector3(7.3f, 0.5f, 0.7f));
        if (!openDoor)
        {
            // glass double doors (texture: interior glow, handles, 欢迎光临)
            ctx.WallQuad(new Vector3(cx, 1.65f, frontZ - 0.06f), 5.8f, 3.3f, 0f, doorMat);
        }
        else
        {
            // open leaves flat on the interior south wall (lining plane
            // frontZ+0.41; leaf box centre frontZ+0.45, 6cm thick, so
            // its room face is frontZ+0.48, texture quad 1cm proud).
            // Leaf x-range starts 4cm outside the door edge: the door
            // corridor itself stays completely empty.
            float leafW = doorW / 2f;
            foreach (float s in new[] { -1f, 1f })
            {
                float leafCx = cx + s * (doorW / 2f + leafW / 2f + 0.04f);
                ctx.Box("venue_door_leaf_open", "prop",
                        new Vector3(leafCx, doorH / 2f, frontZ + 0.45f),
                        new Vector3(leafW, doorH, 0.06f), "glass", "glass", 0.1f, 0.1f);
                float u0 = s < 0f ? 0f : 0.5f, u1 = u0 + 0.5f;
                float v1 = doorH / 3.3f; // keep the old door texture scale
                float qz = frontZ + 0.49f;
                ctx.B(doorMat).Quad(
                    new Vector3(leafCx - leafW / 2f, 0f, qz), new Vector3(leafCx + leafW / 2f, 0f, qz),
                    new Vector3(leafCx + leafW / 2f, doorH, qz), new Vector3(leafCx - leafW / 2f, doorH, qz),
                    new Vector2(u0, 0f), new Vector2(u1, 0f),
                    new Vector2(u1, v1), new Vector2(u0, v1));
            }
        }
        // canopy slab on two columns (underside 3.42m)
        ctx.Box("venue_canopy", "sign", new Vector3(cx, 3.55f, frontZ - 1.9f),
                new Vector3(10.5f, 0.26f, 3.8f), "darkMetal", "darkMetal", 0.1f, 0.1f, collider: false);
        ctx.AddOverhead("venue_canopy", new Vector3(cx, 3.55f, frontZ - 1.9f), new Vector3(10.5f, 0.26f, 3.8f));
        foreach (float s in new[] { -1f, 1f })
            ctx.Cylinder("venue_canopy_col", "prop", new Vector3(cx + s * 4.7f, 1.71f, frontZ - 3.4f),
                         0.13f, 3.42f, "pole", 8);
        // carpet / path flush quad
        if (carpetMat == "carpet") ctx.B("carpet").FlatQuad01(cx, frontZ - 5.2f, 4.2f, 10.4f, 0.0055f);
        else if (carpetMat != null) ctx.B(carpetMat).FlatQuad(cx, frontZ - 5.2f, 4.2f, 10.4f, YPlaza, 1f / 6f);
        // posters flanking door + wall lamps
        foreach (float s in new[] { -1f, 1f })
        {
            ctx.Box("venue_poster_frame", "prop", new Vector3(cx + s * 5.6f, 1.55f, frontZ - 0.14f),
                    new Vector3(1.35f, 2.0f, 0.16f), "darkMetal", "darkMetal", 0.2f, 0.2f);
            ctx.WallQuad(new Vector3(cx + s * 5.6f, 1.55f, frontZ - 0.235f), 1.2f, 1.85f, 0f, posterMat);
            ctx.Box("venue_wall_lamp", "sign", new Vector3(cx + s * 4.35f, 3.05f, frontZ - 0.22f),
                    new Vector3(0.32f, 0.42f, 0.3f), "lampHead", "lampHead", 0.2f, 0.2f, collider: false);
            ctx.AddOverhead("venue_wall_lamp", new Vector3(cx + s * 4.35f, 3.05f, frontZ - 0.22f), new Vector3(0.32f, 0.42f, 0.3f));
            // planter + hedge ball
            ctx.Box("venue_planter", "prop", new Vector3(cx + s * 6.8f, 0.35f, frontZ - 2.2f),
                    new Vector3(1.7f, 0.7f, 1.1f), "stone", "flowers", 0.3f, 0.3f);
            Shrub(ctx, cx + s * 6.8f - 0.38f, frontZ - 2.2f, 0.5f, 0.62f);
            Shrub(ctx, cx + s * 6.8f + 0.38f, frontZ - 2.2f, 0.44f, 0.62f);
            ctx.AoAround(cx + s * 6.8f, frontZ - 2.2f, 1.7f, 1.1f, 0.5f);
        }
        Bin(ctx, cx - 8.6f, frontZ - 3.2f);
        Bin(ctx, cx + 8.6f, frontZ - 3.2f);
    }

    // Venue side walls (rework3): AC units, drainpipes, side door +
    // small sign + wall lamp on both flanks; never a blank dark wall.
    static void VenueSide(Ctx ctx, float cx, float czC, float halfW, float depth, string sideSignMat)
    {
        foreach (float sd in new[] { -1f, 1f })
        {
            float wx = cx + sd * halfW;
            float faceYaw = sd > 0 ? 90f : 270f;
            for (int i = 0; i < 3; i++)
            {
                float az = czC - depth / 2 + 5f + i * (depth - 10f) / 2f;
                ctx.Box("venue_side_ac", "prop", new Vector3(wx + sd * 0.28f, 2.7f, az),
                        new Vector3(0.55f, 0.85f, 1.05f), "stone", "stone", 0.3f, 0.3f);
                ctx.WallQuad(new Vector3(wx + sd * 0.57f, 2.7f, az), 0.95f, 0.75f, faceYaw, "acunit");
            }
            foreach (float pz in new[] { czC - depth / 2 + 0.8f, czC + depth / 2 - 0.8f })
            {
                ctx.Tube(new Vector3(wx + sd * 0.16f, 0f, pz), new Vector3(wx + sd * 0.16f, 6.4f, pz),
                         0.075f, 0.075f, "pole", 6);
                ctx.AddCapsuleCollider("venue_drainpipe", "prop",
                    new Vector3(wx + sd * 0.16f, 3.2f, pz), 0.10f, 6.4f);
            }
            float dz = czC + depth * 0.18f;
            ctx.WallQuad(new Vector3(wx + sd * 0.06f, 1.15f, dz), 1.15f, 2.3f, faceYaw, "doorMod");
            ctx.Box("venue_side_step", "prop", new Vector3(wx + sd * 0.45f, 0.09f, dz),
                    new Vector3(0.9f, 0.18f, 1.5f), "stone", "stone", 0.3f, 0.3f);
            ctx.WallQuad(new Vector3(wx + sd * 0.10f, 3.05f, dz), 2.3f, 1.15f, faceYaw, sideSignMat);
            ctx.AddOverhead("venue_side_sign", new Vector3(wx + sd * 0.10f, 3.05f, dz), new Vector3(0.2f, 1.15f, 2.3f));
            ctx.Box("venue_side_lamp", "sign", new Vector3(wx + sd * 0.22f, 3.9f, dz),
                    new Vector3(0.3f, 0.4f, 0.3f), "lampHead", "lampHead", 0.2f, 0.2f, collider: false);
            ctx.AddOverhead("venue_side_lamp", new Vector3(wx + sd * 0.22f, 3.9f, dz), new Vector3(0.3f, 0.4f, 0.3f));
            AcGround(ctx, wx + sd * 1.1f, czC - depth * 0.28f, faceYaw);
        }
    }

    static void QueuePosts(Ctx ctx, float cx, float frontZ)
    {
        // nightclub queue: posts + sagging rope both sides of carpet.
        // Stage-3 check: ropes at cx+-2.6 (collider inner edge 2.55)
        // leave a 5.1m clear channel in front of the 3.6m door
        // (0.75m margin per side) - door approach is NOT blocked.
        foreach (float s in new[] { -1f, 1f })
        {
            Vector3 prev = Vector3.zero;
            for (int i = 0; i < 4; i++)
            {
                float px = cx + s * 2.6f, pz = frontZ - 2.5f - i * 2.4f;
                ctx.Cylinder("queue_post", "prop", new Vector3(px, 0.48f, pz), 0.05f, 0.96f, "pole", 6);
                ctx.Blob(new Vector3(px, 1.0f, pz), 0.09f, "pole", HashSeed(px, pz), 6, 3);
                var top = new Vector3(px, 0.92f, pz);
                if (i > 0)
                {
                    var mid = (prev + top) / 2 + Vector3.down * 0.16f;
                    ctx.Tube(prev, mid, 0.035f, 0.035f, "carpet", 5);
                    ctx.Tube(mid, top, 0.035f, 0.035f, "carpet", 5);
                }
                prev = top;
            }
            // rope line is a real barrier: one thin box per side
            ctx.AddBoxCollider("queue_rope", "prop",
                new Vector3(cx + s * 2.6f, 0.55f, frontZ - 2.5f - 3.6f),
                new Vector3(0.10f, 1.1f, 7.2f));
        }
    }

    // Courtyard dressing shared by mixed/venue blocks: hedges, flower bed,
    // bins, AC units, benches - kills the empty grey courtyard.
    static void CourtyardDress(Ctx ctx, float cx, float cz, System.Random rng)
    {
        // paving pattern cross + quadrant tint (rework3 courtyard fill)
        ctx.B("plazaAlt").FlatQuad(cx, cz, 54, 40, YPlaza, 1f / 6f);
        ctx.B("ringCurb").FlatQuad(cx, cz, 54, 3.2f, YDecal, 0.25f);
        ctx.B("ringCurb").FlatQuad(cx, cz, 3.2f, 40, YDecal, 0.25f);
        PlazaLamp(ctx, cx - 16, cz + 12);
        PlazaLamp(ctx, cx + 16, cz - 12);
        Shrub(ctx, cx - 12, cz - 12, 0.9f);
        Shrub(ctx, cx + 12, cz + 12, 0.85f);
        Hedge(ctx, cx - 34, cz - 8, 26, 1.0f);
        Hedge(ctx, cx + 36, cz + 10, 1.0f, 24);
        FlowerBed(ctx, cx + 18, cz - 16, 12, 3.2f);
        FlowerBed(ctx, cx - 20, cz + 18, 10, 3.0f);
        Bench(ctx, cx - 6, cz + 4, 0f);
        Bench(ctx, cx + 8, cz - 4, 180f);
        Bin(ctx, cx - 48, cz - 20);
        Bin(ctx, cx + 48, cz + 20);
        AcGround(ctx, cx - 44, cz + 26, 0f);
        AcGround(ctx, cx + 44, cz - 26, 180f);
        BikeRack(ctx, cx + 26, cz + 24, 0f);
        BikeRack(ctx, cx + 20, cz - 26, 0f);
        Bench(ctx, cx + 20, cz - 29, 0f);
        FlowerBed(ctx, cx - 26, cz + 28, 9, 2.8f);
        Shrub(ctx, cx - 33, cz + 28, 0.85f);
        Shrub(ctx, cx - 19, cz + 28, 0.7f);
        Tree(ctx, cx - 14, cz - 26, 0.95f);
        Tree(ctx, cx + 30, cz + 8, 0.9f);
        // stage4: chess table in the SW courtyard quadrant
        ChessTable(ctx, cx - 24, cz - 20, 0f);
        Bin(ctx, cx - 21, cz - 16);
    }

    static void BuildBlock(Ctx ctx, int col, int row)
    {
        float cx = BlockCenters[col], cz = BlockCenters[row];
        string kind = BlockKind(col, row);
        ctx.chunk = $"q{col / 3}_{row / 3}"; // 2x2 chunks of 3x3 blocks: draw calls vs culling
        string groundMat = kind == "park" ? "grass" : kind == "plaza" ? "plazaBlock" : "courtyard";
        ctx.B(groundMat).FlatQuad(cx, cz, BlockNet, BlockNet, YBlock, kind == "park" ? 0.08f : 1f / 6f);
        var rng = new System.Random(1000 + col * 17 + row * 131);
        ctx.rng = rng;

        switch (kind)
        {
            case "plaza":
            {
                ctx.B("plaza").FlatQuad(cx, cz, 96, 96, YPlaza, 1f / 6f);
                // rework3 paving pattern: alt-tone quadrants + border
                // bands + diagonal paths so the square is not one empty
                // tile field (visual only, flush, offset-graded)
                ctx.B("plazaAlt").FlatQuad(cx - 24, cz + 24, 44, 44, YPlaza, 1f / 6f);
                ctx.B("plazaAlt").FlatQuad(cx + 23, cz - 16, 38, 38, YPlaza, 1f / 6f);
                foreach (float sd in new[] { -1f, 1f })
                {
                    ctx.B("ringStone").FlatQuad(cx + sd * 46.5f, cz, 3f, 96, YDecal, 0.25f);
                    ctx.B("ringStone").FlatQuad(cx, cz + sd * 46.5f, 96, 3f, YDecal, 0.25f);
                }
                ctx.B("diagPath").FlatQuad01(cx, cz, 3.4f, 88f, YDecal, 45f);
                ctx.B("diagPath").FlatQuad01(cx, cz, 3.4f, 88f, YDecal, -45f);
                ctx.B("asphalt").FlatQuad(cx, cz - 43, 96, 14, YRoad, 0.125f);
                // paving medallion: concentric rings (segment quads, flush)
                for (int ring = 0; ring < 3; ring++)
                {
                    float rr = 9f + ring * 4.5f;
                    string rm = ring % 2 == 0 ? "ringCurb" : "ringStone";
                    for (int i = 0; i < 36; i++)
                    {
                        float a0 = i * Mathf.PI * 2 / 36, a1 = (i + 1) * Mathf.PI * 2 / 36;
                        ctx.B(rm).Quad(
                            new Vector3(cx + Mathf.Cos(a0) * (rr - 0.35f), YDecal, cz + Mathf.Sin(a0) * (rr - 0.35f)),
                            new Vector3(cx + Mathf.Cos(a1) * (rr - 0.35f), YDecal, cz + Mathf.Sin(a1) * (rr - 0.35f)),
                            new Vector3(cx + Mathf.Cos(a1) * (rr + 0.35f), YDecal, cz + Mathf.Sin(a1) * (rr + 0.35f)),
                            new Vector3(cx + Mathf.Cos(a0) * (rr + 0.35f), YDecal, cz + Mathf.Sin(a0) * (rr + 0.35f)),
                            new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1));
                    }
                }
                // fountain (rework3): stone rim with cap ring, dark
                // reflective water, ribbon jets that widen and break up
                // into spray (streak alpha texture), foam at landings.
                float fx = cx - 28, fz = cz + 18;
                for (int i = 0; i < 16; i++)
                {
                    float a = i * Mathf.PI * 2 / 16;
                    ctx.RotBox("plaza_fountain_rim", "prop",
                        new Vector3(fx + Mathf.Cos(a) * 6.6f, 0.42f, fz + Mathf.Sin(a) * 6.6f),
                        new Vector3(2.68f, 0.84f, 0.85f), -a * Mathf.Rad2Deg + 90f, "stone", "ringCurb", 0.15f, 0.3f);
                    ctx.RotBox("plaza_fountain_cap", "prop",
                        new Vector3(fx + Mathf.Cos(a) * 6.6f, 0.90f, fz + Mathf.Sin(a) * 6.6f),
                        new Vector3(2.72f, 0.12f, 1.02f), -a * Mathf.Rad2Deg + 90f, "ringCurb", "ringCurb",
                        0.15f, 0.3f, collider: false);
                }
                ctx.Cylinder("plaza_fountain_basin", "prop", new Vector3(fx, 0.28f, fz), 6.35f, 0.56f, "stone", 28, collider: false);
                ctx.Cylinder("plaza_fountain_wetband", "prop", new Vector3(fx, 0.66f, fz), 6.18f, 0.22f, "darkMetal", 28, collider: false);
                ctx.Cylinder("plaza_fountain_water", "prop", new Vector3(fx, 0.70f, fz), 6.05f, 0.06f, "water", 32, collider: false);
                ctx.Cylinder("plaza_fountain_pillar", "prop", new Vector3(fx, 1.45f, fz), 0.40f, 2.3f, "ringCurb", 12);
                ctx.Cylinder("plaza_fountain_pillarbase", "prop", new Vector3(fx, 0.95f, fz), 0.72f, 0.5f, "stone", 12, collider: false, rTop: 0.5f);
                ctx.Cylinder("plaza_fountain_bowl", "prop", new Vector3(fx, 2.68f, fz), 1.30f, 0.30f, "ringCurb", 20, collider: false, rTop: 1.62f);
                ctx.Cylinder("plaza_fountain_bowlwater", "prop", new Vector3(fx, 2.84f, fz), 1.50f, 0.05f, "water", 20, collider: false);
                // centre jet: spray cone (open, streak alpha) + foam crown
                ctx.Cylinder("plaza_fountain_jet", "prop", new Vector3(fx, 3.55f, fz), 0.34f, 1.45f, "waterJet", 10, collider: false, rTop: 0.10f);
                ctx.Blob(new Vector3(fx, 4.32f, fz), 0.30f, "foam", 7, 8, 3, 0.75f);
                ctx.B("foam").FlatQuad01(fx, fz, 3.4f, 3.4f, 0.735f);
                for (int i = 0; i < 8; i++)
                {
                    float a = i * Mathf.PI / 4 + 0.39f;
                    var dir = new Vector3(Mathf.Cos(a), 0, Mathf.Sin(a));
                    var side = new Vector3(-Mathf.Sin(a), 0, Mathf.Cos(a));
                    // parabola samples; ribbon widens as it falls (spray)
                    var pts = new Vector3[6]; var wids = new float[6];
                    for (int k = 0; k < 6; k++)
                    {
                        float t = k / 5f;
                        float rr = 1.45f + t * 3.95f;
                        float yy = 2.95f + Mathf.Sin(t * Mathf.PI) * 0.85f - t * t * 2.2f;
                        pts[k] = new Vector3(fx, yy, fz) + dir * rr;
                        wids[k] = 0.07f + t * t * 0.42f;
                    }
                    var jm = ctx.B("waterJet");
                    for (int k = 0; k < 5; k++)
                    {
                        float v0 = k / 5f, v1 = (k + 1) / 5f;
                        // vertical ribbon (seen from side) + horizontal ribbon (seen from above)
                        jm.Quad(pts[k] - side * wids[k], pts[k] + side * wids[k],
                                pts[k + 1] + side * wids[k + 1], pts[k + 1] - side * wids[k + 1],
                                new Vector2(0, 1 - v0), new Vector2(1, 1 - v0),
                                new Vector2(1, 1 - v1), new Vector2(0, 1 - v1));
                        jm.Quad(pts[k] - Vector3.up * wids[k] * 0.7f, pts[k] + Vector3.up * wids[k] * 0.7f,
                                pts[k + 1] + Vector3.up * wids[k + 1] * 0.7f, pts[k + 1] - Vector3.up * wids[k + 1] * 0.7f,
                                new Vector2(0, 1 - v0), new Vector2(1, 1 - v0),
                                new Vector2(1, 1 - v1), new Vector2(0, 1 - v1));
                    }
                    ctx.B("foam").FlatQuad01(pts[5].x, pts[5].z, 1.7f, 1.7f, 0.74f);
                }
                ctx.AoDisc(fx, fz, 8.6f);
                foreach (var s in CarSlots) ParkingBays(ctx, s.x, s.z, 1, true);
                ParkingBays(ctx, ParkedSlot.x, ParkedSlot.z, 1, true); // parked M4 bay
                for (int i = -1; i <= 1; i += 2)
                    for (int j = -1; j <= 1; j += 2)
                    {
                        float px = cx + i * 42, pz = cz + j * 42;
                        ctx.Box("plaza_planter", "prop", new Vector3(px, 0.4f, pz), new Vector3(10, 0.8f, 10), "stone", "soil", 0.15f, 0.3f);
                        ShrubRow(ctx, px, pz - 3.1f, 8.6f, 2.2f, 0.5f, "leafB", true, 0.72f);
                        ShrubRow(ctx, px, pz + 3.1f, 8.6f, 2.2f, 0.5f, "hedge", true, 0.72f);
                        Shrub(ctx, px - 3.4f, pz, 0.95f, 0.72f);
                        Shrub(ctx, px + 3.4f, pz, 0.85f, 0.72f);
                        ctx.AoAround(px, pz, 10, 10, 0.8f);
                        Tree(ctx, px, pz, 1.15f);
                    }
                for (int i = 0; i < 6; i++) Bench(ctx, cx - 30 + i * 12, cz - 18, 180f);
                for (int i = 0; i < 4; i++) Bench(ctx, cx - 24 + i * 16, cz + 34, 0f);
                FlowerBed(ctx, cx + 30, cz + 18, 16, 3.4f);
                FlowerBed(ctx, cx + 30, cz - 30, 16, 3.4f);
                Hedge(ctx, cx - 52, cz, 1.0f, 60);
                Hedge(ctx, cx + 52, cz, 1.0f, 60);
                for (int i = 0; i < 3; i++)
                {
                    float px = cx + 34, pz = cz - 24 + i * 16;
                    ctx.Cylinder("plaza_flagpole", "prop", new Vector3(px, 5f, pz), 0.09f, 10f, "pole", 6);
                    ctx.Blob(new Vector3(px, 10.08f, pz), 0.14f, "yellow", HashSeed(px, pz), 8, 3, 1f);
                    // draped flag: 6 hanging strips with wave + droop
                    var fm = ctx.B("flag");
                    for (int k2 = 0; k2 < 6; k2++)
                    {
                        float u0 = k2 / 6f, u1 = (k2 + 1) / 6f;
                        float x0 = px + u0 * 2.7f, x1 = px + u1 * 2.7f;
                        float z0 = pz + Mathf.Sin(u0 * 5.2f + i) * 0.22f * u0;
                        float z1 = pz + Mathf.Sin(u1 * 5.2f + i) * 0.22f * u1;
                        float yt0 = 9.92f - u0 * u0 * 0.55f, yt1 = 9.92f - u1 * u1 * 0.55f;
                        float yb0 = yt0 - 1.55f + Mathf.Sin(u0 * 6.0f + i * 2f) * 0.10f;
                        float yb1 = yt1 - 1.55f + Mathf.Sin(u1 * 6.0f + i * 2f) * 0.10f;
                        fm.Quad(new Vector3(x0, yb0, z0), new Vector3(x1, yb1, z1),
                                new Vector3(x1, yt1, z1), new Vector3(x0, yt0, z0),
                                new Vector2(u0, 0), new Vector2(u1, 0), new Vector2(u1, 1), new Vector2(u0, 1));
                    }
                    ctx.AddOverhead("plaza_flag", new Vector3(px + 1.35f, 9.0f, pz), new Vector3(2.7f, 1.8f, 0.5f));
                }
                for (int i = 0; i < 9; i++) Bollard(ctx, cx - 44 + i * 11, cz - 51);
                // plaza fill (frame rework #4): tree rows, seat groups,
                // info board, parked cars flanking the fleet bays
                for (int i = 0; i < 5; i++)
                {
                    Tree(ctx, cx - 40, cz - 26 + i * 15, 1.05f);
                    Tree(ctx, cx + 40, cz - 26 + i * 15, 1.05f);
                }
                InfoBoard(ctx, cx + 10, cz - 12, 270f);
                InfoBoard(ctx, cx - 18, cz + 30, 180f);
                for (int i = 0; i < 2; i++)
                {
                    Bench(ctx, cx + 2 + i * 24, cz + 24, 180f);
                    FlowerBed(ctx, cx + 2 + i * 24, cz + 27.5f, 7, 2.2f);
                }
                foreach (var sp in new[] { new Vector2(cx - 26, cz + 30), new Vector2(cx + 28, cz + 32),
                                           new Vector2(cx - 28, cz - 32), new Vector2(cx + 26, cz - 34) })
                    Stall(ctx, sp.x, sp.y, HashSeed(sp.x, sp.y) % 2 == 0 ? 0f : 180f);
                BikeRack(ctx, cx - 46, cz - 43, 90f);
                Bench(ctx, cx + 43, cz - 43, 180f);
                FlowerBed(ctx, cx + 45, cz - 14, 3.0f, 9);
                Bin(ctx, cx - 14, cz + 8); Bin(ctx, cx + 14, cz - 24); Bin(ctx, cx + 44, cz + 44);
                // rework3 centre fill: seat ring around the medallion,
                // quadrant flowerbeds, plaza lamps (EW spawn corridor
                // z=cz+-3 kept clear for the passage probe)
                foreach (float ang in new[] { 45f, 135f, 225f, 315f })
                {
                    float bx = cx + Mathf.Cos(ang * Mathf.Deg2Rad) * 15.5f;
                    float bz = cz + Mathf.Sin(ang * Mathf.Deg2Rad) * 15.5f;
                    Bench(ctx, bx, bz, -ang + 90f);
                }
                FlowerBed(ctx, cx - 18, cz + 34, 11, 3.2f);
                FlowerBed(ctx, cx + 20, cz - 20, 11, 3.2f);
                FlowerBed(ctx, cx + 20, cz + 20, 3.2f, 11);
                FlowerBed(ctx, cx - 20, cz - 20, 3.2f, 11);
                PlazaLamp(ctx, cx - 30, cz + 30); PlazaLamp(ctx, cx + 30, cz + 30);
                PlazaLamp(ctx, cx - 30, cz - 30); PlazaLamp(ctx, cx + 30, cz - 30);
                PlazaLamp(ctx, cx, cz + 36); PlazaLamp(ctx, cx, cz - 36);
                Bench(ctx, cx - 34, cz + 12, 90f); Bench(ctx, cx + 34, cz - 12, 270f);
                Shrub(ctx, cx - 13, cz + 13, 0.9f); Shrub(ctx, cx + 13, cz - 13, 0.9f);
                Shrub(ctx, cx + 13, cz + 13, 0.8f); Shrub(ctx, cx - 13, cz - 13, 0.8f);
                BikeRack(ctx, cx - 52, cz - 34, 90f);
                // stage4 plaza fill: sculpture east of the medallion,
                // chess tables, pergola NW, extra bike rack + bins.
                // EW spawn corridor z=cz+-3 and the south parking row
                // stay clear; all footprints checked against the
                // fountain/planters/stalls/trees above.
                Sculpture(ctx, cx + 24, cz - 6, 30f);
                ChessTable(ctx, cx - 16, cz - 7, 0f);
                ChessTable(ctx, cx + 16, cz + 8, 90f);
                Pergola(ctx, cx - 33, cz + 24, 0f);
                BikeRack(ctx, cx + 46, cz + 18, 90f);
                Bin(ctx, cx - 24, cz + 6); Bin(ctx, cx + 44, cz - 24);
                Building(ctx, "plaza_shops", cx, cz + 56, 84, 16, 2, false, true);
                break;
            }
            case "billiard":
            {
                // hall 30x6x20 centre (50,95), entrance south face z=85.
                // Stage-3: hollow shell, door opening 3.0w x 2.6h centred
                // x=50 in the south wall (interior x[35.4,64.6] z[85.4,104.6],
                // ceiling underside y=5.7, roof top y=6 walkable).
                VenueShell(ctx, "billiard", cx - 25, cz + 20, 30f, 6f, 20f,
                           "wallBill", "poolWallIn", "poolCeil", "poolFloor",
                           1f / 12f, 1f / 6f, 3.0f, 2.6f);
                ctx.Box("billiard_cornice", "sign", new Vector3(cx - 25, 6.18f, cz + 20), new Vector3(30.8f, 0.36f, 20.8f),
                        "stone", "stone", 0.1f, 0.1f, collider: false);
                ctx.AddOverhead("venue_cornice", new Vector3(cx - 25, 6.18f, cz + 20), new Vector3(30.8f, 0.36f, 20.8f));
                ctx.AoAround(cx - 25, cz + 20, 30, 20);
                VenueEntrance(ctx, cx - 25, cz + 10, "signBill", "bladeBill", "doorBill", "posterPool", 19f, 4.95f, "courtyard",
                              openDoor: true, doorW: 3.0f, doorH: 2.6f);
                VenueSide(ctx, cx - 25, cz + 20, 15f, 20f, "sidesignBill");
                // green awning over entrance windows
                ctx.B("asphalt").FlatQuad(cx - 25, cz - 2, 46, 13, YRoad, 0.125f);
                ParkingBays(ctx, cx - 25, cz - 2, 10, true);
                Hedge(ctx, cx - 25, cz - 10.5f, 40, 1.0f);
                FlowerBed(ctx, cx - 48, cz - 2, 2.8f, 10);
                BikeRack(ctx, cx - 6, cz - 2, 90f);
                Fence(ctx, cx - 52, cz - 14, cx - 52, cz + 34);
                BikeRack(ctx, cx - 44, cz + 4, 90f);
                Tree(ctx, cx - 48, cz + 44, 1.0f);
                Tree(ctx, cx - 4, cz + 44, 0.95f);
                Building(ctx, "billiard_block_shops", cx + 32, cz + 30, 44, 18, 4, false, true);
                Building(ctx, "billiard_block_res", cx + 25, cz - 35, 56, 20, 8, false, true);
                Building(ctx, "billiard_block_res2", cx - 35, cz - 42, 40, 18, 6, false, true);
                Bin(ctx, cx + 52, cz - 14); FlowerBed(ctx, cx + 48, cz + 2, 3.2f, 14);
                ChessTable(ctx, cx + 48, cz + 14, 0f); // stage4
                break;
            }
            case "landmark":
            {
                Building(ctx, "landmark_podium", cx, cz, 62, 62, 0, false, true);
                ctx.Box("landmark_tower", "building", new Vector3(cx, 4.2f + 57f, cz), new Vector3(30, 114, 30),
                        "office", "roof", 1f / 12f, 1f / 12f);
                ctx.Box("landmark_crown", "building", new Vector3(cx, 4.2f + 114f + 2.5f, cz), new Vector3(22, 5, 22),
                        "accent", "roof", 0.1f, 0.1f);
                ctx.Cylinder("landmark_spire", "building", new Vector3(cx, 4.2f + 119f + 7f, cz), 1.6f, 14f, "pole", 8, rTop: 0.15f);
                // podium entrance portal south
                foreach (float s in new[] { -1f, 1f })
                    ctx.Box("landmark_pillar", "prop", new Vector3(cx + s * 3.4f, 2.1f, cz - 31.4f),
                            new Vector3(0.7f, 4.2f, 0.8f), "stone", "stone", 0.3f, 0.3f);
                ctx.WallQuad(new Vector3(cx, 1.9f, cz - 31.06f), 6.0f, 3.8f, 0f, "doorBill");
                ctx.B("plaza").FlatQuad(cx, cz - 40, 18, 18, YPlaza, 1f / 6f);
                Hedge(ctx, cx - 24, cz - 38, 20, 1.0f);
                Hedge(ctx, cx + 24, cz - 38, 20, 1.0f);
                FlowerBed(ctx, cx - 40, cz + 20, 3.2f, 18);
                FlowerBed(ctx, cx + 40, cz + 20, 3.2f, 18);
                Tree(ctx, cx - 44, cz - 44, 1.1f);
                Tree(ctx, cx + 44, cz - 44, 1.1f);
                Bin(ctx, cx - 8, cz - 36); Bin(ctx, cx + 8, cz - 36);
                Building(ctx, "landmark_side", cx - 48, cz - 40, 28, 18, 5, false, true);
                ctx.B("asphalt").FlatQuad(cx + 42, cz - 45, 30, 12, YRoad, 0.125f);
                ParkingBays(ctx, cx + 42, cz - 45, 8, true);
                FlowerBed(ctx, cx + 30, cz - 45, 2.6f, 10);
                BikeRack(ctx, cx + 54, cz - 45, 90f);
                ChessTable(ctx, cx - 14, cz - 46, 0f); // stage4 forecourt
                break;
            }
            case "nightclub":
            {
                // shell 40x8x30 centre (225,-350), entrance south face z=-365.
                // Stage-3: hollow shell, door opening 3.6w x 2.6h centred
                // x=225 in the south wall (interior x[205.4,244.6]
                // z[-364.6,-335.4], ceiling underside y=7.7, roof top y=8).
                VenueShell(ctx, "nightclub", cx, cz + 25, 40f, 8f, 30f,
                           "wallNight", "clubWallIn", "clubCeil", "clubFloor",
                           1f / 12f, 1f / 8f, 3.6f, 2.6f);
                ctx.Box("nightclub_cornice", "sign", new Vector3(cx, 8.18f, cz + 25), new Vector3(40.8f, 0.36f, 30.8f),
                        "darkMetal", "darkMetal", 0.1f, 0.1f, collider: false);
                ctx.AddOverhead("venue_cornice", new Vector3(cx, 8.18f, cz + 25), new Vector3(40.8f, 0.36f, 30.8f));
                ctx.AoAround(cx, cz + 25, 40, 30);
                VenueEntrance(ctx, cx, cz + 10, "signNight", "bladeNight", "doorNight", "posterClub", 25f, 6.55f, "carpet",
                              openDoor: true, doorW: 3.6f, doorH: 2.6f);
                VenueSide(ctx, cx, cz + 25, 20f, 30f, "sidesignNight");
                QueuePosts(ctx, cx, cz + 10);
                // neon strips on facade (emissive, overhead)
                ctx.Box("neon_strip", "sign", new Vector3(cx, 4.62f, cz + 9.88f), new Vector3(38, 0.14f, 0.1f),
                        "neonPink", "neonPink", 0.1f, 0.1f, collider: false);
                ctx.Box("neon_strip2", "sign", new Vector3(cx, 4.38f, cz + 9.88f), new Vector3(38, 0.14f, 0.1f),
                        "neonCyan", "neonCyan", 0.1f, 0.1f, collider: false);
                ctx.AddOverhead("neon_strips", new Vector3(cx, 4.5f, cz + 9.88f), new Vector3(38, 0.4f, 0.1f));
                ctx.B("asphalt").FlatQuad(cx, cz - 8, 64, 13, YRoad, 0.125f);
                ParkingBays(ctx, cx, cz - 8, 14, true);
                FlowerBed(ctx, cx - 30, cz - 8, 2.8f, 10);
                FlowerBed(ctx, cx + 30, cz - 8, 2.8f, 10);
                BikeRack(ctx, cx + 18, cz - 8, 90f);
                BikeRack(ctx, cx - 22, cz - 8, 90f); // stage4, west end of lot
                Hedge(ctx, cx - 26, cz - 16, 1.0f, 22);
                Hedge(ctx, cx + 26, cz - 16, 1.0f, 22);
                // pedestrian path south through the gap between res buildings to the road
                ctx.B("plaza").FlatQuad(cx, cz - 32, 6, 36, YPlaza, 1f / 6f);
                for (int i = 0; i < 4; i++) { Bollard(ctx, cx - 3.6f, cz - 20 - i * 9); Bollard(ctx, cx + 3.6f, cz - 20 - i * 9); }
                Lamp(ctx, cx - 18, cz - 4, 0f, -1f);
                Lamp(ctx, cx + 18, cz - 4, 0f, -1f);
                Tree(ctx, cx - 24, cz + 2, 0.95f);
                Tree(ctx, cx + 24, cz + 2, 0.95f);
                Building(ctx, "nightclub_block_res", cx - 38, cz - 42, 44, 18, 7, false, true);
                Building(ctx, "nightclub_block_res2", cx + 38, cz - 42, 44, 18, 9, false, true);
                break;
            }
            case "modshop":
            {
                // shell 38x7x26 centre (-395,-345), entrance south face z=-358
                ctx.Box("modshop_shell", "venue", new Vector3(cx - 20, 3.5f, cz + 30), new Vector3(38, 7, 26),
                        "wallMod", "roof", 1f / 12f, 1f / 7f);
                ctx.Box("modshop_cornice", "sign", new Vector3(cx - 20, 7.18f, cz + 30), new Vector3(38.8f, 0.36f, 26.8f),
                        "stone", "stone", 0.1f, 0.1f, collider: false);
                ctx.AddOverhead("venue_cornice", new Vector3(cx - 20, 7.18f, cz + 30), new Vector3(38.8f, 0.36f, 26.8f));
                ctx.AoAround(cx - 20, cz + 30, 38, 26);
                VenueEntrance(ctx, cx - 20, cz + 17, "signMod", "bladeMod", "doorMod", "posterMod", 21f, 5.75f, "courtyard");
                VenueSide(ctx, cx - 20, cz + 30, 19f, 26f, "sidesignMod");
                // two roller-shutter bays flanking the office entrance
                foreach (float s in new[] { -1f, 1f })
                {
                    float sx = cx - 20 + s * 12.5f;
                    ctx.Box("modshop_shutter_frame", "prop", new Vector3(sx, 2.25f, cz + 16.85f),
                            new Vector3(6.2f, 4.5f, 0.35f), "darkMetal", "darkMetal", 0.2f, 0.2f);
                    if (s < 0)
                    {
                        // half-open shutter: rolled top half, lit interior below
                        // interior in FRONT of the frame box face (was
                        // hidden behind it: black hole in player_04)
                        ctx.WallQuad(new Vector3(sx, 1.55f, cz + 16.60f), 5.8f, 3.1f, 0f, "garageIn");
                        ctx.WallQuad(new Vector3(sx, 3.72f, cz + 16.52f), 5.8f, 1.35f, 0f, "shutter");
                        ctx.Tube(new Vector3(sx - 2.9f, 3.02f, cz + 16.48f),
                                 new Vector3(sx + 2.9f, 3.02f, cz + 16.48f), 0.17f, 0.17f, "darkMetal", 8);
                        ctx.Box("garage_light_strip", "sign", new Vector3(sx, 2.98f, cz + 16.42f),
                                new Vector3(5.2f, 0.10f, 0.08f), "lampHead", "lampHead", 0.2f, 0.2f, collider: false);
                        ctx.AoDisc(sx, cz + 14.6f, 2.6f);
                    }
                    else ctx.WallQuad(new Vector3(sx, 2.2f, cz + 16.60f), 5.8f, 4.3f, 0f, "shutter");
                }
                // tyre stacks, cones, drums, tool cabinet
                foreach (var tp in new[] { new Vector2(cx - 36, cz + 12), new Vector2(cx - 4, cz + 12) })
                {
                    for (int i = 0; i < 3; i++)
                        ctx.Cylinder("tyre_stack", "prop", new Vector3(tp.x, 0.14f + i * 0.27f, tp.y),
                                     0.37f, 0.26f, "tyre", 12, collider: false);
                    ctx.AddCapsuleCollider("tyre_stack_col", "prop", new Vector3(tp.x, 0.42f, tp.y), 0.37f, 0.84f);
                    ctx.AoDisc(tp.x, tp.y, 0.7f);
                }
                Cone(ctx, cx - 30, cz + 8); Cone(ctx, cx - 10, cz + 8); Cone(ctx, cx - 20, cz + 4);
                foreach (float s in new[] { -1f, 1f })
                {
                    ctx.Cylinder("oil_drum", "prop", new Vector3(cx - 20 + s * 17.5f, 0.45f, cz + 14),
                                 0.3f, 0.9f, s < 0 ? "awningB" : "cone", 10);
                    ctx.AoDisc(cx - 20 + s * 17.5f, cz + 14, 0.55f);
                }
                ctx.Box("tool_cabinet", "prop", new Vector3(cx - 1.5f, 0.8f, cz + 15.5f),
                        new Vector3(1.6f, 1.6f, 0.7f), "cone", "darkMetal", 0.3f, 0.3f);
                ctx.B("asphalt").FlatQuad(cx - 20, cz + 2, 56, 13, YRoad, 0.125f);
                ParkingBays(ctx, cx - 20, cz + 2, 12, true);
                FlowerBed(ctx, cx - 44, cz + 2, 2.8f, 10);
                BikeRack(ctx, cx - 6, cz + 2, 90f);
                Fence(ctx, cx - 52, cz - 6, cx + 14, cz - 6);
                Hedge(ctx, cx + 22, cz + 8, 1.0f, 26);
                AcGround(ctx, cx - 40.5f, cz + 30, 270f);
                Building(ctx, "modshop_block_res", cx + 38, cz + 35, 40, 18, 6, false, true);
                Building(ctx, "modshop_block_res2", cx, cz - 42, 80, 20, 8, false, true);
                Bin(ctx, cx + 52, cz - 20);
                ChessTable(ctx, cx + 30, cz + 8, 0f); // stage4 rest corner
                break;
            }
            case "gasstation":
            {
                // rework3: thick fascia canopy with signage + lit
                // underside, clad columns, pump islands with detailed
                // pumps (screen/grades/hose/nozzle), bollards.
                ctx.B("asphalt").FlatQuad(cx - 25, cz + 25, 46, 36, YRoad, 0.125f);
                for (int i = -1; i <= 1; i += 2)
                    for (int j = -1; j <= 1; j += 2)
                    {
                        float colx = cx - 25 + i * 13, colz = cz + 25 + j * 8;
                        ctx.Box("gas_column", "prop", new Vector3(colx, 2.6f, colz),
                                new Vector3(0.72f, 5.2f, 0.72f), "white", "white", 0.3f, 0.3f);
                        ctx.Box("gas_column_band", "prop", new Vector3(colx, 1.15f, colz),
                                new Vector3(0.78f, 0.85f, 0.78f), "cone", "cone", 0.3f, 0.3f, collider: false);
                        ctx.AoDisc(colx, colz, 1.0f);
                    }
                ctx.Box("gas_canopy_roof", "sign", new Vector3(cx - 25, 5.85f, cz + 25), new Vector3(35, 0.35f, 25),
                        "roof", "roof", 0.05f, 0.05f, collider: false);
                ctx.Box("gas_canopy_fascia", "sign", new Vector3(cx - 25, 5.32f, cz + 25), new Vector3(35, 0.85f, 25),
                        "gasfascia", "roof", 1f / 35f, 1f / 0.85f, collider: false, xMat: "cone");
                ctx.Box("gas_canopy_underlight", "sign", new Vector3(cx - 25, 4.86f, cz + 25), new Vector3(33, 0.10f, 23),
                        "lampHead", "lampHead", 0.1f, 0.1f, collider: false);
                ctx.AddOverhead("gas_canopy", new Vector3(cx - 25, 5.45f, cz + 25), new Vector3(35, 1.25f, 25));
                for (int i = 0; i < 4; i++)
                {
                    float px = cx - 38 + i * 9;
                    // raised island + pump with printed front/back
                    ctx.Box("gas_island", "prop", new Vector3(px, 0.09f, cz + 25),
                            new Vector3(3.4f, 0.18f, 1.7f), "stone", "stone", 0.25f, 0.25f);
                    ctx.Box("gas_pump", "prop", new Vector3(px, 0.95f, cz + 25), new Vector3(1.05f, 1.55f, 0.62f),
                            "gaspump", "cone", 1f / 1.05f, 1f / 1.55f, xMat: "white");
                    ctx.Box("gas_pump_top", "prop", new Vector3(px, 1.78f, cz + 25),
                            new Vector3(1.15f, 0.12f, 0.72f), "cone", "cone", 0.3f, 0.3f, collider: false);
                    foreach (float sd in new[] { -1f, 1f })
                    {
                        ctx.Tube(new Vector3(px + sd * 0.53f, 1.45f, cz + 25),
                                 new Vector3(px + sd * 0.78f, 0.95f, cz + 25.15f), 0.035f, 0.035f, "tyre", 5);
                        ctx.Tube(new Vector3(px + sd * 0.78f, 0.95f, cz + 25.15f),
                                 new Vector3(px + sd * 0.62f, 1.30f, cz + 25.1f), 0.035f, 0.03f, "tyre", 5);
                        ctx.Box("gas_nozzle", "prop", new Vector3(px + sd * 0.62f, 1.38f, cz + 25.1f),
                                new Vector3(0.10f, 0.30f, 0.14f), "darkMetal", "darkMetal", 0.2f, 0.2f, collider: false);
                        Bollard(ctx, px + sd * 1.85f, cz + 25 - 0.95f);
                        Bollard(ctx, px + sd * 1.85f, cz + 25 + 0.95f);
                    }
                    ctx.AoAround(px, cz + 25, 3.4f, 1.7f, 0.6f);
                }
                // price totem
                ctx.Cylinder("gas_totem_pole", "prop", new Vector3(cx - 52, 2.2f, cz + 6), 0.16f, 4.4f, "pole", 8);
                ctx.Box("gas_totem_back", "sign", new Vector3(cx - 52, 5.3f, cz + 6), new Vector3(4.6f, 1.9f, 0.3f),
                        "darkMetal", "darkMetal", 0.1f, 0.1f, collider: false);
                ctx.WallQuad(new Vector3(cx - 52, 5.3f, cz + 5.83f), 4.4f, 1.75f, 0f, "signGas");
                ctx.WallQuad(new Vector3(cx - 52, 5.3f, cz + 6.17f), 4.4f, 1.75f, 180f, "signGas");
                ctx.AddOverhead("gas_totem", new Vector3(cx - 52, 5.3f, cz + 6), new Vector3(4.6f, 1.9f, 0.3f));
                Cone(ctx, cx - 44, cz + 12); Cone(ctx, cx - 6, cz + 12);
                Bench(ctx, cx - 29.5f, cz + 12, 180f);
                Bin(ctx, cx - 48, cz + 16);
                Hedge(ctx, cx - 25, cz + 44, 40, 1.0f);
                FlowerBed(ctx, cx - 25, cz + 6, 18, 2.6f);
                Building(ctx, "gas_kiosk", cx + 30, cz + 38, 30, 16, 1, false, true);
                Building(ctx, "gas_block_res", cx, cz - 42, 84, 20, 9, false, true);
                Bin(ctx, cx + 52, cz + 14); FlowerBed(ctx, cx + 48, cz - 16, 3.2f, 14);
                break;
            }
            case "park":
            {
                // lake (rework3): dark reflective water disc over a dark
                // basin, rim stones, reeds + lily pads. Water offset -4
                // beats the grass -2 offset that buried it at grazing.
                ctx.Cylinder("park_lake_basin", "prop", new Vector3(cx, 0.002f, cz + 5), 30.6f, 0.012f, "darkMetal", 36, collider: false);
                ctx.Cylinder("park_lake_water", "prop", new Vector3(cx, 0.008f, cz + 5), 30f, 0.016f, "water", 36, collider: false);
                // shore shrubs OUTSIDE the rim on grass (rework4: at
                // r=29.2 they floated on the water surface); skip the
                // north/south path mouths
                for (int i = 0; i < 14; i++)
                {
                    float a = i * Mathf.PI * 2 / 14 + 0.22f;
                    if (Mathf.Abs(Mathf.Cos(a)) < 0.22f) continue;
                    float rx2 = cx + Mathf.Cos(a) * 33.2f, rz2 = cz + 5 + Mathf.Sin(a) * 33.2f;
                    LeafCluster(ctx, new Vector3(rx2, 0.5f, rz2), 0.85f, HashSeed(rx2, rz2), 4, 0.62f, 0.55f);
                }
                var lrng = new System.Random(HashSeed(cx, cz));
                for (int i = 0; i < 22; i++)
                {
                    float a = (float)lrng.NextDouble() * Mathf.PI * 2f;
                    float rr = 6f + (float)lrng.NextDouble() * 21f;
                    ctx.Cylinder("lily_pad", "prop",
                        new Vector3(cx + Mathf.Cos(a) * rr, 0.02f, cz + 5 + Mathf.Sin(a) * rr),
                        0.45f + (float)lrng.NextDouble() * 0.5f, 0.025f, "leafB", 8, collider: false);
                }
                // rim is a CLOSED ring (rework4: the north/south path
                // gaps read as missing stones and let walkers into the
                // lake; paths now end at the rim)
                for (int i = 0; i < 40; i++)
                {
                    float a = i * Mathf.PI * 2 / 40;
                    ctx.RotBox("park_lake_rim", "prop",
                        new Vector3(cx + Mathf.Cos(a) * 31f, 0.3f, cz + 5 + Mathf.Sin(a) * 31f),
                        new Vector3(4.95f, 0.6f, 1.2f), -a * Mathf.Rad2Deg + 90f, "stone", "stone", 0.12f, 0.3f); // 4.95 > chord 4.87: no slits between segments
                }
                // paths stop at the rim (old path quad crossed the lake)
                ctx.B("plaza").FlatQuad(cx, cz - 46, 6, 38, YPlaza, 1f / 6f);
                ctx.B("plaza").FlatQuad(cx, cz + 51, 6, 28, YPlaza, 1f / 6f);
                ctx.B("plaza").FlatQuad(cx, cz - 45, BlockNet, 5, YPlaza, 1f / 6f);
                ctx.B("plaza").FlatQuad(cx, cz + 52, BlockNet, 5, YPlaza, 1f / 6f);
                for (int i = 0; i < 26; i++)
                {
                    float tx = cx - 58 + (float)rng.NextDouble() * 116;
                    float tz = cz - 58 + (float)rng.NextDouble() * 116;
                    if (Vector2.Distance(new Vector2(tx, tz), new Vector2(cx, cz + 5)) < 36) continue;
                    if (Mathf.Abs(tx - cx) < 5) continue;
                    Tree(ctx, tx, tz, 0.9f + (float)rng.NextDouble() * 0.5f);
                }
                // benches on the east shore arc facing the lake (rework4: the
                // old x=cx+6 row put two benches IN the water)
                foreach (float ba in new[] { -60f, -30f, 0f, 30f, 60f })
                {
                    float br = ba * Mathf.Deg2Rad;
                    Bench(ctx, cx + Mathf.Cos(br) * 34.5f, cz + 5 + Mathf.Sin(br) * 34.5f, 90f - ba);
                }
                FlowerBed(ctx, cx - 44, cz - 44, 16, 3.4f);
                FlowerBed(ctx, cx + 44, cz + 48, 16, 3.4f);
                Hedge(ctx, cx - 58, cz + 20, 1.0f, 40);
                Bin(ctx, cx + 5, cz - 30); Bin(ctx, cx - 5, cz + 30);
                // pavilion: columns + cone roof (roof overhead, columns collide)
                float pvx = cx + 44, pvz = cz - 44;
                for (int i = 0; i < 6; i++)
                {
                    float a = i * Mathf.PI / 3;
                    ctx.Cylinder("pavilion_col", "prop",
                        new Vector3(pvx + Mathf.Cos(a) * 3.4f, 1.5f, pvz + Mathf.Sin(a) * 3.4f), 0.14f, 3.0f, "stone", 8);
                }
                ctx.Cylinder("pavilion_roof", "sign", new Vector3(pvx, 3.7f, pvz), 4.6f, 1.4f, "pavilionRoof", 12, collider: false, rTop: 0.4f);
                ctx.Blob(new Vector3(pvx, 4.55f, pvz), 0.28f, "yellow", 3, 8, 3, 1f);
                ctx.AddOverhead("pavilion_roof", new Vector3(pvx, 3.7f, pvz), new Vector3(9.2f, 1.4f, 9.2f));
                Bench(ctx, pvx, pvz, 0f);
                ctx.B("plaza").FlatQuad(pvx, pvz, 10, 10, YPlaza, 1f / 6f);
                // stage4: pergola on the west lawn, chess south of
                // the pavilion (yaw differs between the two parks)
                Pergola(ctx, cx - 44, cz + 34, cx > 0 ? 90f : 0f);
                ChessTable(ctx, cx + 44, cz - 54, 0f);
                break;
            }
            case "shopstreet":
            {
                float e = BlockNet / 2 - 9;
                Building(ctx, $"shop_{col}_{row}_n", cx, cz + e, 112, 18, 2, false, true);
                Building(ctx, $"shop_{col}_{row}_s", cx, cz - e, 112, 18, 1, false, true);
                Building(ctx, $"shop_{col}_{row}_w", cx - e, cz, 18, 76, 2, false, true);
                Building(ctx, $"shop_{col}_{row}_e", cx + e, cz, 18, 76, 1, false, true);
                // segmented striped awnings, sloped, front underside 2.72m (overhead)
                string[] awnMats = { "awningA", "awningB", "awningC", "awningD" };
                int awn0 = (col * 3 + row) % 4;
                for (int i = 0; i < 9; i++)
                {
                    float ax = cx - 48 + i * 12;
                    if (i % 4 != 3) Awning(ctx, ax, cz + e + 9, 11.4f, 1f, awnMats[(awn0 + i) % 4]);
                    if ((i + 2) % 4 != 3) Awning(ctx, ax, cz - e - 9, 11.4f, -1f, awnMats[(awn0 + i + 2) % 4]);
                }
                ctx.B("asphalt").FlatQuad(cx, cz, 64, 13, YRoad, 0.125f);
                ParkingBays(ctx, cx, cz, 16, true);
                // landscaped islands in the parking strip (bays stay empty)
                FlowerBed(ctx, cx - 21, cz, 2.6f, 9);
                FlowerBed(ctx, cx + 21, cz, 2.6f, 9);
                BikeRack(ctx, cx, cz, 0f);
                Hedge(ctx, cx, cz + 14, 56, 1.0f);
                Hedge(ctx, cx, cz - 14, 56, 1.0f);
                FlowerBed(ctx, cx - 40, cz + 22, 14, 3.2f);
                FlowerBed(ctx, cx + 40, cz - 22, 14, 3.2f);
                Bin(ctx, cx - 54, cz + 12); Bin(ctx, cx + 54, cz - 12);
                AcGround(ctx, cx - 30, cz + e - 10.2f, 0f);
                AcGround(ctx, cx + 30, cz - e + 10.2f, 180f);
                BikeRack(ctx, cx + 44, cz + 12, 0f);
                // stage4: market stalls occupying the two ends of
                // the parking strip (bays/islands stay clear)
                Stall(ctx, cx - 28, cz, 0f);
                Stall(ctx, cx + 28, cz, 180f);
                Tree(ctx, cx - 44, cz - 22, 0.9f);
                Tree(ctx, cx + 44, cz + 22, 0.9f);
                break;
            }
            default: // mixed residential/office perimeter + dressed courtyard
            {
                int variant = rng.Next(3);
                float e = BlockNet / 2 - 12;
                if (variant == 0)
                {
                    Building(ctx, $"b{col}_{row}_n1", cx - 30, cz + e, 52, 22, 5 + rng.Next(7), rng.Next(4) == 0, true);
                    Building(ctx, $"b{col}_{row}_n2", cx + 32, cz + e, 48, 22, 4 + rng.Next(6), false, true);
                    Building(ctx, $"b{col}_{row}_s1", cx, cz - e, 92, 22, 6 + rng.Next(7), rng.Next(4) == 0, true);
                    Building(ctx, $"b{col}_{row}_w", cx - e - 2, cz, 20, 62, 5 + rng.Next(5), false, true);
                    Building(ctx, $"b{col}_{row}_e", cx + e + 2, cz - 6, 20, 50, 4 + rng.Next(8), false, true);
                }
                else if (variant == 1)
                {
                    Building(ctx, $"b{col}_{row}_t1", cx - 32, cz + 30, 44, 30, 9 + rng.Next(6), rng.Next(3) == 0, true);
                    Building(ctx, $"b{col}_{row}_t2", cx + 34, cz - 28, 40, 28, 7 + rng.Next(7), false, true);
                    Building(ctx, $"b{col}_{row}_low", cx + 30, cz + 48, 52, 18, 2, false, true);
                    Building(ctx, $"b{col}_{row}_low2", cx - 38, cz - 48, 44, 18, 3, false, true);
                    ctx.B("asphalt").FlatQuad(cx - 5, cz - 5, 46, 13, YRoad, 0.125f);
                    ParkingBays(ctx, cx - 5, cz - 5, 12, true);
                    FlowerBed(ctx, cx - 26, cz - 5, 2.6f, 10);
                    BikeRack(ctx, cx + 14, cz - 5, 90f);
                    Fence(ctx, cx - 30, cz - 13, cx + 20, cz - 13);
                    Stall(ctx, cx + 24, cz - 5, 180f, "trunk"); // stage4, east of the lot
                }
                else
                {
                    Building(ctx, $"b{col}_{row}_n", cx, cz + e, 104, 20, 4 + rng.Next(5), false, true);
                    Building(ctx, $"b{col}_{row}_s", cx, cz - e, 104, 20, 5 + rng.Next(6), rng.Next(4) == 0, true);
                    Building(ctx, $"b{col}_{row}_mid", cx, cz, 56, 34, 8 + rng.Next(6), rng.Next(3) == 0, false);
                }
                for (int i = 0; i < 5; i++)
                {
                    float tx = cx - 45 + (float)rng.NextDouble() * 90;
                    float tz = cz - 30 + (float)rng.NextDouble() * 60;
                    Tree(ctx, tx, tz, 0.85f);
                }
                if (variant == 2)
                {
                    // gap between mid tower and south row
                    Hedge(ctx, cx - 30, cz - 30, 30, 1.0f);
                    FlowerBed(ctx, cx + 26, cz - 30, 16, 3.2f);
                    Bench(ctx, cx, cz - 26, 180f);
                    Bin(ctx, cx - 52, cz - 30); Bin(ctx, cx + 52, cz - 30);
                    BikeRack(ctx, cx + 44, cz + 30, 0f);
                    // stage4: pergola + chess in the north gap
                    // between mid tower and north row
                    Pergola(ctx, cx + 2, cz + 30, 0f);
                    ChessTable(ctx, cx - 24, cz + 30, 90f);
                }
                else CourtyardDress(ctx, cx, cz, rng);
                break;
            }
        }
    }

    // Sloped striped awning: wall edge y=3.15, front edge y=2.72, depth 2.4.
    // dir=+1 extends toward +z, dir=-1 toward -z. Overhead, no collider.
    static void Awning(Ctx ctx, float cx, float wallZ, float w, float dir, string mat)
    {
        var mb = ctx.B(mat);
        float zF = wallZ + dir * 2.4f;
        var a = new Vector3(cx - w / 2, 3.15f, wallZ); var b = new Vector3(cx + w / 2, 3.15f, wallZ);
        var c2 = new Vector3(cx + w / 2, 2.72f, zF); var d2 = new Vector3(cx - w / 2, 2.72f, zF);
        if (dir > 0) mb.Quad(b, a, d2, c2, new Vector2(w / 3f, 1), new Vector2(0, 1), new Vector2(0, 0), new Vector2(w / 3f, 0));
        else mb.Quad(a, b, c2, d2, new Vector2(0, 1), new Vector2(w / 3f, 1), new Vector2(w / 3f, 0), new Vector2(0, 0));
        // front valance (faces outward)
        var e1 = new Vector3(cx - w / 2, 2.45f, zF); var e2 = new Vector3(cx + w / 2, 2.45f, zF);
        if (dir > 0) mb.Quad(d2, c2, e2, e1, new Vector2(0, 0.25f), new Vector2(w / 3f, 0.25f), new Vector2(w / 3f, 0), new Vector2(0, 0));
        else mb.Quad(c2, d2, e1, e2, new Vector2(w / 3f, 0.25f), new Vector2(0, 0.25f), new Vector2(0, 0), new Vector2(w / 3f, 0));
        ctx.AddOverhead("shop_awning", new Vector3(cx, 2.8f, wallZ + dir * 1.2f), new Vector3(w, 0.7f, 2.4f));
    }

    static void BuildStreetFurniture(Ctx ctx)
    {
        ctx.chunk = "street";
        // Sidewalk trees + lamps offset 8.6m (3m sidewalk: 7..10m from centreline)
        foreach (float rx in RoadLines)
        {
            for (float p = -437.5f; p <= 437.5f; p += 25f)
            {
                bool nearInter = false;
                foreach (float rz in RoadLines) if (Mathf.Abs(p - rz) < 14) nearInter = true;
                if (nearInter) continue;
                float side = ((int)((p + 437.5f) / 25f) % 2 == 0) ? 1f : -1f;
                Tree(ctx, rx + side * 8.6f, p, 0.95f);
                Tree(ctx, p, rx - side * 8.6f, 0.95f);
            }
            for (float p = -425f; p <= 425f; p += 50f)
            {
                bool nearInter = false;
                foreach (float rz in RoadLines) if (Mathf.Abs(p - rz) < 16) nearInter = true;
                if (nearInter) continue;
                Lamp(ctx, rx + 8.6f, p, -1f, 0f);
                Lamp(ctx, p, rx - 8.6f, 0f, 1f);
            }
        }
        // Corner lamps + street-name blades + traffic lights at every
        // intersection (frame rework #7: main junctions full 4-corner,
        // applied city-wide for consistency). NS approaches green, EW red.
        int ci = 0;
        foreach (float rx in RoadLines)
            foreach (float rz in RoadLines)
            {
                Lamp(ctx, rx + 8.6f, rz + 8.6f, -0.7f, -0.7f, blades: ci % 2 == 0);
                // four corners, heads facing the approach they control:
                // SE corner controls northbound (faces -z/south traffic),
                // NW controls southbound, SW eastbound, NE westbound.
                TrafficLight(ctx, rx + 8.9f, rz - 8.9f, 0f, true);
                TrafficLight(ctx, rx - 8.9f, rz + 8.9f, 180f, true);
                TrafficLight(ctx, rx - 8.9f, rz - 8.9f, 270f, false);
                TrafficLight(ctx, rx + 8.9f, rz + 8.9f, 90f, false);
                if (ci % 2 == 0)
                {
                    // blades are built by Lamp (they ride the breakaway pole)
                    float px = rx + 8.6f, pz = rz + 8.6f;
                    ctx.AddOverhead("street_blade", new Vector3(px, 3.25f, pz), new Vector3(3.2f, 1.3f, 3.2f));
                }
                if (ci % 3 == 0) Bin(ctx, rx - 9.6f, rz + 7.6f);
                ci++;
            }
        // Bus stops on a few sidewalk stretches (shelter against block edge,
        // passage kept on the road side)
        BusStop(ctx, -140.95f, -212f, 90f);
        BusStop(ctx, 159.05f, 88f, 90f);
        BusStop(ctx, -88f, 159.05f, 0f);
        BusStop(ctx, 262f, -140.95f, 0f);
        // stage4: plaza south sidewalk (road z=0, shelter back
        // against the block edge, passage line z=7.8 kept clear)
        // and plaza west sidewalk (road x=-150).
        BusStop(ctx, -30f, 9.05f, 0f);
        BusStop(ctx, -159.05f, 62f, 270f);
    }

    // yaw: facing direction of shelter opening (0 = opens -z... posts at back)
    static void BusStop(Ctx ctx, float cx, float cz, float yawDeg)
    {
        float cs = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sn = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
        Vector3 Off(float lx, float ly, float lz) => new Vector3(cx + lx * cs + lz * sn, ly, cz - lx * sn + lz * cs);
        foreach (float lx in new[] { -2.1f, 2.1f })
        {
            var p = Off(lx, 1.3f, 0.65f);
            ctx.Cylinder("bus_post", "prop", p, 0.07f, 2.6f, "pole", 7);
        }
        var roofC = Off(0, 2.68f, 0f);
        ctx.RotBox("bus_roof", "sign", roofC, new Vector3(5.0f, 0.14f, 1.9f), yawDeg, "darkMetal", "darkMetal", 0.1f, 0.1f, collider: false);
        ctx.AddOverhead("bus_roof", roofC, new Vector3(5.0f, 0.14f, 1.9f));
        var benchC = Off(-0.6f, 0, 0.45f);
        Bench(ctx, benchC.x, benchC.z, yawDeg);
        // ad panel at one end
        var adC = Off(2.35f, 1.15f, 0f);
        ctx.RotBox("bus_ad_box", "prop", adC, new Vector3(0.18f, 2.3f, 1.3f), yawDeg, "darkMetal", "darkMetal", 0.2f, 0.2f);
        var adF = Off(2.46f, 1.15f, 0f);
        ctx.WallQuad(adF, 1.2f, 2.1f, 90f - yawDeg, "busad");
        // glass back
        var glassC = Off(0, 1.35f, 0.72f);
        ctx.WallQuad(glassC, 4.4f, 2.1f, yawDeg, "glass");
        ctx.WallQuad(glassC, 4.4f, 2.1f, yawDeg + 180f, "glass");
        ctx.AddBoxCollider("bus_glass", "prop", glassC, new Vector3(4.4f, 2.1f, 0.08f), yawDeg);
    }
}
