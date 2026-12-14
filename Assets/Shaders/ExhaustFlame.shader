Shader "Custom/ExhaustFlame"
{
    // Afterfire flame tongue (ExhaustFX). Additive, vertex colour carries
    // the blue-core -> orange -> dull red lifetime gradient; soft particles
    // so the tongue never shows a hard cut where it meets the bumper/road.
    Properties
    {
        _MainTex ("Flame", 2D) = "white" {}
        _InvFade ("Soft Particles Factor", Range(0.01,3.0)) = 2.0
        _Boost ("Intensity", Float) = 1.6
    }
    SubShader
    {
        Tags { "Queue"="Transparent+5" "IgnoreProjector"="True" "RenderType"="Transparent" "PreviewType"="Plane" }
        Pass
        {
            Blend One One
            ColorMask RGB
            Cull Off Lighting Off ZWrite Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_particles
            #pragma multi_compile_fog
            #include "UnityCG.cginc"
            sampler2D _MainTex; float4 _MainTex_ST;
            float _InvFade, _Boost;
            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            struct appdata { float4 vertex : POSITION; fixed4 color : COLOR; float2 uv : TEXCOORD0; };
            struct v2f
            {
                float4 pos : SV_POSITION; fixed4 color : COLOR; float2 uv : TEXCOORD0;
                UNITY_FOG_COORDS(1)
                #ifdef SOFTPARTICLES_ON
                float4 projPos : TEXCOORD2;
                #endif
            };
            v2f vert (appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                #ifdef SOFTPARTICLES_ON
                o.projPos = ComputeScreenPos(o.pos);
                COMPUTE_EYEDEPTH(o.projPos.z);
                #endif
                o.color = v.color;
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                UNITY_TRANSFER_FOG(o, o.pos);
                return o;
            }
            fixed4 frag (v2f i) : SV_Target
            {
                float a = i.color.a;
                #ifdef SOFTPARTICLES_ON
                float sceneZ = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_PROJ(_CameraDepthTexture, UNITY_PROJ_COORD(i.projPos)));
                a *= saturate(_InvFade * (sceneZ - i.projPos.z));
                #endif
                fixed4 t = tex2D(_MainTex, i.uv);
                fixed4 col = fixed4(i.color.rgb * t.rgb * (t.a * a * _Boost), 1);
                UNITY_APPLY_FOG_COLOR(i.fogCoord, col, fixed4(0, 0, 0, 0));
                return col;
            }
            ENDCG
        }
    }
    FallBack Off
}
