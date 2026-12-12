using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Playables;

// One runtime vehicle: a direct port of Godot phase-2 main.gd's vehicle
// dictionaries — same drive parameters, spawns and collider boxes; wheels are
// measured at runtime (never assumed), paint/hazard material rules come from
// the web/Godot per-car audits recorded in phase-2 main.gd.
public class Vehicle
{
    public string id, name;
    public float accel, top, brake, revmax, steerDrop;
    public Transform root, visual;
    public Vector3 colSize, colCenter;
    public bool isMoto = false;
    public Transform steerNode;
    public Quaternion steerBaseRot = Quaternion.identity;

    public readonly Dictionary<string, Transform> wheels = new Dictionary<string, Transform>();
    public readonly Dictionary<Transform, Quaternion> wheelBaseRot = new Dictionary<Transform, Quaternion>();
    public readonly Dictionary<Transform, float> wheelSpinDeg = new Dictionary<Transform, float>();
    public readonly Dictionary<Transform, float> spinSign = new Dictionary<Transform, float>();
    public readonly List<Transform> frontPivots = new List<Transform>();
    public Vector3 noseLocal = new Vector3(0, 0, 1);
    public float wheelbase = 2.87f, wheelR = 0.344f, wheelRF = 0f, wheelRR = 0f;
    // P2 (2026-12-11): visual full-lock bicycle angle per vehicle, from the
    // web DEFS maxSteer (play.html:8991-8994): M4 0.56, Rolls 0.58,
    // Silvia 0.64 rad; moto keeps the web st.vis cap 0.55. trackF is the
    // MEASURED front track (RegisterWheels), used for Ackermann split.
    public float steerMaxRad = 0.55f;
    public float trackF = 0f;
    // P5: measured tyre width per wheel key (renderer bounds projected
    // onto the visual's lateral axis), for skid-mark ribbon width.
    public readonly Dictionary<string, float> tireWidth = new Dictionary<string, float>();
    public Transform frontLeft, frontRight;
    public Quaternion visualBaseRot = Quaternion.identity;

    // Web drive model (play.html update() 4442-4465 + driftTick 3726,
    // CP=null defaults, boost off): 3 gears + super gear, drift state.
    // Per-vehicle so each car keeps its own gear across switches (the web
    // keeps one global gear; per-vehicle is the Unity equivalent).
    public int gear = 1;                 // 1..3
    public bool superG = false;
    public float driftSlip = 0f, driftDir = 1f, driftScore = 0f, burn = 0f;
    public bool driftOn = false;
    public float extraSpinR = 0f;        // rear-wheel extra spin rate, rad/s (drift/burnout)

    // paint state
    public Color? paint = null;
    public readonly List<(Renderer rend, int slot, Material mat)> paintOrig = new List<(Renderer, int, Material)>();
    // moto vertex-colour paint state
    public readonly Dictionary<MeshFilter, Color[]> motoOrigColors = new Dictionary<MeshFilter, Color[]>();

    // hazard segments
    public class HazSeg
    {
        public Material mat; public bool rear;
        public int side;   // -1 left / +1 right (P4: moto manual indicators; web bikeInd splits by x sign, +X = left)
        public bool baseEmissionOn; public Color baseEmission;
    }
    public readonly List<HazSeg> hazSegs = new List<HazSeg>();

    // inspect mode (showcase clip via Playables)
    public Animator anim;
    public PlayableGraph inspectGraph;
    public bool inspectPlaying = false;

    public static string CleanMatName(Material m)
    {
        if (m == null) return "";
        string n = m.name;
        // Strip ALL trailing " (Instance)" suffixes: FixTextures instantiates
        // every material once (one suffix), then CarLights' CloneSlot copies a
        // material again and the copy constructor appends a second suffix --
        // "Material_776 (Instance) (Instance)" defeated single-strip matching
        // and silently zeroed the M4 sweep split (fix round, DiagTool18/19).
        while (n.EndsWith(" (Instance)")) n = n.Substring(0, n.Length - " (Instance)".Length);
        return n;
    }

    public static Transform FindDeep(Transform root, string name)
    {
        if (root.name == name) return root;
        for (int i = 0; i < root.childCount; i++)
        {
            var r = FindDeep(root.GetChild(i), name);
            if (r != null) return r;
        }
        return null;
    }

