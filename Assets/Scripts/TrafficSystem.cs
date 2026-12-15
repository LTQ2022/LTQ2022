using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

// =====================================================================
// 车流系统 TrafficSystem (ai2-traffic, 2026-12-15) -- skeleton v1.
//
// Only runs on the 深城 map. Lanes come from
// Resources/Shenzhen/sz_traffic_roads.txt (exported from the same
// gen_layout.py road table the map is built from), right-hand traffic,
// real lane widths. Cars are kinematic: they follow lane centre lines,
// keep a following gap, stop at red lights, turn at intersections, stop
// for the player, and only exist around the player (spawn 45-230 m,
// despawn > 290 m), weighted so the roads closest to the player are the
// densest. Nothing is spawned when no real car model is installed in
// Resources/Traffic (see TrafficCatalog) -- no box placeholders.
//
// WIRING (Rabbit, GameMain): see TrafficSystem.Wire* comments below.
//   1. After the 深城 map is built:  TrafficSystem.EnsureFor(playerTransform)
//      and each time the player switches car/walk: TrafficSystem.SetPlayer(t)
//   2. When leaving 深城:            TrafficSystem.Shutdown()
//   3. Settings: toggle  TrafficSettings.Enabled  (bool, saved)
//                slider  TrafficSettings.Count    (0..120, default 40, saved)
//   4. 抢车: TrafficSystem.Instance.FindHijackable(playerPos, 4f) returns the
//      nearest stopped/slow car; TrafficSystem.Instance.Hijack(car) removes it
//      from traffic and hands back its GameObject (model at real size,
//      origin on the ground, nose +Z) for GameMain to make drivable.
//   5. Events for 通缉: TrafficSystem.OnCarHit(car, impulse) fires when the
//      player rams a traffic car.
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

    // ---- tuning (metres, seconds) ----
    const float SpawnMin = 45f, SpawnMax = 230f, Despawn = 290f;
    const float SpawnGap = 14f;           // no spawn this close to another car on the same path
    const float StandGap = 2.5f;          // bumper gap when queued
    const float TimeGap = 1.4f;           // following time headway
    const float Accel = 2.2f, Brake = 5.5f, HardBrake = 8f;
    const float StopLineBack = 1.0f;
    const int GroundLayer = 11;           // ShenzhenBuilder.LayerGround
    const float SignalGreen = 22f, SignalAmber = 3f, SignalAllRed = 2f;

    Transform player;
    readonly List<TrafficPath> paths = new List<TrafficPath>();
    readonly List<TrafficPath> lanePaths = new List<TrafficPath>();   // straight lane segments (spawnable)
    readonly Dictionary<long, TrafficNode> nodes = new Dictionary<long, TrafficNode>();
    readonly List<TrafficCar> cars = new List<TrafficCar>();
    readonly List<TrafficCar> toRemove = new List<TrafficCar>();
    TrafficCatalog catalog;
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

    void OnDestroy() { if (Instance == this) Instance = null; }

    // ================================================================ build
    void Build()
    {
        built = true;
        root = transform;
        catalog = TrafficCatalog.Load();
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
        // crossing points along every road (same rule as gen_layout inters)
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
        // connections at nodes
        foreach (var lp in lanePaths) Connect(lp);
        Debug.Log($"TRAFFIC built roads={roads.Count} lanes={lanePaths.Count} paths={paths.Count} nodes={nodes.Count} models={catalog.Count}");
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

    // lane centre offsets from road centre (right of travel direction)
    static float[] LaneOffsets(RoadRec r)
    {
        switch (r.kind)
        {
            case "BV": return new[] { 4.75f, 8.25f, 11.75f, 15.25f };   // 3 m half median + 4 x 3.5
            case "SC": return new[] { 1.75f, 5.25f };
            case "LS": return new[] { 1.75f };
            case "EX": return new[] { 3.125f, 6.875f, 10.625f };          // 0.5 barrier + 0.75 + 3 x 3.75
            case "FR": return new[] { -1.75f, 1.75f };                     // one-way, both lanes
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
                // right of travel: +x travel -> -z side; +z travel -> +x side
                float lat = r.alongX ? r.c - dir * off : r.c + dir * off;
                if (r.oneway != 0) lat = r.c + off;   // one-way: offsets are absolute
                for (int i = 0; i + 1 < r.cuts.Count; i++)
                {
                    float u0 = r.cuts[i], u1 = r.cuts[i + 1];
                    if (u1 - u0 < 1f) continue;
                    float t0 = Trim(r, u0, true), t1 = Trim(r, u1, false);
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
                    // one-way roads: k=0 is the left lane when heading the road's way
                    if (r.oneway != 0) p.lane = (r.alongX ? (dir > 0 ? (off > 0 ? 0 : 1) : (off > 0 ? 1 : 0)) : (dir > 0 ? (off < 0 ? 0 : 1) : (off < 0 ? 1 : 0)));
                    paths.Add(p); lanePaths.Add(p);
                }
            }
        }
    }

    static float Trim(RoadRec r, float u, bool atStart)
    {
        float hw;
        if (r.crossHw.TryGetValue(Mathf.RoundToInt(u * 10f), out hw)) return hw + 1.5f;
        return 0.5f; // open road end
    }

    Vector3 Dir(TrafficPath p) { return (p.pts[p.pts.Length - 1] - p.pts[0]).normalized; }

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
                if (dot < -0.5f) continue;                                   // no U-turn at junctions
                float cross = din.x * dout.z - din.z * dout.x;                // >0 = left turn (y up, x east, z north)
                bool straight = dot > 0.5f;
                bool left = !straight && cross > 0f;
                bool right = !straight && cross < 0f;
                int inOuter = inc.laneCount - 1, outOuter = o.laneCount - 1;
                if (straight && o.lane != Mathf.Min(inc.lane, outOuter)) continue;
                if (right && !(inc.lane == inOuter && o.lane == outOuter)) continue;
                if (left && !(inc.lane == 0 && o.lane == 0)) continue;
                outs.Add(o);
            }
            if (outs.Count == 0)
            {
                // T-junction / lane-count change: allow any non-U-turn exit, nearest lane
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
            // dead end (expressway ramp ends, map edge): U-turn into the inner lane back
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
            t.speed = Mathf.Lerp(Mathf.Min(inc.speed, o.speed), 20f / 3.6f, bend);   // ~20 km/h through turns
            t.next = new List<TrafficPath> { o };
            paths.Add(t);
            inc.next.Add(t);
        }
    }

    static Vector3 LineMeet(Vector3 a, Vector3 da, Vector3 b, Vector3 db)
    {
        float den = da.x * db.z - da.z * db.x;
        if (Mathf.Abs(den) < 1e-3f) return (a + b) * 0.5f;   // straight / U-turn: midpoint
        var d = b - a;
        float t = (d.x * db.z - d.z * db.x) / den;
        return a + da * t;
    }

    // ================================================================ signals
    bool IsGreen(TrafficPath inc)
    {
        var n = inc.endNode;
        if (n == null || !n.signalised) return true;
        float cyc = 2f * (SignalGreen + SignalAmber + SignalAllRed);
        float t = Mathf.Repeat(Time.time + n.phaseOffset, cyc);
        float half = SignalGreen + SignalAmber + SignalAllRed;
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
        if (catalog.Count == 0)
        {
            if (!warnedNoModels) { warnedNoModels = true; Debug.LogWarning("TRAFFIC no car models in Resources/Traffic -- nothing spawned"); }
            return;
        }
        float dt = Mathf.Min(Time.deltaTime, 0.05f);
        var pp = player.position;

        // despawn far / trim to the slider
        int target = TrafficSettings.Count;
        toRemove.Clear();
        foreach (var c in cars)
        {
            if (c == null) { toRemove.Add(c); continue; }
            float d = Flat(c.transform.position - pp);
            if (d > Despawn) toRemove.Add(c);
        }
        for (int i = cars.Count - 1 - toRemove.Count; i >= target && cars.Count - toRemove.Count > target; i--)
            if (!toRemove.Contains(cars[i])) toRemove.Add(cars[i]);
        foreach (var c in toRemove) Remove(c, true);

        // spawn a few per frame until the target is met
        spawnTimer -= dt;
        if (spawnTimer <= 0f && cars.Count < target)
        {
            spawnTimer = 0.05f;
            for (int i = 0; i < 3 && cars.Count < target; i++) TrySpawn(pp);
        }

        foreach (var c in cars) Drive(c, dt, pp);
        for (int i = cars.Count - 1; i >= 0; i--) if (cars[i] != null && cars[i].dead) Remove(cars[i], true);

        lodTimer -= dt;
        if (lodTimer <= 0f)
        {
            lodTimer = 0.5f;
            foreach (var c in cars) c.UpdateLod(Flat(c.transform.position - pp));
        }
    }

    static float Flat(Vector3 v) { v.y = 0f; return v.magnitude; }

    void Drive(TrafficCar c, float dt, Vector3 pp)
    {
        if (c.wrecked || c.path == null) return;
        var p = c.path;
        float vmax = p.speed * c.speedMul;
        // look ahead: leader on this path or the next two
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
            // red light at the end of a lane segment
            if (q.isLane && !IsGreen(q)) { gapLimit = dist - StopLineBack - c.halfLen; leaderV = 0f; break; }
            if (dist > 80f) break;
            var nq = hop == 0 ? nxt : (q.next.Count > 0 ? q.next[0] : null);
            q = nq; sq = 0f;
        }
        // the player (car or on foot) ahead in our corridor
        var fwd = c.transform.forward;
        var rel = pp - c.transform.position; rel.y = 0f;
        float ahead = Vector3.Dot(rel, fwd);
        float side = Mathf.Abs(Vector3.Dot(rel, c.transform.right));
        if (ahead > 0f && ahead < 40f && side < 2.2f)
        {
            float g = ahead - c.halfLen - 2.4f;
            if (g < gapLimit) { gapLimit = g; leaderV = 0f; }
        }
        // speed control: desired gap = standstill + headway
        float desiredGap = StandGap + c.v * TimeGap;
        float vTarget = vmax;
        if (gapLimit < float.MaxValue)
        {
            float free = gapLimit - StandGap;
            float vStop = Mathf.Sqrt(Mathf.Max(0f, 2f * Brake * 0.8f * free));
            vTarget = Mathf.Min(vTarget, Mathf.Max(leaderV * Mathf.Clamp01(gapLimit / desiredGap), 0f), vStop);
        }
        // slow before a tighter connector
        if (c.nextPath != null && c.nextPath.speed < c.v)
        {
            float left = p.length - c.s;
            float vCurve = Mathf.Sqrt(c.nextPath.speed * c.nextPath.speed + 2f * 3f * Mathf.Max(0f, left));
            vTarget = Mathf.Min(vTarget, vCurve);
        }
        float a = vTarget > c.v ? Accel : -(gapLimit < 3f ? HardBrake : Brake);
        c.v = vTarget > c.v ? Mathf.Min(vTarget, c.v + a * dt) : Mathf.Max(vTarget, c.v + a * dt);
        c.v = Mathf.Max(0f, c.v);
        c.s += c.v * dt;
        // advance through paths
        int guard = 0;
        while (c.s > c.path.length && guard++ < 4)
        {
            float over = c.s - c.path.length;
            var np = c.nextPath;
            if (np == null) { c.dead = true; return; }   // true dead end (one-way stub): leave the map quietly
            c.path.occupants.Remove(c);
            c.path = np; c.s = over;
            c.path.occupants.Add(c);
            c.nextPath = ChooseNext(c.path, c);
        }
        Place(c);
    }

    TrafficPath ChooseNext(TrafficPath p, TrafficCar c)
    {
        if (p.next.Count == 0) return null;
        if (p.next.Count == 1) return p.next[0];
        // bias straight on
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

    void Place(TrafficCar c)
    {
        Vector3 pos, tan;
        c.path.Eval(c.s, out pos, out tan);
        c.groundTimer -= Time.deltaTime;
        if (c.groundTimer <= 0f)
        {
            c.groundTimer = 0.25f;
            RaycastHit hit;
            if (Physics.Raycast(pos + Vector3.up * 3f, Vector3.down, out hit, 8f, 1 << GroundLayer, QueryTriggerInteraction.Ignore))
                c.groundY = hit.point.y;
        }
        pos.y = c.groundY;
        var rot = tan.sqrMagnitude > 1e-6f ? Quaternion.LookRotation(tan, Vector3.up) : c.transform.rotation;
        if (c.body != null) { c.body.MovePosition(pos); c.body.MoveRotation(rot); }
        else c.transform.SetPositionAndRotation(pos, rot);
        c.SpinWheels(c.v * Time.deltaTime);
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
            // the roads right around the player are the densest
            float w = p.length / (1f + d / 70f);
            near.Add(p); nearW.Add(w); total += w;
        }
        if (near.Count == 0) return;
        float r = UnityEngine.Random.value * total;
        TrafficPath pick = near[near.Count - 1];
        for (int i = 0; i < near.Count; i++) { r -= nearW[i]; if (r <= 0f) { pick = near[i]; break; } }
        // a point on it inside the spawn ring, out of the player's face
        for (int tries = 0; tries < 6; tries++)
        {
            float s = UnityEngine.Random.Range(c_margin, pick.length - c_margin);
            Vector3 pos, tan; pick.Eval(s, out pos, out tan);
            float d = Flat(pos - pp);
            if (d < SpawnMin || d > SpawnMax) continue;
            bool clear = true;
            foreach (var o in pick.occupants) if (Mathf.Abs(o.s - s) < SpawnGap) { clear = false; break; }
            if (!clear) continue;
            if (Physics.CheckSphere(pos + Vector3.up * 1f, 1.6f, ~(1 << GroundLayer), QueryTriggerInteraction.Ignore)) continue;
            var model = catalog.PickVaried(NeighbourModels(pos));
            var car = MakeCar(model);
            if (car == null) return;
            car.path = pick; car.s = s; car.v = pick.speed * UnityEngine.Random.Range(0.6f, 0.9f);
            car.speedMul = UnityEngine.Random.Range(0.85f, 1.08f);
            car.groundY = 0f; car.groundTimer = 0f;
            pick.occupants.Add(car);
            car.nextPath = ChooseNext(pick, car);
            cars.Add(car);
            Place(car);
            return;
        }
    }
    const float c_margin = 6f;

    readonly List<TrafficModel> neighbourBuf = new List<TrafficModel>();
    List<TrafficModel> NeighbourModels(Vector3 pos)
    {
        neighbourBuf.Clear();
        foreach (var c in cars) if (c != null && Flat(c.transform.position - pos) < 40f) neighbourBuf.Add(c.model);
        return neighbourBuf;
    }

    static float DistToSeg(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a; ab.y = 0f; var ap = p - a; ap.y = 0f;
        float t = Mathf.Clamp01(Vector3.Dot(ap, ab) / Mathf.Max(1e-4f, ab.sqrMagnitude));
        var q = a + ab * t; q.y = p.y;
        return Flat(p - q);
    }

    TrafficCar MakeCar(TrafficModel m)
    {
        if (m == null) return null;
        var go = m.Instantiate(root);
        if (go == null) return null;
        var car = go.AddComponent<TrafficCar>();
        car.Init(this, m);
        return car;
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
        if (c.wrecked) return;
        if (impulse > 2500f)
        {
            // knocked out of traffic: becomes a normal physics body that coasts to a stop
            c.wrecked = true;
            if (c.path != null) c.path.occupants.Remove(c);
            c.path = null;
            if (c.body != null) { c.body.isKinematic = false; c.body.velocity = c.transform.forward * c.v; }
            c.v = 0f;
        }
        else c.v *= 0.3f;
        var h = OnCarHit; if (h != null) h(c, impulse);
    }

    public TrafficCar FindHijackable(Vector3 pos, float radius)
    {
        TrafficCar best = null; float bd = radius;
        foreach (var c in cars)
        {
            if (c == null || c.model.kind == "police" || c.model.kind == "swat") continue;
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
    public List<TrafficPath> next = new List<TrafficPath>();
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
}

// One traffic car. Kinematic body while it drives so the player can hit it.
public class TrafficCar : MonoBehaviour
{
    internal TrafficSystem sys;
    internal TrafficModel model;
    internal TrafficPath path, nextPath;
    internal float s, v, speedMul = 1f, halfLen = 2.35f, groundY, groundTimer;
    internal bool wrecked, dead;
    internal Rigidbody body;
    Renderer[] rends;
    Transform[] wheels;
    float wheelR = 0.33f;
    bool shadowsOn = true;

    public string ModelName { get { return model != null ? model.res : ""; } }
    public string Kind { get { return model != null ? model.kind : "car"; } }
    public float Speed { get { return v; } }

    internal void Init(TrafficSystem s_, TrafficModel m)
    {
        sys = s_; model = m;
        halfLen = m.length * 0.5f;
        body = gameObject.AddComponent<Rigidbody>();
        body.isKinematic = true;
        body.mass = m.mass;
        body.interpolation = RigidbodyInterpolation.Interpolate;
        body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;
        rends = GetComponentsInChildren<Renderer>();
        var wl = new List<Transform>();
        foreach (var t in GetComponentsInChildren<Transform>())
        {
            var n = t.name.ToLowerInvariant();
            if ((n.Contains("wheel") || n.Contains("tire") || n.Contains("tyre")) && t.GetComponent<MeshFilter>() != null) wl.Add(t);
        }
        wheels = wl.ToArray();
    }

    internal void SpinWheels(float dist)
    {
        if (wheels == null || wheels.Length == 0 || dist <= 0f) return;
        float deg = dist / (2f * Mathf.PI * wheelR) * 360f;
        foreach (var w in wheels) if (w != null) w.Rotate(deg, 0f, 0f, Space.Self);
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
        if (sys == null) return;
        var rb = col.rigidbody;
        if (rb == null || rb.isKinematic) return;         // only a dynamic body (the player's car) counts
        if (rb.GetComponentInParent<TrafficCar>() != null) return;
        sys.ReportHit(this, col.impulse.magnitude);
    }
}

// ---------------------------------------------------------------------
// Car models. Resources/Traffic/catalog.txt, one model per line:
//   res  length_m  yaw_deg  kind  weight  paint_material_substring  [mass_kg]
// kind: car | taxi | police | swat   (taxi/police/swat keep their livery)
// Only real, free-licensed production cars; credits in ATTRIBUTION.txt.
// ---------------------------------------------------------------------
public class TrafficModel
{
    public string res, kind = "car", paintKey = "paint";
    public float length = 4.7f, yaw, weight = 1f, mass = 1500f;
    public GameObject prefab;
    public bool recolor { get { return kind == "car"; } }

    // real-world colour mix (China/US new-car surveys: white leads, then black, grey, silver)
    static readonly Color[] Palette = {
        new Color(0.92f,0.92f,0.90f), new Color(0.92f,0.92f,0.90f), new Color(0.90f,0.90f,0.88f),
        new Color(0.05f,0.05f,0.06f), new Color(0.05f,0.05f,0.06f),
        new Color(0.36f,0.37f,0.39f), new Color(0.62f,0.63f,0.65f), new Color(0.62f,0.63f,0.65f),
        new Color(0.08f,0.14f,0.32f), new Color(0.45f,0.06f,0.06f), new Color(0.30f,0.27f,0.22f),
    };
    static readonly Dictionary<string, Material> matCache = new Dictionary<string, Material>();

    public GameObject Instantiate(Transform parent)
    {
        if (prefab == null) return null;
        var holder = new GameObject("Traffic_" + res);
        holder.transform.SetParent(parent, false);
        var go = UnityEngine.Object.Instantiate(prefab, holder.transform, false);
        go.transform.localRotation = Quaternion.Euler(0f, yaw, 0f) * go.transform.localRotation;
        // normalise to the real length, centre, wheels on y=0
        var b = Bounds(go);
        float s = length / Mathf.Max(0.01f, Mathf.Max(b.size.x, b.size.z));
        go.transform.localScale *= s;
        b = Bounds(go);
        go.transform.localPosition -= new Vector3(b.center.x, b.min.y, b.center.z);
        b = Bounds(go);
        var bc = holder.AddComponent<BoxCollider>();
        bc.center = b.center; bc.size = new Vector3(b.size.x * 0.96f, b.size.y * 0.9f, b.size.z * 0.98f);
        foreach (var c in go.GetComponentsInChildren<Collider>()) UnityEngine.Object.Destroy(c);
        if (recolor) Paint(go);
        return holder;
    }

    void Paint(GameObject go)
    {
        var col = Palette[UnityEngine.Random.Range(0, Palette.Length)];
        string ck = col.ToString();
        foreach (var r in go.GetComponentsInChildren<Renderer>())
        {
            var mats = r.sharedMaterials;
            bool changed = false;
            for (int i = 0; i < mats.Length; i++)
            {
                var m = mats[i];
                if (m == null || !m.name.ToLowerInvariant().Contains(paintKey)) continue;
                string key = m.GetInstanceID() + "|" + ck;
                Material inst;
                if (!matCache.TryGetValue(key, out inst))
                {
                    inst = new Material(m) { name = m.name + "_" + ck };
                    if (inst.HasProperty("_Color")) inst.color = col;
                    matCache[key] = inst;
                }
                mats[i] = inst; changed = true;
            }
            if (changed) r.sharedMaterials = mats;
        }
    }

    static Bounds Bounds(GameObject go)
    {
        var rs = go.GetComponentsInChildren<Renderer>();
        if (rs.Length == 0) return new Bounds(go.transform.position, Vector3.one);
        // MeshFilter local bounds -> parent space (renderer.bounds lags a frame after scaling)
        var parent = go.transform.parent;
        bool first = true; var b = new Bounds();
        foreach (var mf in go.GetComponentsInChildren<MeshFilter>())
        {
            if (mf.sharedMesh == null) continue;
            var lb = mf.sharedMesh.bounds;
            var m = parent.worldToLocalMatrix * mf.transform.localToWorldMatrix;
            for (int i = 0; i < 8; i++)
            {
                var c = new Vector3((i & 1) == 0 ? lb.min.x : lb.max.x, (i & 2) == 0 ? lb.min.y : lb.max.y, (i & 4) == 0 ? lb.min.z : lb.max.z);
                var w = m.MultiplyPoint3x4(c);
                if (first) { b = new Bounds(w, Vector3.zero); first = false; } else b.Encapsulate(w);
            }
        }
        foreach (var sm in go.GetComponentsInChildren<SkinnedMeshRenderer>())
        {
            if (sm.sharedMesh == null) continue;
            var lb = sm.sharedMesh.bounds;
            var m = parent.worldToLocalMatrix * sm.transform.localToWorldMatrix;
            for (int i = 0; i < 8; i++)
            {
                var c = new Vector3((i & 1) == 0 ? lb.min.x : lb.max.x, (i & 2) == 0 ? lb.min.y : lb.max.y, (i & 4) == 0 ? lb.min.z : lb.max.z);
                var w = m.MultiplyPoint3x4(c);
                if (first) { b = new Bounds(w, Vector3.zero); first = false; } else b.Encapsulate(w);
            }
        }
        return b;
    }
}

public class TrafficCatalog
{
    readonly List<TrafficModel> models = new List<TrafficModel>();
    public int Count { get { return models.Count; } }
    public IList<TrafficModel> Models { get { return models; } }

    public static TrafficCatalog Load()
    {
        var cat = new TrafficCatalog();
        var ta = Resources.Load<TextAsset>("Traffic/catalog");
        if (ta == null) { Debug.Log("TRAFFIC catalog: Resources/Traffic/catalog.txt not found (no models yet)"); return cat; }
        foreach (var raw in ta.text.Split('\n'))
        {
            var l = raw.Trim();
            if (l.Length == 0 || l[0] == '#') continue;
            var p = l.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 6) continue;
            var m = new TrafficModel();
            m.res = p[0];
            m.length = float.Parse(p[1], CultureInfo.InvariantCulture);
            m.yaw = float.Parse(p[2], CultureInfo.InvariantCulture);
            m.kind = p[3];
            m.weight = float.Parse(p[4], CultureInfo.InvariantCulture);
            m.paintKey = p[5].ToLowerInvariant();
            if (p.Length > 6) m.mass = float.Parse(p[6], CultureInfo.InvariantCulture);
            m.prefab = Resources.Load<GameObject>("Traffic/" + m.res);
            if (m.prefab == null) { Debug.LogWarning("TRAFFIC model missing Resources/Traffic/" + m.res); continue; }
            cat.models.Add(m);
        }
        Debug.Log("TRAFFIC catalog models=" + cat.models.Count);
        return cat;
    }

    // ordinary traffic only (police/swat are spawned by the wanted system);
    // avoid the models already parked right next to the spawn point
    public TrafficModel PickVaried(List<TrafficModel> avoid)
    {
        TrafficModel pick = null;
        for (int tries = 0; tries < 4; tries++)
        {
            float total = 0f;
            foreach (var m in models) if (m.kind == "car" || m.kind == "taxi") total += m.weight;
            if (total <= 0f) return null;
            float r = UnityEngine.Random.value * total;
            foreach (var m in models)
            {
                if (m.kind != "car" && m.kind != "taxi") continue;
                r -= m.weight;
                if (r <= 0f) { pick = m; break; }
            }
            if (pick != null && !avoid.Contains(pick)) return pick;
        }
        return pick;
    }

    public TrafficModel ByKind(string kind)
    {
        TrafficModel best = null; float total = 0f;
        foreach (var m in models) if (m.kind == kind) { total += m.weight; if (UnityEngine.Random.value * total <= m.weight) best = m; }
        return best;
    }
}
