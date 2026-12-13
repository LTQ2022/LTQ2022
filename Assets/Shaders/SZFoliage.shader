Shader "Custom/SZFoliage"
// 深城 tree billboards (cross quads, baked from CC0 scanned tree models):
// alpha-tested, two-sided (normal flipped on back faces via VFACE),
// casts alpha-tested shadows, same filmic curve as Custom/SZSurface.
{
    Properties
    {
        _Color ("Tint", Color) = (1,1,1,1)
        _MainTex ("Albedo (sRGB) + alpha", 2D) = "white" {}
        _PackTex ("Pack (view normal XY, roughness)", 2D) = "gray" {}
        _Cutoff ("Alpha cutoff", Range(0,1)) = 0.5
        _BumpScale ("Normal strength", Float) = 1
        _Translucency ("Back-light translucency", Range(0,1)) = 0.25
        _Exposure ("Filmic exposure", Float) = 0.85
    }
    SubShader
    {
        Tags { "RenderType"="TransparentCutout" "Queue"="AlphaTest" }
        LOD 200
        Cull Off
        CGPROGRAM
        #pragma surface surf Standard alphatest:_Cutoff addshadow fullforwardshadows nolightmap nodynlightmap nodirlightmap nometa noinstancing finalcolor:SZFilmic
        #pragma target 3.0
        #include "SZCommon.cginc"
        sampler2D _MainTex;
        sampler2D _PackTex;
        fixed4 _Color;
        half _BumpScale, _Translucency;
        struct Input
        {
            float2 uv_MainTex;
            float4 color : COLOR;
            fixed facing : VFACE;
        };
        void surf (Input IN, inout SurfaceOutputStandard o)
        {
            fixed4 a = tex2D(_MainTex, IN.uv_MainTex);
            fixed3 pk = tex2D(_PackTex, IN.uv_MainTex).rgb;
            half2 nxy = (pk.rg * 2.0 - 1.0) * _BumpScale;
            half3 n = normalize(half3(nxy, sqrt(saturate(1.0 - dot(nxy, nxy)))));
            n.z *= IN.facing > 0 ? 1.0 : -1.0;
            o.Normal = n;
            o.Albedo = a.rgb * _Color.rgb * IN.color.rgb;
            o.Smoothness = saturate(1.0 - pk.b) * 0.6;
            o.Metallic = 0;
            o.Emission = o.Albedo * _Translucency * 0.25;
            o.Alpha = a.a;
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
    FallBack "Legacy Shaders/Transparent/Cutout/Diffuse"
}
