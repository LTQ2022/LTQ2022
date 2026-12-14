Shader "Custom/ExhaustSmoke"
{
    // Exhaust vapour / light smoke (ExhaustFX). Alpha-blended, soft
    // particles, lit by the main directional light colour + SH ambient so
    // the plume is grey in shade and bright in sun instead of glowing.
    // Texture: procedural noise puffs (ExhaustFX.SmokeTexture, 2x2 sheet).
    Properties
    {
        _MainTex ("Puffs", 2D) = "white" {}
        _InvFade ("Soft Particles Factor", Range(0.01,3.0)) = 1.2
        _LightMix ("Sun share", Range(0,1)) = 0.55
    }
    SubShader
    {
        Tags { "Queue"="Transparent" "IgnoreProjector"="True" "RenderType"="Transparent" "PreviewType"="Plane" }
        Pass
        {
            Tags { "LightMode"="ForwardBase" }
            Blend SrcAlpha OneMinusSrcAlpha
            ColorMask RGB
            Cull Off Lighting Off ZWrite Off
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_particles
            #pragma multi_compile_fog
            #include "UnityCG.cginc"
            #include "UnityLightingCommon.cginc"
            sampler2D _MainTex; float4 _MainTex_ST;
            float _InvFade, _LightMix;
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
                half3 amb = ShadeSH9(half4(0, 1, 0, 1));
                half3 lit = amb + _LightColor0.rgb * _LightMix;
                o.color = fixed4(v.color.rgb * saturate(lit), v.color.a);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                UNITY_TRANSFER_FOG(o, o.pos);
                return o;
            }
            fixed4 frag (v2f i) : SV_Target
            {
                #ifdef SOFTPARTICLES_ON
                float sceneZ = LinearEyeDepth(SAMPLE_DEPTH_TEXTURE_PROJ(_CameraDepthTexture, UNITY_PROJ_COORD(i.projPos)));
                i.color.a *= saturate(_InvFade * (sceneZ - i.projPos.z));
                #endif
                fixed4 t = tex2D(_MainTex, i.uv);
                fixed4 col = fixed4(i.color.rgb * t.rgb, i.color.a * t.a);
                UNITY_APPLY_FOG(i.fogCoord, col);
                return col;
            }
            ENDCG
        }
    }
    FallBack Off
}
