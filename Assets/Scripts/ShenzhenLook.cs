using UnityEngine;
using UnityEngine.Rendering;

// =====================================================================
// 深城 (Shenzhen map) render settings, batch 2 (realistic look).
//
// Only active while the shenzhen map is loaded; every setting it touches
// is restored when another map is activated (Exit). It does NOT change the
// colour space (project stays Gamma; the filmic curve lives inside the SZ
// shaders), the sky (Poly Haven kloofendal via SkySetup) or the sun.
//
//   * one realtime reflection probe, 128 px, culling mask 0 (sky only),
//     rendered once on load: curtain walls / wet-ish ground reflect the
//     photo sky instead of the flat ambient cube
//   * far clip ~1600 m (the map is ~2.1 x 1.8 km; skyline boxes beyond)
//   * linear fog closing just before the far clip (no hard cut-off line)
//   * sun shadow strength 0.8 (sky fill lightens shadows)
//   * mobile-friendly shadows: on phones cap the shadow distance at 120 m
//     (cascade count / resolution follow the graphics preset)
//
// Hooks (GameMain): ActivateWorld -> Enter after the city is built (Exit
// for any other map), ApplyGfx -> Apply after SkySetup.ApplyFog.
// Apply snapshots each value it overrides only when the value differs from
// what it set last time, so a re-apply after ApplyGfx records the preset's
// fresh values and Exit restores exactly those.
// =====================================================================
public static class ShenzhenLook
{
    public const float FarClip = 1600f;
    public const float FogStartFrac = 0.30f;
    public const float FogEndFrac = 0.985f;
    public const float ShadowStrength = 0.8f;
    const float MobileShadowDist = 120f;

    // ---- player look options (设置 > 画面 > 光照, saved by GameMain) ----
    // Bright: 0 暗 1 标准 2 亮 3 很亮  -> shader exposure offset
    // Fill  : 0 关 1 低 2 中 3 高      -> ambient (sky/equator) multiplier;
    //         lifts the faces of towers turned away from the sun, which
    //         were lit by ambient alone and read near-black
    // Tone  : 0 写实 1 电影 2 原始     -> SZTonemap branch
    public static int Bright = 1, Fill = 2, Tone = 0;
    public static readonly string[] BrightNames = { "暗", "标准", "亮", "很亮" };
    public static readonly string[] FillNames = { "关", "低", "中", "高" };
    public static readonly string[] ToneNames = { "写实", "电影", "原始" };
    static readonly float[] BrightOfs = { -0.15f, 0f, 0.2f, 0.45f };
    static readonly float[] FillMul = { 1.0f, 1.25f, 1.5f, 1.8f };
    static bool s_ambSnap;
    static Color s_ambSky, s_ambEq, s_ambGround;

    // Pushes the shader globals (always, so the SZ shaders are right even
    // before Enter) and, while active, the ambient fill.
    public static void ApplyLookOptions()
    {
        Bright = Mathf.Clamp(Bright, 0, 3); Fill = Mathf.Clamp(Fill, 0, 3); Tone = Mathf.Clamp(Tone, 0, 2);
        Shader.SetGlobalFloat("_SZBrightOfs", BrightOfs[Bright]);
        Shader.SetGlobalFloat("_SZTone", Tone);
        if (!s_active) return;
        if (!s_ambSnap)
        {
            s_ambSnap = true;
            s_ambSky = RenderSettings.ambientSkyColor;
            s_ambEq = RenderSettings.ambientEquatorColor;
            s_ambGround = RenderSettings.ambientGroundColor;
        }
        float m = FillMul[Fill];
        RenderSettings.ambientSkyColor = s_ambSky * m;
        RenderSettings.ambientEquatorColor = s_ambEq * (1f + (m - 1f) * 1.15f);   // facades face the equator term
        RenderSettings.ambientGroundColor = s_ambGround * (1f + (m - 1f) * 0.6f);
        DynamicGI.UpdateEnvironment();
    }

    static void RestoreAmbient()
    {
        if (!s_ambSnap) return;
        RenderSettings.ambientSkyColor = s_ambSky;
        RenderSettings.ambientEquatorColor = s_ambEq;
        RenderSettings.ambientGroundColor = s_ambGround;
        s_ambSnap = false;
        DynamicGI.UpdateEnvironment();
    }

    static bool s_active;
    static ReflectionProbe s_probe;

    // snapshot of the values in force before we overrode them
    struct Snap
    {
        public bool has;
        public float far;
        public bool fog; public FogMode fogMode; public float fogStart, fogEnd;
        public float shadowStrength;
        public float shadowDistance; public int shadowCascades; public int shadowRes;
        public DefaultReflectionMode reflMode; public int reflRes;
    }
    static Snap s_snap;
    // what we set last time (to tell our own values from a preset re-apply)
    static float s_setFar = -1f, s_setFogStart = -1f, s_setFogEnd = -1f, s_setStrength = -1f, s_setShadowDist = -1f;
    static int s_setCascades = -1, s_setShadowRes = -2;

