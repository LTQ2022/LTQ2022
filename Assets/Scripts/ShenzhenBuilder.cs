using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

// =====================================================================
// 深城 / Shenzhen map, batch 1 (2026-12-12). Modern Shenzhen-like city:
// a Futian-style CBD on an 8-lane boulevard, an urban N-S expressway with
// a flyover over the boulevard (frontage roads at grade), a full
// cloverleaf where an E-W expressway passes OVER the N-S expressway
// (4 loops on decks + 4 outer ramps), low-rise house districts and a
// fenced lot reserved for the batch-2 race circuit.
//
// The layout is NOT hand-written here: Tools/shenzhen/gen_layout.py
// generates Resources/Shenzhen/sz_layout.txt (single source of truth,
// also used for the preview PNGs). This file only turns those records
// into meshes and colliders, so geometry and preview can never diverge.
//
// SCALE: true metres, worldScale 1 (the game's car: ~1.85 m wide,
// ~4.8 m long, ~1.45 m tall, wheelbase 2.87 m).
//   lane urban 3.50 | expressway lane 3.75, shoulder 3.0 out / 0.75 in
//   boulevard 2 x 4 lanes + 6 m median | secondary 2 x 2 lanes (14 m)
//   local street 7 m | frontage one-way 7.5 m | ramp lane 3.75 m
//   sidewalk 2.5-5 m | curb 0.15 m | lane line 0.15 m, dash 4/6 (6/9 exp)
//   crosswalk stripes 0.45 x 5 m | stop line 0.4 m
//   overpass deck top 7.3 m, deck depth 1.8 m -> clearance 5.5 m
//   ramp/flyover grade <= 5.8 % (smoothstep), loops <= 4.4 %
//   concrete deck parapet 1.10 m | jersey barrier 0.81 m | W-beam 0.75 m
//   shop ground floor 5.5 m (+4.5/floor) | office floor 3.9-4.2 m
//   residential floor 2.95 m | house floor 3.0 m | towers 100-400 m
//   (+ one 599 m landmark) | street lamp 10-12 m | signal mast 6.5 m
//
// LAYERS (GameMain masks): 11 CityGround = every drivable/walkable
// surface (ground slab, road decks incl. their skirts/soffits, raised
// sidewalk platforms) -- all registered as street colliders, so curbs
// mount and walls >0.3 m block; 12 CityBuilding = building slots and
// piers; 10 Prop = parapets, barriers, poles, trunks (block, never
// ground); 9 Foliage = canopies (visual only).
//
// BUILDING SLOTS: every building is a placeholder volume listed in
// ShenzhenBuilder.Slots (type/position/footprint/height) with its own
// GameObject "Slot_####_<type>" carrying the BoxCollider, so a later
// batch can swap placeholders for model prefabs slot by slot (disable
// the merged placeholder visuals and instantiate under slot.anchor).
// =====================================================================
public static class ShenzhenBuilder
{
    public const string MapId = "shenzhen";
    public const int LayerFoliage = 9;
    public const int LayerProp = 10;
    public const int LayerGround = 11;
    public const int LayerBuilding = 12;

    // Must match SPAWN_* in Tools/shenzhen/gen_layout.py.
    // Car: Shennan Blvd eastbound lane 2 (lanes z -3..-17), heading east.
    public static readonly Vector3 CarSpawn = new Vector3(-540f, 0f, -8.25f);
    public const float CarYawDeg = 90f;
    public static readonly Vector3 PlayerSpawn = new Vector3(-555f, 0f, -19.5f); // south sidewalk
    public const float PlayerSpawnYawDeg = 90f;
    public static readonly Vector3 ParkedSlot = new Vector3(-526f, 0f, -11.75f);  // lane 3, ahead

    const float ChunkSize = 400f;
    const float DetailChunkSize = 200f;
    const float DetailCull = 420f;
    const float MarkCull = 300f;
    const float PropCull = 280f;      // lamps/signal heads/shelters (real models, ~1.5k tris each)

    public enum SlotType { Highrise, Office, Shop, Residential, House }

    public class BuildingSlot
    {
        public int id;
        public SlotType type;
        public Vector3 basePos;     // centre of the footprint at its base (y = plot level)
        public Vector2 size;        // footprint width (local x) / depth (local z), metres
        public float yawDeg;
        public float height;        // metres above basePos
        public Transform anchor;    // GameObject holding the BoxCollider (swap prefabs here)
    }

    public static readonly List<BuildingSlot> Slots = new List<BuildingSlot>();

    public class BuildResult
    {
        public GameObject root;
        public List<int> groundColliderIds = new List<int>();
        public List<UnityEngine.Object> runtimeAssets = new List<UnityEngine.Object>();
        public int meshObjects, triangles, colliders, slots, decks, piers, markings, trees, lamps;
        public bool layoutMissing;
    }

    // ---------------------------------------------------------------- mesh accumulation
    // Render buckets = one material each (merged per chunk). Batch 2 (realistic look):
    // the flat vertex-colour buckets became PBR materials (Custom/SZSurface) and the
    // ground/buildings got their own photo-scanned materials; vertex colour is now a tint.
    enum Bucket
    {
        Asphalt, MarkWhite, MarkYellow, Concrete, Detail, Glass, Metal, Foliage, ColStreet, ColProp, ColStruct,
        Paving, Plaza, Tactile, Curb, Grass, Yard, Roof, Props, Emissive,
        FacT1, FacT2, FacT3, FacO1, FacO2, FacR1, FacR2, FacH, Store1, Store2, Shutter,
        FacM1, FacM2, FacM3, TwShaft, TwShaftFar
    }
    const int BucketCount = 36;

    class Acc
    {
        public readonly List<Vector3> v = new List<Vector3>();
        public readonly List<Vector3> n = new List<Vector3>();
        public readonly List<Vector2> uv = new List<Vector2>();
        public readonly List<Color32> c = new List<Color32>();
        public readonly List<int> t = new List<int>();
    }

    static Dictionary<long, Acc> s_acc;
    static BuildResult s_res;

    static bool IsDetail(Bucket b)
    {
        return b == Bucket.MarkWhite || b == Bucket.MarkYellow || b == Bucket.Detail || b == Bucket.Foliage || b == Bucket.Metal
            || b == Bucket.Props || b == Bucket.Emissive;
    }

    static Acc Get(Bucket b, Vector3 at)
    {
        // small-detail buckets use finer chunks so distance culling bites
        float cs = IsDetail(b) ? DetailChunkSize : ChunkSize;
        long lod = 0;
        if (s_lodType != 0)
        {
            // far-LOD stand-in of a model building: whole building in the LOD cell of its slot
            cs = LodCellSize(s_lodType); at = s_lodAt; lod = (long)s_lodType << 40;
        }
        int cx = Mathf.FloorToInt(at.x / cs), cz = Mathf.FloorToInt(at.z / cs);
        long key = ((((long)(cx + 1000)) << 24) ^ (((long)(cz + 1000)) << 8) ^ (long)b) | lod;
        Acc a;
        if (!s_acc.TryGetValue(key, out a)) { a = new Acc(); s_acc[key] = a; }
        return a;
    }

    // World-space box mapping in METRES; each material's mainTextureScale is
    // 1 / (real-world size of its texture tile), so texel density is physical
    // (asphalt 3 m, pavers 1.8 m, ...). Facades use explicit UVs (QuadUV).
    static Vector2 UvOf(Bucket b, Vector3 p, Vector3 nrm)
    {
        if (Mathf.Abs(nrm.y) > 0.7f) return new Vector2(p.x, p.z);
        // u runs toward the viewer's right (left-handed: facing +x -> right is +z)
        if (Mathf.Abs(nrm.x) > Mathf.Abs(nrm.z)) return new Vector2(nrm.x > 0f ? p.z : -p.z, p.y);
        return new Vector2(nrm.z > 0f ? -p.x : p.x, p.y);
    }

    // Quad with caller-supplied UVs (facades: floors/bays aligned to the texture).
    // Winding fixed toward 'facing' like Quad().
    static void QuadUV(Bucket b, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, Vector2 t0, Vector2 t1, Vector2 t2, Vector2 t3, Vector3 facing, Color32 col)
    {
        var nrm = Vector3.Cross(p1 - p0, p2 - p0);
        float len = nrm.magnitude;
        if (len < 1e-6f) return;
        nrm /= len;
        bool flip = Vector3.Dot(nrm, facing) < 0f;
        if (flip) nrm = -nrm;
        var a = Get(b, (p0 + p2) * 0.5f);
        int i = a.v.Count;
        a.v.Add(p0); a.v.Add(p1); a.v.Add(p2); a.v.Add(p3);
        for (int k = 0; k < 4; k++) { a.n.Add(nrm); a.c.Add(col); }
        a.uv.Add(t0); a.uv.Add(t1); a.uv.Add(t2); a.uv.Add(t3);
        if (!flip) { a.t.Add(i); a.t.Add(i + 1); a.t.Add(i + 2); a.t.Add(i); a.t.Add(i + 2); a.t.Add(i + 3); }
        else { a.t.Add(i); a.t.Add(i + 2); a.t.Add(i + 1); a.t.Add(i); a.t.Add(i + 3); a.t.Add(i + 2); }
    }

    // Triangle whose front face points toward 'facing' (winding fixed here,
    // so callers never have to reason about Unity's clockwise convention).
    static void Tri(Bucket b, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 facing, Color32 col)
    {
        var nrm = Vector3.Cross(p1 - p0, p2 - p0);
        float len = nrm.magnitude;
        if (len < 1e-5f) return;
        nrm /= len;
        if (Vector3.Dot(nrm, facing) < 0f) { var tmp = p1; p1 = p2; p2 = tmp; nrm = -nrm; }
        var a = Get(b, p0);
        int i = a.v.Count;
        a.v.Add(p0); a.v.Add(p1); a.v.Add(p2);
        a.n.Add(nrm); a.n.Add(nrm); a.n.Add(nrm);
        a.uv.Add(UvOf(b, p0, nrm)); a.uv.Add(UvOf(b, p1, nrm)); a.uv.Add(UvOf(b, p2, nrm));
        a.c.Add(col); a.c.Add(col); a.c.Add(col);
        a.t.Add(i); a.t.Add(i + 1); a.t.Add(i + 2);
    }

    // Quad as 4 shared vertices / 2 triangles (flat normal from the larger
    // half); degenerate halves fall back to a single triangle.
    static void Quad(Bucket b, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, Vector3 facing, Color32 col)
    {
        var n1 = Vector3.Cross(p1 - p0, p2 - p0);
        var n2 = Vector3.Cross(p2 - p0, p3 - p0);
        float l1 = n1.magnitude, l2 = n2.magnitude;
        if (l1 < 1e-5f || l2 < 1e-5f)
        {
            Tri(b, p0, p1, p2, facing, col);
            Tri(b, p0, p2, p3, facing, col);
            return;
        }
        var nrm = (l1 >= l2 ? n1 / l1 : n2 / l2);
        if (Vector3.Dot(n1, n2) < 0f)
        {
            // non-convex / folded quad: keep it as two independent triangles
            Tri(b, p0, p1, p2, facing, col);
            Tri(b, p0, p2, p3, facing, col);
            return;
        }
        bool flip = Vector3.Dot(nrm, facing) < 0f;
        if (flip) nrm = -nrm;
        var a = Get(b, p0);
        int i = a.v.Count;
        a.v.Add(p0); a.v.Add(p1); a.v.Add(p2); a.v.Add(p3);
        for (int k = 0; k < 4; k++) { a.n.Add(nrm); a.c.Add(col); }
        a.uv.Add(UvOf(b, p0, nrm)); a.uv.Add(UvOf(b, p1, nrm)); a.uv.Add(UvOf(b, p2, nrm)); a.uv.Add(UvOf(b, p3, nrm));
        if (!flip) { a.t.Add(i); a.t.Add(i + 1); a.t.Add(i + 2); a.t.Add(i); a.t.Add(i + 2); a.t.Add(i + 3); }
        else { a.t.Add(i); a.t.Add(i + 2); a.t.Add(i + 1); a.t.Add(i); a.t.Add(i + 3); a.t.Add(i + 2); }
    }

    // Quad + identical collider triangles in a collision bucket.
    static void QuadC(Bucket vis, Bucket col, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, Vector3 facing, Color32 c)
    {
        Quad(vis, p0, p1, p2, p3, facing, c);
        Quad(col, p0, p1, p2, p3, facing, c);
    }

    // Axis-free box: centre, half extents along right/up/fwd axes.
    static void Box(Bucket vis, Bucket col, Vector3 centre, Vector3 right, Vector3 fwd, float hx, float hy, float hz, Color32 c, bool bottom = false)
    {
        Vector3 up = Vector3.up;
        Vector3 R = right * hx, U = up * hy, F = fwd * hz;
        Vector3 c000 = centre - R - U - F, c100 = centre + R - U - F, c110 = centre + R + U - F, c010 = centre - R + U - F;
        Vector3 c001 = centre - R - U + F, c101 = centre + R - U + F, c111 = centre + R + U + F, c011 = centre - R + U + F;
        FaceBox(vis, col, c010, c110, c111, c011, up, c);          // top
        FaceBox(vis, col, c000, c100, c110, c010, -fwd, c);        // front (-F)
        FaceBox(vis, col, c001, c101, c111, c011, fwd, c);         // back
        FaceBox(vis, col, c000, c001, c011, c010, -right, c);      // left
        FaceBox(vis, col, c100, c101, c111, c110, right, c);       // right
        if (bottom) FaceBox(vis, col, c000, c100, c101, c001, -up, c);
    }

    static void FaceBox(Bucket vis, Bucket col, Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 facing, Color32 cc)
    {
        Quad(vis, a, b, c, d, facing, cc);
        if ((int)col >= 0 && col != vis) Quad(col, a, b, c, d, facing, cc);
    }

    static Bucket NoCol { get { return (Bucket)(-1); } }

    // Collision-only box (no visual).
    static void ColBox(Bucket col, Vector3 centre, Vector3 right, Vector3 fwd, float hx, float hy, float hz)
    {
        Vector3 up = Vector3.up;
        Vector3 R = right * hx, U = up * hy, F = fwd * hz;
        Vector3 c000 = centre - R - U - F, c100 = centre + R - U - F, c110 = centre + R + U - F, c010 = centre - R + U - F;
        Vector3 c001 = centre - R - U + F, c101 = centre + R - U + F, c111 = centre + R + U + F, c011 = centre - R + U + F;
        var k = new Color32(255, 255, 255, 255);
        Quad(col, c010, c110, c111, c011, up, k);
        Quad(col, c000, c100, c110, c010, -fwd, k);
        Quad(col, c001, c101, c111, c011, fwd, k);
        Quad(col, c000, c001, c011, c010, -right, k);
        Quad(col, c100, c101, c111, c110, right, k);
    }

    static Color32 C(float r, float g, float b) { return new Color32((byte)(Mathf.Clamp01(r) * 255f), (byte)(Mathf.Clamp01(g) * 255f), (byte)(Mathf.Clamp01(b) * 255f), 255); }
    static Color32 Jit(Color32 c, int seed, float amt)
    {
        float k = 1f + (Hash01(seed) - 0.5f) * 2f * amt;
        return C(c.r / 255f * k, c.g / 255f * k, c.b / 255f * k);
    }
    static float Hash01(int x)
    {
        unchecked { uint h = (uint)x * 2654435761u; h ^= h >> 15; h *= 2246822519u; h ^= h >> 13; return (h & 0xffffff) / 16777215f; }
    }

    // ---------------------------------------------------------------- palette
    // Textured buckets: vertex colour is a TINT around white (the photo albedo
    // carries the colour). Flat buckets (Detail/Emissive) still use real colours.
    // In the fallback look (textures or Custom/SZSurface missing) the palette
    // switches back to the batch-1 flat vertex colours (SetPalette).
    static readonly Color32 White = new Color32(255, 255, 255, 255);
    static Color32 ColCurb, ColPaving, ColPlaza, ColGrass, ColYard, ColDeckConcrete, ColParapet, ColPier, ColSteel;
    static readonly Color32 ColDarkSteel = C(0.22f, 0.23f, 0.24f);
    static readonly Color32 ColTrunk = C(0.33f, 0.25f, 0.18f);
    static readonly Color32 ColSignGreen = C(0.05f, 0.38f, 0.22f);

    // true = batch-1 flat vertex-colour look (fallback); false = textured PBR look
    static bool s_flat;

