using System;

// =====================================================================
// Virtual engine + exhaust "backfire" (afterfire) logic. Pure C#, no
// UnityEngine reference, so it runs offline (dotnet) for tests.
//
// The drive model (GameMain.DriveCar, web port) has no engine: its 1/2/3
// "挡" are speed bands and super gear is a fantasy mode. This class
// derives a believable engine state from road speed + pedals using each
// car's REAL gearbox (ratios / final drive / redline, approximations of
// the production cars), and an automatic shift schedule:
//   M4 (G82, S58 + ZF 8HP)       idle 750  redline 7200
//   Silvia (S15 SR20DET, 6MT)     idle 800  redline 7500
//   Wraith / Dawn (N74 V12, 8HP)  idle 600  redline 5900
//   X5 moto: CVT-like, no shifts  idle 1600 redline 9000
//
// Afterfire rules (user brief, refs: HP Academy -- upshift ignition cut
// 40-60 ms; ScienceABC / CarThrottle / iad.la -- overrun over-fuelling):
//   * steady throttle (any speed, incl. 300+ km/h super gear): NO pops;
//     only a faint ember glow in the tip after sustained high load
//   * pops only on transitions:
//       - overrun: sudden lift at high rpm -> 0.5-1.5 s window of a few
//         intermittent pops, then the ECU fuel cut stops them
//       - upshift under load: one 40-60 ms flame per ignition cut
//       - heavy braking downshift (blipped): a pop when rpm lands high
//   * below ~3500 rpm: no pops; probability and flame size grow with
//     rpm and with the load just before the event
// Every four-wheeler uses the same rules (no per-car damping); the moto
// gets the user's "occasional" factor.
// =====================================================================
public enum PopKind { None, Overrun, Upshift, Downshift }

public struct EngineSpec
{
    public float idle, redline, finalDrive, wheelR, shiftCut;
    public float[] ratios;      // null = CVT
    public float popFactor;     // probability multiplier (1 = four-wheelers)

    public static EngineSpec For(string id, float wheelR)
    {
        float r = wheelR > 0.15f ? wheelR : 0.34f;
        switch (id)
        {
            case "m4":
                return new EngineSpec { idle = 750f, redline = 7200f, finalDrive = 3.154f, wheelR = r, shiftCut = 0.050f, popFactor = 1f,
                    ratios = new[] { 5.000f, 3.200f, 2.143f, 1.720f, 1.314f, 1.000f, 0.822f, 0.640f } };
            case "silvia":
                return new EngineSpec { idle = 800f, redline = 7500f, finalDrive = 4.083f, wheelR = r, shiftCut = 0.055f, popFactor = 1f,
                    ratios = new[] { 3.321f, 1.902f, 1.308f, 1.000f, 0.759f, 0.646f } };
            case "wraith":
            case "dawn":
                return new EngineSpec { idle = 600f, redline = 5900f, finalDrive = 2.810f, wheelR = r, shiftCut = 0.045f, popFactor = 1f,
                    ratios = new[] { 4.714f, 3.143f, 2.106f, 1.667f, 1.285f, 1.000f, 0.839f, 0.667f } };
            default: // moto: CVT scooter-style engine model, occasional pops
                return new EngineSpec { idle = 1600f, redline = 9000f, finalDrive = 1f, wheelR = r, shiftCut = 0.045f, popFactor = 0.40f, ratios = null };
        }
    }
}

public class EngineSim
{
    public const float PopMinRpm = 3500f;

    public EngineSpec spec;
    public float rpm, load, loadSlow;   // load: smoothed pedal 0..1 (0.12 s), loadSlow: 0.5 s memory
    public int gear = 1;                 // 1..n (CVT: 1)
    public float shiftT = -1f;           // >=0 while an upshift ignition cut / rpm drop runs
    public float overrunT = -1f, overrunLen, overrunPeak;
    public float nextPopT;
    public float heat;                   // sustained-load ember glow 0..1
    public float wotTime;                // seconds of continuous high load
    public int pops, overrunWindows;     // counters (bench/tests)
    public bool upshiftedThisTick, downshiftedThisTick;
    float sinceShift = 10f;              // a real shift takes ~0.3 s: no gear hunting / pop bursts
    float prevThr;
    float rpmTarget;
    readonly Random rng;

