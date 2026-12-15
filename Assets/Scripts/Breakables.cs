using System.Collections.Generic;
using UnityEngine;
#if UNITY_6000_0_OR_NEWER
using PhysicsMaterialAlias = UnityEngine.PhysicsMaterial;
using PhysicsMaterialCombineAlias = UnityEngine.PhysicsMaterialCombine;
#else
using PhysicsMaterialAlias = UnityEngine.PhysicMaterial;
using PhysicsMaterialCombineAlias = UnityEngine.PhysicMaterialCombine;
#endif

// Knockable street props + pushable parked cars (collision-feel round,
// 2026-12-14). Props stay static and batched until hit:
//   * build time: a world builder (ShenzhenBuilder lamps, NewCity
//     cones/bins/bollards/benches/lamps) registers each prop as an
//     Instance (its render parts + its own primitive static colliders)
//     instead of merging it into the chunk meshes; FinishBuild merges
//     the instances per cell/material into Batch meshes, so the draw
//     cost stays one renderer per cell and material.
//   * hit: GameMain's sweep reports the collider, TryGet maps it to
//     the Instance, ImpactFeedback.Resolve gives the impulse (the car
//     loses m_car * dv = J, so a 3 kg cone barely slows it), and Knock
//     swaps the instance for a dynamic Rigidbody proxy with the real
//     mass / CoM / inertia, applies J at the contact point and lets
//     PhysX tumble it (gravity, friction, bounce). The batch is rebuilt
//     without the instance and its static colliders are disabled.
//   * lamps (breakaway poles) shear at the base: the proxy is the pole
//     + housing with CoM at 40 % height, a hinged lamp head that swings
//     and may tear off on landing, the luminaire flickers and goes dark;
//     a flat base plate stays behind (built static by the builder).
//   * tall poles (Lamp/LampSmall/SignPole/TrafficLight) do NOT take the
//     free-body impulse (2026-12-14 真机反馈: the lamp flew metres
//     through the air). The base shears and the pole TOPPLES about its
//     base pivot: modest initial angular velocity scaled by impact,
//     then gravity torque about the base accelerates the fall like a
//     real falling pole (inverted-pendulum alpha = (g/Lc) sin(theta)).
//     Base displacement is capped at 0.35 m even at very high speed;
//     on ground contact the proxy goes dynamic with damped velocities
//     and settles under friction. The car still pays the full shear +
//     dynamic impulse in ImpactFeedback, so lamps are not free to
//     plough through; below breakVn they stay rigid obstacles.
//   * despawn: asleep 20 s, alive 30 s, or 150 m from the player -> the
//     proxy is destroyed; the prop returns to its spot once the player
//     is 300 m away (outside prop draw distance). At most MaxActive
//     dynamic bodies (oldest prop proxy recycled first).
//   * parked cars (fleet) get a temporary Rigidbody on the
//     road plane (Y and roll/pitch frozen) with tyre friction applied
//     here (0.5 g along its axis, 0.8 g sideways), and turn static
//     again once stopped.
//   * 2026-12-14 (真机反馈): road guardrails (W-beam), median
//     railings, lot/airport fences and the coastal guardrail are cut
//     into ~2.5-3 m sections (PropKind.GuardRail / Fence, real per-
//     section mass 25-55 kg set by the builder, long box proxy), and
//     signal masts with their cantilever arm + heads are PropKind.
//     TrafficLight (250-400 kg from the real size, CoM over the arm,
//     extra arm box collider, heads flicker and go dark). Below its
//     breakaway speed every one of them is a rigid static obstacle.
//     Batch rebuilds after a knock/restore are deferred to Tick (one
//     rebuild per dirty batch per frame, not one per knock).
// Proxies live on DebrisLayer (13), which GameMain's car sweep and
// ground probes exclude; PhysX still collides them with the car body
// box, the ground and the world.
public static class Breakables
{
    public const int DebrisLayer = 13;
    // 2026-12-14: 24 -> 36 (guardrail/fence sections come off in runs
    // when a car ploughs along a barrier). A proxy is one box/capsule
    // Rigidbody; 36 sleeping-or-tumbling boxes stay well inside a phone
    // PhysX budget (the oldest prop proxy is recycled first).
    public const int MaxActive = 36;
    public const float DespawnSleepSec = 20f;
    public const float DespawnAgeSec = 30f;
    public const float DespawnDist = 150f;
    public const float RestoreDist = 300f;

    public class Part
    {
        public Material mat;
        public Vector3[] v, n;          // template or own geometry
        public Vector2[] uv;
        public Color32[] cols;          // per-vertex (own geometry) or null
        public Color32 col = new Color32(255, 255, 255, 255);
        public int[] t;
        public Vector3 pos;             // template placement (own geometry: zero)
        public float yawDeg;
        public float scale = 1f;
        public int group;               // 0 = main body, 1 = lamp head (hinged)
        public bool emissive;           // goes dark when knocked
        public bool tangents;
        public bool shadows = true;
        public float cull;              // >0: renderer distance cull (builder hook)
    }

