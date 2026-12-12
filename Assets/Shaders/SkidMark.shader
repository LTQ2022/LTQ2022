Shader "Custom/SkidMark"
{
    // P5 tyre marks: unlit black rubber with per-vertex alpha (slip
    // intensity + fade), feathered ribbon edges (uv.x across the tyre
    // width) and subtle tread banding along arc length (uv.y, metres).
    // Depth-write off + polygon offset + a small normal lift in the
    // geometry keeps the ribbon glued to the road without z-fighting.
    Properties
    {
        _Color ("Color", Color) = (1,1,1,1)
    }
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" }
        LOD 100
        Pass
        {
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            Cull Off
            Offset -2, -2
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_fog
            #include "UnityCG.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                float4 color : COLOR;
                float2 uv : TEXCOORD0;
            };
            struct v2f
            {
                float4 pos : SV_POSITION;
                float4 color : COLOR;
                float2 uv : TEXCOORD0;
                UNITY_FOG_COORDS(1)
            };
            fixed4 _Color;

            v2f vert (appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.color = v.color * _Color;
                o.uv = v.uv;
                UNITY_TRANSFER_FOG(o, o.pos);
                return o;
            }

            fixed4 frag (v2f i) : SV_Target
            {
                // Feathered edges: full darkness across the middle of
                // the contact patch, soft falloff at both shoulders.
                float edge = smoothstep(0.0, 0.30, i.uv.x)
                           * smoothstep(1.0, 0.70, i.uv.x);
                // P5c: tread banding weakened (0.07 -> 0.03, ~14 cm
                // period): at 0.07/9cm it read as transverse ribbling
                // stripes across the launch strip (P5b 06b frame).
                float tread = 0.97 + 0.03 * sin(i.uv.y * 44.9);
                fixed4 col = i.color;
                col.a *= edge * tread;
                UNITY_APPLY_FOG(i.fogCoord, col);
                return col;
            }
            ENDCG
        }
    }
    FallBack "Sprites/Default"
}
