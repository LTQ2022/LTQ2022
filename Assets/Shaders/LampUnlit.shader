Shader "Custom/LampUnlit"
{
    // Indicator chips (CarLights.BuildIndicatorChips): flat unlit colour,
    // so an amber lamp reads amber in sun, shade and night alike. Opaque,
    // no lighting, no fog tint on the lamp itself (a lit lamp is seen
    // through haze better than its surroundings), tiny depth offset so a
    // chip flush with a lens never z-fights it.
    Properties
    {
        _Color ("Color", Color) = (1,0.55,0.06,1)
    }
    SubShader
    {
        Tags { "Queue"="Geometry+10" "RenderType"="Opaque" "IgnoreProjector"="True" }
        LOD 100
        Pass
        {
            ZWrite On
            Cull Back
            Offset -1, -1
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            fixed4 _Color;
            struct appdata { float4 vertex : POSITION; };
            struct v2f { float4 pos : SV_POSITION; };
            v2f vert (appdata v) { v2f o; o.pos = UnityObjectToClipPos(v.vertex); return o; }
            fixed4 frag (v2f i) : SV_Target { return _Color; }
            ENDCG
        }
    }
    FallBack Off
}