    public class Instance
    {
        public ImpactFeedback.PropKind kind;
        public Vector3 pivot;           // base centre on the ground
        public float yawDeg;
        public float height;            // actual breakable height (lamp: pole top)
        public float length;            // >0: horizontal length along local X (fence/guardrail section)
        public float mass;              // >0: real mass of this instance (overrides the kind default)
        public Vector3 armEnd;          // != 0: local tip of a cantilever arm (signal mast) -> extra box collider
        public bool hasCom; public Vector3 comLocal;   // CoM in the prop frame (mast + arm + heads)
        public Vector3 headAnchor;      // local (prop frame) hinge point of the head
        public readonly List<Part> parts = new List<Part>();
        public readonly List<Collider> colliders = new List<Collider>();
        public readonly List<Batch> batches = new List<Batch>();
        public bool knocked, restorePending;
        public DebrisBody proxy;
        public ImpactFeedback.PropSpec Spec
        {
            get
            {
                var s = ImpactFeedback.Spec(kind);
                if (height > 0f) s.height = height;
                if (length > 0f) s.length = length;
                if (mass > 0f) s.mass = mass;
                if (hasCom && s.height > 0f) s.comFrac = Mathf.Clamp01(comLocal.y / s.height);
                return s;
            }
        }
    }

    public class Batch
    {
        public GameObject go;
        public MeshFilter mf;
        public MeshRenderer mr;
        public Material mat;
        public bool tangents;
        public readonly List<KeyValuePair<Instance, Part>> items = new List<KeyValuePair<Instance, Part>>();

        public void Rebuild()
        {
            var v = new List<Vector3>(); var n = new List<Vector3>(); var uv = new List<Vector2>();
            var c = new List<Color32>(); var t = new List<int>();
            foreach (var kv in items)
            {
                if (kv.Key.knocked) continue;
                AppendPart(kv.Value, Vector3.zero, Quaternion.identity, v, n, uv, c, t);
            }
            var old = mf.sharedMesh;
            if (t.Count == 0) { mf.sharedMesh = null; mr.enabled = false; }
            else
            {
                var m = new Mesh { name = "BRK_" + go.name };
                if (v.Count > 65000) m.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
                m.SetVertices(v); m.SetNormals(n); m.SetUVs(0, uv); m.SetColors(c); m.SetTriangles(t, 0);
                m.RecalculateBounds();
                if (tangents) m.RecalculateTangents();
                m.UploadMeshData(true);
                mf.sharedMesh = m;
                mr.enabled = true;
            }
            if (old != null) Object.Destroy(old);
        }
    }

    // Transform a part into (origin, rotation) space: world -> local is
    // worldToLocalRot * (p - origin).
    static void AppendPart(Part p, Vector3 origin, Quaternion worldToLocal,
                           List<Vector3> v, List<Vector3> n, List<Vector2> uv, List<Color32> c, List<int> t)
    {
        int i0 = v.Count;
        float cy = Mathf.Cos(p.yawDeg * Mathf.Deg2Rad), sy = Mathf.Sin(p.yawDeg * Mathf.Deg2Rad);
        for (int k = 0; k < p.v.Length; k++)
        {
            var a = p.v[k]; var nn = p.n[k];
            var w = p.pos + new Vector3(a.x * cy + a.z * sy, a.y, -a.x * sy + a.z * cy) * p.scale;
            var wn = new Vector3(nn.x * cy + nn.z * sy, nn.y, -nn.x * sy + nn.z * cy);
            v.Add(worldToLocal * (w - origin));
            n.Add(worldToLocal * wn);
            uv.Add(p.uv[k]);
            c.Add(p.cols != null ? p.cols[k] : p.col);
        }
        for (int k = 0; k < p.t.Length; k++) t.Add(i0 + p.t[k]);
    }

    static readonly Dictionary<int, Instance> byCollider = new Dictionary<int, Instance>();
    // Batch meshes to rebuild once at the end of the frame (Tick): a car
    // ploughing along a fence knocks several sections per frame, each in
    // the same cell batch -- one rebuild per batch per frame, not per knock.
    static readonly HashSet<Batch> dirty = new HashSet<Batch>();
    public static void FlushRebuilds()
    {
        if (dirty.Count == 0) return;
        foreach (var b in dirty) if (b != null && b.go != null) b.Rebuild();
        dirty.Clear();
    }
    static readonly List<Instance> all = new List<Instance>();
    static readonly List<DebrisBody> active = new List<DebrisBody>();
    static Transform debrisRoot;
    static float restoreTimer;
    static readonly Dictionary<Material, Material> offMats = new Dictionary<Material, Material>();
    public static int KnockCount { get; private set; }
    public static int LastBuildTris { get; private set; }
    public static int ActiveCount { get { return active.Count; } }
    public static int InstanceCount { get { return all.Count; } }

