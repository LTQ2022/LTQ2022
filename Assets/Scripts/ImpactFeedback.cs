using UnityEngine;

// Impact layer (collision-feel round, 2026-12-14). Replaces the
// 2026-12-11 "retain factor" model (Scrape x0.88 / Mid x0.55 /
// Heavy x0.30 / very heavy x0.15 + 0.35 s throttle cut), which
// multiplied the whole scalar speed on any hit: a 30 deg glance at
// 80 km/h graded Heavy and kept 30 % of its speed, i.e. the car
// "stopped dead" against walls it only brushed (user feedback
// 2026-12-14, Android APK).
//
// Now an impulse model on the horizontal velocity vector:
//   n  = contact normal (obstacle -> car), r = contact - car CoM
//   vn = approach speed along -n (relative to the other body)
//   jn = (1+e) vn / (1/m + (r x n)^2/I + 1/m_other_eff) (+ breakaway
//        shear impulse, capped at the rigid-wall impulse)
//   jt = min(mu jn, vt / k_t)            (Coulomb friction, scrape)
//   J  = n jn - t jt;  dv = J/m;  domega = (r x J)_y / I
// Only the normal component is removed/reflected (restitution e
// 0.25 at walking pace -> 0.10 at speed); the tangential component
// loses mu*jn only, so a glancing hit slides along the wall. An
// off-centre hit yaws the car (r x J). Head-on into a wall ends in
// a short bounce-back; static-obstacle velocity changes are spread
// over a crash pulse of 0.03-0.12 s (CarMotion) instead of a
// one-frame snap. Car-car and car-prop hits exchange momentum by
// mass (other effective mass at the contact point, incl. rotation),
// so a cone barely slows the car and a parked car is shoved away.
//
// Feedback is graded by the CAR's |dv| (what an occupant feels),
// not by vn: None < 0.6 m/s <= Scrape < 3 <= Mid < 8 <= Heavy.
// Camera impulse / body nod are modest; the only input lock left
// is a 0.15 s throttle cut on |dv| > 12 m/s. No phone vibration
// (removed at the user's request; do not add it back). Sustained
// wall contact produces tiny dv each substep (the normal velocity
// is already gone), so it never re-fires Mid/Heavy feedback.
public class ImpactFeedback
{
    public enum Tier { None = 0, Scrape = 1, Mid = 2, Heavy = 3 }

    // ---- contact solver (pure; exercised by the -intbench impact_A*
    // probes and an offline planar sim) ----
    public struct ContactIn
    {
        public Vector3 carVel;          // horizontal world velocity, m/s
        public float carMass;           // kg
        public float carInertia;        // yaw inertia, kg m^2
        public Vector3 carCom;          // world (y ignored)
        public Vector3 normal;          // obstacle -> car
        public Vector3 point;           // contact point
        public float otherInvMass;      // 1/m_eff of the other body at the contact (0 = static)
        public Vector3 otherVel;        // other body velocity at the contact point
        public float restitution, friction;
        public float shearImpulse;      // breakaway coupling impulse absorbed, N s
    }

    public struct ContactOut
    {
        public Vector3 impulse;         // on the car, N s (other gets -impulse)
        public Vector3 dvCar;           // car velocity change, m/s
        public float dOmega;            // car yaw-rate change, rad/s (Unity +y = nose right)
        public float vn;                // approach speed, m/s
        public float vt;                // tangential (sliding) speed, m/s
        public float jRigid;            // impulse a rigid wall would have needed
        public float shearUsed;         // part of jn absorbed by a breakaway coupling
        public bool separating;
    }

    public static float Cross2(Vector3 r, Vector3 j) { return r.z * j.x - r.x * j.z; }

