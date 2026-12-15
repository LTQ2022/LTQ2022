using System.Collections.Generic;
using UnityEngine;

// =====================================================================
// 车灯 CarLamps (ai2-traffic) -- lights for every CarLibrary car.
// The lamp lenses of each model (found offline by name/colour/position and
// split left/right) light up like the real thing:
//   head:   daytime running glow always; low beam at night (+ two real
//           spot lights on the cars close to the camera, max 6 cars)
//   tail:   dim red at night; brake = bright red whenever the car brakes
//   indicator: amber, 1.5 Hz (85 flashes/min, ECE R48), per side
//   reverse: white while reversing
// Set Brake / Indicator / Reverse / Hazard from the driver (traffic AI or the
// player). Night is automatic (sun below the horizon) unless NightOverride is set.
// =====================================================================
public class CarLamps : MonoBehaviour
{
    public bool Brake, Reverse, Hazard;
    public int Indicator;                       // -1 left, 0 off, +1 right
    public static int NightOverride = -1;       // -1 auto, 0 day, 1 night
    public static int RealLightBudget = 6;

    static readonly Dictionary<long, Material> cache = new Dictionary<long, Material>();
    static int realLightsUsed;
    CarInfo info;
    Light[] spots;
    bool realLights;
    int lastKey = int.MinValue;

    static readonly Color DRL = new Color(0.9f, 0.92f, 1f) * 0.5f;
    static readonly Color LowBeam = new Color(1f, 0.97f, 0.9f) * 2.2f;
    static readonly Color TailOn = new Color(0.9f, 0.02f, 0.02f) * 0.7f;
    static readonly Color BrakeOn = new Color(1f, 0.03f, 0.02f) * 2.6f;
    static readonly Color Amber = new Color(1f, 0.45f, 0.02f) * 2.6f;
    static readonly Color ReverseOn = new Color(1f, 1f, 1f) * 1.6f;

    public static bool IsNight
    {
        get
        {
            if (NightOverride >= 0) return NightOverride == 1;
            var sun = RenderSettings.sun;
            return sun != null && (sun.transform.forward.y > -0.08f || sun.intensity < 0.15f || !sun.enabled);
        }
    }

    void Awake() { info = GetComponent<CarInfo>(); }

    // ---- fallback lamps for models whose lenses are painted into the body texture ----
    static Dictionary<string, float[]> spotsTxt;
    static Mesh quad;

