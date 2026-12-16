using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

// =====================================================================
// 车流系统 TrafficSystem (ai2-traffic, 2026-12-15) -- v2.
//
// Only runs on the 深城 map. Lanes come from
// Resources/Shenzhen/sz_traffic_roads.txt (exported from the same
// gen_layout.py road table the map is built from): right-hand traffic,
// real lane widths and urban speed limits (60/50/30/40/80 km/h).
//
// What a traffic car does, every frame:
//  * follows its lane centre, keeps a 2.5 m + 1.4 s gap to the car ahead,
//    accelerates/brakes at real passenger-car rates (2.2 / 5.5 m/s^2,
//    8 m/s^2 emergency);
//  * looks ahead with a box sweep the width of the car: anything solid in
//    its lane -- a parked car, the player's car, a person standing in the
//    road, a crashed car -- makes it brake and stop behind it, never drive
//    through it;
//  * stopped behind something that does not move for 3 s, it changes to a
//    free neighbouring lane (signals, 3 s lateral move) and passes;
//  * obeys timed signals at every major junction, slows to ~20 km/h to
//    turn, picks straight/left/right from the lane it is in;
//  * is a solid kinematic body while it drives. When the player rams it,
//    GameMain's car-car impulse solver (ImpactFeedback) gets a real mass
//    for it (TrafficSystem.TryGetPushable) and the car turns into a free
//    rigid body that is shoved, spins and skids to a stop on tyre friction
//    (0.8 g); 4 s after it settles it rejoins the lane if it is still on
//    it, otherwise it stays where it ended up like a real crashed car.
// Cars only exist around the player: spawned 45-230 m away (never in the
// player's face), weighted so the roads closest to the player -- the four
// around the block he is on -- are the densest, despawned beyond 290 m.
// Models: CarLibrary (real cars), varied so neighbours never share a model
// and colour; luxury cars mixed in rarely.
//
// WIRING (Rabbit, GameMain):
//   1. after the 深城 map is built:  TrafficSystem.EnsureFor(playerTransform)
//      each switch car/walk:          TrafficSystem.SetPlayer(t)
//      leaving 深城:                  TrafficSystem.Shutdown()
//   2. settings: toggle TrafficSettings.Enabled, slider TrafficSettings.Count (0..120, default 40)
//   3. PushableCar(): before the fleet loop add
//        if (TrafficSystem.TryGetPushable(c, out root, out mass, out body)) return true;
//      (makes rams physical; Breakables.WakeCar then returns the car's own Rigidbody)
//   4. 抢车: TrafficSystem.Instance.FindHijackable(pos, 4f) -> Hijack(car) returns the
//      CarLibrary GameObject (root/visual/Body+Wheel_FL..RR, nose +Z, CarInfo with real
//      size + spec) for GameMain to turn into a drivable Vehicle.
//   5. OnCarHit(car, impulse) event fires for the wanted system.
// =====================================================================

public static class TrafficSettings
{
    const string KeyOn = "traffic_on", KeyCount = "traffic_count";
    public const int MaxCount = 120, DefaultCount = 40;

    public static bool Enabled
    {
        get { return PlayerPrefs.GetInt(KeyOn, 1) != 0; }
        set { PlayerPrefs.SetInt(KeyOn, value ? 1 : 0); PlayerPrefs.Save(); }
    }

    public static int Count
    {
        get { return Mathf.Clamp(PlayerPrefs.GetInt(KeyCount, DefaultCount), 0, MaxCount); }
        set { PlayerPrefs.SetInt(KeyCount, Mathf.Clamp(value, 0, MaxCount)); PlayerPrefs.Save(); }
    }
}

public class TrafficSystem : MonoBehaviour
{
    public static TrafficSystem Instance { get; private set; }
    public static event Action<TrafficCar, float> OnCarHit;

    // ---- tuning (metres, seconds, SI) ----
    const float SpawnMin = 45f, SpawnMax = 230f, Despawn = 290f;
    const float SpawnGap = 16f;
    const float StandGap = 2.5f;
    const float TimeGap = 1.4f;
    const float Accel = 2.2f, Brake = 5.5f, HardBrake = 8f;
    const float StopLineBack = 1.0f;
    const int GroundLayer = 11, FoliageLayer = 9, DebrisLayer = 13, BuildingLayer = 12;
    const float SignalGreen = 22f, SignalAmber = 3f, SignalAllRed = 2f;
    const float TyreMu = 0.8f;                 // skid friction after a crash
    internal const int SweepMask = ~((1 << GroundLayer) | (1 << FoliageLayer) | (1 << DebrisLayer) | (1 << BuildingLayer));

    Transform player;
    readonly List<TrafficPath> paths = new List<TrafficPath>();
    readonly List<TrafficPath> lanePaths = new List<TrafficPath>();
    readonly Dictionary<long, TrafficNode> nodes = new Dictionary<long, TrafficNode>();
    readonly List<TrafficCar> cars = new List<TrafficCar>();
    readonly List<TrafficCar> toRemove = new List<TrafficCar>();
    readonly List<CarLibrary.Spec> trafficSpecs = new List<CarLibrary.Spec>();
    Transform root;
    float spawnTimer, lodTimer;
    bool built;
    static bool warnedNoModels;

    // ================================================================ wiring
    public static TrafficSystem EnsureFor(Transform playerTransform)
    {
        if (Instance == null)
        {
            var go = new GameObject("TrafficSystem");
            Instance = go.AddComponent<TrafficSystem>();
        }
        Instance.player = playerTransform;
        return Instance;
    }

    public static void SetPlayer(Transform t) { if (Instance != null) Instance.player = t; }

    public static void Shutdown()
    {
        if (Instance == null) return;
        Destroy(Instance.gameObject);
        Instance = null;
    }

    public int ActiveCount { get { return cars.Count; } }
    public IList<TrafficCar> Cars { get { return cars; } }

    void OnDestroy() { if (Instance == this) Instance = null; }

    // GameMain PushableCar hook: a traffic car the player's car is about to hit.
    public static bool TryGetPushable(Collider c, out Transform root, out float mass, out BoxCollider body)
    {
        root = null; mass = 0f; body = null;
        if (c == null) return false;
        var tc = c.GetComponentInParent<TrafficCar>();
        if (tc == null) return false;
        tc.MakeDynamic(true);
        root = tc.transform; mass = tc.Mass; body = tc.GetComponent<BoxCollider>();
        return body != null;
    }