    public static ContactOut Resolve(ContactIn c)
    {
        var o = new ContactOut();
        Vector3 n = c.normal; n.y = 0f;
        Vector3 vRel = c.carVel - c.otherVel; vRel.y = 0f;
        if (n.sqrMagnitude < 1e-6f) n = vRel.sqrMagnitude > 1e-6f ? -vRel : Vector3.forward;
        n.Normalize();
        float vn = -Vector3.Dot(vRel, n);
        o.vn = Mathf.Max(0f, vn);
        if (vn <= 1e-3f) { o.separating = true; return o; }
        float invM = 1f / Mathf.Max(1f, c.carMass);
        float invI = c.carInertia > 0f ? 1f / c.carInertia : 0f;
        Vector3 r = c.point - c.carCom; r.y = 0f;
        float rn = Cross2(r, n);
        float kRigid = invM + rn * rn * invI;
        float kN = kRigid + Mathf.Max(0f, c.otherInvMass);
        float e = Mathf.Clamp01(c.restitution);
        o.jRigid = (1f + e) * vn / kRigid;
        float jnDyn = Mathf.Min((1f + e) * vn / kN, o.jRigid);
        float jn = Mathf.Min(jnDyn + Mathf.Max(0f, c.shearImpulse), o.jRigid);
        o.shearUsed = jn - jnDyn;
        Vector3 vtv = vRel + n * vn;
        float vt = vtv.magnitude;
        o.vt = vt;
        float jt = 0f;
        Vector3 t = Vector3.zero;
        if (vt > 1e-3f)
        {
            t = vtv / vt;
            float rt = Cross2(r, t);
            float kT = invM + rt * rt * invI + Mathf.Max(0f, c.otherInvMass);
            jt = Mathf.Min(Mathf.Max(0f, c.friction) * jn, vt / kT);
        }
        o.impulse = n * jn - t * jt;
        o.dvCar = o.impulse * invM;
        o.dOmega = Cross2(r, o.impulse) * invI;
        return o;
    }

    // Contact patch centre for a flat car face pressed on a flat
    // surface. A box sweep reports ONE point of a face-to-face contact
    // (often a corner), which would give a square hit a fake yaw kick.
    // When the struck car face is within ~10 deg of the surface, the
    // point moves along that face to the middle of the overlap with
    // the other body (otherExtent: min/max of the other body along the
    // face axis, relative to carCentre; null = a wall wider than the
    // car). Oblique hits keep the real corner point.
    public static Vector3 PatchPoint(Vector3 hitPoint, Vector3 n, Vector3 fwd, Vector3 right, Vector3 carCentre,
                                     float halfLen, float halfWid, System.Func<Vector3, Vector2> otherExtent)
    {
        n.y = 0f;
        if (n.sqrMagnitude < 1e-6f) return hitPoint;
        n.Normalize();
        float df = Vector3.Dot(-n, fwd), dr = Vector3.Dot(-n, right);
        Vector3 tAx; float half, align;
        if (Mathf.Abs(df) >= Mathf.Abs(dr)) { tAx = right; half = halfWid; align = Mathf.Abs(df); }
        else { tAx = fwd; half = halfLen; align = Mathf.Abs(dr); }
        float w = Mathf.Clamp01((align - 0.985f) / 0.012f);   // 1 within ~9 deg, 0 beyond 10 deg
        if (w <= 0f) return hitPoint;
        float lo = -half, hi = half;
        if (otherExtent != null)
        {
            var ext = otherExtent(tAx);
            lo = Mathf.Max(lo, ext.x); hi = Mathf.Min(hi, ext.y);
            if (hi < lo) return hitPoint;
        }
        float off = Vector3.Dot(hitPoint - carCentre, tAx);
        return hitPoint + tAx * ((0.5f * (lo + hi) - off) * w);
    }

    // Car vs rigid wall/building/barrier: energy loss grows with speed
    // (crumple); no bounce at a creeping press so a pinned car does
    // not buzz against the wall.
    public static float WallRestitution(float vn)
    {
        if (vn < 0.5f) return 0f;
        return Mathf.Lerp(0.25f, 0.10f, Mathf.Clamp01((vn - 2f) / 14f));
    }
    public const float WallFriction = 0.35f;     // painted steel on concrete, scraping
    public const float CarCarRestitution = 0.10f;
    public const float CarCarFriction = 0.30f;