    public static void Clear()
    {
        foreach (var d in active) if (d != null && d.carMode) d.ReleaseCar();
        active.Clear();
        dirty.Clear();
        byCollider.Clear();
        all.Clear();
        debrisRoot = null;
        KnockCount = 0;
    }

    public static Instance Begin(ImpactFeedback.PropKind kind, Vector3 pivot, float yawDeg, float height)
    {
        var inst = new Instance { kind = kind, pivot = pivot, yawDeg = yawDeg, height = height };
        all.Add(inst);
        return inst;
    }

    public static void AddCollider(Instance inst, Collider c)
    {
        if (inst == null || c == null) return;
        inst.colliders.Add(c);
        byCollider[c.GetInstanceID()] = inst;
    }

    public static bool TryGet(Collider c, out Instance inst)
    {
        inst = null;
        if (c == null) return false;
        return byCollider.TryGetValue(c.GetInstanceID(), out inst) && !inst.knocked;
    }

    // Merge every registered, not yet batched instance into per-cell,
    // per-material batch meshes under parent. hook (optional) receives
    // each new batch renderer and the part's cull distance.
    public static int FinishBuild(Transform parent, float cellSize, System.Action<Renderer, float> hook)
    {
        var root = new GameObject("Breakables");
        root.transform.SetParent(parent, false);
        var dr = new GameObject("Debris");
        dr.transform.SetParent(parent, false);
        debrisRoot = dr.transform;
        var map = new Dictionary<string, Batch>();
        int made = 0;
        foreach (var inst in all)
        {
            if (inst.batches.Count > 0) continue;
            int cx = Mathf.FloorToInt(inst.pivot.x / cellSize), cz = Mathf.FloorToInt(inst.pivot.z / cellSize);
            foreach (var p in inst.parts)
            {
                if (p.mat == null || p.t == null || p.t.Length == 0) continue;
                string key = cx + "_" + cz + "_" + p.mat.GetInstanceID();
                Batch b;
                if (!map.TryGetValue(key, out b))
                {
                    var go = new GameObject("brk_" + p.mat.name + "_" + cx + "_" + cz);
                    go.transform.SetParent(root.transform, false);
                    b = new Batch { go = go, mat = p.mat, tangents = p.tangents };
                    b.mf = go.AddComponent<MeshFilter>();
                    b.mr = go.AddComponent<MeshRenderer>();
                    b.mr.sharedMaterial = p.mat;
                    b.mr.shadowCastingMode = p.shadows ? UnityEngine.Rendering.ShadowCastingMode.On
                                                       : UnityEngine.Rendering.ShadowCastingMode.Off;
                    b.mr.receiveShadows = !p.emissive;
                    b.mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.BlendProbesAndSkybox;
                    map[key] = b;
                    made++;
                    if (hook != null) hook(b.mr, p.cull);
                }
                b.items.Add(new KeyValuePair<Instance, Part>(inst, p));
                if (!inst.batches.Contains(b)) inst.batches.Add(b);
            }
        }
        foreach (var b in map.Values) b.Rebuild();
        int tris = 0;
        foreach (var inst in all) foreach (var p in inst.parts) if (p.t != null) tris += p.t.Length / 3;
        LastBuildTris = tris;
        Debug.Log("BREAKABLES tris=" + tris + " instances=" + all.Count + " batches=" + made + " colliders=" + byCollider.Count);
        return made;
    }