    // ================================================================ build
    void Build()
    {
        built = true;
        root = transform;
        foreach (var s in CarLibrary.All)
            if (s.kind == CarLibrary.Kind.Car || s.kind == CarLibrary.Kind.Luxury) trafficSpecs.Add(s);
        var ta = Resources.Load<TextAsset>("Shenzhen/sz_traffic_roads");
        if (ta == null) { Debug.LogWarning("TRAFFIC no Resources/Shenzhen/sz_traffic_roads -- disabled"); return; }
        var roads = new List<RoadRec>();
        foreach (var raw in ta.text.Split('\n'))
        {
            var l = raw.Trim();
            if (l.Length == 0 || l[0] != 'R') continue;
            var p = l.Split(' ');
            if (p.Length < 9) continue;
            var r = new RoadRec();
            r.id = p[1]; r.kind = p[2]; r.alongX = p[3] == "x";
            r.c = F(p[4]); r.a0 = F(p[5]); r.a1 = F(p[6]); r.hw = F(p[7]);
            r.oneway = int.Parse(p[8], CultureInfo.InvariantCulture);
            roads.Add(r);
        }
        foreach (var a in roads)
        {
            a.cuts.Add(a.a0); a.cuts.Add(a.a1);
            foreach (var b in roads)
            {
                if (a.alongX == b.alongX) continue;
                if (a.a0 - 0.01f <= b.c && b.c <= a.a1 + 0.01f && b.a0 - 0.01f <= a.c && a.c <= b.a1 + 0.01f)
                {
                    a.cuts.Add(b.c);
                    a.crossHw[Mathf.RoundToInt(b.c * 10f)] = b.hw;
                    var n = NodeAt(a.alongX ? b.c : a.c, a.alongX ? a.c : b.c);
                    n.signalised = a.kind != "LS" && b.kind != "LS";
                }
            }
            a.cuts.Sort();
        }
        foreach (var r in roads) BuildLanes(r);
        foreach (var lp in lanePaths) Connect(lp);
        // neighbour lanes (same road segment, same direction) for lane changes
        foreach (var a in lanePaths)
            foreach (var b in lanePaths)
                if (a != b && a.road == b.road && a.dir == b.dir && Mathf.Abs(a.startNodeOnRoad - b.startNodeOnRoad) < 0.5f && Mathf.Abs(a.lane - b.lane) == 1)
                    a.neighbours.Add(b);
        Debug.Log($"TRAFFIC built roads={roads.Count} lanes={lanePaths.Count} paths={paths.Count} nodes={nodes.Count} models={trafficSpecs.Count}");
    }

    static float F(string s) { return float.Parse(s, CultureInfo.InvariantCulture); }

    TrafficNode NodeAt(float x, float z)
    {
        long key = ((long)Mathf.RoundToInt(x * 10f) << 32) ^ (uint)Mathf.RoundToInt(z * 10f);
        TrafficNode n;
        if (!nodes.TryGetValue(key, out n)) { n = new TrafficNode { pos = new Vector3(x, 0f, z), phaseOffset = UnityEngine.Random.Range(0f, 50f) }; nodes[key] = n; }
        return n;
    }

    TrafficNode FindNode(float x, float z)
    {
        long key = ((long)Mathf.RoundToInt(x * 10f) << 32) ^ (uint)Mathf.RoundToInt(z * 10f);
        TrafficNode n; nodes.TryGetValue(key, out n); return n;
    }

    // lane centre offsets from road centre, right of travel direction; k=0 innermost
    static float[] LaneOffsets(RoadRec r)
    {
        switch (r.kind)
        {
            case "BV": return new[] { 4.75f, 8.25f, 11.75f, 15.25f };   // 3 m half median + 4 x 3.5
            case "SC": return new[] { 1.75f, 5.25f };
            case "LS": return new[] { 1.75f };
            case "EX": return new[] { 3.125f, 6.875f, 10.625f };          // 0.5 barrier + 0.75 + 3 x 3.75
            case "FR": return new[] { -1.75f, 1.75f };                     // one-way, absolute offsets
        }
        return new[] { 1.75f };
    }

    static float SpeedFor(string kind)
    {
        switch (kind)
        {
            case "BV": return 60f / 3.6f;
            case "SC": return 50f / 3.6f;
            case "LS": return 30f / 3.6f;
            case "FR": return 40f / 3.6f;
            case "EX": return 80f / 3.6f;
        }
        return 40f / 3.6f;
    }

    void BuildLanes(RoadRec r)
    {
        var offs = LaneOffsets(r);
        for (int dir = -1; dir <= 1; dir += 2)
        {
            if (r.oneway != 0 && dir != r.oneway) continue;
            for (int k = 0; k < offs.Length; k++)
            {
                float off = offs[k];
                float lat = r.alongX ? r.c - dir * off : r.c + dir * off;
                if (r.oneway != 0) lat = r.c + off;
                for (int i = 0; i + 1 < r.cuts.Count; i++)
                {
                    float u0 = r.cuts[i], u1 = r.cuts[i + 1];
                    if (u1 - u0 < 1f) continue;
                    float t0 = Trim(r, u0), t1 = Trim(r, u1);
                    float from = dir > 0 ? u0 + t0 : u1 - t1;
                    float to = dir > 0 ? u1 - t1 : u0 + t0;
                    if (Mathf.Abs(to - from) < 6f) continue;
                    var a = r.alongX ? new Vector3(from, 0f, lat) : new Vector3(lat, 0f, from);
                    var b = r.alongX ? new Vector3(to, 0f, lat) : new Vector3(lat, 0f, to);
                    var p = new TrafficPath();
                    p.pts = new[] { a, b };
                    p.Finish();
                    p.speed = SpeedFor(r.kind);
                    p.road = r; p.lane = k; p.laneCount = offs.Length; p.dir = dir; p.isLane = true;
                    p.endNodeOnRoad = dir > 0 ? u1 : u0;
                    p.startNodeOnRoad = dir > 0 ? u0 : u1;
                    p.endNode = r.alongX ? FindNode(p.endNodeOnRoad, r.c) : FindNode(r.c, p.endNodeOnRoad);
                    p.startNode = r.alongX ? FindNode(p.startNodeOnRoad, r.c) : FindNode(r.c, p.startNodeOnRoad);
                    if (r.oneway != 0)
                    {
                        // k=0 is the left lane in the direction of travel
                        var fwd = (b - a).normalized; var right = new Vector3(fwd.z, 0f, -fwd.x);
                        float side = Vector3.Dot(new Vector3(r.alongX ? 0f : lat - r.c, 0f, r.alongX ? lat - r.c : 0f), right);
                        p.lane = side < 0 ? 0 : 1;
                    }
                    paths.Add(p); lanePaths.Add(p);
                }
            }
        }
    }

