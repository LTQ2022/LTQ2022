using System;
using System.Collections.Generic;
using UnityEngine;

// =====================================================================
// 通缉 WantedSystem (ai2-traffic) -- GTA-style 0..5 stars and police chase.
//
// Crimes raise heat; heat -> stars:
//   ramming a traffic car (TrafficSystem.OnCarHit)        +0.35 (police car: +1.2)
//   ReportCrime(Crime.HitPedestrian / Hijack / ...)       see table below
// Units by stars (real Ford Police Interceptor Utility, unmarked FPIU, Lenco BearCat):
//   1★ 2 cars, 2★ 3, 3★ 4 (+unmarked), 4★ 5 + SWAT BearCat, 5★ 7 + 2 BearCat
// Police drive the road graph (A* route, re-planned every 1.5 s) and go straight
// at the player once they have line of sight within 45 m; they shove traffic
// out of the way (ram physics via TrafficSystem.TryGetPushable).
// Losing them: stay out of every unit's sight for 12 s + 4 s per star -> -1 star.
// Busted: player car under 1.5 m/s with a unit within 7 m for 3 s -> OnBusted.
// Sirens: light bar (red/blue strobe lights + emissive quads) + synthesized wail.
//
// Rabbit wiring (GameMain):
//   WantedSystem.EnsureFor(playerTransform)   (after TrafficSystem.EnsureFor)
//   WantedSystem.SetPlayer(t) on car/walk switch; WantedSystem.Shutdown() on leaving
//   WantedSystem.ReportCrime(WantedSystem.Crime.Hijack, pos)    when hijacking
//   WantedSystem.ReportCrime(WantedSystem.Crime.HitPedestrian, pos)
//   WantedSystem.OnBusted += () => { ... respawn / fine ... }
//   WantedSystem.ShowHud = false  if GameMain draws its own stars (Stars property)
//   settings: WantedSettings.Enabled
// =====================================================================

public static class WantedSettings
{
    public static bool Enabled
    {
        get { return PlayerPrefs.GetInt("wanted_on", 1) != 0; }
        set { PlayerPrefs.SetInt("wanted_on", value ? 1 : 0); PlayerPrefs.Save(); }
    }
}

public class WantedSystem : MonoBehaviour
{
    public enum Crime { RamCar, RamPolice, HitPedestrian, KillPedestrian, Hijack, HijackPolice, Speeding }
    static readonly float[] CrimeHeat = { 0.35f, 1.2f, 0.8f, 1.6f, 1.0f, 2.0f, 0.15f };

    public static WantedSystem Instance { get; private set; }
    public static event Action OnBusted;
    public static event Action<int> OnStarsChanged;
    public static bool ShowHud = true;

    public int Stars { get; private set; }
    public float EvadeProgress { get; private set; }       // 0..1 while hiding
    public bool Seen { get; private set; }

    Transform player;
    Vector3 lastPlayerPos, playerVel;
    float heat, unseenT, bustT, spawnT, crimeCooldown;
    readonly List<PoliceUnit> units = new List<PoliceUnit>();
    internal static AudioClip sirenClip;

    static readonly int[] UnitsFor = { 0, 2, 3, 4, 5, 7 };
    static readonly int[] SwatFor = { 0, 0, 0, 0, 1, 2 };

    public static WantedSystem EnsureFor(Transform t)
    {
        if (Instance == null) Instance = new GameObject("WantedSystem").AddComponent<WantedSystem>();
        Instance.player = t;
        if (t != null) Instance.lastPlayerPos = t.position;
        TrafficSystem.OnCarHit -= Instance.HandleCarHit;
        TrafficSystem.OnCarHit += Instance.HandleCarHit;
        return Instance;
    }

    public static void SetPlayer(Transform t) { if (Instance != null && t != null) { Instance.player = t; Instance.lastPlayerPos = t.position; } }

    public static void Shutdown()
    {
        if (Instance == null) return;
        Destroy(Instance.gameObject); Instance = null;
    }

    public static void ReportCrime(Crime c, Vector3 pos)
    {
        if (Instance != null) Instance.AddCrime(c, pos);
    }

    public static void Clear()
    {
        if (Instance == null) return;
        Instance.heat = 0f; Instance.SetStars(0);
    }

    void OnDestroy()
    {
        TrafficSystem.OnCarHit -= HandleCarHit;
        foreach (var u in units) if (u != null) Destroy(u.gameObject);
        if (Instance == this) Instance = null;
    }

