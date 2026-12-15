using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

// MapTopDown: procedural top-down (俯视) map textures for the minimap disc
// and the big-map overlay, baked once per map and cached (never per frame).
//
// Sources of truth, per map:
//  * newcity  -- layout constants from NewCityBuilder / NewCityStage2*
//                (city grid RoadLines/BlockCenters, ring avenue x=580,
//                airport x[700,1780] z[-600,-80] + runway (1240,-500)
//                980x45, base x[700,1780] z[20,800] + internal roads,
//                east ultra runway x=1900 z[-600,800], coastal road
//                z=-650, beach z[-700,-665], sea south of z=-700,
//                venues ClubCenter/PoolCenter from NewCityStage3Venues).
//  * shenzhen -- the same Resources/Shenzhen/sz_layout.txt records the
//                builder consumes (E bounds, G asphalt quads, B platform
//                fills, D/p expressway decks, S building slots).
//  * burnin   -- live world geometry: renderer bounds for the extent and
//                a vertex splat classified by chunk material name
//                (Sea/Waves/Street/Buildings/Transparent/Misc/Opaque).
//                Falls back to a schematic if meshes are not readable.
//
// Texture convention: pixel (0,0) is the south-west corner, +x east,
// +z north (north at the top when drawn with GUI.DrawTexture).
public static class MapTopDown
{
    public class Place
    {
        public string name;
        public Vector3 pos;      // world XZ (y unused)
        public Color col;
        public Place(string n, float x, float z, Color c) { name = n; pos = new Vector3(x, 0f, z); col = c; }
    }

    public class View
    {
        public Texture2D tex;
        public float minX, maxX, minZ, maxZ;
        public readonly List<Place> places = new List<Place>();
        public float RangeX { get { return Mathf.Max(1f, maxX - minX); } }
        public float RangeZ { get { return Mathf.Max(1f, maxZ - minZ); } }
        // World -> UV (u east, v north).
        public Vector2 Uv(Vector3 w)
        {
            return new Vector2((w.x - minX) / RangeX, (w.z - minZ) / RangeZ);
        }
    }

    static readonly Dictionary<string, View> Cache = new Dictionary<string, View>();

    public static View Get(string mapId, Transform worldRoot)
    {
        if (mapId == null) mapId = "newcity";
        if (Cache.TryGetValue(mapId, out var v) && v != null && v.tex != null) return v;
        try
        {
            if (mapId == "newcity") v = BakeNewCity();
            else if (mapId == ShenzhenBuilder.MapId) v = BakeShenzhen();
            else v = BakeBurnin(worldRoot);
        }
        catch (Exception e)
        {
            Debug.LogWarning("MAPTOPDOWN bake failed for " + mapId + ": " + e.Message);
            v = BakeFallback(mapId);
        }
        Cache[mapId] = v;
        Debug.Log($"MAPTOPDOWN baked {mapId} tex={v.tex.width}x{v.tex.height} bounds x[{v.minX:F0},{v.maxX:F0}] z[{v.minZ:F0},{v.maxZ:F0}] places={v.places.Count}");
        return v;
    }

    // ------------------------------------------------------------------
    // Painter: world-space raster helpers over a Color32 buffer.
    // ------------------------------------------------------------------
    class Painter
    {
        public readonly int W, H;
        public readonly float minX, maxX, minZ, maxZ;
        readonly Color32[] px;

        public Painter(float minX, float maxX, float minZ, float maxZ)
        {
            this.minX = minX; this.maxX = maxX; this.minZ = minZ; this.maxZ = maxZ;
            float aspect = (maxX - minX) / Mathf.Max(1f, maxZ - minZ);
            if (aspect >= 1f) { W = 1024; H = Mathf.Clamp(Mathf.RoundToInt(1024f / aspect), 384, 1024); }
            else { H = 1024; W = Mathf.Clamp(Mathf.RoundToInt(1024f * aspect), 384, 1024); }
            px = new Color32[W * H];
        }