    // Collision masses (kg). The drive model keeps its route-2 power
    // calibration mass (215 kg, CalFor) untouched; these are only the
    // real curb masses used for momentum exchange.
    public static float VehicleMassKg(string id)
    {
        switch (id)
        {
            case "m4": return 1600f;        // BMW M4 (user range 1400-1600)
            case "silvia": return 1250f;    // S13 / 180SX
            case "wraith": return 2400f;    // Rolls-Royce Wraith
            case "dawn": return 2500f;      // Rolls-Royce Dawn
            case "moto_ev": return 320f;    // X5 e-moto 250 kg + rider
            default: return 1500f;
        }
    }
    public static float YawInertia(float mass, float length, float width)
    {
        return mass * (length * length + width * width) / 12f;
    }

    // ---- knockable props ----
    // GuardRail / Fence / TrafficLight added 2026-12-14 (真机反馈:
    // barriers were static walls). Appended so existing ints keep meaning.
    public enum PropKind { Cone, Bin, Bollard, Bench, SignPole, Lamp, LampSmall, GuardRail, Fence, TrafficLight }
    public struct PropSpec
    {
        public float mass;          // kg
        public float height;        // m (pivot = base centre on the ground)
        public float comFrac;       // CoM height / height
        public float radius;        // horizontal half size, m
        public float length;        // horizontal long size (bench), m
        public float breakVn;       // approach speed that shears/tips it, m/s
        public float shear;         // breakaway impulse absorbed, N s
        public float restitution, friction, bounciness;
    }
    public static PropSpec Spec(PropKind k)
    {
        switch (k)
        {
            case PropKind.Cone:      return new PropSpec { mass = 3f,   height = 0.6f,  comFrac = 0.30f, radius = 0.19f, length = 0.4f, breakVn = 0.2f,  shear = 0f,   restitution = 0.30f, friction = 0.40f, bounciness = 0.30f };
            case PropKind.Bin:       return new PropSpec { mass = 15f,  height = 0.92f, comFrac = 0.40f, radius = 0.32f, length = 0.64f, breakVn = 0.8f, shear = 0f,   restitution = 0.20f, friction = 0.40f, bounciness = 0.20f };
            case PropKind.Bollard:   return new PropSpec { mass = 50f,  height = 0.76f, comFrac = 0.50f, radius = 0.09f, length = 0.18f, breakVn = 4.0f, shear = 600f, restitution = 0.15f, friction = 0.40f, bounciness = 0.15f };
            case PropKind.Bench:     return new PropSpec { mass = 60f,  height = 1.0f,  comFrac = 0.45f, radius = 0.35f, length = 2.2f, breakVn = 2.5f,  shear = 300f, restitution = 0.15f, friction = 0.45f, bounciness = 0.10f };
            case PropKind.SignPole:  return new PropSpec { mass = 40f,  height = 3.0f,  comFrac = 0.55f, radius = 0.06f, length = 0.12f, breakVn = 4.0f, shear = 400f, restitution = 0.10f, friction = 0.40f, bounciness = 0.12f };
            // W-beam guardrail section (~2.7 m of 3 mm beam ~12 kg/m + a
            // share of the C-post): the builder sets the real per-segment
            // mass (35-55 kg). Bolts/post shear at ~18 km/h approach; the
            // coupling absorbs 500 N s (~0.3 m/s off a 1.6 t car).
            case PropKind.GuardRail: return new PropSpec { mass = 45f, height = 0.76f, comFrac = 0.70f, radius = 0.10f, length = 2.7f, breakVn = 5.0f, shear = 500f, restitution = 0.15f, friction = 0.45f, bounciness = 0.10f };
            // Steel railing / mesh fence panel 2.5-3 m (20-40 kg, builder
            // sets it): base clips/welds let go at ~15 km/h, 250 N s.
            case PropKind.Fence:     return new PropSpec { mass = 30f,  height = 1.1f,  comFrac = 0.50f, radius = 0.05f, length = 2.5f, breakVn = 4.2f, shear = 250f, restitution = 0.15f, friction = 0.45f, bounciness = 0.12f };
            // Signal mast with cantilever arm + heads (builder sets 250-
            // 400 kg from its real size). Anchor bolts / base weld fail at
            // ~40 km/h (11.1 m/s); below it is a rigid post. The base
            // fracture + mast bending absorb ~4000 N s, so a 50 km/h M4
            // leaves at ~36-38 km/h (a breakaway lamp only costs a few).
            case PropKind.TrafficLight: return new PropSpec { mass = 300f, height = 6.5f, comFrac = 0.55f, radius = 0.12f, length = 0.24f, breakVn = 11.1f, shear = 4000f, restitution = 0.10f, friction = 0.40f, bounciness = 0.08f };
            case PropKind.LampSmall: return new PropSpec { mass = 90f,  height = 6.3f,  comFrac = 0.40f, radius = 0.15f, length = 0.3f, breakVn = 5.56f, shear = 600f, restitution = 0.10f, friction = 0.40f, bounciness = 0.12f };
            default:                 return new PropSpec { mass = 170f, height = 10f,   comFrac = 0.40f, radius = 0.12f, length = 0.24f, breakVn = 5.56f, shear = 900f, restitution = 0.10f, friction = 0.40f, bounciness = 0.12f };
        }
    }
    // Principal inertia about the CoM in the prop frame, treating the
    // prop as a solid box length (local X) x height (Y) x 2*radius (Z)
    // with its CoM moved to comFrac (parallel axis). 2026-12-14: the X
    // and Z tip terms were swapped (X got the length term), which only
    // mattered for long props (bench) -- now that fences/guardrails are
    // long boxes it matters: tipping about X spins in the Y-Z plane
    // (height and depth), about Z in the X-Y plane (length and height).
    public static Vector3 PropInertia(PropSpec s, float heightOverride = -1f)
    {
        float h = heightOverride > 0f ? heightOverride : s.height;
        float w = s.radius * 2f, l = Mathf.Max(w, s.length);
        float dc = (s.comFrac - 0.5f) * h;
        float ix = s.mass * (h * h + w * w) / 12f + s.mass * dc * dc;
        float iz = s.mass * (h * h + l * l) / 12f + s.mass * dc * dc;
        float iy = s.mass * (w * w + l * l) / 12f;
        return new Vector3(ix, iy, iz);
    }
    // 1/m_eff of a free prop at a contact point, along the horizontal
    // normal n: 1/m + (rho x n) . I^-1 (rho x n), rho = contact - CoM.
    // Inertia is taken axis-aligned in the prop frame (yaw yawDeg).
    public static float PropInvMassAt(PropSpec s, Vector3 inertia, Vector3 pivot, float yawDeg,
                                      Vector3 contact, Vector3 n, float heightOverride = -1f)
    {
        float h = heightOverride > 0f ? heightOverride : s.height;
        Vector3 com = pivot + Vector3.up * (h * s.comFrac);
        Vector3 rho = contact - com;
        Vector3 ax = Vector3.Cross(rho, n);   // angular impulse direction per unit J
        var q = Quaternion.Euler(0f, -yawDeg, 0f);
        Vector3 la = q * ax;                   // into prop-local frame
        float inv = 1f / s.mass;
        inv += la.x * la.x / Mathf.Max(1e-4f, inertia.x)
             + la.y * la.y / Mathf.Max(1e-4f, inertia.y)
             + la.z * la.z / Mathf.Max(1e-4f, inertia.z);
        return inv;
    }