    // ---- knock: static instance -> dynamic proxy ----
    public static DebrisBody Knock(Instance inst, Vector3 impulse, Vector3 point)
    {
        if (inst == null || inst.knocked) return null;
        while (active.Count >= MaxActive)
        {
            DebrisBody victim = null;
            foreach (var d in active) if (d != null && !d.carMode) { victim = d; break; }
            if (victim == null) break;
            Despawn(victim);
        }
        inst.knocked = true;
        inst.restorePending = false;
        foreach (var c in inst.colliders) if (c != null) c.enabled = false;
        foreach (var b in inst.batches) dirty.Add(b);   // rebuilt in Tick, after the drive step
        KnockCount++;

        var spec = inst.Spec;
        var rot = Quaternion.Euler(0f, inst.yawDeg, 0f);
        var inv = Quaternion.Inverse(rot);
        var go = new GameObject("debris_" + inst.kind);
        go.layer = DebrisLayer;
        if (debrisRoot != null) go.transform.SetParent(debrisRoot, false);
        go.transform.SetPositionAndRotation(inst.pivot, rot);
        var db = go.AddComponent<DebrisBody>();
        db.inst = inst;
        inst.proxy = db;
        bool hasHead = false;
        foreach (var p in inst.parts) if (p.group == 1) { hasHead = true; break; }

        BuildGroupMeshes(go.transform, inst, 0, inst.pivot, inv, db);
        var pm = MakePhysMat(spec);
        // main collider in the prop frame
        bool longBox = inst.kind == ImpactFeedback.PropKind.Bench || inst.kind == ImpactFeedback.PropKind.GuardRail
                       || inst.kind == ImpactFeedback.PropKind.Fence;
        if (longBox)
        {
            var bc = go.AddComponent<BoxCollider>();
            bc.center = new Vector3(0f, spec.height * 0.5f, 0f);
            bc.size = new Vector3(spec.length, spec.height, spec.radius * 2f);
            bc.sharedMaterial = pm;
        }
        else
        {
            var cc = go.AddComponent<CapsuleCollider>();
            float r = Mathf.Max(0.05f, inst.kind == ImpactFeedback.PropKind.Lamp || inst.kind == ImpactFeedback.PropKind.LampSmall
                                        ? spec.radius : spec.radius * 0.9f);
            cc.radius = r;
            cc.height = Mathf.Max(spec.height, r * 2f);
            cc.center = new Vector3(0f, spec.height * 0.5f, 0f);
            cc.direction = 1;
            cc.sharedMaterial = pm;
            if (inst.armEnd.sqrMagnitude > 1e-4f)
            {
                // cantilever arm of a signal mast: a thin box from the
                // mast top to the arm tip, so the fallen mast lies on it
                var top = new Vector3(0f, inst.armEnd.y, 0f);
                var tip = inst.armEnd;
                var ab = go.AddComponent<BoxCollider>();
                var mid = (top + tip) * 0.5f;
                var d = tip - top; float alen = d.magnitude;
                // axis-aligned in the prop frame: builders put the arm on local +Z
                ab.center = mid;
                ab.size = new Vector3(0.35f, 0.9f, Mathf.Max(0.2f, alen));
                ab.sharedMaterial = pm;
            }
        }
        var rb = go.AddComponent<Rigidbody>();
        rb.mass = spec.mass;
        rb.useGravity = true;
        rb.interpolation = RigidbodyInterpolation.Interpolate;
        rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        rb.maxDepenetrationVelocity = 3f;
        rb.centerOfMass = inst.hasCom ? inst.comLocal : new Vector3(0f, spec.height * spec.comFrac, 0f);
        rb.inertiaTensor = ImpactFeedback.PropInertia(spec);
        rb.inertiaTensorRotation = Quaternion.identity;
        SetDamping(rb, 0.02f, 0.08f);
        db.rb = rb;

        if (hasHead)
        {
            // sibling, not child: nested Rigidbodies fight the transform
            // hierarchy; the hinge does the coupling.
            var hgo = new GameObject("debris_head");
            hgo.layer = DebrisLayer;
            if (debrisRoot != null) hgo.transform.SetParent(debrisRoot, false);
            hgo.transform.SetPositionAndRotation(inst.pivot + rot * inst.headAnchor, rot);
            db.headGo = hgo;
            BuildGroupMeshes(hgo.transform, inst, 1, inst.pivot + rot * inst.headAnchor, inv, db);
            var hb = LocalBounds(inst, 1, inst.pivot + rot * inst.headAnchor, inv);
            var hbc = hgo.AddComponent<BoxCollider>();
            hbc.center = hb.center;
            hbc.size = Vector3.Max(hb.size, new Vector3(0.15f, 0.12f, 0.15f));
            hbc.sharedMaterial = pm;
            var hrb = hgo.AddComponent<Rigidbody>();
            hrb.mass = 18f;
            hrb.interpolation = RigidbodyInterpolation.Interpolate;
            hrb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            hrb.maxDepenetrationVelocity = 3f;
            SetDamping(hrb, 0.02f, 0.3f);
            var hj = hgo.AddComponent<HingeJoint>();
            hj.connectedBody = rb;
            hj.anchor = Vector3.zero;
            // swing about the horizontal axis across the arm
            hj.axis = Vector3.right;
            hj.useLimits = true;
            hj.limits = new JointLimits { min = -25f, max = 25f, bounciness = 0.2f };
            hj.useSpring = true;
            hj.spring = new JointSpring { spring = 900f, damper = 25f, targetPosition = 0f };
            hj.breakForce = 9000f;      // luminaire may tear off on landing
            hj.breakTorque = 4000f;
            hj.enableCollision = false;
            db.head = hrb;
        }
        bool tallPole = inst.kind == ImpactFeedback.PropKind.Lamp
                        || inst.kind == ImpactFeedback.PropKind.LampSmall
                        || inst.kind == ImpactFeedback.PropKind.SignPole
                        || inst.kind == ImpactFeedback.PropKind.TrafficLight;
        if (tallPole)
        {
            // Shear at the base, topple about the base pivot (see header).
            // impulse here is the dynamic part only (shear already taken
            // off the car); |J|/mass is the CoM speed the free body would
            // have had, used purely to scale the initial tilt rate.
            var dir = impulse; dir.y = 0f;
            if (dir.sqrMagnitude < 1e-4f) { dir = point - inst.pivot; dir.y = 0f; }
            dir = dir.sqrMagnitude > 1e-4f ? dir.normalized : Vector3.forward;
            float vnProxy = impulse.magnitude / Mathf.Max(1f, spec.mass);
            float hScale = Mathf.Clamp(Mathf.Sqrt(6f / Mathf.Max(1f, spec.height)), 0.8f, 1.6f);
            float omega0 = Mathf.Clamp(0.16f + 0.06f * vnProxy, 0.22f, 0.95f) * hScale;
            float comH = Mathf.Max(0.2f, inst.hasCom ? inst.comLocal.y : spec.height * spec.comFrac);
            var inertia = ImpactFeedback.PropInertia(spec);
            float iCom = (inertia.x + inertia.z) * 0.5f;
            float iBase = iCom + spec.mass * comH * comH;
            // Earliest ground contact: pole top, cantilever arm tip and
            // lamp head projected into the topple plane (a mast arm
            // hits ground at ~41 deg, long before the pole is flat --
            // handing over only at pole-flat ploughed the arm under).
            float contactAngle = 1.53f;
            var probePts = new System.Collections.Generic.List<Vector3>
                { new Vector3(0f, spec.height, 0f) };
            if (inst.armEnd.sqrMagnitude > 1e-4f)
            {
                probePts.Add(inst.armEnd - new Vector3(0f, 0.55f, 0f));   // head bottom below arm
                probePts.Add(new Vector3(-inst.armEnd.x, inst.armEnd.y - 0.55f, -inst.armEnd.z)); // double-arm lamps
            }
            if (hasHead) probePts.Add(inst.headAnchor + new Vector3(0f, 0.3f, 0f));
            foreach (var pp in probePts)
            {
                var off = rot * pp;
                float dAlong = Vector3.Dot(off, dir);
                if (dAlong > 0.2f && off.y > 0.5f)
                    contactAngle = Mathf.Min(contactAngle, Mathf.Atan2(off.y - 0.15f, dAlong));
            }
            contactAngle = Mathf.Clamp(contactAngle, 0.35f, 1.53f);
            db.BeginTopple(dir, inst.pivot, rot, omega0,
                           iBase / Mathf.Max(1f, spec.mass * comH),   // Lc, equivalent pendulum length
                           spec.height, Mathf.Clamp((vnProxy - 6f) * 0.10f, 0f, 0.8f),
                           contactAngle,
                           inst.hasCom ? inst.comLocal : new Vector3(0f, comH, 0f));
            Debug.Log("TOPPLE kind=" + inst.kind + " vnProxy=" + vnProxy.ToString("F1")
                      + " omega0=" + omega0.ToString("F2") + " Lc=" + db.toppleLc.ToString("F1"));
        }
        else rb.AddForceAtPosition(impulse, point, ForceMode.Impulse);
        db.isLamp = inst.kind == ImpactFeedback.PropKind.Lamp || inst.kind == ImpactFeedback.PropKind.LampSmall
                    || inst.kind == ImpactFeedback.PropKind.TrafficLight;   // signal heads go dark too
        active.Add(db);
        Debug.Log("BREAK kind=" + inst.kind + " J=" + impulse.magnitude.ToString("F0") + " at=(" + inst.pivot.x.ToString("F1") + "," + inst.pivot.z.ToString("F1")
                  + ") active=" + active.Count);
        return db;
    }