        float Px(float x) { return (x - minX) / (maxX - minX) * W; }
        float Py(float z) { return (z - minZ) / (maxZ - minZ) * H; }
        float Sx { get { return W / (maxX - minX); } }   // px per metre, x
        float Sz { get { return H / (maxZ - minZ); } }   // px per metre, z

        public void Fill(Color c)
        {
            var c32 = (Color32)c;
            for (int i = 0; i < px.Length; i++) px[i] = c32;
        }

        void Plot(int x, int y, Color32 c)
        {
            if (x < 0 || x >= W || y < 0 || y >= H) return;
            px[y * W + x] = c;
        }

        // Axis-aligned world rect (x0<x1, z0<z1).
        public void Rect(float x0, float z0, float x1, float z1, Color c)
        {
            int xa = Mathf.FloorToInt(Px(Mathf.Min(x0, x1))), xb = Mathf.CeilToInt(Px(Mathf.Max(x0, x1)));
            int ya = Mathf.FloorToInt(Py(Mathf.Min(z0, z1))), yb = Mathf.CeilToInt(Py(Mathf.Max(z0, z1)));
            var c32 = (Color32)c;
            for (int y = ya; y < yb; y++)
                for (int x = xa; x < xb; x++) Plot(x, y, c32);
        }

        public void RectC(float cx, float cz, float w, float d, Color c)
        {
            Rect(cx - w * 0.5f, cz - d * 0.5f, cx + w * 0.5f, cz + d * 0.5f, c);
        }

        // Outline of a world rect, line width in metres.
        public void RectOutline(float x0, float z0, float x1, float z1, float wid, Color c)
        {
            Rect(x0, z0, x1, z0 + wid, c); Rect(x0, z1 - wid, x1, z1, c);
            Rect(x0, z0, x0 + wid, z1, c); Rect(x1 - wid, z0, x1, z1, c);
        }

        public void Circle(float cx, float cz, float r, Color c)
        {
            int xa = Mathf.FloorToInt(Px(cx - r)), xb = Mathf.CeilToInt(Px(cx + r));
            int ya = Mathf.FloorToInt(Py(cz - r)), yb = Mathf.CeilToInt(Py(cz + r));
            var c32 = (Color32)c;
            for (int y = ya; y <= yb; y++)
                for (int x = xa; x <= xb; x++)
                {
                    float wx = minX + (x + 0.5f) / Sx, wz = minZ + (y + 0.5f) / Sz;
                    float dx = wx - cx, dz = wz - cz;
                    if (dx * dx + dz * dz <= r * r) Plot(x, y, c32);
                }
        }

        // Thick world-space line segment (round caps via distance test).
        public void Line(float x0, float z0, float x1, float z1, float wid, Color c)
        {
            float hw = wid * 0.5f;
            int xa = Mathf.FloorToInt(Px(Mathf.Min(x0, x1) - hw)), xb = Mathf.CeilToInt(Px(Mathf.Max(x0, x1) + hw));
            int ya = Mathf.FloorToInt(Py(Mathf.Min(z0, z1) - hw)), yb = Mathf.CeilToInt(Py(Mathf.Max(z0, z1) + hw));
            float dx = x1 - x0, dz = z1 - z0;
            float len2 = Mathf.Max(1e-6f, dx * dx + dz * dz);
            var c32 = (Color32)c;
            for (int y = ya; y <= yb; y++)
                for (int x = xa; x <= xb; x++)
                {
                    float wx = minX + (x + 0.5f) / Sx, wz = minZ + (y + 0.5f) / Sz;
                    float t = Mathf.Clamp01(((wx - x0) * dx + (wz - z0) * dz) / len2);
                    float ex = wx - (x0 + dx * t), ez = wz - (z0 + dz * t);
                    if (ex * ex + ez * ez <= hw * hw) Plot(x, y, c32);
                }
        }

