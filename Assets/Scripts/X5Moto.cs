using System.Collections.Generic;
using UnityEngine;

// =====================================================================
// X5 (雅迪 X5 军舰, id stays "moto_ev") accessory systems that do not
// belong in the generic CarLights/Fleet paths:
//   X5Strobes -- aircraft strobes (red right / blue left double flash,
//                white tail bar triple flash, 1.2 s cycle), rainbow
//                LED strips, ground glow pool + point light.
//                Web source: play.html x5Strobes (research §1.6).
//   X5Dash    -- phone-dash dynamic texture (speed / gear / battery),
//                web dashTex equivalent (256x160 canvas).
// Both are attached by CarLights.SetupMoto / GameMain.BuildMotoVisual
// only when the X5 node names exist on the model, so the legacy
// buildEV placeholder FBX keeps working unchanged. Node convention
// (implementer A): strobe_R, strobe_L, strobe_bar, led_strip_L/R,
// glow_pool; dash node name is searched loosely (dash/screen/phone).
// Day/night: this build is TRUE BRIGHT DAY (no night cycle), so the
// web night levels are driven by the headlamp switch (low/high on =
// "night" levels), set via SetNight from CarLights.SetState.
// =====================================================================
public class X5Strobes : MonoBehaviour
{
    readonly List<Material> redMats = new List<Material>();
    readonly List<Material> blueMats = new List<Material>();
    readonly List<Material> whiteMats = new List<Material>();
    readonly List<Material> ledMats = new List<Material>();
    Material poolMat;
    Light poolLight;
    public bool night = false;
    public bool found = false;

    static readonly Color Red = new Color(1f, 0.102f, 0.165f);    // 0xff1a2a
    static readonly Color Blue = new Color(0.165f, 0.357f, 1f);   // 0x2a5bff

    public static X5Strobes Attach(Transform visual)
    {
        if (visual == null) return null;
        if (Vehicle.FindDeep(visual, "strobe_R") == null
            && Vehicle.FindDeep(visual, "glow_pool") == null
            && Vehicle.FindDeep(visual, "led_strip_L") == null)
            return null;   // not the X5 model (legacy placeholder)
        var go = new GameObject("X5Strobes");
        go.transform.SetParent(visual, false);
        var s = go.AddComponent<X5Strobes>();
        s.Init(visual);
        return s;
    }

    void Collect(Transform visual, string node, List<Material> into)
    {
        var n = Vehicle.FindDeep(visual, node);
        if (n == null) { Debug.Log("X5STROBE node " + node + " missing"); return; }
        foreach (var rend in n.GetComponentsInChildren<Renderer>())
        {
            var mats = rend.materials;   // clones on access: private copies
            rend.materials = mats;
            foreach (var m in mats) if (m != null && !into.Contains(m)) into.Add(m);
        }
    }

