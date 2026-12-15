using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

// =====================================================================
// Exhaust vapour + afterfire flames (2026-12-14), built-in ParticleSystem
// only (no VFX Graph), procedural textures / audio (no external assets).
//
// Tail pipes come from the models' own nodes:
//   M4      "Exhaust_Tips*" mesh  -> quad (2 per side, from its bounds)
//   Silvia  "ExhaustTip_*" meshes -> single tip (bounds centre)
//   Wraith / Dawn  boneExhaustL_* / boneExhaustR_* -> dual (rearmost bone
//           of each side)
//   X5 moto  no pipe node (the model is the Yadea EV body) -> estimated
//           right-side low outlet behind the rear axle (user brief)
// with per-car estimates as fallback when a node is missing / implausible.
//
// Vapour (2026-12-14 redo, user rejected the thick plume as fake): a
// warm engine is almost invisible. Only a faint thin white vapour at
// idle/low load (small puffs, alpha <= 0.08, life <= ~1.1 s, torn up
// quickly by airflow); under load at most a very faint wisp, plus a
// faint dark puff on pops. No big grey plume at any speed.
// Flames: EngineSim decides WHEN (transitions only -- lift-off overrun,
// upshift ignition cut, high-rpm downshift; never steady cruising).
// This file draws the 35-150 ms layered tongue per tip (bright
// blue-white core, blue mid, orange outer, ragged noise edge, length
// 0.3-0.8 m scaling with intensity and stretched back by airflow), a
// brief point-light flash on road/bumper and a synthesised bang.
// Settings toggle 排气火焰 (default on): off = no flame particles, no
// flash light, pop sound muted with it (vapour unaffected).
//
// Budget (phone): emitters exist only on the driven vehicle and on the
// last-driven vehicle while it idles within 50 m; max alive particles
// per vehicle: vapour 48 (was 120), flames 40 (was 24 -- three colour
// layers per tip, but only in 35-150 ms bursts). Renderer max screen
// size caps overdraw when the camera sits in the plume.
// =====================================================================
public class VehicleExhaust
{
    public const float ActiveRadius = 50f;
    const int SmokeBudgetPerCar = 48;
    const int FlameBudgetPerCar = 40;

    public Vehicle v;
    public EngineSim eng;
    public Transform holder;
    public readonly List<Transform> tips = new List<Transform>();
    readonly List<ParticleSystem> smoke = new List<ParticleSystem>();
    readonly List<ParticleSystem> flame = new List<ParticleSystem>();
    Light flash;
    float flashT = -1f, flashDur, flashPeak;
    float emberNext;
    public bool emittersOn;
    public bool flameEnabled = true;   // Settings 排气火焰 (GameMain drives this)
    public bool FlashOn { get { return flash != null && flash.enabled; } }
    public string tipSource = "";
    public int popsShown;
    public PopKind lastPop = PopKind.None;
    public float lastPopTime = -10f;

    static Texture2D s_smokeTex, s_flameTex;
    static Material s_smokeMat, s_flameMat;
    static AudioClip[] s_popClips;
    static readonly Regex TipRx = new Regex(@"^(exhaust_?tips?|exhausttip|boneexhaust[lr]_\d+|tailtube|tail_?pipe|exhaust_?pipe_?tip)", RegexOptions.IgnoreCase);