    static float Trim(RoadRec r, float u)
    {
        float hw;
        if (r.crossHw.TryGetValue(Mathf.RoundToInt(u * 10f), out hw)) return hw + 1.5f;
        return 0.5f;
    }

    static Vector3 Dir(TrafficPath p) { return (p.pts[p.pts.Length - 1] - p.pts[0]).normalized; }

    void Connect(TrafficPath inc)
    {
        var n = inc.endNode;
        var din = Dir(inc);
        var outs = new List<TrafficPath>();
        if (n != null)
        {
            foreach (var o in lanePaths)
            {
                if (o.startNode != n || o == inc) continue;
                var dout = Dir(o);
                float dot = Vector3.Dot(din, dout);
                if (dot < -0.5f) continue;
                float cross = din.x * dout.z - din.z * dout.x;   // > 0: left turn
                bool straight = dot > 0.5f;
                bool left = !straight && cross > 0f;
                bool right = !straight && cross < 0f;
                int inOuter = inc.laneCount - 1, outOuter = o.laneCount - 1;
                if (straight && Mathf.Abs(o.lane - Mathf.Min(inc.lane, outOuter)) > 0) continue;
                if (right && !(inc.lane == inOuter && o.lane == outOuter)) continue;
                if (left && !(inc.lane == 0 && o.lane == 0)) continue;
                outs.Add(o);
            }
            if (outs.Count == 0)
            {
                foreach (var o in lanePaths)
                {
                    if (o.startNode != n || o == inc) continue;
                    if (Vector3.Dot(din, Dir(o)) < -0.5f) continue;
                    outs.Add(o);
                }
            }
        }
        if (outs.Count == 0)
        {
            foreach (var o in lanePaths)
                if (o.road == inc.road && o.dir == -inc.dir && o.lane == 0 && Mathf.Abs(o.startNodeOnRoad - inc.endNodeOnRoad) < 0.5f) outs.Add(o);
        }
        foreach (var o in outs)
        {
            var a = inc.pts[inc.pts.Length - 1];
            var b = o.pts[0];
            var ctrl = LineMeet(a, din, b, Dir(o));
            var t = new TrafficPath();
            const int N = 10;
            t.pts = new Vector3[N + 1];
            for (int i = 0; i <= N; i++)
            {
                float s = i / (float)N;
                t.pts[i] = (1 - s) * (1 - s) * a + 2 * (1 - s) * s * ctrl + s * s * b;
            }
            t.Finish();
            float bend = 1f - Mathf.Clamp01(Vector3.Dot(din, Dir(o)));
            t.speed = Mathf.Lerp(Mathf.Min(inc.speed, o.speed), 20f / 3.6f, bend);
            t.next = new List<TrafficPath> { o };
            t.from = inc;
            paths.Add(t);
            inc.next.Add(t);
        }
    }

    static Vector3 LineMeet(Vector3 a, Vector3 da, Vector3 b, Vector3 db)
    {
        float den = da.x * db.z - da.z * db.x;
        if (Mathf.Abs(den) < 1e-3f) return (a + b) * 0.5f;
        var d = b - a;
        float t = (d.x * db.z - d.z * db.x) / den;
        return a + da * t;
    }

    // ================================================================ signals
    bool IsGreen(TrafficPath inc)
    {
        var n = inc.endNode;
        if (n == null || !n.signalised) return true;
        float half = SignalGreen + SignalAmber + SignalAllRed;
        float t = Mathf.Repeat(Time.time + n.phaseOffset, 2f * half);
        bool xPhase = t < half;
        float tin = xPhase ? t : t - half;
        bool mine = inc.road.alongX == xPhase;
        return mine && tin < SignalGreen + SignalAmber * 0.5f;
    }

    // ================================================================ update
    void Update()
    {
        if (player == null) return;
        if (!TrafficSettings.Enabled) { if (cars.Count > 0) ClearAll(); return; }
        if (!built) Build();
        if (lanePaths.Count == 0) return;
        if (trafficSpecs.Count == 0)
        {
            if (!warnedNoModels) { warnedNoModels = true; Debug.LogWarning("TRAFFIC no car models -- nothing spawned"); }
            return;
        }
        float dt = Mathf.Min(Time.deltaTime, 0.05f);
        var pp = player.position;

        int target = TrafficSettings.Count;
        toRemove.Clear();
        foreach (var c in cars)
        {
            if (c == null) { toRemove.Add(c); continue; }
            if (Flat(c.transform.position - pp) > Despawn) toRemove.Add(c);
        }
        int excess = cars.Count - toRemove.Count - target;
        for (int i = cars.Count - 1; i >= 0 && excess > 0; i--)
        {
            var c = cars[i];
            if (c == null || toRemove.Contains(c)) continue;
            if (Flat(c.transform.position - pp) < 60f) continue;   // never pop one in front of the player
            toRemove.Add(c); excess--;
        }
        foreach (var c in toRemove) Remove(c, true);

        spawnTimer -= dt;
        if (spawnTimer <= 0f && cars.Count < target)
        {
            spawnTimer = 0.05f;
            for (int i = 0; i < 2 && cars.Count < target; i++) TrySpawn(pp);
        }

        foreach (var c in cars) Drive(c, dt);
        for (int i = cars.Count - 1; i >= 0; i--) if (cars[i] != null && cars[i].dead) Remove(cars[i], true);

        lodTimer -= dt;
        if (lodTimer <= 0f)
        {
            lodTimer = 0.5f;
            foreach (var c in cars) c.UpdateLod(Flat(c.transform.position - pp));
            // real headlight beams only on the few cars nearest the player (mobile budget)
            bool night = CarLamps.IsNight;
            cars.Sort((a, b) => (a == null || b == null) ? 0 : Flat(a.transform.position - pp).CompareTo(Flat(b.transform.position - pp)));
            for (int i = 0; i < cars.Count; i++)
                if (cars[i] != null && cars[i].lamps != null) cars[i].lamps.SetRealLights(night && i < CarLamps.RealLightBudget && Flat(cars[i].transform.position - pp) < 70f);
        }
    }