    public static bool Active { get { return s_active; } }

    public static void Enter(Transform worldRoot, Camera cam, Light sun)
    {
        s_active = true;
        if (s_probe == null && worldRoot != null)
        {
            var go = new GameObject("SZ_ReflectionProbe");
            go.transform.SetParent(worldRoot, false);
            go.transform.position = new Vector3(0f, 60f, 0f);
            var p = go.AddComponent<ReflectionProbe>();
            p.mode = ReflectionProbeMode.Realtime;
            p.refreshMode = ReflectionProbeRefreshMode.ViaScripting;
            p.timeSlicingMode = ReflectionProbeTimeSlicingMode.NoTimeSlicing;
            p.resolution = 128;
            p.cullingMask = 0;                       // sky only: no city geometry in the cubemap
            p.clearFlags = ReflectionProbeClearFlags.Skybox;
            p.size = new Vector3(6000f, 2000f, 6000f);
            p.boxProjection = false;
            p.hdr = false;
            p.shadowDistance = 0f;
            p.importance = 1;
            p.nearClipPlane = 0.3f;
            p.farClipPlane = 100f;
            s_probe = p;
        }
        Apply(cam, sun);
        ApplyLookOptions();
        if (s_probe != null) s_probe.RenderProbe();
        Debug.Log("SHENZHEN_LOOK enter far=" + FarClip + " probe=" + (s_probe != null));
    }

    public static void Apply(Camera cam, Light sun)
    {
        if (!s_active) return;
        if (!s_snap.has)
        {
            s_snap.has = true;
            s_snap.fog = RenderSettings.fog; s_snap.fogMode = RenderSettings.fogMode;
            s_snap.reflMode = RenderSettings.defaultReflectionMode; s_snap.reflRes = RenderSettings.defaultReflectionResolution;
        }
        if (cam != null)
        {
            if (cam.farClipPlane != s_setFar) s_snap.far = cam.farClipPlane;
            cam.farClipPlane = s_setFar = FarClip;
        }
        if (RenderSettings.fogStartDistance != s_setFogStart) s_snap.fogStart = RenderSettings.fogStartDistance;
        if (RenderSettings.fogEndDistance != s_setFogEnd) s_snap.fogEnd = RenderSettings.fogEndDistance;
        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogStartDistance = s_setFogStart = FarClip * FogStartFrac;
        RenderSettings.fogEndDistance = s_setFogEnd = FarClip * FogEndFrac;
        if (sun != null)
        {
            if (sun.shadowStrength != s_setStrength) s_snap.shadowStrength = sun.shadowStrength;
            sun.shadowStrength = s_setStrength = ShadowStrength;
        }
        if (QualitySettings.shadowDistance != s_setShadowDist) s_snap.shadowDistance = QualitySettings.shadowDistance;
        if (QualitySettings.shadowCascades != s_setCascades) s_snap.shadowCascades = QualitySettings.shadowCascades;
        if ((int)QualitySettings.shadowResolution != s_setShadowRes) s_snap.shadowRes = (int)QualitySettings.shadowResolution;
        if (Application.isMobilePlatform)
        {
            // distance cap only: the old 2-cascade / High-res clamp made the
            // 高·软 preset (4 cascades, 4096 atlas) silently drop to a
            // 2-cascade map on 深城 = blocky car shadows. Cascade splits are
            // fractions, so the near cascade only gets tighter here.
            QualitySettings.shadowDistance = Mathf.Min(s_snap.shadowDistance, MobileShadowDist);
        }
        s_setShadowDist = QualitySettings.shadowDistance;
        s_setCascades = QualitySettings.shadowCascades;
        s_setShadowRes = (int)QualitySettings.shadowResolution;
    }

    public static void Exit(Camera cam, Light sun)
    {
        if (!s_active) return;
        s_active = false;
        if (s_snap.has)
        {
            if (cam != null) cam.farClipPlane = s_snap.far;
            RenderSettings.fog = s_snap.fog;
            RenderSettings.fogMode = s_snap.fogMode;
            RenderSettings.fogStartDistance = s_snap.fogStart;
            RenderSettings.fogEndDistance = s_snap.fogEnd;
            RenderSettings.defaultReflectionMode = s_snap.reflMode;
            RenderSettings.defaultReflectionResolution = s_snap.reflRes;
            if (sun != null) sun.shadowStrength = s_snap.shadowStrength;
            QualitySettings.shadowDistance = s_snap.shadowDistance;
            QualitySettings.shadowCascades = s_snap.shadowCascades;
            QualitySettings.shadowResolution = (ShadowResolution)s_snap.shadowRes;
        }
        RestoreAmbient();
        s_snap = new Snap();
        s_setFar = s_setFogStart = s_setFogEnd = s_setStrength = s_setShadowDist = -1f;
        s_setCascades = -1; s_setShadowRes = -2;
        if (s_probe != null) Object.Destroy(s_probe.gameObject);
        s_probe = null;
        Debug.Log("SHENZHEN_LOOK exit (settings restored)");
    }
}