    // ---------------------------------------------------------------
    // construction
    // ---------------------------------------------------------------
    public static VehicleExhaust Build(Vehicle v, int seed)
    {
        if (v == null || v.root == null || v.visual == null) return null;
        EnsureShared();
        var ex = new VehicleExhaust { v = v };
        float wr = v.wheelRR > 0.1f ? v.wheelRR : v.wheelR;
        ex.eng = new EngineSim(EngineSpec.For(v.id, wr), seed);
        // Holder is a sibling of the visual under the root (NOT a child:
        // paint / lamp / texture passes walk every Renderer under the
        // visual and would grab the particle renderers), unit scale, and
        // follows the visual's pose every tick (drift yaw, roll, pitch).
        var hgo = new GameObject("Exhaust_" + v.id);
        ex.holder = hgo.transform;
        ex.holder.SetParent(v.root, false);
        ex.holder.localScale = Vector3.one;
        ex.SyncPose();
        // back direction of the BODY (visual frame without the dyn pose)
        Vector3 back = v.visual.rotation * Quaternion.Inverse(v.visualBaseRot) * (-v.noseLocal);
        back.y = 0f; if (back.sqrMagnitude < 1e-6f) back = -v.root.forward; back.Normalize();
        Vector3 fwd = -back, right = Vector3.Cross(Vector3.up, fwd), org = v.root.position;
        var pts = FindTips(v, org, fwd, right, out ex.tipSource);
        // pipes point back and ~6 deg down (typical tip angle)
        Vector3 outDir = (back + Vector3.down * 0.10f).normalized;
        int n = Mathf.Max(1, pts.Count);
        int smokePer = Mathf.Max(8, SmokeBudgetPerCar / n);
        int flamePer = Mathf.Max(14, FlameBudgetPerCar / n);
        Vector3 centroid = Vector3.zero;
        for (int i = 0; i < pts.Count; i++)
        {
            Vector3 lp = pts[i];
            Vector3 wp = org + right * lp.x + Vector3.up * lp.y + fwd * lp.z;
            centroid += wp;
            var tgo = new GameObject("tip" + i);
            tgo.transform.SetParent(ex.holder, true);
            tgo.transform.position = wp;
            tgo.transform.rotation = Quaternion.LookRotation(outDir, Vector3.up);
            ex.tips.Add(tgo.transform);
            ex.smoke.Add(MakeSmoke(tgo.transform, smokePer));
            ex.flame.Add(MakeFlame(tgo.transform, flamePer));
        }
        centroid /= n;
        var lgo = new GameObject("flash");
        lgo.transform.SetParent(ex.holder, true);
        lgo.transform.position = centroid + back * 0.35f + Vector3.up * 0.05f;
        ex.flash = lgo.AddComponent<Light>();
        ex.flash.type = LightType.Point;
        ex.flash.range = 5.0f;
        ex.flash.color = new Color(1f, 0.62f, 0.30f);
        ex.flash.shadows = LightShadows.None;
        ex.flash.intensity = 0f;
        ex.flash.enabled = false;
        ex.SetEmitters(false);
        Debug.Log($"EXHAUST build {v.id} tips={pts.Count} src={ex.tipSource} gears={(ex.eng.spec.ratios != null ? ex.eng.spec.ratios.Length : 0)} redline={ex.eng.spec.redline}");
        return ex;
    }