    static void SetPalette(bool flat)
    {
        if (flat)
        {
            ColCurb = C(0.74f, 0.73f, 0.70f); ColPaving = C(0.60f, 0.58f, 0.55f); ColPlaza = C(0.70f, 0.66f, 0.60f);
            ColGrass = C(0.30f, 0.43f, 0.21f); ColYard = C(0.52f, 0.51f, 0.48f); ColDeckConcrete = C(0.66f, 0.65f, 0.62f);
            ColParapet = C(0.80f, 0.79f, 0.76f); ColPier = C(0.62f, 0.61f, 0.58f); ColSteel = C(0.62f, 0.64f, 0.66f);
        }
        else
        {
            ColCurb = C(1.0f, 1.0f, 1.0f); ColPaving = C(1.0f, 1.0f, 1.0f); ColPlaza = C(1.0f, 1.0f, 1.0f);
            ColGrass = C(1.0f, 1.0f, 1.0f); ColYard = C(1.0f, 1.0f, 1.0f); ColDeckConcrete = C(0.93f, 0.93f, 0.92f);
            ColParapet = C(1.0f, 1.0f, 0.99f); ColPier = C(0.95f, 0.95f, 0.94f); ColSteel = C(1.0f, 1.0f, 1.0f);
        }
    }

    // ---------------------------------------------------------------- materials
    // Textures live in Resources/Shenzhen/Tex (built by Tools/shenzhen/prep_textures.py,
    // prep_props.py, bake_trees.py from CC0 sources, see Tools/shenzhen/ASSETS.md):
    // <name>_a = albedo (sRGB), <name>_p = pack (normal XY + roughness, linear).
    // Shaders: Custom/SZSurface, Custom/SZFoliage (both in AlwaysIncludedShaders).
    // A missing texture/shader degrades to the old flat vertex-colour look, never magenta.
    static Material[] s_mats;
    public static bool TexturesMissing;
    public const float Exposure = 0.85f;

    static T Reg<T>(T o) where T : UnityEngine.Object
    {
        if (o != null && s_res != null && !s_res.runtimeAssets.Contains(o)) s_res.runtimeAssets.Add(o);
        return o;
    }

    static Material MakeMat(string shaderName, string name, Color col, float gloss, float metal)
    {
        var sh = Shader.Find(shaderName);
        if (sh == null) sh = Shader.Find("Standard");
        var m = Reg(new Material(sh));
        m.name = name;
        m.color = col;
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", gloss);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metal);
        return m;
    }

    // tileM = real-world size (metres) of one texture tile for world-mapped buckets;
    // 0 = the bucket carries explicit UVs (facades, props, trees).
    static Material SZMat(string name, string tex, float tileM, float smooth = 1f, float metalBase = 0f, float glass = 0f,
                          float macro = 0f, float macroRef = 0.5f, float bump = 1f, Color? tint = null, string shader = "Custom/SZSurface")
    {
        var sh = Shader.Find(shader);
        Texture2D a = null, pk = null;
        if (tex != null)
        {
            a = Resources.Load<Texture2D>("Shenzhen/Tex/" + tex + "_a");
            pk = Resources.Load<Texture2D>("Shenzhen/Tex/" + tex + "_p");
            if (a == null || pk == null) TexturesMissing = true;
        }
        if (sh == null)
        {
            // fallback: Standard + albedo only (keeps the map usable if the shader got stripped)
            var f = MakeMat("Standard", name, tint ?? Color.white, 0.2f * smooth, metalBase);
            if (a != null) f.mainTexture = a;
            if (tileM > 0f) f.mainTextureScale = new Vector2(1f / tileM, 1f / tileM);
            return f;
        }
        var m = Reg(new Material(sh));
        m.name = name;
        m.color = tint ?? Color.white;
        if (a != null) m.mainTexture = a;
        if (pk != null) m.SetTexture("_PackTex", pk);
        if (tileM > 0f)
        {
            var sc = new Vector2(1f / tileM, 1f / tileM);
            m.mainTextureScale = sc;
            m.SetTextureScale("_PackTex", sc);
        }
        m.SetFloat("_SmoothScale", smooth);
        m.SetFloat("_MetalBase", metalBase);
        m.SetFloat("_Metallic", glass);
        m.SetFloat("_Macro", macro);
        m.SetFloat("_MacroRef", macroRef);
        m.SetFloat("_BumpScale", bump);
        m.SetFloat("_Exposure", Exposure);
        return m;
    }

    static void Offset(Material m, float f, float u)
    {
        if (m.HasProperty("_OffsetFactor")) { m.SetFloat("_OffsetFactor", f); m.SetFloat("_OffsetUnits", u); }
    }

    static Texture2D NoiseTex(string name, Color a, Color b, int size, int seed, float scale)
    {
        var t = Reg(new Texture2D(size, size, TextureFormat.RGBA32, true));
        t.name = name;
        var px = new Color32[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float n = 0.5f * Hash01(x * 73856093 ^ y * 19349663 ^ seed)
                        + 0.5f * Mathf.PerlinNoise((x + seed) * scale, (y - seed) * scale);
                px[y * size + x] = Color.Lerp(a, b, n);
            }
        t.SetPixels32(px);
        t.wrapMode = TextureWrapMode.Repeat;
        t.filterMode = FilterMode.Trilinear;
        t.anisoLevel = 4;
        t.Apply(true);
        return t;
    }

    // Batch-1 flat look (fallback when the textures or Custom/SZSurface are missing).
    static void BuildMaterialsFlat()
    {
        var M = s_mats;
        var asphaltTex = NoiseTex("SZ_asphalt", new Color(0.17f, 0.17f, 0.18f), new Color(0.30f, 0.30f, 0.31f), 256, 11, 0.05f);
        var asphalt = MakeMat("Custom/NewCityGround", "SZ_asphalt", new Color(1f, 1f, 1f), 0.18f, 0f);
        asphalt.mainTexture = asphaltTex;
        asphalt.mainTextureScale = new Vector2(1f / 6f, 1f / 6f);   // UVs are in metres now
        Offset(asphalt, -1f, -2f);
        M[(int)Bucket.Asphalt] = asphalt;
        var mw = MakeMat("Custom/NewCityGround", "SZ_mark_white", new Color(0.90f, 0.90f, 0.88f), 0.25f, 0f);
        var my = MakeMat("Custom/NewCityGround", "SZ_mark_yellow", new Color(0.93f, 0.70f, 0.12f), 0.25f, 0f);
        Offset(mw, -3f, -6f); Offset(my, -3f, -6f);
        M[(int)Bucket.MarkWhite] = mw;
        M[(int)Bucket.MarkYellow] = my;
        var concrete = MakeMat("Custom/VertexColorLit", "SZ_concrete", Color.white, 0.14f, 0f);
        var detail = MakeMat("Custom/VertexColorLit", "SZ_detail", Color.white, 0.16f, 0f);
        M[(int)Bucket.Concrete] = concrete;
        M[(int)Bucket.Detail] = detail;
        M[(int)Bucket.Glass] = MakeMat("Custom/VertexColorLit", "SZ_glass", Color.white, 0.90f, 0.50f);
        M[(int)Bucket.Metal] = MakeMat("Custom/VertexColorLit", "SZ_metal", Color.white, 0.55f, 0.75f);
        M[(int)Bucket.Foliage] = MakeMat("Custom/VertexColorLit", "SZ_foliage", Color.white, 0.05f, 0f);
        // buckets the flat path does not emit into share the closest flat material
        foreach (var b in new[] { Bucket.Paving, Bucket.Plaza, Bucket.Tactile, Bucket.Curb, Bucket.Grass, Bucket.Yard, Bucket.Roof })
            M[(int)b] = concrete;
        foreach (var b in new[] { Bucket.Props, Bucket.Emissive, Bucket.FacT1, Bucket.FacT2, Bucket.FacT3, Bucket.FacO1, Bucket.FacO2,
                                  Bucket.FacR1, Bucket.FacR2, Bucket.FacH, Bucket.Store1, Bucket.Store2, Bucket.Shutter })
            M[(int)b] = detail;
    }

    static void BuildMaterials()
    {
        TexturesMissing = false;
        s_monsterOk = false;
        s_bldMats = null;
        s_mats = new Material[BucketCount];
        // the realistic look needs the PBR shader AND the photo textures; anything
        // missing (stripped shader, assets not shipped) -> the batch-1 flat look
        s_flat = Shader.Find("Custom/SZSurface") == null || Shader.Find("Custom/SZFoliage") == null
              || Resources.Load<Texture2D>("Shenzhen/Tex/sz_asphalt_a") == null
              || Resources.Load<Texture2D>("Shenzhen/Tex/sz_fac_h_a") == null;
        SetPalette(s_flat);
        if (s_flat)
        {
            TexturesMissing = true;
            BuildMaterialsFlat();
            Debug.LogWarning("SHENZHEN realistic look unavailable (Custom/SZSurface or Resources/Shenzhen/Tex missing): flat fallback look");
            return;
        }
        var M = s_mats;
        M[(int)Bucket.Asphalt] = SZMat("SZ_asphalt", "sz_asphalt", 3.0f, 0.35f, 0f, 0f, 0.55f, 0.287f);
        Offset(M[(int)Bucket.Asphalt], -1f, -2f);
        M[(int)Bucket.MarkWhite] = SZMat("SZ_mark_white", "sz_paint", 3.0f, 0.5f, 0f, 0f, 0f, 0.5f, 0.8f, new Color(0.97f, 0.97f, 0.95f));
        M[(int)Bucket.MarkYellow] = SZMat("SZ_mark_yellow", "sz_paint", 3.0f, 0.5f, 0f, 0f, 0f, 0.5f, 0.8f, new Color(0.98f, 0.72f, 0.16f));
        Offset(M[(int)Bucket.MarkWhite], -3f, -6f);
        Offset(M[(int)Bucket.MarkYellow], -3f, -6f);
        M[(int)Bucket.Concrete] = SZMat("SZ_concrete", "sz_concrete", 4.0f, 0.9f, 0f, 0f, 0.35f, 0.487f);
        M[(int)Bucket.Detail] = SZMat("SZ_detail", null, 0f, 0.7f);
        M[(int)Bucket.Glass] = SZMat("SZ_skyline", "sz_fac_t2", 48f, 1f, 0f, 0.6f);      // far skyline boxes
        M[(int)Bucket.Metal] = SZMat("SZ_metal", "sz_metal", 2.0f, 1f, 0.55f);
        M[(int)Bucket.Paving] = SZMat("SZ_paving", "sz_paving", 1.8f, 1f, 0f, 0f, 0.3f, 0.418f);
        M[(int)Bucket.Plaza] = SZMat("SZ_plaza", "sz_plaza", 1.8f, 1f, 0f, 0f, 0.3f, 0.391f);
        M[(int)Bucket.Tactile] = SZMat("SZ_tactile", "sz_tactile", 1.2f, 0.7f);
        M[(int)Bucket.Curb] = SZMat("SZ_curb", "sz_curb", 2.0f, 0.6f);
        M[(int)Bucket.Grass] = SZMat("SZ_grass", "sz_grass", 2.5f, 0.6f, 0f, 0f, 0.7f, 0.231f);
        M[(int)Bucket.Yard] = SZMat("SZ_yard", "sz_yard", 3.0f, 0.6f, 0f, 0f, 0.3f, 0.5f);
        M[(int)Bucket.Roof] = SZMat("SZ_roof", "sz_roof", 4.0f, 0.9f, 0f, 0f, 0.4f, 0.366f);
        M[(int)Bucket.Props] = SZMat("SZ_props", "sz_props", 0f, 1f, 0.25f);
        var em = SZMat("SZ_emissive", null, 0f, 0.8f);
        if (em.HasProperty("_EmissionColor")) em.SetColor("_EmissionColor", new Color(0.6f, 0.6f, 0.6f));
        M[(int)Bucket.Emissive] = em;
        // facades: glass boost lets the curtain walls mirror the reflection probe (sky)
        M[(int)Bucket.FacT1] = SZMat("SZ_fac_t1", "sz_fac_t1", 0f, 1f, 0f, 0.65f);
        M[(int)Bucket.FacT2] = SZMat("SZ_fac_t2", "sz_fac_t2", 0f, 1f, 0f, 0.65f);
        M[(int)Bucket.FacT3] = SZMat("SZ_fac_t3", "sz_fac_t3", 0f, 1f, 0f, 0.65f);
        M[(int)Bucket.FacO1] = SZMat("SZ_fac_o1", "sz_fac_o1", 0f, 1f, 0f, 0.55f);
        M[(int)Bucket.FacO2] = SZMat("SZ_fac_o2", "sz_fac_o2", 0f, 1f, 0f, 0.55f);
        M[(int)Bucket.FacR1] = SZMat("SZ_fac_r1", "sz_fac_r1", 0f, 0.8f, 0f, 0.35f);
        M[(int)Bucket.FacR2] = SZMat("SZ_fac_r2", "sz_fac_r2", 0f, 0.8f, 0f, 0.35f);
        M[(int)Bucket.FacH] = SZMat("SZ_fac_h", "sz_fac_h", 0f, 1f, 0f, 0.4f);
        M[(int)Bucket.Store1] = SZMat("SZ_store1", "sz_store", 0f, 1f, 0f, 0.35f);
        M[(int)Bucket.Store2] = SZMat("SZ_store2", "sz_store2", 0f, 1f, 0f, 0.35f);
        M[(int)Bucket.Shutter] = SZMat("SZ_shutter", "sz_shutter", 0f, 1f, 0.35f);
        // Hong Kong "monster building" facade tiles (Sketchfab CC BY, see ATTRIBUTION.txt)
        M[(int)Bucket.FacM1] = SZMat("SZ_fac_m1", "sz_fac_m1", 0f, 0.8f, 0f, 0.3f);
        M[(int)Bucket.FacM2] = SZMat("SZ_fac_m2", "sz_fac_m2", 0f, 0.8f, 0f, 0.3f);
        M[(int)Bucket.FacM3] = SZMat("SZ_fac_m3", "sz_fac_m3", 0f, 0.8f, 0f, 0.3f);
        // office tower shaft: the Atlanta tower's curtain wall baked into a 1 bay x 3 floor tile
        M[(int)Bucket.TwShaft] = SZMat("SZ_tw_shaft", "sz_bld_tw_shaft", 0f, 1f, 0f, 0.65f);
        M[(int)Bucket.TwShaftFar] = M[(int)Bucket.TwShaft];
        BuildModelMaterials();
        // trees: cross-quad billboards (alpha-tested), 4 tiles across the atlas
        var fol = SZMat("SZ_trees", null, 0f, 1f, 0f, 0f, 0f, 0.5f, 1f, null, "Custom/SZFoliage");
        var ta = Resources.Load<Texture2D>("Shenzhen/Tex/sz_trees_a");
        var tp = Resources.Load<Texture2D>("Shenzhen/Tex/sz_trees_p");
        if (ta != null) fol.mainTexture = ta; else TexturesMissing = true;
        if (tp != null && fol.HasProperty("_PackTex")) fol.SetTexture("_PackTex", tp);
        if (fol.HasProperty("_Cutoff")) fol.SetFloat("_Cutoff", 0.5f);
        if (fol.HasProperty("_Exposure")) fol.SetFloat("_Exposure", Exposure);
        M[(int)Bucket.Foliage] = fol;
        if (TexturesMissing) Debug.LogWarning("SHENZHEN textures missing under Resources/Shenzhen/Tex (fallback look)");
    }

    // ---------------------------------------------------------------- facade texture specs
    // Each facade texture tile is square in texels and holds 'floors' x 'bays' of a
    // real facade (counted with an autocorrelation in Tools/shenzhen/prep_textures.py
    // notes). Scaled so one texture floor = the slot's real floor height.
    struct FacSpec { public int floors, bays; public FacSpec(int f, int b) { floors = f; bays = b; } }
    static FacSpec Spec(Bucket b)
    {
        switch (b)
        {
            case Bucket.FacT1: return new FacSpec(12, 8);    // ambientCG Facade024A
            case Bucket.FacT2: return new FacSpec(12, 12);   // Facade022A
            case Bucket.FacT3: return new FacSpec(12, 12);   // Facade025B
            case Bucket.FacO1: return new FacSpec(12, 16);   // Facade021A
            case Bucket.FacO2: return new FacSpec(8, 16);    // Facade023A
            case Bucket.FacR1: return new FacSpec(8, 14);    // Facade006
            case Bucket.FacR2: return new FacSpec(8, 14);    // Facade006 + beige tile
            case Bucket.FacH: return new FacSpec(4, 3);      // village house composite (3 m floors x 4 m bays at 3 m)
            default: return new FacSpec(1, 1);
        }
    }

    // Shopfront tiles (sz_store / sz_store2): 12 m x 6 m holding two 6 m shops;
    // the sign band is the top 32 % (4.1-6.0 m), glass/doors below. Shutter: 3 x 3 m.
    // Shop rows use a 5.5 m ground floor: glass/doors keep their real size (0-4.1 m) and
    // only the sign band is squeezed into 4.1-5.5 m.
    const float StoreTileW = 12f, StoreTileH = 6f, StoreSignY = 4.1f, ShutterTile = 3f;
    const float ShopGroundH = 5.5f;