    static IEnumerable<(Transform t, string path)> WalkPaths(Transform root, string prefix)
    {
        string p = prefix + "/" + root.name;
        yield return (root, p);
        for (int i = 0; i < root.childCount; i++)
            foreach (var x in WalkPaths(root.GetChild(i), p)) yield return x;
    }

    // ---- wheels (Godot _register_car_wheels port) ----
    public void RegisterWheels()
    {
        foreach (var wn in new[] { "Wheel_FL", "Wheel_FR", "Wheel_RL", "Wheel_RR" })
        {
            var pivot = FindDeep(visual, wn);
            if (pivot != null)
            {
                wheels[wn] = pivot;
                wheelBaseRot[pivot] = pivot.localRotation;
                wheelSpinDeg[pivot] = 0f;
                if (wn == "Wheel_FL" || wn == "Wheel_FR") frontPivots.Add(pivot);
            }
        }
        if (wheels.Count == 4)
        {
            var lp = new Dictionary<string, Vector3>();
            foreach (var kv in wheels) lp[kv.Key] = visual.InverseTransformPoint(kv.Value.position);
            var fc = (lp["Wheel_FL"] + lp["Wheel_FR"]) * 0.5f;
            var rc = (lp["Wheel_RL"] + lp["Wheel_RR"]) * 0.5f;
            noseLocal = (fc - rc).normalized;
            wheelbase = Vector3.Distance(fc, rc);
            trackF = Vector3.Distance(lp["Wheel_FL"], lp["Wheel_FR"]);
            // Names are truthful on the Unity conversions (P2 bench:
            // FL x<0<FR x, front z>0 on all four cars); still assign by
            // measured side so a lying node name cannot flip Ackermann.
            bool flIsLeft = lp["Wheel_FL"].x <= lp["Wheel_FR"].x;
            frontLeft = wheels[flIsLeft ? "Wheel_FL" : "Wheel_FR"];
            frontRight = wheels[flIsLeft ? "Wheel_FR" : "Wheel_FL"];
            wheelRF = fc.y; wheelRR = rc.y; wheelR = fc.y;
            var carRight = root.rotation * Vector3.right;
            foreach (var kv in wheels)
            {
                var axle = kv.Value.rotation * Vector3.right;
                spinSign[kv.Value] = Vector3.Dot(axle, carRight) < 0f ? -1f : 1f;
            }
            Debug.Log($"VEH {id} nose={noseLocal} wheelbase={wheelbase:F2} rf={wheelRF:F3} rr={wheelRR:F3}");
            MeasureTireWidths();
        }
        else Debug.LogWarning($"VEH {id} WHEELS_MISSING count={wheels.Count}");
    }

    // P5: tyre width from the wheel's own renderers: every bounds
    // corner into visual-local space, lateral (x) extent = the width
    // of tyre+rim the road sees. Clamped to sane road-tyre widths so
    // a stray caliper/arch mesh in the pivot cannot fatten the mark.
    public void MeasureTireWidths()
    {
        foreach (var kv in wheels)
        {
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (var r in kv.Value.GetComponentsInChildren<Renderer>())
            {
                var b = r.bounds;
                for (int i = 0; i < 8; i++)
                {
                    var c = new Vector3((i & 1) == 0 ? b.min.x : b.max.x,
                                        (i & 2) == 0 ? b.min.y : b.max.y,
                                        (i & 4) == 0 ? b.min.z : b.max.z);
                    float lx = visual.InverseTransformPoint(c).x;
                    lo = Mathf.Min(lo, lx); hi = Mathf.Max(hi, lx);
                }
            }
            float w = hi > lo ? hi - lo : 0f;
            tireWidth[kv.Key] = isMoto ? Mathf.Clamp(w, 0.08f, 0.24f)   // X5 rear 225 mm
                                       : Mathf.Clamp(w, 0.15f, 0.40f);
            if (w <= 0.01f) tireWidth[kv.Key] = isMoto ? 0.13f : 0.26f;
        }
        var parts = new System.Collections.Generic.List<string>();
        foreach (var kv in tireWidth) parts.Add(kv.Key + "=" + kv.Value.ToString("F3"));
        Debug.Log($"VEH_TIRE {id} " + string.Join(" ", parts));
    }

