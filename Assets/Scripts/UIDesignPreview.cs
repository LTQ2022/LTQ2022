using UnityEngine;

// Apple-HIG redesign PREVIEW v6 (2026-12-09, sixth draft).
// The user called v5 (bench_uidesign5) "average -- feels quite far off,
// can't say why". Diagnosis accepted by the main session: PLASTIC FEEL,
// three causes -- (1) the baked-texture fake glass, (2) template
// uniformity (every control from the same mould, nothing memorable),
// (3) static frames carry no motion feel. v6 answers (2) inside the
// draft and keeps (1)/(3) honestly labelled as build-phase items
// (true refraction / backdrop blur / spring motion):
//   * LAYOUT = the web version's truth (the user's annotated layout):
//     bottom row left/right/brake/throttle; drift, 1st gear and super
//     gear stacked in the zone above the throttle; the dashboard is
//     centred with km/h ABOVE the speed number; the minimap hangs
//     below the settings bar with a small gap; "exit car" sits LEFT of
//     the magnifier, text-only, no glyph (standing user rule).
//   * SIGNATURE PIECE: the speed pod is widened into an instrument --
//     a baked arc dial with tick marks and a needle (borrowed from the
//     web dashboard's arc), a 64 px numeral, and the THICKEST glass in
//     the frame (alpha .86) so it stands one layer above the rest.
//   * MATERIAL LAYERING: primary controls (steering/brake) alpha .80
//     full glass; secondary controls (drift/gears/minimap/tools)
//     alpha .68 thin glass; the four main discs are ALL diameter 92 --
//     v5's 104-vs-88 size double-encoding is gone, primacy is carried
//     by the accent fill alone.
//   * RHYTHM: strict 8 pt grid (outer margin 16, gaps 8/16/24, bottom
//     24); the left cluster is sparse (one disc pair), the right
//     cluster dense (2-wide stack) -- not spread evenly.
// v5's discipline is kept whole: light true glass (tint #F7F9FC,
// highlight edge, inner glow), text contrast >= 4.5:1 on the opaque-
// token computation, >= 44 pt targets, one accent one meaning, and
// the press/hover glow state page (now with a fourth row proving the
// thin-glass gear piece answers a press too). Full audit + tokens +
// critic log: bench_uidesign6/REVIEW_AND_REDESIGN.md
// Draws a design mock over the live game for approval frames only:
// page 0 = driving HUD, page 1 = settings, page 2 = glow state sheet.
// Not wired into gameplay; GameMain calls Draw() only under -uidesign.
//
// GLASS RECIPE (baked into the textures below; the shipping build is to
// use a true backdrop blur -- the approval frame approximates the frost
// with tint + fine grain + sheen + edge, see the review doc):
//   HUD glass   tint #F7F9FC, alpha .72 (bars) / .80 (primary discs)
//               / .68 (secondary thin discs) / .86 (speed pod, the
//               thickest layer), 1 px edge rgba(255,255,255,.85),
//               inner top glow, diagonal gloss, frost grain +-0.014,
//               soft shadow rgba(13,13,26,.22).
//   panel glass tint #F6F8FB alpha .82; cards rgba(255,255,255,.88)
//               ride on it (content inside the sheet stays near-opaque
//               so row text cannot drift with the scene).
//   ink on glass #1C1C1E; secondary #3C3C43. Contrast is carried by
//               the TINT + ink weight, never by going opaque.
//   accent      #0071E3, ONE meaning = primary-action fill (throttle,
//               Close). White bold on it = 4.70:1. The pressed accent
//               does NOT lighten its fill (a +3% lighten measures
//               4.33:1 and would break the floor) -- press feedback on
//               the accent is edge + gloss + halo only.
//   glow state  edge alpha .85 -> .95, inner glow x1.8, gloss band
//               alpha .05 -> .20, glass alpha +.05, a soft white halo
//               replaces the drop shadow, disc drawn at 97% scale.
//               Numbers in the review doc's glow token table.
public static class UIDesignPreview
{
    public static int page = 0;   // 0 = HUD, 1 = settings, 2 = glow states

    static readonly Color Ink = new Color32(0x1C, 0x1C, 0x1E, 255);
    static readonly Color Value = new Color32(0x3C, 0x3C, 0x43, 255);
    static readonly Color Section = new Color32(0x48, 0x48, 0x4A, 255);
    static readonly Color Accent = new Color32(0x00, 0x71, 0xE3, 255);
    static readonly Color White = Color.white;
    static readonly Color SwitchOn = new Color32(0x00, 0x7A, 0xFF, 255); // iOS blue #007AFF (was iOS green #34C759; UI rule: no green)
    static readonly Color Chevron = new Color32(0x76, 0x76, 0x80, 255);   // 4.33:1 on the v3 card (graphical, >= 3:1)
    static readonly Color GlassTint = new Color32(0xF7, 0xF9, 0xFC, 255);
    static readonly Color PanelTint = new Color32(0xF6, 0xF8, 0xFB, 255);
    static readonly Color EdgeHi = new Color(1f, 1f, 1f, 0.85f);
    static readonly Color EdgeHiPress = new Color(1f, 1f, 1f, 0.95f);
    static readonly Color DividerInk = new Color(0.11f, 0.11f, 0.12f, 0.16f);

    static bool built = false;
    static Texture2D barTex, barPressTex, podTex, arcTex, arcNoNeedleTex, needleTex, hubTex, diamondTex,
                     mapTex, mapGridTex, discTex, discPressTex,
                     discThinTex, discThinPressTex,
                     accentDiscTex, accentDiscPressTex, panelTex, cardTex,
                     closeTex, sheetTex,
                     segTrackTex, segThumbTex, switchOnTex, switchOffTex,
                     knobTex, gearTex, rotTex, searchTex, chevLTex, chevRTex, eyeTex;

    // ---- public accessors for the live game UI (same v6 assets, no duplication) ----
    public static void EnsureAssets() { Ensure(); }
    public static Texture2D GlyphTex(int kind) { Ensure(); return kind == 0 ? chevLTex : kind == 1 ? chevRTex : kind == 2 ? gearTex : kind == 3 ? rotTex : kind == 4 ? searchTex : eyeTex; }
    public static Texture2D ArcOnlyTex() { Ensure(); return arcNoNeedleTex; }
    public static Texture2D NeedleTexture() { Ensure(); return needleTex; }
    public static Texture2D HubTexture() { Ensure(); return hubTex; }
    public static Texture2D DiamondTexture() { Ensure(); return diamondTex; }
    public static Texture2D MapGridTexture() { Ensure(); return mapGridTex; }
    public static Texture2D SwitchOnTexture() { Ensure(); return switchOnTex; }
    public static Texture2D SwitchOffTexture() { Ensure(); return switchOffTex; }
    public static Texture2D KnobTexture() { Ensure(); return knobTex; }
    public static Texture2D SegTrackTexture() { Ensure(); return segTrackTex; }
    public static Texture2D SegThumbTexture() { Ensure(); return segThumbTex; }
    public static Texture2D CardTexture() { Ensure(); return cardTex; }
    public static Texture2D CloseTexture() { Ensure(); return closeTex; }
    public static Font UiFontPub() { return UiFont(); }
    static GUIStyle tTitle, tRow, tValue, tSection, tFooter, tDone, tHud, tCash,
                    tSpeed, tUnit, tGear, tDiscInk, tDiscWhite, tSeg, tSegOn,
                    tSheetTitle, tSheetSub, tColHead, tRowTag,
                    tThin, tPodUnit, tPodGear, tMapN, tValueInk, tDoneInk, tPodSide, tPodPct;