    void Init(Transform visual)
    {
        Collect(visual, "strobe_R", redMats);
        Collect(visual, "strobe_L", blueMats);
        Collect(visual, "strobe_bar", whiteMats);
        Collect(visual, "led_strip_L", ledMats);
        Collect(visual, "led_strip_R", ledMats);
        var pool = Vehicle.FindDeep(visual, "glow_pool");
        if (pool != null)
        {
            var rend = pool.GetComponentInChildren<Renderer>();
            if (rend != null)
            {
                poolMat = rend.material;   // private clone
                // Web pool is an additive transparent plane; force that
                // state on a Standard material so a plain FBX import
                // (opaque) cannot render as a solid slab on the road.
                if (poolMat.shader != null && poolMat.shader.name == "Standard")
                {
                    poolMat.SetFloat("_Mode", 3f);
                    poolMat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                    poolMat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.One);
                    poolMat.SetInt("_ZWrite", 0);
                    poolMat.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
                    poolMat.EnableKeyword("_ALPHABLEND_ON");
                    poolMat.EnableKeyword("_EMISSION");
                    poolMat.renderQueue = 3000;
                }
                rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                rend.receiveShadows = false;
            }
        }
        // Web point light (0,0.2,-0.86) range 3.4; parented to the
        // visual so lean/wheelie carry it. Intensity scaled for the
        // legacy pipeline (web physical units do not transfer).
        var lgo = new GameObject("X5GlowPoint");
        lgo.transform.SetParent(visual, false);
        lgo.transform.localPosition = new Vector3(0f, 0.2f, -0.86f);
        poolLight = lgo.AddComponent<Light>();
        poolLight.type = LightType.Point;
        poolLight.range = 3.4f;
        poolLight.shadows = LightShadows.None;
        poolLight.renderMode = LightRenderMode.ForcePixel;
        found = redMats.Count + blueMats.Count + whiteMats.Count + ledMats.Count > 0 || poolMat != null;
        Debug.Log($"X5STROBE init red={redMats.Count} blue={blueMats.Count} white={whiteMats.Count} led={ledMats.Count} pool={(poolMat != null)}");
    }

    static void DriveMat(Material m, Color hue, float mul)
    {
        if (m == null) return;
        if (m.HasProperty("_EmissionColor"))
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", hue * mul);
        }
        if (m.HasProperty("_Color"))
        {
            var c = m.GetColor("_Color");
            // Keep alpha (glow pool); RGB follows the hue so unlit /
            // basic materials (web MeshBasicMaterial) also flash.
            m.SetColor("_Color", new Color(hue.r * Mathf.Min(mul, 1.5f),
                                           hue.g * Mathf.Min(mul, 1.5f),
                                           hue.b * Mathf.Min(mul, 1.5f), c.a));
        }
    }

    // Double/triple flash inside the 1.2 s cycle (web: k flashes,
    // interval 0.085, width 0.04 of cycle, phase offset). Returns the
    // flash strength 0..1 at cycle time tc (seconds, 0..1.2).
    static float Flash(float tc, int k, float offsetSec)
    {
        float local = Mathf.Repeat(tc - offsetSec, 1.2f);
        const float width = 0.04f * 1.2f;      // 0.048 s
        const float interval = 0.085f * 1.2f;  // 0.102 s
        for (int i = 0; i < k; i++)
        {
            float start = i * interval;
            if (local >= start && local < start + width) return 1f;
        }
        return 0f;
    }

    void Update() { TickAt(Time.time); }

    public void TickAt(float t)
    {
        if (!found) return;
        float tc = Mathf.Repeat(t, 1.2f);
        float mulOn = night ? 6f : 3f;
        float fR = Flash(tc, 2, 0f);
        float fB = Flash(tc, 2, 0.6f);          // phase 0.5
        float fW = Flash(tc, 3, 0.3f) * 0.45f;  // phase 0.25, coeff 0.45
        foreach (var m in redMats) DriveMat(m, Red, fR > 0f ? mulOn : 0.06f);
        foreach (var m in blueMats) DriveMat(m, Blue, fB > 0f ? mulOn : 0.06f);
        foreach (var m in whiteMats) DriveMat(m, Color.white, fW > 0f ? mulOn * fW : 0.06f);
        Color hue = Color.HSVToRGB(Mathf.Repeat(t * 0.15f, 1f), 1f, 1f);
        foreach (var m in ledMats) DriveMat(m, hue, night ? 2.2f : 1.3f);
        float any = Mathf.Max(fR, Mathf.Max(fB, fW));
        Color glow = fR > 0f ? Red : fB > 0f ? Blue : fW > 0f ? Color.white : hue;
        if (poolMat != null)
        {
            float alpha = (night ? 0.75f : 0.06f) * (any > 0f ? 1f : 0.55f);
            if (poolMat.HasProperty("_Color"))
            {
                var c = poolMat.GetColor("_Color");
                poolMat.SetColor("_Color", new Color(glow.r, glow.g, glow.b, alpha));
            }
            if (poolMat.HasProperty("_EmissionColor"))
                poolMat.SetColor("_EmissionColor", glow * (night ? 1.2f : 0.5f));
        }
        if (poolLight != null)
        {
            poolLight.color = glow;
            // web base night1.0/day0.25 + any*(night9/day2.5), scaled
            // x0.15 into legacy-pipeline units (bench-tunable).
            poolLight.intensity = ((night ? 1.0f : 0.25f) + any * (night ? 9f : 2.5f)) * 0.15f;
            poolLight.enabled = poolLight.intensity > 0.001f;
        }
    }
}

// Phone-dash dynamic texture: speed km/h, gear label, battery bar.
// Web dashTex is a 256x160 canvas redrawn per frame; here redrawn
// only when a displayed integer changes (10 Hz cap in GameMain).
public class X5Dash : MonoBehaviour
{
    Texture2D tex;
    int lastKmh = -1, lastBatt = -1;
    string lastGear = "";
    public bool found = false;

    public static X5Dash Attach(Transform visual)
    {
        if (visual == null) return null;
        Transform node = null;
        foreach (var t in visual.GetComponentsInChildren<Transform>(true))
        {
            string n = t.name.ToLowerInvariant();
            if (n.Contains("dash") || n.Contains("phone_screen") || n.Contains("screen")
                || n.Contains("display"))
            {
                if (t.GetComponentInChildren<Renderer>() != null) { node = t; break; }
            }
        }
        if (node == null)
        {
            Debug.Log("X5DASH no dash/screen/phone node on model -- static placeholder stays");
            return null;
        }
        var go = new GameObject("X5Dash");
        go.transform.SetParent(visual, false);
        var d = go.AddComponent<X5Dash>();
        d.Init(node);
        return d;
    }