    // Crash pulse spread for static obstacles: 0.03-0.12 s grows with
    // dv (real 56 km/h barrier pulse ~0.1 s); small dv applies at once.
    public static float PulseSeconds(float dvMag)
    {
        if (dvMag < 3f) return 0f;
        return Mathf.Clamp(0.03f + 0.006f * dvMag, 0.03f, 0.12f);
    }

    // ---- feedback tuning ----
    const float DvScrape = 0.6f;      // below: silent contact
    const float DvMid = 3f;
    const float DvHeavy = 8f;
    const float DvThrottleCut = 12f;
    const float CooldownSec = 0.35f;
    const float ScrapeSoundCooldownSec = 0.4f;
    const float CamImpulseMid = 0.035f;   // m, along -normal
    const float CamImpulseHeavy = 0.07f;  // m
    const float CamTau = 0.08f;
    const float PitchMidDeg = 1.0f;
    const float PitchHeavyDeg = 2.0f;
    const float RollHeavyDeg = 1.5f;
    const float BodyTau = 0.10f;
    const float FovKickHeavyDeg = -1.5f;
    const float FovTau = 0.12f;
    const float ThrottleCutHeavy = 0.15f;

    public struct Result
    {
        public Tier tier;
        public float dv;           // |car dv|, m/s
        public float vn;
        public bool fired;         // new impact event (feedback played)
        public float pulseSec;     // crash-pulse length GameMain spreads dv over (static only)
    }