    public EngineSim(EngineSpec s, int seed)
    {
        spec = s; rpm = s.idle; rpmTarget = s.idle; rng = new Random(seed);
    }

    float R01() { return (float)rng.NextDouble(); }
    static float Clamp01(float x) { return x < 0f ? 0f : x > 1f ? 1f : x; }
    static float Lerp(float a, float b, float t) { return a + (b - a) * Clamp01(t); }

    float WheelRpm(float speed, int g)
    {
        float wheel = Math.Abs(speed) / (2f * (float)Math.PI * spec.wheelR) * 60f;
        return wheel * spec.ratios[g - 1] * spec.finalDrive;
    }

    // rpmFactor 0 at 3500 rpm .. 1 at redline
    public float RpmFactor { get { return Clamp01((rpm - PopMinRpm) / Math.Max(1f, spec.redline - PopMinRpm)); } }

    /// <summary>
    /// Advance dt. speed m/s (signed), thr/brk 0..1, superG = fantasy gear.
    /// Returns the pop that fired this tick (None most ticks); intensity 0..1
    /// and flame duration (s) through the out params.
    /// </summary>
    public PopKind Tick(float dt, float speed, float thr, float brk, bool superG, out float intensity, out float flameDur)
    {
        intensity = 0f; flameDur = 0f;
        upshiftedThisTick = downshiftedThisTick = false;
        if (dt <= 0f) return PopKind.None;
        load += (thr - load) * Math.Min(1f, dt / 0.12f);
        loadSlow += (thr - loadSlow) * Math.Min(1f, dt / 0.5f);
        float vAbs = Math.Abs(speed);
        PopKind fired = PopKind.None;

        // ---- rpm from road speed through the gearbox ----
        if (spec.ratios == null)
        {
            // CVT: engine sits on a throttle-dependent band, speed lifts it
            float band = Lerp(spec.idle, spec.redline * 0.88f, 0.25f * thr + vAbs / 32f);
            rpmTarget = thr > 0.02f ? Math.Max(band, spec.idle + thr * 3500f) : Lerp(spec.idle, spec.redline * 0.7f, vAbs / 40f);
        }
        else
        {
            int n = spec.ratios.Length;
            if (superG) gear = n;
            float wr = WheelRpm(speed, gear);
            // shift schedule (automatic): upshift point rises with load
            float upRpm = Lerp(spec.idle + 1700f, spec.redline * 0.95f, (float)Math.Pow(Clamp01(load), 1.3));
            sinceShift += dt;
            if (!superG && shiftT < 0f && gear < n && sinceShift > 0.35f)
            {
                bool wantUp = thr > 0.05f ? wr > upRpm : wr > spec.redline * 0.98f;
                if (wantUp)
                {
                    gear++; upshiftedThisTick = true; sinceShift = 0f;
                    shiftT = 0f;
                    if (thr > 0.6f && rpm > PopMinRpm && R01() < Math.Min(1f, (0.5f + 0.5f * RpmFactor) * spec.popFactor))
                    {
                        // ignition cut: 40-60 ms, one flame + bang
                        fired = PopKind.Upshift;
                        intensity = Clamp01(0.45f + 0.55f * RpmFactor * load) * Lerp(0.8f, 1f, R01());
                        flameDur = spec.shiftCut * Lerp(0.85f, 1.15f, R01());
                    }
                }
            }
            if (!superG && shiftT < 0f && gear > 1 && sinceShift > 0.25f)
            {
                float downRpm = brk > 0.3f ? Math.Max(spec.idle + 1300f, spec.redline * 0.38f)
                              : thr > 0.85f ? spec.redline * 0.55f    // kickdown
                              : spec.idle + 900f;
                float after = WheelRpm(speed, gear - 1);
                if (wr < downRpm && after < spec.redline * 0.90f)
                {
                    gear--; downshiftedThisTick = true; sinceShift = 0f;
                    // rev-matched (blipped) downshift lands at 'after'
                    rpm = Math.Max(rpm, after);
                    if (brk > 0.4f && after > PopMinRpm && fired == PopKind.None
                        && R01() < Math.Min(1f, (0.3f + 0.5f * Clamp01((after - PopMinRpm) / (spec.redline - PopMinRpm))) * spec.popFactor))
                    {
                        fired = PopKind.Downshift;
                        intensity = Clamp01(0.35f + 0.5f * Clamp01((after - PopMinRpm) / (spec.redline - PopMinRpm)));
                        flameDur = Lerp(0.07f, 0.12f, R01());
                    }
                }
            }
            if (superG) gear = n;
            wr = WheelRpm(speed, gear);
            // clutch / converter slip at low speed: launch rpm rises with throttle
            float slipFloor = gear == 1 ? spec.idle + thr * (spec.redline * 0.40f - spec.idle) * Clamp01(1f - vAbs / 9f) : spec.idle;
            rpmTarget = Math.Max(Math.Max(wr, spec.idle), slipFloor);
        }
        // never past the limiter (steady WOT stays steady: no limiter pops)
        rpmTarget = Math.Min(rpmTarget, spec.redline * 0.985f);
        if (shiftT >= 0f)
        {
            shiftT += dt;
            if (shiftT > 0.18f) shiftT = -1f;
        }
        float rate = shiftT >= 0f ? 14f : 9f;
        rpm += (rpmTarget - rpm) * Math.Min(1f, dt * rate);

        // ---- overrun (lift-off) window ----
        bool lift = prevThr > 0.45f && thr < 0.08f;
        if (lift && rpm > PopMinRpm && loadSlow > 0.35f)
        {
            overrunT = 0f;
            overrunPeak = RpmFactor * Clamp01(loadSlow);
            overrunLen = Lerp(0.5f, 1.5f, overrunPeak * Lerp(0.7f, 1.2f, R01()));
            nextPopT = Lerp(0.04f, 0.12f, R01());
            overrunWindows++;
        }
        if (overrunT >= 0f)
        {
            overrunT += dt;
            if (thr > 0.15f || overrunT > overrunLen || rpm < PopMinRpm) overrunT = -1f;   // back on throttle / ECU fuel cut / rpm fell
            else if (overrunT >= nextPopT && fired == PopKind.None)
            {
                float p = (0.25f + 0.6f * RpmFactor * overrunPeak) * spec.popFactor;
                if (R01() < p)
                {
                    float fade = 1f - 0.6f * (overrunT / Math.Max(0.1f, overrunLen));   // later pops weaker
                    fired = PopKind.Overrun;
                    intensity = Clamp01((0.35f + 0.65f * RpmFactor * overrunPeak) * fade * Lerp(0.7f, 1f, R01()));
                    flameDur = Lerp(0.06f, 0.15f, intensity);
                }
                nextPopT = overrunT + Lerp(0.07f, 0.26f, R01());
            }
        }

        // ---- sustained full load: ember glow only, never flames ----
        if (load > 0.85f && rpm > spec.redline * 0.75f) wotTime += dt; else wotTime = 0f;
        float heatTgt = wotTime > 1.5f ? Clamp01((wotTime - 1.5f) / 2f) * 0.6f : 0f;
        heat += (heatTgt - heat) * Math.Min(1f, dt * (heatTgt > heat ? 0.8f : 1.5f));

        if (fired != PopKind.None)
        {
            pops++;
            // airflow: at speed the tongue is stretched back and shorter-lived
            float v01 = Clamp01(vAbs / 60f);
            flameDur *= Lerp(1f, 0.6f, v01);
            flameDur = Math.Max(0.035f, Math.Min(0.15f, flameDur));
        }
        prevThr = thr;
        return fired;
    }
}