    // Face f of a rectangular footprint: 0 = +fwd, 1 = -fwd, 2 = +right, 3 = -right.
    // c = face centre at y = 0 (relative to b), t = viewer's right on the face, n = outward normal.
    static void FaceFrame(int f, Vector3 b, Vector3 right, Vector3 fwd, float hx, float hz, out Vector3 c, out Vector3 t, out Vector3 n, out float halfW)
    {
        n = f == 0 ? fwd : f == 1 ? -fwd : f == 2 ? right : -right;
        halfW = f < 2 ? hx : hz;
        float halfD = f < 2 ? hz : hx;
        t = Vector3.Cross(Vector3.up, -n).normalized;
        c = b + n * halfD;
    }

    // One wall rectangle on a face: s0..s1 along t, y0..y1, explicit UV rectangle.
    static void Wall(Bucket fb, Vector3 c, Vector3 t, Vector3 n, float s0, float s1, float y0, float y1,
                     float u0, float u1, float v0, float v1, Color32 tint)
    {
        if (y1 - y0 < 0.02f || s1 - s0 < 0.02f) return;
        var up = Vector3.up;
        QuadUV(fb, c + t * s0 + up * y0, c + t * s1 + up * y0, c + t * s1 + up * y1, c + t * s0 + up * y1,
               new Vector2(u0, v0), new Vector2(u1, v0), new Vector2(u1, v1), new Vector2(u0, v1), n, tint);
    }

    // Walls of a rectangular prism between heights y0..y1: v = (y - vRef) / tileH, so
    // texture rows line up with real floors counted from vRef; u stretched per face to
    // a whole number of bays (never half a window at a corner). mask: bit f = face f.
    static void BandPrism(Bucket fb, Vector3 b, Vector3 right, Vector3 fwd, float hx, float hz, float y0, float y1,
                          float tileW, float tileH, float bayW, float vRef, float uOff, Color32 tint, int mask = 15)
    {
        if (y1 - y0 < 0.05f) return;
        for (int f = 0; f < 4; f++)
        {
            if ((mask & (1 << f)) == 0) continue;
            Vector3 c, t, n; float halfW;
            FaceFrame(f, b, right, fwd, hx, hz, out c, out t, out n, out halfW);
            int nb = Mathf.Max(1, Mathf.RoundToInt(2f * halfW / bayW));
            float u0 = uOff + f * 3f * (bayW / tileW), u1 = u0 + nb * bayW / tileW;
            Wall(fb, c, t, n, -halfW, halfW, y0, y1, u0, u1, (y0 - vRef) / tileH, (y1 - vRef) / tileH, tint);
        }
    }

    static void FacadePrism(Bucket fb, float floorH, Vector3 b, Vector3 right, Vector3 fwd, float hx, float hz,
                            float y0, float y1, float vRef, float uOff, Color32 tint, int mask = 15)
    {
        var sp = Spec(fb);
        float tileH = sp.floors * floorH;
        BandPrism(fb, b, right, fwd, hx, hz, y0, y1, tileH, tileH, tileH / sp.bays, vRef, uOff, tint, mask);
    }

    // Hong Kong "monster building" facade tiles: (floors, width/height aspect, bays) of
    // each photo tile, measured on the source textures (Tools/shenzhen/prep_buildings.py).
    static bool IsMonster(Bucket b) { return b == Bucket.FacM1 || b == Bucket.FacM2 || b == Bucket.FacM3; }
    static Bucket MonsterBucket(int seed)
    {
        if (!s_monsterOk) return Bucket.FacR2;
        float h = Hash01(seed + 12);
        return h < 0.34f ? Bucket.FacM1 : (h < 0.67f ? Bucket.FacM2 : Bucket.FacM3);
    }
    static void MonsterPrism(Bucket fb, float floorH, Vector3 b, Vector3 right, Vector3 fwd, float hx, float hz,
                             float y0, float y1, float vRef, float uOff, Color32 tint)
    {
        float floors = 7f, aspect = 2f, bays = 5f;                 // m1: estate, 1024 x 512
        if (fb == Bucket.FacM2) { floors = 4.65f; aspect = 1f; bays = 4f; }   // m2: tenement, 1024 x 1024
        else if (fb == Bucket.FacM3) { floors = 6f; aspect = 2f; bays = 4f; }  // m3: balconies, 1024 x 512
        float tileH = floors * floorH, tileW = tileH * aspect;
        BandPrism(fb, b, right, fwd, hx, hz, y0, y1, tileW, tileH, tileW / bays, vRef, uOff, tint);
    }

    // Street-level shop row on the faces in mask, 0..groundH: 6 m bays, each a
    // random shop from the two shopfront tiles, ~1 in 4 with its roller shutter
    // down (shutter below the sign band). groundH < 6 squashes the tile (village houses).
    static void ShopRow(Vector3 b, Vector3 right, Vector3 fwd, float hx, float hz, float groundH, float bay, int seed, int mask)
    {
        float k = groundH / StoreTileH, signY = StoreSignY * k;
        bool realDoors = groundH >= StoreSignY + 0.8f;     // shop podiums: doors 1:1, sign band squeezed
        if (realDoors) signY = StoreSignY;
        for (int f = 0; f < 4; f++)
        {
            if ((mask & (1 << f)) == 0) continue;
            Vector3 c, t, n; float halfW;
            FaceFrame(f, b, right, fwd, hx, hz, out c, out t, out n, out halfW);
            c += n * 0.02f;
            int nb = Mathf.Max(1, Mathf.RoundToInt(2f * halfW / bay));
            float bw = 2f * halfW / nb;
            for (int i = 0; i < nb; i++)
            {
                int h = seed * 131 + f * 977 + i * 31;
                var sb = Hash01(h) < 0.5f ? Bucket.Store1 : Bucket.Store2;
                float u0 = Hash01(h + 1) < 0.5f ? 0f : 0.5f, u1 = u0 + 0.5f;
                float s0 = -halfW + i * bw, s1 = s0 + bw;
                var tint = Jit(White, h + 2, 0.05f);
                if (Hash01(h + 3) < 0.25f)
                {
                    Wall(Bucket.Shutter, c, t, n, s0, s1, 0f, signY, 0f, Mathf.Max(1f, Mathf.Round(bw / ShutterTile)), 0f, signY / ShutterTile, tint);
                    Wall(sb, c, t, n, s0, s1, signY, groundH, u0, u1, StoreSignY / StoreTileH, 1f, tint);
                }
                else if (realDoors)
                {
                    Wall(sb, c, t, n, s0, s1, 0f, signY, u0, u1, 0f, StoreSignY / StoreTileH, tint);
                    Wall(sb, c, t, n, s0, s1, signY, groundH, u0, u1, StoreSignY / StoreTileH, 1f, tint);
                }
                else Wall(sb, c, t, n, s0, s1, 0f, groundH, u0, u1, 0f, 1f, tint);
            }
        }
    }

    // Flat roof slab + parapet ring (outer face flush with the facade below, which
    // stops at y, so nothing z-fights) + rooftop plant.
    static void RoofTop(Vector3 b, Vector3 right, Vector3 fwd, float hx, float hz, float y, float parapetH, int seed, int units, Color32 parapetTint)
    {
        var up = Vector3.up;
        Vector3 c = b + up * y;
        Quad(Bucket.Roof, c + right * hx + fwd * hz, c - right * hx + fwd * hz, c - right * hx - fwd * hz, c + right * hx - fwd * hz, up, Jit(White, seed, 0.06f));
        if (parapetH > 0.05f)
        {
            const float T = 0.15f;
            var pc = Jit(parapetTint, seed + 5, 0.03f);
            Box(Bucket.Concrete, NoCol, c + fwd * (hz - T) + up * (parapetH * 0.5f), right, fwd, hx, parapetH * 0.5f, T, pc);
            Box(Bucket.Concrete, NoCol, c - fwd * (hz - T) + up * (parapetH * 0.5f), right, fwd, hx, parapetH * 0.5f, T, pc);
            Box(Bucket.Concrete, NoCol, c + right * (hx - T) + up * (parapetH * 0.5f), right, fwd, T, parapetH * 0.5f, hz - 2f * T, pc);
            Box(Bucket.Concrete, NoCol, c - right * (hx - T) + up * (parapetH * 0.5f), right, fwd, T, parapetH * 0.5f, hz - 2f * T, pc);
        }
        // AC condensers / cooling units / tanks on the roof
        for (int k = 0; k < units; k++)
        {
            float ux = (Hash01(seed * 7 + k * 13) - 0.5f) * 2f * Mathf.Max(0.5f, hx - 2.0f);
            float uz = (Hash01(seed * 11 + k * 17) - 0.5f) * 2f * Mathf.Max(0.5f, hz - 2.0f);
            float sx = 0.6f + Hash01(seed + k * 3) * 1.2f, sz = 0.5f + Hash01(seed + k * 5) * 0.9f, sy = 0.5f + Hash01(seed + k * 9) * 0.7f;
            sx = Mathf.Min(sx, hx * 0.4f); sz = Mathf.Min(sz, hz * 0.4f);
            Box(Bucket.Metal, NoCol, c + right * ux + fwd * uz + up * sy, right, fwd, sx, sy, sz, Jit(C(0.86f, 0.87f, 0.88f), seed + k, 0.05f));
        }
    }

    // ---------------------------------------------------------------- street-furniture models (sz_props.bytes)
    // Real models from the Grab3D urban street kit, decimated for phones and baked
    // into one atlas by Tools/shenzhen/prep_props.py (format documented there).
    class PropSub
    {
        public byte kind;          // 0 atlas-textured (Props), 1 flat colour (Detail), 2 emissive colour (Emissive)
        public Color32 col;
        public Vector3[] v, n;
        public Vector2[] uv;
        public int[] t;
    }
    static Dictionary<string, List<PropSub>> s_props;

