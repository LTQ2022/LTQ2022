// Shared by Custom/SZSurface and Custom/SZFoliage (深城 map only).
#ifndef SZ_COMMON_INCLUDED
#define SZ_COMMON_INCLUDED
half _Exposure;
// Filmic ACES (Narkowicz 2015 fit). The project renders in Gamma colour space,
// so the colour is squared (~linearised), tone-mapped, then square-rooted back.
// In Linear colour space the curve is applied directly. Keeps sunlit concrete
// and glass highlights from clipping to flat white, deepens shadows slightly.
inline half3 SZTonemap(half3 c)
{
#ifdef UNITY_COLORSPACE_GAMMA
    half3 x = c * c * _Exposure;
#else
    half3 x = c * _Exposure;
#endif
    x = saturate((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14));
#ifdef UNITY_COLORSPACE_GAMMA
    return sqrt(x);
#else
    return x;
#endif
}
#endif