    void HandleCarHit(TrafficCar c, float impulse)
    {
        if (c == null || player == null) return;
        if (Vector3.Distance(c.transform.position, player.position) > 15f) return;   // not the player's doing
        foreach (var u in units) if (u != null && Vector3.Distance(u.transform.position, c.transform.position) < 8f) return;   // police shoved it
        bool cop = c.Kind == CarLibrary.Kind.Police || c.Kind == CarLibrary.Kind.Swat;
        AddCrime(cop ? Crime.RamPolice : Crime.RamCar, c.transform.position);
    }

    void AddCrime(Crime c, Vector3 pos)
    {
        if (!WantedSettings.Enabled) return;
        if (crimeCooldown > 0f && c == Crime.RamCar) return;
        crimeCooldown = 1.0f;
        heat = Mathf.Min(5.99f, heat + CrimeHeat[(int)c] * (Stars == 0 ? 1.5f : 1f));
        unseenT = 0f;
        int s = Mathf.Clamp(Mathf.FloorToInt(heat + 0.35f), Stars, 5);
        if (Stars == 0 && s == 0) s = 1;
        SetStars(s);
    }

    void SetStars(int s)
    {
        s = Mathf.Clamp(s, 0, 5);
        if (s == Stars) return;
        Stars = s;
        if (heat < s) heat = s;
        if (s == 0) heat = 0f;
        var h = OnStarsChanged; if (h != null) h(s);
    }

    void Update()
    {
        if (player == null) return;
        float dt = Time.deltaTime;
        if (dt > 0f) playerVel = Vector3.Lerp(playerVel, (player.position - lastPlayerPos) / dt, 0.3f);
        lastPlayerPos = player.position;
        crimeCooldown -= dt;
        units.RemoveAll(u => u == null);

        if (!WantedSettings.Enabled && Stars > 0) SetStars(0);

        // --- sight & evasion
        Seen = false;
        foreach (var u in units) if (u.CanSee(player.position)) { Seen = true; break; }
        if (Stars > 0)
        {
            if (Seen) { unseenT = 0f; }
            else
            {
                unseenT += dt;
                float need = 12f + 4f * Stars;
                EvadeProgress = unseenT / need;
                if (unseenT >= need) { unseenT = 0f; SetStars(Stars - 1); heat = Stars; }
            }
        }
        else EvadeProgress = 0f;

        // --- busted
        bool close = false;
        foreach (var u in units) if (u.Chasing && Vector3.Distance(u.transform.position, player.position) < 7f) { close = true; break; }
        if (Stars > 0 && close && playerVel.magnitude < 1.5f) bustT += dt; else bustT = Mathf.Max(0f, bustT - dt);
        if (bustT > 3f)
        {
            bustT = 0f; SetStars(0);
            var b = OnBusted; if (b != null) b();
        }

        // --- units
        int want = UnitsFor[Stars], wantSwat = SwatFor[Stars];
        int have = 0, haveSwat = 0;
        foreach (var u in units) if (u.Chasing) { if (u.swat) haveSwat++; else have++; }
        spawnT -= dt;
        if (Stars > 0 && spawnT <= 0f && TrafficSystem.Instance != null && (have < want - wantSwat || haveSwat < wantSwat))
        {
            spawnT = 2.5f;
            bool swat = haveSwat < wantSwat;
            string id = swat ? "swat_bearcat" : (Stars >= 3 && UnityEngine.Random.value < 0.3f ? "police_fpiu_unmarked" : "police_fpiu");
            Spawn(id, swat);
        }
        foreach (var u in units)
        {
            u.Chasing = Stars > 0;
            u.topSpeed = (u.swat ? 28f : 30f + 3f * Stars);
        }
    }

    void Spawn(string id, bool swat)
    {
        Vector3 pos, dir;
        if (!TrafficSystem.Instance.FindSpawnPoint(player.position, 110f, 200f, Camera.main, out pos, out dir)) return;
        var go = CarLibrary.Build(id, null);
        if (go == null) return;
        go.transform.SetPositionAndRotation(pos, Quaternion.LookRotation(Vector3.ProjectOnPlane(player.position - pos, Vector3.up).normalized + dir * 0.01f));
        var u = go.AddComponent<PoliceUnit>();
        u.Init(this, CarLibrary.GetSpec(id), swat);
        units.Add(u);
    }

    internal Transform PlayerT { get { return player; } }
    internal Vector3 PlayerVel { get { return playerVel; } }

