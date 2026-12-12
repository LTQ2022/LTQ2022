using System;
using UnityEngine;

// Defect round 2026-12-11, defect (4) "sky looks fake / flat blue":
// replace the cloudless Skybox/Procedural gradient with a real daytime
// cumulus sky -- Poly Haven kloofendal_48d_partly_cloudy_puresky (CC0,
// Greg Zaal / Jarod Guest; license verified 2026-12-11 at
// polyhaven.com/license; 2k HDR md5 2eba3a4d7eeb23cbfbeca364c97e7980,
// provenance in sky_assets/daytime/bake_daytime_meta.json), offline
// ACES-baked to LDR (sky_assets/daytime/bake_daytime.py, reusing
// sky_assets/bake_sky.py) so the Gamma pipeline never sees HDR texels.
// Supersedes kloppenheim_02_puresky (twilight, cloudless -- frame review
// FAIL: grey-blue flat gradient, no cumulus; backup in sky_assets/daytime/).
// Research: ~/workspace/native_moto/unity_trial/defect_round_research_lights.md S2.
//
// HARD RULES (research S2.3):
//  - Background ONLY. Ambient stays Trilight hand colours, sun intensity
//    stays 1.02 -- switching ambient to Skybox mode would re-clip the
//    near-white map (P0 exposure round). This file never writes
//    RenderSettings.ambient* or sun.intensity.
//  - Fog colour/range sync to the new horizon so far towers melt into
//    the sky instead of pasting onto a flat gradient.
//  - Sky Y-rotation aligns the baked sun disc with the Directional
//    light (Euler 52/-32 => sun azimuth atan2(x,z)=148 deg, elevation
//    52 deg), so shadows point away from the visible sun.
//  - Any missing asset/shader => keep the procedural sky untouched and
//    log SKY_FALLBACK. Never a magenta/black sky on the phone.
//
// ASSET CONTRACT (asset agent delivers into Assets/Resources/Sky/):
//  preferred : Sky/sky_cubemap   (Cubemap asset, Skybox/Cubemap)
//  fallback  : Sky/sky_equirect  (Texture2D 2:1, Skybox/Panoramic)
// Resources/ path = always in the player package. The two Skybox
// shaders are found via Shader.Find at runtime, so BuildAll must add
// "Skybox/Cubemap" + "Skybox/Panoramic" to m_AlwaysIncludedShaders
// (hunk in bench_defect_sky/gamemain_sky.patch) or Shader.Find returns
// null in the player and we fall back to procedural.
//
// Bench calibration without a rebuild:
//   -skyrot <deg>   override sky Y rotation (sign check, see below)
//   -skyexp <f>     override skybox _Exposure
public static class SkySetup
{
    // ---- constants to fill from sky_assets/README (asset agent) ----
    // Azimuth of the baked sun disc IN CUBEMAP SPACE as imported,
    // degrees, atan2(x, z) convention (0 = +Z, +90 = +X). If the README
    // only gives equirect u of the sun centroid, coordinator converts
    // per the import settings stated there and writes the result here.
    // NaN = not yet supplied: rotation 0 + loud log, bench must set it
    // (or pass -skyrot) before the sun-disc acceptance frame counts.
    const float BakedSunAzimuthDeg = 126.7f; // kloofendal_48d: sun u=0.5949; Unity Panoramic mirrored mapping apparent az at _Rotation=0 is 360*u-90=124.2, +2.5 empirical offset transferred from kloppenheim_02 bench calibration (formula 125.5 vs bench 128). With RotationSign=-1: rotation=126.7-148=-21.3
    // Baked sun elevation, degrees. Y-rotation cannot fix elevation;
    // logged against the light's 52 deg. If they differ by >10 deg the
    // choices are (a) asset agent clamps/dims the disc in the bake, or
    // (b) coordinator moves the Directional light (shadow/exposure
    // chain -- NOT done here). Research S2.3.
    const float BakedSunElevationDeg = 48.0f; // kloofendal_48d source sun elevation (measured, lum>20 centroid); only 4 deg from light 52, sunsoft bake compresses disc to glow
    // Fog colour = baked near-horizon sample (README). Placeholder is
    // between the old fog (0.66,0.75,0.86) and the web fog 0xcfe0ee.
    static readonly Color FogColor = new Color(0.618f, 0.630f, 0.682f); // kloofendal_48d baked horizon sample #9DA1AE (mean, elev +0.5..4deg, excl sun sector)
    // Baked image already carries ACES + exposure 0.8 (daytime bake), but a
    // code-created Skybox/Panoramic material in this Gamma pipeline
    // renders ~2.5x the baked texel values at _Exposure=1 (integration
    // bench: zenith clipped to 255 vs baked #6A819D; -skyexp 0.25 gave
    // ~0.62x baked). 0.40 restores the baked values on screen.
    const float SkyExposure = 0.40f;
    // Fog pull-in (research S2.2): was vd*0.55 .. vd*0.97 (440..776 m
    // on the balanced tier = hard-edged towers on flat sky). Now
    // vd*0.30 .. vd*0.90 (balanced 240..720 m; near tier 144..432 m --
    // bench must confirm street level is not fogged out on near tier).
    const float FogStartFrac = 0.30f;
    const float FogEndFrac = 0.90f;
    // Sign of _Rotation vs azimuth difference. CORRECTED 2026-12-11
    // (review finding): the old encoding RotationSign=+1/Baked=168 was
    // sign-flipped -- it only produced the right _Rotation=-20 for that
    // one sun azimuth by back-deriving Baked=148-(-20). Unity Panoramic
    // apparent azimuth = Baked - _Rotation, so rotation must equal
    // Baked - sunAz, i.e. RotationSign=-1 with the TRUE baked azimuth
    // (kloppenheim_02: Baked=128, rotation=128-sunAz=-20, identical
    // result; kloofendal_48d: Baked=126.7, rotation=-21.3). Encoding it
    // this way stays correct if the Directional light ever moves.
    const float RotationSign = -1f;

