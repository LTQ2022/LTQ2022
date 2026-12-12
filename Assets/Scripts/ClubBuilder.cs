using System.Collections.Generic;
using UnityEngine;

// Nightclub + pool hall builder, parameterised by site origin and size
// (map batch): the district build is the original Godot phase-2 layout
// (club 30x18 at (156,0,-52), pool hall 20x14 at (-152,0,40)); the Sunshine
// Keys main-map build is EXPANDED (40x24 hall, 9 dancer spots, static
// figure spots) at its own origin. Venue signs are baked-texture quads
// (Chinese text) instead of TextMesh. Walls carry BoxColliders.
public static class ClubBuilder
{
    static Mesh cubeMesh, cylMesh, sphereMesh, quadMesh;
    static Dictionary<string, Material> M;

    public class DancerDef
    {
        public GameObject prefab;
        public string mats;    // Resources <mats>.json for ApplyMatTruth
        public string texDir;  // Resources texture folder for ApplyMatTruth
        public string ctrl;    // Resources animator controller name
        public DancerDef(GameObject p, string m, string t, string c) { prefab = p; mats = m; texDir = t; ctrl = c; }
    }

    public class Result
    {
        public Transform decoBalls;
        public List<Transform> dancerRoots = new List<Transform>();
        public List<string> dancerCtrls = new List<string>();
        public List<Vector3> staticSpots = new List<Vector3>();
        public List<float> staticYaws = new List<float>();
        public Vector3 barFront = new Vector3(152f, 0f, -58.6f);
        public Vector3 stageFront = new Vector3(162f, 0f, -52f);
        public Vector3 tableCenter = new Vector3(-152f, 0f, 40f);
        public Vector3 clubDoor = new Vector3(138f, 0f, -52f);
    }