    void Init(Transform node)
    {
        var rend = node.GetComponentInChildren<Renderer>();
        if (rend == null) return;
        tex = new Texture2D(256, 160, TextureFormat.RGB24, false);
        tex.name = "X5DashTex";
        var mat = rend.material;   // private clone
        mat.mainTexture = tex;
        if (mat.HasProperty("_EmissionMap"))
        {
            mat.SetTexture("_EmissionMap", tex);
            mat.EnableKeyword("_EMISSION");
            mat.SetColor("_EmissionColor", Color.white * 0.9f);
        }
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
        found = true;
        Draw(0, "1", 1f, force: true);
        Debug.Log("X5DASH attached to node " + node.name);
    }

    // 5x7 bitmap glyphs, rows top->bottom, '#' = lit.
    static readonly Dictionary<char, string[]> Glyphs = new Dictionary<char, string[]>
    {
        { '0', new[] { ".###.", "#...#", "#..##", "#.#.#", "##..#", "#...#", ".###." } },
        { '1', new[] { "..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###." } },
        { '2', new[] { ".###.", "#...#", "....#", "...#.", "..#..", ".#...", "#####" } },
        { '3', new[] { "#####", "...#.", "..#..", "...#.", "....#", "#...#", ".###." } },
        { '4', new[] { "...#.", "..##.", ".#.#.", "#..#.", "#####", "...#.", "...#." } },
        { '5', new[] { "#####", "#....", "####.", "....#", "....#", "#...#", ".###." } },
        { '6', new[] { "..#..", ".#...", "#....", "####.", "#...#", "#...#", ".###." } },
        { '7', new[] { "#####", "....#", "...#.", "..#..", "..#..", "..#..", "..#.." } },
        { '8', new[] { ".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###." } },
        { '9', new[] { ".###.", "#...#", "#...#", ".####", "....#", "...#.", "..#.." } },
        { 'S', new[] { ".####", "#....", "#....", ".###.", "....#", "....#", "####." } },
        { 'R', new[] { "####.", "#...#", "#...#", "####.", "#.#..", "#..#.", "#...#" } },
        { '%', new[] { "##..#", "##.#.", "...#.", "..#..", ".#...", ".#.##", "#..##" } },
        { '-', new[] { ".....", ".....", ".....", "#####", ".....", ".....", "....." } },
        { ' ', new[] { ".....", ".....", ".....", ".....", ".....", ".....", "....." } },
    };

    void Rect(int x, int y, int w, int h, Color c)
    {
        for (int j = 0; j < h; j++)
            for (int i = 0; i < w; i++)
            {
                int px = x + i, py = y + j;
                if (px >= 0 && px < 256 && py >= 0 && py < 160) tex.SetPixel(px, py, c);
            }
    }

    void Text(string s, int x, int yTop, int scale, Color c)
    {
        int cx = x;
        foreach (char ch in s)
        {
            if (!Glyphs.TryGetValue(ch, out var g)) g = Glyphs[' '];
            for (int row = 0; row < 7; row++)
                for (int col = 0; col < 5; col++)
                    if (g[row][col] == '#')
                        Rect(cx + col * scale, yTop - (row + 1) * scale, scale, scale, c);
            cx += 6 * scale;
        }
    }

    public void Draw(int kmh, string gear, float batt01, bool force = false)
    {
        if (!found || tex == null) return;
        int batt = Mathf.RoundToInt(Mathf.Clamp01(batt01) * 100f);
        if (!force && kmh == lastKmh && batt == lastBatt && gear == lastGear) return;
        lastKmh = kmh; lastBatt = batt; lastGear = gear;
        var bg = new Color(0.03f, 0.05f, 0.08f);
        var px = new Color[256 * 160];
        for (int i = 0; i < px.Length; i++) px[i] = bg;
        tex.SetPixels(px);
        var cyan = new Color(0.3f, 0.9f, 1f);
        var amber = new Color(1f, 0.7f, 0.2f);
        string spd = kmh.ToString();
        Text(spd, 128 - spd.Length * 18, 150, 6, Color.white);       // big speed
        Text(gear, 16, 150, 4, amber);                               // gear top-left
        Text(batt + "%", 256 - (batt.ToString().Length + 1) * 18 - 8, 150, 3, cyan);
        // battery bar along the bottom
        Rect(16, 14, 224, 12, new Color(0.15f, 0.2f, 0.25f));
        Rect(16, 14, Mathf.RoundToInt(224f * Mathf.Clamp01(batt01)), 12,
             batt01 > 0.25f ? new Color(0.2f, 0.9f, 0.4f) : new Color(1f, 0.3f, 0.2f));
        tex.Apply(false);
    }
}