    static bool installed;      // true once the photo sky is live
    static float rotationDeg;   // applied _Rotation, for the log/report

    public static bool Installed { get { return installed; } }

    // Called once from GameMain.BuildEnvironment() AFTER the procedural
    // sky, Trilight ambient and the sun exist (patch hook 1). Swaps
    // RenderSettings.skybox only; ambient/sun untouched by design.
    public static void Apply(Light sun)
    {
        if (installed) return;
        try
        {
            Material mat = null;
            string source = null;

            var cube = Resources.Load<Cubemap>("Sky/sky_cubemap");
            if (cube != null)
            {
                var sh = Shader.Find("Skybox/Cubemap");
                if (sh == null) { Fallback("Skybox/Cubemap shader missing (AlwaysIncluded?)"); return; }
                mat = new Material(sh);
                mat.SetTexture("_Tex", cube);
                // LDR bake: cancel the code-created material's default
                // HDR decode multiplier (x2), which clipped the whole
                // sky to white at _Exposure=1 (integration bench frame).
                mat.SetVector("_Tex_HDR", new Vector4(1f, 1f, 0f, 0f));
                source = "cubemap Sky/sky_cubemap " + cube.width + "px/face";
            }
            else
            {
                var eq = Resources.Load<Texture2D>("Sky/sky_equirect");
                if (eq == null) { Fallback("no Sky/sky_cubemap or Sky/sky_equirect in Resources"); return; }
                // Custom/SkyPanoramic: seam-safe derivatives (built-in
                // Skybox/Panoramic paints a vertical dashed line at the
                // equirect u=0 meridian, rework2). Same properties and
                // calibrated mapping, so rotation/exposure unchanged.
                var sh = Shader.Find("Custom/SkyPanoramic") ?? Shader.Find("Skybox/Panoramic");
                if (sh == null) { Fallback("SkyPanoramic shader missing (AlwaysIncluded?)"); return; }
                mat = new Material(sh);
                mat.SetTexture("_MainTex", eq);
                mat.SetVector("_MainTex_HDR", new Vector4(1f, 1f, 0f, 0f)); // LDR bake, see cubemap branch
                mat.SetFloat("_Mapping", 1f);       // Latitude Longitude Layout
                mat.SetFloat("_ImageType", 0f);     // 360 Degrees
                source = "equirect Sky/sky_equirect " + eq.width + "x" + eq.height;
            }

            // Sun-disc azimuth alignment. Light Euler(52,-32): sun sits
            // opposite the light travel direction, azimuth 148 deg,
            // elevation 52 deg (derived in header). Compute from the
            // actual light so a future sun move stays aligned.
            float sunAz = 148f, sunEl = 52f;
            if (sun != null)
            {
                Vector3 toSun = -sun.transform.forward;
                sunAz = Mathf.Atan2(toSun.x, toSun.z) * Mathf.Rad2Deg;
                sunEl = Mathf.Asin(Mathf.Clamp(toSun.y, -1f, 1f)) * Mathf.Rad2Deg;
            }
            if (float.IsNaN(BakedSunAzimuthDeg))
            {
                rotationDeg = 0f;
                Debug.LogWarning("SKY_WARN baked sun azimuth not supplied yet (sky_assets/README); " +
                                 "rotation=0, sun disc NOT aligned -- fill BakedSunAzimuthDeg or pass -skyrot");
            }
            else
            {
                rotationDeg = RotationSign * Mathf.DeltaAngle(BakedSunAzimuthDeg, sunAz);
            }

            float exposure = SkyExposure;
            var args = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < args.Length; i++)
            {
                float v;
                if (args[i] == "-skyrot" && float.TryParse(args[i + 1], out v)) rotationDeg = v;
                if (args[i] == "-skyexp" && float.TryParse(args[i + 1], out v)) exposure = v;
            }

            mat.SetColor("_Tint", Color.white);
            mat.SetFloat("_Exposure", exposure);
            mat.SetFloat("_Rotation", rotationDeg);
            RenderSettings.skybox = mat;
            installed = true;

            // Default reflection follows the skybox automatically: car
            // paint/glass picking up cloud reflections is a gain, but
            // bench must frame-check it is not over-bright (research
            // S2.2). Deliberately NOT locked to Custom here -- a null
            // custom cubemap would kill reflections entirely.
            Debug.Log("SKY_OK source=" + source +
                      " rotation=" + rotationDeg.ToString("F1") +
                      " exposure=" + exposure.ToString("F2") +
                      " sunAz=" + sunAz.ToString("F1") + " sunEl=" + sunEl.ToString("F1") +
                      " bakedSunAz=" + (float.IsNaN(BakedSunAzimuthDeg) ? "?" : BakedSunAzimuthDeg.ToString("F1")) +
                      " bakedSunEl=" + (float.IsNaN(BakedSunElevationDeg) ? "?" : BakedSunElevationDeg.ToString("F1")) +
                      " ambientMode=" + RenderSettings.ambientMode + " (untouched)" +
                      " reflMode=" + RenderSettings.defaultReflectionMode);
            if (!float.IsNaN(BakedSunElevationDeg) && Mathf.Abs(BakedSunElevationDeg - sunEl) > 10f)
                Debug.LogWarning("SKY_WARN baked sun elevation " + BakedSunElevationDeg.ToString("F1") +
                                 " vs light " + sunEl.ToString("F1") +
                                 " deg: Y-rotation cannot fix this; dim disc in bake or coordinator moves light");
        }
        catch (Exception e)
        {
            Fallback("exception: " + e.Message);
        }
    }

    // Called from GameMain.ApplyGfx() in place of the old fog block
    // (patch hook 2), every graphics apply, with the tier view distance.
    // If the photo sky never installed, reproduce the OLD fog exactly so
    // a fallback build looks identical to today.
    public static void ApplyFog(float viewDist)
    {
        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        if (installed)
        {
            RenderSettings.fogColor = FogColor;
            RenderSettings.fogStartDistance = viewDist * FogStartFrac;
            RenderSettings.fogEndDistance = viewDist * FogEndFrac;
        }
        else
        {
            RenderSettings.fogColor = new Color(0.66f, 0.75f, 0.86f);
            RenderSettings.fogStartDistance = viewDist * 0.55f;
            RenderSettings.fogEndDistance = viewDist * 0.97f;
        }
    }

    static void Fallback(string why)
    {
        installed = false;
        Debug.LogWarning("SKY_FALLBACK keeping procedural sky: " + why);
    }
}