    // ---- live state, read by GameMain hooks ----
    Vector3 camOffset = Vector3.zero;
    float pitchDeg = 0f, rollDeg = 0f, fovKickDeg = 0f;
    float throttleCut = 0f;
    float cooldown = 0f, scrapeSoundCd = 0f;
    Tier lastTier = Tier.None;
    float lastDv = 0f, lastVn = 0f;

    public Vector3 CamOffset { get { return camOffset; } }
    public float PitchDeg { get { return pitchDeg; } }
    public float RollDeg { get { return rollDeg; } }
    public float FovKickDeg { get { return fovKickDeg; } }
    public float ThrottleCutRemaining { get { return throttleCut; } }

    // ---- bench probes ----
    public int ThumpCount { get; private set; }
    public int ScrapeCount { get; private set; }
    public int HeavyCount { get; private set; }
    public int PropHits { get; private set; }
    public Tier LastTier { get { return lastTier; } }
    public float LastVn { get { return lastVn; } }
    public float LastDv { get; private set; }
    public float PeakCamOffset { get; private set; }

    public void Reset()
    {
        camOffset = Vector3.zero;
        pitchDeg = 0f; rollDeg = 0f; fovKickDeg = 0f;
        throttleCut = 0f; cooldown = 0f; scrapeSoundCd = 0f;
        lastTier = Tier.None; lastDv = 0f; lastVn = 0f;
    }

    public void ResetCounters()
    {
        ThumpCount = 0; ScrapeCount = 0; HeavyCount = 0; PropHits = 0;
        PeakCamOffset = 0f; LastDv = 0f;
    }