    // --- HUD: stars top-right
    void OnGUI()
    {
        if (!ShowHud || Stars == 0 && EvadeProgress <= 0f) return;
        float sz = Mathf.Round(Screen.height * 0.045f);
        var st = new GUIStyle(GUI.skin.label) { fontSize = (int)sz, alignment = TextAnchor.MiddleRight };
        string full = new string('★', Stars), empty = new string('☆', 5 - Stars);
        bool blink = !Seen && Stars > 0 && (Time.time % 0.8f) < 0.4f;
        var r = new Rect(Screen.width - sz * 6.5f, sz * 0.4f, sz * 6f, sz * 1.2f);
        st.normal.textColor = new Color(0, 0, 0, 0.6f);
        GUI.Label(new Rect(r.x + 2, r.y + 2, r.width, r.height), full + empty, st);
        st.normal.textColor = blink ? new Color(1f, 1f, 1f, 0.5f) : new Color(1f, 0.85f, 0.2f);
        GUI.Label(r, "<color=#" + ColorUtility.ToHtmlStringRGBA(st.normal.textColor) + ">" + full + "</color><color=#FFFFFF66>" + empty + "</color>", new GUIStyle(st) { richText = true });
    }

    // synthesized US-style "wail" siren: 650 -> 1450 Hz sweep, 4 s period, with harmonics
    internal static AudioClip SirenClip()
    {
        if (sirenClip != null) return sirenClip;
        int rate = 22050, n = rate * 4;
        var data = new float[n];
        double ph = 0;
        for (int i = 0; i < n; i++)
        {
            float t = (float)i / rate;
            float k = 0.5f - 0.5f * Mathf.Cos(t / 4f * Mathf.PI * 2f);
            float f = 650f + 800f * k;
            ph += 2 * Math.PI * f / rate;
            float s = (float)(Math.Sin(ph) * 0.6 + Math.Sin(ph * 2) * 0.25 + Math.Sin(ph * 3) * 0.12);
            data[i] = Mathf.Clamp(s * 1.3f, -0.9f, 0.9f) * 0.8f;
        }
        sirenClip = AudioClip.Create("siren_wail", n, 1, rate, false);
        sirenClip.SetData(data, 0);
        return sirenClip;
    }
}

// ---------------------------------------------------------------------
public class PoliceUnit : MonoBehaviour
{
    const int GroundLayer = 11, BuildingLayer = 12;
    internal bool swat, Chasing = true;
    internal float topSpeed = 33f;
    WantedSystem ws;
    CarLibrary.Spec spec;
    CarInfo info;
    Rigidbody rb;
    BoxCollider box;
    CarLamps lamps;
    float v, yaw, routeT, stuckT, leaveT, groundY, wheelSpin;
    List<Vector3> route;
    int ri;
    Light redL, blueL;
    Renderer redQ, blueQ;
    AudioSource siren;
    Transform[] wheels = new Transform[4];
    static readonly Collider[] overlap = new Collider[8];

    float Accel { get { return spec != null ? Mathf.Clamp(27.8f / Mathf.Max(3f, spec.zeroTo100), 1.5f, 6f) : 4f; } }

    internal void Init(WantedSystem w, CarLibrary.Spec sp, bool isSwat)
    {
        ws = w; spec = sp; swat = isSwat;
        info = GetComponent<CarInfo>(); lamps = GetComponent<CarLamps>();
        float L = info != null ? info.Length : 5f, W = info != null ? info.Width : 2f, H = info != null ? info.Height : 1.8f;
        box = gameObject.AddComponent<BoxCollider>();
        box.center = new Vector3(0, H * 0.5f, 0); box.size = new Vector3(W, H, L);
        rb = gameObject.AddComponent<Rigidbody>();
        rb.isKinematic = true; rb.mass = spec != null ? spec.massKg : 2200f; rb.interpolation = RigidbodyInterpolation.Interpolate;
        yaw = transform.eulerAngles.y; groundY = transform.position.y;
        string[] wn = { "Wheel_FL", "Wheel_FR", "Wheel_RL", "Wheel_RR" };
        foreach (var t in GetComponentsInChildren<Transform>())
            for (int i = 0; i < 4; i++) if (t.name == wn[i]) wheels[i] = t;

        // light bar: two strobing lights + emissive quads on the roof (SWAT: on the grille)
        float barY = swat ? H * 0.55f : H + 0.08f, barZ = swat ? L * 0.5f + 0.02f : -0.1f;
        redL = MakeLight(new Vector3(-0.35f, barY, barZ), new Color(1f, 0.05f, 0.05f));
        blueL = MakeLight(new Vector3(0.35f, barY, barZ), new Color(0.1f, 0.25f, 1f));
        redQ = MakeBar(new Vector3(-0.32f, barY, barZ), new Color(1f, 0.05f, 0.05f));
        blueQ = MakeBar(new Vector3(0.32f, barY, barZ), new Color(0.1f, 0.25f, 1f));

        siren = gameObject.AddComponent<AudioSource>();
        siren.clip = WantedSystem.SirenClip(); siren.loop = true; siren.spatialBlend = 1f;
        siren.minDistance = 12f; siren.maxDistance = 260f; siren.rolloffMode = AudioRolloffMode.Linear;
        siren.dopplerLevel = 1f; siren.volume = 0.85f; siren.time = UnityEngine.Random.Range(0f, 3.9f);
        siren.Play();
    }

