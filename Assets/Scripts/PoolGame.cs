using System.Collections.Generic;
using UnityEngine;

// Playable Chinese 8-ball: a line-port of Godot phase-2 main.gd's pool section
// (same table constants, 2D physics at 1/240 substeps, same simplified rules:
// first pot assigns groups, pot your own to continue, cue-ball foul respots,
// early 8 respots, clear your group then pot the 8 to win; turn banner and cue
// stick recolour red/blue per side).
//
// Modes: Versus = two players pass the phone (default, bench-compatible).
// Ai = human is red (player 1), computer is blue (player 2) and plays its own
// turns. Call SetMode(...) any time (typically before Enter); difficulty
// 0 easy / 1 normal / 2 hard scales AI aim+power error and think delay.
//
// Human input routes (all feed the same aim/power state the UI reads):
//   * AimAtScreenPoint(screenPx, cam) - finger aim, guide head follows finger
//   * BeginSwipe/UpdateSwipe/EndSwipe (or SwipePower) - swipe-up power,
//     release shoots; `power` mirrors the swipe for the power bar
//   * legacy aimHeld/shootHeld fields + A/D/Space keys (bench / GUI buttons)
//
// Stage-4 top-down view adjust (user spec: top-right ⛶ drags/zooms the
// table view and the setting is remembered): PoolGame draws its own
// ⛶ button under the exit/rack column (GameMain needs no change; it
// can hide it via ShowViewButton if it grows a glass equivalent).
// In adjust mode one finger drags (pan), two fingers pinch (zoom),
// a slider + reset + done sit in a top panel, and aim/shoot input is
// refused so adjusting never fires a shot. Pan/zoom persist in
// PlayerPrefs and are clamped every frame so the whole table (plus a
// margin) always stays in frame at any aspect/FOV.
public class PoolGame : MonoBehaviour
{
    public enum PoolMode { Ai, Versus }
    public static Vector2 C = new Vector2(-152f, 40f);   // table centre (world XZ); set per world by GameMain
    const float R = 0.045f;
    const float BX = 1.375f, BZ = 0.665f;
    static readonly Vector2[] Pockets =
    {
        new Vector2(-1.42f, -0.71f), new Vector2(0f, -0.71f), new Vector2(1.42f, -0.71f),
        new Vector2(-1.42f, 0.71f), new Vector2(0f, 0.71f), new Vector2(1.42f, 0.71f),
    };

    class Ball
    {
        public GameObject node; public Vector2 p, v; public int kind; public bool live;
        public Vector2 prevP;   // last synced position, drives rolling rotation
    }

    readonly List<Ball> balls = new List<Ball>();
    Mesh sphereMesh;
    Mesh ringMesh;              // flat annulus, two of them form the "8" digit
    readonly Dictionary<string, Material> mats = new Dictionary<string, Material>();
    Transform cueVis, guideVis;
    MeshRenderer cueRenderer;
    Material guideMat;
    bool built = false;

    // ---- mode / AI state ----
    public PoolMode mode { get; private set; } = PoolMode.Versus;
    public int difficulty { get; private set; } = 1;   // 0 easy, 1 normal, 2 hard
    public bool IsAiTurn { get { return Active && mode == PoolMode.Ai && player == 2 && !moving && !over; } }
    enum AiPhase { Think, Aim, Charge }
    bool aiPlanned = false;
    AiPhase aiPhase = AiPhase.Think;
    float aiTimer = 0f;         // seconds left in current phase
    float aiAimFrom = 0f, aiAimTo = 0f, aiPower = 0f;
    float aiPhaseDur = 1f;

    // ---- swipe-power state ----
    bool swipeActive = false;
    public bool SwipeActive { get { return swipeActive; } }

    // ---- stage-4 view adjust (⛶ pan/zoom, persisted) ----
    public static bool ShowViewButton = true;   // merge round may hide
    public bool ViewAdjustActive { get { return viewAdjust; } }
    public float ViewZoom { get { return viewZoom; } }
    public Vector2 ViewPan { get { return viewPan; } }
    bool viewAdjust = false;
    float viewZoom = 1f;                 // 1 = stage-3 framing, >1 closer
    Vector2 viewPan = Vector2.zero;      // look-target offset from C (m)
    bool viewLoaded = false;
    Camera lastCam;
    Vector2 prevMousePx;
    bool mousePanInit = false;
    float prevPinchDist = 0f;
    const string PrefPanX = "poolViewPanX";
    const string PrefPanZ = "poolViewPanZ";
    const string PrefZoom = "poolViewZoom";
    const float ViewZoomMin = 0.65f;     // zoom-out limit
    const float ViewZoomAbsMax = 2.4f;   // hard cap; full-table clamp is tighter
    const float BaseCamH = 3.04f;        // camera height above cloth (3.95-0.91)
    const float BaseCamOff = 1.30f;      // camera south offset from target

    public bool Active { get; private set; } = false;
    public float aim = 0f;
    public int player = 1;
    readonly int[] group = new int[3];   // 1,2 -> kind (1 red / 2 blue), 0 unassigned
    public bool moving = false, over = false;
    public int winner = 0;
    public string msg = "";
    public float power = 0f;
    bool charging = false;
    float aimHold = 0f;
    readonly List<int> shotPotted = new List<int>();
    bool shotCueDown = false;

    // input fed by GameMain's GUI each frame
    public int aimHeld = 0;        // -1 left, +1 right
    public bool shootHeld = false;
    bool shootPrev = false;

    Material Mat(string key, Color col, float rough = 0.35f)
    {
        if (mats.TryGetValue(key, out var m)) return m;
        m = new Material(Shader.Find("Standard"));
        m.color = col;
        m.SetFloat("_Glossiness", 1f - rough);
        mats[key] = m;
        return m;
    }