    // Tip positions in the car frame (x right, y up from root, z forward).
    static List<Vector3> FindTips(Vehicle v, Vector3 org, Vector3 fwd, Vector3 right, out string src)
    {
        var list = new List<Vector3>();
        float halfLen = v.colSize.z * 0.5f;
        var bones = new List<Transform>();
        var rends = new List<Renderer>();
        foreach (var t in v.visual.GetComponentsInChildren<Transform>(true))
        {
            if (!TipRx.IsMatch(t.name)) continue;
            var r = t.GetComponent<Renderer>();
            if (r != null) rends.Add(r); else bones.Add(t);
        }
        System.Func<Vector3, Vector3> toCar = w => { var d = w - org; return new Vector3(Vector3.Dot(d, right), d.y, Vector3.Dot(d, fwd)); };
        bool plausible(Vector3 c) { return c.z < -halfLen * 0.55f && c.z > -halfLen - 0.4f && c.y > 0.05f && c.y < 1.0f && Mathf.Abs(c.x) < v.colSize.x * 0.6f; }
        if (rends.Count > 0)
        {
            Vector3 mn = new Vector3(1e9f, 1e9f, 1e9f), mx = -mn;
            foreach (var r in rends)
            {
                var b = r.bounds;
                for (int k = 0; k < 8; k++)
                {
                    var c = toCar(new Vector3((k & 1) == 0 ? b.min.x : b.max.x, (k & 2) == 0 ? b.min.y : b.max.y, (k & 4) == 0 ? b.min.z : b.max.z));
                    mn = Vector3.Min(mn, c); mx = Vector3.Max(mx, c);
                }
            }
            // AABB of a rotated mesh overestimates; use the rear face only
            float y = (mn.y + mx.y) * 0.5f, z = mn.z + 0.02f, w = mx.x - mn.x;
            if (v.id == "m4" && w > 0.6f)
            {
                // M4 quad: two ~90 mm tips per side, ~110 mm apart
                list.Add(new Vector3(mn.x + 0.055f, y, z)); list.Add(new Vector3(mn.x + 0.165f, y, z));
                list.Add(new Vector3(mx.x - 0.165f, y, z)); list.Add(new Vector3(mx.x - 0.055f, y, z));
            }
            else if (w > 0.6f) { list.Add(new Vector3(mn.x + 0.06f, y, z)); list.Add(new Vector3(mx.x - 0.06f, y, z)); }
            else list.Add(new Vector3((mn.x + mx.x) * 0.5f, y, z));
            src = "mesh:" + rends.Count;
        }
        else if (bones.Count > 0)
        {
            // rearmost bone per side (L / R by name, else by x sign)
            Transform bl = null, br = null; float zl = 1e9f, zr = 1e9f;
            foreach (var b in bones)
            {
                var c = toCar(b.position);
                string nm = b.name.ToLowerInvariant();
                bool isL = nm.Contains("exhaustl") ? true : nm.Contains("exhaustr") ? false : c.x < 0f;
                if (isL && c.z < zl) { zl = c.z; bl = b; }
                if (!isL && c.z < zr) { zr = c.z; br = b; }
            }
            if (bl != null) list.Add(toCar(bl.position) + new Vector3(0f, 0f, -0.04f));
            if (br != null) list.Add(toCar(br.position) + new Vector3(0f, 0f, -0.04f));
            src = "bones:" + bones.Count;
        }
        else src = "";
        bool ok = list.Count > 0;
        foreach (var c in list) if (!plausible(c)) ok = false;
        if (ok) return list;
        // ---- estimates (real layouts) ----
        list.Clear();
        float rz = -halfLen + 0.10f;
        switch (v.id)
        {
            case "m4": list.Add(new Vector3(-0.56f, 0.33f, rz)); list.Add(new Vector3(-0.45f, 0.33f, rz)); list.Add(new Vector3(0.45f, 0.33f, rz)); list.Add(new Vector3(0.56f, 0.33f, rz)); break;
            case "silvia": list.Add(new Vector3(0.55f, 0.30f, rz)); break;
            case "wraith": case "dawn": list.Add(new Vector3(-0.55f, 0.30f, rz)); list.Add(new Vector3(0.55f, 0.30f, rz)); break;
            default: list.Add(new Vector3(0.17f, 0.42f, -1.00f)); break;   // X5: right-side low outlet behind rear axle
        }
        src = (src == "" ? "estimate" : src + "->estimate(implausible)");
        return list;
    }

