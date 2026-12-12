using System.Collections.Generic;
using UnityEngine;

// LiquidGlassUI -- IMGUI drawing front-end for the true-glass shader.
//
// The v6 design tokens (REVIEW_AND_REDESIGN.md §4/§8) name five glass layers
// by their baked tint alpha (.72 bar / .80 primary / .68 thin / .86 pod /
// .90 panel, cards .70). Those numbers were computed for a BAKED tint that
// HAS to carry the whole glass look by itself. With real refraction + blur
// the tint only has to wash the blurred backdrop, so the shader alphas below
// are the v6 layer values halved (frost does the rest of the whitening) --
// the LAYER ORDER is preserved (pod > panel > primary > bar > card > thin)
// and the background visibly bends and blurs through the glass instead of
// sitting under an opaque white disc. If the shader/material is ever missing
// (stripped build, unsupported GPU) the caller falls back to the v6 baked
// textures, so the UI never goes invisible.
//
// Springs: an analytic damped-spring port of the liquid-glass kit's
// stepSpring (engine.ts, MIT -- same source as the shader algorithm).
//   * press: omega 25, zeta 0.85 -- fast, a touch of life, no visible bounce.
//   * release is the same spring returning to 0 (critically damped would be
//     zeta 1; 0.85 keeps one faint overshoot, still restrained).
//   * needle/digit: zeta 1, critically damped -- an instrument must not bounce.
// VaneAILab's rule as the task states it: spring-damped deformation, no hard
// cuts, restraint, no standing glow, one focus at a time (the router already
// gives each pointer exactly one claim, so at most one element is pressed;
// hover is the single mouse pointer).
public static class LiquidGlassUI
{
    public enum Layer { Bar, Disc, Thin, Pod, Panel, Card, Accent }

    public struct Spring { public float x, v; }

    // Analytic damped spring (kit's stepSpring, ported verbatim in shape).
    // Returns true while still moving.
    public static bool StepSpring(ref Spring s, float target, float omega, float zeta, float dt)
    {
        float d = s.x - target;
        if (zeta > 0.9995f)
        {
            float b = s.v + omega * d;
            float e = Mathf.Exp(-omega * dt);
            s.x = target + (d + b * dt) * e;
            s.v = (s.v - omega * b * dt) * e;
        }
        else
        {
            float wd = omega * Mathf.Sqrt(1f - zeta * zeta);
            float b = (s.v + zeta * omega * d) / wd;
            float e = Mathf.Exp(-zeta * omega * dt);
            float cos = Mathf.Cos(wd * dt), sin = Mathf.Sin(wd * dt);
            float x = (d * cos + b * sin) * e;
            s.x = target + x;
            s.v = e * wd * (b * cos - d * sin) - zeta * omega * x;
        }
        float scale = Mathf.Max(1f, Mathf.Abs(target));
        bool settled = Mathf.Abs(s.x - target) < 5e-4f * scale && Mathf.Abs(s.v) < 0.005f * scale;
        if (settled) { s.x = target; s.v = 0f; }
        return !settled;
    }

    static Material mat;
    static bool matTried;
    static Texture2D whiteTex;

    // Global glass FROST amount (user ruling 2026-12-10: not solid
    // white -- adjustable so the scene behind can stay readable).
    // 0 = near-clear, 1 = full frost, 0.55 = balanced default. This is
    // the shader-side quantity; the settings slider displays the
    // opposite (玻璃透明度: higher = more transparent) and GameMain
    // inverts it (GlassAlpha = 1 - displayed transparency, default
    // display 0.45) before mirroring it here. DrawGlass pushes it to
    // the shader's _GlassAlpha on every element, so all glass layers
    // (top bars, HUD discs, speed pod, panels) respond together.
    public static float GlassAlpha = 0.55f;

    // One spring per element id, kept here so GameMain only calls Val().
    static readonly Dictionary<string, Spring> springs = new Dictionary<string, Spring>();