    static float Flat(Vector3 v) { v.y = 0f; return v.magnitude; }

    void Drive(TrafficCar c, float dt)
    {
        if (c.dynamicMode) { Stunned(c, dt); return; }
        if (c.path == null) return;
        var p = c.path;
        float vmax = p.speed * c.speedMul;
        float gapLimit = float.MaxValue;
        float leaderV = vmax;
        float dist = 0f;
        var q = p; float sq = c.s; var nxt = c.nextPath;
        for (int hop = 0; hop < 3 && q != null; hop++)
        {
            TrafficCar lead = null; float ls = float.MaxValue;
            foreach (var o in q.occupants)
            {
                if (o == c) continue;
                if (o.s > sq + 0.01f && o.s < ls) { ls = o.s; lead = o; }
            }
            if (lead != null) { gapLimit = dist + (ls - sq) - (c.halfLen + lead.halfLen); leaderV = lead.v; break; }
            dist += q.length - sq;
            if (q.isLane && !IsGreen(q)) { gapLimit = dist - StopLineBack - c.halfLen; leaderV = 0f; break; }
            if (dist > 90f) break;
            var nq = hop == 0 ? nxt : (q.next.Count > 0 ? q.next[0] : null);
            q = nq; sq = 0f;
        }
        // physical look-ahead: anything solid in the lane (player, people, parked or crashed cars)
        c.sweepTimer -= dt;
        if (c.sweepTimer <= 0f)
        {
            c.sweepTimer = 0.08f;
            float range = 4f + c.v * 2.0f + 6f;
            c.sweepGap = c.Sweep(range, out c.sweepStatic);
            float ped = PedestrianSystem.BlockingAhead(c.transform.position + c.transform.forward * c.halfLen, c.transform.forward, c.halfWid, range);
            if (ped < c.sweepGap) { c.sweepGap = ped; c.sweepStatic = false; }
        }
        if (c.sweepGap < gapLimit) { gapLimit = c.sweepGap; leaderV = 0f; }

        float desiredGap = StandGap + c.v * TimeGap;
        float vTarget = vmax;
        if (gapLimit < float.MaxValue)
        {
            float free = gapLimit - StandGap;
            float vStop = Mathf.Sqrt(Mathf.Max(0f, 2f * Brake * 0.8f * free));
            vTarget = Mathf.Min(vTarget, Mathf.Max(leaderV * Mathf.Clamp01(gapLimit / desiredGap), 0f), vStop);
        }
        if (c.nextPath != null && c.nextPath.speed < c.v)
        {
            float left = p.length - c.s;
            float vCurve = Mathf.Sqrt(c.nextPath.speed * c.nextPath.speed + 2f * 3f * Mathf.Max(0f, left));
            vTarget = Mathf.Min(vTarget, vCurve);
        }
        float a = vTarget > c.v ? Accel : -(gapLimit < 3f ? HardBrake : Brake);
        c.v = vTarget > c.v ? Mathf.Min(vTarget, c.v + a * dt) : Mathf.Max(vTarget, c.v + a * dt);
        c.v = Mathf.Max(0f, c.v);
        c.braking = a < 0f && c.v > 0.1f || c.v < 0.1f;

        // stuck behind something that is not traffic: change lane after 3 s
        if (c.v < 0.3f && c.sweepGap < 12f && c.sweepStatic && p.isLane) c.stuckT += dt; else c.stuckT = 0f;
        if (c.stuckT > 3f) { c.stuckT = 0f; TryLaneChange(c); }
        if (c.lat != 0f)
        {
            float step = 3.5f / 3f * dt;     // 3 s for a full lane width
            c.lat = Mathf.Abs(c.lat) <= step ? 0f : c.lat - Mathf.Sign(c.lat) * step;
            if (c.lat == 0f) c.indicator = 0;
        }

        // lamps: brake lights, indicators before a turn (last 35 m) and during a lane change
        if (c.lamps != null)
        {
            c.lamps.Brake = c.braking;
            int ind = c.indicator;
            if (ind == 0 && c.nextPath != null && p.isLane && p.length - c.s < 35f && c.nextPath.pts.Length > 2)
            {
                var d0 = Dir(p); var np0 = c.nextPath.pts; var d1 = (np0[np0.Length - 1] - np0[np0.Length - 2]).normalized;
                float cr = d0.x * d1.z - d0.z * d1.x;
                if (Vector3.Dot(d0, d1) < 0.5f) ind = cr > 0f ? -1 : 1;
            }
            c.lamps.Indicator = ind;
        }
        c.s += c.v * dt;
        int guard = 0;
        while (c.s > c.path.length && guard++ < 4)
        {
            float over = c.s - c.path.length;
            var np = c.nextPath;
            if (np == null) { c.dead = true; return; }
            c.path.occupants.Remove(c);
            c.path = np; c.s = over;
            c.path.occupants.Add(c);
            c.nextPath = ChooseNext(c.path);
        }
        Place(c, dt);
    }