        // Convex quad from 4 world corners (either winding).
        public void Quad(Vector2 a, Vector2 b, Vector2 c, Vector2 d, Color col)
        {
            float x0 = Mathf.Min(Mathf.Min(a.x, b.x), Mathf.Min(c.x, d.x));
            float x1 = Mathf.Max(Mathf.Max(a.x, b.x), Mathf.Max(c.x, d.x));
            float z0 = Mathf.Min(Mathf.Min(a.y, b.y), Mathf.Min(c.y, d.y));
            float z1 = Mathf.Max(Mathf.Max(a.y, b.y), Mathf.Max(c.y, d.y));
            int xa = Mathf.FloorToInt(Px(x0)), xb = Mathf.CeilToInt(Px(x1));
            int ya = Mathf.FloorToInt(Py(z0)), yb = Mathf.CeilToInt(Py(z1));
            var c32 = (Color32)col;
            for (int y = ya; y <= yb; y++)
                for (int x = xa; x <= xb; x++)
                {
                    var p = new Vector2(minX + (x + 0.5f) / Sx, minZ + (y + 0.5f) / Sz);
                    if (InTri(p, a, b, c) || InTri(p, a, c, d)) Plot(x, y, c32);
                }
        }

        static bool InTri(Vector2 p, Vector2 a, Vector2 b, Vector2 c)
        {
            float d1 = Cross(b - a, p - a), d2 = Cross(c - b, p - b), d3 = Cross(a - c, p - c);
            bool neg = d1 < 0f || d2 < 0f || d3 < 0f;
            bool pos = d1 > 0f || d2 > 0f || d3 > 0f;
            return !(neg && pos);
        }
        static float Cross(Vector2 a, Vector2 b) { return a.x * b.y - a.y * b.x; }

        // Rotated rect (yaw degrees, 0 = width along +x).
        public void RotRect(float cx, float cz, float w, float d, float yawDeg, Color c)
        {
            float rad = yawDeg * Mathf.Deg2Rad;
            var ux = new Vector2(Mathf.Cos(rad), Mathf.Sin(rad));
            var uz = new Vector2(-Mathf.Sin(rad), Mathf.Cos(rad));
            var ctr = new Vector2(cx, cz);
            Quad(ctr - ux * w * 0.5f - uz * d * 0.5f, ctr + ux * w * 0.5f - uz * d * 0.5f,
                 ctr + ux * w * 0.5f + uz * d * 0.5f, ctr - ux * w * 0.5f + uz * d * 0.5f, c);
        }

        // Single splat disc in PIXELS (burnin vertex splat).
        public void Splat(float wx, float wz, int rPx, Color c)
        {
            int cx = Mathf.RoundToInt(Px(wx)), cy = Mathf.RoundToInt(Py(wz));
            var c32 = (Color32)c;
            for (int y = cy - rPx; y <= cy + rPx; y++)
                for (int x = cx - rPx; x <= cx + rPx; x++)
                    if ((x - cx) * (x - cx) + (y - cy) * (y - cy) <= rPx * rPx) Plot(x, y, c32);
        }

        public Texture2D Finish(string name)
        {
            var tex = new Texture2D(W, H, TextureFormat.RGBA32, true);
            tex.name = name;
            tex.SetPixels32(px);
            tex.Apply(true);
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.anisoLevel = 4;
            return tex;
        }
    }

    // Palette (top-down game-map colours).
    static Color C(int hex)
    {
        return new Color(((hex >> 16) & 0xFF) / 255f, ((hex >> 8) & 0xFF) / 255f, (hex & 0xFF) / 255f, 1f);
    }
    static readonly Color Sea = C(0x2E6DA4), SeaDeep = C(0x265E8F), Sand = C(0xE3D29B);
    static readonly Color Grass = C(0x7FA35A), GrassDark = C(0x6B9150), Park = C(0x5E9A52);
    static readonly Color Urban = C(0xB8B2A4), Block = C(0xC9C2B2), Plaza = C(0xD8CDB8);
    static readonly Color Roof = C(0x8D8578), RoofB = C(0x9A8F7C), RoofC = C(0x7E7A72);
    static readonly Color Road = C(0x3C4046), RoadLight = C(0x4A4F57), CentreLine = C(0xF2D06B);
    static readonly Color Concrete = C(0xA9ADB0), Apron = C(0x9AA0A3), Runway = C(0x2F3338);
    static readonly Color BaseGrass = C(0x77815C), AirGrass = C(0x86A860);