    public static Material Mat()
    {
        if (!matTried)
        {
            matTried = true;
            mat = Resources.Load<Material>("LiquidGlass");
            if (mat == null)
            {
                var sh = Shader.Find("Custom/LiquidGlassUI");
                if (sh != null) mat = new Material(sh);
                if (mat == null) Debug.LogWarning("LIQUIDGLASS material+shader missing -- falling back to baked glass");
            }
            if (whiteTex == null)
            {
                whiteTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
                whiteTex.SetPixel(0, 0, Color.white);
                whiteTex.Apply();
            }
        }
        return mat;
    }

    public static bool Available { get { return Mat() != null; } }

    // Advance (or create) a spring toward target; call once per Update.
    public static float SpringVal(string id, float target, float omega, float zeta, float dt)
    {
        if (!springs.TryGetValue(id, out var s)) s = new Spring { x = target, v = 0f };
        StepSpring(ref s, target, omega, zeta, dt);
        springs[id] = s;
        return s.x;
    }

    // Current value without stepping (drawing reads what Update advanced).
    public static float SpringGet(string id)
    {
        return springs.TryGetValue(id, out var s) ? s.x : 0f;
    }

    // One-shot press flash for tap controls (the spring decays back to 0 in
    // Update): the choice light of an open surface (kit's GLOW.select).
    public static void FlashPress(string id)
    {
        springs[id + ":p"] = new Spring { x = 1f, v = 0f };
    }

    public static float PressVal(string id, bool pressed, float dt)
    {
        return SpringVal(id + ":p", pressed ? 1f : 0f, 25f, 0.85f, dt);
    }

    public static float HoverVal(string id, bool hovered, float dt)
    {
        return SpringVal(id + ":h", hovered ? 1f : 0f, 18f, 1f, dt);
    }

    static void LayerParams(Layer layer, out float tintAlpha, out float frost, out float blurC, out float blurE,
                            out float refract, out float rim, out float shadowA, out float haloA, out float inkRim,
                            out bool accent)
    {
        // v6 layer alphas halved for the real-blur path (see header); the
        // panel keeps the strongest wash (densest text surface, critic H6).
        // 2026-12-10 glass fix (user: looked like a projected copy of the
        // scene): blur radius roughly doubled and refraction roughly
        // halved, so the backdrop reads as frosted glass, not a displaced
        // duplicate image. Tint/frost are additionally scaled by the
        // user's _GlassAlpha in the shader.
        switch (layer)
        {
            case Layer.Pod:    tintAlpha = 0.43f; frost = 0.30f; blurC = 5f; blurE = 18f; refract = 3.5f; rim = 0.55f; shadowA = 0.22f; haloA = 0.20f; inkRim = 0f;    accent = false; break;
            case Layer.Panel:  tintAlpha = 0.45f; frost = 0.34f; blurC = 7f; blurE = 22f; refract = 2.5f; rim = 0.55f; shadowA = 0.28f; haloA = 0.20f; inkRim = 0f;    accent = false; break;
            case Layer.Disc:   tintAlpha = 0.30f; frost = 0.28f; blurC = 5f; blurE = 16f; refract = 3f; rim = 0.55f; shadowA = 0.20f; haloA = 0.20f; inkRim = 0f;    accent = false; break;  // fix8 L6: 0.40 -> 0.30, discs read whiter than the settings panel; transparency only, no colour change
            case Layer.Bar:    tintAlpha = 0.36f; frost = 0.26f; blurC = 5f; blurE = 16f; refract = 2.5f; rim = 0.55f; shadowA = 0.22f; haloA = 0.20f; inkRim = 0f;    accent = false; break;
            case Layer.Card:   tintAlpha = 0.35f; frost = 0.26f; blurC = 5f; blurE = 16f; refract = 2.5f; rim = 0.55f; shadowA = 0.06f; haloA = 0.20f; inkRim = 0f;    accent = false; break;
            case Layer.Thin:   tintAlpha = 0.34f; frost = 0.24f; blurC = 5f; blurE = 16f; refract = 3f; rim = 0.55f; shadowA = 0.26f; haloA = 0.20f; inkRim = 0.14f; accent = false; break;
            default:           // Accent (throttle): opaque #0071E3 fill, no backdrop
                tintAlpha = 1.00f; frost = 0.00f; blurC = 0f; blurE = 0f; refract = 0f; rim = 0.55f; shadowA = 0.20f; haloA = 0.30f; inkRim = 0f;    accent = true; break;
        }
    }

