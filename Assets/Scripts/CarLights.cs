using System.Collections.Generic;
using UnityEngine;

// CarLights: the web version's real/group lamp system (play.html
// setupRealLamps / setupGroupLamps, R24-R35) ported to Unity as a
// STANDALONE, parallel system. It does not touch Fleet.cs: Vehicle.SetupHazards
// / ApplyHazards keep working exactly as before, but note that both systems
// clone-and-drive some of the SAME materials (M4 Material_739/776, Silvia
// kouki, Dawn emitter_ch1.003/.007). Whoever writes a material last in the
// frame wins, so the integrator should drive hazard through SetState's
// hazard flag for any vehicle that has a CarLights instance and skip
// ApplyHazards for that vehicle (see CARLIGHTS_SPEC.md).
//
// Usage:
//   var lights = CarLights.Setup(vehicle);          // once, after BuildFleet
//   lights.SetState(drlOn, lowBeamOn, brake, indicator, hazard, Time.time);
//   // every frame; indicator: -1 = left, 0 = none, +1 = right.
//
// Rules carried over from the web build:
//  * Materials are ALWAYS cloned before being modified (shared assets are
//    never polluted).
//  * M4 headlamps: never invent emissive -- only amplify what the model
//    already emits. Blue accent (r<0.1, b>0.9, the angel eye) x1.6 daytime,
//    any other self-emissive x1.3.
//  * Tail run/brake levels: M4 absolute 3.0 / 9.0 (web realLamps tailRun /
//    tailBrake); group cars relative 1.2 / 2.0 against the material's own
//    base emission hue (brake was 3.2, then 2.4; 2.0 from 2026-12-10 round 2
//    -- at 2.4 the Silvia brake still read g/r 0.38: red clips at 255 while
//    the sun's specular glint keeps adding green, so the level drops to
//    give the emission headroom AND the gloss is zeroed while braking).
//  * Sequential sweep (M4 front Material_776 brow + rear Material_739 strip):
//    the strip mesh is split at runtime into |x| tertiles of ITS OWN span
//    (vehicle-visual space), lit centre -> out. Timing is the web driver's
//    (play.html seqTick): segment k lights at k*0.13 s, all stay lit until
//    0.62 s, 0.8 s cycle; REAR groups run at a +0.12 s phase offset (web
//    litR). Plain (non-swept) segments use the web litF/litR windows:
//    phase < 0.45 s, rear offset +0.12 s. Hazard overrides the sweep with
//    a plain both-sides blink on those same windows. Segment amber drive
//    is 0xff9a1f x3.6 (web setSeg default boost).
//  * Refinement round (CAR_REFINEMENT.md): brake is GRADED -- SetState has
//    a float-brake01 overload that lerps tail level and tail PointLight
//    between the run and brake levels (the web build is binary; the bool
//    overload keeps the old behaviour exactly). Group-car tail emission
//    is driven as the web does: emissive hex forced to 0xff1a08, level =
//    emissiveIntensity (1.2 run / 2.0 brake; brake was 3.2, then 2.4, lowered
//    2026-12-10 with the brake albedo darken + specular kill below). Wraith gains its R35/R36
//    front/rear segment carriers (whole cloned glass.005 guide /
//    glass.021 tail lens); Dawn gains its R35/R36 FRONT segments
//    (whole cloned emitter_ch1.003 strip). The web R31 glass.008 shell
//    fix was WRONGLY believed absent from the Unity import -- it IS
//    there (body_skin, full-width band at lamp height) and fix8
//    implements it in ApplyWraithShellFix (glass.008/005/007/009 @0.25
//    transparent). The glass.018 rear-cover split does not exist in the
//    Unity import (skinned lamp meshes, no MeshFilter) -- see the notes
//    on SetupWraithSegments / ApplyWraithShellFix (2026-12-10). moto_ev
//    gains the web generic lamp path (drl_/taillight_/brake_ nodes, day
//    0.85 / 3.6 / 0.68); the current model DOES carry lamp nodes
//    (benchcars31: headMats=4 tailMats=1, brake mats at the bar ends).
//  * Missing nodes/materials/meshes are logged and skipped, never errors.
//    moto_ev has none of the named nodes: Setup logs and returns an inert
//    instance whose SetState is a safe no-op.
public class CarLights
{
    // ---- tuning (the integrator may adjust these fields after Setup;
    // SetState re-reads the spot fields every frame, so a bench sweep can
    // retune live; face levels apply on the next head-mode change) ----
    // Defect round 2026-12-11 (user: beam not on the lamp, both building
    // rows turn white on low AND high, lamp face does not visibly
    // change). Root causes were the buried bounds-centre anchor, the
    // root parent (no body pose), range 80/120 defeating Unity's
    // range-normalised legacy falloff 1/(1+25*(d/range)^2), and a round
    // cone with no cutoff. The fix is anchor + parent + cookie + range
    // together (defect_round_research_lights.md section 1); intensity
    // alone was never the knob. Starting calibration below is derived,
    // to be finalised by the bench sweep in bench_defect_lights/REPORT.md:
    // low 0.35 @ range 22 -> one lamp adds ~0.08 at an 8 m side wall
    // (~8% of the 1.02 sun, visible, no clip); high 0.9 @ range 45 ->
    // both lamps ~0.48 on a wall 15 m ahead vs low's ~0.06 there.
    // Pool round 2026-12-11: frame review proved the daytime ground pool
    // invisible at 0.45/0.9 (chase diff max ~1/255, best-cell mean ~0.4).
    // Grazing NdotL + range falloff + bright day ground mean intensity
    // alone needs ~x10 for a +4/255 mean pool, which would blow the
    // wall hotspot (max 14 -> ~140) and whiten lower facades. So spots
    // rise only moderately (real wall/road illumination, cookie still
    // guards facades) and a ground pool decal (BuildPoolDecal) carries
    // the visible daytime pool shape -- zero facade contribution.
    public float SpotIntensity = 0.70f;       // low-beam SpotLights (cars)
    public float HighSpotIntensity = 1.30f;   // high-beam SpotLights (cars)
    public float MotoSpotIntensity = 0.45f;   // moto low beam (now energised, like the cars)
    public float MotoHighSpotIntensity = 1.30f;
    public float PoolAlphaLow = 0.14f;        // ground pool decal peak alpha, low beam
    public float PoolAlphaHigh = 0.15f;       // ground pool decal peak alpha, high beam
    public float LowRange = 22f;              // range IS the falloff knob in this pipeline
    public float HighRange = 45f;
    public float LowAngle = 40f;              // full cone angle; the cookie shapes the beam
    public float HighAngle = 28f;             // narrower + pitched up + centre hotspot cookie
    public float LowInnerRatio = 0.65f;       // innerSpotAngle = angle * ratio
    public float HighInnerRatio = 0.55f;
    public float HighPitchUpDeg = 1.6f;       // high axis above the low axis (low aims ~0.9 deg down)
    // Lamp-face emission ladder, indexed by head mode 0 off / 1 DRL /
    // 2 low / 3 high. The old drive shared one level for DRL+low and
    // lifted high by only x1.25, and that level already clipped in LDR
    // (group IceBlue*1.3, M4 HDR base *1.6), so the three states were
    // pixel-identical -- the user's "lamp itself does not change". The
    // ladder keeps low BELOW clip in the dominant channel and lets
    // high reach it, so off/DRL/low/high separate in a daytime frame.
    public float FaceDrl = 0.55f;
    public float FaceLow = 0.95f;
    public float FaceHigh = 1.50f;
    public float TailRunIntensity = 0.12f;    // red tail PointLight, running
    public float TailBrakeIntensity = 0.45f;  // red tail PointLight, braking

    // ---- constants from the web spec ----
    public static readonly Color SpotColor = new Color(0.82f, 0.90f, 1.0f);
    public static readonly Color TailRed = new Color(1.0f, 0.102f, 0.102f); // 0xff1a1a
    static readonly Color TailEmissiveRed = new Color(1.0f, 0.06f, 0.02f); // 0xff0f05 (web tail hue 0xff1a08 made purer red 2026-12-10 round 3 -- at the web hue the group-car brake still read g/r 0.30 even with the albedo darken + gloss kill, because the emission's own green (0.102 x 2.0 = 0.20) plus the residual sky reflection kept it amber; the purer hue puts the brake at ~0.21 and the DRL redder too, M4/moto use their own hues and are untouched)
    static readonly Color IceBlue = new Color(0.749f, 0.831f, 1.0f);        // 0xbfd4ff (group-car headlamps)
    static readonly Color MotoDrlColor = new Color(0.875f, 0.910f, 1.0f);   // 0xdfe8ff (web generic DRL hex)
    static readonly Color MotoBrakeRed = new Color(1.0f, 0.125f, 0.031f);   // 0xff2008 (web generic brake hex)
    public static readonly Color Amber = Vehicle.HazAmber;                // 0xff9a1f, same as hazards

    // Flash rate (2026-12-14 真机反馈): 1.5 Hz = 90 flashes/min, the
    // middle of the ECE R6/R48 / GB 4785 band (60-120/min), lit 60 %
    // of the cycle (allowed 30-75 %). The web build ran 1.25 Hz
    // (0.8 s); the sweep timing is scaled by the same 5/6 so the M4
    // sequential look keeps its proportions. Bench lamp times 200.0 /
    // 200.25 / 200.30 still fall inside the lit window front and rear.
    const float SweepInterval = 0.11f;   // segment k lights at k*0.11 s (web 0.13 @0.8 s)
    const float SweepEnd = 0.52f;        // swept segments stay lit until 0.52 s (web 0.62 @0.8 s)
    const float BlinkCycle = 2f / 3f;    // 1.5 Hz: sweep + hazard + plain indicator + chips
    const float HazardLitWindow = 0.40f; // lit window (60 % duty); also the plain-segment window
    const float RearPhaseOffset = 0.06f; // rear runs a touch behind the front (web had +0.12 @0.8 s)
    public static float BlinkPeriod { get { return BlinkCycle; } }
    // Shared flash phase for every indicator carrier (CarLights segments,
    // chips, Fleet hazard segs, the UI button blink).
    public static bool IndicatorPhaseLit(float t, bool rear)
    {
        return Mathf.Repeat(t + (rear ? RearPhaseOffset : 0f), BlinkCycle) < HazardLitWindow;
    }
    const float SegAmberBoost = 3.6f;    // web setSeg default boost (amber 0xff9a1f @3.6)

    // ---- per-vehicle state ----
    public Vehicle veh;
    public bool active = false;          // false for moto_ev / total setup failure

    class LampMat
    {
        public Material mat;
        public Color baseEmission;       // emission colour as shipped (HDR values kept)
        public bool baseEmissionOn;      // _EMISSION keyword state as shipped
        public Renderer rend;            // owning renderer (null for segment-registered entries)
        public int slot = -1;            // slot on rend, for post-Setup re-sync
        public Color baseColor = Color.white; // albedo as shipped (for the brake-darken restore)
        public bool baseColorIsLight = false; // shipped albedo pale on ALL channels (r,g,b > 0.5)
        public float baseGloss = 0.5f;        // shipped _Glossiness (for the brake specular kill)
    }

    // Capture a tail material's shipped albedo. Pale-lens diffuse is what
    // washes a group car's brake orange (Silvia kouki, 2026-12-10): at
    // brake level the red emission clips first while green keeps rising,
    // so the pale albedo's diffuse adds green to the lens. Dark and
    // red-tinted albedos (Dawn glass.011) are never touched by the rule.
    static void CaptureBaseColor(LampMat lm)
    {
        if (lm.mat != null && lm.mat.HasProperty("_Color"))
        {
            lm.baseColor = lm.mat.GetColor("_Color");
            lm.baseColorIsLight = lm.baseColor.r > 0.5f && lm.baseColor.g > 0.5f && lm.baseColor.b > 0.5f;
        }
        if (lm.mat != null && lm.mat.HasProperty("_Glossiness"))
            lm.baseGloss = lm.mat.GetFloat("_Glossiness");
    }

    // One indicator segment: a cloned material plus the state needed to
    // restore it exactly when it is not lit amber.
    class Seg
    {
        public Material mat;
        public int side;                 // -1 = left, +1 = right
        public bool rear;                // rear segments use the +0.12 s phase offset
        public bool tailDrive;           // unlit state = tail run/brake level (else restore base)
        public bool headDrive;           // unlit state = lamp-face ladder for the current head mode
                                         // (front DRL carriers: Dawn/Wraith guide, M4 brow). Without
                                         // this the segment restore overwrote ApplyHead every frame
                                         // with a fixed DRL level and the face never changed state.
        public Color baseEmission;       // unlit rest state while the headlamps are ON (DRL drive)
        public bool baseEmissionOn;
        public Color shipBase;           // emission as shipped (used when the headlamps are OFF)
        public bool shipBaseOn;
        // LDR-safe amber (2026-12-10, Dawn front + M4 sweep): group-car
        // segments run on Custom/VertexColorLit with a bright albedo and
        // NO tonemapping, so the web 3.6 boost clips BOTH r and g to 255
        // and the indicator renders pale yellow-white (0 amber px) instead
        // of amber. Proven by elimination (albedo-black alone 0 px,
        // boost-1.2 alone 4 px, both together 79 px, saturated amber
        // strip): these segments use boost 1.0 AND a blackened albedo
        // while lit, restored when unlit. The M4 sweep has the identical
        // disease (its core was always pale; the editor "39->78 px" was
        // only edge pixels) and uses the same cure via ldrSafe.
        public float amberBoost = 3.6f;
        public bool darken;
        public Color baseColor = Color.white;
        public float baseGloss = 0.5f; // shipped _Glossiness (brake specular kill)
    }

    readonly List<LampMat> headMats = new List<LampMat>();
    readonly List<LampMat> tailMats = new List<LampMat>();
    readonly List<LampMat> motoBrakeMats = new List<LampMat>(); // moto_ev only (web generic path)
    // X5 lamp set (detected by spot_L/R + tail_grad nodes; legacy
    // buildEV placeholder has none and keeps the generic path above).
    bool isX5 = false;
    readonly List<LampMat> x5RingMats = new List<LampMat>();  // aux-lamp blue angel rings
    readonly List<LampMat> x5LensMats = new List<LampMat>();  // aux-lamp lenses
    readonly List<LampMat> x5TailMats = new List<LampMat>();  // gradient tail plane
    X5Strobes x5Strobes;
    Light x5MainSpot, x5AuxSpot;      // head @(0,0.80,0.83); aux steer-frame z=1.1
    GameObject x5BeamCone;            // volumetric cone, non-Android only
    readonly List<LampMat> motoCyanMats = new List<LampMat>();  // moto_ev ev_cyan/ev_glow body strips (pool round: were never collected, cyan stayed lit in off)
    GameObject poolDecal; Material poolMat; float poolWidth = 3.4f; // ground pool decal (pool round)
    // Sweep groups, ordered centre -> out. Keys: "LF","LR","RF","RR"
    // (side letter + F/R), same naming as the web build's car._indSweep.
    readonly Dictionary<string, List<Seg>> sweep = new Dictionary<string, List<Seg>>();
    readonly List<Seg> plainSegs = new List<Seg>();   // non-swept segments (group cars, fallbacks)
    readonly List<Light> spots = new List<Light>();
    readonly List<Quaternion> spotBaseRot = new List<Quaternion>(); // low-beam aim (visual-local), for the high-beam pitch-up
    readonly List<Vector3> spotAnchorRoot = new List<Vector3>();    // lamp-face anchor, root-local, for the bench probe
    int _spotModeApplied = -1;   // 0 off / 2 low / 3 high, so cookie/enabled only switch on change
    Light tailPoint;

    float tailRunLevel = 1.2f, tailBrakeLevel = 2.0f; // group-car defaults (web emissiveIntensity; brake was 3.2, then 2.4)
    bool tailAbsolute = false;                        // M4: hue from base, level absolute (3.0/9.0)

    // last applied switch states, so SetState only rewrites what changed
    bool _drlApplied = false, _lowApplied = false;
    int _headModeApplied = -1;   // 0 off / 1 drl / 2 low / 3 high (P4)
    float _brake01Applied = -1f;
    bool _headDirty = true, _tailDirty = true;

    // =====================================================================
    //  Setup
    // =====================================================================
    // 设置 > 画面 > 光照 > 车灯照射: false keeps the lamps glowing (emissive
    // lenses, beam pool decal) but turns the per-pixel spot lights off --
    // the cheap option for slow phones.
    public static bool BeamsLight = true;

    public static CarLights Setup(Vehicle v)
    {
        var cl = new CarLights { veh = v };
        if (v == null || v.visual == null)
        {
            Debug.Log("CARLIGHTS setup skipped: vehicle or visual is null");
            return cl;
        }
        // Per-vehicle face ladder (integration bench sweep): Dawn/Silvia
        // lamp faces already clipped at FaceLow=0.95 (high step ~0/255),
        // M4 angel-eye steps were under +6/255; Wraith/moto keep the
        // default ladder (Wraith high lifted a touch for margin).
        switch (v.id)
        {
            case "m4": cl.FaceDrl = 0.70f; cl.FaceLow = 1.20f; cl.FaceHigh = 1.85f; break;
            case "dawn": cl.FaceDrl = 0.37f; cl.FaceLow = 0.68f; cl.FaceHigh = 0.98f; break;
            case "silvia": cl.FaceDrl = 0.30f; cl.FaceLow = 0.52f; cl.FaceHigh = 0.78f; break;
            case "wraith": cl.FaceHigh = 1.65f; break;
            case "moto_ev": cl.FaceDrl = 0.32f; cl.FaceLow = 0.58f; cl.FaceHigh = 0.88f; break;
        }
        switch (v.id)
        {
            case "m4": cl.SetupM4(); break;
            case "wraith": cl.SetupGroup(new[] { "headlight_L", "headlight_R" },
                                          new[] { "taillight_L", "taillight_R" }, "taillight_C"); break;
            case "dawn": cl.SetupGroup(new[] { "headlight_L", "headlight_R" },
                                        new[] { "taillight_L", "taillight_R" }, "taillight_C"); break;
            case "silvia": cl.SetupGroup(new[] { "headlight_C" },
                                          new[] { "taillight_L", "taillight_R" }, null); break;
            case "moto_ev": cl.SetupMoto(); break;
            default:
                Debug.Log($"CARLIGHTS {v.id}: no lamp setup for this vehicle type -- system inert, SetState is a no-op");
                return cl;
        }
        // All five vehicles get physical SpotLights on the same
        // off/DRL/low/high logic (defect round; the moto low beam used
        // to stay dark). No tail PointLight for the moto.
        cl.BuildPhysicalLights();
        // 2026-12-14 用户反馈: 车本身的灯已能闪，外置小方块多余 -- 不再生成
        // cl.BuildIndicatorChips();
        Debug.Log($"CARLIGHTS {v.id} chips={cl.chips.Count} active={cl.active} headMats={cl.headMats.Count} tailMats={cl.tailMats.Count} spots={cl.spots.Count} tailPoint={(cl.tailPoint != null)} plainSegs={cl.plainSegs.Count} sweepGroups={cl.sweep.Count}");
        return cl;
    }