    public void UpdateWheelVisuals(float visSteerDeg, float speed, float dt)
    {
        if (steerNode != null) steerNode.localRotation = SteerQuat(steerNode, visSteerDeg) * steerBaseRot;
        foreach (var kv in wheels)
        {
            var node = kv.Value;
            bool front = frontPivots.Contains(node);
            float r = front ? wheelRF : wheelRR;
            if (r <= 0.01f) r = wheelR;
            float sgn = spinSign.TryGetValue(node, out var s) ? s : 1f;
            float spin = wheelSpinDeg[node] - sgn * speed / r * dt * Mathf.Rad2Deg;
            // Drift/burnout rear-wheel extra spin (web st.spinR): same sign
            // as forward rolling, rear wheels only.
            if (!front && extraSpinR != 0f) spin -= sgn * extraSpinR * dt * Mathf.Rad2Deg;
            spin = Mathf.Repeat(spin + 180f, 360f) - 180f;
            wheelSpinDeg[node] = spin;
            var q = wheelBaseRot[node] * Quaternion.AngleAxis(spin, Vector3.right);
            if (!isMoto && front) q = SteerQuat(node, AckermannDeg(node, visSteerDeg)) * q;
            node.localRotation = q;
        }
    }

    // P2: real-car Ackermann split. visSteerDeg is the bicycle angle;
    // the inner front tyre turns more than the outer (M4 at full lock:
    // inner ~37 deg / outer ~28 deg for a 32 deg bicycle angle, matching
    // a real sedan's 30-35 deg class lock with inner/outer difference).
    // Before this both tyres took the same 31.5 deg and the M4 read as
    // under-steered next to the other cars (user report; P2 bench
    // measured all five at exactly 31.5 deg, no mechanical loss).
    // Inner is capped at 40 deg so the Silvia (web maxSteer 0.64 rad)
    // cannot swing its inner tyre into the arch. Moto: single wheel,
    // unchanged. Physics steer (carSteer/yaw) is untouched -- visual only.
    float AckermannDeg(Transform node, float bicycleDeg)
    {
        if (isMoto || trackF < 0.5f || wheelbase < 0.5f) return bicycleDeg;
        float a = Mathf.Abs(bicycleDeg);
        if (a < 0.05f) return bicycleDeg;
        float r = wheelbase / Mathf.Tan(a * Mathf.Deg2Rad);
        float inner = Mathf.Atan(wheelbase / Mathf.Max(0.3f, r - trackF * 0.5f)) * Mathf.Rad2Deg;
        float outer = Mathf.Atan(wheelbase / (r + trackF * 0.5f)) * Mathf.Rad2Deg;
        inner = Mathf.Min(inner, 40f);
        bool isInner = bicycleDeg > 0f ? node == frontRight : node == frontLeft;
        return Mathf.Sign(bicycleDeg) * (isInner ? inner : outer);
    }

    // Steering rotation about the car's own up axis, with the axis
    // MEASURED into the node's parent frame from current world
    // orientations: axis_parent = Inverse(parent.rotation) *
    // (root.rotation * up). The rigid parent chain makes this value
    // frame-invariant, so computing it per call is exact. The old code
    // pre-multiplied Euler(0, deg, 0), which silently assumes every
    // pivot's parent frame has +Y as the car's up. That holds on the
    // M4/Silvia (parent +Y IS world up; the measured axis comes out
    // (0,1,0) and the result is identical), but the geyges Rolls
    // conversions park their wheel pivots under parents whose +Y
    // points along the car (Wraith +Z-forward, Dawn -Z-backward):
    // DiagTool23 measured steer twist 0.0 deg with the axle tilting
    // sin(32 deg) -- the wheels tumbled up-down instead of yawing,
    // exactly the user's 2026-12-09 phone report. The spin composition
    // is untouched, so fixing the steer axis cannot break rolling.
    Quaternion SteerQuat(Transform node, float deg)
    {
        var parent = node.parent;
        if (parent == null || root == null) return Quaternion.Euler(0f, deg, 0f);
        // X5 rake axis (web STEER_AX, play.html:2390): the moto steers
        // about (0,cos0.45,-sin0.45) in root space, 25.8 deg raked, so
        // the front axle (almost on the axis line) barely translates
        // at full lock (web measured +-0.0014 m). Cars keep the
        // vertical axis -- isMoto branch isolates them completely.
        Vector3 axisRoot = isMoto
            ? new Vector3(0f, Mathf.Cos(0.45f), -Mathf.Sin(0.45f))
            : Vector3.up;
        var axis = Quaternion.Inverse(parent.rotation) * (root.rotation * axisRoot);
        if (axis.sqrMagnitude < 1e-6f) return Quaternion.Euler(0f, deg, 0f);
        return Quaternion.AngleAxis(deg, axis.normalized);
    }