    static readonly Color TintLight = new Color32(0xF7, 0xF9, 0xFC, 255);
    static readonly Color AccentCol = new Color32(0x00, 0x71, 0xE3, 255);

    // Draw one glass element. `body` is the element rect (GUI px); the shader
    // quad is body + pad on every side so the shadow/halo has room. `radius`
    // is the corner radius in px (a disc passes radius = min(w,h)/2). Press
    // shrinks the body to 97% about its centre (v6 token) before drawing.
    // Must be called from OnGUI; the draw itself only runs on Repaint
    // (Graphics.DrawTexture has no event filter of its own).
    public static void DrawGlass(Rect body, float radius, Layer layer, float press, float hover, float alphaMul)
    {
        var m = Mat();
        if (m == null || Event.current == null || Event.current.type != EventType.Repaint) return;
        if (press > 0.001f)
        {
            float k = 1f - 0.06f * press;   // P1: 94% scale on press (was 97%, too subtle on phone)
            body = new Rect(body.center.x - body.width * k * 0.5f, body.center.y - body.height * k * 0.5f,
                            body.width * k, body.height * k);
        }
        LayerParams(layer, out float tintAlpha, out float frost, out float blurC, out float blurE,
                    out float refract, out float rim, out float shadowA, out float haloA, out float inkRim,
                    out bool accent);
        float pad = 16f;
        m.SetColor("_Tint", accent ? AccentCol : TintLight);
        m.SetFloat("_TintAlpha", tintAlpha);
        m.SetFloat("_Frost", frost);
        m.SetColor("_FrostColor", TintLight);
        m.SetFloat("_BlurC", blurC);
        m.SetFloat("_BlurE", blurE);
        m.SetFloat("_Refract", refract);
        m.SetFloat("_Mag", accent ? 0f : 0.02f);   // was 0.06: magnification fed the "projected copy" read
        m.SetFloat("_Disp", 0.20f);                // was 0.35
        m.SetFloat("_GlassAlpha", Mathf.Clamp01(GlassAlpha));
        m.SetFloat("_Bevel", 10f);
        m.SetFloat("_Radius", radius);
        m.SetFloat("_Rim", rim);
        m.SetFloat("_RimWidth", 1.1f);
        m.SetFloat("_Inner", 0.10f);
        m.SetFloat("_TopRefl", 0.06f);
        m.SetFloat("_Gloss", 0.05f);
        m.SetFloat("_ShadowA", shadowA);
        m.SetFloat("_HaloA", haloA);
        m.SetFloat("_InkRim", inkRim);
        m.SetFloat("_Press", Mathf.Clamp01(press));
        m.SetFloat("_Hover", Mathf.Clamp01(hover));
        m.SetFloat("_Accent", accent ? 1f : 0f);
        m.SetFloat("_AlphaMul", Mathf.Clamp01(alphaMul));
        m.SetVector("_Rect", new Vector4(body.x, body.y, body.width, body.height));
        m.SetFloat("_Pad", pad);
        Graphics.DrawTexture(new Rect(body.x - pad, body.y - pad, body.width + pad * 2f, body.height + pad * 2f),
                             whiteTex, m);
    }

    public static void DrawDisc(Rect r, Layer layer, float press, float hover, float alphaMul)
    {
        DrawGlass(r, Mathf.Min(r.width, r.height) * 0.5f, layer, press, hover, alphaMul);
    }

    public static void DrawBar(Rect r, Layer layer, float press, float hover, float alphaMul)
    {
        DrawGlass(r, r.height * 0.5f, layer, press, hover, alphaMul);
    }

    public static void DrawPanel(Rect r, Layer layer, float press, float hover, float alphaMul)
    {
        DrawGlass(r, 28f, layer, press, hover, alphaMul);
    }
}