    void Start()
    {
        if (info == null || info.model == null) return;
        bool[] has = new bool[5];
        foreach (var ls in info.lampSlots) has[ls.zone] = true;
        if (has[1] && has[2] && has[3] && has[4]) return;
        if (spotsTxt == null)
        {
            spotsTxt = new Dictionary<string, float[]>();
            var ta = Resources.Load<TextAsset>("Traffic/lamps");
            if (ta != null)
                foreach (var line in ta.text.Split('\n'))
                {
                    var f = line.Trim().Split(' ');
                    if (f.Length < 7) continue;
                    var v = new float[6];
                    for (int i = 0; i < 6; i++) float.TryParse(f[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v[i]);
                    spotsTxt[f[0]] = v;
                }
        }
        float[] p;
        if (!spotsTxt.TryGetValue(info.id, out p)) return;
        Material baseMat = null;
        for (int i = 0; i < info.model.mats.Length; i++) if (info.model.mats[i] != null) { baseMat = info.model.mats[i]; break; }
        if (baseMat == null) return;
        var lens = new Material(baseMat) { name = "lamp_lens" };
        foreach (var t in new[] { "_MainTex", "_BumpMap", "_MetallicGlossMap", "_EmissionMap", "_OcclusionMap" }) if (lens.HasProperty(t)) lens.SetTexture(t, null);
        lens.color = new Color(0.08f, 0.08f, 0.08f); lens.SetFloat("_Glossiness", 0.9f);
        float hx = p[0], hy = p[1], hz = p[2], tx = p[3], ty = p[4], tz = p[5];
        for (int sd = -1; sd <= 1; sd += 2)
        {
            if (!has[1]) AddLens(lens, 1, sd, new Vector3(sd * hx, hy, hz + 0.012f), true, 0.30f, 0.09f);
            if (!has[2]) AddLens(lens, 2, sd, new Vector3(sd * tx, ty, tz - 0.012f), false, 0.28f, 0.08f);
            if (!has[3]) { AddLens(lens, 3, sd, new Vector3(sd * (hx + 0.14f), hy - 0.02f, hz + 0.008f), true, 0.10f, 0.05f);
                           AddLens(lens, 3, sd, new Vector3(sd * (tx + 0.13f), ty, tz - 0.008f), false, 0.09f, 0.05f); }
            if (!has[4]) AddLens(lens, 4, sd, new Vector3(sd * Mathf.Max(0.2f, tx - 0.2f), ty - 0.09f, tz - 0.012f), false, 0.09f, 0.045f);
        }
        lastKey = int.MinValue;
    }

    void AddLens(Material lens, byte zone, int side, Vector3 pos, bool front, float w, float h)
    {
        if (quad == null)
        {
            quad = new Mesh { name = "lampQuad" };
            quad.vertices = new[] { new Vector3(-0.5f, -0.5f, 0), new Vector3(0.5f, -0.5f, 0), new Vector3(0.5f, 0.5f, 0), new Vector3(-0.5f, 0.5f, 0) };
            quad.normals = new[] { Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward };
            quad.uv = new[] { Vector2.zero, Vector2.right, Vector2.one, Vector2.up };
            quad.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            quad.RecalculateBounds();
        }
        var g = new GameObject("lamp" + zone);
        g.transform.SetParent(transform, false);
        g.transform.localPosition = pos;
        g.transform.localRotation = front ? Quaternion.identity : Quaternion.Euler(0, 180, 0);
        g.transform.localScale = new Vector3(w, h, 1);
        g.AddComponent<MeshFilter>().sharedMesh = quad;
        var mr = g.AddComponent<MeshRenderer>();
        mr.sharedMaterial = lens; mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        info.lampSlots.Add(new CarInfo.LampSlot { r = mr, slot = 0, zone = zone, side = (sbyte)side, src = lens });
    }

    void OnDestroy() { SetRealLights(false); }

    void LateUpdate()
    {
        if (info == null || info.lampSlots.Count == 0) return;
        bool night = IsNight;
        bool blink = (Time.time * 1.5f) % 1f < 0.5f;
        int key = (night ? 1 : 0) | (Brake ? 2 : 0) | (Reverse ? 4 : 0) | ((Hazard || Indicator < 0) && blink ? 8 : 0) | ((Hazard || Indicator > 0) && blink ? 16 : 0);
        if (key == lastKey) return;
        lastKey = key;
        foreach (var ls in info.lampSlots)
        {
            if (ls.r == null) continue;
            Color e = Color.black;
            switch (ls.zone)
            {
                case 1: e = night ? LowBeam : DRL; break;
                case 2: e = Brake ? BrakeOn : night ? TailOn : Color.black; break;
                case 3: e = (ls.side < 0 ? (key & 8) != 0 : (key & 16) != 0) ? Amber : Color.black; break;
                case 4: e = Reverse ? ReverseOn : Color.black; break;
            }
            var mats = ls.r.sharedMaterials;
            if (ls.slot >= mats.Length) continue;
            var want = Lit(ls.src, e);
            if (mats[ls.slot] != want) { mats[ls.slot] = want; ls.r.sharedMaterials = mats; }
        }
        if (spots != null) foreach (var s in spots) if (s != null) s.enabled = night;
    }

    static Material Lit(Material src, Color e)
    {
        if (src == null) return null;
        long key = ((long)src.GetInstanceID() << 32) ^ ((long)(e.r * 40) << 16) ^ ((long)(e.g * 40) << 8) ^ (long)(e.b * 40);
        Material m;
        if (cache.TryGetValue(key, out m) && m != null) return m;
        m = new Material(src) { name = src.name + "_lit" };
        m.EnableKeyword("_EMISSION");
        m.SetColor("_EmissionColor", e);
        m.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
        cache[key] = m;
        return m;
    }

    // two headlight spot lights; TrafficSystem turns them on for the nearest cars only
    public void SetRealLights(bool on)
    {
        if (on == realLights) return;
        if (on && realLightsUsed >= RealLightBudget) return;
        realLights = on;
        realLightsUsed += on ? 1 : -1;
        if (on)
        {
            if (spots == null)
            {
                spots = new Light[2];
                float L = info != null ? info.Length : 4.7f, W = info != null ? info.Width : 1.9f;
                for (int i = 0; i < 2; i++)
                {
                    var g = new GameObject("headlight_spot");
                    g.transform.SetParent(transform, false);
                    g.transform.localPosition = new Vector3((i == 0 ? -0.33f : 0.33f) * W, 0.68f, L * 0.5f - 0.15f);
                    g.transform.localRotation = Quaternion.Euler(6f, 0f, 0f);
                    var l = g.AddComponent<Light>();
                    l.type = LightType.Spot; l.range = 38f; l.spotAngle = 62f; l.intensity = 2.4f;
                    l.color = new Color(1f, 0.96f, 0.88f); l.shadows = LightShadows.None;
                    l.renderMode = LightRenderMode.ForcePixel;
                    spots[i] = l;
                }
            }
            foreach (var s in spots) if (s != null) s.enabled = IsNight;
        }
        else if (spots != null)
        {
            foreach (var s in spots) if (s != null) Destroy(s.gameObject);
            spots = null;
        }
    }
}
