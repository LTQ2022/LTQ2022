Shader "Custom/SkyPanoramic"
{
    // Equirect skybox with seam-safe derivatives (rework2). Built-in
    // Skybox/Panoramic samples with implicit derivatives: at the
    // u=0/1 meridian ddx(uv).x spikes by ~1.0, the mip/aniso
    // footprint stretches across the whole texture, and a vertical
    // dashed line of strip-averaged colour appears in the sky
    // (player_06/09/10, azimuth -69 deg; sky-only frame proof in
    // newcity_stage1/bench_finish/player_10b_skyonly.png). Wrapping
    // the derivatives into [-0.5,0.5] before tex2Dgrad removes the
    // spike. Mapping/rotation/exposure calibrated A/B against the
    // built-in shader in SkySeamBench (corr 0.993 at _Rotation
    // -21.3, seam column score 10522 -> ~450): uv.x =
    // 0.5 - atan2(dir.z, dir.x)/2pi, uv.y = 1 - acos(dir.y)/pi,
    // rotation applied with opposite sign to the built-in, and a
    // x2 factor matching the built-in HDR decode multiplier, so
    // SkySetup's _Rotation/_Exposure values are unchanged.
    Properties
    {
        _Tint ("Tint", Color) = (1,1,1,1)
        [Gamma] _Exposure ("Exposure", Range(0, 8)) = 1.0
        _Rotation ("Rotation", Range(0, 360)) = 0
        _MainTex ("Spherical  (HDR)", 2D) = "grey" {}
        [Enum(6 Frames Layout, 0, Latitude Longitude Layout, 1)] _Mapping ("Mapping", Float) = 1
        [Enum(360 Degrees, 0, 180 Degrees, 1)] _ImageType ("Image Type", Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" }
        Cull Off
        ZWrite Off
        Fog { Mode Off }
        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma target 3.0
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_HDR;
            half4 _Tint;
            half _Exposure;
            float _Rotation;

            struct appdata_t
            {
                float4 vertex : POSITION;
                UNITY_VERTEX_INPUT_INSTANCE_ID
            };
            struct v2f
            {
                float4 vertex : SV_POSITION;
                float3 dir : TEXCOORD0;
                UNITY_VERTEX_OUTPUT_STEREO
            };
            v2f vert(appdata_t v)
            {
                v2f o;
                UNITY_SETUP_INSTANCE_ID(v);
                UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);
                o.vertex = UnityObjectToClipPos(v.vertex);
                o.dir = v.vertex.xyz;
                return o;
            }
            fixed4 frag(v2f i) : SV_Target
            {
                float3 dir = normalize(i.dir);
                float rot = -_Rotation * (UNITY_PI / 180.0);
                float cs = cos(rot), sn = sin(rot);
                dir = float3(dir.x * cs - dir.z * sn, dir.y, dir.x * sn + dir.z * cs);
                float2 uv;
                uv.x = 0.5 - atan2(dir.z, dir.x) * (1.0 / (2.0 * UNITY_PI));
                uv.y = 1.0 - acos(clamp(dir.y, -1.0, 1.0)) * (1.0 / UNITY_PI);
                float2 dx = ddx(uv);
                float2 dy = ddy(uv);
                dx.x -= round(dx.x);
                dy.x -= round(dy.x);
                // Manual LOD from the wrapped derivatives: implicit
                // derivatives (and tex2Dgrad on Mesa/GL) still spike
                // at the seam meridian and paint the dashed line.
                float2 ts = float2(2048.0, 1024.0);
                float lod = log2(max(length(dx * ts), length(dy * ts)));
                half4 tex = tex2Dlod(_MainTex, float4(uv, 0.0, max(lod, 0.0)));
                half3 c = DecodeHDR(tex, _MainTex_HDR);
                c = c * _Tint.rgb * _Exposure * 2.0;
                return half4(c, 1.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