    static void BuildGroupMeshes(Transform parent, Instance inst, int group, Vector3 origin, Quaternion inv, DebrisBody db)
    {
        var byMat = new Dictionary<Material, List<Part>>();
        foreach (var p in inst.parts)
        {
            if (p.group != group || p.mat == null) continue;
            List<Part> l;
            if (!byMat.TryGetValue(p.mat, out l)) { l = new List<Part>(); byMat[p.mat] = l; }
            l.Add(p);
        }
        foreach (var kv in byMat)
        {
            var v = new List<Vector3>(); var n = new List<Vector3>(); var uv = new List<Vector2>();
            var c = new List<Color32>(); var t = new List<int>();
            bool emissive = false, tangents = false;
            foreach (var p in kv.Value) { AppendPart(p, origin, inv, v, n, uv, c, t); emissive |= p.emissive; tangents |= p.tangents; }
            if (t.Count == 0) continue;
            var go = new GameObject("mesh_" + kv.Key.name);
            go.layer = DebrisLayer;
            go.transform.SetParent(parent, false);
            var m = new Mesh { name = "DEB_" + kv.Key.name };
            if (v.Count > 65000) m.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            m.SetVertices(v); m.SetNormals(n); m.SetUVs(0, uv); m.SetColors(c); m.SetTriangles(t, 0);
            m.RecalculateBounds();
            if (tangents) m.RecalculateTangents();
            go.AddComponent<MeshFilter>().sharedMesh = m;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = kv.Key;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
            db.meshes.Add(m);
            if (emissive) { db.emissive.Add(mr); db.onMats.Add(kv.Key); }
        }
    }

