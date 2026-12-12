Shader "Custom/NewCityDecal"
// rework2: polygon-offset ground/decal layers (see NewCityBuilder M3 stack).
{
    // NewCity transparent ground decals (AO, arrows, manholes, drains):
    // alpha blend + polygon offset, flush with the ground, no z-fight.
    Properties
    {
        _Color ("Color", Color) = (1,1,1,1)
        _MainTex ("Albedo", 2D) = "white" {}
        _OffsetFactor ("Polygon Offset Factor", Float) = -4
        _OffsetUnits ("Polygon Offset Units", Float) = -8
    }
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" }
        LOD 200
        Offset [_OffsetFactor], [_OffsetUnits]
        ZWrite Off
        Blend SrcAlpha OneMinusSrcAlpha
        CGPROGRAM
        #pragma surface surf Standard alpha:blend fullforwardshadows
        #pragma target 3.0
        struct Input { float2 uv_MainTex; };
        sampler2D _MainTex;
        fixed4 _Color;
        void surf (Input IN, inout SurfaceOutputStandard o)
        {
            fixed4 c = tex2D(_MainTex, IN.uv_MainTex) * _Color;
            o.Albedo = c.rgb;
            o.Metallic = 0.0;
            o.Smoothness = 0.05;
            o.Alpha = c.a;
        }
        ENDCG
    }
    FallBack "Transparent/Diffuse"
}