    // Feedback for a resolved contact. co comes from Resolve; n is the
    // contact normal (obstacle -> car). propGain > 0 marks a knocked
    // prop (its own clunk, scaled by the impulse) instead of a car thud.
    public Result OnContact(ContactOut co, Vector3 fwd, Vector3 right, Vector3 n,
                            Vector3 hitPoint, Vector3 carPos, bool staticHit, float propGain,
                            Transform audioParent, bool soundOn)
    {
        var res = new Result { tier = Tier.None, vn = co.vn, fired = false, pulseSec = 0f };
        if (co.separating) return res;
        float dv = co.dvCar.magnitude;
        res.dv = dv;
        res.pulseSec = staticHit ? PulseSeconds(dv) : 0f;
        Tier tier = dv < DvScrape ? Tier.None : dv < DvMid ? Tier.Scrape : dv < DvHeavy ? Tier.Mid : Tier.Heavy;
        res.tier = tier;

        // continuous scrape noise while sliding along a surface
        if (co.vt > 2f && co.vn < 3f && scrapeSoundCd <= 0f && propGain <= 0f)
        {
            scrapeSoundCd = ScrapeSoundCooldownSec;
            ScrapeCount++;
            PlayClip(audioParent, soundOn, ClipKind.Scrape, Mathf.Lerp(0.05f, 0.14f, Mathf.Clamp01(co.vt / 20f)));
        }
        if (propGain > 0f)
        {
            PropHits++;
            PlayClip(audioParent, soundOn, ClipKind.Thump, Mathf.Clamp(propGain, 0.08f, 0.5f));
            if (propGain > 0.3f) PlayClip(audioParent, soundOn, ClipKind.Burst, propGain * 0.4f);
        }
        if (tier == Tier.None) { LastDv = dv; return res; }

        bool escalated = tier > lastTier && dv > lastDv * 1.2f;
        if (cooldown > 0f && !escalated) { LastDv = dv; return res; }

        res.fired = true;
        cooldown = CooldownSec;
        lastTier = tier; lastDv = dv; lastVn = co.vn; LastDv = dv;
        Vector3 nh = n; nh.y = 0f;
        if (nh.sqrMagnitude < 1e-4f) nh = -fwd;
        nh.Normalize();
        // body nod: deceleration along the nose dips it (+X Euler)
        float along = -Vector3.Dot(co.dvCar, fwd) / Mathf.Max(dv, 1e-3f);
        if (tier == Tier.Mid)
        {
            camOffset = -nh * CamImpulseMid + Vector3.down * (CamImpulseMid * 0.3f);
            pitchDeg = PitchMidDeg * along;
            ThumpCount++;
            if (propGain <= 0f)
                PlayClip(audioParent, soundOn, ClipKind.Thump,
                         Mathf.Lerp(0.20f, 0.45f, Mathf.Clamp01((dv - DvMid) / (DvHeavy - DvMid))));
        }
        else if (tier == Tier.Heavy)
        {
            camOffset = -nh * CamImpulseHeavy + Vector3.down * (CamImpulseHeavy * 0.3f);
            pitchDeg = PitchHeavyDeg * along;
            // roll away from the struck side (see DriveCar dynRoll sign note)
            float lat = Vector3.Dot(hitPoint - carPos, right);
            rollDeg = RollHeavyDeg * Mathf.Clamp(lat / 0.9f, -1f, 1f);
            fovKickDeg = FovKickHeavyDeg;
            if (dv > DvThrottleCut) throttleCut = Mathf.Max(throttleCut, ThrottleCutHeavy);
            ThumpCount++;
            HeavyCount++;
            if (propGain <= 0f)
            {
                PlayClip(audioParent, soundOn, ClipKind.Thump, 0.60f);
                PlayClip(audioParent, soundOn, ClipKind.Burst, 0.35f);
            }
            // (collision phone vibration removed at the user's request)
        }
        PeakCamOffset = Mathf.Max(PeakCamOffset, camOffset.magnitude);
        Debug.Log("IMPACT tier=" + tier + " dv=" + dv.ToString("F2") + " vn=" + co.vn.ToString("F2")
                  + " vt=" + co.vt.ToString("F2") + " dOmega=" + co.dOmega.ToString("F2")
                  + " pulse=" + res.pulseSec.ToString("F3") + " static=" + staticHit
                  + " thumps=" + ThumpCount + " scrapes=" + ScrapeCount);
        return res;
    }