    void Build()
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        sphereMesh = go.GetComponent<MeshFilter>().sharedMesh;
        DestroyImmediate(go);
        // Two cue sticks in one: red stick for the red side, blue for blue,
        // swapped per turn in ApplyCueColor (called from DrawCueGuide).
        // Stage-4 fix: tapered round cue (tip r6mm, butt r17mm, unit
        // length along +Z scaled in DrawCueGuide) instead of the thick
        // square bar that read as a blue plank across the table.
        var cueGo = new GameObject("poolvis_cue");
        cueGo.transform.SetParent(transform, false);
        cueGo.AddComponent<MeshFilter>().sharedMesh = CueMesh();
        cueGo.AddComponent<MeshRenderer>().sharedMaterial =
            Mat("cue_red", new Color(0.72f, 0.10f, 0.08f), 0.5f);
        cueVis = cueGo.transform;
        cueRenderer = cueVis.GetComponent<MeshRenderer>();
        Mat("cue_blue", new Color(0.08f, 0.22f, 0.80f), 0.5f);
        guideMat = new Material(Shader.Find("Standard"));
        guideMat.color = new Color(1f, 1f, 1f, 0.55f);
        guideMat.SetFloat("_Mode", 3f);   // transparent
        guideMat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
        guideMat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
        guideMat.SetInt("_ZWrite", 0);
        guideMat.DisableKeyword("_ALPHATEST_ON");
        guideMat.EnableKeyword("_ALPHABLEND_ON");
        guideMat.renderQueue = 3000;
        guideVis = Box(new Vector3(0.016f, 0.005f, 0.55f), guideMat);
        ringMesh = RingMesh(0.055f, 0.105f, 24);
        built = true;
    }

    Transform Box(Vector3 size, Material mat)
    {
        var g = new GameObject("poolvis");
        g.transform.SetParent(transform, false);
        g.transform.localScale = size;
        var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        g.AddComponent<MeshFilter>().sharedMesh = cube.GetComponent<MeshFilter>().sharedMesh;
        DestroyImmediate(cube);
        g.AddComponent<MeshRenderer>().sharedMaterial = mat;
        return g.transform;
    }

    // Flat annulus in the XY plane facing +Z, sized in ball-local units
    // (ball node scale is 0.09, sphere radius 0.5 local). Two stacked rings
    // read as the digit 8 on the black ball's white patch.
    static Mesh RingMesh(float inner, float outer, int seg)
    {
        var verts = new Vector3[seg * 2];
        var norms = new Vector3[seg * 2];
        var tris = new int[seg * 6];
        for (int i = 0; i < seg; i++)
        {
            float a = i / (float)seg * Mathf.PI * 2f;
            var d = new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f);
            verts[i * 2] = d * inner;
            verts[i * 2 + 1] = d * outer;
            norms[i * 2] = Vector3.forward;
            norms[i * 2 + 1] = Vector3.forward;
            int j = (i + 1) % seg;
            // CCW seen from +Z so the front face points out of the patch
            tris[i * 6 + 0] = i * 2; tris[i * 6 + 1] = i * 2 + 1; tris[i * 6 + 2] = j * 2;
            tris[i * 6 + 3] = i * 2 + 1; tris[i * 6 + 4] = j * 2 + 1; tris[i * 6 + 5] = j * 2;
        }
        var m = new Mesh { vertices = verts, normals = norms, triangles = tris };
        m.RecalculateBounds();
        return m;
    }

    // Tapered cue: unit length along Z, tip at +0.5 (r=6mm), butt at
    // -0.5 (r=17mm); DrawCueGuide scales Z to the clamped length.
    static Mesh CueMesh()
    {
        const int seg = 12;
        var verts = new Vector3[seg * 2 + 2];
        var norms = new Vector3[seg * 2 + 2];
        var tris = new int[seg * 12];
        for (int i = 0; i < seg; i++)
        {
            float a = i / (float)seg * Mathf.PI * 2f;
            var d = new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0f);
            verts[i * 2] = d * 0.017f + new Vector3(0f, 0f, -0.5f);
            verts[i * 2 + 1] = d * 0.006f + new Vector3(0f, 0f, 0.5f);
            norms[i * 2] = d; norms[i * 2 + 1] = d;
        }
        verts[seg * 2] = new Vector3(0f, 0f, -0.5f);
        verts[seg * 2 + 1] = new Vector3(0f, 0f, 0.5f);
        norms[seg * 2] = Vector3.back; norms[seg * 2 + 1] = Vector3.forward;
        int t = 0;
        for (int i = 0; i < seg; i++)
        {
            int j = (i + 1) % seg;
            tris[t++] = i * 2; tris[t++] = j * 2; tris[t++] = i * 2 + 1;
            tris[t++] = j * 2; tris[t++] = j * 2 + 1; tris[t++] = i * 2 + 1;
            tris[t++] = seg * 2; tris[t++] = j * 2; tris[t++] = i * 2;
            tris[t++] = seg * 2 + 1; tris[t++] = i * 2 + 1; tris[t++] = j * 2 + 1;
        }
        var m = new Mesh { name = "S4_CueMesh", vertices = verts, normals = norms, triangles = tris };
        m.RecalculateBounds();
        return m;
    }

    static Vector3 World(Vector2 p) { return new Vector3(C.x + p.x, 0.955f, C.y + p.y); }

    // Cue stick + guide beam take the current side's colour, so a turn switch
    // is visible on the table itself, not just in the banner.
    void ApplyCueColor()
    {
        if (!built) return;
        cueRenderer.sharedMaterial = Mat(player == 1 ? "cue_red" : "cue_blue",
            player == 1 ? new Color(0.72f, 0.10f, 0.08f) : new Color(0.08f, 0.22f, 0.80f), 0.5f);
        guideMat.color = player == 1 ? new Color(1f, 0.55f, 0.50f, 0.60f)
                                     : new Color(0.55f, 0.70f, 1f, 0.60f);
    }

    void DrawCueGuide()
    {
        var cue = CueBall();
        if (cue == null || !cue.live) return;
        ApplyCueColor();
        var dir3 = new Vector3(Mathf.Cos(aim), 0f, Mathf.Sin(aim));
        var bp = World(cue.p);
        guideVis.gameObject.SetActive(true);
        guideVis.position = bp + dir3 * (R + 0.28f);
        guideVis.LookAt(bp + dir3 * 2f, Vector3.up);
        cueVis.gameObject.SetActive(true);
        float back = 0.10f + power * 0.35f;   // pull-back grows with charge/swipe
        // Stage-4 fix: cue length 1.15m and the butt is clamped
        // inside the table outline (x+-1.55, z+-0.85 from C) so the
        // stick never juts past the rails in the top-down view.
        var tip = bp - dir3 * back;
        float maxLen = 1.15f;
        if (Mathf.Abs(dir3.x) > 0.001f)
        {
            float lim = dir3.x > 0f ? (tip.x - (C.x - 1.55f)) / dir3.x
                                    : ((C.x + 1.55f) - tip.x) / -dir3.x;
            maxLen = Mathf.Min(maxLen, lim);
        }
        if (Mathf.Abs(dir3.z) > 0.001f)
        {
            float lim = dir3.z > 0f ? (tip.z - (C.y - 0.85f)) / dir3.z
                                    : ((C.y + 0.85f) - tip.z) / -dir3.z;
            maxLen = Mathf.Min(maxLen, lim);
        }
        float cueLen = Mathf.Clamp(maxLen, 0.35f, 1.15f);
        cueVis.localScale = new Vector3(1f, 1f, cueLen);
        cueVis.position = tip - dir3 * (cueLen * 0.5f);
        cueVis.LookAt(bp, Vector3.up);
    }

    void HideCueGuide()
    {
        if (cueVis != null) cueVis.gameObject.SetActive(false);
        if (guideVis != null) guideVis.gameObject.SetActive(false);
    }

    GameObject BallNode(int kind)
    {
        var g = new GameObject("ball");
        g.transform.SetParent(transform, false);
        g.transform.localScale = new Vector3(0.09f, 0.09f, 0.09f);
        g.AddComponent<MeshFilter>().sharedMesh = sphereMesh;
        Color col; string key;
        switch (kind)
        {
            case 1: col = new Color(0.78f, 0.08f, 0.08f); key = "red"; break;
            case 2: col = new Color(0.08f, 0.16f, 0.75f); key = "blue"; break;
            case 3: col = new Color(0.02f, 0.02f, 0.02f); key = "black"; break;
            default: col = new Color(0.95f, 0.95f, 0.95f); key = "cue"; break;
        }
        g.AddComponent<MeshRenderer>().sharedMaterial = Mat(key, col);
        if (kind == 3) AddEightMarks(g.transform);
        return g;
    }

    // White circle patch + black "8" (two ring meshes) on both faces of the
    // black ball, as children so they roll with the ball. Local units: ball
    // sphere radius is 0.5, node scale 0.09 -> world radius 0.045.
    void AddEightMarks(Transform ball)
    {
        for (int side = 0; side < 2; side++)
        {
            var mark = new GameObject("eightMark");
            mark.transform.SetParent(ball, false);
            if (side == 1) mark.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
            var patch = new GameObject("patch");
            patch.transform.SetParent(mark.transform, false);
            patch.transform.localPosition = new Vector3(0f, 0f, 0.46f);
            patch.transform.localScale = new Vector3(0.52f, 0.52f, 0.10f);
            patch.AddComponent<MeshFilter>().sharedMesh = sphereMesh;
            patch.AddComponent<MeshRenderer>().sharedMaterial =
                Mat("eight_patch", new Color(0.96f, 0.96f, 0.94f));
            for (int ring = 0; ring < 2; ring++)
            {
                var digit = new GameObject("digit8");
                digit.transform.SetParent(mark.transform, false);
                digit.transform.localPosition = new Vector3(0f, ring == 0 ? 0.105f : -0.105f, 0.50f);
                digit.AddComponent<MeshFilter>().sharedMesh = ringMesh;
                digit.AddComponent<MeshRenderer>().sharedMaterial =
                    Mat("eight_digit", new Color(0.01f, 0.01f, 0.01f));
            }
        }
    }

    void AddBall(int kind, Vector2 p)
    {
        var n = BallNode(kind);
        balls.Add(new Ball { node = n, p = p, prevP = p, v = Vector2.zero, kind = kind, live = true });
    }

    public void Rack()
    {
        if (!built) Build();
        foreach (var b in balls) Destroy(b.node);
        balls.Clear();
        group[1] = 0; group[2] = 0;
        player = 1; over = false; winner = 0;
        moving = false; power = 0f; charging = false;
        aiPlanned = false; swipeActive = false;
        msg = mode == PoolMode.Ai
            ? "你开球（红方）：拖动瞄准，上滑蓄力、松手出杆"
            : "红方开球：拖动瞄准，上滑蓄力、松手出杆";
        AddBall(0, new Vector2(-1.0f, 0f));
        int idx = 0;
        for (int row = 0; row < 5; row++)
            for (int k = 0; k <= row; k++)
            {
                var p = new Vector2(0.55f + row * 0.082f, (k - row * 0.5f) * 0.094f);
                int kind = idx == 4 ? 3 : (idx % 2 == 0 ? 1 : 2);
                AddBall(kind, p);
                idx++;
            }
        aim = 0f;
        SyncVisuals();
        ApplyCueColor();
    }

    void SyncVisuals()
    {
        foreach (var b in balls)
        {
            b.node.SetActive(b.live);
            b.node.transform.position = World(b.p);
            // Rolling without slipping: rotate about the horizontal axis
            // perpendicular to travel by arc length / radius. Teleports
            // (respot after a foul / early 8) skip the spin.
            var d = b.p - b.prevP;
            float dist = d.magnitude;
            if (b.live && dist > 0.00001f && dist < 0.45f)
            {
                var axis = Vector3.Cross(Vector3.up, new Vector3(d.x, 0f, d.y)).normalized;
                b.node.transform.Rotate(axis, dist / R * Mathf.Rad2Deg, Space.World);
            }
            b.prevP = b.p;
        }
    }

    public void Enter(Transform decoBalls)
    {
        Active = true;
        LoadView();          // remembered ⛶ pan/zoom applies at once
        viewAdjust = false;
        if (decoBalls != null) decoBalls.gameObject.SetActive(false);
        Rack();
        Debug.Log($"POOL enter viewZoom={viewZoom:F2} viewPan=({viewPan.x:F2},{viewPan.y:F2})");
    }

    public void Exit(Transform decoBalls)
    {
        if (viewAdjust) { viewAdjust = false; SaveView(); }
        Active = false;
        if (decoBalls != null) decoBalls.gameObject.SetActive(true);
        foreach (var b in balls) Destroy(b.node);
        balls.Clear();
        aiPlanned = false; swipeActive = false; charging = false; power = 0f;
        HideCueGuide();
        Debug.Log("POOL exit");
    }

    // ---- mode selection (call before Enter, or any time; takes effect from
    // the next turn, cancelling a half-planned AI shot if switched away) ----
    public void SetMode(PoolMode m, int diff)
    {
        mode = m;
        difficulty = Mathf.Clamp(diff, 0, 2);
        aiPlanned = false;
        if (mode == PoolMode.Versus && !swipeActive) { power = 0f; charging = false; }
        Debug.Log($"POOL mode={mode} difficulty={difficulty}");
    }

    public void SetMode(PoolMode m) { SetMode(m, difficulty); }
    public void SetDifficulty(int diff) { difficulty = Mathf.Clamp(diff, 0, 2); }

    // Display names per mode: Ai -> 你/电脑, Versus -> 红方/蓝方.
    public string SideName(int who)
    {
        if (mode == PoolMode.Ai) return who == 1 ? "你（红方）" : "电脑（蓝方）";
        return who == 1 ? "红方" : "蓝方";
    }

    string ShortName(int who)
    {
        if (mode == PoolMode.Ai) return who == 1 ? "你" : "电脑";
        return who == 1 ? "红方" : "蓝方";
    }

    // ---- view adjust: persistence, clamping, camera, input, UI ----
    void LoadView()
    {
        if (viewLoaded) return;
        viewLoaded = true;
        viewPan = new Vector2(PlayerPrefs.GetFloat(PrefPanX, 0f),
                              PlayerPrefs.GetFloat(PrefPanZ, 0f));
        viewZoom = Mathf.Clamp(PlayerPrefs.GetFloat(PrefZoom, 1f),
                               0.4f, ViewZoomAbsMax);
    }

    void SaveView()
    {
        PlayerPrefs.SetFloat(PrefPanX, viewPan.x);
        PlayerPrefs.SetFloat(PrefPanZ, viewPan.y);
        PlayerPrefs.SetFloat(PrefZoom, viewZoom);
        PlayerPrefs.Save();
    }

    public void SetViewAdjust(bool on)
    {
        LoadView();
        if (viewAdjust == on) return;
        viewAdjust = on;
        mousePanInit = false;
        prevPinchDist = 0f;
        if (on)
        {
            CancelSwipe();
            charging = false;
            if (!IsAiTurn) power = 0f;
        }
        else SaveView();
        Debug.Log($"POOL viewAdjust={on} zoom={viewZoom:F2} pan=({viewPan.x:F2},{viewPan.y:F2})");
    }

    public void ToggleViewAdjust() { SetViewAdjust(!viewAdjust); }

    public void ResetPoolView()
    {
        viewPan = Vector2.zero;
        viewZoom = 1f;
        SaveView();
        Debug.Log("POOL viewReset");
    }

    public void SetViewZoom(float zoom)
    {
        LoadView();
        viewZoom = Mathf.Clamp(zoom, 0.4f, ViewZoomAbsMax);
        if (lastCam != null) ClampView(lastCam);
    }

    // Visible half-extents (m) at the cloth plane for the current
    // zoom: halfW across the table, halfD along it (depth is
    // foreshortened by the camera tilt, factor folded in).
    void VisibleHalfExtents(Camera cam, out float halfW, out float halfD)
    {
        float h = BaseCamH / viewZoom;
        float dist = Mathf.Sqrt(h * h + (BaseCamOff / viewZoom) * (BaseCamOff / viewZoom));
        float tanV = Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
        float aspect = cam.aspect > 0.1f ? cam.aspect
                     : (Screen.height > 0 ? Screen.width / (float)Screen.height : 1.78f);
        halfW = dist * tanV * aspect;
        halfD = dist * tanV * 1.15f;
    }

    // Largest zoom that still keeps the whole table (+0.15m margin)
    // inside the frame at zero pan. Stage-4 fix (code review P1):
    // the zoom cap is DECOUPLED from pan -- previously pan fed the
    // cap, so dragging pan at zoom 1.6 collapsed zoom toward 0.4.
    float ZoomMaxFullTable(Camera cam)
    {
        float tanV = Mathf.Tan(cam.fieldOfView * 0.5f * Mathf.Deg2Rad);
        float aspect = cam.aspect > 0.1f ? cam.aspect
                     : (Screen.height > 0 ? Screen.width / (float)Screen.height : 1.78f);
        float distPerZoom = Mathf.Sqrt(BaseCamH * BaseCamH + BaseCamOff * BaseCamOff);
        float needW = 1.70f / Mathf.Max(0.05f, distPerZoom * tanV * aspect);
        float needD = 1.00f / Mathf.Max(0.05f, distPerZoom * tanV * 1.15f);
        // need* are 1/zoom at the fit limit
        float zMax = 1f / Mathf.Max(needW, needD);
        // Floor below ViewZoomMin: a portrait aspect needs zoom < 0.65
        // to fit the table width at all, and full-table wins.
        return Mathf.Clamp(zMax, 0.4f, ViewZoomAbsMax);
    }

    void ClampView(Camera cam)
    {
        // Pan first, against fixed limits independent of zoom, then
        // zoom against its own cap: a pan drag can never change the
        // zoom the user chose, and an extreme pan clamps the pan
        // back instead of collapsing zoom.
        viewPan.x = Mathf.Clamp(viewPan.x, -1.2f, 1.2f);
        viewPan.y = Mathf.Clamp(viewPan.y, -0.7f, 0.7f);
        float zMax = ZoomMaxFullTable(cam);
        viewZoom = Mathf.Clamp(viewZoom, Mathf.Min(ViewZoomMin, zMax), zMax);
    }

    void ApplyViewCamera(Camera cam)
    {
        float tx = C.x + viewPan.x, tz = C.y + viewPan.y;
        cam.transform.position = new Vector3(tx, 0.91f + BaseCamH / viewZoom,
                                             tz + BaseCamOff / viewZoom);
        cam.transform.LookAt(new Vector3(tx, 0.91f, tz), Vector3.up);
    }

    static float Du() { return Mathf.Min(Screen.width / 1280f, Screen.height / 720f); }

    // GUI-space rects (top-left origin), shared by OnGUI drawing and
    // the input guards so a tap on ⛶/panel never aims or shoots.
    // Button sits in the top-right column under GameMain's exit/rack.
    Rect ViewButtonRect()
    {
        float u = Du();
        return new Rect(Screen.width - 176f * u, 138f * u, 160f * u, 52f * u);
    }

    Rect ViewPanelRect()
    {
        float u = Du();
        return new Rect(Screen.width * 0.5f - 340f * u, 96f * u, 680f * u, 96f * u);
    }

    bool GuiPointOverViewUi(Vector2 guiPt)
    {
        if (!ShowViewButton) return false;
        if (ViewButtonRect().Contains(guiPt)) return true;
        return viewAdjust && ViewPanelRect().Contains(guiPt);
    }

    // Any live pointer (touch or mouse) over the view UI right now?
    bool PointerOverViewUi()
    {
        for (int i = 0; i < Input.touchCount; i++)
        {
            var p = Input.GetTouch(i).position;
            if (GuiPointOverViewUi(new Vector2(p.x, Screen.height - p.y))) return true;
        }
        var mp = Input.mousePosition;
        return GuiPointOverViewUi(new Vector2(mp.x, Screen.height - mp.y));
    }

    // Adjust-mode input, fed from Tick: 1 finger/mouse drag pans
    // (table follows the finger), 2-finger pinch zooms, wheel zooms.
    void TickViewAdjustInput(Camera cam)
    {
        VisibleHalfExtents(cam, out float halfW, out float halfD);
        float wppX = Screen.width > 0 ? (2f * halfW) / Screen.width : 0.005f;
        float wppZ = Screen.height > 0 ? (2f * halfD) / Screen.height : 0.005f;
        if (Input.touchCount >= 2)
        {
            var t0 = Input.GetTouch(0);
            var t1 = Input.GetTouch(1);
            float d = Vector2.Distance(t0.position, t1.position);
            if (prevPinchDist > 1f && d > 1f)
                viewZoom *= d / prevPinchDist;
            prevPinchDist = d;
            var midDelta = (t0.deltaPosition + t1.deltaPosition) * 0.5f;
            viewPan.x -= midDelta.x * wppX;
            viewPan.y += midDelta.y * wppZ;
            mousePanInit = false;
        }
        else
        {
            prevPinchDist = 0f;
            if (Input.touchCount == 1)
            {
                var t = Input.GetTouch(0);
                var guiPt = new Vector2(t.position.x, Screen.height - t.position.y);
                if (!GuiPointOverViewUi(guiPt) && t.phase == TouchPhase.Moved)
                {
                    viewPan.x -= t.deltaPosition.x * wppX;
                    viewPan.y += t.deltaPosition.y * wppZ;
                }
            }
            else if (Input.GetMouseButton(0))
            {
                var mp = (Vector2)Input.mousePosition;
                var guiPt = new Vector2(mp.x, Screen.height - mp.y);
                if (mousePanInit && !GuiPointOverViewUi(guiPt))
                {
                    var delta = mp - prevMousePx;
                    viewPan.x -= delta.x * wppX;
                    viewPan.y += delta.y * wppZ;
                }
                prevMousePx = mp;
                mousePanInit = true;
            }
            else mousePanInit = false;
        }
        float wheel = Input.mouseScrollDelta.y;
        if (Mathf.Abs(wheel) > 0.01f)
            viewZoom *= 1f + Mathf.Clamp(wheel, -3f, 3f) * 0.08f;
        ClampView(cam);
    }

    void OnGUI()
    {
        if (!Active || !ShowViewButton) return;
        float u = Du();
        var btnStyle = new GUIStyle(GUI.skin.button)
        {
            fontSize = Mathf.Max(12, Mathf.RoundToInt(17f * u)),
            alignment = TextAnchor.MiddleCenter,
        };
        if (GUI.Button(ViewButtonRect(), viewAdjust ? "⛶ 调整中" : "⛶ 调整桌面", btnStyle))
            ToggleViewAdjust();
        if (!viewAdjust) return;
        var panel = ViewPanelRect();
        GUI.Box(panel, "");
        var labelStyle = new GUIStyle(GUI.skin.label)
        {
            fontSize = Mathf.Max(11, Mathf.RoundToInt(15f * u)),
            alignment = TextAnchor.MiddleLeft,
        };
        GUI.Label(new Rect(panel.x + 16f * u, panel.y + 8f * u, 430f * u, 30f * u),
                  "拖动平移桌面 · 双指缩放（整桌始终入画）", labelStyle);
        GUI.Label(new Rect(panel.x + 16f * u, panel.y + 52f * u, 90f * u, 30f * u),
                  "缩放", labelStyle);
        float zMax = lastCam != null ? ZoomMaxFullTable(lastCam) : ViewZoomAbsMax;
        float newZoom = GUI.HorizontalSlider(
            new Rect(panel.x + 100f * u, panel.y + 60f * u, 300f * u, 24f * u),
            viewZoom, Mathf.Min(ViewZoomMin, zMax), Mathf.Max(ViewZoomMin + 0.01f, zMax));
        if (Mathf.Abs(newZoom - viewZoom) > 0.0005f)
        {
            viewZoom = newZoom;
            if (lastCam != null) ClampView(lastCam);
        }
        GUI.Label(new Rect(panel.x + 412f * u, panel.y + 52f * u, 80f * u, 30f * u),
                  Mathf.RoundToInt(viewZoom * 100f) + "%", labelStyle);
        if (GUI.Button(new Rect(panel.x + 496f * u, panel.y + 44f * u, 82f * u, 40f * u),
                       "重置", btnStyle))
            ResetPoolView();
        if (GUI.Button(new Rect(panel.x + 586f * u, panel.y + 44f * u, 82f * u, 40f * u),
                       "完成", btnStyle))
            SetViewAdjust(false);
    }

    // ---- finger aiming ----
    // Project a screen point onto the ball-centre plane and aim from the cue
    // ball toward it, full 360 degrees: the guide beam head tracks the finger.
    // screenPx is in Unity screen coordinates (origin bottom-left, as in
    // Input.mousePosition / Touch.position). Returns false (aim unchanged)
    // when not the human's aiming moment, the ray misses the plane, or the
    // finger is on top of the cue ball where direction is unstable.
    public bool AimAtScreenPoint(Vector2 screenPx, Camera cam)
    {
        if (!Active || moving || over || IsAiTurn || cam == null) return false;
        if (viewAdjust) return false;   // drag pans the view instead
        if (GuiPointOverViewUi(new Vector2(screenPx.x, Screen.height - screenPx.y)))
            return false;
        var ray = cam.ScreenPointToRay(new Vector3(screenPx.x, screenPx.y, 0f));
        if (ray.direction.y > -0.001f) return false;
        float t = (0.955f - ray.origin.y) / ray.direction.y;
        if (t < 0f) return false;
        return AimAtWorldPoint(ray.origin + ray.direction * t);
    }

    public bool AimAtWorldPoint(Vector3 world)
    {
        if (!Active || moving || over || IsAiTurn) return false;
        var cue = CueBall();
        if (cue == null || !cue.live) return false;
        var d = new Vector2(world.x - C.x, world.z - C.y) - cue.p;
        if (d.magnitude < 0.03f) return false;
        aim = Mathf.Atan2(d.y, d.x);
        return true;
    }

    // ---- swipe-up power ----
    // Begin on touch-down in the power zone, feed the upward swipe length as
    // a normalized 0..1 value while dragging (mirrored into `power` for the
    // UI bar and cue pull-back), End on release to shoot. A release below
    // 3% counts as a cancelled tap, not a shot.
    public bool BeginSwipe()
    {
        if (!Active || moving || over || IsAiTurn) return false;
        if (viewAdjust || PointerOverViewUi()) return false;
        swipeActive = true;
        charging = true;
        power = 0f;
        return true;
    }

    public bool UpdateSwipe(float normalized)
    {
        if (!swipeActive) return false;   // only RouteBegan may begin a swipe
        if (!Active || moving || over || IsAiTurn) { CancelSwipe(); return false; }
        power = Mathf.Clamp01(normalized);
        return true;
    }

    // One-call form: feed normalized swipe length each frame, then EndSwipe.
    public bool SwipePower(float normalized) { return UpdateSwipe(normalized); }

    public bool EndSwipe()
    {
        if (!swipeActive) return false;
        swipeActive = false;
        charging = false;
        float pw = power;
        power = 0f;
        if (!Active || moving || over || IsAiTurn || pw < 0.03f) return false;
        Shoot(Mathf.Max(pw, 0.05f));
        return true;
    }

    public void CancelSwipe()
    {
        swipeActive = false;
        if (charging && !shootHeld) { charging = false; power = 0f; }
    }

    Ball CueBall()
    {
        foreach (var b in balls) if (b.kind == 0) return b;
        return null;
    }

    void Shoot(float pw)
    {
        if (moving || over) return;
        var cue = CueBall();
        if (cue == null || !cue.live) return;
        shotPotted.Clear();
        shotCueDown = false;
        cue.v = new Vector2(Mathf.Cos(aim), Mathf.Sin(aim)) * (0.6f + 3.8f * pw);
        moving = true;
        aiPlanned = false; swipeActive = false; charging = false;
        HideCueGuide();
        Debug.Log($"POOL shoot power={pw:F2} player={player}");
    }

    public void Tick(float dt, Camera cam)
    {
        if (!Active) return;
        LoadView();
        lastCam = cam;
        if (viewAdjust) TickViewAdjustInput(cam);
        else ClampView(cam);
        ApplyViewCamera(cam);
        if (moving)
        {
            int n = Mathf.Clamp(Mathf.CeilToInt(dt / (1f / 240f)), 1, 16);
            for (int s = 0; s < n; s++) Step(1f / 240f);
            SyncVisuals();
            bool anyMoving = false;
            foreach (var b in balls) if (b.live && b.v.magnitude > 0.001f) anyMoving = true;
            if (!anyMoving) { moving = false; Resolve(); }
            charging = false;
            return;
        }
        if (over) { charging = false; HideCueGuide(); return; }
        if (IsAiTurn)
        {
            shootPrev = shootHeld || Input.GetKey(KeyCode.Space);   // no stale edge into the human turn
            TickAi(dt);
            if (!moving) DrawCueGuide();
            return;
        }
        if (viewAdjust)
        {
            // Adjusting the view: no aiming/charging/shooting. Keep the
            // cue guide frozen on the current line and swallow the
            // shoot edge so leaving adjust mode never fires.
            shootPrev = shootHeld || Input.GetKey(KeyCode.Space);
            if (!moving) DrawCueGuide();
            return;
        }
        // aiming (hold accelerates 0.22 -> 1.7 rad/s over 0.9 s, Godot rule);
        // finger aiming via AimAtScreenPoint writes `aim` directly alongside.
        float rot = aimHeld;
        if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow)) rot -= 1f;
        if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) rot += 1f;
        if (rot != 0f)
        {
            aimHold += dt;
            float spd = Mathf.Lerp(0.22f, 1.7f, Mathf.Clamp01(aimHold / 0.9f));
            aim = Mathf.Repeat(aim + rot * spd * dt + Mathf.PI, Mathf.PI * 2f) - Mathf.PI;
        }
        else aimHold = 0f;
        // Legacy hold-to-charge; a live swipe owns `power` instead, so the two
        // never fight over the power bar.
        bool spc = shootHeld || Input.GetKey(KeyCode.Space);
        if (!swipeActive)
        {
            if (spc && !shootPrev) { charging = true; power = 0f; }
            if (!spc && shootPrev && charging)
            {
                charging = false;
                Shoot(Mathf.Max(power, 0.05f));
                power = 0f;
            }
            if (charging) power = Mathf.Min(1f, power + dt / 1.1f);
        }
        shootPrev = spc;
        if (!moving) DrawCueGuide();
    }

    // AI turn: think (delay by difficulty) -> swing the blue cue onto the
    // planned line -> pull back to the planned power -> shoot. Human input
    // routes all refuse while IsAiTurn, so nothing can hijack the shot.
    void TickAi(float dt)
    {
        if (!aiPlanned) PlanAiShot();
        aiTimer -= dt;
        float done = aiPhaseDur > 0f ? Mathf.Clamp01(1f - aiTimer / aiPhaseDur) : 1f;
        if (aiPhase == AiPhase.Aim)
            aim = Mathf.LerpAngle(aiAimFrom * Mathf.Rad2Deg, aiAimTo * Mathf.Rad2Deg,
                                  done * done * (3f - 2f * done)) * Mathf.Deg2Rad;
        else if (aiPhase == AiPhase.Charge)
            power = aiPower * done;
        if (aiTimer > 0f) return;
        if (aiPhase == AiPhase.Think)
        {
            aiPhase = AiPhase.Aim;
            aiAimFrom = aim;
            aiPhaseDur = aiTimer = 0.55f;
        }
        else if (aiPhase == AiPhase.Aim)
        {
            aim = aiAimTo;
            aiPhase = AiPhase.Charge;
            aiPhaseDur = aiTimer = 0.40f;
        }
        else
        {
            float pw = aiPower;
            power = 0f;
            Shoot(pw);   // clears aiPlanned; Resolve hands the turn back
        }
    }

    void Step(float dt)
    {
        foreach (var b in balls)
        {
            if (!b.live) continue;
            var v = b.v;
            if (v == Vector2.zero) continue;
            var p = b.p + v * dt;
            float sp = v.magnitude;
            sp = Mathf.Max(0f, sp - (0.55f + 0.22f * sp) * dt);
            v = sp > 0f ? v.normalized * sp : Vector2.zero;
            b.p = p; b.v = v;
            foreach (var pk in Pockets)
            {
                float cap = Mathf.Abs(pk.x) < 0.1f ? 0.095f : 0.108f;
                if (Vector2.Distance(p, pk) < cap)
                {
                    b.live = false;
                    b.v = Vector2.zero;
                    if (b.kind == 0) shotCueDown = true;
                    else shotPotted.Add(b.kind);
                    break;
                }
            }
            if (!b.live) continue;
            p = b.p; v = b.v;
            if (p.x > BX) { p.x = BX; v.x = -Mathf.Abs(v.x) * 0.72f; v.y *= 0.94f; }
            else if (p.x < -BX) { p.x = -BX; v.x = Mathf.Abs(v.x) * 0.72f; v.y *= 0.94f; }
            if (p.y > BZ) { p.y = BZ; v.y = -Mathf.Abs(v.y) * 0.72f; v.x *= 0.94f; }
            else if (p.y < -BZ) { p.y = -BZ; v.y = Mathf.Abs(v.y) * 0.72f; v.x *= 0.94f; }
            b.p = p; b.v = v;
        }
        for (int i = 0; i < balls.Count; i++)
        {
            var a = balls[i];
            if (!a.live) continue;
            for (int j = i + 1; j < balls.Count; j++)
            {
                var c = balls[j];
                if (!c.live) continue;
                var d = c.p - a.p;
                float dist = d.magnitude;
                if (dist > 0.0001f && dist < R * 2f)
                {
                    var nrm = d / dist;
                    float push = (R * 2f - dist) * 0.5f;
                    a.p -= nrm * push;
                    c.p += nrm * push;
                    float rel = Vector2.Dot(a.v - c.v, nrm);
                    if (rel > 0f)
                    {
                        a.v -= nrm * rel;
                        c.v += nrm * rel;
                    }
                }
            }
        }
    }

    int Remaining(int kind)
    {
        int n = 0;
        foreach (var b in balls) if (b.live && b.kind == kind) n++;
        return n;
    }

    void Respot(int kind, Vector2[] spots)
    {
        foreach (var b in balls)
        {
            if (b.kind != kind) continue;
            foreach (var s in spots)
            {
                bool ok = true;
                foreach (var o in balls)
                    if (o.live && o != b && Vector2.Distance(o.p, s) < R * 2.2f) ok = false;
                if (ok) { b.p = s; b.v = Vector2.zero; b.live = true; return; }
            }
            b.p = spots[0]; b.v = Vector2.zero; b.live = true;
            return;
        }
    }

    void Resolve()
    {
        aiPlanned = false; power = 0f;
        int shooter = player;
        var potted = new List<int>(shotPotted);
        bool foul = shotCueDown;
        if (potted.Contains(3))
        {
            if (group[shooter] != 0 && Remaining(group[shooter]) == 0 && !foul)
            {
                over = true;
                winner = shooter;
                msg = SideName(shooter) + "打进黑 8，获胜！点「重开」再来一局";
                SyncVisuals();
                Debug.Log("POOL win player=" + shooter);
                return;
            }
            Respot(3, new[] { new Vector2(0.71f, 0f), new Vector2(0.55f, 0f), new Vector2(0.87f, 0f) });
            potted.Remove(3);
            player = 3 - shooter;
            msg = "黑 8 还不能打（先清完自己组）——黑 8 已复位，轮到" + SideName(player);
            if (foul) Respot(0, new[] { new Vector2(-1.0f, 0f), new Vector2(-0.8f, 0f), new Vector2(-1.0f, 0.2f) });
            SyncVisuals();
            Debug.Log($"POOL resolve early8 foul={foul} next={player}");
            return;
        }
        if (group[shooter] == 0)
        {
            foreach (var k in potted)
                if (k == 1 || k == 2) { group[shooter] = k; group[3 - shooter] = 3 - k; break; }
        }
        int own = group[shooter];
        bool pottedOwn = own != 0 ? potted.Contains(own) : (potted.Contains(1) || potted.Contains(2));
        if (foul)
        {
            Respot(0, new[] { new Vector2(-1.0f, 0f), new Vector2(-0.8f, 0f), new Vector2(-1.0f, 0.2f), new Vector2(-1.0f, -0.2f) });
            player = 3 - shooter;
            msg = "母球落袋，犯规！母球复位，轮到" + SideName(player);
        }
        else if (pottedOwn)
            msg = mode == PoolMode.Ai && shooter == 2 ? "电脑进袋，继续击球" : "进袋漂亮，继续击球！";
        else
        {
            player = 3 - shooter;
            msg = "未进袋，轮到" + SideName(player);
        }
        SyncVisuals();
        Debug.Log($"POOL resolve potted=[{string.Join(",", potted)}] foul={foul} next={player}");
    }

    // ---- AI shot planning (geometric ghost-ball aiming) ----
    // Legal targets: open table -> any red/blue; grouped -> own group until
    // cleared, then the 8. Every (target, pocket) pair gets a ghost-ball
    // contact point; pairs are rejected for impossible cut angle, ghost
    // outside the cushions, or a blocked cue/target path, then scored by cut
    // angle + distances. Difficulty: easy picks loosely among the best few
    // and adds large aim/power error, hard takes the best line with a small
    // error. No candidate at all -> safety shot at the nearest legal ball.
    void PlanAiShot()
    {
        aiPlanned = true;
        aiPhase = AiPhase.Think;
        aiPhaseDur = aiTimer = difficulty == 0 ? 1.10f : difficulty == 1 ? 0.85f : 0.60f;
        var cue = CueBall();
        aiAimTo = aim;
        aiPower = 0.45f;
        if (cue == null || !cue.live) return;

        var legal = new List<int>();
        if (group[2] == 0) { legal.Add(1); legal.Add(2); }
        else if (Remaining(group[2]) > 0) legal.Add(group[2]);
        else legal.Add(3);

        var candAim = new List<float>();
        var candPow = new List<float>();
        var candScore = new List<float>();
        foreach (var b in balls)
        {
            if (!b.live || !legal.Contains(b.kind)) continue;
            foreach (var pk in Pockets)
            {
                var toPk = pk - b.p;
                float pkDist = toPk.magnitude;
                if (pkDist < 0.01f) continue;
                var pkDir = toPk / pkDist;
                var ghost = b.p - pkDir * (R * 2f);
                if (Mathf.Abs(ghost.x) > BX || Mathf.Abs(ghost.y) > BZ) continue;
                var toGhost = ghost - cue.p;
                float cueDist = toGhost.magnitude;
                if (cueDist < 0.02f) continue;
                var cueDir = toGhost / cueDist;
                float cosCut = Vector2.Dot(cueDir, pkDir);
                if (cosCut < 0.18f) continue;   // cut thinner than ~80 degrees
                if (!SegmentClear(cue.p, ghost, cue, b, R * 1.9f)) continue;
                if (!SegmentClear(b.p, pk, b, cue, R * 1.8f)) continue;
                float cutDeg = Mathf.Acos(Mathf.Clamp(cosCut, -1f, 1f)) * Mathf.Rad2Deg;
                float score = cutDeg * 1.1f + cueDist * 26f + pkDist * 34f;
                candAim.Add(Mathf.Atan2(toGhost.y, toGhost.x));
                candPow.Add(Mathf.Clamp(0.16f + 0.26f * (cueDist + pkDist)
                                        + 0.15f * Mathf.Sin(cutDeg * Mathf.Deg2Rad), 0.25f, 0.92f));
                candScore.Add(score);
            }
        }

        if (candAim.Count > 0)
        {
            // insertion sort by score (candidate count is small)
            for (int i = 1; i < candScore.Count; i++)
                for (int j = i; j > 0 && candScore[j] < candScore[j - 1]; j--)
                {
                    float ts = candScore[j]; candScore[j] = candScore[j - 1]; candScore[j - 1] = ts;
                    float ta = candAim[j]; candAim[j] = candAim[j - 1]; candAim[j - 1] = ta;
                    float tp = candPow[j]; candPow[j] = candPow[j - 1]; candPow[j - 1] = tp;
                }
            int pick = 0;
            if (difficulty == 0) pick = Random.Range(0, Mathf.Min(5, candAim.Count));
            else if (difficulty == 1 && Random.value < 0.25f)
                pick = Random.Range(0, Mathf.Min(3, candAim.Count));
            aiAimTo = candAim[pick];
            aiPower = candPow[pick];
        }
        else
        {
            // Safety: nudge the nearest legal ball, no pocket line available.
            Ball near = null; float best = float.MaxValue;
            foreach (var b in balls)
            {
                if (!b.live || !legal.Contains(b.kind)) continue;
                float d = Vector2.Distance(cue.p, b.p);
                if (d < best) { best = d; near = b; }
            }
            if (near != null)
            {
                var d = near.p - cue.p;
                aiAimTo = Mathf.Atan2(d.y, d.x);
                aiPower = Mathf.Clamp(0.22f + 0.20f * best, 0.30f, 0.55f);
            }
        }
        // Full rack still standing (AI somehow breaking): hit it hard.
        if (Remaining(1) + Remaining(2) >= 13) aiPower = Mathf.Max(aiPower, 0.85f);

        // Difficulty error: bell-shaped (sum of 3 uniforms), std ~ sigma/3.
        float angSigma = difficulty == 0 ? 4.0f : difficulty == 1 ? 1.8f : 0.6f;
        float powSigma = difficulty == 0 ? 0.30f : difficulty == 1 ? 0.16f : 0.06f;
        aiAimTo += Gauss() * angSigma * Mathf.Deg2Rad;
        aiPower = Mathf.Clamp(aiPower * (1f + Gauss() * powSigma), 0.08f, 1f);
        Debug.Log($"POOL ai plan diff={difficulty} aim={aiAimTo:F2} power={aiPower:F2} cands={candAim.Count}");
    }

    static float Gauss()
    {
        return (Random.value + Random.value + Random.value - 1.5f) / 1.5f;   // -1..1, bell-shaped
    }

    bool SegmentClear(Vector2 a, Vector2 b, Ball excl1, Ball excl2, float clearance)
    {
        var ab = b - a;
        float len2 = ab.sqrMagnitude;
        foreach (var o in balls)
        {
            if (!o.live || o == excl1 || o == excl2) continue;
            float t = len2 > 0f ? Mathf.Clamp01(Vector2.Dot(o.p - a, ab) / len2) : 0f;
            if (Vector2.Distance(o.p, a + ab * t) < clearance) return false;
        }
        return true;
    }

    public string InfoText
    {
        get
        {
            string turn;
            if (over) turn = "🏆 " + SideName(winner) + "获胜";
            else if (mode == PoolMode.Ai)
                turn = player == 1 ? "🔴 你的回合（红方）"
                     : aiPlanned && aiPhase == AiPhase.Think ? "🔵 电脑思考中…（蓝方）"
                     : "🔵 电脑回合（蓝方）";
            else turn = player == 1 ? "🔴 红方回合" : "🔵 蓝方回合";
            int g1 = group[1];
            string gs = g1 == 0 ? "未定组（先入袋定组）"
                : $"{ShortName(1)}打{(g1 == 1 ? "红" : "蓝")}球 · {ShortName(2)}打{(g1 == 1 ? "蓝" : "红")}球";
            return $"{turn} · 红剩 {Remaining(1)} 蓝剩 {Remaining(2)} · {gs}\n{msg}";
        }
    }

    public Color InfoColor { get { return player == 1 ? new Color(1.0f, 0.45f, 0.40f) : new Color(0.45f, 0.65f, 1.0f); } }

    // Bench hooks
    public void BenchShoot(float pw) { Shoot(pw); }
    // Bench-only: set the ⛶ view directly (clamped against the last
    // camera Tick saw) so merge-round bench can assert pan/zoom and
    // the full-table floor without synthetic pinch gestures.
    public void BenchSetView(float zoom, Vector2 pan)
    {
        LoadView();
        viewZoom = zoom;
        viewPan = pan;
        if (lastCam != null) ClampView(lastCam);
        Debug.Log($"POOL benchView zoom={viewZoom:F2} pan=({viewPan.x:F2},{viewPan.y:F2})");
    }
    // Bench-only: plan and fire the AI shot immediately, skipping think/aim/
    // charge delays (pair with BenchAdvance to settle the shot).
    public bool BenchAiShootNow()
    {
        if (!IsAiTurn) return false;
        PlanAiShot();
        aim = aiAimTo;
        float pw = aiPower;
        power = 0f;
        Shoot(pw);
        return moving;
    }
    // Bench-only: PlayerPrefs save -> forced reload roundtrip
    // (stage-4 fix assertion: persisted view must come back exact).
    public void BenchSaveReloadView()
    {
        SaveView();
        viewLoaded = false;
        viewZoom = 0.4f; viewPan = new Vector2(9f, 9f); // poison
        LoadView();
        Debug.Log($"POOL benchSaveReload zoom={viewZoom:F2} pan=({viewPan.x:F2},{viewPan.y:F2})");
    }
    public bool BenchMoving { get { return moving; } }
    public float BenchViewZoom { get { return viewZoom; } }
    public Vector2 BenchViewPan { get { return viewPan; } }
    public int BenchRemaining(int kind) { return Remaining(kind); }

    // Bench-only: advance the simulation by whole physics steps regardless of
    // frame rate (the llvmpipe bench runs at ~2 fps, real-time Tick would take
    // minutes of wall time for one shot to settle).
    public void BenchAdvance(float seconds)
    {
        if (!Active || !moving) return;
        int n = Mathf.RoundToInt(seconds / (1f / 240f));
        for (int i = 0; i < n; i++) Step(1f / 240f);
        SyncVisuals();
        bool anyMoving = false;
        foreach (var b in balls) if (b.live && b.v.magnitude > 0.001f) anyMoving = true;
        if (!anyMoving) { moving = false; Resolve(); }
    }
}
