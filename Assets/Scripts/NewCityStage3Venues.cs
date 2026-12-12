using System.Collections.Generic;
using UnityEngine;

// Stage-3 venue interiors for the enterable nightclub / billiard hall
// shells built by NewCityBuilder.VenueShell. Furniture-scale, real
// proportions, Standard shader only (already in the build).
// Stage-4 detail pass: procedural textures (wood / marble / velvet /
// carpet / poster / LED / bottle-wall / scoreboard, generated once and
// cached), shaped bottles + glassware, cushions, light beams (fake
// volumetrics instead of more point lights), entrance steps that block
// vehicles but not pedestrians, and a taller stage with the dancers
// moved to the stage lip so they read at real height.
//
// Both Build* methods return a root that is SetActive(false): the
// caller activates it when the player approaches / enters, so the
// furniture colliders and point lights cost nothing while away.
// Activate BEFORE the player crosses the door, otherwise colliders
// pop in around them. Materials are cached statically and shared
// between rebuilds (destroying a root does not leak new materials).
//
// Layers follow GameMain/NewCityBuilder: 10 Prop (blocks movement,
// never a ground surface), 12 CityBuilding (blocks + ground probe,
// e.g. the club stage the dancers stand on).
public static class NewCityStage3Venues
{
    public const int LayerProp = 10;
    public const int LayerBuilding = 12;

    // ---- nightclub: shell 40x8x30 centre (225,-350), door south z=-365
    public static readonly Vector3 ClubCenter = new Vector3(225f, 0f, -350f);
    public static readonly Vector3 ClubDoor = new Vector3(225f, 0f, -365f);
    public const float ClubDoorW = 3.6f, ClubDoorH = 2.6f;
    // Stage-4: stage raised 0.6 -> 0.9 (real club stages run 0.8-1.2m)
    // and the stage dancers moved to the lip (see DancerSpots). The
    // dancers themselves stay real height; the "small dancer" read was
    // distance + a low, deep stage, not body scale.
    public const float ClubStageTopY = 0.9f;
    // Real dancer height band; NormalizeDancerHeight targets the middle.
    public const float DancerTargetHeightM = 1.68f;
    // Entrance steps (vehicle block, both venues): two 0.16m risers to
    // a 0.32m threshold platform, one 0.16m step down inside. Walker
    // CharacterController stepOffset is 0.35m, so pedestrians climb
    // freely; the vehicle sweep (body band from 0.16m + low band
    // 0.01-0.21m, mount probe only for Street colliders) stops at the
    // vertical Prop-layer riser. Visible stone steps, no air wall.
    public const float EntranceStepRise = 0.16f;
    public const float EntrancePlatformY = 0.32f;
    public const float ClubDanceFloorY = 0.04f;
    // interior clear box x[205.4,244.6] z[-364.6,-335.4], ceiling y=7.7

    // ---- billiard hall: shell 30x6x20 centre (50,95), door south z=85
    public static readonly Vector3 PoolCenter = new Vector3(50f, 0f, 95f);
    public static readonly Vector3 PoolDoor = new Vector3(50f, 0f, 85f);
    public const float PoolDoorW = 3.0f, PoolDoorH = 2.6f;
    // interior clear box x[35.4,64.6] z[85.4,104.6], ceiling y=5.7

    // Main pool table, aligned with PoolGame's constants: playfield
    // 2.84x1.42 (cushion faces at x=+-1.42, z=+-0.71), cloth top
    // y=0.91 so ball centres sit at PoolGame's 0.955 (r=0.045).
    // Table outer footprint 3.1x1.7, nothing rises above y=0.91
    // (rail caps flush with the cloth top per the stage-3 spec).
    public static readonly Vector3 PoolTableCenter = new Vector3(50f, 0f, 95f);
    public const float PoolClothY = 0.91f;
    public const float PoolBallY = 0.955f;
    public const float PoolTableW = 3.1f, PoolTableD = 1.7f, PoolTableTopY = 0.91f;
    public const float PoolPlayfieldW = 2.84f, PoolPlayfieldD = 1.42f;
    public static readonly Vector2[] PoolPocketOffsets =
    {
        new Vector2(-1.42f, -0.71f), new Vector2(0f, -0.71f), new Vector2(1.42f, -0.71f),
        new Vector2(-1.42f, 0.71f), new Vector2(0f, 0.71f), new Vector2(1.42f, 0.71f),
    };

    // Collider tallies from the last build of each interior (furniture
    // Box/Capsule colliders only; shell colliders live in the builder
    // registry). Lets the caller log/verify without walking the tree.
    public static int ClubColliderCount { get; private set; }
    public static int PoolColliderCount { get; private set; }

    // 13 dancer spots: stage x5 (feet on stage top y=0.9), dance
    // floor x4 (feet on dance floor y=0.04), bar/booth side x4
    // (feet on floor y=0). Yaw is Unity degrees: 0 faces +z (north),
    // 90 faces +x (east), 180 faces -z (south, toward the audience),
    // 270 faces -x (west).
    public struct DancerSpot
    {
        public Vector3 pos;
        public float yawDeg;
        public DancerSpot(float x, float y, float z, float yaw)
        {
            pos = new Vector3(x, y, z);
            yawDeg = yaw;
        }
    }

    public static readonly DancerSpot[] DancerSpots =
    {
        // stage (top y=0.9, stage x[216.5,233.5] z[-341.4,-335.4]).
        // Stage-4: line moved from z=-338.8 (2.6m behind the lip) to
        // z=-340.4 (1.0m behind the lip) and spacing tightened
        // 3.0 -> 2.4m, so the five read as one line at real height
        // from the dance floor instead of small figures on a deep stage.
        new DancerSpot(220.2f, ClubStageTopY, -340.4f, 180f),
        new DancerSpot(222.6f, ClubStageTopY, -340.4f, 180f),
        new DancerSpot(225f, ClubStageTopY, -340.4f, 180f),
        new DancerSpot(227.4f, ClubStageTopY, -340.4f, 180f),
        new DancerSpot(229.8f, ClubStageTopY, -340.4f, 180f),
        // dance floor (top y=0.04, floor x[217.5,232.5] z[-354.5,-343.5])
        new DancerSpot(220.5f, ClubDanceFloorY, -345.8f, 180f),
        new DancerSpot(229.5f, ClubDanceFloorY, -345.8f, 180f),
        new DancerSpot(220.5f, ClubDanceFloorY, -351.5f, 160f),
        new DancerSpot(229.5f, ClubDanceFloorY, -351.5f, 200f),
        // bar side (west, facing east into the room) + booth side
        // (east, facing west); both clear of stools/booth furniture
        new DancerSpot(211f, 0f, -345f, 90f),
        new DancerSpot(211f, 0f, -355f, 90f),
        new DancerSpot(238.8f, 0f, -345f, 270f),
        new DancerSpot(238.8f, 0f, -355f, 270f),
    };

    public static readonly Vector3[] DancerPositions = MakeDancerPositions();
    static Vector3[] MakeDancerPositions()
    {
        var a = new Vector3[DancerSpots.Length];
        for (int i = 0; i < a.Length; i++) a[i] = DancerSpots[i].pos;
        return a;
    }

    // ---------------- shared helpers ----------------
    static readonly Dictionary<string, Material> Mats = new Dictionary<string, Material>();
    static int s_colliders;