    static float Hash01(int a, int b)
    {
        unchecked
        {
            int n = a * 374761393 + b * 668265263;
            n = (n ^ (n >> 13)) * 1274126177;
            return ((n ^ (n >> 16)) & 0xffff) / 65535f;
        }
    }

    // ------------------------------------------------------------------
    // 新城 (city + airport + base + east runway + coast)
    // ------------------------------------------------------------------
    static View BakeNewCity()
    {
        var v = new View { minX = -520f, maxX = 2020f, minZ = -780f, maxZ = 900f };
        var p = new Painter(v.minX, v.maxX, v.minZ, v.maxZ);

        p.Fill(Sea);
        p.Rect(v.minX, v.minZ, v.maxX, -730f, SeaDeep);                 // deeper water south
        // Land shape: city/south slab + east slab (L shape).
        p.Rect(-490f, -700f, 490f, 490f, Grass);
        p.Rect(450f, -710f, 1990f, 870f, Grass);
        p.Rect(-460f, -700f, 1980f, -665f, Sand);                       // beach
        p.Rect(700f, -600f, 1780f, -80f, AirGrass);                     // airport field
        p.Rect(700f, 20f, 1780f, 800f, BaseGrass);                      // military base
        p.Rect(1780f, -600f, 1980f, 860f, AirGrass);                    // east strip
        p.Rect(-490f, -490f, 490f, 490f, Urban);                        // city slab

        // City blocks (6x6, centres from NewCityBuilder) with roof masses.
        foreach (float bx in NewCityBuilder.BlockCenters)
            foreach (float bz in NewCityBuilder.BlockCenters)
            {
                p.RectC(bx, bz, NewCityBuilder.BlockNet, NewCityBuilder.BlockNet, Block);
                bool plaza = Mathf.Abs(bx + 75f) < 1f && Mathf.Abs(bz - 75f) < 1f;
                if (plaza)
                {
                    p.RectC(bx, bz, 118f, 118f, Plaza);
                    p.RectC(bx - 38f, bz + 38f, 34f, 34f, Park);
                    p.RectC(bx + 38f, bz + 38f, 34f, 34f, Park);
                    p.Circle(bx, bz + 8f, 13f, Sea);                    // plaza fountain
                    continue;
                }
                int seedX = Mathf.RoundToInt(bx), seedZ = Mathf.RoundToInt(bz);
                int n = 2 + (int)(Hash01(seedX, seedZ) * 3f);           // 2-4 roof masses
                for (int i = 0; i < n; i++)
                {
                    float ox = (Hash01(seedX + i * 17, seedZ) - 0.5f) * 62f;
                    float oz = (Hash01(seedX, seedZ + i * 29) - 0.5f) * 62f;
                    float w = 26f + Hash01(seedX + i * 7, seedZ + 3) * 34f;
                    float d = 26f + Hash01(seedX + 5, seedZ + i * 11) * 34f;
                    var rc = i % 3 == 0 ? Roof : i % 3 == 1 ? RoofB : RoofC;
                    p.RectC(bx + ox, bz + oz, w, d, rc);
                    p.RectC(bx + ox, bz + oz, w * 0.55f, d * 0.55f, RoofC);   // roof core
                }
            }

        // City road grid (RoadLines, 14 m carriageway) + centre lines.
        foreach (float r in NewCityBuilder.RoadLines)
        {
            p.Rect(r - 7f, -460f, r + 7f, 460f, Road);
            p.Rect(-460f, r - 7f, 460f, r + 7f, Road);
        }
        foreach (float r in NewCityBuilder.RoadLines)
        {
            p.Line(r, -460f, r, 460f, 1.2f, CentreLine);
            p.Line(-460f, r, 460f, r, 1.2f, CentreLine);
        }

        // Link roads: ring avenue, airport approach, base avenue, coast.
        p.Rect(569f, -620f, 591f, 860f, Road);                          // ring avenue x=580 w22
        p.Line(580f, -620f, 580f, 860f, 1.2f, CentreLine);
        p.Rect(455f, -158f, 947f, -142f, Road);                         // terminal approach z=-150
        p.Rect(455f, 292f, 700f, 308f, Road);                           // base avenue z=300
        p.Rect(-460f, -657f, 1980f, -643f, Road);                       // coastal road z=-650
        p.Line(-460f, -650f, 1980f, -650f, 1.2f, CentreLine);

        // Airport: apron, runway 09/27, parallel taxiway, terminal, tower, hangar.
        p.Rect(850f, -400f, 1500f, -215f, Apron);
        p.Rect(750f, -522.5f, 1730f, -477.5f, Runway);                  // 980x45 @ (1240,-500)
        for (float x = 780f; x < 1720f; x += 60f) p.Line(x, -500f, x + 30f, -500f, 2f, Color.white);
        p.Line(800f, -430f, 1680f, -430f, 18f, Apron);                  // parallel taxiway
        foreach (float cx in new[] { 800f, 1240f, 1680f }) p.Line(cx, -500f, cx, -400f, 16f, Apron);
        p.RectC(1150f, -150f, 360f, 48f, RoofB);                        // terminal
        p.RectC(1150f, -150f, 330f, 30f, Concrete);
        p.Circle(1620f, -160f, 14f, RoofC);                             // control tower
        p.RectC(1620f, -370f, 92f, 60f, Roof);                          // hangar

        // Military base: zones, internal roads, apron, taxiway, helipad, wall.
        p.Rect(760f, 330f, 1085f, 475f, Concrete);                      // parade ground
        p.Rect(1450f, 80f, 1720f, 420f, Block);                         // barracks zone
        p.Rect(1380f, 540f, 1740f, 780f, Apron);                        // fighter apron
        p.Rect(1380f, 637f, 1870f, 683f, Apron);                        // taxiway z=660 -> east gate
        float[][] baseRoadsX = { new[] { 55f, 735f, 1745f, 10f }, new[] { 300f, 700f, 1500f, 14f },
                                 new[] { 500f, 735f, 1745f, 12f }, new[] { 765f, 735f, 1380f, 10f } };
        foreach (var r in baseRoadsX) p.Rect(r[1], r[0] - r[3] * 0.5f, r[2], r[0] + r[3] * 0.5f, RoadLight);
        float[][] baseRoadsZ = { new[] { 735f, 55f, 765f, 12f }, new[] { 1100f, 20f, 500f, 14f },
                                 new[] { 1320f, 55f, 500f, 12f }, new[] { 1500f, 55f, 500f, 10f },
                                 new[] { 1745f, 55f, 500f, 12f }, new[] { 860f, 500f, 622f, 10f } };
        foreach (var r in baseRoadsZ) p.Rect(r[0] - r[3] * 0.5f, r[1], r[0] + r[3] * 0.5f, r[2], RoadLight);
        p.Circle(860f, 650f, 20f, Concrete);                            // Apache helipad
        p.Circle(860f, 650f, 13f, Apron);
        p.RectOutline(700f, 20f, 1780f, 800f, 4f, C(0x5A6248));         // base wall
        p.RectOutline(700f, -600f, 1780f, -80f, 3f, C(0x6E7A5E));       // airport fence

        // East ultra-long runway 18/36.
        p.Rect(1870f, -600f, 1930f, 800f, Runway);                      // 60 wide @ x=1900
        for (float z = -560f; z < 780f; z += 60f) p.Line(1900f, z, 1900f, z + 30f, 2f, Color.white);

        // Venues (footprints at their known centres).
        p.RectC(NewCityStage3Venues.ClubCenter.x, NewCityStage3Venues.ClubCenter.z, 54f, 40f, C(0x6E3A5E));
        p.RectC(NewCityStage3Venues.PoolCenter.x, NewCityStage3Venues.PoolCenter.z, 40f, 30f, C(0x2E6E6A));
        p.RectC(-395f, -375f, 44f, 34f, C(0x7A5A34));                   // mod shop (front -395,-366)

        v.tex = p.Finish("MapTopDown_newcity");
        v.places.Add(new Place("市民广场 · 出生点", NewCityBuilder.PlayerSpawn.x, NewCityBuilder.PlayerSpawn.z, C(0x0071E3)));
        v.places.Add(new Place("夜店", NewCityStage3Venues.ClubDoor.x, NewCityStage3Venues.ClubDoor.z, C(0xFF2D78)));
        v.places.Add(new Place("台球厅", NewCityStage3Venues.PoolDoor.x, NewCityStage3Venues.PoolDoor.z, C(0x00A896)));
        v.places.Add(new Place("改装店", -395f, -366f, C(0xFF9500)));
        v.places.Add(new Place("机场航站楼", 1150f, -150f, C(0x0A84FF)));
        v.places.Add(new Place("机场跑道", 1240f, -500f, C(0x5E5CE6)));
        v.places.Add(new Place("军事基地", 1240f, 410f, C(0x64D158)));
        v.places.Add(new Place("直升机停机坪", 860f, 650f, C(0xFFD60A)));
        v.places.Add(new Place("超长跑道", 1900f, 100f, C(0xBF5AF2)));
        return v;
    }