    // Once per frame (not per DriveCar substep), before UpdateCamera.
    public void Tick(float dt)
    {
        if (dt <= 0f) return;
        camOffset *= Mathf.Exp(-dt / CamTau);
        if (camOffset.sqrMagnitude < 1e-6f) camOffset = Vector3.zero;
        float bk = Mathf.Exp(-dt / BodyTau);
        pitchDeg *= bk; rollDeg *= bk;
        fovKickDeg *= Mathf.Exp(-dt / FovTau);
        if (Mathf.Abs(fovKickDeg) < 0.01f) fovKickDeg = 0f;
        throttleCut = Mathf.Max(0f, throttleCut - dt);
        cooldown = Mathf.Max(0f, cooldown - dt);
        scrapeSoundCd = Mathf.Max(0f, scrapeSoundCd - dt);
        if (cooldown <= 0f) { lastTier = Tier.None; lastDv = 0f; }
    }

    // ---- synthesised impact audio (zero assets, same approach as
    // GameMain.MakeUiClip / wind loop; web thump() recipe verbatim:
    // sine 110 -> 50 Hz, 0.15 s decay) ----
    enum ClipKind { Thump, Scrape, Burst }
    AudioSource src;
    AudioClip thumpClip, scrapeClip, burstClip;

    void PlayClip(Transform parent, bool soundOn, ClipKind kind, float gain)
    {
        if (!soundOn || parent == null) return;
        EnsureAudio(parent);
        if (src == null) return;
        AudioClip clip = kind == ClipKind.Thump ? thumpClip
                       : kind == ClipKind.Scrape ? scrapeClip : burstClip;
        if (clip != null) src.PlayOneShot(clip, gain);
    }

    void EnsureAudio(Transform parent)
    {
        if (src != null) return;
        thumpClip = MakeThumpClip();
        scrapeClip = MakeNoiseClip("impact_scrape", 0.12f, 0.55f, true);
        burstClip = MakeNoiseClip("impact_burst", 0.25f, 0.16f, false);
        var go = new GameObject("ImpactAudio");
        go.transform.SetParent(parent, false);
        src = go.AddComponent<AudioSource>();
        src.playOnAwake = false;
        src.volume = 1f;
    }

    // Web thump(): osc sine freq 110 -> 50 Hz exp ramp over 0.15 s,
    // gain envelope exp decay. Baked at unit peak; per-event gain is
    // applied via PlayOneShot volume (web gain 0.35 mid-range).
    static AudioClip MakeThumpClip()
    {
        int rate = 22050;
        int n = Mathf.RoundToInt(rate * 0.15f);
        var clip = AudioClip.Create("impact_thump", n, 1, rate, false);
        var data = new float[n];
        float ph = 0f;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)rate;
            float f = 110f * Mathf.Pow(50f / 110f, t / 0.15f);
            ph += f / rate * Mathf.PI * 2f;
            float env = Mathf.Exp(-t * 26f) * Mathf.Min(1f, i / 30f);
            data[i] = Mathf.Sin(ph) * env;
        }
        clip.SetData(data, 0);
        return clip;
    }

    // Filtered noise. Scrape = high-passed (difference) hiss;
    // burst = low-passed (one-pole) crash body, scaled-down version
    // of the web moto crash noise (0.6 s there, 0.25 s here).
    // lpK is the one-pole coefficient for the burst; scrape uses a
    // light low-pass after the difference to tame aliasing harshness.
    static AudioClip MakeNoiseClip(string name, float dur, float lpK, bool highPass)
    {
        int rate = 22050;
        int n = Mathf.Max(64, Mathf.RoundToInt(rate * dur));
        var clip = AudioClip.Create(name, n, 1, rate, false);
        var data = new float[n];
        var rng = new System.Random(20261211);
        float lp = 0f, prev = 0f, peak = 0.001f;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)rate;
            float white = (float)(rng.NextDouble() * 2.0 - 1.0);
            float s;
            if (highPass)
            {
                s = white - prev; prev = white;
                lp += (s - lp) * 0.55f; s = lp;
            }
            else
            {
                lp += (white - lp) * lpK; s = lp;
            }
            float env = Mathf.Exp(-t * (highPass ? 22f : 14f))
                        * Mathf.Min(1f, i / 40f);
            data[i] = s * env;
            peak = Mathf.Max(peak, Mathf.Abs(data[i]));
        }
        for (int i = 0; i < n; i++) data[i] /= peak;
        clip.SetData(data, 0);
        return clip;
    }
}