    void TryLaneChange(TrafficCar c)
    {
        var p = c.path;
        foreach (var nb in p.neighbours)
        {
            float s = Mathf.Clamp(c.s, 0f, nb.length);
            bool clear = true;
            foreach (var o in nb.occupants) if (Mathf.Abs(o.s - s) < c.halfLen + o.halfLen + 6f) { clear = false; break; }
            if (!clear) continue;
            Vector3 pa, ta, pb, tb;
            p.Eval(c.s, out pa, out ta); nb.Eval(s, out pb, out tb);
            var right = new Vector3(ta.z, 0f, -ta.x);
            // the box beside us must be free too
            var centre = pb + Vector3.up * 0.9f;
            if (Physics.CheckBox(centre, new Vector3(c.halfWid, 0.6f, c.halfLen + 1f), Quaternion.LookRotation(tb), SweepMask, QueryTriggerInteraction.Ignore))
            {
                bool selfOnly = true;
                foreach (var h in Physics.OverlapBox(centre, new Vector3(c.halfWid, 0.6f, c.halfLen + 1f), Quaternion.LookRotation(tb), SweepMask, QueryTriggerInteraction.Ignore))
                    if (!h.transform.IsChildOf(c.transform)) { selfOnly = false; break; }
                if (!selfOnly) continue;
            }
            c.lat = Vector3.Dot(pa - pb, right);          // start where we are, glide over
            c.indicator = c.lat > 0 ? -1 : 1;
            p.occupants.Remove(c);
            c.path = nb; c.s = s; nb.occupants.Add(c);
            c.nextPath = ChooseNext(nb);
            return;
        }
    }

    TrafficPath ChooseNext(TrafficPath p)
    {
        if (p.next.Count == 0) return null;
        if (p.next.Count == 1) return p.next[0];
        var d = Dir(p);
        float best = -1f; TrafficPath pick = null;
        foreach (var n in p.next)
        {
            var e = n.pts[n.pts.Length - 1] - n.pts[n.pts.Length - 2];
            float score = UnityEngine.Random.value + (Vector3.Dot(d, e.normalized) > 0.5f ? 0.8f : 0f);
            if (score > best) { best = score; pick = n; }
        }
        return pick;
    }

    void Place(TrafficCar c, float dt)
    {
        Vector3 pos, tan;
        c.path.Eval(c.s, out pos, out tan);
        if (c.lat != 0f) pos += new Vector3(tan.z, 0f, -tan.x) * c.lat;
        c.groundTimer -= dt;
        if (c.groundTimer <= 0f)
        {
            c.groundTimer = 0.25f;
            RaycastHit hit;
            if (Physics.Raycast(pos + Vector3.up * 3f, Vector3.down, out hit, 8f, 1 << GroundLayer, QueryTriggerInteraction.Ignore))
                c.groundY = hit.point.y;
        }
        pos.y = c.groundY;
        // body yaw follows the path tangent with a little lag (no snapping at curve joints)
        var want = tan.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(tan, Vector3.up) : c.transform.rotation;
        var rot = Quaternion.RotateTowards(c.transform.rotation, want, 120f * dt);
        float yawStep = Mathf.DeltaAngle(c.transform.eulerAngles.y, rot.eulerAngles.y);
        c.transform.SetPositionAndRotation(pos, rot);
        c.SpinWheels(c.v * dt, c.SteerAngle(yawStep, c.v * dt, dt));
    }

    // a rammed car: free rigid body, skids to a stop on its tyres, then rejoins traffic
    void Stunned(TrafficCar c, float dt)
    {
        var rb = c.body;
        var vel = rb.velocity; vel.y = 0f;
        float sp = vel.magnitude;
        if (sp > 0.01f)
        {
            float dv = Mathf.Min(sp, TyreMu * 9.81f * dt);
            rb.velocity -= vel / sp * dv;
        }
        rb.angularVelocity *= Mathf.Max(0f, 1f - 2.5f * dt);
        c.SpinWheels(sp * dt, 0f);
        if (sp < 0.3f && rb.angularVelocity.magnitude < 0.2f) c.restT += dt; else c.restT = 0f;
        if (c.restT < 4f || Flat(player.position - c.transform.position) < 6f) return;
        // back on its lane? (within 1.2 m and 25 deg) -> rejoin, else it stays as a wreck
        if (c.path != null)
        {
            float s = c.path.Project(c.transform.position);
            Vector3 pos, tan; c.path.Eval(s, out pos, out tan);
            if (Flat(pos - c.transform.position) < 1.2f && Vector3.Angle(tan, c.transform.forward) < 25f)
            {
                c.s = s; c.v = 0f; c.MakeDynamic(false);
                return;
            }
        }
        c.restT = -1e9f;   // wreck: stays put until despawned
    }

    // ================================================================ spawn
    readonly List<TrafficPath> near = new List<TrafficPath>();
    readonly List<float> nearW = new List<float>();