    // ------------------------------------------------------------------
    // 深城 (parsed from the builder's own layout records)
    // ------------------------------------------------------------------
    static float F(string s) { return float.Parse(s, CultureInfo.InvariantCulture); }

    static View BakeShenzhen()
    {
        float minX = -1063f, minZ = -1013f, maxX = 1063f, maxZ = 793f;
        var ta = Resources.Load<TextAsset>("Shenzhen/sz_layout");
        string[] lines = ta != null ? ta.text.Split('\n') : new string[0];
        foreach (var raw in lines)
        {
            if (raw.Length < 2 || raw[0] != 'E') continue;
            var q = raw.TrimEnd('\r').Split(' ');
            if (q.Length >= 5) { minX = F(q[1]); minZ = F(q[2]); maxX = F(q[3]); maxZ = F(q[4]); }
            break;
        }
        var v = new View { minX = minX, maxX = maxX, minZ = minZ, maxZ = maxZ };
        var p = new Painter(minX, maxX, minZ, maxZ);
        p.Fill(GrassDark);

        // Platforms first (block fills), then asphalt, decks, buildings.
        foreach (var raw in lines)
        {
            if (raw.Length < 2 || raw[0] != 'B') continue;
            var q = raw.TrimEnd('\r').Split(' ');
            if (q.Length < 6) continue;
            int kind = int.Parse(q[1], CultureInfo.InvariantCulture);
            float cx = F(q[2]), cz = F(q[3]), hx = F(q[4]), hz = F(q[5]);
            var col = kind == 1 ? Park : kind == 2 ? C(0xCFC4A8) : Plaza;
            p.Rect(cx - hx, cz - hz, cx + hx, cz + hz, col);
        }
        foreach (var raw in lines)
        {
            if (raw.Length < 2 || raw[0] != 'G') continue;
            var q = raw.TrimEnd('\r').Split(' ');
            if (q.Length < 9) continue;
            p.Quad(new Vector2(F(q[1]), F(q[2])), new Vector2(F(q[3]), F(q[4])),
                   new Vector2(F(q[5]), F(q[6])), new Vector2(F(q[7]), F(q[8])), Road);
        }
        // Expressway decks: D header then p points (x y z wl wr ...).
        int deckLeft = 0; Vector2 prev = Vector2.zero; float prevW = 0f; bool havePrev = false;
        foreach (var raw in lines)
        {
            if (raw.Length < 2) continue;
            var q = raw.TrimEnd('\r').Split(' ');
            if (q[0] == "D" && q.Length >= 3)
            {
                deckLeft = int.Parse(q[2], CultureInfo.InvariantCulture);
                havePrev = false;
            }
            else if (q[0] == "p" && q.Length >= 6 && deckLeft > 0)
            {
                var pt = new Vector2(F(q[1]), F(q[3]));
                float w = F(q[4]) + F(q[5]);
                if (havePrev) p.Line(prev.x, prev.y, pt.x, pt.y, Mathf.Max(6f, (prevW + w) * 0.5f), RoadLight);
                prev = pt; prevW = w; havePrev = true;
                deckLeft--;
            }
        }
        foreach (var raw in lines)
        {
            if (raw.Length < 2 || raw[0] != 'S') continue;
            var q = raw.TrimEnd('\r').Split(' ');
            if (q.Length < 9) continue;
            float cx = F(q[3]), cz = F(q[4]), w = F(q[5]), d = F(q[6]), yaw = F(q[7]), h = F(q[8]);
            var col = q[2] == "highrise" ? C(0x7E8CA3) : q[2] == "office" ? RoofB
                    : q[2] == "house" ? C(0xB08A6A) : h > 60f ? RoofC : Roof;
            // Slot yaw rotates the footprint about Y; top-down width axis
            // turns from +x toward -z, hence the sign flip for the painter.
            p.RotRect(cx, cz, w, d, -yaw, col);
        }

        v.tex = p.Finish("MapTopDown_shenzhen");
        v.places.Add(new Place("出生点", ShenzhenBuilder.PlayerSpawn.x, ShenzhenBuilder.PlayerSpawn.z, C(0x0071E3)));
        v.places.Add(new Place("深南大道", -300f, 0f, C(0xFF9500)));
        v.places.Add(new Place("深南大道", 450f, 0f, C(0xFF9500)));
        return v;
    }