// Collision-only motion state that the scalar drive model lacks
// (collision-feel round). The drive model keeps carSpeed along the
// travel heading (grip); what an impact adds on top lives here:
//   slide  - horizontal world velocity perpendicular to the heading
//            (after a glancing hit the car keeps sliding sideways);
//            tyres kill it at mu_lat*g = 7.8 m/s^2 (Coulomb).
//   spin   - extra yaw rate from an off-centre impulse, decaying
//            exp(-t/0.35 s) plus 1.5 rad/s^2 (tyre yaw resistance).
//   pulse  - remaining velocity change of a static-obstacle crash
//            pulse, applied linearly over pulseLeft seconds.
// Spin yaw rotates the body WITHOUT rotating the world velocity
// (Rebase), so a car spun by a hit keeps travelling where it was
// going until the tyres pull the slide out.
public class CarMotion
{
    public Vector3 slide = Vector3.zero;
    public float spin = 0f;
    public Vector3 pulseDV = Vector3.zero;
    public float pulseLeft = 0f;
    public const float SlideDecel = 7.8f;     // 0.8 g lateral tyre friction
    public const float SpinTau = 0.35f;
    public const float SpinDecel = 1.5f;

    public bool PulseActive { get { return pulseLeft > 0f; } }
    public bool Moving { get { return slide.sqrMagnitude > 1e-4f || Mathf.Abs(spin) > 1e-3f || pulseLeft > 0f; } }

    public void Reset() { slide = Vector3.zero; spin = 0f; pulseDV = Vector3.zero; pulseLeft = 0f; }

    // World velocity -> (signed speed along moveDir, perpendicular slide).
    public static void Split(Vector3 vw, Vector3 moveDir, out float speed, out Vector3 slideOut)
    {
        vw.y = 0f;
        speed = Vector3.Dot(vw, moveDir);
        slideOut = vw - moveDir * speed;
        slideOut.y = 0f;
    }

    public Vector3 World(float speed, Vector3 moveDir) { return moveDir * speed + slide; }

    // Add a velocity change now (dynamic contacts) or as a pulse.
    public void AddDv(ref float speed, Vector3 moveDir, Vector3 dv, float pulseSec)
    {
        if (pulseSec > 0f) { pulseDV += dv; pulseLeft = Mathf.Max(pulseLeft, pulseSec); return; }
        Split(World(speed, moveDir) + dv, moveDir, out speed, out slide);
    }

    // Body heading moved from oldDir to newDir by spin only: keep the
    // world velocity, re-split it on the new heading.
    public void Rebase(ref float speed, Vector3 oldDir, Vector3 newDir)
    {
        Split(World(speed, oldDir), newDir, out speed, out slide);
    }

    // Per substep: pulse slice, then slide and spin decay.
    public void Step(ref float speed, Vector3 moveDir, float dt)
    {
        if (pulseLeft > 0f)
        {
            float f = Mathf.Min(1f, dt / pulseLeft);
            var d = pulseDV * f;
            pulseDV -= d;
            pulseLeft = f >= 1f ? 0f : pulseLeft - dt;
            if (pulseLeft <= 0f) pulseDV = Vector3.zero;
            Split(World(speed, moveDir) + d, moveDir, out speed, out slide);
        }
        float s = slide.magnitude;
        if (s > 0f)
        {
            float ns = Mathf.Max(0f, s - SlideDecel * dt);
            slide = ns < 0.01f ? Vector3.zero : slide * (ns / s);
        }
        if (spin != 0f)
        {
            float a = Mathf.Abs(spin);
            float na = Mathf.Max(0f, a * Mathf.Exp(-dt / SpinTau) - SpinDecel * dt);
            spin = na < 0.005f ? 0f : Mathf.Sign(spin) * na;
        }
    }
}