    void TrySpawn(Vector3 pp)
    {
        near.Clear(); nearW.Clear();
        float total = 0f;
        foreach (var p in lanePaths)
        {
            float d = DistToSeg(pp, p.pts[0], p.pts[1]);
            if (d > SpawnMax) continue;
            float w = p.length / (1f + d / 60f);
            near.Add(p); nearW.Add(w); total += w;
        }
        if (near.Count == 0) return;
        float r = UnityEngine.Random.value * total;
        TrafficPath pick = near[near.Count - 1];
        for (int i = 0; i < near.Count; i++) { r -= nearW[i]; if (r <= 0f) { pick = near[i]; break; } }
        var cam = Camera.main;
        for (int tries = 0; tries < 6; tries++)
        {
            float s = UnityEngine.Random.Range(6f, pick.length - 6f);
            Vector3 pos, tan; pick.Eval(s, out pos, out tan);
            float d = Flat(pos - pp);
            if (d < SpawnMin || d > SpawnMax) continue;
            if (cam != null && d < 110f)
            {
                var vp = cam.WorldToViewportPoint(pos + Vector3.up);
                if (vp.z > 0f && vp.x > -0.1f && vp.x < 1.1f && vp.y > -0.1f && vp.y < 1.1f) continue;   // never pop in on screen
            }
            bool clear = true;
            foreach (var o in pick.occupants) if (Mathf.Abs(o.s - s) < SpawnGap) { clear = false; break; }
            if (!clear) continue;
            if (Physics.CheckBox(pos + Vector3.up * 1f, new Vector3(1.2f, 0.7f, 3.2f), Quaternion.LookRotation(tan), SweepMask, QueryTriggerInteraction.Ignore)) continue;
            var spec = PickSpec(pos);
            if (spec == null) return;
            var go = CarLibrary.Build(spec.id, spec.paintable ? (Color?)PickColour(spec, pos) : null);
            if (go == null) return;
            go.transform.SetParent(root, false);
            go.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(tan));
            var car = go.AddComponent<TrafficCar>();
            car.Init(this, spec);
            car.path = pick; car.s = s; car.v = pick.speed * UnityEngine.Random.Range(0.6f, 0.9f);
            car.speedMul = UnityEngine.Random.Range(0.88f, 1.06f);
            car.groundY = 0f; car.groundTimer = 0f;
            pick.occupants.Add(car);
            car.nextPath = ChooseNext(pick);
            cars.Add(car);
            Place(car, 0f);
            return;
        }
    }

    // different model from the cars around the spawn point (real streets are mixed)
    CarLibrary.Spec PickSpec(Vector3 pos)
    {
        var nearIds = new HashSet<string>();
        foreach (var c in cars) if (c != null && Flat(c.transform.position - pos) < 60f) nearIds.Add(c.spec.id);
        CarLibrary.Spec pick = null;
        for (int tries = 0; tries < 6; tries++)
        {
            float total = 0f;
            foreach (var s in trafficSpecs) total += s.weight;
            float r = UnityEngine.Random.value * total;
            foreach (var s in trafficSpecs) { r -= s.weight; if (r <= 0f) { pick = s; break; } }
            if (pick != null && !nearIds.Contains(pick.id)) return pick;
        }
        return pick;
    }

    Color PickColour(CarLibrary.Spec spec, Vector3 pos)
    {
        Color best = CarLibrary.RandomPaint(spec);
        for (int tries = 0; tries < 5; tries++)
        {
            var c = CarLibrary.RandomPaint(spec);
            bool clash = false;
            foreach (var o in cars)
            {
                if (o == null || Flat(o.transform.position - pos) > 25f) continue;
                var oi = o.GetComponent<CarInfo>();
                if (oi != null && Mathf.Abs(oi.paint.r - c.r) + Mathf.Abs(oi.paint.g - c.g) + Mathf.Abs(oi.paint.b - c.b) < 0.15f) { clash = true; break; }
            }
            if (!clash) return c;
            best = c;
        }
        return best;
    }

    static float DistToSeg(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a; ab.y = 0f; var ap = p - a; ap.y = 0f;
        float t = Mathf.Clamp01(Vector3.Dot(ap, ab) / Mathf.Max(1e-4f, ab.sqrMagnitude));
        var q = a + ab * t; q.y = p.y;
        return Flat(p - q);
    }

    void Remove(TrafficCar c, bool destroy)
    {
        cars.Remove(c);
        if (c == null) return;
        if (c.path != null) c.path.occupants.Remove(c);
        c.path = null;
        if (destroy) Destroy(c.gameObject);
    }

    void ClearAll()
    {
        foreach (var c in cars.ToArray()) Remove(c, true);
        cars.Clear();
    }

    // ================================================================ hit / hijack
    internal void ReportHit(TrafficCar c, float impulse)
    {
        var h = OnCarHit; if (h != null) h(c, impulse);
    }

    public TrafficCar FindHijackable(Vector3 pos, float radius)
    {
        TrafficCar best = null; float bd = radius;
        foreach (var c in cars)
        {
            if (c == null || c.spec.kind == CarLibrary.Kind.Police || c.spec.kind == CarLibrary.Kind.Swat) continue;
            if (c.v > 3f) continue;
            float d = Flat(c.transform.position - pos);
            if (d < bd) { bd = d; best = c; }
        }
        return best;
    }

    public GameObject Hijack(TrafficCar c)
    {
        if (c == null) return null;
        Remove(c, false);
        var go = c.gameObject;
        if (c.body != null) Destroy(c.body);
        Destroy(c);
        go.transform.SetParent(null, true);
        return go;
    }

    // ---------------------------------------------------------------- wanted-system helpers
    public Transform Player { get { return player; } }

    TrafficPath NearestLane(Vector3 p, float maxD)
    {
        if (!built) Build();
        TrafficPath best = null; float bd = maxD;
        foreach (var lp in lanePaths)
        {
            for (int i = 0; i + 1 < lp.pts.Length; i++)
            {
                float d = DistToSeg(p, lp.pts[i], lp.pts[i + 1]);
                if (d < bd) { bd = d; best = lp; }
            }
        }
        return best;
    }

    // a lane point between min and max metres from 'around', preferably out of the camera's view
    public bool FindSpawnPoint(Vector3 around, float min, float max, Camera cam, out Vector3 pos, out Vector3 dir)
    {
        pos = around; dir = Vector3.forward;
        if (!built) Build();
        Vector3 fallbackP = Vector3.zero, fallbackD = Vector3.zero; bool haveFallback = false;
        for (int tries = 0; tries < 60 && lanePaths.Count > 0; tries++)
        {
            var lp = lanePaths[UnityEngine.Random.Range(0, lanePaths.Count)];
            float s = UnityEngine.Random.Range(0f, lp.length);
            Vector3 p, t; lp.Eval(s, out p, out t);
            float d = Flat(p - around);
            if (d < min || d > max) continue;
            bool seen = false;
            if (cam != null)
            {
                var vp = cam.WorldToViewportPoint(p);
                seen = vp.z > 0f && vp.x > -0.1f && vp.x < 1.1f && vp.y > -0.1f && vp.y < 1.1f &&
                       !Physics.Linecast(cam.transform.position, p + Vector3.up, 1 << BuildingLayer, QueryTriggerInteraction.Ignore);
            }
            if (!seen) { pos = p; dir = t; return true; }
            if (!haveFallback) { fallbackP = p; fallbackD = t; haveFallback = true; }
        }
        if (haveFallback) { pos = fallbackP; dir = fallbackD; return true; }
        return false;
    }

    // road route from a to b over the lane graph (A*), as a list of points; null if none
    public List<Vector3> Route(Vector3 a, Vector3 b, int maxExpand = 4000)
    {
        var start = NearestLane(a, 60f); var goal = NearestLane(b, 80f);
        if (start == null || goal == null) return null;
        var g = new Dictionary<TrafficPath, float>(); var prev = new Dictionary<TrafficPath, TrafficPath>();
        var open = new List<KeyValuePair<float, TrafficPath>>();
        g[start] = 0f; open.Add(new KeyValuePair<float, TrafficPath>(0f, start));
        var closed = new HashSet<TrafficPath>();
        int n = 0; bool found = start == goal;
        while (open.Count > 0 && !found && n++ < maxExpand)
        {
            int bi = 0; for (int i = 1; i < open.Count; i++) if (open[i].Key < open[bi].Key) bi = i;
            var cur = open[bi].Value; open.RemoveAt(bi);
            if (!closed.Add(cur)) continue;
            var nexts = new List<TrafficPath>(cur.next); nexts.AddRange(cur.neighbours);
            foreach (var nx in nexts)
            {
                if (nx == null || closed.Contains(nx)) continue;
                float ng = g[cur] + (cur.neighbours.Contains(nx) ? 6f : nx.length);
                float og;
                if (g.TryGetValue(nx, out og) && og <= ng) continue;
                g[nx] = ng; prev[nx] = cur;
                if (nx == goal) { found = true; break; }
                open.Add(new KeyValuePair<float, TrafficPath>(ng + Flat(nx.pts[nx.pts.Length - 1] - b), nx));
            }
        }
        if (!found) return null;
        var chain = new List<TrafficPath>();
        for (var c = goal; c != null; c = prev.ContainsKey(c) ? prev[c] : null) { chain.Add(c); if (c == start) break; }
        chain.Reverse();
        var pts = new List<Vector3>();
        for (int k = 0; k < chain.Count; k++)
        {
            var cp = chain[k];
            int i0 = 0, i1 = cp.pts.Length;
            if (k == 0) { float sa = cp.Project(a); while (i0 + 1 < cp.pts.Length && cp.cum[i0 + 1] < sa) i0++; i0++; }
            for (int i = Mathf.Min(i0, cp.pts.Length - 1); i < i1; i++) pts.Add(cp.pts[i]);
        }
        pts.Add(b);
        return pts;
    }

    // a police / swat unit for the wanted system, placed on the nearest lane at pos
    public TrafficCar SpawnUnit(string id, Vector3 nearPos)
    {
        if (!built) Build();
        TrafficPath best = null; float bd = float.MaxValue;
        foreach (var p in lanePaths)
        {
            float d = DistToSeg(nearPos, p.pts[0], p.pts[1]);
            if (d < bd) { bd = d; best = p; }
        }
        if (best == null) return null;
        var spec = CarLibrary.GetSpec(id);
        if (spec == null) return null;
        var go = CarLibrary.Build(id, null);
        if (go == null) return null;
        go.transform.SetParent(root, false);
        float s = best.Project(nearPos);
        Vector3 pos, tan; best.Eval(s, out pos, out tan);
        go.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(tan));
        var car = go.AddComponent<TrafficCar>();
        car.Init(this, spec);
        car.path = best; car.s = s; car.v = 0f;
        best.occupants.Add(car);
        car.nextPath = ChooseNext(best);
        cars.Add(car);
        return car;
    }

    // ================================================================ data
    internal class RoadRec
    {
        public string id, kind; public bool alongX; public float c, a0, a1, hw; public int oneway;
        public readonly List<float> cuts = new List<float>();
        public readonly Dictionary<int, float> crossHw = new Dictionary<int, float>();
    }

    internal class TrafficNode { public Vector3 pos; public bool signalised; public float phaseOffset; }
}