    // ------------------------------------------------------------------
    // 橡胶城 (live-geometry vertex splat, classified by chunk material)
    // ------------------------------------------------------------------
    static View BakeBurnin(Transform worldRoot)
    {
        var rends = new List<Renderer>();
        if (worldRoot != null)
            foreach (var r in worldRoot.GetComponentsInChildren<Renderer>())
            {
                if (r == null || r.gameObject.name == "Apache") continue;
                rends.Add(r);
            }
        // Extent from street/building chunks (sea would swamp the city).
        bool have = false; Bounds b = new Bounds();
        foreach (var r in rends)
        {
            string mn = r.sharedMaterial != null ? r.sharedMaterial.name : "";
            if (!mn.Contains("Street") && !mn.Contains("Buildings")) continue;
            if (!have) { b = r.bounds; have = true; } else b.Encapsulate(r.bounds);
        }
        if (!have)
        {
            foreach (var r in rends)
            {
                if (!have) { b = r.bounds; have = true; } else b.Encapsulate(r.bounds);
            }
        }
        if (!have || b.size.x < 10f || b.size.z < 10f) return BakeFallback("burnin");

        float pad = 45f;
        var v = new View
        {
            minX = b.min.x - pad, maxX = b.max.x + pad,
            minZ = b.min.z - pad, maxZ = b.max.z + pad,
        };
        var p = new Painter(v.minX, v.maxX, v.minZ, v.maxZ);
        p.Fill(GrassDark);
        // Sea/waves chunk footprints first.
        foreach (var r in rends)
        {
            string mn = r.sharedMaterial != null ? r.sharedMaterial.name : "";
            if (!mn.Contains("Sea") && !mn.Contains("Waves")) continue;
            var rb = r.bounds;
            p.Rect(rb.min.x, rb.min.z, rb.max.x, rb.max.z, Sea);
        }
        // Vertex splat in material-priority order (later wins).
        string[] order = { "Street", "Misc", "Opaque", "Transparent", "Buildings" };
        Color[] cols = { Road, C(0x9A8F7C), C(0xA39A88), Park, Roof };
        int splatted = 0;
        foreach (int pass in new[] { 0, 1, 2, 3, 4 })
        {
            foreach (var r in rends)
            {
                string mn = r.sharedMaterial != null ? r.sharedMaterial.name : "";
                if (!mn.Contains(order[pass])) continue;
                var mf = r.GetComponent<MeshFilter>();
                if (mf == null || mf.sharedMesh == null || !mf.sharedMesh.isReadable) continue;
                Vector3[] verts;
                try { verts = mf.sharedMesh.vertices; } catch { continue; }
                if (verts == null || verts.Length == 0) continue;
                int step = Mathf.Max(1, verts.Length / 25000);
                var xf = mf.transform;
                for (int i = 0; i < verts.Length; i += step)
                {
                    var w = xf.TransformPoint(verts[i]);
                    p.Splat(w.x, w.z, pass == 0 ? 2 : 2, cols[pass]);
                    splatted++;
                }
            }
        }
        if (splatted < 200) return BakeFallback("burnin", v);
        v.tex = p.Finish("MapTopDown_burnin");
        // Grounded labels only: spawn def (39.3,32) and heli pad def
        // (-20,-40), both x worldScale 2.9 (DefineMaps).
        v.places.Add(new Place("出生点", 39.3f * 2.9f, 32f * 2.9f, C(0x0071E3)));
        v.places.Add(new Place("直升机停机坪", -20f * 2.9f, -40f * 2.9f, C(0xFFD60A)));
        return v;
    }

