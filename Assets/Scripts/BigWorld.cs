// BigWorld: the open countryside around NewCity (big-map batch 1).
//
// A ~14 x 11.5 km procedural world streamed in 500 m chunks around the
// camera: rolling hills, a northern mountain range, a meandering south
// coast, ~40 km of highway linking the existing city exits (ring avenue
// north end, coastal road west/east ends) to five new places:
//   西港镇 (west port + lighthouse), 松林镇 (pine forest town),
//   北山镇 (mountain town), 山顶观景台 (summit lookout + radio mast),
//   东岸镇 (east coast town), 风车农场 (wind farm).
//
// Rules this file keeps so the existing game logic stays valid:
//  * The existing city/airport/base footprint is untouched: terrain sits
//    0.15 m BELOW it (hidden) and only starts to rise outside it.
//  * Land is always above the sea-rescue level (-0.75); the ocean floor
//    is far below it, so the existing sea rescue keeps working on the
//    new coast too.
//  * Terrain/roads are on LayerGround (ground probes see them); tree
//    trunks are on LayerProp (block, never ground); town buildings are on
//    LayerBuilding. Road colliders are reported as street colliders.
//  * Heights are pure math (thread-safe): chunk meshes are computed on
//    worker threads and MeshColliders are baked off-thread
//    (Physics.BakeMesh), so streaming never hitches the main thread.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;

public static class BigWorld
{
    // ------------------------------------------------------------------
    // Public hooks
    // ------------------------------------------------------------------
    /// GameMain sets this so road colliders count as paved street.
    public static Action<int> RegisterStreetCollider;
    /// Quality: 0 = phone, 1 = PC (denser meshes, more trees, bigger radius).
    public static int Quality = 1;
    public static bool Active => root != null;
    public static int LoadedChunks => chunks.Count;

    public const float ChunkSize = 500f;
    public const float MinX = -6000f, MaxX = 8000f, MinZ = -1500f, MaxZ = 10000f;
    const float CoreY = -0.15f;          // terrain under the existing city (hidden)
    const float SeaFloor = -7f;
    const float RoadHalf = 7f;           // 14 m road, same as the coastal road
    const float RoadSink = 0.25f;        // terrain under a road sits this far below it

    // ------------------------------------------------------------------
    // State
    // ------------------------------------------------------------------
    static GameObject root;
    static Task initTask;
    static bool ready;
    static readonly Dictionary<long, ChunkState> chunks = new Dictionary<long, ChunkState>();
    static readonly List<UnityEngine.Object> owned = new List<UnityEngine.Object>();
    static readonly List<Transform> rotors = new List<Transform>();
    static int inFlight;
    static Material mTerrain, mRoad, mShoulder, mPaintW, mPaintY, mBark, mLeafA, mLeafB, mOcean;
    static readonly Dictionary<string, Material> townMats = new Dictionary<string, Material>();

    class ChunkState
    {
        public int cx, cz, lod = -1, wantLod = -1;
        public GameObject go;
        public Mesh terrain, road, trees;
        public MeshCollider tCol, rCol;
        public GameObject trunkCols;
        public bool busy, hasCollider, bakeBusy;
        public Task<ChunkData> task;
        public Task bakeTask;
        public ChunkData data;
    }

    class ChunkData
    {
        public int lod;
        public Vector3[] tv; public Vector3[] tn; public Color32[] tc; public int[] tt;
        public List<Vector3> rv = new List<Vector3>(); public List<Vector3> rn = new List<Vector3>();
        public List<Vector2> ru = new List<Vector2>();
        public List<int> rtRoad = new List<int>(), rtShoulder = new List<int>(), rtW = new List<int>(), rtY = new List<int>();
        public List<Vector3> fv = new List<Vector3>(); public List<Vector3> fn = new List<Vector3>();
        public List<Vector2> fu = new List<Vector2>();
        public List<int> ftBark = new List<int>(), ftLeafA = new List<int>(), ftLeafB = new List<int>();
        public List<Vector4> trunks = new List<Vector4>(); // x,y,z,height
    }

    // ------------------------------------------------------------------
    // Lifecycle
    // ------------------------------------------------------------------
    public static void Build(Transform parent)
    {
        if (initTask != null && !initTask.IsCompleted) { try { initTask.Wait(); } catch (Exception) { } }
        Reset();
        root = new GameObject("BigWorld");
        root.transform.SetParent(parent, false);
        ready = false;
        initTask = Task.Run(() => InitData());
        Debug.Log("BIGWORLD build started");
    }

    public static void Reset()
    {
        // let in-flight workers finish before the shared road data changes
        foreach (var c in chunks.Values)
        {
            try { c.task?.Wait(); } catch (Exception) { }
            try { c.bakeTask?.Wait(); } catch (Exception) { }
        }
        foreach (var c in chunks.Values) DestroyChunk(c);
        chunks.Clear();
        foreach (var o in owned) if (o != null) UnityEngine.Object.Destroy(o);
        owned.Clear();
        rotors.Clear();
        townMats.Clear();
        mTerrain = mRoad = mShoulder = mPaintW = mPaintY = mBark = mLeafA = mLeafB = mOcean = null;
        if (root != null) UnityEngine.Object.Destroy(root);
        root = null; ready = false; inFlight = 0;
    }

    /// Call every frame with the camera position and far clip.
    public static void Tick(Vector3 focus, float farClip)
    {
        if (root == null) { if (chunks.Count > 0 || owned.Count > 0) Reset(); return; }
        if (!ready)
        {
            if (initTask == null || !initTask.IsCompleted) return;
            if (initTask.IsFaulted) { Debug.LogError("BIGWORLD init failed: " + initTask.Exception); Reset(); return; }
            CreateMaterials();
            BuildOcean();
            BuildTowns();
            ready = true;
            Debug.Log($"BIGWORLD ready roads={roads.Count} towns={towns.Count} roadKm={TotalRoadKm():F1}");
        }

        float t = Time.time;
        for (int i = 0; i < rotors.Count; i++)
            if (rotors[i] != null) rotors[i].localRotation = Quaternion.Euler(0f, 0f, t * (38f + 6f * (i % 3)));

        float radius = Mathf.Clamp(farClip + 300f, 900f, Quality >= 1 ? 2200f : 1500f);
        float lod0 = Quality >= 1 ? 650f : 500f;
        float lod1 = Quality >= 1 ? 1300f : 1000f;

        // 1. Safety: the chunk under the focus must have its collider now
        //    (save loaded far out in the country, teleports).
        int fcx = Mathf.FloorToInt(focus.x / ChunkSize), fcz = Mathf.FloorToInt(focus.z / ChunkSize);
        if (InWorld(fcx, fcz))
        {
            var fc = GetChunk(fcx, fcz);
            if (!fc.hasCollider && !fc.busy && !NearCore(focus.x, focus.z))
            {
                var d = ComputeChunk(fcx, fcz, 0, true);
                ApplyChunk(fc, d);
                BakeNow(fc);
            }
        }

        // 2. Decide what each chunk in range wants.
        int r = Mathf.CeilToInt(radius / ChunkSize) + 1;
        ChunkState best = null; float bestD = float.MaxValue;
        for (int dz = -r; dz <= r; dz++)
            for (int dx = -r; dx <= r; dx++)
            {
                int cx = fcx + dx, cz = fcz + dz;
                if (!InWorld(cx, cz)) continue;
                float dist = RectDist(focus.x, focus.z, cx * ChunkSize, cz * ChunkSize, ChunkSize);
                if (dist > radius) continue;
                int want = dist < lod0 ? 0 : dist < lod1 ? 1 : 2;
                var c = GetChunk(cx, cz);
                c.wantLod = want;
                if (!c.busy && !c.bakeBusy && c.lod != want && dist < bestD) { bestD = dist; best = c; }
            }

        // 3. Start at most two worker jobs at a time, nearest first.
        if (best != null && inFlight < 2)
        {
            var c = best; int lod = c.wantLod; int cx = c.cx, cz = c.cz;
            c.busy = true; inFlight++;
            c.task = Task.Run(() => ComputeChunk(cx, cz, lod, false));
        }

        // 4. Apply finished jobs (one per frame).
        bool applied = false;
        var drop = new List<long>();
        foreach (var kv in chunks)
        {
            var c = kv.Value;
            if (c.busy && c.task != null && c.task.IsCompleted)
            {
                if (applied) continue;
                c.busy = false; inFlight--;
                if (c.task.IsFaulted) { Debug.LogError("BIGWORLD chunk failed: " + c.task.Exception); c.task = null; continue; }
                ApplyChunk(c, c.task.Result);
                c.task = null; applied = true;
            }
            if (c.lod == 0 && !c.hasCollider && !c.bakeBusy && c.terrain != null) StartBake(c);
            if (c.bakeBusy && c.bakeTask != null && c.bakeTask.IsCompleted) FinishBake(c);
            float dist = RectDist(focus.x, focus.z, c.cx * ChunkSize, c.cz * ChunkSize, ChunkSize);
            if (dist > radius + 400f && !c.busy && !c.bakeBusy) drop.Add(kv.Key);
        }
        foreach (var k in drop) { DestroyChunk(chunks[k]); chunks.Remove(k); }
    }

    static ChunkState GetChunk(int cx, int cz)
    {
        long k = Key(cx, cz);
        if (!chunks.TryGetValue(k, out var c)) { c = new ChunkState { cx = cx, cz = cz }; chunks[k] = c; }
        return c;
    }