internal class TrafficPath
{
    public Vector3[] pts;
    public float[] cum;
    public float length;
    public float speed;
    public bool isLane;
    public TrafficSystem.RoadRec road;
    public int lane, laneCount, dir;
    public float startNodeOnRoad, endNodeOnRoad;
    public TrafficSystem.TrafficNode startNode, endNode;
    public TrafficPath from;
    public List<TrafficPath> next = new List<TrafficPath>();
    public readonly List<TrafficPath> neighbours = new List<TrafficPath>();
    public readonly List<TrafficCar> occupants = new List<TrafficCar>();

    public void Finish()
    {
        cum = new float[pts.Length];
        for (int i = 1; i < pts.Length; i++) cum[i] = cum[i - 1] + Vector3.Distance(pts[i - 1], pts[i]);
        length = cum[pts.Length - 1];
    }

    public void Eval(float s, out Vector3 pos, out Vector3 tan)
    {
        s = Mathf.Clamp(s, 0f, length);
        int i = 1;
        while (i < pts.Length - 1 && cum[i] < s) i++;
        float seg = cum[i] - cum[i - 1];
        float t = seg > 1e-4f ? (s - cum[i - 1]) / seg : 0f;
        pos = Vector3.Lerp(pts[i - 1], pts[i], t);
        tan = (pts[i] - pts[i - 1]).normalized;
    }

    public float Project(Vector3 p)
    {
        float best = 0f, bd = float.MaxValue;
        for (int i = 1; i < pts.Length; i++)
        {
            var a = pts[i - 1]; var ab = pts[i] - a; ab.y = 0f;
            var ap = p - a; ap.y = 0f;
            float t = Mathf.Clamp01(Vector3.Dot(ap, ab) / Mathf.Max(1e-4f, ab.sqrMagnitude));
            var q = a + ab * t; q.y = 0f; var pf = p; pf.y = 0f;
            float d = (pf - q).sqrMagnitude;
            if (d < bd) { bd = d; best = cum[i - 1] + t * (cum[i] - cum[i - 1]); }
        }
        return best;
    }
}

// One traffic car (a CarLibrary model). Kinematic while it drives so the
// player's car meets a solid object; a free rigid body after a ram.
public class TrafficCar : MonoBehaviour
{
    internal TrafficSystem sys;
    internal CarLibrary.Spec spec;
    internal CarInfo info;
    internal TrafficPath path, nextPath;
    internal float s, v, speedMul = 1f, halfLen = 2.35f, halfWid = 0.95f, groundY, groundTimer;
    internal float sweepTimer, sweepGap = float.MaxValue, stuckT, lat, restT;
    internal bool sweepStatic, dead, dynamicMode, braking;
    internal int indicator;                 // -1 left / +1 right while changing lanes
    internal Rigidbody body;
    internal CarLamps lamps;
    Renderer[] rends;
    Transform[] wheels;
    Transform wFL, wFR;
    float wheelR = 0.33f, wheelbase = 2.8f, spinDeg;
    bool shadowsOn = true;
    static readonly RaycastHit[] hits = new RaycastHit[12];