    // ---- paint (Godot _paint_match port) ----
    public static bool PaintMatch(string vId, Material mat)
    {
        string n = CleanMatName(mat);
        switch (vId)
        {
            case "m4": return n == "Material_692";
            case "silvia":
                if (n == "RPS13.001" || n == "RPS13_carbon_fiber.002") return true;
                if (n.StartsWith("RPS13."))
                {
                    var seg = n.Split('.');
                    if (seg.Length > 1 && int.TryParse(seg[1], out _)) return mat.mainTexture != null;
                }
                return false;
            case "moto_ev": return false;
        }
        string ln = n.ToLowerInvariant();
        if (ln.Contains("secondary") || ln.Contains("livery") || ln.Contains("matteblack") || ln.Contains("painted")) return false;
        return ln.Contains("carpaint") || ln.Contains("__paint__") || ln.Contains("paint.0") || ln.Contains("paint__");
    }

    public int paintIdx = -1;   // index into GameMain's 27-colour web palette (-1 = factory)

    public int ApplyPaint(Color col) { return ApplyPaintFull(col, -1f, -1f, -1); }

    // Full paint: colour + PBR finish (roughness/metalness from the web
    // GXSHOP table). Negative rough/metal leaves the material's own finish.
    public int ApplyPaintFull(Color col, float rough, float metal, int idx)
    {
        paintIdx = idx;
        if (isMoto) return PaintMoto(col);
        int hits = 0;
        foreach (var r in visual.GetComponentsInChildren<Renderer>())
        {
            var mats = r.materials;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null || !PaintMatch(id, mats[i])) continue;
                bool recorded = false;
                foreach (var rec in paintOrig) if (rec.rend == r && rec.slot == i) recorded = true;
                if (!recorded) paintOrig.Add((r, i, mats[i]));
                var nm = new Material(mats[i]);
                nm.mainTexture = null;         // pure colour paint (Godot rule)
                nm.color = col;
                if (rough >= 0f)
                {
                    if (nm.HasProperty("_Roughness")) nm.SetFloat("_Roughness", rough);
                    if (nm.HasProperty("_Glossiness")) nm.SetFloat("_Glossiness", 1f - rough);
                    if (nm.HasProperty("_Smoothness")) nm.SetFloat("_Smoothness", 1f - rough);
                }
                if (metal >= 0f && nm.HasProperty("_Metallic")) nm.SetFloat("_Metallic", metal);
                // Vertex-colour-baked surfaces (Rolls): Godot's paint disables
                // vertex_color_use_as_albedo so the pure colour shows; mirror
                // that by swapping the clone back to Standard. ResetPaint
                // restores the original vertex-colour material.
                if (nm.shader != null && nm.shader.name == "Custom/VertexColorLit")
                    nm.shader = Shader.Find("Standard");
                mats[i] = nm;
                hits++;
            }
            r.materials = mats;
        }
        paint = col;
        Debug.Log($"PAINT {id} surfaces={hits} col={col}");
        return hits;
    }

    public void ResetPaint()
    {
        if (isMoto)
        {
            // Legacy vertex-colour path (old GLB body) is now empty, but the
            // new ev_white material path records into paintOrig -- restore
            // those too before clearing.
            foreach (var rec in paintOrig)
            {
                var mats = rec.rend.materials;
                if (rec.slot < mats.Length) mats[rec.slot] = rec.mat;
                rec.rend.materials = mats;
            }
            paintOrig.Clear();
            foreach (var kv in motoOrigColors)
            {
                var mesh = kv.Key.sharedMesh;
                if (mesh != null && mesh.isReadable) mesh.colors = kv.Value;
            }
            motoOrigColors.Clear();
            paint = null;
            paintIdx = -1;
            return;
        }
        foreach (var rec in paintOrig)
        {
            var mats = rec.rend.materials;
            if (rec.slot < mats.Length) mats[rec.slot] = rec.mat;
            rec.rend.materials = mats;
        }
        paintOrig.Clear();
        paint = null;
        paintIdx = -1;
    }

    // E-moto paint: X5 body sides are owner-photo textures and cannot
    // be sprayed (web X5 has no paint system); paint recolours ONLY
    // the white edge parts (fairing/fender wall material "white" /
    // "x5_white"; legacy buildEV shell "ev_white" kept for the
    // placeholder). Photo/edge-dark materials are never touched.
    // Originals are recorded in paintOrig so ResetPaint restores them.
    int PaintMoto(Color col)
    {
        int changed = 0;
        foreach (var r in visual.GetComponentsInChildren<Renderer>())
        {
            var mats = r.materials;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                string mn = CleanMatName(mats[i]);
                if (mn != "ev_white" && mn != "white" && mn != "x5_white" && mn != "x5_wall_white") continue;
                bool recorded = false;
                foreach (var rec in paintOrig) if (rec.rend == r && rec.slot == i) recorded = true;
                if (!recorded) paintOrig.Add((r, i, mats[i]));
                var nm = new Material(mats[i]);
                nm.color = col;
                mats[i] = nm;
                changed++;
            }
            r.materials = mats;
        }
        paint = col;
        Debug.Log($"PAINT moto_ev surfaces={changed} col={col}");
        return changed;
    }

    // ---- hazards (Godot _setup_hazards port; amber 0xff9a1f) ----
    public static readonly Color HazAmber = new Color(1.0f, 0.604f, 0.122f);

    static bool HazRule(string vId, string path, string matName, out bool rear)
    {
        rear = false;
        switch (vId)
        {
            case "m4":
                if (path.Contains("drl_") && matName.Contains("Material_776")) { rear = false; return true; }
                if (path.Contains("taillight_") && matName.Contains("Material_739")) { rear = true; return true; }
                return false;
            case "silvia":
                if (matName.Contains("signals_typex")) { rear = false; return true; }
                if (path.Contains("taillight_") && matName.Contains("kouki")) { rear = true; return true; }
                return false;
            case "wraith":
                if (path.Contains("taillight_") && matName.Contains("glass.021")) { rear = true; return true; }
                // Godot splits the front band by |x|>=0.50; Unity registers the
                // whole band surface (documented simplification in PORT_PLAN).
                if (path.Contains("body_skin") && matName.Contains("glass.008")) { rear = false; return true; }
                return false;
            case "dawn":
                if (path.Contains("headlight_") && matName.Contains("emitter_ch1.003")) { rear = false; return true; }
                if (path.Contains("taillight_") && matName.Contains("emitter_ch1.007")) { rear = true; return true; }
                return false;
            case "moto_ev":
                // X5: rear amber boxes only (amber_RL/RR), no front
                // indicators on the real bike. Manual stalk/hazard
                // flashing of the rear boxes is a deliberate deviation
                // from the web original (constant-on) so the moto
                // matches the four cars' controls. Legacy buildEV
                // amber_f/amber_r boxes still register.
                if (path.Contains("amber_R") || path.Contains("amber_r")) { rear = true; return true; }
                if (path.Contains("amber_f")) { rear = false; return true; }
                return false;
        }
        return false;
    }

    public void SetupHazards()
    {
        hazSegs.Clear();
        int nf = 0, nr = 0;
        foreach (var (t, path) in WalkPaths(visual, ""))
        {
            var r = t.GetComponent<Renderer>();
            if (r == null) continue;
            var mats = r.materials;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                if (!HazRule(id, path, CleanMatName(mats[i]), out bool rear)) continue;
                var clone = new Material(mats[i]);
                mats[i] = clone;
                // P4 side: renderer bounds centre in visual-local space;
                // +X is the car's left (web headlight_L convention).
                float lx = visual.InverseTransformPoint(r.bounds.center).x;
                // X5 node names are authoritative for side (amber_RL is
                // the bike's left box whatever the FBX x-sign ended up).
                int side = path.Contains("amber_RL") ? -1
                         : path.Contains("amber_RR") ? 1
                         : lx >= 0f ? -1 : 1;
                hazSegs.Add(new HazSeg
                {
                    mat = clone,
                    rear = rear,
                    side = side,
                    baseEmissionOn = clone.IsKeywordEnabled("_EMISSION"),
                    baseEmission = clone.GetColor("_EmissionColor"),
                });
                if (rear) nr++; else nf++;
            }
            r.materials = mats;
        }
        Debug.Log($"HAZ_SETUP {id} front_segs={nf} rear_segs={nr}");
    }

    // P4 manual indicators for the moto (its amber boxes live here, not
    // in CarLights plainSegs): same 0.8 s cycle / 0.45 lit window / rear
    // +0.12 phase as every other carrier. Hazard overrides the stalk.
    public void ApplyIndicators(int indicator, bool hazard, float t)
    {
        foreach (var seg in hazSegs)
        {
            float ph = Mathf.Repeat(t + (seg.rear ? 0.12f : 0f), 0.8f);
            bool lit = (hazard || indicator == seg.side) && ph < 0.45f;
            if (lit)
            {
                seg.mat.EnableKeyword("_EMISSION");
                seg.mat.SetColor("_EmissionColor", HazAmber * 3.5f);
            }
            else
            {
                if (seg.baseEmissionOn) seg.mat.EnableKeyword("_EMISSION");
                else seg.mat.DisableKeyword("_EMISSION");
                seg.mat.SetColor("_EmissionColor", seg.baseEmission);
            }
        }
    }

    public void ApplyHazards(bool litFront, bool litRear)
    {
        foreach (var seg in hazSegs)
        {
            bool lit = seg.rear ? litRear : litFront;
            if (lit)
            {
                seg.mat.EnableKeyword("_EMISSION");
                seg.mat.SetColor("_EmissionColor", HazAmber * 3.5f);
            }
            else
            {
                if (seg.baseEmissionOn) seg.mat.EnableKeyword("_EMISSION");
                else seg.mat.DisableKeyword("_EMISSION");
                seg.mat.SetColor("_EmissionColor", seg.baseEmission);
            }
        }
    }

    // ---- inspect mode: loop the model's own showcase clip (Godot rule) ----
    public void SetInspect(bool on, ClipLibrary lib)
    {
        var clip = lib != null ? lib.Find(id) : null;
        if (on && clip != null)
        {
            if (anim == null)
            {
                anim = visual.GetComponent<Animator>();
                if (anim == null) anim = visual.gameObject.AddComponent<Animator>();
                anim.runtimeAnimatorController = null;
                anim.applyRootMotion = false;
            }
            if (!inspectPlaying)
            {
                AnimationPlayableUtilities.PlayClip(anim, clip, out inspectGraph);
                inspectPlaying = true;
                Debug.Log($"INSPECT {id} playing {clip.name}");
            }
        }
        else if (inspectPlaying)
        {
            if (inspectGraph.IsValid()) inspectGraph.Destroy();
            inspectPlaying = false;
            if (anim != null) anim.Rebind();
            NormalizePanels();   // Rebind restores the asset bind pose -- which is the OPEN pose on the Dawn
            Debug.Log($"INSPECT {id} stopped");
        }
    }

    // Dawn bind-pose defect (DiagTool14/15): the converted FBX bakes the
    // left door OPEN -- boneDoorLF_3's bind euler is (356.24, 1.10, 295.07)
    // while the right door, both Wraith doors and every *_close clip agree
    // on closed. Apply the doorLF_close clip's own end pose to the LF
    // chain (positions already match bind; only rotations are written).
    // Self-check of the rest of the fleet: Wraith doors bind ~identity,
    // M4 door hinge nodes are symmetric/closed, Silvia panels are fused
    // into the body, moto_ev has no door assembly -- Dawn LF is the only
    // baked-open panel. Must be re-applied after inspect stops (Rebind).
    public void NormalizePanels()
    {
        if (id != "dawn" || visual == null) return;
        SetBoneEuler("boneDoorLF_3", new Vector3(0f, 0f, -0.002f));
        SetBoneEuler("boneDoorLFPistonUpperAimL_a_2", new Vector3(0f, 0f, 0.002f));
        SetBoneEuler("boneDoorLFPistonUpperL_a_4", new Vector3(358.297f, 90.023f, 269.239f));
        Debug.Log("DAWN LF door chain set to doorLF_close end pose (bind pose bakes it open)");
    }

    void SetBoneEuler(string boneName, Vector3 euler)
    {
        foreach (var t in visual.GetComponentsInChildren<Transform>(true))
            if (t.name == boneName) { t.localEulerAngles = euler; return; }
    }
}
