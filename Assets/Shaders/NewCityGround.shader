Shader "Custom/NewCityGround"
// rework2: polygon-offset ground/decal layers (see NewCityBuilder M3 stack).
{
    // NewCity ground/marking material: Standard lighting + real polygon
    // offset so flush ground layers (<=3.5mm over the physics slab) never
    // z-fight. Built-in Standard has no _PolygonOffset property, hence this.
    Properties
    {
        _Color ("Color", Color) = (1,1,1,1)
        _MainTex ("Albedo", 2D) = "white" {}
        _Glossiness ("Smoothness", Range(0,1)) = 0.08
        _Metallic ("Metallic", Range(0,1)) = 0.0
        _OffsetFactor ("Polygon Offset Factor", Float) = -1
        _OffsetUnits ("Polygon Offset Units", Float) = -2
    }
    SubShader
    {
        Tags { "RenderType"="Opaque" }
        LOD 200
        Offset [_OffsetFactor], [_OffsetUnits]
        CGPROGRAM
        #pragma surface surf Standard fullforwardshadows
        #pragma target 3.0
        struct Input { float2 uv_MainTex; };
        sampler2D _MainTex;
        fixed4 _Color;
        half _Glossiness;
        half _Metallic;
        void surf (Input IN, inout SurfaceOutputStandard o)
        {
            fixed4 c = tex2D(_MainTex, IN.uv_MainTex) * _Color;
            o.Albedo = c.rgb;
            o.Metallic = _Metallic;
            o.Smoothness = _Glossiness;
            o.Alpha = c.a;
        }
        ENDCG
    }
    FallBack "Diffuse"
}