    static long Key(int cx, int cz) => ((long)cx << 32) ^ (uint)cz;
    static bool InWorld(int cx, int cz) =>
        cx * ChunkSize + ChunkSize > MinX && cx * ChunkSize < MaxX && cz * ChunkSize + ChunkSize > MinZ && cz * ChunkSize < MaxZ;
    static float RectDist(float px, float pz, float x0, float z0, float s)
    {
        float dx = Math.Max(Math.Max(x0 - px, 0f), px - (x0 + s));
        float dz = Math.Max(Math.Max(z0 - pz, 0f), pz - (z0 + s));
        return (float)Math.Sqrt(dx * dx + dz * dz);
    }

    static void DestroyChunk(ChunkState c)
    {
        if (c.go != null) UnityEngine.Object.Destroy(c.go);
        if (c.terrain != null) UnityEngine.Object.Destroy(c.terrain);
        if (c.road != null) UnityEngine.Object.Destroy(c.road);
        if (c.trees != null) UnityEngine.Object.Destroy(c.trees);
        c.go = null; c.terrain = c.road = c.trees = null;
        c.hasCollider = false;
    }

    // ------------------------------------------------------------------
    // Noise (deterministic, thread-safe)
    // ------------------------------------------------------------------
    static float Hash(int x, int z)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393 + z * 668265263);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0xFFFFFF) / 16777215f;
        }
    }
    static float SmoothStep(float a, float b, float x)
    {
        float t = (x - a) / (b - a);
        t = t < 0f ? 0f : t > 1f ? 1f : t;
        return t * t * (3f - 2f * t);
    }
    static float Lerp(float a, float b, float t) => a + (b - a) * t;
    // 2D gradient (Perlin) noise, about -1..1.
    static float Grad(int ix, int iz, float dx, float dz)
    {
        float a = Hash(ix, iz) * 6.2831853f;
        return (float)Math.Cos(a) * dx + (float)Math.Sin(a) * dz;
    }
    static float Value(float x, float z)
    {
        // pre-rotate so even the first octave has no grid-aligned features
        float rx = x * 0.866f - z * 0.5f; z = x * 0.5f + z * 0.866f; x = rx;
        int ix = (int)Math.Floor(x), iz = (int)Math.Floor(z);
        float fx = x - ix, fz = z - iz;
        float ux = fx * fx * fx * (fx * (fx * 6f - 15f) + 10f), uz = fz * fz * fz * (fz * (fz * 6f - 15f) + 10f);
        float a = Grad(ix, iz, fx, fz), b = Grad(ix + 1, iz, fx - 1f, fz);
        float c = Grad(ix, iz + 1, fx, fz - 1f), d = Grad(ix + 1, iz + 1, fx - 1f, fz - 1f);
        float v = Lerp(Lerp(a, b, ux), Lerp(c, d, ux), uz) * 1.45f;
        return v < -1f ? -1f : v > 1f ? 1f : v;
    }
    static float Fbm(float x, float z, int oct)
    {
        float s = 0f, a = 0.5f, f = 1f, n = 0f;
        for (int i = 0; i < oct; i++)
        {
            s += a * Value(x * f + i * 17.3f, z * f - i * 9.1f); n += a; a *= 0.5f; f *= 2.03f;
            float rx = x * 0.8f - z * 0.6f; z = x * 0.6f + z * 0.8f; x = rx;   // rotate octaves: no grid-aligned blocks
        }
        return s / n;
    }
    static float Ridged(float x, float z, int oct)
    {
        float s = 0f, a = 0.5f, f = 1f, n = 0f, w = 1f;
        for (int i = 0; i < oct; i++)
        {
            float v = 1f - Math.Abs(Value(x * f + i * 31.7f, z * f + i * 5.3f));
            v *= v * w; w = Math.Min(1f, v * 1.6f);
            s += a * v; n += a; a *= 0.5f; f *= 2.1f;
            float rx = x * 0.8f - z * 0.6f; z = x * 0.6f + z * 0.8f; x = rx;
        }
        return s / n;
    }

    // ------------------------------------------------------------------
    // Height field
    // ------------------------------------------------------------------
    // Flat footprint of the existing map (top y = 0 there).
    static readonly float[,] CoreRects =
    {
        { -470f, -470f, 470f, 470f },     // city
        { 450f, -700f, 1990f, 870f },     // airport / base / east strip
        { -490f, -700f, 450f, -450f },    // south slab + beach
    };

    static float CoreDist(float x, float z)
    {
        float best = float.MaxValue;
        for (int i = 0; i < CoreRects.GetLength(0); i++)
        {
            float dx = Math.Max(Math.Max(CoreRects[i, 0] - x, 0f), x - CoreRects[i, 2]);
            float dz = Math.Max(Math.Max(CoreRects[i, 1] - z, 0f), z - CoreRects[i, 3]);
            best = Math.Min(best, (float)Math.Sqrt(dx * dx + dz * dz));
        }
        return best;
    }
    static bool NearCore(float x, float z) => CoreDist(x, z) < 30f;

    public static float CoastZ(float x)
    {
        float outside = Math.Max(Math.Max(-700f - x, 0f), x - 2200f);
        float w = SmoothStep(0f, 600f, outside);
        return -700f + w * (-220f + 140f * (float)Math.Sin(x * 0.0011f) + 70f * (float)Math.Sin(x * 0.0029f + 1.3f));
    }

    // Highway corridors (control polylines): mountains are lowered along
    // them, so the roads run up real valleys instead of 100 m cuttings.
    static readonly float[][] Corridors =
    {
        new float[] { 580, 866, 585, 1100, 640, 1500, 760, 2050, 660, 2700, 400, 3300, 560, 4000, 900, 4600, 1100, 4900, 1350, 5250, 1500, 5550, 1420, 6100 },
        new float[] { -466, -650, -1300, -650, -2600, -560, -3900, -430, -4450, -250, -4950, 450, -5000, 1400, -4650, 2400, -4000, 3100, -3300, 3400, -2500, 3650, -1500, 3600, -500, 3420, 400, 3300 },
        new float[] { 1986, -650, 2800, -620, 4000, -470, 4900, -300, 5500, 150, 5950, 1000, 6150, 1900, 6000, 2600, 5500, 3500, 4500, 4250, 3300, 4800, 2300, 5250, 1500, 5550 },
    };

    // The summit climb: only softened, so the road still gains real height.
    static readonly float[][] ClimbCorridor =
    {
        new float[] { 1420, 6100, 1560, 6280, 1820, 6420, 1880, 6700, 1920, 7000, 1750, 7300 },
    };

    static float CorridorDist(float x, float z) => PolyDist(Corridors, x, z);

    static float PolyDist(float[][] set, float x, float z)
    {
        float best = float.MaxValue;
        foreach (var c in set)
            for (int i = 0; i + 3 < c.Length; i += 2)
            {
                float ax = c[i], az = c[i + 1], vx = c[i + 2] - ax, vz = c[i + 3] - az;
                float t = Math.Max(0f, Math.Min(1f, ((x - ax) * vx + (z - az) * vz) / (vx * vx + vz * vz)));
                float dx = ax + vx * t - x, dz = az + vz * t - z;
                best = Math.Min(best, dx * dx + dz * dz);
            }
        return (float)Math.Sqrt(best);
    }

    static float Natural(float x, float z)
    {
        float x0 = x, z0 = z;
        float valley = SmoothStep(120f, 750f, CorridorDist(x, z));
        // domain warp: bends ridges and valleys into natural shapes
        float wx = x + 420f * Fbm(x * 0.00031f + 5.2f, z * 0.00031f, 3);
        float wz = z + 420f * Fbm(x * 0.00031f, z * 0.00031f - 3.7f, 3);
        x = wx; z = wz;
        float hills = 24f + 52f * Fbm(x * 0.00042f, z * 0.00042f, 5);
        hills *= Lerp(0.55f, 1f, valley);
        hills *= Lerp(1f, 0.45f, SmoothStep(3800f, 5600f, x));        // east farmland plain
        float north = SmoothStep(2300f, 6800f, z);
        float west = SmoothStep(-2600f, -5400f, x) * SmoothStep(1200f, 3500f, z) * 0.7f;
        float mask = Math.Max(north, west) * (0.65f + 0.35f * Fbm(x * 0.0002f + 7f, z * 0.0002f, 3));
        float rg = Ridged(x * 0.00048f, z * 0.00048f, 5);
        float climb = SmoothStep(80f, 450f, PolyDist(ClimbCorridor, x0, z0));
        float mtn = mask * (90f + 620f * rg * rg) * Lerp(0.22f, 1f, valley) * Lerp(0.55f, 1f, climb);
        float h = hills + mtn;
        h += 3f * Fbm(x * 0.006f, z * 0.006f, 3);                       // small undulation
        return 1.2f + Math.Max(h, 0f);
    }

    /// Height before roads/towns: core, coast, natural land.
    static float H0(float x, float z)
    {
        // existing sea: stay under its beach slope (-0.75 at z=-735), then drop
        if (z < -700f && x > -720f && x < 2220f) return Lerp(SeaFloor, -0.95f, SmoothStep(-790f, -700f, z));
        float cz = CoastZ(x);
        float inland = z - cz;
        float amp = SmoothStep(0f, 900f, inland) * SmoothStep(0f, 1300f, CoreDist(x, z));
        float land = 1.2f + amp * (Natural(x, z) - 1.2f);
        float h = Lerp(SeaFloor, land, SmoothStep(-70f, 90f, inland));
        float core = CoreDist(x, z);
        if (core < 260f) h = Lerp(CoreY, h, SmoothStep(0f, 260f, core));
        return h;
    }

    /// Height with town pads (used to lay roads).
    static float HTown(float x, float z)
    {
        float h = H0(x, z);
        foreach (var t in towns)
        {
            float d = (float)Math.Sqrt((x - t.x) * (x - t.x) + (z - t.z) * (z - t.z));
            if (d > t.r + 120f) continue;
            h = Lerp(h, t.y, 1f - SmoothStep(t.r, t.r + 120f, d));
        }
        return h;
    }

    /// Final terrain height (towns + road cuts/embankments).
    public static float Height(float x, float z)
    {
        float h = HTown(x, z);
        if (roads == null || CoreDist(x, z) < 1f) return h;
        if (QueryRoad(x, z, 160f, out float dist, out float ry))
        {
            float diff = Math.Abs(h - ry);
            float blend = Math.Min(25f + 1.6f * diff, 150f);
            float w = 1f - SmoothStep(RoadHalf + 1.5f, RoadHalf + 1.5f + blend, dist);
            h = Lerp(h, ry - RoadSink, w);
        }
        return h;
    }

    // ------------------------------------------------------------------
    // Towns and roads (built once on a worker thread)
    // ------------------------------------------------------------------
    class Town { public string name; public float x, z, r, y; public int kind; }
    class Road
    {
        public string name;
        public Vector2[] ctrl;
        public float[] px, pz, py;      // 4 m samples
        public float yOff;
    }
    static List<Town> towns;
    static List<Road> roads;
    static Dictionary<long, List<int>> roadGrid;   // cell -> packed (road<<20 | sample)
    const float GridCell = 40f;

    static void InitData()
    {
        towns = new List<Town>
        {
            new Town { name = "西港镇", x = -3900f, z = -430f, r = 230f, kind = 1 },
            new Town { name = "松林镇", x = -3300f, z = 3400f, r = 200f, kind = 2 },
            new Town { name = "北山镇", x = 1100f, z = 4900f, r = 210f, kind = 3 },
            new Town { name = "山顶观景台", x = 1480f, z = 7440f, r = 70f, kind = 4 },
            new Town { name = "东岸镇", x = 4400f, z = -400f, r = 230f, kind = 5 },
            new Town { name = "风车农场", x = 6000f, z = 2600f, r = 160f, kind = 6 },
        };
        foreach (var t in towns)
        {
            float s = 0f; int n = 0;
            for (int a = 0; a < 16; a++)
                for (int k = 1; k <= 3; k++)
                {
                    float ang = a * Mathf.PI / 8f, rr = t.r * k / 3f;
                    s += H0(t.x + rr * (float)Math.Cos(ang), t.z + rr * (float)Math.Sin(ang)); n++;
                }
            t.y = Math.Max(2.5f, s / n);
        }

        roads = new List<Road>();
        roadGrid = new Dictionary<long, List<int>>();
        // A: ring avenue north end -> mountains -> summit
        AddRoad("北线公路", 0f, new[] {
            V(580, 866), V(585, 1100), V(640, 1500), V(760, 2050), V(660, 2700), V(400, 3300),
            V(560, 4000), V(900, 4600), V(1100, 4900), V(1350, 5250), V(1500, 5550), V(1420, 6100),
            V(1560, 6280), V(1820, 6420), V(1880, 6700), V(1920, 7000), V(1750, 7300), V(1480, 7440) }, startY: 0f, maxGrade: 0.10f);
        // the summit platform is carved at the height the road reaches
        var summit = towns.Find(t => t.kind == 4);
        summit.y = roads[0].py[roads[0].py.Length - 1] - 0.05f;
        // B: coastal road west end -> west port -> forest town -> joins A
        AddRoad("西海岸公路", 0.012f, new[] {
            V(-466, -650), V(-800, -655), V(-1300, -650), V(-1900, -610), V(-2600, -560), V(-3300, -500),
            V(-3900, -430), V(-4450, -250), V(-4950, 450), V(-5000, 1400), V(-4650, 2400), V(-4000, 3100),
            V(-3300, 3400), V(-2500, 3650), V(-1500, 3600), V(-500, 3420), V(400, 3300) }, startY: 0f);
        // C: coastal road east end -> east coast town -> wind farm -> joins A
        AddRoad("东海岸公路", 0.024f, new[] {
            V(1986, -650), V(2300, -648), V(2800, -620), V(3400, -540), V(4000, -470), V(4400, -400),
            V(4900, -300), V(5500, 150), V(5950, 1000), V(6150, 1900), V(6000, 2600), V(5500, 3500),
            V(4500, 4250), V(3300, 4800), V(2300, 5250), V(1500, 5550) }, startY: 0f);
        // D: town loops (short side streets)
        AddRoad("西港镇环路", 0.036f, new[] { V(-4080, -560), V(-4100, -300), V(-3900, -230), V(-3700, -300), V(-3720, -480) }, null);
        AddRoad("东岸镇环路", 0.036f, new[] { V(4220, -520), V(4200, -280), V(4400, -220), V(4600, -280), V(4600, -480) }, null);
        AddRoad("北山镇横街", 0.036f, new[] { V(920, 5020), V(1100, 4900), V(1280, 4780) }, null);
        AddRoad("松林镇横街", 0.036f, new[] { V(-3420, 3240), V(-3300, 3400), V(-3180, 3560) }, null);
    }

    static Vector2 V(float x, float z) => new Vector2(x, z);

    static void AddRoad(string name, float yOff, Vector2[] ctrl, float? startY, float maxGrade = 0.07f)
    {
        var rd = new Road { name = name, ctrl = ctrl, yOff = yOff };
        // Catmull-Rom centreline, resampled every 4 m.
        var pts = new List<Vector2>();
        for (int i = 0; i < ctrl.Length - 1; i++)
        {
            Vector2 p0 = ctrl[Math.Max(i - 1, 0)], p1 = ctrl[i], p2 = ctrl[i + 1], p3 = ctrl[Math.Min(i + 2, ctrl.Length - 1)];
            int steps = Math.Max(4, (int)(Vector2.Distance(p1, p2) / 2f));
            for (int s = 0; s < steps; s++)
            {
                float t = s / (float)steps, t2 = t * t, t3 = t2 * t;
                pts.Add(0.5f * (2f * p1 + (-p0 + p2) * t + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2 + (-p0 + 3f * p1 - 3f * p2 + p3) * t3));
            }
        }
        pts.Add(ctrl[ctrl.Length - 1]);
        var even = new List<Vector2> { pts[0] };
        float acc = 0f;
        for (int i = 1; i < pts.Count; i++)
        {
            Vector2 a = pts[i - 1], b = pts[i];
            float seg = Vector2.Distance(a, b);
            while (acc + seg >= 4f)
            {
                float need = 4f - acc;
                a = Vector2.Lerp(a, b, need / seg); seg -= need; acc = 0f;
                even.Add(a);
            }
            acc += seg;
        }
        if (Vector2.Distance(even[even.Count - 1], pts[pts.Count - 1]) > 0.5f) even.Add(pts[pts.Count - 1]);

        int n = even.Count;
        rd.px = new float[n]; rd.pz = new float[n]; rd.py = new float[n];
        var raw = new float[n];
        var pin = new float[n]; var pinned = new bool[n];
        for (int i = 0; i < n; i++)
        {
            rd.px[i] = even[i].x; rd.pz[i] = even[i].y;
            // raw height: terrain averaged across the corridor
            float s = 0f;
            for (int k = -2; k <= 2; k++)
                for (int j = -2; j <= 2; j++)
                    s += HTown(even[i].x + k * 30f, even[i].y + j * 30f);
            raw[i] = Math.Max(s / 25f, 1.0f);
            foreach (var t in towns)
            {
                float d = Vector2.Distance(even[i], new Vector2(t.x, t.z));
                if (d < t.r && t.kind != 4) { pinned[i] = true; pin[i] = t.y + 0.05f; }
            }
            if (CoreDist(even[i].x, even[i].y) < 1f) { pinned[i] = true; pin[i] = 0.004f; }
        }
        if (startY.HasValue)
            for (int i = 0; i < Math.Min(18, n); i++) { pinned[i] = true; pin[i] = startY.Value + 0.004f; }
        // end joins an earlier road: match its height there
        if (roads.Count > 0)
        {
            for (int end = 0; end < 2; end++)
            {
                int idx = end == 0 ? 0 : n - 1;
                if (pinned[idx]) continue;
                if (QueryRoad(rd.px[idx], rd.pz[idx], 12f, out _, out float jy))
                    for (int k = 0; k < Math.Min(10, n); k++)
                    {
                        int ii = end == 0 ? k : n - 1 - k;
                        pinned[ii] = true; pin[ii] = jy;
                    }
            }
        }
        // smooth (window +-80 m) with pins, then limit grade to 7 %
        float[] y = (float[])raw.Clone();
        var tmp = new float[n];
        for (int it = 0; it < 4; it++)
        {
            for (int i = 0; i < n; i++) if (pinned[i]) y[i] = pin[i];
            for (int i = 0; i < n; i++)
            {
                float s = 0f; int c = 0;
                for (int k = Math.Max(0, i - 20); k <= Math.Min(n - 1, i + 20); k++) { s += y[k]; c++; }
                tmp[i] = s / c;
            }
            Array.Copy(tmp, y, n);
        }
        for (int i = 0; i < n; i++) if (pinned[i]) y[i] = pin[i];
        float g = maxGrade * 4f;
        for (int it = 0; it < 2; it++)
        {
            for (int i = 1; i < n; i++) if (!pinned[i]) y[i] = Math.Min(Math.Max(y[i], y[i - 1] - g), y[i - 1] + g);
            for (int i = n - 2; i >= 0; i--) if (!pinned[i]) y[i] = Math.Min(Math.Max(y[i], y[i + 1] - g), y[i + 1] + g);
        }
        // a final light smooth for comfortable vertical curves
        for (int i = 2; i < n - 2; i++) if (!pinned[i]) tmp[i] = (y[i - 2] + y[i - 1] + y[i] + y[i + 1] + y[i + 2]) / 5f; else tmp[i] = y[i];
        for (int i = 2; i < n - 2; i++) y[i] = tmp[i];
        for (int i = 0; i < n; i++) rd.py[i] = y[i] + yOff;

        int ri = roads.Count;
        roads.Add(rd);
        for (int i = 0; i < n; i++)
        {
            long k = CellKey(rd.px[i], rd.pz[i]);
            if (!roadGrid.TryGetValue(k, out var l)) { l = new List<int>(); roadGrid[k] = l; }
            l.Add((ri << 20) | i);
        }
    }

    static long CellKey(float x, float z) => Key((int)Math.Floor(x / GridCell), (int)Math.Floor(z / GridCell));

    /// Nearest road centreline within maxDist: distance and road surface y.
    static bool QueryRoad(float x, float z, float maxDist, out float dist, out float y)
    {
        dist = float.MaxValue; y = 0f;
        if (roadGrid == null) return false;
        int r = (int)Math.Ceiling(maxDist / GridCell);
        int gx = (int)Math.Floor(x / GridCell), gz = (int)Math.Floor(z / GridCell);
        float best = maxDist * maxDist; bool found = false;
        for (int dz = -r; dz <= r; dz++)
            for (int dx = -r; dx <= r; dx++)
            {
                if (!roadGrid.TryGetValue(Key(gx + dx, gz + dz), out var l)) continue;
                foreach (int packed in l)
                {
                    var rd = roads[packed >> 20]; int i = packed & 0xFFFFF;
                    int j = Math.Min(i + 1, rd.px.Length - 1);
                    if (j == i) continue;
                    float ax = rd.px[i], az = rd.pz[i], bx = rd.px[j], bz = rd.pz[j];
                    float vx = bx - ax, vz = bz - az, wx = x - ax, wz = z - az;
                    float t = Math.Max(0f, Math.Min(1f, (wx * vx + wz * vz) / (vx * vx + vz * vz)));
                    float qx = ax + vx * t - x, qz = az + vz * t - z;
                    float d2 = qx * qx + qz * qz;
                    if (d2 < best) { best = d2; found = true; y = Lerp(rd.py[i], rd.py[j], t) - rd.yOff; }
                }
            }
        if (found) dist = (float)Math.Sqrt(best);
        return found;
    }

    static float TotalRoadKm()
    {
        float s = 0f;
        foreach (var r in roads) s += r.px.Length * 4f / 1000f;
        return s;
    }

    // ------------------------------------------------------------------
    // Chunk generation (worker thread)
    // ------------------------------------------------------------------
    static ChunkData ComputeChunk(int cx, int cz, int lod, bool sync)
    {
        int res = lod == 0 ? (Quality >= 1 ? 100 : 72) : lod == 1 ? 50 : 25;
        float x0 = cx * ChunkSize, z0 = cz * ChunkSize, step = ChunkSize / res;
        var d = new ChunkData { lod = lod };
        int g = res + 3;                       // 1-cell border for normals
        var hh = new float[g * g];
        for (int j = 0; j < g; j++)
            for (int i = 0; i < g; i++)
                hh[j * g + i] = Height(x0 + (i - 1) * step, z0 + (j - 1) * step);

        int vr = res + 1;
        int skirtV = 4 * vr;
        d.tv = new Vector3[vr * vr + skirtV];
        d.tn = new Vector3[d.tv.Length];
        d.tc = new Color32[d.tv.Length];
        var tris = new List<int>(res * res * 6 + res * 24);
        for (int j = 0; j < vr; j++)
            for (int i = 0; i < vr; i++)
            {
                float x = x0 + i * step, z = z0 + j * step;
                float h = hh[(j + 1) * g + i + 1];
                float hl = hh[(j + 1) * g + i], hr = hh[(j + 1) * g + i + 2];
                float hd = hh[j * g + i + 1], hu = hh[(j + 2) * g + i + 1];
                var n = new Vector3(hl - hr, 2f * step, hd - hu).normalized;
                int vi = j * vr + i;
                d.tv[vi] = new Vector3(x, h, z);
                d.tn[vi] = n;
                d.tc[vi] = Splat(x, z, h, n.y);
            }
        for (int j = 0; j < res; j++)
            for (int i = 0; i < res; i++)
            {
                int a = j * vr + i, b = a + 1, c = a + vr, e = c + 1;
                tris.Add(a); tris.Add(c); tris.Add(b);
                tris.Add(b); tris.Add(c); tris.Add(e);
            }
        // skirts hide LOD cracks between neighbouring chunks
        int sv = vr * vr;
        int[][] edges = new int[4][];
        for (int e = 0; e < 4; e++)
        {
            edges[e] = new int[vr];
            for (int k = 0; k < vr; k++)
            {
                int src = e == 0 ? k : e == 1 ? (res * vr + k) : e == 2 ? (k * vr) : (k * vr + res);
                edges[e][k] = src;
                var p = d.tv[src];
                d.tv[sv + e * vr + k] = new Vector3(p.x, p.y - 6f, p.z);
                d.tn[sv + e * vr + k] = d.tn[src];
                d.tc[sv + e * vr + k] = d.tc[src];
            }
            for (int k = 0; k < res; k++)
            {
                int a = edges[e][k], b = edges[e][k + 1], c = sv + e * vr + k, f = c + 1;
                // two-sided so winding never matters
                tris.Add(a); tris.Add(b); tris.Add(c); tris.Add(b); tris.Add(f); tris.Add(c);
                tris.Add(a); tris.Add(c); tris.Add(b); tris.Add(b); tris.Add(c); tris.Add(f);
            }
        }
        d.tt = tris.ToArray();

        BuildRoadGeometry(d, x0, z0);
        if (lod <= 1) BuildTrees(d, cx, cz, x0, z0, lod);
        return d;
    }

    /// Vertex colour = splat weights: r rock, g sand, b snow, a dirt.
    static Color32 Splat(float x, float z, float h, float ny)
    {
        float rock = SmoothStep(0.80f, 0.62f, ny);
        rock = Math.Max(rock, SmoothStep(260f, 420f, h) * 0.55f);
        float inland = z - CoastZ(x);
        float sand = (1f - SmoothStep(30f, 120f, inland)) * (1f - SmoothStep(3f, 7f, h));
        float snow = SmoothStep(380f, 470f, h) * SmoothStep(0.6f, 0.8f, ny);
        float dirt = 0f;
        if (QueryRoad(x, z, RoadHalf + 6f, out float rd, out _)) dirt = 1f - SmoothStep(RoadHalf + 1f, RoadHalf + 6f, rd);
        dirt = Math.Max(dirt, 0.35f * SmoothStep(0.25f, 0.65f, Fbm(x * 0.004f + 3f, z * 0.004f, 3)));
        return new Color32((byte)(rock * 255), (byte)(sand * 255), (byte)(snow * 255), (byte)(dirt * 255));
    }

    static void BuildRoadGeometry(ChunkData d, float x0, float z0)
    {
        foreach (var rd in roads)
        {
            int n = rd.px.Length;
            for (int i = 0; i < n - 1; i++)
            {
                float mx = (rd.px[i] + rd.px[i + 1]) * 0.5f, mz = (rd.pz[i] + rd.pz[i + 1]) * 0.5f;
                if (mx < x0 || mx >= x0 + ChunkSize || mz < z0 || mz >= z0 + ChunkSize) continue;
                Vector3 a = new Vector3(rd.px[i], rd.py[i], rd.pz[i]);
                Vector3 b = new Vector3(rd.px[i + 1], rd.py[i + 1], rd.pz[i + 1]);
                Vector3 sa = Side(rd, i), sb = Side(rd, i + 1);
                float v0 = i * 4f / 14f, v1 = (i + 1) * 4f / 14f;
                // asphalt
                RQuad(d, d.rtRoad, a - sa * RoadHalf, b - sb * RoadHalf, b + sb * RoadHalf, a + sa * RoadHalf, 0f, 1.75f, v0 * 1.75f, v1 * 1.75f);
                // shoulders / skirts (vertical, down into the ground)
                Vector3 dn = Vector3.down * 1.2f;
                RQuadRaw(d, d.rtShoulder, a - sa * RoadHalf + dn, b - sb * RoadHalf + dn, b - sb * RoadHalf, a - sa * RoadHalf, -sa, v0, v1);
                RQuadRaw(d, d.rtShoulder, a + sa * RoadHalf, b + sb * RoadHalf, b + sb * RoadHalf + dn, a + sa * RoadHalf + dn, sa, v0, v1);
                // markings: edge lines + dashed centre
                Vector3 up = Vector3.up * 0.015f;
                Strip(d, d.rtW, a, b, sa, sb, -RoadHalf + 0.45f, 0.15f, up, v0, v1);
                Strip(d, d.rtW, a, b, sa, sb, RoadHalf - 0.45f, 0.15f, up, v0, v1);
                if ((i / 2) % 3 != 2) Strip(d, d.rtY, a, b, sa, sb, 0f, 0.15f, up, v0, v1);
            }
        }
    }

    static Vector3 Side(Road rd, int i)
    {
        int a = Math.Max(0, i - 1), b = Math.Min(rd.px.Length - 1, i + 1);
        var t = new Vector3(rd.px[b] - rd.px[a], 0f, rd.pz[b] - rd.pz[a]).normalized;
        return new Vector3(t.z, 0f, -t.x);   // right-hand side
    }

    static void Strip(ChunkData d, List<int> list, Vector3 a, Vector3 b, Vector3 sa, Vector3 sb, float off, float w, Vector3 up, float v0, float v1)
    {
        RQuad(d, list, a + sa * (off - w) + up, b + sb * (off - w) + up, b + sb * (off + w) + up, a + sa * (off + w) + up, 0f, 1f, v0, v1);
    }

    static void RQuad(ChunkData d, List<int> list, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float u0, float u1, float v0, float v1)
    {
        int b = d.rv.Count;
        d.rv.Add(p0); d.rv.Add(p1); d.rv.Add(p2); d.rv.Add(p3);
        var n = Vector3.Cross(p1 - p0, p3 - p0).normalized;
        if (n.y < 0f) n = -n;
        d.rn.Add(n); d.rn.Add(n); d.rn.Add(n); d.rn.Add(n);
        d.ru.Add(new Vector2(u0, v0)); d.ru.Add(new Vector2(u0, v1)); d.ru.Add(new Vector2(u1, v1)); d.ru.Add(new Vector2(u1, v0));
        // p0 left-start, p1 left-end, p2 right-end, p3 right-start: seen from above clockwise
        list.Add(b); list.Add(b + 1); list.Add(b + 2); list.Add(b); list.Add(b + 2); list.Add(b + 3);
    }

    static void RQuadRaw(ChunkData d, List<int> list, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, Vector3 n, float v0, float v1)
    {
        int b = d.rv.Count;
        d.rv.Add(p0); d.rv.Add(p1); d.rv.Add(p2); d.rv.Add(p3);
        d.rn.Add(n); d.rn.Add(n); d.rn.Add(n); d.rn.Add(n);
        d.ru.Add(new Vector2(0f, v0)); d.ru.Add(new Vector2(0f, v1)); d.ru.Add(new Vector2(0.15f, v1)); d.ru.Add(new Vector2(0.15f, v0));
        // two-sided
        list.Add(b); list.Add(b + 1); list.Add(b + 2); list.Add(b); list.Add(b + 2); list.Add(b + 3);
        list.Add(b); list.Add(b + 2); list.Add(b + 1); list.Add(b); list.Add(b + 3); list.Add(b + 2);
    }

    // ------------------------------------------------------------------
    // Trees (merged per chunk; trunks get capsule colliders near the player)
    // ------------------------------------------------------------------
    static void BuildTrees(ChunkData d, int cx, int cz, float x0, float z0, int lod)
    {
        var rng = new System.Random(cx * 73856093 ^ cz * 19349663);
        int tries = Quality >= 1 ? 2600 : 1300;
        if (lod == 1) tries /= 2;
        for (int k = 0; k < tries; k++)
        {
            float x = x0 + (float)rng.NextDouble() * ChunkSize, z = z0 + (float)rng.NextDouble() * ChunkSize;
            double roll = rng.NextDouble();
            float forest = 0.5f + 0.5f * Fbm(x * 0.0011f + 11f, z * 0.0011f - 4f, 4);
            float north = SmoothStep(1500f, 4500f, z);
            float dens = SmoothStep(0.45f, 0.75f, forest) * (0.35f + 0.65f * north) + 0.04f;
            dens *= 1f - SmoothStep(3600f, 5000f, x) * 0.85f;  // farmland east: few trees
            if (roll > dens) continue;
            if (CoreDist(x, z) < 120f) continue;
            float h = Height(x, z);
            if (h < 2.5f || h > 420f) continue;
            if (QueryRoad(x, z, RoadHalf + 9f, out _, out _)) continue;
            bool inTown = false;
            foreach (var t in towns) if ((x - t.x) * (x - t.x) + (z - t.z) * (z - t.z) < (t.r + 15f) * (t.r + 15f)) { inTown = true; break; }
            if (inTown) continue;
            float hx = Height(x + 3f, z) - h, hz = Height(x, z + 3f) - h;
            if (hx * hx + hz * hz > 4.5f) continue;            // too steep (> ~35 deg)
            bool pine = h > 180f || rng.NextDouble() < north * 0.6;
            float th = pine ? 11f + (float)rng.NextDouble() * 9f : 7f + (float)rng.NextDouble() * 6f;
            float yaw = (float)rng.NextDouble() * Mathf.PI;
            AddTree(d, new Vector3(x, h - 0.2f, z), th, yaw, pine, rng);
            if (lod == 0) d.trunks.Add(new Vector4(x, h, z, th));
        }
    }

    static void AddTree(ChunkData d, Vector3 p, float h, float yaw, bool pine, System.Random rng)
    {
        float tr = pine ? 0.22f + h * 0.008f : 0.18f + h * 0.01f;
        float trunkH = pine ? h * 0.9f : h * 0.45f;
        // trunk: 4-sided tapered prism
        for (int s = 0; s < 4; s++)
        {
            float a0 = yaw + s * Mathf.PI / 2f, a1 = a0 + Mathf.PI / 2f;
            var b0 = p + new Vector3((float)Math.Cos(a0), 0f, (float)Math.Sin(a0)) * tr;
            var b1 = p + new Vector3((float)Math.Cos(a1), 0f, (float)Math.Sin(a1)) * tr;
            var t0 = p + new Vector3((float)Math.Cos(a0) * tr * 0.45f, trunkH, (float)Math.Sin(a0) * tr * 0.45f);
            var t1 = p + new Vector3((float)Math.Cos(a1) * tr * 0.45f, trunkH, (float)Math.Sin(a1) * tr * 0.45f);
            FQuad(d, d.ftBark, b0, t0, t1, b1, 0f, 1f, 0f, trunkH / 3f, false);
        }
        if (pine)
        {
            // three tiers of crossed cards, narrowing upwards
            for (int tier = 0; tier < 3; tier++)
            {
                float y0 = h * (0.28f + tier * 0.22f), y1 = y0 + h * 0.38f;
                float w = h * (0.42f - tier * 0.11f);
                for (int c = 0; c < 3; c++)
                    Card(d, tier == 2 ? d.ftLeafA : d.ftLeafB, p, yaw + c * Mathf.PI / 3f, w, y0, y1);
            }
        }
        else
        {
            float y0 = h * 0.32f, y1 = h;
            float w = h * 0.75f;
            for (int c = 0; c < 3; c++)
                Card(d, c == 0 ? d.ftLeafB : d.ftLeafA, p, yaw + c * Mathf.PI / 3f, w, y0, y1);
            // a horizontal card caps the crown so it reads round from above
            float r = w * 0.42f, ym = y0 + (y1 - y0) * 0.62f;
            FQuad(d, d.ftLeafA, p + new Vector3(-r, ym, -r), p + new Vector3(-r, ym, r), p + new Vector3(r, ym, r), p + new Vector3(r, ym, -r), 0f, 1f, 0f, 1f, true);
            FQuad(d, d.ftLeafA, p + new Vector3(r, ym, -r), p + new Vector3(r, ym, r), p + new Vector3(-r, ym, r), p + new Vector3(-r, ym, -r), 0f, 1f, 0f, 1f, true);
        }
    }

    static void Card(ChunkData d, List<int> list, Vector3 p, float ang, float w, float y0, float y1)
    {
        var s = new Vector3((float)Math.Cos(ang), 0f, (float)Math.Sin(ang)) * (w * 0.5f);
        FQuad(d, list, p - s + Vector3.up * y0, p - s + Vector3.up * y1, p + s + Vector3.up * y1, p + s + Vector3.up * y0, 0f, 1f, 0f, 1f, true);
        FQuad(d, list, p + s + Vector3.up * y0, p + s + Vector3.up * y1, p - s + Vector3.up * y1, p - s + Vector3.up * y0, 1f, 0f, 0f, 1f, true);
    }

    static void FQuad(ChunkData d, List<int> list, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, float u0, float u1, float v0, float v1, bool upNormal)
    {
        int b = d.fv.Count;
        d.fv.Add(p0); d.fv.Add(p1); d.fv.Add(p2); d.fv.Add(p3);
        var n = upNormal ? new Vector3(0f, 1f, 0f) : Vector3.Cross(p1 - p0, p3 - p0).normalized;
        if (upNormal) n = (Vector3.Cross(p1 - p0, p3 - p0).normalized * 0.4f + Vector3.up).normalized;
        d.fn.Add(n); d.fn.Add(n); d.fn.Add(n); d.fn.Add(n);
        d.fu.Add(new Vector2(u0, v0)); d.fu.Add(new Vector2(u0, v1)); d.fu.Add(new Vector2(u1, v1)); d.fu.Add(new Vector2(u1, v0));
        list.Add(b); list.Add(b + 1); list.Add(b + 2); list.Add(b); list.Add(b + 2); list.Add(b + 3);
    }

    // ------------------------------------------------------------------
    // Apply on the main thread
    // ------------------------------------------------------------------
    static void ApplyChunk(ChunkState c, ChunkData d)
    {
        if (c.go == null)
        {
            c.go = new GameObject($"bw_chunk_{c.cx}_{c.cz}");
            c.go.transform.SetParent(root.transform, false);
            c.go.layer = NewCityBuilder.LayerGround;
            c.go.AddComponent<MeshFilter>();
            var mr = c.go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mTerrain;
            mr.shadowCastingMode = ShadowCastingMode.Off;
        }
        // fresh meshes every apply: a mesh a MeshCollider still uses is
        // never edited (that would re-cook it on the main thread)
        ClearColliders(c);
        if (c.terrain != null) UnityEngine.Object.Destroy(c.terrain);
        if (c.road != null) { UnityEngine.Object.Destroy(c.road); c.road = null; }
        c.terrain = new Mesh { name = "BW_terrain" }; c.terrain.indexFormat = IndexFormat.UInt32;
        c.terrain.vertices = d.tv; c.terrain.normals = d.tn; c.terrain.colors32 = d.tc;
        c.terrain.triangles = d.tt;
        c.terrain.RecalculateBounds();
        c.go.GetComponent<MeshFilter>().sharedMesh = c.terrain;

        // roads
        Transform rt = c.go.transform.Find("road");
        if (d.rv.Count > 0)
        {
            if (rt == null)
            {
                var g = new GameObject("road"); g.transform.SetParent(c.go.transform, false);
                g.layer = NewCityBuilder.LayerGround;
                g.AddComponent<MeshFilter>();
                var mr = g.AddComponent<MeshRenderer>();
                mr.sharedMaterials = new[] { mRoad, mShoulder, mPaintW, mPaintY };
                mr.shadowCastingMode = ShadowCastingMode.Off;
                rt = g.transform;
            }
            c.road = new Mesh { name = "BW_road" }; c.road.indexFormat = IndexFormat.UInt32;
            c.road.SetVertices(d.rv); c.road.SetNormals(d.rn); c.road.SetUVs(0, d.ru);
            c.road.subMeshCount = 4;
            c.road.SetTriangles(d.rtRoad, 0); c.road.SetTriangles(d.rtShoulder, 1);
            c.road.SetTriangles(d.rtW, 2); c.road.SetTriangles(d.rtY, 3);
            c.road.RecalculateBounds();
            rt.GetComponent<MeshFilter>().sharedMesh = c.road;
        }
        else if (rt != null) UnityEngine.Object.Destroy(rt.gameObject);

        // trees
        Transform ft = c.go.transform.Find("trees");
        if (ft != null) UnityEngine.Object.Destroy(ft.gameObject);
        if (c.trees != null) { UnityEngine.Object.Destroy(c.trees); c.trees = null; }
        if (d.fv.Count > 0)
        {
            var g = new GameObject("trees"); g.transform.SetParent(c.go.transform, false);
            g.layer = NewCityBuilder.LayerFoliage;
            c.trees = new Mesh { name = "BW_trees" }; c.trees.indexFormat = IndexFormat.UInt32;
            c.trees.SetVertices(d.fv); c.trees.SetNormals(d.fn); c.trees.SetUVs(0, d.fu);
            c.trees.subMeshCount = 3;
            c.trees.SetTriangles(d.ftBark, 0); c.trees.SetTriangles(d.ftLeafA, 1); c.trees.SetTriangles(d.ftLeafB, 2);
            c.trees.RecalculateBounds();
            g.AddComponent<MeshFilter>().sharedMesh = c.trees;
            var mr = g.AddComponent<MeshRenderer>();
            mr.sharedMaterials = new[] { mBark, mLeafA, mLeafB };
            mr.shadowCastingMode = Quality >= 1 && d.lod == 0 ? ShadowCastingMode.On : ShadowCastingMode.Off;
        }

        c.data = d;
        c.lod = d.lod;
    }

    static void ClearColliders(ChunkState c)
    {
        if (c.tCol != null) UnityEngine.Object.Destroy(c.tCol);
        if (c.rCol != null) UnityEngine.Object.Destroy(c.rCol);
        if (c.trunkCols != null) UnityEngine.Object.Destroy(c.trunkCols);
        c.tCol = null; c.rCol = null; c.trunkCols = null; c.hasCollider = false;
    }

    static void StartBake(ChunkState c)
    {
        int tid = c.terrain.GetInstanceID();
        int rid = c.road != null && c.road.vertexCount > 0 ? c.road.GetInstanceID() : 0;
        c.bakeBusy = true;
        c.bakeTask = Task.Run(() =>
        {
            Physics.BakeMesh(tid, false);
            if (rid != 0) Physics.BakeMesh(rid, false);
        });
    }

    static void BakeNow(ChunkState c)
    {
        Physics.BakeMesh(c.terrain.GetInstanceID(), false);
        if (c.road != null && c.road.vertexCount > 0) Physics.BakeMesh(c.road.GetInstanceID(), false);
        c.bakeBusy = true; c.bakeTask = Task.CompletedTask;
        FinishBake(c);
    }

    static void FinishBake(ChunkState c)
    {
        c.bakeBusy = false; c.bakeTask = null;
        if (c.go == null || c.lod != 0) return;
        ClearColliders(c);
        c.tCol = c.go.AddComponent<MeshCollider>();
        c.tCol.sharedMesh = c.terrain;
        var rt = c.go.transform.Find("road");
        if (rt != null && c.road != null && c.road.vertexCount > 0)
        {
            c.rCol = rt.gameObject.AddComponent<MeshCollider>();
            c.rCol.sharedMesh = c.road;
            RegisterStreetCollider?.Invoke(c.rCol.GetInstanceID());
        }
        if (c.data != null && c.data.trunks.Count > 0)
        {
            c.trunkCols = new GameObject("trunks");
            c.trunkCols.transform.SetParent(c.go.transform, false);
            c.trunkCols.layer = NewCityBuilder.LayerProp;
            foreach (var t in c.data.trunks)
            {
                var cc = c.trunkCols.AddComponent<CapsuleCollider>();
                cc.center = new Vector3(t.x, t.y + 2.5f, t.z);
                cc.radius = 0.35f; cc.height = 5f; cc.direction = 1;
            }
        }
        c.hasCollider = true;
    }

    // ------------------------------------------------------------------
    // Materials
    // ------------------------------------------------------------------
    static Texture2D Tex(string n) => Resources.Load<Texture2D>("NewCity/" + n);

    static Material Std(Texture2D tex, Color tint, float gloss)
    {
        var m = new Material(Shader.Find("Standard")) { name = "BW_mat" };
        if (tex != null) m.mainTexture = tex;
        m.color = tint; m.SetFloat("_Glossiness", gloss); m.SetFloat("_Metallic", 0f);
        owned.Add(m);
        return m;
    }

    static Material Cutout(Texture2D tex, Color tint)
    {
        var m = Std(tex, tint, 0.02f);
        m.SetFloat("_Mode", 1f);
        m.SetFloat("_Cutoff", 0.45f);
        m.SetInt("_Cull", 0);
        m.EnableKeyword("_ALPHATEST_ON");
        m.renderQueue = 2450;
        return m;
    }

    static void CreateMaterials()
    {
        var sh = Shader.Find("Custom/BigWorldTerrain");
        if (sh != null)
        {
            mTerrain = new Material(sh) { name = "BW_terrain" };
            mTerrain.SetTexture("_GrassTex", Tex("grass"));
            mTerrain.SetTexture("_RockTex", Tex("concrete"));
            mTerrain.SetTexture("_SandTex", Tex("soil"));
            mTerrain.SetTexture("_DirtTex", Tex("soil"));
            owned.Add(mTerrain);
        }
        else
        {
            Debug.LogWarning("BIGWORLD Custom/BigWorldTerrain missing (add it to Always Included Shaders); using Standard grass");
            mTerrain = Std(Tex("grass"), new Color(0.80f, 0.86f, 0.80f), 0.02f);
            mTerrain.mainTextureScale = new Vector2(1f, 1f);
        }
        mRoad = Std(Tex("asphalt"), new Color(0.92f, 0.92f, 0.94f), 0.08f);
        mShoulder = Std(Tex("concrete"), new Color(0.62f, 0.60f, 0.56f), 0.05f);
        mPaintW = Std(Tex("paint"), new Color(0.86f, 0.86f, 0.84f), 0.1f);
        mPaintY = Std(Tex("paint"), new Color(0.92f, 0.70f, 0.16f), 0.1f);
        mBark = Std(Tex("bark"), Color.white, 0.02f);
        mLeafA = Cutout(Tex("leafcardA"), new Color(0.94f, 1.0f, 0.94f));
        mLeafB = Cutout(Tex("leafcardB"), new Color(0.80f, 0.90f, 0.80f));
        mOcean = Std(Tex("water"), new Color(0.30f, 0.50f, 0.66f), 0.8f);
        mOcean.SetFloat("_Metallic", 0.06f);
        mOcean.mainTextureScale = new Vector2(600f, 600f);
    }

    static void BuildOcean()
    {
        // One huge plane below the existing sea (-0.75): only visible where
        // the land drops under it, i.e. the new coast.
        var go = new GameObject("bw_ocean");
        go.transform.SetParent(root.transform, false);
        var m = new Mesh { name = "BW_ocean" };
        float x0 = -14000f, x1 = 16000f, z0 = -12000f, z1 = 16000f, y = -0.9f;
        m.vertices = new[] { new Vector3(x0, y, z0), new Vector3(x0, y, z1), new Vector3(x1, y, z1), new Vector3(x1, y, z0) };
        m.normals = new[] { Vector3.up, Vector3.up, Vector3.up, Vector3.up };
        m.uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) };
        m.triangles = new[] { 0, 1, 2, 0, 2, 3 };
        m.RecalculateBounds();
        owned.Add(m);
        go.AddComponent<MeshFilter>().sharedMesh = m;
        var mr = go.AddComponent<MeshRenderer>();
        mr.sharedMaterial = mOcean;
        mr.shadowCastingMode = ShadowCastingMode.Off;
    }

    // ------------------------------------------------------------------
    // Towns and landmarks (built once, main thread)
    // ------------------------------------------------------------------
    class MB
    {
        public List<Vector3> v = new List<Vector3>(); public List<Vector3> n = new List<Vector3>();
        public List<Vector2> u = new List<Vector2>(); public List<int> t = new List<int>();
        public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector2 ua, Vector2 ub, Vector2 uc, Vector2 ud)
        {
            int i = v.Count;
            var nor = Vector3.Cross(b - a, d - a).normalized;
            v.Add(a); v.Add(b); v.Add(c); v.Add(d);
            n.Add(nor); n.Add(nor); n.Add(nor); n.Add(nor);
            u.Add(ua); u.Add(ub); u.Add(uc); u.Add(ud);
            t.Add(i); t.Add(i + 1); t.Add(i + 2); t.Add(i); t.Add(i + 2); t.Add(i + 3);
        }
    }

    static Dictionary<string, MB> mbs;
    static MB B(string mat) { if (!mbs.TryGetValue(mat, out var m)) { m = new MB(); mbs[mat] = m; } return m; }

    static Material TownMat(string key)
    {
        if (townMats.TryGetValue(key, out var m)) return m;
        switch (key)
        {
            case "roof": m = Std(Tex("roof"), Color.white, 0.05f); break;
            case "white": m = Std(null, new Color(0.92f, 0.92f, 0.90f), 0.2f); break;
            case "red": m = Std(null, new Color(0.72f, 0.12f, 0.10f), 0.3f); break;
            case "metal": m = Std(null, new Color(0.55f, 0.57f, 0.60f), 0.5f); break;
            case "dark": m = Std(null, new Color(0.16f, 0.17f, 0.19f), 0.4f); break;
            case "lamp":
                m = Std(null, new Color(1f, 0.95f, 0.8f), 0.4f);
                m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", new Color(1.6f, 1.4f, 1.0f)); break;
            case "beacon":
                m = Std(null, new Color(0.9f, 0.1f, 0.1f), 0.4f);
                m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", new Color(1.2f, 0.1f, 0.08f)); break;
            case "signGas":
                m = Std(Tex("sign_gas"), Color.white, 0.4f);
                m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", new Color(0.38f, 0.38f, 0.38f));
                m.SetTexture("_EmissionMap", Tex("sign_gas")); break;
            case "gaspump": m = Std(Tex("gaspump"), Color.white, 0.35f); break;
            default: m = Std(Tex(key), Color.white, key.StartsWith("shop") ? 0.35f : 0.12f); break;
        }
        townMats[key] = m;
        return m;
    }

    /// Oriented box: sides tiled (uS per metre horizontally, vS per metre up), top uses topMat.
    static void OBox(Vector3 c, Vector3 s, float yawDeg, string side, string top, float uS, float vS, float uOff = 0f)
    {
        var q = Quaternion.Euler(0f, yawDeg, 0f);
        Vector3 P(float x, float y, float z) => c + q * new Vector3(x * s.x * 0.5f, y * s.y * 0.5f, z * s.z * 0.5f);
        var sm = B(side);
        float vT = s.y * vS;
        // -z face, +z face, -x face, +x face (outward winding)
        sm.Quad(P(1, -1, -1), P(-1, -1, -1), P(-1, 1, -1), P(1, 1, -1), new Vector2(uOff + s.x * uS, 0), new Vector2(uOff, 0), new Vector2(uOff, vT), new Vector2(uOff + s.x * uS, vT));
        sm.Quad(P(-1, -1, 1), P(1, -1, 1), P(1, 1, 1), P(-1, 1, 1), new Vector2(uOff + s.x * uS, 0), new Vector2(uOff, 0), new Vector2(uOff, vT), new Vector2(uOff + s.x * uS, vT));
        sm.Quad(P(-1, -1, -1), P(-1, -1, 1), P(-1, 1, 1), P(-1, 1, -1), new Vector2(uOff + s.z * uS, 0), new Vector2(uOff, 0), new Vector2(uOff, vT), new Vector2(uOff + s.z * uS, vT));
        sm.Quad(P(1, -1, 1), P(1, -1, -1), P(1, 1, -1), P(1, 1, 1), new Vector2(uOff + s.z * uS, 0), new Vector2(uOff, 0), new Vector2(uOff, vT), new Vector2(uOff + s.z * uS, vT));
        if (top != null)
            B(top).Quad(P(-1, 1, -1), P(-1, 1, 1), P(1, 1, 1), P(1, 1, -1), new Vector2(0, 0), new Vector2(0, s.z * 0.1f), new Vector2(s.x * 0.1f, s.z * 0.1f), new Vector2(s.x * 0.1f, 0));
    }

    static void Collide(GameObject parent, Vector3 c, Vector3 s, float yaw, int layer)
    {
        var g = new GameObject("col");
        g.transform.SetParent(parent.transform, false);
        g.transform.localPosition = c;
        g.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
        g.layer = layer;
        g.AddComponent<BoxCollider>().size = s;
    }

    static readonly string[] Facades = { "facadeA", "facadeB", "facadeC" };
    static readonly string[] ShopTex = { "shopA", "shopB", "shopC", "shopD", "shopE", "shopF", "shopG", "shopH", "shopI", "shopJ", "shopK", "shopL" };

    static void BuildTowns()
    {
        foreach (var t in towns)
        {
            mbs = new Dictionary<string, MB>();
            var go = new GameObject("bw_town_" + t.name);
            go.transform.SetParent(root.transform, false);
            var rng = new System.Random(1000 + t.kind);
            int placed = 0;
            if (t.kind != 4 && t.kind != 6) placed = TownBuildings(t, go, rng);
            if (t.kind == 1) Lighthouse(go, t);
            if (t.kind == 4) Summit(go, t);
            if (t.kind == 6) WindFarm(go, t, rng);
            if (t.kind == 2 || t.kind == 5 || t.kind == 3) GasStation(go, t);
            FlushMeshes(go);
            Debug.Log($"BIGWORLD town {t.name} y={t.y:F1} buildings={placed}");
        }
        mbs = null;
    }

    static int TownBuildings(Town t, GameObject go, System.Random rng)
    {
        var placedC = new List<Vector3>(); // x,z,radius
        int count = 0;
        foreach (var rd in roads)
        {
            for (int i = 2; i < rd.px.Length - 2; i += 6)
            {
                float dx = rd.px[i] - t.x, dz = rd.pz[i] - t.z;
                if (dx * dx + dz * dz > (t.r - 25f) * (t.r - 25f)) continue;
                var side = Side(rd, i);
                float yaw = Mathf.Atan2(side.x, side.z) * Mathf.Rad2Deg;   // local z = away from road
                for (int sgn = -1; sgn <= 1; sgn += 2)
                    for (int row = 0; row < 2; row++)
                    {
                        if (rng.NextDouble() < 0.25) continue;
                        float w = 10f + (float)rng.NextDouble() * 10f;
                        float d = 10f + (float)rng.NextDouble() * 6f;
                        int floors = 1 + rng.Next(t.kind == 3 || t.kind == 2 ? 3 : 4);
                        float off = RoadHalf + 5f + d * 0.5f + row * 22f;
                        var c = new Vector3(rd.px[i], t.y, rd.pz[i]) + side * (sgn * off);
                        float rad = Mathf.Sqrt(w * w + d * d) * 0.5f;
                        if ((c.x - t.x) * (c.x - t.x) + (c.z - t.z) * (c.z - t.z) > (t.r - 10f) * (t.r - 10f)) continue;
                        if (QueryRoad(c.x, c.z, d * 0.5f + RoadHalf + 3f, out _, out _)) continue;
                        bool hit = false;
                        foreach (var p in placedC) if ((p.x - c.x) * (p.x - c.x) + (p.y - c.z) * (p.y - c.z) < (p.z + rad + 2f) * (p.z + rad + 2f)) { hit = true; break; }
                        if (hit) continue;
                        placedC.Add(new Vector3(c.x, c.z, rad));
                        float by = yaw + (sgn > 0 ? 0f : 180f);
                        House(go, c, w, d, floors, by, row == 0 && rng.NextDouble() < 0.6, rng);
                        count++;
                    }
            }
        }
        return count;
    }

    static void House(GameObject go, Vector3 basePos, float w, float d, int floors, float yaw, bool shop, System.Random rng)
    {
        // base sinks 0.6 m into the ground so it sits flush on the pad
        float sink = 0.6f, y = basePos.y - sink;
        string fac = Facades[rng.Next(Facades.Length)];
        float uOff = rng.Next(4) * 0.25f;
        if (shop)
        {
            float hS = 4.2f + sink;
            var c = new Vector3(basePos.x, y + hS * 0.5f, basePos.z);
            OBox(c, new Vector3(w, hS, d), yaw, ShopTex[rng.Next(ShopTex.Length)], "roof", 1f / w, 1f / hS);
            y += hS;
        }
        float fh = 3f, hU = floors * fh + (shop ? 0f : sink);
        if (floors > 0)
        {
            var c = new Vector3(basePos.x, y + hU * 0.5f, basePos.z);
            OBox(c, new Vector3(w, hU, d), yaw, fac, "roof", 1f / 12f, 1f / 12f, uOff);
        }
        float total = (shop ? 4.2f + sink : 0f) + hU;
        Collide(go, new Vector3(basePos.x, basePos.y - sink + total * 0.5f, basePos.z), new Vector3(w, total, d), yaw, NewCityBuilder.LayerBuilding);
        // parapet
        var top = new Vector3(basePos.x, basePos.y - sink + total + 0.4f, basePos.z);
        OBox(top, new Vector3(w + 0.3f, 0.8f, d + 0.3f), yaw, "roof", "roof", 0.25f, 0.25f);
    }

    static void GasStation(GameObject go, Town t)
    {
        // on the main road at the town edge
        Road rd = roads[0]; int bi = -1; float bd = float.MaxValue;
        foreach (var r in roads)
            for (int i = 0; i < r.px.Length; i++)
            {
                float d = Mathf.Abs(Mathf.Sqrt((r.px[i] - t.x) * (r.px[i] - t.x) + (r.pz[i] - t.z) * (r.pz[i] - t.z)) - (t.r - 40f));
                if (d < bd) { bd = d; bi = i; rd = r; }
            }
        if (bi < 0) return;
        var side = Side(rd, bi);
        var fwd = new Vector3(-side.z, 0f, side.x);
        float yaw = Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg;
        var c = new Vector3(rd.px[bi], t.y, rd.pz[bi]) + side * (RoadHalf + 16f);
        if (QueryRoad(c.x, c.z, RoadHalf + 12f, out float dd, out _) && dd < RoadHalf + 10f) c -= side * (2f * (RoadHalf + 16f));
        var q = Quaternion.Euler(0f, yaw, 0f);
        // canopy on four columns
        OBox(c + Vector3.up * 5.6f, new Vector3(20f, 0.8f, 12f), yaw, "white", "roof", 0.1f, 0.5f);
        OBox(c + Vector3.up * 5.6f + q * new Vector3(0f, 0f, -6.05f), new Vector3(20f, 0.8f, 0.1f), yaw, "signGas", null, 1f / 20f, 1f / 0.8f);
        foreach (var o in new[] { new Vector3(-7, 0, -4), new Vector3(7, 0, -4), new Vector3(-7, 0, 4), new Vector3(7, 0, 4) })
        {
            OBox(c + q * o + Vector3.up * 2.6f, new Vector3(0.4f, 5.2f, 0.4f), yaw, "metal", null, 1f, 0.2f);
            Collide(go, c + q * o + Vector3.up * 2.6f, new Vector3(0.4f, 5.2f, 0.4f), yaw, NewCityBuilder.LayerProp);
        }
        foreach (float px in new[] { -3.5f, 3.5f })
        {
            var pc = c + q * new Vector3(px, 0f, 0f) + Vector3.up * 0.9f;
            OBox(pc, new Vector3(1.0f, 1.8f, 0.6f), yaw, "gaspump", "dark", 1f, 1f / 1.8f);
            Collide(go, pc, new Vector3(1.0f, 1.8f, 0.6f), yaw, NewCityBuilder.LayerProp);
        }
        // kiosk
        var kc = c + q * new Vector3(0f, 0f, 14f);
        OBox(kc + Vector3.up * 1.8f, new Vector3(14f, 4.2f, 8f), yaw, "shopE", "roof", 1f / 14f, 1f / 4.2f);
        Collide(go, kc + Vector3.up * 1.8f, new Vector3(14f, 4.2f, 8f), yaw, NewCityBuilder.LayerBuilding);
    }

    static void Lighthouse(GameObject go, Town t)
    {
        // on the headland south-west of the port, just above the beach
        float x = t.x - 260f, z = CoastZ(t.x - 260f) + 70f;
        float h = Math.Max(Height(x, z), 2f);
        var p = new Vector3(x, h, z);
        for (int i = 0; i < 8; i++)
        {
            float r = 3.2f - i * 0.22f;
            OBox(p + Vector3.up * (i * 3.5f + 1.75f), new Vector3(r * 2f, 3.5f, r * 2f), 22.5f * i, i % 2 == 0 ? "white" : "red", null, 0.3f, 0.3f);
        }
        OBox(p + Vector3.up * 29f, new Vector3(3.2f, 2.0f, 3.2f), 0f, "lamp", "dark", 1f, 1f);
        OBox(p + Vector3.up * 30.4f, new Vector3(4.0f, 0.8f, 4.0f), 0f, "dark", "dark", 1f, 1f);
        Collide(go, p + Vector3.up * 14f, new Vector3(6.4f, 28f, 6.4f), 0f, NewCityBuilder.LayerBuilding);
    }

    static void Summit(GameObject go, Town t)
    {
        var p = new Vector3(t.x, t.y, t.z);
        // viewing deck railing ring
        for (int i = 0; i < 24; i++)
        {
            float a = i * Mathf.PI * 2f / 24f;
            var c = p + new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a)) * (t.r - 8f) + Vector3.up * 0.55f;
            float yaw = -a * Mathf.Rad2Deg;
            OBox(c, new Vector3(0.08f, 1.1f, 2f * Mathf.PI * (t.r - 8f) / 24f), yaw, "metal", "metal", 1f, 1f);
            Collide(go, c, new Vector3(0.2f, 1.1f, 2f * Mathf.PI * (t.r - 8f) / 24f), yaw, NewCityBuilder.LayerProp);
        }
        // radio mast: four legs + braces, red beacon on top
        var m = p + new Vector3(25f, 0f, 25f);
        float H = 60f;
        for (int k = 0; k < 4; k++)
        {
            var o = new Vector3((k & 1) == 0 ? -1.2f : 1.2f, 0f, (k & 2) == 0 ? -1.2f : 1.2f);
            OBox(m + o + Vector3.up * H * 0.5f, new Vector3(0.18f, H, 0.18f), 0f, "red", null, 1f, 0.1f);
        }
        for (int s = 1; s < 12; s++)
            OBox(m + Vector3.up * (s * H / 12f), new Vector3(2.6f, 0.12f, 2.6f), 0f, "white", "white", 1f, 1f);
        OBox(m + Vector3.up * (H + 0.6f), new Vector3(0.8f, 1.2f, 0.8f), 0f, "beacon", "beacon", 1f, 1f);
        Collide(go, m + Vector3.up * H * 0.5f, new Vector3(2.6f, H, 2.6f), 0f, NewCityBuilder.LayerBuilding);
        // small hut
        OBox(p + new Vector3(-20f, 1.8f, 10f), new Vector3(8f, 3.6f, 6f), 0f, "facadeC", "roof", 1f / 12f, 1f / 12f);
        Collide(go, p + new Vector3(-20f, 1.8f, 10f), new Vector3(8f, 3.6f, 6f), 0f, NewCityBuilder.LayerBuilding);
    }

    static void WindFarm(GameObject go, Town t, System.Random rng)
    {
        // barn + silo at the farm, turbines on the surrounding fields
        var p = new Vector3(t.x, t.y, t.z);
        OBox(p + new Vector3(40f, 4f, 40f), new Vector3(24f, 8f, 14f), 20f, "barracks_wall", "roof", 1f / 12f, 1f / 8f);
        Collide(go, p + new Vector3(40f, 4f, 40f), new Vector3(24f, 8f, 14f), 20f, NewCityBuilder.LayerBuilding);
        OBox(p + new Vector3(62f, 7f, 58f), new Vector3(6f, 14f, 6f), 0f, "metal", "metal", 0.5f, 0.2f);
        Collide(go, p + new Vector3(62f, 7f, 58f), new Vector3(6f, 14f, 6f), 0f, NewCityBuilder.LayerBuilding);
        int made = 0;
        for (int k = 0; k < 40 && made < 9; k++)
        {
            float a = (float)rng.NextDouble() * Mathf.PI * 2f, r = 380f + (float)rng.NextDouble() * 700f;
            float x = t.x + Mathf.Cos(a) * r, z = t.z + Mathf.Sin(a) * r;
            if (QueryRoad(x, z, 40f, out _, out _)) continue;
            float h = Height(x, z);
            if (h < 3f) continue;
            Turbine(go, new Vector3(x, h, z), (float)rng.NextDouble() * 360f);
            made++;
        }
    }

    static void Turbine(GameObject go, Vector3 p, float yaw)
    {
        float H = 70f;
        for (int i = 0; i < 7; i++)
        {
            float w = 3.4f - i * 0.3f;
            OBox(p + Vector3.up * (i * 10f + 5f - 1f), new Vector3(w, 10f, w), 22.5f * i, "white", null, 0.3f, 0.1f);
        }
        var q = Quaternion.Euler(0f, yaw, 0f);
        OBox(p + Vector3.up * (H + 1.5f) + q * new Vector3(0f, 0f, -1.5f), new Vector3(3f, 3f, 8f), yaw, "white", "white", 0.3f, 0.3f);
        Collide(go, p + Vector3.up * (H * 0.5f), new Vector3(3.4f, H, 3.4f), 0f, NewCityBuilder.LayerBuilding);
        // rotor: its own object so Tick can spin it
        var hub = new GameObject("bw_rotor");
        hub.transform.SetParent(go.transform, false);
        hub.transform.localPosition = p + Vector3.up * (H + 1.5f) + q * new Vector3(0f, 0f, 3f);
        hub.transform.localRotation = q;
        var spin = new GameObject("spin");
        spin.transform.SetParent(hub.transform, false);
        var mb = new MB();
        for (int b = 0; b < 3; b++)
        {
            var r = Quaternion.Euler(0f, 0f, b * 120f);
            Vector3 a0 = r * new Vector3(-0.9f, 0.8f, 0f), a1 = r * new Vector3(-0.3f, 30f, 0f), a2 = r * new Vector3(0.4f, 30f, 0f), a3 = r * new Vector3(1.1f, 0.8f, 0f);
            mb.Quad(a0, a1, a2, a3, Vector2.zero, Vector2.up, Vector2.one, Vector2.right);
            mb.Quad(a3, a2, a1, a0, Vector2.zero, Vector2.up, Vector2.one, Vector2.right);
        }
        var mesh = new Mesh { name = "BW_rotor" };
        mesh.SetVertices(mb.v); mesh.SetNormals(mb.n); mesh.SetUVs(0, mb.u); mesh.SetTriangles(mb.t, 0);
        mesh.RecalculateBounds();
        owned.Add(mesh);
        spin.AddComponent<MeshFilter>().sharedMesh = mesh;
        spin.AddComponent<MeshRenderer>().sharedMaterial = TownMat("white");
        rotors.Add(spin.transform);
    }

    static void FlushMeshes(GameObject go)
    {
        foreach (var kv in mbs)
        {
            var mb = kv.Value;
            if (mb.v.Count == 0) continue;
            var mesh = new Mesh { name = "BW_town" };
            if (mb.v.Count > 65000) mesh.indexFormat = IndexFormat.UInt32;
            mesh.SetVertices(mb.v); mesh.SetNormals(mb.n); mesh.SetUVs(0, mb.u); mesh.SetTriangles(mb.t, 0);
            mesh.RecalculateBounds();
            owned.Add(mesh);
            var g = new GameObject("m_" + kv.Key);
            g.transform.SetParent(go.transform, false);
            g.layer = NewCityBuilder.LayerBuilding;
            g.AddComponent<MeshFilter>().sharedMesh = mesh;
            g.AddComponent<MeshRenderer>().sharedMaterial = TownMat(kv.Key);
        }
    }
}
