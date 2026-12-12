using UnityEngine;

// Impact feedback layer (defect round, 2026-12-11): graded collision
// response + feedback, porting the web version's feel (play.html:
// car wall hit v *= 0.55 + thump() 110->50 Hz, 0.5 s bonk cooldown,
// moto scrape heading-to-tangent align 0.20) onto the Unity scalar
// speed model. Detection (BoxCast sweep / corner sweep / depenetrate,
// the zero-clipping layer) is NOT touched here: GameMain only hands
// this class the hit normal/point it already computed, and applies
// the returned retain factor to carSpeed. No velocity vector is
// introduced; sliding feel comes from retain + heading align.
//
// Grading quantity is the normal speed
//   vn = |v| * max(0, dot(moveDir, -normal))
// (head-on vn = |v|, wall scrape vn ~ 0):
//   scrape  vn < 3        retain x0.88, scrape noise, heading align
//   mid     3 <= vn < 10  retain x0.55 (web verbatim), thump,
//                         camera impulse 0.06 m, body nod 1.5 deg,
//                         throttle cut 0.20 s
//   heavy   vn >= 10      retain x0.30 (vn > 20: x0.15), thump +
//                         noise burst, camera impulse 0.14 m,
//                         FOV kick -3 deg, body nod 3 deg + roll
//                         by hit side, throttle cut 0.35 s, vibrate
// Source: defect_round_research_lights.md section 3.3.
//
// Retain is an EVENT factor: it applies once per impact. While the
// car stays in sustained contact (blocked again inside the 0.5 s
// cooldown at the same/lower tier) only a contact drag applies,
//   retain = exp(-(0.5 + 17.5 * cos^2) * dt),  cos = vn / |v|
// so a head-on press collapses to creep speed (web: v *= 0.55 every
// frame while colliding) but a shallow scrape keeps sliding instead
// of being multiplied by 0.88 every substep. A harder hit inside
// the cooldown (higher tier and vn > 1.2x the last) re-fires as a
// new event. Feedback (sound / camera / body / vibrate / throttle
// cut) only fires on events, never on sustained contact.
public class ImpactFeedback
{
    public enum Tier { None = 0, Scrape = 1, Mid = 2, Heavy = 3 }

    public struct Result
    {
        public float retain;       // multiply carSpeed by this
        public Tier tier;
        public float vn;           // normal speed, m/s
        public bool fired;         // true = new impact event (feedback played)
        public float yawAlignRad;  // heading-to-tangent align; GameMain must
                                   // route it through CornerSweepFrac, never
                                   // rotate the root directly (zero clipping)
    }

    // ---- tuning (research section 3.3; thresholds to re-verify after
    // the P6 per-vehicle calibration lands, section 3.4) ----
    const float VnMid = 3f;          // scrape/mid boundary, m/s
    const float VnHeavy = 10f;       // mid/heavy boundary, m/s
    const float VnVeryHeavy = 20f;   // extra retain step
    const float RetainScrape = 0.88f;
    const float RetainMid = 0.55f;   // web carTick verbatim
    const float RetainHeavy = 0.30f;
    const float RetainVeryHeavy = 0.15f;
    const float CooldownSec = 0.5f;  // web bonk cooldown verbatim
    const float ScrapeSoundCooldownSec = 0.4f;
    const float CamImpulseMid = 0.06f;    // m, along -normal
    const float CamImpulseHeavy = 0.14f;  // m
    const float CamTau = 0.08f;           // exp decay, research 3.3
    const float PitchMidDeg = 1.5f;
    const float PitchHeavyDeg = 3.0f;
    const float RollHeavyDeg = 2.0f;
    const float BodyTau = 0.10f;          // ~0.3 s settle
    const float FovKickHeavyDeg = -3.0f;
    const float FovTau = 0.12f;
    const float ThrottleCutMid = 0.20f;
    const float ThrottleCutHeavy = 0.35f;
    const float AlignKScrape = 0.20f;     // web moto verbatim
    const float AlignKMid = 0.10f;
    const float AlignCapRad = 0.105f;     // ~6 deg per event

    // ---- live state, read by GameMain hooks ----
    Vector3 camOffset = Vector3.zero;
    float pitchDeg = 0f, rollDeg = 0f, fovKickDeg = 0f;
    float throttleCut = 0f;
    float cooldown = 0f, scrapeSoundCd = 0f;
    Tier lastTier = Tier.None;
    float lastVn = 0f;

    public Vector3 CamOffset { get { return camOffset; } }
    public float PitchDeg { get { return pitchDeg; } }
    public float RollDeg { get { return rollDeg; } }
    public float FovKickDeg { get { return fovKickDeg; } }
    public float ThrottleCutRemaining { get { return throttleCut; } }

    // ---- bench probes ----
    public int ThumpCount { get; private set; }
    public int ScrapeCount { get; private set; }
    public int HeavyCount { get; private set; }
    public Tier LastTier { get { return lastTier; } }
    public float LastVn { get { return lastVn; } }
    public float LastRetain { get; private set; }
    public float PeakCamOffset { get; private set; }
    // Clear live state (vehicle switch / respawn); counters kept.
    public void Reset()
    {
        camOffset = Vector3.zero;
        pitchDeg = 0f; rollDeg = 0f; fovKickDeg = 0f;
        throttleCut = 0f; cooldown = 0f; scrapeSoundCd = 0f;
        lastTier = Tier.None; lastVn = 0f;
    }

    public void ResetCounters()
    {
        ThumpCount = 0; ScrapeCount = 0; HeavyCount = 0;
        PeakCamOffset = 0f; LastRetain = 1f;
    }

