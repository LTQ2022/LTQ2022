Shader "Custom/MapDetailLit"
{
    // P0 step2: map atlas + world-space triplanar detail layer.
    // Kills the flat "plastic solid colour" read of sidewalk/asphalt/walls
    // at 2-20 m without depending on atlas UV density. Detail fades out
    // with distance (no moire) and _DetailStrength=0 disables it
    // (fluid preset). Lighting/shadows/fog stay Standard.
    Properties
    {
        _Color ("Color", Color) = (1,1,1,1)
        _MainTex ("Albedo", 2D) = "white" {}
        _DetailTex ("Detail (tileable noise)", 2D) = "gray" {}
        _DetailScale ("Detail repeats per metre", Float) = 1.4
        _DetailStrength ("Detail strength", Range(0,1)) = 0.55
        _DetailFadeNear ("Detail full until (m)", Float) = 14
        _DetailFadeFar ("Detail gone at (m)", Float) = 38
        _Glossiness ("Smoothness", Range(0,1)) = 0.1
        _Metallic ("Metallic", Range(0,1)) = 0.0
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        LOD 200
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows
        #pragma target 3.0
        struct Input
        {
            float2 uv_MainTex;
            float3 worldPos;
            float3 worldNormal;
            INTERNAL_DATA
        };
        sampler2D _MainTex;
        sampler2D _DetailTex;
        fixed4 _Color;
        half _Glossiness;
        half _Metallic;
        float _DetailScale;
        float _DetailStrength;
        float _DetailFadeNear;
        float _DetailFadeFar;
        void surf (Input IN, inout SurfaceOutputStandard o)
        {
            fixed4 c = tex2D(_MainTex, IN.uv_MainTex) * _Color;
            float dist = distance(_WorldSpaceCameraPos, IN.worldPos);
            float fade = 1.0 - smoothstep(_DetailFadeNear, _DetailFadeFar, dist);
            float amt = _DetailStrength * fade;
            if (amt > 0.001)
            {
                // single octave (3 taps): a 2-octave version cost 2.5x
                // bench wall time on llvmpipe; phone budget first.
                float3 n = abs(IN.worldNormal);
                float3 w = n * n;
                w = w * w;
                w /= (w.x + w.y + w.z);
                float3 p = IN.worldPos * _DetailScale;
                float d = tex2D(_DetailTex, p.zy).r * w.x
                        + tex2D(_DetailTex, p.xz).r * w.y
                        + tex2D(_DetailTex, p.xy).r * w.z;
                float detail = d * 2.0; // ~1.0 mean
                c.rgb *= lerp(1.0, detail, amt * 0.55);
            }
            o.Albedo = c.rgb;
            o.Metallic = _Metallic;
            o.Smoothness = _Glossiness;
            o.Alpha = c.a;
        }
        ENDCG
    }
    FallBack "Diffuse"
}