    static View BakeFallback(string mapId, View bounds = null)
    {
        var v = bounds ?? new View { minX = -450f, maxX = 450f, minZ = -550f, maxZ = 550f };
        var p = new Painter(v.minX, v.maxX, v.minZ, v.maxZ);
        p.Fill(Grass);
        p.Rect(v.minX, v.minZ, v.maxX, v.minZ + v.RangeZ * 0.16f, Sea);
        for (int i = 1; i < 7; i++)
        {
            float x = v.minX + v.RangeX * i / 7f, z = v.minZ + v.RangeZ * i / 7f;
            p.Line(x, v.minZ + v.RangeZ * 0.16f, x, v.maxZ, 14f, Road);
            p.Line(v.minX, z, v.maxX, z, 14f, Road);
        }
        v.tex = p.Finish("MapTopDown_fallback_" + mapId);
        if (v.places.Count == 0)
            v.places.Add(new Place("出生点", 39.3f * 2.9f, 32f * 2.9f, C(0x0071E3)));
        return v;
    }

    // ------------------------------------------------------------------
    // PUBG-style player marker: direction wedge + white-ring circle.
    // Baked once, wedge pointing UP (north); rotate with GUI matrix.
    // ------------------------------------------------------------------
    static Texture2D markerTex;
    public static Texture2D MarkerTexture()
    {
        if (markerTex != null) return markerTex;
        const int S = 128;
        var px = new Color32[S * S];
        float cx = S * 0.5f, cy = S * 0.42f;   // circle centre (texture space, y up)
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float dx = x - cx, dy = y - cy;
                float dist = Mathf.Sqrt(dx * dx + dy * dy);
                Color c = new Color(0f, 0f, 0f, 0f);
                // Direction wedge: cone above the circle, half-angle ~26 deg,
                // reaching near the texture top, soft alpha falloff.
                if (dy > 6f && dy < 58f)
                {
                    float halfW = 4f + dy * 0.48f;
                    if (Mathf.Abs(dx) < halfW)
                    {
                        float a = 0.55f * (1f - dy / 64f) * (1f - Mathf.Abs(dx) / halfW * 0.5f);
                        c = new Color(0.04f, 0.52f, 1f, a);
                    }
                }
                // Circle: white ring, blue centre, thin dark outline.
                if (dist <= 21f) c = new Color(0.10f, 0.10f, 0.12f, 1f);
                if (dist <= 19f) c = Color.white;
                if (dist <= 13f) c = new Color(0.04f, 0.52f, 1f, 1f);
                if (dist <= 5f) c = Color.white;
                px[y * S + x] = c;
            }
        markerTex = new Texture2D(S, S, TextureFormat.RGBA32, true);
        markerTex.name = "MapPlayerMarker";
        markerTex.SetPixels32(px);
        markerTex.Apply(true);
        markerTex.wrapMode = TextureWrapMode.Clamp;
        markerTex.filterMode = FilterMode.Bilinear;
        return markerTex;
    }
}
