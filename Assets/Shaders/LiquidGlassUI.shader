// LiquidGlassUI.shader -- true liquid glass for the game's IMGUI HUD.
//
// Native Unity (Built-in RP) port of the optical core of bilalgursen/liquid-glass
// (MIT, https://github.com/bilalgursen/liquid-glass): the rounded-box SDF, its
// gradient driving refraction (strongest at the rim, pow(edge, 1.6)), a bevel
// height field for magnification/frost depth, edge-weighted backdrop blur,
// rim light that leans toward a fixed studio light, frost, and a press light
// that brightens the rim/gloss without ever lightening an accent fill.
// Only the ALGORITHM is ported (rewritten here as HLSL for Built-in); no file
// from that repo is copied into this project. Attribution lives in
// GameMain.DrawTabAbout and bench_ui_build/UI_BUILD.md.
//
// Why GrabPass (Built-in) instead of the kit's WebGL2 path: the kit samples a
// mipmapped backdrop texture and blurs by LOD; Built-in's GrabPass texture has
// no mipmaps, so blur is a 9-tap gaussian in one pass, with the radius lerped
// from centre to edge exactly like the kit's lod = mix(blurC, blurE, pow(edge,
// 1.3)). Chromatic dispersion is two extra single taps folded into the blurred
// result (0.35 weight), which reads as a fringe at high-contrast edges.
//
// Drawn through Graphics.DrawTexture from LiquidGlassUI.cs (IMGUI). The shader
// is screen-space: the element body rect is passed in _Rect (GUI pixels,
// y-down from the top); the fragment's GUI position derives from the quad UV
// (platform-independent), and backdrop sampling derives from
// ComputeGrabScreenPos + tex2Dproj, so the same material serves discs, bars,
// pods and panels on every platform. (2026-12-10 glass fix: the old code used
// ComputeScreenPos plus a hand-rolled Y flip for the grab UV; on Android,
// where the projection is flipped, that mirrored the backdrop inside the
// glass -- the user's phone showed a displaced/upside-down projection while
// the Linux bench looked right. No hand flip remains: grab coordinates are
// Unity's own, and pixel offsets are converted with the compile-time
// UNITY_UV_STARTS_AT_TOP sign -- see GrabCoord.)
// A named GrabPass ("_GlassGrabTex") is shared by every glass element in the
// frame: Unity grabs once, at the first glass draw, so glass never refracts
// glass drawn before it in the same OnGUI call (labels/glyphs drawn after the
// glass stay crisp on top).
//
// Press tokens (v6 REVIEW_AND_REDESIGN.md §8/§9, critic C2): rim .85 -> .95,
// inner glow x1.8, gloss band .05 -> .20 riding high (clear of centred
// labels), tint alpha +.05, halo replaces the drop shadow, 97% scale (the
// scale is applied to the rect in C#). Accent discs never lighten their fill
// on press: they sink (lower-half inner shade 12%).
Shader "Custom/LiquidGlassUI"
{
    Properties
    {
        _Tint ("Tint colour", Color) = (0.9686, 0.9765, 0.9882, 1)
        _TintAlpha ("Tint alpha (v6 layer)", Float) = 0.40
        _Frost ("Frost mix", Float) = 0.30
        _FrostColor ("Frost colour", Color) = (0.9686, 0.9765, 0.9882, 1)
        _BlurC ("Blur px, centre", Float) = 2.0
        _BlurE ("Blur px, edge", Float) = 8.0
        _Refract ("Refraction px", Float) = 6.0
        _Mag ("Magnification", Float) = 0.06
        _Disp ("Chromatic dispersion", Float) = 0.35
        _Bevel ("Bevel px", Float) = 10.0
        _Radius ("Corner radius px", Float) = 24.0
        _Rim ("Rim light", Float) = 0.55
        _RimWidth ("Rim width px", Float) = 1.1
        _Inner ("Inner shading", Float) = 0.10
        _TopRefl ("Top sheen", Float) = 0.06
        _Gloss ("Gloss band (rest)", Float) = 0.05
        _ShadowA ("Shadow alpha", Float) = 0.20
        _HaloA ("Press halo alpha", Float) = 0.20
        _InkRim ("Ink hairline (thin layer)", Float) = 0.0
        _Press ("Press 0..1 (spring)", Float) = 0.0
        _Hover ("Hover 0..1 (spring)", Float) = 0.0
        _Accent ("Accent fill 0/1", Float) = 0.0
        _AlphaMul ("Per-element alpha (layout)", Float) = 1.0
        _GlassAlpha ("Glass opacity (user slider 0..1)", Float) = 0.55
        _Rect ("Body rect x,y,w,h (GUI px)", Vector) = (0, 0, 100, 100)
        _Pad ("Pad px (shadow/halo room)", Float) = 16.0
    }
    SubShader
    {
        Tags { "Queue" = "Transparent" "IgnoreProjector" = "True" "RenderType" = "Transparent" }
        Cull Off
        ZWrite Off
        ZTest Always
        Blend SrcAlpha OneMinusSrcAlpha

        GrabPass { "_GlassGrabTex" }

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _GlassGrabTex;
            fixed4 _Tint;
            float _TintAlpha;
            float _Frost;
            fixed4 _FrostColor;
            float _BlurC, _BlurE;
            float _Refract, _Mag, _Disp;
            float _Bevel, _Radius;
            float _Rim, _RimWidth, _Inner, _TopRefl, _Gloss;
            float _ShadowA, _HaloA, _InkRim;
            float _Press, _Hover, _Accent, _AlphaMul;
            float _GlassAlpha;
            float4 _Rect;
            float _Pad;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };
            struct v2f
            {
                float4 vertex : SV_POSITION;
                float4 grabPos : TEXCOORD0;
                float2 uv : TEXCOORD1;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.vertex = UnityObjectToClipPos(v.vertex);
                // Platform-correct grab coordinates (Unity folds the
                // UV-origin / projection flip into these); sampled with
                // tex2Dproj below, never hand-flipped.
                o.grabPos = ComputeGrabScreenPos(o.vertex);
                o.uv = v.uv;
                return o;
            }

            // Grab-texture projective coordinate for the backdrop point
            // `guiDeltaPx` GUI pixels away from the current fragment
            // (GUI px: x right, y DOWN). Conversion: px -> UV divides by
            // _ScreenParams.xy; the UV y sign follows the grab texture's
            // row origin (UNITY_UV_STARTS_AT_TOP: row 0 at the top, so
            // +GUI y = +UV y; otherwise row 0 at the bottom, +GUI y =
            // -UV y). tex2Dproj divides xy by w, so the UV delta is
            // scaled by grabPos.w to land in projective space.
            float4 GrabCoord(float4 grabPos, float2 guiDeltaPx)
            {
                float2 uvDelta = guiDeltaPx / _ScreenParams.xy;
            #if !UNITY_UV_STARTS_AT_TOP
                uvDelta.y = -uvDelta.y;
            #endif
                return grabPos + float4(uvDelta * grabPos.w, 0.0, 0.0);
            }

            // Rounded-box SDF, in element-local pixels (origin = body centre).
            float SdRoundBox(float2 p, float2 halfSize, float r)
            {
                float2 q = abs(p) - (halfSize - r);
                return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                // Fragment position in GUI px (y-down), from the IMGUI quad
                // UV (uv (0,1) = rect top-left, (1,0) = bottom-right; the
                // quad is body + _Pad on every side). UV-derived, so the
                // SDF sits correctly regardless of projection flipping.
                float2 gui = (_Rect.xy - _Pad)
                           + float2(i.uv.x, 1.0 - i.uv.y) * (_Rect.zw + 2.0 * _Pad);
                float2 halfSize = _Rect.zw * 0.5;
                float2 centre = _Rect.xy + halfSize;
                float2 local = gui - centre;                        // px from body centre, y-down

                float dist = SdRoundBox(local, halfSize, _Radius);
                float aa = max(fwidth(dist), 0.0001);
                float mask = smoothstep(aa, -aa, dist);            // 1 inside, 0 outside

                // --- bevel height field (kit): 0 at the rim, 1 across the flat middle
                float t = clamp(-dist / max(_Bevel, 0.001), 0.0, 1.0);
                float h = sqrt(1.0 - pow(1.0 - pow(t, 0.7142857), 2.0));
                float depth = clamp(1.0 - h, 0.0, 1.0);
                float edge = smoothstep(_Bevel * 0.35, 0.0, -dist);   // 1 at the rim

                // --- analytic SDF gradient (points outward)
                float2 qv = abs(local) - (halfSize - _Radius);
                float2 qo = max(qv, 0.0);
                float lq = length(qo);
                float2 g;
                if (lq > 1e-4) g = qo / lq * sign(local);
                else g = (qv.x > qv.y) ? float2(sign(local.x), 0.0) : float2(0.0, sign(local.y));

                // --- refraction + magnification (kit): bend toward the centre,
                // strongest at the rim; the flat middle magnifies a touch
                float2 refr = -g * _Refract * pow(edge, 1.6);
                float2 magnified = local / (_Mag * h + 1.0);
                float2 srcGui = centre + magnified + refr;
                // Backdrop sample point as a GUI-px delta from this
                // fragment; every tap below goes through GrabCoord +
                // tex2Dproj on the same projective base.
                float2 srcDelta = srcGui - gui;

                // --- edge-weighted 9-tap gaussian blur (the kit's LOD blur, in px)
                // User glass-opacity slider also scales the blur: low end
                // stays clear enough to read the scene behind, high end
                // is full frost (see _GlassAlpha tint/frost scaling).
                float blurR = lerp(_BlurC, _BlurE, pow(edge, 1.3))
                            * lerp(0.35, 1.0, clamp(_GlassAlpha, 0.0, 1.0));
                float3 col = float3(0, 0, 0);
                col += tex2Dproj(_GlassGrabTex, UNITY_PROJ_COORD(GrabCoord(i.grabPos, srcDelta + blurR * float2(-1, -1)))).rgb * 0.0625;
                col += tex2Dproj(_GlassGrabTex, UNITY_PROJ_COORD(GrabCoord(i.grabPos, srcDelta + blurR * float2( 0, -1)))).rgb * 0.125;
                col += tex2Dproj(_GlassGrabTex, UNITY_PROJ_COORD(GrabCoord(i.grabPos, srcDelta + blurR * float2( 1, -1)))).rgb * 0.0625;
                col += tex2Dproj(_GlassGrabTex, UNITY_PROJ_COORD(GrabCoord(i.grabPos, srcDelta + blurR * float2(-1,  0)))).rgb * 0.125;
                col += tex2Dproj(_GlassGrabTex, UNITY_PROJ_COORD(GrabCoord(i.grabPos, srcDelta))).rgb * 0.25;
                col += tex2Dproj(_GlassGrabTex, UNITY_PROJ_COORD(GrabCoord(i.grabPos, srcDelta + blurR * float2( 1,  0)))).rgb * 0.125;
                col += tex2Dproj(_GlassGrabTex, UNITY_PROJ_COORD(GrabCoord(i.grabPos, srcDelta + blurR * float2(-1,  1)))).rgb * 0.0625;
                col += tex2Dproj(_GlassGrabTex, UNITY_PROJ_COORD(GrabCoord(i.grabPos, srcDelta + blurR * float2( 0,  1)))).rgb * 0.125;
                col += tex2Dproj(_GlassGrabTex, UNITY_PROJ_COORD(GrabCoord(i.grabPos, srcDelta + blurR * float2( 1,  1)))).rgb * 0.0625;

                // --- chromatic dispersion: R/B single taps at +-disp, folded in
                float rCh = tex2Dproj(_GlassGrabTex, UNITY_PROJ_COORD(GrabCoord(i.grabPos, srcDelta + refr * _Disp))).r;
                float bCh = tex2Dproj(_GlassGrabTex, UNITY_PROJ_COORD(GrabCoord(i.grabPos, srcDelta - refr * _Disp))).b;
                col.r = lerp(col.r, rCh, 0.35);
                col.b = lerp(col.b, bCh, 0.35);

                // --- tint, then frost (kit order: frost over the blurred backdrop)
                // User ruling 2026-12-10: glass must not be solid white --
                // a global 玻璃透明度 slider (_GlassAlpha, set from
                // LiquidGlassUI.GlassAlpha on every draw) scales every
                // layer's tint alpha and frost together: 0 = near-clear
                // (scene behind stays readable), 1 = full frost, 0.55
                // default = balanced frosted glass. The accent fill
                // (throttle) is a solid colour, not glass, and is exempt
                // so it never washes out.
                float ga = clamp(_GlassAlpha, 0.0, 1.0);
                float tintScale = _Accent > 0.5 ? 1.0 : lerp(0.08, 1.55, ga);
                float frostScale = _Accent > 0.5 ? 1.0 : lerp(0.05, 1.50, ga);
                col = lerp(col, _Tint.rgb, clamp((_TintAlpha + 0.05 * _Press) * tintScale, 0.0, 1.0));
                col = lerp(col, _FrostColor.rgb, clamp(_Frost * frostScale, 0.0, 1.0) * pow(depth, 1.6));

                // --- vertical coordinates (0 bottom -> 1 top) for sheen/gloss/shade
                float vG = (halfSize.y - local.y) / (2.0 * halfSize.y);
                float uG = (local.x + halfSize.x) / (2.0 * halfSize.x);
                float nx = local.x / max(halfSize.x, 0.001);

                // top sheen: a faint white wash at the top edge
                col += float3(1, 1, 1) * _TopRefl * smoothstep(0.45, 1.0, vG) * (1.0 - abs(nx) * 0.2);

                // gloss band sweeping upper-left -> centre; on press it rides
                // high (band .78 -> .72) and brightens .05 -> .20, clear of
                // centred labels (v6 critic C2)
                float s = uG * 0.65 + vG * 0.65;
                float band = lerp(0.78, 0.72, _Press);
                float glossAmp = lerp(_Gloss, 0.20, _Press) * (1.0 + 0.5 * _Hover);
                col += float3(1, 1, 1) * exp(-pow((s - band) / 0.16, 2.0)) * glossAmp;

                // inner glow hugging the rim, stronger toward the top; x1.8 pressed
                if (dist > -6.0)
                {
                    float glow = (1.0 + dist / 6.0) * lerp(0.05, 0.10, _Press) * (0.4 + 0.6 * vG);
                    col += float3(1, 1, 1) * glow;
                }

                // inner shading: the rim band darkens a touch (kit's inner shading)
                col *= 1.0 - _Inner * smoothstep(0.0, -max(_Bevel, 0.001), dist) * 0.6;

                // thin-layer ink hairline just inside the rim (v6 critic H3: a
                // contour channel that does not depend on the background)
                if (_InkRim > 0.0 && dist > -3.5)
                {
                    float k = _InkRim * clamp((dist + 3.5) / 3.5, 0.0, 1.0);
                    col = lerp(col, float3(0.11, 0.11, 0.12), k);
                }

                // accent press: the fill never lightens -- it sinks (lower-half
                // inner shade 12%, v6 critic C2)
                if (_Accent > 0.5)
                    col *= 1.0 - 0.12 * _Press * (1.0 - vG);

                // rim light: bright line at the edge, leaning toward the fixed
                // studio light (top-left); rim .85 -> .95 on press
                float2 lightDir = normalize(float2(-0.5, -0.86));
                float facing = clamp(dot(g, lightDir), 0.0, 1.0);
                float rimW = max(_RimWidth, 1.0);
                float rimBand = smoothstep(rimW * 1.6, 0.0, abs(dist + rimW * 1.8));
                float rim = rimBand * _Rim * lerp(1.0, 1.35, _Press) * (1.0 + 0.25 * _Hover)
                          * (0.35 + 0.65 * facing);
                col += float3(1, 1, 1) * rim;

                // --- outside the body: drop shadow, or a white halo when pressed
                float shF = pow(clamp(1.0 - dist / max(_Pad, 0.001), 0.0, 1.0), 2.0);
                float outA = lerp(_ShadowA, _HaloA, _Press) * shF;
                float3 outRGB = lerp(float3(0.05, 0.05, 0.10), float3(1, 1, 1), _Press);
                float3 rgb = lerp(outRGB, col, mask);
                float a = max(mask, outA * (1.0 - mask)) * _AlphaMul;
                return fixed4(rgb, a);
            }
            ENDCG
        }
    }
    FallBack Off
}