    static void LoadProps()
    {
        s_props = null;
        if (s_flat) return;
        var ta = Resources.Load<TextAsset>("Shenzhen/sz_props");
        if (ta == null) { Debug.LogWarning("SHENZHEN sz_props missing: procedural street furniture"); return; }
        try
        {
            var dict = new Dictionary<string, List<PropSub>>();
            using (var br = new BinaryReader(new MemoryStream(ta.bytes)))
            {
                var magic = br.ReadBytes(4);
                if (magic.Length != 4 || magic[0] != 'S' || magic[1] != 'Z' || magic[2] != 'P' || magic[3] != '1')
                    throw new Exception("bad magic");
                int count = br.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    string name = br.ReadString();
                    int subs = br.ReadInt32();
                    var list = new List<PropSub>(subs);
                    for (int s = 0; s < subs; s++)
                    {
                        var ps = new PropSub();
                        ps.kind = br.ReadByte();
                        byte r = br.ReadByte(), g = br.ReadByte(), bb = br.ReadByte();
                        ps.col = new Color32(r, g, bb, 255);
                        int nv = br.ReadInt32(), ni = br.ReadInt32();
                        ps.v = new Vector3[nv]; ps.n = new Vector3[nv]; ps.uv = new Vector2[nv]; ps.t = new int[ni];
                        for (int k = 0; k < nv; k++)
                        {
                            ps.v[k] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            ps.n[k] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            ps.uv[k] = new Vector2(br.ReadSingle(), br.ReadSingle());
                        }
                        for (int k = 0; k < ni; k++) ps.t[k] = br.ReadUInt16();
                        list.Add(ps);
                    }
                    dict[name] = list;
                }
            }
            s_props = dict;
        }
        catch (Exception e)
        {
            s_props = null;
            Debug.LogWarning("SHENZHEN sz_props unreadable (" + e.Message + "): procedural street furniture");
        }
    }

    static bool HasProp(string name) { return s_props != null && s_props.ContainsKey(name); }

    // Merge one prop instance into the chunk buckets: yaw about +Y (prop +Z ->
    // (sin yaw, 0, cos yaw), same convention as Quaternion.Euler(0, yaw, 0)), uniform scale.
    static bool PlaceProp(string name, Vector3 pos, float yawDeg, float scale)
    {
        List<PropSub> subs;
        if (s_props == null || !s_props.TryGetValue(name, out subs)) return false;
        float cy = Mathf.Cos(yawDeg * Mathf.Deg2Rad), sy = Mathf.Sin(yawDeg * Mathf.Deg2Rad);
        foreach (var ps in subs)
        {
            var b = ps.kind == 0 ? Bucket.Props : (ps.kind == 1 ? Bucket.Detail : Bucket.Emissive);
            var a = Get(b, pos);
            int i0 = a.v.Count;
            for (int k = 0; k < ps.v.Length; k++)
            {
                var v = ps.v[k]; var nn = ps.n[k];
                a.v.Add(pos + new Vector3(v.x * cy + v.z * sy, v.y, -v.x * sy + v.z * cy) * scale);
                a.n.Add(new Vector3(nn.x * cy + nn.z * sy, nn.y, -nn.x * sy + nn.z * cy));
                a.uv.Add(ps.uv[k]);
                a.c.Add(ps.col);
            }
            for (int k = 0; k < ps.t.Length; k++) a.t.Add(i0 + ps.t[k]);
        }
        return true;
    }

    // ---------------------------------------------------------------- building models (sz_buildings.bytes)
    // Sketchfab CC BY models (credits: Resources/Shenzhen/ATTRIBUTION.txt and the 关于 tab), fitted to
    // the slots offline by Tools/shenzhen/prep_buildings.py (format and fitting documented there):
    //   houses: LOW POLY - ASIAN TOWER BLOCK cut into floors/bays and recombined into a few shared
    //           variant meshes; one renderer per slot (shared mesh, instancing-friendly), shown near
    //           (100 m LOD cell within HouseLodDist); the procedural village house is the far stand-in.
    //   towers: Atlanta office podium + crown (shared variants, near LOD) + the shaft, a box with the
    //           tower's own curtain wall baked into a facade tile (always on, merged into the chunks);
    //           far away plain shaft boxes stand in for the podium and crown.
    // Slots without a placement (or when the file/textures are missing) keep the procedural building.
    class BldSub { public byte mat; public Vector3[] v, n; public Vector2[] uv; public int[] t; }
    class BldMesh { public string name; public readonly List<BldSub> subs = new List<BldSub>(); public Mesh mesh; public Material[] mats; }
    class BldPart { public int mesh; public Vector3 off, scale; }
    class BldPlacement { public byte kind; public float visH; public BldPart[] parts; }
    static List<BldMesh> s_bldMeshes;
    static Dictionary<int, BldPlacement> s_bldPlace;
    static Material[] s_bldMats;          // sub mat 0 house, 1 tower frame, 2 tower glass, 3 tower lobby
    static bool s_monsterOk;
    // LOD cells: houses 100 m (dense districts: at most ~260 model houses enabled before
    // frustum culling), towers 200 m. Distance is camera to the cell's square.
    const float HouseLodDist = 100f;
    const float TowerLodDist = 650f;      // tower podium/crown models
    static float LodCellSize(int type) { return type == LodHouse ? 100f : DetailChunkSize; }
    const int LodHouse = 1, LodTower = 2;
    static int s_lodType;                 // != 0 while emitting a far-LOD stand-in (see Get)
    static Vector3 s_lodAt;
    class LodCell { public Bounds bounds; public float dist; public readonly List<Renderer> near = new List<Renderer>(); public readonly List<Renderer> far = new List<Renderer>(); }
    static Dictionary<long, LodCell> s_lodCells;

    static long LodKey(Vector3 at, int type)
    {
        float cs = LodCellSize(type);
        int cx = Mathf.FloorToInt(at.x / cs), cz = Mathf.FloorToInt(at.z / cs);
        return ((((long)(cx + 1000)) << 24) ^ (((long)(cz + 1000)) << 8)) | ((long)type << 40);
    }

    static LodCell Cell(Vector3 at, int type)
    {
        long key = LodKey(at, type);
        LodCell c;
        if (!s_lodCells.TryGetValue(key, out c))
        {
            float cs = LodCellSize(type);
            int cx = Mathf.FloorToInt(at.x / cs), cz = Mathf.FloorToInt(at.z / cs);
            c = new LodCell();
            c.bounds = new Bounds(new Vector3((cx + 0.5f) * cs, 300f, (cz + 0.5f) * cs), new Vector3(cs, 1200f, cs));
            c.dist = type == LodHouse ? HouseLodDist : TowerLodDist;
            s_lodCells[key] = c;
        }
        return c;
    }

    static void BuildModelMaterials()
    {
        s_bldMats = null;
        s_monsterOk = Resources.Load<Texture2D>("Shenzhen/Tex/sz_fac_m1_a") != null && Resources.Load<Texture2D>("Shenzhen/Tex/sz_fac_m2_a") != null
                   && Resources.Load<Texture2D>("Shenzhen/Tex/sz_fac_m3_a") != null;
        string[] tex = { "sz_bld_hs", "sz_bld_tw_frame", "sz_bld_tw_glass", "sz_bld_tw_lobby", "sz_bld_tw_shaft" };
        foreach (var t in tex)
            if (Resources.Load<Texture2D>("Shenzhen/Tex/" + t + "_a") == null || Resources.Load<Texture2D>("Shenzhen/Tex/" + t + "_p") == null)
            {
                Debug.LogWarning("SHENZHEN building model textures missing (" + t + "): procedural buildings");
                return;
            }
        s_bldMats = new Material[4];
        s_bldMats[0] = SZMat("SZ_bld_house", "sz_bld_hs", 0f, 0.8f, 0f, 0f);
        s_bldMats[1] = SZMat("SZ_tw_frame", "sz_bld_tw_frame", 0f, 1f, 0.2f, 0f);
        s_bldMats[2] = SZMat("SZ_tw_glass", "sz_bld_tw_glass", 0f, 1f, 0f, 0.7f);
        s_bldMats[3] = SZMat("SZ_tw_lobby", "sz_bld_tw_lobby", 0f, 1f, 0f, 0.6f);
    }

    static void LoadBuildings()
    {
        s_bldMeshes = null;
        s_bldPlace = null;
        if (s_flat || s_bldMats == null) return;
        var ta = Resources.Load<TextAsset>("Shenzhen/sz_buildings");
        if (ta == null) { Debug.LogWarning("SHENZHEN sz_buildings missing: procedural buildings"); return; }
        try
        {
            var meshes = new List<BldMesh>();
            var place = new Dictionary<int, BldPlacement>();
            using (var br = new BinaryReader(new MemoryStream(ta.bytes)))
            {
                var magic = br.ReadBytes(4);
                if (magic.Length != 4 || magic[0] != 'S' || magic[1] != 'Z' || magic[2] != 'B' || magic[3] != '2')
                    throw new Exception("bad magic");
                int mcount = br.ReadInt32();
                for (int i = 0; i < mcount; i++)
                {
                    var bm = new BldMesh();
                    bm.name = br.ReadString();
                    int subs = br.ReadInt32();
                    for (int si = 0; si < subs; si++)
                    {
                        var sb = new BldSub();
                        sb.mat = br.ReadByte();
                        int nv = br.ReadInt32(), ni = br.ReadInt32();
                        sb.v = new Vector3[nv]; sb.n = new Vector3[nv]; sb.uv = new Vector2[nv]; sb.t = new int[ni];
                        for (int k = 0; k < nv; k++)
                        {
                            sb.v[k] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            sb.n[k] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                            sb.uv[k] = new Vector2(br.ReadSingle(), br.ReadSingle());
                        }
                        for (int k = 0; k < ni; k++)
                        {
                            int q = br.ReadUInt16();
                            if (q >= nv) throw new Exception("bad index");
                            sb.t[k] = q;
                        }
                        bm.subs.Add(sb);
                    }
                    meshes.Add(bm);
                }
                int pcount = br.ReadInt32();
                for (int i = 0; i < pcount; i++)
                {
                    int sid = br.ReadInt32();
                    var pl = new BldPlacement();
                    pl.kind = br.ReadByte();
                    pl.visH = br.ReadSingle();
                    int np = br.ReadInt32();
                    pl.parts = new BldPart[np];
                    for (int k = 0; k < np; k++)
                    {
                        var bp = new BldPart();
                        bp.mesh = br.ReadInt32();
                        bp.off = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                        bp.scale = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                        if (bp.mesh < 0 || bp.mesh >= meshes.Count) throw new Exception("bad mesh index");
                        pl.parts[k] = bp;
                    }
                    place[sid] = pl;
                }
            }
            s_bldMeshes = meshes;
            s_bldPlace = place;
        }
        catch (Exception e)
        {
            s_bldMeshes = null;
            s_bldPlace = null;
            Debug.LogWarning("SHENZHEN sz_buildings unreadable (" + e.Message + "): procedural buildings");
        }
    }

    // Shared Unity mesh (one submesh per model material) for an instanced model part.
    static BldMesh InstMesh(int idx)
    {
        var bm = s_bldMeshes[idx];
        if (bm.mesh != null) return bm;
        var v = new List<Vector3>(); var n = new List<Vector3>(); var uv = new List<Vector2>(); var c = new List<Color32>();
        var tris = new List<List<int>>(); var mats = new List<Material>();
        foreach (var sb in bm.subs)
        {
            if (sb.mat > 3) continue;
            int i0 = v.Count;
            v.AddRange(sb.v); n.AddRange(sb.n); uv.AddRange(sb.uv);
            for (int k = 0; k < sb.v.Length; k++) c.Add(White);
            var t = new List<int>(sb.t.Length);
            for (int k = 0; k < sb.t.Length; k++) t.Add(i0 + sb.t[k]);
            tris.Add(t);
            mats.Add(s_bldMats[sb.mat]);
        }
        var m = Reg(new Mesh());
        m.name = "SZ_bld_" + bm.name;
        if (v.Count > 65000) m.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
        m.SetVertices(v);
        m.SetNormals(n);
        m.SetUVs(0, uv);
        m.SetColors(c);
        m.subMeshCount = tris.Count;
        for (int i = 0; i < tris.Count; i++) m.SetTriangles(tris[i], i);
        m.RecalculateBounds();
        m.RecalculateTangents();
        m.UploadMeshData(true);
        bm.mesh = m;
        bm.mats = mats.ToArray();
        return bm;
    }

    // Merge one model sub into the chunk buckets, placed in the slot frame: off + scale * v.
    static void MergeSub(Bucket b, BldSub sb, Vector3 basePos, Vector3 right, Vector3 fwd, Vector3 off, Vector3 sc)
    {
        var a = Get(b, basePos);
        int i0 = a.v.Count;
        var up = Vector3.up;
        for (int k = 0; k < sb.v.Length; k++)
        {
            var p = sb.v[k]; var nn = sb.n[k];
            float px = off.x + p.x * sc.x, py = off.y + p.y * sc.y, pz = off.z + p.z * sc.z;
            a.v.Add(basePos + right * px + up * py + fwd * pz);
            var ln = new Vector3(nn.x / sc.x, nn.y / sc.y, nn.z / sc.z).normalized;
            a.n.Add(right * ln.x + up * ln.y + fwd * ln.z);
            a.uv.Add(sb.uv[k]);
            a.c.Add(White);
        }
        for (int k = 0; k < sb.t.Length; k++) a.t.Add(i0 + sb.t[k]);
    }

    static bool PlaceModel(BuildingSlot s, BldPlacement pl, GameObject go, BoxCollider bc)
    {
        if (s_bldMeshes == null || pl.parts == null || pl.parts.Length == 0) return false;
        var fwd = new Vector3(Mathf.Sin(s.yawDeg * Mathf.Deg2Rad), 0f, Mathf.Cos(s.yawDeg * Mathf.Deg2Rad));
        var right = new Vector3(fwd.z, 0f, -fwd.x);
        int lodType = pl.kind == 0 ? LodHouse : LodTower;
        var cell = Cell(s.basePos, lodType);
        foreach (var part in pl.parts)
        {
            var bm = s_bldMeshes[part.mesh];
            bool inst = false;
            foreach (var sb in bm.subs)
            {
                if (sb.mat == 4) MergeSub(Bucket.TwShaft, sb, s.basePos, right, fwd, part.off, part.scale);
                else if (sb.mat == 5)
                {
                    s_lodType = lodType; s_lodAt = s.basePos;
                    MergeSub(Bucket.TwShaftFar, sb, s.basePos, right, fwd, part.off, part.scale);
                    s_lodType = 0;
                }
                else inst = true;
            }
            if (!inst) continue;
            InstMesh(part.mesh);
            var child = new GameObject("SZ_Model_" + s.id.ToString("0000"));
            child.transform.SetParent(go.transform, false);
            child.transform.localPosition = part.off;
            child.transform.localScale = part.scale;
            child.AddComponent<MeshFilter>().sharedMesh = bm.mesh;
            var mr = child.AddComponent<MeshRenderer>();
            mr.sharedMaterials = bm.mats;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
            mr.receiveShadows = true;
            mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbesAndSkybox;
            cell.near.Add(mr);
            s_res.meshObjects++;
            s_modelRenderers++;
        }
        // the collider follows the model's real height (a model floor count is whole floors
        // at real floor heights, so it can differ a little from the slot's nominal height)
        if (pl.visH > 0.5f && Mathf.Abs(pl.visH - s.height) > 0.05f)
        {
            s.height = pl.visH;
            bc.center = new Vector3(0f, s.height * 0.5f, 0f);
            bc.size = new Vector3(s.size.x, s.height, s.size.y);
        }
        if (pl.kind == 0)
        {
            // far LOD: the procedural village house of the same footprint and height
            s_lodType = lodType; s_lodAt = s.basePos;
            PlaceholderVisual(s);
            s_lodType = 0;
        }
        else
        {
            // flat roof under the crown (always on; also caps the far-LOD crown box)
            RoofTop(s.basePos, right, fwd, s.size.x * 0.49f, s.size.y * 0.49f, s.height - 0.25f, 0f, s.id * 31 + 7, 0, White);
        }
        s_modelSlots++;
        return true;
    }
    static int s_modelSlots, s_modelRenderers;

    // Bus shelters: candidates collected while parsing lamps (slots may come later
    // in the file), placed after parsing where they clear every building slot.
    struct ShelterCand { public Vector3 pos; public float yaw; }
    static List<ShelterCand> s_shelters;
    static int s_singleLamps;
    const float ShelterHalfW = 1.56f, ShelterHalfD = 0.85f;

    static bool ObbOverlap2D(Vector2 ca, Vector2 ax, float ahx, float ahz, Vector2 cb, Vector2 bx, float bhx, float bhz)
    {
        // separating-axis test for two rectangles (ax/bx = unit local x axes; local z = perpendicular)
        var az = new Vector2(-ax.y, ax.x); var bz = new Vector2(-bx.y, bx.x);
        var d = cb - ca;
        foreach (var L in new[] { ax, az, bx, bz })
        {
            float ra = ahx * Mathf.Abs(Dot2(ax, L)) + ahz * Mathf.Abs(Dot2(az, L));
            float rb = bhx * Mathf.Abs(Dot2(bx, L)) + bhz * Mathf.Abs(Dot2(bz, L));
            if (Mathf.Abs(Dot2(d, L)) > ra + rb) return false;
        }
        return true;
    }
    static float Dot2(Vector2 a, Vector2 b) { return a.x * b.x + a.y * b.y; }

    static int PlaceShelters()
    {
        int placed = 0;
        if (s_shelters == null) return 0;
        foreach (var sc in s_shelters)
        {
            float yr = sc.yaw * Mathf.Deg2Rad;
            var fwd = new Vector3(Mathf.Sin(yr), 0f, Mathf.Cos(yr));
            var right = new Vector3(fwd.z, 0f, -fwd.x);
            var ca = new Vector2(sc.pos.x, sc.pos.z); var ax = new Vector2(right.x, right.z);
            bool clear = true;
            foreach (var s in Slots)
            {
                float sr = s.yawDeg * Mathf.Deg2Rad;
                var sx = new Vector2(Mathf.Cos(sr), -Mathf.Sin(sr));      // slot local +x (right)
                if (ObbOverlap2D(ca, ax, ShelterHalfW + 0.5f, ShelterHalfD + 0.5f, new Vector2(s.basePos.x, s.basePos.z), sx, s.size.x * 0.5f, s.size.y * 0.5f))
                { clear = false; break; }
            }
            if (!clear) continue;
            PlaceProp("shelter", sc.pos, sc.yaw, 1f);
            // back panel blocks; the open front and the bench stay walkable
            ColBox(Bucket.ColProp, sc.pos - fwd * 0.78f + Vector3.up * 1.25f, right, fwd, ShelterHalfW, 1.25f, 0.06f);
            placed++;
        }
        return placed;
    }

    // ---------------------------------------------------------------- parsing helpers
    static float F(string s) { return float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture); }
    static int I(string s) { return int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture); }

    struct DeckPt { public Vector3 p; public float wl, wr, bot; public int flags; }

    // ================================================================ BUILD
    public static BuildResult BuildCity(Transform parent)
    {
        var res = new BuildResult();
        s_res = res;
        s_acc = new Dictionary<long, Acc>();
        Slots.Clear();
        var root = new GameObject("Shenzhen");
        root.transform.SetParent(parent, false);
        res.root = root;

        var ta = Resources.Load<TextAsset>("Shenzhen/sz_layout");
        if (ta == null)
        {
            Debug.LogError("SHENZHEN layout missing: Resources/Shenzhen/sz_layout");
            res.layoutMissing = true;
        }
        BuildMaterials();
        LoadProps();
        s_lodCells = new Dictionary<long, LodCell>();
        s_lodType = 0;
        s_modelSlots = 0; s_modelRenderers = 0;
        LoadBuildings();
        s_shelters = new List<ShelterCand>();
        s_singleLamps = 0;

        float ex0 = -1063f, ez0 = -1013f, ex1 = 1063f, ez1 = 793f;
        var slotsRoot = new GameObject("BuildingSlots");
        slotsRoot.transform.SetParent(root.transform, false);
        List<DeckPt> deck = null; int deckLeft = 0; bool deckCentre = false;
        if (ta != null)
        {
            var lines = ta.text.Split('\n');
            foreach (var raw in lines)
            {
                if (raw.Length < 2 || raw[0] == '#') continue;
                var line = raw.TrimEnd('\r');
                var p = line.Split(' ');
                try
                {
                    switch (p[0])
                    {
                        case "E": ex0 = F(p[1]); ez0 = F(p[2]); ex1 = F(p[3]); ez1 = F(p[4]); break;
                        case "G": AsphaltQuad(p); break;
                        case "B": Platform(p); break;
                        case "D":
                            deckLeft = I(p[2]); deckCentre = p[3] == "1";
                            deck = new List<DeckPt>(deckLeft);
                            break;
                        case "p":
                            deck.Add(new DeckPt { p = new Vector3(F(p[1]), F(p[2]), F(p[3])), wl = F(p[4]), wr = F(p[5]), bot = F(p[6]), flags = I(p[7]) });
                            if (--deckLeft == 0) { Deck(deck, deckCentre); res.decks++; deck = null; }
                            break;
                        case "P": Pier(p); res.piers++; break;
                        case "M": Marking(p); res.markings++; break;
                        case "W": Barrier(p); break;
                        case "S": Slot(p, slotsRoot.transform, res); break;
                        case "T": Tree(p); res.trees++; break;
                        case "L": Lamp(p); res.lamps++; break;
                        case "K": Signal(p); break;
                        case "N": Gantry(p); break;
                        case "X": Skyline(p); break;
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning("SHENZHEN layout line skipped: '" + line + "' " + e.Message);
                }
            }
        }

        int shelters = PlaceShelters();
        s_shelters = null;

        // ---- ground: one big drivable slab (y = 0) + grass visual to the horizon
        var ground = new GameObject("SZ_GroundSlab");
        ground.layer = LayerGround;
        ground.transform.SetParent(root.transform, false);
        var gcol = ground.AddComponent<BoxCollider>();
        gcol.center = new Vector3((ex0 + ex1) * 0.5f, -0.5f, (ez0 + ez1) * 0.5f);
        gcol.size = new Vector3(ex1 - ex0 + 200f, 1f, ez1 - ez0 + 200f);
        res.groundColliderIds.Add(gcol.GetInstanceID());
        res.colliders++;
        BuildGrassPlane(root.transform, res);

        // ---- emit merged meshes per chunk/bucket
        var culler = root.AddComponent<ShenzhenCuller>();
        int chunkObjs = 0;
        foreach (var kv in s_acc)
        {
            var b = (Bucket)(int)(kv.Key & 0xff);
            var a = kv.Value;
            if (a.t.Count == 0) continue;
            var mesh = Reg(new Mesh());
            mesh.name = "SZ_" + b + (((kv.Key >> 40) & 3) != 0 ? "Far" : "") + "_" + chunkObjs;
            if (a.v.Count > 65000) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.SetVertices(a.v);
            mesh.SetNormals(a.n);
            mesh.SetUVs(0, a.uv);
            mesh.SetColors(a.c);
            mesh.SetTriangles(a.t, 0);
            mesh.RecalculateBounds();
            var go = new GameObject(mesh.name);
            go.transform.SetParent(root.transform, false);
            chunkObjs++;
            res.triangles += a.t.Count / 3;
            bool isCol = b == Bucket.ColStreet || b == Bucket.ColProp || b == Bucket.ColStruct;
            if (isCol)
            {
                go.layer = b == Bucket.ColStreet ? LayerGround : (b == Bucket.ColProp ? LayerProp : LayerBuilding);
                var mc = go.AddComponent<MeshCollider>();
                mc.sharedMesh = mesh;
                if (b == Bucket.ColStreet) res.groundColliderIds.Add(mc.GetInstanceID());
                res.colliders++;
                continue;
            }
            go.layer = b == Bucket.Foliage ? LayerFoliage : 0;
            // normal maps need tangents; every render bucket carries UVs
            if (b != Bucket.Detail && b != Bucket.Emissive) mesh.RecalculateTangents();
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = s_mats[(int)b];
            // shadow casters: buildings, structures, trees, poles. Flat ground layers
            // and small clutter do not cast (mobile shadow-map budget).
            bool flat = b == Bucket.Asphalt || b == Bucket.MarkWhite || b == Bucket.MarkYellow || b == Bucket.Paving || b == Bucket.Plaza
                     || b == Bucket.Tactile || b == Bucket.Curb || b == Bucket.Grass || b == Bucket.Yard || b == Bucket.Roof;
            bool noShadow = flat || b == Bucket.Detail || b == Bucket.Emissive || b == Bucket.Glass;
            mr.shadowCastingMode = noShadow ? UnityEngine.Rendering.ShadowCastingMode.Off : UnityEngine.Rendering.ShadowCastingMode.On;
            mr.receiveShadows = b != Bucket.Glass && b != Bucket.Emissive;
            // the city-wide reflection probe (ShenzhenLook) feeds glass and wet-ish ground
            mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbesAndSkybox;
            res.meshObjects++;
            // render-only mesh: drop the CPU copy after upload (colliders keep theirs)
            mesh.UploadMeshData(true);
            int lodT = (int)((kv.Key >> 40) & 3);
            LodCell lodCell;
            if (lodT != 0 && s_lodCells.TryGetValue(kv.Key & ~0xFFL, out lodCell)) lodCell.far.Add(mr);
            else if (b == Bucket.MarkWhite || b == Bucket.MarkYellow) culler.Add(mr, MarkCull);
            else if (b == Bucket.Props || b == Bucket.Emissive) culler.Add(mr, PropCull);
            else if (b == Bucket.Detail || b == Bucket.Foliage || b == Bucket.Metal) culler.Add(mr, DetailCull);
        }
        foreach (var lc in s_lodCells.Values)
            culler.AddLod(lc.bounds, lc.near, lc.far, lc.dist);
        res.slots = Slots.Count;
        s_acc = null;
        s_res = null;
        s_lodCells = null;
        s_bldMeshes = null;
        s_bldPlace = null;
        Debug.Log($"SHENZHEN_WORLD meshes={res.meshObjects} tris={res.triangles} colliders={res.colliders} groundCols={res.groundColliderIds.Count} " +
                  $"slots={res.slots} decks={res.decks} piers={res.piers} markings={res.markings} trees={res.trees} lamps={res.lamps} shelters={shelters} flat={s_flat} " +
                  $"modelSlots={s_modelSlots} modelRenderers={s_modelRenderers}");
        return res;
    }

    static void BuildGrassPlane(Transform parent, BuildResult res)
    {
        // same grass material as the verges (world UV in metres, 2.5 m tile, macro variation)
        var m = s_mats[(int)Bucket.Grass];
        const float H = 4000f;
        var mesh = Reg(new Mesh());
        mesh.name = "SZ_grass_plane";
        mesh.SetVertices(new List<Vector3> { new Vector3(-H, 0f, -H), new Vector3(-H, 0f, H), new Vector3(H, 0f, H), new Vector3(H, 0f, -H) });
        mesh.SetNormals(new List<Vector3> { Vector3.up, Vector3.up, Vector3.up, Vector3.up });
        float u = H;
        mesh.SetUVs(0, new List<Vector2> { new Vector2(-u, -u), new Vector2(-u, u), new Vector2(u, u), new Vector2(u, -u) });
        mesh.SetTriangles(new List<int> { 0, 1, 2, 0, 2, 3 }, 0);   // clockwise seen from above
        mesh.RecalculateBounds();
        mesh.RecalculateTangents();
        var go = new GameObject("SZ_grass_plane");
        go.transform.SetParent(parent, false);
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        var mr = go.AddComponent<MeshRenderer>();
        mr.sharedMaterial = m;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        res.meshObjects++;
    }

    // ---------------------------------------------------------------- ground asphalt (visual only; slab collides)
    static void AsphaltQuad(string[] p)
    {
        var a = new Vector3(F(p[1]), 0f, F(p[2]));
        var b = new Vector3(F(p[3]), 0f, F(p[4]));
        var c = new Vector3(F(p[5]), 0f, F(p[6]));
        var d = new Vector3(F(p[7]), 0f, F(p[8]));
        var white = new Color32(255, 255, 255, 255);
        // subdivide long quads (<= 48 m cells) so each piece lands in its own
        // chunk: tighter bounds -> frustum culling works, no 2 km triangles
        float lu = Mathf.Max((b - a).magnitude, (c - d).magnitude), lv = Mathf.Max((d - a).magnitude, (c - b).magnitude);
        int nu = Mathf.Clamp(Mathf.CeilToInt(lu / 48f), 1, 64), nv = Mathf.Clamp(Mathf.CeilToInt(lv / 48f), 1, 64);
        for (int i = 0; i < nu; i++)
            for (int j = 0; j < nv; j++)
            {
                float u0 = (float)i / nu, u1 = (float)(i + 1) / nu, v0 = (float)j / nv, v1 = (float)(j + 1) / nv;
                Quad(Bucket.Asphalt, Bil(a, b, c, d, u0, v0), Bil(a, b, c, d, u1, v0), Bil(a, b, c, d, u1, v1), Bil(a, b, c, d, u0, v1), Vector3.up, white);
            }
    }

    static Vector3 Bil(Vector3 a, Vector3 b, Vector3 c, Vector3 d, float u, float v)
    {
        var ab = a + (b - a) * u;
        var dc = d + (c - d) * u;
        return ab + (dc - ab) * v;
    }

    // ---------------------------------------------------------------- raised platforms (blocks, medians, sidewalks)
    static List<Vector2> RoundRect(float cx, float cz, float hx, float hz, float[] r, int seg)
    {
        var pts = new List<Vector2>(4 * (seg + 1));
        // corners NE, NW, SW, SE -> counter-clockwise (x east right, z north up)
        float[] ccx = { cx + hx - r[0], cx - hx + r[1], cx - hx + r[2], cx + hx - r[3] };
        float[] ccz = { cz + hz - r[0], cz + hz - r[1], cz - hz + r[2], cz - hz + r[3] };
        for (int k = 0; k < 4; k++)
        {
            float a0 = k * 90f;
            for (int i = 0; i <= seg; i++)
            {
                float ang = (a0 + 90f * i / seg) * Mathf.Deg2Rad;
                pts.Add(new Vector2(ccx[k] + r[k] * Mathf.Cos(ang), ccz[k] + r[k] * Mathf.Sin(ang)));
            }
        }
        return pts;
    }

    static void Platform(string[] p)
    {
        int kind = I(p[1]);
        float cx = F(p[2]), cz = F(p[3]), hx = F(p[4]), hz = F(p[5]), h = F(p[6]), s = F(p[7]);
        var r = new[] { F(p[8]), F(p[9]), F(p[10]), F(p[11]) };
        for (int k = 0; k < 4; k++) r[k] = Mathf.Min(r[k], Mathf.Min(hx, hz) - 0.01f);
        const int seg = 5;
        var outer = RoundRect(cx, cz, hx, hz, r, seg);
        // asphalt fill between each rounded corner and the square road corner
        // (exact, so no asphalt is ever drawn underneath the raised platform)
        {
            float[] sx = { 1f, -1f, -1f, 1f }, sz = { 1f, 1f, -1f, -1f };
            for (int k = 0; k < 4; k++)
            {
                if (r[k] < 0.05f) continue;
                var corner = new Vector3(cx + sx[k] * hx, 0f, cz + sz[k] * hz);
                for (int i = 0; i < seg; i++)
                {
                    var a = outer[k * (seg + 1) + i]; var b = outer[k * (seg + 1) + i + 1];
                    Tri(Bucket.Asphalt, corner, new Vector3(a.x, 0f, a.y), new Vector3(b.x, 0f, b.y), Vector3.up, White);
                }
            }
        }
        int seed = Mathf.RoundToInt(cx * 7f + cz * 13f);
        // groups: curb band (granite) | sidewalk pavers | tactile guide strip | fill (plaza / grass / yard)
        Bucket curbB = s_flat ? Bucket.Concrete : Bucket.Curb;
        Bucket pavB = s_flat ? Bucket.Concrete : Bucket.Paving;
        Bucket fillB = s_flat ? Bucket.Concrete : (kind == 1 ? Bucket.Grass : (kind == 2 ? Bucket.Yard : Bucket.Plaza));
        var fill = Jit(kind == 1 ? ColGrass : (kind == 2 ? ColYard : ColPlaza), seed, 0.05f);
        var paving = Jit(ColPaving, seed + 1, 0.04f);
        int n = outer.Count;
        // insets: curb band 0.25 m, then sidewalk paving to s (with a 0.4 m yellow
        // tactile strip mid-walk on sidewalks >= 3.5 m, clear of the tree/lamp line
        // at 1.2 m), then fill
        var rings = new List<List<Vector2>> { outer };
        var ringB = new List<Bucket>();
        var cols = new List<Color32>();
        var insets = new List<float>(); var insB = new List<Bucket>(); var insC = new List<Color32>();
        if (s > 0.3f)
        {
            insets.Add(0.25f); insB.Add(curbB); insC.Add(ColCurb);
            if (!s_flat && s >= 3.5f && kind == 0)
            {
                float t0 = Mathf.Max(2.0f, s * 0.55f);
                insets.Add(t0); insB.Add(pavB); insC.Add(paving);
                insets.Add(t0 + 0.4f); insB.Add(Bucket.Tactile); insC.Add(White);
            }
            insets.Add(s); insB.Add(pavB); insC.Add(paving);
        }
        else if (s > 0.01f) { insets.Add(s); insB.Add(curbB); insC.Add(ColCurb); }
        for (int q = 0; q < insets.Count; q++)
        {
            float ins = insets[q];
            if (hx - ins < 0.2f || hz - ins < 0.2f) break;
            var rr = new float[4];
            for (int k = 0; k < 4; k++) rr[k] = Mathf.Max(0f, r[k] - ins);
            rings.Add(RoundRect(cx, cz, hx - ins, hz - ins, rr, seg));
            ringB.Add(insB[q]); cols.Add(insC[q]);
        }
        // ring bands
        for (int ri = 0; ri + 1 < rings.Count; ri++)
        {
            var A = rings[ri]; var B = rings[ri + 1];
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                Vector3 a0 = new Vector3(A[i].x, h, A[i].y), a1 = new Vector3(A[j].x, h, A[j].y);
                Vector3 b0 = new Vector3(B[i].x, h, B[i].y), b1 = new Vector3(B[j].x, h, B[j].y);
                Tri(ringB[ri], a0, a1, b1, Vector3.up, cols[ri]);
                Tri(ringB[ri], a0, b1, b0, Vector3.up, cols[ri]);
            }
        }
        // inner fill (convex fan)
        var inner = rings[rings.Count - 1];
        var centre = new Vector3(cx, h, cz);
        bool bare = rings.Count == 1;
        var fc = bare ? (kind == 1 ? fill : paving) : fill;
        var fb = bare ? (kind == 1 ? fillB : pavB) : fillB;
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            Tri(fb, centre, new Vector3(inner[i].x, h, inner[i].y), new Vector3(inner[j].x, h, inner[j].y), Vector3.up, fc);
        }
        // curb faces + collider (top fan + sides)
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            var a = outer[i]; var b = outer[j];
            var d = b - a;
            if (d.sqrMagnitude < 1e-6f) continue;
            var outN = new Vector3(d.y, 0f, -d.x).normalized;
            var p0 = new Vector3(a.x, 0f, a.y); var p1 = new Vector3(b.x, 0f, b.y);
            var p2 = new Vector3(b.x, h, b.y); var p3 = new Vector3(a.x, h, a.y);
            QuadC(curbB, Bucket.ColStreet, p0, p1, p2, p3, outN, ColCurb);
            Tri(Bucket.ColStreet, centre, p3, p2, Vector3.up, ColCurb);
        }
    }

    // ---------------------------------------------------------------- decks (bridges, ramps, loops)
    static void Deck(List<DeckPt> pts, bool centreBarrier)
    {
        int n = pts.Count;
        if (n < 2) return;
        var right = new Vector3[n];
        for (int i = 0; i < n; i++)
        {
            var a = pts[Mathf.Max(0, i - 1)].p; var b = pts[Mathf.Min(n - 1, i + 1)].p;
            var t = new Vector3(b.x - a.x, 0f, b.z - a.z).normalized;
            right[i] = new Vector3(t.z, 0f, -t.x);
        }
        var white = new Color32(255, 255, 255, 255);
        for (int i = 0; i + 1 < n; i++)
        {
            var A = pts[i]; var B = pts[i + 1];
            Vector3 La = A.p - right[i] * A.wl, Ra = A.p + right[i] * A.wr;
            Vector3 Lb = B.p - right[i + 1] * B.wl, Rb = B.p + right[i + 1] * B.wr;
            // driving surface
            Quad(Bucket.Asphalt, La, Ra, Rb, Lb, Vector3.up, white);
            Quad(Bucket.ColStreet, La, Ra, Rb, Lb, Vector3.up, white);
            // skirts (girder sides / embankment retaining walls) down to the bottom line
            Vector3 LaB = new Vector3(La.x, A.bot, La.z), LbB = new Vector3(Lb.x, B.bot, Lb.z);
            Vector3 RaB = new Vector3(Ra.x, A.bot, Ra.z), RbB = new Vector3(Rb.x, B.bot, Rb.z);
            var outL = -(right[i] + right[i + 1]).normalized; var outR = -outL;
            if (A.p.y - A.bot > 0.02f || B.p.y - B.bot > 0.02f)
            {
                QuadC(Bucket.Concrete, Bucket.ColStreet, La, Lb, LbB, LaB, outL, ColDeckConcrete);
                QuadC(Bucket.Concrete, Bucket.ColStreet, Ra, Rb, RbB, RaB, outR, ColDeckConcrete);
            }
            // soffit (underside of a viaduct; doubles as the abutment end wall at solid/viaduct changes)
            if (A.bot > 0.05f || B.bot > 0.05f)
            {
                var soffitFacing = -Vector3.up;
                if (Mathf.Abs(A.bot - B.bot) > 0.5f)
                {
                    // abutment end wall: faces the open (viaduct) side
                    var along = B.p - A.p; along.y = 0f; along.Normalize();
                    soffitFacing = A.bot > B.bot ? -along : along;
                }
                QuadC(Bucket.Concrete, Bucket.ColStreet, LaB, RaB, RbB, LbB, soffitFacing, ColDeckConcrete);
            }
            // parapets (concrete, 1.10 m, 0.5 m thick, outer face flush with the skirt)
            if ((A.flags & 1) != 0 && (B.flags & 1) != 0)
                Parapet(La, Lb, -right[i], -right[i + 1]);
            if ((A.flags & 2) != 0 && (B.flags & 2) != 0)
                Parapet(Ra, Rb, right[i], right[i + 1]);
            if (centreBarrier && (A.flags & 4) != 0 && (B.flags & 4) != 0)
                Jersey(A.p, B.p, A.p.y, B.p.y, Bucket.Concrete);
        }
    }

    // Concrete parapet along an outer deck edge. eA/eB = edge points, oA/oB = outward unit vectors.
    static void Parapet(Vector3 eA, Vector3 eB, Vector3 oA, Vector3 oB)
    {
        const float H = 1.10f, T = 0.50f, TT = 0.25f;
        Vector3 iA = eA - oA * T, iB = eB - oB * T;            // inner base
        Vector3 tA = eA - oA * (T - TT) + Vector3.up * H, tB = eB - oB * (T - TT) + Vector3.up * H;  // inner top (slight batter)
        Vector3 uA = eA + Vector3.up * H, uB = eB + Vector3.up * H;   // outer top
        var inward = -(oA + oB).normalized;
        QuadC(Bucket.Concrete, Bucket.ColProp, iA, iB, tB, tA, (inward + Vector3.up * 0.2f).normalized, ColParapet);
        QuadC(Bucket.Concrete, Bucket.ColProp, tA, tB, uB, uA, Vector3.up, ColParapet);
        QuadC(Bucket.Concrete, Bucket.ColProp, eA, eB, uB, uA, -inward, ColDeckConcrete);
        // metal handrail on top (Shenzhen viaduct style)
        Vector3 hA = (tA + uA) * 0.5f, hB = (tB + uB) * 0.5f;
        RailBar(hA + Vector3.up * 0.18f, hB + Vector3.up * 0.18f, 0.06f, Bucket.Metal, ColSteel);
    }

    // New-Jersey barrier (0.81 m): base 0.60 wide, top 0.20 wide.
    static void Jersey(Vector3 a, Vector3 b, float ya, float yb, Bucket vis)
    {
        var d = b - a; d.y = 0f;
        if (d.sqrMagnitude < 1e-6f) return;
        d.Normalize();
        var r = new Vector3(d.z, 0f, -d.x);
        float[] hs = { 0f, 0.08f, 0.33f, 0.81f };
        float[] ws = { 0.30f, 0.30f, 0.20f, 0.10f };
        for (int side = -1; side <= 1; side += 2)
        {
            for (int k = 0; k + 1 < hs.Length; k++)
            {
                Vector3 p0 = new Vector3(a.x, ya + hs[k], a.z) + r * side * ws[k];
                Vector3 p1 = new Vector3(b.x, yb + hs[k], b.z) + r * side * ws[k];
                Vector3 p2 = new Vector3(b.x, yb + hs[k + 1], b.z) + r * side * ws[k + 1];
                Vector3 p3 = new Vector3(a.x, ya + hs[k + 1], a.z) + r * side * ws[k + 1];
                QuadC(vis, Bucket.ColProp, p0, p1, p2, p3, (r * side + Vector3.up * 0.3f).normalized, ColParapet);
            }
        }
        Vector3 t0 = new Vector3(a.x, ya + 0.81f, a.z), t1 = new Vector3(b.x, yb + 0.81f, b.z);
        QuadC(vis, Bucket.ColProp, t0 - r * 0.1f, t1 - r * 0.1f, t1 + r * 0.1f, t0 + r * 0.1f, Vector3.up, ColParapet);
    }

    // Square-section bar between two points (visual only).
    static void RailBar(Vector3 a, Vector3 b, float half, Bucket vis, Color32 col)
    {
        var d = b - a;
        float len = d.magnitude;
        if (len < 1e-4f) return;
        var fwd = d / len;
        var flat = new Vector3(fwd.x, 0f, fwd.z);
        var right = flat.sqrMagnitude > 1e-6f ? new Vector3(flat.z, 0f, -flat.x).normalized : Vector3.right;
        var up = Vector3.Cross(fwd, right).normalized;
        if (up.y < 0f) up = -up;
        Vector3 R = right * half, U = up * half;
        Quad(vis, a + U - R, b + U - R, b + U + R, a + U + R, up, col);
        Quad(vis, a - U - R, b - U - R, b - U + R, a - U + R, -up, col);
        Quad(vis, a - U + R, b - U + R, b + U + R, a + U + R, right, col);
        Quad(vis, a - U - R, b - U - R, b + U - R, a + U - R, -right, col);
    }

    // ---------------------------------------------------------------- piers (hammerhead: column + tapered cap)
    static void Pier(string[] p)
    {
        float x = F(p[1]), z = F(p[2]), y0 = F(p[3]), y1 = F(p[4]), yaw = F(p[5]);
        float colAcross = F(p[6]), colAlong = F(p[7]), capW = F(p[8]), capH = F(p[9]);
        var fwd = new Vector3(Mathf.Sin(yaw * Mathf.Deg2Rad), 0f, Mathf.Cos(yaw * Mathf.Deg2Rad));
        var right = new Vector3(fwd.z, 0f, -fwd.x);
        float colTop = y1 - capH;
        if (colTop - y0 < 0.3f) return;
        // chamfered column (octagonal section from the rectangle)
        float hx = colAcross * 0.5f, hz = colAlong * 0.5f, ch = Mathf.Min(hx, hz) * 0.35f;
        var sec = new Vector2[] {
            new Vector2(hx - ch, hz), new Vector2(-hx + ch, hz), new Vector2(-hx, hz - ch), new Vector2(-hx, -hz + ch),
            new Vector2(-hx + ch, -hz), new Vector2(hx - ch, -hz), new Vector2(hx, -hz + ch), new Vector2(hx, hz - ch) };
        var c0 = new Vector3(x, y0, z);
        for (int i = 0; i < sec.Length; i++)
        {
            var a = sec[i]; var b = sec[(i + 1) % sec.Length];
            Vector3 pa = c0 + right * a.x + fwd * a.y, pb = c0 + right * b.x + fwd * b.y;
            var mid = (a + b) * 0.5f;
            var outN = (right * mid.x + fwd * mid.y).normalized;
            QuadC(Bucket.Concrete, Bucket.ColStruct, pa, pb, pb + Vector3.up * (colTop - y0), pa + Vector3.up * (colTop - y0), outN, ColPier);
        }
        // cap: tapered from column width (bottom) to capW (top), depth 2.4 m along the deck
        float bw = hx + 0.3f, tw = Mathf.Max(capW * 0.5f, bw), dz = 1.2f;
        Vector3 cb = new Vector3(x, colTop, z), ct = new Vector3(x, y1, z);
        Vector3[] bot = { cb + right * bw + fwd * dz, cb - right * bw + fwd * dz, cb - right * bw - fwd * dz, cb + right * bw - fwd * dz };
        Vector3[] top = { ct + right * tw + fwd * dz, ct - right * tw + fwd * dz, ct - right * tw - fwd * dz, ct + right * tw - fwd * dz };
        var capCol = Jit(ColPier, (int)(x * 3 + z), 0.03f);
        QuadC(Bucket.Concrete, Bucket.ColStruct, bot[0], bot[1], top[1], top[0], fwd, capCol);
        QuadC(Bucket.Concrete, Bucket.ColStruct, bot[2], bot[3], top[3], top[2], -fwd, capCol);
        QuadC(Bucket.Concrete, Bucket.ColStruct, bot[1], bot[2], top[2], top[1], (-right - Vector3.up * 0.5f).normalized, capCol);
        QuadC(Bucket.Concrete, Bucket.ColStruct, bot[3], bot[0], top[0], top[3], (right - Vector3.up * 0.5f).normalized, capCol);
        QuadC(Bucket.Concrete, Bucket.ColStruct, bot[0], bot[1], bot[2], bot[3], -Vector3.up, capCol);
        // bearing pads
        for (int s = -1; s <= 1; s += 2)
            Box(Bucket.Detail, NoCol, ct + right * (tw * 0.6f * s) + Vector3.up * 0.08f, right, fwd, 0.4f, 0.08f, 0.4f, ColDarkSteel);
    }

    // ---------------------------------------------------------------- road markings (thin quads, polygon offset)
    static void Marking(string[] p)
    {
        int color = I(p[1]);
        float w = F(p[2]);
        var a = new Vector3(F(p[3]), F(p[4]) + 0.012f, F(p[5]));
        var b = new Vector3(F(p[6]), F(p[7]) + 0.012f, F(p[8]));
        var d = b - a; d.y = 0f;
        if (d.sqrMagnitude < 1e-6f) return;
        d.Normalize();
        var r = new Vector3(d.z, 0f, -d.x) * (w * 0.5f);
        var col = new Color32(255, 255, 255, 255);
        Quad(color == 1 ? Bucket.MarkYellow : Bucket.MarkWhite, a - r, b - r, b + r, a + r, Vector3.up, col);
    }

    // ---------------------------------------------------------------- ground barriers / walls / fences
    static void Barrier(string[] p)
    {
        int type = I(p[1]);
        var a = new Vector3(F(p[2]), F(p[3]), F(p[4]));
        var b = new Vector3(F(p[5]), F(p[6]), F(p[7]));
        var d = b - a; d.y = 0f;
        float len = d.magnitude;
        if (len < 0.1f) return;
        var fwd = d / len;
        var right = new Vector3(fwd.z, 0f, -fwd.x);
        switch (type)
        {
            case 0: // jersey, in pieces so long runs stay inside their chunk
                {
                    int segs = Mathf.Max(1, Mathf.CeilToInt(len / 50f));
                    for (int i = 0; i < segs; i++)
                        Jersey(Vector3.Lerp(a, b, (float)i / segs), Vector3.Lerp(a, b, (float)(i + 1) / segs), a.y, a.y, Bucket.Concrete);
                    break;
                }
            case 1: // W-beam: posts every 4 m + double-wave beam band 0.45..0.76
                {
                    int posts = Mathf.Max(1, Mathf.FloorToInt(len / 4f));
                    for (int i = 0; i <= posts; i++)
                    {
                        var q = Vector3.Lerp(a, b, (float)i / posts);
                        Box(Bucket.Metal, NoCol, q + right * 0.18f + Vector3.up * 0.37f, right, fwd, 0.075f, 0.37f, 0.075f, ColSteel);
                    }
                    int segs = Mathf.Max(1, Mathf.CeilToInt(len / 40f));
                    for (int i = 0; i < segs; i++)
                    {
                        var q0 = Vector3.Lerp(a, b, (float)i / segs); var q1 = Vector3.Lerp(a, b, (float)(i + 1) / segs);
                        Vector3 l0 = q0 + Vector3.up * 0.45f, l1 = q1 + Vector3.up * 0.45f;
                        Vector3 m0 = q0 - right * 0.05f + Vector3.up * 0.605f, m1 = q1 - right * 0.05f + Vector3.up * 0.605f;
                        Vector3 h0 = q0 + Vector3.up * 0.76f, h1 = q1 + Vector3.up * 0.76f;
                        Quad(Bucket.Metal, l0, l1, m1, m0, -right, ColSteel);
                        Quad(Bucket.Metal, m0, m1, h1, h0, -right, ColSteel);
                        Quad(Bucket.Metal, l0, l1, h1, h0, right, ColSteel);
                        ColBox(Bucket.ColProp, (q0 + q1) * 0.5f + Vector3.up * 0.55f, right, fwd, 0.12f, 0.55f, (q1 - q0).magnitude * 0.5f);
                    }
                    break;
                }
            case 2: // perimeter sound wall 3.0 m, 0.3 m thick, pilasters every 6 m
                {
                    int segs = Mathf.Max(1, Mathf.CeilToInt(len / 60f));
                    for (int i = 0; i < segs; i++)
                    {
                        var q0 = Vector3.Lerp(a, b, (float)i / segs); var q1 = Vector3.Lerp(a, b, (float)(i + 1) / segs);
                        Box(Bucket.Concrete, Bucket.ColProp, (q0 + q1) * 0.5f + Vector3.up * 1.5f, right, fwd, 0.15f, 1.5f, (q1 - q0).magnitude * 0.5f, C(0.70f, 0.69f, 0.66f));
                    }
                    int pil = Mathf.FloorToInt(len / 6f);
                    for (int i = 0; i <= pil; i++)
                        Box(Bucket.Detail, NoCol, Vector3.Lerp(a, b, (float)i / Mathf.Max(1, pil)) + Vector3.up * 1.55f, right, fwd, 0.25f, 1.55f, 0.2f, C(0.62f, 0.61f, 0.58f));
                    break;
                }
            default: // 3 = 1.1 m median pedestrian fence, 4 = 1.8 m lot fence: posts + rails
                {
                    float H = type == 3 ? 1.1f : 1.8f;
                    float step = type == 3 ? 2.5f : 3.0f;
                    int posts = Mathf.Max(1, Mathf.FloorToInt(len / step));
                    var col = type == 3 ? C(0.85f, 0.86f, 0.86f) : C(0.20f, 0.36f, 0.26f);
                    for (int i = 0; i <= posts; i++)
                        Box(Bucket.Metal, NoCol, Vector3.Lerp(a, b, (float)i / posts) + Vector3.up * (H * 0.5f), right, fwd, 0.04f, H * 0.5f, 0.04f, col);
                    int segs = Mathf.Max(1, Mathf.CeilToInt(len / 40f));
                    for (int i = 0; i < segs; i++)
                    {
                        var q0 = Vector3.Lerp(a, b, (float)i / segs); var q1 = Vector3.Lerp(a, b, (float)(i + 1) / segs);
                        foreach (float hh in new[] { 0.15f, H * 0.55f, H - 0.04f })
                            RailBar(q0 + Vector3.up * hh, q1 + Vector3.up * hh, 0.025f, Bucket.Metal, col);
                        if (type == 3)
                        {
                            // see-through median railing: flat balusters every 0.6 m (two faces each)
                            float sl = (q1 - q0).magnitude;
                            int nb = Mathf.Max(1, Mathf.FloorToInt(sl / 0.6f));
                            for (int k = 0; k < nb; k++)
                            {
                                var bq = Vector3.Lerp(q0, q1, (k + 0.5f) / nb);
                                Vector3 b0 = bq - fwd * 0.025f + Vector3.up * 0.15f, b1 = bq + fwd * 0.025f + Vector3.up * 0.15f;
                                Vector3 b2 = b1 + Vector3.up * (H - 0.2f), b3 = b0 + Vector3.up * (H - 0.2f);
                                Quad(Bucket.Metal, b0, b1, b2, b3, right, col);
                                Quad(Bucket.Metal, b0, b1, b2, b3, -right, col);
                            }
                        }
                        else
                        {
                            // 1.8 m lot fence: dark green mesh screen
                            Quad(Bucket.Metal, q0 + Vector3.up * 0.15f, q1 + Vector3.up * 0.15f, q1 + Vector3.up * (H - 0.04f), q0 + Vector3.up * (H - 0.04f), right, col);
                            Quad(Bucket.Metal, q0 + Vector3.up * 0.15f, q1 + Vector3.up * 0.15f, q1 + Vector3.up * (H - 0.04f), q0 + Vector3.up * (H - 0.04f), -right, col);
                        }
                        ColBox(Bucket.ColProp, (q0 + q1) * 0.5f + Vector3.up * (H * 0.5f), right, fwd, 0.05f, H * 0.5f, (q1 - q0).magnitude * 0.5f);
                    }
                    break;
                }
        }
    }

    // ---------------------------------------------------------------- building slots (placeholder volumes)
    static SlotType ParseType(string s)
    {
        switch (s)
        {
            case "highrise": return SlotType.Highrise;
            case "office": return SlotType.Office;
            case "shop": return SlotType.Shop;
            case "residential": return SlotType.Residential;
            default: return SlotType.House;
        }
    }

    static void Slot(string[] p, Transform slotsRoot, BuildResult res)
    {
        int id = I(p[1]);
        var type = ParseType(p[2]);
        float cx = F(p[3]), cz = F(p[4]), w = F(p[5]), d = F(p[6]), yaw = F(p[7]), h = F(p[8]), by = F(p[9]);
        var slot = new BuildingSlot { id = id, type = type, basePos = new Vector3(cx, by, cz), size = new Vector2(w, d), yawDeg = yaw, height = h };
        var go = new GameObject("Slot_" + id.ToString("0000") + "_" + p[2]);
        go.layer = LayerBuilding;
        go.transform.SetParent(slotsRoot, false);
        go.transform.localPosition = slot.basePos;
        go.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
        var bc = go.AddComponent<BoxCollider>();
        bc.center = new Vector3(0f, h * 0.5f, 0f);
        bc.size = new Vector3(w, h, d);
        res.colliders++;
        slot.anchor = go.transform;
        Slots.Add(slot);
        BldPlacement pl;
        if (!s_flat && s_bldPlace != null && s_bldPlace.TryGetValue(id, out pl) && PlaceModel(slot, pl, go, bc))
            return;
        PlaceholderVisual(slot);
    }

    static void PlaceholderVisual(BuildingSlot s)
    {
        if (s_flat) { PlaceholderVisualFlat(s); return; }
        var fwd = new Vector3(Mathf.Sin(s.yawDeg * Mathf.Deg2Rad), 0f, Mathf.Cos(s.yawDeg * Mathf.Deg2Rad));
        var right = new Vector3(fwd.z, 0f, -fwd.x);
        float hw = s.size.x * 0.5f, hd = s.size.y * 0.5f, H = s.height;
        var b = s.basePos;
        int seed = s.id * 31 + 7;
        float uOff = Mathf.Floor(Hash01(seed + 77) * 8f) * 0.125f;
        switch (s.type)
        {
            case SlotType.Highrise:
            case SlotType.Office:
                {
                    // curtain-wall towers: glass lobby to 6 m, facade tiers (setbacks on the
                    // tall ones), spandrel band per tier, corner fins, crown + roof plant
                    Bucket fb = s.type == SlotType.Highrise
                        ? (Hash01(seed + 1) < 0.34f ? Bucket.FacT1 : (Hash01(seed + 1) < 0.67f ? Bucket.FacT2 : Bucket.FacT3))
                        : (Hash01(seed + 1) < 0.5f ? Bucket.FacO1 : Bucket.FacO2);
                    float floorH = 3.9f + Hash01(seed + 2) * 0.3f;               // office floor 3.9-4.2 m
                    var tint = Jit(PickC(seed, C(1f, 1f, 1f), C(0.94f, 0.97f, 1f), C(1f, 0.98f, 0.95f)), seed, 0.05f);
                    var frame = Jit(C(0.86f, 0.86f, 0.85f), seed + 3, 0.05f);
                    float[] tierTop = H > 450f ? new[] { 0.55f, 0.82f, 0.95f } : (H > 220f ? new[] { 0.72f, 0.96f } : new[] { 0.97f });
                    float[] tierScale = H > 450f ? new[] { 1f, 0.86f, 0.70f } : (H > 220f ? new[] { 1f, 0.84f } : new[] { 1f });
                    const float LobbyH = ShopGroundH;
                    float y = 0f;
                    for (int k = 0; k < tierTop.Length; k++)
                    {
                        float top = tierTop[k] * H;
                        float sx = hw * tierScale[k], sz = hd * tierScale[k];
                        if (k == 0)
                        {
                            // lobby: glass doors/windows (lower part of the shopfront tile) recessed
                            // 1.2 m under the tower, 4.1-6 m fascia band with its soffit
                            BandPrism(Bucket.Store2, b, right, fwd, sx - 1.2f, sz - 1.2f, 0f, StoreSignY, StoreTileW, StoreTileH, 6f, 0f, uOff, White);
                            // (lobby 0-5.5 m: glass/doors 0-4.1 m, fascia 4.1-5.5 m)
                            Box(Bucket.Concrete, NoCol, b + Vector3.up * ((StoreSignY + LobbyH) * 0.5f), right, fwd, sx + 0.1f, (LobbyH - StoreSignY) * 0.5f, sz + 0.1f, frame, true);
                            y = LobbyH;
                        }
                        float bodyTop = top - 1.2f;
                        if (bodyTop > y + 0.5f)
                            FacadePrism(fb, floorH, b, right, fwd, sx, sz, y, bodyTop, LobbyH, uOff, tint);
                        Box(Bucket.Concrete, NoCol, b + Vector3.up * (bodyTop + 0.6f), right, fwd, sx + 0.15f, 0.6f, sz + 0.15f, frame);
                        for (int c = 0; c < 4; c++)
                        {
                            float fx = (c == 0 || c == 3) ? sx : -sx, fz = (c < 2) ? sz : -sz;
                            Box(Bucket.Concrete, NoCol, b + right * fx + fwd * fz + Vector3.up * ((y + bodyTop) * 0.5f), right, fwd, 0.35f, (bodyTop - y) * 0.5f, 0.35f, frame);
                        }
                        y = top;
                    }
                    float last = tierScale[tierScale.Length - 1];
                    float crownH = Mathf.Max(1.0f, H - y);
                    float chx = hw * last * 0.55f, chz = hd * last * 0.55f;
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * (y + crownH * 0.5f), right, fwd, chx, crownH * 0.5f, chz, frame);
                    RoofTop(b, right, fwd, chx, chz, y + crownH, 1.1f, seed, 4, frame);
                    if (H > 300f)
                        Box(Bucket.Metal, NoCol, b + Vector3.up * (H + 18f), right, fwd, 0.6f, 15f, 0.6f, ColSteel);
                    break;
                }
            case SlotType.Shop:
                {
                    // shop row: 0-5.5 m shopfronts (doors/glass 0-4.1 m, sign band 4.1-5.5 m),
                    // 1.1 m canopy at 4.1 m, residential facade above with whole floors, parapet + roof
                    const float GroundH = ShopGroundH;
                    ShopRow(b, right, fwd, hw, hd, GroundH, 6f, seed, 15);
                    Box(Bucket.Metal, NoCol, b + Vector3.up * (StoreSignY + 0.07f), right, fwd, hw + 1.1f, 0.07f, hd + 1.1f, C(0.42f, 0.43f, 0.44f), true);
                    float hu = Hash01(seed + 4);
                    var upB = hu < 0.3f ? Bucket.FacR1 : (hu < 0.5f ? Bucket.FacR2 : (hu < 0.65f ? Bucket.FacH : MonsterBucket(seed)));
                    var tint = Jit(PickC(seed, C(1f, 1f, 1f), C(1f, 0.96f, 0.90f), C(0.95f, 0.95f, 0.97f)), seed, 0.05f);
                    const float Parapet = 0.9f;
                    float avail = H - GroundH - Parapet;
                    float roofY = GroundH;
                    if (avail >= 2.6f)
                    {
                        float fh0 = upB == Bucket.FacH ? 3.0f : 2.95f;
                        int nF = Mathf.Max(1, Mathf.RoundToInt(avail / fh0));
                        float fh = avail / nF;
                        roofY = GroundH + nF * fh;
                        if (IsMonster(upB)) MonsterPrism(upB, fh, b, right, fwd, hw, hd, GroundH, roofY, GroundH, uOff, tint);
                        else FacadePrism(upB, fh, b, right, fwd, hw, hd, GroundH, roofY, GroundH, uOff, tint);
                    }
                    RoofTop(b, right, fwd, hw, hd, roofY, Mathf.Max(0.3f, H - roofY), seed, Mathf.Clamp(Mathf.RoundToInt(hw * hd / 150f), 1, 14), tint);
                    break;
                }
            case SlotType.Residential:
                {
                    // residential tower: 4.5 m lobby, 2.95 m floors, balconies on the
                    // front (-fwd) and back faces, parapet, stair/lift house on the roof
                    const float LobbyH = 4.5f, Parapet = 1.2f;
                    float hr = Hash01(seed + 4);
                    // ~70 % Hong Kong style estates (monster-building facades), the rest modern
                    var upB = hr < 0.15f ? Bucket.FacR1 : (hr < 0.3f ? Bucket.FacR2 : MonsterBucket(seed));
                    bool monster = IsMonster(upB);
                    var tint = Jit(PickC(seed, C(1f, 1f, 1f), C(1f, 0.95f, 0.88f), C(0.94f, 0.96f, 1f), C(1f, 0.97f, 0.92f)), seed, 0.04f);
                    var baseC = Jit(C(0.80f, 0.78f, 0.74f), seed + 9, 0.04f);
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * (LobbyH * 0.5f), right, fwd, hw, LobbyH * 0.5f, hd, baseC);
                    // entrance glass on the front face
                    {
                        Vector3 c, t, n; float halfW;
                        FaceFrame(1, b, right, fwd, hw, hd, out c, out t, out n, out halfW);
                        float ew = Mathf.Min(6f, halfW);
                        Wall(Bucket.Store2, c + n * 0.03f, t, n, -ew, ew, 0f, 3.4f, 0f, ew / 6f, 0f, 3.4f / StoreTileH, White);
                    }
                    int nF = Mathf.Max(1, Mathf.RoundToInt((H - LobbyH - Parapet) / 2.95f));
                    float fh = (H - LobbyH - Parapet) / nF;
                    if (fh < 2.5f) { nF = Mathf.Max(1, nF - 1); fh = (H - LobbyH - Parapet) / nF; }
                    float roofY = LobbyH + nF * fh;
                    if (monster) MonsterPrism(upB, fh, b, right, fwd, hw, hd, LobbyH, roofY, LobbyH, uOff, tint);
                    else FacadePrism(upB, fh, b, right, fwd, hw, hd, LobbyH, roofY, LobbyH, uOff, tint);
                    var slab = Jit(C(0.90f, 0.89f, 0.87f), seed + 11, 0.03f);
                    var rail = C(0.55f, 0.60f, 0.62f);
                    // the estate photos carry their own balconies; modern blocks get slab balconies
                    for (int k = 1; k < (monster ? 0 : nF); k++)
                    {
                        float fy = LobbyH + k * fh;
                        for (int side = 0; side < 2; side++)
                        {
                            var o = side == 0 ? -fwd : fwd;
                            for (int g = -1; g <= 1; g += 2)
                            {
                                var bc = b + o * (hd + 0.7f) + right * (g * hw * 0.5f) + Vector3.up * (fy + 0.06f);
                                Box(Bucket.Concrete, NoCol, bc, right, fwd, hw * 0.38f, 0.06f, 0.7f, slab, true);
                                // glass/steel railing on the slab edge (two-sided panel)
                                Vector3 r0 = bc + o * 0.66f - right * (hw * 0.38f) + Vector3.up * 0.06f, r1 = bc + o * 0.66f + right * (hw * 0.38f) + Vector3.up * 0.06f;
                                Quad(Bucket.Metal, r0, r1, r1 + Vector3.up * 1.05f, r0 + Vector3.up * 1.05f, o, rail);
                                Quad(Bucket.Metal, r0, r1, r1 + Vector3.up * 1.05f, r0 + Vector3.up * 1.05f, -o, rail);
                            }
                        }
                    }
                    RoofTop(b, right, fwd, hw, hd, roofY, H - roofY, seed, 3, baseC);
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * (roofY + 1.6f), right, fwd, hw * 0.3f, 1.6f, hd * 0.4f, baseC);
                    break;
                }
            default:
                {
                    // village house (农民房): 3.0 m floors; street side (-fwd) ground floor is
                    // a small shop or a roller shutter, tiled facade with windows/AC units above
                    const float Parapet = 0.9f;
                    var tint = Jit(PickC(seed, C(1f, 1f, 1f), C(1f, 0.94f, 0.86f), C(0.96f, 0.88f, 0.82f), C(0.90f, 0.93f, 0.95f), C(1f, 0.96f, 0.84f)), seed, 0.05f);
                    int nF = Mathf.Max(1, Mathf.RoundToInt((H - Parapet) / 3.0f));
                    float fh = (H - Parapet) / nF;
                    float roofY = nF * fh;
                    if (nF > 1)
                    {
                        bool shop = Hash01(seed + 5) < 0.35f;
                        if (shop) ShopRow(b, right, fwd, hw, hd, fh, 3.5f, seed, 1 << 1);
                        else
                        {
                            Vector3 c, t, n; float halfW;
                            FaceFrame(1, b, right, fwd, hw, hd, out c, out t, out n, out halfW);
                            Wall(Bucket.Shutter, c, t, n, -halfW, halfW, 0f, fh, 0f, Mathf.Max(1f, Mathf.Round(2f * halfW / ShutterTile)), 0f, fh / ShutterTile, Jit(White, seed + 6, 0.05f));
                        }
                        FacadePrism(Bucket.FacH, fh, b, right, fwd, hw, hd, fh, roofY, 0f, uOff, tint, 1 << 1);
                        FacadePrism(Bucket.FacH, fh, b, right, fwd, hw, hd, 0f, roofY, 0f, uOff, tint, 15 & ~(1 << 1));
                    }
                    else FacadePrism(Bucket.FacH, fh, b, right, fwd, hw, hd, 0f, roofY, 0f, uOff, tint);
                    RoofTop(b, right, fwd, hw, hd, roofY, H - roofY, seed, 0, tint);
                    // roof water tank / stair house
                    if (Hash01(seed) > 0.4f)
                        Box(Bucket.Metal, NoCol, b + right * (hw * 0.4f) + Vector3.up * (roofY + 1.1f), right, fwd, 1.0f, 1.1f, 1.2f, C(0.86f, 0.88f, 0.90f));
                    break;
                }
        }
    }

    // batch-1 look (fallback)
    static void PlaceholderVisualFlat(BuildingSlot s)
    {
        var fwd = new Vector3(Mathf.Sin(s.yawDeg * Mathf.Deg2Rad), 0f, Mathf.Cos(s.yawDeg * Mathf.Deg2Rad));
        var right = new Vector3(fwd.z, 0f, -fwd.x);
        float hw = s.size.x * 0.5f, hd = s.size.y * 0.5f, H = s.height;
        var b = s.basePos;
        int seed = s.id * 31 + 7;
        switch (s.type)
        {
            case SlotType.Highrise:
            case SlotType.Office:
                {
                    var glass = s.type == SlotType.Highrise
                        ? Jit(PickC(seed, C(0.36f, 0.46f, 0.55f), C(0.40f, 0.48f, 0.50f), C(0.30f, 0.38f, 0.46f), C(0.48f, 0.50f, 0.52f)), seed, 0.06f)
                        : Jit(PickC(seed, C(0.42f, 0.50f, 0.56f), C(0.52f, 0.54f, 0.55f), C(0.36f, 0.44f, 0.48f)), seed, 0.06f);
                    var frame = Jit(C(0.74f, 0.74f, 0.73f), seed + 3, 0.05f);
                    float[] tierTop = H > 450f ? new[] { 0.55f, 0.82f, 0.95f } : (H > 220f ? new[] { 0.72f, 0.96f } : new[] { 0.97f });
                    float[] tierScale = H > 450f ? new[] { 1f, 0.86f, 0.70f } : (H > 220f ? new[] { 1f, 0.84f } : new[] { 1f });
                    float y = 0f;
                    for (int k = 0; k < tierTop.Length; k++)
                    {
                        float top = tierTop[k] * H;
                        float sx = hw * tierScale[k], sz = hd * tierScale[k];
                        if (k == 0)
                        {
                            Box(Bucket.Glass, NoCol, b + Vector3.up * 3.0f, right, fwd, sx - 1.5f, 3.0f, sz - 1.5f, C(0.20f, 0.22f, 0.24f));
                            Box(Bucket.Concrete, NoCol, b + Vector3.up * 6.3f, right, fwd, sx + 0.6f, 0.3f, sz + 0.6f, frame);
                            y = 6.6f;
                        }
                        float bodyTop = top - 1.2f;
                        if (bodyTop > y + 0.5f)
                            Box(Bucket.Glass, NoCol, b + Vector3.up * ((y + bodyTop) * 0.5f), right, fwd, sx, (bodyTop - y) * 0.5f, sz, glass);
                        Box(Bucket.Concrete, NoCol, b + Vector3.up * (bodyTop + 0.6f), right, fwd, sx + 0.15f, 0.6f, sz + 0.15f, frame);
                        for (int c = 0; c < 4; c++)
                        {
                            float fx = (c == 0 || c == 3) ? sx : -sx, fz = (c < 2) ? sz : -sz;
                            Box(Bucket.Concrete, NoCol, b + right * fx + fwd * fz + Vector3.up * ((y + bodyTop) * 0.5f), right, fwd, 0.35f, (bodyTop - y) * 0.5f, 0.35f, frame);
                        }
                        y = top;
                    }
                    float last = tierScale[tierScale.Length - 1];
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * (y + (H - y) * 0.5f), right, fwd, hw * last * 0.55f, Mathf.Max(0.5f, (H - y) * 0.5f), hd * last * 0.55f, frame);
                    Box(Bucket.Detail, NoCol, b + Vector3.up * (H + 1.5f), right, fwd, hw * last * 0.25f, 1.5f, hd * last * 0.2f, C(0.55f, 0.56f, 0.56f));
                    if (H > 300f)
                        Box(Bucket.Metal, NoCol, b + Vector3.up * (H + 18f), right, fwd, 0.6f, 15f, 0.6f, ColSteel);
                    break;
                }
            case SlotType.Shop:
                {
                    var clad = Jit(PickC(seed, C(0.78f, 0.74f, 0.66f), C(0.70f, 0.70f, 0.70f), C(0.62f, 0.58f, 0.52f), C(0.82f, 0.80f, 0.76f)), seed, 0.05f);
                    Box(Bucket.Glass, NoCol, b + Vector3.up * 2.4f, right, fwd, hw - 0.8f, 2.4f, hd - 0.8f, C(0.24f, 0.27f, 0.29f));
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * 5.0f, right, fwd, hw + 1.2f, 0.25f, hd + 1.2f, C(0.30f, 0.31f, 0.32f));
                    if (H > 5.5f)
                        Box(Bucket.Concrete, NoCol, b + Vector3.up * (5.25f + (H - 5.25f) * 0.5f), right, fwd, hw, (H - 5.25f) * 0.5f, hd, clad);
                    for (float fy = 7.2f; fy < H - 2.0f; fy += 4.5f)
                        Box(Bucket.Glass, NoCol, b + Vector3.up * fy, right, fwd, hw + 0.05f, 0.9f, hd + 0.05f, C(0.22f, 0.26f, 0.30f));
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * (H + 0.5f), right, fwd, hw, 0.5f, hd, clad);
                    break;
                }
            case SlotType.Residential:
                {
                    var tile = Jit(PickC(seed, C(0.86f, 0.84f, 0.80f), C(0.80f, 0.74f, 0.66f), C(0.76f, 0.78f, 0.80f), C(0.84f, 0.78f, 0.72f)), seed, 0.04f);
                    var win = C(0.26f, 0.30f, 0.33f);
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * (H * 0.5f), right, fwd, hw, H * 0.5f, hd, tile);
                    for (float fy = 5.6f; fy < H - 4.0f; fy += 2.95f)
                    {
                        Box(Bucket.Glass, NoCol, b + Vector3.up * fy, right, fwd, hw * 0.92f, 0.65f, hd + 0.04f, win);
                        Box(Bucket.Detail, NoCol, b - fwd * (hd + 0.7f) + Vector3.up * (fy - 1.0f), right, fwd, hw * 0.7f, 0.09f, 0.7f, tile);
                    }
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * (H + 0.6f), right, fwd, hw * 0.3f, 1.8f, hd * 0.4f, tile);
                    break;
                }
            default:
                {
                    var wall = Jit(PickC(seed, C(0.90f, 0.88f, 0.84f), C(0.84f, 0.76f, 0.66f), C(0.80f, 0.70f, 0.64f), C(0.74f, 0.76f, 0.74f), C(0.88f, 0.82f, 0.70f)), seed, 0.05f);
                    Box(Bucket.Detail, NoCol, b + Vector3.up * (H * 0.5f), right, fwd, hw, H * 0.5f, hd, wall);
                    Box(Bucket.Detail, NoCol, b - fwd * (hd + 0.02f) + Vector3.up * 1.2f, right, fwd, Mathf.Min(1.6f, hw * 0.5f), 1.2f, 0.03f, C(0.35f, 0.33f, 0.30f));
                    for (float fy = 4.4f; fy < H - 1.0f; fy += 3.0f)
                        Box(Bucket.Detail, NoCol, b + Vector3.up * fy, right, fwd, hw * 0.8f, 0.6f, hd + 0.04f, C(0.24f, 0.28f, 0.31f));
                    if (Hash01(seed) > 0.4f)
                        Box(Bucket.Detail, NoCol, b + right * (hw * 0.4f) + Vector3.up * (H + 1.1f), right, fwd, 1.0f, 1.1f, 1.2f, C(0.80f, 0.82f, 0.84f));
                    break;
                }
        }
    }

    static Color32 PickC(int seed, params Color32[] opts) { return opts[Mathf.Min(opts.Length - 1, (int)(Hash01(seed + 101) * opts.Length))]; }

    // ---------------------------------------------------------------- street furniture
    // Tree billboards (Tools/shenzhen/bake_trees.py, trees_meta.json): atlas of four
    // 512 px tiles [jacaranda front | side | island tree front | side]; a tile spans
    // x in [-half, +half] around the trunk and y in [0, 2 half] from the trunk base.
    const float JacarandaH = 19.469f, JacarandaHalf = 13.111f;
    const float IslandH = 3.407f, IslandHalf = 3.006f;

    static void Tree(string[] p)
    {
        if (s_flat) { TreeFlat(p); return; }
        var b = new Vector3(F(p[1]), F(p[2]), F(p[3]));
        float h = F(p[4]), r = F(p[5]);
        int seed = Mathf.RoundToInt(b.x * 17f + b.z * 31f);
        float tr = 0.14f + r * 0.02f;
        ColBox(Bucket.ColProp, b + Vector3.up * 1.2f, Vector3.right, Vector3.forward, tr, 1.2f, tr);
        // two species: airy jacaranda-like flame/rain trees and dense banyan/ficus-like ones
        int kind = Hash01(seed * 3 + 1) < 0.5f ? 0 : 1;
        float s = h / (kind == 0 ? JacarandaH : IslandH);
        float half = (kind == 0 ? JacarandaHalf : IslandHalf) * s;
        float ang = Hash01(seed) * Mathf.PI;
        var a1 = new Vector3(Mathf.Cos(ang), 0f, Mathf.Sin(ang));
        var a2 = new Vector3(-a1.z, 0f, a1.x);
        var tint = Jit(PickC(seed, C(1f, 1f, 1f), C(0.94f, 1f, 0.92f), C(1f, 0.98f, 0.92f)), seed + 7, 0.07f);
        var bb = b - Vector3.up * 0.05f;
        const float inset = 1.5f / 2048f;     // keep bilinear taps inside the tile
        for (int j = 0; j < 2; j++)
        {
            var ax = j == 0 ? a1 : a2;
            var facing = new Vector3(ax.z, 0f, -ax.x);
            float u0 = (2 * kind + j) * 0.25f + inset, u1 = (2 * kind + j + 1) * 0.25f - inset;
            QuadUV(Bucket.Foliage, bb - ax * half, bb + ax * half, bb + ax * half + Vector3.up * (2f * half), bb - ax * half + Vector3.up * (2f * half),
                   new Vector2(u0, 0.002f), new Vector2(u1, 0.002f), new Vector2(u1, 0.998f), new Vector2(u0, 0.998f), facing, tint);
        }
    }

    static void TreeFlat(string[] p)
    {
        var b = new Vector3(F(p[1]), F(p[2]), F(p[3]));
        float h = F(p[4]), r = F(p[5]);
        int seed = Mathf.RoundToInt(b.x * 17f + b.z * 31f);
        float tr = 0.14f + r * 0.02f, th = h * 0.45f;
        for (int i = 0; i < 6; i++)
        {
            float a0 = i * Mathf.PI / 3f, a1 = (i + 1) * Mathf.PI / 3f;
            var d0 = new Vector3(Mathf.Cos(a0), 0f, Mathf.Sin(a0)); var d1 = new Vector3(Mathf.Cos(a1), 0f, Mathf.Sin(a1));
            Quad(Bucket.Detail, b + d0 * tr, b + d1 * tr, b + d1 * (tr * 0.7f) + Vector3.up * th, b + d0 * (tr * 0.7f) + Vector3.up * th,
                 (d0 + d1).normalized, ColTrunk);
        }
        ColBox(Bucket.ColProp, b + Vector3.up * 1.2f, Vector3.right, Vector3.forward, tr, 1.2f, tr);
        var green = Jit(PickC(seed, C(0.20f, 0.36f, 0.14f), C(0.24f, 0.40f, 0.16f), C(0.18f, 0.32f, 0.15f), C(0.28f, 0.42f, 0.20f)), seed, 0.08f);
        Blob(b + Vector3.up * (h * 0.70f), r, h * 0.32f, green, seed);
    }

    static void Blob(Vector3 c, float rx, float ry, Color32 col, int seed)
    {
        const int lon = 6, lat = 3;
        var ring = new Vector3[lat + 1, lon];
        for (int j = 0; j <= lat; j++)
        {
            float ph = Mathf.PI * j / lat - Mathf.PI * 0.5f;
            for (int i = 0; i < lon; i++)
            {
                float th = 2f * Mathf.PI * i / lon + seed * 0.37f;
                float wob = 1f + (Hash01(seed * 13 + i * 7 + j * 3) - 0.5f) * 0.25f;
                ring[j, i] = c + new Vector3(Mathf.Cos(ph) * Mathf.Cos(th) * rx * wob, Mathf.Sin(ph) * ry, Mathf.Cos(ph) * Mathf.Sin(th) * rx * wob);
            }
        }
        for (int j = 0; j < lat; j++)
            for (int i = 0; i < lon; i++)
            {
                int k = (i + 1) % lon;
                var a = ring[j, i]; var bb = ring[j, k]; var cc = ring[j + 1, k]; var d = ring[j + 1, i];
                var mid = (a + bb + cc + d) * 0.25f;
                var outN = (mid - c).normalized;
                Quad(Bucket.Foliage, a, bb, cc, d, outN, col);
            }
    }

    // Street lamp: Grab3D model (8.16 m to the luminaire top) scaled to the layout
    // height (arm + LED luminaire from the model, pole rebuilt light); double-arm
    // lamps get a second head rotated 180 deg. Every 8th
    // single-arm lamp nominates a bus shelter 4.5 m along the kerb (PlaceShelters).
    const float LampModelH = 8.16f;

    static void Lamp(string[] p)
    {
        var b = new Vector3(F(p[1]), F(p[2]), F(p[3]));
        float yaw = F(p[4]), h = F(p[5]);
        int arms = I(p[6]);
        var dir = new Vector3(Mathf.Sin(yaw * Mathf.Deg2Rad), 0f, Mathf.Cos(yaw * Mathf.Deg2Rad));
        var side = new Vector3(dir.z, 0f, -dir.x);
        if (HasProp("lamp_head"))
        {
            float s = h / LampModelH;
            // pole: the kit's tapered tube (decimation stalls at ~870 tris, x1388 lamps)
            // rebuilt as an 8-sided taper with the textured steel; arm + LED head = model
            var steel = C(0.46f, 0.47f, 0.49f);
            float ph = 7.42f * s;
            for (int i = 0; i < 8; i++)
            {
                float a0 = i * Mathf.PI / 4f, a1 = (i + 1) * Mathf.PI / 4f;
                var d0 = new Vector3(Mathf.Cos(a0), 0f, Mathf.Sin(a0)); var d1 = new Vector3(Mathf.Cos(a1), 0f, Mathf.Sin(a1));
                Quad(Bucket.Metal, b + d0 * (0.12f * s), b + d1 * (0.12f * s), b + d1 * (0.065f * s) + Vector3.up * ph, b + d0 * (0.065f * s) + Vector3.up * ph, (d0 + d1).normalized, steel);
            }
            Box(Bucket.Metal, NoCol, b + Vector3.up * 0.25f, side, dir, 0.2f, 0.25f, 0.2f, steel);
            for (int k = 0; k < arms; k++) PlaceProp("lamp_head", b, yaw + 180f * k, s);
            ColBox(Bucket.ColProp, b + Vector3.up * 1.5f, side, dir, 0.15f, 1.5f, 0.15f);
            if (arms == 1 && HasProp("shelter"))
            {
                s_singleLamps++;
                if (s_singleLamps % 8 == 4)
                    s_shelters.Add(new ShelterCand { pos = b - dir * 0.3f + side * 4.5f, yaw = yaw });
            }
            return;
        }
        var grey = C(0.50f, 0.52f, 0.54f);
        for (int i = 0; i < 8; i++)
        {
            float a0 = i * Mathf.PI / 4f, a1 = (i + 1) * Mathf.PI / 4f;
            var d0 = new Vector3(Mathf.Cos(a0), 0f, Mathf.Sin(a0)); var d1 = new Vector3(Mathf.Cos(a1), 0f, Mathf.Sin(a1));
            Quad(Bucket.Metal, b + d0 * 0.13f, b + d1 * 0.13f, b + d1 * 0.07f + Vector3.up * h, b + d0 * 0.07f + Vector3.up * h, (d0 + d1).normalized, grey);
        }
        Box(Bucket.Metal, NoCol, b + Vector3.up * 0.4f, side, dir, 0.2f, 0.4f, 0.2f, grey);
        ColBox(Bucket.ColProp, b + Vector3.up * 1.5f, side, dir, 0.15f, 1.5f, 0.15f);
        for (int k = 0; k < arms; k++)
        {
            var ad = k == 0 ? dir : -dir;
            var top = b + Vector3.up * h;
            var tip = top + ad * 2.4f + Vector3.up * 0.35f;
            RailBar(top, tip, 0.05f, Bucket.Metal, grey);
            Box(Bucket.Metal, NoCol, tip + ad * 0.25f - Vector3.up * 0.05f, side, ad, 0.22f, 0.07f, 0.4f, C(0.30f, 0.31f, 0.32f));
            Box(Bucket.Detail, NoCol, tip + ad * 0.25f - Vector3.up * 0.13f, side, ad, 0.17f, 0.012f, 0.33f, C(1.0f, 0.95f, 0.82f));
        }
    }

    static void Signal(string[] p)
    {
        var b = new Vector3(F(p[1]), F(p[2]), F(p[3]));
        float yaw = F(p[4]), arm = F(p[5]);
        var dir = new Vector3(Mathf.Sin(yaw * Mathf.Deg2Rad), 0f, Mathf.Cos(yaw * Mathf.Deg2Rad));
        var side = new Vector3(dir.z, 0f, -dir.x);
        var pole = s_flat ? C(0.32f, 0.33f, 0.34f) : C(0.42f, 0.43f, 0.45f);
        Box(Bucket.Metal, NoCol, b + Vector3.up * 3.25f, side, dir, 0.12f, 3.25f, 0.12f, pole);
        ColBox(Bucket.ColProp, b + Vector3.up * 1.5f, side, dir, 0.14f, 1.5f, 0.14f);
        var top = b + Vector3.up * 6.2f;
        RailBar(top, top + dir * arm, 0.08f, Bucket.Metal, pole);
        bool model = HasProp("sig_head");
        foreach (float f in new[] { arm * 0.55f, arm * 0.95f })
        {
            var hc = top + dir * f - Vector3.up * 0.75f;
            // model lenses face +Z; traffic approaches along +side, so lenses face -side
            if (model) { PlaceProp("sig_head", hc, yaw - 90f, 1f); continue; }
            Box(Bucket.Metal, NoCol, hc, dir, side, 0.18f, 0.55f, 0.16f, C(0.08f, 0.08f, 0.09f));
            float[] ly = { 0.33f, 0f, -0.33f };
            Color32[] lc = { C(0.85f, 0.10f, 0.08f), C(0.75f, 0.55f, 0.05f), C(0.10f, 0.65f, 0.30f) };
            for (int i = 0; i < 3; i++)
                Quad(Bucket.Detail, hc + Vector3.up * (ly[i] - 0.11f) - side * 0.165f - dir * 0.11f, hc + Vector3.up * (ly[i] - 0.11f) - side * 0.165f + dir * 0.11f,
                     hc + Vector3.up * (ly[i] + 0.11f) - side * 0.165f + dir * 0.11f, hc + Vector3.up * (ly[i] + 0.11f) - side * 0.165f - dir * 0.11f, -side, lc[i]);
        }
        // pedestrian signal + street name sign on the pole
        Box(Bucket.Metal, NoCol, b + Vector3.up * 2.6f + side * 0.2f, side, dir, 0.15f, 0.3f, 0.1f, C(0.08f, 0.08f, 0.09f));
        Box(Bucket.Detail, NoCol, b + Vector3.up * 4.6f + dir * 0.6f, dir, side, 0.6f, 0.18f, 0.02f, C(0.10f, 0.25f, 0.60f));
    }

    static void Gantry(string[] p)
    {
        var b = new Vector3(F(p[1]), F(p[2]), F(p[3]));
        float yaw = F(p[4]), span = F(p[5]);
        var dir = new Vector3(Mathf.Sin(yaw * Mathf.Deg2Rad), 0f, Mathf.Cos(yaw * Mathf.Deg2Rad));
        var right = new Vector3(dir.z, 0f, -dir.x);
        var steel = C(0.58f, 0.60f, 0.62f);
        for (int s = -1; s <= 1; s += 2)
        {
            var post = b + right * (span * 0.5f * s);
            Box(Bucket.Metal, NoCol, post + Vector3.up * 4.0f, right, dir, 0.25f, 4.0f, 0.25f, steel);
            Box(Bucket.Concrete, NoCol, post + Vector3.up * 0.5f, right, dir, 0.6f, 0.5f, 0.6f, ColParapet);
            ColBox(Bucket.ColProp, post + Vector3.up * 2.0f, right, dir, 0.6f, 2.0f, 0.6f);
        }
        // truss: two chords + panels; underside at 6.0 m (> 5.5 m clearance)
        for (int k = 0; k < 2; k++)
            RailBar(b - right * (span * 0.5f) + Vector3.up * (6.1f + k * 1.1f), b + right * (span * 0.5f) + Vector3.up * (6.1f + k * 1.1f), 0.12f, Bucket.Metal, steel);
        // sign boards over each carriageway, facing both directions of travel
        for (int s = -1; s <= 1; s += 2)
            for (int f = -1; f <= 1; f += 2)
                Box(Bucket.Detail, NoCol, b + right * (span * 0.22f * s) + dir * (0.25f * f) + Vector3.up * 7.2f, right, dir, 4.5f, 1.3f, 0.06f, ColSignGreen);
    }

    static void Skyline(string[] p)
    {
        var b = new Vector3(F(p[1]), 0f, F(p[2]));
        float w = F(p[3]), d = F(p[4]), h = F(p[5]);
        var col = Jit(C(0.42f, 0.48f, 0.54f), Mathf.RoundToInt(b.x + b.z), 0.08f);
        Box(Bucket.Glass, NoCol, b + Vector3.up * (h * 0.5f), Vector3.right, Vector3.forward, w * 0.5f, h * 0.5f, d * 0.5f, col);
    }
}