    static Material Mat(string key, Color c, float rough = 0.92f, float metal = 0f, Color emis = default(Color), float emisE = 0f)
    {
        if (M.TryGetValue(key, out var m)) return m;
        m = new Material(Shader.Find("Standard"));
        m.color = c;
        m.SetFloat("_Metallic", metal);
        m.SetFloat("_Glossiness", 1f - rough);
        if (emisE > 0f)
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", emis * emisE);
        }
        M[key] = m;
        return m;
    }

    static Mesh PrimitiveMesh(PrimitiveType t)
    {
        var go = GameObject.CreatePrimitive(t);
        var mesh = go.GetComponent<MeshFilter>().sharedMesh;
        Object.DestroyImmediate(go);
        return mesh;
    }

    static GameObject Box(Transform parent, Vector3 size, Vector3 pos, Material mat, bool collide = false)
    {
        var go = new GameObject("part");
        go.transform.SetParent(parent, false);
        go.transform.localPosition = pos;
        go.transform.localScale = size;
        go.AddComponent<MeshFilter>().sharedMesh = cubeMesh;
        go.AddComponent<MeshRenderer>().sharedMaterial = mat;
        go.isStatic = true;
        if (collide)
        {
            var col = go.AddComponent<BoxCollider>();
            col.center = Vector3.zero;
            col.size = Vector3.one;   // unit cube scaled by transform
        }
        return go;
    }

    // Baked-texture sign: glowing Chinese text on transparency (Unlit so it
    // reads as neon at any light level).
    static void SignPlane(Transform parent, Texture2D tex, Vector3 pos, float rotY, float width)
    {
        if (tex == null) return;
        var go = new GameObject("Sign");
        go.transform.SetParent(parent, false);
        go.transform.localPosition = pos;
        go.transform.localRotation = Quaternion.Euler(0f, rotY, 0f);
        float h = width * tex.height / Mathf.Max(1f, tex.width);
        go.transform.localScale = new Vector3(width, h, 1f);
        go.AddComponent<MeshFilter>().sharedMesh = quadMesh;
        var mr = go.AddComponent<MeshRenderer>();
        var sh = Shader.Find("Unlit/Transparent");
        if (sh == null) sh = Shader.Find("Unlit/Texture");
        if (sh == null) { Debug.LogWarning("SignPlane: no unlit shader available, sign skipped"); return; }
        var m = new Material(sh);
        m.mainTexture = tex;
        mr.sharedMaterial = m;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
    }

    static void PointLight(Transform parent, Vector3 pos, Color color, float intensity, float range)
    {
        var go = new GameObject("Light");
        go.transform.SetParent(parent, false);
        go.transform.localPosition = pos;
        var l = go.AddComponent<Light>();
        l.type = LightType.Point;
        l.color = color;
        l.intensity = intensity;
        l.range = range;
        l.shadows = LightShadows.None;
    }

    public static Result Build(Transform parent, List<DancerDef> dancers, Texture2D clubSign, Texture2D poolSign,
                               Vector3 clubOrigin, Vector3 poolOrigin, bool expanded)
    {
        cubeMesh = PrimitiveMesh(PrimitiveType.Cube);
        cylMesh = PrimitiveMesh(PrimitiveType.Cylinder);
        sphereMesh = PrimitiveMesh(PrimitiveType.Sphere);
        quadMesh = PrimitiveMesh(PrimitiveType.Quad);
        if (M == null) M = new Dictionary<string, Material>();
        var res = new Result();
        BuildClub(parent, dancers, clubSign, clubOrigin, expanded, res);
        BuildPoolHall(parent, poolSign, poolOrigin, res);
        return res;
    }

    static void BuildClub(Transform parent, List<DancerDef> dancers, Texture2D sign, Vector3 origin, bool expanded, Result res)
    {
        var root = new GameObject("NightClub").transform;
        root.SetParent(parent, false);
        root.position = origin;
        float W = expanded ? 40f : 30f, D = expanded ? 24f : 18f, H = expanded ? 7f : 6f;
        var wall = Mat("ext", new Color(0.16f, 0.15f, 0.22f), 0.9f);
        var inner = Mat("inner", new Color(0.07f, 0.06f, 0.10f), 0.95f);
        var floorM = Mat("floor", new Color(0.05f, 0.05f, 0.07f), 0.35f, 0.2f);
        var stageM = Mat("stage", new Color(0.03f, 0.03f, 0.04f), 0.5f);
        var wood = Mat("wood", new Color(0.23f, 0.13f, 0.07f), 0.6f);
        var neonPink = Mat("neonp", new Color(0.2f, 0.02f, 0.1f), 0.5f, 0f, new Color(1.0f, 0.18f, 0.58f), 2.4f);
        var neonCyan = Mat("neonc", new Color(0.02f, 0.1f, 0.12f), 0.5f, 0f, new Color(0.13f, 0.83f, 0.93f), 2.2f);

        Box(root, new Vector3(W, 0.1f, D), new Vector3(0f, 0.01f, 0f), floorM);
        Box(root, new Vector3(W, H, 0.4f), new Vector3(0f, H * 0.5f, -D * 0.5f + 0.2f), wall, true);
        Box(root, new Vector3(W, H, 0.4f), new Vector3(0f, H * 0.5f, D * 0.5f - 0.2f), wall, true);
        Box(root, new Vector3(0.4f, H, D), new Vector3(W * 0.5f - 0.2f, H * 0.5f, 0f), wall, true);
        float segLen = (D - 2.8f) * 0.5f, segOff = 1.4f + segLen * 0.5f;
        Box(root, new Vector3(0.4f, H, segLen), new Vector3(-W * 0.5f + 0.2f, H * 0.5f, -segOff), wall, true);
        Box(root, new Vector3(0.4f, H, segLen), new Vector3(-W * 0.5f + 0.2f, H * 0.5f, segOff), wall, true);
        Box(root, new Vector3(0.4f, H - 2.6f, 2.8f), new Vector3(-W * 0.5f + 0.2f, 2.6f + (H - 2.6f) * 0.5f, 0f), wall, true);
        Box(root, new Vector3(W - 0.8f, H - 0.1f, 0.1f), new Vector3(0f, (H - 0.1f) * 0.5f, -D * 0.5f + 0.25f), inner);
        Box(root, new Vector3(W - 0.8f, H - 0.1f, 0.1f), new Vector3(0f, (H - 0.1f) * 0.5f, D * 0.5f - 0.25f), inner);
        Box(root, new Vector3(0.1f, H - 0.1f, D - 0.8f), new Vector3(W * 0.5f - 0.25f, (H - 0.1f) * 0.5f, 0f), inner);
        Box(root, new Vector3(W + 0.8f, 0.3f, D + 0.8f), new Vector3(0f, H + 0.15f, 0f), Mat("roof", new Color(0.10f, 0.09f, 0.14f), 0.95f));
        // stage (east end, top at 0.56) + neon frame on the back wall
        float stageDepth = Mathf.Min(12f, D - 4f);
        Box(root, new Vector3(8f, 0.5f, stageDepth), new Vector3(W * 0.5f - 4.5f, 0.31f, 0f), stageM, true);
        Box(root, new Vector3(0.08f, 0.18f, stageDepth - 0.4f), new Vector3(W * 0.5f - 0.55f, 3.6f, 0f), neonPink);
        Box(root, new Vector3(0.08f, 0.18f, stageDepth - 0.4f), new Vector3(W * 0.5f - 0.55f, 1.4f, 0f), neonPink);
        // bar (north wall) + back shelf
        float barLen = expanded ? 14f : 10f;
        float barCx = -W * 0.5f + 6f + barLen * 0.5f;
        Box(root, new Vector3(barLen, 1.1f, 0.9f), new Vector3(barCx, 0.61f, -D * 0.5f + 1.4f), wood, true);
        Box(root, new Vector3(barLen + 0.4f, 0.08f, 1.1f), new Vector3(barCx, 1.2f, -D * 0.5f + 1.4f), Mat("bartop", new Color(0.35f, 0.22f, 0.12f), 0.3f));
        Box(root, new Vector3(barLen, 2.2f, 0.4f), new Vector3(barCx, 1.7f, -D * 0.5f + 0.7f), wood);
        // booths (south wall)
        int booths = expanded ? 5 : 3;
        for (int i = 0; i < booths; i++)
        {
            float bx = -(booths - 1) * 3f + i * 6f;
            Box(root, new Vector3(3.2f, 0.55f, 1.0f), new Vector3(bx, 0.34f, D * 0.5f - 1.3f), Mat("booth", new Color(0.28f, 0.08f, 0.16f), 0.8f), true);
            Box(root, new Vector3(0.9f, 0.72f, 0.9f), new Vector3(bx, 0.42f, D * 0.5f - 2.6f), wood, true);
        }
        Box(root, new Vector3(W - 2f, 0.14f, 0.08f), new Vector3(0f, 3.1f, -D * 0.5f + 0.52f), neonCyan);
        Box(root, new Vector3(W - 2f, 0.14f, 0.08f), new Vector3(0f, 3.1f, D * 0.5f - 0.52f), neonPink);
        PointLight(root, new Vector3(W * 0.5f - 8f, H - 1.4f, 0f), new Color(1.0f, 0.35f, 0.75f), 1.6f, 22f);
        PointLight(root, new Vector3(-W * 0.5f + 8f, H - 1.4f, 0f), new Color(0.35f, 0.75f, 1.0f), 1.3f, 22f);
        PointLight(root, new Vector3(barCx, 2.6f, -D * 0.5f + 2.4f), new Color(1.0f, 0.8f, 0.55f), 0.9f, 9f);
        SignPlane(root, sign, new Vector3(-W * 0.5f - 0.6f, 4.4f, 0f), -90f, 7.5f);
        Box(root, new Vector3(16f, 0.04f, 13f), new Vector3(-W * 0.5f - 7.5f, 0.02f, 0f), Mat("apron", new Color(0.09f, 0.09f, 0.10f), 0.95f));

        res.barFront = origin + new Vector3(barCx, 0f, -D * 0.5f + 2.4f);
        res.stageFront = origin + new Vector3(W * 0.5f - 9f, 0f, 0f);
        res.clubDoor = origin + new Vector3(-W * 0.5f - 3f, 0f, 0f);

        // Dancer spots: stage row (+ floor row when expanded)
        var spots = new List<Vector3>();
        if (expanded)
        {
            for (int i = 0; i < 5; i++) spots.Add(new Vector3(W * 0.5f - 3.5f, 0.56f, -5.2f + i * 2.6f));
            for (int i = 0; i < 4; i++) spots.Add(new Vector3(W * 0.5f - 11f, 0.06f, -4.5f + i * 3f));
        }
        else
        {
            spots.Add(new Vector3(W * 0.5f - 3.5f, 0.56f, -3.4f));
            spots.Add(new Vector3(W * 0.5f - 2.7f, 0.56f, 0f));
            spots.Add(new Vector3(W * 0.5f - 3.5f, 0.56f, 3.4f));
        }
        if (dancers != null)
        {
            for (int i = 0; i < spots.Count; i++)
            {
                var def = dancers[i % dancers.Count];
                if (def == null || def.prefab == null) continue;
                var d = Object.Instantiate(def.prefab);
                d.name = "Dancer_" + i;
                GameMain.ApplyMatTruth(d, def.mats, def.texDir);
                d.transform.SetParent(root, false);
                d.transform.localPosition = spots[i];
                d.transform.localRotation = Quaternion.Euler(0f, -90f, 0f);   // face the hall (-X)
                res.dancerRoots.Add(d.transform);
                res.dancerCtrls.Add(def.ctrl);
            }
        }
        // Static figure spots (expanded club): bar stools, booth seats, wall
        if (expanded)
        {
            for (int i = 0; i < 3; i++) { res.staticSpots.Add(origin + new Vector3(barCx - 4f + i * 4f, 0f, -D * 0.5f + 2.8f)); res.staticYaws.Add(180f); }
            for (int i = 0; i < booths; i++) { float bx = -(booths - 1) * 3f + i * 6f; res.staticSpots.Add(origin + new Vector3(bx, 0f, D * 0.5f - 1.3f)); res.staticYaws.Add(180f); }
            res.staticSpots.Add(origin + new Vector3(-W * 0.5f + 1.4f, 0f, 0f)); res.staticYaws.Add(90f);
        }
    }

    static void BuildPoolHall(Transform parent, Texture2D sign, Vector3 origin, Result res)
    {
        var root = new GameObject("PoolHall").transform;
        root.SetParent(parent, false);
        root.position = origin;
        float cx = 0f, cz = 0f;
        var wall = Mat("pext", new Color(0.20f, 0.17f, 0.13f), 0.9f);
        var inner = Mat("pinner", new Color(0.13f, 0.10f, 0.08f), 0.95f);
        var floorM = Mat("pfloor", new Color(0.16f, 0.11f, 0.07f), 0.7f);
        Box(root, new Vector3(20f, 0.1f, 14f), new Vector3(cx, 0.01f, cz), floorM);
        Box(root, new Vector3(20f, 4.5f, 0.4f), new Vector3(cx, 2.25f, cz - 6.8f), wall, true);
        Box(root, new Vector3(20f, 4.5f, 0.4f), new Vector3(cx, 2.25f, cz + 6.8f), wall, true);
        Box(root, new Vector3(0.4f, 4.5f, 14f), new Vector3(cx - 9.8f, 2.25f, cz), wall, true);
        Box(root, new Vector3(0.4f, 4.5f, 5.6f), new Vector3(cx + 9.8f, 2.25f, cz - 4.2f), wall, true);
        Box(root, new Vector3(0.4f, 4.5f, 5.6f), new Vector3(cx + 9.8f, 2.25f, cz + 4.2f), wall, true);
        Box(root, new Vector3(0.4f, 1.9f, 2.4f), new Vector3(cx + 9.8f, 3.55f, cz), wall, true);
        Box(root, new Vector3(19.2f, 4.4f, 0.1f), new Vector3(cx, 2.2f, cz - 6.55f), inner);
        Box(root, new Vector3(19.2f, 4.4f, 0.1f), new Vector3(cx, 2.2f, cz + 6.55f), inner);
        Box(root, new Vector3(20.8f, 0.3f, 14.8f), new Vector3(cx, 4.65f, cz), Mat("proof", new Color(0.12f, 0.10f, 0.08f), 0.95f));
        // table: wooden frame + green cloth + 6 pockets + legs (top at 0.85)
        var wood = Mat("pwood", new Color(0.16f, 0.09f, 0.04f), 0.55f);
        var cloth = Mat("cloth", new Color(0.05f, 0.42f, 0.16f), 0.95f);
        Box(root, new Vector3(3.1f, 0.14f, 1.7f), new Vector3(cx, 0.80f, cz), wood, true);
        Box(root, new Vector3(2.84f, 0.05f, 1.42f), new Vector3(cx, 0.885f, cz), cloth);
        foreach (float sx in new[] { -1.35f, 1.35f })
            foreach (float sz in new[] { -0.62f, 0.62f })
                Box(root, new Vector3(0.14f, 0.8f, 0.14f), new Vector3(cx + sx, 0.4f, cz + sz), wood);
        var pocketM = Mat("pocket", new Color(0.01f, 0.01f, 0.01f), 0.9f);
        foreach (float px in new[] { -1.42f, 0f, 1.42f })
            foreach (float pz in new[] { -0.71f, 0.71f })
            {
                var pk = new GameObject("pocket");
                pk.transform.SetParent(root, false);
                pk.transform.localPosition = new Vector3(cx + px, 0.90f, cz + pz);
                pk.transform.localScale = new Vector3(0.17f, 0.03f, 0.17f);   // Unity cylinder h=2 -> 0.06 m
                pk.AddComponent<MeshFilter>().sharedMesh = cylMesh;
                pk.AddComponent<MeshRenderer>().sharedMaterial = pocketM;
            }
        // deco balls (hidden while a game runs)
        var balls = new GameObject("DecoBalls").transform;
        balls.SetParent(root, false);
        Ball(balls, new Vector3(cx - 1.0f, 0.955f, cz), Mat("bw", new Color(0.95f, 0.95f, 0.95f), 0.35f));
        var red = Mat("br", new Color(0.78f, 0.08f, 0.08f), 0.35f);
        var blue = Mat("bb", new Color(0.08f, 0.16f, 0.75f), 0.35f);
        var black = Mat("bk", new Color(0.02f, 0.02f, 0.02f), 0.35f);
        int idx = 0;
        for (int row = 0; row < 5; row++)
            for (int k = 0; k <= row; k++)
            {
                var m = idx == 4 ? black : (idx % 2 == 0 ? red : blue);
                Ball(balls, new Vector3(cx + 0.55f + row * 0.082f, 0.955f, cz + (k - row * 0.5f) * 0.094f), m);
                idx++;
            }
        res.decoBalls = balls;
        res.tableCenter = origin;
        // two cue sticks leaning on the west wall
        var cueM = Mat("cue", new Color(0.55f, 0.38f, 0.20f), 0.5f);
        for (int i = 0; i < 2; i++)
        {
            var cue = new GameObject("cue");
            cue.transform.SetParent(root, false);
            cue.transform.localPosition = new Vector3(cx - 9.35f, 0.75f, cz - 2.0f + i * 0.35f);
            cue.transform.localRotation = Quaternion.Euler(0f, 0f, 12.6f);
            cue.transform.localScale = new Vector3(0.027f, 0.725f, 0.027f);   // Unity cylinder h=2 -> 1.45 m
            cue.AddComponent<MeshFilter>().sharedMesh = cylMesh;
            cue.AddComponent<MeshRenderer>().sharedMaterial = cueM;
        }
        Box(root, new Vector3(1.6f, 0.12f, 0.5f), new Vector3(cx, 2.5f, cz),
            Mat("shade", new Color(0.05f, 0.30f, 0.12f), 0.6f, 0f, new Color(0.2f, 0.9f, 0.4f), 0.7f));
        PointLight(root, new Vector3(cx, 2.2f, cz), new Color(1.0f, 0.92f, 0.78f), 1.5f, 11f);
        PointLight(root, new Vector3(cx - 6f, 3.4f, cz), new Color(1.0f, 0.85f, 0.65f), 0.7f, 12f);
        SignPlane(root, sign, new Vector3(cx + 10.4f, 3.6f, cz), 90f, 6.5f);
        Box(root, new Vector3(12f, 0.04f, 9f), new Vector3(cx + 15.5f, 0.02f, cz), Mat("papron", new Color(0.09f, 0.09f, 0.10f), 0.95f));
    }

    static void Ball(Transform parent, Vector3 pos, Material mat)
    {
        var b = new GameObject("ball");
        b.transform.SetParent(parent, false);
        b.transform.localPosition = pos;
        b.transform.localScale = new Vector3(0.09f, 0.09f, 0.09f);   // sphere primitive r=0.5 -> r=0.045
        b.AddComponent<MeshFilter>().sharedMesh = sphereMesh;
        b.AddComponent<MeshRenderer>().sharedMaterial = mat;
    }
}
