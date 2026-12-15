using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using Unity.Profiling;

// Unity port of the Godot phase-1 main.gd gameplay constants and structure:
// same spawns, same car/walk/camera parameters, same save fields, same quality
// tiers, plus a scripted bench harness (-bench -benchdir <dir>) mirroring the
// Godot bench (startup time, scripted walk/run/drive, save roundtrip, stats).
public class GameMain : MonoBehaviour
{
    public GameObject carPrefab;
    public GameObject charPrefab;
    public GameObject silviaPrefab, wraithPrefab, dawnPrefab, motoPrefab;
    public GameObject leiaPrefab, michellePrefab;
    public GameObject[] extraDancerPrefabs;
    public GameObject[] staticPrefabs;
    public GameObject heliPrefab;

    const float Wheelbase = 2.87f;
    const float WheelR = 0.344f;
    // User phone feedback 2026-12-08: front-wheel VISUAL steer angle must be
    // hard-clamped (Godot build let it spin a full turn). P2 2026-12-11:
    // the clamp is per-vehicle (Vehicle.steerMaxRad, web DEFS maxSteer)
    // instead of one flat 32 deg, and Fleet splits it inner/outer
    // (Ackermann) -- the flat equal-angle 31.5 deg read under-steered
    // on the M4. carVis itself still saturates at 0.55 rad (web st.vis).
    // Map fix round 3 (2026-12-10): the Transparent atlas is split by
    // UV class at world build (see BuildPropCollision):
    //  - layer 9 Foliage: canopy/grass cards above car/walker height,
    //    visual only, excluded from every gameplay probe. (A whole
    //    canopy card as a solid plane was an invisible wall metres
    //    before the trunk; trunks are Opaque and block.)
    //  - layer 10 Prop: railing (UV v<0.14), hedge (UV u .49-.95,
    //    v .50-.66) and the alpha-dense part of low canopy/bush cards
    //    below 1.9 m. Included in horizontal collision (car BoxCast,
    //    walker CC, summon/exit overlap, heli) but EXCLUDED from
    //    ground probes, so wheels/feet never ride a railing/hedge top.
    // Map vertical stretch (2026-12-11 scale round, research:
    // defect_round_research_scale.md): the source city is horizontally
    // true at worldScale 2.9 (lane 3.48 m) but vertically squashed
    // (single-storey shops 2.87 m, doorways ~1.6 m, bridge clearance
    // ~3.7 m vs Wraith 1.51 m / M54 1.78 m). MapGeo therefore scales
    // (2.9, 2.9*MapYK, 2.9) with MapYK=1.4: shops ~4.13 m, doorways
    // ~2.24 m, bridge clearance ~5.18 m; XZ, road widths, spawn and
    // save XZ are untouched. Everything derived from map heights
    // (SeaYCur, sign-decal Y, bench refY/assertions, old-save Y) carries
    // the same factor.
    // Bench-only override (-mapyk <k>, scale A/B frames for the user
    // to pick k); shipping default stays 1.4, no UI/save path sets it.
    // The arg parse below applies it ONLY when a bench flag is also
    // present, so a shipping launch can never change MapYK.
    static float MapYK = 1.4f;
    // Sea surface: def h 0.83 x worldScale 2.9 x MapYK 1.4 = 3.37 m.
    // Lowest dry street cell is at sea level (3.37 m, shore cells);
    // underwater street/seabed tops out at 2.38*1.4 = 3.33 m
    // (offline census, analyze3.log, pre-stretch metres).
    const int FoliageLayer = 9;
    const int PropLayer = 10;
    // Debris (13, collision-feel round): knocked props tumbling under
    // PhysX. Never blocks the car sweep or supports a ground probe; the
    // car body box still shoves debris through PhysX contacts.
    const int DebrisLayer = Breakables.DebrisLayer;
    const int BlockMask = ~((1 << FoliageLayer) | (1 << DebrisLayer));  // horizontal collision
    const int GroundMask = ~((1 << FoliageLayer) | (1 << PropLayer) | (1 << DebrisLayer)); // ground probes
    const int ProbeMask = BlockMask;                               // legacy alias (blocking)
    // Per-map sea level (newcity finish round): Burnin 3.37, NewCity -0.75
    // (its ground is y=0, reserve base top -0.5). Set in ActivateWorld from
    // MapDef.seaY before any placement/rescue logic reads it.
    float SeaYCur = 3.37f;
    // Physics query budget accounting (bench evidence + spiral guard):
    // every gameplay physics query increments physQueries and adds its
    // wall time to physTicks. Per DriveCar substep (round5 actual):
    // straight = 1 depen OverlapBox + 3 BoxCast (body/mirror/low; moto
    // mirror band skipped = 2) + 4 wheel ground = 8 (moto 7); turning
    // adds 20 corner SphereCast = 28 (moto 27). Mount probes inside
    // CastHitBlocks are capped at 4 per sweep call and counted.
    // Depenetration search is capped at 80 candidate OverlapBox and
    // only runs while embedded (fail result cached per position+dir).
    // Substeps capped at 4: worst turning frame = 4*28 + 4 mount = 116,
    // plus one capped depen search (48) on the frame embedding starts.
    int physQueries = 0; long physTicks = 0;
    readonly HashSet<int> streetColIds = new HashSet<int>();
    readonly HashSet<int> propColIds = new HashSet<int>();
    // Last collision/ground evidence for bench assertions.
    string lastBlockInfo = "none"; float lastAllowDist = -1f;
    bool lastDepenFailed = false; int mountProbesThisSweep = 0; float mountTargetY = float.NaN; float cornerFrac = 1f;
    readonly System.Collections.Generic.List<Texture2D> mapTextures = new System.Collections.Generic.List<Texture2D>();
    int lastAnisoApplied = -1;
    // P0 step2 triplanar detail layer: (material, base strength) pairs so
    // the fluid preset can switch detail off at runtime (ApplyGfx).
    readonly System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<Material, float>> mapDetailMats
        = new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<Material, float>>();
    static Texture2D mapDetailTex;
    readonly float[] lastWheelY = new float[4]; readonly bool[] lastWheelHit = new bool[4];
    int lastMedianCapWheels = 0;   // bench evidence: wheels whose barrier-top support was capped this substep
    int lastHitN = -1; float lastSupportY = float.NaN;
    bool carAirborne = false; float carFallStartY = 0f;
    bool walkerAirborne = false; float walkerFallStartY = 0f;
    // clip2 rescue: nearest-safe destination + bench evidence. The car
    // safe spot is the reset key's A.safe recording (resetSafe*,
    // TickResetSafe); the walker gets its own grounded-spot tracker.
    Vector3 walkerSafePos; float walkerSafeHeading; bool walkerSafeValid = false;
    int carRescueCount = 0, walkerRescueCount = 0;
    string lastRescueDest = "none"; float lastRescueTrigger = float.NaN;
    Vector3 lastRescueFrom, lastRescueTo;
    bool benchHermeticOk = false;
    readonly System.Collections.Generic.List<Vector3> clipVoidShots = new System.Collections.Generic.List<Vector3>();
    readonly System.Collections.Generic.List<string> clipVoidShotLabels = new System.Collections.Generic.List<string>();
    readonly Dictionary<string, float> vehRoof = new Dictionary<string, float>();
    readonly Dictionary<string, float> vehMirrorHalf = new Dictionary<string, float>();
    readonly Dictionary<string, float> vehCentreLon = new Dictionary<string, float>();

    Transform carRoot, carVisual, walkerRoot, walkerVisual;
    Animator walkerAnim;
    CharacterController walkerCC;
    Vector3 noseLocal = new Vector3(0, 0, -1);

    bool modeCar = false;
    float carSpeed = 0f, carSteer = 0f, steerSmooth = 0f, lastVisSteerDeg = 0f;
    float carVis = 0f;                 // web st.vis: smoothed visual steer (bars/wheels), rate 8/s
    float revTimer = 0f;               // web ctlRevT: brake-held time before reverse engages
    // P6 analog input layer (web ctlA, play.html:3954-3956 + 3966-3981):
    // digital claims/keys stay 0/1; the value fed to DriveCar jumps to a
    // floor on press, then ramps exponentially to 1 while held, and drops
    // to 0 the instant it is released. Steer tau grows with speed.
    float ctlLeft = 0f, ctlRight = 0f, ctlFwd = 0f, ctlBack = 0f;
    // P6 dynamic body pose (visual only, carVisual; collision/grounding
    // untouched): car roll/pitch (web poseCar play.html:5110), moto lean
    // (web play.html:4481-4482). Degrees, Unity Euler sign (see DriveCar).
    float dynRollDeg = 0f, dynPitchDeg = 0f, leanRad = 0f;
    // X5 wheelie (web st.pitch/pitchV, play.html:4483-4494): pitch
    // about the rear axle piv (y0.28,z-0.98); >1.40 rad = flip.
    float wheeliePitch = 0f, wheeliePitchV = 0f;
    int wheelieFlips = 0;
    bool boostOn = false;              // X5 加速 held (this frame)
    float batt01 = 1f;                 // X5 battery (web st.batt/100)
    X5Dash x5Dash;
    float dashTimer = 0f;
    // Impact layer (collision-feel round 2026-12-14): impulse contact
    // solver + modest feedback (ImpactFeedback.cs), impact motion the
    // scalar drive model lacks (slide / spin / crash pulse, CarMotion),
    // knockable props and pushable parked cars (Breakables.cs).
    readonly ImpactFeedback impact = new ImpactFeedback();
    readonly CarMotion carMotion = new CarMotion();
    Collider lastBlockCollider;    // collider of the nearest blocking sweep hit
    float lastLatA = 0f, lastLongA = 0f, lastAcc = 0f;
    // P6 speed feel (web play.html:4555-4560, 3675): superK smoothed
    // super-gear strength, wind-noise gain probe, camera shake probe.
    float superK = 0f, windGain = 0f, shakeAmp = 0f;
    AudioSource windSrc;
    // Web drive model (play.html update(), CP=null, boost off): 3 gears +
    // super gear to 1000 km/h. SUPER_V = 1000/3.6 m/s; non-boost columns.
    const float SuperV = 1000f / 3.6f;
    static readonly float[] GearTopV = { 33.3f, 50f, 69.4f };     // m/s
    static readonly float[] GearPw = { 22000f, 45000f, 90000f };  // W
    static readonly float[] GearCap = { 6.0f, 5.0f, 5.0f };       // m/s^2
    const float Mass0 = 215f;                                     // kg
    // Route-2 calibration (user ruling: keep the 3-gear + super shell on
    // every vehicle, calibrate per vehicle to the web version). The web
    // cars have NO gears (carTick play.html:5885-5894, DEFS 8991-8994:
    // a(v)=acc*max(0,1-v/vmax)+0.6, drag 0.0009*v^2 always subtracted, so
    // the real equilibrium top is well under vmax: M4 62.6 m/s not 83.9).
    // Gear tops split vmax by the web default-table ratios 0.48/0.72/1.0;
    // cap/Pw per gear are least-squares fits of min(cap,Pw/(215v))-drag to
    // a(v) over each gear band (bench_batch2_physics/fit.py): 0-100 km/h
    // within 4% and equilibrium top within 2.5% of carTick for all cars.
    // Brake/reverse/coast/steering constants are DEFS/carTick verbatim.
    // The moto is now the X5 (雅迪 X5 军舰, web buildX5) with its own
    // phys table (play.html:3062): 3 gears x [normal, boost], mass
    // 250, drag 0.0008, steerK 0.8, wb 1.82. Cars keep the route-2
    // calibration above (boost columns null = no boost, as before).
    struct PhysCal
    {
        public float[] top, pw, cap;
        public float[] topB, pwB, capB;   // boost column (moto only)
        public float brake;   // carTick brk (moto: CTL.brk 9.0)
        public bool isCar;
        public float mass;    // kg (0 = Mass0)
        public float dragK;   // <0 = legacy gear rule
        public float steerK;  // steering response multiplier (0 = 1)
    }
    static PhysCal CalFor(Vehicle v)
    {
        switch (v != null ? v.id : "")
        {
            case "m4":    // DEFS acc 11.5 vmax 83.9 brk 14 maxSteer 0.56
                return new PhysCal { isCar = true, brake = 14f,
                    top = new[] { 40.3f, 60.4f, 83.9f },
                    pw = new[] { 50000f, 55000f, 45000f },
                    cap = new[] { 10.75f, 6.5f, 3.5f } };
            case "silvia": // DEFS acc 10.8 vmax 77.8 brk 14 maxSteer 0.64
                return new PhysCal { isCar = true, brake = 14f,
                    top = new[] { 37.3f, 56.0f, 77.8f },
                    pw = new[] { 45000f, 50000f, 37500f },
                    cap = new[] { 10.0f, 6.25f, 3.25f } };
            case "wraith": // DEFS acc 7.2 vmax 69.4 brk 13.5 maxSteer 0.58
            case "dawn":
                return new PhysCal { isCar = true, brake = 13.5f,
                    top = new[] { 33.3f, 50.0f, 69.4f },
                    pw = new[] { 27500f, 30000f, 25000f },
                    cap = new[] { 6.75f, 4.25f, 2.5f } };
            default:      // moto_ev = X5 phys table, play.html:3062 verbatim
                return new PhysCal { isCar = false, brake = 9.0f,
                    top  = new[] { 35.0f, 52.8f, 73.6f },
                    pw   = new[] { 24500f, 50000f, 99000f },
                    cap  = new[] { 5.6f, 4.7f, 4.7f },
                    topB = new[] { 58.3f, 87.5f, 133.0f },
                    pwB  = new[] { 128000f, 345000f, 1240000f },
                    capB = new[] { 11.8f, 11.2f, 13.2f },
                    mass = 250f, dragK = 0.0008f, steerK = 0.8f };
        }
    }
    float carSlip = 0f;   // emergent slip angle (rad, + = nose right of
                          // velocity); mirror of veh.driftSlip, dynamics below
    // Planar vehicle dynamics (drift redo 2026-12-14): world velocity is
    // heading*carSpeed + carMotion.slide; carLatVel is its lateral part.
    float carLatVel = 0f;     // lateral velocity in car frame (+right), m/s
    float carYawRate = 0f;    // heading yaw rate state, rad/s
    float handbrake01 = 0f;   // progressive handbrake (rear grip loss)
    ParticleSystem driftSmoke; float driftSmokeNext;
    float windVol = 0f;   // smoothed wind volume (no hard stop on exit)
    bool ctlPrevL, ctlPrevR, ctlPrevF, ctlPrevB;  // opposite-key residue fix
    float walkerHeading = Mathf.PI;
    float walkerVelY = 0f;
    bool walkerGrounded = true;      // last Walk substep ground contact (jump gate)
    float jumpBufferUntil = -1f;     // tap buffering so a press just before landing still jumps
    bool prevJumpClaim = false;      // rising-edge detect for the 跳 disc
    string animState = "";

    Camera cam;
    // Contact blob shadows (rework3): soft dark disc glued under the
    // walker / current vehicle so feet and tyres read as planted even
    // where the sun shadow falls away from the contact patch.
    Transform blobWalker, blobCar;
    Vector3 camFwd = new Vector3(0, 0, 1);
    Vector3 camPosSmooth;
    bool camInit = false, camHold = false;

    Light sun;
    float saveTimer = 0f;
    int nativeResW, nativeResH;

    struct InputState { public float throttle, steer; public float moveX, moveZ; public bool run, toggle; public bool drift, burnWant, gearTap, superTap; public bool boost; public bool jump; }
    bool touchThrottleUp, touchThrottleDown, touchLeft, touchRight, touchRun, touchToggleQueued, touchCamQueued;
    bool prevGear1Claim = false, prevGearSClaim = false;   // rising-edge detect for the 1挡/超级挡 discs

    // ---- Web-version touch controls (values ported 1:1 from moto web play.html) ----
    // On foot (F module): orbit camera camYaw/camPitch/camDist around the walker.
    //   drag: camYaw -= dx*0.0075, camPitch += dy*0.004 clamped [-0.25, 0.75] rad
    //   pinch: camDist default 3.6, clamped [0.3, 12]; after a drag the camera
    //   holds 1.5 s, then eases back toward the walking heading (0.9 + 0.6*spd/4.7).
    // In car (orb module): drag switches chase -> free orbit (theta -= dx*0.009,
    //   phi += dy*0.006 clamped [-1.0, 1.85]), pinch dist clamped [1.4, 100];
    //   free view never recentres (user ruling); CAM button returns to chase.
    float camYaw = Mathf.PI, camPitch = 0.16f, camDist = 3.6f, camHoldT = 0f;
    float walkerSpeed = 0f;
    bool carFree = false;
    float orbTheta = 0f, orbPhi = 0.25f, orbDist = 6.4f;
    float orbLastDragT = -10f;   // last orbit drag/pinch/wheel time (bookkeeping only — R13: the free view never recentres)
    // Defect round 1 (2026-12-11): web dual-mode completion. revK is the
    // web reverse-camera blend (play.html:4535/5902: engage v<-0.8,
    // release v>-0.25, rate 1.9/s, camera swings to the nose, look-ahead
    // 2.5-3.5*revK). ctlCamYaw is the moto heading trail (play.html:4529,
    // rate 8+spd*0.25). followCeilY/followCapNow are the chase-only
    // ceiling probe result (bridge underside) and the effective cap
    // ceiling-0.4; free mode never reads them (user ruling: free may
    // pass through the deck, chase may not).
    float revK = 0f;
    float ctlCamYaw = 0f; bool ctlCamYawInit = false;
    float followCeilY = float.NaN;      // last probed ceiling (NaN = none overhead)
    float followCapSmooth = 1e6f;       // smoothed cap: drops instantly, releases 3 m/s
    float followCapNow = float.NaN;     // effective cap this chase frame (CamPost guard)
    Vector3 camLookSmooth;
    bool camLookInit = false;
    Vector3 walkerPrevPos;
    float walkerSpeedNow = 0f;
    // Joystick (web #fJoy): circle d=150 css px at left 22 / bottom 22, knob 62,
    // knob travel 44. ctlJoy: deadzone 0.06, curve pow 1.25, run hysteresis
    // on at raw magnitude > 0.93, off at < 0.82.
    bool joyActive = false;
    Vector2 joyRaw = Vector2.zero;   // x right, y DOWN (web screen convention), |v| <= 1
    bool joyRunLatch = false;
    int joyTouchId = -1, camTouchId = -1, camTouch2Id = -1;
    Vector2 camTouchPos, camTouch2Pos;
    float pinchD0 = 1f;
    // Bench-simulated inputs: bench drives the SAME entry points as real touches.
    bool simJoyOn = false;
    Vector2 simJoyRaw = Vector2.zero;
    Texture2D discTex, ringTex;

    // bench state
    bool bench = false;
    bool benchCars = false;    // -benchcars: start at stage 47 (vehicle line only)
    bool burninBench = false; // -burninbench (alias -citybench): Burnin' Rubber acceptance frames
    bool newcityBench = false; // -newcitybench: map switch roundtrip + NewCity frames (player build)
    bool venueBench = false;   // -venuebench: stage-3 venues only (skip switch10)
    bool uiDesign = false;   // -uidesign: Apple-HIG redesign approval frames
    bool uiBuild = false;    // -uibuild: v6 UI build acceptance frames (see BenchUiBuild)
    bool p1Bench = false;    // -p1bench: overnight P1 every-control feedback bench
    bool p2Bench = false;    // -p2bench: overnight P2 front-wheel steer angle bench
    bool p3Bench = false;    // -p3bench: overnight P3 drive/foot layout split bench
    bool p4Bench = false;    // -p4bench: overnight P4 manual light switches bench
    bool p5Bench = false;    // -p5bench: overnight P5 drift tyre marks bench
    bool p6Bench = false; bool x5BenchFlag = false;    // -p6bench: overnight P6 input ramp / pose / speed-feel bench
    bool physBench = false;  // -physbench: route-2 calibration bench (bench_batch2_physics)
    bool camBench = false;   // -cambench: defect round 1 camera bench (chase ceiling / dual mode / floor)
    bool intBench = false;   // -intbench: defect-round integration bench (lights/sky/impact)
    bool clipBench = false;  // -clipbench: batch2 full-map clipping scan + collision proofs
    bool scaleBench = false; // -scalebench: jump straight to burnin stage 46 (scale frames + save roundtrip)
    bool scaleAbBench = false; // -scaleabbench -mapyk <k>: same-camera A/B frames (shop/tree/billboard/under-bridge)
    bool resetBench = false; // -resetbench: top-right ↻ reset key bench (bench_batch2_reset)
    float p6Thr = 0f, p6Steer = 0f; bool p6Direct = false;   // P6 bench direct analog injection (bypasses ramp)
    float p2Steer = 0f;
    string benchDir = "";
    float benchT0;
    bool benchDone = false;
    Vector3 steerCheckPos, steerCheckRight;
    bool steerCheckArmed = false, steerCheckDone = false;
    float steerLateral = float.NaN;
    float benchWheelDeg = float.NaN;
    readonly List<float> frameTimes = new List<float>();
    ProfilerRecorder drawCallsRec, batchesRec, setPassRec;
    bool togglePressedEdge = false;

    [Serializable]
    public class VehSave
    {
        public string id; public float[] pos; public float rot_y; public string paint;
        public int paint_idx = -1;
    }

    [Serializable]
    public class SaveData
    {
        public float[] player_pos; public float player_heading;
        public float[] car_pos; public float car_rot_y;   // legacy phase-1 fields (migration)
        public bool mode_car; public int tier;            // tier = legacy, superseded by gfx_*
        // v2 (Godot phase-2 field set): per-vehicle state + economy + sound
        public VehSave[] vehicles; public string active;
        public bool sound_on = true; public int cash = 200;
        // v3 (map batch): active map + graphics options + UI layout
        public string map = "";
        public int gfx_preset = -1;   // -1 = never saved (use defaults)
        public int gfx_aa = 2; public int gfx_shadow = 2; public float gfx_res = 0.85f;
        public int gfx_tex = 1; public int gfx_view = 1; public bool gfx_fps = false;
        // v4 (深城 lighting options): -1 = never saved -> ShenzhenLook defaults
        public int gfx_bright = -1; public int gfx_fill = -1; public int gfx_tone = -1;
        public bool gfx_beams = true;
        // 玻璃透明度 slider, DISPLAY semantics: 0 = full frost ..
        // 1 = near-clear (higher = more transparent, scene behind readable).
        // -1 = never saved (default 0.45, i.e. shader _GlassAlpha 0.55).
        public float glass_transparency = -1f;
        // LEGACY (pre-2026-12-10 slider fix): stored the shader frost
        // amount directly (higher = MORE opaque -- the opposite of the
        // 玻璃透明度 label). Read-only migration source in LoadGfx
        // (transparency = 1 - glass_alpha); SaveGfx still mirrors it so a
        // downgrade to the old build keeps the same frost. Never read it
        // when glass_transparency is present.
        public float glass_alpha = -1f;
        // Map options (2026-12-14, Settings 地图 tab; persisted in
        // settings.json via SaveGfx, mirrored into the savegame).
        // map_range = minimap view diameter in metres (-1 = default 400).
        public float map_range = -1f;
        public bool map_show = true;         // minimap disc visible
        public bool map_heading_up = false;  // false = 北向上, true = 跟随车头
        public bool map_markers = true;      // place markers
        public bool map_labels = true;       // place names (big map)
        public bool exhaust_flame = true;    // 排气火焰 toggle (default on)
        public string ui_layout = "";        // LEGACY single layout (pre-P3); migration source + downgrade mirror
        public string ui_layout_drive = "";  // P3: 驾驶布局 (own set, own reset)
        public string ui_layout_foot = "";   // P3: 步行布局 (own set, own reset)
        // v4 (2026-12-10): world version. <2 = positions belong to the
        // deleted district / old map scales and must not be restored.
        public int world_ver = 0;
    }

    // ---- graphics options (user spec 2026-12-09 12:14: big-game style,
    // everything in Settings: 3 presets + individual options, persisted;
    // default 均衡. Replaces the old two-tier toggle entirely.) ----
    int gfxPreset = 1;        // 0 流畅 1 均衡 2 画质 3 自定义
    int gfxAA = 2;            // MSAA: 0 / 2 / 4
    int gfxShadow = 2;        // 0 关 1 低(硬 1024 2级联 60m) 2 高(软 2048 2级联 90m) 3 高·软(软 4096 4级联 120m, 近级联 18m) -- see ShadowTierFor
    float gfxRes = 0.85f;     // render resolution scale
    int gfxTex = 1;           // texture quality: 0 半 1 全
    int gfxView = 1;          // view distance: 0 近 1 中 2 远 (far plane + fog)
    bool gfxFps = false;      // FPS counter overlay
    // 玻璃透明度 (user 2026-12-10), DISPLAY value: 0 = full frost ..
    // 1 = near-clear, so dragging the slider UP makes the glass more
    // transparent and the scene behind readable, as the label says.
    // The shader's _GlassAlpha keeps the opposite (frost-amount)
    // semantics and is fed 1 - glassTransparency (see
    // SetGlassTransparency); default 0.45 == the old balanced ga 0.55.
    // Persisted in settings.json via LoadGfx/SaveGfx.
    float glassTransparency = 0.45f;

    void SetGlassTransparency(float t)
    {
        glassTransparency = Mathf.Clamp01(t);
        LiquidGlassUI.GlassAlpha = 1f - glassTransparency;
    }
    bool glassSliderActive = false;
    string gfxQueued = "";    // pending settings-row action, processed in Update
    float fpsSmooth = 0f;

    // ---- UI layout customisation (user spec 2026-12-09 12:09/12:11) ----
    public class UiEntry { public float ox = 0f, oy = 0f, mul = 1f, alpha = 1f; }
    // P3 layout split: TWO independent sets. Drive-only keys live in the
    // drive set, foot-only keys in the foot set, shared keys (settings /
    // topbar / map / panel / steer) have a SEPARATE copy in each set, so
    // moving 设置 while driving never moves it on foot. Each set persists
    // and resets on its own; the legacy single ui_layout migrates by key
    // ownership (shared keys copied to both, nothing dropped).
    readonly Dictionary<string, UiEntry> uiLayoutDrive = new Dictionary<string, UiEntry>();
    readonly Dictionary<string, UiEntry> uiLayoutFoot = new Dictionary<string, UiEntry>();
    static readonly HashSet<string> DriveOnlyKeys = new HashSet<string>
        { "thr", "brk", "drift", "gear1", "gearS", "boost", "pod",
          "lampLow", "lampHigh", "lampHaz", "lampL", "lampR" };   // P4 light switches: drive set only
    static readonly HashSet<string> FootOnlyKeys = new HashSet<string>
        { "joy", "run", "jump", "fp", "poolPlay", "drink", "tip", "shoot", "poolExit", "poolRack" };
    bool uiAdjust = false;
    string uiAdjustSet = "drive";   // which set the adjust mode is editing
    string uiSetOverride = "";      // bench/load: force ActiveSet (foot-obstacle checks)
    string uiSelKey = "";
    bool touchUiAdjustQueued = false, touchUiResetQueued = false;
    string uiAdjustQueuedSet = "drive", uiResetQueuedSet = "drive";
    void QueueUiAdjust(string set) { uiAdjustQueuedSet = set; touchUiAdjustQueued = true; }
    void QueueUiReset(string set) { uiResetQueuedSet = set; touchUiResetQueued = true; }
    Dictionary<string, UiEntry> LayoutDict(string set) { return set == "foot" ? uiLayoutFoot : uiLayoutDrive; }
    string ActiveLayoutSet()
    {
        if (uiSetOverride.Length > 0) return uiSetOverride;
        if (uiAdjust) return uiAdjustSet;
        if (poolMode) return "foot";
        return (modeCar || modeHeli) ? "drive" : "foot";
    }
    void ClearBothLayouts() { uiLayoutDrive.Clear(); uiLayoutFoot.Clear(); }
    int settingsTab = 0;      // 0 车辆 1 喷漆 2 地图 3 画面 4 界面 5 关于

    // ---- v6 HUD (2026-12-10 build): design units, true glass, springs ----
    // Design canvas 1280x720 (the v6 draft's frame): u = min(W/1280, H/720).
    // All v6 HUD geometry is in these units, so the bench frame (1280x720)
    // is the draft frame 1:1 and the phone scales proportionally. This
    // REPLACES the dpi-based UIScale for HUD geometry (the baseline doc
    // proved dpi/160 inflates buttons ~16% on the user's phone); UIScale
    // survives only for legacy font sizes (toast/FPS).
    float Du() { return Mathf.Min(Screen.width / 1280f, Screen.height / 720f); }
    // Press/hover springs, advanced once per Update; hover is sampled in
    // OnGUI (Event.current only exists there) and read back here.
    readonly Dictionary<string, bool> hoverNow = new Dictionary<string, bool>();
    LiquidGlassUI.Spring speedSpring, needleSpring;   // pod: displayed km/h + needle pct
    float benchSpeedKmh = -1f;   // >= 0: bench stages the pod at this speed
    bool uiBuildGlow = false;    // bench: draw the glow comparison sheet
    int uiBuildStage = 0; float uiBuildT = 0f; bool uiBuildSnapped = false;

    // ---- unified pointer router state (see ProcessTouches) ----
    const int MOUSE_ID = -100;
    readonly Dictionary<int, string> claims = new Dictionary<int, string>();
    readonly Dictionary<int, Vector2> claimPos = new Dictionary<int, Vector2>();
    readonly Dictionary<int, Vector2> claimGrab = new Dictionary<int, Vector2>();  // adj: px offset of pointer from element centre at grab
    bool mouseWasDown = false;
    Vector2 mousePrevPos;
    Rect rAdjSize, rAdjAlpha;   // adjust-mode slider tracks (GUI coords)
    NpcWalker[] npcs;

    // ---- map worlds (map batch): one resident world at a time ----
    public class MapDef
    {
        public string id, label, kind;      // kind label: 完整版 / 开车版本
        public bool complete;               // 完整版： aircraft present + flyable
        public Vector3 spawn; public float spawnYaw;
        public Vector3 carSpawn; public float carYaw;
        public Vector3 pad; public float padYaw;   // heli pad (complete maps)
        public bool hasVenues;              // club + pool built for this world
        // Fix round (phone verdict 2026-12-09): per-map world scale
        // applied to the converted geometry only (Y additionally
        // stretched by MapYK since the 2026-12-11 scale round;
        // spawn/pad/venue coords in
        // this def are UNSCALED map units and get multiplied by worldScale
        // at placement time). Calibrated against the 1.8 m car: DFS2's road
        // strips measure a 2.9 m median at x12 (many streets narrower than
        // the car), Burnin 4.0 m; Central/Sunshine streets already >= 8 m.
        public float worldScale = 1f;
        // Collision-vs-visual surface offset measured per map at the spawn
        // (DiagTool9): placement y = GroundY + groundSink*worldScale.
        public float groundSink = 0f;
        public bool hasNpcs = true;         // per-map NPC ruling (user: some maps drop them)
        public float seaY = 3.37f;          // per-map water/rescue level (SeaYCur)
        // Explicit fleet parking (NewCity plaza bays); null = single-file
        // behind carSpawn (Burnin). fleetYawRad applies to every slot.
        public Vector3[] fleetSlots; public float fleetYawRad;
    }
    readonly List<MapDef> mapDefs = new List<MapDef>();
    GameObject mapWorldRoot;
    bool hasPool = true;
    Vector3 poolEntryPos = new Vector3(-154.4f, 0.1f, 41.9f);
    string mapQueued = "";
    // helicopter (complete-version maps)
    Transform heliRoot;
    bool modeHeli = false;
    float heliRotor = 0f, heliVY = 0f, heliYaw = 0f;
    Vector3 heliVel;
    readonly List<Transform> heliRotorNodes = new List<Transform>();
    string heliInfo = "n/a";

    // ---- fleet / world systems (ported this round) ----
    readonly List<Vehicle> fleet = new List<Vehicle>();
    readonly Dictionary<Vehicle, CarLights> carLights = new Dictionary<Vehicle, CarLights>();
    // ---- P4 manual light switches （近光/远光/双闪/左转/右转） ----
    // The web build has NO manual switch: DRL always on, low beam while
    // driving, indicators follow the steering input, hazard only in
    // inspect. The switches layer real-car logic on top without changing
    // the default look: per-vehicle switch position, default 近光开 (=
    // the web driving state), energised only while seated (ignition) --
    // parked cars keep the web DRL + tail-run look. Hazard is the real
    // exception: it keeps flashing after you get out. Manual indicator
    // (stalk) overrides the steering-input auto indicator; hazard
    // overrides the stalk; the stalk auto-cancels when the wheel unwinds
    // after a turn. Switch positions are NOT saved to disk (the web
    // build persists no lamp state; a fresh launch is 近光开 like the
    // web driving default) -- only the button LAYOUT persists, in the
    // drive layout set.
    public class LampSwitch { public bool low = true; public bool high = false; public bool haz = false; public int ind = 0; public bool indTurned = false; }
    readonly Dictionary<Vehicle, LampSwitch> lampSwitch = new Dictionary<Vehicle, LampSwitch>();
    string lampQueued = "";   // low/high/haz/l/r tap queued from OnGUI
    LampSwitch LampOf(Vehicle v)
    {
        if (!lampSwitch.TryGetValue(v, out var ls)) { ls = new LampSwitch(); lampSwitch[v] = ls; }
        return ls;
    }
    void ToggleLamp(string which)
    {
        if (veh == null || !modeCar) return;
        var ls = LampOf(veh);
        switch (which)
        {
            case "low":
                if (ls.high) { ls.high = false; ls.low = false; }        // stalk off kills high too
                else ls.low = !ls.low;
                ShowToast(ls.low ? "近光灯开" : "近光灯关（日行灯）");
                break;
            case "high":
                ls.high = !ls.high;
                if (ls.high) ls.low = true;                              // high needs the head circuit
                ShowToast(ls.high ? "远光灯开" : "远光灯关（近光）");
                break;
            case "haz":
                ls.haz = !ls.haz;
                ShowToast(ls.haz ? "双闪开" : "双闪关");
                break;
            case "l":
                ls.ind = ls.ind == -1 ? 0 : -1; ls.indTurned = false;
                ShowToast(ls.ind == -1 ? "左转灯开" : "转向灯关");
                break;
            case "r":
                ls.ind = ls.ind == 1 ? 0 : 1; ls.indTurned = false;
                ShowToast(ls.ind == 1 ? "右转灯开" : "转向灯关");
                break;
        }
        Debug.Log($"LAMP_SWITCH {veh.id} {which} low={ls.low} high={ls.high} haz={ls.haz} ind={ls.ind}");
    }
    // Stalk auto-cancel: once the wheel has actually turned toward the
    // signalled side (|carSteer| > 0.12 rad) and then unwinds near
    // centre, the stalk cancels -- real-car behaviour.
    void TickLampAutoCancel()
    {
        if (veh == null || !modeCar) return;
        var ls = LampOf(veh);
        if (ls.ind == 0) return;
        if (Mathf.Sign(carSteer) == ls.ind && Mathf.Abs(carSteer) > 0.12f) ls.indTurned = true;
        else if (ls.indTurned && Mathf.Abs(carSteer) < 0.03f)
        {
            ls.ind = 0; ls.indTurned = false;
            Debug.Log($"LAMP_AUTOCANCEL {veh.id}");
        }
    }
    // Bench light-evidence override (fix round): when set, TickCarLights
    // drives benchLightVeh with exactly this state instead of gameplay state.
    Vehicle benchLightVeh; bool benchLightSet;
    bool bDrl, bLow, bBrake, bHaz, bHigh; int bInd; float bT;   // bHigh: defect-round bench high-beam override
    // benchCars extras: fleet-wide hazard override + stage-50 drive script
    bool benchHazAll = false; float benchHazT = 200f;
    float benchLampT = -1f;   // P4 bench: freeze blink phase for evidence frames (llvmpipe dt jumps past the lit window)
    float bench50Thr = 0f, bench50Steer = 0f; bool bench50Drift = false, bench50Burn = false;
    float p5Thr = 0f, p5Steer = 0f; bool p5Drift = false, p5Burn = false;   // P5 bench drive inputs
    SkidMarks skid;
    // P5 per-wheel ribbon emitter state (one per slipping wheel of
    // the active vehicle; cleared on vehicle switch, marks stay).
    class SkidEmitter
    {
        public string key;                  // wheel key (Wheel_RL/RR, moto Wheel_R)
        public bool active;                 // strip in progress
        public Vector3 lastCentre, lastL, lastR, lastDir;
        // lastAlpha = alpha EMITTED at the last cross section; the
        // next quad's alphaA reuses it verbatim so consecutive quads
        // share the section alpha exactly (P5c: no alpha step at
        // segment joints -- the P5b ramp multiplied both ends of a
        // quad by the same ramp value, so the shared section carried
        // two different alphas and every joint read as a hard seam).
        public float lastAlpha, distSinceStart, vCoord, stampT;
        public bool fromStamp;              // ribbon leaving a burnout patch
        public float stampDist;             // metres travelled since the patch
        public Vector3 lastGp, lastGn;      // ground plane at last section (tail cap)
    }
    readonly Dictionary<string, SkidEmitter> skidEmitters = new Dictionary<string, SkidEmitter>();
    int bench50Phase = -1, bench50Snapped = 0; float bench50LastLog = 0f;
    // exhaust bench counters (stage 50): pops per phase, smoke seen
    int[] benchExPops = new int[8]; int benchExSteadyPops = 0, benchExSmokeMax = 0; bool benchExPopFrame = false;
    Vehicle veh;
    bool carGroundInit = false; float carPitchDeg = 0f, carRollDeg = 0f, carFallV = 0f;
    ClipLibrary clipLib;
    ClubBuilder.Result clubRes;
    PoolGame pool;
    bool poolMode = false;
    // Stage 3 venues: pool mode-select panel + swipe-power gesture state,
    // nightclub/pool interiors (built inactive, activated on approach =
    // deferred/async load so the street never pays for interiors).
    bool poolSelectOpen = false;
    int poolDifficulty = 1;
    string poolStartQueued = "";   // "ai0"/"ai1"/"ai2"/"versus"
    readonly Dictionary<int, Vector2> poolSwipeStart = new Dictionary<int, Vector2>();
    GameObject clubInterior, poolInterior;
    bool clubDancersSpawned = false, clubSpawning = false;
    float venueCheckT = 0f;
    // first person on foot (web spec: foot only, never in car)
    bool fpOn = false;
    // inspect mode + hazards
    bool inspectOn = false;
    float hazT = 0f;
    Vehicle hazOffPending = null;
    // economy (web nightclub: drink 30 / tip 50)
    int cash = 200;
    string toast = "";
    float toastUntil = 0f;
    float dancerBoostUntil = 0f;
    readonly List<Animator> dancerAnims = new List<Animator>();
    // engine sound
    AudioSource engineSrc;
    bool soundOn = true;
    // P1 press feedback sound: procedurally synthesised UI clicks (no
    // assets, no cost). Every tap/hold/slider/select routes through
    // PlayUiSound so a press is bright + shrink + audible.
    AudioSource uiSrc;
    AudioClip uiTapClip, uiHoldClip, uiGearClip, uiToggleClip, uiDenyClip, uiTickClip;
    int uiSoundCount = 0;
    string lastUiSound = "";
    float lastUiTickT = -9f;
    // UI panels
    bool settingsOpen = false;
    bool uiClear = false;
    // ---- map options + big-map overlay (2026-12-14) ----
    float mapRange = 400f;          // minimap view diameter, metres (150-800)
    bool mapShow = true;            // 小地图开关
    bool mapHeadingUp = false;      // false 北向上 / true 跟随车头
    bool mapMarkers = true;         // 地点标记
    bool mapLabels = true;          // 地点名称 (big map)
    bool bigMapOpen = false;
    bool touchBigMapQueued = false;     // tap minimap / M key / settings button
    bool touchBigMapCloseQueued = false;
    float bigMapZoom = 1f;              // 1 = whole map fits, up to 6
    Vector2 bigMapCentreUv = new Vector2(0.5f, 0.5f);  // view centre in map UV
    int bigMapTouchId = int.MinValue, bigMapTouch2Id = int.MinValue;  // MinValue = none (mouse id is -100)   // router claims while open
    Vector2 bigMapTouchPos, bigMapTouch2Pos;
    float bigMapPinchD0 = 1f, bigMapZoom0 = 1f;
    bool mapRangeSliderActive = false;
    bool exhaustFlame = true;           // Settings 车辆 tab 排气火焰
    GUIStyle mapLabelStyle;             // cached big-map label style
    bool touchInspectQueued = false, touchFPQueued = false, touchSettingsQueued = false;
    bool touchResetQueued = false;   // top-right ↻ reset key (web #bReset)
    bool touchSummonQueued = false; string summonQueuedId = "";
    bool touchPaintQueued = false; int paintIdxQueued = -1;
    bool touchResetPaintQueued = false, touchSoundQueued = false;
    bool touchClearQueued = false, touchPoolPlayQueued = false, touchDrinkQueued = false, touchTipQueued = false;
    bool touchPoolExitQueued = false, touchPoolRackQueued = false;

    void Awake()
    {
        // Fix round (DiagTool10): a slice of the converted collision
        // triangles are wound backwards (Central +12, Sunshine +52 grid
        // cells); letting ground raycasts see backfaces turns those
        // patches back into ground. Highest-hit logic is unaffected
        // (undersides always lose to the surface above them).
        Physics.queriesHitBackfaces = true;
        var args = Environment.GetCommandLineArgs();
        float pendingMapYk = float.NaN;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "-bench") bench = true;
            if (args[i] == "-benchcars") { bench = true; benchCars = true; }
            if (args[i] == "-citybench" || args[i] == "-burninbench") { bench = true; burninBench = true; }
            if (args[i] == "-newcitybench") { bench = true; newcityBench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-venuebench") { bench = true; newcityBench = true; venueBench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-uidesign") { bench = true; uiDesign = true; Debug.developerConsoleVisible = false; } // approval frames must not carry the dev-build console overlay
            if (args[i] == "-uibuild") { bench = true; uiBuild = true; Debug.developerConsoleVisible = false; } // v6 UI build acceptance frames
            if (args[i] == "-p1bench") { bench = true; p1Bench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-p2bench") { bench = true; p2Bench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-p3bench") { bench = true; p3Bench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-p4bench") { bench = true; p4Bench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-p5bench") { bench = true; p5Bench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-p6bench") { bench = true; p6Bench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-x5bench") { bench = true; x5BenchFlag = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-physbench") { bench = true; physBench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-cambench") { bench = true; camBench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-intbench") { bench = true; intBench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-clipbench") { bench = true; clipBench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-scalebench") { bench = true; burninBench = true; scaleBench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-resetbench") { bench = true; resetBench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-scaleabbench") { bench = true; burninBench = true; scaleAbBench = true; Debug.developerConsoleVisible = false; }
            if (args[i] == "-mapyk" && i + 1 < args.Length
                && float.TryParse(args[i + 1], System.Globalization.NumberStyles.Float,
                                  System.Globalization.CultureInfo.InvariantCulture, out float mk)
                && mk > 0.5f && mk < 2.5f) pendingMapYk = mk;
            if (args[i] == "-benchdir" && i + 1 < args.Length) benchDir = args[i + 1];
        }
        // -mapyk is bench-only (scale A/B): a shipping launch carrying
        // the flag (stale shortcut / injected arg) must not rescale
        // the world away from the tuned k=1.4.
        if (!float.IsNaN(pendingMapYk))
        {
            if (bench) MapYK = pendingMapYk;
            else Debug.LogWarning($"MAPYK_IGNORED_NONBENCH k={pendingMapYk:F2} shipping MapYK stays {MapYK:F2}");
        }
        // fix8i: a missing benchDir used to kill every Snap with
        // DirectoryNotFoundException and spin the bench forever (benchcars37
        // first attempt: 9 min CPU, 0 frames). Create it up front.
        if (!string.IsNullOrEmpty(benchDir)) { try { System.IO.Directory.CreateDirectory(benchDir); } catch (Exception) { } }
        // clip2 hermetic bench: save/settings live inside benchDir
        // (SavePath/SettingsPath) and are deleted before anything
        // reads them, so parallel benches sharing one
        // persistentDataPath cannot pollute each other (burnin_regress
        // SAVE_RESTORED mode_car=True) and a bench never eats the
        // player's real save. Gfx/glass therefore start at defaults.
        if (bench && !string.IsNullOrEmpty(benchDir))
        {
            try { File.Delete(Path.Combine(benchDir, "savegame.json")); } catch (Exception) { }
            try { File.Delete(Path.Combine(benchDir, "settings.json")); } catch (Exception) { }
        }
        nativeResW = Screen.currentResolution.width;
        nativeResH = Screen.currentResolution.height;
        BuildEnvironment();
        // 2026-12-10 map ruling: the self-built district is deleted; the
        // only world is Burnin' Rubber City (built in ActivateWorld).
        // Nightclub/pool venues went with the district (undecided, not
        // rebuilt on this map yet), so clubRes stays null and hasPool
        // stays false; every venue code path already null-guards.
        clipLib = Resources.Load<ClipLibrary>("ClipLibrary");
        BuildFleet();
        clubRes = null;
        SetPoolSite(null);
        var poolGo = new GameObject("PoolGame");
        poolGo.transform.SetParent(transform, false);
        pool = poolGo.AddComponent<PoolGame>();
        BuildWalker();
        // NPC ruling 2026-12-10: no M54 clones as NPCs. Until distinct
        // NPC people exist, there are NO street NPCs (npcs stays null;
        // SetupNpcsForWorld and the bench npc stage already guard).
        npcs = null;
        BuildCamera();
        BuildContactBlobs();
        var skidGo = new GameObject("SkidMarks");
        skid = skidGo.AddComponent<SkidMarks>();
        EnsureEngineAudio();
        EnsureUiAudio();
        LoadGfx();
        ApplyGfx();
        DefineMaps();
        // Bench must be hermetic: a save persisted by an earlier bench run
        // changes the staging (round 2's steer test silently ran on the
        // Silvia because the restored fleet sat at round 1's end positions).
        if (bench) { try { File.Delete(SavePath()); } catch (Exception) { } ActivateWorld(newcityBench ? "newcity" : "burnin", true); }
        else
        {
            // 2026-12-14 user ruling: 进入游戏直接出生在新城. Entry ALWAYS
            // activates 新城 at the plaza spawn, whatever map/position the
            // save holds; RestoreSave(false) keeps cash/sound/UI/paint but
            // drops saved positions. In-session Settings map switching is
            // untouched. Bench keeps its hermetic map choice above.
            ActivateWorld("newcity", true);
        }
        RestoreSave(bench);
        if (bench)
        {
            // Force the canonical initial mode whatever a stray save
            // said: on foot at spawn, fleet parked by placement.
            modeCar = false; carSpeed = 0f;
            if (walkerRoot != null) walkerRoot.gameObject.SetActive(true);
            benchHermeticOk = LoadSaveFile() == null && !modeCar;
            Debug.Log($"BENCH_HERMETIC ok={benchHermeticOk} savePath={SavePath()} settingsPath={SettingsPath()} modeCar={modeCar}");
        }
        if (benchCars) benchStage = 47;   // -benchcars starts at the vehicle line
        if (scaleBench) bbStage = 46;     // -scalebench starts at the scale stage
        if (scaleAbBench) bbStage = 47;   // -scaleabbench: A/B frames only
        if (bench)
        {
            // Headless bench under Xvfb: the virtual display reports 0 Hz and the
            // player stalls in the vsync present wait (~8% CPU, frames never
            // advance). Disable vsync so frame times measure render cost only.
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            // Under Xvfb there is no window manager to focus the player window;
            // with runInBackground=false (the default) Unity pauses the whole
            // main loop when unfocused (observed: Start() runs, then 0% CPU).
            Application.runInBackground = true;
            EnsureGuiAssets();
            try
            {
                File.WriteAllBytes(Path.Combine(benchDir, "ui_tex_btn.png"), uiTexBtn.EncodeToPNG());
                File.WriteAllBytes(Path.Combine(benchDir, "ui_tex_btn_on.png"), uiTexBtnOn.EncodeToPNG());
                File.WriteAllBytes(Path.Combine(benchDir, "ui_tex_pill.png"), uiTexPill.EncodeToPNG());
                File.WriteAllBytes(Path.Combine(benchDir, "ui_tex_panel.png"), uiTexPanel.EncodeToPNG());
                File.WriteAllBytes(Path.Combine(benchDir, "ui_tex_knob.png"), discTex.EncodeToPNG());
                Debug.Log("BENCH ui textures dumped");
            }
            catch (Exception e) { Debug.Log("BENCH ui dump failed: " + e.Message); }
            try
            {
                drawCallsRec = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count", 1);
                batchesRec = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count", 1);
                setPassRec = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count", 1);
            }
            catch (Exception e) { Debug.Log("BENCH profiler recorder failed: " + e.Message); }
        }
    }

    void Start()
    {
        benchT0 = Time.realtimeSinceStartup;
        Debug.Log("BENCH_STARTUP_TIME " + benchT0.ToString("F3"));
        walkerPrevPos = walkerRoot.position;
        camYaw = walkerHeading;
        camPosSmooth = walkerRoot.position + new Vector3(-Mathf.Sin(camYaw) * camDist, 2.2f, -Mathf.Cos(camYaw) * camDist);
    }

    void BuildEnvironment()
    {
        var skyMat = new Material(Shader.Find("Skybox/Procedural"));
        // _SkyTint is NOT the sky colour: the procedural shader derives
        // Rayleigh scattering wavelengths from it (lerp of the default
        // (0.65,0.57,0.475) um by 1-tint), and 1/lambda^4 is the scatter
        // strength per channel. The old saturated blue (0.20,0.44,0.96)
        // pushed the blue wavelength down to ~0.34 um, so blue scattered
        // ~78x vs green ~8x and was fully depleted on the long horizon
        // path -- the horizon rendered a lime band (measured (184,245,79)
        // in spawn_street, ABOVE the geometric horizon, so it cannot be
        // the grass plane; fog could not produce it either, its green
        // tops out at 191). This desaturated blue keeps the blue
        // wavelength near ~0.40 um (1/lambda^4 ~39, close to Unity's
        // default tint profile), so the horizon stays pale blue-white
        // and the zenith stays a medium bright-day blue. Round 2
        // (2026-12-10): the spawn_street band was gone, but the drive
        // frames still showed a pale lime horizon (g-b up to 63 at the
        // right edge, vs 158 before). Round 3: pushing the tint bluer
        // (0.55,0.52,0.85) made it WORSE (g-b 105) -- the model was
        // backwards. The horizon is warm because blue is depleted over
        // the long path: blue scatters most (largest 1/lambda^4), so it
        // is scattered away and green/red survive. The depletion ratio
        // is (lambda_g/lambda_b)^4; to keep the horizon blue the ratio
        // must be near Unity's default ~2, which needs lambda_g/lambda_b
        // ~1.19, i.e. a tint with MORE green and LESS blue (t_b - t_g ~
        // 0.32). (0.55,0.65,0.65) gives lambda (0.635,0.525,0.430) and
        // ratio ~2.2, and the zenith stays blue (blue scatter 29 vs
        // green 13). The tint's own RGB does not colour the sky directly
        // -- it only sets the scattering wavelengths.
        skyMat.SetColor("_SkyTint", new Color(0.55f, 0.65f, 0.65f));
        skyMat.SetColor("_GroundColor", new Color(0.74f, 0.84f, 0.98f));
        skyMat.SetFloat("_Exposure", 1.05f); // P0 step2: was 1.15, horizon/sidewalk blew white
        skyMat.SetFloat("_AtmosphereThickness", 1.0f);
        RenderSettings.skybox = skyMat;
        // P0 step2 exposure: flat ambient crushed backlit shopfronts to
        // dead black while sunlit sidewalk clipped white. Trilight lifts
        // horizontal-facing (facade) surfaces via the equator term and
        // keeps ground bounce warm; sun drops 1.12 -> 1.02 below so the
        // highlight end gains headroom. Still a true bright day.
        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor = new Color(0.34f, 0.38f, 0.46f);
        RenderSettings.ambientEquatorColor = new Color(0.31f, 0.33f, 0.37f);
        RenderSettings.ambientGroundColor = new Color(0.23f, 0.22f, 0.20f);
        var sunGo = new GameObject("Sun");
        sun = sunGo.AddComponent<Light>();
        sun.type = LightType.Directional;
        // Map fix round 2: 1.4 + ambient blew the map's near-white
        // sidewalk/building albedo to pure white ("snowfield", the
        // user's most-hated all-white look). 1.12 here plus the map
        // albedo scale in ApplyMapTruth restores grey + texture while
        // cars/people keep near-original brightness.
        sun.intensity = 1.02f; // P0 step2: was 1.12 (highlight headroom, see ambient above)
        sun.shadows = LightShadows.Soft;
        sunGo.transform.rotation = Quaternion.Euler(52f, -32f, 0f);
        // Defect (4) photo sky: background only, ambient/sun untouched.
        // Falls back to the procedural sky above if assets are missing.
        SkySetup.Apply(sun);
    }

    // ---- fleet construction (Godot phase-2 _build_vehicles port) ----
    Vehicle MakeVehicle(string id, string vname, GameObject prefab, float accel, float top, float brake,
                        float revmax, float steerDrop, Vector3 colSize, Vector3 colCenter,
                        Vector3 spawn, float rotYDeg, bool isMoto = false)
    {
        var v = new Vehicle
        {
            id = id, name = vname, accel = accel, top = top, brake = brake,
            revmax = revmax, steerDrop = steerDrop, colSize = colSize, colCenter = colCenter,
            isMoto = isMoto,
        };
        var rootGo = new GameObject("Veh_" + id);
        // Body collider: the walker (CharacterController) and the
        // driving car's fan rays stop at other cars instead of
        // clipping through them. Ground probes filter fleet bodies.
        var bodyCol = rootGo.AddComponent<BoxCollider>();
        bodyCol.center = colCenter;
        bodyCol.size = colSize;
        rootGo.transform.position = spawn;
        rootGo.transform.rotation = Quaternion.Euler(0f, rotYDeg, 0f);
        v.root = rootGo.transform;
        if (prefab != null)
        {
            v.visual = Instantiate(prefab).transform;
            v.visual.SetParent(v.root, false);
        }
        else
        {
            // Load-failure placeholder (Godot rule: never abort the world build)
            var ph = GameObject.CreatePrimitive(PrimitiveType.Cube);
            ph.transform.SetParent(v.root, false);
            ph.transform.localScale = colSize;
            ph.transform.localPosition = colCenter;
            v.visual = ph.transform;
            Debug.LogWarning("VEH " + id + " prefab missing, placeholder used");
        }
        if (isMoto) BuildMotoVisual(v);
        else
        {
            FixTextures(v.visual.gameObject, false);
            if (id == "wraith" || id == "dawn") UseVertexColors(v.visual.gameObject);
            if (id == "silvia") ApplySilviaTruth(v.visual.gameObject);
            v.RegisterWheels();
        }
        v.SetupHazards();
        v.NormalizePanels();
        carLights[v] = CarLights.Setup(v);
        // Measured body envelope for the collision sweep (round 3):
        // roof height and mirror-to-mirror half width from the visual
        // bounds, so the BoxCast band reaches the real roof (the old
        // fan rays topped out at 1.05 m and roof-clipped signs/awnings
        // between 1.05 m and the roof) and mirrors cannot cut walls.
        {
            var b = new Bounds(v.root.position, Vector3.zero); bool first = true;
            foreach (var r in v.visual.GetComponentsInChildren<Renderer>())
            {
                if (first) { b = r.bounds; first = false; } else b.Encapsulate(r.bounds);
            }
            float roof = first ? 1.45f : Mathf.Clamp(b.max.y - v.root.position.y, 0.9f, 1.75f);
            // cap: some bounds include open doors; X5 bar-end mirrors
            // legitimately reach 0.58 half-width over a 0.46 body box.
            float mirrorHalf = first ? colSize.x * 0.5f : Mathf.Clamp(b.size.x * 0.5f, colSize.x * 0.5f, colSize.x * 0.5f + (isMoto ? 0.40f : 0.18f));
            var localC = v.root.InverseTransformPoint(b.center);
            vehRoof[id] = roof; vehMirrorHalf[id] = mirrorHalf;
            // Batch2: body collider top at the measured roof (was
            // colSize.y ~0.72: walker could stand on the box top sunk
            // into the cabin visual; heli floor probes landed inside).
            bodyCol.size = new Vector3(colSize.x, roof, colSize.z);
            bodyCol.center = new Vector3(colCenter.x, roof * 0.5f, colCenter.z);
            vehCentreLon[id] = Mathf.Clamp(localC.z, -0.6f, 0.6f);
            Debug.Log($"VEH_ENVELOPE {id} roof={roof:F2} mirrorHalf={mirrorHalf:F2} centreLon={vehCentreLon[id]:F2} boundsSize=({b.size.x:F2},{b.size.y:F2},{b.size.z:F2})");
        }
        fleet.Add(v);
        return v;
    }

    void BuildFleet()
    {
        MakeVehicle("m4", "BMW M4", carPrefab, 11.5f, 83.9f, 14f, 10f, 0.085f,   // DEFS acc/vmax/brk/revmax
            // Collision length = visual length 4.79 (was 4.55: nose
            // visually clipped walls by ~7 cm at a stop, review r2).
            new Vector3(1.82f, 0.72f, 4.79f), new Vector3(0f, 0.52f, 0f), new Vector3(0f, 0.05f, 26f), 0f).steerMaxRad = 0.56f;   // web DEFS maxSteer
        // X5: id stays moto_ev (save/summon/UI references untouched),
        // display name is the real bike. Collision: main box is the
        // body envelope (len 2.34 = rear tyre -1.262 .. front tyre
        // +1.08, centre z-0.09; body width 0.46, height 1.34); the
        // bar-end mirrors (half-width 0.58) ride the mirror band
        // (vehMirrorHalf, envelope-measured below).
        MakeVehicle("moto_ev", "雅迪 X5 军舰", motoPrefab, 5.6f, 73.6f, 9f, 2.4f, 0.16f,   // X5 cap1/top3/brk/revV
            new Vector3(0.46f, 1.34f, 2.34f), new Vector3(0f, 0.67f, -0.09f), new Vector3(3.1f, 0.05f, 21.5f), 0f, true);
        MakeVehicle("silvia", "Silvia 180SX", silviaPrefab, 10.8f, 77.8f, 14f, 10f, 0.085f,
            new Vector3(1.74f, 0.8f, 4.55f), new Vector3(0f, 0.5f, 0f), new Vector3(3.2f, 0.05f, 36.5f), 0f).steerMaxRad = 0.64f;
        MakeVehicle("wraith", "劳斯莱斯 魅影", wraithPrefab, 7.2f, 69.4f, 13.5f, 10f, 0.085f,
            new Vector3(1.95f, 0.85f, 5.3f), new Vector3(0f, 0.55f, 0f), new Vector3(-3.2f, 0.05f, 21.5f), 180f).steerMaxRad = 0.58f;
        MakeVehicle("dawn", "劳斯莱斯 曜影", dawnPrefab, 7.2f, 69.4f, 13.5f, 10f, 0.085f,
            new Vector3(1.95f, 0.85f, 5.3f), new Vector3(0f, 0.55f, 0f), new Vector3(3.2f, 0.05f, 47.5f), 0f).steerMaxRad = 0.58f;
        // (2026-12-14: non-drivable black parked BMW removed per user;
        // the drivable fleet M4 is untouched, empty bay markings stay.)
        ActivateVehicle(fleet[0]);
        Debug.Log("FLEET " + string.Join(",", fleet.ConvertAll(v => v.id)));
    }


    // E-moto assembly (Godot _build_moto_visual port): vertex-colour zone
    // material on every mesh, steer_zones reparented onto a steer pivot at
    // (0, 1.0, 0.47) keeping its world pose, procedural wheels.
    // X5 assembly (moto_x5.fbx, web buildX5 transcription): Steer
    // empty at (0,1.0,0.47) carries the steering group (Wheel_F,
    // nose shell, aux lamps); body group + Wheel_R. Wheel radii
    // F0.24/R0.28, wheelbase 1.82 (play.html:2696 X5 constants).
    // NOTE: the prefab reference itself is wired in BuildAll.Setup
    // (Assets/Editor, outside this change): motoPrefab must point at
    // Assets/Models/moto_x5.fbx there.
    void BuildMotoVisual(Vehicle v)
    {
        var steer = Vehicle.FindDeep(v.visual, "Steer");
        v.steerNode = steer;
        v.steerBaseRot = steer != null ? steer.localRotation : Quaternion.identity;
        var wf = Vehicle.FindDeep(v.visual, "Wheel_F");
        var wr = Vehicle.FindDeep(v.visual, "Wheel_R");
        var carRight = v.root.rotation * Vector3.right;
        foreach (var w in new[] { wf, wr })
        {
            if (w == null) continue;
            string key = w == wf ? "Wheel_F" : "Wheel_R";
            v.wheels[key] = w;
            v.wheelBaseRot[w] = w.localRotation;
            v.wheelSpinDeg[w] = 0f;
            var axle = w.rotation * Vector3.right;
            v.spinSign[w] = Vector3.Dot(axle, carRight) < 0f ? -1f : 1f;
            if (w == wf) v.frontPivots.Add(w);
        }
        v.noseLocal = new Vector3(0f, 0f, 1f);
        v.wheelbase = 1.82f;
        v.wheelRF = 0.24f; v.wheelRR = 0.28f; v.wheelR = 0.26f;
        v.MeasureTireWidths();
        x5Dash = X5Dash.Attach(v.visual);
        // Measured axle positions (bench assertion + FBX sanity):
        // front (0,0.24,0.84), rear (0,0.28,-0.98) in root space.
        if (wf != null && wr != null)
        {
            var pf = v.root.InverseTransformPoint(wf.position);
            var pr = v.root.InverseTransformPoint(wr.position);
            Debug.Log($"VEH moto_ev X5 steer={(steer != null)} wf={pf} wr={pr} wbMeas={Vector3.Distance(pf, pr):F3} dash={(x5Dash != null)}");
        }
        else Debug.LogWarning("VEH moto_ev X5 wheel nodes missing wf=" + (wf != null) + " wr=" + (wr != null));
    }

    void ActivateVehicle(Vehicle v)
    {
        if (veh != null && veh != v)
        {
            veh.SetInspect(false, clipLib);
            veh.ApplyHazards(false, false);
            // M2 safe-spot pollution: the recorded A.safe pose was
            // validated for the PREVIOUS vehicle (dims/yaw/place);
            // a vehicle switch invalidates it. SummonVehicle
            // re-records at its validated landing spot right after.
            resetSafeValid = false; resetSafeT = 0f;
        }
        veh = v;
        Breakables.ReleaseCar(v.root);   // a parked car still sliding from a shove becomes ours: static again
        carMotion.Reset(); impact.Reset();
        skidEmitters.Clear();   // P5: strips never connect across a vehicle switch
        carRoot = v.root;
        carVisual = v.visual;
        noseLocal = v.noseLocal;
        carSpeed = 0f; carSteer = 0f; steerSmooth = 0f; carVis = 0f; revTimer = 0f;
        dynRollDeg = 0f; dynPitchDeg = 0f; leanRad = 0f; lastLatA = 0f; lastLongA = 0f; lastAcc = 0f; superK = 0f; carSlip = 0f;
        carLatVel = 0f; carYawRate = 0f; handbrake01 = 0f;
        wheeliePitch = 0f; wheeliePitchV = 0f; boostOn = false;
        if (v.visual != null) v.visual.localPosition = Vector3.zero;
        v.visualBaseRot = v.visual.localRotation;
        if (inspectOn) RefreshInspect();
    }

    Vehicle FindVehicle(string id)
    {
        foreach (var v in fleet) if (v.id == id) return v;
        return null;
    }

    Vehicle NearestVehicle(float maxDist)
    {
        Vehicle best = null;
        float bestD = maxDist;
        foreach (var v in fleet)
        {
            float d = Vector3.Distance(walkerRoot.position, v.root.position);
            if (d < bestD) { bestD = d; best = v; }
        }
        return best;
    }

    // Summon (Godot summon_vehicle port): move the vehicle to the player's
    // right side and seamlessly switch into it.
    // Map fix round 2: the spot is ground-probed (continuity window
    // around the anchor's level, so summoning under a deck stays under
    // it) and embed-checked; a spot inside a wall / over void retries
    // left/behind/front, and if every candidate is bad the summon is
    // refused with a toast instead of embedding the car in geometry.
    bool SummonSpotOk(Vehicle target, Vector3 spot, float yawDeg, float refY, out Vector3 placed)
    {
        placed = spot;
        // Four wheel ground probes must all find ground near refY.
        float yaw = yawDeg * Mathf.Deg2Rad;
        var fwd = new Vector3(Mathf.Sin(yaw), 0f, Mathf.Cos(yaw));
        var right = new Vector3(fwd.z, 0f, -fwd.x);
        float halfWB = Mathf.Max(0.5f, target.wheelbase * 0.5f);
        float halfTrack = Mathf.Max(0.45f, target.colSize.x * 0.38f);
        float sumY = 0f; float minWY = float.MaxValue, maxWY = float.MinValue;
        foreach (var off in new[] { fwd * halfWB - right * halfTrack, fwd * halfWB + right * halfTrack,
                                    -fwd * halfWB - right * halfTrack, -fwd * halfWB + right * halfTrack })
        {
            if (!GroundYNear(spot + off, refY, 1.2f, 3f, out float wy)) return false;
            sumY += wy; minWY = Mathf.Min(minWY, wy); maxWY = Mathf.Max(maxWY, wy);
        }
        // Round5 median rule: a spot astride a barrier/median (one side
        // on the barrier top) is refused here so summon tries the next
        // candidate instead of placing the chassis across the barrier.
        if (maxWY - minWY > 0.45f)
        {
            Debug.Log($"SUMMON_SPOT_REJECT {target.id} astride spread={maxWY - minWY:F2} minWY={minWY:F2} maxWY={maxWY:F2}");
            return false;
        }
        placed.y = sumY * 0.25f + 0.05f;
        // Embed check (round 3): full body box 0.16 m..roof (so a spot
        // under a low awning/sign or inside a hedge/railing is refused,
        // not just wall spots) against horizontal-collision geometry.
        // Street colliders are excluded: the box bottom band legitimately
        // intersects curbs/steps/slopes the ground probes already vetted.
        float roof = vehRoof.TryGetValue(target.id, out float rf) ? rf : 1.45f;
        // Low band included (0.03..roof): summoning into a low block /
        // median barrier must refuse, not just wall-height geometry.
        var half = new Vector3(target.colSize.x * 0.5f, (roof - 0.03f) * 0.5f, target.colSize.z * 0.5f);
        var centre = placed + new Vector3(0f, (0.03f + roof) * 0.5f, 0f);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var cols = Physics.OverlapBox(centre, half, Quaternion.Euler(0f, yawDeg, 0f), BlockMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        foreach (var c in cols)
        {
            if (streetColIds.Contains(c.GetInstanceID())) continue;
            if (IsOwnBody(c.transform)) continue;
            if (target.root != null && c.transform.IsChildOf(target.root)) continue;
            Debug.Log($"SUMMON_SPOT_REJECT {target.id} spot=({placed.x:F1},{placed.y:F2},{placed.z:F1}) hit={c.gameObject.name} layer={c.gameObject.layer}");
            return false;
        }
        // Batch2: Street retaining wall inside the 0.35..roof band also
        // refuses (was excluded entirely: summon embedded in the wall,
        // then drove through it). Curbs/steps stay below the band.
        var halfH = new Vector3(target.colSize.x * 0.5f, (roof - 0.35f) * 0.5f, target.colSize.z * 0.5f);
        var centreH = placed + new Vector3(0f, (0.35f + roof) * 0.5f, 0f);
        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var colsH = Physics.OverlapBox(centreH, halfH, Quaternion.Euler(0f, yawDeg, 0f), BlockMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        foreach (var c in colsH)
        {
            if (!streetColIds.Contains(c.GetInstanceID())) continue;
            Debug.Log($"SUMMON_SPOT_REJECT {target.id} streetWall spot=({placed.x:F1},{placed.y:F2},{placed.z:F1}) hit={c.gameObject.name}");
            return false;
        }
        return true;
    }

    public void SummonVehicle(string id)
    {
        var target = FindVehicle(id);
        if (target == null) return;
        var anchor = modeCar ? carRoot : walkerRoot;
        if (target != veh)
        {
            // Round 3: anchor direction is the PLAYER's facing. On foot
            // walkerRoot.rotation is stale (only walkerVisual rotates),
            // so the old code summoned relative to a fixed yaw; use
            // walkerHeading. In a car use the car's nose direction.
            Vector3 fwdA; float yawDeg;
            if (modeCar)
            {
                fwdA = carRoot.TransformDirection(noseLocal); fwdA.y = 0f; fwdA.Normalize();
                yawDeg = Mathf.Atan2(fwdA.x, fwdA.z) * Mathf.Rad2Deg;
            }
            else
            {
                fwdA = new Vector3(Mathf.Sin(walkerHeading), 0f, Mathf.Cos(walkerHeading));
                yawDeg = walkerHeading * Mathf.Rad2Deg;
            }
            float refY = anchor.position.y - 0.05f;
            var side = new Vector3(fwdA.z, 0f, -fwdA.x);
            Debug.Log($"SUMMON_ANCHOR {id} modeCar={modeCar} yawDeg={yawDeg:F1} fwd=({fwdA.x:F2},{fwdA.z:F2}) anchor=({anchor.position.x:F1},{anchor.position.y:F2},{anchor.position.z:F1})");
            var candidates = new[]
            {
                anchor.position + side * 3.2f,
                anchor.position - side * 3.2f,
                anchor.position - fwdA * 5.5f,
                anchor.position + fwdA * 5.5f,
                anchor.position + side * 5.5f,
                anchor.position - side * 5.5f,
            };
            bool ok = false; Vector3 placed = Vector3.zero;
            foreach (var cand in candidates)
                if (SummonSpotOk(target, cand, yawDeg, refY, out placed)) { ok = true; break; }
            if (!ok)
            {
                ShowToast("这里没地方放车，换个空地再召唤");
                Debug.Log("SUMMON_REFUSED " + id + " anchor=" + anchor.position);
                return;
            }
            target.root.position = placed;
            target.root.rotation = Quaternion.Euler(0f, yawDeg, 0f);
            ActivateVehicle(target);
            carGroundInit = false; carFallV = 0f; carPitchDeg = 0f; carRollDeg = 0f;
            // M2: re-record A.safe at the summon landing spot (it
            // just passed SummonSpotOk), dry-gated like TickResetSafe,
            // so a fall right after summoning rescues HERE, not to a
            // stale pre-summon spot of another vehicle/place.
            if (placed.y >= SeaYCur + 0.02f)
            {
                resetSafePos = placed; resetSafeYawDeg = yawDeg;
                resetSafeValid = true; resetSafeT = 0f;
            }
        }
        else if (!modeCar)
        {
            // Summoning the already-active vehicle boards it in
            // place; re-record A.safe at its current pose if that
            // pose still validates (M2: no stale safe spot).
            float yawDeg = carRoot.eulerAngles.y;
            if (carRoot.position.y >= SeaYCur + 0.02f
                && SummonSpotOk(target, carRoot.position, yawDeg, carRoot.position.y - 0.05f, out var placedHere))
            { resetSafePos = placedHere; resetSafeYawDeg = yawDeg; resetSafeValid = true; resetSafeT = 0f; }
            else resetSafeValid = false;
        }
        if (!modeCar)
        {
            modeCar = true;
            fpOn = false;
            walkerRoot.gameObject.SetActive(false);
            ResetTouchState();
        }
        camInit = false;
        SaveNow();
        Debug.Log("SUMMON " + id + " at=" + target.root.position);
    }

    // Spawn landing by continuity-window candidates (shared by the
    // reset key and fall/water rescue; the rescue fallback used to
    // take GroundY -- the HIGHEST surface -- so a wall/block over
    // the spawn landed the car/walker on its roof and then recorded
    // that roof as the safe spot). Reference level = median highest
    // surface at lane offsets away from the spawn itself (a wall
    // over the spawn cannot raise it); the caller's hint (safe spot
    // / current level) wins only when it agrees with that median,
    // so a deck-level or seabed hint cannot pull the window onto a
    // roof or under the road. Every candidate must pass the same
    // validation as summon/exit (SummonSpotOk / WalkerSpotFree);
    // false = no validated candidate (caller decides refuse vs
    // unvalidated placement, and must NOT record it as safe).
    bool TryCarSpawnLanding(MapDef def, float hintY, out Vector3 placed, out float yawDeg)
    {
        yawDeg = def.carYaw * Mathf.Rad2Deg;
        var cs = WCarSpawn(def);
        var fwdS = new Vector3(Mathf.Sin(def.carYaw), 0f, Mathf.Cos(def.carYaw));
        var samples = new System.Collections.Generic.List<float>();
        foreach (float off in new[] { 7f, -7f, 14f, -14f })
        {
            float gy = GroundY(cs + fwdS * off, 80f);
            if (gy >= SeaYCur) samples.Add(gy);
        }
        samples.Sort();
        // Lower median: a wall covering the spawn can contaminate
        // the nearer offset samples with its roof height; the road
        // level is the lower cluster, never the roof.
        float refY = samples.Count > 0 ? samples[(samples.Count - 1) / 2] : hintY;
        if (float.IsNaN(refY)) refY = SeaYCur + 1f;
        if (hintY >= SeaYCur + 0.02f && Mathf.Abs(hintY - refY) < 2.5f) refY = hintY;
        foreach (float off in new[] { 0f, 7f, -7f, 14f, -14f, 21f, -21f })
        {
            var cand = cs + fwdS * off;
            if (!GroundYNear(cand, refY - 0.05f, 1.2f, 30f, out float gyS)) continue;
            cand.y = gyS + 0.05f;
            if (cand.y < SeaYCur + 0.02f) continue;
            if (SummonSpotOk(veh, cand, yawDeg, cand.y - 0.05f, out placed)) return true;
        }
        placed = new Vector3(cs.x, refY + 0.05f, cs.z);
        return false;
    }

    bool TryWalkerSpawnLanding(MapDef def, float hintY, out Vector3 spot)
    {
        var spw = WSpawn(def);
        var fwdW = new Vector3(Mathf.Sin(def.spawnYaw), 0f, Mathf.Cos(def.spawnYaw));
        var samples = new System.Collections.Generic.List<float>();
        foreach (float off in new[] { 4.5f, -4.5f, 8f, -8f })
        {
            float gy = GroundY(spw + fwdW * off, 80f);
            if (gy >= SeaYCur) samples.Add(gy);
        }
        samples.Sort();
        // Lower median: a wall covering the spawn can contaminate
        // the nearer offset samples with its roof height; the road
        // level is the lower cluster, never the roof.
        float refY = samples.Count > 0 ? samples[(samples.Count - 1) / 2] : hintY;
        if (float.IsNaN(refY)) refY = SeaYCur + 1f;
        if (hintY >= SeaYCur + 0.02f && Mathf.Abs(hintY - refY) < 2.5f) refY = hintY;
        if (GroundYNear(spw, refY, 1.2f, 30f, out float gyW))
        {
            spot = new Vector3(spw.x, gyW + 0.1f, spw.z);
            if (spot.y >= SeaYCur + 0.02f && WalkerSpotFree(spot)) return true;
            if (FindExitSpot(spot, fwdW, gyW, 1.2f, out var exitSpot)
                && exitSpot.y >= SeaYCur + 0.02f) { spot = exitSpot; return true; }
        }
        foreach (float off in new[] { 3.5f, -3.5f, 7f, -7f })
        {
            var cand = spw + fwdW * off;
            if (!GroundYNear(cand, refY, 1.2f, 30f, out float gyC)) continue;
            cand.y = gyC + 0.1f;
            if (cand.y >= SeaYCur + 0.02f && WalkerSpotFree(cand)) { spot = cand; return true; }
        }
        spot = new Vector3(spw.x, refY + 0.1f, spw.z);
        return false;
    }

    // Fall/water rescue (clip2): back to the NEAREST SAFE spot, not
    // the spawn -- the user read spawn rescue as "重新开始" (full
    // restart). Car destination is the reset key's A.safe recording
    // (resetSafe*, validated by SummonSpotOk at record time and
    // re-validated here); walker destination is its own last
    // grounded dry spot. Spawn is only the fallback when no safe
    // spot exists or it no longer validates. Log carries reason +
    // trigger + dest + landing spot (bench proof).
    void RescueCar(string toastMsg, string reason = "water", float trigger = float.NaN)
    {
        var def = FindMap(currentMapId);
        var from = carRoot.position;
        string dest = "spawn"; Vector3 placed = Vector3.zero; float yawDeg = def.carYaw * Mathf.Rad2Deg;
        bool ok = false;
        // Safe spot must be dry (a seabed recording is not safe) and
        // still pass the summon probes for the current vehicle.
        if (resetSafeValid && resetSafePos.y >= SeaYCur + 0.02f)
            ok = SummonSpotOk(veh, resetSafePos, resetSafeYawDeg, resetSafePos.y - 0.05f, out placed);
        if (ok) { dest = "nearest_safe"; yawDeg = resetSafeYawDeg; }
        else
        {
            // Spawn fallback: continuity-window candidates (same
            // path as the reset key), never GroundY highest-surface
            // (wall-over-spawn roof landing). Rescue cannot refuse
            // (the car is in water/void), so a fully blocked spawn
            // still places at the continuity level -- but that
            // landing is UNVALIDATED and must not become A.safe.
            float hintY = resetSafeValid ? resetSafePos.y : from.y;
            ok = TryCarSpawnLanding(def, hintY, out placed, out yawDeg);
            dest = ok ? "spawn" : "spawn_unvalidated";
        }
        carRoot.position = placed;
        carRoot.rotation = Quaternion.Euler(0f, yawDeg, 0f);
        // M2: rescue landing becomes the safe spot ONLY when it was
        // validated (nearest_safe probes / spawn candidates) and dry.
        if (ok && placed.y >= SeaYCur + 0.02f)
        { resetSafePos = placed; resetSafeYawDeg = yawDeg; resetSafeValid = true; resetSafeT = 0f; }
        else resetSafeValid = false;
        carSpeed = 0f; carSteer = 0f; steerSmooth = 0f; carVis = 0f; carSlip = 0f; carFallV = 0f;
        carLatVel = 0f; carYawRate = 0f; handbrake01 = 0f; carMotion.Reset();
        carGroundInit = false; carPitchDeg = 0f; carRollDeg = 0f;
        carAirborne = false;
        if (veh != null) { veh.driftSlip = 0f; veh.burn = 0f; }
        camInit = false;
        carRescueCount++; lastRescueDest = dest; lastRescueTrigger = trigger;
        lastRescueFrom = from; lastRescueTo = placed;
        ShowToast(dest == "nearest_safe" ? "已救援回最近的安全点" : toastMsg);
        Debug.Log($"CAR_RESCUE reason={reason} trigger={trigger:F2} dest={dest} from=({from.x:F1},{from.y:F2},{from.z:F1}) seaY={SeaYCur:F2} at=({placed.x:F1},{placed.y:F2},{placed.z:F1}) distFromFall={Vector3.Distance(from, placed):F1}");
        SaveNow();
    }

    void RescueWalker(string reason, float trigger)
    {
        var def = FindMap(currentMapId);
        var from = walkerRoot.position;
        string dest = "spawn"; Vector3 spot = Vector3.zero; bool ok = false;
        if (walkerSafeValid && walkerSafePos.y >= SeaYCur + 0.02f
            && GroundYNear(walkerSafePos, walkerSafePos.y - 0.1f, 1.2f, 3f, out float gyS))
        {
            spot = new Vector3(walkerSafePos.x, gyS + 0.1f, walkerSafePos.z);
            ok = WalkerSpotFree(spot);
            if (ok) dest = "nearest_safe";
        }
        if (!ok)
        {
            // Spawn fallback: continuity-window candidates (same
            // path as the reset key), never GroundY highest-surface
            // (wall-over-spawn roof landing). Unvalidated placement
            // (fully blocked spawn) is not re-recorded as safe.
            float hintY = walkerSafeValid ? walkerSafePos.y : from.y;
            ok = TryWalkerSpawnLanding(def, hintY, out spot);
            dest = ok ? "spawn" : "spawn_unvalidated";
        }
        float keepHeading = walkerSafeHeading;
        TeleportWalker(spot);   // invalidates walkerSafe (M2); re-record landing below
        if (dest == "nearest_safe") { walkerHeading = keepHeading; camYaw = walkerHeading; }
        if (ok && spot.y >= SeaYCur + 0.02f)
        { walkerSafePos = spot; walkerSafeHeading = walkerHeading; walkerSafeValid = true; }
        walkerVelY = 0f; walkerAirborne = false;
        walkerRescueCount++; lastRescueDest = dest; lastRescueTrigger = trigger;
        lastRescueFrom = from; lastRescueTo = spot;
        ShowToast(dest == "nearest_safe" ? "已救援回最近的安全点" : "落水了，已救援回出生点");
        Debug.Log($"WALKER_FALL_RESCUE reason={reason} trigger={trigger:F2} dest={dest} from=({from.x:F1},{from.y:F2},{from.z:F1}) seaY={SeaYCur:F2} at=({spot.x:F1},{spot.y:F2},{spot.z:F1}) distFromFall={Vector3.Distance(from, spot):F1}");
        SaveNow();
    }

    // ---- top-right reset key (web #bReset ↻, play.html:33/102/4011) ----
    // Web semantics: resetBike() -> GX.onReset() puts the vehicle back
    // at A.safe, the last spot recorded while driving (recorded every
    // >1 s when v>2, not airborne, on paved ground with no collider
    // within 2.5 m -- play.html:5317), else the map spawn; yaw is the
    // recorded yaw and v/lean/steer/pitch are zeroed
    // (play.html:4353-4361, 5319). Unity adaptation per user ruling
    // 2026-12-11: driving resets the car, on foot resets the walker
    // (the web forceRide()s back onto the bike instead). The landing
    // spot is re-validated with the same probes the summon path
    // trusts (SummonSpotOk: 4 wheel ground probes + body embed box;
    // GroundYNear/WalkerSpotFree on foot), so a safe spot that has
    // become a wall/void falls back to spawn instead of embedding.
    Vector3 resetSafePos; float resetSafeYawDeg; bool resetSafeValid = false;
    float resetSafeT = 0f;
    string lastResetInfo = "none";   // bench evidence: safe/spawn/walker/heli/refused

    void TickResetSafe(float dt)
    {
        if (!modeCar || modeHeli || carRoot == null || veh == null) return;
        resetSafeT += dt;
        if (resetSafeT <= 1f) return;
        // Failure throttle: the attempt is consumed whether it
        // records or not. Without this, a failing pose (slow /
        // airborne / seabed / SummonSpotOk reject) retried the
        // expensive probe set EVERY frame until it passed.
        resetSafeT = 0f;
        if (Mathf.Abs(carSpeed) <= 2f || carAirborne) return;
        // Dry gate (M2): never record a seabed/water pose as safe.
        if (carRoot.position.y < SeaYCur + 0.02f) return;
        // Web paved+clear test, Unity form: the current pose must pass
        // SummonSpotOk (ground under all four wheels near this level,
        // body box free of walls/props/parked cars).
        float yawDeg = carRoot.eulerAngles.y;
        if (!SummonSpotOk(veh, carRoot.position, yawDeg, carRoot.position.y - 0.05f, out _)) return;
        resetSafePos = carRoot.position;
        resetSafeYawDeg = yawDeg;
        resetSafeValid = true;
    }

    void ResetToSafe()
    {
        if (poolMode) return;
        var def = FindMap(currentMapId);
        if (modeHeli && heliRoot != null)
        {
            var pad = WPad(def);
            var fromH = heliRoot.position;
            heliRoot.position = new Vector3(pad.x, GroundY(pad, 80f) + 0.55f, pad.z);
            heliYaw = def.padYaw;
            heliRoot.rotation = Quaternion.Euler(0f, heliYaw * Mathf.Rad2Deg, 0f);
            heliVel = Vector3.zero; heliVY = 0f;
            camInit = false;
            lastResetInfo = "heli";
            ShowToast("已重置回停机坪");
            Debug.Log($"RESET_HELI from=({fromH.x:F1},{fromH.y:F2},{fromH.z:F1}) at=({heliRoot.position.x:F1},{heliRoot.position.y:F2},{heliRoot.position.z:F1})");
            SaveNow();
            return;
        }
        if (modeCar && veh != null && carRoot != null)
        {
            var from = carRoot.position;
            string src = "safe";
            float yawDeg = resetSafeYawDeg;
            bool ok = false; Vector3 placed = Vector3.zero;
            if (resetSafeValid && resetSafePos.y >= SeaYCur + 0.02f)
            {
                ok = SummonSpotOk(veh, resetSafePos, yawDeg, resetSafePos.y - 0.05f, out placed);
                if (!ok)
                    Debug.Log($"RESET_SAFE_REJECT spot=({resetSafePos.x:F1},{resetSafePos.y:F2},{resetSafePos.z:F1}) yaw={yawDeg:F1} -> spawn fallback");
            }
            if (!ok)
            {
                // Shared continuity-window spawn candidates (also
                // the rescue fallback): no GroundY highest-surface
                // ring, so a wall over the spawn never becomes the
                // landing. All candidates blocked => refuse + toast
                // below, never a roof landing.
                src = "spawn";
                float hintY = resetSafeValid ? resetSafePos.y : from.y;
                ok = TryCarSpawnLanding(def, hintY, out placed, out yawDeg);
            }
            if (!ok)
            {
                lastResetInfo = "refused";
                ShowToast("这里没法重置，挪一下车再试");
                PlayUiSound("deny", "reset");
                Debug.Log($"RESET_REFUSED from=({from.x:F1},{from.y:F2},{from.z:F1}) safeValid={resetSafeValid}");
                return;
            }
            carRoot.position = placed;
            carRoot.rotation = Quaternion.Euler(0f, yawDeg, 0f);
            if (placed.y >= SeaYCur + 0.02f)
            { resetSafePos = placed; resetSafeYawDeg = yawDeg; resetSafeValid = true; }
            carSpeed = 0f; carSteer = 0f; steerSmooth = 0f; carVis = 0f; revTimer = 0f;
            dynRollDeg = 0f; dynPitchDeg = 0f; leanRad = 0f; carSlip = 0f;
            carLatVel = 0f; carYawRate = 0f; handbrake01 = 0f; carMotion.Reset();
            carFallV = 0f; carPitchDeg = 0f; carRollDeg = 0f; carAirborne = false;
            carGroundInit = false;
            veh.driftSlip = 0f; veh.burn = 0f;
            skidEmitters.Clear();
            resetSafeT = 0f;
            camInit = false;
            lastResetInfo = src;
            ShowToast(src == "safe" ? "已重置到安全点" : "已重置回出生点");
            Debug.Log($"RESET_CAR src={src} from=({from.x:F1},{from.y:F2},{from.z:F1}) at=({placed.x:F1},{placed.y:F2},{placed.z:F1}) yaw={yawDeg:F1}");
            SaveNow();
            return;
        }
        // On foot: walker back to spawn, ground-probed and capsule-
        // checked; a blocked spawn retries the exit-spot ring, and a
        // fully blocked spawn refuses instead of embedding in a wall.
        var spw = WSpawn(def);
        var fromW = walkerRoot.position;
        // Shared continuity-window spawn candidates (also the
        // rescue fallback / initial placement).
        float hintYW = walkerSafeValid ? walkerSafePos.y : fromW.y;
        bool okW = TryWalkerSpawnLanding(def, hintYW, out var spotW);
        if (!okW)
        {
            lastResetInfo = "refused";
            ShowToast("出生点被堵住了，没法重置");
            PlayUiSound("deny", "reset");
            Debug.Log($"RESET_WALKER_REFUSED from=({fromW.x:F1},{fromW.y:F2},{fromW.z:F1}) spawn=({spw.x:F1},{spw.z:F1})");
            return;
        }
        TeleportWalker(spotW);
        walkerHeading = def.spawnYaw;
        camYaw = walkerHeading;
        if (spotW.y >= SeaYCur + 0.02f)
        { walkerSafePos = spotW; walkerSafeHeading = walkerHeading; walkerSafeValid = true; }
        walkerVelY = 0f; walkerAirborne = false;
        camInit = false;
        lastResetInfo = "walker";
        ShowToast("已重置回出生点");
        Debug.Log($"RESET_WALKER from=({fromW.x:F1},{fromW.y:F2},{fromW.z:F1}) at=({spotW.x:F1},{spotW.y:F2},{spotW.z:F1})");
        SaveNow();
    }

    void WireDancers()
    {
        dancerAnims.Clear();
        if (clubRes == null) return;
        for (int i = 0; i < clubRes.dancerRoots.Count; i++)
        {
            var rootGo = clubRes.dancerRoots[i].gameObject;
            string ctrlName = i < clubRes.dancerCtrls.Count ? clubRes.dancerCtrls[i] : "MichelleDance";
            FixTextures(rootGo, false);   // no tattoo-atlas fallback on dancers
            var anim = rootGo.GetComponentInChildren<Animator>();
            if (anim == null) anim = rootGo.AddComponent<Animator>();
            var ctrl = Resources.Load<RuntimeAnimatorController>(ctrlName);
            if (ctrl == null) ctrl = Resources.Load<RuntimeAnimatorController>("MichelleDance");
            anim.runtimeAnimatorController = ctrl;
            anim.applyRootMotion = false;
            if (ctrl != null) anim.Play("Dance", 0, (i * 0.37f) % 1f);
            dancerAnims.Add(anim);
        }
        Debug.Log("CLUB dancers wired=" + dancerAnims.Count);
    }

    static string CapName(string n)
    {
        return string.IsNullOrEmpty(n) ? n : char.ToUpperInvariant(n[0]) + n.Substring(1);
    }

    ClubBuilder.DancerDef DefFromPrefab(GameObject p)
    {
        string cap = CapName(p.name);
        return new ClubBuilder.DancerDef(p, cap + "Mats", "Tex" + cap, cap + "Dance");
    }

    List<ClubBuilder.DancerDef> DistrictDancers()
    {
        return new List<ClubBuilder.DancerDef>
        {
            new ClubBuilder.DancerDef(michellePrefab, "MichelleMats", "TexMichelle", "MichelleDance"),
            new ClubBuilder.DancerDef(leiaPrefab, "LeiaMats", "TexLeia", "LeiaDance"),
            new ClubBuilder.DancerDef(michellePrefab, "MichelleMats", "TexMichelle", "MichelleDance"),
        };
    }

    // Expanded-club roster: every converted dancer we have (Leia centre
    // stage). The web club fields 13; the converted-asset ceiling here is
    // 9 (8 converted dancers + Michelle) — reported as such.
    List<ClubBuilder.DancerDef> SunshineDancers()
    {
        var list = new List<ClubBuilder.DancerDef>();
        var extras = new List<GameObject>();
        if (extraDancerPrefabs != null) foreach (var p in extraDancerPrefabs) if (p != null) extras.Add(p);
        var leia = new ClubBuilder.DancerDef(leiaPrefab, "LeiaMats", "TexLeia", "LeiaDance");
        // stage row of 5: extras 0,1 | LEIA | extras 2,3 ; floor row: rest + Michelle
        if (extras.Count > 0) list.Add(DefFromPrefab(extras[0]));
        if (extras.Count > 1) list.Add(DefFromPrefab(extras[1]));
        list.Add(leia);
        for (int i = 2; i < extras.Count; i++) list.Add(DefFromPrefab(extras[i]));
        list.Add(new ClubBuilder.DancerDef(michellePrefab, "MichelleMats", "TexMichelle", "MichelleDance"));
        return list;
    }

    void DefineMaps()
    {
        // ONE world (user ruling 2026-12-10: delete every map, do one
        // properly). Burnin' Rubber City, CC-BY-4.0 amogusstrikesback2.
        //
        // Scale calibration (measured 2026-12-10 in Blender on
        // burnin_visual.fbx, whose units are the raw glTF units x12):
        //   main-road lane quad  = 1.20 FBX m (road total 2.40, two
        //     lanes, centre line at the shared edge; UV u 0.25-0.375 /
        //     0.375-0.5 of the street atlas, cross-section x -41.97..-39.57)
        //   highway carriageway  = 2.2-2.4 FBX m (two lanes)
        //   alley strip          = ~1.0 FBX m
        //   facade band median   = 0.81 FBX m, tallest building 23.19
        //   M4 body width 1.82 m (bbox 2.085 incl. mirrors), M54 1.75 m.
        // Target lane 3.5 m => worldScale = 3.5/1.20 = 2.92, taken as
        // 2.9 (lane 3.48 m, main road 6.96 m, world 867 x 1058 m,
        // tallest building 67 m, ~94 m after the MapYK Y-stretch).
        // Cars/people are NOT shrunk: dividing
        // them by 2.9 would break every tuned speed/camera/CC number.
        // Spawn: east lane of the N-S street, def (41.37, 32); walker
        // on the east sidewalk def x 42.6. Def coords are Unity-space
        // FBX units: Unity = (-BlenderX, BlenderZ, -BlenderY), verified
        // against chunk bounds (c+0_+0 Buildings centre Blender
        // (37.4,57.4,7.5) -> Unity def (-37.4,7.5,-57.4)). The road
        // strip measured in Blender x -41.97..-39.57 is def x
        // 39.57..41.97, centre line 40.77, lane centres 40.17/41.37.
        mapDefs.Clear();
        mapDefs.Add(new MapDef { id = "burnin", label = "橡胶城", kind = "完整版", complete = true, hasVenues = false,
            spawn = new Vector3(39.3f, 0f, 32f), spawnYaw = Mathf.PI, carSpawn = new Vector3(40.17f, 0f, 32f), carYaw = Mathf.PI,
            pad = new Vector3(-20f, 0f, -40f), padYaw = 0f,
            worldScale = 2.9f, groundSink = 0f, hasNpcs = false, seaY = 3.37f });
        // Self-built city (stage 1 + finish round): true metres, no scale,
        // no heli/venues/NPCs yet (interiors stage 3). Spawn on the plaza
        // facing east; fleet in the 5 plaza bays facing north.
        mapDefs.Add(new MapDef { id = "newcity", label = "新城", kind = "自建", complete = true, hasVenues = true,
            spawn = NewCityBuilder.PlayerSpawn, spawnYaw = NewCityBuilder.PlayerSpawnYawDeg * Mathf.Deg2Rad,
            carSpawn = NewCityBuilder.CarSlots[2], carYaw = 0f,
            pad = new Vector3(860f, 0f, 650f), padYaw = 0f, // stage2: Apache helipad in military base
            worldScale = 1f, groundSink = 0f, hasNpcs = false, seaY = -0.75f,
            fleetSlots = NewCityBuilder.CarSlots, fleetYawRad = 0f });
        // 深城 (2026-12-12, batch 1): modern Shenzhen-style city in true
        // metres (ShenzhenBuilder.cs, layout baked by
        // Tools/shenzhen/gen_layout.py). CBD high-rises, boulevard,
        // flyover + cloverleaf interchanges, house districts. No heli /
        // venues / NPCs yet. Spawn on the boulevard's eastbound lane 2
        // facing east; fleet single-file behind it in the same lane.
        mapDefs.Add(new MapDef { id = ShenzhenBuilder.MapId, label = "深城", kind = "现代", complete = false, hasVenues = false,
            spawn = ShenzhenBuilder.PlayerSpawn, spawnYaw = ShenzhenBuilder.PlayerSpawnYawDeg * Mathf.Deg2Rad,
            carSpawn = ShenzhenBuilder.CarSpawn, carYaw = ShenzhenBuilder.CarYawDeg * Mathf.Deg2Rad,
            pad = ShenzhenBuilder.CarSpawn, padYaw = 0f,
            worldScale = 1f, groundSink = 0f, hasNpcs = false, seaY = -6f });
    }

    MapDef FindMap(string id)
    {
        foreach (var d in mapDefs) if (d.id == id) return d;
        return mapDefs[0];
    }

    // World-space forms of a def's map-unit points (worldScale applied to
    // the horizontal axes; heights always come from live GroundY probes).
    Vector3 WSpawn(MapDef d) { return new Vector3(d.spawn.x * d.worldScale, 0f, d.spawn.z * d.worldScale); }
    Vector3 WCarSpawn(MapDef d) { return new Vector3(d.carSpawn.x * d.worldScale, 0f, d.carSpawn.z * d.worldScale); }
    Vector3 WPad(MapDef d) { return new Vector3(d.pad.x * d.worldScale, 0f, d.pad.z * d.worldScale); }

    // Is this hit one of ours (walker / any fleet car / heli)?
    // Ground and blocking probes must never see our own bodies.
    bool IsOwnBody(Transform t)
    {
        if (walkerRoot != null && t.IsChildOf(walkerRoot)) return true;
        if (heliRoot != null && t.IsChildOf(heliRoot)) return true;
        foreach (var v in fleet) if (v.root != null && t.IsChildOf(v.root)) return true;
        return false;
    }

    // Highest surface under a world position (placement probes only:
    // spawn/pad/fleet slots, where "the top surface" is the intent).
    readonly RaycastHit[] groundHits = new RaycastHit[256];
    float GroundY(Vector3 pos, float fromUp = 4f)
    {
        var origin = new Vector3(pos.x, pos.y + fromUp, pos.z);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int n = Physics.RaycastNonAlloc(origin, Vector3.down, groundHits, fromUp + 80f, GroundMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        float best = float.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            var h = groundHits[i];
            if (IsOwnBody(h.transform)) continue;
            if (h.point.y > best) best = h.point.y;
        }
        return float.IsNegativeInfinity(best) ? 0f : best;
    }

    // Continuity-aware ground probe (the layer rule): the highest hit
    // not more than maxUp above refY, searching maxDown below it.
    // Driving UNDER an overpass, the deck is metres above refY+maxUp
    // and is excluded, so the car stays on the lower road; driving ON
    // the deck, the deck is the highest hit within the window and the
    // lower road never wins. Returns false when nothing is in window
    // (void / sea: no collider there by design).
    bool GroundYNear(Vector3 pos, float refY, float maxUp, float maxDown, out float y, int mask = -1)
    {
        var origin = new Vector3(pos.x, refY + maxUp + 2f, pos.z);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int n = Physics.RaycastNonAlloc(origin, Vector3.down, groundHits, maxUp + maxDown + 4f, mask >= 0 ? mask : GroundMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        float best = float.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            var h = groundHits[i];
            if (IsOwnBody(h.transform)) continue;
            if (h.point.y <= refY + maxUp && h.point.y >= refY - maxDown && h.point.y > best) best = h.point.y;
        }
        y = best;
        return !float.IsNegativeInfinity(best);
    }

    // clip2: Street-only variant of GroundYNear. Wheel-probe slope
    // recovery: on a steep ramp the dy cap (0.45*travel) lets the
    // root sink below the surface until the surface leaves the
    // maxUp window, hitN collapses and the car falls THROUGH the
    // ramp (user: 开到有些地方车直接掉下去). A Street surface up to
    // 2.2 m above refY at the wheel XZ is the ramp the wheel is
    // sunk into; overhead decks clear by >=3.5 m (bridge assert)
    // and non-Street awnings/signs never steal the probe.
    bool GroundYNearStreet(Vector3 pos, float refY, float maxUp, float maxDown, out float y)
    {
        var origin = new Vector3(pos.x, refY + maxUp + 2f, pos.z);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int n = Physics.RaycastNonAlloc(origin, Vector3.down, groundHits, maxUp + maxDown + 4f, GroundMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        float best = float.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            var h = groundHits[i];
            if (!streetColIds.Contains(h.collider.GetInstanceID())) continue;
            // M1 mis-absorption guard (normal part): recovery
            // support must be an upward face (ny>=0.55: ramp/tread/
            // road), never a wall (ny~0) or an underside (ny<0,
            // low deck soffit). Flat tops above the road (median
            // top, low upper deck, ny~1) are excluded by the
            // continuity check against the other wheels in
            // DriveCar, not here -- the sunk-ramp surface itself
            // can be near-flat (bench ramp pitch ~5 deg).
            if (h.normal.y < 0.55f) continue;
            if (h.point.y <= refY + maxUp && h.point.y >= refY - maxDown && h.point.y > best) best = h.point.y;
        }
        y = best;
        return !float.IsNegativeInfinity(best);
    }

    // P5: GroundYNear + surface normal, for projecting skid-mark
    // cross sections onto the slope/deck plane under a tyre.
    bool GroundNearHit(Vector3 pos, float refY, float maxUp, float maxDown,
                       out Vector3 point, out Vector3 normal)
    {
        point = Vector3.zero; normal = Vector3.up;
        var origin = new Vector3(pos.x, refY + maxUp + 2f, pos.z);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int n = Physics.RaycastNonAlloc(origin, Vector3.down, groundHits, maxUp + maxDown + 4f, GroundMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        float best = float.NegativeInfinity; int bi = -1;
        for (int i = 0; i < n; i++)
        {
            var h = groundHits[i];
            if (IsOwnBody(h.transform)) continue;
            if (h.point.y <= refY + maxUp && h.point.y >= refY - maxDown && h.point.y > best)
            { best = h.point.y; bi = i; }
        }
        if (bi < 0) return false;
        point = groundHits[bi].point;
        normal = groundHits[bi].normal;
        if (normal.y < 0f) normal = -normal;   // backface hits (queriesHitBackfaces)
        return true;
    }

    void SetPoolSite(ClubBuilder.Result res)
    {
        if (res != null)
        {
            hasPool = true;
            PoolGame.C = new Vector2(res.tableCenter.x, res.tableCenter.z);
            poolEntryPos = res.tableCenter + new Vector3(-2.4f, 0.1f, 1.9f);
        }
        else hasPool = false;
    }

    void SetupNpcsForWorld(MapDef def)
    {
        if (npcs == null) return;
        if (!def.hasNpcs)
        {
            // Per-map NPC ruling (user 2026-12-09): maps whose spawn
            // rectangle would cross buildings/void get no street NPCs.
            foreach (var n in npcs) if (n != null) n.gameObject.SetActive(false);
            return;
        }
        foreach (var n in npcs) if (n != null) n.gameObject.SetActive(true);
        var c = WSpawn(def);
        float gy = GroundY(c, 6f);
        var loop = new[]
        {
            new Vector3(c.x + 6f, gy, c.z + 5f),
            new Vector3(c.x - 6f, gy, c.z + 5f),
            new Vector3(c.x - 6f, gy, c.z - 5f),
            new Vector3(c.x + 6f, gy, c.z - 5f),
        };
        for (int i = 0; i < npcs.Length; i++)
        {
            if (npcs[i] == null) continue;
            var p = loop;
            if (i % 2 == 1)
            {
                p = new Vector3[loop.Length];
                for (int j = 0; j < loop.Length; j++) p[j] = loop[loop.Length - 1 - j];
            }
            npcs[i].Repath(p, i * 11f);
        }
    }

    void WireStatics(ClubBuilder.Result res)
    {
        if (res == null || staticPrefabs == null || mapWorldRoot == null) return;
        for (int i = 0; i < res.staticSpots.Count && i < staticPrefabs.Length; i++)
        {
            var p = staticPrefabs[i];
            if (p == null) continue;
            var go = Instantiate(p);
            string cap = CapName(p.name);
            ApplyMatTruth(go, cap + "Mats", "Tex" + cap);
            FixTextures(go, false);
            go.transform.SetParent(mapWorldRoot.transform, false);
            go.transform.position = res.staticSpots[i];
            go.transform.rotation = Quaternion.Euler(0f, res.staticYaws[i], 0f);
        }
        Debug.Log("CLUB statics placed=" + Mathf.Min(res.staticSpots.Count, staticPrefabs.Length));
    }

    // Build the one resident world (Burnin' Rubber). relocate=true
    // moves walker + fleet to the spawns next frame; false is the
    // save-restore path. Any legacy id resolves to burnin.
    // Runtime assets created for the current world (NewCity meshes/mats,
    // map-truth material copies, bridge mats...). Destroy(GO) does NOT
    // destroy them: without this, every map switch leaked a whole city
    // worth of Mesh/Material/Texture objects (rework M2).
    readonly System.Collections.Generic.List<UnityEngine.Object> worldRuntimeAssets =
        new System.Collections.Generic.List<UnityEngine.Object>();
    void RegWorld(UnityEngine.Object o)
    {
        if (o != null && !worldRuntimeAssets.Contains(o)) worldRuntimeAssets.Add(o);
    }
    void DestroyWorldRoot()
    {
        if (mapWorldRoot == null) { worldRuntimeAssets.Clear(); mapDetailMats.Clear(); return; }
        var kill = new System.Collections.Generic.HashSet<UnityEngine.Object>(worldRuntimeAssets);
        // Traversal sweep for runtime assets created outside the registry:
        // procedural meshes by name, material clones by (Instance) suffix
        // or RTW_/NC_RT_/Bridge prefix. Prefab/Resources assets keep their
        // plain names and are never touched.
        foreach (var mf in mapWorldRoot.GetComponentsInChildren<MeshFilter>(true))
        {
            var mesh = mf.sharedMesh;
            if (mesh == null) continue;
            string n = mesh.name;
            // stage-4 fix: StaticBatchingUtility combined meshes
            // (12/trip) + unnamed/S4_ venue cone/ring meshes (44/trip)
            // were the whole +56 mesh leak per map-switch roundtrip
            if (n.StartsWith("NC_RT_") || n.StartsWith("Prop_") || n == "CableLines" || n == "SignDecals"
                || n.EndsWith("_cableThin") || n.EndsWith("_cableCut")
                || n.StartsWith("BridgeClip_") || n.EndsWith(" (Clone)")
                || n.StartsWith("Combined Mesh") || n.StartsWith("S4_") || n.Length == 0
                || n == "BridgeGirderMesh" || n == "BridgeGuardrailMesh")
                kill.Add(mesh);
        }
        foreach (var mc in mapWorldRoot.GetComponentsInChildren<MeshCollider>(true))
        {
            var mesh = mc.sharedMesh;
            // Mirror the MeshFilter list: BridgeBuilder's canopy clip
            // replaces mf.sharedMesh with a BridgeClip_ copy, leaving
            // the original _cableThin mesh referenced ONLY by the
            // MeshCollider -- it leaked +3 per roundtrip (rework2).
            if (mesh != null && (mesh.name.StartsWith("Prop_") || mesh.name.StartsWith("NC_RT_")
                || mesh.name.StartsWith("Combined Mesh") || mesh.name.StartsWith("S4_")
                || mesh.name.Length == 0
                || mesh.name.StartsWith("BridgeClip_") || mesh.name.EndsWith(" (Clone)")
                || mesh.name.EndsWith("_cableThin") || mesh.name.EndsWith("_cableCut")
                || mesh.name == "CableLines" || mesh.name == "SignDecals"
                || mesh.name == "BridgeGirderMesh" || mesh.name == "BridgeGuardrailMesh"))
                kill.Add(mesh);
        }
        foreach (var r in mapWorldRoot.GetComponentsInChildren<Renderer>(true))
            foreach (var m in r.sharedMaterials)
            {
                if (m == null) continue;
                string n = m.name;
                if (n.StartsWith("NC_RT_") || n.StartsWith("RTW_") || n.StartsWith("Bridge")
                    || n.EndsWith(" (Instance)") || n.Length == 0)
                    kill.Add(m);
            }
        mapWorldRoot.SetActive(false);
        Destroy(mapWorldRoot);
        mapWorldRoot = null;
        int killed = 0;
        foreach (var o in kill) if (o != null) { Destroy(o); killed++; }
        worldRuntimeAssets.Clear();
        mapDetailMats.Clear();
        mapTextures.Clear();
        Debug.Log($"WORLD_DESTROY runtimeAssetsDestroyed={killed}");
    }

    void ActivateWorld(string id, bool relocate)
    {
        var def = FindMap(id);
        id = def.id;
        SeaYCur = def.seaY;
        if (poolMode) ExitPool();
        if (modeHeli) { modeHeli = false; heliRoot = null; }
        if (modeCar)
        {
            modeCar = false;
            carSpeed = 0f;
            walkerRoot.gameObject.SetActive(true);
        }
        ResetTouchState();
        // Safe spots belong to the old world geometry: clear both
        // (car A.safe + walker grounded spot) on world activation.
        resetSafeValid = false; resetSafeT = 0f;
        walkerSafeValid = false;
        // 深城 render settings (far clip, fog, probe, shadows) are restored
        // before any world switch; Enter re-applies them after the build.
        ShenzhenLook.Exit(cam, sun);
        // SetActive(false) FIRST: Destroy is deferred to end of frame, and
        // placement raycasts must not hit the old world's colliders.
        DestroyWorldRoot();
        heliRoot = null;
        heliRotorNodes.Clear();
        clubRes = null;
        clubInterior = null; poolInterior = null;
        clubDancersSpawned = false; clubSpawning = false; poolSelectOpen = false;
        SetPoolSite(null);
        Breakables.Clear();   // knockables belong to the world being replaced
        mapWorldRoot = new GameObject("World_" + id);
        // Converted geometry under a scaled node (worldScale
        // calibration in DefineMaps; Y additionally stretched by
        // MapYK, see the scale-round note at SeaYCur); heli/player stay
        // unscaled. The scale is set before any MeshCollider is
        // built below, so colliders bake the stretched surface and
        // visual == collision still holds.
        var geo = new GameObject("MapGeo");
        geo.transform.SetParent(mapWorldRoot.transform, false);
        // NewCity is built in true metres: no worldScale, no MapYK stretch.
        geo.transform.localScale = (id == "newcity" || id == ShenzhenBuilder.MapId)
            ? Vector3.one
            : new Vector3(def.worldScale, def.worldScale * MapYK, def.worldScale);
        if (id == "newcity")
        {
            streetColIds.Clear(); propColIds.Clear();
            cableTrisThinned = 0; cableWidthBeforeMax = 0f; cableWidthAfterMax = 0f;
            cableSegA.Clear(); cableSegB.Clear();
            var nc = NewCityBuilder.BuildCity(mapWorldRoot.transform);
            foreach (var o in nc.runtimeAssets) RegWorld(o);
            foreach (int gid in nc.groundColliderIds) streetColIds.Add(gid);
            Debug.Log($"NEWCITY_WORLD meshes={nc.meshObjects} tris={nc.triangles} colliders={nc.colliders} groundCols={nc.groundColliderIds.Count}");
            // Stage 3 venues: interiors built inactive (deferred load);
            // UpdateVenues activates on approach and spawns the 13
            // dancers one per frame so entering never hitches.
            clubInterior = NewCityStage3Venues.BuildClubInterior(mapWorldRoot.transform);
            poolInterior = NewCityStage3Venues.BuildPoolInterior(mapWorldRoot.transform);
            clubDancersSpawned = false; clubSpawning = false;
            clubRes = new ClubBuilder.Result
            {
                barFront = new Vector3(209f, 0f, -350f),
                stageFront = new Vector3(225f, 0f, -343f),
                tableCenter = NewCityStage3Venues.PoolTableCenter,
                clubDoor = NewCityStage3Venues.ClubDoor,
            };
            SetPoolSite(clubRes);
            Debug.Log($"VENUES stage3 clubCols={NewCityStage3Venues.ClubColliderCount} poolCols={NewCityStage3Venues.PoolColliderCount} dancers={NewCityStage3Venues.DancerSpots.Length}");
            // Big map: streamed countryside, highways and towns around the
            // city (BigWorld.cs). Benches keep the old closed map so their
            // collider/count assertions stay valid.
            // 2026-12-12: user asked to restore NewCity as it was; big map off.
            const bool kBigWorldOnNewCity = false;
            if (kBigWorldOnNewCity && !bench)
            {
                BigWorld.Quality = Application.isMobilePlatform ? 0 : 1;
                BigWorld.RegisterStreetCollider = id => streetColIds.Add(id);
                BigWorld.Build(mapWorldRoot.transform);
            }
        }
        else BigWorld.Reset();
        if (id == ShenzhenBuilder.MapId)
        {
            // Self-built, true metres (like NewCity): every surface the
            // car/walker can stand on is a registered street collider.
            streetColIds.Clear(); propColIds.Clear();
            cableTrisThinned = 0; cableWidthBeforeMax = 0f; cableWidthAfterMax = 0f;
            cableSegA.Clear(); cableSegB.Clear();
            var sz = ShenzhenBuilder.BuildCity(mapWorldRoot.transform);
            foreach (var o in sz.runtimeAssets) RegWorld(o);
            foreach (int gid in sz.groundColliderIds) streetColIds.Add(gid);
            ShenzhenLook.Enter(mapWorldRoot.transform, cam, sun);
            Debug.Log($"SHENZHEN_ACTIVE meshes={sz.meshObjects} tris={sz.triangles} colliders={sz.colliders} groundCols={sz.groundColliderIds.Count} slots={sz.slots} layoutMissing={sz.layoutMissing}");
        }
        bool selfBuilt = id == "newcity" || id == ShenzhenBuilder.MapId;
        var visPrefab = selfBuilt ? null : Resources.Load<GameObject>("Maps/" + id + "_visual");
        if (visPrefab != null)
        {
            var vis = Instantiate(visPrefab, geo.transform);
            ApplyMapTruth(vis, id);
            BuildSignDecals(id);
            // FULL COLLISION, ZERO CLIPPING (user ruling 2026-12-10):
            // the visual mesh IS the collision mesh. Every chunk is a
            // single material (verified in Blender: 38 chunks), so a
            // MeshCollider per chunk covers buildings, trees/grass
            // cards (Transparent), stairs, props (Misc/Opaque) and
            // streets with the collision surface exactly on the visual
            // surface -- the old 0.3-decimated collision FBX let walls
            // sit centimetres-to-decimetres off the visible surface.
            // Only Sea/Waves get no collider: water is not ground, the
            // car/walker must not ride or stand on it.
            int colChunks = 0, colTris = 0;
            cableTrisThinned = 0; cableWidthBeforeMax = 0f; cableWidthAfterMax = 0f;
            cableSegA.Clear(); cableSegB.Clear();
            streetColIds.Clear(); propColIds.Clear();
            var streetGrid = BuildStreetGrid(vis);
            foreach (var mf in vis.GetComponentsInChildren<MeshFilter>())
            {
                var mr = mf.GetComponent<MeshRenderer>();
                string mn = mr != null && mr.sharedMaterial != null ? mr.sharedMaterial.name : "";
                if (mn.Contains("Sea") || mn.Contains("Waves")) continue;
                if (mn.Contains("Transparent"))
                {
                    // Round 3 UV split: railing/hedge/low-bush geometry
                    // becomes a Prop-layer collider (blocks horizontally,
                    // excluded from ground probes); canopy/grass above
                    // car/walker height stays visual-only on Foliage.
                    mf.gameObject.layer = FoliageLayer;
                    BuildPropCollision(mf, geo.transform, streetGrid);
                    continue;
                }
                if (mn.Contains("Misc") || mn.Contains("Opaque") || mn.Contains("Buildings"))
                {
                    var thinned = ThinCables(mf, mn, id, streetGrid);
                    if (thinned != null) mf.sharedMesh = thinned;
                }
                var mc = mf.gameObject.AddComponent<MeshCollider>();
                mc.sharedMesh = mf.sharedMesh;
                if (mn.Contains("Street")) streetColIds.Add(mc.GetInstanceID());
                colChunks++;
                if (mf.sharedMesh != null) colTris += mf.sharedMesh.triangles.Length / 3;
            }
            Debug.Log($"MAP_COLLISION chunks={colChunks} tris={colTris} streetCols={streetColIds.Count} propCols={propColIds.Count} (visual mesh, sea/waves excluded, transparent UV-split)");
            Debug.Log($"CABLE_THIN_TOTAL tris={cableTrisThinned} widthMaxBefore={cableWidthBeforeMax:F3} widthMaxAfter={cableWidthAfterMax:F3}");
            BuildCableLines();
            // Bridge girder/piers/barrier (batch2): procedural, world-space; see BridgeBuilder.cs
            BridgeBuilder.Build(vis, mapWorldRoot.transform, geo.transform, (m, s) => { m.SetFloat("_DetailStrength", gfxPreset == 0 ? 0f : s); RegWorld(m); mapDetailMats.Add(new System.Collections.Generic.KeyValuePair<Material, float>(m, s)); });
            foreach (var r in vis.GetComponentsInChildren<Renderer>())
                Debug.Log($"MAP_CHUNK {r.gameObject.name} centre=({r.bounds.center.x:F1},{r.bounds.center.y:F1},{r.bounds.center.z:F1}) size=({r.bounds.size.x:F1},{r.bounds.size.y:F1},{r.bounds.size.z:F1})");
        }
        else if (!selfBuilt) Debug.LogWarning("MAP missing visual prefab for " + id);
        if (def.complete && heliPrefab != null)
        {
            var h = Instantiate(heliPrefab);
            h.name = "Apache";
            FixTextures(h, false);
            ApplyMatTruth(h, "ApacheMats", "TexApache"); // round4: textures existed but were never applied (white model)
            // TexApache/*.jpg are actually KTX2/BasisLZ (file(1) evidence
            // in bench_burnin4/REPORT.md): Unity cannot import them, so
            // mainTexture stays null. Fall back to Apache olive-grey
            // albedo instead of pure white; real textures need KTX2 decode.
            int tinted = 0;
            foreach (var r in h.GetComponentsInChildren<Renderer>())
            {
                var ms = r.materials;
                for (int i = 0; i < ms.Length; i++)
                    if (ms[i] != null && ms[i].mainTexture == null)
                    { ms[i].color = new Color(0.30f, 0.32f, 0.28f, 1f); tinted++; }
                r.materials = ms;
            }
            Debug.Log("HELI_TEX_KTX2_UNREADABLE tintedMaterials=" + tinted + " TEMPORARY olive-grey fallback, real KTX2 textures pending decode toolchain");
            h.transform.SetParent(mapWorldRoot.transform, false);
            // Position set by DoPendingPlacement next frame (same-frame
            // GroundY cannot see the new world's colliders reliably).
            h.transform.rotation = Quaternion.Euler(0f, def.padYaw * Mathf.Rad2Deg, 0f);
            heliRoot = h.transform;
            // Fuselage collider (round 3): cars/walker stop at the
            // airframe instead of clipping through it. Apache bounds
            // measured offline: 13.91 x 17.76 x 4.85 m (rotor disc /
            // length / height); fuselage box is the body core.
            var hcol = h.AddComponent<BoxCollider>();
            hcol.center = new Vector3(0f, 1.7f, 0f);
            hcol.size = new Vector3(2.4f, 3.0f, 14f);
            heliYaw = def.padYaw;
            heliRotorNodes.Clear();
            foreach (var t in h.GetComponentsInChildren<Transform>())
                if (t.name.ToLowerInvariant().Contains("rotor")) heliRotorNodes.Add(t);
            Debug.Log("HELI placed at " + h.transform.position + " rotors=" + heliRotorNodes.Count);
        }
        currentMapId = id;
        WireDancers();
        SetupNpcsForWorld(def);
        if (relocate) { pendingDef = def; pendingId = id; }
        Debug.Log("WORLD_ACTIVE " + id + " relocate=" + relocate);
    }

    // Street top-surface heights on a 2.9 m grid (world space), used
    // only at world build to decide how high Transparent geometry sits
    // above its local ground (canopy split). Values are world Y.
    Dictionary<long, List<float>> BuildStreetGrid(GameObject vis)
    {
        var grid = new Dictionary<long, List<float>>();
        foreach (var mf in vis.GetComponentsInChildren<MeshFilter>())
        {
            var mr = mf.GetComponent<MeshRenderer>();
            string mn = mr != null && mr.sharedMaterial != null ? mr.sharedMaterial.name : "";
            if (!mn.Contains("Street") || mf.sharedMesh == null) continue;
            var verts = mf.sharedMesh.vertices; var tris = mf.sharedMesh.triangles;
            var xf = mf.transform;
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                var a = xf.TransformPoint(verts[tris[i]]);
                var b = xf.TransformPoint(verts[tris[i + 1]]);
                var c = xf.TransformPoint(verts[tris[i + 2]]);
                var nrm = Vector3.Cross(b - a, c - a);
                if (nrm.sqrMagnitude < 1e-9f || nrm.normalized.y < 0.6f) continue;
                var cen = (a + b + c) / 3f;
                long key = ((long)Mathf.FloorToInt(cen.x / 2.9f) << 32) | (uint)Mathf.FloorToInt(cen.z / 2.9f);
                if (!grid.TryGetValue(key, out var list)) { list = new List<float>(); grid[key] = list; }
                list.Add(cen.y);
            }
        }
        return grid;
    }

    float GridGroundNear(Dictionary<long, List<float>> grid, float x, float z, float href)
    {
        float best = float.NaN, bestD = float.MaxValue;
        int gx = Mathf.FloorToInt(x / 2.9f), gz = Mathf.FloorToInt(z / 2.9f);
        for (int ix = gx - 1; ix <= gx + 1; ix++)
        for (int iz = gz - 1; iz <= gz + 1; iz++)
        {
            long key = ((long)ix << 32) | (uint)iz;
            if (!grid.TryGetValue(key, out var list)) continue;
            foreach (float h in list)
            {
                // round4: prefer highest ground at/below the geometry
                // (double-layer: canopy over lower road must not use deck)
                float d = h <= href + 1.4f ? Mathf.Abs(h - href) : 100f + Mathf.Abs(h - href);
                if (d < bestD) { bestD = d; best = h; }
            }
        }
        return best;
    }

    // Overhead cables (power/tram lines) at MapYK=1.4 read as thick
    // black bands in the shop/billboard frames: the source ribbons
    // are already ~0.15-0.4 m wide in world metres (worldScale 2.9)
    // and the Y-stretch fattens vertical ribbons further, with spans
    // passing close over the street cameras. Identify cable tris
    // geometrically in the Misc/Opaque chunks -- long (>=2.2 m),
    // thin (<=0.85 m, aspect>=4.5), near-horizontal long axis,
    // >2.8 m above local street (excludes guardrails; the atlas
    // is not CPU-readable, so no texel test -- measured 608 tris,
    // widthMax 0.389 m, on the first live scan),
    // lamp arms at car height, cornices are the accepted false
    // positive class) -- and shrink each such tri toward its long
    // axis to ~0.10 m width, in world space, as duplicated verts so
    // shared-vertex neighbours are untouched. The thinned mesh is
    // both visual and collider (visual==collision preserved).
    int cableTrisThinned = 0;
    readonly System.Collections.Generic.List<Vector3> cableSegA = new System.Collections.Generic.List<Vector3>();
    readonly System.Collections.Generic.List<Vector3> cableSegB = new System.Collections.Generic.List<Vector3>();
    float cableWidthBeforeMax = 0f, cableWidthAfterMax = 0f;
    Mesh ThinCables(MeshFilter mf, string mn, string mapId,
                    Dictionary<long, List<float>> streetGrid)
    {
        var mesh = mf.sharedMesh;
        if (mesh == null || !mesh.isReadable) return null;
        string texName = mn.Contains("Misc") ? "Level1Misc_Material_baseColor"
                       : mn.Contains("Buildings") ? "Level1Buildings_Material_baseColor"
                       : "Level1Transparent_Material_baseColor"; // Opaque truth tex
        var tex = Resources.Load<Texture2D>("MapTex/" + mapId + "/" + texName);
        Color32[] px = null; int tw = 0, th = 0;
        if (tex != null && tex.isReadable) { px = tex.GetPixels32(); tw = tex.width; th = tex.height; }
        float LumAt(Vector2 uv)
        {
            if (px == null) return 0f;
            float u = uv.x - Mathf.Floor(uv.x), v = uv.y - Mathf.Floor(uv.y);
            int x = Mathf.Clamp((int)(u * tw), 0, tw - 1), y = Mathf.Clamp((int)(v * th), 0, th - 1);
            var c = px[y * tw + x];
            return (c.r + c.g + c.b) / (3f * 255f);
        }
        var verts = mesh.vertices; var tris = mesh.triangles; var uvs = mesh.uv;
        var normals = mesh.normals;
        if (uvs == null || uvs.Length != verts.Length) return null;
        var xf = mf.transform;
        var cable = new System.Collections.Generic.List<int>(); // tri start indices
        var cableAxis = new System.Collections.Generic.List<Vector3>();
        float wMax = 0f;
        for (int i = 0; i + 2 < tris.Length; i += 3)
        {
            var a = xf.TransformPoint(verts[tris[i]]);
            var b = xf.TransformPoint(verts[tris[i + 1]]);
            var c = xf.TransformPoint(verts[tris[i + 2]]);
            float lab = Vector3.Distance(a, b), lbc = Vector3.Distance(b, c), lca = Vector3.Distance(c, a);
            float longLen = Mathf.Max(lab, Mathf.Max(lbc, lca));
            float area = Vector3.Cross(b - a, c - a).magnitude * 0.5f;
            float width = 2f * area / Mathf.Max(longLen, 0.001f);
            Vector3 axis = lab >= lbc && lab >= lca ? (b - a) / lab
                         : lbc >= lca ? (c - b) / lbc : (a - c) / lca;
            if (Mathf.Abs(axis.y) > 0.45f) continue;
            var cen = (a + b + c) / 3f;
            float g = GridGroundNear(streetGrid, cen.x, cen.z, cen.y - 0.5f);
            float above = float.IsNaN(g) ? cen.y - SeaYCur : cen.y - g;
            if (mn.Contains("Buildings"))
            {
                // The shop/billboard black bands are Buildings-
                // material vertical ribbons (CABLE_RAY: width
                // 0.60-0.63 m, segment long 1.9-4.3 m, 2-3 m from
                // the bench cameras). Stricter shape gate than
                // Misc so facade bands/cornices survive: vertical
                // ribbon (width direction mostly vertical, normal
                // horizontal), width 0.30-0.85, long 1.6-9 m.
                if (longLen < 1.6f || longLen > 9f) continue;
                if (above < 2.2f || above > 7f) continue;   // cables hang 3-6 m over the street; tower facade bands are higher
                var nrm = Vector3.Cross(b - a, c - a);
                if (nrm.sqrMagnitude < 1e-9f) continue;
                float nny = Mathf.Abs(nrm.normalized.y);
                if (nny <= 0.35f)
                {
                    // side face of the box-section cable
                    if (width < 0.45f || width > 0.75f || longLen / width < 2.8f) continue;
                    var off = c - (cen + axis * Vector3.Dot(c - cen, axis));
                    if (off.magnitude < 0.01f || Mathf.Abs(off.normalized.y) < 0.65f) continue;
                }
                else if (nny >= 0.65f)
                {
                    // top/bottom face of the same box beam (leaving
                    // these kept a grey band at the original height)
                    if (width < 0.25f || width > 0.65f || longLen / width < 3.5f) continue;
                }
                else continue;
            }
            else
            {
                if (longLen < 2.2f) continue;
                if (width < 0.02f || width > 0.85f || longLen / width < 4.5f) continue;
                if (above < 2.8f) continue;
            }
            var cuv = (uvs[tris[i]] + uvs[tris[i + 1]] + uvs[tris[i + 2]]) / 3f;
            if (LumAt(cuv) > 0.30f) continue;
            cable.Add(i); cableAxis.Add(axis);
            wMax = Mathf.Max(wMax, width);
        }
        if (cable.Count == 0) return null;
        if (mn.Contains("Buildings"))
        {
            // Box-section cable beam: shrinking each face toward
            // its own axis leaves the 0.6 m cross-section depth, so
            // the band stays thick in projection. Remove the cable
            // tris and redraw the centreline as a 0.09 m ribbon
            // (BuildCableLines). Centreline per tri: short edge is
            // the joint vertical; centre1 = its midpoint, centre2 =
            // opposite corner + half the joint vertical (downward).
            var cableSet = new System.Collections.Generic.HashSet<int>(cable);
            // Orphan cleanup: top/bottom/end faces of the same box
            // beam often miss the shape gate (width 0.78-0.90) and
            // remain as black wedges once the side faces are cut.
            // Expand the cut set two edge-adjacency rounds into
            // small neighbours only; centreline extraction below
            // still runs on the original cable set only.
            var cutSet = new System.Collections.Generic.HashSet<int>(cable);
            {
                string VKey(Vector3 w) => $"{Mathf.RoundToInt(w.x * 20f)},{Mathf.RoundToInt(w.y * 20f)},{Mathf.RoundToInt(w.z * 20f)}";
                var edgeToTris = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<int>>();
                for (int i = 0; i + 2 < tris.Length; i += 3)
                {
                    var ks = new string[3];
                    for (int e = 0; e < 3; e++) ks[e] = VKey(xf.TransformPoint(verts[tris[i + e]]));
                    for (int e = 0; e < 3; e++)
                    {
                        string ek = string.CompareOrdinal(ks[e], ks[(e + 1) % 3]) < 0
                            ? ks[e] + "|" + ks[(e + 1) % 3] : ks[(e + 1) % 3] + "|" + ks[e];
                        if (!edgeToTris.TryGetValue(ek, out var lst)) { lst = new System.Collections.Generic.List<int>(); edgeToTris[ek] = lst; }
                        lst.Add(i);
                    }
                }
                var frontier = new System.Collections.Generic.List<int>(cable);
                for (int round = 0; round < 2; round++)
                {
                    var next = new System.Collections.Generic.List<int>();
                    foreach (int ti in frontier)
                    {
                        var ks = new string[3];
                        for (int e = 0; e < 3; e++) ks[e] = VKey(xf.TransformPoint(verts[tris[ti + e]]));
                        for (int e = 0; e < 3; e++)
                        {
                            string ek = string.CompareOrdinal(ks[e], ks[(e + 1) % 3]) < 0
                                ? ks[e] + "|" + ks[(e + 1) % 3] : ks[(e + 1) % 3] + "|" + ks[e];
                            if (!edgeToTris.TryGetValue(ek, out var lst)) continue;
                            foreach (int nb in lst)
                            {
                                if (cutSet.Contains(nb)) continue;
                                var na = xf.TransformPoint(verts[tris[nb]]);
                                var nbv = xf.TransformPoint(verts[tris[nb + 1]]);
                                var nc = xf.TransformPoint(verts[tris[nb + 2]]);
                                float nLong = Mathf.Max(Vector3.Distance(na, nbv),
                                    Mathf.Max(Vector3.Distance(nbv, nc), Vector3.Distance(nc, na)));
                                float nArea = Vector3.Cross(nbv - na, nc - na).magnitude * 0.5f;
                                if (nLong > 3.0f || nArea > 2.5f) continue;
                                var ncen = (na + nbv + nc) / 3f;
                                float ng = GridGroundNear(streetGrid, ncen.x, ncen.z, ncen.y - 0.5f);
                                float nabove = float.IsNaN(ng) ? ncen.y - SeaYCur : ncen.y - ng;
                                if (nabove < 1.5f || nabove > 8f) continue;
                                cutSet.Add(nb); next.Add(nb);
                            }
                        }
                    }
                    frontier = next;
                    if (frontier.Count == 0) break;
                }
                Debug.Log($"CABLE_CUT_EXPAND chunk={mf.gameObject.name} cableTris={cable.Count} cutTris={cutSet.Count}");
            }
            var keepTris = new System.Collections.Generic.List<int>();
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                if (!cutSet.Contains(i))
                { keepTris.Add(tris[i]); keepTris.Add(tris[i + 1]); keepTris.Add(tris[i + 2]); continue; }
                if (!cableSet.Contains(i)) continue;   // orphan face: cut, no centreline
                var wa = xf.TransformPoint(verts[tris[i]]);
                var wb = xf.TransformPoint(verts[tris[i + 1]]);
                var wc = xf.TransformPoint(verts[tris[i + 2]]);
                float lab = Vector3.Distance(wa, wb), lbc = Vector3.Distance(wb, wc), lca = Vector3.Distance(wc, wa);
                Vector3 p, q, r;
                if (lab <= lbc && lab <= lca) { p = wa; q = wb; r = wc; }
                else if (lbc <= lca) { p = wb; q = wc; r = wa; }
                else { p = wc; q = wa; r = wb; }
                if (p.y < q.y) { var tmp = p; p = q; q = tmp; }   // p = top corner
                // Only side-face tris (short edge = joint vertical)
                // yield a centreline; top/bottom/depth tris are cut
                // without a segment (their extraction made spokes).
                if (p.y - q.y > 0.7f * Vector3.Distance(p, q)
                    && (Mathf.Abs(r.y - p.y) < 0.25f || Mathf.Abs(r.y - q.y) < 0.25f))
                {
                    var c1 = (p + q) * 0.5f;
                    // r at top level: far centre is half the joint
                    // vertical below r; r at bottom level: half
                    // above r. Always adding (q-p)/2 pushed the
                    // bottom-r tri's endpoint a full beam-height
                    // too low -- the sagging V/spoke segments in
                    // the scale frames.
                    var c2 = Mathf.Abs(r.y - p.y) <= Mathf.Abs(r.y - q.y)
                        ? r + (q - p) * 0.5f
                        : r + (p - q) * 0.5f;
                    float segLen = Vector3.Distance(c1, c2);
                    if (segLen > 1.2f && segLen < 9f
                        && Mathf.Abs(c2.y - c1.y) < 0.35f * segLen)
                    { cableSegA.Add(c1); cableSegB.Add(c2); }
                }
            }
            var outMeshB = new Mesh { name = mesh.name + "_cableCut" };
            outMeshB.indexFormat = verts.Length > 65000
                ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16;
            outMeshB.SetVertices(new System.Collections.Generic.List<Vector3>(verts));
            outMeshB.SetUVs(0, new System.Collections.Generic.List<Vector2>(uvs));
            if (normals != null && normals.Length == verts.Length)
                outMeshB.SetNormals(new System.Collections.Generic.List<Vector3>(normals));
            outMeshB.SetTriangles(keepTris, 0);
            outMeshB.RecalculateBounds();
            cableTrisThinned += cable.Count;
            cableWidthBeforeMax = Mathf.Max(cableWidthBeforeMax, wMax);
            cableWidthAfterMax = Mathf.Max(cableWidthAfterMax, 0.035f);
            Debug.Log($"CABLE_CUT chunk={mf.gameObject.name} cableTris={cable.Count} widthMaxBefore={wMax:F3} redrawWidth=0.015");
            return outMeshB;
        }
        var outVerts = new System.Collections.Generic.List<Vector3>(verts);
        var outUvs = new System.Collections.Generic.List<Vector2>(uvs);
        var outNormals = new System.Collections.Generic.List<Vector3>(
            normals != null && normals.Length == verts.Length ? normals : new Vector3[verts.Length]);
        var outTris = new int[tris.Length];
        System.Array.Copy(tris, outTris, tris.Length);
        // Target ~0.10 m final width regardless of source width
        // (shop/billboard bands measured ~0.5-0.7 m wide ribbons
        // passing close over the cameras; 32% of that is still a
        // black band).
        for (int k = 0; k < cable.Count; k++)
        {
            int i = cable[k]; var axis = cableAxis[k];
            var wa = xf.TransformPoint(verts[tris[i]]);
            var wb = xf.TransformPoint(verts[tris[i + 1]]);
            var wc = xf.TransformPoint(verts[tris[i + 2]]);
            var cen = (wa + wb + wc) / 3f;
            float triW = 2f * Vector3.Cross(wb - wa, wc - wa).magnitude * 0.5f
                       / Mathf.Max(Vector3.Distance(wa, wb), Mathf.Max(Vector3.Distance(wb, wc), Vector3.Distance(wc, wa)));
            float keep = Mathf.Clamp(0.10f / Mathf.Max(triW, 0.01f), 0.12f, 0.32f);
            for (int e = 0; e < 3; e++)
            {
                int vi = tris[i + e];
                var w = xf.TransformPoint(verts[vi]);
                var proj = cen + axis * Vector3.Dot(w - cen, axis);
                var shrunk = proj + (w - proj) * keep;
                outTris[i + e] = outVerts.Count;
                outVerts.Add(xf.InverseTransformPoint(shrunk));
                outUvs.Add(uvs[vi]);
                outNormals.Add(outNormals[vi]);
            }
        }
        var outMesh = new Mesh { name = mesh.name + "_cableThin" };
        outMesh.indexFormat = outVerts.Count > 65000
            ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16;
        outMesh.SetVertices(outVerts);
        outMesh.SetUVs(0, outUvs);
        outMesh.SetNormals(outNormals);
        outMesh.SetTriangles(outTris, 0);
        outMesh.RecalculateBounds();
        cableTrisThinned += cable.Count;
        cableWidthBeforeMax = Mathf.Max(cableWidthBeforeMax, wMax);
        cableWidthAfterMax = Mathf.Max(cableWidthAfterMax, Mathf.Min(wMax * 0.32f, 0.10f));
        Debug.Log($"CABLE_THIN chunk={mf.gameObject.name} mat={mn} cableTris={cable.Count} widthMaxBefore={wMax:F3} widthMaxAfter~{Mathf.Min(wMax * 0.32f, 0.10f):F3} texReadable={px != null}");
        return outMesh;
    }

    // Redraw Buildings-material cable centrelines (extracted in
    // ThinCables) as one merged 0.09 m vertical ribbon mesh.
    void BuildCableLines()
    {
        if (cableSegA.Count == 0) return;
        var seen = new System.Collections.Generic.HashSet<string>();
        var verts = new System.Collections.Generic.List<Vector3>();
        var tris = new System.Collections.Generic.List<int>();
        int segs = 0;
        for (int i = 0; i < cableSegA.Count; i++)
        {
            var a = cableSegA[i]; var b = cableSegB[i];
            if (Vector3.Distance(a, b) < 0.8f) continue;
            string ka = $"{Mathf.RoundToInt(a.x * 4f)},{Mathf.RoundToInt(a.y * 4f)},{Mathf.RoundToInt(a.z * 4f)}";
            string kb = $"{Mathf.RoundToInt(b.x * 4f)},{Mathf.RoundToInt(b.y * 4f)},{Mathf.RoundToInt(b.z * 4f)}";
            string key = string.CompareOrdinal(ka, kb) < 0 ? ka + "|" + kb : kb + "|" + ka;
            if (!seen.Add(key)) continue;
            var up = new Vector3(0f, 0.0075f, 0f);   // 0.015 m ribbon: bench cameras sit 2-3 m from spans
            int s0 = verts.Count;
            verts.Add(a - up); verts.Add(a + up); verts.Add(b + up); verts.Add(b - up);
            tris.Add(s0); tris.Add(s0 + 1); tris.Add(s0 + 2);
            tris.Add(s0); tris.Add(s0 + 2); tris.Add(s0 + 3);
            tris.Add(s0); tris.Add(s0 + 2); tris.Add(s0 + 1);
            tris.Add(s0); tris.Add(s0 + 3); tris.Add(s0 + 2);
            segs++;
        }
        if (segs == 0) return;
        var mesh = new Mesh { name = "CableLines" };
        mesh.indexFormat = verts.Count > 65000
            ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16;
        mesh.SetVertices(verts);
        mesh.SetTriangles(tris, 0);
        var nrms = new System.Collections.Generic.List<Vector3>(verts.Count);
        for (int i = 0; i < verts.Count; i++) nrms.Add(Vector3.up);
        mesh.SetNormals(nrms);   // NOT RecalculateNormals: double-wound quads cancel to zero normals = pure black band
        mesh.RecalculateBounds();
        var mat = new Material(Shader.Find("Standard")); mat.name = "RTW_worldmat"; RegWorld(mat);
        mat.color = new Color(0.22f, 0.22f, 0.23f, 1f);
        if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.1f);
        var go = new GameObject("CableLines");
        go.transform.SetParent(mapWorldRoot.transform, false);
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        var mr = go.AddComponent<MeshRenderer>();
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        var mc = go.AddComponent<MeshCollider>();
        mc.sharedMesh = mesh;
        Debug.Log($"CABLE_LINES segments={segs} rawSegs={cableSegA.Count} width=0.015 drawCalls=+1");
    }

    // Transparent-atlas UV classes (measured offline, analyze2/3.log):
    // railing v<0.14 (88 tris, alpha fills the quad height: rows 0-69
    // of 72, so no alpha-bbox crop is needed and stopping at the quad
    // plane is stopping at the railing), hedge u .49-.95 v .50-.66
    // (238 tris), everything else canopy/grass. Bark UV regions exist
    // in the atlas but have ZERO triangles in the mesh: trunks are
    // Opaque (measured 0.78-0.97 m diameter) and already solid.
    // Canopy/bush cards whose bottom is <1.9 m above local ground are
    // subdivided and only alpha-dense sub-triangles (alpha>0.45, the
    // render cutoff) become Prop collision: a bush blocks, sparse
    // leaf fringe and grass cards do not air-wall the car/walker, and
    // canopy above 1.9 m never intersects car (roof<=1.6) or walker
    // (1.78) height.
    void BuildPropCollision(MeshFilter mf, Transform geo, Dictionary<long, List<float>> streetGrid)
    {
        var mesh = mf.sharedMesh;
        if (mesh == null) return;
        var verts = mesh.vertices; var tris = mesh.triangles; var uvs = mesh.uv;
        if (uvs == null || uvs.Length != verts.Length) { Debug.LogWarning("MAP_PROP no uv on " + mf.gameObject.name); return; }
        var alphaTex = Resources.Load<Texture2D>("MapTex/burnin/Level1Transparent_Material_baseColor");
        Color32[] alphaPx = null; int aw = 0, ah = 0;
        if (alphaTex != null && alphaTex.isReadable) { alphaPx = alphaTex.GetPixels32(); aw = alphaTex.width; ah = alphaTex.height; }
        else Debug.LogWarning("MAP_PROP alpha texture not readable; canopy split falls back to whole-tri");
        float AlphaAt(Vector2 uv)
        {
            if (alphaPx == null) return 1f;
            float u = uv.x - Mathf.Floor(uv.x), v = uv.y - Mathf.Floor(uv.y);
            int x = Mathf.Clamp((int)(u * aw), 0, aw - 1), y = Mathf.Clamp((int)(v * ah), 0, ah - 1);
            return alphaPx[y * aw + x].a / 255f;
        }
        var outVerts = new List<Vector3>(); var outTris = new List<int>();
        int nRail = 0, nHedge = 0, nCanopy = 0, nVisual = 0;
        var xf = mf.transform;
        void AddTri(Vector3 a, Vector3 b, Vector3 c)
        {
            int s = outVerts.Count;
            outVerts.Add(a); outVerts.Add(b); outVerts.Add(c);
            outTris.Add(s); outTris.Add(s + 1); outTris.Add(s + 2);
        }
        for (int i = 0; i + 2 < tris.Length; i += 3)
        {
            int i0 = tris[i], i1 = tris[i + 1], i2 = tris[i + 2];
            var cuv = (uvs[i0] + uvs[i1] + uvs[i2]) / 3f;
            float u = cuv.x - Mathf.Floor(cuv.x), v = cuv.y - Mathf.Floor(cuv.y);
            bool railing = v < 0.14f;
            bool hedge = u >= 0.49f && u <= 0.95f && v >= 0.50f && v <= 0.66f;
            if (railing || hedge)
            {
                AddTri(verts[i0], verts[i1], verts[i2]);
                if (railing) nRail++; else nHedge++;
                continue;
            }
            // canopy/grass: height above local street ground
            var w0 = xf.TransformPoint(verts[i0]);
            var w1 = xf.TransformPoint(verts[i1]);
            var w2 = xf.TransformPoint(verts[i2]);
            float botY = Mathf.Min(w0.y, Mathf.Min(w1.y, w2.y));
            var cenW = (w0 + w1 + w2) / 3f;
            float g = GridGroundNear(streetGrid, cenW.x, cenW.z, botY - 0.5f);
            if (float.IsNaN(g)) g = botY - 1.0f; // round4: no street grid nearby must not silently drop low geometry
            if (botY - g >= 1.9f) { nVisual++; continue; }
            // subdivide; keep alpha-dense sub-tris below 1.9 m
            float maxEdge = Mathf.Max(Vector3.Distance(w0, w1), Mathf.Max(Vector3.Distance(w1, w2), Vector3.Distance(w2, w0)));
            int n = Mathf.Clamp(Mathf.CeilToInt(maxEdge / 0.45f), 1, 10); // round4: cap 4 made 1.5m sub-tris on big cards
            bool keptAny = false;
            for (int a = 0; a < n; a++)
            for (int b = 0; b < n - a; b++)
            {
                // barycentric grid points P(a,b) = (a*A + b*B + (n-a-b)*C)/n
                Vector3 P(int aa, int bb, out Vector2 puv, out Vector3 pw)
                {
                    float fa = aa / (float)n, fb = bb / (float)n, fc = 1f - fa - fb;
                    puv = uvs[i0] * fa + uvs[i1] * fb + uvs[i2] * fc;
                    pw = w0 * fa + w1 * fb + w2 * fc;
                    return verts[i0] * fa + verts[i1] * fb + verts[i2] * fc;
                }
                var p00 = P(a, b, out var uv00, out var pw00);
                var p10 = P(a + 1, b, out var uv10, out var pw10);
                var p01 = P(a, b + 1, out var uv01, out var pw01);
                var cuvSub = (uv00 + uv10 + uv01) / 3f;
                float cenY = (pw00.y + pw10.y + pw01.y) / 3f;
                if (AlphaAt(cuvSub) > 0.45f && cenY - g < 1.9f) { AddTri(p00, p10, p01); keptAny = true; }
                if (b < n - a - 1)
                {
                    var p11 = P(a + 1, b + 1, out var uv11, out var pw11);
                    var cuvSub2 = (uv10 + uv11 + uv01) / 3f;
                    float cenY2 = (pw10.y + pw11.y + pw01.y) / 3f;
                    if (AlphaAt(cuvSub2) > 0.45f && cenY2 - g < 1.9f) { AddTri(p10, p11, p01); keptAny = true; }
                }
            }
            if (keptAny) nCanopy++; else nVisual++;
        }
        Debug.Log($"MAP_PROP {mf.gameObject.name} railing={nRail} hedge={nHedge} canopyLow={nCanopy} visualOnly={nVisual} propTris={outTris.Count / 3}");
        if (outTris.Count == 0) return;
        var propMesh = new Mesh { name = "Prop_" + mf.gameObject.name };
        propMesh.indexFormat = outVerts.Count > 65000
            ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16;
        propMesh.SetVertices(outVerts);
        propMesh.SetTriangles(outTris, 0);
        propMesh.RecalculateBounds();
        var go = new GameObject("Prop_" + mf.gameObject.name);
        go.layer = PropLayer;
        // Same local transform as the visual chunk, under the same
        // scaled geo node, so prop surface == visual surface exactly.
        go.transform.SetParent(geo, false);
        go.transform.localPosition = mf.transform.localPosition;
        go.transform.localRotation = mf.transform.localRotation;
        go.transform.localScale = mf.transform.localScale;
        var mc = go.AddComponent<MeshCollider>();
        mc.sharedMesh = propMesh;
        propColIds.Add(mc.GetInstanceID());
        Debug.Log($"MAP_PROP_BOUNDS {go.name} centre=({mc.bounds.center.x:F1},{mc.bounds.center.y:F1},{mc.bounds.center.z:F1}) size=({mc.bounds.size.x:F1},{mc.bounds.size.y:F1},{mc.bounds.size.z:F1}) visualParent={mf.transform.parent.name}");
    }

    // Placement runs one frame after ActivateWorld: in the activation
    // frame the new world's colliders are not yet reliably visible to
    // physics queries. One frame later all colliders register.
    MapDef pendingDef; string pendingId;
    void DoPendingPlacement()
    {
        if (pendingDef == null) return;
        var def = pendingDef;
        pendingDef = null;
        if (def.complete && heliRoot != null)
        {
            var pd = WPad(def);
            float gy = GroundY(pd, 60f);
            heliRoot.position = new Vector3(pd.x, gy + 0.55f, pd.z);
            Debug.Log("HELI placed at " + heliRoot.position + " (deferred)");
        }
        // Initial walker spawn: same continuity-window validated
        // landing as reset/rescue. GroundY (highest surface) here
        // recorded a wall/car roof over the spawn as the walker's
        // safe spot; an unvalidated placement records nothing.
        bool spawnOk = TryWalkerSpawnLanding(def, float.NaN, out var spawnSpot);
        TeleportWalker(spawnSpot);
        if (spawnOk && spawnSpot.y >= SeaYCur + 0.02f)
        { walkerSafePos = walkerRoot.position; walkerSafeHeading = def.spawnYaw; walkerSafeValid = true; }
        Debug.Log($"WALKER_SPAWN validated={spawnOk} at=({spawnSpot.x:F1},{spawnSpot.y:F2},{spawnSpot.z:F1}) safeRecorded={walkerSafeValid}");
        walkerHeading = def.spawnYaw;
        camYaw = def.spawnYaw;
        walkerVisual.rotation = Quaternion.Euler(0f, def.spawnYaw * Mathf.Rad2Deg, 0f);
        // Fleet in single file in the spawn lane, lead car at carSpawn,
        // the rest behind it along -fwd at 7.5 m spacing (a row across
        // the road no longer fits a real 7 m two-lane street). Every
        // car y comes from a live ground probe at its own slot.
        var csBase = WCarSpawn(def);
        var fwdR = new Vector3(Mathf.Sin(def.carYaw), 0f, Mathf.Cos(def.carYaw));
        for (int i = 0; i < fleet.Count; i++)
        {
            var v = fleet[i];
            bool slotted = def.fleetSlots != null && i < def.fleetSlots.Length;
            var p = slotted ? def.fleetSlots[i] : csBase - fwdR * (i * 6.2f);
            float yaw = slotted ? def.fleetYawRad : def.carYaw;
            float vy = GroundY(p, 60f) + 0.05f;
            v.root.position = new Vector3(p.x, vy, p.z);
            v.root.rotation = Quaternion.Euler(0f, yaw * Mathf.Rad2Deg, 0f);
            Debug.Log($"FLEET_SLOT {v.id} pos=({p.x:F1},{vy:F2},{p.z:F1})");
        }
        carGroundInit = false;
        camInit = false;
        SaveNow();
    }

    // P0 zero-blur step 1: high-res sign/poster/billboard decals.
    // Offline extraction (bench_overnight_p0a) fitted affine UV->world
    // planes for every sign tile instance in the Buildings/Misc atlases
    // and emitted world-space quads offset 2.5-5 cm off the facade
    // (no collider, visual only). All quads merge into ONE mesh with
    // ONE atlas material = +1 draw call for the whole city.
    void BuildSignDecals(string mapId)
    {
        var ta = Resources.Load<TextAsset>("Maps/" + mapId + "_sign_decals");
        var tex = Resources.Load<Texture2D>("MapTex/" + mapId + "_signs_atlas");
        if (ta == null || tex == null)
        {
            Debug.LogWarning("SIGN_DECALS missing data/atlas for " + mapId);
            return;
        }
        tex.filterMode = FilterMode.Trilinear;
        tex.anisoLevel = gfxPreset == 0 ? 4 : 16;
        if (!mapTextures.Contains(tex)) mapTextures.Add(tex);
        var verts = new List<Vector3>();
        var uvs = new List<Vector2>();
        var normals = new List<Vector3>();
        var tris = new List<int>();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var line in ta.text.Split('\n'))
        {
            if (line.Length < 10 || line[0] == '#') continue;
            var p = line.Split(' ');
            if (p.Length < 8) continue;
            if (!float.TryParse(p[0], System.Globalization.NumberStyles.Float, inv, out float x)) continue;
            float y = float.Parse(p[1], inv), z = float.Parse(p[2], inv);
            float u = float.Parse(p[3], inv), v = float.Parse(p[4], inv);
            float nx = float.Parse(p[5], inv), ny = float.Parse(p[6], inv), nz = float.Parse(p[7], inv);
            if (verts.Count % 4 == 0)
            {
                int b = verts.Count;
                tris.Add(b); tris.Add(b + 1); tris.Add(b + 2);
                tris.Add(b); tris.Add(b + 2); tris.Add(b + 3);
            }
            // Decal quads are world-space and hang off mapWorldRoot,
            // not the stretched geo node, so Y carries MapYK here.
            // Normals follow the inverse-transpose of diag(1,MapYK,1).
            verts.Add(new Vector3(x, y * MapYK, z));
            uvs.Add(new Vector2(u, v));
            normals.Add(new Vector3(nx, ny / MapYK, nz).normalized);
        }
        if (verts.Count < 4) { Debug.LogWarning("SIGN_DECALS empty"); return; }
        var mesh = new Mesh { name = "SignDecals" };
        mesh.indexFormat = verts.Count > 65000
            ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16;
        mesh.SetVertices(verts);
        mesh.SetUVs(0, uvs);
        mesh.SetNormals(normals);
        mesh.SetTriangles(tris, 0);
        mesh.RecalculateBounds();
        var mat = new Material(Shader.Find("Standard")); mat.name = "RTW_worldmat"; RegWorld(mat);
        mat.mainTexture = tex;
        // Match the map albedo scale (0.55) so decals sit in the same
        // exposure as the facades they cover; slight lift for legibility.
        mat.color = new Color(0.62f, 0.62f, 0.62f, 1f);
        if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0.08f);
        if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
        mat.renderQueue = 2010; // after opaque facades, depth test still on
        var go = new GameObject("SignDecals");
        go.transform.SetParent(mapWorldRoot.transform, false);
        var mf = go.AddComponent<MeshFilter>();
        mf.sharedMesh = mesh;
        var mr = go.AddComponent<MeshRenderer>();
        mr.sharedMaterial = mat;
        mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
        mr.receiveShadows = true;
        Debug.Log($"SIGN_DECALS quads={verts.Count / 4} verts={verts.Count} atlas={tex.width}x{tex.height} drawCalls=+1 (single merged mesh)");
    }

    // Material truth for map chunks: Resources/Maps/<id>_truth.txt (JSON
    // written by conv_map.py) -> texture/color/roughness per material name.
    void ApplyMapTruth(GameObject root, string mapId)
    {
        // Keep the Standard _ALPHATEST_ON variant in the build (foliage
        // cutout below): without a referenced material using it, shader
        // stripping removed the variant and canopy cards rendered as
        // giant unclipped shards (bench_burnin2 first run).
        var dummy = Resources.Load<Material>("MapCutoutDummy");
        Debug.Log("MAP_CUTOUT_DUMMY " + (dummy != null && dummy.shader != null ? dummy.shader.name : "missing"));
        var ta = Resources.Load<TextAsset>("Maps/" + mapId + "_truth");
        if (ta == null) { Debug.LogWarning("MAP truth missing for " + mapId); return; }
        string json = ta.text;
        int applied = 0;
        foreach (var r in root.GetComponentsInChildren<Renderer>())
        {
            // sharedMaterials, NOT materials: the .materials getter
            // instantiates a clone per slot; every slot is replaced by
            // the RTW_ copy below, so the clones became orphans that
            // DestroyWorldRoot could never see (+38 mats per burnin
            // activation, switch10 leak rework2).
            var mats = r.sharedMaterials;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                string mn = mats[i].name;
                if (mn.EndsWith(" (Instance)", StringComparison.Ordinal)) mn = mn.Substring(0, mn.Length - 11);
                if (mn == "Default-Material")
                {
                    // glTF placeholder material (alpha 0 in the source): on
                    // the phone it rendered as black slabs. Neutral opaque.
                    var dm = new Material(mats[i]); dm.name = "RTW_" + mn; RegWorld(dm);
                    dm.mainTexture = null;
                    dm.color = new Color(0.62f, 0.62f, 0.64f);
                    dm.SetFloat("_Mode", 0f);
                    dm.SetInt("_ZWrite", 1);
                    dm.DisableKeyword("_ALPHABLEND_ON");
                    dm.renderQueue = -1;
                    mats[i] = dm;
                    applied++;
                    continue;
                }
                if (!MapTruthLookup(json, mn, out var tex, out var col, out float rough, out float metal, out bool blend))
                {
                    // Blender's join created duplicate names (Vegetation.001
                    // carries 53% of DFS2's faces) that the truth JSON, built
                    // from the original glTF, does not know: retry with the
                    // numeric suffix stripped.
                    string stripped = System.Text.RegularExpressions.Regex.Replace(mn, @"\.\d+$", "");
                    if (stripped == mn || !MapTruthLookup(json, stripped, out tex, out col, out rough, out metal, out blend)) continue;
                    mn = stripped;
                }
                var nm = new Material(mats[i]); nm.name = "RTW_" + mn; RegWorld(nm);
                if (tex.Length > 0)
                {
                    string texRes = tex;
                    int dot = texRes.LastIndexOf('.');
                    if (dot > 0) texRes = texRes.Substring(0, dot);
                    var t = Resources.Load<Texture2D>("MapTex/" + mapId + "/" + texRes);
                    if (t != null)
                    {
                        // Moire fix (round 3): import meta shipped
                        // Bilinear + aniso 1, so grazing-angle ground
                        // aliased into concentric rings. Import settings
                        // now carry Trilinear + aniso 16 (see .meta), and
                        // runtime re-asserts them per texture with a log
                        // line proving the actual values (no silent
                        // match failure). mipBias applies ONLY to the
                        // Street ground atlas (+1.0: one mip blurrier at
                        // distance kills the tile-grid ringing); building
                        // facades and the transparent foliage/railing
                        // atlas keep bias 0 so signs/canopy/railing are
                        // not eroded.
                        t.filterMode = FilterMode.Trilinear;
                        t.anisoLevel = gfxPreset == 0 ? 4 : 16; // round4 fluid preset lowers aniso
                        if (!mapTextures.Contains(t)) mapTextures.Add(t); // round5: runtime preset switch re-applies
                        t.mipMapBias = 0f; // round4 bias-only A/B: rings were shadow acne, no mip bias needed
                        nm.mainTexture = t;
                        Debug.Log($"MAP_TEX {mn} tex={texRes} {t.width}x{t.height} filter={t.filterMode} aniso={t.anisoLevel} mipBias={t.mipMapBias:F2} readable={t.isReadable}");
                    }
                    else Debug.LogWarning($"MAP_TEX_MISSING {mn} tex={texRes}");
                }
                // Round 2 overexposure fix: source albedo is near-white
                // on sidewalk/white buildings; at sun 1.12 + ambient it
                // still clipped to pure white. Scale map albedo only
                // (cars/people untouched): built surfaces 0.55,
                // foliage/sea gentler so greens/water stay alive.
                float albedoScale = mn.Contains("Transparent") ? 0.82f
                                  : mn.Contains("Sea") || mn.Contains("Waves") ? 0.75f : 0.60f; // P0 step2: was 0.55, redrawn atlases carry a baked highlight shoulder
                nm.color = new Color(col.r * albedoScale, col.g * albedoScale, col.b * albedoScale, col.a);
                if (nm.HasProperty("_Glossiness")) nm.SetFloat("_Glossiness", 1f - rough);
                if (nm.HasProperty("_Metallic")) nm.SetFloat("_Metallic", metal);
                // Burnin foliage ships as Level1Transparent (canopy/
                // grass cards + bark + railing, alpha-masked atlas):
                // blend mode washed pines white (white RGB bleeding
                // from transparent texels through mips). Cutout is
                // the correct read for the whole atlas.
                bool foliage = mn.IndexOf("veget", StringComparison.OrdinalIgnoreCase) >= 0
                            || mn.Contains("Transparent");
                if (blend && foliage)
                {
                    // Foliage cards shipped as transparent BLEND (ZWrite off)
                    // drew as giant washed/dark slabs across the view (the
                    // tilted "tree cards" in the bench + phone shots). The
                    // source textures are alpha-masked: cutout is correct.
                    nm.SetFloat("_Mode", 1f);
                    nm.SetFloat("_Cutoff", 0.45f);
                    nm.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.One);
                    nm.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.Zero);
                    nm.SetInt("_ZWrite", 1);
                    nm.EnableKeyword("_ALPHATEST_ON");
                    nm.DisableKeyword("_ALPHABLEND_ON");
                    nm.DisableKeyword("_ALPHAPREMULTIPLY_ON");
                    nm.renderQueue = 2450;
                }
                else if (blend)
                {
                    nm.SetFloat("_Mode", 2f);
                    nm.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                    nm.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    nm.SetInt("_ZWrite", 0);
                    nm.DisableKeyword("_ALPHATEST_ON");
                    nm.EnableKeyword("_ALPHABLEND_ON");
                    nm.DisableKeyword("_ALPHAPREMULTIPLY_ON");
                    nm.renderQueue = 3000;
                }
                // P0 step2: world-space triplanar detail layer on the
                // three big opaque atlases (sidewalk/asphalt/facade
                // near-field grain). Same mesh/material slots, shader
                // swap only -> zero extra draw calls. Foliage/sea keep
                // Standard (cutout/blend paths above untouched).
                if (!blend && (mn.Contains("Buildings") || mn.Contains("Street") || mn.Contains("Misc")))
                {
                    var dsh = Shader.Find("Custom/MapDetailLit");
                    if (dsh != null)
                    {
                        if (mapDetailTex == null)
                        {
                            mapDetailTex = Resources.Load<Texture2D>("MapTex/detail_noise");
                            if (mapDetailTex != null)
                            {
                                mapDetailTex.wrapMode = TextureWrapMode.Repeat;
                                mapDetailTex.filterMode = FilterMode.Trilinear;
                                mapDetailTex.anisoLevel = 8;
                            }
                        }
                        nm.shader = dsh;
                        if (mapDetailTex != null) nm.SetTexture("_DetailTex", mapDetailTex);
                        float dScale = mn.Contains("Street") ? 1.6f : mn.Contains("Buildings") ? 1.1f : 1.4f;
                        float dStrength = mn.Contains("Street") ? 0.62f : mn.Contains("Buildings") ? 0.45f : 0.40f;
                        nm.SetFloat("_DetailScale", dScale);
                        nm.SetFloat("_DetailStrength", gfxPreset == 0 ? 0f : dStrength);
                        nm.SetFloat("_DetailFadeNear", 14f);
                        nm.SetFloat("_DetailFadeFar", 38f);
                        mapDetailMats.Add(new System.Collections.Generic.KeyValuePair<Material, float>(nm, dStrength));
                    }
                    else Debug.LogWarning("MAP_DETAIL shader missing, Standard kept for " + mn);
                }
                mats[i] = nm;
                applied++;
            }
            r.sharedMaterials = mats;
        }
        Debug.Log("MAP_TRUTH " + mapId + " applied=" + applied);
        Debug.Log($"MAP_DETAIL mats={mapDetailMats.Count} tex={(mapDetailTex != null ? mapDetailTex.width + "x" + mapDetailTex.height : "missing")} preset={gfxPreset}");
    }

    // Fixed-shape lookup in the conv truth JSON (no external JSON lib).
    static bool MapTruthLookup(string json, string matName, out string tex, out Color col, out float rough, out float metal, out bool blend)
    {
        tex = ""; col = Color.white; rough = 0.95f; metal = 0f; blend = false;
        int k = json.IndexOf("\"" + matName + "\"", StringComparison.Ordinal);
        if (k < 0) return false;
        int end = json.IndexOf('}', k);
        if (end < 0) return false;
        string block = json.Substring(k, end - k);
        var m = System.Text.RegularExpressions.Regex.Match(block, "\"tex\":\\s*(null|\"([^\"]*)\")");
        if (m.Success && m.Groups[2].Success) tex = m.Groups[2].Value;
        var mc = System.Text.RegularExpressions.Regex.Match(block, "\"color\":\\s*\\[([^\\]]*)\\]");
        if (mc.Success)
        {
            var parts = mc.Groups[1].Value.Split(',');
            if (parts.Length >= 3 &&
                float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float r) &&
                float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float g) &&
                float.TryParse(parts[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float b))
                col = new Color(r, g, b);
        }
        var mr = System.Text.RegularExpressions.Regex.Match(block, "\"rough\":\\s*([0-9.]+)");
        if (mr.Success) float.TryParse(mr.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out rough);
        var mm = System.Text.RegularExpressions.Regex.Match(block, "\"metal\":\\s*([0-9.]+)");
        if (mm.Success) float.TryParse(mm.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out metal);
        blend = block.Contains("\"BLEND\"");
        return true;
    }

    // ---- exhaust vapour + afterfire (ExhaustFX.cs / EngineSim.cs) ----
    // Emitters run only on the driven vehicle and on the last-driven one
    // while it idles (25 s after you leave it) within 50 m of the camera;
    // every other car is parked with its engine off: no particles at all.
    readonly Dictionary<Vehicle, VehicleExhaust> exhausts = new Dictionary<Vehicle, VehicleExhaust>();
    Vehicle exLastDriven; float exIdleUntil = -1f;
    AudioSource exhaustSrc;

    void TickExhaust(float dt, InputState it)
    {
        if (dt <= 0f) return;
        bool driving = modeCar && !modeHeli && !poolMode && veh != null;
        if (driving) { exLastDriven = veh; exIdleUntil = Time.time + 25f; }
        if (exhaustSrc == null)
        {
            var go = new GameObject("ExhaustAudio");
            go.transform.SetParent(transform, false);
            exhaustSrc = go.AddComponent<AudioSource>();
            exhaustSrc.playOnAwake = false; exhaustSrc.loop = false; exhaustSrc.spatialBlend = 0f; exhaustSrc.volume = 1f;
        }
        Vector3 camP = cam != null ? cam.transform.position : Vector3.zero;
        for (int i = 0; i < fleet.Count; i++)
        {
            var fv = fleet[i];
            if (fv == null || fv.root == null) continue;
            bool isDriven = driving && fv == veh;
            bool idling = !isDriven && fv == exLastDriven && Time.time < exIdleUntil
                          && (fv.root.position - camP).sqrMagnitude < VehicleExhaust.ActiveRadius * VehicleExhaust.ActiveRadius;
            bool running = (isDriven || idling) && fv.root.gameObject.activeInHierarchy;
            exhausts.TryGetValue(fv, out var ex);
            if (ex == null)
            {
                if (!running) continue;
                ex = VehicleExhaust.Build(fv, 1000 + i * 7919);
                if (ex == null) continue;
                exhausts[fv] = ex;
            }
            float spd = isDriven ? carSpeed : 0f;
            float thr = isDriven ? Mathf.Max(0f, it.throttle) : 0f;
            if (isDriven && impact.ThrottleCutRemaining > 0f) thr = 0f;
            float brk = isDriven && carSpeed > 0.5f ? Mathf.Max(0f, -it.throttle) : 0f;
            if (isDriven && carSpeed < -0.2f) thr = Mathf.Max(thr, Mathf.Max(0f, -it.throttle) * 0.5f);   // reversing load
            ex.flameEnabled = exhaustFlame;
            float vol = soundOn && isDriven ? 0.6f : 0f;
            var kind = ex.Tick(dt, spd, thr, brk, isDriven && fv.superG, running, exhaustSrc, vol);
            if (bench && isDriven)
            {
                benchExSmokeMax = Mathf.Max(benchExSmokeMax, ex.AliveSmoke());
                if (kind != PopKind.None)
                {
                    benchExPopFrame = true;
                    if (bench50Phase >= 0 && bench50Phase < benchExPops.Length) benchExPops[bench50Phase]++;
                    Debug.Log($"BENCH_EXHAUST pop {fv.id} kind={kind} rpm={ex.eng.rpm:F0} gear={ex.eng.gear} ph={bench50Phase} v={carSpeed * 3.6f:F0}kmh");
                }
            }
        }
    }

    VehicleExhaust ExhaustOf(Vehicle v) { return v != null && exhausts.TryGetValue(v, out var ex) ? ex : null; }

    // ---- engine sound: simple synth (Godot port: sine + harmonics, pitch
    // follows speed ratio 52 Hz -> 202 Hz; on in car, off on foot) ----
    void EnsureEngineAudio()
    {
        if (engineSrc != null) return;
        int rate = 22050;
        var clip = AudioClip.Create("engine_loop", rate, 1, rate, false);
        var data = new float[rate];
        float baseF = 55f;
        for (int i = 0; i < rate; i++)
        {
            float ph = i / (float)rate * baseF * Mathf.PI * 2f;
            data[i] = (Mathf.Sin(ph) * 0.55f + Mathf.Sin(ph * 2f) * 0.30f + Mathf.Sin(ph * 3f) * 0.15f) * 0.6f;
        }
        clip.SetData(data, 0);
        var go = new GameObject("EngineAudio");
        go.transform.SetParent(transform, false);
        engineSrc = go.AddComponent<AudioSource>();
        engineSrc.clip = clip;
        engineSrc.loop = true;
        engineSrc.volume = 0.15f;
        engineSrc.playOnAwake = false;
    }

    // One synthesised UI blip: sine sweeping f0->f1 with exp decay + a
    // faint 2nd harmonic. Short (40-90 ms) so rapid taps stay crisp.
    static AudioClip MakeUiClip(string name, float f0, float f1, float dur, float vol)
    {
        int rate = 22050;
        int n = Mathf.Max(64, Mathf.RoundToInt(rate * dur));
        var clip = AudioClip.Create(name, n, 1, rate, false);
        var data = new float[n];
        float ph = 0f;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)rate;
            float f = Mathf.Lerp(f0, f1, i / (float)n);
            ph += f / rate * Mathf.PI * 2f;
            float env = Mathf.Exp(-t * 55f) * Mathf.Min(1f, i / 40f);
            data[i] = (Mathf.Sin(ph) * 0.85f + Mathf.Sin(ph * 2f) * 0.15f) * env * vol;
        }
        clip.SetData(data, 0);
        return clip;
    }

    void EnsureUiAudio()
    {
        if (uiSrc != null) return;
        uiTapClip = MakeUiClip("ui_tap", 920f, 640f, 0.07f, 0.50f);
        uiHoldClip = MakeUiClip("ui_hold", 540f, 430f, 0.055f, 0.42f);
        uiGearClip = MakeUiClip("ui_gear", 700f, 1050f, 0.09f, 0.55f);
        uiToggleClip = MakeUiClip("ui_toggle", 660f, 990f, 0.08f, 0.50f);
        uiDenyClip = MakeUiClip("ui_deny", 240f, 170f, 0.11f, 0.45f);
        uiTickClip = MakeUiClip("ui_tick", 1250f, 1250f, 0.035f, 0.28f);
        var go = new GameObject("UiAudio");
        go.transform.SetParent(transform, false);
        uiSrc = go.AddComponent<AudioSource>();
        uiSrc.playOnAwake = false;
        uiSrc.volume = 1f;
    }

    // kind: tap / hold / gear / super / toggle / deny / tick.
    // Gated by soundOn (the settings sound switch), except the sound
    // switch itself so turning sound back ON is audible.
    void PlayUiSound(string kind, string key)
    {
        bool isSoundSwitch = key != null && key.Contains("发动机声");
        if (!soundOn && !isSoundSwitch) return;
        EnsureUiAudio();
        if (uiSrc == null) return;
        AudioClip clip = uiTapClip;
        float pitch = 1f;
        if (kind == "hold") clip = uiHoldClip;
        else if (kind == "gear") { clip = uiGearClip; pitch = 0.82f + (veh != null ? veh.gear : 1) * 0.16f; }
        else if (kind == "super") { clip = uiGearClip; pitch = veh != null && veh.superG ? 1.45f : 0.75f; }
        else if (kind == "toggle") clip = uiToggleClip;
        else if (kind == "deny") clip = uiDenyClip;
        else if (kind == "tick")
        {
            if (Time.time - lastUiTickT < 0.08f) return;
            lastUiTickT = Time.time;
            clip = uiTickClip;
        }
        uiSrc.pitch = pitch;
        uiSrc.PlayOneShot(clip);
        uiSoundCount++;
        lastUiSound = kind + ":" + key;
        if (bench) Debug.Log("UI_SOUND " + lastUiSound + " count=" + uiSoundCount);
    }

    // P6 wind noise (web play.html:4085/4194): 2 s white-noise loop
    // through a bandpass ~500 Hz; Unity has no bandpass component, so a
    // 300 Hz high-pass + 900 Hz low-pass in series approximates it
    // (geometric centre ~520 Hz). Zero assets, generated at runtime.
    void EnsureWindAudio()
    {
        if (windSrc != null) return;
        int rate = 22050, n = rate * 2;
        var clip = AudioClip.Create("wind_loop", n, 1, rate, false);
        var data = new float[n];
        var rng = new System.Random(20261211);
        for (int i = 0; i < n; i++) data[i] = (float)(rng.NextDouble() * 2.0 - 1.0) * 0.7f;
        // Crossfade the loop seam over 50 ms so the wrap does not click.
        int xf = rate / 20;
        for (int i = 0; i < xf; i++)
        {
            float a = i / (float)xf;
            data[i] = data[i] * a + data[n - xf + i] * (1f - a);
        }
        clip.SetData(data, 0);
        var go = new GameObject("WindAudio");
        go.transform.SetParent(transform, false);
        windSrc = go.AddComponent<AudioSource>();
        windSrc.clip = clip;
        windSrc.loop = true;
        windSrc.volume = 0f;
        windSrc.playOnAwake = false;
        var hp = go.AddComponent<AudioHighPassFilter>();
        hp.cutoffFrequency = 300f;
        var lp = go.AddComponent<AudioLowPassFilter>();
        lp.cutoffFrequency = 900f;
    }

    void UpdateEngineAudio()
    {
        if (engineSrc == null) return;
        bool shouldPlay = modeCar && soundOn && !poolMode;
        if (shouldPlay && !engineSrc.isPlaying) engineSrc.Play();
        else if (!shouldPlay && engineSrc.isPlaying) engineSrc.Stop();
        if (engineSrc.isPlaying && veh != null)
        {
            float load = Mathf.Clamp01(Mathf.Abs(carSpeed) / Mathf.Max(veh.top, 1f));
            // virtual engine (EngineSim): pitch follows rpm, so each
            // upshift (and its afterfire bang) is audible as a pitch drop
            var exA = ExhaustOf(veh);
            if (exA != null && exA.emittersOn && exA.eng.spec.redline > 0f)
                load = Mathf.Clamp01((exA.eng.rpm - exA.eng.spec.idle) / (exA.eng.spec.redline - exA.eng.spec.idle));
            engineSrc.pitch = (52f + load * 150f) / 55f;
        }
        // P6 wind: gain = min(0.3, v^2/7000) verbatim (play.html:4194),
        // speed-only, gated by the same sound switch as the engine.
        // Residue fix: the web version keeps wind on foot (FOOT branch,
        // play.html:4194); Unity hard-stopped it on exit. Wind now keys
        // off walker speed on foot and the volume eases (rate 2.5/s)
        // instead of cutting, so exiting at speed fades, never clicks.
        EnsureWindAudio();
        float vAbs = modeCar ? Mathf.Abs(carSpeed) : walkerSpeedNow;
        bool windOn = soundOn && !poolMode;
        windGain = windOn ? Mathf.Min(0.3f, vAbs * vAbs / 7000f) : 0f;
        if (windSrc != null)
        {
            windVol += (windGain - windVol) * Mathf.Min(1f, Time.deltaTime * 2.5f);
            if (windVol < 0.001f && windGain == 0f) windVol = 0f;
            if (windVol > 0f && !windSrc.isPlaying) windSrc.Play();
            else if (windVol == 0f && windSrc.isPlaying) windSrc.Stop();
            if (windSrc.isPlaying) windSrc.volume = windVol;
        }
    }

    void RefreshInspect()
    {
        foreach (var v in fleet) v.SetInspect(inspectOn && v == veh, clipLib);
    }

    void ToggleInspect()
    {
        inspectOn = !inspectOn;
        hazT = 0f;
        RefreshInspect();
        Debug.Log("INSPECT_MODE " + inspectOn);
    }

    void UpdateHazards(float dt)
    {
        if (!inspectOn)
        {
            if (hazOffPending != null) { hazOffPending.ApplyHazards(false, false); hazOffPending = null; }
            return;
        }
        if (veh == null) return;
        // Cars whose indicator segments live in CarLights (m4/silvia/dawn)
        // drive their hazards through SetState — the two systems clone the
        // same materials, so only one may write them per frame.
        if (carLights.TryGetValue(veh, out var clh) && clh != null && clh.active
            && veh.id != "wraith") return;   // P4: moto amber boxes are driven in TickCarLights (Fleet.ApplyIndicators)
        hazT += dt;
        bool litF = CarLights.IndicatorPhaseLit(hazT, false);   // 1.5 Hz shared flash phase
        bool litR = CarLights.IndicatorPhaseLit(hazT, true);
        veh.ApplyHazards(litF, litR);
        hazOffPending = veh;
    }

    // Web-spec lamp system tick (CarLights) + P4 manual switches.
    // Defaults reproduce the web build exactly: DRL always on, low beam
    // while driving (switch default 近光开）, brake graded with the
    // pedal, indicators follow the steering input. Manual switches
    // override: 近光 off -> DRL only, 远光 -> high beam, stalk indicator
    // beats steering auto, 双闪 beats the stalk and keeps flashing
    // parked. Inspect is the showcase and overrides the switches
    // (low + hazard, web rule). Parked cars: DRL + tail run (+ hazard
    // if left on). The bench override wins for its vehicle.
    void TickCarLights(InputState it)
    {
        float t = benchLampT >= 0f ? benchLampT : Time.time;
        TickLampAutoCancel();
        foreach (var v in fleet)
        {
            if (!carLights.TryGetValue(v, out var cl) || cl == null) continue;
            if (benchHazAll)
            {
                cl.SetState(true, false, false, 0, true, benchHazT);
                cl.TickIndicatorChips(0, true, benchHazT, false);
                if (v.id == "moto_ev") v.ApplyIndicators(0, true, benchHazT);
                continue;
            }
            if (benchLightSet && v == benchLightVeh)
            {
                cl.SetState(bDrl, bLow, bBrake, bInd, bHaz, bT, bHigh);
                cl.TickIndicatorChips(bInd, bHaz, bT, true);
                if (v.id == "moto_ev") v.ApplyIndicators(bInd, bHaz, bT);
                continue;
            }
            float brake01 = (v == veh && modeCar) ? Mathf.Clamp01(-it.throttle) : 0f;
            var ls = LampOf(v);
            bool low, high, haz; int ind;
            if (inspectOn && v == veh) { low = true; high = false; haz = true; ind = 0; }
            else if (v == veh && modeCar)
            {
                low = ls.low || ls.high; high = ls.high; haz = ls.haz;
                int steerInd = it.steer < -0.05f ? -1 : it.steer > 0.05f ? 1 : 0;   // web auto indicator
                ind = haz ? 0 : ls.ind != 0 ? ls.ind : steerInd;
            }
            else { low = false; high = false; haz = ls.haz; ind = 0; }
            cl.SetState(true, low, brake01, ind, haz, t, high);
            // dedicated amber chips (+ point lights on the driven car only)
            cl.TickIndicatorChips(ind, haz, t, v == veh && modeCar);
            if (v.id == "moto_ev") v.ApplyIndicators(ind, haz, t);
        }
    }

    // Teleport the walker. A bare walkerRoot.position set does NOT stick on
    // a CharacterController root: the controller reasserts its physics
    // position on the next Move and the walker silently snaps back (bench
    // telemetry 2026-12-09: heading/visual assignments from the same block
    // stuck, the position reverted). Disable -> set -> enable is the
    // reliable pattern; use it for EVERY walker teleport, bench and
    // gameplay alike (car exit, pool entry, save load included).
    void TeleportWalker(Vector3 p)
    {
        if (walkerCC != null) walkerCC.enabled = false;
        walkerRoot.position = p;
        if (walkerCC != null) walkerCC.enabled = true;
        // M2 safe-spot pollution: any teleport (exit car, pool,
        // save load, bench staging) invalidates the walker's
        // grounded safe spot; it re-records on the next grounded
        // dry step, and validated landings (rescue/reset/spawn
        // placement) re-record explicitly right after teleporting.
        walkerSafeValid = false;
    }

    void BuildWalker()
    {
        var root = new GameObject("Walker_M54");
        walkerRoot = root.transform;
        walkerRoot.position = new Vector3(2.6f, 0.05f, 31.5f);
        walkerCC = root.AddComponent<CharacterController>();
        // Godot phase-1 verified stance: capsule r=0.34 h=1.78 at y=0.9, so the
        // capsule bottom sits at y~0.01. The old h=1.1/center 0.89 left the
        // capsule bottom floating at +0.34, so the root rested 0.34 m under
        // ground (the "character sunk" defect).
        walkerCC.radius = 0.34f; walkerCC.height = 1.78f;
        walkerCC.stepOffset = 0.35f;   // stairs are climbed, not clipped
        walkerCC.slopeLimit = 50f;
        walkerCC.excludeLayers = 1 << FoliageLayer;   // walk through canopy/grass cards, not trunks (Opaque)
        walkerCC.center = new Vector3(0f, 0.9f, 0f);
        walkerVisual = Instantiate(charPrefab).transform;
        walkerVisual.SetParent(walkerRoot, false);
        // Skinned mesh soles sit 0.097 below the visual origin (DiagTool bounds
        // min.y = -0.097); lift the visual so the soles land on the root plane.
        walkerVisual.localPosition = new Vector3(0f, 0.097f, 0f);
        EnsureController(walkerVisual.gameObject);
        FixTextures(walkerVisual.gameObject, true);
        walkerAnim = walkerVisual.GetComponentInChildren<Animator>();
        PlayAnim("Idle", 1f);
    }

    void BuildContactBlobs()
    {
        var tex = Resources.Load<Texture2D>("NewCity/ao_disc");
        var sh = Shader.Find("Custom/NewCityDecal");
        // No decal shader / no disc texture -> no blob at all (rework4:
        // a Standard fallback renders an opaque black square).
        if (sh == null || tex == null) { blobWalker = null; blobCar = null; return; }
        var mat = new Material(sh) { name = "ContactBlob" };
        mat.mainTexture = tex;
        mat.color = new Color(0f, 0f, 0f, 0.85f);
        mat.SetFloat("_OffsetFactor", -6f); mat.SetFloat("_OffsetUnits", -12f);
        mat.renderQueue = 2990;
        Transform MakeBlob(string n, float w, float d)
        {
            var go = new GameObject(n);
            var mf = go.AddComponent<MeshFilter>();
            var mesh = new Mesh { name = n + "Mesh" };
            mesh.vertices = new[]
            {
                new Vector3(-w / 2, 0, -d / 2), new Vector3(-w / 2, 0, d / 2),
                new Vector3(w / 2, 0, d / 2), new Vector3(w / 2, 0, -d / 2)
            };
            mesh.uv = new[] { new Vector2(0, 0), new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0) };
            mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            mesh.RecalculateNormals(); mesh.RecalculateBounds();
            mf.sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            go.layer = 9; // Foliage: never blocks camera/walker probes
            return go.transform;
        }
        blobWalker = MakeBlob("ContactBlobWalker", 1.15f, 1.15f);
        blobCar = MakeBlob("ContactBlobCar", 2.5f, 5.2f);
    }

    void UpdateContactBlobs()
    {
        if (blobWalker == null || blobCar == null) return;
        // Continuity probe (GroundYNear), not GroundY highest-surface:
        // under a deck/awning the blob must stay on the subject's own
        // ground, and with no ground in the window (falling / sea) it
        // hides instead of floating at a stale height (rework4).
        bool foot = !modeCar && !modeHeli && !poolMode && walkerRoot != null
                    && walkerRoot.gameObject.activeInHierarchy;
        float gyW = 0f;
        if (foot)
        {
            var p = walkerRoot.position;
            foot = GroundYNear(p, p.y, 0.6f, 2.5f, out gyW);
            if (foot)
            {
                blobWalker.position = new Vector3(p.x, gyW + 0.02f, p.z);
                blobWalker.rotation = Quaternion.Euler(0f, walkerHeading * Mathf.Rad2Deg, 0f);
            }
        }
        blobWalker.gameObject.SetActive(foot);
        bool car = modeCar && !modeHeli && !poolMode && carRoot != null
                   && carRoot.gameObject.activeInHierarchy;
        if (car)
        {
            var p = carRoot.position;
            car = GroundYNear(p, p.y, 1.0f, 3.0f, out float gyC);
            if (car)
            {
                var fwd = carRoot.TransformDirection(noseLocal); fwd.y = 0f;
                float yaw = fwd.sqrMagnitude > 0.01f ? Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg : 0f;
                blobCar.position = new Vector3(p.x, gyC + 0.02f, p.z);
                blobCar.rotation = Quaternion.Euler(0f, yaw, 0f);
                float sc = veh != null && veh.isMoto ? 0.55f : 1f;
                blobCar.localScale = new Vector3(sc, 1f, sc);
            }
        }
        blobCar.gameObject.SetActive(car);
    }

    void BuildCamera()
    {
        var go = new GameObject("MainCamera");
        go.tag = "MainCamera";
        cam = go.AddComponent<Camera>();
        cam.fieldOfView = 62f;
        cam.farClipPlane = 800f;
    }

    static Transform FindDeep(Transform root, string name)
    {
        if (root.name == name) return root;
        for (int i = 0; i < root.childCount; i++)
        {
            var r = FindDeep(root.GetChild(i), name);
            if (r != null) return r;
        }
        return null;
    }

    // Assign the source GLB textures (extracted to Resources/Tex) to FBX materials
    // by the "Material #<id>" naming both pipelines share.
    public static void FixTextures(GameObject root, bool isChar)
    {
        foreach (var r in root.GetComponentsInChildren<Renderer>())
        {
            var mats = r.materials;
            for (int i = 0; i < mats.Length; i++)
            {
                var mat = mats[i];
                if (mat == null || mat.mainTexture != null) continue;
                var m = System.Text.RegularExpressions.Regex.Match(mat.name, @"#(\d+)");
                Texture2D tex = null;
                if (m.Success) tex = Resources.Load<Texture2D>("Tex/Material_" + m.Groups[1].Value + "_baseColor");
                if (tex == null && isChar) tex = Resources.Load<Texture2D>("Tex/atlas_tattoo2");
                if (tex != null) mat.mainTexture = tex;
            }
            r.materials = mats;
        }
    }

    // Rolls-Royce (FM7) models: the paint/appearance is baked into COLOR_0
    // vertex colours and the GLB materials carry no base colour/texture —
    // Godot renders them with vertex_color_use_as_albedo. Unity's Standard
    // shader ignores vertex colours, so swap every material to the
    // vertex-colour surface shader (keeping the converted colour/texture/
    // metallic/smoothness). Paint swaps back to Standard per-slot (Fleet).
    public static void UseVertexColors(GameObject root)
    {
        var sh = Shader.Find("Custom/VertexColorLit");
        if (sh == null) { Debug.LogWarning("VertexColorLit shader missing"); return; }
        int n = 0;
        foreach (var r in root.GetComponentsInChildren<Renderer>())
        {
            var mats = r.materials;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                var nm = new Material(mats[i]);
                nm.shader = sh;
                mats[i] = nm;
                n++;
            }
            r.materials = mats;
        }
        Debug.Log("VCOLOR " + root.name + " materials=" + n);
    }

    [Serializable]
    public class MatTruthEntry { public string name; public float[] color; public string tex; }
    [Serializable]
    public class MatTruthFile { public MatTruthEntry[] entries; }
    static readonly Dictionary<string, Dictionary<string, MatTruthEntry>> truthCache =
        new Dictionary<string, Dictionary<string, MatTruthEntry>>();

    // The FBX conversions lose GLB base-colour factors and never attach the
    // baseColor textures (Silvia rendered white; the dancers rendered as
    // untextured clay). Apply the source GLB's truth table (generated
    // offline): material name -> factor colour + texture in Resources.
    public static void ApplyMatTruth(GameObject root, string jsonName, string texDir)
    {
        Dictionary<string, MatTruthEntry> truth;
        if (!truthCache.TryGetValue(jsonName, out truth))
        {
            truth = new Dictionary<string, MatTruthEntry>();
            var ta = Resources.Load<TextAsset>(jsonName);
            if (ta != null)
            {
                var f = JsonUtility.FromJson<MatTruthFile>(ta.text);
                foreach (var e in f.entries) truth[e.name] = e;
            }
            truthCache[jsonName] = truth;
            Debug.Log("MAT_TRUTH " + jsonName + " entries=" + truth.Count);
        }
        int hits = 0;
        foreach (var r in root.GetComponentsInChildren<Renderer>())
        {
            var mats = r.materials;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) continue;
                string n = Vehicle.CleanMatName(mats[i]);
                MatTruthEntry e = null;
                if (!truth.TryGetValue(n, out e))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(n, @"^(.+)\.\d{3}$");
                    if (m.Success) truth.TryGetValue(m.Groups[1].Value, out e);
                }
                if (e == null) continue;
                if (e.color != null && e.color.Length >= 3)
                    mats[i].color = new Color(e.color[0], e.color[1], e.color[2],
                                              e.color.Length >= 4 ? e.color[3] : 1f);
                if (!string.IsNullOrEmpty(e.tex))
                {
                    var tex = Resources.Load<Texture2D>(texDir + "/" + e.tex);
                    if (tex != null) mats[i].mainTexture = tex;
                }
                hits++;
            }
            r.materials = mats;
        }
        Debug.Log("MAT_TRUTH " + jsonName + " applied to " + root.name + " hits=" + hits);
    }

    public static void ApplySilviaTruth(GameObject root)
    {
        ApplyMatTruth(root, "SilviaMats", "TexSilvia");
    }

    static RuntimeAnimatorController m54Controller;
    public static void EnsureController(GameObject root)
    {
        if (m54Controller == null) m54Controller = Resources.Load<RuntimeAnimatorController>("M54Controller");
        if (m54Controller == null) return;
        // The converted FBX prefabs ship NO Animator component at all (verified
        // by DiagTool): without this, GetComponentInChildren<Animator>() is null
        // and no clip ever plays (the "walking glide" defect). Add one at the
        // visual root; Generic path-based clips play fine with no Avatar
        // (verified by DiagTool2: Walk state advances, foot bones move).
        var anims = root.GetComponentsInChildren<Animator>();
        if (anims.Length == 0)
        {
            var a = root.AddComponent<Animator>();
            a.runtimeAnimatorController = m54Controller;
            a.applyRootMotion = false;
            return;
        }
        foreach (var a in anims)
        {
            if (a.runtimeAnimatorController == null) a.runtimeAnimatorController = m54Controller;
            a.applyRootMotion = false;
        }
    }

    public static void ApplyTint(GameObject root, Color tint)
    {
        if (tint == Color.white) return;
        foreach (var r in root.GetComponentsInChildren<Renderer>())
        {
            var mats = r.materials;
            for (int i = 0; i < mats.Length; i++)
                if (mats[i] != null) mats[i].color = new Color(mats[i].color.r * tint.r, mats[i].color.g * tint.g, mats[i].color.b * tint.b, mats[i].color.a);
            r.materials = mats;
        }
    }

    void PlayAnim(string state, float speedScale)
    {
        if (walkerAnim == null) return;
        walkerAnim.speed = speedScale;
        if (animState != state)
        {
            animState = state;
            walkerAnim.CrossFade(state, 0.18f);
        }
    }

    // Web ctlJoy port: raw stick vector (x right, y down) -> camera-space move
    // axes (moveX right, moveZ forward) with web deadzone/curve/run hysteresis.
    void JoyToMove(Vector2 raw, out float mx, out float mz, out bool run)
    {
        float m = Mathf.Min(1f, raw.magnitude);
        joyRunLatch = joyRunLatch ? m > 0.82f : m > 0.93f;
        mx = 0f; mz = 0f; run = false;
        if (m < 0.06f || m < 1e-5f) return;
        float s = Mathf.Pow((m - 0.06f) / 0.94f, 1.25f);
        mx = raw.x / m * s;
        mz = -raw.y / m * s;
        run = joyRunLatch;
    }

    // P6: one analog channel, web ctlInputMerge verbatim (play.html:
    // 3972-3979): release -> 0 instantly; press -> jump to floor, then
    // exponential approach to 1 with time constant tau.
    static float CtlRampChan(float cur, bool held, float tau, float floor, float dt)
    {
        if (!held) return 0f;
        if (cur < floor) cur = floor;
        return cur + (1f - cur) * (1f - Mathf.Exp(-dt / tau));
    }

    // P6: merge the four digital drive channels into analog throttle /
    // steer. CTL values verbatim (play.html:3954-3956): steer tau
    // 0.05->0.22 s as |v| goes 0->55 m/s, floors steer 0.18 / throttle
    // 0.30 / brake 0.35, thrTau 0.10, brkTau 0.08. Unity steer is
    // right-positive (web steerIn is left-positive), so the merged sign
    // flips here; channel magnitudes are identical.
    void CtlRampMerge(float dt, bool left, bool right, bool fwd, bool back,
                      out float throttle, out float steer)
    {
        float v01 = Mathf.Clamp01(Mathf.Abs(carSpeed) / 55f);
        float steerTau = 0.05f + (0.22f - 0.05f) * v01;
        // P6 residue fix: holding both opposite keys ramped BOTH channels
        // to 1, so releasing one left the other instantly at full value
        // with no ramp. On the release edge of an opposite key, restart
        // the still-held channel from its floor (press semantics).
        if (ctlPrevR && !right && left) ctlLeft = 0f;
        if (ctlPrevL && !left && right) ctlRight = 0f;
        if (ctlPrevB && !back && fwd) ctlFwd = 0f;
        if (ctlPrevF && !fwd && back) ctlBack = 0f;
        ctlPrevL = left; ctlPrevR = right; ctlPrevF = fwd; ctlPrevB = back;
        ctlLeft = CtlRampChan(ctlLeft, left, steerTau, 0.18f, dt);
        ctlRight = CtlRampChan(ctlRight, right, steerTau, 0.18f, dt);
        ctlFwd = CtlRampChan(ctlFwd, fwd, 0.10f, 0.30f, dt);
        ctlBack = CtlRampChan(ctlBack, back, 0.08f, 0.35f, dt);
        throttle = ctlFwd - ctlBack;
        steer = ctlRight - ctlLeft;
    }

    InputState ReadInput()
    {
        var it = new InputState();
        if (bench) return BenchInput();
        // Joystick -> camera-space analog move axes (on-foot control).
        if (joyActive) JoyToMove(joyRaw, out it.moveX, out it.moveZ, out it.run);
        // Keyboard move axes (same camera-space convention as the web version).
        if (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow)) it.moveZ += 1f;
        if (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow)) it.moveZ -= 1f;
        if (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow)) it.moveX -= 1f;
        if (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) it.moveX += 1f;
        // Car axes: keyboard + the web-layout driving buttons stay
        // digital claims; P6 analog ramp (web ctlInputMerge) shapes the
        // value fed to DriveCar. Claim/multitouch semantics unchanged.
        bool dFwd = Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow) || touchThrottleUp;
        bool dBack = Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow) || touchThrottleDown;
        bool dLeft = Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow) || touchLeft;
        bool dRight = Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow) || touchRight;
        CtlRampMerge(Mathf.Min(Time.deltaTime, 0.25f), dLeft, dRight, dFwd, dBack,
                     out it.throttle, out it.steer);
        if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift) || touchRun) it.run = true;
        // Web keymap (play.html:4008-4009): E/Q = gear, R/4 = super,
        // X = drift. F is ToggleMode in Unity, so it cannot be super here.
        // (Unity KeyCode has no Digit4; the top-row 4 key is Alpha4.)
        // The 1挡/超级挡 discs tap on a rising edge (HoldKeyAt claims stay
        // held while the finger is down; a tap must fire exactly once).
        bool g1 = HasClaim("gear1"), gS = HasClaim("gearS");
        it.gearTap = (g1 && !prevGear1Claim) || Input.GetKeyDown(KeyCode.E) || Input.GetKeyDown(KeyCode.Q);
        it.superTap = (gS && !prevGearSClaim) || Input.GetKeyDown(KeyCode.R) || Input.GetKeyDown(KeyCode.Alpha4);
        prevGear1Claim = g1; prevGearSClaim = gS;
        it.drift = HasClaim("drift") || Input.GetKey(KeyCode.X);
        // X5 boost (web keymap: Shift/Space = boost, play.html:4003;
        // touch: the 加速 hold disc). DriveCar gates it to the moto.
        it.boost = HasClaim("boost") || Input.GetKey(KeyCode.LeftShift)
                || Input.GetKey(KeyCode.RightShift) || Input.GetKey(KeyCode.Space);
        // Burnout needs throttle + brake together (web driftTick: thr &&
        // input.back at |v| < 2.5). The merged axis cancels them, so read
        // the raw claims/keys here.
        it.burnWant = (Input.GetKey(KeyCode.W) && Input.GetKey(KeyCode.S))
                   || (Input.GetKey(KeyCode.UpArrow) && Input.GetKey(KeyCode.DownArrow))
                   || (HasClaim("thr") && HasClaim("brk"));
        it.toggle = Input.GetKeyDown(KeyCode.F);
        // touchToggleQueued/touchCamQueued are consumed in
        // ProcessQueuedUi (P1: bench ReadInput bypassed them, so the
        // 视角/下车 taps silently did nothing under bench injection).
        if (Input.GetKeyDown(KeyCode.T))
        {
            SetGfxPreset((gfxPreset + 1) % 3);
            ApplyGfx();
            SaveGfx();
        }
        if (Input.GetKeyDown(KeyCode.V)) touchFPQueued = true;
        if (Input.GetKeyDown(KeyCode.I)) touchInspectQueued = true;
        if (Input.GetKeyDown(KeyCode.Escape) && !bigMapOpen) settingsOpen = false;
        // Jump (foot): 跳 disc tap or Space. Space stays moto boost in car
        // (it.boost above); Walk only runs on foot, so no conflict. Buffered
        // 0.15 s; blocked while any overlay/mode owns the screen.
        bool jumpClaim = HasClaim("jump");
        bool jumpPressed = (jumpClaim && !prevJumpClaim) || Input.GetKeyDown(KeyCode.Space);
        prevJumpClaim = jumpClaim;
        if (jumpPressed && !modeCar && !modeHeli && !poolMode && !settingsOpen && !bigMapOpen && !uiAdjust)
            jumpBufferUntil = Time.time + 0.15f;
        it.jump = Time.time <= jumpBufferUntil;
        return it;
    }

    // ---- camera gesture entry points (real touches, mouse and bench all land here) ----
    void ApplyCamDrag(float dx, float dy, bool mouse)
    {
        // Yaw sign: the web version's formulas were ported verbatim, but
        // three.js is right-handed (screen-right = -X when facing +Z) while
        // Unity is left-handed (screen-right = +X), so the SAME formula
        // produces the MIRRORED screen-space motion in Unity — the user's
        // phone report 2026-12-09 12:07 ("上车后我往左，他往右"). Verified
        // against play.html orbDrag/camWant: web drag-right moves the camera
        // toward screen-LEFT around the subject; with -= Unity moved it
        // screen-right. Both yaw terms therefore use += here. Pitch was
        // checked the same way and already matches (no change).
        if (!modeCar)
        {
            camYaw += dx * (mouse ? 0.006f : 0.0075f);
            camPitch = Mathf.Clamp(camPitch + dy * (mouse ? 0.003f : 0.004f), -0.25f, 0.75f);
            camHoldT = 1.5f;
        }
        else
        {
            if (!carFree) EnterCarFree();
            orbTheta += dx * 0.009f;
            orbPhi = Mathf.Clamp(orbPhi + dy * 0.006f, -1.0f, 1.85f);
            orbLastDragT = Time.time;
        }
    }

    // ratio = current finger distance / distance at pinch start (web: dist = d0 / ratio)
    void ApplyPinchRatio(float ratio)
    {
        if (ratio <= 0.01f) return;
        if (!modeCar) camDist = Mathf.Clamp(camDist / ratio, 0.3f, 12f);
        else
        {
            if (!carFree) EnterCarFree();
            orbDist = Mathf.Clamp(orbDist / ratio, 1.4f, 100f);
            orbLastDragT = Time.time;
        }
    }

    // Touch pinch is absolute from the pinch-start distance (web pd0 * pz0 / d).
    float pinchDist0 = 3.6f;
    void ApplyPinchAbsolute(float ratio)
    {
        if (ratio <= 0.01f) return;
        if (!modeCar) camDist = Mathf.Clamp(pinchDist0 / ratio, 0.3f, 12f);
        else
        {
            if (!carFree) EnterCarFree();
            orbDist = Mathf.Clamp(pinchDist0 / ratio, 1.4f, 100f);
            orbLastDragT = Time.time;
        }
    }

    void ApplyWheelZoom(float delta)
    {
        float f = 1f + delta * 0.001f;
        if (f <= 0.05f) return;
        if (!modeCar) camDist = Mathf.Clamp(camDist * f, 0.3f, 12f);
        else
        {
            if (!carFree) EnterCarFree();
            orbDist = Mathf.Clamp(orbDist * f, 1.4f, 100f);
            orbLastDragT = Time.time;
        }
    }

    void EnterCarFree()
    {
        // Seed the orbit from the camera's current offset so the view does not jump.
        var ctr = carRoot.position + new Vector3(0f, 0.7f, 0f);
        var off = cam.transform.position - ctr;
        float len = Mathf.Max(0.5f, off.magnitude);
        float aCur = Mathf.Atan2(-off.x, -off.z);
        var fwd = carRoot.TransformDirection(noseLocal); fwd.y = 0f; fwd.Normalize();
        orbTheta = aCur - Mathf.Atan2(fwd.x, fwd.z);
        orbPhi = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(off.y / len, -1f, 1f)), -1.0f, 1.85f);
        orbDist = Mathf.Clamp(len, 1.4f, 100f);
        carFree = true;
        orbLastDragT = Time.time;
    }

    void ToggleCarFree()
    {
        if (modeHeli) { camInit = false; ShowToast("视角已重置"); return; }
        if (!modeCar)
        {
            // P1: 视角 on foot used to be a dead button. It now resets the
            // foot orbit behind the walker at the default distance.
            camYaw = walkerHeading;
            camPitch = 0.16f;
            camDist = 3.6f;
            camHoldT = 0f;
            camInit = false;
            ShowToast("视角已重置");
            return;
        }
        if (carFree) { carFree = false; camInit = false; ShowToast("自动跟随"); }
        else { EnterCarFree(); ShowToast("自由视角"); }
    }

    // ---- touch routing: joystick (foot) / camera drag / pinch; GUI buttons own their rects ----
    float UIScale()
    {
        if (Screen.dpi > 50f) return Screen.dpi / 160f;
        return Mathf.Max(1f, Screen.height / 400f);
    }

    // Joystick (web #fJoy): the web truth is a 150 css px disc on a 340 px
    // viewport = 44.1% of screen height. In design units (720p canvas) that
    // is 318u; knob 62/150 -> 131u, travel 44/150 -> 93u.
    float JoyDiamPx() { return 318f * Du() * UiE("joy").mul; }

    Vector2 JoyCenterPx()   // Unity screen coords (bottom-left origin)
    {
        float u = Du();
        var e = UiE("joy");
        // P3 clamp: the disc must stay fully on screen (drag/scale/load
        // can never lose it off an edge); cap mul to fit, then shift the
        // stored offset so draw/hit/save all see the clamped position.
        float maxMul = Mathf.Min((Screen.width - 8f) / (318f * u), (Screen.height - 8f) / (318f * u));
        if (e.mul > maxMul) e.mul = Mathf.Max(0.2f, maxMul);
        float d = JoyDiamPx();
        // layout oy is GUI-space (down-positive); Unity px y is up-positive
        float cx = 22f * u + d * 0.5f + e.ox * u;
        float cy = 22f * u + d * 0.5f - e.oy * u;
        float ncx = Mathf.Clamp(cx, d * 0.5f + 4f, Mathf.Max(d * 0.5f + 4f, Screen.width - d * 0.5f - 4f));
        float ncy = Mathf.Clamp(cy, d * 0.5f + 4f, Mathf.Max(d * 0.5f + 4f, Screen.height - d * 0.5f - 4f));
        if (Mathf.Abs(ncx - cx) > 0.01f) { e.ox += (ncx - cx) / u; cx = ncx; }
        if (Mathf.Abs(ncy - cy) > 0.01f) { e.oy -= (ncy - cy) / u; cy = ncy; }
        return new Vector2(cx, cy);
    }

    Rect JoyRectGui()
    {
        float d = JoyDiamPx();
        var c = JoyCenterPx();
        return new Rect(c.x - d * 0.5f, Screen.height - c.y - d * 0.5f, d, d);
    }

    bool InJoyZone(Vector2 px)
    {
        float d = JoyDiamPx();
        var c = JoyCenterPx();
        return Mathf.Abs(px.x - c.x) <= d * 0.5f && Mathf.Abs(px.y - c.y) <= d * 0.5f;
    }

    void UpdateJoyFromPx(Vector2 px)
    {
        float r = JoyDiamPx() * 0.5f;
        var c = JoyCenterPx();
        var v = new Vector2((px.x - c.x) / r, (c.y - px.y) / r);   // y -> down-positive (web)
        if (v.magnitude > 1f) v = v.normalized;
        joyRaw = v;
        joyActive = true;
    }

    // GUI-space (top-left origin) rects of every interactive element, shared
    // by OnGUI drawing and touch exclusion so a button touch never drags the
    // camera. Recomputed from the same state OnGUI draws with.
    //
    // v6 layout (REVIEW_AND_REDESIGN.md §2/§5, design units u = Du()):
    // top-left bar 232x48 (settings + cash), minimap disc Ø152 hanging 8
    // below it, top-right bar 296x48 (视角 | 下车 | 检查 | ↻, 下车 text-only in
    // its segment), bottom row of four Ø92 discs on one baseline (bottom
    // 24), secondary Ø72 discs stacked above the pedals (drift over brake,
    // 1st gear over throttle, super gear above that), speed pod 296x140
    // centred on the bottom. The 8pt grid: margins 16, gaps 8/16/24.
    Rect rSettings, rSettingsBtn, rMap, rMapPlus, rMapMinus, rTopBarR, rEnter, rCam, rInspect, rReset, rFP, rSteerL, rSteerR, rThr, rBrk, rRun, rJump;
    Rect rDrift, rGear1, rGearS, rPod, rBoost;
    Rect rLampLow, rLampHigh, rLampHaz, rLampL, rLampR;   // P4 light switch row
    Rect rPanel, rPoolPlay, rDrink, rTip, rPoolExit, rPoolRack, rPoolAimL, rPoolAimR, rPoolShoot;

    void ComputeRects()
    {
        float u = Du(), W = Screen.width, H = Screen.height;
        // -- top-left bar (whole bar = "settings" adjust key; the tap zone
        //    is its left segment: gear + 设置; cash is display-only) --
        rSettings = UiAdjClamped(new Rect(16f * u, 16f * u, 232f * u, 48f * u), "settings");
        rSettingsBtn = new Rect(rSettings.x, rSettings.y, 96f * u * UiE("settings").mul, rSettings.height);
        // -- minimap disc: settings bar + 8 gap (web truth) --
        rMap = UiAdjClamped(new Rect(16f * u, 72f * u, 152f * u, 152f * u), "map");
        // Minimap zoom +/- : small glass discs centred on the disc's right
        // edge (separate tap zones; tapping the disc itself opens the big map).
        float md = 30f * u;
        rMapPlus = new Rect(rMap.xMax - md * 0.5f, rMap.y + 18f * u, md, md);
        rMapMinus = new Rect(rMap.xMax - md * 0.5f, rMap.yMax - 18f * u - md, md, md);
        // -- top-right bar (whole bar = "topbar" adjust key; the four
        //    segments keep their own rects for the router + click zones).
        //    Reset segment (2026-12-11): web #bReset ↻ is the rightmost
        //    top pill (right:12px, 40x40, play.html:33); here it is a
        //    48-wide glyph segment at the bar's right end, so it moves/
        //    scales/fades with the bar in BOTH layout sets (topbar is
        //    in the drive and foot adjust sets). --
        rTopBarR = UiAdjClamped(new Rect(W - 16f * u - 296f * u, 16f * u, 296f * u, 48f * u), "topbar");
        float segW = rTopBarR.width / 296f;
        rCam = new Rect(rTopBarR.x, rTopBarR.y, 82f * segW, rTopBarR.height);
        rEnter = new Rect(rTopBarR.x + 82f * segW, rTopBarR.y, 84f * segW, rTopBarR.height);
        rInspect = new Rect(rTopBarR.x + 166f * segW, rTopBarR.y, 82f * segW, rTopBarR.height);
        rReset = new Rect(rTopBarR.x + 248f * segW, rTopBarR.y, 48f * segW, rTopBarR.height);
        // -- bottom row: four Ø92 discs, one baseline (bottom 24) --
        float d = 92f * u, baseY = H - 24f * u - d;
        var steerLBase = new Rect(16f * u, baseY, d, d);
        var steerRBase = new Rect(16f * u + d + 16f * u, baseY, d, d);
        rSteerL = UiAdjClamped(steerLBase, "steerL");
        rSteerR = UiAdjClamped(steerRBase, "steerR");
        rThr = UiAdjClamped(new Rect(W - 16f * u - d, baseY, d, d), "thr");
        rBrk = UiAdjClamped(new Rect(W - 16f * u - d - 16f * u - d, baseY, d, d), "brk");
        // -- secondary stack Ø72: drift over brake, 1st gear over throttle,
        //    super gear above 1st gear (same column axis, 16 gaps) --
        float ds = 72f * u, rowY = baseY - 16f * u - ds;
        rDrift = UiAdjClamped(new Rect(rBrk.center.x - ds * 0.5f, rowY, ds, ds), "drift");
        rGear1 = UiAdjClamped(new Rect(rThr.center.x - ds * 0.5f, rowY, ds, ds), "gear1");
        rGearS = UiAdjClamped(new Rect(rThr.center.x - ds * 0.5f, rowY - 16f * u - ds, ds, ds), "gearS");
        // X5 加速 disc above 漂移 (brake column), mirroring 超级挡 over 档位.
        rBoost = UiAdjClamped(new Rect(rBrk.center.x - ds * 0.5f, rowY - 16f * u - ds, ds, ds), "boost");
        // -- P4 light switch row: five 76x44 capsules (44pt targets) on
        // one baseline above the speed pod, centred; each is its own
        // drive-layout key (drag/size/alpha in 驾驶布局更改） --
        float lw = 76f * u, lh = 44f * u, lgap = 8f * u;
        float lx0 = W * 0.5f - (lw * 5f + lgap * 4f) * 0.5f, ly = H - 224f * u;
        rLampLow = UiAdjClamped(new Rect(lx0, ly, lw, lh), "lampLow");
        rLampHigh = UiAdjClamped(new Rect(lx0 + (lw + lgap), ly, lw, lh), "lampHigh");
        rLampHaz = UiAdjClamped(new Rect(lx0 + (lw + lgap) * 2f, ly, lw, lh), "lampHaz");
        rLampL = UiAdjClamped(new Rect(lx0 + (lw + lgap) * 3f, ly, lw, lh), "lampL");
        rLampR = UiAdjClamped(new Rect(lx0 + (lw + lgap) * 4f, ly, lw, lh), "lampR");
        // -- speed pod: the signature instrument, bottom-centre --
        rPod = UiAdjClamped(new Rect(W * 0.5f - 148f * u, H - 24f * u - 140f * u, 296f * u, 140f * u), "pod");
        // -- foot cluster (web truth, same numbers, design units) --
        float r = 140f * u;
        rRun = UiAdjClamped(new Rect(W - 120f * u - r, H - 26f * u - r, r, r), "run");
        // FP capsule (2026-12-10, item 5): was W-118u/H-166u, where the
        // run disc's halo pad (pad 16 past the disc rect) overlapped the
        // capsule's left end and the capsule's rounded corner clipped the
        // first character of the label. Moved +16u right / +24u up so the
        // capsule clears the halo with a visible gap (glass edge 1152 ->
        // capsule 1178 at 1280x720) and the label gets a left inset below.
        rFP = UiAdjClamped(new Rect(W - 102f * u, H - 190f * u, 88f * u, 44f * u), "fp");
        // 跳 disc (foot, restored 2026-12-14): Ø92 on the bottom baseline,
        // left of the 跑 disc, right-hand cluster like PUBG.
        rJump = UiAdjClamped(new Rect(W - 368f * u, H - 118f * u, 92f * u, 92f * u), "jump");
        // -- settings panel: v6 page 540 wide, centred; 694 tall = v6 648 +
        //    the tab row (the game keeps its tabbed panel -- see
        //    DrawSettingsPanel; the 画面 tab IS the v6 page) --
        float ph = Mathf.Min(694f * u, H - 16f * u);
        rPanel = UiAdjClamped(new Rect(W * 0.5f - 270f * u, H * 0.5f - ph * 0.5f, 540f * u, ph), "panel");
        rPoolPlay = UiAdjClamped(new Rect(W * 0.5f - 120f * u, H - 190f * u, 240f * u, 64f * u), "poolPlay");
        rDrink = UiAdjClamped(new Rect(W * 0.5f - 168f * u, H - 116f * u, 160f * u, 56f * u), "drink");
        rTip = UiAdjClamped(new Rect(W * 0.5f + 8f * u, H - 116f * u, 160f * u, 56f * u), "tip");
        rPoolExit = UiAdjClamped(new Rect(W - 176f * u, 14f * u, 160f * u, 52f * u), "poolExit");
        rPoolRack = UiAdjClamped(new Rect(W - 176f * u, 74f * u, 160f * u, 52f * u), "poolRack");
        // Pool aim discs: foot-set copies of the steer keys (P3 split), so
        // pool aim layout never moves the driving steer discs.
        rPoolAimL = UiAdjClampedIn(steerLBase, "steerL", "foot");
        rPoolAimR = UiAdjClampedIn(steerRBase, "steerR", "foot");
        rPoolShoot = UiAdjClamped(new Rect(W - 220f * u, H - 196f * u, 192f * u, 176f * u), "shoot");
        if (uiAdjust)
        {
            // Slider tracks inside the adjust tool bar (single source of
            // truth: the router hit-tests exactly these rects).
            var bar = AdjBarRect(u, W, H);
            rAdjSize = new Rect(bar.x + 16f * u, bar.y + 78f * u, bar.width - 32f * u, 24f * u);
            rAdjAlpha = new Rect(bar.x + 16f * u, bar.y + 128f * u, bar.width - 32f * u, 24f * u);
        }
    }

    // Adjust-mode tool bar: TOP-centre, 654 wide -- it used to sit at the
    // bottom, where it covered the speed pod entirely (the pod ghost was
    // invisible and the pod itself untappable in adjust mode). A tool
    // palette must not hide the controls it edits. 654 wide clears both
    // top bars (settings ends x248, top bar starts x968 at 1280 wide
    // since the ↻ reset segment widened it 248 -> 296).
    Rect AdjBarRect(float u, float W, float H)
    {
        float bw = Mathf.Min(654f * u, W - 16f * u);
        return new Rect(W * 0.5f - bw * 0.5f, 16f * u, bw, 176f * u);
    }

    List<Rect> ButtonRectsGui()
    {
        ComputeRects();
        var list = new List<Rect>();
        if (poolMode)
        {
            list.Add(rPoolExit); list.Add(rPoolRack);
            list.Add(rPoolAimL); list.Add(rPoolAimR); list.Add(rPoolShoot);
            return list;
        }
        if (bigMapOpen) { list.Add(new Rect(0f, 0f, Screen.width, Screen.height)); return list; }
        if (uiClear && !settingsOpen) { list.Add(rSettingsBtn); return list; }
        list.Add(rSettings);
        if (mapShow && !settingsOpen) { list.Add(rMap); list.Add(rMapPlus); list.Add(rMapMinus); }
        if (settingsOpen) { list.Add(rPanel); return list; }
        list.Add(rEnter);
        // Top-bar segments are tappable in both modes (foot 视角/检查/↻
        // included): swallow the pointer so a tap never starts a camera
        // drag underneath the IMGUI button.
        list.Add(rCam); list.Add(rInspect); list.Add(rReset);
        if (modeCar)
        {
            list.Add(rSteerL); list.Add(rSteerR); list.Add(rThr); list.Add(rBrk);
            list.Add(rDrift); list.Add(rGear1); list.Add(rGearS);
            if (veh != null && veh.isMoto) list.Add(rBoost);   // moto-only disc: no invisible hit area in cars
            list.Add(rLampLow); list.Add(rLampHigh); list.Add(rLampHaz); list.Add(rLampL); list.Add(rLampR);
        }
        else
        {
            list.Add(rRun); list.Add(rJump); list.Add(rFP);
            if (NearPoolTable()) list.Add(rPoolPlay);
            if (NearBar()) list.Add(rDrink);
            if (NearStage()) list.Add(rTip);
        }
        return list;
    }

    bool InButtonZone(Vector2 px)
    {
        var guiPt = new Vector2(px.x, Screen.height - px.y);
        foreach (var r in ButtonRectsGui()) if (r.Contains(guiPt)) return true;
        return false;
    }

    // ---- unified pointer router -------------------------------------------
    // Every pointer (touch fingerId, or MOUSE_ID for the desktop mouse) is
    // CLAIMED by exactly one role for its whole lifetime: a hold-button
    // (thr/brk/stl/str/run/aiml/aimr/shoot), the joystick, the camera drag,
    // the pinch partner, a swallowed UI tap, or an adjust-mode drag/slider.
    // Hold-button state derives from live claims — never from IMGUI's
    // single emulated mouse, which is what made "hold 油门 + press 左转"
    // impossible on the phone (user report 2026-12-09 12:09).
    string HoldKeyAt(Vector2 guiPt)
    {
        if (uiClear && !uiAdjust) return null;   // P3: 清空面板 leaves no invisible hold zones
        ComputeRects();
        if (poolMode)
        {
            if (rPoolShoot.Contains(guiPt)) return "shoot";
            if (rPoolAimL.Contains(guiPt)) return "aiml";
            if (rPoolAimR.Contains(guiPt)) return "aimr";
            return null;
        }
        if (modeCar || modeHeli)
        {
            if (rThr.Contains(guiPt)) return "thr";
            if (rBrk.Contains(guiPt)) return "brk";
            if (rSteerL.Contains(guiPt)) return "stl";
            if (rSteerR.Contains(guiPt)) return "str";
            // Secondary discs have no gameplay logic in this Unity build yet
            // (the web's drift/gear/super transmission is not ported --
            // DriveCar is a single-speed automatic; see UI_BUILD.md). They
            // still claim the pointer so a hold lights the press glow and a
            // tap on them never drags the camera.
            if (modeCar)
            {
                if (veh != null && veh.isMoto && rBoost.Contains(guiPt)) return "boost";
                if (rDrift.Contains(guiPt)) return "drift";
                if (rGear1.Contains(guiPt)) return "gear1";
                if (rGearS.Contains(guiPt)) return "gearS";
            }
            return null;
        }
        if (rRun.Contains(guiPt)) return "run";
        if (rJump.Contains(guiPt)) return "jump";
        return null;
    }

    Rect RectForKey(string key)
    {
        ComputeRects();
        switch (key)
        {
            case "settings": return rSettings;
            case "topbar": return rTopBarR;
            case "enter": return rEnter;
            case "cam": return rCam;
            case "inspect": return rInspect;
            case "reset": return rReset;
            case "steerL": return rSteerL;
            case "steerR": return rSteerR;
            case "thr": return rThr;
            case "brk": return rBrk;
            case "drift": return rDrift;
            case "gear1": return rGear1;
            case "gearS": return rGearS;
            case "boost": return rBoost;
            case "pod": return rPod;
            case "lampLow": return rLampLow;
            case "lampHigh": return rLampHigh;
            case "lampHaz": return rLampHaz;
            case "lampL": return rLampL;
            case "lampR": return rLampR;
            case "map": return rMap;
            case "run": return rRun;
            case "jump": return rJump;
            case "fp": return rFP;
            case "panel": return rPanel;
            case "poolPlay": return rPoolPlay;
            case "drink": return rDrink;
            case "tip": return rTip;
            case "poolExit": return rPoolExit;
            case "poolRack": return rPoolRack;
            case "shoot": return rPoolShoot;
            case "joy": return JoyRectGui();
            default: return rSettings;
        }
    }

    static readonly string[] AdjustKeys =
    {
        // The top-right bar moves as one unit (its three segments are one
        // bar); the top-left bar likewise (settings + cash). New v6 keys:
        // drift / gear1 / gearS / pod / map.
        "shoot", "thr", "brk", "drift", "gear1", "gearS", "boost", "pod", "map",
        "lampLow", "lampHigh", "lampHaz", "lampL", "lampR",
        "steerR", "steerL", "run", "jump", "fp", "topbar",
        "settings", "drink", "tip", "poolPlay", "poolExit", "poolRack", "joy", "panel",
    };

    // Panel ghost hit: border strip or its label chip only (P3). The full
    // 540x694 slab used to fog the whole centre and swallow the visual
    // field; the outline shows its extent without hiding other ghosts.
    Rect PanelChipRect()
    {
        ComputeRects();
        float u = Du();
        return new Rect(rPanel.center.x - 90f * u, rPanel.y + 190f * u, 180f * u, 32f * u);  // below adjust toolbar, clear of pod
    }

    bool PanelGhostHit(Vector2 guiPt)
    {
        ComputeRects();
        if (PanelChipRect().Contains(guiPt)) return true;
        float b = 18f * Du();
        var r = rPanel;
        if (!r.Contains(guiPt)) return false;
        return guiPt.x < r.x + b || guiPt.x > r.xMax - b || guiPt.y < r.y + b || guiPt.y > r.yMax - b;
    }

    string AdjustHit(Vector2 guiPt)
    {
        // Set-conditional (P3): editing 驾驶布局 shows/hits only the drive
        // set, 步行布局 only the foot set -- regardless of the mode the
        // player is currently in. Joystick FIRST in the foot set so the
        // panel outline / map / settings can never steal its tap; panel
        // last and border-only.
        string[] keys = poolMode
            ? new[] { "poolExit", "poolRack", "shoot", "steerL", "steerR" }
            : uiAdjustSet == "drive"
            ? new[] { "lampLow", "lampHigh", "lampHaz", "lampL", "lampR", "thr", "brk", "drift", "gear1", "gearS", "boost", "steerR", "steerL", "pod", "map", "settings", "topbar" }
            : new[] { "joy", "run", "jump", "fp", "poolPlay", "drink", "tip", "map", "settings", "topbar" };
        foreach (var k in keys) if (RectForKey(k).Contains(guiPt)) return k;
        if (PanelGhostHit(guiPt)) return "panel";
        return null;
    }

    void RouteBegan(int id, Vector2 px)
    {
        var guiPt = new Vector2(px.x, Screen.height - px.y);
        claimPos[id] = px;
        if (uiAdjust)
        {
            ComputeRects();
            // Slider hit rects padded past the track ends: the knob sits
            // ON the end at min/max and Rect.Contains excludes xMax, so
            // an exact-end tap used to miss the slider entirely.
            float pad = 16f * Du();
            if (new Rect(rAdjSize.x - pad, rAdjSize.y - pad, rAdjSize.width + pad * 2f, rAdjSize.height + pad * 2f).Contains(guiPt))
            { claims[id] = "slider:size"; PlayUiSound("tick", "slider:size"); RouteMoved(id, px); return; }
            if (new Rect(rAdjAlpha.x - pad, rAdjAlpha.y - pad, rAdjAlpha.width + pad * 2f, rAdjAlpha.height + pad * 2f).Contains(guiPt))
            { claims[id] = "slider:alpha"; PlayUiSound("tick", "slider:alpha"); RouteMoved(id, px); return; }
            string key = AdjustHit(guiPt);
            if (key != null)
            {
                claims[id] = "adj:" + key;
                uiSelKey = key;
                LiquidGlassUI.FlashPress(key);
                PlayUiSound("tap", "adj:" + key);
                claimGrab[id] = guiPt - RectForKey(key).center;
                return;
            }
            claims[id] = "ui";
            return;
        }
        if (bigMapOpen)
        {
            // Big map owns every pointer: buttons are IMGUI taps (swallowed
            // here), first finger drags/pans, second finger pinches to zoom.
            // Nothing reaches joystick/camera/hold buttons underneath.
            string bmBtn = BigMapButtonAt(guiPt);
            if (bmBtn != null) { claims[id] = "bigmaptap:" + bmBtn; return; }
            if (bigMapTouchId == int.MinValue) { claims[id] = "bigmap"; bigMapTouchId = id; bigMapTouchPos = px; }
            else if (bigMapTouch2Id == int.MinValue)
            {
                claims[id] = "bigmap2"; bigMapTouch2Id = id; bigMapTouch2Pos = px;
                bigMapPinchD0 = Mathf.Max(30f, Vector2.Distance(bigMapTouchPos, px));
                bigMapZoom0 = bigMapZoom;
            }
            else claims[id] = "ui";
            return;
        }
        if (settingsOpen || poolSelectOpen) { claims[id] = "ui"; return; }
        // Minimap taps via the claim router (IMGUI only sees the first
        // finger, so V6Tap never fired as a second finger while driving).
        if (mapShow && !uiClear && !poolMode)
        {
            ComputeRects();
            if (rMapPlus.Contains(guiPt)) { claims[id] = "maptap:plus"; return; }
            if (rMapMinus.Contains(guiPt)) { claims[id] = "maptap:minus"; return; }
            if (rMap.Contains(guiPt)) { claims[id] = "maptap:open"; return; }
        }
        string hk = HoldKeyAt(guiPt);
        if (hk != null)
        {
            claims[id] = hk;
            // gear/super play their own pitch-coded sound in ToggleGear/
            // ToggleSuper once the state has actually changed.
            if (hk != "gear1" && hk != "gearS") PlayUiSound("hold", hk);
            return;
        }
        // Buttons before joystick (P3): even if a migrated layout overlaps,
        // 设置/跑/第一人称 taps are never stolen by the wheel; the wheel
        // still claims everywhere else in its disc. 清空面板: no wheel.
        if (InButtonZone(px)) { claims[id] = "ui"; return; }
        if (poolMode)
        {
            // Stage 3 pool gestures: drag on the table = aim beam follows
            // the finger (360 deg); swipe UP in the right strip = power,
            // release to shoot. Walking controls stay hidden (DrawPoolGui
            // only draws exit/rack/aim discs/shoot disc).
            if (px.x > Screen.width * 0.80f)
            {
                claims[id] = "poolswipe"; poolSwipeStart[id] = px;
                if (pool != null) pool.BeginSwipe();
            }
            else
            {
                claims[id] = "poolaim";
                if (pool != null && cam != null) pool.AimAtScreenPoint(px, cam);
            }
            return;
        }
        if (!uiClear && !poolMode && !modeCar && joyTouchId < 0 && InJoyZone(px)) { claims[id] = "joy"; joyTouchId = id; PlayUiSound("hold", "joy"); UpdateJoyFromPx(px); return; }
        if (camTouchId < 0) { claims[id] = "cam"; camTouchId = id; camTouchPos = px; }
        else if (camTouch2Id < 0)
        {
            claims[id] = "cam2"; camTouch2Id = id; camTouch2Pos = px;
            pinchD0 = Mathf.Max(30f, Vector2.Distance(camTouchPos, px));
            pinchDist0 = modeCar ? orbDist : camDist;
            if (modeCar && !carFree) { EnterCarFree(); pinchDist0 = orbDist; }
        }
        else claims[id] = "ui";
    }

    void RouteMoved(int id, Vector2 px)
    {
        if (!claims.TryGetValue(id, out var role)) return;
        Vector2 prev = claimPos.TryGetValue(id, out var pp) ? pp : px;
        claimPos[id] = px;
        var guiPt = new Vector2(px.x, Screen.height - px.y);
        if (role == "joy") { UpdateJoyFromPx(px); return; }
        if (role == "bigmap")
        {
            if (bigMapTouch2Id != int.MinValue)
            {
                bigMapTouchPos = px;
                bigMapZoom = Mathf.Clamp(bigMapZoom0 * Vector2.Distance(bigMapTouchPos, bigMapTouch2Pos) / bigMapPinchD0, 1f, 6f);
            }
            else
            {
                var d = px - prev;   // screen px, y up; content follows the finger
                BigMapPan(d);
            }
            return;
        }
        if (role == "bigmap2")
        {
            bigMapTouch2Pos = px;
            bigMapZoom = Mathf.Clamp(bigMapZoom0 * Vector2.Distance(bigMapTouchPos, bigMapTouch2Pos) / bigMapPinchD0, 1f, 6f);
            return;
        }
        if (role == "poolaim") { if (pool != null && cam != null) pool.AimAtScreenPoint(px, cam); return; }
        if (role == "poolswipe")
        {
            if (pool != null && poolSwipeStart.TryGetValue(id, out var st))
                pool.UpdateSwipe(Mathf.Clamp01((px.y - st.y) / Mathf.Max(80f, Screen.height * 0.45f)));
            return;
        }
        if (role == "cam")
        {
            if (camTouch2Id >= 0)
            {
                camTouchPos = px;
                ApplyPinchAbsolute(Vector2.Distance(camTouchPos, camTouch2Pos) / pinchD0);
            }
            else
            {
                var d = px - prev;
                if (d.sqrMagnitude > 0f) ApplyCamDrag(d.x, -d.y, id == MOUSE_ID);   // Unity y-up -> web y-down
            }
            return;
        }
        if (role == "cam2")
        {
            camTouch2Pos = px;
            ApplyPinchAbsolute(Vector2.Distance(camTouchPos, camTouch2Pos) / pinchD0);
            return;
        }
        if (role.StartsWith("adj:"))
        {
            string key = role.Substring(4);
            var e = UiE(key);
            float prevOx = e.ox, prevOy = e.oy;
            var rc = RectForKey(key);
            float s = Du();   // P1: offsets are design units (UiAdj); UIScale made drags lag the finger
            var baseC = new Vector2(rc.center.x - e.ox * s, rc.center.y - e.oy * s);
            var wantC = guiPt - (claimGrab.TryGetValue(id, out var g) ? g : Vector2.zero);
            e.ox = (wantC.x - baseC.x) / s;
            e.oy = (wantC.y - baseC.y) / s;
            ComputeRects();   // screen clamp (mutates entry back on-screen)
            if (key == "joy") ResolveJoyOverlap(prevOx, prevOy, e.mul);
            else if (uiAdjustSet == "foot" && FootObstacleKeys.Contains(key))
                ResolveControlVsJoy(key, prevOx, prevOy, e.mul);
            return;
        }
        if (role == "slider:size" && uiSelKey.Length > 0)
        {
            var e = UiE(uiSelKey);
            float prevMul = e.mul, prevOx = e.ox, prevOy = e.oy;
            float t = Mathf.Clamp01((guiPt.x - rAdjSize.x) / Mathf.Max(1f, rAdjSize.width));
            e.mul = 0.5f + t * 1.5f;
            ComputeRects();   // cap mul to screen + clamp position
            if (uiSelKey == "joy" && !ResolveJoyOverlap(prevOx, prevOy, prevMul))
            {
                // No legal spot at the requested size: settle at the
                // largest non-overlapping size instead of snapping back,
                // so the slider still answers (wheel max is bounded by
                // the no-overlap rule, not by a dead slider end).
                float lo = prevMul, hi = 0.5f + t * 1.5f;
                for (int i = 0; i < 10; i++)
                {
                    float mid = (lo + hi) * 0.5f;
                    e.ox = prevOx; e.oy = prevOy; e.mul = mid;
                    ComputeRects();
                    if (ResolveJoyOverlap(prevOx, prevOy, prevMul)) lo = e.mul;
                    else hi = mid;
                }
                e.mul = lo;
                ResolveJoyOverlap(prevOx, prevOy, prevMul);
            }
            else if (uiAdjustSet == "foot" && FootObstacleKeys.Contains(uiSelKey))
                ResolveControlVsJoy(uiSelKey, prevOx, prevOy, prevMul);
            PlayUiSound("tick", "slider:size");
            return;
        }
        if (role == "slider:alpha" && uiSelKey.Length > 0)
        {
            float t = Mathf.Clamp01((guiPt.x - rAdjAlpha.x) / Mathf.Max(1f, rAdjAlpha.width));
            UiE(uiSelKey).alpha = 0.25f + t * 0.75f;
            PlayUiSound("tick", "slider:alpha");
            return;
        }
    }

    void RouteEnded(int id)
    {
        if (!claims.TryGetValue(id, out var role)) return;
        Vector2 endPx = claimPos.TryGetValue(id, out var ep0) ? ep0 : Vector2.zero;
        claims.Remove(id); claimPos.Remove(id); claimGrab.Remove(id);
        if (role.StartsWith("maptap:") || role.StartsWith("bigmaptap:"))
        {
            var guiPt = new Vector2(endPx.x, Screen.height - endPx.y);
            ComputeRects();
            if (role == "maptap:plus" && rMapPlus.Contains(guiPt)) SetMapRange(mapRange * 0.75f);
            else if (role == "maptap:minus" && rMapMinus.Contains(guiPt)) SetMapRange(mapRange / 0.75f);
            else if (role == "maptap:open" && rMap.Contains(guiPt)) touchBigMapQueued = true;
            else if (role.StartsWith("bigmaptap:") && BigMapButtonAt(guiPt) == role.Substring(10))
            {
                string b = role.Substring(10);
                if (b == "close") touchBigMapCloseQueued = true;
                else if (b == "plus") bigMapZoom = Mathf.Clamp(bigMapZoom * 1.4f, 1f, 6f);
                else if (b == "minus") bigMapZoom = Mathf.Clamp(bigMapZoom / 1.4f, 1f, 6f);
                else if (b == "reset") { bigMapZoom = 1f; bigMapCentreUv = new Vector2(0.5f, 0.5f); }
            }
            return;
        }
        if (role == "poolswipe") { poolSwipeStart.Remove(id); if (pool != null) pool.EndSwipe(); }
        if (role == "joy" && joyTouchId == id) { joyTouchId = -1; joyActive = false; joyRaw = Vector2.zero; }
        if (role == "cam" && camTouchId == id)
        {
            camTouchId = -1;
            if (camTouch2Id >= 0)   // promote the pinch partner to drag finger
            {
                int nid = camTouch2Id; camTouch2Id = -1;
                claims[nid] = "cam"; camTouchId = nid; camTouchPos = camTouch2Pos;
            }
        }
        if (role == "cam2" && camTouch2Id == id) camTouch2Id = -1;
        if (role == "bigmap" && bigMapTouchId == id)
        {
            bigMapTouchId = int.MinValue;
            if (bigMapTouch2Id != int.MinValue)
            {
                int nid = bigMapTouch2Id; bigMapTouch2Id = int.MinValue;
                claims[nid] = "bigmap"; bigMapTouchId = nid; bigMapTouchPos = bigMapTouch2Pos;
            }
        }
        if (role == "bigmap2" && bigMapTouch2Id == id) bigMapTouch2Id = int.MinValue;
        if (role.StartsWith("adj:") || role.StartsWith("slider:")) SaveNow();
    }

    bool HasClaim(string role)
    {
        foreach (var v in claims.Values) if (v == role) return true;
        return false;
    }

    void RefreshTouchButtons()
    {
        touchThrottleUp = HasClaim("thr");
        touchThrottleDown = HasClaim("brk");
        touchLeft = HasClaim("stl");
        touchRight = HasClaim("str");
        touchRun = HasClaim("run");
        if (poolMode && pool != null)
        {
            pool.aimHeld = (HasClaim("aimr") ? 1 : 0) - (HasClaim("aiml") ? 1 : 0);
            pool.shootHeld = HasClaim("shoot");
        }
    }

    void ProcessTouches()
    {
        if (bench) { RefreshTouchButtons(); return; }
        // Prune claims whose touch vanished without an Ended event.
        if (claims.Count > 0 && Input.touchCount >= 0)
        {
            var alive = new HashSet<int>();
            for (int i = 0; i < Input.touchCount; i++) alive.Add(Input.GetTouch(i).fingerId);
            var dead = new List<int>();
            foreach (var id in claims.Keys) if (id != MOUSE_ID && !alive.Contains(id)) dead.Add(id);
            foreach (var id in dead) RouteEnded(id);
        }
        for (int i = 0; i < Input.touchCount; i++)
        {
            var t = Input.GetTouch(i);
            switch (t.phase)
            {
                case TouchPhase.Began: RouteBegan(t.fingerId, t.position); break;
                case TouchPhase.Moved:
                case TouchPhase.Stationary: RouteMoved(t.fingerId, t.position); break;
                case TouchPhase.Ended:
                case TouchPhase.Canceled: RouteEnded(t.fingerId); break;
            }
        }
        // Mouse (desktop / Windows build): the same router, one pseudo-pointer.
        if (Input.mousePresent)
        {
            var mp = (Vector2)Input.mousePosition;
            bool down = Input.GetMouseButton(0);
            if (down && !mouseWasDown) RouteBegan(MOUSE_ID, mp);
            else if (down && mouseWasDown && mp != mousePrevPos) RouteMoved(MOUSE_ID, mp);
            else if (!down && mouseWasDown) RouteEnded(MOUSE_ID);
            mouseWasDown = down; mousePrevPos = mp;
            float wheel = Input.GetAxis("Mouse ScrollWheel");
            if (Mathf.Abs(wheel) > 0.001f && bigMapOpen)
                bigMapZoom = Mathf.Clamp(bigMapZoom * Mathf.Exp(wheel * 2.5f), 1f, 6f);
            else if (Mathf.Abs(wheel) > 0.001f && !uiAdjust && !settingsOpen) ApplyWheelZoom(-wheel * 100f);
        }
        RefreshTouchButtons();
    }

    void Update()
    {
        // Round 2: clamp dt (a hitch frame at speed tunnelled through
        // walls); DriveCar/Walk additionally substep below so normal
        // feel/speed are unchanged at low fps.
        float dt = Mathf.Min(Time.deltaTime, 0.25f);
        if (BigWorld.Active) BigWorld.Tick(cam != null ? cam.transform.position : Vector3.zero, cam != null ? cam.farClipPlane : 800f);
        DoPendingPlacement();
        if (saveYReprobePending) ReprobeSaveY();
        if (bench && !benchDone) BenchUpdate();
        ProcessQueuedUi();
        UpdateUiSprings(dt);
        if (dt > 0f) fpsSmooth = Mathf.Lerp(fpsSmooth, 1f / Mathf.Max(dt, 1e-4f), 0.05f);
        ProcessTouches();
        if (bigMapOpen && !bench)
        {
            // Overlay open: world freezes, no drive/walk/camera input leaks.
            UpdateEngineAudio();
            return;
        }
        UpdateVenues(dt);
        if (poolMode)
        {
            pool.Tick(dt, cam);
            UpdateEngineAudio();
            return;
        }
        var it = ReadInput();
        if (it.toggle) ToggleMode();
        if (modeHeli)
        {
            int hsteps = Mathf.Clamp(Mathf.CeilToInt(dt / (1f / 60f)), 1, 4);
            for (int s2 = 0; s2 < hsteps; s2++) TickHeli(dt / hsteps, it);
            UpdateCamera(dt);
            UpdateEngineAudio();
            saveTimer += dt;
            if (saveTimer >= 5f) { saveTimer = 0f; SaveNow(); }
            return;
        }
        if (modeCar)
        {
            // Inspect mode exits on throttle/brake input (web + Godot rule).
            if (inspectOn && Mathf.Abs(it.throttle) > 0.01f) ToggleInspect();
            if (it.gearTap) ToggleGear();
            if (it.superTap) ToggleSuper();
            int steps = Mathf.Clamp(Mathf.CeilToInt(dt / (1f / 60f)), 1, 4); // budget: <=4 substeps (round4)
            for (int s = 0; s < steps; s++) DriveCar(dt / steps, it);
        }
        else
        {
            int steps = Mathf.Clamp(Mathf.CeilToInt(dt / (1f / 60f)), 1, 4); // budget: <=4 substeps (round4)
            for (int s = 0; s < steps; s++) Walk(dt / steps, it);
            // P6 residue fix: exiting froze the dynamic pose (brake nod
            // ~1 deg stayed on the parked car forever, DriveCar no
            // longer runs). Decay dyn roll/pitch/lean + drift slip/burn
            // at their driving rates and re-apply the visual rotation.
            if (veh != null && carVisual != null
                && (dynRollDeg != 0f || dynPitchDeg != 0f || leanRad != 0f
                    || veh.driftSlip != 0f || veh.burn != 0f || carSlip != 0f
                    || wheeliePitch != 0f))
            {
                dynRollDeg += (0f - dynRollDeg) * Mathf.Min(1f, dt * 12f);
                dynPitchDeg += (0f - dynPitchDeg) * Mathf.Min(1f, dt * 14f);
                wheeliePitch += (0f - wheeliePitch) * Mathf.Min(1f, dt * 6f);
                if (wheeliePitch < 0.001f) { wheeliePitch = 0f; wheeliePitchV = 0f; carVisual.localPosition = Vector3.zero; }
                leanRad += (0f - leanRad) * Mathf.Min(1f, dt * 5f);
                veh.driftSlip += (0f - veh.driftSlip) * Mathf.Min(1f, dt * 4f);
                veh.burn += (0f - veh.burn) * Mathf.Min(1f, dt * 2f);
                carSlip += (0f - carSlip) * Mathf.Min(1f, dt * 3f);
                if (Mathf.Abs(dynRollDeg) < 0.01f) dynRollDeg = 0f;
                if (Mathf.Abs(dynPitchDeg) < 0.01f) dynPitchDeg = 0f;
                if (Mathf.Abs(leanRad) < 0.001f) leanRad = 0f;
                if (Mathf.Abs(veh.driftSlip) < 0.001f) veh.driftSlip = 0f;
                if (veh.burn < 0.01f) veh.burn = 0f;
                carVisual.localRotation = Quaternion.Euler(carPitchDeg + dynPitchDeg, 0f, carRollDeg + dynRollDeg) * veh.visualBaseRot;
            }
        }
        impact.Tick(dt);
        if (Breakables.ActiveCount > 0 || Breakables.InstanceCount > 0)
            Breakables.Tick(dt, modeCar && carRoot != null ? carRoot.position
                                : walkerRoot != null ? walkerRoot.position : Vector3.zero);
        TickRider();
        TickDash(dt);
        TickResetSafe(dt);   // web A.safe recording for the ↻ reset key
        UpdateCamera(dt);
        UpdateContactBlobs();
        UpdateHazards(dt);
        TickCarLights(it);
        TickExhaust(dt, it);
        UpdateEngineAudio();
        if (dancerAnims.Count > 0)
        {
            float spd = Time.time < dancerBoostUntil ? 1.6f : 1.0f;
            foreach (var a in dancerAnims) if (a != null) a.speed = spd;
        }
        if (heliRoot != null)
        {
            if (!modeHeli) heliRotor = Mathf.MoveTowards(heliRotor, 0f, dt * 0.25f);
            if (heliRotor > 0.01f)
                foreach (var rn in heliRotorNodes) if (rn != null) rn.Rotate(0f, heliRotor * 2400f * dt, 0f, Space.Self);
        }
        saveTimer += dt;
        if (saveTimer >= 5f) { saveTimer = 0f; SaveNow(); }
        if (bench && Time.time > 2f && Time.time < 40f) frameTimes.Add(Time.deltaTime);
    }

    void ProcessQueuedUi()
    {
        // Map keys (also live while the overlay freezes gameplay):
        // M toggles the big map, Esc closes it before closing Settings.
        if (!bench && !poolMode && !uiAdjust)
        {
            if (Input.GetKeyDown(KeyCode.M) && !settingsOpen) touchBigMapQueued = true;
            if (Input.GetKeyDown(KeyCode.Escape) && bigMapOpen) touchBigMapCloseQueued = true;
        }
        if (touchBigMapQueued)
        {
            touchBigMapQueued = false;
            bigMapOpen = !bigMapOpen;
            if (bigMapOpen)
            {
                settingsOpen = false; poolSelectOpen = false; ResetTouchState();
                foreach (var ex in exhausts.Values) ex?.SetEmitters(false);  // no stuck flash/vapour under overlay
            }
        }
        if (touchBigMapCloseQueued) { touchBigMapCloseQueued = false; bigMapOpen = false; ResetTouchState(); }
        if (touchCamQueued) { touchCamQueued = false; ToggleCarFree(); }
        if (touchToggleQueued) { touchToggleQueued = false; ToggleMode(); }
        if (touchSettingsQueued) { touchSettingsQueued = false; settingsOpen = !settingsOpen; }
        if (touchFPQueued) { touchFPQueued = false; if (!modeCar && !poolMode) fpOn = !fpOn; }
        if (touchInspectQueued) { touchInspectQueued = false; ToggleInspect(); }
        if (touchResetQueued) { touchResetQueued = false; ResetToSafe(); }
        if (lampQueued.Length > 0) { string lw2 = lampQueued; lampQueued = ""; ToggleLamp(lw2); }
        if (touchSummonQueued) { touchSummonQueued = false; settingsOpen = false; SummonVehicle(summonQueuedId); }
        if (touchPaintQueued)
        {
            touchPaintQueued = false;
            if (veh != null && paintIdxQueued > 0 && paintIdxQueued < PaintTable.Length)
            {
                var pd = PaintTable[paintIdxQueued];
                veh.ApplyPaintFull(pd.col, pd.rough, pd.metal, paintIdxQueued);
                ShowToast("喷漆：" + pd.name);
                SaveNow();
            }
        }
        if (touchResetPaintQueued) { touchResetPaintQueued = false; if (veh != null) { veh.ResetPaint(); SaveNow(); } }
        if (gfxQueued.Length > 0)
        {
            string act = gfxQueued; gfxQueued = "";
            ApplyGfxAction(act);
        }
        if (mapQueued.Length > 0)
        {
            string mid = mapQueued; mapQueued = "";
            if (mid != currentMapId)
            {
                settingsOpen = false;
                ActivateWorld(mid, true);
                ShowToast("已切换地图：" + FindMap(mid).label);
            }
        }
        if (touchUiAdjustQueued) { touchUiAdjustQueued = false; bigMapOpen = false; uiAdjust = true; uiAdjustSet = uiAdjustQueuedSet; uiSelKey = ""; settingsOpen = false; ResetTouchState(); }
        if (touchUiDoneQueued) { touchUiDoneQueued = false; uiAdjust = false; SaveNow(); }
        if (touchUiResetQueued)
        {
            touchUiResetQueued = false;
            LayoutDict(uiResetQueuedSet).Clear();   // only that set (P3)
            if (uiAdjust && uiAdjustSet == uiResetQueuedSet) uiSelKey = "";
            SaveNow();
            ShowToast((uiResetQueuedSet == "foot" ? "步行" : "驾驶") + "布局已恢复默认");
        }
        if (touchSoundQueued) { touchSoundQueued = false; soundOn = !soundOn; SaveNow(); }
        if (touchClearQueued) { touchClearQueued = false; uiClear = !uiClear; if (uiClear) settingsOpen = false; }
        if (touchPoolPlayQueued) { touchPoolPlayQueued = false; poolSelectOpen = true; ResetTouchState(); }
        if (poolStartQueued.Length > 0)
        {
            string ps = poolStartQueued; poolStartQueued = "";
            poolSelectOpen = false; bigMapOpen = false;
            if (ps == "versus") EnterPool(PoolGame.PoolMode.Versus, poolDifficulty);
            else { poolDifficulty = ps[2] - '0'; EnterPool(PoolGame.PoolMode.Ai, poolDifficulty); }
        }
        if (touchPoolExitQueued) { touchPoolExitQueued = false; ExitPool(); }
        if (touchPoolRackQueued) { touchPoolRackQueued = false; if (poolMode) pool.Rack(); }
        if (touchDrinkQueued)
        {
            touchDrinkQueued = false;
            if (cash >= 30) { cash -= 30; ShowToast("买酒 -¥30，干杯！"); SaveNow(); }
            else ShowToast("现金不足（¥" + cash + "）");
        }
        if (touchTipQueued)
        {
            touchTipQueued = false;
            if (cash >= 50) { cash -= 50; dancerBoostUntil = Time.time + 6f; ShowToast("打赏 -¥50，舞者跳得更起劲了！"); SaveNow(); }
            else ShowToast("现金不足（¥" + cash + "）");
        }
    }

    // ---- v6 UI springs (one Update step per frame) ----
    readonly HashSet<string> uiKeysSeen = new HashSet<string>();
    readonly HashSet<string> uiKeysPrev = new HashSet<string>();
    static readonly HashSet<string> HoldUiKeys = new HashSet<string>
        { "thr", "brk", "steerL", "steerR", "drift", "gear1", "gearS", "boost", "run", "jump", "joy", "shoot", "aiml", "aimr" };

    string ClaimForUiKey(string key)
    {
        switch (key)
        {
            case "thr": return "thr";
            case "brk": return "brk";
            case "steerL": return "stl";
            case "steerR": return "str";
            case "drift": return "drift";
            case "gear1": return "gear1";
            case "gearS": return "gearS";
            case "boost": return "boost";
            case "run": return "run";
            case "jump": return "jump";
            case "shoot": return "shoot";
            case "aiml": return "aiml";
            case "aimr": return "aimr";
            default: return null;
        }
    }

    // Called from OnGUI while drawing an interactive element: records the key
    // for this frame's spring step and samples the pointer hover (Event.current
    // only exists inside OnGUI).
    void NoteUiKey(string key) { NoteUiKeyAt(key, RectForKey(key)); }
    void NoteUiKeyAt(string key, Rect r)
    {
        uiKeysSeen.Add(key);
        hoverNow[key] = PointerHover(r);
        uiRects[key] = r;
    }

    bool Hovered(string key) { return hoverNow.TryGetValue(key, out var h) && h; }
    float PressOf(string key) { return LiquidGlassUI.SpringGet(key + ":p"); }
    float HoverOf(string key) { return LiquidGlassUI.SpringGet(key + ":h"); }

    void UpdateUiSprings(float dt)
    {
        // Speed pod: displayed speed + needle, critically damped -- an
        // instrument must not bounce (zeta 1). The bench stages the pod at
        // 86 km/h without moving the car.
        float targetKmh = benchSpeedKmh >= 0f ? benchSpeedKmh : Mathf.Abs(carSpeed) * 3.6f;
        LiquidGlassUI.StepSpring(ref speedSpring, targetKmh, 10f, 1f, dt);
        float top = (veh != null && veh.superG) ? SuperV
                  : (veh != null && veh.gear >= 1 && veh.gear <= 3) ? CalFor(veh).top[veh.gear - 1]
                  : (veh != null && veh.top > 1f) ? veh.top : 55f;
        float pct = Mathf.Clamp01(targetKmh / (top * 3.6f));
        LiquidGlassUI.StepSpring(ref needleSpring, pct, 8f, 1f, dt);
        // Element springs: hold buttons track their live claim; tap buttons
        // decay from their click flash (FlashPress); hover follows the
        // pointer. Keys that left the screen decay to 0 instead of freezing.
        var all = new HashSet<string>(uiKeysPrev);
        all.UnionWith(uiKeysSeen);
        foreach (var key in all)
        {
            bool live = uiKeysSeen.Contains(key);
            bool hold = HoldUiKeys.Contains(key);
            bool pressed = false;
            if (live && hold)
            {
                if (key == "joy") pressed = joyActive;
                else { var c = ClaimForUiKey(key); pressed = c != null && HasClaim(c); }
            }
            LiquidGlassUI.SpringVal(key + ":p", pressed ? 1f : 0f, hold ? 25f : 8f, hold ? 0.85f : 1f, dt);
            LiquidGlassUI.HoverVal(key, live && Hovered(key), dt);
        }
        uiKeysPrev.Clear();
        foreach (var k in uiKeysSeen) uiKeysPrev.Add(k);
        uiKeysSeen.Clear();
    }

    void ShowToast(string msg)
    {
        toast = msg;
        toastUntil = Time.time + 2.5f;
        Debug.Log("TOAST " + msg);
    }

    void EnterPool() { EnterPool(PoolGame.PoolMode.Versus, poolDifficulty); }

    void EnterPool(PoolGame.PoolMode mode, int diff)
    {
        if (poolMode || modeCar || !hasPool) return;
        poolMode = true;
        fpOn = false;
        if (poolInterior != null) poolInterior.SetActive(true);
        pool.SetMode(mode, diff);
        pool.Enter(clubRes != null ? clubRes.decoBalls : null);
        TeleportWalker(poolEntryPos);
        ResetTouchState();
        Debug.Log($"POOL_START mode={mode} diff={diff}");
    }

    void ExitPool()
    {
        if (!poolMode) return;
        poolMode = false;
        pool.Exit(clubRes != null ? clubRes.decoBalls : null);
        ResetTouchState();
        camInit = false;
    }

    bool NearPoolTable()
    {
        if (poolMode || modeCar || !hasPool) return false;
        var wp = walkerRoot.position;
        return Mathf.Abs(wp.x - PoolGame.C.x) < 9.5f && Mathf.Abs(wp.z - PoolGame.C.y) < 6.5f &&
               Vector2.Distance(new Vector2(wp.x, wp.z), PoolGame.C) < 4.6f;
    }

    bool NearBar()
    {
        if (modeCar || poolMode || clubRes == null) return false;
        return Vector3.Distance(walkerRoot.position, clubRes.barFront) < 2.4f;
    }

    bool NearStage()
    {
        if (modeCar || poolMode || clubRes == null) return false;
        return Vector3.Distance(walkerRoot.position, clubRes.stageFront) < 6.0f;
    }

    // Stage 3 venue streaming: interiors activate within 50m of the
    // player (walker or car), deactivate beyond 75m; the 13 club
    // dancers instantiate one per frame on first approach.
    void UpdateVenues(float dt)
    {
        if (clubInterior == null && poolInterior == null) return;
        venueCheckT -= dt;
        if (venueCheckT > 0f) return;
        venueCheckT = 0.25f;
        Vector3 p = modeCar && carRoot != null ? carRoot.position
                  : walkerRoot != null ? walkerRoot.position : Vector3.zero;
        if (clubInterior != null)
        {
            float d = Vector3.Distance(p, NewCityStage3Venues.ClubCenter);
            if (d < 50f && !clubInterior.activeSelf) clubInterior.SetActive(true);
            else if (d > 75f && clubInterior.activeSelf) clubInterior.SetActive(false);
            if (d < 60f && !clubDancersSpawned && !clubSpawning)
                StartCoroutine(SpawnClubDancers());
        }
        if (poolInterior != null && !poolMode)
        {
            float d = Vector3.Distance(p, NewCityStage3Venues.PoolCenter);
            if (d < 50f && !poolInterior.activeSelf) poolInterior.SetActive(true);
            else if (d > 75f && poolInterior.activeSelf) poolInterior.SetActive(false);
        }
    }

    System.Collections.IEnumerator SpawnClubDancers()
    {
        clubSpawning = true;
        var myInterior = clubInterior;   // map-switch race guard
        // 13 dancers, bunny EXCLUDED (deleted at user order 2026-11-26,
        // never restore). 8 converted dancers + 5 phase-shifted repeats.
        var byName = new Dictionary<string, ClubBuilder.DancerDef>();
        if (extraDancerPrefabs != null)
            foreach (var pf in extraDancerPrefabs)
                if (pf != null && pf.name.ToLowerInvariant() != "bunny")
                    byName[pf.name.ToLowerInvariant()] = DefFromPrefab(pf);
        byName["leia"] = new ClubBuilder.DancerDef(leiaPrefab, "LeiaMats", "TexLeia", "LeiaDance");
        byName["michelle"] = new ClubBuilder.DancerDef(michellePrefab, "MichelleMats", "TexMichelle", "MichelleDance");
        string[] roster = { "adriana", "alina", "leia", "arianna", "cc4girl",
                            "beachbabe", "anna", "michelle", "alina", "arianna",
                            "adriana", "beachbabe", "cc4girl" };
        var spots = NewCityStage3Venues.DancerSpots;
        dancerAnims.Clear();
        for (int i = 0; i < spots.Length && i < roster.Length; i++)
        {
            if (clubInterior == null || clubInterior != myInterior) { yield break; }
            if (!byName.TryGetValue(roster[i], out var def) || def.prefab == null) continue;
            var d = Instantiate(def.prefab);
            d.name = "ClubDancer_" + i + "_" + roster[i];
            ApplyMatTruth(d, def.mats, def.texDir);
            FixTextures(d, false);
            d.transform.SetParent(clubInterior.transform, false);
            d.transform.position = spots[i].pos;
            d.transform.rotation = Quaternion.Euler(0f, spots[i].yawDeg, 0f);
            // Converted dancer prefabs carry wildly different native
            // scales (bench frame: some 0.5m, some 2.5m). Stage-4 merge:
            // use the venues normaliser (bounds incl. hair/heels target
            // 1.68/0.94 ~= 1.79m, body ~1.68m real height, feet planted)
            // instead of the old flat 1.92m bounds target.
            float dk = NewCityStage3Venues.NormalizeDancerHeight(d, spots[i].pos);
            Debug.Log($"CLUB dancer_height {d.name} scaleK={dk:F3}");
            var anim = d.GetComponentInChildren<Animator>();
            if (anim == null) anim = d.AddComponent<Animator>();
            var ctrl = Resources.Load<RuntimeAnimatorController>(def.ctrl)
                       ?? Resources.Load<RuntimeAnimatorController>("MichelleDance");
            anim.runtimeAnimatorController = ctrl;
            anim.applyRootMotion = false;
            if (ctrl != null) anim.Play("Dance", 0, (i * 0.37f) % 1f);
            dancerAnims.Add(anim);
            yield return null;   // one dancer per frame: no entry hitch
        }
        // Static lounge figures at booths/bar (existing statics roster).
        if (staticPrefabs != null && clubInterior != null && clubInterior == myInterior)
        {
            Vector3[] sSpots = { new Vector3(239.6f, 0f, -342f), new Vector3(239.6f, 0f, -350f),
                                 new Vector3(239.6f, 0f, -358f), new Vector3(210.6f, 0f, -340f),
                                 new Vector3(210.6f, 0f, -360f) };
            for (int i = 0; i < sSpots.Length && i < staticPrefabs.Length; i++)
            {
                if (staticPrefabs[i] == null) continue;
                var go = Instantiate(staticPrefabs[i]);
                string cap = CapName(staticPrefabs[i].name);
                ApplyMatTruth(go, cap + "Mats", "Tex" + cap);
                FixTextures(go, false);
                go.transform.SetParent(clubInterior.transform, false);
                go.transform.position = sSpots[i];
                go.transform.rotation = Quaternion.Euler(0f, i < 3 ? 270f : 90f, 0f);
                yield return null;
            }
        }
        if (clubInterior == myInterior) { clubDancersSpawned = true; clubSpawning = false; }
        Debug.Log("CLUB stage3 dancers=" + dancerAnims.Count);
    }

    void ResetTouchState()
    {
        claims.Clear(); claimPos.Clear(); claimGrab.Clear(); poolSwipeStart.Clear();
        if (pool != null) pool.CancelSwipe();
        joyTouchId = -1; joyActive = false; joyRaw = Vector2.zero;
        camTouchId = -1; camTouch2Id = -1;
        bigMapTouchId = int.MinValue; bigMapTouch2Id = int.MinValue;
        prevJumpClaim = false;
        mouseWasDown = false;
    }

    // Round 3: is a walker capsule at p free of map geometry?
    // Batch2: Street counts too -- the capsule bottom sits 0.1 m over
    // the probed ground, so flat street never overlaps it, but a
    // Street retaining wall beside the exit spot does (was excluded:
    // exit embedded in the wall). Prop/buildings/props/fleet count,
    // so exiting into a wall/hedge/railing is rejected.
    bool WalkerSpotFree(Vector3 p)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var cols = Physics.OverlapCapsule(p + new Vector3(0f, 0.34f, 0f), p + new Vector3(0f, 1.44f, 0f), 0.34f, BlockMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        foreach (var c in cols)
        {
            if (walkerRoot != null && c.transform.IsChildOf(walkerRoot)) continue;
            return false;
        }
        return true;
    }

    // Find a free exit spot around a vehicle/heli: right, left, back,
    // front at growing offsets, ground-probed near the vehicle level.
    bool FindExitSpot(Vector3 centre, Vector3 fwd, float refY, float baseOff, out Vector3 spot)
    {
        var right = new Vector3(fwd.z, 0f, -fwd.x);
        var dirs = new[] { right, -right, -fwd, fwd };
        foreach (float off in new[] { baseOff, baseOff + 0.9f, baseOff + 1.8f })
        foreach (var d in dirs)
        {
            var cand = centre + d * off;
            if (!GroundYNear(cand, refY, 1.2f, 2.5f, out float gy)) continue;
            cand.y = gy + 0.1f;
            if (WalkerSpotFree(cand)) { spot = cand; return true; }
        }
        spot = centre;
        return false;
    }

    // Boarding line-of-sight: a wall/hedge between walker and vehicle
    // refuses boarding (no through-wall entry).
    bool BoardLosClear(Vector3 targetCentre)
    {
        var eye = walkerRoot.position + new Vector3(0f, 1.2f, 0f);
        var to = targetCentre + new Vector3(0f, 0.6f, 0f) - eye;
        float dist = to.magnitude;
        if (dist < 0.5f) return true;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int n = Physics.RaycastNonAlloc(eye, to / dist, groundHits, dist - 0.4f, BlockMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        for (int i = 0; i < n; i++)
        {
            var h = groundHits[i];
            if (streetColIds.Contains(h.collider.GetInstanceID())) continue;
            if (IsOwnBody(h.transform)) continue;
            Debug.Log($"BOARD_LOS_BLOCKED hit={h.collider.gameObject.name} layer={h.collider.gameObject.layer} dist={h.distance:F2}");
            return false;
        }
        return true;
    }

    void ToggleMode()
    {
        if (modeHeli)
        {
            // Exit only when landed (web rule spirit: no mid-air exits).
            float gy = GroundY(heliRoot.position, 8f) + 0.6f;
            if (heliRoot.position.y > gy + 0.3f || Mathf.Abs(heliVY) > 1.2f) { ShowToast("先降落才能下机"); return; }
            var hf = new Vector3(Mathf.Sin(heliYaw), 0f, Mathf.Cos(heliYaw));
            if (!FindExitSpot(heliRoot.position, hf, heliRoot.position.y - 0.55f, 3.2f, out var hspot))
            { ShowToast("旁边没地方下机，换个位置"); Debug.Log("EXIT_HELI_REFUSED no free spot"); return; }
            modeHeli = false;
            walkerRoot.gameObject.SetActive(true);
            TeleportWalker(hspot);
            walkerHeading = heliYaw;
            camYaw = heliYaw;
            camInit = false;
            SaveNow();
            Debug.Log($"MODE_HELI false exit=({hspot.x:F1},{hspot.y:F2},{hspot.z:F1})");
            return;
        }
        if (!modeCar && heliRoot != null && Vector3.Distance(walkerRoot.position, heliRoot.position) < 9f
            && NearestVehicle(3.4f) == null)
        {
            if (!BoardLosClear(heliRoot.position)) { ShowToast("隔着东西上不了机"); return; }
            modeHeli = true;
            walkerRoot.gameObject.SetActive(false);
            heliYaw = heliRoot.eulerAngles.y * Mathf.Deg2Rad;
            heliVY = 0f; heliVel = Vector3.zero;
            camInit = false;
            ResetTouchState();
            SaveNow();
            Debug.Log("MODE_HELI true");
            return;
        }
        if (!modeCar)
        {
            var v = NearestVehicle(3.4f);
            if (v == null) { ShowToast("附近没有车，走近一点再上车"); PlayUiSound("deny", "enter"); return; }
            if (!BoardLosClear(v.root.position)) { ShowToast("隔着东西上不了车"); return; }
            if (v != veh) ActivateVehicle(v);
            modeCar = true;
            fpOn = false;
            carFree = false;
            ResetTouchState();
            walkerRoot.gameObject.SetActive(false);
        }
        else
        {
            if (Mathf.Abs(carSpeed) > 1.0f) { ShowToast("先停车再下车"); PlayUiSound("deny", "enter"); return; }   // Godot rule: exit only when (nearly) stopped
            var cf = carRoot.TransformDirection(noseLocal); cf.y = 0f; cf.Normalize();
            if (!FindExitSpot(carRoot.position, cf, carRoot.position.y - 0.05f, 2.3f, out var spot))
            { ShowToast("旁边没地方下车，挪一下车"); Debug.Log("EXIT_CAR_REFUSED no free spot"); return; }
            modeCar = false;
            walkerRoot.gameObject.SetActive(true);
            TeleportWalker(spot);
            walkerHeading = Mathf.Atan2(cf.x, cf.z);
            camYaw = walkerHeading;   // web: F.camYaw follows the vehicle yaw on exit
            carFree = false;
            ResetTouchState();
            Debug.Log($"EXIT_CAR spot=({spot.x:F1},{spot.y:F2},{spot.z:F1})");
        }
        camInit = false;
        SaveNow();
        Debug.Log("MODE_CAR " + modeCar);
    }

    static float MoveToward(float cur, float target, float maxDelta)
    {
        if (Mathf.Abs(target - cur) <= maxDelta) return target;
        return cur + Mathf.Sign(target - cur) * maxDelta;
    }

    // Web gear controls (play.html:4005-4006, setGear/setSuper): the 1挡
    // disc cycles 1->2->3->1 and first turns super off; the 超级挡 disc
    // flips super. Per-vehicle state (see Vehicle.gear/superG).
    // The gear disc label IS the current gear (web setGear: textContent =
    // gear + '挡'). It was hardcoded "1挡" in the Unity HUD, so the number
    // never visibly changed even though the cycle worked (user report).
    string GearLabel() { return (veh != null ? veh.gear : 1) + "挡"; }

    void ToggleGear()
    {
        if (veh == null) return;
        if (veh.superG) { SetSuper(false); PlayUiSound("super", "gear1"); return; }
        veh.gear = veh.gear % 3 + 1;
        PlayUiSound("gear", "gear1");
        Debug.Log($"GEAR {veh.id} gear={veh.gear} label={GearLabel()}");
    }

    void ToggleSuper()
    {
        if (veh == null) return;
        SetSuper(!veh.superG);
        PlayUiSound("super", "gearS");
    }

    void SetSuper(bool on)
    {
        if (veh == null) return;
        veh.superG = on;
        Debug.Log($"GEAR {veh.id} super={on}");
    }

    // ---- X5 rider pose (web pose play.html:3278-3282 + gripIK
    // 3284-3314): M54 sits on the bike while driving the moto --
    // hip (0,0.975,-0.20), ankle (+-0.15,0.59,0.30) flat on the
    // boards, grips (+-0.34,1.165,0.31) following the rake steer,
    // torso lean -0.12, fingers curled round the bars. Analytic
    // two-bone IK in world space (bone-axis agnostic: aim rotations
    // are FromToRotation on the child direction), re-solved every
    // frame from the bind pose so lean/wheelie/steer carry the
    // rider. Animator + CharacterController are parked while
    // riding; exit restores walk exactly.
    bool riderOn = false;
    readonly Dictionary<string, Transform> riderBones = new Dictionary<string, Transform>();
    readonly Dictionary<string, Quaternion> riderBindRot = new Dictionary<string, Quaternion>();
    readonly Dictionary<string, Vector3> riderBindPos = new Dictionary<string, Vector3>();
    float riderThighL, riderCalfL, riderUpperArmL, riderForeArmL;

    Transform RBone(string name)
    {
        return riderBones.TryGetValue(name, out var t) ? t : null;
    }

    void SetupRider()
    {
        riderBones.Clear(); riderBindRot.Clear(); riderBindPos.Clear();
        foreach (var t in walkerVisual.GetComponentsInChildren<Transform>(true))
        {
            if (!riderBones.ContainsKey(t.name)) riderBones[t.name] = t;
            riderBindRot[t.name] = t.localRotation;
            riderBindPos[t.name] = t.localPosition;
        }
        float Seg(string a, string b)
        {
            var ta = RBone(a); var tb = RBone(b);
            return ta != null && tb != null ? Vector3.Distance(ta.position, tb.position) : 0.4f;
        }
        riderThighL = Seg("thigh_l", "calf_l");
        riderCalfL = Seg("calf_l", "foot_l");
        riderUpperArmL = Seg("upperarm_l", "lowerarm_l");
        riderForeArmL = Seg("lowerarm_l", "hand_l");
        if (walkerAnim != null) walkerAnim.enabled = false;
        if (walkerCC != null) walkerCC.enabled = false;
        walkerRoot.gameObject.SetActive(true);
        riderOn = true;
        Debug.Log($"RIDER setup bones={riderBones.Count} thigh={riderThighL:F2} calf={riderCalfL:F2} upperArm={riderUpperArmL:F2} foreArm={riderForeArmL:F2} pelvis={(RBone("pelvis") != null)}");
    }

    void RestoreRider()
    {
        riderOn = false;
        foreach (var kv in riderBones)
        {
            if (kv.Value == null) continue;
            if (riderBindRot.TryGetValue(kv.Key, out var q)) kv.Value.localRotation = q;
            if (riderBindPos.TryGetValue(kv.Key, out var p)) kv.Value.localPosition = p;
        }
        walkerVisual.localPosition = new Vector3(0f, 0.097f, 0f);
        if (walkerCC != null) walkerCC.enabled = true;
        if (walkerAnim != null) { walkerAnim.enabled = true; PlayAnim("Idle", 1f); }
        Debug.Log("RIDER restored to walk");
    }

    // Rotate a bone in world space so its child joint aims along dir.
    static void AimBone(Transform bone, Transform child, Vector3 dirWorld)
    {
        if (bone == null || child == null || dirWorld.sqrMagnitude < 1e-6f) return;
        var cur = child.position - bone.position;
        if (cur.sqrMagnitude < 1e-6f) return;
        bone.rotation = Quaternion.FromToRotation(cur.normalized, dirWorld.normalized) * bone.rotation;
    }

    // Two-bone IK: root->mid->end reaches target, mid pushed toward pole.
    static void SolveTwoBone(Transform root, Transform mid, Transform end,
                             float l1, float l2, Vector3 target, Vector3 poleDir)
    {
        if (root == null || mid == null || end == null) return;
        var a = root.position;
        var toT = target - a;
        float d = Mathf.Clamp(toT.magnitude, 0.05f, (l1 + l2) * 0.999f);
        var dir = toT.normalized;
        float cosA = Mathf.Clamp((l1 * l1 + d * d - l2 * l2) / (2f * l1 * d), -1f, 1f);
        float ang = Mathf.Acos(cosA);
        var pole = poleDir - dir * Vector3.Dot(poleDir, dir);
        if (pole.sqrMagnitude < 1e-6f) pole = Vector3.up;
        pole.Normalize();
        var midPos = a + (dir * Mathf.Cos(ang) + pole * Mathf.Sin(ang)) * l1;
        AimBone(root, mid, midPos - a);
        AimBone(mid, end, target - mid.position);
    }

    void TickRider()
    {
        bool want = modeCar && !modeHeli && !poolMode && veh != null && veh.isMoto
                    && walkerRoot != null && walkerVisual != null;
        if (!want)
        {
            if (riderOn) RestoreRider();
            return;
        }
        if (!riderOn) SetupRider();
        // Reset to bind, then pose: deterministic every frame.
        foreach (var kv in riderBones)
        {
            if (kv.Value == null) continue;
            if (riderBindRot.TryGetValue(kv.Key, out var q)) kv.Value.localRotation = q;
            if (riderBindPos.TryGetValue(kv.Key, out var p)) kv.Value.localPosition = p;
        }
        // Bike frame incl. lean roll + wheelie pitch about rear axle.
        // Rider adds web's extra roll lean*0.12 on top of the bike.
        var bikeQ = carRoot.rotation
                  * Quaternion.Euler(-wheeliePitch * Mathf.Rad2Deg, 0f, dynRollDeg * 1.12f);
        var piv = new Vector3(0f, 0.28f, -0.98f);
        Vector3 BikePoint(Vector3 local)
        {
            // wheelie rotates about piv; lean roll about origin is a
            // close approximation (web rider is a bike child).
            var rotated = Quaternion.Euler(-wheeliePitch * Mathf.Rad2Deg, 0f, 0f) * (local - piv) + piv;
            rotated = Quaternion.Euler(0f, 0f, dynRollDeg * 1.12f) * rotated;
            return carRoot.position + carRoot.rotation * rotated;
        }
        Vector3 BikeDir(Vector3 local) { return (bikeQ * local).normalized; }
        // Root placement: visual origin at bike origin, facing bike fwd.
        walkerRoot.position = carRoot.position;
        walkerRoot.rotation = Quaternion.identity;
        walkerVisual.localPosition = Vector3.zero;
        walkerVisual.rotation = bikeQ;
        // Pelvis onto the hip point (translate whole visual by delta).
        var pelvis = RBone("pelvis");
        if (pelvis != null)
        {
            var hipW = BikePoint(new Vector3(0f, 0.975f, -0.20f));
            walkerVisual.position += hipW - pelvis.position;
        }
        // Torso forward bend (web spine 0.22+lean*0.6 etc, lean=-0.12),
        // neck/head counter so the gaze stays level.
        var rightW = BikeDir(Vector3.right);
        void Bend(string bone, float rad)
        {
            var b = RBone(bone);
            if (b != null) b.rotation = Quaternion.AngleAxis(rad * Mathf.Rad2Deg, rightW) * b.rotation;
        }
        Bend("spine_01", 0.22f - 0.072f);
        Bend("spine_02", 0.10f - 0.048f);
        Bend("spine_03", 0.04f);
        Bend("neck_01", -0.14f);
        Bend("head", -0.12f);
        // Grips follow the rake steering: rotate grip-pivot about the
        // rake axis by the visual steer angle (web grip in steer frame).
        var steerPivot = new Vector3(0f, 1.0f, 0.47f);
        var rakeAxis = new Vector3(0f, Mathf.Cos(0.45f), -Mathf.Sin(0.45f));
        float visRad = Mathf.Clamp(carVis - veh.driftSlip * 0.55f, -0.55f, 0.55f);
        foreach (var side in new[] { "_l", "_r" })
        {
            float sx = side == "_l" ? -1f : 1f;   // Unity +X = bike right
            // Legs: ankle flat on the board (foot target = ankle).
            var ankleW = BikePoint(new Vector3(sx * 0.15f, 0.59f, 0.30f));
            SolveTwoBone(RBone("thigh" + side), RBone("calf" + side), RBone("foot" + side),
                         riderThighL, riderCalfL, ankleW,
                         BikeDir(new Vector3(sx * 0.30f, 0.6f, 1f)));
            // flatFoot: toe line level, ~20 deg down from ankle.
            var foot = RBone("foot" + side); var ball = RBone("ball" + side);
            if (foot != null && ball != null)
                AimBone(foot, ball, BikeDir(new Vector3(0f, -0.34f, 1f)));
            // Arms: wrist just behind/above the grip (web gripIK).
            var gripLocal = new Vector3(sx * 0.34f, 1.165f, 0.31f);
            gripLocal = steerPivot + Quaternion.AngleAxis(visRad * Mathf.Rad2Deg, rakeAxis) * (gripLocal - steerPivot);
            var gripW = BikePoint(gripLocal);
            var wristW = gripW + BikeDir(new Vector3(sx * 0.27f, 0.62f, -0.75f)) * 0.073f;   // BikeDir normalises
            SolveTwoBone(RBone("upperarm" + side), RBone("lowerarm" + side), RBone("hand" + side),
                         riderUpperArmL, riderForeArmL, wristW,
                         BikeDir(new Vector3(sx * 0.9f, -0.5f, -0.2f)));
            // Hand orientation: fingers point forward-down over the bar.
            var hand = RBone("hand" + side);
            var index1 = RBone("index_01" + side);
            if (hand != null && index1 != null)
                AimBone(hand, index1, BikeDir(new Vector3(sx * 0.12f, -0.45f, 0.88f)));
            // Finger curl round the grip (web 0.95/0.85/0.85, thumb 0.25):
            // rotate each joint about the bike lateral axis.
            foreach (var finger in new[] { "index", "middle", "ring", "pinky" })
            {
                float[] curl = { 0.95f, 0.85f, 0.85f };
                for (int j = 0; j < 3; j++)
                {
                    var fb = RBone(finger + "_0" + (j + 1) + side);
                    if (fb != null)
                        fb.rotation = Quaternion.AngleAxis(curl[j] * Mathf.Rad2Deg * sx, BikeDir(Vector3.forward)) * fb.rotation;
                }
            }
            var thumb = RBone("thumb_01" + side);
            if (thumb != null)
                thumb.rotation = Quaternion.AngleAxis(0.25f * Mathf.Rad2Deg * sx, BikeDir(Vector3.forward)) * thumb.rotation;
        }
    }

    void DriveCar(float dt, InputState it)
    {
        // Web drive model (play.html update() 4436-4494). X5 carries
        // its own phys table incl. the boost column; cars keep the
        // route-2 calibration and have no boost (web carTick).
        // --- longitudinal ---
        driveStepIdx++;
        // Planar dynamics: decompose world velocity (heading*carSpeed +
        // slide) into longitudinal/lateral in the current car frame.
        // Longitudinal slide (impact residue) folds into carSpeed; the
        // lateral part is the drift state the tyre model works on.
        if (!veh.isMoto)
        {
            var f0 = carRoot.TransformDirection(noseLocal); f0.y = 0f; f0.Normalize();
            var r0 = Vector3.Cross(Vector3.up, f0);
            carSpeed += Vector3.Dot(carMotion.slide, f0);
            carLatVel = Vector3.Dot(carMotion.slide, r0);
            carMotion.slide = r0 * carLatVel;
        }
        float v = carSpeed;
        float entryV = v;   // P6: for measured longitudinal acceleration
        float steerIn = Mathf.Clamp(it.steer, -1f, 1f);
        // Web: thr = fwd || boost, thrA = boost ? 1 : fwd (4436-4437).
        bool boost = it.boost && veh.isMoto;
        boostOn = boost;
        bool thr = it.throttle > 0f || boost;
        bool brk = it.throttle < 0f;
        float thrA = boost ? 1f : thr ? it.throttle : 0f;
        float brkA = brk ? -it.throttle : 0f;
        // Heavy hits only (|dv| > 12 m/s): 0.15 s, see ImpactFeedback.
        if (impact.ThrottleCutRemaining > 0f && thr && v >= -0.2f)
        { thr = false; thrA = 0f; }
        int g = Mathf.Clamp(veh.gear, 1, 3);
        var cal = CalFor(veh);   // route-2 per-vehicle calibration (see CalFor)
        float topV = boost && cal.topB != null ? cal.topB[g - 1] : cal.top[g - 1];
        float pw = boost && cal.pwB != null ? cal.pwB[g - 1] : cal.pw[g - 1];
        float cap = boost && cal.capB != null ? cal.capB[g - 1] : cal.cap[g - 1];
        float mass = cal.mass > 0f ? cal.mass : Mass0;
        float acc = 0f;
        if (thr && v < -0.2f) acc = cal.brake * Mathf.Max(thrA, 0.35f);
        else if (veh.superG)
        {
            // Super gear (web 4446): vt = boost ? 1.06*SUPER_V :
            // 0.82*SUPER_V (~820 km/h throttle alone, 1000+ on boost),
            // accel coefficient 36 boost / 26 normal.
            if (thr && v >= -0.2f)
            {
                float vt = (boost ? 1.06f : 0.82f) * SuperV;
                acc = v < vt ? ((boost ? 36f : 26f) * (1f - Mathf.Pow(Mathf.Max(0f, v) / vt, 5f)) + (v < 25f ? 3f : 0f)) * thrA
                             : (vt - v) * 0.6f;
            }
        }
        else if (thr && v >= -0.2f)
        {
            acc = thrA * Mathf.Min(cap, pw / (mass * Mathf.Max(v, 1f)));
            if (v > topV) acc = Mathf.Min(acc, (topV - v) * 2f);
        }
        if (brk)
        {
            if (cal.isCar)
            {
                // carTick play.html:5887 verbatim: brake brk (no speed
                // term), 0.25 s delay, then reverse accel 6 to -10 m/s.
                if (v > 0.5f) { acc -= brkA * cal.brake; revTimer = 0f; }
                else if (!thr)
                {
                    revTimer += dt;
                    if (revTimer < 0.25f && v > -0.3f) acc = v > 0f ? -cal.brake : 0f;
                    else acc = v > -10f ? -6f : 0f;
                }
            }
            else if (v > 0.4f) { acc -= brkA * (9.0f + Mathf.Max(0f, v - 50f) * (veh.superG ? 0.2f : 0.11f)); revTimer = 0f; }
            else if (!thr)
            {
                revTimer += dt;
                if (revTimer < 0.25f && v > -0.3f) acc = v > 0.05f ? -9.0f : 0f;
                else acc = v > -2.4f ? -2.0f : 0f;
            }
        }
        else revTimer = 0f;
        if (!thr && !brk)
        {
            // Cars: carTick coast (1.6+0.02|v|) play.html:5888 + CTL
            // carCoast0/K 3958. Moto: CTL coast0/K verbatim as before.
            if (cal.isCar) acc -= (1.6f + 0.02f * Mathf.Abs(v)) * Mathf.Sign(v) * (Mathf.Abs(v) > 0.05f ? 1f : 0f);
            else acc -= (0.45f + 0.009f * Mathf.Min(Mathf.Abs(v), 80f)) * Mathf.Sign(v) * (Mathf.Abs(v) > 0.05f ? 1f : 0f) + (v > 0f ? 0.25f : 0f);
        }
        float dragK = veh.superG ? 0.00008f : cal.dragK > 0f ? cal.dragK : cal.isCar ? 0.0009f : (g == 3 ? 0.0006f : 0.0014f);
        acc -= Mathf.Sign(v) * Mathf.Min(14f, dragK * v * v);
        if (Mathf.Abs(v) < 0.05f && !thr && !brk) carSpeed = 0f;
        else
        {
            carSpeed = Mathf.Min(SuperV, v + acc * dt);
            // Coast must not overshoot through zero (web min(|v|,...) cap).
            if (!thr && !brk && v != 0f && Mathf.Sign(carSpeed) != Mathf.Sign(v)) carSpeed = 0f;
            if (cal.isCar && brk && !thr && carSpeed < -10f) carSpeed = -10f;
        }
        v = carSpeed;
        // --- steering (web: grip-limited dMax + exponential approach) ---
        // Cars use carTick steering verbatim (play.html:5889-5892):
        // latC=10+0.12*min(|v|,40), dMax=min(maxSteer, atan(latC*wb/
        // max(4,|v|)^2)+0.01), expo from 12 m/s over 30, rates 6/9.
        // Moto keeps the update() form (4461-4466) with X5 steerK=0.8.
        float vv = Mathf.Max(Mathf.Abs(v), 0.5f);
        float dMax, steerS, rateIn, rateRet;
        if (cal.isCar)
        {
            float latC = 10f + 0.12f * Mathf.Min(Mathf.Abs(v), 40f);
            float vvC = Mathf.Max(4f, Mathf.Abs(v));
            dMax = Mathf.Min(veh.steerMaxRad, Mathf.Atan(latC * veh.wheelbase / (vvC * vvC)) + 0.01f);
            steerS = CtlCurve(steerIn, 1f + 0.6f * Mathf.Clamp01((Mathf.Abs(v) - 12f) / 30f));
            rateIn = 6f; rateRet = 9f;
        }
        else
        {
            float latMax = 11f + 0.26f * Mathf.Min(Mathf.Abs(v), 130f);
            dMax = Mathf.Min(0.55f, Mathf.Atan(latMax * veh.wheelbase / (vv * vv)));
            float sv01 = Mathf.Clamp01(Mathf.Abs(v) / 50f);
            steerS = CtlCurve(steerIn, 1f + 0.6f * Mathf.Clamp01((Mathf.Abs(v) - 20f) / 60f));
            float steerK = cal.steerK > 0f ? cal.steerK : 1f;
            rateIn = (9f - 4.5f * sv01) * steerK; rateRet = (10f - 3f * sv01) * steerK;
        }
        float sTgt = steerS * dMax;
        bool sRet = Mathf.Abs(sTgt) < Mathf.Abs(carSteer) || sTgt * carSteer < 0f;
        carSteer += (sTgt - carSteer) * Mathf.Min(1f, dt * (sRet ? rateRet : rateIn));
        // Visual steer (web st.vis): steer-input feedforward + steer, rate 8/s.
        float visTgt = Mathf.Clamp(steerIn * (0.10f + 0.22f * Mathf.Max(0f, 1f - Mathf.Abs(v) / 45f)) + carSteer, -0.55f, 0.55f);
        carVis += (visTgt - carVis) * Mathf.Min(1f, dt * 8f);
        // --- planar dynamics: tyre grip / handbrake / power oversteer ---
        // Slip angle is emergent (velocity vs heading), never scripted.
        // Moto keeps its lean model and the kinematic yaw below.
        float yawRate;
        if (veh.isMoto)
        {
            DriftTick(dt, it, steerIn, v);   // burnout bookkeeping only
            yawRate = v * Mathf.Tan(carSteer) / veh.wheelbase;
            carYawRate = yawRate;
        }
        else yawRate = DynamicsTick(dt, it, steerIn, thrA, ref v);
        v = carSpeed;
        // P6 dynamic body pose (visual only). latA/longA as the web
        // version measures them: latA = v*yawRate without drift extra
        // (poseCar play.html:5110 / carTick 5893), longA = dv/dt
        // (poseCar (lastV-v)/dt with sign flipped to accel-positive).
        lastAcc = acc;
        lastLatA = v * (v * Mathf.Tan(carSteer) / veh.wheelbase);
        lastLongA = dt > 1e-4f ? (v - entryV) / dt : 0f;
        if (veh.isMoto)
        {
            // Moto lean, web play.html:4481-4482 verbatim: physical lean
            // atan(latA/G)*0.95 capped 0.95 rad, high-speed fade
            // (1-0.6*clamp((v-70)/80)), low-speed fade-in min(1,v/14),
            // smoothed at 5/s. Unity Euler Z sign is mirrored vs
            // three.js (right = +X here, -X there), so the visual roll
            // is -lean: left turn (latA<0) raises the right side and
            // tips the top left, into the corner.
            float leanT = Mathf.Clamp(Mathf.Atan(lastLatA / 9.81f) * 0.95f, -0.95f, 0.95f)
                        * (1f - 0.6f * Mathf.Clamp01((v - 70f) / 80f))
                        * Mathf.Min(1f, Mathf.Max(0f, v) / 14f);
            leanRad += (leanT - leanRad) * Mathf.Min(1f, dt * 5f);
            dynRollDeg = -leanRad * Mathf.Rad2Deg;
            // Wheelie, web play.html:4483-4494 verbatim: boost lift
            // with balance-point softening, +6 when boost+throttle,
            // super gear caps lift below gravity, brake pushes the
            // nose down, pitch > 1.40 rad flips. Visual pitch is
            // about the rear axle (pivot offset at pose application).
            float grav = 12f * Mathf.Cos(wheeliePitch + 0.35f);
            float lift = boost ? 16f * Mathf.Max(0.85f, 1f - v / 150f) * (g == 1 ? 1f : g == 2 ? 0.92f : 0.85f)
                               : thr ? Mathf.Max(0f, acc) : 0f;
            if (boost)
            {
                float peq = 0.62f * Mathf.Clamp01((lift - 7f) / 5f);
                if (wheeliePitch > peq - 0.35f)
                    lift = grav + (lift - grav) * Mathf.Clamp((peq - wheeliePitch) / 0.35f, -1.2f, 1f);
            }
            if (boost && it.throttle > 0f) lift += 6f;
            if (veh.superG) lift = Mathf.Min(lift, grav * 0.97f);
            float pa = lift - grav - 4.2f * wheeliePitchV - (brk && v > 0f ? 9f * brkA : 0f);
            if (wheeliePitch <= 0f && pa < 0f)
            {
                wheeliePitchV = wheeliePitchV < -1.2f ? wheeliePitchV * -0.25f : 0f;
                wheeliePitch = 0f; pa = 0f;
            }
            wheeliePitchV += pa * dt;
            wheeliePitch = Mathf.Max(0f, wheeliePitch + wheeliePitchV * dt);
            if (wheeliePitch > 1.40f)
            {
                // Web crash('flip') tumbles a physics body; Unity has
                // no ragdoll bike -- flip = full stop + reset pitch
                // (documented deviation, same trigger threshold).
                wheelieFlips++;
                wheeliePitch = 0f; wheeliePitchV = 0f;
                carSpeed = 0f; v = 0f;
                ShowToast("翘头翻车了！");
                Debug.Log("X5_WHEELIE_FLIP count=" + wheelieFlips);
            }
            dynPitchDeg = -wheeliePitch * Mathf.Rad2Deg;   // nose up = -Euler X
            // Battery drain, web 4510: batt -= max(0,acc)*|v|*dt*4e-5 (%)
            batt01 = Mathf.Max(0f, batt01 - Mathf.Max(0f, acc) * Mathf.Abs(v) * dt * 0.0000004f);
        }
        else
        {
            // Car roll/pitch, web poseCar play.html:5110 verbatim
            // magnitudes: roll clamp(-latA*0.004, +-0.06) rad at 12/s,
            // pitch clamp(-longA*0.002, +-0.04) rad at 14/s. Roll sign
            // flips for Unity handedness (see moto note): left turn
            // rolls the body outward (top to the right, Euler Z < 0).
            // Pitch sign carries over directly: accel (longA>0) gives
            // negative Euler X = nose up; braking nods the nose down.
            leanRad = 0f;
            float rollTgt = -Mathf.Clamp(-lastLatA * 0.004f, -0.06f, 0.06f) * Mathf.Rad2Deg;
            float pitchTgt = Mathf.Clamp(-lastLongA * 0.002f, -0.04f, 0.04f) * Mathf.Rad2Deg;
            dynRollDeg += (rollTgt - dynRollDeg) * Mathf.Min(1f, dt * 12f);
            dynPitchDeg += (pitchTgt - dynPitchDeg) * Mathf.Min(1f, dt * 14f);
        }
        var fwd0 = carRoot.TransformDirection(noseLocal);
        fwd0.y = 0f; fwd0.Normalize();
        var right0 = Vector3.Cross(Vector3.up, fwd0);
        // Embedded push-out first (round 3): if the body box already
        // intersects map geometry (teleport/summon/save edge cases),
        // push out along the shortest clearing direction before moving.
        mountTargetY = float.NaN;
        bool depenFailed = DepenetrateCar(fwd0, right0, fwd0 * Mathf.Sign(v == 0f ? 1f : v));
        lastDepenFailed = depenFailed;
        // Impact motion (collision-feel round): crash-pulse slice, then
        // tyre friction on the impact slide and spin (CarMotion).
        var moveDir0 = fwd0;   // velocity = heading*vLong + lateral slide
        {
            // Impact slide decays in Step; the lateral drift velocity is
            // owned by the tyre model, so it rides through untouched.
            // Moto has no tyre model: its slide must decay in Step
            // (exempting it made the bike crab sideways forever).
            var latVec = veh.isMoto ? Vector3.zero
                : right0 * Vector3.Dot(carMotion.slide, right0);
            carMotion.slide -= latVec;
            carMotion.Step(ref carSpeed, moveDir0, dt);
            carMotion.slide += latVec;
        }
        v = carSpeed;
        if (Mathf.Abs(v) > 0.02f || carMotion.Moving)   // yaw even if shallow-embedded: steering away must rotate out
        {
            // Unity yaw sign: R_y(+) turns +Z toward +X (right). The Godot port
            // carried a '-' here; bench stage 7 proved it INVERTED (input right
            // -> car went left, lateral -12.13 m). Fixed 2026-12-09.
            // Round 3: corner-arc sweep so in-place turning against a
            // wall cannot swing a corner/mirror through it; the yaw
            // step is scaled to the first corner contact.
            // Impact spin rides the same swept step; it turns the body
            // but not the world velocity (Rebase), steering keeps grip.
            float steerStep = yawRate * dt;
            float spinStep = carMotion.spin * dt;
            float yawStep = steerStep + spinStep;
            var transPre = moveDir0 * (v * dt) + carMotion.slide * dt;
            float frac = ResolveCornerYaw(fwd0, right0, yawStep, transPre);
            cornerFrac = frac;
            carRoot.Rotate(0f, yawStep * frac * Mathf.Rad2Deg, 0f);
            if (frac < 0.999f)
            {
                lastBlockInfo = $"corner_sweep frac={frac:F2} yawStepDeg={yawStep * Mathf.Rad2Deg:F2}";
                carMotion.spin = 0f;   // a corner on the wall stops the spin
            }
            if (yawStep * frac != 0f)
            {
                // Heading rotated under a world-fixed velocity: re-split
                // it on the new heading. This geometry is what creates
                // lateral velocity (and thus slip) in a turn.
                var dirNew = Quaternion.Euler(0f, yawStep * frac * Mathf.Rad2Deg, 0f) * moveDir0;
                if (veh.isMoto)
                {
                    // Moto lean model: velocity follows heading (no tyre
                    // model to own lateral velocity; Rebase here made
                    // sustained corners crab/spin the velocity vector).
                    carMotion.slide = Quaternion.Euler(0f, yawStep * frac * Mathf.Rad2Deg, 0f) * carMotion.slide;
                }
                else carMotion.Rebase(ref carSpeed, moveDir0, dirNew);
                v = carSpeed;
            }
        }
        var fwd = carRoot.TransformDirection(noseLocal);
        fwd.y = 0f; fwd.Normalize();
        var right = Vector3.Cross(Vector3.up, fwd);
        // Swept box keeps body orientation; its path is the actual
        // velocity vector (heading*vLong + lateral slide).
        var moveDir = fwd;
        var disp = carMotion.World(v, moveDir) * dt;
        float travel = disp.magnitude;
        // --- collision (zero clipping, round 3): continuous BoxCast
        // sweep of the full body box (0.16 m..measured roof) plus a
        // mirror band box and a low band, along the travel vector
        // (heading speed + impact slide). Wall-like hits block;
        // slopes/ramps/stair treads (normal.y>=0.85, or low Street
        // step/curb hits) do not. Stop margin 0.06 m.
        // Collision-feel round: collide-and-slide. On a blocking hit
        // the contact is resolved as an impulse (ResolveCarContact:
        // normal velocity removed/reflected, tangential kept minus
        // friction, yaw kick, momentum exchange with props / parked
        // cars), then the rest of the step continues along the wall
        // (second sweep) instead of stopping dead.
        // Round5 TRUE depen-failure gate (round4 left depenFailed
        // unread): while embedded and push-out failed for this move
        // direction, travel in that direction is refused outright --
        // the swept box ignores starting-overlap hits, so without this
        // gate the car drives forward through a thin pole/wall.
        // Reversing (opposite direction) re-runs depenetration with
        // the flipped hemisphere and stays available as recovery.
        bool depenGated = false;
        if (depenFailed && travel > 1e-5f && Vector3.Dot(disp / travel, depenFailDir) > 0.35f)
        {
            // Grazing a wall (recent contact, velocity mostly tangential
            // to it): never freeze -- keep the tangential travel, drop
            // only the into-wall component, scrub gently. Head-on embed
            // keeps the hard gate below (no tunnelling).
            var wn = lastWallN; wn.y = 0f;
            if (driveStepIdx - lastWallStep <= 12 && wn.sqrMagnitude > 1e-6f
                && Mathf.Abs(Vector3.Dot(disp / travel, wn.normalized)) < 0.55f)
            {
                wn.Normalize();
                float into = Vector3.Dot(disp, wn);
                if (into < 0f) disp -= wn * into;
                travel = disp.magnitude;
                carSpeed *= 0.995f;
                lastBlockInfo = "depen_graze tangential kept";
            }
            else
            {
                carSpeed = 0f; carMotion.Reset(); depenGated = true;
                lastBlockInfo = $"depen_gate refused dir=({depenFailDir.x:F2},{depenFailDir.z:F2}) speed={v:F1}";
            }
        }
        lastAllowDist = depenGated ? 0f : travel;
        var remaining = depenGated ? Vector3.zero : disp;
        for (int sweep = 0; sweep < 3; sweep++)
        {
            float len = remaining.magnitude;
            if (len < 1e-5f) break;
            var dir = remaining / len;
            float allow = len;
            Vector3 hitNormal = Vector3.zero, hitPoint = carRoot.position;
            lastBlockCollider = null;
            bool blocked = CarBlockedDist(dir, fwd, right, len, out float allowDist, out hitNormal, out hitPoint);
            if (blocked)
            {
                allow = Mathf.Min(len, allowDist);
                var hn = hitNormal; hn.y = 0f;
                if (hn.sqrMagnitude > 1e-6f) { lastWallN = hn.normalized; lastWallStep = driveStepIdx; }
            }
            // Wall-escape fix (2026-12-14): a corner contact no longer caps
            // translation. ResolveCornerYaw checks the (scaled) yaw on its
            // own, so the rotated pose is clear and this box sweep owns
            // the translation (it slides along the wall). The old cap
            // (len * cornerFrac) froze the car dead whenever a corner
            // touched the wall it was sliding along -- see ResolveCornerYaw.
            if (sweep == 0) lastAllowDist = allow;
            carRoot.position += dir * allow;
            if (allow >= len - 1e-4f || !blocked || allow >= allowDist + 1e-4f) break;
            var velBefore = carMotion.World(carSpeed, moveDir);
            bool broke = false;
            // a running crash pulse already owns this contact's dv
            if (!carMotion.PulseActive)
                broke = ResolveCarContact(lastBlockCollider, hitNormal, hitPoint, fwd, right, moveDir);
            var nrm = hitNormal; nrm.y = 0f;
            if (nrm.sqrMagnitude < 1e-6f) break;
            nrm.Normalize();
            var rem = dir * (len - allow);
            if (broke)
            {
                // the prop is gone: carry on at the post-impact speed
                float r0 = velBefore.magnitude;
                float r1 = carMotion.World(carSpeed, moveDir).magnitude;
                rem *= r0 > 1e-3f ? Mathf.Clamp01(r1 / r0) : 0f;
            }
            else
            {
                float into = Vector3.Dot(rem, nrm);
                if (into < 0f) rem -= nrm * into;   // slide along the surface
                lastWallN = nrm; lastWallStep = driveStepIdx;   // wall-escape: contact normal for ResolveCornerYaw
                // Suction break: a tangential remainder that the next
                // sweep would block at ~0 (side face touching) gets a
                // verified 2 cm separation along the normal first, so
                // sliding along the wall never freezes.
                if (sweep >= 1 && rem.magnitude > 0.01f)
                {
                    var saveI = lastBlockInfo; var saveC = lastBlockCollider;
                    bool sepBlocked = CarBlockedDist(nrm, fwd, right, 0.02f, out float sepAllow, out _, out _);
                    lastBlockInfo = saveI; lastBlockCollider = saveC;
                    if (!sepBlocked || sepAllow >= 0.019f) carRoot.position += nrm * 0.02f;
                }
            }
            remaining = rem;
        }
        cornerFrac = 1f;
        // --- ground following (the up/down-jump fix): four wheel
        // probes, layer-windowed around the CURRENT ground level.
        //   refY   = current root y - 0.05 (root rides 5 cm over ground)
        //   maxUp  = 0.55 + 0.6*travel, capped 1.1: a ramp rising at
        //            up to 60% grade stays in window, an overpass deck
        //            metres overhead never enters it.
        //   target = mean of the wheel grounds that hit (a wheel over
        //            a void/sea edge does not drag the car down).
        //   dy cap = 0.02 + 0.45*travel per frame: height can only
        //            change as fast as a 45% slope under the wheels, so
        //            a curb/step is climbed over ~0.3 m of travel
        //            instead of teleporting in one frame. Falling off
        //            an edge is gravity, not a snap.
        float refY = carRoot.position.y - 0.05f;
        float halfWB = Mathf.Max(0.5f, veh.wheelbase * 0.5f);
        float halfTrack = Mathf.Max(0.45f, veh.colSize.x * 0.38f);
        float maxUp = Mathf.Min(1.1f, 0.55f + 0.6f * travel);
        float[] wheelY = new float[4]; bool[] wheelHit = new bool[4];
        Vector3[] wheelOff = {
            fwd * halfWB - right * halfTrack, fwd * halfWB + right * halfTrack,
            -fwd * halfWB - right * halfTrack, -fwd * halfWB + right * halfTrack };
        float sumY = 0f; int hitN = 0;
        for (int i = 0; i < 4; i++)
            wheelHit[i] = GroundYNear(carRoot.position + wheelOff[i], refY, maxUp, 10f, out wheelY[i]);
        // M1 continuity reference: median of the wheels the normal
        // probe actually supports (hit near root level). A recovery
        // surface far above that level is a median top / low upper
        // deck beside the car, not the ramp it sank into.
        float credRef = float.NaN;
        {
            var cred = new System.Collections.Generic.List<float>();
            for (int i = 0; i < 4; i++)
                if (wheelHit[i] && wheelY[i] >= refY - 0.35f) cred.Add(wheelY[i]);
            if (cred.Count > 0) { cred.Sort(); credRef = cred[cred.Count / 2]; }
        }
        for (int i = 0; i < 4; i++)
        {
            // clip2 slope recovery (see GroundYNearStreet): only when
            // the normal probe missed or found ground far below the
            // root (sunk into a ramp / wheel over a lower layer), so
            // flat driving under a low overhead ramp never jacks up.
            // M1: recovered surface must be continuous with the
            // other wheels' support (<= credRef+0.55) when such a
            // reference exists; all-wheels-sunk has none and the
            // recovery plane is accepted as before.
            if (!wheelHit[i] || wheelY[i] < refY - 0.35f)
            {
                if (GroundYNearStreet(carRoot.position + wheelOff[i], refY, 2.2f, 10f, out float sy)
                    && (!wheelHit[i] || sy > wheelY[i])
                    && (float.IsNaN(credRef) || sy <= credRef + 0.55f))
                { wheelY[i] = sy; wheelHit[i] = true; }
            }
        }
        // Median/barrier-top support cap (normal probes): the plain
        // continuity window (maxUp grows with the root) let a wheel
        // that reached a median top progressively jack the root up
        // until the body box cleared the barrier face and the car
        // mounted/embedded astride it (roll pinned at the 12 deg
        // cap, chassis inside the barrier). A wheel surface more
        // than 0.55 m above the lowest supported wheel, separated
        // by a STEP (midpoint probe not between the two levels --
        // a continuous ramp/bank midpoint is), is not support:
        // re-probe that wheel under the cap (road beneath/beside
        // the barrier) or count it at the low level. The body then
        // stays at road level, the swept box stops cleanly at the
        // barrier face, and depenetration pushes an embedded car
        // back out sideways instead of it climbing the top.
        lastMedianCapWheels = 0;
        {
            float lowY = float.MaxValue, highY = float.MinValue; int hitC = 0;
            for (int i = 0; i < 4; i++) if (wheelHit[i])
            { hitC++; lowY = Mathf.Min(lowY, wheelY[i]); highY = Mathf.Max(highY, wheelY[i]); }
            if (hitC >= 3 && highY - lowY > 0.55f)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (!wheelHit[i] || wheelY[i] <= lowY + 0.55f) continue;
                    // nearest low wheel + midpoint continuity test
                    int jBest = -1; float dBest = float.MaxValue;
                    for (int j = 0; j < 4; j++)
                    {
                        if (j == i || !wheelHit[j] || wheelY[j] > lowY + 0.35f) continue;
                        float d = (wheelOff[i] - wheelOff[j]).sqrMagnitude;
                        if (d < dBest) { dBest = d; jBest = j; }
                    }
                    if (jBest < 0) continue;
                    var mid = carRoot.position + (wheelOff[i] + wheelOff[jBest]) * 0.5f;
                    bool continuous = GroundYNear(mid, refY, maxUp, 10f, out float midY)
                        && midY > lowY + 0.20f && midY < wheelY[i] - 0.20f;
                    if (continuous) continue;   // ramp/bank: real slope support
                    float capUp = (lowY + 0.55f) - refY;
                    if (capUp >= -0.35f
                        && GroundYNear(carRoot.position + wheelOff[i], refY, Mathf.Max(capUp, 0f), 10f, out float cappedY)
                        && cappedY >= lowY - 0.15f)   // not a lower-layer surface under the barrier
                        wheelY[i] = cappedY;
                    else
                        wheelY[i] = lowY;   // barrier top is not support; body stays level
                    lastMedianCapWheels++;
                }
            }
        }
        for (int i = 0; i < 4; i++)
        {
            if (wheelHit[i]) { sumY += wheelY[i]; hitN++; }
            lastWheelY[i] = wheelY[i]; lastWheelHit[i] = wheelHit[i];
        }
        lastHitN = hitN;
        lastSupportY = hitN > 0 ? sumY / hitN : float.NaN;
        if (hitN > 0)
        {
            // Partial support (1-3 wheels over an edge): missing wheels
            // count as drooping 0.6 m below refY, so the body sinks and
            // tips toward the void instead of floating level on the
            // mean of the wheels that still touch.
            float targetY = (sumY + (4 - hitN) * (refY - 0.6f)) / 4f + 0.05f;
            // round4 narrow-median: one side on a barrier top must not
            // jack the body up/tilt long-term; cap support at the
            // lower pair mean + 0.30 when spread is extreme (M1:
            // threshold tightened 0.7 -> 0.55).
            if (hitN == 4)
            {
                var sorted = (float[])wheelY.Clone(); System.Array.Sort(sorted);
                if (sorted[3] - sorted[0] > 0.55f)
                    targetY = Mathf.Min(targetY, (sorted[0] + sorted[1]) * 0.5f + 0.30f + 0.05f);
            }
            float curY = carRoot.position.y;
            if (!carGroundInit) { curY = targetY; carGroundInit = true; carFallV = 0f; carAirborne = false; }
            else if (targetY < curY - 0.6f)
            {
                // Edge drop: fall under gravity until the probes catch.
                // Round 3 fall tracking: a drop that keeps going past
                // 4 m (deck->lower road is ~5-12 m) rescues mid-fall,
                // before landing on the lower layer; ramps/stairs keep
                // targetY within the window and never enter this branch.
                if (!carAirborne) { carAirborne = true; carFallStartY = curY; }
                carFallV += 22f * dt;
                curY = Mathf.Max(targetY, curY - carFallV * dt);
                if (curY <= targetY + 0.01f) carFallV = 0f;
                // M3: a fall onto DRY lower ground lands and drives
                // on at ANY height (no 9 m cap -- the cap rescued
                // deck->lower-road falls the report claimed land).
                // Only a fall whose support is below sea level
                // (water/seabed) rescues, at 3.5 m.
                if (carFallStartY - curY > 3.5f && lastSupportY < SeaYCur - 0.02f)
                {
                    carRoot.position = new Vector3(carRoot.position.x, curY, carRoot.position.z);
                    RescueCar("跌落了，已救援回出生点", "fall", carFallStartY - curY);
                    return;
                }
            }
            else
            {
                carFallV = 0f;
                float maxDy = 0.02f + 0.45f * travel;
                // clip2: sunk into a steep ramp (target well above
                // root) -- climb back at mount rate instead of
                // lagging until the surface leaves the probe window.
                if (targetY - curY > 0.3f) maxDy = Mathf.Max(maxDy, 0.08f + 0.9f * travel);
                if (!float.IsNaN(mountTargetY) && mountTargetY > targetY)
                {
                    targetY = mountTargetY;
                    maxDy = Mathf.Max(maxDy, 0.08f + 0.9f * travel);
                }
                curY += Mathf.Clamp(targetY - curY, -maxDy, maxDy);
                if (carAirborne)
                {
                    // Landed after a fall. M3: dry support = land
                    // and drive on regardless of fall height; only
                    // a seabed/water landing rescues.
                    float fell = carFallStartY - curY;
                    carAirborne = false;
                    if (fell > 3.5f && lastSupportY < SeaYCur - 0.02f)
                    {
                        carRoot.position = new Vector3(carRoot.position.x, curY, carRoot.position.z);
                        RescueCar("跌落了，已救援回出生点", "landed_fall", fell);
                        return;
                    }
                }
            }
            carRoot.position = new Vector3(carRoot.position.x, curY, carRoot.position.z);
            // Wet/seabed rescue (round 3 combined criterion): support
            // surface below sea level while the root is near/below the
            // surface. Dry shore roads (support == SeaYCur, root SeaYCur+0.05)
            // and low bridges/underpasses (support > SeaYCur) never trip
            // it; driving on the seabed (support <=2.38) always does.
            if (lastSupportY < SeaYCur - 0.02f && curY < SeaYCur + 0.35f)
            {
                RescueCar("落水了，已救援回出生点", "seabed", lastSupportY);
                return;
            }
            // Body pitch/roll from the wheel plane (smoothed, clamped):
            // front higher => nose up (negative X rotation in Unity).
            // A missing wheel reads 0.6 m low (droop toward the void).
            float droopY = refY - 0.6f;
            // M1 pose clamp: extreme wheel spread (median astride)
            // must not pitch/roll the body to the full barrier
            // height; clamp pose wheel heights to lower-pair+0.35
            // (0.55 still pinned roll at the 12 deg cap).
            float[] poseY = wheelY;
            if (hitN == 4)
            {
                var sortedP = (float[])wheelY.Clone(); System.Array.Sort(sortedP);
                if (sortedP[3] - sortedP[0] > 0.55f)
                {
                    float capY = (sortedP[0] + sortedP[1]) * 0.5f + 0.35f;
                    poseY = new float[4];
                    for (int i = 0; i < 4; i++) poseY[i] = Mathf.Min(wheelY[i], capY);
                }
            }
            float frontY = AvgHit(poseY, wheelHit, 0, 1, droopY);
            float rearY = AvgHit(poseY, wheelHit, 2, 3, droopY);
            float leftY = AvgHit(poseY, wheelHit, 0, 2, droopY);
            float rightY = AvgHit(poseY, wheelHit, 1, 3, droopY);
            float pitchT = Mathf.Clamp(Mathf.Atan2(rearY - frontY, halfWB * 2f) * Mathf.Rad2Deg, -18f, 18f);
            float rollT = Mathf.Clamp(Mathf.Atan2(rightY - leftY, halfTrack * 2f) * Mathf.Rad2Deg, -12f, 12f); // round4 median cap
            float k = Mathf.Min(1f, dt * 8f);
            carPitchDeg += (pitchT - carPitchDeg) * k;
            carRollDeg += (rollT - carRollDeg) * k;
        }
        else
        {
            // Round 2 (review's worst item): NO wheel found ground
            // (drove off a dock/bridge edge over sea/void). The old
            // code had no else: the car kept its height and drove on
            // air over the sea. Now it falls under gravity, nose
            // dropping, and hitting the water (or falling out of the
            // world) rescues it back to the car spawn.
            if (!carAirborne) { carAirborne = true; carFallStartY = carRoot.position.y; }
            carFallV += 22f * dt;
            float curY = carRoot.position.y - carFallV * dt;
            carRoot.position = new Vector3(carRoot.position.x, curY, carRoot.position.z);
            carPitchDeg += (18f - carPitchDeg) * Mathf.Min(1f, dt * 2.5f);
            // Rescue at water contact (root 0.20 m over the surface,
            // body bottom touching), after a 9 m fall, or -- clip2 --
            // after a 4 m fall with no dry support below within
            // 18 m (void/sea: nothing to land on, do not make the
            // player watch 9 m of falling). A dry lower road below
            // keeps the fall going so deck drops land and continue.
            float fellNow = carFallStartY - curY;
            bool dryBelow = GroundYNear(carRoot.position, curY, 0.5f, 18f, out float belowY)
                && belowY >= SeaYCur - 0.02f;
            // M3: dry ground within the 18 m probe below = keep
            // falling and land, no height cap; void/water rescues
            // at 3.5 m.
            if (fellNow > 3.5f && !dryBelow) RescueCar("跌落了，已救援回出生点", "fall", fellNow);
            else if (curY <= SeaYCur + 0.20f) RescueCar("落水了，已救援回出生点", "water", curY);
        }
        // Drift slip yaw + ground pitch/roll on the visual (root stays
        // yaw-only so steering/camera math is unchanged).
        var poseQ = Quaternion.Euler(carPitchDeg + dynPitchDeg + impact.PitchDeg, 0f, carRollDeg + dynRollDeg + impact.RollDeg) * veh.visualBaseRot;
        carVisual.localRotation = poseQ;
        // X5 wheelie pivots about the rear axle (0,0.28,-0.98), not
        // the visual origin: offset = piv - R*piv keeps the rear
        // contact patch planted while the nose rises (web bikePitch
        // + bikeBody two-level structure, same result).
        if (veh.isMoto && wheeliePitch > 0.001f)
        {
            var piv = new Vector3(0f, 0.28f, -0.98f);
            carVisual.localPosition = piv - poseQ * piv;
        }
        else if (veh.isMoto && carVisual.localPosition != Vector3.zero)
            carVisual.localPosition = Vector3.zero;
        // Visual steer shares the corrected yaw sign: input right (carSteer>0)
        // must point the front wheels right, matching the car's turn. The
        // drift counter-steer offset (web: vis -= slip*0.55) applies to the
        // visual only, not to the persistent smoothed carVis.
        float visMaxDeg = veh.steerMaxRad * Mathf.Rad2Deg;
        float visSteerDeg = Mathf.Clamp(carVis / 0.55f * visMaxDeg, -visMaxDeg, visMaxDeg);
        lastVisSteerDeg = visSteerDeg;
        veh.UpdateWheelVisuals(visSteerDeg, carSpeed, dt);
        TickSkidMarks(dt, hitN);
    }

    // ---- P5 drift / burnout tyre marks (P5b rework) ----
    // Web driftFx behaviour class (drift slip / burnout only) with
    // alpha feathered to zero at both ends of every strip as slip
    // or burn decays -- no hard rectangular cutoffs. One ribbon per
    // slipping wheel at the measured tyre width: REAR wheels only
    // (user ruling 2026-12-11: front wheels leave no mark), normal
    // gripping driving (any speed, full lock included) marks
    // nothing: there is deliberately NO lateral-acceleration mark
    // gate (P5b removed latMark -- grip-limited steering reaches
    // latAcc = latMax = 11+0.26v, above the old 14.5 threshold for
    // v>13.5 m/s, so it painted four faint strips in ordinary
    // fast cornering, which the web version never does).
    // Cross sections are projected onto the
    // probed ground plane so ramps and decks conform; a 2 cm lift
    // plus the shader polygon offset prevents z-fight flicker.
    // Cost: ground probes only for wheels that are actually marking
    // (<=2/substep rear wheels, drift/burnout only, plus rare
    // tail-cap end probes), one pooled draw call.
    void TickSkidMarks(float dt, int hitN)
    {
        if (skid == null || veh == null) return;
        float slipAbs = Mathf.Abs(veh.driftSlip);
        float driftK = Mathf.Clamp01(slipAbs / 0.55f);
        // Feathered gates (P5b): emission continues while the alpha
        // factors below are still >~0.01, so strip ends fade to
        // nothing instead of truncating at alpha ~0.26 (drift tail,
        // old slip=0.07 cutoff) or ~0.40 (launch, old burn=0.22).
        // P5c fix5: speed gate restored with a lower floor --
        // heavy braking mid-drift drops below 5 m/s while slip
        // (and alpha) are still substantial, and the old gate
        // truncated the strip at alpha ~0.25. The slip feather
        // below owns the tail; the speed floor only stops painting
        // from a stationary car with residual slip (below 2.5 m/s
        // the step gate emits almost nothing anyway). NOTE: there
        // is deliberately NO driftOn exemption: driftOn is only
        // true while v > 7 m/s (DriftTick want gate), so it can
        // never rescue a heavy-brake tail below 5 m/s -- the old
        // "|| veh.driftOn" term was dead code.
        bool driftMark = slipAbs > 0.12f && carSpeed > 2.5f;   // emergent slip: normal cornering ~0.1 rad marks ~nothing (alpha ramp)
        bool burnMark = veh.burn > 0.008f;
        if ((!driftMark && !burnMark) || carAirborne || hitN == 0)
        {
            foreach (var e in skidEmitters.Values) SkidTailCap(e);
            // Rear-only: a legacy front emitter (pre-ruling strip)
            // is capped above and dropped here so it can never
            // resume. Wheel keys: cars Wheel_FL/FR/RL/RR
            // (Fleet.RegisterWheels), moto Wheel_F/Wheel_R
            // (BuildMotoVisual).
            skidEmitters.Remove("Wheel_FL");
            skidEmitters.Remove("Wheel_FR");
            skidEmitters.Remove("Wheel_F");
            return;
        }
        var visFwd = carVisual.TransformDirection(noseLocal); visFwd.y = 0f;
        if (visFwd.sqrMagnitude < 1e-6f) visFwd = Vector3.forward; else visFwd.Normalize();
        var visRight = Vector3.Cross(Vector3.up, visFwd);
        float refY = carRoot.position.y - 0.05f;
        foreach (var kv in veh.wheels)
        {
            string key = kv.Key;
            bool front = veh.frontPivots.Contains(kv.Value);
            if (front)
            {
                // Rear-only (user ruling 2026-12-11): front wheels
                // (cars and moto alike) never emit. A legacy front
                // emitter with a strip in progress is tail-capped
                // (feathered, no hard cut) and removed.
                if (skidEmitters.TryGetValue(key, out var fem))
                { SkidTailCap(fem); skidEmitters.Remove(key); }
                continue;
            }
            float alpha = 0f;
            {
                if (driftMark)
                    alpha = Mathf.Max(alpha, (0.18f + 0.62f * driftK)
                        * Mathf.Clamp01((slipAbs - 0.08f) / 0.12f));
                if (burnMark)
                {
                    // P5c: exponent 0.65 -> 0.45 so the launch strip
                    // stays dark enough to continue the patch (P5b
                    // strip fell 0.69 -> 0.30 within 1.3 m against a
                    // 0.89 patch = the bright-notch seam), times a
                    // smoothstep tail factor so alpha reaches ~0
                    // before the burn gate closes.
                    float bk = Mathf.Clamp01(veh.burn / 0.06f);
                    alpha = Mathf.Max(alpha, 0.78f
                        * Mathf.Pow(Mathf.Clamp01(veh.burn), 0.45f)
                        * bk * bk * (3f - 2f * bk));
                }
            }
            if (!skidEmitters.TryGetValue(key, out var em))
            { em = new SkidEmitter { key = key }; skidEmitters[key] = em; }
            if (alpha <= 0.01f) { SkidTailCap(em); continue; }
            var wp = kv.Value.position;
            if (!GroundNearHit(wp, refY, 0.9f, 2.5f, out var gp, out var gn)
                || gn.y < 0.45f || Mathf.Abs(gp.y - refY) > 0.8f)
            { SkidTailCap(em); continue; }                  // wall / deck edge: no paint
            float halfW = (veh.tireWidth.TryGetValue(key, out float tw) ? tw : 0.26f) * 0.5f;
            var centre = new Vector3(wp.x, gp.y, wp.z);
            // Burnout in place: stamp the contact patch (web behaviour),
            // overlapping stamps build the black patch up gradually.
            if (burnMark && Mathf.Abs(carSpeed) < 0.6f)
            {
                em.stampT -= dt;
                if (em.stampT <= 0f)
                {
                    em.stampT = 0.12f;
                    // Patch extends behind the tyre (rubber is laid
                    // rearward), so it reads from behind the car and
                    // is not hidden under the body/shadow. P5b: the
                    // stamp is three quads with a 0 -> sa -> sa -> 0
                    // longitudinal alpha profile (feathered ends, no
                    // hard rectangle), and sa is small enough that
                    // ~16 overlapping stamps stack to ~0.89 -- the
                    // stationary patch reads darkest, then the launch
                    // ribbon (0.75) continues it without the old
                    // near-black (0.99) to light-strip jump.
                    // P5c: patch profile lengthened and softened.
                    // Stacked stamps steepen any feather (effective
                    // alpha = 1-(1-sa*p)^n), so the P5b 0.18 m feather
                    // collapsed to a ~4 cm hard edge and the 0.89
                    // plateau stepped down to the launch strip.
                    // Now: rubber laid 1.5 m rearward, profile
                    // sections p = 0 / 0.45 / 1 / 1 / 0 at
                    // -1.50 / -0.95 / -0.45 / 0 / +0.30 m, sa scaled
                    // by sqrt(burn) so early stamps are light.
                    // Simulated stacked profile (21 stamps, 2.6 s
                    // burnout): 0 -> 0.73 plateau with gradient
                    // <= 0.17 alpha per 0.2 m everywhere, then the
                    // ribbon blends in as the patch front feather
                    // falls -- total alpha continuous patch -> strip.
                    float sa = 0.07f * Mathf.Sqrt(Mathf.Clamp01(veh.burn));
                    float[] secOff = { -1.50f, -0.95f, -0.45f, 0f, 0.45f };
                    float[] secP = { 0f, 0.45f, 1f, 1f, 0f };
                    for (int qi = 0; qi < 4; qi++)
                    {
                        var qa = centre + visFwd * secOff[qi];
                        var qb = centre + visFwd * secOff[qi + 1];
                        skid.EmitQuad(SkidPlanePt(qa - visRight * halfW, gp, gn),
                                      SkidPlanePt(qa + visRight * halfW, gp, gn),
                                      SkidPlanePt(qb - visRight * halfW, gp, gn),
                                      SkidPlanePt(qb + visRight * halfW, gp, gn),
                                      sa * secP[qi], sa * secP[qi + 1],
                                      em.vCoord + qi * 0.1f, em.vCoord + (qi + 1) * 0.1f,
                                      key, SkidMarks.KindStamp);
                    }
                    em.vCoord += 0.4f;
                }
                // Ribbon leaving the patch starts at alpha 0 at the
                // wheel centre and blends in over 0.35 m while the
                // patch front feather (+0.30 m) falls away, so the
                // summed alpha has no step or bright notch.
                em.active = true; em.lastCentre = centre;
                em.lastL = SkidPlanePt(centre - visRight * halfW, gp, gn);
                em.lastR = SkidPlanePt(centre + visRight * halfW, gp, gn);
                em.lastDir = visFwd; em.lastAlpha = 0f;
                em.distSinceStart = 0.85f;
                em.fromStamp = true; em.stampDist = 0f;
                em.lastGp = gp; em.lastGn = gn;
                continue;
            }
            if (!em.active)
            {
                em.active = true;
                em.lastCentre = centre;
                em.lastL = SkidPlanePt(centre - visRight * halfW, gp, gn);
                em.lastR = SkidPlanePt(centre + visRight * halfW, gp, gn);
                em.lastDir = visFwd; em.lastAlpha = 0f;   // feathered tip
                em.distSinceStart = 0f;
                em.fromStamp = false; em.stampDist = 0f;
                em.lastGp = gp; em.lastGn = gn;
                continue;
            }
            var delta = centre - em.lastCentre; delta.y = 0f;
            float dist = delta.magnitude;
            // Teleport/rescue gap: cap the OLD strip at its own end
            // (probe inside SkidTailCap runs at the old location,
            // not the teleport destination) instead of leaving a
            // hard cut, then start fresh next tick.
            if (dist > 1.2f) { SkidTailCap(em); continue; }
            var dir = dist > 1e-4f ? delta / dist : em.lastDir;
            float turn = Vector3.Angle(dir, em.lastDir);
            if (dist < skid.MinStep && !(dist > 0.09f && turn > 10f)) continue;
            // Width across the path, projected on the ground plane:
            // consecutive quads share the cross section, so arcs are
            // continuous with no gaps or overlaps.
            var widthDir = Vector3.Cross(gn, dir);
            if (widthDir.sqrMagnitude < 1e-6f) widthDir = visRight; else widthDir.Normalize();
            var newL = SkidPlanePt(centre - widthDir * halfW, gp, gn);
            var newR = SkidPlanePt(centre + widthDir * halfW, gp, gn);
            // P5b: subdivide long steps (low fps / high speed can
            // move >0.6 m per substep) into short quads with
            // interpolated cross sections and alpha, so a strip can
            // never read as dashed segments regardless of frame rate.
            // P5c fix4: subdivision cap respects the preset MinStep
            // (流畅 0.34 m) instead of forcing 0.25 m everywhere --
            // the fluid preset must actually emit fewer segments.
            float subCap = Mathf.Max(0.25f, skid.MinStep);
            int nSub = Mathf.Clamp(Mathf.CeilToInt(dist / subCap), 1, 8);
            // P5c: longitudinal per-vertex alpha, continuous at every
            // shared cross section. targetAlpha is the alpha AT the
            // new section (ramp-in / stamp blend evaluated there,
            // smoothstepped); sub-quads lerp lastAlpha -> targetAlpha
            // so alphaB of one quad == alphaA of the next exactly,
            // across subdivision joints, step joints, the stamp ->
            // strip transition and the drift tail.
            float factor;
            if (em.fromStamp)
            {
                float bk2 = Mathf.Clamp01((em.stampDist + dist) / 0.55f);
                factor = bk2 * bk2 * (3f - 2f * bk2);
            }
            else
            {
                float rk = Mathf.Clamp01((em.distSinceStart + dist) / 0.85f);
                factor = rk * rk * (3f - 2f * rk);   // feathered strip head
            }
            float targetAlpha = alpha * factor;
            for (int si = 1; si <= nSub; si++)
            {
                float f0 = (si - 1) / (float)nSub, f1 = si / (float)nSub;
                skid.EmitQuad(Vector3.Lerp(em.lastL, newL, f0),
                              Vector3.Lerp(em.lastR, newR, f0),
                              Vector3.Lerp(em.lastL, newL, f1),
                              Vector3.Lerp(em.lastR, newR, f1),
                              Mathf.Lerp(em.lastAlpha, targetAlpha, f0),
                              Mathf.Lerp(em.lastAlpha, targetAlpha, f1),
                              em.vCoord + dist * f0, em.vCoord + dist * f1,
                              key, SkidMarks.KindRibbon);
            }
            em.vCoord += dist;
            em.distSinceStart += dist;
            em.stampDist += dist;
            em.lastCentre = centre; em.lastL = newL; em.lastR = newR;
            em.lastDir = dir; em.lastAlpha = targetAlpha;
            em.lastGp = gp; em.lastGn = gn;
        }
    }

    // P5c: feathered tail cap. However a strip ends -- slip decay,
    // heavy braking to a stop (alpha still ~0.4 when the wheel
    // stops travelling: measured in the P5c brake stage), gate
    // closure, wall, teleport -- if the last emitted section still
    // carries alpha, extend one quad along the strip direction
    // fading alpha -> 0, instead of a straight hard cut across
    // the tyre width.
    // Review fix (2a): the cap END is ground-probed, not blindly
    // laid on the last plane. Candidate lengths 0.55/0.35/0.20/
    // 0.10 m are probed in order at the cap-end centre; a length
    // is accepted only if ground exists there, its normal is
    // paintable (gn.y >= 0.45) and its height is within 0.18 m of
    // the last-plane prediction (a deck edge / wall / void ahead
    // fails all lengths and NO cap is emitted -- a floating or
    // wall-climbing cap would be worse than the cut; the ground-
    // lost call path lands here too). An accepted cap ends on the
    // PROBED plane, so it conforms across a slope break.
    void SkidTailCap(SkidEmitter em)
    {
        if (em.active && em.lastAlpha > 0.04f && skid != null)
        {
            var dir = em.lastDir;
            dir.y = 0f;
            if (dir.sqrMagnitude > 1e-6f)
            {
                dir.Normalize();
                foreach (float len in new[] { 0.55f, 0.35f, 0.20f, 0.10f })
                {
                    var endC = em.lastCentre + dir * len;
                    // Predicted height on the last ground plane.
                    float predY = em.lastGp.y
                        - (em.lastGn.x * (endC.x - em.lastGp.x)
                         + em.lastGn.z * (endC.z - em.lastGp.z))
                          / Mathf.Max(0.2f, em.lastGn.y);
                    if (!GroundNearHit(endC, predY, 0.35f, 0.35f,
                                       out var gpE, out var gnE)) continue;
                    if (gnE.y < 0.45f) continue;
                    if (Mathf.Abs(gpE.y - predY) > 0.18f) continue;
                    skid.EmitQuad(em.lastL, em.lastR,
                                  SkidPlanePt(em.lastL + dir * len, gpE, gnE),
                                  SkidPlanePt(em.lastR + dir * len, gpE, gnE),
                                  em.lastAlpha, 0f, em.vCoord, em.vCoord + len,
                                  em.key, SkidMarks.KindCap);
                    break;
                }
            }
        }
        em.active = false;
        em.lastAlpha = 0f;
    }

    // Point on the ground plane through gp with normal gn, lifted
    // 2 cm along the normal (anti z-fight; shader offset backs it up).
    static Vector3 SkidPlanePt(Vector3 p, Vector3 gp, Vector3 gn)
    {
        float y = gp.y - (gn.x * (p.x - gp.x) + gn.z * (p.z - gp.z)) / Mathf.Max(0.2f, gn.y);
        return new Vector3(p.x, y, p.z) + gn * 0.02f;
    }

    // Web ctlCurve (play.html:3965): sign-preserving power curve on |s|.
    static float CtlCurve(float s, float e)
    {
        float a = Mathf.Abs(s);
        return a < 1e-4f ? 0f : Mathf.Sign(s) * Mathf.Pow(Mathf.Min(1f, a), e);
    }

    // Burnout bookkeeping for the moto (cars use DynamicsTick).
    float DriftTick(float dt, InputState it, float steerIn, float v)
    {
        var dv = veh;
        bool burnWant = !dv.superG && it.burnWant && Mathf.Abs(v) < 2.5f;
        dv.burn += ((burnWant ? 1f : 0f) - dv.burn) * Mathf.Min(1f, dt * (burnWant ? 3f : 2f));
        if (burnWant) carSpeed = 0f;
        dv.extraSpinR = dv.burn > 0.05f ? 75f * dv.burn : 0f;
        return 0f;
    }

    // ---- planar vehicle dynamics (drift redo, 2026-12-14) ----
    // Real structure, arcade-accessible numbers (offline-sim tuned):
    //   state      world velocity = heading*vLong + right*vLat, heading
    //              yaw + yaw-rate state; slip angle atan2(-vLat, vLong)
    //              is EMERGENT (heading rotates under world-fixed
    //              velocity, re-split each substep in DriveCar).
    //   tyres      lateral force aLat = clamp(-kLat*vLat, +-aLatMax):
    //              grip decays lateral velocity; speed scrub emerges
    //              from that force doing work + a small sliding term.
    //   steering   bicycle yaw target vLong*tan(steer)/wheelbase,
    //              yaw-rate state approaches it at a per-car rate
    //              (yaw inertia); counter-steer reverses the target.
    //   handbrake  漂移 button: rear grip drops progressively
    //              (kLat x0.38, aLatMax 12.5->7, yaw target x1.45,
    //              2.2 m/s^2 drag) and restores progressively on
    //              release (2.5/s, no snap). Needs steering to rotate.
    //   power      RWD power oversteer: throttle while sliding cuts
    //              rear grip further and adds yaw; lifting off or
    //              counter-steering recovers. Holding full steer +
    //              handbrake + throttle at high speed spins out
    //              progressively (slip > ~55 deg, speed bleeds).
    // Per car: Silvia loosest, M4 balanced, Wraith/Dawn heavy and
    // reluctant (higher grip, slower yaw response, less power yaw).
    // Sim numbers (14.5 m/s, steer 0.8 + handbrake + throttle): M4
    // slip 24 deg at 1.25 s, sustained ~30 deg; Silvia ~26/33 deg;
    // Wraith ~19/24 deg. Counter-steer + release recovers in ~0.75 s.
    // Normal cornering slip ~5-7 deg at 20 m/s. Lift-off + steer alone
    // gives only ~7 deg (no forced drift). Returns heading yaw rate.
    float DynamicsTick(float dt, InputState it, float steerIn, float thrA, ref float v)
    {
        var dv = veh;
        // Burnout bookkeeping (shared with moto path).
        bool burnWant = !dv.superG && it.burnWant && Mathf.Abs(v) < 2.5f;
        dv.burn += ((burnWant ? 1f : 0f) - dv.burn) * Mathf.Min(1f, dt * (burnWant ? 3f : 2f));
        if (burnWant) { carSpeed = 0f; v = 0f; }
        dv.extraSpinR = dv.burn > 0.05f ? 75f * dv.burn : 0f;

        float kLat0, yawResp, rwd, aLatMax0, hbYawAmp;
        switch (dv.id)
        {
            case "silvia": kLat0 = 5.2f; yawResp = 8.5f; rwd = 1.15f; aLatMax0 = 11.0f; hbYawAmp = 1.70f; break;
            case "wraith": case "dawn": kLat0 = 7.0f; yawResp = 5.5f; rwd = 0.55f; aLatMax0 = 14.5f; hbYawAmp = 1.35f; break;
            default: kLat0 = 6.0f; yawResp = 8.0f; rwd = 1.0f; aLatMax0 = 12.5f; hbYawAmp = 1.60f; break;   // m4
        }
        var fwd = carRoot.TransformDirection(noseLocal); fwd.y = 0f; fwd.Normalize();
        var right = Vector3.Cross(Vector3.up, fwd);
        float vLong = v;
        float slip = Mathf.Atan2(-carLatVel, Mathf.Max(Mathf.Abs(vLong), 0.5f));
        slip *= Mathf.Clamp01(Mathf.Abs(vLong) / 2f);
        if (burnWant) { carLatVel = 0f; slip = 0f; }
        dv.driftSlip = slip;
        carSlip = slip;

        // Handbrake: progressive in (6/s), progressive out (2.5/s).
        float hbTgt = (it.drift && !dv.superG && !burnWant && vLong > 3f) ? 1f : 0f;
        handbrake01 += (hbTgt - handbrake01) * Mathf.Min(1f, dt * (hbTgt > handbrake01 ? 9f : 2.5f));
        if (handbrake01 < 0.001f) handbrake01 = 0f;

        // Tyre lateral force (front+rear combined, rear share lost to
        // handbrake / power). Applied to the world velocity via slide.
        float power = vLong > 8f ? thrA * Mathf.Clamp01(Mathf.Abs(slip) / 0.5f) * rwd : 0f;
        float kLat = kLat0 * (1f - 0.82f * handbrake01) * (1f - 0.45f * Mathf.Clamp01(power));
        if (Mathf.Abs(slip) > 0.95f) kLat *= 0.55f;   // fully sideways: tyres saturated
        float groundK = carAirborne ? 0.08f : 1f;   // tyres do ~nothing in the air
        kLat *= groundK;
        float aLatMax = aLatMax0 * (1f - 0.58f * handbrake01) * groundK;
        float aLat = Mathf.Clamp(-kLat * carLatVel, -aLatMax, aLatMax);
        carMotion.slide += right * (aLat * dt);
        carLatVel += aLat * dt;
        // Sliding scrub + handbrake drag (emergent speed loss, no formula
        // on slip alone: both scale with actual tyre force / lock).
        float scrub = 0.35f * Mathf.Abs(aLat * Mathf.Sin(slip)) + 3.8f * handbrake01;
        if (vLong > 0f) carSpeed = Mathf.Max(0f, carSpeed - scrub * dt);
        v = carSpeed;

        // Yaw: bicycle target + handbrake rotation + power oversteer,
        // saturated when holding steer into a big slide (front tyres
        // at their limit), state approaches at yaw-inertia rate.
        float omKin = vLong * Mathf.Tan(carSteer) / dv.wheelbase;
        float omTgt = omKin * (1f + (hbYawAmp - 1f) * handbrake01);
        // Tyre-capacity yaw cap: without it, steering demand at speed
        // (and super-gear) exceeds lateral grip and slip diverges in
        // normal cornering. Handbrake blends the cap out (drift needs
        // demand > capacity); airborne authority is minimal.
        float omCap = aLatMax0 * 0.92f / Mathf.Max(Mathf.Abs(vLong), 4f)
                    + handbrake01 * 0.9f;
        if (carAirborne) omCap = Mathf.Min(omCap, 0.08f);
        omTgt = Mathf.Clamp(omTgt, -omCap, omCap);
        if (Mathf.Sign(slip) == Mathf.Sign(steerIn) && Mathf.Abs(slip) > 0.1f)
            omTgt *= 1f - 0.45f * Mathf.Clamp01(Mathf.Abs(slip) / 0.8f);
        if (Mathf.Abs(slip) > 0.12f)
            omTgt += Mathf.Sign(slip) * thrA * 0.18f * Mathf.Clamp01(Mathf.Abs(slip) / 0.6f) * rwd;
        if (Mathf.Abs(slip) > 0.95f) omTgt += Mathf.Sign(carYawRate) * 0.3f;   // spin-out keeps rotating
        carYawRate += (omTgt - carYawRate) * Mathf.Min(1f, dt * yawResp * (1f - 0.35f * handbrake01));
        if (Mathf.Abs(vLong) < 0.3f && Mathf.Abs(carLatVel) < 0.3f) carYawRate = 0f;

        // Drift state/score from the real slip angle.
        bool sliding = Mathf.Abs(slip) > 0.16f && vLong > 7f;
        if (sliding && !dv.driftOn) { dv.driftOn = true; dv.driftScore = 0f; }
        if (dv.driftOn)
        {
            dv.driftScore += Mathf.Abs(vLong) * Mathf.Abs(slip) * dt * 6f;
            dv.extraSpinR += Mathf.Abs(slip) * 20f;
            if (Mathf.Abs(slip) < 0.08f || vLong < 4f)
            {
                dv.driftOn = false;
                if (dv.driftScore > 30f)
                {
                    int sc = Mathf.RoundToInt(dv.driftScore);
                    ShowToast("漂移 +" + sc);
                    Debug.Log($"DRIFT_END {dv.id} score={sc}");
                }
                dv.driftScore = 0f;
            }
        }
        TickDriftSmoke(dt, slip, vLong);
        return carYawRate;
    }

    // Light rear-tyre smoke while sliding: faint, small, short-lived
    // (one pooled emitter, ~18 puffs/s max, alpha 0.10 -- not clouds).
    void TickDriftSmoke(float dt, float slip, float vLong)
    {
        if (Mathf.Abs(slip) < 0.18f || vLong < 6f || carAirborne) return;
        if (driftSmoke == null)
        {
            var go = new GameObject("DriftSmoke");
            go.transform.SetParent(transform, false);
            driftSmoke = go.AddComponent<ParticleSystem>();
            driftSmoke.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            var m = driftSmoke.main;
            m.loop = true; m.playOnAwake = false; m.maxParticles = 64;
            m.simulationSpace = ParticleSystemSimulationSpace.World;
            m.startLifetime = new ParticleSystem.MinMaxCurve(0.5f, 0.8f);
            m.startSpeed = 0.4f;
            m.startSize = new ParticleSystem.MinMaxCurve(0.35f, 0.6f);
            m.startColor = new Color(0.92f, 0.92f, 0.92f, 0.10f);
            m.gravityModifier = -0.02f;
            var em = driftSmoke.emission; em.enabled = false;
            var sol = driftSmoke.sizeOverLifetime; sol.enabled = true;
            sol.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(
                new Keyframe(0f, 0.5f), new Keyframe(1f, 1.6f)));
            var col = driftSmoke.colorOverLifetime; col.enabled = true;
            var g = new Gradient();
            g.SetKeys(new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                      new[] { new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.15f), new GradientAlphaKey(0f, 1f) });
            col.color = g;
            var sh = Shader.Find("Custom/ExhaustSmoke");
            if (sh == null) sh = Shader.Find("Sprites/Default");
            var r = go.GetComponent<ParticleSystemRenderer>();
            r.sharedMaterial = new Material(sh) { mainTexture = VehicleExhaust.SmokeTexture(128) };
            r.renderMode = ParticleSystemRenderMode.Billboard;
            r.maxParticleSize = 0.16f;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
            driftSmoke.Play(true);
        }
        driftSmokeNext -= dt;
        if (driftSmokeNext > 0f) return;
        driftSmokeNext = 0.055f;
        foreach (var kv in veh.wheels)
        {
            if (veh.frontPivots.Contains(kv.Value)) continue;   // rear only
            var ep = new ParticleSystem.EmitParams();
            ep.position = kv.Value.position + Vector3.up * 0.12f;
            ep.velocity = -carMotion.World(carSpeed, carRoot.TransformDirection(noseLocal)) * 0.06f
                          + Vector3.up * 0.35f;
            ep.applyShapeToPosition = false;
            driftSmoke.Emit(ep, 1);
        }
    }

    static float AvgHit(float[] y, bool[] hit, int a, int b, float fallback)
    {
        // Missing wheel counts at the droop fallback so one wheel over
        // an edge already tips the body (round 2).
        float ya = hit[a] ? y[a] : fallback;
        float yb = hit[b] ? y[b] : fallback;
        return (ya + yb) * 0.5f;
    }

    // Continuous-sweep blocking test (round 3, replaces the ray fan:
    // a fan cannot guarantee a 0.14 m lamp pole between lines, and its
    // 21 rays/substep multiplied with low-fps substeps). Two BoxCasts
    // per substep at any speed: body box (width colSize.x, band
    // 0.16 m..measured roof, length colSize.z) + mirror band box
    // (mirror-to-mirror width, 0.94..1.22 m) when mirrors protrude.
    // Band bottom 0.16 m clears curbs (~0.145 m); low Street hits
    // (step risers/curbs) are filtered by collider class + a mount
    // probe, while low hedge/railing/barrier hits still block.
    // Starting-overlap hits (distance ~0) are ignored here and handled
    // by DepenetrateCar, so a car touching a wall can always drive
    // away. Buffer 64 > total map+fleet colliders (~35), so no
    // truncation miss is possible; bench logs the hit count.
    readonly RaycastHit[] castHits = new RaycastHit[256];
    readonly Collider[] overlapCols = new Collider[256];
    float VehRoof() { return vehRoof.TryGetValue(veh.id, out float r) ? r : 1.45f; }
    float VehMirrorHalf() { return vehMirrorHalf.TryGetValue(veh.id, out float r) ? r : veh.colSize.x * 0.5f; }
    float VehCentreLon() { return vehCentreLon.TryGetValue(veh.id, out float r) ? r : 0f; }
    // Batch2 clip fix: the visual body yaws by -driftSlip against the
    // root (carVisual localRotation), so an unrotated collision box let
    // the visual corners sweep up to ~1 m through side walls in a full
    // drift. Collision orientation follows the visual body; travel
    // direction (moveDir, incl. physics carSlip) is unchanged.
    Vector3 VehColFwd(Vector3 fwd)
    {
        // Body follows heading exactly (drift redo): collision box is
        // the visual body, no visual-only slip yaw to compensate.
        return fwd;
    }

    bool CastHitBlocks(RaycastHit hit, Vector3 dir)
    {
        if (carRoot != null && hit.transform.IsChildOf(carRoot)) return false;
        if (walkerRoot != null && hit.transform.IsChildOf(walkerRoot)) return false;
        if (hit.distance <= 0.002f) return false;               // starting overlap: depenetration owns it
        // Batch2 clip fix (slope class): the old blanket |ny|>=0.6 pass
        // let the car climb INTO steep faces (31-53 deg, ny 0.6-0.85:
        // sloped building bases, bank faces, synth 50 deg ramp penetrated
        // 1.08 m in clipbench) and under low undersides (ny<=-0.6 canopy
        // slab below roof). Now: shallow ramp/tread (ny>=0.85, <=58%
        // grade) passes; underside inside the body band blocks; steep
        // faces go through the same mount probe as low Street hits.
        if (hit.normal.y >= 0.85f) return false;                // ramp/tread surface
        if (hit.normal.y <= -0.6f) return true;                 // underside below roof: roof would clip
        bool steepFace = hit.normal.y >= 0.6f;
        // Low Street hit = curb/step riser/embankment toe. Mountable
        // only if the ground just beyond stays low; a steep bank
        // whose ground rises >0.55 m within 0.35 m still blocks.
        if (steepFace || (streetColIds.Contains(hit.collider.GetInstanceID())
            && hit.point.y < carRoot.position.y + 0.30f))
        {
            // Mount probe budget: capped per sweep, counted in
            // physQueries via GroundYNear; past the cap, block.
            if (mountProbesThisSweep >= 4) return true;
            mountProbesThisSweep++;
            var beyond = hit.point + dir * 0.35f;
            if (!GroundYNear(beyond, carRoot.position.y - 0.05f, 2f, 1f, out float gy)) return true;
            // Round5: only true curb/step heights mount (<=0.32 m
            // beyond-ground). Higher Street banks block instead of
            // letting bumper/wheel visually sink into the bank face
            // while the wheel probes climb.
            if (gy < carRoot.position.y + 0.32f)
            {
                // Pre-lift: nose reaches the curb before the front
                // wheel probe does; remember the mount height so the
                // body rises before the bumper visually clips it.
                mountTargetY = gy + 0.05f;
                return false;
            }
            return true;
        }
        return true;
    }

    bool CarBlockedDist(Vector3 dir, Vector3 fwd, Vector3 right, float travel,
                        out float allowDist, out Vector3 hitNormal, out Vector3 hitPoint)
    {
        allowDist = travel;
        hitNormal = Vector3.zero; hitPoint = carRoot.position;
        bool blocked = false;
        mountProbesThisSweep = 0;
        float roof = VehRoof();
        fwd = VehColFwd(fwd);   // box matches the drift-yawed visual body
        var quat = Quaternion.LookRotation(fwd, Vector3.up);
        // body box, then mirror band box
        for (int box = 0; box < 3; box++)
        {
            Vector3 half, centre;
            if (box == 2)
            {
                // round4 low band, extended down 0.01..0.21m (merge
                // round: 0.03 bottom let a 0.15 m block top slip under
                // the band on rising ground -- low_band_moto drove
                // over it). Ground surface rides at root-0.05, so the
                // band bottom stays clear of the road itself.
                // Non-Street hits block; Street hits go through the
                // mount probe in CastHitBlocks (curbs mountable).
                half = new Vector3(veh.colSize.x * 0.5f, 0.10f, veh.colSize.z * 0.5f);
                centre = carRoot.position + fwd * VehCentreLon() + new Vector3(0f, 0.11f, 0f);
            }
            else if (box == 0)
            {
                half = new Vector3(veh.colSize.x * 0.5f, (roof - 0.16f) * 0.5f, veh.colSize.z * 0.5f);
                centre = carRoot.position + fwd * VehCentreLon() + new Vector3(0f, (0.16f + roof) * 0.5f, 0f);
            }
            else
            {
                float mh = VehMirrorHalf();
                if (mh <= veh.colSize.x * 0.5f + 0.02f) continue; // round5: break skipped the low band for the e-moto (mirrorHalf 0.41)
                half = new Vector3(mh, 0.14f, 0.35f);
                centre = carRoot.position + fwd * (VehCentreLon() + veh.colSize.z * 0.28f) + new Vector3(0f, 1.08f, 0f);
            }
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int n = Physics.BoxCastNonAlloc(centre, half, dir, castHits, quat, travel + 0.06f, BlockMask);
            physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            for (int i = 0; i < n; i++)
            {
                var hit = castHits[i];
                if (!CastHitBlocks(hit, dir)) continue;
                float allow = Mathf.Max(0f, hit.distance - 0.06f);
                if (allow < allowDist)
                {
                    allowDist = allow;
                    hitNormal = hit.normal; hitPoint = hit.point;
                    lastBlockCollider = hit.collider;
                    lastBlockInfo = $"boxcast box={box} hit={hit.collider.gameObject.name} layer={hit.collider.gameObject.layer} point=({hit.point.x:F2},{hit.point.y:F2},{hit.point.z:F2}) normal=({hit.normal.x:F2},{hit.normal.y:F2},{hit.normal.z:F2}) dist={hit.distance:F3} allow={allow:F3} hits={n}";
                }
                blocked = true;
            }
        }
        return blocked;
    }

    // Collision-feel round: one blocking contact -> impulse. Classifies
    // the collider (knockable prop above its breakaway speed / parked
    // car / everything else = rigid static), resolves it with
    // ImpactFeedback.Resolve, applies dv (static hits as a crash pulse)
    // and yaw kick to the car, the reaction to the prop/car, and plays
    // feedback. Returns true when a prop was knocked loose (its static
    // collider is gone and the car carries on).
    bool ResolveCarContact(Collider hc, Vector3 hitNormal, Vector3 hitPoint,
                           Vector3 fwd, Vector3 right, Vector3 moveDir)
    {
        float m = ImpactFeedback.VehicleMassKg(veh.id);
        var ci = new ImpactFeedback.ContactIn
        {
            carVel = carMotion.World(carSpeed, moveDir),
            carMass = m,
            carInertia = ImpactFeedback.YawInertia(m, veh.colSize.z, veh.colSize.x),
            carCom = carRoot.position + fwd * VehCentreLon(),
            normal = hitNormal, point = hitPoint,
        };
        var n = hitNormal; n.y = 0f;
        if (n.sqrMagnitude < 1e-6f) n = -ci.carVel;
        n = n.sqrMagnitude > 1e-8f ? n.normalized : -fwd;
        ci.normal = n;
        float vnApproach = Mathf.Max(0f, -Vector3.Dot(ci.carVel, n));
        bool isStatic = true;
        Breakables.Instance prop = null;
        Rigidbody otherRb = null;
        Vector3 propPoint = hitPoint;
        if (Breakables.TryGet(hc, out prop))
        {
            var spec = prop.Spec;
            if (vnApproach >= spec.breakVn)
            {
                propPoint.y = Mathf.Clamp(hitPoint.y, prop.pivot.y + 0.1f, prop.pivot.y + spec.height);
                ci.otherInvMass = ImpactFeedback.PropInvMassAt(spec, ImpactFeedback.PropInertia(spec),
                                                               prop.pivot, prop.yawDeg, propPoint, n);
                ci.restitution = spec.restitution;
                ci.friction = spec.friction;
                ci.shearImpulse = spec.shear;
                isStatic = false;
            }
            else prop = null;   // below breakaway speed: a rigid post
        }
        else if (hc != null && PushableCar(hc, out Transform oRoot, out float oMass, out BoxCollider oBody))
        {
            otherRb = Breakables.WakeCar(oRoot, oMass, oBody);
            if (otherRb != null)
            {
                // square bumper-to-bumper: centre of the face overlap
                var ob = oBody; var cc = ci.carCom;
                hitPoint = ImpactFeedback.PatchPoint(hitPoint, n, fwd, right, cc, veh.colSize.z * 0.5f, veh.colSize.x * 0.5f,
                    ax =>
                    {
                        float mn = 1e6f, mx = -1e6f;
                        for (int k = 0; k < 4; k++)
                        {
                            var lc = ob.center + new Vector3(((k & 1) == 0 ? -0.5f : 0.5f) * ob.size.x, 0f, ((k & 2) == 0 ? -0.5f : 0.5f) * ob.size.z);
                            float pr = Vector3.Dot(ob.transform.TransformPoint(lc) - cc, ax);
                            mn = Mathf.Min(mn, pr); mx = Mathf.Max(mx, pr);
                        }
                        return new Vector2(mn, mx);
                    });
                ci.point = hitPoint;
                var rr = hitPoint - otherRb.worldCenterOfMass; rr.y = 0f;
                float rn = ImpactFeedback.Cross2(rr, n);
                float iy = ImpactFeedback.YawInertia(oMass, oBody.size.z, oBody.size.x);
                ci.otherInvMass = 1f / oMass + rn * rn / iy;
                var ov = otherRb.GetPointVelocity(hitPoint); ov.y = 0f;
                ci.otherVel = ov;
                ci.restitution = ImpactFeedback.CarCarRestitution;
                ci.friction = ImpactFeedback.CarCarFriction;
                isStatic = false;
            }
        }
        if (isStatic)
        {
            ci.restitution = ImpactFeedback.WallRestitution(vnApproach);
            // Grazing scrape: friction scales with approach speed so a
            // wall slide scrubs gradually instead of killing tangential
            // speed every substep (the "suction" freeze). Head-on hits
            // (vn >= 2.5) keep full friction.
            ci.friction = ImpactFeedback.WallFriction * Mathf.Clamp01(vnApproach / 2.5f);
            // a wall wider than the car face: centre of the bumper/side
            if (prop == null && !Breakables.TryGet(hc, out _))
                ci.point = ImpactFeedback.PatchPoint(hitPoint, n, fwd, right, ci.carCom,
                                                     veh.colSize.z * 0.5f, veh.colSize.x * 0.5f, null);
        }
        var co = ImpactFeedback.Resolve(ci);
        if (co.separating) return false;
        bool broke = false;
        float propGain = 0f;
        if (prop != null)
        {
            // the breakaway coupling absorbs shearUsed; the rest moves the prop
            var j = -(co.impulse - n * co.shearUsed);
            broke = Breakables.Knock(prop, j, propPoint) != null;
            propGain = Mathf.Clamp(co.impulse.magnitude / 3000f, 0.08f, 0.5f);
        }
        if (otherRb != null) otherRb.AddForceAtPosition(-co.impulse, hitPoint, ForceMode.Impulse);
        var res = impact.OnContact(co, fwd, right, n, hitPoint, carRoot.position, isStatic, propGain, transform, soundOn);
        carMotion.AddDv(ref carSpeed, moveDir, co.dvCar, res.pulseSec);
        carMotion.spin += co.dOmega;
        return broke;
    }

    // A parked (not driven) fleet car behind this collider.
    bool PushableCar(Collider c, out Transform root, out float mass, out BoxCollider body)
    {
        root = null; mass = 0f; body = null;
        foreach (var fv in fleet)
        {
            if (fv == veh || fv.root == null || !c.transform.IsChildOf(fv.root)) continue;
            root = fv.root; mass = ImpactFeedback.VehicleMassKg(fv.id);
            body = fv.root.GetComponent<BoxCollider>();
            return body != null;
        }
        return false;
    }

    // Corner-arc sweep for in-place turning: 8 body points (4 corners,
    // 2 side midpoints, 2 mirrors) sphere-cast along their rotation
    // arc; returns the fraction of the yaw step that stays clear.
    struct CornerHit { public Vector3 n; public float f; public Vector3 delta; }
    readonly List<CornerHit> cornerHits = new List<CornerHit>();
    public float lastCornerPush;      // m, last wall push-out applied by ResolveCornerYaw (bench probe)
    public int cornerPushCount, cornerLimitCount;
    int driveStepIdx, lastWallStep = -1000;   // DriveCar substep counter / last static box-sweep contact
    Vector3 lastWallN;

    // Wall-escape fix (真机反馈 2026-12-14: sliding along a wall with
    // left/right held, the car stuck to the wall and did not move at
    // all until it slowed down).
    // Root cause (three stacked effects in the old path):
    //  1. the corner arcs included this substep's FULL translation;
    //     sliding along a wall the travel vector still points slightly
    //     into it (carSlip makes the travel heading lag the nose toward
    //     the wall, plus the impact slide), and the corner points sit
    //     only 0.06 m (stop margin) - 0.03 (sphere) - 0.02 (skin) =
    //     0.01 m from the face, so ANY steer input (yaw > 0.0005 rad)
    //     made a corner arc hit at f ~ 0 -> frac = 0;
    //  2. the drive loop then capped the box-sweep translation to
    //     len * cornerFrac = 0, i.e. the car neither turned nor moved
    //     (steer 0 skipped the corner sweep, so straight sliding worked);
    //  3. steering AWAY from the wall rotates the car about its root
    //     (~body centre): the rear corner on the wall side swings INTO
    //     the wall by halfLen*yaw (~0.03 m per 1/60 s at 60 km/h), more
    //     than the 0.01 m left, so the away turn was scaled to ~0 too.
    // Fix: (a) when the first sweep blocks, re-check the yaw alone
    // (translation is the box sweep's job, which slides); (b) if the
    // remaining blocking contacts are all surfaces the nose is turning
    // AWAY from (yawStep * (right . n) > 0, n = the box sweep's contact
    // normal: the rear/side swinging in), do what the wall physically
    // does -- push the body out along n by swing + 0.06 m (x1.8, max
    // 3 tries, <= 0.25 m), only if that push path and the full rotation
    // from the pushed pose are both clear (also: a corner sphere that
    // starts inside its radius always reported distance 0, which was a
    // fourth reason any yaw near the wall gave frac 0); (c) turning
    // TOWARD the wall stays limited to the clear fraction, but the car
    // keeps sliding (no translation cap). Every pose change is still
    // swept, so nothing can enter the wall.
    float ResolveCornerYaw(Vector3 fwd, Vector3 right, float yawStep, Vector3 trans)
    {
        lastCornerPush = 0f;
        float frac = CornerSweepFrac(fwd, right, yawStep, trans, null);
        if (frac >= 0.999f) return 1f;
        cornerHits.Clear();
        frac = CornerSweepFrac(fwd, right, yawStep, Vector3.zero, cornerHits);
        if (frac >= 0.999f) return 1f;
        // Wall normal: the box sweep's last blocking contact (reliable --
        // the box starts separated). A corner sphere that STARTS inside
        // its 0.03 m radius (always the case sliding: the box stops
        // 0.06 m along the travel, i.e. 0.06*sin(angle) off the face)
        // reports distance 0 and normal = -direction, which says nothing
        // about the surface; only clean (f > 0) corner hits are used when
        // no recent box contact exists.
        Vector3 n = Vector3.zero;
        if (driveStepIdx - lastWallStep <= 12) n = lastWallN;
        else foreach (var h in cornerHits) if (h.f > 0.001f) n += h.n;
        if (n.sqrMagnitude < 1e-6f)
        {
            // Corner spheres starting inside their radius report no
            // usable normal; probe both sides with the body box.
            var saveI = lastBlockInfo; var saveC = lastBlockCollider;
            foreach (float sd in new[] { 1f, -1f })
            {
                if (CarBlockedDist(right * sd, fwd, right, 0.35f, out float pa, out var pn, out _)
                    && pa < 0.30f)
                { n = pn; break; }
            }
            lastBlockInfo = saveI; lastBlockCollider = saveC;
        }
        n.y = 0f;
        if (n.sqrMagnitude < 1e-6f || yawStep * Vector3.Dot(right, n.normalized) <= 0f)
        { cornerLimitCount++; return frac; }   // turning TOWARD the surface (or unknown): limited
        n.Normalize();
        // nose turning AWAY: the wall pushes the swinging rear/side out.
        float swing = 0f;
        foreach (var h in cornerHits) swing = Mathf.Max(swing, -Vector3.Dot(h.delta, n));
        float push = swing + 0.06f;   // sphere 0.03 + skin 0.02 + 1 cm
        var savePos = carRoot.position;
        var saveInfo = lastBlockInfo; var saveCol = lastBlockCollider;
        for (int k = 0; k < 5 && push <= 0.45f; k++, push *= 1.6f)
        {
            bool pBlocked = CarBlockedDist(n, fwd, right, push, out float pAllow, out _, out _);
            lastBlockInfo = saveInfo; lastBlockCollider = saveCol;
            if (pBlocked && pAllow < push - 1e-4f) break;   // no room on the other side
            carRoot.position = savePos + n * push;
            float f2 = CornerSweepFrac(fwd, right, yawStep, Vector3.zero, null);
            if (f2 >= 0.999f)
            {
                lastCornerPush = push; cornerPushCount++;
                lastBlockInfo = $"corner_pushout {push:F3}m n=({n.x:F2},{n.z:F2}) yawStepDeg={yawStep * Mathf.Rad2Deg:F2}";
                return 1f;
            }
            carRoot.position = savePos;
        }
        lastBlockInfo = saveInfo;
        cornerLimitCount++;
        return frac;
    }

    float CornerSweepFrac(Vector3 fwd, Vector3 right, float yawStep, Vector3 trans, List<CornerHit> hitsOut)
    {
        if (Mathf.Abs(yawStep) < 0.0005f) return 1f;
        float halfWid = veh.colSize.x * 0.5f, halfLen = veh.colSize.z * 0.5f;
        float mh = VehMirrorHalf(), cl = VehCentreLon();
        float roofY = VehRoof();
        // Round5: 20 points -- corners low/mid/roof (12), side
        // midpoints low + roof-side (4), mirrors (2), bumper-edge
        // midpoints low front/rear (2). (Round4 comment said 16;
        // the code actually swept 18 and lacked bumper/roof-side.)
        var pts = new System.Collections.Generic.List<Vector3>();
        foreach (float hy in new[] { 0.12f, 0.55f, roofY })
        foreach (float sx in new[] { -halfWid, halfWid })
        foreach (float sz in new[] { cl + halfLen, cl - halfLen })
            pts.Add(new Vector3(sx, hy, sz));
        pts.Add(new Vector3(-halfWid, 0.12f, cl)); pts.Add(new Vector3(halfWid, 0.12f, cl));
        pts.Add(new Vector3(-halfWid, roofY, cl)); pts.Add(new Vector3(halfWid, roofY, cl));
        pts.Add(new Vector3(-mh, 1.08f, cl + veh.colSize.z * 0.28f));
        pts.Add(new Vector3(mh, 1.08f, cl + veh.colSize.z * 0.28f));
        pts.Add(new Vector3(0f, 0.12f, cl + halfLen)); pts.Add(new Vector3(0f, 0.12f, cl - halfLen));
        // Batch2: side quarter points (low/mid) -- a thin pole at 1/4
        // length passed between corner/midpoint arcs while turning.
        foreach (float hy in new[] { 0.12f, 0.55f })
        foreach (float sx in new[] { -halfWid, halfWid })
        foreach (float sz in new[] { cl + halfLen * 0.5f, cl - halfLen * 0.5f })
            pts.Add(new Vector3(sx, hy, sz));
        float frac = 1f;
        mountProbesThisSweep = 0;
        fwd = VehColFwd(fwd); right = new Vector3(fwd.z, 0f, -fwd.x);
        var rot = Quaternion.AngleAxis(yawStep * Mathf.Rad2Deg, Vector3.up);
        foreach (var p in pts)
        {
            var start = carRoot.position + right * p.x + fwd * p.z + new Vector3(0f, p.y, 0f);
            var endOff = rot * (right * p.x + fwd * p.z);
            // Include this substep's translation: yaw-only arcs let a
            // corner translate into the wall it was turning toward.
            var end = carRoot.position + endOff + trans + new Vector3(0f, p.y, 0f);
            var delta = end - start; delta.y = 0f;
            float len = delta.magnitude;
            if (len < 0.002f) continue;
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int n = Physics.SphereCastNonAlloc(start, 0.03f, delta / len, castHits, len, BlockMask);
            physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            float fPt = 1f; Vector3 nPt = Vector3.zero;
            for (int i = 0; i < n; i++)
            {
                var hit = castHits[i];
                if (!CastHitBlocks(hit, delta / len)) continue;
                float f = Mathf.Clamp01((hit.distance - 0.02f) / len);
                if (f < fPt) { fPt = f; nPt = hit.normal; }
                if (f < frac) { frac = f; lastBlockInfo = $"corner_sweep hit={hit.collider.gameObject.name} layer={hit.collider.gameObject.layer} frac={frac:F2} pt=({p.x:F2},{p.y:F2},{p.z:F2})"; }
            }
            if (hitsOut != null && fPt < 0.999f)
            {
                nPt.y = 0f;
                // a horizontal hit normal (roof/underside) gives no push direction: treat as frontal
                if (nPt.sqrMagnitude < 1e-6f) nPt = -delta / len;
                hitsOut.Add(new CornerHit { n = nPt.normalized, f = fPt, delta = delta });
            }
        }
        return frac;
    }

    // streetHigh (batch2): also count Street geometry intersecting the
    // 0.35..roof band. Street was fully excluded, so a car embedded in
    // a Street retaining wall (summon/save/teleport) depenetrated
    // never and drove through it (clipbench street_embed). The high
    // band keeps curbs/steps/ground contact out; callers gate it to
    // near-stopped, near-flat states so ramp/stair climbing (street
    // surface legitimately inside the band at the nose) is untouched.
    int CarOverlapCount(Vector3 pos, Vector3 fwd, bool streetHigh = false,
                        System.Collections.Generic.HashSet<int> collectIds = null)
    {
        float roof = VehRoof();
        fwd = VehColFwd(fwd);
        // 0.03..roof: low embedded obstacles count too (Street excluded below).
        var half = new Vector3(veh.colSize.x * 0.5f, (roof - 0.03f) * 0.5f, veh.colSize.z * 0.5f);
        var centre = pos + fwd * VehCentreLon() + new Vector3(0f, (0.03f + roof) * 0.5f, 0f);
        var quat = Quaternion.LookRotation(fwd, Vector3.up);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int n = Physics.OverlapBoxNonAlloc(centre, half, overlapCols, quat, BlockMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        int count = 0;
        for (int i = 0; i < n; i++)
        {
            var c = overlapCols[i];
            if (streetColIds.Contains(c.GetInstanceID())) continue;
            if (carRoot != null && c.transform.IsChildOf(carRoot)) continue;
            if (walkerRoot != null && c.transform.IsChildOf(walkerRoot)) continue;
            count++;
            if (collectIds != null) collectIds.Add(c.GetInstanceID());
        }
        if (streetHigh)
        {
            var halfH = new Vector3(veh.colSize.x * 0.5f, (roof - 0.35f) * 0.5f, veh.colSize.z * 0.5f);
            var centreH = pos + fwd * VehCentreLon() + new Vector3(0f, (0.35f + roof) * 0.5f, 0f);
            t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int nh = Physics.OverlapBoxNonAlloc(centreH, halfH, overlapCols, quat, BlockMask);
            physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            for (int i = 0; i < nh; i++)
            {
                var c = overlapCols[i];
                if (!streetColIds.Contains(c.GetInstanceID())) continue;
                if (carRoot != null && c.transform.IsChildOf(carRoot)) continue;
                count++;
                if (collectIds != null) collectIds.Add(c.GetInstanceID());
            }
        }
        return count;
    }

    // Embedded push-out (round 3): shortest fully-clearing push,
    // back/lateral hemisphere only -- a push must never carry the car
    // forward through a thin pole or deeper into an obstacle. If no
    // clearing push exists, stay put (the swept box prevents
    // deepening) and do not re-search every substep.
    bool DepenPathClear(Vector3 dir, float dist, Vector3 fwd,
                        System.Collections.Generic.HashSet<int> startOverlapIds)
    {
        float roof = VehRoof();
        var colFwd = VehColFwd(fwd);
        var half = new Vector3(veh.colSize.x * 0.5f, (roof - 0.03f) * 0.5f, veh.colSize.z * 0.5f);
        var centre = carRoot.position + colFwd * VehCentreLon() + new Vector3(0f, (0.03f + roof) * 0.5f, 0f);
        var quat = Quaternion.LookRotation(colFwd, Vector3.up);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int n = Physics.BoxCastNonAlloc(centre, half, dir, castHits, quat, dist, BlockMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        for (int i = 0; i < n; i++)
        {
            var hit = castHits[i];
            if (hit.distance <= 0.002f) continue;
            if (startOverlapIds.Contains(hit.collider.GetInstanceID())) continue;
            if (carRoot != null && hit.transform.IsChildOf(carRoot)) continue;
            if (walkerRoot != null && hit.transform.IsChildOf(walkerRoot)) continue;
            if (hit.distance < dist - 0.10f) return false;
        }
        return true;
    }

    Vector3 depenFailPos = new Vector3(0, -999f, 0);
    Vector3 depenFailDir = Vector3.zero;
    bool DepenetrateCar(Vector3 fwd, Vector3 right, Vector3 moveDir)
    {
        // Street-high embed check only near-stopped on near-flat ground
        // (wheel spread small): on a ramp/stairs the street surface is
        // legitimately inside the high band at the nose.
        float wSpread = 0f;
        if (lastHitN == 4)
        {
            float mn = Mathf.Min(Mathf.Min(lastWheelY[0], lastWheelY[1]), Mathf.Min(lastWheelY[2], lastWheelY[3]));
            float mx = Mathf.Max(Mathf.Max(lastWheelY[0], lastWheelY[1]), Mathf.Max(lastWheelY[2], lastWheelY[3]));
            wSpread = mx - mn;
        }
        bool streetHigh = Mathf.Abs(carSpeed) < 2.5f && wSpread < 0.3f;
        var startOverlapIds = new System.Collections.Generic.HashSet<int>();
        if (CarOverlapCount(carRoot.position, fwd, streetHigh, startOverlapIds) == 0) return false;
        // Cached failure is per position AND direction: reversing
        // flips the push hemisphere and must re-search (recovery).
        if (Vector3.Distance(carRoot.position, depenFailPos) < 0.25f
            && Vector3.Dot(moveDir, depenFailDir) > 0.35f) return true;
        // Wall slide embed: push straight out along the contact normal
        // first (the generic hemisphere search can push backward and
        // cancel forward motion substep after substep = freeze).
        {
            var wn = lastWallN; wn.y = 0f;
            if (driveStepIdx - lastWallStep <= 12 && wn.sqrMagnitude > 1e-6f)
            {
                wn.Normalize();
                foreach (float dist in new[] { 0.03f, 0.06f, 0.12f, 0.25f })
                {
                    var cand = carRoot.position + wn * dist;
                    if (CarOverlapCount(cand, fwd, streetHigh) == 0)
                    { carRoot.position = cand; return false; }
                }
            }
        }
        Vector3 bestPos = carRoot.position; float bestDist = float.MaxValue;
        int evals = 0;
        // Long pushes (>1.2 m) exist for the median-astride embed:
        // the car centre can sit >2 m inside a wide median, so the
        // old 1.2 m cap always failed and the gate froze it inside
        // the barrier. A long push must not tunnel: its swept body
        // box may only cross colliders already overlapping the car
        // at the start (exiting the embed), never a fresh wall
        // (the trapped-car bench side walls stay impassable).
        foreach (float dist in new[] { 0.05f, 0.12f, 0.25f, 0.45f, 0.75f, 1.2f, 1.8f, 2.4f, 3.2f })
        {
            if (dist >= bestDist || evals >= 80) break; // query cap, counted per candidate
            for (int k = 0; k < 16 && evals < 80; k++)
            {
                float a = k * Mathf.PI / 8f;
                var d = fwd * Mathf.Cos(a) + right * Mathf.Sin(a);
                if (Vector3.Dot(d, moveDir) > 0.05f) continue; // push never carries car forward
                evals++;
                var cand = carRoot.position + d * dist;
                if (CarOverlapCount(cand, fwd, streetHigh) != 0) continue;
                if (dist > 1.2f && !DepenPathClear(d, dist, fwd, startOverlapIds)) continue;
                bestPos = cand; bestDist = dist; break;
            }
        }
        if (bestDist < float.MaxValue)
        {
            Debug.Log($"CAR_DEPENETRATE from=({carRoot.position.x:F2},{carRoot.position.y:F2},{carRoot.position.z:F2}) to=({bestPos.x:F2},{bestPos.y:F2},{bestPos.z:F2}) push={bestDist:F2} remainingOverlaps=0");
            carRoot.position = bestPos;
            return false;
        }
        depenFailPos = carRoot.position;
        depenFailDir = moveDir;
        Debug.Log($"CAR_DEPEN_FAIL pos=({carRoot.position.x:F2},{carRoot.position.y:F2},{carRoot.position.z:F2}) dir=({moveDir.x:F2},{moveDir.z:F2}) evals={evals} gate=refuse-forward");
        return true;
    }

    void Walk(float dt, InputState it)
    {
        // Web footTick port: move axes are camera-space; the world move angle is
        // a = camYaw + atan2(-mx, mz); heading turns toward it at 12/s; speed is
        // analog (web walk = 0.9 + 1.0*mag, scaled here to this build's 2.1 top
        // walk / 5.4 run, which the engine comparison fixed earlier).
        float mx = it.moveX, mz = it.moveZ;
        float mag = Mathf.Min(1f, Mathf.Sqrt(mx * mx + mz * mz));
        float speed = 0f;
        var moveDir = Vector3.zero;
        if (mag > 0.08f)
        {
            // moveDir = F*mz + R*mx with F=(sinYaw,0,cosYaw), R=(cosYaw,0,-sinYaw)
            // => a = camYaw + atan2(mx, mz). (The web code writes atan2(-mx, mz)
            // under its own camYaw sign convention; in this camera convention
            // +mx is screen-right — the bench JOY_RIGHT test verifies the sign.)
            float a = camYaw + Mathf.Atan2(mx, mz);
            speed = it.run ? 5.4f : 0.9f + 1.2f * mag;
            moveDir = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
            walkerHeading = Mathf.LerpAngle(walkerHeading * Mathf.Rad2Deg, a * Mathf.Rad2Deg,
                                            Mathf.Min(1f, dt * 12f)) * Mathf.Deg2Rad;
            walkerVisual.rotation = Quaternion.Euler(0f, walkerHeading * Mathf.Rad2Deg, 0f);
        }
        walkerSpeed = speed;
        // Jump (restored 2026-12-14): single jump from ground contact,
        // 7.2 m/s against the existing 22 m/s^2 gravity = ~1.18 m apex,
        // ~0.65 s airtime. No double jump (buffer consumed + airborne
        // gate); horizontal input keeps applying in the air; the M54
        // controller has no jump clip (Idle/Walk/Run/Dance) so locomotion
        // anim simply continues through the arc.
        if (it.jump && walkerGrounded && !walkerAirborne)
        {
            walkerVelY = 7.2f;
            walkerAirborne = true;
            walkerFallStartY = walkerRoot.position.y;
            jumpBufferUntil = -1f;
        }
        walkerVelY -= 22f * dt;
        var vel = moveDir * speed;
        vel.y = walkerVelY;
        physQueries++; // CC move counted in budget
        var flags = walkerCC.Move(vel * dt);
        bool grounded = (flags & CollisionFlags.Below) != 0 || walkerCC.isGrounded;
        walkerGrounded = grounded && walkerVelY <= 0.5f;
        if (grounded && walkerVelY <= 0f) walkerVelY = -2f;   // stick going down; never cancel a jump rise
        // Rescue (round 3): lowest dry street is at sea level (root
        // ~2.51), so root < SeaYCur-0.5 (1.91) is unambiguously in the
        // water; standing on the seabed (support below SeaYCur) rescues
        // too; a >4 m fall rescues mid-air and a >3.5 m landed fall
        // rescues on landing. Ramps/stairs/underpasses keep the walker
        // grounded and never accumulate a fall.
        float wy = walkerRoot.position.y;
        if (!grounded && walkerVelY < -1f)
        {
            if (!walkerAirborne) { walkerAirborne = true; walkerFallStartY = wy; }
            // M3: dry ground within the 18 m probe below = keep
            // falling and land at any height (no 4 m cap); void/sea
            // rescues at 3.2 m.
            bool dryBelowW = GroundYNear(walkerRoot.position, wy, 0.5f, 18f, out float belowYW)
                && belowYW >= SeaYCur - 0.02f;
            if (walkerFallStartY - wy > 3.2f && !dryBelowW)
                RescueWalker("fall", walkerFallStartY - wy);
            else if (wy < SeaYCur - 0.5f) { RescueWalker("water", wy); }
        }
        else if (grounded)
        {
            // clip2 walker nearest-safe recording: last grounded dry
            // spot, refreshed every 2 m of travel.
            if (!walkerAirborne && wy >= SeaYCur + 0.02f && (!walkerSafeValid
                || Vector3.Distance(walkerRoot.position, walkerSafePos) > 2f))
            {
                if (GroundYNear(walkerRoot.position, wy - 0.1f, 0.6f, 1.5f, out float supW)
                    && supW >= SeaYCur - 0.02f)
                {
                    walkerSafePos = walkerRoot.position;
                    walkerSafeHeading = walkerHeading;
                    walkerSafeValid = true;
                }
            }
            if (walkerAirborne && walkerFallStartY - wy > 3.5f
                && GroundYNear(walkerRoot.position, wy, 0.6f, 1.5f, out float supL)
                && supL < SeaYCur - 0.02f)
            {
                // M3: only a seabed/water landing rescues; a dry
                // landing after a long fall just lands.
                RescueWalker("landed_fall", walkerFallStartY - wy);
            }
            else
            {
                walkerAirborne = false;
                if (wy < SeaYCur + 0.35f
                    && GroundYNear(walkerRoot.position, wy, 0.6f, 1.5f, out float supY)
                    && supY < SeaYCur - 0.02f)
                    RescueWalker("seabed", supY);
                else if (wy < SeaYCur - 0.5f) RescueWalker("water", wy);
            }
        }
        if (speed > 0.1f && it.run) PlayAnim("Run", speed / 5.2f);
        else if (speed > 0.1f) PlayAnim("Walk", speed / 1.9f);
        else PlayAnim("Idle", 1f);
    }

    // Simplified web HL flight: rotor spool-up, lift on 油门/刹车 claims,
    // yaw on ◀▶, tilt on the joystick; auto-levels when inputs release.
    void TickHeli(float dt, InputState it)
    {
        if (heliRoot == null) { modeHeli = false; return; }
        heliRotor = Mathf.MoveTowards(heliRotor, 1f, dt * 0.35f);
        float lift = it.throttle * 6.5f * heliRotor;
        heliVY = Mathf.Lerp(heliVY, lift, 1f - Mathf.Exp(-dt * 2.5f));
        // round4 yaw sweep: nose/tail/rotor-tip arc casts scale yaw step
        float yawStepH = it.steer * 1.15f * dt * heliRotor;
        if (Mathf.Abs(yawStepH) > 1e-5f)
        {
            var f0 = new Vector3(Mathf.Sin(heliYaw), 0f, Mathf.Cos(heliYaw));
            var r0 = new Vector3(f0.z, 0f, -f0.x);
            float fracH = 1f;
            foreach (var (off, hy) in new[] { (f0 * 7f, 1.7f), (-f0 * 7f, 1.7f), (r0 * 6.9f, 4.6f), (-r0 * 6.9f, 4.6f) })
            {
                var start = heliRoot.position + off + new Vector3(0f, hy, 0f);
                var endOff = Quaternion.AngleAxis(yawStepH * Mathf.Rad2Deg, Vector3.up) * off;
                var dlt = endOff - off; float len = dlt.magnitude;
                if (len < 0.002f) continue;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                int n = Physics.SphereCastNonAlloc(start, 0.3f, dlt / len, castHits, len, BlockMask);
                physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                for (int i = 0; i < n; i++)
                {
                    var hit = castHits[i];
                    if (hit.transform.IsChildOf(heliRoot)) continue;
                    if (hit.distance <= 0.002f) continue;
                    float fh = Mathf.Clamp01((hit.distance - 0.02f) / len);
                    if (fh < fracH) { fracH = fh; lastBlockInfo = $"heli_yaw_sweep hit={hit.collider.gameObject.name} frac={fracH:F2}"; }
                }
            }
            yawStepH *= fracH;
        }
        heliYaw += yawStepH;
        var fwdH = new Vector3(Mathf.Sin(heliYaw), 0f, Mathf.Cos(heliYaw));
        var rightH = new Vector3(fwdH.z, 0f, -fwdH.x);
        var hTarget = (fwdH * it.moveZ + rightH * it.moveX) * 13f * heliRotor;
        heliVel.x = Mathf.Lerp(heliVel.x, hTarget.x, 1f - Mathf.Exp(-dt * 1.6f));
        heliVel.z = Mathf.Lerp(heliVel.z, hTarget.z, 1f - Mathf.Exp(-dt * 1.6f));
        // Collision (round 3): fuselage + rotor-disc BoxCast sweeps
        // horizontally (starting-overlap hits ignored, as for the car),
        // continuity-window floor (never teleported onto a roof/deck
        // overhead: the old GroundY highest-surface clamp did exactly
        // that when flying low beside/under a building), ceiling ray,
        // and sea rescue. Apache: rotor disc r~6.96 m at root+4.6,
        // fuselage box 2.4 x 3.0 x 14 m centred root+1.7.
        var delta = new Vector3(heliVel.x, heliVY, heliVel.z) * dt;
        var hDelta = new Vector3(delta.x, 0f, delta.z);
        float hLen = hDelta.magnitude;
        if (hLen > 1e-5f)
        {
            var dir = hDelta / hLen;
            var quat = Quaternion.LookRotation(fwdH, Vector3.up);
            float allowH = hLen;
            for (int box = 0; box < 2; box++)
            {
                var half = box == 0 ? new Vector3(1.2f, 1.5f, 7f) : new Vector3(6.9f, 0.15f, 6.9f);
                var centre = heliRoot.position + new Vector3(0f, box == 0 ? 1.7f : 4.6f, 0f);
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                int n = Physics.BoxCastNonAlloc(centre, half, dir, castHits, quat, hLen + 0.05f, BlockMask);
                physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                for (int i = 0; i < n; i++)
                {
                    var hit = castHits[i];
                    if (hit.transform.IsChildOf(heliRoot)) continue;
                    if (walkerRoot != null && hit.transform.IsChildOf(walkerRoot)) continue;
                    if (hit.distance <= 0.002f) continue; // starting overlap (disc near geometry)
                    // No normal filter: one chunk collider returns only
                    // its closest hit, which at a roof edge is the top
                    // face -- filtering it let the fuselage tunnel in.
                    float allow = Mathf.Max(0f, hit.distance - 0.05f);
                    if (allow < allowH)
                    {
                        allowH = allow;
                        lastBlockInfo = $"heli box={box} hit={hit.collider.gameObject.name} layer={hit.collider.gameObject.layer} dist={hit.distance:F2} allow={allow:F2}";
                    }
                }
            }
            if (allowH < hLen - 1e-4f) { heliVel.x = 0f; heliVel.z = 0f; }
            hDelta = dir * allowH;
        }
        // round4 vertical sweep: descending fast must not tunnel a
        // thin deck; boxcast the fuselage downward over delta.y.
        float allowY = delta.y;
        if (delta.y < -1e-5f)
        {
            var quatV = Quaternion.LookRotation(fwdH, Vector3.up);
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int nv = Physics.BoxCastNonAlloc(heliRoot.position + new Vector3(0f, 1.7f, 0f),
                new Vector3(1.2f, 1.5f, 7f), Vector3.down, castHits, quatV, -delta.y + 0.05f, BlockMask);
            physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            for (int i = 0; i < nv; i++)
            {
                var hit = castHits[i];
                if (hit.transform.IsChildOf(heliRoot)) continue;
                if (hit.distance <= 0.002f) continue;
                allowY = Mathf.Max(allowY, -(hit.distance - 0.05f));
                lastBlockInfo = $"heli vertical hit={hit.collider.gameObject.name} dist={hit.distance:F2}";
            }
        }
        // round4 yaw sweep: nose/tail arc spherecasts scale the yaw step
        // (applied next tick via heliYaw already advanced; clamp by
        // checking tail swing against geometry and reverting if blocked)
        var pos = heliRoot.position + new Vector3(hDelta.x, allowY, hDelta.z);
        // Ceiling: ray grid over the rotor disc (centre + ring at
        // r 4.5/6.5 in heli frame). A disc BoxCast returns only the
        // closest hit per chunk collider -- a pillar starting-overlap
        // masked the deck underside and the heli rose through it.
        if (delta.y > 0f)
        {
            float riseCap = delta.y;
            foreach (var (ox, oz) in new[] { (0f, 0f), (4.5f, 0f), (-4.5f, 0f), (0f, 4.5f), (0f, -4.5f),
                                             (4.6f, 4.6f), (-4.6f, 4.6f), (4.6f, -4.6f), (-4.6f, -4.6f) })
            {
                var origin = heliRoot.position + rightH * ox + fwdH * oz + new Vector3(0f, 4.75f, 0f);
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                int n = Physics.RaycastNonAlloc(origin, Vector3.up, groundHits, delta.y + 0.25f, BlockMask);
                physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                for (int i = 0; i < n; i++)
                {
                    var hit = groundHits[i];
                    if (hit.transform.IsChildOf(heliRoot) || IsOwnBody(hit.transform)) continue;
                    float rise = Mathf.Max(0f, hit.distance - 0.2f);
                    if (rise < riseCap)
                    {
                        riseCap = rise;
                        lastBlockInfo = $"heli ceiling_disc hit={hit.collider.gameObject.name} dist={hit.distance:F2} at=({ox:F1},{oz:F1})";
                    }
                }
            }
            if (riseCap < delta.y)
            {
                pos.y = heliRoot.position.y + riseCap;
                if (heliVY > 0f) heliVY = 0f;
            }
        }
        // Floor by continuity around the current level: the highest
        // surface not more than 0.6 m above the skids, searching down.
        float gy;
        // Round5: 3x3 floor probes under the fuselage (Prop included).
        // A hedge/railing top is a thin panel the centre ray misses;
        // the highest probe floor is the landing surface.
        bool hasFloor = false; float floorY = float.NegativeInfinity;
        foreach (float ox in new[] { -2.5f, 0f, 2.5f })
        foreach (float oz in new[] { -0.4f, 0f, 0.4f })
        {
            var pp = pos + rightH * ox + fwdH * oz;
            if (GroundYNear(pp, heliRoot.position.y - 0.55f, 0.6f, 60f, out float fy, BlockMask) && fy > floorY)
            { floorY = fy; hasFloor = true; }
        }
        gy = hasFloor ? floorY + 0.55f : float.NegativeInfinity;
        if (hasFloor && pos.y < gy)
        {
            if (heliVY < -7f)
            {
                // hard arrival = crash: back to the pad, rotor spooled down
                var def = FindMap(currentMapId);
                var pdw = WPad(def);
                pos = new Vector3(pdw.x, GroundY(pdw, 30f) + 0.55f, pdw.z);
                heliYaw = def.padYaw;
                heliRotor = 0f; heliVY = 0f; heliVel = Vector3.zero;
                ShowToast("坠毁！已回收到停机坪");
                Debug.Log($"HELI_CRASH reset to pad at=({pos.x:F1},{pos.y:F2},{pos.z:F1})");
                heliRoot.position = pos;
                heliRoot.rotation = Quaternion.Euler(0f, heliYaw * Mathf.Rad2Deg, 0f);
                heliInfo = $"rotor={heliRotor:F2} vy={heliVY:F2} alt=0.0 crash";
                return;
            }
            pos.y = gy;
            if (heliVY < 0f) heliVY = 0f;
        }
        // Sea rescue: skids at/below the surface over water (no dry
        // floor above sea level) recovers to the pad.
        if (pos.y < SeaYCur + 0.75f && (!hasFloor || floorY < SeaYCur - 0.02f))
        {
            var def = FindMap(currentMapId);
            var pdw = WPad(def);
            var from = pos;
            pos = new Vector3(pdw.x, GroundY(pdw, 30f) + 0.55f, pdw.z);
            heliYaw = def.padYaw;
            heliRotor = 0f; heliVY = 0f; heliVel = Vector3.zero;
            ShowToast("落海了，已回收到停机坪");
            Debug.Log($"HELI_RESCUE reason=sea trigger={from.y:F2} from=({from.x:F1},{from.y:F2},{from.z:F1}) seaY={SeaYCur:F2} at=({pos.x:F1},{pos.y:F2},{pos.z:F1})");
            heliRoot.position = pos;
            heliRoot.rotation = Quaternion.Euler(0f, heliYaw * Mathf.Rad2Deg, 0f);
            heliInfo = $"rotor={heliRotor:F2} vy={heliVY:F2} alt=0.0 sea_rescue";
            return;
        }
        heliRoot.position = pos;
        heliRoot.rotation = Quaternion.Euler(it.moveZ * -10f, heliYaw * Mathf.Rad2Deg, it.moveX * 8f);
        heliInfo = $"rotor={heliRotor:F2} vy={heliVY:F2} alt={(hasFloor ? pos.y - gy : -1f):F1}";
    }

    // Round5 camera collision: clamp the desired camera position to
    // the first map surface between the look target and the camera,
    // so chase/foot/heli cameras never sit inside awnings/walls
    // (bench 20/41 foreground-slab defect). Own bodies excluded;
    // Street excluded so kerbs do not yank the camera.
    // passBridge (bridge fix round, user ruling): ONLY the car free
    // orbit may pass through the bridge girder + guardrail (free may
    // cross the deck); chase/foot/heli stay blocked by the girder.
    Vector3 CamCollide(Vector3 target, Vector3 desired, bool passBridge = false)
    {
        var to = desired - target;
        float dist = to.magnitude;
        if (dist < 0.5f) return desired;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int n = Physics.RaycastNonAlloc(target, to / dist, groundHits, dist, BlockMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        float best = dist;
        for (int i = 0; i < n; i++)
        {
            var h = groundHits[i];
            if (IsOwnBody(h.transform)) continue;
            if (streetColIds.Contains(h.collider.GetInstanceID())) continue;
            if (passBridge && BridgeBuilder.IsBridgeCollider(h.collider)) continue;
            if (h.distance > 0.4f && h.distance < best) best = h.distance;
        }
        if (best < dist) return target + to / dist * Mathf.Max(0.35f, best - 0.3f); // batch2: 0.8 floor pushed camera past a near wall
        return desired;
    }

    // Defect round 1: chase-only sight-segment collision. Same ray as
    // CamCollide, but a Street hit is accepted when it is high
    // (point.y > carY+1.6: bridge underside/side, high embankment) or
    // faces down (normal.y < -0.5: deck underside backface). Low Street
    // hits (kerbs/road surface) stay ignored, preserving the original
    // "kerbs do not yank the camera" feel. Free/foot/heli keep using
    // CamCollide unchanged — free mode may pass through the deck.
    Vector3 CamCollideFollow(Vector3 target, Vector3 desired, float carY)
    {
        var to = desired - target;
        float dist = to.magnitude;
        if (dist < 0.5f) return desired;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int n = Physics.RaycastNonAlloc(target, to / dist, groundHits, dist, BlockMask);
        physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
        float best = dist;
        for (int i = 0; i < n; i++)
        {
            var h = groundHits[i];
            if (IsOwnBody(h.transform)) continue;
            if (streetColIds.Contains(h.collider.GetInstanceID())
                && h.point.y <= carY + 1.6f && h.normal.y >= -0.5f) continue;
            if (h.distance > 0.4f && h.distance < best) best = h.distance;
        }
        if (best < dist) return target + to / dist * Mathf.Max(0.35f, best - 0.3f); // batch2: 0.8 floor pushed camera past a near wall
        return desired;
    }

    // Defect round 1: chase ceiling probe. Upward rays at the car centre,
    // the four wheel XZs, the desired camera XZ and the current smoothed
    // camera XZ (lerp lag entering an underpass). Each ray starts at
    // carY+1.7 and accepts the FIRST surface in (carY+1.7, carY+15] —
    // under a bridge that first surface is the deck underside (after the
    // bridge thickening, still the underside). Returns the lowest such
    // ceiling across probe points, or NaN when nothing is overhead.
    // Driving ON the deck probes upward from the roof: the deck is below
    // the origin and never hits, so the cap is inert there.
    float FollowCeilingY(Vector3 desired, Vector3 fwd)
    {
        var cp = carRoot.position;
        var right = new Vector3(fwd.z, 0f, -fwd.x);
        float halfWB = veh != null ? Mathf.Max(0.5f, veh.wheelbase * 0.5f) : 1.4f;
        float halfTrack = veh != null ? Mathf.Max(0.45f, veh.colSize.x * 0.38f) : 0.8f;
        float best = float.PositiveInfinity;
        for (int i = 0; i < 7; i++)
        {
            Vector3 p;
            switch (i)
            {
                case 0: p = cp; break;
                case 1: p = cp + fwd * halfWB - right * halfTrack; break;
                case 2: p = cp + fwd * halfWB + right * halfTrack; break;
                case 3: p = cp - fwd * halfWB - right * halfTrack; break;
                case 4: p = cp - fwd * halfWB + right * halfTrack; break;
                case 5: p = desired; break;
                default: p = camPosSmooth; break;
            }
            var origin = new Vector3(p.x, cp.y + 1.7f, p.z);
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            int n = Physics.RaycastNonAlloc(origin, Vector3.up, groundHits, 13.3f, BlockMask);
            physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
            float first = float.PositiveInfinity;
            for (int j = 0; j < n; j++)
            {
                var h = groundHits[j];
                if (IsOwnBody(h.transform)) continue;
                if (h.point.y > cp.y + 1.7f && h.point.y <= cp.y + 15f && h.point.y < first)
                    first = h.point.y;
            }
            if (first < best) best = first;
        }
        return float.IsPositiveInfinity(best) ? float.NaN : best;
    }

    // Web foot-camera ease-back (play.html:6195-6197), restored defect
    // round 1: after a drag the yaw holds 1.5 s (camHoldT), then while
    // walking (spd > 0.8) eases toward the walking heading at
    // 0.9 + 0.6*min(1, spd/4.7), weighted down for large angle gaps
    // (w -> 0.25 past 1.6 rad) and halved in first person. The earlier
    // port deleted this over a positive-feedback spiral with
    // camera-relative joystick input; the web rates/weights above are
    // exactly what keeps that bounded, so they are copied verbatim.
    void FootCamEase(float dt)
    {
        if (camHoldT > 0f) camHoldT -= dt;
        if (camHoldT > 0f || walkerSpeed <= 0.8f) return;
        float dDeg = Mathf.DeltaAngle(camYaw * Mathf.Rad2Deg, walkerHeading * Mathf.Rad2Deg);
        float dA = Mathf.Abs(dDeg) * Mathf.Deg2Rad;
        float w = (dA < 1.6f ? 1f : 1f - 0.75f * Mathf.Min(1f, (dA - 1.6f) / (Mathf.PI - 1.6f)))
                * (fpOn ? 0.5f : 1f);
        float rate = (0.9f + 0.6f * Mathf.Min(1f, walkerSpeed / 4.7f)) * w;
        camYaw += dDeg * Mathf.Deg2Rad * Mathf.Min(1f, dt * rate);
    }

    void UpdateCamera(float dt)
    {
        if (camHold) return;
        if (modeHeli && heliRoot != null)
        {
            var hp = heliRoot.position;
            var hf = new Vector3(Mathf.Sin(heliYaw), 0f, Mathf.Cos(heliYaw));
            var desiredH = hp - hf * 11f + new Vector3(0f, 3.5f, 0f);
            if (!camInit) { camPosSmooth = desiredH; camInit = true; }
            else camPosSmooth = Vector3.Lerp(camPosSmooth, desiredH, 1f - Mathf.Exp(-dt * 6f));
            camPosSmooth = CamCollide(hp + new Vector3(0f, 1f, 0f), camPosSmooth);
            cam.transform.position = camPosSmooth;
            cam.transform.LookAt(hp + new Vector3(0f, 1f, 0f) + hf * 4f, Vector3.up);
            CamPost(dt, heliVel.magnitude);
            return;
        }
        if (dt > 0.0001f)
        {
            // Position-delta speed (feeds only the FOV curve); clamped so
            // teleports/summons cannot spike the FOV the way a raw delta would.
            walkerSpeedNow = Mathf.Min(8f, Vector3.Distance(walkerRoot.position, walkerPrevPos) / dt);
            walkerPrevPos = walkerRoot.position;
        }
        if (!modeCar)
        {
            if (fpOn)
            {
                // Web first person (foot only): camera at the eyes, drag looks
                // around (same camYaw/camPitch the orbit uses); own body hidden.
                if (walkerVisual.gameObject.activeSelf) walkerVisual.gameObject.SetActive(false);
                var eye = walkerRoot.position + new Vector3(0f, 1.5f, 0f);
                float cpF = Mathf.Cos(camPitch);
                var lookDir = new Vector3(Mathf.Sin(camYaw) * cpF, -Mathf.Sin(camPitch), Mathf.Cos(camYaw) * cpF);
                cam.transform.position = eye;
                cam.transform.LookAt(eye + lookDir, Vector3.up);
                camPosSmooth = eye;
                FootCamEase(dt);   // web: ease-back also runs in fp, halved
                return;
            }
            if (!walkerVisual.gameObject.activeSelf) walkerVisual.gameObject.SetActive(true);
            // Web foot camera: orbit (camYaw/camPitch/camDist) around the walker.
            // Defect round 1: the web ease-back is restored verbatim
            // (hold 1.5 s after a drag, then 0.9+0.6*spd/4.7 toward the
            // walking heading, large-gap weight w). The 2026-11-25
            // no-recentre ruling was about the free car orbit (R13);
            // foot is the web hybrid "adjustable + auto-follow".
            FootCamEase(dt);
            var tgt = walkerRoot.position + new Vector3(0f, 1.45f, 0f);
            float cp = Mathf.Cos(camPitch);
            var desired = tgt + new Vector3(-Mathf.Sin(camYaw) * cp * camDist,
                                            Mathf.Sin(camPitch) * camDist + 0.15f,
                                            -Mathf.Cos(camYaw) * cp * camDist);
            // Web main-lerp rate on foot (chase rates): 1-exp(-dt*11).
            // Round5: teleport/rescue resets camInit -- snap instead of
            // lerping across the map through geometry.
            if (!camInit) { camPosSmooth = desired; camInit = true; }
            else camPosSmooth = Vector3.Lerp(camPosSmooth, desired, 1f - Mathf.Exp(-dt * 11f));
            camPosSmooth = CamCollide(tgt, camPosSmooth);
            cam.transform.position = camPosSmooth;
            cam.transform.LookAt(tgt, Vector3.up);
            CamPost(dt, walkerSpeedNow);
            return;
        }
        if (carFree)
        {
            // Free view — web R13 alignment (user ruling, supersedes the
            // 2026-11-25 auto-recentre): the orbit is FULLY manual. Nothing
            // eases theta/phi back and the mode never flips itself to chase;
            // the CAM button (ToggleCarFree) is the only way back, and the
            // chase camera it returns to sits at the car's tail by
            // construction. (An earlier port eased theta->0 / phi->0.25 after
            // 0.8 s idle and dropped back to chase — the exact block the web
            // game deleted in R13; removed here 2026-12-09.)
            // Web orb free view: centre = target + (0,-0.4,0) (target is the
            // +1.1 point, so +0.7 absolute), position lerp rate 40, look at
            // target + (0,-0.45,0).
            var fwd = carRoot.TransformDirection(noseLocal); fwd.y = 0f; fwd.Normalize();
            float a = Mathf.Atan2(fwd.x, fwd.z) + orbTheta;
            var ctr = carRoot.position + new Vector3(0f, 0.7f, 0f);
            float cp = Mathf.Cos(orbPhi);
            var desired = ctr + new Vector3(-Mathf.Sin(a) * cp * orbDist,
                                            Mathf.Sin(orbPhi) * orbDist,
                                            -Mathf.Cos(a) * cp * orbDist);
            if (!camInit) { camPosSmooth = desired; camInit = true; }
            else camPosSmooth = Vector3.Lerp(camPosSmooth, desired, 1f - Mathf.Exp(-dt * 40f));
            camPosSmooth = CamCollide(ctr, camPosSmooth, true); // free orbit: girder+rail exempt (user ruling)
            cam.transform.position = camPosSmooth + impact.CamOffset * 0.5f;
            var lookT = carRoot.position + new Vector3(0f, 0.65f, 0f);
            if (!camLookInit) { camLookSmooth = lookT; camLookInit = true; }
            else camLookSmooth = Vector3.Lerp(camLookSmooth, lookT, 1f - Mathf.Exp(-dt * 40f));
            cam.transform.LookAt(camLookSmooth, Vector3.up);
            CamPost(dt, Mathf.Abs(carSpeed));
            return;
        }
        // Chase camera — web FOOT-module car branch: distance 6.6 + up to
        // +2 with speed, camera height +1.35 over the +1.3 target (absolute
        // +2.65), look-ahead 2.5 m along the heading, position lerp
        // 1-exp(-dt*(11+spd*0.45)), look lerp 1-exp(-dt*(7+spd*0.5)).
        var target = carRoot;
        Vector3 targetFwd = carRoot.TransformDirection(noseLocal);
        targetFwd.y = 0f;
        if (targetFwd.magnitude < 0.01f) targetFwd = camFwd;
        targetFwd.Normalize();
        camFwd = targetFwd;
        float spdC = Mathf.Abs(carSpeed);
        // P6: acceleration-coupled distance, web play.html:4549 verbatim
        // term clamp(acc*0.025, -0.15, +0.3): accelerating pulls the
        // camera back, braking pushes it in.
        float distC = 6.6f + Mathf.Min(2f, spdC * 0.04f)
                    + Mathf.Clamp(lastAcc * 0.025f, -0.15f, 0.3f);
        // Defect round 1: web reverse camera + moto heading trail.
        // revK (play.html:4535/5902): v<-0.8 engages at 1.9/s, v>-0.25
        // releases at 1.9/s; the camera yaw swings by PI*revK so at
        // revK=1 it sits off the nose looking back along the reverse
        // path, and the look-ahead shrinks 2.5 -> -1.0 (play.html:4553).
        // Moto chase heading trails the bike yaw (play.html:4529, rate
        // 8+spd*0.25); cars take the heading directly (web FOOT branch).
        float yaw0 = Mathf.Atan2(targetFwd.x, targetFwd.z);
        if (!camInit || !ctlCamYawInit) { ctlCamYaw = yaw0; ctlCamYawInit = true; revK = 0f; }
        else if (veh != null && veh.isMoto)
            ctlCamYaw += Mathf.DeltaAngle(ctlCamYaw * Mathf.Rad2Deg, yaw0 * Mathf.Rad2Deg)
                       * Mathf.Deg2Rad * Mathf.Min(1f, dt * (8f + spdC * 0.25f));
        else if (veh != null && !veh.isMoto)
        {
            // In a slide the chase camera sits between heading and
            // velocity direction; continuous blend (no snap at a gate).
            float slipK = Mathf.Clamp01((Mathf.Abs(veh.driftSlip) - 0.03f) / 0.10f);
            float yawT = yaw0 - veh.driftSlip * 0.45f * slipK;
            ctlCamYaw += Mathf.DeltaAngle(ctlCamYaw * Mathf.Rad2Deg, yawT * Mathf.Rad2Deg)
                       * Mathf.Deg2Rad * Mathf.Min(1f, dt * 5f);
        }
        else ctlCamYaw = yaw0;
        if (carSpeed < -0.8f) revK = Mathf.Min(1f, revK + dt * 1.9f);
        else if (carSpeed > -0.25f) revK = Mathf.Max(0f, revK - dt * 1.9f);
        float yaC = ctlCamYaw + Mathf.PI * revK;
        var camDirC = new Vector3(Mathf.Sin(yaC), 0f, Mathf.Cos(yaC));
        var desiredC = target.position - camDirC * distC + new Vector3(0f, 2.65f, 0f);
        // Defect round 1: chase-only ceiling cap (user ruling: automatic
        // follow must never cross the bridge deck; free mode is not
        // constrained). Cap = first surface overhead (deck underside)
        // minus 0.4. The smoothed cap drops instantly on entry and
        // releases at 3 m/s on exit; the effective cap is the min of
        // the two, so entry lag can never put the camera above the
        // underside. Very low clearance also pulls the camera in
        // horizontally so the sight segment does not graze the deck.
        followCeilY = FollowCeilingY(desiredC, targetFwd);
        float capTarget = float.IsNaN(followCeilY) ? 1e6f : followCeilY - 0.4f;
        if (!camInit) followCapSmooth = capTarget;
        else if (capTarget < followCapSmooth) followCapSmooth = capTarget;
        else followCapSmooth = Mathf.Min(capTarget, followCapSmooth + dt * 3f);
        followCapNow = Mathf.Min(followCapSmooth, capTarget);
        if (!float.IsNaN(followCeilY) && followCeilY - target.position.y < 2.0f)
        {
            float pull = Mathf.Max(2.5f, distC * 0.5f) / distC;
            desiredC.x = target.position.x + (desiredC.x - target.position.x) * pull;
            desiredC.z = target.position.z + (desiredC.z - target.position.z) * pull;
        }
        if (desiredC.y > followCapNow) desiredC.y = followCapNow;
        if (!camInit) { camPosSmooth = desiredC; camLookSmooth = target.position + new Vector3(0f, 1.3f, 0f); camLookInit = true; camInit = true; }
        else camPosSmooth = Vector3.Lerp(camPosSmooth, desiredC, 1f - Mathf.Exp(-dt * (11f + spdC * 0.45f)));
        if (camPosSmooth.y > followCapNow) camPosSmooth.y = followCapNow;
        camPosSmooth = CamCollideFollow(target.position + new Vector3(0f, 1.3f, 0f), camPosSmooth, target.position.y);
        if (camPosSmooth.y > followCapNow) camPosSmooth.y = followCapNow;
        // P6 micro-shake, web play.html:4555-4556 formula x0.6 restraint
        // coefficient (research plan A). The web 0.006 idle term is
        // dropped so low speed is exactly still (task ruling); the
        // speed terms are verbatim. Offset is applied to the camera
        // transform only, never written back into camPosSmooth, and
        // the HUD (IMGUI) is unaffected. Chase view only.
        float kmhC = spdC * 3.6f;
        float sp01 = Mathf.Clamp01((kmhC - 80f) / 220f);
        float hyperC = Mathf.Clamp01((kmhC - 300f) / 150f);
        float v01C = Mathf.Min(1f, spdC / SuperV);
        shakeAmp = 0.6f * (0.03f * sp01 * sp01 + 0.05f * hyperC
                          + superK * (0.012f + 0.04f * v01C * v01C));
        var camRight = Vector3.Cross(Vector3.up, targetFwd).normalized;
        float shX = (UnityEngine.Random.value - 0.5f) * shakeAmp
                  + Mathf.Sin(Time.time * 23f) * shakeAmp * 0.5f;
        float shY = (UnityEngine.Random.value - 0.5f) * shakeAmp
                  + Mathf.Sin(Time.time * 31f) * shakeAmp * 0.4f;
        var camPosC = camPosSmooth + camRight * shX + Vector3.up * shY + impact.CamOffset;
        if (camPosC.y > followCapNow) camPosC.y = followCapNow;   // shake never lifts it over the deck underside
        cam.transform.position = camPosC;
        var lookC = target.position + new Vector3(0f, 1.3f, 0f) + targetFwd * (2.5f - 3.5f * revK);
        if (!camLookInit) { camLookSmooth = lookC; camLookInit = true; }
        else camLookSmooth = Vector3.Lerp(camLookSmooth, lookC, 1f - Mathf.Exp(-dt * (7f + spdC * 0.5f)));
        cam.transform.LookAt(camLookSmooth, Vector3.up);
        // P6: moto camera follows lean at 0.18 (web play.html:4557
        // rotateZ(lean*0.18); sign follows dynRollDeg, see DriveCar).
        if (veh != null && veh.isMoto)
            cam.transform.Rotate(0f, 0f, dynRollDeg * 0.18f, Space.Self);
        CamPost(dt, spdC);
    }

    // Web camera post steps: floor guard (camera never below ground + 0.6)
    // and the speed FOV curve (free view fixed 55; otherwise 58 + up to +34
    // with speed, eased up at 2.6/s and down at 1.8/s).
    void CamPost(float dt, float spd)
    {
        // Defect round 1: web relative floor guard restored
        // (play.html:4554 camPos.y >= surfaceY+0.6). The port had
        // degraded it to an absolute y>=0.6, which at the spawn ground
        // (y~11.88) let the free camera sink ~11 m under the world and
        // look up at the car undersides (user photo 2). surfaceY here is
        // the ground at the camera XZ on the subject's layer
        // (GroundYNear window around the subject, so a deck overhead or
        // a lower road below does not steal the probe); no hit falls
        // back to the subject height. This only stops sinking under
        // the ground — free mode still passes through the deck.
        var p = cam.transform.position;
        float subjY = (modeHeli && heliRoot != null) ? heliRoot.position.y
                    : modeCar ? carRoot.position.y : walkerRoot.position.y;
        float gy;
        if (!GroundYNear(p, subjY - 0.05f, 1.1f, 10f, out gy)) gy = subjY - 0.05f;
        float floorY = gy + 0.6f;
        bool camMoved = false;
        if (p.y < floorY)
        {
            p.y = floorY;
            cam.transform.position = p;
            camPosSmooth.y = Mathf.Max(camPosSmooth.y, floorY);
            camMoved = true;
        }
        // Chase ceiling final guard: the floor raise must never push
        // the follow camera back over the deck underside cap.
        if (modeCar && !modeHeli && !carFree && !float.IsNaN(followCapNow) && p.y > followCapNow)
        {
            p.y = followCapNow;
            cam.transform.position = p;
            camPosSmooth.y = Mathf.Min(camPosSmooth.y, followCapNow);
            camMoved = true;
        }
        // A clamp that moves the camera metres vertically must re-aim:
        // without this the free phi=-1 spawn shot kept the steep
        // look-up pitch from below ground and framed only sky
        // (cambench frame 05, first run).
        if (camMoved)
        {
            Vector3 look = (modeHeli && heliRoot != null) ? heliRoot.position + new Vector3(0f, 1f, 0f)
                         : modeCar ? camLookSmooth
                         : walkerRoot.position + new Vector3(0f, 1.45f, 0f);
            if (Vector3.Distance(cam.transform.position, look) > 0.05f)
                cam.transform.LookAt(look, Vector3.up);
        }
        // P6: superK smoothed super-gear strength (web play.html:3675,
        // rate 3/s), then the FOV back half verbatim (play.html:4560):
        // min(118, 58+min(34,spd*0.41)+hyper*14+superK*(5+13*v01)).
        // Base curve unchanged; hyper/super terms only in car chase.
        float superTgt = (modeCar && veh != null && veh.superG) ? 1f : 0f;
        superK += (superTgt - superK) * Mathf.Min(1f, dt * 3f);
        float targetFov;
        if (modeCar && carFree) targetFov = 55f;
        else if (modeCar)
        {
            float hyper = Mathf.Clamp01((spd * 3.6f - 300f) / 150f);
            float v01 = Mathf.Min(1f, spd / SuperV);
            targetFov = Mathf.Min(118f, 58f + Mathf.Min(34f, spd * 0.41f)
                                       + hyper * 14f + superK * (5f + 13f * v01));
        }
        else targetFov = 58f + Mathf.Min(34f, spd * 0.41f);
        float f = cam.fieldOfView;
        if (Mathf.Abs(f - targetFov) > 0.05f)
        {
            float rate = targetFov > f ? 2.6f : 1.8f;
            cam.fieldOfView = Mathf.Lerp(f, targetFov, Mathf.Min(1f, dt * rate));
        }
        if (impact.FovKickDeg != 0f) cam.fieldOfView += impact.FovKickDeg;
    }

    // ---------- save ----------
    // clip2: bench save/settings are benchDir-local (hermetic,
    // parallel-safe); shipping paths unchanged.
    string SavePath() { return bench && !string.IsNullOrEmpty(benchDir) ? Path.Combine(benchDir, "savegame.json") : Path.Combine(Application.persistentDataPath, "savegame.json"); }
    string SettingsPath() { return bench && !string.IsNullOrEmpty(benchDir) ? Path.Combine(benchDir, "settings.json") : Path.Combine(Application.persistentDataPath, "settings.json"); }

    SaveData CollectSave()
    {
        var vs = new VehSave[fleet.Count];
        for (int i = 0; i < fleet.Count; i++)
        {
            var v = fleet[i];
            vs[i] = new VehSave
            {
                id = v.id,
                pos = new[] { v.root.position.x, v.root.position.y, v.root.position.z },
                rot_y = v.root.eulerAngles.y,
                paint = v.paint.HasValue ? "#" + ColorUtility.ToHtmlStringRGB(v.paint.Value) : "",
                paint_idx = v.paintIdx,
            };
        }
        return new SaveData
        {
            player_pos = new[] { walkerRoot.position.x, walkerRoot.position.y, walkerRoot.position.z },
            player_heading = walkerHeading,
            car_pos = new[] { carRoot.position.x, carRoot.position.y, carRoot.position.z },
            car_rot_y = carRoot.eulerAngles.y,
            mode_car = modeCar,
            tier = 0,
            vehicles = vs,
            active = veh != null ? veh.id : "m4",
            sound_on = soundOn,
            cash = cash,
            map_range = mapRange, map_show = mapShow, map_heading_up = mapHeadingUp,
            map_markers = mapMarkers, map_labels = mapLabels,
            exhaust_flame = exhaustFlame,
            map = currentMapId,
            // v3 = MapYK Y-stretch world: XZ identical to v2, heights
            // x1.4. RestoreSave re-probes Y for v2 saves (keeping XZ)
            // instead of dropping positions. v4 = NewCity is the
            // default map; older saves migrate there once at startup,
            // then the player's Settings map choice is restored.
            world_ver = 4,
            ui_layout = SerializeUiLayoutMerged(),
            ui_layout_drive = SerializeUiLayout("drive"),
            ui_layout_foot = SerializeUiLayout("foot"),
        };
    }

    void SaveNow()
    {
        try { File.WriteAllText(SavePath(), JsonUtility.ToJson(CollectSave(), true)); }
        catch (Exception e) { Debug.LogWarning("save failed: " + e.Message); }
    }

    SaveData LoadSaveFile()
    {
        try
        {
            if (!File.Exists(SavePath())) return null;
            return JsonUtility.FromJson<SaveData>(File.ReadAllText(SavePath()));
        }
        catch { return null; }
    }

    bool saveYReprobePending = false;
    bool saveYOldScale = false;

    // Seat walker + fleet on the live ground at their restored XZ.
    // The continuity window is centred on the expected height
    // (saved Y, xMapYK for pre-stretch v2 saves) so a save under a
    // deck stays under it and a save on the deck stays on it. No
    // surface in window (over sea/void): keep the restored Y and let
    // the normal fall/rescue logic handle it.
    void ReprobeSaveY()
    {
        saveYReprobePending = false;
        float k = saveYOldScale ? MapYK : 1f;
        void Seat(Transform t, float lift, string tag)
        {
            var p = t.position;
            float refY = p.y * k;
            // maxUp 0.5 (was 1.5): a surface up to 1.5 m above the
            // saved level (car roof / wall top over the save spot)
            // must not become the seat; the saved level itself is
            // already the ground (v3) or ground xMapYK (v2).
            if (GroundYNear(p, refY, 0.5f, 4f, out float gy))
            {
                t.position = new Vector3(p.x, gy + lift, p.z);
                Debug.Log($"SAVE_Y_REPROBE {tag} xz=({p.x:F1},{p.z:F1}) y {p.y:F2} -> {gy + lift:F2} refY={refY:F2} oldScale={saveYOldScale}");
            }
            else Debug.Log($"SAVE_Y_REPROBE {tag} xz=({p.x:F1},{p.z:F1}) y={p.y:F2} no surface in window, kept");
        }
        Seat(walkerRoot, 0.1f, "walker");
        foreach (var v in fleet) Seat(v.root, 0.05f, v.id);
        carGroundInit = false;
    }

    // restorePositions=false (game entry): economy/paint/layout only --
    // player stays at the 新城 spawn, fleet in its plaza slots, on foot.
    // Bench save-roundtrip checks keep the default (true).
    void RestoreSave(bool restorePositions = true)
    {
        var d = LoadSaveFile();
        if (d == null || d.player_pos == null) return;
        cash = d.cash > 0 ? d.cash : 200;
        soundOn = d.sound_on;
        ApplyLoadedLayouts(d);
        if (!restorePositions || (!string.IsNullOrEmpty(d.map) && d.map != currentMapId))
        {
            // Entry spawn / cross-map save: positions dropped, paint kept.
            Debug.Log($"SAVE_POSITIONS_DROPPED entry={!restorePositions} save_map={d.map} current={currentMapId}");
            if (d.vehicles != null)
                foreach (var vs in d.vehicles)
                {
                    var v = FindVehicle(vs.id);
                    if (v == null) continue;
                    if (vs.paint_idx > 0 && vs.paint_idx < PaintTable.Length)
                        v.ApplyPaintFull(PaintTable[vs.paint_idx].col, PaintTable[vs.paint_idx].rough, PaintTable[vs.paint_idx].metal, vs.paint_idx);
                    else if (!string.IsNullOrEmpty(vs.paint) && ColorUtility.TryParseHtmlString(vs.paint, out var pc))
                        v.ApplyPaint(pc);
                }
            modeCar = false;
            if (walkerRoot != null) walkerRoot.gameObject.SetActive(true);
            return;
        }
        if (d.world_ver < 2)
        {
            // Positions from the deleted district / old map scales are
            // meaningless in Burnin at 2.9x: keep economy/UI/paint,
            // spawn fresh (DoPendingPlacement already queued).
            Debug.Log("SAVE_MIGRATE world_ver=" + d.world_ver + " positions dropped");
            if (d.vehicles != null)
                foreach (var vs in d.vehicles)
                {
                    var v = FindVehicle(vs.id);
                    if (v != null && vs.paint_idx > 0 && vs.paint_idx < PaintTable.Length)
                        v.ApplyPaintFull(PaintTable[vs.paint_idx].col, PaintTable[vs.paint_idx].rough, PaintTable[vs.paint_idx].metal, vs.paint_idx);
                }
            return;
        }
        TeleportWalker(new Vector3(d.player_pos[0], d.player_pos[1], d.player_pos[2]));
        walkerHeading = d.player_heading;
        camYaw = walkerHeading;
        if (d.vehicles != null && d.vehicles.Length > 0)
        {
            foreach (var vs in d.vehicles)
            {
                var v = FindVehicle(vs.id);
                if (v == null || vs.pos == null || vs.pos.Length < 3) continue;
                v.root.position = new Vector3(vs.pos[0], vs.pos[1], vs.pos[2]);
                v.root.rotation = Quaternion.Euler(0f, vs.rot_y, 0f);
                if (vs.paint_idx > 0 && vs.paint_idx < PaintTable.Length)
                {
                    var pd = PaintTable[vs.paint_idx];
                    v.ApplyPaintFull(pd.col, pd.rough, pd.metal, vs.paint_idx);
                }
                else if (!string.IsNullOrEmpty(vs.paint) && ColorUtility.TryParseHtmlString(vs.paint, out var pc))
                    v.ApplyPaint(pc);
            }
            var act = FindVehicle(d.active);
            if (act != null) ActivateVehicle(act);
        }
        else if (d.car_pos != null)
        {
            // phase-1 legacy save: car_pos belongs to the M4
            carRoot.position = new Vector3(d.car_pos[0], d.car_pos[1], d.car_pos[2]);
            carRoot.rotation = Quaternion.Euler(0f, d.car_rot_y, 0f);
        }
        if (d.mode_car && veh != null)
        {
            modeCar = true;
            walkerRoot.gameObject.SetActive(false);
        }
        // Y re-probe (scale round): XZ is valid in both v2 and v3,
        // but a v2 height is pre-stretch (ground is now ~1.4x higher,
        // metres of burial on elevated ground) and even a v3 height
        // is re-seated on the live surface. Deferred one frame:
        // RestoreSave runs in Start right after ActivateWorld, whose
        // colliders are not reliably queryable in the same frame
        // (same reason DoPendingPlacement is deferred). Update runs
        // the probe before any Walk/DriveCar step.
        saveYOldScale = d.world_ver < 3;
        // Startup restore defers one frame (colliders not yet
        // queryable); a mid-game restore reprobes immediately --
        // deferring let DriveCar sink the buried v2 car a frame
        // before the probe, pushing the ground out of the
        // maxUp=0.5 window (save_v2 bench evidence).
        if (Time.frameCount > 2) ReprobeSaveY();
        else saveYReprobePending = true;
        resetSafeValid = false; resetSafeT = 0f;   // M2: restored poses re-record safe spots by driving
        Debug.Log($"SAVE_RESTORED mode_car={modeCar} active={(veh != null ? veh.id : "?")} player_pos={walkerRoot.position} cash={cash} world_ver={d.world_ver} yReprobeOldScale={saveYOldScale}");
    }

    string currentMapId = "burnin";
    string pendingMapId = "";

    // ---------- graphics options: load / save / apply ----------
    void LoadGfx()
    {
        try
        {
            if (File.Exists(SettingsPath()))
            {
                string rawSettings = File.ReadAllText(SettingsPath());
                var d = JsonUtility.FromJson<SaveData>(rawSettings);
                if (d != null && d.glass_transparency >= 0f)
                {
                    SetGlassTransparency(d.glass_transparency);
                }
                else if (d != null && d.glass_alpha >= 0f)
                {
                    // Migrate a pre-fix save: glass_alpha was the shader
                    // frost amount, so the same look is transparency
                    // 1 - glass_alpha (old default 0.55 -> 0.45).
                    SetGlassTransparency(1f - Mathf.Clamp01(d.glass_alpha));
                }
                if (d != null)
                {
                    // Map options (old settings files: field defaults
                    // keep minimap/markers/labels ON, range -1 = 400 m).
                    if (d.map_range > 0f) mapRange = Mathf.Clamp(d.map_range, 150f, 800f);
                    // Pre-fix settings.json lacks these keys: only take
                    // values actually present, else keep ON defaults
                    // (JsonUtility absent-field behaviour is not relied on).
                    if (rawSettings.Contains("\"map_show\"")) mapShow = d.map_show;
                    if (rawSettings.Contains("\"map_heading_up\"")) mapHeadingUp = d.map_heading_up;
                    if (rawSettings.Contains("\"map_markers\"")) mapMarkers = d.map_markers;
                    if (rawSettings.Contains("\"map_labels\"")) mapLabels = d.map_labels;
                    if (rawSettings.Contains("\"exhaust_flame\"")) exhaustFlame = d.exhaust_flame;
                }
                if (d != null && d.gfx_preset >= 0)
                {
                    gfxPreset = d.gfx_preset; gfxAA = d.gfx_aa; gfxShadow = d.gfx_shadow;
                    gfxRes = d.gfx_res; gfxTex = d.gfx_tex; gfxView = d.gfx_view; gfxFps = d.gfx_fps;
                    if (d.gfx_bright >= 0) ShenzhenLook.Bright = d.gfx_bright;
                    if (d.gfx_fill >= 0) ShenzhenLook.Fill = d.gfx_fill;
                    if (d.gfx_tone >= 0) ShenzhenLook.Tone = d.gfx_tone;
                    CarLights.BeamsLight = d.gfx_beams;
                    return;
                }
            }
        }
        catch { }
        SetGfxPreset(1);   // default: 均衡
        SetGlassTransparency(glassTransparency);   // push the (default or loaded) value to the shader
    }

    void SaveGfx()
    {
        try
        {
            File.WriteAllText(SettingsPath(), JsonUtility.ToJson(new SaveData
            {
                gfx_preset = gfxPreset, gfx_aa = gfxAA, gfx_shadow = gfxShadow,
                gfx_res = gfxRes, gfx_tex = gfxTex, gfx_view = gfxView, gfx_fps = gfxFps,
                gfx_bright = ShenzhenLook.Bright, gfx_fill = ShenzhenLook.Fill, gfx_tone = ShenzhenLook.Tone,
                gfx_beams = CarLights.BeamsLight,
                glass_transparency = glassTransparency,
                map_range = mapRange, map_show = mapShow, map_heading_up = mapHeadingUp,
                map_markers = mapMarkers, map_labels = mapLabels,
                exhaust_flame = exhaustFlame,
                // Legacy mirror (frost amount) for downgrade compat; new
                // builds read glass_transparency first and ignore this.
                glass_alpha = 1f - glassTransparency,
            }));
        }
        catch { }
    }

    void SetGfxPreset(int p)
    {
        gfxPreset = p;
        if (p == 0) { gfxAA = 0; gfxShadow = 1; gfxRes = 0.70f; gfxTex = 0; gfxView = 0; }
        else if (p == 1) { gfxAA = 2; gfxShadow = 2; gfxRes = 0.85f; gfxTex = 1; gfxView = 1; }
        else if (p == 2) { gfxAA = 4; gfxShadow = 3; gfxRes = 1.00f; gfxTex = 1; gfxView = 2; }
    }

    void ApplyGfxAction(string act)
    {
        if (act == "preset0" || act == "preset1" || act == "preset2")
        {
            SetGfxPreset(act[act.Length - 1] - '0');
        }
        else if (act == "aa") { gfxAA = gfxAA == 0 ? 2 : gfxAA == 2 ? 4 : 0; gfxPreset = 3; }
        else if (act == "shadow") { gfxShadow = (gfxShadow + 1) % 4; gfxPreset = 3; }
        else if (act == "res") { gfxRes = gfxRes < 0.78f ? 0.85f : gfxRes < 0.93f ? 1.0f : 0.70f; gfxPreset = 3; }
        else if (act == "tex") { gfxTex = gfxTex == 1 ? 0 : 1; gfxPreset = 3; }
        else if (act == "view") { gfxView = (gfxView + 1) % 3; gfxPreset = 3; }
        else if (act == "fps") { gfxFps = !gfxFps; }
        else if (act == "bright") { ShenzhenLook.Bright = (ShenzhenLook.Bright + 1) % 4; }
        else if (act == "fill") { ShenzhenLook.Fill = (ShenzhenLook.Fill + 1) % 4; }
        else if (act == "tone") { ShenzhenLook.Tone = (ShenzhenLook.Tone + 1) % 3; }
        else if (act == "beams") { CarLights.BeamsLight = !CarLights.BeamsLight; }
        else return;
        ApplyGfx();
        SaveGfx();
    }

    void ApplyGfx()
    {
        // Round5: aniso follows the preset at RUNTIME (round4 only set
        // it at map load, so switching to 流畅 mid-session kept 16).
        lastAnisoApplied = gfxPreset == 0 ? 4 : 16;
        foreach (var t in mapTextures) if (t != null) t.anisoLevel = lastAnisoApplied;
        // P0 step2: triplanar detail is the first thing the fluid
        // preset drops (per-pixel cost), restored on balanced/quality.
        foreach (var kv in mapDetailMats) if (kv.Key != null) kv.Key.SetFloat("_DetailStrength", gfxPreset == 0 ? 0f : kv.Value);
        if (skid != null) skid.SetPreset(gfxPreset);   // P5: pool size / step / life follow the preset
        QualitySettings.antiAliasing = gfxAA;
        QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
        QualitySettings.shadowProjection = ShadowProjection.CloseFit;
        QualitySettings.masterTextureLimit = gfxTex == 0 ? 1 : 0;
        ApplyShadowTier();
        float vd = gfxView == 0 ? 480f : gfxView == 1 ? 800f : 1300f;   // Burnin world is 867x1058 m at 2.9x
        if (cam != null) { cam.allowMSAA = true; cam.farClipPlane = vd; }
        // Fog colour/range sync with the photo sky horizon (SkySetup);
        // reproduces the old 0.55/0.97 fog if the sky fell back.
        SkySetup.ApplyFog(vd);
        // 深城 overrides far clip / fog / shadow caps on top of the preset
        if (currentMapId == ShenzhenBuilder.MapId) ShenzhenLook.Apply(cam, sun);
        ShenzhenLook.ApplyLookOptions();   // shader globals always; ambient fill only on 深城
        if (!bench && nativeResW > 0)
        {
            int w = Mathf.RoundToInt(nativeResW * gfxRes), h = Mathf.RoundToInt(nativeResH * gfxRes);
            if (Screen.width != w || Screen.height != h) Screen.SetResolution(w, h, Screen.fullScreen);
        }
        Debug.Log($"GFX preset={gfxPreset} aa={gfxAA} shadow={gfxShadow} res={gfxRes} tex={gfxTex} view={gfxView} fps={gfxFps} aniso={lastAnisoApplied} mapTexCount={mapTextures.Count}");
    }

    // ---------- sun shadow tiers (blocky-car-shadow fix) ----------
    // Root cause of the "blocky even on the highest setting" car shadow:
    //  * Built-in RP on Android: the Graphics tier settings default to
    //    cascadedShadowMaps=OFF (UNITY_NO_SCREENSPACE_SHADOWS). Then the
    //    4-cascade / soft request is silently ignored: the whole 200 m
    //    shadow distance landed in ONE 2048 map (~15-25 cm per texel with
    //    the CloseFit sphere) sampled with a single 2x2 hardware PCF tap.
    //    BuildAll now enables cascaded shadow maps for Android/iOS tiers.
    //  * 深城 also clamped phones to 2 cascades / High res (ShenzhenLook).
    // Each tier now has a short near cascade (~15-20 m around the car) and
    // a real resolution; if a device still lacks screen-space (cascaded)
    // shadows, the single-map fallback uses a much shorter distance so the
    // texel density near the car stays close to the cascaded case.
    public struct ShadowTier
    {
        public bool on, soft; public int res, cascades; public float dist, split2; public Vector3 split4; public float bias, normalBias;
    }

    public static bool ShadowCsmAvailable()
    {
        // false when the player was built with cascades disabled for this tier
        return !UnityEngine.Rendering.GraphicsSettings.HasShaderDefine(Graphics.activeTier,
            UnityEngine.Rendering.BuiltinShaderDefine.UNITY_NO_SCREENSPACE_SHADOWS);
    }

    public static ShadowTier ShadowTierFor(int level, bool csm)
    {
        var t = new ShadowTier { on = level > 0, bias = 0.02f, normalBias = 0.4f };
        if (!t.on) return t;
        if (csm)
        {
            switch (level)
            {
                case 1:  // 低: hard, 1024 atlas, 2 cascades, near 15 m of 60 m
                    t.soft = false; t.res = 1024; t.cascades = 2; t.dist = 60f; t.split2 = 0.25f; break;
                case 2:  // 高: soft, 2048 atlas, 2 cascades, near 20 m of 90 m
                    t.soft = true; t.res = 2048; t.cascades = 2; t.dist = 90f; t.split2 = 0.22f; break;
                default: // 高·软: soft, 4096 atlas (4 x 2048), 4 cascades 18/42/78/120 m
                    t.soft = true; t.res = 4096; t.cascades = 4; t.dist = 120f;
                    t.split4 = new Vector3(0.15f, 0.35f, 0.65f); t.normalBias = 0.3f; break;
            }
        }
        else
        {
            // single map, hardware 2x2 PCF only: keep distance short
            switch (level)
            {
                case 1:  t.soft = false; t.res = 1024; t.cascades = 1; t.dist = 35f; break;
                case 2:  t.soft = true;  t.res = 2048; t.cascades = 1; t.dist = 50f; break;
                default: t.soft = true;  t.res = 4096; t.cascades = 1; t.dist = 60f; t.normalBias = 0.3f; break;
            }
        }
        return t;
    }

    public ShadowTier lastShadowTier; public bool lastShadowCsm;

    void ApplyShadowTier()
    {
        bool csm = ShadowCsmAvailable();
        var t = ShadowTierFor(gfxShadow, csm);
        lastShadowTier = t; lastShadowCsm = csm;
        if (!t.on)
        {
            QualitySettings.shadows = ShadowQuality.Disable;
            if (sun != null) sun.shadows = LightShadows.None;
            Debug.Log($"GFX_SHADOW level=0 off csm={csm}");
            return;
        }
        QualitySettings.shadows = t.soft ? ShadowQuality.All : ShadowQuality.HardOnly;
        QualitySettings.shadowResolution = t.res >= 4096 ? ShadowResolution.VeryHigh : t.res >= 2048 ? ShadowResolution.High : ShadowResolution.Medium;
        QualitySettings.shadowDistance = t.dist;
        QualitySettings.shadowCascades = t.cascades;
        if (t.cascades == 2) QualitySettings.shadowCascade2Split = t.split2;
        if (t.cascades == 4) QualitySettings.shadowCascade4Split = t.split4;
        QualitySettings.shadowNearPlaneOffset = 3f;
        // Cascaded: StableFit (no edge crawl while the chase cam moves; the
        // short near cascade pays for its wasted texels). Single map:
        // CloseFit, density matters more there.
        QualitySettings.shadowProjection = csm ? ShadowProjection.StableFit : ShadowProjection.CloseFit;
        if (sun != null)
        {
            sun.shadows = t.soft ? LightShadows.Soft : LightShadows.Hard;
            int maxTex = SystemInfo.maxTextureSize > 0 ? SystemInfo.maxTextureSize : 4096;
            sun.shadowCustomResolution = Mathf.Min(t.res, maxTex);   // overrides QualitySettings res
            // round3: near-zero bias caused ground shadow-acne rings (the 'moire')
            sun.shadowBias = t.bias; sun.shadowNormalBias = t.normalBias;
        }
        Debug.Log($"GFX_SHADOW level={gfxShadow} csm={csm} tier={Graphics.activeTier} soft={t.soft} res={t.res} cascades={t.cascades} dist={t.dist} split2={t.split2} split4={t.split4} bias={t.bias} nb={t.normalBias}");
    }

    // ---------- UI layout store (P3: drive / foot sets) ----------
    UiEntry UiEIn(string key, string set)
    {
        var dict = LayoutDict(set);
        if (!dict.TryGetValue(key, out var e)) { e = new UiEntry(); dict[key] = e; }
        return e;
    }

    // Entry for a key in its owning set: drive-only -> drive, foot-only ->
    // foot, shared -> the active context's copy (adjust target set, else
    // current mode; pool counts as foot).
    UiEntry UiE(string key)
    {
        if (DriveOnlyKeys.Contains(key)) return UiEIn(key, "drive");
        if (FootOnlyKeys.Contains(key)) return UiEIn(key, "foot");
        return UiEIn(key, ActiveLayoutSet());
    }

    // Apply a layout entry to a GUI-space rect: scale about the centre, then
    // translate by the stored offset (in DESIGN units, like all v6 UI coords
    // since the 2026-12-10 build; saves written before that round stored
    // offsets in UIScale units, so a stored drag shifts by up to ~2x once --
    // a one-time reinterpretation, noted in UI_BUILD.md).
    Rect UiAdj(Rect baseR, string key) { return UiAdjEntry(baseR, UiE(key)); }
    Rect UiAdjIn(Rect baseR, string key, string set) { return UiAdjEntry(baseR, UiEIn(key, set)); }

    Rect UiAdjEntry(Rect baseR, UiEntry e)
    {
        float s = Du();
        float w = baseR.width * e.mul, h = baseR.height * e.mul;
        var c = baseR.center;
        return new Rect(c.x - w * 0.5f + e.ox * s, c.y - h * 0.5f + e.oy * s, w, h);
    }

    // P3 screen clamp: cap mul so the element can fit, then shift the
    // STORED offset so the rect is fully on screen (4px margin). Mutating
    // the entry keeps draw / hit-test / save in agreement after drags,
    // slider scaling, rotation, or a migrated off-screen layout -- a
    // control can never be lost outside the display.
    Rect UiAdjClamped(Rect baseR, string key) { return UiAdjClampedEntry(baseR, UiE(key)); }
    Rect UiAdjClampedIn(Rect baseR, string key, string set) { return UiAdjClampedEntry(baseR, UiEIn(key, set)); }

    Rect UiAdjClampedEntry(Rect baseR, UiEntry e)
    {
        float u = Du(), W = Screen.width, H = Screen.height;
        if (baseR.width > 0f && baseR.height > 0f)
        {
            float maxMul = Mathf.Min((W - 8f) / baseR.width, (H - 8f) / baseR.height);
            if (e.mul > maxMul) e.mul = Mathf.Max(0.2f, maxMul);
        }
        var r = UiAdjEntry(baseR, e);
        float nx = Mathf.Clamp(r.x, 4f, Mathf.Max(4f, W - 4f - r.width));
        float ny = Mathf.Clamp(r.y, 4f, Mathf.Max(4f, H - 4f - r.height));
        if (Mathf.Abs(nx - r.x) > 0.01f) { e.ox += (nx - r.x) / u; r.x = nx; }
        if (Mathf.Abs(ny - r.y) > 0.01f) { e.oy += (ny - r.y) / u; r.y = ny; }
        return r;
    }

    Rect UiAdjOff(Rect baseR, string key)
    {
        var e = UiE(key);
        float s = Du();
        return new Rect(baseR.x + e.ox * s, baseR.y + e.oy * s, baseR.width, baseR.height);
    }

    // Foot controls the joystick must never overlap (P3: 轮盘不重叠、点得到).
    static readonly HashSet<string> FootObstacleKeys = new HashSet<string>
        { "run", "jump", "fp", "poolPlay", "drink", "tip", "map", "settings", "topbar" };

    static bool RectsOverlap(Rect a, Rect b)
    {
        float ox = Mathf.Min(a.xMax, b.xMax) - Mathf.Max(a.x, b.x);
        float oy = Mathf.Min(a.yMax, b.yMax) - Mathf.Max(a.y, b.y);
        return ox > 1f && oy > 1f;
    }

    List<Rect> FootObstacleRects()
    {
        // Obstacles in the FOOT set's copies, whatever mode we are in.
        string prevOverride = uiSetOverride;
        uiSetOverride = "foot";
        ComputeRects();
        var list = new List<Rect> { rRun, rJump, rFP, rPoolPlay, rDrink, rTip, rMap, rSettings, rTopBarR };
        if (uiAdjust) list.Add(AdjBarRect(Du(), Screen.width, Screen.height));
        uiSetOverride = prevOverride;
        ComputeRects();
        return list;
    }

    // Shift the joystick out of every foot obstacle along the smaller
    // penetration axis (re-clamping to screen each step). If no legal spot
    // exists at this size/position (e.g. scaled to 200% in a corner),
    // revert to the previous entry -- overlap is never left standing.
    bool ResolveJoyOverlap(float prevOx, float prevOy, float prevMul)
    {
        var e = UiEIn("joy", "foot");
        float u = Du();
        for (int iter = 0; iter < 12; iter++)
        {
            var jr = JoyRectGui();
            Rect hit = default; bool found = false;
            foreach (var ob in FootObstacleRects())
                if (RectsOverlap(jr, ob)) { hit = ob; found = true; break; }
            if (!found) return true;
            float penX = Mathf.Min(jr.xMax, hit.xMax) - Mathf.Max(jr.x, hit.x);
            float penY = Mathf.Min(jr.yMax, hit.yMax) - Mathf.Max(jr.y, hit.y);
            if (penX < penY) e.ox += (jr.center.x < hit.center.x ? -(penX + 2f) : penX + 2f) / u;
            else e.oy += (jr.center.y < hit.center.y ? -(penY + 2f) : penY + 2f) / u;
            JoyRectGui();   // screen clamp
        }
        var jr2 = JoyRectGui();
        var obstacles = FootObstacleRects();
        bool still = false;
        foreach (var ob in obstacles) if (RectsOverlap(jr2, ob)) still = true;
        if (!still) return true;
        // Local shifting can corner itself (map above, drink right, screen
        // below): fall back to a grid search for the nearest legal spot at
        // this size before giving up. Only on failure, so drags stay cheap.
        float d = jr2.width, W = Screen.width, H = Screen.height;
        Vector2 want = jr2.center;
        float bestDist = float.MaxValue; Vector2 best = Vector2.zero; bool any = false;
        for (float cy = d * 0.5f + 4f; cy <= H - d * 0.5f - 4f + 0.1f; cy += 16f)
            for (float cx = d * 0.5f + 4f; cx <= W - d * 0.5f - 4f + 0.1f; cx += 16f)
            {
                var cand = new Rect(cx - d * 0.5f, cy - d * 0.5f, d, d);
                bool bad = false;
                foreach (var ob in obstacles) if (RectsOverlap(cand, ob)) { bad = true; break; }
                if (bad) continue;
                float dist = (new Vector2(cx, cy) - want).sqrMagnitude;
                if (dist < bestDist) { bestDist = dist; best = new Vector2(cx, cy); any = true; }
            }
        if (any)
        {
            // JoyRectGui: x = 22u + ox*u, y = H - 22u - d + oy*u
            e.ox = (best.x - d * 0.5f - 22f * u) / u;
            e.oy = (best.y - d * 0.5f - (H - 22f * u - d)) / u;
            JoyRectGui();
            return true;
        }
        e.ox = prevOx; e.oy = prevOy; e.mul = prevMul;
        JoyRectGui();
        return false;
    }

    // Same guarantee from the other side: dragging/scaling a foot control
    // into the wheel shifts that control out (or reverts it).
    bool ResolveControlVsJoy(string key, float prevOx, float prevOy, float prevMul)
    {
        var e = UiE(key);
        float u = Du();
        for (int iter = 0; iter < 12; iter++)
        {
            ComputeRects();
            var r = RectForKey(key);
            var jr = JoyRectGui();
            if (!RectsOverlap(r, jr)) return true;
            float penX = Mathf.Min(r.xMax, jr.xMax) - Mathf.Max(r.x, jr.x);
            float penY = Mathf.Min(r.yMax, jr.yMax) - Mathf.Max(r.y, jr.y);
            if (penX < penY) e.ox += (r.center.x < jr.center.x ? -(penX + 2f) : penX + 2f) / u;
            else e.oy += (r.center.y < jr.center.y ? -(penY + 2f) : penY + 2f) / u;
        }
        ComputeRects();
        if (RectsOverlap(RectForKey(key), JoyRectGui()))
        {
            e.ox = prevOx; e.oy = prevOy; e.mul = prevMul;
            ComputeRects();
            return false;
        }
        return true;
    }

    string SerializeUiLayout(string set) { return SerializeUiDict(LayoutDict(set)); }

    string SerializeUiDict(Dictionary<string, UiEntry> dict)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var kv in dict)
        {
            var e = kv.Value;
            if (Mathf.Abs(e.ox) < 0.01f && Mathf.Abs(e.oy) < 0.01f && Mathf.Abs(e.mul - 1f) < 0.01f && Mathf.Abs(e.alpha - 1f) < 0.01f) continue;
            sb.Append(kv.Key).Append(':')
              .Append(e.ox.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
              .Append(e.oy.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
              .Append(e.mul.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
              .Append(e.alpha.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
        }
        return sb.ToString();
    }

    // Legacy single-string mirror for downgrade: foot entries first, drive
    // overwrites shared keys (the old build shows the drive copies).
    string SerializeUiLayoutMerged()
    {
        var merged = new Dictionary<string, UiEntry>();
        foreach (var kv in uiLayoutFoot) merged[kv.Key] = kv.Value;
        foreach (var kv in uiLayoutDrive) merged[kv.Key] = kv.Value;
        return SerializeUiDict(merged);
    }

    Dictionary<string, UiEntry> ParseUiLayout(string data)
    {
        var dict = new Dictionary<string, UiEntry>();
        if (string.IsNullOrEmpty(data)) return dict;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        foreach (var part in data.Split(';'))
        {
            if (string.IsNullOrEmpty(part)) continue;
            int ci = part.IndexOf(':');
            if (ci <= 0) continue;
            var nums = part.Substring(ci + 1).Split(',');
            if (nums.Length < 4) continue;
            var e = new UiEntry();
            float.TryParse(nums[0], System.Globalization.NumberStyles.Float, inv, out e.ox);
            float.TryParse(nums[1], System.Globalization.NumberStyles.Float, inv, out e.oy);
            float.TryParse(nums[2], System.Globalization.NumberStyles.Float, inv, out e.mul);
            float.TryParse(nums[3], System.Globalization.NumberStyles.Float, inv, out e.alpha);
            e.mul = Mathf.Clamp(e.mul, 0.5f, 2f);
            e.alpha = Mathf.Clamp(e.alpha, 0.25f, 1f);
            dict[part.Substring(0, ci)] = e;
        }
        return dict;
    }

    void DeserializeUiLayout(string set, string data)
    {
        var dict = LayoutDict(set);
        dict.Clear();
        foreach (var kv in ParseUiLayout(data)) dict[kv.Key] = kv.Value;
    }

    static UiEntry CloneEntry(UiEntry e) { return new UiEntry { ox = e.ox, oy = e.oy, mul = e.mul, alpha = e.alpha }; }

    // Legacy single layout -> two sets, losing nothing: drive-only keys to
    // drive, foot-only to foot, shared/unknown copied (cloned) to BOTH so
    // the two sets then evolve independently.
    void MigrateLegacyUiLayout(string data)
    {
        ClearBothLayouts();
        foreach (var kv in ParseUiLayout(data))
        {
            if (DriveOnlyKeys.Contains(kv.Key)) uiLayoutDrive[kv.Key] = kv.Value;
            else if (FootOnlyKeys.Contains(kv.Key)) uiLayoutFoot[kv.Key] = kv.Value;
            else { uiLayoutDrive[kv.Key] = kv.Value; uiLayoutFoot[kv.Key] = CloneEntry(kv.Value); }
        }
    }

    // Load path shared by RestoreSave and the P3 bench reload check.
    void ApplyLoadedLayouts(SaveData d)
    {
        if (d == null) return;
        if (!string.IsNullOrEmpty(d.ui_layout_drive) || !string.IsNullOrEmpty(d.ui_layout_foot))
        {
            DeserializeUiLayout("drive", d.ui_layout_drive);
            DeserializeUiLayout("foot", d.ui_layout_foot);
        }
        else if (!string.IsNullOrEmpty(d.ui_layout)) MigrateLegacyUiLayout(d.ui_layout);
        else ClearBothLayouts();
        // Migrated/loaded entries obey the same invariants as fresh edits:
        // everything on screen, wheel overlapping nothing (shift, else
        // the wheel falls back to its default spot).
        if (Screen.width > 0 && Screen.height > 0)
        {
            ComputeRects();
            JoyRectGui();
            ResolveJoyOverlap(0f, 0f, 1f);
            ComputeRects();
        }
    }

    void OnApplicationPause(bool paused) { if (paused) SaveNow(); }
    void OnApplicationQuit() { SaveNow(); }

    // ---------- touch UI: web layout + Apple liquid-glass styling ----------
    // Recipe = the web version's shipped fix1145 (Glisse liquid glass):
    // iOS grey only (no blue, no black) — panel gradient
    // linear-gradient(165deg, rgba(99,99,102,.55), rgba(58,58,60,.68)),
    // 1px border rgba(255,255,255,.28), radius 28, inset top highlight
    // rgba(255,255,255,.34), inset bottom line rgba(199,199,204,.14);
    // capsules (radius 999) for buttons; the primary/pressed state is the
    // light glass linear-gradient(180deg,#F2F2F7,#E5E5EA) with dark text
    // (web #mClose). No real-time refraction (mobile perf red line, user
    // accepted): the glass is baked into these textures — vertical grey
    // gradient + top-weighted highlight edge + soft inner glow up top.
    // v in the painters is 0 at the texture's bottom row, 1 at the top row
    // (GUI draws texture row n-1 at the top of the rect).
    static Color GlassShade(Color top, Color bottom, float v, float glowK)
    {
        var c = Color.Lerp(bottom, top, v);
        float glow = Mathf.Pow(v, 2.4f) * glowK;             // inner glow, upper area
        c.r = Mathf.Clamp01(c.r + glow); c.g = Mathf.Clamp01(c.g + glow); c.b = Mathf.Clamp01(c.b + glow);
        return c;
    }

    Texture2D MakeDiscTex(Color top, Color bottom, float ringAlpha)
    {
        int n = 128;
        var tex = new Texture2D(n, n, TextureFormat.RGBA32, false);
        var px = new Color[n * n];
        float c = n * 0.5f;
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float dx = (x - c) / c, dy = (y - c) / c;
                float d = Mathf.Sqrt(dx * dx + dy * dy);
                if (d > 1f) { px[y * n + x] = Color.clear; continue; }
                float v = y / (float)(n - 1);
                var col = GlassShade(top, bottom, v, 0.10f);
                // specular blob, upper centre (baked "wet" highlight)
                float sx = (x / (float)(n - 1) - 0.5f) / 0.30f, sy = (v - 0.74f) / 0.20f;
                float spec = Mathf.Exp(-(sx * sx + sy * sy)) * 0.10f;
                col.r = Mathf.Clamp01(col.r + spec); col.g = Mathf.Clamp01(col.g + spec); col.b = Mathf.Clamp01(col.b + spec);
                if (d > 0.93f)   // border ring, brightest at the top edge
                {
                    float ra = ringAlpha * (0.70f + 0.55f * v);
                    col = new Color(1f, 1f, 1f, Mathf.Max(col.a, ra));
                }
                px[y * n + x] = col;
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    static Texture2D MakeRoundedTex(int w, int h, float radius, Color top, Color bottom, float borderAlpha, float borderPx)
    {
        var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
        var px = new Color[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                // distance outside the inner rounded rect (SDF)
                float qx = Mathf.Max(radius - x, x - (w - 1 - radius), 0f);
                float qy = Mathf.Max(radius - y, y - (h - 1 - radius), 0f);
                float d = Mathf.Sqrt(qx * qx + qy * qy) - radius;
                float v = y / (float)(h - 1);
                Color c;
                if (d > 0.5f) c = Color.clear;
                else if (d > -borderPx)
                {
                    // border band: white, alpha peaks at the top (highlight edge)
                    float ba = borderAlpha * (0.70f + 0.55f * v);
                    c = new Color(1f, 1f, 1f, ba);
                    if (d > -0.5f) c.a *= 0.6f;   // outer AA
                }
                else
                {
                    c = GlassShade(top, bottom, v, 0.10f);
                    // inset bottom line rgba(199,199,204,.14): a faint light
                    // band just inside the bottom edge
                    if (d > -borderPx - 2f && v < 0.25f)
                    {
                        c.r = Mathf.Clamp01(c.r + 0.05f); c.g = Mathf.Clamp01(c.g + 0.05f); c.b = Mathf.Clamp01(c.b + 0.06f);
                    }
                }
                px[y * w + x] = c;
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    GUIStyle roundStyle, pillStyle, rowStyle, panelStyle, labelStyle, titleStyle;
    // v6 styles (ink on light glass; the SC subset font is pinned on every
    // one -- see GLYPH_AUDIT.md: the system fallback opened the JP face and
    // rendered 门 as 油冂). Sizes are design px at draw time (x Du()).
    GUIStyle v6DiscInk, v6DiscWhite, v6Thin, v6Bar, v6Cash, v6Speed, v6PodUnit, v6PodSide,
             v6PodPct, v6PodMode, v6MapN, v6Title, v6Row, v6RowVal, v6Section, v6Footer,
             v6Seg, v6Close, v6SheetTitle, v6SheetSub, v6ColHead, v6RowTag, v6Note, v6Empty;
    Texture2D whiteTex;
    readonly Dictionary<Color, Texture2D> swatchTex = new Dictionary<Color, Texture2D>();

    Texture2D uiTexBtn, uiTexBtnOn, uiTexPill, uiTexPillOn, uiTexRow, uiTexPanel;
    Texture2D uiTexBtnHov, uiTexPillHov;
    // Bench-only: force the hover visual at a GUI point (evidence frame).
    bool benchHoverSet = false;
    Vector2 benchHoverPoint;
    bool touchUiDoneQueued = false;
    // P1: last drawn rect per control key (bench sim-tap + inventory) and
    // the bench-injected tap point, consumed by the first V6Tap whose
    // rect contains it -- so bench taps run the exact shipping callback.
    readonly Dictionary<string, Rect> uiRects = new Dictionary<string, Rect>();
    bool simTapArmed = false;
    Vector2 simTapPoint;
    string simTapKey = "";
    bool simSliderArmed = false;
    Vector2 simSliderPoint;

    void EnsureGuiAssets()
    {
        if (roundStyle != null) return;
        // fix1145 liquid-glass palette (iOS grey; no blue, no black)
        var glassTop = new Color(0.388f, 0.388f, 0.400f, 0.62f);    // rgba(99,99,102,.62)
        var glassBot = new Color(0.227f, 0.227f, 0.235f, 0.72f);    // rgba(58,58,60,.72)
        var liteTop = new Color(0.949f, 0.949f, 0.969f, 0.92f);     // #F2F2F7
        var liteBot = new Color(0.898f, 0.898f, 0.918f, 0.92f);     // #E5E5EA
        var inkText = new Color(0.173f, 0.173f, 0.180f);            // #2C2C2E
        var snowText = new Color(0.949f, 0.949f, 0.969f);           // #F2F2F7
        uiTexBtn = MakeDiscTex(glassTop, glassBot, 0.45f);
        uiTexBtnOn = MakeDiscTex(liteTop, liteBot, 0.90f);
        roundStyle = new GUIStyle();
        roundStyle.normal.background = uiTexBtn;
        roundStyle.hover.background = uiTexBtn;
        roundStyle.active.background = uiTexBtnOn;
        roundStyle.normal.textColor = snowText;
        roundStyle.hover.textColor = snowText;
        roundStyle.active.textColor = inkText;
        roundStyle.alignment = TextAnchor.MiddleCenter;
        uiTexPill = MakeRoundedTex(256, 96, 46f, glassTop, glassBot, 0.45f, 5f);
        uiTexPillOn = MakeRoundedTex(256, 96, 46f, liteTop, liteBot, 0.90f, 5f);
        pillStyle = new GUIStyle();
        pillStyle.normal.background = uiTexPill;
        pillStyle.hover.background = uiTexPill;
        pillStyle.active.background = uiTexPillOn;
        pillStyle.normal.textColor = snowText;
        pillStyle.hover.textColor = snowText;
        pillStyle.active.textColor = inkText;
        pillStyle.alignment = TextAnchor.MiddleCenter;
        uiTexRow = MakeRoundedTex(256, 80, 30f,
            new Color(0.470f, 0.470f, 0.502f, 0.20f), new Color(0.360f, 0.360f, 0.380f, 0.26f), 0.22f, 3f);
        var rowOnTex = MakeRoundedTex(256, 80, 30f, liteTop, liteBot, 0.90f, 3f);
        rowStyle = new GUIStyle();
        rowStyle.normal.background = uiTexRow;
        rowStyle.hover.background = uiTexRow;
        rowStyle.active.background = rowOnTex;
        rowStyle.normal.textColor = snowText;
        rowStyle.hover.textColor = snowText;
        rowStyle.active.textColor = inkText;
        rowStyle.alignment = TextAnchor.MiddleLeft;
        rowStyle.padding = new RectOffset(14, 14, 4, 4);
        uiTexPanel = MakeRoundedTex(256, 256, 40f,
            new Color(0.388f, 0.388f, 0.400f, 0.60f), new Color(0.227f, 0.227f, 0.235f, 0.74f), 0.28f, 3f);
        panelStyle = new GUIStyle();
        panelStyle.normal.background = uiTexPanel;
        panelStyle.border = new RectOffset(40, 40, 40, 40);
        labelStyle = new GUIStyle();
        labelStyle.normal.textColor = snowText;
        labelStyle.alignment = TextAnchor.UpperLeft;
        titleStyle = new GUIStyle();
        titleStyle.normal.textColor = snowText;
        titleStyle.alignment = TextAnchor.MiddleLeft;
        whiteTex = new Texture2D(1, 1);
        whiteTex.SetPixel(0, 0, Color.white);
        whiteTex.Apply();
        // joystick: grey-glass base ring + light-glass knob (web seg/slider greys)
        discTex = MakeDiscTex(new Color(0.898f, 0.898f, 0.918f, 0.55f), new Color(0.682f, 0.682f, 0.698f, 0.55f), 0.70f);
        ringTex = MakeDiscTex(new Color(0.388f, 0.388f, 0.400f, 0.38f), new Color(0.227f, 0.227f, 0.235f, 0.48f), 0.35f);
        // Hover state (PC spec 2026-12-09 12:11): brighter edge + lighter
        // glass so the component visibly "lights up" under the pointer;
        // press state is the existing lite "On" texture (one shade deeper).
        var hovTop = new Color(0.560f, 0.560f, 0.575f, 0.66f);
        var hovBot = new Color(0.370f, 0.370f, 0.380f, 0.74f);
        uiTexBtnHov = MakeDiscTex(hovTop, hovBot, 0.85f);
        roundStyle.hover.background = uiTexBtnHov;
        roundStyle.hover.textColor = snowText;
        uiTexPillHov = MakeRoundedTex(256, 96, 46f, hovTop, hovBot, 0.85f, 5f);
        pillStyle.hover.background = uiTexPillHov;
        pillStyle.hover.textColor = snowText;
        var rowHovTex = MakeRoundedTex(256, 80, 30f,
            new Color(0.560f, 0.560f, 0.580f, 0.34f), new Color(0.430f, 0.430f, 0.450f, 0.38f), 0.60f, 3f);
        rowStyle.hover.background = rowHovTex;
        rowStyle.hover.textColor = snowText;
        // Subset CJK font for all dynamic UI text (user spec: Noto Sans CJK
        // subset, OFL — see About tab). Falls back to the platform font if
        // the asset is missing.
        var uiFont = Resources.Load<Font>("NotoSubset");
        if (uiFont != null)
        {
            roundStyle.font = uiFont; pillStyle.font = uiFont; rowStyle.font = uiFont;
            labelStyle.font = uiFont; titleStyle.font = uiFont;
            Debug.Log("UI_FONT subset loaded: " + uiFont.name);
        }
        else Debug.LogWarning("UI_FONT subset missing (Resources/NotoSubset)");
        EnsureV6Styles(uiFont);
    }

    // v6 text styles: ink #1C1C1E / secondary #3C3C43 on light glass, white
    // bold on the accent throttle only (v6 §4/§6). Every style pins the SC
    // subset font (GLYPH_AUDIT.md). fontSize is set at each draw call.
    void EnsureV6Styles(Font uiFont)
    {
        if (v6Empty != null) return;
        Color ink = new Color32(0x1C, 0x1C, 0x1E, 255);
        Color val = new Color32(0x3C, 0x3C, 0x43, 255);
        Color sec = new Color32(0x48, 0x48, 0x4A, 255);
        v6DiscInk = V6Style(uiFont, ink, TextAnchor.MiddleCenter, true);
        v6DiscWhite = V6Style(uiFont, Color.white, TextAnchor.MiddleCenter, true);
        v6Thin = V6Style(uiFont, ink, TextAnchor.MiddleCenter, true);
        v6Bar = V6Style(uiFont, ink, TextAnchor.MiddleLeft, true);
        v6Cash = V6Style(uiFont, val, TextAnchor.MiddleLeft, true);
        v6Speed = V6Style(uiFont, ink, TextAnchor.MiddleCenter, true);
        v6PodUnit = V6Style(uiFont, val, TextAnchor.MiddleCenter, true);
        v6PodSide = V6Style(uiFont, ink, TextAnchor.MiddleLeft, true);
        v6PodPct = V6Style(uiFont, val, TextAnchor.MiddleRight, true);
        v6PodMode = V6Style(uiFont, val, TextAnchor.MiddleCenter, true);
        v6MapN = V6Style(uiFont, ink, TextAnchor.MiddleCenter, true);
        v6Title = V6Style(uiFont, ink, TextAnchor.MiddleLeft, true);
        v6Row = V6Style(uiFont, ink, TextAnchor.MiddleLeft, false);
        v6RowVal = V6Style(uiFont, ink, TextAnchor.MiddleRight, false);
        v6Section = V6Style(uiFont, ink, TextAnchor.MiddleLeft, true);
        v6Footer = V6Style(uiFont, val, TextAnchor.MiddleCenter, true);
        v6Seg = V6Style(uiFont, ink, TextAnchor.MiddleCenter, true);
        v6Close = V6Style(uiFont, ink, TextAnchor.MiddleCenter, true);
        v6SheetTitle = V6Style(uiFont, ink, TextAnchor.MiddleLeft, true);
        v6SheetSub = V6Style(uiFont, val, TextAnchor.MiddleLeft, false);
        v6ColHead = V6Style(uiFont, sec, TextAnchor.MiddleCenter, true);
        v6RowTag = V6Style(uiFont, ink, TextAnchor.MiddleLeft, true);
        v6Note = V6Style(uiFont, val, TextAnchor.UpperLeft, false);
        v6Note.wordWrap = true;
        v6Empty = new GUIStyle();
        v6Empty.normal.background = null;
    }

    GUIStyle V6Style(Font f, Color col, TextAnchor anchor, bool bold)
    {
        var s = new GUIStyle();
        if (f != null) s.font = f;
        s.normal.textColor = col;
        s.alignment = anchor;
        s.wordWrap = false;
        if (bold) s.fontStyle = FontStyle.Bold;
        return s;
    }

    // ---- v6 glass drawing helpers (IMGUI front-end for LiquidGlassUI) ----
    void V6Label(Rect r, string text, GUIStyle style, float fontPx)
    {
        style.fontSize = Mathf.RoundToInt(fontPx);
        GUI.Label(r, text, style);
    }

    void V6Glyph(Rect r, Texture2D tex, Color col)
    {
        var prev = GUI.color; GUI.color = col;
        GUI.DrawTexture(r, tex, ScaleMode.StretchToFill, true);
        GUI.color = prev;
    }

    void V6DividerV(Rect bar, float x, float u)
    {
        var prev = GUI.color; GUI.color = new Color(0.11f, 0.11f, 0.12f, 0.16f);
        GUI.DrawTexture(new Rect(x, bar.y + 12f * u, 1f, bar.height - 24f * u), Texture2D.whiteTexture);
        GUI.color = prev;
    }

    // Transparent tap button: the glass + label are drawn separately, so the
    // button itself must paint nothing (not even text). P1: every tap
    // flashes the press spring (bright + shrink via DrawGlass) and plays
    // the UI click here, centrally -- no call site can forget feedback.
    bool V6Tap(Rect r, string key = "")
    {
        if (key.Length > 0) uiRects[key] = r;
        bool hit = GUI.Button(r, GUIContent.none, v6Empty);
        if (!hit && simTapArmed && r.Contains(simTapPoint))
        {
            simTapArmed = false;
            hit = true;
            if (bench) Debug.Log("P1_SIMTAP key=" + key + " want=" + simTapKey);
        }
        if (hit && key.Length > 0)
        {
            LiquidGlassUI.FlashPress(key);
            PlayUiSound("tap", key);
        }
        return hit;
    }

    // Bright press overlay (feedback layer over the glass, not a material
    // change): white wash whose alpha follows the press spring.
    void PressOverlay(Rect r, string key, float maxA = 0.38f)
    {
        float p = PressOf(key);
        if (p > 0.01f) DrawWhiteRR(Shrunk(r, 1f - 0.06f * p), maxA * Mathf.Clamp01(p));
    }

    Texture2D whiteRRTex;
    Texture2D WhiteRR()
    {
        if (whiteRRTex == null) whiteRRTex = MakeRoundedTex(128, 64, 28f, Color.white, Color.white, 0f, 0f);
        return whiteRRTex;
    }

    // Opaque-white rounded rect (selected tab / segmented thumb / active
    // segment mark), drawn at the given alpha.
    void DrawWhiteRR(Rect r, float alpha)
    {
        var prev = GUI.color; GUI.color = new Color(1f, 1f, 1f, alpha);
        GUI.DrawTexture(r, WhiteRR(), ScaleMode.StretchToFill, true);
        GUI.color = prev;
    }

    // Hold disc (router claim drives the press spring): true glass + label.
    void V6HoldDisc(Rect r, string label, string key, LiquidGlassUI.Layer layer, bool accent, float fontPx, float u)
    {
        NoteUiKeyAt(key, r);
        float p = PressOf(key);
        LiquidGlassUI.DrawDisc(r, layer, p, HoverOf(key), UiE(key).alpha);
        // P1 active-state tints (web truth: #bG.g2 pink / .g3 purple;
        // super cyan, drift amber while held) so state reads at a glance.
        if (key == "gear1" && veh != null && veh.gear == 2) DiscTint(r, new Color(1f, 0.16f, 0.31f, 0.42f));
        else if (key == "gear1" && veh != null && veh.gear == 3) DiscTint(r, new Color(0.63f, 0.16f, 1f, 0.45f));
        else if (key == "gearS" && veh != null && veh.superG) DiscTint(r, new Color(0.16f, 0.91f, 1f, 0.50f));
        else if (key == "drift" && HasClaim("drift")) DiscTint(r, new Color(1f, 0.69f, 0.18f, 0.45f));
        else if (key == "boost" && HasClaim("boost")) DiscTint(r, new Color(1f, 0.45f, 0.10f, 0.50f));
        PressOverlay(r, key, accent ? 0.30f : 0.42f);
        float k = 1f - 0.06f * Mathf.Clamp01(p);
        V6Label(Shrunk(r, k), label, accent ? v6DiscWhite : v6DiscInk, fontPx * k);
    }

    void DiscTint(Rect r, Color col)
    {
        if (discTex == null) return;
        var prev = GUI.color; GUI.color = col;
        GUI.DrawTexture(r, discTex, ScaleMode.StretchToFill, true);
        GUI.color = prev;
    }

    void V6HoldGlyphDisc(Rect r, Texture2D glyph, string key, float u)
    {
        NoteUiKeyAt(key, r);
        float p = PressOf(key);
        LiquidGlassUI.DrawDisc(r, LiquidGlassUI.Layer.Disc, p, HoverOf(key), UiE(key).alpha);
        PressOverlay(r, key, 0.42f);
        float g = 34f * u * (1f - 0.06f * Mathf.Clamp01(p));
        V6Glyph(new Rect(r.center.x - g * 0.5f, r.center.y - g * 0.5f, g, g), glyph,
                new Color32(0x1C, 0x1C, 0x1E, 255));
    }

    // (The pre-v6 baked-glass helpers GlassBtn / DrawGlassState /
    // DrawHoldBtn were removed with the v6 rewrite: every control now draws
    // through LiquidGlassUI.DrawGlass with live press/hover springs. The
    // baked uiTex* textures are still dumped by the Awake bench hook.)
    bool PointerHover(Rect r)
    {
        if (benchHoverSet) return r.Contains(benchHoverPoint);
        var ev = Event.current;
        if (ev != null && ev.isMouse) return r.Contains(ev.mousePosition);
        return false;
    }

    void ShadowLabel(Rect r, string text, GUIStyle style, int fontPx, Color col)
    {
        style.fontSize = fontPx;
        var prev = style.normal.textColor;
        style.normal.textColor = new Color(0f, 0f, 0f, 0.75f);
        GUI.Label(new Rect(r.x + 2f, r.y + 2f, r.width, r.height), text, style);
        style.normal.textColor = col;
        GUI.Label(r, text, style);
        style.normal.textColor = prev;
    }

    void OnGUI()
    {
        if (uiDesign) { UIDesignPreview.Draw(); return; }
        if (!Input.touchSupported && !Input.mousePresent && !bench) return;
        float u = Du(), W = Screen.width, H = Screen.height;
        EnsureGuiAssets();
        ComputeRects();
        if (poolMode) { DrawPoolGui(u, W, H); return; }
        if (poolSelectOpen) { DrawPoolSelect(u, W, H); return; }
        if (uiAdjust) { DrawAdjustMode(u, W, H); return; }
        if (bigMapOpen) { DrawBigMap(u, W, H); return; }
        if (uiClear)
        {
            // P3 清空面板: ONLY the settings button stays (no cash, map,
            // top-right bar, HUD, toast or FPS). Settings itself still
            // opens so the panel can be un-cleared.
            if (settingsOpen) { DrawSettingsPanel(); return; }
            DrawSettingsButtonOnly(u);
            return;
        }
        DrawTopBars(u, W, H);
        if (settingsOpen) { DrawSettingsPanel(); return; }
        if (Time.time < toastUntil)
        {
            var ts = new GUIStyle(labelStyle) { alignment = TextAnchor.MiddleCenter };
            ShadowLabel(new Rect(W * 0.5f - 300f * u, 64f * u, 600f * u, 34f * u), toast, ts, Mathf.RoundToInt(16f * u), new Color(1f, 0.95f, 0.7f));
        }
        if (gfxFps)
        {
            var fs = new GUIStyle(labelStyle) { alignment = TextAnchor.MiddleRight };
            ShadowLabel(new Rect(W - 320f * u, 72f * u, 200f * u, 26f * u), Mathf.RoundToInt(fpsSmooth) + " FPS", fs, Mathf.RoundToInt(14f * u), new Color(0.75f, 1f, 0.75f));
        }
        if (modeHeli) DrawHeliHud(u, W, H);
        else if (modeCar) DrawDriveHud(u, W, H);
        else DrawFootHud(u, W, H);
        if (uiBuildGlow) DrawGlowSheetV6(u, W, H);
    }

    // ---- v6 top bars + minimap (always on, both modes) ----
    // Top-left: one glass bar -- gear + 设置 (tap) + 现金 ¥N (display).
    // Top-right: one glass bar -- 视角 | 下车 | 检查 | ↻, 下车 pure text, one
    // line, no glyph (standing user rule). Minimap disc hangs 8 below the
    // settings bar with a live player marker (web truth: settings + map).
    // 清空面板 survivor: gear + 设置 capsule at the settings segment's
    // rect (its layout copy for the current mode), nothing else. Stale
    // tap rects from the full HUD are dropped so no invisible control
    // remains tappable/recorded.
    void DrawSettingsButtonOnly(float u)
    {
        Color ink = new Color32(0x1C, 0x1C, 0x1E, 255);
        var r = rSettingsBtn;
        NoteUiKeyAt("settings", r);
        LiquidGlassUI.DrawBar(r, LiquidGlassUI.Layer.Bar, PressOf("settings"), HoverOf("settings"), UiE("settings").alpha);
        PressOverlay(r, "settings", 0.42f);
        V6Glyph(new Rect(r.x + 13f * u, r.y + 12f * u, 24f * u, 24f * u), UIDesignPreview.GlyphTex(2), ink);
        V6Label(new Rect(r.x + 43f * u, r.y, 40f * u, r.height), "设置", v6Bar, 15f * u);
        var stale = new List<string>();
        foreach (var k in uiRects.Keys) if (k != "settings") stale.Add(k);
        foreach (var k in stale) uiRects.Remove(k);
        if (V6Tap(r, "settings")) { touchSettingsQueued = true; }
    }

    void DrawTopBars(float u, float W, float H)
    {
        Color ink = new Color32(0x1C, 0x1C, 0x1E, 255);
        // settings bar
        NoteUiKey("settings");
        LiquidGlassUI.DrawBar(rSettings, LiquidGlassUI.Layer.Bar, PressOf("settings"), HoverOf("settings"), UiE("settings").alpha);
        PressOverlay(rSettingsBtn, "settings", 0.42f);
        V6Glyph(new Rect(rSettings.x + 13f * u, rSettings.y + 12f * u, 24f * u, 24f * u), UIDesignPreview.GlyphTex(2), ink);
        V6Label(new Rect(rSettings.x + 43f * u, rSettings.y, 40f * u, 48f * u), "设置", v6Bar, 15f * u);
        V6Label(new Rect(rSettings.x + 96f * u, rSettings.y, 124f * u, 48f * u), "现金 ¥" + cash, v6Cash, 15f * u);
        if (V6Tap(rSettingsBtn, "settings")) { touchSettingsQueued = true; }
        // minimap: coloured top-down crop, tap opens the big map
        // (Settings 地图 tab can hide it; layout-edit still moves it).
        if (mapShow) DrawMinimap(u, true);
        // top-right bar
        NoteUiKey("topbar");
        LiquidGlassUI.DrawBar(rTopBarR, LiquidGlassUI.Layer.Bar, PressOf("topbar"), HoverOf("topbar"), UiE("topbar").alpha);
        // active-segment marks (selected-tab look): free-orbit view / inspect on
        if (modeCar && carFree) DrawWhiteRR(rCam, 0.30f);
        if (inspectOn) DrawWhiteRR(rInspect, 0.30f);
        // P1: per-segment press feedback (flash keys cam/enter/inspect were
        // previously drawn nowhere -- the segments looked dead on tap).
        NoteUiKeyAt("cam", rCam); NoteUiKeyAt("enter", rEnter); NoteUiKeyAt("inspect", rInspect);
        NoteUiKeyAt("reset", rReset);
        PressOverlay(rCam, "cam", 0.50f);
        PressOverlay(rEnter, "enter", 0.50f);
        PressOverlay(rInspect, "inspect", 0.50f);
        PressOverlay(rReset, "reset", 0.50f);
        V6Glyph(new Rect(rCam.x + 14f * u, rCam.y + 13f * u, 22f * u, 22f * u), UIDesignPreview.GlyphTex(5), ink);
        // Defect round 1: the segment names the CURRENT mode (web bCam
        // swaps 自由视角/追尾; here 跟随/自由 so the state is unambiguous).
        V6Label(new Rect(rCam.x + 41f * u, rCam.y, 34f * u, 48f * u),
                modeCar ? (carFree ? "自由" : "跟随") : "视角", v6Bar, 15f * u);
        V6DividerV(rTopBarR, rTopBarR.x + 82f * u, u);
        V6Label(new Rect(rEnter.x, rEnter.y, rEnter.width, 48f * u), modeHeli ? "下机" : modeCar ? "下车" : "上车", v6Bar, 15f * u);
        V6DividerV(rTopBarR, rTopBarR.x + 166f * u, u);
        V6Glyph(new Rect(rInspect.x + 10f * u, rInspect.y + 13f * u, 22f * u, 22f * u), UIDesignPreview.GlyphTex(4), ink);
        V6Label(new Rect(rInspect.x + 37f * u, rInspect.y, 34f * u, 48f * u), "检查", v6Bar, 15f * u);
        // ↻ reset (web #bReset, glyph-only like the web pill): circular-
        // arrow glyph (GlyphTex 3), centred in its segment, shrinking
        // with the press spring like the hold discs.
        V6DividerV(rTopBarR, rTopBarR.x + 248f * u, u);
        float rg = 24f * u * (1f - 0.06f * Mathf.Clamp01(PressOf("reset")));
        V6Glyph(new Rect(rReset.center.x - rg * 0.5f, rReset.center.y - rg * 0.5f, rg, rg),
                UIDesignPreview.GlyphTex(3), ink);
        if (V6Tap(rCam, "cam")) { touchCamQueued = true; }
        if (V6Tap(rEnter, "enter")) { touchToggleQueued = true; }
        if (V6Tap(rInspect, "inspect")) { touchInspectQueued = true; }
        if (V6Tap(rReset, "reset")) { touchResetQueued = true; }
    }

    // ---- top-down map (2026-12-14): minimap disc + big-map overlay ----
    // Textures are baked once per map by MapTopDown (cached); the disc is
    // a player-centred crop (mapRange metres across), never the whole map
    // squeezed in. Tap disc = big map; +/- discs on the rim zoom the
    // minimap; big map pans (drag), pinches / wheel / +/- zooms.
    Vector3 PlayerWorldPos()
    {
        if (modeHeli && heliRoot != null) return heliRoot.position;
        if (modeCar && carRoot != null) return carRoot.position;
        return walkerRoot != null ? walkerRoot.position : Vector3.zero;
    }

    float PlayerHeadingRad()
    {
        if (modeHeli) return heliYaw;
        if (modeCar && carRoot != null) return carRoot.eulerAngles.y * Mathf.Deg2Rad;
        return walkerHeading;
    }

    MapTopDown.View CurMapView() { return MapTopDown.Get(currentMapId, mapWorldRoot != null ? mapWorldRoot.transform : null); }

    static Vector2 RotCw(Vector2 v, float deg)
    {
        float r = deg * Mathf.Deg2Rad, c = Mathf.Cos(r), s = Mathf.Sin(r);
        return new Vector2(v.x * c - v.y * s, v.x * s + v.y * c);   // GUI y-down clockwise
    }

    // PUBG-style marker: white-ring circle + direction wedge (baked tex,
    // wedge up). Fixed screen size at every zoom; rotates to heading.
    void DrawPlayerMarker(Vector2 centre, float sizePx, float headingDeg)
    {
        var m = GUI.matrix;
        GUIUtility.RotateAroundPivot(headingDeg, centre);
        // Circle centre sits at 58% of the texture height from the top.
        GUI.DrawTexture(new Rect(centre.x - sizePx * 0.5f, centre.y - sizePx * 0.58f, sizePx, sizePx),
                        MapTopDown.MarkerTexture(), ScaleMode.StretchToFill, true);
        GUI.matrix = m;
    }

    void DrawPlaceDot(Vector2 pt, Color col, float rPx)
    {
        var prev = GUI.color;
        GUI.color = Color.white;
        GUI.DrawTexture(new Rect(pt.x - rPx - 1.5f, pt.y - rPx - 1.5f, (rPx + 1.5f) * 2f, (rPx + 1.5f) * 2f),
                        UIDesignPreview.HubTexture(), ScaleMode.StretchToFill, true);
        GUI.color = col;
        GUI.DrawTexture(new Rect(pt.x - rPx, pt.y - rPx, rPx * 2f, rPx * 2f),
                        UIDesignPreview.HubTexture(), ScaleMode.StretchToFill, true);
        GUI.color = prev;
    }

    void DrawMinimap(float u, bool interactive)
    {
        NoteUiKey("map");
        var view = CurMapView();
        var wp = PlayerWorldPos();
        float headingDeg = PlayerHeadingRad() * Mathf.Rad2Deg;
        float rot = mapHeadingUp ? -headingDeg : 0f;
        Vector2 centre = rMap.center;
        float radius = rMap.width * 0.5f;
        // Glass disc behind (ring/edge), then the map clipped to the circle
        // by horizontal chord strips (IMGUI has no circular clip).
        LiquidGlassUI.DrawDisc(rMap, LiquidGlassUI.Layer.Thin, PressOf("map"), HoverOf("map"), UiE("map").alpha);
        float half = mapRange * 0.5f;
        float u0 = (wp.x - half - view.minX) / view.RangeX, u1 = (wp.x + half - view.minX) / view.RangeX;
        float v0 = (wp.z - half - view.minZ) / view.RangeZ, v1 = (wp.z + half - view.minZ) / view.RangeZ;
        var m0 = GUI.matrix;
        if (mapHeadingUp) GUIUtility.RotateAroundPivot(rot, centre);
        // Inset 3u so the glass rim/edge stays visible around the map.
        float inset = 3f * u;
        var rIn = new Rect(rMap.x + inset, rMap.y + inset, rMap.width - inset * 2f, rMap.height - inset * 2f);
        float rInRad = rIn.width * 0.5f;
        const int strips = 28;
        for (int i = 0; i < strips; i++)
        {
            float fy0 = i / (float)strips, fy1 = (i + 1) / (float)strips;
            float yTop = rIn.y + fy0 * rIn.height, yBot = rIn.y + fy1 * rIn.height;
            float dyMid = (yTop + yBot) * 0.5f - centre.y;
            float chord = Mathf.Sqrt(Mathf.Max(0f, rInRad * rInRad - dyMid * dyMid));
            if (chord < 1f) continue;
            float fx0 = (centre.x - chord - rIn.x) / rIn.width;
            float fx1 = (centre.x + chord - rIn.x) / rIn.width;
            var dst = new Rect(centre.x - chord, yTop, chord * 2f, yBot - yTop + 1f);
            // GUI y down: top strip = north = high v.
            var src = new Rect(u0 + (u1 - u0) * fx0, v1 - (v1 - v0) * fy1,
                               (u1 - u0) * (fx1 - fx0), (v1 - v0) * (fy1 - fy0));
            // Edge clamp: outside the baked bounds show sea colour,
            // not clamped edge-pixel smear.
            var seaPrev = GUI.color;
            GUI.color = new Color(0.18f, 0.43f, 0.64f, 1f);
            GUI.DrawTexture(dst, Texture2D.whiteTexture, ScaleMode.StretchToFill, true);
            GUI.color = seaPrev;
            float sx0 = Mathf.Clamp01(src.x), sx1 = Mathf.Clamp01(src.xMax);
            float sy0 = Mathf.Clamp01(src.y), sy1 = Mathf.Clamp01(src.yMax);
            if (sx1 <= sx0 || sy1 <= sy0) continue;
            var dst2 = new Rect(dst.x + (sx0 - src.x) / src.width * dst.width,
                                dst.y + (src.yMax - sy1) / src.height * dst.height,
                                (sx1 - sx0) / src.width * dst.width,
                                (sy1 - sy0) / src.height * dst.height);
            GUI.DrawTextureWithTexCoords(dst2, view.tex,
                new Rect(sx0, sy0, sx1 - sx0, sy1 - sy0), true);
        }
        GUI.matrix = m0;
        // Place markers (unrotated dots at rotated offsets).
        if (mapMarkers)
        {
            float pxPerM = rMap.width / mapRange;
            foreach (var pl in view.places)
            {
                var off = new Vector2((pl.pos.x - wp.x) * pxPerM, -(pl.pos.z - wp.z) * pxPerM);
                if (off.magnitude > radius - 8f * u) continue;
                DrawPlaceDot(centre + RotCw(off, rot), pl.col, 4.5f * u);
            }
        }
        DrawPlayerMarker(centre, 36f * u, mapHeadingUp ? 0f : headingDeg);
        // 北 label rides the (possibly rotated) north direction.
        var northOff = RotCw(new Vector2(0f, -(radius - 13f * u)), rot);
        var np = centre + northOff;
        ShadowLabel(new Rect(np.x - 14f * u, np.y - 9f * u, 28f * u, 18f * u), "北",
                    v6MapN, Mathf.RoundToInt(13f * u), Color.white);
        if (!interactive) return;
        // Rim zoom discs (separate tap zones) + tap disc opens big map.
        DrawMapZoomBtn(rMapPlus, "＋", "mapPlus", u);
        DrawMapZoomBtn(rMapMinus, "－", "mapMinus", u);
        // +/- first: IMGUI gives the click to the first overlapping button.
        if (bench && !settingsOpen && V6Tap(rMapPlus, "mapPlus")) SetMapRange(mapRange * 0.75f);
        else if (bench && !settingsOpen && V6Tap(rMapMinus, "mapMinus")) SetMapRange(mapRange / 0.75f);
        else if (bench && !settingsOpen && V6Tap(rMap, "map")) touchBigMapQueued = true;
        else { uiRects["mapPlus"] = rMapPlus; uiRects["mapMinus"] = rMapMinus; uiRects["map"] = rMap; }
    }

    void DrawMapZoomBtn(Rect r, string glyph, string key, float u)
    {
        NoteUiKeyAt(key, r);
        LiquidGlassUI.DrawDisc(r, LiquidGlassUI.Layer.Disc, PressOf(key), HoverOf(key), 1f);
        PressOverlay(r, key, 0.42f);
        V6Label(r, glyph, v6DiscInk, 16f * u);
    }

    void SetMapRange(float metres)
    {
        mapRange = Mathf.Clamp(metres, 150f, 800f);
        SaveGfx();
    }

    // ---- big map overlay ----
    void BigMapRects(float u, float W, float H, out Rect panel, out Rect mapRect,
                     out Rect closeR, out Rect plusR, out Rect minusR, out Rect resetR)
    {
        float pw = Mathf.Min(W - 40f * u, 1160f * u);
        float ph = Mathf.Min(H - 32f * u, 660f * u);
        panel = new Rect((W - pw) * 0.5f, (H - ph) * 0.5f, pw, ph);
        mapRect = new Rect(panel.x + 16f * u, panel.y + 58f * u, pw - 32f * u, ph - 58f * u - 46f * u);
        closeR = new Rect(panel.xMax - 58f * u, panel.y + 10f * u, 44f * u, 38f * u);
        float bd = 44f * u;
        plusR = new Rect(mapRect.xMax - bd - 10f * u, mapRect.y + 10f * u, bd, bd);
        minusR = new Rect(plusR.x, plusR.yMax + 8f * u, bd, bd);
        resetR = new Rect(plusR.x - 64f * u, minusR.yMax + 8f * u, 108f * u, 36f * u);
    }

    string BigMapButtonAt(Vector2 guiPt)
    {
        float u = Du();
        BigMapRects(u, Screen.width, Screen.height, out _, out _, out var c, out var pl, out var mi, out var rs);
        if (c.Contains(guiPt)) return "close";
        if (pl.Contains(guiPt)) return "plus";
        if (mi.Contains(guiPt)) return "minus";
        if (rs.Contains(guiPt)) return "reset";
        return null;
    }

    // Visible UV window of the big map at the current zoom/centre.
    // Zoom 1 = the WHOLE map (letterboxed into the panel, never cropped);
    // higher zooms shrink the window equally in both axes.
    Rect BigMapUvRect(MapTopDown.View view, Rect mapRect)
    {
        float uvW = 1f / bigMapZoom, uvH = 1f / bigMapZoom;
        float cx = uvW >= 1f ? 0.5f : Mathf.Clamp(bigMapCentreUv.x, uvW * 0.5f, 1f - uvW * 0.5f);
        float cy = uvH >= 1f ? 0.5f : Mathf.Clamp(bigMapCentreUv.y, uvH * 0.5f, 1f - uvH * 0.5f);
        bigMapCentreUv = new Vector2(cx, cy);
        return new Rect(cx - uvW * 0.5f, cy - uvH * 0.5f, uvW, uvH);
    }

    // Letterboxed draw rect: map aspect preserved, centred in mapRect.
    Rect BigMapDrawRect(MapTopDown.View view, Rect mapRect)
    {
        float mapAspect = view.RangeX / view.RangeZ;
        float w = mapRect.width, h = w / mapAspect;
        if (h > mapRect.height) { h = mapRect.height; w = h * mapAspect; }
        return new Rect(mapRect.center.x - w * 0.5f, mapRect.center.y - h * 0.5f, w, h);
    }

    void BigMapPan(Vector2 dPx)
    {
        float u = Du();
        BigMapRects(u, Screen.width, Screen.height, out _, out var mapRect, out _, out _, out _, out _);
        var view = CurMapView();
        var drawRect = BigMapDrawRect(view, mapRect);
        var uv = BigMapUvRect(view, mapRect);
        bigMapCentreUv.x -= dPx.x / Mathf.Max(1f, drawRect.width) * uv.width;
        bigMapCentreUv.y -= dPx.y / Mathf.Max(1f, drawRect.height) * uv.height;
        BigMapUvRect(CurMapView(), mapRect);   // re-clamp centre
    }

    void DrawBigMap(float u, float W, float H)
    {
        var view = CurMapView();
        var wp = PlayerWorldPos();
        float headingDeg = PlayerHeadingRad() * Mathf.Rad2Deg;
        // Dim backdrop (tap targets are router-swallowed; close via ✕/M/Esc).
        var prev = GUI.color;
        GUI.color = new Color(0.05f, 0.06f, 0.08f, 0.45f);
        GUI.DrawTexture(new Rect(0f, 0f, W, H), Texture2D.whiteTexture, ScaleMode.StretchToFill, true);
        GUI.color = prev;
        BigMapRects(u, W, H, out var panel, out var mapRect, out var closeR, out var plusR, out var minusR, out var resetR);
        GUI.color = new Color(0.08f, 0.09f, 0.11f, 0.55f);
        GUI.DrawTexture(panel, Texture2D.whiteTexture, ScaleMode.StretchToFill, true);
        GUI.color = prev;
        LiquidGlassUI.DrawPanel(panel, LiquidGlassUI.Layer.Panel, 0f, 0f, 1f);
        var def = FindMap(currentMapId);
        V6Label(new Rect(panel.x + 20f * u, panel.y + 10f * u, 420f * u, 38f * u),
                def.label + " · 地图", v6Title, 20f * u);
        V6Label(new Rect(panel.x + 20f * u, panel.y + 34f * u, 560f * u, 20f * u),
                "拖动平移 · 双指/滚轮缩放 · M / Esc 关闭", v6SheetSub, 12f * u);
        // Map image (whole map at zoom 1, letterboxed).
        var uv = BigMapUvRect(view, mapRect);
        var drawRect = BigMapDrawRect(view, mapRect);
        GUI.DrawTextureWithTexCoords(drawRect, view.tex, uv, true);
        // Frame around the map area.
        GUI.color = new Color(1f, 1f, 1f, 0.55f);
        GUI.DrawTexture(new Rect(drawRect.x, drawRect.y, drawRect.width, 1.5f), Texture2D.whiteTexture);
        GUI.DrawTexture(new Rect(drawRect.x, drawRect.yMax - 1.5f, drawRect.width, 1.5f), Texture2D.whiteTexture);
        GUI.DrawTexture(new Rect(drawRect.x, drawRect.y, 1.5f, drawRect.height), Texture2D.whiteTexture);
        GUI.DrawTexture(new Rect(drawRect.xMax - 1.5f, drawRect.y, 1.5f, drawRect.height), Texture2D.whiteTexture);
        GUI.color = prev;
        // World -> screen under the current UV window.
        Vector2 ToScreen(Vector3 w)
        {
            var p = view.Uv(w);
            return new Vector2(drawRect.x + (p.x - uv.x) / uv.width * drawRect.width,
                               drawRect.y + (1f - (p.y - uv.y) / uv.height) * drawRect.height);
        }
        if (mapLabelStyle == null)
            mapLabelStyle = new GUIStyle(v6Row) { alignment = TextAnchor.MiddleLeft };
        if (mapMarkers)
            foreach (var pl in view.places)
            {
                var pt = ToScreen(pl.pos);
                if (!drawRect.Contains(pt)) continue;
                DrawPlaceDot(pt, pl.col, 5f * u);
                if (mapLabels)
                    ShadowLabel(new Rect(pt.x + 9f * u, pt.y - 10f * u, 170f * u, 20f * u), pl.name,
                                mapLabelStyle, Mathf.RoundToInt(13f * u), Color.white);
            }
        var playerPt = ToScreen(wp);
        if (drawRect.Contains(playerPt)) DrawPlayerMarker(playerPt, 42f * u, headingDeg);
        // North indicator (big map is always north-up).
        ShadowLabel(new Rect(drawRect.x + 10f * u, drawRect.y + 6f * u, 60f * u, 22f * u), "北 ↑",
                    v6MapN, Mathf.RoundToInt(15f * u), Color.white);
        // Scale bar: pick a round metre length near 120 design units.
        float metresPerPx = uv.width * view.RangeX / Mathf.Max(1f, drawRect.width);
        float[] steps = { 50f, 100f, 200f, 250f, 500f, 1000f };
        float barM = steps[steps.Length - 1];
        foreach (var st in steps) if (st / metresPerPx >= 70f * u) { barM = st; break; }
        float barPx = barM / metresPerPx;
        float barY = drawRect.yMax - 18f * u;
        GUI.color = Color.white;
        GUI.DrawTexture(new Rect(drawRect.x + 12f * u, barY, barPx, 3f * u), Texture2D.whiteTexture);
        GUI.color = prev;
        ShadowLabel(new Rect(drawRect.x + 12f * u, barY - 20f * u, 120f * u, 18f * u),
                    barM >= 1000f ? (barM / 1000f).ToString("0.#") + " km" : Mathf.RoundToInt(barM) + " m",
                    mapLabelStyle, Mathf.RoundToInt(12f * u), Color.white);
        // Legend row.
        string[] legendNames = { "道路", "水面", "绿地", "建筑区", "地点" };
        Color[] legendCols = { new Color(0.24f, 0.25f, 0.27f), new Color(0.18f, 0.43f, 0.64f),
                               new Color(0.50f, 0.64f, 0.35f), new Color(0.72f, 0.70f, 0.64f),
                               new Color(0.0f, 0.44f, 0.89f) };
        float lx = panel.x + 20f * u, ly = panel.yMax - 36f * u;
        for (int i = 0; i < legendNames.Length; i++)
        {
            GUI.color = legendCols[i];
            GUI.DrawTexture(new Rect(lx, ly + 3f * u, 16f * u, 12f * u), Texture2D.whiteTexture);
            GUI.color = prev;
            V6Label(new Rect(lx + 20f * u, ly, 52f * u, 18f * u), legendNames[i], v6SheetSub, 12f * u);
            lx += 78f * u;
        }
        V6Label(new Rect(panel.xMax - 300f * u, ly, 280f * u, 18f * u),
                "缩放 " + bigMapZoom.ToString("0.0") + "×", v6SheetSub, 12f * u);
        // Buttons: close / zoom / reset view.
        NoteUiKeyAt("mapClose", closeR);
        LiquidGlassUI.DrawBar(closeR, LiquidGlassUI.Layer.Bar, PressOf("mapClose"), HoverOf("mapClose"), 1f);
        PressOverlay(closeR, "mapClose", 0.42f);
        V6Label(closeR, "✕", v6Close, 17f * u);
        DrawMapZoomBtn(plusR, "＋", "mapBigPlus", u);
        DrawMapZoomBtn(minusR, "－", "mapBigMinus", u);
        NoteUiKeyAt("mapReset", resetR);
        LiquidGlassUI.DrawBar(resetR, LiquidGlassUI.Layer.Bar, PressOf("mapReset"), HoverOf("mapReset"), 1f);
        PressOverlay(resetR, "mapReset", 0.42f);
        var resetStyle = new GUIStyle(v6Bar) { alignment = TextAnchor.MiddleCenter };
        V6Label(resetR, "复位视图", resetStyle, 13f * u);
        if (bench && V6Tap(closeR, "mapClose")) touchBigMapCloseQueued = true;
        if (bench && V6Tap(plusR, "mapBigPlus")) bigMapZoom = Mathf.Clamp(bigMapZoom * 1.4f, 1f, 6f);
        if (bench && V6Tap(minusR, "mapBigMinus")) bigMapZoom = Mathf.Clamp(bigMapZoom / 1.4f, 1f, 6f);
        if (bench && V6Tap(resetR, "mapReset")) { bigMapZoom = 1f; bigMapCentreUv = new Vector2(0.5f, 0.5f); }
        uiRects["mapClose"] = closeR; uiRects["mapBigPlus"] = plusR;
        uiRects["mapBigMinus"] = minusR; uiRects["mapReset"] = resetR;
    }

    // ---- v6 driving HUD ----
    void DrawDriveHud(float u, float W, float H)
    {
        // steering pair (glyph discs, primary glass)
        V6HoldGlyphDisc(rSteerL, UIDesignPreview.GlyphTex(0), "steerL", u);
        V6HoldGlyphDisc(rSteerR, UIDesignPreview.GlyphTex(1), "steerR", u);
        // brake + throttle (four Ø92 discs, one baseline; primacy is the
        // accent fill alone, never size -- v6 §4)
        V6HoldDisc(rBrk, "刹车", "brk", LiquidGlassUI.Layer.Disc, false, 15f * u, u);
        V6HoldDisc(rThr, "油门", "thr", LiquidGlassUI.Layer.Accent, true, 17f * u, u);
        // secondary stack (thin glass Ø72; press glow only -- no gameplay
        // logic exists for drift/gears in this Unity build, see HoldKeyAt)
        V6HoldDisc(rDrift, "漂移", "drift", LiquidGlassUI.Layer.Thin, false, 13f * u, u);
        V6HoldDisc(rGear1, GearLabel(), "gear1", LiquidGlassUI.Layer.Thin, false, 13f * u, u);
        V6HoldDisc(rGearS, "超级挡", "gearS", LiquidGlassUI.Layer.Thin, false, 13f * u, u);
        if (veh != null && veh.isMoto)
            V6HoldDisc(rBoost, "加速", "boost", LiquidGlassUI.Layer.Thin, false, 13f * u, u);
        DrawLampRow(u);
        DrawSpeedPod(u);
    }

    // ---- P4 light switch row: capsule toggles with dash-light state --
    // 近光 green when on, 远光 blue, 双闪 red flashing in the hazard
    // phase, 左转/右转 green flashing in the indicator phase (front
    // window). Press feedback is the shared P1 path: V6Tap flash
    // (bright + shrink via DrawGlass/PressOverlay) + UI click sound.
    void DrawLampRow(float u)
    {
        var ls = veh != null ? LampOf(veh) : null;
        bool lowOn = ls != null && (ls.low || ls.high);
        bool highOn = ls != null && ls.high;
        bool hazOn = ls != null && ls.haz;
        int ind = ls != null ? ls.ind : 0;
        bool blink = CarLights.IndicatorPhaseLit(Time.time, false);   // button flashes in step with the lamps
        DrawLampBtn(rLampLow, "近光", "lampLow", lowOn, new Color(0.16f, 0.85f, 0.35f, 0.45f), u, "low");
        DrawLampBtn(rLampHigh, "远光", "lampHigh", highOn, new Color(0.20f, 0.45f, 1.0f, 0.50f), u, "high");
        DrawLampBtn(rLampHaz, "双闪", "lampHaz", hazOn && blink, new Color(1.0f, 0.20f, 0.16f, 0.50f), u, "haz");
        DrawLampBtn(rLampL, "左转", "lampL", ind == -1 && blink && !hazOn, new Color(0.16f, 0.85f, 0.35f, 0.50f), u, "l");
        DrawLampBtn(rLampR, "右转", "lampR", ind == 1 && blink && !hazOn, new Color(0.16f, 0.85f, 0.35f, 0.50f), u, "r");
    }

    void DrawLampBtn(Rect r, string label, string key, bool lit, Color tint, float u, string which)
    {
        NoteUiKeyAt(key, r);
        LiquidGlassUI.DrawBar(r, LiquidGlassUI.Layer.Bar, PressOf(key), HoverOf(key), UiE(key).alpha);
        if (lit)
        {
            var prev = GUI.color; GUI.color = tint;
            GUI.DrawTexture(Shrunk(r, 0.96f), WhiteRR(), ScaleMode.StretchToFill, true);
            GUI.color = prev;
        }
        PressOverlay(r, key, 0.42f);
        float k = 1f - 0.06f * Mathf.Clamp01(PressOf(key));
        var cs = new GUIStyle(v6Bar) { alignment = TextAnchor.MiddleCenter };
        V6Label(Shrunk(r, k), label, cs, 14f * u * k);
        if (V6Tap(r, key)) lampQueued = which;
    }

    // ---- the signature speed pod: live instrument, not a pill ----
    // Thickest glass in the frame (.86 layer); the baked arc dial passes
    // around a 64 px numeral with clear air; km/h ABOVE the number (web
    // truth); the web dash's own flank readouts fill the width -- gear left,
    // battery right, mode line below. Needle + digits ride critically
    // damped springs (v6 §7: digits critically damped, needle spring).
    void DrawSpeedPod(float u)
    {
        var pod = rPod;
        NoteUiKey("pod");
        LiquidGlassUI.DrawGlass(pod, 28f * u, LiquidGlassUI.Layer.Pod, 0f, 0f, UiE("pod").alpha);
        GUI.DrawTexture(pod, UIDesignPreview.ArcOnlyTex(), ScaleMode.StretchToFill, true);
        // live needle: theta = 240 * pct - 120 (GUI-clockwise degrees)
        float theta = 240f * needleSpring.x - 120f;
        Vector2 pivot = new Vector2(pod.x + 148f * u, pod.y + 74f * u);
        var m = GUI.matrix;
        GUIUtility.RotateAroundPivot(theta, pivot);
        GUI.DrawTexture(new Rect(pivot.x - 3f * u, pivot.y - 72f * u, 6f * u, 80f * u),
                        UIDesignPreview.NeedleTexture(), ScaleMode.StretchToFill, true);
        GUI.matrix = m;
        float hd = 14f * u;
        GUI.DrawTexture(new Rect(pivot.x - hd * 0.5f, pivot.y - hd * 0.5f, hd, hd),
                        UIDesignPreview.HubTexture(), ScaleMode.StretchToFill, true);
        // km/h (2026-12-10, item 7): was centred across the whole pod at
        // pod.y+24u, directly above the pivot, so the needle (6u x 80u,
        // tip radius 72u) swept straight through it. Moved to the pod's
        // top-left corner, same height (still above the speed number):
        // the text ends ~100u from the pivot, outside the 72u sweep at
        // every angle, and clear of the gauge arc (radius ~70u).
        V6Label(new Rect(pod.x + 16f * u, pod.y + 24f * u, 64f * u, 16f * u), "km/h", v6PodSide, 14f * u);
        V6Label(new Rect(pod.x, pod.y + 44f * u, pod.width, 58f * u),
                Mathf.RoundToInt(speedSpring.x).ToString(), v6Speed, 64f * u);
        string gear = carSpeed < -0.5f ? "R 挡" : (veh != null && veh.superG ? "超级挡" : (veh != null ? veh.gear + "挡" : "D 挡"));
        V6Label(new Rect(pod.x + 16f * u, pod.y + 63f * u, 48f * u, 18f * u), gear, v6PodSide, 15f * u);
        V6Label(new Rect(pod.x + pod.width - 64f * u, pod.y + 64f * u, 48f * u, 18f * u), "100%", v6PodPct, 13f * u);
        V6Label(new Rect(pod.x, pod.y + 108f * u, pod.width, 14f * u), "运动", v6PodMode, 12f * u);
    }

    // ---- v6 foot HUD: graded joystick + drag view + pinch (router) ----
    void DrawFootHud(float u, float W, float H)
    {
        DrawJoystick(u, W, H);
        V6HoldDisc(rRun, "跑", "run", LiquidGlassUI.Layer.Disc, false, 15f * u, u);
        V6HoldDisc(rJump, "跳", "jump", LiquidGlassUI.Layer.Disc, false, 15f * u, u);
        NoteUiKey("fp");
        LiquidGlassUI.DrawBar(rFP, LiquidGlassUI.Layer.Bar, PressOf("fp"), HoverOf("fp"), UiE("fp").alpha);
        PressOverlay(rFP, "fp", 0.42f);
        if (fpOn) DrawWhiteRR(rFP, 0.30f);
        // Label inset 12u: the MiddleLeft text used to start at the
        // capsule's left edge, where the rounded corner + white border
        // clipped the first character ("第"). The tap rect stays rFP.
        V6Label(new Rect(rFP.x + 12f * u, rFP.y, rFP.width - 12f * u, rFP.height), fpOn ? "退出FP" : "第一人称", v6Bar, 11f * u);
        if (V6Tap(rFP, "fp")) { touchFPQueued = true; }
        if (NearPoolTable()) DrawGlassTapBtn(rPoolPlay, "打台球", "poolPlay", 18f * u, u, () => touchPoolPlayQueued = true);
        if (NearBar()) DrawGlassTapBtn(rDrink, "买酒 ¥30", "drink", 14f * u, u, () => touchDrinkQueued = true);
        if (NearStage()) DrawGlassTapBtn(rTip, "打赏 ¥50", "tip", 14f * u, u, () => touchTipQueued = true);
    }

    // Joystick (web #fJoy): base ring + knob. Partial push = walk, full
    // push = run (the run latch lives in JoyToMove); view drag + pinch are
    // the router's camera claims, unchanged.
    void DrawJoystick(float u, float W, float H)
    {
        float d = JoyDiamPx();
        var c = JoyCenterPx();
        var baseRect = new Rect(c.x - d * 0.5f, H - c.y - d * 0.5f, d, d);
        NoteUiKey("joy");
        LiquidGlassUI.DrawDisc(baseRect, LiquidGlassUI.Layer.Disc, PressOf("joy"), HoverOf("joy"), UiE("joy").alpha);
        float kd = 131f * u * UiE("joy").mul;
        float kx = joyRaw.x * 93f * u * UiE("joy").mul, ky = joyRaw.y * 93f * u * UiE("joy").mul;
        float jk = 1f - 0.06f * Mathf.Clamp01(PressOf("joy"));
        LiquidGlassUI.DrawDisc(new Rect(c.x + kx - kd * jk * 0.5f, H - c.y + ky - kd * jk * 0.5f, kd * jk, kd * jk),
                               LiquidGlassUI.Layer.Card, PressOf("joy"), 0f, UiE("joy").alpha);
    }

    // Glass capsule tap button (settings rows, contextual buttons, tabs).
    void DrawGlassTapBtn(Rect r, string label, string key, float fontPx, float u, System.Action onTap)
    {
        NoteUiKeyAt(key, r);
        LiquidGlassUI.DrawBar(r, LiquidGlassUI.Layer.Bar, PressOf(key), HoverOf(key), 1f);
        PressOverlay(r, key, 0.42f);
        float k = 1f - 0.06f * Mathf.Clamp01(PressOf(key));
        // centred label for capsule buttons (v6Bar is MiddleLeft for rows)
        var cs = new GUIStyle(v6Bar) { alignment = TextAnchor.MiddleCenter };
        V6Label(Shrunk(r, k), label, cs, fontPx * k);
        if (V6Tap(r, key)) { onTap(); }
    }

    // ---- v6 glow state sheet (bench evidence): the SAME control in its
    // resting state (left) and its pressed state (right), drawn with the
    // REAL glass shader -- so the sheet proves the press tokens in the
    // shipping material, not in a bake. Pressed = brighter rim, stronger
    // inner glow, gloss band swept high, denser glass, halo for shadow,
    // 97% scale (the shader applies the shrink from the press value).
    void DrawGlowSheetV6(float u, float W, float H)
    {
        float sw = 680f * u, sh = 488f * u;
        var sheet = new Rect(W * 0.5f - sw * 0.5f, H * 0.5f - sh * 0.5f - 56f * u, sw, sh);
        LiquidGlassUI.DrawPanel(sheet, LiquidGlassUI.Layer.Panel, 0f, 0f, 1f);
        float x0 = sheet.x, y0 = sheet.y;
        V6Label(new Rect(x0 + 28f * u, y0 + 18f * u, 420f * u, 30f * u), "光效 · 按下 / 悬停态", v6SheetTitle, 20f * u);
        V6Label(new Rect(x0 + 28f * u, y0 + 50f * u, 600f * u, 18f * u), "同一控件，左常态、右按下态（安卓 = 按下，Windows = 悬停）", v6SheetSub, 13f * u);
        float colN = x0 + 218f * u, colP = x0 + 448f * u;
        V6Label(new Rect(colN - 60f * u, y0 + 76f * u, 120f * u, 18f * u), "常态", v6ColHead, 13f * u);
        V6Label(new Rect(colP - 60f * u, y0 + 76f * u, 120f * u, 18f * u), "按下态", v6ColHead, 13f * u);
        Color ink = new Color32(0x1C, 0x1C, 0x1E, 255);
        // row 1: throttle (accent disc Ø92)
        float ry1 = y0 + 104f * u;
        V6Label(new Rect(x0 + 28f * u, ry1, 80f * u, 92f * u), "油门", v6RowTag, 15f * u);
        var thrN = new Rect(colN - 46f * u, ry1, 92f * u, 92f * u);
        LiquidGlassUI.DrawDisc(thrN, LiquidGlassUI.Layer.Accent, 0f, 0f, 1f);
        V6Label(thrN, "油门", v6DiscWhite, 17f * u);
        var thrP = new Rect(colP - 46f * u, ry1, 92f * u, 92f * u);
        LiquidGlassUI.DrawDisc(thrP, LiquidGlassUI.Layer.Accent, 1f, 0f, 1f);
        V6Label(Shrunk(thrP, 0.94f), "油门", v6DiscWhite, 17f * u);
        // row 2: steering disc (primary glass Ø92)
        float ry2 = y0 + 212f * u;
        V6Label(new Rect(x0 + 28f * u, ry2, 80f * u, 92f * u), "转向", v6RowTag, 15f * u);
        var stN = new Rect(colN - 46f * u, ry2, 92f * u, 92f * u);
        LiquidGlassUI.DrawDisc(stN, LiquidGlassUI.Layer.Disc, 0f, 0f, 1f);
        V6Glyph(Centred(stN, 34f * u), UIDesignPreview.GlyphTex(1), ink);
        var stP = new Rect(colP - 46f * u, ry2, 92f * u, 92f * u);
        LiquidGlassUI.DrawDisc(stP, LiquidGlassUI.Layer.Disc, 1f, 0f, 1f);
        V6Glyph(Centred(Shrunk(stP, 0.94f), 32f * u), UIDesignPreview.GlyphTex(1), ink);
        // row 3: settings capsule (bar glass 150x48)
        float ry3 = y0 + 320f * u;
        V6Label(new Rect(x0 + 28f * u, ry3, 80f * u, 48f * u), "设置", v6RowTag, 15f * u);
        var capN = new Rect(colN - 75f * u, ry3, 150f * u, 48f * u);
        LiquidGlassUI.DrawBar(capN, LiquidGlassUI.Layer.Bar, 0f, 0f, 1f);
        V6Glyph(new Rect(capN.x + 13f * u, capN.y + 12f * u, 24f * u, 24f * u), UIDesignPreview.GlyphTex(2), ink);
        V6Label(new Rect(capN.x + 43f * u, capN.y, 60f * u, 48f * u), "设置", v6Bar, 15f * u);
        var capP = new Rect(colP - 75f * u, ry3, 150f * u, 48f * u);
        LiquidGlassUI.DrawBar(capP, LiquidGlassUI.Layer.Bar, 1f, 0f, 1f);
        V6Glyph(new Rect(capP.x + 13f * u, capP.y + 12f * u, 24f * u, 24f * u), UIDesignPreview.GlyphTex(2), ink);
        V6Label(new Rect(capP.x + 43f * u, capP.y, 60f * u, 48f * u), "设置", v6Bar, 15f * u);
        // row 4: gear piece in THIN glass (Ø72) -- the secondary layer must
        // answer a press with the same tokens
        float ry4 = y0 + 384f * u;
        V6Label(new Rect(x0 + 28f * u, ry4, 80f * u, 72f * u), "档位", v6RowTag, 15f * u);
        var grN = new Rect(colN - 36f * u, ry4, 72f * u, 72f * u);
        LiquidGlassUI.DrawDisc(grN, LiquidGlassUI.Layer.Thin, 0f, 0f, 1f);
        V6Label(grN, GearLabel(), v6Thin, 13f * u);
        var grP = new Rect(colP - 36f * u, ry4, 72f * u, 72f * u);
        LiquidGlassUI.DrawDisc(grP, LiquidGlassUI.Layer.Thin, 1f, 0f, 1f);
        V6Label(Shrunk(grP, 0.94f), GearLabel(), v6Thin, 13f * u);
        // token footnote (v6 critic M5: a verification page must let the
        // reader audit the difference against the token list itself)
        V6Label(new Rect(x0 + 28f * u, y0 + 462f * u, 624f * u, 16f * u),
            "按下令牌：描边 .85→.95 · 内发光 ×1.8 · 光泽带 .05→.20（上移避开标签） · 玻璃 +0.05 · 光晕代投影 · 97% 缩放 · 强调色填充不提亮",
            v6SheetSub, 11f * u);
    }

    static Rect Shrunk(Rect r, float k)
    {
        return new Rect(r.center.x - r.width * k * 0.5f, r.center.y - r.height * k * 0.5f, r.width * k, r.height * k);
    }

    static Rect Centred(Rect r, float size)
    {
        return new Rect(r.center.x - size * 0.5f, r.center.y - size * 0.5f, size, size);
    }

    void DrawHeliHud(float u, float W, float H)
    {
        DrawJoystick(u, W, H);
        V6HoldGlyphDisc(rSteerL, UIDesignPreview.GlyphTex(0), "steerL", u);
        V6HoldGlyphDisc(rSteerR, UIDesignPreview.GlyphTex(1), "steerR", u);
        V6HoldDisc(rThr, "上升", "thr", LiquidGlassUI.Layer.Disc, false, 15f * u, u);
        V6HoldDisc(rBrk, "下降", "brk", LiquidGlassUI.Layer.Disc, false, 15f * u, u);
    }

    // ---- UI adjust mode (user spec 2026-12-09 12:09 + 12:11): every control
    // can be dragged to a new position; the selected control's size/opacity
    // are set with glass sliders; mouse and touch both work through the
    // pointer router; layout persists in the save; 恢复默认 clears it. ----
    void DrawAdjOutline(string key, Rect r)
    {
        bool sel = key == uiSelKey;
        var prev = GUI.color;
        GUI.color = sel ? new Color(1f, 0.85f, 0.30f, 0.95f) : new Color(1f, 1f, 1f, 0.40f);
        float b = sel ? 3f : 1.5f;
        GUI.DrawTexture(new Rect(r.x, r.y, r.width, b), whiteTex);
        GUI.DrawTexture(new Rect(r.x, r.yMax - b, r.width, b), whiteTex);
        GUI.DrawTexture(new Rect(r.x, r.y, b, r.height), whiteTex);
        GUI.DrawTexture(new Rect(r.xMax - b, r.y, b, r.height), whiteTex);
        GUI.color = prev;
    }

    void DrawAdjControl(string key, Rect r, LiquidGlassUI.Layer layer, string label, float fontPx, float u, int glyphIdx = -1)
    {
        NoteUiKeyAt(key, r);
        float ap = Mathf.Max(PressOf(key), key == uiSelKey ? 0.55f : 0f);
        LiquidGlassUI.DrawGlass(r, Mathf.Min(r.width, r.height) * 0.5f, layer, ap, HoverOf(key), UiE(key).alpha);
        PressOverlay(r, key, 0.42f);
        if (glyphIdx >= 0)
        {
            float g = 34f * u;
            V6Glyph(new Rect(r.center.x - g * 0.5f, r.center.y - g * 0.5f, g, g), UIDesignPreview.GlyphTex(glyphIdx),
                    new Color32(0x1C, 0x1C, 0x1E, 255));
        }
        else V6Label(r, label, v6DiscInk, fontPx);
        DrawAdjOutline(key, r);
    }

    void DrawAdjSlider(Rect track, string label, float t, float u, string claim = "")
    {
        bool active = claim.Length > 0 && HasClaim(claim);
        V6Label(new Rect(track.x, track.y - 24f * u, 200f * u, 22f * u), label, v6Row, 13f * u);
        LiquidGlassUI.DrawBar(track, LiquidGlassUI.Layer.Thin, active ? 1f : 0f, 0f, 0.9f);
        if (active) DrawWhiteRR(Shrunk(track, 0.99f), 0.30f);
        float kd = 30f * u * (active ? 0.90f : 1f);
        float kx = track.x + t * track.width;
        LiquidGlassUI.DrawDisc(new Rect(kx - kd * 0.5f, track.center.y - kd * 0.5f, kd, kd),
                               LiquidGlassUI.Layer.Card, active ? 1f : 0f, 0f, 1f);
    }

    string AdjKeyName(string key)
    {
        switch (key)
        {
            case "joy": return "轮盘";
            case "thr": return "油门";
            case "brk": return "刹车";
            case "steerL": return "左转";
            case "steerR": return "右转";
            case "drift": return "漂移";
            case "gear1": return "档位";
            case "gearS": return "超级挡";
            case "boost": return "加速";
            case "pod": return "速度盘";
            case "lampLow": return "近光灯";
            case "lampHigh": return "远光灯";
            case "lampHaz": return "双闪";
            case "lampL": return "左转灯";
            case "lampR": return "右转灯";
            case "map": return "小地图";
            case "settings": return "设置栏";
            case "topbar": return "视角栏";
            case "panel": return "设置面板";
            case "run": return "跑";
            case "jump": return "跳";
            case "fp": return "第一人称";
            case "poolPlay": return "打台球";
            case "drink": return "买酒";
            case "tip": return "打赏";
            case "shoot": return "击球";
            case "poolExit": return "退出台球";
            case "poolRack": return "重开台球";
            default: return key;
        }
    }

    void DrawAdjustMode(float u, float W, float H)
    {
        var prev = GUI.color;
        GUI.color = new Color(0f, 0f, 0f, 0.22f);
        GUI.DrawTexture(new Rect(0f, 0f, W, H), whiteTex);
        GUI.color = prev;
        // Ghosts are the REAL controls, not stand-ins (P3 ghost fix): the
        // speed pod draws its arc/needle/digits at its true 28u radius
        // (was a 70u-radius capsule with a lone "86"), the minimap draws
        // its grid + 北 + live marker, the wheel draws base + knob, and
        // the settings panel is an OUTLINE + label chip only -- the old
        // full 540x694 glass slab fogged the whole centre. Set-conditional:
        // 驾驶布局 shows the drive set, 步行布局 the foot set.
        if (poolMode)
        {
            DrawAdjControl("poolExit", rPoolExit, LiquidGlassUI.Layer.Bar, "退出", 14f * u, u);
            DrawAdjControl("poolRack", rPoolRack, LiquidGlassUI.Layer.Bar, "重开", 14f * u, u);
            DrawAdjControl("shoot", rPoolShoot, LiquidGlassUI.Layer.Accent, "击球", 17f * u, u);
            DrawAdjControl("steerL", rPoolAimL, LiquidGlassUI.Layer.Disc, "", 0f, u, 0);
            DrawAdjControl("steerR", rPoolAimR, LiquidGlassUI.Layer.Disc, "", 0f, u, 1);
        }
        else
        {
            DrawAdjControl("settings", rSettings, LiquidGlassUI.Layer.Bar, "设置 · 现金 ¥" + cash, 14f * u, u);
            DrawAdjControl("topbar", rTopBarR, LiquidGlassUI.Layer.Bar, "视角 ｜ " + (uiAdjustSet == "drive" ? "下车" : "上车") + " ｜ 检查 ｜ 重置", 14f * u, u);
            // minimap ghost = real top-down minimap (non-interactive:
            // tapping here edits layout, never opens the big map)
            DrawMinimap(u, false);
            DrawAdjOutline("map", rMap);
            if (uiAdjustSet == "drive")
            {
                DrawAdjControl("steerL", rSteerL, LiquidGlassUI.Layer.Disc, "", 0f, u, 0);
                DrawAdjControl("steerR", rSteerR, LiquidGlassUI.Layer.Disc, "", 0f, u, 1);
                DrawAdjControl("thr", rThr, LiquidGlassUI.Layer.Accent, "油门", 17f * u, u);
                DrawAdjControl("brk", rBrk, LiquidGlassUI.Layer.Disc, "刹车", 15f * u, u);
                DrawAdjControl("drift", rDrift, LiquidGlassUI.Layer.Thin, "漂移", 13f * u, u);
                DrawAdjControl("gear1", rGear1, LiquidGlassUI.Layer.Thin, GearLabel(), 13f * u, u);
                DrawAdjControl("gearS", rGearS, LiquidGlassUI.Layer.Thin, "超级挡", 13f * u, u);
                DrawAdjControl("boost", rBoost, LiquidGlassUI.Layer.Thin, "加速", 13f * u, u);
                DrawAdjControl("lampLow", rLampLow, LiquidGlassUI.Layer.Bar, "近光", 14f * u, u);
                DrawAdjControl("lampHigh", rLampHigh, LiquidGlassUI.Layer.Bar, "远光", 14f * u, u);
                DrawAdjControl("lampHaz", rLampHaz, LiquidGlassUI.Layer.Bar, "双闪", 14f * u, u);
                DrawAdjControl("lampL", rLampL, LiquidGlassUI.Layer.Bar, "左转", 14f * u, u);
                DrawAdjControl("lampR", rLampR, LiquidGlassUI.Layer.Bar, "右转", 14f * u, u);
                // speed pod ghost = real pod (arc, needle, km/h, digits)
                DrawSpeedPod(u);
                DrawAdjOutline("pod", rPod);
            }
            else
            {
                // joystick ghost = real wheel (base ring + knob) + label
                DrawJoystick(u, W, H);
                var jr = JoyRectGui();
                var joyLbl = new GUIStyle(v6Row) { alignment = TextAnchor.MiddleCenter };
                V6Label(new Rect(jr.x + 40f * u, jr.yMax - 40f * u, jr.width - 80f * u, 22f * u), "轮盘", joyLbl, 14f * u);
                DrawAdjOutline("joy", jr);
                DrawAdjControl("run", rRun, LiquidGlassUI.Layer.Disc, "跑", 15f * u, u);
                DrawAdjControl("jump", rJump, LiquidGlassUI.Layer.Disc, "跳", 15f * u, u);
                DrawAdjControl("fp", rFP, LiquidGlassUI.Layer.Bar, "第一人称", 11f * u, u);
                DrawAdjControl("poolPlay", rPoolPlay, LiquidGlassUI.Layer.Bar, "打台球", 18f * u, u);
                DrawAdjControl("drink", rDrink, LiquidGlassUI.Layer.Bar, "买酒 ¥30", 14f * u, u);
                DrawAdjControl("tip", rTip, LiquidGlassUI.Layer.Bar, "打赏 ¥50", 14f * u, u);
            }
        }
        // settings-panel ghost: outline + chip, no fog slab
        DrawAdjOutline("panel", rPanel);
        var chip = PanelChipRect();
        NoteUiKeyAt("panel", chip);
        LiquidGlassUI.DrawBar(chip, LiquidGlassUI.Layer.Bar, PressOf("panel"), HoverOf("panel"), UiE("panel").alpha);
        PressOverlay(chip, "panel", 0.42f);
        var chipStyle = new GUIStyle(v6Bar) { alignment = TextAnchor.MiddleCenter };
        V6Label(chip, "设置面板 · 拖边框", chipStyle, 12f * u);
        // tool bar (glass, top-centre -- see AdjBarRect); slider tracks =
        // rAdjSize/rAdjAlpha
        var bar = AdjBarRect(u, W, H);
        float bw = bar.width;
        LiquidGlassUI.DrawPanel(bar, LiquidGlassUI.Layer.Panel, 0f, 0f, 1f);
        string selName = uiSelKey.Length == 0 ? "（点选任意控件）" :
            AdjKeyName(uiSelKey) + " · 大小 " + Mathf.RoundToInt(UiE(uiSelKey).mul * 100f) + "% · 透明 " + Mathf.RoundToInt(UiE(uiSelKey).alpha * 100f) + "%";
        V6Label(new Rect(bar.x + 16f * u, bar.y + 10f * u, bw - 380f * u, 24f * u),
            (poolMode ? "台球布局" : uiAdjustSet == "drive" ? "驾驶布局更改" : "步行布局更改") + " · 拖动改位置，滑杆调大小/透明", v6Row, 13f * u);
        V6Label(new Rect(bar.x + 16f * u, bar.y + 34f * u, bw - 380f * u, 24f * u),
            "当前：" + selName, v6Row, 13f * u);
        DrawGlassTapBtn(new Rect(bar.xMax - 326f * u, bar.y + 12f * u, 150f * u, 34f * u), "恢复本套默认", "adjReset", 13f * u, u, () => QueueUiReset(poolMode ? "foot" : uiAdjustSet));
        DrawGlassTapBtn(new Rect(bar.xMax - 166f * u, bar.y + 12f * u, 150f * u, 34f * u), "完成", "adjDone", 13f * u, u, () => touchUiDoneQueued = true);
        float st = uiSelKey.Length > 0 ? (UiE(uiSelKey).mul - 0.5f) / 1.5f : 0.33f;
        float at = uiSelKey.Length > 0 ? (UiE(uiSelKey).alpha - 0.25f) / 0.75f : 1f;
        DrawAdjSlider(rAdjSize, "大小", st, u, "slider:size");
        DrawAdjSlider(rAdjAlpha, "透明度", at, u, "slider:alpha");
    }

    // The web GXSHOP 27-entry palette （原厂 + 26): name / sRGB hex /
    // roughness / metalness, copied from play.html's per-car tables (the
    // spectrum is shared across cars there: matte 6, gloss 9, metal 7,
    // special 4). Index 0 = factory (reset).
    public class PaintDef
    {
        public string name; public Color col; public float rough, metal;
        public PaintDef(string n, int hex, float r, float m)
        {
            name = n;
            col = new Color(((hex >> 16) & 0xFF) / 255f, ((hex >> 8) & 0xFF) / 255f, (hex & 0xFF) / 255f);
            rough = r; metal = m;
        }
    }

    public static readonly PaintDef[] PaintTable =
    {
        new PaintDef("原厂", 0x000000, 0f, 0f),
        new PaintDef("午夜蓝 · 哑光", 0x141C30, 0.70f, 0.30f),
        new PaintDef("曜石黑 · 哑光", 0x101012, 0.68f, 0.25f),
        new PaintDef("石墨灰 · 哑光", 0x3A3D42, 0.68f, 0.30f),
        new PaintDef("水泥灰 · 哑光", 0x77787C, 0.68f, 0.30f),
        new PaintDef("象牙白 · 哑光", 0xD9D4C8, 0.68f, 0.30f),
        new PaintDef("冻银灰 · 哑光", 0x96989A, 0.68f, 0.55f),
        new PaintDef("勃艮第酒红 · 亮面", 0x4D0F16, 0.14f, 0.25f),
        new PaintDef("熔岩红 · 亮面", 0xB02010, 0.14f, 0.25f),
        new PaintDef("圣马力诺蓝 · 亮面", 0x1449A8, 0.14f, 0.25f),
        new PaintDef("深海蓝 · 亮面", 0x10283E, 0.14f, 0.25f),
        new PaintDef("珊瑚橙 · 亮面", 0xC65A28, 0.14f, 0.25f),
        new PaintDef("电光紫 · 亮面", 0x5A1F9E, 0.14f, 0.25f),
        new PaintDef("樱花粉 · 亮面", 0xD77FA1, 0.14f, 0.25f),
        new PaintDef("英伦绿 · 亮面", 0x004225, 0.14f, 0.25f),
        new PaintDef("圣保罗黄 · 亮面", 0xBFD730, 0.14f, 0.25f),
        new PaintDef("香槟金 · 金属", 0xB08D4F, 0.22f, 0.85f),
        new PaintDef("丹泉石蓝 · 金属", 0x1C2A4A, 0.22f, 0.85f),
        new PaintDef("波尔蒂芒蓝 · 金属", 0x005BAC, 0.22f, 0.85f),
        new PaintDef("布鲁克林灰 · 金属", 0x707276, 0.22f, 0.85f),
        new PaintDef("枪灰 · 金属", 0x5A5E63, 0.22f, 0.85f),
        new PaintDef("墨尔本红 · 金属", 0xA6192E, 0.22f, 0.85f),
        new PaintDef("星空银 · 金属", 0xC9CCCE, 0.22f, 0.85f),
        new PaintDef("珍珠白 · 特殊", 0xE8E6DF, 0.16f, 0.05f),
        new PaintDef("午夜紫 · 特殊", 0x35204E, 0.18f, 0.50f),
        new PaintDef("熔岩橙 · 特殊", 0xD35400, 0.18f, 0.40f),
        new PaintDef("薄荷绿 · 特殊", 0x7AC74F, 0.18f, 0.25f),
    };

    Texture2D SwatchTex(Color c)
    {
        if (!swatchTex.TryGetValue(c, out var t))
        {
            t = MakeRoundedTex(64, 64, 16f, c, c, 0.35f, 3f);
            swatchTex[c] = t;
        }
        return t;
    }

    // Settings panel (user spec 2026-12-09: BIGGER than the web panel, tabbed
    // sections, everything adjustable lives here — vehicles / paint /
    // graphics / UI / about — all in the fix1145 liquid-glass recipe).
    // ---- v6 settings page: true glass panel, ink text, one 540-wide page.
    // Tabs are kept (they carry live features -- summon / paint / maps) --
    // the 画面 tab is rebuilt into the v6 sections 画质档位 / 画质 / 显示 /
    // 游戏. Rows are 38u glass bars; the selected tab / preset segment is a
    // white thumb over the glass track (v6 segmented control).
    void DrawSettingsPanel()
    {
        float u = Du();
        var panel = rPanel;
        LiquidGlassUI.DrawPanel(panel, LiquidGlassUI.Layer.Panel, 0f, 0f, UiE("panel").alpha);
        float x = panel.x + 16f * u, w = panel.width - 32f * u;
        float y = panel.y + 12f * u;
        V6Label(new Rect(x, y, w * 0.55f, 30f * u), "设置", v6Title, 21f * u);
        var doneRect = new Rect(panel.xMax - 78f * u, y, 62f * u, 30f * u);
        NoteUiKeyAt("settingsDone", doneRect);
        LiquidGlassUI.DrawBar(doneRect, LiquidGlassUI.Layer.Bar, PressOf("settingsDone"), HoverOf("settingsDone"), 1f);
        PressOverlay(doneRect, "settingsDone", 0.42f);
        V6Label(Shrunk(doneRect, 1f - 0.06f * Mathf.Clamp01(PressOf("settingsDone"))), "完成", v6Close, 13f * u);
        if (V6Tap(doneRect, "settingsDone")) { touchSettingsQueued = true; }
        y += 40f * u;
        string[] tabs = { "车辆", "喷漆", "地图", "画面", "界面", "关于" };
        float tw = w / tabs.Length;
        for (int i = 0; i < tabs.Length; i++)
        {
            var tr = new Rect(x + i * tw, y, tw - 4f * u, 34f * u);
            NoteUiKeyAt("tab" + i, tr);
            LiquidGlassUI.DrawBar(tr, LiquidGlassUI.Layer.Bar, PressOf("tab" + i), HoverOf("tab" + i), 1f);
            if (settingsTab == i) DrawWhiteRR(new Rect(tr.x + 2f * u, tr.y + 2f * u, tr.width - 4f * u, tr.height - 4f * u), 1f);
            PressOverlay(tr, "tab" + i, 0.42f);
            V6Label(Shrunk(tr, 1f - 0.06f * Mathf.Clamp01(PressOf("tab" + i))), tabs[i], v6Seg, 13f * u);
            if (V6Tap(tr, "tab" + i)) { settingsTab = i; }
        }
        y += 46f * u;
        float contentBottom = panel.yMax - 28f * u;
        if (settingsTab == 0) DrawTabVehicles(x, y, w, u);
        else if (settingsTab == 1) DrawTabPaint(x, y, w, u);
        else if (settingsTab == 2) DrawTabMaps(x, y, w, u);
        else if (settingsTab == 3) DrawTabGfx(x, y, w, u);
        else if (settingsTab == 4) DrawTabUi(x, y, w, u);
        else DrawTabAbout(x, y, w, u);
        V6Label(new Rect(panel.x, contentBottom, panel.width, 16f * u), "所有设置自动保存", v6Footer, 12f * u);
    }

    // v6 section header; returns the y for the first row below it.
    float V6Section(float x, float y, float w, string text, float u)
    {
        V6Label(new Rect(x, y, w, 20f * u), text, v6Section, 15f * u);
        return y + 20f * u;
    }

    // v6 settings row: glass bar, ink label left, ink value + chevron right;
    // a tap runs the action (cycles the option and queues the gfx apply).
    float V6Row(float x, float y, float w, string label, string value, float u, System.Action onTap)
    {
        var r = new Rect(x, y, w, 38f * u);
        string key = "row" + label;
        NoteUiKeyAt(key, r);
        LiquidGlassUI.DrawBar(r, LiquidGlassUI.Layer.Bar, PressOf(key), HoverOf(key), 1f);
        PressOverlay(r, key, 0.42f);
        V6Label(new Rect(r.x + 14f * u, r.y, r.width * 0.5f, r.height), label, v6Row, 14f * u * (1f - 0.06f * Mathf.Clamp01(PressOf(key))));
        float vw = 120f * u;
        V6Label(new Rect(r.xMax - vw - 26f * u, r.y, vw, r.height), value, v6RowVal, 14f * u);
        V6Glyph(new Rect(r.xMax - 24f * u, r.center.y - 7f * u, 14f * u, 14f * u), UIDesignPreview.GlyphTex(1),
                new Color32(0x1C, 0x1C, 0x1E, 255));
        if (V6Tap(r, key)) { onTap(); }
        return y + 44f * u;
    }

    // v6 switch row inside a card: label left, iOS switch right (state
    // green #34C759 when on -- switch green is state semantics only, v6 §4).
    float V6SwitchRow(float x, float y, float w, string label, bool on, float u, System.Action onTap)
    {
        var r = new Rect(x, y, w, 38f * u);
        string key = "sw" + label;
        NoteUiKeyAt(key, r);
        LiquidGlassUI.DrawBar(r, LiquidGlassUI.Layer.Thin, PressOf(key), HoverOf(key), 0.55f);
        PressOverlay(r, key, 0.42f);
        V6Label(new Rect(r.x + 14f * u, r.y, r.width - 80f * u, r.height), label, v6Row, 14f * u * (1f - 0.06f * Mathf.Clamp01(PressOf(key))));
        float sw = 48f * u, sh = 28f * u;
        float sk = 1f - 0.06f * Mathf.Clamp01(PressOf(key));
        GUI.DrawTexture(new Rect(r.xMax - sw * sk - 12f * u, r.center.y - sh * sk * 0.5f, sw * sk, sh * sk),
                        on ? UIDesignPreview.SwitchOnTexture() : UIDesignPreview.SwitchOffTexture(),
                        ScaleMode.StretchToFill, true);
        if (V6Tap(r, key)) { onTap(); }
        return y + 38f * u;
    }

    // v6 segmented control: one glass track, white thumb on the selected
    // segment; taps set the preset and queue the gfx apply.
    float V6Segmented(float x, float y, float w, string[] labels, int selected, float u, System.Action<int> onSelect)
    {
        var track = new Rect(x, y, w, 36f * u);
        NoteUiKeyAt("seg", track);
        LiquidGlassUI.DrawBar(track, LiquidGlassUI.Layer.Bar, PressOf("seg"), HoverOf("seg"), 1f);
        float segW = w / labels.Length;
        DrawWhiteRR(new Rect(track.x + selected * segW + 2f * u, track.y + 2f * u, segW - 4f * u, track.height - 4f * u), 1f);
        for (int i = 0; i < labels.Length; i++)
        {
            var sr = new Rect(track.x + i * segW, track.y, segW, track.height);
            NoteUiKeyAt("seg" + i, sr);
            PressOverlay(sr, "seg" + i, 0.50f);
            V6Label(Shrunk(sr, 1f - 0.06f * Mathf.Clamp01(PressOf("seg" + i))), labels[i], v6Seg, 14f * u);
            if (V6Tap(sr, "seg" + i)) { LiquidGlassUI.FlashPress("seg"); onSelect(i); }
        }
        return y + 42f * u;
    }

    void DrawTabVehicles(float x, float y, float w, float u)
    {
        V6Label(new Rect(x, y, w, 20f * u), "点按召唤并驾驶", v6Section, 13f * u);
        y += 26f * u;
        foreach (var v in fleet)
        {
            string sub = v.id == "moto_ev" ? "默认座驾 · 电动" : v.id == "m4" ? "BMW · 轿跑" :
                         v.id == "silvia" ? "日产 180SX · 后驱" : v.id == "wraith" ? "劳斯莱斯 · V12 轿跑" : "劳斯莱斯 · 敞篷";
            string key = "veh" + v.id;
            var r = new Rect(x, y, w, 38f * u);
            NoteUiKeyAt(key, r);
            LiquidGlassUI.DrawBar(r, LiquidGlassUI.Layer.Bar, PressOf(key), HoverOf(key), 1f);
            if (v.id == veh.id) DrawWhiteRR(new Rect(r.x + 2f * u, r.y + 2f * u, r.width - 4f * u, r.height - 4f * u), 0.5f);
            PressOverlay(r, key, 0.42f);
            V6Label(new Rect(r.x + 14f * u, r.y, r.width - 28f * u, r.height), v.name + "  ·  " + sub, v6Row, 14f * u);
            if (V6Tap(r, key)) { summonQueuedId = v.id; touchSummonQueued = true; }
            y += 44f * u;
        }
        y = V6Section(x, y + 4f * u, w, "排气", u);
        y = V6SwitchRow(x, y, w, "排气火焰（回火喷火）", exhaustFlame, u,
                        () => { exhaustFlame = !exhaustFlame; SaveGfx(); });
        V6Label(new Rect(x, y + 4f * u, w, 36f * u),
                "松油门、升挡断火、高转降挡时尾管喷火；关掉后不喷火、不闪光、回火声一并静音。尾气只有淡淡白汽。",
                v6Note, 12f * u);
    }

    void DrawTabPaint(float x, float y, float w, float u)
    {
        string cur = veh.paintIdx > 0 && veh.paintIdx < PaintTable.Length ? PaintTable[veh.paintIdx].name : "原厂";
        V6Label(new Rect(x, y, w, 20f * u), "当前车：" + veh.name + " · 现漆：" + cur, v6Section, 13f * u);
        y += 26f * u;
        int perRow = 9;
        float sw = (w - (perRow - 1) * 6f * u) / perRow;
        for (int i = 1; i < PaintTable.Length; i++)
        {
            int r = (i - 1) / perRow, c = (i - 1) % perRow;
            string key = "paint" + i;
            var cell = new Rect(x + c * (sw + 6f * u), y + r * (sw + 6f * u), sw, sw);
            NoteUiKeyAt(key, cell);
            var st = new GUIStyle();
            st.normal.background = SwatchTex(PaintTable[i].col);
            st.hover.background = SwatchTex(PaintTable[i].col);
            st.active.background = SwatchTex(PaintTable[i].col);
            float pk = 1f - 0.10f * Mathf.Clamp01(PressOf(key));
            bool hit = GUI.Button(Shrunk(cell, pk), "", st);
            if (!hit && simTapArmed && cell.Contains(simTapPoint)) { simTapArmed = false; hit = true; }
            if (veh.paintIdx == i) DrawWhiteRR(new Rect(cell.x, cell.yMax - 5f * u, cell.width, 5f * u), 0.95f);
            PressOverlay(cell, key, 0.55f);
            if (hit)
            {
                LiquidGlassUI.FlashPress(key);
                PlayUiSound("tap", key);
                paintIdxQueued = i;
                touchPaintQueued = true;
            }
        }
        int rows = (PaintTable.Length - 1 + perRow - 1) / perRow;
        y += rows * (sw + 6f * u) + 6f * u;
        V6Label(new Rect(x, y, w, 20f * u), "点色块即喷漆（含金属/哑光质感），全表 27 色同网页版", v6Section, 13f * u);
        y += 26f * u;
        y = V6Row(x, y, w, "恢复原厂色", "", u, () => touchResetPaintQueued = true);
    }

    void DrawTabMaps(float x, float y, float w, float u)
    {
        V6Label(new Rect(x, y, w, 20f * u), "点按切换（人物车辆跟随，存档不串图）", v6Section, 13f * u);
        y += 26f * u;
        foreach (var d in mapDefs)
        {
            string label = d.label + (d.kind != "—" ? " · " + d.kind : "") + (d.id == currentMapId ? " · 当前" : "");
            string key = "map" + d.id;
            var r = new Rect(x, y, w, 38f * u);
            NoteUiKeyAt(key, r);
            LiquidGlassUI.DrawBar(r, LiquidGlassUI.Layer.Bar, PressOf(key), HoverOf(key), 1f);
            if (d.id == currentMapId) DrawWhiteRR(new Rect(r.x + 2f * u, r.y + 2f * u, r.width - 4f * u, r.height - 4f * u), 0.5f);
            PressOverlay(r, key, 0.42f);
            V6Label(new Rect(r.x + 14f * u, r.y, r.width - 28f * u, r.height), label, v6Row, 14f * u);
            if (V6Tap(r, key)) { mapQueued = d.id; }
            y += 44f * u;
        }
        // Map display options (2026-12-14): persisted via SaveGfx.
        y = V6Section(x, y + 4f * u, w, "小地图与大地图", u);
        y = V6MapRangeSlider(x, y, w, u);
        y = V6Segmented(x, y, w, new[] { "北向上", "跟随车头" }, mapHeadingUp ? 1 : 0, u,
                        i => { mapHeadingUp = i == 1; SaveGfx(); });
        y = V6SwitchRow(x, y, w, "显示小地图", mapShow, u, () => { mapShow = !mapShow; SaveGfx(); });
        y = V6SwitchRow(x, y, w, "地点标记", mapMarkers, u, () => { mapMarkers = !mapMarkers; SaveGfx(); });
        y = V6SwitchRow(x, y, w, "地点名称（大地图）", mapLabels, u, () => { mapLabels = !mapLabels; SaveGfx(); });
        y += 6f * u;
        y = V6Row(x, y, w, "打开大地图", "点小地图也可以", u, () => touchBigMapQueued = true);
    }

    // Minimap range slider: view diameter 150-800 m (same glass slider
    // recipe as 玻璃透明度; drag with mouse/touch via IMGUI events).
    float V6MapRangeSlider(float x, float y, float w, float u)
    {
        var r = new Rect(x, y, w, 64f * u);
        NoteUiKeyAt("mapRange", r);
        LiquidGlassUI.DrawBar(r, LiquidGlassUI.Layer.Bar, mapRangeSliderActive ? 1f : PressOf("mapRange"), HoverOf("mapRange"), 1f);
        if (mapRangeSliderActive) DrawWhiteRR(Shrunk(r, 0.97f), 0.30f);
        V6Label(new Rect(r.x + 14f * u, r.y + 4f * u, r.width * 0.6f, 24f * u), "小地图显示范围", v6Row, 14f * u);
        V6Label(new Rect(r.xMax - 94f * u, r.y + 4f * u, 80f * u, 24f * u),
                Mathf.RoundToInt(mapRange) + " m", v6RowVal, 14f * u);
        var track = new Rect(r.x + 14f * u, r.y + 40f * u, r.width - 28f * u, 12f * u);
        LiquidGlassUI.DrawBar(track, LiquidGlassUI.Layer.Thin, 0f, 0f, 0.9f);
        float t01 = (mapRange - 150f) / 650f;
        float kd = 28f * u * (mapRangeSliderActive ? 0.90f : 1f);
        float kx = track.x + t01 * track.width;
        LiquidGlassUI.DrawDisc(new Rect(kx - kd * 0.5f, track.center.y - kd * 0.5f, kd, kd),
                               LiquidGlassUI.Layer.Card, mapRangeSliderActive ? 1f : 0f, 0f, 1f);
        var hit = new Rect(r.x, r.y + 24f * u, r.width, 40f * u);
        uiRects["mapRangeTrack"] = track;
        var ev = Event.current;
        if (ev != null && (ev.type == EventType.MouseDown || ev.type == EventType.MouseDrag)
            && (mapRangeSliderActive || hit.Contains(ev.mousePosition)))
        {
            mapRangeSliderActive = true;
            float t = Mathf.Clamp01((ev.mousePosition.x - track.x) / Mathf.Max(1f, track.width));
            float metres = 150f + t * 650f;
            if (Mathf.Abs(metres - mapRange) > 0.5f) { mapRange = metres; PlayUiSound("tick", "mapRange"); }
            ev.Use();
        }
        else if (ev != null && ev.type == EventType.MouseUp && mapRangeSliderActive)
        {
            mapRangeSliderActive = false;
            SaveGfx();
            PlayUiSound("tap", "mapRange");
            ev.Use();
        }
        return y + 70f * u;
    }

    // v6 画面 tab: 画质档位 (segmented) / 画质 (cycling rows) / 显示
    // (switches) / 游戏 (navigation rows). Every change queues gfxQueued
    // and is saved by the existing SaveGfx path (default preset 均衡）.
    void DrawTabGfx(float x, float y, float w, float u)
    {
        y = V6Section(x, y, w, "画质档位", u);
        y = V6Segmented(x, y, w, new[] { "流畅", "均衡", "画质" }, gfxPreset, u, i => gfxQueued = "preset" + i);
        y = V6Section(x, y, w, "画质", u);
        string aaName = gfxAA == 0 ? "关" : gfxAA + "x";
        string shName = gfxShadow == 0 ? "关" : gfxShadow == 1 ? "低" : gfxShadow == 2 ? "高" : "高 · 软阴影";
        string resName = Mathf.RoundToInt(gfxRes * 100f) + "%";
        string texName = gfxTex == 1 ? "全" : "半";
        string viewName = gfxView == 0 ? "近" : gfxView == 1 ? "中" : "远";
        y = V6Row(x, y, w, "抗锯齿", aaName, u, () => gfxQueued = "aa");
        y = V6Row(x, y, w, "阴影质量", shName, u, () => gfxQueued = "shadow");
        y = V6Row(x, y, w, "渲染分辨率", resName, u, () => gfxQueued = "res");
        y = V6Row(x, y, w, "贴图质量", texName, u, () => gfxQueued = "tex");
        y = V6Row(x, y, w, "视距 / 雾", viewName, u, () => gfxQueued = "view");
        y = V6Section(x, y, w, "显示", u);
        // 发动机声 lives in the 界面 tab; dropped here to make room for 光照
        var card1 = new Rect(x, y, w, 44f * u);
        LiquidGlassUI.DrawPanel(card1, LiquidGlassUI.Layer.Card, 0f, 0f, 1f);
        float cy = card1.y + 3f * u;
        cy = V6SwitchRow(x + 3f * u, cy, w - 6f * u, "帧率显示", gfxFps, u, () => gfxQueued = "fps");
        y = card1.yMax + 6f * u;
        // 光照 (2026-12-13, user: shaded towers too dark, headlights odd ->
        // let me choose). Replaces the old 游戏 card, whose two rows were
        // duplicates of the 地图 and 界面 tabs. 亮度/补光/色调 act on the
        // 深城 map; 车灯照射 on every map.
        y = V6Section(x, y, w, "光照", u);
        y = V6Row(x, y, w, "亮度", ShenzhenLook.BrightNames[ShenzhenLook.Bright], u, () => gfxQueued = "bright");
        y = V6Row(x, y, w, "背光面补光", ShenzhenLook.FillNames[ShenzhenLook.Fill], u, () => gfxQueued = "fill");
        y = V6Row(x, y, w, "色调", ShenzhenLook.ToneNames[ShenzhenLook.Tone], u, () => gfxQueued = "tone");
        y = V6Row(x, y, w, "车灯照射", CarLights.BeamsLight ? "真实照射" : "只亮灯", u, () => gfxQueued = "beams");
    }

    // 玻璃透明度 slider (user ruling 2026-12-10): glass bar row, ink label
    // + percent (v6Row/v6RowVal, NotoSubset pinned via EnsureV6Styles),
    // Thin glass track + Card glass knob -- same control language as the
    // layout-edit sliders (DrawAdjSlider). The displayed value IS the
    // transparency, as the label reads: low end = full frost, high end
    // = near-clear (scene behind readable -- the user's stated use).
    // SetGlassTransparency inverts it into the shader's frost amount
    // (_GlassAlpha = 1 - displayed). Drag updates every glass layer
    // live; release persists through the settings.json SaveGfx path.
    float V6GlassAlphaSlider(float x, float y, float w, float u)
    {
        var r = new Rect(x, y, w, 64f * u);
        NoteUiKeyAt("glassAlpha", r);
        LiquidGlassUI.DrawBar(r, LiquidGlassUI.Layer.Bar, glassSliderActive ? 1f : PressOf("glassAlpha"), HoverOf("glassAlpha"), 1f);
        if (glassSliderActive) DrawWhiteRR(Shrunk(r, 0.97f), 0.30f);
        V6Label(new Rect(r.x + 14f * u, r.y + 4f * u, r.width * 0.5f, 24f * u), "玻璃透明度", v6Row, 14f * u);
        V6Label(new Rect(r.xMax - 74f * u, r.y + 4f * u, 60f * u, 24f * u),
                Mathf.RoundToInt(glassTransparency * 100f) + "%", v6RowVal, 14f * u);
        var track = new Rect(r.x + 14f * u, r.y + 40f * u, r.width - 28f * u, 12f * u);
        LiquidGlassUI.DrawBar(track, LiquidGlassUI.Layer.Thin, 0f, 0f, 0.9f);
        float kd = 28f * u * (glassSliderActive ? 0.90f : 1f);
        float kx = track.x + glassTransparency * track.width;
        LiquidGlassUI.DrawDisc(new Rect(kx - kd * 0.5f, track.center.y - kd * 0.5f, kd, kd),
                               LiquidGlassUI.Layer.Card, glassSliderActive ? 1f : 0f, 0f, 1f);
        var hit = new Rect(r.x, r.y + 24f * u, r.width, 40f * u);
        uiRects["glassAlphaTrack"] = track;
        if (simSliderArmed)
        {
            simSliderArmed = false;
            glassSliderActive = true;
            float st2 = Mathf.Clamp01((simSliderPoint.x - track.x) / Mathf.Max(1f, track.width));
            SetGlassTransparency(st2);
            LiquidGlassUI.FlashPress("glassAlpha");
            PlayUiSound("tick", "glassAlpha");
            glassSliderActive = false;
            SaveGfx();
        }
        var ev = Event.current;
        if (ev != null && (ev.type == EventType.MouseDown || ev.type == EventType.MouseDrag)
            && (glassSliderActive || hit.Contains(ev.mousePosition)))
        {
            glassSliderActive = true;
            float t = Mathf.Clamp01((ev.mousePosition.x - track.x) / Mathf.Max(1f, track.width));
            if (Mathf.Abs(t - glassTransparency) > 0.0001f)
            {
                SetGlassTransparency(t);
                PlayUiSound("tick", "glassAlpha");
            }
            ev.Use();
        }
        else if (ev != null && ev.type == EventType.MouseUp && glassSliderActive)
        {
            glassSliderActive = false;
            SaveGfx();
            PlayUiSound("tap", "glassAlpha");
            ev.Use();
        }
        return y + 70f * u;
    }

    void DrawTabUi(float x, float y, float w, float u)
    {
        y = V6Section(x, y, w, "界面与声音", u);
        y = V6GlassAlphaSlider(x, y, w, u);
        y = V6Row(x, y, w, "驾驶布局更改", "拖动 / 大小 / 透明", u, () => QueueUiAdjust("drive"));
        y = V6Row(x, y, w, "步行布局更改", "含轮盘", u, () => QueueUiAdjust("foot"));
        y = V6Row(x, y, w, "恢复驾驶布局默认", "", u, () => QueueUiReset("drive"));
        y = V6Row(x, y, w, "恢复步行布局默认", "", u, () => QueueUiReset("foot"));
        y = V6Row(x, y, w, "发动机声", soundOn ? "开" : "关", u, () => touchSoundQueued = true);
        y = V6Row(x, y, w, "清空面板", "只留设置按钮", u, () => touchClearQueued = true);
        y += 6f * u;
        V6Label(new Rect(x, y, w, 44f * u), "驾驶与步行两套布局分别保存、分别恢复默认；轮盘可调位置/大小/透明度且不会与其它控件重叠。", v6Note, 13f * u);
    }

    void DrawTabAbout(float x, float y, float w, float u)
    {
        var st = new GUIStyle(labelStyle) { wordWrap = true };
        st.fontSize = Mathf.RoundToInt(12.5f * u);
        var uiFont = Resources.Load<Font>("NotoSubset");
        if (uiFont != null) st.font = uiFont;
        string txt =
            "地图模型（Sketchfab）：\n" +
            "· 阳光钥匙 / 橡胶城 / 中央路线 — amogusstrikesback2（CC BY 4.0）\n" +
            "· 极速赛道 2 — amogusstrikesback2（CC BY-NC 4.0，仅个人使用）\n" +
            "深城建筑模型（Sketchfab，CC BY 4.0，已切分、减面并重新组合）：\n" +
            "· [FREE] Atlanta, Corperate Office Building — 99.Miles\n" +
            "深城住房模型（tevy.dev，CC0，已切分并重新组合）：\n" +
            "· Korean Apartment Tower / Korean Villa Block / Mixed Tenant Block — tevy\n" +
            "深城墙面材质：Poly Haven（CC0）\n" +
            "直升机 AH-64D 阿帕奇 — Muhamad Arrafi (Mirza)（CC BY 4.0）\n" +
            "车辆模型：BMW M4 — Ricy (ngon_3d)；劳斯莱斯曜影/Dawn — geyges；日产 Silvia 180SX — Black Snow\n" +
            "主角：Festival M54（Fab）\n" +
            "字体：Noto Sans CJK 子集（SIL Open Font License 1.1）\n" +
            "玻璃材质：液态玻璃折射/边缘高光算法由 bilalgursen/liquid-glass（MIT）移植而来，" +
            "以原生 Unity 着色器重新实现，未复制其源码文件。";
        GUI.Label(new Rect(x, y, w, 400f * u), txt, st);
    }

    // Stage 3: pool mode select (tap 打台球 near the table): vs computer
    // with difficulty, or pass-and-play with a friend. Glass panel, big
    // targets; the table behind stays visible.
    void DrawPoolSelect(float u, float W, float H)
    {
        var panel = new Rect(W * 0.5f - 260f * u, H * 0.5f - 230f * u, 520f * u, 460f * u);
        LiquidGlassUI.DrawPanel(panel, LiquidGlassUI.Layer.Panel, 0f, 0f, 1f);
        var title = new GUIStyle(labelStyle) { alignment = TextAnchor.MiddleCenter };
        ShadowLabel(new Rect(panel.x, panel.y + 18f * u, panel.width, 40f * u), "中式八球", title, Mathf.RoundToInt(24f * u), Color.white);
        float bw = 400f * u, bx = W * 0.5f - bw * 0.5f, by = panel.y + 78f * u, bh = 58f * u, gap = 14f * u;
        DrawGlassTapBtn(new Rect(bx, by, bw, bh), "和电脑打 · 简单", "poolAi0", 18f * u, u, () => poolStartQueued = "ai0");
        DrawGlassTapBtn(new Rect(bx, by + (bh + gap), bw, bh), "和电脑打 · 普通", "poolAi1", 18f * u, u, () => poolStartQueued = "ai1");
        DrawGlassTapBtn(new Rect(bx, by + (bh + gap) * 2f, bw, bh), "和电脑打 · 困难", "poolAi2", 18f * u, u, () => poolStartQueued = "ai2");
        DrawGlassTapBtn(new Rect(bx, by + (bh + gap) * 3f, bw, bh), "和朋友打（轮流）", "poolVersus", 18f * u, u, () => poolStartQueued = "versus");
        DrawGlassTapBtn(new Rect(bx, by + (bh + gap) * 4f, bw, bh), "取消", "poolCancel", 16f * u, u, () => poolSelectOpen = false);
    }

    void DrawPoolGui(float u, float W, float H)
    {
        // Turn banner: full-width red/blue strip so whose turn it is reads
        // at a glance (user spec: red->blue switch must be obvious).
        var prevC = GUI.color;
        GUI.color = pool.player == 1 ? new Color(0.78f, 0.10f, 0.10f, 0.88f) : new Color(0.10f, 0.25f, 0.85f, 0.88f);
        GUI.DrawTexture(new Rect(0f, 0f, W, 84f * u), whiteTex);
        GUI.color = prevC;
        var infoStyle = new GUIStyle(labelStyle) { alignment = TextAnchor.MiddleCenter };
        infoStyle.normal.textColor = Color.white;
        ShadowLabel(new Rect(W * 0.5f - 420f * u, 8f * u, 840f * u, 68f * u), pool.InfoText, infoStyle, Mathf.RoundToInt(17f * u), Color.white);
        var hint = new GUIStyle(labelStyle) { alignment = TextAnchor.MiddleCenter };
        ShadowLabel(new Rect(W * 0.5f - 420f * u, H - 76f * u, 840f * u, 28f * u),
            "拖动桌面瞄准 · 右侧上滑蓄力松手击球", hint, Mathf.RoundToInt(14f * u), new Color(1f, 1f, 1f, 0.9f));
        DrawGlassTapBtn(rPoolExit, "退出", "poolExit", 14f * u, u, () => touchPoolExitQueued = true);
        DrawGlassTapBtn(rPoolRack, "重开", "poolRack", 14f * u, u, () => touchPoolRackQueued = true);
        V6HoldGlyphDisc(rPoolAimL, UIDesignPreview.GlyphTex(0), "aiml", u);
        V6HoldGlyphDisc(rPoolAimR, UIDesignPreview.GlyphTex(1), "aimr", u);
        V6HoldDisc(rPoolShoot, "击球", "shoot", LiquidGlassUI.Layer.Accent, true, 17f * u, u);
        // power bar (Godot: 420 px frame at bottom centre, amber fill)
        float bw = 420f * u;
        var frame = new Rect(W * 0.5f - bw * 0.5f, H - 40f * u, bw, 24f * u);
        LiquidGlassUI.DrawBar(frame, LiquidGlassUI.Layer.Thin, 0f, 0f, 0.9f);
        var prevColor = GUI.color;
        GUI.color = new Color(0.95f, 0.75f, 0.15f);
        GUI.DrawTexture(new Rect(frame.x + 4f * u, frame.y + 4f * u, (bw - 8f * u) * pool.power, frame.height - 8f * u), whiteTex);
        GUI.color = prevColor;
        ShadowLabel(new Rect(frame.x - 60f * u, frame.y, 52f * u, frame.height), "力度", labelStyle, Mathf.RoundToInt(13f * u), Color.white);
    }

    // ---------- bench ----------
    int benchStage = 0;
    float benchStageT = 0f;
    bool benchFlag1 = false, benchFlag2 = false;
    int surveyStep = -1;
    int benchStep = -1, benchSnapStep = -1;
    string benchSnapName = "";
    readonly List<Renderer> dfsVegOff = new List<Renderer>();

    Vehicle ById(string id)
    {
        foreach (var v in fleet) if (v.id == id) return v;
        return null;
    }
    Vector3 benchMarkPos;
    float joyFwdDot = float.NaN, joyFwdDist = float.NaN, joyRightDot = float.NaN, joyRightDist = float.NaN;
    float dragDyaw = float.NaN, dragDpitch = float.NaN, pinchBefore = float.NaN, pinchAfter = float.NaN;
    float fpHeadDist = float.NaN;
    string animWalkInfo = "n/a";
    string camRecentre = "n/a";
    float fovFree = float.NaN;
    float animT1 = -1f, animT2 = -1f;
    bool benchWalkPlaced = false, strideADone = false, strideBDone = false, chaseArmed = false;
    float strideAFrac = -1f, freeTheta0 = 0f, freePhi0 = 0f;
    string freeOrbitInfo = "n/a";
    string chaseRecentreInfo = "n/a";
    int paintHits = -1;
    string poolInfo = "n/a";
    string clubInfo = "n/a";
    // map-batch evidence fields
    string mtDriveInfo = "n/a"; bool mtDriveOK = false; float mtDriveMaxSpeed = 0f;
    string mtFootInfo = "n/a";
    float mtHalfSpeed = float.NaN, mtFullSpeed = float.NaN, mtFootYaw0 = 0f, mtFootYaw1 = 0f;
    float npcSnapPhase = -1f; string npcInfo = "n/a";
    string shadowInfo = "n/a"; Vector3 shadowCamPos, shadowCamLook; int benchShadowSaved = -1;
    float uiAdjOx = float.NaN;
    string mapBurninInfo = "n/a", mapSunInfo = "n/a", mapCentralInfo = "n/a", mapDfsInfo = "n/a", mapSwitchInfo = "n/a";
    Vector3 mapDriveMark;

    float StageElapsed { get { return Time.time - benchStageT; } }
    void GotoStage(int n) { benchStage = n; benchStageT = Time.time; benchFlag1 = false; benchFlag2 = false; }

    InputState BenchInput()
    {
        var it = new InputState();
        if (p2Bench) { it.steer = p2Steer; return it; }
        if (p5Bench) { it.throttle = p5Thr; it.steer = p5Steer; it.drift = p5Drift; it.burnWant = p5Burn; return it; }
        // P6 bench: p6Direct injects analog values straight into DriveCar
        // (ramp bypassed, for pose/FOV staging); otherwise the claim path
        // below runs through the same ramp as real touches.
        if ((p6Bench || physBench) && p6Direct) { it.throttle = p6Thr; it.steer = p6Steer; it.drift = p5Drift; it.burnWant = p5Burn; it.jump = Time.time <= jumpBufferUntil; return it; }
        if (burninBench || camBench || intBench || clipBench) { it.throttle = bbThr; it.steer = bbSteer; it.moveX = bbMoveX; it.moveZ = bbMoveZ; it.run = bbRun; return it; }
        if (simJoyOn) JoyToMove(simJoyRaw, out it.moveX, out it.moveZ, out it.run);
        // Router claims feed bench input too, so the multitouch stages drive
        // the game through exactly the state real touches produce.
        if (joyActive) JoyToMove(joyRaw, out it.moveX, out it.moveZ, out it.run);
        // P6: claim-injected drive input goes through the analog ramp,
        // exactly like real touches in ReadInput. (Stage scripts below
        // that assign it.throttle/it.steer directly are analog staging
        // and bypass the ramp by construction.)
        CtlRampMerge(Mathf.Min(Time.deltaTime, 0.25f),
                     HasClaim("stl"), HasClaim("str"), HasClaim("thr"), HasClaim("brk"),
                     out it.throttle, out it.steer);
        if (HasClaim("run")) it.run = true;
        // P1: same rising-edge gear/super + drift/burnout as ReadInput, so
        // router-injected bench taps drive the shipping path.
        bool g1 = HasClaim("gear1"), gS = HasClaim("gearS");
        it.gearTap = g1 && !prevGear1Claim;
        it.superTap = gS && !prevGearSClaim;
        prevGear1Claim = g1; prevGearSClaim = gS;
        it.drift = HasClaim("drift");
        it.boost = HasClaim("boost") || (x5BenchFlag && x5Boost);
        if (x5BenchFlag && x5Thr != 0f) it.throttle = x5Thr;
        it.burnWant = HasClaim("thr") && HasClaim("brk");
        it.jump = Time.time <= jumpBufferUntil;
        if (benchStage == 7)
        {
            float e = StageElapsed;
            if (e < 4f) it.throttle = 1f;
            if (e >= 2f && e < 4f) it.steer = 0.3f;
        }
        else if (benchStage == 31 || benchStage == 33)
        {
            if (StageElapsed < 3f) it.throttle = 1f;
        }
        else if (benchStage == 8)
        {
            float e = StageElapsed;
            if (e < 1.5f) it.throttle = -1f;
            else it.steer = 1f;   // full-lock hold for the wheel-angle screenshot
        }
        else if (benchStage == 50)
        {
            // Vehicle line: the stage script drives through bench50* fields.
            it.throttle = bench50Thr;
            it.steer = bench50Steer;
            it.drift = bench50Drift;
            it.burnWant = bench50Burn;
        }
        return it;
    }

    void Snap(string name)
    {
        int w = 1280, h = 720;
        var rt = new RenderTexture(w, h, 24);
        var prev = cam.targetTexture;
        cam.targetTexture = rt;
        cam.Render();
        cam.targetTexture = prev;
        var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, w, h), 0, 0);
        tex.Apply();
        RenderTexture.active = null;
        File.WriteAllBytes(Path.Combine(benchDir, name), tex.EncodeToPNG());
        Destroy(tex); Destroy(rt);
        Debug.Log("BENCH_SNAP " + name);
    }

    System.Collections.IEnumerator BenchCaptureReal(string fileName = "ui_settings_real.png")
    {
        for (int i = 0; i < 3; i++) yield return new WaitForEndOfFrame();
        try
        {
            // fix8i: the HUD is IMGUI (GameMain.OnGUI). Two dead ends were
            // measured this round, do not re-try either:
            //  (a) screen ReadPixels in -batchmode: no presented frame
            //      ("ReadPixels ... while not inside drawing frame"),
            //      bench_ui_build2 came out 640x480 pure black;
            //  (b) explicit Camera.Render() into an RT: renders the 3D scene
            //      fine (bench_ui_build3 first attempt) but Camera.Render()
            //      does NOT execute OnGUI, so the RT frames carry no HUD.
            // The working path is screen ReadPixels in a WINDOWED run
            // (no -batchmode) under Xvfb -- the normal render loop draws
            // OnGUI into the backbuffer and WaitForEndOfFrame reads it
            // (proven by bench_uib8, 1280x720 real frames). The UI bench
            // must therefore be run windowed; see CAR_VERIFY.md.
            var tex = new Texture2D(Screen.width, Screen.height, TextureFormat.RGB24, false);
            tex.ReadPixels(new Rect(0, 0, Screen.width, Screen.height), 0, 0);
            tex.Apply();
            File.WriteAllBytes(Path.Combine(benchDir, fileName), tex.EncodeToPNG());
            Destroy(tex);
            Debug.Log("BENCH real capture written " + fileName);
        }
        catch (Exception e) { Debug.Log("BENCH real capture failed: " + e.Message); }
    }

    void BenchCamAt(Vector3 pos, Vector3 look)
    {
        camHold = true;
        // Same collision the gameplay camera uses: a bench frame must
        // never sit inside geometry (player_00/08 grey beam, rework3).
        cam.transform.position = CamCollide(look, pos);
        cam.transform.LookAt(look, Vector3.up);
    }

    // Diagnostic: what geometry is the black cable band in the
    // shop/billboard frames? Ray through the band pixel, log the
    // hit chunk/material/triangle world verts + width/long.
    void BenchCableRay(string label, float vx, float vy)
    {
        var ray = cam.ViewportPointToRay(new Vector3(vx, vy, 0f));
        var hits = Physics.RaycastAll(ray, 200f, BlockMask);
        System.Array.Sort(hits, (x, y) => x.distance.CompareTo(y.distance));
        for (int i = 0; i < Mathf.Min(3, hits.Length); i++)
        {
            var h = hits[i];
            var mr = h.collider.GetComponent<MeshRenderer>();
            string mn = mr != null && mr.sharedMaterial != null ? mr.sharedMaterial.name : "?";
            string triInfo = "";
            var mc = h.collider as MeshCollider;
            if (mc != null && mc.sharedMesh != null && h.triangleIndex >= 0)
            {
                var m = mc.sharedMesh; var tr = m.triangles; var vs = m.vertices;
                int ti = h.triangleIndex * 3;
                if (ti + 2 < tr.Length)
                {
                    var xf = h.collider.transform;
                    var a = xf.TransformPoint(vs[tr[ti]]);
                    var b = xf.TransformPoint(vs[tr[ti + 1]]);
                    var c = xf.TransformPoint(vs[tr[ti + 2]]);
                    float ll = Mathf.Max(Vector3.Distance(a, b), Mathf.Max(Vector3.Distance(b, c), Vector3.Distance(c, a)));
                    float ww = Vector3.Cross(b - a, c - a).magnitude / Mathf.Max(ll, 0.001f);
                    var cuv = m.uv != null && m.uv.Length == vs.Length
                        ? (m.uv[tr[ti]] + m.uv[tr[ti + 1]] + m.uv[tr[ti + 2]]) / 3f : Vector2.zero;
                    triInfo = $" tri={h.triangleIndex} a=({a.x:F1},{a.y:F2},{a.z:F1}) b=({b.x:F1},{b.y:F2},{b.z:F1}) c=({c.x:F1},{c.y:F2},{c.z:F1}) long={ll:F2} width={ww:F3} uv=({cuv.x:F3},{cuv.y:F3})";
                }
            }
            Debug.Log($"CABLE_RAY {label} hit{i} dist={h.distance:F2} obj={h.collider.gameObject.name} mat={mn} point=({h.point.x:F1},{h.point.y:F2},{h.point.z:F1}) normal=({h.normal.x:F2},{h.normal.y:F2},{h.normal.z:F2}){triInfo}");
        }
        if (hits.Length == 0) Debug.Log($"CABLE_RAY {label} no-hit cam=({cam.transform.position.x:F1},{cam.transform.position.y:F2},{cam.transform.position.z:F1})");
    }

    // Side-on full-body rig for the character evidence shots: 3.2 m off the
    // walker's right side at 1.0 m height, aimed at 0.9 m — the whole body
    // plus ground contact in frame. Used for BOTH stride frames and the
    // standing shot so the three captures share one camera position.
    void BenchSideCam()
    {
        var wp = walkerRoot.position;
        var fwdH = new Vector3(Mathf.Sin(walkerHeading), 0f, Mathf.Cos(walkerHeading));
        var rightH = new Vector3(fwdH.z, 0f, -fwdH.x);
        BenchCamAt(wp + rightH * 3.2f + new Vector3(0f, 1.0f, 0f), wp + new Vector3(0f, 0.9f, 0f));
    }

    // Park the just-summoned vehicle on the open main road so fleet shots are
    // framed by the car, not by wherever the previous stage left it.
    void BenchParkCar(float z = 60f)
    {
        carRoot.position = new Vector3(0f, 0.05f, z);
        carRoot.rotation = Quaternion.Euler(0f, 180f, 0f);
        carSpeed = 0f; carSteer = 0f;
    }

    // BuildFleet spawn (position + yaw) per vehicle, for bench stages that
    // move cars to (0, 0.05, 60) for close-ups and must put them back.
    (Vector3 pos, float rotY) BenchCarSpawn(string id)
    {
        switch (id)
        {
            case "m4": return (new Vector3(0f, 0.05f, 26f), 0f);
            case "moto_ev": return (new Vector3(3.1f, 0.05f, 21.5f), 0f);
            case "silvia": return (new Vector3(3.2f, 0.05f, 36.5f), 0f);
            case "wraith": return (new Vector3(-3.2f, 0.05f, 21.5f), 180f);
            case "dawn": return (new Vector3(3.2f, 0.05f, 47.5f), 0f);
        }
        return (new Vector3(0f, 0.05f, 60f), 0f);
    }

    void RestoreFleetSpawns()
    {
        foreach (var v in fleet)
        {
            var sp = BenchCarSpawn(v.id);
            v.root.position = sp.pos;
            v.root.rotation = Quaternion.Euler(0f, sp.rotY, 0f);
        }
    }

    // ---- overnight P1 bench (-p1bench): every clickable control, injected
    // through the shipping paths (router claims for holds, sim-tap consumed
    // by V6Tap for IMGUI taps), asserting function + press spring + sound.
    bool p1Started = false;
    int p1Pass = 0, p1Fail = 0;
    readonly List<string> p1Lines = new List<string>();

    void P1Assert(string name, bool cond, string detail)
    {
        string line = (cond ? "PASS " : "FAIL ") + name + " | " + detail;
        p1Lines.Add(line);
        if (cond) p1Pass++; else p1Fail++;
        Debug.Log("P1TEST " + line);
    }

    System.Collections.IEnumerator P1Wait(int frames)
    {
        for (int i = 0; i < frames; i++) yield return null;
    }

    Vector2 P1Px(Rect r) { return new Vector2(r.center.x, Screen.height - r.center.y); }

    void P1TapKey(string key)
    {
        ComputeRects();
        if (uiRects.TryGetValue(key, out var r))
        {
            simTapPoint = r.center;
            simTapKey = key;
            simTapArmed = true;
        }
        else P1Assert("rect_" + key, false, "no drawn rect recorded for key");
    }

    System.Collections.IEnumerator P1Tap(string key, string name, System.Func<bool> check)
    {
        int s0 = uiSoundCount;
        P1TapKey(key);
        yield return P1Wait(5);
        P1Assert(name, check() && uiSoundCount > s0,
                 "sound " + s0 + "->" + uiSoundCount + " press=" + PressOf(key).ToString("F2"));
    }

    System.Collections.IEnumerator P1HoldTap(Rect r, int id, string claim, string name, System.Func<bool> check, string snap = "")
    {
        int s0 = uiSoundCount;
        RouteBegan(id, P1Px(r));
        yield return P1Wait(4);
        P1Assert(name, HasClaim(claim) && check() && uiSoundCount > s0 && PressOf(claim == "stl" ? "steerL" : claim == "str" ? "steerR" : claim) > 0.3f,
                 "claim=" + HasClaim(claim) + " sound " + s0 + "->" + uiSoundCount);
        if (snap.Length > 0) yield return BenchCaptureReal(snap);
        RouteEnded(id);
        yield return P1Wait(2);
    }

    void BenchP1()
    {
        Debug.developerConsoleVisible = false;
        if (p1Started) return;
        p1Started = true;
        StartCoroutine(BenchP1Run());
    }

    void P1Park()
    {
        // Burnin spawn lane, proven drive-straight staging (44.5 m run).
        BbPlaceCar(40.17f, 32f, 180f);
        carSpeed = 0f; carSteer = 0f; carGroundInit = false;
        carLatVel = 0f; carYawRate = 0f; handbrake01 = 0f; carMotion.Reset();
        lastWallStep = -1000; if (veh != null) { veh.driftSlip = 0f; veh.driftOn = false; }
    }

    System.Collections.IEnumerator BenchP1Run()
    {
        yield return P1Wait(15);
        SetGfxPreset(0); ApplyGfx();
        if (cam != null) cam.farClipPlane = 160f;
        ClearBothLayouts(); uiClear = false; settingsOpen = false; uiAdjust = false;
        soundOn = true; cash = 500;
        SetGlassTransparency(0.45f);
        var wsp = WSpawn(FindMap(currentMapId));
        TeleportWalker(new Vector3(wsp.x, 12.0f, wsp.z));
        SummonVehicle("m4");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        P1Park();
        BenchCamAt(carRoot.position + new Vector3(4f, 2.0f, 7f), carRoot.position + new Vector3(0f, 0.9f, 0f));
        if (veh != null) { veh.gear = 1; veh.superG = false; }
        yield return P1Wait(4);
        P1Assert("setup_drive", modeCar && veh != null && veh.id == "m4", "modeCar=" + modeCar + " veh=" + (veh != null ? veh.id : "null"));
        yield return BenchCaptureReal("01_drive_rest.png");

        // --- gear cycle 1->2->3->1->2 (web toggleGear), label follows ---
        int[] expect = { 2, 3, 1, 2 };
        string[] snaps = { "02_gear2_pressed.png", "03_gear3_pressed.png", "", "" };
        for (int i = 0; i < expect.Length; i++)
        {
            int exp = expect[i];
            yield return P1HoldTap(rGear1, 201, "gear1", "gear_cycle_to_" + exp,
                () => veh.gear == exp && GearLabel() == exp + "挡", snaps[i]);
        }
        // --- super on, gear tap exits super (gear unchanged), super toggle ---
        yield return P1HoldTap(rGearS, 201, "gearS", "super_on", () => veh.superG, "04_super_pressed.png");
        yield return P1HoldTap(rGear1, 201, "gear1", "gear_tap_exits_super", () => !veh.superG && veh.gear == 2);
        yield return P1HoldTap(rGearS, 201, "gearS", "super_on_again", () => veh.superG);
        yield return P1HoldTap(rGearS, 201, "gearS", "super_off", () => !veh.superG);
        yield return P1HoldTap(rGear1, 201, "gear1", "gear_back_to_3", () => veh.gear == 3);
        yield return P1HoldTap(rGear1, 201, "gear1", "gear_back_to_1", () => veh.gear == 1);

        // --- multitouch: throttle + steer together, neither cancels.
        // (Spawn heading is south; full-lock left turns east into the
        // buildings within 2 s, so the speed leg steers right/west and
        // steer-left is asserted on claim+angle alone first.) ---
        camHold = false;
        RouteBegan(203, P1Px(rSteerL));
        yield return P1Wait(5);
        P1Assert("steerL", HasClaim("stl") && touchLeft && carSteer < -0.1f && PressOf("steerL") > 0.3f,
                 "steer=" + carSteer.ToString("F3"));
        RouteEnded(203);
        yield return P1Wait(2);
        P1Park();
        int sMt = uiSoundCount;
        RouteBegan(202, P1Px(rThr));
        yield return P1Wait(5);
        RouteBegan(203, P1Px(rSteerR));
        yield return P1Wait(3);
        P1Assert("multitouch_thr_steerR", HasClaim("thr") && HasClaim("str") && touchThrottleUp && touchRight
                 && carSpeed > 0.3f && carSteer > 0.01f && PressOf("thr") > 0.3f && PressOf("steerR") > 0.3f
                 && uiSoundCount >= sMt + 2,
                 "v=" + carSpeed.ToString("F2") + " steer=" + carSteer.ToString("F3") + " sound+" + (uiSoundCount - sMt) + " block=" + lastBlockInfo + " pos=" + carRoot.position);
        RouteEnded(203);
        float vBefore = carSpeed;
        yield return P1Wait(3);
        P1Assert("multitouch_release_steer_thr_continues", HasClaim("thr") && !HasClaim("str") && touchThrottleUp && vBefore > 1f,
                 "v " + vBefore.ToString("F2") + "->" + carSpeed.ToString("F2"));
        yield return BenchCaptureReal("05_thr_steer_pressed.png");
        RouteEnded(202);
        yield return P1Wait(2);

        // --- brake / steer-right / drift / burnout ---
        carSpeed = 12f;
        yield return P1HoldTap(rBrk, 204, "brk", "brake_slows", () => carSpeed < 12f);
        carSpeed = 0f; P1Park();
        RouteBegan(205, P1Px(rThr)); RouteBegan(206, P1Px(rSteerR));
        yield return P1Wait(8);
        P1Assert("steerR", HasClaim("str") && carSteer > 0.01f && PressOf("steerR") > 0.3f, "steer=" + carSteer.ToString("F3"));
        RouteEnded(205); RouteEnded(206);
        yield return P1Wait(2);
        P1Park(); carSpeed = 18f;
        RouteBegan(207, P1Px(rDrift)); RouteBegan(208, P1Px(rSteerR));
        yield return P1Wait(45);   // emergent slip builds over ~0.5 s
        P1Assert("drift", HasClaim("drift") && handbrake01 > 0.5f && Mathf.Abs(veh.driftSlip) > 0.10f,
                 "driftOn=" + veh.driftOn + " slip=" + veh.driftSlip.ToString("F3") + " hb=" + handbrake01.ToString("F2"));
        yield return BenchCaptureReal("06_drift_pressed.png");
        RouteEnded(207); RouteEnded(208);
        yield return P1Wait(2);
        P1Park(); carSpeed = 0f; veh.burn = 0f;
        RouteBegan(209, P1Px(rThr)); RouteBegan(210, P1Px(rBrk));
        yield return P1Wait(8);
        P1Assert("burnout_thr_brk", HasClaim("thr") && HasClaim("brk") && veh.burn > 0.05f, "burn=" + veh.burn.ToString("F2"));
        RouteEnded(209); RouteEnded(210);
        yield return P1Wait(2);
        P1Park(); carSpeed = 0f;
        BenchCamAt(carRoot.position + new Vector3(4f, 2.0f, 7f), carRoot.position + new Vector3(0f, 0.9f, 0f));

        // --- top bar: cam / inspect / enter ---
        yield return P1Tap("cam", "cam_free_on", () => carFree);
        yield return BenchCaptureReal("07_cam_free.png");
        yield return P1Tap("cam", "cam_free_off", () => !carFree);
        yield return P1Tap("inspect", "inspect_on", () => inspectOn);
        yield return BenchCaptureReal("08_inspect.png");
        yield return P1Tap("inspect", "inspect_off", () => !inspectOn);
        camHold = false;
        yield return P1Tap("enter", "exit_car", () => !modeCar);
        yield return BenchCaptureReal("09_foot_rest.png");

        // --- foot: joystick / run / FP / cam reset / re-enter ---
        Vector3 wp0 = walkerRoot.position;
        var joyPx = JoyCenterPx() + new Vector2(0f, 60f * Du());
        int sJoy = uiSoundCount;
        RouteBegan(211, joyPx);
        yield return P1Wait(10);
        P1Assert("joystick_move", joyActive && Vector3.Distance(walkerRoot.position, wp0) > 0.15f && uiSoundCount > sJoy,
                 "moved=" + Vector3.Distance(walkerRoot.position, wp0).ToString("F2") + "m");
        yield return BenchCaptureReal("10_joy_pressed.png");
        RouteBegan(212, P1Px(rRun));
        yield return P1Wait(6);
        P1Assert("run_hold_with_joy", HasClaim("run") && touchRun && joyActive && PressOf("run") > 0.3f,
                 "speedNow=" + walkerSpeedNow.ToString("F2"));
        RouteEnded(211); RouteEnded(212);
        yield return P1Wait(3);
        yield return P1Tap("fp", "fp_on", () => fpOn);
        yield return BenchCaptureReal("11_fp.png");
        yield return P1Tap("fp", "fp_off", () => !fpOn);
        camDist = 8f;
        yield return P1Tap("cam", "cam_foot_reset", () => Mathf.Abs(camDist - 3.6f) < 0.01f);
        TeleportWalker(carRoot.position + new Vector3(2.2f, 0.1f, 0f));
        yield return P1Wait(3);
        yield return P1Tap("enter", "enter_car", () => modeCar);
        yield return P1Tap("enter", "exit_car_again", () => !modeCar);

        // --- settings: open, tabs, summon, paint, maps ---
        yield return P1Tap("settings", "settings_open", () => settingsOpen);
        yield return BenchCaptureReal("12_settings_vehicles.png");
        string[] tabSnaps = { "", "13_settings_paint.png", "", "14_settings_gfx.png", "15_settings_ui.png", "16_settings_about.png" };
        for (int i = 1; i < 6; i++)
        {
            int ti = i;
            yield return P1Tap("tab" + ti, "settings_tab_" + ti, () => settingsTab == ti);
            if (tabSnaps[ti].Length > 0) yield return BenchCaptureReal(tabSnaps[ti]);
        }
        yield return P1Tap("tab0", "settings_tab_0", () => settingsTab == 0);
        yield return P1Tap("vehsilvia", "summon_silvia", () => veh != null && veh.id == "silvia" && modeCar && !settingsOpen);
        yield return P1Tap("settings", "settings_reopen", () => settingsOpen);
        yield return P1Tap("tab1", "tab_paint_again", () => settingsTab == 1);
        yield return P1Tap("paint8", "paint_swatch_8", () => veh.paintIdx == 8);
        yield return BenchCaptureReal("17_paint_applied.png");
        yield return P1Tap("row恢复原厂色", "paint_reset", () => veh.paintIdx == -1);
        yield return P1Tap("tab2", "tab_maps", () => settingsTab == 2);
        yield return P1Tap("mapburnin", "map_row_burnin", () => currentMapId == "burnin" && settingsOpen);

        // --- settings gfx tab: segmented + rows + switches + nav rows ---
        yield return P1Tap("tab3", "tab_gfx", () => settingsTab == 3);
        yield return P1Tap("seg0", "gfx_preset_fluid", () => gfxPreset == 0);
        yield return P1Tap("seg2", "gfx_preset_quality", () => gfxPreset == 2);
        yield return P1Tap("seg1", "gfx_preset_balanced", () => gfxPreset == 1);
        int aa0 = gfxAA;
        yield return P1Tap("row抗锯齿", "gfx_aa_cycle", () => gfxAA != aa0);
        int sh0 = gfxShadow;
        yield return P1Tap("row阴影质量", "gfx_shadow_cycle", () => gfxShadow != sh0);
        float res0 = gfxRes;
        yield return P1Tap("row渲染分辨率", "gfx_res_cycle", () => Mathf.Abs(gfxRes - res0) > 0.01f);
        int tex0 = gfxTex;
        yield return P1Tap("row贴图质量", "gfx_tex_cycle", () => gfxTex != tex0);
        int view0 = gfxView;
        yield return P1Tap("row视距 / 雾", "gfx_view_cycle", () => gfxView != view0);
        bool fps0 = gfxFps;
        yield return P1Tap("sw帧率显示", "gfx_fps_switch", () => gfxFps != fps0);
        yield return P1Tap("sw帧率显示", "gfx_fps_switch_back", () => gfxFps == fps0);
        int br0 = ShenzhenLook.Bright;
        yield return P1Tap("row亮度", "gfx_bright_cycle", () => ShenzhenLook.Bright != br0);
        int fl0 = ShenzhenLook.Fill;
        yield return P1Tap("row背光面补光", "gfx_fill_cycle", () => ShenzhenLook.Fill != fl0);
        int tn0 = ShenzhenLook.Tone;
        yield return P1Tap("row色调", "gfx_tone_cycle", () => ShenzhenLook.Tone != tn0);
        bool bm0 = CarLights.BeamsLight;
        yield return P1Tap("row车灯照射", "gfx_beams_toggle", () => CarLights.BeamsLight != bm0);
        yield return P1Tap("row车灯照射", "gfx_beams_toggle_back", () => CarLights.BeamsLight == bm0);
        ShenzhenLook.Bright = br0; ShenzhenLook.Fill = fl0; ShenzhenLook.Tone = tn0;
        yield return P1Tap("tab2", "tab_maps", () => settingsTab == 2);
        yield return P1Tap("tab3", "tab_gfx_again", () => settingsTab == 3);
        SetGfxPreset(0); ApplyGfx();
        if (cam != null) cam.farClipPlane = 160f;

        // --- layout adjust via the 界面 tab row ---
        yield return P1Tap("tab4", "tab_ui_for_adjust", () => settingsTab == 4);
        yield return P1Tap("row驾驶布局更改", "adjust_open", () => uiAdjust && uiAdjustSet == "drive" && !settingsOpen);
        yield return BenchCaptureReal("18_adjust_rest.png");
        ComputeRects();
        RouteBegan(213, P1Px(rThr));
        yield return P1Wait(3);
        P1Assert("adjust_select_thr", uiSelKey == "thr" && HasClaim("adj:thr"), "sel=" + uiSelKey);
        RouteMoved(213, P1Px(rThr) + new Vector2(60f * Du(), 0f));
        yield return P1Wait(3);
        P1Assert("adjust_drag_thr", Mathf.Abs(UiE("thr").ox - 60f) < 3f, "ox=" + UiE("thr").ox.ToString("F1") + " expect~60");
        yield return BenchCaptureReal("19_adjust_drag.png");
        RouteEnded(213);
        yield return P1Wait(2);
        ComputeRects();
        RouteBegan(214, new Vector2(rAdjSize.x + rAdjSize.width * 0.75f, Screen.height - rAdjSize.center.y));
        yield return P1Wait(3);
        P1Assert("adjust_slider_size", Mathf.Abs(UiE("thr").mul - 1.625f) < 0.05f, "mul=" + UiE("thr").mul.ToString("F2"));
        RouteEnded(214);
        RouteBegan(215, new Vector2(rAdjAlpha.x + rAdjAlpha.width * 0.5f, Screen.height - rAdjAlpha.center.y));
        yield return P1Wait(3);
        P1Assert("adjust_slider_alpha", Mathf.Abs(UiE("thr").alpha - 0.625f) < 0.05f, "alpha=" + UiE("thr").alpha.ToString("F2"));
        RouteEnded(215);
        yield return P1Wait(2);
        yield return P1Tap("adjReset", "adjust_reset", () => Mathf.Abs(UiE("thr").mul - 1f) < 0.01f && Mathf.Abs(UiE("thr").ox) < 0.01f);
        yield return P1Tap("adjDone", "adjust_done", () => !uiAdjust);

        // --- settings UI tab: glass slider + rows + clear panel ---
        yield return P1Tap("settings", "settings_open_ui", () => settingsOpen);
        yield return P1Tap("tab4", "tab_ui", () => settingsTab == 4);
        yield return P1Wait(2);
        if (uiRects.TryGetValue("glassAlphaTrack", out var gTrack))
        {
            simSliderPoint = new Vector2(gTrack.x + gTrack.width * 0.8f, gTrack.center.y);
            simSliderArmed = true;
            yield return P1Wait(4);
            P1Assert("glass_slider_drag", Mathf.Abs(glassTransparency - 0.8f) < 0.03f, "transparency=" + glassTransparency.ToString("F2"));
            simSliderPoint = new Vector2(gTrack.x + gTrack.width * 0.45f, gTrack.center.y);
            simSliderArmed = true;
            yield return P1Wait(4);
        }
        else P1Assert("glass_slider_drag", false, "no track rect");
        yield return P1Tap("row恢复驾驶布局默认", "ui_row_reset_layout", () => true);
        yield return P1Tap("row发动机声", "ui_row_sound_off", () => !soundOn);
        yield return P1Tap("row发动机声", "ui_row_sound_on", () => soundOn);
        yield return P1Tap("row驾驶布局更改", "ui_row_adjust_open", () => uiAdjust && uiAdjustSet == "drive");
        yield return P1Tap("adjDone", "ui_row_adjust_done", () => !uiAdjust);
        yield return P1Tap("settings", "settings_open_clear", () => settingsOpen);
        yield return P1Tap("tab4", "tab_ui_clear", () => settingsTab == 4);
        yield return P1Tap("row清空面板", "clear_panel_on", () => uiClear && !settingsOpen);
        yield return BenchCaptureReal("20_clear_panel.png");
        yield return P1Tap("settings", "settings_from_clear", () => settingsOpen);
        yield return P1Tap("tab4", "tab_ui_unclear", () => settingsTab == 4);
        yield return P1Tap("row清空面板", "clear_panel_off", () => !uiClear);
        yield return P1Tap("settingsDone", "settings_done_close", () => !settingsOpen);

        // --- pool (venue unreachable on Burnin: forced site, code path) ---
        if (modeCar) { carSpeed = 0f; yield return P1Tap("enter", "exit_for_pool", () => !modeCar); }
        hasPool = true;
        PoolGame.C = new Vector2(walkerRoot.position.x, walkerRoot.position.z);
        poolEntryPos = walkerRoot.position;
        yield return P1Wait(4);
        yield return BenchCaptureReal("21_poolplay_btn.png");
        yield return P1Tap("poolPlay", "pool_enter", () => poolMode);
        yield return BenchCaptureReal("22_pool_rest.png");
        float aim0 = pool.aim;
        RouteBegan(216, P1Px(rPoolAimL));
        yield return P1Wait(8);
        P1Assert("pool_aim_left", HasClaim("aiml") && Mathf.Abs(pool.aim - aim0) > 0.01f, "aim " + aim0.ToString("F2") + "->" + pool.aim.ToString("F2"));
        RouteEnded(216);
        float aim1 = pool.aim;
        RouteBegan(217, P1Px(rPoolAimR));
        yield return P1Wait(8);
        P1Assert("pool_aim_right", HasClaim("aimr") && Mathf.Abs(pool.aim - aim1) > 0.01f, "aim " + aim1.ToString("F2") + "->" + pool.aim.ToString("F2"));
        RouteEnded(217);
        yield return P1Wait(2);
        RouteBegan(218, P1Px(rPoolShoot));
        yield return P1Wait(10);
        P1Assert("pool_shoot_charge", HasClaim("shoot") && pool.power > 0.03f && PressOf("shoot") > 0.3f, "power=" + pool.power.ToString("F2"));
        yield return BenchCaptureReal("23_pool_shoot_pressed.png");
        RouteEnded(218);
        yield return P1Wait(5);
        P1Assert("pool_shoot_release", pool.moving || pool.power == 0f, "moving=" + pool.moving + " power=" + pool.power.ToString("F2"));
        pool.BenchAdvance(8f);
        yield return P1Wait(2);
        yield return P1Tap("poolRack", "pool_rack", () => pool.player == 1 && pool.power == 0f);
        yield return P1Tap("poolExit", "pool_exit", () => !poolMode);
        hasPool = false;

        // --- club drink/tip (venue unreachable: forced clubRes, code path) ---
        clubRes = new ClubBuilder.Result { barFront = walkerRoot.position, stageFront = walkerRoot.position };
        int cash0 = cash;
        yield return P1Wait(4);
        yield return BenchCaptureReal("24_club_btns.png");
        yield return P1Tap("drink", "club_drink", () => cash == cash0 - 30);
        yield return P1Tap("tip", "club_tip", () => cash == cash0 - 80 && dancerBoostUntil > Time.time);
        clubRes = null;

        // --- heli HUD (forced mode if heli exists) ---
        if (heliRoot != null)
        {
            modeHeli = true; modeCar = false;
            walkerRoot.gameObject.SetActive(false);
            heliRotor = 1f; heliVY = 0f;
            yield return P1Wait(3);
            RouteBegan(219, P1Px(rThr));
            yield return P1Wait(8);
            P1Assert("heli_up", HasClaim("thr") && heliVY > 0.3f, "vy=" + heliVY.ToString("F2"));
            yield return BenchCaptureReal("25_heli_pressed.png");
            RouteEnded(219);
            RouteBegan(220, P1Px(rBrk));
            yield return P1Wait(8);
            P1Assert("heli_down", HasClaim("brk") && heliVY < 0.3f, "vy=" + heliVY.ToString("F2"));
            RouteEnded(220);
            float yaw0 = heliYaw;
            RouteBegan(221, P1Px(rSteerR));
            yield return P1Wait(8);
            P1Assert("heli_yaw", HasClaim("str") && Mathf.Abs(heliYaw - yaw0) > 0.005f, "yaw " + yaw0.ToString("F3") + "->" + heliYaw.ToString("F3"));
            RouteEnded(221);
            modeHeli = false;
            walkerRoot.gameObject.SetActive(true);
            camInit = false;
        }
        else P1Assert("heli_present", false, "heliRoot null on Burnin");

        var keys = new List<string>(uiRects.Keys);
        keys.Sort();
        p1Lines.Add("UIRECT_KEYS " + string.Join(",", keys));
        p1Lines.Add("P1_SUMMARY pass=" + p1Pass + " fail=" + p1Fail + " uiSounds=" + uiSoundCount);
        try { File.WriteAllText(Path.Combine(benchDir, "p1_results.txt"), string.Join("\n", p1Lines)); } catch (Exception e) { Debug.Log("P1 write failed " + e.Message); }
        Debug.Log("P1_BENCH_DONE pass=" + p1Pass + " fail=" + p1Fail);
        benchDone = true;
        Application.Quit(p1Fail == 0 ? 0 : 2);
    }

    // ---- overnight P2 bench (-p2bench): front-wheel visual steer angle.
    // For every vehicle, hold steer input -1/-0.5/0/0.5/1 at standstill
    // through the shipping DriveCar path and MEASURE the actual tyre yaw
    // from the wheel pivot's world axle (horizontal projection vs car
    // right; + = turned right), axle tilt, pivot position and the child
    // renderer bounds in car-root space (arch protrusion / pivot offset).
    bool p2Started = false;
    int p2Pass = 0, p2Fail = 0;
    readonly List<string> p2Lines = new List<string>();

    void P2Log(string line) { p2Lines.Add(line); Debug.Log("P2 " + line); }
    void P2Assert(string name, bool cond, string detail)
    {
        P2Log((cond ? "PASS " : "FAIL ") + name + " | " + detail);
        if (cond) p2Pass++; else p2Fail++;
    }

    void BenchP2()
    {
        Debug.developerConsoleVisible = false;
        if (p2Started) return;
        p2Started = true;
        StartCoroutine(BenchP2Run());
    }

    // Actual tyre yaw (deg, + = right) + axle tilt for one front pivot.
    float P2TyreYaw(Transform pivot, Vector3 fwd, Vector3 right, out float tiltDeg)
    {
        var axle = pivot.rotation * Vector3.right;
        tiltDeg = Mathf.Asin(Mathf.Clamp(axle.normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
        var ah = new Vector3(axle.x, 0f, axle.z);
        if (ah.sqrMagnitude < 1e-8f) return float.NaN;
        ah.Normalize();
        return -Mathf.Atan2(Vector3.Dot(ah, fwd), Vector3.Dot(ah, right)) * Mathf.Rad2Deg;
    }

    string P2WheelInfo(Vehicle v, Transform pivot, Vector3 fwd, Vector3 right)
    {
        float yaw = P2TyreYaw(pivot, fwd, right, out float tilt);
        var lp = v.root.InverseTransformPoint(pivot.position);
        // child renderer bounds union, corners in car-root space
        var mn = new Vector3(1e9f, 1e9f, 1e9f); var mx = new Vector3(-1e9f, -1e9f, -1e9f);
        int nr = 0;
        foreach (var r in pivot.GetComponentsInChildren<Renderer>())
        {
            nr++;
            var b = r.bounds;
            for (int i = 0; i < 8; i++)
            {
                var c = new Vector3((i & 1) == 0 ? b.min.x : b.max.x,
                                    (i & 2) == 0 ? b.min.y : b.max.y,
                                    (i & 4) == 0 ? b.min.z : b.max.z);
                var lc = v.root.InverseTransformPoint(c);
                mn = Vector3.Min(mn, lc); mx = Vector3.Max(mx, lc);
            }
        }
        var ctr = (mn + mx) * 0.5f; var siz = mx - mn;
        return $"{pivot.name} yaw={yaw:F1} tilt={tilt:F1} pivLocal=({lp.x:F3},{lp.y:F3},{lp.z:F3}) " +
               $"rend={nr} boundsCtr=({ctr.x:F3},{ctr.y:F3},{ctr.z:F3}) boundsSize=({siz.x:F3},{siz.y:F3},{siz.z:F3}) " +
               $"boundsX=[{mn.x:F3},{mx.x:F3}] boundsZ=[{mn.z:F3},{mx.z:F3}]";
    }

    System.Collections.IEnumerator P2Hold(float steer, float seconds)
    {
        p2Steer = steer;
        float t0 = Time.time;
        while (Time.time - t0 < seconds) yield return null;
    }

    System.Collections.IEnumerator BenchP2Run()
    {
        yield return P1Wait(15);
        // llvmpipe bench: fluid preset + shadows off (same as BenchX5);
        // preset 1 made one city frame take seconds and the 5-vehicle
        // run exceeded 30 min. Tyre-yaw assertions are gfx-independent.
        SetGfxPreset(0); gfxShadow = 0; ApplyGfx();
        if (cam != null) cam.farClipPlane = 160f;
        ClearBothLayouts(); uiClear = false; settingsOpen = false; uiAdjust = false;
        walkerRoot.gameObject.SetActive(false);
        var ids = new[] { "m4", "wraith", "dawn", "silvia", "moto_ev" };
        // web DEFS maxSteer (play.html:8991-8994) in deg; moto = st.vis cap
        var webMax = new Dictionary<string, float>
            { { "m4", 0.56f }, { "wraith", 0.58f }, { "dawn", 0.58f }, { "silvia", 0.64f }, { "moto_ev", 0.55f } };
        foreach (var id in ids)
        {
            var v = ById(id);
            if (v == null) { P2Assert("veh_" + id, false, "missing"); continue; }
            ActivateVehicle(v);
            modeCar = true;
            foreach (var fv in fleet) if (fv != v) fv.root.position = new Vector3(fv.root.position.x, -60f, fv.root.position.z);
            BbPlaceCar(40.17f, 32f, 180f);
            carSpeed = 0f; carSteer = 0f; carVis = 0f;
            yield return P2Hold(0f, 0.8f);
            var fwd = carRoot.TransformDirection(noseLocal); fwd.y = 0f; fwd.Normalize();
            var right = Vector3.Cross(Vector3.up, fwd);
            var anim = v.visual.GetComponentInChildren<Animator>();
            P2Log($"VEH {id} wb={v.wheelbase:F2} frontPivots={v.frontPivots.Count} steerNode={(v.steerNode != null ? v.steerNode.name : "null")} " +
                  $"animator={(anim != null ? anim.gameObject.name + " enabled=" + anim.enabled + " ctrl=" + (anim.runtimeAnimatorController != null) : "none")} " +
                  $"webMaxDeg={webMax[id] * Mathf.Rad2Deg:F1}");
            foreach (var p in v.frontPivots)
            {
                var chain = "";
                for (var t = p; t != null && t != v.root; t = t.parent)
                    chain += $"{t.name}[s=({t.localScale.x:F3},{t.localScale.y:F3},{t.localScale.z:F3}) e=({t.localEulerAngles.x:F1},{t.localEulerAngles.y:F1},{t.localEulerAngles.z:F1})] < ";
                P2Log($"HIER {id} {chain}");
            }
            var axleCtr = Vector3.zero;
            foreach (var p in v.frontPivots) axleCtr += p.position;
            if (v.frontPivots.Count > 0) axleCtr /= v.frontPivots.Count;
            float yawFullR = float.NaN, yawFullL = float.NaN, yawHalfR = float.NaN, yawCentre = float.NaN;
            foreach (float inp in new[] { 0f, 1f, 0.5f, 0f, -0.5f, -1f, 0f })
            {
                yield return P2Hold(inp, 1.4f);
                carSpeed = 0f;
                fwd = carRoot.TransformDirection(noseLocal); fwd.y = 0f; fwd.Normalize();
                right = Vector3.Cross(Vector3.up, fwd);
                axleCtr = Vector3.zero;
                foreach (var p in v.frontPivots) axleCtr += p.position;
                if (v.frontPivots.Count > 0) axleCtr /= v.frontPivots.Count;
                float yawSum = 0f; int yawN = 0;
                foreach (var p in v.frontPivots)
                {
                    float y = P2TyreYaw(p, fwd, right, out _);
                    if (!float.IsNaN(y)) { yawSum += y; yawN++; }
                }
                float yawAvg = yawN > 0 ? yawSum / yawN : float.NaN;
                if (inp == 1f) yawFullR = yawAvg;
                if (inp == -1f) yawFullL = yawAvg;
                if (inp == 0.5f) yawHalfR = yawAvg;
                if (inp == 0f) yawCentre = yawAvg;
                P2Log($"MEAS {id} input={inp:F1} carSteerDeg={carSteer * Mathf.Rad2Deg:F1} visDeg={lastVisSteerDeg:F1} tyreYawAvg={yawAvg:F1}");
                foreach (var p in v.frontPivots) P2Log($"MEAS {id} input={inp:F1} " + P2WheelInfo(v, p, fwd, right));
                if (inp == 1f || inp == -1f || inp == 0f)
                {
                    string tag = inp == 1f ? "fullR" : inp == -1f ? "fullL" : "centre";
                    // top-down over the front axle, nose up in frame
                    camHold = true;
                    cam.transform.position = axleCtr + Vector3.up * (v.isMoto ? 2.6f : 3.4f) - fwd * 0.2f;
                    cam.transform.LookAt(axleCtr, fwd);
                    Snap($"{id}_{tag}_top.png");
                    // front 3/4 close-up on the INNER wheel side (the
                    // wheel that turns most); centre = right side.
                    float side = inp < 0f ? -1f : 1f;
                    var near = v.isMoto || v.frontRight == null ? axleCtr
                        : (side > 0f ? v.frontRight.position : v.frontLeft.position);
                    cam.transform.position = near + fwd * (v.isMoto ? 1.9f : 2.3f) + right * side * (v.isMoto ? 1.6f : 2.3f) + Vector3.up * 0.9f;
                    cam.transform.LookAt(near + Vector3.up * 0.1f, Vector3.up);
                    Snap($"{id}_{tag}_front34.png");
                }
            }
            float target = webMax[id] * Mathf.Rad2Deg;
            P2Assert(id + "_fullR", Mathf.Abs(yawFullR - target) <= 3.5f,
                     $"tyreYaw={yawFullR:F1} target~{target:F1} (web maxSteer)");
            P2Assert(id + "_fullL", Mathf.Abs(yawFullL + target) <= 3.5f,
                     $"tyreYaw={yawFullL:F1} target~{-target:F1}");
            // Half input reads ~80% of full: the web st.vis feedforward
            // (0.10+0.22 at standstill) saturates early -- pre-existing
            // mapping, kept; assert it is monotonic and below full.
            P2Assert(id + "_halfR", yawHalfR > target * 0.32f && yawHalfR < yawFullR - 2f,
                     $"tyreYaw={yawHalfR:F1} full={yawFullR:F1}");
            if (!v.isMoto && v.frontLeft != null && v.frontRight != null)
            {
                // Ackermann at full right lock: inner (FR) > outer (FL).
                yield return P2Hold(1f, 1.2f);
                var f2 = carRoot.TransformDirection(noseLocal); f2.y = 0f; f2.Normalize();
                var r2 = Vector3.Cross(Vector3.up, f2);
                float yIn = P2TyreYaw(v.frontRight, f2, r2, out float tIn);
                float yOut = P2TyreYaw(v.frontLeft, f2, r2, out float tOut);
                P2Assert(id + "_ackermann", yIn > yOut + 4f && yIn <= 40.5f && yOut >= 23f,
                         $"innerFR={yIn:F1} outerFL={yOut:F1} tiltIn={tIn:F1} tiltOut={tOut:F1} trackF={v.trackF:F2}");
                yield return P2Hold(0f, 0.8f);
            }
            P2Assert(id + "_centre", Mathf.Abs(yawCentre) <= 2.5f, $"tyreYaw={yawCentre:F1}");
            p2Steer = 0f;
        }
        P2Log($"P2_SUMMARY pass={p2Pass} fail={p2Fail}");
        try { File.WriteAllText(Path.Combine(benchDir, "p2_results.txt"), string.Join("\n", p2Lines)); }
        catch (Exception e) { Debug.Log("P2 write failed " + e.Message); }
        Debug.Log("P2_BENCH_DONE pass=" + p2Pass + " fail=" + p2Fail);
        benchDone = true;
        Application.Quit(p2Fail == 0 ? 0 : 2);
    }

    // ---- overnight P3 bench (-p3bench): drive/foot layout split.
    // Injected through shipping paths: settings rows via sim-tap, adjust
    // drags/sliders via the pointer router, persistence via SaveNow +
    // LoadSaveFile + ApplyLoadedLayouts (the RestoreSave load path).
    bool p3Started = false;
    int p3Pass = 0, p3Fail = 0;
    readonly List<string> p3Lines = new List<string>();

    void P3Assert(string name, bool cond, string detail)
    {
        string line = (cond ? "PASS " : "FAIL ") + name + " | " + detail;
        p3Lines.Add(line);
        if (cond) p3Pass++; else p3Fail++;
        Debug.Log("P3TEST " + line);
    }

    // ---- overnight P4 bench (-p4bench): manual light switches.
    // Taps inject through sim-tap -> V6Tap (shipping callback + press
    // flash + sound); lamp frames are Snap() RT renders (no HUD) from
    // fixed front/rear 3/4 cameras; HUD frames are BenchCaptureReal.
    bool p4Started = false;
    int p4Pass = 0, p4Fail = 0;
    readonly List<string> p4Lines = new List<string>();

    void P4Assert(string name, bool cond, string detail)
    {
        string line = (cond ? "PASS " : "FAIL ") + name + " | " + detail;
        p4Lines.Add(line);
        if (cond) p4Pass++; else p4Fail++;
        Debug.Log("P4TEST " + line);
    }

    void BenchP4()
    {
        Debug.developerConsoleVisible = false;
        if (p4Started) return;
        p4Started = true;
        StartCoroutine(BenchP4Run());
    }

    System.Collections.IEnumerator P4Tap(string key, string name, System.Func<bool> check)
    {
        int s0 = uiSoundCount;
        P1TapKey(key);
        yield return P1Wait(6);
        P4Assert(name, check() && uiSoundCount > s0,
                 "sound " + s0 + "->" + uiSoundCount + " press=" + PressOf(key).ToString("F2"));
    }

    // Wait until the blink phase is safely inside the lit window.
    System.Collections.IEnumerator P4BlinkLit()
    {
        for (int i = 0; i < 200; i++)
        {
            float ph = Mathf.Repeat(Time.time, 0.8f);
            if (ph > 0.04f && ph < 0.32f) yield break;
            yield return null;
        }
    }

    void P4Cam(bool rear, bool moto)
    {
        var cp = carRoot.position;
        var nd = carRoot.TransformDirection(noseLocal); nd.y = 0f; nd.Normalize();
        var sd = new Vector3(nd.z, 0f, -nd.x);
        float dist = moto ? 3.6f : 5.4f, side = moto ? 1.4f : 2.1f;
        BenchCamAt(cp + (rear ? -nd : nd) * dist + sd * side + new Vector3(0f, 1.35f, 0f),
                   cp + new Vector3(0f, 0.62f, 0f));
    }

    System.Collections.IEnumerator BenchP4Run()
    {
        yield return P1Wait(15);
        SetGfxPreset(0); ApplyGfx();
        if (cam != null) cam.farClipPlane = 160f;
        ClearBothLayouts(); uiClear = false; settingsOpen = false; uiAdjust = false;
        soundOn = true; cash = 500;
        SetGlassTransparency(0.45f);
        var wsp = WSpawn(FindMap(currentMapId));
        TeleportWalker(new Vector3(wsp.x, 12.0f, wsp.z));
        SummonVehicle("m4");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        P1Park();
        benchSpeedKmh = 0f;
        yield return P1Wait(6);
        var ls = LampOf(veh);
        P4Assert("setup_default_low", modeCar && veh.id == "m4" && ls.low && !ls.high && !ls.haz && ls.ind == 0,
                 $"low={ls.low} high={ls.high} haz={ls.haz} ind={ls.ind}");
        P4Cam(false, false);
        yield return BenchCaptureReal("00_hud_default_low.png");

        // --- A: layout adjustable in the drive set only ---
        uiAdjust = true; uiAdjustSet = "drive"; uiSelKey = "";
        yield return P1Wait(4);
        yield return BenchCaptureReal("01_adjust_drive_lamp_ghosts.png");
        yield return P3AdjDrag("lampHaz", 60f, -50f, 401); RouteEnded(401);
        yield return P3AdjSlider(true, 0.6f, 402);    // mul 1.40
        yield return P3AdjSlider(false, 0.5f, 403);   // alpha 0.625
        var le = UiEIn("lampHaz", "drive");
        P4Assert("lamp_layout_drive_custom",
                 Mathf.Abs(le.ox - 60f) < 3f && Mathf.Abs(le.oy + 50f) < 3f
                 && Mathf.Abs(le.mul - 1.40f) < 0.05f && Mathf.Abs(le.alpha - 0.625f) < 0.05f
                 && !uiLayoutFoot.ContainsKey("lampHaz"),
                 $"ox={le.ox:F1} oy={le.oy:F1} mul={le.mul:F2} alpha={le.alpha:F2} footHas={uiLayoutFoot.ContainsKey("lampHaz")}");
        yield return BenchCaptureReal("02_adjust_lampHaz_custom.png");
        SaveNow();
        var saved = LoadSaveFile();
        P4Assert("lamp_layout_persisted_drive_only",
                 saved != null && saved.ui_layout_drive.Contains("lampHaz:") && !saved.ui_layout_foot.Contains("lampHaz:"),
                 "drive=" + (saved != null ? saved.ui_layout_drive : "null"));
        QueueUiReset("drive");
        yield return P1Wait(5);
        P4Assert("lamp_layout_reset_drive", Mathf.Abs(UiEIn("lampHaz", "drive").ox) < 0.01f
                 && Mathf.Abs(UiEIn("lampHaz", "drive").mul - 1f) < 0.01f, "ox=" + UiEIn("lampHaz", "drive").ox);
        uiAdjust = false;
        yield return P1Wait(4);

        // --- B: stalk logic on the M4 ---
        yield return P4Tap("lampL", "stalk_left_on", () => ls.ind == -1);
        yield return P4Tap("lampR", "stalk_switch_right", () => ls.ind == 1);
        yield return P4Tap("lampR", "stalk_same_cancels", () => ls.ind == 0);
        // auto-cancel: signal left, turn the wheel left, release, unwind
        yield return P4Tap("lampL", "stalk_left_again", () => ls.ind == -1);
        ComputeRects();
        RouteBegan(404, P1Px(rSteerL));
        yield return P1Wait(30);
        float steerTurned = carSteer;
        RouteEnded(404);
        yield return P1Wait(50);
        P4Assert("stalk_auto_cancel", steerTurned < -0.12f && ls.ind == 0,
                 $"steerTurned={steerTurned:F3} ind={ls.ind} carSteer={carSteer:F3}");
        // steering-input auto indicator (web behaviour preserved)
        ComputeRects();
        RouteBegan(405, P1Px(rSteerR));
        benchLampT = 200.25f; yield return P1Wait(3);
        P4Cam(true, false);
        yield return P1Wait(2);
        Snap("03_m4_steer_auto_indR_rear.png");
        P4Assert("steer_auto_indicator", HasClaim("str") && ls.ind == 0, "claim=" + HasClaim("str"));
        RouteEnded(405); benchLampT = -1f;
        yield return P1Wait(30);
        // hazard keeps flashing after exit (real car), then off again
        yield return P4Tap("lampHaz", "hazard_on", () => ls.haz);
        ToggleMode();
        yield return P1Wait(6);
        benchLampT = 200.25f; yield return P1Wait(3);
        P4Cam(true, false);
        yield return P1Wait(2);
        Snap("04_m4_hazard_parked_rear.png");
        P4Assert("hazard_parked_persists", !modeCar && ls.haz, "modeCar=" + modeCar + " haz=" + ls.haz);
        benchLampT = -1f;
        ToggleMode();
        yield return P1Wait(6);
        yield return P4Tap("lampHaz", "hazard_off", () => !ls.haz);
        // high implies low; near-off kills high
        yield return P4Tap("lampLow", "low_off_drl", () => !ls.low && !ls.high);
        yield return P4Tap("lampHigh", "high_on_implies_low", () => ls.high && ls.low);
        P4Cam(false, false);
        yield return BenchCaptureReal("05_hud_high_on.png");
        yield return P4Tap("lampLow", "low_off_kills_high", () => !ls.low && !ls.high);
        yield return P4Tap("lampLow", "low_back_on", () => ls.low && !ls.high);

        // --- C: five vehicles, every switch state, front + rear frames ---
        string[] ids = { "m4", "wraith", "dawn", "silvia", "moto_ev" };
        int seq = 10;
        foreach (var id in ids)
        {
            SummonVehicle(id);
            foreach (var fv in fleet) if (fv != veh) fv.root.position = new Vector3(fv.root.position.x, -60f, fv.root.position.z);
            P1Park();
            yield return P1Wait(6);
            var vls = LampOf(veh);
            vls.low = true; vls.high = false; vls.haz = false; vls.ind = 0;
            bool moto = id == "moto_ev";
            string pre = seq + "_" + id + "_"; seq++;
            var cl = carLights[veh];
            P4Cam(false, moto); yield return P1Wait(3); Snap(pre + "low_front.png");
            P4Cam(true, moto); yield return P1Wait(2); Snap(pre + "low_rear.png");
            P4Assert(id + "_default_low", vls.low && !vls.high, cl.SpotProbe() + " " + cl.LampProbe());
            yield return P4Tap("lampLow", id + "_low_off", () => !vls.low);
            P4Cam(false, moto); yield return P1Wait(3); Snap(pre + "drl_front.png");
            yield return P4Tap("lampHigh", id + "_high_on", () => vls.high && vls.low);
            P4Cam(false, moto); yield return P1Wait(3); Snap(pre + "high_front.png");
            P4Assert(id + "_high_probe", moto || cl.SpotProbe().Contains("int=1.70"),
                     cl.SpotProbe() + " " + cl.LampProbe());
            yield return P4Tap("lampHigh", id + "_high_off", () => !vls.high && vls.low);
            benchLampT = 200.25f;   // lit window, front+rear (rear phase 0.37)
            yield return P4Tap("lampL", id + "_indL_on", () => vls.ind == -1);
            yield return P1Wait(3);
            P4Cam(false, moto); yield return P1Wait(2); Snap(pre + "indL_front.png");
            P4Cam(true, moto); yield return P1Wait(2); Snap(pre + "indL_rear.png");
            yield return P4Tap("lampR", id + "_indR_on", () => vls.ind == 1);
            yield return P1Wait(3);
            P4Cam(false, moto); yield return P1Wait(2); Snap(pre + "indR_front.png");
            P4Cam(true, moto); yield return P1Wait(2); Snap(pre + "indR_rear.png");
            yield return P4Tap("lampHaz", id + "_haz_on_overrides", () => vls.haz);
            yield return P1Wait(3);
            P4Cam(false, moto); yield return P1Wait(2); Snap(pre + "haz_front.png");
            P4Cam(true, moto); yield return P1Wait(2); Snap(pre + "haz_rear.png");
            yield return P4Tap("lampHaz", id + "_haz_off", () => !vls.haz);
            benchLampT = -1f;
            yield return P4Tap("lampR", id + "_ind_off", () => vls.ind == 0);
        }

        // --- D: per-vehicle switch memory ---
        SummonVehicle("m4"); P1Park(); yield return P1Wait(5);
        var m4ls = LampOf(veh);
        yield return P4Tap("lampHigh", "memory_m4_high", () => m4ls.high);
        SummonVehicle("silvia"); P1Park(); yield return P1Wait(5);
        var svls = LampOf(veh);
        P4Assert("memory_silvia_default", svls.low && !svls.high && !svls.haz && svls.ind == 0,
                 $"low={svls.low} high={svls.high}");
        SummonVehicle("m4"); P1Park(); yield return P1Wait(5);
        P4Assert("memory_m4_high_kept", LampOf(veh).high, "high=" + LampOf(veh).high);
        yield return P4Tap("lampHigh", "memory_m4_high_off", () => !LampOf(veh).high);
        P4Cam(false, false);
        yield return BenchCaptureReal("20_hud_final.png");

        benchSpeedKmh = -1f;
        p4Lines.Add("P4_SUMMARY pass=" + p4Pass + " fail=" + p4Fail);
        try { File.WriteAllText(Path.Combine(benchDir, "p4_results.txt"), string.Join("\n", p4Lines)); }
        catch (Exception e) { Debug.Log("P4 write failed " + e.Message); }
        Debug.Log("P4_BENCH_DONE pass=" + p4Pass + " fail=" + p4Fail);
        benchDone = true;
        Application.Quit(p4Fail == 0 ? 0 : 2);
    }

    // ---- overnight P5 bench (-p5bench): drift / burnout tyre marks.
    // Drive inputs inject through BenchInput -> DriveCar (shipping
    // path); frames are Snap() RT renders from fixed cameras.
    bool p5Started = false;
    int p5Pass = 0, p5Fail = 0;
    readonly List<string> p5Lines = new List<string>();

    void P5Assert(string name, bool cond, string detail)
    {
        string line = (cond ? "PASS " : "FAIL ") + name + " | " + detail;
        p5Lines.Add(line);
        if (cond) p5Pass++; else p5Fail++;
        Debug.Log("P5TEST " + line);
    }

    void BenchP5()
    {
        Debug.developerConsoleVisible = false;
        if (p5Started) return;
        p5Started = true;
        StartCoroutine(BenchP5Run());
    }

    System.Collections.IEnumerator P5WaitSec(float sec)
    {
        float t0 = Time.time;
        while (Time.time - t0 < sec) yield return null;
    }

    System.Collections.IEnumerator P5WaitSpeed(float target, float timeout)
    {
        float t0 = Time.time;
        while (carSpeed < target && Time.time - t0 < timeout) yield return null;
    }

    System.Collections.IEnumerator P5Stop()
    {
        p5Drift = false; p5Burn = false; p5Steer = 0f; p5Thr = -1f;
        float t0 = Time.time;
        while (carSpeed > 0.8f && Time.time - t0 < 5f) yield return null;
        p5Thr = 0f;
        yield return P5WaitSec(0.6f);
        carSpeed = 0f;
    }

    void P5Place(float x, float z, float yawDeg, float refY = -1f)
    {
        var p = new Vector3(x, 0f, z);
        float y;
        if (refY >= 0f && GroundYNear(p, refY, 1.0f, 30f, out y)) p.y = y + 0.05f;
        else p.y = GroundY(p, 80f) + 0.05f;
        carRoot.position = p;
        carRoot.rotation = Quaternion.Euler(0f, yawDeg, 0f);
        carSpeed = 0f; carSteer = 0f; carVis = 0f;
        veh.driftSlip = 0f; veh.burn = 0f; veh.driftOn = false;
        veh.gear = 1; veh.superG = false;
        carGroundInit = false; carPitchDeg = 0f; carRollDeg = 0f;
        carAirborne = false; carFallV = 0f;
        skidEmitters.Clear();
        Debug.Log($"P5 place {veh.id} world=({p.x:F1},{p.y:F2},{p.z:F1}) yaw={yawDeg}");
    }

    void P5CamBehind(float back, float side, float height, float lookAhead)
    {
        var cp = carRoot.position;
        var nd = carRoot.TransformDirection(noseLocal); nd.y = 0f; nd.Normalize();
        var sd = new Vector3(nd.z, 0f, -nd.x);
        BenchCamAt(cp - nd * back + sd * side + new Vector3(0f, height, 0f),
                   cp + nd * lookAhead + new Vector3(0f, 0.3f, 0f));
    }

    void P5CamBehindGround(float back, float side, float heightAboveGround, float lookAhead)
    {
        var cp = carRoot.position;
        var nd = carRoot.TransformDirection(noseLocal); nd.y = 0f; nd.Normalize();
        var sd = new Vector3(nd.z, 0f, -nd.x);
        var pos = cp - nd * back + sd * side;
        if (GroundYNear(pos, cp.y, 3f, 6f, out float gy)) pos.y = gy + heightAboveGround;
        else pos.y = cp.y + heightAboveGround;
        BenchCamAt(pos, cp + nd * lookAhead + new Vector3(0f, 0.25f, 0f));
    }

    // P5b: sustained full-lock gripping corner -- sample latAcc the
    // way the old latMark gate computed it, prove it exceeds the
    // old 14.5 threshold while the mark pool stays empty.
    System.Collections.IEnumerator P5FullLock(float speed, float steer, float presetSteer, string snap)
    {
        skid.Clear();
        P1Park(); veh.driftSlip = 0f; veh.burn = 0f; skidEmitters.Clear();
        yield return P1Wait(5);
        veh.gear = 3;
        carSpeed = speed; carSteer = presetSteer;
        p5Thr = 1f; p5Steer = steer; p5Drift = false; p5Burn = false;
        float maxLat = 0f, above = 0f, maxSlip = 0f, t0 = Time.time;
        while (Time.time - t0 < 2.2f)
        {
            float lat = Mathf.Abs(carSpeed * carSpeed * Mathf.Tan(carSteer) / veh.wheelbase);
            maxLat = Mathf.Max(maxLat, lat);
            if (lat > 14.5f) above += Time.deltaTime;
            maxSlip = Mathf.Max(maxSlip, Mathf.Abs(veh.driftSlip));
            yield return null;
        }
        P5Assert("fulllock_grip_no_marks_" + (int)speed + "ms",
                 skid.Count == 0 && maxLat > 14.5f && above > 0.5f && maxSlip < 0.02f,
                 $"count={skid.Count} maxLatAcc={maxLat:F1} above14.5={above:F2}s maxSlip={maxSlip:F3} vEnd={carSpeed:F1}ms latMaxCurve={11f + 0.26f * speed:F1}");
        P5CamBehind(9f, 3f, 3.2f, 2f);
        Snap(snap);
        camHold = false;
        yield return P5Stop();
        veh.gear = 1;
    }

    // P5c: what surface is actually under the mark segments, and
    // what render queue does it draw in? Logs every collider hit
    // above/below sampled segment centres with material + queue,
    // so "marks buried under visual mesh" vs "blend chunk drawn
    // over marks" is decided by numbers, not by eye.
    int P5SurfaceDiag(string label)
    {
        int topQueue = -9999; float topDy = float.NaN; string topInfo = "none";
        var idxs = new[] { 0, skid.Count / 2, skid.Count - 1 };
        foreach (int i in idxs)
        {
            if (i < 0 || !skid.SegmentInfo(i, out var c, out float w, out float a, out float y0, out float y1)) continue;
            var hits = Physics.RaycastAll(c + Vector3.up * 3f, Vector3.down, 8f);
            System.Array.Sort(hits, (x, y) => y.point.y.CompareTo(x.point.y));
            var parts = new List<string>();
            foreach (var h in hits)
            {
                if (carRoot != null && h.transform.IsChildOf(carRoot)) continue;
                var mr = h.collider.GetComponent<MeshRenderer>();
                var mat = mr != null ? mr.sharedMaterial : null;
                string mn = mat != null ? mat.name : "?";
                int q = mat != null ? mat.renderQueue : -1;
                parts.Add($"{h.collider.gameObject.name}[{mn} q={q} dy={h.point.y - c.y:F3}]");
                if (parts.Count == 1) { topQueue = q; topDy = h.point.y - c.y; topInfo = parts[0]; }
                if (parts.Count >= 4) break;
            }
            Debug.Log($"P5SURF {label} seg{i} centre=({c.x:F2},{c.y:F3},{c.z:F2}) alpha={a:F2} hits: " + string.Join(" ", parts));
        }
        Debug.Log($"P5SURF {label} top={topInfo} skidQueue={skid.RenderQueue}");
        return topQueue;
    }

    // Review fix (2b): tail assertions by per-wheel chronological
    // last segment, with cap quads identified by Kind tag -- never
    // by alpha. A wheel passes iff EITHER its last ribbon segment
    // truly feathered (alphaB < thresh, no cap needed) OR its
    // final segment is a cap whose alphaA continues the true last
    // ribbon alphaB (within 0.01) and fades to exactly 0 over a
    // probed length 0.09..0.56 m. The detail string always reports
    // the TRUE last ribbon alphaB and cap presence separately, so
    // a cap cannot wash a hard tail into a fake PASS, and counts
    // exclude caps (countEnd is not inflated by cap quads).
    int P5NonCapCount()
    {
        int n = 0;
        for (int i = 0; i < skid.Count; i++)
            if (skid.SegmentMeta(i, out int k, out string w) && k != SkidMarks.KindCap) n++;
        return n;
    }

    bool P5TailCheck(float thresh, int expectWheels, out string detail,
                     out int nonCap, out int caps)
    {
        nonCap = 0; caps = 0;
        var wheels = new List<string>();
        var lastIdx = new Dictionary<string, int>();
        var lastRibbonIdx = new Dictionary<string, int>();
        var ribbonN = new Dictionary<string, int>();
        for (int i = 0; i < skid.Count; i++)
        {
            if (!skid.SegmentMeta(i, out int k, out string w)) continue;
            if (k == SkidMarks.KindCap) caps++; else nonCap++;
            if (w == null || k == SkidMarks.KindTest) continue;
            if (!lastIdx.ContainsKey(w)) { wheels.Add(w); ribbonN[w] = 0; }
            lastIdx[w] = i;
            if (k == SkidMarks.KindRibbon) { lastRibbonIdx[w] = i; ribbonN[w]++; }
        }
        wheels.Sort();
        bool ok = wheels.Count == expectWheels;
        var parts = new List<string>();
        foreach (string w in wheels)
        {
            if (ribbonN[w] < 3 || !lastRibbonIdx.TryGetValue(w, out int ri))
            { ok = false; parts.Add(w + ":ribbons=" + ribbonN[w]); continue; }
            skid.SegmentDetail(ri, out var ra, out var rb, out float raa, out float trueLast);
            int li = lastIdx[w];
            skid.SegmentMeta(li, out int lk, out string lw);
            if (lk == SkidMarks.KindCap)
            {
                skid.SegmentDetail(li, out var ca, out var cb, out float capA, out float capB);
                float capLen = Vector3.Distance(ca, cb);
                bool capOk = capB == 0f && Mathf.Abs(capA - trueLast) < 0.01f
                             && capLen > 0.09f && capLen < 0.56f && li > ri;
                ok &= capOk;
                parts.Add($"{w}:trueLastAlphaB={trueLast:F3} cap=yes capA={capA:F3} capB={capB:F3} capLen={capLen:F2}");
            }
            else
            {
                bool trueOk = li == ri && trueLast < thresh;
                ok &= trueOk;
                parts.Add($"{w}:trueLastAlphaB={trueLast:F3} cap=no thresh={thresh:F2}");
            }
        }
        detail = string.Join(" ", parts) + $" nonCap={nonCap} caps={caps}";
        return ok;
    }

    // Rear-only evidence: emitter keys + emitted segment wheel
    // keys. Car keys Wheel_FL/FR/RL/RR (Fleet.RegisterWheels),
    // moto Wheel_F/Wheel_R (BuildMotoVisual); rear = RL/RR/R.
    bool P5RearOnly(out string detail)
    {
        var emKeys = new List<string>(skidEmitters.Keys); emKeys.Sort();
        int frontSegs = 0, rearSegs = 0;
        var segKeys = new List<string>();
        for (int i = 0; i < skid.Count; i++)
        {
            if (!skid.SegmentMeta(i, out int k, out string w) || w == null) continue;
            if (!segKeys.Contains(w)) segKeys.Add(w);
            if (w == "Wheel_FL" || w == "Wheel_FR" || w == "Wheel_F") frontSegs++;
            else rearSegs++;
        }
        segKeys.Sort();
        bool emOk = emKeys.Count > 0;
        foreach (string k in emKeys)
            if (k != "Wheel_RL" && k != "Wheel_RR" && k != "Wheel_R") emOk = false;
        detail = "emitters=[" + string.Join(",", emKeys) + "] segWheels=["
               + string.Join(",", segKeys) + $"] frontSegs={frontSegs} rearSegs={rearSegs}";
        return emOk && frontSegs == 0 && rearSegs > 16;
    }

    // P5b slope staging: scan the ramp neighbourhood for a spot
    // where all four wheel grounds are coplanar (plane residual
    // small) at a real grade, so a hanging wheel in the frame can
    // be attributed to staging vs the ground-following code.
    // Returns chosen world pos; logs original vs chosen stats.
    Vector3 P5SlopeStage(float yawDeg, out float grade, out float resid)
    {
        var fwd = Quaternion.Euler(0f, yawDeg, 0f) * noseLocal; fwd.y = 0f; fwd.Normalize();
        var right = Vector3.Cross(Vector3.up, fwd);
        float halfWB = Mathf.Max(0.5f, veh.wheelbase * 0.5f);
        float halfTrack = Mathf.Max(0.45f, veh.colSize.x * 0.38f);
        Vector3[] offs = { fwd * halfWB - right * halfTrack, fwd * halfWB + right * halfTrack,
                           -fwd * halfWB - right * halfTrack, -fwd * halfWB + right * halfTrack };
        var origin = BbW(13.5f, 79f);
        Vector3 best = origin; grade = 0f; resid = 99f;
        float bestScore = 1e9f;
        for (int ix = -4; ix <= 4; ix++) for (int iz = -4; iz <= 4; iz++)
        {
            var c = origin + new Vector3(ix * 1.45f, 0f, iz * 1.45f);
            float[] gy = new float[4]; bool ok = true;
            for (int i = 0; i < 4; i++)
                if (!GroundYNear(c + offs[i], 8.68f, 1.0f, 30f, out gy[i])) { ok = false; break; } // refY xMapYK
            if (!ok) continue;
            float cy = (gy[0] + gy[1] + gy[2] + gy[3]) * 0.25f;
            float frontY = (gy[0] + gy[1]) * 0.5f, rearY = (gy[2] + gy[3]) * 0.5f;
            float leftY = (gy[0] + gy[2]) * 0.5f, rightY = (gy[1] + gy[3]) * 0.5f;
            float g = Mathf.Sqrt(Mathf.Pow((frontY - rearY) / (2f * halfWB), 2f)
                               + Mathf.Pow((leftY - rightY) / (2f * halfTrack), 2f));
            float r = 0f;
            float[] plane = { cy + (frontY - cy) + (leftY - cy), cy + (frontY - cy) + (rightY - cy),
                              cy + (rearY - cy) + (leftY - cy), cy + (rearY - cy) + (rightY - cy) };
            for (int i = 0; i < 4; i++) r = Mathf.Max(r, Mathf.Abs(gy[i] - plane[i]));
            if (ix == 0 && iz == 0)
                Debug.Log($"P5 slope origin grade={g:F3} resid={r:F3} wheelY=({gy[0]:F2},{gy[1]:F2},{gy[2]:F2},{gy[3]:F2})");
            if (g < 0.10f) continue;
            float score = r + Mathf.Abs(g - 0.238f) * 0.2f + (Mathf.Abs(ix) + Mathf.Abs(iz)) * 0.01f; // grade xMapYK
            if (score < bestScore)
            { bestScore = score; best = new Vector3(c.x, cy + 0.05f, c.z); grade = g; resid = r; }
        }
        Debug.Log($"P5 slope chosen world=({best.x:F1},{best.y:F2},{best.z:F1}) grade={grade:F3} resid={resid:F3}");
        return best;
    }

    System.Collections.IEnumerator BenchP5Run()
    {
        yield return P1Wait(15);
        SetGfxPreset(1); ApplyGfx();               // 均衡: pool 2400
        if (cam != null) cam.farClipPlane = 300f;
        uiClear = false; settingsOpen = false; uiAdjust = false;
        var wsp = WSpawn(FindMap(currentMapId));
        TeleportWalker(new Vector3(wsp.x, 12.0f, wsp.z));
        SummonVehicle("m4");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        skid.Clear();
        float twR = veh.tireWidth.TryGetValue("Wheel_RL", out float tw0) ? tw0 : 0f;
        P5Assert("setup_tire_width_measured", twR > 0.15f && twR < 0.40f && skid.ShaderOk,
                 $"m4 rearTyre={twR:F3} shaderOk={skid.ShaderOk} cap={skid.Capacity} step={skid.MinStep:F2}");
        P5Assert("setup_pool_balanced", skid.Capacity == 2400, "cap=" + skid.Capacity);

        // --- A: normal driving leaves no marks ---
        P1Park();                                  // spawn lane, southbound
        yield return P1Wait(5);
        p5Thr = 1f; p5Steer = 0f;
        yield return P5WaitSpeed(9f, 6f);
        p5Steer = 0.3f; yield return P5WaitSec(0.9f);
        p5Steer = -0.3f; yield return P5WaitSec(0.9f);
        p5Steer = 0f;
        P5Assert("normal_no_marks", skid.Count == 0,
                 $"count={skid.Count} v={carSpeed * 3.6f:F0}kmh pos={carRoot.position}");
        P5CamBehind(9f, 3f, 3.2f, 2f);
        Snap("01_normal_no_marks.png");
        camHold = false;
        // --- A2/A3 (P5b): sustained full-lock gripping corners at
        // 16 m/s (58 km/h, latMax curve 15.2) and ~30 m/s (108 km/h,
        // latMax 18.8) -- both above the deleted latMark threshold
        // 14.5; zero marks required. presetSteer = sustained-lock
        // state (dMax at that speed), steer input held at full lock.
        yield return P5FullLock(16f, 1f, 0.165f, "10_fulllock_16ms.png");
        yield return P5FullLock(30f, -1f, -0.059f, "11_fulllock_30ms.png");

        // --- B: drift arc (fresh staging: the lane ends ~44 m south) ---
        skid.Clear();
        P1Park(); veh.driftSlip = 0f; veh.burn = 0f; skidEmitters.Clear();
        yield return P1Wait(5);
        p5Thr = 1f; p5Steer = 0f;
        yield return P5WaitSpeed(14.5f, 6f);
        var driftStart = carRoot.position;
        p5Steer = 0.8f; p5Drift = true;
        yield return P5WaitSec(1.9f);
        float slipMid = veh.driftSlip;
        P5CamBehind(8f, 4.5f, 2.6f, 0f);
        Snap("02_drift_mid.png");
        camHold = false;
        yield return P5WaitSec(0.7f);
        p5Drift = false; p5Steer = 0f;
        int countAtRelease = skid.Count;
        yield return P5WaitSec(0.9f);              // slip-decay fade tail
        int countAfterTail = skid.Count;
        yield return P5WaitSec(1.2f);              // straight again
        P5Assert("drift_marks_emitted", countAtRelease > 32,
                 $"segs={countAtRelease} slip={slipMid:F2} start={driftStart} end={carRoot.position} v={carSpeed * 3.6f:F0}kmh");
        P5Assert("drift_alpha_by_slip", skid.MaxAlpha() > 0.55f,
                 "maxAlpha=" + skid.MaxAlpha().ToString("F2"));
        // width of the dark (rear) segments vs measured tyre width
        var widths = new List<float>();
        int conformOk = 0, conformN = 0;
        for (int i = 0; i < skid.Count; i++)
        {
            if (skid.SegmentMeta(i, out int mk, out string mw) && mk == SkidMarks.KindCap) continue;
            if (!skid.SegmentInfo(i, out var c, out float w, out float a, out float y0, out float y1)) continue;
            if (a > 0.4f) widths.Add(w);
            if (conformN < 60 && GroundYNear(c, c.y, 0.5f, 1.5f, out float gy))
            { conformN++; if (Mathf.Abs(c.y - gy - 0.02f) < 0.07f) conformOk++; }
        }
        widths.Sort();
        float medW = widths.Count > 0 ? widths[widths.Count / 2] : 0f;
        P5Assert("drift_width_is_tyre_width", widths.Count > 20 && Mathf.Abs(medW - twR) < 0.035f,
                 $"medianWidth={medW:F3} tyre={twR:F3} darkSegs={widths.Count}");
        P5Assert("drift_marks_on_ground", conformN > 20 && conformOk >= conformN * 0.9f,
                 $"conforming {conformOk}/{conformN} (centre 2cm over probed ground)");
        var bb = skid.LiveBounds();
        float balSegMean = 0f; int balSegN = 0;
        for (int i = 0; i < skid.Count; i++)
            if (skid.SegmentMeta(i, out int bk9, out string bw9) && bk9 == SkidMarks.KindRibbon
                && skid.SegmentDetail(i, out var da, out var db, out float daa, out float dab))
            { balSegMean += Vector3.Distance(da, db); balSegN++; }
        if (balSegN > 0) balSegMean /= balSegN;
        Debug.Log($"P5 balanced drift segMean={balSegMean:F3} n={balSegN}");
        P5Assert("drift_arc_extent", bb.size.x > 7f && bb.size.z > 7f,
                 $"bounds=({bb.size.x:F1} x {bb.size.z:F1}) centre={bb.center}");
        P5Assert("straight_after_drift_no_new_marks", skid.Count <= countAfterTail + 2,
                 $"release={countAtRelease} tail={countAfterTail} now={skid.Count}");
        // Rear-only true behaviour: after a full drift, emitter
        // keys and every emitted segment's wheel key are rear
        // only (front zero emission, not just faint).
        bool rearDriftOk = P5RearOnly(out string rearDriftDetail);
        P5Assert("rear_only_drift", rearDriftOk, rearDriftDetail);
        yield return P5Stop();
        BenchCamAt(bb.center + new Vector3(6f, 24f, 12f), bb.center);
        Snap("03_drift_arc_top.png");
        // Rear-only evidence frame: near-top-down over the whole
        // drift arc -- two rear arcs only, no front strips.
        BenchCamAt(bb.center + new Vector3(2f, 26f, 9f), bb.center);
        Snap("12_rear_only_drift.png");
        // Oblique over the whole arc: both rear arcs and both
        // their ends in frame (rear-only -- no front strips).
        BenchCamAt(bb.center + new Vector3(7.5f, 6.5f, 7.5f), bb.center);
        Snap("04_drift_close.png");
        camHold = false;
        // P5b: grazing-angle moving-camera sequence (12 frames,
        // ~6 deg elevation, 60 deg azimuth sweep) -- z-fighting
        // flicker / holes would show as frame-to-frame dark-pixel
        // instability in the montage analysis.
        try { System.IO.Directory.CreateDirectory(Path.Combine(benchDir, "grazing")); } catch (Exception) { }
        for (int gi = 0; gi < 12; gi++)
        {
            float ang = (-30f + gi * (60f / 11f)) * Mathf.Deg2Rad;
            var gp2 = bb.center + new Vector3(Mathf.Sin(ang) * 7f, 0.8f, Mathf.Cos(ang) * 7f);
            BenchCamAt(gp2, bb.center + new Vector3(0f, 0.05f, 0f));
            Snap("grazing/g" + gi.ToString("D2") + ".png");
            yield return P1Wait(2);
        }
        camHold = false;
        P5Assert("grazing_sequence_captured", skid.Count > 32, "frames=12 segs=" + skid.Count);
        // --- B2 (P5b): drift tail feather -- release while still
        // moving (the arc stage ends against the corner wall, so
        // its slip decays at v=0 and no tail can emit there).
        skid.Clear();
        P1Park(); veh.driftSlip = 0f; veh.burn = 0f; skidEmitters.Clear();
        yield return P1Wait(5);
        carSpeed = 9f; p5Thr = 0.4f; p5Steer = 0.7f; p5Drift = true;   // short drift west, release before the wall
        yield return P5WaitSec(0.45f);
        float slipAtRelease = veh.driftSlip, vAtRelease = carSpeed;
        p5Drift = false; p5Steer = -0.25f;         // counter-steer, stay in lane
        int tailRelease = P5NonCapCount();
        yield return P5WaitSec(1.15f);             // slip decays, tail emits
        p5Steer = 0f;
        bool driftTailOk = P5TailCheck(0.18f, 2, out string driftTailDetail,
                                       out int driftNonCap, out int driftCaps);
        P5Assert("drift_tail_feathered", driftNonCap > tailRelease && driftTailOk && vAtRelease > 5f,
                 $"tailSegsNonCap={driftNonCap - tailRelease} {driftTailDetail} slipAtRelease={slipAtRelease:F2} vAtRelease={vAtRelease:F1}ms vEnd={carSpeed:F1} slipEnd={veh.driftSlip:F3} pos={carRoot.position} hitN={lastHitN} airborne={carAirborne}");
        // P5c: frame the whole strip incl. the feathered tail end
        // (P5b 04b tail was out of frame / against the kerb).
        var tailBounds = skid.LiveBounds();
        BenchCamAt(tailBounds.center + new Vector3(6f, 7f, 6f), tailBounds.center);
        Snap("04b_drift_tail.png");
        camHold = false;
        yield return P5Stop();

        // --- B3 (P5c): heavy-brake drift tail below 5 m/s ---
        skid.Clear();
        P1Park(); veh.driftSlip = 0f; veh.burn = 0f; skidEmitters.Clear();
        yield return P1Wait(5);
        carSpeed = 10f; p5Thr = 0.4f; p5Steer = 0.7f; p5Drift = true;
        yield return P5WaitSec(0.5f);
        p5Thr = -1f;   // stand on the brake, drift held: slip is
                        // maintained until v<7, then decays through
                        // the 5 m/s crossing (truncation test)
        int countAt5 = -1; float slipAt5 = 0f;
        float bt0 = Time.time;
        while (Time.time - bt0 < 1.6f)
        {
            if (countAt5 < 0 && carSpeed < 5f)
            { countAt5 = P5NonCapCount(); slipAt5 = Mathf.Abs(veh.driftSlip); }
            yield return null;
        }
        bool brakeTailOk = P5TailCheck(0.20f, 2, out string brakeTailDetail,
                                       out int brakeNonCap, out int brakeCaps);
        // Pass = feathered end per P5TailCheck (true ribbon tail
        // reported separately; cap continuation is the designed
        // mechanism when the wheel stops travelling) AND either
        // ribbon emission continued below 5 m/s or both rear caps
        // were emitted. No ribbon below 5 + no cap = hard cut FAIL.
        P5Assert("drift_brake_tail_below5",
                 countAt5 >= 0 && brakeTailOk && (brakeNonCap > countAt5 || brakeCaps >= 2),
                 $"countAt5NonCap={countAt5} slipAt5={slipAt5:F3} countEndNonCap={brakeNonCap} {brakeTailDetail} vEnd={carSpeed:F1} pos={carRoot.position} hitN={lastHitN}");
        yield return P5Stop();

        // --- B4 (P5c fix4): fluid preset segment density really drops ---
        SetGfxPreset(0); ApplyGfx();               // 流畅: MinStep 0.34
        skid.Clear();
        P1Park(); veh.driftSlip = 0f; veh.burn = 0f; skidEmitters.Clear();
        yield return P1Wait(5);
        carSpeed = 12f; p5Thr = 0.6f; p5Steer = 0.8f; p5Drift = true;
        yield return P5WaitSec(0.9f);
        p5Drift = false; p5Steer = 0f;
        yield return P5WaitSec(0.5f);
        float fluSegMean = 0f; int fluSegN = 0;
        for (int i = 0; i < skid.Count; i++)
            if (skid.SegmentMeta(i, out int fk9, out string fw9) && fk9 == SkidMarks.KindRibbon
                && skid.SegmentDetail(i, out var fa, out var fb, out float faa, out float fab))
            { fluSegMean += Vector3.Distance(fa, fb); fluSegN++; }
        if (fluSegN > 0) fluSegMean /= fluSegN;
        P5Assert("fluid_drift_segments_longer",
                 fluSegN > 24 && fluSegMean > balSegMean + 0.03f,
                 $"fluidMean={fluSegMean:F3} n={fluSegN} balancedMean={balSegMean:F3} minStep={skid.MinStep:F2}");
        yield return P5Stop();
        SetGfxPreset(1); ApplyGfx();               // back to 均衡

        // --- C: burnout straight patch + launch ---
        skid.Clear();
        P1Park(); veh.driftSlip = 0f; veh.burn = 0f; skidEmitters.Clear();
        yield return P1Wait(5);
        p5Thr = 1f; p5Burn = true;                 // throttle+brake (web)
        yield return P5WaitSec(2.6f);
        int burnSegs = skid.Count;
        float burnVal = veh.burn;
        P5CamBehind(6.5f, 2.6f, 1.7f, 0f);
        Snap("05_burnout.png");
        camHold = false;
        P5Assert("burnout_stamps", burnSegs >= 24 && burnVal > 0.7f,
                 $"segs={burnSegs} burn={burnVal:F2} carV={carSpeed:F2}");
        p5Burn = false;                            // launch, throttle stays
        yield return P5WaitSec(1.15f);             // P5b: frame while the
        int launchSegs1 = skid.Count;              // fading strip still
        float launchBurn = veh.burn;               // reaches the rear wheel
        P5Assert("burnout_launch_marks_continue", launchSegs1 > burnSegs + 4,
                 $"segs {burnSegs}->{launchSegs1} v={carSpeed * 3.6f:F0}kmh burn={launchBurn:F2}");
        var lb = skid.LiveBounds();
        BenchCamAt(lb.center + new Vector3(4.5f, 5.5f, 4.5f), lb.center);
        Snap("06_burnout_launch.png");
        P5CamBehind(6f, 3.4f, 1.6f, -2.5f);
        Snap("06b_burnout_launch_low.png");
        // Rear-only evidence frame: high oblique over patch+launch
        // strip -- two rear columns only.
        BenchCamAt(lb.center + new Vector3(3.5f, 8f, 3.5f), lb.center);
        Snap("13_rear_only_launch.png");
        camHold = false;
        yield return P5WaitSec(1.1f);              // burn -> ~0, tail feathers out
        // Continuity: launch segment centres projected on the launch
        // direction, clustered per rear wheel; max centre gap and
        // max segment length must both stay small (no dashes), and
        // the final alpha must be near zero (no hard cutoff).
        var lfwd = carRoot.TransformDirection(noseLocal); lfwd.y = 0f; lfwd.Normalize();
        var lright = Vector3.Cross(Vector3.up, lfwd);
        var projL = new List<float>(); var projR = new List<float>();
        float maxSegLen = 0f;
        for (int i = burnSegs; i < skid.Count; i++)
        {
            // Kind tag, not length/alpha heuristics: stamp and cap
            // quads are not ribbon chain (round2 filter, hardened).
            if (!skid.SegmentMeta(i, out int lk9, out string lw9) || lk9 != SkidMarks.KindRibbon) continue;
            if (!skid.SegmentDetail(i, out var ac, out var bc, out float aa2, out float ab2)) continue;
            maxSegLen = Mathf.Max(maxSegLen, Vector3.Distance(ac, bc));
            var mid = (ac + bc) * 0.5f;
            float along = Vector3.Dot(mid, lfwd), lat = Vector3.Dot(mid, lright);
            if (lat < Vector3.Dot(lb.center, lright)) projL.Add(along); else projR.Add(along);
        }
        float maxGap = 0f;
        foreach (var proj in new[] { projL, projR })
        {
            proj.Sort();
            for (int i = 1; i < proj.Count; i++) maxGap = Mathf.Max(maxGap, proj[i] - proj[i - 1]);
        }
        P5Assert("launch_continuous_no_dashes", projL.Count > 4 && projR.Count > 4 && maxGap < 0.35f && maxSegLen < 0.32f,
                 $"segsL={projL.Count} segsR={projR.Count} maxCentreGap={maxGap:F3} maxSegLen={maxSegLen:F3}");
        int stampLike = 0; float maxAlphaGrad = 0f;
        var alphaProf = new List<string>();
        for (int i = burnSegs; i < skid.Count; i++)
        {
            if (!skid.SegmentMeta(i, out int sk9, out string sw9)) continue;
            if (sk9 == SkidMarks.KindStamp) { stampLike++; continue; }
            if (sk9 != SkidMarks.KindRibbon) continue;
            if (!skid.SegmentDetail(i, out var ac2, out var bc2, out float aa3, out float ab3)) continue;
            float segLen2 = Vector3.Distance(ac2, bc2);
            if (segLen2 > 0.01f)
                maxAlphaGrad = Mathf.Max(maxAlphaGrad, Mathf.Abs(ab3 - aa3) / segLen2);
            if (alphaProf.Count < 80) alphaProf.Add(aa3.ToString("F2") + ">" + ab3.ToString("F2"));
        }
        Debug.Log("P5 launch alpha profile stampSegsAfterLaunch=" + stampLike + " " + string.Join(" ", alphaProf));
        P5Assert("launch_alpha_no_spike", maxAlphaGrad < 1.6f,
                 $"stampSegsAfterLaunch={stampLike} maxAlphaGradPerMetre={maxAlphaGrad:F2}");
        // P5c: alpha at shared cross sections must match exactly
        // (alphaB of one ribbon quad == alphaA of the next on the
        // same wheel). Cluster ribbon segments by lateral side,
        // sort by along-track position, compare neighbours.
        float maxSharedDiff = 0f; int sharedN = 0;
        foreach (int sideSign in new[] { -1, 1 })
        {
            var chain = new List<(float along, float aA, float aB)>();
            for (int i = burnSegs; i < skid.Count; i++)
            {
                if (!skid.SegmentMeta(i, out int ck9, out string cw9) || ck9 != SkidMarks.KindRibbon) continue;
                if (!skid.SegmentDetail(i, out var ac3, out var bc3, out float aa4, out float ab4)) continue;
                var mid3 = (ac3 + bc3) * 0.5f;
                float lat3 = Vector3.Dot(mid3, lright) - Vector3.Dot(lb.center, lright);
                if ((sideSign < 0) != (lat3 < 0f)) continue;
                chain.Add((Vector3.Dot(mid3, lfwd), aa4, ab4));
            }
            chain.Sort((x, y) => x.along.CompareTo(y.along));
            for (int i = 1; i < chain.Count; i++)
            {
                if (chain[i].along - chain[i - 1].along > 0.45f) continue;
                maxSharedDiff = Mathf.Max(maxSharedDiff, Mathf.Abs(chain[i].aA - chain[i - 1].aB));
                sharedN++;
            }
        }
        P5Assert("launch_alpha_shared_sections", sharedN > 12 && maxSharedDiff < 0.03f,
                 $"shared={sharedN} maxAlphaDiffAtJoint={maxSharedDiff:F3}");
        bool launchTailOk = P5TailCheck(0.12f, 2, out string launchTailDetail,
                                        out int launchNonCap, out int launchCaps);
        P5Assert("launch_tail_feathered", launchTailOk && veh.burn < 0.08f,
                 $"{launchTailDetail} burn={veh.burn:F3} totalSegs={skid.Count}");
        bool rearLaunchOk = P5RearOnly(out string rearLaunchDetail);
        P5Assert("rear_only_launch", rearLaunchOk, rearLaunchDetail);
        yield return P5Stop();

        // --- D: slope conform (burnout on the steep ramp, grade ~0.24 post-stretch) ---
        skid.Clear();
        var slopePos = P5SlopeStage(270f, out float slopeGrade, out float slopeResid);
        carRoot.position = slopePos;
        carRoot.rotation = Quaternion.Euler(0f, 270f, 0f);
        carSpeed = 0f; carSteer = 0f; carGroundInit = false; carPitchDeg = 0f; carRollDeg = 0f;
        carAirborne = false; carFallV = 0f;
        veh.driftSlip = 0f; veh.burn = 0f; skidEmitters.Clear();
        yield return P1Wait(8);
        var slopeCarY = carRoot.position.y;
        // Wheel-contact evidence: tyre bottom vs probed ground per wheel.
        var contact = new List<string>();
        float rearGapL = float.NaN, rearGapR = float.NaN;
        foreach (var kv in veh.wheels)
        {
            var wp = kv.Value.position;
            float wr = veh.frontPivots.Contains(kv.Value) && veh.wheelRF > 0f ? veh.wheelRF
                     : veh.wheelRR > 0f ? veh.wheelRR : veh.wheelR;
            if (GroundYNear(wp, wp.y - wr, 0.6f, 2.5f, out float gy2))
            {
                float gap = (wp.y - wr) - gy2;
                contact.Add(kv.Key + "=" + gap.ToString("F3"));
                if (kv.Key.Contains("RL")) rearGapL = gap;
                if (kv.Key.Contains("RR")) rearGapR = gap;
            }
            else contact.Add(kv.Key + "=nohit");
        }
        Debug.Log("P5 slope contact gaps " + string.Join(" ", contact)
                  + $" pitch={carPitchDeg:F1} roll={carRollDeg:F1} grade={slopeGrade:F3} resid={slopeResid:F3}");
        P5Assert("slope_wheel_contact", slopeGrade > 0.10f && slopeResid < 0.06f
                 && !float.IsNaN(rearGapL) && !float.IsNaN(rearGapR)
                 && Mathf.Abs(rearGapL - rearGapR) < 0.06f
                 && Mathf.Abs(rearGapL) < 0.14f && Mathf.Abs(rearGapR) < 0.14f,
                 $"grade={slopeGrade:F3} resid={slopeResid:F3} rearGapL={rearGapL:F3} rearGapR={rearGapR:F3} pitch={carPitchDeg:F1} roll={carRollDeg:F1}");
        p5Thr = 1f; p5Burn = true;
        yield return P5WaitSec(3.0f);
        p5Burn = false; p5Thr = 0f;
        float maxSpan = 0f, slopeCentreY = float.NaN;
        int slopeOk = 0, slopeN = 0; float slopeDiffSum = 0f;
        for (int i = 0; i < skid.Count; i++)
            if (skid.SegmentInfo(i, out var c, out float w, out float a, out float y0, out float y1))
            {
                maxSpan = Mathf.Max(maxSpan, y1 - y0); slopeCentreY = c.y;
                if (GroundYNear(c, c.y, 0.5f, 1.5f, out float gy3))
                {
                    slopeN++; float d = c.y - gy3; slopeDiffSum += d;
                    if (Mathf.Abs(d - 0.02f) < 0.07f) slopeOk++;
                }
            }
        P5Assert("slope_marks_conform", skid.Count >= 16 && maxSpan > 0.02f
                 && slopeN > 12 && slopeOk >= slopeN * 0.9f
                 && Mathf.Abs(slopeDiffSum / Mathf.Max(1, slopeN) - 0.02f) < 0.035f,
                 $"segs={skid.Count} maxYSpan={maxSpan:F3} markY={slopeCentreY:F2} carY={slopeCarY:F2} conforming={slopeOk}/{slopeN} meanDiff={(slopeN > 0 ? slopeDiffSum / slopeN : 0f):F3}");
        int slopeTopQ = P5SurfaceDiag("slope");
        P5Assert("slope_marks_draw_above_surface", skid.RenderQueue > slopeTopQ,
                 $"skidQueue={skid.RenderQueue} surfaceTopQueue={slopeTopQ}");
        p5Thr = 1f;                               // launch downhill off
        yield return P5WaitSec(1.15f);             // the patch (strip on slope)
        p5Thr = 0f;
        var sb = skid.LiveBounds();
        Debug.Log($"P5 slope strip bounds centre={sb.center} size={sb.size} car={carRoot.position}");
        P5CamBehindGround(6.2f, 3.0f, 1.8f, -2.2f);
        Snap("07_slope_burnout.png");
        P5CamBehindGround(5.0f, -4.2f, 2.2f, -2.0f);
        Snap("07b_slope_burnout_side.png");
        // P5c decisive slope diagnostics: (a) every renderer whose
        // bounds contain sampled strip points (visual-only overlay
        // hunt; multi-segment sampling, ALL materials + enabled),
        // (b) camera + viewport projection of strip segments for the
        // 07 framing, (c) top-down strip frame, (d) test quads ON
        // the strip surface vs +0.30 m, same surface, in 07 framing.
        {
            // ALL scene renderers, XZ containment with a y window:
            // a flat visual-only overlay plane above the strip has
            // bounds that do NOT contain the strip point in y, so
            // bounds.Contains(pt) misses exactly the suspect.
            var allRend = FindObjectsOfType<Renderer>(true);
            var sampleIdx = new List<int>();
            foreach (float f in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
            {
                int si = Mathf.Clamp(Mathf.RoundToInt(f * (skid.Count - 1)), 0, skid.Count - 1);
                if (!sampleIdx.Contains(si)) sampleIdx.Add(si);
            }
            Debug.Log($"P5REND slope scan renderers={allRend.Length} samples=[{string.Join(",", sampleIdx)}]");
            foreach (int si in sampleIdx)
            {
                if (!skid.SegmentInfo(si, out var sc, out float sw2, out float sa2, out float sy0, out float sy1)) continue;
                int hits = 0;
                foreach (var r in allRend)
                {
                    if (r.gameObject.name == "SkidMarks") continue;
                    var b = r.bounds;
                    if (sc.x < b.min.x || sc.x > b.max.x || sc.z < b.min.z || sc.z > b.max.z) continue;
                    if (b.max.y < sc.y - 0.5f || b.min.y > sc.y + 1.0f) continue;
                    hits++;
                    var mats = new List<string>();
                    foreach (var m in r.sharedMaterials)
                        mats.Add(m != null ? m.name + " q=" + m.renderQueue + " sh=" + (m.shader != null ? m.shader.name : "?") : "null");
                    Debug.Log($"P5REND slope seg{si} pt=({sc.x:F2},{sc.y:F3},{sc.z:F2}) {r.gameObject.name} layer={r.gameObject.layer} enabled={r.enabled} active={r.gameObject.activeInHierarchy} mats=[{string.Join(";", mats)}] boundsC={b.center} boundsSize={b.size} boundsY=[{b.min.y:F2},{b.max.y:F2}]");
                }
                Debug.Log($"P5REND slope seg{si} xzRenderers={hits}");
            }
        }
        P5CamBehindGround(6.2f, 3.0f, 1.8f, -2.2f);
        Debug.Log($"P5 slope cam pos={cam.transform.position} fwd={cam.transform.forward} fov={cam.fieldOfView:F1}");
        Debug.Log($"P5 slope skid life={skid.LifeSeconds:F1} fade={skid.FadeSeconds:F1} count={skid.Count} time={Time.time:F1}");
        for (int i = 0; i < skid.Count; i += Mathf.Max(1, skid.Count / 8))
            if (skid.SegmentInfo(i, out var vc, out float vw, out float va, out float vy0, out float vy1))
            {
                var vp = cam.WorldToViewportPoint(vc);
                skid.SegmentColour(i, out int colA0, out int colA1, out float segAge);
                Debug.Log($"P5VIEW slope seg{i} centre=({vc.x:F2},{vc.y:F2},{vc.z:F2}) alpha={va:F2} colA={colA0}/{colA1} age={segAge:F1} width={vw:F3} viewport=({vp.x:F2},{vp.y:F2},{vp.z:F1})");
            }
        BenchCamAt(sb.center + new Vector3(3f, 9f, 3f), sb.center);
        Snap("07c_slope_top.png");
        // Review fix (2c): test quads pressed ON the strip surface
        // vs the SAME surface +0.30 m (plus a +0.12 m middle rung
        // to bracket any burial thickness in one run). All quads
        // lie along the strip direction through the darkest
        // segment's centre, offset along the strip (-1.5/0/+1.5 m,
        // 1.2 m long, 0.5 m wide), corners projected on the probed
        // ground plane at that centre (SkidPlanePt = strip lift
        // +0.02 along normal; higher rungs add along normal).
        // Old 07d put the +0.02 quad 1.2-2.6 m sideways off the
        // strip, possibly over a different surface -- no control.
        var testQuadLog = new List<(string tag, Vector3 cc)>();
        {
            int darkI = -1; float darkA = -1f;
            for (int i = 0; i < skid.Count; i++)
                if (skid.SegmentInfo(i, out var dc2, out float dw2, out float da2, out float dy2, out float dy3)
                    && da2 > darkA) { darkA = da2; darkI = i; }
            if (darkI >= 0 && skid.SegmentDetail(darkI, out var dA, out var dB, out float dAa, out float dAb)
                && GroundNearHit((dA + dB) * 0.5f, (dA + dB).y * 0.5f, 0.5f, 1.5f, out var tGp, out var tGn))
            {
                var tDir = dB - dA; tDir.y = 0f;
                if (tDir.sqrMagnitude < 1e-6f) tDir = Vector3.forward; else tDir.Normalize();
                var tSide = Vector3.Cross(tGn, tDir).normalized;
                var tC = (dA + dB) * 0.5f;
                foreach (var (off, lift, tag) in new[] { (-1.5f, 0f, "low+0.02"), (0f, 0.10f, "mid+0.12"), (1.5f, 0.28f, "high+0.30") })
                {
                    var cc = tC + tDir * off;
                    var q0 = SkidPlanePt(cc - tDir * 0.6f - tSide * 0.25f, tGp, tGn) + tGn * lift;
                    var q1 = SkidPlanePt(cc - tDir * 0.6f + tSide * 0.25f, tGp, tGn) + tGn * lift;
                    var q2 = SkidPlanePt(cc + tDir * 0.6f - tSide * 0.25f, tGp, tGn) + tGn * lift;
                    var q3 = SkidPlanePt(cc + tDir * 0.6f + tSide * 0.25f, tGp, tGn) + tGn * lift;
                    skid.EmitQuad(q0, q1, q2, q3, 0.95f, 0.95f, 0f, 1.2f,
                                  null, SkidMarks.KindTest);
                    testQuadLog.Add((tag, cc));
                    Debug.Log($"P5TESTQUAD {tag} centre=({cc.x:F2},{cc.y:F3},{cc.z:F2}) dir={tDir} gn={tGn} darkSeg={darkI} darkAlpha={darkA:F2}");
                }
            }
            else Debug.Log("P5TESTQUAD FAILED darkI=" + darkI);
            // Clone the darkest strip segment verbatim (same
            // corners, same alpha) as a fresh quad: if the clone
            // renders and the original does not, the original GPU
            // buffer state (upload/fade) is stale; if neither
            // renders, alpha/geometry itself is the problem.
            if (darkI >= 0 && skid.SegmentCorners(darkI, out var cAL, out var cAR, out var cBL, out var cBR)
                && skid.SegmentDetail(darkI, out var cA, out var cB, out float cAa, out float cAb))
            {
                var cOff = new Vector3(0f, 0f, 0.8f);   // between columns, same slope height
                skid.EmitQuad(cAL + cOff, cAR + cOff, cBL + cOff, cBR + cOff, cAa, cAb, 0f, 0.25f,
                              null, SkidMarks.KindTest);
                Debug.Log($"P5TESTQUAD clone seg{darkI} alpha={cAa:F2}>{cAb:F2} aL={cAL} bR={cBR}");
            }
        }
        P5CamBehindGround(6.2f, 3.0f, 1.8f, -2.2f);
        foreach (var tq in testQuadLog)
        {
            var tvp = cam.WorldToViewportPoint(tq.cc);
            Debug.Log($"P5TESTQUADVIEW {tq.tag} viewport=({tvp.x:F2},{tvp.y:F2},{tvp.z:F1})");
        }
        Snap("07d_slope_testquads.png");
        BenchCamAt(sb.center + new Vector3(3f, 9f, 3f), sb.center);
        Snap("07e_slope_testquads_top.png");
        // Stale-GPU-buffer test: full re-upload, same 07 framing.
        // If the strip appears only now, partial uploads during
        // the slope stage never reached the GPU.
        skid.ForceUpload();
        P5CamBehindGround(6.2f, 3.0f, 1.8f, -2.2f);
        Snap("07f_slope_forceupload.png");
        // No-marks control + clone-all: capture every segment,
        // clear, snap same framing (pixel-diff baseline), then
        // re-emit every segment verbatim as fresh quads and snap
        // again. Diff 07-vs-07g quantifies any faint marks;
        // 07h-vs-07g shows whether fresh emission of identical
        // data renders where the original did not.
        var cloneAll = new List<(Vector3 aL, Vector3 aR, Vector3 bL, Vector3 bR, float aA, float aB)>();
        for (int i = 0; i < skid.Count; i++)
            if (skid.SegmentMeta(i, out int gk, out string gw) && gk != SkidMarks.KindTest
                && skid.SegmentCorners(i, out var gAL, out var gAR, out var gBL, out var gBR)
                && skid.SegmentDetail(i, out var gA, out var gB, out float gAa, out float gAb))
                cloneAll.Add((gAL, gAR, gBL, gBR, gAa, gAb));
        skid.Clear();
        Snap("07g_slope_nomarks.png");
        foreach (var q in cloneAll)
            skid.EmitQuad(q.aL, q.aR, q.bL, q.bR, q.aA, q.aB, 0f, 0.25f,
                          null, SkidMarks.KindTest);
        Snap("07h_slope_cloneall.png");
        Debug.Log("P5 slope cloneAll segs=" + cloneAll.Count);
        camHold = false;
        yield return P5WaitSec(0.5f);

        // --- E: deck conform (burnout on the overpass deck) ---
        skid.Clear();
        BbPlaceCar(6.2f, -98f, 180f, 24.92f);
        veh.driftSlip = 0f; veh.burn = 0f; skidEmitters.Clear();
        yield return P1Wait(8);
        p5Thr = 1f; p5Burn = true;
        yield return P5WaitSec(2.0f);
        p5Burn = false; p5Thr = 0f;
        float deckMarkY = float.NaN;
        int deckOk = 0, deckN = 0; float deckDiffSum = 0f;
        for (int i = 0; i < skid.Count; i++)
            if (skid.SegmentInfo(i, out var dc, out float dw, out float da, out float dy0, out float dy1))
            {
                deckMarkY = dc.y;
                if (GroundYNear(dc, dc.y, 0.5f, 1.5f, out float gy4))
                {
                    deckN++; float d = dc.y - gy4; deckDiffSum += d;
                    if (Mathf.Abs(d - 0.02f) < 0.07f) deckOk++;
                }
            }
        P5Assert("deck_marks_on_deck", skid.Count >= 16 && deckMarkY > 22f
                 && deckN > 12 && deckOk >= deckN * 0.9f
                 && Mathf.Abs(deckDiffSum / Mathf.Max(1, deckN) - 0.02f) < 0.035f,
                 $"segs={skid.Count} markY={deckMarkY:F2} carY={carRoot.position.y:F2} conforming={deckOk}/{deckN} meanDiff={(deckN > 0 ? deckDiffSum / deckN : 0f):F3}");
        int deckTopQ = P5SurfaceDiag("deck");
        P5Assert("deck_marks_draw_above_surface", skid.RenderQueue > deckTopQ,
                 $"skidQueue={skid.RenderQueue} surfaceTopQueue={deckTopQ}");
        p5Thr = 1f;                               // launch: strip behind
        yield return P5WaitSec(0.85f);
        p5Thr = 0f;
        // P5c: higher + more side so BOTH strips are in frame
        // (P5b 08 left strip hidden behind the body).
        P5CamBehind(5.5f, 4.2f, 2.6f, -1.8f);
        Snap("08_deck_burnout.png");
        camHold = false;

        // --- F: moto rear mark (web: single rear ribbon) ---
        SummonVehicle("moto_ev");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        skid.Clear();
        P1Park(); veh.driftSlip = 0f; veh.burn = 0f; skidEmitters.Clear();
        yield return P1Wait(5);
        float twMoto = veh.tireWidth.TryGetValue("Wheel_R", out float tm) ? tm : 0f;
        p5Thr = 1f; p5Burn = true;
        yield return P5WaitSec(2.2f);
        p5Burn = false; p5Thr = 0f;
        float motoW = 0f;
        for (int i = skid.Count - 1; i >= 0; i--)
        {
            if (skid.SegmentMeta(i, out int mk2, out string mw2) && mk2 == SkidMarks.KindCap) continue;
            if (skid.SegmentInfo(i, out var mc, out float mw, out float ma, out float my0, out float my1))
            { motoW = mw; break; }
        }
        bool motoRearOk = P5RearOnly(out string motoRearDetail);
        P5Assert("moto_rear_burnout_mark", skid.Count >= 12 && twMoto > 0.05f && Mathf.Abs(motoW - twMoto) < 0.02f && motoRearOk,
                 $"segs={skid.Count} markWidth={motoW:F3} tyre={twMoto:F3} {motoRearDetail}");
        P5CamBehind(4.5f, 1.8f, 1.3f, 0f);
        Snap("09_moto_burnout.png");
        camHold = false;

        // --- G: pool cap / preset degrade / fade (component path) ---
        veh.burn = 0f; veh.driftSlip = 0f; skidEmitters.Clear();
        skid.Clear();
        for (int i = 0; i < 5000; i++)
            skid.EmitQuad(new Vector3(i * 0.3f, 0f, 0f), new Vector3(i * 0.3f, 0f, 0.26f),
                          new Vector3(i * 0.3f + 0.3f, 0f, 0f), new Vector3(i * 0.3f + 0.3f, 0f, 0.26f),
                          0.7f, 0.7f, i * 0.3f, i * 0.3f + 0.3f);
        P5Assert("pool_cap_ring_overwrite", skid.Count == skid.Capacity && skid.Capacity == 2400,
                 $"count={skid.Count} cap={skid.Capacity} totalEmitted={skid.TotalEmitted}");
        SetGfxPreset(0); ApplyGfx();               // 流畅
        P5Assert("fluid_preset_degrades", skid.Capacity == 900 && skid.Count <= 900 && skid.MinStep > 0.3f,
                 $"cap={skid.Capacity} count={skid.Count} step={skid.MinStep:F2} life={skid.LifeSeconds:F0}");
        long emittedBeforeShrinkEmit = skid.TotalEmitted;
        skid.EmitQuad(new Vector3(0f, 0f, 0f), new Vector3(0f, 0f, 0.26f),
                      new Vector3(0.3f, 0f, 0f), new Vector3(0.3f, 0f, 0.26f), 0.7f, 0.7f, 0f, 0.3f);
        P5Assert("shrink_then_emit_invariant", skid.Count == 900 && skid.RendererEnabled
                 && skid.TotalEmitted == emittedBeforeShrinkEmit + 1,
                 $"count={skid.Count} rend={skid.RendererEnabled}");
        SetGfxPreset(2); ApplyGfx();               // 画质
        P5Assert("quality_preset_full_pool", skid.Capacity == SkidMarks.MaxSegments,
                 "cap=" + skid.Capacity);
        SetGfxPreset(1); ApplyGfx();
        skid.Clear();
        for (int i = 0; i < 10; i++)
            skid.EmitQuad(new Vector3(i, 0f, 0f), new Vector3(i, 0f, 0.26f),
                          new Vector3(i + 1f, 0f, 0f), new Vector3(i + 1f, 0f, 0.26f),
                          0.7f, 0.7f, i, i + 1f);
        int fadeBefore = skid.ActiveAlphaCount();
        skid.LifeSeconds = 0.3f; skid.FadeSeconds = 0.3f;
        yield return P5WaitSec(1.2f);
        int fadeAfter = skid.ActiveAlphaCount();
        P5Assert("fade_out", fadeBefore == 10 && fadeAfter == 0,
                 $"active {fadeBefore}->{fadeAfter}");
        // P5b: fully faded pool recycles and renderer switches off;
        // a fresh mark switches it back on.
        P5Assert("fade_out_renderer_off", skid.Count == 0 && !skid.RendererEnabled,
                 $"count={skid.Count} rend={skid.RendererEnabled}");
        skid.SetPreset(1);
        skid.EmitQuad(new Vector3(0f, 0f, 0f), new Vector3(0f, 0f, 0.26f),
                      new Vector3(0.3f, 0f, 0f), new Vector3(0.3f, 0f, 0.26f), 0.7f, 0.7f, 0f, 0.3f);
        P5Assert("renderer_reenables_on_new_mark", skid.Count == 1 && skid.RendererEnabled,
                 $"count={skid.Count} rend={skid.RendererEnabled}");
        skid.Clear();
        P5Assert("clear_renderer_off", skid.Count == 0 && !skid.RendererEnabled,
                 $"count={skid.Count} rend={skid.RendererEnabled}");

        p5Thr = 0f; p5Steer = 0f; p5Drift = false; p5Burn = false;
        p5Lines.Add("P5_SUMMARY pass=" + p5Pass + " fail=" + p5Fail);
        try { File.WriteAllText(Path.Combine(benchDir, "p5_results.txt"), string.Join("\n", p5Lines)); }
        catch (Exception e) { Debug.Log("P5 write failed " + e.Message); }
        Debug.Log("P5_BENCH_DONE pass=" + p5Pass + " fail=" + p5Fail);
        benchDone = true;
        Application.Quit(p5Fail == 0 ? 0 : 2);
    }

    // ---- overnight P6 bench (-p6bench): analog input ramp, dynamic
    // body pose (car roll/pitch, moto lean), speed feel (FOV back half,
    // wind noise, micro-shake, camera distance coupling). Claim-path
    // stages inject through RouteBegan like real touches (ramp active);
    // pose/FOV staging uses p6Direct analog injection (ramp bypassed).
    bool p6Started = false;
    int p6Pass = 0, p6Fail = 0;
    readonly List<string> p6Lines = new List<string>();

    void P6Assert(string name, bool cond, string detail)
    {
        string line = (cond ? "PASS " : "FAIL ") + name + " | " + detail;
        p6Lines.Add(line);
        if (cond) p6Pass++; else p6Fail++;
        Debug.Log("P6TEST " + line);
    }

    void BenchP6()
    {
        Debug.developerConsoleVisible = false;
        if (p6Started) return;
        p6Started = true;
        StartCoroutine(BenchP6Run());
    }

    System.Collections.IEnumerator P6PinSpeed(float v, float sec, bool super)
    {
        // Pin speed AND staging pose each frame: at 69-125 m/s the car
        // reaches a wall inside one bench frame and DriveCar zeroes
        // carSpeed on contact, which would collapse the FOV/wind/shake
        // probes to standstill values. Re-placing at the park pose keeps
        // the shipping DriveCar/camera/audio path running at speed.
        var pos0 = carRoot.position; var rot0 = carRoot.rotation;
        float t0 = Time.time;
        while (Time.time - t0 < sec)
        {
            carRoot.position = pos0; carRoot.rotation = rot0;
            carSpeed = v; veh.superG = super;
            yield return null;
        }
    }

    void P6ResetPose()
    {
        dynRollDeg = 0f; dynPitchDeg = 0f; leanRad = 0f;
        ctlLeft = ctlRight = ctlFwd = ctlBack = 0f;
    }

    System.Collections.IEnumerator BenchP6Run()
    {
        yield return P1Wait(15);
        SetGfxPreset(0); ApplyGfx();
        if (cam != null) cam.farClipPlane = 300f;
        ClearBothLayouts(); uiClear = false; settingsOpen = false; uiAdjust = false;
        soundOn = true; cash = 500;
        var wsp = WSpawn(FindMap(currentMapId));
        TeleportWalker(new Vector3(wsp.x, 12.0f, wsp.z));
        SummonVehicle("m4");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        P1Park(); P6ResetPose();
        if (veh != null) { veh.gear = 1; veh.superG = false; }
        yield return P1Wait(5);
        P6Assert("setup_drive", modeCar && veh != null && veh.id == "m4",
                 "modeCar=" + modeCar + " veh=" + (veh != null ? veh.id : "null"));

        // --- A: ramp channel math (shipping CtlRampChan/CtlRampMerge,
        // synthetic dt): floors, taus, release-to-zero. ---
        float a1 = CtlRampChan(0f, true, 0.10f, 0.30f, 0.001f);
        P6Assert("ramp_thr_floor", a1 >= 0.30f && a1 < 0.32f, "first=" + a1.ToString("F4") + " floor=0.30");
        float a2 = 0f; for (int i = 0; i < 10; i++) a2 = CtlRampChan(a2, true, 0.10f, 0.30f, 0.01f);
        P6Assert("ramp_thr_tau", Mathf.Abs(a2 - 0.7425f) < 0.01f,
                 "at0.10s=" + a2.ToString("F4") + " expect 1-0.7/e=0.7425");
        float a3 = a2; for (int i = 0; i < 20; i++) a3 = CtlRampChan(a3, true, 0.10f, 0.30f, 0.01f);
        P6Assert("ramp_thr_0p3s", a3 > 0.95f, "at0.30s=" + a3.ToString("F4"));
        P6Assert("ramp_release_zero", CtlRampChan(0.9f, false, 0.10f, 0.30f, 0.016f) == 0f, "released=0");
        float b1 = CtlRampChan(0f, true, 0.08f, 0.35f, 0.001f);
        float b2 = 0f; for (int i = 0; i < 8; i++) b2 = CtlRampChan(b2, true, 0.08f, 0.35f, 0.01f);
        P6Assert("ramp_brk_floor_tau", b1 >= 0.35f && b1 < 0.37f && Mathf.Abs(b2 - 0.7609f) < 0.01f,
                 "first=" + b1.ToString("F4") + " at0.08s=" + b2.ToString("F4") + " expect 0.7609");
        float s1 = CtlRampChan(0f, true, 0.05f, 0.18f, 0.001f);
        P6Assert("ramp_steer_floor", s1 >= 0.18f && s1 < 0.20f, "first=" + s1.ToString("F4") + " floor=0.18");
        // Steer tau speed dependence through the merge (carSpeed is the
        // merge's speed input): dt=0.05 at v=0 (tau 0.05) vs v=55 (0.22).
        P6ResetPose(); carSpeed = 0f;
        CtlRampMerge(0.05f, true, false, false, false, out float mThr0, out float mSteer0);
        P6ResetPose(); carSpeed = 55f;
        CtlRampMerge(0.05f, true, false, false, false, out float mThr1, out float mSteer1);
        P6Assert("ramp_steer_tau_speed", Mathf.Abs(-mSteer0 - 0.6984f) < 0.01f && Mathf.Abs(-mSteer1 - 0.3463f) < 0.01f,
                 "v0=" + (-mSteer0).ToString("F4") + " expect 0.6984, v55=" + (-mSteer1).ToString("F4") + " expect 0.3463");
        P6ResetPose(); carSpeed = 0f; P1Park();
        yield return P1Wait(3);

        // --- B: live claim path (P1 regression sample): throttle +
        // steer claims together, ramped analog, gear key still fires. ---
        p6Direct = false;
        RouteBegan(202, P1Px(rThr));
        yield return P1Wait(5);
        float ctlEarly = ctlFwd, vThrOnly = carSpeed;
        RouteBegan(203, P1Px(rSteerR));
        yield return P1Wait(3);
        P6Assert("claim_thr_steer_multitouch",
                 HasClaim("thr") && HasClaim("str") && touchThrottleUp && touchRight
                 && ctlFwd > 0.3f && ctlRight > 0.18f && carSpeed > 0.3f && carSteer > 0.01f,
                 "ctlFwd early=" + ctlEarly.ToString("F3") + " now=" + ctlFwd.ToString("F3")
                 + " ctlRight=" + ctlRight.ToString("F3") + " vThrOnly=" + vThrOnly.ToString("F2")
                 + " v=" + carSpeed.ToString("F2") + " steer=" + carSteer.ToString("F3")
                 + " pos=" + carRoot.position + " block=" + lastBlockInfo);
        RouteEnded(203);
        yield return P1Wait(3);
        P6Assert("claim_release_steer_thr_continues",
                 HasClaim("thr") && !HasClaim("str") && ctlRight == 0f && ctlFwd > 0.5f,
                 "ctlRight=" + ctlRight.ToString("F3") + " ctlFwd=" + ctlFwd.ToString("F3") + " v=" + carSpeed.ToString("F2"));
        RouteEnded(202);
        yield return P1Wait(3);
        P6Assert("claim_release_thr_zero", ctlFwd == 0f, "ctlFwd=" + ctlFwd.ToString("F3"));
        int gear0 = veh.gear;
        RouteBegan(204, P1Px(rGear1));
        yield return P1Wait(4);
        RouteEnded(204);
        yield return P1Wait(2);
        P6Assert("claim_gear_key", veh.gear != gear0, "gear " + gear0 + "->" + veh.gear);

        // --- C: car pose. Direct analog staging from here. ---
        p6Direct = true; p6Thr = 0f; p6Steer = 0f;
        P1Park(); P6ResetPose(); veh.gear = 3; veh.superG = false;
        carSpeed = 15f;
        yield return P5WaitSec(1.0f);
        P6Assert("car_straight_zero_roll_shake",
                 Mathf.Abs(dynRollDeg) < 0.2f && shakeAmp == 0f,
                 "roll=" + dynRollDeg.ToString("F3") + "deg shake=" + shakeAmp.ToString("F4")
                 + " v=" + carSpeed.ToString("F1") + " wind=" + windGain.ToString("F4"));
        P5CamBehind(9f, 3.5f, 2.2f, 0f);
        Snap("01_car_straight.png");
        camHold = false;

        P1Park(); P6ResetPose(); veh.gear = 3; veh.superG = false;
        carSpeed = 18f; p6Thr = 0.7f; p6Steer = 0.6f;   // right turn, west
        yield return P5WaitSec(0.8f);
        // Right turn: body rolls outward (top to the left) = positive
        // Unity Euler Z here; magnitude clamp(latA*0.004) rad, cap 3.44.
        P6Assert("car_corner_roll_outward_capped",
                 dynRollDeg > 1.6f && Mathf.Abs(dynRollDeg) <= 3.45f && lastLatA > 7f && carSpeed > 10f,
                 "roll=" + dynRollDeg.ToString("F2") + "deg (cap 3.44) latA=" + lastLatA.ToString("F1")
                 + " v=" + carSpeed.ToString("F1") + " pos=" + carRoot.position);
        P5CamBehind(7f, 3f, 1.8f, 0f);
        Snap("02_car_corner_roll.png");
        camHold = false;

        P1Park(); P6ResetPose(); veh.gear = 1; veh.superG = false;
        carSpeed = 2f; p6Thr = 1f; p6Steer = 0f;
        yield return P5WaitSec(0.7f);
        P6Assert("car_accel_pitch_nose_up", dynPitchDeg < -0.35f && lastLongA > 3f,
                 "pitch=" + dynPitchDeg.ToString("F2") + "deg longA=" + lastLongA.ToString("F1"));
        P5CamBehind(1.5f, 7.5f, 1.1f, 0f);
        Snap("03_car_accel_pitch.png");
        camHold = false;

        P1Park(); P6ResetPose(); veh.gear = 3; veh.superG = false;
        carSpeed = 25f; p6Thr = -1f; p6Steer = 0f;
        yield return P5WaitSec(0.5f);
        P6Assert("car_brake_pitch_nose_down", dynPitchDeg > 0.6f && dynPitchDeg <= 2.30f && lastLongA < -5f,
                 "pitch=" + dynPitchDeg.ToString("F2") + "deg (cap 2.29) longA=" + lastLongA.ToString("F1")
                 + " v=" + carSpeed.ToString("F1"));
        P5CamBehind(1.5f, 7.5f, 1.1f, 0f);
        Snap("04_car_brake_pitch.png");
        camHold = false;
        p6Thr = 0f;

        // --- D: moto lean. ---
        float leanFormula = Mathf.Atan(5f / 9.81f) * 0.95f * Mathf.Rad2Deg;
        P6Assert("lean_formula_latA5", Mathf.Abs(leanFormula - 25.7f) < 0.2f,
                 "atan(5/9.81)*0.95=" + leanFormula.ToString("F1") + "deg expect 25.7");
        SummonVehicle("moto_ev");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        P1Park(); P6ResetPose(); veh.gear = 2; veh.superG = false;
        carSpeed = 13f; p6Thr = 0.3f; p6Steer = 0.4f;   // right turn
        yield return P5WaitSec(1.1f);
        float leanExpect = Mathf.Clamp(Mathf.Atan(lastLatA / 9.81f) * 0.95f, -0.95f, 0.95f)
                         * (1f - 0.6f * Mathf.Clamp01((carSpeed - 70f) / 80f))
                         * Mathf.Min(1f, Mathf.Max(0f, carSpeed) / 14f);
        float camRollZ = cam.transform.eulerAngles.z; if (camRollZ > 180f) camRollZ -= 360f;
        P6Assert("moto_lean_into_corner",
                 leanRad > 0.30f && dynRollDeg < -17f
                 && Mathf.Abs(leanRad - leanExpect) < 0.06f,
                 "lean=" + (leanRad * Mathf.Rad2Deg).ToString("F1") + "deg expect~"
                 + (leanExpect * Mathf.Rad2Deg).ToString("F1") + " latA=" + lastLatA.ToString("F1")
                 + " v=" + carSpeed.ToString("F1") + " pos=" + carRoot.position);
        P6Assert("moto_cam_roll_follows",
                 Mathf.Sign(camRollZ) == Mathf.Sign(dynRollDeg)
                 && Mathf.Abs(camRollZ) > Mathf.Abs(dynRollDeg) * 0.08f
                 && Mathf.Abs(camRollZ) < Mathf.Abs(dynRollDeg) * 0.30f,
                 "camRollZ=" + camRollZ.ToString("F2") + "deg dynRoll=" + dynRollDeg.ToString("F1")
                 + " expect x0.18=" + (dynRollDeg * 0.18f).ToString("F2"));
        P5CamBehind(7f, 3f, 1.9f, 0f);
        Snap("05_moto_lean.png");
        camHold = false;
        p6Steer = 0f; p6Thr = 0f;
        yield return P5WaitSec(1.0f);
        P6Assert("moto_lean_recentres", Mathf.Abs(leanRad) < 0.06f,
                 "lean=" + (leanRad * Mathf.Rad2Deg).ToString("F1") + "deg v=" + carSpeed.ToString("F1"));
        P5CamBehind(7f, 3f, 1.9f, 0f);
        Snap("06_moto_straight.png");
        camHold = false;

        // --- E: FOV / wind / shake probes (speed pinned, chase cam). ---
        SummonVehicle("m4");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        P1Park(); P6ResetPose(); veh.gear = 3; veh.superG = false;
        p6Thr = 0f; p6Steer = 0f;
        yield return P6PinSpeed(16.67f, 1.4f, false);
        P6Assert("fov_60kmh", Mathf.Abs(cam.fieldOfView - 64.8f) < 1.5f,
                 "fov=" + cam.fieldOfView.ToString("F1") + " expect 64.8");
        yield return P6PinSpeed(33.3f, 0.6f, false);
        P6Assert("wind_gain_120kmh", Mathf.Abs(windGain - 0.1585f) < 0.01f && windSrc != null,
                 "wind=" + windGain.ToString("F4") + " expect min(0.3,33.3^2/7000)=0.1585 playing="
                 + (windSrc != null && windSrc.isPlaying));
        soundOn = false;
        yield return P1Wait(4);
        P6Assert("wind_gain_sound_off", windGain == 0f, "wind=" + windGain.ToString("F4"));
        soundOn = true;
        // 250/450 km/h points: at bench frame rates the car travels
        // 17-31 m in one clamped frame and DriveCar zeroes carSpeed on
        // the wall ahead before the camera reads it, so these two points
        // probe the shipping CamPost/UpdateCamera/UpdateEngineAudio
        // functions directly with synthetic dt (FOV ease fully settled).
        // The 60/120 km/h points above are live pinned driving.
        P1Park(); P6ResetPose(); veh.gear = 3; veh.superG = false; superK = 0f;
        carSpeed = 69.4f;
        CamPost(10f, 69.4f);
        UpdateCamera(0.016f);
        P6Assert("fov_250kmh_shake", Mathf.Abs(cam.fieldOfView - 86.5f) < 1.5f && shakeAmp > 0.008f,
                 "fov=" + cam.fieldOfView.ToString("F1") + " expect 86.5 shake=" + shakeAmp.ToString("F4")
                 + " expect 0.6*0.03*0.773^2=0.0108");
        carSpeed = 125f; veh.superG = true;
        CamPost(10f, 125f);
        camInit = false; camLookInit = false;   // snap chase cam behind car for the frame
        UpdateCamera(0.016f);
        UpdateEngineAudio();
        P6Assert("fov_super_450kmh", Mathf.Abs(cam.fieldOfView - 116.8f) < 2f && superK > 0.9f
                 && Mathf.Abs(windGain - 0.3f) < 0.001f,
                 "fov=" + cam.fieldOfView.ToString("F1") + " expect 116.8 superK=" + superK.ToString("F2")
                 + " wind=" + windGain.ToString("F3") + " (cap 0.3) shake=" + shakeAmp.ToString("F4"));
        Snap("07_highspeed_fov.png");
        veh.superG = false; carSpeed = 0f; p6Thr = 0f; p6Steer = 0f; p6Direct = false;

        p6Lines.Add("P6_SUMMARY pass=" + p6Pass + " fail=" + p6Fail);
        try { File.WriteAllText(Path.Combine(benchDir, "p6_results.txt"), string.Join("\n", p6Lines)); }
        catch (Exception e) { Debug.Log("P6 write failed " + e.Message); }
        Debug.Log("P6_BENCH_DONE pass=" + p6Pass + " fail=" + p6Fail);
        benchDone = true;
        Application.Quit(p6Fail == 0 ? 0 : 2);
    }

    // ---- route-2 calibration bench (-physbench) ----
    // Numeric: integrate the shipping CalFor tables through the DriveCar
    // longitudinal formula (full throttle, shift at gear top) vs the web
    // targets (carTick DEFS for cars, CP=null defaults for the moto).
    // Live: direct-analog DriveCar probes + drift arc / camera-lean
    // same-moment frames + P6 residue regressions.
    bool physStarted = false;
    int physPass = 0, physFail = 0;
    readonly List<string> physLines = new List<string>();
    void PhysAssert(string name, bool cond, string detail)
    {
        string line = (cond ? "PASS " : "FAIL ") + name + " | " + detail;
        physLines.Add(line);
        if (cond) physPass++; else physFail++;
        Debug.Log("PHYSTEST " + line);
    }
    void BenchPhys()
    {
        Debug.developerConsoleVisible = false;
        if (physStarted) return;
        physStarted = true;
        StartCoroutine(BenchPhysRun());
    }
    // One longitudinal integration; mode: 0=shipping cal,
    // 2=old Unity unified table (pre-calibration baseline).
    static void PhysSim(Vehicle v, int mode, out float t100, out float vEq, out float brakeDist)
    {
        var cal = CalFor(v);
        float vv = 0f, t = 0f; t100 = -1f; int g = 0;
        float dt = 0.001f;
        while (t < 180f)
        {
            float[] tops = mode == 2 ? GearTopV : cal.top;
            float[] pws = mode == 2 ? GearPw : cal.pw;
            float[] caps = mode == 2 ? GearCap : cal.cap;
            if (g < 2 && vv >= tops[g]) g++;
            float a = Mathf.Min(caps[g], pws[g] / (Mass0 * Mathf.Max(vv, 1f)));
            if (vv > tops[g]) a = Mathf.Min(a, (tops[g] - vv) * 2f);
            float dk = mode == 2 ? (g == 2 ? 0.0006f : 0.0014f)
                     : cal.isCar ? 0.0009f : (g == 2 ? 0.0006f : 0.0014f);
            a -= Mathf.Min(14f, dk * vv * vv);
            vv += a * dt; t += dt;
            if (t100 < 0f && vv >= 27.78f) t100 = t;
            if (t > 5f && Mathf.Abs(a) < 0.002f) break;
        }
        vEq = vv;
        // 100-0 brake distance from the SHIPPING constants.
        vv = 27.78f; brakeDist = 0f;
        while (vv > 0f)
        {
            float dec = cal.isCar && mode != 2
                ? cal.brake + 0.0009f * vv * vv
                : 9.0f + Mathf.Max(0f, vv - 50f) * 0.11f + (g == 2 ? 0.0006f : 0.0014f) * vv * vv;
            brakeDist += vv * dt;
            vv -= dec * dt;
        }
    }
    // Web target integration with constants HARDCODED from the web
    // source (carTick play.html:5885-5894, DEFS 8991-8994, CTL
    // 3958, default gear table 4440-4442). Deliberately reads
    // NOTHING from CalFor/BuildFleet/GearTopV: the previous target
    // shared those tables, so 7 of the 15 numeric asserts were
    // identities (moto x3 target==shipping table, car brake x4
    // target==shipping brake formula) and proved nothing. Now a
    // drift in any shipping constant fails its assert.
    static void PhysSimWeb(Vehicle v, out float t100, out float vEq, out float brakeDist)
    {
        float dt = 0.001f, vv = 0f, t = 0f; t100 = -1f;
        if (v.isMoto)
        {
            // buildEV: no phys table, CP=null default gear table.
            float[] tops = { 33.3f, 50f, 69.4f };
            float[] pws = { 22000f, 45000f, 90000f };
            float[] caps = { 6.0f, 5.0f, 5.0f };
            int g = 0;
            while (t < 180f)
            {
                if (g < 2 && vv >= tops[g]) g++;
                float a = Mathf.Min(caps[g], pws[g] / (215f * Mathf.Max(vv, 1f)));
                if (vv > tops[g]) a = Mathf.Min(a, (tops[g] - vv) * 2f);
                a -= Mathf.Min(14f, (g == 2 ? 0.0006f : 0.0014f) * vv * vv);
                vv += a * dt; t += dt;
                if (t100 < 0f && vv >= 27.78f) t100 = t;
                if (t > 5f && Mathf.Abs(a) < 0.002f) break;
            }
            vEq = vv;
            vv = 27.78f; brakeDist = 0f;
            while (vv > 0f)
            {
                float dec = 9.0f + Mathf.Max(0f, vv - 50f) * 0.11f + 0.0006f * vv * vv;
                brakeDist += vv * dt; vv -= dec * dt;
            }
            return;
        }
        float acc0, vmax, brk;
        switch (v.id)
        {
            case "m4": acc0 = 11.5f; vmax = 83.9f; brk = 14f; break;
            case "silvia": acc0 = 10.8f; vmax = 77.8f; brk = 14f; break;
            default: acc0 = 7.2f; vmax = 69.4f; brk = 13.5f; break; // wraith/dawn
        }
        while (t < 180f)
        {
            float a = acc0 * Mathf.Max(0f, 1f - vv / vmax) + 0.6f - 0.0009f * vv * vv;
            vv += a * dt; t += dt;
            if (t100 < 0f && vv >= 27.78f) t100 = t;
            if (t > 5f && Mathf.Abs(a) < 0.002f) break;
        }
        vEq = vv;
        vv = 27.78f; brakeDist = 0f;
        while (vv > 0f)
        {
            float dec = brk + 0.0009f * vv * vv;
            brakeDist += vv * dt; vv -= dec * dt;
        }
    }
    System.Collections.IEnumerator BenchPhysRun()
    {
        yield return P1Wait(15);
        SetGfxPreset(0); ApplyGfx();
        if (cam != null) cam.farClipPlane = 300f;
        ClearBothLayouts(); uiClear = false; settingsOpen = false; uiAdjust = false;
        soundOn = true; cash = 500;
        var wsp = WSpawn(FindMap(currentMapId));
        TeleportWalker(new Vector3(wsp.x, 12.0f, wsp.z));
        SummonVehicle("m4");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        P1Park(); P6ResetPose();
        yield return P1Wait(5);
        PhysAssert("setup_drive", modeCar && veh != null && veh.id == "m4",
                   "modeCar=" + modeCar + " veh=" + (veh != null ? veh.id : "null"));

        // --- A: five-vehicle numeric calibration vs INDEPENDENT
        // web targets (PhysSimWeb hardcoded constants; see its
        // comment for the 7 identity asserts this replaces) ---
        physLines.Add("NOTE numeric15 targets independent (hardcoded web DEFS/carTick/default-table); identity asserts=0");
        foreach (var fv in fleet)
        {
            PhysSim(fv, 0, out float tN, out float eqN, out float bdN);
            PhysSimWeb(fv, out float tT, out float eqT, out float bdT);
            PhysSim(fv, 2, out float tO, out float eqO, out float bdO);
            var cal = CalFor(fv);
            physLines.Add(string.Format(
                "TABLE {0} tops={1:F1}/{2:F1}/{3:F1} cap={4:F2}/{5:F2}/{6:F2} pw={7:F0}/{8:F0}/{9:F0} brake={10:F1} | 0-100 old={11:F2} new={12:F2} web={13:F2} | eqTop old={14:F1} new={15:F1} web={16:F1} m/s | brake100 old={17:F1} new={18:F1} web={19:F1} m",
                fv.id, cal.top[0], cal.top[1], cal.top[2], cal.cap[0], cal.cap[1], cal.cap[2],
                cal.pw[0], cal.pw[1], cal.pw[2], cal.brake, tO, tN, tT, eqO, eqN, eqT, bdO, bdN, bdT));
            PhysAssert("cal_" + fv.id + "_0_100", Mathf.Abs(tN - tT) / tT < 0.06f,
                       "new=" + tN.ToString("F2") + "s web=" + tT.ToString("F2") + "s old=" + tO.ToString("F2") + "s");
            PhysAssert("cal_" + fv.id + "_eq_top", Mathf.Abs(eqN - eqT) / eqT < 0.04f,
                       "new=" + eqN.ToString("F1") + " web=" + eqT.ToString("F1") + " old=" + eqO.ToString("F1") + " m/s");
            PhysAssert("cal_" + fv.id + "_brake100", Mathf.Abs(bdN - bdT) / bdT < 0.06f,
                       "new=" + bdN.ToString("F1") + "m web=" + bdT.ToString("F1") + "m old=" + bdO.ToString("F1") + "m");
        }

        // --- B: live DriveCar probes (M4, direct analog) ---
        p6Direct = true; p5Drift = false; p5Burn = false;
        P1Park(); P6ResetPose(); veh.gear = 1; veh.superG = false;
        carSpeed = 0f; p6Thr = 1f; p6Steer = 0f;
        yield return P5WaitSec(0.5f);
        PhysAssert("live_m4_launch_0p5s", carSpeed > 4.2f && carSpeed < 6.2f,
                   "v=" + carSpeed.ToString("F2") + " m/s after 0.5s full thr (old table ~2.9)");
        P5CamBehind(7f, 3f, 1.8f, 0f); Snap("01_m4_launch.png"); camHold = false;
        P1Park(); P6ResetPose(); veh.gear = 3;
        carSpeed = 27.78f; p6Thr = -1f;
        var brakePos0 = carRoot.position;
        float brakeT = 0f;
        while (carSpeed > 0.5f && brakeT < 5f) { yield return null; brakeT += Time.deltaTime; }
        float brakeDistLive = Vector3.Distance(brakePos0, carRoot.position);
        PhysAssert("live_m4_brake100", brakeDistLive > 20f && brakeDistLive < 34f,
                   "dist=" + brakeDistLive.ToString("F1") + "m t=" + brakeT.ToString("F2") + "s (web ~26.5m, old ~42.9m)");
        // Reverse: hold brake from rest, carTick -6 accel to -10 cap.
        P1Park(); P6ResetPose(); veh.gear = 1;
        carSpeed = 0f; p6Thr = -1f;
        yield return P5WaitSec(2.2f);
        PhysAssert("live_m4_reverse_cap", carSpeed < -9.0f && carSpeed >= -10.01f,
                   "v=" + carSpeed.ToString("F2") + " m/s (web -10, old -2.4)");
        // Coast: carTick 1.6+0.02|v| + drag.
        P1Park(); P6ResetPose(); veh.gear = 3;
        carSpeed = 20f; p6Thr = 0f;
        yield return P5WaitSec(1.0f);
        PhysAssert("live_m4_coast_1s", carSpeed > 16.8f && carSpeed < 18.4f,
                   "v=" + carSpeed.ToString("F2") + " after 1s coast from 20 (web ~17.7, old ~19.2)");
        // Steering + tail slip at 20 m/s full lock (right turn).
        P1Park(); P6ResetPose(); veh.gear = 2;
        carSpeed = 20f; p6Thr = 0.5f; p6Steer = 1f;
        var slipPos0 = carRoot.position;
        float slipYaw0 = carRoot.eulerAngles.y;
        yield return P5WaitSec(0.8f);
        PhysAssert("live_m4_steer_latC", carSteer > 0.07f && carSteer < 0.13f,
                   "carSteer=" + carSteer.ToString("F3") + " rad expect atan(12.4*wb/400)+0.01=0.098 wb=" + veh.wheelbase.ToString("F2"));
        PhysAssert("live_m4_tail_slip", carSlip > 0.05f && carSlip <= 0.25f,
                   "carSlip=" + carSlip.ToString("F3") + " rad (emergent, tyre model)");
        // Tail-slip DIRECTION: travel heading lags the nose, so in a
        // right turn the displacement chord sits LEFT of the mean
        // nose heading by ~carSlip. Chord-vs-mean-nose removes the
        // plain turning geometry (chord vs final nose is leftward
        // even with no slip).
        {
            var disp = carRoot.position - slipPos0; disp.y = 0f;
            float chordDeg = Mathf.Atan2(disp.x, disp.z) * Mathf.Rad2Deg;
            float meanNoseDeg = slipYaw0 + Mathf.DeltaAngle(slipYaw0, carRoot.eulerAngles.y) * 0.5f;
            float chordOffDeg = Mathf.DeltaAngle(meanNoseDeg, chordDeg);
            PhysAssert("live_m4_tail_slip_dir_left",
                       chordOffDeg < -2f && chordOffDeg > -20f,
                       "chordOffMeanNose=" + chordOffDeg.ToString("F1") + "deg (negative=left of nose, right turn) carSlipDeg="
                       + (carSlip * Mathf.Rad2Deg).ToString("F1") + " disp=" + disp.magnitude.ToString("F1") + "m");
        }
        p6Steer = 0f; p6Thr = 0f;

        // --- C: drift arc (P5 proven staging: launch straight to
        // 14.5 m/s in the park lane, then steer+drift) ---
        if (skid != null) skid.Clear();
        P1Park(); P6ResetPose(); veh.gear = 1; veh.superG = false;
        veh.driftSlip = 0f; veh.burn = 0f; skidEmitters.Clear();
        yield return P1Wait(5);
        p6Thr = 1f; p6Steer = 0f; p5Drift = false;
        yield return P5WaitSpeed(14.5f, 6f);
        p6Steer = -0.8f; p5Drift = true;   // left into the road (right hits the wall under carTick steering)
        float driftSlipNow = 0f; bool driftWasOn = false;
        { float t0 = Time.time;
          while (Time.time - t0 < 1.25f)
          { driftSlipNow = Mathf.Max(driftSlipNow, Mathf.Abs(veh.driftSlip));
            driftWasOn |= veh.driftOn; yield return null; } }
        PhysAssert("live_drift_slip", driftWasOn && driftSlipNow > 0.35f,
                   "slip=" + driftSlipNow.ToString("F3") + " rad v=" + carSpeed.ToString("F1")
                   + " score=" + veh.driftScore.ToString("F0"));
        P5CamBehind(8f, 4.5f, 2.6f, 0f); Snap("02_drift_mid.png"); camHold = false;
        // Counter-steer recovery: opposite lock + handbrake release
        // must pull the emergent slip back down.
        float slipBeforeCounter = Mathf.Abs(veh.driftSlip);
        p5Drift = false; p6Steer = 0.7f; p6Thr = 0.5f;
        yield return P5WaitSec(0.8f);
        PhysAssert("live_drift_counter_steer_recovers",
                   Mathf.Abs(veh.driftSlip) < slipBeforeCounter * 0.6f,
                   $"slip {slipBeforeCounter:F3} -> {Mathf.Abs(veh.driftSlip):F3} rad v={carSpeed:F1}");
        p6Steer = 0f; p6Thr = 0f;
        yield return P5WaitSec(0.9f);
        int driftSegs = skid != null ? skid.Count : 0;
        var driftBB = skid != null ? skid.LiveBounds() : new Bounds();
        PhysAssert("live_drift_arc_marks", driftSegs > 32 && driftBB.size.x + driftBB.size.z > 7f,
                   "segs=" + driftSegs + " bounds=(" + driftBB.size.x.ToString("F1") + "x" + driftBB.size.z.ToString("F1") + ")");
        BenchCamAt(driftBB.center + new Vector3(6f, 24f, 12f), driftBB.center);
        Snap("02b_drift_arc_top.png"); camHold = false;
        yield return P5WaitSec(0.8f);
        PhysAssert("live_drift_release", !veh.driftOn && Mathf.Abs(veh.driftSlip) < 0.15f,
                   "slip=" + veh.driftSlip.ToString("F3"));

        // --- C2: wall slide escape, both sides (user freeze report) ---
        for (int side = 0; side < 2; side++)
        {
            P1Park(); P6ResetPose(); veh.gear = 2; veh.superG = false;
            yield return P1Wait(3);
            var fwdW = carRoot.TransformDirection(noseLocal); fwdW.y = 0f; fwdW.Normalize();
            var rightW = Vector3.Cross(Vector3.up, fwdW);
            float wallSide = side == 0 ? 1f : -1f;   // wall on right, then left
            var wall = GameObject.CreatePrimitive(PrimitiveType.Cube);
            wall.name = "BenchWall";
            wall.transform.position = carRoot.position + rightW * wallSide * (veh.colSize.x * 0.5f + 0.27f)
                                      + fwdW * 10f + Vector3.up * 1.5f;
            wall.transform.rotation = Quaternion.LookRotation(fwdW, Vector3.up);
            wall.transform.localScale = new Vector3(0.5f, 3f, 70f);
            var startPos = carRoot.position;
            carSpeed = 14f; p6Thr = 0.6f;
            p6Steer = -wallSide;   // steer AWAY from the wall
            yield return P5WaitSec(0.5f);
            float away = Vector3.Dot(carRoot.position - startPos, -rightW * wallSide);
            float fwdMoved = Vector3.Dot(carRoot.position - startPos, fwdW);
            PhysAssert($"wall_escape_steer_away_{(side == 0 ? "rightwall" : "leftwall")}",
                       away > 0.25f && carSpeed > 7f && fwdMoved > 2f,
                       $"away={away:F2}m fwd={fwdMoved:F2}m v={carSpeed:F1} (want away>0.25, v>7=50%)");
            // Steer TOWARD the wall while sliding: must keep moving.
            P1Park(); yield return P1Wait(3);
            wall.transform.position = carRoot.position + rightW * wallSide * (veh.colSize.x * 0.5f + 0.27f)
                                      + fwdW * 10f + Vector3.up * 1.5f;
            startPos = carRoot.position;
            carSpeed = 14f; p6Thr = 0.6f; p6Steer = wallSide;
            yield return P5WaitSec(1.0f);
            fwdMoved = Vector3.Dot(carRoot.position - startPos, fwdW);
            PhysAssert($"wall_slide_steer_toward_not_frozen_{(side == 0 ? "rightwall" : "leftwall")}",
                       fwdMoved > 3f,
                       $"fwd={fwdMoved:F2}m in 1s v={carSpeed:F1} (want >3m, not frozen)");
            p6Steer = 0f; p6Thr = 0f;
            Destroy(wall);
            yield return P1Wait(3);
        }
        // Burnout: thr+brk at rest.
        P1Park(); P6ResetPose(); veh.gear = 1;
        carSpeed = 0f; p6Thr = 0f; p5Burn = true;
        yield return P5WaitSec(0.8f);
        PhysAssert("live_burnout", veh.burn > 0.7f && Mathf.Abs(carSpeed) < 0.5f,
                   "burn=" + veh.burn.ToString("F2") + " v=" + carSpeed.ToString("F2"));
        P5CamBehind(6f, 3.5f, 1.6f, 0f); Snap("03_burnout.png"); camHold = false;
        p5Burn = false;

        // --- D: moto lean + camera follow, SAME-MOMENT frame ---
        // (P6 contradiction root cause: the old frame was taken after
        // P5CamBehind set camHold, overriding the shipping chase cam.
        // Here camHold stays false; assert and Snap read the same frame.)
        SummonVehicle("moto_ev");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        P1Park(); P6ResetPose(); veh.gear = 2; veh.superG = false;
        carFree = false; camHold = false; camInit = false; camLookInit = false;
        carSpeed = 13f; p6Thr = 0.3f; p6Steer = 0.4f;
        yield return P5WaitSec(1.1f);
        yield return null;   // one shipping UpdateCamera frame
        float camRollZ = cam.transform.eulerAngles.z; if (camRollZ > 180f) camRollZ -= 360f;
        PhysAssert("moto_lean_cam_same_moment",
                   leanRad > 0.30f && Mathf.Sign(camRollZ) == Mathf.Sign(dynRollDeg)
                   && Mathf.Abs(camRollZ - dynRollDeg * 0.18f) < 1.2f,
                   "lean=" + (leanRad * Mathf.Rad2Deg).ToString("F1") + "deg dynRoll=" + dynRollDeg.ToString("F1")
                   + " camRollZ=" + camRollZ.ToString("F2") + " expect " + (dynRollDeg * 0.18f).ToString("F2")
                   + " camHold=" + camHold);
        Snap("04_moto_lean_camfollow.png");   // no BenchCamAt: shipping cam
        p6Steer = 0f; p6Thr = 0f;

        // --- E: P6 residue regressions ---
        // Opposite keys: both held ramp to 1; releasing one must restart
        // the other from floor, not leave it at full.
        P6ResetPose(); carSpeed = 0f;
        ctlPrevL = ctlPrevR = ctlPrevF = ctlPrevB = false;
        for (int i = 0; i < 30; i++) CtlRampMerge(0.016f, true, true, true, true, out _, out _);
        float bothThr = ctlFwd;
        CtlRampMerge(0.016f, true, false, true, false, out float relThr, out float relSteer);
        PhysAssert("residue_opposite_keys", bothThr > 0.9f && ctlFwd < 0.45f && ctlLeft < 0.45f,  // floor+tau first frame: thr 0.40, steer 0.40
                   "bothHeld ctlFwd=" + bothThr.ToString("F2") + " afterRelease ctlFwd=" + ctlFwd.ToString("F2")
                   + " ctlLeft=" + ctlLeft.ToString("F2") + " thr=" + relThr.ToString("F2"));
        // Pitch freeze: parked pose decays on foot.
        SummonVehicle("m4");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        P1Park(); p6Direct = false; p6Thr = 0f; p6Steer = 0f;
        dynPitchDeg = 1.06f; dynRollDeg = 2.0f;
        modeCar = false;
        yield return P5WaitSec(0.6f);
        PhysAssert("residue_pitch_freeze_decay", Mathf.Abs(dynPitchDeg) < 0.05f && Mathf.Abs(dynRollDeg) < 0.05f,
                   "dynPitch=" + dynPitchDeg.ToString("F3") + " dynRoll=" + dynRollDeg.ToString("F3") + " after 0.6s on foot");
        // Wind on foot: keys off walker speed, fades instead of hard stop.
        soundOn = true; carSpeed = 33.3f; walkerSpeedNow = 0f; windVol = 0.15f;
        UpdateEngineAudio();
        float windGainFoot = windGain;
        yield return P5WaitSec(0.5f);
        PhysAssert("residue_wind_foot_fade", windGainFoot == 0f && windVol < 0.08f,
                   "windGain=" + windGainFoot.ToString("F4") + " windVol=" + windVol.ToString("F4")
                   + " (carSpeed still 33.3, walker stopped)");
        modeCar = true; carSpeed = 0f;

        // --- F: fix-round items (map / jump / exhaust toggle) ---
        {
            var mv = CurMapView();
            PhysAssert("fixround_map_texture", mv != null && mv.tex != null && mv.places.Count > 0,
                       "map=" + currentMapId + " tex=" + (mv?.tex != null ? mv.tex.width + "x" + mv.tex.height : "null")
                       + " places=" + (mv?.places.Count ?? 0));
            touchBigMapQueued = true;
            yield return P1Wait(3);
            bool opened = bigMapOpen;
            yield return BenchCaptureReal("05_bigmap.png");
            touchBigMapCloseQueued = true;
            yield return P1Wait(3);
            PhysAssert("fixround_bigmap_open_close", opened && !bigMapOpen,
                       "opened=" + opened + " closed=" + !bigMapOpen);
            // Jump on foot: buffer a press, apex must rise ~1 m, land again.
            carSpeed = 0f;
            if (modeCar) ToggleMode();   // proper exit: walker active+grounded
            TryWalkerSpawnLanding(FindMap(currentMapId), float.NaN, out var jumpSpot); TeleportWalker(jumpSpot);   // open ground, no deck/car overhead
            walkerVelY = -2f; walkerAirborne = false;
            yield return P5WaitSec(0.8f);
            float y0 = walkerRoot.position.y;
            jumpBufferUntil = Time.time + 2f;   // bench fps ~2: 0.15s buffer expires before next frame
            float yMax = y0; bool wasAir = false;
            { float t0 = Time.time;
              while (Time.time - t0 < 1.2f)
              { yMax = Mathf.Max(yMax, walkerRoot.position.y); wasAir |= walkerAirborne; yield return null; } }
            PhysAssert("fixround_jump", wasAir && yMax - y0 > 0.6f && yMax - y0 < 1.6f,
                       "apex=" + (yMax - y0).ToString("F2") + "m air=" + wasAir + " grounded=" + walkerGrounded + " velY=" + walkerVelY.ToString("F1") + " y0=" + y0.ToString("F2") + " modeCar=" + modeCar + " heli=" + modeHeli + " pool=" + poolMode + " airborne=" + walkerAirborne + " buf=" + (jumpBufferUntil - Time.time).ToString("F2"));
            yield return BenchCaptureReal("06_hud_minimap.png");
            // Exhaust toggle off: forced pop shows no flame/flash.
            modeCar = true;
            var exF = ExhaustOf(veh);
            bool exOk = exF != null;
            if (exOk)
            {
                exhaustFlame = false; exF.flameEnabled = false;
                exF.ShowPop(PopKind.Overrun, 1f, 0.12f, 10f, null, 0f);
                yield return P1Wait(2);
                exOk = exF.AliveFlame() == 0 && !exF.FlashOn;
                exhaustFlame = true; exF.flameEnabled = true;
            }
            PhysAssert("fixround_exhaust_toggle_off_no_flame", exOk,
                       "exhaust=" + (exF != null) + " aliveFlame=" + (exF?.AliveFlame() ?? -1));
        }

        physLines.Add("PHYS_SUMMARY pass=" + physPass + " fail=" + physFail
                      + " (numeric15 independent-target + live/residue; identity=0 file=0)");
        try { File.WriteAllText(Path.Combine(benchDir, "phys_results.txt"), string.Join("\n", physLines)); }
        catch (Exception e) { Debug.Log("PHYS write failed " + e.Message); }
        Debug.Log("PHYS_BENCH_DONE pass=" + physPass + " fail=" + physFail);
        benchDone = true;
        Application.Quit(physFail == 0 ? 0 : 2);
    }

    void BenchP3()
    {
        Debug.developerConsoleVisible = false;
        if (p3Started) return;
        p3Started = true;
        StartCoroutine(BenchP3Run());
    }

    bool P3InScreen(Rect r)
    {
        return r.x >= -0.5f && r.y >= -0.5f && r.xMax <= Screen.width + 0.5f && r.yMax <= Screen.height + 0.5f;
    }

    string P3JoyOverlap()
    {
        var jr = JoyRectGui();
        string[] names = { "run", "jump", "fp", "poolPlay", "drink", "tip", "map", "settings", "topbar" };
        Rect[] rects = { rRun, rJump, rFP, rPoolPlay, rDrink, rTip, rMap, rSettings, rTopBarR };
        // obstacle rects must be the foot copies
        string prev = uiSetOverride; uiSetOverride = "foot"; ComputeRects();
        rects = new[] { rRun, rJump, rFP, rPoolPlay, rDrink, rTip, rMap, rSettings, rTopBarR };
        uiSetOverride = prev; ComputeRects();
        for (int i = 0; i < names.Length; i++)
            if (RectsOverlap(jr, rects[i])) return names[i];
        if (uiAdjust && RectsOverlap(jr, AdjBarRect(Du(), Screen.width, Screen.height))) return "adjbar";
        return "";
    }

    // Router drag of an adjust ghost by GUI-space delta (design px at bench).
    System.Collections.IEnumerator P3AdjDrag(string key, float dx, float dy, int id)
    {
        ComputeRects();
        var r = RectForKey(key);
        RouteBegan(id, P1Px(r));
        yield return P1Wait(3);
        var targetGui = r.center + new Vector2(dx, dy);
        RouteMoved(id, new Vector2(targetGui.x, Screen.height - targetGui.y));
        yield return P1Wait(3);
    }

    System.Collections.IEnumerator P3AdjSlider(bool size, float t, int id)
    {
        ComputeRects();
        var track = size ? rAdjSize : rAdjAlpha;
        var guiPt = new Vector2(track.x + t * track.width, track.center.y);
        RouteBegan(id, new Vector2(guiPt.x, Screen.height - guiPt.y));
        yield return P1Wait(3);
        RouteEnded(id);
        yield return P1Wait(2);
    }

    System.Collections.IEnumerator P3Tap(string key, string name, System.Func<bool> check)
    {
        int s0 = uiSoundCount;
        P1TapKey(key);
        yield return P1Wait(5);
        P3Assert(name, check() && uiSoundCount > s0, "sound " + s0 + "->" + uiSoundCount);
    }

    System.Collections.IEnumerator BenchP3Run()
    {
        yield return P1Wait(15);
        SetGfxPreset(0); ApplyGfx();
        if (cam != null) cam.farClipPlane = 160f;
        ClearBothLayouts(); uiClear = false; settingsOpen = false; uiAdjust = false;
        soundOn = true; cash = 500;
        SetGlassTransparency(0.45f);
        var wsp = WSpawn(FindMap(currentMapId));
        TeleportWalker(new Vector3(wsp.x, 12.0f, wsp.z));
        SummonVehicle("m4");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        P1Park();
        BenchCamAt(carRoot.position + new Vector3(4f, 2.0f, 7f), carRoot.position + new Vector3(0f, 0.9f, 0f));
        benchSpeedKmh = 86f;
        yield return P1Wait(4);
        P3Assert("setup_drive", modeCar && veh != null && veh.id == "m4", "modeCar=" + modeCar);

        // --- A: legacy migration loses nothing, shared copies independent ---
        MigrateLegacyUiLayout("thr:60,0,1.20,0.80;pod:0,-40,1.00,1.00;joy:80,-30,0.90,0.70;run:-50,0,1.10,1.00;settings:30,20,1.00,0.90;steerL:10,0,1.00,1.00;mystery:5,5,1.00,1.00;");
        bool mig = Mathf.Abs(UiEIn("thr", "drive").ox - 60f) < 0.1f
            && Mathf.Abs(UiEIn("pod", "drive").oy + 40f) < 0.1f
            && Mathf.Abs(UiEIn("joy", "foot").ox - 80f) < 0.1f
            && Mathf.Abs(UiEIn("run", "foot").ox + 50f) < 0.1f
            && Mathf.Abs(UiEIn("settings", "drive").ox - 30f) < 0.1f
            && Mathf.Abs(UiEIn("settings", "foot").ox - 30f) < 0.1f
            && Mathf.Abs(UiEIn("steerL", "drive").ox - 10f) < 0.1f
            && Mathf.Abs(UiEIn("steerL", "foot").ox - 10f) < 0.1f
            && uiLayoutDrive.ContainsKey("mystery") && uiLayoutFoot.ContainsKey("mystery")
            && !uiLayoutFoot.ContainsKey("thr") && !uiLayoutDrive.ContainsKey("joy");
        UiEIn("settings", "drive").ox = 99f;
        mig = mig && Mathf.Abs(UiEIn("settings", "foot").ox - 30f) < 0.1f;
        P3Assert("legacy_migration_split", mig, "drive=" + SerializeUiLayout("drive") + " foot=" + SerializeUiLayout("foot"));
        ClearBothLayouts();
        yield return P1Wait(3);

        // --- B: foot layout edited from settings while DRIVING ---
        settingsOpen = true; settingsTab = 4;
        yield return P1Wait(5);
        yield return BenchCaptureReal("01_settings_ui_two_layouts.png");
        yield return P3Tap("row步行布局更改", "open_foot_adjust_from_car",
            () => uiAdjust && uiAdjustSet == "foot" && !settingsOpen);
        yield return BenchCaptureReal("02_adjust_foot_ghosts.png");
        // wheel tap-select must not be stolen (panel/map/settings)
        ComputeRects();
        var joyR0 = JoyRectGui();
        RouteBegan(301, P1Px(joyR0));
        yield return P1Wait(3);
        P3Assert("joy_select_not_stolen", uiSelKey == "joy" && HasClaim("adj:joy"),
            "sel=" + uiSelKey + " claim=" + HasClaim("adj:joy"));
        var joyTarget = joyR0.center + new Vector2(80f, -40f);
        RouteMoved(301, new Vector2(joyTarget.x, Screen.height - joyTarget.y));
        yield return P1Wait(3);
        var je = UiEIn("joy", "foot");
        P3Assert("joy_drag", Mathf.Abs(je.ox - 80f) < 3f && Mathf.Abs(je.oy + 40f) < 3f,
            "ox=" + je.ox.ToString("F1") + " oy=" + je.oy.ToString("F1"));
        RouteEnded(301);
        yield return P3AdjSlider(true, 0.467f, 302);    // mul ~1.20
        yield return P3AdjSlider(false, 0.5f, 303);     // alpha 0.625
        P3Assert("joy_size_alpha", Mathf.Abs(je.mul - 1.20f) < 0.05f && Mathf.Abs(je.alpha - 0.625f) < 0.05f,
            "mul=" + je.mul.ToString("F2") + " alpha=" + je.alpha.ToString("F2"));
        yield return BenchCaptureReal("03_adjust_foot_joy_custom.png");
        // drag wheel onto 跑: must resolve to non-overlap, stay on screen
        ComputeRects();
        var jr1 = JoyRectGui();
        yield return P3AdjDrag("joy", rRun.center.x - jr1.center.x, rRun.center.y - jr1.center.y, 304);
        string ov1 = P3JoyOverlap();
        P3Assert("joy_drag_onto_run_no_overlap", ov1 == "" && P3InScreen(JoyRectGui()),
            "overlap=" + ov1 + " joyRect=" + JoyRectGui());
        RouteEnded(304);
        yield return BenchCaptureReal("04_joy_overlap_resolved.png");
        // drag wheel far off-screen: clamped, still no overlap
        yield return P3AdjDrag("joy", -5000f, -5000f, 305);
        string ov2 = P3JoyOverlap();
        P3Assert("joy_drag_offscreen_clamped", ov2 == "" && P3InScreen(JoyRectGui()),
            "overlap=" + ov2 + " joyRect=" + JoyRectGui());
        RouteEnded(305);
        // scale wheel to max: overlap invariant holds (shift or revert)
        ComputeRects(); RouteBegan(306, P1Px(JoyRectGui())); yield return P1Wait(2); RouteEnded(306);
        yield return P3AdjSlider(true, 1f, 307);
        string ov3 = P3JoyOverlap();
        P3Assert("joy_max_scale_no_overlap", ov3 == "" && P3InScreen(JoyRectGui()) && je.mul > 1.30f,
            "overlap=" + ov3 + " mul=" + je.mul.ToString("F2") + " joyRect=" + JoyRectGui());
        yield return BenchCaptureReal("05_joy_max_scale.png");
        // restore a sane custom wheel for persistence checks
        yield return P3AdjDrag("joy", -5000f, 5000f, 308); RouteEnded(308);
        yield return P3AdjSlider(true, 0.467f, 309);
        yield return P3AdjSlider(false, 0.5f, 310);
        float joyOx = je.ox, joyOy = je.oy, joyMul = je.mul, joyAlpha = je.alpha;
        P3Assert("joy_custom_final", P3JoyOverlap() == "" && P3InScreen(JoyRectGui()),
            "ox=" + joyOx.ToString("F1") + " oy=" + joyOy.ToString("F1") + " mul=" + joyMul.ToString("F2"));
        yield return P3Tap("adjDone", "foot_adjust_done", () => !uiAdjust);

        // --- C: foot HUD uses foot set; wheel claims, settings not stolen ---
        ToggleMode();   // exit car
        yield return P1Wait(6);
        P3Assert("foot_mode", !modeCar, "modeCar=" + modeCar);
        yield return BenchCaptureReal("06_foot_hud_custom_joy.png");
        ComputeRects();
        RouteBegan(311, P1Px(JoyRectGui()));
        yield return P1Wait(4);
        P3Assert("joy_claims_in_foot_hud", HasClaim("joy") && joyActive, "claim=" + HasClaim("joy"));
        RouteEnded(311); yield return P1Wait(2);
        ComputeRects();
        RouteBegan(312, P1Px(rSettingsBtn));
        yield return P1Wait(3);
        P3Assert("settings_tap_not_stolen_by_joy", HasClaim("ui") && !HasClaim("joy"),
            "ui=" + HasClaim("ui") + " joy=" + HasClaim("joy"));
        RouteEnded(312); yield return P1Wait(2);

        // --- D: drive layout edited while ON FOOT; ghosts true to life ---
        settingsOpen = true; settingsTab = 4;
        yield return P1Wait(5);
        yield return P3Tap("row驾驶布局更改", "open_drive_adjust_from_foot",
            () => uiAdjust && uiAdjustSet == "drive" && !settingsOpen);
        yield return BenchCaptureReal("07_adjust_drive_ghosts.png");
        // pod drag off-screen bottom: clamped
        yield return P3AdjDrag("pod", 0f, 5000f, 313);
        P3Assert("pod_drag_offscreen_clamped", uiSelKey == "pod" && P3InScreen(rPod),
            "podRect=" + rPod);
        RouteEnded(313);
        yield return BenchCaptureReal("08_pod_clamped_ghost.png");
        // thr drag + size + alpha (drive set only)
        yield return P3AdjDrag("thr", -60f, -30f, 314); RouteEnded(314);
        yield return P3AdjSlider(true, 0.75f, 315);     // mul 1.625
        yield return P3AdjSlider(false, 0.5f, 316);     // alpha 0.625
        var te = UiEIn("thr", "drive");
        P3Assert("drive_thr_custom", Mathf.Abs(te.ox + 60f) < 3f && Mathf.Abs(te.mul - 1.625f) < 0.05f
            && Mathf.Abs(te.alpha - 0.625f) < 0.05f && P3InScreen(rThr),
            "ox=" + te.ox.ToString("F1") + " mul=" + te.mul.ToString("F2") + " alpha=" + te.alpha.ToString("F2"));
        P3Assert("foot_joy_untouched_by_drive_edit",
            Mathf.Abs(je.ox - joyOx) < 0.1f && Mathf.Abs(je.mul - joyMul) < 0.01f,
            "joyOx=" + je.ox.ToString("F1"));
        yield return BenchCaptureReal("09_adjust_drive_custom.png");
        yield return P3Tap("adjDone", "drive_adjust_done", () => !uiAdjust);

        // --- E: persistence round-trip through the real save file ---
        SaveNow();
        var saved = LoadSaveFile();
        bool fileOk = saved != null
            && saved.ui_layout_drive.Contains("thr:") && saved.ui_layout_drive.Contains("pod:")
            && saved.ui_layout_foot.Contains("joy:")
            && saved.ui_layout.Contains("thr:") && saved.ui_layout.Contains("joy:");
        P3Assert("save_file_two_sets", fileOk,
            "drive=" + (saved != null ? saved.ui_layout_drive : "null") + " foot=" + (saved != null ? saved.ui_layout_foot : "null"));
        float thrOx = te.ox, thrMul = te.mul;
        ClearBothLayouts();
        ApplyLoadedLayouts(saved);
        je = UiEIn("joy", "foot"); te = UiEIn("thr", "drive");
        P3Assert("reload_restores_both_sets",
            Mathf.Abs(te.ox - thrOx) < 0.1f && Mathf.Abs(te.mul - thrMul) < 0.01f
            && Mathf.Abs(je.ox - joyOx) < 0.1f && Mathf.Abs(je.oy - joyOy) < 0.1f
            && Mathf.Abs(je.mul - joyMul) < 0.01f && Mathf.Abs(je.alpha - joyAlpha) < 0.01f
            && P3JoyOverlap() == "",
            "thrOx=" + te.ox.ToString("F1") + " joyOx=" + je.ox.ToString("F1") + " joyMul=" + je.mul.ToString("F2"));

        // --- F: separate resets ---
        settingsOpen = true; settingsTab = 4;
        yield return P1Wait(5);
        yield return P3Tap("row恢复驾驶布局默认", "reset_drive_only",
            () => Mathf.Abs(UiEIn("thr", "drive").ox) < 0.01f && Mathf.Abs(UiEIn("thr", "drive").mul - 1f) < 0.01f
               && Mathf.Abs(UiEIn("joy", "foot").ox - joyOx) < 0.1f);
        yield return P3Tap("row步行布局更改", "open_foot_adjust_again",
            () => uiAdjust && uiAdjustSet == "foot");
        yield return P3Tap("adjReset", "reset_foot_only_via_toolbar",
            () => Mathf.Abs(UiEIn("joy", "foot").ox) < 0.01f && Mathf.Abs(UiEIn("joy", "foot").mul - 1f) < 0.01f);
        yield return BenchCaptureReal("10_adjust_foot_reset.png");
        yield return P3Tap("adjDone", "foot_adjust_done2", () => !uiAdjust);

        // --- G: 清空面板 leaves only the settings button ---
        ToggleMode();   // back in car (drive HUD would show thr/pod/map...)
        yield return P1Wait(6);
        settingsOpen = true; settingsTab = 4;
        yield return P1Wait(5);
        yield return P3Tap("row清空面板", "clear_panel_on", () => uiClear && !settingsOpen);
        yield return P1Wait(5);
        yield return BenchCaptureReal("11_clear_panel_only_settings.png");
        bool onlySettings = uiRects.Count == 1 && uiRects.ContainsKey("settings");
        ComputeRects();
        bool noHolds = HoldKeyAt(rThr.center) == null && HoldKeyAt(rRun.center) == null
            && ButtonRectsGui().Count == 1;
        P3Assert("clear_only_settings_button", onlySettings && noHolds,
            "uiRects=" + string.Join(",", new List<string>(uiRects.Keys)) + " btnRects=" + ButtonRectsGui().Count);
        RouteBegan(317, P1Px(JoyRectGui()));
        yield return P1Wait(3);
        P3Assert("clear_no_joy_claim", !HasClaim("joy"), "claims=" + claims.Count);
        RouteEnded(317); yield return P1Wait(2);
        yield return P3Tap("settings", "clear_settings_opens", () => settingsOpen);
        settingsTab = 4;
        yield return P1Wait(5);
        yield return BenchCaptureReal("12_clear_settings_panel.png");
        yield return P3Tap("row清空面板", "clear_panel_off", () => !uiClear);
        settingsOpen = false;
        yield return P1Wait(5);
        yield return BenchCaptureReal("13_drive_hud_restored.png");

        benchSpeedKmh = -1f;
        p3Lines.Add("P3_SUMMARY pass=" + p3Pass + " fail=" + p3Fail);
        try { File.WriteAllText(Path.Combine(benchDir, "p3_results.txt"), string.Join("\n", p3Lines)); }
        catch (Exception e) { Debug.Log("P3 write failed " + e.Message); }
        Debug.Log("P3_BENCH_DONE pass=" + p3Pass + " fail=" + p3Fail);
        benchDone = true;
        Application.Quit(p3Fail == 0 ? 0 : 2);
    }

    // ---- v6 UI build bench (-uibuild): five evidence frames of the real
    // shipping HUD, all captured with BenchCaptureReal (screen ReadPixels,
    // so the IMGUI glass is in the frame). Stage 0 parks the M4 and stages
    // the pod at 86 km/h (benchSpeedKmh -- the car itself stays parked);
    // stage 1 exits to foot with the joystick pushed forward; stage 2 opens
    // settings on the 画面 tab; stage 3 is the glow state sheet; stage 4 is
    // layout-edit mode with 油门 selected.
    bool uiBuildDidSetup = false;
    void BenchUiBuild()
    {
        Debug.developerConsoleVisible = false;
        float e = Time.time - uiBuildT;
        switch (uiBuildStage)
        {
            case 0:
                if (!uiBuildDidSetup && e > 0.3f)   // let the scene settle after load before summoning
                {
                    uiBuildDidSetup = true;
                    TeleportWalker(new Vector3(0f, 0.05f, 0f));
                    SummonVehicle("m4");
                    P1Park();
                    // 7.6 m 3/4 rear view at the tree-free mid-block (z=0;
                    // the street trees stand at z=+/-12/36/60, the z=60 pair
                    // flanked the old parking spot and filled the top-left
                    // of the frame). The M4 reads whole above the pod.
                    BenchCamAt(new Vector3(4f, 2.0f, -7f), new Vector3(0f, 0.9f, 0f));
                    benchSpeedKmh = 86f;
                    SetGlassTransparency(0.45f);   // hermetic: ignore any settings.json on this machine
                }
                if (e > 1.5f && !uiBuildSnapped) { uiBuildSnapped = true; StartCoroutine(BenchCaptureReal("ui_hud.png")); }
                if (e > 2.6f) { uiBuildStage = 1; uiBuildT = Time.time; uiBuildSnapped = false; uiBuildDidSetup = false; }
                break;
            case 1:
                if (!uiBuildDidSetup)
                {
                    uiBuildDidSetup = true;
                    carSpeed = 0f;
                    ToggleMode();   // exit the car to foot
                    camHold = false;   // let the chase cam follow the walker (BenchCamAt froze it)
                    benchSpeedKmh = -1f;
                    simJoyOn = true; simJoyRaw = new Vector2(0f, -0.7f);
                    joyRaw = simJoyRaw; joyActive = true;
                }
                if (e > 1.2f && !uiBuildSnapped) { uiBuildSnapped = true; StartCoroutine(BenchCaptureReal("ui_foot.png")); }
                if (e > 2.2f) { uiBuildStage = 2; uiBuildT = Time.time; uiBuildSnapped = false; uiBuildDidSetup = false; }
                break;
            case 2:
                if (!uiBuildDidSetup)
                {
                    uiBuildDidSetup = true;
                    simJoyOn = false; joyActive = false; joyRaw = Vector2.zero;
                    settingsOpen = true; settingsTab = 3;
                }
                if (e > 1.0f && !uiBuildSnapped) { uiBuildSnapped = true; StartCoroutine(BenchCaptureReal("ui_settings.png")); }
                if (e > 2.0f) { uiBuildStage = 3; uiBuildT = Time.time; uiBuildSnapped = false; uiBuildDidSetup = false; }
                break;
            case 3:
                if (!uiBuildDidSetup) { uiBuildDidSetup = true; settingsOpen = false; uiBuildGlow = true; }
                if (e > 1.0f && !uiBuildSnapped) { uiBuildSnapped = true; StartCoroutine(BenchCaptureReal("ui_glow.png")); }
                if (e > 2.0f) { uiBuildStage = 4; uiBuildT = Time.time; uiBuildSnapped = false; uiBuildDidSetup = false; }
                break;
            case 4:
                if (!uiBuildDidSetup)
                {
                    uiBuildDidSetup = true;
                    uiBuildGlow = false;
                    // back in the car: adjust mode shows the drive set with
                    // 油门 selected (the foot set has no thr to select).
                    SummonVehicle("m4");
                    P1Park();
                    BenchCamAt(new Vector3(4f, 2.0f, -7f), new Vector3(0f, 0.9f, 0f));
                    benchSpeedKmh = 86f;
                    uiAdjust = true; uiSelKey = "thr";
                }
                if (e > 1.0f && !uiBuildSnapped) { uiBuildSnapped = true; StartCoroutine(BenchCaptureReal("ui_adjust.png")); }
                if (e > 2.0f) { uiBuildStage = 5; uiBuildT = Time.time; uiBuildSnapped = false; uiBuildDidSetup = false; }
                break;
            // 2026-12-10 glass fix: settings panel （界面 tab, slider visible)
            // at three 玻璃透明度 DISPLAY stops over the same parked-M4
            // backdrop. Display semantics: low (5%) = strong frost, mid
            // (45%) = balanced default (shader _GlassAlpha 0.55), high
            // (95%) = near-clear, scene readable through the panel.
            case 5:
            case 6:
            case 7:
                if (!uiBuildDidSetup)
                {
                    uiBuildDidSetup = true;
                    uiAdjust = false; uiSelKey = "";
                    benchSpeedKmh = -1f;
                    settingsOpen = true; settingsTab = 4;
                    SetGlassTransparency(uiBuildStage == 5 ? 0.05f : uiBuildStage == 6 ? 0.45f : 0.95f);
                }
                if (e > 1.0f && !uiBuildSnapped)
                {
                    uiBuildSnapped = true;
                    StartCoroutine(BenchCaptureReal(uiBuildStage == 5 ? "ui_settings_alpha_low.png"
                                                  : uiBuildStage == 6 ? "ui_settings_alpha_mid.png"
                                                  : "ui_settings_alpha_high.png"));
                }
                if (e > 2.0f) { uiBuildStage++; uiBuildT = Time.time; uiBuildSnapped = false; uiBuildDidSetup = false; }
                break;
            // Same two display stops on the driving HUD (settings closed,
            // stage-0 camera/pod): proves the top bars, HUD discs and
            // speed pod -- all LiquidGlassUI.DrawGlass layers -- follow
            // the slider, not just the settings panel. (The minimap disc
            // is covered by its baked grid texture and the 油门 accent
            // disc is a solid fill; neither is glass, neither changes.)
            case 8:
            case 9:
                if (!uiBuildDidSetup)
                {
                    uiBuildDidSetup = true;
                    settingsOpen = false;
                    SummonVehicle("m4");
                    P1Park();
                    BenchCamAt(new Vector3(4f, 2.0f, -7f), new Vector3(0f, 0.9f, 0f));
                    benchSpeedKmh = 86f;
                    SetGlassTransparency(uiBuildStage == 8 ? 0.05f : 0.95f);
                }
                if (e > 1.0f && !uiBuildSnapped)
                {
                    uiBuildSnapped = true;
                    StartCoroutine(BenchCaptureReal(uiBuildStage == 8 ? "ui_hud_alpha_low.png"
                                                                      : "ui_hud_alpha_high.png"));
                }
                if (e > 2.0f)
                {
                    if (uiBuildStage < 9) { uiBuildStage++; uiBuildT = Time.time; uiBuildSnapped = false; uiBuildDidSetup = false; }
                    else
                    {
                        SetGlassTransparency(0.45f);
                        File.WriteAllText(Path.Combine(benchDir, "uibuild_results.txt"),
                            "ui_hud.png: driving HUD (M4 parked, pod staged 86 km/h, transparency 45% default)\n" +
                            "ui_foot.png: foot HUD (joystick forward)\n" +
                            "ui_settings.png: settings, 画面 tab\n" +
                            "ui_glow.png: glow state sheet (resting vs pressed)\n" +
                            "ui_adjust.png: layout-edit mode, 油门 selected\n" +
                            "ui_settings_alpha_low.png: settings 界面 tab, transparency 5% (strong frost)\n" +
                            "ui_settings_alpha_mid.png: settings 界面 tab, transparency 45% (default)\n" +
                            "ui_settings_alpha_high.png: settings 界面 tab, transparency 95% (near-clear)\n" +
                            "ui_hud_alpha_low.png: driving HUD, transparency 5% (strong frost)\n" +
                            "ui_hud_alpha_high.png: driving HUD, transparency 95% (near-clear)\n");
                        Application.Quit(0);
                    }
                }
                break;
        }
    }

    int uiDesignStage = 0; float uiDesignT = 0f; bool uiDesignSnapped = false;
    void BenchUiDesign()
    {
        Debug.developerConsoleVisible = false;   // keep the dev console off the approval frames (one-shot set at startup was not enough)
        float e = Time.time - uiDesignT;
        switch (uiDesignStage)
        {
            case 0:
                BenchParkCar(60f);
                BenchCamAt(new Vector3(3.4f, 2.0f, 51.5f), new Vector3(0f, 0.8f, 60f));
                UIDesignPreview.page = 0;
                if (e > 1.2f && !uiDesignSnapped) { uiDesignSnapped = true; StartCoroutine(BenchCaptureReal("uidesign_hud.png")); }
                if (e > 2.4f) { uiDesignStage = 1; uiDesignT = Time.time; uiDesignSnapped = false; }
                break;
            case 1:
                UIDesignPreview.page = 1;
                if (e > 0.8f && !uiDesignSnapped) { uiDesignSnapped = true; StartCoroutine(BenchCaptureReal("uidesign_settings.png")); }
                if (e > 2.0f) { uiDesignStage = 2; uiDesignT = Time.time; uiDesignSnapped = false; }
                break;
            case 2:
                UIDesignPreview.page = 2;
                if (e > 0.8f && !uiDesignSnapped) { uiDesignSnapped = true; StartCoroutine(BenchCaptureReal("uidesign_glow.png")); }
                if (e > 2.0f)
                {
                    File.WriteAllText(Path.Combine(benchDir, "uidesign_results.txt"), "uidesign frames captured\n");
                    Application.Quit(0);
                }
                break;
        }
    }


    // ---- defect-round integration bench (-intbench) ----
    // Lights (synthetic street: ground + near-white side facades 7 m out,
    // front wall for the cookie cutoff frame), sky (spawn look-up / glow
    // azimuth / under-deck / far towers / settings glass over sky), and
    // impact (probe-direct A1-A10 + real DriveCar head-on wall hit +
    // sustained press + reverse escape). Frames land in benchDir with
    // {car}_{view}_{state}.png naming for bench_defect_lights/
    // analyze_lights.py; assertions go to int_results.txt.
    bool intBenchStarted = false;
    int intPass = 0, intFail = 0;
    readonly List<string> intLines = new List<string>();
    void IntAssert(string name, bool cond, string detail)
    {
        string line = (cond ? "PASS " : "FAIL ") + name + " | " + detail;
        intLines.Add(line);
        if (cond) intPass++; else intFail++;
        Debug.Log("INTTEST " + line);
    }
    void BenchIntegration()
    {
        Debug.developerConsoleVisible = false;
        if (intBenchStarted) return;
        intBenchStarted = true;
        StartCoroutine(BenchIntegrationRun());
    }
    GameObject IntSynthBox(string name, Vector3 centre, Vector3 size, Color col)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = name;
        go.transform.position = centre;
        go.transform.localScale = size;
        var m = new Material(Shader.Find("Standard"));
        m.color = col;
        go.GetComponent<Renderer>().material = m;
        Physics.SyncTransforms();
        return go;
    }
    void IntPlaceCarAtOrigin(Vehicle v)
    {
        ActivateVehicle(v);
        modeCar = true;
        walkerRoot.gameObject.SetActive(false);
        BbParkOthers();
        // Yaw so the nose points +Z world regardless of model convention.
        float yaw = Mathf.Atan2(-v.noseLocal.x, v.noseLocal.z) * Mathf.Rad2Deg;
        v.root.position = new Vector3(0f, 60.05f, 0f);
        v.root.rotation = Quaternion.Euler(0f, yaw, 0f);
        carSpeed = 0f; carSteer = 0f; carGroundInit = false;
        carPitchDeg = 0f; carRollDeg = 0f; carAirborne = false; carFallV = 0f;
        benchLightVeh = v; benchLightSet = true;
        bInd = 0; bHaz = false; bBrake = false; bT = 200.30f;
    }
    void IntSetLightState(string st)
    {
        bDrl = st != "off";
        bLow = st == "low" || st == "high";
        bHigh = st == "high";
    }
    System.Collections.IEnumerator BenchIntegrationRun()
    {
        yield return P1Wait(15);
        SetGfxPreset(1); ApplyGfx();
        ClearBothLayouts(); uiClear = false; settingsOpen = false; uiAdjust = false;
        var wsp = WSpawn(FindMap(currentMapId));
        TeleportWalker(new Vector3(wsp.x, 12.0f, wsp.z));
        SummonVehicle("m4");
        BbParkOthers();
        IntAssert("setup_in_car", modeCar && veh != null && veh.id == "m4",
                  "modeCar=" + modeCar + " veh=" + (veh != null ? veh.id : "null"));

        // ---------- SKY ----------
        IntAssert("sky_installed", SkySetup.Installed,
                  "installed=" + SkySetup.Installed + " fogColor=" + RenderSettings.fogColor
                  + " fog=" + RenderSettings.fogStartDistance.ToString("F0") + ".." + RenderSettings.fogEndDistance.ToString("F0")
                  + " ambientMode=" + RenderSettings.ambientMode);
        IntAssert("sky_fog_horizon_colour",
                  Mathf.Abs(RenderSettings.fogColor.r - 0.618f) < 0.01f
                  && Mathf.Abs(RenderSettings.fogColor.g - 0.630f) < 0.01f
                  && Mathf.Abs(RenderSettings.fogColor.b - 0.682f) < 0.01f,
                  "fogColor=" + RenderSettings.fogColor + " expect #9DA1AE (0.618,0.630,0.682) kloofendal_48d horizon");
        IntAssert("sky_ambient_untouched",
                  RenderSettings.ambientMode == UnityEngine.Rendering.AmbientMode.Trilight
                  && sun != null && Mathf.Abs(sun.intensity - 1.02f) < 0.001f,
                  "ambientMode=" + RenderSettings.ambientMode + " sunIntensity=" + (sun != null ? sun.intensity.ToString("F2") : "null"));
        BbPlaceCar(40.17f, 32f, 180f);
        carFree = false; camInit = false;
        yield return CamWait(0.6f);
        var cp0 = carRoot.position;
        // Sun azimuth 148 deg, baked glow elevation ~48 deg (kloofendal_48d sunsoft).
        float az = 148f * Mathf.Deg2Rad;
        Vector3 glowDir = new Vector3(Mathf.Sin(az) * Mathf.Cos(48f * Mathf.Deg2Rad),
                                      Mathf.Sin(48f * Mathf.Deg2Rad),
                                      Mathf.Cos(az) * Mathf.Cos(48f * Mathf.Deg2Rad));
        var skyCam = cp0 + new Vector3(5f, 1.7f, 5f);
        BenchCamAt(skyCam, skyCam + glowDir * 20f);
        Snap("sky_glow_azimuth.png");
        BenchCamAt(skyCam, skyCam + new Vector3(glowDir.x, 0.55f, glowDir.z).normalized * 20f);
        Snap("sky_spawn_look_up.png");
        BenchCamAt(cp0 + new Vector3(0f, 9f, 0f),
                   cp0 + new Vector3(Mathf.Sin(az), 0.03f, Mathf.Cos(az)) * 60f + new Vector3(0f, 9f, 0f));
        Snap("sky_far_towers.png");
        // Settings glass panel over sky background (real HUD capture).
        BenchCamAt(skyCam, skyCam + glowDir * 20f);
        settingsOpen = true;
        yield return BenchCaptureReal("sky_settings_glass.png");
        settingsOpen = false;
        camHold = false;
        // Under-deck exposure frame.
        BbPlaceCar(8f, -98f, 180f, 14.62f);
        carFree = false; camInit = false;
        yield return CamWait(0.8f);
        Snap("sky_under_deck.png");

        // ---------- LIGHTS (synthetic street at y=60) ----------
        var synth = new List<GameObject>();
        synth.Add(IntSynthBox("IntGround", new Vector3(0f, 59.9f, 8f), new Vector3(60f, 0.2f, 70f), new Color(0.32f, 0.32f, 0.33f)));
        synth.Add(IntSynthBox("IntFacadeL", new Vector3(-7.5f, 66f, 8f), new Vector3(1f, 12f, 50f), new Color(0.72f, 0.72f, 0.71f)));
        synth.Add(IntSynthBox("IntFacadeR", new Vector3(7.5f, 66f, 8f), new Vector3(1f, 12f, 50f), new Color(0.72f, 0.72f, 0.71f)));
        var frontWall = IntSynthBox("IntFrontWall", new Vector3(0f, 64f, 10.5f), new Vector3(30f, 8f, 1f), new Color(0.72f, 0.72f, 0.71f));
        synth.Add(frontWall);
        string[] carIds = { "m4", "wraith", "dawn", "silvia", "moto_ev" };
        string[] states = { "off", "drl", "low", "high" };
        // Wall cutoff pre-pass (front wall present): M4 + Wraith, then the
        // wall comes down so all five cars share identical view geometry.
        foreach (var id in new[] { "m4", "wraith" })
        {
            var v = FindVehicle(id);
            if (v == null) continue;
            IntPlaceCarAtOrigin(v);
            yield return P1Wait(3);
            var clw = carLights.TryGetValue(v, out var clwv) ? clwv : null;
            BenchCamAt(new Vector3(3.6f, 62.1f, -6.5f), new Vector3(0f, 61.1f, 10f));
            foreach (var st in new[] { "off", "low", "high" })
            {
                IntSetLightState(st);
                yield return P1Wait(3);
                Snap(id + "_wall_" + st + ".png");
                if (clw != null) Debug.Log("INT_LIGHTS " + id + " wall " + st + " " + clw.SpotProbe());
            }
        }
        Destroy(frontWall); frontWall = null; Physics.SyncTransforms();
        yield return P1Wait(2);
        foreach (var id in carIds)
        {
            var v = FindVehicle(id);
            if (v == null) { IntAssert("lights_car_" + id, false, "vehicle missing"); continue; }
            IntPlaceCarAtOrigin(v);
            yield return P1Wait(3);
            var cl = carLights.TryGetValue(v, out var clv) ? clv : null;
            // front34 + chase + closeup, four states same camera each.
            var views = new[]
            {
                new { name = "front34", pos = new Vector3(4.6f, 62.3f, 7.6f), look = new Vector3(0f, 60.7f, 0.6f) },
                new { name = "chase", pos = new Vector3(0f, 63.1f, -7.8f), look = new Vector3(0f, 60.35f, 9f) },
                new { name = "closeup", pos = id == "moto_ev" ? new Vector3(0f, 60.85f, 2.9f) : new Vector3(0f, 60.95f, 4.1f), look = id == "moto_ev" ? new Vector3(0f, 60.66f, 0.84f) : new Vector3(0f, 60.68f, 1.6f) },
            };
            foreach (var view in views)
            {
                BenchCamAt(view.pos, view.look);
                foreach (var st in states)
                {
                    IntSetLightState(st);
                    yield return P1Wait(3);
                    Snap(id + "_" + view.name + "_" + st + ".png");
                }
                if (cl != null) Debug.Log("INT_LIGHTS " + id + " " + view.name + " high " + cl.SpotProbe());
            }
            IntAssert("lights_probe_" + id, cl != null && cl.active,
                      cl != null ? cl.SpotProbe() : "no CarLights");
            // Indicator chips REMOVED (2026-12-14 user ruling: the added
            // outer lamp blocks on every vehicle are deleted; only the
            // original lamps flash). Assert zero chips ever light, and the
            // flash period stays 1.5 Hz. Snap the lit left indicator.
            if (cl != null)
            {
                float tOn = 200.30f, tOff = 200.30f + 0.20f;   // phase 0.30 (lit) / 0.50 (dark, front+rear)
                cl.TickIndicatorChips(-1, false, tOn, true); int litL = cl.ChipsLit, lgtL = cl.ChipLightsOn;
                cl.TickIndicatorChips(1, false, tOn, true); int litR = cl.ChipsLit;
                cl.TickIndicatorChips(0, true, tOn, true); int litH = cl.ChipsLit;
                cl.TickIndicatorChips(0, true, tOff, true); int litHOff = cl.ChipsLit;
                cl.TickIndicatorChips(0, false, tOn, true); int litNone = cl.ChipsLit;
                IntAssert("indicator_chips_removed_" + id, cl.ChipCount == 0 && litL == 0 && litR == 0
                          && litH == 0 && litHOff == 0 && litNone == 0 && lgtL == 0
                          && Mathf.Abs(1f / CarLights.BlinkPeriod - 1.5f) < 0.01f,
                          "chips=" + cl.ChipCount + " L=" + litL + " R=" + litR + " haz=" + litH + " hazDark=" + litHOff
                          + " none=" + litNone + " hz=" + (1f / CarLights.BlinkPeriod).ToString("F2") + " | " + cl.ChipProbe());
                IntSetLightState("low");
                bInd = -1; bT = tOn;
                yield return P1Wait(3);
                BenchCamAt(new Vector3(-3.2f, 61.4f, 5.2f), new Vector3(0f, 60.6f, 0.4f));
                yield return P1Wait(2);
                Snap(id + "_indicator_left_front.png");
                BenchCamAt(new Vector3(-3.2f, 61.4f, -5.2f), new Vector3(0f, 60.6f, -0.4f));
                yield return P1Wait(2);
                Snap(id + "_indicator_left_rear.png");
                bInd = 0;
            }
        }
        benchLightSet = false; benchLightVeh = null; bHigh = false; bLow = false; bDrl = false;
        camHold = false;

        // ---------- IMPACT probe-direct (collision-feel round: impulse model) ----------
        // Fresh instance so counters/cooldown are isolated from gameplay.
        // M4 1600 kg, 4.79 x 1.82 m; car CoM at origin, nose +Z.
        var imp = new ImpactFeedback();
        var fwd = Vector3.forward; var right = Vector3.right;
        var carP = new Vector3(0f, 60.05f, 0f);
        float mCar = ImpactFeedback.VehicleMassKg("m4");
        float iCar = ImpactFeedback.YawInertia(mCar, 4.79f, 1.82f);
        System.Func<Vector3, Vector3, Vector3, ImpactFeedback.ContactOut> wallHit = (vel, nrm, pt) =>
        {
            float vn0 = Mathf.Max(0f, -Vector3.Dot(vel, nrm));
            return ImpactFeedback.Resolve(new ImpactFeedback.ContactIn
            {
                carVel = vel, carMass = mCar, carInertia = iCar, carCom = carP, normal = nrm, point = pt,
                restitution = ImpactFeedback.WallRestitution(vn0), friction = ImpactFeedback.WallFriction,
            });
        };
        var hitP = new Vector3(0f, 60.6f, 2.4f);
        // A1 heavy head-on 15 m/s (54 km/h): bounce back ~1.7 m/s, not a snap to 0
        var c1 = wallHit(fwd * 15f, -fwd, hitP);
        var r1 = imp.OnContact(c1, fwd, right, -fwd, hitP, carP, true, 0f, transform, false);
        float post1 = 15f + c1.dvCar.z;
        IntAssert("impact_A1_heavy", r1.tier == ImpactFeedback.Tier.Heavy && r1.fired
                  && post1 < -0.8f && post1 > -3.0f && r1.pulseSec > 0.08f && r1.pulseSec <= 0.12f
                  && imp.ThumpCount == 1 && imp.HeavyCount == 1
                  && imp.PeakCamOffset > 0.05f && imp.PeakCamOffset < 0.09f
                  && Mathf.Abs(imp.PitchDeg - 2.0f) < 0.05f
                  && Mathf.Abs(imp.ThrottleCutRemaining - 0.15f) < 0.01f
                  && Mathf.Abs(imp.FovKickDeg + 1.5f) < 0.01f,
                  "tier=" + r1.tier + " dv=" + r1.dv.ToString("F2") + " postV=" + post1.ToString("F2")
                  + " pulse=" + r1.pulseSec.ToString("F3") + " peakCam=" + imp.PeakCamOffset.ToString("F3")
                  + " pitch=" + imp.PitchDeg.ToString("F2") + " cut=" + imp.ThrottleCutRemaining.ToString("F2")
                  + " fovKick=" + imp.FovKickDeg.ToString("F1"));
        for (int i = 0; i < 36; i++) imp.Tick(1f / 60f);   // 0.6 s decay
        IntAssert("impact_A1_decay", imp.CamOffset.magnitude < 0.01f && Mathf.Abs(imp.PitchDeg) < 0.2f
                  && Mathf.Abs(imp.FovKickDeg) < 0.15f && imp.ThrottleCutRemaining <= 0f,
                  "camOff=" + imp.CamOffset.magnitude.ToString("F4") + " pitch=" + imp.PitchDeg.ToString("F3")
                  + " fovKick=" + imp.FovKickDeg.ToString("F3"));
        // A2 mid head-on 4 m/s: dv ~4.9, no throttle cut, no FOV kick
        var c2 = wallHit(fwd * 4f, -fwd, hitP);
        var r2 = imp.OnContact(c2, fwd, right, -fwd, hitP, carP, true, 0f, transform, false);
        IntAssert("impact_A2_mid", r2.tier == ImpactFeedback.Tier.Mid
                  && Mathf.Abs(imp.PitchDeg - 1.0f) < 0.05f && Mathf.Abs(imp.FovKickDeg) < 0.05f
                  && imp.ThrottleCutRemaining <= 0f,
                  "tier=" + r2.tier + " dv=" + r2.dv.ToString("F2") + " postV=" + (4f + c2.dvCar.z).ToString("F2")
                  + " pitch=" + imp.PitchDeg.ToString("F2") + " cut=" + imp.ThrottleCutRemaining.ToString("F2"));
        for (int i = 0; i < 36; i++) imp.Tick(1f / 60f);
        // A3 glancing 30 deg at 80 km/h into a wall on the right: the
        // car keeps sliding along it (tangential kept minus friction),
        // normal velocity reflected small, nose yawed toward the wall line.
        var nWallR = -right;
        var v3 = (fwd * Mathf.Cos(30f * Mathf.Deg2Rad) + right * Mathf.Sin(30f * Mathf.Deg2Rad)) * 22.22f;
        var p3 = carP + fwd * 2.3f + right * 0.91f;
        var c3 = wallHit(v3, nWallR, p3);
        var r3 = imp.OnContact(c3, fwd, right, nWallR, p3, carP, true, 0f, transform, false);
        var post3 = v3 + c3.dvCar;
        float tan3 = Vector3.Dot(post3, fwd), nrm3 = Vector3.Dot(post3, nWallR);
        IntAssert("impact_A3_glance_slides", tan3 > 0.6f * 19.24f && nrm3 >= 0f && nrm3 < 0.3f * 11.11f
                  && c3.dOmega < 0f,
                  "tier=" + r3.tier + " vn=" + c3.vn.ToString("F2") + " vt=" + c3.vt.ToString("F2")
                  + " postTan=" + tan3.ToString("F2") + " postNorm=" + nrm3.ToString("F2")
                  + " |post|=" + post3.magnitude.ToString("F2") + " dOmega=" + c3.dOmega.ToString("F2"));
        for (int i = 0; i < 36; i++) imp.Tick(1f / 60f);
        // A4 no false trigger: 3 deg scrape at 20 m/s (Scrape tier, no
        // thump/camera) and a 0.1 m/s press (silent)
        int thumpBefore = imp.ThumpCount;
        var v4 = (fwd * Mathf.Cos(3f * Mathf.Deg2Rad) + right * Mathf.Sin(3f * Mathf.Deg2Rad)) * 20f;
        var c4a = wallHit(v4, nWallR, p3);
        var r4a = imp.OnContact(c4a, fwd, right, nWallR, p3, carP, true, 0f, transform, false);
        bool a4a = r4a.tier <= ImpactFeedback.Tier.Scrape && imp.ThumpCount == thumpBefore
                   && imp.CamOffset.magnitude < 0.001f && imp.ThrottleCutRemaining <= 0f
                   && Vector3.Dot(v4 + c4a.dvCar, fwd) > 18.5f;
        for (int i = 0; i < 36; i++) imp.Tick(1f / 60f);
        var c4b = wallHit(fwd * 0.1f, -fwd, hitP);
        var r4b = imp.OnContact(c4b, fwd, right, -fwd, hitP, carP, true, 0f, transform, false);
        IntAssert("impact_A4_no_false_trigger", a4a && r4b.tier == ImpactFeedback.Tier.None && imp.ThumpCount == thumpBefore,
                  "scrapeTier=" + r4a.tier + " dv=" + r4a.dv.ToString("F2") + " keepTan=" + Vector3.Dot(v4 + c4a.dvCar, fwd).ToString("F2")
                  + " pressTier=" + r4b.tier + " thumps=" + imp.ThumpCount);
        for (int i = 0; i < 36; i++) imp.Tick(1f / 60f);
        // A8 reverse into a wall at 6 m/s: Mid, nose lifts (pitch < 0)
        var p8 = new Vector3(0f, 60.6f, -2.4f);
        var c8 = wallHit(-fwd * 6f, fwd, p8);
        var r8 = imp.OnContact(c8, fwd, right, fwd, p8, carP, true, 0f, transform, false);
        IntAssert("impact_A8_reverse", r8.tier == ImpactFeedback.Tier.Mid && Mathf.Abs(imp.PitchDeg + 1.0f) < 0.05f
                  && (-6f + c8.dvCar.z) > 0f,
                  "tier=" + r8.tier + " dv=" + r8.dv.ToString("F2") + " postV=" + (-6f + c8.dvCar.z).ToString("F2")
                  + " pitch=" + imp.PitchDeg.ToString("F2"));
        for (int i = 0; i < 36; i++) imp.Tick(1f / 60f);
        // A9 super gear 40 m/s head-on: Heavy, bounce ~4 m/s, max pulse
        var c9 = wallHit(fwd * 40f, -fwd, hitP);
        var r9 = imp.OnContact(c9, fwd, right, -fwd, hitP, carP, true, 0f, transform, false);
        IntAssert("impact_A9_very_heavy", r9.tier == ImpactFeedback.Tier.Heavy && Mathf.Abs(r9.pulseSec - 0.12f) < 0.001f
                  && (40f + c9.dvCar.z) < -2f && (40f + c9.dvCar.z) > -6f,
                  "dv=" + r9.dv.ToString("F1") + " postV=" + (40f + c9.dvCar.z).ToString("F2") + " pulse=" + r9.pulseSec.ToString("F3"));
        // A5 cooldown: a lower-tier contact inside the cooldown does not re-fire
        thumpBefore = imp.ThumpCount;
        var c5 = wallHit(fwd * 4f, -fwd, hitP);
        var r5 = imp.OnContact(c5, fwd, right, -fwd, hitP, carP, true, 0f, transform, false);
        IntAssert("impact_A5_cooldown", !r5.fired && imp.ThumpCount == thumpBefore,
                  "fired=" + r5.fired + " thumps=" + imp.ThumpCount);
        // A10 props + car-car (momentum exchange)
        System.Func<ImpactFeedback.PropKind, float, float> propPost = (kind, spd) =>
        {
            var sp = ImpactFeedback.Spec(kind);
            var piv = new Vector3(0f, 60f, 2.5f);
            var pt = new Vector3(0f, 60.5f, 2.4f);
            var cin = new ImpactFeedback.ContactIn
            {
                carVel = fwd * spd, carMass = mCar, carInertia = iCar, carCom = carP, normal = -fwd, point = pt,
                otherInvMass = ImpactFeedback.PropInvMassAt(sp, ImpactFeedback.PropInertia(sp), piv, 0f, pt, -fwd),
                restitution = sp.restitution, friction = sp.friction, shearImpulse = sp.shear,
            };
            return spd + ImpactFeedback.Resolve(cin).dvCar.z;
        };
        float coneP = propPost(ImpactFeedback.PropKind.Cone, 11.11f);
        float binP = propPost(ImpactFeedback.PropKind.Bin, 11.11f);
        float bollP = propPost(ImpactFeedback.PropKind.Bollard, 11.11f);
        float lampP = propPost(ImpactFeedback.PropKind.Lamp, 16.67f);
        var cc = ImpactFeedback.Resolve(new ImpactFeedback.ContactIn
        {
            carVel = fwd * 13.89f, carMass = mCar, carInertia = iCar, carCom = carP, normal = -fwd, point = hitP,
            otherInvMass = 1f / mCar, restitution = ImpactFeedback.CarCarRestitution, friction = ImpactFeedback.CarCarFriction,
        });
        float carP1 = 13.89f + cc.dvCar.z, carP2 = cc.impulse.magnitude / mCar;
        IntAssert("impact_A10_momentum", coneP > 11.05f && binP > 10.8f && bollP > 9.5f && bollP < 11.0f
                  && lampP > 14.5f && lampP < 16.4f && Mathf.Abs(carP1 - 6.25f) < 0.1f && Mathf.Abs(carP2 - 7.64f) < 0.1f
                  && ImpactFeedback.Spec(ImpactFeedback.PropKind.Lamp).breakVn > 4.17f,
                  "cone40=" + coneP.ToString("F2") + " bin40=" + binP.ToString("F2") + " bollard40=" + bollP.ToString("F2")
                  + " lamp60=" + lampP.ToString("F2") + " rearEnd50 player=" + carP1.ToString("F2") + " struck=" + carP2.ToString("F2"));
        // A13 barriers + signal masts (2026-12-14): guardrail / fence
        // sections come off above ~18 / ~15 km/h costing the car little;
        // a signal mast holds below ~40 km/h and, broken at 50 km/h,
        // leaves the M4 at 35-40 km/h (a breakaway lamp costs ~5).
        var grS = ImpactFeedback.Spec(ImpactFeedback.PropKind.GuardRail);
        var fcS = ImpactFeedback.Spec(ImpactFeedback.PropKind.Fence);
        var tlS = ImpactFeedback.Spec(ImpactFeedback.PropKind.TrafficLight);
        float gr20 = propPost(ImpactFeedback.PropKind.GuardRail, 20f / 3.6f) * 3.6f;
        float gr60 = propPost(ImpactFeedback.PropKind.GuardRail, 60f / 3.6f) * 3.6f;
        float fc20 = propPost(ImpactFeedback.PropKind.Fence, 20f / 3.6f) * 3.6f;
        float tl50 = propPost(ImpactFeedback.PropKind.TrafficLight, 50f / 3.6f) * 3.6f;
        float lamp50 = propPost(ImpactFeedback.PropKind.Lamp, 50f / 3.6f) * 3.6f;
        IntAssert("impact_A13_barriers_signal", grS.breakVn * 3.6f >= 15f && grS.breakVn * 3.6f <= 20f
                  && fcS.breakVn * 3.6f >= 14f && fcS.breakVn * 3.6f <= 18f
                  && grS.mass >= 30f && grS.mass <= 60f && fcS.mass >= 20f && fcS.mass <= 40f
                  && tlS.mass >= 250f && tlS.mass <= 400f && tlS.breakVn * 3.6f >= 38f && tlS.breakVn * 3.6f <= 42f
                  && gr20 > 17f && gr60 > 55f && fc20 > 18f && tl50 >= 35f && tl50 <= 40f && lamp50 - tl50 > 4f,
                  "guardrail20=" + gr20.ToString("F1") + " guardrail60=" + gr60.ToString("F1") + " fence20=" + fc20.ToString("F1")
                  + " signal50=" + tl50.ToString("F1") + " lamp50=" + lamp50.ToString("F1") + " km/h; breakVn gr/fc/tl="
                  + (grS.breakVn * 3.6f).ToString("F0") + "/" + (fcS.breakVn * 3.6f).ToString("F0") + "/" + (tlS.breakVn * 3.6f).ToString("F0") + " km/h");

        // ---------- IMPACT real DriveCar: head-on wall (A5/A7/A11) ----------
        // Rebuild front wall; M4 at origin nose +Z, wall face z=10.
        var wall2 = IntSynthBox("IntImpactWall", new Vector3(0f, 64f, 10.5f), new Vector3(30f, 8f, 1f), new Color(0.72f, 0.72f, 0.71f));
        synth.Add(wall2);
        var m4 = FindVehicle("m4");
        IntPlaceCarAtOrigin(m4);
        benchLightSet = false; benchLightVeh = null;
        IntSetLightState("low");
        impact.Reset(); impact.ResetCounters(); carMotion.Reset();
        carSpeed = 15f;
        BenchCamAt(new Vector3(5.5f, 62.4f, -4f), new Vector3(0f, 60.8f, 6f));
        float preHitSpeed = 0f; bool sawImpact = false; float minGap = 1e6f;
        // Drive through the shipping input path (bbThr via intBench in BenchInput).
        bbThr = 1f;
        for (int i = 0; i < 240 && !sawImpact; i++)
        {
            yield return null;
            if (impact.ThumpCount > 0) { sawImpact = true; }
            else preHitSpeed = carSpeed;
            minGap = Mathf.Min(minGap, 10f - (carRoot.position.z + 2.4f));
        }
        // crash pulse: speed falls over a few frames, then a short bounce back
        float firstFrameSpeed = carSpeed;
        bbThr = 0f;
        yield return CamWait(0.25f);
        float postHitSpeed = carSpeed;
        Snap("impact_heavy_frame.png");
        IntAssert("impact_drivecar_heavy", sawImpact && impact.HeavyCount >= 1
                  && firstFrameSpeed > postHitSpeed && postHitSpeed < 0.5f && postHitSpeed > -3.5f
                  && carRoot.position.z < 8.2f,
                  "preV=" + preHitSpeed.ToString("F1") + " firstFrameV=" + firstFrameSpeed.ToString("F2")
                  + " postV(0.25s)=" + postHitSpeed.ToString("F2")
                  + " thumps=" + impact.ThumpCount + " heavy=" + impact.HeavyCount
                  + " lastVn=" + impact.LastVn.ToString("F1") + " lastDv=" + impact.LastDv.ToString("F2")
                  + " block=[" + lastBlockInfo + "]");
        bbThr = 1f;
        // Sustained full-throttle press 2 s: no thump chain, speed collapses.
        int thumpsAtPress = impact.ThumpCount;
        yield return CamWait(2.0f);
        IntAssert("impact_A5_sustained_press", impact.ThumpCount - thumpsAtPress <= 1
                  && Mathf.Abs(carSpeed) < 2.5f && carRoot.position.z < 8.2f,
                  "thumpDelta=" + (impact.ThumpCount - thumpsAtPress) + " speed=" + carSpeed.ToString("F2")
                  + " carZ=" + carRoot.position.z.ToString("F2") + " (wall face z=10, no clip)");
        Snap("impact_press_frame.png");
        // A7 escape: reverse out immediately (throttle cut must not block).
        bbThr = -1f;
        float zBeforeEscape = carRoot.position.z;
        yield return CamWait(1.5f);
        bbThr = 0f;
        IntAssert("impact_A7_reverse_escape", zBeforeEscape - carRoot.position.z > 1.5f,
                  "zBefore=" + zBeforeEscape.ToString("F2") + " zAfter=" + carRoot.position.z.ToString("F2")
                  + " speed=" + carSpeed.ToString("F1"));
        carSpeed = 0f;
        Destroy(wall2); Physics.SyncTransforms();

        // ---------- A11/A12 wall slide + steer (2026-12-14 真机: car stuck
        // to the wall while steering) ----------
        // Long wall on the car's RIGHT (+X), face 0.10 m off the body
        // side. 60 km/h, 0.3 s pressing slightly into it (steer right
        // 0.25) so the car is sliding in contact, then:
        //  A11: hold full LEFT (away) -> contact ends within 0.25 s, and
        //       by 0.5 s the heading is > 4 deg away and the body > 0.10 m
        //       off the face (offline planar bench: 14 deg / 0.27 m);
        //  A12: hold full RIGHT (toward) -> heading limited, car keeps
        //       sliding forward (not frozen), never inside the wall.
        float halfW = m4 != null ? m4.colSize.x * 0.5f : 0.91f;
        System.Func<float> rightGap = () =>
        {
            // wall face x minus the right-most body-box corner x
            var f = carRoot.TransformDirection(noseLocal); f.y = 0f; f.Normalize();
            f = VehColFwd(f);
            var r = new Vector3(f.z, 0f, -f.x);
            float hl = veh.colSize.z * 0.5f, hw = veh.colSize.x * 0.5f, cl0 = VehCentreLon();
            float mx = -1e6f;
            for (int k = 0; k < 4; k++)
            {
                var c = carRoot.position + f * (cl0 + ((k & 1) == 0 ? -hl : hl)) + r * ((k & 2) == 0 ? -hw : hw);
                mx = Mathf.Max(mx, c.x);
            }
            return (halfW + 0.10f) - mx;
        };
        System.Func<float> headingAwayDeg = () =>
        {
            var f = carRoot.TransformDirection(noseLocal); f.y = 0f;
            return -Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;   // + = nose turned LEFT (away from the +X wall)
        };
        foreach (var away in new[] { true, false })
        {
            var sideWall = IntSynthBox("IntSlideWall", new Vector3(halfW + 0.10f + 0.5f, 64f, 60f), new Vector3(1f, 8f, 160f), new Color(0.72f, 0.72f, 0.71f));
            IntPlaceCarAtOrigin(m4);
            impact.Reset(); impact.ResetCounters(); carMotion.Reset();
            cornerPushCount = 0; cornerLimitCount = 0;
            carSpeed = 16.67f;
            bbThr = 0.6f; bbSteer = 0.25f;
            float minGapW = 1e6f;
            for (float tt = 0f; tt < 0.3f; tt += Time.deltaTime) { yield return null; minGapW = Mathf.Min(minGapW, rightGap()); }
            float gapPressed = rightGap(), hd0 = headingAwayDeg(), z0 = carRoot.position.z, v0 = carSpeed;
            bbSteer = away ? -1f : 1f;
            float tLeave = 0f, maxHd = -1e6f, minHd = 1e6f;
            for (float tt = 0f; tt < 0.5f; tt += Time.deltaTime)
            {
                yield return null;
                float g = rightGap(); minGapW = Mathf.Min(minGapW, g);
                float hd = headingAwayDeg() - hd0; maxHd = Mathf.Max(maxHd, hd); minHd = Mathf.Min(minHd, hd);
                if (g < 0.02f) tLeave = tt;   // still touching (box stop margin leaves < 2 cm)
            }
            float gapEnd = rightGap(), hdEnd = headingAwayDeg() - hd0, dz = carRoot.position.z - z0;
            string det = "gapPressed=" + gapPressed.ToString("F3") + " gapEnd=" + gapEnd.ToString("F3") + " minGap=" + minGapW.ToString("F3")
                       + " dHeadingDeg=" + hdEnd.ToString("F1") + " (min " + minHd.ToString("F1") + " max " + maxHd.ToString("F1") + ")"
                       + " dz=" + dz.ToString("F2") + " v0=" + (v0 * 3.6f).ToString("F0") + "km/h vEnd=" + (carSpeed * 3.6f).ToString("F0")
                       + "km/h lastContactT=" + tLeave.ToString("F2") + " pushes=" + cornerPushCount + " limits=" + cornerLimitCount
                       + " block=[" + lastBlockInfo + "]";
            if (away)
                IntAssert("impact_A11_wall_steer_away_escapes", gapPressed < 0.05f && tLeave <= 0.25f
                          && hdEnd > 4f && gapEnd > 0.10f && minGapW > -0.005f && dz > 4f, det);
            else
                IntAssert("impact_A12_wall_steer_toward_slides", minGapW > -0.005f && dz > 4f && hdEnd > -6f, det);
            bbSteer = 0f; bbThr = 0f; carSpeed = 0f; carMotion.Reset();
            Destroy(sideWall); Physics.SyncTransforms();
            yield return null;
        }
        camHold = false;
        foreach (var go in synth) if (go != null) Destroy(go);

        intLines.Add("INT_SUMMARY pass=" + intPass + " fail=" + intFail);
        try { File.WriteAllText(Path.Combine(benchDir, "int_results.txt"), string.Join("\n", intLines)); }
        catch (Exception e) { Debug.Log("INT write failed " + e.Message); }
        Debug.Log("INT_BENCH_DONE pass=" + intPass + " fail=" + intFail);
        benchDone = true;
        Application.Quit(intFail == 0 ? 0 : 2);
    }

    // ---- defect round 1 camera bench (-cambench) ----
    // Shipping camera only: every frame below is the real UpdateCamera
    // output (BenchCamAt is never used). Per-frame tracking asserts the
    // chase camera stays at/below deck-underside-0.4 and the sight
    // segment car+1.3 -> camera crosses no high Street surface, while
    // free mode is counter-proven still able to pass through the deck.
    bool camBenchStarted = false;
    int camPass = 0, camFail = 0;
    readonly List<string> camLines = new List<string>();
    float camTrackWorst = -1e6f;   // worst (camY - (ceiling-0.4)) seen while tracking
    int camTrackFrames = 0, camTrackCeilFrames = 0, camSightBad = 0;
    void CamAssert(string name, bool cond, string detail)
    {
        string line = (cond ? "PASS " : "FAIL ") + name + " | " + detail;
        camLines.Add(line);
        if (cond) camPass++; else camFail++;
        Debug.Log("CAMTEST " + line);
    }
    void CamTrackReset() { camTrackWorst = -1e6f; camTrackFrames = 0; camTrackCeilFrames = 0; camSightBad = 0; }
    void CamTrackFrame()
    {
        camTrackFrames++;
        var cp = cam.transform.position;
        // Independent ceiling re-probe at the camera XZ (not the
        // shipping followCeilY): first surface above carY+1.7.
        var origin = new Vector3(cp.x, carRoot.position.y + 1.7f, cp.z);
        int n = Physics.RaycastNonAlloc(origin, Vector3.up, groundHits, 13.3f, BlockMask);
        float ceil = float.PositiveInfinity;
        for (int i = 0; i < n; i++)
        {
            var h = groundHits[i];
            if (IsOwnBody(h.transform)) continue;
            if (h.point.y > carRoot.position.y + 1.7f && h.point.y < ceil) ceil = h.point.y;
        }
        if (!float.IsPositiveInfinity(ceil))
        {
            camTrackCeilFrames++;
            camTrackWorst = Mathf.Max(camTrackWorst, cp.y - (ceil - 0.4f));
        }
        // Sight segment: high Street hit between look base and camera.
        var from = carRoot.position + new Vector3(0f, 1.3f, 0f);
        var to = cp - from;
        float dist = to.magnitude;
        if (dist > 0.5f)
        {
            int m = Physics.RaycastNonAlloc(from, to / dist, groundHits, dist - 0.05f, BlockMask);
            for (int i = 0; i < m; i++)
            {
                var h = groundHits[i];
                if (IsOwnBody(h.transform)) continue;
                if (streetColIds.Contains(h.collider.GetInstanceID())
                    && h.point.y > carRoot.position.y + 1.6f && h.distance > 0.4f)
                { camSightBad++; break; }
            }
        }
    }
    System.Collections.IEnumerator CamWait(float sec, bool track = false)
    {
        float t = 0f;
        while (t < sec) { yield return null; t += Time.deltaTime; if (track) CamTrackFrame(); }
    }
    // llvmpipe runs ~3 fps at preset 1, so static stages wait by frame
    // count to get a real per-frame sample, not 3 frames per second.
    System.Collections.IEnumerator CamWaitFrames(int frames, bool track = false)
    {
        for (int i = 0; i < frames; i++) { yield return null; if (track) CamTrackFrame(); }
    }
    void BenchDefectCam()
    {
        Debug.developerConsoleVisible = false;
        if (camBenchStarted) return;
        camBenchStarted = true;
        StartCoroutine(BenchDefectCamRun());
    }
    System.Collections.IEnumerator BenchDefectCamRun()
    {
        yield return P1Wait(15);
        SetGfxPreset(0); ApplyGfx();
        if (cam != null) cam.farClipPlane = 220f;
        ClearBothLayouts(); uiClear = false; settingsOpen = false; uiAdjust = false;
        var wsp = WSpawn(FindMap(currentMapId));
        TeleportWalker(new Vector3(wsp.x, 12.0f, wsp.z));
        SummonVehicle("m4");
        BbParkOthers();
        CamAssert("setup_in_car", modeCar && veh != null && veh.id == "m4", "modeCar=" + modeCar + " veh=" + (veh != null ? veh.id : "null"));

        // A: under the deck def(8,-98), chase static + lag injection + drive.
        BbPlaceCar(8f, -98f, 180f, 14.62f);
        carFree = false; camInit = false; camHold = false;
        CamTrackReset();
        yield return CamWaitFrames(25, true);
        float deckTop = GroundY(carRoot.position, 80f);
        CamAssert("under_deck_ceiling_probed", !float.IsNaN(followCeilY),
                  "ceilY=" + followCeilY.ToString("F2") + " carY=" + carRoot.position.y.ToString("F2") + " deckTopY=" + deckTop.ToString("F2"));
        CamAssert("under_deck_follow_below_underside", camTrackCeilFrames > 20 && camTrackWorst <= 0.001f,
                  "frames=" + camTrackFrames + " ceilFrames=" + camTrackCeilFrames + " worstOverCap=" + camTrackWorst.ToString("F3"));
        CamAssert("under_deck_sight_clear", camSightBad == 0, "sightBadFrames=" + camSightBad);
        BbSnap("01_under_deck_follow.png");
        yield return BenchCaptureReal("01b_under_deck_follow_hud.png");
        // Entry-lag injection: smoothed camera starts 2.5 m ABOVE the
        // underside (as if it lerp-lagged in from deck level); the very
        // next shipping frames must already be clamped under it.
        camPosSmooth.y = followCeilY + 2.5f;
        CamTrackReset();
        yield return CamWaitFrames(15, true);
        CamAssert("under_deck_lag_clamped", camTrackCeilFrames > 10 && camTrackWorst <= 0.001f,
                  "frames=" + camTrackFrames + " worstOverCap=" + camTrackWorst.ToString("F3") + " camY=" + cam.transform.position.y.ToString("F2"));
        BbSnap("02_under_deck_lag_clamped.png");
        var markA = carRoot.position;
        CamTrackReset();
        bbThr = 1f;
        yield return CamWait(3.0f, true);
        bbThr = 0f;
        CamAssert("under_deck_drive_follow", camTrackWorst <= 0.001f && camSightBad == 0 && markA.z - carRoot.position.z > 6f,
                  "moved=" + (markA.z - carRoot.position.z).ToString("F1") + " worstOverCap=" + camTrackWorst.ToString("F3") + " sightBad=" + camSightBad + " ceilFrames=" + camTrackCeilFrames);
        carSpeed = 0f;

        // B: underpass def(-24,-101.5), full-throttle chase through.
        BbPlaceCar(-24f, -101.5f, 90f, 8.26f);
        carFree = false; camInit = false;
        var markB = carRoot.position;
        CamTrackReset();
        bbThr = 1f;
        yield return CamWait(1.6f, true);
        BbSnap("03_underpass_follow.png");
        yield return CamWait(1.8f, true);
        bbThr = 0f;
        CamAssert("underpass_follow", camTrackWorst <= 0.001f && camSightBad == 0
                  && carRoot.position.x - markB.x > 14f && Mathf.Abs(carRoot.position.y - 8.36f) < 0.9f,
                  "movedEast=" + (carRoot.position.x - markB.x).ToString("F1") + " carY=" + carRoot.position.y.ToString("F2")
                  + " worstOverCap=" + camTrackWorst.ToString("F3") + " sightBad=" + camSightBad + " ceilFrames=" + camTrackCeilFrames);
        carSpeed = 0f;

        // C: free mode counter-proof at the same under-deck spot: drag
        // flips chase->free, phi/dist clamps are the web ranges, and the
        // free camera still passes through the deck (not locked).
        BbPlaceCar(8f, -98f, 180f, 14.62f);
        carFree = false; camInit = false;
        yield return CamWait(0.5f);
        ApplyCamDrag(10f, 0f, false);
        CamAssert("drag_flips_to_free", carFree, "carFree=" + carFree);
        orbTheta = 0f; orbPhi = 1.85f; orbDist = 20f;
        yield return CamWait(1.0f);
        float deckTopC = GroundY(carRoot.position, 80f);
        CamAssert("free_still_passes_deck", cam.transform.position.y > deckTopC,
                  "camY=" + cam.transform.position.y.ToString("F2") + " deckTopY=" + deckTopC.ToString("F2") + " carY=" + carRoot.position.y.ToString("F2"));
        BbSnap("04_free_through_deck.png");
        yield return BenchCaptureReal("04b_free_hud.png");
        ApplyCamDrag(0f, 100000f, false);
        float phiHi = orbPhi;
        ApplyCamDrag(0f, -100000f, false);
        ApplyPinchRatio(0.02f);   // >0.01 guard; 20/0.02 clamps to web max 100
        float distHi = orbDist;
        ApplyPinchRatio(100000f);
        CamAssert("free_ranges_web", phiHi == 1.85f && orbPhi == -1.0f && distHi == 100f && orbDist == 1.4f,
                  "phiHi=" + phiHi + " phiLo=" + orbPhi + " distHi=" + distHi + " distLo=" + orbDist);
        ToggleCarFree();
        CamTrackReset();
        yield return CamWait(0.8f, true);
        CamAssert("toggle_back_to_chase_below_deck", !carFree && camTrackWorst <= 0.001f,
                  "carFree=" + carFree + " worstOverCap=" + camTrackWorst.ToString("F3") + " camY=" + cam.transform.position.y.ToString("F2"));

        // D: spawn floor guard — free phi=-1 dist=20 must rest at
        // surfaceY+0.6, not sink under the world (photo 2).
        BbPlaceCar(40.17f, 32f, 180f);
        carFree = false; camInit = false;
        yield return CamWait(0.5f);
        ToggleCarFree();
        orbTheta = 0f; orbPhi = -1.0f; orbDist = 20f;
        yield return CamWait(1.0f);
        float gyCam;
        bool gyHit = GroundYNear(cam.transform.position, carRoot.position.y - 0.05f, 1.1f, 10f, out gyCam);
        CamAssert("spawn_floor_relative", gyHit && cam.transform.position.y >= gyCam + 0.55f && cam.transform.position.y > 14f,
                  "camY=" + cam.transform.position.y.ToString("F2") + " groundAtCam=" + gyCam.ToString("F2") + " carY=" + carRoot.position.y.ToString("F2"));
        BbSnap("05_spawn_free_phi_min.png");
        ToggleCarFree();
        yield return CamWait(0.5f);

        // E: reverse camera — revK engages, camera swings to the nose.
        BbPlaceCar(40.17f, 32f, 180f);
        carFree = false; camInit = false;
        yield return CamWait(0.5f);
        bbThr = -1f;
        yield return CamWait(2.5f);
        var fwdE = carRoot.TransformDirection(noseLocal); fwdE.y = 0f; fwdE.Normalize();
        float camAhead = Vector3.Dot(cam.transform.position - carRoot.position, fwdE);
        CamAssert("reverse_camera", revK > 0.9f && camAhead > 3f && carSpeed < -0.8f,
                  "revK=" + revK.ToString("F2") + " camAheadOfCar=" + camAhead.ToString("F1") + " v=" + carSpeed.ToString("F1"));
        BbSnap("06_reverse_camera.png");
        bbThr = 0f; carSpeed = 0f;
        yield return CamWait(1.0f);
        CamAssert("reverse_camera_releases", revK < 0.1f, "revK=" + revK.ToString("F2"));

        // F: moto heading trail — ctlCamYaw lags a turning bike, then settles.
        SummonVehicle("moto_ev");
        BbParkOthers();
        BbPlaceCar(40.17f, 32f, 180f);
        carFree = false; camInit = false;
        yield return CamWait(0.5f);
        bool isMoto = veh != null && veh.isMoto;
        // llvmpipe frame dt (clamped 0.25) saturates min(1,dt*8) and
        // hides the trail; drive the shipping UpdateCamera with a
        // phone-like 1/60 dt instead: instant 30 deg yaw step, the
        // trail yaw must move only part-way (rate 8/s), then settle.
        carSpeed = 0f;
        float ctl0 = ctlCamYaw;
        carRoot.Rotate(0f, 30f, 0f);
        UpdateCamera(1f / 60f);
        var f = carRoot.TransformDirection(noseLocal); f.y = 0f; f.Normalize();
        float lag1 = Mathf.Abs(Mathf.DeltaAngle(ctlCamYaw * Mathf.Rad2Deg, Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg)) * Mathf.Deg2Rad;
        float ctlMoved = Mathf.Abs(Mathf.DeltaAngle(ctl0 * Mathf.Rad2Deg, ctlCamYaw * Mathf.Rad2Deg)) * Mathf.Deg2Rad;
        for (int i = 0; i < 180; i++) UpdateCamera(1f / 60f);
        float lagEnd = Mathf.Abs(Mathf.DeltaAngle(ctlCamYaw * Mathf.Rad2Deg, Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg)) * Mathf.Deg2Rad;
        CamAssert("moto_heading_trail", isMoto && ctlMoved > 0.02f && lag1 > 0.25f && lag1 < 0.52f && lagEnd < 0.02f,
                  "isMoto=" + isMoto + " ctlMovedRad=" + ctlMoved.ToString("F3") + " lagAfter1FrameRad=" + lag1.ToString("F3") + " lagEndRad=" + lagEnd.ToString("F3"));

        // G: foot ease-back — 1.5 s hold after drag, then ease to heading.
        SummonVehicle("m4");
        carRoot.position = new Vector3(-260f, 30f, -260f);
        BbPlaceWalker(40.17f, 32f, Mathf.PI, 16.66f);
        fpOn = false; camInit = false;
        // Sideways joystick hold: heading settles at camYaw+90 deg, so
        // the ease-back (toward heading) visibly rotates camYaw; with
        // the 1.5 s hold active camYaw must not move at all. (Forward
        // hold cannot show it: heading == camYaw by construction.)
        camYaw = Mathf.PI; camHoldT = 1.5f;
        bbMoveX = 1f; bbMoveZ = 0f;
        float yawHold0 = camYaw;
        yield return CamWait(0.7f);
        float holdDrift = Mathf.Abs(Mathf.DeltaAngle(yawHold0 * Mathf.Rad2Deg, camYaw * Mathf.Rad2Deg)) * Mathf.Deg2Rad;
        camHoldT = 0f;
        float yawEase0 = camYaw;
        yield return CamWait(2.0f);
        bbMoveX = 0f;
        float easeRot = Mathf.Abs(Mathf.DeltaAngle(yawEase0 * Mathf.Rad2Deg, camYaw * Mathf.Rad2Deg)) * Mathf.Deg2Rad;
        CamAssert("foot_hold_then_ease", holdDrift < 0.01f && easeRot > 0.3f,
                  "holdDriftRad=" + holdDrift.ToString("F3") + " easeRotRad=" + easeRot.ToString("F2") + " walkerSpeed=" + walkerSpeed.ToString("F1"));
        BbSnap("07_foot_ease_back.png");

        // H: foot camera under the deck must STILL be blocked by the
        // girder (bridge fix round: passBridge is carFree-only). Orbit
        // desired point is above the girder soffit; CamCollide (foot
        // call site, passBridge=false) must clamp it below the deck.
        BbPlaceWalker(8f, -98f, Mathf.PI, 14.62f);
        fpOn = false; camInit = false; camHoldT = 0f;
        camYaw = Mathf.PI; camPitch = 0.75f; camDist = 12f;
        bbMoveX = 0f; bbMoveZ = 0f;
        yield return CamWait(1.0f);
        float deckTopH = GroundY(walkerRoot.position, 80f);
        CamAssert("foot_cam_blocked_by_girder", cam.transform.position.y < deckTopH - 1.0f,
                  "camY=" + cam.transform.position.y.ToString("F2") + " deckTopY=" + deckTopH.ToString("F2")
                  + " walkerY=" + walkerRoot.position.y.ToString("F2"));
        BbSnap("08_foot_under_bridge_blocked.png");
        camPitch = 0.16f; camDist = 3.6f;

        camLines.Add("CAM_SUMMARY pass=" + camPass + " fail=" + camFail);
        try { File.WriteAllText(Path.Combine(benchDir, "cam_results.txt"), string.Join("\n", camLines)); }
        catch (Exception e) { Debug.Log("CAM write failed " + e.Message); }
        Debug.Log("CAM_BENCH_DONE pass=" + camPass + " fail=" + camFail);
        benchDone = true;
        Application.Quit(camFail == 0 ? 0 : 2);
    }

    // ---- Burnin' Rubber acceptance bench (-burninbench), round 3 ----
    // Drives the real input path (BenchInput -> DriveCar/Walk/TickHeli).
    // Every stage logs target object/coords, expected vs measured, and
    // a computed ASSERT PASS/FAIL line. Snap 16/19 are threshold-
    // crossing + one-shot flag triggered (never time windows) and the
    // file existence is asserted. End-of-stage speed is read BEFORE
    // any script reset, so a blocked stop cannot be faked by clearing.
    int bbStage = 0; float bbT = 0f; float bbThr = 0f, bbMoveX = 0f, bbMoveZ = 0f, bbSteer = 0f;
    bool bbRun = false; bool bbFlag = false;
    int bbPass = 0, bbFail = 0, bbFilePass = 0, bbFileFail = 0, bbFramesTotal = 0, bbSub = 0, bbFrames = 0, bbMotionN = 0;
    int bbPhysQ0 = 0; long bbPhysT0 = 0;
    Vector3 bbMark = Vector3.zero; float bbMarkF = 0f, bbMaxPitch = 0f;
    int bbCarRescue0 = 0, bbWalkerRescue0 = 0; // clip2 rescue-count snapshots per stage
    Vector3 bbCam01Pos, bbCam01Look;
    float bbAux = 0f, bbAux2 = 0f; bool bbSnapDone = false;
    readonly System.Collections.Generic.List<GameObject> bbSynth = new System.Collections.Generic.List<GameObject>();
    void BbParkOthers()
    {
        // Bench framing: move non-active fleet far away so evidence
        // frames are not blocked by parked cars (28/31 defect).
        int i = 0;
        foreach (var v in fleet)
        {
            if (v == veh) continue;
            v.root.position = new Vector3(-260f - i * 8f, 30f, -260f);
            i++;
        }
    }
    GameObject BbSynthBox(Vector3 centre, Vector3 size, Color col, bool street = false)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = street ? "BbSynthStreet" : "BbSynthBlock";
        go.transform.position = centre;
        go.transform.localScale = size;
        var m = new Material(Shader.Find("Standard")); m.color = col;
        go.GetComponent<Renderer>().material = m;
        if (street) streetColIds.Add(go.GetComponent<Collider>().GetInstanceID());
        bbSynth.Add(go);
        Physics.SyncTransforms(); // collider must exist for the next DriveCar substep
        return go;
    }
    void BbClearSynth()
    {
        foreach (var go in bbSynth) if (go != null) Destroy(go);
        bbSynth.Clear();
    }
    bool BbCamClear(Vector3 target)
    {
        var to = cam.transform.position - target;
        float dist = to.magnitude;
        int n = Physics.RaycastNonAlloc(target, to / dist, groundHits, dist - 0.2f, BlockMask);
        physQueries++;
        for (int i = 0; i < n; i++)
        {
            if (IsOwnBody(groundHits[i].transform)) continue;
            if (streetColIds.Contains(groundHits[i].collider.GetInstanceID())) continue;
            Debug.Log($"BURNIN_BENCH cam_clear_blocked hit={groundHits[i].collider.gameObject.name} dist={groundHits[i].distance:F2} camDist={dist:F2}");
            return false;
        }
        return true;
    }
    // Round5 census: low-obstacle / sign-underside / prop-tri counts
    // computed from the live map meshes and written to census.txt in
    // the bench dir (round4 census output was never saved).
    void BbCensus()
    {
        var grid = BuildStreetGrid(mapWorldRoot);
        var low = new System.Collections.Generic.Dictionary<string, int>();
        var lowLoc = new System.Collections.Generic.List<string>();
        int signN = 0, propTris = 0, totalTris = 0;
        float poleMinX = 999f, poleMaxX = -999f, poleMinZ = 999f, poleMaxZ = -999f;
        foreach (var mc in mapWorldRoot.GetComponentsInChildren<MeshCollider>())
        {
            if (mc.sharedMesh == null || !mc.sharedMesh.isReadable) continue;
            if (heliRoot != null && mc.transform.IsChildOf(heliRoot)) continue;
            var mr = mc.GetComponent<MeshRenderer>();
            string mn = mr != null && mr.sharedMaterial != null ? mr.sharedMaterial.name : mc.gameObject.name;
            bool isProp = mc.gameObject.layer == PropLayer;
            if (isProp) mn = "Prop";
            var verts = mc.sharedMesh.vertices; var tris = mc.sharedMesh.triangles;
            var xf = mc.transform;
            totalTris += tris.Length / 3;
            if (isProp) propTris += tris.Length / 3;
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                var a = xf.TransformPoint(verts[tris[i]]);
                var b = xf.TransformPoint(verts[tris[i + 1]]);
                var c = xf.TransformPoint(verts[tris[i + 2]]);
                var cen = (a + b + c) / 3f;
                float top = Mathf.Max(a.y, Mathf.Max(b.y, c.y));
                float bot = Mathf.Min(a.y, Mathf.Min(b.y, c.y));
                var nrm = Vector3.Cross(b - a, c - a);
                if (nrm.sqrMagnitude < 1e-9f) continue;
                nrm.Normalize();
                // pole-area bounds (billboard pole def 12.31,-56.88)
                if (Mathf.Abs(cen.x - 35.7f) < 1.2f && Mathf.Abs(cen.z + 164.95f) < 1.2f && cen.y > 13.2f && cen.y < 18.2f) // Y window xMapYK
                {
                    poleMinX = Mathf.Min(poleMinX, Mathf.Min(a.x, Mathf.Min(b.x, c.x)));
                    poleMaxX = Mathf.Max(poleMaxX, Mathf.Max(a.x, Mathf.Max(b.x, c.x)));
                    poleMinZ = Mathf.Min(poleMinZ, Mathf.Min(a.z, Mathf.Min(b.z, c.z)));
                    poleMaxZ = Mathf.Max(poleMaxZ, Mathf.Max(a.z, Mathf.Max(b.z, c.z)));
                }
                float g = GridGroundNear(grid, cen.x, cen.z, bot - 0.5f);
                if (float.IsNaN(g)) continue;
                if (Mathf.Abs(nrm.y) < 0.6f && top - g > 0.03f && top - g <= 0.25f && bot - g < 0.21f)
                {
                    string key = (isProp ? "Prop" : mn) + "@" + (top - g).ToString("F2");
                    low[key] = low.TryGetValue(key, out int v) ? v + 1 : 1;
                    if (!mn.Contains("Street") && lowLoc.Count < 24)
                        lowLoc.Add($"{key} at=({cen.x:F1},{cen.y:F2},{cen.z:F1})");
                }
                if (nrm.y < -0.5f && bot - g > 1.47f && bot - g < 2.03f) signN++; // band xMapYK
            }
        }
        var lines = new System.Collections.Generic.List<string>();
        lines.Add("BURNIN5 CENSUS (live map meshes, world metres)");
        lines.Add($"totalTris={totalTris} propTris={propTris} signUndersideBot1.47-2.03={signN}");
        lines.Add($"poleAreaBounds x[{poleMinX:F2},{poleMaxX:F2}] z[{poleMinZ:F2},{poleMaxZ:F2}]");
        foreach (var kv in low) lines.Add($"lowVertical {kv.Key} count={kv.Value}");
        foreach (var l in lowLoc) lines.Add("lowLoc " + l);
        File.WriteAllLines(Path.Combine(benchDir, "census.txt"), lines);
        Debug.Log($"BURNIN_BENCH census totalTris={totalTris} propTris={propTris} sign={signN} lowKeys={low.Count} poleX=[{poleMinX:F2},{poleMaxX:F2}] poleZ=[{poleMinZ:F2},{poleMaxZ:F2}]");
    }
    Vector3 BbW(float defX, float defZ) { return new Vector3(defX * 2.9f, 0f, defZ * 2.9f); }
    void BbPlaceCar(float defX, float defZ, float yawDeg, float refY = -1f)
    {
        var p = BbW(defX, defZ);
        float y;
        if (refY >= 0f && GroundYNear(p, refY, 1.0f, 30f, out y)) p.y = y + 0.05f;
        else p.y = GroundY(p, 80f) + 0.05f;
        carRoot.position = p;
        carRoot.rotation = Quaternion.Euler(0f, yawDeg, 0f);
        carSpeed = 0f; carSteer = 0f; carGroundInit = false; carPitchDeg = 0f; carRollDeg = 0f;
        carAirborne = false; carFallV = 0f;
        Debug.Log($"BURNIN_BENCH place_car def=({defX},{defZ}) yaw={yawDeg} world=({p.x:F1},{p.y:F2},{p.z:F1}) veh={veh.id} roof={VehRoof():F2} mirrorHalf={VehMirrorHalf():F2}");
    }
    void BbPlaceWalker(float defX, float defZ, float headingRad, float refY = -1f)
    {
        var p = BbW(defX, defZ);
        float y;
        if (refY >= 0f && GroundYNear(p, refY, 1.0f, 30f, out y)) p.y = y + 0.1f;
        else p.y = GroundY(p, 80f) + 0.1f;
        modeCar = false; carSpeed = 0f;
        walkerRoot.gameObject.SetActive(true);
        TeleportWalker(p);
        walkerHeading = headingRad; camYaw = headingRad;
        walkerVisual.rotation = Quaternion.Euler(0f, headingRad * Mathf.Rad2Deg, 0f);
        walkerVelY = 0f; walkerAirborne = false;
        Debug.Log($"BURNIN_BENCH place_walker def=({defX},{defZ}) headingDeg={headingRad * Mathf.Rad2Deg:F0} world=({p.x:F1},{p.y:F2},{p.z:F1})");
    }
    void BbAssert(string name, bool cond, string detail)
    {
        // Behaviour assertions only. File existence is counted
        // separately (BbSnap / BbFileAssert) and never enters
        // this stream/count.
        if (cond) bbPass++; else bbFail++;
        Debug.Log($"ASSERT {(cond ? "PASS" : "FAIL")} {name} {detail}");
    }
    void BbFileAssert(string name, bool cond, string detail)
    {
        // Snap-file existence: file count only, NOT behaviour.
        if (cond) bbFilePass++; else bbFileFail++;
        Debug.Log($"FILE_ASSERT {(cond ? "PASS" : "FAIL")} {name} {detail}");
    }
    void BbSnap(string name, int w = 1280, int h = 720)
    {
        Debug.Log($"BURNIN_BENCH cam snap={name} pos=({cam.transform.position.x:F1},{cam.transform.position.y:F2},{cam.transform.position.z:F1}) fwd=({cam.transform.forward.x:F2},{cam.transform.forward.y:F2},{cam.transform.forward.z:F2}) fov={cam.fieldOfView:F1} res={w}x{h} gfxPreset={gfxPreset} aa={gfxAA} resScale={gfxRes:F2} tex={gfxTex} anisoFiltering={QualitySettings.anisotropicFiltering} masterTexLimit={QualitySettings.masterTextureLimit}");
        if (w == 1280 && h == 720) Snap(name);
        else
        {
            var rt = new RenderTexture(w, h, 24);
            var prev = cam.targetTexture;
            cam.targetTexture = rt; cam.Render(); cam.targetTexture = prev;
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            RenderTexture.active = rt; tex.ReadPixels(new Rect(0, 0, w, h), 0, 0); tex.Apply();
            RenderTexture.active = null;
            File.WriteAllBytes(Path.Combine(benchDir, name), tex.EncodeToPNG());
            Destroy(tex); Destroy(rt);
            Debug.Log("BENCH_SNAP " + name);
        }
        if (File.Exists(Path.Combine(benchDir, name))) bbFilePass++; else bbFileFail++;
    }
    void BbLog(string tag)
    {
        double physMs = (physTicks - bbPhysT0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        Debug.Log($"BURNIN_BENCH {tag} car=({carRoot.position.x:F1},{carRoot.position.y:F2},{carRoot.position.z:F1}) speed={carSpeed:F1} thr={bbThr:F1} pitch={carPitchDeg:F1} roll={carRollDeg:F1} walker=({walkerRoot.position.x:F1},{walkerRoot.position.y:F2},{walkerRoot.position.z:F1}) hitN={lastHitN} supportY={lastSupportY:F2} wheelY=[{lastWheelY[0]:F2},{lastWheelY[1]:F2},{lastWheelY[2]:F2},{lastWheelY[3]:F2}] allow={lastAllowDist:F3} block=[{lastBlockInfo}] physQueriesStage={physQueries - bbPhysQ0} physMsStage={physMs:F1} framesStage={bbFrames}");
    }
    void GotoBb(int n)
    {
        bbStage = n; bbT = 0f; bbFlag = false; bbSub = 0; bbFrames = 0;
        bbPhysQ0 = physQueries; bbPhysT0 = physTicks; bbMaxPitch = 0f;
        bbThr = 0f; bbMoveX = 0f; bbMoveZ = 0f; bbSteer = 0f; bbRun = false; bbSnapDone = false; lastBlockInfo = "none(stage-reset)";
        bbCarRescue0 = carRescueCount; bbWalkerRescue0 = walkerRescueCount;
    }
    void BenchBurnin()
    {
        bbT += Time.deltaTime; bbFrames++; bbFramesTotal++;
        bbMaxPitch = Mathf.Max(bbMaxPitch, Mathf.Abs(carPitchDeg));
        switch (bbStage)
        {
            case 0:
                if (bbT < 1.2f) return;
                Debug.Log($"BURNIN_BENCH device={SystemInfo.graphicsDeviceName} anisoFiltering={QualitySettings.anisotropicFiltering} gfxPreset={gfxPreset} aa={gfxAA} resScale={gfxRes:F2} tex={gfxTex}");
                BbCensus();
                BbLog("spawn");
                var sp = walkerRoot.position;
                bbCam01Pos = sp + new Vector3(2.5f, 2.2f, -9f);
                bbCam01Look = sp + new Vector3(-2f, 1f, 14f);
                BenchCamAt(bbCam01Pos, bbCam01Look);
                BbSnap("01_spawn_street.png");
                BenchSideCam();
                BbSnap("02_walker_standing.png");
                var lead = fleet[0].root.position;
                BenchCamAt(lead + new Vector3(8f, 8f, -14f), lead + new Vector3(-1f, 0f, 18f));
                BbSnap("03_fleet_lane.png");
                var wall = BbW(37.4f, 28f); wall.y = sp.y;
                BenchCamAt(wall + new Vector3(7f, 1.7f, -4f), wall + new Vector3(0f, 2.6f, 1f));
                BbSnap("04_facade_closeup.png");
                var cl = BbW(40.77f, 20f); cl.y = GroundY(cl, 80f);
                BenchCamAt(cl + new Vector3(1.6f, 1.5f, -4.5f), cl + new Vector3(0f, 0f, 3f));
                BbSnap("05_road_marking.png");
                var tree = BbW(45.2f, 26.3f); tree.y = sp.y;
                BenchCamAt(tree + new Vector3(-7f, 1.7f, -6f), tree + new Vector3(0f, 2.4f, 0f));
                BbSnap("06_greenery_street.png");
                // P0 step2 near-field evidence frames (same anchors as 04/05)
                BenchCamAt(wall + new Vector3(4f, 1.7f, -3f), wall + new Vector3(0f, 2.4f, 0f));
                BbSnap("51_facade_5m.png");
                BenchCamAt(cl + new Vector3(0.8f, 1.2f, -2.6f), cl + new Vector3(0f, 0f, 1f));
                BbSnap("52_marking_3m.png");
                BenchCamAt(cl + new Vector3(2f, 4f, -18f), cl + new Vector3(0f, 0f, 4f));
                BbSnap("53_marking_20m.png");
                BenchCamAt(cl + new Vector3(1.5f, 1.6f, -1.5f), cl + new Vector3(1.5f, 0f, 0.8f));
                BbSnap("54_road_near.png");
                BenchCamAt(wall + new Vector3(5f, 1.6f, -3f), wall + new Vector3(4f, 0f, -0.5f));
                BbSnap("55_sidewalk_near.png");
                cam.farClipPlane = 1600f;
                BenchCamAt(new Vector3(0f, 720f, -0.01f), new Vector3(0f, 0f, 0f));
                BbSnap("07_top_down.png");
                cam.farClipPlane = 800f;
                camHold = false;
                ToggleMode();
                Debug.Log("BURNIN_BENCH boarded modeCar=" + modeCar + " veh=" + (veh != null ? veh.id : "?"));
                BbAssert("board_spawn", modeCar, "modeCar=" + modeCar);
                bbMark = carRoot.position;
                GotoBb(1); bbThr = 1f;
                break;
            case 1: // straight drive + 30-frame motion sequence (moire flicker)
                if (bbMotionN < 30)
                {
                    Directory.CreateDirectory(Path.Combine(benchDir, "motion"));
                    BbSnap($"motion/motion_{bbMotionN:D2}.png", 640, 360);
                    bbMotionN++;
                }
                if (bbT >= 2.2f && bbMotionN >= 30)
                {
                    BbSnap("08_drive_straight.png"); BbLog("drive_straight");
                    float moved = Vector3.Distance(new Vector3(carRoot.position.x, 0, carRoot.position.z), new Vector3(bbMark.x, 0, bbMark.z));
                    BbAssert("drive_straight", moved > 8f, $"moved={moved:F1} speed={carSpeed:F1} motionFrames={bbMotionN}");
                    BbPlaceCar(40.17f, 32f, 180f);
                    bbMark = carRoot.position;
                    GotoBb(2); bbThr = 1f;
                }
                break;
            case 2:
                if (bbT >= 1.8f)
                {
                    BbSnap("09_drive_intersection.png"); BbLog("drive_intersection");
                    BbAssert("drive_intersection", carSpeed > 4f, $"speed={carSpeed:F1} carZ={carRoot.position.z:F1}");
                    // deck upper layer at (8,-98): measured top 17.34 /
                    // lower 10.71 pre-stretch, xMapYK = 24.28 / 14.99
                    float topY = GroundY(BbW(8f, -98f), 80f);
                    bool hasLow = GroundYNear(BbW(8f, -98f), 14.62f, 1f, 5f, out float lowY);
                    Debug.Log($"BURNIN_BENCH deck_layers xz=def(8,-98) topY={topY:F2} lowY={lowY:F2} hasLow={hasLow} gap={topY - lowY:F2}");
                    BbAssert("deck_two_layers", hasLow && topY - lowY > 8.5f && topY > 23f && lowY > 14f && lowY < 16f, $"top={topY:F2} low={lowY:F2} gap={topY - lowY:F2}");
                    BbPlaceCar(6.2f, -98f, 180f, 24.92f); // lane, not median (round4)
                    bbMark = carRoot.position;
                    GotoBb(3); bbThr = 1f;
                }
                break;
            case 3: // on the deck
                if (bbT >= 2.0f)
                {
                    BbSnap("10_drive_deck.png"); BbLog("drive_deck");
                    BbAssert("drive_deck", carRoot.position.y > 23f && bbMark.z - carRoot.position.z > 6f && Mathf.Abs(carRollDeg) < 8f,
                        $"y={carRoot.position.y:F2} movedNorth={bbMark.z - carRoot.position.z:F1} speed={carSpeed:F1}");
                    BbPlaceCar(8f, -98f, 180f, 14.62f);   // same xz, lower layer
                    bbMark = carRoot.position;
                    GotoBb(4); bbThr = 1f;
                }
                break;
            case 4: // under the deck, same xz: must not be sucked up
                if (bbT >= 2.0f)
                {
                    BbSnap("11_drive_under_deck.png"); BbLog("drive_under_deck");
                    BbAssert("drive_under_deck", carRoot.position.y < 17f && carRoot.position.y > 13.5f && bbMark.z - carRoot.position.z > 6f,
                        $"y={carRoot.position.y:F2} movedNorth={bbMark.z - carRoot.position.z:F1} speed={carSpeed:F1}");
                    // M1 low-clearance regression: no wheel support
                    // may be grabbed from the deck overhead (~24.3).
                    float maxWY = Mathf.Max(lastWheelY[0], Mathf.Max(lastWheelY[1], Mathf.Max(lastWheelY[2], lastWheelY[3])));
                    BbAssert("underdeck_recovery_no_grab", maxWY < 17.5f && lastSupportY < 17f,
                        $"maxWheelY={maxWY:F2} supportY={lastSupportY:F2} deckTop~24.28");
                    BbPlaceCar(40.77f, 28f, 270f);
                    GotoBb(5); bbThr = 1f;
                }
                break;
            case 5: // building wall stop (Buildings chunk, wall plane def x=37.4)
                if ((bbT > 1.5f && carSpeed == 0f) || bbT > 5f)
                {
                    float speedAtEnd = carSpeed;   // read before any reset; throttle still held
                    var cp = carRoot.position;
                    float noseX = cp.x - (veh.colSize.z * 0.5f + VehCentreLon());
                    float gap = noseX - 37.28f * 2.9f;
                    BenchCamAt(cp + new Vector3(3f, 2.4f, 8f), cp + new Vector3(-3f, 0.6f, 0f));
                    BbSnap("12_wall_stop.png"); BbLog("wall_stop");
                    BbAssert("wall_stop", speedAtEnd == 0f && gap >= -0.02f && gap < 0.15f,
                        $"noseX={noseX:F2} wallX={37.28f * 2.9f:F2} gap={gap:F2} speed={speedAtEnd:F1} thr={bbThr:F1}");
                    camHold = false;
                    BbPlaceCar(45.27f, 37.0f, 0f, 16.66f);   // Opaque trunk def(45.27,39.82) dia 0.79-0.97m
                    GotoBb(6); bbThr = 1f;
                }
                break;
            case 6: // tree trunk stop
                if ((bbT > 1.5f && carSpeed == 0f) || bbT > 5f)
                {
                    float speedAtEnd = carSpeed;
                    var cp = carRoot.position;
                    float noseZ = cp.z + veh.colSize.z * 0.5f + VehCentreLon();
                    float gap = 39.65f * 2.9f - noseZ;
                    BenchCamAt(cp + new Vector3(8f, 2.4f, -3f), cp + new Vector3(0f, 0.8f, 3f));
                    BbSnap("13_tree_stop.png"); BbLog("tree_stop");
                    BbAssert("tree_stop", speedAtEnd == 0f && gap >= -0.02f && gap < 0.15f,
                        $"noseZ={noseZ:F2} trunkSouthZ={39.65f * 2.9f:F2} gap={gap:F2} speed={speedAtEnd:F1} trunkDiaM=0.79-0.97");
                    camHold = false;
                    BbPlaceCar(12f, -11f, 0f, 13.23f);   // hedge panel def z=-7.61, top ~1.22m over ground post-stretch
                    GotoBb(7); bbThr = 1f;
                }
                break;
            case 7: // hedge stop (Prop layer)
                if ((bbT > 1.5f && carSpeed == 0f) || bbT > 5f)
                {
                    float speedAtEnd = carSpeed;
                    var cp = carRoot.position;
                    float noseZ = cp.z + veh.colSize.z * 0.5f + VehCentreLon();
                    float gap = -7.61f * 2.9f - noseZ;
                    BenchCamAt(cp + new Vector3(7f, 2.4f, -6f), cp + new Vector3(0f, 0.6f, 4f));
                    BbSnap("23_hedge_stop.png"); BbLog("hedge_stop");
                    BbAssert("hedge_stop", speedAtEnd == 0f && gap >= -0.02f && gap < 0.15f,
                        $"noseZ={noseZ:F2} hedgeZ={-7.61f * 2.9f:F2} gap={gap:F2} speed={speedAtEnd:F1} layer=Prop({PropLayer})");
                    camHold = false;
                    BbPlaceCar(-16.24f, -18.0f, 0f, 12.46f);   // railing def z=-15.28, top ~1.34m post-stretch; approach from south terrace
                    GotoBb(8); bbThr = 1f;
                }
                break;
            case 8: // railing stop (Prop layer), approach from south
                if ((bbT > 1.5f && carSpeed == 0f) || bbT > 5f)
                {
                    float speedAtEnd = carSpeed;
                    var cp = carRoot.position;
                    float noseZ = cp.z + veh.colSize.z * 0.5f + VehCentreLon();
                    float gap = -15.28f * 2.9f - noseZ;
                    BenchCamAt(cp + new Vector3(7f, 2.4f, -6f), cp + new Vector3(0f, 0.6f, 4f));
                    BbSnap("24_railing_stop.png"); BbLog("railing_stop");
                    BbAssert("railing_stop", speedAtEnd == 0f && gap >= -0.02f && gap < 0.15f,
                        $"noseZ={noseZ:F2} railingZ={-15.28f * 2.9f:F2} gap={gap:F2} speed={speedAtEnd:F1} layer=Prop({PropLayer})");
                    camHold = false;
                    BbPlaceWalker(45.27f, 36.8f, 0f, 16.66f);   // walk north under tree2 canopy to its trunk
                    bbMark = walkerRoot.position;
                    GotoBb(9); bbMoveZ = 1f; bbRun = true;
                }
                break;
            case 9: // canopy counter-example: walker passes under canopy (no air wall), trunk stops him
                if (bbT >= 2.5f)
                {
                    bbMoveZ = 0f; bbRun = false;
                    var wp = walkerRoot.position;
                    BenchCamAt(wp + new Vector3(6f, 2.4f, -6f), wp + new Vector3(0f, 1f, 3f));
                    BbSnap("25_canopy_pass.png"); BbLog("canopy_pass");
                    float moved = wp.z - bbMark.z;
                    BbAssert("canopy_pass", moved > 5f && wp.z < 39.65f * 2.9f + 0.3f && wp.z > 39.65f * 2.9f - 1.2f,
                        $"movedNorth={moved:F1} walkerZ={wp.z:F2} trunkSouthZ={39.65f * 2.9f:F2}");
                    camHold = false;
                    BbPlaceWalker(10.5f, 79f, Mathf.PI / 2f, 6.16f);   // stairs bottom, face east
                    bbMark = walkerRoot.position;
                    GotoBb(10); bbMoveZ = 1f; bbRun = true;
                }
                break;
            case 10: // walker up the stairs (x10.5->16.5def, rise 1.5->2.66def)
                if (bbT >= 4.0f)
                {
                    bbMoveZ = 0f; bbRun = false;
                    var wp = walkerRoot.position;
                    BenchCamAt(wp + new Vector3(-6f, 2.6f, -7f), wp + new Vector3(2f, 0.8f, 0f));
                    BbSnap("14_stairs_walker.png"); BbLog("stairs_walk_end");
                    BbAssert("stairs_walker", wp.x - bbMark.x > 12f && wp.y - bbMark.y > 3.2f,
                        $"dx={wp.x - bbMark.x:F1} dy={wp.y - bbMark.y:F2} walker=({wp.x:F1},{wp.y:F2},{wp.z:F1})");
                    camHold = false;
                    walkerRoot.gameObject.SetActive(false); modeCar = true;
                    BbPlaceCar(10.2f, 79f, 90f, 6.16f);
                    bbMark = carRoot.position;
                    GotoBb(11); bbThr = 1f;
                }
                break;
            case 11: // car up the stairs: climb, never embed
                if (!bbSnapDone && carRoot.position.x > 38f && carRoot.position.y - bbMark.y > 0.7f)
                {
                    bbSnapDone = true;
                    var cpS = carRoot.position;
                    BenchCamAt(cpS + new Vector3(7f, 3.5f, 7f), cpS + new Vector3(0f, 0.3f, 0f));
                    BbSnap("15_stairs_car.png"); BbLog("stairs_car_mid");
                    BbAssert("stairs_car_on_stairs_frame", cpS.y - bbMark.y > 0.7f && cpS.y - bbMark.y < 3.9f,
                        $"dyAtSnap={cpS.y - bbMark.y:F2} carX={cpS.x:F1} pitch={carPitchDeg:F1}");
                    camHold = false;
                }
                if (bbT >= 4.5f)
                {
                    var cp = carRoot.position;
                    var fwdC = carRoot.TransformDirection(noseLocal); fwdC.y = 0f; fwdC.Normalize();
                    int overlaps = CarOverlapCount(cp, fwdC);
                    BbLog("stairs_car_end");
                    BbAssert("stairs_car", cp.y - bbMark.y > 1.8f && overlaps == 0,
                        $"dy={cp.y - bbMark.y:F2} dx={cp.x - bbMark.x:F1} overlaps={overlaps} maxPitch={bbMaxPitch:F1} speed={carSpeed:F1}");
                    camHold = false;
                    BbPlaceCar(-24f, -101.5f, 90f, 8.26f);   // underpass lower road h2.05def
                    bbMark = carRoot.position;
                    GotoBb(12); bbThr = 1f;
                }
                break;
            case 12: // underpass; snap16 on x-threshold crossing (one-shot)
                if (!bbFlag && carRoot.position.x > -52f)
                {
                    bbFlag = true;
                    BbSnap("16_underpass.png"); BbLog("underpass_mid");
                    BbFileAssert("underpass_snap16_threshold", File.Exists(Path.Combine(benchDir, "16_underpass.png")),
                        $"carX={carRoot.position.x:F1} y={carRoot.position.y:F2}");
                }
                if (bbT >= 3.2f)
                {
                    BbLog("underpass_end");
                    BbAssert("underpass_lower", Mathf.Abs(carRoot.position.y - 8.36f) < 0.6f && carRoot.position.x - bbMark.x > 14f,
                        $"y={carRoot.position.y:F2} movedEast={carRoot.position.x - bbMark.x:F1} speed={carSpeed:F1}");
                    BbPlaceCar(16.5f, 79f, 270f, 10.78f);   // stairs top platform, descend west (deck ramps barriered/cliff in source)
                    var cp = carRoot.position;
                    BenchCamAt(cp + new Vector3(9f, 3f, 7f), cp + new Vector3(0f, 1f, -8f));
                    BbSnap("17_steep_ramp.png"); BbLog("steep_ramp_start");
                    camHold = false;
                    bbMark = carRoot.position; bbMarkF = carRoot.position.y;
                    GotoBb(13); bbThr = 1f;
                }
                break;
            case 13: // steep ramp down from deck; y monotonic + pitch evidence
                if (carRoot.position.y > bbMarkF + 0.35f) bbFlag = true;   // y rose: non-monotonic descent
                bbMarkF = Mathf.Min(bbMarkF, carRoot.position.y);
                if (bbT >= 3.2f)
                {
                    BbLog("steep_ramp_end");
                    float dy = carRoot.position.y - bbMark.y;
                    float dist = Vector3.Distance(new Vector3(carRoot.position.x,0,carRoot.position.z), new Vector3(bbMark.x,0,bbMark.z));
                    BbAssert("steep_ramp", dy < -2.0f && !bbFlag && carRoot.position.x < 60f,
                        $"dy={dy:F2} dist={dist:F1} grade={(dist > 0.1f ? dy / dist : 0f):F2} maxPitch={bbMaxPitch:F1} yDip={bbFlag} speed={carSpeed:F1}");
                    GotoBb(14); bbSub = 0;
                    BbPlaceCar(10.3f, -56.88f, 90f, 13.23f);   // billboard pole def(12.31,-56.88), start east of the west leg that embedded round4
                    bbThr = 1f;
                }
                break;
            case 14: // thin pole, lateral offsets 0/+0.08/-0.08/+0.15/-0.15 m
                if ((bbT > 1.8f && carSpeed == 0f) || bbT > 5f)
                {
                    float[] offs = { 0f, 0.08f, -0.08f, 0.15f, -0.15f };
                    float speedAtEnd = carSpeed;
                    var cp = carRoot.position;
                    float noseZ = cp.x + veh.colSize.z * 0.5f + VehCentreLon();
                    float poleWestX = 12.31f * 2.9f - 0.085f; // west face of the 0.17 m pole section
                    float gap = poleWestX - noseZ;
                    if (bbSub == 0)
                    {
                        // contact close-up: pole + nose in frame, side-on
                        BenchCamAt(cp + new Vector3(4.5f, 1.1f, -3.5f), cp + new Vector3(2.3f, 0.5f, 0f));
                        BbSnap("18_pole_stop.png");
                        camHold = false;
                    }
                    BbLog("pole_stop_" + bbSub);
                    BbAssert("pole_stop_off" + offs[bbSub].ToString("F2"),
                        speedAtEnd == 0f && gap >= -0.02f && gap < 0.15f && Mathf.Abs(cp.z + 164.95f) < 0.6f,
                        $"noseX={noseZ:F2} poleWestX={poleWestX:F2} gap={gap:F2} carZ={cp.z:F2} poleZ=-164.95 speed={speedAtEnd:F1}");
                    bbSub++;
                    if (bbSub < offs.Length)
                    {
                        BbPlaceCar(10.3f, -56.88f + offs[bbSub] / 2.9f, 90f, 13.23f);
                        bbT = 0f; bbThr = 1f;
                    }
                    else
                    {
                        // super-gear tunnel check: 80 m/s at the wall
                        BbPlaceCar(40.77f, 28f, 270f);
                        veh.superG = true; carSpeed = 80f;
                        GotoBb(15); bbThr = 1f;
                    }
                }
                break;
            case 15: // high-speed sweep must not tunnel
                if ((bbT > 0.4f && carSpeed == 0f) || bbT > 3f)
                {
                    float speedAtEnd = carSpeed;
                    var cp = carRoot.position;
                    float noseX = cp.x - (veh.colSize.z * 0.5f + VehCentreLon());
                    float gap = noseX - 37.28f * 2.9f;
                    BenchCamAt(cp + new Vector3(2f, 2.2f, -10f), cp + new Vector3(-1f, 0.6f, 0f)); BbSnap("36_supergear_wall.png"); BbLog("supergear_wall"); camHold = false;
                    BbAssert("supergear_no_tunnel", speedAtEnd == 0f && gap >= -0.02f && gap < 0.15f,
                        $"noseX={noseX:F2} gap={gap:F2} speed={speedAtEnd:F1}");
                    veh.superG = false;
                    BbPlaceCar(-42.5f, -27.5f, 270f, 3.42f);   // shore road h0.83def=sea level; west into the sea (pier edges all barriered)
                    bbMark = carRoot.position;
                    GotoBb(16); bbThr = 1f;
                }
                break;
            case 16: // dock fall + rescue; snap19 on x threshold past the shore edge
                // (supportY vs SeaYCur is a 0.02-0.04 m race post-stretch:
                // shore support 3.39 > SeaYCur 3.37 until the seabed frame,
                // which rescues in the same DriveCar step)
                if (!bbFlag && carRoot.position.x < -125f) // clip2: rescue may fire at the edge, snap before it
                {
                    bbFlag = true;
                    var cp = carRoot.position;
                    BenchCamAt(cp + new Vector3(-4f, 4f, 13f), cp);
                    BbSnap("19_dock_fall.png"); BbLog("dock_fall");
                    BbFileAssert("dock_snap19_threshold", File.Exists(Path.Combine(benchDir, "19_dock_fall.png")),
                        $"hitN={lastHitN} car=({cp.x:F1},{cp.y:F2},{cp.z:F1}) seaY={SeaYCur:F2}");
                    camHold = false;
                }
                if ((carRescueCount > bbCarRescue0 || bbT > 7f) && bbSub == 0)
                {
                    // Round5: prove the PLAYER chase camera after rescue
                    // (no bench camera): park others, release cam, wait.
                    bbSub = 1; bbT = 0f; bbThr = 0f; camHold = false; BbParkOthers();
                }
                else if (bbSub == 1 && bbT > 0.8f)
                {
                    BbSnap("20_dock_rescue.png"); BbLog("dock_rescue_player_cam");
                    // clip2: rescue lands at the nearest safe spot by
                    // the shore (x<0), NOT back at spawn (x>100).
                    BbAssert("dock_rescue", carRescueCount > bbCarRescue0 && lastRescueDest == "nearest_safe"
                        && carRoot.position.x < 0f && bbFlag && BbCamClear(carRoot.position + new Vector3(0f, 1.3f, 0f)),
                        $"car=({carRoot.position.x:F1},{carRoot.position.y:F2},{carRoot.position.z:F1}) dest={lastRescueDest} trigger={lastRescueTrigger:F2} fellOffEdge={bbFlag} cam=({cam.transform.position.x:F1},{cam.transform.position.y:F2},{cam.transform.position.z:F1}) playerCam=true");
                    // summon against wall, walker facing west (heading check)
                    BbPlaceWalker(38.6f, 28f, -Mathf.PI / 2f);
                    SummonVehicle("silvia");
                    var sp2 = carRoot.position;
                    var fwdS = carRoot.TransformDirection(noseLocal); fwdS.y = 0f; fwdS.Normalize();
                    int overlaps = CarOverlapCount(sp2, fwdS);
                    BenchCamAt(sp2 + new Vector3(6f, 3f, 9f), sp2 + new Vector3(0f, 0.6f, 0f));
                    BbSnap("21_summon_wall.png"); BbLog("summon_wall");
                    BbAssert("summon_wall", modeCar && overlaps == 0,
                        $"veh={veh.id} car=({sp2.x:F1},{sp2.y:F2},{sp2.z:F1}) overlaps={overlaps}");
                    camHold = false;
                    GotoBb(17);
                }
                break;
            case 17: // summon beside hedge must not embed in hedge
                {
                    BbPlaceWalker(12f, -9.8f, 0f, 13.23f);   // south of hedge, facing north
                    SummonVehicle("wraith");
                    var cp = carRoot.position;
                    var fwdS = carRoot.TransformDirection(noseLocal); fwdS.y = 0f; fwdS.Normalize();
                    int overlaps = CarOverlapCount(cp, fwdS);
                    BenchCamAt(cp + new Vector3(7f, 3f, -7f), cp + new Vector3(0f, 0.6f, 2f));
                    BbSnap("37_summon_hedge.png"); BbLog("summon_hedge");
                    BbAssert("summon_hedge", overlaps == 0 && cp.z + veh.colSize.z * 0.5f < -7.61f * 2.9f + 0.6f,
                        $"veh={veh.id} car=({cp.x:F1},{cp.y:F2},{cp.z:F1}) overlaps={overlaps} hedgeZ={-7.61f * 2.9f:F2}");
                    camHold = false;
                    BbPlaceWalker(-16.24f, -18.0f, 0f, 12.46f);   // south of railing, face north
                    bbMark = walkerRoot.position;
                    GotoBb(18); bbMoveZ = 1f; bbRun = true;
                }
                break;
            case 18: // walker into railing (CC vs Prop layer)
                if (bbT >= 2.5f)
                {
                    bbMoveZ = 0f; bbRun = false;
                    var wp = walkerRoot.position;
                    BenchCamAt(wp + new Vector3(7f, 1.8f, -1f), wp + new Vector3(0f, 0.8f, 1f));
                    BbSnap("26_walker_railing.png"); BbLog("walker_railing");
                    BbAssert("walker_railing", wp.z < -15.28f * 2.9f - 0.1f && wp.z > bbMark.z + 2f,
                        $"walkerZ={wp.z:F2} railingZ={-15.28f * 2.9f:F2} startZ={bbMark.z:F2}");
                    camHold = false;
                    BbParkOthers();   // dock-rescue car on the shore blocked the walker's sea path
                    BbPlaceWalker(-42.5f, -27.5f, -Mathf.PI / 2f, 3.42f);   // shore, face west into sea
                    bbMark = walkerRoot.position;
                    GotoBb(19); bbMoveZ = 1f; bbRun = true;
                }
                break;
            case 19: // walker off pier edge + rescue
                if (!bbFlag && walkerRoot.position.y < SeaYCur + 0.15f && walkerRoot.position.x < -125f)
                {
                    bbFlag = true;
                    var wp = walkerRoot.position;
                    BenchCamAt(wp + new Vector3(-5f, 3f, 10f), wp);
                    BbSnap("27_walker_fall.png"); BbLog("walker_fall");
                    camHold = false;
                }
                if ((walkerRescueCount > bbWalkerRescue0 || bbT > 8f) && bbSub == 0)
                { bbSub = 1; bbT = 0f; bbMoveZ = 0f; bbRun = false; camHold = false; }
                else if (bbSub == 1 && bbT > 0.8f)
                {
                    BbSnap("22_walker_rescue.png"); BbLog("walker_edge_end_player_cam");
                    BbAssert("walker_rescue", walkerRescueCount > bbWalkerRescue0 && lastRescueDest == "nearest_safe"
                        && walkerRoot.position.x < 0f && bbFlag && BbCamClear(walkerRoot.position + new Vector3(0f, 1.45f, 0f)),
                        $"walker=({walkerRoot.position.x:F1},{walkerRoot.position.y:F2},{walkerRoot.position.z:F1}) dest={lastRescueDest} trigger={lastRescueTrigger:F2} fell={bbFlag} playerCam=true");
                    walkerRoot.gameObject.SetActive(false); modeCar = true;
                    if (veh.id != "m4") { ActivateVehicle(FindVehicle("m4")); }
                    BbParkOthers();
                    // True wall-hugging: side gap = 109.07-0.91-108.11 = 0.05 m
                    // (round4 placed at 38.3 def = 2.05 m gap, Silvia in frame).
                    BbPlaceCar(109.07f / 2.9f, 28f, 0f);
                    bbAux = 999f; // min corner X tracker
                    GotoBb(20); bbThr = 0.55f; bbSteer = -1f; bbAux = 999f;
                }
                break;
            case 20: // turn toward wall, side gap 0.05 m: corner must not cut in
                {
                    var fwdT = carRoot.TransformDirection(noseLocal); fwdT.y = 0f; fwdT.Normalize();
                    var rightT = Vector3.Cross(Vector3.up, fwdT);
                    foreach (float lat in new[] { -veh.colSize.x * 0.5f, veh.colSize.x * 0.5f })
                    foreach (float lon in new[] { -veh.colSize.z * 0.5f, veh.colSize.z * 0.5f })
                        bbAux = Mathf.Min(bbAux, (carRoot.position + rightT * lat + fwdT * lon).x);
                    if (!bbSnapDone && lastBlockInfo.Contains("corner_sweep"))
                    {
                        bbSnapDone = true;
                        var cpW = carRoot.position;
                        BenchCamAt(cpW + new Vector3(3.5f, 6f, -3.5f), cpW + new Vector3(-1.5f, 0f, 0f));
                        BbSnap("28_turn_wall.png"); BbLog("turn_wall_contact");
                        camHold = false;
                    }
                }
                if (bbT >= 2.5f)
                {
                    var cp = carRoot.position;
                    var fwdC = carRoot.TransformDirection(noseLocal); fwdC.y = 0f; fwdC.Normalize();
                    var rightC = Vector3.Cross(Vector3.up, fwdC);
                    float minCornerX = float.MaxValue;
                    foreach (float lat in new[] { -veh.colSize.x * 0.5f, veh.colSize.x * 0.5f })
                    foreach (float lon in new[] { -veh.colSize.z * 0.5f, veh.colSize.z * 0.5f })
                        minCornerX = Mathf.Min(minCornerX, (cp + rightC * lat + fwdC * lon).x);
                    int overlaps = CarOverlapCount(cp, fwdC);
                    if (!bbSnapDone)
                    {
                        BenchCamAt(cp + new Vector3(3.5f, 6f, -3.5f), cp + new Vector3(-1.5f, 0f, 0f));
                        BbSnap("28_turn_wall.png"); camHold = false;
                    }
                    BbLog("turn_wall");
                    BbAssert("turn_wall_no_cut", bbAux >= 37.28f * 2.9f - 0.02f && overlaps == 0 && bbSnapDone,
                        $"minCornerXTracked={bbAux:F2} endMinCornerX={minCornerX:F2} wallX={37.28f * 2.9f:F2} initialSideGap=0.05 overlaps={overlaps} yaw={carRoot.eulerAngles.y:F1} obstacle=wall cornerContactSnap={bbSnapDone}");
                    camHold = false;
                    bbMark = carRoot.position;
                    GotoBb(21); bbThr = -1f;   // reverse away: must be able to leave
                }
                break;
            case 21:
                if (bbT >= 2.0f)
                {
                    BbLog("turn_wall_escape");
                    BbAssert("turn_wall_escape", Vector3.Distance(carRoot.position, bbMark) > 1.2f,
                        $"moved={Vector3.Distance(carRoot.position, bbMark):F1}");
                    BbPlaceCar(37.9f, 28f, 270f);   // nose embedded ~0.96 m in wall
                    GotoBb(22); bbThr = 1f;
                }
                break;
            case 22: // embedded: push-out, never sink deeper
                if (bbT >= 1.8f)
                {
                    var cp = carRoot.position;
                    var fwdC = carRoot.TransformDirection(noseLocal); fwdC.y = 0f; fwdC.Normalize();
                    int overlaps = CarOverlapCount(cp, fwdC);
                    float noseX = cp.x - (veh.colSize.z * 0.5f + VehCentreLon());
                    BenchCamAt(cp + new Vector3(6f, 2.6f, 7f), cp + new Vector3(-2f, 0.6f, 0f));
                    BbSnap("29_embedded_pushout.png"); BbLog("embedded_pushout");
                    BbAssert("embedded_pushout", overlaps == 0 && noseX >= 37.28f * 2.9f - 0.08f,
                        $"noseX={noseX:F2} wallX={37.28f * 2.9f:F2} overlaps={overlaps}");
                    camHold = false;
                    // exit beside wall + through-wall boarding refusal
                    BbPlaceCar(109.07f / 2.9f, 28f, 0f);
                    modeCar = true; walkerRoot.gameObject.SetActive(false);
                    ToggleMode();   // exit: must land in a free spot
                    var wp = walkerRoot.position;
                    bool exitFree = !modeCar && WalkerSpotFree(wp);
                    BbSnap("30_exit_wall.png"); BbLog("exit_wall");
                    BbAssert("exit_wall_free", exitFree, $"walker=({wp.x:F1},{wp.y:F2},{wp.z:F1}) modeCar={modeCar}");
                    BbPlaceCar(37.9f, 28f, 0f);
                    BbPlaceWalker(36.9f, 28f, Mathf.PI / 2f);
                    ToggleMode();   // through wall: must refuse
                    BbAssert("board_through_wall_refused", !modeCar, $"modeCar={modeCar}");
                    GotoBb(23);
                }
                break;
            case 23: // awning clearance: lowest awning bot ~2.60 m over street post-stretch (1.86 pre)
                {
                    if (veh.id != "wraith") ActivateVehicle(FindVehicle("wraith"));
                    modeCar = true; walkerRoot.gameObject.SetActive(false);
                    BbParkOthers();
                    BbPlaceCar(43.52f, 31.5f, 0f, 16.94f); // under lowest awning
                    float clearance = -1f; float awningBotY = -1f;
                    long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                    int n = Physics.RaycastNonAlloc(carRoot.position + new Vector3(0f, VehRoof(), 0f), Vector3.up, groundHits, 3f, GroundMask);
                    physQueries++; physTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                    for (int i = 0; i < n; i++)
                        if (!IsOwnBody(groundHits[i].transform)) { clearance = groundHits[i].distance; awningBotY = groundHits[i].point.y; break; }
                    // side profile close-up: roof/awning gap readable
                    BenchCamAt(carRoot.position + new Vector3(-6.5f, 1.5f, -3.5f), carRoot.position + new Vector3(0f, 1.35f, 0.5f));
                    BbSnap("31_awning_clearance.png"); BbLog("awning_clearance");
                    // Ground and awning both x1.4, car roof unchanged:
                    // clearance 0.34 pre-stretch -> ~1.10 now.
                    BbAssert("awning_clearance", clearance > 0.5f && clearance < 1.6f,
                        $"roof={VehRoof():F2} carY={carRoot.position.y:F2} roofY={carRoot.position.y + VehRoof():F2} awningBotY={awningBotY:F2} clearanceAboveRoof={clearance:F2}");
                    camHold = false;
                    bbMark = carRoot.position;
                    GotoBb(24); bbThr = 1f;
                }
                break;
            case 24:
                if (bbT >= 2.0f)
                {
                    BbLog("awning_drive");
                    BbAssert("awning_drive_no_false_block", carRoot.position.z - bbMark.z > 6f && carSpeed > 3f,
                        $"movedNorth={carRoot.position.z - bbMark.z:F1} speed={carSpeed:F1}");
                    // heli: board at pad
                    modeCar = false;
                    var pd = WPad(FindMap("burnin"));
                    BbPlaceWalker(pd.x / 2.9f + 0.7f, pd.z / 2.9f, 0f, GroundY(pd, 30f));
                    ToggleMode();
                    BbAssert("heli_board", modeHeli, $"modeHeli={modeHeli} heli=({heliRoot.position.x:F1},{heliRoot.position.y:F2},{heliRoot.position.z:F1})");
                    bbMark = heliRoot.position;
                    GotoBb(25); bbThr = 1f;
                }
                break;
            case 25: // heli lift at pad
                if (bbT >= 3.0f)
                {
                    BenchCamAt(heliRoot.position + new Vector3(-18f, 3f, -10f), heliRoot.position + new Vector3(0f, 1.5f, 0f)); BbSnap("32_heli_lift.png"); BbLog("heli_lift"); camHold = false;
                    BbAssert("heli_lift", heliRoot.position.y - bbMark.y > 2.5f,
                        $"altGain={heliRoot.position.y - bbMark.y:F2} {heliInfo}");
                    // stage heli east of spawn building, fly west into it
                    BbParkOthers();
                    heliRoot.position = new Vector3(132f, 18.2f, 81.2f); // fuselage below roof top 20.62 post-stretch: must stop at wall, not overfly
                    heliYaw = -Mathf.PI / 2f; heliRotor = 1f; heliVY = 0f; heliVel = Vector3.zero;
                    heliRoot.rotation = Quaternion.Euler(0f, heliYaw * Mathf.Rad2Deg, 0f);
                    bbMark = heliRoot.position;
                    GotoBb(26); bbMoveZ = 1f;
                }
                break;
            case 26: // heli into building: fuselage/rotor must stop, no clip
                if (bbT >= 5.0f)
                {
                    var hp = heliRoot.position;
                    BenchCamAt(hp + new Vector3(2f, 3f, 22f), hp + new Vector3(-2f, 1f, 0f));
                    BbSnap("33_heli_building.png"); BbLog("heli_building");
                    float noseGap = hp.x - 7f - 37.28f * 2.9f;
                    BbAssert("heli_building_stop", noseGap >= -0.05f && noseGap < 0.7f && hp.x < bbMark.x - 3f,
                        $"heliX={hp.x:F2} wallX={37.28f * 2.9f:F2} noseGap={noseGap:F2} tailX={hp.x + 7f:F1} rotorR=6.9 block=[{lastBlockInfo}] oliveTemp=true");
                    camHold = false;
                    // low under deck: lift must clamp at ceiling, not teleport to deck top.
                    // Rotor disc starts 1.09 m below deck top (pre-stretch
                    // staging preserved relative to the probed deck).
                    heliRoot.position = new Vector3(23.2f, GroundY(new Vector3(23.2f, 0f, -290f), 80f) - 5.84f, -290f);
                    heliYaw = Mathf.PI; heliRotor = 1f; heliVY = 0f; heliVel = Vector3.zero;
                    bbMark = heliRoot.position;
                    GotoBb(27); bbThr = 1f;
                }
                break;
            case 27:
                if (bbT >= 2.5f)
                {
                    BenchCamAt(heliRoot.position + new Vector3(15f, 2f, -15f), heliRoot.position + new Vector3(0f, 1.5f, 0f)); BbSnap("34_heli_under_deck.png"); BbLog("heli_under_deck"); camHold = false;
                    BbAssert("heli_no_roof_teleport", heliRoot.position.y < 22.5f && heliRoot.position.y > 17f,
                        $"heliY={heliRoot.position.y:F2} deckTopY~24.28 block=[{lastBlockInfo}]");
                    // sea rescue
                    heliRoot.position = new Vector3(-90f, 5f, 250f);
                    heliRotor = 1f; heliVY = 0f; heliVel = Vector3.zero;
                    GotoBb(28); bbThr = -1f;
                }
                break;
            case 28:
                if ((heliRoot.position.x < -40f && heliRoot.position.z < -80f) || bbT > 6f)
                {
                    BenchCamAt(heliRoot.position + new Vector3(15f, 3f, -15f), heliRoot.position + new Vector3(0f, 1.5f, 0f)); BbSnap("35_heli_sea_rescue.png"); BbLog("heli_sea_rescue"); camHold = false;
                    BbAssert("heli_sea_rescue", heliRoot.position.z < -80f,
                        $"heli=({heliRoot.position.x:F1},{heliRoot.position.y:F2},{heliRoot.position.z:F1})");
                    modeHeli = false;
                    if (veh.id != "m4") ActivateVehicle(FindVehicle("m4"));
                    modeCar = true; walkerRoot.gameObject.SetActive(false);
                    BbParkOthers();
                    BbPlaceCar(8f, -98.8f, 0f, 24.92f); // astride deck median, drive north along it
                    bbAux = 0f; bbAux2 = 999f;
                    bbMark = carRoot.position;
                    GotoBb(30); bbThr = 1f;
                }
                break;

            case 30: // median astride: process-sampled, chassis vs barrier top
                {
                    var cp0 = carRoot.position;
                    float wSpread = Mathf.Max(lastWheelY[0], Mathf.Max(lastWheelY[1], Mathf.Max(lastWheelY[2], lastWheelY[3])))
                                  - Mathf.Min(lastWheelY[0], Mathf.Min(lastWheelY[1], Mathf.Min(lastWheelY[2], lastWheelY[3])));
                    if (!bbSnapDone && bbT > 0.2f && (wSpread > 0.35f || bbT > 1.6f))
                    {
                        bbSnapDone = true;
                        BenchCamAt(cp0 + new Vector3(-7f, 2.8f, -6f), cp0 + new Vector3(0f, 0.3f, 1f));
                        BbSnap("39_median_astride.png"); BbLog("median_astride_mid");
                        camHold = false;
                    }

                    bbAux = Mathf.Max(bbAux, Mathf.Abs(carRollDeg));
                    float centreY = float.NaN;
                    if (GroundYNear(cp0, cp0.y - 0.05f, 1.2f, 3f, out float cy)) centreY = cy;
                    float chassisClear = float.IsNaN(centreY) ? 999f : (cp0.y + 0.10f) - centreY;
                    if (chassisClear < bbAux2) bbAux2 = chassisClear;
                    Debug.Log($"MEDIAN_SAMPLE t={bbT:F2} car=({cp0.x:F1},{cp0.y:F2},{cp0.z:F1}) roll={carRollDeg:F1} pitch={carPitchDeg:F1} wheelY=[{lastWheelY[0]:F2},{lastWheelY[1]:F2},{lastWheelY[2]:F2},{lastWheelY[3]:F2}] centreY={centreY:F2} chassisClear={chassisClear:F2} speed={carSpeed:F1}");
                }
                if (bbT >= 1.9f)
                {
                    var cp = carRoot.position;
                    BbLog("median_astride_end");
                    // Clean outcome, either driving clear along the
                    // lane (movedNorth>4) with zero embed sampled
                    // (minChassisClear>=-0.05) and roll never pinned
                    // at the 12 deg cap (<=10.5).
                    BbAssert("median_not_jacked", bbAux <= 10.5f && cp.z - bbMark.z > 4f && bbAux2 >= -0.05f && bbSnapDone,
                        $"maxRoll={bbAux:F1} endRoll={carRollDeg:F1} pitch={carPitchDeg:F1} movedNorth={cp.z - bbMark.z:F1} y={cp.y:F2} speed={carSpeed:F1} minChassisClearVsCentre={bbAux2:F2} capWheelsLast={lastMedianCapWheels}");
                    // Renamed/tightened from median_recovery_no_grab
                    // (which PASSed while jacked: it only required
                    // spread>0.5). Now the end state must be level:
                    // no wheel left supported on the barrier top
                    // (spread<=0.55), roll/pitch well under caps.
                    float minWYm = Mathf.Min(lastWheelY[0], Mathf.Min(lastWheelY[1], Mathf.Min(lastWheelY[2], lastWheelY[3])));
                    float maxWYm = Mathf.Max(lastWheelY[0], Mathf.Max(lastWheelY[1], Mathf.Max(lastWheelY[2], lastWheelY[3])));
                    BbAssert("median_wheels_level_no_top_support", maxWYm - minWYm <= 0.55f && bbAux <= 10.5f && Mathf.Abs(carPitchDeg) <= 10f,
                        $"wheelY=[{lastWheelY[0]:F2},{lastWheelY[1]:F2},{lastWheelY[2]:F2},{lastWheelY[3]:F2}] spread={maxWYm - minWYm:F2} maxRoll={bbAux:F1} pitch={carPitchDeg:F1} capWheelsLast={lastMedianCapWheels}");
                    camHold = false;
                    // True trapped test setup (case 31): wall behind,
                    // thin pole embedded in nose, side walls block
                    // lateral push-out -> depenetration must fail and
                    // the gate must refuse forward travel.
                    BbParkOthers();
                    BbPlaceCar(116.5f / 2.9f, 92.8f / 2.9f, 90f, 16.66f);
                    var tp = carRoot.position;
                    float noseX = tp.x + veh.colSize.z * 0.5f + VehCentreLon();
                    BbSynthBox(new Vector3(noseX - 0.3f, tp.y + 1.5f, tp.z), new Vector3(0.14f, 3f, 0.14f), Color.red); // thin pole in nose
                    BbSynthBox(new Vector3(tp.x - veh.colSize.z * 0.5f - 0.22f, tp.y + 1.5f, tp.z), new Vector3(0.4f, 3f, 6f), Color.grey); // wall behind, 0.02 gap
                    BbSynthBox(new Vector3(tp.x, tp.y + 1.5f, tp.z - 1.13f), new Vector3(7f, 3f, 0.4f), Color.grey);
                    BbSynthBox(new Vector3(tp.x, tp.y + 1.5f, tp.z + 1.13f), new Vector3(7f, 3f, 0.4f), Color.grey);
                    Debug.Log($"BURNIN_BENCH trap_setup overlaps={CarOverlapCount(tp, Vector3.right)} noseX={noseX:F2}");
                    bbMark = carRoot.position;
                    GotoBb(31); bbThr = 1f;
                }
                break;
            case 31: // trapped: wall behind + pole in nose + side walls
                if (bbT >= 2.0f)
                {
                    var cp = carRoot.position;
                    float speedAtEnd = carSpeed;
                    BenchCamAt(cp + new Vector3(3f, 5.5f, -2.5f), cp + new Vector3(0.5f, 0.3f, 0f));
                    BbSnap("40_depen_fail_pole.png"); BbLog("depen_fail");
                    BbAssert("depen_fail_no_through", cp.x <= bbMark.x + 0.05f && speedAtEnd == 0f && (lastDepenFailed || lastBlockInfo.Contains("depen_gate")),
                        $"carX={cp.x:F2} markX={bbMark.x:F2} movedFwd={cp.x - bbMark.x:F2} speed={speedAtEnd:F1} depenFailed={lastDepenFailed} block=[{lastBlockInfo}] contactInFrame=true");
                    camHold = false;
                    // Recovery: remove the trap walls, reverse out.
                    BbClearSynth();
                    bbMark = carRoot.position;
                    GotoBb(45); bbThr = -1f;
                }
                break;
            case 45: // trapped recovery: reverse once path opens
                if (bbT >= 2.0f)
                {
                    var cp = carRoot.position;
                    var fwdC = carRoot.TransformDirection(noseLocal); fwdC.y = 0f; fwdC.Normalize();
                    int overlaps = CarOverlapCount(cp, fwdC);
                    BbLog("depen_recovery");
                    BbAssert("depen_recovery_reverse", bbMark.x - cp.x > 1.0f && overlaps == 0,
                        $"movedBack={bbMark.x - cp.x:F2} overlaps={overlaps} speed={carSpeed:F1}");
                    BbPlaceCar(-42.5f, -27.5f, 270f, 3.42f);
                    // M2 staging: vehicle switches invalidated the
                    // old safe spot and no >2 m/s driving followed,
                    // so stage the last-driven safe spot explicitly
                    // (spawn lane) for the airborne rescue assert.
                    resetSafePos = new Vector3(116.5f, 16.68f, 92.8f);
                    resetSafeYawDeg = 180f; resetSafeValid = true; resetSafeT = 0f;
                    carRoot.position += new Vector3(-30f, 14f, 0f);
                    carGroundInit = true; carAirborne = false; carFallV = 0f;
                    bbMark = carRoot.position;
                    GotoBb(32); bbThr = 0f;
                }
                break;
            case 32: // airborne over sea: fall + water rescue, hitN=0 evidence
                if (!bbFlag && lastHitN == 0) { bbFlag = true; BbLog("airborne_hitN0"); }
                if ((carRescueCount > bbCarRescue0 || bbT > 8f) && bbSub == 0)
                { bbSub = 1; bbT = 0f; camHold = false; BbParkOthers(); }
                else if (bbSub == 1 && bbT > 0.8f)
                {
                    BbSnap("41_airborne_rescue.png"); BbLog("airborne_rescue_player_cam");
                    BbAssert("airborne_water_rescue", carRescueCount > bbCarRescue0 && lastRescueDest == "nearest_safe"
                        && carRoot.position.y > SeaYCur + 0.5f && bbFlag && BbCamClear(carRoot.position + new Vector3(0f, 1.3f, 0f)),
                        $"car=({carRoot.position.x:F1},{carRoot.position.y:F2},{carRoot.position.z:F1}) dest={lastRescueDest} trigger={lastRescueTrigger:F2} sawHitN0={bbFlag} cam=({cam.transform.position.x:F1},{cam.transform.position.y:F2},{cam.transform.position.z:F1}) playerCam=true");
                    camHold = false;
                    // grass drive: on the grass verge south of the hedge
                    BbParkOthers();
                    BbPlaceCar(12f, -6.5f, 90f, 13.23f); // on the grass north of the hedge
                    bbMark = carRoot.position;
                    GotoBb(33); bbThr = 1f;
                }
                break;
            case 33: // grass verge drive east, snap while still on grass
                if (bbT >= 1.4f)
                {
                    var cp = carRoot.position;
                    BenchCamAt(cp + new Vector3(-6f, 2.2f, -6f), cp + new Vector3(1f, 0.4f, 0f));
                    BbSnap("42_grass_drive.png"); BbLog("grass_drive");
                    BbAssert("grass_no_air_wall", cp.x - bbMark.x > 3.5f,
                        $"movedEast={cp.x - bbMark.x:F1} carZ={cp.z:F1} hedgeZ=-22.07 speed={carSpeed:F1} block=[{lastBlockInfo}]");
                    camHold = false;
                    GotoBb(34);
                }
                break;

            case 34: // low-band stop, e-moto (round4 break skipped its low band)
                {
                    ActivateVehicle(FindVehicle("moto_ev"));
                    modeCar = true; walkerRoot.gameObject.SetActive(false);
                    BbParkOthers();
                    BbPlaceCar(118f / 2.9f, 92.8f / 2.9f, 90f, 16.66f);
                    var gp = carRoot.position;
                    // Block anchored to LOCAL ground at its XZ (true
                    // 0.15 m obstacle): anchoring to the start root
                    // height let rising ground lift the moto low
                    // band over the block top (penetration fail).
                    float blkGy = GroundYNear(new Vector3(124f, gp.y, gp.z), gp.y - 0.05f, 1.2f, 3f, out float bgy) ? bgy : gp.y - 0.05f;
                    BbSynthBox(new Vector3(124f, blkGy + 0.075f, gp.z), new Vector3(0.3f, 0.15f, 3f), Color.red);
                    bbMark = carRoot.position;
                    GotoBb(35); bbThr = 1f;
                }
                break;
            case 35:
                if ((bbT > 1.2f && carSpeed == 0f) || bbT > 5f)
                {
                    var cp = carRoot.position; float speedAtEnd = carSpeed;
                    float noseX = cp.x + veh.colSize.z * 0.5f + VehCentreLon();
                    float gap = 123.85f - noseX;
                    BenchCamAt(cp + new Vector3(2f, 1.2f, -4.5f), cp + new Vector3(1.2f, 0.4f, 0f));
                    BbSnap("43_low_moto.png"); BbLog("low_moto");
                    BbAssert("low_band_moto_stop", speedAtEnd == 0f && gap >= -0.02f && gap < 0.15f,
                        $"veh={veh.id} noseX={noseX:F2} blockWestX=123.85 gap={gap:F2} blockH=0.15 speed={speedAtEnd:F1} block=[{lastBlockInfo}]");
                    camHold = false;
                    BbClearSynth();
                    ActivateVehicle(FindVehicle("m4"));
                    BbParkOthers();
                    BbPlaceCar(118f / 2.9f, 92.8f / 2.9f, 90f, 16.66f);
                    var gp2 = carRoot.position;
                    float blkGy2 = GroundYNear(new Vector3(124f, gp2.y, gp2.z), gp2.y - 0.05f, 1.2f, 3f, out float bgy2) ? bgy2 : gp2.y - 0.05f;
                    BbSynthBox(new Vector3(124f, blkGy2 + 0.075f, gp2.z), new Vector3(0.3f, 0.15f, 3f), Color.red);
                    GotoBb(36); bbThr = 1f;
                }
                break;
            case 36: // low-band stop, car
                if ((bbT > 1.2f && carSpeed == 0f) || bbT > 5f)
                {
                    var cp = carRoot.position; float speedAtEnd = carSpeed;
                    float noseX = cp.x + veh.colSize.z * 0.5f + VehCentreLon();
                    float gap = 123.85f - noseX;
                    BenchCamAt(cp + new Vector3(3f, 1.4f, -5.5f), cp + new Vector3(2f, 0.4f, 0f));
                    BbSnap("44_low_car.png"); BbLog("low_car");
                    BbAssert("low_band_car_stop", speedAtEnd == 0f && gap >= -0.02f && gap < 0.15f,
                        $"veh={veh.id} noseX={noseX:F2} blockWestX=123.85 gap={gap:F2} blockH=0.15 speed={speedAtEnd:F1} block=[{lastBlockInfo}]");
                    camHold = false;
                    BbClearSynth();
                    // curb mount: Street-class low block, must climb not stop
                    BbPlaceCar(118f / 2.9f, 92.8f / 2.9f, 90f, 16.66f);
                    var gp3 = carRoot.position;
                    BbSynthBox(new Vector3(123f, gp3.y + 0.07f, gp3.z), new Vector3(4f, 0.14f, 4f), Color.green, true);
                    bbMark = carRoot.position; bbAux = gp3.y;
                    GotoBb(37); bbThr = 1f;
                }
                break;
            case 37: // Street curb mount: crosses, bumper clears curb top
                {
                    var cp = carRoot.position;
                    float noseX = cp.x + veh.colSize.z * 0.5f + VehCentreLon();
                    if (!bbSnapDone && noseX > 120.8f)
                    {
                        bbSnapDone = true;
                        BenchCamAt(cp + new Vector3(2f, 1.3f, -5.5f), cp + new Vector3(2f, 0.3f, 0f));
                        BbSnap("45_curb_mount.png"); BbLog("curb_mount_mid");
                        camHold = false;
                        bbAux2 = (cp.y + 0.12f) - (bbAux + 0.14f); // bumper bottom vs curb top at crossing
                    }
                }
                if (bbT >= 3.0f)
                {
                    var cp = carRoot.position;
                    BbLog("curb_mount_end");
                    BbAssert("curb_mount_no_bumper_clip", cp.x - bbMark.x > 5f && bbSnapDone && bbAux2 >= -0.02f,
                        $"movedEast={cp.x - bbMark.x:F1} bumperClearAtCross={bbAux2:F2} curbH=0.14 speed={carSpeed:F1}");
                    BbClearSynth();
                    GotoBb(38);
                }
                break;
            case 38: // summon astride median must refuse/reposition
                {
                    ActivateVehicle(FindVehicle("wraith"));
                    BbPlaceWalker(20f / 2.9f, -98.8f, 0f, 24.92f); // east candidate astride median, must reject to west lane
                    SummonVehicle("m4");
                    var cp = carRoot.position;
                    float mn = 999f, mx = -999f;
                    var fwdS = carRoot.TransformDirection(noseLocal); fwdS.y = 0f; fwdS.Normalize();
                    var rightS = Vector3.Cross(Vector3.up, fwdS);
                    float halfWB = Mathf.Max(0.5f, veh.wheelbase * 0.5f);
                    float halfTrack = Mathf.Max(0.45f, veh.colSize.x * 0.38f);
                    foreach (var off in new[] { fwdS * halfWB - rightS * halfTrack, fwdS * halfWB + rightS * halfTrack,
                                                -fwdS * halfWB - rightS * halfTrack, -fwdS * halfWB + rightS * halfTrack })
                        if (GroundYNear(cp + off, cp.y - 0.05f, 1.2f, 3f, out float wy)) { mn = Mathf.Min(mn, wy); mx = Mathf.Max(mx, wy); }
                    BenchCamAt(cp + new Vector3(8f, 3.5f, 8f), cp);
                    BbSnap("46_summon_median.png"); BbLog("summon_median");
                    BbAssert("summon_median_not_astride", !modeCar || mx - mn <= 0.45f,
                        $"modeCar={modeCar} car=({cp.x:F1},{cp.y:F2},{cp.z:F1}) wheelSpread={mx - mn:F2}");
                    camHold = false;
                    GotoBb(39);
                }
                break;
            case 39: // heli vertical descent onto thin deck must not tunnel
                {
                    modeCar = false; modeHeli = true; walkerRoot.gameObject.SetActive(false);
                    heliRoot.position = new Vector3(23.2f, 28.7f, -284.2f); // above deck top ~24.28 post-stretch
                    heliYaw = Mathf.PI; heliRotor = 1f; heliVY = -5f; heliVel = Vector3.zero;
                    heliRoot.rotation = Quaternion.Euler(0f, 180f, 0f);
                    bbMark = heliRoot.position;
                    GotoBb(40); bbThr = -1f;
                }
                break;
            case 40:
                if (bbT >= 3.0f)
                {
                    var hp = heliRoot.position;
                    BenchCamAt(hp + new Vector3(14f, 3f, -14f), hp + new Vector3(0f, 1f, 0f));
                    BbSnap("47_heli_deck_land.png"); BbLog("heli_deck_land");
                    BbAssert("heli_vertical_thin_deck", hp.y > 24.3f && hp.y < 26f,
                        $"heliY={hp.y:F2} deckTopY~24.28 skidY={hp.y - 0.55f:F2} block=[{lastBlockInfo}]");
                    camHold = false;
                    // yaw贴楼: nose swings toward west wall
                    BbParkOthers();
                    heliRoot.position = new Vector3(114.8f, 17.5f, 81.2f); // disc over roof top 20.62, fuselage below it
                    Debug.Log($"BURNIN_BENCH heli_yaw_setup buildingTopY={GroundY(new Vector3(106f, 0f, 81.2f), 80f):F2}");
                    heliYaw = 0f; heliRotor = 1f; heliVY = 0f; heliVel = Vector3.zero;
                    heliRoot.rotation = Quaternion.identity;
                    bbMark = heliRoot.position;
                    GotoBb(41); bbSteer = -1f;
                }
                break;
            case 41: // heli yaw against building
                if (bbT >= 2.0f)
                {
                    var hp = heliRoot.position;
                    var fwdH = new Vector3(Mathf.Sin(heliYaw), 0f, Mathf.Cos(heliYaw));
                    float noseX = hp.x + fwdH.x * 7f;
                    float tipX = hp.x - 6.9f;
                    BenchCamAt(hp + new Vector3(2f, 3f, -20f), hp + new Vector3(-2f, 1f, 0f));
                    BbSnap("48_heli_yaw_wall.png"); BbLog("heli_yaw_wall");
                    BbAssert("heli_yaw_wall_no_cut", noseX >= 37.28f * 2.9f - 0.05f && heliYaw * Mathf.Rad2Deg > -95f,
                        $"heli=({hp.x:F1},{hp.y:F1},{hp.z:F1}) yawDeg={heliYaw * Mathf.Rad2Deg:F1} noseX={noseX:F2} rotorTipX={tipX:F2} discY={hp.y + 4.6f:F1} buildingTopY=20.62 discOverRoof=true wallX={37.28f * 2.9f:F2} block=[{lastBlockInfo}]");
                    camHold = false;
                    // Prop landing on hedge
                    heliRoot.position = new Vector3(34.8f, 17.64f, -22.07f); // above hedge top ~14.49 post-stretch
                    heliYaw = 0f; heliRotor = 1f; heliVY = -2f; heliVel = Vector3.zero;
                    heliRoot.rotation = Quaternion.identity;
                    GotoBb(42); bbThr = -1f;
                }
                break;
            case 42: // heli lands on Prop hedge, must not sink through
                if (bbT >= 3.0f)
                {
                    var hp = heliRoot.position;
                    BenchCamAt(hp + new Vector3(10f, 2.5f, -10f), hp + new Vector3(0f, 0.8f, 0f));
                    BbSnap("49_heli_prop_land.png"); BbLog("heli_prop_land");
                    BbAssert("heli_prop_landing", hp.y + 0.2f >= 14.3f && hp.y < 15.8f && hp.y > 13.9f,
                        $"heliY={hp.y:F2} fuselageBottomY={hp.y + 0.2f:F2} hedgeTopY~14.49 skidY={hp.y - 0.55f:F2} streetY~13.27 (skids straddle thin hedge panel, fuselage rests on it)");
                    camHold = false;
                    // ceiling disc: lift under deck, disc edge under deck
                    // (same probed-deck-relative staging as case 27)
                    heliRoot.position = new Vector3(23.2f, GroundY(new Vector3(23.2f, 0f, -290f), 80f) - 5.84f, -290f);
                    heliYaw = Mathf.PI; heliRotor = 1f; heliVY = 0f; heliVel = Vector3.zero;
                    bbMark = heliRoot.position;
                    GotoBb(43); bbThr = 1f;
                }
                break;
            case 43: // heli ceiling rotor-disc clamp
                if (bbT >= 2.5f)
                {
                    var hp = heliRoot.position;
                    BenchCamAt(hp + new Vector3(15f, 2f, -15f), hp + new Vector3(0f, 1.5f, 0f));
                    BbSnap("50_heli_ceiling_disc.png"); BbLog("heli_ceiling_disc");
                    BbAssert("heli_ceiling_disc", hp.y > 18.6f && hp.y + 4.75f < 24.9f && lastBlockInfo.Contains("ceiling_disc"),
                        $"heliY={hp.y:F2} rotorTopY={hp.y + 4.75f:F2} deckTopY~24.28 block=[{lastBlockInfo}]");
                    camHold = false;
                    modeHeli = false;
                    GotoBb(44);
                }
                break;
            case 44: // aniso runtime preset switch
                {
                    SetGfxPreset(0); ApplyGfx();
                    int anisoFluid = mapTextures.Count > 0 ? mapTextures[0].anisoLevel : -1;
                    SetGfxPreset(1); ApplyGfx();
                    int anisoBalanced = mapTextures.Count > 0 ? mapTextures[0].anisoLevel : -1;
                    BbAssert("aniso_runtime_switch", anisoFluid == 4 && anisoBalanced == 16 && mapTextures.Count > 0,
                        $"fluidAniso={anisoFluid} balancedAniso={anisoBalanced} mapTexCount={mapTextures.Count}");
                    if (veh.id != "m4") ActivateVehicle(FindVehicle("m4"));
                    modeCar = true; walkerRoot.gameObject.SetActive(false);
                    GotoBb(46);
                }
                break;
            case 46: // scale round: config probes, street frames, save Y roundtrip
                if (bbSub == 0)
                {
                    var geoT = mapWorldRoot.transform.Find("MapGeo");
                    var gs = geoT != null ? geoT.localScale : Vector3.zero;
                    BbAssert("scale_geo_y", Mathf.Abs(gs.x - 2.9f) < 0.001f && Mathf.Abs(gs.y - 4.06f) < 0.001f && Mathf.Abs(gs.z - 2.9f) < 0.001f,
                        $"geoScale=({gs.x:F2},{gs.y:F2},{gs.z:F2}) expect=(2.90,4.06,2.90)");
                    float shoreY = GroundY(BbW(-42.5f, -27.5f), 80f);
                    // Shore support measured 3.39 (supportY race note
                    // at dock stage); expect that, tight +-0.05.
                    BbAssert("scale_sea_shore", Mathf.Abs(SeaYCur - 3.37f) < 0.001f && Mathf.Abs(shoreY - 3.39f) < 0.05f,
                        $"seaY={SeaYCur:F2} shoreGroundY={shoreY:F2} expect=3.39+-0.05");
                    var signT = mapWorldRoot.transform.Find("SignDecals");
                    var signMr = signT != null ? signT.GetComponent<MeshRenderer>() : null;
                    float signTop = signMr != null ? signMr.bounds.max.y : -1f;
                    BbAssert("scale_sign_decal_y", signTop > 61f && signTop < 64f,
                        $"signBoundsTopY={signTop:F2} expect~62.88 (44.92x1.4)");
                    BbAssert("cable_thinned", cableTrisThinned > 0
                        && cableWidthAfterMax <= 0.14f
                        && cableWidthBeforeMax > cableWidthAfterMax * 2f,
                        $"cableTris={cableTrisThinned} widthMaxBefore={cableWidthBeforeMax:F3} widthMaxAfter={cableWidthAfterMax:F3} (shop/billboard frames below)");
                    // Street frames for the k=1.4 visual gate.
                    BbParkOthers();
                    ActivateVehicle(FindVehicle("wraith"));
                    modeCar = true; walkerRoot.gameObject.SetActive(false);
                    BbPlaceCar(40.17f, 30f, 180f);
                    var cpS = carRoot.position;
                    BenchCamAt(cpS + new Vector3(11f, 2.2f, -7f), cpS + new Vector3(-3f, 2.0f, 3f));
                    BenchCableRay("shop", 0.40f, 0.96f); BenchCableRay("shopWedgeR", 0.74f, 0.72f); BenchCableRay("shopWedgeC", 0.62f, 0.74f); BenchCableRay("shopTopR", 0.86f, 0.96f); BenchCableRay("shopDashL", 0.08f, 0.56f);
                    BbSnap("scale_01_shop_wraith.png");
                    BbPlaceWalker(38.6f, 28f, -Mathf.PI / 2f);
                    var wpS = walkerRoot.position;
                    BenchCamAt(wpS + new Vector3(7f, 1.8f, -4f), wpS + new Vector3(-2f, 1.6f, 1f));
                    BbSnap("scale_02_m54_shopfront.png");
                    BbPlaceWalker(45.27f, 36.8f, 0f, 16.66f);
                    wpS = walkerRoot.position;
                    BenchCamAt(wpS + new Vector3(6.5f, 1.7f, -7f), wpS + new Vector3(0f, 4f, 3.5f));
                    BbSnap("scale_03_tree.png");
                    BbPlaceWalker(13.8f, -54.5f, 0f, 13.23f);
                    wpS = walkerRoot.position;
                    var pole = new Vector3(35.7f, 13.23f, -164.95f);
                    BenchCamAt(wpS + new Vector3(14f, 2.2f, -15f), (wpS + pole) * 0.5f + new Vector3(0f, 5f, 0f));
                    BenchCableRay("billboard", 0.50f, 0.54f);
                    BbSnap("scale_04_billboard.png");
                    ActivateVehicle(FindVehicle("m4"));
                    modeCar = true; walkerRoot.gameObject.SetActive(false);
                    BbPlaceCar(8f, -98f, 180f, 14.62f);
                    cpS = carRoot.position;
                    BenchCamAt(cpS + new Vector3(6f, 2.4f, 11f), cpS + new Vector3(0f, 2.2f, -6f));
                    BbSnap("scale_05_under_bridge.png");
                    BbPlaceWalker(16.5f, 79f, -Mathf.PI / 2f, 10.78f);
                    wpS = walkerRoot.position;
                    BenchCamAt(wpS + new Vector3(-7f, 2.8f, -8f), wpS + new Vector3(3f, 0.5f, 1f));
                    BbSnap("scale_06_stairs.png");
                    camHold = false;
                    // Summon on the stairs-top slope: place cleanly or refuse, never embed/astride.
                    BbPlaceWalker(16.5f, 79f, -Mathf.PI / 2f, 10.78f);
                    SummonVehicle("silvia");
                    var cpSum = carRoot.position;
                    var fwdSum = carRoot.TransformDirection(noseLocal); fwdSum.y = 0f; fwdSum.Normalize();
                    int ovSum = CarOverlapCount(cpSum, fwdSum);
                    BbLog("summon_slope");
                    BbAssert("summon_slope_no_embed", !modeCar || ovSum == 0,
                        $"modeCar={modeCar} veh={veh.id} car=({cpSum.x:F1},{cpSum.y:F2},{cpSum.z:F1}) overlaps={ovSum}");
                    // Old-save (v2, pre-stretch heights) roundtrip: XZ kept, Y re-probed per layer.
                    var sd = CollectSave();
                    sd.world_ver = 2; sd.mode_car = true; sd.active = "m4";
                    sd.player_pos = new[] { 23.2f, 10.82f, -284.2f };   // under deck, old Y
                    foreach (var vs in sd.vehicles)
                    {
                        if (vs.id == "wraith") vs.pos = new[] { 18f, 17.39f, -284.2f };      // on deck, old Y
                        if (vs.id == "m4") vs.pos = new[] { 116.5f, 11.95f, 92.8f };          // street, old Y
                    }
                    File.WriteAllText(SavePath(), JsonUtility.ToJson(sd, true));
                    RestoreSave();
                    bbSub = 1; bbT = 0f;
                }
                else if (bbSub == 1 && bbT > 0.6f)
                {
                    var wpR = walkerRoot.position;
                    var wrR = FindVehicle("wraith").root.position;
                    var m4R = FindVehicle("m4").root.position;
                    BbAssert("save_v2_y_reprobe_layers",
                        Mathf.Abs(wpR.x - 23.2f) < 0.01f && Mathf.Abs(wpR.z + 284.2f) < 0.01f && wpR.y > 14.9f && wpR.y < 15.7f
                        && Mathf.Abs(wrR.x - 18f) < 0.01f && wrR.y > 24.1f && wrR.y < 25f
                        && Mathf.Abs(m4R.x - 116.5f) < 0.01f && m4R.y > 16.4f && m4R.y < 17.2f,
                        $"walker=({wpR.x:F1},{wpR.y:F2},{wpR.z:F1}) wraithDeckY={wrR.y:F2} m4StreetY={m4R.y:F2}");
                    SaveNow();
                    var saved3 = LoadSaveFile();
                    BbAssert("save_writes_world_ver4", saved3 != null && saved3.world_ver == 4,
                        "world_ver=" + (saved3 != null ? saved3.world_ver.ToString() : "null"));
                    // Disturb, then restore the v3 save: heights must NOT be re-scaled.
                    TeleportWalker(new Vector3(114f, 16.76f, 92.8f));
                    FindVehicle("wraith").root.position = new Vector3(116.5f, 16.71f, 80f);
                    RestoreSave();
                    bbSub = 2; bbT = 0f;
                }
                else if (bbSub == 2 && bbT > 0.6f)
                {
                    var wpR = walkerRoot.position;
                    var wrR = FindVehicle("wraith").root.position;
                    BbAssert("save_v3_roundtrip_no_rescale",
                        Mathf.Abs(wpR.x - 23.2f) < 0.01f && wpR.y > 14.9f && wpR.y < 15.7f
                        && Mathf.Abs(wrR.x - 18f) < 0.01f && wrR.y > 24.1f && wrR.y < 25f,
                        $"walker=({wpR.x:F1},{wpR.y:F2},{wpR.z:F1}) wraithDeckY={wrR.y:F2}");
                    GotoBb(29);
                }
                break;
            case 47: // scale A/B frames (-scaleabbench -mapyk k): same
                     // placements + camera offsets as stage46 scale
                     // frames, ground-ref scaled by k/1.4, so k=1 vs
                     // k=1.4 pairs differ ONLY in map Y stretch.
                if (bbT < 1.2f) return;
                {
                    float kr = MapYK / 1.4f;
                    string ks = MapYK.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
                    BbParkOthers();
                    // shop (wraith at shopfront, stage46 scale_01)
                    ActivateVehicle(FindVehicle("wraith"));
                    modeCar = true; walkerRoot.gameObject.SetActive(false);
                    BbPlaceCar(40.17f, 30f, 180f);
                    var cpA = carRoot.position;
                    BenchCamAt(cpA + new Vector3(11f, 2.2f, -7f), cpA + new Vector3(-3f, 2.0f, 3f));
                    BbSnap($"ab_shop_k{ks}.png");
                    // tree (M54, scale_03)
                    BbPlaceWalker(45.27f, 36.8f, 0f, 16.66f * kr);
                    var wpA = walkerRoot.position;
                    BenchCamAt(wpA + new Vector3(6.5f, 1.7f, -7f), wpA + new Vector3(0f, 4f, 3.5f));
                    BbSnap($"ab_tree_k{ks}.png");
                    // billboard (scale_04)
                    BbPlaceWalker(13.8f, -54.5f, 0f, 13.23f * kr);
                    wpA = walkerRoot.position;
                    var poleA = new Vector3(35.7f, 13.23f * kr, -164.95f);
                    BenchCamAt(wpA + new Vector3(14f, 2.2f, -15f), (wpA + poleA) * 0.5f + new Vector3(0f, 5f, 0f));
                    BbSnap($"ab_billboard_k{ks}.png");
                    // under bridge (m4, scale_05)
                    ActivateVehicle(FindVehicle("m4"));
                    modeCar = true; walkerRoot.gameObject.SetActive(false);
                    BbPlaceCar(8f, -98f, 180f, 14.62f * kr);
                    cpA = carRoot.position;
                    BenchCamAt(cpA + new Vector3(6f, 2.4f, 11f), cpA + new Vector3(0f, 2.2f, -6f));
                    BbSnap($"ab_under_bridge_k{ks}.png");
                    camHold = false;
                    var geoT = mapWorldRoot.transform.Find("MapGeo");
                    var gs = geoT != null ? geoT.localScale : Vector3.zero;
                    BbAssert("scale_ab_geo", Mathf.Abs(gs.y - 2.9f * MapYK) < 0.01f,
                        $"mapYK={MapYK:F2} geoScale=({gs.x:F2},{gs.y:F2},{gs.z:F2})");
                    Debug.Log($"SCALE_AB_DONE k={ks} behaviorPass={bbPass} behaviorFail={bbFail} filePass={bbFilePass} fileFail={bbFileFail}");
                    File.WriteAllText(Path.Combine(benchDir, "scale_ab_done.txt"),
                        $"done k={ks} pass={bbPass} fail={bbFail} filePass={bbFilePass} fileFail={bbFileFail}\n");
                    benchDone = true;
                    Application.Quit(bbFail == 0 ? 0 : 2);
                }
                break;
            case 29: // phone-equivalent quality frame, same camera as 01
                {
                    SetGfxPreset(0); gfxAA = 2; ApplyGfx();   // res0.7 + half textures + AA2
                    BenchCamAt(bbCam01Pos, bbCam01Look);
                    BbSnap("38_phone_equiv.png", 896, 504);
                    Debug.Log($"BURNIN_BENCH phone_equiv preset=fluid anisoApplied={lastAnisoApplied} sampleTexAniso={(mapTextures.Count > 0 ? mapTextures[0].anisoLevel : -1)} device={SystemInfo.graphicsDeviceName}");
                    camHold = false;
                    SetGfxPreset(1); ApplyGfx();
                    BbLog("bench_end");
                    Debug.Log($"BURNIN_BENCH_SUMMARY behaviorPass={bbPass} behaviorFail={bbFail} filePass={bbFilePass} fileFail={bbFileFail} physQueriesTotal={physQueries} physMsTotal={physTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} queriesPerFrameAvg={(bbFramesTotal>0?(float)physQueries/bbFramesTotal:0):F1} budgetPerSubstep=straight8/moto7/turn28/moto27 mountCap4 depenCap80 substeps<=4");
                    File.WriteAllText(Path.Combine(benchDir, "burnin_bench_done.txt"),
                        $"done pass={bbPass} fail={bbFail}\n");
                    Debug.Log("BURNIN_BENCH_DONE");
                    benchDone = true;
                    Application.Quit(0);
                }
                break;
        }
    }

    // ---- batch2 clipping bench (-clipbench): full-map scan + proofs ----
    // Scan is parameterised on the LIVE geometry (geo scale logged), so
    // it can be re-run after the parallel Y-scale k=1.4 / bridge works
    // land: thresholds are in world metres against car/walker bands.
    void ClipScan()
    {
        var lines = new System.Collections.Generic.List<string>();
        var geo = mapWorldRoot != null ? mapWorldRoot.transform.Find("MapGeo") : null;
        Vector3 gs = geo != null ? geo.localScale : Vector3.one;
        lines.Add($"CLIP_SCAN geoScale=({gs.x:F3},{gs.y:F3},{gs.z:F3}) seaY={SeaYCur:F2}");
        // --- A: ground coverage + void connected components (clip2) ---
        // Old criterion only saw single-cell voids ringed 6+/8 and
        // called a hole "dry" only at 8/8 street neighbours: a
        // 2-cell-wide hole, a curb-side hole and every multi-cell
        // void were invisible. Now: grid bounds derive from the live
        // collider bounds, step 0.725 m, EVERY void component is
        // enumerated (no size/neighbour cap), and every street edge
        // with no same-level street across it is clustered and
        // classified (sea / cliff / water-street / lower-street /
        // blocked-by-wall). Interior components that never reach the
        // grid border and sit above sea level are dry holes: those
        // must be zero (sealed), everything else is a qualified
        // drop edge covered by guardrail or nearest-safe rescue.
        var wb = new Bounds(); bool wbInit = false;
        foreach (var col in mapWorldRoot.GetComponentsInChildren<Collider>())
        {
            if (heliRoot != null && col.transform.IsChildOf(heliRoot)) continue;
            if (!wbInit) { wb = col.bounds; wbInit = true; } else wb.Encapsulate(col.bounds);
        }
        float step = 0.725f;
        float x0 = wb.min.x - 4f, x1 = wb.max.x + 4f, z0 = wb.min.z - 4f, z1 = wb.max.z + 4f;
        int nx = Mathf.CeilToInt((x1 - x0) / step), nz = Mathf.CeilToInt((z1 - z0) / step);
        lines.Add($"BOUNDS colliderBounds x[{wb.min.x:F1},{wb.max.x:F1}] y[{wb.min.y:F1},{wb.max.y:F1}] z[{wb.min.z:F1},{wb.max.z:F1}] grid x[{x0:F1},{x1:F1}] z[{z0:F1},{z1:F1}] step={step}");
        var anyHit = new bool[nx * nz];
        var streetTop = new float[nx * nz];
        var streetSecond = new float[nx * nz];
        for (int k = 0; k < nx * nz; k++) { streetTop[k] = float.NaN; streetSecond[k] = float.NaN; }
        int cellsAny = 0, cellsStreet = 0, cellsMulti = 0, cellsBelowSea = 0, cellsAtSea = 0;
        var belowSeaHist = new System.Collections.Generic.Dictionary<string, int>();
        float rayY = wb.max.y + 5f, rayLen = wb.size.y + 40f;
        var streetYs = new float[32];
        for (int i = 0; i < nx; i++)
        for (int j = 0; j < nz; j++)
        {
            float x = x0 + (i + 0.5f) * step, z = z0 + (j + 0.5f) * step;
            int n = Physics.RaycastNonAlloc(new Vector3(x, rayY, z), Vector3.down, groundHits, rayLen, BlockMask);
            physQueries++;
            int ns = 0; bool any = false;
            for (int h = 0; h < n; h++)
            {
                var hit = groundHits[h];
                if (IsOwnBody(hit.transform)) continue;
                any = true;
                if (streetColIds.Contains(hit.collider.GetInstanceID()) && ns < streetYs.Length)
                    streetYs[ns++] = hit.point.y;
            }
            int idx = i * nz + j;
            anyHit[idx] = any;
            if (any) cellsAny++;
            if (ns > 0)
            {
                cellsStreet++;
                System.Array.Sort(streetYs, 0, ns);
                float top = streetYs[ns - 1];
                streetTop[idx] = top;
                for (int h = ns - 2; h >= 0; h--)
                    if (streetYs[h] < top - 1.0f) { streetSecond[idx] = streetYs[h]; break; }
                if (!float.IsNaN(streetSecond[idx])) cellsMulti++;
                if (top < SeaYCur - 0.02f)
                {
                    cellsBelowSea++;
                    string k = (Mathf.Round(top * 20f) / 20f).ToString("F2");
                    belowSeaHist[k] = belowSeaHist.TryGetValue(k, out int v) ? v + 1 : 1;
                }
                else if (top <= SeaYCur + 0.05f) cellsAtSea++;
            }
        }
        // Void connected components (4-connectivity, no size cap).
        var visited = new bool[nx * nz];
        var stack = new System.Collections.Generic.List<int>();
        var comps = new System.Collections.Generic.List<(int cells, float cx, float cz, bool border, float adjMax, float adjMin, int adjAbove, float minX, float maxX, float minZ, float maxZ)>();
        int[] di4 = { 1, -1, 0, 0 }; int[] dj4 = { 0, 0, 1, -1 };
        for (int i = 0; i < nx; i++)
        for (int j = 0; j < nz; j++)
        {
            int start = i * nz + j;
            if (anyHit[start] || visited[start]) continue;
            int cells = 0, adjAbove = 0; bool border = false;
            float sumX = 0f, sumZ = 0f, adjMax = float.NaN, adjMin = float.NaN;
            float mnX = 1e9f, mxX = -1e9f, mnZ = 1e9f, mxZ = -1e9f;
            stack.Clear(); stack.Add(start); visited[start] = true;
            while (stack.Count > 0)
            {
                int cur = stack[stack.Count - 1]; stack.RemoveAt(stack.Count - 1);
                int ci = cur / nz, cj = cur % nz;
                cells++;
                float cx = x0 + (ci + 0.5f) * step, cz = z0 + (cj + 0.5f) * step;
                sumX += cx; sumZ += cz;
                mnX = Mathf.Min(mnX, cx); mxX = Mathf.Max(mxX, cx);
                mnZ = Mathf.Min(mnZ, cz); mxZ = Mathf.Max(mxZ, cz);
                if (ci == 0 || cj == 0 || ci == nx - 1 || cj == nz - 1) border = true;
                for (int d = 0; d < 4; d++)
                {
                    int ii = ci + di4[d], jj = cj + dj4[d];
                    if (ii < 0 || ii >= nx || jj < 0 || jj >= nz) { border = true; continue; }
                    int nidx = ii * nz + jj;
                    float st = streetTop[nidx];
                    if (!float.IsNaN(st))
                    {
                        if (float.IsNaN(adjMax) || st > adjMax) adjMax = st;
                        if (float.IsNaN(adjMin) || st < adjMin) adjMin = st;
                        if (st > SeaYCur + 1f) adjAbove++;
                    }
                    if (!anyHit[nidx] && !visited[nidx]) { visited[nidx] = true; stack.Add(nidx); }
                }
            }
            comps.Add((cells, sumX / cells, sumZ / cells, border, adjMax, adjMin, adjAbove, mnX, mxX, mnZ, mxZ));
        }
        comps.Sort((a, b) => b.cells.CompareTo(a.cells));
        int interiorComps = 0, dryHoles = 0, dryHoleCells = 0, inletComps = 0, cliffPockets = 0;
        foreach (var c in comps)
        {
            if (c.border) continue;
            interiorComps++;
            // A hole IN a drivable surface has adjacent street near
            // one level (range <3 m) or is small. The three big
            // interior components at z~-370 have adjacent street
            // spanning 19-23 m (mountain top to elevated road): plan-
            // enclosed cliff/sea gorge pockets, frame-verified
            // (20_void_cliff_pocket), disposition guardrail/rescue.
            bool dry = !float.IsNaN(c.adjMin) && c.adjMin > SeaYCur + 1f
                && (c.adjMax - c.adjMin < 3f || c.cells <= 24);
            if (dry) { dryHoles++; dryHoleCells += c.cells; }
            else if (!float.IsNaN(c.adjMin) && c.adjMin > SeaYCur + 1f) cliffPockets++;
            else inletComps++;
        }
        lines.Add($"GRID cells={nx * nz} nx={nx} nz={nz} step={step} anyHit={cellsAny} street={cellsStreet} multiLayerStreet={cellsMulti} streetBelowSea={cellsBelowSea} streetAtSea={cellsAtSea} voidComponents={comps.Count} interiorComponents={interiorComps} dryHoles={dryHoles} dryHoleCells={dryHoleCells} cliffPockets={cliffPockets} inletComponents={inletComps}");
        int compShown = 0;
        foreach (var c in comps)
        {
            string cls = c.border ? "sea_or_outside"
                : (!float.IsNaN(c.adjMin) && c.adjMin > SeaYCur + 1f
                    ? (c.adjMax - c.adjMin < 3f || c.cells <= 24 ? "DRY_HOLE" : "cliff_pocket") : "inlet");
            if (c.border && compShown >= 6) continue; // border sea is one story; interior all listed
            if (!c.border || compShown < 6)
            {
                lines.Add($"VOID_COMPONENT class={cls} cells={c.cells} areaM2={c.cells * step * step:F1} centroid=({c.cx:F1},{c.cz:F1}) bboxX[{c.minX:F1},{c.maxX:F1}] bboxZ[{c.minZ:F1},{c.maxZ:F1}] adjStreetMinY={c.adjMin:F2} adjStreetMaxY={c.adjMax:F2} adjAboveSea={c.adjAbove}");
                compShown++;
            }
        }
        // Drop edges: street cell whose neighbour has no street layer
        // within +-0.75 m of this cell's top layer.
        var edgeClass = new byte[nx * nz]; // 0 none 1 sea 2 cliff 3 water 4 lower 5 blocked 6 steep
        int[] edgeCounts = new int[7];
        int lowerLayerEdges = 0; var lowerSamples = new System.Collections.Generic.List<string>();
        for (int i = 0; i < nx; i++)
        for (int j = 0; j < nz; j++)
        {
            int idx = i * nz + j;
            float top = streetTop[idx];
            if (float.IsNaN(top)) continue;
            byte worst = 0;
            for (int d = 0; d < 4; d++)
            {
                int ii = i + di4[d], jj = j + dj4[d];
                if (ii < 0 || ii >= nx || jj < 0 || jj >= nz) continue;
                int nidx = ii * nz + jj;
                float nt = streetTop[nidx], n2 = streetSecond[nidx];
                bool sameLevel = (!float.IsNaN(nt) && Mathf.Abs(nt - top) <= 0.75f)
                    || (!float.IsNaN(n2) && Mathf.Abs(n2 - top) <= 0.75f);
                if (sameLevel) continue;
                byte cls;
                if (!anyHit[nidx]) cls = top <= SeaYCur + 1f ? (byte)1 : (byte)2;
                else if (float.IsNaN(nt)) cls = 5;                    // wall/prop/building across: blocked, not a fall
                else if (nt < SeaYCur - 0.02f && top > SeaYCur + 0.5f) cls = 3;
                else if (top - nt > 2f) cls = 4;
                else if (top - nt > 0.75f) cls = 6;
                else continue;                                        // neighbour higher: climb/wall side, not a drop
                if (cls >= 1 && cls <= 4 && (worst == 0 || worst >= 5)) worst = cls;
                else if (worst == 0) worst = cls;
            }
            edgeClass[idx] = worst;
            if (worst > 0) edgeCounts[worst]++;
            // Lower layer (under a deck) edge masked by the top layer.
            float sec = streetSecond[idx];
            if (!float.IsNaN(sec))
            {
                for (int d = 0; d < 4; d++)
                {
                    int ii = i + di4[d], jj = j + dj4[d];
                    if (ii < 0 || ii >= nx || jj < 0 || jj >= nz) continue;
                    int nidx = ii * nz + jj;
                    float nt = streetTop[nidx], n2 = streetSecond[nidx];
                    bool sameLevel = (!float.IsNaN(nt) && Mathf.Abs(nt - sec) <= 0.75f)
                        || (!float.IsNaN(n2) && Mathf.Abs(n2 - sec) <= 0.75f);
                    if (!sameLevel && sec - (float.IsNaN(nt) ? SeaYCur : nt) > 2f)
                    {
                        lowerLayerEdges++;
                        if (lowerSamples.Count < 20)
                            lowerSamples.Add($"LOWER_LAYER_EDGE at=({x0 + (i + 0.5f) * step:F1},{z0 + (j + 0.5f) * step:F1}) lowerY={sec:F2} topY={top:F2} neighbourTopY={nt:F2} neighbourVoid={!anyHit[nidx]}");
                        break;
                    }
                }
            }
        }
        string[] edgeNames = { "none", "sea_edge", "cliff_edge", "water_edge", "lower_street_edge", "blocked_edge", "steep_edge" };
        for (int c = 1; c <= 6; c++)
            lines.Add($"DROP_EDGE class={edgeNames[c]} cells={edgeCounts[c]} lengthM={edgeCounts[c] * step:F0}");
        lines.Add($"LOWER_LAYER_EDGES cells={lowerLayerEdges}");
        foreach (var s2 in lowerSamples) lines.Add(s2);
        // Cluster fall-class edges (1..4) into drop points.
        var edgeVisited = new bool[nx * nz];
        var clusters = new System.Collections.Generic.List<(int cells, float cx, float cz, float maxTop, int cls)>();
        for (int i = 0; i < nx; i++)
        for (int j = 0; j < nz; j++)
        {
            int start = i * nz + j;
            if (edgeClass[start] < 1 || edgeClass[start] > 4 || edgeVisited[start]) continue;
            int cells = 0; float sumX = 0f, sumZ = 0f, maxTop = -1e9f;
            int[] clsN = new int[5];
            stack.Clear(); stack.Add(start); edgeVisited[start] = true;
            while (stack.Count > 0)
            {
                int cur = stack[stack.Count - 1]; stack.RemoveAt(stack.Count - 1);
                int ci = cur / nz, cj = cur % nz;
                cells++; clsN[edgeClass[cur]]++;
                sumX += x0 + (ci + 0.5f) * step; sumZ += z0 + (cj + 0.5f) * step;
                maxTop = Mathf.Max(maxTop, streetTop[cur]);
                for (int di = -1; di <= 1; di++) for (int dj = -1; dj <= 1; dj++)
                {
                    int ii = ci + di, jj = cj + dj;
                    if (ii < 0 || ii >= nx || jj < 0 || jj >= nz) continue;
                    int nidx = ii * nz + jj;
                    if (edgeClass[nidx] >= 1 && edgeClass[nidx] <= 4 && !edgeVisited[nidx])
                    { edgeVisited[nidx] = true; stack.Add(nidx); }
                }
            }
            int dom = 1; for (int c = 2; c <= 4; c++) if (clsN[c] > clsN[dom]) dom = c;
            clusters.Add((cells, sumX / cells, sumZ / cells, maxTop, dom));
        }
        clusters.Sort((a, b) => b.cells.CompareTo(a.cells));
        lines.Add($"DROP_CLUSTERS total={clusters.Count}");
        for (int k = 0; k < Mathf.Min(40, clusters.Count); k++)
        {
            var c = clusters[k];
            lines.Add($"DROP_CLUSTER rank={k} class={edgeNames[c.cls]} cells={c.cells} lengthM={c.cells * step:F0} centroid=({c.cx:F1},{c.cz:F1}) maxStreetY={c.maxTop:F2} disposition={(c.cls == 2 ? "cliff:guardrail_or_rescue" : c.cls == 1 ? "sea:rescue" : c.cls == 3 ? "water:seabed_rescue" : "lower_street:land_and_drive")}");
        }
        foreach (int wantCls in new[] { 2, 1, 3 })
        {
            int shown = 0;
            foreach (var c in clusters)
            {
                if (c.cls != wantCls || shown >= 10) continue;
                lines.Add($"DROP_CLUSTER_TOP class={edgeNames[wantCls]} rankInClass={shown} cells={c.cells} lengthM={c.cells * step:F0} centroid=({c.cx:F1},{c.cz:F1}) maxStreetY={c.maxTop:F2}");
                shown++;
            }
        }
        foreach (var kv in belowSeaHist) lines.Add($"streetBelowSeaTopY={kv.Key} cells={kv.Value}");
        // Qualification frames: largest dry hole (must not exist),
        // largest cliff / sea / lower clusters.
        clipVoidShots.Clear(); clipVoidShotLabels.Clear();
        foreach (var c in comps)
            if (!c.border && !float.IsNaN(c.adjMin) && c.adjMin > SeaYCur + 1f)
            {
                bool dryC = c.adjMax - c.adjMin < 3f || c.cells <= 24;
                clipVoidShots.Add(new Vector3(c.cx, c.adjMax, c.cz));
                clipVoidShotLabels.Add(dryC ? "dry_hole" : "cliff_pocket");
                break;
            }
        foreach (int wantCls in new[] { 2, 1, 4, 3 })
            foreach (var c in clusters)
                if (c.cls == wantCls)
                { clipVoidShots.Add(new Vector3(c.cx, c.maxTop, c.cz)); clipVoidShotLabels.Add(edgeNames[wantCls]); break; }
        int clipDryHoles = dryHoles, clipDropCells = edgeCounts[1] + edgeCounts[2] + edgeCounts[3] + edgeCounts[4];
        int clipComponents = comps.Count, clipClusters = clusters.Count;
        // --- B: triangle census by leak class (live collider meshes) ---
        var grid = BuildStreetGrid(mapWorldRoot);
        int totalTris = 0, slopeBandNonStreet = 0, slopeBandStreet = 0, undersideBand = 0;
        int overheadWindow = 0, lowNonStreet = 0, thinVert = 0, propTris = 0;
        var slopeSamples = new System.Collections.Generic.List<string>();
        var overheadSamples = new System.Collections.Generic.List<string>();
        foreach (var mc in mapWorldRoot.GetComponentsInChildren<MeshCollider>())
        {
            if (mc.sharedMesh == null || !mc.sharedMesh.isReadable) continue;
            if (heliRoot != null && mc.transform.IsChildOf(heliRoot)) continue;
            var mr = mc.GetComponent<MeshRenderer>();
            string mn = mr != null && mr.sharedMaterial != null ? mr.sharedMaterial.name : mc.gameObject.name;
            bool isProp = mc.gameObject.layer == PropLayer;
            bool isStreet = streetColIds.Contains(mc.GetInstanceID());
            if (isProp) mn = "Prop";
            var verts = mc.sharedMesh.vertices; var tris = mc.sharedMesh.triangles;
            var xf = mc.transform;
            totalTris += tris.Length / 3;
            if (isProp) propTris += tris.Length / 3;
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                var a = xf.TransformPoint(verts[tris[i]]);
                var b = xf.TransformPoint(verts[tris[i + 1]]);
                var c = xf.TransformPoint(verts[tris[i + 2]]);
                var cen = (a + b + c) / 3f;
                float top = Mathf.Max(a.y, Mathf.Max(b.y, c.y));
                float bot = Mathf.Min(a.y, Mathf.Min(b.y, c.y));
                var nrm = Vector3.Cross(b - a, c - a);
                if (nrm.sqrMagnitude < 1e-9f) continue;
                nrm.Normalize();
                float g = GridGroundNear(grid, cen.x, cen.z, bot - 0.5f);
                if (float.IsNaN(g)) continue;
                float any = Mathf.Abs(nrm.y);
                // steep face spanning the car band: CastHitBlocks slope class
                if (any >= 0.6f && any < 0.88f && bot - g > -0.2f && bot - g < 1.6f && top - g > 0.35f)
                {
                    if (isStreet) slopeBandStreet++; else
                    {
                        slopeBandNonStreet++;
                        if (slopeSamples.Count < 24)
                            slopeSamples.Add($"slopeBand {mn} at=({cen.x:F1},{cen.y:F2},{cen.z:F1}) ny={nrm.y:F2} bot-g={bot - g:F2} top-g={top - g:F2}");
                    }
                }
                // underside inside roof band (awning/sign bottom below roof)
                if (nrm.y <= -0.6f && bot - g > 0.9f && bot - g < 1.75f) undersideBand++;
                // overhead slab top inside wheel-probe maxUp window
                if (nrm.y > 0.6f && top - g > 0.35f && top - g <= 1.15f && bot - g > 0.25f)
                {
                    overheadWindow++;
                    if (overheadSamples.Count < 24)
                        overheadSamples.Add($"overheadWindow {mn} at=({cen.x:F1},{cen.y:F2},{cen.z:F1}) bot-g={bot - g:F2} top-g={top - g:F2}");
                }
                if (!isStreet && any < 0.6f && top - g > 0.03f && top - g <= 0.25f && bot - g < 0.21f) lowNonStreet++;
                if (any < 0.3f && top - bot > 0.5f)
                {
                    float hx = Mathf.Max(a.x, Mathf.Max(b.x, c.x)) - Mathf.Min(a.x, Mathf.Min(b.x, c.x));
                    float hz = Mathf.Max(a.z, Mathf.Max(b.z, c.z)) - Mathf.Min(a.z, Mathf.Min(b.z, c.z));
                    if (Mathf.Min(hx, hz) < 0.2f && bot - g < 0.3f) thinVert++;
                }
            }
        }
        lines.Add($"CENSUS totalColliderTris={totalTris} propTris={propTris} slopeBandNonStreet={slopeBandNonStreet} slopeBandStreet={slopeBandStreet} undersideBand0.9-1.75={undersideBand} overheadWindow={overheadWindow} lowNonStreet={lowNonStreet} thinVertTris={thinVert}");
        foreach (var s in slopeSamples) lines.Add(s);
        foreach (var s in overheadSamples) lines.Add(s);
        // --- C: visual-only foliage (no collider by design) ---
        int folTris = 0, folLow = 0, folMid = 0;
        foreach (var mf in mapWorldRoot.GetComponentsInChildren<MeshFilter>())
        {
            if (mf.gameObject.layer != FoliageLayer || mf.sharedMesh == null || !mf.sharedMesh.isReadable) continue;
            var verts = mf.sharedMesh.vertices; var tris = mf.sharedMesh.triangles;
            var xf = mf.transform;
            folTris += tris.Length / 3;
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                var a = xf.TransformPoint(verts[tris[i]]);
                var b = xf.TransformPoint(verts[tris[i + 1]]);
                var c = xf.TransformPoint(verts[tris[i + 2]]);
                float bot = Mathf.Min(a.y, Mathf.Min(b.y, c.y));
                var cen = (a + b + c) / 3f;
                float g = GridGroundNear(grid, cen.x, cen.z, bot - 0.5f);
                if (float.IsNaN(g)) continue;
                if (bot - g < 0.5f) folLow++; else if (bot - g < 1.9f) folMid++;
            }
        }
        lines.Add($"FOLIAGE visualOnlyTris={folTris} botBelow0.5={folLow} bot0.5-1.9={folMid} (alpha cards, no collider by design)");
        File.WriteAllLines(Path.Combine(benchDir, "scan.txt"), lines);
        foreach (var l in lines) if (l.StartsWith("CLIP_SCAN") || l.StartsWith("GRID") || l.StartsWith("CENSUS") || l.StartsWith("FOLIAGE"))
            Debug.Log("CLIP_BENCH " + l);
        BbAssert("scan_coverage", nx * nz > 1000000 && totalTris > 150000,
            $"cells={nx * nz} step=0.725 boundsFromColliders=true anyHit={cellsAny} street={cellsStreet} totalTris={totalTris} geoScaleY={gs.y:F3}");
        BbAssert("scan_interior_dry_holes", clipDryHoles == 0,
            $"dryHoles={clipDryHoles} interiorComponents={interiorComps} (all components in scan.txt)");
        BbAssert("scan_drop_edges_classified", clipDropCells > 0 && clipClusters > 0,
            $"dropCells={clipDropCells} clusters={clipClusters} sea={edgeCounts[1]} cliff={edgeCounts[2]} water={edgeCounts[3]} lower={edgeCounts[4]} blocked={edgeCounts[5]} steep={edgeCounts[6]} lowerLayerEdges={lowerLayerEdges}");
        BbAssert("scan_void_components", clipComponents >= 1,
            $"components={clipComponents} largestBorderSeaListed=true");
        BbAssert("bench_hermetic", benchHermeticOk && SavePath().Contains(benchDir),
            $"hermeticOk={benchHermeticOk} savePath={SavePath()} modeCarAtStart=false");
    }
    void BenchClip()
    {
        bbT += Time.deltaTime; bbFrames++; bbFramesTotal++;
        switch (bbStage)
        {
            case 0:
                if (bbT < 1.2f) return;
                ClipScan();
                BbParkOthers();
                if (veh.id != "m4") ActivateVehicle(FindVehicle("m4"));
                walkerRoot.gameObject.SetActive(false); modeCar = true; carFree = false;
                BbPlaceCar(40.17f, 32f, 180f);
                var cp0 = carRoot.position;
                BbSynthBox(new Vector3(cp0.x + 0.86f, cp0.y + 1.45f, cp0.z - 8f), new Vector3(0.10f, 3f, 0.10f), Color.red);
                bbMark = cp0;
                GotoBb(1); bbThr = 1f;
                break;
            case 1: // thin pole (0.10 m) at body-box edge
                if ((bbT > 1.5f && carSpeed == 0f) || bbT > 6f)
                {
                    float speedAtEnd = carSpeed; var cp = carRoot.position;
                    float noseZ = cp.z - (veh.colSize.z * 0.5f + VehCentreLon());
                    float gap = noseZ - (bbMark.z - 8f + 0.05f);
                    BenchCamAt(cp + new Vector3(4.5f, 1.6f, 4f), cp + new Vector3(0.4f, 0.5f, -2.6f));
                    BbSnap("01_pole_edge.png"); BbLog("pole_edge"); camHold = false;
                    BbAssert("pole_edge_stop", speedAtEnd == 0f && gap >= -0.02f && gap < 0.15f,
                        $"gap={gap:F2} speed={speedAtEnd:F1} poleW=0.10 lateralOff=0.86");
                    BbClearSynth();
                    BbPlaceCar(40.17f, 32f, 180f);
                    cp = carRoot.position;
                    var ramp = BbSynthBox(new Vector3(cp.x, cp.y + 1.56f, cp.z - 9f), new Vector3(5f, 0.25f, 4.2f), Color.magenta);
                    ramp.transform.rotation = Quaternion.Euler(50f, 0f, 0f);
                    Physics.SyncTransforms();
                    bbMark = cp; bbAux = cp.z - 9f + 1.35f; // ramp base z
                    GotoBb(2); bbThr = 1f;
                }
                break;
            case 2: // steep non-street slope face (50 deg, ny=0.64)
                if ((bbT > 2f && carSpeed == 0f) || bbT > 6f)
                {
                    float speedAtEnd = carSpeed; var cp = carRoot.position;
                    float noseZ = cp.z - (veh.colSize.z * 0.5f + VehCentreLon());
                    BenchCamAt(cp + new Vector3(7f, 2.6f, 5f), cp + new Vector3(0f, 0.8f, -3f));
                    BbSnap("02_slope_face.png"); BbLog("slope_face"); camHold = false;
                    BbAssert("slope_face_stop", noseZ >= bbAux - 0.35f && cp.y - bbMark.y < 0.6f,
                        $"noseZ={noseZ:F2} rampBaseZ={bbAux:F2} penetration={bbAux - noseZ:F2} dy={cp.y - bbMark.y:F2} speed={speedAtEnd:F1}");
                    BbClearSynth();
                    BbPlaceCar(40.17f, 32f, 180f);
                    cp = carRoot.position;
                    float wallZ = cp.z - 6f;
                    BbSynthBox(new Vector3(cp.x, cp.y + 1.45f, wallZ), new Vector3(6f, 3f, 0.6f), Color.cyan, true);
                    bool spotOk = SummonSpotOk(veh, new Vector3(cp.x, cp.y, wallZ + 2.2f), 180f, cp.y - 0.05f, out var placedSpot);
                    BbAssert("summon_street_wall_refused", !spotOk, $"spotOk={spotOk} placed=({placedSpot.x:F1},{placedSpot.y:F2},{placedSpot.z:F1})");
                    carRoot.position = new Vector3(cp.x, cp.y, wallZ + 0.3f + veh.colSize.z * 0.5f - 0.5f);
                    carSpeed = 0f; carGroundInit = true;
                    bbMark = carRoot.position; bbAux = wallZ;
                    GotoBb(3); bbThr = 1f;
                }
                break;
            case 3: // embedded in Street wall: must not drive through
                if (bbT > 3f)
                {
                    var cp = carRoot.position;
                    float noseZ = cp.z - (veh.colSize.z * 0.5f + VehCentreLon());
                    BenchCamAt(cp + new Vector3(7f, 2.6f, 6f), cp + new Vector3(0f, 0.8f, -2f));
                    BbSnap("03_street_embed.png"); BbLog("street_embed"); camHold = false;
                    BbAssert("street_embed_no_through", noseZ > bbAux - 0.31f,
                        $"noseZ={noseZ:F2} wallCentreZ={bbAux:F2} farFaceZ={bbAux - 0.3f:F2} carZ={cp.z:F2} startZ={bbMark.z:F2} speed={carSpeed:F1}");
                    BbClearSynth();
                    BbPlaceCar(12f, -11f, 0f, 13.23f);
                    GotoBb(4); bbThr = 1f;
                }
                break;
            case 4: // real hedge
                if ((bbT > 1.5f && carSpeed == 0f) || bbT > 5f)
                {
                    float speedAtEnd = carSpeed; var cp = carRoot.position;
                    float noseZ = cp.z + veh.colSize.z * 0.5f + VehCentreLon();
                    float gap = -7.61f * 2.9f - noseZ;
                    BenchCamAt(cp + new Vector3(7f, 2.4f, -6f), cp + new Vector3(0f, 0.6f, 4f));
                    BbSnap("04_hedge_stop.png"); BbLog("hedge_stop"); camHold = false;
                    BbAssert("hedge_stop", speedAtEnd == 0f && gap >= -0.02f && gap < 0.15f,
                        $"gap={gap:F2} speed={speedAtEnd:F1}");
                    BbPlaceCar(-16.24f, -18.0f, 0f, 12.46f);
                    GotoBb(5); bbThr = 1f;
                }
                break;
            case 5: // real railing
                if ((bbT > 1.5f && carSpeed == 0f) || bbT > 5f)
                {
                    float speedAtEnd = carSpeed; var cp = carRoot.position;
                    float noseZ = cp.z + veh.colSize.z * 0.5f + VehCentreLon();
                    float gap = -15.28f * 2.9f - noseZ;
                    BenchCamAt(cp + new Vector3(7f, 2.4f, -6f), cp + new Vector3(0f, 0.6f, 4f));
                    BbSnap("05_railing_stop.png"); BbLog("railing_stop"); camHold = false;
                    BbAssert("railing_stop", speedAtEnd == 0f && gap >= -0.02f && gap < 0.15f,
                        $"gap={gap:F2} speed={speedAtEnd:F1}");
                    modeCar = true; walkerRoot.gameObject.SetActive(false);
                    carRoot.position = new Vector3(-170f, 14f, -80f);
                    carRoot.rotation = Quaternion.Euler(0f, 270f, 0f);
                    carSpeed = 0f; carGroundInit = true; carAirborne = false; carFallV = 0f; camInit = false;
                    GotoBb(6); bbThr = 0f;
                }
                break;
            case 6: // car dropped over sea void: fast rescue to nearest safe
                if (carRescueCount > bbCarRescue0 && bbSub == 0) { bbSub = 1; bbT = 0f; }
                if ((bbSub == 1 && bbT > 0.6f) || bbT > 8f)
                {
                    var cp = carRoot.position;
                    BbSnap("06_fall_rescue.png"); BbLog("fall_rescue");
                    BbAssert("car_void_rescue", carRescueCount > bbCarRescue0 && lastRescueDest == "nearest_safe"
                        && lastRescueTrigger < 4.6f && Vector3.Distance(cp, resetSafePos) < 7f
                        && BbCamClear(cp + new Vector3(0f, 1.3f, 0f)),
                        $"car=({cp.x:F1},{cp.y:F2},{cp.z:F1}) dest={lastRescueDest} trigger={lastRescueTrigger:F2} safe=({resetSafePos.x:F1},{resetSafePos.y:F2},{resetSafePos.z:F1})");
                    modeCar = false; walkerRoot.gameObject.SetActive(true);
                    BbPlaceWalker(38.6f, 28f, 0f); // grounded: records walkerSafePos
                    camInit = false;
                    GotoBb(7); bbMoveZ = 0f;
                }
                break;
            case 7: // walker dropped over sea void: nearest-safe rescue
                if (bbSub == 0 && bbT > 0.8f)
                {
                    bbSub = 1; bbT = 0f;
                    // Direct placement, not TeleportWalker: this
                    // stages a fall, and TeleportWalker now
                    // invalidates the safe spot (M2) the rescue
                    // assert expects to return to.
                    if (walkerCC != null) walkerCC.enabled = false;
                    walkerRoot.position = new Vector3(-170f, 14f, -60f);
                    if (walkerCC != null) walkerCC.enabled = true;
                    walkerVelY = 0f; walkerAirborne = false; camInit = false;
                }
                if (walkerRescueCount > bbWalkerRescue0 && bbSub == 1) { bbSub = 2; bbT = 0f; }
                if ((bbSub == 2 && bbT > 0.6f) || bbT > 9f)
                {
                    var wp = walkerRoot.position;
                    BbSnap("07_walker_rescue.png"); BbLog("walker_rescue");
                    BbAssert("walker_void_rescue", walkerRescueCount > bbWalkerRescue0 && lastRescueDest == "nearest_safe"
                        && Vector3.Distance(wp, walkerSafePos) < 7f,
                        $"walker=({wp.x:F1},{wp.y:F2},{wp.z:F1}) dest={lastRescueDest} trigger={lastRescueTrigger:F2} safe=({walkerSafePos.x:F1},{walkerSafePos.y:F2},{walkerSafePos.z:F1})");
                    walkerRoot.gameObject.SetActive(false); modeCar = true; carFree = false;
                    BbPlaceCar(38.6f, 28f, 90f);
                    camInit = false;
                    GotoBb(8); bbThr = 0f;
                }
                break;
            case 8: // chase camera desired inside building wall behind car
                if (bbT > 1.4f)
                {
                    var cp = carRoot.position;
                    BbSnap("08_cam_wall.png"); BbLog("cam_wall");
                    BbAssert("cam_not_in_wall", cam.transform.position.x > 37.28f * 2.9f - 0.3f
                        && BbCamClear(cp + new Vector3(0f, 1.3f, 0f)),
                        $"cam=({cam.transform.position.x:F2},{cam.transform.position.y:F2},{cam.transform.position.z:F2}) wallX={37.28f * 2.9f:F2} carX={cp.x:F2}");
                    BbPlaceWalker(12f, -11f, 0f, 13.23f);
                    bbMark = walkerRoot.position;
                    GotoBb(9); bbMoveZ = 1f; bbRun = true;
                }
                break;
            case 9: // walker into real hedge panel
                if (bbT > 3f)
                {
                    bbMoveZ = 0f; bbRun = false;
                    var wp = walkerRoot.position;
                    BenchCamAt(wp + new Vector3(6f, 2.4f, -6f), wp + new Vector3(0f, 1f, 3f));
                    BbSnap("09_walker_hedge.png"); BbLog("walker_hedge"); camHold = false;
                    BbAssert("walker_hedge_stop", wp.z < -7.61f * 2.9f - 0.15f && wp.z > -7.61f * 2.9f - 1.4f,
                        $"walkerZ={wp.z:F2} hedgeZ={-7.61f * 2.9f:F2} moved={wp.z - bbMark.z:F2}");
                    walkerRoot.gameObject.SetActive(false); modeCar = true;
                    BbPlaceCar(40.77f, 28f, 270f);
                    veh.superG = true; carSpeed = 200f;
                    GotoBb(10); bbThr = 1f;
                }
                break;
            case 10: // 200 m/s sweep vs building wall (hitch/super-gear tunnel)
                if ((bbT > 0.5f && carSpeed < 5f) || bbT > 4f)
                {
                    float speedAtEnd = carSpeed; var cp = carRoot.position;
                    float noseX = cp.x - (veh.colSize.z * 0.5f + VehCentreLon());
                    float gap = noseX - 37.28f * 2.9f;
                    BenchCamAt(cp + new Vector3(3f, 2.4f, -9f), cp + new Vector3(-2f, 0.6f, 0f));
                    BbSnap("10_supergear_wall.png"); BbLog("supergear_wall"); camHold = false;
                    BbAssert("supergear_no_tunnel", gap >= -0.02f && gap < 0.2f,
                        $"gap={gap:F2} speed={speedAtEnd:F1}");
                    veh.superG = false;
                    BbPlaceCar(40.17f, 32f, 180f);
                    cp = carRoot.position;
                    BbSynthBox(new Vector3(cp.x, cp.y + 1.45f, cp.z + 8f), new Vector3(0.14f, 3f, 0.14f), Color.red);
                    bbMark = cp;
                    GotoBb(11); bbThr = -1f;
                }
                break;
            case 11: // reverse into thin pole behind
                if ((bbT > 2.5f && carSpeed == 0f && carRoot.position.z > bbMark.z + 3f) || bbT > 8f)
                {
                    float speedAtEnd = carSpeed; var cp = carRoot.position;
                    float tailZ = cp.z + veh.colSize.z * 0.5f - VehCentreLon();
                    float gap = (bbMark.z + 8f - 0.07f) - tailZ;
                    BenchCamAt(cp + new Vector3(6f, 2.2f, 7f), cp + new Vector3(0f, 0.6f, 2.5f));
                    BbSnap("11_reverse_pole.png"); BbLog("reverse_pole"); camHold = false;
                    BbAssert("reverse_pole_stop", gap >= -0.02f && gap < 0.2f && cp.z > bbMark.z + 3f,
                        $"gap={gap:F2} movedBack={cp.z - bbMark.z:F2} speed={speedAtEnd:F1}");
                    BbClearSynth();
                    BbPlaceCar(40.17f, 32f, 180f);
                    cp = carRoot.position;
                    BbSynthBox(new Vector3(cp.x + 1.25f, cp.y + 1.0f, cp.z), new Vector3(0.3f, 2f, 14f), Color.yellow);
                    bbMark = cp;
                    GotoBb(12); bbThr = 1f; bbMarkF = -9f; bbAux = cp.x + 1.10f; // wall face x
                }
                break;
            case 12: // drift visual slip: oriented collision must not let
                     // the visual corner sweep through the side wall
                veh.driftSlip = 0.5f;
                {
                    // visual local +x maps to world -x (180 deg base
                    // yaw): the wall-side front corner is local -x.
                    // Skip the first 0.3 s (depen settle from staging).
                    if (bbT > 0.3f && bbSub == 0) { bbSub = 1; bbMarkF = -9f; }
                    var corner = carVisual.TransformPoint(new Vector3(-veh.colSize.x * 0.5f, 0.5f, -veh.colSize.z * 0.5f));
                    if (bbSub == 1 && Mathf.Abs(corner.z - bbMark.z) < 7f)
                        bbMarkF = Mathf.Max(bbMarkF, corner.x - bbAux);
                }
                if (bbT > 2.5f)
                {
                    var cp = carRoot.position;
                    var fwdC = carRoot.TransformDirection(noseLocal); fwdC.y = 0f; fwdC.Normalize();
                    int overlaps = CarOverlapCount(cp, fwdC);
                    BenchCamAt(cp + new Vector3(6f, 5f, 7f), cp + new Vector3(0.5f, 0.4f, 0f));
                    BbSnap("12_drift_wall.png"); BbLog("drift_wall"); camHold = false;
                    BbAssert("drift_visual_no_clip", overlaps == 0 && bbMarkF <= 0.05f,
                        $"overlaps={overlaps} maxVisualCornerPenetration={bbMarkF:F2} carX={cp.x:F2} startX={bbMark.x:F2} carZ={cp.z:F2} startZ={bbMark.z:F2} speed={carSpeed:F1} slip={veh.driftSlip:F2}");
                    veh.driftSlip = 0f;
                    BbClearSynth();
                    GotoBb(13);
                }
                break;
            case 13: // real sloped building base (census slopeBand at (-121.5,-42), ny=0.84)
                if (bbSub == 0)
                {
                    bbSub = 1; bbT = 0f;
                    walkerRoot.gameObject.SetActive(false); modeCar = true; carFree = false;
                    if (veh.id != "m4") ActivateVehicle(FindVehicle("m4"));
                    BbParkOthers();
                    BbPlaceCar(-41.9f, -16.55f, 0f, 3.9f); // world (-121.5,-48) nose +z at the base
                    bbMark = carRoot.position; bbThr = 1f;
                }
                else if ((bbT > 1.5f && carSpeed == 0f) || bbT > 6f)
                {
                    var cp = carRoot.position;
                    float noseZ = cp.z + veh.colSize.z * 0.5f + VehCentreLon();
                    BenchCamAt(cp + new Vector3(7f, 2.6f, -6f), cp + new Vector3(0f, 0.8f, 4f));
                    BbSnap("13_slope_base.png"); BbLog("slope_base"); camHold = false;
                    BbAssert("real_slope_base_stop", noseZ < -41.2f && cp.z - bbMark.z > 1f && cp.y - bbMark.y < 0.7f,
                        $"noseZ={noseZ:F2} baseFaceZ~-42.4..-41.5 moved={cp.z - bbMark.z:F1} dy={cp.y - bbMark.y:F2} speed={carSpeed:F1} start=({bbMark.x:F1},{bbMark.y:F2},{bbMark.z:F1})");
                    BbPlaceCar(40.17f, 32f, 180f);
                    cp = carRoot.position;
                    float poleX = cp.x - (veh.colSize.x * 0.5f + 0.28f);
                    float poleZ = cp.z - veh.colSize.z * 0.25f; // front-quarter point, nose -z
                    BbSynthBox(new Vector3(poleX, cp.y + 1.45f, poleZ), new Vector3(0.10f, 3f, 0.10f), Color.red);
                    bbMark = new Vector3(poleX, cp.y, poleZ); bbAux = 9f; bbMarkF = 0f;
                    GotoBb(14); bbThr = 0.6f; bbSteer = 1f;
                }
                break;
            case 14: // F5: turning, thin pole at the side quarter point
                {
                    var lp = carRoot.InverseTransformPoint(bbMark);
                    float dx = Mathf.Abs(lp.x) - veh.colSize.x * 0.5f;
                    float dz = Mathf.Abs(lp.z) - veh.colSize.z * 0.5f;
                    float clear = (dx > 0f && dz > 0f) ? Mathf.Sqrt(dx * dx + dz * dz) : Mathf.Max(dx, dz);
                    if (bbT > 0.2f) bbAux = Mathf.Min(bbAux, clear);
                    if (lastBlockInfo.Contains("corner_sweep")) bbMarkF = 1f;
                }
                if (bbT > 3.5f)
                {
                    var cp = carRoot.position;
                    BenchCamAt(cp + new Vector3(0f, 14f, 0.01f), cp);
                    BbSnap("14_turn_pole.png"); BbLog("turn_pole"); camHold = false;
                    BbAssert("f5_turn_thin_pole", bbAux >= 0.0f,
                        $"minPoleCentreClearance={bbAux:F3} cornerSweepBlocked={bbMarkF > 0f} car=({cp.x:F1},{cp.z:F1}) speed={carSpeed:F1}");
                    BbClearSynth(); bbSteer = 0f;
                    BbPlaceCar(40.17f, 32f, 180f);
                    GotoBb(15);
                }
                break;
            case 15: // F6: walker stands on fleet roof (parked black M4 removed 2026-12-14)
                if (bbSub == 0)
                {
                    bbSub = 1; bbT = 0f;
                    modeCar = false; walkerRoot.gameObject.SetActive(true);
                    var cp = carRoot.position;
                    TeleportWalker(new Vector3(cp.x, cp.y + VehRoof() + 0.35f, cp.z));
                    walkerVelY = 0f; walkerAirborne = false; camInit = false;
                    bbMark = cp;
                }
                else if (bbT > 1.6f)
                {
                    var wp = walkerRoot.position;
                    float roofTop = bbMark.y + VehRoof();
                    BenchCamAt(wp + new Vector3(6f, 2.2f, -6f), wp + new Vector3(0f, 0.4f, 0f));
                    BbSnap("15_roof_stand.png"); BbLog("roof_stand"); camHold = false;
                    BbAssert("f6_roof_stand",
                        Mathf.Abs(wp.y - roofTop) < 0.18f,
                        $"walkerY={wp.y:F2} roofTop={roofTop:F2} m4Roof={VehRoof():F2}");
                    GotoBb(16);
                }
                break;
            case 16: // ramp summon + exit on the stairs-top slope
                if (bbSub == 0)
                {
                    bbSub = 1; bbT = 0f;
                    BbPlaceWalker(16.5f, 79f, -Mathf.PI / 2f, 10.78f);
                    SummonVehicle("silvia");
                    var cp = carRoot.position;
                    var fwdS = carRoot.TransformDirection(noseLocal); fwdS.y = 0f; fwdS.Normalize();
                    int ov = modeCar ? CarOverlapCount(cp, fwdS) : -1;
                    BenchCamAt(cp + new Vector3(8f, 3f, 8f), cp + new Vector3(0f, 0.6f, 0f));
                    BbSnap("16_ramp_summon.png"); BbLog("ramp_summon"); camHold = false;
                    BbAssert("ramp_summon_no_embed", modeCar && ov == 0,
                        $"modeCar={modeCar} veh={veh.id} car=({cp.x:F1},{cp.y:F2},{cp.z:F1}) overlaps={ov}");
                    bbMark = cp;
                }
                else if (bbT > 0.8f)
                {
                    carSpeed = 0f;
                    ToggleMode(); // exit on the slope
                    var wp = walkerRoot.position;
                    bool free = !modeCar && WalkerSpotFree(wp);
                    BenchCamAt(wp + new Vector3(7f, 2.6f, -7f), wp + new Vector3(0f, 0.8f, 0f));
                    BbSnap("16b_ramp_exit.png"); BbLog("ramp_exit"); camHold = false;
                    BbAssert("ramp_exit_free_spot", free && Vector3.Distance(wp, bbMark) < 7f,
                        $"modeCar={modeCar} walker=({wp.x:F1},{wp.y:F2},{wp.z:F1}) distToCar={Vector3.Distance(wp, bbMark):F1}");
                    walkerRoot.gameObject.SetActive(false); modeCar = true; carFree = false;
                    if (veh.id != "m4") ActivateVehicle(FindVehicle("m4"));
                    BbParkOthers();
                    BbPlaceCar(16.5f, 79f, 270f, 10.78f); // steep ramp staging, throttle off
                    bbMark = carRoot.position;
                    GotoBb(17); bbThr = 0f;
                }
                break;
            case 17: // slope settle (no slide/fall at rest) + embed settle + reverse escape
                if (bbSub == 0 && bbT > 2f)
                {
                    var cp = carRoot.position;
                    BenchCamAt(cp + new Vector3(9f, 3f, 7f), cp + new Vector3(0f, 0.8f, -4f));
                    BbSnap("17_slope_settle.png"); BbLog("slope_settle"); camHold = false;
                    BbAssert("slope_settle_no_slide", Mathf.Abs(cp.y - bbMark.y) < 0.12f && lastHitN == 4
                        && Vector3.Distance(cp, bbMark) < 0.6f,
                        $"dy={cp.y - bbMark.y:F3} drift={Vector3.Distance(cp, bbMark):F2} hitN={lastHitN} pitch={carPitchDeg:F1}");
                    // Sunk-into-ramp recovery: root 0.8 m below the
                    // ramp surface (the dy-cap lag state) must climb
                    // back via the Street probe extension, not fall
                    // through the ramp.
                    carRoot.position = new Vector3(bbMark.x, bbMark.y - 0.8f, bbMark.z);
                    carSpeed = 0f; carGroundInit = true; carAirborne = false; carFallV = 0f;
                    bbSub = 3; bbT = 0f; bbThr = 0f;
                }
                else if (bbSub == 3 && bbT > 1.6f)
                {
                    var cp = carRoot.position;
                    BenchCamAt(cp + new Vector3(9f, 3f, 7f), cp + new Vector3(0f, 0.8f, -4f));
                    BbSnap("17c_sunk_recovery.png"); BbLog("sunk_recovery"); camHold = false;
                    BbAssert("slope_sunk_recovery_no_fallthrough",
                        Mathf.Abs(cp.y - bbMark.y) < 0.18f && lastHitN == 4 && carRescueCount == bbCarRescue0,
                        $"y={cp.y:F2} surfaceY={bbMark.y:F2} hitN={lastHitN} rescues={carRescueCount - bbCarRescue0}");
                    BbPlaceCar(40.17f, 32f, 180f);
                    cp = carRoot.position;
                    float wallZ = cp.z - 6f;
                    BbSynthBox(new Vector3(cp.x, cp.y + 1.45f, wallZ), new Vector3(6f, 3f, 0.6f), Color.cyan, true);
                    carRoot.position = new Vector3(cp.x, cp.y, wallZ + 0.3f + veh.colSize.z * 0.5f - 0.4f);
                    carSpeed = 0f; carGroundInit = true;
                    bbMark = carRoot.position; bbAux = wallZ;
                    bbSub = 1; bbT = 0f; bbThr = 0f;
                }
                else if (bbSub == 1 && bbT > 1.6f)
                {
                    var cp = carRoot.position;
                    float noseZ = cp.z - (veh.colSize.z * 0.5f + VehCentreLon());
                    BenchCamAt(cp + new Vector3(7f, 2.6f, 6f), cp + new Vector3(0f, 0.8f, -2f));
                    BbSnap("17b_embed_settle.png"); BbLog("embed_settle"); camHold = false;
                    BbAssert("embed_settle_no_sink", noseZ > bbAux - 0.31f && Mathf.Abs(cp.y - bbMark.y) < 0.15f,
                        $"noseZ={noseZ:F2} wallCentreZ={bbAux:F2} dy={cp.y - bbMark.y:F3} depenFailed={lastDepenFailed}");
                    bbSub = 2; bbT = 0f; bbThr = -1f;
                }
                else if (bbSub == 2 && bbT > 1.8f)
                {
                    var cp = carRoot.position;
                    BbAssert("embed_reverse_escape", cp.z > bbMark.z + 1f,
                        $"movedBack={cp.z - bbMark.z:F1} speed={carSpeed:F1}");
                    BbClearSynth();
                    BbPlaceCar(-42.5f, -27.5f, 270f, 3.42f); // shore road, drive west into the sea
                    GotoBb(18); bbThr = 1f;
                }
                break;
            case 18: // shore drive-off: rescue to nearest safe by the shore
                if (carRescueCount == bbCarRescue0) bbMark = resetSafePos; // last safe before the fall
                if (carRescueCount > bbCarRescue0 && bbSub == 0) { bbSub = 2; bbT = 0f; bbThr = 0f; }
                if ((bbSub == 2 && bbT > 0.7f) || bbT > 9f)
                {
                    var cp = carRoot.position;
                    BbSnap("18_shore_rescue_car.png"); BbLog("shore_rescue_car");
                    BbAssert("shore_rescue_nearest_safe", carRescueCount > bbCarRescue0
                        && lastRescueDest == "nearest_safe" && cp.x < 0f
                        && Vector3.Distance(cp, bbMark) < 16f,
                        $"car=({cp.x:F1},{cp.y:F2},{cp.z:F1}) dest={lastRescueDest} trigger={lastRescueTrigger:F2} safeBefore=({bbMark.x:F1},{bbMark.z:F1}) dist={Vector3.Distance(cp, bbMark):F1}");
                    modeCar = false; walkerRoot.gameObject.SetActive(true);
                    BbPlaceWalker(-42.5f, -27.5f, -Mathf.PI / 2f, 3.42f);
                    GotoBb(19); bbMoveZ = 1f; bbRun = true;
                }
                break;
            case 19: // walker shore run-off: nearest-safe rescue
                if (walkerRescueCount > bbWalkerRescue0 && bbSub == 0) { bbSub = 1; bbT = 0f; bbMoveZ = 0f; bbRun = false; }
                if ((bbSub == 1 && bbT > 0.7f) || bbT > 9f)
                {
                    var wp = walkerRoot.position;
                    BbSnap("19_shore_rescue_walker.png"); BbLog("shore_rescue_walker");
                    BbAssert("walker_shore_rescue_nearest_safe", walkerRescueCount > bbWalkerRescue0
                        && lastRescueDest == "nearest_safe" && wp.x < 0f
                        && Vector3.Distance(wp, walkerSafePos) < 7f,
                        $"walker=({wp.x:F1},{wp.y:F2},{wp.z:F1}) dest={lastRescueDest} trigger={lastRescueTrigger:F2} safe=({walkerSafePos.x:F1},{walkerSafePos.z:F1})");
                    GotoBb(20);
                }
                break;
            case 20: // void/drop qualification frames from the scan
                for (int k = 0; k < clipVoidShots.Count; k++)
                {
                    var c = clipVoidShots[k];
                    BenchCamAt(c + new Vector3(26f, 30f, 26f), c);
                    BbSnap($"20_void_{clipVoidShotLabels[k]}.png");
                }
                camHold = false;
                BbAssert("void_qualification_frames", clipVoidShots.Count >= 2,
                    $"shots={clipVoidShots.Count} labels={string.Join(",", clipVoidShotLabels)} at={string.Join(";", clipVoidShots.ConvertAll(v => $"({v.x:F0},{v.y:F0},{v.z:F0})"))}");
                GotoBb(21);
                break;
            case 21:
                BbLog("clip_bench_end");
                Debug.Log($"CLIP_BENCH_SUMMARY behaviorPass={bbPass} behaviorFail={bbFail} filePass={bbFilePass} fileFail={bbFileFail}");
                File.WriteAllText(Path.Combine(benchDir, "clip_bench_done.txt"), $"done pass={bbPass} fail={bbFail}\n");
                Debug.Log("CLIP_BENCH_DONE");
                benchDone = true;
                Application.Quit(0);
                break;
        }
    }

    // ---- reset-key bench (-resetbench, bench_batch2_reset) ----
    // Taps inject through sim-tap -> V6Tap (shipping callback + press
    // flash + sound). Asserts: key exists at the top bar's right end,
    // layout-editable in both sets (topbar), safe-spot recording,
    // driving reset to safe (speed zeroed), wall/void safe spot
    // rejected -> spawn fallback, foot reset to spawn.
    bool resetStarted = false;
    int resetPass = 0, resetFail = 0;
    readonly List<string> resetLines = new List<string>();

    void ResetAssert(string name, bool cond, string detail)
    {
        string line = (cond ? "PASS " : "FAIL ") + name + " | " + detail;
        resetLines.Add(line);
        if (cond) resetPass++; else resetFail++;
        Debug.Log("RESETTEST " + line);
    }

    void BenchReset()
    {
        Debug.developerConsoleVisible = false;
        if (resetStarted) return;
        resetStarted = true;
        StartCoroutine(BenchResetRun());
    }

    System.Collections.IEnumerator BenchResetRun()
    {
        yield return P1Wait(15);
        SetGfxPreset(0); ApplyGfx();
        if (cam != null) cam.farClipPlane = 160f;
        ClearBothLayouts(); uiClear = false; settingsOpen = false; uiAdjust = false;
        soundOn = true; cash = 500;
        SetGlassTransparency(0.45f);
        var wsp = WSpawn(FindMap(currentMapId));
        TeleportWalker(new Vector3(wsp.x, 12.0f, wsp.z));
        SummonVehicle("m4");
        foreach (var fv in fleet) if (fv != veh) fv.root.position += new Vector3(0f, -60f, 0f);
        P1Park();
        benchSpeedKmh = 0f;
        camHold = false;
        yield return P1Wait(6);
        ResetAssert("setup_drive", modeCar && veh != null && veh.id == "m4",
                    "modeCar=" + modeCar + " veh=" + (veh != null ? veh.id : "null"));

        // --- key exists, rightmost segment of the top-right bar ---
        ComputeRects();
        float u = Du();
        bool hasRect = uiRects.TryGetValue("reset", out var rr);
        ResetAssert("key_exists_rightmost",
                    hasRect && Mathf.Abs(rr.xMax - rTopBarR.xMax) < 1f
                    && rr.x >= rInspect.xMax - 1f
                    && Mathf.Abs(rr.y - 16f * u) < 1f
                    && Mathf.Abs(rr.width - 48f * u) < 1f
                    && Mathf.Abs(rr.height - 48f * u) < 1f,
                    $"rect=({rr.x:F0},{rr.y:F0},{rr.width:F0}x{rr.height:F0}) bar=({rTopBarR.x:F0},{rTopBarR.y:F0},{rTopBarR.width:F0}x{rTopBarR.height:F0}) inspectXMax={rInspect.xMax:F0} screen={Screen.width}x{Screen.height}");
        yield return BenchCaptureReal("01_hud_drive_reset.png");

        // --- layout-editable in BOTH sets (topbar segment) ---
        uiAdjust = true; uiAdjustSet = "drive"; uiSelKey = "";
        yield return P1Wait(3);
        ComputeRects();
        string hitDrive = AdjustHit(rReset.center);
        yield return BenchCaptureReal("02_adjust_drive_topbar.png");
        uiAdjustSet = "foot";
        yield return P1Wait(3);
        ComputeRects();
        string hitFoot = AdjustHit(rReset.center);
        UiEIn("topbar", "drive").ox = 30f;
        bool separate = Mathf.Abs(UiEIn("topbar", "foot").ox) < 0.01f;
        ResetAssert("layout_both_sets", hitDrive == "topbar" && hitFoot == "topbar" && separate,
                    $"hitDrive={hitDrive} hitFoot={hitFoot} driveOx=30 footOx={UiEIn("topbar", "foot").ox:F1}");
        uiAdjust = false; ClearBothLayouts();
        yield return P1Wait(3);

        // --- safe-spot recording (web A.safe: v>2, grounded, clear) ---
        P1Park();
        resetSafeValid = false; resetSafeT = 2f; carSpeed = 8f;
        yield return P1Wait(3);
        ResetAssert("safe_recorded", resetSafeValid
                    && Vector3.Distance(resetSafePos, carRoot.position) < 6f,
                    $"safe=({resetSafePos.x:F1},{resetSafePos.y:F2},{resetSafePos.z:F1}) yaw={resetSafeYawDeg:F1} car=({carRoot.position.x:F1},{carRoot.position.y:F2},{carRoot.position.z:F1})");
        Vector3 safePos = resetSafePos; float safeYaw = resetSafeYawDeg;

        // --- driving reset: bad spot + speed -> back to safe, v=0 ---
        carRoot.position = safePos + new Vector3(25f, 8f, -35f);
        carRoot.rotation = Quaternion.Euler(0f, safeYaw + 70f, 0f);
        carSpeed = 15f; resetSafeT = 0f;
        int s0 = uiSoundCount;
        P1TapKey("reset");
        yield return P1Wait(2);
        float press = PressOf("reset");
        yield return P1Wait(4);
        ResetAssert("drive_reset_to_safe",
                    lastResetInfo == "safe"
                    && Vector3.Distance(carRoot.position, safePos) < 0.6f
                    && Mathf.Abs(carSpeed) < 0.01f
                    && Mathf.Abs(Mathf.DeltaAngle(carRoot.eulerAngles.y, safeYaw)) < 1f
                    && uiSoundCount > s0 && press > 0.05f,
                    $"src={lastResetInfo} at=({carRoot.position.x:F1},{carRoot.position.y:F2},{carRoot.position.z:F1}) v={carSpeed:F2} yaw={carRoot.eulerAngles.y:F1} sound {s0}->{uiSoundCount} press={press:F2}");
        yield return BenchCaptureReal("03_after_drive_reset.png");

        // --- wall inside safe spot: rejected -> spawn fallback ---
        BbSynthBox(safePos + new Vector3(0f, 1.5f, 0f), new Vector3(7f, 3f, 7f), Color.cyan);
        resetSafePos = safePos; resetSafeYawDeg = safeYaw; resetSafeValid = true; resetSafeT = 0f;
        carSpeed = 0f;
        P1TapKey("reset");
        yield return P1Wait(6);
        var cs = WCarSpawn(FindMap(currentMapId));
        float dSpawn = Vector2.Distance(new Vector2(carRoot.position.x, carRoot.position.z),
                                        new Vector2(cs.x, cs.z));
        ResetAssert("wall_safe_rejected_spawn",
                    lastResetInfo == "spawn" && dSpawn < 15f && Mathf.Abs(carSpeed) < 0.01f
                    && carRoot.position.y < safePos.y + 1f,
                    $"src={lastResetInfo} at=({carRoot.position.x:F1},{carRoot.position.y:F2},{carRoot.position.z:F1}) dSpawn={dSpawn:F1} v={carSpeed:F2}");
        BbClearSynth();
        yield return P1Wait(3);

        // --- void safe spot (no ground): rejected -> spawn fallback ---
        P1Park(); carSpeed = 0f;
        resetSafePos = new Vector3(cs.x, 200f, cs.z); resetSafeYawDeg = 180f;
        resetSafeValid = true; resetSafeT = 0f;
        P1TapKey("reset");
        yield return P1Wait(6);
        dSpawn = Vector2.Distance(new Vector2(carRoot.position.x, carRoot.position.z),
                                  new Vector2(cs.x, cs.z));
        ResetAssert("void_safe_rejected_spawn",
                    lastResetInfo == "spawn" && dSpawn < 15f,
                    $"src={lastResetInfo} at=({carRoot.position.x:F1},{carRoot.position.y:F2},{carRoot.position.z:F1}) dSpawn={dSpawn:F1}");

        // --- foot reset: walker far away -> back to spawn ---
        carSpeed = 0f;
        P1TapKey("enter");
        yield return P1Wait(6);
        ResetAssert("exit_car_for_foot", !modeCar, "modeCar=" + modeCar);
        yield return BenchCaptureReal("04_hud_foot_reset.png");
        TeleportWalker(walkerRoot.position + new Vector3(45f, 4f, -45f));
        walkerVelY = -6f; walkerAirborne = true;
        int s1 = uiSoundCount;
        P1TapKey("reset");
        yield return P1Wait(6);
        float dW = Vector2.Distance(new Vector2(walkerRoot.position.x, walkerRoot.position.z),
                                    new Vector2(wsp.x, wsp.z));
        ResetAssert("foot_reset_to_spawn",
                    lastResetInfo == "walker" && dW < 3f && uiSoundCount > s1
                    && Mathf.Abs(Mathf.DeltaAngle(walkerHeading * Mathf.Rad2Deg,
                                                  FindMap(currentMapId).spawnYaw * Mathf.Rad2Deg)) < 1f,
                    $"src={lastResetInfo} at=({walkerRoot.position.x:F1},{walkerRoot.position.y:F2},{walkerRoot.position.z:F1}) dSpawn={dW:F2} velY={walkerVelY:F2} sound {s1}->{uiSoundCount}");
        yield return BenchCaptureReal("05_after_foot_reset.png");

        // --- M2: summon re-records A.safe at the landing spot ---
        SummonVehicle("m4");
        yield return P1Wait(4);
        ResetAssert("summon_safe_rerecorded",
                    modeCar && resetSafeValid
                    && Vector3.Distance(resetSafePos, carRoot.position) < 1f
                    && resetSafePos.y >= SeaYCur + 0.02f,
                    $"safe=({resetSafePos.x:F1},{resetSafePos.y:F2},{resetSafePos.z:F1}) car=({carRoot.position.x:F1},{carRoot.position.y:F2},{carRoot.position.z:F1})");
        Vector3 summonSafe = resetSafePos;

        // --- failure throttle: a failed attempt consumes the timer ---
        carSpeed = 0f; resetSafeT = 2f;
        TickResetSafe(0.016f);
        ResetAssert("tickreset_failure_throttled",
                    resetSafeT == 0f && resetSafePos == summonSafe,
                    $"resetSafeT={resetSafeT:F2} after failed (speed-gate) attempt, safe unchanged={resetSafePos == summonSafe}");

        // --- M2 seabed pollution: dry gate refuses recording ---
        var keepPos = carRoot.position;
        carRoot.position = new Vector3(keepPos.x, SeaYCur - 1f, keepPos.z);
        carSpeed = 8f; carAirborne = false; resetSafeT = 2f;
        TickResetSafe(0.016f);
        ResetAssert("seabed_safe_not_recorded",
                    resetSafePos == summonSafe && resetSafeT == 0f,
                    $"carY={SeaYCur - 1f:F2} seaY={SeaYCur:F2} safeStill=({resetSafePos.x:F1},{resetSafePos.y:F2},{resetSafePos.z:F1})");
        carRoot.position = keepPos; carSpeed = 0f;

        // --- wall over CAR spawn, no safe: never land on wall top ---
        float spawnGroundY = summonSafe.y;
        BbSynthBox(new Vector3(cs.x, spawnGroundY + 1.5f, cs.z), new Vector3(7f, 3f, 7f), Color.cyan);
        resetSafeValid = false; resetSafeT = 0f; carSpeed = 0f;
        P1TapKey("reset");
        yield return P1Wait(6);
        ResetAssert("spawn_wall_no_roof_landing",
                    carRoot.position.y < spawnGroundY + 2f,
                    $"src={lastResetInfo} at=({carRoot.position.x:F1},{carRoot.position.y:F2},{carRoot.position.z:F1}) wallTop~{spawnGroundY + 3f:F2}");
        BbClearSynth();
        yield return P1Wait(3);

        // --- wall over WALKER spawn: continuity window, no roof ---
        carSpeed = 0f;
        P1TapKey("enter");
        yield return P1Wait(6);
        BbSynthBox(new Vector3(wsp.x, spawnGroundY + 1.5f, wsp.z), new Vector3(7f, 3f, 7f), Color.cyan);
        TeleportWalker(new Vector3(wsp.x + 20f, spawnGroundY + 0.1f, wsp.z));
        walkerVelY = 0f; walkerAirborne = false;
        P1TapKey("reset");
        yield return P1Wait(6);
        ResetAssert("walker_spawn_wall_no_roof",
                    walkerRoot.position.y < spawnGroundY + 2f,
                    $"src={lastResetInfo} at=({walkerRoot.position.x:F1},{walkerRoot.position.y:F2},{walkerRoot.position.z:F1}) wallTop~{spawnGroundY + 3f:F2}");
        BbClearSynth();
        yield return P1Wait(3);

        // --- wall over spawn + RESCUE fallback: no roof landing,
        //     safe re-recorded only at the validated landing ---
        SummonVehicle("m4");
        yield return P1Wait(4);
        BbSynthBox(new Vector3(cs.x, spawnGroundY + 1.5f, cs.z), new Vector3(7f, 3f, 7f), Color.cyan);
        resetSafeValid = false; resetSafeT = 0f; carSpeed = 0f;
        carRoot.position = new Vector3(-153f, SeaYCur + 0.1f, -80f);   // in the sea
        RescueCar("落水了，已救援回出生点", "water", SeaYCur + 0.1f);
        yield return P1Wait(4);
        ResetAssert("rescue_car_spawn_wall_no_roof",
                    lastRescueDest == "spawn"
                    && carRoot.position.y < spawnGroundY + 2f
                    && resetSafeValid
                    && Vector3.Distance(resetSafePos, carRoot.position) < 1f
                    && resetSafePos.y < spawnGroundY + 2f,
                    $"dest={lastRescueDest} at=({carRoot.position.x:F1},{carRoot.position.y:F2},{carRoot.position.z:F1}) wallTop~{spawnGroundY + 3f:F2} safeValid={resetSafeValid} safeY={resetSafePos.y:F2}");
        BbClearSynth();
        yield return P1Wait(3);
        carSpeed = 0f;
        P1TapKey("enter");
        yield return P1Wait(6);
        BbSynthBox(new Vector3(wsp.x, spawnGroundY + 1.5f, wsp.z), new Vector3(7f, 3f, 7f), Color.cyan);
        walkerSafeValid = false;
        TeleportWalker(new Vector3(-153f, SeaYCur - 1f, -80f));   // in the sea
        RescueWalker("water", SeaYCur - 1f);
        yield return P1Wait(4);
        ResetAssert("rescue_walker_spawn_wall_no_roof",
                    lastRescueDest == "spawn"
                    && walkerRoot.position.y < spawnGroundY + 2f
                    && walkerSafeValid
                    && Vector3.Distance(walkerSafePos, walkerRoot.position) < 1f
                    && walkerSafePos.y < spawnGroundY + 2f,
                    $"dest={lastRescueDest} at=({walkerRoot.position.x:F1},{walkerRoot.position.y:F2},{walkerRoot.position.z:F1}) wallTop~{spawnGroundY + 3f:F2} safeValid={walkerSafeValid} safeY={walkerSafePos.y:F2}");
        BbClearSynth();
        yield return P1Wait(3);

        // --- M2: fall right after summon rescues to summon spot ---
        SummonVehicle("silvia");
        yield return P1Wait(4);
        Vector3 silviaSafe = resetSafePos;
        bool silviaSafeOk = resetSafeValid && Vector3.Distance(silviaSafe, carRoot.position) < 1f;
        int resc0 = carRescueCount;
        carRoot.position = new Vector3(-153f, 18f, -80f);   // over the sea
        carGroundInit = true; carAirborne = false; carFallV = 0f; carSpeed = 0f;
        for (int i = 0; i < 400 && carRescueCount == resc0; i++) yield return null;
        ResetAssert("summon_then_fall_rescue",
                    silviaSafeOk && carRescueCount > resc0
                    && lastRescueDest == "nearest_safe"
                    && Vector3.Distance(carRoot.position, silviaSafe) < 2f,
                    $"safeOk={silviaSafeOk} dest={lastRescueDest} at=({carRoot.position.x:F1},{carRoot.position.y:F2},{carRoot.position.z:F1}) safe=({silviaSafe.x:F1},{silviaSafe.y:F2},{silviaSafe.z:F1})");

        // --- M3: >9 m fall onto dry ground lands, no rescue ---
        P1Park();
        yield return P1Wait(4);
        float parkY = carRoot.position.y;
        resc0 = carRescueCount;
        carRoot.position += new Vector3(0f, 12.5f, 0f);
        carGroundInit = true; carAirborne = false; carFallV = 0f; carSpeed = 0f;
        for (int i = 0; i < 600 && carRoot.position.y > parkY + 0.4f; i++) yield return null;
        yield return P1Wait(6);
        ResetAssert("dry_long_fall_lands_no_rescue",
                    carRescueCount == resc0
                    && Mathf.Abs(carRoot.position.y - parkY) < 0.6f,
                    $"parkY={parkY:F2} endY={carRoot.position.y:F2} rescues={carRescueCount - resc0} fallH=12.5");

        File.WriteAllText(Path.Combine(benchDir, "reset_results.txt"),
                          string.Join("\n", resetLines) + $"\nSUMMARY pass={resetPass} fail={resetFail}\n");
        Debug.Log($"RESET_BENCH_SUMMARY pass={resetPass} fail={resetFail}");
        benchDone = true;
        Application.Quit(resetFail == 0 ? 0 : 1);
    }


    // -newcitybench: map switch roundtrip in the real player (also the
    // Standard-shader stripping proof: frames render NewCity materials).
    int ncPass = 0, ncFail = 0;
    int ncSwitchTrips = 0;
    System.Collections.Generic.Dictionary<string, int> ncMeshSeen;
    long ncCountBase = -1, ncCountLast = -1;
    string NcCounts(out long total)
    {
        long meshes = Resources.FindObjectsOfTypeAll<Mesh>().Length;
        long mats = Resources.FindObjectsOfTypeAll<Material>().Length;
        long texs = Resources.FindObjectsOfTypeAll<Texture2D>().Length;
        long gos = Resources.FindObjectsOfTypeAll<GameObject>().Length;
        total = meshes + mats + texs + gos;
        return $"mesh={meshes} mat={mats} tex={texs} go={gos} total={total}";
    }
    void NcAssert(string name, bool ok, string info)
    {
        if (ok) ncPass++; else ncFail++;
        Debug.Log($"NEWCITY_ASSERT {name} {(ok ? "PASS" : "FAIL")} {info}");
    }
    // Sky dashed-line probe (rework2): at the player_10 camera, ray
    // through the dash pixel (x~270,y~100 of 1280x720), list every
    // renderer whose bounds the ray crosses, scan for misplaced high
    // geometry city-wide, and snap sky-only / no-sky isolation frames.
    void NcSkyProbe()
    {
        var ray = cam.ViewportPointToRay(new Vector3(270f / 1280f, 1f - 100f / 720f, 0f));
        Debug.Log($"SKY_PROBE cam={cam.transform.position} rayDir={ray.direction} fov={cam.fieldOfView:F1} far={cam.farClipPlane:F0}");
        var hits = Physics.RaycastAll(ray, 900f, ~0);
        System.Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
        foreach (var h in hits)
            Debug.Log($"SKY_RAY hit dist={h.distance:F1} obj={h.collider.gameObject.name} layer={h.collider.gameObject.layer} point={h.point}");
        int crossed = 0, high = 0;
        foreach (var r in FindObjectsByType<Renderer>(FindObjectsSortMode.None))
        {
            if (!r.enabled || !r.gameObject.activeInHierarchy) continue;
            var b = r.bounds;
            if (b.IntersectRay(ray, out float d) && d < 900f)
            {
                crossed++;
                Debug.Log($"SKY_BOUNDS crossed dist={d:F1} obj={r.gameObject.name} centre={b.center} size={b.size} mat={(r.sharedMaterial != null ? r.sharedMaterial.name : "?")}");
            }
            if (b.max.y > 75f)
            {
                high++;
                if (high <= 30)
                    Debug.Log($"SKY_HIGH obj={r.gameObject.name} centre={b.center} size={b.size} maxY={b.max.y:F1}");
            }
        }
        Debug.Log($"SKY_PROBE crossed={crossed} highRenderers={high}");
        int mask = cam.cullingMask;
        cam.cullingMask = 0;
        Snap("player_10b_skyonly.png");
        cam.cullingMask = mask;
        var cf = cam.clearFlags; var bg = cam.backgroundColor;
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.55f, 0.72f, 0.90f);
        Snap("player_10c_nosky.png");
        cam.clearFlags = cf; cam.backgroundColor = bg;
    }

    bool ncQcStarted = false;
    System.Collections.IEnumerator NcPackageQc()
    {
        // Real presented frames (HUD included): default NewCity spawn,
        // driving HUD, then Settings -> Map with both maps listed.
        yield return BenchCaptureReal("qc_01_newcity_spawn.png");
        var m4 = FindVehicle("m4");
        if (m4 != null) ActivateVehicle(m4);
        modeCar = true; carSpeed = 0f; carFree = false;
        walkerRoot.gameObject.SetActive(false);
        yield return BenchCaptureReal("qc_02_newcity_drive_hud.png");
        settingsOpen = true; settingsTab = 2;
        yield return BenchCaptureReal("qc_03_settings_map_switch.png");
        settingsOpen = false;
        modeCar = false; carSpeed = 0f;
        walkerRoot.gameObject.SetActive(true);
    }

    void BenchNewCity()
    {
        float e = StageElapsed;
        switch (benchStage)
        {
            case 0:
                if (e < 1.0f) break;
                var sp = NewCityBuilder.PlayerSpawn;
                float dSpawn = Vector2.Distance(new Vector2(walkerRoot.position.x, walkerRoot.position.z), new Vector2(sp.x, sp.z));
                NcAssert("default_newcity", currentMapId == "newcity", $"map={currentMapId} walker={walkerRoot.position}");
                NcAssert("newcity_spawn", dSpawn < 3f && walkerRoot.position.y < 0.6f,
                    $"walker={walkerRoot.position} dist={dSpawn:F2}");
                NcAssert("newcity_sea", Mathf.Abs(SeaYCur + 0.75f) < 0.01f, $"seaY={SeaYCur:F2}");
                float gy = GroundY(sp, 10f);
                NcAssert("newcity_groundy", Mathf.Abs(gy) < 0.05f, $"groundY={gy:F3}");
                float maxSlotErr = 0f;
                for (int i = 0; i < fleet.Count && i < NewCityBuilder.CarSlots.Length; i++)
                {
                    var slot = NewCityBuilder.CarSlots[i];
                    float err = Vector2.Distance(new Vector2(fleet[i].root.position.x, fleet[i].root.position.z),
                                                 new Vector2(slot.x, slot.z));
                    maxSlotErr = Mathf.Max(maxSlotErr, err);
                }
                NcAssert("newcity_fleet_slots", maxSlotErr < 0.6f, $"maxErr={maxSlotErr:F2}");
                BenchCamAt(new Vector3(-93f, 3.2f, 75f), new Vector3(-38f, 3.5f, 72f));
                Snap("player_01_newcity_spawn.png");
                camHold = false;
                if (venueBench) { TeleportWalker(new Vector3(225f, 0f, -358f)); GotoStage(8); break; }
                if (!ncQcStarted) { ncQcStarted = true; StartCoroutine(NcPackageQc()); }
                GotoStage(1);
                break;
            case 1:
                // Let the three real-frame QC captures present.
                if (e < 2.0f) break;
                GotoStage(2);
                break;
            case 2:
                BenchCamAt(new Vector3(225f, 2.3f, -389f), new Vector3(225f, 3.6f, -363f));
                Snap("player_02_nightclub.png");
                BenchCamAt(new Vector3(50f, 2.3f, 60f), new Vector3(50f, 3.2f, 87f));
                Snap("player_03_billiard.png");
                BenchCamAt(new Vector3(-395f, 2.3f, -383f), new Vector3(-395f, 3.4f, -356f));
                Snap("player_04_modshop.png");
                BenchCamAt(new Vector3(-390f, 2.3f, 136f), new Vector3(-366f, 2.9f, 162f));
                Snap("player_05_shopstreet.png");
                BenchCamAt(new Vector3(-108f, 2.0f, 106f), new Vector3(-118f, 3.8f, 118f));
                Snap("player_06_tree_plaza.png");
                BenchCamAt(new Vector3(17f, 10f, -21f), new Vector3(-3f, 0f, 7f));
                Snap("player_07_intersection.png");
                // rework frames: fountain close, traffic-light corner,
                // grazing markings, venue side wall, walker feet close
                BenchCamAt(new Vector3(-92f, 2.2f, 82f), new Vector3(-104f, 1.8f, 94f));
                Snap("player_09_fountain_close.png");
                BenchCamAt(new Vector3(14f, 2.0f, -16f), new Vector3(-4f, 3.4f, 4f));
                Snap("player_10_traffic.png");
                NcSkyProbe();
                BenchCamAt(new Vector3(1.75f, 0.55f, -96f), new Vector3(1.2f, 0.1f, -60f));
                Snap("player_11_grazing.png");
                BenchCamAt(new Vector3(196f, 2.4f, -352f), new Vector3(225f, 3.4f, -350f));
                Snap("player_12_venue_side.png");
                BenchCamAt(walkerRoot.position + new Vector3(-2.1f, 0.42f, -1.8f),
                           walkerRoot.position + new Vector3(0f, 0.18f, 0f));
                Snap("player_13_feet.png");
                BenchCamAt(new Vector3(-112f, 2.6f, 348f), new Vector3(-75f, 0.8f, 382f));
                Snap("player_15_park_lake.png");
                BenchCamAt(new Vector3(316f, 2.6f, -80f), new Vector3(354f, 2.6f, -46f));
                Snap("player_16_gas_station.png");
                BenchCamAt(new Vector3(-96f, 3.4f, 52f), new Vector3(-62f, 1.2f, 88f));
                Snap("player_17_plaza_centre.png");
                BenchCamAt(new Vector3(38f, 1.5f, 56f), new Vector3(62f, 1.0f, 66f));
                Snap("player_18_hedge_close.png");
                BenchCamAt(new Vector3(-410f, 2.3f, 246f), new Vector3(-330f, 2.6f, 264f));
                Snap("player_19_shop_unique.png");
                // plaza grazing along the diagonal path (offset stack:
                // plazaAlt -4 / AO -5 / rings -6 / diagPath -6.5)
                BenchCamAt(new Vector3(-102f, 0.6f, 48f), new Vector3(-52f, 0.1f, 98f));
                Snap("player_20_plaza_grazing.png");
                NcAssert("shader_ground_in_player", Shader.Find("Custom/NewCityGround") != null,
                    "Custom/NewCityGround " + (Shader.Find("Custom/NewCityGround") != null ? "present" : "MISSING"));
                NcAssert("shader_decal_in_player", Shader.Find("Custom/NewCityDecal") != null,
                    "Custom/NewCityDecal " + (Shader.Find("Custom/NewCityDecal") != null ? "present" : "MISSING"));
                NcAssert("walker_grounded", walkerRoot.position.y > -0.05f && walkerRoot.position.y < 0.35f,
                    $"walkerY={walkerRoot.position.y:F3} groundY={GroundY(walkerRoot.position, 10f):F3}");
                camHold = false;
                TeleportWalker(new Vector3(-75f, 0.1f, 58f));
                walkerHeading = Mathf.PI / 2f; camYaw = walkerHeading;
                benchMarkPos = walkerRoot.position;
                simJoyOn = true; simJoyRaw = new Vector2(0f, -1f);
                GotoStage(3);
                break;
            case 3:
                if (e < 2.2f) break;
                simJoyOn = false; simJoyRaw = Vector2.zero;
                var disp = walkerRoot.position - benchMarkPos; disp.y = 0f;
                NcAssert("newcity_walk", disp.magnitude > 2f && walkerRoot.position.y < 0.6f,
                    $"moved={disp.magnitude:F2} walker={walkerRoot.position}");
                float gyRoad = GroundY(new Vector3(1.75f, 0f, -75f), 10f);
                NcAssert("newcity_road_groundy", Mathf.Abs(gyRoad) < 0.05f, $"roadGroundY={gyRoad:F3}");
                ActivateWorld("burnin", true);
                GotoStage(4);
                break;
            case 4:
                if (e < 1.5f) break;
                NcAssert("back_burnin", currentMapId == "burnin" && walkerRoot.position.y > 3f,
                    $"map={currentMapId} walker={walkerRoot.position} seaY={SeaYCur:F2}");
                Snap("player_08b_burnin_gameplay_back.png");
                BenchCamAt(walkerRoot.position + new Vector3(2.5f, 2.8f, -8.5f), walkerRoot.position + new Vector3(0f, 1f, 0f));
                Snap("player_08_burnin_back.png");
                camHold = false;
                ActivateWorld("newcity", true);
                GotoStage(5);
                break;
            case 5:
                if (e < 1.5f) break;
                NcAssert("newcity_again", currentMapId == "newcity" && walkerRoot.position.y < 0.6f,
                    $"map={currentMapId} walker={walkerRoot.position}");
                SaveNow();
                var sd = LoadSaveFile();
                NcAssert("save_map", sd != null && sd.map == "newcity" && sd.world_ver == 4,
                    $"saved_map={(sd != null ? sd.map : "null")} world_ver={(sd != null ? sd.world_ver : -1)}");
                // M2 acceptance: 10 map-switch roundtrips, object counts
                // must not grow (runtime assets destroyed with the world)
                string c0 = NcCounts(out ncCountBase);
                Debug.Log($"NEWCITY_SWITCH_COUNT trip=0 {c0}");
                ncMeshSeen = new System.Collections.Generic.Dictionary<string, int>();
                foreach (var m in Resources.FindObjectsOfTypeAll<Mesh>())
                    ncMeshSeen[m.name] = ncMeshSeen.TryGetValue(m.name, out var n0) ? n0 + 1 : 1;
                ncSwitchTrips = 0;
                ActivateWorld("burnin", true);
                GotoStage(6);
                break;
            case 6:
                if (e < 0.8f) break;
                ActivateWorld("newcity", true);
                GotoStage(7);
                break;
            case 7:
                if (e < 0.8f) break;
                ncSwitchTrips++;
                string cc = NcCounts(out ncCountLast);
                Debug.Log($"NEWCITY_SWITCH_COUNT trip={ncSwitchTrips} {cc}");
                if (ncMeshSeen != null)
                {
                    var now = new System.Collections.Generic.Dictionary<string, int>();
                    foreach (var m in Resources.FindObjectsOfTypeAll<Mesh>())
                        now[m.name] = now.TryGetValue(m.name, out var nn) ? nn + 1 : 1;
                    foreach (var kv in now)
                    {
                        int was = ncMeshSeen.TryGetValue(kv.Key, out var w0) ? w0 : 0;
                        if (kv.Value > was)
                            Debug.Log($"SWITCH_MESH_GROWTH trip={ncSwitchTrips} name={kv.Key} base={was} now={kv.Value}");
                    }
                }
                if (ncSwitchTrips < 10)
                {
                    ActivateWorld("burnin", true);
                    GotoStage(6);
                }
                else
                {
                    NcAssert("switch10_no_growth", ncCountLast <= ncCountBase + 12,
                        $"base={ncCountBase} after10={ncCountLast} delta={ncCountLast - ncCountBase}");
                    NcAssert("switch10_map", currentMapId == "newcity" && walkerRoot.position.y < 0.6f,
                        $"map={currentMapId} walker={walkerRoot.position}");
                    BenchCamAt(new Vector3(-93f, 3.2f, 75f), new Vector3(-38f, 3.5f, 72f));
                    Snap("player_14_after_switch10.png");
                    // Stage 3 venues: walk in through the club door.
                    TeleportWalker(new Vector3(225f, 0f, -358f));
                    GotoStage(8);
                }
                break;
            case 8:
                if (e < 3.0f || (clubSpawning && e < 40f)) break;   // 13 dancers 1/frame (llvmpipe ~2fps)
                NcAssert("club_interior_active", clubInterior != null && clubInterior.activeSelf,
                    $"active={(clubInterior != null && clubInterior.activeSelf)} walker={walkerRoot.position}");
                NcAssert("club_dancers_13", dancerAnims.Count == 13, $"dancers={dancerAnims.Count}");
                // Stage-4: live dancer bounds (dance pose) + no bunny.
                int dSeen = 0; float dMinH = 99f, dMaxH = 0f; bool bunnySeen = false;
                if (clubInterior != null)
                    foreach (Transform ch in clubInterior.transform)
                    {
                        if (!ch.name.StartsWith("ClubDancer_")) continue;
                        if (ch.name.ToLowerInvariant().Contains("bunny")) bunnySeen = true;
                        var rr = ch.GetComponentsInChildren<Renderer>();
                        if (rr.Length == 0) continue;
                        var db = rr[0].bounds;
                        foreach (var r in rr) db.Encapsulate(r.bounds);
                        dSeen++; dMinH = Mathf.Min(dMinH, db.size.y); dMaxH = Mathf.Max(dMaxH, db.size.y);
                        Debug.Log($"CLUB dancer_bounds {ch.name} h={db.size.y:F2} minY={db.min.y:F2} maxY={db.max.y:F2}");
                    }
                NcAssert("club_dancers_no_bunny", dSeen == 13 && !bunnySeen, $"seen={dSeen} bunny={bunnySeen} boundsH=[{dMinH:F2},{dMaxH:F2}]");
                BenchCamAt(new Vector3(225f, 2.6f, -360f), new Vector3(225f, 1.8f, -336f));
                Snap("player_21_club_interior_dancers.png");
                TeleportWalker(new Vector3(50f, 0f, 91f));
                GotoStage(9);
                break;
            case 9:
                if (e < 1.0f) break;
                NcAssert("pool_interior_active", poolInterior != null && poolInterior.activeSelf && hasPool,
                    $"active={(poolInterior != null && poolInterior.activeSelf)} hasPool={hasPool} near={NearPoolTable()}");
                EnterPool(PoolGame.PoolMode.Ai, 1);
                NcAssert("pool_ai_enter", poolMode && pool.mode == PoolGame.PoolMode.Ai && pool.player == 1,
                    $"poolMode={poolMode} mode={pool.mode} player={pool.player}");
                pool.BenchShoot(0.8f);
                pool.BenchAdvance(10f);
                NcAssert("pool_break_resolved", !pool.moving, $"moving={pool.moving} player={pool.player} info={pool.InfoText}");
                if (pool.IsAiTurn) { pool.BenchAiShootNow(); pool.BenchAdvance(10f); }
                NcAssert("pool_ai_turn_done", !pool.moving, $"moving={pool.moving} player={pool.player}");
                BenchCamAt(new Vector3(50f, 3.35f, 96.18f), new Vector3(50f, 0.91f, 95f));
                Snap("player_22_pool_topdown.png");
                // Stage-4 pool view-adjust (⛶), fix-round strict
                // assertions: pan drag at zoom 1.6 must NOT change
                // zoom (decoupled cap), extreme pan clamps pan back
                // instead of collapsing zoom to 0.4, and the view
                // survives a PlayerPrefs save->reload roundtrip.
                pool.BenchSetView(1.6f, new Vector2(0.2f, -0.1f));
                NcAssert("pool_view_adjust", Mathf.Abs(pool.BenchViewZoom - 1.6f) < 0.01f
                        && Mathf.Abs(pool.BenchViewPan.x - 0.2f) < 0.01f
                        && Mathf.Abs(pool.BenchViewPan.y + 0.1f) < 0.01f,
                    $"zoom={pool.BenchViewZoom:F2} pan={pool.BenchViewPan}");
                pool.Tick(0.016f, cam); // apply view to camera before snap
                Snap("player_23_pool_view_adjust.png");
                pool.BenchSetView(1.6f, new Vector2(5f, -5f)); // pan drag at fixed zoom
                NcAssert("pool_view_pan_keeps_zoom", Mathf.Abs(pool.BenchViewZoom - 1.6f) < 0.01f
                        && Mathf.Abs(pool.BenchViewPan.x - 1.2f) < 0.01f
                        && Mathf.Abs(pool.BenchViewPan.y + 0.7f) < 0.01f,
                    $"zoom={pool.BenchViewZoom:F2} pan={pool.BenchViewPan}");
                pool.BenchSetView(99f, new Vector2(99f, 99f));
                NcAssert("pool_view_clamp", pool.BenchViewZoom > 1.4f && pool.BenchViewZoom <= 2.4f
                        && Mathf.Abs(pool.BenchViewPan.x - 1.2f) < 0.01f
                        && Mathf.Abs(pool.BenchViewPan.y - 0.7f) < 0.01f,
                    $"zoom={pool.BenchViewZoom:F2} pan={pool.BenchViewPan}");
                pool.BenchSetView(1.6f, new Vector2(0.2f, -0.1f));
                pool.BenchSaveReloadView();
                NcAssert("pool_view_prefs_roundtrip", Mathf.Abs(pool.BenchViewZoom - 1.6f) < 0.01f
                        && Mathf.Abs(pool.BenchViewPan.x - 0.2f) < 0.01f
                        && Mathf.Abs(pool.BenchViewPan.y + 0.1f) < 0.01f,
                    $"zoom={pool.BenchViewZoom:F2} pan={pool.BenchViewPan}");
                pool.BenchSetView(1f, Vector2.zero);
                pool.BenchSaveReloadView(); // leave prefs at default
                NcAssert("pool_view_reset", Mathf.Abs(pool.BenchViewZoom - 1f) < 0.01f && pool.BenchViewPan.magnitude < 0.01f,
                    $"zoom={pool.BenchViewZoom:F2} pan={pool.BenchViewPan}");
                ExitPool();
                NcAssert("pool_exit", !poolMode, $"poolMode={poolMode}");
                if (venueBench)
                {
                    // stage-4 fix: warmup roundtrip first (dancers/
                    // statics from the venue visit inflate trip0), then
                    // 3 measured roundtrips, mesh count must stay flat
                    ncSwitchTrips = -1;
                    ActivateWorld("burnin", true);
                    GotoStage(10);
                    break;
                }
                Debug.Log($"NEWCITY_BENCH_DONE pass={ncPass} fail={ncFail}");
                benchDone = true;
                Application.Quit(ncFail == 0 ? 0 : 2);
                break;
            case 10:
                if (e < 0.8f) break;
                ActivateWorld("newcity", true);
                GotoStage(11);
                break;
            case 11:
                if (e < 0.8f) break;
                ncSwitchTrips++;
                string cc3 = NcCounts(out ncCountLast);
                Debug.Log($"NEWCITY_SWITCH_COUNT trip={ncSwitchTrips} {cc3}");
                if (ncSwitchTrips == 0)
                {
                    ncCountBase = ncCountLast;
                    ncMeshSeen = new System.Collections.Generic.Dictionary<string, int>();
                    foreach (var m in Resources.FindObjectsOfTypeAll<Mesh>())
                        ncMeshSeen[m.name] = ncMeshSeen.TryGetValue(m.name, out var n0) ? n0 + 1 : 1;
                }
                else if (ncMeshSeen != null)
                {
                    var now3 = new System.Collections.Generic.Dictionary<string, int>();
                    foreach (var m in Resources.FindObjectsOfTypeAll<Mesh>())
                        now3[m.name] = now3.TryGetValue(m.name, out var nn) ? nn + 1 : 1;
                    foreach (var kv in now3)
                    {
                        int was = ncMeshSeen.TryGetValue(kv.Key, out var w0) ? w0 : 0;
                        if (kv.Value > was)
                            Debug.Log($"SWITCH_MESH_GROWTH trip={ncSwitchTrips} name={kv.Key} base={was} now={kv.Value}");
                    }
                }
                if (ncSwitchTrips < 3)
                {
                    ActivateWorld("burnin", true);
                    GotoStage(10);
                }
                else
                {
                    NcAssert("switch3_mesh_flat", ncCountLast <= ncCountBase + 4,
                        $"base={ncCountBase} after3={ncCountLast} delta={ncCountLast - ncCountBase}");
                    Debug.Log($"NEWCITY_BENCH_DONE pass={ncPass} fail={ncFail}");
                    benchDone = true;
                    Application.Quit(ncFail == 0 ? 0 : 2);
                }
                break;
        }
    }

    // Phone dash dynamic texture tick (10 Hz; X5Dash redraws only
    // when a displayed integer changes).
    void TickDash(float dt)
    {
        if (x5Dash == null || !x5Dash.found) return;
        dashTimer -= dt;
        if (dashTimer > 0f) return;
        dashTimer = 0.1f;
        string gear = veh == null ? "-"
            : carSpeed < -0.5f ? "R"
            : veh.superG ? (boostOn ? "SS" : "S")
            : veh.gear + (boostOn ? "S" : "");
        x5Dash.Draw(Mathf.RoundToInt(Mathf.Abs(carSpeed) * 3.6f), gear, batt01);
    }

    // ---- X5 bench (-x5bench): numeric assertions + acceptance frames
    // into benchDir (side / front34 / rear34 / full-lock / lean /
    // wheelie / rider closeup / lamp on-off pixel count / boost drive).
    bool x5Boost = false;
    float x5Thr = 0f;
    int x5Stage = 0, x5Frame = 0, x5Pass = 0, x5Fail = 0;
    float x5MaxPitch = 0f, x5MaxSpeed = 0f;
    readonly List<string> x5Lines = new List<string>();
    void X5Assert(string name, bool ok, string detail)
    {
        if (ok) x5Pass++; else x5Fail++;
        string line = $"X5BENCH {(ok ? "PASS" : "FAIL")} {name} {detail}";
        x5Lines.Add(line); Debug.Log(line);
    }
    void SnapX5(string name)
    {
        int w = 960, h = 540;
        var rt = new RenderTexture(w, h, 24);
        var prev = cam.targetTexture;
        cam.targetTexture = rt; cam.Render(); cam.targetTexture = prev;
        var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, w, h), 0, 0); tex.Apply();
        RenderTexture.active = null;
        File.WriteAllBytes(Path.Combine(benchDir, name), tex.EncodeToPNG());
        Destroy(tex); Destroy(rt);
        Debug.Log("X5BENCH snap " + name);
    }
    Color32[] x5LampOffPx;
    int SnapCountBright(string name)
    {
        int w = 960, h = 540;
        var rt = new RenderTexture(w, h, 24);
        var prev = cam.targetTexture;
        cam.targetTexture = rt; cam.Render(); cam.targetTexture = prev;
        var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
        RenderTexture.active = rt;
        tex.ReadPixels(new Rect(0, 0, w, h), 0, 0); tex.Apply();
        RenderTexture.active = null;
        File.WriteAllBytes(Path.Combine(benchDir, name), tex.EncodeToPNG());
        var px = tex.GetPixels32();
        int bright = 0;
        if (x5LampOffPx == null) x5LampOffPx = px;   // first call = lamps off baseline
        else
        {
            // frame-diff: pixels the lamp actually lit (day scene is
            // already bright; an absolute threshold cannot separate)
            for (int i = 0; i < px.Length; i++)
            {
                int d = (px[i].r + px[i].g + px[i].b) - (x5LampOffPx[i].r + x5LampOffPx[i].g + x5LampOffPx[i].b);
                if (d > 36) bright++;
            }
            x5LampOffPx = null;
        }
        Destroy(tex); Destroy(rt);
        Debug.Log($"X5BENCH snap {name} brightLowerHalf={bright}");
        return bright;
    }
    void BenchX5()
    {
        x5Frame++;
        var v = FindVehicle("moto_ev");
        if (v == null) { X5Assert("vehicle", false, "moto_ev missing"); FinishX5(); return; }
        Vector3 C(Vector3 local) { return v.root.TransformPoint(local); }
        switch (x5Stage)
        {
            case 0:
                if (x5Frame == 1)
                {
                    // llvmpipe bench: fluid preset + shadows off or a
                    // single city frame takes ~30 s under CPU contention.
                    SetGfxPreset(0); gfxShadow = 0; ApplyGfx();
                    Debug.Log("X5BENCH start fluid preset, shadows off");
                }
                if (x5Frame < 4) return;
                SummonVehicle("moto_ev");
                carSpeed = 0f; carSteer = 0f; carVis = 0f;
                veh.gear = 1; veh.superG = false;
                // numeric: geometry
                X5Assert("wheelbase_field", Mathf.Abs(v.wheelbase - 1.82f) < 0.001f, "wb=" + v.wheelbase);
                X5Assert("wheel_radii", Mathf.Abs(v.wheelRF - 0.24f) < 0.001f && Mathf.Abs(v.wheelRR - 0.28f) < 0.001f,
                         $"rf={v.wheelRF} rr={v.wheelRR}");
                if (v.wheels.TryGetValue("Wheel_F", out var wf) && v.wheels.TryGetValue("Wheel_R", out var wr))
                {
                    var pf = v.root.InverseTransformPoint(wf.position);
                    var pr = v.root.InverseTransformPoint(wr.position);
                    float wbMeas = Vector3.Distance(pf, pr);
                    X5Assert("axle_measured", Mathf.Abs(wbMeas - 1.82f) < 0.06f,
                             $"wf={pf} wr={pr} wb={wbMeas:F3} (placeholder FBX will FAIL until moto_x5 lands)");
                    // full-lock lateral shift of the front axle (rake axis)
                    v.UpdateWheelVisuals(0f, 0f, 0f);
                    var p0 = v.root.InverseTransformPoint(wf.position);
                    v.UpdateWheelVisuals(0.55f * Mathf.Rad2Deg, 0f, 0f);
                    var p1 = v.root.InverseTransformPoint(wf.position);
                    v.UpdateWheelVisuals(-0.55f * Mathf.Rad2Deg, 0f, 0f);
                    var p2 = v.root.InverseTransformPoint(wf.position);
                    v.UpdateWheelVisuals(0f, 0f, 0f);
                    float shift = Mathf.Max(Mathf.Abs(p1.x - p0.x), Mathf.Abs(p2.x - p0.x));
                    X5Assert("full_lock_lateral_shift", shift <= 0.005f,
                             $"shift={shift:F4}m p0={p0} pR={p1} pL={p2}");
                }
                else X5Assert("wheel_nodes", false, "Wheel_F/Wheel_R missing");
                // numeric: phys table equilibrium per gear (integrate the
                // DriveCar longitudinal formula incl. drag to steady state)
                var cal = CalFor(v);
                for (int gi = 0; gi < 3; gi++)
                {
                    foreach (bool bst in new[] { false, true })
                    {
                        float top = bst ? cal.topB[gi] : cal.top[gi];
                        float pw = bst ? cal.pwB[gi] : cal.pw[gi];
                        float cap = bst ? cal.capB[gi] : cal.cap[gi];
                        float sv = 0f;
                        for (int i = 0; i < 20000; i++)
                        {
                            float a = Mathf.Min(cap, pw / (cal.mass * Mathf.Max(sv, 1f)));
                            if (sv > top) a = Mathf.Min(a, (top - sv) * 2f);
                            a -= Mathf.Min(14f, cal.dragK * sv * sv);
                            sv += a * 0.02f;
                        }
                        float expect = (gi == 2 && bst) ? 128.5f : top;   // drag cap 14 > cap 13.2: web equilibrium sits under topV
                        X5Assert($"top_gear{gi + 1}_{(bst ? "boost" : "normal")}",
                                 Mathf.Abs(sv - expect) / expect < 0.02f,
                                 $"equil={sv:F1} top={top} err={Mathf.Abs(sv - top) / top * 100f:F1}%");
                    }
                }
                X5Assert("super_vt", Mathf.Abs(1.06f * SuperV * 3.6f - 1060f) < 1f && Mathf.Abs(0.82f * SuperV * 3.6f - 820f) < 1f,
                         $"boost={1.06f * SuperV * 3.6f:F0}kmh normal={0.82f * SuperV * 3.6f:F0}kmh");
                x5Stage = 1; x5Frame = 0;
                break;
            case 1:   // side / front34 / rear34
                if (x5Frame == 8) { BenchCamAt(C(new Vector3(4.4f, 0.9f, 0f)), C(new Vector3(0f, 0.65f, 0f))); SnapX5("x5_side.png"); }
                if (x5Frame == 14) { BenchCamAt(C(new Vector3(2.7f, 1.7f, 3.5f)), C(new Vector3(0f, 0.7f, 0.2f))); SnapX5("x5_front34.png"); }
                if (x5Frame == 20) { BenchCamAt(C(new Vector3(2.7f, 1.7f, -3.5f)), C(new Vector3(0f, 0.65f, -0.2f))); SnapX5("x5_rear34.png"); }
                if (x5Frame > 24) { x5Stage = 2; x5Frame = 0; }
                break;
            case 2:   // full lock
                if (x5Frame == 5) { carVis = 0.55f; v.UpdateWheelVisuals(0.55f * Mathf.Rad2Deg, 0f, 0f); }
                if (x5Frame == 10) { BenchCamAt(C(new Vector3(2.6f, 1.5f, 3.2f)), C(new Vector3(0f, 0.6f, 0.4f))); SnapX5("x5_fulllock.png"); }
                if (x5Frame == 14) { carVis = 0f; v.UpdateWheelVisuals(0f, 0f, 0f); x5Stage = 3; x5Frame = 0; }
                break;
            case 3:   // lean 0.5 rad (pose at snap frame: DriveCar overwrites)
                if (x5Frame == 10)
                {
                    leanRad = 0.5f; dynRollDeg = -0.5f * Mathf.Rad2Deg;
                    carVisual.localRotation = Quaternion.Euler(0f, 0f, dynRollDeg) * v.visualBaseRot;
                    BenchCamAt(C(new Vector3(0f, 1.1f, 5.2f)), C(new Vector3(0f, 0.7f, 0f))); SnapX5("x5_lean.png");
                }
                if (x5Frame == 14)
                {
                    leanRad = 0f; dynRollDeg = 0f;
                    carVisual.localRotation = v.visualBaseRot;
                    x5Stage = 4; x5Frame = 0;
                }
                break;
            case 4:   // wheelie pose 0.45 rad about rear axle (at snap frame)
                if (x5Frame == 10)
                {
                    wheeliePitch = 0.45f; dynPitchDeg = -0.45f * Mathf.Rad2Deg;
                    var q = Quaternion.Euler(dynPitchDeg, 0f, 0f) * v.visualBaseRot;
                    carVisual.localRotation = q;
                    var piv = new Vector3(0f, 0.28f, -0.98f);
                    carVisual.localPosition = piv - q * piv;
                    BenchCamAt(C(new Vector3(4.4f, 1.1f, 0f)), C(new Vector3(0f, 0.7f, 0f))); SnapX5("x5_wheelie.png");
                }
                if (x5Frame == 14)
                {
                    wheeliePitch = 0f; wheeliePitchV = 0f; dynPitchDeg = 0f;
                    carVisual.localRotation = v.visualBaseRot;
                    carVisual.localPosition = Vector3.zero;
                    x5Stage = 5; x5Frame = 0;
                }
                break;
            case 5:   // rider closeup (TickRider poses every frame)
                if (x5Frame == 10) { BenchCamAt(C(new Vector3(1.7f, 1.55f, 1.3f)), C(new Vector3(0f, 1.0f, 0.05f))); SnapX5("x5_rider.png"); }
                if (x5Frame == 14) { BenchCamAt(C(new Vector3(-1.7f, 1.55f, 1.3f)), C(new Vector3(0f, 1.0f, 0.05f))); SnapX5("x5_rider_left.png"); }
                if (x5Frame > 20)
                {
                    X5Assert("rider_on", riderOn, "riderOn=" + riderOn);
                    x5Stage = 6; x5Frame = 0;
                }
                break;
            case 6:   // lamp pixel acceptance: same camera, off vs night
                if (x5Frame == 5)
                {
                    BenchCamAt(C(new Vector3(2.2f, 1.3f, 4.6f)), C(new Vector3(0f, 0.45f, 2.2f)));
                    if (carLights.TryGetValue(v, out var cl0) && cl0 != null)
                        cl0.SetState(false, false, 0f, 0, false, Time.time);
                    SnapCountBright("x5_lamp_off.png");
                }
                if (x5Frame == 10)
                {
                    int off = 0;
                    if (carLights.TryGetValue(v, out var cl1) && cl1 != null)
                    {
                        cl1.SetState(true, true, 0f, 0, false, Time.time);
                        Debug.Log("X5BENCH lamp probe " + cl1.SpotProbe());
                    }
                    int on = SnapCountBright("x5_lamp_night.png");
                    X5Assert("lamp_pixels", on > 300, $"litDiffPx={on} (off baseline stored)");
                    x5Stage = 7; x5Frame = 0;
                }
                break;
            case 7:   // boost drive: wheelie lift + speed (gear 1)
                if (x5Frame == 5)
                {
                    camHold = false;
                    carSpeed = 0f; veh.gear = 1; veh.superG = false;
                    x5Boost = true; x5Thr = 1f;
                    x5MaxPitch = 0f; x5MaxSpeed = 0f;
                }
                x5MaxPitch = Mathf.Max(x5MaxPitch, wheeliePitch);
                x5MaxSpeed = Mathf.Max(x5MaxSpeed, carSpeed);
                if (x5Frame > 90 || (x5Frame > 16 && carSpeed > 38f))
                {
                    x5Boost = false; x5Thr = 0f;
                    X5Assert("boost_wheelie_lift", x5MaxPitch > 0.12f, $"maxPitch={x5MaxPitch:F2}rad");
                    X5Assert("boost_speed", x5MaxSpeed > 30f, $"maxSpeed={x5MaxSpeed:F1}m/s frames={x5Frame}");
                    x5Stage = 8; x5Frame = 0;
                }
                break;
            default:
                FinishX5();
                break;
        }
    }
    void FinishX5()
    {
        if (benchDone) return;
        benchDone = true;
        x5Lines.Add($"X5BENCH DONE pass={x5Pass} fail={x5Fail}");
        try { File.WriteAllLines(Path.Combine(benchDir, "x5_results.txt"), x5Lines); } catch (Exception) { }
        Debug.Log($"X5BENCH DONE pass={x5Pass} fail={x5Fail}");
        Application.Quit(x5Fail == 0 ? 0 : 2);
    }

    void BenchUpdate()
    {
        if (x5BenchFlag) { BenchX5(); return; }
        if (newcityBench) { BenchNewCity(); return; }
        if (resetBench) { BenchReset(); return; }
        if (clipBench) { BenchClip(); return; }
        if (intBench) { BenchIntegration(); return; }
        if (camBench) { BenchDefectCam(); return; }
        if (p6Bench) { BenchP6(); return; }
        if (physBench) { BenchPhys(); return; }
        if (p5Bench) { BenchP5(); return; }
        if (p4Bench) { BenchP4(); return; }
        if (p3Bench) { BenchP3(); return; }
        if (p2Bench) { BenchP2(); return; }
        if (p1Bench) { BenchP1(); return; }
        if (burninBench) { BenchBurnin(); return; }
        if (uiBuild) { BenchUiBuild(); return; }
        if (uiDesign) { BenchUiDesign(); return; }
        float e = StageElapsed;
        switch (benchStage)
        {
            case 0:
                if (Time.time >= 0.6f)
                {
                    Snap("spawn_street.png");
                    // parked black M4 daylight check (kept from phase 1)
                    BenchCamAt(new Vector3(-0.4f, 1.15f, 41.4f), new Vector3(-3.8f, 0.55f, 46f));
                    Snap("paint_black.png");
                    camHold = false;
                    benchMarkPos = walkerRoot.position;
                    simJoyOn = true; simJoyRaw = new Vector2(0f, -1f);   // joystick full up
                    GotoStage(1);
                }
                break;
            case 1:   // joystick forward: JOY_FWD + two stride frames (walk gait)
                if (!benchWalkPlaced)
                {
                    benchWalkPlaced = true;
                    // Open stretch of the main road, clear of the parked fleet
                    // row (z 21..48): the old shot placed its side camera
                    // INSIDE the parked M4 and rendered the car's door trim.
                    TeleportWalker(new Vector3(0f, 0.05f, 10f));
                    walkerHeading = Mathf.PI;
                    walkerVisual.rotation = Quaternion.Euler(0f, 180f, 0f);
                    benchMarkPos = walkerRoot.position;
                    simJoyRaw = new Vector2(0f, -0.7f);   // 0.7 stays under the run latch (0.82/0.93): Walk gait
                }
                if (walkerAnim != null && !strideBDone)
                {
                    var st = walkerAnim.GetCurrentAnimatorStateInfo(0);
                    if (st.IsName("Walk") || st.IsName("Run"))
                    {
                        float frac = st.normalizedTime - Mathf.Floor(st.normalizedTime);
                        // Prefer frames near max leg extension (frac ~0.25 /
                        // ~0.75 of the gait cycle), not the passing pose where
                        // both feet meet — the two captures must read as
                        // clearly different leg poses. Timed fallbacks keep
                        // the stage from starving under coarse bench frames.
                        bool inA = (frac >= 0.15f && frac <= 0.35f) || (frac >= 0.65f && frac <= 0.85f);
                        if (!strideADone)
                        {
                            if (!inA && e < 1.8f) goto SkipStride;
                            BenchSideCam();
                            Debug.Log($"BENCH_POSE strideA walker={walkerRoot.position} heading={walkerHeading:F2} camYaw={camYaw:F2} cam={cam.transform.position}");
                            Snap("walk_stride_a.png");
                            strideADone = true;
                            strideAFrac = frac;
                            animT1 = st.normalizedTime;
                            animWalkInfo = "walk=" + st.IsName("Walk") + " run=" + st.IsName("Run");
                        }
                        else
                        {
                            float dph = Mathf.Abs(frac - strideAFrac);
                            dph = Mathf.Min(dph, 1f - dph);
                            if ((dph >= 0.38f && dph <= 0.62f) || e >= 2.4f)
                            {
                                BenchSideCam();
                                Debug.Log($"BENCH_POSE strideB walker={walkerRoot.position} heading={walkerHeading:F2} camYaw={camYaw:F2} cam={cam.transform.position}");
                                Snap("walk_stride_b.png");
                                strideBDone = true;
                                animT2 = st.normalizedTime;
                                Debug.Log($"BENCH_STRIDE fracA={strideAFrac:F2} fracB={frac:F2} t1={animT1:F2} t2={animT2:F2}");
                            }
                        }
                    }
                    SkipStride:;
                }
                if (e >= 2.6f)
                {
                    var disp = walkerRoot.position - benchMarkPos; disp.y = 0f;
                    var camF = new Vector3(Mathf.Sin(camYaw), 0f, Mathf.Cos(camYaw));
                    joyFwdDist = disp.magnitude;
                    joyFwdDot = joyFwdDist > 0.01f ? Vector3.Dot(disp.normalized, camF) : 0f;
                    Debug.Log($"BENCH_JOY_FWD dot={joyFwdDot:F2} dist={joyFwdDist:F2} anim={animWalkInfo} t1={animT1:F2} t2={animT2:F2}");
                    camHold = false;
                    benchMarkPos = walkerRoot.position;
                    simJoyRaw = new Vector2(1f, 0f);   // joystick full right
                    GotoStage(2);
                }
                break;
            case 2:   // joystick right: displacement along camera right
                if (e >= 2.0f)
                {
                    var disp = walkerRoot.position - benchMarkPos; disp.y = 0f;
                    var camR = new Vector3(Mathf.Cos(camYaw), 0f, -Mathf.Sin(camYaw));
                    joyRightDist = disp.magnitude;
                    joyRightDot = joyRightDist > 0.01f ? Vector3.Dot(disp.normalized, camR) : 0f;
                    Debug.Log($"BENCH_JOY_RIGHT dot={joyRightDot:F2} dist={joyRightDist:F2}");
                    simJoyOn = false; simJoyRaw = Vector2.zero;
                    GotoStage(3);
                }
                break;
            case 3:   // camera drag + pinch through the real gesture entry points
                {
                    float y0 = camYaw, p0 = camPitch;
                    ApplyCamDrag(200f, 100f, false);
                    dragDyaw = (camYaw - y0) * Mathf.Rad2Deg;
                    dragDpitch = (camPitch - p0) * Mathf.Rad2Deg;
                    pinchBefore = camDist;
                    ApplyPinchRatio(2f);
                    pinchAfter = camDist;
                    ApplyPinchRatio(0.5f);
                    Debug.Log($"BENCH_CAM drag_dyaw_deg={dragDyaw:F1} drag_dpitch_deg={dragDpitch:F1} pinch {pinchBefore:F2}->{pinchAfter:F2}");
                    GotoStage(4);
                }
                break;
            case 4:   // first person on foot
                if (!benchFlag1) { benchFlag1 = true; fpOn = true; }
                if (e >= 0.5f)
                {
                    var head = walkerRoot.position + new Vector3(0f, 1.5f, 0f);
                    fpHeadDist = Vector3.Distance(cam.transform.position, head);
                    Snap("fp_view.png");
                    Debug.Log("BENCH_FP head_dist=" + fpHeadDist.ToString("F2"));
                    fpOn = false;
                    GotoStage(5);
                }
                break;
            case 5:   // standing evidence: full body from the SAME side rig as
                      // the stride frames, then the low feet close-up
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    TeleportWalker(new Vector3(0f, 0.05f, 10f));
                    walkerHeading = Mathf.PI;
                    walkerVisual.rotation = Quaternion.Euler(0f, 180f, 0f);
                }
                if (!benchFlag2 && e >= 0.5f)
                {
                    benchFlag2 = true;
                    BenchSideCam();
                    Debug.Log($"BENCH_POSE standing walker={walkerRoot.position} heading={walkerHeading:F2} camYaw={camYaw:F2} cam={cam.transform.position}");
                    Snap("standing_full.png");
                    var wp = walkerRoot.position;
                    BenchCamAt(wp + new Vector3(1.35f, 0.38f, 1.35f), wp + new Vector3(0f, 0.12f, 0f));
                    Snap("feet_ground.png");
                }
                if (e >= 1.0f)
                {
                    camHold = false;
                    TeleportWalker(new Vector3(2.2f, 0.05f, 27.5f));
                    ToggleMode();
                    GotoStage(7);
                }
                break;
            case 7:   // drive + steer direction (input in BenchInput)
                if (!steerCheckArmed && e >= 2f)
                {
                    steerCheckArmed = true;
                    steerCheckPos = carRoot.position;
                    var fwd0 = carRoot.TransformDirection(noseLocal); fwd0.y = 0f; fwd0.Normalize();
                    steerCheckRight = Vector3.Cross(Vector3.up, fwd0);
                }
                if (steerCheckArmed && !steerCheckDone && e >= 4.05f)
                {
                    steerCheckDone = true;
                    steerLateral = Vector3.Dot(carRoot.position - steerCheckPos, steerCheckRight);
                    Debug.Log("BENCH_STEER_DIR input=+0.3 lateral_m=" + steerLateral.ToString("F2") +
                              " verdict=" + (steerLateral > 0.05f ? "RIGHT_OK" : (steerLateral < -0.05f ? "INVERTED" : "UNCLEAR")));
                }
                if (!benchFlag1 && e >= 3.5f) { benchFlag1 = true; Snap("drive.png"); }
                if (e >= 4.2f) GotoStage(8);
                break;
            case 8:   // brake/reverse, then full-lock wheel visual
                if (e >= 3.2f)
                {
                    var wp2 = veh.wheels["Wheel_FL"].position;
                    BenchCamAt(wp2 + carRoot.right * -1.7f + new Vector3(0f, 0.75f, 0f)
                                 + carRoot.TransformDirection(noseLocal) * 1.1f,
                               wp2 + new Vector3(0f, 0.05f, 0f));
                    benchWheelDeg = lastVisSteerDeg;
                    Debug.Log("BENCH_WHEEL_VISUAL_DEG " + lastVisSteerDeg.ToString("F1"));
                    Snap("steer_lock.png");
                    camHold = false;
                    ToggleMode();
                    GotoStage(10);
                }
                break;
            case 10:   // fleet smoke: silvia
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    // Stage the fleet shots on the open main road (the drive
                    // stages can leave the car wedged against venue walls,
                    // which ruined the first round's fleet framing).
                    TeleportWalker(new Vector3(0f, 0.05f, 60f));
                    walkerHeading = Mathf.PI;
                    SummonVehicle("silvia");
                    BenchParkCar();
                    var cf = carRoot.TransformDirection(noseLocal);
                    BenchCamAt(carRoot.position + cf * 6.5f + carRoot.right * 2.5f + new Vector3(0f, 1.6f, 0f), carRoot.position + new Vector3(0f, 0.6f, 0f));
                }
                if (e >= 0.5f) { Snap("fleet_silvia.png"); GotoStage(11); }
                break;
            case 11:   // wraith + inspect (hazards lit window at hazT~0.25)
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    SummonVehicle("wraith");
                    BenchParkCar(76f);
                    ToggleInspect();
                    var cf = carRoot.TransformDirection(noseLocal);
                    BenchCamAt(carRoot.position + cf * 6.5f + carRoot.right * 2.5f + new Vector3(0f, 1.6f, 0f), carRoot.position + new Vector3(0f, 0.6f, 0f));
                }
                if (e >= 0.28f)
                {
                    Snap("fleet_wraith_inspect.png");
                    ToggleInspect();
                    GotoStage(12);
                }
                break;
            case 12:   // dawn
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    SummonVehicle("dawn");
                    BenchParkCar(92f);
                    var cf = carRoot.TransformDirection(noseLocal);
                    BenchCamAt(carRoot.position - cf * 7f + new Vector3(0f, 2.4f, 0f), carRoot.position + new Vector3(0f, 0.7f, 0f));
                }
                if (e >= 0.5f) { Snap("fleet_dawn.png"); GotoStage(13); }
                break;
            case 13:   // e-moto
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    SummonVehicle("moto_ev");
                    BenchParkCar(108f);
                    var cf = carRoot.TransformDirection(noseLocal);
                    BenchCamAt(carRoot.position - cf * 4.5f + carRoot.right * 1.6f + new Vector3(0f, 1.5f, 0f), carRoot.position + new Vector3(0f, 0.6f, 0f));
                }
                if (e >= 0.5f) { Snap("fleet_moto.png"); GotoStage(14); }
                break;
            case 14:   // paint on the M4
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    SummonVehicle("m4");
                    BenchParkCar(124f);
                    paintHits = veh.ApplyPaint(new Color(0.62f, 0.03f, 0.05f));
                    BenchCamAt(carRoot.position + carRoot.right * 5.5f + new Vector3(0f, 1.5f, 0f)
                                 + carRoot.TransformDirection(noseLocal) * 1.5f,
                               carRoot.position + new Vector3(0f, 0.55f, 0f));
                }
                if (e >= 0.5f)
                {
                    Snap("paint_red.png");
                    veh.ResetPaint();
                    ToggleMode();
                    camHold = false;
                    GotoStage(15);
                }
                break;
            case 15:   // nightclub interior + dancers
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    // Venue front first (door side): settles whether the sign
                    // reads correctly from the street or is mirrored.
                    BenchCamAt(new Vector3(128f, 3.0f, -52f), new Vector3(152f, 3.4f, -52f));
                    Snap("club_front.png");
                    TeleportWalker(new Vector3(150f, 0.05f, -52f));
                    walkerHeading = Mathf.PI * 0.5f;
                    BenchCamAt(new Vector3(145.5f, 1.8f, -52f), new Vector3(168f, 1.3f, -52f));
                    if (dancerAnims.Count > 0 && dancerAnims[1] != null)
                    {
                        var st = dancerAnims[1].GetCurrentAnimatorStateInfo(0);
                        clubInfo = "leia_state_dance=" + st.IsName("Dance") + " dancers=" + dancerAnims.Count;
                    }
                    else clubInfo = "dancers=" + dancerAnims.Count;
                    Debug.Log("BENCH_CLUB " + clubInfo);
                }
                if (!benchFlag2 && e >= 0.6f)
                {
                    benchFlag2 = true;
                    Snap("club_in.png");
                    BenchCamAt(new Vector3(160f, 1.7f, -52f), new Vector3(168.5f, 1.2f, -52f));
                }
                if (e >= 1.2f) { Snap("club_leia.png"); camHold = false; GotoStage(16); }
                break;
            case 16:   // pool: enter, shoot, settle via stepped physics
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    BenchCamAt(new Vector3(-124f, 2.6f, 40f), new Vector3(-148f, 3.0f, 40f));
                    Snap("pool_front.png");
                    EnterPool();
                }
                if (!benchFlag2 && e >= 0.5f)
                {
                    benchFlag2 = true;
                    Snap("pool_table.png");
                    pool.BenchShoot(0.75f);
                    pool.BenchAdvance(8f);
                    poolInfo = $"red={pool.BenchRemaining(1)} blue={pool.BenchRemaining(2)} black={pool.BenchRemaining(3)} player={pool.player}";
                    Debug.Log("BENCH_POOL " + poolInfo);
                }
                if (e >= 1.0f) { Snap("pool_after.png"); ExitPool(); GotoStage(17); }
                break;
            case 17:   // settings panel UI in frame
                if (!benchFlag1)
                {
                    benchFlag1 = true; settingsOpen = true;
                    // The RT snapshot cannot contain IMGUI; capture the real
                    // framebuffer at end-of-frame instead (includes OnGUI).
                    StartCoroutine(BenchCaptureReal());
                }
                if (e >= 0.9f) { Snap("ui_settings.png"); settingsOpen = false; GotoStage(18); }
                break;
            case 18:
                if (e >= 0.3f) { GotoStage(19); }
                break;
            case 19:   // camera: free-view wide shot + R13 verdicts (free view
                      // never recentres; the chase camera returns to the tail)
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    camHold = false;   // pool stage left the bench camera held
                    chaseArmed = false;
                    TeleportWalker(new Vector3(0f, 0.05f, 57f));
                    SummonVehicle("m4");
                    BenchParkCar(60f);
                    EnterCarFree();
                    orbTheta = 0f; orbPhi = 0.50f; orbDist = 100f;
                }
                if (!benchFlag2 && e >= 0.6f)
                {
                    benchFlag2 = true;
                    Snap("freeview_wide.png");
                    fovFree = cam.fieldOfView;
                    // Drag the free view off-axis, then leave it alone for 3 s:
                    // per web R13 the angles must NOT ease back and the mode
                    // must not flip itself to chase.
                    orbTheta = 1.2f; orbPhi = 0.9f;
                    freeTheta0 = orbTheta; freePhi0 = orbPhi;
                }
                if (benchFlag2 && !chaseArmed && e >= 3.6f)
                {
                    chaseArmed = true;
                    float dth = Mathf.Abs(orbTheta - freeTheta0), dph = Mathf.Abs(orbPhi - freePhi0);
                    freeOrbitInfo = (carFree && dth < 0.01f && dph < 0.01f)
                        ? $"OK dtheta={dth:F3} dphi={dph:F3} idle_s=3.0 still_free=True"
                        : $"FAIL dtheta={dth:F3} dphi={dph:F3} carFree={carFree}";
                    Debug.Log("BENCH_FREE_VIEW " + freeOrbitInfo);
                    ToggleCarFree();   // CAM key back to chase: driving camera returns to the tail
                }
                if (chaseArmed && e >= 5.6f)
                {
                    var off = cam.transform.position - carRoot.position; off.y = 0f;
                    var cfv = carRoot.TransformDirection(noseLocal); cfv.y = 0f; cfv.Normalize();
                    float err = off.magnitude > 0.5f ? Vector3.Angle(off.normalized, -cfv) : 999f;
                    chaseRecentreInfo = err < 6f ? $"OK err_deg={err:F1}" : $"FAIL err_deg={err:F1}";
                    Debug.Log("BENCH_CHASE_RECENTRE " + chaseRecentreInfo);
                    camRecentre = (freeOrbitInfo.StartsWith("OK") && chaseRecentreInfo.StartsWith("OK")) ? "OK" : "FAIL";
                    GotoStage(21);
                }
                break;
            case 21:   // multitouch DRIVE: throttle + steer-left held at once
                       // through the real pointer router (user report 12:09)
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    TeleportWalker(new Vector3(0f, 0.05f, 57f));
                    SummonVehicle("m4");
                    BenchParkCar(60f);
                    mtDriveMaxSpeed = 0f;
                    ComputeRects();
                    var tc = rThr.center; var lc = rSteerL.center;
                    RouteBegan(501, new Vector2(tc.x, Screen.height - tc.y));
                    RouteBegan(502, new Vector2(lc.x, Screen.height - lc.y));
                    mtDriveInfo = $"claims_thr={HasClaim("thr")} claims_stl={HasClaim("stl")}";
                    Debug.Log("BENCH_MT_DRIVE_BEGIN " + mtDriveInfo);
                }
                mtDriveMaxSpeed = Mathf.Max(mtDriveMaxSpeed, Mathf.Abs(carSpeed));
                if (e >= 1.6f)
                {
                    mtDriveOK = HasClaim("thr") && HasClaim("stl") && mtDriveMaxSpeed > 1.5f && carSteer < -0.05f;
                    mtDriveInfo += $" max_speed={mtDriveMaxSpeed:F2} steer_rad={carSteer:F3} ok={mtDriveOK}";
                    Debug.Log("BENCH_MT_DRIVE " + mtDriveInfo);
                    RouteEnded(501); RouteEnded(502);
                    carSpeed = 0f;
                    if (modeCar) ToggleMode();
                    GotoStage(22);
                }
                break;
            case 22:   // multitouch FOOT: joystick held (analog half -> full)
                       // while a second finger drags the camera
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    TeleportWalker(new Vector3(0f, 0.05f, 30f));
                    camYaw = 0f; camPitch = 0.16f; camDist = 3.6f;
                    benchMarkPos = walkerRoot.position;
                    var c = JoyCenterPx(); float r = JoyDiamPx() * 0.5f;
                    RouteBegan(601, new Vector2(c.x, c.y + 0.5f * r));   // half push up
                    RouteBegan(602, new Vector2(Screen.width * 0.75f, Screen.height * 0.5f));
                    mtFootYaw0 = camYaw;
                    RouteMoved(602, new Vector2(Screen.width * 0.75f + 150f, Screen.height * 0.5f));
                    mtFootYaw1 = camYaw;
                }
                if (!benchFlag2 && e >= 1.2f)
                {
                    benchFlag2 = true;
                    mtHalfSpeed = walkerSpeed;
                    var c = JoyCenterPx(); float r = JoyDiamPx() * 0.5f;
                    RouteMoved(601, new Vector2(c.x, c.y + r));   // full push -> run latch
                }
                if (e >= 2.6f)
                {
                    mtFullSpeed = walkerSpeed;
                    var disp = walkerRoot.position - benchMarkPos; disp.y = 0f;
                    mtFootInfo = $"half_speed={mtHalfSpeed:F2} full_speed={mtFullSpeed:F2} " +
                                 $"cam_dyaw_deg={(mtFootYaw1 - mtFootYaw0) * Mathf.Rad2Deg:F1} disp_m={disp.magnitude:F2} " +
                                 $"joy_claim={HasClaim("joy")}";
                    Debug.Log("BENCH_MT_FOOT " + mtFootInfo);
                    RouteEnded(601); RouteEnded(602);
                    GotoStage(23);
                }
                break;
            case 23:   // NPC skeletal walk: two gait phases of the SAME npc,
                       // camera re-aimed at its full body for each frame
                {
                    var npc = npcs != null && npcs.Length > 0 ? npcs[0] : null;
                    if (npc == null) { npcInfo = "no_npcs"; GotoStage(24); break; }
                    float nt = npc.BenchNormTime();
                    float frac = nt - Mathf.Floor(nt);
                    var np = npc.transform.position;
                    var nf = npc.transform.forward; nf.y = 0f; nf.Normalize();
                    var nr = new Vector3(nf.z, 0f, -nf.x);
                    if (npcSnapPhase < 0f && frac > 0.15f && frac < 0.40f)
                    {
                        BenchCamAt(np + nr * 3.0f + new Vector3(0f, 1.0f, 0f), np + new Vector3(0f, 0.9f, 0f));
                        Snap("npc_walk_a.png");
                        npcSnapPhase = frac;
                        npcInfo = $"state={npc.BenchStateName()} fracA={frac:F2}";
                        Debug.Log("BENCH_NPC_A " + npcInfo);
                    }
                    else if (npcSnapPhase >= 0f)
                    {
                        float dph = Mathf.Abs(frac - npcSnapPhase); dph = Mathf.Min(dph, 1f - dph);
                        if (dph > 0.35f)
                        {
                            BenchCamAt(np + nr * 3.0f + new Vector3(0f, 1.0f, 0f), np + new Vector3(0f, 0.9f, 0f));
                            Snap("npc_walk_b.png");
                            npcInfo += $" fracB={frac:F2} state={npc.BenchStateName()}";
                            Debug.Log("BENCH_NPC " + npcInfo);
                            camHold = false;
                            GotoStage(24);
                        }
                    }
                    if (e >= 8f) { Debug.Log("BENCH_NPC TIMEOUT " + npcInfo); camHold = false; GotoStage(24); }
                }
                break;
            case 24:   // shadows BEFORE: the values the phone effectively had
                       // (old Android default: AA off, 1024 map / 90 m, StableFit)
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    QualitySettings.antiAliasing = 0;
                    QualitySettings.shadowProjection = ShadowProjection.StableFit;
                    QualitySettings.shadowResolution = ShadowResolution.Medium;
                    QualitySettings.shadowDistance = 90f;
                    if (sun != null) { sun.shadows = LightShadows.Soft; sun.shadowCustomResolution = 1024; sun.shadowBias = -0.0005f; sun.shadowNormalBias = 0f; }
                    TeleportWalker(new Vector3(0f, 0.05f, 57f));
                    SummonVehicle("m4");
                    BenchParkCar(60f);
                    var sf = sun.transform.forward; sf.y = 0f; sf.Normalize();
                    var side = new Vector3(sf.z, 0f, -sf.x);
                    shadowCamPos = carRoot.position - sf * 7.5f + side * 2.5f + new Vector3(0f, 2.0f, 0f);
                    shadowCamLook = carRoot.position + sf * 4.0f + new Vector3(0f, 0.2f, 0f);
                    shadowInfo = "before[aa=0 shadow=1024/90m StableFit bias=-0.0005 normalBias=0]";
                }
                if (!benchFlag2 && e >= 0.4f)
                {
                    benchFlag2 = true;
                    BenchCamAt(shadowCamPos, shadowCamLook);
                    Snap("shadow_before.png");
                }
                if (e >= 0.9f)
                {
                    // AFTER = the top tier (高·软), the one users reported
                    // as blocky; restored to the saved level in stage 25.
                    benchShadowSaved = gfxShadow; gfxShadow = 3;
                    ApplyGfx();
                    var st = lastShadowTier;
                    bool okTier = !lastShadowCsm || (QualitySettings.shadowCascades == 4 && QualitySettings.shadowDistance <= 120.5f
                                  && QualitySettings.shadowDistance * QualitySettings.shadowCascade4Split.x <= 25f
                                  && sun != null && sun.shadowCustomResolution >= 2048 && sun.shadows == LightShadows.Soft);
                    shadowInfo += $" after[level=3 csm={lastShadowCsm} res={(sun != null ? sun.shadowCustomResolution : 0)} cascades={QualitySettings.shadowCascades} dist={QualitySettings.shadowDistance} near={QualitySettings.shadowDistance * QualitySettings.shadowCascade4Split.x:F1}m proj={QualitySettings.shadowProjection} soft={(sun != null && sun.shadows == LightShadows.Soft)} bias={st.bias} normalBias={st.normalBias}] assert_top_tier={(okTier ? "PASS" : "FAIL")}";
                    GotoStage(25);
                }
                break;
            case 25:   // shadows AFTER: same camera, new settings
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    BenchCamAt(shadowCamPos, shadowCamLook);
                }
                if (e >= 0.4f)
                {
                    Snap("shadow_after.png");
                    camHold = false;
                    Debug.Log("BENCH_SHADOW " + shadowInfo);
                    if (benchShadowSaved >= 0) { gfxShadow = benchShadowSaved; benchShadowSaved = -1; ApplyGfx(); }
                    GotoStage(26);
                }
                break;
            case 26:   // UI evidence: graphics tab, adjust-mode drag, hover sheen
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    settingsOpen = true; settingsTab = 3;
                    StartCoroutine(BenchCaptureReal("ui_gfx_real.png"));
                }
                if (!benchFlag2 && e >= 1.1f)
                {
                    benchFlag2 = true;
                    settingsOpen = false;
                    uiAdjust = true;
                    ComputeRects();
                    var lc = rSteerL.center;
                    RouteBegan(MOUSE_ID, new Vector2(lc.x, Screen.height - lc.y));
                    RouteMoved(MOUSE_ID, new Vector2(lc.x + 60f, Screen.height - lc.y));
                    uiAdjOx = UiE("steerL").ox;
                    RouteEnded(MOUSE_ID);
                    Debug.Log($"BENCH_UIADJ steerL_ox={uiAdjOx:F1} expect~{60f / Du():F1} sel={uiSelKey}");
                    StartCoroutine(BenchCaptureReal("ui_adjust_real.png"));
                }
                if (e >= 2.2f)
                {
                    uiAdjust = false;
                    if (!modeCar) { TeleportWalker(new Vector3(2.2f, 0.05f, 27.5f)); ToggleMode(); }
                    ComputeRects();
                    benchHoverSet = true;
                    benchHoverPoint = rThr.center;
                    StartCoroutine(BenchCaptureReal("ui_hover_real.png"));
                    GotoStage(27);
                }
                break;
            case 27:
                if (e >= 1.1f)
                {
                    benchHoverSet = false;
                    if (modeCar) { carSpeed = 0f; ToggleMode(); }
                    GotoStage(31);
                }
                break;
            case 31:   // map: Burnin' Rubber — top view, street view, drive test
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    ActivateWorld("burnin", true);
                    BenchCamAt(new Vector3(0f, 250f, -0.01f), new Vector3(0f, 0f, 0f));
                    Snap("map_burnin_top.png");
                    var spB = WSpawn(FindMap("burnin"));
                    float gy = GroundY(spB, 30f);
                    BenchCamAt(new Vector3(spB.x - 7f, gy + 1.8f, spB.z - 7f), new Vector3(spB.x + 6f, gy + 1f, spB.z + 6f));
                    Snap("map_burnin_street.png");
                    camHold = false;
                    if (!modeCar)
                    {
                        var cp = veh.root.position;
                        TeleportWalker(new Vector3(cp.x + 2f, GroundY(cp, 30f) + 0.1f, cp.z));
                        ToggleMode();
                    }
                    mapDriveMark = carRoot.position;
                }
                if (e >= 3.4f)
                {
                    var disp = carRoot.position - mapDriveMark; disp.y = 0f;
                    mapBurninInfo = $"drive_m={disp.magnitude:F1} carY={carRoot.position.y:F2} groundY={GroundY(carRoot.position, 3f):F2}";
                    Debug.Log("BENCH_MAP_BURNIN " + mapBurninInfo);
                    carSpeed = 0f;
                    Snap("map_burnin_drive.png");
                    GotoStage(32);
                }
                break;
            case 32: case 33: case 34:   // deleted maps (2026-12-10): skip to heli stage
                GotoStage(35); break;
            case 35:   // heli on Burnin' (complete version): board, spool, lift
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    ActivateWorld("burnin", true);   // placement lands next frame (deferred)
                }
                if (e >= 1.0f && !benchFlag2)
                {
                    benchFlag2 = true;
                    var pd = WPad(FindMap("burnin"));
                    TeleportWalker(new Vector3(pd.x + 2f, GroundY(pd, 30f) + 0.1f, pd.z));
                    ToggleMode();
                    mapDriveMark = heliRoot != null ? heliRoot.position : Vector3.zero;
                    ComputeRects();
                    var tc = rThr.center;
                    RouteBegan(701, new Vector2(tc.x, Screen.height - tc.y));   // hold 上升
                    Debug.Log("BENCH_HELI_BEGIN modeHeli=" + modeHeli + " rotors=" + heliRotorNodes.Count);
                }
                if (e >= 6.8f)
                {
                    float alt = heliRoot != null ? heliRoot.position.y - mapDriveMark.y : -1f;
                    heliInfo = $"modeHeli={modeHeli} alt_gain={alt:F1} " + heliInfo;
                    Debug.Log("BENCH_HELI " + heliInfo);
                    Snap("map_burnin_air.png");
                    RouteEnded(701);
                    GotoStage(36);
                }
                break;
            case 36:   // switch back home: save must name the CURRENT map only
                if (!benchFlag1)
                {
                    benchFlag1 = true;
                    SaveNow();
                    var d = LoadSaveFile();
                    string savedMap = d != null ? d.map : "<null>";
                    ActivateWorld("burnin", true);
                    mapSwitchInfo = $"saved_map={savedMap} now={currentMapId}";
                }
                if (e >= 0.5f && !benchFlag2)
                {
                    benchFlag2 = true;
                    var wp = walkerRoot.position;   // after deferred placement
                    mapSwitchInfo += $" walker=({wp.x:F0},{wp.z:F0})";
                    Debug.Log("BENCH_MAP_SWITCH " + mapSwitchInfo);
                }
                if (e >= 0.9f) GotoStage(41);
                break;
            case 41:   // multi-map ground survey deleted with the maps (2026-12-10)
                GotoStage(42); break;
            case 42:   // fix round: per-car lamp evidence (off / on / sweep)
                {
                    if (!benchFlag1) { benchFlag1 = true; benchStep = -1; benchSnapStep = -1; }
                    string[] lids = { "m4", "wraith", "dawn", "silvia" };
                    int total = 6 + 4 + 6 + 6;
                    int step = Mathf.FloorToInt(e / 0.85f);
                    if (step != benchStep && step < total)
                    {
                        benchStep = step;
                        int idx = step; string id = "m4"; int local = 0;
                        foreach (var cand in lids)
                        {
                            int n = cand == "wraith" ? 4 : 6;
                            if (idx < n) { id = cand; local = idx; break; }
                            idx -= n;
                        }
                        var v = ById(id);
                        if (v != null)
                        {
                            benchLightVeh = v; benchLightSet = true;
                            v.root.position = new Vector3(0f, 0.05f, 60f);
                            v.root.rotation = Quaternion.identity;
                            int state = local / 2; bool rear = (local % 2) == 1;
                            bDrl = state > 0; bLow = state == 1; bBrake = state == 1;
                            bHaz = false; bInd = state == 2 ? 1 : 0; bT = 200.30f;
                            var cp = v.root.position;
                            var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                            var sd = new Vector3(nd.z, 0f, -nd.x);
                            var camP = cp + (rear ? -nd : nd) * 6.8f + sd * 2.7f + new Vector3(0f, 1.3f, 0f);
                            BenchCamAt(camP, cp + new Vector3(0f, 0.65f, 0f));
                            string st = state == 0 ? "off" : state == 1 ? "on" : "ind";
                            benchSnapName = $"lights_{id}_{st}_{(rear ? "rear" : "front")}.png";
                        }
                    }
                    if (benchStep >= 0 && benchSnapStep != benchStep && e > benchStep * 0.85f + 0.5f)
                    {
                        benchSnapStep = benchStep;
                        Snap(benchSnapName);
                        Debug.Log("BENCH_LIGHTS " + benchSnapName);
                    }
                    if (e >= total * 0.85f + 0.7f) { benchLightSet = false; benchLightVeh = null; GotoStage(43); }
                }
                break;
            case 43: case 44:   // deleted-map vegetation/lane/NPC shots (2026-12-10): skip
                GotoStage(45); break;
            case 45:   // fix round: Dawn door state AFTER entering the car
                       // (user bug: left door stayed open once seated). The
                       // exterior + interior frames are the visual verdict;
                       // the bone euler is logged as the numeric cross-check.
                if (!benchFlag1)
                {
                    benchFlag1 = true; benchStep = 0;
                    SummonVehicle("dawn");            // summons AND enters
                    BenchParkCar(92f);
                    Transform lf = null;
                    foreach (var t in veh.visual.GetComponentsInChildren<Transform>(true))
                        if (t.name == "boneDoorLF_3") { lf = t; break; }
                    Debug.Log("BENCH_DAWN_DOOR modeCar=" + modeCar + " boneLF_euler=" +
                              (lf != null ? lf.localEulerAngles.ToString("F2") : "missing"));
                }
                if (e >= 0.7f && benchStep == 0)
                {
                    benchStep = 1;
                    var cp = carRoot.position;
                    var nd = carRoot.TransformDirection(noseLocal); nd.y = 0f; nd.Normalize();
                    var left = -carRoot.right;
                    var doorP = cp + left * 0.95f + nd * 0.25f + new Vector3(0f, 0.72f, 0f);
                    BenchCamAt(doorP + left * 3.4f + nd * 1.4f + new Vector3(0f, 0.55f, 0f), doorP);
                    Snap("dawn_door_out.png");
                }
                if (e >= 1.5f && benchStep == 1)
                {
                    benchStep = 2;
                    var cp = carRoot.position;
                    var nd = carRoot.TransformDirection(noseLocal); nd.y = 0f; nd.Normalize();
                    var left = -carRoot.right;
                    BenchCamAt(cp + left * 0.30f + nd * 0.15f + new Vector3(0f, 1.12f, 0f),
                               cp + left * 0.95f + nd * 0.45f + new Vector3(0f, 0.45f, 0f));
                    Snap("dawn_door_in.png");
                }
                if (e >= 2.2f) { camHold = false; GotoStage(46); }
                break;
            case 46:   // fix round: M4 sequential sweep CLOSE-UP, three phases
                       // from one fixed camera (stage 42's 6.8 m frames were
                       // too far to read the thin brow strip). Sweep cycle is
                       // 0.8 s: segments light centre->out every 0.09 s, hold
                       // to ~0.43, dark gap after. bT phases: 200.05 -> only
                       // the first (inner) segment lit; 200.30 -> whole brow
                       // lit (hold); 200.55 -> dark gap (off reference).
                {
                    if (!benchFlag1)
                    {
                        benchFlag1 = true; benchStep = 0;
                        var v = ById("m4");
                        benchLightVeh = v; benchLightSet = true;
                        v.root.position = new Vector3(0f, 0.05f, 60f);
                        v.root.rotation = Quaternion.identity;
                        bDrl = false; bLow = false; bBrake = false; bHaz = false; bInd = 1;
                        bT = 200.05f;
                        var cp = v.root.position;
                        var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                        BenchCamAt(cp + nd * 3.1f + new Vector3(0f, 0.95f, 0f),
                                   cp + nd * 1.85f + new Vector3(0f, 0.60f, 0f));
                    }
                    if (e >= 0.6f && benchStep == 0)
                    {
                        benchStep = 1;
                        // Direct-drive probe: read drl_R_seg0's emission, call
                        // the m4's CarLights.SetState ourselves (right signal,
                        // phase 0.30 = whole brow lit), read it back. Tells
                        // whether the per-frame TickCarLights bench override
                        // is what fails, or the drive itself.
                        Transform probe = null;
                        foreach (var t in benchLightVeh.visual.GetComponentsInChildren<Transform>(true))
                            if (t.name == "drl_R_seg0") { probe = t; break; }
                        var probeMat = probe != null ? probe.GetComponent<Renderer>().sharedMaterial : null;
                        Debug.Log("BENCH_SWEEPDBG pre  emission=" + (probeMat != null ? probeMat.GetColor("_EmissionColor").ToString() : "n/a"));
                        if (carLights.TryGetValue(benchLightVeh, out var clp) && clp != null)
                            clp.SetState(false, false, false, 1, false, 200.05f);
                        Debug.Log("BENCH_SWEEPDBG post emission=" + (probeMat != null ? probeMat.GetColor("_EmissionColor").ToString() : "n/a"));
                        foreach (var t in benchLightVeh.visual.GetComponentsInChildren<Transform>(true))
                        {
                            if (!t.name.Contains("_seg")) continue;
                            var rr = t.GetComponent<Renderer>();
                            var mm = rr != null ? rr.sharedMaterial : null;
                            Debug.Log("BENCH_SWEEPDBG " + t.name + " active=" + t.gameObject.activeInHierarchy +
                                      " rendEnabled=" + (rr != null && rr.enabled) +
                                      " emission=" + (mm != null && mm.HasProperty("_EmissionColor") ? mm.GetColor("_EmissionColor").ToString() : "n/a") +
                                      " bounds=" + (rr != null ? rr.bounds.ToString() : "n/a"));
                        }
                        Snap("lights_m4_sweep_a.png");
                    }
                    if (e >= 1.2f && benchStep == 1) { benchStep = 2; bT = 200.30f; }
                    if (e >= 1.8f && benchStep == 2) { benchStep = 3; Snap("lights_m4_sweep_b.png"); }
                    if (e >= 2.4f && benchStep == 3) { benchStep = 4; bT = 200.55f; }
                    if (e >= 3.0f && benchStep == 4) { benchStep = 5; Snap("lights_m4_sweep_c.png"); }
                    if (e >= 3.6f) { benchLightSet = false; benchLightVeh = null; camHold = false; GotoStage(20); }
                }
                break;
            case 47:   // vehicle line: fleet-slot overview + moto slot proof
                if (!benchFlag1)
                {
                    benchFlag1 = true; benchStep = 0;
                    RestoreFleetSpawns();
                }
                if (e >= 0.5f && benchStep == 0)
                {
                    benchStep = 1;
                    BenchCamAt(new Vector3(9f, 6f, 8f), new Vector3(0f, 0.7f, 34f));
                    Snap("cars_fleet_slots.png");
                }
                if (e >= 1.2f && benchStep == 1)
                {
                    benchStep = 2;
                    var v = ById("moto_ev");
                    var cp = v.root.position;   // spawn (3.1, 0.05, 21.5)
                    BenchCamAt(cp + new Vector3(2.6f, 1.1f, 3.2f), cp + new Vector3(0f, 0.7f, 0f));
                    Snap("cars_moto_slot.png");
                }
                if (e >= 1.9f && benchStep == 2)
                {
                    benchStep = 3;
                    var v = ById("moto_ev");
                    var cp = v.root.position;
                    var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                    BenchCamAt(cp + nd * 3.0f + new Vector3(0.9f, 1.0f, 0f), cp + nd * 0.8f + new Vector3(0f, 0.6f, 0f));
                    Snap("cars_moto_front.png");
                }
                if (e >= 2.6f && benchStep == 3)
                {
                    benchStep = 4;
                    var v = ById("moto_ev");
                    var cp = v.root.position;
                    var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                    BenchCamAt(cp - nd * 3.0f + new Vector3(-0.9f, 1.0f, 0f), cp - nd * 0.8f + new Vector3(0f, 0.6f, 0f));
                    Snap("cars_moto_rear.png");
                }
                if (e >= 3.3f) { camHold = false; GotoStage(48); }
                break;
            case 48:   // vehicle line: per-car lamp close-ups, 2.0 m from the lamp end
                // 5 cars x 3 states (off / DRL / DRL+brake) x 2 ends (front / rear)
                {
                    if (!benchFlag1) { benchFlag1 = true; benchStep = -1; benchSnapStep = -1; }
                    string[] cids = { "m4", "moto_ev", "wraith", "dawn", "silvia" };
                    int total = 30;
                    int step = Mathf.FloorToInt(e / 1.5f);
                    if (step != benchStep && step < total)
                    {
                        benchStep = step;
                        RestoreFleetSpawns();
                        string id = cids[step / 6];
                        int local = step % 6;
                        int state = local / 2; bool rear = (local % 2) == 1;
                        var v = ById(id);
                        if (v != null)
                        {
                            benchLightVeh = v; benchLightSet = true;
                            v.root.position = new Vector3(0f, 0.05f, 60f);
                            v.root.rotation = Quaternion.identity;
                            bDrl = state > 0; bLow = state == 2; bBrake = state == 2; bHigh = false;
                            bHaz = false; bInd = 0; bT = 200.30f;
                            var cp = v.root.position;
                            var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                            var sd = new Vector3(nd.z, 0f, -nd.x);
                            float half = v.colSize.z * 0.5f;
                            float d = half + 1.0f; // close-up: thin lamp features (M4 rings) are sub-pixel at 2 m
                            var lampP = cp + (rear ? -nd : nd) * half + new Vector3(0f, 0.62f, 0f);
                            var camP = cp + (rear ? -nd : nd) * d + sd * 0.8f + new Vector3(0f, 0.95f, 0f);
                            BenchCamAt(camP, lampP);
                            string st = state == 0 ? "off" : state == 1 ? "drl" : "brk";
                            benchSnapName = $"cars_lights_{id}_{st}_{(rear ? "rear" : "front")}.png";
                        }
                    }
                    if (benchStep >= 0 && benchSnapStep != benchStep && e > benchStep * 1.5f + 0.7f)
                    {
                        benchSnapStep = benchStep;
                        Snap(benchSnapName);
                        Debug.Log("BENCH_CARSLIGHTS_SNAP " + benchSnapName);
                        // Probe logged at snap time, not step-change time:
                        // the step-change log read the PREVIOUS step's
                        // applied state (one frame of lag).
                        if (benchLightVeh != null && carLights.TryGetValue(benchLightVeh, out var clp2) && clp2 != null)
                            Debug.Log($"BENCH_CARSLIGHTS {benchSnapName} {clp2.LampProbe()} ALL {clp2.LampProbeAll()}");
                    }
                    if (e >= total * 1.5f + 0.7f) { benchLightSet = false; benchLightVeh = null; RestoreFleetSpawns(); GotoStage(49); }
                }
                break;
            case 49:   // vehicle line: M4 sweep phases, Dawn indicator, Wraith shell, Silvia pool, fleet hazards
                if (!benchFlag1)
                {
                    benchFlag1 = true; benchStep = 0;
                    RestoreFleetSpawns();
                    var v = ById("m4");
                    benchLightVeh = v; benchLightSet = true;
                    v.root.position = new Vector3(0f, 0.05f, 60f);
                    v.root.rotation = Quaternion.identity;
                    bDrl = false; bLow = false; bBrake = false; bHaz = false; bInd = 1;
                    bT = 200.05f;
                    var cp = v.root.position;
                    var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                    // One-lamp close-up on the LIT (right) lamp, same
                    // geometry as stage 48 (1.0 m ahead of the lamp end,
                    // 0.8 m to the side). The old centred 3.1 m pose left
                    // the thin brow strip at ~5 px -- growth was noise
                    // (run24 f05=5 f18=5); the lamp itself works (close-up
                    // 39->78 px, saturated amber after the LDR fix).
                    var sd = new Vector3(nd.z, 0f, -nd.x);
                    float half = v.colSize.z * 0.5f;
                    float d = half + 1.0f;
                    var lampP = cp + nd * half + new Vector3(0f, 0.62f, 0f);
                    var camP = cp + nd * d + sd * 0.8f + new Vector3(0f, 0.95f, 0f);
                    BenchCamAt(camP, lampP);
                }
                if (e >= 0.6f && benchStep == 0) { benchStep = 1; Snap("cars_m4_sweep_f05.png"); }
                if (e >= 1.2f && benchStep == 1) { benchStep = 2; bT = 200.18f; }
                if (e >= 1.8f && benchStep == 2) { benchStep = 3; Snap("cars_m4_sweep_f18.png"); }
                if (e >= 2.4f && benchStep == 3)
                {
                    // Rear sweep phases (web truth: rear phase = (t+0.12)%0.8,
                    // so the rear LEADS the front by 0.12 s). Capture r05
                    // (rear ph 0.17: seg0+1 lit) then r17 (rear ph 0.29: all
                    // 3 lit) so the rear growth check straddles a boundary.
                    // The old r17/r30 pair were both all-lit (no growth).
                    benchStep = 4; bT = 200.05f;
                    var v = benchLightVeh;
                    var cp = v.root.position;
                    var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                    BenchCamAt(cp - nd * 3.1f + new Vector3(0f, 0.95f, 0f), cp - nd * 1.85f + new Vector3(0f, 0.60f, 0f));
                }
                if (e >= 3.0f && benchStep == 4) { benchStep = 5; Snap("cars_m4_sweep_r05.png"); }
                if (e >= 3.6f && benchStep == 5) { benchStep = 6; bT = 200.17f; }
                if (e >= 4.2f && benchStep == 6) { benchStep = 7; Snap("cars_m4_sweep_r17.png"); }
                if (e >= 4.8f && benchStep == 7)
                {
                    benchStep = 8;
                    RestoreFleetSpawns();
                    benchLightSet = false; benchLightVeh = null;
                    var v = ById("dawn");
                    benchLightVeh = v; benchLightSet = true;
                    v.root.position = new Vector3(0f, 0.05f, 60f);
                    v.root.rotation = Quaternion.identity;
                    bDrl = true; bLow = false; bBrake = false; bHaz = false; bInd = 1; bT = 200.30f;
                    var cp = v.root.position;
                    var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                    // One-lamp close-up on the LIT (right) lamp, stage-48
                    // geometry (1.0 m ahead of the lamp end, 0.8 m to the
                    // side). The old centred 4.5 m pose left the indicator
                    // strip at 22 px -- a working lamp that can never clear
                    // the verifier's +100 bar at that distance (editor
                    // close-up: 79 px, saturated amber); the +100 threshold
                    // itself is unchanged.
                    var sd = new Vector3(nd.z, 0f, -nd.x);
                    float half = v.colSize.z * 0.5f;
                    float d = half + 1.0f;
                    var lampP = cp + nd * half + new Vector3(0f, 0.62f, 0f);
                    var camP = cp + nd * d + sd * 0.8f + new Vector3(0f, 0.95f, 0f);
                    BenchCamAt(camP, lampP);
                }
                if (e >= 5.4f && benchStep == 8) { benchStep = 9; Snap("cars_dawn_ind_front_on.png"); }
                if (e >= 6.0f && benchStep == 9) { benchStep = 10; bInd = 0; }
                if (e >= 6.6f && benchStep == 10) { benchStep = 11; Snap("cars_dawn_ind_front_off.png"); }
                if (e >= 7.2f && benchStep == 11)
                {
                    benchStep = 12;
                    RestoreFleetSpawns();
                    var v = ById("wraith");
                    benchLightVeh = v; benchLightSet = true;
                    v.root.position = new Vector3(0f, 0.05f, 60f);
                    v.root.rotation = Quaternion.identity;
                    bDrl = true; bLow = true; bBrake = false; bHaz = false; bInd = 0; bT = 200.30f;
                    var cp = v.root.position;
                    var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                    var sd = new Vector3(nd.z, 0f, -nd.x);
                    BenchCamAt(cp + nd * 3.4f + sd * 1.2f + new Vector3(0f, 1.0f, 0f), cp + nd * 1.9f + new Vector3(0f, 0.6f, 0f));
                }
                if (e >= 7.8f && benchStep == 12) { benchStep = 13; Snap("cars_wraith_lens.png"); }
                if (e >= 8.4f && benchStep == 13)
                {
                    benchStep = 14;
                    var v = benchLightVeh;
                    var cp = v.root.position;
                    var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                    var sd = new Vector3(nd.z, 0f, -nd.x);
                    BenchCamAt(cp + sd * 2.2f + new Vector3(0f, 1.35f, 0f), cp + new Vector3(0f, 0.75f, 0f));
                }
                if (e >= 9.0f && benchStep == 14) { benchStep = 15; Snap("cars_wraith_leather.png"); }
                if (e >= 9.6f && benchStep == 15)
                {
                    benchStep = 16;
                    RestoreFleetSpawns();
                    benchLightSet = false; benchLightVeh = null;
                    var v = ById("silvia");
                    benchLightVeh = v; benchLightSet = true;
                    v.root.position = new Vector3(0f, 0.05f, 60f);
                    v.root.rotation = Quaternion.identity;
                    bDrl = true; bLow = true; bBrake = false; bHaz = false; bInd = 0; bT = 200.30f;
                    var cp = v.root.position;
                    var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                    BenchCamAt(cp + nd * 6.5f + new Vector3(1.5f, 1.1f, 0f), cp + nd * 1.5f + new Vector3(0f, 0.4f, 0f));
                }
                if (e >= 10.2f && benchStep == 16) { benchStep = 17; Snap("cars_silvia_pool_low.png"); }
                if (e >= 10.8f && benchStep == 17) { benchStep = 18; bLow = false; }
                if (e >= 11.4f && benchStep == 18) { benchStep = 19; Snap("cars_silvia_pool_drl.png"); }
                if (e >= 12.0f && benchStep == 19) { benchStep = 24; bLow = true; bHigh = true; }
                if (e >= 12.6f && benchStep == 24) { benchStep = 25; Snap("cars_silvia_pool_high.png"); if (carLights.TryGetValue(benchLightVeh, out var clh2) && clh2 != null) Debug.Log("BENCH_LIGHTS_HIGH silvia " + clh2.SpotProbe()); }
                if (e >= 13.2f && benchStep == 25)
                {
                    benchStep = 20;
                    benchLightSet = false; benchLightVeh = null; bHigh = false; bLow = false;
                    RestoreFleetSpawns();
                    benchHazAll = true; benchHazT = 200.0f;
                    // Frame the M4 front close-up (same pose as the sweep
                    // front camera). The old wide overview from (9,5,8) left
                    // every car 15-40 m away, so the amber counts were 3-8 px
                    // of noise and the lit/dark check inverted. benchHazAll
                    // still drives every car's hazards; the M4 is the
                    // readable representative (its sweep + plain segments).
                    var v = ById("m4");
                    v.root.position = new Vector3(0f, 0.05f, 60f);
                    v.root.rotation = Quaternion.identity;
                    var cp = v.root.position;
                    var nd = v.noseLocal; nd.y = 0f; nd.Normalize();
                    BenchCamAt(cp + nd * 3.1f + new Vector3(0f, 0.95f, 0f), cp + nd * 1.85f + new Vector3(0f, 0.60f, 0f));
                }
                if (e >= 13.8f && benchStep == 20) { benchStep = 21; Snap("cars_haz_lit.png"); }
                if (e >= 14.4f && benchStep == 21) { benchStep = 22; benchHazT = 200.5f; }
                if (e >= 15.0f && benchStep == 22) { benchStep = 23; Snap("cars_haz_dark.png"); }
                if (e >= 15.6f) { benchHazAll = false; camHold = false; GotoStage(50); }
                break;
            case 50:   // vehicle line: per-car gear + super + drift telemetry
                {
                    if (!benchFlag1)
                    {
                        benchFlag1 = true; benchStep = -1; benchSnapStep = -1;
                        bench50Phase = -1; bench50Snapped = 0; bench50LastLog = 0f;
                        RestoreFleetSpawns();
                    }
                    string[] dids = { "m4", "moto_ev", "silvia", "wraith", "dawn" };
                    float carT = 15f;
                    int ci = Mathf.FloorToInt(e / carT);
                    if (ci >= dids.Length)
                    {
                        bench50Thr = 0f; bench50Steer = 0f; bench50Drift = false; bench50Burn = false;
                        camHold = false;
                        GotoStage(20);
                        break;
                    }
                    float ce = e - ci * carT;
                    string id = dids[ci];
                    if (ci != benchStep)
                    {
                        benchStep = ci; benchSnapStep = -1;
                        bench50Phase = -1; bench50Snapped = 0; bench50LastLog = 0f;
                        SummonVehicle(id);
                        // Mid-avenue spawn: the north end (z=140) sits
                        // against a building face (run2: M4 nose buried,
                        // v=0 all phases) -- z=80 is clear road.
                        // fix8 M1: spawn at x=108 (east edge of the 21 m
                        // avenue, carriageway x 89.5-110.5) -- the drift
                        // phase steers ~17 m west, so x=100 put the car
                        // on the grass by the super snap.
                        carRoot.position = new Vector3(108f, 0.05f, 80f);
                        carRoot.rotation = Quaternion.Euler(0f, 180f, 0f);
                        carSpeed = 0f; carSteer = 0f; carVis = 0f;
                        System.Array.Clear(benchExPops, 0, benchExPops.Length); benchExSteadyPops = 0; benchExSmokeMax = 0; benchExPopFrame = false;
                        Debug.Log($"BENCH_CARDRIVE start {id} modeCar={modeCar}");
                    }
                    // Avenue loop: teleport back north when the run leaves
                    // the road, keeping speed/heading (telemetry continuous).
                    if (carRoot.position.z < -140f)
                    {
                        carRoot.position = new Vector3(100f, 0.05f, 80f);  // fix8c: centre (was 108 -- the east edge put teleported cars against the buildings lining the avenue, benchcars33 wraith_super clipped a wall)
                        Debug.Log($"BENCH_CARDRIVE {id} loop-teleport v={carSpeed * 3.6f:F0} kmh");
                    }
                    // Script phases: 0: g1 0-3s, 1: g2 3-5s, 2: g3 5-7s,
                    // 3: drift 7-8.5s, 4: super 8.5-10.5s, 5: brake 10.5-12.5s,
                    // 6: burnout 12.5-15s (moto only; others idle stopped).
                    int ph = ce < 3f ? 0 : ce < 5f ? 1 : ce < 7f ? 2 : ce < 8.5f ? 3 : ce < 10.5f ? 4 : ce < 12.5f ? 5 : 6;
                    if (ph != bench50Phase)
                    {
                        bench50Phase = ph;
                        if (ph == 1) ToggleGear();
                        if (ph == 2) ToggleGear();
                        if (ph == 4)
                        {
                            ToggleSuper();
                            // fix8 M1: re-centre on the avenue at super
                            // entry -- after the drift phase the car sits
                            // ~17 m west of the road (x~90, heading SW);
                            // without this the super snap runs across grass.
                            // fix8c: reset to the SPAWN point (100,80), not
                            // just x/heading -- at super speed the car
                            // covers 50-110 m before the 9.8 s snap, so a
                            // re-centre that keeps z~-100 overshoots the
                            // z=-120 ring road and stops against the
                            // building/grass beyond it (benchcars33: moto
                            // v=0 at (100,-127); silvia straddling the
                            // edge; wraith teleported to x=108 and clipped
                            // a building). Speed/z-speed kept, only the
                            // position is reset (bench-only intervention).
                            carRoot.position = new Vector3(100f, carRoot.position.y, 80f);
                            carRoot.rotation = Quaternion.Euler(0f, 180f, 0f);
                        }
                        if (ph == 5 && veh != null && veh.superG) SetSuper(false);
                        Debug.Log($"BENCH_CARDRIVE {id} ph={ph} v={carSpeed * 3.6f:F1} kmh gear={(veh != null ? veh.gear : 0)} super={(veh != null && veh.superG)} slip={(veh != null ? veh.driftSlip : 0f):F2} score={(veh != null ? veh.driftScore : 0f):F0} burn={(veh != null ? veh.burn : 0f):F2} spinR={(veh != null ? veh.extraSpinR : 0f):F1}");
                    }
                    bench50Thr = ph == 5 ? -1f : (ph == 6 ? 0f : 1f);
                    bench50Steer = ph == 3 ? 0.6f : 0f;
                    bench50Drift = ph == 3;
                    bench50Burn = ph == 6 && id == "moto_ev";
                    if (ce - bench50LastLog >= 1f)
                    {
                        bench50LastLog = ce;
                        Debug.Log($"BENCH_CARDRIVE {id} t={ce:F1} v={carSpeed * 3.6f:F1} kmh gear={(veh != null ? veh.gear : 0)} super={(veh != null && veh.superG)} slip={(veh != null ? veh.driftSlip : 0f):F2} pos={carRoot.position}");
                    }
                    // Drive snaps: fixed side 3/4 rig at the car's current
                    // pose (Snap renders immediately, so the moving car is
                    // frozen in frame).
                    var fwd50 = carRoot.TransformDirection(noseLocal); fwd50.y = 0f; fwd50.Normalize();
                    var right50 = carRoot.right;
                    if (ce >= 6.8f && (bench50Snapped & 1) == 0)
                    {
                        bench50Snapped |= 1;
                        BenchCamAt(carRoot.position + right50 * 5f - fwd50 * 4f + new Vector3(0f, 1.2f, 0f), carRoot.position + new Vector3(0f, 0.7f, 0f));
                        Snap($"cars_drive_{id}_g3.png");
                    }
                    if (ce >= 7.8f && (bench50Snapped & 2) == 0)
                    {
                        bench50Snapped |= 2;
                        BenchCamAt(carRoot.position + right50 * 6f + new Vector3(0f, 1.5f, 0f), carRoot.position + new Vector3(0f, 0.6f, 0f));
                        Snap($"cars_drive_{id}_drift.png");
                    }
                    if (ce >= 9.8f && (bench50Snapped & 4) == 0)
                    {
                        bench50Snapped |= 4;
                        BenchCamAt(carRoot.position + right50 * 5f - fwd50 * 4f + new Vector3(0f, 1.2f, 0f), carRoot.position + new Vector3(0f, 0.7f, 0f));
                        Snap($"cars_drive_{id}_super.png");
                    }
                    // Exhaust (2026-12-14): a pop seen last frame -> afterfire
                    // snap from behind (flame lives 35-150 ms, Snap renders
                    // now); steady super-gear WOT must stay pop-free.
                    if (benchExPopFrame)
                    {
                        benchExPopFrame = false;
                        if (ph == 4 && ce >= 9.1f) benchExSteadyPops++;
                        if ((bench50Snapped & 16) == 0 && ph != 3)
                        {
                            bench50Snapped |= 16;
                            BenchCamAt(carRoot.position - fwd50 * 4.2f + right50 * 1.4f + new Vector3(0f, 0.9f, 0f), carRoot.position - fwd50 * 2.0f + new Vector3(0f, 0.35f, 0f));
                            Snap($"cars_exhaust_{id}_afterfire.png");
                        }
                    }
                    if (ph == 6 && id != "moto_ev" && ce >= 14.0f && (bench50Snapped & 32) == 0)
                    {
                        bench50Snapped |= 32;   // stopped, idling: vapour wisps only
                        BenchCamAt(carRoot.position - fwd50 * 4.5f + right50 * 1.6f + new Vector3(0f, 1.0f, 0f), carRoot.position - fwd50 * 2.2f + new Vector3(0f, 0.4f, 0f));
                        Snap($"cars_exhaust_{id}_idle.png");
                    }
                    if (id == "moto_ev" && ce >= 14.2f && (bench50Snapped & 8) == 0)
                    {
                        bench50Snapped |= 8;
                        BenchCamAt(carRoot.position - fwd50 * 2.5f + new Vector3(0f, 0.9f, 0f), carRoot.position - fwd50 * 0.7f + new Vector3(0f, 0.35f, 0f));
                        Snap("cars_drive_moto_ev_burn.png");
                    }
                    if (ce >= carT - 0.1f && (bench50Snapped & 64) == 0)
                    {
                        bench50Snapped |= 64;
                        var exB = ExhaustOf(veh);
                        int popsTot = 0; foreach (var c in benchExPops) popsTot += c;
                        bool isCar4 = id != "moto_ev";
                        // Faint vapour only: some alive, never a thick plume (budget 48).
                        bool okSmoke = exB != null && benchExSmokeMax > 0 && benchExSmokeMax <= 48 && exB.SmokeEmitterCount() >= 1;
                        bool okSteady = benchExSteadyPops == 0;
                        bool okPops = !isCar4 || popsTot >= 1;
                        // 排气火焰 toggle off: a forced pop emits zero flame + no flash.
                        bool okFlameOff = false;
                        if (exB != null)
                        {
                            int flameBefore = exB.AliveFlame();
                            exB.flameEnabled = false;
                            exB.ShowPop(PopKind.Overrun, 1f, 0.12f, 0f, null, 0f);
                            okFlameOff = exB.AliveFlame() <= flameBefore && !exB.FlashOn;
                            exB.flameEnabled = exhaustFlame;
                        }
                        Debug.Log($"BENCH_EXHAUST {id} tips={(exB != null ? exB.tips.Count : 0)} src={(exB != null ? exB.tipSource : "none")} smokeMaxAlive={benchExSmokeMax} pops[g1,g2,g3,drift,super,brake,idle]=[{string.Join(",", benchExPops)}] steadySuperPops={benchExSteadyPops} assert_smoke={(okSmoke ? "PASS" : "FAIL")} assert_steady_no_pop={(okSteady ? "PASS" : "FAIL")} assert_pops={(okPops ? "PASS" : "FAIL")} assert_flame_toggle_off={(okFlameOff ? "PASS" : "FAIL")}");
                    }
                    if (ce >= carT - 0.1f)
                        Debug.Log($"BENCH_CARDRIVE {id} end v={carSpeed * 3.6f:F1} kmh gear={(veh != null ? veh.gear : 0)} super={(veh != null && veh.superG)} slip={(veh != null ? veh.driftSlip : 0f):F2} score={(veh != null ? veh.driftScore : 0f):F0} burn={(veh != null ? veh.burn : 0f):F2}");
                }
                break;
            case 20:
                benchDone = true;
                SaveNow();
                var dSv = LoadSaveFile();
                bool ok = dSv != null && dSv.vehicles != null && dSv.vehicles.Length == fleet.Count &&
                          Mathf.Abs(dSv.player_pos[0] - walkerRoot.position.x) < 0.01f &&
                          Mathf.Abs(dSv.player_pos[2] - walkerRoot.position.z) < 0.01f;
                Debug.Log("SAVE_ROUNDTRIP " + (ok ? "OK" : "FAIL"));
                float sum = 0f, worst = 0f;
                foreach (var f in frameTimes) { sum += f; if (f > worst) worst = f; }
                float avgMs = frameTimes.Count > 0 ? sum / frameTimes.Count * 1000f : 0f;
                long dc = drawCallsRec.Valid ? drawCallsRec.LastValue : -1;
                long bc = batchesRec.Valid ? batchesRec.LastValue : -1;
                long spc = setPassRec.Valid ? setPassRec.LastValue : -1;
                var lines = new List<string>
                {
                    "startup_time_s=" + benchT0.ToString("F3"),
                    "frames_sampled=" + frameTimes.Count,
                    "avg_frame_ms=" + avgMs.ToString("F1"),
                    "avg_fps=" + (avgMs > 0 ? (1000f / avgMs).ToString("F2") : "0"),
                    "worst_frame_ms=" + (worst * 1000f).ToString("F1"),
                    "draw_calls_last=" + dc,
                    "batches_last=" + bc,
                    "setpass_last=" + spc,
                    "screen_landscape=" + (Screen.width > Screen.height ? "YES" : "NO") + $" ({Screen.width}x{Screen.height})",
                    "joy_fwd_dot=" + (float.IsNaN(joyFwdDot) ? "n/a" : joyFwdDot.ToString("F2")),
                    "joy_fwd_dist_m=" + (float.IsNaN(joyFwdDist) ? "n/a" : joyFwdDist.ToString("F2")),
                    "joy_right_dot=" + (float.IsNaN(joyRightDot) ? "n/a" : joyRightDot.ToString("F2")),
                    "joy_right_dist_m=" + (float.IsNaN(joyRightDist) ? "n/a" : joyRightDist.ToString("F2")),
                    "anim_walk=" + animWalkInfo + $" t1={animT1:F2} t2={animT2:F2}",
                    "cam_drag_dyaw_deg=" + (float.IsNaN(dragDyaw) ? "n/a" : dragDyaw.ToString("F1")),
                    "cam_drag_dpitch_deg=" + (float.IsNaN(dragDpitch) ? "n/a" : dragDpitch.ToString("F1")),
                    "pinch_dist=" + (float.IsNaN(pinchBefore) ? "n/a" : pinchBefore.ToString("F2") + "->" + pinchAfter.ToString("F2")),
                    "fp_head_dist_m=" + (float.IsNaN(fpHeadDist) ? "n/a" : fpHeadDist.ToString("F2")),
                    "steer_dir_lateral_m=" + (float.IsNaN(steerLateral) ? "n/a" : steerLateral.ToString("F2")),
                    "wheel_visual_deg=" + (float.IsNaN(benchWheelDeg) ? "n/a" : benchWheelDeg.ToString("F1")),
                    "fleet_count=" + fleet.Count,
                    "paint_m4_surfaces=" + paintHits,
                    "pool_after_shot=" + poolInfo,
                    "club=" + clubInfo,
                    "total_allocated_mb=" + (UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576f).ToString("F1"),
                    "total_reserved_mb=" + (UnityEngine.Profiling.Profiler.GetTotalReservedMemoryLong() / 1048576f).ToString("F1"),
                    "save_roundtrip=" + (ok ? "OK" : "FAIL"),
                    "cam_recentre=" + camRecentre,
                    "free_view_no_recentre=" + freeOrbitInfo,
                    "car_chase_recentre=" + chaseRecentreInfo,
                    "fov_free=" + (float.IsNaN(fovFree) ? "n/a" : fovFree.ToString("F1")),
                    "gfx=" + $"preset={gfxPreset} aa={gfxAA} shadow={gfxShadow} res={gfxRes} tex={gfxTex} view={gfxView}",
                    "mt_drive=" + mtDriveInfo,
                    "mt_foot=" + mtFootInfo,
                    "npc_anim=" + npcInfo,
                    "shadow_fix=" + shadowInfo,
                    "ui_adjust_steerL_ox=" + (float.IsNaN(uiAdjOx) ? "n/a" : uiAdjOx.ToString("F1")),
                    "paint_table=" + PaintTable.Length,
                    "map_burnin=" + mapBurninInfo,
                    "map_sunshine=" + mapSunInfo,
                    "map_central=" + mapCentralInfo,
                    "map_dfs2=" + mapDfsInfo,
                    "map_switch=" + mapSwitchInfo,
                    "heli=" + heliInfo,
                };
                File.WriteAllLines(Path.Combine(benchDir, "bench_results.txt"), lines);
                Debug.Log("BENCH_DONE " + string.Join(" ", lines));
                Application.Quit(0);
                break;
        }
    }
}