    public string ModelId { get { return spec != null ? spec.id : ""; } }
    public CarLibrary.Kind Kind { get { return spec != null ? spec.kind : CarLibrary.Kind.Car; } }
    public float Speed { get { return dynamicMode && body != null ? body.velocity.magnitude : v; } }
    public float Mass { get { return spec != null ? spec.massKg : 1500f; } }
    public bool IsBraking { get { return braking; } }
    public int Indicator { get { return indicator; } }

    internal void Init(TrafficSystem s_, CarLibrary.Spec sp)
    {
        sys = s_; spec = sp;
        info = GetComponent<CarInfo>();
        halfLen = info.Length * 0.5f; halfWid = info.Width * 0.5f * 0.9f;
        wheelR = Mathf.Max(0.2f, info.WheelRadius); wheelbase = Mathf.Max(1.8f, info.Wheelbase);
        body = gameObject.AddComponent<Rigidbody>();
        body.isKinematic = true;
        body.mass = sp.massKg;
        body.interpolation = RigidbodyInterpolation.None;
        body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
        rends = GetComponentsInChildren<Renderer>();
        lamps = GetComponent<CarLamps>();
        wheels = CarLibrary.Wheels(gameObject);
        var vis = transform.Find("visual");
        if (vis != null) { wFL = vis.Find("Wheel_FL"); wFR = vis.Find("Wheel_FR"); }
    }

    // kinematic (driving) <-> free rigid body (rammed); matches Breakables.WakeCar's car setup
    internal void MakeDynamic(bool on)
    {
        if (body == null || dynamicMode == on) return;
        dynamicMode = on;
        if (on)
        {
            var vel = transform.forward * v;
            body.isKinematic = false;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            body.useGravity = false;
            body.constraints = RigidbodyConstraints.FreezePositionY | RigidbodyConstraints.FreezeRotationX | RigidbodyConstraints.FreezeRotationZ;
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            body.maxDepenetrationVelocity = 2f;
            var bc = GetComponent<BoxCollider>();
            if (bc != null)
            {
                body.centerOfMass = new Vector3(bc.center.x, 0.5f, bc.center.z);
                float iy = Mass * (bc.size.z * bc.size.z + bc.size.x * bc.size.x) / 12f;
                body.inertiaTensor = new Vector3(iy, iy, iy);
                body.inertiaTensorRotation = Quaternion.identity;
            }
            body.velocity = vel;
            restT = 0f; braking = true;
            if (sys != null) sys.ReportHit(this, Mass * v);
        }
        else
        {
            body.velocity = Vector3.zero; body.angularVelocity = Vector3.zero;
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
            body.interpolation = RigidbodyInterpolation.None;
            body.isKinematic = true;
        }
    }

    // free distance ahead along the car's own lane, in metres (MaxValue = clear)
    internal float Sweep(float range, out bool isStatic)
    {
        isStatic = false;
        var fwd = transform.forward;
        var centre = transform.position + fwd * (halfLen - 0.3f) + Vector3.up * 0.85f;
        var half = new Vector3(halfWid * 0.95f, 0.55f, 0.25f);
        int n = Physics.BoxCastNonAlloc(centre, half, fwd, hits, transform.rotation, range, TrafficSystem.SweepMask, QueryTriggerInteraction.Ignore);
        float best = float.MaxValue;
        for (int i = 0; i < n; i++)
        {
            var h = hits[i];
            if (h.collider == null || h.collider.transform.IsChildOf(transform)) continue;
            float d = h.distance + 0.3f;
            if (d < best)
            {
                best = d;
                var oc = h.collider.GetComponentInParent<TrafficCar>();
                isStatic = oc == null ? (h.rigidbody == null || h.rigidbody.velocity.sqrMagnitude < 0.25f) : oc.dynamicMode;
            }
        }
        return best;
    }

    float steerNow;
    // Real front-wheel angle from the path the body actually drives (bicycle model:
    // delta = atan(wheelbase * curvature)), eased like a steering rack, back to 0 on a
    // straight (wheels re-centre after the corner). Lock limit per car: big trucks / the
    // BearCat (F-550 chassis) turn less than a sports car.
    internal float SteerAngle(float yawStepDeg, float dist, float dt)
    {
        float target = 0f;
        if (dist > 1e-4f)
        {
            float curv = yawStepDeg * Mathf.Deg2Rad / dist;
            target = Mathf.Atan(wheelbase * curv) * Mathf.Rad2Deg;
        }
        float lockDeg = wheelbase > 3.0f ? 30f : 34f;
        target = Mathf.Clamp(target, -lockDeg, lockDeg);
        steerNow = Mathf.MoveTowards(steerNow, target, 90f * Mathf.Max(dt, 1e-4f));
        return steerNow;
    }

    internal void SpinWheels(float dist, float steerDeg)
    {
        if (wheels == null || wheels.Length == 0) return;
        spinDeg = (spinDeg + dist / (2f * Mathf.PI * wheelR) * 360f) % 360f;
        foreach (var w in wheels)
        {
            if (w == null) continue;
            float st = (w == wFL || w == wFR) ? steerDeg : 0f;
            w.localRotation = Quaternion.Euler(0f, st, 0f) * Quaternion.Euler(spinDeg, 0f, 0f);
        }
    }

    internal void UpdateLod(float dist)
    {
        bool want = dist < 60f;
        if (want == shadowsOn) return;
        shadowsOn = want;
        var mode = want ? UnityEngine.Rendering.ShadowCastingMode.On : UnityEngine.Rendering.ShadowCastingMode.Off;
        foreach (var r in rends) if (r != null) r.shadowCastingMode = mode;
    }

    void OnCollisionEnter(Collision col)
    {
        // car-to-car pile-ups between traffic cars after a ram
        if (!dynamicMode) return;
        var other = col.collider.GetComponentInParent<TrafficCar>();
        if (other != null && !other.dynamicMode && col.impulse.magnitude > 1500f) other.MakeDynamic(true);
    }
}