    // ---- deterministic frost grain ---------------------------------------
    static float Hash(int x, int y)
    {
        int h = x * 374761393 + y * 668265263;
        h = (h ^ (h >> 13)) * 1274126177;
        return ((h ^ (h >> 16)) & 1023) / 1023f;
    }

    // ---- glass texture builders -------------------------------------------
    // Rounded-rect glass: translucent tint, top sheen, diagonal gloss band,
    // 1 px highlight edge, inner glow near the rim, a darker hairline on the
    // bottom rim, frost grain, and a soft shadow (or, when pressed, a soft
    // white halo) baked into the pad. Texture row 0 = bottom in GUI draw
    // (the v2 glyph fix established v-up == row index), so ly grows upward.
    static Texture2D GlassRR(int w, int h, float radius, int pad, Color tint, float alpha,
                             Color edge, float shadowA, bool pressed)
    {
        int W = w + pad * 2, H = h + pad * 2;
        var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
        var px = new Color[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                float lx = x - pad, ly = y - pad;
                float qx = Mathf.Max(radius - lx, lx - (w - 1 - radius), 0f);
                float qy = Mathf.Max(radius - ly, ly - (h - 1 - radius), 0f);
                float d = Mathf.Sqrt(qx * qx + qy * qy) - radius;   // <0 inside
                Color c = Color.clear;
                if (d <= 0f)
                {
                    float vG = h > 1 ? ly / (h - 1f) : 0f;          // 0 bottom -> 1 top
                    float a = Mathf.Clamp01(alpha + 0.03f * vG + (pressed ? 0.05f : 0f));
                    float bright = 1f + 0.05f * vG * vG + (pressed ? 0.02f : 0f);
                    float r = tint.r * bright, g = tint.g * bright, b = tint.b * bright;
                    // diagonal gloss band (sweeps upper-left -> centre)
                    float s = (w > 0 ? lx / (float)w : 0f) * 0.65f + vG * 0.65f;
                    float band = pressed ? 0.72f : 0.78f;   // v6 critic C2: pressed band rides high, clear of centred labels
                    float gloss = Mathf.Exp(-Mathf.Pow((s - band) / 0.16f, 2f)) * (pressed ? 0.20f : 0.05f);
                    r += gloss; g += gloss; b += gloss;
                    // inner glow hugging the rim, stronger toward the top
                    if (d > -6f)
                    {
                        float glow = (1f + d / 6f) * (pressed ? 0.10f : 0.05f) * (0.4f + 0.6f * vG);
                        r += glow; g += glow; b += glow;
                    }
                    // frost grain so the scene behind reads diffused, not sharp
                    float n = (Hash(x, y) - 0.5f) * 0.028f;
                    r += n; g += n; b += n;
                    if (pressed) { float sh = 1f - 0.10f * (1f - vG); r *= sh; g *= sh; b *= sh; }   // critic M4: lower-half inner shade
                    c = new Color(Mathf.Clamp01(r), Mathf.Clamp01(g), Mathf.Clamp01(b), a);
                    if (d > -1.5f)
                    {
                        c = Color.Lerp(c, edge, edge.a);           // the 1 px highlight rim
                        if (vG < 0.35f) { c.r *= 0.94f; c.g *= 0.94f; c.b *= 0.94f; }  // bottom hairline
                    }
                }
                else if (pressed)
                {
                    float s = Mathf.Clamp01(1f - d / (pad * 0.9f));
                    c = new Color(1f, 1f, 1f, 0.20f * s * s);      // halo instead of shadow
                }
                else if (shadowA > 0f)
                {
                    float s = Mathf.Clamp01(1f - d / (pad * 0.9f));
                    c = new Color(0.05f, 0.05f, 0.10f, shadowA * s * s);
                }
                px[y * W + x] = c;
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    // Disc glass: same recipe in radial form. inkRim > 0 adds a fine ink
    // hairline just inside the highlight rim (v6 critic H3: a contour
    // channel that does not depend on the background, for the thin
    // secondary layer whose alpha alone can vanish on light ground).
    static Texture2D GlassDisc(int n, int pad, Color tint, float alpha, Color edge, float shadowA, bool pressed, float inkRim = 0f)
    {
        int W = n + pad * 2;
        var tex = new Texture2D(W, W, TextureFormat.RGBA32, false);
        var px = new Color[W * W];
        float c0 = W * 0.5f, r = n * 0.5f;
        for (int y = 0; y < W; y++)
            for (int x = 0; x < W; x++)
            {
                float dist = Mathf.Sqrt((x - c0) * (x - c0) + (y - c0) * (y - c0));
                float d = dist - r;                                 // <0 inside
                Color c = Color.clear;
                if (d <= 0f)
                {
                    float vG = Mathf.Clamp01((y - (c0 - r)) / (2f * r));
                    float uG = Mathf.Clamp01((x - (c0 - r)) / (2f * r));
                    float a = Mathf.Clamp01(alpha + 0.03f * vG + (pressed ? 0.05f : 0f));
                    float bright = 1f + 0.05f * vG * vG + (pressed ? 0.02f : 0f);
                    float rr = tint.r * bright, gg = tint.g * bright, bb = tint.b * bright;
                    float s = uG * 0.65f + vG * 0.65f;
                    float band = pressed ? 0.72f : 0.78f;   // v6 critic C2: pressed band rides high, clear of centred labels
                    float gloss = Mathf.Exp(-Mathf.Pow((s - band) / 0.16f, 2f)) * (pressed ? 0.20f : 0.05f);
                    rr += gloss; gg += gloss; bb += gloss;
                    if (d > -6f)
                    {
                        float glow = (1f + d / 6f) * (pressed ? 0.10f : 0.05f) * (0.4f + 0.6f * vG);
                        rr += glow; gg += glow; bb += glow;
                    }
                    float nz = (Hash(x, y) - 0.5f) * 0.028f;
                    rr += nz; gg += nz; bb += nz;
                    if (pressed) { float sh = 1f - 0.10f * (1f - vG); rr *= sh; gg *= sh; bb *= sh; }   // critic M4: lower-half inner shade, a non-luminance press cue
                    if (inkRim > 0f && d > -3.5f)
                    {
                        float k = inkRim * Mathf.Clamp01((d + 3.5f) / 3.5f);
                        rr = Mathf.Lerp(rr, 0.11f, k); gg = Mathf.Lerp(gg, 0.11f, k); bb = Mathf.Lerp(bb, 0.12f, k);
                    }
                    c = new Color(Mathf.Clamp01(rr), Mathf.Clamp01(gg), Mathf.Clamp01(bb), a);
                    if (d > -1.5f)
                    {
                        c = Color.Lerp(c, edge, edge.a);
                        if (vG < 0.35f) { c.r *= 0.94f; c.g *= 0.94f; c.b *= 0.94f; }
                    }
                }
                else if (pressed)
                {
                    float s = Mathf.Clamp01(1f - d / (pad * 0.9f));
                    c = new Color(1f, 1f, 1f, 0.20f * s * s);
                }
                else if (shadowA > 0f)
                {
                    float s = Mathf.Clamp01(1f - d / (pad * 0.9f));
                    c = new Color(0.05f, 0.05f, 0.10f, shadowA * s * s);
                }
                px[y * W + x] = c;
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    // Prominent (accent-filled) disc with the same glass sheen/gloss/edge
    // treatment. The fill itself never lightens when pressed (contrast
    // floor, see header): press = brighter rim + gloss + halo.
    static Texture2D AccentDisc(int n, int pad, bool pressed)
    {
        int W = n + pad * 2;
        var tex = new Texture2D(W, W, TextureFormat.RGBA32, false);
        var px = new Color[W * W];
        float c0 = W * 0.5f, r = n * 0.5f;
        for (int y = 0; y < W; y++)
            for (int x = 0; x < W; x++)
            {
                float dist = Mathf.Sqrt((x - c0) * (x - c0) + (y - c0) * (y - c0));
                float d = dist - r;
                Color c = Color.clear;
                if (d <= 0f)
                {
                    float vG = Mathf.Clamp01((y - (c0 - r)) / (2f * r));
                    float uG = Mathf.Clamp01((x - (c0 - r)) / (2f * r));
                    float bright = 1f + 0.10f * vG * vG;
                    float rr = Accent.r * bright, gg = Accent.g * bright, bb = Accent.b * bright + 0.06f * vG;
                    float s = uG * 0.65f + vG * 0.65f;
                    // pressed band rides the UPPER third, clear of the centred
                    // label (critic H1: band over the glyphs measured 2.37:1)
                    float band = pressed ? 0.98f : 0.78f;
                    float gloss = Mathf.Exp(-Mathf.Pow((s - band) / (pressed ? 0.11f : 0.16f), 2f)) * (pressed ? 0.20f : 0.07f);
                    rr += gloss; gg += gloss; bb += gloss;
                    if (d > -6f)
                    {
                        float glow = (1f + d / 6f) * (pressed ? 0.12f : 0.05f) * (0.4f + 0.6f * vG);
                        rr += glow; gg += glow; bb += glow;
                    }
                    // v6 critic C2: the accent press read as NO feedback at
                    // frame distance -- add the glass family's lower-half
                    // inner shade (the disc visibly "sinks"), on top of the
                    // stronger rim + halo below. The fill never LIGHTENS
                    // (contrast floor); a shade only deepens it.
                    if (pressed) { float sh = 1f - 0.12f * (1f - vG); rr *= sh; gg *= sh; bb *= sh; }
                    c = new Color(Mathf.Clamp01(rr), Mathf.Clamp01(gg), Mathf.Clamp01(bb), 1f);
                    if (d > -1.5f) c = Color.Lerp(c, Color.white, pressed ? 0.92f : 0.35f);
                }
                else if (pressed)
                {
                    float s = Mathf.Clamp01(1f - d / (pad * 0.9f));
                    c = new Color(1f, 1f, 1f, 0.30f * s * s);
                }
                else
                {
                    float s = Mathf.Clamp01(1f - d / (pad * 0.9f));
                    c = new Color(0.05f, 0.05f, 0.10f, 0.20f * s * s);
                }
                px[y * W + x] = c;
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    // Gauge overlay for the signature speed pod: transparent texture with
    // an ink arc dial, tick marks and a needle (the web dashboard's arc,
    // redrawn). Baked at 2x the pod body (592x280 for a 296x140 pod).
    // v6 critic C1/H1 geometry: arc radius 88 design px >> the numeral
    // block (76x48), so arc/ticks/needle pass AROUND the digits with
    // clear air; the crown is cropped by the pod's top edge, like a
    // real instrument cluster.
    // Texture row 0 = bottom in GUI draw, so y grows upward here.
    // Sweep: 240 degrees, from 210 deg (lower-left) clockwise through the
    // top to -30 deg (lower-right); needle rests at 36% of the sweep.
    static Texture2D GaugeArc(bool withNeedle = true)
    {
        int W = 592, H = 280;
        var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
        var px = new Color[W * H];
        float cx = W * 0.5f, cy = 132f, R = 176f;
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                float dx = x - cx, dy = y - cy;
                float dist = Mathf.Sqrt(dx * dx + dy * dy);
                float ang = Mathf.Atan2(dy, dx) * Mathf.Rad2Deg; if (ang < 0f) ang += 360f;
                // sweep coordinate: 0 at 210 deg, growing clockwise to 240 at 330 deg
                float sw = (210f - ang + 360f) % 360f;
                float a = 0f; float shade = 0.11f;
                if (sw <= 240f)
                {
                    // arc stroke
                    a = Mathf.Max(a, Mathf.Clamp01((5.0f - Mathf.Abs(dist - R)) / 2.6f + 0.5f) * 0.50f);
                    // ticks every 20 deg of sweep, major every 60
                    float tm = sw % 20f; float td = Mathf.Min(tm, 20f - tm) * (Mathf.PI / 180f) * R;
                    bool major = (sw % 60f) < 0.01f || (60f - (sw % 60f)) < 0.01f;
                    float tIn = major ? R - 38f : R - 24f, tOut = R - 6f;
                    if (dist > tIn && dist < tOut)
                        a = Mathf.Max(a, Mathf.Clamp01((4.4f - td) / 2.4f + 0.5f) * (major ? 0.85f : 0.62f));
                }
                // needle at 36% of sweep, plus the centre hub (skipped when the
                // live needle is drawn separately -- see NeedleTex)
                if (withNeedle)
                {
                    float na = (210f - 0.36f * 240f) * Mathf.Deg2Rad;
                    float nx = Mathf.Cos(na), ny = Mathf.Sin(na);
                    float t = dx * nx + dy * ny, perp = Mathf.Abs(dx * -ny + dy * nx);
                    if (t > -16f && t < R - 48f)
                        a = Mathf.Max(a, Mathf.Clamp01((5.2f - perp) / 2.6f + 0.5f) * 0.92f);
                    if (dist < 14f) a = Mathf.Max(a, Mathf.Clamp01((14f - dist) / 2.6f + 0.5f) * 0.92f);
                }
                px[y * W + x] = new Color(shade, shade, shade + 0.01f, a);
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    // Live speed-pod needle: a vertical ink bar, pivot 8 pod-px above its
    // bottom end (the tail behind the hub, matching the baked needle's
    // t > -16). Drawn rotated about the arc centre; see GameMain for the
    // angle law (theta = 2.4 * speedPct - 120, GUI-clockwise degrees).
    static Texture2D NeedleTex()
    {
        int W = 12, H = 160;
        var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
        var px = new Color[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                float dx = Mathf.Abs(x - 5.5f);
                // SDF of a vertical capsule (bar y 4..155, half-width 2.5):
                // dy is the distance OUTSIDE the bar's span (0 inside), so
                // the bar is solid along its whole length with soft ends.
                // (The old form used the distance to the NEAREST end, which
                // made the middle of the bar transparent -- the live needle
                // rendered as two end caps only. Caught on the ui_hud bench
                // frame: the draft's baked needle is a clear bar, the live
                // one was invisible.)
                float dy = Mathf.Max(Mathf.Abs(y - 79.5f) - 75.5f, 0f);
                float d = Mathf.Max(dx - 2.5f, 0f) + Mathf.Max(dy - 2.5f, 0f);
                float a = (y >= 4 && y <= 155) ? Mathf.Clamp01((3.5f - d) / 1.6f + 0.5f) : 0f;
                px[y * W + x] = new Color(0.11f, 0.11f, 0.12f, a);
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    // Centre hub for the live needle (ink disc, 28 px).
    static Texture2D HubTex()
    {
        return DiscSolid(28, 4, new Color(0.11f, 0.11f, 0.12f, 1f), new Color(0, 0, 0, 0), 0f);
    }

    // Heading diamond for the live minimap marker (white; tint by GUI.color).
    static Texture2D DiamondTex()
    {
        int N = 48;
        var tex = new Texture2D(N, N, TextureFormat.RGBA32, false);
        var px = new Color[N * N];
        for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                float d = (Mathf.Abs(x - N * 0.5f) + Mathf.Abs(y - N * 0.5f)) / (N * 0.5f);
                float a = Mathf.Clamp01((1f - d) / 0.08f + 0.5f);
                px[y * N + x] = new Color(1f, 1f, 1f, a);
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    // Minimap placeholder disc: light glass with a baked Manhattan street
    // grid (avenues + streets + one diagonal) and a player dot. The live
    // minimap replaces this bake at build time; the draft only fixes the
    // disc's place, size and material (thin glass family, alpha .78 body
    // lifted to .78 here so the grid stays legible over bright scenes).
    static Texture2D MapDisc(bool withMarker = true)
    {
        int n = 304, pad = 16, W = n + pad * 2;
        var tex = new Texture2D(W, W, TextureFormat.RGBA32, false);
        var px = new Color[W * W];
        float c0 = W * 0.5f, r = n * 0.5f;
        for (int y = 0; y < W; y++)
            for (int x = 0; x < W; x++)
            {
                float dist = Mathf.Sqrt((x - c0) * (x - c0) + (y - c0) * (y - c0));
                float d = dist - r;
                Color c = Color.clear;
                if (d <= 0f)
                {
                    float vG = Mathf.Clamp01((y - (c0 - r)) / (2f * r));
                    float bright = 1f + 0.05f * vG * vG;
                    float rr = GlassTint.r * bright, gg = GlassTint.g * bright, bb = GlassTint.b * bright;
                    float nz = (Hash(x, y) - 0.5f) * 0.028f;
                    rr += nz; gg += nz; bb += nz;
                    float a = 0.78f + 0.02f * vG;
                    // street grid in ink: avenues every 62 px, streets every 46
                    float gx = Mathf.Min(x % 62, 62 - (x % 62)), gy = Mathf.Min(y % 46, 46 - (y % 46));
                    float line = Mathf.Max(Mathf.Clamp01((2.6f - gx) / 1.6f + 0.5f), Mathf.Clamp01((2.6f - gy) / 1.6f + 0.5f));
                    // one diagonal avenue (Broadway)
                    float dg = Mathf.Abs((x - c0) * 0.72f - (y - c0) * 0.69f) / 1.0f;
                    line = Mathf.Max(line, Mathf.Clamp01((3.0f - dg) / 1.8f + 0.5f));
                    if (line > 0f) { rr = Mathf.Lerp(rr, 0.30f, line * 0.40f); gg = Mathf.Lerp(gg, 0.32f, line * 0.40f); bb = Mathf.Lerp(bb, 0.38f, line * 0.40f); }
                    // player marker at centre: ink core, white ring, and a
                    // heading diamond above it (v6 critic M1: the marker
                    // must carry a facing, not just a position). Skipped when
                    // the live marker is drawn separately (game UI).
                    if (withMarker)
                    {
                        float hdx = x - c0, hdy = y - (c0 + 20f);
                        if (Mathf.Abs(hdx) + Mathf.Abs(hdy) < 6f) { rr = 0.11f; gg = 0.11f; bb = 0.12f; a = 0.95f; }
                        else if (dist < 9f) { rr = 0.11f; gg = 0.11f; bb = 0.12f; a = 0.95f; }
                        else if (dist < 13f) { rr = 1f; gg = 1f; bb = 1f; a = 0.95f; }
                    }
                    c = new Color(Mathf.Clamp01(rr), Mathf.Clamp01(gg), Mathf.Clamp01(bb), a);
                    if (d > -1.5f)
                    {
                        c = Color.Lerp(c, EdgeHi, EdgeHi.a);
                        if (vG < 0.35f) { c.r *= 0.94f; c.g *= 0.94f; c.b *= 0.94f; }
                    }
                }
                else
                {
                    float s = Mathf.Clamp01(1f - d / (pad * 0.9f));
                    c = new Color(0.05f, 0.05f, 0.10f, 0.20f * s * s);
                }
                px[y * W + x] = c;
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    // Solid rounded-rect (kept from v2 for the opaque small parts: cards,
    // segmented track/thumb, switch tracks, Close capsule base).
    static Texture2D RR(int w, int h, float radius, int pad, Color fill, Color edge, float shadowA)
    {
        int W = w + pad * 2, H = h + pad * 2;
        var tex = new Texture2D(W, H, TextureFormat.RGBA32, false);
        var px = new Color[W * H];
        for (int y = 0; y < H; y++)
            for (int x = 0; x < W; x++)
            {
                float lx = x - pad, ly = y - pad;
                float qx = Mathf.Max(radius - lx, lx - (w - 1 - radius), 0f);
                float qy = Mathf.Max(radius - ly, ly - (h - 1 - radius), 0f);
                float d = Mathf.Sqrt(qx * qx + qy * qy) - radius;
                Color c = Color.clear;
                if (d <= 0f)
                {
                    c = fill;
                    if (d > -1.5f && edge.a > 0f) c = Color.Lerp(fill, edge, edge.a);
                }
                else if (shadowA > 0f)
                {
                    float s = Mathf.Clamp01(1f - d / (pad * 0.9f));
                    c = new Color(0.05f, 0.05f, 0.10f, shadowA * s * s);
                }
                px[y * W + x] = c;
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    static Texture2D DiscSolid(int n, int pad, Color fill, Color edge, float shadowA)
    {
        int W = n + pad * 2;
        var tex = new Texture2D(W, W, TextureFormat.RGBA32, false);
        var px = new Color[W * W];
        float c0 = W * 0.5f, r = n * 0.5f;
        for (int y = 0; y < W; y++)
            for (int x = 0; x < W; x++)
            {
                float d = Mathf.Sqrt((x - c0) * (x - c0) + (y - c0) * (y - c0));
                Color c = Color.clear;
                if (d <= r)
                {
                    c = fill;
                    if (d > r - 1.5f && edge.a > 0f) c = Color.Lerp(fill, edge, edge.a);
                }
                else
                {
                    float s = Mathf.Clamp01(1f - (d - r) / (pad * 0.9f));
                    c = new Color(0.05f, 0.05f, 0.10f, shadowA * s * s);
                }
                px[y * W + x] = c;
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    // ---- glyph builders (white symbols, drawn by distance fields) ---------
    // Carried from v2 unchanged, including its v-axis fix: texture row 0 is
    // the BOTTOM in GUI draw, so v-up == row index (in v1 this was flipped
    // and the magnifier handle rendered up-left, reading as a key).
    static float SegDist(float px, float py, float ax, float ay, float bx, float by)
    {
        float dx = bx - ax, dy = by - ay;
        float t = Mathf.Clamp01(((px - ax) * dx + (py - ay) * dy) / (dx * dx + dy * dy));
        float ex = ax + dx * t - px, ey = ay + dy * t - py;
        return Mathf.Sqrt(ex * ex + ey * ey);
    }
    static float AA(float dist, float half) { return Mathf.Clamp01((half - dist) / 0.016f + 0.5f); }

    static Texture2D Glyph(int kind)
    {
        int N = 144;
        var tex = new Texture2D(N, N, TextureFormat.RGBA32, false);
        var px = new Color[N * N];
        for (int y = 0; y < N; y++)
            for (int x = 0; x < N; x++)
            {
                float u = x / (float)(N - 1), v = y / (float)(N - 1);
                float a = 0f;
                if (kind == 0)          // chevron left (v6 critic M3: stroke weight raised to match the bold label language)
                {
                    float d = Mathf.Min(SegDist(u, v, 0.62f, 0.78f, 0.36f, 0.50f),
                                        SegDist(u, v, 0.36f, 0.50f, 0.62f, 0.22f));
                    a = AA(d, 0.074f);
                }
                else if (kind == 1)     // chevron right
                {
                    float d = Mathf.Min(SegDist(u, v, 0.38f, 0.78f, 0.64f, 0.50f),
                                        SegDist(u, v, 0.64f, 0.50f, 0.38f, 0.22f));
                    a = AA(d, 0.074f);
                }
                else if (kind == 2)     // gear
                {
                    float dx = u - 0.5f, dy = v - 0.5f;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    float ang = Mathf.Atan2(dy, dx); if (ang < 0f) ang += 2f * Mathf.PI;
                    float phase = (ang / (2f * Mathf.PI) * 8f) % 1f;
                    float prof = phase < 0.52f ? 0.40f : 0.315f;
                    float body = (d < prof && d > 0.135f) ? Mathf.Clamp01((prof - d) / 0.016f + 0.5f) * Mathf.Clamp01((d - 0.135f) / 0.016f + 0.5f) : 0f;
                    a = body;
                }
                else if (kind == 3)     // circular arrow (view / orbit)
                {
                    float dx = u - 0.5f, dy = v - 0.5f;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    float ang = Mathf.Atan2(dy, dx) * Mathf.Rad2Deg; if (ang < 0f) ang += 360f;
                    float arc;
                    if (ang > 55f && ang < 325f) arc = Mathf.Abs(d - 0.315f);
                    else
                    {
                        float e1x = 0.5f + 0.315f * Mathf.Cos(55f * Mathf.Deg2Rad), e1y = 0.5f + 0.315f * Mathf.Sin(55f * Mathf.Deg2Rad);
                        float e2x = 0.5f + 0.315f * Mathf.Cos(325f * Mathf.Deg2Rad), e2y = 0.5f + 0.315f * Mathf.Sin(325f * Mathf.Deg2Rad);
                        arc = Mathf.Min(Mathf.Sqrt((u - e1x) * (u - e1x) + (v - e1y) * (v - e1y)),
                                        Mathf.Sqrt((u - e2x) * (u - e2x) + (v - e2y) * (v - e2y)));
                    }
                    a = AA(arc, 0.052f);
                    float hx = 0.5f + 0.315f * Mathf.Cos(55f * Mathf.Deg2Rad), hy = 0.5f + 0.315f * Mathf.Sin(55f * Mathf.Deg2Rad);
                    float dHead = Mathf.Min(SegDist(u, v, hx, hy, hx - 0.24f, hy + 0.055f),
                                            SegDist(u, v, hx, hy, hx - 0.055f, hy - 0.24f));
                    if (Mathf.Sqrt((u - hx) * (u - hx) + (v - hy) * (v - hy)) < 0.25f)
                        a = Mathf.Max(a, AA(dHead, 0.058f));
                }
                else if (kind == 4)     // magnifier (inspect); handle points down-right
                {
                    float ring = Mathf.Abs(Mathf.Sqrt((u - 0.43f) * (u - 0.43f) + (v - 0.57f) * (v - 0.57f)) - 0.245f);
                    float handle = SegDist(u, v, 0.615f, 0.385f, 0.80f, 0.20f);
                    a = Mathf.Max(AA(ring, 0.046f), AA(handle, 0.052f));
                }
                else                    // eye (viewpoint; v6 critic M2: a mature
                {                       // metaphor, replacing the ambiguous C-ring)
                    float ex = (u - 0.5f) * 1.30f, ey = (v - 0.5f) * 2.05f;
                    float ed = Mathf.Sqrt(ex * ex + ey * ey);
                    float outline = AA(Mathf.Abs(ed - 0.335f), 0.055f);
                    float iris = Mathf.Clamp01((0.115f - Mathf.Sqrt((u - 0.5f) * (u - 0.5f) + (v - 0.5f) * (v - 0.5f))) / 0.016f + 0.5f);
                    a = Mathf.Max(outline, iris);
                }
                px[y * N + x] = new Color(1f, 1f, 1f, a);
            }
        tex.SetPixels(px); tex.Apply();
        return tex;
    }

    static void Ensure()
    {
        if (built) return;
        built = true;
        // HUD glass family (v6 layering: bars .72 / primary discs .80 /
        // secondary thin discs .68 / signature pod .86, the thickest)
        barTex = GlassRR(360, 96, 48, 16, GlassTint, 0.72f, EdgeHi, 0.22f, false);
        barPressTex = GlassRR(360, 96, 48, 16, GlassTint, 0.72f, EdgeHiPress, 0.22f, true);
        podTex = GlassRR(592, 280, 56, 16, GlassTint, 0.86f, EdgeHi, 0.22f, false);
        arcTex = GaugeArc(true);
        arcNoNeedleTex = GaugeArc(false);
        needleTex = NeedleTex();
        hubTex = HubTex();
        diamondTex = DiamondTex();
        mapTex = MapDisc(true);
        mapGridTex = MapDisc(false);
        discTex = GlassDisc(184, 16, GlassTint, 0.80f, EdgeHi, 0.20f, false);
        discPressTex = GlassDisc(184, 16, GlassTint, 0.80f, EdgeHiPress, 0.20f, true);
        // thin layer: alpha .68 (critic round raised it from .62 -- still
        // the thinnest layer, now with an ink hairline anchoring the rim)
        discThinTex = GlassDisc(144, 16, GlassTint, 0.68f, EdgeHi, 0.26f, false, 0.14f);
        discThinPressTex = GlassDisc(144, 16, GlassTint, 0.68f, EdgeHiPress, 0.26f, true, 0.14f);
        accentDiscTex = AccentDisc(184, 14, false);
        accentDiscPressTex = AccentDisc(184, 16, true);
        // settings sheet: panel thickened to .90 by TEXT DENSITY (critic
        // H6: the densest text surface must not ghost the scene); cards
        // are the SAME glass family at white tint .70 (critic H4: no
        // opaque card inside a glass sheet); Close is a bar-glass
        // capsule with ink text (critic H5: accent = throttle only)
        panelTex = GlassRR(480, 560, 28, 28, PanelTint, 0.90f, EdgeHi, 0.28f, false);
        cardTex = GlassRR(400, 120, 16, 10, Color.white, 0.70f, EdgeHi, 0.06f, false);
        closeTex = GlassRR(128, 88, 44, 10, GlassTint, 0.72f, EdgeHi, 0.15f, false);
        sheetTex = GlassRR(680, 488, 26, 28, PanelTint, 0.85f, EdgeHi, 0.28f, false);
        // small opaque parts (v2, unchanged)
        segTrackTex = RR(360, 88, 22, 6, new Color32(0xE9, 0xE9, 0xEC, 255), new Color(0, 0, 0, 0), 0f);
        segThumbTex = RR(160, 80, 20, 8, Color.white, new Color(0.24f, 0.24f, 0.26f, 0.05f), 0.18f);
        switchOnTex = RR(102, 62, 31, 6, SwitchOn, new Color(0, 0, 0, 0.04f), 0f);
        switchOffTex = RR(102, 62, 31, 6, new Color32(0xD1, 0xD1, 0xD6, 255), new Color(0.24f, 0.24f, 0.26f, 0.18f), 0f);
        knobTex = DiscSolid(108, 8, Color.white, new Color(0.24f, 0.24f, 0.26f, 0.12f), 0.18f);
        chevLTex = Glyph(0); chevRTex = Glyph(1); gearTex = Glyph(2); rotTex = Glyph(3); searchTex = Glyph(4); eyeTex = Glyph(5);

        tTitle = St(22, Ink, TextAnchor.MiddleLeft, true);
        tRow = St(17, Ink, TextAnchor.MiddleLeft, false);
        tValue = St(17, Value, TextAnchor.MiddleRight, false);
        tSection = St(13, Ink, TextAnchor.MiddleLeft, true);   // v6 critic M4: section heads carry structure -- ink, not grey
        tFooter = St(13, Value, TextAnchor.MiddleCenter, true);
        tDone = St(15, White, TextAnchor.MiddleCenter, true);
        tHud = St(15, Ink, TextAnchor.MiddleLeft, true);
        tCash = St(15, Value, TextAnchor.MiddleLeft, true);
        tSpeed = St(64, Ink, TextAnchor.MiddleCenter, true);
        tUnit = St(14, Value, TextAnchor.MiddleLeft, true);
        tThin = St(13, Ink, TextAnchor.MiddleCenter, true);
        tPodUnit = St(14, Value, TextAnchor.MiddleCenter, true);
        tPodGear = St(12, Value, TextAnchor.MiddleCenter, true);
        tMapN = St(13, Ink, TextAnchor.MiddleCenter, true);
        tGear = St(15, Ink, TextAnchor.MiddleLeft, true);
        tDiscInk = St(15, Ink, TextAnchor.MiddleCenter, true);
        tDiscWhite = St(17, White, TextAnchor.MiddleCenter, true);
        tSeg = St(15, Ink, TextAnchor.MiddleCenter, true);   // v6 critic M4: unselected segments in ink too; the thumb alone marks selection (iOS convention)
        tValueInk = St(17, Ink, TextAnchor.MiddleRight, false);
        tDoneInk = St(15, Ink, TextAnchor.MiddleCenter, true);
        tPodSide = St(15, Ink, TextAnchor.MiddleLeft, true);
        tPodPct = St(13, Value, TextAnchor.MiddleRight, true);
        tSegOn = St(15, Ink, TextAnchor.MiddleCenter, true);
        tSheetTitle = St(20, Ink, TextAnchor.MiddleLeft, true);
        tSheetSub = St(13, Value, TextAnchor.MiddleLeft, true);
        tColHead = St(13, Section, TextAnchor.MiddleCenter, true);
        tRowTag = St(15, Ink, TextAnchor.MiddleLeft, true);
    }

    // The preview styles MUST pin the project's SC subset font. v6 shipped
    // with no font set, so the Linux player fell back to the OS dynamic
    // font, which opens NotoSansCJK-Regular.ttc at face index 0 = the JP
    // face -- U+95E8 then renders in its Japanese regional form (dot
    // replaced by a vertical stroke) and the throttle read "油冂" (user
    // catch, 2026-12-09). NotoSubset.otf is name-verified "Noto Sans CJK
    // SC" and its cmap covers every label in this file.
    static Font uiFont; static bool uiFontTried;
    static Font UiFont()
    {
        if (!uiFontTried) { uiFontTried = true; uiFont = Resources.Load<Font>("NotoSubset"); }
        return uiFont;
    }

    static GUIStyle St(int size, Color col, TextAnchor anchor, bool bold)
    {
        var s = new GUIStyle();
        var f = UiFont(); if (f != null) s.font = f;
        s.fontSize = size;
        s.normal.textColor = col;
        s.alignment = anchor;
        s.wordWrap = false;
        if (bold) s.fontStyle = FontStyle.Bold;
        return s;
    }

    // Draw so the texture BODY lands exactly on `body` (canvas = body + 2*pad,
    // scaled from the baked body size bw x bh).
    static void TexB(Rect body, Texture2D t, float bw, float bh, float pad)
    {
        float w = body.width * (bw + pad * 2f) / bw, h = body.height * (bh + pad * 2f) / bh;
        GUI.DrawTexture(new Rect(body.center.x - w * 0.5f, body.center.y - h * 0.5f, w, h), t, ScaleMode.StretchToFill, true);
    }
    static void Disc(Rect r, Texture2D t, float n, float pad)
    {
        float w = r.width * (n + pad * 2f) / n;
        GUI.DrawTexture(new Rect(r.center.x - w * 0.5f, r.center.y - w * 0.5f, w, w), t, ScaleMode.StretchToFill, true);
    }
    static void GlyphDraw(Rect r, Texture2D t, Color col)
    {
        var prev = GUI.color; GUI.color = col;
        GUI.DrawTexture(r, t, ScaleMode.StretchToFill, true);
        GUI.color = prev;
    }
    static void VDivider(Rect bar, float x, float u)
    {
        var prev = GUI.color; GUI.color = DividerInk;
        GUI.DrawTexture(new Rect(x, bar.y + 12 * u, 1, bar.height - 24 * u), Texture2D.whiteTexture);
        GUI.color = prev;
    }

    public static void Draw()
    {
        Ensure();
        float W = Screen.width, H = Screen.height;
        float u = Mathf.Min(W / 1280f, H / 720f);   // design unit at 720p
        if (page == 0) DrawHud(W, H, u);
        else if (page == 1) DrawSettings(W, H, u);
        else { DrawHud(W, H, u); DrawGlowSheet(W, H, u); }
    }

    static void DrawHud(float W, float H, float u)
    {
        // v6 layout = the web version's truth on an 8 pt grid: outer
        // margin 16, gaps 8/16/24, bottom 24. Left cluster sparse,
        // right cluster dense.
        // -- top-left bar (merged toolbar, light glass): gear + 设置,
        //    cash as a quiet secondary readout in the same segment (no
        //    divider: dividers mark control bounds, cash is not a control) --
        var barL = new Rect(16 * u, 16 * u, 232 * u, 48 * u);
        TexB(barL, barTex, 360, 96, 16);
        GlyphDraw(new Rect(barL.x + 13 * u, barL.y + 12 * u, 24 * u, 24 * u), gearTex, Ink);
        GUI.Label(new Rect(barL.x + 43 * u, barL.y, 40 * u, 48 * u), "设置", tHud);
        GUI.Label(new Rect(barL.x + 96 * u, barL.y, 124 * u, 48 * u), "现金 ¥200", tCash);

        // -- minimap disc: hangs below the settings bar, 8 gap (web truth).
        //    Placeholder bake (grid + player dot); 北 rides the top rim. --
        var map = new Rect(16 * u, 72 * u, 152 * u, 152 * u);
        Disc(map, mapTex, 304, 16);
        GUI.Label(new Rect(map.x, map.y + 8 * u, map.width, 16 * u), "北", tMapN);

        // -- top-right bar: 视角 | 下车 | 检查 -- the exit sits LEFT of the
        //    magnifier (web truth); 下车 is text-only, no glyph (user rule) --
        var barR = new Rect(W - 16 * u - 248 * u, 16 * u, 248 * u, 48 * u);
        TexB(barR, barTex, 360, 96, 16);
        GlyphDraw(new Rect(barR.x + 14 * u, barR.y + 13 * u, 22 * u, 22 * u), eyeTex, Ink);
        GUI.Label(new Rect(barR.x + 41 * u, barR.y, 34 * u, 48 * u), "视角", tHud);
        VDivider(barR, barR.x + 82 * u, u);
        GUI.Label(new Rect(barR.x + 83 * u, barR.y, 82 * u, 48 * u), "下车", St(15, Ink, TextAnchor.MiddleCenter, true));
        VDivider(barR, barR.x + 166 * u, u);
        GlyphDraw(new Rect(barR.x + 176 * u, barR.y + 13 * u, 22 * u, 22 * u), searchTex, Ink);
        GUI.Label(new Rect(barR.x + 203 * u, barR.y, 34 * u, 48 * u), "检查", tHud);

        // -- bottom row (web truth): steering pair bottom-left, brake +
        //    throttle bottom-right, ALL FOUR discs diameter 92 -- primacy
        //    is the accent fill alone, never size (v5's 104/88 split is
        //    gone). Primary glass alpha .80. --
        float d = 92 * u, baseY = H - 24 * u - d;
        var sL = new Rect(16 * u, baseY, d, d);
        var sR = new Rect(16 * u + d + 16 * u, baseY, d, d);
        Disc(sL, discTex, 184, 16); Disc(sR, discTex, 184, 16);
        GlyphDraw(new Rect(sL.center.x - 17 * u, sL.center.y - 17 * u, 34 * u, 34 * u), chevLTex, Ink);
        GlyphDraw(new Rect(sR.center.x - 17 * u, sR.center.y - 17 * u, 34 * u, 34 * u), chevRTex, Ink);

        var thr = new Rect(W - 16 * u - d, baseY, d, d);
        var brk = new Rect(thr.x - 16 * u - d, baseY, d, d);
        Disc(brk, discTex, 184, 16);
        GUI.Label(brk, "刹车", tDiscInk);
        Disc(thr, accentDiscTex, 184, 14);
        GUI.Label(thr, "油门", tDiscWhite);

        // -- secondary stack above the pedals (web truth zone): drift over
        //    the brake column, 1st gear over the throttle column, super
        //    gear above that. Thin glass alpha .68, diameter 72 -- the
        //    material, not the label weight, says "secondary". --
        float ds = 72 * u, rowY = baseY - 16 * u - ds;
        var drift = new Rect(brk.center.x - ds * 0.5f, rowY, ds, ds);
        var gear1 = new Rect(thr.center.x - ds * 0.5f, rowY, ds, ds);
        var gearS = new Rect(thr.center.x - ds * 0.5f, rowY - 16 * u - ds, ds, ds);
        Disc(drift, discThinTex, 144, 16);
        GUI.Label(drift, "漂移", tThin);
        Disc(gear1, discThinTex, 144, 16);
        GUI.Label(gear1, "1挡", tThin);
        Disc(gearS, discThinTex, 144, 16);
        GUI.Label(gearS, "超级挡", tThin);

        // -- speed pod, bottom-centre: THE SIGNATURE PIECE. An instrument
        //    cluster, not a pill (v6 critic C1/H1): a LARGE baked arc dial
        //    (radius 88, crown cropped by the pod's top edge) passes around
        //    a 64 px numeral with clear air on every side; km/h ABOVE the
        //    number (web truth); the web dash's own flank readouts fill
        //    the width -- "D 挡" left, "100%" right, mode line below.
        //    Thickest glass in the frame (alpha .86). --
        var pod = new Rect(W * 0.5f - 148 * u, H - 24 * u - 140 * u, 296 * u, 140 * u);
        TexB(pod, podTex, 592, 280, 16);
        GUI.DrawTexture(pod, arcTex, ScaleMode.StretchToFill, true);
        GUI.Label(new Rect(pod.x, pod.y + 24 * u, pod.width, 16 * u), "km/h", tPodUnit);
        GUI.Label(new Rect(pod.x, pod.y + 44 * u, pod.width, 58 * u), "86", tSpeed);
        GUI.Label(new Rect(pod.x + 16 * u, pod.y + 63 * u, 48 * u, 18 * u), "D 挡", tPodSide);
        GUI.Label(new Rect(pod.x + pod.width - 64 * u, pod.y + 64 * u, 48 * u, 18 * u), "100%", tPodPct);
        GUI.Label(new Rect(pod.x, pod.y + 108 * u, pod.width, 14 * u), "运动", tPodGear);
    }

    static void Switch(Rect r, bool on)
    {
        TexB(r, on ? switchOnTex : switchOffTex, 102, 62, 6);
        float kw = r.height - 4f;
        var knob = new Rect(on ? r.xMax - kw - 2 : r.x + 2, r.y + 2, kw, kw);
        Disc(knob, knobTex, 108, 8);
    }

    static void Row(Rect r, string label, string value)
    {
        GUI.Label(new Rect(r.x + 16, r.y, r.width * 0.55f, r.height), label, tRow);
        if (value != null)
        {
            GUI.Label(new Rect(r.x + r.width * 0.40f, r.y, r.width * 0.60f - 34, r.height), value, tValueInk);   // v6 critic M4: values are information -- ink, not grey
            GUI.Label(new Rect(r.xMax - 32, r.y, 18, r.height), "›", St(24, Section, TextAnchor.MiddleCenter, true));
        }
    }

    static void Hairline(Rect card, float y)
    {
        var prev = GUI.color;
        GUI.color = new Color(0.24f, 0.24f, 0.26f, 0.10f);
        GUI.DrawTexture(new Rect(card.x + 16, y, card.width - 32, 1), Texture2D.whiteTexture);
        GUI.color = prev;
    }

    static void DrawSettings(float W, float H, float u)
    {
        float pw = 540 * u, ph = 648 * u;
        var panel = new Rect(W * 0.5f - pw * 0.5f, H * 0.5f - ph * 0.5f, pw, ph);
        TexB(panel, panelTex, 480, 560, 28);
        float x = panel.x + 24 * u, w = pw - 48 * u;
        GUI.Label(new Rect(x, panel.y + 18 * u, w * 0.6f, 32 * u), "设置", tTitle);
        var done = new Rect(panel.xMax - 24 * u - 64 * u, panel.y + 14 * u, 64 * u, 48 * u);
        TexB(done, closeTex, 128, 88, 10);
        GUI.Label(done, "关闭", tDoneInk);   // settings auto-save: the button closes, it does not "commit"; v6 critic H5: bar-glass + ink, accent blue belongs to the throttle alone

        float y = panel.y + 68 * u;
        // ---- 画面 ----
        GUI.Label(new Rect(x, y, w, 18 * u), "画面", tSection); y += 26 * u;
        var card1 = new Rect(x, y, w, 204 * u);
        TexB(card1, cardTex, 400, 120, 10);
        GUI.Label(new Rect(x + 16 * u, y + 10 * u, 130 * u, 48 * u), "画质档位", tRow);
        var seg = new Rect(x + w - 12 * u - 300 * u, y + 10 * u, 300 * u, 48 * u);
        TexB(seg, segTrackTex, 360, 88, 6);
        float sw = seg.width / 3f;
        var prevC = GUI.color; GUI.color = new Color(0.24f, 0.24f, 0.26f, 0.12f);
        GUI.DrawTexture(new Rect(seg.x + sw, seg.y + 8 * u, 1, seg.height - 16 * u), Texture2D.whiteTexture);
        GUI.DrawTexture(new Rect(seg.x + sw * 2, seg.y + 8 * u, 1, seg.height - 16 * u), Texture2D.whiteTexture);
        GUI.color = prevC;
        TexB(new Rect(seg.x + sw + 3, seg.y + 3, sw - 6, seg.height - 6), segThumbTex, 160, 80, 8);
        GUI.Label(new Rect(seg.x, seg.y, sw, seg.height), "流畅", tSeg);
        GUI.Label(new Rect(seg.x + sw, seg.y, sw, seg.height), "均衡", tSegOn);
        GUI.Label(new Rect(seg.x + sw * 2, seg.y, sw, seg.height), "画质", tSeg);
        float ry = y + 64 * u;
        Row(new Rect(x, ry, w, 44 * u), "抗锯齿", "2x"); ry += 44 * u;
        Hairline(card1, ry);
        Row(new Rect(x, ry, w, 44 * u), "阴影质量", "高"); ry += 44 * u;
        Hairline(card1, ry);
        Row(new Rect(x, ry, w, 44 * u), "渲染分辨率", "85%");
        y += 204 * u + 20 * u;

        // ---- 显示 ----
        GUI.Label(new Rect(x, y, w, 18 * u), "显示", tSection); y += 26 * u;
        var card2 = new Rect(x, y, w, 108 * u);
        TexB(card2, cardTex, 400, 120, 10);
        float ry2 = y + 10 * u;
        GUI.Label(new Rect(x + 16 * u, ry2, w * 0.6f, 44 * u), "帧率显示", tRow);
        Switch(new Rect(x + w - 16 * u - 51 * u, ry2 + 6.5f * u, 51 * u, 31 * u), true);
        ry2 += 44 * u;
        Hairline(card2, ry2);
        GUI.Label(new Rect(x + 16 * u, ry2, w * 0.6f, 44 * u), "引擎声音", tRow);
        Switch(new Rect(x + w - 16 * u - 51 * u, ry2 + 6.5f * u, 51 * u, 31 * u), false);
        y += 108 * u + 20 * u;

        // ---- 游戏 ----
        GUI.Label(new Rect(x, y, w, 18 * u), "游戏", tSection); y += 26 * u;
        var card3 = new Rect(x, y, w, 108 * u);
        TexB(card3, cardTex, 400, 120, 10);
        float ry3 = y + 10 * u;
        Row(new Rect(x, ry3, w, 44 * u), "地图", "纽约城区"); ry3 += 44 * u;
        Hairline(card3, ry3);
        Row(new Rect(x, ry3, w, 44 * u), "界面布局", "自定义");
        GUI.Label(new Rect(panel.x, panel.yMax - 32 * u, pw, 16 * u), "所有设置自动保存", tFooter);
    }

    // Page 2: the glow state sheet. The live HUD stays visible behind a
    // centred glass spec sheet; each row pairs the SAME control in its
    // resting state (left) and its pressed/hover state (right) so the two
    // can be compared at a glance. Pressed = brighter 1 px rim, stronger
    // inner glow, a gloss band swept across the upper third (on the accent
    // disc it stays clear of the centred label), denser glass, a soft
    // white halo instead of the drop shadow, and 97% scale on the disc.
    // Android shows this while a finger is down; Windows on hover.
    // v6 rows: throttle / steering / settings (v5's three) + a NEW row
    // for the thin-glass gear piece, proving the alpha .68 layer answers
    // a press with the same token set.
    static void DrawGlowSheet(float W, float H, float u)
    {
        float sw = 680 * u, sh = 488 * u;
        var sheet = new Rect(W * 0.5f - sw * 0.5f, H * 0.5f - sh * 0.5f - 56 * u, sw, sh);   // nudged up: clears the 140-tall v6 speed pod
        TexB(sheet, sheetTex, 680, 488, 28);
        float x0 = sheet.x, y0 = sheet.y;
        GUI.Label(new Rect(x0 + 28 * u, y0 + 18 * u, 420 * u, 30 * u), "光效 · 按下 / 悬停态", tSheetTitle);
        GUI.Label(new Rect(x0 + 28 * u, y0 + 50 * u, 600 * u, 18 * u), "同一控件，左常态、右按下态（安卓 = 按下，Windows = 悬停）", tSheetSub);
        float colN = x0 + 218 * u, colP = x0 + 448 * u;
        GUI.Label(new Rect(colN - 60 * u, y0 + 76 * u, 120 * u, 18 * u), "常态", tColHead);
        GUI.Label(new Rect(colP - 60 * u, y0 + 76 * u, 120 * u, 18 * u), "按下态", tColHead);

        // row 1: throttle (accent disc, diameter 92 as in the HUD)
        float ry1 = y0 + 104 * u;
        GUI.Label(new Rect(x0 + 28 * u, ry1, 80 * u, 92 * u), "油门", tRowTag);
        var thrN = new Rect(colN - 46 * u, ry1, 92 * u, 92 * u);
        Disc(thrN, accentDiscTex, 184, 14);
        GUI.Label(thrN, "油门", tDiscWhite);
        var thrP = new Rect(colP - 44.5f * u, ry1 + 1.5f * u, 89 * u, 89 * u);   // 97% scale
        Disc(thrP, accentDiscPressTex, 184, 16);
        GUI.Label(thrP, "油门", tDiscWhite);

        // row 2: steering disc (primary glass, alpha .80)
        float ry2 = y0 + 212 * u;
        GUI.Label(new Rect(x0 + 28 * u, ry2, 80 * u, 92 * u), "转向", tRowTag);
        var stN = new Rect(colN - 46 * u, ry2, 92 * u, 92 * u);
        Disc(stN, discTex, 184, 16);
        GlyphDraw(new Rect(stN.center.x - 17 * u, stN.center.y - 17 * u, 34 * u, 34 * u), chevRTex, Ink);
        var stP = new Rect(colP - 44.5f * u, ry2 + 1.5f * u, 89 * u, 89 * u);      // 97% scale
        Disc(stP, discPressTex, 184, 16);
        GlyphDraw(new Rect(stP.center.x - 16.5f * u, stP.center.y - 16.5f * u, 33 * u, 33 * u), chevRTex, Ink);

        // row 3: settings capsule (glass bar segment)
        float ry3 = y0 + 320 * u;
        GUI.Label(new Rect(x0 + 28 * u, ry3, 80 * u, 48 * u), "设置", tRowTag);
        var capN = new Rect(colN - 75 * u, ry3, 150 * u, 48 * u);
        TexB(capN, barTex, 360, 96, 16);
        GlyphDraw(new Rect(capN.x + 13 * u, capN.y + 12 * u, 24 * u, 24 * u), gearTex, Ink);
        GUI.Label(new Rect(capN.x + 43 * u, capN.y, 60 * u, 48 * u), "设置", tHud);
        var capP = new Rect(colP - 75 * u, ry3, 150 * u, 48 * u);
        TexB(capP, barPressTex, 360, 96, 16);
        GlyphDraw(new Rect(capP.x + 13 * u, capP.y + 12 * u, 24 * u, 24 * u), gearTex, Ink);
        GUI.Label(new Rect(capP.x + 43 * u, capP.y, 60 * u, 48 * u), "设置", tHud);

        // row 4 (NEW in v6): gear piece in THIN glass (alpha .68) -- the
        // secondary layer must answer a press with the same tokens:
        // rim .85 -> .95, inner glow x1.8, gloss .05 -> .20, alpha +.05,
        // halo for shadow, 97% scale.
        float ry4 = y0 + 384 * u;
        GUI.Label(new Rect(x0 + 28 * u, ry4, 80 * u, 72 * u), "档位", tRowTag);
        var grN = new Rect(colN - 36 * u, ry4, 72 * u, 72 * u);
        Disc(grN, discThinTex, 144, 16);
        GUI.Label(grN, "1挡", tThin);
        var grP = new Rect(colP - 35 * u, ry4 + 1 * u, 70 * u, 70 * u);          // 97% scale
        Disc(grP, discThinPressTex, 144, 16);
        GUI.Label(grP, "1挡", tThin);

        // token footnote (v6 critic M5: a verification page must let the
        // reader audit the difference against the token list itself)
        GUI.Label(new Rect(x0 + 28 * u, y0 + 462 * u, 624 * u, 16 * u),
            "按下令牌：描边 .85→.95 · 内发光 ×1.8 · 光泽带 .05→.20（上移避开标签） · 玻璃 +0.05 · 光晕代投影 · 97% 缩放 · 强调色填充不提亮",
            St(11, Value, TextAnchor.MiddleLeft, false));
    }
}
