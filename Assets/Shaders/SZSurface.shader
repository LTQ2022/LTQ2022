Shader "Custom/SZSurface"
// 深城 (Shenzhen map) PBR surface: albedo + one packed map (normal XY, roughness),
// vertex-colour tint, optional macro variation (breaks tiling on asphalt/grass),
// glass boost (metalness from smoothness so curtain walls reflect the probe),
// polygon offset for flush ground layers, and a filmic ACES curve in finalcolor.
// Forward-add pass kept so car headlights (per-pixel spots + cookie) light
// roads/facades at the lamp; batch 2 had noforwardadd, which pushed them
// into SH (glow came from the mesh centre, not the lamp). No lightmaps.
{
    Properties
    {
        _Color ("Tint", Color) = (1,1,1,1)
        _MainTex ("Albedo (sRGB)", 2D) = "white" {}
        _PackTex ("Pack (normal XY, roughness; linear)", 2D) = "gray" {}
        _BumpScale ("Normal strength", Float) = 1
        _SmoothScale ("Smoothness scale", Range(0,2)) = 1
        _MetalBase ("Metallic", Range(0,1)) = 0
        _Metallic ("Glass metalness boost", Range(0,1)) = 0
        _Macro ("Macro variation", Range(0,1)) = 0
        _MacroRef ("Albedo mean luminance", Float) = 0.5
        _Exposure ("Filmic exposure", Float) = 0.85
        _EmissionColor ("Emission (x vertex colour)", Color) = (0,0,0,0)
        _OffsetFactor ("Polygon Offset Factor", Float) = 0
        _OffsetUnits ("Polygon Offset Units", Float) = 0
        [Enum(UnityEngine.Rendering.CullMode)] _Cull ("Cull", Float) = 2
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        LOD 200
        Offset [_OffsetFactor], [_OffsetUnits]
        Cull [_Cull]
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows nolightmap nodynlightmap nodirlightmap nometa noinstancing finalcolor:SZFilmic
        #pragma target 3.0
        #include "SZCommon.cginc"
        sampler2D _MainTex;
        sampler2D _PackTex;
        fixed4 _Color;
        half _BumpScale, _SmoothScale, _MetalBase, _Metallic, _Macro, _MacroRef;
        fixed4 _EmissionColor;
        struct Input
        {
            float2 uv_MainTex;
            float4 color : COLOR;
        };
        void surf (Input IN, inout SurfaceOutputStandard o)
        {
            float2 uv = IN.uv_MainTex;
            fixed4 a = tex2D(_MainTex, uv);
            fixed3 pk = tex2D(_PackTex, uv).rgb;
            half3 alb = a.rgb * _Color.rgb * IN.color.rgb;
            if (_Macro > 0.001)
            {
                // the same texture 14x larger: low-frequency light/dark patches, normalised to 1
                half m = dot(tex2D(_MainTex, uv * 0.071 + 0.37).rgb, half3(0.299, 0.587, 0.114));
                alb *= lerp(1.0, clamp(m / max(_MacroRef, 0.05), 0.6, 1.4), _Macro);
            }
            half2 nxy = (pk.rg * 2.0 - 1.0) * _BumpScale;
            o.Normal = normalize(half3(nxy, sqrt(saturate(1.0 - dot(nxy, nxy)))));
            half smooth = saturate((1.0 - pk.b) * _SmoothScale);
            o.Smoothness = smooth;
            o.Metallic = saturate(_MetalBase + _Metallic * saturate(smooth * 2.5 - 1.5));
            o.Albedo = alb;
            o.Emission = _EmissionColor.rgb * IN.color.rgb;
            o.Alpha = 1;
        }
        void SZFilmic (Input IN, SurfaceOutputStandard o, inout fixed4 color)
        {
            #ifdef UNITY_PASS_FORWARDADD
            color.rgb = SZAddPass(color.rgb);
#else
            color.rgb = SZTonemap(color.rgb);
#endif
        }
        ENDCG
    }
    FallBack "Diffuse"
}