    Light MakeLight(Vector3 lp, Color c)
    {
        var g = new GameObject("strobe"); g.transform.SetParent(transform, false); g.transform.localPosition = lp;
        var l = g.AddComponent<Light>(); l.type = LightType.Point; l.color = c; l.range = 18f; l.intensity = 0f;
        l.shadows = LightShadows.None; l.renderMode = LightRenderMode.ForceVertex;
        return l;
    }

    Renderer MakeBar(Vector3 lp, Color c)
    {
        var g = GameObject.CreatePrimitive(PrimitiveType.Cube);
        Destroy(g.GetComponent<Collider>());
        g.transform.SetParent(transform, false); g.transform.localPosition = lp;
        g.transform.localScale = new Vector3(0.55f, 0.1f, 0.22f);
        var r = g.GetComponent<Renderer>();
        Material baseM = info != null && info.model != null && info.model.mats.Length > 0 ? info.model.mats[0] : r.sharedMaterial;
        var m = new Material(baseM) { name = "lightbar" };
        foreach (var t in new[] { "_MainTex", "_BumpMap", "_MetallicGlossMap", "_EmissionMap", "_OcclusionMap" }) if (m.HasProperty(t)) m.SetTexture(t, null);
        m.color = c * 0.4f; m.EnableKeyword("_EMISSION"); m.SetColor("_EmissionColor", Color.black);
        r.sharedMaterial = m; r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        r.gameObject.name = "lightbar";
        return r;
    }

    internal bool CanSee(Vector3 p)
    {
        var a = transform.position + Vector3.up * 1.4f;
        float d = Vector3.Distance(a, p);
        if (d > 140f) return false;
        if (d < 18f) return true;
        return !Physics.Linecast(a, p + Vector3.up * 0.8f, 1 << BuildingLayer, QueryTriggerInteraction.Ignore);
    }

    void Update()
    {
        // strobes: double flash red then blue, 2.5 cycles/s
        float t = Time.time * 2.5f % 1f;
        bool r = (t < 0.1f) || (t > 0.18f && t < 0.28f), b = (t > 0.5f && t < 0.6f) || (t > 0.68f && t < 0.78f);
        bool on = Chasing;
        redL.intensity = on && r ? 6f : 0f; blueL.intensity = on && b ? 6f : 0f;
        redQ.sharedMaterial.SetColor("_EmissionColor", on && r ? new Color(1f, 0.05f, 0.05f) * 4f : Color.black);
        blueQ.sharedMaterial.SetColor("_EmissionColor", on && b ? new Color(0.1f, 0.25f, 1f) * 4f : Color.black);
        if (siren.isPlaying != on) { if (on) siren.Play(); else siren.Stop(); }
    }