    static Material M(string key, Color c, float gloss = 0.3f, Color? emission = null)
    {
        if (Mats.TryGetValue(key, out var m)) return m;
        m = new Material(Shader.Find("Standard")) { name = "S3_" + key };
        m.color = c;
        m.SetFloat("_Glossiness", gloss);
        m.SetFloat("_Metallic", 0f);
        if (emission.HasValue)
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", emission.Value);
        }
        Mats[key] = m;
        return m;
    }

    // ---- stage-4 procedural textures (generated once, cached) ----
    // Small (128px) tileable patterns so furniture stops reading as
    // flat colour blocks. Deterministic hash noise, no Random state.
    static readonly Dictionary<string, Texture2D> Texs = new Dictionary<string, Texture2D>();

    static float Hash2(int x, int y)
    {
        float s = Mathf.Sin(x * 127.1f + y * 311.7f) * 43758.5453f;
        return s - Mathf.Floor(s);
    }

    static Texture2D Tex(string key, int w, int h, System.Func<float, float, Color> px)
    {
        if (Texs.TryGetValue(key, out var t)) return t;
        t = new Texture2D(w, h, TextureFormat.RGBA32, true) { name = "S4_" + key };
        t.wrapMode = TextureWrapMode.Repeat;
        t.filterMode = FilterMode.Bilinear;
        var cols = new Color[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                cols[y * w + x] = px(x / (float)w, y / (float)h);
        t.SetPixels(cols);
        t.Apply(true, false);
        Texs[key] = t;
        return t;
    }

    // Wood grain: long streaks along u + plank seams every 1/4 of v.
    static Texture2D WoodTex(string key, Color baseC, Color darkC)
    {
        return Tex(key, 128, 128, (u, v) =>
        {
            float grain = 0.5f + 0.5f * Mathf.Sin((v * 26f + Hash2((int)(u * 8f), (int)(v * 4f)) * 2.2f) * Mathf.PI);
            float seam = Mathf.Abs(v * 4f - Mathf.Floor(v * 4f) - 0.5f) > 0.47f ? 0.55f : 1f;
            return Color.Lerp(darkC, baseC, 0.35f + 0.65f * grain) * seam;
        });
    }

    // Polished stone: soft blotches + thin bright veins.
    static Texture2D MarbleTex(string key, Color baseC, Color veinC)
    {
        return Tex(key, 128, 128, (u, v) =>
        {
            float n = Hash2((int)(u * 16f), (int)(v * 16f)) * 0.10f;
            float vein = Mathf.Pow(0.5f + 0.5f * Mathf.Sin((u * 3f + v * 7f + Mathf.Sin(u * 19f) * 0.35f) * Mathf.PI), 14f);
            return Color.Lerp(baseC * (0.9f + n), veinC, vein * 0.8f);
        });
    }

    // Velvet / leather: fine noise pile, slight vertical sheen bands.
    static Texture2D PileTex(string key, Color baseC)
    {
        return Tex(key, 128, 128, (u, v) =>
        {
            float n = Hash2((int)(u * 128f), (int)(v * 128f)) * 0.16f;
            float sheen = 0.06f * Mathf.Sin(u * Mathf.PI * 6f);
            return baseC * (0.88f + n + sheen);
        });
    }

    // Button-tufted upholstery: diamond grid with dark button dots.
    static Texture2D TuftTex(string key, Color baseC)
    {
        return Tex(key, 128, 128, (u, v) =>
        {
            float du = Mathf.Abs(((u + v) * 4f) % 1f - 0.5f);
            float dv = Mathf.Abs(((u - v) * 4f) % 1f - 0.5f);
            float seam = Mathf.Min(du, dv) < 0.045f ? 0.55f : 1f;
            float btn = (du > 0.42f && dv > 0.42f) ? 0.45f : 1f;
            float puff = 0.9f + 0.2f * Mathf.Sin(du * Mathf.PI) * Mathf.Sin(dv * Mathf.PI);
            return baseC * seam * btn * puff;
        });
    }

    // Carpet: deep ground + repeating diamond motif + speckle.
    static Texture2D CarpetTex(string key, Color ground, Color motif)
    {
        return Tex(key, 128, 128, (u, v) =>
        {
            float du = Mathf.Abs((u * 4f) % 1f - 0.5f), dv = Mathf.Abs((v * 4f) % 1f - 0.5f);
            float dia = Mathf.Abs(du + dv - 0.5f) < 0.07f ? 1f : 0f;
            float spk = Hash2((int)(u * 128f), (int)(v * 128f)) * 0.12f;
            return Color.Lerp(ground * (0.9f + spk), motif, dia * 0.85f);
        });
    }

    // Poster art: gradient wash + big disc + horizon bars (abstract,
    // reads as a designed poster at room distance, no fake text).
    static Texture2D PosterTex(string key, Color top, Color bottom, Color disc)
    {
        return Tex(key, 128, 160, (u, v) =>
        {
            var c = Color.Lerp(bottom, top, v);
            float d = Mathf.Sqrt((u - 0.5f) * (u - 0.5f) + (v - 0.62f) * (v - 0.62f) * 1.6f);
            if (d < 0.30f) c = Color.Lerp(disc, c, Mathf.Clamp01((d - 0.24f) / 0.06f));
            if (v < 0.30f && ((int)(v * 40f) % 3) == 0) c *= 0.75f;
            if (v > 0.88f) c = Color.Lerp(c, Color.white, 0.55f);
            return c;
        });
    }

    // Back-bar bottle wall: rows of glowing bottle silhouettes on a
    // dark mirror, so the shelf reads dense behind the real bottles.
    static Texture2D BottleWallTex()
    {
        return Tex("bottleWall", 256, 128, (u, v) =>
        {
            var c = new Color(0.10f, 0.08f, 0.14f);
            float row = v * 3f, ri = Mathf.Floor(row), rv = row - ri;
            float col = u * 18f + ri * 0.5f, ci = Mathf.Floor(col), cu = col - ci;
            float hgt = 0.55f + Hash2((int)ci, (int)ri) * 0.3f;
            bool body = cu > 0.22f && cu < 0.78f && rv > 0.06f && rv < hgt;
            bool neck = cu > 0.40f && cu < 0.60f && rv >= hgt && rv < hgt + 0.22f;
            if (body || neck)
            {
                float pick = Hash2((int)ci * 3, (int)ri * 7);
                c = pick < 0.34f ? new Color(0.85f, 0.52f, 0.16f)
                  : pick < 0.67f ? new Color(0.22f, 0.72f, 0.48f)
                  : new Color(0.78f, 0.28f, 0.52f);
                if (rv > 0.22f && rv < 0.42f && body) c = Color.Lerp(c, Color.white, 0.55f); // label
                c *= 0.75f + 0.45f * rv;
            }
            if (rv < 0.05f) c = new Color(0.35f, 0.26f, 0.16f);   // shelf line
            return c;
        });
    }

    // LED screen: radial burst + scanline grid over deep purple.
    static Texture2D LedTex()
    {
        return Tex("ledScreen", 256, 128, (u, v) =>
        {
            float dx = u - 0.5f, dy = (v - 0.5f) * 2f;
            float ang = Mathf.Atan2(dy, dx);
            float burst = 0.5f + 0.5f * Mathf.Sin(ang * 12f + Mathf.Sqrt(dx * dx + dy * dy) * 9f);
            var c = Color.Lerp(new Color(0.16f, 0.05f, 0.34f),
                               new Color(0.85f, 0.25f, 0.85f), burst * 0.75f);
            c = Color.Lerp(c, new Color(0.15f, 0.75f, 1f),
                           Mathf.Clamp01(1f - Mathf.Sqrt(dx * dx + dy * dy) * 2.4f) * 0.8f);
            if (((int)(v * 64f) % 2) == 0) c *= 0.82f;
            return c;
        });
    }

    // Scoreboard face: dark board, red/blue halves, seven-seg style
    // digit blocks and a centre divider (static dressing; the live
    // score lives in the pool HUD banner).
    static Texture2D ScoreTex()
    {
        return Tex("scoreBoard", 256, 96, (u, v) =>
        {
            var c = new Color(0.05f, 0.05f, 0.08f);
            if (u > 0.485f && u < 0.515f) c = new Color(0.9f, 0.85f, 0.7f);
            bool half = u < 0.5f;
            float hu = half ? u * 2f : (u - 0.5f) * 2f;
            if (v > 0.78f && hu > 0.08f && hu < 0.92f)
                c = half ? new Color(0.80f, 0.14f, 0.12f) : new Color(0.14f, 0.30f, 0.88f);
            // two digit windows per half
            for (int d = 0; d < 2; d++)
            {
                float du = hu - (0.28f + d * 0.44f);
                if (Mathf.Abs(du) < 0.15f && v > 0.16f && v < 0.66f)
                {
                    bool seg = Mathf.Abs(du) > 0.11f || Mathf.Abs(v - 0.41f) < 0.045f
                               || v > 0.60f || v < 0.22f;
                    c = seg ? new Color(1f, 0.82f, 0.35f) : new Color(0.16f, 0.13f, 0.08f);
                }
            }
            return c;
        });
    }

    // Textured Standard material. emissionScale > 0 also wires the
    // texture as the emission map (LED / poster / scoreboard glow).
    static Material MTex(string key, Texture2D tex, Color tint, float gloss,
                         float tileX = 1f, float tileY = 1f, float emissionScale = 0f)
    {
        if (Mats.TryGetValue(key, out var m)) return m;
        m = new Material(Shader.Find("Standard")) { name = "S4_" + key };
        m.color = tint;
        m.mainTexture = tex;
        m.mainTextureScale = new Vector2(tileX, tileY);
        m.SetFloat("_Glossiness", gloss);
        m.SetFloat("_Metallic", 0f);
        if (emissionScale > 0f)
        {
            m.EnableKeyword("_EMISSION");
            m.SetTexture("_EmissionMap", tex);
            m.SetColor("_EmissionColor", Color.white * emissionScale);
        }
        Mats[key] = m;
        return m;
    }

    // Fake volumetric light beam: transparent cone, additive feel via
    // alpha blend + emission, double-sided, depth-write off. Costs one
    // draw call and no light slot (point-light count stays capped).
    static Material BeamMat(string key, Color c)
    {
        if (Mats.TryGetValue(key, out var m)) return m;
        m = new Material(Shader.Find("Standard")) { name = "S4_" + key };
        m.color = c;
        m.SetFloat("_Mode", 3f);
        m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.One);
        m.SetInt("_ZWrite", 0);
        // stage-4 fix: double-sided additive cones washed dancers
        // inside them to grey ghosts (front+back faces stacked).
        // Cull front faces: only the far inner surface draws, one
        // layer, dancers keep skin colour through the beam.
        m.SetInt("_Cull", 2);
        m.DisableKeyword("_ALPHATEST_ON");
        m.EnableKeyword("_ALPHABLEND_ON");
        m.EnableKeyword("_EMISSION");
        m.SetColor("_EmissionColor", new Color(c.r, c.g, c.b) * 0.35f);
        m.renderQueue = 3100;
        Mats[key] = m;
        return m;
    }

    static GameObject Box(Transform parent, string name, Vector3 center, Vector3 size,
                          Material mat, bool collider = true, int layer = LayerProp, float yawDeg = 0f)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = name;
        go.transform.SetParent(parent, false);
        go.transform.localPosition = center;
        go.transform.localRotation = Quaternion.Euler(0f, yawDeg, 0f);
        go.transform.localScale = size;
        go.layer = layer;
        var mr = go.GetComponent<MeshRenderer>();
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        mr.receiveShadows = true;
        if (collider) s_colliders++;
        else Object.DestroyImmediate(go.GetComponent<BoxCollider>());
        return go;
    }

    // Collider-only envelope matching a furniture footprint (pool
    // table, high table): the visual parts sit inside it, so the
    // collision surface is exactly the furniture outline.
    static void EnvelopeCollider(Transform parent, string name, Vector3 center, Vector3 size,
                                 int layer = LayerProp)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = center;
        go.layer = layer;
        var bc = go.AddComponent<BoxCollider>();
        bc.center = Vector3.zero;
        bc.size = size;
        s_colliders++;
    }

    static GameObject Cyl(Transform parent, string name, Vector3 center, float r, float h,
                          Material mat, bool collider = false, int layer = LayerProp,
                          float yawDeg = 0f, float pitchDeg = 0f, float rollDeg = 0f)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        go.name = name;
        go.transform.SetParent(parent, false);
        go.transform.localPosition = center;
        go.transform.localRotation = Quaternion.Euler(pitchDeg, yawDeg, rollDeg);
        go.transform.localScale = new Vector3(r * 2f, h * 0.5f, r * 2f);   // primitive cylinder is 2 tall
        go.layer = layer;
        var mr = go.GetComponent<MeshRenderer>();
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        mr.receiveShadows = true;
        if (collider) s_colliders++;
        else Object.DestroyImmediate(go.GetComponent<CapsuleCollider>());
        return go;
    }

    static GameObject Ball(Transform parent, string name, Vector3 center, float r, Material mat)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        go.name = name;
        go.transform.SetParent(parent, false);
        go.transform.localPosition = center;
        go.transform.localScale = new Vector3(r * 2f, r * 2f, r * 2f);
        go.layer = LayerProp;
        var mr = go.GetComponent<MeshRenderer>();
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        mr.receiveShadows = true;
        Object.DestroyImmediate(go.GetComponent<SphereCollider>());
        return go;
    }

    static Transform Group(Transform parent, string name, Vector3 center, float yawDeg = 0f)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = center;
        go.transform.localRotation = Quaternion.Euler(0f, yawDeg, 0f);
        return go.transform;
    }

    static void PointLight(Transform parent, string name, Vector3 pos, Color c,
                           float intensity, float range)
    {
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = pos;
        var li = go.AddComponent<Light>();
        li.type = LightType.Point;
        li.color = c;
        li.intensity = intensity;
        li.range = range;
        li.shadows = LightShadows.None;
    }

    // Open cone (pendant shade / lamp shade / light beam / plant).
    // Centre is the cone midpoint; rTop at +h/2, rBottom at -h/2.
    // No collider: shades and beams sit above head height, plants get
    // their pot collider from the pot box.
    static GameObject Cone(Transform parent, string name, Vector3 center,
                           float rBottom, float rTop, float h, Material mat)
    {
        const int seg = 20;
        var verts = new Vector3[seg * 2 + 2];
        var norms = new Vector3[seg * 2 + 2];
        var uvs = new Vector2[seg * 2 + 2];
        var tris = new int[seg * 6];
        float slope = (rBottom - rTop) / Mathf.Max(h, 0.001f);
        for (int i = 0; i < seg; i++)
        {
            float a = i / (float)seg * Mathf.PI * 2f;
            var d = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
            verts[i * 2] = d * rBottom + new Vector3(0f, -h / 2f, 0f);
            verts[i * 2 + 1] = d * rTop + new Vector3(0f, h / 2f, 0f);
            var n = (d + Vector3.up * slope).normalized;
            norms[i * 2] = n; norms[i * 2 + 1] = n;
            uvs[i * 2] = new Vector2(i / (float)seg, 0f);
            uvs[i * 2 + 1] = new Vector2(i / (float)seg, 1f);
            int j = (i + 1) % seg;
            // CCW seen from outside (verified by cross product at a=0:
            // normal points +x/up on the +x side), else FrontSide
            // culling makes opaque shades/plants invisible.
            tris[i * 6 + 0] = i * 2; tris[i * 6 + 1] = i * 2 + 1; tris[i * 6 + 2] = j * 2;
            tris[i * 6 + 3] = j * 2; tris[i * 6 + 4] = j * 2 + 1; tris[i * 6 + 5] = i * 2 + 1;
        }
        verts[seg * 2] = new Vector3(0f, -h / 2f, 0f);
        verts[seg * 2 + 1] = new Vector3(0f, h / 2f, 0f);
        norms[seg * 2] = Vector3.down; norms[seg * 2 + 1] = Vector3.up;
        // named so DestroyWorldRoot can recycle it (unnamed cone
        // meshes leaked +44 per map-switch roundtrip, stage-4 fix)
        var mesh = new Mesh { name = "S4_ConeMesh", vertices = verts, normals = norms, uv = uvs, triangles = tris };
        mesh.RecalculateBounds();
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = center;
        go.layer = LayerProp;
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        var mr = go.AddComponent<MeshRenderer>();
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        mr.receiveShadows = false;
        return go;
    }

    // Shaped bottle: body + shoulder neck + pale label band.
    // baseY is the shelf/counter surface the bottle stands on.
    static void Bottle(Transform parent, string name, Vector3 basePos, float hgt, Material mat)
    {
        float bodyH = hgt * 0.72f;
        Cyl(parent, name, basePos + new Vector3(0f, bodyH / 2f, 0f), 0.042f, bodyH, mat);
        Cyl(parent, name + "_neck", basePos + new Vector3(0f, bodyH + hgt * 0.14f, 0f),
            0.015f, hgt * 0.28f, mat);
        Cyl(parent, name + "_label", basePos + new Vector3(0f, bodyH * 0.45f, 0f),
            0.044f, bodyH * 0.42f, M("bottleLabel", new Color(0.92f, 0.88f, 0.78f), 0.35f));
    }

    // Drinking glass: short glossy tumbler with an amber fill line.
    static void Glass(Transform parent, string name, Vector3 basePos)
    {
        Cyl(parent, name, basePos + new Vector3(0f, 0.05f, 0f), 0.035f, 0.10f,
            M("glassware", new Color(0.75f, 0.85f, 0.90f), 0.9f));
        Cyl(parent, name + "_fill", basePos + new Vector3(0f, 0.055f, 0f), 0.031f, 0.06f,
            M("drinkAmber", new Color(0.80f, 0.48f, 0.12f), 0.6f, new Color(0.20f, 0.10f, 0.02f)));
    }

    // Potted plant: stone pot (collider) + layered foliage cones.
    static void Plant(Transform parent, string name, Vector3 basePos, float scale = 1f)
    {
        Box(parent, name + "_pot", basePos + new Vector3(0f, 0.26f * scale, 0f),
            new Vector3(0.55f, 0.52f, 0.55f) * scale,
            MTex("planterStone", MarbleTex("stoneGrey", new Color(0.42f, 0.42f, 0.45f),
                 new Color(0.75f, 0.75f, 0.78f)), Color.white, 0.35f));
        var leaf = MTex("leafPile", PileTex("leafGreen", new Color(0.10f, 0.32f, 0.16f)),
                        Color.white, 0.25f, 3f, 3f);
        Cone(parent, name + "_leaf1", basePos + new Vector3(0f, 0.95f * scale, 0f),
             0.42f * scale, 0.10f * scale, 0.95f * scale, leaf);
        Cone(parent, name + "_leaf2", basePos + new Vector3(0.16f * scale, 0.80f * scale, 0.10f * scale),
             0.30f * scale, 0.07f * scale, 0.70f * scale, leaf);
        Cone(parent, name + "_leaf3", basePos + new Vector3(-0.16f * scale, 0.84f * scale, -0.08f * scale),
             0.28f * scale, 0.06f * scale, 0.76f * scale, leaf);
    }

    // Entrance steps at a south door (interior is +z of doorZ).
    // Two risers up to the threshold platform outside, one step down
    // inside: pedestrians (stepOffset 0.35m) walk straight through,
    // vehicles stop at the first vertical riser (see constants).
    // Interior step is narrower than the door opening so it never
    // intersects the open door leaves flat on the interior wall.
    static void EntranceSteps(Transform parent, string name, float cx, float doorZ,
                              float doorW, Material stone, Material edgeGlow)
    {
        float wOut = doorW + 1.4f;
        Box(parent, name + "_step1", new Vector3(cx, EntranceStepRise / 2f, doorZ - 1.05f),
            new Vector3(wOut, EntranceStepRise, 0.55f), stone);
        Box(parent, name + "_platform", new Vector3(cx, EntrancePlatformY / 2f, doorZ - 0.38f),
            new Vector3(wOut, EntrancePlatformY, 0.85f), stone);
        Box(parent, name + "_step_in", new Vector3(cx, EntranceStepRise / 2f, doorZ + 0.42f),
            new Vector3(doorW - 0.1f, EntranceStepRise, 0.55f), stone);
        // glowing nosing strips so the level change reads at night
        Box(parent, name + "_nose1", new Vector3(cx, EntranceStepRise - 0.02f, doorZ - 1.31f),
            new Vector3(wOut, 0.035f, 0.04f), edgeGlow, collider: false);
        Box(parent, name + "_nose2", new Vector3(cx, EntrancePlatformY - 0.02f, doorZ - 0.79f),
            new Vector3(wOut, 0.035f, 0.04f), edgeGlow, collider: false);
        Box(parent, name + "_nose_in", new Vector3(cx, EntranceStepRise - 0.02f, doorZ + 0.68f),
            new Vector3(doorW - 0.1f, 0.035f, 0.04f), edgeGlow, collider: false);
        // flanking bollards with reflective bands (visual cue that this
        // is a pedestrian entrance; the steps do the actual blocking)
        foreach (float s in new[] { -1f, 1f })
        {
            float bx = cx + s * (wOut / 2f + 0.35f);
            Cyl(parent, name + "_bollard", new Vector3(bx, 0.42f, doorZ - 1.25f),
                0.09f, 0.84f, M("bollardSteel", new Color(0.30f, 0.32f, 0.36f), 0.75f),
                collider: true);
            Cyl(parent, name + "_bollard_band", new Vector3(bx, 0.68f, doorZ - 1.25f),
                0.095f, 0.10f, edgeGlow);
            Ball(parent, name + "_bollard_cap", new Vector3(bx, 0.86f, doorZ - 1.25f),
                 0.09f, M("bollardSteel", new Color(0.30f, 0.32f, 0.36f), 0.75f));
        }
    }

    // Scale a spawned dancer to real height and plant her feet on the
    // spot. Renderer bounds include hair / heels / raised arms, so the
    // bounds target is DancerTargetHeightM / 0.94 (body ~1.68m inside
    // a ~1.79m bounds box) instead of the old flat 1.92m bounds target
    // in GameMain.SpawnClubDancers, which made arms-down prefabs ~1.9m
    // tall and arms-up prefabs short. Returns the applied factor.
    // Merge note: GameMain should call this in place of its inline
    // 1.92f / bb.size.y normalisation (see stage-4 report).
    public static float NormalizeDancerHeight(GameObject dancer, Vector3 spotPos)
    {
        var rends = dancer.GetComponentsInChildren<Renderer>();
        if (rends.Length == 0) return 1f;
        var bb = rends[0].bounds;
        foreach (var r in rends) bb.Encapsulate(r.bounds);
        if (bb.size.y <= 0.05f) return 1f;
        float k = Mathf.Clamp((DancerTargetHeightM / 0.94f) / bb.size.y, 0.15f, 6f);
        dancer.transform.localScale *= k;
        var bb2 = rends[0].bounds;
        foreach (var r in rends) bb2.Encapsulate(r.bounds);
        dancer.transform.position += new Vector3(0f, spotPos.y - bb2.min.y, 0f);
        return k;
    }

    // Sofa/armchair facing local +z (back at -z). 4 colliders.
    static void Sofa(Transform parent, string name, Vector3 center, float yawDeg,
                     float length, Material seatMat, Material backMat)
    {
        var g = Group(parent, name, center, yawDeg);
        Box(g, name + "_seat", new Vector3(0f, 0.42f, 0.05f),
            new Vector3(length - 0.5f, 0.5f, 0.85f), seatMat);
        Box(g, name + "_back", new Vector3(0f, 0.72f, -0.42f),
            new Vector3(length, 1.05f, 0.26f), backMat);
        foreach (float s in new[] { -1f, 1f })
            Box(g, name + "_arm", new Vector3(s * (length / 2f - 0.16f), 0.6f, 0f),
                new Vector3(0.32f, 0.85f, 1.05f), backMat);
        // stage-4: seat + back cushions and throw pillows so sofas
        // read as upholstery, not slabs (visual only, inside the
        // existing seat/back colliders)
        int nCush = Mathf.Max(1, Mathf.RoundToInt(length / 1.1f));
        float cw = (length - 0.64f) / nCush;
        for (int i = 0; i < nCush; i++)
        {
            float cx = -((length - 0.64f) / 2f) + cw * (i + 0.5f);
            Box(g, name + "_cushion", new Vector3(cx, 0.70f, 0.10f),
                new Vector3(cw - 0.06f, 0.16f, 0.72f), seatMat, collider: false);
            var bc = Box(g, name + "_backcushion", new Vector3(cx, 0.92f, -0.24f),
                new Vector3(cw - 0.06f, 0.52f, 0.16f), backMat, collider: false);
            bc.transform.localRotation = Quaternion.Euler(-10f, 0f, 0f);
        }
        foreach (float s in new[] { -1f, 1f })
        {
            var pillow = Box(g, name + "_pillow",
                new Vector3(s * (length / 2f - 0.55f), 0.88f, -0.12f),
                new Vector3(0.42f, 0.42f, 0.14f),
                M("pillowGold", new Color(0.72f, 0.52f, 0.22f), 0.3f), collider: false);
            pillow.transform.localRotation = Quaternion.Euler(-14f, s * 18f, s * 8f);
        }
    }

    // Bar/high stool: seat box is the collider, leg+base inside it.
    static void Stool(Transform parent, string name, Vector3 center, float seatY, Material mat)
    {
        Box(parent, name + "_seat", new Vector3(center.x, seatY, center.z),
            new Vector3(0.44f, 0.1f, 0.44f), mat);
        Cyl(parent, name + "_leg", new Vector3(center.x, seatY / 2f, center.z),
            0.035f, seatY, M("chrome", new Color(0.55f, 0.57f, 0.60f), 0.8f));
        Cyl(parent, name + "_base", new Vector3(center.x, 0.025f, center.z),
            0.17f, 0.05f, M("darkMetal", new Color(0.15f, 0.15f, 0.17f), 0.5f));
    }

    static void CoffeeTable(Transform parent, string name, Vector3 center, Material mat)
    {
        Box(parent, name + "_top", new Vector3(center.x, 0.42f, center.z),
            new Vector3(2.2f, 0.08f, 0.95f), mat);
        foreach (float sx in new[] { -1f, 1f })
            foreach (float sz in new[] { -1f, 1f })
                Cyl(parent, name + "_leg",
                    new Vector3(center.x + sx * 0.95f, 0.2f, center.z + sz * 0.35f),
                    0.03f, 0.4f, M("darkMetal", new Color(0.15f, 0.15f, 0.17f), 0.5f));
    }


    // Stage-4 merge: interiors are hundreds of small primitives sharing
    // ~45 materials (club 562 renderers / pool 440). Static-batch them
    // into per-material combined meshes; colliders stay on the original
    // objects, dancers/balls are parented later and stay dynamic.
    static void StaticCombine(GameObject root)
    {
        foreach (var tr in root.GetComponentsInChildren<Transform>(true))
            tr.gameObject.isStatic = true;
        // Stage-4 fix: Combine orphans the source meshes (no
        // MeshFilter references them afterwards), so the world
        // teardown sweep could never recycle the S4_ cone/ring
        // meshes (+80/trip). They are baked into the combined
        // meshes now -- destroy the sources here. Primitive shared
        // meshes (Cube/Cylinder/Sphere) are never touched.
        var src = new System.Collections.Generic.HashSet<Mesh>();
        foreach (var mf in root.GetComponentsInChildren<MeshFilter>(true))
        {
            var mesh = mf.sharedMesh;
            if (mesh != null && (mesh.name.StartsWith("S4_") || mesh.name.Length == 0))
                src.Add(mesh);
        }
        StaticBatchingUtility.Combine(root);
        foreach (var mesh in src)
        {
            if (Application.isPlaying) Object.Destroy(mesh);
            else Object.DestroyImmediate(mesh);
        }
    }

    // ---------------- nightclub interior ----------------
    // Layout (interior x[205.4,244.6] z[-364.6,-335.4], door x=225
    // south): stage + LED backdrop north, dance floor centre, bar
    // west wall, 4 booths east wall, lounge sofas south corners.
    // Door corridor x[223.2,226.8] from z=-365 to the dance floor
    // (z=-354.5) is kept completely clear of furniture.
    public static GameObject BuildClubInterior(Transform parent)
    {
        s_colliders = 0;
        var root = new GameObject("ClubInterior_Stage3");
        if (parent != null) root.transform.SetParent(parent, false);
        var t = root.transform;

        var darkWood = MTex("clubWoodTex", WoodTex("clubWoodGrain",
                            new Color(0.30f, 0.19f, 0.22f), new Color(0.13f, 0.08f, 0.11f)),
                            Color.white, 0.45f, 2f, 2f);
        var black = M("clubBlack", new Color(0.07f, 0.07f, 0.09f), 0.35f);
        var velvet = MTex("clubVelvetTex", TuftTex("velvetTuft", new Color(0.42f, 0.11f, 0.30f)),
                          Color.white, 0.18f, 3f, 2f);
        var velvet2 = MTex("clubVelvet2Tex", TuftTex("velvetTuft2", new Color(0.18f, 0.14f, 0.42f)),
                           Color.white, 0.18f, 3f, 2f);
        var marble = MTex("clubMarble", MarbleTex("marbleDark", new Color(0.16f, 0.15f, 0.22f),
                          new Color(0.85f, 0.80f, 0.95f)), Color.white, 0.85f, 2f, 2f);
        var brass = M("brassTrim", new Color(0.72f, 0.54f, 0.24f), 0.85f);
        var stone = MTex("entranceStone", MarbleTex("stoneStep", new Color(0.40f, 0.40f, 0.44f),
                         new Color(0.78f, 0.78f, 0.82f)), Color.white, 0.4f, 3f, 1f);
        var neonPink = M("neonPink", new Color(1f, 0.35f, 0.75f), 0.4f, new Color(1.6f, 0.35f, 1.0f));
        var neonCyan = M("neonCyan", new Color(0.35f, 0.85f, 1f), 0.4f, new Color(0.3f, 1.1f, 1.6f));
        var neonPurple = M("neonPurple", new Color(0.6f, 0.35f, 1f), 0.4f, new Color(0.8f, 0.4f, 1.6f));
        var warmLamp = M("warmLamp", new Color(1f, 0.85f, 0.6f), 0.4f, new Color(1.2f, 0.9f, 0.55f));

        // ---- stage (north) + steps + speakers + DJ + LED backdrop
        Box(t, "club_stage", new Vector3(225f, ClubStageTopY / 2f, -338.4f),
            new Vector3(17f, ClubStageTopY, 6f),
            MTex("stageFront", TuftTex("stageTuft", new Color(0.10f, 0.08f, 0.16f)),
                 Color.white, 0.3f, 8f, 1f), layer: LayerBuilding);
        // glossy stage deck skin + brass lip + footlight row: the
        // dancers stand 1.0m behind this lip, footlights give the
        // eye a scale reference at their feet
        Box(t, "club_stage_deck", new Vector3(225f, ClubStageTopY - 0.013f, -338.4f),
            new Vector3(16.9f, 0.025f, 5.9f), marble, collider: false);
        Box(t, "club_stage_lip", new Vector3(225f, ClubStageTopY - 0.03f, -341.42f),
            new Vector3(17f, 0.07f, 0.07f), brass, collider: false);
        Box(t, "club_stage_neon", new Vector3(225f, ClubStageTopY - 0.22f, -341.43f),
            new Vector3(17f, 0.09f, 0.06f), neonPink, collider: false);
        for (int i = 0; i < 9; i++)
        {
            float fx = 218.6f + i * 1.6f;
            Cyl(t, "club_footlight_can", new Vector3(fx, ClubStageTopY + 0.07f, -341.05f),
                0.09f, 0.14f, black);
            Ball(t, "club_footlight", new Vector3(fx, ClubStageTopY + 0.16f, -341.05f),
                 0.065f, i % 2 == 0 ? neonPink : neonCyan);
        }
        // proscenium drapes framing the stage line (visual width
        // 17m -> ~13m) so the five dancers fill the frame
        foreach (float s in new[] { -1f, 1f })
        {
            Box(t, "club_drape", new Vector3(225f + s * 7.6f, 3.6f, -337.2f),
                new Vector3(2.2f, 7.2f, 0.5f),
                MTex("drapeVelvet", PileTex("drapePile", new Color(0.30f, 0.05f, 0.16f)),
                     Color.white, 0.12f, 6f, 2f));
            Box(t, "club_drape_tie", new Vector3(225f + s * 7.6f, 1.7f, -336.92f),
                new Vector3(2.25f, 0.14f, 0.06f), brass, collider: false);
        }
        Box(t, "club_valance", new Vector3(225f, 6.85f, -337.2f),
            new Vector3(17.4f, 1.1f, 0.5f),
            MTex("drapeVelvet", PileTex("drapePile", new Color(0.30f, 0.05f, 0.16f)),
                 Color.white, 0.12f, 6f, 2f), collider: false);
        foreach (float s in new[] { -1f, 1f })
        {
            // two-tier side steps up to the 0.9m deck
            Box(t, "club_stage_step", new Vector3(225f + s * 9.3f, 0.15f, -340.6f),
                new Vector3(1.6f, 0.3f, 1.4f), darkWood, layer: LayerBuilding);
            Box(t, "club_stage_step2", new Vector3(225f + s * 9.05f, 0.30f, -339.6f),
                new Vector3(1.1f, 0.6f, 1.1f), darkWood, layer: LayerBuilding);
            Box(t, "club_speaker", new Vector3(225f + s * 10.5f, 1.3f, -337.8f),
                new Vector3(1.3f, 2.6f, 1.3f),
                MTex("speakerGrille", PileTex("grilleMesh", new Color(0.09f, 0.09f, 0.11f)),
                     Color.white, 0.3f, 6f, 6f));
            Cyl(t, "club_speaker_cone", new Vector3(225f + s * 10.5f, 1.75f, -338.48f),
                0.42f, 0.12f, M("speakerCone", new Color(0.22f, 0.22f, 0.26f), 0.3f), pitchDeg: 90f);
            Cyl(t, "club_speaker_cone2", new Vector3(225f + s * 10.5f, 0.75f, -338.48f),
                0.3f, 0.12f, M("speakerCone", new Color(0.22f, 0.22f, 0.26f), 0.3f), pitchDeg: 90f);
        }
        Box(t, "club_dj_booth", new Vector3(225f, ClubStageTopY + 0.55f, -336.7f),
            new Vector3(3.2f, 1.1f, 1f), darkWood);
        Box(t, "club_dj_strip", new Vector3(225f, ClubStageTopY + 0.95f, -337.23f),
            new Vector3(3.2f, 0.12f, 0.06f), neonCyan, collider: false);
        // DJ decks: two turntable platters + mixer on the booth top
        foreach (float s in new[] { -1f, 1f })
        {
            Cyl(t, "club_dj_platter", new Vector3(225f + s * 0.85f, ClubStageTopY + 1.13f, -336.7f),
                0.30f, 0.05f, black);
            Cyl(t, "club_dj_label", new Vector3(225f + s * 0.85f, ClubStageTopY + 1.16f, -336.7f),
                0.10f, 0.02f, s < 0f ? neonPink : neonCyan);
        }
        Box(t, "club_dj_mixer", new Vector3(225f, ClubStageTopY + 1.14f, -336.7f),
            new Vector3(0.55f, 0.08f, 0.45f),
            M("mixerFace", new Color(0.22f, 0.22f, 0.26f), 0.6f), collider: false);
        // LED backdrop panel on the north wall (collider == panel):
        // procedural burst screen texture, emissive-mapped
        Box(t, "club_led_wall", new Vector3(225f, 3.4f, -335.48f),
            new Vector3(15f, 4.4f, 0.16f),
            MTex("ledWallTex", LedTex(), Color.white, 0.5f, 1f, 1f, 0.85f));
        Box(t, "club_led_frame_t", new Vector3(225f, 5.68f, -335.5f),
            new Vector3(15.3f, 0.12f, 0.1f), neonPink, collider: false);
        Box(t, "club_led_frame_b", new Vector3(225f, 1.12f, -335.5f),
            new Vector3(15.3f, 0.12f, 0.1f), neonPink, collider: false);
        // equalizer bars so the LED wall reads as a live screen
        for (int i = 0; i < 15; i++)
        {
            float bh = 0.8f + 2.6f * Mathf.Abs(Mathf.Sin(i * 1.7f));
            Box(t, "club_led_bar", new Vector3(218.6f + i * 0.92f, 1.25f + bh / 2f, -335.55f),
                new Vector3(0.55f, bh, 0.06f),
                i % 3 == 0 ? neonPink : (i % 3 == 1 ? neonCyan : neonPurple), collider: false);
        }

        // ---- dance floor: glossy slab + emissive tile grid + border
        Box(t, "club_dance_floor", new Vector3(225f, ClubDanceFloorY / 2f, -349f),
            new Vector3(15f, ClubDanceFloorY, 11f),
            MTex("danceFloorTex", MarbleTex("danceMarble", new Color(0.10f, 0.09f, 0.18f),
                 new Color(0.55f, 0.45f, 0.85f)), Color.white, 0.9f, 5f, 4f), collider: false);
        for (int ix = 0; ix < 5; ix++)
            for (int iz = 0; iz < 4; iz++)
            {
                if ((ix + iz) % 2 != 0) continue;
                Box(t, "club_dance_tile",
                    new Vector3(219f + ix * 3f, ClubDanceFloorY + 0.006f, -353.1f + iz * 2.75f),
                    new Vector3(2.7f, 0.012f, 2.45f),
                    (ix % 2 == 0) ? M("tilePink", new Color(0.45f, 0.16f, 0.38f), 0.6f, new Color(0.55f, 0.15f, 0.45f))
                                  : M("tileCyan", new Color(0.14f, 0.32f, 0.45f), 0.6f, new Color(0.12f, 0.4f, 0.6f)),
                    collider: false);
            }
        Box(t, "club_dance_edge_n", new Vector3(225f, 0.05f, -343.42f),
            new Vector3(15.2f, 0.06f, 0.1f), neonCyan, collider: false);
        Box(t, "club_dance_edge_s", new Vector3(225f, 0.05f, -354.58f),
            new Vector3(15.2f, 0.06f, 0.1f), neonCyan, collider: false);
        Box(t, "club_dance_edge_e", new Vector3(232.58f, 0.05f, -349f),
            new Vector3(0.1f, 0.06f, 11.2f), neonPink, collider: false);
        Box(t, "club_dance_edge_w", new Vector3(217.42f, 0.05f, -349f),
            new Vector3(0.1f, 0.06f, 11.2f), neonPink, collider: false);

        // ---- columns at dance-floor corners with neon strips
        foreach (float px in new[] { 216f, 234f })
            foreach (float pz in new[] { -343.2f, -355.8f })
            {
                Box(t, "club_column", new Vector3(px, 3.85f, pz),
                    new Vector3(0.65f, 7.7f, 0.65f),
                    M("clubColumn", new Color(0.20f, 0.16f, 0.28f), 0.4f), layer: LayerBuilding);
                float faceX = px < 225f ? px + 0.36f : px - 0.36f;
                Box(t, "club_column_neon", new Vector3(faceX, 3.4f, pz),
                    new Vector3(0.07f, 5.6f, 0.12f), neonPurple, collider: false);
            }

        // ---- bar along the west wall: back unit + shelves + bottles,
        // counter, 7 stools. Bartender aisle x[206.15,207.35].
        Box(t, "club_bar_back", new Vector3(205.65f, 1.3f, -350f),
            new Vector3(0.4f, 2.6f, 16f), darkWood);
        // glowing bottle-wall panel behind the shelves (density comes
        // from the texture; shaped bottles in front give the parallax)
        Box(t, "club_bar_bottlewall", new Vector3(205.88f, 1.95f, -350f),
            new Vector3(0.06f, 1.55f, 15.2f),
            MTex("bottleWallTex", BottleWallTex(), Color.white, 0.6f, 3f, 1f, 0.55f),
            collider: false);
        var bottleMats = new[]
        {
            M("bottleA", new Color(0.75f, 0.45f, 0.15f), 0.7f, new Color(0.35f, 0.18f, 0.04f)),
            M("bottleB", new Color(0.2f, 0.65f, 0.45f), 0.7f, new Color(0.05f, 0.3f, 0.18f)),
            M("bottleC", new Color(0.65f, 0.2f, 0.45f), 0.7f, new Color(0.3f, 0.06f, 0.18f)),
            M("bottleD", new Color(0.30f, 0.45f, 0.85f), 0.7f, new Color(0.08f, 0.14f, 0.35f)),
        };
        for (int sh = 0; sh < 3; sh++)
        {
            float sy = 1.5f + sh * 0.45f;
            Box(t, "club_bar_shelf", new Vector3(206.05f, sy, -350f),
                new Vector3(0.36f, 0.05f, 15f),
                MTex("shelfGlass", MarbleTex("shelfMarble", new Color(0.35f, 0.42f, 0.48f),
                     new Color(0.9f, 0.95f, 1f)), Color.white, 0.9f, 6f, 1f));
            Box(t, "club_bar_shelf_glow", new Vector3(206.24f, sy - 0.045f, -350f),
                new Vector3(0.03f, 0.03f, 15f), warmLamp, collider: false);
            for (int i = 0; i < 12; i++)
                Bottle(t, "club_bottle",
                       new Vector3(206.05f, sy + 0.025f, -356.9f + i * 1.26f),
                       0.30f + Hash2(i, sh) * 0.10f, bottleMats[(i + sh) % 4]);
        }
        // under-counter back bar: fridge doors + glass rack
        for (int i = 0; i < 4; i++)
            Box(t, "club_bar_fridge", new Vector3(205.95f, 0.55f, -355.5f + i * 3.7f),
                new Vector3(0.10f, 1.0f, 1.6f),
                M("fridgeSteel", new Color(0.45f, 0.48f, 0.52f), 0.8f), collider: false);
        Box(t, "club_bar_neon", new Vector3(205.5f, 2.95f, -350f),
            new Vector3(0.08f, 0.1f, 15f), neonPink, collider: false);
        Box(t, "club_bar_counter", new Vector3(208f, 0.56f, -350f),
            new Vector3(1.3f, 1.12f, 16f), darkWood);
        // tufted front panel + brass foot rail on the guest side
        Box(t, "club_bar_front", new Vector3(208.68f, 0.55f, -350f),
            new Vector3(0.08f, 1.0f, 15.6f),
            MTex("barFrontTuft", TuftTex("barTuft", new Color(0.16f, 0.10f, 0.30f)),
                 Color.white, 0.25f, 10f, 1f), collider: false);
        Cyl(t, "club_bar_footrail", new Vector3(208.95f, 0.28f, -350f),
            0.03f, 15.6f, brass, pitchDeg: 90f);
        Box(t, "club_bar_top", new Vector3(208f, 1.16f, -350f),
            new Vector3(1.55f, 0.08f, 16.3f), marble);
        Box(t, "club_bar_front_neon", new Vector3(208.68f, 1.08f, -350f),
            new Vector3(0.06f, 0.07f, 15.6f), neonCyan, collider: false);
        // drinks waiting on the counter + a couple of feature bottles
        for (int i = 0; i < 6; i++)
            Glass(t, "club_bar_glass", new Vector3(208.35f, 1.20f, -355.5f + i * 2.2f));
        Bottle(t, "club_bar_feature", new Vector3(207.75f, 1.20f, -347.5f), 0.38f, bottleMats[0]);
        Bottle(t, "club_bar_feature2", new Vector3(207.75f, 1.20f, -352.5f), 0.38f, bottleMats[2]);
        for (int i = 0; i < 7; i++)
            Stool(t, "club_bar_stool", new Vector3(209.6f, 0f, -356f + i * 2f), 0.78f, velvet);

        // ---- 4 booths along the east wall
        for (int i = 0; i < 4; i++)
        {
            float bz = -358.5f + i * 6f;
            Box(t, "club_booth_seat", new Vector3(243.3f, 0.42f, bz),
                new Vector3(1.4f, 0.55f, 3.4f), velvet);
            Box(t, "club_booth_back", new Vector3(244.25f, 0.8f, bz),
                new Vector3(0.35f, 1.35f, 3.4f), velvet2);
            // seat cushions + back pillows (visual, inside colliders)
            for (int ci = 0; ci < 3; ci++)
            {
                float cz = bz - 1.1f + ci * 1.1f;
                Box(t, "club_booth_cushion", new Vector3(243.25f, 0.75f, cz),
                    new Vector3(1.25f, 0.14f, 1.0f), velvet, collider: false);
                var bp = Box(t, "club_booth_pillow", new Vector3(243.95f, 1.02f, cz),
                    new Vector3(0.16f, 0.55f, 0.9f), velvet2, collider: false);
                bp.transform.localRotation = Quaternion.Euler(0f, 0f, -10f);
            }
            Box(t, "club_booth_table", new Vector3(241.7f, 0.72f, bz),
                new Vector3(1.3f, 0.08f, 2.2f), marble);
            Box(t, "club_booth_table_edge", new Vector3(241.7f, 0.67f, bz),
                new Vector3(1.34f, 0.03f, 2.24f), brass, collider: false);
            Box(t, "club_booth_table_leg", new Vector3(241.7f, 0.34f, bz),
                new Vector3(0.85f, 0.68f, 1.5f), black, collider: false);
            Glass(t, "club_booth_glass", new Vector3(241.55f, 0.76f, bz - 0.55f));
            Glass(t, "club_booth_glass2", new Vector3(241.85f, 0.76f, bz + 0.45f));
            Bottle(t, "club_booth_bottle", new Vector3(241.7f, 0.76f, bz + 0.05f),
                   0.34f, bottleMats[i % 4]);
            // wall lamp with a real shade cone + warm bulb
            Cone(t, "club_booth_lamp", new Vector3(244.38f, 2.12f, bz),
                 0.24f, 0.10f, 0.26f,
                 M("lampShade", new Color(0.55f, 0.32f, 0.16f), 0.4f, new Color(0.35f, 0.18f, 0.06f)));
            Ball(t, "club_booth_bulb", new Vector3(244.38f, 1.97f, bz), 0.07f, warmLamp);
            // frosted divider panel between booths (privacy screen)
            if (i < 3)
                Box(t, "club_booth_divider", new Vector3(243.4f, 1.35f, bz + 3f),
                    new Vector3(2.0f, 2.7f, 0.10f),
                    MTex("frostPanel", PileTex("frostGlass", new Color(0.45f, 0.38f, 0.62f)),
                         Color.white, 0.7f, 2f, 2f));
            Stool(t, "club_booth_stool", new Vector3(240.5f, 0f, bz - 0.75f), 0.62f, velvet2);
            Stool(t, "club_booth_stool", new Vector3(240.5f, 0f, bz + 0.75f), 0.62f, velvet2);
        }

        // ---- south lounge: sofas + coffee tables + host podium +
        // poster panels on the south wall (door corridor stays clear)
        Sofa(t, "club_sofa_sw", new Vector3(212f, 0f, -362.2f), 0f, 5f, velvet, velvet2);
        Sofa(t, "club_sofa_se", new Vector3(238f, 0f, -362.2f), 0f, 5f, velvet, velvet2);
        CoffeeTable(t, "club_coffee_sw", new Vector3(212f, 0f, -360.5f), marble);
        CoffeeTable(t, "club_coffee_se", new Vector3(238f, 0f, -360.5f), marble);
        Glass(t, "club_coffee_glass", new Vector3(211.5f, 0.46f, -360.4f));
        Glass(t, "club_coffee_glass2", new Vector3(238.5f, 0.46f, -360.6f));
        Bottle(t, "club_coffee_bottle", new Vector3(212.4f, 0.46f, -360.6f), 0.34f, bottleMats[1]);
        Box(t, "club_host_podium", new Vector3(220f, 0.6f, -362.5f),
            new Vector3(0.8f, 1.2f, 0.6f), darkWood);
        Box(t, "club_host_neon", new Vector3(220f, 1.05f, -362.17f),
            new Vector3(0.7f, 0.09f, 0.06f), neonPink, collider: false);
        foreach (float px in new[] { 214f, 236f })
        {
            Box(t, "club_poster_frame", new Vector3(px, 2.6f, -364.56f),
                new Vector3(3.6f, 2.2f, 0.10f), brass);
            Box(t, "club_poster", new Vector3(px, 2.6f, -364.48f),
                new Vector3(3.4f, 2f, 0.08f),
                MTex(px < 225f ? "clubPosterTexA" : "clubPosterTexB",
                     PosterTex(px < 225f ? "posterClubA" : "posterClubB",
                               px < 225f ? new Color(0.85f, 0.30f, 0.65f) : new Color(0.20f, 0.55f, 0.95f),
                               new Color(0.12f, 0.06f, 0.28f),
                               px < 225f ? new Color(1f, 0.80f, 0.35f) : new Color(0.95f, 0.45f, 0.80f)),
                     Color.white, 0.4f, 1f, 1f, 0.35f), collider: false);
        }
        Box(t, "club_door_neon", new Vector3(225f, 3.05f, -364.52f),
            new Vector3(4.6f, 0.12f, 0.1f), neonCyan, collider: false);
        // entrance runner carpet (door corridor, visual only) + plants
        // flanking the door inside + the vehicle-blocking steps
        Box(t, "club_runner", new Vector3(225f, 0.012f, -359f),
            new Vector3(3.2f, 0.024f, 10.5f),
            MTex("clubRunner", CarpetTex("runnerCarpet", new Color(0.28f, 0.06f, 0.14f),
                 new Color(0.85f, 0.65f, 0.30f)), Color.white, 0.1f, 1f, 4f), collider: false);
        Plant(t, "club_plant_door_w", new Vector3(221.6f, 0f, -363.6f), 1.15f);
        Plant(t, "club_plant_door_e", new Vector3(228.4f, 0f, -363.6f), 1.15f);
        Plant(t, "club_plant_stage_w", new Vector3(213.8f, 0f, -340.5f), 1.3f);
        Plant(t, "club_plant_stage_e", new Vector3(236.2f, 0f, -340.5f), 1.3f);
        EntranceSteps(t, "club_entrance", ClubDoor.x, ClubDoor.z, ClubDoorW, stone, neonCyan);

        // ---- ceiling: truss beams + spot cans, chandeliers, disco ball
        foreach (float bz in new[] { -341f, -349f })
        {
            Box(t, "club_truss", new Vector3(225f, 6.3f, bz),
                new Vector3(19f, 0.3f, 0.3f), black, collider: false);
            for (int i = 0; i < 5; i++)
            {
                float sx = 217f + i * 4f;
                Cyl(t, "club_spot_can", new Vector3(sx, 5.95f, bz), 0.16f, 0.42f, black);
                Cyl(t, "club_spot_lens", new Vector3(sx, 5.72f, bz), 0.13f, 0.05f,
                    i % 2 == 0 ? neonPink : neonCyan);
                // fake volumetric beam to the floor (no extra light)
                Cone(t, "club_spot_beam", new Vector3(sx, 2.95f, bz),
                     1.05f, 0.13f, 5.5f,
                     BeamMat(i % 2 == 0 ? "beamPink" : "beamCyan",
                             i % 2 == 0 ? new Color(1f, 0.35f, 0.75f, 0.055f)
                                        : new Color(0.35f, 0.80f, 1f, 0.055f)));
            }
        }
        foreach (float cxp in new[] { 219f, 225f, 231f })
        {
            Cyl(t, "club_chandelier_rod", new Vector3(cxp, 6.5f, -349f), 0.03f, 2.4f, black);
            Cyl(t, "club_chandelier_ring", new Vector3(cxp, 5.3f, -349f), 0.62f, 0.07f,
                M("chandelier", new Color(0.85f, 0.7f, 0.4f), 0.7f, new Color(0.7f, 0.5f, 0.25f)));
            for (int i = 0; i < 8; i++)
            {
                float a = i * Mathf.PI / 4f;
                Ball(t, "club_chandelier_globe",
                    new Vector3(cxp + Mathf.Cos(a) * 0.62f, 5.14f, -349f + Mathf.Sin(a) * 0.62f),
                    0.11f, warmLamp);
            }
        }
        Cyl(t, "club_disco_rod", new Vector3(225f, 6.9f, -345.5f), 0.025f, 1.6f, black);
        Ball(t, "club_disco_ball", new Vector3(225f, 5.85f, -345.5f), 0.45f,
            M("disco", new Color(0.75f, 0.78f, 0.85f), 0.95f, new Color(0.25f, 0.28f, 0.35f)));

        // ---- scatter high tables flanking the dance floor
        foreach (float tx in new[] { 214.5f, 235.5f })
            foreach (float tz in new[] { -344f, -349f, -354f })
            {
                Cyl(t, "club_high_top", new Vector3(tx, 1.06f, tz), 0.42f, 0.06f, marble);
                Cyl(t, "club_high_rim", new Vector3(tx, 1.02f, tz), 0.43f, 0.03f, brass);
                Glass(t, "club_high_glass", new Vector3(tx + 0.15f, 1.09f, tz + 0.10f));
                Cyl(t, "club_high_leg", new Vector3(tx, 0.53f, tz), 0.05f, 1.06f, black);
                Cyl(t, "club_high_base", new Vector3(tx, 0.03f, tz), 0.26f, 0.06f, black);
                EnvelopeCollider(t, "club_high_table_col",
                                 new Vector3(tx, 0.545f, tz), new Vector3(0.84f, 1.09f, 0.84f));
                Stool(t, "club_high_stool", new Vector3(tx + (tx < 225f ? -0.85f : 0.85f), 0f, tz), 0.72f, velvet);
            }

        // ---- wall neon strips (west/east, above furniture)
        Box(t, "club_neon_w", new Vector3(205.48f, 3.6f, -350f),
            new Vector3(0.08f, 0.12f, 26f), neonPurple, collider: false);
        Box(t, "club_neon_e", new Vector3(244.52f, 3.6f, -350f),
            new Vector3(0.08f, 0.12f, 26f), neonPurple, collider: false);

        // ---- point lights (4 max): stage / dance / bar / booths
        // stage-4 fix: saturated pink stage light greyed the five
        // stage dancers' skin; warm-white key keeps skin normal
        // (pink/cyan stay in beams + neon, not the key light)
        PointLight(t, "club_light_stage", new Vector3(225f, 4.6f, -340f),
                   new Color(1f, 0.82f, 0.68f), 1.35f, 21f);
        PointLight(t, "club_light_dance", new Vector3(225f, 5f, -349f),
                   new Color(0.65f, 0.8f, 1f), 1.15f, 19f);
        PointLight(t, "club_light_bar", new Vector3(209f, 3.1f, -350f),
                   new Color(1f, 0.78f, 0.52f), 1.05f, 15f);
        PointLight(t, "club_light_booth", new Vector3(238f, 3.2f, -353f),
                   new Color(0.9f, 0.5f, 1f), 0.95f, 17f);

        ClubColliderCount = s_colliders;
        StaticCombine(root);
        root.SetActive(false);
        return root;
    }

    // ---------------- billiard hall interior ----------------
    // Layout (interior x[35.4,64.6] z[85.4,104.6], door x=50 south):
    // main table centre (50,95) aligned with PoolGame, two decorative
    // side tables on the same row, cue rack + scoreboard north wall,
    // lounge seating north/south, drink shelves on the side walls.
    // Door corridor x[48.5,51.5] from z=85 to the main table stays
    // clear; the main table itself is the first obstacle, with
    // >6m aisles around it to the side tables.
    public static GameObject BuildPoolInterior(Transform parent)
    {
        s_colliders = 0;
        var root = new GameObject("PoolInterior_Stage3");
        if (parent != null) root.transform.SetParent(parent, false);
        var t = root.transform;

        var wood = MTex("poolWoodTex", WoodTex("poolWoodGrain",
                        new Color(0.48f, 0.28f, 0.14f), new Color(0.24f, 0.13f, 0.06f)),
                        Color.white, 0.5f, 2f, 1f);
        var woodDark = MTex("poolWoodDarkTex", WoodTex("poolWoodDarkGrain",
                            new Color(0.30f, 0.17f, 0.09f), new Color(0.14f, 0.08f, 0.04f)),
                            Color.white, 0.45f, 2f, 1f);
        var cloth = MTex("poolClothTex", PileTex("clothPile", new Color(0.09f, 0.46f, 0.26f)),
                         Color.white, 0.22f, 6f, 3f);
        var leather = MTex("poolLeatherTex", TuftTex("leatherTuft", new Color(0.48f, 0.22f, 0.14f)),
                           Color.white, 0.38f, 3f, 2f);
        var leather2 = MTex("poolLeather2Tex", TuftTex("leatherTuft2", new Color(0.18f, 0.32f, 0.26f)),
                            Color.white, 0.38f, 3f, 2f);
        var brass = M("brassTrim", new Color(0.72f, 0.54f, 0.24f), 0.85f);
        var stone = MTex("entranceStone", MarbleTex("stoneStep", new Color(0.40f, 0.40f, 0.44f),
                         new Color(0.78f, 0.78f, 0.82f)), Color.white, 0.4f, 3f, 1f);
        var black = M("poolBlack", new Color(0.06f, 0.06f, 0.07f), 0.3f);
        var warmLamp = M("warmLamp", new Color(1f, 0.85f, 0.6f), 0.4f, new Color(1.2f, 0.9f, 0.55f));
        var neonGreen = M("neonGreen", new Color(0.4f, 1f, 0.6f), 0.4f, new Color(0.25f, 1.1f, 0.45f));

        PoolTable(t, "pool_table_main", PoolTableCenter, wood, woodDark, cloth, black, decoBalls: false);
        PoolTable(t, "pool_table_west", new Vector3(40.5f, 0f, 95f), wood, woodDark, cloth, black, decoBalls: true);
        PoolTable(t, "pool_table_east", new Vector3(59.5f, 0f, 95f), wood, woodDark, cloth, black, decoBalls: true);
        foreach (float tx in new[] { 40.5f, 50f, 59.5f })
        {
            // carpet under each table (visual only, 2cm pile)
            Box(t, "pool_carpet", new Vector3(tx, 0.01f, 95f),
                new Vector3(5.2f, 0.02f, 3.6f),
                MTex("poolCarpetTex", CarpetTex("poolCarpetPat", new Color(0.13f, 0.26f, 0.22f),
                     new Color(0.75f, 0.62f, 0.32f)), Color.white, 0.1f, 3f, 2f), collider: false);
            Box(t, "pool_carpet_border", new Vector3(tx, 0.008f, 95f),
                new Vector3(5.45f, 0.016f, 3.85f),
                M("carpetBorder", new Color(0.30f, 0.12f, 0.10f), 0.1f), collider: false);
            // Main table gets a flat ceiling panel instead of a pendant:
            // the top-down play camera must see the whole table unobstructed.
            // Stage-4: three flush diffuser panels in a brass-trimmed
            // frame (still flat at y=4.55, above the play camera).
            if (tx == 50f)
            {
                Box(t, "pool_ceiling_frame", new Vector3(tx, 4.58f, 95f),
                    new Vector3(3.7f, 0.07f, 1.9f), woodDark, collider: false);
                foreach (float ox in new[] { -1.15f, 0f, 1.15f })
                    Box(t, "pool_ceiling_light", new Vector3(tx + ox, 4.53f, 95f),
                        new Vector3(1.05f, 0.06f, 1.6f), warmLamp, collider: false);
            }
            else PoolPendant(t, tx, warmLamp, black);
        }

        // ---- cue rack + scoreboard on the north wall
        Box(t, "pool_cue_rack", new Vector3(50f, 1.25f, 104.42f),
            new Vector3(4.4f, 1.9f, 0.18f), woodDark);
        Box(t, "pool_cue_rack_shelf", new Vector3(50f, 0.42f, 104.28f),
            new Vector3(4.4f, 0.07f, 0.3f), wood, collider: false);
        var cueMat = MTex("cueWoodTex", WoodTex("cueGrain",
                          new Color(0.82f, 0.64f, 0.40f), new Color(0.55f, 0.38f, 0.20f)),
                          Color.white, 0.55f, 1f, 3f);
        var cueButtMats = new[]
        {
            M("cueButtRed", new Color(0.55f, 0.10f, 0.10f), 0.45f),
            M("cueButtBlue", new Color(0.10f, 0.18f, 0.55f), 0.45f),
            M("cueButtBlack", new Color(0.08f, 0.08f, 0.10f), 0.45f),
            M("cueButtGreen", new Color(0.10f, 0.38f, 0.22f), 0.45f),
        };
        for (int i = 0; i < 8; i++)
        {
            float qx = 48.25f + i * 0.5f;
            // wrapped butt (lower third) + maple shaft + ferrule/tip
            Cyl(t, "pool_cue_butt", new Vector3(qx, 0.70f, 104.24f), 0.020f, 0.50f,
                cueButtMats[i % 4]);
            Cyl(t, "pool_cue", new Vector3(qx, 1.43f, 104.24f), 0.015f, 0.96f, cueMat);
            Cyl(t, "pool_cue_ring", new Vector3(qx, 0.96f, 104.24f), 0.021f, 0.035f, brass);
            Cyl(t, "pool_cue_tip", new Vector3(qx, 1.93f, 104.24f), 0.016f, 0.06f,
                M("cueTip", new Color(0.25f, 0.4f, 0.85f), 0.4f));
        }
        // rack top rail with clip notches + chalk cubes on the shelf
        Box(t, "pool_cue_rack_top", new Vector3(50f, 2.02f, 104.30f),
            new Vector3(4.4f, 0.09f, 0.24f), wood, collider: false);
        for (int i = 0; i < 4; i++)
            Box(t, "pool_chalk", new Vector3(48.6f + i * 0.85f, 0.49f, 104.24f),
                new Vector3(0.055f, 0.055f, 0.055f),
                M("chalkBlue", new Color(0.20f, 0.35f, 0.85f), 0.6f), collider: false);
        // scoreboard: framed procedural face (red/blue halves, digit
        // windows) with a brass trim; live score is in the HUD banner
        Box(t, "pool_scoreboard_frame", new Vector3(50f, 3.7f, 104.53f),
            new Vector3(5.5f, 1.95f, 0.12f), woodDark);
        Box(t, "pool_scoreboard", new Vector3(50f, 3.7f, 104.45f),
            new Vector3(5.2f, 1.7f, 0.08f),
            MTex("scoreBoardTex", ScoreTex(), Color.white, 0.4f, 1f, 1f, 0.45f),
            collider: false);

        // ---- north benches + posters, south sofas + posters
        foreach (float bx in new[] { 41f, 59f })
        {
            Box(t, "pool_bench_seat", new Vector3(bx, 0.28f, 103.95f),
                new Vector3(5f, 0.56f, 0.9f), leather2);
            Box(t, "pool_bench_back", new Vector3(bx, 0.78f, 104.35f),
                new Vector3(5f, 1.15f, 0.26f), leather);
            Box(t, "pool_poster_n_frame", new Vector3(bx, 3.3f, 104.54f),
                new Vector3(3.8f, 1.9f, 0.10f), woodDark);
            Box(t, "pool_poster_n", new Vector3(bx, 3.3f, 104.47f),
                new Vector3(3.6f, 1.7f, 0.08f),
                MTex(bx < 50f ? "poolPosterTexA" : "poolPosterTexB",
                     PosterTex(bx < 50f ? "posterPoolA" : "posterPoolB",
                               bx < 50f ? new Color(0.15f, 0.65f, 0.40f) : new Color(0.75f, 0.25f, 0.20f),
                               new Color(0.08f, 0.16f, 0.12f),
                               bx < 50f ? new Color(0.95f, 0.90f, 0.85f) : new Color(0.15f, 0.15f, 0.18f)),
                     Color.white, 0.4f, 1f, 1f, 0.22f), collider: false);
            Sofa(t, "pool_sofa", new Vector3(bx, 0f, 86.35f), 0f, 5.5f, leather, leather2);
            CoffeeTable(t, "pool_coffee", new Vector3(bx, 0f, 87.9f), wood);
            Glass(t, "pool_coffee_glass", new Vector3(bx - 0.5f, 0.46f, 87.85f));
            Glass(t, "pool_coffee_glass2", new Vector3(bx + 0.45f, 0.46f, 88.0f));
            Cyl(t, "pool_poster_ball_n", new Vector3(bx - 0.9f, 3.3f, 104.4f), 0.5f, 0.06f,
                M("posterBallR", new Color(0.8f, 0.12f, 0.1f), 0.4f, new Color(0.4f, 0.05f, 0.04f)), pitchDeg: 90f);
            Cyl(t, "pool_poster_ball_n2", new Vector3(bx + 0.9f, 3.3f, 104.4f), 0.5f, 0.06f,
                M("posterBallB", new Color(0.12f, 0.25f, 0.8f), 0.4f, new Color(0.05f, 0.1f, 0.4f)), pitchDeg: 90f);
            Box(t, "pool_poster_s_frame", new Vector3(bx, 2.7f, 85.46f),
                new Vector3(3.8f, 1.9f, 0.10f), woodDark);
            Box(t, "pool_poster_s", new Vector3(bx, 2.7f, 85.53f),
                new Vector3(3.6f, 1.7f, 0.08f),
                MTex(bx < 50f ? "poolPosterTexB" : "poolPosterTexA",
                     PosterTex(bx < 50f ? "posterPoolB" : "posterPoolA",
                               bx < 50f ? new Color(0.75f, 0.25f, 0.20f) : new Color(0.15f, 0.65f, 0.40f),
                               new Color(0.08f, 0.16f, 0.12f),
                               bx < 50f ? new Color(0.15f, 0.15f, 0.18f) : new Color(0.95f, 0.90f, 0.85f)),
                     Color.white, 0.4f, 1f, 1f, 0.22f), collider: false);
        }

        // ---- wainscot panelling + chair rail on all four walls
        // (visual skin 6cm proud of the lining; wall colliders behind
        // stay the collision, furniture already stands clear of it)
        Box(t, "pool_wainscot_n", new Vector3(50f, 0.55f, 104.54f),
            new Vector3(29f, 1.1f, 0.08f), woodDark, collider: false);
        // south wainscot in two runs, door opening (x 48.5-51.5) clear
        foreach (float s in new[] { -1f, 1f })
            Box(t, "pool_wainscot_s", new Vector3(50f + s * 8.25f, 0.55f, 85.46f),
                new Vector3(12.5f, 1.1f, 0.08f), woodDark, collider: false);
        Box(t, "pool_wainscot_w", new Vector3(35.46f, 0.55f, 95f),
            new Vector3(0.08f, 1.1f, 19f), woodDark, collider: false);
        Box(t, "pool_wainscot_e", new Vector3(64.54f, 0.55f, 95f),
            new Vector3(0.08f, 1.1f, 19f), woodDark, collider: false);
        Box(t, "pool_rail_n", new Vector3(50f, 1.13f, 104.52f),
            new Vector3(29f, 0.07f, 0.12f), wood, collider: false);
        foreach (float s in new[] { -1f, 1f })
            Box(t, "pool_rail_s", new Vector3(50f + s * 8.25f, 1.13f, 85.48f),
                new Vector3(12.5f, 0.07f, 0.12f), wood, collider: false);
        Box(t, "pool_rail_w", new Vector3(35.48f, 1.13f, 95f),
            new Vector3(0.12f, 0.07f, 19f), wood, collider: false);
        Box(t, "pool_rail_e", new Vector3(64.52f, 1.13f, 95f),
            new Vector3(0.12f, 0.07f, 19f), wood, collider: false);

        // entrance steps (vehicle block) + flanking plants + runner
        EntranceSteps(t, "pool_entrance", PoolDoor.x, PoolDoor.z, PoolDoorW, stone, neonGreen);
        Plant(t, "pool_plant_door_w", new Vector3(46.9f, 0f, 86.3f), 1.0f);
        Plant(t, "pool_plant_door_e", new Vector3(53.1f, 0f, 86.3f), 1.0f);
        Box(t, "pool_runner", new Vector3(50f, 0.012f, 89.2f),
            new Vector3(2.6f, 0.024f, 6.4f),
            MTex("poolRunner", CarpetTex("poolRunnerPat", new Color(0.30f, 0.10f, 0.10f),
                 new Color(0.80f, 0.65f, 0.35f)), Color.white, 0.1f, 1f, 3f), collider: false);

        // ---- armchairs facing the tables (north pair faces south)
        Sofa(t, "pool_chair_nw", new Vector3(41f, 0f, 100.9f), 180f, 1.15f, leather, leather2);
        Sofa(t, "pool_chair_ne", new Vector3(59f, 0f, 100.9f), 180f, 1.15f, leather, leather2);
        Sofa(t, "pool_chair_sw", new Vector3(41f, 0f, 90.1f), 0f, 1.15f, leather2, leather);
        Sofa(t, "pool_chair_se", new Vector3(59f, 0f, 90.1f), 0f, 1.15f, leather2, leather);

        // ---- high tables in the north corners + stools
        foreach (float hx in new[] { 37.6f, 62.4f })
        {
            Cyl(t, "pool_high_top", new Vector3(hx, 1.06f, 102.2f), 0.48f, 0.06f, wood);
            Cyl(t, "pool_high_leg", new Vector3(hx, 0.53f, 102.2f), 0.05f, 1.06f, black);
            Cyl(t, "pool_high_base", new Vector3(hx, 0.03f, 102.2f), 0.3f, 0.06f, black);
            EnvelopeCollider(t, "pool_high_table_col",
                             new Vector3(hx, 0.545f, 102.2f), new Vector3(0.96f, 1.09f, 0.96f));
            Stool(t, "pool_high_stool", new Vector3(hx, 0f, 101.1f), 0.72f, leather);
            Stool(t, "pool_high_stool", new Vector3(hx, 0f, 103.3f), 0.72f, leather);
        }

        // ---- drink shelves + stools on the side walls
        foreach (float s in new[] { -1f, 1f })
        {
            float wx = 50f + s * 14.25f; // shelf centre, wall face at +-14.6
            Box(t, "pool_drink_shelf", new Vector3(wx, 1.05f, 95f),
                new Vector3(0.6f, 0.08f, 6f), wood);
            Box(t, "pool_shelf_bracket", new Vector3(wx, 0.55f, 95f),
                new Vector3(0.45f, 0.95f, 5.6f), woodDark, collider: false);
            Box(t, "pool_shelf_edge", new Vector3(wx - s * 0.31f, 1.02f, 95f),
                new Vector3(0.04f, 0.10f, 6f), brass, collider: false);
            Bottle(t, "pool_shelf_bottle", new Vector3(wx, 1.09f, 93.2f), 0.32f,
                   M("bottleA", new Color(0.75f, 0.45f, 0.15f), 0.7f, new Color(0.35f, 0.18f, 0.04f)));
            Bottle(t, "pool_shelf_bottle2", new Vector3(wx, 1.09f, 96.8f), 0.32f,
                   M("bottleB", new Color(0.2f, 0.65f, 0.45f), 0.7f, new Color(0.05f, 0.3f, 0.18f)));
            Glass(t, "pool_shelf_glass", new Vector3(wx, 1.09f, 94.6f));
            Glass(t, "pool_shelf_glass2", new Vector3(wx, 1.09f, 95.6f));
            Stool(t, "pool_shelf_stool", new Vector3(50f + s * 13.4f, 0f, 92.8f), 0.72f, leather2);
            Stool(t, "pool_shelf_stool", new Vector3(50f + s * 13.4f, 0f, 97.2f), 0.72f, leather2);
        }

        // ---- wall dressing: neon perimeter strip, clock, 8-ball sign
        Box(t, "pool_neon_n", new Vector3(50f, 4.9f, 104.52f),
            new Vector3(27f, 0.1f, 0.08f), neonGreen, collider: false);
        Box(t, "pool_neon_s", new Vector3(50f, 4.9f, 85.48f),
            new Vector3(27f, 0.1f, 0.08f), neonGreen, collider: false);
        Box(t, "pool_neon_w", new Vector3(35.48f, 4.9f, 95f),
            new Vector3(0.08f, 0.1f, 17f), neonGreen, collider: false);
        Box(t, "pool_neon_e", new Vector3(64.52f, 4.9f, 95f),
            new Vector3(0.08f, 0.1f, 17f), neonGreen, collider: false);
        Cyl(t, "pool_clock", new Vector3(64.48f, 3.7f, 95f), 0.45f, 0.09f,
            M("clockFace", new Color(0.92f, 0.90f, 0.85f), 0.3f), rollDeg: 90f);
        Box(t, "pool_clock_hand", new Vector3(64.42f, 3.82f, 95f),
            new Vector3(0.04f, 0.3f, 0.05f), black, collider: false);
        Box(t, "pool_clock_hand2", new Vector3(64.42f, 3.7f, 95.13f),
            new Vector3(0.04f, 0.05f, 0.34f), black, collider: false);
        Cyl(t, "pool_eight_ball_sign", new Vector3(36.1f, 3.7f, 104.5f), 0.42f, 0.08f, black, pitchDeg: 90f);
        Cyl(t, "pool_eight_disc", new Vector3(36.1f, 3.7f, 104.44f), 0.2f, 0.05f,
            M("clockFace", new Color(0.92f, 0.90f, 0.85f), 0.3f), pitchDeg: 90f);

        // ---- point lights: one warm pendant light per table (3)
        foreach (float tx in new[] { 40.5f, 50f, 59.5f })
            PointLight(t, "pool_light_table", new Vector3(tx, 2.25f, 95f),
                       new Color(1f, 0.88f, 0.68f), 1.15f, 11f);

        PoolColliderCount = s_colliders;
        StaticCombine(root);
        root.SetActive(false);
        return root;
    }

    // Flat annulus plate (pocket brass ring): top face + inner and
    // outer skirts, real hole in the middle (stage-4 fix).
    static void PocketRing(Transform parent, string name, Vector3 center,
                           float rIn, float rOut, Material mat)
    {
        const int seg = 28;
        var verts = new Vector3[seg * 4];
        var norms = new Vector3[seg * 4];
        var tris = new int[seg * 18];
        for (int i = 0; i < seg; i++)
        {
            float a = i / (float)seg * Mathf.PI * 2f;
            var d = new Vector3(Mathf.Cos(a), 0f, Mathf.Sin(a));
            verts[i * 4 + 0] = d * rIn;
            verts[i * 4 + 1] = d * rOut;
            verts[i * 4 + 2] = d * rIn + Vector3.down * 0.012f;
            verts[i * 4 + 3] = d * rOut + Vector3.down * 0.012f;
            norms[i * 4 + 0] = Vector3.up; norms[i * 4 + 1] = Vector3.up;
            norms[i * 4 + 2] = -d; norms[i * 4 + 3] = d;
        }
        int t = 0;
        for (int i = 0; i < seg; i++)
        {
            int j = (i + 1) % seg;
            int i0 = i * 4, j0 = j * 4;
            // top annulus (CCW from above)
            tris[t++] = i0; tris[t++] = j0; tris[t++] = i0 + 1;
            tris[t++] = j0; tris[t++] = j0 + 1; tris[t++] = i0 + 1;
            // inner skirt (faces centre)
            tris[t++] = i0; tris[t++] = i0 + 2; tris[t++] = j0;
            tris[t++] = j0; tris[t++] = i0 + 2; tris[t++] = j0 + 2;
            // outer skirt (faces out)
            tris[t++] = i0 + 1; tris[t++] = j0 + 1; tris[t++] = i0 + 3;
            tris[t++] = j0 + 1; tris[t++] = j0 + 3; tris[t++] = i0 + 3;
        }
        var mesh = new Mesh { name = "S4_RingMesh", vertices = verts, normals = norms, triangles = tris };
        mesh.RecalculateBounds();
        var go = new GameObject(name);
        go.transform.SetParent(parent, false);
        go.transform.localPosition = center;
        go.layer = LayerProp;
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        var mr = go.AddComponent<MeshRenderer>();
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        mr.receiveShadows = true;
    }

    // One pool table: outer 3.1x1.7, cloth top y=0.91 (2.84x1.42
    // playfield), rail caps flush at 0.91, pockets at PoolGame's
    // offsets. Single envelope BoxCollider == table outline.
    // The main table gets NO decorative balls: PoolGame spawns its
    // own rack there. Side tables get a static rack for looks.
    static void PoolTable(Transform parent, string name, Vector3 c,
                          Material wood, Material woodDark, Material cloth,
                          Material black, bool decoBalls)
    {
        var g = Group(parent, name, c);
        foreach (float sx in new[] { -1f, 1f })
            foreach (float sz in new[] { -1f, 1f })
                Box(g, name + "_leg", new Vector3(sx * 1.32f, 0.31f, sz * 0.62f),
                    new Vector3(0.2f, 0.62f, 0.2f), woodDark, collider: false);
        Box(g, name + "_apron", new Vector3(0f, 0.68f, 0f),
            new Vector3(2.95f, 0.3f, 1.55f), wood, collider: false);
        Box(g, name + "_cloth", new Vector3(0f, PoolClothY - 0.03f, 0f),
            new Vector3(PoolPlayfieldW, 0.06f, PoolPlayfieldD), cloth, collider: false);
        // rails (caps flush with cloth top) + cushion strips whose
        // inner faces are the playfield edges x=+-1.42 / z=+-0.71
        foreach (float sz in new[] { -1f, 1f })
        {
            Box(g, name + "_rail", new Vector3(0f, PoolTableTopY - 0.045f, sz * 0.78f),
                new Vector3(PoolTableW, 0.09f, 0.14f), wood, collider: false);
            Box(g, name + "_cushion", new Vector3(0f, PoolTableTopY - 0.03f, sz * 0.735f),
                new Vector3(PoolPlayfieldW, 0.06f, 0.05f), cloth, collider: false);
        }
        foreach (float sx in new[] { -1f, 1f })
        {
            Box(g, name + "_rail_end", new Vector3(sx * 1.48f, PoolTableTopY - 0.045f, 0f),
                new Vector3(0.14f, 0.09f, PoolPlayfieldD), wood, collider: false);
            Box(g, name + "_cushion_end", new Vector3(sx * 1.445f, PoolTableTopY - 0.03f, 0f),
                new Vector3(0.05f, 0.06f, PoolPlayfieldD), cloth, collider: false);
        }
        var brass = M("brassTrim", new Color(0.72f, 0.54f, 0.24f), 0.85f);
        var pocketDark = M("pocketDark", new Color(0.015f, 0.015f, 0.02f), 0.05f);
        pocketDark.SetInt("_Cull", 0); // well wall seen from inside
        foreach (var pk in PoolPocketOffsets)
        {
            // stage-4 fix: coplanar brass+black discs read as a solid
            // radiation-symbol plate. Now a true brass annulus at
            // cloth level over a recessed dark well: ring r[0.070,
            // 0.092], tapered inner wall down to a dark floor 85mm
            // below the cloth.
            // cloth box is solid under the pocket, so the well is
            // a shallow dark recess above the cloth: brass ring
            // 10mm proud, dark floor 2mm above cloth, tapered wall
            PocketRing(g, name + "_pocket_rim",
                       new Vector3(pk.x, PoolClothY + 0.010f, pk.y), 0.070f, 0.092f, brass);
            Cone(g, name + "_pocket_wall", new Vector3(pk.x, PoolClothY + 0.004f, pk.y),
                 0.054f, 0.070f, 0.016f, pocketDark);
            Cyl(g, name + "_pocket", new Vector3(pk.x, PoolClothY - 0.004f, pk.y),
                0.058f, 0.012f, pocketDark);
        }
        // diamond sights inlaid in the rails + apron brass line +
        // turned-leg feet (all flush/below the 0.91 top plane)
        var sight = M("railSight", new Color(0.95f, 0.92f, 0.82f), 0.5f,
                      new Color(0.25f, 0.23f, 0.18f));
        foreach (float sz in new[] { -1f, 1f })
            foreach (float ox in new[] { -1.065f, -0.355f, 0.355f, 1.065f })
                Cyl(g, name + "_sight", new Vector3(ox, PoolTableTopY - 0.002f, sz * 0.78f),
                    0.018f, 0.008f, sight);
        foreach (float sx in new[] { -1f, 1f })
            Cyl(g, name + "_sight_end", new Vector3(sx * 1.48f, PoolTableTopY - 0.002f, 0f),
                0.018f, 0.008f, sight);
        Box(g, name + "_apron_trim", new Vector3(0f, 0.55f, 0f),
            new Vector3(2.97f, 0.035f, 1.57f), brass, collider: false);
        foreach (float sx in new[] { -1f, 1f })
            foreach (float sz in new[] { -1f, 1f })
                Cyl(g, name + "_foot", new Vector3(sx * 1.32f, 0.035f, sz * 0.62f),
                    0.15f, 0.07f, brass);
        EnvelopeCollider(g, name + "_col", new Vector3(0f, PoolTableTopY / 2f, 0f),
                         new Vector3(PoolTableW, PoolTableTopY, PoolTableD));
        if (!decoBalls) return;
        var red = M("ballRed", new Color(0.78f, 0.08f, 0.08f), 0.55f);
        var blue = M("ballBlue", new Color(0.08f, 0.16f, 0.75f), 0.55f);
        var cue = M("ballCue", new Color(0.95f, 0.95f, 0.95f), 0.55f);
        Ball(g, name + "_cue_ball", new Vector3(-1f, PoolBallY, 0f), 0.045f, cue);
        int idx = 0;
        for (int row = 0; row < 5; row++)
            for (int k = 0; k <= row; k++)
            {
                var p = new Vector3(0.55f + row * 0.082f, PoolBallY,
                                    (k - row * 0.5f) * 0.094f);
                Ball(g, name + "_ball", p, 0.045f,
                     idx == 4 ? black : (idx % 2 == 0 ? red : blue));
                idx++;
            }
        // triangle rack resting on the cloth beside the rack spot
        Box(g, name + "_triangle", new Vector3(-0.45f, PoolClothY + 0.02f, 0.42f),
            new Vector3(0.34f, 0.04f, 0.04f), woodDark, collider: false, yawDeg: 30f);
        Box(g, name + "_triangle", new Vector3(-0.45f, PoolClothY + 0.02f, 0.42f),
            new Vector3(0.34f, 0.04f, 0.04f), woodDark, collider: false, yawDeg: -30f);
    }

    // Three-shade pendant over a pool table (shades y~1.95, rods to
    // the 5.7 ceiling). Visual only, well above head height.
    static void PoolPendant(Transform parent, float tx, Material warmLamp, Material black)
    {
        Box(parent, "pool_pendant_bar", new Vector3(tx, 2.95f, 95f),
            new Vector3(2.3f, 0.06f, 0.08f), black, collider: false);
        foreach (float ox in new[] { -0.95f, 0.95f })
            Cyl(parent, "pool_pendant_rod", new Vector3(tx + ox, 4.35f, 95f),
                0.02f, 2.75f, black);
        var shade = M("pendantShade", new Color(0.10f, 0.35f, 0.22f), 0.5f,
                      new Color(0.05f, 0.22f, 0.12f));
        var brass = M("brassTrim", new Color(0.72f, 0.54f, 0.24f), 0.85f);
        foreach (float ox in new[] { -0.95f, 0f, 0.95f })
        {
            Cyl(parent, "pool_pendant_stem", new Vector3(tx + ox, 2.90f, 95f),
                0.018f, 0.16f, brass);
            Cone(parent, "pool_pendant_shade", new Vector3(tx + ox, 2.74f, 95f),
                 0.30f, 0.09f, 0.26f, shade);
            Cyl(parent, "pool_pendant_rim", new Vector3(tx + ox, 2.62f, 95f),
                0.30f, 0.025f, brass);
            Ball(parent, "pool_pendant_bulb", new Vector3(tx + ox, 2.58f, 95f),
                 0.085f, warmLamp);
            // soft warm beam cone onto the cloth (no extra light)
            Cone(parent, "pool_pendant_beam", new Vector3(tx + ox, 1.78f, 95f),
                 0.85f, 0.24f, 1.65f,
                 BeamMat("beamWarm", new Color(1f, 0.85f, 0.55f, 0.055f)));
        }
    }
}