    // Called from DriveCar when the sweep reports blocked
    // (allow < travel). speed is the signed scalar carSpeed,
    // moveDir = fwd * sign(speed) (unit, horizontal), normal/point
    // from CarBlockedDist (normal may be -moveDir fallback when only
    // the corner sweep blocked). dt is the DriveCar substep dt.
    // audioParent/soundOn mirror GameMain's UI/engine audio gating.
    public Result OnImpact(float speed, Vector3 moveDir, Vector3 fwd,
                           Vector3 right, Vector3 normal, Vector3 hitPoint,
                           Vector3 carPos, float dt,
                           Transform audioParent, bool soundOn)
    {
        var res = new Result { retain = 1f, tier = Tier.None, vn = 0f,
                               fired = false, yawAlignRad = 0f };
        float spd = Mathf.Abs(speed);
        if (spd < 0.05f) return res;

        Vector3 n = normal; n.y = 0f;
        if (n.sqrMagnitude < 1e-4f) n = -moveDir;   // degenerate normal
        n.Normalize();
        float cos = Mathf.Clamp01(Vector3.Dot(moveDir, -n));
        float vn = spd * cos;
        res.vn = vn;
        Tier tier = vn < VnMid ? Tier.Scrape
                  : vn < VnHeavy ? Tier.Mid : Tier.Heavy;
        res.tier = tier;

        bool escalated = tier > lastTier && vn > lastVn * 1.2f;
        bool isEvent = cooldown <= 0f || escalated;

        if (!isEvent)
        {
            // Sustained contact: friction-like drag only, no feedback.
            // Head-on (cos~1) decays at 18/s toward creep; a shallow
            // scrape (cos~0.17) at ~1/s, so sliding along a wall
            // keeps most of its speed. Throttle cut (set by the
            // event) stops the player re-accelerating into the wall.
            res.retain = Mathf.Exp(-(0.5f + 17.5f * cos * cos) * dt);
            LastRetain = res.retain;
            return res;
        }

        // ---- new impact event ----
        res.fired = true;
        cooldown = CooldownSec;
        lastTier = tier;
        lastVn = vn;
        float dirSign = speed >= 0f ? 1f : -1f;

        if (tier == Tier.Scrape)
        {
            res.retain = RetainScrape;
            if (vn > 0.8f && scrapeSoundCd <= 0f)
            {
                scrapeSoundCd = ScrapeSoundCooldownSec;
                ScrapeCount++;
                PlayClip(audioParent, soundOn, ClipKind.Scrape, 0.08f);
            }
        }
        else if (tier == Tier.Mid)
        {
            res.retain = RetainMid;
            throttleCut = Mathf.Max(throttleCut, ThrottleCutMid);
            camOffset = -n * CamImpulseMid + Vector3.down * (CamImpulseMid * 0.3f);
            pitchDeg = PitchMidDeg * dirSign;
            ThumpCount++;
            float gain = Mathf.Lerp(0.20f, 0.45f,
                                    Mathf.Clamp01((vn - VnMid) / (VnHeavy - VnMid)));
            PlayClip(audioParent, soundOn, ClipKind.Thump, gain);
        }
        else
        {
            res.retain = vn > VnVeryHeavy ? RetainVeryHeavy : RetainHeavy;
            throttleCut = Mathf.Max(throttleCut, ThrottleCutHeavy);
            camOffset = -n * CamImpulseHeavy + Vector3.down * (CamImpulseHeavy * 0.3f);
            pitchDeg = PitchHeavyDeg * dirSign;
            // Roll away from the struck side: hit on the right
            // (lat > 0) tips the top left = +EulerZ in this rig
            // (see DriveCar dynRoll sign note).
            float lat = Vector3.Dot(hitPoint - carPos, right);
            rollDeg = RollHeavyDeg * Mathf.Clamp(lat / 0.9f, -1f, 1f);
            fovKickDeg = FovKickHeavyDeg;
            ThumpCount++;
            HeavyCount++;
            PlayClip(audioParent, soundOn, ClipKind.Thump, 0.60f);
            PlayClip(audioParent, soundOn, ClipKind.Burst, 0.35f);
#if UNITY_ANDROID && !UNITY_EDITOR
            // Handheld.Vibrate has no duration control; heavy only,
            // so a mid hit does not buzz like a crash. Cooldown
            // above already rate-limits it to one per event.
            Handheld.Vibrate();
#endif
        }
        PeakCamOffset = Mathf.Max(PeakCamOffset, camOffset.magnitude);

        // Heading align toward the wall tangent so the car slides
        // off instead of staying pinned (web moto 0.20). Forward
        // impacts only; reversing into a wall must not swing the
        // nose. Returned to GameMain to be added to the next
        // substep's yawStep BEFORE CornerSweepFrac, so the corner
        // sweep still guarantees zero clipping.
        if (speed > 0f && tier != Tier.Heavy)
        {
            Vector3 tangent = moveDir - n * Vector3.Dot(moveDir, n);
            if (tangent.sqrMagnitude > 1e-4f)
            {
                tangent.Normalize();
                float ang = Mathf.Atan2(Vector3.Cross(fwd, tangent).y,
                                        Vector3.Dot(fwd, tangent));
                float k = tier == Tier.Scrape ? AlignKScrape : AlignKMid;
                res.yawAlignRad = Mathf.Clamp(ang * k, -AlignCapRad, AlignCapRad);
            }
        }

        LastRetain = res.retain;
        Debug.Log("IMPACT tier=" + tier + " vn=" + vn.ToString("F2")
                  + " speed=" + speed.ToString("F2")
                  + " retain=" + res.retain.ToString("F2")
                  + " cos=" + cos.ToString("F2")
                  + " alignDeg=" + (res.yawAlignRad * Mathf.Rad2Deg).ToString("F2")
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
        if (cooldown <= 0f) { lastTier = Tier.None; lastVn = 0f; }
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