    // ---- M4 (web realLamps) ----
    void SetupM4()
    {
        tailAbsolute = true; tailRunLevel = 3.0f; tailBrakeLevel = 9.0f; // web def: tailRun 3.0 / tailBrake 9.0
        var headNodes = FindNodes("drl_L", "drl_R");
        var tailNodes = FindNodes("taillight_L", "taillight_R");
        if (headNodes.Count == 0 && tailNodes.Count == 0)
        {
            Debug.Log("CARLIGHTS m4: drl_L/drl_R and taillight_L/taillight_R nodes not found -- system inert");
            return;
        }
        // Head: clone EVERY material under the drl nodes (web rule); only the
        // ones that already emit are ever lifted, in ApplyHead().
        foreach (var n in headNodes) CollectUnder(n, null, headMats);
        // Tail: only the Material_739 strip material is the tail light.
        foreach (var n in tailNodes) CollectUnder(n, m => Vehicle.CleanMatName(m) == "Material_739", tailMats);
        if (tailMats.Count == 0) Debug.Log("CARLIGHTS m4: tail material Material_739 not found under taillight nodes -- tail run/brake drive skipped");

        // Bounds: the FBX lamp meshes ship with degenerate bounds
        // (mesh.bounds extents 0,0,0 -- DIAGREND run7/8), so Unity
        // frustum-culls the whole lamp mesh whenever its bounds centre
        // (the car origin) leaves the frame -- exactly what happens at
        // close range, where the rings should resolve. Recompute bounds
        // from the vertices so the mesh is culled on its real extent.
        // (Runs before the sweep split, so the restMesh clone inherits
        // the fixed bounds; seg meshes RecalculateBounds themselves.)
        foreach (var n in headNodes) foreach (var mf in n.GetComponentsInChildren<MeshFilter>())
            if (mf.sharedMesh != null) mf.sharedMesh.RecalculateBounds();
        foreach (var n in tailNodes) foreach (var mf in n.GetComponentsInChildren<MeshFilter>())
            if (mf.sharedMesh != null) mf.sharedMesh.RecalculateBounds();
        // NOTE (2026-12-10): an earlier _Cull Off pass on the emissive
        // lamp materials is SUSPECTED of breaking them (run7: 776, which
        // the pass skipped for its black base, took the magenta diagnostic
        // while 161/708 stayed at base) -- removed; the web renders these
        // FrontSide and the winding diagnostic showed outward normals.
        // If the lamps still do not render, the cause is elsewhere.
        // (tail materials: no _Cull change -- see the note above.)

        // Sequential sweep segments: front brow Material_776 and rear strip
        // Material_739, each split into |x| tertiles of the mesh's own span.
        SweepSplit(headNodes, "Material_776", rear: false);
        SweepSplit(tailNodes, "Material_739", rear: true);
        // Material_716 (white, 204 faces) is a lens/trim in front of the
        // angel-eye rings that the FBX round-trip left opaque -- editor
        // bisect (DiagM4Bisect2, 2026-12-10): making it transparent takes
        // the visible ring pixels from 636 to 1101, while 717/701/776/708
        // change nothing. Scoped to the lamp nodes only (716 is also a
        // body trim elsewhere; the car-wide glass fix must not touch it).
        // Alpha 0.25 keeps a faint lens presence while the rings read.
        foreach (var n in headNodes) foreach (var rend in n.GetComponentsInChildren<Renderer>())
        {
            var mats = rend.materials;
            bool dirty = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null || Vehicle.CleanMatName(mats[i]) != "Material_716") continue;
                var m = mats[i];
                if (m.HasProperty("_Mode")) m.SetFloat("_Mode", 3f);
                if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
                m.DisableKeyword("_ALPHATEST_ON");
                m.EnableKeyword("_ALPHABLEND_ON");
                m.renderQueue = 3000;
                if (m.HasProperty("_Color")) { var c = m.GetColor("_Color"); c.a = 0.25f; m.SetColor("_Color", c); }
                dirty = true;
            }
            if (dirty) rend.materials = mats;
        }
        // Restore the source GLB glass alphas the FBX round-trip dropped
        // (conversion_fix/REPORT.md residual 1: 699/718/775 at 0.60/0.85/
        // 0.42). Opaque in Unity they hide the DRL rings, sweep brow and
        // tail band behind white/black slabs -- this is why no M4 lamp
        // ever rendered despite correct emission values.
        ApplyM4GlassFix();
        // Re-sync AFTER every material-touching step (see ResyncMats).
        ResyncMats();
        active = headMats.Count > 0 || tailMats.Count > 0;
    }

    // M4 glass transparency (conversion residual): the three glass
    // materials ship with alpha in the source GLB but arrive opaque
    // (alpha 1.0) after the FBX round-trip. Restore transparent blending
    // with the documented alphas, car-wide (lamp covers 718/775 plus the
    // window glass 699). Mutates the per-renderer instances only.
    void ApplyM4GlassFix()
    {
        int hits = 0;
        foreach (var rend in veh.visual.GetComponentsInChildren<Renderer>())
        {
            var mats = rend.materials;
            bool dirty = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                string nm = Vehicle.CleanMatName(mats[i]);
                float a;
                if (nm == "Material_699") a = 0.60f;
                else if (nm == "Material_718") a = 0.85f;
                else if (nm == "Material_775") a = 0.42f;
                else continue;
                var m = mats[i];
                if (m.HasProperty("_Mode")) m.SetFloat("_Mode", 3f);
                if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
                m.DisableKeyword("_ALPHATEST_ON");
                m.EnableKeyword("_ALPHABLEND_ON");
                m.renderQueue = 3000;
                if (m.HasProperty("_Color")) { var c = m.GetColor("_Color"); c.a = a; m.SetColor("_Color", c); }
                hits++; dirty = true;
            }
            if (dirty) rend.materials = mats;
        }
        Debug.Log($"CARLIGHTS m4: glass fix applied to {hits} slot(s) (699@0.60 / 718@0.85 / 775@0.42, transparent, no depth write)");
    }

    // ---- Wraith / Dawn / Silvia (web groupLamps) ----
    void SetupGroup(string[] headNames, string[] tailNames, string tailCName)
    {
        tailAbsolute = false; tailRunLevel = 1.2f; tailBrakeLevel = 2.0f; // web def, relative to base emission (brake was 3.2, then 2.4; 2.0 gives the red-emission green headroom -- see ApplyTailBase note)
        // Dawn cabin glass FIRST (before any lamp clone capture): its
        // rend.materials round-trip on body_skin must not orphan clones
        // collected later (same rule as the Wraith window fix).
        if (veh.id == "dawn") ApplyDawnWindowGlassFix();
        var headNodes = FindNodes(headNames);
        var tailNodes = FindNodes(tailNames);
        var tailCNodes = tailCName != null ? FindNodes(tailCName) : new List<Transform>();
        if (headNodes.Count == 0 && tailNodes.Count == 0)
        {
            Debug.Log($"CARLIGHTS {veh.id}: lamp nodes {string.Join("/", headNames)} / {string.Join("/", tailNames)} not found -- system inert");
            return;
        }
        // Tiered collection (web R24 Dawn fix): 1) glass-named, 2) emitter-
        // named, 3) everything under the node. Cloning happens inside.
        foreach (var n in headNodes) CollectTiered(n, headMats);
        foreach (var n in tailNodes) CollectTiered(n, tailMats);
        foreach (var n in tailCNodes) CollectTiered(n, tailMats); // centre bar = part of the one tail band
        if (headMats.Count == 0) Debug.Log($"CARLIGHTS {veh.id}: no headlamp materials collected under {string.Join("/", headNames)}");
        if (tailMats.Count == 0) Debug.Log($"CARLIGHTS {veh.id}: no tail materials collected under {string.Join("/", tailNames)}");

        if (veh.id == "dawn") { ApplyDawnGlassFix(headNodes); SetupDawnSegments(tailNodes); SetupDawnFrontSegments(headNodes); ApplyDawnTailLensFix(); }
        if (veh.id == "silvia") { SetupSilviaRearSegments(); SetupSilviaFrontSegments(); }
        if (veh.id == "wraith")
        {
            // Window glass FIRST: its rend.materials round-trip on
            // body_skin would orphan every lamp clone captured before it
            // (orphan-clone lesson); all lamp steps below re-read live
            // slots, and ResyncMats closes the branch.
            ApplyWraithWindowGlassFix();
            ApplyWraithShellFix();
            // fix8b: collect the chrome/plastic lamp faces BEFORE segment
            // registration, so the segments capture the live glass.005
            // after this step's materials assignment (orphan-clone lesson).
            CollectWraithHeadFaces(headNodes);
            SetupWraithSegments(headNodes);
            ApplyWraithTailLensFix();
            // fix8b: re-point headMats/tailMats at the live slot instances
            // -- the shell fix's `rend.materials = mats` round-trip
            // orphans the tier-1 clones (run14 M4 lesson, re-proven here:
            // fix8's DRL probe read 1.3 on headMats while the rendered
            // lens showed 0 px of change).
            ResyncMats();
        }
        // Wraith note: Fleet.SetupHazards cloned glass.021 (rear) and
        // glass.008 (front) BEFORE CarLights ran, so Fleet's
        // glass.021 clone is orphaned -- CarLights re-cloned the slot.
        // (An older note claimed glass.008 was absent; fix8 proved it is
        // on body_skin and transparentized it. Fleet's glass.008 clone IS
        // the live slot instance, so the front hazard amber now shows
        // through the transparent shell.)
        // GameMain drives Wraith hazards through Fleet.ApplyHazards
        // (which writes the orphan) AND through CarLights SetState, so
        // the visible rear hazard is the CarLights glass.021 segment
        // registered in SetupWraithSegments; the two systems write
        // disjoint material instances on this car.
        active = headMats.Count > 0 || tailMats.Count > 0;
    }

    // ---- moto_ev (web generic lamp path, play.html setupModel tail block) ----
    // Node-named assemblies: drl_L/R (head), taillight_L/R (tail), brake_L/R
    // (dedicated brake). Web day levels: DRL emissive 0xdfe8ff @1.0 (only
    // painted onto materials whose emissive ships black); tail @0.85;
    // brake mats @3.6 while braking, @0.68 (0.85*0.8) otherwise; when the
    // model has NO brake mats the tail itself takes 3.4 while braking.
    // Web tail/brake hexes are likewise only forced when shipped black
    // (0xff1a08 tail / 0xff2008 brake). The web EV (buildEV) is a procedural
    // model whose lamps are always-on basic materials (twin lens emissive
    // 0xdff6ff @1.6, tail strip 0xff1a1a, amber 0xffa21a) with no physical
    // lights; this node path is the CAD-side generic rule and activates on
    // any model that ships the named nodes. The CURRENT Unity moto model
    // (stand-in FBX: body_zones / body_open_zones / steer_zones only) has
    // none of them, so Setup logs and stays inert until the model swap.
    void SetupMoto()
    {
        tailRunLevel = 0.85f; tailBrakeLevel = 3.4f; // web generic day levels
        var headNodes = FindNodes("drl_L", "drl_R");
        var tailNodes = FindNodes("taillight_L", "taillight_R");
        var brakeNodes = FindNodes("brake_L", "brake_R");
        foreach (var n in headNodes) CollectUnder(n, null, headMats);
        foreach (var n in tailNodes) CollectUnder(n, null, tailMats);
        foreach (var n in brakeNodes) CollectUnder(n, null, motoBrakeMats);
        // Cyan accent / underglow strips (pool round 2026-12-11): the
        // buildEV body meshes cyan_accent + glow_c/l/r carry ev_cyan /
        // ev_glow (black albedo, cyan emission @1.0) and live on the
        // BODY, not under drl_L/R -- nothing ever collected them, so
        // the cyan band stayed fully lit in the off state (frames3
        // moto_ev_front34_off). Collect by material name car-wide and
        // drive them on the head-mode ladder in ApplyHead.
        foreach (var rend in veh.visual.GetComponentsInChildren<Renderer>())
        {
            var mats = rend.sharedMaterials;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                string nm = Vehicle.CleanMatName(mats[i]);
                if (nm.Contains("ev_cyan") || nm.Contains("ev_glow"))
                    CloneSlot(rend, i, motoCyanMats);
            }
        }
        Debug.Log($"CARLIGHTS moto_ev: cyan accent/glow mats collected={motoCyanMats.Count} (driven on head ladder, off=black)");
        // ---- X5 lamp set (web buildX5: nose emissive mask, twin aux
        // spot lamps with blue rings, gradient tail, aircraft strobes).
        // Detected by node names so the legacy placeholder is untouched.
        var spotNodes = FindNodes("spot_L", "spot_R");
        var gradNodes = FindNodes("tail_grad");
        isX5 = spotNodes.Count > 0 || gradNodes.Count > 0;
        if (isX5)
        {
            foreach (var n in spotNodes)
            {
                // Classify by material name; housing/trim stays undriven.
                // Fallback: any already-emitting material is a lens.
                CollectUnder(n, m =>
                {
                    string mn = Vehicle.CleanMatName(m).ToLowerInvariant();
                    return mn.Contains("ring") || mn.Contains("blue") || mn.Contains("angel");
                }, x5RingMats);
                CollectUnder(n, m =>
                {
                    string mn = Vehicle.CleanMatName(m).ToLowerInvariant();
                    if (mn.Contains("ring") || mn.Contains("blue") || mn.Contains("angel")) return false;
                    return mn.Contains("lens") || mn.Contains("led") || mn.Contains("spot")
                        || (m.HasProperty("_EmissionColor") && m.GetColor("_EmissionColor").maxColorComponent > 0.01f);
                }, x5LensMats);
            }
            foreach (var n in gradNodes) CollectUnder(n, null, x5TailMats);
            x5Strobes = X5Strobes.Attach(veh.visual);
            Debug.Log($"CARLIGHTS X5: ring={x5RingMats.Count} lens={x5LensMats.Count} tailGrad={x5TailMats.Count} strobes={(x5Strobes != null)}");
        }
        active = headMats.Count > 0 || tailMats.Count > 0 || motoBrakeMats.Count > 0 || isX5;
        if (!active) Debug.Log("CARLIGHTS moto_ev: no drl_/taillight_/brake_ lamp nodes on the current model -- inert until the web-model swap (web lamp spec recorded in CAR_REFINEMENT.md)");
    }

    // Dawn headlight-cover glass (2026-12-10): the covers in front of the
    // emitter_ch1.003 indicator strip ship nearly invisible in the source
    // scene.gltf (glass.005 @ 0.02, glass.003 @ 0.02, glass.010 @ 0.03,
    // glass.006 @ 0.03, glass.001 @ 0.0) but arrive opaque after the FBX
    // round-trip, so the front indicator is hidden behind a white slab
    // even though the segment registers and drives correctly. Restore the
    // source alphas with transparent blending (same Standard transparent
    // setup as the M4 glass fix; the ShaderVariantCollection keeps the
    // _ALPHABLEND_ON variant in the build). Unlike the Wraith, the Dawn's
    // glass.005 is a COVER, not the driven DRL carrier, so transparentizing
    // it is correct here.
    //
    // NOTE (2026-12-10, DiagDawnSlab): the covers do NOT live under the
    // headlight_L/R nodes -- the Dawn's whole body is ONE SkinnedMeshRenderer
    // (body_skin, ~90 materials) and the glass.* covers are submeshes of IT.
    // The old node-scoped loop therefore matched 0 slots. This pass scans
    // the whole visual by material name. The five names are cover-only
    // (windshield/windows are glass_windshield / glass_window and are
    // untouched). The covers' materials were swapped to Custom/VertexColorLit
    // (opaque-only) by UseVertexColors, so transparentizing ALSO swaps
    // their shader back to Standard -- the covers are nearly invisible
    // anyway (alpha 0.02-0.03), so the albedo difference is negligible.
    void ApplyDawnGlassFix(List<Transform> headNodes)
    {
        int hits = 0;
        var std = Shader.Find("Standard");
        foreach (var rend in veh.visual.GetComponentsInChildren<Renderer>())
        {
            var mats = rend.materials;
            bool dirty = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                // NOTE: CleanMatName only strips " (Instance)" -- the Dawn
                // materials carry a "__native_UV_glTF__binding_..." suffix,
                // so match on the base name before "__" (equality against
                // "glass.005" never matches and the old fix hit 0 slots).
                string nm = Vehicle.CleanMatName(mats[i]);
                int us = nm.IndexOf("__");
                string baseName = us >= 0 ? nm.Substring(0, us) : nm;
                float a;
                if (baseName == "glass.005") a = 0.02f;
                else if (baseName == "glass.003") a = 0.02f;
                else if (baseName == "glass.010") a = 0.03f;
                else if (baseName == "glass.006") a = 0.03f;
                else if (baseName == "glass.001") a = 0.0f;
                else continue;
                var m = mats[i];
                if (m.shader != std && std != null) m.shader = std;
                if (m.HasProperty("_Mode")) m.SetFloat("_Mode", 3f);
                if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
                m.DisableKeyword("_ALPHATEST_ON");
                m.EnableKeyword("_ALPHABLEND_ON");
                m.renderQueue = 3000;
                if (m.HasProperty("_Color")) { var c = m.GetColor("_Color"); c.a = a; m.SetColor("_Color", c); }
                hits++; dirty = true;
            }
            if (dirty) rend.materials = mats;
        }
        Debug.Log($"CARLIGHTS dawn: glass fix applied to {hits} slot(s) (005@0.02 / 003@0.02 / 010@0.03 / 006@0.03 / 001@0.0, transparent, no depth write)");
    }

    // Dawn TAIL lens (2026-12-10, item 2): the rear lens itself is
    // glass.011 -- the full-width tail lens band on body_skin (source GLB
    // material 74, baseColorFactor (1,0,0,0.657581), bbox x +-0.798 /
    // y 0.62-0.83 / z -2.61..-2.44) -- NOT under taillight_L/R, so
    // CollectTiered never sees it; only the narrow emitter_ch1.007 strip
    // behind it was driven, and the FBX round-trip left glass.011 opaque
    // (swapped to Custom/VertexColorLit by UseVertexColors), so it reads
    // as a dark wine-red slab hiding the emitter: the brake frame's lens
    // is dark and its brightness is only the ground halo. Restore the
    // source transparent red (Standard, alpha 0.66, no depth write) and
    // register the live instances in tailMats so ApplyTailBase drives
    // their emission to M4-brake brightness. The Wraith's glass.018 had
    // the same disease; it is fixed the same way by
    // ApplyWraithTailLensFix (2026-12-10, fix7).
    void ApplyDawnTailLensFix()
    {
        int hits = 0;
        var std = Shader.Find("Standard");
        foreach (var rend in veh.visual.GetComponentsInChildren<Renderer>())
        {
            var mats = rend.materials;
            bool dirty = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                string nm = Vehicle.CleanMatName(mats[i]);
                int us = nm.IndexOf("__");
                string baseName = us >= 0 ? nm.Substring(0, us) : nm;
                if (baseName != "glass.011") continue;
                var m = mats[i];
                if (m.shader != std && std != null) m.shader = std;
                if (m.HasProperty("_Mode")) m.SetFloat("_Mode", 3f);
                if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
                m.DisableKeyword("_ALPHATEST_ON");
                m.EnableKeyword("_ALPHABLEND_ON");
                m.renderQueue = 3000;
                if (m.HasProperty("_Color")) m.SetColor("_Color", new Color(1f, 0f, 0f, 0.66f)); // source GLB baseColorFactor
                hits++; dirty = true;
            }
            if (dirty) rend.materials = mats;
        }
        // Register AFTER the last materials assignment (M4 orphan-clone
        // lesson): re-read the live instances and hand them to the tail
        // set. AddTailMat captures the albedo AFTER the fix, so the
        // brake-darken rule sees the red tint (not pale) and leaves it.
        foreach (var rend in veh.visual.GetComponentsInChildren<Renderer>())
        {
            foreach (var m in rend.materials)
            {
                if (m == null) continue;
                string nm = Vehicle.CleanMatName(m);
                int us = nm.IndexOf("__");
                string baseName = us >= 0 ? nm.Substring(0, us) : nm;
                if (baseName == "glass.011") AddTailMat(m);
            }
        }
        Debug.Log($"CARLIGHTS dawn: tail lens fix applied to {hits} slot(s) (glass.011 transparent red @0.66, registered in tailMats)");
    }

    // Wraith TAIL lens (2026-12-10, fix7 -- same disease as Dawn item 2):
    // the rear lens cover is glass.018 on body_skin (source GLB material
    // 73, baseColorFactor (1, 0.045, 0.003, 0.25), full-width tail band,
    // the Wraith twin of Dawn's glass.011). The FBX round-trip left it
    // opaque (swapped to Custom/VertexColorLit by UseVertexColors), so it
    // reads as a dark wine-red slab hiding the driven emitter behind it:
    // the bench brake frame's lens is dark and its brightness is only the
    // ground halo (g/r 0.47). Same cure as Dawn: Standard transparent
    // (source alpha 0.25 -- the cover is meant to be read through, the
    // brightness comes from the emitter behind it plus the tail-driven
    // emission on the cover itself), registered in tailMats so
    // ApplyTailBase drives it to brake brightness. Earlier comment in
    // SetupWraithSegments claimed glass.018 "does not exist in the Unity
    // import" -- wrong: it exists on body_skin (conv_wraith.log NORM line
    // + diag_slab dump); it is only absent from under the taillight nodes,
    // which is why the node-scoped split loop never saw it. Whole-visual
    // scan by base name, same as the Dawn fix.
    void ApplyWraithTailLensFix()
    {
        int hits = 0;
        var std = Shader.Find("Standard");
        foreach (var rend in veh.visual.GetComponentsInChildren<Renderer>())
        {
            var mats = rend.materials;
            bool dirty = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                string nm = Vehicle.CleanMatName(mats[i]);
                int us = nm.IndexOf("__");
                string baseName = us >= 0 ? nm.Substring(0, us) : nm;
                if (baseName != "glass.018") continue;
                var m = mats[i];
                if (m.shader != std && std != null) m.shader = std;
                if (m.HasProperty("_Mode")) m.SetFloat("_Mode", 3f);
                if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
                m.DisableKeyword("_ALPHATEST_ON");
                m.EnableKeyword("_ALPHABLEND_ON");
                m.renderQueue = 3000;
                if (m.HasProperty("_Color")) m.SetColor("_Color", new Color(1f, 0f, 0f, 0.25f)); // source GLB baseColorFactor
                hits++; dirty = true;
            }
            if (dirty) rend.materials = mats;
        }
        // Register AFTER the last materials assignment (M4 orphan-clone
        // lesson): re-read the live instances and hand them to the tail
        // set. AddTailMat captures the albedo AFTER the fix, so the
        // brake-darken rule sees the red tint (not pale) and leaves it.
        foreach (var rend in veh.visual.GetComponentsInChildren<Renderer>())
        {
            foreach (var m in rend.materials)
            {
                if (m == null) continue;
                string nm = Vehicle.CleanMatName(m);
                int us = nm.IndexOf("__");
                string baseName = us >= 0 ? nm.Substring(0, us) : nm;
                if (baseName == "glass.018") AddTailMat(m);
            }
        }
        Debug.Log($"CARLIGHTS wraith: tail lens fix applied to {hits} slot(s) (glass.018 transparent red @0.25, registered in tailMats)");
    }

    // Wraith cabin window glass (2026-12-11, frames3 wraith_chase_off
    // FAIL: rear windshield a solid white trapezoid, white side strips,
    // front windshield likewise white in wraith_front34_off). Root
    // cause is the same FBX alpha-drop disease as the lamp glass: the
    // ONE cabin-glass material glass_windshield (body_skin prim, 1798
    // verts, x +-1.01 / y 0.87-1.27 / z -2.26..0.91 -- front + rear +
    // side windows in a single prim) ships in the source GLB as
    // baseColorFactor (0.88, 0.93, 0.94, 0.25) BLEND with
    // transmissionFactor 0.85; the FBX round-trip dropped the alpha and
    // UseVertexColors swapped it to opaque-only Custom/VertexColorLit,
    // so the near-white albedo renders as white paper. Not a reflection
    // probe / sky issue: the surface is opaque, nothing behind it (the
    // leather interior exists in the model) can show.
    // Cure differs from the lamp covers: restoring alpha 0.25 over the
    // near-white albedo would leave a pale veil (Unity Standard has no
    // transmission; the web look came from transmission over a dark
    // cabin). Instead give it the M4 window treatment (Material_699
    // @0.60, dark, seats faintly visible): dark blue-grey tint at
    // alpha 0.78, smoothness 0.75 for a sky-gradient sheen at grazing
    // angles, no depth write. Name match is Contains, NOT the
    // baseName-before-"__" rule: this material is
    // "Wraith_shared_64__glass_windshield__binding_...", so the base
    // name is "Wraith_shared_64" and equality would hit 0 slots.
    // Lamp glass (glass.005/.008/.018/.021) does not contain the
    // substring and is untouched; no other car runs this.
    void ApplyWraithWindowGlassFix()
    {
        int hits = 0;
        var std = Shader.Find("Standard");
        foreach (var rend in veh.visual.GetComponentsInChildren<Renderer>())
        {
            var mats = rend.materials;
            bool dirty = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                if (!Vehicle.CleanMatName(mats[i]).Contains("glass_windshield")) continue;
                var m = mats[i];
                if (m.shader != std && std != null) m.shader = std;
                if (m.HasProperty("_Mode")) m.SetFloat("_Mode", 3f);
                if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
                m.DisableKeyword("_ALPHATEST_ON");
                m.EnableKeyword("_ALPHABLEND_ON");
                m.renderQueue = 3000;
                // Drop any texture the conversion bound (the GLB material
                // has no baseColorTexture, only a metallicRoughness one);
                // a stray map would re-whiten the tint.
                if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", null);
                if (m.HasProperty("_MetallicGlossMap")) m.SetTexture("_MetallicGlossMap", null);
                if (m.HasProperty("_BumpMap")) m.SetTexture("_BumpMap", null);
                if (m.HasProperty("_Color")) m.SetColor("_Color", new Color(0.03f, 0.04f, 0.05f, 0.78f));
                if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", 0f);
                if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", 0.75f);
                if (m.HasProperty("_EmissionColor")) m.SetColor("_EmissionColor", Color.black);
                m.DisableKeyword("_EMISSION");
                hits++; dirty = true;
            }
            if (dirty) rend.materials = mats;
        }
        Debug.Log($"CARLIGHTS wraith: window glass fix applied to {hits} slot(s) (glass_windshield dark tint @0.78, transparent, no depth write)");
    }

    // Dawn cabin window glass (2026-12-11, pool round -- Wraith rear
    // windshield follow-up). Same FBX alpha-drop disease, opposite
    // symptom: source GLB glass_windshield is baseColorFactor
    // (0,0,0,0.277) BLEND and glass_window (0,0.060,0.060,0.573) BLEND,
    // so losing alpha leaves an opaque BLACK slab (frames3
    // dawn_front34_off: solid black windshield, no cabin visible)
    // instead of the Wraith's white paper. Cure mirrors the Wraith:
    // Standard transparent, dark blue-grey tint; alpha 0.62 (between
    // the source 0.28 veil and the Wraith's 0.78 privacy glass -- the
    // Dawn is a convertible, seats/dash should read through faintly).
    // Name matching: Dawn names are "glass_windshield__native_UV..."
    // and "glass_window__native_UV...", but glass_windshield.001
    // (source alpha 0.0, an invisible layer) also contains the
    // substring -- match "glass_windshield__" / "glass_window__" so
    // the .001 layer is untouched, and lamp covers glass.00x (handled
    // by ApplyDawnGlassFix) never match.
    void ApplyDawnWindowGlassFix()
    {
        int hits = 0;
        var std = Shader.Find("Standard");
        foreach (var rend in veh.visual.GetComponentsInChildren<Renderer>())
        {
            var mats = rend.materials;
            bool dirty = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                string nm = Vehicle.CleanMatName(mats[i]);
                if (!nm.Contains("glass_windshield__") && !nm.Contains("glass_window__")) continue;
                var m = mats[i];
                if (m.shader != std && std != null) m.shader = std;
                if (m.HasProperty("_Mode")) m.SetFloat("_Mode", 3f);
                if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
                m.DisableKeyword("_ALPHATEST_ON");
                m.EnableKeyword("_ALPHABLEND_ON");
                m.renderQueue = 3000;
                if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", null);
                if (m.HasProperty("_MetallicGlossMap")) m.SetTexture("_MetallicGlossMap", null);
                if (m.HasProperty("_BumpMap")) m.SetTexture("_BumpMap", null);
                if (m.HasProperty("_Color")) m.SetColor("_Color", new Color(0.03f, 0.04f, 0.05f, 0.62f));
                if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", 0f);
                if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", 0.75f);
                if (m.HasProperty("_EmissionColor")) m.SetColor("_EmissionColor", Color.black);
                m.DisableKeyword("_EMISSION");
                hits++; dirty = true;
            }
            if (dirty) rend.materials = mats;
        }
        Debug.Log($"CARLIGHTS dawn: window glass fix applied to {hits} slot(s) (glass_windshield/glass_window dark tint @0.62, transparent, no depth write)");
    }

    // Dawn FRONT segments (web R35 + R36) -- the first port only cut the
    // rear strip, so Dawn's front indicators never lit through CarLights.
    // R35: the whole emitter_ch1.003 light-guide strip per side is the
    // segment; its prims ship with flipped winding, so the segment material renders
    // double-sided (web DoubleSide; Unity _Cull Off -- same fix the rear
    // segment already uses). R36: the chrome reflector housing's outer
    // corner (|x| >= 0.63, materials chrome / rad_ch2_metal) is a second,
    // opaque carrier. Front segments are NOT tail-driven: unlit they
    // restore their shipped base (the strip's rest state is driven by
    // ApplyHead through the collected headMats clone on the rest mesh).
    //
    // NOTE (2026-12-10): the Rolls-Royce lamp meshes are SKINNED
    // (SkinnedMeshRenderer, 5 materials each) -- there is no MeshFilter
    // under the lamp nodes, so the original per-mesh split loop never
    // executed and plainSegs stayed 0 (front indicators never lit).
    // Splitting a skinned mesh is not attempted: the whole cloned
    // emitter_ch1.003 strip per side IS the segment (side-correct, and
    // the whole-strip amber blink matches the DRL-strip-becomes-indicator
    // behaviour). The clone is read back from rend.materials (CollectTiered
    // already replaced the slot), so ApplyHead and the segment write the
    // SAME instance. Unlit rest state is the DRL drive (IceBlue*1.3)
    // while the headlamps are on -- DriveSeg picks the shipped base when
    // they are off, so the off-state bench frames stay dark.
    void SetupDawnFrontSegments(List<Transform> headNodes)
    {
        foreach (var node in headNodes)
        {
            int side = SideOfNode(node);
            bool found = false;
            foreach (var rend in node.GetComponentsInChildren<Renderer>())
            {
                var mats = rend.materials;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null) continue;
                    if (!Vehicle.CleanMatName(mats[i]).Contains("emitter_ch1.003")) continue;
                    var segMat = mats[i];
                    if (segMat.HasProperty("_Cull")) segMat.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
                    RegisterSegBase(segMat, side, rear: false, alsoTail: false, IceBlue * FaceLow, true, headDrive: true);
                    Debug.Log($"CARLIGHTS dawn: front emitter_ch1.003 segment registered (side={side}, whole strip)");
                    found = true;
                }
            }
            if (!found) Debug.Log($"CARLIGHTS dawn: front emitter_ch1.003 NOT FOUND under {node.name} -- front indicator stays unlit");
        }
    }

    // Wraith R31 shell fix (web setupGroupLamps R31 block): the glass.008
    // headlamp shell band ships OPAQUE in the GLB (no alpha), hiding the
    // lamp cores behind a white slab -- the web fix clones the slot
    // material, sets transparent, opacity 0.25, depthWrite off.
    //
    // NOTE (2026-12-10): glass.008 does NOT exist in the Unity import --
    // the Wraith's headlamp materials are chrome / glass.005 /
    // plastic_embossed_alpha.005/.004 (editor dump), and the shell fix
    // matched 0 slots at runtime. glass.005 IS the driven DRL carrier
    // (headMats), so there is no opaque shell hiding the cores in Unity
    // and no fix to apply; this is now a logged no-op. Do NOT point it
    // at glass.005 -- making the DRL carrier itself 0.25-transparent
    // would dim the DRL.
    // fix8 (2026-12-10): REAL fix -- the old no-op claimed glass.008 was
    // absent from the Unity import, which is WRONG: the editor dump shows
    // glass.008 IS on body_skin (a full-width shell band at lamp height,
    // 482 tris, x +-0.77, y 0.57-0.68, z 2.14-2.30) and the headlight lens
    // glass.005 is ALSO opaque in Unity (source BLEND alpha 0.25 lost in the
    // FBX round-trip). Those two opaque white slabs cover the chrome
    // housing and wash out the driven DRL emission, so the lamp read as a
    // flat grey board in all three states (off-vs-drl diff 18 px, all of
    // it off the lamp). Fix: make the whole front glass band transparent
    // at the source alpha 0.25 (web R31 recipe for 008; source alpha for
    // 005; same faithful fallback for the overlapping 007/009 strips), so
    // the driven glass.005 lens glows ice-blue over dark chrome in DRL
    // and the housing structure shows in OFF. In-place edit of the live
    // renderer instances (same objects headMats / Fleet hazard segs hold,
    // so the amber indicator and hazard drive survive untouched); runs
    // before SetupWraithSegments, so segment base colors are captured
    // post-fix. Pattern copied from ApplyDawnGlassFix.
    // fix8b: the tier-1 glass collection only caught glass.005, which is
    // just the LED-dot strip (101 px in the benchcars32 front frame) --
    // the big lamp face is the chrome housing + plastic trim, never
    // collected, so the DRL had nothing bright to show. Collect the
    // non-glass materials under the head nodes into headMats so the whole
    // lamp face glows in DRL. Runs BEFORE SetupWraithSegments (so the
    // segments capture the live glass.005 after this step's materials
    // assignment) and the Wraith branch's final ResyncMats() re-points
    // every collected clone at its live slot instance.
    void CollectWraithHeadFaces(List<Transform> headNodes)
    {
        int before = headMats.Count;
        foreach (var n in headNodes)
            CollectUnder(n, m => !Vehicle.CleanMatName(m).ToLowerInvariant().Contains("glass"), headMats);
        Debug.Log($"CARLIGHTS wraith: head faces collected ({headMats.Count - before} chrome/plastic slot(s) into headMats, total {headMats.Count})");
    }

    void ApplyWraithShellFix()
    {
        int hits = 0;
        var std = Shader.Find("Standard");
        foreach (var rend in veh.visual.GetComponentsInChildren<Renderer>())
        {
            var mats = rend.materials;
            bool dirty = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                // Match on the base name before "__" (GLB names carry a
                // "__native_UV_glTF__binding_..." suffix after the real name).
                string nm = Vehicle.CleanMatName(mats[i]);
                int us = nm.IndexOf("__");
                string baseName = us >= 0 ? nm.Substring(0, us) : nm;
                if (baseName != "glass.008" && baseName != "glass.005" &&
                    baseName != "glass.007" && baseName != "glass.009") continue;
                var m = mats[i];
                if (m.shader != std && std != null) m.shader = std;
                if (m.HasProperty("_Mode")) m.SetFloat("_Mode", 3f);
                if (m.HasProperty("_SrcBlend")) m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                if (m.HasProperty("_DstBlend")) m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                if (m.HasProperty("_ZWrite")) m.SetInt("_ZWrite", 0);
                m.DisableKeyword("_ALPHATEST_ON");
                m.EnableKeyword("_ALPHABLEND_ON");
                m.renderQueue = 3000;
                if (m.HasProperty("_Color")) { var c = m.GetColor("_Color"); c.a = 0.25f; m.SetColor("_Color", c); }
                hits++; dirty = true;
            }
            if (dirty) rend.materials = mats;
        }
        Debug.Log($"CARLIGHTS wraith: shell fix applied to {hits} slot(s) (glass.008/005/007/009 @0.25, transparent, no depth write)");
    }

    // Wraith R35/R36 segment carriers (web setupGroupLamps):
    //  * R36 front: the glass.005 light-guide insert's own outer corner
    //    (|x| >= 0.62) on an OPAQUE clone (the translucent insert dilutes
    //    the housing corner behind it); its rest state is the guide's ice
    //    lamp-face ladder value (headDrive, defect round) when unlit.
    //  * R35 rear: the glass.018 tail-lens cover (a body prim, searched
    //    across the whole visual) partitioned by side sign at |x| >= 0.45;
    //    NOT tail-driven (the inner lens keeps the red run/brake drive) --
    //    unlit it restores the cover's own shipped emission.
    //
    // NOTE (2026-12-10): the Wraith lamp meshes are SKINNED (no
    // MeshFilter under the lamp nodes) and glass.018 is NOT under the
    // lamp nodes (it lives on body_skin), so the original split loops
    // registered nothing (plainSegs=0, front indicators + rear hazard
    // never lit). Whole-material registration instead, same as Dawn: the
    // cloned glass.005 per side is the front segment (rest = ice DRL),
    // the cloned glass.021 per side is the rear segment (tail-driven).
    // glass.018 itself is handled by ApplyWraithTailLensFix (whole-visual
    // scan by base name), not here. Fleet's glass.021 hazard clone is orphaned (CarLights re-cloned the slot
    // after SetupHazards), so the CarLights segment is also what makes
    // the rear hazard visible.
    void SetupWraithSegments(List<Transform> headNodes)
    {
        foreach (var node in headNodes)
        {
            int side = SideOfNode(node);
            bool found = false;
            foreach (var rend in node.GetComponentsInChildren<Renderer>())
            {
                var mats = rend.materials;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null) continue;
                    if (!Vehicle.CleanMatName(mats[i]).Contains("glass.005")) continue;
                    var segMat = mats[i];
                    if (segMat.HasProperty("_Cull")) segMat.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
                    RegisterSegBase(segMat, side, rear: false, alsoTail: false, IceBlue * FaceLow, true, amberMul: 4f, headDrive: true);  // fix8b: amber x4 -- the lens is transparent @0.25, so the 1.0 boost renders at 0.25 and the indicator reads dim; x4 restores the opaque-lens effective level (1.0*4*0.25 = 1.0, no clip: albedo is blackened while lit)
                    Debug.Log($"CARLIGHTS wraith: front glass.005 segment registered (side={side}, whole guide)");
                    found = true;
                }
            }
            if (!found) Debug.Log($"CARLIGHTS wraith: front glass.005 NOT FOUND under {node.name} -- front indicator stays unlit");
        }
        foreach (var node in FindNodes("taillight_L", "taillight_R"))
        {
            int side = SideOfNode(node);
            bool found = false;
            foreach (var rend in node.GetComponentsInChildren<Renderer>())
            {
                var mats = rend.materials;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null) continue;
                    if (!Vehicle.CleanMatName(mats[i]).Contains("glass.021")) continue;
                    var segMat = mats[i];
                    if (segMat.HasProperty("_Cull")) segMat.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
                    RegisterSeg(segMat, side, rear: true, alsoTail: true);
                    Debug.Log($"CARLIGHTS wraith: rear glass.021 segment registered (side={side})");
                    found = true;
                }
            }
            if (!found) Debug.Log($"CARLIGHTS wraith: rear glass.021 NOT FOUND under {node.name} -- rear indicator falls back to Fleet only");
        }
    }

    // Dawn rear: emitter_ch1.007 strip, the part at |x| >= 0.605 (visual
    // space) becomes that side's indicator segment; it stays in the tail
    // set so run/brake red drive is unchanged and amber overrides it.
    //
    // NOTE (2026-12-10): the taillight meshes are SKINNED (no MeshFilter),
    // so the original split loop never executed. Whole-material
    // registration instead: the cloned emitter_ch1.007 per side is the
    // segment (tail-driven, so unlit it keeps the red run/brake drive).
    void SetupDawnSegments(List<Transform> tailNodes)
    {
        foreach (var node in tailNodes)
        {
            int side = SideOfNode(node);
            bool found = false;
            foreach (var rend in node.GetComponentsInChildren<Renderer>())
            {
                var mats = rend.materials;
                for (int i = 0; i < mats.Length; i++)
                {
                    if (mats[i] == null) continue;
                    if (!Vehicle.CleanMatName(mats[i]).Contains("emitter_ch1.007")) continue;
                    var segMat = mats[i];
                    // web R35: these prims ship with flipped winding, so the
                    // segment must render double-sided (three.js side =
                    // DoubleSide; Unity equivalent is culling off).
                    if (segMat.HasProperty("_Cull")) segMat.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
                    RegisterSeg(segMat, side, rear: true, alsoTail: true);
                    Debug.Log($"CARLIGHTS dawn: rear emitter_ch1.007 segment registered (side={side}, whole strip)");
                    found = true;
                }
            }
            if (!found) Debug.Log($"CARLIGHTS dawn: rear emitter_ch1.007 NOT FOUND under {node.name} -- rear indicator falls back to whole-material blink via hazard path");
        }
    }

    // Silvia FRONT segments (web R24): the Type-X bumper combination lamps
    // (material signals_typex, amber-textured triangles in two clusters
    // with a natural gap |x| < 0.41) -- NOT the closed pop-up headlight.
    // One mesh carries both sides; split by x sign at |x| >= 0.41. Web
    // regSeg base is (0x000000, 0): unlit the segment restores to black
    // emissive. (Fleet's hazard registration holds the whole signals_typex
    // material as one undivided front segment; GameMain routes Silvia
    // hazards through CarLights, so these side-split segments are the
    // live path and the Fleet entry stays dormant.)
    void SetupSilviaFrontSegments()
    {
        foreach (var mf in veh.visual.GetComponentsInChildren<MeshFilter>())
        {
            var rend = mf.GetComponent<Renderer>();
            if (rend == null || rend.sharedMaterials.Length != 1) continue;
            if (!Vehicle.CleanMatName(rend.sharedMaterial).ToLowerInvariant().Contains("signals_typex")) continue;
            var byKey = SplitMeshMulti(mf, rend, cen => cen.x >= 0.41f ? "L" : (cen.x <= -0.41f ? "R" : null), out bool ok);
            if (!ok || byKey == null) { Debug.Log("CARLIGHTS silvia: signals_typex front split failed -- front indicators fall back to the Fleet whole-material hazard entry"); continue; }
            if (byKey.TryGetValue("L", out var ml)) RegisterSegBase(ml, -1, rear: false, alsoTail: false, Color.black, false);
            if (byKey.TryGetValue("R", out var mr)) RegisterSegBase(mr, +1, rear: false, alsoTail: false, Color.black, false);
            Debug.Log("CARLIGHTS silvia: signals_typex front segments registered (split |x|>=0.41)");
        }
    }

    // Silvia rear: the WHOLE same-side kouki tail group is the segment --
    // triangles on the rear face (z <= -1.9, visual space) split by x sign.
    // Segment materials stay in the tail set (run/brake unchanged).
    void SetupSilviaRearSegments()
    {
        foreach (var mf in veh.visual.GetComponentsInChildren<MeshFilter>())
        {
            var rend = mf.GetComponent<Renderer>();
            if (rend == null || rend.sharedMaterials.Length != 1) continue;
            if (!Vehicle.CleanMatName(rend.sharedMaterial).ToLowerInvariant().Contains("kouki")) continue;
            var byKey = SplitMeshMulti(mf, rend, cen => cen.z <= -1.9f ? (cen.x >= 0f ? "L" : "R") : null, out bool ok);
            if (!ok) { Debug.Log("CARLIGHTS silvia: kouki split failed -- rear indicator falls back to whole-material blink via hazard path"); continue; }
            if (byKey != null)
            {
                if (byKey.TryGetValue("L", out var ml)) RegisterSeg(ml, -1, rear: true, alsoTail: true);
                if (byKey.TryGetValue("R", out var mr)) RegisterSeg(mr, +1, rear: true, alsoTail: true);
            }
        }
    }

    // M4 sweep: split every mesh carrying matName under the given nodes into
    // |x| tertiles (span measured on that mesh alone, visual space) and
    // register the three cloned materials centre -> out as a sweep group.
    void SweepSplit(List<Transform> nodes, string matName, bool rear)
    {
        foreach (var node in nodes)
        {
            int side = SideOfNode(node);
            string key = (side < 0 ? "L" : "R") + (rear ? "R" : "F");
            foreach (var mf in node.GetComponentsInChildren<MeshFilter>())
            {
                var rend = mf.GetComponent<Renderer>();
                if (rend == null) continue;
                // Locate matName's slot on this renderer. The M4 lamp
                // assemblies are multi-submesh / multi-material (DiagTool12:
                // drl = 10 slots, taillight = 9; MeshRenderer, readable
                // meshes) -- the original single-slot search never matched
                // them, so the M4 sweep silently registered zero segments.
                var mats = rend.sharedMaterials;
                int slot = -1;
                for (int i = 0; i < mats.Length; i++)
                    if (mats[i] != null && Vehicle.CleanMatName(mats[i]) == matName) { slot = i; break; }
                if (slot < 0) continue;

                var mesh = mf.sharedMesh;
                if (mesh == null || !mesh.isReadable)
                {
                    Debug.Log($"CARLIGHTS {veh.id}: {matName} mesh {mf.gameObject.name} missing or not readable -- sweep split skipped, whole band will blink");
                    RegisterWholeBandSeg(rend, slot, side, rear);
                    continue;
                }

                Dictionary<string, Material> byKey;
                bool ok;
                if (mats.Length == 1 && mesh.subMeshCount == 1)
                {
                    // single-submesh mesh: tertiles of the whole mesh's own
                    // |x| span, in visual space
                    float mn = float.MaxValue, mx = float.MinValue;
                    foreach (var vtx in mesh.vertices)
                    {
                        float ax = Mathf.Abs(ToVisual(mf.transform, vtx).x);
                        if (ax < mn) mn = ax;
                        if (ax > mx) mx = ax;
                    }
                    if (mx - mn < 1e-4f)
                    {
                        Debug.Log($"CARLIGHTS {veh.id}: {matName} mesh {mf.gameObject.name} has no |x| span -- sweep split skipped, whole band will blink");
                        RegisterWholeBandSeg(rend, slot, side, rear);
                        continue;
                    }
                    float c1 = mn + (mx - mn) / 3f, c2 = mn + 2f * (mx - mn) / 3f;
                    byKey = SplitMeshMulti(mf, rend, cen =>
                    {
                        float ax = Mathf.Abs(cen.x);
                        return ax < c1 ? "0" : (ax < c2 ? "1" : "2");
                    }, out ok);
                }
                else
                {
                    // multi-submesh assembly: split only matName's submesh,
                    // into tertiles of that submesh's own span
                    byKey = SplitSubmeshMulti(mf, rend, slot, out ok);
                }
                if (!ok || byKey == null)
                {
                    // split did not happen (mesh untouched): whole band blinks
                    Debug.Log($"CARLIGHTS {veh.id}: {matName} mesh {mf.gameObject.name} tertile split failed -- whole band will blink instead of sweeping");
                    RegisterWholeBandSeg(rend, slot, side, rear);
                    continue;
                }
                if (byKey.Count == 1)
                {
                    // split happened but only one band exists: that band is a
                    // plain blinking segment; the rest of the mesh keeps its
                    // collected material (tail drive for rear, base for front).
                    Debug.Log($"CARLIGHTS {veh.id}: {matName} mesh {mf.gameObject.name} tertile split produced a single band -- it will blink as one segment, no sweep");
                    foreach (var kv in byKey)
                    {
                        RegisterSeg(kv.Value, side, rear, alsoTail: rear);
                    }
                    continue;
                }
                if (byKey.Count < 3)
                    Debug.Log($"CARLIGHTS {veh.id}: {matName} mesh {mf.gameObject.name} tertile split produced {byKey.Count}/3 bands -- partial sweep over the bands that exist");
                if (!sweep.TryGetValue(key, out var list)) { list = new List<Seg>(); sweep[key] = list; }
                foreach (var k in new[] { "0", "1", "2" })
                {
                    if (!byKey.TryGetValue(k, out var segMat)) continue;
                    // LDR-safe amber (2026-12-10, run24): the web 3.6 boost
                    // clips the strip CORE to pale yellow-white in the
                    // player (f05->f18 changed 9 px, all (255,255,~224);
                    // rear r05->r17 changed 594 px to (255,255,~110)). The
                    // editor close-up "39->78 px" that justified keeping 3.6
                    // was only the strip's EDGES -- the core was always pale
                    // (mean 254.7,251.3,180.8). Same disease as the Dawn
                    // front, same cure: boost 1.0 + blackened albedo.
                    var seg = MakeSeg(segMat, side, rear, rear, ldrSafe: true);
                    seg.headDrive = !rear;   // M4 front brow rests on the face ladder, rear strip on tail drive
                    list.Add(seg);
                    if (rear) AddTailMat(segMat); // rear sweep segments stay in the tail set (web rule)
                }
            }
        }
    }

    // =====================================================================
    //  Physical lights: 2 headlamp SpotLights + 1 red tail PointLight.
    //  Defect round 2026-12-11: anchored on the lamp FACE (front surface
    //  of the lamp-node bounds, not the buried bounds centre) and
    //  parented under veh.visual, so pitch / roll / drift slip written
    //  to the visual carry the beam with the lamp mesh. The old root
    //  parent only yawed: braking nod, cornering roll and up to ~43 deg
    //  of drift slip moved the lamp but not the light.
    // =====================================================================
    // X5 physical lights (web: headLight SpotLight @(0,0.80,0.83)
    // day200/night320 angle0.44 target(0,-1,12); aux spot in steer
    // frame (0,0.662,1.1) -- ahead of the fender tip so the lamp
    // housings do not blow out -- night360/day0 angle0.23 target
    // (0,0,18), plus a volumetric cone on non-mobile only: the web
    // build disables it on phones after a black-screen-centre bug,
    // so Android never builds the cone). Unity intensities are
    // legacy-pipeline calibrations, ratio day:night kept ~1:1.6.
    void BuildX5Lights()
    {
        EnsureCookies();
        Light MakeSpot(string name, Transform parent, Vector3 rootLocalPos, Vector3 rootLocalTarget,
                       float angleDeg, float range, Color color, bool cookie)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.position = veh.root.TransformPoint(rootLocalPos);
            var tgt = veh.root.TransformPoint(rootLocalTarget);
            go.transform.rotation = Quaternion.LookRotation((tgt - go.transform.position).normalized, veh.root.up);
            var sp = go.AddComponent<Light>();
            sp.type = LightType.Spot;
            sp.color = color;
            sp.spotAngle = angleDeg;
            sp.innerSpotAngle = angleDeg * 0.6f;
            sp.range = range;
            sp.intensity = 0f;
            sp.enabled = false;
            sp.shadows = LightShadows.None;
            sp.renderMode = LightRenderMode.ForcePixel;
            if (cookie) sp.cookie = lowCookie;
            return sp;
        }
        x5MainSpot = MakeSpot("X5_MainSpot", veh.visual,
            new Vector3(0f, 0.80f, 0.83f), new Vector3(0f, -1.0f, 12f),
            50f, 30f, new Color(0.918f, 0.957f, 1f), true);        // 0xeaf4ff
        var steerParent = veh.steerNode != null ? veh.steerNode : veh.visual;
        x5AuxSpot = MakeSpot("X5_AuxSpot", steerParent,
            new Vector3(0f, 0.662f, 1.1f), new Vector3(0f, 0f, 18f),
            26f, 30f, new Color(0.863f, 0.925f, 1f), false);       // 0xdcebff
        spotAnchorRoot.Add(new Vector3(0f, 0.80f, 0.83f));
        BuildPoolDecal(new List<Vector3> { new Vector3(0f, 0.80f, 0.83f) }, Vector3.forward);
        if (!Application.isMobilePlatform)
        {
            // Cone r0.42 len3.4 from the aux lamps forward, additive.
            var cone = new GameObject("X5_BeamCone");
            cone.transform.SetParent(steerParent, false);
            cone.transform.position = veh.root.TransformPoint(new Vector3(0f, 0.662f, 0.72f));
            cone.transform.rotation = veh.root.rotation;
            var mesh = new Mesh { name = "X5BeamCone" };
            const int seg = 24;
            var verts = new List<Vector3> { Vector3.zero };
            var tris = new List<int>();
            for (int i = 0; i < seg; i++)
            {
                float a = i / (float)seg * Mathf.PI * 2f;
                verts.Add(new Vector3(Mathf.Cos(a) * 0.42f, Mathf.Sin(a) * 0.42f, 3.4f));
            }
            for (int i = 0; i < seg; i++)
            {
                tris.Add(0); tris.Add(1 + (i + 1) % seg); tris.Add(1 + i);
            }
            mesh.SetVertices(verts); mesh.SetTriangles(tris, 0); mesh.RecalculateBounds();
            cone.AddComponent<MeshFilter>().sharedMesh = mesh;
            var rend = cone.AddComponent<MeshRenderer>();
            rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            rend.receiveShadows = false;
            var m = new Material(Shader.Find("Standard"));
            m.SetFloat("_Mode", 3f);
            m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
            m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.One);
            m.SetInt("_ZWrite", 0);
            m.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
            m.EnableKeyword("_ALPHABLEND_ON");
            m.EnableKeyword("_EMISSION");
            m.SetColor("_Color", new Color(0.75f, 0.85f, 1f, 0.05f));
            m.SetColor("_EmissionColor", new Color(0.75f, 0.85f, 1f) * 0.35f);
            m.renderQueue = 3000;
            rend.material = m;
            cone.SetActive(false);
            x5BeamCone = cone;
        }
        Debug.Log($"CARLIGHTS X5 lights: main@{(x5MainSpot != null ? x5MainSpot.transform.position.ToString() : "null")} auxParent={steerParent.name} cone={(x5BeamCone != null)} mobile={Application.isMobilePlatform}");
    }

    void BuildPhysicalLights()
    {
        if (veh.id == "moto_ev" && isX5) { BuildX5Lights(); return; }
        var headNodes = (veh.id == "m4" || veh.id == "moto_ev") ? FindNodes("drl_L", "drl_R")
                      : veh.id == "silvia" ? FindNodes("headlight_C")
                      : FindNodes("headlight_L", "headlight_R");
        var tailNodes = (veh.id == "wraith" || veh.id == "dawn") ? FindNodes("taillight_L", "taillight_R", "taillight_C")
                      : FindNodes("taillight_L", "taillight_R");

        // forward / right in ROOT-local space (noseLocal is visual-local)
        Vector3 fwdRoot = veh.root.InverseTransformDirection(veh.visual.TransformDirection(veh.noseLocal));
        fwdRoot.y = 0f;
        if (fwdRoot.sqrMagnitude < 1e-6f) fwdRoot = Vector3.forward; else fwdRoot.Normalize();
        Vector3 rightRoot = Vector3.Cross(Vector3.up, fwdRoot).normalized;

        // A non-uniform visual scale would shear the spot cone; the
        // prefabs ship scale 1, but log it so the bench can assert it
        // instead of assuming (research 1.5A).
        Vector3 vs = veh.visual.lossyScale;
        if (Mathf.Abs(vs.x - 1f) > 0.01f || Mathf.Abs(vs.y - 1f) > 0.01f || Mathf.Abs(vs.z - 1f) > 0.01f)
            Debug.LogWarning($"CARLIGHTS {veh.id}: visual lossyScale={vs} != 1 -- spot cone under visual may shear");

        var anchors = new List<Vector3>();
        foreach (var n in headNodes)
            if (NodeFaceAnchorRootLocal(n, fwdRoot, front: true, out var c)) anchors.Add(c);
        if (anchors.Count == 1 && veh.id == "silvia")
        {
            // single centre assembly (headlight_C): still two spots, offset
            // either side of the assembly face centre along the right axis.
            var c0 = anchors[0];
            anchors[0] = c0 - rightRoot * 0.30f;
            anchors.Add(c0 + rightRoot * 0.30f);
            Debug.Log("CARLIGHTS silvia: single headlight_C assembly -- two SpotLights offset +/-0.30 m from its face centre");
        }
        if (anchors.Count == 0) Debug.Log($"CARLIGHTS {veh.id}: no headlamp node bounds -- SpotLights not created");
        Debug.Log($"CARLIGHTS {veh.id}: spot face anchors (root-local) [{string.Join(" ", anchors)}] fwdRoot={fwdRoot} visualScale={vs}");
        EnsureCookies();
        for (int i = 0; i < anchors.Count && i < 2; i++)
        {
            var p = anchors[i];
            var go = new GameObject(i == 0 ? "CarLight_Spot_L" : "CarLight_Spot_R");
            // Parent under the VISUAL (body pose), placing via world-space
            // conversion so the anchor lands on the lamp face whatever
            // base rotation/offset the visual carries at setup time.
            go.transform.SetParent(veh.visual, false);
            go.transform.position = veh.root.TransformPoint(p);
            // Low-beam aim: axis ~0.9 deg down (drop 0.19 m @12 m, ECE
            // cutoff declination is ~1%) and only 0.10 m outward @12 m
            // (was 0.42: the pools sat in the neighbouring lanes and the
            // cone's upper half raked the facades). The cookie cutoff
            // sits on the axis, so the lit region ends at lamp height
            // on a wall ahead -- facades above the lamp get no low beam.
            float outSign = Mathf.Sign(Vector3.Dot(p, rightRoot));
            if (outSign == 0f) outSign = i == 0 ? -1f : 1f;
            float drop = Mathf.Clamp(p.y * 0.28f, 0.14f, 0.22f);
            Vector3 dirRoot = fwdRoot * 12f + rightRoot * (outSign * 0.10f) + Vector3.down * drop;
            Quaternion aimWorld = veh.root.rotation * Quaternion.LookRotation(dirRoot.normalized, Vector3.up);
            go.transform.rotation = aimWorld;
            var sp = go.AddComponent<Light>();
            sp.type = LightType.Spot;
            sp.color = SpotColor;
            sp.spotAngle = LowAngle;
            sp.innerSpotAngle = LowAngle * LowInnerRatio;
            sp.range = LowRange;
            sp.intensity = 0f;      // driven by SetState
            sp.enabled = false;     // parked cars hold no pixel-light slot
            sp.shadows = LightShadows.None;   // two shadow spots are not phone-affordable; face anchor + cutoff remove most leak
            sp.renderMode = LightRenderMode.ForcePixel;   // Auto dropped spots to vertex light on low tiers (moto P4 proof); all five cars now
            sp.cookie = lowCookie;
            spots.Add(sp);
            spotBaseRot.Add(go.transform.localRotation);
            spotAnchorRoot.Add(p);
        }

        BuildPoolDecal(anchors, fwdRoot);
        if (veh.id == "moto_ev") return;   // spots only, no tail point
        var tAnchors = new List<Vector3>();
        foreach (var n in tailNodes)
            if (NodeFaceAnchorRootLocal(n, fwdRoot, front: false, out var c)) tAnchors.Add(c);
        if (tAnchors.Count > 0)
        {
            var c = Vector3.zero;
            foreach (var a in tAnchors) c += a;
            c /= tAnchors.Count;
            var go = new GameObject("CarLight_TailPoint");
            go.transform.SetParent(veh.visual, false);
            go.transform.position = veh.root.TransformPoint(c);
            tailPoint = go.AddComponent<Light>();
            tailPoint.type = LightType.Point;
            tailPoint.color = TailRed;
            tailPoint.range = 4f;   // fix8: 7 m reached the front grille
                                    // and dyed it pink; 4 m covers the rear
                                    // ground halo but not the grille. The
                                    // anchor now sits just behind the tail
                                    // face, so even less reaches the body.
            tailPoint.intensity = 0f; // driven by SetState
            tailPoint.enabled = false;
            tailPoint.shadows = LightShadows.None;
        }
        else Debug.Log($"CARLIGHTS {veh.id}: no tail node bounds -- tail PointLight not created");
    }

    // =====================================================================
    //  Dedicated indicator chips (2026-12-14 真机反馈: 左转/右转/双闪
    //  pressed, nothing lit on the M4). The model-material route above
    //  depends on runtime mesh splits that need Read/Write meshes
    //  (m4.fbx / silvia.fbx import with isReadable 0, so on the APK the
    //  M4 sweep and the Silvia signals split fall back) and on material
    //  slots surviving later material reassignments. Every drivable
    //  vehicle now also carries small amber lamp chips at the real
    //  indicator positions -- front outer-lower corner of each headlamp
    //  unit, outer edge of each tail lamp (cars); front stalks either
    //  side of the headlamp and, if the model has no amber boxes, the
    //  tail (moto) -- drawn with an unlit shader (always included), so
    //  they render amber in any light, plus one small amber point light
    //  per chip on the driven vehicle only (range 2 m, no shadows).
    //  Chip renderers are disabled while dark, so the stock look is
    //  unchanged between flashes and on parked cars.
    // =====================================================================
    class IndChip { public GameObject go; public Renderer r; public Light lt; public int side; public bool rear; }
    readonly List<IndChip> chips = new List<IndChip>();
    static Material chipMat;
    static Mesh chipMesh;
    public int ChipCount { get { return chips.Count; } }
    public int ChipsLit { get; private set; }
    public int ChipLightsOn { get; private set; }
    public const float ChipLightRange = 2.0f;
    public const float ChipLightIntensity = 1.1f;

    static Material ChipMaterial()
    {
        if (chipMat != null) return chipMat;
        var sh = Shader.Find("Custom/LampUnlit");
        if (sh == null) sh = Shader.Find("Sprites/Default");
        if (sh == null) sh = Shader.Find("Standard");
        chipMat = new Material(sh) { name = "IndicatorChip" };
        var amber = new Color(1.0f, 0.55f, 0.06f, 1f);   // LDR-saturated amber (ECE amber chromaticity)
        if (chipMat.HasProperty("_Color")) chipMat.SetColor("_Color", amber);
        if (chipMat.HasProperty("_EmissionColor"))
        {
            chipMat.EnableKeyword("_EMISSION");
            chipMat.SetColor("_EmissionColor", amber * 1.5f);
        }
        return chipMat;
    }

    static Mesh ChipMesh()
    {
        if (chipMesh != null) return chipMesh;
        // built-in 24-vertex unit cube (12 tris), scaled per chip
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        chipMesh = go.GetComponent<MeshFilter>().sharedMesh;
        Object.DestroyImmediate(go);   // its BoxCollider must not live a frame at the origin
        return chipMesh;
    }

    // Root-local extents of a renderer set, projected on (right, up, fwd).
    static bool ExtentsRoot(Transform root, IEnumerable<Renderer> rends, Vector3 rightRoot, Vector3 fwdRoot,
                            out Vector3 mn, out Vector3 mx)
    {
        mn = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        mx = new Vector3(float.MinValue, float.MinValue, float.MinValue);
        bool any = false;
        foreach (var r in rends)
        {
            if (r == null) continue;
            var b = r.bounds;
            if (b.size.sqrMagnitude < 1e-8f) continue;
            for (int i = 0; i < 8; i++)
            {
                var c = new Vector3((i & 1) == 0 ? b.min.x : b.max.x, (i & 2) == 0 ? b.min.y : b.max.y, (i & 4) == 0 ? b.min.z : b.max.z);
                var l = root.InverseTransformPoint(c);
                var q = new Vector3(Vector3.Dot(l, rightRoot), l.y, Vector3.Dot(l, fwdRoot));
                mn = Vector3.Min(mn, q); mx = Vector3.Max(mx, q);
                any = true;
            }
        }
        return any;
    }

    void BuildIndicatorChips()
    {
        if (veh == null || veh.visual == null || veh.root == null) return;
        Vector3 fwdRoot = veh.root.InverseTransformDirection(veh.visual.TransformDirection(veh.noseLocal));
        fwdRoot.y = 0f;
        if (fwdRoot.sqrMagnitude < 1e-6f) fwdRoot = Vector3.forward; else fwdRoot.Normalize();
        Vector3 rightRoot = Vector3.Cross(Vector3.up, fwdRoot).normalized;
        bool moto = veh.isMoto || veh.id == "moto_ev";
        // (side, rear, position (right, up, fwd) in root-local projected axes, size)
        var specs = new List<KeyValuePair<Vector4, Vector3>>();   // x=right y=up z=fwd w=side ; value = size, rear in sign of size.z? kept separately
        var rearFlags = new List<bool>();
        void Add(int side, bool rear, Vector3 rufPos, Vector3 size)
        {
            specs.Add(new KeyValuePair<Vector4, Vector3>(new Vector4(rufPos.x, rufPos.y, rufPos.z, side), size));
            rearFlags.Add(rear);
        }
        var all = veh.visual.GetComponentsInChildren<Renderer>();
        ExtentsRoot(veh.root, all, rightRoot, fwdRoot, out var bodyMn, out var bodyMx);
        if (moto)
        {
            var sz = new Vector3(0.07f, 0.045f, 0.05f);
            // front: stalk lamps either side of the headlamp, a little lower
            Vector3 head;
            if (spotAnchorRoot.Count > 0)
            {
                var a = Vector3.zero; foreach (var p in spotAnchorRoot) a += p; a /= spotAnchorRoot.Count;
                head = new Vector3(Vector3.Dot(a, rightRoot), a.y, Vector3.Dot(a, fwdRoot));
            }
            else head = new Vector3(0f, Mathf.Lerp(bodyMn.y, bodyMx.y, 0.6f), bodyMx.z - 0.05f);
            for (int s = -1; s <= 1; s += 2)
                Add(s, false, new Vector3(head.x + s * 0.17f, head.y - 0.06f, head.z - 0.04f), sz);
            bool hasAmber = Vehicle.FindDeep(veh.visual, "amber_RL") != null || Vehicle.FindDeep(veh.visual, "amber_RR") != null;
            if (!hasAmber)
            {
                var tail = FindNodesQuiet("taillight_L", "taillight_R", "tail_grad");
                Vector3 tp;
                if (tail.Count > 0 && ExtentsRoot(veh.root, RendsUnder(tail), rightRoot, fwdRoot, out var tmn, out var tmx))
                    tp = new Vector3(0.5f * (tmn.x + tmx.x), 0.5f * (tmn.y + tmx.y), tmn.z + 0.02f);
                else tp = new Vector3(0f, Mathf.Lerp(bodyMn.y, bodyMx.y, 0.55f), bodyMn.z + 0.05f);
                for (int s = -1; s <= 1; s += 2)
                    Add(s, true, new Vector3(tp.x + s * 0.14f, tp.y, tp.z), sz);
            }
        }
        else
        {
            var sz = new Vector3(0.12f, 0.045f, 0.024f);
            // FRONT sources
            List<Transform> fNodes = veh.id == "m4" ? FindNodesQuiet("drl_L", "drl_R")
                                   : veh.id == "silvia" ? new List<Transform>()
                                   : FindNodesQuiet("headlight_L", "headlight_R");
            var fCentre = new List<Renderer>();
            if (veh.id == "silvia")
            {
                // S13: amber signal lamps in the bumper corners (signals_typex)
                foreach (var r in all)
                    foreach (var m in r.sharedMaterials)
                        if (m != null && Vehicle.CleanMatName(m).Contains("signals")) { fCentre.Add(r); break; }
                if (fCentre.Count == 0) fCentre.AddRange(RendsUnder(FindNodesQuiet("headlight_C")));
            }
            AddCornerChips(fNodes, fCentre, false, sz, rightRoot, fwdRoot, bodyMn, bodyMx, Add);
            // REAR sources
            var rNodes = FindNodesQuiet("taillight_L", "taillight_R");
            AddCornerChips(rNodes, new List<Renderer>(), true, sz, rightRoot, fwdRoot, bodyMn, bodyMx, Add);
        }
        var mat = ChipMaterial(); var mesh = ChipMesh();
        for (int i = 0; i < specs.Count; i++)
        {
            var q = specs[i].Key; var size = specs[i].Value; bool rear = rearFlags[i]; int side = (int)q.w;
            Vector3 pRoot = rightRoot * q.x + Vector3.up * q.y + fwdRoot * q.z;
            var go = new GameObject("IndChip_" + (side < 0 ? "L" : "R") + (rear ? "R" : "F"));
            go.transform.SetParent(veh.visual, false);
            go.transform.position = veh.root.TransformPoint(pRoot);
            go.transform.rotation = veh.root.rotation * Quaternion.LookRotation(rear ? -fwdRoot : fwdRoot, Vector3.up);
            var ls = veh.visual.lossyScale;
            go.transform.localScale = new Vector3(size.x / Mathf.Max(1e-3f, ls.x), size.y / Mathf.Max(1e-3f, ls.y), size.z / Mathf.Max(1e-3f, ls.z));
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            mr.enabled = false;
            // amber glow on the body/ground next to the lamp
            var lgo = new GameObject("IndChipLight");
            lgo.transform.SetParent(veh.visual, false);
            lgo.transform.position = veh.root.TransformPoint(pRoot + (rear ? -fwdRoot : fwdRoot) * 0.12f);
            var lt = lgo.AddComponent<Light>();
            lt.type = LightType.Point;
            lt.color = new Color(1.0f, 0.55f, 0.10f);
            lt.range = ChipLightRange;
            lt.intensity = ChipLightIntensity;
            lt.shadows = LightShadows.None;
            lt.renderMode = LightRenderMode.Auto;
            lt.enabled = false;
            chips.Add(new IndChip { go = go, r = mr, lt = lt, side = side, rear = rear });
            Debug.Log($"CARLIGHTS {veh.id}: indicator chip {go.name} rootLocal={pRoot} size={size}");
        }
    }

    void AddCornerChips(List<Transform> sideNodes, List<Renderer> centreRends, bool rear, Vector3 sz,
                        Vector3 rightRoot, Vector3 fwdRoot, Vector3 bodyMn, Vector3 bodyMx, System.Action<int, bool, Vector3, Vector3> add)
    {
        int made = 0;
        // per-side lamp units: outer part of the unit, lower third (front)
        foreach (var n in sideNodes)
        {
            int side = SideOfNode(n);
            if (!ExtentsRoot(veh.root, n.GetComponentsInChildren<Renderer>(), rightRoot, fwdRoot, out var mn, out var mx)) continue;
            if (side == 0) side = (mn.x + mx.x) < 0f ? -1 : 1;
            float outer = side < 0 ? mn.x : mx.x;
            float w = mx.x - mn.x;
            float x = w > sz.x + 0.04f ? outer - side * (0.5f * sz.x + 0.02f) : 0.5f * (mn.x + mx.x);
            float y = rear ? 0.5f * (mn.y + mx.y) : Mathf.Lerp(mn.y, mx.y, 0.30f);
            float z = rear ? mn.z + 0.5f * sz.z - 0.004f : mx.z - 0.5f * sz.z + 0.004f;
            add(side, rear, new Vector3(x, y, z), sz);
            made++;
        }
        if (made == 0 && centreRends.Count > 0
            && ExtentsRoot(veh.root, centreRends, rightRoot, fwdRoot, out var cmn, out var cmx))
        {
            // one assembly spanning both sides: a chip at each outer end
            for (int s = -1; s <= 1; s += 2)
            {
                float outer = s < 0 ? cmn.x : cmx.x;
                float y = 0.5f * (cmn.y + cmx.y);
                float z = rear ? cmn.z + 0.5f * sz.z - 0.004f : cmx.z - 0.5f * sz.z + 0.004f;
                add(s, rear, new Vector3(outer - s * (0.5f * sz.x + 0.03f), y, z), sz);
                made++;
            }
        }
        if (made == 0 && bodyMx.x > bodyMn.x)
        {
            // no lamp nodes: body-bounds corners at typical lamp heights
            Debug.Log($"CARLIGHTS {veh.id}: no {(rear ? "tail" : "head")} lamp nodes -- indicator chips on body corners");
            for (int s = -1; s <= 1; s += 2)
            {
                float outer = s < 0 ? bodyMn.x : bodyMx.x;
                float y = bodyMn.y + (rear ? 0.85f : 0.65f);
                float z = rear ? bodyMn.z + 0.5f * sz.z + 0.01f : bodyMx.z - 0.5f * sz.z - 0.01f;
                add(s, rear, new Vector3(outer - s * 0.18f, y, z), sz);
            }
        }
    }

    List<Transform> FindNodesQuiet(params string[] names)
    {
        var outp = new List<Transform>();
        foreach (var n in names) { var t = Vehicle.FindDeep(veh.visual, n); if (t != null) outp.Add(t); }
        return outp;
    }
    static List<Renderer> RendsUnder(List<Transform> nodes)
    {
        var l = new List<Renderer>();
        foreach (var n in nodes) l.AddRange(n.GetComponentsInChildren<Renderer>());
        return l;
    }

    // Every frame from GameMain.TickCarLights, independent of `active`
    // (an inert lamp set still flashes its chips). lightsAllowed: the
    // amber point lights only on the vehicle being driven / benched.
    public void TickIndicatorChips(int indicator, bool hazard, float t, bool lightsAllowed)
    {
        int lit = 0, lon = 0;
        foreach (var c in chips)
        {
            if (c.r == null) continue;
            bool on = (hazard || (indicator != 0 && indicator == c.side)) && IndicatorPhaseLit(t, c.rear);
            if (c.r.enabled != on) c.r.enabled = on;
            bool lo = on && lightsAllowed;
            if (c.lt != null && c.lt.enabled != lo) c.lt.enabled = lo;
            if (on) lit++;
            if (lo) lon++;
        }
        ChipsLit = lit; ChipLightsOn = lon;
    }

    public string ChipProbe()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var c in chips)
            if (c.go != null)
                sb.Append($"{c.go.name}@{veh.root.InverseTransformPoint(c.go.transform.position)}:{(c.r.enabled ? "ON" : "off")} ");
        return sb.ToString();
    }

    // ---- beam-shape cookies (procedural, shared by all five cars) ----
    // Built-in pipeline spot cookie: the texture is projected across the
    // outer cone, centre = beam axis, texture up = light up (the aim
    // LookRotation keeps light up near world up, and the visual parent
    // rolls it with the body, so the cutoff rolls with the car like a
    // real lamp). Alpha AND rgb carry the value (spot cookies read
    // alpha in the built-in pipeline; rgb is belt-and-braces).
    // Low beam: hard-ish cutoff on the axis -- upper half black, hotspot
    // just below the cutoff, wide horizontal spread. This is the piece
    // a round cone can never do, and it is what keeps facades dark.
    // High beam: centre hotspot, no cutoff, narrower cone (HighAngle).
    static Texture2D lowCookie, highCookie;
    static void EnsureCookies()
    {
        if (lowCookie != null && highCookie != null) return;
        lowCookie = MakeCookie(high: false);
        highCookie = MakeCookie(high: true);
    }

    // GLSL-style smoothstep. Mathf.SmoothStep(from,to,t) is a different
    // function (lerp between from/to by t): the original cookie code
    // used it as GLSL, so the "cutoff" only varied 0.98 -> 0.90 across
    // the whole cookie and facade protection was really cone geometry
    // (pool round 2026-12-11, found via the pool decal alpha ~0).
    static float Smooth01(float a, float b, float x)
    {
        float t = Mathf.Clamp01((x - a) / (b - a));
        return t * t * (3f - 2f * t);
    }

    static Texture2D MakeCookie(bool high)
    {
        const int S = 256;
        var tex = new Texture2D(S, S, TextureFormat.RGBA32, mipChain: true);
        tex.name = high ? "CarLightCookieHigh" : "CarLightCookieLow";
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;
        var px = new Color32[S * S];
        for (int y = 0; y < S; y++)
        {
            float v = ((y + 0.5f) / S) * 2f - 1f;   // -1 bottom .. +1 top (light-up)
            for (int x = 0; x < S; x++)
            {
                float u = ((x + 0.5f) / S) * 2f - 1f;
                float r2 = u * u + v * v;
                // cone-edge falloff, shared: full inside r 0.55, zero at
                // r 1. The 0.45 factor preserves the centre brightness
                // the bench calibration was measured at (the old
                // Mathf.SmoothStep misuse capped edge at 0.45 there);
                // fixing the semantics without it would double every
                // spot and worsen the high-beam building-edge strip.
                float edge = 0.45f * (1f - Smooth01(0.55f, 1.0f, Mathf.Sqrt(r2)));
                float b;
                if (high)
                {
                    // Pool round: skirt trimmed 0.30 -> 0.18 (the wide
                    // skirt was the building-edge bright strip in the
                    // high frames, +5..12/255); hotspot carries it.
                    float hot = Mathf.Exp(-((u / 0.34f) * (u / 0.34f) + (v / 0.45f) * (v / 0.45f)));
                    float skirt = Mathf.Exp(-((u / 0.50f) * (u / 0.50f) + (v / 0.90f) * (v / 0.90f)));
                    b = edge * (0.95f * hot + 0.12f * skirt);
                }
                else
                {
                    // cutoff: lit at/below v=0.02, fully dark by v=0.10
                    // (~2 deg above the axis at LowAngle 40) -- a soft
                    // edge so the cutoff line does not alias, but no
                    // meaningful light reaches facade height.
                    float cut = 1f - Smooth01(0.02f, 0.10f, v);
                    // Pool round: hotspot lowered -0.18 -> -0.28 so it
                    // lands on nearer road (larger NdotL/falloff)
                    // instead of 8 m out where grazing incidence kills
                    // it; cutoff itself untouched, facades stay dark.
                    float dv = (v + 0.28f) / 0.42f;          // hotspot below cutoff
                    float vert = 0.18f + 0.82f * Mathf.Exp(-dv * dv);
                    float horiz = 0.35f + 0.65f * Mathf.Exp(-(u / 0.62f) * (u / 0.62f));
                    b = edge * cut * vert * horiz;
                }
                byte g = (byte)Mathf.RoundToInt(Mathf.Clamp01(b) * 255f);
                px[y * S + x] = new Color32(g, g, g, g);
            }
        }
        tex.SetPixels32(px);
        tex.Apply(updateMipmaps: true);
        return tex;
    }

    // ---- ground pool decal (pool round 2026-12-11) ----
    // Why a decal: measured chase diff at low 0.45 was max ~1/255
    // (best-cell mean ~0.4); grazing NdotL on the road + range falloff
    // + bright day ground make a +4/255 mean pool need ~x10 spot
    // intensity, which blows the wall hotspot and whitens lower
    // facades -- exactly what the user banned. The decal is a flat
    // additive quad on the road ahead of the bumper: visible pool
    // shape in daylight, zero facade contribution by construction.
    // Tradeoffs (accepted, minimal): flat at root ground height, so
    // on a crest the far end clips into the road (pool shortens,
    // natural) and downhill it can float a few cm (soft alpha, hard
    // to read from chase height); it brightens whatever flat surface
    // is under it (road markings, the car's own shadow edge) like
    // real light does; depth test stays ON so walls/other cars
    // occlude it and it never paints a facade. Length/alpha switch
    // low vs high in SetState (high = longer, brighter, narrower).
    static Texture2D poolTex;
    static Texture2D MakePoolTexture()
    {
        if (poolTex != null) return poolTex;
        const int S = 256;
        var tex = new Texture2D(S, S, TextureFormat.RGBA32, mipChain: true);
        tex.name = "CarLightPoolDecal";
        tex.wrapMode = TextureWrapMode.Clamp;
        tex.filterMode = FilterMode.Bilinear;
        var px = new Color32[S * S];
        for (int y = 0; y < S; y++)
        {
            float v = (y + 0.5f) / S;              // 0 at bumper .. 1 far end
            for (int x = 0; x < S; x++)
            {
                float u = ((x + 0.5f) / S) * 2f - 1f;   // -1..1 across
                // twin lobes near the lamps merging into one pool,
                // widening with distance like a real beam footprint
                float sig = 0.20f + 0.22f * v;
                float lobeL = Mathf.Exp(-((u + 0.20f) * (u + 0.20f)) / (sig * sig));
                float lobeR = Mathf.Exp(-((u - 0.20f) * (u - 0.20f)) / (sig * sig));
                float lat = Mathf.Max(lobeL, lobeR) * 0.85f
                          + 0.35f * Mathf.Exp(-(u * u) / ((sig * 1.6f) * (sig * 1.6f)));
                // longitudinal: quick rise off the bumper, long decay,
                // soft far tip
                float lon = Smooth01(0f, 0.10f, v)
                          * Mathf.Exp(-v * 1.15f)
                          * (1f - Smooth01(0.88f, 1f, v));
                float b = Mathf.Clamp01(lat * lon * 1.15f);
                // rgb white (emission map), alpha carries the shape
                px[y * S + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(b * 255f));
            }
        }
        tex.SetPixels32(px);
        tex.Apply(updateMipmaps: true);
        poolTex = tex;
        return tex;
    }

    void BuildPoolDecal(List<Vector3> anchors, Vector3 fwdRoot)
    {
        if (anchors.Count == 0) return;
        float front = float.MinValue;
        foreach (var a in anchors) front = Mathf.Max(front, Vector3.Dot(a, fwdRoot));
        poolWidth = veh.id == "moto_ev" ? 1.8f : 3.4f;
        var go = new GameObject("CarLight_PoolDecal");
        go.transform.SetParent(veh.root, false);
        go.transform.localPosition = fwdRoot * (front - 0.20f) + Vector3.up * 0.035f;
        go.transform.localRotation = Quaternion.LookRotation(fwdRoot, Vector3.up);
        go.transform.localScale = new Vector3(poolWidth, 1f, 9.0f);
        var mesh = new Mesh { name = "CarLightPoolQuad" };
        mesh.vertices = new[]
        {
            new Vector3(-0.5f, 0f, 0f), new Vector3(0.5f, 0f, 0f),
            new Vector3(0.5f, 0f, 1f), new Vector3(-0.5f, 0f, 1f),
        };
        mesh.uv = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) };
        mesh.normals = new[] { Vector3.up, Vector3.up, Vector3.up, Vector3.up };
        mesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
        mesh.RecalculateBounds();
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        var rend = go.AddComponent<MeshRenderer>();
        rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        rend.receiveShadows = false;
        var m = new Material(Shader.Find("Standard"));
        m.SetFloat("_Mode", 3f);   // transparent
        m.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        m.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.One);   // additive: pool adds light, never darkens
        m.SetInt("_ZWrite", 0);
        m.SetInt("_Cull", (int)UnityEngine.Rendering.CullMode.Off);
        m.DisableKeyword("_ALPHATEST_ON");
        m.EnableKeyword("_ALPHABLEND_ON");
        m.EnableKeyword("_EMISSION");
        m.renderQueue = 3000;
        var tex = MakePoolTexture();
        m.SetTexture("_MainTex", tex);
        m.SetTexture("_EmissionMap", tex);
        m.SetColor("_Color", new Color(0f, 0f, 0f, PoolAlphaLow));
        m.SetColor("_EmissionColor", new Color(0.82f, 0.90f, 1.0f));
        m.SetFloat("_Glossiness", 0f);
        m.SetFloat("_Metallic", 0f);
        rend.material = m;
        poolDecal = go; poolMat = m;
        go.SetActive(false);   // SetState lights it with low/high only
        Debug.Log($"CARLIGHTS {veh.id}: pool decal built front={front:F2} width={poolWidth:F1} (additive, depth-test on, off/drl hidden)");
    }

    // =====================================================================
    //  Per-frame state
    // =====================================================================
    // drlOn: daytime running lights (head self-emissive lift + tail run level)
    // lowBeamOn: physical SpotLights on (+ head lift, + tail run level)
    // Bench probe: the shipped emission of the first head / tail / brake
    // material (numeric cross-check for the pixel evidence in bench_cars).
    // Bench probe (P4): live SpotLight state, so high vs low is a
    // number in the log as well as a pool in the frame.
    public string SpotProbe()
    {
        if (isX5)
            return $"x5 mainInt={(x5MainSpot != null ? x5MainSpot.intensity : -1f):F2} mainEn={(x5MainSpot != null && x5MainSpot.enabled)} mainPos={(x5MainSpot != null ? x5MainSpot.transform.position.ToString() : "null")} auxInt={(x5AuxSpot != null ? x5AuxSpot.intensity : -1f):F2} auxEn={(x5AuxSpot != null && x5AuxSpot.enabled)} cone={(x5BeamCone != null && x5BeamCone.activeSelf)} ring={x5RingMats.Count} lens={x5LensMats.Count} tailGrad={x5TailMats.Count}";
        if (spots.Count == 0) return "spots=0";
        var sp = spots[0];
        string cookie = sp.cookie != null ? sp.cookie.name : "none";
        string anchors = spotAnchorRoot.Count > 0 ? string.Join(" ", spotAnchorRoot) : "n/a";
        return $"spots={spots.Count} int={sp.intensity:F2} angle={sp.spotAngle:F1} inner={sp.innerSpotAngle:F1} range={sp.range:F0} cookie={cookie} parent={(sp.transform.parent != null ? sp.transform.parent.name : "none")} anchorRoot=[{anchors}] pos={sp.transform.position} fwd={sp.transform.forward} enabled={sp.enabled} tailPoint={(tailPoint != null ? tailPoint.intensity.ToString("F2") + "/" + tailPoint.enabled : "none")}";
    }

    public string LampProbe()
    {
        return $"head=[{ProbeMats(headMats)}] tail=[{ProbeMats(tailMats)}] brake=[{ProbeMats(motoBrakeMats)}]";
    }

    static string ProbeMats(List<LampMat> list)
    {
        foreach (var lm in list)
            if (lm.mat != null && lm.mat.HasProperty("_EmissionColor"))
                return lm.mat.GetColor("_EmissionColor").ToString("F2");
        return "n/a";
    }

    // Full head table for the bench log: live emission + albedo per slot
    // (fix8i: the M4 off/drl proof needs every emitting slot, not just
    // the first -- 161 vs 708 behave differently).
    public string LampProbeAll()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var lm in headMats)
        {
            if (lm.mat == null) continue;
            var e = lm.mat.HasProperty("_EmissionColor") ? lm.mat.GetColor("_EmissionColor") : Color.black;
            var c = lm.mat.HasProperty("_Color") ? lm.mat.GetColor("_Color") : Color.white;
            sb.Append($"{Vehicle.CleanMatName(lm.mat)}[em=({e.r:F2},{e.g:F2},{e.b:F2}) col=({c.r:F2},{c.g:F2},{c.b:F2})] ");
        }
        return sb.ToString();
    }

    // brake / brake01: tail brake level + brighter tail PointLight. The
    //   bool overload is the web behaviour (binary); the float overload
    //   GRADES it -- tail emission level and tail PointLight intensity
    //   lerp run -> brake with pedal depth (refinement beyond the web).
    // indicator: -1 left / 0 off / +1 right (ignored while hazard is on)
    // hazard: both sides blink together, plain blink (sweep yields to it)
    // t: absolute time in seconds (pass Time.time); sweep/blink phase derives from it
    public void SetState(bool drlOn, bool lowBeamOn, bool brake, int indicator, bool hazard, float t, bool highBeamOn = false)
    {
        SetState(drlOn, lowBeamOn, brake ? 1f : 0f, indicator, hazard, t, highBeamOn);
    }

    // highBeamOn (P4 manual switch): implies the head circuit is on --
    // spots at HighSpotIntensity pitched up, face emission lifted a
    // notch (see ApplyHead). Default false = every pre-P4 call site
    // behaves byte-identically.
    public void SetState(bool drlOn, bool lowBeamOn, float brake01, int indicator, bool hazard, float t, bool highBeamOn = false)
    {
        if (!active) return;
        brake01 = Mathf.Clamp01(brake01);
        bool headOn = drlOn || lowBeamOn || highBeamOn;
        int headMode = highBeamOn ? 3 : lowBeamOn ? 2 : drlOn ? 1 : 0;
        if (headMode != _headModeApplied || _headDirty) { ApplyHead(headMode); _headModeApplied = headMode; _drlApplied = headOn; _headDirty = false; }

        // Physical spots, all five vehicles on the same logic (the moto
        // low beam now energises too -- defect round: off/low/high must
        // read the same way on every vehicle). Low vs high differ in
        // FOUR ways, not just intensity: cookie (cutoff vs centre
        // hotspot), cone (40 vs 28 deg), aim (high pitched up
        // HighPitchUpDeg) and range (22 vs 45 m).
        int spotMode = highBeamOn ? 3 : lowBeamOn ? 2 : 0;
        float spotTarget = veh.id == "moto_ev"
                         ? (highBeamOn ? MotoHighSpotIntensity : lowBeamOn ? MotoSpotIntensity : 0f)
                         : (highBeamOn ? HighSpotIntensity : lowBeamOn ? SpotIntensity : 0f);
        for (int i = 0; i < spots.Count; i++)
        {
            var sp = spots[i];
            if (sp == null) continue;
            sp.intensity = spotTarget;
            bool en = spotTarget > 0.001f && BeamsLight;
            if (sp.enabled != en) sp.enabled = en;   // off/DRL/parked: no pixel-light slot held
            // local X negative = nose up; base rot is the low aim.
            sp.transform.localRotation = spotBaseRot[i] * Quaternion.Euler(highBeamOn ? -HighPitchUpDeg : 0f, 0f, 0f);
            sp.spotAngle = highBeamOn ? HighAngle : LowAngle;
            sp.innerSpotAngle = sp.spotAngle * (highBeamOn ? HighInnerRatio : LowInnerRatio);
            sp.range = highBeamOn ? HighRange : LowRange;
            if (spotMode != _spotModeApplied)
            {
                EnsureCookies();
                sp.cookie = highBeamOn ? highCookie : lowCookie;
            }
        }
        _spotModeApplied = spotMode;

        // X5: main spot day-on/night-strong (DRL = day level, low/high
        // = night level; this build has no night cycle, the headlamp
        // switch is the day/night signal), aux spot night-only.
        if (isX5)
        {
            bool night = lowBeamOn || highBeamOn;
            if (x5MainSpot != null)
            {
                x5MainSpot.intensity = highBeamOn ? 1.15f : lowBeamOn ? 0.9f : drlOn ? 0.55f : 0f;
                x5MainSpot.enabled = x5MainSpot.intensity > 0.001f && BeamsLight;
            }
            if (x5AuxSpot != null)
            {
                x5AuxSpot.intensity = night ? 1.1f : 0f;
                x5AuxSpot.enabled = night && BeamsLight;
            }
            if (x5BeamCone != null && x5BeamCone.activeSelf != night) x5BeamCone.SetActive(night);
            if (x5Strobes != null) x5Strobes.night = night;
        }

        // Ground pool decal follows the same mode: hidden off/DRL,
        // low = 9.0 m pool, high = longer/brighter/narrower pool.
        if (poolDecal != null)
        {
            bool poolOn = spotMode >= 2;
            if (poolDecal.activeSelf != poolOn) poolDecal.SetActive(poolOn);
            if (poolOn)
            {
                bool hi = spotMode == 3;
                poolDecal.transform.localScale = new Vector3(poolWidth * (hi ? 0.88f : 1f), 1f, hi ? 12.0f : 9.0f);
                poolMat.SetColor("_Color", new Color(0f, 0f, 0f, hi ? PoolAlphaHigh : PoolAlphaLow));
                poolMat.SetColor("_EmissionColor", new Color(0.82f, 0.90f, 1.0f) * (hi ? 1.25f : 1.0f));
            }
        }

        // Effective tail emission level. A moto WITH dedicated brake mats
        // keeps its tail at the constant web day level (0.85) -- the brake
        // mats carry the braking signal instead (see ApplyTailBase).
        // fix8 (L5): EXCEPT the visible rear bar's CENTRE is the tail mat
        // itself (the brake mats are only the bar's two end caps), so the
        // centre never brightened and brk read as "only the ends faintly
        // pink". While braking the tail now lifts run->brake (0.85->3.4,
        // the moto tailBrakeLevel) so the whole bar brightens uniformly
        // to match the end caps.
        float tailLevel;
        if (veh.id == "moto_ev" && motoBrakeMats.Count > 0)
            tailLevel = brake01 > 0.001f ? Mathf.Lerp(tailRunLevel, tailBrakeLevel, brake01)
                                         : (headOn ? tailRunLevel : 0f);
        else
            tailLevel = brake01 > 0.001f ? Mathf.Lerp(tailRunLevel, tailBrakeLevel, brake01)
                                         : (headOn ? tailRunLevel : 0f);
        if (tailPoint != null)
        {
            tailPoint.intensity = brake01 > 0.001f ? Mathf.Lerp(TailRunIntensity, TailBrakeIntensity, brake01)
                                                   : (headOn ? TailRunIntensity : 0f);
            bool ten = tailPoint.intensity > 0.001f;
            if (tailPoint.enabled != ten) tailPoint.enabled = ten;
        }

        // Tail base level first; indicator segments override below (web
        // lampTick takes max(base, segment), amber replaces while lit).
        if (!Mathf.Approximately(brake01, _brake01Applied) || headOn != _lowApplied || _tailDirty)
        {
            ApplyTailBase(tailLevel, brake01, headOn);
            _brake01Applied = brake01; _lowApplied = headOn; _tailDirty = false;
        }
        ApplySegments(indicator, hazard, t, tailLevel, headOn, headMode, !tailAbsolute && brake01 > 0.001f);
    }

    // Lamp-face ladder level for a head mode (0 off / 1 DRL / 2 low / 3 high).
    float FaceLevel(int headMode)
    {
        return headMode == 3 ? FaceHigh : headMode == 2 ? FaceLow : headMode == 1 ? FaceDrl : 0f;
    }

    // The emission a headlamp material shows at a head mode. Hue rules
    // per family are the established ones; only the LEVEL ladder is new
    // (defect round): shipped HDR magnitudes are normalised to hue so
    // the ladder, not the FBX bake, decides brightness -- that is what
    // makes off/DRL/low/high four separable daytime states instead of
    // one clipped white. Shared by ApplyHead and by head-driven
    // indicator segments (DriveSeg), so a guide strip resting between
    // blinks shows exactly the face level of the current mode.
    Color HeadFaceEmission(Color shipped, int headMode)
    {
        float level = FaceLevel(headMode);
        if (level <= 0f) return Color.black;
        bool black = shipped.r <= 0.001f && shipped.g <= 0.001f && shipped.b <= 0.001f;
        if (veh.id == "m4")
        {
            // M4 rule kept: only amplify what the model already emits.
            if (black) return Color.black;
            bool blueAccent = shipped.r < 0.1f && shipped.b > 0.9f;   // the blue angel eye
            return TailHue(shipped) * (level * (blueAccent ? 1f : 0.85f));
        }
        if (veh.id == "moto_ev")
            return (black ? MotoDrlColor : TailHue(shipped)) * level;
        // group cars: ice-blue lamp face (web hue), ladder level.
        return IceBlue * level;
    }

    // headMode: 0 off / 1 drl / 2 low / 3 high -- four distinct face
    // states on every vehicle (defect round; DRL and low used to share
    // one clipped level). Off is TRUE off: black emission plus pale
    // lens albedo darkened, so the unlit lamp reads dim grey under the
    // day sun instead of a pale-white tube (fix8i M4 lesson, now all
    // five). On restores the shipped albedo and drives the ladder.
    void ApplyHead(int headMode)
    {
        bool on = headMode > 0;
        foreach (var lm in headMats)
        {
            if (lm.mat == null || !lm.mat.HasProperty("_EmissionColor")) continue;
            // M4 non-emissive slots (housing/trim under drl nodes) are
            // never driven -- established rule, kept.
            if (veh.id == "m4" && lm.baseEmission.r <= 0.001f && lm.baseEmission.g <= 0.001f && lm.baseEmission.b <= 0.001f)
                continue;
            if (lm.baseColorIsLight && lm.mat.HasProperty("_Color"))
            {
                var c0 = lm.mat.GetColor("_Color");
                lm.mat.SetColor("_Color", on
                    ? new Color(lm.baseColor.r, lm.baseColor.g, lm.baseColor.b, c0.a)
                    : new Color(0.08f, 0.08f, 0.08f, c0.a));
            }
            if (on)
            {
                lm.mat.EnableKeyword("_EMISSION");
                // X5 nose: the angel-eye shape lives in the emissive
                // MASK texture, so scale the shipped emission instead
                // of replacing its hue (web emissiveIntensity day1.15
                // / night1.7, ratio 1.48; DRL=day, low/high=night).
                bool black = lm.baseEmission.r <= 0.001f && lm.baseEmission.g <= 0.001f && lm.baseEmission.b <= 0.001f;
                if (isX5 && !black)
                    lm.mat.SetColor("_EmissionColor", lm.baseEmission * (headMode >= 2 ? 1.48f : 0.7f));
                else
                    lm.mat.SetColor("_EmissionColor", HeadFaceEmission(lm.baseEmission, headMode));
            }
            else
            {
                lm.mat.DisableKeyword("_EMISSION");
                lm.mat.SetColor("_EmissionColor", Color.black);
            }
        }
        // X5 aux lamps: blue ring + lens, two levels (web Basic x
        // day ring1.5/lens1.7, night ring3/lens4; scaled into LDR so
        // the ring stays BLUE instead of clipping to white).
        if (isX5)
        {
            bool night = headMode >= 2;
            foreach (var lm in x5RingMats)
            {
                if (lm.mat == null || !lm.mat.HasProperty("_EmissionColor")) continue;
                lm.mat.EnableKeyword("_EMISSION");
                lm.mat.SetColor("_EmissionColor", new Color(0.184f, 0.706f, 1f) * (night ? 1.6f : 0.9f)); // 0x2fb4ff
            }
            foreach (var lm in x5LensMats)
            {
                if (lm.mat == null || !lm.mat.HasProperty("_EmissionColor")) continue;
                lm.mat.EnableKeyword("_EMISSION");
                lm.mat.SetColor("_EmissionColor", new Color(0.949f, 0.973f, 1f) * (night ? 2.2f : 1.2f)); // 0xf2f8ff
            }
        }
        // Moto cyan accent/glow strips ride the same head mode: off is
        // truly dark (black albedo + black emission), then a rising
        // fraction of the shipped cyan so all four states separate.
        float cyanLevel = headMode == 3 ? 0.80f : headMode == 2 ? 0.45f : headMode == 1 ? 0.22f : 0f;
        foreach (var lm in motoCyanMats)
        {
            if (lm.mat == null || !lm.mat.HasProperty("_EmissionColor")) continue;
            if (cyanLevel > 0f)
            {
                lm.mat.EnableKeyword("_EMISSION");
                lm.mat.SetColor("_EmissionColor", lm.baseEmission * cyanLevel);
            }
            else
            {
                lm.mat.DisableKeyword("_EMISSION");
                lm.mat.SetColor("_EmissionColor", Color.black);
            }
        }
    }

    // The emission colour a tail-driven material takes at `level`, per car
    // family (web rules):
    //  * M4 (tailAbsolute): the material's own hue, level = absolute
    //    emissiveIntensity (3.0 run / 9.0 brake on Material_739, whose
    //    shipped hue IS 0xff1a08).
    //  * Group cars: the web FORCES hex 0xff1a08 at setup and drives
    //    emissiveIntensity = level (1.2 / 3.2) -- the shipped hue and its
    //    magnitude play no part. (The first port's hue*level*baseLevel
    //    formula diverged from this whenever a tail material shipped a
    //    non-red or HDR emission.)
    //  * moto_ev generic: shipped hex kept, intensity = level; black
    //    emissions are first painted 0xff1a08 (web rule).
    Color TailDrive(Color baseEmission, float level)
    {
        if (tailAbsolute) return TailHue(baseEmission) * level;
        if (veh.id == "moto_ev")
        {
            bool black = baseEmission.r <= 0.001f && baseEmission.g <= 0.001f && baseEmission.b <= 0.001f;
            return (black ? TailEmissiveRed : baseEmission) * level;
        }
        return TailEmissiveRed * level;
    }

    void ApplyTailBase(float tailLevel, float brake01, bool headOn)
    {
        // Brake albedo darken (2026-12-10, item 1 -- Silvia brake lens
        // read orange, g/r 0.60): a pale tail-lens albedo adds green
        // diffuse on top of the red brake emission (red clips first,
        // green keeps rising). While braking, blacken the albedo of pale
        // tail materials so the lens is lit by emission alone. M4's
        // absolute path is untouched (its lens is already dark, brake
        // proven pure red); dark/red-tinted lenses are never touched
        // (baseColorIsLight is false for them, e.g. Dawn glass.011).
        // RGB is restored from the shipped albedo when braking ends;
        // alpha is always preserved (transparent lenses keep theirs).
        bool braking = !tailAbsolute && brake01 > 0.001f;
        foreach (var lm in tailMats)
        {
            if (lm.mat == null || !lm.mat.HasProperty("_EmissionColor")) continue;
            if (lm.baseColorIsLight && lm.mat.HasProperty("_Color"))
            {
                var c = lm.mat.GetColor("_Color");
                lm.mat.SetColor("_Color", braking ? new Color(0f, 0f, 0f, c.a)
                                                 : new Color(lm.baseColor.r, lm.baseColor.g, lm.baseColor.b, c.a));
            }
            // Brake specular kill (2026-12-10, item 1 round 2): the red
            // emission alone is (1,0.102,0.031) x level, i.e. g/r 0.20 at
            // level 2.0 -- but the bench brake lens still read g/r 0.38.
            // The albedo darken above already kills the diffuse; what is
            // left is the sun's white specular glint on the smooth lens
            // (Smoothness 0.5): red clips at 255 while the glint keeps
            // adding green/blue. Zero the gloss while braking so the lens
            // is lit by emission alone; restore the shipped gloss after.
            if (lm.mat.HasProperty("_Glossiness"))
                lm.mat.SetFloat("_Glossiness", braking ? 0f : lm.baseGloss);
            if (tailLevel <= 0f) { RestoreEmission(lm.mat, lm.baseEmission, lm.baseEmissionOn); continue; }
            lm.mat.EnableKeyword("_EMISSION");
            lm.mat.SetColor("_EmissionColor", TailDrive(lm.baseEmission, tailLevel));
        }
        // X5 gradient tail: constant-on (web tail plane is always
        // lit, head switch or not) with brake brightening graded by
        // pedal depth. The gradient lives in the texture/emission
        // map, so scale the shipped emission; black base gets the
        // gradient's magenta end as hue.
        if (isX5)
        {
            foreach (var lm in x5TailMats)
            {
                if (lm.mat == null || !lm.mat.HasProperty("_EmissionColor")) continue;
                bool black = lm.baseEmission.r <= 0.001f && lm.baseEmission.g <= 0.001f && lm.baseEmission.b <= 0.001f;
                Color hue = black ? new Color(1f, 0.23f, 0.42f) : lm.baseEmission;
                lm.mat.EnableKeyword("_EMISSION");
                lm.mat.SetColor("_EmissionColor", hue * (1f + 0.9f * brake01));
            }
        }
        // moto_ev dedicated brake mats (web generic): 3.6 at full brake,
        // 0.68 (= day tail 0.85 * 0.8) otherwise; graded with the pedal.
        if (veh.id == "moto_ev")
        {
            foreach (var lm in motoBrakeMats)
            {
                if (lm.mat == null || !lm.mat.HasProperty("_EmissionColor")) continue;
                if (!headOn && brake01 <= 0.001f) { RestoreEmission(lm.mat, lm.baseEmission, lm.baseEmissionOn); continue; }
                bool black = lm.baseEmission.r <= 0.001f && lm.baseEmission.g <= 0.001f && lm.baseEmission.b <= 0.001f;
                float bl = Mathf.Lerp(0.68f, 3.6f, brake01);
                lm.mat.EnableKeyword("_EMISSION");
                lm.mat.SetColor("_EmissionColor", (black ? MotoBrakeRed : lm.baseEmission) * bl);
            }
        }
    }

    void ApplySegments(int indicator, bool hazard, float t, float tailLevel, bool headOn, int headMode, bool braking)
    {
        // Web seqTick timing: swept segment k lights at phase k*0.13 and
        // stays lit until 0.62; plain segments (and hazard on every
        // carrier) use the litF/litR window phase < 0.45. Rear carriers
        // run at phase + 0.12 s (web litR / driveCorner rear offset).
        foreach (var kv in sweep)
        {
            int side = kv.Key[0] == 'L' ? -1 : 1;
            bool rear = kv.Key[1] == 'R';
            float ph = Mathf.Repeat(t + (rear ? RearPhaseOffset : 0f), BlinkCycle);
            bool thisSide = hazard || indicator == side;
            var list = kv.Value;
            for (int k = 0; k < list.Count; k++)
            {
                bool lit = thisSide && (hazard ? ph < HazardLitWindow
                                               : (ph >= k * SweepInterval && ph < SweepEnd));
                DriveSeg(list[k], lit, tailLevel, headOn, headMode, braking);
            }
        }
        foreach (var seg in plainSegs)
        {
            float ph = Mathf.Repeat(t + (seg.rear ? RearPhaseOffset : 0f), BlinkCycle);
            bool lit = (hazard || indicator == seg.side) && ph < HazardLitWindow;
            DriveSeg(seg, lit, tailLevel, headOn, headMode, braking);
        }
    }

    void DriveSeg(Seg seg, bool lit, float tailLevel, bool headOn, int headMode, bool braking)
    {
        if (seg.mat == null || !seg.mat.HasProperty("_EmissionColor")) return;
        if (lit)
        {
            seg.mat.EnableKeyword("_EMISSION");
            seg.mat.SetColor("_EmissionColor", Amber * seg.amberBoost); // web setSeg: 0xff9a1f @3.6 (M4); group cars 1.2, see Seg note
            if (seg.darken && seg.mat.HasProperty("_Color"))
            {
                var c = seg.mat.GetColor("_Color");
                seg.mat.SetColor("_Color", new Color(0f, 0f, 0f, c.a)); // keep alpha: lit lens glows, it does not reflect
            }
        }
        else
        {
            if (seg.darken && seg.mat.HasProperty("_Color"))
            {
                // While braking, a tail-driven segment keeps the blackened
                // albedo (same rule as ApplyTailBase's brake darken);
                // otherwise it restores its shipped base. Without this,
                // the per-frame segment restore undoes ApplyTailBase's
                // darken on the same material (Silvia kouki sits in
                // tailMats AND plainSegs) and the brake stays orange.
                bool keepDark = braking && seg.tailDrive
                    && seg.baseColor.r > 0.5f && seg.baseColor.g > 0.5f && seg.baseColor.b > 0.5f;
                seg.mat.SetColor("_Color", keepDark
                    ? new Color(0f, 0f, 0f, seg.mat.GetColor("_Color").a)
                    : seg.baseColor);
                // Same brake specular kill as ApplyTailBase (see its note):
                // a tail-driven segment keeps zero gloss while braking.
                if (seg.tailDrive && seg.mat.HasProperty("_Glossiness"))
                    seg.mat.SetFloat("_Glossiness", braking ? 0f : seg.baseGloss);
            }
            if (seg.tailDrive)
            {
                // Tail-driven segments are tail materials first: hand them back
                // to the tail run/brake level instead of their shipped base.
                if (tailLevel <= 0f) RestoreEmission(seg.mat, seg.baseEmission, seg.baseEmissionOn);
                else
                {
                    seg.mat.EnableKeyword("_EMISSION");
                    seg.mat.SetColor("_EmissionColor", TailDrive(seg.baseEmission, tailLevel));
                }
            }
            // Head-driven segments (front DRL guide / M4 brow): unlit they
            // rest on the lamp-face ladder for the CURRENT head mode, so
            // the strip brightens DRL -> low -> high with the rest of the
            // lamp and goes black when off. (A fixed DRL rest level here
            // used to overwrite ApplyHead every frame.)
            else if (seg.headDrive)
            {
                if (headMode > 0)
                {
                    seg.mat.EnableKeyword("_EMISSION");
                    seg.mat.SetColor("_EmissionColor", HeadFaceEmission(seg.shipBase, headMode));
                }
                else
                {
                    seg.mat.DisableKeyword("_EMISSION");
                    seg.mat.SetColor("_EmissionColor", Color.black);
                }
            }
            // Other non-tail segments (Silvia combination lamp): unlit
            // they show their registered base while the headlamps are on
            // (black for Silvia), shipped base while off.
            else if (headOn) RestoreEmission(seg.mat, seg.baseEmission, seg.baseEmissionOn);
            else RestoreEmission(seg.mat, seg.shipBase, seg.shipBaseOn);
        }
    }

    // =====================================================================
    //  Helpers
    // =====================================================================
    static void RestoreEmission(Material m, Color baseEmission, bool baseOn)
    {
        if (baseOn) m.EnableKeyword("_EMISSION"); else m.DisableKeyword("_EMISSION");
        m.SetColor("_EmissionColor", baseEmission);
    }

    // Hue of a shipped emission colour, normalised so its strongest channel
    // is 1; black emissions fall back to the web tail red.
    static Color TailHue(Color baseEmission)
    {
        float mx = Mathf.Max(baseEmission.r, Mathf.Max(baseEmission.g, baseEmission.b));
        if (mx <= 0.001f) return TailEmissiveRed;
        return new Color(baseEmission.r / mx, baseEmission.g / mx, baseEmission.b / mx);
    }

    List<Transform> FindNodes(params string[] names)
    {
        var outp = new List<Transform>();
        foreach (var n in names)
        {
            var t = Vehicle.FindDeep(veh.visual, n);
            if (t == null) Debug.Log($"CARLIGHTS {veh.id}: node {n} not found -- that lamp assembly is skipped");
            else outp.Add(t);
        }
        return outp;
    }

    // Side from the node name suffix (_L / _R); centre nodes return 0.
    static int SideOfNode(Transform node)
    {
        if (node.name.EndsWith("_L")) return -1;
        if (node.name.EndsWith("_R")) return 1;
        return 0;
    }

    Vector3 ToVisual(Transform meshTransform, Vector3 localVertex)
    {
        return veh.visual.InverseTransformPoint(meshTransform.TransformPoint(localVertex));
    }

    // Lamp-face anchor in root-local space. The old anchor was the
    // bounds CENTRE, buried 0.20-0.45 m inside the body (M4 z 1.95 vs
    // lamp face ~2.35): with no shadows the cone leaked out through the
    // bonnet and the pool visibly started behind the lamp. Now the
    // anchor is the bounds' front surface centre (x/y from the centre,
    // advanced along the nose axis to the foremost bounds corner, less
    // 0.02 m so it sits just inside the lens plane). Advance is clamped
    // to 0.50 m so a stray trim renderer in the node cannot push the
    // light out in front of the bumper. For tail nodes (front=false)
    // the anchor mirrors to the rear surface, 0.05 m OUTSIDE it, so the
    // red point lights the ground behind the car instead of the body.
    bool NodeFaceAnchorRootLocal(Transform node, Vector3 fwdRoot, bool front, out Vector3 anchor)
    {
        anchor = Vector3.zero;
        var rends = node.GetComponentsInChildren<Renderer>();
        if (rends.Length == 0) return false;
        var b = rends[0].bounds;
        for (int i = 1; i < rends.Length; i++) b.Encapsulate(rends[i].bounds);
        Vector3 center = veh.root.InverseTransformPoint(b.center);
        // half-depth of the world AABB along the nose axis, measured on
        // the corners in root-local space (the AABB is world-aligned,
        // the car may not be, at setup it usually is).
        float halfDepth = 0f;
        for (int i = 0; i < 8; i++)
        {
            var corner = new Vector3((i & 1) == 0 ? b.min.x : b.max.x,
                                     (i & 2) == 0 ? b.min.y : b.max.y,
                                     (i & 4) == 0 ? b.min.z : b.max.z);
            Vector3 cl = veh.root.InverseTransformPoint(corner);
            halfDepth = Mathf.Max(halfDepth, Mathf.Abs(Vector3.Dot(cl - center, fwdRoot)));
        }
        float advance = Mathf.Clamp(halfDepth - 0.02f, 0f, 0.50f);
        anchor = front ? center + fwdRoot * advance
                       : center - fwdRoot * Mathf.Clamp(halfDepth + 0.05f, 0f, 0.55f);
        Debug.Log($"CARLIGHTS {veh.id}: {(front ? "head" : "tail")} node {node.name} boundsCenter={center} size={b.size} halfDepth={halfDepth:F2} faceAnchor={anchor}");
        return true;
    }

    // M4 orphan-clone fix (2026-12-10), generalised fix8b for the Wraith:
    // CloneSlot writes a private clone into the renderer's slot, but later
    // Setup steps (716 lens pass, glass fix) assign `rend.materials = mats`
    // again, and Unity's materials getter/setter round-trip re-instantiates
    // the slots -- run14 proved it: ApplyHead wrote Material_161 id -29000
    // while the renderer slot held id -29002 at base emission, so every M4
    // lamp read 0 px. Re-read every collected slot from the renderer at the
    // very end of SetupM4 (after ALL material-touching steps) and point
    // the LampMat at the live instance. Segment-registered entries
    // (rend == null) already hold the live seg instance (sr.material)
    // and are skipped. One compact log line; no per-material spam.
    void ResyncMats()
    {
        int changed = 0, checkedSlots = 0;
        foreach (var list in new[] { headMats, tailMats })
        {
            foreach (var lm in list)
            {
                if (lm.rend == null || lm.slot < 0) continue;
                var mats = lm.rend.materials;
                if (lm.slot >= mats.Length || mats[lm.slot] == null) continue;
                checkedSlots++;
                if (mats[lm.slot] != lm.mat)
                {
                    lm.mat = mats[lm.slot];
                    lm.baseEmission = lm.mat.HasProperty("_EmissionColor") ? lm.mat.GetColor("_EmissionColor") : Color.black;
                    lm.baseEmissionOn = lm.mat.IsKeywordEnabled("_EMISSION");
                    CaptureBaseColor(lm);   // live instance may carry glass-fix albedo/alpha the clone never saw
                    changed++;
                }
            }
        }
        Debug.Log($"CARLIGHTS {veh.id}: resync {checkedSlots} slot(s), re-pointed {changed} orphaned clone(s) to live renderer materials");
    }

    LampMat CloneSlot(Renderer rend, int slot, List<LampMat> into)
    {
        var mats = rend.materials;
        if (slot >= mats.Length || mats[slot] == null) return null;
        var clone = new Material(mats[slot]);
        mats[slot] = clone;
        rend.materials = mats;
        var lm = new LampMat
        {
            mat = clone,
            baseEmissionOn = clone.IsKeywordEnabled("_EMISSION"),
            baseEmission = clone.HasProperty("_EmissionColor") ? clone.GetColor("_EmissionColor") : Color.black,
            rend = rend,
            slot = slot,
        };
        CaptureBaseColor(lm);
        into.Add(lm);
        return lm;
    }

    void AddTailMat(Material m)
    {
        foreach (var lm in tailMats) if (lm.mat == m) return;
        var nlm = new LampMat
        {
            mat = m,
            baseEmissionOn = m.IsKeywordEnabled("_EMISSION"),
            baseEmission = m.HasProperty("_EmissionColor") ? m.GetColor("_EmissionColor") : Color.black,
        };
        CaptureBaseColor(nlm);
        tailMats.Add(nlm);
    }

    // Collect cloned materials under a node; filter == null collects all.
    void CollectUnder(Transform node, System.Func<Material, bool> filter, List<LampMat> into)
    {
        foreach (var rend in node.GetComponentsInChildren<Renderer>())
        {
            var mats = rend.sharedMaterials;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                if (filter != null && !filter(mats[i])) continue;
                CloneSlot(rend, i, into);
            }
        }
    }

    // Web tiered rule: glass-named first, then emitter-named, then all.
    void CollectTiered(Transform node, List<LampMat> into)
    {
        int before = into.Count;
        CollectUnder(node, m => Vehicle.CleanMatName(m).ToLowerInvariant().Contains("glass"), into);
        if (into.Count > before) return;
        CollectUnder(node, m => Vehicle.CleanMatName(m).ToLowerInvariant().Contains("emitter"), into);
        if (into.Count > before) return;
        CollectUnder(node, null, into);
    }

    Seg MakeSeg(Material m, int side, bool rear, bool tailDrive, bool ldrSafe = false)
    {
        return new Seg
        {
            mat = m,
            side = side,
            rear = rear,
            tailDrive = tailDrive,
            baseEmissionOn = m.IsKeywordEnabled("_EMISSION"),
            baseEmission = m.HasProperty("_EmissionColor") ? m.GetColor("_EmissionColor") : Color.black,
            shipBaseOn = m.IsKeywordEnabled("_EMISSION"),
            shipBase = m.HasProperty("_EmissionColor") ? m.GetColor("_EmissionColor") : Color.black,
            amberBoost = ldrSafe ? 1.0f : SegAmberBoost,
            darken = ldrSafe,
            baseColor = m.HasProperty("_Color") ? m.GetColor("_Color") : Color.white,
            baseGloss = m.HasProperty("_Glossiness") ? m.GetFloat("_Glossiness") : 0.5f,
        };
    }

    void RegisterSeg(Material m, int side, bool rear, bool alsoTail)
    {
        // Group-car plain segments: LDR-safe amber (see Seg note). The M4
        // sweep never comes through here (it calls MakeSeg directly).
        plainSegs.Add(MakeSeg(m, side, rear, alsoTail, ldrSafe: true));
        if (alsoTail) AddTailMat(m);
    }

    // Segment whose unlit rest state is NOT the material's shipped base
    // (e.g. the Wraith glass.005 guide corner, whose rest state is the
    // guide's ice DRL drive -- web regSeg base = iceHex/iceInt).
    void RegisterSegBase(Material m, int side, bool rear, bool alsoTail, Color baseEmission, bool baseOn, float amberMul = 1f, bool headDrive = false)
    {
        var seg = MakeSeg(m, side, rear, alsoTail, ldrSafe: true);
        seg.amberBoost *= amberMul;
        seg.baseEmission = baseEmission;
        seg.baseEmissionOn = baseOn;
        seg.headDrive = headDrive;
        plainSegs.Add(seg);
        if (alsoTail) AddTailMat(m);
    }

    // Fallback when a sweep split is impossible: the whole (cloned) band
    // material becomes one plain segment that simply blinks.
    // Fix 2026-12-14: clone the lamp material's OWN slot. It used to
    // clone slot 0 -- on the M4 drl/taillight assemblies (10 / 9
    // material slots) that is a housing/trim material, so whenever the
    // split fell back (APK: m4.fbx and silvia.fbx import with
    // Read/Write off, mesh.isReadable == false) the amber blink went
    // onto an invisible slot and the indicator never showed.
    void RegisterWholeBandSeg(Renderer rend, int slot, int side, bool rear)
    {
        var lm = CloneSlot(rend, Mathf.Max(0, slot), new List<LampMat>());
        if (lm == null) return;
        plainSegs.Add(MakeSeg(lm.mat, side, rear, rear));
        if (rear) AddTailMat(lm.mat);
    }

    // ---------------------------------------------------------------------
    //  Mesh splitting (web splitMeshSegs port). Triangles are bucketed by
    //  their centroid in VEHICLE-VISUAL space via pick(centroid) -> key
    //  (null = stays on the original mesh). Each bucket becomes a child
    //  GameObject with the source mesh's transform, a sub-geometry clone
    //  and a CLONED material. The original mesh keeps only the unbucketed
    //  triangles. Returns the bucket materials by key, or null on failure
    //  (caller falls back to whole-band blink). Requires a readable mesh
    //  and a single-submesh, single-material renderer.
    // ---------------------------------------------------------------------
    Dictionary<string, Material> SplitMeshMulti(MeshFilter mf, Renderer rend, System.Func<Vector3, string> pick, out bool ok)
    {
        ok = false;
        var mesh = mf.sharedMesh;
        if (mesh == null || !mesh.isReadable)
        {
            Debug.Log($"CARLIGHTS {veh.id}: split skipped -- mesh on {mf.gameObject.name} is missing or not readable");
            return null;
        }
        if (mesh.subMeshCount != 1)
        {
            Debug.Log($"CARLIGHTS {veh.id}: split skipped -- mesh on {mf.gameObject.name} has {mesh.subMeshCount} submeshes");
            return null;
        }
        var idx = mesh.GetIndices(0);
        if (idx == null || idx.Length < 3) return null;
        var verts = mesh.vertices;

        var buckets = new Dictionary<string, List<int>>();
        var rest = new List<int>();
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            var cen = Vector3.zero;
            for (int j = 0; j < 3; j++) cen += ToVisual(mf.transform, verts[idx[t + j]]);
            cen /= 3f;
            string key = pick(cen);
            if (key == null) { rest.Add(idx[t]); rest.Add(idx[t + 1]); rest.Add(idx[t + 2]); }
            else
            {
                if (!buckets.TryGetValue(key, out var arr)) { arr = new List<int>(); buckets[key] = arr; }
                arr.Add(idx[t]); arr.Add(idx[t + 1]); arr.Add(idx[t + 2]);
            }
        }
        if (buckets.Count == 0) return null;

        // The caller's material for this mesh: clone it once per bucket from
        // the renderer's CURRENT slot material (already a private clone if
        // it was collected above; clone again so segments never share).
        var srcMat = rend.sharedMaterial;
        var outp = new Dictionary<string, Material>();
        foreach (var kv in buckets)
        {
            var segMesh = UnityEngine.Object.Instantiate(mesh);
            segMesh.name = mesh.name + "_seg" + kv.Key;
            segMesh.SetIndices(kv.Value, MeshTopology.Triangles, 0);
            var segMat = new Material(srcMat);
            var go = new GameObject(mf.gameObject.name + "_seg" + kv.Key);
            go.transform.SetParent(mf.transform.parent, false);
            go.transform.localPosition = mf.transform.localPosition;
            go.transform.localRotation = mf.transform.localRotation;
            go.transform.localScale = mf.transform.localScale;
            go.AddComponent<MeshFilter>().sharedMesh = segMesh;
            var sr = go.AddComponent<MeshRenderer>();
            sr.sharedMaterial = segMat;
            sr.shadowCastingMode = rend.shadowCastingMode;
            // (Unity 6000: Renderer has no receiveShadow setter here; the
            // segment renderers keep the default, which is fine for lamps.)
            // Keep the renderer's OWN instantiated material, not the shared
            // original: the first Renderer.materials access anywhere else
            // (paint pass, save-load) would otherwise clone segMat onto the
            // renderer and orphan the instance registered in the sweep dict
            // -- exactly what silently killed the M4 sweep in the player
            // (bench_fix5/6/7: segments registered, emissions never landed).
            outp[kv.Key] = sr.material;
        }
        // original mesh keeps only the unbucketed triangles
        var restMesh = UnityEngine.Object.Instantiate(mesh);
        restMesh.name = mesh.name + "_rest";
        restMesh.SetIndices(rest, MeshTopology.Triangles, 0);
        mf.sharedMesh = restMesh;
        if (rest.Count == 0) rend.enabled = false;
        ok = true;
        return outp;
    }

    // Multi-submesh variant for the M4 lamp assemblies: only the submesh
    // in `slot` is split, into |x| tertiles of THAT submesh's own span (the
    // brow / tail strip is a band inside a much larger lamp mesh, so
    // whole-mesh tertiles would lump it into a single band). Each bucket
    // becomes a child GameObject with a fresh single-submesh mesh (vertex
    // data copied from the source) and a clone of the slot material. The
    // source MeshFilter is re-pointed at a private clone of the mesh with
    // the target submesh emptied; every other submesh is untouched.
    // Failures return null BEFORE any mutation, so the caller can fall
    // back to whole-band blink with the scene unchanged.
    Dictionary<string, Material> SplitSubmeshMulti(MeshFilter mf, Renderer rend, int slot, out bool ok)
    {
        ok = false;
        var mesh = mf.sharedMesh;
        var idx = mesh.GetIndices(slot);
        if (idx == null || idx.Length < 3) return null;
        var verts = mesh.vertices;

        // Split by SPATIAL tertiles of the submesh's |x| span (2026-12-10
        // fix, reverting the equal-count cut): a sweep is a sweep across
        // the strip's LENGTH, so the bands must be thirds of its span.
        // The equal-count cut was tried first because the old span cut
        // gave 37/52/3913 tris -- but the histogram (DiagM4BrowHist)
        // shows why: 94% of the 776 brow's 4002 tris pack into a 2 cm
        // knot at |x| 0.76-0.78 (983 of them degenerate), while the
        // visible ribbon is a sparse ~150 tris over |x| 0.40-0.75. The
        // equal-count cut therefore put the whole visible ribbon in
        // seg0 and made seg1 a 2 mm sliver (solo renders: seg0 = full
        // strip, seg1 = 1 px, seg2 = 3 px) -- no visible sweep at all.
        // Span tertiles give seg0 = inner third of the ribbon (37 long
        // tris), seg1 = middle third (52), seg2 = outer third + knot:
        // each band is a visible third of the strip length.
        var tris = new List<(float ax, int i0, int i1, int i2)>();
        float mn = float.MaxValue, mx = float.MinValue;
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            var cen = Vector3.zero;
            for (int j = 0; j < 3; j++) cen += ToVisual(mf.transform, verts[idx[t + j]]);
            cen /= 3f;
            float ax = Mathf.Abs(cen.x);
            tris.Add((ax, idx[t], idx[t + 1], idx[t + 2]));
            if (ax < mn) mn = ax; if (ax > mx) mx = ax;
        }
        float c1 = mn + (mx - mn) / 3f, c2 = mn + 2f * (mx - mn) / 3f;
        var buckets = new Dictionary<string, List<int>>();
        for (int i = 0; i < tris.Count; i++)
        {
            string key = tris[i].ax < c1 ? "0" : (tris[i].ax < c2 ? "1" : "2");
            if (!buckets.TryGetValue(key, out var arr)) { arr = new List<int>(); buckets[key] = arr; }
            arr.Add(tris[i].i0); arr.Add(tris[i].i1); arr.Add(tris[i].i2);
        }
        if (buckets.Count == 0) return null;

        var srcMat = rend.sharedMaterials[slot];
        var normals = mesh.normals;
        var uv = mesh.uv;
        var tangents = mesh.tangents;
        var colors = mesh.colors;
        var outp = new Dictionary<string, Material>();
        foreach (var kv in buckets)
        {
            var segMesh = new Mesh { name = mesh.name + "_seg" + kv.Key };
            segMesh.vertices = verts;
            if (normals != null && normals.Length == verts.Length) segMesh.normals = normals;
            if (uv != null && uv.Length == verts.Length) segMesh.uv = uv;
            if (tangents != null && tangents.Length == verts.Length) segMesh.tangents = tangents;
            if (colors != null && colors.Length == verts.Length) segMesh.colors = colors;
            segMesh.SetIndices(kv.Value, MeshTopology.Triangles, 0);
            segMesh.RecalculateBounds();
            var segMat = new Material(srcMat);
            var go = new GameObject(mf.gameObject.name + "_seg" + kv.Key);
            go.transform.SetParent(mf.transform.parent, false);
            go.transform.localPosition = mf.transform.localPosition;
            go.transform.localRotation = mf.transform.localRotation;
            go.transform.localScale = mf.transform.localScale;
            go.AddComponent<MeshFilter>().sharedMesh = segMesh;
            var sr = go.AddComponent<MeshRenderer>();
            sr.sharedMaterial = segMat;
            sr.shadowCastingMode = rend.shadowCastingMode;
            // Same instantiation-identity rule as SplitMeshMulti: register
            // the renderer's own instance (see the note there).
            outp[kv.Key] = sr.material;
        }
        // empty the target submesh on a private clone of the source mesh
        var restMesh = UnityEngine.Object.Instantiate(mesh);
        restMesh.name = mesh.name + "_rest";
        restMesh.SetIndices(new int[0], MeshTopology.Triangles, slot);
        mf.sharedMesh = restMesh;
        var bandCounts = new System.Collections.Generic.List<string>();
        foreach (var kv in buckets) bandCounts.Add($"{kv.Key}:{(kv.Value.Count / 3)}");
        Debug.Log($"CARLIGHTS {veh.id}: submesh split {mf.gameObject.name} slot {slot} -> {buckets.Count} bands (equal-count tris {string.Join("/", bandCounts)})");
        ok = true;
        return outp;
    }

    // Single-bucket convenience wrapper (Dawn rear segment).
    Material SplitMesh(MeshFilter mf, Renderer rend, System.Func<Vector3, string> pick, out bool ok)
    {
        var byKey = SplitMeshMulti(mf, rend, pick, out ok);
        if (!ok || byKey == null) return null;
        foreach (var kv in byKey) return kv.Value;
        return null;
    }
}