    void FixedUpdate()
    {
        var pt = ws != null ? ws.PlayerT : null;
        if (pt == null) { Destroy(gameObject); return; }
        float dt = Time.fixedDeltaTime;
        Vector3 pos = transform.position, pp = pt.position;
        float dist = Vector3.Distance(pos, pp);

        // leaving: when chase is over, drive off and vanish out of sight
        if (!Chasing)
        {
            leaveT += dt;
            if (dist > 160f || leaveT > 40f) { Destroy(gameObject); return; }
        }
        else leaveT = 0f;

        // target point
        Vector3 target;
        bool direct = Chasing && dist < 45f && CanSee(pp);
        if (direct)
        {
            // aim a little ahead of the player (pursuit), ram at low speed gaps
            target = pp + ws.PlayerVel * Mathf.Clamp(dist / Mathf.Max(5f, v), 0f, 1.2f);
            route = null;
        }
        else
        {
            routeT -= dt;
            if (route == null || routeT <= 0f)
            {
                routeT = 1.5f;
                var dest = Chasing ? pp : pos + transform.forward * 300f;
                route = TrafficSystem.Instance != null ? TrafficSystem.Instance.Route(pos, dest) : null;
                ri = 0;
            }
            float look = 7f + 0.45f * v;
            if (route != null && route.Count > 0)
            {
                while (ri < route.Count - 1 && Flat(route[ri] - pos) < look) ri++;
                target = route[ri];
            }
            else target = Chasing ? pp : pos + transform.forward * 30f;
        }

        // speed planning: corner speed from lateral grip (~0.8 g), slow near player
        Vector3 to = target - pos; to.y = 0f;
        float want = Mathf.Atan2(to.x, to.z) * Mathf.Rad2Deg;
        float dAng = Mathf.DeltaAngle(yaw, want);
        float vmax = topSpeed;
        float turnR = Mathf.Max(4f, to.magnitude / Mathf.Max(0.05f, 2f * Mathf.Sin(Mathf.Abs(dAng) * Mathf.Deg2Rad)));
        vmax = Mathf.Min(vmax, Mathf.Sqrt(7.8f * turnR));
        if (Chasing && direct && dist < 12f) vmax = Mathf.Min(vmax, Mathf.Max(ws.PlayerVel.magnitude + 3f, 6f));
        if (!Chasing) vmax = Mathf.Min(vmax, 16f);
        if (Mathf.Abs(dAng) > 100f) vmax = Mathf.Min(vmax, 6f);
        v = v < vmax ? Mathf.Min(vmax, v + Accel * dt) : Mathf.Max(vmax, v - 9f * dt);

        // steering: yaw rate limited by speed (bicycle model, max ~0.85 g lateral)
        float maxYaw = v > 1f ? Mathf.Min(70f, 8.3f / v * Mathf.Rad2Deg) : 60f;
        float dy = Mathf.Clamp(dAng, -maxYaw * dt, maxYaw * dt);
        yaw += dy;

        // ground follow
        Vector3 np = pos + Quaternion.Euler(0, yaw, 0) * Vector3.forward * v * dt;
        RaycastHit hit;
        if (Physics.Raycast(np + Vector3.up * 4f, Vector3.down, out hit, 10f, 1 << GroundLayer, QueryTriggerInteraction.Ignore)) groundY = hit.point.y;
        np.y = Mathf.Lerp(pos.y, groundY, 0.3f);

        // buildings: don't drive through walls
        if (Physics.Raycast(pos + Vector3.up * 0.8f, Quaternion.Euler(0, yaw, 0) * Vector3.forward, out hit, (info != null ? info.Length * 0.5f : 2.5f) + v * dt + 0.3f, 1 << BuildingLayer, QueryTriggerInteraction.Ignore))
        { v *= 0.3f; np = pos; route = null; }

        rb.MovePosition(np);
        rb.MoveRotation(Quaternion.Euler(0, yaw, 0));

        // shove traffic out of the way
        if (v > 2f)
        {
            int n = Physics.OverlapBoxNonAlloc(transform.TransformPoint(box.center + Vector3.forward * 0.4f), box.size * 0.5f, overlap, transform.rotation, ~0, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < n; i++)
            {
                if (overlap[i].transform.IsChildOf(transform)) continue;
                Transform root; float mass; BoxCollider bc;
                if (TrafficSystem.TryGetPushable(overlap[i], out root, out mass, out bc))
                {
                    var orb = root.GetComponent<Rigidbody>();
                    if (orb != null && !orb.isKinematic)
                        orb.AddForce(transform.forward * v * rb.mass / Mathf.Max(500f, mass) * 0.6f + Vector3.up * 0.5f, ForceMode.VelocityChange);
                    v *= 0.75f;
                }
            }
        }

        // stuck -> respawn out of view
        if (Chasing && v < 1f && dist > 15f) stuckT += dt; else stuckT = 0f;
        if (stuckT > 4f && TrafficSystem.Instance != null)
        {
            stuckT = 0f;
            Vector3 sp, sd;
            if (TrafficSystem.Instance.FindSpawnPoint(pp, 90f, 170f, Camera.main, out sp, out sd))
            {
                transform.position = sp; yaw = Mathf.Atan2(pp.x - sp.x, pp.z - sp.z) * Mathf.Rad2Deg; route = null; v = 0f;
            }
        }

        // wheels + lamps
        float wr = info != null && info.model != null ? info.model.wheelR : 0.36f;
        wheelSpin += v * dt / Mathf.Max(0.2f, wr) * Mathf.Rad2Deg;
        float steer = Mathf.Clamp(dAng, -32f, 32f);
        for (int i = 0; i < 4; i++)
            if (wheels[i] != null) wheels[i].localRotation = Quaternion.Euler(0, i < 2 ? steer : 0f, 0) * Quaternion.Euler(wheelSpin, 0, 0);
        if (lamps != null) { lamps.Brake = v > vmax + 0.5f || (direct && dist < 10f); lamps.Indicator = 0; }
    }

    static float Flat(Vector3 a) { a.y = 0f; return a.magnitude; }
}