    static Bounds LocalBounds(Instance inst, int group, Vector3 origin, Quaternion inv)
    {
        var b = new Bounds(Vector3.zero, Vector3.zero); bool first = true;
        var v = new List<Vector3>(); var n = new List<Vector3>(); var uv = new List<Vector2>();
        var c = new List<Color32>(); var t = new List<int>();
        foreach (var p in inst.parts) if (p.group == group) AppendPart(p, origin, inv, v, n, uv, c, t);
        foreach (var p in v) { if (first) { b = new Bounds(p, Vector3.zero); first = false; } else b.Encapsulate(p); }
        return b;
    }

    static readonly Dictionary<int, PhysicsMaterialAlias> physMats = new Dictionary<int, PhysicsMaterialAlias>();
    static PhysicsMaterialAlias MakePhysMat(ImpactFeedback.PropSpec s)
    {
        int key = Mathf.RoundToInt(s.bounciness * 100f) * 1000 + Mathf.RoundToInt(s.friction * 100f);
        PhysicsMaterialAlias m;
        if (physMats.TryGetValue(key, out m) && m != null) return m;
        m = new PhysicsMaterialAlias("debris_" + key);
        m.dynamicFriction = s.friction + 0.1f;   // tumbling on asphalt
        m.staticFriction = s.friction + 0.2f;
        m.bounciness = s.bounciness;
        m.frictionCombine = PhysicsMaterialCombineAlias.Average;
        m.bounceCombine = PhysicsMaterialCombineAlias.Average;
        physMats[key] = m;
        return m;
    }

    static void SetDamping(Rigidbody rb, float lin, float ang)
    {
#if UNITY_6000_0_OR_NEWER
        rb.linearDamping = lin; rb.angularDamping = ang;
#else
        rb.drag = lin; rb.angularDrag = ang;
#endif
    }

    public static Material OffMaterial(Material src)
    {
        if (src == null) return null;
        // per source material (a signal head carries red AND green lenses;
        // the old single-slot cache re-created a material every flicker frame)
        if (offMats.TryGetValue(src, out var cached) && cached != null) return cached;
        var m = new Material(src) { name = src.name + "_off" };
        if (m.HasProperty("_EmissionColor")) m.SetColor("_EmissionColor", Color.black);
        if (m.HasProperty("_Color")) m.SetColor("_Color", new Color(0.18f, 0.18f, 0.19f));
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", new Color(0.18f, 0.18f, 0.19f));
        m.DisableKeyword("_EMISSION");
        offMats[src] = m;
        return m;
    }

    public static void Despawn(DebrisBody d)
    {
        if (d == null) { active.Remove(d); return; }
        active.Remove(d);
        if (d.carMode) { d.ReleaseCar(); return; }
        if (d.inst != null) { d.inst.proxy = null; d.inst.restorePending = true; }
        d.DestroyProxy();
    }

    static void Restore(Instance inst)
    {
        inst.knocked = false;
        inst.restorePending = false;
        foreach (var c in inst.colliders) if (c != null) c.enabled = true;
        foreach (var b in inst.batches) if (b.go != null) dirty.Add(b);
    }

    // Once per frame from GameMain.
    public static void Tick(float dt, Vector3 playerPos)
    {
        for (int i = active.Count - 1; i >= 0; i--)
        {
            var d = active[i];
            if (d == null) { active.RemoveAt(i); continue; }
            if (d.carMode) { if (d.released) active.RemoveAt(i); continue; }
            d.age += dt;
            if (d.rb != null && d.rb.IsSleeping()) d.sleepT += dt; else d.sleepT = 0f;
            float dist = (d.transform.position - playerPos).magnitude;
            if (d.sleepT > DespawnSleepSec || d.age > DespawnAgeSec || dist > DespawnDist || d.transform.position.y < -50f)
                Despawn(d);
        }
        restoreTimer -= dt;
        if (restoreTimer <= 0f)
        {
            restoreTimer = 0.5f;
            float rd2 = RestoreDist * RestoreDist;
            foreach (var inst in all)
                if (inst.restorePending && (inst.pivot - playerPos).sqrMagnitude > rd2) Restore(inst);
        }
        FlushRebuilds();
    }