    static ParticleSystem MakeSmoke(Transform t, int maxP)
    {
        var go = new GameObject("vapour");
        go.transform.SetParent(t, false);
        var ps = go.AddComponent<ParticleSystem>();
        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        var m = ps.main;
        m.loop = true; m.playOnAwake = false;
        m.duration = 5f;
        m.maxParticles = maxP;
        m.simulationSpace = ParticleSystemSimulationSpace.World;
        m.scalingMode = ParticleSystemScalingMode.Hierarchy;
        m.startLifetime = new ParticleSystem.MinMaxCurve(0.7f, 1.1f);
        m.startSpeed = new ParticleSystem.MinMaxCurve(0.7f, 1.1f);
        m.startSize = new ParticleSystem.MinMaxCurve(0.18f, 0.26f);
        m.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
        m.startColor = new Color(0.96f, 0.96f, 0.96f, 0.05f);
        m.gravityModifier = -0.025f;                      // hot gas rises a little
        var em = ps.emission; em.rateOverTime = 3f;
        var sh = ps.shape;
        sh.shapeType = ParticleSystemShapeType.Cone;
        sh.angle = 7f; sh.radius = 0.035f;
        var inh = ps.inheritVelocity; inh.enabled = true; inh.mode = ParticleSystemInheritVelocityMode.Initial; inh.curveMultiplier = 0.12f;
        var lim = ps.limitVelocityOverLifetime; lim.enabled = true; lim.limit = 0.3f; lim.dampen = 0.08f;   // air drag
        var sol = ps.sizeOverLifetime; sol.enabled = true;
        sol.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(new Keyframe(0f, 0.14f), new Keyframe(0.25f, 0.5f), new Keyframe(1f, 1f)));
        var col = ps.colorOverLifetime; col.enabled = true;
        var g = new Gradient();
        g.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                  new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.08f), new GradientAlphaKey(0.55f, 0.45f), new GradientAlphaKey(0f, 1f) });
        col.color = g;
        var rol = ps.rotationOverLifetime; rol.enabled = true; rol.z = new ParticleSystem.MinMaxCurve(-0.5f, 0.5f);
        var nz = ps.noise; nz.enabled = true; nz.quality = ParticleSystemNoiseQuality.Low; nz.octaveCount = 1;
        nz.strength = 0.35f; nz.frequency = 0.7f; nz.scrollSpeed = 0.35f; nz.damping = true;
        var ts = ps.textureSheetAnimation; ts.enabled = true; ts.numTilesX = 2; ts.numTilesY = 2;
        ts.animation = ParticleSystemAnimationType.WholeSheet;
        ts.frameOverTime = new ParticleSystem.MinMaxCurve(0f);
        ts.startFrame = new ParticleSystem.MinMaxCurve(0f, 3.99f);
        ts.cycleCount = 1;
        var r = go.GetComponent<ParticleSystemRenderer>();
        r.sharedMaterial = s_smokeMat;
        r.renderMode = ParticleSystemRenderMode.Billboard;
        r.sortMode = ParticleSystemSortMode.OldestInFront;
        r.maxParticleSize = 0.14f;
        r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        r.receiveShadows = false;
        return ps;
    }

    static ParticleSystem MakeFlame(Transform t, int maxP)
    {
        var go = new GameObject("afterfire");
        go.transform.SetParent(t, false);
        var ps = go.AddComponent<ParticleSystem>();
        ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
        var m = ps.main;
        m.loop = false; m.playOnAwake = false;
        m.maxParticles = maxP;
        m.simulationSpace = ParticleSystemSimulationSpace.Local;   // tongue stays on the pipe
        m.scalingMode = ParticleSystemScalingMode.Hierarchy;
        m.startLifetime = 0.08f; m.startSpeed = 8f; m.startSize = 0.12f;
        m.startColor = Color.white;
        var em = ps.emission; em.enabled = false;                    // Emit() only
        var sh = ps.shape; sh.shapeType = ParticleSystemShapeType.Cone; sh.angle = 4f; sh.radius = 0.02f;
        var sol = ps.sizeOverLifetime; sol.enabled = true;
        sol.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(new Keyframe(0f, 0.55f), new Keyframe(0.3f, 1f), new Keyframe(1f, 0.35f)));
        var col = ps.colorOverLifetime; col.enabled = true;
        var g = new Gradient();
        // Layer colour (EmitParams.startColor: blue-white core / blue mid /
        // orange outer) dominates; the lifetime gradient only warms and
        // fades the tail so the tongue reads hot at the tip, ragged at
        // the end.
        g.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 0.35f),
                          new GradientColorKey(new Color(1f, 0.85f, 0.65f), 0.7f), new GradientColorKey(new Color(1f, 0.55f, 0.30f), 1f) },
                  new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(1f, 0.4f), new GradientAlphaKey(0f, 1f) });
        col.color = g;
        var nz = ps.noise; nz.enabled = true; nz.quality = ParticleSystemNoiseQuality.Low; nz.octaveCount = 1;
        nz.strength = 0.55f; nz.frequency = 2.2f; nz.scrollSpeed = 2.5f; nz.damping = true;
        var r = go.GetComponent<ParticleSystemRenderer>();
        r.sharedMaterial = s_flameMat;
        r.renderMode = ParticleSystemRenderMode.Stretch;
        r.lengthScale = 1.6f; r.velocityScale = 0.035f;
        r.sortMode = ParticleSystemSortMode.None;
        r.maxParticleSize = 0.3f;
        r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        r.receiveShadows = false;
        return ps;
    }

    // ---------------------------------------------------------------
    // per frame
    // ---------------------------------------------------------------
    void SyncPose()
    {
        if (holder == null || v == null || v.visual == null) return;
        holder.SetPositionAndRotation(v.visual.position, v.visual.rotation);
    }

    public void SetEmitters(bool on)
    {
        if (on == emittersOn && holder != null && holder.gameObject.activeSelf == on) return;
        emittersOn = on;
        if (holder != null) holder.gameObject.SetActive(on);
        foreach (var ps in smoke) { if (ps == null) continue; if (on) ps.Play(true); else ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear); }
        if (!on && flash != null) { flash.enabled = false; flashT = -1f; }
    }

    /// speed m/s signed; thr/brk 0..1; running = engine on.
    public PopKind Tick(float dt, float speed, float thr, float brk, bool superG, bool running, AudioSource popSrc, float popVol)
    {
        if (!running) { SetEmitters(false); return PopKind.None; }
        SetEmitters(true);
        SyncPose();
        var kind = eng.Tick(dt, speed, thr, brk, superG, out float inten, out float dur);
        float vAbs = Mathf.Abs(speed);
        float rpm01 = Mathf.Clamp01(eng.rpm / eng.spec.redline);
        float ld = Mathf.Clamp01(eng.load);
        // ---- vapour: faint thin white wisps only (warm engine ~invisible) ----
        float n = Mathf.Max(1, smoke.Count);
        float perTipNorm = 1f / Mathf.Sqrt(n);
        float rate = (3f + 6f * ld * (0.3f + 0.7f * rpm01)) * perTipNorm;
        float v01 = Mathf.Clamp01(vAbs / 30f);
        float life = Mathf.Lerp(1.1f, 0.45f, v01) * Mathf.Lerp(1f, 1.1f, ld);    // airflow tears it up sooner
        float alpha = Mathf.Lerp(0.05f, 0.08f, ld * (0.5f + 0.5f * rpm01)) * Mathf.Lerp(1f, 0.6f, v01);
        float grey = Mathf.Lerp(0.96f, 0.88f, ld * rpm01);                          // near-white vapour, barely greyer under load
        float size = Mathf.Lerp(0.22f, 0.38f, ld) * Mathf.Lerp(1f, 1.15f, v01);
        float exitV = Mathf.Lerp(0.8f, 2.8f, ld * rpm01 + 0.25f * rpm01);
        for (int i = 0; i < smoke.Count; i++)
        {
            var ps = smoke[i]; if (ps == null) continue;
            var m = ps.main;
            m.startLifetime = new ParticleSystem.MinMaxCurve(life * 0.8f, life * 1.15f);
            m.startSpeed = new ParticleSystem.MinMaxCurve(exitV * 0.8f, exitV * 1.2f);
            m.startSize = new ParticleSystem.MinMaxCurve(size * 0.8f, size * 1.1f);
            m.startColor = new Color(grey, grey, grey * 0.98f, alpha);
            var em = ps.emission; em.rateOverTime = rate;
        }
        // ---- sustained WOT: faint dull-red glow inside the tip (no flame) ----
        if (flameEnabled && eng.heat > 0.05f)
        {
            emberNext -= dt;
            if (emberNext <= 0f)
            {
                emberNext = Random.Range(0.35f, 0.9f);
                for (int i = 0; i < flame.Count; i++) EmitEmber(flame[i], eng.heat);
            }
        }
        // ---- afterfire ----
        if (kind != PopKind.None) ShowPop(kind, inten, dur, vAbs, popSrc, popVol);
        if (flash != null && flashT >= 0f)
        {
            flashT += dt;
            float k = flashT / Mathf.Max(0.02f, flashDur);
            if (k >= 1f) { flash.enabled = false; flashT = -1f; }
            else { flash.enabled = true; flash.intensity = flashPeak * (1f - k) * (1f - k); }
        }
        return kind;
    }

    public void ShowPop(PopKind kind, float inten, float dur, float vAbs, AudioSource popSrc, float popVol)
    {
        popsShown++; lastPop = kind; lastPopTime = Time.time;
        if (!flameEnabled) return;   // 排气火焰 off: no flame, no flash, no pop sound
        float v01 = Mathf.Clamp01(vAbs / 60f);
        // tongue length: 0.3-0.8 m at rest, stretched back by airflow at speed
        float len = Mathf.Min(1.5f, (0.30f + 0.50f * inten) * (1f + 0.9f * v01));
        float spd = len / Mathf.Max(0.035f, dur);
        // Layered tongue per tip: blue-white core / blue mid / orange
        // outer (real afterfire burns blue at the pipe, orange at the
        // ragged tail). Multi-tip cars fire slightly unevenly.
        var layerCol = new[] { new Color(1.25f, 1.45f, 1.9f), new Color(0.35f, 0.65f, 1.6f), new Color(1.7f, 0.75f, 0.18f) };
        var layerSize = new[] { 0.075f, 0.13f, 0.20f };
        var layerCnt = new[] { 2, 3, 3 };
        for (int i = 0; i < flame.Count; i++)
        {
            var ps = flame[i]; if (ps == null) continue;
            float ti = inten * Random.Range(0.75f, 1.05f);
            for (int layer = 0; layer < 3; layer++)
            {
                int cnt = layerCnt[layer] + Mathf.RoundToInt(2f * ti);
                for (int c = 0; c < cnt; c++)
                {
                    var ep = new ParticleSystem.EmitParams();
                    float f = (c + 1f) / cnt;
                    float spread = layer == 0 ? 0.05f : layer == 1 ? 0.12f : 0.22f;
                    ep.velocity = new Vector3(Random.Range(-spread, spread), Random.Range(-spread * 0.7f, spread), 1f)
                                  * (spd * Mathf.Lerp(0.5f, 1.05f, f) * (layer == 2 ? 0.85f : 1f));
                    ep.startLifetime = dur * Random.Range(0.8f, 1.15f);
                    ep.startSize = layerSize[layer] * Mathf.Lerp(0.8f, 1.25f, ti) * Mathf.Lerp(1.15f, 0.65f, f);
                    ep.startColor = layerCol[layer];
                    ep.applyShapeToPosition = true;
                    ps.Emit(ep, 1);
                }
            }
            // unburnt-fuel wisp: faint, small, short-lived (not a plume)
            if (i < smoke.Count && smoke[i] != null)
            {
                var sp = new ParticleSystem.EmitParams();
                sp.startColor = new Color(0.55f, 0.54f, 0.53f, 0.10f * inten);
                sp.startSize = 0.22f + 0.18f * inten;
                sp.startLifetime = 0.55f;
                sp.applyShapeToPosition = true;
                smoke[i].Emit(sp, 1);
            }
        }
        if (flash != null)
        {
            flashPeak = 3.0f + 4.5f * inten;
            flashDur = dur + 0.04f;
            flashT = 0f;
            flash.enabled = true; flash.intensity = flashPeak;
        }
        if (popSrc != null && popVol > 0f && s_popClips != null)
        {
            var clip = s_popClips[Random.Range(0, s_popClips.Length)];
            popSrc.pitch = Random.Range(0.88f, 1.12f) * (kind == PopKind.Upshift ? 1.08f : 1f);
            popSrc.PlayOneShot(clip, popVol * Mathf.Lerp(0.45f, 1f, inten));
        }
    }

    static void EmitEmber(ParticleSystem ps, float heat)
    {
        if (ps == null) return;
        var ep = new ParticleSystem.EmitParams();
        ep.velocity = new Vector3(0f, 0f, 0.15f);
        ep.startLifetime = 0.28f;
        ep.startSize = 0.06f;
        ep.startColor = new Color(0.55f, 0.10f, 0.03f, 0.35f * heat);   // dull red, faint
        ep.applyShapeToPosition = false;
        ps.Emit(ep, 1);
    }

    public int AliveSmoke() { int s = 0; foreach (var p in smoke) if (p != null) s += p.particleCount; return s; }
    public int AliveFlame() { int s = 0; foreach (var p in flame) if (p != null) s += p.particleCount; return s; }
    public int SmokeEmitterCount() { return smoke.Count; }

    public void Destroy()
    {
        if (holder != null) Object.Destroy(holder.gameObject);
        holder = null;
    }

    // ---------------------------------------------------------------
    // shared procedural resources
    // ---------------------------------------------------------------
    static void EnsureShared()
    {
        if (s_smokeMat != null && s_flameMat != null) return;
        s_smokeTex = SmokeTexture(128);
        s_flameTex = FlameTexture(64);
        var shS = Shader.Find("Custom/ExhaustSmoke");
        if (shS == null) shS = Shader.Find("Legacy Shaders/Particles/Alpha Blended");
        if (shS == null) shS = Shader.Find("Sprites/Default");
        var shF = Shader.Find("Custom/ExhaustFlame");
        if (shF == null) shF = Shader.Find("Legacy Shaders/Particles/Additive");
        if (shF == null) shF = Shader.Find("Sprites/Default");
        s_smokeMat = new Material(shS) { name = "ExhaustVapour", mainTexture = s_smokeTex };
        s_flameMat = new Material(shF) { name = "ExhaustFlame", mainTexture = s_flameTex };
        s_popClips = new[] { PopClip(11, 1f), PopClip(23, 0.85f), PopClip(37, 1.15f) };
        Debug.Log($"EXHAUST shared smokeShader={shS?.name} flameShader={shF?.name}");
    }

    // value noise fBm (tileable lattice), deterministic
    static float Hash(int x, int y, int seed)
    {
        unchecked
        {
            int h = x * 374761393 + y * 668265263 + seed * 1442695041;
            h = (h ^ (h >> 13)) * 1274126177;
            return ((h ^ (h >> 16)) & 0xFFFF) / 65535f;
        }
    }
    static float VNoise(float x, float y, int period, int seed)
    {
        int x0 = Mathf.FloorToInt(x), y0 = Mathf.FloorToInt(y);
        float fx = x - x0, fy = y - y0;
        fx = fx * fx * (3f - 2f * fx); fy = fy * fy * (3f - 2f * fy);
        int xa = ((x0 % period) + period) % period, xb = (xa + 1) % period;
        int ya = ((y0 % period) + period) % period, yb = (ya + 1) % period;
        float a = Hash(xa, ya, seed), b = Hash(xb, ya, seed), c = Hash(xa, yb, seed), d = Hash(xb, yb, seed);
        return Mathf.Lerp(Mathf.Lerp(a, b, fx), Mathf.Lerp(c, d, fx), fy);
    }
    static float Fbm(float x, float y, int seed)
    {
        float s = 0f, amp = 0.5f, f = 1f; 
        for (int o = 0; o < 4; o++) { s += amp * VNoise(x * f, y * f, 64, seed + o * 17); f *= 2f; amp *= 0.5f; }
        return s / 0.9375f;
    }

    // 2x2 sheet of soft billowy puffs: radial falloff eroded by fBm
    public static Texture2D SmokeTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, true) { name = "ExhaustPuffs", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var px = new Color32[size * size];
        int half = size / 2;
        for (int cell = 0; cell < 4; cell++)
        {
            int ox = (cell & 1) * half, oy = (cell >> 1) * half;
            for (int y = 0; y < half; y++)
                for (int x = 0; x < half; x++)
                {
                    float u = (x + 0.5f) / half * 2f - 1f, v = (y + 0.5f) / half * 2f - 1f;
                    float r = Mathf.Sqrt(u * u + v * v);
                    float n = Fbm(u * 2.2f + cell * 7.3f, v * 2.2f + cell * 3.1f, 101 + cell);
                    float fall = Mathf.Clamp01(1f - r);
                    fall = fall * fall * (3f - 2f * fall);
                    float a = Mathf.Clamp01(fall * (0.35f + 0.95f * n) - 0.08f);
                    a = Mathf.Pow(a, 1.25f);
                    float shade = 0.80f + 0.20f * n;   // subtle internal light variation
                    byte c = (byte)(255f * shade);
                    px[(oy + y) * size + ox + x] = new Color32(c, c, c, (byte)(255f * a));
                }
        }
        tex.SetPixels32(px);
        tex.Apply(true, true);
        return tex;
    }

    // soft flame blob: hot core, ragged noisy rim
    public static Texture2D FlameTexture(int size)
    {
        var tex = new Texture2D(size, size, TextureFormat.RGBA32, true) { name = "ExhaustFlame", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
        var px = new Color32[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float u = (x + 0.5f) / size * 2f - 1f, v = (y + 0.5f) / size * 2f - 1f;
                float r = Mathf.Sqrt(u * u * 1.6f + v * v);
                float n = Fbm(u * 3.5f + 5f, v * 3.5f + 9f, 211);
                float a = Mathf.Clamp01(1f - r * (0.72f + 0.68f * n));   // ragged turbulent rim
                a = a * a * (3f - 2f * a);
                float core = Mathf.Clamp01(1f - r * 2.2f);
                byte c = (byte)(255f * Mathf.Clamp01(0.75f + 0.25f * core));
                px[y * size + x] = new Color32(c, c, c, (byte)(255f * a));
            }
        tex.SetPixels32(px);
        tex.Apply(true, true);
        return tex;
    }

    // synthesised afterfire bang: sharp broadband crack + low thump + a
    // few crackles, ~180 ms (22.05 kHz mono)
    public static AudioClip PopClip(int seed, float tone)
    {
        int rate = 22050, n = (int)(rate * 0.18f);
        var d = new float[n];
        var rnd = new System.Random(seed);
        float lp = 0f, peak = 1e-4f;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)rate;
            float white = (float)(rnd.NextDouble() * 2.0 - 1.0);
            lp += (white - lp) * 0.55f;                                   // darken the crack a bit
            float crack = lp * Mathf.Exp(-t / 0.012f) * (t < 0.0015f ? t / 0.0015f : 1f);
            float f = (95f - 40f * Mathf.Clamp01(t / 0.08f)) * tone;
            float thump = Mathf.Sin(2f * Mathf.PI * f * t) * Mathf.Exp(-t / 0.045f) * 0.9f;
            float body = lp * Mathf.Exp(-t / 0.05f) * 0.25f;
            d[i] = crack * 1.2f + thump + body;
        }
        // crackles: 2-4 tiny secondary detonations in the first 90 ms
        int cr = 2 + rnd.Next(3);
        for (int k = 0; k < cr; k++)
        {
            int at = (int)(rate * (0.02f + 0.07f * (float)rnd.NextDouble()));
            float g = 0.25f + 0.35f * (float)rnd.NextDouble();
            for (int j = 0; j < 160 && at + j < n; j++)
                d[at + j] += (float)(rnd.NextDouble() * 2.0 - 1.0) * g * Mathf.Exp(-j / 30f);
        }
        for (int i = 0; i < n; i++) peak = Mathf.Max(peak, Mathf.Abs(d[i]));
        for (int i = 0; i < n; i++) d[i] = d[i] / peak * 0.92f;
        var clip = AudioClip.Create("afterfire_" + seed, n, 1, rate, false);
        clip.SetData(d, 0);
        return clip;
    }
}
