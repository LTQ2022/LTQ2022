using System;
using System.Collections.Generic;
using System.Globalization;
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
    enum Bucket { Asphalt, MarkWhite, MarkYellow, Concrete, Detail, Glass, Metal, Foliage, ColStreet, ColProp, ColStruct }
    const int BucketCount = 11;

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
        return b == Bucket.MarkWhite || b == Bucket.MarkYellow || b == Bucket.Detail || b == Bucket.Foliage || b == Bucket.Metal;
    }

    static Acc Get(Bucket b, Vector3 at)
    {
        // small-detail buckets use finer chunks so distance culling bites
        float cs = IsDetail(b) ? DetailChunkSize : ChunkSize;
        int cx = Mathf.FloorToInt(at.x / cs), cz = Mathf.FloorToInt(at.z / cs);
        long key = (((long)(cx + 1000)) << 24) ^ (((long)(cz + 1000)) << 8) ^ (long)b;
        Acc a;
        if (!s_acc.TryGetValue(key, out a)) { a = new Acc(); s_acc[key] = a; }
        return a;
    }

    static Vector2 UvOf(Bucket b, Vector3 p, Vector3 nrm)
    {
        if (b == Bucket.Asphalt) return new Vector2(p.x / 6f, p.z / 6f);
        // tri-planar-ish box mapping for anything else (textures are optional)
        if (Mathf.Abs(nrm.y) > 0.7f) return new Vector2(p.x / 4f, p.z / 4f);
        if (Mathf.Abs(nrm.x) > Mathf.Abs(nrm.z)) return new Vector2(p.z / 4f, p.y / 4f);
        return new Vector2(p.x / 4f, p.y / 4f);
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
    static readonly Color32 ColCurb = C(0.74f, 0.73f, 0.70f);
    static readonly Color32 ColPaving = C(0.60f, 0.58f, 0.55f);
    static readonly Color32 ColPlaza = C(0.70f, 0.66f, 0.60f);
    static readonly Color32 ColGrass = C(0.30f, 0.43f, 0.21f);
    static readonly Color32 ColYard = C(0.52f, 0.51f, 0.48f);
    static readonly Color32 ColDeckConcrete = C(0.66f, 0.65f, 0.62f);
    static readonly Color32 ColParapet = C(0.80f, 0.79f, 0.76f);
    static readonly Color32 ColPier = C(0.62f, 0.61f, 0.58f);
    static readonly Color32 ColSteel = C(0.62f, 0.64f, 0.66f);
    static readonly Color32 ColDarkSteel = C(0.22f, 0.23f, 0.24f);
    static readonly Color32 ColTrunk = C(0.33f, 0.25f, 0.18f);
    static readonly Color32 ColSignGreen = C(0.05f, 0.38f, 0.22f);

    // ---------------------------------------------------------------- materials
    static Material[] s_mats;

    static T Reg<T>(T o) where T : UnityEngine.Object
    {
        if (o != null && s_res != null && !s_res.runtimeAssets.Contains(o)) s_res.runtimeAssets.Add(o);
        return o;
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

    static void BuildMaterials()
    {
        s_mats = new Material[BucketCount];
        var asphaltTex = NoiseTex("SZ_asphalt", new Color(0.17f, 0.17f, 0.18f), new Color(0.30f, 0.30f, 0.31f), 256, 11, 0.05f);
        var asphalt = MakeMat("Custom/NewCityGround", "SZ_asphalt", new Color(1f, 1f, 1f), 0.18f, 0f);
        asphalt.mainTexture = asphaltTex;
        if (asphalt.HasProperty("_OffsetFactor")) { asphalt.SetFloat("_OffsetFactor", -1f); asphalt.SetFloat("_OffsetUnits", -2f); }
        s_mats[(int)Bucket.Asphalt] = asphalt;
        var mw = MakeMat("Custom/NewCityGround", "SZ_mark_white", new Color(0.90f, 0.90f, 0.88f), 0.25f, 0f);
        var my = MakeMat("Custom/NewCityGround", "SZ_mark_yellow", new Color(0.93f, 0.70f, 0.12f), 0.25f, 0f);
        foreach (var m in new[] { mw, my })
            if (m.HasProperty("_OffsetFactor")) { m.SetFloat("_OffsetFactor", -3f); m.SetFloat("_OffsetUnits", -6f); }
        s_mats[(int)Bucket.MarkWhite] = mw;
        s_mats[(int)Bucket.MarkYellow] = my;
        // Vertex-coloured PBR (always-included Custom/VertexColorLit).
        s_mats[(int)Bucket.Concrete] = MakeMat("Custom/VertexColorLit", "SZ_concrete", Color.white, 0.14f, 0f);
        s_mats[(int)Bucket.Detail] = MakeMat("Custom/VertexColorLit", "SZ_detail", Color.white, 0.16f, 0f);
        s_mats[(int)Bucket.Glass] = MakeMat("Custom/VertexColorLit", "SZ_glass", Color.white, 0.90f, 0.50f);
        s_mats[(int)Bucket.Metal] = MakeMat("Custom/VertexColorLit", "SZ_metal", Color.white, 0.55f, 0.75f);
        s_mats[(int)Bucket.Foliage] = MakeMat("Custom/VertexColorLit", "SZ_foliage", Color.white, 0.05f, 0f);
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
            mesh.name = "SZ_" + b + "_" + chunkObjs;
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
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = s_mats[(int)b];
            bool flat = b == Bucket.Asphalt || b == Bucket.MarkWhite || b == Bucket.MarkYellow;
            bool noShadow = flat || b == Bucket.Detail || b == Bucket.Metal;
            mr.shadowCastingMode = noShadow ? UnityEngine.Rendering.ShadowCastingMode.Off : UnityEngine.Rendering.ShadowCastingMode.On;
            mr.receiveShadows = true;
            res.meshObjects++;
            // render-only mesh: drop the CPU copy after upload (colliders keep theirs)
            mesh.UploadMeshData(true);
            if (b == Bucket.MarkWhite || b == Bucket.MarkYellow) culler.Add(mr, MarkCull);
            else if (b == Bucket.Detail || b == Bucket.Foliage || b == Bucket.Metal) culler.Add(mr, DetailCull);
        }
        res.slots = Slots.Count;
        s_acc = null;
        s_res = null;
        Debug.Log($"SHENZHEN_WORLD meshes={res.meshObjects} tris={res.triangles} colliders={res.colliders} groundCols={res.groundColliderIds.Count} " +
                  $"slots={res.slots} decks={res.decks} piers={res.piers} markings={res.markings} trees={res.trees} lamps={res.lamps}");
        return res;
    }

    static void BuildGrassPlane(Transform parent, BuildResult res)
    {
        var tex = NoiseTex("SZ_grass", new Color(0.24f, 0.33f, 0.15f), new Color(0.36f, 0.45f, 0.22f), 128, 5, 0.08f);
        var m = MakeMat("Standard", "SZ_grass", Color.white, 0.04f, 0f);
        m.mainTexture = tex;
        m.mainTextureScale = new Vector2(1f, 1f);
        const float H = 4000f;
        var mesh = Reg(new Mesh());
        mesh.name = "SZ_grass_plane";
        mesh.SetVertices(new List<Vector3> { new Vector3(-H, 0f, -H), new Vector3(-H, 0f, H), new Vector3(H, 0f, H), new Vector3(H, 0f, -H) });
        mesh.SetNormals(new List<Vector3> { Vector3.up, Vector3.up, Vector3.up, Vector3.up });
        float u = H / 5f;
        mesh.SetUVs(0, new List<Vector2> { new Vector2(-u, -u), new Vector2(-u, u), new Vector2(u, u), new Vector2(u, -u) });
        mesh.SetTriangles(new List<int> { 0, 1, 2, 0, 2, 3 }, 0);   // clockwise seen from above
        mesh.RecalculateBounds();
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
            var wc = new Color32(255, 255, 255, 255);
            for (int k = 0; k < 4; k++)
            {
                if (r[k] < 0.05f) continue;
                var corner = new Vector3(cx + sx[k] * hx, 0f, cz + sz[k] * hz);
                for (int i = 0; i < seg; i++)
                {
                    var a = outer[k * (seg + 1) + i]; var b = outer[k * (seg + 1) + i + 1];
                    Tri(Bucket.Asphalt, corner, new Vector3(a.x, 0f, a.y), new Vector3(b.x, 0f, b.y), Vector3.up, wc);
                }
            }
        }
        int seed = Mathf.RoundToInt(cx * 7f + cz * 13f);
        var fill = kind == 1 ? ColGrass : (kind == 2 ? ColYard : ColPlaza);
        fill = Jit(fill, seed, 0.05f);
        var paving = Jit(ColPaving, seed + 1, 0.04f);
        int n = outer.Count;
        // insets: curb band 0.25 m, then sidewalk paving to s, then fill
        var rings = new List<List<Vector2>> { outer };
        var cols = new List<Color32>();
        float[] insets = s > 0.3f ? new[] { 0.25f, s } : (s > 0.01f ? new[] { s } : new float[0]);
        foreach (float ins in insets)
        {
            if (hx - ins < 0.2f || hz - ins < 0.2f) break;
            var rr = new float[4];
            for (int k = 0; k < 4; k++) rr[k] = Mathf.Max(0f, r[k] - ins);
            rings.Add(RoundRect(cx, cz, hx - ins, hz - ins, rr, seg));
            cols.Add(cols.Count == 0 ? ColCurb : paving);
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
                Tri(Bucket.Concrete, a0, a1, b1, Vector3.up, cols[ri]);
                Tri(Bucket.Concrete, a0, b1, b0, Vector3.up, cols[ri]);
            }
        }
        // inner fill (convex fan)
        var inner = rings[rings.Count - 1];
        var centre = new Vector3(cx, h, cz);
        var fc = rings.Count == 1 ? (kind == 1 ? fill : paving) : fill;
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            Tri(Bucket.Concrete, centre, new Vector3(inner[i].x, h, inner[i].y), new Vector3(inner[j].x, h, inner[j].y), Vector3.up, fc);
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
            QuadC(Bucket.Concrete, Bucket.ColStreet, p0, p1, p2, p3, outN, ColCurb);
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
        PlaceholderVisual(slot);
    }

    static void PlaceholderVisual(BuildingSlot s)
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
                    // tiers: landmark-class towers step back twice
                    float[] tierTop = H > 450f ? new[] { 0.55f, 0.82f, 0.95f } : (H > 220f ? new[] { 0.72f, 0.96f } : new[] { 0.97f });
                    float[] tierScale = H > 450f ? new[] { 1f, 0.86f, 0.70f } : (H > 220f ? new[] { 1f, 0.84f } : new[] { 1f });
                    float y = 0f;
                    for (int k = 0; k < tierTop.Length; k++)
                    {
                        float top = tierTop[k] * H;
                        float sx = hw * tierScale[k], sz = hd * tierScale[k];
                        // ground-floor lobby recessed 1.5 m with a canopy line; body glass; 1.2 m spandrel band at the tier top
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
                        // vertical corner mullion fins (4 per tier) for depth
                        for (int c = 0; c < 4; c++)
                        {
                            float fx = (c == 0 || c == 3) ? sx : -sx, fz = (c < 2) ? sz : -sz;
                            Box(Bucket.Concrete, NoCol, b + right * fx + fwd * fz + Vector3.up * ((y + bodyTop) * 0.5f), right, fwd, 0.35f, (bodyTop - y) * 0.5f, 0.35f, frame);
                        }
                        y = top;
                    }
                    // crown / rooftop plant (and a mast on the very tall ones)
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
                    // shopfront glass recessed 0.8 m under a 1.2 m deep canopy slab
                    Box(Bucket.Glass, NoCol, b + Vector3.up * 2.4f, right, fwd, hw - 0.8f, 2.4f, hd - 0.8f, C(0.24f, 0.27f, 0.29f));
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * 5.0f, right, fwd, hw + 1.2f, 0.25f, hd + 1.2f, C(0.30f, 0.31f, 0.32f));
                    if (H > 5.5f)
                        Box(Bucket.Concrete, NoCol, b + Vector3.up * (5.25f + (H - 5.25f) * 0.5f), right, fwd, hw, (H - 5.25f) * 0.5f, hd, clad);
                    // ribbon windows on upper floors (dark glass bands on the long faces)
                    for (float fy = 7.2f; fy < H - 2.0f; fy += 4.5f)
                        Box(Bucket.Glass, NoCol, b + Vector3.up * fy, right, fwd, hw + 0.05f, 0.9f, hd + 0.05f, C(0.22f, 0.26f, 0.30f));
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * (H + 0.5f), right, fwd, hw, 0.5f, hd, clad);
                    break;
                }
            case SlotType.Residential:
                {
                    var tile = Jit(PickC(seed, C(0.86f, 0.84f, 0.80f), C(0.80f, 0.74f, 0.66f), C(0.76f, 0.78f, 0.80f), C(0.84f, 0.78f, 0.72f)), seed, 0.04f);
                    var win = C(0.26f, 0.30f, 0.33f);
                    // 4.5 m lobby, then the body; window bands every 3 floors on the long faces read as floors from a distance
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * (H * 0.5f), right, fwd, hw, H * 0.5f, hd, tile);
                    for (float fy = 5.6f; fy < H - 4.0f; fy += 2.95f)
                    {
                        Box(Bucket.Glass, NoCol, b + Vector3.up * fy, right, fwd, hw * 0.92f, 0.65f, hd + 0.04f, win);
                        // balcony slabs (projecting 1.4 m) on the south face
                        Box(Bucket.Detail, NoCol, b - fwd * (hd + 0.7f) + Vector3.up * (fy - 1.0f), right, fwd, hw * 0.7f, 0.09f, 0.7f, tile);
                    }
                    Box(Bucket.Concrete, NoCol, b + Vector3.up * (H + 0.6f), right, fwd, hw * 0.3f, 1.8f, hd * 0.4f, tile);
                    break;
                }
            default:
                {
                    var wall = Jit(PickC(seed, C(0.90f, 0.88f, 0.84f), C(0.84f, 0.76f, 0.66f), C(0.80f, 0.70f, 0.64f), C(0.74f, 0.76f, 0.74f), C(0.88f, 0.82f, 0.70f)), seed, 0.05f);
                    Box(Bucket.Detail, NoCol, b + Vector3.up * (H * 0.5f), right, fwd, hw, H * 0.5f, hd, wall);
                    // door + ground-floor shutter on the street side, window bands per floor
                    Box(Bucket.Detail, NoCol, b - fwd * (hd + 0.02f) + Vector3.up * 1.2f, right, fwd, Mathf.Min(1.6f, hw * 0.5f), 1.2f, 0.03f, C(0.35f, 0.33f, 0.30f));
                    for (float fy = 4.4f; fy < H - 1.0f; fy += 3.0f)
                        Box(Bucket.Detail, NoCol, b + Vector3.up * fy, right, fwd, hw * 0.8f, 0.6f, hd + 0.04f, C(0.24f, 0.28f, 0.31f));
                    // roof water tank / stair house
                    if (Hash01(seed) > 0.4f)
                        Box(Bucket.Detail, NoCol, b + right * (hw * 0.4f) + Vector3.up * (H + 1.1f), right, fwd, 1.0f, 1.1f, 1.2f, C(0.80f, 0.82f, 0.84f));
                    break;
                }
        }
    }

    static Color32 PickC(int seed, params Color32[] opts) { return opts[Mathf.Min(opts.Length - 1, (int)(Hash01(seed + 101) * opts.Length))]; }

    // ---------------------------------------------------------------- street furniture
    static void Tree(string[] p)
    {
        var b = new Vector3(F(p[1]), F(p[2]), F(p[3]));
        float h = F(p[4]), r = F(p[5]);
        int seed = Mathf.RoundToInt(b.x * 17f + b.z * 31f);
        // trunk: hex prism
        float tr = 0.14f + r * 0.02f, th = h * 0.45f;
        for (int i = 0; i < 6; i++)
        {
            float a0 = i * Mathf.PI / 3f, a1 = (i + 1) * Mathf.PI / 3f;
            var d0 = new Vector3(Mathf.Cos(a0), 0f, Mathf.Sin(a0)); var d1 = new Vector3(Mathf.Cos(a1), 0f, Mathf.Sin(a1));
            Quad(Bucket.Detail, b + d0 * tr, b + d1 * tr, b + d1 * (tr * 0.7f) + Vector3.up * th, b + d0 * (tr * 0.7f) + Vector3.up * th,
                 (d0 + d1).normalized, ColTrunk);
        }
        ColBox(Bucket.ColProp, b + Vector3.up * 1.2f, Vector3.right, Vector3.forward, tr, 1.2f, tr);
        // canopy: two overlapping low-poly ellipsoids (subtropical street tree silhouette)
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

    static void Lamp(string[] p)
    {
        var b = new Vector3(F(p[1]), F(p[2]), F(p[3]));
        float yaw = F(p[4]), h = F(p[5]);
        int arms = I(p[6]);
        var dir = new Vector3(Mathf.Sin(yaw * Mathf.Deg2Rad), 0f, Mathf.Cos(yaw * Mathf.Deg2Rad));
        var side = new Vector3(dir.z, 0f, -dir.x);
        var grey = C(0.50f, 0.52f, 0.54f);
        // tapered octagonal pole
        for (int i = 0; i < 8; i++)
        {
            float a0 = i * Mathf.PI / 4f, a1 = (i + 1) * Mathf.PI / 4f;
            var d0 = new Vector3(Mathf.Cos(a0), 0f, Mathf.Sin(a0)); var d1 = new Vector3(Mathf.Cos(a1), 0f, Mathf.Sin(a1));
            Quad(Bucket.Metal, b + d0 * 0.13f, b + d1 * 0.13f, b + d1 * 0.07f + Vector3.up * h, b + d0 * 0.07f + Vector3.up * h, (d0 + d1).normalized, grey);
        }
        Box(Bucket.Metal, NoCol, b + Vector3.up * 0.4f, side, dir, 0.2f, 0.4f, 0.2f, grey);   // base plinth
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
        var pole = C(0.32f, 0.33f, 0.34f);
        Box(Bucket.Metal, NoCol, b + Vector3.up * 3.25f, side, dir, 0.12f, 3.25f, 0.12f, pole);
        ColBox(Bucket.ColProp, b + Vector3.up * 1.5f, side, dir, 0.14f, 1.5f, 0.14f);
        var top = b + Vector3.up * 6.2f;
        RailBar(top, top + dir * arm, 0.08f, Bucket.Metal, pole);
        foreach (float f in new[] { arm * 0.55f, arm * 0.95f })
        {
            var hc = top + dir * f - Vector3.up * 0.75f;
            Box(Bucket.Metal, NoCol, hc, dir, side, 0.18f, 0.55f, 0.16f, C(0.08f, 0.08f, 0.09f));
            float[] ly = { 0.33f, 0f, -0.33f };
            Color32[] lc = { C(0.85f, 0.10f, 0.08f), C(0.75f, 0.55f, 0.05f), C(0.10f, 0.65f, 0.30f) };
            // lenses face the approaching traffic (it drives along +side toward the stop line)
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