    // ---- pushable parked cars ----
    public static Rigidbody WakeCar(Transform root, float mass, BoxCollider body)
    {
        if (root == null) return null;
        var rb = root.GetComponent<Rigidbody>();
        if (rb != null) return rb;
        while (active.Count >= MaxActive)
        {
            DebrisBody victim = null;
            foreach (var d in active) if (d != null && !d.carMode) { victim = d; break; }
            if (victim == null) break;
            Despawn(victim);
        }
        rb = root.gameObject.AddComponent<Rigidbody>();
        rb.mass = mass;
        rb.useGravity = false;
        rb.constraints = RigidbodyConstraints.FreezePositionY | RigidbodyConstraints.FreezeRotationX | RigidbodyConstraints.FreezeRotationZ;
        rb.interpolation = RigidbodyInterpolation.Interpolate;
        rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
        rb.maxDepenetrationVelocity = 2f;
        if (body != null)
        {
            rb.centerOfMass = new Vector3(body.center.x, 0.5f, body.center.z);
            float iy = ImpactFeedback.YawInertia(mass, body.size.z, body.size.x);
            rb.inertiaTensor = new Vector3(iy, iy, iy);
            rb.inertiaTensorRotation = Quaternion.identity;
        }
        SetDamping(rb, 0f, 0.05f);
        var db = root.gameObject.AddComponent<DebrisBody>();
        db.carMode = true;
        db.rb = rb;
        active.Add(db);
        return rb;
    }

    public static void ReleaseCar(Transform root)
    {
        if (root == null) return;
        var db = root.GetComponent<DebrisBody>();
        if (db != null && db.carMode) { db.ReleaseCar(); active.Remove(db); }
    }

    public static bool IsAwakeCar(Transform root)
    {
        return root != null && root.GetComponent<Rigidbody>() != null;
    }
}

// Unity 6 renamed PhysicMaterial -> PhysicsMaterial and
// Rigidbody.velocity -> linearVelocity; the aliases above and these
// helpers keep the file compiling against both (the offline check
// uses 2022.3 reference assemblies, the project is 6000.0).
public static class RigidbodyCompat
{
    public static Vector3 GetVel(this Rigidbody rb)
    {
#if UNITY_6000_0_OR_NEWER
        return rb.linearVelocity;
#else
        return rb.velocity;
#endif
    }
    public static void SetVel(this Rigidbody rb, Vector3 v)
    {
#if UNITY_6000_0_OR_NEWER
        rb.linearVelocity = v;
#else
        rb.velocity = v;
#endif
    }
}

// Runtime side of one knocked prop proxy or one pushed parked car.
public class DebrisBody : MonoBehaviour
{
    public Breakables.Instance inst;
    public Rigidbody rb, head;
    public GameObject headGo;
    public bool carMode, released, isLamp;
    public float age, sleepT;
    // Tall-pole topple about the base pivot (Breakables.Knock).
    public bool toppling;
    public Vector3 toppleDir, toppleAxis, toppleBase;
    public Quaternion toppleRot0;
    public float toppleAngle, toppleOmega, toppleLc, toppleHeight;
    float toppleSlide, toppleSlideVel;
    float toppleContactAngle = 1.53f;
    Vector3 toppleComLocal, headOff0;
    Quaternion headRot0;

    public void BeginTopple(Vector3 dir, Vector3 basePos, Quaternion rot0,
                            float omega0, float lc, float height, float slideVel,
                            float contactAngle, Vector3 comLocal)
    {
        toppling = true;
        toppleDir = dir;
        toppleAxis = Vector3.Cross(Vector3.up, dir).normalized;
        toppleBase = basePos;
        toppleRot0 = rot0;
        toppleAngle = 0f;
        toppleOmega = omega0;
        toppleLc = Mathf.Max(0.5f, lc);
        toppleHeight = height;
        toppleSlide = 0f;
        toppleSlideVel = slideVel;
        toppleContactAngle = contactAngle;
        toppleComLocal = comLocal;
        if (rb != null) { rb.isKinematic = true; rb.sleepThreshold = 0f; }
        // Head rides kinematically with the pole during topple (a
        // dynamic hinge against transform-set motion snaps/tears);
        // it goes dynamic again at ground contact.
        if (head != null && headGo != null)
        {
            head.isKinematic = true;
            headOff0 = headGo.transform.position - basePos;
            headRot0 = headGo.transform.rotation;
        }
    }
    public readonly List<MeshRenderer> emissive = new List<MeshRenderer>();
    public readonly List<Mesh> meshes = new List<Mesh>();
    public readonly List<Material> onMats = new List<Material>();   // lit material per emissive renderer
    float flickT;
    float carStill;

    // Breakaway lamp: luminaire flickers as the pole shears, then dark.
    static readonly float[] FlickerEdges = { 0.05f, 0.11f, 0.19f, 0.24f, 0.36f };

    void Update()
    {
        if (!isLamp || emissive.Count == 0) return;
        if (flickT > 1f) return;
        flickT += Time.deltaTime;
        int k = 0;
        while (k < FlickerEdges.Length && flickT > FlickerEdges[k]) k++;
        bool on = k < FlickerEdges.Length && (k % 2 == 0);   // on/off/on/off/dim-on, then dark
        for (int i = 0; i < emissive.Count; i++)
        {
            var mr = emissive[i];
            if (mr == null || i >= onMats.Count) continue;
            mr.sharedMaterial = on ? onMats[i] : Breakables.OffMaterial(onMats[i]);
        }
    }

