// Shared by Custom/SZSurface and Custom/SZFoliage (深城 map only).
#ifndef SZ_COMMON_INCLUDED
#define SZ_COMMON_INCLUDED
half _Exposure;
// Player-selectable look (设置 > 画面 > 光照). Globals set by ShenzhenLook via
// Shader.SetGlobalFloat; NOT material properties, and 0 = the default, so an
// unset global can never black the city out.
//   _SZBrightOfs : exposure offset (0 = standard; -0.15 .. +0.45)
//   _SZTone      : 0 写实 (linear shadows, soft highlight shoulder)
//                  1 电影 (ACES, deeper shadows) 2 原始 (no curve)
half _SZBrightOfs;
half _SZTone;
// Filmic ACES (Narkowicz 2015 fit). The project renders in Gamma colour space,
// so the colour is squared (~linearised), tone-mapped, then square-rooted back.
// In Linear colour space the curve is applied directly. Keeps sunlit concrete
// and glass highlights from clipping to flat white, deepens shadows slightly.
inline half3 SZToLinear(half3 c)
{
#ifdef UNITY_COLORSPACE_GAMMA
    return c * c;
#else
    return c;
#endif
}
inline half3 SZToOut(half3 x)
{
#ifdef UNITY_COLORSPACE_GAMMA
    return sqrt(saturate(x));
#else
    return saturate(x);
#endif
}
// Additive light passes (car headlights, other spots): exposure only. The
// curve is NOT applied per pass (curve(a)+curve(b) != curve(a+b)); light
// added on top of an already-mapped base stays linear and clamps.
inline half3 SZAddPass(half3 c)
{
    return SZToOut(SZToLinear(c) * (1.0 + _SZBrightOfs));
}
inline half3 SZTonemap(half3 c)
{
    half b = 1.0 + _SZBrightOfs;
    half3 x = SZToLinear(c);
    if (_SZTone > 1.5)
        return SZToOut(x * b);
    if (_SZTone > 0.5)
    {
        // 电影: the batch-2 ACES fit (crushes the shadow toe)
        x *= _Exposure * b;
        x = saturate((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14));
        return SZToOut(x);
    }
    // 写实 (default): shadows and mid-tones pass through untouched (shaded
    // facades no longer sink to black); only values above the knee roll off
    // smoothly towards white so sunlit concrete/glass keep detail.
    x *= b;
    const half k = 0.6;
    half3 over = max(x - k, 0.0);
    x = min(x, k) + (1.0 - k) * (1.0 - exp(-over / (1.0 - k)));
#ifdef UNITY_COLORSPACE_GAMMA
    return sqrt(saturate(x));
#else
    return saturate(x);
#endif
}
#endif