    void FixedUpdate()
    {
        if (toppling && rb != null)
        {
            // Inverted pendulum about the sheared base: gravity torque
            // accelerates the tilt, the base stays put (slide from a very
            // hard hit is friction-killed and hard-capped at 0.35 m).
            float tdt = Time.fixedDeltaTime;
            float alpha = 9.81f / toppleLc * Mathf.Sin(toppleAngle);
            toppleOmega += alpha * tdt;
            toppleAngle += toppleOmega * tdt;
            if (toppleSlideVel > 0f)
            {
                toppleSlide = Mathf.Min(0.35f, toppleSlide + toppleSlideVel * tdt);
                toppleSlideVel = Mathf.Max(0f, toppleSlideVel - 1.6f * tdt);
            }
            var toppleQ = Quaternion.AngleAxis(toppleAngle * Mathf.Rad2Deg, toppleAxis);
            var baseNow = toppleBase + toppleDir * toppleSlide;
            rb.MovePosition(baseNow);
            rb.MoveRotation(toppleQ * toppleRot0);
            if (head != null && headGo != null)
            {
                head.MovePosition(baseNow + toppleQ * headOff0);
                head.MoveRotation(toppleQ * headRot0);
            }
            float topH = toppleHeight * Mathf.Cos(toppleAngle);
            if (toppleAngle >= toppleContactAngle || topH <= 0.18f)
            {
                // Ground contact: hand over to PhysX with damped
                // velocities -- a small settle/bounce under friction,
                // never a launch. Head hinge may tear off now (its
                // breakForce is far above topple-phase hinge loads).
                toppling = false;
                rb.isKinematic = false;
                rb.sleepThreshold = 0.005f;
                // Keep a real share of the fall energy: CoM tangential
                // velocity + 60% angular, friction/damping settle it.
                var comOff = toppleQ * (toppleRot0 * toppleComLocal);
                rb.SetVel(Vector3.Cross(toppleAxis, comOff) * toppleOmega * 0.6f
                          + toppleDir * toppleSlideVel * 0.3f);
                rb.angularVelocity = toppleAxis * toppleOmega * 0.6f;
                if (head != null)
                {
                    head.isKinematic = false;
                    head.SetVel(Vector3.Cross(toppleAxis, toppleQ * headOff0) * toppleOmega * 0.6f);
                    head.angularVelocity = toppleAxis * toppleOmega * 0.6f;
                }
#if UNITY_6000_0_OR_NEWER
                rb.linearDamping = 0.35f; rb.angularDamping = 0.8f;
#else
                rb.drag = 0.35f; rb.angularDrag = 0.8f;
#endif
                Debug.Log("TOPPLE_LAND kind=" + (inst != null ? inst.kind.ToString() : "?")
                          + " omega=" + toppleOmega.ToString("F2")
                          + " baseSlide=" + toppleSlide.ToString("F2"));
            }
            return;
        }
        // Parked car pushed by the player: tyre friction on the road plane.
        if (!carMode || rb == null || released) return;
        float dt = Time.fixedDeltaTime;
        var v = rb.GetVel(); v.y = 0f;
        var f = transform.forward; f.y = 0f; f.Normalize();
        var r = new Vector3(f.z, 0f, -f.x);
        float vf = Vector3.Dot(v, f), vr = Vector3.Dot(v, r);
        // rolling with handbrake on the rear only ~0.5 g; sideways ~0.8 g
        vf = Mathf.Sign(vf) * Mathf.Max(0f, Mathf.Abs(vf) - 0.5f * 9.81f * dt);
        vr = Mathf.Sign(vr) * Mathf.Max(0f, Mathf.Abs(vr) - 0.8f * 9.81f * dt);
        rb.SetVel(f * vf + r * vr);
        var w = rb.angularVelocity;
        float wy = w.y;
        wy = Mathf.Sign(wy) * Mathf.Max(0f, Mathf.Abs(wy) * Mathf.Exp(-dt / 0.5f) - 2.0f * dt);
        rb.angularVelocity = new Vector3(0f, wy, 0f);
        if (Mathf.Abs(vf) + Mathf.Abs(vr) < 0.05f && Mathf.Abs(wy) < 0.05f) carStill += dt; else carStill = 0f;
        if (carStill > 0.3f) ReleaseCar();
    }

    public void ReleaseCar()
    {
        if (released) return;
        released = true;
        if (rb != null) Destroy(rb);
        rb = null;
        Destroy(this);
    }

    public void DestroyProxy()
    {
        foreach (var m in meshes) if (m != null) Destroy(m);
        meshes.Clear();
        if (headGo != null) Destroy(headGo);
        Destroy(gameObject);
    }
}
